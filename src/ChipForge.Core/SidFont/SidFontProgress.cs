using System.Text.Json.Serialization;

namespace ChipForge.Core.SidFont;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SidFontBuildStage
{
    Queued,
    Sf2Probe,
    Compact,
    Search1v,
    FilterGrid,
    SameChipMultiVoice,
    CrossSid,
    DrumOptimize,
    Drum2Sid,
    Done,
    Skipped,
}

public readonly record struct SidFontWorkerSubProgress(
    string SubStage,
    int SubPercent,
    int FunnelActive,
    int FunnelTotal,
    float? BestLoss);

public sealed record SidFontWorkerStatus(
    int WorkerId,
    string ItemLabel,
    SidFontBuildStage Stage,
    float? CurrentLoss,
    double StageElapsedSec,
    string? SubStage = null,
    int? SubPercent = null,
    int? FunnelActive = null,
    int? FunnelTotal = null);

public sealed record SidFontProgressSnapshot(
    int CompletedItems,
    int TotalItems,
    int SkippedItems,
    double ElapsedSec,
    double ItemsPerMin,
    double? EtaSec,
    float? LastBestLoss,
    string? LastCompletedLabel,
    IReadOnlyList<SidFontWorkerStatus> ActiveWorkers);

/// <summary>
/// Thread-safe multi-worker progress tracker for <c>.sidfont</c> optimization runs (CLI &amp; GUI).
/// </summary>
public sealed class SidFontProgressTracker
{
    private readonly Lock _lock = new();
    private readonly int _totalItems;
    private readonly IProgress<SidFontProgressSnapshot>? _sink;
    private readonly Func<int, SidFontWorkerSubProgress?>? _subProgressReader;
    private readonly TimeProvider _timeProvider;
    private readonly long _startTimestamp;
    private readonly Dictionary<int, WorkerState> _workers;

    private int _completedItems;
    private int _skippedItems;
    private float? _lastBestLoss;
    private string? _lastCompletedLabel;

    public SidFontProgressTracker(
        int totalItems,
        int workerCount,
        IProgress<SidFontProgressSnapshot>? sink = null,
        Func<int, SidFontWorkerSubProgress?>? subProgressReader = null,
        TimeProvider? timeProvider = null)
    {
        _totalItems = Math.Max(0, totalItems);
        _sink = sink;
        _subProgressReader = subProgressReader;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _startTimestamp = _timeProvider.GetTimestamp();
        int cap = Math.Max(1, workerCount);
        _workers = new Dictionary<int, WorkerState>(cap);
        for (int i = 0; i < cap; i++)
        {
            _workers[i] = new WorkerState(i, "", SidFontBuildStage.Queued, null, _startTimestamp);
        }
    }

    public void UpdateWorker(int workerId, string label, SidFontBuildStage stage, float? loss = null)
    {
        SidFontProgressSnapshot? snap = null;
        long now = _timeProvider.GetTimestamp();

        lock (_lock)
        {
            if (_workers.TryGetValue(workerId, out var existing))
            {
                bool sameItemAndStage = string.Equals(existing.ItemLabel, label, StringComparison.Ordinal)
                                        && existing.Stage == stage;
                long stageStart = sameItemAndStage ? existing.StageStartTimestamp : now;
                float? nextLoss = string.Equals(existing.ItemLabel, label, StringComparison.Ordinal)
                    ? (loss ?? existing.CurrentLoss)
                    : loss;
                _workers[workerId] = new WorkerState(workerId, label, stage, nextLoss, stageStart);
            }
            else
            {
                _workers[workerId] = new WorkerState(workerId, label, stage, loss, now);
            }

            if (_sink is not null)
                snap = BuildSnapshotLocked(now);
        }

        if (snap is not null)
            _sink?.Report(snap);
    }

    public SidFontProgressSnapshot MarkCompleted(int workerId, string label, float bestLoss)
    {
        SidFontProgressSnapshot snap;
        long now = _timeProvider.GetTimestamp();

        lock (_lock)
        {
            _completedItems++;
            _lastBestLoss = bestLoss;
            _lastCompletedLabel = label;
            _workers[workerId] = new WorkerState(workerId, label, SidFontBuildStage.Done, bestLoss, now);
            snap = BuildSnapshotLocked(now);
        }

        _sink?.Report(snap);
        return snap;
    }

    public void MarkSkipped(int count = 1)
    {
        if (count <= 0)
            return;

        SidFontProgressSnapshot? snap = null;
        long now = _timeProvider.GetTimestamp();

        lock (_lock)
        {
            _skippedItems += count;
            if (_sink is not null)
                snap = BuildSnapshotLocked(now);
        }

        if (snap is not null)
            _sink?.Report(snap);
    }

    public SidFontProgressSnapshot GetSnapshot()
    {
        long now = _timeProvider.GetTimestamp();
        lock (_lock)
        {
            return BuildSnapshotLocked(now);
        }
    }

    private SidFontProgressSnapshot BuildSnapshotLocked(long now)
    {
        double elapsedSec = Math.Max(0.0, _timeProvider.GetElapsedTime(_startTimestamp, now).TotalSeconds);
        double itemsPerMin = _completedItems > 0 && elapsedSec > 0.001
            ? _completedItems / (elapsedSec / 60.0)
            : 0.0;

        int remaining = Math.Max(0, _totalItems - _completedItems - _skippedItems);
        double? etaSec = remaining == 0
            ? 0.0
            : (itemsPerMin > 0.0 ? remaining / (itemsPerMin / 60.0) : null);

        var active = new List<SidFontWorkerStatus>(_workers.Count);
        foreach (var kv in _workers.OrderBy(k => k.Key))
        {
            var w = kv.Value;
            if (w.Stage is SidFontBuildStage.Queued or SidFontBuildStage.Done or SidFontBuildStage.Skipped)
                continue;

            double stageSec = Math.Max(0.0, _timeProvider.GetElapsedTime(w.StageStartTimestamp, now).TotalSeconds);
            SidFontWorkerSubProgress? sub = _subProgressReader?.Invoke(w.WorkerId);
            float? loss = sub is { BestLoss: { } sl } && float.IsFinite(sl) ? sl : w.CurrentLoss;
            active.Add(new SidFontWorkerStatus(
                w.WorkerId,
                w.ItemLabel,
                w.Stage,
                loss,
                Math.Round(stageSec, 2),
                SubStage: sub?.SubStage,
                SubPercent: sub?.SubPercent,
                FunnelActive: sub is { FunnelActive: > 0 } ? sub.Value.FunnelActive : null,
                FunnelTotal: sub is { FunnelTotal: > 0 } ? sub.Value.FunnelTotal : null));
        }

        return new SidFontProgressSnapshot(
            CompletedItems: _completedItems,
            TotalItems: _totalItems,
            SkippedItems: _skippedItems,
            ElapsedSec: Math.Round(elapsedSec, 2),
            ItemsPerMin: Math.Round(itemsPerMin, 2),
            EtaSec: etaSec.HasValue ? Math.Round(etaSec.Value, 1) : null,
            LastBestLoss: _lastBestLoss,
            LastCompletedLabel: _lastCompletedLabel,
            ActiveWorkers: active);
    }

    private readonly record struct WorkerState(
        int WorkerId,
        string ItemLabel,
        SidFontBuildStage Stage,
        float? CurrentLoss,
        long StageStartTimestamp);
}
