namespace SyncHub.Worker;

public sealed class SyncOptions
{
    public const string Section = "Sync";

    /// <summary>How often a sync cycle runs.</summary>
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>
    /// Re-read this many minutes before the watermark each run. Catches rows that were
    /// committed late with an earlier timestamp. Safe because the merge is idempotent.
    /// </summary>
    public int LookbackMinutes { get; set; } = 5;

    /// <summary>Rows per SqlBulkCopy batch into staging.</summary>
    public int BatchSize { get; set; } = 5000;

    public double DuplicateThreshold { get; set; } = 0.92;

    public int ReportingRefreshMinutes { get; set; } = 5;

    /// <summary>
    /// Days of staging rows to keep. Staging is the largest table (every look-back re-stages rows), and
    /// replays read dead-letter payloads rather than staging, so two days is plenty for auditing a recent run.
    /// </summary>
    public int StagingRetentionDays { get; set; } = 2;

    /// <summary>Days of successful sync runs to keep in ops.SyncRun. Must be longer than StagingRetentionDays.</summary>
    public int RunHistorySucceededDays { get; set; } = 90;

    /// <summary>Days of failed and SucceededWithErrors runs to keep: they're what investigations look back at.</summary>
    public int RunHistoryOtherDays { get; set; } = 365;

    /// <summary>How often the SQL health snapshot behind the dead-letter and reconciliation gauges is read.</summary>
    public int HealthSnapshotMinutes { get; set; } = 2;
}

/// <summary>
/// The finance billing feed: Firm A's finance system drops a nightly XML export of bills on an SFTP server.
/// Off by default, so the worker runs without an SFTP server; docker-compose turns it on.
/// </summary>
public sealed class BillingFeedOptions
{
    public const string Section = "BillingFeed";

    public bool Enabled { get; set; }

    /// <summary>The hub's name for this source (dead letters, runs, metrics).</summary>
    public string Source { get; set; } = SyncHub.Core.Models.SourceSystems.FirmABilling;

    /// <summary>The source whose matters these bills belong to.</summary>
    public string MatterSource { get; set; } = SyncHub.Core.Models.SourceSystems.FirmA;

    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 2222;
    public string Username { get; set; } = "finance";

    /// <summary>From user secrets or the environment, never appsettings.json. Ignored when a private key is set.</summary>
    public string Password { get; set; } = "";

    /// <summary>Key-based sign-in (what production would use). Takes precedence over the password.</summary>
    public string? PrivateKeyPath { get; set; }

    /// <summary>
    /// The server's expected SHA-256 host key fingerprint (as <c>ssh-keygen -lf</c> prints it, with or without
    /// "SHA256:"). Set it in production so a server pretending to be finance's is refused. Empty means any key
    /// is accepted with a warning, which is only acceptable for the local Docker server.
    /// </summary>
    public string? HostKeySha256 { get; set; }

    /// <summary>Where finance drops exports. Only *.xml files are read: finance writes *.tmp and renames when complete.</summary>
    public string IncomingPath { get; set; } = "/incoming";

    /// <summary>Loaded (and duplicate) files are moved here, with a timestamp added to the name.</summary>
    public string ArchivePath { get; set; } = "/archive";

    /// <summary>Rejected files are moved here for finance to fix and send again.</summary>
    public string FailedPath { get; set; } = "/failed";

    /// <summary>Files bigger than this aren't downloaded: they're moved to the failed folder for a person to look at.</summary>
    public long MaxFileSizeBytes { get; set; } = 50L * 1024 * 1024;

    public int TimeoutSeconds { get; set; } = 30;
}

public sealed class FirmBOptions
{
    public const string Section = "FirmB";

    public string BaseUrl { get; set; } = "http://localhost:5070/";
    public string ApiKey { get; set; } = "";
    public int PageSize { get; set; } = 500;
}
