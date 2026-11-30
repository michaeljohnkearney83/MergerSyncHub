using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SyncHub.Core.Mapping;
using SyncHub.Core.Models;
using SyncHub.Core.Sources.Billing;
using SyncHub.Worker.Data;
using SyncHub.Worker.Sources;

namespace SyncHub.Worker.Pipeline;

/// <summary>
/// Loads Firm A finance's nightly bill exports from SFTP. Each file is one sync run:
///   download -> already loaded? -> read and check the file -> map each bill -> bulk stage -> merge -> record -> archive.
///
/// Two levels of failure, on purpose:
///   * File level (not XML, breaks the schema, control totals don't match): the whole file is rejected and
///     moved to the failed folder. Loading part of a broken export would give finance wrong totals.
///   * Bill level (a total that doesn't add up, an unknown matter): that bill becomes a dead letter and the rest
///     of the file loads, exactly like a bad client or matter.
///
/// Safe to repeat: a file's SHA-256 is recorded once it has loaded, so the same content is never loaded twice
/// (even renamed), and the merge is idempotent anyway, so a crash between the merge and the ledger is harmless.
/// The file is only moved after the database work is done; if anything fails first, it stays in the incoming
/// folder and the next cycle tries again.
/// </summary>
public sealed class BillingFeedService(
    IBillingFileStore files,
    SyncHubRepository repository,
    BillMapper mapper,
    IOptions<BillingFeedOptions> options,
    SyncMetrics metrics,
    TimeProvider clock,
    ILogger<BillingFeedService> logger)
{
    /// <summary>
    /// One pass of the feed: re-queues orphan bills whose matter has now arrived, then loads every waiting file,
    /// oldest first. Does nothing when <c>BillingFeed:Enabled</c> is false.
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var settings = options.Value;
        if (!settings.Enabled) return;
        metrics.TrackFileSource(settings.Source);

        var requeued = await repository.RequeueOrphanBillsAsync(settings.Source, settings.MatterSource);
        if (requeued > 0)
            logger.LogInformation("{Count} orphan bill(s) queued for replay: their matters have arrived", requeued);

        foreach (var file in await files.ListIncomingAsync(ct))
            await ProcessFileAsync(file, settings, ct);
    }

    /// <summary>Loads one export file as one sync run, or rejects it whole. Throws (leaving the file where it is) if the database or SFTP fails part-way.</summary>
    private async Task ProcessFileAsync(RemoteFile file, BillingFeedOptions settings, CancellationToken ct)
    {
        var source = settings.Source;
        var correlationId = Guid.NewGuid();
        using var _ = logger.BeginScope(new Dictionary<string, object>
        {
            ["Source"] = source,
            ["CorrelationId"] = correlationId,
            ["FileName"] = file.Name
        });

        if (file.SizeBytes > settings.MaxFileSizeBytes)
        {
            var reason = $"File is {file.SizeBytes:N0} bytes; the limit is {settings.MaxFileSizeBytes:N0}. Not downloaded.";
            // Warning, not Error: bad input is expected and the BillingFileRejected alert covers it.
            // Error is kept for loads that fail on our side.
            logger.LogWarning("Billing file {FileName} rejected: {Reason}", file.Name, reason);
            await repository.RecordFileIngestAsync(new FileIngestRecord(source, file.Name, null, file.SizeBytes, null, "Rejected", Error: reason));
            await files.MoveToFailedAsync(file, ct);
            metrics.FileProcessed(source, "rejected");
            return;
        }

        var content = await files.DownloadAsync(file, ct);
        var hash = SHA256.HashData(content);

        if (await repository.IsFileLoadedAsync(source, hash))
        {
            // Same content as a file already loaded (finance re-sent it, or we crashed after loading but
            // before archiving). Nothing to load: just move it out of the way.
            logger.LogWarning("Billing file {FileName} has already been loaded (same content); archiving it without loading", file.Name);
            await files.ArchiveAsync(file, ct);
            metrics.FileProcessed(source, "duplicate");
            return;
        }

        var started = clock.GetTimestamp();
        var runId = await repository.StartRunAsync(source, "Scheduled", correlationId);
        logger.LogInformation("Billing file {FileName} ({SizeBytes} bytes): sync run {SyncRunId} started", file.Name, content.Length, runId);

        try
        {
            using var stream = new MemoryStream(content, writable: false);
            var export = BillExportReader.Read(stream);

            if (!export.IsAccepted)
            {
                await RejectFileAsync(file, content.Length, hash, runId, export, ct);
                return;
            }

            var (staged, failed) = await MapAsync(runId, file, export.Bills);
            var stagedCount = await repository.BulkStageBillsAsync(runId, staged, ct);
            var merge = await repository.MergeBillsAsync(runId);
            var rejected = failed + merge.Failed;

            await repository.SaveEntityResultAsync(runId, new EntitySyncResult(
                Entities.Bill, SourceTotal: null, export.Bills.Count, stagedCount, merge.Inserted, merge.Updated, rejected));
            await repository.RecordFileIngestAsync(new FileIngestRecord(
                source, file.Name, hash, content.Length, runId, "Loaded", export.Header!.ExportId, export.Header.DeclaredBillCount,
                BillsRead: export.Bills.Count, BillsLoaded: stagedCount - merge.Failed, BillsRejected: rejected));

            var status = rejected > 0 ? "SucceededWithErrors" : "Succeeded";
            await repository.CompleteRunAsync(runId, status, null);

            metrics.RecordsRead(source, Entities.Bill, export.Bills.Count);
            metrics.RecordsMerged(source, Entities.Bill, merge.Inserted, merge.Updated);
            if (merge.Failed > 0) metrics.RecordsRejected(source, Entities.Bill, "OrphanBill", merge.Failed);
            metrics.FileProcessed(source, "loaded");

            logger.LogInformation(
                "Billing file {FileName} ({ExportId}): read {Read}, inserted {Inserted}, updated {Updated}, rejected {Rejected} in {Elapsed:N1}s",
                file.Name, export.Header.ExportId, export.Bills.Count, merge.Inserted, merge.Updated, rejected,
                clock.GetElapsedTime(started).TotalSeconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await repository.CompleteRunAsync(runId, "Failed", "Cancelled because the service is stopping.");
            throw;
        }
        catch (Exception ex)
        {
            // Leave the file in the incoming folder: the next cycle tries it again.
            logger.LogError(ex, "Billing file {FileName} failed to load in sync run {SyncRunId}; it will be retried", file.Name, runId);
            await repository.CompleteRunAsync(runId, "Failed", Truncate($"{file.Name}: {ex.Message}", 4000));
            throw;
        }

        await ArchiveAsync(file, ct);
    }

    /// <summary>Maps each bill, dead-lettering the ones that break a rule.</summary>
    /// <returns>The bills ready to stage, and how many were rejected.</returns>
    private async Task<(List<StagedBill> Staged, int Failed)> MapAsync(long runId, RemoteFile file, IReadOnlyList<BillRecord> bills)
    {
        var staged = new List<StagedBill>(bills.Count);
        var failed = 0;
        for (var i = 0; i < bills.Count; i++)
        {
            var bill = bills[i];
            // A bill with no number still needs a stable key for its dead letter: the file and its position.
            var key = Text.Clean(bill.BillNumber, 50) ?? Truncate($"{file.Name}#{i + 1}", 50);
            var payload = JsonSerializer.Serialize(bill, SyncJson.Options);
            var result = mapper.MapBill(key, payload);

            if (result.IsSuccess)
            {
                staged.Add(result.Value! with { SourceFile = file.Name });
                continue;
            }

            failed++;
            metrics.RecordsRejected(mapper.Source, Entities.Bill, result.ErrorType!);
            logger.LogWarning("Bill {SourceKey} rejected: {ErrorType} - {Message}", key, result.ErrorType, result.ErrorMessage);
            await repository.UpsertDeadLetterAsync(runId, mapper.Source, Entities.Bill, key, result.ErrorType!, result.ErrorMessage!, payload);
        }
        return (staged, failed);
    }

    /// <summary>Records a file that failed the file-level checks, fails its run, and moves it to the failed folder.</summary>
    private async Task RejectFileAsync(RemoteFile file, long size, byte[] hash, long runId, BillExportFile export, CancellationToken ct)
    {
        var source = options.Value.Source;
        logger.LogWarning("Billing file {FileName} rejected: {Reason}", file.Name, export.RejectionReason);
        await repository.RecordFileIngestAsync(new FileIngestRecord(
            source, file.Name, hash, size, runId, "Rejected", export.Header?.ExportId, export.Header?.DeclaredBillCount,
            Error: export.RejectionReason));
        await repository.CompleteRunAsync(runId, "Failed", Truncate($"File {file.Name} rejected: {export.RejectionReason}", 4000));
        await files.MoveToFailedAsync(file, ct);
        metrics.FileProcessed(source, "rejected");
    }

    /// <summary>
    /// Moves a loaded file to the archive. The load is already committed and recorded, so a failure here is
    /// only logged: next cycle the file is recognised as a duplicate and archived then.
    /// </summary>
    private async Task ArchiveAsync(RemoteFile file, CancellationToken ct)
    {
        try
        {
            var archived = await files.ArchiveAsync(file, ct);
            logger.LogInformation("Billing file {FileName} archived to {ArchivedPath}", file.Name, archived);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Billing file {FileName} loaded but could not be archived; it will be archived as a duplicate next cycle", file.Name);
        }
    }

    /// <summary>Shortens text to a column's maximum length.</summary>
    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
