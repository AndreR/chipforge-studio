namespace ChipForge.Core.Preview;

/// <summary>
/// Explicit, instance-based audio and instrument editing session owning
/// <see cref="PlaybackEngine"/>, <see cref="CustomInstrumentStore"/>,
/// <see cref="ProjectInstrumentArchiveService"/>, and <see cref="MixOptimizationSession"/>.
/// Isolates all mutable preview/editing state per session rather than using process-wide globals.
/// </summary>
public sealed class ProjectAudioSession
{
    private long _stateEpoch;
    private PreparedSidAllocation? _lastPreparedAlloc;
    private string? _lastPreparedStructKey;

    internal Lock StateLock { get; } = new();
    internal long StateEpoch => _stateEpoch;

    public CustomInstrumentStore Instruments { get; }
    public ProjectInstrumentArchiveService InstrumentArchive { get; }
    public MixOptimizationSession MixOptimization { get; }
    public PlaybackEngine Playback { get; }

    /// <summary>Raised whenever an instrument is manually created, replaced, or edited in Synth/Tracker.</summary>
    public event Action? InstrumentsCustomized;

    /// <summary>Raised when manual instrument customizations are reset back to auto allocation.</summary>
    public event Action? InstrumentsReset;

    public ProjectAudioSession()
    {
        Instruments = new CustomInstrumentStore(this);
        InstrumentArchive = new ProjectInstrumentArchiveService(this);
        MixOptimization = new MixOptimizationSession(this);
        Playback = new PlaybackEngine(this);
    }

    internal void RaiseInstrumentsCustomized() => InstrumentsCustomized?.Invoke();

    internal void RaiseInstrumentsReset() => InstrumentsReset?.Invoke();

    internal void IncrementEpochLocked() => _stateEpoch++;

    internal void InvalidateAllocCacheAndBumpEpochLocked()
    {
        _lastPreparedAlloc = null;
        _lastPreparedStructKey = null;
        _stateEpoch++;
    }

    internal bool TryGetCachedAllocLocked(string structKey, out PreparedSidAllocation cached)
    {
        if (_lastPreparedAlloc is { } hit && string.Equals(_lastPreparedStructKey, structKey, StringComparison.Ordinal))
        {
            cached = hit;
            return true;
        }
        cached = default;
        return false;
    }

    internal void StoreCachedAllocLocked(long capturedEpoch, string structKey, PreparedSidAllocation prep)
    {
        if (_stateEpoch == capturedEpoch)
        {
            _lastPreparedAlloc = prep;
            _lastPreparedStructKey = structKey;
        }
    }
}
