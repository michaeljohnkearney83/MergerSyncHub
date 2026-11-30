using System.Diagnostics.Metrics;
using System.Text;
using Dapper;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Renci.SshNet;
using Renci.SshNet.Common;
using SyncHub.Core.Models;
using SyncHub.Core.Sources.Billing;
using SyncHub.Worker;
using SyncHub.Worker.Data;
using SyncHub.Worker.Pipeline;
using SyncHub.Worker.Sources;

namespace SyncHub.IntegrationTests;

/// <summary>
/// A throwaway SFTP server: the same image as docker-compose's finance-sftp. Shared by the billing feed tests;
/// each test works in its own folders so tests never see each other's files.
/// </summary>
public sealed class SftpFixture : IAsyncLifetime
{
    public const string User = "finance";
    public const string Secret = "throwaway-test-container";   // only valid inside this test container

    private readonly IContainer _container = new ContainerBuilder("atmoz/sftp:alpine")
        .WithCommand($"{User}:{Secret}:1001:1001:incoming,archive,failed")
        .WithPortBinding(22, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Server listening on"))
        .Build();

    public string Host => _container.Hostname;
    public int Port => _container.GetMappedPublicPort(22);

    /// <summary>Starts the SFTP server once for the test class.</summary>
    public Task InitializeAsync() => _container.StartAsync();

    /// <summary>Stops and removes the container.</summary>
    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    /// <summary>A connected client, playing the finance system: it puts files in and the tests look at where they end up.</summary>
    public SftpClient Connect()
    {
        var client = new SftpClient(Host, Port, User, Secret);
        client.Connect();
        return client;
    }
}

/// <summary>
/// The billing feed end to end: real SFTP server, real SQL Server, the worker's real services. Proves the
/// behaviour support relies on: good bills load, bad bills become dead letters, a broken file is rejected
/// whole, the same file is never loaded twice, and an impostor server is refused.
/// </summary>
[Collection("sql")]
public sealed class BillingFeedTests(SqlServerFixture sql, SftpFixture sftp) : IClassFixture<SftpFixture>
{
    private static readonly IMeterFactory Meters = new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>();

    /// <summary>A test's own sources and SFTP folders, so tests can share the database and the server.</summary>
    private sealed record Scenario(string Source, string MatterSource, string Folder)
    {
        public string Incoming => $"/incoming/{Folder}";
        public string Archive => $"/archive/{Folder}";
        public string Failed => $"/failed/{Folder}";
    }

    private async Task<Scenario> NewScenarioAsync()
    {
        var scenario = new Scenario(SqlServerFixture.NewSource(), SqlServerFixture.NewSource(), Guid.NewGuid().ToString("N")[..8]);
        using var client = sftp.Connect();
        foreach (var folder in new[] { scenario.Incoming, scenario.Archive, scenario.Failed })
            client.CreateDirectory(folder);
        await AddMatterAsync(scenario.MatterSource, "M1");
        return scenario;
    }

    private SyncHubRepository Repository()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SyncHub"] = sql.SyncHubConnectionString })
            .Build();
        return new SyncHubRepository(new SqlConnectionFactory(config));
    }

    /// <summary>One cycle of the feed for a scenario, wired the way Program.cs wires it.</summary>
    private async Task RunFeedAsync(Scenario s, string? hostKey = null)
    {
        var options = Options.Create(new BillingFeedOptions
        {
            Enabled = true, Source = s.Source, MatterSource = s.MatterSource,
            Host = sftp.Host, Port = sftp.Port, Username = SftpFixture.User, Password = SftpFixture.Secret,
            IncomingPath = s.Incoming, ArchivePath = s.Archive, FailedPath = s.Failed, HostKeySha256 = hostKey
        });
        using var store = new SftpBillingFileStore(options, TimeProvider.System, NullLogger<SftpBillingFileStore>.Instance);
        var feed = new BillingFeedService(store, Repository(), new BillMapper(s.Source, s.MatterSource), options,
            new SyncMetrics(Meters, TimeProvider.System), TimeProvider.System, NullLogger<BillingFeedService>.Instance);
        await feed.RunAsync(CancellationToken.None);
    }

    /// <summary>Puts one client and one matter in the hub, so bills have a matter to belong to.</summary>
    private async Task AddMatterAsync(string matterSource, string matterKey)
    {
        var repo = Repository();
        var runId = await repo.StartRunAsync(matterSource, "Scheduled", Guid.NewGuid());
        await repo.BulkStageClientsAsync(runId, [new StagedClient(matterSource, "C1", "Billed Client Ltd", "BILLED CLIENT",
            null, null, null, IsActive: true, new DateTime(2026, 1, 1), "{}")], CancellationToken.None);
        await repo.MergeAsync(Entities.Client, runId);
        await repo.BulkStageMattersAsync(runId, [new StagedMatter(matterSource, matterKey, "C1", "M/1",
            null, null, null, null, null, IsOpen: true, new DateTime(2026, 1, 1), "{}")], CancellationToken.None);
        await repo.MergeAsync(Entities.Matter, runId);
        await repo.CompleteRunAsync(runId, "Succeeded", null);
    }

    private static string Bill(string number, string matter, string total = "1260.00", string tax = "210.00") => $"""
        <Bill>
          <BillNumber>{number}</BillNumber><MatterId>{matter}</MatterId><BillDate>2026-11-28</BillDate><Currency>GBP</Currency>
          <Fees>1000.00</Fees><Disbursements>50.00</Disbursements><Tax>{tax}</Tax><Total>{total}</Total>
          <AmountPaid>0.00</AmountPaid><Status>Issued</Status><LastModifiedUtc>2026-11-30T22:00:00Z</LastModifiedUtc>
        </Bill>
        """;

    private static string Export(int count, string total, params string[] bills) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <BillExport xmlns="{BillExportReader.Namespace}" exportId="FIN-TEST" generatedAtUtc="2026-11-30T22:00:00Z">
          <ControlTotals billCount="{count}" totalAmount="{total}"/>
          {string.Join("\n", bills)}
        </BillExport>
        """;

    private void Upload(string folder, string name, string content)
    {
        using var client = sftp.Connect();
        client.UploadFile(new MemoryStream(Encoding.UTF8.GetBytes(content)), $"{folder}/{name}");
    }

    private List<string> Files(string folder)
    {
        using var client = sftp.Connect();
        return client.ListDirectory(folder).Where(f => f.IsRegularFile).Select(f => f.Name).ToList();
    }

    private async Task<T> QueryAsync<T>(string sql2, object args)
    {
        await using var conn = new SqlConnection(sql.SyncHubConnectionString);
        return await conn.QuerySingleAsync<T>(sql2, args);
    }

    [Fact]
    public async Task Good_bills_load_bad_bills_become_dead_letters_and_the_file_is_archived_once()
    {
        var s = await NewScenarioAsync();
        // Two good bills, one for a matter the hub doesn't have, one whose total doesn't add up (1260 + 10).
        // The control total matches what was sent, so the file itself is fine.
        var export = Export(4, "5050.00",
            Bill("INV-1", "M1"), Bill("INV-2", "M1"), Bill("INV-3", "M999"), Bill("INV-4", "M1", total: "1270.00"));
        Upload(s.Incoming, "bills-1.xml", export);

        await RunFeedAsync(s);

        Assert.Equal(2, await QueryAsync<int>("SELECT COUNT(*) FROM core.Bill WHERE Source = @Source", s));
        Assert.Equal("BillTotalMismatch,OrphanBill", await QueryAsync<string>(
            "SELECT STRING_AGG(ErrorType, ',') WITHIN GROUP (ORDER BY ErrorType) FROM ops.DeadLetter WHERE Source = @Source AND Status = 'New'", s));
        var (status, read, loaded, rejected) = await QueryAsync<(string, int, int, int)>(
            "SELECT Status, BillsRead, BillsLoaded, BillsRejected FROM ops.FileIngest WHERE Source = @Source", s);
        Assert.Equal(("Loaded", 4, 2, 2), (status, read, loaded, rejected));
        Assert.Empty(Files(s.Incoming));
        Assert.Single(Files(s.Archive));

        // Finance re-sends the same content under another name: recognised by its hash, archived, not loaded again.
        Upload(s.Incoming, "bills-1-resend.xml", export);
        await RunFeedAsync(s);

        Assert.Equal(1, await QueryAsync<int>("SELECT COUNT(*) FROM ops.FileIngest WHERE Source = @Source", s));
        Assert.Equal(1, await QueryAsync<int>("SELECT COUNT(*) FROM ops.SyncRun WHERE Source = @Source", s));
        Assert.Equal(2, Files(s.Archive).Count);
    }

    [Fact]
    public async Task A_file_whose_control_totals_do_not_match_is_rejected_whole_and_moved_to_failed()
    {
        var s = await NewScenarioAsync();
        // The header promises 2 bills, only 1 arrived: as if the transfer was cut short
        Upload(s.Incoming, "bills-truncated.xml", Export(2, "2520.00", Bill("INV-1", "M1")));

        await RunFeedAsync(s);

        Assert.Equal(0, await QueryAsync<int>("SELECT COUNT(*) FROM core.Bill WHERE Source = @Source", s));
        var (status, error) = await QueryAsync<(string, string)>("SELECT Status, Error FROM ops.FileIngest WHERE Source = @Source", s);
        Assert.Equal("Rejected", status);
        Assert.Contains("Control total mismatch", error);
        Assert.Equal("Failed", await QueryAsync<string>("SELECT Status FROM ops.SyncRun WHERE Source = @Source", s));
        Assert.Empty(Files(s.Incoming));
        Assert.Single(Files(s.Failed));
    }

    [Fact]
    public async Task A_file_still_being_written_is_left_alone()
    {
        var s = await NewScenarioAsync();
        Upload(s.Incoming, "bills-2.xml.tmp", Export(1, "1260.00", Bill("INV-1", "M1")));   // finance hasn't renamed it yet

        await RunFeedAsync(s);

        Assert.Equal(["bills-2.xml.tmp"], Files(s.Incoming));
        Assert.Equal(0, await QueryAsync<int>("SELECT COUNT(*) FROM ops.FileIngest WHERE Source = @Source", s));
    }

    [Fact]
    public async Task A_server_whose_host_key_does_not_match_is_refused()
    {
        var s = await NewScenarioAsync();
        var wrongFingerprint = "SHA256:" + Convert.ToBase64String(new byte[32]).TrimEnd('=');

        await Assert.ThrowsAsync<SshConnectionException>(() => RunFeedAsync(s, hostKey: wrongFingerprint));
    }
}
