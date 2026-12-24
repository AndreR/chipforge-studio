using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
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
public static class SongMixPostOptimizer
{
    private readonly record struct Sf2ProbeKey(int Program, int Pitch, int GateMs, int Vel, bool Legato);

    public static MixOptimizationResult Optimize(
        MixOptimizationRequest request,
        IProgress<MixOptimizationProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var sw = Stopwatch.StartNew();
        ct.ThrowIfCancellationRequested();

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
        var comboSuggestions = (!request.UseLoadedInstrumentsOnly && request.EnableComboSuggestions && !(request.MaxRamBytes is <= 5600))
            ? ComboSuggestionAnalyzer.Analyze(allEvents, phrases, numSids, request.SidFontStack, multispeed)
            : [];

        ct.ThrowIfCancellationRequested();

        // Materialize trellis decisions into EventInstMap, InstMap, DryTwinMap, ChipAffinityMap,
        // SectionFtPtrsByChip, and ChipMasterVolTimeline.
        var (
            sections,
            eventInstMap,
            instMap,
            chipAffinityMap,
            sectionFtPtrs,
            sectionFtPtrsByChip,
            dryTwinMap,
            chipMasterVolTimeline,
            instToTrack,
            instToChip,
            compromiseFilterByInst,
            compromised,
            phraseDryTwinTracksByChip) = MaterializeTrellisDecisions(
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

        int c1PolishedCount = 0;
        int c1LongGateFixed = 0;
        int c2RefinedPhrases = 0;
        var modifiedInstIds = new HashSet<int>();
        MixScoreBreakdown? beforeMixScore = null;
        MixScoreBreakdown? afterMixScore = null;
        bool stageBRolledBack = false;
        string? stageBRollbackReason = null;
        var effectiveTrellis = trellis;

        void RollbackStageBToBaseline(AutotuneResult baseRes, string reason)
        {
            stageBRolledBack = true;
            stageBRollbackReason = reason;
            unifiedSubVariants = 0;
            effectiveTrellis = new ArrangementTrellisResult
            {
                PhraseDecisions = [],
                BaselineMixLoss = trellis.BaselineMixLoss,
                OptimizedMixLoss = trellis.BaselineMixLoss,
                ResolvedFilterConflicts = 0,
                ChipVolumeAdjustments = 0,
                TierChanges = 0,
            };
            instruments = request.Instruments.Select(i => i.Clone()).ToList();
            tables = CloneTables(request.Tables);
            emitter = new TableEmitter(tables);
            sections = baseRes.Sections is { Count: > 0 } bSecs ? [.. bSecs] : sections;
            eventInstMap = baseRes.EventInstMap is not null
                ? new Dictionary<int, int>(baseRes.EventInstMap)
                : new Dictionary<int, int>();
            instMap = new Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int>(baseRes.InstMap);
            chipAffinityMap = baseRes.ChipAffinityMap is not null
                ? new Dictionary<(int SecId, string ProgKey), int>(baseRes.ChipAffinityMap)
                : new Dictionary<(int SecId, string ProgKey), int>();
            sectionFtPtrs = baseRes.SectionFtPtrs is not null
                ? new Dictionary<int, int>(baseRes.SectionFtPtrs)
                : new Dictionary<int, int>();
            sectionFtPtrsByChip = baseRes.SectionFtPtrsByChip is not null
                ? baseRes.SectionFtPtrsByChip.ToDictionary(kv => kv.Key, kv => new Dictionary<int, int>(kv.Value))
                : new Dictionary<int, Dictionary<int, int>>();
            dryTwinMap = baseRes.DryTwinMap is not null
                ? new Dictionary<int, Stage3Fx.DryTwinFallback>(baseRes.DryTwinMap)
                : new Dictionary<int, Stage3Fx.DryTwinFallback>();
            chipMasterVolTimeline = baseRes.ChipMasterVolTimeline is not null
                ? new Dictionary<(int ChipIdx, int Row), byte>(baseRes.ChipMasterVolTimeline)
                : new Dictionary<(int ChipIdx, int Row), byte>();
            phraseDryTwinTracksByChip = baseRes.PhraseDryTwinTracksByChip is not null
                ? baseRes.PhraseDryTwinTracksByChip.ToDictionary(kv => kv.Key, kv => new HashSet<int>(kv.Value))
                : new Dictionary<(int ChipIdx, int SecId), HashSet<int>>();
            compromised.Clear();
            compromiseFilterByInst.Clear();
            instToTrack.Clear();
            instToChip.Clear();
            foreach (var ev in request.ActiveCleanEvents)
            {
                if (eventInstMap.TryGetValue(ev.Id, out int iid) && iid >= 1 && iid <= instruments.Count)
                {
                    instToTrack.TryAdd(iid, ev.Trk);
                    int baseSecId = ResolveBaselineSectionId(
                        ev.R0, request.BarRows, baseRes.Sections, chipAffinityMap, sectionFtPtrsByChip, sectionFtPtrs);
                    string disambig = BuildDisambiguatedProgKey(ev, shared: true);
                    string bKey = BuildBaseProgKey(ev);
                    int chipIdx = chipAffinityMap.TryGetValue((baseSecId, disambig), out int dc)
                        ? dc
                        : chipAffinityMap.GetValueOrDefault((baseSecId, bKey), 0);
                    instToChip.TryAdd(iid, Math.Clamp(chipIdx, 0, Math.Max(0, chipModels.Length - 1)));
                }
            }
        }

        if (canRunSf2 && phrases.Count > 0)
        {
            var probeCache = new Dictionary<Sf2ProbeKey, float[]>();
            uint sampleRate = request.Effort == MixOptimizationEffort.Thorough ? 48000u : 22050u;

            // Stage-B (Trellis) monotonicity gate against baseline:
            // if Trellis degrades normalized mix quality vs. baseline, preserve the clean baseline arrangement
            // and still run unnormalized SF2 loudness calibration on it rather than shipping a worse arrangement.
            progress?.Report(new MixOptimizationProgress(44, "Stage B Gate", "Evaluating trellis arrangement against baseline mix score..."));
            beforeMixScore = ComputeNormalizedMixScore(
                request,
                phrases,
                trellis,
                analysisByTrack,
                useBaselineArrangement: true,
                instruments,
                tables,
                eventInstMap,
                dryTwinMap,
                sectionFtPtrsByChip,
                chipModels,
                multispeed,
                secPerRow,
                sampleRate,
                probeCache);
            var stageBScore = ComputeNormalizedMixScore(
                request,
                phrases,
                trellis,
                analysisByTrack,
                useBaselineArrangement: false,
                instruments,
                tables,
                eventInstMap,
                dryTwinMap,
                sectionFtPtrsByChip,
                chipModels,
                multispeed,
                secPerRow,
                sampleRate,
                probeCache);

            var stageBWinnerScore = stageBScore;
            if (request.BaselineAutotuneResult is { } baseRes && stageBScore.Total > beforeMixScore.Total + 0.005)
            {
                stageBWinnerScore = beforeMixScore;
                RollbackStageBToBaseline(
                    baseRes,
                    "Stage B arrangement reverted to baseline (stage-B mix score exceeded baseline); kept unnormalized SF2 loudness calibration.");
            }

            // Snapshot post-Stage-B state so Stage C regressions can roll back cleanly without losing Stage B gains.
            var preStageCInstruments = instruments.Select(i => i.Clone()).ToList();
            var preStageCTables = tables.Clone();
            var preStageCDryTwinMap = new Dictionary<int, Stage3Fx.DryTwinFallback>(dryTwinMap);
            var preStageCSectionFtPtrs = new Dictionary<int, int>(sectionFtPtrs);
            var preStageCSectionFtPtrsByChip = sectionFtPtrsByChip.ToDictionary(kv => kv.Key, kv => new Dictionary<int, int>(kv.Value));
            var preStageCEventInstMap = new Dictionary<int, int>(eventInstMap);
            var preStageCInstToTrack = new Dictionary<int, int>(instToTrack);
            var preStageCInstToChip = new Dictionary<int, int>(instToChip);

            if (!stageBRolledBack)
            {
                // Stage C1: Targeted Patch Polish
                progress?.Report(new MixOptimizationProgress(48, "Stage C1", "Polishing compromised & long-gate patches against SF2..."));
                var c1Stats = RunStageC1TargetedPolish(
                    request,
                    analysisByTrack,
                    compromised,
                    compromiseFilterByInst,
                    instToTrack,
                    instToChip,
                    eventInstMap,
                    chipAffinityMap,
                    sections,
                    instruments,
                    tables,
                    emitter,
                    chipModels,
                    multispeed,
                    sampleRate,
                    probeCache,
                    modifiedInstIds,
                    progress,
                    ct);
                c1PolishedCount = c1Stats.PolishedCount;
                c1LongGateFixed = c1Stats.LongGateFixedCount;

                ct.ThrowIfCancellationRequested();

                // Stage C2: Polyphonic Mix Filter & Joint Patch Co-Refinement
                progress?.Report(new MixOptimizationProgress(72, "Stage C2", "Refining polyphonic mix filters & lead/accompaniment separation..."));
                c2RefinedPhrases = RunStageC2PolyphonicCoRefinement(
                    request,
                    phrases,
                    trellis,
                    compromised,
                    dryTwinMap,
                    instToTrack,
                    instToChip,
                    eventInstMap,
                    chipAffinityMap,
                    sectionFtPtrsByChip,
                    sectionFtPtrs,
                    instruments,
                    tables,
                    emitter,
                    chipModels,
                    filterAllowed,
                    multispeed,
                    secPerRow,
                    sampleRate,
                    probeCache,
                    modifiedInstIds,
                    progress,
                    ct);

                if (filterAllowed)
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Report(new MixOptimizationProgress(88, "Stage C3", "Checking exclusive-filter voices for per-note attack sweeps..."));
                    RunStageC3PerNoteFilterSweeps(
                        request,
                        phrases,
                        trellis,
                        analysisByTrack,
                        dryTwinMap,
                        instToTrack,
                        instToChip,
                        eventInstMap,
                        chipAffinityMap,
                        sections,
                        instruments,
                        tables,
                        emitter,
                        chipModels,
                        multispeed,
                        sampleRate,
                        probeCache,
                        modifiedInstIds,
                        progress,
                        ct);
                }
            }

            void RunSf2LoudnessCalibration()
            {
                if (string.IsNullOrWhiteSpace(request.SoundFontPath) || !File.Exists(request.SoundFontPath))
                    return;
                var preCalibAdSr = new Dictionary<int, (byte Ad, byte Sr)>(instruments.Count);
                foreach (var ins in instruments)
                    preCalibAdSr[ins.Id] = (ins.Ad, ins.Sr);

                SidFontPostOptimizer.CalibrateTrackLoudnessAgainstSf2(
                    request.SoundFontPath,
                    request.ActiveCleanEvents,
                    request.PercEvents,
                    request.SecPerRow,
                    multispeed,
                    chipModels,
                    eventInstMap,
                    instruments,
                    tables,
                    dryTwinMap: dryTwinMap,
                    instToChip: instToChip,
                    chipMasterVolTimeline: chipMasterVolTimeline,
                    allowMasterVol: !request.NoMasterVol,
                    residualMasterVolOut: chipMasterVolTimeline,
                    barRows: request.BarRows);

                foreach (var ins in instruments)
                {
                    if (preCalibAdSr.TryGetValue(ins.Id, out var prev)
                        && (prev.Ad != ins.Ad || prev.Sr != ins.Sr))
                    {
                        modifiedInstIds.Add(ins.Id);
                    }
                }
            }

            // Evaluate Stage C against Stage B BEFORE loudness calibration (apples-to-apples pre-calibration
            // comparison) so loudness calibration shifts never trigger false Stage-C rollbacks.
            if (!stageBRolledBack)
            {
                ct.ThrowIfCancellationRequested();
                var postStageCPreCalibScore = ComputeNormalizedMixScore(
                    request,
                    phrases,
                    effectiveTrellis,
                    analysisByTrack,
                    useBaselineArrangement: false,
                    instruments,
                    tables,
                    eventInstMap,
                    dryTwinMap,
                    sectionFtPtrsByChip,
                    chipModels,
                    multispeed,
                    secPerRow,
                    sampleRate,
                    probeCache,
                    useBaselineInstruments: false);

                if (postStageCPreCalibScore.Total > stageBWinnerScore.Total + 0.005)
                {
                    instruments = preStageCInstruments;
                    tables = preStageCTables;
                    emitter = new TableEmitter(tables);
                    dryTwinMap = preStageCDryTwinMap;
                    sectionFtPtrs = preStageCSectionFtPtrs;
                    sectionFtPtrsByChip = preStageCSectionFtPtrsByChip;
                    eventInstMap = preStageCEventInstMap;
                    instToTrack = preStageCInstToTrack;
                    instToChip = preStageCInstToChip;
                    modifiedInstIds.Clear();
                    c1PolishedCount = 0;
                    c1LongGateFixed = 0;
                    c2RefinedPhrases = 0;
                }
            }

            // Snapshot pre-calibration state and verify calibration improves (or does not regress) the
            // normalized mix score, using the live chipMasterVolTimeline even after Stage-B rollback.
            var preCalibInstruments = instruments.Select(i => i.Clone()).ToList();
            var preCalibTables = tables.Clone();
            var preCalibVolTimeline = new Dictionary<(int ChipIdx, int Row), byte>(chipMasterVolTimeline);
            var preCalibModifiedIds = new HashSet<int>(modifiedInstIds);
            var preCalibScore = ComputeNormalizedMixScore(
                request,
                phrases,
                effectiveTrellis,
                analysisByTrack,
                useBaselineArrangement: stageBRolledBack,
                instruments,
                tables,
                eventInstMap,
                dryTwinMap,
                sectionFtPtrsByChip,
                chipModels,
                multispeed,
                secPerRow,
                sampleRate,
                probeCache,
                useBaselineInstruments: false,
                overrideMasterVolTimeline: chipMasterVolTimeline);

            // Run true unnormalized SF2 loudness calibration AFTER Stage C acceptance so peak-normalized
            // C1 polish never overwrites calibrated ADSR levels, C3 dry twins stay in lockstep,
            // per-chip 6581/8580 models and $D418 chip master volumes are accounted for, and
            // final afterMixScore / LUFS profiles reflect the calibrated mix.
            RunSf2LoudnessCalibration();

            ct.ThrowIfCancellationRequested();
            progress?.Report(new MixOptimizationProgress(92, "Finalize", "Evaluating normalized multi-criteria mix score (before vs after)..."));
            var postCalibScore = ComputeNormalizedMixScore(
                request,
                phrases,
                effectiveTrellis,
                analysisByTrack,
                useBaselineArrangement: stageBRolledBack,
                instruments,
                tables,
                eventInstMap,
                dryTwinMap,
                sectionFtPtrsByChip,
                chipModels,
                multispeed,
                secPerRow,
                sampleRate,
                probeCache,
                useBaselineInstruments: false,
                overrideMasterVolTimeline: chipMasterVolTimeline);

            if (postCalibScore.Total > preCalibScore.Total + 0.005)
            {
                instruments = preCalibInstruments;
                tables = preCalibTables;
                emitter = new TableEmitter(tables);
                chipMasterVolTimeline = preCalibVolTimeline;
                modifiedInstIds.Clear();
                foreach (int id in preCalibModifiedIds)
                    modifiedInstIds.Add(id);
                afterMixScore = preCalibScore;
            }
            else
            {
                afterMixScore = postCalibScore;
            }
        }
        else if (request.BaselineAutotuneResult is { } baseResTrellis
            && trellis.OptimizedMixLoss > trellis.BaselineMixLoss + 1e-6)
        {
            // Trellis-only monotonicity gate: never commit an arrangement whose own loss exceeds baseline.
            RollbackStageBToBaseline(
                baseResTrellis,
                "Stage B arrangement reverted to baseline (trellis mix loss exceeded baseline).");
        }

        // Re-measure LUFS profiles for all modified (and newly exported) instruments.
        progress?.Report(new MixOptimizationProgress(94, "Finalize", "Re-measuring LUFS loudness profiles & assembling report..."));
        if (NativeDsp.IsAvailable())
        {
            ReprofileInstruments(
                modifiedInstIds,
                request.ActiveCleanEvents,
                eventInstMap,
                instToChip,
                chipAffinityMap,
                sections,
                instruments,
                tables,
                chipModels,
                multispeed,
                secPerRow,
                lufsProfiles,
                progress);
        }

        sw.Stop();

        double beforeLoss;
        double afterLoss;
        if (beforeMixScore is not null && afterMixScore is not null)
        {
            beforeLoss = Math.Round(beforeMixScore.Total, 4);
            afterLoss = Math.Round(afterMixScore.Total, 4);
        }
        else
        {
            double normScale = Math.Max(1.0, phrases.Count);
            beforeLoss = Math.Round(1.0 - Math.Exp(-Math.Max(0.0, effectiveTrellis.BaselineMixLoss) / normScale), 4);
            afterLoss = Math.Round(1.0 - Math.Exp(-Math.Max(0.0, effectiveTrellis.OptimizedMixLoss) / normScale), 4);
        }

        var summaryLines = BuildSummaryLines(
            canRunSf2,
            sw.Elapsed.TotalSeconds,
            phrases.Count,
            effectiveTrellis,
            unifiedSubVariants,
            durationOverrunFlagged,
            c1PolishedCount,
            c1LongGateFixed,
            c2RefinedPhrases,
            comboSuggestions.Count,
            beforeLoss,
            afterLoss);
        if (stageBRolledBack && stageBRollbackReason is not null)
            summaryLines.Add(stageBRollbackReason);

        var report = new MixOptimizationReport
        {
            RanWithSf2 = canRunSf2,
            ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 3),
            ResolvedFilterConflicts = effectiveTrellis.ResolvedFilterConflicts,
            ChipVolumeAdjustments = effectiveTrellis.ChipVolumeAdjustments,
            TierChanges = effectiveTrellis.TierChanges,
            UnifiedSubVariants = unifiedSubVariants,
            BeforeMixLoss = beforeLoss,
            AfterMixLoss = afterLoss,
            BeforeMixScore = beforeMixScore,
            AfterMixScore = afterMixScore,
            ComboSuggestions = comboSuggestions,
            SummaryLines = summaryLines,
        };

        var phraseDecisions = effectiveTrellis.PhraseDecisions
            .Select(d => new ProjectMixPhraseDecision
            {
                StartRow = d.StartRow,
                EndRow = d.EndRow,
                TrackTiers = new Dictionary<int, string>(d.TrackTiers),
                ChipFtPtrs = sectionFtPtrsByChip.ToDictionary(
                    kv => kv.Key,
                    kv => kv.Value.GetValueOrDefault(d.PhraseIndex, 0)),
                ChipMasterVols = new Dictionary<int, byte>(d.ChipMasterVols),
            })
            .ToList();

        var layer = new ProjectMixOptimizationLayer
        {
            IsActive = true,
            AppliedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            Effort = request.Effort.ToString().ToLowerInvariant(),
            PhraseDecisions = phraseDecisions,
            Report = report,
        };

        var autotuneRes = new AutotuneResult
        {
            InstMap = instMap,
            EventInstMap = eventInstMap.Count > 0 ? eventInstMap : null,
            Sections = sections,
            ChipAffinityMap = chipAffinityMap.Count > 0 ? chipAffinityMap : null,
            SectionFtPtrs = sectionFtPtrs.Count > 0 ? sectionFtPtrs : null,
            SectionFtPtrsByChip = sectionFtPtrsByChip.Any(kv => kv.Value.Count > 0) ? sectionFtPtrsByChip : null,
            PercInstMap = request.BaselineAutotuneResult?.PercInstMap is not null
                ? new Dictionary<int, int>(request.BaselineAutotuneResult.PercInstMap)
                : null,
            LufsProfiles = lufsProfiles.Count > 0 ? lufsProfiles : null,
            DryTwinMap = dryTwinMap.Count > 0 ? dryTwinMap : null,
            ChipMasterVolTimeline = chipMasterVolTimeline.Count > 0 ? chipMasterVolTimeline : null,
            PhraseDryTwinTracksByChip = phraseDryTwinTracksByChip.Count > 0 ? phraseDryTwinTracksByChip : null,
        };

        progress?.Report(new MixOptimizationProgress(100, "Done", "Mix optimization complete."));

        return new MixOptimizationResult
        {
            AutotuneResult = autotuneRes,
            Instruments = instruments,
            Tables = tables,
            Layer = layer,
            Report = report,
            Phrases = phrases,
            TrackAnalyses = trackAnalyses,
            ArrangementDecisions = effectiveTrellis.PhraseDecisions,
            ComboSuggestions = comboSuggestions,
        };
    }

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

    private const int Gt2MaxTableRows = 255;

    private readonly record struct TrackInstCacheKey(
        int Track,
        string TierKind,
        string CellKey,
        bool ForceDry,
        string LayerLayoutKey,
        string FilterPolicyKey);

    private static unsafe int EstimateWtRows(in NativeSidGenome g) =>
        Math.Clamp((int)g.WtLen, 1, 16) + 1;

    private static unsafe int EstimatePtRows(in NativeSidGenome g) =>
        GenomeTables.GenomeUsesPulse(in g)
            ? (g.PtLen > 0 ? Math.Clamp((int)g.PtLen, 1, 16) + 1 : 4)
            : 0;

    private static int EstimateFtRows(in NativeFilterSpec f) =>
        f.FiltEnabled == 0
            ? 0
            : (f.FtLen > 0 ? Math.Clamp((int)f.FtLen, 1, 16) + 1 : (f.FiltStage2Delay > 0 ? 6 : 5));

    private static bool CanFitFilterRows(SongTables tables, in NativeFilterSpec f) =>
        f.FiltEnabled == 0 || tables.FtL.Count + EstimateFtRows(in f) <= Gt2MaxTableRows;

    private static bool CanFitGenomeAndFilter(SongTables tables, in NativeSidGenome g, in NativeFilterSpec f) =>
        tables.WtL.Count + EstimateWtRows(in g) <= Gt2MaxTableRows
        && tables.PtL.Count + EstimatePtRows(in g) <= Gt2MaxTableRows
        && CanFitFilterRows(tables, in f)
        && tables.StL.Count + ((g.VibDelay > 0 || g.HasVib != 0) ? 1 : 0) <= Gt2MaxTableRows;

    private static (
        List<(int R0, int R1)> Sections,
        Dictionary<int, int> EventInstMap,
        Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int> InstMap,
        Dictionary<(int SecId, string ProgKey), int> ChipAffinityMap,
        Dictionary<int, int> SectionFtPtrs,
        Dictionary<int, Dictionary<int, int>> SectionFtPtrsByChip,
        Dictionary<int, Stage3Fx.DryTwinFallback> DryTwinMap,
        Dictionary<(int ChipIdx, int Row), byte> ChipMasterVolTimeline,
        Dictionary<int, int> InstToTrack,
        Dictionary<int, int> InstToChip,
        Dictionary<int, (int ChipIdx, NativeFilterSpec CompromiseFilter)> CompromiseFilterByInst,
        Dictionary<int, CompromiseFlags> CompromisedReasons,
        Dictionary<(int ChipIdx, int SecId), HashSet<int>> PhraseDryTwinTracksByChip) MaterializeTrellisDecisions(
            MixOptimizationRequest request,
            IReadOnlyList<MusicalPhrase> phrases,
            ArrangementTrellisResult trellis,
            IReadOnlyDictionary<int, TrackAmbitusAnalysis> analysisByTrack,
            List<InstrumentDef> instruments,
            SongTables tables,
            TableEmitter emitter,
            string[] chipModels,
            bool filterAllowed,
            int multispeed)
    {
        int numSids = chipModels.Length;
        var sections = phrases.Select(p => (p.StartRow, p.EndRow)).ToList();
        if (sections.Count == 0)
            sections.Add((0, Math.Max(1, request.TotalRows)));

        var eventInstMap = request.BaselineAutotuneResult?.EventInstMap is not null
            ? new Dictionary<int, int>(request.BaselineAutotuneResult.EventInstMap)
            : new Dictionary<int, int>();
        var instMap = request.BaselineAutotuneResult?.InstMap is not null
            ? new Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int>(request.BaselineAutotuneResult.InstMap)
            : new Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int>();
        var chipAffinityMap = new Dictionary<(int SecId, string ProgKey), int>();
        var sectionFtPtrs = new Dictionary<int, int>();
        var sectionFtPtrsByChip = new Dictionary<int, Dictionary<int, int>>();
        for (int c = 0; c < numSids; c++)
            sectionFtPtrsByChip[c] = [];

        var dryTwinMap = request.BaselineAutotuneResult?.DryTwinMap is not null
            ? new Dictionary<int, Stage3Fx.DryTwinFallback>(request.BaselineAutotuneResult.DryTwinMap)
            : new Dictionary<int, Stage3Fx.DryTwinFallback>();
        var chipMasterVolTimeline = new Dictionary<(int ChipIdx, int Row), byte>();
        var instToTrack = new Dictionary<int, int>();
        var instToChip = new Dictionary<int, int>();
        var compromiseFilterByInst = new Dictionary<int, (int ChipIdx, NativeFilterSpec CompromiseFilter)>();
        var compromised = new Dictionary<int, CompromiseFlags>();
        var phraseDryTwinTracksByChip = new Dictionary<(int ChipIdx, int SecId), HashSet<int>>();

        void FlagCompromise(int instId, CompromiseFlags flag)
        {
            if (instId <= 0) return;
            compromised[instId] = compromised.GetValueOrDefault(instId) | flag;
        }

        // H5: Identify Progs shared by multiple tracks so track-disambiguated keys never collide and canonical keys pick lead.
        var tracksPerBaseProg = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        foreach (var ev in request.ActiveCleanEvents)
        {
            string bpk = BuildBaseProgKey(ev);
            if (!tracksPerBaseProg.TryGetValue(bpk, out var trkSet))
            {
                trkSet = [];
                tracksPerBaseProg[bpk] = trkSet;
            }
            trkSet.Add(ev.Trk);
        }
        var sharedBaseProgs = tracksPerBaseProg.Where(kv => kv.Value.Count > 1).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);

        // Remove stale baseline instMap entries for progKeys that the mix optimizer is replacing.
        var activeBaseKeys = tracksPerBaseProg.Keys.ToHashSet(StringComparer.Ordinal);
        if (instMap.Count > 0 && activeBaseKeys.Count > 0)
        {
            var staleKeys = instMap.Keys.Where(k => activeBaseKeys.Contains(k.ProgKey)).ToList();
            foreach (var sk in staleKeys)
                instMap.Remove(sk);
        }

        // Snapshot baseline per-note-filter flags before materialization so SharedCompromise never corrupts ExclusiveOwner.
        var baselinePerNoteFilter = new Dictionary<int, bool>(instruments.Count);
        for (int i = 0; i < instruments.Count; i++)
            baselinePerNoteFilter[instruments[i].Id] = instruments[i].IsPerNoteFilter;

        // C3: Cache exported/resolved instruments keyed by (Track, TierKind, CellKey, ForceDry, LayerLayoutKey, FilterPolicyKey).
        var trackTierInstCache = new Dictionary<TrackInstCacheKey, int>();
        var instClaimedKey = new Dictionary<int, TrackInstCacheKey>();
        var protectedBaselineIds = new HashSet<int>(request.BaselineAutotuneResult?.PercInstMap?.Values ?? Enumerable.Empty<int>());

        HashSet<int> CollectActiveInstIds()
        {
            var active = new HashSet<int>(protectedBaselineIds);
            foreach (int k in instClaimedKey.Keys) active.Add(k);
            foreach (int k in instToTrack.Keys) active.Add(k);
            foreach (int v in eventInstMap.Values) active.Add(v);
            foreach (var kv in dryTwinMap)
            {
                active.Add(kv.Key);
                active.Add(kv.Value.DryInstId);
            }
            ExpandReferencedSubLayerInstIds(active, instruments);
            return active;
        }

        int CountActiveInstSlots() => CollectActiveInstIds().Count;

        double ResolveTrueDryDepCost(int trk, string cellKey, string tierKind, double fallbackCost)
        {
            if (request.SidFontStack is not null
                && analysisByTrack.TryGetValue(trk, out var trkAna)
                && SidFontCellKey.TryParse(cellKey, out string r, out string d, out string v, out string a))
            {
                SidFontEntry? entry = !string.IsNullOrWhiteSpace(trkAna.SidFontEntryId)
                    ? request.SidFontStack.ResolveById(trkAna.SidFontEntryId, multispeed)?.Entry
                    : null;
                entry ??= request.SidFontStack.ResolveGmProgram(trkAna.DominantProgram, "mid", "long", "mid", "retrigger", multispeed)?.Entry;
                var cell = entry is not null ? SidFontStack.ResolveCell(entry, r, d, v, a)?.Cell : null;
                if (cell is not null)
                {
                    var dryTier = cell.Tiers.FirstOrDefault(t => string.Equals(t.Kind, SidFontTierKinds.Dry1v, StringComparison.OrdinalIgnoreCase));
                    var filtTier = cell.Tiers.FirstOrDefault(t => string.Equals(t.Kind, tierKind, StringComparison.OrdinalIgnoreCase))
                        ?? cell.Tiers.FirstOrDefault(t => string.Equals(t.Kind, SidFontTierKinds.Filtered1v, StringComparison.OrdinalIgnoreCase));
                    if (dryTier is not null && filtTier is not null)
                        return Math.Clamp((double)(dryTier.Loss - filtTier.Loss), 0.0, 4.0);
                }
            }
            return Math.Clamp(fallbackCost, 0.0, 4.0);
        }

        int? ExportWithReclaim(
            in NativeSidGenome genome,
            string name,
            int baseProg,
            NativeFilterSpec? perNoteFilter,
            bool is6581,
            int midiPitch)
        {
            // Count actually active post-pruner instrument slots (ignoring unused 1..71 classic slots).
            // Allow >63 up to byte.MaxValue here; TablePruner compacts >63 at .sng export.
            if (CountActiveInstSlots() < byte.MaxValue && instruments.Count < byte.MaxValue)
            {
                return GenomeTables.ExportGenomeAsInstrument(
                    instruments, tables, emitter, in genome, name, baseProg,
                    isPerc: false, perNoteFilter: perNoteFilter, is6581: is6581, midiPitch: midiPitch);
            }

            if (CountActiveInstSlots() >= byte.MaxValue)
                return null;

            // Reclaim an unreferenced baseline instrument slot when instruments.Count is near byte.MaxValue.
            var inUse = CollectActiveInstIds();

            int freeIdx = -1;
            for (int i = 0; i < instruments.Count; i++)
            {
                if (!inUse.Contains(instruments[i].Id))
                {
                    freeIdx = i;
                    break;
                }
            }
            if (freeIdx < 0)
                return null;

            var tmp = new List<InstrumentDef>(1);
            int? tmpId = GenomeTables.ExportGenomeAsInstrument(
                tmp, tables, emitter, in genome, name, baseProg,
                isPerc: false, perNoteFilter: perNoteFilter, is6581: is6581, midiPitch: midiPitch);
            if (tmpId is null || tmp.Count == 0)
                return null;

            var exported = tmp[0];
            exported.Id = freeIdx + 1;
            instruments[freeIdx] = exported;
            return exported.Id;
        }
        var trackEventsLookup = request.ActiveCleanEvents.GroupBy(e => e.Trk).ToDictionary(g => g.Key, g => g.ToList());

        static string BuildFilterPolicyKey(int trk, int[] layerChips, ArrangementPhraseDecision dec, bool forceDry)
        {
            if (forceDry)
                return "DRY";
            var parts = new string[layerChips.Length];
            for (int li = 0; li < layerChips.Length; li++)
            {
                int lc = layerChips[li];
                if (dec.ChipFilters.TryGetValue(lc, out var lcf))
                {
                    if (lcf.Policy == ChipFilterPolicy.SharedCompromise)
                        parts[li] = $"S:{lcf.FilterSpec.FiltMode:X2}:{lcf.FilterSpec.FiltCutoff:X2}:{lcf.FilterSpec.FiltRes:X2}";
                    else if (lcf.Policy == ChipFilterPolicy.ExclusiveOwnerPlusDryTwins && lcf.DryTwinTrackIndices.Contains(trk))
                        parts[li] = "D";
                    else
                        parts[li] = "P";
                }
                else
                {
                    parts[li] = "P";
                }
            }
            return string.Join("|", parts);
        }

        int ResolveOrExportTrackTierInstrument(
            int trk,
            string tierKind,
            string cellKey,
            int[] layerChips,
            ArrangementPhraseDecision dec,
            bool forceDry)
        {
            if (request.UseLoadedInstrumentsOnly
                && cellKey.StartsWith("loaded:", StringComparison.Ordinal)
                && int.TryParse(cellKey.AsSpan(7), NumberStyles.Integer, CultureInfo.InvariantCulture, out int loadedInstId)
                && loadedInstId >= 1 && loadedInstId <= instruments.Count)
            {
                instToTrack.TryAdd(loadedInstId, trk);
                instToChip.TryAdd(loadedInstId, layerChips[0]);
                return loadedInstId;
            }
            string layoutKey = forceDry ? layerChips[0].ToString(CultureInfo.InvariantCulture) : string.Join(",", layerChips);
            string filterPolicyKey = BuildFilterPolicyKey(trk, layerChips, dec, forceDry);
            var ck = new TrackInstCacheKey(trk, tierKind, cellKey, forceDry, layoutKey, filterPolicyKey);
            if (trackTierInstCache.TryGetValue(ck, out int cached))
                return cached;

            bool layer0SharedCompromise = !forceDry
                && dec.ChipFilters.TryGetValue(layerChips[0], out var cf0)
                && cf0.Policy == ChipFilterPolicy.SharedCompromise;

            // Check if an existing baseline instrument for this track already satisfies this exact cache key.
            if (trackEventsLookup.TryGetValue(trk, out var trkEvs))
            {
                foreach (var ev in trkEvs)
                {
                    if (eventInstMap.TryGetValue(ev.Id, out int existingId)
                        && existingId >= 1 && existingId <= instruments.Count)
                    {
                        var existing = instruments[existingId - 1];
                        bool isLayered = (existing.ExtraLayers is { Count: > 0 }) || existing.DualLayerInstId > 0;
                        bool origPerNoteFilt = baselinePerNoteFilter.GetValueOrDefault(existingId, existing.IsPerNoteFilter);

                        if (instClaimedKey.TryGetValue(existingId, out var claimedCk) && claimedCk != ck)
                            continue;

                        if (!forceDry
                            && !layer0SharedCompromise
                            && layerChips.Length <= 1
                            && string.Equals(existing.SidFontTierKind, tierKind, StringComparison.OrdinalIgnoreCase)
                            && (string.IsNullOrWhiteSpace(existing.SidFontCellKey) || string.Equals(existing.SidFontCellKey, cellKey, StringComparison.OrdinalIgnoreCase)))
                        {
                            trackTierInstCache[ck] = existingId;
                            instClaimedKey[existingId] = ck;
                            instToTrack.TryAdd(existingId, trk);
                            instToChip.TryAdd(existingId, layerChips[0]);
                            return existingId;
                        }

                        // C3: Never return a 2V/3V layered instrument as a Dry1v fallback twin.
                        if (forceDry && !origPerNoteFilt && !existing.IsPerNoteFilter && !isLayered)
                        {
                            trackTierInstCache[ck] = existingId;
                            instClaimedKey[existingId] = ck;
                            instToTrack.TryAdd(existingId, trk);
                            instToChip.TryAdd(existingId, layerChips[0]);
                            return existingId;
                        }
                    }
                }
            }

            if (CountActiveInstSlots() >= byte.MaxValue || instruments.Count >= byte.MaxValue)
            {
                // Reuse baseline instrument once the byte-indexed instrument space is full.
                if (trackEventsLookup.TryGetValue(trk, out var fallbackEvs))
                {
                    foreach (var ev in fallbackEvs)
                    {
                        if (eventInstMap.TryGetValue(ev.Id, out int fbId) && fbId >= 1)
                        {
                            instToTrack.TryAdd(fbId, trk);
                            instToChip.TryAdd(fbId, layerChips[0]);
                            return fbId;
                        }
                    }
                }
                return 0;
            }

            analysisByTrack.TryGetValue(trk, out var analysis);
            SidFontEntry? entry = null;
            if (request.SidFontStack is not null && analysis is not null)
            {
                if (!string.IsNullOrWhiteSpace(analysis.SidFontEntryId))
                    entry = request.SidFontStack.ResolveById(analysis.SidFontEntryId, multispeed)?.Entry;
                entry ??= request.SidFontStack.ResolveGmProgram(analysis.DominantProgram, "mid", "long", "mid", "retrigger", multispeed)?.Entry;
            }

            if (entry is not null && analysis is not null
                && SidFontCellKey.TryParse(cellKey, out string r, out string d, out string v, out string a))
            {
                var cell = SidFontStack.ResolveCell(entry, r, d, v, a)?.Cell;
                if (cell is not null)
                {
                    string targetKind = forceDry ? SidFontTierKinds.Dry1v : tierKind;
                    string[] targetChipModels = forceDry
                        ? [chipModels[Math.Clamp(layerChips[0], 0, numSids - 1)]]
                        : layerChips.Select(ci => chipModels[Math.Clamp(ci, 0, numSids - 1)]).ToArray();
                    if (targetChipModels.Length == 0)
                        targetChipModels = chipModels;

                    bool IsCompatibleHealthyTier(SidFontTier t) =>
                        t.Layers.Count > 0
                        && !SidFontArchive.TierHasNoWaveform(t)
                        && !SidFontAutotuneHook.IsUnexportableRingSyncTier(t)
                        && ArrangementTrellisOptimizer.IsTierCompatibleWithChipModels(t, targetChipModels);

                    bool IsEligibleFallback(SidFontTier t)
                    {
                        if (!IsCompatibleHealthyTier(t))
                            return false;
                        if (!filterAllowed && t.NeedsFilter)
                            return false;
                        if (!request.Layering && t.Voices > 1)
                            return false;
                        bool isCross = t.Kind is SidFontTierKinds.CrossSid2v or SidFontTierKinds.CrossSid3v || t.Chips.Count > 1;
                        return !isCross || t.Layers.Count <= Math.Max(1, layerChips.Length);
                    }

                    var tier = cell.Tiers.Where(t => IsCompatibleHealthyTier(t) && string.Equals(t.Kind, targetKind, StringComparison.OrdinalIgnoreCase)).OrderBy(t => t.Loss).FirstOrDefault()
                        ?? (forceDry
                            ? cell.Tiers.Where(t => IsCompatibleHealthyTier(t) && !t.NeedsFilter && t.Voices == 1).OrderBy(t => t.Loss).FirstOrDefault()
                                ?? cell.Tiers.Where(t => IsCompatibleHealthyTier(t) && !t.NeedsFilter).OrderBy(t => t.Voices).ThenBy(t => t.Loss).FirstOrDefault()
                            : cell.Tiers.Where(IsEligibleFallback).OrderBy(t => t.Loss).FirstOrDefault());

                    if (tier is { Layers.Count: > 0 })
                    {
                        var layer0 = tier.Layers[0];
                        var g0 = layer0.ResolveGenome();
                        var f0 = (!forceDry && !layer0SharedCompromise && filterAllowed && tier.NeedsFilter)
                            ? layer0.ResolveFilter()
                            : default;
                        if (f0.FiltEnabled != 0 && (f0.FiltVoiceMask & 0x07) == 0)
                            f0 = f0 with { FiltVoiceMask = 0x01 };
                        bool is6581 = layer0.Chip.Contains("6581", StringComparison.OrdinalIgnoreCase);

                        if (CanFitGenomeAndFilter(tables, in g0, in f0))
                        {
                            int? newIdOpt = ExportWithReclaim(
                                in g0,
                                $"{(forceDry ? "Dry" : "SF")} {entry.Name}",
                                entry.GmProgram ?? 0,
                                f0.FiltEnabled != 0 ? f0 : null,
                                is6581,
                                analysis.MedianPitch);

                            if (newIdOpt is { } newId)
                            {
                                var newInst = instruments[newId - 1];
                                newInst.PrimaryLayerVol = layer0.LayerVol;
                                newInst.SidFontEntryId = entry.Id;
                                newInst.SidFontCellKey = cellKey;
                                newInst.SidFontTierKind = forceDry ? SidFontTierKinds.Dry1v : tier.Kind;
                                if (f0.FiltEnabled != 0 && f0.FiltEnvTicks == 0)
                                    newInst.IsPerNoteFilter = false;

                                if (layer0SharedCompromise)
                                {
                                    newInst.IsPerNoteFilter = false;
                                    newInst.FtPtr = 0;
                                }

                                instToChip[newId] = layerChips[0];

                                if (!forceDry && tier.Layers.Count > 1 && request.Layering)
                                {
                                    bool isCross = tier.Kind is SidFontTierKinds.CrossSid2v or SidFontTierKinds.CrossSid3v || tier.Chips.Count > 1;
                                    int ownChip = layerChips[0];
                                    var extra = new List<ExtraVoiceLayerSpec>(tier.Layers.Count - 1);
                                    List<(int SubId, int LayerChip)>? subFilteredLayers = null;
                                    for (int li = 1; li < tier.Layers.Count; li++)
                                    {
                                        if (CountActiveInstSlots() >= byte.MaxValue || instruments.Count >= byte.MaxValue)
                                            break;

                                        var sl = tier.Layers[li];
                                        var sg = sl.ResolveGenome();
                                        int layerChip = li < layerChips.Length
                                            ? layerChips[li]
                                            : (isCross ? (ownChip + li) % numSids : ownChip);
                                        bool hasSubCf = dec.ChipFilters.TryGetValue(layerChip, out var scf);
                                        bool subSharedCompromise = hasSubCf && scf!.Policy == ChipFilterPolicy.SharedCompromise;
                                        bool subDryTwin = hasSubCf
                                            && scf!.Policy == ChipFilterPolicy.ExclusiveOwnerPlusDryTwins
                                            && scf.DryTwinTrackIndices.Contains(trk);

                                        var sf = (filterAllowed && tier.NeedsFilter && !subSharedCompromise && !subDryTwin)
                                            ? sl.ResolveFilter()
                                            : default;
                                        if (sf.FiltEnabled != 0 && (sf.FiltVoiceMask & 0x07) == 0)
                                            sf = sf with { FiltVoiceMask = 0x01 };
                                        bool s6581 = sl.Chip.Contains("6581", StringComparison.OrdinalIgnoreCase);

                                        if (!CanFitGenomeAndFilter(tables, in sg, in sf))
                                            continue;

                                        int? subIdOpt = ExportWithReclaim(
                                            in sg,
                                            $"SL{li} {entry.Name}",
                                            entry.GmProgram ?? 0,
                                            sf.FiltEnabled != 0 ? sf : null,
                                            s6581,
                                            analysis.MedianPitch);
                                        if (subIdOpt is { } subId)
                                        {
                                            var subInst = instruments[subId - 1];
                                            subInst.PrimaryLayerVol = sl.LayerVol;
                                            subInst.SidFontEntryId = entry.Id;
                                            subInst.SidFontCellKey = cellKey;
                                            subInst.SidFontTierKind = tier.Kind;
                                            if (sf.FiltEnabled != 0 && sf.FiltEnvTicks == 0)
                                                subInst.IsPerNoteFilter = false;
                                            if (subSharedCompromise)
                                            {
                                                subInst.IsPerNoteFilter = false;
                                                subInst.FtPtr = 0;
                                                FlagCompromise(subId, CompromiseFlags.FilterCompromise);
                                                compromiseFilterByInst[subId] = (layerChip, scf!.FilterSpec);
                                            }
                                            if (dec.ChipVolMismatchLoss.GetValueOrDefault(layerChip, 0.0) > 1e-4)
                                                FlagCompromise(subId, CompromiseFlags.ChipVolMismatch);

                                            instToTrack[subId] = trk;
                                            instToChip[subId] = layerChip;

                                            if (subInst.IsPerNoteFilter)
                                            {
                                                subFilteredLayers ??= [];
                                                subFilteredLayers.Add((subId, layerChip));
                                            }

                                            int chipOffset = isCross
                                                ? (layerChip - ownChip + numSids) % numSids
                                                : 0;
                                            extra.Add(new ExtraVoiceLayerSpec(subId, isCross, chipOffset, sl.DetuneCents, sl.LayerVol));
                                        }
                                    }
                                    if (extra.Count > 0)
                                    {
                                        newInst.ExtraLayers = extra;
                                        newInst.DualLayerInstId = extra[0].InstId;
                                    }
                                    if (subFilteredLayers is not null)
                                    {
                                        foreach (var (subId, subChip) in subFilteredLayers)
                                        {
                                            if (dryTwinMap.ContainsKey(subId))
                                                continue;
                                            int subDryId = ResolveOrExportTrackTierInstrument(trk, SidFontTierKinds.Dry1v, cellKey, [subChip], dec, forceDry: true);
                                            if (subDryId > 0 && subDryId != subId && subDryId <= instruments.Count
                                                && !instruments[subDryId - 1].IsPerNoteFilter && instruments[subDryId - 1].FtPtr == 0)
                                            {
                                                double subDepCost = ResolveTrueDryDepCost(trk, cellKey, tierKind, fallbackCost: 0.10);
                                                dryTwinMap[subId] = new Stage3Fx.DryTwinFallback(subDryId, subDepCost);
                                            }
                                        }
                                    }
                                }

                                trackTierInstCache[ck] = newId;
                                instClaimedKey[newId] = ck;
                                instToTrack[newId] = trk;
                                return newId;
                            }
                        }
                    }
                }
            }

            // Fallback: reuse or clone baseline instrument (cloning when forceDry or when SharedCompromise isolates it).
            if (trackEventsLookup.TryGetValue(trk, out var evList))
            {
                foreach (var ev in evList)
                {
                    if (eventInstMap.TryGetValue(ev.Id, out int baseIid) && baseIid >= 1 && baseIid <= instruments.Count)
                    {
                        var baseDef = instruments[baseIid - 1];
                        bool baseInUseElsewhere = instClaimedKey.TryGetValue(baseIid, out var existingClaim) && existingClaim != ck;
                        if (!forceDry && !layer0SharedCompromise && !baseInUseElsewhere)
                        {
                            if (string.Equals(tierKind, SidFontTierKinds.Dry1v, StringComparison.OrdinalIgnoreCase)
                                && string.IsNullOrWhiteSpace(baseDef.SidFontTierKind)
                                && !baseDef.IsPerNoteFilter
                                && baseDef.FtPtr == 0)
                            {
                                baseDef.SidFontTierKind = SidFontTierKinds.Dry1v;
                            }
                            trackTierInstCache[ck] = baseIid;
                            instClaimedKey[baseIid] = ck;
                            instToTrack.TryAdd(baseIid, trk);
                            instToChip.TryAdd(baseIid, layerChips[0]);
                            return baseIid;
                        }

                        var (bg, bf, _, _) = GenomeTables.ReadGenomeDetailed(baseDef, tables, multispeed);
                        var cloneFilter = (forceDry || layer0SharedCompromise) ? default : bf;
                        if (cloneFilter.FiltEnabled != 0 && (cloneFilter.FiltVoiceMask & 0x07) == 0)
                            cloneFilter = cloneFilter with { FiltVoiceMask = 0x01 };
                        bool c6581 = chipModels[Math.Clamp(layerChips[0], 0, numSids - 1)].Contains("6581", StringComparison.OrdinalIgnoreCase);

                        if (CanFitGenomeAndFilter(tables, in bg, in cloneFilter))
                        {
                            string prefix = forceDry ? "Dry" : (layer0SharedCompromise ? "Cmp" : "Var");
                            int? cloneIdOpt = ExportWithReclaim(
                                in bg,
                                $"{prefix} {baseDef.Name}" is { Length: > 15 } s ? s[..15] : $"{prefix} {baseDef.Name}",
                                baseDef.BaseProg ?? 0,
                                perNoteFilter: cloneFilter.FiltEnabled != 0 ? cloneFilter : null,
                                is6581: c6581,
                                midiPitch: analysis?.MedianPitch ?? 60);
                            if (cloneIdOpt is { } cloneId)
                            {
                                var cloneDef = instruments[cloneId - 1];
                                cloneDef.PrimaryLayerVol = baseDef.PrimaryLayerVol;
                                cloneDef.SidFontEntryId = baseDef.SidFontEntryId;
                                cloneDef.SidFontCellKey = cellKey;
                                cloneDef.SidFontTierKind = forceDry ? SidFontTierKinds.Dry1v : tierKind;
                                trackTierInstCache[ck] = cloneId;
                                instClaimedKey[cloneId] = ck;
                                instToTrack[cloneId] = trk;
                                instToChip[cloneId] = layerChips[0];
                                return cloneId;
                            }
                        }

                        if (!forceDry && !baseInUseElsewhere)
                        {
                            trackTierInstCache[ck] = baseIid;
                            instClaimedKey[baseIid] = ck;
                            instToTrack.TryAdd(baseIid, trk);
                            instToChip.TryAdd(baseIid, layerChips[0]);
                            return baseIid;
                        }
                    }
                }
            }

            return 0;
        }

        var prevMasterVolByChip = new Dictionary<int, byte>();
        for (int c = 0; c < numSids; c++)
            prevMasterVolByChip[c] = 15;

        var writtenGlobalInstMapKeys = new HashSet<(string ProgKey, string ShortOrLong)>();

        void MaterializePhraseEvent(QuantizedEvent ev, int pIdx, MusicalPhrase phrase, ArrangementPhraseDecision dec, bool isLeadForSharedProg)
        {
            if (!dec.TrackTiers.TryGetValue(ev.Trk, out string? tierKind))
                return;

            int primaryChip = dec.TrackPrimaryChips.GetValueOrDefault(ev.Trk, 0);
            int[] layerChips = dec.TrackLayerChips.TryGetValue(ev.Trk, out var lc) && lc.Length > 0
                ? lc
                : [primaryChip];
            string cellKey = dec.TrackCellKeys.GetValueOrDefault(
                ev.Trk,
                analysisByTrack.TryGetValue(ev.Trk, out var an) ? an.UnifiedCellKey : "mid/long/mid/retrigger");

            string baseKey = BuildBaseProgKey(ev);
            bool isSharedProg = sharedBaseProgs.Contains(baseKey);
            string disambigKey = BuildDisambiguatedProgKey(ev, isSharedProg);

            chipAffinityMap[(pIdx, disambigKey)] = primaryChip;
            if (!isSharedProg || isLeadForSharedProg)
                chipAffinityMap[(pIdx, baseKey)] = primaryChip;

            int instId = ResolveOrExportTrackTierInstrument(ev.Trk, tierKind, cellKey, layerChips, dec, forceDry: false);
            if (instId <= 0)
                return;

            eventInstMap[ev.Id] = instId;
            string shortOrLong = (Math.Max(1, ev.R1 - ev.R0) * request.SecPerRow) < 0.45 ? "short" : "long";

            instMap[(pIdx, disambigKey, null, null, shortOrLong)] = instId;
            if (writtenGlobalInstMapKeys.Add((disambigKey, shortOrLong)))
                instMap[(null, disambigKey, null, null, shortOrLong)] = instId;

            if (!isSharedProg || isLeadForSharedProg)
            {
                instMap[(pIdx, baseKey, null, null, shortOrLong)] = instId;
                if (writtenGlobalInstMapKeys.Add((baseKey, shortOrLong)))
                    instMap[(null, baseKey, null, null, shortOrLong)] = instId;
            }

            if (dec.ChipVolMismatchLoss.GetValueOrDefault(primaryChip, 0.0) > 1e-4)
                FlagCompromise(instId, CompromiseFlags.ChipVolMismatch);

            if (analysisByTrack.TryGetValue(ev.Trk, out var trkAn))
            {
                if (trkAn.NeedsSeamPolish) FlagCompromise(instId, CompromiseFlags.SeamPolish);
                if (trkAn.NeedsLongGateCheck) FlagCompromise(instId, CompromiseFlags.LongGateOverrun);
            }

            if (dec.ChipFilters.TryGetValue(primaryChip, out var chipFilter))
            {
                if (chipFilter.Policy == ChipFilterPolicy.SharedCompromise)
                {
                    if (instId >= 1 && instId <= instruments.Count && instruments[instId - 1].IsPerNoteFilter)
                    {
                        var sharedIns = instruments[instId - 1];
                        sharedIns.IsPerNoteFilter = false;
                        sharedIns.FtPtr = 0;
                    }
                    FlagCompromise(instId, CompromiseFlags.FilterCompromise);
                    compromiseFilterByInst[instId] = (primaryChip, chipFilter.FilterSpec);
                }
                else if (chipFilter.Policy == ChipFilterPolicy.ExclusiveOwnerPlusDryTwins
                    && chipFilter.DryTwinTrackIndices.Contains(ev.Trk))
                {
                    if (!phraseDryTwinTracksByChip.TryGetValue((primaryChip, pIdx), out var dryTrkSet))
                    {
                        dryTrkSet = [];
                        phraseDryTwinTracksByChip[(primaryChip, pIdx)] = dryTrkSet;
                    }
                    dryTrkSet.Add(ev.Trk);

                    int dryId = ResolveOrExportTrackTierInstrument(ev.Trk, SidFontTierKinds.Dry1v, cellKey, [primaryChip], dec, forceDry: true);
                    if (dryId > 0 && dryId != instId)
                    {
                        double trueDep = ResolveTrueDryDepCost(ev.Trk, cellKey, tierKind, fallbackCost: 0.08);
                        dryTwinMap[instId] = new Stage3Fx.DryTwinFallback(dryId, trueDep);
                        FlagCompromise(dryId, CompromiseFlags.DryTwin);
                    }
                }
                else if (instId >= 1 && instId <= instruments.Count && instruments[instId - 1].IsPerNoteFilter && !dryTwinMap.ContainsKey(instId))
                {
                    int dryId = ResolveOrExportTrackTierInstrument(ev.Trk, SidFontTierKinds.Dry1v, cellKey, [primaryChip], dec, forceDry: true);
                    if (dryId > 0 && dryId != instId)
                    {
                        double trueDep = ResolveTrueDryDepCost(ev.Trk, cellKey, tierKind, fallbackCost: 0.08);
                        dryTwinMap[instId] = new Stage3Fx.DryTwinFallback(dryId, trueDep);
                    }
                }
            }
        }

        for (int pIdx = 0; pIdx < phrases.Count && pIdx < trellis.PhraseDecisions.Count; pIdx++)
        {
            var phrase = phrases[pIdx];
            var dec = trellis.PhraseDecisions[pIdx];

            // Dynamic $D418 Master Volume timeline per chip (skipped when NoMasterVol is enabled)
            if (!request.NoMasterVol)
            {
                foreach (var (chipIdx, vol) in dec.ChipMasterVols)
                {
                    byte clampedVol = Math.Clamp(vol, (byte)1, (byte)15);
                    if (prevMasterVolByChip[chipIdx] != clampedVol || (pIdx == 0 && clampedVol < 15))
                    {
                        chipMasterVolTimeline[(chipIdx, phrase.StartRow)] = clampedVol;
                        prevMasterVolByChip[chipIdx] = clampedVol;
                    }
                }
            }

            // Section Filters per chip (only for SharedCompromise; ExclusiveOwner/DryTwin chips keep $D417 per-owner without routing dry voices)
            foreach (var (chipIdx, cf) in dec.ChipFilters)
            {
                if (cf.Policy == ChipFilterPolicy.SharedCompromise && cf.FilterSpec.FiltEnabled != 0)
                {
                    bool is6581 = chipModels[Math.Clamp(chipIdx, 0, numSids - 1)].Contains("6581", StringComparison.OrdinalIgnoreCase);
                    var fSpec = cf.FilterSpec;
                    if ((fSpec.FiltVoiceMask & 0x07) == 0)
                        fSpec = fSpec with { FiltVoiceMask = 0x07 };
                    if (CanFitFilterRows(tables, in fSpec))
                    {
                        int ftPtr = emitter.AppendFilterProgram(tables, in fSpec, is6581);
                        if (ftPtr > 0)
                        {
                            sectionFtPtrsByChip[chipIdx][pIdx] = ftPtr;
                            if (chipIdx == 0)
                                sectionFtPtrs[pIdx] = ftPtr;
                        }
                    }
                }
            }

            // Determine highest-prominence track per shared baseProgKey in this phrase
            var leadTrackForBaseProg = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (int trk in phrase.ActiveTrackIndices.OrderByDescending(t => phrase.TrackProminence.GetValueOrDefault(t, 0.0)).ThenBy(t => t))
            {
                if (phrase.TrackAmbitus.TryGetValue(trk, out var amb))
                {
                    foreach (var ev in phrase.Events)
                    {
                        if (ev.Trk == trk && ev.R0 >= phrase.StartRow && ev.R0 < phrase.EndRow)
                        {
                            leadTrackForBaseProg.TryAdd(BuildBaseProgKey(ev), trk);
                            break;
                        }
                    }
                    _ = amb;
                }
            }

            // H5: Assign each event ONLY to the phrase containing its R0 (note-on) so boundary-spanning notes are never overwritten.
            foreach (var ev in phrase.Events)
            {
                if (ev.R0 < phrase.StartRow || ev.R0 >= phrase.EndRow)
                    continue;
                string bpk = BuildBaseProgKey(ev);
                bool isLead = !sharedBaseProgs.Contains(bpk) || leadTrackForBaseProg.GetValueOrDefault(bpk, ev.Trk) == ev.Trk;
                MaterializePhraseEvent(ev, pIdx, phrase, dec, isLead);
            }
        }

        // Fallback for any trailing event whose R0 sits outside all phrase [StartRow, EndRow) spans.
        if (phrases.Count > 0 && trellis.PhraseDecisions.Count > 0)
        {
            int lastPIdx = Math.Min(phrases.Count, trellis.PhraseDecisions.Count) - 1;
            var lastPhrase = phrases[lastPIdx];
            var lastDec = trellis.PhraseDecisions[lastPIdx];
            foreach (var ev in request.ActiveCleanEvents)
            {
                if (!eventInstMap.ContainsKey(ev.Id))
                    MaterializePhraseEvent(ev, lastPIdx, lastPhrase, lastDec, isLeadForSharedProg: false);
            }
        }

        // Emit explicit 0x90 0x00 FTBL bypass for any chip that uses filters in some phrases and bypasses in others.
        for (int c = 0; c < numSids; c++)
        {
            if (sectionFtPtrsByChip[c].Count == 0)
                continue;
            int bypassPtr = emitter.AppendFilterBypass(tables);
            if (bypassPtr <= 0)
                continue;
            for (int pIdx = 0; pIdx < phrases.Count; pIdx++)
            {
                if (!sectionFtPtrsByChip[c].ContainsKey(pIdx))
                {
                    // Emit bypass only for Bypass (or unmapped) phrases; ExclusiveOwner / ExclusiveOwnerPlusDryTwins
                    // phrases manage their own per-owner $D417 filter via origInstFp in Stage3Fx.
                    bool shouldBypass = pIdx >= trellis.PhraseDecisions.Count
                        || !trellis.PhraseDecisions[pIdx].ChipFilters.TryGetValue(c, out var cf)
                        || cf.Policy == ChipFilterPolicy.Bypass;
                    if (!shouldBypass)
                        continue;
                    sectionFtPtrsByChip[c][pIdx] = bypassPtr;
                    if (c == 0)
                        sectionFtPtrs[pIdx] = bypassPtr;
                }
            }
        }

        return (
            sections,
            eventInstMap,
            instMap,
            chipAffinityMap,
            sectionFtPtrs,
            sectionFtPtrsByChip,
            dryTwinMap,
            chipMasterVolTimeline,
            instToTrack,
            instToChip,
            compromiseFilterByInst,
            compromised,
            phraseDryTwinTracksByChip);
    }

    private static unsafe (int PolishedCount, int LongGateFixedCount) RunStageC1TargetedPolish(
        MixOptimizationRequest request,
        IReadOnlyDictionary<int, TrackAmbitusAnalysis> analysisByTrack,
        IReadOnlyDictionary<int, CompromiseFlags> compromisedReasons,
        IReadOnlyDictionary<int, (int ChipIdx, NativeFilterSpec CompromiseFilter)> compromiseFilterByInst,
        IReadOnlyDictionary<int, int> instToTrack,
        IReadOnlyDictionary<int, int> instToChip,
        IReadOnlyDictionary<int, int> eventInstMap,
        IReadOnlyDictionary<(int SecId, string ProgKey), int> chipAffinityMap,
        IReadOnlyList<(int R0, int R1)> sections,
        List<InstrumentDef> instruments,
        SongTables tables,
        TableEmitter emitter,
        string[] chipModels,
        int multispeed,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> probeCache,
        HashSet<int> modifiedInstIds,
        IProgress<MixOptimizationProgress>? progress,
        CancellationToken ct)
    {
        if (compromisedReasons.Count == 0 || string.IsNullOrWhiteSpace(request.SoundFontPath))
            return (0, 0);

        uint iterations = request.Effort switch
        {
            MixOptimizationEffort.Fast => 28u,
            MixOptimizationEffort.Standard => 64u,
            _ => 96u,
        };

        var searchOpts = SearchOptionsPresets.Get(
            request.Effort == MixOptimizationEffort.Thorough ? AutotuneEffort.Normal : AutotuneEffort.Fast).Options;
        searchOpts.EnableGreenfield = 0;
        searchOpts.EnableAnalyticalSeeds = 0;
        searchOpts.Restarts = request.Effort == MixOptimizationEffort.Fast ? (byte)1 : (byte)2;
        searchOpts.Population = request.Effort == MixOptimizationEffort.Fast ? (byte)4 : (byte)8;
        searchOpts.EnableCoordPolish = 1;

        int polishedCount = 0;
        int longGateFixedCount = 0;

        var c1Targets = compromisedReasons
            .Where(kv => kv.Value != CompromiseFlags.None && kv.Key >= 1 && kv.Key <= instruments.Count)
            .OrderBy(kv => kv.Key)
            .ToList();

        for (int c1Idx = 0; c1Idx < c1Targets.Count; c1Idx++)
        {
            var (instId, flags) = c1Targets[c1Idx];
            ct.ThrowIfCancellationRequested();
            if (!instToTrack.TryGetValue(instId, out int trk) || !analysisByTrack.TryGetValue(trk, out var analysis))
                continue;

            var inst = instruments[instId - 1];
            int pct = 48 + (int)Math.Round(23.0 * c1Idx / Math.Max(1, c1Targets.Count));
            progress?.Report(new MixOptimizationProgress(pct, "Stage C1", $"Patch {c1Idx + 1}/{c1Targets.Count}: {inst.Name}"));
            int chipIdx = instToChip.TryGetValue(instId, out int mappedChip)
                ? mappedChip
                : ResolveInstrumentChip(instId, request.ActiveCleanEvents, eventInstMap, instToChip, chipAffinityMap, sections);

            var (seedGenome, seedFilter, _, _) = GenomeTables.ReadGenomeDetailed(inst, tables, multispeed);
            if ((flags & CompromiseFlags.DryTwin) != 0)
            {
                seedFilter = default;
            }
            else if ((flags & CompromiseFlags.FilterCompromise) != 0
                && compromiseFilterByInst.TryGetValue(instId, out var compInfo))
            {
                // H3: Optimize FilterCompromise patch under the chip's EXACT compromise FilterSpec from dec.ChipFilters!
                chipIdx = compInfo.ChipIdx;
                seedFilter = compInfo.CompromiseFilter;
            }

            bool is6581 = chipModels[Math.Clamp(chipIdx, 0, chipModels.Length - 1)].Contains("6581", StringComparison.OrdinalIgnoreCase);
            byte chipFlag = is6581 ? (byte)1 : (byte)0;

            // Build probes across [MinPitch, MedianPitch, MaxPitch] at real velocity + optional long-gate tail probe.
            var probePitches = new List<int>(4) { analysis.MinPitch, analysis.MedianPitch, analysis.MaxPitch };
            var distinctPitches = probePitches.Distinct().ToList();
            var refWavs = new List<float[]>(distinctPitches.Count + 1);
            var samples = new List<NativeNoteSample>(distinctPitches.Count + 1);

            float baseGate = (float)Math.Clamp(analysis.MedianGateSec, 0.12, 1.50);
            int vel = Math.Clamp(analysis.MedianVelocity, 1, 127);
            // MedianDyn already reflects MIDI velocity + CC7 + CC11; avoid double-multiplying by (vel / 127).
            float velDyn = (float)Math.Clamp(analysis.MedianDyn, 0.20, 1.0);

            foreach (int pitch in distinctPitches)
            {
                float[] wav = RenderSf2Cached(request.SoundFontPath, analysis.DominantProgram, pitch, baseGate, vel, false, sampleRate, probeCache);
                if (wav.Length > 0)
                {
                    refWavs.Add(wav);
                    samples.Add(new NativeNoteSample { MidiPitch = pitch, GateSec = baseGate, VelocityDyn = velDyn });
                }
            }

            // Duration-Overrun Guard: explicit long-gate probe at TargetMaxGateSec
            bool hasLongGateProbe = (flags & CompromiseFlags.LongGateOverrun) != 0 && analysis.TargetMaxGateSec > 0.4;
            if (hasLongGateProbe)
            {
                float longGate = (float)Math.Clamp(analysis.TargetMaxGateSec, 0.5, 3.5);
                float[] longWav = RenderSf2Cached(request.SoundFontPath, analysis.DominantProgram, analysis.MedianPitch, longGate, vel, false, sampleRate, probeCache);
                if (longWav.Length > 0)
                {
                    refWavs.Add(longWav);
                    samples.Add(new NativeNoteSample { MidiPitch = analysis.MedianPitch, GateSec = longGate, VelocityDyn = velDyn });
                    seedGenome.MaxGateSec = longGate;
                }
            }

            if (refWavs.Count == 0)
                continue;

            var instSearchOpts = searchOpts;
            if (hasLongGateProbe)
            {
                // Allow analytical SF2 envelope seeding when a short-gate cell must be verified on sustained gates
                // so the optimizer derives physically matching ADSR directly from the SF2 audio reference.
                instSearchOpts.EnableAnalyticalSeeds = 1;
                instSearchOpts.Restarts = Math.Max((byte)2, instSearchOpts.Restarts);
            }

            var sampleArr = samples.ToArray();
            using var batch = new NativeDsp.PinnedWaveBatch(refWavs);
            fixed (float** ppWavs = batch.Ptrs)
            fixed (nuint* pLens = batch.Lens)
            fixed (NativeNoteSample* pSamples = sampleArr)
            {
                int rc = NativeDsp.chipforge_optimize_instrument_ex(
                    ppWavs,
                    pLens,
                    pSamples,
                    (nuint)batch.Count,
                    in seedGenome,
                    in seedFilter,
                    iterations,
                    0x51D0_0001uL ^ (uint)(instId * 7919 + trk * 101),
                    1,
                    sampleRate,
                    chipFlag,
                    multispeed,
                    (float)request.Brightness,
                    out var bestGenome,
                    out float initLoss,
                    out float bestLoss,
                    in instSearchOpts);

                if (rc == 0 && float.IsFinite(bestLoss) && bestLoss < initLoss - 1e-4f)
                {
                    NativeFilterSpec instFilter = (flags & (CompromiseFlags.DryTwin | CompromiseFlags.FilterCompromise)) != 0
                        ? default
                        : seedFilter;
                    if (!CanFitGenomeAndFilter(tables, in bestGenome, in instFilter))
                        continue;

                    ApplyGenomeUpdateToInstrument(inst, tables, emitter, in bestGenome, in instFilter, is6581, analysis.MedianPitch);
                    modifiedInstIds.Add(instId);
                    polishedCount++;
                    if (hasLongGateProbe)
                        longGateFixedCount++;
                }
            }
        }

        return (polishedCount, longGateFixedCount);
    }

    private static unsafe int RunStageC2PolyphonicCoRefinement(
        MixOptimizationRequest request,
        IReadOnlyList<MusicalPhrase> phrases,
        ArrangementTrellisResult trellis,
        IReadOnlyDictionary<int, CompromiseFlags> compromisedReasons,
        Dictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        Dictionary<int, int> instToTrack,
        Dictionary<int, int> instToChip,
        Dictionary<int, int> eventInstMap,
        IReadOnlyDictionary<(int SecId, string ProgKey), int> chipAffinityMap,
        Dictionary<int, Dictionary<int, int>> sectionFtPtrsByChip,
        Dictionary<int, int> sectionFtPtrs,
        List<InstrumentDef> instruments,
        SongTables tables,
        TableEmitter emitter,
        string[] chipModels,
        bool filterAllowed,
        int multispeed,
        double secPerRow,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> probeCache,
        HashSet<int> modifiedInstIds,
        IProgress<MixOptimizationProgress>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.SoundFontPath) || phrases.Count == 0)
            return 0;

        int maxPhrases = request.Effort switch
        {
            MixOptimizationEffort.Fast => 4,
            MixOptimizationEffort.Standard => 8,
            _ => 12,
        };

        // Pick up to 2 excerpts per unique active-track signature, prioritizing dense polyphonic phrases.
        var bySigCount = new Dictionary<string, int>(StringComparer.Ordinal);
        var selectedPhrases = new List<MusicalPhrase>();

        foreach (var ph in phrases
            .Where(p => p.ActiveTrackIndices.Count >= 2)
            .OrderByDescending(p => p.ActiveTrackIndices.Count)
            .ThenByDescending(p => p.Events.Count))
        {
            string sig = string.Join(",", ph.ActiveTrackIndices);
            int seen = bySigCount.GetValueOrDefault(sig, 0);
            if (seen >= 2)
                continue;
            bySigCount[sig] = seen + 1;
            selectedPhrases.Add(ph);
            if (selectedPhrases.Count >= maxPhrases)
                break;
        }

        if (selectedPhrases.Count == 0)
            return 0;

        var dryTwinIdSet = new HashSet<int>(dryTwinMap.Values.Select(v => v.DryInstId));
        var instPhrases = BuildInstrumentPhraseMap(
            phrases,
            eventInstMap,
            instruments,
            dryTwinMap,
            request.BaselineAutotuneResult?.PercInstMap,
            request.BaselineAutotuneResult?.DryTwinMap);

        int refinedPhrases = 0;

        for (int phIdx = 0; phIdx < selectedPhrases.Count; phIdx++)
        {
            var phrase = selectedPhrases[phIdx];
            ct.ThrowIfCancellationRequested();
            int pct = 72 + (int)Math.Round(15.0 * phIdx / Math.Max(1, selectedPhrases.Count));
            progress?.Report(new MixOptimizationProgress(pct, "Stage C2", $"Polyphonic phrase {phIdx + 1}/{selectedPhrases.Count} ({phrase.ActiveTrackIndices.Count} tracks)"));
            if (phrase.Index < 0 || phrase.Index >= trellis.PhraseDecisions.Count)
                continue;
            var dec = trellis.PhraseDecisions[phrase.Index];

            // C5: Collect ALL layer voices (Layer 0 + ExtraLayers SL1/SL2) on their actual target chips.
            var chipPlacements = new Dictionary<int, List<(int TrackIndex, int InstId, byte LayerVol, int LayerIndex)>>();
            foreach (int trk in phrase.ActiveTrackIndices)
            {
                var repEv = phrase.Events.FirstOrDefault(e => e.Trk == trk && e.R0 >= phrase.StartRow && e.R0 < phrase.EndRow)
                    ?? phrase.Events.FirstOrDefault(e => e.Trk == trk);
                if (repEv is null || !eventInstMap.TryGetValue(repEv.Id, out int instId) || instId < 1 || instId > instruments.Count)
                    continue;

                var inst = instruments[instId - 1];
                int[] layerChips = dec.TrackLayerChips.TryGetValue(trk, out var lc) && lc.Length > 0
                    ? lc
                    : [dec.TrackPrimaryChips.GetValueOrDefault(trk, 0)];

                int chip0 = Math.Clamp(layerChips[0], 0, chipModels.Length - 1);
                if (!chipPlacements.TryGetValue(chip0, out var list0))
                {
                    list0 = [];
                    chipPlacements[chip0] = list0;
                }
                list0.Add((trk, instId, Math.Clamp(inst.PrimaryLayerVol, (byte)1, (byte)15), 0));

                if (inst.ExtraLayers is { Count: > 0 } extraLayers)
                {
                    for (int ei = 0; ei < extraLayers.Count; ei++)
                    {
                        var spec = extraLayers[ei];
                        if (spec.InstId < 1 || spec.InstId > instruments.Count)
                            continue;
                        int targetChip = (ei + 1) < layerChips.Length
                            ? Math.Clamp(layerChips[ei + 1], 0, chipModels.Length - 1)
                            : (spec.CrossChip ? (chip0 + Math.Max(1, spec.TargetChipOffset)) % chipModels.Length : chip0);

                        if (!chipPlacements.TryGetValue(targetChip, out var listSub))
                        {
                            listSub = [];
                            chipPlacements[targetChip] = listSub;
                        }
                        byte sVol = Math.Clamp(spec.LayerVol > 0 ? spec.LayerVol : instruments[spec.InstId - 1].PrimaryLayerVol, (byte)1, (byte)15);
                        listSub.Add((trk, spec.InstId, sVol, ei + 1));
                    }
                }
            }

            bool phraseImproved = false;

            foreach (var (chipIdx, placements) in chipPlacements)
            {
                int distinctTracksOnChip = placements.Select(p => p.TrackIndex).Distinct().Count();
                if (distinctTracksOnChip < 2 && placements.Count < 2)
                    continue;

                bool is6581 = chipModels[Math.Clamp(chipIdx, 0, chipModels.Length - 1)].Contains("6581", StringComparison.OrdinalIgnoreCase);
                byte chipFlag = is6581 ? (byte)1 : (byte)0;
                byte chipMasterVol = dec.ChipMasterVols.GetValueOrDefault(chipIdx, (byte)15);
                var cf = dec.ChipFilters.TryGetValue(chipIdx, out var chipFDec)
                    ? chipFDec
                    : new ChipFilterDecision(ChipFilterPolicy.Bypass, null, default, []);
                var chipFilter = cf.Policy != ChipFilterPolicy.Bypass ? cf.FilterSpec : default;

                var voices = new List<PolyVoiceState>(placements.Count);
                var trackRefScaled = new Dictionary<int, float[]>();

                foreach (var (trk, rawInstId, layerVol, layerIdx) in placements)
                {
                    var stats = phrase.TrackAmbitus[trk];
                    int effInstId = rawInstId;
                    if (layerIdx == 0
                        && cf.Policy == ChipFilterPolicy.ExclusiveOwnerPlusDryTwins
                        && cf.DryTwinTrackIndices.Contains(trk)
                        && dryTwinMap.TryGetValue(rawInstId, out var dtFb)
                        && dtFb.DryInstId >= 1 && dtFb.DryInstId <= instruments.Count)
                    {
                        effInstId = dtFb.DryInstId;
                    }

                    var inst = instruments[effInstId - 1];
                    var (g, f, _, _) = GenomeTables.ReadGenomeDetailed(inst, tables, multispeed);
                    float gate = (float)Math.Clamp(stats.MedianGateSec, 0.20, 0.85);
                    int vel = Math.Clamp(stats.MedianVel, 1, 127);
                    float dyn = (float)Math.Clamp(stats.MedianDyn, 0.20, 1.0);
                    float[] refWav = RenderSf2Cached(
                        request.SoundFontPath, stats.DominantProgram, stats.MedianPitch, gate, vel, stats.IsLegatoDominant, sampleRate, probeCache);
                    if (refWav.Length == 0)
                        continue;

                    if (!trackRefScaled.ContainsKey(trk))
                    {
                        // Prefer unnormalized SF2 probe (true preset gain + Vel/CC7/CC11) for polyphonic mix balance;
                        // fall back to normalized probe scaled by CC7/CC11 only when raw SF2 is unavailable.
                        float[] rawMixRef = NativeDsp.RenderSf2ProbeRaw(
                            request.SoundFontPath,
                            [stats.DominantProgram],
                            stats.MedianPitch,
                            gate,
                            gate + 0.25f,
                            sampleRate,
                            isPerc: false,
                            vel,
                            stats.MedianCc7,
                            stats.MedianCc11);
                        if (rawMixRef.Length > 0)
                        {
                            trackRefScaled[trk] = rawMixRef;
                        }
                        else
                        {
                            float fallbackGain = (float)Math.Clamp((stats.MedianCc7 / 127.0) * (stats.MedianCc11 / 127.0), 0.10, 1.0);
                            var scaled = new float[refWav.Length];
                            for (int i = 0; i < refWav.Length; i++)
                                scaled[i] = refWav[i] * fallbackGain;
                            trackRefScaled[trk] = scaled;
                        }
                    }

                    bool isExplicitDry = FilterMaskAndCoherencePrimitives.IsExplicitlyDryInstrument(
                        effInstId, inst, origInstFp: null, dryTwinIds: dryTwinIdSet);
                    bool isCompromisedFilt = (compromisedReasons.GetValueOrDefault(effInstId) & CompromiseFlags.FilterCompromise) != 0;
                    bool usesChipFilter = cf.Policy switch
                    {
                        ChipFilterPolicy.Bypass => !isExplicitDry && chipFilter.FiltEnabled != 0,
                        ChipFilterPolicy.SharedCompromise => !isExplicitDry
                            && (inst.IsPerNoteFilter || isCompromisedFilt || chipFilter.FiltEnabled != 0),
                        _ => !isExplicitDry && cf.OwnerTrackIndex == trk,
                    };

                    voices.Add(new PolyVoiceState
                    {
                        TrackIndex = trk,
                        InstId = effInstId,
                        Inst = inst,
                        LayerIndex = layerIdx,
                        IsExplicitDry = isExplicitDry,
                        Stats = stats,
                        Genome = g,
                        Filter = f,
                        RefWav = refWav,
                        Sample = new NativeNoteSample { MidiPitch = stats.MedianPitch, GateSec = gate, VelocityDyn = dyn },
                        Prominence = Math.Max(0.05, phrase.TrackProminence.GetValueOrDefault(trk, 1.0 / Math.Max(1, distinctTracksOnChip))),
                        LayerVol = layerVol,
                        UsesChipFilter = usesChipFilter,
                        IsSharedCompromiseVoice = isCompromisedFilt,
                    });
                }

                if (voices.Count < 2 || trackRefScaled.Count == 0)
                    continue;

                // C5: Sum SF2 references at their true SF2 loudness (no TrackProminence multiplication/double-counting).
                int maxMixLen = trackRefScaled.Values.Max(w => w.Length);
                var polyRefMix = new float[maxMixLen];
                foreach (var trkRef in trackRefScaled.Values)
                {
                    for (int i = 0; i < trkRef.Length; i++)
                        polyRefMix[i] += trkRef[i];
                }

                double sumVoiceProm = voices.Sum(v => v.Prominence);
                bool isBypassSynthesis = cf.Policy == ChipFilterPolicy.Bypass && chipFilter.FiltEnabled == 0;

                double EvaluateCurrentObjective(in NativeFilterSpec testFilter)
                {
                    double voiceLossWeighted = 0.0;
                    var renderedVoices = new List<float[]>(voices.Count);
                    foreach (var v in voices)
                    {
                        // C5: Apply active testFilter to EVERY voice routed through the chip filter (including SharedCompromise).
                        bool voiceUsesTestFilter = testFilter.FiltEnabled != 0
                            && !v.IsExplicitDry
                            && (isBypassSynthesis || v.UsesChipFilter);
                        // Single-voice native synthesis emulates voice 0 (bit 0x01); remap active voice bit for DSP parity.
                        var appliedFilt = voiceUsesTestFilter
                            ? testFilter with { FiltVoiceMask = (byte)(testFilter.FiltVoiceMask | 0x01) }
                            : (v.Filter.FiltEnabled != 0 && !v.IsExplicitDry
                                ? v.Filter with { FiltVoiceMask = (byte)(v.Filter.FiltVoiceMask | 0x01) }
                                : v.Filter);
                        float singleLoss = NativeDsp.EvalGenomeLoss(
                            [v.RefWav],
                            [v.Sample],
                            in v.Genome,
                            in appliedFilt,
                            sampleRate,
                            is6581,
                            multispeed,
                            voicesMode: 1,
                            brightness: (float)request.Brightness);
                        voiceLossWeighted += (v.Prominence / Math.Max(1e-6, sumVoiceProm)) * singleLoss;

                        float[] synth = SynthesizeVoiceMono(
                            in v.Genome, in appliedFilt, v.Sample.MidiPitch, v.Sample.GateSec, v.Sample.VelocityDyn,
                            sampleRate, chipFlag, multispeed, v.LayerVol);
                        renderedVoices.Add(synth);
                    }

                    double polyLoss = ComputePolyphonicMixLoss(
                        polyRefMix, renderedVoices, voices, trackRefScaled, chipMasterVol, sampleRate, is6581);
                    return 0.55 * polyLoss + 0.45 * voiceLossWeighted;
                }

                double curObjective = EvaluateCurrentObjective(in chipFilter);
                double bestObjective = curObjective;
                var bestFilter = chipFilter;

                // 1. Filter neighborhood refinement (existing filter +-8..16, res +-1, mode; or LP synthesis on Bypass)
                bool hasNonDryVoice = voices.Any(v => !v.IsExplicitDry);
                if (filterAllowed && hasNonDryVoice && (chipFilter.FiltEnabled != 0 || isBypassSynthesis))
                {
                    var filteredChipVoices = isBypassSynthesis
                        ? voices.Where(v => !v.IsExplicitDry).ToList()
                        : voices.Where(v => v.UsesChipFilter).ToList();
                    if (filteredChipVoices.Count > 0)
                    {
                        var filterCandidates = isBypassSynthesis
                            ? BuildPolyLpSectionFilterNeighborhood(is6581)
                            : BuildFilterNeighborhood(chipFilter, is6581);
                        var topCandidates = RankFilterNeighborhoodViaNativeGrid(
                            filteredChipVoices,
                            filterCandidates,
                            sampleRate,
                            chipFlag,
                            multispeed,
                            (float)request.Brightness,
                            maxKeep: isBypassSynthesis ? 8 : 6);

                        foreach (var candF in topCandidates)
                        {
                            double score = EvaluateCurrentObjective(in candF);
                            if (score < bestObjective)
                            {
                                bestObjective = score;
                                bestFilter = candF;
                            }
                        }

                        double minGain = isBypassSynthesis ? 0.004 : 1e-4;
                        if (curObjective - bestObjective >= minGain && CanFitFilterRows(tables, in bestFilter))
                        {
                            if (cf.Policy == ChipFilterPolicy.SharedCompromise || isBypassSynthesis)
                            {
                                int newFtPtr = emitter.AppendFilterProgram(tables, in bestFilter, is6581);
                                if (newFtPtr > 0)
                                {
                                    sectionFtPtrsByChip[chipIdx][phrase.Index] = newFtPtr;
                                    if (chipIdx == 0)
                                        sectionFtPtrs[phrase.Index] = newFtPtr;
                                    chipFilter = bestFilter;
                                    curObjective = bestObjective;
                                    phraseImproved = true;
                                }
                            }
                            else if (cf.OwnerTrackIndex is { } ownerTrk)
                            {
                                int? emittedFtPtr = null;
                                bool anyOwnerMutated = false;
                                foreach (var ov in voices)
                                {
                                    if (ov.TrackIndex != ownerTrk || ov.IsSharedCompromiseVoice || ov.IsExplicitDry || !ov.UsesChipFilter)
                                        continue;

                                    bool canMutate = TryPrepareMutableInstrumentForPhrase(
                                        ov,
                                        chipIdx,
                                        phrase,
                                        phrases,
                                        trellis,
                                        voices,
                                        in ov.Genome,
                                        in ov.Filter,
                                        in ov.Genome,
                                        in bestFilter,
                                        curObjective - bestObjective,
                                        request,
                                        instruments,
                                        dryTwinMap,
                                        instToTrack,
                                        instToChip,
                                        eventInstMap,
                                        instPhrases,
                                        chipModels,
                                        multispeed,
                                        secPerRow,
                                        sampleRate,
                                        probeCache);
                                    if (!canMutate)
                                        continue;

                                    emittedFtPtr ??= emitter.AppendFilterProgram(tables, in bestFilter, is6581);
                                    if (emittedFtPtr > 0)
                                    {
                                        ov.Filter = bestFilter;
                                        ov.Inst.FtPtr = emittedFtPtr.Value;
                                        modifiedInstIds.Add(ov.InstId);
                                        anyOwnerMutated = true;
                                    }
                                }

                                if (anyOwnerMutated)
                                {
                                    chipFilter = bestFilter;
                                    curObjective = bestObjective;
                                    phraseImproved = true;
                                }
                            }
                        }
                    }
                }

                // 2. Joint Patch Co-Refinement moves across Lead, Accompaniment, and Bass
                var leadVoice = voices.OrderByDescending(v => v.Stats.IsMelodyRole ? 1 : 0).ThenByDescending(v => v.Prominence).First();
                foreach (var v in voices)
                {
                    var origGenome = v.Genome;
                    var bestVoiceGenome = origGenome;
                    double bestMoveObj = curObjective;

                    bool isLead = v.TrackIndex == leadVoice.TrackIndex;
                    var candidateGenomes = BuildJointPatchMoves(in origGenome, in leadVoice.Genome, v.Stats.IsBassRole, v.Sample.GateSec, isLeadVoice: isLead);
                    foreach (var candG in candidateGenomes)
                    {
                        v.Genome = candG;
                        double moveObj = EvaluateCurrentObjective(in chipFilter);
                        if (moveObj < bestMoveObj - 1e-4)
                        {
                            bestMoveObj = moveObj;
                            bestVoiceGenome = candG;
                        }
                    }

                    if (bestMoveObj < curObjective - 1e-4)
                    {
                        // Preserve SharedCompromise IsPerNoteFilter=false / FtPtr=0 invariant on write-back.
                        var appliedF = v.IsSharedCompromiseVoice
                            ? default
                            : ((v.Inst.IsPerNoteFilter && chipFilter.FiltEnabled != 0) ? chipFilter : v.Filter);
                        if (CanFitGenomeAndFilter(tables, in bestVoiceGenome, in appliedF)
                            && TryPrepareMutableInstrumentForPhrase(
                                v,
                                chipIdx,
                                phrase,
                                phrases,
                                trellis,
                                voices,
                                in origGenome,
                                in v.Filter,
                                in bestVoiceGenome,
                                in appliedF,
                                curObjective - bestMoveObj,
                                request,
                                instruments,
                                dryTwinMap,
                                instToTrack,
                                instToChip,
                                eventInstMap,
                                instPhrases,
                                chipModels,
                                multispeed,
                                secPerRow,
                                sampleRate,
                                probeCache))
                        {
                            v.Genome = bestVoiceGenome;
                            v.Filter = appliedF;
                            ApplyGenomeUpdateToInstrument(v.Inst, tables, emitter, in bestVoiceGenome, in appliedF, is6581, v.Stats.MedianPitch);
                            modifiedInstIds.Add(v.InstId);
                            curObjective = bestMoveObj;
                            phraseImproved = true;
                        }
                        else
                        {
                            v.Genome = origGenome;
                        }
                    }
                    else
                    {
                        v.Genome = origGenome;
                    }
                }
            }

            if (phraseImproved)
                refinedPhrases++;
        }

        // Ensure any chip that gained its first section filter in Stage C2 emits explicit 0x90 0x00 bypass
        // for unfiltered phrases so $D417 never leaks across phrase boundaries.
        for (int c = 0; c < chipModels.Length; c++)
        {
            if (!sectionFtPtrsByChip.TryGetValue(c, out var chipFtMap)
                || chipFtMap.Count == 0
                || chipFtMap.Count >= phrases.Count)
            {
                continue;
            }
            int bypassPtr = emitter.AppendFilterBypass(tables);
            if (bypassPtr <= 0)
                continue;
            for (int pIdx = 0; pIdx < phrases.Count; pIdx++)
            {
                if (!chipFtMap.ContainsKey(pIdx))
                {
                    // Never overwrite ExclusiveOwner/SharedCompromise phrases with bypassPtr; only backfill explicit Bypass phrases.
                    bool shouldBypass = pIdx >= trellis.PhraseDecisions.Count
                        || !trellis.PhraseDecisions[pIdx].ChipFilters.TryGetValue(c, out var cfPol)
                        || cfPol.Policy == ChipFilterPolicy.Bypass;
                    if (!shouldBypass)
                        continue;
                    chipFtMap[pIdx] = bypassPtr;
                    if (c == 0)
                        sectionFtPtrs[pIdx] = bypassPtr;
                }
            }
        }

        _ = chipAffinityMap;
        return refinedPhrases;
    }

    /// <summary>
    /// Step 2e: Searches for descending per-note filter attack sweeps (~40-140 ms) on
    /// harmonically rich instruments that gained exclusive single-voice $D417 filter ownership
    /// in at least one phrase, adopting only on clear loss improvement (&gt;= 0.004).
    /// </summary>
    private static unsafe void RunStageC3PerNoteFilterSweeps(
        MixOptimizationRequest request,
        List<MusicalPhrase> phrases,
        ArrangementTrellisResult trellis,
        Dictionary<int, TrackAmbitusAnalysis> analysisByTrack,
        Dictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        Dictionary<int, int> instToTrack,
        Dictionary<int, int> instToChip,
        Dictionary<int, int> eventInstMap,
        Dictionary<(int SecId, string ProgKey), int> chipAffinityMap,
        List<(int R0, int R1)> sections,
        List<InstrumentDef> instruments,
        SongTables tables,
        TableEmitter emitter,
        string[] chipModels,
        int multispeed,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> probeCache,
        HashSet<int> modifiedInstIds,
        IProgress<MixOptimizationProgress>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.SoundFontPath) || !File.Exists(request.SoundFontPath))
            return;

        var dryTwinIds = new HashSet<int>(dryTwinMap.Values.Select(v => v.DryInstId));
        var exclusiveFilterTracks = new HashSet<int>();

        for (int pIdx = 0; pIdx < phrases.Count && pIdx < trellis.PhraseDecisions.Count; pIdx++)
        {
            var dec = trellis.PhraseDecisions[pIdx];
            foreach (var cf in dec.ChipFilters.Values)
            {
                if (cf.Policy is ChipFilterPolicy.ExclusiveOwnerPlusDryTwins or ChipFilterPolicy.ExclusiveOwner
                    && cf.OwnerTrackIndex is { } ownerTrk)
                {
                    exclusiveFilterTracks.Add(ownerTrk);
                }
            }
        }

        if (exclusiveFilterTracks.Count == 0)
            return;

        var c3Targets = new List<(int InstId, TrackAmbitusAnalysis Analysis)>();
        for (int instId = 1; instId <= instruments.Count; instId++)
        {
            var inst = instruments[instId - 1];
            if (inst.IsPerNoteFilter || inst.IsSongLocalCombo || inst.IsChord || inst.IsAutotunedPerc || dryTwinIds.Contains(instId))
                continue;
            if (!instToTrack.TryGetValue(instId, out int trk) || !exclusiveFilterTracks.Contains(trk))
                continue;
            if (!analysisByTrack.TryGetValue(trk, out var analysis))
                continue;
            c3Targets.Add((instId, analysis));
        }

        for (int c3Idx = 0; c3Idx < c3Targets.Count; c3Idx++)
        {
            var (instId, analysis) = c3Targets[c3Idx];
            ct.ThrowIfCancellationRequested();
            var inst = instruments[instId - 1];
            int pct = 88 + (int)Math.Round(5.0 * c3Idx / Math.Max(1, c3Targets.Count));
            progress?.Report(new MixOptimizationProgress(pct, "Stage C3", $"Filter sweep {c3Idx + 1}/{c3Targets.Count}: {inst.Name}"));

            int chipIdx = instToChip.TryGetValue(instId, out int mappedChip)
                ? mappedChip
                : ResolveInstrumentChip(instId, request.ActiveCleanEvents, eventInstMap, instToChip, chipAffinityMap, sections);
            bool is6581 = chipModels[Math.Clamp(chipIdx, 0, chipModels.Length - 1)].Contains("6581", StringComparison.OrdinalIgnoreCase);
            byte chipFlag = is6581 ? (byte)1 : (byte)0;

            var (genome, curFilter, _, _) = GenomeTables.ReadGenomeDetailed(inst, tables, multispeed);
            byte steadyWave = genome.WtLen > 0 ? genome.WtWave[0] : genome.FirstWave;
            if ((steadyWave & 0x60) == 0 || genome.HasVib != 0 || curFilter.FiltEnvTicks > 0)
                continue;

            // Pre-allocation hardware-neutral mask; Stage3Fx.FilterSovereignty narrows to exact physical 1 << lc post-allocation.
            const byte activeMask = 0x07;

            var distinctPitches = new[] { analysis.MinPitch, analysis.MedianPitch, analysis.MaxPitch }.Distinct().ToList();
            float baseGate = (float)Math.Clamp(analysis.MedianGateSec, 0.12, 1.50);
            int vel = Math.Clamp(analysis.MedianVelocity, 1, 127);
            // MedianDyn already encodes velocity + CC7 + CC11; avoid double-multiplying.
            float velDyn = (float)Math.Clamp(analysis.MedianDyn, 0.20, 1.0);

            var refWavs = new List<float[]>(distinctPitches.Count);
            var samples = new List<NativeNoteSample>(distinctPitches.Count);
            foreach (int pitch in distinctPitches)
            {
                float[] wav = RenderSf2Cached(request.SoundFontPath, analysis.DominantProgram, pitch, baseGate, vel, false, sampleRate, probeCache);
                if (wav.Length > 0)
                {
                    refWavs.Add(wav);
                    samples.Add(new NativeNoteSample { MidiPitch = pitch, GateSec = baseGate, VelocityDyn = velDyn });
                }
            }
            if (refWavs.Count == 0)
                continue;

            var candidates = new List<NativeFilterSpec>(10)
            {
                curFilter.FiltEnabled != 0
                    ? curFilter
                    : new NativeFilterSpec { FiltEnabled = 0, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x80, FiltRes = 0, FiltVoiceMask = activeMask }
            };
            foreach (byte startCut in new byte[] { 0x90, 0xB8, 0xD8 })
            {
                foreach (sbyte step in new sbyte[] { -4, -8, -12 })
                {
                    candidates.Add(new NativeFilterSpec
                    {
                        FiltEnabled = 1,
                        FiltMode = Gt2Constants.FilterLp,
                        FiltCutoff = 0x30,
                        FiltRes = 2,
                        FiltVoiceMask = activeMask,
                        FiltEnvStart = startCut,
                        FiltEnvTicks = 12,
                        FiltEnvStep = step,
                    });
                }
            }

            var sampleArr = samples.ToArray();
            var genomes = Enumerable.Repeat(genome, refWavs.Count).ToArray();
            var evalGrid = candidates
                .Select(c => c.FiltEnabled != 0 ? c with { FiltVoiceMask = activeMask } : c)
                .ToArray();
            var losses = new float[evalGrid.Length];

            using var batch = new NativeDsp.PinnedWaveBatch(refWavs);
            fixed (float** ppWavs = batch.Ptrs)
            fixed (nuint* pLens = batch.Lens)
            fixed (NativeNoteSample* pSamples = sampleArr)
            fixed (NativeSidGenome* pGenomes = genomes)
            fixed (NativeFilterSpec* pGrid = evalGrid)
            fixed (float* pLosses = losses)
            {
                int rc = NativeDsp.chipforge_eval_filter_grid(
                    ppWavs,
                    pLens,
                    pSamples,
                    (nuint)batch.Count,
                    pGenomes,
                    (nuint)genomes.Length,
                    pGrid,
                    (nuint)evalGrid.Length,
                    sampleRate,
                    chipFlag,
                    multispeed,
                    1,
                    (float)request.Brightness,
                    pLosses);
                if (rc != 0)
                    continue;
            }

            float baseLoss = losses[0];
            int bestIdx = 0;
            float bestLoss = baseLoss;
            for (int ci = 1; ci < losses.Length; ci++)
            {
                // Mild Q-coloration regularizer matching Stage C2
                float qPen = 0.002f * Math.Max(0, candidates[ci].FiltRes - 2);
                float adjLoss = losses[ci] + qPen;
                if (adjLoss < bestLoss)
                {
                    bestLoss = adjLoss;
                    bestIdx = ci;
                }
            }

            if (bestIdx > 0 && bestLoss < baseLoss - 0.004f)
            {
                var bestSweep = candidates[bestIdx];
                if (CanFitFilterRows(tables, in bestSweep))
                {
                    int ftPtr = emitter.AppendFilterProgram(tables, in bestSweep, is6581, analysis.MedianPitch);
                    if (ftPtr > 0)
                    {
                        // Preserve a dry twin with true deprivation cost (baseLoss - bestLoss) before adding per-note filter
                        // so Stage C3 never creates an un-twinned dep=1.0 filter monopoly (including previously static FtPtr > 0).
                        if (!dryTwinMap.ContainsKey(instId) && !inst.IsPerNoteFilter)
                        {
                            var activeIds = new HashSet<int>(eventInstMap.Values);
                            foreach (var kv in dryTwinMap) { activeIds.Add(kv.Key); activeIds.Add(kv.Value.DryInstId); }
                            if (request.BaselineAutotuneResult?.PercInstMap is { } pMap)
                                foreach (int pid in pMap.Values) activeIds.Add(pid);
                            ExpandReferencedSubLayerInstIds(activeIds, instruments);
                            if (activeIds.Count < byte.MaxValue && instruments.Count < byte.MaxValue)
                            {
                                var dryClone = inst.Clone();
                                dryClone.Id = instruments.Count + 1;
                                dryClone.FtPtr = 0;
                                dryClone.IsPerNoteFilter = false;
                                dryClone.IsExplicitlyDryLayer = true;
                                dryClone.AutoVariantRule = null;
                                dryClone.BakedFromInstId = inst.BakedFromInstId > 0 ? inst.BakedFromInstId : inst.Id;
                                instruments.Add(dryClone);
                                instToTrack[dryClone.Id] = analysis.TrackIndex;
                                instToChip[dryClone.Id] = instToChip.GetValueOrDefault(instId, 0);
                                double trueDep = Math.Clamp((double)(baseLoss - bestLoss), 0.0, 4.0);
                                dryTwinMap[instId] = new Stage3Fx.DryTwinFallback(dryClone.Id, trueDep);
                            }
                        }

                        inst.IsPerNoteFilter = true;
                        inst.FtPtr = ftPtr;
                        modifiedInstIds.Add(instId);
                    }
                }
            }
        }
    }

    private sealed class PolyVoiceState
    {
        public int TrackIndex { get; init; }
        public int InstId { get; set; }
        public InstrumentDef Inst { get; set; } = null!;
        public int LayerIndex { get; init; }
        public bool IsExplicitDry { get; init; }
        public TrackAmbitusStats Stats { get; init; } = null!;
        public NativeSidGenome Genome;
        public NativeFilterSpec Filter;
        public float[] RefWav { get; init; } = [];
        public NativeNoteSample Sample { get; init; }
        public double Prominence { get; init; }
        public byte LayerVol { get; init; } = 15;
        public bool UsesChipFilter { get; init; }
        public bool IsSharedCompromiseVoice { get; init; }
    }

    private static List<NativeFilterSpec> BuildPolyLpSectionFilterNeighborhood(bool is6581)
    {
        byte[] cutoffs = is6581
            ? [0x48, 0x60, 0x78, 0x90, 0xA8, 0xC0, 0xD8]
            : [0x28, 0x40, 0x58, 0x70, 0x88, 0xA0, 0xB8, 0xD0];
        byte[] resonances = [0, 2, 4];

        var list = new List<NativeFilterSpec>(cutoffs.Length * resonances.Length);
        foreach (byte cut in cutoffs)
        {
            foreach (byte res in resonances)
            {
                list.Add(new NativeFilterSpec
                {
                    FiltEnabled = 1,
                    FiltMode = Gt2Constants.FilterLp,
                    FiltCutoff = cut,
                    FiltRes = res,
                    // Pre-allocation hardware-neutral mask; Stage3Fx.FilterSovereignty strips dry/percussion channels post-allocation.
                    FiltVoiceMask = 0x07,
                });
            }
        }
        return list;
    }

    private static List<NativeFilterSpec> BuildFilterNeighborhood(NativeFilterSpec center, bool is6581)
    {
        byte floor = is6581 ? (byte)0x34 : (byte)0x04;
        int[] cutOffsets = [-16, -8, 0, 8, 16];
        int[] resOffsets = [-1, 0, 1];
        byte[] modes = [Gt2Constants.FilterLp, Gt2Constants.FilterBp, Gt2Constants.FilterHp];

        var list = new List<NativeFilterSpec>(cutOffsets.Length * resOffsets.Length + 2);
        foreach (int dc in cutOffsets)
        {
            byte cut = (byte)Math.Clamp(center.FiltCutoff + dc, floor, 255);
            foreach (int dr in resOffsets)
            {
                byte res = (byte)Math.Clamp((center.FiltRes & 0x0F) + dr, 0, 15);
                list.Add(center with
                {
                    FiltEnabled = 1,
                    FiltCutoff = cut,
                    FiltRes = (byte)((center.FiltRes & 0xF0) | res),
                    FiltVoiceMask = 0x07,
                });
            }
        }

        // Also test mode alternatives at center cutoff
        foreach (byte m in modes)
        {
            if ((center.FiltMode & 0xF0) != m)
            {
                list.Add(center with
                {
                    FiltEnabled = 1,
                    FiltMode = m,
                    FiltVoiceMask = 0x07,
                });
            }
        }
        return list;
    }

    private static unsafe List<NativeFilterSpec> RankFilterNeighborhoodViaNativeGrid(
        List<PolyVoiceState> voices,
        List<NativeFilterSpec> candidates,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness,
        int maxKeep)
    {
        if (candidates.Count <= maxKeep || voices.Count == 0)
            return candidates;

        var refWavs = voices.Select(v => v.RefWav).ToList();
        var samples = voices.Select(v => v.Sample).ToArray();
        var genomes = voices.Select(v => v.Genome).ToArray();
        var evalGrid = candidates
            .Select(c => c.FiltEnabled != 0 ? c with { FiltVoiceMask = 0x07 } : c)
            .ToArray();
        var losses = new float[evalGrid.Length];

        using var batch = new NativeDsp.PinnedWaveBatch(refWavs);
        fixed (float** ppWavs = batch.Ptrs)
        fixed (nuint* pLens = batch.Lens)
        fixed (NativeNoteSample* pSamples = samples)
        fixed (NativeSidGenome* pGenomes = genomes)
        fixed (NativeFilterSpec* pGrid = evalGrid)
        fixed (float* pLosses = losses)
        {
            int rc = NativeDsp.chipforge_eval_filter_grid(
                ppWavs,
                pLens,
                pSamples,
                (nuint)batch.Count,
                pGenomes,
                (nuint)genomes.Length,
                pGrid,
                (nuint)evalGrid.Length,
                sampleRate,
                is6581,
                multispeed,
                1,
                brightness,
                pLosses);
            if (rc != 0)
                return candidates.Take(maxKeep).ToList();
        }

        return Enumerable.Range(0, evalGrid.Length)
            .OrderBy(i => losses[i])
            .Take(maxKeep)
            .Select(i => candidates[i])
            .ToList();
    }

    private static void ExpandReferencedSubLayerInstIds(HashSet<int> activeIds, List<InstrumentDef> instruments)
    {
        var queue = new Queue<int>(activeIds);
        while (queue.Count > 0)
        {
            int id = queue.Dequeue();
            if (id < 1 || id > instruments.Count)
                continue;
            var ins = instruments[id - 1];
            if (ins.DualLayerInstId is int dlId && dlId >= 1 && dlId <= instruments.Count && activeIds.Add(dlId))
                queue.Enqueue(dlId);
            if (ins.DrumLayerInstId is int drmId && drmId >= 1 && drmId <= instruments.Count && activeIds.Add(drmId))
                queue.Enqueue(drmId);
            if (ins.ExtraLayers is { Count: > 0 } extras)
            {
                foreach (var ex in extras)
                {
                    if (ex.InstId >= 1 && ex.InstId <= instruments.Count && activeIds.Add(ex.InstId))
                        queue.Enqueue(ex.InstId);
                }
            }
        }
    }

    internal static unsafe List<NativeSidGenome> BuildJointPatchMoves(
        in NativeSidGenome target,
        in NativeSidGenome lead,
        bool isBassRole,
        float gateSec,
        bool isLeadVoice = false)
    {
        var moves = new List<NativeSidGenome>(10);

        // 1. Sustain S +-1..2
        int curS = (target.Sr >> 4) & 0x0F;
        int curR = target.Sr & 0x0F;
        int[] sDeltas = [-2, -1, 1, 2];
        foreach (int ds in sDeltas)
        {
            int ns = Math.Clamp(curS + ds, 0, 15);
            if (ns != curS)
            {
                var g = target;
                g.Sr = (byte)((ns << 4) | curR);
                moves.Add(g);
            }
        }

        // 2. Release tightening when R >= 8 (reduces muddy tail bleed in dense polyphony)
        if (curR >= 8 && gateSec <= 0.65f)
        {
            var g = target;
            g.Sr = (byte)((curS << 4) | Math.Min(6, curR - 2));
            moves.Add(g);
        }

        if (!isLeadVoice)
        {
            byte targetWave = target.WtLen > 0 ? target.WtWave[0] : target.FirstWave;
            byte leadWave = lead.WtLen > 0 ? lead.WtWave[0] : lead.FirstWave;
            byte targetFam = (byte)(targetWave & 0xF0);
            byte leadFam = (byte)(leadWave & 0xF0);

            // 3. PW separation between Lead & Accompaniment when both use Pulse (0x40)
            if ((targetFam & 0x40) != 0 && (leadFam & 0x40) != 0)
            {
                int curPw = target.PtInit & 0x0FFF;
                int[] pwOffsets = [-0x180, 0x180];
                foreach (int dp in pwOffsets)
                {
                    int npw = Math.Clamp(curPw + dp, 0x0100, 0x0E80);
                    if (npw != curPw)
                    {
                        var g = target;
                        g.PtInit = (ushort)npw;
                        moves.Add(g);
                    }
                }
            }

            // 4. Waveform contrast if Lead & Accompaniment share identical waveform family
            if (targetFam == leadFam && target.WtLen > 0 && (targetWave & 0x80) == 0)
            {
                byte[] contrastWaves = isBassRole
                    ? [0x21, 0x41]
                    : [0x11, 0x41, 0x21];
                foreach (byte cw in contrastWaves)
                {
                    if ((cw & 0xF0) == targetFam)
                        continue;
                    var g = target;
                    g.WtWave[0] = (byte)(cw | (targetWave & 0x06));
                    if ((cw & 0x40) != 0 && g.PtInit == 0)
                        g.PtInit = 0x0600;
                    moves.Add(g);
                }
            }
        }

        return moves;
    }

    private static unsafe float[] SynthesizeVoiceMono(
        in NativeSidGenome genome,
        in NativeFilterSpec filter,
        int pitch,
        float gateSec,
        float velDyn,
        uint sampleRate,
        byte is6581,
        int multispeed,
        byte layerVol)
    {
        int cap = Math.Max(2048, (int)((gateSec + 0.35f) * sampleRate));
        var buf = new float[cap];
        fixed (float* pBuf = buf)
        {
            nuint written = NativeDsp.chipforge_synth_genome_raw(
                in genome,
                in filter,
                pitch,
                gateSec,
                velDyn,
                1,
                sampleRate,
                is6581,
                multispeed,
                1,
                pBuf,
                (nuint)buf.Length,
                out _);
            int len = Math.Clamp((int)written, 0, buf.Length);
            if (len == 0)
                return [];

            float gain = Math.Clamp(layerVol, (byte)1, (byte)15) / 15.0f;
            if (Math.Abs(gain - 1.0f) > 1e-4f)
            {
                for (int i = 0; i < len; i++)
                    buf[i] *= gain;
            }
            return len == buf.Length ? buf : buf[..len];
        }
    }

    private static double ComputePolyphonicMixLoss(
        float[] polyRefMix,
        List<float[]> renderedVoices,
        List<PolyVoiceState> voices,
        Dictionary<int, float[]> trackRefScaled,
        byte chipMasterVol,
        uint sampleRate,
        bool is6581 = false)
    {
        if (polyRefMix.Length == 0 || renderedVoices.Count == 0)
            return 1.0;

        int len = polyRefMix.Length;
        float masterGain = Math.Clamp(chipMasterVol, (byte)1, (byte)15) / 15.0f;

        // C5: 1:1 hardware-summed SID mix scaled by $D418 chip master volume (NO TrackProminence weighting!).
        var sidMix = new float[len];
        var sidByTrack = new Dictionary<int, float[]>(trackRefScaled.Count);
        for (int vi = 0; vi < renderedVoices.Count; vi++)
        {
            var rv = renderedVoices[vi];
            int trk = voices[vi].TrackIndex;
            if (!sidByTrack.TryGetValue(trk, out var trkBuf))
            {
                trkBuf = new float[len];
                sidByTrack[trk] = trkBuf;
            }
            int n = Math.Min(len, rv.Length);
            for (int i = 0; i < n; i++)
            {
                float s = rv[i] * masterGain;
                sidMix[i] += s;
                trkBuf[i] += s;
            }
        }

        // Measure raw RMS, peak, and DC offset BEFORE unit-RMS normalization,
        // accounting for the 1.9 dB 6581 vs 8580 hardware calibration offset.
        double chipCalGain = is6581
            ? Math.Pow(10.0, (LoudnessProfiler.CalibrationOffset6581Db - LoudnessProfiler.CalibrationOffset8580Db) / 20.0)
            : 1.0;
        var (refMean, refPeak) = MeasureMeanAndPeak(polyRefMix);
        var (sidMean, sidPeak) = MeasureMeanAndPeak(sidMix);

        double refRms = ComputeRms(polyRefMix);
        double sidRms = ComputeRms(sidMix);
        if (refRms < 1e-6 || sidRms < 1e-6)
            return 2.0;

        // 1. 16-frame temporal RMS envelope L1 error
        const int frames = 16;
        int hop = Math.Max(1, len / frames);
        double envErr = 0.0;
        for (int f = 0; f < frames; f++)
        {
            int s0 = f * hop;
            int s1 = Math.Min(len, s0 + hop);
            if (s1 <= s0) break;
            double eRef = ComputeRms(polyRefMix.AsSpan(s0, s1 - s0)) / refRms;
            double eSid = ComputeRms(sidMix.AsSpan(s0, s1 - s0)) / sidRms;
            envErr += Math.Abs(eRef - eSid);
        }
        envErr /= frames;

        // 2. Multi-frame 12-band log-magnitude spectral distance across attack + sustain + release windows
        const int fftLen = 1024;
        int maxStart = Math.Max(0, len - fftLen);
        int[] windowStarts =
        [
            0,
            Math.Clamp(len / 6, 0, maxStart),
            Math.Clamp(len / 3, 0, maxStart),
            Math.Clamp(len / 2, 0, maxStart),
            Math.Clamp((len * 3) / 4, 0, maxStart),
        ];

        double specErrSum = 0.0;
        int activeWindows = 0;
        int prevStart = -1;
        foreach (int ws in windowStarts)
        {
            if (ws == prevStart && activeWindows > 0)
                continue;
            prevStart = ws;
            int winCount = Math.Min(fftLen, len - ws);
            if (winCount < 64)
                continue;

            var refWin = polyRefMix.AsSpan(ws, winCount);
            var sidWin = sidMix.AsSpan(ws, winCount);
            if (ComputeRms(refWin) < refRms * 1e-3 && ComputeRms(sidWin) < sidRms * 1e-3)
                continue;

            var refSpec = ComputeLogBandSpectrum(refWin, refRms, sampleRate);
            var sidSpec = ComputeLogBandSpectrum(sidWin, sidRms, sampleRate);
            double frameErr = 0.0;
            for (int b = 0; b < refSpec.Length; b++)
                frameErr += Math.Abs(refSpec[b] - sidSpec[b]);
            specErrSum += frameErr / refSpec.Length;
            activeWindows++;
        }
        double specErr = activeWindows > 0 ? specErrSum / activeWindows : 0.0;

        // 3. Relative K-weighted loudness balance & pre-normalization gain-staging error across tracks
        double balanceErr = 0.0;
        double trackRmsRatioErr = 0.0;
        if (sidByTrack.Count >= 2)
        {
            var refDbByTrack = new Dictionary<int, double>(sidByTrack.Count);
            var sidDbByTrack = new Dictionary<int, double>(sidByTrack.Count);
            var refRmsByTrack = new Dictionary<int, double>(sidByTrack.Count);
            var sidRmsByTrack = new Dictionary<int, double>(sidByTrack.Count);
            foreach (var (trk, sidBuf) in sidByTrack)
            {
                if (!trackRefScaled.TryGetValue(trk, out var refBuf))
                    continue;
                refDbByTrack[trk] = MeasureKWeightedDb(refBuf, sampleRate);
                sidDbByTrack[trk] = MeasureKWeightedDb(sidBuf, sampleRate);
                refRmsByTrack[trk] = Math.Max(1e-6, ComputeRms(refBuf));
                sidRmsByTrack[trk] = Math.Max(1e-6, ComputeRms(sidBuf) * chipCalGain);
            }

            if (refDbByTrack.Count >= 2)
            {
                double meanRefDb = refDbByTrack.Values.Average();
                double meanSidDb = sidDbByTrack.Values.Average();
                double diffSum = 0.0;
                double rmsRatioDiffSum = 0.0;
                double sidCalTotRms = Math.Max(1e-6, sidRms * chipCalGain);
                foreach (int trk in refDbByTrack.Keys)
                {
                    double relRef = refDbByTrack[trk] - meanRefDb;
                    double relSid = sidDbByTrack[trk] - meanSidDb;
                    diffSum += Math.Abs(relSid - relRef);

                    double refRelDb = 20.0 * Math.Log10(refRmsByTrack[trk] / refRms);
                    double sidRelDb = 20.0 * Math.Log10(sidRmsByTrack[trk] / sidCalTotRms);
                    rmsRatioDiffSum += Math.Abs(sidRelDb - refRelDb);
                }
                balanceErr = Math.Min(1.5, (diffSum / refDbByTrack.Count) / 12.0);
                trackRmsRatioErr = Math.Min(1.5, (rmsRatioDiffSum / refDbByTrack.Count) / 12.0);
            }
        }

        // 4. Gentle continuous headroom & reference-relative DC/peak/level calibration term
        double refDcRatio = Math.Abs(refMean) / Math.Max(1e-6, refPeak);
        double sidDcRatio = Math.Abs(sidMean) / Math.Max(1e-6, sidPeak);
        double dcExcess = Math.Max(0.0, sidDcRatio - refDcRatio - 0.05);
        double peakExcess = Math.Max(0.0, sidPeak - Math.Max(refPeak, 0.90));
        double levelDiffDb = Math.Abs(20.0 * Math.Log10(Math.Max(1e-6, sidRms * chipCalGain) / refRms));
        double levelDrift = Math.Max(0.0, levelDiffDb - 6.0) / 18.0;
        double headroomErr = Math.Min(1.0, dcExcess * 2.5 + peakExcess * 3.0 + levelDrift * 0.35);
        double gainStagingErr = 0.55 * trackRmsRatioErr + 0.45 * headroomErr;

        return 0.45 * specErr + 0.27 * envErr + 0.18 * balanceErr + 0.10 * gainStagingErr;
    }

    private static (double Mean, double Peak) MeasureMeanAndPeak(ReadOnlySpan<float> buf)
    {
        if (buf.IsEmpty)
            return (0.0, 0.0);
        double sum = 0.0;
        double peak = 0.0;
        for (int i = 0; i < buf.Length; i++)
        {
            double s = float.IsFinite(buf[i]) ? buf[i] : 0.0;
            sum += s;
            double a = Math.Abs(s);
            if (a > peak)
                peak = a;
        }
        return (sum / buf.Length, peak);
    }

    private static double MeasureKWeightedDb(ReadOnlySpan<float> samples, uint sampleRate)
    {
        if (samples.IsEmpty)
            return -60.0;
        double[] clean = LoudnessProfiler.ApplyDcBlocker(samples, sampleRate);
        double[] kw = LoudnessProfiler.ApplyKWeighting(clean, sampleRate);
        double sumSq = 0.0;
        for (int i = 0; i < kw.Length; i++)
        {
            double v = kw[i];
            sumSq += v * v;
        }
        double meanSq = sumSq / Math.Max(1, kw.Length);
        return -0.691 + 10.0 * Math.Log10(Math.Max(1e-9, meanSq));
    }

    internal static double ComputeRms(ReadOnlySpan<float> buf)
    {
        if (buf.IsEmpty) return 0.0;
        double sum = 0.0;
        for (int i = 0; i < buf.Length; i++)
        {
            float x = buf[i];
            if (!float.IsFinite(x)) continue;
            sum += (double)x * x;
        }
        return Math.Sqrt(sum / buf.Length);
    }

    internal static double[] ComputeLogBandSpectrum(ReadOnlySpan<float> window, double normRms, uint sampleRate)
    {
        const int n = 1024;
        const int bits = 10;
        var re = new double[n];
        var im = new double[n];
        int count = Math.Min(n, window.Length);
        double invRms = 1.0 / Math.Max(1e-6, normRms);
        for (int i = 0; i < count; i++)
        {
            double hann = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / Math.Max(1, count - 1));
            re[i] = window[i] * invRms * hann;
        }

        RunRadix2Fft(re, im, n, bits);

        // 12 log-spaced bands from 60 Hz to 10 kHz
        const int numBands = 12;
        var bands = new double[numBands];
        double fMin = 60.0;
        double fMax = Math.Min(10000.0, sampleRate * 0.45);
        double ratio = fMax / fMin;

        for (int b = 0; b < numBands; b++)
        {
            double loHz = fMin * Math.Pow(ratio, b / (double)numBands);
            double hiHz = fMin * Math.Pow(ratio, (b + 1) / (double)numBands);
            int k0 = Math.Clamp((int)Math.Floor(loHz * n / sampleRate), 1, n / 2 - 1);
            int k1 = Math.Clamp((int)Math.Ceiling(hiHz * n / sampleRate), k0, n / 2 - 1);
            double energy = 0.0;
            for (int k = k0; k <= k1; k++)
                energy += re[k] * re[k] + im[k] * im[k];
            double mean = energy / Math.Max(1, k1 - k0 + 1);
            bands[b] = Math.Log10(Math.Max(1e-7, mean)) * 0.1; // scaled log-energy
        }

        return bands;
    }

    private static void RunRadix2Fft(double[] re, double[] im, int n, int bits)
    {
        for (int i = 0; i < n; i++)
        {
            int j = ReverseBits(i, bits);
            if (j > i)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            double wlenRe = Math.Cos(ang);
            double wlenIm = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double wRe = 1.0;
                double wIm = 0.0;
                int half = len >> 1;
                for (int j = 0; j < half; j++)
                {
                    int u = i + j;
                    int v = u + half;
                    double tRe = re[v] * wRe - im[v] * wIm;
                    double tIm = re[v] * wIm + im[v] * wRe;
                    re[v] = re[u] - tRe;
                    im[v] = im[u] - tIm;
                    re[u] += tRe;
                    im[u] += tIm;
                    double nextRe = wRe * wlenRe - wIm * wlenIm;
                    wIm = wRe * wlenIm + wIm * wlenRe;
                    wRe = nextRe;
                }
            }
        }
    }

    private static int ReverseBits(int v, int bits)
    {
        int r = 0;
        for (int i = 0; i < bits; i++)
        {
            r = (r << 1) | (v & 1);
            v >>= 1;
        }
        return r;
    }

    private static unsafe float[] RenderSf2Cached(
        string sf2Path,
        int gmProgram,
        int pitch,
        float gateSec,
        int vel,
        bool legato,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> cache)
    {
        int gMs = Math.Max(10, (int)Math.Round(gateSec * 1000.0));
        var key = new Sf2ProbeKey(gmProgram, pitch, gMs, vel, legato);
        if (cache.TryGetValue(key, out var cached))
            return cached;

        float[] wav = SidFontRenderer.RenderSf2ReferenceMono(
            sf2Path,
            gmProgram,
            isPercussion: false,
            pitch,
            gMs / 1000.0f,
            sampleRate,
            vel,
            legato);
        cache[key] = wav;
        return wav;
    }

    private static void ApplyGenomeUpdateToInstrument(
        InstrumentDef inst,
        SongTables tables,
        TableEmitter emitter,
        in NativeSidGenome g,
        in NativeFilterSpec f,
        bool is6581,
        int midiPitch)
    {
        inst.Ad = g.Ad;
        inst.Sr = g.Sr;
        inst.GateTimer = g.GateTimer;
        inst.FirstWave = g.FirstWave;
        inst.WtPtr = emitter.AppendWavetable(tables, in g);
        inst.PtPtr = GenomeTables.GenomeUsesPulse(in g) ? emitter.AppendPulseTable(tables, in g) : 0;

        bool hasVib = g.VibDelay > 0 || g.HasVib != 0;
        inst.VibDelay = hasVib ? (g.VibDelay > 0 ? g.VibDelay : (byte)1) : (byte)0;
        // GT2 vibrato requires an even vib_cmp (& 0x7E) for symmetric up/down oscillation;
        // odd vib_cmp causes cumulative downward pitch drift on sustained notes.
        byte safeVibCmp = (byte)Math.Max(2, g.VibCmp & 0x7E);
        inst.StPtr = hasVib ? emitter.AppendVibratoSpeedRow(tables, safeVibCmp, g.VibShift) : 0;

        if (f.FiltEnabled != 0)
        {
            int ftPtr = emitter.AppendFilterProgram(tables, in f, is6581, midiPitch);
            inst.FtPtr = ftPtr;
            inst.IsPerNoteFilter = ftPtr > 0;
        }
        else
        {
            inst.FtPtr = 0;
            inst.IsPerNoteFilter = false;
        }
    }

    private static void ReprofileInstruments(
        HashSet<int> modifiedInstIds,
        IReadOnlyList<QuantizedEvent> melodicEvents,
        IReadOnlyDictionary<int, int> eventInstMap,
        IReadOnlyDictionary<int, int> instToChip,
        IReadOnlyDictionary<(int SecId, string ProgKey), int> chipAffinityMap,
        IReadOnlyList<(int R0, int R1)> sections,
        List<InstrumentDef> instruments,
        SongTables tables,
        string[] chipModels,
        int multispeed,
        double secPerRow,
        Dictionary<string, LoudnessProfileEntry> lufsProfiles,
        IProgress<MixOptimizationProgress>? progress = null)
    {
        var notesByInst = new Dictionary<int, List<(int Pitch, float GateSec)>>();
        var chipByInst = new Dictionary<int, int>();

        int ResolveSec(int row)
        {
            for (int si = 0; si < sections.Count; si++)
            {
                if (row >= sections[si].R0 && row < sections[si].R1)
                    return si;
            }
            return Math.Max(0, sections.Count - 1);
        }

        foreach (var ev in melodicEvents)
        {
            if (!eventInstMap.TryGetValue(ev.Id, out int iid) || iid < 1 || iid > instruments.Count)
                continue;
            if (!notesByInst.TryGetValue(iid, out var list))
            {
                list = [];
                notesByInst[iid] = list;
            }
            float gate = (float)Math.Clamp(Math.Max(1, ev.R1 - ev.R0) * secPerRow, 0.05, 3.0);
            list.Add((ev.Pitch, gate));
            if (!chipByInst.ContainsKey(iid))
            {
                if (instToChip.TryGetValue(iid, out int directChip))
                {
                    chipByInst[iid] = directChip;
                }
                else
                {
                    int secId = ResolveSec(ev.R0);
                    string disambig = BuildDisambiguatedProgKey(ev, shared: true);
                    string baseKey = BuildBaseProgKey(ev);
                    chipByInst[iid] = chipAffinityMap.TryGetValue((secId, disambig), out int dc)
                        ? dc
                        : chipAffinityMap.GetValueOrDefault((secId, baseKey), 0);
                }
            }
        }

        var targets = new HashSet<int>(modifiedInstIds);
        foreach (int iid in notesByInst.Keys)
        {
            if (!lufsProfiles.ContainsKey(iid.ToString(CultureInfo.InvariantCulture)))
                targets.Add(iid);
        }

        int reprofileIdx = 0;
        int reprofileTotal = Math.Max(1, targets.Count);
        foreach (int iid in targets)
        {
            if (iid < 1 || iid > instruments.Count)
                continue;
            var inst = instruments[iid - 1];
            int pct = 94 + (int)Math.Round(5.0 * reprofileIdx / reprofileTotal);
            progress?.Report(new MixOptimizationProgress(pct, "Finalize", $"LUFS profile {reprofileIdx + 1}/{reprofileTotal}: {inst.Name}"));
            reprofileIdx++;
            int cIdx = Math.Clamp(chipByInst.GetValueOrDefault(iid, instToChip.GetValueOrDefault(iid, 0)), 0, chipModels.Length - 1);
            bool is6581 = chipModels[cIdx].Contains("6581", StringComparison.OrdinalIgnoreCase);

            try
            {
                var (g, f, _, _) = GenomeTables.ReadGenomeDetailed(inst, tables, multispeed);
                if (inst.PrimaryLayerVol is >= 1 and < 15)
                {
                    int baseS = (g.Sr >> 4) & 0x0F;
                    int baseR = g.Sr & 0x0F;
                    if (baseS > 0)
                    {
                        int scS = Math.Max(1, Math.Min(baseS, (int)(baseS * (inst.PrimaryLayerVol / 15.0) + 0.5)));
                        g.Sr = (byte)((scS << 4) | baseR);
                    }
                }
                List<(int Pitch, float GateSec)> sampleNotes = notesByInst.TryGetValue(iid, out var raw)
                    ? raw.GroupBy(n => n.Pitch).OrderBy(gr => gr.Key).Select(gr => gr.ElementAt(gr.Count() / 2)).Take(8).ToList()
                    : [];
                var prof = LoudnessProfiler.MeasureGenomeProfile(in g, in f, is6581, sampleNotes, multispeed);
                inst.LufsProfile = prof;
                lufsProfiles[iid.ToString(CultureInfo.InvariantCulture)] = prof;
            }
            catch
            {
                // Preserve existing profile if native LUFS measurement fails.
            }
        }
    }

    internal static Dictionary<int, HashSet<int>> BuildInstrumentPhraseMap(
        IReadOnlyList<MusicalPhrase> phrases,
        IReadOnlyDictionary<int, int> eventInstMap,
        IReadOnlyList<InstrumentDef> instruments,
        IReadOnlyDictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        IReadOnlyDictionary<int, int>? percInstMap = null,
        IReadOnlyDictionary<int, Stage3Fx.DryTwinFallback>? baselineDryTwinMap = null)
    {
        var map = new Dictionary<int, HashSet<int>>();
        void Record(int iid, int pIdx)
        {
            if (iid < 1 || iid > instruments.Count)
                return;
            if (!map.TryGetValue(iid, out var set))
            {
                set = [];
                map[iid] = set;
            }
            if (pIdx >= 0)
                set.Add(pIdx);
        }

        foreach (var p in phrases)
        {
            foreach (var ev in p.Events)
            {
                if (ev.R0 < p.StartRow || ev.R0 >= p.EndRow)
                    continue;
                if (!eventInstMap.TryGetValue(ev.Id, out int iid) || iid < 1 || iid > instruments.Count)
                    continue;
                Record(iid, p.Index);
                var ins = instruments[iid - 1];
                if (ins.DualLayerInstId > 0)
                    Record(ins.DualLayerInstId, p.Index);
                if (ins.DrumLayerInstId > 0)
                    Record(ins.DrumLayerInstId, p.Index);
                if (ins.ExtraLayers is { Count: > 0 } extras)
                {
                    foreach (var sp in extras)
                        Record(sp.InstId, p.Index);
                }
                if (dryTwinMap.TryGetValue(iid, out var dt))
                    Record(dt.DryInstId, p.Index);
            }
        }

        // Reserve active percussion instrument IDs (plus any sub-layers & dry twins) in the 63-slot budget
        // so melodic per-phrase cloning cannot push total post-pruner instruments past Gt2Constants.MaxInstruments.
        if (percInstMap is not null)
        {
            foreach (int pid in percInstMap.Values)
            {
                if (pid < 1 || pid > instruments.Count)
                    continue;
                Record(pid, -1);
                var pIns = instruments[pid - 1];
                if (pIns.DualLayerInstId > 0)
                    Record(pIns.DualLayerInstId, -1);
                if (pIns.DrumLayerInstId > 0)
                    Record(pIns.DrumLayerInstId, -1);
                if (pIns.ExtraLayers is { Count: > 0 } pExtras)
                {
                    foreach (var sp in pExtras)
                        Record(sp.InstId, -1);
                }
                if (dryTwinMap.TryGetValue(pid, out var pDt))
                    Record(pDt.DryInstId, -1);
                if (baselineDryTwinMap is not null && baselineDryTwinMap.TryGetValue(pid, out var bpDt))
                    Record(bpDt.DryInstId, -1);
            }
        }

        return map;
    }

    internal static int CloneInstrumentForPhrase(
        int origId,
        int trackIndex,
        int chipIdx,
        MusicalPhrase phrase,
        List<InstrumentDef> instruments,
        Dictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        Dictionary<int, int> instToTrack,
        Dictionary<int, int> instToChip,
        Dictionary<int, int> eventInstMap,
        Dictionary<int, HashSet<int>> instPhrases,
        int maxInstruments = byte.MaxValue)
    {
        if (origId < 1 || origId > instruments.Count
            || instPhrases.Count >= maxInstruments
            || instruments.Count >= byte.MaxValue)
        {
            return 0;
        }

        var origInst = instruments[origId - 1];
        var clone = origInst.Clone();
        clone.Id = instruments.Count + 1;
        clone.AutoVariantRule = null;
        clone.BakedFromInstId = origInst.BakedFromInstId > 0 ? origInst.BakedFromInstId : origInst.Id;
        instruments.Add(clone);
        instToTrack[clone.Id] = trackIndex;
        instToChip[clone.Id] = chipIdx;

        if (dryTwinMap.TryGetValue(origId, out var origDryFb))
            dryTwinMap[clone.Id] = origDryFb;

        bool origStillUsedInPhrase = false;
        foreach (var ev in phrase.Events)
        {
            if (ev.R0 >= phrase.StartRow && ev.R0 < phrase.EndRow
                && eventInstMap.TryGetValue(ev.Id, out int curEvInst))
            {
                if (ev.Trk == trackIndex && curEvInst == origId)
                    eventInstMap[ev.Id] = clone.Id;
                else if (curEvInst == origId)
                    origStillUsedInPhrase = true;
            }
        }

        if (!origStillUsedInPhrase && instPhrases.TryGetValue(origId, out var usedSet))
            usedSet.Remove(phrase.Index);
        instPhrases[clone.Id] = [phrase.Index];
        return clone.Id;
    }

    private static bool TryPrepareMutableInstrumentForPhrase(
        PolyVoiceState v,
        int chipIdx,
        MusicalPhrase phrase,
        IReadOnlyList<MusicalPhrase> phrases,
        ArrangementTrellisResult trellis,
        IReadOnlyList<PolyVoiceState> voices,
        in NativeSidGenome origGenome,
        in NativeFilterSpec origFilter,
        in NativeSidGenome candGenome,
        in NativeFilterSpec candFilter,
        double curPhraseGain,
        MixOptimizationRequest request,
        List<InstrumentDef> instruments,
        Dictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        Dictionary<int, int> instToTrack,
        Dictionary<int, int> instToChip,
        Dictionary<int, int> eventInstMap,
        Dictionary<int, HashSet<int>> instPhrases,
        string[] chipModels,
        int multispeed,
        double secPerRow,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> probeCache)
    {
        if (!instPhrases.TryGetValue(v.InstId, out var usedSet) || usedSet.Count <= 1)
            return true;

        // Case A: Within byte-indexed instrument budget (TablePruner compacts >63 at .sng export) -> clone instrument for this phrase so sibling phrases stay untouched.
        if (v.LayerIndex == 0)
        {
            int origId = v.InstId;
            bool directInPhrase = false;
            int dryParentId = 0;
            foreach (var ev in phrase.Events)
            {
                if (ev.Trk == v.TrackIndex
                    && ev.R0 >= phrase.StartRow && ev.R0 < phrase.EndRow
                    && eventInstMap.TryGetValue(ev.Id, out int curEvInst))
                {
                    if (curEvInst == origId)
                    {
                        directInPhrase = true;
                        break;
                    }
                    if (dryTwinMap.TryGetValue(curEvInst, out var dt) && dt.DryInstId == origId)
                        dryParentId = curEvInst;
                }
            }

            // Allow phrase clones up to byte.MaxValue; TablePruner compacts >63 at .sng export.
            const int stageC2CloneCeiling = byte.MaxValue;
            if (directInPhrase
                && instPhrases.Count < stageC2CloneCeiling
                && instruments.Count < byte.MaxValue)
            {
                int cloneId = CloneInstrumentForPhrase(
                    origId, v.TrackIndex, chipIdx, phrase,
                    instruments, dryTwinMap, instToTrack, instToChip, eventInstMap, instPhrases,
                    maxInstruments: stageC2CloneCeiling);
                if (cloneId > 0)
                {
                    v.Inst = instruments[cloneId - 1];
                    v.InstId = cloneId;
                    return true;
                }
            }

            if (!directInPhrase && dryParentId >= 1 && dryParentId <= instruments.Count
                && dryTwinMap.TryGetValue(dryParentId, out var dryFb))
            {
                bool parentShared = instPhrases.TryGetValue(dryParentId, out var parentSet) && parentSet.Count > 1;
                int slotsNeeded = parentShared ? 2 : 1;
                if (instPhrases.Count + slotsNeeded <= stageC2CloneCeiling
                    && instruments.Count + slotsNeeded <= byte.MaxValue)
                {
                    int targetParentId = dryParentId;
                    if (parentShared)
                    {
                        var origParent = instruments[dryParentId - 1];
                        var pClone = origParent.Clone();
                        pClone.Id = instruments.Count + 1;
                        pClone.AutoVariantRule = null;
                        pClone.BakedFromInstId = origParent.BakedFromInstId > 0 ? origParent.BakedFromInstId : origParent.Id;
                        instruments.Add(pClone);
                        instToTrack[pClone.Id] = v.TrackIndex;
                        instToChip[pClone.Id] = instToChip.GetValueOrDefault(dryParentId, chipIdx);
                        bool parentStillUsedInPhrase = false;
                        foreach (var ev in phrase.Events)
                        {
                            if (ev.R0 >= phrase.StartRow && ev.R0 < phrase.EndRow
                                && eventInstMap.TryGetValue(ev.Id, out int curEvInst))
                            {
                                if (ev.Trk == v.TrackIndex && curEvInst == dryParentId)
                                    eventInstMap[ev.Id] = pClone.Id;
                                else if (curEvInst == dryParentId)
                                    parentStillUsedInPhrase = true;
                            }
                        }
                        if (!parentStillUsedInPhrase)
                            parentSet!.Remove(phrase.Index);
                        instPhrases[pClone.Id] = [phrase.Index];
                        targetParentId = pClone.Id;
                        foreach (var ov in voices)
                        {
                            if (ov.TrackIndex == v.TrackIndex && ov.InstId == dryParentId)
                            {
                                ov.Inst = pClone;
                                ov.InstId = pClone.Id;
                            }
                        }
                    }

                    var origDry = v.Inst;
                    var dryClone = origDry.Clone();
                    dryClone.Id = instruments.Count + 1;
                    dryClone.AutoVariantRule = null;
                    dryClone.BakedFromInstId = origDry.BakedFromInstId > 0 ? origDry.BakedFromInstId : origDry.Id;
                    instruments.Add(dryClone);
                    instToTrack[dryClone.Id] = v.TrackIndex;
                    instToChip[dryClone.Id] = chipIdx;
                    dryTwinMap[targetParentId] = dryFb with { DryInstId = dryClone.Id };

                    bool origDryStillUsedInPhrase = false;
                    foreach (var ev in phrase.Events)
                    {
                        if (ev.R0 >= phrase.StartRow && ev.R0 < phrase.EndRow
                            && eventInstMap.TryGetValue(ev.Id, out int curEvInst)
                            && (curEvInst == origId
                                || (curEvInst != targetParentId
                                    && dryTwinMap.TryGetValue(curEvInst, out var otherDt)
                                    && otherDt.DryInstId == origId)))
                        {
                            origDryStillUsedInPhrase = true;
                            break;
                        }
                    }
                    if (!origDryStillUsedInPhrase)
                        usedSet.Remove(phrase.Index);
                    instPhrases[dryClone.Id] = [phrase.Index];
                    v.Inst = dryClone;
                    v.InstId = dryClone.Id;
                    return true;
                }
            }
        }

        if (v.LayerIndex > 0)
        {
            var repEv = phrase.Events.FirstOrDefault(e => e.Trk == v.TrackIndex && e.R0 >= phrase.StartRow && e.R0 < phrase.EndRow)
                ?? phrase.Events.FirstOrDefault(e => e.Trk == v.TrackIndex);
            if (repEv is not null
                && eventInstMap.TryGetValue(repEv.Id, out int parentId)
                && parentId >= 1 && parentId <= instruments.Count)
            {
                var parentInst = instruments[parentId - 1];
                int extraIdx = v.LayerIndex - 1;
                if (parentInst.ExtraLayers is { Count: > 0 } extras && extraIdx < extras.Count)
                {
                    bool parentShared = instPhrases.TryGetValue(parentId, out var parentSet) && parentSet.Count > 1;
                    int slotsNeeded = parentShared ? 2 : 1;
                    if (instPhrases.Count + slotsNeeded <= byte.MaxValue
                        && instruments.Count + slotsNeeded <= byte.MaxValue)
                    {
                        var targetParent = parentInst;
                        if (parentShared)
                        {
                            var pClone = parentInst.Clone();
                            pClone.Id = instruments.Count + 1;
                            pClone.AutoVariantRule = null;
                            pClone.BakedFromInstId = parentInst.BakedFromInstId > 0 ? parentInst.BakedFromInstId : parentInst.Id;
                            instruments.Add(pClone);
                            instToTrack[pClone.Id] = v.TrackIndex;
                            instToChip[pClone.Id] = instToChip.GetValueOrDefault(parentId, chipIdx);
                            if (dryTwinMap.TryGetValue(parentId, out var origParentDryFb))
                                dryTwinMap[pClone.Id] = origParentDryFb;
                            bool parentStillUsedInPhrase = false;
                            foreach (var ev in phrase.Events)
                            {
                                if (ev.R0 >= phrase.StartRow && ev.R0 < phrase.EndRow
                                    && eventInstMap.TryGetValue(ev.Id, out int curEvInst))
                                {
                                    if (ev.Trk == v.TrackIndex && curEvInst == parentId)
                                        eventInstMap[ev.Id] = pClone.Id;
                                    else if (curEvInst == parentId)
                                        parentStillUsedInPhrase = true;
                                }
                            }
                            if (!parentStillUsedInPhrase)
                                parentSet!.Remove(phrase.Index);
                            instPhrases[pClone.Id] = [phrase.Index];
                            foreach (var pv in voices)
                            {
                                if (pv.TrackIndex == v.TrackIndex && pv.LayerIndex == 0 && pv.InstId == parentId)
                                {
                                    pv.Inst = pClone;
                                    pv.InstId = pClone.Id;
                                }
                            }
                            targetParent = pClone;
                        }

                        var origSub = v.Inst;
                        var subClone = origSub.Clone();
                        subClone.Id = instruments.Count + 1;
                        subClone.AutoVariantRule = null;
                        subClone.BakedFromInstId = origSub.BakedFromInstId > 0 ? origSub.BakedFromInstId : origSub.Id;
                        instruments.Add(subClone);
                        instToTrack[subClone.Id] = v.TrackIndex;
                        instToChip[subClone.Id] = chipIdx;

                        var newExtras = targetParent.ExtraLayers!;
                        newExtras[extraIdx] = newExtras[extraIdx] with { InstId = subClone.Id };
                        if (extraIdx == 0)
                            targetParent.DualLayerInstId = subClone.Id;

                        bool origSubStillUsedInPhrase = false;
                        foreach (var ev in phrase.Events)
                        {
                            if (ev.R0 >= phrase.StartRow && ev.R0 < phrase.EndRow
                                && eventInstMap.TryGetValue(ev.Id, out int curEvInst))
                            {
                                if (curEvInst == origSub.Id)
                                {
                                    origSubStillUsedInPhrase = true;
                                    break;
                                }
                                if (curEvInst >= 1 && curEvInst <= instruments.Count)
                                {
                                    var pDef = instruments[curEvInst - 1];
                                    if (pDef.DrumLayerInstId == origSub.Id
                                        || pDef.DualLayerInstId == origSub.Id
                                        || (pDef.ExtraLayers is { Count: > 0 } pExtras && pExtras.Any(ex => ex.InstId == origSub.Id)))
                                    {
                                        origSubStillUsedInPhrase = true;
                                        break;
                                    }
                                }
                            }
                        }
                        if (!origSubStillUsedInPhrase)
                            usedSet.Remove(phrase.Index);
                        instPhrases[subClone.Id] = [phrase.Index];
                        v.Inst = subClone;
                        v.InstId = subClone.Id;
                        return true;
                    }
                }
            }
        }

        // Case B: 63-instrument budget full -> accept global mutation ONLY if representative sibling sample shows positive net gain.
        return ShouldAcceptGlobalMutationAcrossPhrases(
            v.InstId,
            v.Prominence,
            phrase,
            phrases,
            trellis,
            usedSet,
            in origGenome,
            in origFilter,
            in candGenome,
            in candFilter,
            curPhraseGain,
            request,
            instruments,
            dryTwinMap,
            eventInstMap,
            chipModels,
            multispeed,
            secPerRow,
            sampleRate,
            probeCache);
    }

    private static bool ShouldAcceptGlobalMutationAcrossPhrases(
        int instId,
        double curProminence,
        MusicalPhrase curPhrase,
        IReadOnlyList<MusicalPhrase> phrases,
        ArrangementTrellisResult trellis,
        HashSet<int> usedPhraseIndices,
        in NativeSidGenome origGenome,
        in NativeFilterSpec origFilter,
        in NativeSidGenome candGenome,
        in NativeFilterSpec candFilter,
        double curPhraseGain,
        MixOptimizationRequest request,
        IReadOnlyList<InstrumentDef> instruments,
        IReadOnlyDictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        IReadOnlyDictionary<int, int> eventInstMap,
        string[] chipModels,
        int multispeed,
        double secPerRow,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> probeCache)
    {
        var siblingIndices = usedPhraseIndices
            .Where(pIdx => pIdx != curPhrase.Index && pIdx >= 0 && pIdx < phrases.Count)
            .OrderBy(pIdx => pIdx)
            .ToList();
        if (siblingIndices.Count == 0)
            return curPhraseGain > 0.0;

        var sampledSibs = new List<int>(4);
        if (siblingIndices.Count <= 4)
        {
            sampledSibs.AddRange(siblingIndices);
        }
        else
        {
            for (int k = 0; k < 4; k++)
            {
                int idx = siblingIndices[(int)Math.Round(k * (siblingIndices.Count - 1) / 3.0)];
                if (sampledSibs.Count == 0 || sampledSibs[^1] != idx)
                    sampledSibs.Add(idx);
            }
        }

        double curDurSec = Math.Max(0.05, (curPhrase.EndRow - curPhrase.StartRow) * secPerRow);
        double netGain = curDurSec * curProminence * curPhraseGain;
        double sibScale = (double)siblingIndices.Count / Math.Max(1, sampledSibs.Count);

        foreach (int sibIdx in sampledSibs)
        {
            var sibPhrase = phrases[sibIdx];
            var sibDec = sibIdx < trellis.PhraseDecisions.Count ? trellis.PhraseDecisions[sibIdx] : null;

            foreach (int sTrk in sibPhrase.ActiveTrackIndices)
            {
                var repEv = sibPhrase.Events.FirstOrDefault(e => e.Trk == sTrk && e.R0 >= sibPhrase.StartRow && e.R0 < sibPhrase.EndRow)
                    ?? sibPhrase.Events.FirstOrDefault(e => e.Trk == sTrk);
                if (repEv is null || !eventInstMap.TryGetValue(repEv.Id, out int primaryId) || primaryId < 1 || primaryId > instruments.Count)
                    continue;

                bool matchedDryTwin = false;
                int matchedLayer = -1;
                if (primaryId == instId)
                {
                    matchedLayer = 0;
                }
                else if (dryTwinMap.TryGetValue(primaryId, out var dt) && dt.DryInstId == instId)
                {
                    matchedLayer = 0;
                    matchedDryTwin = true;
                }
                else if (instruments[primaryId - 1].ExtraLayers is { Count: > 0 } extras)
                {
                    for (int ei = 0; ei < extras.Count; ei++)
                    {
                        if (extras[ei].InstId == instId)
                        {
                            matchedLayer = ei + 1;
                            break;
                        }
                    }
                }
                if (matchedLayer < 0)
                    continue;

                if (!sibPhrase.TrackAmbitus.TryGetValue(sTrk, out var sStats))
                    continue;

                int sibChipIdx = 0;
                if (sibDec is not null)
                {
                    if (sibDec.TrackLayerChips.TryGetValue(sTrk, out var lc) && matchedLayer < lc.Length)
                        sibChipIdx = lc[matchedLayer];
                    else
                        sibChipIdx = sibDec.TrackPrimaryChips.GetValueOrDefault(sTrk, 0);
                }
                sibChipIdx = Math.Clamp(sibChipIdx, 0, chipModels.Length - 1);
                bool sibIs6581 = chipModels[sibChipIdx].Contains("6581", StringComparison.OrdinalIgnoreCase);

                var sibOrigF = origFilter;
                var sibNewF = candFilter;
                if (sibDec is not null && sibDec.ChipFilters.TryGetValue(sibChipIdx, out var sibCf))
                {
                    if (!matchedDryTwin && sibCf.Policy == ChipFilterPolicy.SharedCompromise)
                    {
                        var secF = sibCf.FilterSpec;
                        if (secF.FiltEnabled != 0)
                            secF = secF with { FiltVoiceMask = (byte)(secF.FiltVoiceMask | 0x01) };
                        sibOrigF = secF;
                        sibNewF = secF;
                    }
                    else if (!matchedDryTwin
                        && sibCf.Policy == ChipFilterPolicy.ExclusiveOwnerPlusDryTwins
                        && sibCf.DryTwinTrackIndices.Contains(sTrk))
                    {
                        continue;
                    }
                }

                if (sibOrigF.FiltEnabled != 0)
                    sibOrigF = sibOrigF with { FiltVoiceMask = (byte)(sibOrigF.FiltVoiceMask | 0x01) };
                if (sibNewF.FiltEnabled != 0)
                    sibNewF = sibNewF with { FiltVoiceMask = (byte)(sibNewF.FiltVoiceMask | 0x01) };

                float sGate = (float)Math.Clamp(sStats.MedianGateSec, 0.20, 0.85);
                int sVel = Math.Clamp(sStats.MedianVel, 1, 127);
                float sDyn = (float)Math.Clamp(sStats.MedianDyn, 0.20, 1.0);
                float[] sRefWav = RenderSf2Cached(
                    request.SoundFontPath!, sStats.DominantProgram, sStats.MedianPitch, sGate, sVel, sStats.IsLegatoDominant, sampleRate, probeCache);
                if (sRefWav.Length == 0)
                    continue;

                var sSample = new NativeNoteSample { MidiPitch = sStats.MedianPitch, GateSec = sGate, VelocityDyn = sDyn };
                float lossBefore = NativeDsp.EvalGenomeLoss(
                    [sRefWav], [sSample], in origGenome, in sibOrigF, sampleRate, sibIs6581, multispeed, 1, (float)request.Brightness);
                float lossAfter = NativeDsp.EvalGenomeLoss(
                    [sRefWav], [sSample], in candGenome, in sibNewF, sampleRate, sibIs6581, multispeed, 1, (float)request.Brightness);

                double sDurSec = Math.Max(0.05, (sibPhrase.EndRow - sibPhrase.StartRow) * secPerRow);
                double sProm = Math.Max(0.05, sibPhrase.TrackProminence.GetValueOrDefault(sTrk, 0.25));
                netGain += sibScale * (sDurSec * sProm) * (lossBefore - lossAfter);
            }
        }

        return netGain > 0.0;
    }

    internal static int ResolveBaselineSectionId(
        int row,
        int barRows,
        IReadOnlyList<(int R0, int R1)>? baselineSections,
        IReadOnlyDictionary<(int SecId, string ProgKey), int>? baseAffinity = null,
        IReadOnlyDictionary<int, Dictionary<int, int>>? baseSecFtByChip = null,
        IReadOnlyDictionary<int, int>? baseSecFt = null)
    {
        if (baselineSections is { Count: > 0 })
        {
            for (int si = 0; si < baselineSections.Count; si++)
            {
                if (row >= baselineSections[si].R0 && row < baselineSections[si].R1)
                    return si;
            }
            int bestIdx = 0;
            int bestDist = int.MaxValue;
            for (int si = 0; si < baselineSections.Count; si++)
            {
                var (r0, r1) = baselineSections[si];
                int dist = row < r0 ? (r0 - row) : (row >= r1 ? (row - r1 + 1) : 0);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestIdx = si;
                }
            }
            return bestIdx;
        }

        int baseSecSpan = Math.Max(barRows * 4, 32);
        int maxBaseSec = -1;
        if (baseAffinity is not null)
        {
            foreach (var k in baseAffinity.Keys)
                if (k.SecId > maxBaseSec) maxBaseSec = k.SecId;
        }
        if (baseSecFtByChip is not null)
        {
            foreach (var chipMap in baseSecFtByChip.Values)
                foreach (int secId in chipMap.Keys)
                    if (secId > maxBaseSec) maxBaseSec = secId;
        }
        if (baseSecFt is not null)
        {
            foreach (int secId in baseSecFt.Keys)
                if (secId > maxBaseSec) maxBaseSec = secId;
        }
        if (maxBaseSec < 0)
            maxBaseSec = 7;

        return Math.Clamp(row / baseSecSpan, 0, maxBaseSec);
    }

    private static List<MusicalPhrase> SelectRepresentativePhrases(IReadOnlyList<MusicalPhrase> phrases, int maxCount)
    {
        if (phrases.Count <= maxCount)
            return [.. phrases];

        var selected = new List<MusicalPhrase>(maxCount);
        int denom = Math.Max(1, maxCount - 1);
        for (int k = 0; k < maxCount; k++)
        {
            int idx = (int)Math.Round(k * (phrases.Count - 1.0) / denom);
            var ph = phrases[idx];
            if (selected.Count == 0 || selected[^1].Index != ph.Index)
                selected.Add(ph);
        }
        return selected;
    }

    private static MixScoreBreakdown ComputeNormalizedMixScore(
        MixOptimizationRequest request,
        IReadOnlyList<MusicalPhrase> phrases,
        ArrangementTrellisResult trellis,
        IReadOnlyDictionary<int, TrackAmbitusAnalysis> analysisByTrack,
        bool useBaselineArrangement,
        IReadOnlyList<InstrumentDef> optimizedInstruments,
        SongTables optimizedTables,
        IReadOnlyDictionary<int, int> optimizedEventInstMap,
        IReadOnlyDictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        IReadOnlyDictionary<int, Dictionary<int, int>> optimizedSectionFtPtrsByChip,
        string[] chipModels,
        int multispeed,
        double secPerRow,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> probeCache,
        bool useBaselineInstruments = true,
        IReadOnlyDictionary<(int ChipIdx, int Row), byte>? overrideMasterVolTimeline = null)
    {
        if (phrases.Count == 0 || string.IsNullOrWhiteSpace(request.SoundFontPath))
            return new MixScoreBreakdown(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);

        var evalPhrases = SelectRepresentativePhrases(phrases, 8);
        bool hasMixedChipModels = chipModels.Any(m => m.Contains("6581", StringComparison.OrdinalIgnoreCase))
            && chipModels.Any(m => !m.Contains("6581", StringComparison.OrdinalIgnoreCase));
        float cal8580RelTo6581 = (float)Math.Pow(
            10.0,
            (LoudnessProfiler.CalibrationOffset8580Db - LoudnessProfiler.CalibrationOffset6581Db) / 20.0);

        double sumChroma = 0.0;
        double sumMultiBand = 0.0;
        double sumErb2d = 0.0;
        double sumLeadAccomp = 0.0;
        double sumDcPeak = 0.0;
        double weightSum = 0.0;

        for (int ei = 0; ei < evalPhrases.Count; ei++)
        {
            var phrase = evalPhrases[ei];
            if (phrase.ActiveTrackIndices.Count == 0)
                continue;

            int leadTrack = phrase.ActiveTrackIndices
                .OrderByDescending(t => phrase.TrackAmbitus.TryGetValue(t, out var st) && st.IsMelodyRole ? 1 : 0)
                .ThenByDescending(t => phrase.TrackProminence.GetValueOrDefault(t, 0.0))
                .ThenBy(t => t)
                .First();

            var refTrackWavs = new Dictionary<int, float[]>(phrase.ActiveTrackIndices.Count);
            foreach (int trk in phrase.ActiveTrackIndices)
            {
                if (!phrase.TrackAmbitus.TryGetValue(trk, out var stats))
                    continue;
                float gate = (float)Math.Clamp(stats.MedianGateSec, 0.20, 0.85);
                int vel = Math.Clamp(stats.MedianVel, 1, 127);
                int cc7 = Math.Clamp(stats.MedianCc7, 0, 127);
                int cc11 = Math.Clamp(stats.MedianCc11, 0, 127);
                float[] rawRef = NativeDsp.RenderSf2ProbeRaw(
                    request.SoundFontPath!, [stats.DominantProgram], stats.MedianPitch, gate, gate + 0.25f, sampleRate, isPerc: false, vel, cc7, cc11);
                if (rawRef.Length > 0)
                {
                    refTrackWavs[trk] = rawRef;
                }
                else
                {
                    float[] normRef = RenderSf2Cached(
                        request.SoundFontPath!, stats.DominantProgram, stats.MedianPitch, gate, vel, stats.IsLegatoDominant, sampleRate, probeCache);
                    if (normRef.Length == 0)
                        continue;
                    float scale = (float)Math.Clamp((cc7 / 127.0) * (cc11 / 127.0), 0.15, 1.0);
                    var scaled = new float[normRef.Length];
                    for (int i = 0; i < normRef.Length; i++)
                        scaled[i] = normRef[i] * scale;
                    refTrackWavs[trk] = scaled;
                }
            }

            if (refTrackWavs.Count == 0)
                continue;

            int maxLen = refTrackWavs.Values.Max(w => w.Length);
            var refMix = new float[maxLen];
            var refLead = new float[maxLen];
            foreach (var (trk, wav) in refTrackWavs)
            {
                AccumulateMono(refMix, wav, 1.0f);
                if (trk == leadTrack)
                    AccumulateMono(refLead, wav, 1.0f);
            }

            var sidMix = new float[maxLen];
            var sidLead = new float[maxLen];

            var dec = phrase.Index >= 0 && phrase.Index < trellis.PhraseDecisions.Count
                ? trellis.PhraseDecisions[phrase.Index]
                : null;

            if (useBaselineArrangement)
            {
                var baseInstruments = useBaselineInstruments ? request.Instruments : optimizedInstruments;
                var baseTables = useBaselineInstruments ? request.Tables : optimizedTables;
                var baseEvMap = request.BaselineAutotuneResult?.EventInstMap;
                var baseAffinity = request.BaselineAutotuneResult?.ChipAffinityMap;
                var baseVolTimeline = overrideMasterVolTimeline ?? request.BaselineAutotuneResult?.ChipMasterVolTimeline;
                var baseSecFtByChip = request.BaselineAutotuneResult?.SectionFtPtrsByChip;
                var baseSecFt = request.BaselineAutotuneResult?.SectionFtPtrs;
                var baseDryTwinIds = request.BaselineAutotuneResult?.DryTwinMap is { Count: > 0 } baseDtMap
                    ? new HashSet<int>(baseDtMap.Values.Select(v => v.DryInstId))
                    : null;

                int midRow = (phrase.StartRow + phrase.EndRow) / 2;
                int baseSecId = ResolveBaselineSectionId(
                    midRow,
                    request.BarRows,
                    request.BaselineAutotuneResult?.Sections,
                    baseAffinity,
                    baseSecFtByChip,
                    baseSecFt);

                foreach (int trk in phrase.ActiveTrackIndices)
                {
                    if (!phrase.TrackAmbitus.TryGetValue(trk, out var stats))
                        continue;

                    float gate = (float)Math.Clamp(stats.MedianGateSec, 0.20, 0.85);
                    float dyn = (float)Math.Clamp(stats.MedianDyn, 0.20, 1.0);

                    var repEv = phrase.Events.FirstOrDefault(e => e.Trk == trk && e.R0 >= phrase.StartRow && e.R0 < phrase.EndRow)
                        ?? phrase.Events.FirstOrDefault(e => e.Trk == trk);

                    int baseInstId = 0;
                    if (repEv is not null && baseEvMap is not null && baseEvMap.TryGetValue(repEv.Id, out int mappedId))
                        baseInstId = mappedId;
                    else if (baseInstruments.Count > 0)
                        baseInstId = baseInstruments.FirstOrDefault(i => i.BaseProg == stats.DominantProgram)?.Id ?? 0;

                    if (baseInstId >= 1 && baseInstId <= baseInstruments.Count)
                    {
                        var inst = baseInstruments[baseInstId - 1];
                        int chip0 = 0;
                        if (repEv is not null && baseAffinity is not null)
                        {
                            string disambig = BuildDisambiguatedProgKey(repEv, shared: true);
                            string bKey = BuildBaseProgKey(repEv);
                            chip0 = baseAffinity.TryGetValue((baseSecId, disambig), out int dc)
                                ? dc
                                : baseAffinity.GetValueOrDefault((baseSecId, bKey), 0);
                        }
                        chip0 = Math.Clamp(chip0, 0, chipModels.Length - 1);

                        void RenderBaseLayer(int layerInstId, InstrumentDef layerInst, int layerChip, byte lVol)
                        {
                            bool c6581 = chipModels[layerChip].Contains("6581", StringComparison.OrdinalIgnoreCase);
                            byte chipFlag = c6581 ? (byte)1 : (byte)0;
                            byte masterVol = ResolveTimelineMasterVol(baseVolTimeline, layerChip, phrase.StartRow);
                            float masterGain = Math.Clamp(masterVol, (byte)1, (byte)15) / 15.0f;
                            float calGain = hasMixedChipModels && !c6581 ? cal8580RelTo6581 : 1.0f;
                            bool isExplicitDry = FilterMaskAndCoherencePrimitives.IsExplicitlyDryInstrument(
                                layerInstId, layerInst, origInstFp: null, dryTwinIds: baseDryTwinIds);

                            var (g, f, _, _) = GenomeTables.ReadGenomeDetailed(layerInst, baseTables, multispeed);
                            if (baseSecFtByChip is not null && baseSecFtByChip.TryGetValue(layerChip, out var cSec)
                                && cSec.TryGetValue(baseSecId, out int secFp) && secFp > 0)
                            {
                                var secSpec = ReadFilterFromFtPtr(baseTables, secFp, multispeed);
                                if (secSpec.FiltEnabled != 0 && !isExplicitDry)
                                    f = secSpec;
                            }
                            else if (layerChip == 0 && baseSecFt is not null && baseSecFt.TryGetValue(baseSecId, out int secFp0) && secFp0 > 0)
                            {
                                var secSpec = ReadFilterFromFtPtr(baseTables, secFp0, multispeed);
                                if (secSpec.FiltEnabled != 0 && !isExplicitDry)
                                    f = secSpec;
                            }
                            if (f.FiltEnabled != 0 && !isExplicitDry)
                                f = f with { FiltVoiceMask = (byte)(f.FiltVoiceMask | 0x01) };

                            float[] wav = SynthesizeVoiceMono(in g, in f, stats.MedianPitch, gate, dyn, sampleRate, chipFlag, multispeed, lVol);
                            AccumulateMono(sidMix, wav, masterGain * calGain);
                            if (trk == leadTrack)
                                AccumulateMono(sidLead, wav, masterGain * calGain);
                        }

                        RenderBaseLayer(baseInstId, inst, chip0, Math.Clamp(inst.PrimaryLayerVol, (byte)1, (byte)15));
                        if (inst.ExtraLayers is { Count: > 0 } extras)
                        {
                            foreach (var sp in extras)
                            {
                                if (sp.InstId < 1 || sp.InstId > baseInstruments.Count)
                                    continue;
                                int targetChip = sp.CrossChip
                                    ? (chip0 + Math.Max(1, sp.TargetChipOffset)) % chipModels.Length
                                    : chip0;
                                byte sVol = Math.Clamp(sp.LayerVol > 0 ? sp.LayerVol : baseInstruments[sp.InstId - 1].PrimaryLayerVol, (byte)1, (byte)15);
                                RenderBaseLayer(sp.InstId, baseInstruments[sp.InstId - 1], targetChip, sVol);
                            }
                        }
                    }
                    else if (baseInstruments.Count == 0 && request.SidFontStack is not null)
                    {
                        string cellKey = analysisByTrack.TryGetValue(trk, out var an) ? an.UnifiedCellKey : "mid/long/mid/retrigger";
                        SidFontEntry? entry = analysisByTrack.TryGetValue(trk, out var anEntry) && !string.IsNullOrWhiteSpace(anEntry.SidFontEntryId)
                            ? request.SidFontStack.ResolveById(anEntry.SidFontEntryId, multispeed)?.Entry
                            : null;
                        if (entry is null && SidFontCellKey.TryParse(cellKey, out string r0, out string d0, out string v0, out string a0))
                            entry = request.SidFontStack.ResolveGmProgram(stats.DominantProgram, r0, d0, v0, a0, multispeed)?.Entry;
                        entry ??= request.SidFontStack.ResolveGmProgram(stats.DominantProgram, "mid", "long", "mid", "retrigger", multispeed)?.Entry;

                        if (entry is not null && SidFontCellKey.TryParse(cellKey, out string r, out string d, out string v, out string a))
                        {
                            var cell = SidFontStack.ResolveCell(entry, r, d, v, a)?.Cell;
                            var baseTier = cell?.Tiers.FirstOrDefault(t => string.Equals(t.Kind, SidFontTierKinds.Dry1v, StringComparison.OrdinalIgnoreCase))
                                ?? cell?.Tiers.FirstOrDefault();
                            if (baseTier is { Layers.Count: > 0 })
                            {
                                var layer0 = baseTier.Layers[0];
                                var g = layer0.ResolveGenome();
                                var f = baseTier.NeedsFilter ? layer0.ResolveFilter() : default;
                                if (f.FiltEnabled != 0)
                                    f = f with { FiltVoiceMask = (byte)(f.FiltVoiceMask | 0x01) };
                                bool c6581 = layer0.Chip.Contains("6581", StringComparison.OrdinalIgnoreCase);
                                float calGain = hasMixedChipModels && !c6581 ? cal8580RelTo6581 : 1.0f;
                                float[] wav = SynthesizeVoiceMono(in g, in f, stats.MedianPitch, gate, dyn, sampleRate, c6581 ? (byte)1 : (byte)0, multispeed, layer0.LayerVol);
                                AccumulateMono(sidMix, wav, calGain);
                                if (trk == leadTrack)
                                    AccumulateMono(sidLead, wav, calGain);
                            }
                        }
                    }
                }
            }
            else
            {
                var dryTwinIdSet = new HashSet<int>(dryTwinMap.Values.Select(v => v.DryInstId));
                foreach (int trk in phrase.ActiveTrackIndices)
                {
                    if (!phrase.TrackAmbitus.TryGetValue(trk, out var stats))
                        continue;

                    var repEv = phrase.Events.FirstOrDefault(e => e.Trk == trk && e.R0 >= phrase.StartRow && e.R0 < phrase.EndRow)
                        ?? phrase.Events.FirstOrDefault(e => e.Trk == trk);
                    if (repEv is null || !optimizedEventInstMap.TryGetValue(repEv.Id, out int rawInstId)
                        || rawInstId < 1 || rawInstId > optimizedInstruments.Count)
                    {
                        continue;
                    }

                    int[] layerChips = dec is not null && dec.TrackLayerChips.TryGetValue(trk, out var lc) && lc.Length > 0
                        ? lc
                        : [dec?.TrackPrimaryChips.GetValueOrDefault(trk, 0) ?? 0];

                    float gate = (float)Math.Clamp(stats.MedianGateSec, 0.20, 0.85);
                    float dyn = (float)Math.Clamp(stats.MedianDyn, 0.20, 1.0);

                    int chip0 = Math.Clamp(layerChips[0], 0, chipModels.Length - 1);
                    var rawInst = optimizedInstruments[rawInstId - 1];

                    void RenderOptLayer(int layerInstId, int layerChip, byte lVol, int layerIdx)
                    {
                        var cf = dec is not null && dec.ChipFilters.TryGetValue(layerChip, out var cfDec)
                            ? cfDec
                            : new ChipFilterDecision(ChipFilterPolicy.Bypass, null, default, []);

                        int effId = layerInstId;
                        if (layerIdx == 0
                            && cf.Policy == ChipFilterPolicy.ExclusiveOwnerPlusDryTwins
                            && cf.DryTwinTrackIndices.Contains(trk)
                            && dryTwinMap.TryGetValue(layerInstId, out var dtFb)
                            && dtFb.DryInstId >= 1 && dtFb.DryInstId <= optimizedInstruments.Count)
                        {
                            effId = dtFb.DryInstId;
                        }

                        var layerInst = optimizedInstruments[effId - 1];
                        bool isExplicitDry = FilterMaskAndCoherencePrimitives.IsExplicitlyDryInstrument(
                            effId, layerInst, origInstFp: null, dryTwinIds: dryTwinIdSet);
                        bool c6581 = chipModels[layerChip].Contains("6581", StringComparison.OrdinalIgnoreCase);
                        byte chipFlag = c6581 ? (byte)1 : (byte)0;
                        byte masterVol = overrideMasterVolTimeline is { Count: > 0 }
                            ? ResolveTimelineMasterVol(overrideMasterVolTimeline, layerChip, phrase.StartRow)
                            : (dec?.ChipMasterVols.GetValueOrDefault(layerChip, (byte)15) ?? (byte)15);
                        float masterGain = Math.Clamp(masterVol, (byte)1, (byte)15) / 15.0f;
                        float calGain = hasMixedChipModels && !c6581 ? cal8580RelTo6581 : 1.0f;

                        var (g, f, _, _) = GenomeTables.ReadGenomeDetailed(layerInst, optimizedTables, multispeed);

                        NativeFilterSpec chipSecFilter = default;
                        if (optimizedSectionFtPtrsByChip.TryGetValue(layerChip, out var chipSecMap)
                            && chipSecMap.TryGetValue(phrase.Index, out int secFp) && secFp > 0)
                        {
                            chipSecFilter = ReadFilterFromFtPtr(optimizedTables, secFp, multispeed);
                        }
                        else if (cf.Policy != ChipFilterPolicy.Bypass)
                        {
                            chipSecFilter = cf.FilterSpec;
                        }

                        if (!isExplicitDry && chipSecFilter.FiltEnabled != 0
                            && (cf.Policy is ChipFilterPolicy.SharedCompromise or ChipFilterPolicy.Bypass))
                        {
                            f = chipSecFilter;
                        }
                        if (f.FiltEnabled != 0 && !isExplicitDry)
                            f = f with { FiltVoiceMask = (byte)(f.FiltVoiceMask | 0x01) };

                        float[] wav = SynthesizeVoiceMono(in g, in f, stats.MedianPitch, gate, dyn, sampleRate, chipFlag, multispeed, lVol);
                        AccumulateMono(sidMix, wav, masterGain * calGain);
                        if (trk == leadTrack)
                            AccumulateMono(sidLead, wav, masterGain * calGain);
                    }

                    RenderOptLayer(rawInstId, chip0, Math.Clamp(rawInst.PrimaryLayerVol, (byte)1, (byte)15), 0);
                    if (rawInst.ExtraLayers is { Count: > 0 } extras)
                    {
                        for (int exIdx = 0; exIdx < extras.Count; exIdx++)
                        {
                            var sp = extras[exIdx];
                            if (sp.InstId < 1 || sp.InstId > optimizedInstruments.Count)
                                continue;
                            int targetChip = (exIdx + 1) < layerChips.Length
                                ? Math.Clamp(layerChips[exIdx + 1], 0, chipModels.Length - 1)
                                : (sp.CrossChip ? (chip0 + Math.Max(1, sp.TargetChipOffset)) % chipModels.Length : chip0);
                            byte sVol = Math.Clamp(sp.LayerVol > 0 ? sp.LayerVol : optimizedInstruments[sp.InstId - 1].PrimaryLayerVol, (byte)1, (byte)15);
                            RenderOptLayer(sp.InstId, targetChip, sVol, exIdx + 1);
                        }
                    }
                }
            }

            var phScore = ComputeNormalizedMixScoreFromAudio(refMix, sidMix, refLead, sidLead, (int)sampleRate);
            double w = Math.Max(0.05, (phrase.EndRow - phrase.StartRow) * secPerRow);
            sumChroma += w * phScore.ChromaLoss;
            sumMultiBand += w * phScore.MultiBandSpectralBalanceLoss;
            sumErb2d += w * phScore.Erb2DContrastLoss;
            sumLeadAccomp += w * phScore.LeadAccompSeparationLoss;
            sumDcPeak += w * phScore.RefRelativeDcAndPeakPenalty;
            weightSum += w;
        }

        if (weightSum <= 0.0)
            return new MixScoreBreakdown(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);

        double chroma = Math.Clamp(sumChroma / weightSum, 0.0, 1.0);
        double multiBand = Math.Clamp(sumMultiBand / weightSum, 0.0, 1.0);
        double erb2d = Math.Clamp(sumErb2d / weightSum, 0.0, 1.0);
        double leadAccomp = Math.Clamp(sumLeadAccomp / weightSum, 0.0, 1.0);
        double dcPeak = Math.Clamp(sumDcPeak / weightSum, 0.0, 1.0);
        double total = 0.30 * chroma + 0.25 * multiBand + 0.25 * erb2d + 0.15 * leadAccomp + 0.05 * dcPeak;

        return new MixScoreBreakdown(chroma, multiBand, erb2d, leadAccomp, dcPeak, total);
    }

    internal static MixScoreBreakdown ComputeNormalizedMixScoreFromAudio(
        ReadOnlySpan<float> refMono,
        ReadOnlySpan<float> sidMono,
        ReadOnlySpan<float> refLeadMono,
        ReadOnlySpan<float> sidLeadMono,
        int sampleRate)
    {
        if (sampleRate <= 0 || (refMono.IsEmpty && sidMono.IsEmpty))
            return new MixScoreBreakdown(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);

        double refRms = ComputeRms(refMono);
        double sidRms = ComputeRms(sidMono);
        if (refRms < 1e-7 && sidRms < 1e-7)
            return new MixScoreBreakdown(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);

        var (refMean, refPeak) = MeasureMeanAndPeak(refMono);
        var (sidMean, sidPeak) = MeasureMeanAndPeak(sidMono);
        double refDcRatio = Math.Abs(refMean) / Math.Max(1e-6, refPeak);
        double sidDcRatio = Math.Abs(sidMean) / Math.Max(1e-6, sidPeak);
        double dcAndPeakPenalty = Math.Min(
            1.0,
            Math.Max(0.0, sidDcRatio - refDcRatio - 0.05) * 3.0
            + Math.Max(0.0, sidPeak - Math.Max(refPeak, 0.90)) * 5.0);

        if (refRms < 1e-7 || sidRms < 1e-7)
        {
            double missTotal = 0.30 + 0.25 + 0.25 + 0.15 + 0.05 * dcAndPeakPenalty;
            return new MixScoreBreakdown(1.0, 1.0, 1.0, 1.0, dcAndPeakPenalty, missTotal);
        }

        int len = Math.Max(refMono.Length, sidMono.Length);
        int fftSize = sampleRate >= 32000 ? 4096 : 2048;
        int bits = fftSize == 4096 ? 12 : 11;
        int halfFft = fftSize / 2;
        int hop = fftSize / 2;

        var frameStarts = new List<int>(64);
        if (len <= fftSize)
        {
            frameStarts.Add(0);
        }
        else
        {
            int rawFrames = (len - fftSize) / hop + 1;
            int step = rawFrames > 64 ? Math.Max(hop, (len - fftSize) / 63) : hop;
            for (int ws = 0; ws + fftSize <= len && frameStarts.Count < 64; ws += step)
                frameStarts.Add(ws);
            if (frameStarts.Count == 0)
                frameStarts.Add(0);
        }

        int numFrames = frameStarts.Count;
        double invRefRms = 1.0 / Math.Max(1e-6, refRms);
        double invSidRms = 1.0 / Math.Max(1e-6, sidRms);

        // Precompute 24 ERB band bin intervals across 50 Hz .. min(10 kHz, 0.45*sr)
        const int numErbBands = 24;
        double erbMin = 21.4 * Math.Log10(1.0 + 0.00437 * 50.0);
        double erbMax = 21.4 * Math.Log10(1.0 + 0.00437 * Math.Min(10000.0, sampleRate * 0.45));
        var erbK0 = new int[numErbBands];
        var erbK1 = new int[numErbBands];
        for (int b = 0; b < numErbBands; b++)
        {
            double eLo = erbMin + (erbMax - erbMin) * b / numErbBands;
            double eHi = erbMin + (erbMax - erbMin) * (b + 1) / numErbBands;
            double fLo = (Math.Pow(10.0, eLo / 21.4) - 1.0) / 0.00437;
            double fHi = (Math.Pow(10.0, eHi / 21.4) - 1.0) / 0.00437;
            erbK0[b] = Math.Clamp((int)Math.Floor(fLo * fftSize / sampleRate), 1, halfFft - 1);
            erbK1[b] = Math.Clamp((int)Math.Ceiling(fHi * fftSize / sampleRate), erbK0[b], halfFft - 1);
        }

        var refErb = new double[numFrames * numErbBands];
        var sidErb = new double[numFrames * numErbBands];
        var ref5 = new double[5];
        var sid5 = new double[5];
        double refMidHi = 0.0;
        double refLow = 0.0;
        double sidMidHi = 0.0;
        double sidLow = 0.0;

        double chromaSimSum = 0.0;
        int activeChromaFrames = 0;

        var reRef = new double[fftSize];
        var imRef = new double[fftSize];
        var reSid = new double[fftSize];
        var imSid = new double[fftSize];
        var powRef = new double[halfFft];
        var powSid = new double[halfFft];
        var refChroma = new double[12];
        var sidChroma = new double[12];

        for (int fi = 0; fi < numFrames; fi++)
        {
            int ws = frameStarts[fi];
            int winCount = Math.Min(fftSize, len - ws);
            Array.Clear(reRef);
            Array.Clear(imRef);
            Array.Clear(reSid);
            Array.Clear(imSid);

            double frameRefSq = 0.0;
            double frameSidSq = 0.0;
            double denomHann = Math.Max(1, winCount - 1);
            for (int i = 0; i < winCount; i++)
            {
                double hann = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / denomHann);
                int idx = ws + i;
                double rVal = idx < refMono.Length && float.IsFinite(refMono[idx]) ? refMono[idx] : 0.0;
                double sVal = idx < sidMono.Length && float.IsFinite(sidMono[idx]) ? sidMono[idx] : 0.0;
                frameRefSq += rVal * rVal;
                frameSidSq += sVal * sVal;
                reRef[i] = rVal * invRefRms * hann;
                reSid[i] = sVal * invSidRms * hann;
            }

            RunRadix2Fft(reRef, imRef, fftSize, bits);
            RunRadix2Fft(reSid, imSid, fftSize, bits);

            for (int k = 1; k < halfFft; k++)
            {
                double pr = reRef[k] * reRef[k] + imRef[k] * imRef[k];
                double ps = reSid[k] * reSid[k] + imSid[k] * imSid[k];
                powRef[k] = pr;
                powSid[k] = ps;

                double freq = k * (double)sampleRate / fftSize;
                int band5 = freq < 30.0 ? 0
                    : freq < 200.0 ? 1
                    : freq < 800.0 ? 2
                    : freq < 2500.0 ? 3
                    : (freq <= 8000.0 ? 4 : -1);
                if (band5 >= 0)
                {
                    ref5[band5] += pr;
                    sid5[band5] += ps;
                }

                if (freq is >= 30.0 and < 800.0)
                {
                    refLow += pr;
                    sidLow += ps;
                }
                else if (freq is >= 800.0 and <= 8000.0)
                {
                    refMidHi += pr;
                    sidMidHi += ps;
                }
            }

            int erbOffset = fi * numErbBands;
            for (int b = 0; b < numErbBands; b++)
            {
                int k0 = erbK0[b];
                int k1 = erbK1[b];
                double eR = 0.0;
                double eS = 0.0;
                for (int k = k0; k <= k1; k++)
                {
                    eR += powRef[k];
                    eS += powSid[k];
                }
                int cnt = Math.Max(1, k1 - k0 + 1);
                refErb[erbOffset + b] = Math.Log10(1e-6 + eR / cnt);
                sidErb[erbOffset + b] = Math.Log10(1e-6 + eS / cnt);
            }

            double frameRefRms = Math.Sqrt(frameRefSq / Math.Max(1, winCount));
            double frameSidRms = Math.Sqrt(frameSidSq / Math.Max(1, winCount));
            if (frameRefRms >= 0.05 * refRms || frameSidRms >= 0.05 * sidRms)
            {
                Array.Clear(refChroma);
                Array.Clear(sidChroma);
                for (int k = 1; k < halfFft; k++)
                {
                    double freq = k * (double)sampleRate / fftSize;
                    if (freq < 65.0 || freq > 4200.0)
                        continue;
                    int midi = (int)Math.Round(69.0 + 12.0 * Math.Log2(freq / 440.0));
                    int pc = ((midi % 12) + 12) % 12;
                    refChroma[pc] += Math.Sqrt(powRef[k]);
                    sidChroma[pc] += Math.Sqrt(powSid[k]);
                }

                double dot = 0.0;
                double normR = 0.0;
                double normS = 0.0;
                for (int c = 0; c < 12; c++)
                {
                    dot += refChroma[c] * sidChroma[c];
                    normR += refChroma[c] * refChroma[c];
                    normS += sidChroma[c] * sidChroma[c];
                }
                double denom = Math.Sqrt(normR) * Math.Sqrt(normS);
                if (normR > 1e-12 || normS > 1e-12)
                {
                    double sim = denom > 1e-12 ? dot / denom : 0.0;
                    chromaSimSum += sim;
                    activeChromaFrames++;
                }
            }
        }

        double meanChromaSim = activeChromaFrames > 0 ? chromaSimSum / activeChromaFrames : 1.0;
        double chromaLoss = Math.Clamp(1.0 - Math.Max(0.0, meanChromaSim), 0.0, 1.0);

        double totRef5 = Math.Max(1e-12, ref5[0] + ref5[1] + ref5[2] + ref5[3] + ref5[4]);
        double totSid5 = Math.Max(1e-12, sid5[0] + sid5[1] + sid5[2] + sid5[3] + sid5[4]);
        double sumL1 = 0.0;
        for (int b = 0; b < 5; b++)
            sumL1 += Math.Abs(ref5[b] / totRef5 - sid5[b] / totSid5);
        double multiBandLoss = Math.Clamp((sumL1 / 5.0) * 2.5, 0.0, 1.0);

        double erbCorr = ComputePearsonCorrelation(refErb, sidErb);
        double erb2dLoss = Math.Clamp(0.5 * (1.0 - erbCorr), 0.0, 1.0);

        double leadAccompLoss;
        if (!refLeadMono.IsEmpty && !sidLeadMono.IsEmpty)
        {
            double refLeadRms = ComputeRms(refLeadMono);
            double sidLeadRms = ComputeRms(sidLeadMono);
            if (refLeadRms > 1e-7 || sidLeadRms > 1e-7)
            {
                double refProm = Math.Clamp(refLeadRms / Math.Max(1e-6, refRms), 0.0, 1.0);
                double sidProm = Math.Clamp(sidLeadRms / Math.Max(1e-6, sidRms), 0.0, 1.0);
                leadAccompLoss = Math.Clamp(Math.Abs(sidProm - refProm), 0.0, 1.0);
            }
            else
            {
                double refClarity = refMidHi / Math.Max(1e-12, refMidHi + refLow);
                double sidClarity = sidMidHi / Math.Max(1e-12, sidMidHi + sidLow);
                leadAccompLoss = Math.Clamp(Math.Abs(sidClarity - refClarity) * 2.0, 0.0, 1.0);
            }
        }
        else
        {
            double refClarity = refMidHi / Math.Max(1e-12, refMidHi + refLow);
            double sidClarity = sidMidHi / Math.Max(1e-12, sidMidHi + sidLow);
            leadAccompLoss = Math.Clamp(Math.Abs(sidClarity - refClarity) * 2.0, 0.0, 1.0);
        }

        double total = 0.30 * chromaLoss
            + 0.25 * multiBandLoss
            + 0.25 * erb2dLoss
            + 0.15 * leadAccompLoss
            + 0.05 * dcAndPeakPenalty;

        return new MixScoreBreakdown(chromaLoss, multiBandLoss, erb2dLoss, leadAccompLoss, dcAndPeakPenalty, total);
    }

    private static double ComputePearsonCorrelation(double[] a, double[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        if (n < 2)
            return 1.0;

        double meanA = 0.0;
        double meanB = 0.0;
        for (int i = 0; i < n; i++)
        {
            meanA += a[i];
            meanB += b[i];
        }
        meanA /= n;
        meanB /= n;

        double cov = 0.0;
        double varA = 0.0;
        double varB = 0.0;
        for (int i = 0; i < n; i++)
        {
            double da = a[i] - meanA;
            double db = b[i] - meanB;
            cov += da * db;
            varA += da * da;
            varB += db * db;
        }

        if (varA < 1e-12 && varB < 1e-12)
            return 1.0;
        double denom = Math.Sqrt(varA) * Math.Sqrt(varB);
        return denom > 1e-12 ? Math.Clamp(cov / denom, -1.0, 1.0) : 0.0;
    }

    private static void AccumulateMono(float[] dst, float[] src, float gain)
    {
        int n = Math.Min(dst.Length, src.Length);
        for (int i = 0; i < n; i++)
            dst[i] += src[i] * gain;
    }

    private static NativeFilterSpec ReadFilterFromFtPtr(SongTables tables, int ftPtr, int multispeed)
    {
        if (ftPtr < 1 || ftPtr > tables.FtL.Count)
            return default;
        var (_, f, _, _) = GenomeTables.ReadGenomeDetailed(new InstrumentDef { FtPtr = ftPtr }, tables, multispeed);
        return f;
    }

    private static byte ResolveTimelineMasterVol(
        IReadOnlyDictionary<(int ChipIdx, int Row), byte>? timeline,
        int chipIdx,
        int row)
    {
        if (timeline is null || timeline.Count == 0)
            return 15;
        int bestRow = -1;
        byte vol = 15;
        foreach (var (key, v) in timeline)
        {
            if (key.ChipIdx == chipIdx && key.Row <= row && key.Row >= bestRow)
            {
                bestRow = key.Row;
                vol = v;
            }
        }
        return Math.Clamp(vol, (byte)1, (byte)15);
    }

    private static int ResolveInstrumentChip(
        int instId,
        IReadOnlyList<QuantizedEvent> melodicEvents,
        IReadOnlyDictionary<int, int> eventInstMap,
        IReadOnlyDictionary<int, int> instToChip,
        IReadOnlyDictionary<(int SecId, string ProgKey), int> chipAffinityMap,
        IReadOnlyList<(int R0, int R1)> sections)
    {
        if (instToChip.TryGetValue(instId, out int directChip))
            return directChip;

        foreach (var ev in melodicEvents)
        {
            if (!eventInstMap.TryGetValue(ev.Id, out int mapped) || mapped != instId)
                continue;
            int secId = 0;
            for (int si = 0; si < sections.Count; si++)
            {
                if (ev.R0 >= sections[si].R0 && ev.R0 < sections[si].R1)
                {
                    secId = si;
                    break;
                }
            }
            string disambig = BuildDisambiguatedProgKey(ev, shared: true);
            if (chipAffinityMap.TryGetValue((secId, disambig), out int dc))
                return dc;
            return chipAffinityMap.GetValueOrDefault((secId, BuildBaseProgKey(ev)), 0);
        }
        return 0;
    }

    private static List<string> BuildSummaryLines(
        bool ranWithSf2,
        double elapsedSec,
        int phraseCount,
        ArrangementTrellisResult trellis,
        int unifiedSubVariants,
        int durationOverrunFlagged,
        int c1Polished,
        int c1LongGateFixed,
        int c2RefinedPhrases,
        int comboCount,
        double beforeLoss,
        double afterLoss)
    {
        var lines = new List<string>(8)
        {
            $"Analyzed {phraseCount} bar-aligned phrase(s) in {elapsedSec:F2}s ({(ranWithSf2 ? "SF2 + Trellis" : "Trellis-only")}).",
            $"Mix loss: {beforeLoss:F3} -> {afterLoss:F3} ({trellis.ResolvedFilterConflicts} filter conflict(s) resolved, {trellis.ChipVolumeAdjustments} $D418 volume shift(s), {trellis.TierChanges} tier transition(s)).",
        };

        if (unifiedSubVariants > 0)
            lines.Add($"Unified {unifiedSubVariants} redundant ambitus sub-variant(s) to preserve timbral coherence.");

        if (durationOverrunFlagged > 0 || c1LongGateFixed > 0)
            lines.Add($"Duration-overrun guard: flagged {durationOverrunFlagged} long-note tail(s), polished {c1LongGateFixed} via extended-gate SF2 probes.");

        if (ranWithSf2 && (c1Polished > 0 || c2RefinedPhrases > 0))
            lines.Add($"SF2 refinement: polished {c1Polished} compromised patch(es) and co-refined {c2RefinedPhrases} polyphonic phrase(s).");

        if (comboCount > 0)
            lines.Add($"Detected {comboCount} combo instrument consolidation suggestion(s).");

        return lines;
    }

    private static SongTables CloneTables(SongTables src) => src.Clone();

    private static string BuildBaseProgKey(QuantizedEvent ev) =>
        SidFont.SidFontPostOptimizer.BuildProgKey(ev);

    private static string BuildDisambiguatedProgKey(QuantizedEvent ev, bool shared)
    {
        string baseKey = BuildBaseProgKey(ev);
        if (!shared)
            return baseKey;
        return $"{baseKey}:t{ev.Trk}";
    }
}
