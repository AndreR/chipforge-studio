using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChipForge.Core.Autotune;

namespace ChipForge.Core.SidFont;

public sealed class SidFontComboSpec
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<SidFontComboLayer> Layers { get; set; } = new();
}

public sealed record SidFontBuildOptions
{
    private readonly string _chip = "8580";
    private readonly int _multispeed = 1;

    internal bool HasExplicitChip { get; private init; }
    internal bool HasExplicitMultispeed { get; private init; }

    public string Sf2Path { get; init; } = "";
    public string OutputPath { get; init; } = "";
    public string? Profile { get; init; }
    public string Chip
    {
        get => _chip;
        init { _chip = value; HasExplicitChip = true; }
    }
    public int Multispeed
    {
        get => _multispeed;
        init { _multispeed = value; HasExplicitMultispeed = true; }
    }

    /// <summary>When <c>null</c>, expands to <c>0..127</c> if <see cref="IncludeMelodic"/> is true, else empty.</summary>
    public IReadOnlyList<int>? Programs { get; init; }
    public bool IncludeMelodic { get; init; } = true;
    public IReadOnlyList<SidFontComboSpec>? Combos { get; init; }
    public bool IncludeCombos { get; init; } = true;
    public IReadOnlyList<string>? ComboIds { get; init; }

    /// <summary>When <c>null</c>, expands to <c>27..87</c> (GM2/GS) if <see cref="IncludeDrums"/> is true, else empty.</summary>
    public IReadOnlyList<int>? Drums { get; init; }
    /// <summary>Optional GM/GS percussion kit program numbers (ch=9 bank 128). <c>null</c> defaults to Kit 0 only.</summary>
    public IReadOnlyList<int>? DrumKits { get; init; }
    public bool IncludeDrums { get; init; } = false;

    public static readonly IReadOnlyList<string> DefaultRegisters = ["low", "mid", "high"];
    public static readonly IReadOnlyList<string> DefaultDurations = ["short", "long"];
    public static readonly IReadOnlyList<string> DefaultVelocities = ["mid"];

    public IReadOnlyList<string> Registers { get; init; } = DefaultRegisters;
    public IReadOnlyList<string> Durations { get; init; } = DefaultDurations;
    public IReadOnlyList<string> Velocities { get; init; } = DefaultVelocities;
    public bool Legato { get; init; } = false;
    public bool Reevaluate { get; init; } = false;

    public AutotuneEffort Effort { get; init; } = AutotuneEffort.Thorough;
    public int? IterationsOverride { get; init; }
    public uint? SampleRateOverride { get; init; }
    public int Restarts { get; init; } = 4;
    public int MaxRestarts { get; init; } = 0;
    public bool CrossSid { get; init; } = true;
    public bool SameChipMultiVoice { get; init; } = false;
    public bool OnlyMultiVoiceCandidates { get; init; } = false;
    /// <summary>When <c>true</c>, skips cells that already have a valid 1V/1-chip tier and only synthesizes 1V candidates for missing-1V cells while preserving existing multi-voice tiers.</summary>
    public bool OnlyMissing1v { get; init; } = false;
    public bool Compact { get; init; } = true;
    public bool DetectMelodicGhostHits { get; init; } = false;
    public bool Improve { get; init; } = false;
    public float ImproveAbove { get; init; } = 0f;
    public float DeviationMin { get; init; } = 0f;
    public int DeviationMetric { get; init; } = 0;
    public bool AutoTrainer { get; init; } = false;
    public float TargetLoss { get; init; } = 0f;
    public bool Resume { get; init; } = false;
    public int Workers { get; init; } = 4;
    public bool DynamicWorkers { get; init; } = false;
    public int MaxDynamicWorkers { get; init; } = Math.Max(4, Environment.ProcessorCount);
    public int IntraThreads { get; init; } = 1;
    public string? IntraThreadsMode { get; init; }
    public string SeedMode { get; init; } = "best";
    public string? CoverageCsvPath { get; init; }
    public bool RequireCoverageCsv { get; init; } = false;
    public string? ProgressJsonPath { get; init; }
    public bool IncludeVisuals { get; init; } = true;
    public string? PackId { get; init; }
    public string? PackName { get; init; }
    public string? PackAuthor { get; init; }
    public string? PackDescription { get; init; }
    public string? PackLicense { get; init; }
    public double LimitMinutes { get; init; } = 0.0;
    public bool Discover { get; init; } = false;
    public int DiscoverPatchesPerRegister { get; init; } = 131072;
    public int DiscoverBucketCapacity { get; init; } = 128;
    public int DiscoverBucketTarget { get; init; } = 128;
    public float DiscoverScoreThreshold { get; init; } = 8.0f;
    public bool DiscoverContinueWhenFull { get; init; } = false;
    /// <summary>Skip patch generation and only measure the real loss of all proxy-only bucket entries.</summary>
    public bool DiscoverEvaluateOnly { get; init; } = false;
    public bool BucketDrainOnly { get; init; } = false;
    public bool UseNeuralSeeds { get; init; } = true;
    /// <summary>Skip post-build alias/matrix Cross-Eval and cross-entry tier inheritance (ideal for isolated partial rebuilds).</summary>
    public bool NoCrossEval { get; init; } = false;
}

public sealed record SidFontDiscoverProgress(
    DiscoverBucketStats Stats,
    long PatchesEvaluated,
    double PatchesPerSec,
    double ElapsedSec,
    string CurrentRegister,
    IReadOnlyList<DiscoverInstrumentBucketSummary>? InstrumentSummaries = null);

public enum SidFontClusterState
{
    Queued,
    Running,
    Done,
    Improved,
    TierImproved,
    Worsened,
    Aliased,
    Skipped,
    Failed,
}

public sealed record SidFontClusterSlot(
    int Index,
    string EntryId,
    string EntryName,
    bool IsDrum,
    string Category,
    string CellKey,
    SidFontClusterState InitialState,
    float? InitialLoss,
    string? AliasReason,
    int TotalRestarts);

public sealed record SidFontAutoTrainerHit(
    string EntryId,
    string EntryName,
    string CellKey,
    float OldLoss,
    float NewLoss,
    float Gain,
    string Reason);

public sealed record SidFontAutoTrainerStats(
    int TotalRuns,
    int ImprovedRuns,
    int PoolSize,
    float InitialMedianLoss,
    float CurrentMedianLoss,
    float InitialMeanLoss,
    float CurrentMeanLoss,
    float TotalGain,
    int CooldownCount,
    string? BestHitLabel,
    float BestHitGain,
    int AliasBreaks,
    int Ripples,
    int MvEscalations,
    IReadOnlyList<SidFontAutoTrainerHit> TopGains,
    IReadOnlyList<SidFontAutoTrainerHit> RecentGains);

public enum SidFontMutationKind
{
    CellImproved,
    TierImproved,
    NoImprovement,
    AliasBreak,
    CrossEvalAlias,
    CrossEvalTierSplit,
    CrossEvalRelocation,
    CrossEntryInherited,
    SilentSkipped,
}

public sealed record SidFontTierDiff(
    string Kind,
    float? BeforeLoss,
    float? AfterLoss,
    string Action);

public enum SidFontMutationReason
{
    Custom = 0,
    SilentSf2Probe,
    MvNotNeeded,
    NoValidCandidate,
    AliasKept,
    AliasBrokenToOwnCell,
    CellBuilt,
    CellBestImproved,
    TierImproved,
    NoImprovement,
    DrumNoValidCandidate,
    DrumBuilt,
    DrumBestImproved,
    DrumTierImproved,
    DrumUnchanged,
    SustainedAlias,
    VelocityAlias,
    CrossCellAlias,
    CrossEvalRelocation,
    CrossEvalFullAlias,
    CrossEvalTierSplit,
    CrossEvalAliasFilled,
    CrossEvalAliasRedirected,
    CrossEntryInherited,
    CrossEntryPromotedFromAlias,
}

public sealed record SidFontMutationEvent(
    DateTime TimestampUtc,
    string EntryId,
    string EntryName,
    string CellKey,
    SidFontMutationKind Kind,
    string? SourceKey,
    float? BeforeLoss,
    float? AfterLoss,
    string Summary,
    IReadOnlyList<SidFontTierDiff> TierDiffs,
    int WorkerId = -1,
    SidFontMutationReason Reason = SidFontMutationReason.Custom,
    string? Detail = null);

public sealed record SidFontBuildSummary(
    string OutputPath,
    int ComputedCells,
    int SkippedCells,
    int TotalEntries,
    int VisualCount,
    double ElapsedSec,
    bool StoppedByTimeLimit,
    bool Cancelled);

/// <summary>
/// Reusable, thread-safe in-process <c>.sidfont</c> build engine shared by both CLI (<c>sidfont-build</c>)
/// and the ChipForge Studio GUI Forge view. Supports live Defrag cluster-map events, pause/resume,
/// cancellation, atomic checkpoint saves, and <c>--progress-json</c> snapshots.
/// </summary>
public sealed partial class SidFontBuilderService : IDisposable
{
    public const string CurrentLossVersion = "v8.5";

    /// <summary>
    /// Computes which entries must run post-build alias/matrix finalization and cross-entry inheritance.
    /// Relies on the builder replacing <see cref="SidFontEntry"/> instances via <c>with</c> rather than mutating
    /// <see cref="SidFontEntry.Cells"/> or <see cref="SidFontEntry.Aliases"/> in-place.
    /// </summary>
    internal static (HashSet<string> ChangedEntryIds, List<string> FinalizeIds) ComputePostBuildDirtyEntries(
        IReadOnlyDictionary<string, SidFontEntry> initialEntryRefs,
        IReadOnlyDictionary<string, SidFontEntry> currentEntries)
    {
        var changedIds = new HashSet<string>(StringComparer.Ordinal);
        var finalizeIds = new List<string>();
        foreach (var (eid, curEntry) in currentEntries)
        {
            bool mutated = !initialEntryRefs.TryGetValue(eid, out var initEntry) || !ReferenceEquals(initEntry, curEntry);
            if (mutated)
                changedIds.Add(eid);

            bool needsMatrixOrAliasEval = curEntry.Cells.Any(c => c.Tiers.Any(t => t.Layers.Count > 0 && t.CrossEvalMatrix is null))
                || (curEntry.Aliases is { Count: > 0 } al && al.Values.Any(a => !a.IsSilentProbe && !a.EvalLoss.HasValue));
            if (mutated || needsMatrixOrAliasEval)
                finalizeIds.Add(eid);
        }
        return (changedIds, finalizeIds);
    }

    private static (int[] Anchors, Dictionary<string, int[]> Pitches) ResolveProgramRegisterSpec(
        string sf2Path,
        int gmProgram,
        ConcurrentDictionary<int, (int[] Anchors, Dictionary<string, int[]> Pitches)>? cache = null)
    {
        if (cache is not null && cache.TryGetValue(gmProgram, out var cached))
            return cached;

        var spec = NativeDsp.TryGetSf2ProgramKeyrange(sf2Path, gmProgram, out int minKey, out int maxKey)
            ? SidFontRegisterSpecs.ComputeFromKeyrange(minKey, maxKey)
            : SidFontRegisterSpecs.ComputeFromAnchors(null);

        cache?.TryAdd(gmProgram, spec);
        return spec;
    }

    private static (int MinKey, int MaxKey)? ResolveComboKeyrange(
        string sf2Path,
        IReadOnlyList<SidFontComboLayer> layers)
    {
        int interMin = 0, interMax = 127;
        int unionMin = 127, unionMax = 0;
        int primaryMin = 0, primaryMax = 127;
        bool anyFound = false;
        bool primaryFound = false;

        for (int i = 0; i < layers.Count; i++)
        {
            var layer = layers[i];
            int prog = Math.Clamp(layer.Program, 0, 127);
            if (!NativeDsp.TryGetSf2ProgramKeyrange(sf2Path, prog, out int minK, out int maxK))
                continue;
            int adjMin = Math.Clamp(minK - layer.Transpose, 0, 127);
            int adjMax = Math.Clamp(maxK - layer.Transpose, adjMin, 127);
            if (!anyFound)
            {
                interMin = adjMin;
                interMax = adjMax;
                unionMin = adjMin;
                unionMax = adjMax;
                anyFound = true;
            }
            else
            {
                interMin = Math.Max(interMin, adjMin);
                interMax = Math.Min(interMax, adjMax);
                unionMin = Math.Min(unionMin, adjMin);
                unionMax = Math.Max(unionMax, adjMax);
            }
            if (i == 0)
            {
                primaryMin = adjMin;
                primaryMax = adjMax;
                primaryFound = true;
            }
        }

        if (!anyFound)
            return null;
        if (interMax - interMin >= 12)
            return (interMin, interMax);
        if (primaryFound)
            return (primaryMin, primaryMax);
        return (unionMin, unionMax);
    }

    private static (int[] Anchors, Dictionary<string, int[]> Pitches) ResolveComboRegisterSpec(
        string sf2Path,
        IReadOnlyList<SidFontComboLayer> layers) =>
        ResolveComboKeyrange(sf2Path, layers) is { } kr
            ? SidFontRegisterSpecs.ComputeFromKeyrange(kr.MinKey, kr.MaxKey)
            : SidFontRegisterSpecs.ComputeFromAnchors(null);

    private static (int[] Anchors, Dictionary<string, int[]> Pitches, int[]? KeyRange) ResolveEntryRegisterSpec(
        SidFontEntry? entry,
        int fallbackProg,
        IReadOnlyList<SidFontComboLayer>? comboLayers,
        string sf2Path,
        ConcurrentDictionary<int, (int[] Anchors, Dictionary<string, int[]> Pitches, int[]? KeyRange)>? progCache = null)
    {
        if (entry?.KeyRange is { Length: 2 } storedKr
            && storedKr[0] >= 0 && storedKr[1] <= 127 && storedKr[0] <= storedKr[1])
        {
            var (krAnchors, krPitches) = SidFontRegisterSpecs.ComputeFromKeyrange(storedKr[0], storedKr[1]);
            return (krAnchors, krPitches, [storedKr[0], storedKr[1]]);
        }

        if (entry?.RegisterAnchors is { Length: 3 } storedAnchors)
        {
            var (anchors, pitches) = SidFontRegisterSpecs.ComputeFromAnchors(storedAnchors);
            return (anchors, pitches, null);
        }

        if (comboLayers is { Count: >= 2 })
        {
            if (ResolveComboKeyrange(sf2Path, comboLayers) is { } kr)
            {
                var (comboAnchors, comboPitches) = SidFontRegisterSpecs.ComputeFromKeyrange(kr.MinKey, kr.MaxKey);
                return (comboAnchors, comboPitches, [kr.MinKey, kr.MaxKey]);
            }
            var (defAnchors, defPitches) = SidFontRegisterSpecs.ComputeFromAnchors(null);
            return (defAnchors, defPitches, null);
        }

        if (progCache is not null && progCache.TryGetValue(fallbackProg, out var cached))
            return cached;

        (int[] Anchors, Dictionary<string, int[]> Pitches, int[]? KeyRange) spec;
        if (NativeDsp.TryGetSf2ProgramKeyrange(sf2Path, fallbackProg, out int minKey, out int maxKey))
        {
            var (pAnchors, pPitches) = SidFontRegisterSpecs.ComputeFromKeyrange(minKey, maxKey);
            spec = (pAnchors, pPitches, [minKey, maxKey]);
        }
        else
        {
            var (defAnchors, defPitches) = SidFontRegisterSpecs.ComputeFromAnchors(null);
            spec = (defAnchors, defPitches, null);
        }

        progCache?.TryAdd(fallbackProg, spec);
        return spec;
    }

    private readonly ManualResetEventSlim _pauseGate = new(initialState: true);
    public event Action<SidFontDiscoverProgress>? DiscoverProgress;
    private readonly object _dynamicWorkerLock = new();
    private int _targetWorkerLimit = 4;
    private volatile bool _isPaused;

    public int TargetWorkerLimit => Volatile.Read(ref _targetWorkerLimit);

    public void SetTargetWorkerLimit(int limit)
    {
        int clamped = Math.Clamp(limit, 1, 64);
        lock (_dynamicWorkerLock)
        {
            _targetWorkerLimit = clamped;
            NativeDsp.chipforge_set_active_workers_hint((nuint)clamped);
            Monitor.PulseAll(_dynamicWorkerLock);
        }
    }

    private void WaitForDynamicWorkerGate(int workerId, CancellationToken ct, Func<bool>? hasPendingWork = null)
    {
        if (workerId < Volatile.Read(ref _targetWorkerLimit))
            return;
        if (hasPendingWork is not null && !hasPendingWork())
            return;

        lock (_dynamicWorkerLock)
        {
            while (workerId >= _targetWorkerLimit
                && !ct.IsCancellationRequested
                && (hasPendingWork is null || hasPendingWork()))
            {
                Monitor.Wait(_dynamicWorkerLock, 250);
            }
        }
    }

    public void Dispose() => _pauseGate.Dispose();

    public bool IsPaused => _isPaused;

    public event Action<IReadOnlyList<SidFontClusterSlot>>? OnPlanReady;
    public event Action<int, int, string, string>? OnCellStarted;
    public event Action<int, int, int, float?>? OnWorkerPassChanged;
    public event Action<int, int, string, string, SidFontClusterState, float?, string?, bool, int>? OnCellCompleted;
    public event Action<string, string, float, int, string>? OnInstrumentCompleted;
    public event Action<string, SidFontEntry, IReadOnlyList<SidFontVisualRecord>?>? OnEntryUpdated;
    public event Action<SidFontProgressSnapshot>? OnProgress;
    public event Action<SidFontAutoTrainerStats>? OnAutoTrainerStats;
    public event Action<int, string>? OnAutoTrainerWorkerAssigned;
    public event Action<int, string, string>? OnWorkerStageChanged;
    public event Action<SidFontMutationEvent>? OnMutation;
    public event Action<string>? OnLog;

    public void Pause()
    {
        _isPaused = true;
        _pauseGate.Reset();
    }

    public void Resume()
    {
        _isPaused = false;
        _pauseGate.Set();
    }

    public Task<SidFontBuildSummary> RunAsync(SidFontBuildOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Task.Run(() => RunCore(options, ct), ct);
    }


    private SidFontBuildSummary RunCore(SidFontBuildOptions options, CancellationToken ct)
    {
        try
        {
            return RunCoreImpl(options, ct);
        }
        finally
        {
            NativeDsp.chipforge_set_active_workers_hint(0);
        }
    }

    private SidFontBuildSummary RunCoreImpl(SidFontBuildOptions options, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.OutputPath))
            throw new ArgumentException("OutputPath is required.", nameof(options));
        if (string.IsNullOrWhiteSpace(options.Sf2Path) || !File.Exists(options.Sf2Path))
            throw new FileNotFoundException($"SoundFont not found: '{options.Sf2Path}'", options.Sf2Path);
        if (options.Reevaluate)
            return RunReevaluateCore(options, ct);
        if (options.Discover)
            return RunDiscoverCore(options, ct);
        if (options.Multispeed is not (1 or 2 or 4))
            throw new ArgumentException($"Invalid Multispeed '{options.Multispeed}'. Expected 1|2|4.", nameof(options));

        var swTotal = Stopwatch.StartNew();
        bool is6581 = string.Equals(options.Chip, "6581", StringComparison.OrdinalIgnoreCase);
        string modelNorm = is6581 ? "6581" : "8580";
        int multispeed = options.Multispeed;

        AutotuneEffortConfig preset = SearchOptionsPresets.Get(options.Effort);
        string effortLabel = options.Effort.ToString().ToLowerInvariant();
        uint sampleRate = options.SampleRateOverride is { } srOv ? Math.Max(8000u, srOv) : preset.SampleRateHint;
        int iters = options.IterationsOverride is { } itOv ? Math.Max(1, itOv) : (int)preset.Iterations;
        int initialWorkers = Math.Max(1, options.Workers);
        int workers = options.DynamicWorkers
            ? Math.Max(initialWorkers, options.MaxDynamicWorkers)
            : initialWorkers;
        SetTargetWorkerLimit(initialWorkers);
        NativeDsp.chipforge_set_active_workers_hint((nuint)initialWorkers);
        int restarts = Math.Max(1, options.Restarts);
        int maxRestarts = Math.Max(0, options.MaxRestarts);

        int[] programs = ResolvePrograms(options.Programs, options.IncludeMelodic);
        int[] drumNotes = ResolveDrums(options.Drums, options.IncludeDrums);
        string[] regs = NormalizeList(options.Registers, SidFontRegisterSpecs.Order.Keys, "Registers", ["low", "mid", "high"]);
        string[] durs = SidFontDurationSpecs.Parse(string.Join(",", options.Durations is { Count: > 0 } ? options.Durations : ["short", "long"]));
        string[] vels = NormalizeVelocities(options.Velocities);

        string seedModeArg = (options.SeedMode ?? "best").Trim().ToLowerInvariant();
        if (seedModeArg is not ("mapped" or "best" or "both"))
            throw new ArgumentException($"Invalid SeedMode '{options.SeedMode}'. Expected mapped|best|both.", nameof(options));

        Dictionary<int, (int InstId, float Loss)>? bestStaticMap = null;
        string effectiveSeedMode = seedModeArg;
        if (seedModeArg is "best" or "both")
        {
            if (!string.IsNullOrWhiteSpace(options.CoverageCsvPath) && File.Exists(options.CoverageCsvPath))
            {
                bestStaticMap = LoadBestStaticPerProgram(options.CoverageCsvPath, GmPrograms.BaseInstCount);
            }
            else if (options.RequireCoverageCsv)
            {
                throw new FileNotFoundException($"Coverage matrix CSV not found: '{options.CoverageCsvPath}'", options.CoverageCsvPath);
            }
            else
            {
                effectiveSeedMode = "mapped";
                if (!string.IsNullOrWhiteSpace(options.CoverageCsvPath))
                    OnLog?.Invoke($"[sidfont-build] Coverage matrix CSV '{options.CoverageCsvPath}' not found; falling back to seed-mode mapped.");
            }
        }

        bool improve = options.Improve || options.ImproveAbove > 0f;
        float improveAbove = Math.Max(0f, options.ImproveAbove);
        float targetLoss = Math.Max(0f, options.TargetLoss);
        bool resume = options.Resume || improve;

        string sf2Path = options.Sf2Path;
        string outPath = options.OutputPath;
        string sf2NameStem = SanitizeId(Path.GetFileNameWithoutExtension(sf2Path));
        string packId = string.IsNullOrWhiteSpace(options.PackId) ? $"gm_{modelNorm}_{sf2NameStem}_{multispeed}x" : options.PackId;
        string packName = string.IsNullOrWhiteSpace(options.PackName)
            ? $"ChipForge {Path.GetFileNameWithoutExtension(sf2Path)} (MOS {modelNorm}, {multispeed}x)"
            : options.PackName;
        string author = string.IsNullOrWhiteSpace(options.PackAuthor) ? "ChipForge" : options.PackAuthor;
        string license = string.IsNullOrWhiteSpace(options.PackLicense) ? "MIT" : options.PackLicense;
        string packVersion = "1.0.0";
        string packDescription = string.IsNullOrWhiteSpace(options.PackDescription)
            ? $"Pre-tuned {programs.Length} melodic + {drumNotes.Length} drum SidFont from {Path.GetFileName(sf2Path)}"
            : options.PackDescription;

        var (sf2Size, sf2Sha1Mb) = ComputeSf2Fingerprint(sf2Path);
        uint dspVersion = NativeDsp.chipforge_dsp_version();
        string nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        var entryMap = new Dictionary<string, SidFontEntry>(StringComparer.Ordinal);
        var visuals = new List<SidFontVisualRecord>();
        string createdUtc = nowUtc;

        string targetProfileKey = SidFontManifest.BuildProfileKey(modelNorm, multispeed);
        var preservedProfileBanks = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase);
        var preservedProfileEngines = new Dictionary<string, SidFontEngineInfo>(StringComparer.OrdinalIgnoreCase);
        var preservedProfileCoverages = new Dictionary<string, SidFontCoverageInfo>(StringComparer.OrdinalIgnoreCase);
        string? existingDefaultProfile = null;

        if (resume && File.Exists(outPath))
        {
            var existing = SidFontArchive.Load(outPath, profile: targetProfileKey, loadAllProfiles: true);
            if (!existing.ProfileBanks.ContainsKey(targetProfileKey)
                && (!string.Equals(existing.Manifest.PrimaryChip, modelNorm, StringComparison.OrdinalIgnoreCase)
                    || existing.Manifest.Multispeed != multispeed))
            {
                throw new InvalidOperationException(
                    $"Existing archive '{outPath}' mismatch (profiles=[{string.Join(", ", existing.Manifest.Profiles)}], requested={targetProfileKey}).");
            }

            if (existing.Manifest.SourceSf2 is { } exSf2)
            {
                string sf2FileName = Path.GetFileName(sf2Path);
                if (!string.Equals(exSf2.FileName, sf2FileName, StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(exSf2.Sha2561mb)
                    || string.IsNullOrWhiteSpace(sf2Sha1Mb)
                    || !string.Equals(exSf2.Sha2561mb, sf2Sha1Mb, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Cannot resume '{outPath}' with incompatible or unverified source_sf2: existing={exSf2.FileName}/{exSf2.Sha2561mb}, requested={sf2FileName}/{sf2Sha1Mb}.");
                }
            }

            if (string.IsNullOrWhiteSpace(options.PackId) && !string.IsNullOrWhiteSpace(existing.Manifest.Id))
                packId = existing.Manifest.Id;
            if (string.IsNullOrWhiteSpace(options.PackName) && !string.IsNullOrWhiteSpace(existing.Manifest.Name))
                packName = existing.Manifest.Name;
            if (string.IsNullOrWhiteSpace(options.PackAuthor) && !string.IsNullOrWhiteSpace(existing.Manifest.Author))
                author = existing.Manifest.Author;
            if (string.IsNullOrWhiteSpace(options.PackLicense) && !string.IsNullOrWhiteSpace(existing.Manifest.License))
                license = existing.Manifest.License;
            if (!string.IsNullOrWhiteSpace(existing.Manifest.Version))
                packVersion = existing.Manifest.Version;
            if (string.IsNullOrWhiteSpace(options.PackDescription) && !string.IsNullOrWhiteSpace(existing.Manifest.Description))
                packDescription = existing.Manifest.Description;

            createdUtc = string.IsNullOrWhiteSpace(existing.Manifest.CreatedUtc) ? nowUtc : existing.Manifest.CreatedUtc;
            existingDefaultProfile = existing.Manifest.DefaultProfile;
            if (existing.Manifest.ProfileEngines is not null)
            {
                foreach (var (k, v) in existing.Manifest.ProfileEngines)
                    preservedProfileEngines[k] = v;
            }
            if (existing.Manifest.ProfileCoverages is not null)
            {
                foreach (var (k, v) in existing.Manifest.ProfileCoverages)
                    preservedProfileCoverages[k] = v;
            }
            foreach (var (k, v) in existing.ProfileBanks)
            {
                if (!string.Equals(k, targetProfileKey, StringComparison.OrdinalIgnoreCase))
                    preservedProfileBanks[k] = v;
            }

            visuals.AddRange(existing.Visuals);
            var targetEntries = existing.ProfileBanks.TryGetValue(targetProfileKey, out var tb)
                ? tb.Entries
                : existing.Bank.Entries;
            foreach (var entry in targetEntries)
                entryMap[entry.Id] = entry;
            OnLog?.Invoke($"[sidfont-build] Resuming '{outPath}' [{targetProfileKey}]: {entryMap.Count} entries, {visuals.Count} visuals (sibling profiles preserved: {preservedProfileBanks.Count}).");
        }

        var supportedProfiles = new List<List<string>>
        {
            new() { modelNorm },
            new() { modelNorm, modelNorm },
            new() { modelNorm, modelNorm, modelNorm },
        };

        var currentEngine = new SidFontEngineInfo
        {
            DspVersion = (int)dspVersion,
            LossVersion = CurrentLossVersion,
            Effort = effortLabel,
            SampleRate = sampleRate,
            AaDecimation = preset.Options.EnableAaDecimation != 0,
        };
        preservedProfileEngines[targetProfileKey] = currentEngine;

        var allProfileKeys = preservedProfileBanks.Keys
            .Append(targetProfileKey)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();
        string resolvedDefaultProfile = !string.IsNullOrWhiteSpace(existingDefaultProfile)
            && allProfileKeys.Contains(existingDefaultProfile, StringComparer.OrdinalIgnoreCase)
                ? existingDefaultProfile
                : targetProfileKey;

        var baseManifest = new SidFontManifest
        {
            FormatVersion = SidFontArchive.FormatVersion,
            Id = packId,
            Name = packName,
            Author = author,
            Version = packVersion,
            Description = packDescription,
            License = license,
            CreatedUtc = createdUtc,
            UpdatedUtc = nowUtc,
            Multispeed = multispeed,
            PrimaryChip = modelNorm,
            DefaultProfile = resolvedDefaultProfile,
            Profiles = allProfileKeys,
            SupportedChipProfiles = supportedProfiles,
            Engine = currentEngine,
            ProfileEngines = preservedProfileEngines,
            SourceSf2 = new SidFontSourceSf2Info
            {
                FileName = Path.GetFileName(sf2Path),
                SizeBytes = sf2Size,
                Sha2561mb = sf2Sha1Mb,
            },
        };

        SidFontFile BuildSnapshot()
        {
            var sortedEntries = entryMap.Values
                .OrderBy(e => e.GmProgram ?? (e.GmPercNote.HasValue ? 1000 + e.GmPercNote.Value : 2000))
                .ThenBy(e => e.Id, StringComparer.Ordinal)
                .ToList();

            var activeBank = new SidFontBank { Entries = sortedEntries };
            var allBanks = new Dictionary<string, SidFontBank>(preservedProfileBanks, StringComparer.OrdinalIgnoreCase)
            {
                [targetProfileKey] = activeBank,
            };
            var activeCov = SidFontArchive.ComputeCoverage(sortedEntries);
            var covs = new Dictionary<string, SidFontCoverageInfo>(preservedProfileCoverages, StringComparer.OrdinalIgnoreCase)
            {
                [targetProfileKey] = activeCov,
            };

            var manifest = baseManifest with
            {
                UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                Coverage = activeCov,
                ProfileCoverages = covs,
            };
            return new SidFontFile
            {
                Manifest = manifest,
                Bank = activeBank,
                Visuals = visuals.Select(v => v.Clone()).ToList(),
                ActiveProfile = targetProfileKey,
                ProfileBanks = allBanks,
            };
        }

        var build = SidTables.BuildTablesAndInstruments(new List<List<int>>(), modelNorm, multispeed);
        var sectionFilter = new NativeFilterSpec();

        var planSlots = new List<SidFontClusterSlot>(programs.Length * regs.Length * durs.Length + drumNotes.Length);
        var melodicWork = new List<MelodicWorkItem>();
        var drumWork = new List<DrumWorkItem>();
        var pendingPerEntry = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var neighborCache = new ConcurrentDictionary<string, List<(string EntryId, float[] Sig, NativeSidGenome Genome, NativeFilterSpec Filter, float Loss)>>(StringComparer.Ordinal);
        var programRegSpecCache = new ConcurrentDictionary<int, (int[] Anchors, Dictionary<string, int[]> Pitches, int[]? KeyRange)>();
        int skipped = 0;

        foreach (int prog in programs)
        {
            string entryId = $"gm:{prog:D3}";
            string entryName = SidFontGmCatalog.GetMelodicName(prog);
            string category = SidFontCategories.ForGmProgram(prog);
            entryMap.TryGetValue(entryId, out var existingEntry);
            var (entryAnchors, entryPitches, entryKeyRange) = ResolveEntryRegisterSpec(existingEntry, prog, null, sf2Path, programRegSpecCache);

            var seedCandidates = new List<SeedCandidate>(2);
            if (effectiveSeedMode is "mapped" or "both")
            {
                int mappedId = Math.Clamp(SidTables.MapProgsAndRoleToInst(new HashSet<int> { prog }, 0), 1, GmPrograms.BaseInstCount);
                var mappedIns = build.Instruments[mappedId - 1];
                var (mappedGenome, _, _, _) = GenomeTables.ReadGenomeDetailed(mappedIns, build.Tables, multispeed);
                seedCandidates.Add(new SeedCandidate("mapped", mappedId, mappedGenome));
            }
            if (effectiveSeedMode is "best" or "both" && bestStaticMap is not null && bestStaticMap.TryGetValue(prog, out var bestHit))
            {
                var bestIns = build.Instruments[bestHit.InstId - 1];
                var (bestGenome, _, _, _) = GenomeTables.ReadGenomeDetailed(bestIns, build.Tables, multispeed);
                seedCandidates.Add(new SeedCandidate("best", bestHit.InstId, bestGenome));
            }
            if (seedCandidates.Count == 0)
            {
                int fallbackId = Math.Clamp(SidTables.MapProgsAndRoleToInst(new HashSet<int> { prog }, 0), 1, GmPrograms.BaseInstCount);
                var (fbGenome, _, _, _) = GenomeTables.ReadGenomeDetailed(build.Instruments[fallbackId - 1], build.Tables, multispeed);
                seedCandidates.Add(new SeedCandidate("mapped", fallbackId, fbGenome));
            }

            float? entryMedian = existingEntry is not null
                ? SidFontDeviationHelper.ComputeEntryMedianLoss(existingEntry)
                : null;
            float deviationMin = Math.Max(0f, options.DeviationMin);

            foreach (string reg in regs)
            {
                int regOrder = SidFontRegisterSpecs.Order[reg];
                int[] pitches = entryPitches[reg];
                foreach (string dur in durs)
                {
                    foreach (string vel in vels)
                    {
                        string cellKey = SidFontCellKey.Format(reg, dur, vel, "retrigger");
                        int slotIdx = planSlots.Count;

                        if (existingEntry is { UserLocked: true })
                        {
                            SidFontCell? lockedCell = existingEntry.Cells.FirstOrDefault(c =>
                                string.Equals(c.Register, reg, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(c.Duration, dur, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(c.VelocityBand, vel, StringComparison.OrdinalIgnoreCase));
                            float? lockedLoss = lockedCell is { Tiers.Count: > 0 } ? lockedCell.Tiers.Min(t => t.Loss) : null;
                            planSlots.Add(new SidFontClusterSlot(
                                slotIdx, entryId, entryName, false, category, cellKey,
                                SidFontClusterState.Done, lockedLoss, null, lockedCell?.TotalRestarts ?? 0));
                            skipped++;
                            continue;
                        }

                        SidFontCell? matchedCell = existingEntry?.Cells.FirstOrDefault(c =>
                            string.Equals(c.Register, reg, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(c.Duration, dur, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(c.VelocityBand, vel, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(c.Articulation, "retrigger", StringComparison.OrdinalIgnoreCase));
                        if (matchedCell is { UserLocked: true })
                        {
                            float? cellLockLoss = matchedCell.Tiers.Count > 0 ? matchedCell.Tiers.Min(t => t.Loss) : null;
                            planSlots.Add(new SidFontClusterSlot(
                                slotIdx, entryId, entryName, false, category, cellKey,
                                SidFontClusterState.Done, cellLockLoss, null, matchedCell.TotalRestarts));
                            skipped++;
                            continue;
                        }
                        SidFontCell? existingCell = matchedCell is { Tiers.Count: > 0 } ? matchedCell : null;

                        SidFontCellAlias? existingAlias = null;
                        existingEntry?.Aliases?.TryGetValue(cellKey, out existingAlias);

                        if (existingAlias is { IsSilentProbe: true })
                        {
                            planSlots.Add(new SidFontClusterSlot(
                                slotIdx, entryId, entryName, false, category, cellKey,
                                SidFontClusterState.Skipped, null, SidFontCellAlias.SilentProbeReason, 0));
                            skipped++;
                            continue;
                        }

                        float cellDeviation = existingEntry is not null
                            ? SidFontDeviationHelper.ComputeCellDeviation(
                                existingEntry, existingCell, existingAlias, options.DeviationMetric, entryMedian, cellKey)
                            : 0f;
                        bool deviationFiltered = deviationMin > 0f;
                        bool forceNative = false;

                        if (existingCell is not null)
                        {
                            if (existingCell.UserLocked)
                            {
                                float? lockLoss = existingCell.Tiers.Count > 0 ? existingCell.Tiers.Min(t => t.Loss) : null;
                                planSlots.Add(new SidFontClusterSlot(
                                    slotIdx, entryId, entryName, false, category, cellKey,
                                    SidFontClusterState.Done, lockLoss, null, existingCell.TotalRestarts));
                                skipped++;
                                continue;
                            }
                            if (options.OnlyMissing1v && SidFontArchive.CellHasSingleVoiceTier(existingCell))
                            {
                                float retrigBest = existingCell.Tiers.Min(t => t.Loss);
                                if (options.Legato && NeedsCompanionLegatoRepair(existingEntry, reg, dur, vel, retrigBest, improve, improveAbove, options.AutoTrainer, maxRestarts, out var legCell1v, out float legLoss1v, onlyMissing1v: true))
                                {
                                    var (legDurOrder, legGateSec) = SidFontDurationSpecs.Specs[dur];
                                    int legVelOrder = vel switch { "mid" => 0, "soft" => 1, "hard" => 2, _ => 3 };
                                    ulong legRawSeed = (ulong)(1364 + prog * 100 + regOrder * 10 + legDurOrder * 3 + legVelOrder);
                                    ulong legBaseSeed = SidFontSeedHelper.ComputeSeedForRestartPass(legRawSeed, legCell1v.TotalRestarts);
                                    planSlots.Add(new SidFontClusterSlot(
                                        slotIdx, entryId, entryName, false, category, cellKey,
                                        SidFontClusterState.Queued, legLoss1v, "legato_missing_1v", legCell1v.TotalRestarts));
                                    melodicWork.Add(new MelodicWorkItem(
                                        slotIdx, prog, entryId, entryName, reg, dur, vel, cellKey,
                                        pitches, legGateSec, legBaseSeed, seedCandidates, existingCell,
                                        ForceNative: false, DeviationDelta: cellDeviation, ExistingAlias: existingAlias,
                                        RegisterAnchors: entryAnchors,
                                        KeyRange: entryKeyRange,
                                        LegatoRepairOnly: true));
                                    pendingPerEntry.AddOrUpdate(entryId, 1, (_, cur) => cur + 1);
                                    continue;
                                }
                                planSlots.Add(new SidFontClusterSlot(
                                    slotIdx, entryId, entryName, false, category, cellKey,
                                    SidFontClusterState.Done, retrigBest, null, existingCell.TotalRestarts));
                                skipped++;
                                continue;
                            }
                            var (oldBest, skipCell) = EvaluateExistingCellSkip(
                                existingCell, options.AutoTrainer, improveAbove,
                                deviationFiltered, cellDeviation, deviationMin,
                                improve, resume, options.BucketDrainOnly, maxRestarts, multispeed);

                            if (!options.OnlyMissing1v && skipCell)
                            {
                                if (NeedsCompanionLegatoRepair(existingEntry, reg, dur, vel, oldBest, improve, improveAbove, options.AutoTrainer, maxRestarts, out var legCell, out float legLoss))
                                {
                                    var (legDurOrder, legGateSec) = SidFontDurationSpecs.Specs[dur];
                                    int legVelOrder = vel switch { "mid" => 0, "soft" => 1, "hard" => 2, _ => 3 };
                                    ulong legRawSeed = (ulong)(1364 + prog * 100 + regOrder * 10 + legDurOrder * 3 + legVelOrder);
                                    ulong legBaseSeed = SidFontSeedHelper.ComputeSeedForRestartPass(legRawSeed, legCell.TotalRestarts);
                                    planSlots.Add(new SidFontClusterSlot(
                                        slotIdx, entryId, entryName, false, category, cellKey,
                                        SidFontClusterState.Queued, legLoss, "legato_repair", legCell.TotalRestarts));
                                    melodicWork.Add(new MelodicWorkItem(
                                        slotIdx, prog, entryId, entryName, reg, dur, vel, cellKey,
                                        pitches, legGateSec, legBaseSeed, seedCandidates, existingCell,
                                        ForceNative: false, DeviationDelta: cellDeviation, ExistingAlias: existingAlias,
                                        RegisterAnchors: entryAnchors,
                                        KeyRange: entryKeyRange,
                                        LegatoRepairOnly: true));
                                    pendingPerEntry.AddOrUpdate(entryId, 1, (_, cur) => cur + 1);
                                    continue;
                                }
                                planSlots.Add(new SidFontClusterSlot(
                                    slotIdx, entryId, entryName, false, category, cellKey,
                                    SidFontClusterState.Done, oldBest, null, existingCell.TotalRestarts));
                                skipped++;
                                continue;
                            }

                            planSlots.Add(new SidFontClusterSlot(
                                slotIdx, entryId, entryName, false, category, cellKey,
                                SidFontClusterState.Queued, oldBest, null, existingCell.TotalRestarts));
                        }
                        else if ((improve || resume || options.AutoTrainer) && existingAlias is not null)
                        {
                            bool percussive = string.Equals(existingAlias.Reason, "percussive_decay", StringComparison.OrdinalIgnoreCase);
                            bool isAutoFillAlias = string.Equals(existingAlias.Reason, "cross_eval_fill", StringComparison.OrdinalIgnoreCase);
                            bool shouldRetryAlias = !options.OnlyMissing1v && ShouldRetryExistingAliasForMode(
                                deviationFiltered, cellDeviation, deviationMin, options.AutoTrainer, percussive,
                                isAutoFillAlias, improve, options.Resume, options.BucketDrainOnly,
                                existingAlias.EvalLoss, improveAbove, maxRestarts, existingAlias.TotalRestarts);
                            if (!options.OnlyMissing1v && !shouldRetryAlias && ShouldRetrySpikeAlias(improve, improveAbove, existingAlias, maxRestarts))
                                shouldRetryAlias = true;

                            if (!shouldRetryAlias)
                            {
                                float refRetrigLoss = existingAlias.EvalLoss ?? float.PositiveInfinity;
                                if (!percussive && (!options.OnlyMissing1v || options.Legato) && NeedsCompanionLegatoRepair(existingEntry, reg, dur, vel, refRetrigLoss, improve, improveAbove, options.AutoTrainer, maxRestarts, out var legCellAl, out float legLossAl, onlyMissing1v: options.OnlyMissing1v))
                                {
                                    var (legDurOrder, legGateSec) = SidFontDurationSpecs.Specs[dur];
                                    int legVelOrder = vel switch { "mid" => 0, "soft" => 1, "hard" => 2, _ => 3 };
                                    ulong legRawSeed = (ulong)(1364 + prog * 100 + regOrder * 10 + legDurOrder * 3 + legVelOrder);
                                    ulong legBaseSeed = SidFontSeedHelper.ComputeSeedForRestartPass(legRawSeed, legCellAl.TotalRestarts);
                                    planSlots.Add(new SidFontClusterSlot(
                                        slotIdx, entryId, entryName, false, category, cellKey,
                                        SidFontClusterState.Queued, legLossAl, options.OnlyMissing1v ? "legato_missing_1v" : "legato_repair", legCellAl.TotalRestarts));
                                    melodicWork.Add(new MelodicWorkItem(
                                        slotIdx, prog, entryId, entryName, reg, dur, vel, cellKey,
                                        pitches, legGateSec, legBaseSeed, seedCandidates, ExistingCell: null,
                                        ForceNative: false, DeviationDelta: cellDeviation, ExistingAlias: existingAlias,
                                        RegisterAnchors: entryAnchors,
                                        KeyRange: entryKeyRange,
                                        LegatoRepairOnly: true));
                                    pendingPerEntry.AddOrUpdate(entryId, 1, (_, cur) => cur + 1);
                                    continue;
                                }
                                planSlots.Add(new SidFontClusterSlot(
                                    slotIdx, entryId, entryName, false, category, cellKey,
                                    SidFontClusterState.Aliased, existingAlias.EvalLoss, existingAlias.Reason, existingAlias.TotalRestarts));
                                skipped++;
                                continue;
                            }

                            forceNative = deviationFiltered || options.AutoTrainer;
                            planSlots.Add(new SidFontClusterSlot(
                                slotIdx, entryId, entryName, false, category, cellKey,
                                SidFontClusterState.Queued, existingAlias.EvalLoss, existingAlias.Reason, existingAlias.TotalRestarts));
                        }
                        else
                        {
                            if (options.OnlyMissing1v || (deviationFiltered && cellDeviation <= deviationMin))
                            {
                                planSlots.Add(new SidFontClusterSlot(
                                    slotIdx, entryId, entryName, false, category, cellKey,
                                    SidFontClusterState.Skipped, null, null, 0));
                                skipped++;
                                continue;
                            }
                            forceNative = deviationFiltered || options.AutoTrainer;
                            planSlots.Add(new SidFontClusterSlot(
                                slotIdx, entryId, entryName, false, category, cellKey,
                                SidFontClusterState.Queued, null, null, 0));
                        }

                        var (durOrder, gateSec) = SidFontDurationSpecs.Specs[dur];
                        int prevRestarts = existingCell?.TotalRestarts ?? 0;
                        int velOrder = vel switch { "mid" => 0, "soft" => 1, "hard" => 2, _ => 3 };
                        ulong rawSeed = (ulong)(1364 + prog * 100 + regOrder * 10 + durOrder * 3 + velOrder);
                        ulong baseSeed = SidFontSeedHelper.ComputeSeedForRestartPass(rawSeed, prevRestarts);

                        melodicWork.Add(new MelodicWorkItem(
                            slotIdx, prog, entryId, entryName, reg, dur, vel, cellKey,
                            pitches, gateSec, baseSeed, seedCandidates, existingCell,
                            ForceNative: forceNative, DeviationDelta: cellDeviation, ExistingAlias: existingAlias,
                            RegisterAnchors: entryAnchors,
                            KeyRange: entryKeyRange));
                        pendingPerEntry.AddOrUpdate(entryId, 1, (_, cur) => cur + 1);
                    }
                }
            }
        }

        var combosToRun = new List<SidFontComboSpec>();
        var seenComboIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (options.Combos is { Count: > 0 } explicitCombos)
        {
            foreach (var combo in explicitCombos)
            {
                if (combo.Layers is not { Count: >= 2 })
                    continue;
                string cid = string.IsNullOrWhiteSpace(combo.Id)
                    ? $"combo:gm_{SidFontEntry.BuildComboProgramKey(combo.Layers.Select(l => l.Program))}"
                    : combo.Id;
                if (seenComboIds.Add(cid))
                    combosToRun.Add(new SidFontComboSpec { Id = cid, Name = combo.Name, Layers = combo.Layers });
            }
        }
        if (options.IncludeCombos)
        {
            HashSet<string>? comboIdFilter = options.ComboIds is not null
                ? new HashSet<string>(options.ComboIds, StringComparer.OrdinalIgnoreCase)
                : null;
            if (comboIdFilter is null || comboIdFilter.Count > 0)
            {
                foreach (var entry in entryMap.Values.OrderBy(e => e.Id, StringComparer.Ordinal))
                {
                    if (entry.ComboLayers is not { Count: >= 2 })
                        continue;
                    if (comboIdFilter is not null && !comboIdFilter.Contains(entry.Id))
                        continue;
                    if (seenComboIds.Add(entry.Id))
                        combosToRun.Add(new SidFontComboSpec { Id = entry.Id, Name = entry.Name, Layers = [.. entry.ComboLayers] });
                }
            }
        }

        if (combosToRun.Count > 0)
        {
            foreach (var combo in combosToRun)
            {
                if (combo.Layers is not { Count: >= 2 })
                    continue;

                string entryId = combo.Id;
                string entryName = string.IsNullOrWhiteSpace(combo.Name) ? entryId : combo.Name;
                string category = SidFontCategories.Combo;
                int primaryProg = Math.Clamp(combo.Layers[0].Program, 0, 127);
                var comboProgSet = combo.Layers.Select(l => Math.Clamp(l.Program, 0, 127)).ToHashSet();
                entryMap.TryGetValue(entryId, out var existingEntry);
                var (entryAnchors, entryPitches, entryKeyRange) = ResolveEntryRegisterSpec(existingEntry, primaryProg, combo.Layers, sf2Path, programRegSpecCache);

                var seedCandidates = new List<SeedCandidate>(2);
                if (effectiveSeedMode is "mapped" or "both")
                {
                    int mappedId = Math.Clamp(SidTables.MapProgsAndRoleToInst(comboProgSet, 0), 1, GmPrograms.BaseInstCount);
                    var mappedIns = build.Instruments[mappedId - 1];
                    var (mappedGenome, _, _, _) = GenomeTables.ReadGenomeDetailed(mappedIns, build.Tables, multispeed);
                    seedCandidates.Add(new SeedCandidate("mapped", mappedId, mappedGenome));
                }
                if (effectiveSeedMode is "best" or "both" && bestStaticMap is not null && bestStaticMap.TryGetValue(primaryProg, out var bestHit))
                {
                    var bestIns = build.Instruments[bestHit.InstId - 1];
                    var (bestGenome, _, _, _) = GenomeTables.ReadGenomeDetailed(bestIns, build.Tables, multispeed);
                    seedCandidates.Add(new SeedCandidate("best", bestHit.InstId, bestGenome));
                }
                if (seedCandidates.Count == 0)
                {
                    int fallbackId = Math.Clamp(SidTables.MapProgsAndRoleToInst(comboProgSet, 0), 1, GmPrograms.BaseInstCount);
                    var (fbGenome, _, _, _) = GenomeTables.ReadGenomeDetailed(build.Instruments[fallbackId - 1], build.Tables, multispeed);
                    seedCandidates.Add(new SeedCandidate("mapped", fallbackId, fbGenome));
                }

                float? entryMedian = existingEntry is not null
                    ? SidFontDeviationHelper.ComputeEntryMedianLoss(existingEntry)
                    : null;
                float deviationMin = Math.Max(0f, options.DeviationMin);

                foreach (string reg in regs)
                {
                    int regOrder = SidFontRegisterSpecs.Order[reg];
                    int[] pitches = entryPitches[reg];
                    foreach (string dur in durs)
                    {
                        foreach (string vel in vels)
                        {
                            string cellKey = SidFontCellKey.Format(reg, dur, vel, "retrigger");
                            int slotIdx = planSlots.Count;

                            if (existingEntry is { UserLocked: true })
                            {
                                SidFontCell? lockedCell = existingEntry.Cells.FirstOrDefault(c =>
                                    string.Equals(c.Register, reg, StringComparison.OrdinalIgnoreCase)
                                    && string.Equals(c.Duration, dur, StringComparison.OrdinalIgnoreCase)
                                    && string.Equals(c.VelocityBand, vel, StringComparison.OrdinalIgnoreCase));
                                float? lockedLoss = lockedCell is { Tiers.Count: > 0 } ? lockedCell.Tiers.Min(t => t.Loss) : null;
                                planSlots.Add(new SidFontClusterSlot(
                                    slotIdx, entryId, entryName, false, category, cellKey,
                                    SidFontClusterState.Done, lockedLoss, null, lockedCell?.TotalRestarts ?? 0));
                                skipped++;
                                continue;
                            }

                            SidFontCell? matchedCell = existingEntry?.Cells.FirstOrDefault(c =>
                                string.Equals(c.Register, reg, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(c.Duration, dur, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(c.VelocityBand, vel, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(c.Articulation, "retrigger", StringComparison.OrdinalIgnoreCase));
                            if (matchedCell is { UserLocked: true })
                            {
                                float? cellLockLoss = matchedCell.Tiers.Count > 0 ? matchedCell.Tiers.Min(t => t.Loss) : null;
                                planSlots.Add(new SidFontClusterSlot(
                                    slotIdx, entryId, entryName, false, category, cellKey,
                                    SidFontClusterState.Done, cellLockLoss, null, matchedCell.TotalRestarts));
                                skipped++;
                                continue;
                            }
                            SidFontCell? existingCell = matchedCell is { Tiers.Count: > 0 } ? matchedCell : null;

                            SidFontCellAlias? existingAlias = null;
                            existingEntry?.Aliases?.TryGetValue(cellKey, out existingAlias);

                            if (existingAlias is { IsSilentProbe: true })
                            {
                                planSlots.Add(new SidFontClusterSlot(
                                    slotIdx, entryId, entryName, false, category, cellKey,
                                    SidFontClusterState.Skipped, null, SidFontCellAlias.SilentProbeReason, 0));
                                skipped++;
                                continue;
                            }

                            float cellDeviation = existingEntry is not null
                                ? SidFontDeviationHelper.ComputeCellDeviation(
                                    existingEntry, existingCell, existingAlias, options.DeviationMetric, entryMedian, cellKey)
                                : 0f;
                            bool deviationFiltered = deviationMin > 0f;
                            bool forceNative = false;

                            if (existingCell is not null)
                            {
                                if (existingCell.UserLocked)
                                {
                                    float? lockLoss = existingCell.Tiers.Count > 0 ? existingCell.Tiers.Min(t => t.Loss) : null;
                                    planSlots.Add(new SidFontClusterSlot(
                                        slotIdx, entryId, entryName, false, category, cellKey,
                                        SidFontClusterState.Done, lockLoss, null, existingCell.TotalRestarts));
                                    skipped++;
                                    continue;
                                }
                                if (options.OnlyMissing1v && SidFontArchive.CellHasSingleVoiceTier(existingCell))
                                {
                                    float retrigBest = existingCell.Tiers.Min(t => t.Loss);
                                    if (options.Legato && NeedsCompanionLegatoRepair(existingEntry, reg, dur, vel, retrigBest, improve, improveAbove, options.AutoTrainer, maxRestarts, out var legCellC1v, out float legLossC1v, onlyMissing1v: true))
                                    {
                                        var (legDurOrder, legGateSec) = SidFontDurationSpecs.Specs[dur];
                                        int legVelOrder = vel switch { "mid" => 0, "soft" => 1, "hard" => 2, _ => 3 };
                                        uint cHashLeg = 0;
                                        foreach (var l in combo.Layers)
                                            cHashLeg = unchecked(cHashLeg * 31u + (uint)(l.Bank * 256 + l.Program + (l.Transpose + 64) * 65536));
                                        ulong legRawSeed = (ulong)(21364 + primaryProg * 100 + regOrder * 10 + legDurOrder * 3 + legVelOrder) ^ ((ulong)cHashLeg << 16);
                                        ulong legBaseSeed = SidFontSeedHelper.ComputeSeedForRestartPass(legRawSeed, legCellC1v.TotalRestarts);
                                        planSlots.Add(new SidFontClusterSlot(
                                            slotIdx, entryId, entryName, false, category, cellKey,
                                            SidFontClusterState.Queued, legLossC1v, "legato_missing_1v", legCellC1v.TotalRestarts));
                                        melodicWork.Add(new MelodicWorkItem(
                                            slotIdx, primaryProg, entryId, entryName, reg, dur, vel, cellKey,
                                            pitches, legGateSec, legBaseSeed, seedCandidates, existingCell,
                                            ForceNative: false, DeviationDelta: cellDeviation, ExistingAlias: existingAlias,
                                            ComboLayers: combo.Layers,
                                            RegisterAnchors: entryAnchors,
                                            KeyRange: entryKeyRange,
                                            LegatoRepairOnly: true));
                                        pendingPerEntry.AddOrUpdate(entryId, 1, (_, cur) => cur + 1);
                                        continue;
                                    }
                                    planSlots.Add(new SidFontClusterSlot(
                                        slotIdx, entryId, entryName, false, category, cellKey,
                                        SidFontClusterState.Done, retrigBest, null, existingCell.TotalRestarts));
                                    skipped++;
                                    continue;
                                }
                                var (oldBest, skipCell) = EvaluateExistingCellSkip(
                                    existingCell, options.AutoTrainer, improveAbove,
                                    deviationFiltered, cellDeviation, deviationMin,
                                    improve, resume, options.BucketDrainOnly, maxRestarts, multispeed);

                                if (!options.OnlyMissing1v && skipCell)
                                {
                                    if (NeedsCompanionLegatoRepair(existingEntry, reg, dur, vel, oldBest, improve, improveAbove, options.AutoTrainer, maxRestarts, out var legCellC, out float legLossC))
                                    {
                                        var (legDurOrder, legGateSec) = SidFontDurationSpecs.Specs[dur];
                                        int legVelOrder = vel switch { "mid" => 0, "soft" => 1, "hard" => 2, _ => 3 };
                                        uint cHashLeg = 0;
                                        foreach (var l in combo.Layers)
                                            cHashLeg = unchecked(cHashLeg * 31u + (uint)(l.Bank * 256 + l.Program + (l.Transpose + 64) * 65536));
                                        ulong legRawSeed = (ulong)(21364 + primaryProg * 100 + regOrder * 10 + legDurOrder * 3 + legVelOrder) ^ ((ulong)cHashLeg << 16);
                                        ulong legBaseSeed = SidFontSeedHelper.ComputeSeedForRestartPass(legRawSeed, legCellC.TotalRestarts);
                                        planSlots.Add(new SidFontClusterSlot(
                                            slotIdx, entryId, entryName, false, category, cellKey,
                                            SidFontClusterState.Queued, legLossC, "legato_repair", legCellC.TotalRestarts));
                                        melodicWork.Add(new MelodicWorkItem(
                                            slotIdx, primaryProg, entryId, entryName, reg, dur, vel, cellKey,
                                            pitches, legGateSec, legBaseSeed, seedCandidates, existingCell,
                                            ForceNative: false, DeviationDelta: cellDeviation, ExistingAlias: existingAlias,
                                            ComboLayers: combo.Layers,
                                            RegisterAnchors: entryAnchors,
                                            KeyRange: entryKeyRange,
                                            LegatoRepairOnly: true));
                                        pendingPerEntry.AddOrUpdate(entryId, 1, (_, cur) => cur + 1);
                                        continue;
                                    }
                                    planSlots.Add(new SidFontClusterSlot(
                                        slotIdx, entryId, entryName, false, category, cellKey,
                                        SidFontClusterState.Done, oldBest, null, existingCell.TotalRestarts));
                                    skipped++;
                                    continue;
                                }

                                planSlots.Add(new SidFontClusterSlot(
                                    slotIdx, entryId, entryName, false, category, cellKey,
                                    SidFontClusterState.Queued, oldBest, null, existingCell.TotalRestarts));
                            }
                            else if ((improve || resume || options.AutoTrainer) && existingAlias is not null)
                            {
                                bool percussive = string.Equals(existingAlias.Reason, "percussive_decay", StringComparison.OrdinalIgnoreCase);
                                bool isAutoFillAlias = string.Equals(existingAlias.Reason, "cross_eval_fill", StringComparison.OrdinalIgnoreCase);
                                bool shouldRetryAlias = !options.OnlyMissing1v && ShouldRetryExistingAliasForMode(
                                    deviationFiltered, cellDeviation, deviationMin, options.AutoTrainer, percussive,
                                    isAutoFillAlias, improve, options.Resume, options.BucketDrainOnly,
                                    existingAlias.EvalLoss, improveAbove, maxRestarts, existingAlias.TotalRestarts);
                                if (!options.OnlyMissing1v && !shouldRetryAlias && ShouldRetrySpikeAlias(improve, improveAbove, existingAlias, maxRestarts))
                                    shouldRetryAlias = true;

                                if (!shouldRetryAlias)
                                {
                                    float refRetrigLossC = existingAlias.EvalLoss ?? float.PositiveInfinity;
                                    if (!percussive && (!options.OnlyMissing1v || options.Legato) && NeedsCompanionLegatoRepair(existingEntry, reg, dur, vel, refRetrigLossC, improve, improveAbove, options.AutoTrainer, maxRestarts, out var legCellCAl, out float legLossCAl, onlyMissing1v: options.OnlyMissing1v))
                                    {
                                        var (legDurOrder, legGateSec) = SidFontDurationSpecs.Specs[dur];
                                        int legVelOrder = vel switch { "mid" => 0, "soft" => 1, "hard" => 2, _ => 3 };
                                        uint cHashLeg = 0;
                                        foreach (var l in combo.Layers)
                                            cHashLeg = unchecked(cHashLeg * 31u + (uint)(l.Bank * 256 + l.Program + (l.Transpose + 64) * 65536));
                                        ulong legRawSeed = (ulong)(21364 + primaryProg * 100 + regOrder * 10 + legDurOrder * 3 + legVelOrder) ^ ((ulong)cHashLeg << 16);
                                        ulong legBaseSeed = SidFontSeedHelper.ComputeSeedForRestartPass(legRawSeed, legCellCAl.TotalRestarts);
                                        planSlots.Add(new SidFontClusterSlot(
                                            slotIdx, entryId, entryName, false, category, cellKey,
                                            SidFontClusterState.Queued, legLossCAl, options.OnlyMissing1v ? "legato_missing_1v" : "legato_repair", legCellCAl.TotalRestarts));
                                        melodicWork.Add(new MelodicWorkItem(
                                            slotIdx, primaryProg, entryId, entryName, reg, dur, vel, cellKey,
                                            pitches, legGateSec, legBaseSeed, seedCandidates, ExistingCell: null,
                                            ForceNative: false, DeviationDelta: cellDeviation, ExistingAlias: existingAlias,
                                            ComboLayers: combo.Layers,
                                            RegisterAnchors: entryAnchors,
                                            KeyRange: entryKeyRange,
                                            LegatoRepairOnly: true));
                                        pendingPerEntry.AddOrUpdate(entryId, 1, (_, cur) => cur + 1);
                                        continue;
                                    }
                                    planSlots.Add(new SidFontClusterSlot(
                                        slotIdx, entryId, entryName, false, category, cellKey,
                                        SidFontClusterState.Aliased, existingAlias.EvalLoss, existingAlias.Reason, existingAlias.TotalRestarts));
                                    skipped++;
                                    continue;
                                }

                                forceNative = deviationFiltered || options.AutoTrainer;
                                planSlots.Add(new SidFontClusterSlot(
                                    slotIdx, entryId, entryName, false, category, cellKey,
                                    SidFontClusterState.Queued, existingAlias.EvalLoss, existingAlias.Reason, existingAlias.TotalRestarts));
                            }
                            else
                            {
                                if (options.OnlyMissing1v || (deviationFiltered && cellDeviation <= deviationMin))
                                {
                                    planSlots.Add(new SidFontClusterSlot(
                                        slotIdx, entryId, entryName, false, category, cellKey,
                                        SidFontClusterState.Skipped, null, null, 0));
                                    skipped++;
                                    continue;
                                }
                                forceNative = deviationFiltered || options.AutoTrainer;
                                planSlots.Add(new SidFontClusterSlot(
                                    slotIdx, entryId, entryName, false, category, cellKey,
                                    SidFontClusterState.Queued, null, null, 0));
                            }

                            var (durOrder, gateSec) = SidFontDurationSpecs.Specs[dur];
                            int prevRestarts = existingCell?.TotalRestarts ?? 0;
                            int velOrder = vel switch { "mid" => 0, "soft" => 1, "hard" => 2, _ => 3 };
                            uint comboHash = 0;
                            foreach (var l in combo.Layers)
                                comboHash = unchecked(comboHash * 31u + (uint)(l.Bank * 256 + l.Program + (l.Transpose + 64) * 65536));
                            ulong rawSeed = (ulong)(21364 + primaryProg * 100 + regOrder * 10 + durOrder * 3 + velOrder) ^ ((ulong)comboHash << 16);
                            ulong baseSeed = SidFontSeedHelper.ComputeSeedForRestartPass(rawSeed, prevRestarts);

                            melodicWork.Add(new MelodicWorkItem(
                                slotIdx, primaryProg, entryId, entryName, reg, dur, vel, cellKey,
                                pitches, gateSec, baseSeed, seedCandidates, existingCell,
                                ForceNative: forceNative, DeviationDelta: cellDeviation, ExistingAlias: existingAlias,
                                ComboLayers: combo.Layers,
                                RegisterAnchors: entryAnchors,
                                KeyRange: entryKeyRange));
                            pendingPerEntry.AddOrUpdate(entryId, 1, (_, cur) => cur + 1);
                        }
                    }
                }
            }
        }

        int[] drumKits = options.DrumKits is { Count: > 0 }
            ? options.DrumKits.Select(k => Math.Clamp(k, 0, 127)).Distinct().OrderBy(k => k).ToArray()
            : [0];
        bool canDedupAgainstKit0 = options.DeviationMin <= 0f && !options.BucketDrainOnly && drumKits.Contains(0) && drumNotes.Length > 0 && drumKits.Any(k => k > 0) && NativeDsp.IsAvailable();
        var drumHashToKit0 = new Dictionary<(int Note, ulong Hash), bool>();
        if (drumNotes.Length > 0 && drumKits.Any(k => k > 0) && NativeDsp.IsAvailable())
        {
            foreach (int note0 in drumNotes)
            {
                string kit0EntryId = SidFontEntry.BuildDrumEntryId(note0, 0);
                if (!canDedupAgainstKit0 && !entryMap.ContainsKey(kit0EntryId))
                    continue;
                ulong h0 = NativeDsp.GetSf2DrumNoteHash(sf2Path, 0, note0);
                if (h0 != 0)
                    drumHashToKit0[(note0, h0)] = true;
            }
        }
        int dedupedKitDrums = 0;

        foreach (int kit in drumKits)
        foreach (int note in drumNotes)
        {
            string entryId = SidFontEntry.BuildDrumEntryId(note, kit);
            string entryName = kit > 0
                ? $"{SidFontGmCatalog.GetPercussionName(note)} (Kit {kit})"
                : SidFontGmCatalog.GetPercussionName(note);
            string cellKey = SidFontCellKey.Format("any", "short", "mid", "retrigger");
            int slotIdx = planSlots.Count;
            if (kit > 0 && NativeDsp.IsAvailable())
            {
                ulong kitHash = NativeDsp.GetSf2DrumNoteHash(sf2Path, kit, note);
                if (kitHash == 0 || drumHashToKit0.ContainsKey((note, kitHash)))
                {
                    planSlots.Add(new SidFontClusterSlot(
                        slotIdx, entryId, entryName, true, SidFontCategories.Drums, cellKey,
                        SidFontClusterState.Skipped, null, kitHash == 0 ? "missing_in_sf2" : "same_as_kit0", 0));
                    dedupedKitDrums++;
                    skipped++;
                    continue;
                }
            }

            SidFontCell? existingDrumCell = null;
            if (entryMap.TryGetValue(entryId, out var existingDrum))
            {
                var matchedDrumCell = existingDrum.Cells.FirstOrDefault();
                existingDrumCell = existingDrum.Cells.FirstOrDefault(c => c.Tiers.Count > 0);
                float? existingLoss = existingDrumCell is not null ? existingDrumCell.Tiers.Min(t => t.Loss) : null;

                if (existingDrum.UserLocked || matchedDrumCell is { UserLocked: true })
                {
                    planSlots.Add(new SidFontClusterSlot(
                        slotIdx, entryId, entryName, true, SidFontCategories.Drums, cellKey,
                        SidFontClusterState.Done, existingLoss, null, existingDrumCell?.TotalRestarts ?? 0));
                    skipped++;
                    continue;
                }

                if (existingDrumCell is not null)
                {
                    if (existingDrumCell.UserLocked || (options.OnlyMissing1v && SidFontArchive.CellHasSingleVoiceTier(existingDrumCell)))
                    {
                        planSlots.Add(new SidFontClusterSlot(
                            slotIdx, entryId, entryName, true, SidFontCategories.Drums, cellKey,
                            SidFontClusterState.Done, existingLoss, null, existingDrumCell.TotalRestarts));
                        skipped++;
                        continue;
                    }
                    var (_, skipDrum) = EvaluateExistingCellSkip(
                        existingDrumCell, options.AutoTrainer, improveAbove,
                        deviationFiltered: options.AutoTrainer && options.DeviationMin > 0f,
                        cellDeviation: existingLoss!.Value,
                        deviationMin: options.DeviationMin,
                        improve, resume, options.BucketDrainOnly, maxRestarts, multispeed);
                    if (!options.OnlyMissing1v && skipDrum)
                    {
                        planSlots.Add(new SidFontClusterSlot(
                            slotIdx, entryId, entryName, true, SidFontCategories.Drums, cellKey,
                            SidFontClusterState.Done, existingLoss, null, existingDrumCell.TotalRestarts));
                        skipped++;
                        continue;
                    }
                }
                else if (options.OnlyMissing1v)
                {
                    planSlots.Add(new SidFontClusterSlot(
                        slotIdx, entryId, entryName, true, SidFontCategories.Drums, cellKey,
                        SidFontClusterState.Skipped, null, null, 0));
                    skipped++;
                    continue;
                }

                planSlots.Add(new SidFontClusterSlot(
                    slotIdx, entryId, entryName, true, SidFontCategories.Drums, cellKey,
                    SidFontClusterState.Queued, existingLoss, null, existingDrumCell?.TotalRestarts ?? 0));
            }
            else
            {
                if (options.OnlyMissing1v || options.DeviationMin > 0f)
                {
                    planSlots.Add(new SidFontClusterSlot(
                        slotIdx, entryId, entryName, true, SidFontCategories.Drums, cellKey,
                        SidFontClusterState.Skipped, null, null, 0));
                    skipped++;
                    continue;
                }
                planSlots.Add(new SidFontClusterSlot(
                    slotIdx, entryId, entryName, true, SidFontCategories.Drums, cellKey,
                    SidFontClusterState.Queued, null, null, 0));
            }

            ulong drumSeed = (ulong)(10000L + kit * 100003L + note * 131L);
            float drumDev = existingDrumCell is { Tiers.Count: > 0 } ? existingDrumCell.Tiers.Min(t => t.Loss) : 0f;
            drumWork.Add(new DrumWorkItem(slotIdx, note, entryId, entryName, cellKey, drumSeed, existingDrumCell, drumDev, kit));
            pendingPerEntry.AddOrUpdate(entryId, 1, (_, cur) => cur + 1);
        }
        if (dedupedKitDrums > 0)
            OnLog?.Invoke($"[sidfont-build] SF2 drum-kit dedup: skipped {dedupedKitDrums} identical or missing kit notes.");

        var initialEntryRefs = new Dictionary<string, SidFontEntry>(entryMap, StringComparer.Ordinal);

        var bucketStore = File.Exists(SidFontBucketStore.GetDefaultBucketPath(outPath))
            ? SidFontBucketStore.LoadOrCreate(outPath)
            : null;

        if (options.BucketDrainOnly)
        {
            if (bucketStore is null)
            {
                OnLog?.Invoke("[sidfont-build] BucketDrainOnly: no .sidseeds found; nothing to drain.");
                return new SidFontBuildSummary(outPath, 0, skipped, entryMap.Count, visuals.Count, swTotal.Elapsed.TotalSeconds, false, false);
            }
            (melodicWork, drumWork, skipped) = FilterWorkItemsForBucketDrain(
                options, bucketStore, melodicWork, drumWork, planSlots, pendingPerEntry, skipped);
        }
        else if (options.DeviationMin > 0f && !options.AutoTrainer)
        {
            melodicWork.Sort((a, b) => b.DeviationDelta.CompareTo(a.DeviationDelta));
            drumWork.Sort((a, b) => b.DeviationDelta.CompareTo(a.DeviationDelta));
        }

        OnPlanReady?.Invoke(planSlots);

        int totalPending = melodicWork.Count + drumWork.Count;
        int totalRequested = totalPending + skipped;
        byte maxInnerThreads = ResolveIntraThreads(options, totalPending, workers, Environment.ProcessorCount);
        OnLog?.Invoke($"[sidfont-build] Out={outPath} | Chip={modelNorm} {multispeed}x | Rate={sampleRate}Hz | Effort={effortLabel} ({iters} iters) | Melodic={melodicWork.Count} | Drums={drumWork.Count} | Skipped={skipped} | Workers={workers}");

        if (melodicWork.Count > 0)
            _ = RenderSf2Probe(sf2Path, [melodicWork[0].Program], melodicWork[0].Pitches[0], melodicWork[0].GateSec, melodicWork[0].GateSec + 0.25f, sampleRate, isPerc: false);
        else if (drumWork.Count > 0)
        {
            float firstDrumGateSec = ResolveDynamicDrumGateSec(sf2Path, drumWork[0].Note, sampleRate, drumWork[0].DrumKit);
            _ = RenderDynamicDrumProbe(sf2Path, drumWork[0].Note, sampleRate, gateSec: firstDrumGateSec, drumKit: drumWork[0].DrumKit);
        }

        var tracker = new SidFontProgressTracker(totalRequested, workers, subProgressReader: ReadWorkerSubProgress);
        if (skipped > 0)
            tracker.MarkSkipped(skipped);

        var progressFileSync = new Lock();
        void EmitProgress(SidFontProgressSnapshot snap)
        {
            if (!string.IsNullOrWhiteSpace(options.ProgressJsonPath))
            {
                lock (progressFileSync)
                {
                    WriteJsonAtomic(options.ProgressJsonPath, snap);
                }
            }
            OnProgress?.Invoke(snap);
        }

        EmitProgress(tracker.GetSnapshot());

        using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task monitorTask = Task.Run(async () =>
        {
            var jsonInterval = TimeSpan.FromSeconds(2);
            var swJson = Stopwatch.StartNew();

            while (!monitorCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(500, monitorCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (swJson.Elapsed >= jsonInterval)
                {
                    EmitProgress(tracker.GetSnapshot());
                    swJson.Restart();
                }
            }
        }, monitorCts.Token);

        var sync = new object();
        using var checkpointWriter = new AsyncCheckpointWriter(
            outPath,
            () =>
            {
                lock (sync)
                    return BuildSnapshot();
            },
            onAfterCheckpoint: () => bucketStore?.SaveIfDirty());
        bool cancelled = false;

        var ctx = new BuildRunContext
        {
            Options = options,
            Ct = ct,
            SwTotal = swTotal,
            Is6581 = is6581,
            ModelNorm = modelNorm,
            Multispeed = multispeed,
            Preset = preset,
            EffortLabel = effortLabel,
            SampleRate = sampleRate,
            Iters = iters,
            Workers = workers,
            Restarts = restarts,
            MaxRestarts = maxRestarts,
            Improve = improve,
            TargetLoss = targetLoss,
            Sf2Path = sf2Path,
            OutPath = outPath,
            MaxInnerThreads = maxInnerThreads,
            SectionFilter = sectionFilter,
            EntryMap = entryMap,
            Visuals = visuals,
            Sync = sync,
            PendingPerEntry = pendingPerEntry,
            NeighborCache = neighborCache,
            CrossEvalTargetsCache = new ConcurrentDictionary<string, Lazy<List<CrossEvalTarget>>>(StringComparer.Ordinal),
            Tracker = tracker,
            CheckpointWriter = checkpointWriter,
            EmitProgress = EmitProgress,
            Skipped = skipped,
            BucketStore = bucketStore,
        };

        try
        {
            ExecuteBuildWorkLoops(ctx, melodicWork, drumWork, ct);

            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                OnLog?.Invoke("[sidfont-build] Build cancelled cleanly; latest checkpoint preserved.");
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            OnLog?.Invoke("[sidfont-build] Build cancelled cleanly; latest checkpoint preserved.");
        }
        catch (AggregateException ae) when (ae.InnerExceptions.All(e => e is OperationCanceledException))
        {
            cancelled = true;
            OnLog?.Invoke("[sidfont-build] Build cancelled cleanly; latest checkpoint preserved.");
        }
        finally
        {
            monitorCts.Cancel();
            try
            {
                monitorTask.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
            }
        }

        checkpointWriter.FlushAndStop();
        ctx.BucketStore?.SaveIfDirty();
        EmitProgress(tracker.GetSnapshot());

        RunPostBuildFinalization(ctx, initialEntryRefs, entryMap, outPath, BuildSnapshot, cancelled);

        swTotal.Stop();
        OnLog?.Invoke(string.Format(CultureInfo.InvariantCulture,
            "[sidfont-build] Done in {0:F2}s: computed={1}, skipped={2}, entries={3}, visuals={4} -> {5}",
            swTotal.Elapsed.TotalSeconds, ctx.NewlyComputed, ctx.Skipped, entryMap.Count, visuals.Count, outPath));

        return new SidFontBuildSummary(
            OutputPath: outPath,
            ComputedCells: ctx.NewlyComputed,
            SkippedCells: ctx.Skipped,
            TotalEntries: entryMap.Count,
            VisualCount: visuals.Count,
            ElapsedSec: swTotal.Elapsed.TotalSeconds,
            StoppedByTimeLimit: Volatile.Read(ref ctx.StoppedByTimeLimit) != 0,
            Cancelled: cancelled);
    }

    private static (List<MelodicWorkItem> Melodic, List<DrumWorkItem> Drums, int Skipped) FilterWorkItemsForBucketDrain(
        SidFontBuildOptions options,
        SidFontBucketStore bucketStore,
        List<MelodicWorkItem> melodicWork,
        List<DrumWorkItem> drumWork,
        List<SidFontClusterSlot> planSlots,
        ConcurrentDictionary<string, int> pendingPerEntry,
        int skipped)
    {
        var filteredMelodic = melodicWork
            .Select(m => (Item: m, Score: m.LegatoRepairOnly
                ? 0f
                : bucketStore.GetBestUnconsumedScore($"{m.EntryId}|{m.CellKey}", includeMulti: options.CrossSid)))
            .Where(x => x.Score is not null)
            .OrderBy(x => x.Score!.Value)
            .Select(x => x.Item)
            .ToList();
        var filteredDrums = drumWork
            .Select(d => (Item: d, Score: bucketStore.GetBestUnconsumedScore($"{d.EntryId}|{d.CellKey}", includeMulti: options.CrossSid)))
            .Where(x => x.Score is not null)
            .OrderBy(x => x.Score!.Value)
            .Select(x => x.Item)
            .ToList();

        var keptSlots = new HashSet<int>();
        pendingPerEntry.Clear();
        foreach (var m in filteredMelodic)
        {
            keptSlots.Add(m.SlotIndex);
            pendingPerEntry.AddOrUpdate(m.EntryId, 1, (_, cur) => cur + 1);
        }
        foreach (var d in filteredDrums)
        {
            keptSlots.Add(d.SlotIndex);
            pendingPerEntry.AddOrUpdate(d.EntryId, 1, (_, cur) => cur + 1);
        }
        for (int si = 0; si < planSlots.Count; si++)
        {
            if (planSlots[si].InitialState == SidFontClusterState.Queued && !keptSlots.Contains(planSlots[si].Index))
            {
                planSlots[si] = planSlots[si] with { InitialState = SidFontClusterState.Skipped };
                skipped++;
            }
        }
        return (filteredMelodic, filteredDrums, skipped);
    }

    private void ExecuteBuildWorkLoops(
        BuildRunContext ctx,
        List<MelodicWorkItem> melodicWork,
        List<DrumWorkItem> drumWork,
        CancellationToken ct)
    {
        if (ctx.Options.AutoTrainer)
        {
            if (melodicWork.Count > 0 || drumWork.Count > 0)
                RunAutoTrainerLoop(ctx, melodicWork, drumWork);
            return;
        }

        if (melodicWork.Count > 0 && drumWork.Count > 0 && ctx.Workers > 1)
        {
            var sharedDrumQueue = new ConcurrentQueue<DrumWorkItem>(drumWork);
            int melodicW = Math.Min(ctx.Workers, melodicWork.Count);
            int extraDrumW = Math.Min(drumWork.Count, Math.Max(0, ctx.Workers - melodicW));
            var parallelRuns = new List<Task>(1 + extraDrumW)
            {
                Task.Run(() => RunMelodicScheduler(ctx, melodicWork, sharedDrumQueue), ct),
            };
            for (int dw = 0; dw < extraDrumW; dw++)
            {
                int drumWorkerId = melodicW + dw;
                parallelRuns.Add(Task.Run(() => DrainDrumQueue(ctx, sharedDrumQueue, drumWorkerId), ct));
            }
            Task.WaitAll(parallelRuns);
            return;
        }

        if (melodicWork.Count > 0)
            RunMelodicScheduler(ctx, melodicWork);
        if (Volatile.Read(ref ctx.StoppedByTimeLimit) == 0 && drumWork.Count > 0)
            RunDrumWorkerLoop(ctx, drumWork);
    }

    private void RunPostBuildFinalization(
        BuildRunContext ctx,
        Dictionary<string, SidFontEntry> initialEntryRefs,
        Dictionary<string, SidFontEntry> entryMap,
        string outPath,
        Func<SidFontFile> buildSnapshot,
        bool cancelled)
    {
        if (!cancelled)
        {
            int anyPostFixedInt = 0;
            if (!ctx.Options.NoCrossEval)
            {
                var (initialChangedIds, finalizeIds) = ComputePostBuildDirtyEntries(initialEntryRefs, entryMap);
                var changedEntryIds = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
                foreach (string cid in initialChangedIds)
                    changedEntryIds[cid] = 1;

                if (finalizeIds.Count > 0)
                {
                    Parallel.ForEach(
                        finalizeIds,
                        new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount) },
                        eid =>
                        {
                            if (FinalizeEntryAliases(ctx, eid))
                            {
                                changedEntryIds[eid] = 1;
                                Interlocked.Exchange(ref anyPostFixedInt, 1);
                            }
                        });
                }

                if (changedEntryIds.Count > 0)
                {
                    var crossUpdatedIds = ApplyCrossEntryTierInheritance(ctx, new HashSet<string>(changedEntryIds.Keys, StringComparer.Ordinal));
                    if (crossUpdatedIds.Count > 0)
                    {
                        anyPostFixedInt = 1;
                        Parallel.ForEach(
                            crossUpdatedIds,
                            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount) },
                            eid => FinalizeEntryAliases(ctx, eid));
                    }
                }
            }
            if (anyPostFixedInt != 0 || !File.Exists(outPath))
                SidFontArchive.Save(outPath, buildSnapshot());
        }
        else if (!File.Exists(outPath))
        {
            SidFontArchive.Save(outPath, buildSnapshot());
        }
    }

    private sealed class BuildRunContext
    {
        public required SidFontBuildOptions Options { get; init; }
        public required CancellationToken Ct { get; init; }
        public required Stopwatch SwTotal { get; init; }
        public required bool Is6581 { get; init; }
        public required string ModelNorm { get; init; }
        public required int Multispeed { get; init; }
        public required AutotuneEffortConfig Preset { get; init; }
        public required string EffortLabel { get; init; }
        public required uint SampleRate { get; init; }
        public required int Iters { get; init; }
        public required int Workers { get; init; }
        public required int Restarts { get; init; }
        public required int MaxRestarts { get; init; }
        public required bool Improve { get; init; }
        public required float TargetLoss { get; init; }
        public required string Sf2Path { get; init; }
        public required string OutPath { get; init; }
        public required byte MaxInnerThreads { get; init; }
        public required NativeFilterSpec SectionFilter { get; init; }
        public required Dictionary<string, SidFontEntry> EntryMap { get; init; }
        public ConcurrentDictionary<string, long> EntryVersions { get; } = new(StringComparer.Ordinal);
        public required List<SidFontVisualRecord> Visuals { get; init; }
        public required object Sync { get; init; }
        public required ConcurrentDictionary<string, int> PendingPerEntry { get; init; }
        public required ConcurrentDictionary<string, List<(string EntryId, float[] Sig, NativeSidGenome Genome, NativeFilterSpec Filter, float Loss)>> NeighborCache { get; init; }
        public SidFontBucketStore? BucketStore { get; init; }
        public required ConcurrentDictionary<string, Lazy<List<CrossEvalTarget>>> CrossEvalTargetsCache { get; init; }
        public ConcurrentDictionary<(string EntryId, ulong TierHash, string TargetKey), float> CrossEvalExactLossCache { get; } = new();
        public Sf2ProbeCache Sf2ProbeCache { get; } = new(Sf2ProbeCacheMaxEntries);
        public required SidFontProgressTracker Tracker { get; init; }
        public required AsyncCheckpointWriter CheckpointWriter { get; init; }
        public required Action<SidFontProgressSnapshot> EmitProgress { get; init; }
        public int Skipped;
        public int NewlyComputed;
        public int StoppedByTimeLimit;
    }

    private sealed class BoundedLruCache<TKey, TValue> where TKey : notnull
    {
        private readonly int _capacity;
        private readonly object _gate = new();
        private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _map;
        private readonly LinkedList<(TKey Key, TValue Value)> _lru = new();

        public BoundedLruCache(int capacity)
        {
            _capacity = Math.Max(1, capacity);
            _map = new Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>>(_capacity);
        }

        public bool TryGetValue(TKey key, out TValue value)
        {
            lock (_gate)
            {
                if (_map.TryGetValue(key, out var node))
                {
                    if (!ReferenceEquals(_lru.First, node))
                    {
                        _lru.Remove(node);
                        _lru.AddFirst(node);
                    }
                    value = node.Value.Value;
                    return true;
                }
            }
            value = default!;
            return false;
        }

        public void Set(TKey key, TValue value)
        {
            lock (_gate)
            {
                if (_map.TryGetValue(key, out var existing))
                {
                    existing.Value = (key, value);
                    if (!ReferenceEquals(_lru.First, existing))
                    {
                        _lru.Remove(existing);
                        _lru.AddFirst(existing);
                    }
                    return;
                }

                if (_map.Count >= _capacity && _lru.Last is { } oldest)
                {
                    _lru.RemoveLast();
                    _map.Remove(oldest.Value.Key);
                }

                var node = _lru.AddFirst((key, value));
                _map[key] = node;
            }
        }
    }

    private sealed class Sf2ProbeCache(int capacity)
    {
        private readonly BoundedLruCache<Sf2ProbeCacheKey, float[]> _inner = new(capacity);
        public bool TryGetValue(Sf2ProbeCacheKey key, out float[] value) => _inner.TryGetValue(key, out value);
        public void Set(Sf2ProbeCacheKey key, float[] value) => _inner.Set(key, value);
    }

    private void CommitCellAliasAndNotify(
        BuildRunContext ctx,
        MelodicWorkItem item,
        int workerId,
        string label,
        string targetKey,
        SidFontCellAlias alias,
        string aliasReasonTag,
        int prevRestarts,
        SidFontMutationReason mutationReason,
        string summaryFallback,
        string? detail = null,
        bool ensureCompanionLegato = false,
        Action<string, float?, float?>? onBeforeNotify = null)
    {
        string entryNameSnap = item.EntryName;
        int entryCellsCountSnap = 0;
        float entryBestLossSnap = float.PositiveInfinity;
        bool entryDone;
        string entryUpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        lock (ctx.Sync)
        {
            if (!ctx.EntryMap.TryGetValue(item.EntryId, out var existingEntry))
            {
                existingEntry = CreateNewMelodicEntry(
                    item,
                    [],
                    new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase) { [item.CellKey] = alias },
                    null,
                    entryUpdatedUtc) with
                {
                    RegisterAnchors = item.RegisterAnchors,
                    KeyRange = item.KeyRange,
                };
            }
            else
            {
                bool canPruneZombie = ResolveAliasTargetCell(existingEntry, targetKey, maxHops: 6) is not null;
                existingEntry = ApplyAliasAndPruneZombieCell(
                    existingEntry, item.CellKey, alias,
                    pruneExistingCell: canPruneZombie,
                    item.RegisterAnchors, item.KeyRange, entryUpdatedUtc);
            }

            if (ensureCompanionLegato && ctx.Options.Legato)
                existingEntry = EnsureCompanionPercussiveLegatoAliases(existingEntry);

            ctx.EntryMap[item.EntryId] = existingEntry;
            ctx.EntryVersions.AddOrUpdate(item.EntryId, 1, (_, v) => v + 1);
            entryNameSnap = existingEntry.Name;
            entryCellsCountSnap = existingEntry.Cells.Count;
            if (existingEntry.Cells.Count > 0)
                entryBestLossSnap = existingEntry.Cells
                    .Where(c => c.Tiers.Count > 0)
                    .Select(c => c.Tiers.Min(t => t.Loss))
                    .DefaultIfEmpty(float.PositiveInfinity)
                    .Min();

            Interlocked.Increment(ref ctx.Skipped);
            entryDone = ctx.PendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
            if (!entryDone)
                ctx.CheckpointWriter.RequestSave();
        }

        FinalizeAndSaveEntryIfDone(ctx,
            item.EntryId,
            ref entryNameSnap,
            ref entryBestLossSnap,
            ref entryCellsCountSnap,
            entryDone);

        onBeforeNotify?.Invoke(label, alias.EvalLoss, alias.DeltaLoss);

        ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.Skipped);
        ctx.Tracker.MarkSkipped(1);
        ctx.EmitProgress(ctx.Tracker.GetSnapshot());
        OnCellCompleted?.Invoke(
            item.SlotIndex, workerId, item.EntryId, item.CellKey,
            SidFontClusterState.Aliased, alias.EvalLoss, aliasReasonTag, false, prevRestarts);
        OnMutation?.Invoke(new SidFontMutationEvent(
            DateTime.UtcNow, item.EntryId, item.EntryName, item.CellKey,
            SidFontMutationKind.CrossEvalAlias, targetKey,
            item.ExistingAlias?.EvalLoss, alias.EvalLoss,
            summaryFallback, [], workerId, mutationReason, detail));
        if (entryDone)
            OnInstrumentCompleted?.Invoke(item.EntryId, entryNameSnap, float.IsFinite(entryBestLossSnap) ? entryBestLossSnap : 0f, entryCellsCountSnap, ctx.OutPath);
    }

    private void CommitEntryUpdateAndNotify(
        BuildRunContext ctx,
        int slotIndex,
        int workerId,
        string entryId,
        string entryName,
        string cellKey,
        string label,
        float prunedBestLoss,
        int cumulativeRestarts,
        bool wasImproved,
        bool wasTierImproved,
        SidFontEntry entrySnap,
        IReadOnlyList<SidFontVisualRecord>? visualsSnap,
        ref float entryBestLossSnap,
        ref int entryCellsCountSnap,
        bool entryDone,
        bool finalizeIfDone,
        string logSuffix,
        string tierKinds,
        SidFontMutationKind mKind,
        string? sourceKey,
        float? beforeBest,
        string mSummary,
        SidFontMutationReason mReason,
        IReadOnlyList<SidFontTierDiff> diffs)
    {
        OnEntryUpdated?.Invoke(ctx.OutPath, entrySnap, visualsSnap);

        string entryNameFinal = entryName;
        if (finalizeIfDone)
        {
            FinalizeAndSaveEntryIfDone(ctx,
                entryId,
                ref entryNameFinal,
                ref entryBestLossSnap,
                ref entryCellsCountSnap,
                entryDone);
        }

        var snap = ctx.Tracker.MarkCompleted(workerId, label, prunedBestLoss);
        ctx.EmitProgress(snap);
        OnLog?.Invoke(FormatCompletedLine(snap, $"{label} ({entryName}){logSuffix}", prunedBestLoss, tierKinds));

        SidFontClusterState doneState = wasImproved
            ? SidFontClusterState.Improved
            : (wasTierImproved ? SidFontClusterState.TierImproved : SidFontClusterState.Done);
        OnCellCompleted?.Invoke(
            slotIndex, workerId, entryId, cellKey,
            doneState, prunedBestLoss, null, wasImproved, cumulativeRestarts);
        OnMutation?.Invoke(new SidFontMutationEvent(
            DateTime.UtcNow, entryId, entryName, cellKey,
            mKind, sourceKey, beforeBest, prunedBestLoss, mSummary, diffs, workerId, mReason));
        if (entryDone)
            OnInstrumentCompleted?.Invoke(entryId, entryNameFinal, entryBestLossSnap, entryCellsCountSnap, ctx.OutPath);
    }

    private bool FinalizeEntryAliases(BuildRunContext ctx, string entryId, int workerId = -1)
    {
        if (ctx.Options.NoCrossEval)
        {
            SidFontEntry? prunedSnap = null;
            IReadOnlyList<SidFontVisualRecord>? prunedVisuals = null;
            lock (ctx.Sync)
            {
                if (ctx.EntryMap.TryGetValue(entryId, out var cur))
                {
                    var cleaned = PruneAliasZombieCells(cur, out bool pruned);
                    if (pruned)
                    {
                        ctx.EntryMap[entryId] = cleaned;
                        ctx.EntryVersions.AddOrUpdate(entryId, 1, (_, v) => v + 1);
                        prunedSnap = cleaned;
                        prunedVisuals = ctx.Visuals.Count > 0 ? ctx.Visuals.ToArray() : null;
                        ctx.CheckpointWriter.RequestSave();
                    }
                }
            }
            if (prunedSnap is not null)
            {
                OnEntryUpdated?.Invoke(ctx.OutPath, prunedSnap, prunedVisuals);
                return true;
            }
            return false;
        }
        bool stageNotified = false;
        try
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                SidFontEntry? snap;
                long verBefore;
                lock (ctx.Sync)
                {
                    ctx.EntryMap.TryGetValue(entryId, out snap);
                    verBefore = ctx.EntryVersions.GetValueOrDefault(entryId, 0);
                }
                if (snap is null)
                    return false;

                if (workerId >= 0 && !stageNotified)
                {
                    stageNotified = true;
                    OnWorkerStageChanged?.Invoke(workerId, snap.Name, "Cross-Eval / Aliase");
                }

                List<CrossEvalTarget>? cachedTargets = null;
                if (snap.GmProgram is int || snap.ComboLayers is { Count: >= 2 })
                {
                    int prog = snap.GmProgram ?? Math.Clamp(snap.ComboLayers![0].Program, 0, 127);
                    var comboLayersSnap = snap.ComboLayers;
                    int[]? anchorsSnap = snap.RegisterAnchors;
                    int[]? keyRangeSnap = snap.KeyRange;
                    cachedTargets = ctx.CrossEvalTargetsCache.GetOrAdd(
                        entryId,
                        _ => new Lazy<List<CrossEvalTarget>>(
                            () => BuildCrossEvalTargets(prog, comboLayersSnap, ctx.Sf2Path, ctx.SampleRate, null, anchorsSnap, keyRangeSnap),
                            LazyThreadSafetyMode.ExecutionAndPublication)).Value;
                }

                Action<SidFontMutationEvent>? taggedMut = OnMutation is { } mut
                    ? ev => mut(ev with { WorkerId = workerId })
                    : null;

                SidFontEntry? updated = FinalizeEntryAliasesCoreCached(
                    snap, ctx.Sf2Path, ctx.SampleRate, ctx.Is6581, ctx.Multispeed,
                    ensureCompanionLegato: ctx.Options.Legato,
                    forceReevalAliases: true,
                    useExtendedEval: true,
                    cachedTargets: cachedTargets,
                    exactLossCache: ctx.CrossEvalExactLossCache,
                    onMutation: taggedMut);
                if (updated is null)
                    return false;

                IReadOnlyList<SidFontVisualRecord>? visualsSnap;
                lock (ctx.Sync)
                {
                    long verNow = ctx.EntryVersions.GetValueOrDefault(entryId, 0);
                    if (verNow != verBefore)
                        continue;
                    ctx.EntryMap[entryId] = updated;
                    ctx.EntryVersions[entryId] = verNow + 1;
                    visualsSnap = ctx.Visuals.Count > 0 ? ctx.Visuals.ToArray() : null;
                    ctx.CheckpointWriter.RequestSave();
                }
                OnEntryUpdated?.Invoke(ctx.OutPath, updated, visualsSnap);
                return true;
            }
            return false;
        }
        finally
        {
            if (stageNotified && workerId >= 0)
                OnWorkerStageChanged?.Invoke(workerId, "", "");
        }
    }

    private void FinalizeAndSaveEntryIfDone(
        BuildRunContext ctx,
        string entryId,
        ref string entryNameSnap,
        ref float entryBestLossSnap,
        ref int entryCellsCountSnap,
        bool entryDone)
    {
        if (!entryDone)
            return;

        FinalizeEntryAliases(ctx, entryId);
        lock (ctx.Sync)
        {
            if (ctx.EntryMap.TryGetValue(entryId, out var finalEntry))
            {
                entryNameSnap = finalEntry.Name;
                entryCellsCountSnap = finalEntry.Cells.Count;
                if (finalEntry.Cells.Count > 0)
                {
                    entryBestLossSnap = finalEntry.Cells
                        .Where(c => c.Tiers.Count > 0)
                        .Select(c => c.Tiers.Min(t => t.Loss))
                        .DefaultIfEmpty(entryBestLossSnap)
                        .Min();
                }
            }
            ctx.CheckpointWriter.RequestSave();
        }
    }

    private void DrainDrumQueue(BuildRunContext ctx, ConcurrentQueue<DrumWorkItem> drumQueue, int workerId)
    {
        while (!ctx.Ct.IsCancellationRequested && Volatile.Read(ref ctx.StoppedByTimeLimit) == 0)
        {
            if (drumQueue.IsEmpty)
            {
                lock (_dynamicWorkerLock) Monitor.PulseAll(_dynamicWorkerLock);
                return;
            }
            if (ctx.Options.DynamicWorkers)
                WaitForDynamicWorkerGate(workerId, ctx.Ct, () => !drumQueue.IsEmpty);
            if (ctx.Ct.IsCancellationRequested || Volatile.Read(ref ctx.StoppedByTimeLimit) != 0)
                return;

            if (!drumQueue.TryDequeue(out var item))
            {
                lock (_dynamicWorkerLock) Monitor.PulseAll(_dynamicWorkerLock);
                return;
            }

            ProcessDrumItem(ctx, item, workerId);
        }
    }

    private void RunMelodicScheduler(
        BuildRunContext ctx,
        List<MelodicWorkItem> melodicWork,
        ConcurrentQueue<DrumWorkItem>? sharedDrumQueue = null)
    {
            static (string EntryId, string Reg, string Dur, string Vel) KeyOf(MelodicWorkItem m)
                => (m.EntryId, m.Reg.ToLowerInvariant(), m.Dur.ToLowerInvariant(), m.Vel.ToLowerInvariant());

            var allRunKeys = new HashSet<(string EntryId, string Reg, string Dur, string Vel)>(
                melodicWork.Select(KeyOf));
            var schedLock = new object();
            var remaining = new List<MelodicWorkItem>(melodicWork);
            int melodicRemainingCount = melodicWork.Count;
            var unfinishedKeys = new HashSet<(string EntryId, string Reg, string Dur, string Vel)>(allRunKeys);

            int GetItemPriority(MelodicWorkItem m)
            {
                string reg = m.Reg.ToLowerInvariant();
                string dur = m.Dur.ToLowerInvariant();
                string vel = m.Vel.ToLowerInvariant();

                if (vel == "mid")
                {
                    if (dur == "long") return 0;
                    bool longMidPending = unfinishedKeys.Contains((m.EntryId, reg, "long", "mid"));
                    if (!longMidPending) return 1;
                    return dur == "short" ? 3 : -1;
                }

                if (unfinishedKeys.Contains((m.EntryId, reg, dur, "mid")))
                    return -1;
                // Also wait for (reg, "long", "mid") if (reg, dur, "mid") wasn't part of this run
                if (!allRunKeys.Contains((m.EntryId, reg, dur, "mid"))
                    && unfinishedKeys.Contains((m.EntryId, reg, "long", "mid")))
                    return -1;
                // Ensure (reg, "long", vel) settles before (reg, "sustained", vel) so sustained
                // percussive-decay aliases resolve chained targets (e.g. long/soft -> long/mid) on first pass.
                if (dur == "sustained" && unfinishedKeys.Contains((m.EntryId, reg, "long", vel)))
                    return -1;
                return 2;
            }

            using var cancelReg = ctx.Ct.Register(() =>
            {
                lock (schedLock) Monitor.PulseAll(schedLock);
            });

            int workerCount = Math.Min(ctx.Workers, melodicWork.Count);
            var workerTasks = new Task[workerCount];
            for (int w = 0; w < workerCount; w++)
            {
                int dynSlot = w;
                workerTasks[w] = Task.Run(() =>
                {
                    while (true)
                    {
                        if (Volatile.Read(ref melodicRemainingCount) <= 0)
                        {
                            if (sharedDrumQueue is not null && !ctx.Ct.IsCancellationRequested && Volatile.Read(ref ctx.StoppedByTimeLimit) == 0)
                                DrainDrumQueue(ctx, sharedDrumQueue, dynSlot);
                            lock (_dynamicWorkerLock) Monitor.PulseAll(_dynamicWorkerLock);
                            return;
                        }
                        if (ctx.Options.DynamicWorkers)
                        {
                            WaitForDynamicWorkerGate(dynSlot, ctx.Ct, () => Volatile.Read(ref melodicRemainingCount) > 0);
                        }
                        if (ctx.Ct.IsCancellationRequested || Volatile.Read(ref ctx.StoppedByTimeLimit) != 0)
                        {
                            lock (_dynamicWorkerLock) Monitor.PulseAll(_dynamicWorkerLock);
                            return;
                        }

                        MelodicWorkItem? nextItem = null;
                        bool queueDrained = false;
                        lock (schedLock)
                        {
                            while (true)
                            {
                                if (ctx.Ct.IsCancellationRequested || Volatile.Read(ref ctx.StoppedByTimeLimit) != 0)
                                    return;
                                if (remaining.Count == 0)
                                {
                                    queueDrained = true;
                                    break;
                                }

                                int bestIdx = -1;
                                int bestPrio = int.MaxValue;
                                for (int i = 0; i < remaining.Count; i++)
                                {
                                    int prio = GetItemPriority(remaining[i]);
                                    if (prio >= 0 && prio < bestPrio)
                                    {
                                        bestPrio = prio;
                                        bestIdx = i;
                                        if (prio == 0) break;
                                    }
                                }

                                if (bestIdx >= 0)
                                {
                                    nextItem = remaining[bestIdx];
                                    remaining.RemoveAt(bestIdx);
                                    Interlocked.Decrement(ref melodicRemainingCount);
                                    break;
                                }

                                Monitor.Wait(schedLock);
                            }
                        }
                        if (queueDrained || nextItem is null)
                        {
                            if (sharedDrumQueue is not null && !ctx.Ct.IsCancellationRequested && Volatile.Read(ref ctx.StoppedByTimeLimit) == 0)
                                DrainDrumQueue(ctx, sharedDrumQueue, dynSlot);
                            lock (_dynamicWorkerLock) Monitor.PulseAll(_dynamicWorkerLock);
                            return;
                        }

                        try
                        {
                            ProcessMelodicItem(ctx, nextItem, dynSlot);
                        }
                        finally
                        {
                            lock (schedLock)
                            {
                                unfinishedKeys.Remove(KeyOf(nextItem));
                                Monitor.PulseAll(schedLock);
                            }
                        }
                    }
                });
            }

            Task.WaitAll(workerTasks);
    }

    public static string FormatCompletedLine(SidFontProgressSnapshot snap, string label, float bestLoss, string tiers)
    {
        int done = snap.CompletedItems + snap.SkippedItems;
        double pct = snap.TotalItems > 0 ? Math.Clamp(done * 100.0 / snap.TotalItems, 0.0, 100.0) : 100.0;
        string etaText = FormatEta(snap.EtaSec);
        return string.Format(CultureInfo.InvariantCulture,
            "[{0}/{1} | {2:F1}% | {3:F2}/min | ETA {4}] {5} -> best={6:F4} (tiers={7})",
            done, snap.TotalItems, pct, snap.ItemsPerMin, etaText, label, bestLoss, tiers);
    }

    public static string FormatActiveWorker(SidFontWorkerStatus w)
    {
        string baseLabel = $"W{w.WorkerId}={w.ItemLabel}:{w.Stage}";
        if (string.IsNullOrEmpty(w.SubStage))
            return baseLabel;

        string detail = w.SubStage;
        if (w.FunnelTotal is > 1 && w.FunnelActive is > 0 && w.SubStage.StartsWith("Funnel", StringComparison.Ordinal))
        {
            detail = w.FunnelActive == w.FunnelTotal
                ? $"F{w.FunnelTotal}"
                : $"F{w.FunnelTotal}->{w.FunnelActive}";
        }
        string pctPart = w.SubPercent.HasValue ? $" {w.SubPercent.Value}%" : "";
        string lossPart = w.CurrentLoss is { } loss && float.IsFinite(loss)
            ? string.Create(CultureInfo.InvariantCulture, $" {loss:F3}")
            : "";
        return $"{baseLabel}({detail}{pctPart}{lossPart})";
    }

    private static string FormatEta(double? etaSec)
    {
        if (!etaSec.HasValue)
            return "--";
        int totalSec = Math.Max(0, (int)Math.Round(etaSec.Value));
        if (totalSec < 60)
            return $"{totalSec}s";
        int mins = totalSec / 60;
        int secs = totalSec % 60;
        if (mins < 60)
            return $"{mins}m{secs:D2}s";
        int hrs = mins / 60;
        int remMins = mins % 60;
        return $"{hrs}h{remMins:D2}m";
    }

    internal static List<SidFontTierDiff> BuildTierDiffs(
        IReadOnlyList<SidFontTier>? beforeTiers,
        IReadOnlyList<SidFontTier>? afterTiers,
        IReadOnlySet<string>? inheritedKinds = null)
    {
        var beforeMap = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        if (beforeTiers is not null)
        {
            foreach (var t in beforeTiers)
            {
                if (!beforeMap.TryGetValue(t.Kind, out float cur) || !float.IsFinite(cur) || cur <= 0f || (float.IsFinite(t.Loss) && t.Loss > 0f && t.Loss < cur))
                    beforeMap[t.Kind] = t.Loss;
            }
        }
        var afterMap = new Dictionary<string, SidFontTier>(StringComparer.OrdinalIgnoreCase);
        if (afterTiers is not null)
        {
            foreach (var t in afterTiers)
            {
                if (!afterMap.TryGetValue(t.Kind, out var cur) || !float.IsFinite(cur.Loss) || cur.Loss <= 0f || (float.IsFinite(t.Loss) && t.Loss > 0f && t.Loss < cur.Loss))
                    afterMap[t.Kind] = t;
            }
        }

        var allKinds = beforeMap.Keys
            .Concat(afterMap.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(SidFontTierKinds.GetOrderRank)
            .ThenBy(k => k, StringComparer.OrdinalIgnoreCase);

        var diffs = new List<SidFontTierDiff>();
        foreach (string kind in allKinds)
        {
            bool hasB = beforeMap.TryGetValue(kind, out float bLoss);
            bool hasA = afterMap.TryGetValue(kind, out var aTier);
            if (hasB && hasA)
            {
                bool isInh = (inheritedKinds is not null && inheritedKinds.Contains(kind)) || aTier!.IsInherited;
                string action = aTier!.Loss < bLoss - 1e-4f
                    ? (isInh ? "inherited" : "improved")
                    : "kept";
                diffs.Add(new SidFontTierDiff(kind, bLoss, aTier.Loss, action));
            }
            else if (hasA)
            {
                bool isInh = (inheritedKinds is not null && inheritedKinds.Contains(kind)) || aTier!.IsInherited;
                diffs.Add(new SidFontTierDiff(kind, null, aTier!.Loss, isInh ? "inherited" : "new"));
            }
            else if (hasB)
            {
                diffs.Add(new SidFontTierDiff(kind, bLoss, null, "pruned"));
            }
        }
        return diffs;
    }

    internal static (float OldBest, bool Skip) EvaluateExistingCellSkip(
        SidFontCell cell,
        bool autoTrainer,
        float improveAbove,
        bool deviationFiltered,
        float cellDeviation,
        float deviationMin,
        bool improve,
        bool resume,
        bool bucketDrainOnly,
        int maxRestarts,
        int targetMultispeed)
    {
        float oldBest = float.PositiveInfinity;
        float oldWorst = float.NegativeInfinity;
        bool hasZeroTier = false;
        bool hasInheritedTier = false;
        bool hasDefectiveTier = false;
        foreach (var t in cell.Tiers)
        {
            if (!float.IsFinite(t.Loss) || t.Loss <= 0f)
                hasZeroTier = true;
            if (float.IsFinite(t.Loss))
            {
                if (t.Loss < oldBest) oldBest = t.Loss;
                float effectiveTierScore = MathF.Max(t.Loss, SidFontQualityGate.ComputeCompositeScore(t));
                if (effectiveTierScore > oldWorst) oldWorst = effectiveTierScore;
            }
            if (t.IsInherited && t.SourceMultispeed != targetMultispeed)
                hasInheritedTier = true;
            if (SidFontQualityGate.HasTierQualityOrVibratoDefect(t))
                hasDefectiveTier = true;
        }
        if (!float.IsFinite(oldBest)) oldBest = 0f;
        if (!float.IsFinite(oldWorst)) oldWorst = oldBest;
        // Per-tier --improve-above: evaluate against the worst tier so a single healthy tier
        // never hides a catastrophic outlier tier (e.g. dry_1v = 85.3 while same_chip_2v = 1.1).
        float evalLoss = improveAbove > 0f ? oldWorst : oldBest;
        bool skip = ShouldSkipExistingCellForMode(
            hasZeroTier, autoTrainer, hasInheritedTier, evalLoss, improveAbove,
            deviationFiltered, cellDeviation, deviationMin,
            improve, resume, bucketDrainOnly, maxRestarts, cell.TotalRestarts,
            hasDefectiveTier);
        return (oldBest, skip);
    }

    internal static bool ShouldSkipExistingCellForMode(
        bool hasZeroTier,
        bool autoTrainer,
        bool hasInheritedTier,
        float oldBest,
        float improveAbove,
        bool deviationFiltered,
        float cellDeviation,
        float deviationMin,
        bool improve,
        bool resume,
        bool bucketDrainOnly,
        int maxRestarts,
        int totalRestarts,
        bool hasDefectiveTier = false)
    {
        if (hasZeroTier)
            return false;
        if (autoTrainer)
            return (!hasInheritedTier && !hasDefectiveTier && oldBest <= improveAbove)
                || (deviationFiltered && cellDeviation <= deviationMin);
        if (!improve)
            return resume && !bucketDrainOnly;
        return (!hasInheritedTier && !hasDefectiveTier && oldBest <= improveAbove)
            || (maxRestarts > 0 && totalRestarts >= maxRestarts)
            || (deviationFiltered && cellDeviation <= deviationMin);
    }

    internal static bool IsAliasEvalAcceptable(float evalLoss, float targetLoss)
    {
        if (!float.IsFinite(evalLoss) || evalLoss <= 0f || !float.IsFinite(targetLoss) || targetLoss <= 0f)
            return false;
        if (targetLoss <= 3.0f && evalLoss > 5.0f)
            return false;
        return evalLoss <= targetLoss + MathF.Max(0.5f, 0.35f * targetLoss);
    }

    private static bool ShouldRetrySpikeAlias(
        bool improve,
        float improveAbove,
        SidFontCellAlias existingAlias,
        int maxRestarts)
    {
        if (!improve || !IsSkipAliasReason(existingAlias.Reason))
            return false;
        if (maxRestarts > 0 && existingAlias.TotalRestarts >= maxRestarts)
            return false;
        if (existingAlias.EvalLoss is not { } alEval || existingAlias.DeltaLoss is not { } alDelta)
            return false;
        if (improveAbove > 0f && alEval <= improveAbove)
            return false;
        return !IsAliasEvalAcceptable(alEval, alEval - alDelta);
    }

    internal static bool ShouldRetryExistingAliasForMode(
        bool deviationFiltered,
        float cellDeviation,
        float deviationMin,
        bool autoTrainer,
        bool percussive,
        bool isAutoFillAlias,
        bool improve,
        bool resume,
        bool bucketDrainOnly,
        float? evalLoss,
        float improveAbove,
        int maxRestarts,
        int totalRestarts)
    {
        if (deviationFiltered)
            return cellDeviation > deviationMin;
        if (autoTrainer)
            return !percussive;
        if (!improve && resume && (isAutoFillAlias || (bucketDrainOnly && !percussive)))
            return true;
        return improve
            && !percussive
            && (!evalLoss.HasValue || evalLoss.Value <= 0f || evalLoss.Value > improveAbove)
            && (maxRestarts <= 0 || totalRestarts < maxRestarts);
    }

    internal static bool IsWavSilent(ReadOnlySpan<float> wav, float minPeak = 1e-4f)
    {
        for (int i = 0; i < wav.Length; i++)
        {
            if (MathF.Abs(wav[i]) >= minPeak)
                return false;
        }
        return true;
    }

    private static int[] ResolvePrograms(IReadOnlyList<int>? programs, bool includeMelodic)
    {
        if (programs is null)
            return includeMelodic ? Enumerable.Range(0, 128).ToArray() : [];
        return programs.Where(p => p is >= 0 and <= 127).Distinct().ToArray();
    }

    private static int[] ResolveDrums(IReadOnlyList<int>? drums, bool includeDrums)
    {
        if (drums is null)
            return includeDrums
                ? Enumerable.Range(SidFontGmCatalog.MinPercNote, SidFontGmCatalog.MaxPercNote - SidFontGmCatalog.MinPercNote + 1).ToArray()
                : [];
        return drums.Where(n => n >= SidFontGmCatalog.MinPercNote && n <= SidFontGmCatalog.MaxPercNote).Distinct().ToArray();
    }

    private static string[] NormalizeList(IReadOnlyList<string>? values, IEnumerable<string> allowed, string paramName, IReadOnlyList<string> fallback)
    {
        if (values is null || values.Count == 0)
            return [.. fallback];
        var allowedSet = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
        var list = new List<string>(values.Count);
        foreach (string v in values)
        {
            string norm = v.Trim().ToLowerInvariant();
            if (!allowedSet.Contains(norm))
                throw new ArgumentException($"Invalid value '{v}' in {paramName}. Allowed: {string.Join(", ", allowedSet)}", paramName);
            if (!list.Contains(norm))
                list.Add(norm);
        }
        return [.. list];
    }

    private static string[] NormalizeVelocities(IReadOnlyList<string>? values)
    {
        if (values is null || values.Count == 0)
            return ["mid"];
        var list = new List<string>(values.Count);
        foreach (string v in values)
        {
            string norm = v.Trim().ToLowerInvariant();
            if (norm is not ("soft" or "mid" or "hard"))
                throw new ArgumentException($"Invalid velocity band '{v}'. Expected soft|mid|hard.", nameof(values));
            if (!list.Contains(norm))
                list.Add(norm);
        }
        return list
            .OrderBy(v => v switch { "mid" => 0, "soft" => 1, "hard" => 2, _ => 3 })
            .ToArray();
    }

    private static byte ResolveIntraThreads(SidFontBuildOptions options, int pendingCount, int workers, int cpuCount)
    {
        if (!string.IsNullOrWhiteSpace(options.IntraThreadsMode))
        {
            return options.IntraThreadsMode.Trim().ToLowerInvariant() switch
            {
                "0" => 0,
                "1" => 1,
                "auto" => pendingCount > Math.Max(1, cpuCount) && workers >= Math.Max(2, (Math.Max(1, cpuCount) * 3) / 4)
                    ? (byte)1
                    : (byte)0,
                _ => throw new ArgumentException($"Invalid IntraThreadsMode '{options.IntraThreadsMode}'. Expected auto|0|1."),
            };
        }
        return (byte)Math.Clamp(options.IntraThreads, 0, 1);
    }

    private sealed record SeedCandidate(string SeedMode, int SeedInstId, NativeSidGenome SeedGenome);

    private sealed record MelodicWorkItem(
        int SlotIndex,
        int Program,
        string EntryId,
        string EntryName,
        string Reg,
        string Dur,
        string Vel,
        string CellKey,
        int[] Pitches,
        float GateSec,
        ulong BaseSeed,
        List<SeedCandidate> SeedCandidates,
        SidFontCell? ExistingCell = null,
        bool ForceNative = false,
        float DeviationDelta = 0f,
        SidFontCellAlias? ExistingAlias = null,
        IReadOnlyList<SidFontComboLayer>? ComboLayers = null,
        int[]? RegisterAnchors = null,
        int[]? KeyRange = null,
        bool LegatoRepairOnly = false);

    internal static bool NeedsCompanionLegatoRepair(
        SidFontEntry? entry,
        string reg,
        string dur,
        string vel,
        float retriggerLoss,
        bool improve,
        float improveAbove,
        bool autoTrainer,
        int maxRestarts,
        out SidFontCell legatoCell,
        out float legatoBestLoss,
        bool onlyMissing1v = false)
    {
        legatoCell = null!;
        legatoBestLoss = float.PositiveInfinity;
        if (entry is null)
            return false;
        var found = entry.Cells.FirstOrDefault(c =>
            string.Equals(c.Register, reg, StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.Duration, dur, StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.VelocityBand, vel, StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.Articulation, "legato", StringComparison.OrdinalIgnoreCase)
            && c.Tiers.Count > 0);
        if (found is null || found.UserLocked)
            return false;
        float legBest = found.Tiers.Any(t => !float.IsFinite(t.Loss))
            ? float.NaN
            : found.Tiers.Min(t => t.Loss);
        if (onlyMissing1v)
        {
            if (SidFontArchive.CellHasSingleVoiceTier(found))
                return false;
            legatoCell = found;
            legatoBestLoss = legBest;
            return true;
        }
        if (!float.IsFinite(legBest) || legBest <= 0f)
        {
            legatoCell = found;
            legatoBestLoss = legBest;
            return true;
        }
        if (maxRestarts > 0 && found.TotalRestarts >= maxRestarts)
            return false;
        bool legHasDefect = found.Tiers.Any(SidFontQualityGate.HasTierQualityOrVibratoDefect);
        bool shouldRepair = (improve && (legHasDefect || (legBest > improveAbove && legBest > retriggerLoss + 0.05f)))
            || (autoTrainer && (legHasDefect || legBest > retriggerLoss + 0.15f));
        if (!shouldRepair)
            return false;
        legatoCell = found;
        legatoBestLoss = legBest;
        return true;
    }

    private sealed record DrumWorkItem(
        int SlotIndex,
        int Note,
        string EntryId,
        string EntryName,
        string CellKey,
        ulong BaseSeed,
        SidFontCell? ExistingCell = null,
        float DeviationDelta = 0f,
        int DrumKit = 0);

    private static bool AnyTierImproved(IReadOnlyList<SidFontTier> prevTiers, IReadOnlyList<SidFontTier> nextTiers)
    {
        var prevByKind = new Dictionary<string, SidFontTier>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in prevTiers)
        {
            if (!prevByKind.TryGetValue(t.Kind, out var cur)
                || SidFontQualityGate.ComputeCompositeScore(t) < SidFontQualityGate.ComputeCompositeScore(cur))
            {
                prevByKind[t.Kind] = t;
            }
        }

        foreach (var t in nextTiers)
        {
            if (!prevByKind.TryGetValue(t.Kind, out var prevTier)
                || SidFontQualityGate.ShouldReplaceTier(prevTier, t))
            {
                return true;
            }
        }
        return false;
    }

    private sealed class AsyncCheckpointWriter : IDisposable
    {
        private readonly string _outPath;
        private readonly Func<SidFontFile> _snapshotBuilder;
        private readonly Action? _onAfterCheckpoint;
        private readonly TimeSpan _interval;
        private readonly SemaphoreSlim _signal = new(0, 1);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _writerTask;
        private int _dirty;
        private int _disposed;

        public AsyncCheckpointWriter(
            string outPath,
            Func<SidFontFile> snapshotBuilder,
            TimeSpan? interval = null,
            Action? onAfterCheckpoint = null)
        {
            _outPath = outPath;
            _snapshotBuilder = snapshotBuilder;
            _interval = interval ?? TimeSpan.FromSeconds(30);
            _onAfterCheckpoint = onAfterCheckpoint;
            _writerTask = Task.Run(RunLoopAsync);
        }

        public void RequestSave()
        {
            if (Volatile.Read(ref _disposed) != 0 || _cts.IsCancellationRequested)
                return;
            if (Interlocked.Exchange(ref _dirty, 1) == 0)
            {
                try { _signal.Release(); }
                catch (SemaphoreFullException) { }
                catch (ObjectDisposedException) { }
            }
        }

        private async Task RunLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await _signal.WaitAsync(_cts.Token).ConfigureAwait(false);
                    await Task.Delay(_interval, _cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (Interlocked.Exchange(ref _dirty, 0) != 0)
                {
                    SidFontArchive.Save(_outPath, _snapshotBuilder(), System.IO.Compression.CompressionLevel.Fastest);
                    _onAfterCheckpoint?.Invoke();
                }
            }
        }

        public void FlushAndStop()
        {
            _cts.Cancel();
            try { _writerTask.GetAwaiter().GetResult(); } catch { }
            if (Interlocked.Exchange(ref _dirty, 0) != 0)
                SidFontArchive.Save(_outPath, _snapshotBuilder());
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            FlushAndStop();
            _signal.Dispose();
            _cts.Dispose();
        }
    }

    private sealed record ReevalWorkItem(
        int SlotIndex,
        string EntryId,
        string EntryName,
        bool IsDrum,
        int ProgramOrNote,
        string CellKey,
        SidFontCell Cell,
        IReadOnlyList<SidFontComboLayer>? ComboLayers = null,
        int[]? Pitches = null,
        int[]? RegisterAnchors = null,
        int[]? KeyRange = null,
        bool LegatoRepairOnly = false,
        int DrumKit = 0);

    private sealed class AutoTrainerJob
    {
        public MelodicWorkItem? Melodic { get; set; }
        public DrumWorkItem? Drum { get; set; }
        public string EntryId { get; init; } = "";
        public string EntryName { get; init; } = "";
        public string CellKey { get; init; } = "";
        public int SlotIndex { get; init; }
        public float BestLoss { get; set; }
        public float SpecCorr2D { get; set; }
        public float SpecDeltaDb { get; set; }
        public float DeviationDelta { get; set; }
        public bool HasMultiVoice { get; set; }
        public bool IsAlias { get; set; }
        public int HistoricalRestarts { get; set; }
        public int SessionAttempts { get; set; }
        public int ConsecutiveNoGain { get; set; }
        public float LastGain { get; set; }
        public long CooldownUntilSeq { get; set; }
        public float RippleBoost { get; set; }
        public int EscalationStage { get; set; }
        public bool InFlight { get; set; }
    }
}
