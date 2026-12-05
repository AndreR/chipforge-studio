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

public sealed record SidFontBuildOptions
{
    public string Sf2Path { get; init; } = "";
    public string OutputPath { get; init; } = "";
    public string Chip { get; init; } = "8580";
    public int Multispeed { get; init; } = 1;

    /// <summary>When <c>null</c>, expands to <c>0..127</c> if <see cref="IncludeMelodic"/> is true, else empty.</summary>
    public IReadOnlyList<int>? Programs { get; init; }
    public bool IncludeMelodic { get; init; } = true;

    /// <summary>When <c>null</c>, expands to <c>35..81</c> if <see cref="IncludeDrums"/> is true, else empty.</summary>
    public IReadOnlyList<int>? Drums { get; init; }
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
    public int Restarts { get; init; } = 12;
    public int MaxRestarts { get; init; } = 0;
    public bool CrossSid { get; init; } = true;
    public bool SameChipMultiVoice { get; init; } = false;
    public bool OnlyMultiVoiceCandidates { get; init; } = false;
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
    public int MaxDynamicWorkers { get; init; } = Math.Clamp(Environment.ProcessorCount, 4, 32);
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
}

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
public sealed class SidFontBuilderService : IDisposable
{
    public const string CurrentLossVersion = "v8.3";

    private static readonly Dictionary<string, (int Order, int[] Pitches)> RegisterSpecs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["low"] = (0, [36, 43, 48]),
        ["mid"] = (1, [55, 60, 67]),
        ["high"] = (2, [72, 79, 84]),
    };

    private readonly ManualResetEventSlim _pauseGate = new(initialState: true);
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
    public event Action<SidFontProgressSnapshot>? OnProgress;
    public event Action<SidFontAutoTrainerStats>? OnAutoTrainerStats;
    public event Action<int, string>? OnAutoTrainerWorkerAssigned;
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

    private static readonly ConcurrentDictionary<int, SidFontWorkerSubProgress> s_managedSubProgress = new();

    public static SidFontWorkerSubProgress? ReadWorkerSubProgress(int workerId)
    {
        if (s_managedSubProgress.TryGetValue(workerId, out var managed))
            return managed;
        ulong packed = NativeDsp.chipforge_get_worker_subprogress(workerId);
        return DecodeWorkerSubProgress(packed);
    }

    public static int VelocityBandToMidi(string velBand) => velBand.Trim().ToLowerInvariant() switch
    {
        "soft" => 48,
        "mid" => 96,
        "hard" => 127,
        _ => throw new ArgumentException($"Invalid velocity band '{velBand}'. Expected soft|mid|hard.", nameof(velBand)),
    };

    public static float VelocityBandToDyn(string velBand) => velBand.Trim().ToLowerInvariant() switch
    {
        "soft" => 0.40f,
        "mid" => 0.80f,
        "hard" => 1.00f,
        _ => throw new ArgumentException($"Invalid velocity band '{velBand}'. Expected soft|mid|hard.", nameof(velBand)),
    };

    public static int ComputeDrumPassBudget(int requestedRestarts, int maxRestarts, int prevRestarts)
    {
        int clampedRestarts = Math.Max(1, requestedRestarts);
        if (maxRestarts <= 0)
            return clampedRestarts;
        int remainingCap = Math.Max(0, maxRestarts - Math.Max(0, prevRestarts));
        return Math.Min(clampedRestarts, remainingCap);
    }

    /// <summary>
    /// Compares two normalized SF2 reference waveforms (<c>vel</c> vs <c>mid</c>) across 24 ERB bands (in dB)
    /// and 64-point RMS envelope correlation to detect loudness-independent velocity invariance
    /// (e.g. single-layer organs/harpsichords).
    /// </summary>
    public static bool AreVelocityTimbresEquivalent(
        ReadOnlySpan<float> probeVelWav,
        ReadOnlySpan<float> probeMidWav,
        int sampleRate,
        out float meanErbDbDiff,
        out float envCorrelation)
    {
        meanErbDbDiff = float.PositiveInfinity;
        envCorrelation = 0f;

        if (probeVelWav.IsEmpty || probeMidWav.IsEmpty || sampleRate <= 0)
            return false;

        SidFontVisualRecord visVel = SidFontVisuals.ComputeVisualRecord(probeVelWav, sampleRate);
        SidFontVisualRecord visMid = SidFontVisuals.ComputeVisualRecord(probeMidWav, sampleRate);

        float[] erbVel = SidFontVisuals.Compute24BandErbAverage(visVel);
        float[] erbMid = SidFontVisuals.Compute24BandErbAverage(visMid);

        double sumDbDiff = 0.0;
        for (int b = 0; b < 24; b++)
            sumDbDiff += Math.Abs(erbVel[b] - erbMid[b]) * 60.0;
        meanErbDbDiff = (float)(sumDbDiff / 24.0);

        envCorrelation = ComputeRmsCorrelation(visVel.RefRmsCurve, visMid.RefRmsCurve);
        return meanErbDbDiff < 1.0f && envCorrelation >= 0.96f;
    }

    /// <summary>
    /// Selects a warm-start 1-voice <c>(genome, filter)</c> seed from already completed cells for the same
    /// <c>(entry, register)</c>. Priority:
    /// 1) own existing cell <c>(reg, dur, vel, "retrigger")</c> (in <c>--improve</c> mode),
    /// 2) mid-velocity cell for the same duration <c>(reg, dur, "mid", "retrigger")</c>,
    /// 3) canonical base cell <c>(reg, "long", "mid", "retrigger")</c>,
    /// 4) <c>null</c> if no matching completed cell has a valid tier.
    /// </summary>
    public static (NativeSidGenome Genome, NativeFilterSpec Filter)? SelectCrossCellSeed(
        IReadOnlyList<SidFontCell> existingCells,
        string reg,
        string dur,
        string vel)
    {
        if (existingCells is null || existingCells.Count == 0)
            return null;

        SidFontCell? FindCell(string targetDur, string targetVel) =>
            existingCells.FirstOrDefault(c =>
                string.Equals(c.Register, reg, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Duration, targetDur, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.VelocityBand, targetVel, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Articulation, "retrigger", StringComparison.OrdinalIgnoreCase)
                && c.Tiers.Count > 0);

        SidFontCell? chosen = FindCell(dur, vel);
        if (chosen is null && !string.Equals(vel, "mid", StringComparison.OrdinalIgnoreCase))
            chosen = FindCell(dur, "mid");
        if (chosen is null
            && (!string.Equals(dur, "long", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(vel, "mid", StringComparison.OrdinalIgnoreCase)))
        {
            chosen = FindCell("long", "mid");
        }

        if (chosen is null)
            return null;

        SidFontTier? best1v = chosen.Tiers
            .Where(t => t.Voices == 1 && t.Layers.Count > 0)
            .OrderBy(t => t.Loss)
            .FirstOrDefault()
            ?? chosen.Tiers
                .Where(t => t.Layers.Count > 0)
                .OrderBy(t => t.Loss)
                .FirstOrDefault();

        if (best1v is null)
            return null;

        SidFontLayer layer = best1v.Layers[0];
        return (layer.ResolveGenome(), layer.ResolveFilter());
    }

    /// <summary>
    /// Resolves an alias target key (following up to <paramref name="maxHops"/> chained aliases
    /// with cycle detection) to its concrete <see cref="SidFontCell"/> in <paramref name="entry"/>.
    /// </summary>
    public static SidFontCell? ResolveAliasTargetCell(SidFontEntry entry, string targetKey, int maxHops = 4)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(targetKey) || entry.Cells.Count == 0)
            return null;

        static SidFontCell? FindCell(IReadOnlyList<SidFontCell> cells, string reg, string dur, string vel, string art)
        {
            for (int i = 0; i < cells.Count; i++)
            {
                SidFontCell c = cells[i];
                if (c.Tiers.Count > 0
                    && string.Equals(c.Register, reg, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.Duration, dur, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.VelocityBand, vel, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.Articulation, art, StringComparison.OrdinalIgnoreCase))
                {
                    return c;
                }
            }
            return null;
        }

        string currentKey = targetKey;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int hop = 0; hop <= Math.Max(0, maxHops); hop++)
        {
            if (!SidFontCellKey.TryParse(currentKey, out string tReg, out string tDur, out string tVel, out string tArt))
                return null;

            SidFontCell? cell = FindCell(entry.Cells, tReg, tDur, tVel, tArt);
            if (cell is not null)
                return cell;

            if (hop == maxHops || entry.Aliases is null || entry.Aliases.Count == 0)
                return null;

            string normKey = SidFontCellKey.Format(tReg, tDur, tVel, tArt);
            if (!visited.Add(normKey))
                return null;

            SidFontCellAlias? nextAlias = null;
            if (!entry.Aliases.TryGetValue(normKey, out nextAlias))
            {
                foreach (var kv in entry.Aliases)
                {
                    if (string.Equals(kv.Key, normKey, StringComparison.OrdinalIgnoreCase))
                    {
                        nextAlias = kv.Value;
                        break;
                    }
                }
            }

            if (nextAlias is null || string.IsNullOrWhiteSpace(nextAlias.Target))
                return null;

            currentKey = nextAlias.Target;
        }

        return null;
    }

    /// <summary>
    /// Ensures every <c>percussive_decay</c> alias on <c>(reg, "sustained", vel, "retrigger")</c>
    /// has a companion <c>(reg, "sustained", vel, "legato") -&gt; (reg, "long", vel, "legato")</c> alias
    /// when legato builds are enabled (unless a real cell already exists for that key).
    /// </summary>
    public static SidFontEntry EnsureCompanionPercussiveLegatoAliases(SidFontEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Aliases is not { Count: > 0 })
            return entry;

        Dictionary<string, SidFontCellAlias>? aliasMap = null;
        foreach (var (key, alias) in entry.Aliases)
        {
            if (!string.Equals(alias.Reason, "percussive_decay", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!SidFontCellKey.TryParse(key, out string reg, out string dur, out string vel, out string art))
                continue;
            if (!string.Equals(dur, "sustained", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(art, "retrigger", StringComparison.OrdinalIgnoreCase))
                continue;

            bool realCellExists = entry.Cells.Any(c =>
                c.Tiers.Count > 0
                && string.Equals(c.Register, reg, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Duration, "sustained", StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.VelocityBand, vel, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Articulation, "legato", StringComparison.OrdinalIgnoreCase));
            if (realCellExists)
                continue;

            string sustLegatoKey = SidFontCellKey.Format(reg, "sustained", vel, "legato");
            var currentAliases = aliasMap ?? entry.Aliases;
            if (currentAliases.ContainsKey(sustLegatoKey)
                || currentAliases.Keys.Any(k => string.Equals(k, sustLegatoKey, StringComparison.OrdinalIgnoreCase)))
                continue;

            aliasMap ??= new Dictionary<string, SidFontCellAlias>(entry.Aliases, StringComparer.OrdinalIgnoreCase);
            aliasMap[sustLegatoKey] = new SidFontCellAlias
            {
                Target = SidFontCellKey.Format(reg, "long", vel, "legato"),
                Reason = "percussive_decay",
            };
        }

        if (aliasMap is null)
            return entry;

        return entry with { Aliases = aliasMap };
    }

    private static float ComputeRmsCorrelation(byte[] a, byte[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        if (n == 0)
            return 0f;

        double sumA = 0.0, sumB = 0.0;
        for (int i = 0; i < n; i++)
        {
            sumA += a[i];
            sumB += b[i];
        }
        double meanA = sumA / n;
        double meanB = sumB / n;

        double cov = 0.0, varA = 0.0, varB = 0.0;
        for (int i = 0; i < n; i++)
        {
            double da = a[i] - meanA;
            double db = b[i] - meanB;
            cov += da * db;
            varA += da * da;
            varB += db * db;
        }

        if (varA <= 1e-6 && varB <= 1e-6)
            return Math.Abs(meanA - meanB) <= 5.0 ? 1.0f : 0f;
        if (varA <= 1e-6 || varB <= 1e-6)
            return 0f;

        return (float)Math.Clamp(cov / Math.Sqrt(varA * varB), -1.0, 1.0);
    }

    public static SidFontWorkerSubProgress? DecodeWorkerSubProgress(ulong packed)
    {
        if (packed == 0)
            return null;

        int subStageId = (int)(packed >> 56);
        string? subStage = subStageId switch
        {
            1 => "CoarseSweep",
            2 => "FunnelS1",
            3 => "FunnelS2",
            4 => "FunnelS3",
            5 => "LocalPolish",
            6 => "CoordPolish",
            7 => "FilterGrid",
            8 => "RingMod",
            9 => "Cross2v",
            10 => "Cross3v",
            _ => null,
        };
        if (subStage is null)
            return null;

        int subPct = (int)((packed >> 32) & 0xFF);
        int funnelActive = (int)((packed >> 40) & 0xFF);
        int funnelTotal = (int)((packed >> 48) & 0xFF);
        float bestLoss = BitConverter.UInt32BitsToSingle((uint)(packed & 0xFFFF_FFFFu));
        return new SidFontWorkerSubProgress(
            subStage,
            subPct,
            funnelActive,
            funnelTotal,
            float.IsFinite(bestLoss) ? bestLoss : null);
    }

    private SidFontBuildSummary RunCore(SidFontBuildOptions options, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.OutputPath))
            throw new ArgumentException("OutputPath is required.", nameof(options));
        if (string.IsNullOrWhiteSpace(options.Sf2Path) || !File.Exists(options.Sf2Path))
            throw new FileNotFoundException($"SoundFont not found: '{options.Sf2Path}'", options.Sf2Path);
        if (options.Reevaluate)
            return RunReevaluateCore(options, ct);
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
        int initialWorkers = Math.Clamp(options.Workers, 1, 64);
        int workers = options.DynamicWorkers
            ? Math.Clamp(options.MaxDynamicWorkers, initialWorkers, 64)
            : initialWorkers;
        SetTargetWorkerLimit(initialWorkers);
        int restarts = Math.Max(1, options.Restarts);
        int maxRestarts = Math.Max(0, options.MaxRestarts);

        int[] programs = ResolvePrograms(options.Programs, options.IncludeMelodic);
        int[] drumNotes = ResolveDrums(options.Drums, options.IncludeDrums);
        string[] regs = NormalizeList(options.Registers, RegisterSpecs.Keys, "Registers", ["low", "mid", "high"]);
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
                OnLog?.Invoke("[sidfont-build] Coverage matrix CSV not found; falling back to seed-mode mapped.");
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

        var (sf2Size, sf2Sha1Mb) = ComputeSf2Fingerprint(sf2Path);
        uint dspVersion = NativeDsp.chipforge_dsp_version();
        string nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        var entryMap = new Dictionary<string, SidFontEntry>(StringComparer.Ordinal);
        var visuals = new List<SidFontVisualRecord>();
        string createdUtc = nowUtc;

        if (resume && File.Exists(outPath))
        {
            var existing = SidFontArchive.Load(outPath);
            if (!string.Equals(existing.Manifest.PrimaryChip, modelNorm, StringComparison.OrdinalIgnoreCase)
                || existing.Manifest.Multispeed != multispeed)
            {
                throw new InvalidOperationException(
                    $"Existing archive '{outPath}' mismatch (chip={existing.Manifest.PrimaryChip}, multispeed={existing.Manifest.Multispeed}).");
            }
            createdUtc = string.IsNullOrWhiteSpace(existing.Manifest.CreatedUtc) ? nowUtc : existing.Manifest.CreatedUtc;
            visuals.AddRange(existing.Visuals);
            foreach (var entry in existing.Bank.Entries)
                entryMap[entry.Id] = entry;
            OnLog?.Invoke($"[sidfont-build] Resuming '{outPath}': {entryMap.Count} entries, {visuals.Count} visuals.");
        }

        var supportedProfiles = new List<List<string>>
        {
            new() { modelNorm },
            new() { modelNorm, modelNorm },
            new() { modelNorm, modelNorm, modelNorm },
        };

        var baseManifest = new SidFontManifest
        {
            FormatVersion = 1,
            Id = packId,
            Name = packName,
            Author = author,
            Version = "1.0.0",
            Description = options.PackDescription ?? $"Pre-tuned {programs.Length} melodic + {drumNotes.Length} drum SidFont from {Path.GetFileName(sf2Path)}",
            License = license,
            CreatedUtc = createdUtc,
            UpdatedUtc = nowUtc,
            Multispeed = multispeed,
            PrimaryChip = modelNorm,
            SupportedChipProfiles = supportedProfiles,
            Engine = new SidFontEngineInfo
            {
                DspVersion = (int)dspVersion,
                LossVersion = CurrentLossVersion,
                Effort = effortLabel,
                SampleRate = sampleRate,
                AaDecimation = preset.Options.EnableAaDecimation != 0,
            },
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

            var manifest = baseManifest with
            {
                UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                Coverage = SidFontArchive.ComputeCoverage(sortedEntries),
            };
            return new SidFontFile
            {
                Manifest = manifest,
                Bank = new SidFontBank { Entries = sortedEntries },
                Visuals = visuals.Select(v => v.Clone()).ToList(),
            };
        }

        var build = SidTables.BuildTablesAndInstruments(new List<List<int>>(), modelNorm, multispeed);
        var sectionFilter = new NativeFilterSpec();

        var planSlots = new List<SidFontClusterSlot>(programs.Length * regs.Length * durs.Length + drumNotes.Length);
        var melodicWork = new List<MelodicWorkItem>();
        var drumWork = new List<DrumWorkItem>();
        var pendingPerEntry = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var neighborCache = new ConcurrentDictionary<string, List<(float[] Sig, NativeSidGenome Genome, NativeFilterSpec Filter, float Loss)>>(StringComparer.Ordinal);
        int skipped = 0;

        foreach (int prog in programs)
        {
            string entryId = $"gm:{prog:D3}";
            string entryName = SidFontGmCatalog.GetMelodicName(prog);
            string category = SidFontCategories.ForGmProgram(prog);
            entryMap.TryGetValue(entryId, out var existingEntry);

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
                var (regOrder, pitches) = RegisterSpecs[reg];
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

                        SidFontCell? existingCell = existingEntry?.Cells.FirstOrDefault(c =>
                            string.Equals(c.Register, reg, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(c.Duration, dur, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(c.VelocityBand, vel, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(c.Articulation, "retrigger", StringComparison.OrdinalIgnoreCase)
                            && c.Tiers.Count > 0);

                        SidFontCellAlias? existingAlias = null;
                        existingEntry?.Aliases?.TryGetValue(cellKey, out existingAlias);

                        float cellDeviation = existingEntry is not null
                            ? SidFontDeviationHelper.ComputeCellDeviation(
                                existingEntry, existingCell, existingAlias, options.DeviationMetric, entryMedian, cellKey)
                            : 0f;
                        bool deviationFiltered = deviationMin > 0f;
                        bool forceNative = false;

                        if (existingCell is not null)
                        {
                            float oldBest = existingCell.Tiers.Min(t => t.Loss);
                            bool hasInheritedTier = existingCell.Tiers.Any(t => t.IsInherited);
                            bool skipCell = options.AutoTrainer
                                ? (deviationFiltered && cellDeviation <= deviationMin)
                                : (!improve
                                    ? resume
                                    : ((!hasInheritedTier && oldBest <= improveAbove)
                                        || (maxRestarts > 0 && existingCell.TotalRestarts >= maxRestarts)
                                        || (deviationFiltered && cellDeviation <= deviationMin)));

                            if (skipCell)
                            {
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
                            bool shouldRetryAlias = deviationFiltered
                                ? (cellDeviation > deviationMin)
                                : (options.AutoTrainer
                                    ? !percussive
                                    : (improve
                                        && !percussive
                                        && (!existingAlias.EvalLoss.HasValue || existingAlias.EvalLoss.Value > improveAbove)
                                        && (maxRestarts <= 0 || existingAlias.TotalRestarts < maxRestarts)));

                            if (!shouldRetryAlias)
                            {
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
                            if (deviationFiltered && cellDeviation <= deviationMin)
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
                            ForceNative: forceNative, DeviationDelta: cellDeviation, ExistingAlias: existingAlias));
                        pendingPerEntry.AddOrUpdate(entryId, 1, (_, cur) => cur + 1);
                    }
                }
            }
        }

        foreach (int note in drumNotes)
        {
            string entryId = $"perc:{note:D2}";
            string entryName = SidFontGmCatalog.GetPercussionName(note);
            string cellKey = SidFontCellKey.Format("any", "short", "mid", "retrigger");
            int slotIdx = planSlots.Count;

            SidFontCell? existingDrumCell = null;
            if (entryMap.TryGetValue(entryId, out var existingDrum))
            {
                existingDrumCell = existingDrum.Cells.FirstOrDefault(c => c.Tiers.Count > 0);
                float? existingLoss = existingDrumCell is not null ? existingDrumCell.Tiers.Min(t => t.Loss) : null;

                if (existingDrum.UserLocked)
                {
                    planSlots.Add(new SidFontClusterSlot(
                        slotIdx, entryId, entryName, true, SidFontCategories.Drums, cellKey,
                        SidFontClusterState.Done, existingLoss, null, existingDrumCell?.TotalRestarts ?? 0));
                    skipped++;
                    continue;
                }

                if (existingDrumCell is not null)
                {
                    bool hasInheritedDrumTier = existingDrumCell.Tiers.Any(t => t.IsInherited);
                    bool skipDrum = options.AutoTrainer
                        ? (options.DeviationMin > 0f && existingLoss!.Value <= options.DeviationMin)
                        : (!improve
                            ? resume
                            : ((!hasInheritedDrumTier && existingLoss!.Value <= improveAbove)
                                || (maxRestarts > 0 && existingDrumCell.TotalRestarts >= maxRestarts)));
                    if (skipDrum)
                    {
                        planSlots.Add(new SidFontClusterSlot(
                            slotIdx, entryId, entryName, true, SidFontCategories.Drums, cellKey,
                            SidFontClusterState.Done, existingLoss, null, existingDrumCell.TotalRestarts));
                        skipped++;
                        continue;
                    }
                }

                planSlots.Add(new SidFontClusterSlot(
                    slotIdx, entryId, entryName, true, SidFontCategories.Drums, cellKey,
                    SidFontClusterState.Queued, existingLoss, null, existingDrumCell?.TotalRestarts ?? 0));
            }
            else
            {
                if (options.DeviationMin > 0f)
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

            ulong drumSeed = (ulong)(10000 + note * 131);
            float drumDev = existingDrumCell is { Tiers.Count: > 0 } ? existingDrumCell.Tiers.Min(t => t.Loss) : 0f;
            drumWork.Add(new DrumWorkItem(slotIdx, note, entryId, entryName, cellKey, drumSeed, existingDrumCell, drumDev));
            pendingPerEntry.AddOrUpdate(entryId, 1, (_, cur) => cur + 1);
        }

        if (options.DeviationMin > 0f && !options.AutoTrainer)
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
            _ = RenderSf2Probe(sf2Path, [0], drumWork[0].Note, 0.14f, 0.32f, sampleRate, isPerc: true);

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
        using var checkpointWriter = new AsyncCheckpointWriter(outPath, () =>
        {
            lock (sync)
                return BuildSnapshot();
        });
        int newlyComputed = 0;
        int stoppedByTimeLimit = 0;
        bool cancelled = false;

        bool FinalizeEntryAliases(string entryId)
        {
            SidFontEntry? snap;
            lock (sync)
            {
                entryMap.TryGetValue(entryId, out snap);
            }
            if (snap is null)
                return false;

            SidFontEntry? updated = FinalizeEntryAliasesCore(
                snap, sf2Path, sampleRate, is6581, multispeed,
                ensureCompanionLegato: options.Legato,
                forceReevalAliases: false,
                useExtendedEval: false);
            if (updated is null)
                return false;

            lock (sync)
            {
                entryMap[entryId] = updated;
            }
            return true;
        }

        void FinalizeAndSaveEntryIfDone(
            string entryId,
            ref string entryNameSnap,
            ref float entryBestLossSnap,
            ref int entryCellsCountSnap,
            bool entryDone)
        {
            if (!entryDone)
                return;

            FinalizeEntryAliases(entryId);
            lock (sync)
            {
                if (entryMap.TryGetValue(entryId, out var finalEntry))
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
                checkpointWriter.RequestSave();
            }
        }

        try
        {
            var parallelOpts = new ParallelOptions
            {
                MaxDegreeOfParallelism = workers,
                CancellationToken = ct,
            };
            var crossEvalTargetsCache = new ConcurrentDictionary<int, Lazy<List<CrossEvalTarget>>>();

            // 1. Melodic optimization with per-(EntryId, Reg) dependency scheduling:
            //    Priority 0: (reg, "long", "mid") — canonical base voice
            //    Priority 1: remaining "mid" durations once their (reg, "long", "mid") finished
            //    Priority 2: "soft" / "hard" velocities once their (reg, dur, "mid") (or long/mid) finished
            //    Priority 3: "short/mid" fallback if workers would otherwise sit idle (only uses long/mid as optional warm seed)
            void ProcessMelodicItem(
                MelodicWorkItem item,
                int workerId,
                bool forceNativeOverride = false,
                bool mvOnlyOverride = false,
                bool ignoreWarmSeedOverride = false)
            {
                    bool forceNative = item.ForceNative || forceNativeOverride;
                    bool onlyMv = options.OnlyMultiVoiceCandidates || mvOnlyOverride;
                    if (ct.IsCancellationRequested) return;
                    try { _pauseGate.Wait(ct); } catch (OperationCanceledException) { return; }
                    if (ct.IsCancellationRequested) return;

                    if (options.LimitMinutes > 0.0 && swTotal.Elapsed.TotalMinutes >= options.LimitMinutes)
                    {
                        Interlocked.Exchange(ref stoppedByTimeLimit, 1);
                        return;
                    }

                    string label = string.Equals(item.Vel, "mid", StringComparison.OrdinalIgnoreCase)
                        ? $"GM{item.Program:D3}[{item.Reg}/{item.Dur}]"
                        : $"GM{item.Program:D3}[{item.Reg}/{item.Dur}/{item.Vel}]";
                    byte midiVel = (byte)VelocityBandToMidi(item.Vel);
                    float velDyn = VelocityBandToDyn(item.Vel);
                    try
                    {
                        NativeDsp.chipforge_set_worker_slot(workerId);
                        OnCellStarted?.Invoke(item.SlotIndex, workerId, item.EntryId, item.CellKey);
                        tracker.UpdateWorker(workerId, label, SidFontBuildStage.Sf2Probe);
                        int[] progsArr = [item.Program];

                        if (!forceNative && string.Equals(item.Dur, "sustained", StringComparison.OrdinalIgnoreCase))
                        {
                            int sustainedProbePitch = item.Pitches[item.Pitches.Length / 2];
                            float[] probe1s = RenderSf2Probe(sf2Path, progsArr, sustainedProbePitch, 1.00f, 1.25f, sampleRate, isPerc: false, midiVel);
                            float sustainRatio = SidFontDurationSpecs.ComputeSustainRatio(probe1s, (int)sampleRate);
                            if (sustainRatio < SidFontDurationSpecs.SustainedMinRatio)
                            {
                                string sustKey = item.CellKey;
                                string longKey = SidFontCellKey.Format(item.Reg, "long", item.Vel, "retrigger");

                                SidFontCell? longCell = null;
                                int prevAliasRestarts = 0;
                                lock (sync)
                                {
                                    if (entryMap.TryGetValue(item.EntryId, out var curEntry))
                                    {
                                        longCell = ResolveAliasTargetCell(curEntry, longKey, maxHops: 4);
                                        if (curEntry.Aliases is not null && curEntry.Aliases.TryGetValue(sustKey, out var curAlias))
                                            prevAliasRestarts = curAlias.TotalRestarts;
                                    }
                                }

                                float? sustEvalLoss = null;
                                float? sustDeltaLoss = null;
                                if (longCell is not null)
                                {
                                    SidFontTier? longTier = longCell.Tiers
                                        .Where(t => t.Voices == 1 && t.Layers.Count > 0)
                                        .OrderBy(t => t.Loss)
                                        .FirstOrDefault()
                                        ?? longCell.Tiers.Where(t => t.Layers.Count > 0).OrderBy(t => t.Loss).FirstOrDefault();

                                    if (longTier is not null)
                                    {
                                        float[] probeSust = RenderSf2Probe(
                                            sf2Path, progsArr, sustainedProbePitch,
                                            item.GateSec, item.GateSec + 0.25f, sampleRate, isPerc: false, midiVel);
                                        var sustSample = new NativeNoteSample
                                        {
                                            MidiPitch = sustainedProbePitch,
                                            GateSec = item.GateSec,
                                            VelocityDyn = velDyn,
                                        };
                                        NativeSidGenome longG = longTier.Layers[0].ResolveGenome();
                                        NativeFilterSpec longF = longTier.Layers[0].ResolveFilter();
                                        float rawEval = EvalGenomeLoss(
                                            [probeSust], [sustSample], in longG, in longF,
                                            sampleRate, is6581, multispeed, Math.Max(1, longTier.Voices));
                                        if (float.IsFinite(rawEval))
                                        {
                                            float longBestLoss = longCell.Tiers.Min(t => t.Loss);
                                            sustEvalLoss = rawEval;
                                            sustDeltaLoss = rawEval - longBestLoss;
                                        }
                                    }
                                }

                                var decayAlias = new SidFontCellAlias
                                {
                                    Target = longKey,
                                    Reason = "percussive_decay",
                                    EvalLoss = sustEvalLoss,
                                    DeltaLoss = sustDeltaLoss,
                                    TotalRestarts = prevAliasRestarts,
                                };

                                string sustEntryNameSnap;
                                float sustEntryBestLossSnap = float.PositiveInfinity;
                                int sustEntryCellsCountSnap;
                                bool sustEntryDone = false;

                                lock (sync)
                                {
                                    string entryUpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                                    if (!entryMap.TryGetValue(item.EntryId, out var existingEntry))
                                    {
                                        existingEntry = new SidFontEntry
                                        {
                                            Id = item.EntryId,
                                            Name = item.EntryName,
                                            Category = SidFontCategories.ForGmProgram(item.Program),
                                            GmProgram = item.Program,
                                            PreviewPattern = GmPrograms.BassRoleProgs.Contains(item.Program) ? "bass_octave" : "chord_arp",
                                            Cells = [],
                                            Aliases = new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase)
                                            {
                                                [sustKey] = decayAlias,
                                            },
                                            UpdatedUtc = entryUpdatedUtc,
                                        };
                                    }
                                    else
                                    {
                                        var aliasMap = existingEntry.Aliases is not null
                                            ? new Dictionary<string, SidFontCellAlias>(existingEntry.Aliases, StringComparer.OrdinalIgnoreCase)
                                            : new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase);
                                        aliasMap[sustKey] = decayAlias;
                                        existingEntry = existingEntry with
                                        {
                                            Aliases = aliasMap,
                                            UpdatedUtc = entryUpdatedUtc,
                                        };
                                    }

                                    if (options.Legato)
                                        existingEntry = EnsureCompanionPercussiveLegatoAliases(existingEntry);

                                    entryMap[item.EntryId] = existingEntry;
                                    sustEntryNameSnap = existingEntry.Name;
                                    sustEntryCellsCountSnap = existingEntry.Cells.Count;
                                    if (existingEntry.Cells.Count > 0)
                                        sustEntryBestLossSnap = existingEntry.Cells.Where(c => c.Tiers.Count > 0).Select(c => c.Tiers.Min(t => t.Loss)).DefaultIfEmpty(float.PositiveInfinity).Min();

                                    Interlocked.Increment(ref skipped);
                                    sustEntryDone = pendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
                                    if (!sustEntryDone)
                                        checkpointWriter.RequestSave();
                                }

                                FinalizeAndSaveEntryIfDone(
                                    item.EntryId,
                                    ref sustEntryNameSnap,
                                    ref sustEntryBestLossSnap,
                                    ref sustEntryCellsCountSnap,
                                    sustEntryDone);

                                string lossDesc = sustEvalLoss.HasValue
                                    ? string.Create(CultureInfo.InvariantCulture, $" eval={sustEvalLoss.Value:F4} d={sustDeltaLoss!.Value:+0.0000;-0.0000;0.0000}")
                                    : "";
                                OnLog?.Invoke(string.Format(CultureInfo.InvariantCulture,
                                    "  [skip-sustained] {0} ({1}) sustain_ratio={2:F3} < {3:F2} -> alias {4}{5}",
                                    label, item.EntryName, sustainRatio, SidFontDurationSpecs.SustainedMinRatio, longKey, lossDesc));

                                tracker.UpdateWorker(workerId, label, SidFontBuildStage.Skipped);
                                tracker.MarkSkipped(1);
                                EmitProgress(tracker.GetSnapshot());
                                OnCellCompleted?.Invoke(
                                    item.SlotIndex, workerId, item.EntryId, item.CellKey,
                                    SidFontClusterState.Aliased, sustEvalLoss, "percussive_decay", false, prevAliasRestarts);
                                if (sustEntryDone)
                                    OnInstrumentCompleted?.Invoke(item.EntryId, sustEntryNameSnap, float.IsFinite(sustEntryBestLossSnap) ? sustEntryBestLossSnap : 0f, sustEntryCellsCountSnap, outPath);
                                return;
                            }
                        }

                        float totalSec = item.GateSec + 0.25f;
                        int centerIdx = item.Pitches.Length / 2;
                        int centerPitch = item.Pitches[centerIdx];
                        float[]? precomputedCenterRef = null;

                        if (!forceNative && !string.Equals(item.Vel, "mid", StringComparison.OrdinalIgnoreCase))
                        {
                            float[] probeVel = RenderSf2Probe(sf2Path, progsArr, centerPitch, item.GateSec, totalSec, sampleRate, isPerc: false, midiVel);
                            float[] probeMid = RenderSf2Probe(sf2Path, progsArr, centerPitch, item.GateSec, totalSec, sampleRate, isPerc: false, 96);
                            precomputedCenterRef = probeVel;

                            if (AreVelocityTimbresEquivalent(probeVel, probeMid, (int)sampleRate, out float meanErbDbDiff, out float envCorr))
                            {
                                string velKey = item.CellKey;
                                string midKey = SidFontCellKey.Format(item.Reg, item.Dur, "mid", "retrigger");

                                SidFontCell? midCell = null;
                                int prevVelAliasRestarts = 0;
                                lock (sync)
                                {
                                    if (entryMap.TryGetValue(item.EntryId, out var curEntry))
                                    {
                                        midCell = curEntry.Cells.FirstOrDefault(c =>
                                            string.Equals(c.Register, item.Reg, StringComparison.OrdinalIgnoreCase)
                                            && string.Equals(c.Duration, item.Dur, StringComparison.OrdinalIgnoreCase)
                                            && string.Equals(c.VelocityBand, "mid", StringComparison.OrdinalIgnoreCase)
                                            && string.Equals(c.Articulation, "retrigger", StringComparison.OrdinalIgnoreCase)
                                            && c.Tiers.Count > 0);
                                        if (curEntry.Aliases is not null && curEntry.Aliases.TryGetValue(velKey, out var curAlias))
                                            prevVelAliasRestarts = curAlias.TotalRestarts;
                                    }
                                }

                                float? velEvalLoss = null;
                                float? velDeltaLoss = null;
                                if (midCell is not null)
                                {
                                    SidFontTier? midTier = midCell.Tiers
                                        .Where(t => t.Voices == 1 && t.Layers.Count > 0)
                                        .OrderBy(t => t.Loss)
                                        .FirstOrDefault()
                                        ?? midCell.Tiers.Where(t => t.Layers.Count > 0).OrderBy(t => t.Loss).FirstOrDefault();

                                    if (midTier is not null)
                                    {
                                        var velSample = new NativeNoteSample
                                        {
                                            MidiPitch = centerPitch,
                                            GateSec = item.GateSec,
                                            VelocityDyn = velDyn,
                                        };
                                        NativeSidGenome midG = midTier.Layers[0].ResolveGenome();
                                        NativeFilterSpec midF = midTier.Layers[0].ResolveFilter();
                                        float rawEval = EvalGenomeLoss(
                                            [probeVel], [velSample], in midG, in midF,
                                            sampleRate, is6581, multispeed, Math.Max(1, midTier.Voices));
                                        if (float.IsFinite(rawEval))
                                        {
                                            float midBestLoss = midCell.Tiers.Min(t => t.Loss);
                                            velEvalLoss = rawEval;
                                            velDeltaLoss = rawEval - midBestLoss;
                                        }
                                    }
                                }

                                var velAlias = new SidFontCellAlias
                                {
                                    Target = midKey,
                                    Reason = "velocity_invariant",
                                    EvalLoss = velEvalLoss,
                                    DeltaLoss = velDeltaLoss,
                                    TotalRestarts = prevVelAliasRestarts,
                                };

                                string velEntryNameSnap;
                                float velEntryBestLossSnap = float.PositiveInfinity;
                                int velEntryCellsCountSnap;
                                bool velEntryDone = false;

                                lock (sync)
                                {
                                    string entryUpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                                    if (!entryMap.TryGetValue(item.EntryId, out var existingEntry))
                                    {
                                        existingEntry = new SidFontEntry
                                        {
                                            Id = item.EntryId,
                                            Name = item.EntryName,
                                            Category = SidFontCategories.ForGmProgram(item.Program),
                                            GmProgram = item.Program,
                                            PreviewPattern = GmPrograms.BassRoleProgs.Contains(item.Program) ? "bass_octave" : "chord_arp",
                                            Cells = [],
                                            Aliases = new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase)
                                            {
                                                [velKey] = velAlias,
                                            },
                                            UpdatedUtc = entryUpdatedUtc,
                                        };
                                    }
                                    else
                                    {
                                        var aliasMap = existingEntry.Aliases is not null
                                            ? new Dictionary<string, SidFontCellAlias>(existingEntry.Aliases, StringComparer.OrdinalIgnoreCase)
                                            : new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase);
                                        aliasMap[velKey] = velAlias;
                                        existingEntry = existingEntry with
                                        {
                                            Aliases = aliasMap,
                                            UpdatedUtc = entryUpdatedUtc,
                                        };
                                    }

                                    entryMap[item.EntryId] = existingEntry;
                                    velEntryNameSnap = existingEntry.Name;
                                    velEntryCellsCountSnap = existingEntry.Cells.Count;
                                    if (existingEntry.Cells.Count > 0)
                                        velEntryBestLossSnap = existingEntry.Cells.Where(c => c.Tiers.Count > 0).Select(c => c.Tiers.Min(t => t.Loss)).DefaultIfEmpty(float.PositiveInfinity).Min();

                                    Interlocked.Increment(ref skipped);
                                    velEntryDone = pendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
                                    if (!velEntryDone)
                                        checkpointWriter.RequestSave();
                                }

                                FinalizeAndSaveEntryIfDone(
                                    item.EntryId,
                                    ref velEntryNameSnap,
                                    ref velEntryBestLossSnap,
                                    ref velEntryCellsCountSnap,
                                    velEntryDone);

                                string velLossDesc = velEvalLoss.HasValue
                                    ? string.Create(CultureInfo.InvariantCulture, $" eval={velEvalLoss.Value:F4} d={velDeltaLoss!.Value:+0.0000;-0.0000;0.0000}")
                                    : "";
                                OnLog?.Invoke(string.Format(CultureInfo.InvariantCulture,
                                    "  [skip-vel] {0} ({1}) dERB={2:F2}dB corr={3:F3} -> alias {4}{5}",
                                    label, item.EntryName, meanErbDbDiff, envCorr, midKey, velLossDesc));

                                tracker.UpdateWorker(workerId, label, SidFontBuildStage.Skipped);
                                tracker.MarkSkipped(1);
                                EmitProgress(tracker.GetSnapshot());
                                OnCellCompleted?.Invoke(
                                    item.SlotIndex, workerId, item.EntryId, item.CellKey,
                                    SidFontClusterState.Aliased, velEvalLoss, "velocity_invariant", false, prevVelAliasRestarts);
                                if (velEntryDone)
                                    OnInstrumentCompleted?.Invoke(item.EntryId, velEntryNameSnap, float.IsFinite(velEntryBestLossSnap) ? velEntryBestLossSnap : 0f, velEntryCellsCountSnap, outPath);
                                return;
                            }
                        }

                        var samples = new NativeNoteSample[item.Pitches.Length];
                        var refs = new float[item.Pitches.Length][];
                        for (int k = 0; k < item.Pitches.Length; k++)
                        {
                            samples[k] = new NativeNoteSample
                            {
                                MidiPitch = item.Pitches[k],
                                GateSec = item.GateSec,
                                VelocityDyn = velDyn,
                            };
                            refs[k] = (k == centerIdx && precomputedCenterRef is not null)
                                ? precomputedCenterRef
                                : RenderSf2Probe(sf2Path, progsArr, item.Pitches[k], item.GateSec, totalSec, sampleRate, isPerc: false, midiVel);
                        }

                        SidFontVisualRecord? visualRec = options.IncludeVisuals
                            ? SidFontVisuals.ComputeVisualRecord(refs[refs.Length / 2], (int)sampleRate)
                            : null;

                        // Cross-cell anchor alias forwarding (Register/Duration/Velocity invariance):
                        // if an already-solved anchor cell of the same instrument approximates this cell
                        // within tight tolerance (delta <= 0.04 and loss <= 0.35), alias directly for
                        // timbre consistency across registers/durations and zero optimization cost.
                        if (!forceNative && !onlyMv && !improve && item.ExistingCell is null)
                        {
                            SidFontCell? anchorCell = null;
                            SidFontTier? anchorTier = null;
                            lock (sync)
                            {
                                if (entryMap.TryGetValue(item.EntryId, out var curE) && curE.Cells.Count > 0)
                                {
                                    anchorCell = curE.Cells
                                        .Where(c => c.Tiers.Count > 0)
                                        .OrderByDescending(c => string.Equals(c.Register, "mid", StringComparison.OrdinalIgnoreCase)
                                            && string.Equals(c.Duration, "long", StringComparison.OrdinalIgnoreCase))
                                        .ThenBy(c => c.Tiers.Min(t => t.Loss))
                                        .FirstOrDefault();
                                    anchorTier = anchorCell?.Tiers
                                        .Where(t => t.Layers.Count > 0)
                                        .OrderBy(t => t.Loss)
                                        .FirstOrDefault();
                                }
                            }
                            if (anchorCell is not null && anchorTier is not null)
                            {
                                float crossEval = EvalMelodicTierLossEx(
                                    refs, samples, anchorTier, sampleRate, is6581, multispeed,
                                    ResolveTierVoicesMode(anchorTier.Kind), enableAaDecimation: 1, enableOnsetAlign: 1);
                                if (float.IsFinite(crossEval) && crossEval >= 0f
                                    && crossEval <= anchorTier.Loss + 0.04f && crossEval <= 0.35f)
                                {
                                    string anchorKey = SidFontCellKey.Format(anchorCell.Register, anchorCell.Duration, anchorCell.VelocityBand, anchorCell.Articulation);
                                    var crossAlias = new SidFontCellAlias
                                    {
                                        Target = anchorKey,
                                        Reason = "cross_cell_invariant",
                                        EvalLoss = crossEval,
                                        DeltaLoss = crossEval - anchorTier.Loss,
                                    };
                                    string ccNameSnap = item.EntryName;
                                    int ccCountSnap = 0;
                                    float ccBestSnap = anchorTier.Loss;
                                    bool ccDone;
                                    lock (sync)
                                    {
                                        var exEntry = entryMap[item.EntryId];
                                        var aliasMap = exEntry.Aliases is not null
                                            ? new Dictionary<string, SidFontCellAlias>(exEntry.Aliases, StringComparer.OrdinalIgnoreCase)
                                            : new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase);
                                        aliasMap[item.CellKey] = crossAlias;
                                        exEntry = exEntry with
                                        {
                                            Aliases = aliasMap,
                                            UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                                        };
                                        entryMap[item.EntryId] = exEntry;
                                        ccNameSnap = exEntry.Name;
                                        ccCountSnap = exEntry.Cells.Count;
                                        ccBestSnap = exEntry.Cells.Where(c => c.Tiers.Count > 0).Select(c => c.Tiers.Min(t => t.Loss)).DefaultIfEmpty(anchorTier.Loss).Min();
                                        Interlocked.Increment(ref skipped);
                                        ccDone = pendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
                                        if (!ccDone)
                                            checkpointWriter.RequestSave();
                                    }
                                    FinalizeAndSaveEntryIfDone(item.EntryId, ref ccNameSnap, ref ccBestSnap, ref ccCountSnap, ccDone);
                                    tracker.UpdateWorker(workerId, label, SidFontBuildStage.Skipped);
                                    tracker.MarkSkipped(1);
                                    EmitProgress(tracker.GetSnapshot());
                                    OnCellCompleted?.Invoke(
                                        item.SlotIndex, workerId, item.EntryId, item.CellKey,
                                        SidFontClusterState.Aliased, crossEval, "cross_cell_invariant", false, anchorCell.TotalRestarts);
                                    if (ccDone)
                                        OnInstrumentCompleted?.Invoke(item.EntryId, ccNameSnap, ccBestSnap, ccCountSnap, outPath);
                                    return;
                                }
                            }
                        }

                        bool hasBest = false;
                        NativeSidGenome bestGenome = default;
                        float bestLoss = float.PositiveInfinity;

                        var searchOpts = preset.Options;
                        searchOpts.MaxInnerThreads = maxInnerThreads;
                        searchOpts.TargetLoss = targetLoss;
                        if (restarts > 1)
                        {
                            searchOpts.Restarts = (byte)Math.Clamp(restarts, 1, 24);
                            searchOpts.ParallelRestarts = 1;
                        }
                        int effectiveRestarts = Math.Max(1, (int)searchOpts.Restarts);

                        // Targeted 2V/3V-only pass: skip cells already well-solved in 1V or already having 2V/3V
                        if (options.OnlyMultiVoiceCandidates && item.ExistingCell is not null && item.ExistingCell.Tiers.Count > 0)
                        {
                            float exBest = item.ExistingCell.Tiers.Min(t => t.Loss);
                            bool hasMv = item.ExistingCell.Tiers.Any(t => t.Kind is SidFontTierKinds.SameChip2v or SidFontTierKinds.SameChip3v);
                            if (exBest < 0.22f || hasMv)
                            {
                                Interlocked.Increment(ref skipped);
                                bool mvEntryDone = pendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
                                if (mvEntryDone)
                                {
                                    string mvName = item.EntryName;
                                    float mvLoss = exBest;
                                    int mvCells = 0;
                                    lock (sync)
                                    {
                                        if (entryMap.TryGetValue(item.EntryId, out var exE))
                                        {
                                            mvName = exE.Name;
                                            mvCells = exE.Cells.Count;
                                        }
                                    }
                                    FinalizeAndSaveEntryIfDone(item.EntryId, ref mvName, ref mvLoss, ref mvCells, true);
                                    OnInstrumentCompleted?.Invoke(item.EntryId, mvName, mvLoss, mvCells, outPath);
                                }
                                tracker.UpdateWorker(workerId, label, SidFontBuildStage.Skipped);
                                tracker.MarkSkipped(1);
                                EmitProgress(tracker.GetSnapshot());
                                OnCellCompleted?.Invoke(
                                    item.SlotIndex, workerId, item.EntryId, item.CellKey,
                                    SidFontClusterState.Skipped, exBest, "mv_not_needed", false, item.ExistingCell.TotalRestarts);
                                return;
                            }
                        }

                        (NativeSidGenome Genome, NativeFilterSpec Filter)? warmSeed = null;
                        if (!ignoreWarmSeedOverride)
                        {
                            lock (sync)
                            {
                                if (entryMap.TryGetValue(item.EntryId, out var curEntry) && curEntry.Cells.Count > 0)
                                    warmSeed = SelectCrossCellSeed(curEntry.Cells, item.Reg, item.Dur, item.Vel);
                                else if (item.ExistingCell is not null)
                                    warmSeed = SelectCrossCellSeed([item.ExistingCell], item.Reg, item.Dur, item.Vel);
                            }
                        }

                        // SF2 neighbor similarity warm-start: reuse solved genome from a near-identical timbre
                        float[] specSig = ComputeFastSpectrumSig(refs[centerIdx]);
                        string sigBucket = $"{item.Reg}|{item.Dur}|{item.Vel}";
                        (NativeSidGenome Genome, NativeFilterSpec Filter, float Loss)? neighborSeed = null;
                        if (!ignoreWarmSeedOverride && warmSeed is null && !onlyMv && neighborCache.TryGetValue(sigBucket, out var nList))
                        {
                            lock (nList)
                            {
                                float bestCos = 0.992f;
                                foreach (var nb in nList)
                                {
                                    float cos = CosineSim(specSig, nb.Sig);
                                    if (cos >= bestCos)
                                    {
                                        bestCos = cos;
                                        neighborSeed = (nb.Genome, nb.Filter, nb.Loss);
                                    }
                                }
                            }
                        }

                        // Fast path for targeted 2V/3V pass when 1V genome already exists
                        if (onlyMv && warmSeed is { } existingWarm && item.ExistingCell is not null)
                        {
                            hasBest = true;
                            bestGenome = existingWarm.Genome;
                            bestLoss = item.ExistingCell.Tiers.Where(t => t.Voices == 1).Select(t => t.Loss).DefaultIfEmpty(float.PositiveInfinity).Min();
                            effectiveRestarts = 1;
                        }
                        else if (neighborSeed is { } nbSeed)
                        {
                            tracker.UpdateWorker(workerId, label, SidFontBuildStage.Search1v);
                            OnWorkerPassChanged?.Invoke(workerId, 1, 1, nbSeed.Loss);
                            var nbOpts = searchOpts;
                            nbOpts.Restarts = 1;
                            nbOpts.ParallelRestarts = 0;
                            uint nbIters = (uint)Math.Clamp(iters / 4, 150, 600);
                            var (nbG, _, nbLoss) = OptimizeInstrumentEx(
                                refs, samples, nbSeed.Genome, sectionFilter,
                                nbIters, item.BaseSeed ^ 0x4E42_5345_4544UL, sampleRate, is6581,
                                in nbOpts, multispeed: multispeed, voicesMode: 1, brightness: 0f);
                            hasBest = true;
                            bestGenome = nbG;
                            bestLoss = nbLoss;
                            effectiveRestarts = 1;
                            tracker.UpdateWorker(workerId, label, SidFontBuildStage.Search1v, bestLoss);
                        }
                        else
                        {
                            var activeSeeds = item.SeedCandidates;
                            if (activeSeeds.Count > 2)
                            {
                                activeSeeds = activeSeeds
                                    .Select(sc =>
                                    {
                                        var sg = sc.SeedGenome;
                                        float l = EvalGenomeLoss(
                                            refs, samples, in sg, in sectionFilter,
                                            sampleRate, is6581, multispeed, 1);
                                        return (Seed: sc, Loss: float.IsFinite(l) ? l : float.MaxValue);
                                    })
                                    .OrderBy(x => x.Loss)
                                    .Take(2)
                                    .Select(x => x.Seed)
                                    .ToList();
                            }

                            int totalSeedSteps = activeSeeds.Count
                                + (warmSeed is { } wsCnt ? (wsCnt.Filter.FiltEnabled != 0 ? 2 : 1) : 0);
                            int seedStep = 0;

                            tracker.UpdateWorker(workerId, label, SidFontBuildStage.Search1v);
                            foreach (var sc in activeSeeds)
                            {
                                if (targetLoss > 0f && hasBest && bestLoss <= targetLoss)
                                    break;
                                seedStep++;
                                OnWorkerPassChanged?.Invoke(workerId, seedStep, totalSeedSteps, hasBest ? bestLoss : null);
                                var (candGenome, _, candLoss) = OptimizeInstrumentEx(
                                    refs, samples, sc.SeedGenome, sectionFilter,
                                    (uint)iters, item.BaseSeed, sampleRate, is6581,
                                    in searchOpts, multispeed: multispeed, voicesMode: 1, brightness: 0f);
                                if (!hasBest || candLoss < bestLoss)
                                {
                                    hasBest = true;
                                    bestGenome = candGenome;
                                    bestLoss = candLoss;
                                    tracker.UpdateWorker(workerId, label, SidFontBuildStage.Search1v, bestLoss);
                                }
                            }
                        }

                        SidFontTier? warmFilteredTier = null;
                        NativeSidGenome warmFilteredGenome = default;
                        NativeFilterSpec warmFilteredFilter = default;
                        if (warmSeed is { } ws && !options.OnlyMultiVoiceCandidates && neighborSeed is null && !(targetLoss > 0f && hasBest && bestLoss <= targetLoss))
                        {
                            int seedStepWarm = item.SeedCandidates.Count + 1;
                            int totalWarm = seedStepWarm + (ws.Filter.FiltEnabled != 0 ? 1 : 0);
                            OnWorkerPassChanged?.Invoke(workerId, seedStepWarm, totalWarm, hasBest ? bestLoss : null);
                            var (warmDryG, _, warmDryLoss) = OptimizeInstrumentEx(
                                refs, samples, ws.Genome, sectionFilter,
                                (uint)iters, item.BaseSeed ^ 0x5741524D_53454544UL, sampleRate, is6581,
                                in searchOpts, multispeed: multispeed, voicesMode: 1, brightness: 0f);
                            if (!hasBest || warmDryLoss < bestLoss)
                            {
                                hasBest = true;
                                bestGenome = warmDryG;
                                bestLoss = warmDryLoss;
                                tracker.UpdateWorker(workerId, label, SidFontBuildStage.Search1v, bestLoss);
                            }

                            if (ws.Filter.FiltEnabled != 0 && !(targetLoss > 0f && hasBest && bestLoss <= targetLoss))
                            {
                                OnWorkerPassChanged?.Invoke(workerId, seedStepWarm + 1, totalWarm, hasBest ? bestLoss : null);
                                var (warmFiltG, _, warmFiltLoss) = OptimizeInstrumentEx(
                                    refs, samples, ws.Genome, ws.Filter,
                                    (uint)iters, item.BaseSeed ^ 0x46494C54_53454544UL, sampleRate, is6581,
                                    in searchOpts, multispeed: multispeed, voicesMode: 1, brightness: 0f);
                                if (float.IsFinite(warmFiltLoss))
                                {
                                    warmFilteredGenome = warmFiltG;
                                    warmFilteredFilter = ws.Filter;
                                    var wfLayer = SidFontLayer.FromNative(in warmFiltG, in ws.Filter, modelNorm);
                                    warmFilteredTier = new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Filtered1v,
                                        Voices = 1,
                                        Chips = [modelNorm],
                                        NeedsFilter = true,
                                        Loss = warmFiltLoss,
                                        TableCost = wfLayer.ComputeTableCost(),
                                        Layers = [wfLayer],
                                    };
                                }
                            }
                        }

                        // Layer-2/3 -> 1V Seed-Backflow: test secondary layers from existing 2V/3V tiers
                        // as 1V seeds against the SF2 reference in case a secondary layer found a better base timbre.
                        if (!onlyMv && item.ExistingCell is not null && !(targetLoss > 0f && hasBest && bestLoss <= targetLoss))
                        {
                            SidFontTier? bestMvTier = item.ExistingCell.Tiers
                                .Where(t => t.Voices >= 2 && t.Layers.Count >= 2)
                                .OrderBy(t => t.Loss)
                                .FirstOrDefault();
                            if (bestMvTier is not null)
                            {
                                var bfOpts = searchOpts;
                                bfOpts.Restarts = 1;
                                bfOpts.ParallelRestarts = 0;
                                uint bfIters = (uint)Math.Clamp(iters / 2, 120, 500);
                                for (int li = 1; li < bestMvTier.Layers.Count; li++)
                                {
                                    var secLayer = bestMvTier.Layers[li];
                                    NativeSidGenome secG = secLayer.ResolveGenome();
                                    NativeFilterSpec secF = secLayer.ResolveFilter();
                                    var (bfDryG, _, bfDryLoss) = OptimizeInstrumentEx(
                                        refs, samples, secG, sectionFilter,
                                        bfIters, item.BaseSeed ^ (0x4C32_0000_0000_0000UL + (ulong)li), sampleRate, is6581,
                                        in bfOpts, multispeed: multispeed, voicesMode: 1, brightness: 0f);
                                    if (float.IsFinite(bfDryLoss) && (!hasBest || bfDryLoss < bestLoss))
                                    {
                                        hasBest = true;
                                        bestGenome = bfDryG;
                                        bestLoss = bfDryLoss;
                                        tracker.UpdateWorker(workerId, label, SidFontBuildStage.Search1v, bestLoss);
                                    }
                                    if (secF.FiltEnabled != 0)
                                    {
                                        var (bfFiltG, _, bfFiltLoss) = OptimizeInstrumentEx(
                                            refs, samples, secG, secF,
                                            bfIters, item.BaseSeed ^ (0x4C33_0000_0000_0000UL + (ulong)li), sampleRate, is6581,
                                            in bfOpts, multispeed: multispeed, voicesMode: 1, brightness: 0f);
                                        if (float.IsFinite(bfFiltLoss) && (warmFilteredTier is null || bfFiltLoss < warmFilteredTier.Loss))
                                        {
                                            warmFilteredGenome = bfFiltG;
                                            warmFilteredFilter = secF;
                                            var bfLayer = SidFontLayer.FromNative(in bfFiltG, in secF, modelNorm);
                                            warmFilteredTier = new SidFontTier
                                            {
                                                Kind = SidFontTierKinds.Filtered1v,
                                                Voices = 1,
                                                Chips = [modelNorm],
                                                NeedsFilter = true,
                                                Loss = bfFiltLoss,
                                                TableCost = bfLayer.ComputeTableCost(),
                                                Layers = [bfLayer],
                                            };
                                        }
                                    }
                                }
                            }
                        }

                        if (!hasBest)
                        {
                            var fallbackG = new NativeSidGenome
                            {
                                Ad = 0x09,
                                Sr = 0xA0,
                                GateTimer = Gt2Constants.DefaultGateTimer,
                                FirstWave = Gt2Constants.FirstWaveTestGate,
                                WtLen = 1,
                                WtLoop = -1,
                                PtInit = 0x0800,
                                RingModRatio = 1.498f,
                                MaxGateSec = -1f,
                                DurRows = -1,
                            };
                            unsafe { fallbackG.WtWave[0] = 0x41; fallbackG.WtNote[0] = 0x00; }
                            var (fbG, _, fbLoss) = OptimizeInstrumentEx(
                                refs, samples, fallbackG, sectionFilter,
                                (uint)iters, item.BaseSeed ^ 0x46414C4C_4241434BUL, sampleRate, is6581,
                                in searchOpts, multispeed: multispeed, voicesMode: 1, brightness: 0f);
                            bestGenome = fbG;
                            bestLoss = fbLoss;
                            hasBest = true;
                        }

                        var candidates = new List<SidFontTier>(7);
                        var dryLayer = SidFontLayer.FromNative(in bestGenome, in sectionFilter, modelNorm);
                        var dryCost = dryLayer.ComputeTableCost();
                        candidates.Add(new SidFontTier
                        {
                            Kind = SidFontTierKinds.Dry1v,
                            Voices = 1,
                            Chips = [modelNorm],
                            NeedsFilter = false,
                            Loss = bestLoss,
                            TableCost = dryCost,
                            Layers = [dryLayer],
                        });
                        if (warmFilteredTier is not null)
                            candidates.Add(warmFilteredTier);

                        if (options.Compact && !options.OnlyMultiVoiceCandidates && (dryCost.WtRows > 2 || dryCost.WtRows > 4))
                        {
                            tracker.UpdateWorker(workerId, label, SidFontBuildStage.Compact, bestLoss);
                            if (dryCost.WtRows > 2)
                            {
                                var minOpts = searchOpts;
                                minOpts.MaxWtRows = 2;
                                minOpts.Restarts = 1;
                                minOpts.ParallelRestarts = 0;
                                minOpts.Population = 8;
                                minOpts.SweepCountsInBudget = 0;
                                var minSeed = TruncateGenomeWt(bestGenome, 2);
                                var (minG, _, minLoss) = OptimizeInstrumentEx(
                                    refs, samples, minSeed, sectionFilter,
                                    (uint)Math.Clamp(iters / 10, 60, 200), item.BaseSeed + 17, sampleRate, is6581,
                                    in minOpts, multispeed: multispeed, voicesMode: 1, brightness: 0f);
                                var minLayer = SidFontLayer.FromNative(in minG, in sectionFilter, modelNorm);
                                var minCost = minLayer.ComputeTableCost();
                                if (minCost.WtRows <= 2)
                                {
                                    candidates.Add(new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Minimal,
                                        Voices = 1,
                                        Chips = [modelNorm],
                                        NeedsFilter = sectionFilter.FiltEnabled != 0,
                                        Loss = minLoss,
                                        TableCost = minCost,
                                        Layers = [minLayer],
                                    });
                                }
                            }
                            if (dryCost.WtRows > 4)
                            {
                                var cmpOpts = searchOpts;
                                cmpOpts.MaxWtRows = 4;
                                cmpOpts.Restarts = 1;
                                cmpOpts.ParallelRestarts = 0;
                                cmpOpts.Population = 8;
                                cmpOpts.SweepCountsInBudget = 0;
                                var cmpSeed = TruncateGenomeWt(bestGenome, 4);
                                var (cmpG, _, cmpLoss) = OptimizeInstrumentEx(
                                    refs, samples, cmpSeed, sectionFilter,
                                    (uint)Math.Clamp(iters / 8, 80, 240), item.BaseSeed + 31, sampleRate, is6581,
                                    in cmpOpts, multispeed: multispeed, voicesMode: 1, brightness: 0f);
                                var cmpLayer = SidFontLayer.FromNative(in cmpG, in sectionFilter, modelNorm);
                                var cmpCost = cmpLayer.ComputeTableCost();
                                if (cmpCost.WtRows <= 4)
                                {
                                    candidates.Add(new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Compact,
                                        Voices = 1,
                                        Chips = [modelNorm],
                                        NeedsFilter = sectionFilter.FiltEnabled != 0,
                                        Loss = cmpLoss,
                                        TableCost = cmpCost,
                                        Layers = [cmpLayer],
                                    });
                                }
                            }
                        }

                        NativeSidGenome winner1vG = bestGenome;
                        NativeFilterSpec winner1vF = sectionFilter;
                        float winner1vLoss = bestLoss;
                        float currentBest = bestLoss;

                        if (warmFilteredTier is not null && warmFilteredTier.Loss < winner1vLoss)
                        {
                            winner1vG = warmFilteredGenome;
                            winner1vF = warmFilteredFilter;
                            winner1vLoss = warmFilteredTier.Loss;
                            currentBest = Math.Min(currentBest, warmFilteredTier.Loss);
                        }

                        if (options.Effort is not AutotuneEffort.Fast && !(targetLoss > 0f && currentBest <= targetLoss))
                        {
                            if (options.SameChipMultiVoice)
                            {
                                OnWorkerPassChanged?.Invoke(workerId, 1, 1, currentBest);
                                tracker.UpdateWorker(workerId, label, SidFontBuildStage.FilterGrid, currentBest);
                                var varRes = RefineInstrumentVariantsEx(
                                    refs, samples, bestGenome, sampleRate, is6581, in searchOpts,
                                    multispeed: multispeed, brightness: 0f);

                                if (varRes.HasFiltered1v != 0)
                                {
                                    if (varRes.Filtered1vLoss < winner1vLoss)
                                    {
                                        winner1vG = varRes.Filtered1vGenome;
                                        winner1vF = varRes.Filtered1vFilter;
                                        winner1vLoss = varRes.Filtered1vLoss;
                                    }
                                    currentBest = Math.Min(currentBest, varRes.Filtered1vLoss);
                                    var fLayer = SidFontLayer.FromNative(in varRes.Filtered1vGenome, in varRes.Filtered1vFilter, modelNorm);
                                    candidates.Add(new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Filtered1v,
                                        Voices = 1,
                                        Chips = [modelNorm],
                                        NeedsFilter = varRes.Filtered1vFilter.FiltEnabled != 0,
                                        Loss = varRes.Filtered1vLoss,
                                        TableCost = fLayer.ComputeTableCost(),
                                        Layers = [fLayer],
                                    });
                                }
                                if (varRes.Has2v != 0 || varRes.Has3v != 0)
                                    tracker.UpdateWorker(workerId, label, SidFontBuildStage.SameChipMultiVoice, currentBest);

                                if (varRes.Has2v != 0)
                                {
                                    currentBest = Math.Min(currentBest, varRes.V2Loss);
                                    var l2 = SidFontLayer.FromNative(in varRes.V2Genome, in varRes.V2Filter, modelNorm);
                                    candidates.Add(new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.SameChip2v,
                                        Voices = 2,
                                        Chips = [modelNorm],
                                        NeedsFilter = varRes.V2Filter.FiltEnabled != 0,
                                        Loss = varRes.V2Loss,
                                        TableCost = l2.ComputeTableCost(),
                                        Layers = [l2],
                                    });
                                }
                                if (varRes.Has3v != 0)
                                {
                                    currentBest = Math.Min(currentBest, varRes.V3Loss);
                                    var l3 = SidFontLayer.FromNative(in varRes.V3Genome, in varRes.V3Filter, modelNorm);
                                    candidates.Add(new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.SameChip3v,
                                        Voices = 3,
                                        Chips = [modelNorm],
                                        NeedsFilter = varRes.V3Filter.FiltEnabled != 0,
                                        Loss = varRes.V3Loss,
                                        TableCost = l3.ComputeTableCost(),
                                        Layers = [l3],
                                    });
                                }
                            }
                            else if (warmFilteredTier is null && !options.OnlyMultiVoiceCandidates)
                            {
                                // Fast 1V filtered pass without expensive 2V/3V same-chip search
                                OnWorkerPassChanged?.Invoke(workerId, 1, 1, currentBest);
                                tracker.UpdateWorker(workerId, label, SidFontBuildStage.FilterGrid, currentBest);
                                var lpFilter = new NativeFilterSpec
                                {
                                    FiltEnabled = 1,
                                    FiltMode = 0x10,
                                    FiltCutoff = 0x50,
                                    FiltRes = 0x03,
                                    FiltVoiceMask = 1,
                                };
                                var fOpts = searchOpts;
                                fOpts.Restarts = 1;
                                fOpts.ParallelRestarts = 0;
                                uint fIters = (uint)Math.Clamp(iters / 3, 120, 600);
                                var (filtG, _, filtLoss) = OptimizeInstrumentEx(
                                    refs, samples, bestGenome, lpFilter,
                                    fIters, item.BaseSeed ^ 0x4631_5600UL, sampleRate, is6581,
                                    in fOpts, multispeed: multispeed, voicesMode: 1, brightness: 0f);
                                if (float.IsFinite(filtLoss))
                                {
                                    if (filtLoss < winner1vLoss)
                                    {
                                        winner1vG = filtG;
                                        winner1vF = lpFilter;
                                        winner1vLoss = filtLoss;
                                    }
                                    currentBest = Math.Min(currentBest, filtLoss);
                                    var fLayer = SidFontLayer.FromNative(in filtG, in lpFilter, modelNorm);
                                    candidates.Add(new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Filtered1v,
                                        Voices = 1,
                                        Chips = [modelNorm],
                                        NeedsFilter = true,
                                        Loss = filtLoss,
                                        TableCost = fLayer.ComputeTableCost(),
                                        Layers = [fLayer],
                                    });
                                }
                            }
                        }

                        if (options.Compact && !options.OnlyMultiVoiceCandidates && winner1vF.FiltEnabled != 0)
                        {
                            var filtCost = SidFontLayer.FromNative(in winner1vG, in winner1vF, modelNorm).ComputeTableCost();
                            if (filtCost.WtRows > 2)
                            {
                                var minFOpts = searchOpts;
                                minFOpts.MaxWtRows = 2;
                                minFOpts.Restarts = 1;
                                minFOpts.ParallelRestarts = 0;
                                minFOpts.Population = 8;
                                minFOpts.SweepCountsInBudget = 0;
                                var minFSeed = TruncateGenomeWt(winner1vG, 2);
                                var (minFG, _, minFLoss) = OptimizeInstrumentEx(
                                    refs, samples, minFSeed, winner1vF,
                                    (uint)Math.Clamp(iters / 10, 60, 200), item.BaseSeed + 41, sampleRate, is6581,
                                    in minFOpts, multispeed: multispeed, voicesMode: 1, brightness: 0f);
                                var minFLayer = SidFontLayer.FromNative(in minFG, in winner1vF, modelNorm);
                                var minFCost = minFLayer.ComputeTableCost();
                                if (minFCost.WtRows <= 2)
                                {
                                    candidates.Add(new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Minimal,
                                        Voices = 1,
                                        Chips = [modelNorm],
                                        NeedsFilter = true,
                                        Loss = minFLoss,
                                        TableCost = minFCost,
                                        Layers = [minFLayer],
                                    });
                                }
                            }
                            if (filtCost.WtRows > 4)
                            {
                                var cmpFOpts = searchOpts;
                                cmpFOpts.MaxWtRows = 4;
                                cmpFOpts.Restarts = 1;
                                cmpFOpts.ParallelRestarts = 0;
                                cmpFOpts.Population = 8;
                                cmpFOpts.SweepCountsInBudget = 0;
                                var cmpFSeed = TruncateGenomeWt(winner1vG, 4);
                                var (cmpFG, _, cmpFLoss) = OptimizeInstrumentEx(
                                    refs, samples, cmpFSeed, winner1vF,
                                    (uint)Math.Clamp(iters / 8, 80, 240), item.BaseSeed + 53, sampleRate, is6581,
                                    in cmpFOpts, multispeed: multispeed, voicesMode: 1, brightness: 0f);
                                var cmpFLayer = SidFontLayer.FromNative(in cmpFG, in winner1vF, modelNorm);
                                var cmpFCost = cmpFLayer.ComputeTableCost();
                                if (cmpFCost.WtRows <= 4)
                                {
                                    candidates.Add(new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Compact,
                                        Voices = 1,
                                        Chips = [modelNorm],
                                        NeedsFilter = true,
                                        Loss = cmpFLoss,
                                        TableCost = cmpFCost,
                                        Layers = [cmpFLayer],
                                    });
                                }
                            }
                        }

                        var nbBucket = neighborCache.GetOrAdd(sigBucket, _ => []);
                        lock (nbBucket)
                        {
                            if (nbBucket.Count < 64)
                                nbBucket.Add((specSig, winner1vG, winner1vF, currentBest));
                        }

                        if (options.CrossSid && !(targetLoss > 0f && currentBest <= targetLoss))
                        {
                            OnWorkerPassChanged?.Invoke(workerId, 1, 1, currentBest);
                            tracker.UpdateWorker(workerId, label, SidFontBuildStage.CrossSid, currentBest);
                            var crossRes = RefineCrossSidVariantsEx(
                                refs, samples, winner1vG, winner1vF, sampleRate, is6581, in searchOpts,
                                multispeed: multispeed, brightness: 0f);

                            if (crossRes.HasCross2v != 0)
                            {
                                currentBest = Math.Min(currentBest, crossRes.Cross2vLoss);
                                var cl0 = SidFontLayer.FromNative(in crossRes.Cross2vGenome0, in crossRes.Cross2vFilter0, modelNorm, crossRes.Cross2vDetuneCents0, crossRes.Cross2vLayerVol0);
                                var cl1 = SidFontLayer.FromNative(in crossRes.Cross2vGenome1, in crossRes.Cross2vFilter1, modelNorm, crossRes.Cross2vDetuneCents1, crossRes.Cross2vLayerVol1);
                                candidates.Add(new SidFontTier
                                {
                                    Kind = SidFontTierKinds.CrossSid2v,
                                    Voices = 2,
                                    Chips = [modelNorm, modelNorm],
                                    NeedsFilter = crossRes.Cross2vFilter0.FiltEnabled != 0 || crossRes.Cross2vFilter1.FiltEnabled != 0,
                                    Loss = crossRes.Cross2vLoss,
                                    TableCost = CombineTableCost(cl0.ComputeTableCost(), cl1.ComputeTableCost()),
                                    Layers = [cl0, cl1],
                                });
                            }
                            if (crossRes.HasCross3v != 0)
                            {
                                currentBest = Math.Min(currentBest, crossRes.Cross3vLoss);
                                var cl0 = SidFontLayer.FromNative(in crossRes.Cross3vGenome0, in crossRes.Cross3vFilter0, modelNorm, crossRes.Cross3vDetuneCents0, crossRes.Cross3vLayerVol0);
                                var cl1 = SidFontLayer.FromNative(in crossRes.Cross3vGenome1, in crossRes.Cross3vFilter1, modelNorm, crossRes.Cross3vDetuneCents1, crossRes.Cross3vLayerVol1);
                                var cl2 = SidFontLayer.FromNative(in crossRes.Cross3vGenome2, in crossRes.Cross3vFilter2, modelNorm, crossRes.Cross3vDetuneCents2, crossRes.Cross3vLayerVol2);
                                candidates.Add(new SidFontTier
                                {
                                    Kind = SidFontTierKinds.CrossSid3v,
                                    Voices = 3,
                                    Chips = [modelNorm, modelNorm, modelNorm],
                                    NeedsFilter = crossRes.Cross3vFilter0.FiltEnabled != 0 || crossRes.Cross3vFilter1.FiltEnabled != 0 || crossRes.Cross3vFilter2.FiltEnabled != 0,
                                    Loss = crossRes.Cross3vLoss,
                                    TableCost = CombineTableCost(cl0.ComputeTableCost(), cl1.ComputeTableCost(), cl2.ComputeTableCost()),
                                    Layers = [cl0, cl1, cl2],
                                });
                            }

                            // Real independent Single-SID SameChip2v / SameChip3v with per-Voice $D417 routing (#16)
                            if (options.SameChipMultiVoice && (crossRes.HasCross2v != 0 || crossRes.HasCross3v != 0))
                            {
                                NativeCrossSidVariantsResult scRes;
                                unsafe
                                {
                                    int nRef = refs.Length;
                                    var handles = new GCHandle[nRef];
                                    var ptrs = new float*[nRef];
                                    var lens = new nuint[nRef];
                                    try
                                    {
                                        for (int ri = 0; ri < nRef; ri++)
                                        {
                                            handles[ri] = GCHandle.Alloc(refs[ri], GCHandleType.Pinned);
                                            ptrs[ri] = (float*)handles[ri].AddrOfPinnedObject();
                                            lens[ri] = (nuint)refs[ri].Length;
                                        }
                                        fixed (float** ppW = ptrs)
                                        fixed (nuint* pL = lens)
                                        fixed (NativeNoteSample* pS = samples)
                                        {
                                            int rcSc = NativeDsp.chipforge_optimize_melodic_same_chip_ex(
                                                in crossRes, winner1vLoss, ppW, pL, pS, (nuint)nRef,
                                                sampleRate, is6581 ? (byte)1 : (byte)0, multispeed, 0f,
                                                in searchOpts, out scRes);
                                            if (rcSc != 0)
                                                scRes = default;
                                        }
                                    }
                                    finally
                                    {
                                        for (int ri = 0; ri < nRef; ri++)
                                            if (handles[ri].IsAllocated) handles[ri].Free();
                                    }
                                }
                                if (scRes.HasCross2v != 0 && float.IsFinite(scRes.Cross2vLoss))
                                {
                                    currentBest = Math.Min(currentBest, scRes.Cross2vLoss);
                                    var sl0 = SidFontLayer.FromNative(in scRes.Cross2vGenome0, in scRes.Cross2vFilter0, modelNorm, scRes.Cross2vDetuneCents0, scRes.Cross2vLayerVol0);
                                    var sl1 = SidFontLayer.FromNative(in scRes.Cross2vGenome1, in scRes.Cross2vFilter1, modelNorm, scRes.Cross2vDetuneCents1, scRes.Cross2vLayerVol1);
                                    candidates.Add(new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.SameChip2v,
                                        Voices = 2,
                                        Chips = [modelNorm],
                                        NeedsFilter = scRes.Cross2vFilter0.FiltEnabled != 0 || scRes.Cross2vFilter1.FiltEnabled != 0,
                                        Loss = scRes.Cross2vLoss,
                                        TableCost = CombineTableCost(sl0.ComputeTableCost(), sl1.ComputeTableCost()),
                                        Layers = [sl0, sl1],
                                    });
                                }
                                if (scRes.HasCross3v != 0 && float.IsFinite(scRes.Cross3vLoss))
                                {
                                    currentBest = Math.Min(currentBest, scRes.Cross3vLoss);
                                    var sl0 = SidFontLayer.FromNative(in scRes.Cross3vGenome0, in scRes.Cross3vFilter0, modelNorm, scRes.Cross3vDetuneCents0, scRes.Cross3vLayerVol0);
                                    var sl1 = SidFontLayer.FromNative(in scRes.Cross3vGenome1, in scRes.Cross3vFilter1, modelNorm, scRes.Cross3vDetuneCents1, scRes.Cross3vLayerVol1);
                                    var sl2 = SidFontLayer.FromNative(in scRes.Cross3vGenome2, in scRes.Cross3vFilter2, modelNorm, scRes.Cross3vDetuneCents2, scRes.Cross3vLayerVol2);
                                    candidates.Add(new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.SameChip3v,
                                        Voices = 3,
                                        Chips = [modelNorm],
                                        NeedsFilter = scRes.Cross3vFilter0.FiltEnabled != 0 || scRes.Cross3vFilter1.FiltEnabled != 0 || scRes.Cross3vFilter2.FiltEnabled != 0,
                                        Loss = scRes.Cross3vLoss,
                                        TableCost = CombineTableCost(sl0.ComputeTableCost(), sl1.ComputeTableCost(), sl2.ComputeTableCost()),
                                        Layers = [sl0, sl1, sl2],
                                    });
                                }
                            }
                        }

                        var melodicGhostHint = options.DetectMelodicGhostHits
                            ? DetectSecondaryGhostAttack(refs[centerIdx], sampleRate)
                            : null;
                        for (int ci = 0; ci < candidates.Count; ci++)
                        {
                            var cand = candidates[ci];
                            if (cand.Kind is SidFontTierKinds.Minimal or SidFontTierKinds.Compact
                                or SidFontTierKinds.Dry1v or SidFontTierKinds.Filtered1v
                                or SidFontTierKinds.CrossSid2v or SidFontTierKinds.CrossSid3v
                                && cand.Layers.Any(l => l.HasModBits()))
                            {
                                cand = cand with { Layers = [.. cand.Layers.Select(l => l.WithoutModBits())] };
                            }
                            if (cand.Origin is null)
                            {
                                cand = cand with
                                {
                                    Origin = SidFontTierOrigins.Native,
                                    SourceMultispeed = multispeed,
                                };
                            }
                            if (melodicGhostHint is { } mgh && !cand.GhostDelayMs.HasValue)
                            {
                                cand = cand with
                                {
                                    GhostDelayMs = mgh.DelayMs,
                                    GhostGain = mgh.Gain,
                                };
                            }
                            candidates[ci] = cand;
                        }

                        if (improve && item.ExistingCell is not null)
                            candidates.AddRange(item.ExistingCell.Tiers);

                        float[] centerRef = refs[centerIdx];
                        bool aaDecimation = preset.Options.EnableAaDecimation != 0;
                        SidFontVisualRecord? centerRefVis = null;

                        List<SidFontTier> pruned = SidFontArchive.ParetoPruneTiers(candidates)
                            .Select(t =>
                            {
                                if (t.LoudnessDb.HasValue && t.SpecDeltaDb.HasValue && t.SpecCorr2D.HasValue)
                                    return t;
                                float[] tWav = RenderTierMonoForLoudness(
                                    t, centerPitch, item.GateSec, velDyn,
                                    multispeed, sampleRate, is6581, aaDecimation);
                                centerRefVis ??= SidFontVisuals.ComputeVisualRecord(centerRef, (int)sampleRate);
                                var sidVis = SidFontVisuals.ComputeVisualRecord(tWav, (int)sampleRate);
                                var metrics = SidFontVisuals.ComputeSpectrogramMetrics(centerRefVis, sidVis);
                                return t with
                                {
                                    LoudnessDb = t.LoudnessDb ?? SidFontVisuals.ComputeGainDb(centerRef, tWav),
                                    SpecDeltaDb = t.SpecDeltaDb ?? (float)Math.Round(metrics.SpecDeltaDb, 2, MidpointRounding.AwayFromZero),
                                    SpecCorr2D = t.SpecCorr2D ?? (float)Math.Round(metrics.SpecCorr2D, 4, MidpointRounding.AwayFromZero),
                                };
                            })
                            .ToList();

                        SidFontTier bestTier = pruned.OrderBy(t => t.Loss).First();
                        float prunedBestLoss = bestTier.Loss;
                        string tierKinds = string.Join(",", pruned.Select(t => t.Kind));
                        int cumulativeRestarts = (item.ExistingCell?.TotalRestarts ?? 0) + effectiveRestarts;
                        float cellLoudnessDb = bestTier.LoudnessDb ?? 0f;

                        SidFontTier? legatoTier = null;
                        float legatoLoudnessDb = 0f;
                        bool legatoIdentical = false;
                        float? legatoIdenticalEvalLoss = null;
                        if (options.Legato)
                        {
                            NativeNoteSample centerSample = samples[centerIdx];
                            int legatoRc;
                            NativeSidGenome legatoGenome;
                            unsafe
                            {
                                fixed (float* pCenter = centerRef)
                                {
                                    legatoRc = NativeDsp.chipforge_refine_legato_retrigger(
                                        pCenter,
                                        (nuint)centerRef.Length,
                                        in centerSample,
                                        in winner1vG,
                                        in winner1vF,
                                        sampleRate,
                                        is6581 ? (byte)1 : (byte)0,
                                        multispeed,
                                        0f,
                                        out legatoGenome);
                                }
                            }

                            if (legatoRc == 0)
                            {
                                if (!GenomesEqual(in winner1vG, in legatoGenome))
                                {
                                    float legatoLoss = EvalGenomeLoss(
                                        refs, samples, in legatoGenome, in winner1vF,
                                        sampleRate, is6581, multispeed);
                                    var legLayer = SidFontLayer.FromNative(in legatoGenome, in winner1vF, modelNorm);
                                    bool legFiltered = winner1vF.FiltEnabled != 0;
                                    var rawLegTier = new SidFontTier
                                    {
                                        Kind = legFiltered ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v,
                                        Voices = 1,
                                        Chips = [modelNorm],
                                        NeedsFilter = legFiltered,
                                        Loss = float.IsFinite(legatoLoss) ? legatoLoss : currentBest,
                                        TableCost = legLayer.ComputeTableCost(),
                                        Layers = [legLayer],
                                    };
                                    float[] legSidWav = RenderTierMonoForLoudness(
                                        rawLegTier, centerPitch, item.GateSec, velDyn,
                                        multispeed, sampleRate, is6581, aaDecimation);
                                    legatoLoudnessDb = SidFontVisuals.ComputeGainDb(centerRef, legSidWav);
                                    legatoTier = rawLegTier with { LoudnessDb = legatoLoudnessDb };
                                }
                                else
                                {
                                    legatoIdentical = true;
                                    float evalRetrig = EvalGenomeLoss(
                                        [centerRef], [centerSample], in winner1vG, in winner1vF,
                                        sampleRate, is6581, multispeed);
                                    legatoIdenticalEvalLoss = float.IsFinite(evalRetrig) ? evalRetrig : currentBest;
                                }
                            }
                        }

                        bool wasImproved = false;
                        bool wasTierImproved = false;
                        string improveNote = "";
                        if (item.ExistingCell is null && item.ExistingAlias is { EvalLoss: { } oldAliasLoss })
                        {
                            if (prunedBestLoss >= oldAliasLoss - 1e-4f)
                            {
                                int aliasRestarts = item.ExistingAlias.TotalRestarts + effectiveRestarts;
                                bool entryDoneKeepAlias;
                                lock (sync)
                                {
                                    if (entryMap.TryGetValue(item.EntryId, out var curE) && curE.Aliases is { } alMap)
                                    {
                                        alMap[item.CellKey] = item.ExistingAlias with { TotalRestarts = aliasRestarts };
                                    }
                                    entryDoneKeepAlias = pendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
                                    if (!entryDoneKeepAlias)
                                        checkpointWriter.RequestSave();
                                }
                                string keepAliasName = item.EntryName;
                                float keepAliasBest = oldAliasLoss;
                                int keepAliasCount = 0;
                                FinalizeAndSaveEntryIfDone(item.EntryId, ref keepAliasName, ref keepAliasBest, ref keepAliasCount, entryDoneKeepAlias);
                                var keepSnap = tracker.MarkCompleted(workerId, label, oldAliasLoss);
                                EmitProgress(keepSnap);
                                OnLog?.Invoke(FormatCompletedLine(keepSnap, $"{label} ({item.EntryName}) [kept alias {oldAliasLoss:F4} vs {prunedBestLoss:F4}]", oldAliasLoss, "alias"));
                                OnCellCompleted?.Invoke(
                                    item.SlotIndex, workerId, item.EntryId, item.CellKey,
                                    SidFontClusterState.Aliased, oldAliasLoss, item.ExistingAlias.Reason, false, aliasRestarts);
                                if (entryDoneKeepAlias)
                                    OnInstrumentCompleted?.Invoke(item.EntryId, keepAliasName, keepAliasBest, keepAliasCount, outPath);
                                return;
                            }
                            wasImproved = true;
                            improveNote = $" [alias-broken {oldAliasLoss:F4}->{prunedBestLoss:F4}]";
                        }
                        else if (improve && item.ExistingCell is not null)
                        {
                            float oldBest = item.ExistingCell.Tiers.Min(t => t.Loss);
                            wasImproved = prunedBestLoss < oldBest - 1e-4f;
                            wasTierImproved = !wasImproved && AnyTierImproved(item.ExistingCell.Tiers, pruned);
                            improveNote = wasImproved
                                ? $" [improved {oldBest:F4}->{prunedBestLoss:F4}]"
                                : (wasTierImproved ? $" [tier-improved, kept {oldBest:F4}]" : $" [kept {oldBest:F4}]");
                        }

                        float entryBestLossSnap;
                        int entryCellsCountSnap;
                        bool entryDone;

                        if (pruned.Any(t => t.CrossEvalMatrix is null) || (legatoTier is not null && legatoTier.CrossEvalMatrix is null))
                        {
                            var ceTargets = crossEvalTargetsCache.GetOrAdd(
                                item.Program,
                                p => new Lazy<List<CrossEvalTarget>>(
                                    () => BuildCrossEvalTargets(p, sf2Path, sampleRate, sharedProbeCache: null),
                                    LazyThreadSafetyMode.ExecutionAndPublication)).Value;
                            if (ceTargets.Count > 0)
                            {
                                string srcRetrigKey = item.CellKey;
                                for (int ti = 0; ti < pruned.Count; ti++)
                                {
                                    if (pruned[ti].CrossEvalMatrix is null)
                                    {
                                        var row = ComputeTierCrossEvalMatrix(pruned[ti], srcRetrigKey, ceTargets, sampleRate, is6581, multispeed);
                                        if (row.Count > 0)
                                            pruned[ti] = pruned[ti] with { CrossEvalMatrix = row };
                                    }
                                }
                                bestTier = pruned.OrderBy(t => t.Loss).First();
                                if (legatoTier is not null && legatoTier.CrossEvalMatrix is null)
                                {
                                    string srcLegKey = SidFontCellKey.Format(item.Reg, item.Dur, item.Vel, "legato");
                                    var legRow = ComputeTierCrossEvalMatrix(legatoTier, srcLegKey, ceTargets, sampleRate, is6581, multispeed);
                                    if (legRow.Count > 0)
                                        legatoTier = legatoTier with { CrossEvalMatrix = legRow };
                                }
                            }
                        }

                        lock (sync)
                        {
                            int? visualId = null;
                            if (visualRec is not null)
                            {
                                if (item.ExistingCell?.VisualId is int exVis && exVis >= 0 && exVis < visuals.Count)
                                {
                                    visualId = exVis;
                                    visuals[exVis] = visualRec;
                                }
                                else
                                {
                                    visualId = visuals.Count;
                                    visuals.Add(visualRec);
                                }
                            }
                            else if (item.ExistingCell?.VisualId is int keepVis)
                            {
                                visualId = keepVis;
                            }

                            var newCell = new SidFontCell
                            {
                                Register = item.Reg,
                                Duration = item.Dur,
                                VelocityBand = item.Vel,
                                Articulation = "retrigger",
                                LoudnessDb = cellLoudnessDb,
                                VisualId = visualId,
                                TotalRestarts = cumulativeRestarts,
                                Effort = effortLabel,
                                Tiers = pruned,
                            };

                            SidFontCell? legatoCell = legatoTier is null
                                ? null
                                : new SidFontCell
                                {
                                    Register = item.Reg,
                                    Duration = item.Dur,
                                    VelocityBand = item.Vel,
                                    Articulation = "legato",
                                    LoudnessDb = legatoLoudnessDb,
                                    VisualId = visualId,
                                    TotalRestarts = cumulativeRestarts,
                                    Effort = effortLabel,
                                    Tiers = [legatoTier],
                                };

                            string retriggerKey = item.CellKey;
                            string legatoKey = SidFontCellKey.Format(item.Reg, item.Dur, item.Vel, "legato");
                            string entryUpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

                            if (!entryMap.TryGetValue(item.EntryId, out var entry))
                            {
                                var initialCells = new List<SidFontCell>(legatoCell is null ? 1 : 2) { newCell };
                                if (legatoCell is not null)
                                    initialCells.Add(legatoCell);

                                Dictionary<string, SidFontCellAlias>? initAliases = null;
                                if (legatoIdentical)
                                {
                                    initAliases = new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase)
                                    {
                                        [legatoKey] = new SidFontCellAlias
                                        {
                                            Target = retriggerKey,
                                            Reason = "legato_identical",
                                            EvalLoss = legatoIdenticalEvalLoss,
                                            DeltaLoss = 0f,
                                            TotalRestarts = 0,
                                        },
                                    };
                                }

                                Dictionary<string, Dictionary<string, float>>? initMatrix = null;
                                if (bestTier.CrossEvalMatrix is { Count: > 0 } bestCe)
                                {
                                    initMatrix = new Dictionary<string, Dictionary<string, float>>(StringComparer.OrdinalIgnoreCase)
                                    {
                                        [retriggerKey] = bestCe,
                                    };
                                    if (legatoTier?.CrossEvalMatrix is { Count: > 0 } legCe)
                                        initMatrix[legatoKey] = legCe;
                                }

                                entry = new SidFontEntry
                                {
                                    Id = item.EntryId,
                                    Name = item.EntryName,
                                    Category = SidFontCategories.ForGmProgram(item.Program),
                                    GmProgram = item.Program,
                                    PreviewPattern = GmPrograms.BassRoleProgs.Contains(item.Program) ? "bass_octave" : "chord_arp",
                                    Cells = initialCells,
                                    Aliases = initAliases,
                                    CrossEvalMatrix = initMatrix,
                                    UpdatedUtc = entryUpdatedUtc,
                                };
                            }
                            else
                            {
                                var updatedCells = entry.Cells
                                    .Where(c =>
                                        !(string.Equals(c.Register, item.Reg, StringComparison.OrdinalIgnoreCase)
                                          && string.Equals(c.Duration, item.Dur, StringComparison.OrdinalIgnoreCase)
                                          && string.Equals(c.VelocityBand, item.Vel, StringComparison.OrdinalIgnoreCase)
                                          && (string.Equals(c.Articulation, "retrigger", StringComparison.OrdinalIgnoreCase)
                                              || ((legatoCell is not null || legatoIdentical) && string.Equals(c.Articulation, "legato", StringComparison.OrdinalIgnoreCase)))))
                                    .ToList();
                                updatedCells.Add(newCell);
                                if (legatoCell is not null)
                                    updatedCells.Add(legatoCell);

                                var aliasMap = entry.Aliases is not null
                                    ? new Dictionary<string, SidFontCellAlias>(entry.Aliases, StringComparer.OrdinalIgnoreCase)
                                    : new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase);

                                aliasMap.Remove(retriggerKey);
                                if (legatoCell is not null)
                                    aliasMap.Remove(legatoKey);
                                else if (legatoIdentical)
                                {
                                    int prevLegRestarts = aliasMap.TryGetValue(legatoKey, out var prevLegAlias) ? prevLegAlias.TotalRestarts : 0;
                                    aliasMap[legatoKey] = new SidFontCellAlias
                                    {
                                        Target = retriggerKey,
                                        Reason = "legato_identical",
                                        EvalLoss = legatoIdenticalEvalLoss,
                                        DeltaLoss = 0f,
                                        TotalRestarts = prevLegRestarts,
                                    };
                                }

                                Dictionary<string, Dictionary<string, float>>? updatedMatrix = entry.CrossEvalMatrix is not null
                                    ? new Dictionary<string, Dictionary<string, float>>(entry.CrossEvalMatrix, StringComparer.OrdinalIgnoreCase)
                                    : null;
                                if (bestTier.CrossEvalMatrix is { Count: > 0 } bestCe)
                                {
                                    updatedMatrix ??= new Dictionary<string, Dictionary<string, float>>(StringComparer.OrdinalIgnoreCase);
                                    updatedMatrix[retriggerKey] = bestCe;
                                }
                                if (legatoTier?.CrossEvalMatrix is { Count: > 0 } legCe)
                                {
                                    updatedMatrix ??= new Dictionary<string, Dictionary<string, float>>(StringComparer.OrdinalIgnoreCase);
                                    updatedMatrix[legatoKey] = legCe;
                                }

                                entry = entry with
                                {
                                    Cells = updatedCells,
                                    Aliases = aliasMap.Count > 0 ? aliasMap : null,
                                    CrossEvalMatrix = updatedMatrix,
                                    UpdatedUtc = entryUpdatedUtc,
                                };
                            }

                            entryMap[item.EntryId] = entry;
                            newlyComputed++;
                            entryCellsCountSnap = entry.Cells.Count;
                            entryBestLossSnap = entry.Cells.Where(c => c.Tiers.Count > 0).Select(c => c.Tiers.Min(t => t.Loss)).DefaultIfEmpty(prunedBestLoss).Min();
                            entryDone = pendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
                            if (!entryDone)
                                checkpointWriter.RequestSave();
                        }

                        string entryNameFinal = item.EntryName;
                        FinalizeAndSaveEntryIfDone(
                            item.EntryId,
                            ref entryNameFinal,
                            ref entryBestLossSnap,
                            ref entryCellsCountSnap,
                            entryDone);

                        var snap = tracker.MarkCompleted(workerId, label, prunedBestLoss);
                        EmitProgress(snap);
                        string legatoTag = legatoTier is not null ? "+legato" : "";
                        OnLog?.Invoke(FormatCompletedLine(snap, $"{label} ({item.EntryName}){improveNote}{legatoTag}", prunedBestLoss, tierKinds));

                        SidFontClusterState doneState = wasImproved
                            ? SidFontClusterState.Improved
                            : (wasTierImproved ? SidFontClusterState.TierImproved : SidFontClusterState.Done);
                        OnCellCompleted?.Invoke(
                            item.SlotIndex, workerId, item.EntryId, item.CellKey,
                            doneState, prunedBestLoss, null, wasImproved, cumulativeRestarts);
                        if (entryDone)
                            OnInstrumentCompleted?.Invoke(item.EntryId, entryNameFinal, entryBestLossSnap, entryCellsCountSnap, outPath);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        OnLog?.Invoke($"[sidfont-build] Error on {label}: {ex.Message}");
                        OnCellCompleted?.Invoke(
                            item.SlotIndex, workerId, item.EntryId, item.CellKey,
                            SidFontClusterState.Failed, null, ex.Message, false, item.ExistingCell?.TotalRestarts ?? 0);
                        throw;
                    }
                    finally
                    {
                        NativeDsp.chipforge_set_worker_slot(-1);
                    }
            }

            if (!options.AutoTrainer && melodicWork.Count > 0)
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
                    return 2;
                }

                using var cancelReg = ct.Register(() =>
                {
                    lock (schedLock) Monitor.PulseAll(schedLock);
                });

                int workerCount = Math.Min(workers, melodicWork.Count);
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
                                lock (_dynamicWorkerLock) Monitor.PulseAll(_dynamicWorkerLock);
                                return;
                            }
                            if (options.DynamicWorkers)
                            {
                                WaitForDynamicWorkerGate(dynSlot, ct, () => Volatile.Read(ref melodicRemainingCount) > 0);
                            }
                            if (ct.IsCancellationRequested || Volatile.Read(ref stoppedByTimeLimit) != 0)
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
                                    if (ct.IsCancellationRequested || Volatile.Read(ref stoppedByTimeLimit) != 0)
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
                                lock (_dynamicWorkerLock) Monitor.PulseAll(_dynamicWorkerLock);
                                return;
                            }

                            try
                            {
                                ProcessMelodicItem(nextItem, dynSlot);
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

            // 2. Percussion optimization
            void ProcessDrumItem(DrumWorkItem item, int workerId)
            {
                            if (ct.IsCancellationRequested || Volatile.Read(ref stoppedByTimeLimit) != 0)
                                return;

                            try { _pauseGate.Wait(ct); } catch (OperationCanceledException) { return; }
                            if (ct.IsCancellationRequested) return;

                            if (options.LimitMinutes > 0.0 && swTotal.Elapsed.TotalMinutes >= options.LimitMinutes)
                            {
                                Interlocked.Exchange(ref stoppedByTimeLimit, 1);
                                return;
                            }

                            string label = $"PERC{item.Note:D2}";
                            try
                            {
                            int prevRestarts = item.ExistingCell?.TotalRestarts ?? 0;
                            int drumPasses = ComputeDrumPassBudget(options.Restarts, maxRestarts, prevRestarts);
                            if (drumPasses <= 0)
                            {
                                lock (sync)
                                {
                                    Interlocked.Increment(ref skipped);
                                    _ = pendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1));
                                }
                                tracker.UpdateWorker(workerId, label, SidFontBuildStage.Skipped);
                                tracker.MarkSkipped(1);
                                EmitProgress(tracker.GetSnapshot());
                                float? skipLoss = item.ExistingCell is { Tiers.Count: > 0 } ec ? ec.Tiers.Min(t => t.Loss) : null;
                                OnCellCompleted?.Invoke(
                                    item.SlotIndex, workerId, item.EntryId, item.CellKey,
                                    SidFontClusterState.Skipped, skipLoss, null, false, prevRestarts);
                                return;
                            }

                            NativeDsp.chipforge_set_worker_slot(workerId);
                            OnCellStarted?.Invoke(item.SlotIndex, workerId, item.EntryId, item.CellKey);
                            tracker.UpdateWorker(workerId, label, SidFontBuildStage.Sf2Probe);

                            float[] wav = RenderSf2Probe(sf2Path, [0], item.Note, 0.14f, 0.32f, sampleRate, isPerc: true);
                            SidFontVisualRecord? visualRec = options.IncludeVisuals
                                ? SidFontVisuals.ComputeVisualRecord(wav, (int)sampleRate)
                                : null;

                            var sample = new NativeNoteSample { MidiPitch = item.Note, GateSec = 0.14f, VelocityDyn = 1.0f };
                            NativeSidGenome defaultDrumSeed = CreateDrumSeedGenome();
                            List<NativeSidGenome>? drumMvSecondarySeeds = item.ExistingCell?.Tiers
                                .Where(t => t.Voices >= 2 && t.Layers.Count >= 2)
                                .OrderBy(t => t.Loss)
                                .FirstOrDefault()
                                ?.Layers.Skip(1)
                                .Select(l => l.ResolveGenome())
                                .ToList();

                            // Rust drum optimizer already executes deterministic screening (Stage 1/2/4/5) plus
                            // up to 8 internal SA restarts per FFI call; cap outer passes to avoid 12x redundant screening
                            // while scaling internal SA iterations with requested restarts.
                            int outerDrumPasses = Math.Clamp((drumPasses + 3) / 4, 1, 3);
                            uint drumIters = (uint)Math.Clamp(iters + Math.Max(0, drumPasses - 1) * 16, 60, 400);
                            byte chip6581Flag = is6581 ? (byte)1 : (byte)0;

                            SidFontTier? bestDryTier = null;
                            SidFontTier? bestFiltTier = null;
                            SidFontTier? bestSameChip2vTier = null;
                            SidFontTier? bestCross2vTier = null;
                            SidFontTier? bestCross3vTier = null;
                            NativeDrum2SidResult? bestDrum2Res = null;
                            float currentBestDrumLoss = float.PositiveInfinity;
                            int executedPasses = 0;

                            for (int pass = 0; pass < outerDrumPasses; pass++)
                            {
                                NativeSidGenome seedP = (pass >= 1 && drumMvSecondarySeeds is not null && pass - 1 < drumMvSecondarySeeds.Count)
                                    ? drumMvSecondarySeeds[pass - 1]
                                    : defaultDrumSeed;
                                if (ct.IsCancellationRequested) break;
                                try { _pauseGate.Wait(ct); } catch (OperationCanceledException) { break; }
                                if (ct.IsCancellationRequested) break;
                                OnWorkerPassChanged?.Invoke(
                                    workerId, pass + 1, outerDrumPasses,
                                    float.IsFinite(currentBestDrumLoss) ? currentBestDrumLoss : null);

                                ulong passSeed = SidFontSeedHelper.ComputeSeedForRestartPass(item.BaseSeed, prevRestarts + pass);

                                tracker.UpdateWorker(workerId, label, SidFontBuildStage.DrumOptimize,
                                    float.IsFinite(currentBestDrumLoss) ? currentBestDrumLoss : null);

                                NativeSidGenome candDryDrum;
                                NativeFilterSpec candDryFilt;
                                float candDryLoss;
                                unsafe
                                {
                                    fixed (float* pWav = wav)
                                    {
                                        int rcDry = NativeDsp.chipforge_optimize_drum_ex(
                                            pWav, (nuint)wav.Length, in sample, in seedP,
                                            drumIters, passSeed,
                                            sampleRate, chip6581Flag, multispeed, 0,
                                            out candDryDrum, out candDryFilt, out _, out candDryLoss);
                                        if (rcDry != 0)
                                            throw new InvalidOperationException($"chipforge_optimize_drum_ex (dry) failed for note {item.Note} with code {rcDry}.");
                                    }
                                }

                                if (float.IsFinite(candDryLoss) && (bestDryTier is null || candDryLoss < bestDryTier.Loss))
                                {
                                    var dryLayer = SidFontLayer.FromNative(in candDryDrum, in candDryFilt, modelNorm);
                                    bestDryTier = new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Dry1v,
                                        Voices = 1,
                                        Chips = [modelNorm],
                                        NeedsFilter = false,
                                        Loss = candDryLoss,
                                        TableCost = dryLayer.ComputeTableCost(),
                                        Layers = [dryLayer],
                                    };
                                    currentBestDrumLoss = Math.Min(currentBestDrumLoss, candDryLoss);
                                }

                                if (options.CrossSid)
                                {
                                    tracker.UpdateWorker(workerId, label, SidFontBuildStage.Drum2Sid,
                                        float.IsFinite(currentBestDrumLoss) ? currentBestDrumLoss : null);
                                    NativeDrum2SidResult drum2Res;
                                    unsafe
                                    {
                                        fixed (float* pWav = wav)
                                        {
                                            int rc2 = NativeDsp.chipforge_optimize_drum_2sid_ex(
                                                pWav, (nuint)wav.Length, in sample, in seedP,
                                                drumIters, passSeed,
                                                sampleRate, chip6581Flag, multispeed,
                                                out drum2Res);
                                            if (rc2 != 0)
                                                throw new InvalidOperationException($"chipforge_optimize_drum_2sid_ex failed for note {item.Note} with code {rc2}.");
                                        }
                                    }

                                    if (float.IsFinite(drum2Res.Loss1v))
                                    {
                                        bool filt1vActive = drum2Res.F1.FiltEnabled != 0;
                                        if (filt1vActive)
                                        {
                                            if (bestFiltTier is null || drum2Res.Loss1v < bestFiltTier.Loss)
                                            {
                                                var l1v = SidFontLayer.FromNative(in drum2Res.G1, in drum2Res.F1, modelNorm);
                                                bestFiltTier = new SidFontTier
                                                {
                                                    Kind = SidFontTierKinds.Filtered1v,
                                                    Voices = 1,
                                                    Chips = [modelNorm],
                                                    NeedsFilter = true,
                                                    Loss = drum2Res.Loss1v,
                                                    TableCost = l1v.ComputeTableCost(),
                                                    Layers = [l1v],
                                                };
                                            }
                                        }
                                        else if (bestDryTier is null || drum2Res.Loss1v < bestDryTier.Loss)
                                        {
                                            var l1vDry = SidFontLayer.FromNative(in drum2Res.G1, in drum2Res.F1, modelNorm);
                                            bestDryTier = new SidFontTier
                                            {
                                                Kind = SidFontTierKinds.Dry1v,
                                                Voices = 1,
                                                Chips = [modelNorm],
                                                NeedsFilter = false,
                                                Loss = drum2Res.Loss1v,
                                                TableCost = l1vDry.ComputeTableCost(),
                                                Layers = [l1vDry],
                                            };
                                        }
                                        currentBestDrumLoss = Math.Min(currentBestDrumLoss, drum2Res.Loss1v);
                                    }

                                    if (drum2Res.Has2sid != 0 && float.IsFinite(drum2Res.Loss2sid)
                                        && (bestCross2vTier is null || drum2Res.Loss2sid < bestCross2vTier.Loss))
                                    {
                                        bestDrum2Res = drum2Res;
                                        var l2v0 = SidFontLayer.FromNative(in drum2Res.G1, in drum2Res.F1, modelNorm, detuneCents: 0f, layerVol: 15);
                                        byte vol2 = Math.Clamp(drum2Res.Vol2, (byte)1, (byte)15);
                                        var l2v1 = SidFontLayer.FromNative(in drum2Res.G2, in drum2Res.F2, modelNorm, detuneCents: drum2Res.Detune2Cents, layerVol: vol2);
                                        bestCross2vTier = new SidFontTier
                                        {
                                            Kind = SidFontTierKinds.CrossSid2v,
                                            Voices = 2,
                                            Chips = [modelNorm, modelNorm],
                                            NeedsFilter = drum2Res.F1.FiltEnabled != 0 || drum2Res.F2.FiltEnabled != 0,
                                            Loss = drum2Res.Loss2sid,
                                            TableCost = CombineTableCost(l2v0.ComputeTableCost(), l2v1.ComputeTableCost()),
                                            Layers = [l2v0, l2v1],
                                        };
                                        // Real SameChip2v optimization with per-Voice $D417 routing (both directions + DRY layer polish + Joint-SA)
                                        NativeDrum2SidResult sc2Res;
                                        unsafe
                                        {
                                            fixed (float* pWav = wav)
                                            {
                                                int rcSc = NativeDsp.chipforge_optimize_drum_same_chip_2v_ex(
                                                    pWav, (nuint)wav.Length, in sample, in drum2Res,
                                                    sampleRate, chip6581Flag, multispeed,
                                                    out sc2Res);
                                                if (rcSc != 0)
                                                    sc2Res = default;
                                            }
                                        }
                                        if (sc2Res.Has2sid != 0 && float.IsFinite(sc2Res.Loss2sid) && sc2Res.Loss2sid > 0f
                                            && (bestSameChip2vTier is null || sc2Res.Loss2sid < bestSameChip2vTier.Loss))
                                        {
                                            var sc0 = SidFontLayer.FromNative(in sc2Res.G1, in sc2Res.F1, modelNorm, detuneCents: 0f, layerVol: 15);
                                            byte scVol2 = Math.Clamp(sc2Res.Vol2, (byte)1, (byte)15);
                                            var sc1 = SidFontLayer.FromNative(in sc2Res.G2, in sc2Res.F2, modelNorm, detuneCents: sc2Res.Detune2Cents, layerVol: scVol2);
                                            bestSameChip2vTier = new SidFontTier
                                            {
                                                Kind = SidFontTierKinds.SameChip2v,
                                                Voices = 2,
                                                Chips = [modelNorm],
                                                NeedsFilter = sc2Res.F1.FiltEnabled != 0 || sc2Res.F2.FiltEnabled != 0,
                                                Loss = sc2Res.Loss2sid,
                                                TableCost = CombineTableCost(sc0.ComputeTableCost(), sc1.ComputeTableCost()),
                                                Layers = [sc0, sc1],
                                            };
                                        }
                                        currentBestDrumLoss = Math.Min(currentBestDrumLoss, drum2Res.Loss2sid);
                                    }
                                }
                                else
                                {
                                    tracker.UpdateWorker(workerId, label, SidFontBuildStage.FilterGrid,
                                        float.IsFinite(currentBestDrumLoss) ? currentBestDrumLoss : null);
                                    NativeSidGenome candFiltDrum;
                                    NativeFilterSpec candFiltSpec;
                                    float candFiltLoss;
                                    unsafe
                                    {
                                        fixed (float* pWav = wav)
                                        {
                                            int rcEx = NativeDsp.chipforge_optimize_drum_ex(
                                                pWav, (nuint)wav.Length, in sample, in seedP,
                                                drumIters, passSeed,
                                                sampleRate, chip6581Flag, multispeed, 1,
                                                out candFiltDrum, out candFiltSpec, out _, out candFiltLoss);
                                            if (rcEx != 0)
                                                throw new InvalidOperationException($"chipforge_optimize_drum_ex failed for note {item.Note} with code {rcEx}.");
                                        }
                                    }

                                    if (float.IsFinite(candFiltLoss))
                                    {
                                        bool filtActive = candFiltSpec.FiltEnabled != 0;
                                        if (filtActive)
                                        {
                                            if (bestFiltTier is null || candFiltLoss < bestFiltTier.Loss)
                                            {
                                                var fLayer = SidFontLayer.FromNative(in candFiltDrum, in candFiltSpec, modelNorm);
                                                bestFiltTier = new SidFontTier
                                                {
                                                    Kind = SidFontTierKinds.Filtered1v,
                                                    Voices = 1,
                                                    Chips = [modelNorm],
                                                    NeedsFilter = true,
                                                    Loss = candFiltLoss,
                                                    TableCost = fLayer.ComputeTableCost(),
                                                    Layers = [fLayer],
                                                };
                                            }
                                        }
                                        else if (bestDryTier is null || candFiltLoss < bestDryTier.Loss)
                                        {
                                            var fDryLayer = SidFontLayer.FromNative(in candFiltDrum, in candFiltSpec, modelNorm);
                                            bestDryTier = new SidFontTier
                                            {
                                                Kind = SidFontTierKinds.Dry1v,
                                                Voices = 1,
                                                Chips = [modelNorm],
                                                NeedsFilter = false,
                                                Loss = candFiltLoss,
                                                TableCost = fDryLayer.ComputeTableCost(),
                                                Layers = [fDryLayer],
                                            };
                                        }
                                        currentBestDrumLoss = Math.Min(currentBestDrumLoss, candFiltLoss);
                                    }
                                }

                                executedPasses++;
                                if (targetLoss > 0f && float.IsFinite(currentBestDrumLoss) && currentBestDrumLoss <= targetLoss)
                                    break;
                            }

                            if (executedPasses == 0)
                                return;

                            if (options.CrossSid && bestDrum2Res.HasValue && bestDrum2Res.Value.Has2sid != 0)
                            {
                                NativeDrum2SidResult res2For3v = bestDrum2Res.Value;
                                NativeDrum3SidResult drum3Res;
                                unsafe
                                {
                                    fixed (float* pWav = wav)
                                    {
                                        int rc3 = NativeDsp.chipforge_optimize_drum_3sid_ex(
                                            pWav, (nuint)wav.Length, in sample, in res2For3v,
                                            sampleRate, chip6581Flag, multispeed,
                                            out drum3Res);
                                        if (rc3 != 0)
                                            throw new InvalidOperationException($"chipforge_optimize_drum_3sid_ex failed for note {item.Note} with code {rc3}.");
                                    }
                                }
                                if (drum3Res.Has3sid != 0 && float.IsFinite(drum3Res.Loss3sid))
                                {
                                    byte v1 = Math.Clamp(drum3Res.Vol1, (byte)1, (byte)15);
                                    byte v2 = Math.Clamp(drum3Res.Vol2, (byte)1, (byte)15);
                                    byte v3 = Math.Clamp(drum3Res.Vol3, (byte)1, (byte)15);
                                    var l3v0 = SidFontLayer.FromNative(in drum3Res.G1, in drum3Res.F1, modelNorm, detuneCents: drum3Res.Detune1Cents, layerVol: v1);
                                    var l3v1 = SidFontLayer.FromNative(in drum3Res.G2, in drum3Res.F2, modelNorm, detuneCents: drum3Res.Detune2Cents, layerVol: v2);
                                    var l3v2 = SidFontLayer.FromNative(in drum3Res.G3, in drum3Res.F3, modelNorm, detuneCents: drum3Res.Detune3Cents, layerVol: v3);
                                    bestCross3vTier = new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.CrossSid3v,
                                        Voices = 3,
                                        Chips = [modelNorm, modelNorm, modelNorm],
                                        NeedsFilter = drum3Res.F1.FiltEnabled != 0 || drum3Res.F2.FiltEnabled != 0 || drum3Res.F3.FiltEnabled != 0,
                                        Loss = drum3Res.Loss3sid,
                                        TableCost = CombineTableCost(CombineTableCost(l3v0.ComputeTableCost(), l3v1.ComputeTableCost()), l3v2.ComputeTableCost()),
                                        Layers = [l3v0, l3v1, l3v2],
                                    };
                                }
                            }

                            var drumCandidates = new List<SidFontTier>(6);
                            if (bestDryTier is not null)
                                drumCandidates.Add(bestDryTier);
                            if (bestFiltTier is not null)
                                drumCandidates.Add(bestFiltTier);
                            if (bestSameChip2vTier is not null)
                                drumCandidates.Add(bestSameChip2vTier);
                            if (bestCross2vTier is not null)
                                drumCandidates.Add(bestCross2vTier);
                            if (bestCross3vTier is not null)
                                drumCandidates.Add(bestCross3vTier);
                            var ghostHint = DetectSecondaryGhostAttack(wav, sampleRate);
                            for (int ci = 0; ci < drumCandidates.Count; ci++)
                            {
                                var cand = drumCandidates[ci];
                                if (cand.Kind is SidFontTierKinds.Minimal or SidFontTierKinds.Compact
                                    or SidFontTierKinds.Dry1v or SidFontTierKinds.Filtered1v
                                    or SidFontTierKinds.CrossSid2v or SidFontTierKinds.CrossSid3v
                                    && cand.Layers.Any(l => l.HasModBits()))
                                {
                                    cand = cand with { Layers = [.. cand.Layers.Select(l => l.WithoutModBits())] };
                                }
                                if (cand.Origin is null)
                                {
                                    cand = cand with
                                    {
                                        Origin = SidFontTierOrigins.Native,
                                        SourceMultispeed = multispeed,
                                    };
                                }
                                if (ghostHint is { } gh && !cand.GhostDelayMs.HasValue)
                                {
                                    cand = cand with
                                    {
                                        GhostDelayMs = gh.DelayMs,
                                        GhostGain = gh.Gain,
                                    };
                                }
                                drumCandidates[ci] = cand;
                            }
                            if (improve && item.ExistingCell is not null)
                                drumCandidates.AddRange(item.ExistingCell.Tiers);

                            bool drumAaDecimation = preset.Options.EnableAaDecimation != 0;
                            SidFontVisualRecord? drumRefVis = null;
                            List<SidFontTier> drumPruned = SidFontArchive.ParetoPruneTiers(drumCandidates)
                                .Select(t =>
                                {
                                    if (t.LoudnessDb.HasValue && t.SpecDeltaDb.HasValue && t.SpecCorr2D.HasValue)
                                        return t;
                                    float[] tWav = RenderTierMonoForLoudness(
                                        t, item.Note, 0.14f, 1.0f,
                                        multispeed, sampleRate, is6581, drumAaDecimation);
                                    drumRefVis ??= SidFontVisuals.ComputeVisualRecord(wav, (int)sampleRate);
                                    var sidVis = SidFontVisuals.ComputeVisualRecord(tWav, (int)sampleRate);
                                    var metrics = SidFontVisuals.ComputeSpectrogramMetrics(drumRefVis, sidVis);
                                    return t with
                                    {
                                        LoudnessDb = t.LoudnessDb ?? SidFontVisuals.ComputeGainDb(wav, tWav),
                                        SpecDeltaDb = t.SpecDeltaDb ?? (float)Math.Round(metrics.SpecDeltaDb, 2, MidpointRounding.AwayFromZero),
                                        SpecCorr2D = t.SpecCorr2D ?? (float)Math.Round(metrics.SpecCorr2D, 4, MidpointRounding.AwayFromZero),
                                    };
                                })
                                .ToList();

                            SidFontTier drumBestTier = drumPruned.OrderBy(t => t.Loss).First();
                            float drumPrunedBest = drumBestTier.Loss;
                            int drumRestarts = prevRestarts + executedPasses;
                            float drumLoudnessDb = drumBestTier.LoudnessDb ?? 0f;

                            bool wasImproved = false;
                            bool wasTierImproved = false;
                            if (improve && item.ExistingCell is not null)
                            {
                                wasImproved = drumPrunedBest < item.ExistingCell.Tiers.Min(t => t.Loss) - 1e-4f;
                                wasTierImproved = !wasImproved && AnyTierImproved(item.ExistingCell.Tiers, drumPruned);
                            }

                            int entryCellsCountSnap;
                            bool entryDone;

                            lock (sync)
                            {
                                int? visualId = null;
                                if (visualRec is not null)
                                {
                                    if (item.ExistingCell?.VisualId is int exVis && exVis >= 0 && exVis < visuals.Count)
                                    {
                                        visualId = exVis;
                                        visuals[exVis] = visualRec;
                                    }
                                    else
                                    {
                                        visualId = visuals.Count;
                                        visuals.Add(visualRec);
                                    }
                                }
                                else if (item.ExistingCell?.VisualId is int keepVis)
                                {
                                    visualId = keepVis;
                                }

                                var entry = new SidFontEntry
                                {
                                    Id = item.EntryId,
                                    Name = item.EntryName,
                                    Category = SidFontCategories.Drums,
                                    GmPercNote = item.Note,
                                    PreviewPattern = "drum_beat",
                                    UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                                    Cells =
                                    [
                                        new SidFontCell
                                        {
                                            Register = "any",
                                            Duration = "short",
                                            VelocityBand = "mid",
                                            Articulation = "retrigger",
                                            LoudnessDb = drumLoudnessDb,
                                            VisualId = visualId,
                                            TotalRestarts = drumRestarts,
                                            Effort = effortLabel,
                                            Tiers = drumPruned,
                                        }
                                    ],
                                };

                                entryMap[item.EntryId] = entry;
                                newlyComputed++;
                                entryCellsCountSnap = entry.Cells.Count;
                                checkpointWriter.RequestSave();
                                entryDone = pendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
                            }

                            var snap = tracker.MarkCompleted(workerId, label, drumPrunedBest);
                            EmitProgress(snap);
                            string drumTierKinds = string.Join(",", drumPruned.Select(t => t.Kind));
                            OnLog?.Invoke(FormatCompletedLine(snap, $"{label} ({item.EntryName})", drumPrunedBest, drumTierKinds));

                            SidFontClusterState doneState = wasImproved
                            ? SidFontClusterState.Improved
                            : (wasTierImproved ? SidFontClusterState.TierImproved : SidFontClusterState.Done);
                            OnCellCompleted?.Invoke(
                                item.SlotIndex, workerId, item.EntryId, item.CellKey,
                                doneState, drumPrunedBest, null, wasImproved, drumRestarts);
                            if (entryDone)
                                OnInstrumentCompleted?.Invoke(item.EntryId, item.EntryName, drumPrunedBest, entryCellsCountSnap, outPath);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            OnLog?.Invoke($"[sidfont-build] Error on {label}: {ex.Message}");
                            OnCellCompleted?.Invoke(
                                item.SlotIndex, workerId, item.EntryId, item.CellKey,
                                SidFontClusterState.Failed, null, ex.Message, false, item.ExistingCell?.TotalRestarts ?? 0);
                            throw;
                        }
                            finally
                            {
                                NativeDsp.chipforge_set_worker_slot(-1);
                            }
            }

            if (options.AutoTrainer && (melodicWork.Count > 0 || drumWork.Count > 0))
            {
                var schedLock = new object();
                long trainerSeq = 0;
                int statsTotalRuns = 0;
                int statsImprovedRuns = 0;
                float statsTotalGain = 0f;
                string? statsBestLabel = null;
                float statsBestGain = 0f;
                int statsAliasBreaks = 0;
                int statsRipples = 0;
                int statsMvEscalations = 0;
                var recentGains = new List<SidFontAutoTrainerHit>(8);
                var bestGainByCell = new Dictionary<(string EntryId, string CellKey), SidFontAutoTrainerHit>();
                var jobs = new List<AutoTrainerJob>(melodicWork.Count + drumWork.Count);

                lock (sync)
                {
                    foreach (var m in melodicWork)
                    {
                        entryMap.TryGetValue(m.EntryId, out var e);
                        float? med = e is not null ? SidFontDeviationHelper.ComputeEntryMedianLoss(e) : null;
                        float dev = e is not null
                            ? SidFontDeviationHelper.ComputeCellDeviation(e, m.ExistingCell, m.ExistingAlias, options.DeviationMetric, med, m.CellKey)
                            : m.DeviationDelta;
                        SidFontTier? bt = m.ExistingCell?.Tiers.OrderBy(t => t.Loss).FirstOrDefault();
                        float? crossEstimate = (bt is null && m.ExistingAlias is null && e is not null)
                            ? SidFontDeviationHelper.ComputeCrossMatrixForTarget(e, m.CellKey, med).BestCrossLoss
                            : null;
                        float bestLoss = bt?.Loss ?? m.ExistingAlias?.EvalLoss ?? crossEstimate ?? 4.0f;
                        jobs.Add(new AutoTrainerJob
                        {
                            Melodic = m,
                            EntryId = m.EntryId,
                            EntryName = m.EntryName,
                            CellKey = m.CellKey,
                            SlotIndex = m.SlotIndex,
                            BestLoss = float.IsFinite(bestLoss) ? bestLoss : 4.0f,
                            SpecCorr2D = bt?.SpecCorr2D ?? 0.7f,
                            SpecDeltaDb = bt?.SpecDeltaDb ?? 6.0f,
                            DeviationDelta = dev,
                            HasMultiVoice = m.ExistingCell?.Tiers.Any(t => t.Voices >= 2) ?? false,
                            IsAlias = m.ExistingCell is null && m.ExistingAlias is not null,
                            HistoricalRestarts = m.ExistingCell?.TotalRestarts ?? m.ExistingAlias?.TotalRestarts ?? 0,
                        });
                    }
                    foreach (var d in drumWork)
                    {
                        SidFontTier? bt = d.ExistingCell?.Tiers.OrderBy(t => t.Loss).FirstOrDefault();
                        float bestLoss = bt?.Loss ?? 4.0f;
                        jobs.Add(new AutoTrainerJob
                        {
                            Drum = d,
                            EntryId = d.EntryId,
                            EntryName = d.EntryName,
                            CellKey = d.CellKey,
                            SlotIndex = d.SlotIndex,
                            BestLoss = float.IsFinite(bestLoss) ? bestLoss : 4.0f,
                            SpecCorr2D = bt?.SpecCorr2D ?? 0.7f,
                            SpecDeltaDb = bt?.SpecDeltaDb ?? 6.0f,
                            DeviationDelta = d.DeviationDelta,
                            HasMultiVoice = d.ExistingCell?.Tiers.Any(t => t.Voices >= 2) ?? false,
                            IsAlias = false,
                            HistoricalRestarts = d.ExistingCell?.TotalRestarts ?? 0,
                        });
                    }
                }

                static (float Mean, float Median) ComputePoolStats(List<AutoTrainerJob> pool)
                {
                    if (pool.Count == 0) return (0f, 0f);
                    var vals = new List<float>(pool.Count);
                    double sum = 0.0;
                    foreach (var j in pool)
                    {
                        if (float.IsFinite(j.BestLoss))
                        {
                            vals.Add(j.BestLoss);
                            sum += j.BestLoss;
                        }
                    }
                    if (vals.Count == 0) return (0f, 0f);
                    vals.Sort();
                    int m = vals.Count / 2;
                    float median = (vals.Count & 1) == 1 ? vals[m] : 0.5f * (vals[m - 1] + vals[m]);
                    return ((float)(sum / vals.Count), median);
                }

                var (initialPoolMean, initialPoolMedian) = ComputePoolStats(jobs);
                OnAutoTrainerStats?.Invoke(new SidFontAutoTrainerStats(
                    0, 0, jobs.Count, initialPoolMedian, initialPoolMedian, initialPoolMean, initialPoolMean, 0f, 0, null, 0f, 0, 0, 0, [], []));

                int trainerWorkers = Math.Min(workers, jobs.Count);
                var trainerTasks = new Task[trainerWorkers];
                for (int tw = 0; tw < trainerWorkers; tw++)
                {
                    int workerId = tw;
                    trainerTasks[tw] = Task.Run(() =>
                    {
                        while (!ct.IsCancellationRequested && Volatile.Read(ref stoppedByTimeLimit) == 0)
                        {
                            if (options.DynamicWorkers)
                                WaitForDynamicWorkerGate(workerId, ct, () => !ct.IsCancellationRequested);
                            if (ct.IsCancellationRequested || Volatile.Read(ref stoppedByTimeLimit) != 0)
                                break;

                            try { _pauseGate.Wait(ct); } catch (OperationCanceledException) { break; }
                            if (ct.IsCancellationRequested) break;

                            if (options.LimitMinutes > 0.0 && swTotal.Elapsed.TotalMinutes >= options.LimitMinutes)
                            {
                                Interlocked.Exchange(ref stoppedByTimeLimit, 1);
                                break;
                            }

                            AutoTrainerJob? chosen = null;
                            float chosenScore = float.NegativeInfinity;
                            long seqSnap;
                            lock (schedLock)
                            {
                                seqSnap = ++trainerSeq;
                                foreach (var job in jobs)
                                {
                                    if (job.InFlight) continue;
                                    bool isDrum = job.Drum is not null;
                                    float veryCloseMax = isDrum ? 1.00f : 0.15f;
                                    float goodMax = isDrum ? 1.50f : 0.28f;
                                    float compromiseMax = isDrum ? 2.20f : 0.48f;
                                    float excessLoss = Math.Max(0f, job.BestLoss - veryCloseMax);
                                    float baseScore = job.BestLoss
                                        + excessLoss * excessLoss * 0.5f
                                        + (1f - Math.Clamp(job.SpecCorr2D, 0f, 1f)) * 1.5f
                                        + Math.Max(0f, job.SpecDeltaDb - 3f) * 0.05f
                                        + job.DeviationDelta * 1.2f;
                                    float mvBonus = (options.SameChipMultiVoice || options.CrossSid) && !job.HasMultiVoice ? 0.35f : 0f;
                                    float aliasBonus = job.IsAlias && job.DeviationDelta > 0.15f ? 0.50f : 0f;
                                    float greenSuppression = !job.IsAlias && job.BestLoss <= veryCloseMax
                                        ? 0.06f
                                        : (!job.IsAlias && job.BestLoss <= goodMax ? 0.14f : 1f);
                                    float redPriority = job.BestLoss > compromiseMax
                                        ? 1.6f
                                        : (job.BestLoss > goodMax ? 1.15f : 1.0f);
                                    float damping = 1f + 0.35f * job.SessionAttempts + 0.06f * Math.Min(job.HistoricalRestarts, 30)
                                        + (job.ConsecutiveNoGain >= 2 ? 1.5f * (job.ConsecutiveNoGain - 1) : 0f);
                                    float cooldownPenalty = job.CooldownUntilSeq > seqSnap ? 0.50f : 1f;
                                    float score = ((baseScore + mvBonus + aliasBonus) * greenSuppression * redPriority + job.RippleBoost) * cooldownPenalty / damping;
                                    if (score > chosenScore)
                                    {
                                        chosenScore = score;
                                        chosen = job;
                                    }
                                }
                                if (chosen is not null)
                                    chosen.InFlight = true;
                            }

                            if (chosen is null)
                            {
                                Thread.Sleep(100);
                                continue;
                            }

                            bool coldStart = chosen.Melodic is not null && chosen.EscalationStage == 1 && !chosen.IsAlias;
                            string reason = chosen.IsAlias
                                ? "Alias-Break"
                                : (chosen.RippleBoost > 0.1f
                                    ? "Ripple"
                                    : (coldStart
                                        ? "Kaltstart"
                                        : (chosen.EscalationStage >= 2 && !chosen.HasMultiVoice && (options.SameChipMultiVoice || options.CrossSid)
                                            ? "2V-Eskal."
                                            : (chosen.DeviationDelta >= 0.20f ? $"Δ+{chosen.DeviationDelta:F2}" : "Schwachstelle"))));
                            OnAutoTrainerWorkerAssigned?.Invoke(workerId, reason);
                            OnLog?.Invoke(string.Create(CultureInfo.InvariantCulture,
                                $"[AutoTrainer] W{workerId + 1} -> {chosen.EntryName} [{chosen.CellKey}] ({reason}, score={chosenScore:F2})"));

                            float oldLoss = chosen.BestLoss;
                            SidFontCell? prevCellSnap = chosen.Melodic?.ExistingCell ?? chosen.Drum?.ExistingCell;
                            try
                            {
                                if (chosen.Melodic is { } m)
                                {
                                    bool mvOnly = chosen.EscalationStage >= 2
                                        && !chosen.IsAlias
                                        && !chosen.HasMultiVoice
                                        && m.ExistingCell is not null
                                        && (options.SameChipMultiVoice || options.CrossSid);
                                    var updatedM = m with
                                    {
                                        BaseSeed = SidFontSeedHelper.ComputeSeedForRestartPass(m.BaseSeed, chosen.SessionAttempts),
                                        ForceNative = chosen.IsAlias || coldStart || m.ForceNative,
                                    };
                                    ProcessMelodicItem(
                                        updatedM,
                                        workerId,
                                        forceNativeOverride: chosen.IsAlias || coldStart,
                                        mvOnlyOverride: mvOnly,
                                        ignoreWarmSeedOverride: coldStart);
                                }
                                else if (chosen.Drum is { } d)
                                {
                                    var updatedD = d with
                                    {
                                        BaseSeed = SidFontSeedHelper.ComputeSeedForRestartPass(d.BaseSeed, chosen.SessionAttempts),
                                    };
                                    ProcessDrumItem(updatedD, workerId);
                                }
                            }
                            finally
                            {
                                lock (schedLock)
                                {
                                    float newLoss = oldLoss;
                                    lock (sync)
                                    {
                                        if (entryMap.TryGetValue(chosen.EntryId, out var curE))
                                        {
                                            SidFontCell? curC = curE.Cells.FirstOrDefault(c =>
                                                string.Equals(
                                                    SidFontCellKey.Format(c.Register, c.Duration, c.VelocityBand, c.Articulation),
                                                    chosen.CellKey,
                                                    StringComparison.OrdinalIgnoreCase)
                                                && c.Tiers.Count > 0);
                                            SidFontCellAlias? curA = null;
                                            curE.Aliases?.TryGetValue(chosen.CellKey, out curA);

                                            if (curC is not null)
                                            {
                                                SidFontTier? bt = curC.Tiers.OrderBy(t => t.Loss).FirstOrDefault();
                                                newLoss = bt?.Loss ?? oldLoss;
                                                chosen.BestLoss = newLoss;
                                                chosen.SpecCorr2D = bt?.SpecCorr2D ?? chosen.SpecCorr2D;
                                                chosen.SpecDeltaDb = bt?.SpecDeltaDb ?? chosen.SpecDeltaDb;
                                                chosen.HasMultiVoice = curC.Tiers.Any(t => t.Voices >= 2);
                                                chosen.IsAlias = false;
                                                chosen.HistoricalRestarts = curC.TotalRestarts;
                                                if (chosen.Melodic is not null)
                                                    chosen.Melodic = chosen.Melodic with { ExistingCell = curC, ExistingAlias = null };
                                                else if (chosen.Drum is not null)
                                                    chosen.Drum = chosen.Drum with { ExistingCell = curC };
                                            }
                                            else if (curA is not null)
                                            {
                                                newLoss = curA.EvalLoss ?? oldLoss;
                                                chosen.BestLoss = newLoss;
                                                if (chosen.Melodic is not null)
                                                    chosen.Melodic = chosen.Melodic with { ExistingAlias = curA };
                                            }
                                            float? med = SidFontDeviationHelper.ComputeEntryMedianLoss(curE);
                                            chosen.DeviationDelta = SidFontDeviationHelper.ComputeCellDeviation(
                                                curE, curC, curA, options.DeviationMetric, med, chosen.CellKey);
                                        }
                                    }

                                    float gain = oldLoss - newLoss;
                                    bool anyTierImproved = false;
                                    float bestTierGain = 0f;
                                    if (gain < 0.0005f && prevCellSnap is not null)
                                    {
                                        SidFontCell? updatedCellSnap = chosen.Melodic?.ExistingCell ?? chosen.Drum?.ExistingCell;
                                        if (updatedCellSnap is not null && AnyTierImproved(prevCellSnap.Tiers, updatedCellSnap.Tiers))
                                        {
                                            anyTierImproved = true;
                                            var prevByKind = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
                                            foreach (var pt in prevCellSnap.Tiers)
                                                prevByKind[pt.Kind] = prevByKind.TryGetValue(pt.Kind, out float cur) ? Math.Min(cur, pt.Loss) : pt.Loss;
                                            foreach (var nt in updatedCellSnap.Tiers)
                                            {
                                                if (prevByKind.TryGetValue(nt.Kind, out float oldTl) && nt.Loss < oldTl - 1e-4f)
                                                    bestTierGain = Math.Max(bestTierGain, oldTl - nt.Loss);
                                            }
                                        }
                                    }

                                    chosen.SessionAttempts++;
                                    chosen.LastGain = Math.Max(gain, bestTierGain);
                                    chosen.RippleBoost = 0f;
                                    chosen.InFlight = false;

                                    statsTotalRuns++;
                                    if (reason == "Alias-Break") statsAliasBreaks++;
                                    else if (reason == "Ripple") statsRipples++;
                                    else if (reason == "2V-Eskal.") statsMvEscalations++;

                                    if (gain >= 0.0005f || anyTierImproved)
                                    {
                                        float effectiveGain = gain >= 0.0005f ? gain : bestTierGain;
                                        string hitReason = gain >= 0.0005f ? reason : $"{reason}·Tier";
                                        statsImprovedRuns++;
                                        if (gain >= 0.0005f)
                                        {
                                            statsTotalGain += gain;
                                            if (gain > statsBestGain)
                                            {
                                                statsBestGain = gain;
                                                statsBestLabel = chosen.EntryName;
                                            }
                                        }
                                        var hit = new SidFontAutoTrainerHit(
                                            chosen.EntryId,
                                            chosen.EntryName,
                                            chosen.CellKey,
                                            oldLoss,
                                            newLoss,
                                            effectiveGain,
                                            hitReason);
                                        recentGains.Insert(0, hit);
                                        if (recentGains.Count > 30)
                                            recentGains.RemoveAt(recentGains.Count - 1);
                                        if (gain >= 0.0005f)
                                        {
                                            var cellTuple = (chosen.EntryId, chosen.CellKey);
                                            if (bestGainByCell.TryGetValue(cellTuple, out var prevBestHit))
                                            {
                                                bestGainByCell[cellTuple] = prevBestHit with
                                                {
                                                    NewLoss = newLoss,
                                                    Gain = prevBestHit.Gain + gain,
                                                    Reason = reason,
                                                };
                                            }
                                            else
                                            {
                                                bestGainByCell[cellTuple] = hit;
                                            }
                                        }
                                        chosen.ConsecutiveNoGain = 0;
                                        chosen.CooldownUntilSeq = 0;
                                        if (gain >= 0.005f)
                                        {
                                            foreach (var sib in jobs)
                                            {
                                                if (!ReferenceEquals(sib, chosen) && string.Equals(sib.EntryId, chosen.EntryId, StringComparison.Ordinal))
                                                {
                                                    sib.RippleBoost = Math.Min(2.0f, sib.RippleBoost + 0.8f);
                                                    sib.CooldownUntilSeq = 0;
                                                }
                                            }
                                        }
                                        checkpointWriter.RequestSave();
                                    }
                                    else
                                    {
                                        chosen.ConsecutiveNoGain++;
                                        if (chosen.ConsecutiveNoGain >= 2)
                                            chosen.CooldownUntilSeq = trainerSeq + Math.Max(2, trainerWorkers * 2);
                                        chosen.EscalationStage = Math.Min(2, chosen.EscalationStage + 1);
                                    }

                                    int cooldownCount = 0;
                                    foreach (var j in jobs)
                                        if (j.CooldownUntilSeq > trainerSeq)
                                            cooldownCount++;
                                    var (curPoolMean, curPoolMedian) = ComputePoolStats(jobs);
                                    var topGainsSnap = bestGainByCell.Values
                                        .OrderByDescending(x => x.Gain)
                                        .ToList();
                                    var recentGainsSnap = recentGains.ToList();
                                    OnAutoTrainerStats?.Invoke(new SidFontAutoTrainerStats(
                                        statsTotalRuns,
                                        statsImprovedRuns,
                                        jobs.Count,
                                        initialPoolMedian,
                                        curPoolMedian,
                                        initialPoolMean,
                                        curPoolMean,
                                        statsTotalGain,
                                        cooldownCount,
                                        statsBestLabel,
                                        statsBestGain,
                                        statsAliasBreaks,
                                        statsRipples,
                                        statsMvEscalations,
                                        topGainsSnap,
                                        recentGainsSnap));
                                }
                            }
                        }
                    }, ct);
                }
                Task.WaitAll(trainerTasks);
            }
            else if (stoppedByTimeLimit == 0 && drumWork.Count > 0)
            {
                var drumQueue = new ConcurrentQueue<DrumWorkItem>(drumWork);
                int drumWorkerCount = Math.Min(workers, drumWork.Count);
                var drumTasks = new Task[drumWorkerCount];
                for (int dw = 0; dw < drumWorkerCount; dw++)
                {
                    int workerId = dw;
                    drumTasks[dw] = Task.Run(() =>
                    {
                        while (!ct.IsCancellationRequested && Volatile.Read(ref stoppedByTimeLimit) == 0)
                        {
                            if (drumQueue.IsEmpty)
                            {
                                lock (_dynamicWorkerLock) Monitor.PulseAll(_dynamicWorkerLock);
                                return;
                            }
                            if (options.DynamicWorkers)
                                WaitForDynamicWorkerGate(workerId, ct, () => !drumQueue.IsEmpty);
                            if (ct.IsCancellationRequested || Volatile.Read(ref stoppedByTimeLimit) != 0)
                                return;

                            if (!drumQueue.TryDequeue(out var item))
                            {
                                lock (_dynamicWorkerLock) Monitor.PulseAll(_dynamicWorkerLock);
                                return;
                            }

                            ProcessDrumItem(item, workerId);
                        }
                    }, ct);
                }
                Task.WaitAll(drumTasks);
            }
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
        EmitProgress(tracker.GetSnapshot());

        if (!cancelled)
        {
            bool anyPostFixed = false;
            foreach (string eid in entryMap.Keys.ToList())
            {
                if (FinalizeEntryAliases(eid))
                    anyPostFixed = true;
            }
            if (anyPostFixed || !File.Exists(outPath))
                SidFontArchive.Save(outPath, BuildSnapshot());
        }
        else if (!File.Exists(outPath))
        {
            SidFontArchive.Save(outPath, BuildSnapshot());
        }

        swTotal.Stop();
        OnLog?.Invoke(string.Format(CultureInfo.InvariantCulture,
            "[sidfont-build] Done in {0:F2}s: computed={1}, skipped={2}, entries={3}, visuals={4} -> {5}",
            swTotal.Elapsed.TotalSeconds, newlyComputed, skipped, entryMap.Count, visuals.Count, outPath));

        return new SidFontBuildSummary(
            OutputPath: outPath,
            ComputedCells: newlyComputed,
            SkippedCells: skipped,
            TotalEntries: entryMap.Count,
            VisualCount: visuals.Count,
            ElapsedSec: swTotal.Elapsed.TotalSeconds,
            StoppedByTimeLimit: stoppedByTimeLimit != 0,
            Cancelled: cancelled);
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

    private static (long SizeBytes, string Sha256First1MbPlusSize) ComputeSf2Fingerprint(string sf2Path)
    {
        var fi = new FileInfo(sf2Path);
        const int OneMb = 1024 * 1024;
        int toRead = (int)Math.Min(OneMb, fi.Length);
        byte[] head = new byte[toRead];
        using (var fs = fi.OpenRead())
        {
            int readTotal = 0;
            while (readTotal < toRead)
            {
                int n = fs.Read(head, readTotal, toRead - readTotal);
                if (n <= 0) break;
                readTotal += n;
            }
            if (readTotal < toRead)
                head = head[..readTotal];
        }

        Span<byte> lenLe = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(lenLe, fi.Length);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(head);
        sha.AppendData(lenLe);
        string hex = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        return (fi.Length, hex);
    }

    private static unsafe float[] RenderSf2Probe(
        string sf2,
        int[] progs,
        int pitch,
        float gateSec,
        float totalSec,
        uint sampleRate,
        bool isPerc,
        int velocity = 96)
    {
        int[] safeProgs = progs.Length > 0 ? progs : [0];
        nuint numProgs = (nuint)progs.Length;
        byte percFlag = isPerc ? (byte)1 : (byte)0;
        byte velClamped = (byte)Math.Clamp(velocity, 1, 127);

        int estCap = Math.Max(256, (int)Math.Ceiling(Math.Max(totalSec, gateSec) * sampleRate) + 128);
        var buf = new float[estCap];
        fixed (int* pProgs = safeProgs)
        fixed (float* pBuf = buf)
        {
            nuint req = NativeDsp.chipforge_render_sf2_probe_vel(
                sf2, pProgs, numProgs, pitch, gateSec, totalSec, sampleRate, percFlag, velClamped, null, 0);
            int reqLen = Math.Max(1, (int)req);
            if (reqLen > buf.Length)
            {
                buf = new float[reqLen];
                fixed (float* pBuf2 = buf)
                {
                    nuint written = NativeDsp.chipforge_render_sf2_probe_vel(
                        sf2, pProgs, numProgs, pitch, gateSec, totalSec, sampleRate, percFlag, velClamped, pBuf2, (nuint)buf.Length);
                    int actual = Math.Clamp((int)written, 0, buf.Length);
                    return actual == buf.Length ? buf : buf[..actual];
                }
            }
            else
            {
                nuint written = NativeDsp.chipforge_render_sf2_probe_vel(
                    sf2, pProgs, numProgs, pitch, gateSec, totalSec, sampleRate, percFlag, velClamped, pBuf, (nuint)buf.Length);
                int actual = Math.Clamp((int)written, 0, buf.Length);
                return actual == buf.Length ? buf : buf[..actual];
            }
        }
    }

    private static unsafe (NativeSidGenome BestGenome, float InitLoss, float BestLoss) OptimizeInstrumentEx(
        IReadOnlyList<float[]> refs,
        NativeNoteSample[] samples,
        NativeSidGenome seedGenome,
        NativeFilterSpec sectionFilter,
        uint iterations,
        ulong taskSeed,
        uint sampleRate,
        bool is6581,
        in NativeSearchOptions searchOptions,
        int multispeed = 1,
        int voicesMode = 1,
        float brightness = 0f)
    {
        int n = refs.Count;
        var handles = new GCHandle[n];
        var ptrs = new float*[n];
        var lens = new nuint[n];
        try
        {
            for (int i = 0; i < n; i++)
            {
                handles[i] = GCHandle.Alloc(refs[i], GCHandleType.Pinned);
                ptrs[i] = (float*)handles[i].AddrOfPinnedObject();
                lens[i] = (nuint)refs[i].Length;
            }

            fixed (float** ppWavs = ptrs)
            fixed (nuint* pLens = lens)
            fixed (NativeNoteSample* pSamples = samples)
            {
                int rc = NativeDsp.chipforge_optimize_instrument_ex(
                    ppWavs, pLens, pSamples, (nuint)n,
                    in seedGenome, in sectionFilter, iterations, taskSeed,
                    voicesMode, sampleRate, is6581 ? (byte)1 : (byte)0, multispeed, brightness,
                    out NativeSidGenome bestGenome, out float initLoss, out float bestLoss, in searchOptions);
                if (rc != 0)
                    throw new InvalidOperationException($"chipforge_optimize_instrument_ex returned error code {rc}.");
                return (bestGenome, initLoss, bestLoss);
            }
        }
        finally
        {
            for (int i = 0; i < n; i++)
            {
                if (handles[i].IsAllocated)
                    handles[i].Free();
            }
        }
    }

    private static unsafe NativeInstrumentVariantsResult RefineInstrumentVariantsEx(
        IReadOnlyList<float[]> refs,
        NativeNoteSample[] samples,
        NativeSidGenome dryWinner,
        uint sampleRate,
        bool is6581,
        in NativeSearchOptions searchOptions,
        int multispeed = 1,
        float brightness = 0f)
    {
        int n = refs.Count;
        var handles = new GCHandle[n];
        var ptrs = new float*[n];
        var lens = new nuint[n];
        try
        {
            for (int i = 0; i < n; i++)
            {
                handles[i] = GCHandle.Alloc(refs[i], GCHandleType.Pinned);
                ptrs[i] = (float*)handles[i].AddrOfPinnedObject();
                lens[i] = (nuint)refs[i].Length;
            }

            fixed (float** ppWavs = ptrs)
            fixed (nuint* pLens = lens)
            fixed (NativeNoteSample* pSamples = samples)
            {
                int rc = NativeDsp.chipforge_refine_instrument_variants_ex(
                    ppWavs, pLens, pSamples, (nuint)n,
                    in dryWinner, sampleRate, is6581 ? (byte)1 : (byte)0, multispeed, brightness,
                    in searchOptions, out NativeInstrumentVariantsResult res);
                if (rc != 0)
                    throw new InvalidOperationException($"chipforge_refine_instrument_variants_ex returned error code {rc}.");
                return res;
            }
        }
        finally
        {
            for (int i = 0; i < n; i++)
            {
                if (handles[i].IsAllocated)
                    handles[i].Free();
            }
        }
    }

    private static unsafe NativeCrossSidVariantsResult RefineCrossSidVariantsEx(
        IReadOnlyList<float[]> refs,
        NativeNoteSample[] samples,
        NativeSidGenome baseG1,
        NativeFilterSpec baseF1,
        uint sampleRate,
        bool is6581,
        in NativeSearchOptions searchOptions,
        int multispeed = 1,
        float brightness = 0f)
    {
        int n = refs.Count;
        var handles = new GCHandle[n];
        var ptrs = new float*[n];
        var lens = new nuint[n];
        try
        {
            for (int i = 0; i < n; i++)
            {
                handles[i] = GCHandle.Alloc(refs[i], GCHandleType.Pinned);
                ptrs[i] = (float*)handles[i].AddrOfPinnedObject();
                lens[i] = (nuint)refs[i].Length;
            }

            fixed (float** ppWavs = ptrs)
            fixed (nuint* pLens = lens)
            fixed (NativeNoteSample* pSamples = samples)
            {
                int rc = NativeDsp.chipforge_refine_cross_sid_variants_ex(
                    in baseG1, in baseF1, ppWavs, pLens, pSamples, (nuint)n,
                    sampleRate, is6581 ? (byte)1 : (byte)0, multispeed, brightness,
                    in searchOptions, out NativeCrossSidVariantsResult res);
                if (rc != 0)
                    throw new InvalidOperationException($"chipforge_refine_cross_sid_variants_ex returned error code {rc}.");
                return res;
            }
        }
        finally
        {
            for (int i = 0; i < n; i++)
            {
                if (handles[i].IsAllocated)
                    handles[i].Free();
            }
        }
    }

    private static float EvalGenomeLoss(
        IReadOnlyList<float[]> refs,
        NativeNoteSample[] samples,
        in NativeSidGenome genome,
        in NativeFilterSpec filter,
        uint sampleRate,
        bool is6581,
        int multispeed,
        int voicesMode = 1)
        => NativeDsp.EvalGenomeLoss(refs, samples, in genome, in filter, sampleRate, is6581, multispeed, voicesMode);

    private static unsafe float[] RenderTierMonoForLoudness(
        SidFontTier tier,
        int midiPitch,
        float gateSec,
        float velocityDyn,
        int multispeed,
        uint sampleRate,
        bool is6581,
        bool aaDecimation)
    {
        if (tier.Layers.Count == 0)
            return [];

        if (tier.Layers.Count > 1)
        {
            return SidFontRenderer.RenderTierMonoAndVisual(
                tier, midiPitch, gateSec, velocityDyn, multispeed, sampleRate, aaDecimation).MonoPcm;
        }

        var layer = tier.Layers[0];
        NativeSidGenome g = layer.ResolveGenome();
        NativeFilterSpec f = layer.ResolveFilter();
        int totalSamples = Math.Max(2048, (int)Math.Ceiling((gateSec + 0.25f) * sampleRate));
        var buf = new float[totalSamples];
        fixed (float* pOut = buf)
        {
            nuint written = NativeDsp.chipforge_synth_genome(
                in g, in f, midiPitch, gateSec, velocityDyn,
                Math.Max(1, tier.Voices), sampleRate,
                is6581 ? (byte)1 : (byte)0, Math.Max(1, multispeed),
                trimTestF0: 0, pOut, (nuint)buf.Length, out _);
            int actual = Math.Clamp((int)written, 0, buf.Length);
            return actual == buf.Length ? buf : buf[..actual];
        }
    }

    private static unsafe bool GenomesEqual(in NativeSidGenome a, in NativeSidGenome b)
    {
        NativeSidGenome ca = a;
        NativeSidGenome cb = b;
        return MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref ca, 1))
            .SequenceEqual(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref cb, 1)));
    }

    private static unsafe NativeSidGenome CreateDrumSeedGenome()
    {
        var seedP = new NativeSidGenome
        {
            Ad = 0x06,
            Sr = 0x42,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
            WtLen = 2,
            WtLoop = -1,
            PtInit = 0x0400,
            RingModRatio = 1.498f,
            MaxGateSec = 0.14f,
            DurRows = 2,
        };
        seedP.WtWave[0] = 0x81;
        seedP.WtNote[0] = 0xD0;
        seedP.WtWave[1] = 0x11;
        seedP.WtNote[1] = 0x00;
        return seedP;
    }

    private static SidFontTableCost CombineTableCost(params SidFontTableCost[] costs) => new()
    {
        WtRows = costs.Sum(c => c.WtRows),
        PtRows = costs.Sum(c => c.PtRows),
        FtRows = costs.Sum(c => c.FtRows),
    };

    private static unsafe NativeSidGenome TruncateGenomeWt(NativeSidGenome g, byte maxRows)
    {
        if (g.WtLen > maxRows && maxRows >= 1)
        {
            int n = Math.Min((int)g.WtLen, 16);
            int lastWaveIdx = -1;
            for (int i = maxRows - 1; i < n; i++)
            {
                byte w = g.WtWave[i];
                if (w >= 0x10 && w < 0xF0)
                    lastWaveIdx = i;
            }
            if (lastWaveIdx >= maxRows)
            {
                g.WtWave[maxRows - 1] = g.WtWave[lastWaveIdx];
                g.WtNote[maxRows - 1] = g.WtNote[lastWaveIdx];
            }
            g.WtLen = maxRows;
            if (g.WtLoop >= maxRows)
                g.WtLoop = -1;
        }
        return g;
    }

    private static string SanitizeId(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c) || c == '_')
                sb.Append(c);
            else if (c is ' ' or '-' or '.')
                sb.Append('_');
        }
        return sb.Length > 0 ? sb.ToString() : "custom";
    }

    private static void WriteJsonAtomic<T>(string path, T value)
    {
        string full = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string tmp = $"{full}.tmp.{Guid.NewGuid():N}";
        try
        {
            string json = JsonSerializer.Serialize(value, SidFontJson.Options);
            File.WriteAllText(tmp, json);
            File.Move(tmp, full, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmp))
                    File.Delete(tmp);
            }
            catch
            {
                // Ignore temp cleanup failure.
            }
            throw;
        }
    }

    public static Dictionary<int, (int InstId, float Loss)> LoadBestStaticPerProgram(string csvPath, int expectedInstCount = 71)
    {
        if (!File.Exists(csvPath))
            throw new FileNotFoundException($"Coverage matrix CSV not found: '{csvPath}'", csvPath);

        using var sr = new StreamReader(csvPath);
        string? headerLine = sr.ReadLine();
        if (string.IsNullOrWhiteSpace(headerLine))
            throw new InvalidDataException($"Coverage matrix CSV is empty: '{csvPath}'");

        string[] headers = headerLine.Split(',');
        int progCol = -1;
        var instCols = new List<(int ColIdx, int InstId)>();
        for (int c = 0; c < headers.Length; c++)
        {
            string h = headers[c].Trim().Trim('"');
            if (string.Equals(h, "program", StringComparison.OrdinalIgnoreCase))
            {
                progCol = c;
            }
            else if (int.TryParse(h, NumberStyles.Integer, CultureInfo.InvariantCulture, out int instId)
                     && instId >= 1 && instId <= expectedInstCount)
            {
                instCols.Add((c, instId));
            }
        }

        if (progCol < 0 || instCols.Count == 0)
            throw new InvalidDataException($"Invalid coverage_matrix.csv header in '{csvPath}'");

        var result = new Dictionary<int, (int InstId, float Loss)>();
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            string[] cells = line.Split(',');
            if (progCol >= cells.Length || !int.TryParse(cells[progCol].Trim().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out int prog))
                continue;

            int bestId = -1;
            float bestLoss = float.PositiveInfinity;
            foreach (var (colIdx, instId) in instCols)
            {
                if (colIdx >= cells.Length)
                    continue;
                if (float.TryParse(cells[colIdx].Trim().Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out float v)
                    && float.IsFinite(v)
                    && v < bestLoss)
                {
                    bestLoss = v;
                    bestId = instId;
                }
            }

            if (bestId > 0)
                result[prog] = (bestId, bestLoss);
        }

        return result;
    }

    private SidFontBuildSummary RunReevaluateCore(SidFontBuildOptions options, CancellationToken ct)
    {
        string outPath = options.OutputPath;
        if (!File.Exists(outPath))
            throw new FileNotFoundException($"SidFont archive not found for re-evaluation: '{outPath}'", outPath);

        string sf2Path = options.Sf2Path;
        var swTotal = Stopwatch.StartNew();
        SidFontFile existing = SidFontArchive.Load(outPath);

        if (existing.Manifest.SourceSf2 is { FileName: { Length: > 0 } expectedSf2 }
            && !string.Equals(Path.GetFileName(sf2Path), expectedSf2, StringComparison.OrdinalIgnoreCase))
        {
            OnLog?.Invoke($"[sidfont-reeval] Warning: archive was built from '{expectedSf2}', re-evaluating with '{Path.GetFileName(sf2Path)}'.");
        }

        bool is6581 = string.Equals(existing.Manifest.PrimaryChip, "6581", StringComparison.OrdinalIgnoreCase);
        string modelNorm = is6581 ? "6581" : "8580";
        int multispeed = existing.Manifest.Multispeed is 1 or 2 or 4
            ? existing.Manifest.Multispeed
            : (options.Multispeed is 1 or 2 or 4 ? options.Multispeed : 1);
        uint sampleRate = options.SampleRateOverride is { } srOv
            ? Math.Max(8000u, srOv)
            : (existing.Manifest.Engine?.SampleRate is > 0 ? existing.Manifest.Engine.SampleRate : SearchOptionsPresets.Get(options.Effort).SampleRateHint);
        int initialWorkers = Math.Clamp(options.Workers, 1, 64);
        int workers = options.DynamicWorkers
            ? Math.Clamp(options.MaxDynamicWorkers, initialWorkers, 64)
            : initialWorkers;
        SetTargetWorkerLimit(initialWorkers);
        uint dspVersion = NativeDsp.chipforge_dsp_version();
        string oldLossVer = existing.Manifest.Engine?.LossVersion ?? "unknown";
        SidFontCoverageInfo oldCov = existing.Manifest.Coverage ?? SidFontArchive.ComputeCoverage(existing.Bank.Entries);

        var entryMap = new Dictionary<string, SidFontEntry>(StringComparer.Ordinal);
        foreach (var entry in existing.Bank.Entries)
            entryMap[entry.Id] = entry;
        var visuals = existing.Visuals.Select(v => v.Clone()).ToList();

        HashSet<int>? progFilter = options.Programs is not null
            ? [.. options.Programs.Where(p => p is >= 0 and <= 127)]
            : null;
        HashSet<int>? drumFilter = options.Drums is not null
            ? [.. options.Drums.Where(n => n >= SidFontGmCatalog.MinPercNote && n <= SidFontGmCatalog.MaxPercNote)]
            : null;

        bool includeMelodic = progFilter is not null ? progFilter.Count > 0 : options.IncludeMelodic;
        bool includeDrums = drumFilter is not null
            ? drumFilter.Count > 0
            : (options.IncludeDrums || (options.Programs is null && options.Drums is null && options.IncludeMelodic));

        HashSet<string>? regFilter = !ReferenceEquals(options.Registers, SidFontBuildOptions.DefaultRegisters) && options.Registers is { Count: > 0 }
            ? new HashSet<string>(NormalizeList(options.Registers, RegisterSpecs.Keys, "Registers", SidFontBuildOptions.DefaultRegisters), StringComparer.OrdinalIgnoreCase)
            : null;
        HashSet<string>? durFilter = !ReferenceEquals(options.Durations, SidFontBuildOptions.DefaultDurations) && options.Durations is { Count: > 0 }
            ? new HashSet<string>(SidFontDurationSpecs.Parse(string.Join(",", options.Durations)), StringComparer.OrdinalIgnoreCase)
            : null;
        HashSet<string>? velFilter = !ReferenceEquals(options.Velocities, SidFontBuildOptions.DefaultVelocities) && options.Velocities is { Count: > 0 }
            ? new HashSet<string>(NormalizeVelocities(options.Velocities), StringComparer.OrdinalIgnoreCase)
            : null;

        var planSlots = new List<SidFontClusterSlot>();
        var reevalWork = new List<ReevalWorkItem>();
        var pendingPerEntry = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var neighborCache = new ConcurrentDictionary<string, List<(float[] Sig, NativeSidGenome Genome, NativeFilterSpec Filter, float Loss)>>(StringComparer.Ordinal);

        foreach (var entry in existing.Bank.Entries)
        {
            if (entry.GmProgram is int prog)
            {
                if (!includeMelodic || (progFilter is not null && !progFilter.Contains(prog)))
                    continue;

                foreach (var cell in entry.Cells)
                {
                    if (cell.Tiers.Count == 0)
                        continue;
                    if (!RegisterSpecs.ContainsKey(cell.Register) || !SidFontDurationSpecs.Specs.ContainsKey(cell.Duration))
                        continue;
                    if (regFilter is not null && !regFilter.Contains(cell.Register))
                        continue;
                    if (durFilter is not null && !durFilter.Contains(cell.Duration))
                        continue;
                    if (velFilter is not null && !velFilter.Contains(cell.VelocityBand))
                        continue;

                    string cellKey = SidFontCellKey.Format(cell.Register, cell.Duration, cell.VelocityBand, cell.Articulation);
                    float oldBest = cell.Tiers.Min(t => t.Loss);
                    int slotIdx = planSlots.Count;
                    planSlots.Add(new SidFontClusterSlot(
                        slotIdx, entry.Id, entry.Name, false, entry.Category, cellKey,
                        SidFontClusterState.Queued, oldBest, null, cell.TotalRestarts));
                    reevalWork.Add(new ReevalWorkItem(slotIdx, entry.Id, entry.Name, IsDrum: false, prog, cellKey, cell));
                    pendingPerEntry.AddOrUpdate(entry.Id, 1, (_, cur) => cur + 1);
                }
            }
            else if (entry.GmPercNote is int percNote)
            {
                if (!includeDrums || (drumFilter is not null && !drumFilter.Contains(percNote)))
                    continue;

                foreach (var cell in entry.Cells)
                {
                    if (cell.Tiers.Count == 0)
                        continue;

                    string cellKey = SidFontCellKey.Format(cell.Register, cell.Duration, cell.VelocityBand, cell.Articulation);
                    float oldBest = cell.Tiers.Min(t => t.Loss);
                    int slotIdx = planSlots.Count;
                    planSlots.Add(new SidFontClusterSlot(
                        slotIdx, entry.Id, entry.Name, true, SidFontCategories.Drums, cellKey,
                        SidFontClusterState.Queued, oldBest, null, cell.TotalRestarts));
                    reevalWork.Add(new ReevalWorkItem(slotIdx, entry.Id, entry.Name, IsDrum: true, percNote, cellKey, cell));
                    pendingPerEntry.AddOrUpdate(entry.Id, 1, (_, cur) => cur + 1);
                }
            }
        }

        // Longest-Processing-Time-first (LPT) scheduling: run heavy multi-voice/sustained cells first
        // so they execute in parallel instead of stalling at the end of a block.
        reevalWork.Sort((a, b) =>
        {
            static int Cost(ReevalWorkItem w)
            {
                int durW = w.Cell.Duration switch
                {
                    "sustained" => 4,
                    "long" => 2,
                    _ => 1,
                };
                int voicesSum = 0;
                foreach (var t in w.Cell.Tiers)
                    voicesSum += Math.Max(1, t.Voices);
                return durW * voicesSum;
            }
            return Cost(b).CompareTo(Cost(a));
        });

        SidFontEngineInfo updatedEngine = existing.Manifest.Engine is { } exEng
            ? exEng with
            {
                DspVersion = (int)dspVersion,
                LossVersion = CurrentLossVersion,
                SampleRate = sampleRate,
                AaDecimation = true,
            }
            : new SidFontEngineInfo
            {
                DspVersion = (int)dspVersion,
                LossVersion = CurrentLossVersion,
                Effort = options.Effort.ToString().ToLowerInvariant(),
                SampleRate = sampleRate,
                AaDecimation = true,
            };

        SidFontFile BuildReevalSnapshot()
        {
            var sortedEntries = entryMap.Values
                .OrderBy(e => e.GmProgram ?? (e.GmPercNote.HasValue ? 1000 + e.GmPercNote.Value : 2000))
                .ThenBy(e => e.Id, StringComparer.Ordinal)
                .ToList();

            var manifest = existing.Manifest with
            {
                UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                Multispeed = multispeed,
                PrimaryChip = modelNorm,
                Engine = updatedEngine,
                Coverage = SidFontArchive.ComputeCoverage(sortedEntries),
            };
            return new SidFontFile
            {
                Manifest = manifest,
                Bank = new SidFontBank { Entries = sortedEntries },
                Visuals = visuals.Select(v => v.Clone()).ToList(),
            };
        }

        OnPlanReady?.Invoke(planSlots);
        OnLog?.Invoke($"[sidfont-reeval] Out={outPath} | Chip={modelNorm} {multispeed}x | Rate={sampleRate}Hz | Loss={oldLossVer}->{CurrentLossVersion} | Cells={reevalWork.Count} | Workers={workers}");

        if (reevalWork.Count > 0)
        {
            var first = reevalWork[0];
            if (first.IsDrum)
                _ = RenderSf2Probe(sf2Path, [0], first.ProgramOrNote, 0.14f, 0.32f, sampleRate, isPerc: true);
            else if (RegisterSpecs.TryGetValue(first.Cell.Register, out var rSpec)
                     && SidFontDurationSpecs.Specs.TryGetValue(first.Cell.Duration, out var dSpec))
                _ = RenderSf2Probe(sf2Path, [first.ProgramOrNote], rSpec.Pitches[0], dSpec.GateSec, dSpec.GateSec + 0.25f, sampleRate, isPerc: false);
        }

        var tracker = new SidFontProgressTracker(reevalWork.Count, workers);

        var progressFileSync = new Lock();
        void EmitProgress(SidFontProgressSnapshot snap)
        {
            if (!string.IsNullOrWhiteSpace(options.ProgressJsonPath))
            {
                lock (progressFileSync)
                    WriteJsonAtomic(options.ProgressJsonPath, snap);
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
        using var reevalCheckpointWriter = new AsyncCheckpointWriter(outPath, () =>
        {
            lock (sync)
                return BuildReevalSnapshot();
        });
        int evaluatedCount = 0;
        int stoppedByTimeLimit = 0;
        bool cancelled = false;

        try
        {
            if (reevalWork.Count > 0)
            {
                var reevalQueue = new ConcurrentQueue<ReevalWorkItem>(reevalWork);
                int reevalWorkerCount = Math.Min(workers, reevalWork.Count);
                var reevalTasks = new Task[reevalWorkerCount];
                for (int rw = 0; rw < reevalWorkerCount; rw++)
                {
                    int workerId = rw;
                    reevalTasks[rw] = Task.Run(() =>
                    {
                        while (!ct.IsCancellationRequested && Volatile.Read(ref stoppedByTimeLimit) == 0)
                        {
                            if (reevalQueue.IsEmpty)
                            {
                                lock (_dynamicWorkerLock) Monitor.PulseAll(_dynamicWorkerLock);
                                return;
                            }
                            if (options.DynamicWorkers)
                                WaitForDynamicWorkerGate(workerId, ct, () => !reevalQueue.IsEmpty);
                            if (ct.IsCancellationRequested || Volatile.Read(ref stoppedByTimeLimit) != 0)
                                return;

                            _pauseGate.Wait(ct);
                            ct.ThrowIfCancellationRequested();

                            if (options.LimitMinutes > 0.0 && swTotal.Elapsed.TotalMinutes >= options.LimitMinutes)
                            {
                                Interlocked.Exchange(ref stoppedByTimeLimit, 1);
                                return;
                            }

                            if (!reevalQueue.TryDequeue(out var item))
                            {
                                lock (_dynamicWorkerLock) Monitor.PulseAll(_dynamicWorkerLock);
                                return;
                            }

                            string label = item.IsDrum
                                ? $"PERC{item.ProgramOrNote:D2}"
                                : $"GM{item.ProgramOrNote:D3}[{item.Cell.Register}/{item.Cell.Duration}/{item.Cell.VelocityBand}/{item.Cell.Articulation}]";
                            try
                            {
                        NativeDsp.chipforge_set_worker_slot(workerId);
                        OnCellStarted?.Invoke(item.SlotIndex, workerId, item.EntryId, item.CellKey);
                        tracker.UpdateWorker(workerId, label, SidFontBuildStage.Sf2Probe);

                        float oldBestLoss = item.Cell.Tiers.Min(t => t.Loss);
                        var updatedTiers = new List<SidFontTier>(item.Cell.Tiers.Count);
                        SidFontVisualRecord? cellRefVisual = null;

                        if (item.IsDrum)
                        {
                            float[] wav = RenderSf2Probe(sf2Path, [0], item.ProgramOrNote, 0.14f, 0.32f, sampleRate, isPerc: true);
                            var sample = new NativeNoteSample { MidiPitch = item.ProgramOrNote, GateSec = 0.14f, VelocityDyn = 1.0f };
                            cellRefVisual = SidFontVisuals.ComputeVisualRecord(wav, (int)sampleRate);
                            tracker.UpdateWorker(workerId, label, SidFontBuildStage.DrumOptimize, oldBestLoss);

                            int nDrumTiers = item.Cell.Tiers.Count;
                            for (int ti = 0; ti < nDrumTiers; ti++)
                            {
                                var tier = item.Cell.Tiers[ti];
                                if (tier.Layers.Count == 0)
                                {
                                    updatedTiers.Add(tier);
                                    continue;
                                }

                                s_managedSubProgress[workerId] = new SidFontWorkerSubProgress(
                                    tier.Kind,
                                    (byte)Math.Clamp((ti + 1) * 100 / Math.Max(1, nDrumTiers), 0, 100),
                                    ti + 1,
                                    nDrumTiers,
                                    oldBestLoss);
                                tracker.UpdateWorker(workerId, label, SidFontBuildStage.DrumOptimize, oldBestLoss);
                                EmitProgress(tracker.GetSnapshot());
                                float evalLoss = EvalDrumTierLossEx(
                                    wav, in sample, tier, sampleRate, is6581, multispeed, enableAaDecimation: 1);
                                float finalLoss = float.IsFinite(evalLoss) && evalLoss >= 0f ? evalLoss : tier.Loss;
                                float[] tierMonoWav = RenderTierMonoForLoudness(
                                    tier, item.ProgramOrNote, 0.14f, 1.0f, multispeed, sampleRate, is6581, aaDecimation: true);
                                float gainDb = SidFontVisuals.ComputeGainDb(wav, tierMonoWav);
                                var sidVis = SidFontVisuals.ComputeVisualRecord(tierMonoWav, (int)sampleRate);
                                var metrics = SidFontVisuals.ComputeSpectrogramMetrics(cellRefVisual, sidVis);
                                updatedTiers.Add(tier with
                                {
                                    Loss = finalLoss,
                                    LoudnessDb = gainDb,
                                    SpecDeltaDb = (float)Math.Round(metrics.SpecDeltaDb, 2, MidpointRounding.AwayFromZero),
                                    SpecCorr2D = (float)Math.Round(metrics.SpecCorr2D, 4, MidpointRounding.AwayFromZero),
                                });
                            }
                        }
                        else
                        {
                            int[] pitches = RegisterSpecs[item.Cell.Register].Pitches;
                            float gateSec = SidFontDurationSpecs.Specs[item.Cell.Duration].GateSec;
                            float totalSec = gateSec + 0.25f;
                            var (midiVel, velDyn) = ParseVelocityBandOrDefault(item.Cell.VelocityBand);

                            var samples = new NativeNoteSample[pitches.Length];
                            var refs = new float[pitches.Length][];
                            for (int k = 0; k < pitches.Length; k++)
                            {
                                samples[k] = new NativeNoteSample
                                {
                                    MidiPitch = pitches[k],
                                    GateSec = gateSec,
                                    VelocityDyn = velDyn,
                                };
                                refs[k] = RenderSf2Probe(sf2Path, [item.ProgramOrNote], pitches[k], gateSec, totalSec, sampleRate, isPerc: false, midiVel);
                            }

                            int centerIdx = pitches.Length / 2;
                            cellRefVisual = SidFontVisuals.ComputeVisualRecord(refs[centerIdx], (int)sampleRate);
                            tracker.UpdateWorker(workerId, label, SidFontBuildStage.FilterGrid, oldBestLoss);

                            int nMelTiers = item.Cell.Tiers.Count;
                            for (int ti = 0; ti < nMelTiers; ti++)
                            {
                                var tier = item.Cell.Tiers[ti];
                                if (tier.Layers.Count == 0)
                                {
                                    updatedTiers.Add(tier);
                                    continue;
                                }

                                s_managedSubProgress[workerId] = new SidFontWorkerSubProgress(
                                    tier.Kind,
                                    (byte)Math.Clamp((ti + 1) * 100 / Math.Max(1, nMelTiers), 0, 100),
                                    ti + 1,
                                    nMelTiers,
                                    oldBestLoss);
                                tracker.UpdateWorker(workerId, label, SidFontBuildStage.FilterGrid, oldBestLoss);
                                EmitProgress(tracker.GetSnapshot());
                                int voicesMode = ResolveTierVoicesMode(tier.Kind);
                                float evalLoss = EvalMelodicTierLossEx(
                                    refs, samples, tier, sampleRate, is6581, multispeed, voicesMode,
                                    enableAaDecimation: 1, enableOnsetAlign: 1);
                                float finalLoss = float.IsFinite(evalLoss) && evalLoss >= 0f ? evalLoss : tier.Loss;
                                float[] tierMonoWav = RenderTierMonoForLoudness(
                                    tier, pitches[centerIdx], gateSec, velDyn, multispeed, sampleRate, is6581, aaDecimation: true);
                                float gainDb = SidFontVisuals.ComputeGainDb(refs[centerIdx], tierMonoWav);
                                var sidVis = SidFontVisuals.ComputeVisualRecord(tierMonoWav, (int)sampleRate);
                                var metrics = SidFontVisuals.ComputeSpectrogramMetrics(cellRefVisual, sidVis);
                                updatedTiers.Add(tier with
                                {
                                    Loss = finalLoss,
                                    LoudnessDb = gainDb,
                                    SpecDeltaDb = (float)Math.Round(metrics.SpecDeltaDb, 2, MidpointRounding.AwayFromZero),
                                    SpecCorr2D = (float)Math.Round(metrics.SpecCorr2D, 4, MidpointRounding.AwayFromZero),
                                });
                            }
                        }

                        s_managedSubProgress.TryRemove(workerId, out _);
                        List<SidFontTier> prunedTiers = SidFontArchive.ParetoPruneTiers(updatedTiers);
                        SidFontTier bestTier = prunedTiers.OrderBy(t => t.Loss).First();
                        float newBestLoss = bestTier.Loss;
                        float cellLoudnessDb = bestTier.LoudnessDb ?? item.Cell.LoudnessDb;
                        bool lossWorsened = newBestLoss > oldBestLoss + 0.01f;
                        SidFontCell updatedCell = item.Cell with
                        {
                            LoudnessDb = cellLoudnessDb,
                            TotalRestarts = lossWorsened ? 0 : item.Cell.TotalRestarts,
                            Tiers = prunedTiers,
                        };

                        string entryNameSnap;
                        float entryBestLossSnap = newBestLoss;
                        int entryCellsCountSnap;
                        bool entryDone;

                        lock (sync)
                        {
                            if (cellRefVisual is not null && item.Cell.VisualId is int vi && vi >= 0 && vi < visuals.Count)
                                visuals[vi] = cellRefVisual;

                            SidFontEntry entry = entryMap[item.EntryId];
                            var updatedCells = new List<SidFontCell>(entry.Cells.Count);
                            bool replaced = false;
                            foreach (var c in entry.Cells)
                            {
                                if (!replaced && (ReferenceEquals(c, item.Cell)
                                    || (string.Equals(c.Register, item.Cell.Register, StringComparison.OrdinalIgnoreCase)
                                        && string.Equals(c.Duration, item.Cell.Duration, StringComparison.OrdinalIgnoreCase)
                                        && string.Equals(c.VelocityBand, item.Cell.VelocityBand, StringComparison.OrdinalIgnoreCase)
                                        && string.Equals(c.Articulation, item.Cell.Articulation, StringComparison.OrdinalIgnoreCase))))
                                {
                                    updatedCells.Add(updatedCell);
                                    replaced = true;
                                }
                                else
                                {
                                    updatedCells.Add(c);
                                }
                            }
                            if (!replaced)
                                updatedCells.Add(updatedCell);

                            entry = entry with
                            {
                                Cells = updatedCells,
                                UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                            };
                            entryMap[item.EntryId] = entry;
                            evaluatedCount++;
                            entryNameSnap = entry.Name;
                            entryCellsCountSnap = entry.Cells.Count;
                            entryBestLossSnap = entry.Cells
                                .Where(c => c.Tiers.Count > 0)
                                .Select(c => c.Tiers.Min(t => t.Loss))
                                .DefaultIfEmpty(newBestLoss)
                                .Min();
                            entryDone = pendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
                        }

                        if (entryDone)
                        {
                            if (!item.IsDrum)
                            {
                                SidFontEntry? snapEntry;
                                lock (sync)
                                {
                                    entryMap.TryGetValue(item.EntryId, out snapEntry);
                                }
                                if (snapEntry is not null)
                                {
                                    SidFontEntry? aliasUpdated = FinalizeEntryAliasesCore(
                                        snapEntry, sf2Path, sampleRate, is6581, multispeed,
                                        ensureCompanionLegato: options.Legato,
                                        forceReevalAliases: true,
                                        useExtendedEval: true);
                                    if (aliasUpdated is not null)
                                    {
                                        lock (sync)
                                        {
                                            entryMap[item.EntryId] = aliasUpdated;
                                        }
                                    }
                                }
                            }

                            lock (sync)
                            {
                                if (entryMap.TryGetValue(item.EntryId, out var finalEntry))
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
                                reevalCheckpointWriter.RequestSave();
                            }
                        }

                        var snap = tracker.MarkCompleted(workerId, label, newBestLoss);
                        EmitProgress(snap);
                        string tierKinds = string.Join(",", prunedTiers.Select(t => t.Kind));
                        string deltaStr = string.Create(CultureInfo.InvariantCulture, $"{newBestLoss - oldBestLoss:+0.0000;-0.0000;0.0000}");
                        OnLog?.Invoke(FormatCompletedLine(snap, $"{label} ({item.EntryName}) [old={oldBestLoss:F4}, d={deltaStr}]", newBestLoss, tierKinds));

                        SidFontClusterState reevalState = newBestLoss < oldBestLoss - 0.01f
                            ? SidFontClusterState.Improved
                            : (newBestLoss > oldBestLoss + 0.01f ? SidFontClusterState.Worsened : SidFontClusterState.Done);
                        OnCellCompleted?.Invoke(
                            item.SlotIndex, workerId, item.EntryId, item.CellKey,
                            reevalState, newBestLoss, null, reevalState == SidFontClusterState.Improved, item.Cell.TotalRestarts);
                        if (entryDone)
                            OnInstrumentCompleted?.Invoke(item.EntryId, entryNameSnap, entryBestLossSnap, entryCellsCountSnap, outPath);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        OnLog?.Invoke($"[sidfont-reeval] Error on {label}: {ex.Message}");
                        OnCellCompleted?.Invoke(
                            item.SlotIndex, workerId, item.EntryId, item.CellKey,
                            SidFontClusterState.Failed, null, ex.Message, false, item.Cell.TotalRestarts);
                        throw;
                    }
                            finally
                            {
                                NativeDsp.chipforge_set_worker_slot(-1);
                            }
                        }
                    }, ct);
                }
                Task.WaitAll(reevalTasks, ct);
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            OnLog?.Invoke("[sidfont-reeval] Re-evaluation cancelled cleanly; latest checkpoint preserved.");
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

        reevalCheckpointWriter.FlushAndStop();
        EmitProgress(tracker.GetSnapshot());

        SidFontFile finalFile = BuildReevalSnapshot();
        if (!cancelled || evaluatedCount > 0)
            SidFontArchive.Save(outPath, finalFile);

        SidFontCoverageInfo? newCov = finalFile.Manifest.Coverage;
        swTotal.Stop();
        OnLog?.Invoke(string.Format(CultureInfo.InvariantCulture,
            "[sidfont-reeval] Done in {0:F2}s: cells={1}, entries={2}, median1v={3}->{4}, medianBest={5}->{6} -> {7}",
            swTotal.Elapsed.TotalSeconds,
            evaluatedCount,
            entryMap.Count,
            oldCov.MedianLoss1v?.ToString("F4", CultureInfo.InvariantCulture) ?? "n/a",
            newCov?.MedianLoss1v?.ToString("F4", CultureInfo.InvariantCulture) ?? "n/a",
            oldCov.MedianLossBest?.ToString("F4", CultureInfo.InvariantCulture) ?? "n/a",
            newCov?.MedianLossBest?.ToString("F4", CultureInfo.InvariantCulture) ?? "n/a",
            outPath));

        return new SidFontBuildSummary(
            OutputPath: outPath,
            ComputedCells: evaluatedCount,
            SkippedCells: 0,
            TotalEntries: entryMap.Count,
            VisualCount: visuals.Count,
            ElapsedSec: swTotal.Elapsed.TotalSeconds,
            StoppedByTimeLimit: stoppedByTimeLimit != 0,
            Cancelled: cancelled);
    }

    private static SidFontEntry? FinalizeEntryAliasesCore(
        SidFontEntry snap,
        string sf2Path,
        uint sampleRate,
        bool is6581,
        int multispeed,
        bool ensureCompanionLegato,
        bool forceReevalAliases,
        bool useExtendedEval)
    {
        if (snap.GmProgram is not int prog)
            return null;

        SidFontEntry working = ensureCompanionLegato
            ? EnsureCompanionPercussiveLegatoAliases(snap)
            : snap;
        bool changed = !ReferenceEquals(working, snap);

        var probeCache = new Dictionary<(string Reg, string Dur, string Vel), float[]>();
        if (working.Aliases is { Count: > 0 })
        {
            Dictionary<string, SidFontCellAlias>? updatedAliases = null;

            foreach (var (aliasKey, alias) in working.Aliases)
            {
                if (!forceReevalAliases && alias.EvalLoss.HasValue)
                    continue;
                if (!SidFontCellKey.TryParse(aliasKey, out string aReg, out string aDur, out string aVel, out _))
                    continue;
                if (!RegisterSpecs.TryGetValue(aReg, out var regSpec)
                    || !SidFontDurationSpecs.Specs.TryGetValue(aDur, out var durSpec))
                    continue;

                byte aliasMidiVel;
                float aliasVelDyn;
                try
                {
                    aliasMidiVel = (byte)VelocityBandToMidi(aVel);
                    aliasVelDyn = VelocityBandToDyn(aVel);
                }
                catch (ArgumentException)
                {
                    continue;
                }

                SidFontCell? targetCell = ResolveAliasTargetCell(working, alias.Target, maxHops: 4);
                if (targetCell is null)
                    continue;

                SidFontTier? targetTier = targetCell.Tiers
                    .Where(t => t.Voices == 1 && t.Layers.Count > 0)
                    .OrderBy(t => t.Loss)
                    .FirstOrDefault()
                    ?? targetCell.Tiers
                        .Where(t => t.Layers.Count > 0)
                        .OrderBy(t => t.Loss)
                        .FirstOrDefault();
                if (targetTier is null)
                    continue;

                int centerPitch = regSpec.Pitches[regSpec.Pitches.Length / 2];
                var cacheKey = (aReg.ToLowerInvariant(), aDur.ToLowerInvariant(), aVel.ToLowerInvariant());
                if (!probeCache.TryGetValue(cacheKey, out float[]? probe))
                {
                    probe = RenderSf2Probe(
                        sf2Path, [prog], centerPitch, durSpec.GateSec, durSpec.GateSec + 0.25f,
                        sampleRate, isPerc: false, aliasMidiVel);
                    probeCache[cacheKey] = probe;
                }

                var aliasSample = new NativeNoteSample
                {
                    MidiPitch = centerPitch,
                    GateSec = durSpec.GateSec,
                    VelocityDyn = aliasVelDyn,
                };
                float rawEval;
                if (useExtendedEval)
                {
                    rawEval = EvalMelodicTierLossEx(
                        [probe], [aliasSample], targetTier,
                        sampleRate, is6581, multispeed, ResolveTierVoicesMode(targetTier.Kind),
                        enableAaDecimation: 1, enableOnsetAlign: 1);
                }
                else
                {
                    NativeSidGenome targetG = targetTier.Layers[0].ResolveGenome();
                    NativeFilterSpec targetF = targetTier.Layers[0].ResolveFilter();
                    rawEval = EvalGenomeLoss(
                        [probe], [aliasSample], in targetG, in targetF,
                        sampleRate, is6581, multispeed, Math.Max(1, targetTier.Voices));
                }

                if (float.IsFinite(rawEval) && rawEval >= 0f)
                {
                    float targetBestLoss = targetCell.Tiers.Min(t => t.Loss);
                    updatedAliases ??= new Dictionary<string, SidFontCellAlias>(working.Aliases, StringComparer.OrdinalIgnoreCase);
                    updatedAliases[aliasKey] = alias with
                    {
                        EvalLoss = rawEval,
                        DeltaLoss = rawEval - targetBestLoss,
                    };
                }
            }

            if (updatedAliases is not null)
            {
                working = working with { Aliases = updatedAliases };
                changed = true;
            }
        }

        if (working.Cells.Count >= 1 && (forceReevalAliases || working.Cells.Any(c => c.Tiers.Any(t => t.Layers.Count > 0 && t.CrossEvalMatrix is null))))
        {
            var matrixUpdated = ComputeCrossEvalMatrixCore(working, prog, sf2Path, sampleRate, is6581, multispeed, probeCache, forceRecompute: forceReevalAliases);
            if (matrixUpdated is not null)
            {
                working = matrixUpdated;
                changed = true;
            }
        }

        if (!changed)
            return null;

        return working with
        {
            UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        };
    }

    private sealed record CrossEvalTarget(
        string RetrigKey,
        string LegatoKey,
        NativeNoteSample[] Samples,
        float[][] Refs);

    private static List<CrossEvalTarget> BuildCrossEvalTargets(
        int prog,
        string sf2Path,
        uint sampleRate,
        Dictionary<(string Reg, string Dur, string Vel), float[]>? sharedProbeCache)
    {
        var baseTargets = new List<CrossEvalTarget>(27);
        foreach (string reg in new[] { "low", "mid", "high" })
        {
            if (!RegisterSpecs.TryGetValue(reg, out var regSpec))
                continue;
            foreach (string dur in new[] { "short", "long", "sustained" })
            {
                if (!SidFontDurationSpecs.Specs.TryGetValue(dur, out var durSpec))
                    continue;
                foreach (string vel in new[] { "soft", "mid", "hard" })
                {
                    byte midiVel = (byte)VelocityBandToMidi(vel);
                    float velDyn = VelocityBandToDyn(vel);
                    var samples = new NativeNoteSample[regSpec.Pitches.Length];
                    var refs = new float[regSpec.Pitches.Length][];
                    int centerIdx = regSpec.Pitches.Length / 2;
                    for (int k = 0; k < regSpec.Pitches.Length; k++)
                    {
                        samples[k] = new NativeNoteSample
                        {
                            MidiPitch = regSpec.Pitches[k],
                            GateSec = durSpec.GateSec,
                            VelocityDyn = velDyn,
                        };
                        var pk = (reg, dur, vel);
                        if (k == centerIdx && sharedProbeCache is not null && sharedProbeCache.TryGetValue(pk, out float[]? cachedProbe))
                        {
                            refs[k] = cachedProbe;
                        }
                        else
                        {
                            refs[k] = RenderSf2Probe(
                                sf2Path, [prog], regSpec.Pitches[k], durSpec.GateSec, durSpec.GateSec + 0.25f,
                                sampleRate, isPerc: false, midiVel);
                            if (k == centerIdx && sharedProbeCache is not null)
                                sharedProbeCache[pk] = refs[k];
                        }
                    }
                    baseTargets.Add(new CrossEvalTarget(
                        SidFontCellKey.Format(reg, dur, vel, "retrigger"),
                        SidFontCellKey.Format(reg, dur, vel, "legato"),
                        samples,
                        refs));
                }
            }
        }
        return baseTargets;
    }

    private static Dictionary<string, float> ComputeTierCrossEvalMatrix(
        SidFontTier tier,
        string srcKey,
        IReadOnlyList<CrossEvalTarget> baseTargets,
        uint sampleRate,
        bool is6581,
        int multispeed)
    {
        var tierRow = new Dictionary<string, float>(54, StringComparer.OrdinalIgnoreCase);
        int vMode = ResolveTierVoicesMode(tier.Kind);
        foreach (var dst in baseTargets)
        {
            float crossLoss = EvalMelodicTierLossEx(
                dst.Refs, dst.Samples, tier, sampleRate, is6581, multispeed, vMode,
                enableAaDecimation: 1, enableOnsetAlign: 1);
            if (float.IsFinite(crossLoss) && crossLoss >= 0f)
            {
                tierRow[dst.RetrigKey] = crossLoss;
                tierRow[dst.LegatoKey] = crossLoss;
            }
        }
        tierRow[srcKey] = tier.Loss;
        return tierRow;
    }

    private static SidFontEntry? ComputeCrossEvalMatrixCore(
        SidFontEntry entry,
        int prog,
        string sf2Path,
        uint sampleRate,
        bool is6581,
        int multispeed,
        Dictionary<(string Reg, string Dur, string Vel), float[]>? sharedProbeCache = null,
        bool forceRecompute = false)
    {
        if (entry.Cells.Count == 0)
            return null;

        // Render SF2 references for all 27 (register x duration x velocity) combinations
        // so every tier gets a complete 54-cell CrossEvalMatrix (retrigger + legato share the same SF2 reference).
        var baseTargets = BuildCrossEvalTargets(prog, sf2Path, sampleRate, sharedProbeCache);
        if (baseTargets.Count == 0)
            return null;

        var entryMatrix = new Dictionary<string, Dictionary<string, float>>(StringComparer.OrdinalIgnoreCase);
        var updatedCells = new List<SidFontCell>(entry.Cells.Count);
        foreach (var cell in entry.Cells)
        {
            string srcKey = SidFontCellKey.Format(cell.Register, cell.Duration, cell.VelocityBand, cell.Articulation);
            if (cell.Tiers.Count == 0)
            {
                updatedCells.Add(cell);
                continue;
            }

            var updatedTiers = new List<SidFontTier>(cell.Tiers.Count);
            Dictionary<string, float>? bestRow = null;
            float bestTierLoss = float.PositiveInfinity;

            foreach (var tier in cell.Tiers)
            {
                if (tier.Layers.Count == 0)
                {
                    updatedTiers.Add(tier);
                    continue;
                }
                if (!forceRecompute && tier.CrossEvalMatrix is { Count: >= 27 } existingRow)
                {
                    updatedTiers.Add(tier);
                    if (tier.Loss < bestTierLoss)
                    {
                        bestTierLoss = tier.Loss;
                        bestRow = existingRow;
                    }
                    continue;
                }

                var tierRow = ComputeTierCrossEvalMatrix(tier, srcKey, baseTargets, sampleRate, is6581, multispeed);

                if (tierRow.Count > 0)
                {
                    updatedTiers.Add(tier with { CrossEvalMatrix = tierRow });
                    if (tier.Loss < bestTierLoss)
                    {
                        bestTierLoss = tier.Loss;
                        bestRow = tierRow;
                    }
                }
                else
                {
                    updatedTiers.Add(tier);
                }
            }

            if (bestRow is not null)
                entryMatrix[srcKey] = bestRow;

            updatedCells.Add(cell with { Tiers = updatedTiers });
        }

        if (entryMatrix.Count == 0)
            return null;

        return entry with
        {
            Cells = updatedCells,
            CrossEvalMatrix = null,
        };
    }

    private static int ResolveTierVoicesMode(string? tierKind) => tierKind switch
    {
        SidFontTierKinds.SameChip2v => 2,
        SidFontTierKinds.SameChip3v => 3,
        _ => 1,
    };

    private static (int MidiVel, float VelDyn) ParseVelocityBandOrDefault(string? velBand)
    {
        if (string.IsNullOrWhiteSpace(velBand) || string.Equals(velBand.Trim(), "any", StringComparison.OrdinalIgnoreCase))
            return (96, 0.80f);
        try
        {
            return (VelocityBandToMidi(velBand), VelocityBandToDyn(velBand));
        }
        catch (ArgumentException)
        {
            return (96, 0.80f);
        }
    }

    private static unsafe float EvalMelodicTierLossEx(
        IReadOnlyList<float[]> refs,
        NativeNoteSample[] samples,
        SidFontTier tier,
        uint sampleRate,
        bool is6581,
        int multispeed,
        int voicesMode,
        byte enableAaDecimation = 1,
        byte enableOnsetAlign = 1)
    {
        if (tier.Layers.Count == 0 || refs.Count == 0 || refs.Count != samples.Length)
            return float.NaN;

        int n = refs.Count;
        int layerCount = Math.Clamp(tier.Layers.Count, 1, 3);
        var genomes = stackalloc NativeSidGenome[layerCount];
        var filters = stackalloc NativeFilterSpec[layerCount];
        var detunes = stackalloc float[layerCount];
        var layerVols = stackalloc byte[layerCount];

        for (int i = 0; i < layerCount; i++)
        {
            var layer = tier.Layers[i];
            genomes[i] = layer.ResolveGenome();
            filters[i] = layer.ResolveFilter();
            detunes[i] = layer.DetuneCents;
            layerVols[i] = Math.Clamp(layer.LayerVol, (byte)0, (byte)15);
        }

        var handles = new GCHandle[n];
        var ptrs = new float*[n];
        var lens = new nuint[n];
        try
        {
            for (int i = 0; i < n; i++)
            {
                handles[i] = GCHandle.Alloc(refs[i], GCHandleType.Pinned);
                ptrs[i] = (float*)handles[i].AddrOfPinnedObject();
                lens[i] = (nuint)refs[i].Length;
            }

            fixed (float** ppWavs = ptrs)
            fixed (nuint* pLens = lens)
            fixed (NativeNoteSample* pSamples = samples)
            {
                return NativeDsp.chipforge_eval_cross_sid_loss_ex(
                    ppWavs, pLens, pSamples, (nuint)n,
                    genomes, filters, detunes, layerVols, (nuint)layerCount,
                    sampleRate, is6581 ? (byte)1 : (byte)0, multispeed,
                    voicesMode, brightness: 0f,
                    enableAaDecimation: enableAaDecimation,
                    enableOnsetAlign: enableOnsetAlign);
            }
        }
        finally
        {
            for (int i = 0; i < n; i++)
            {
                if (handles[i].IsAllocated)
                    handles[i].Free();
            }
        }
    }

    private static unsafe float EvalDrumTierLossEx(
        float[] refWav,
        in NativeNoteSample sample,
        SidFontTier tier,
        uint sampleRate,
        bool is6581,
        int multispeed,
        byte enableAaDecimation = 1)
    {
        if (tier.Layers.Count == 0 || refWav.Length == 0)
            return float.NaN;

        int layerCount = Math.Clamp(tier.Layers.Count, 1, 3);
        var genomes = stackalloc NativeSidGenome[layerCount];
        var filters = stackalloc NativeFilterSpec[layerCount];
        var detunes = stackalloc float[layerCount];
        var layerVols = stackalloc byte[layerCount];

        for (int i = 0; i < layerCount; i++)
        {
            var layer = tier.Layers[i];
            genomes[i] = layer.ResolveGenome();
            filters[i] = layer.ResolveFilter();
            detunes[i] = layer.DetuneCents;
            layerVols[i] = Math.Clamp(layer.LayerVol, (byte)0, (byte)15);
        }

        fixed (float* pWav = refWav)
        {
            return NativeDsp.chipforge_eval_drum_loss_ex(
                pWav, (nuint)refWav.Length, in sample,
                genomes, filters, detunes, layerVols, (nuint)layerCount,
                sampleRate, is6581 ? (byte)1 : (byte)0, multispeed,
                enableAaDecimation: enableAaDecimation);
        }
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
        SidFontCellAlias? ExistingAlias = null);

    private sealed record DrumWorkItem(
        int SlotIndex,
        int Note,
        string EntryId,
        string EntryName,
        string CellKey,
        ulong BaseSeed,
        SidFontCell? ExistingCell = null,
        float DeviationDelta = 0f);

    private static float[] ComputeFastSpectrumSig(float[] wav)
    {
        const int nBands = 12;
        var sig = new float[nBands];
        if (wav.Length < 64)
            return sig;
        int start = wav.Length / 4;
        int len = Math.Min(1024, wav.Length - start);
        if (len < 64)
        {
            start = 0;
            len = wav.Length;
        }
        // Simple octave-spaced Goertzel energy signature (no FFT dependency)
        for (int b = 0; b < nBands; b++)
        {
            double fNorm = 0.002 * Math.Pow(1.65, b);
            if (fNorm >= 0.45) break;
            double omega = 2.0 * Math.PI * fNorm;
            double coeff = 2.0 * Math.Cos(omega);
            double s0 = 0.0, s1 = 0.0, s2 = 0.0;
            for (int i = 0; i < len; i++)
            {
                s0 = wav[start + i] + coeff * s1 - s2;
                s2 = s1;
                s1 = s0;
            }
            double pwr = Math.Max(0.0, s1 * s1 + s2 * s2 - coeff * s1 * s2);
            sig[b] = (float)Math.Log(1.0 + Math.Sqrt(pwr));
        }
        return sig;
    }

    private static float CosineSim(float[] a, float[] b)
    {
        double dot = 0.0, na = 0.0, nb = 0.0;
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        double denom = Math.Sqrt(na * nb);
        return denom > 1e-9 ? (float)(dot / denom) : 0f;
    }

    /// <summary>
    /// Creates a cached target-multispeed loss evaluator for <see cref="SidFontCascadeSync.SyncFromLowerMultispeed"/>
    /// using an SF2 reference bank so imported/rescaled tiers are scored accurately at <paramref name="targetMultispeed"/>.
    /// </summary>
    public static Func<SidFontEntry, SidFontCell, SidFontTier, (float Loss, SidFontLossBreakdown? Breakdown)?> CreateCascadeReevaluator(
        string sf2Path,
        string chip,
        int targetMultispeed,
        uint sampleRate = 48000)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sf2Path);
        if (!File.Exists(sf2Path))
            throw new FileNotFoundException($"SoundFont not found: '{sf2Path}'", sf2Path);

        bool is6581 = string.Equals(chip, "6581", StringComparison.OrdinalIgnoreCase);
        var drumCache = new Dictionary<string, (float[] Wav, NativeNoteSample Sample)>(StringComparer.Ordinal);
        var melodicCache = new Dictionary<string, (float[][] Refs, NativeNoteSample[] Samples)>(StringComparer.Ordinal);

        return (entry, cell, tier) =>
        {
            if (tier.Layers.Count == 0)
                return null;

            string cacheKey = $"{entry.Id}|{SidFontCellKey.Format(cell.Register, cell.Duration, cell.VelocityBand, cell.Articulation)}";

            if (entry.GmPercNote is int percNote)
            {
                if (!drumCache.TryGetValue(cacheKey, out var cached))
                {
                    float[] wav = RenderSf2Probe(sf2Path, [0], percNote, 0.14f, 0.32f, sampleRate, isPerc: true);
                    var sample = new NativeNoteSample { MidiPitch = percNote, GateSec = 0.14f, VelocityDyn = 1.0f };
                    cached = (wav, sample);
                    drumCache[cacheKey] = cached;
                }

                float loss = EvalDrumTierLossEx(
                    cached.Wav, in cached.Sample, tier, sampleRate, is6581, targetMultispeed, enableAaDecimation: 1);
                return float.IsFinite(loss) && loss >= 0f ? (loss, null) : null;
            }

            if (entry.GmProgram is int prog
                && RegisterSpecs.TryGetValue(cell.Register, out var regSpec)
                && SidFontDurationSpecs.Specs.TryGetValue(cell.Duration, out var durSpec))
            {
                if (!melodicCache.TryGetValue(cacheKey, out var cached))
                {
                    int[] pitches = regSpec.Pitches;
                    float gateSec = durSpec.GateSec;
                    float totalSec = gateSec + 0.25f;
                    var (midiVel, velDyn) = ParseVelocityBandOrDefault(cell.VelocityBand);

                    var samples = new NativeNoteSample[pitches.Length];
                    var refs = new float[pitches.Length][];
                    for (int k = 0; k < pitches.Length; k++)
                    {
                        samples[k] = new NativeNoteSample
                        {
                            MidiPitch = pitches[k],
                            GateSec = gateSec,
                            VelocityDyn = velDyn,
                        };
                        refs[k] = RenderSf2Probe(sf2Path, [prog], pitches[k], gateSec, totalSec, sampleRate, isPerc: false, midiVel);
                    }
                    cached = (refs, samples);
                    melodicCache[cacheKey] = cached;
                }

                int voicesMode = ResolveTierVoicesMode(tier.Kind);
                float loss = EvalMelodicTierLossEx(
                    cached.Refs, cached.Samples, tier, sampleRate, is6581, targetMultispeed, voicesMode,
                    enableAaDecimation: 1, enableOnsetAlign: 1);
                return float.IsFinite(loss) && loss >= 0f ? (loss, null) : null;
            }

            return null;
        };
    }

    /// <summary>
    /// Detects a genuine secondary re-attack (&gt; 60 ms) in a drum probe WAV (e.g. Vibraslap, Tambourine, Guiro)
    /// by finding a valley-then-peak in 10 ms RMS frames between 60 ms and 240 ms.
    /// </summary>
    public static (int DelayMs, float Gain)? DetectSecondaryGhostAttack(ReadOnlySpan<float> wav, uint sampleRate)
    {
        if (wav.IsEmpty || sampleRate < 4000)
            return null;

        int hop = Math.Max(1, (int)Math.Round(0.010 * sampleRate)); // 10 ms frames
        int nFrames = wav.Length / hop;
        if (nFrames < 10)
            return null;

        var rms = new float[nFrames];
        for (int f = 0; f < nFrames; f++)
        {
            int start = f * hop;
            int end = Math.Min(wav.Length, start + hop);
            double sumSq = 0.0;
            for (int i = start; i < end; i++)
            {
                double v = wav[i];
                sumSq += v * v;
            }
            rms[f] = (float)Math.Sqrt(sumSq / Math.Max(1, end - start));
        }

        int earlyEnd = Math.Min(nFrames, 5); // 0..50 ms
        int peakIdx = 0;
        float earlyPeak = 0f;
        for (int f = 0; f < earlyEnd; f++)
        {
            if (rms[f] > earlyPeak)
            {
                earlyPeak = rms[f];
                peakIdx = f;
            }
        }
        if (earlyPeak <= 1e-5f)
            return null;

        int searchStart = Math.Max(peakIdx + 2, 6); // >= 60 ms
        int searchEnd = Math.Min(nFrames - 1, 24); // <= 240 ms
        if (searchStart >= searchEnd)
            return null;

        float bestRatio = 0f;
        int bestFrame = -1;
        float preDipMin = rms[peakIdx];
        for (int f = peakIdx + 1; f < searchStart; f++)
            preDipMin = Math.Min(preDipMin, rms[f]);

        for (int f = searchStart; f < searchEnd; f++)
        {
            preDipMin = Math.Min(preDipMin, rms[f - 1]);
            float cur = rms[f];
            if (cur >= rms[f - 1] && cur >= rms[f + 1]
                && cur >= 0.25f * earlyPeak
                && cur >= 1.35f * Math.Max(preDipMin, 1e-6f))
            {
                float ratio = cur / earlyPeak;
                if (ratio > bestRatio)
                {
                    bestRatio = ratio;
                    bestFrame = f;
                }
            }
        }

        if (bestFrame < 0)
            return null;

        int delayMs = bestFrame * 10;
        float gain = Math.Clamp(bestRatio, 0.25f, 0.85f);
        return (delayMs, gain);
    }

    private static bool AnyTierImproved(IReadOnlyList<SidFontTier> prevTiers, IReadOnlyList<SidFontTier> nextTiers)
    {
        var prevByKind = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in prevTiers)
            prevByKind[t.Kind] = prevByKind.TryGetValue(t.Kind, out float cur) ? Math.Min(cur, t.Loss) : t.Loss;

        foreach (var t in nextTiers)
        {
            if (!prevByKind.TryGetValue(t.Kind, out float oldLoss) || t.Loss < oldLoss - 1e-4f)
                return true;
        }
        return false;
    }

    private sealed class AsyncCheckpointWriter : IDisposable
    {
        private readonly string _outPath;
        private readonly Func<SidFontFile> _snapshotBuilder;
        private readonly TimeSpan _interval;
        private readonly SemaphoreSlim _signal = new(0, 1);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _writerTask;
        private int _dirty;
        private int _disposed;

        public AsyncCheckpointWriter(string outPath, Func<SidFontFile> snapshotBuilder, TimeSpan? interval = null)
        {
            _outPath = outPath;
            _snapshotBuilder = snapshotBuilder;
            _interval = interval ?? TimeSpan.FromSeconds(10);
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
                    SidFontArchive.Save(_outPath, _snapshotBuilder());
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
        SidFontCell Cell);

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
