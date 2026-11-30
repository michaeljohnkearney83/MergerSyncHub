using Microsoft.Extensions.Options;
using SyncHub.Core.Matching;
using SyncHub.Core.Models;
using SyncHub.Core.Sources.Billing;
using SyncHub.Worker.Data;

namespace SyncHub.Worker.Pipeline;

/// <summary>
/// Replays dead letters that a support analyst queued from the dashboard (or that were
/// queued automatically because the client they were waiting for has arrived).
/// The stored payload goes through the same mapper and merge as live data.
/// </summary>
public sealed class ReplayService(
    SyncHubRepository repository, MapperRegistry mappers, BillMapper bills, SyncMetrics metrics, ILogger<ReplayService> logger)
{
    /// <summary>
    /// Replays everything queued, one replay run per source: maps each stored payload again, stages, merges
    /// with newer-wins on, and records outcomes. Clients and matters replay together (clients first, so an
    /// orphan matter can find a client replayed alongside it); bills from the finance feed have their own path.
    /// A shutdown completes the run as failed instead of leaving it Running.
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var queue = await repository.GetReplayQueueAsync();
        if (queue.Count == 0) return;

        foreach (var group in queue.GroupBy(i => i.Source))
        {
            var correlationId = Guid.NewGuid();
            using var _ = logger.BeginScope(new Dictionary<string, object>
            {
                ["Source"] = group.Key,
                ["CorrelationId"] = correlationId
            });

            var items = group.ToList();
            var runId = await repository.StartRunAsync(group.Key, "Replay", correlationId);
            logger.LogInformation("Replay run {SyncRunId}: {Count} item(s)", runId, items.Count);

            try
            {
                var failed = group.Key == bills.Source
                    ? await ReplayBillsAsync(runId, items, ct)
                    : await ReplayClientsAndMattersAsync(runId, group.Key, items, ct);

                var status = failed > 0 ? "SucceededWithErrors" : "Succeeded";
                await repository.CompleteRunAsync(runId, status, null);
                metrics.ReplayCompleted(group.Key, status);
                logger.LogInformation("Replay run {SyncRunId} finished: {Status} ({Failed} still failing)", runId, status, failed);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Close the run on shutdown too, or it stays 'Running' for ever (and trips SyncRunStuck).
                await repository.CompleteRunAsync(runId, "Failed", "Cancelled because the service is stopping.");
                metrics.ReplayCompleted(group.Key, "Failed");
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Replay run {SyncRunId} failed", runId);
                await repository.CompleteRunAsync(runId, "Failed", ex.Message.Length > 4000 ? ex.Message[..4000] : ex.Message);
                metrics.ReplayCompleted(group.Key, "Failed");
            }
        }
    }

    /// <summary>Replays queued clients and matters for one source: clients are merged first so orphan matters can find them.</summary>
    /// <returns>How many items still fail.</returns>
    private async Task<int> ReplayClientsAndMattersAsync(long runId, string source, IReadOnlyList<ReplayItem> items, CancellationToken ct)
    {
        var mapper = mappers.For(source);
        var clients = new List<StagedClient>();
        var matters = new List<StagedMatter>();
        int clientFailed = 0, matterFailed = 0;

        foreach (var item in items)
        {
            if (item.Entity == Entities.Client)
            {
                var r = mapper.MapClient(item.SourceKey, item.Payload);
                if (r.IsSuccess) clients.Add(r.Value!);
                else { clientFailed++; await FailAgainAsync(runId, item, r.ErrorType!, r.ErrorMessage!); }
            }
            else
            {
                var r = mapper.MapMatter(item.SourceKey, item.Payload);
                if (r.IsSuccess) matters.Add(r.Value!);
                else { matterFailed++; await FailAgainAsync(runId, item, r.ErrorType!, r.ErrorMessage!); }
            }
        }

        // Stage and merge clients before matters so an orphan can find its client in the same replay
        var stagedClients = await repository.BulkStageClientsAsync(runId, clients, ct);
        var clientMerge = await repository.MergeAsync(Entities.Client, runId, isReplay: true);
        var stagedMatters = await repository.BulkStageMattersAsync(runId, matters, ct);
        var matterMerge = await repository.MergeAsync(Entities.Matter, runId, isReplay: true);

        var clientCount = items.Count(i => i.Entity == Entities.Client);
        var matterCount = items.Count - clientCount;
        await repository.SaveEntityResultAsync(runId, new EntitySyncResult(Entities.Client, null, clientCount,
            stagedClients, clientMerge.Inserted, clientMerge.Updated, clientFailed + clientMerge.Failed));
        await repository.SaveEntityResultAsync(runId, new EntitySyncResult(Entities.Matter, null, matterCount,
            stagedMatters, matterMerge.Inserted, matterMerge.Updated, matterFailed + matterMerge.Failed));

        metrics.RecordsReplayed(source, Entities.Client, "resolved", stagedClients);
        metrics.RecordsReplayed(source, Entities.Client, "failed_again", clientFailed);
        metrics.RecordsReplayed(source, Entities.Matter, "resolved", stagedMatters - matterMerge.Failed);
        metrics.RecordsReplayed(source, Entities.Matter, "failed_again", matterFailed + matterMerge.Failed);
        return clientFailed + matterFailed + matterMerge.Failed;
    }

    /// <summary>
    /// Replays queued bills from the finance feed: the same mapper and merge as a live file. A bill dead-lettered
    /// without a bill number (key "file#position") is tracked under its number once support adds one, so its old
    /// dead letter is closed here rather than left in the queue.
    /// </summary>
    /// <returns>How many bills still fail.</returns>
    private async Task<int> ReplayBillsAsync(long runId, IReadOnlyList<ReplayItem> items, CancellationToken ct)
    {
        var staged = new List<StagedBill>();
        var failed = 0;

        foreach (var item in items)
        {
            var r = bills.MapBill(item.SourceKey, item.Payload);
            if (!r.IsSuccess) { failed++; await FailAgainAsync(runId, item, r.ErrorType!, r.ErrorMessage!); continue; }

            staged.Add(r.Value!);
            if (r.Value!.SourceBillKey != item.SourceKey)
                await repository.SupersedeDeadLetterAsync(item.DeadLetterId,
                    $"Replayed as bill {r.Value.SourceBillKey} in sync run {runId}; any further problem shows under that bill number.");
        }

        var stagedCount = await repository.BulkStageBillsAsync(runId, staged, ct);
        var merge = await repository.MergeBillsAsync(runId);
        await repository.SaveEntityResultAsync(runId, new EntitySyncResult(Entities.Bill, null, items.Count,
            stagedCount, merge.Inserted, merge.Updated, failed + merge.Failed));

        metrics.RecordsReplayed(bills.Source, Entities.Bill, "resolved", stagedCount - merge.Failed);
        metrics.RecordsReplayed(bills.Source, Entities.Bill, "failed_again", failed + merge.Failed);
        return failed + merge.Failed;
    }

    /// <summary>Logs a replayed record that still fails, and updates its dead letter with the new error.</summary>
    private Task FailAgainAsync(long runId, ReplayItem item, string errorType, string message)
    {
        logger.LogWarning("Replay of {Entity} {SourceKey} failed again: {ErrorType} - {Message}",
            item.Entity, item.SourceKey, errorType, message);
        return repository.UpsertDeadLetterAsync(runId, item.Source, item.Entity, item.SourceKey, errorType, message, item.Payload);
    }
}

public sealed class DuplicateDetectionService(
    SyncHubRepository repository, IOptions<SyncOptions> options, ILogger<DuplicateDetectionService> logger)
{
    /// <summary>Scores all clients for likely duplicates and saves new pairs for a data steward to review.</summary>
    public async Task RunAsync()
    {
        var clients = await repository.GetClientsForMatchingAsync();
        var candidates = new DuplicateDetector(options.Value.DuplicateThreshold).FindCandidates(clients);
        var newCount = await repository.SaveMatchCandidatesAsync(candidates);
        if (newCount > 0)
            logger.LogInformation("Duplicate detection: {New} new possible duplicate(s) for review ({Total} scored)",
                newCount, candidates.Count);
    }
}

/// <summary>
/// Reads state that only lives in SQL (open dead letters, reconciliation, stuck runs) every
/// HealthSnapshotMinutes and hands it to SyncMetrics as gauges. Reconciliation counts core.Client
/// and core.Matter, so it runs on an interval rather than every cycle.
/// </summary>
public sealed class HealthSnapshotService(
    SyncHubRepository repository, SyncMetrics metrics, IOptions<SyncOptions> options, TimeProvider clock)
{
    private DateTimeOffset _last = DateTimeOffset.MinValue;

    /// <summary>Reads a new health snapshot if <c>Sync:HealthSnapshotMinutes</c> has passed since the last one; otherwise does nothing.</summary>
    public async Task RefreshIfDueAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromMinutes(options.Value.HealthSnapshotMinutes);
        var now = clock.GetUtcNow();
        if (now - _last < interval) return;

        var snapshot = await repository.GetHealthSnapshotAsync(now, ct);
        // Stale after three missed refreshes: the gauges then disappear rather than show old values.
        metrics.HealthObserved(snapshot, maxAge: interval * 3);
        _last = now;
    }
}

/// <summary>Refreshes the reporting star schema and purges old staging rows, each on its own interval.</summary>
public sealed class HousekeepingService(
    SyncHubRepository repository, IOptions<SyncOptions> options, TimeProvider clock, ILogger<HousekeepingService> logger)
{
    private DateTimeOffset _lastReportingRefresh = DateTimeOffset.MinValue;
    private DateTimeOffset _lastPurge = DateTimeOffset.MinValue;

    /// <summary>Reloads the reporting star schema if <c>Sync:ReportingRefreshMinutes</c> has passed; otherwise does nothing.</summary>
    public async Task RefreshReportingIfDueAsync()
    {
        var now = clock.GetUtcNow();
        if (now - _lastReportingRefresh < TimeSpan.FromMinutes(options.Value.ReportingRefreshMinutes)) return;

        await repository.LoadReportingAsync();
        _lastReportingRefresh = now;
        logger.LogInformation("Reporting star schema refreshed");
    }

    /// <summary>
    /// At most once a day: purges staging rows older than <c>Sync:StagingRetentionDays</c>, then old run history
    /// (<c>Sync:RunHistorySucceededDays</c> / <c>Sync:RunHistoryOtherDays</c>). Staging goes first, and run history
    /// is always kept at least a day longer, because the staging purge finds its cut-off from ops.SyncRun.
    /// </summary>
    public async Task PurgeOldDataIfDueAsync()
    {
        var now = clock.GetUtcNow();
        if (now - _lastPurge < TimeSpan.FromHours(24)) return;

        var settings = options.Value;
        await repository.PurgeStagingAsync(settings.StagingRetentionDays);

        var keepSucceeded = Math.Max(settings.RunHistorySucceededDays, settings.StagingRetentionDays + 1);
        var keepOther = Math.Max(settings.RunHistoryOtherDays, keepSucceeded);
        var runsPurged = await repository.PurgeRunHistoryAsync(keepSucceeded, keepOther);

        _lastPurge = now;
        logger.LogInformation(
            "Purged staging older than {StagingDays} days and {RunsPurged} sync run(s) past retention ({SucceededDays} days succeeded, {OtherDays} days failed)",
            settings.StagingRetentionDays, runsPurged, keepSucceeded, keepOther);
    }
}
