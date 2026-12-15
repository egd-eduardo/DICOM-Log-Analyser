using System.Globalization;
using System.Threading.Channels;
using DicomLogAnalyser.Core.Bundles;
using DicomLogAnalyser.Core.Diagnostics;
using DicomLogAnalyser.Core.Indexing;
using DicomLogAnalyser.Core.Sources;

namespace DicomLogAnalyser.Web;

/// <summary>What a fresh session clears, besides the index, temporary files and in-memory state.</summary>
public sealed record FreshSessionOptions(bool KeepFolderSources = true, bool DeleteBundles = true, bool ClearActivityRecord = false, bool ScanAgain = true);

public sealed record ScanStatus(string State, string? Operation, string? SourceLabel, int FilesDone, int FilesTotal, long BytesRead, long EventsAdded,
    string? StartedUtc, string? FinishedUtc, string? LastOutcome, int Queued);

/// <summary>
/// Runs index-changing work one item at a time (scans, source deletion, purge) so there is a single writer.
/// Optional periodic scans are configured with DLA_SCAN_INTERVAL_MINUTES.
/// </summary>
public sealed class ScanCoordinator(
    Ingestor ingestor, SourceRepository sources, IndexDatabase db, BundleImporter bundles, AuditLog audit, AppOptions options, Core.Storage.AppPaths paths, TimeProvider time,
    ILogger<ScanCoordinator> logger) : BackgroundService
{
    private readonly Channel<WorkItem> _queue = Channel.CreateBounded<WorkItem>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Lock _lock = new();
    private ScanStatus _status = new("idle", null, null, 0, 0, 0, 0, null, null, null, 0);
    private CancellationTokenSource? _current;
    private int _queued;

    private abstract record WorkItem(string Actor);

    private sealed record ScanWork(string Actor, IReadOnlyList<long>? SourceIds, bool Live = false) : WorkItem(Actor);

    public const string LiveOperation = "Live update";
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> _pendingLive = new();

    private sealed record DeleteWork(string Actor, long SourceId) : WorkItem(Actor);

    /// <summary>Wakes an idle queue so that urgent work (a deletion) starts at once; does nothing itself.</summary>
    private sealed record WakeWork() : WorkItem("system");

    /// <summary>Deletions run before any other queued work, as soon as the current step has stopped.</summary>
    private readonly System.Collections.Concurrent.ConcurrentQueue<DeleteWork> _urgent = new();

    /// <summary>Sources being deleted: hidden from the source list, and queued scans of them are skipped.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> _deleting = new();

    private sealed record PurgeWork(string Actor) : WorkItem(Actor);

    private sealed record ReindexWork(string Actor, long SourceId) : WorkItem(Actor);

    private sealed record FreshSessionWork(string Actor, FreshSessionOptions Options) : WorkItem(Actor);

    private long _generation;
    private long _completed;

    /// <summary>Number of work items finished (successfully or not); lets callers wait for queued work reliably.</summary>
    public long Completed => Interlocked.Read(ref _completed);

    /// <summary>Changes at every fresh session; in-memory caches elsewhere (live watcher) reset when it changes.</summary>
    public long Generation => Interlocked.Read(ref _generation);

    /// <summary>Test seam: replaces the ingestor call for one source.</summary>
    internal Func<SourceDefinition, IProgress<ScanProgress>, CancellationToken, ScanSummary>? ScanOverride { get; set; }

    public ScanStatus Status
    {
        get
        {
            lock (_lock) return _status with { Queued = Volatile.Read(ref _queued) };
        }
    }

    public bool EnqueueScan(string actor, IReadOnlyList<long>? sourceIds) => Enqueue(new ScanWork(actor, sourceIds));

    /// <summary>Queues a quiet incremental scan for new lines, unless one for this source is already waiting.</summary>
    public bool EnqueueLiveScan(long sourceId)
    {
        if (!_pendingLive.TryAdd(sourceId, 0)) return false;
        if (Enqueue(new ScanWork("live", [sourceId], Live: true))) return true;
        _pendingLive.TryRemove(sourceId, out _);
        return false;
    }

    /// <summary>
    /// Deletes a source ahead of every other queued item: the running step is cancelled (a cancelled scan continues where
    /// it stopped next time), queued scans of the source are skipped, and the source is hidden from the list at once.
    /// </summary>
    public bool EnqueueDelete(string actor, long sourceId)
    {
        if (!_deleting.TryAdd(sourceId, 0)) return true;
        Interlocked.Increment(ref _queued);
        _urgent.Enqueue(new DeleteWork(actor, sourceId));
        CancelCurrent();
        // When the queue is full the loop is busy and takes urgent work before its next item anyway.
        _queue.Writer.TryWrite(new WakeWork());
        return true;
    }

    /// <summary>Whether a deletion of this source is waiting or running.</summary>
    public bool IsDeleting(long sourceId) => _deleting.ContainsKey(sourceId);

    public bool EnqueuePurge(string actor) => Enqueue(new PurgeWork(actor));

    /// <summary>Queues a fresh session: everything indexed or imported is cleared, then (optionally) analysed again.</summary>
    public bool EnqueueFreshSession(string actor, FreshSessionOptions options) => Enqueue(new FreshSessionWork(actor, options));

    /// <summary>Clears a source's index and rescans it, after any running work (never concurrently with a scan).</summary>
    public bool EnqueueReindex(string actor, long sourceId) => Enqueue(new ReindexWork(actor, sourceId));

    public void CancelCurrent()
    {
        lock (_lock) _current?.Cancel();
    }

    private bool Enqueue(WorkItem item)
    {
        if (!_queue.Writer.TryWrite(item)) return false;
        Interlocked.Increment(ref _queued);
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = options.ScanIntervalMinutes > 0 ? new PeriodicTimer(TimeSpan.FromMinutes(options.ScanIntervalMinutes), time) : null;
        var periodic = timer is null ? Task.CompletedTask : SchedulePeriodic(timer, stoppingToken);
        await foreach (var item in _queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            while (_urgent.TryDequeue(out var urgent))
            {
                Interlocked.Decrement(ref _queued);
                await Run(urgent, stoppingToken).ConfigureAwait(false);
            }

            if (item is WakeWork) continue;
            Interlocked.Decrement(ref _queued);
            await Run(item, stoppingToken).ConfigureAwait(false);
        }

        await periodic.ConfigureAwait(false);
    }

    private async Task Run(WorkItem item, CancellationToken stoppingToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        lock (_lock) _current = cts;
        try
        {
            // A dedicated thread at background priority: scanning and index writes give way to other programs.
            var token = cts.Token;
            await Task.Factory.StartNew(
                () =>
                {
                    using var lowered = Platform.BackgroundPriority.Enter();
                    Execute(item, token);
                },
                token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            Finish("Cancelled. Files already processed keep their indexed events; the next scan continues where this one stopped.");
            audit.Write(item.Actor, "scan_cancelled");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var reference = SafeError.NewReference();
            logger.LogError("Background operation failed: {Type} (ref {Reference}).", SafeError.Describe(ex), reference);
            Finish("Failed with an unexpected error (reference " + reference + ").");
        }
        finally
        {
            lock (_lock) _current = null;
            if (item is DeleteWork d) _deleting.TryRemove(d.SourceId, out _);
            Interlocked.Increment(ref _completed);
        }
    }

    /// <summary>The start-up file choice is made before the application accepts requests.</summary>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        QueueStartupSelection();
        return base.StartAsync(cancellationToken);
    }

    /// <summary>
    /// At every start, each enabled folder goes back to its default choice (the newest file of every active log stream,
    /// the logs being written now) and is scanned. Older files a user added in the previous run are no longer analysed.
    /// </summary>
    private void QueueStartupSelection()
    {
        try
        {
            var folders = sources.List().Where(x => x.Enabled && x.Kind == SourceKinds.Folder).Select(x => x.Id).ToList();
            if (folders.Count == 0) return;
            foreach (var id in folders) sources.ClearSelection(id);
            EnqueueScan("startup", folders);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
        {
            logger.LogWarning("Start-up file choice skipped: {Type}.", SafeError.Describe(ex));
        }
    }

    private async Task SchedulePeriodic(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) EnqueueScan("scheduler", null);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Execute(WorkItem item, CancellationToken ct)
    {
        switch (item)
        {
            case ScanWork scan:
                RunScan(scan, ct);
                break;
            case DeleteWork delete:
                Begin("Deleting source");
                var source = sources.Get(delete.SourceId);
                if (source is null)
                {
                    Finish("The source no longer exists.");
                    return;
                }

                sources.Delete(source.Id);
                if (source.Kind == SourceKinds.Bundle) bundles.Delete(source.Path);
                lock (_lock) _status = _status with { Operation = "Erasing the deleted events from the index" };
                using (var c = db.Open())
                {
                    // The full-text index keeps deleted entries until it is rewritten: clear it (nothing left) or merge
                    // it, so the deleted content is gone from the file, then compact the file.
                    var remaining = IndexDatabase.Scalar<long>(c, "SELECT count(*) FROM events");
                    IndexDatabase.Exec(c, remaining == 0
                        ? "INSERT INTO events_fts(events_fts) VALUES('delete-all');"
                        : "INSERT INTO events_fts(events_fts) VALUES('optimize');");
                    IndexDatabase.Compact(c);
                }

                audit.Write(delete.Actor, source.Kind == SourceKinds.Bundle ? "bundle_deleted" : "source_deleted", new Dictionary<string, object?> { ["sourceId"] = source.Id });
                Finish("Source and its indexed events deleted" + (source.Kind == SourceKinds.Bundle ? ", including the imported files." : "."));
                break;
            case ReindexWork reindex:
                Begin("Re-indexing source");
                if (sources.Get(reindex.SourceId) is not { } target)
                {
                    Finish("The source no longer exists.");
                    return;
                }

                sources.ResetIndex(target.Id);
                if (target.Enabled) RunScan(new ScanWork(reindex.Actor, [target.Id]), ct);
                else Finish("The source's index was cleared; enable it and scan to rebuild it.");
                break;
            case FreshSessionWork fresh:
                RunFreshSession(fresh, ct);
                break;
            case PurgeWork purge:
                Begin("Purging index");
                db.PurgeEvents();
                audit.Write(purge.Actor, "index_purged");
                Finish("All indexed events were deleted. Source settings were kept; scan again to rebuild the index.");
                break;
        }
    }

    private void RunScan(ScanWork work, CancellationToken ct)
    {
        if (work.Live)
        {
            RunLiveScan(work, ct);
            return;
        }

        Begin("Scanning");
        var list = sources.List().Where(s => s.Enabled && !_deleting.ContainsKey(s.Id) && (work.SourceIds is null || work.SourceIds.Contains(s.Id))).ToList();
        var progress = new Progress(this);
        var outcomes = new List<string>();
        long totalEvents = 0;
        foreach (var source in list)
        {
            ct.ThrowIfCancellationRequested();
            lock (_lock) _status = _status with { SourceLabel = source.Label, FilesDone = 0, FilesTotal = 0 };
            var summary = ScanOne(source, progress, ct);
            totalEvents += summary.EventsAdded;
            outcomes.Add($"{source.Label}: {summary.Status} ({summary.EventsAdded.ToString("N0", CultureInfo.InvariantCulture)} events, {summary.FilesChanged} changed file(s){(summary.ReadLimited ? $", network share read at up to {options.NetworkReadLimitMb} MB/s" : "")})");
            audit.Write(work.Actor, "scan", new Dictionary<string, object?>
            {
                ["sourceId"] = source.Id,
                ["status"] = summary.Status,
                ["files"] = summary.FilesSeen,
                ["changed"] = summary.FilesChanged,
                ["events"] = summary.EventsAdded,
                ["unreadable"] = summary.FilesUnreadable,
                ["unrecognised"] = summary.FilesUnrecognised,
                ["missing"] = summary.FilesMissing,
            });
            logger.LogInformation("Scan of source {SourceId} finished: {Status}, {Files} files, {Events} events.", source.Id, summary.Status, summary.FilesSeen, summary.EventsAdded);
        }

        Finish(list.Count == 0 ? "No enabled sources to scan." : string.Join(" · ", outcomes));
    }

    private void RunFreshSession(FreshSessionWork work, CancellationToken ct)
    {
        Begin("Starting a fresh session");
        var o = work.Options;
        var all = sources.List();
        var bundlesRemoved = 0;
        var foldersRemoved = 0;
        foreach (var s in all)
        {
            var isBundle = s.Kind == SourceKinds.Bundle;
            if ((isBundle && !o.DeleteBundles) || (!isBundle && o.KeepFolderSources)) continue;
            sources.Delete(s.Id);
            if (isBundle)
            {
                bundles.Delete(s.Path);
                bundlesRemoved++;
            }
            else
            {
                foldersRemoved++;
            }
        }

        // Events, file state and the full-text index are deleted and the database is compacted (VACUUM), so removed
        // content does not remain in free pages or the write-ahead log.
        db.PurgeEvents();
        sources.ResetSelectionsAndScanState();
        var tempLeft = paths.CleanTemp();
        if (o.ClearActivityRecord) audit.Clear();
        Interlocked.Increment(ref _generation);
        _pendingLive.Clear();
        audit.Write(work.Actor, "fresh_session", new Dictionary<string, object?>
        {
            ["bundlesRemoved"] = bundlesRemoved,
            ["foldersRemoved"] = foldersRemoved,
            ["activityCleared"] = o.ClearActivityRecord,
            ["tempLeft"] = tempLeft,
        });
        lock (_lock) _status = _status with { LastOutcome = null };
        if (o.ScanAgain && sources.List().Any(s => s.Enabled))
        {
            RunScan(new ScanWork(work.Actor, null), ct);
            lock (_lock) _status = _status with { LastOutcome = "Fresh session started; the newest 5 days of each folder were analysed again. " + _status.LastOutcome };
        }
        else
        {
            Finish("Fresh session started: the index" + (bundlesRemoved > 0 ? ", imported bundles" : "") + " and temporary files were cleared." +
                   (o.ScanAgain ? "" : " Scan when you are ready."));
        }
    }

    /// <summary>Live update: no audit entry, no change to the last manual outcome, diagnostics only when lines were added.</summary>
    private void RunLiveScan(ScanWork work, CancellationToken ct)
    {
        var id = work.SourceIds![0];
        _pendingLive.TryRemove(id, out _);
        if (_deleting.ContainsKey(id) || sources.Get(id) is not { Enabled: true } source) return;
        var previous = Status.LastOutcome;
        Begin(LiveOperation);
        var summary = ScanOne(source, new Progress(this), ct);
        if (summary.EventsAdded > 0) logger.LogDebug("Live update of source {SourceId}: {Events} events.", id, summary.EventsAdded);
        Finish(previous ?? "");
    }

    /// <summary>
    /// Scans one source. A transient lock is retried once; any other error is recorded on that source (with a
    /// reference and, for storage errors, the numeric SQLite code) and the remaining sources are still scanned.
    /// </summary>
    private ScanSummary ScanOne(SourceDefinition source, IProgress<ScanProgress> progress, CancellationToken ct)
    {
        ScanSummary Run() => ScanOverride is { } f ? f(source, progress, ct) : ingestor.Scan(source, progress, ct);
        try
        {
            try
            {
                return Run();
            }
            catch (Exception ex) when (SafeError.IsTransientStorageError(ex))
            {
                // Committed work is kept; the retry continues from the last committed offset of each file.
                logger.LogWarning("Scan of source {SourceId} hit a transient storage lock ({Type}); retrying once.", source.Id, SafeError.Describe(ex));
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(2));
                ct.ThrowIfCancellationRequested();
                return Run();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var reference = SafeError.NewReference();
            logger.LogError("Scan of source {SourceId} failed: {Type} (ref {Reference}).", source.Id, SafeError.Describe(ex), reference);
            var message = "The scan stopped with an unexpected error (reference " + reference + "). Events indexed before the error are kept; scan again to continue.";
            try
            {
                sources.RecordScan(source.Id, "failed", message);
            }
            catch (Exception recordEx) when (recordEx is not OperationCanceledException)
            {
                logger.LogError("Could not record the failed scan of source {SourceId}: {Type}.", source.Id, SafeError.Describe(recordEx));
            }

            return new ScanSummary { Status = "failed", Message = message };
        }
    }

    private void Begin(string operation)
    {
        lock (_lock) _status = new ScanStatus("running", operation, null, 0, 0, 0, 0, Now(), null, _status.LastOutcome, 0);
    }

    private void Finish(string outcome)
    {
        lock (_lock) _status = _status with { State = "idle", FinishedUtc = Now(), LastOutcome = outcome };
    }

    private string Now() => time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

    private sealed class Progress(ScanCoordinator owner) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value)
        {
            lock (owner._lock)
            {
                owner._status = owner._status with
                {
                    SourceLabel = value.SourceLabel,
                    FilesDone = value.FilesDone,
                    FilesTotal = value.FilesTotal,
                    BytesRead = value.BytesRead,
                    EventsAdded = value.EventsAdded,
                };
            }
        }
    }
}
