using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using SyncHub.Worker.Data;

namespace SyncHub.Worker.Pipeline;

/// <summary>
/// Business metrics for the sync engine, published on the "SyncHub.Worker" meter.
///
/// Why these and not more: each one answers a question support is actually asked.
///   * Is data flowing?            synchub.sync.time_since_success (the SyncStale alert)
///   * Are runs failing?           synchub.sync.runs by outcome
///   * Is the data any good?       synchub.records.rejected / synchub.records.read
///   * How much is changing?       synchub.records.merged by operation
///   * Is it getting slower?       synchub.sync.duration
///   * Which step broke the cycle? synchub.cycle.step_failures by step
///   * Did queued fixes go through? synchub.replay.runs / synchub.replay.records by outcome
///   * Is the exception queue growing or ageing? synchub.deadletters.open / .oldest_open_age
///   * Do source and hub counts disagree? synchub.reconciliation.unexplained
///   * Did a run die half-way?     synchub.sync.stuck_runs
///   * Did last night's finance file arrive?  synchub.files.time_since_last_loaded (the BillingFileMissing alert)
///   * Was a finance file rejected?           synchub.files.processed by outcome (loaded, rejected, duplicate)
///
/// File feeds get their own time-since gauge rather than synchub.sync.time_since_success: a nightly
/// file is "late" after a day, not after ten minutes, so it needs its own threshold.
///
/// The last three come from SQL (ops.usp_GetHealthSnapshot), read by HealthSnapshotService every
/// few minutes and kept here as a snapshot. Gauge callbacks run on the exporter's thread every 15s,
/// so they only read the snapshot; they never query the database themselves.
///
/// Labels are deliberately low-cardinality (source, entity, outcome, error type, step).
/// Record keys, run ids and correlation ids belong in logs, never in metric labels:
/// every distinct label value is a new time series in Prometheus.
/// </summary>
public sealed class SyncMetrics
{
    public const string MeterName = "SyncHub.Worker";

    private readonly Counter<long> _runs;
    private readonly Histogram<double> _runDuration;
    private readonly Counter<long> _read;
    private readonly Counter<long> _merged;
    private readonly Counter<long> _rejected;
    private readonly Counter<long> _stepFailures;
    private readonly Histogram<double> _cycleDuration;
    private readonly Counter<long> _replayRuns;
    private readonly Counter<long> _replayed;
    private readonly Counter<long> _files;

    // Last file loaded per file-feed source, seeded with the start time like _lastSuccess.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastFileLoaded = new();

    // Latest SQL health snapshot, swapped atomically. Ignored once it is older than _snapshotMaxAge,
    // so a worker that can no longer reach SQL stops reporting stale "all clear" values.
    private volatile HealthSnapshot? _health;
    private TimeSpan _snapshotMaxAge = TimeSpan.FromMinutes(15);

    // Last successful run per source. Seeded with the start time, so a source that has
    // never succeeded since start-up still shows a growing gap and can trip the alert.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastSuccess = new();
    private readonly TimeProvider _clock;
    private readonly DateTimeOffset _startedAt;

    public SyncMetrics(IMeterFactory meterFactory, TimeProvider clock)
    {
        _clock = clock;
        _startedAt = clock.GetUtcNow();
        var meter = meterFactory.Create(MeterName);

        _runs = meter.CreateCounter<long>("synchub.sync.runs", "{run}", "Sync runs, by source and outcome.");
        _runDuration = meter.CreateHistogram<double>("synchub.sync.duration", "s", "Time to sync one source.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120] });
        _read = meter.CreateCounter<long>("synchub.records.read", "{record}", "Records read from a source.");
        _merged = meter.CreateCounter<long>("synchub.records.merged", "{record}", "Records inserted or updated in core.");
        _rejected = meter.CreateCounter<long>("synchub.records.rejected", "{record}", "Records sent to the dead-letter queue.");
        _stepFailures = meter.CreateCounter<long>("synchub.cycle.step_failures", "{failure}", "Cycle steps that threw.");
        _cycleDuration = meter.CreateHistogram<double>("synchub.cycle.duration", "s", "Time for one full cycle.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.5, 1, 2.5, 5, 10, 30, 60, 120, 300] });

        meter.CreateObservableGauge("synchub.sync.time_since_success", ObserveTimeSinceSuccess, "s",
            "Seconds since the last successful sync of each source.");

        // Kept separate from synchub.sync.runs on purpose: a successful replay must not reset
        // time_since_success and hide a scheduled sync that has stopped.
        _replayRuns = meter.CreateCounter<long>("synchub.replay.runs", "{run}", "Replay runs, by source and outcome.");
        _replayed = meter.CreateCounter<long>("synchub.replay.records", "{record}",
            "Replayed dead letters, by outcome: resolved or failed_again.");

        _files = meter.CreateCounter<long>("synchub.files.processed", "{file}",
            "Files from a file feed, by outcome: loaded, rejected or duplicate.");
        meter.CreateObservableGauge("synchub.files.time_since_last_loaded", ObserveTimeSinceFileLoaded, "s",
            "Seconds since a file feed last loaded a file.");

        meter.CreateObservableGauge("synchub.deadletters.open",
            () => FromSnapshot(h => h.DeadLetters.Select(d => new Measurement<int>(d.OpenCount,
                Tag("source", d.Source), Tag("entity", d.Entity), Tag("error_type", d.ErrorType)))),
            "{dead_letter}", "Open dead letters (New or ReplayRequested).");
        meter.CreateObservableGauge("synchub.deadletters.oldest_open_age",
            () => FromSnapshot(h => h.DeadLetters
                .GroupBy(d => (d.Source, d.Entity))
                .Select(g => new Measurement<int>(g.Max(d => d.OldestAgeSeconds),
                    Tag("source", g.Key.Source), Tag("entity", g.Key.Entity))),
                emptySeries: ZeroPerSource),
            "s", "Age of the oldest open dead letter.");
        meter.CreateObservableGauge("synchub.reconciliation.unexplained",
            () => FromSnapshot(h => h.Reconciliation.Select(r => new Measurement<int>(r.Unexplained,
                Tag("source", r.Source), Tag("entity", r.Entity)))),
            "{record}", "SourceTotal - InHub - Open - Ignored. Non-zero means the dashboard shows Investigate.");
        meter.CreateObservableGauge("synchub.sync.stuck_runs",
            () => FromSnapshot(h => h.StuckRuns.Select(r => new Measurement<int>(r.StuckRuns,
                Tag("source", r.Source), Tag("run_type", r.RunType))),
                emptySeries: ZeroPerSource),
            "{run}", "Runs still 'Running' 30+ minutes after they started.");
    }

    /// <summary>Stores the latest SQL health snapshot for the dead-letter, reconciliation and stuck-run gauges.</summary>
    /// <param name="maxAge">After this, the snapshot is treated as stale and those gauges report nothing.</param>
    /// <param name="snapshot">Open dead letters, stuck runs and reconciliation, as read from SQL.</param>
    public void HealthObserved(HealthSnapshot snapshot, TimeSpan maxAge)
    {
        _snapshotMaxAge = maxAge;
        _health = snapshot;
    }

    /// <summary>Counts a finished replay run. Kept apart from scheduled runs so it never resets time-since-success.</summary>
    public void ReplayCompleted(string source, string outcome) =>
        _replayRuns.Add(1, new TagList { { "source", source }, { "outcome", outcome } });

    /// <summary>Counts replayed records by outcome: <c>resolved</c> or <c>failed_again</c>. Zero counts are skipped.</summary>
    public void RecordsReplayed(string source, string entity, string outcome, int count)
    {
        if (count > 0)
            _replayed.Add(count, new TagList { { "source", source }, { "entity", entity }, { "outcome", outcome } });
    }

    /// <summary>Call once per source at start-up so its gauge exists before the first run finishes.</summary>
    public void TrackSource(string source) => _lastSuccess.TryAdd(source, _startedAt);

    /// <summary>
    /// Counts a finished scheduled run and records its duration. A <c>Succeeded</c> or <c>SucceededWithErrors</c>
    /// run resets time-since-success for the source (the watermark moved, so data is flowing).
    /// </summary>
    public void RunCompleted(string source, string outcome, TimeSpan elapsed)
    {
        var tags = new TagList { { "source", source }, { "outcome", outcome } };
        _runs.Add(1, tags);
        _runDuration.Record(elapsed.TotalSeconds, tags);

        // "SucceededWithErrors" still moved the watermark, so data is flowing.
        if (outcome is "Succeeded" or "SucceededWithErrors")
            _lastSuccess[source] = _clock.GetUtcNow();
        else
            _lastSuccess.TryAdd(source, _startedAt);
    }

    /// <summary>Starts the time-since-last-file gauge for a file feed, so a feed that never delivers still trips the alert.</summary>
    public void TrackFileSource(string source) => _lastFileLoaded.TryAdd(source, _startedAt);

    /// <summary>Counts a processed file. A <c>loaded</c> file resets time-since-last-loaded for its source.</summary>
    /// <param name="outcome"><c>loaded</c>, <c>rejected</c> or <c>duplicate</c>.</param>
    /// <param name="source">The file feed's source name.</param>
    public void FileProcessed(string source, string outcome)
    {
        _files.Add(1, new TagList { { "source", source }, { "outcome", outcome } });
        if (outcome == "loaded")
            _lastFileLoaded[source] = _clock.GetUtcNow();
    }

    /// <summary>Counts records read from a source in one run.</summary>
    public void RecordsRead(string source, string entity, int count) =>
        _read.Add(count, new TagList { { "source", source }, { "entity", entity } });

    /// <summary>Counts records inserted and updated in core by one merge.</summary>
    public void RecordsMerged(string source, string entity, int inserted, int updated)
    {
        _merged.Add(inserted, new TagList { { "source", source }, { "entity", entity }, { "operation", "insert" } });
        _merged.Add(updated, new TagList { { "source", source }, { "entity", entity }, { "operation", "update" } });
    }

    /// <summary>Counts records sent to the dead-letter queue, by error type.</summary>
    public void RecordsRejected(string source, string entity, string errorType, int count = 1) =>
        _rejected.Add(count, new TagList { { "source", source }, { "entity", entity }, { "error_type", errorType } });

    /// <summary>Counts a cycle step that threw (e.g. "Sync FirmB", "Health snapshot").</summary>
    public void StepFailed(string step) => _stepFailures.Add(1, new KeyValuePair<string, object?>("step", step));

    /// <summary>Records how long a full cycle took.</summary>
    public void CycleCompleted(TimeSpan elapsed) => _cycleDuration.Record(elapsed.TotalSeconds);

    /// <summary>
    /// Measurements from the current snapshot, or none if there is no fresh one. When the snapshot
    /// is fresh but has no rows (an empty queue), emptySeries supplies explicit zeros so the series
    /// exists and absent() alerts don't fire for "nothing wrong".
    /// </summary>
    private IEnumerable<Measurement<int>> FromSnapshot(
        Func<HealthSnapshot, IEnumerable<Measurement<int>>> select,
        Func<IEnumerable<Measurement<int>>>? emptySeries = null)
    {
        var health = _health;
        if (health is null || _clock.GetUtcNow() - health.TakenAt > _snapshotMaxAge)
            return [];
        var measurements = select(health).ToList();
        return measurements.Count == 0 && emptySeries is not null ? emptySeries() : measurements;
    }

    /// <summary>A zero for each tracked source, so an empty result still produces a series and absent() alerts stay quiet.</summary>
    private IEnumerable<Measurement<int>> ZeroPerSource() =>
        _lastSuccess.Keys.Select(source => new Measurement<int>(0, Tag("source", source)));

    /// <summary>Shorthand for a metric label.</summary>
    private static KeyValuePair<string, object?> Tag(string key, object? value) => new(key, value);

    /// <summary>Gauge callback: seconds since each file feed last loaded a file.</summary>
    private IEnumerable<Measurement<double>> ObserveTimeSinceFileLoaded()
    {
        var now = _clock.GetUtcNow();
        foreach (var (source, at) in _lastFileLoaded)
            yield return new Measurement<double>((now - at).TotalSeconds, new KeyValuePair<string, object?>("source", source));
    }

    /// <summary>Gauge callback: seconds since each source last synced successfully.</summary>
    private IEnumerable<Measurement<double>> ObserveTimeSinceSuccess()
    {
        var now = _clock.GetUtcNow();
        foreach (var (source, at) in _lastSuccess)
            yield return new Measurement<double>((now - at).TotalSeconds, new KeyValuePair<string, object?>("source", source));
    }
}
