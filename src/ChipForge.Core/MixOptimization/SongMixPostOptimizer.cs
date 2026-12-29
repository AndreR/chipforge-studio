using System.Diagnostics;
using System.Globalization;
using ChipForge.Core.Autotune;
using ChipForge.Core.SidFont;

namespace ChipForge.Core.MixOptimization;

public enum MixOptimizationEffort
{
    Fast,
    Standard,
    Thorough,
}

public sealed record MixOptimizationRequest
{
    public IReadOnlyList<QuantizedEvent> ActiveCleanEvents { get; init; } = [];
    public IReadOnlyList<QuantizedEvent> PercEvents { get; init; } = [];
    public List<InstrumentDef> Instruments { get; init; } = [];
    public SongTables Tables { get; init; } = new();
    public AutotuneResult? BaselineAutotuneResult { get; init; }
    public double SecPerRow { get; init; } = 0.125;
    public int BarRows { get; init; } = 16;
    public int TotalRows { get; init; } = 64;
    public int NumSids { get; init; } = 1;
    public string SidModel { get; init; } = "8580";
    public IReadOnlyList<string>? SidModels { get; init; }
    public int Multispeed { get; init; } = 1;
    public double Brightness { get; init; }
    public string FilterRouting { get; init; } = "auto";
    public bool Layering { get; init; } = true;
    public string? SoundFontPath { get; init; }
    public SidFontStack? SidFontStack { get; init; }
    public IReadOnlyList<TrackOverride>? TrackOverrides { get; init; }
    public MixOptimizationEffort Effort { get; init; } = MixOptimizationEffort.Standard;
    public StereoStageMode StereoStage { get; init; } = StereoStageMode.Orchestral;
    public bool NoMasterVol { get; init; }
    public AudibilityMode AudibilityMode { get; init; } = AudibilityMode.Conservative;
    public VideoStandard VideoStandard { get; init; } = VideoStandard.Pal;
    public int? MaxRamBytes { get; init; }
    public VoiceAllocationMode VoiceAlloc { get; init; } = VoiceAllocationMode.Auto;
    public bool PreferTrackOverrides { get; init; } = true;
    public bool UseLoadedInstrumentsOnly { get; init; }
    public bool EnableComboSuggestions { get; init; } = true;
    public bool EnableSf2PostOptimization { get; init; } = true;
}

public sealed record MixOptimizationProgress(int Percent, string Stage, string Message);

public sealed record MixOptimizationResult
{
    public AutotuneResult AutotuneResult { get; init; } = new();
    public List<InstrumentDef> Instruments { get; init; } = [];
    public SongTables Tables { get; init; } = new();
    public ProjectMixOptimizationLayer Layer { get; init; } = new();
    public MixOptimizationReport Report { get; init; } = new();
    public IReadOnlyList<MusicalPhrase> Phrases { get; init; } = [];
    public IReadOnlyList<TrackAmbitusAnalysis> TrackAnalyses { get; init; } = [];
    public IReadOnlyList<ArrangementPhraseDecision> ArrangementDecisions { get; init; } = [];
    public IReadOnlyList<ComboInstrumentSuggestion> ComboSuggestions { get; init; } = [];
}

/// <summary>
/// Orchestrates the 3-stage Song-Aware Mix &amp; SoundFont Post-Optimizer:
/// Stage A (<see cref="PhraseSegmenter"/>), Stage B (<see cref="ArrangementTrellisOptimizer"/> +
/// <see cref="ComboSuggestionAnalyzer"/>), and Stage C (Warm-Start SF2 Patch Polish + Polyphonic
/// Filter &amp; Joint Patch Co-Refinement).
/// </summary>
public static partial class SongMixPostOptimizer
{
    private readonly record struct Sf2ProbeKey(int Program, int Pitch, int GateMs, int Vel, bool Legato);

    [Flags]
    private enum CompromiseFlags
    {
        None = 0,
        ChipVolMismatch = 1 << 0,
        FilterCompromise = 1 << 1,
        DryTwin = 1 << 2,
        SeamPolish = 1 << 3,
        LongGateOverrun = 1 << 4,
    }

    private readonly record struct TrackInstCacheKey(
        int Track,
        string TierKind,
        string CellKey,
        bool ForceDry,
        string LayerLayoutKey,
        string FilterPolicyKey);

    private sealed record StageCSnapshot(
        List<InstrumentDef> Instruments,
        SongTables Tables,
        Dictionary<int, Stage3Fx.DryTwinFallback> DryTwinMap,
        Dictionary<int, int> SectionFtPtrs,
        Dictionary<int, Dictionary<int, int>> SectionFtPtrsByChip,
        Dictionary<int, int> EventInstMap,
        Dictionary<int, int> InstToTrack,
        Dictionary<int, int> InstToChip);

    private sealed class MixOptimizationContext
    {
        public required MixOptimizationRequest Request { get; init; }
        public required int NumSids { get; init; }
        public required string[] ChipModels { get; init; }
        public required bool FilterAllowed { get; init; }
        public required int Multispeed { get; init; }
        public required double SecPerRow { get; init; }
        public required int BarRows { get; init; }
        public required int TotalRows { get; init; }
        public required List<MusicalPhrase> Phrases { get; init; }
        public required List<TrackAmbitusAnalysis> TrackAnalyses { get; init; }
        public required Dictionary<int, TrackAmbitusAnalysis> AnalysisByTrack { get; init; }
        public required ArrangementTrellisResult Trellis { get; init; }
        public required List<ComboInstrumentSuggestion> ComboSuggestions { get; init; }
        public required Dictionary<string, LoudnessProfileEntry> LufsProfiles { get; init; }
        public required bool CanRunSf2 { get; init; }

        public required List<InstrumentDef> Instruments { get; set; }
        public required SongTables Tables { get; set; }
        public required TableEmitter Emitter { get; set; }
        public required List<(int R0, int R1)> Sections { get; set; }
        public required Dictionary<int, int> EventInstMap { get; set; }
        public required Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int> InstMap { get; set; }
        public required Dictionary<(int SecId, string ProgKey), int> ChipAffinityMap { get; set; }
        public required Dictionary<int, int> SectionFtPtrs { get; set; }
        public required Dictionary<int, Dictionary<int, int>> SectionFtPtrsByChip { get; set; }
        public required Dictionary<int, Stage3Fx.DryTwinFallback> DryTwinMap { get; set; }
        public required Dictionary<(int ChipIdx, int Row), byte> ChipMasterVolTimeline { get; set; }
        public required Dictionary<int, int> InstToTrack { get; set; }
        public required Dictionary<int, int> InstToChip { get; set; }
        public required Dictionary<int, (int ChipIdx, NativeFilterSpec CompromiseFilter)> CompromiseFilterByInst { get; init; }
        public required Dictionary<int, CompromiseFlags> Compromised { get; init; }
        public required Dictionary<(int ChipIdx, int SecId), HashSet<int>> PhraseDryTwinTracksByChip { get; set; }

        public ArrangementTrellisResult EffectiveTrellis { get; set; } = new();
        public int UnifiedSubVariants { get; set; }
        public int DurationOverrunFlagged { get; init; }
        public int C1PolishedCount { get; set; }
        public int C1LongGateFixed { get; set; }
        public int C2RefinedPhrases { get; set; }
        public HashSet<int> ModifiedInstIds { get; } = [];
        public MixScoreBreakdown? BeforeMixScore { get; set; }
        public MixScoreBreakdown? AfterMixScore { get; set; }
        public bool StageBRolledBack { get; set; }
        public string? StageBRollbackReason { get; set; }
    }

    public static MixOptimizationResult Optimize(
        MixOptimizationRequest request,
        IProgress<MixOptimizationProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var sw = Stopwatch.StartNew();
        ct.ThrowIfCancellationRequested();

        var ctx = InitializeOptimizationContext(request, progress, ct);

        if (ctx.CanRunSf2 && ctx.Phrases.Count > 0)
        {
            RunSf2OptimizationAndGating(ctx, progress, ct);
        }
        else if (request.BaselineAutotuneResult is { } baseResTrellis
            && ctx.Trellis.OptimizedMixLoss > ctx.Trellis.BaselineMixLoss + 1e-6)
        {
            // Trellis-only monotonicity gate: never commit an arrangement whose own loss exceeds baseline.
            RollbackStageBToBaseline(
                ctx,
                baseResTrellis,
                "Stage B arrangement reverted to baseline (trellis mix loss exceeded baseline).");
        }

        // Re-measure LUFS profiles for all modified (and newly exported) instruments.
        progress?.Report(new MixOptimizationProgress(94, "Finalize", "Re-measuring LUFS loudness profiles & assembling report..."));
        if (NativeDsp.IsAvailable())
        {
            ReprofileInstruments(
                ctx.ModifiedInstIds,
                request.ActiveCleanEvents,
                ctx.EventInstMap,
                ctx.InstToChip,
                ctx.ChipAffinityMap,
                ctx.Sections,
                ctx.Instruments,
                ctx.Tables,
                ctx.ChipModels,
                ctx.Multispeed,
                ctx.SecPerRow,
                ctx.LufsProfiles,
                progress);
        }

        sw.Stop();
        progress?.Report(new MixOptimizationProgress(100, "Done", "Mix optimization complete."));
        return BuildMixOptimizationResult(ctx, sw.Elapsed.TotalSeconds);
    }

    private static MixOptimizationContext InitializeOptimizationContext(
        MixOptimizationRequest request,
        IProgress<MixOptimizationProgress>? progress,
        CancellationToken ct)
    {
        // Clone instruments & tables so the original Baseline remains untouched.
        var instruments = request.Instruments.Select(i => i.Clone()).ToList();
        var tables = CloneTables(request.Tables);
        var emitter = new TableEmitter(tables);

        int numSids = Math.Clamp(request.NumSids, 1, 3);
        string[] chipModels = DualSid.ResolveSidModels(request.SidModel, numSids, request.SidModels);
        bool filterAllowed = !string.Equals(request.FilterRouting, "off", StringComparison.OrdinalIgnoreCase);
        int multispeed = Math.Max(1, request.Multispeed);
        double secPerRow = Math.Clamp(request.SecPerRow, 0.002, 1.0);
        int barRows = Math.Max(1, request.BarRows);
        int totalRows = Math.Max(1, request.TotalRows);

        var allEvents = new List<QuantizedEvent>(request.ActiveCleanEvents.Count + request.PercEvents.Count);
        allEvents.AddRange(request.ActiveCleanEvents);
        allEvents.AddRange(request.PercEvents);

        // Stage A: Phrase Segmentation & Loudness-Weighted Prominence
        progress?.Report(new MixOptimizationProgress(5, "Stage A", "Segmenting musical phrases & computing loudness weights..."));
        var phrases = PhraseSegmenter.SegmentPhrases(
            request.ActiveCleanEvents,
            totalRows,
            barRows,
            secPerRow,
            request.SoundFontPath,
            request.PercEvents);

        ct.ThrowIfCancellationRequested();

        // Stage B1: Track Ambitus & Duration-Overrun Guard Analysis
        progress?.Report(new MixOptimizationProgress(20, "Stage B", "Analyzing track ambitus coherence & long-gate tails..."));
        var trackAnalyses = ArrangementTrellisOptimizer.AnalyzeTrackAmbitusAndCoherence(
            request.ActiveCleanEvents,
            secPerRow,
            request.SidFontStack,
            numSids,
            chipModels,
            filterAllowed,
            multispeed,
            request.TrackOverrides);

        var analysisByTrack = trackAnalyses.ToDictionary(a => a.TrackIndex);
        int unifiedSubVariants = trackAnalyses.Sum(a => a.CollapsedSubVariantCount);
        int durationOverrunFlagged = trackAnalyses.Count(a => a.NeedsLongGateCheck);

        ct.ThrowIfCancellationRequested();

        // Stage B2: Macro-Level Phrase Arrangement Trellis
        progress?.Report(new MixOptimizationProgress(30, "Stage B", "Solving macro arrangement trellis ($D417 / $D418 / tiers)..."));
        var trellis = ArrangementTrellisOptimizer.OptimizeArrangement(
            phrases,
            analysisByTrack,
            instruments,
            tables,
            request.SidFontStack,
            numSids,
            chipModels,
            filterAllowed,
            request.Layering,
            multispeed,
            request.BaselineAutotuneResult?.EventInstMap,
            request.TrackOverrides,
            request.StereoStage,
            !request.NoMasterVol,
            request.AudibilityMode,
            request.MaxRamBytes,
            request.VoiceAlloc,
            request.PreferTrackOverrides,
            request.UseLoadedInstrumentsOnly);

        // Stage B3: Combo Suggestion Analysis
        progress?.Report(new MixOptimizationProgress(38, "Stage B", "Detecting combo instrument consolidation opportunities..."));
        List<ComboInstrumentSuggestion> comboSuggestions =
            (!request.UseLoadedInstrumentsOnly && request.EnableComboSuggestions && !(request.MaxRamBytes is <= 5600))
                ? ComboSuggestionAnalyzer.Analyze(allEvents, phrases, numSids, request.SidFontStack, multispeed)
                : [];

        ct.ThrowIfCancellationRequested();

        var materialized = MaterializeTrellisDecisions(
            request,
            phrases,
            trellis,
            analysisByTrack,
            instruments,
            tables,
            emitter,
            chipModels,
            filterAllowed,
            multispeed);

        var lufsProfiles = request.BaselineAutotuneResult?.LufsProfiles is not null
            ? new Dictionary<string, LoudnessProfileEntry>(request.BaselineAutotuneResult.LufsProfiles, StringComparer.Ordinal)
            : new Dictionary<string, LoudnessProfileEntry>(StringComparer.Ordinal);

        bool canRunSf2 = !request.UseLoadedInstrumentsOnly
            && request.EnableSf2PostOptimization
            && !string.IsNullOrWhiteSpace(request.SoundFontPath)
            && File.Exists(request.SoundFontPath)
            && NativeDsp.IsAvailable();

        return new MixOptimizationContext
        {
            Request = request,
            NumSids = numSids,
            ChipModels = chipModels,
            FilterAllowed = filterAllowed,
            Multispeed = multispeed,
            SecPerRow = secPerRow,
            BarRows = barRows,
            TotalRows = totalRows,
            Phrases = phrases,
            TrackAnalyses = trackAnalyses,
            AnalysisByTrack = analysisByTrack,
            Trellis = trellis,
            EffectiveTrellis = trellis,
            ComboSuggestions = comboSuggestions,
            UnifiedSubVariants = unifiedSubVariants,
            DurationOverrunFlagged = durationOverrunFlagged,
            LufsProfiles = lufsProfiles,
            CanRunSf2 = canRunSf2,
            Instruments = instruments,
            Tables = tables,
            Emitter = emitter,
            Sections = materialized.Sections,
            EventInstMap = materialized.EventInstMap,
            InstMap = materialized.InstMap,
            ChipAffinityMap = materialized.ChipAffinityMap,
            SectionFtPtrs = materialized.SectionFtPtrs,
            SectionFtPtrsByChip = materialized.SectionFtPtrsByChip,
            DryTwinMap = materialized.DryTwinMap,
            ChipMasterVolTimeline = materialized.ChipMasterVolTimeline,
            InstToTrack = materialized.InstToTrack,
            InstToChip = materialized.InstToChip,
            CompromiseFilterByInst = materialized.CompromiseFilterByInst,
            Compromised = materialized.CompromisedReasons,
            PhraseDryTwinTracksByChip = materialized.PhraseDryTwinTracksByChip,
        };
    }

    private static void RunSf2OptimizationAndGating(
        MixOptimizationContext ctx,
        IProgress<MixOptimizationProgress>? progress,
        CancellationToken ct)
    {
        var probeCache = new Dictionary<Sf2ProbeKey, float[]>();
        uint sampleRate = ctx.Request.Effort == MixOptimizationEffort.Thorough ? 48000u : 22050u;

        // Stage-B (Trellis) monotonicity gate against baseline:
        // if Trellis degrades normalized mix quality vs. baseline, preserve the clean baseline arrangement
        // and still run unnormalized SF2 loudness calibration on it rather than shipping a worse arrangement.
        progress?.Report(new MixOptimizationProgress(44, "Stage B Gate", "Evaluating trellis arrangement against baseline mix score..."));
        ctx.BeforeMixScore = ComputeNormalizedMixScore(
            ctx.Request,
            ctx.Phrases,
            ctx.Trellis,
            ctx.AnalysisByTrack,
            useBaselineArrangement: true,
            ctx.Instruments,
            ctx.Tables,
            ctx.EventInstMap,
            ctx.DryTwinMap,
            ctx.SectionFtPtrsByChip,
            ctx.ChipModels,
            ctx.Multispeed,
            ctx.SecPerRow,
            sampleRate,
            probeCache);
        var stageBScore = ComputeNormalizedMixScore(
            ctx.Request,
            ctx.Phrases,
            ctx.Trellis,
            ctx.AnalysisByTrack,
            useBaselineArrangement: false,
            ctx.Instruments,
            ctx.Tables,
            ctx.EventInstMap,
            ctx.DryTwinMap,
            ctx.SectionFtPtrsByChip,
            ctx.ChipModels,
            ctx.Multispeed,
            ctx.SecPerRow,
            sampleRate,
            probeCache);

        var stageBWinnerScore = stageBScore;
        if (ctx.Request.BaselineAutotuneResult is { } baseRes && stageBScore.Total > ctx.BeforeMixScore.Total + 0.005)
        {
            stageBWinnerScore = ctx.BeforeMixScore;
            RollbackStageBToBaseline(
                ctx,
                baseRes,
                "Stage B arrangement reverted to baseline (stage-B mix score exceeded baseline); kept unnormalized SF2 loudness calibration.");
        }

        if (!ctx.StageBRolledBack)
        {
            // Snapshot post-Stage-B state so Stage C regressions can roll back cleanly without losing Stage B gains.
            var preStageCSnap = CaptureStageCSnapshot(ctx);
            RunStageCPasses(ctx, sampleRate, probeCache, progress, ct);

            // Evaluate Stage C against Stage B BEFORE loudness calibration (apples-to-apples pre-calibration
            // comparison) so loudness calibration shifts never trigger false Stage-C rollbacks.
            ct.ThrowIfCancellationRequested();
            var postStageCPreCalibScore = ComputeNormalizedMixScore(
                ctx.Request,
                ctx.Phrases,
                ctx.EffectiveTrellis,
                ctx.AnalysisByTrack,
                useBaselineArrangement: false,
                ctx.Instruments,
                ctx.Tables,
                ctx.EventInstMap,
                ctx.DryTwinMap,
                ctx.SectionFtPtrsByChip,
                ctx.ChipModels,
                ctx.Multispeed,
                ctx.SecPerRow,
                sampleRate,
                probeCache,
                useBaselineInstruments: false);

            if (postStageCPreCalibScore.Total > stageBWinnerScore.Total + 0.005)
                RollbackStageCToPreStageC(ctx, preStageCSnap);
        }

        // Snapshot pre-calibration state and verify calibration improves (or does not regress) the
        // normalized mix score, using the live chipMasterVolTimeline even after Stage-B rollback.
        var preCalibInstruments = ctx.Instruments.Select(i => i.Clone()).ToList();
        var preCalibTables = ctx.Tables.Clone();
        var preCalibVolTimeline = new Dictionary<(int ChipIdx, int Row), byte>(ctx.ChipMasterVolTimeline);
        var preCalibModifiedIds = new HashSet<int>(ctx.ModifiedInstIds);
        var preCalibScore = ComputeNormalizedMixScore(
            ctx.Request,
            ctx.Phrases,
            ctx.EffectiveTrellis,
            ctx.AnalysisByTrack,
            useBaselineArrangement: ctx.StageBRolledBack,
            ctx.Instruments,
            ctx.Tables,
            ctx.EventInstMap,
            ctx.DryTwinMap,
            ctx.SectionFtPtrsByChip,
            ctx.ChipModels,
            ctx.Multispeed,
            ctx.SecPerRow,
            sampleRate,
            probeCache,
            useBaselineInstruments: false,
            overrideMasterVolTimeline: ctx.ChipMasterVolTimeline);

        // Run true unnormalized SF2 loudness calibration AFTER Stage C acceptance so peak-normalized
        // C1 polish never overwrites calibrated ADSR levels, C3 dry twins stay in lockstep,
        // per-chip 6581/8580 models and $D418 chip master volumes are accounted for, and
        // final afterMixScore / LUFS profiles reflect the calibrated mix.
        RunSf2LoudnessCalibration(ctx);

        ct.ThrowIfCancellationRequested();
        progress?.Report(new MixOptimizationProgress(92, "Finalize", "Evaluating normalized multi-criteria mix score (before vs after)..."));
        var postCalibScore = ComputeNormalizedMixScore(
            ctx.Request,
            ctx.Phrases,
            ctx.EffectiveTrellis,
            ctx.AnalysisByTrack,
            useBaselineArrangement: ctx.StageBRolledBack,
            ctx.Instruments,
            ctx.Tables,
            ctx.EventInstMap,
            ctx.DryTwinMap,
            ctx.SectionFtPtrsByChip,
            ctx.ChipModels,
            ctx.Multispeed,
            ctx.SecPerRow,
            sampleRate,
            probeCache,
            useBaselineInstruments: false,
            overrideMasterVolTimeline: ctx.ChipMasterVolTimeline);

        if (postCalibScore.Total > preCalibScore.Total + 0.005)
        {
            ctx.Instruments = preCalibInstruments;
            ctx.Tables = preCalibTables;
            ctx.Emitter = new TableEmitter(ctx.Tables);
            ctx.ChipMasterVolTimeline = preCalibVolTimeline;
            ctx.ModifiedInstIds.Clear();
            foreach (int id in preCalibModifiedIds)
                ctx.ModifiedInstIds.Add(id);
            ctx.AfterMixScore = preCalibScore;
        }
        else
        {
            ctx.AfterMixScore = postCalibScore;
        }
    }

    private static StageCSnapshot CaptureStageCSnapshot(MixOptimizationContext ctx) =>
        new(
            ctx.Instruments.Select(i => i.Clone()).ToList(),
            ctx.Tables.Clone(),
            new Dictionary<int, Stage3Fx.DryTwinFallback>(ctx.DryTwinMap),
            new Dictionary<int, int>(ctx.SectionFtPtrs),
            ctx.SectionFtPtrsByChip.ToDictionary(kv => kv.Key, kv => new Dictionary<int, int>(kv.Value)),
            new Dictionary<int, int>(ctx.EventInstMap),
            new Dictionary<int, int>(ctx.InstToTrack),
            new Dictionary<int, int>(ctx.InstToChip));

    private static void RollbackStageCToPreStageC(MixOptimizationContext ctx, StageCSnapshot snap)
    {
        ctx.Instruments = snap.Instruments;
        ctx.Tables = snap.Tables;
        ctx.Emitter = new TableEmitter(ctx.Tables);
        ctx.DryTwinMap = snap.DryTwinMap;
        ctx.SectionFtPtrs = snap.SectionFtPtrs;
        ctx.SectionFtPtrsByChip = snap.SectionFtPtrsByChip;
        ctx.EventInstMap = snap.EventInstMap;
        ctx.InstToTrack = snap.InstToTrack;
        ctx.InstToChip = snap.InstToChip;
        ctx.ModifiedInstIds.Clear();
        ctx.C1PolishedCount = 0;
        ctx.C1LongGateFixed = 0;
        ctx.C2RefinedPhrases = 0;
    }

    private static void RunStageCPasses(
        MixOptimizationContext ctx,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> probeCache,
        IProgress<MixOptimizationProgress>? progress,
        CancellationToken ct)
    {
        // Stage C1: Targeted Patch Polish
        progress?.Report(new MixOptimizationProgress(48, "Stage C1", "Polishing compromised & long-gate patches against SF2..."));
        var c1Stats = RunStageC1TargetedPolish(
            ctx.Request,
            ctx.AnalysisByTrack,
            ctx.Compromised,
            ctx.CompromiseFilterByInst,
            ctx.InstToTrack,
            ctx.InstToChip,
            ctx.EventInstMap,
            ctx.ChipAffinityMap,
            ctx.Sections,
            ctx.Instruments,
            ctx.Tables,
            ctx.Emitter,
            ctx.ChipModels,
            ctx.Multispeed,
            sampleRate,
            probeCache,
            ctx.ModifiedInstIds,
            progress,
            ct);
        ctx.C1PolishedCount = c1Stats.PolishedCount;
        ctx.C1LongGateFixed = c1Stats.LongGateFixedCount;

        ct.ThrowIfCancellationRequested();

        // Stage C2: Polyphonic Mix Filter & Joint Patch Co-Refinement
        progress?.Report(new MixOptimizationProgress(72, "Stage C2", "Refining polyphonic mix filters & lead/accompaniment separation..."));
        ctx.C2RefinedPhrases = RunStageC2PolyphonicCoRefinement(
            ctx.Request,
            ctx.Phrases,
            ctx.Trellis,
            ctx.Compromised,
            ctx.DryTwinMap,
            ctx.InstToTrack,
            ctx.InstToChip,
            ctx.EventInstMap,
            ctx.ChipAffinityMap,
            ctx.SectionFtPtrsByChip,
            ctx.SectionFtPtrs,
            ctx.Instruments,
            ctx.Tables,
            ctx.Emitter,
            ctx.ChipModels,
            ctx.FilterAllowed,
            ctx.Multispeed,
            ctx.SecPerRow,
            sampleRate,
            probeCache,
            ctx.ModifiedInstIds,
            progress,
            ct);

        if (!ctx.FilterAllowed)
            return;

        ct.ThrowIfCancellationRequested();
        progress?.Report(new MixOptimizationProgress(88, "Stage C3", "Checking exclusive-filter voices for per-note attack sweeps..."));
        RunStageC3PerNoteFilterSweeps(
            ctx.Request,
            ctx.Phrases,
            ctx.Trellis,
            ctx.AnalysisByTrack,
            ctx.DryTwinMap,
            ctx.InstToTrack,
            ctx.InstToChip,
            ctx.EventInstMap,
            ctx.ChipAffinityMap,
            ctx.Sections,
            ctx.Instruments,
            ctx.Tables,
            ctx.Emitter,
            ctx.ChipModels,
            ctx.Multispeed,
            sampleRate,
            probeCache,
            ctx.ModifiedInstIds,
            progress,
            ct);
    }

    private static void RunSf2LoudnessCalibration(MixOptimizationContext ctx)
    {
        if (string.IsNullOrWhiteSpace(ctx.Request.SoundFontPath) || !File.Exists(ctx.Request.SoundFontPath))
            return;

        var preCalibAdSr = new Dictionary<int, (byte Ad, byte Sr)>(ctx.Instruments.Count);
        foreach (var ins in ctx.Instruments)
            preCalibAdSr[ins.Id] = (ins.Ad, ins.Sr);

        SidFontPostOptimizer.CalibrateTrackLoudnessAgainstSf2(
            ctx.Request.SoundFontPath,
            ctx.Request.ActiveCleanEvents,
            ctx.Request.PercEvents,
            ctx.Request.SecPerRow,
            ctx.Multispeed,
            ctx.ChipModels,
            ctx.EventInstMap,
            ctx.Instruments,
            ctx.Tables,
            dryTwinMap: ctx.DryTwinMap,
            instToChip: ctx.InstToChip,
            chipMasterVolTimeline: ctx.ChipMasterVolTimeline,
            allowMasterVol: !ctx.Request.NoMasterVol,
            residualMasterVolOut: ctx.ChipMasterVolTimeline,
            barRows: ctx.Request.BarRows);

        foreach (var ins in ctx.Instruments)
        {
            if (preCalibAdSr.TryGetValue(ins.Id, out var prev)
                && (prev.Ad != ins.Ad || prev.Sr != ins.Sr))
            {
                ctx.ModifiedInstIds.Add(ins.Id);
            }
        }
    }

    private static void RollbackStageBToBaseline(MixOptimizationContext ctx, AutotuneResult baseRes, string reason)
    {
        ctx.StageBRolledBack = true;
        ctx.StageBRollbackReason = reason;
        ctx.UnifiedSubVariants = 0;
        ctx.EffectiveTrellis = new ArrangementTrellisResult
        {
            PhraseDecisions = [],
            BaselineMixLoss = ctx.Trellis.BaselineMixLoss,
            OptimizedMixLoss = ctx.Trellis.BaselineMixLoss,
            ResolvedFilterConflicts = 0,
            ChipVolumeAdjustments = 0,
            TierChanges = 0,
        };
        ctx.Instruments = ctx.Request.Instruments.Select(i => i.Clone()).ToList();
        ctx.Tables = CloneTables(ctx.Request.Tables);
        ctx.Emitter = new TableEmitter(ctx.Tables);
        ctx.Sections = baseRes.Sections is { Count: > 0 } bSecs ? [.. bSecs] : ctx.Sections;
        ctx.EventInstMap = baseRes.EventInstMap is not null
            ? new Dictionary<int, int>(baseRes.EventInstMap)
            : new Dictionary<int, int>();
        ctx.InstMap = new Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int>(baseRes.InstMap);
        ctx.ChipAffinityMap = baseRes.ChipAffinityMap is not null
            ? new Dictionary<(int SecId, string ProgKey), int>(baseRes.ChipAffinityMap)
            : new Dictionary<(int SecId, string ProgKey), int>();
        ctx.SectionFtPtrs = baseRes.SectionFtPtrs is not null
            ? new Dictionary<int, int>(baseRes.SectionFtPtrs)
            : new Dictionary<int, int>();
        ctx.SectionFtPtrsByChip = baseRes.SectionFtPtrsByChip is not null
            ? baseRes.SectionFtPtrsByChip.ToDictionary(kv => kv.Key, kv => new Dictionary<int, int>(kv.Value))
            : new Dictionary<int, Dictionary<int, int>>();
        ctx.DryTwinMap = baseRes.DryTwinMap is not null
            ? new Dictionary<int, Stage3Fx.DryTwinFallback>(baseRes.DryTwinMap)
            : new Dictionary<int, Stage3Fx.DryTwinFallback>();
        ctx.ChipMasterVolTimeline = baseRes.ChipMasterVolTimeline is not null
            ? new Dictionary<(int ChipIdx, int Row), byte>(baseRes.ChipMasterVolTimeline)
            : new Dictionary<(int ChipIdx, int Row), byte>();
        ctx.PhraseDryTwinTracksByChip = baseRes.PhraseDryTwinTracksByChip is not null
            ? baseRes.PhraseDryTwinTracksByChip.ToDictionary(kv => kv.Key, kv => new HashSet<int>(kv.Value))
            : new Dictionary<(int ChipIdx, int SecId), HashSet<int>>();
        ctx.Compromised.Clear();
        ctx.CompromiseFilterByInst.Clear();
        ctx.InstToTrack.Clear();
        ctx.InstToChip.Clear();

        foreach (var ev in ctx.Request.ActiveCleanEvents)
        {
            if (ctx.EventInstMap.TryGetValue(ev.Id, out int iid) && iid >= 1 && iid <= ctx.Instruments.Count)
            {
                ctx.InstToTrack.TryAdd(iid, ev.Trk);
                int baseSecId = ResolveBaselineSectionId(
                    ev.R0, ctx.Request.BarRows, baseRes.Sections, ctx.ChipAffinityMap, ctx.SectionFtPtrsByChip, ctx.SectionFtPtrs);
                string disambig = BuildDisambiguatedProgKey(ev, shared: true);
                string bKey = BuildBaseProgKey(ev);
                int chipIdx = ctx.ChipAffinityMap.TryGetValue((baseSecId, disambig), out int dc)
                    ? dc
                    : ctx.ChipAffinityMap.GetValueOrDefault((baseSecId, bKey), 0);
                ctx.InstToChip.TryAdd(iid, Math.Clamp(chipIdx, 0, Math.Max(0, ctx.ChipModels.Length - 1)));
            }
        }
    }

    private static MixOptimizationResult BuildMixOptimizationResult(MixOptimizationContext ctx, double elapsedSeconds)
    {
        double beforeLoss;
        double afterLoss;
        if (ctx.BeforeMixScore is not null && ctx.AfterMixScore is not null)
        {
            beforeLoss = Math.Round(ctx.BeforeMixScore.Total, 4);
            afterLoss = Math.Round(ctx.AfterMixScore.Total, 4);
        }
        else
        {
            double normScale = Math.Max(1.0, ctx.Phrases.Count);
            beforeLoss = Math.Round(1.0 - Math.Exp(-Math.Max(0.0, ctx.EffectiveTrellis.BaselineMixLoss) / normScale), 4);
            afterLoss = Math.Round(1.0 - Math.Exp(-Math.Max(0.0, ctx.EffectiveTrellis.OptimizedMixLoss) / normScale), 4);
        }

        var summaryLines = BuildSummaryLines(
            ctx.CanRunSf2,
            elapsedSeconds,
            ctx.Phrases.Count,
            ctx.EffectiveTrellis,
            ctx.UnifiedSubVariants,
            ctx.DurationOverrunFlagged,
            ctx.C1PolishedCount,
            ctx.C1LongGateFixed,
            ctx.C2RefinedPhrases,
            ctx.ComboSuggestions.Count,
            beforeLoss,
            afterLoss);
        if (ctx.StageBRolledBack && ctx.StageBRollbackReason is not null)
            summaryLines.Add(ctx.StageBRollbackReason);

        var report = new MixOptimizationReport
        {
            RanWithSf2 = ctx.CanRunSf2,
            ElapsedSeconds = Math.Round(elapsedSeconds, 3),
            ResolvedFilterConflicts = ctx.EffectiveTrellis.ResolvedFilterConflicts,
            ChipVolumeAdjustments = ctx.EffectiveTrellis.ChipVolumeAdjustments,
            TierChanges = ctx.EffectiveTrellis.TierChanges,
            UnifiedSubVariants = ctx.UnifiedSubVariants,
            BeforeMixLoss = beforeLoss,
            AfterMixLoss = afterLoss,
            BeforeMixScore = ctx.BeforeMixScore,
            AfterMixScore = ctx.AfterMixScore,
            ComboSuggestions = ctx.ComboSuggestions,
            SummaryLines = summaryLines,
        };

        var phraseDecisions = ctx.EffectiveTrellis.PhraseDecisions
            .Select(d => new ProjectMixPhraseDecision
            {
                StartRow = d.StartRow,
                EndRow = d.EndRow,
                TrackTiers = new Dictionary<int, string>(d.TrackTiers),
                ChipFtPtrs = ctx.SectionFtPtrsByChip.ToDictionary(
                    kv => kv.Key,
                    kv => kv.Value.GetValueOrDefault(d.PhraseIndex, 0)),
                ChipMasterVols = new Dictionary<int, byte>(d.ChipMasterVols),
            })
            .ToList();

        var layer = new ProjectMixOptimizationLayer
        {
            IsActive = true,
            AppliedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            Effort = ctx.Request.Effort.ToString().ToLowerInvariant(),
            PhraseDecisions = phraseDecisions,
            Report = report,
        };

        var autotuneRes = new AutotuneResult
        {
            InstMap = ctx.InstMap,
            EventInstMap = ctx.EventInstMap.Count > 0 ? ctx.EventInstMap : null,
            Sections = ctx.Sections,
            ChipAffinityMap = ctx.ChipAffinityMap.Count > 0 ? ctx.ChipAffinityMap : null,
            SectionFtPtrs = ctx.SectionFtPtrs.Count > 0 ? ctx.SectionFtPtrs : null,
            SectionFtPtrsByChip = ctx.SectionFtPtrsByChip.Any(kv => kv.Value.Count > 0) ? ctx.SectionFtPtrsByChip : null,
            PercInstMap = ctx.Request.BaselineAutotuneResult?.PercInstMap is not null
                ? new Dictionary<int, int>(ctx.Request.BaselineAutotuneResult.PercInstMap)
                : null,
            LufsProfiles = ctx.LufsProfiles.Count > 0 ? ctx.LufsProfiles : null,
            DryTwinMap = ctx.DryTwinMap.Count > 0 ? ctx.DryTwinMap : null,
            ChipMasterVolTimeline = ctx.ChipMasterVolTimeline.Count > 0 ? ctx.ChipMasterVolTimeline : null,
            PhraseDryTwinTracksByChip = ctx.PhraseDryTwinTracksByChip.Count > 0 ? ctx.PhraseDryTwinTracksByChip : null,
        };

        return new MixOptimizationResult
        {
            AutotuneResult = autotuneRes,
            Instruments = ctx.Instruments,
            Tables = ctx.Tables,
            Layer = layer,
            Report = report,
            Phrases = ctx.Phrases,
            TrackAnalyses = ctx.TrackAnalyses,
            ArrangementDecisions = ctx.EffectiveTrellis.PhraseDecisions,
            ComboSuggestions = ctx.ComboSuggestions,
        };
    }
}
