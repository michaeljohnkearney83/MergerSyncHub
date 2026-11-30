using Microsoft.Extensions.Options;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace SyncHub.Worker.Sources;

/// <summary>A file waiting on the remote server.</summary>
public sealed record RemoteFile(string Name, string FullPath, long SizeBytes, DateTime LastWriteUtc);

/// <summary>
/// Where finance's export files arrive. An interface so the feed's logic doesn't depend on SFTP itself:
/// the same service would work against Azure Blob Storage or a file share.
/// </summary>
public interface IBillingFileStore
{
    /// <summary>Export files waiting to be loaded, oldest first. Only complete files (*.xml) are listed.</summary>
    Task<IReadOnlyList<RemoteFile>> ListIncomingAsync(CancellationToken ct);

    /// <summary>Downloads a file's content into memory.</summary>
    Task<byte[]> DownloadAsync(RemoteFile file, CancellationToken ct);

    /// <summary>Moves a loaded (or duplicate) file to the archive folder.</summary>
    /// <returns>The file's new path.</returns>
    Task<string> ArchiveAsync(RemoteFile file, CancellationToken ct);

    /// <summary>Moves a rejected file to the failed folder, for finance to fix and send again.</summary>
    /// <returns>The file's new path.</returns>
    Task<string> MoveToFailedAsync(RemoteFile file, CancellationToken ct);
}

/// <summary>
/// Finance's SFTP server, through SSH.NET. One connection per sync cycle: opened on first use, closed when
/// the cycle's DI scope ends.
/// </summary>
public sealed class SftpBillingFileStore(
    IOptions<BillingFeedOptions> options, TimeProvider clock, ILogger<SftpBillingFileStore> logger)
    : IBillingFileStore, IDisposable
{
    // Warn once per process, not once a minute, that the host key isn't being checked
    private static int _unverifiedHostKeyWarned;

    private SftpClient? _client;

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RemoteFile>> ListIncomingAsync(CancellationToken ct)
    {
        var client = await ClientAsync(ct);
        var files = new List<RemoteFile>();
        await foreach (var entry in client.ListDirectoryAsync(options.Value.IncomingPath, ct))
        {
            // Finance writes "x.xml.tmp" and renames it to "x.xml" when it's complete. Reading only *.xml
            // means a file is never picked up half-written. The control totals are the second line of defence.
            if (entry.IsRegularFile && entry.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                files.Add(new RemoteFile(entry.Name, entry.FullName, entry.Length, entry.LastWriteTimeUtc));
        }
        return files.OrderBy(f => f.LastWriteUtc).ThenBy(f => f.Name, StringComparer.Ordinal).ToList();
    }

    /// <inheritdoc/>
    public async Task<byte[]> DownloadAsync(RemoteFile file, CancellationToken ct)
    {
        var client = await ClientAsync(ct);
        using var buffer = new MemoryStream(capacity: (int)Math.Min(file.SizeBytes, int.MaxValue));
        await client.DownloadFileAsync(file.FullPath, buffer, ct);
        return buffer.ToArray();
    }

    /// <inheritdoc/>
    public Task<string> ArchiveAsync(RemoteFile file, CancellationToken ct) => MoveAsync(file, options.Value.ArchivePath, ct);

    /// <inheritdoc/>
    public Task<string> MoveToFailedAsync(RemoteFile file, CancellationToken ct) => MoveAsync(file, options.Value.FailedPath, ct);

    /// <summary>Closes the SFTP connection at the end of the cycle.</summary>
    public void Dispose() => _client?.Dispose();

    /// <summary>
    /// Renames the file into <paramref name="folder"/> with a UTC timestamp added, e.g. bills-20261130.20261201T020015Z.xml.
    /// The timestamp keeps every version: finance can send a corrected file with the same name.
    /// </summary>
    private async Task<string> MoveAsync(RemoteFile file, string folder, CancellationToken ct)
    {
        var client = await ClientAsync(ct);
        var stamp = clock.GetUtcNow().UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var target = $"{folder.TrimEnd('/')}/{Path.GetFileNameWithoutExtension(file.Name)}.{stamp}{Path.GetExtension(file.Name)}";
        await client.RenameFileAsync(file.FullPath, target, ct);
        return target;
    }

    /// <summary>Connects on first use, with key or password sign-in and host key verification.</summary>
    private async Task<SftpClient> ClientAsync(CancellationToken ct)
    {
        if (_client is { IsConnected: true }) return _client;

        var settings = options.Value;
        AuthenticationMethod auth = !string.IsNullOrWhiteSpace(settings.PrivateKeyPath)
            ? new PrivateKeyAuthenticationMethod(settings.Username, new PrivateKeyFile(settings.PrivateKeyPath))
            : new PasswordAuthenticationMethod(settings.Username, settings.Password);
        var connection = new ConnectionInfo(settings.Host, settings.Port, settings.Username, auth)
        {
            Timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds)
        };

        _client?.Dispose();
        _client = new SftpClient(connection);
        _client.HostKeyReceived += (_, e) => VerifyHostKey(e, settings);
        await _client.ConnectAsync(ct);
        return _client;
    }

    /// <summary>
    /// Trusts the server only if its key matches the configured fingerprint. Without this check a server on the
    /// network pretending to be finance's would receive our credentials and could feed us fake bills.
    /// </summary>
    private void VerifyHostKey(HostKeyEventArgs e, BillingFeedOptions settings)
    {
        var expected = settings.HostKeySha256?.Trim();
        if (string.IsNullOrEmpty(expected))
        {
            e.CanTrust = true;
            if (Interlocked.Exchange(ref _unverifiedHostKeyWarned, 1) == 0)
                logger.LogWarning(
                    "SFTP host key for {Host} is not being verified (BillingFeed:HostKeySha256 is empty). Its fingerprint is " +
                    "SHA256:{Fingerprint}. Set it in production.", settings.Host, e.FingerPrintSHA256);
            return;
        }

        // Accept "SHA256:abc..." or "abc..." and ignore base64 padding, so it can be pasted from ssh-keygen
        var normalised = (expected.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase) ? expected[7..] : expected).TrimEnd('=');
        e.CanTrust = string.Equals(normalised, e.FingerPrintSHA256.TrimEnd('='), StringComparison.Ordinal);
        if (!e.CanTrust)
            logger.LogError("SFTP host key for {Host} does not match BillingFeed:HostKeySha256: refusing to connect. " +
                            "The server presented SHA256:{Fingerprint}.", settings.Host, e.FingerPrintSHA256);
    }
}
