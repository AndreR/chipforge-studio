using ChipForge.Core.Autotune;
using ChipForge.Core.SidFont;

namespace ChipForge.Core.MixOptimization;

public enum ChipFilterPolicy
{
    Bypass = 0,
    ExclusiveOwner = 1,
    SharedCompromise = 2,
    ExclusiveOwnerPlusDryTwins = 3,
}

/// <summary>
/// Per-track ambitus, cross-variant coherence, and duration-overrun analysis produced prior to trellis DP.
/// </summary>
public sealed record TrackAmbitusAnalysis
{
    public int TrackIndex { get; init; }
    public int DominantProgram { get; init; }
    public string? SidFontEntryId { get; init; }
    public string UnifiedCellKey { get; init; } = "mid/long/mid/retrigger";
    public bool UnifyToSingleCell { get; init; }
    public int CollapsedSubVariantCount { get; init; }
    public bool NeedsSeamPolish { get; init; }
    public string? SeamCellKey { get; init; }
    public int MinPitch { get; init; }
    public int MedianPitch { get; init; }
    public int MaxPitch { get; init; }
    public int MedianVelocity { get; init; }
    public double MedianDyn { get; init; } = 1.0;
    public double MedianGateSec { get; init; }
    public double MaxGateSec { get; init; }
    public double CellTestedGateSec { get; init; } = 1.10;
    public bool NeedsLongGateCheck { get; init; }
    public double TargetMaxGateSec { get; init; }
    public bool HasLateTailModulation { get; init; }
    public double MaxLossDelta { get; init; }
    public double MaxLufsDeltaDb { get; init; }
    public bool HasTimbralDiscontinuity { get; init; }
    public string Reason { get; init; } = "";
}

/// <summary>
/// Resolved chip filter specification for one chip in one phrase.
/// </summary>
public sealed record ChipFilterDecision(
    ChipFilterPolicy Policy,
    int? OwnerTrackIndex,
    NativeFilterSpec FilterSpec,
    IReadOnlyList<int> DryTwinTrackIndices);

/// <summary>
/// Trellis-resolved arrangement decision for one <see cref="MusicalPhrase"/>.
/// </summary>
public sealed record ArrangementPhraseDecision
{
    public int PhraseIndex { get; init; }
    public int StartRow { get; init; }
    public int EndRow { get; init; }
    public bool PrecededByRest { get; init; }
    public Dictionary<int, string> TrackTiers { get; init; } = [];
    public Dictionary<int, int> TrackPrimaryChips { get; init; } = [];
    public Dictionary<int, int[]> TrackLayerChips { get; init; } = [];
    public Dictionary<int, string> TrackCellKeys { get; init; } = [];
    public Dictionary<int, byte> ChipMasterVols { get; init; } = [];
    public Dictionary<int, double> ChipVolMismatchLoss { get; init; } = [];
    public Dictionary<int, ChipFilterDecision> ChipFilters { get; init; } = [];
    public double PhraseLoss { get; init; }
    public double TransitionLoss { get; init; }
}

/// <summary>
/// Complete output of <see cref="ArrangementTrellisOptimizer.OptimizeArrangement"/>.
/// </summary>
public sealed record ArrangementTrellisResult
{
    public List<ArrangementPhraseDecision> PhraseDecisions { get; init; } = [];
    public double BaselineMixLoss { get; init; }
    public double OptimizedMixLoss { get; init; }
    public int ResolvedFilterConflicts { get; init; }
    public int ChipVolumeAdjustments { get; init; }
    public int TierChanges { get; init; }
}

/// <summary>
/// Stage B: Analyzes track ambitus coherence &amp; duration-overrun tails, then solves a macro-level
/// beam-Viterbi arrangement trellis over <see cref="MusicalPhrase"/> sequences.
/// </summary>
public static class ArrangementTrellisOptimizer
{
    private const int BeamWidth = 24;
    private const int MaxBranchingTracksPerPhrase = 6;

    private static readonly string[] CandidateTierOrder =
    [
        SidFontTierKinds.CrossSid6v,
        SidFontTierKinds.CrossSid4v,
        SidFontTierKinds.CrossSid3v,
        SidFontTierKinds.CrossSid2v,
        SidFontTierKinds.SameChip3v,
        SidFontTierKinds.SameChip2v,
        SidFontTierKinds.Filtered1v,
        SidFontTierKinds.Dry1v,
    ];

    public static double GetTestedGateSecForDurationBucket(string? duration) =>
        duration?.Trim().ToLowerInvariant() switch
        {
            "short" => 0.35,
            "sustained" => 2.50,
            _ => 1.10, // "long" or "any"
        };

    /// <summary>
    /// Inspects each melodic track's full played `[MinPitch..MaxPitch]` x `[soft..hard]` x duration space,
    /// detects sub-variant timbre discontinuities, unifies coherent cells, and runs the Duration-Overrun Guard.
    /// </summary>
    public static List<TrackAmbitusAnalysis> AnalyzeTrackAmbitusAndCoherence(
        IReadOnlyList<QuantizedEvent> events,
        double secPerRow,
        SidFontStack? sidFontStack,
        int numSids,
        string[] chipModels,
        bool filterAllowed,
        int multispeed,
        IReadOnlyList<TrackOverride>? trackOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(events);

        double safeSecPerRow = Math.Clamp(secPerRow, 0.002, 1.0);
        string[] effChips = chipModels is { Length: > 0 } ? chipModels : ["8580"];
        int maxVoices = Math.Clamp(numSids, 1, 3) * 3;
        var overrideByTrack = trackOverrides?
            .Where(o => !string.IsNullOrWhiteSpace(o.SidFontEntryId)
                || !string.IsNullOrWhiteSpace(o.SidFontTierKind)
                || !string.IsNullOrWhiteSpace(o.SidFontEntryName))
            .GroupBy(o => o.TrackIndex)
            .ToDictionary(g => g.Key, g => g.Last()) ?? [];

        var melodicByTrack = events
            .Where(e => !e.IsDrum && !e.RawDrumNote.HasValue)
            .GroupBy(e => e.Trk)
            .OrderBy(g => g.Key);

        var results = new List<TrackAmbitusAnalysis>();
        foreach (var trkGrp in melodicByTrack)
        {
            int trk = trkGrp.Key;
            var trkEvs = trkGrp.ToList();
            if (trkEvs.Count == 0)
                continue;

            var pitches = trkEvs.Select(e => e.Pitch).OrderBy(p => p).ToArray();
            var gates = trkEvs.Select(e => Math.Max(1, e.R1 - e.R0) * safeSecPerRow).OrderBy(g => g).ToArray();

            static double WeightedMedian(IReadOnlyList<(double Val, double Weight)> items)
            {
                if (items.Count == 0)
                    return 0.0;
                var sorted = items.OrderBy(x => x.Val).ToArray();
                double totalW = sorted.Sum(x => x.Weight);
                if (totalW <= 0.0)
                    return sorted[sorted.Length / 2].Val;
                double half = totalW * 0.5;
                double acc = 0.0;
                for (int i = 0; i < sorted.Length; i++)
                {
                    acc += sorted[i].Weight;
                    if (acc >= half)
                        return sorted[i].Val;
                }
                return sorted[^1].Val;
            }

            var pitchW = new List<(double Val, double Weight)>(trkEvs.Count);
            var velW = new List<(double Val, double Weight)>(trkEvs.Count);
            var dynW = new List<(double Val, double Weight)>(trkEvs.Count);
            foreach (var ev in trkEvs)
            {
                double gSec = Math.Max(1, ev.R1 - ev.R0) * safeSecPerRow;
                double dVal = Math.Clamp(ev.Dyn, 0.08, 1.0);
                double w = gSec * dVal;
                pitchW.Add((ev.Pitch, w));
                velW.Add((Math.Clamp(ev.Vel, 1, 127), w));
                dynW.Add((dVal, w));
            }

            int minPitch = pitches[0];
            int medPitch = (int)Math.Round(WeightedMedian(pitchW));
            int maxPitch = pitches[^1];
            int medVel = Math.Clamp((int)Math.Round(WeightedMedian(velW)), 1, 127);
            double medDyn = Math.Clamp(WeightedMedian(dynW), 0.08, 1.0);
            // Keep medGate unweighted so occasional long-tail notes still trigger NeedsLongGateCheck
            // while sameDurationBucket prevents forceUnified from merging distinct duration buckets.
            double medGate = Math.Max(0.05, gates[gates.Length / 2]);
            double p85Gate = gates[(int)Math.Floor(0.85 * (gates.Length - 1))];
            double maxGate = gates[^1];
            double totalGateWeight = 0.0;
            double sustainedGateWeight = 0.0;
            for (int ei = 0; ei < trkEvs.Count; ei++)
            {
                double gSec = Math.Max(1, trkEvs[ei].R1 - trkEvs[ei].R0) * safeSecPerRow;
                totalGateWeight += gSec;
                if (gSec >= 0.45)
                    sustainedGateWeight += gSec;
            }
            bool hasGenuineSustainedNotes = p85Gate >= 0.45
                || (maxGate >= 0.45 && totalGateWeight > 0.0 && (sustainedGateWeight / totalGateWeight) >= 0.25);

            int domProg = trkEvs
                .GroupBy(e => e.Prog)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key)
                .First().Key;

            bool domLegato = trkEvs.Count(e => e.Legato) * 2 >= trkEvs.Count;
            overrideByTrack.TryGetValue(trk, out var trkOv);

            string medDur = SidFontAutotuneHook.ClassifyDuration(medGate);
            string medVelBand = SidFontAutotuneHook.ClassifyVelocity(medVel, medDyn);
            string medArt = domLegato ? "legato" : "retrigger";

            SidFontEntry? entry = null;
            int[]? regAnchors = null;
            if (sidFontStack is not null)
            {
                if (!string.IsNullOrWhiteSpace(trkOv?.SidFontEntryId))
                    entry = sidFontStack.ResolveById(trkOv.SidFontEntryId!, multispeed)?.Entry;
                else
                    entry = sidFontStack.ResolveGmProgram(domProg, "mid", medDur, medVelBand, medArt, multispeed)?.Entry;

                regAnchors = entry?.RegisterAnchors;
            }

            string unifiedReg = SidFontAutotuneHook.ClassifyRegister(medPitch, regAnchors);
            string unifiedKey = SidFontCellKey.Format(unifiedReg, medDur, medVelBand, medArt);
            double cellTestedGate = GetTestedGateSecForDurationBucket(medDur);

            if (entry is null)
            {
                bool longOverrunNoFont = maxGate > cellTestedGate * 1.35;
                results.Add(new TrackAmbitusAnalysis
                {
                    TrackIndex = trk,
                    DominantProgram = domProg,
                    SidFontEntryId = null,
                    UnifiedCellKey = unifiedKey,
                    UnifyToSingleCell = true,
                    CollapsedSubVariantCount = 0,
                    NeedsSeamPolish = false,
                    MinPitch = minPitch,
                    MedianPitch = medPitch,
                    MaxPitch = maxPitch,
                    MedianVelocity = medVel,
                    MedianDyn = medDyn,
                    MedianGateSec = medGate,
                    MaxGateSec = maxGate,
                    CellTestedGateSec = cellTestedGate,
                    NeedsLongGateCheck = longOverrunNoFont,
                    TargetMaxGateSec = longOverrunNoFont ? Math.Clamp(maxGate, 0.5, 3.5) : 0.0,
                    HasLateTailModulation = false,
                    Reason = longOverrunNoFont ? "No SidFont entry; flagged long-gate probe" : "No SidFont entry; unified default",
                });
                continue;
            }

            // Inspect visited cells across [minPitch, medPitch, maxPitch] x [soft, mid, hard] x actual durations.
            var visitedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { unifiedKey };
            foreach (var ev in trkEvs)
            {
                string r = SidFontAutotuneHook.ClassifyRegister(ev.Pitch, regAnchors);
                double gSec = Math.Max(1, ev.R1 - ev.R0) * safeSecPerRow;
                string d = SidFontAutotuneHook.ClassifyDuration(gSec);
                string v = SidFontAutotuneHook.ClassifyVelocity(ev.Vel, ev.Dyn);
                string a = ev.Legato ? "legato" : medArt;
                visitedKeys.Add(SidFontCellKey.Format(r, d, v, a));
            }

            var resolvedCells = new Dictionary<string, (SidFontCell Cell, SidFontTier Tier)>(StringComparer.OrdinalIgnoreCase);
            foreach (string vk in visitedKeys)
            {
                if (!SidFontCellKey.TryParse(vk, out string vr, out string vd, out string vv, out string va))
                    continue;
                var resCell = SidFontStack.ResolveCell(entry, vr, vd, vv, va);
                if (resCell is null)
                    continue;
                var tierSel = SidFontAutotuneHook.SelectExportableBestTier(
                    resCell.Value.Cell,
                    maxVoices,
                    effChips,
                    filterAllowed,
                    maxWtRows: 16,
                    trkOv?.SidFontTierKind);
                if (tierSel is not null)
                    resolvedCells[vk] = (resCell.Value.Cell, tierSel.Tier);
            }

            if (!resolvedCells.TryGetValue(unifiedKey, out var basePair) && resolvedCells.Count > 0)
            {
                var first = resolvedCells.First();
                unifiedKey = first.Key;
                basePair = first.Value;
            }

            int distinctPhysicalCells = resolvedCells.Values
                .Select(x => SidFontCellKey.Format(x.Cell.Register, x.Cell.Duration, x.Cell.VelocityBand, x.Cell.Articulation))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();

            double maxLossDelta = 0.0;
            double maxLufsDelta = 0.0;
            bool hasTimbralDiscontinuity = false;
            string? worstSeamKey = null;
            double worstSeamScore = 0.0;

            if (resolvedCells.TryGetValue(unifiedKey, out basePair))
            {
                foreach (var (vk, (cell, tier)) in resolvedCells)
                {
                    if (string.Equals(vk, unifiedKey, StringComparison.OrdinalIgnoreCase))
                        continue;

                    double lossDelta = FilterMaskAndCoherencePrimitives.ResolveCrossEvalDelta(entry, unifiedKey, basePair.Tier, vk, tier);
                    double lufsA = basePair.Tier.LoudnessDb ?? basePair.Cell.LoudnessDb;
                    double lufsB = tier.LoudnessDb ?? cell.LoudnessDb;
                    double lufsDelta = Math.Abs(lufsA - lufsB);

                    double seamDist = FilterMaskAndCoherencePrimitives.ComputePatchSeamDistance(basePair.Tier, tier);
                    bool timbreMismatch = seamDist >= 0.65
                        || FilterMaskAndCoherencePrimitives.HasEnvelopeOrPitchDiscontinuity(basePair.Tier, tier);

                    if (lufsDelta > 3.5)
                        timbreMismatch = true;

                    maxLossDelta = Math.Max(maxLossDelta, lossDelta);
                    maxLufsDelta = Math.Max(maxLufsDelta, lufsDelta);
                    if (timbreMismatch)
                        hasTimbralDiscontinuity = true;

                    double seamScore = lossDelta + (lufsDelta > 3.5 ? 0.25 * (lufsDelta - 3.5) : 0.0) + 0.4 * seamDist;
                    if (seamScore > worstSeamScore)
                    {
                        worstSeamScore = seamScore;
                        worstSeamKey = vk;
                    }
                }
            }

            int pitchAmbitus = maxPitch - minPitch;
            bool unify = distinctPhysicalCells > 1 && (pitchAmbitus <= 18 || maxLossDelta <= 0.025 || hasTimbralDiscontinuity);
            bool needsSeamPolish = distinctPhysicalCells > 1 && (hasTimbralDiscontinuity || maxLossDelta > 0.025);
            int collapsedCount = unify ? Math.Max(0, distinctPhysicalCells - 1) : 0;

            // Duration-Overrun Guard (Untested Long-Note Tail Check)
            if (SidFontCellKey.TryParse(unifiedKey, out string uReg, out string uDur, out string uVel, out string uArt))
            {
                cellTestedGate = GetTestedGateSecForDurationBucket(uDur);
            }
            else
            {
                uReg = unifiedReg;
                uDur = medDur;
                uVel = medVelBand;
                uArt = medArt;
            }

            bool needsLongGateCheck = false;
            double targetMaxGateSec = 0.0;
            bool hasLateTailMod = false;

            if (resolvedCells.TryGetValue(unifiedKey, out basePair))
            {
                hasLateTailMod = HasLateTailModulationRisk(basePair.Tier);
                static bool IsAllZeroSustain(SidFontTier tier) =>
                    tier.Layers.Count > 0 && tier.Layers.All(l =>
                    {
                        var g = l.ResolveGenome();
                        return ((FilterMaskAndCoherencePrimitives.ResolveEffectiveAdsr(in g).Sr >> 4) & 0x0F) == 0;
                    });

                bool shortPluckWithSustainedNotes =
                    string.Equals(uDur, "short", StringComparison.OrdinalIgnoreCase)
                    && IsAllZeroSustain(basePair.Tier)
                    && hasGenuineSustainedNotes;

                if (maxGate > cellTestedGate * 1.35 || shortPluckWithSustainedNotes)
                {
                    bool upgradedCell = false;
                    string[] longerDurs = uDur switch
                    {
                        "short" => ["long", "sustained"],
                        "long" => ["sustained"],
                        _ => [],
                    };

                    foreach (string candDur in longerDurs)
                    {
                        double candTested = GetTestedGateSecForDurationBucket(candDur);
                        var candRes = SidFontStack.ResolveCell(entry, uReg, candDur, uVel, uArt);
                        if (candRes is null)
                            continue;
                        if (!string.Equals(candRes.Value.Cell.Duration, candDur, StringComparison.OrdinalIgnoreCase))
                            continue;

                        var candSel = SidFontAutotuneHook.SelectExportableBestTier(
                            candRes.Value.Cell, maxVoices, effChips, filterAllowed, 16, trkOv?.SidFontTierKind);
                        if (candSel is null || candSel.Tier.Layers.Count == 0 || basePair.Tier.Layers.Count == 0)
                            continue;

                        bool candHasSustain = !IsAllZeroSustain(candSel.Tier);
                        bool pluckToSustainUpgrade = shortPluckWithSustainedNotes && candHasSustain;
                        double seamDist = FilterMaskAndCoherencePrimitives.ComputePatchSeamDistance(basePair.Tier, candSel.Tier);
                        bool compatible = pluckToSustainUpgrade
                            // Allow the intentional zero-sustain->sustaining envelope jump while blocking unrelated wave/filter/mod jumps.
                            ? (candSel.Tier.Loss <= basePair.Tier.Loss + 0.22f && seamDist < 1.25)
                            : (seamDist < 0.65 && Math.Abs(candSel.Tier.Loss - basePair.Tier.Loss) <= 0.15f);
                        if (compatible)
                        {
                            unifiedKey = SidFontCellKey.Format(uReg, candDur, uVel, uArt);
                            cellTestedGate = candTested;
                            basePair = (candRes.Value.Cell, candSel.Tier);
                            hasLateTailMod = HasLateTailModulationRisk(candSel.Tier);
                            if (candHasSustain)
                                shortPluckWithSustainedNotes = false;
                            if (maxGate <= cellTestedGate * 1.35 && !shortPluckWithSustainedNotes)
                            {
                                upgradedCell = true;
                                break;
                            }
                        }
                    }

                    if (!upgradedCell && maxGate > cellTestedGate * 1.35)
                    {
                        needsLongGateCheck = true;
                        targetMaxGateSec = Math.Clamp(maxGate, 0.5, 3.5);
                    }
                }

                // Detect GT2 pitch-drift / siren hazards (odd vib_cmp causes cumulative downward drift per cycle;
                // WTBL 0xF1/0xF2 porta commands can drift continuously on held notes).
                if (!needsLongGateCheck && HasPitchDriftHazard(basePair.Tier))
                {
                    needsLongGateCheck = true;
                    hasLateTailMod = true;
                    targetMaxGateSec = Math.Clamp(Math.Max(maxGate, 1.4), 0.5, 3.5);
                }
            }

            string reason = (unify, needsSeamPolish, needsLongGateCheck) switch
            {
                (true, true, true) => $"Unified {collapsedCount} sub-variants; seam polish + long-gate tail ({maxGate:0.2f}s > {cellTestedGate * 1.35:0.2f}s)",
                (true, true, false) => $"Unified {collapsedCount} sub-variants; flagged seam polish",
                (true, false, true) => $"Unified {collapsedCount} sub-variants; flagged long-gate tail ({maxGate:0.2f}s)",
                (true, false, false) => collapsedCount > 0 ? $"Unified {collapsedCount} sub-variants cleanly" : "Coherent single cell",
                (false, true, true) => $"Wide ambitus seam polish + long-gate tail ({maxGate:0.2f}s)",
                (false, true, false) => "Wide ambitus seam discontinuity flagged for polish",
                (false, false, true) => $"Long-gate tail overrun ({maxGate:0.2f}s > {cellTestedGate * 1.35:0.2f}s)",
                _ => "Coherent across ambitus",
            };

            results.Add(new TrackAmbitusAnalysis
            {
                TrackIndex = trk,
                DominantProgram = domProg,
                SidFontEntryId = entry.Id,
                UnifiedCellKey = unifiedKey,
                UnifyToSingleCell = unify,
                CollapsedSubVariantCount = collapsedCount,
                NeedsSeamPolish = needsSeamPolish,
                SeamCellKey = worstSeamKey,
                MinPitch = minPitch,
                MedianPitch = medPitch,
                MaxPitch = maxPitch,
                MedianVelocity = medVel,
                MedianDyn = medDyn,
                MedianGateSec = medGate,
                MaxGateSec = maxGate,
                CellTestedGateSec = cellTestedGate,
                NeedsLongGateCheck = needsLongGateCheck,
                TargetMaxGateSec = targetMaxGateSec,
                HasLateTailModulation = hasLateTailMod,
                MaxLossDelta = maxLossDelta,
                MaxLufsDeltaDb = maxLufsDelta,
                HasTimbralDiscontinuity = hasTimbralDiscontinuity,
                Reason = reason,
            });
        }

        return results;
    }

    /// <summary>
    /// Solves the macro-level phrase arrangement trellis via beam-pruned Viterbi DP.
    /// </summary>
    public static ArrangementTrellisResult OptimizeArrangement(
        IReadOnlyList<MusicalPhrase> phrases,
        IReadOnlyDictionary<int, TrackAmbitusAnalysis> trackAnalyses,
        IReadOnlyList<InstrumentDef> baselineInstruments,
        SongTables baselineTables,
        SidFontStack? sidFontStack,
        int numSids,
        string[] chipModels,
        bool filterAllowed,
        bool layering,
        int multispeed,
        IReadOnlyDictionary<int, int>? baselineEventInstMap = null,
        IReadOnlyList<TrackOverride>? trackOverrides = null,
        StereoStageMode stereoStage = StereoStageMode.Orchestral,
        bool allowDynamicMasterVol = true,
        AudibilityMode audibilityMode = AudibilityMode.Conservative,
        int? maxRamBytes = null,
        VoiceAllocationMode voiceAlloc = VoiceAllocationMode.Auto,
        bool preferTrackOverrides = true,
        bool useLoadedInstrumentsOnly = false)
    {
        ArgumentNullException.ThrowIfNull(phrases);
        ArgumentNullException.ThrowIfNull(trackAnalyses);
        ArgumentNullException.ThrowIfNull(baselineInstruments);
        ArgumentNullException.ThrowIfNull(baselineTables);

        if (phrases.Count == 0)
            return new ArrangementTrellisResult();

        int safeNumSids = Math.Clamp(numSids, 1, 3);
        string[] effChips = chipModels is { Length: > 0 }
            ? chipModels
            : Enumerable.Repeat("8580", safeNumSids).ToArray();

        var overrideByTrack = trackOverrides?
            .Where(o => !string.IsNullOrWhiteSpace(o.SidFontEntryId)
                || !string.IsNullOrWhiteSpace(o.SidFontTierKind)
                || !string.IsNullOrWhiteSpace(o.SidFontEntryName))
            .GroupBy(o => o.TrackIndex)
            .ToDictionary(g => g.Key, g => g.Last()) ?? [];

        // Build per-phrase candidate states and baseline states (evaluated with the same objective metric).
        var phraseCandidates = new List<List<PhraseState>>(phrases.Count);
        var baselineStates = new List<PhraseState>(phrases.Count);

        for (int pIdx = 0; pIdx < phrases.Count; pIdx++)
        {
            var phrase = phrases[pIdx];
            var trackOpts = BuildTrackTierOptionsForPhrase(
                phrase,
                trackAnalyses,
                baselineInstruments,
                baselineTables,
                sidFontStack,
                safeNumSids,
                effChips,
                filterAllowed,
                layering,
                multispeed,
                baselineEventInstMap,
                overrideByTrack,
                preferTrackOverrides,
                useLoadedInstrumentsOnly,
                out var phraseBaselineOpts);

            var baselineState = EvaluateBaselinePhraseState(
                phrase,
                phraseBaselineOpts,
                safeNumSids,
                effChips,
                audibilityMode,
                maxRamBytes,
                voiceAlloc,
                preferTrackOverrides,
                useLoadedInstrumentsOnly,
                stereoStage);
            baselineStates.Add(baselineState);

            var states = GeneratePhraseStates(phrase, trackOpts, safeNumSids, effChips, allowDynamicMasterVol, audibilityMode, maxRamBytes, voiceAlloc, stereoStage);
            if (states.Count == 0)
            {
                states.Add(BuildFallbackPhraseState(phrase, trackOpts, safeNumSids, effChips, allowDynamicMasterVol, audibilityMode, maxRamBytes, voiceAlloc, stereoStage));
            }
            if (!states.Any(s => AreEquivalentPhraseStates(s, baselineState)))
            {
                states.Add(baselineState);
            }
            phraseCandidates.Add(states);
        }

        double baselineTotalLoss = 0.0;
        for (int pIdx = 0; pIdx < baselineStates.Count; pIdx++)
        {
            baselineTotalLoss += baselineStates[pIdx].EmissionLoss;
            if (pIdx > 0)
                baselineTotalLoss += ComputePhraseTransitionCost(phrases[pIdx - 1], baselineStates[pIdx - 1], phrases[pIdx], baselineStates[pIdx], safeNumSids, stereoStage);
        }

        // Beam-Viterbi forward pass (top BeamWidth states retained per phrase).
        var dpLayers = new List<List<BeamNode>>(phrases.Count);
        var layer0 = new List<BeamNode>(Math.Min(BeamWidth, phraseCandidates[0].Count));
        foreach (var st in phraseCandidates[0].OrderBy(s => s.EmissionLoss).Take(BeamWidth))
            layer0.Add(new BeamNode(st, st.EmissionLoss, 0.0, PrevIndex: -1));
        dpLayers.Add(layer0);

        for (int pIdx = 1; pIdx < phrases.Count; pIdx++)
        {
            var phrase = phrases[pIdx];
            var prevPhrase = phrases[pIdx - 1];
            var prevLayer = dpLayers[pIdx - 1];
            var cands = phraseCandidates[pIdx];
            var nextNodes = new List<BeamNode>(cands.Count);

            for (int cIdx = 0; cIdx < cands.Count; cIdx++)
            {
                var curSt = cands[cIdx];
                double bestTotal = double.PositiveInfinity;
                double bestTrans = 0.0;
                int bestPrev = 0;

                for (int bIdx = 0; bIdx < prevLayer.Count; bIdx++)
                {
                    var prevNode = prevLayer[bIdx];
                    double trans = ComputePhraseTransitionCost(prevPhrase, prevNode.State, phrase, curSt, safeNumSids, stereoStage);
                    double total = prevNode.CumulativeLoss + trans + curSt.EmissionLoss;
                    if (total < bestTotal)
                    {
                        bestTotal = total;
                        bestTrans = trans;
                        bestPrev = bIdx;
                    }
                }

                nextNodes.Add(new BeamNode(curSt, bestTotal, bestTrans, bestPrev));
            }

            nextNodes.Sort((a, b) => a.CumulativeLoss.CompareTo(b.CumulativeLoss));
            if (nextNodes.Count > BeamWidth)
                nextNodes.RemoveRange(BeamWidth, nextNodes.Count - BeamWidth);
            dpLayers.Add(nextNodes);
        }

        // Backtrack best sequence.
        var lastLayer = dpLayers[^1];
        int curIdx = 0;
        for (int i = 1; i < lastLayer.Count; i++)
        {
            if (lastLayer[i].CumulativeLoss < lastLayer[curIdx].CumulativeLoss)
                curIdx = i;
        }

        double optimizedTotalLoss = lastLayer[curIdx].CumulativeLoss;
        var chosenNodes = new BeamNode[phrases.Count];
        for (int pIdx = phrases.Count - 1; pIdx >= 0; pIdx--)
        {
            chosenNodes[pIdx] = dpLayers[pIdx][curIdx];
            curIdx = chosenNodes[pIdx].PrevIndex;
        }

        var decisions = new List<ArrangementPhraseDecision>(phrases.Count);
        int resolvedFilterConflicts = 0;
        int chipVolAdjustments = 0;
        int tierChanges = 0;

        for (int pIdx = 0; pIdx < phrases.Count; pIdx++)
        {
            var phrase = phrases[pIdx];
            var node = chosenNodes[pIdx];
            var st = node.State;

            foreach (var cf in st.ChipFilters.Values)
            {
                if (cf.Policy is ChipFilterPolicy.SharedCompromise or ChipFilterPolicy.ExclusiveOwnerPlusDryTwins)
                    resolvedFilterConflicts++;
            }

            foreach (var mv in st.ChipMasterVols.Values)
            {
                if (mv < 15)
                    chipVolAdjustments++;
            }

            if (pIdx > 0)
            {
                var prevTiers = chosenNodes[pIdx - 1].State.TrackTiers;
                foreach (var (trk, tk) in st.TrackTiers)
                {
                    if (prevTiers.TryGetValue(trk, out var prevTk) && !string.Equals(prevTk, tk, StringComparison.OrdinalIgnoreCase))
                        tierChanges++;
                }
            }

            decisions.Add(new ArrangementPhraseDecision
            {
                PhraseIndex = phrase.Index,
                StartRow = phrase.StartRow,
                EndRow = phrase.EndRow,
                PrecededByRest = phrase.PrecededByRest,
                TrackTiers = new Dictionary<int, string>(st.TrackTiers),
                TrackPrimaryChips = new Dictionary<int, int>(st.TrackPrimaryChips),
                TrackLayerChips = st.TrackLayerChips.ToDictionary(kv => kv.Key, kv => (int[])kv.Value.Clone()),
                TrackCellKeys = new Dictionary<int, string>(st.TrackCellKeys),
                ChipMasterVols = new Dictionary<int, byte>(st.ChipMasterVols),
                ChipVolMismatchLoss = new Dictionary<int, double>(st.ChipVolMismatchLoss),
                ChipFilters = new Dictionary<int, ChipFilterDecision>(st.ChipFilters),
                PhraseLoss = st.EmissionLoss,
                TransitionLoss = node.TransitionLoss,
            });
        }

        return new ArrangementTrellisResult
        {
            PhraseDecisions = decisions,
            BaselineMixLoss = baselineTotalLoss,
            OptimizedMixLoss = optimizedTotalLoss,
            ResolvedFilterConflicts = resolvedFilterConflicts,
            ChipVolumeAdjustments = chipVolAdjustments,
            TierChanges = tierChanges,
        };
    }

    private sealed record TrackTierOption(
        int TrackIndex,
        double Prominence,
        string TierKind,
        int TotalVoices,
        int ChipSpread,
        int FixedChipHint,
        float Loss,
        double FilterDeprivationCost,
        bool[] LayerNeedsFilter,
        NativeFilterSpec[] LayerFilters,
        bool[] LayerHasActiveSweep,
        byte[] LayerVols,
        int[] LayerBaseS,
        int[] LayerVoiceCosts,
        string[] RequiredLayerChips,
        string CellKey,
        bool[] LayerHasNoise,
        bool IsMeasuredDepCost = false,
        SidFontTier? ResolvedTier = null)
    {
        public bool AnyLayerNeedsFilter => LayerNeedsFilter.Any(f => f);
    }

    private sealed record PhraseState(
        Dictionary<int, string> TrackTiers,
        Dictionary<int, int> TrackPrimaryChips,
        Dictionary<int, int[]> TrackLayerChips,
        Dictionary<int, string> TrackCellKeys,
        Dictionary<int, SidFontTier?> TrackResolvedTiers,
        Dictionary<int, byte> ChipMasterVols,
        Dictionary<int, double> ChipVolMismatchLoss,
        Dictionary<int, ChipFilterDecision> ChipFilters,
        double EmissionLoss);

    private readonly record struct PlacedChipVoice(
        TrackTierOption Opt,
        int LayerIndex,
        double LayerWeight,
        byte DesiredVol,
        int BaseS,
        bool NeedsFilter,
        NativeFilterSpec FilterSpec,
        bool HasActiveSweep,
        bool HasNoise);

    private readonly record struct BeamNode(
        PhraseState State,
        double CumulativeLoss,
        double TransitionLoss,
        int PrevIndex);

    /// <summary>
    /// Unmeasured per-sensitivity-unit filter-deprivation scale used only when a cell has no real
    /// unfiltered 1V tier (<c>dry_1v</c>, or unfiltered 1V <c>compact</c>/<c>minimal</c>) to compute
    /// a measured <c>dry_loss - filtered_loss</c> delta. Always scaled by
    /// <see cref="FilterMaskAndCoherencePrimitives.ComputeLayerFilterSensitivity"/> (Issue #135).
    /// </summary>
    private const double UnmeasuredBaseDeprivationPerSens = 0.10;

    private static bool IsUnfilteredSingleVoiceTier(SidFontTier tier) =>
        tier.Voices == 1
        && !tier.NeedsFilter
        && tier.Layers.Count > 0
        && !SidFontArchive.TierHasNoWaveform(tier)
        && float.IsFinite(tier.Loss)
        && tier.Loss > 0f;

    private static double EstimateUnmeasuredLayerFilterPenalty(
        bool hasNoise,
        in NativeFilterSpec filter,
        bool is6581)
    {
        if (filter.FiltEnabled == 0 || (filter.FiltMode & 0x70) == 0)
            return 0.0;
        double sens = FilterMaskAndCoherencePrimitives.ComputeLayerFilterSensitivity(
            hasNoise, filter.FiltMode, filter.FiltCutoff, filter.FiltRes, is6581);
        return sens * UnmeasuredBaseDeprivationPerSens;
    }

    private static List<List<TrackTierOption>> BuildTrackTierOptionsForPhrase(
        MusicalPhrase phrase,
        IReadOnlyDictionary<int, TrackAmbitusAnalysis> trackAnalyses,
        IReadOnlyList<InstrumentDef> baselineInstruments,
        SongTables baselineTables,
        SidFontStack? sidFontStack,
        int numSids,
        string[] chipModels,
        bool filterAllowed,
        bool layering,
        int multispeed,
        IReadOnlyDictionary<int, int>? baselineEventInstMap,
        IReadOnlyDictionary<int, TrackOverride> overrideByTrack,
        bool preferTrackOverrides,
        bool useLoadedInstrumentsOnly,
        out TrackTierOption[] baselineTrackOptions)
    {
        var orderedTracks = phrase.ActiveTrackIndices
            .OrderByDescending(t => phrase.TrackProminence.GetValueOrDefault(t, 0.0))
            .ThenBy(t => t)
            .ToList();

        var result = new List<List<TrackTierOption>>(orderedTracks.Count);
        baselineTrackOptions = new TrackTierOption[orderedTracks.Count];

        for (int idx = 0; idx < orderedTracks.Count; idx++)
        {
            int trk = orderedTracks[idx];
            double prom = Math.Max(0.05, phrase.TrackProminence.GetValueOrDefault(trk, 1.0 / Math.Max(1, orderedTracks.Count)));
            var ambStats = phrase.TrackAmbitus[trk];
            trackAnalyses.TryGetValue(trk, out var analysis);
            overrideByTrack.TryGetValue(trk, out var trkOv);

            // Resolve baseline instrument used for this track in the phrase (for baseline loss comparison & fallback).
            InstrumentDef? baseInst = null;
            if (baselineEventInstMap is not null)
            {
                foreach (var ev in phrase.Events)
                {
                    if (ev.Trk == trk && baselineEventInstMap.TryGetValue(ev.Id, out int iid) && iid >= 1 && iid <= baselineInstruments.Count)
                    {
                        baseInst = baselineInstruments[iid - 1];
                        break;
                    }
                }
            }

            SidFontEntry? entry = null;
            if (sidFontStack is not null)
            {
                if (!string.IsNullOrWhiteSpace(trkOv?.SidFontEntryId))
                    entry = sidFontStack.ResolveById(trkOv.SidFontEntryId!, multispeed)?.Entry;
                else if (!string.IsNullOrWhiteSpace(analysis?.SidFontEntryId))
                    entry = sidFontStack.ResolveById(analysis.SidFontEntryId!, multispeed)?.Entry;
                else
                    entry = sidFontStack.ResolveGmProgram(ambStats.DominantProgram, "mid", "long", "mid", "retrigger", multispeed)?.Entry;
            }

            SidFontCell? localCell = null;
            SidFontCell? unifiedCell = null;
            string resolvedCellKey = analysis?.UnifiedCellKey ?? "mid/long/mid/retrigger";
            string unifiedCellKey = resolvedCellKey;
            if (entry is not null)
            {
                string rawLocalKey = SidFontCellKey.Format(
                    SidFontAutotuneHook.ClassifyRegister(ambStats.MedianPitch, entry.RegisterAnchors),
                    SidFontAutotuneHook.ClassifyDuration(ambStats.MedianGateSec),
                    SidFontAutotuneHook.ClassifyVelocity(ambStats.MedianVel, ambStats.MedianDyn),
                    ambStats.IsLegatoDominant ? "legato" : "retrigger");

                if (SidFontCellKey.TryParse(rawLocalKey, out string lr, out string ld, out string lv, out string la))
                {
                    localCell = SidFontStack.ResolveCell(entry, lr, ld, lv, la)?.Cell;
                    if (localCell is not null)
                        resolvedCellKey = SidFontCellKey.Format(localCell.Register, localCell.Duration, localCell.VelocityBand, localCell.Articulation);
                    else
                        resolvedCellKey = rawLocalKey;
                }

                if (analysis is not null && !string.IsNullOrWhiteSpace(analysis.UnifiedCellKey)
                    && SidFontCellKey.TryParse(analysis.UnifiedCellKey, out string ur, out string ud, out string uv, out string ua))
                {
                    unifiedCell = SidFontStack.ResolveCell(entry, ur, ud, uv, ua)?.Cell;
                    if (unifiedCell is not null)
                        unifiedCellKey = SidFontCellKey.Format(unifiedCell.Register, unifiedCell.Duration, unifiedCell.VelocityBand, unifiedCell.Articulation);
                }

                // NEVER force-unify across distinct Duration buckets (e.g. short pluck vs. long sustain),
                // so a sustained melody is never collapsed onto a short/SR=02 variant.
                bool sameDurationBucket = localCell is not null && unifiedCell is not null
                    && string.Equals(localCell.Duration, unifiedCell.Duration, StringComparison.OrdinalIgnoreCase);
                bool forceUnified = analysis is not null
                    && analysis.UnifyToSingleCell
                    && !analysis.HasTimbralDiscontinuity
                    && sameDurationBucket
                    && unifiedCell is not null
                    && unifiedCell.Tiers.Count > 0;
                if (forceUnified || (localCell is null && unifiedCell is not null))
                {
                    localCell = unifiedCell;
                    resolvedCellKey = unifiedCellKey;
                }
            }

            var options = new List<TrackTierOption>(4);

            if (useLoadedInstrumentsOnly)
            {
                var subLayerIds = new HashSet<int>();
                foreach (var bi in baselineInstruments)
                {
                    if (bi.DualLayerInstId > 0) subLayerIds.Add(bi.DualLayerInstId);
                    if (bi.ExtraLayers is { Count: > 0 })
                    {
                        foreach (var ex in bi.ExtraLayers)
                        {
                            if (ex.InstId > 0) subLayerIds.Add(ex.InstId);
                        }
                    }
                }

                foreach (var bi in baselineInstruments)
                {
                    if (bi.Id < 1 || subLayerIds.Contains(bi.Id) || bi.IsChord || bi.IsPercussion
                        || (bi.Name?.StartsWith("Slot #", StringComparison.Ordinal) ?? false))
                    {
                        continue;
                    }

                    var layerDefs = new List<(InstrumentDef Def, bool CrossChip, byte Vol)> { (bi, false, 15) };
                    if (bi.ExtraLayers is { Count: > 0 })
                    {
                        foreach (var ex in bi.ExtraLayers)
                        {
                            if (ex.InstId >= 1 && ex.InstId <= baselineInstruments.Count)
                                layerDefs.Add((baselineInstruments[ex.InstId - 1], ex.CrossChip, ex.LayerVol));
                        }
                    }
                    else if (bi.DualLayerInstId >= 1 && bi.DualLayerInstId <= baselineInstruments.Count)
                    {
                        layerDefs.Add((baselineInstruments[bi.DualLayerInstId - 1], false, 15));
                    }

                    int totalVoices = layerDefs.Count;
                    if (numSids == 1 && totalVoices > 3)
                        continue;
                    bool isCross = layerDefs.Any(l => l.CrossChip) && numSids >= totalVoices;
                    int spread = isCross ? Math.Min(numSids, totalVoices) : 1;

                    var vols = new byte[totalVoices];
                    var baseS = new int[totalVoices];
                    var needsF = new bool[totalVoices];
                    var fSpecs = new NativeFilterSpec[totalVoices];
                    var hasSweep = new bool[totalVoices];
                    var hasNoise = new bool[totalVoices];
                    for (int li = 0; li < totalVoices; li++)
                    {
                        var (ld, _, lv) = layerDefs[li];
                        var (lg, lf, _, _) = GenomeTables.ReadGenomeDetailed(ld, baselineTables, multispeed);
                        vols[li] = lv > 0 ? lv : (byte)15;
                        baseS[li] = (lg.Sr >> 4) & 0x0F;
                        needsF[li] = lf.FiltEnabled != 0 && filterAllowed;
                        fSpecs[li] = lf;
                        hasSweep[li] = lf.FiltEnvTicks > 0;
                        hasNoise[li] = FilterMaskAndCoherencePrimitives.HasNoiseWaveform(in lg);
                    }

                    bool directMatch = (baseInst is not null && baseInst.Id == bi.Id)
                        || (!string.IsNullOrWhiteSpace(trkOv?.SidFontEntryName)
                            && !string.IsNullOrWhiteSpace(bi.Name)
                            && bi.Name.Contains(trkOv.SidFontEntryName, StringComparison.OrdinalIgnoreCase));

                    string kind = isCross
                        ? (totalVoices >= 3 ? SidFontTierKinds.CrossSid3v : SidFontTierKinds.CrossSid2v)
                        : (totalVoices >= 3 ? SidFontTierKinds.SameChip3v : (totalVoices == 2 ? SidFontTierKinds.SameChip2v : (needsF[0] ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v)));

                    float loadedLoss = directMatch ? 0.05f : 0.35f;
                    options.Add(new TrackTierOption(
                        TrackIndex: trk,
                        Prominence: prom,
                        TierKind: kind,
                        TotalVoices: totalVoices,
                        ChipSpread: spread,
                        FixedChipHint: -1,
                        Loss: loadedLoss,
                        FilterDeprivationCost: needsF[0] ? UnmeasuredBaseDeprivationPerSens : 0.0,
                        LayerNeedsFilter: needsF,
                        LayerFilters: fSpecs,
                        LayerHasActiveSweep: hasSweep,
                        LayerVols: vols,
                        LayerBaseS: baseS,
                        LayerVoiceCosts: [.. Enumerable.Repeat(1, totalVoices)],
                        RequiredLayerChips: new string[totalVoices],
                        CellKey: $"loaded:{bi.Id}",
                        LayerHasNoise: hasNoise,
                        IsMeasuredDepCost: false));
                }
            }
            else if (entry is not null && localCell is not null && localCell.Tiers.Count > 0)
            {
                bool primaryChipIs6581 = chipModels.Length > 0 && DualSid.Is6581(chipModels[0]);
                float dryLoss = float.PositiveInfinity;
                SidFontTier? bestLocalDryTier = null;
                foreach (var t in localCell.Tiers)
                {
                    if (!IsTierCompatibleWithChipModels(t, chipModels) || SidFontAutotuneHook.IsUnexportableRingSyncTier(t))
                        continue;
                    if (IsUnfilteredSingleVoiceTier(t))
                    {
                        float s = SidFontQualityGate.ComputeCompositeScore(t);
                        if (s < dryLoss)
                        {
                            dryLoss = s;
                            bestLocalDryTier = t;
                        }
                    }
                }

                string? preferredKind = (preferTrackOverrides && !string.IsNullOrWhiteSpace(trkOv?.SidFontTierKind))
                    ? trkOv.SidFontTierKind.Trim()
                    : null;
                bool hasPreferredCompatibleTier = preferredKind is not null && localCell.Tiers.Any(t =>
                    string.Equals(t.Kind, preferredKind, StringComparison.OrdinalIgnoreCase)
                    && t.Layers.Count > 0
                    && (!t.NeedsFilter || filterAllowed)
                    && !SidFontAutotuneHook.IsUnexportableRingSyncTier(t)
                    && IsTierCompatibleWithChipModels(t, chipModels));

                foreach (string kind in CandidateTierOrder)
                {
                    if (hasPreferredCompatibleTier
                        && !string.Equals(kind, preferredKind, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (!layering && !hasPreferredCompatibleTier && kind is not (SidFontTierKinds.Dry1v or SidFontTierKinds.Filtered1v))
                        continue;

                    if (kind is SidFontTierKinds.CrossSid3v or SidFontTierKinds.CrossSid6v && numSids < 3) continue;
                    if (kind is SidFontTierKinds.CrossSid2v or SidFontTierKinds.CrossSid4v && numSids < 2) continue;
                    if (kind == SidFontTierKinds.Filtered1v && !filterAllowed) continue;

                    var tier = localCell.Tiers
                        .Where(t => string.Equals(t.Kind, kind, StringComparison.OrdinalIgnoreCase)
                            && t.Layers.Count > 0
                            && (!t.NeedsFilter || filterAllowed)
                            && !SidFontAutotuneHook.IsUnexportableRingSyncTier(t)
                            && IsTierCompatibleWithChipModels(t, chipModels))
                        .OrderBy(SidFontQualityGate.ComputeCompositeScore)
                        .ThenBy(t => t.Loss)
                        .FirstOrDefault();
                    if (tier is null || tier.Layers.Count == 0)
                        continue;

                    int voices = Math.Max(1, tier.Voices);
                    int spread = (kind is SidFontTierKinds.CrossSid2v or SidFontTierKinds.CrossSid3v or SidFontTierKinds.CrossSid4v or SidFontTierKinds.CrossSid6v)
                        ? Math.Min(numSids, tier.Layers.Count)
                        : 1;
                    if (spread == 1 && voices > 3)
                        continue;

                    float tierScore = SidFontQualityGate.ComputeCompositeScore(tier);
                    bool anyNeedsFilt = tier.NeedsFilter && filterAllowed && tier.Layers.Any(l => l.ResolveFilter().FiltEnabled != 0);
                    bool isMeasuredDep = !anyNeedsFilt || float.IsFinite(dryLoss);
                    double depCost = anyNeedsFilt
                        ? (float.IsFinite(dryLoss)
                            ? Math.Max(0.02, dryLoss - tierScore)
                            : UnmeasuredBaseDeprivationPerSens)
                        : 0.0;

                    options.Add(BuildTrackTierOptionFromSidFontTier(
                        trk, prom, tier, resolvedCellKey, numSids, filterAllowed, tierScore, depCost, isMeasuredDep));
                }

                // Always guarantee an unfiltered 1V option on the local cell: prefer a real measured
                // unfiltered 1V tier (e.g. compact/minimal) before deriving a filter-stripped fallback
                // weighted by physical filter sensitivity (Issue #135).
                if (!options.Any(o => !o.AnyLayerNeedsFilter && o.TotalVoices == 1))
                {
                    if (bestLocalDryTier is not null)
                    {
                        options.Add(BuildTrackTierOptionFromSidFontTier(
                            trk, prom, bestLocalDryTier, resolvedCellKey, numSids, filterAllowed,
                            dryLoss, depCost: 0.0, isMeasuredDepCost: true));
                    }
                    else
                    {
                        // Pull metadata from the best existing option, or from localCell's best compatible-chip
                        // tier (even if filtered/multi-voice) so we never fabricate an arbitrary baseline loss.
                        var baseTier = options.Count > 0 ? options[^1] : null;
                        SidFontTier? rawFallbackTier = baseTier is null
                            ? localCell.Tiers
                                .Where(t => t.Layers.Count > 0
                                    && !SidFontArchive.TierHasNoWaveform(t)
                                    && !SidFontAutotuneHook.IsUnexportableRingSyncTier(t)
                                    && IsTierCompatibleWithChipModels(t, chipModels))
                                .OrderBy(t => t.Voices)
                                .ThenBy(SidFontQualityGate.ComputeCompositeScore)
                                .FirstOrDefault()
                            : null;

                        float synthDryLoss;
                        byte fbVol;
                        int fbBaseS;
                        string fbChip;
                        bool fbHasNoise;
                        if (baseTier is not null)
                        {
                            double maxFiltPenalty = 0.0;
                            for (int li = 0; li < baseTier.LayerNeedsFilter.Length; li++)
                            {
                                if (!baseTier.LayerNeedsFilter[li] || li >= baseTier.LayerFilters.Length)
                                    continue;
                                string layerChip = li < baseTier.RequiredLayerChips.Length ? baseTier.RequiredLayerChips[li] : string.Empty;
                                bool layerIs6581 = !string.IsNullOrWhiteSpace(layerChip)
                                    ? DualSid.Is6581(layerChip)
                                    : primaryChipIs6581;
                                bool layerNoise = li < baseTier.LayerHasNoise.Length && baseTier.LayerHasNoise[li];
                                double lp = EstimateUnmeasuredLayerFilterPenalty(
                                    layerNoise, in baseTier.LayerFilters[li], layerIs6581);
                                if (lp > maxFiltPenalty)
                                    maxFiltPenalty = lp;
                            }
                            synthDryLoss = baseTier.Loss + (float)maxFiltPenalty;
                            fbVol = baseTier.LayerVols.Length > 0 ? baseTier.LayerVols[0] : (byte)15;
                            fbBaseS = baseTier.LayerBaseS.Length > 0 ? baseTier.LayerBaseS[0] : 8;
                            fbChip = baseTier.RequiredLayerChips.Length > 0 ? baseTier.RequiredLayerChips[0] : string.Empty;
                            fbHasNoise = baseTier.LayerHasNoise.Length > 0 && baseTier.LayerHasNoise[0];
                        }
                        else if (rawFallbackTier is not null)
                        {
                            var l0 = rawFallbackTier.Layers[0];
                            var g0 = l0.ResolveGenome();
                            float rawScore = SidFontQualityGate.ComputeCompositeScore(rawFallbackTier);
                            fbHasNoise = FilterMaskAndCoherencePrimitives.HasNoiseWaveform(in g0);
                            double maxFiltPenalty = 0.0;
                            if (rawFallbackTier.NeedsFilter)
                            {
                                for (int li = 0; li < rawFallbackTier.Layers.Count; li++)
                                {
                                    var lyr = rawFallbackTier.Layers[li];
                                    var lg = lyr.ResolveGenome();
                                    var lf = lyr.ResolveFilter();
                                    if (lf.FiltEnabled == 0)
                                        continue;
                                    string layerChip = !string.IsNullOrWhiteSpace(lyr.Chip)
                                        ? lyr.Chip
                                        : (li < rawFallbackTier.Chips.Count ? rawFallbackTier.Chips[li] : string.Empty);
                                    bool layerIs6581 = !string.IsNullOrWhiteSpace(layerChip)
                                        ? DualSid.Is6581(layerChip)
                                        : primaryChipIs6581;
                                    bool layerNoise = FilterMaskAndCoherencePrimitives.HasNoiseWaveform(in lg);
                                    double lp = EstimateUnmeasuredLayerFilterPenalty(
                                        layerNoise, in lf, layerIs6581);
                                    if (lp > maxFiltPenalty)
                                        maxFiltPenalty = lp;
                                }
                            }
                            synthDryLoss = rawScore + (float)maxFiltPenalty;
                            fbVol = Math.Clamp(l0.LayerVol, (byte)1, (byte)15);
                            fbBaseS = (g0.Sr >> 4) & 0x0F;
                            fbChip = !string.IsNullOrWhiteSpace(l0.Chip)
                                ? l0.Chip
                                : (rawFallbackTier.Chips.Count > 0 ? rawFallbackTier.Chips[0] : string.Empty);
                        }
                        else
                        {
                            synthDryLoss = 0.0f;
                            fbVol = 15;
                            fbBaseS = 8;
                            fbChip = string.Empty;
                            fbHasNoise = false;
                        }

                        if (!string.IsNullOrEmpty(fbChip) && !chipModels.Any(cm => ChipsMatch(fbChip, cm)))
                            fbChip = string.Empty;

                        if (baseTier is not null || rawFallbackTier is not null)
                        {
                            options.Add(new TrackTierOption(
                                TrackIndex: trk,
                                Prominence: prom,
                                TierKind: SidFontTierKinds.Dry1v,
                                TotalVoices: 1,
                                ChipSpread: 1,
                                FixedChipHint: -1,
                                Loss: synthDryLoss,
                                FilterDeprivationCost: 0.0,
                                LayerNeedsFilter: [false],
                                LayerFilters: [default],
                                LayerHasActiveSweep: [false],
                                LayerVols: [fbVol],
                                LayerBaseS: [fbBaseS],
                                LayerVoiceCosts: [1],
                                RequiredLayerChips: [fbChip],
                                CellKey: resolvedCellKey,
                                LayerHasNoise: [fbHasNoise],
                                IsMeasuredDepCost: false,
                                ResolvedTier: null));
                        }
                    }
                }

                // Expose track-unified cell candidate(s) evaluated via ResolveCrossEvalStayLoss against localCellKey
                // so Beam-Viterbi can trade off stay-loss vs. cell-to-cell seam transition cost.
                if (unifiedCell is not null && unifiedCell.Tiers.Count > 0
                    && !string.Equals(unifiedCellKey, resolvedCellKey, StringComparison.OrdinalIgnoreCase))
                {
                    bool hasPreferredUnified = preferredKind is not null && unifiedCell.Tiers.Any(t =>
                        string.Equals(t.Kind, preferredKind, StringComparison.OrdinalIgnoreCase)
                        && t.Layers.Count > 0
                        && (!t.NeedsFilter || filterAllowed)
                        && !SidFontAutotuneHook.IsUnexportableRingSyncTier(t)
                        && IsTierCompatibleWithChipModels(t, chipModels));

                    var localBestCompat = localCell.Tiers
                        .Where(t => t.Layers.Count > 0
                            && (!t.NeedsFilter || filterAllowed)
                            && !SidFontAutotuneHook.IsUnexportableRingSyncTier(t)
                            && IsTierCompatibleWithChipModels(t, chipModels))
                        .OrderBy(SidFontQualityGate.ComputeCompositeScore)
                        .ThenBy(t => t.Loss)
                        .FirstOrDefault();

                    var localDryTier = bestLocalDryTier;

                    var unifiedCandidates = new List<(SidFontTier Tier, double StayLoss)>();
                    double? unifiedDryStayLoss = null;

                    foreach (string kind in CandidateTierOrder)
                    {
                        if (hasPreferredUnified
                            && !string.Equals(kind, preferredKind, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        if (!layering && !hasPreferredUnified && kind is not (SidFontTierKinds.Dry1v or SidFontTierKinds.Filtered1v))
                            continue;

                        if (kind is SidFontTierKinds.CrossSid3v or SidFontTierKinds.CrossSid6v && numSids < 3) continue;
                        if (kind is SidFontTierKinds.CrossSid2v or SidFontTierKinds.CrossSid4v && numSids < 2) continue;
                        if (kind == SidFontTierKinds.Filtered1v && !filterAllowed) continue;

                        var uTier = unifiedCell.Tiers
                            .Where(t => string.Equals(t.Kind, kind, StringComparison.OrdinalIgnoreCase)
                                && t.Layers.Count > 0
                                && (!t.NeedsFilter || filterAllowed)
                                && !SidFontAutotuneHook.IsUnexportableRingSyncTier(t)
                                && IsTierCompatibleWithChipModels(t, chipModels))
                            .OrderBy(SidFontQualityGate.ComputeCompositeScore)
                            .ThenBy(t => t.Loss)
                            .FirstOrDefault();
                        if (uTier is null || uTier.Layers.Count == 0)
                            continue;

                        int voices = Math.Max(1, uTier.Voices);
                        int spread = (kind is SidFontTierKinds.CrossSid2v or SidFontTierKinds.CrossSid3v or SidFontTierKinds.CrossSid4v or SidFontTierKinds.CrossSid6v)
                            ? Math.Min(numSids, uTier.Layers.Count)
                            : 1;
                        if (spread == 1 && voices > 3)
                            continue;

                        var localMatch = localCell.Tiers
                            .Where(t => string.Equals(t.Kind, kind, StringComparison.OrdinalIgnoreCase)
                                && t.Layers.Count > 0
                                && (!t.NeedsFilter || filterAllowed)
                                && !SidFontAutotuneHook.IsUnexportableRingSyncTier(t)
                                && IsTierCompatibleWithChipModels(t, chipModels))
                            .OrderBy(t => t.Loss)
                            .FirstOrDefault() ?? localBestCompat;

                        double stayLoss = FilterMaskAndCoherencePrimitives.ResolveCrossEvalStayLoss(
                            entry, unifiedCellKey, uTier, resolvedCellKey, localMatch);
                        unifiedCandidates.Add((uTier, stayLoss));

                        if (IsUnfilteredSingleVoiceTier(uTier))
                        {
                            unifiedDryStayLoss = unifiedDryStayLoss.HasValue
                                ? Math.Min(unifiedDryStayLoss.Value, stayLoss)
                                : stayLoss;
                        }
                    }

                    if (unifiedCandidates.Count > 0)
                    {
                        var selectedUnified = new List<(SidFontTier Tier, double StayLoss)>();
                        var bestUnified = unifiedCandidates.OrderBy(x => x.StayLoss).First();
                        selectedUnified.Add(bestUnified);

                        if (bestUnified.Tier.Voices > 1 || bestUnified.Tier.NeedsFilter)
                        {
                            var filtUnified = unifiedCandidates
                                .Where(x => string.Equals(x.Tier.Kind, SidFontTierKinds.Filtered1v, StringComparison.OrdinalIgnoreCase))
                                .OrderBy(x => x.StayLoss)
                                .FirstOrDefault();
                            if (filtUnified.Tier is not null && !ReferenceEquals(filtUnified.Tier, bestUnified.Tier))
                                selectedUnified.Add(filtUnified);

                            var dryUnified = unifiedCandidates
                                .Where(x => IsUnfilteredSingleVoiceTier(x.Tier))
                                .OrderBy(x => x.StayLoss)
                                .FirstOrDefault();
                            if (dryUnified.Tier is not null && !ReferenceEquals(dryUnified.Tier, bestUnified.Tier))
                                selectedUnified.Add(dryUnified);
                        }

                        foreach (var (uTier, stayLoss) in selectedUnified)
                        {
                            bool anyNeedsFilt = uTier.NeedsFilter && filterAllowed && uTier.Layers.Any(l => l.ResolveFilter().FiltEnabled != 0);
                            bool isMeasuredUnifiedDep = !anyNeedsFilt || unifiedDryStayLoss.HasValue || localDryTier is not null;
                            double depCost = anyNeedsFilt
                                ? (unifiedDryStayLoss.HasValue
                                    ? Math.Max(0.02, unifiedDryStayLoss.Value - stayLoss)
                                    : (localDryTier is not null
                                        ? Math.Max(0.02, dryLoss - stayLoss)
                                        : UnmeasuredBaseDeprivationPerSens))
                                : 0.0;

                            options.Add(BuildTrackTierOptionFromSidFontTier(
                                trk, prom, uTier, unifiedCellKey, numSids, filterAllowed, (float)stayLoss, depCost, isMeasuredUnifiedDep));
                        }
                    }
                }
            }

            if (options.Count == 0)
            {
                // Fallback to baseline InstrumentDef metadata.
                bool fbChipIs6581 = chipModels.Length > 0 && DualSid.Is6581(chipModels[0]);
                bool needsFilt = filterAllowed && baseInst is { IsPerNoteFilter: true, FtPtr: > 0 };
                NativeFilterSpec fSpec = default;
                byte pVol = baseInst is not null ? Math.Clamp(baseInst.PrimaryLayerVol, (byte)1, (byte)15) : (byte)15;
                int baseS = baseInst?.BaseS ?? 8;
                bool baseHasNoise = baseInst is not null && FilterMaskAndCoherencePrimitives.HasNoiseWaveform(baselineTables, baseInst.WtPtr);
                if (needsFilt && baseInst is not null)
                {
                    (_, fSpec, _) = GenomeTables.ReadGenome(baseInst, baselineTables, multispeed);
                    if (fSpec.FiltEnabled == 0)
                        needsFilt = false;
                }

                const float baselineMetaLoss = 0.80f;
                double baselineUnmeasuredDep = needsFilt
                    ? UnmeasuredBaseDeprivationPerSens
                    : 0.0;

                options.Add(new TrackTierOption(
                    TrackIndex: trk,
                    Prominence: prom,
                    TierKind: needsFilt ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v,
                    TotalVoices: 1,
                    ChipSpread: 1,
                    FixedChipHint: -1,
                    Loss: baselineMetaLoss,
                    FilterDeprivationCost: baselineUnmeasuredDep,
                    LayerNeedsFilter: [needsFilt],
                    LayerFilters: [needsFilt ? fSpec : default],
                    LayerHasActiveSweep: [needsFilt && fSpec.FiltEnabled != 0 && (fSpec.FiltEnvTicks > 0 || fSpec.FiltLfoTicks > 0 || fSpec.FiltStage2Delay > 0 || fSpec.FtLen > 2)],
                    LayerVols: [pVol],
                    LayerBaseS: [baseS],
                    LayerVoiceCosts: [1],
                    RequiredLayerChips: [string.Empty],
                    CellKey: resolvedCellKey,
                    LayerHasNoise: [baseHasNoise],
                    IsMeasuredDepCost: false));

                if (needsFilt)
                {
                    double filtPenalty = EstimateUnmeasuredLayerFilterPenalty(
                        baseHasNoise, in fSpec, fbChipIs6581);
                    options.Add(new TrackTierOption(
                        TrackIndex: trk,
                        Prominence: prom,
                        TierKind: SidFontTierKinds.Dry1v,
                        TotalVoices: 1,
                        ChipSpread: 1,
                        FixedChipHint: -1,
                        Loss: baselineMetaLoss + (float)filtPenalty,
                        FilterDeprivationCost: 0.0,
                        LayerNeedsFilter: [false],
                        LayerFilters: [default],
                        LayerHasActiveSweep: [false],
                        LayerVols: [pVol],
                        LayerBaseS: [baseS],
                        LayerVoiceCosts: [1],
                        RequiredLayerChips: [string.Empty],
                        CellKey: resolvedCellKey,
                        LayerHasNoise: [baseHasNoise],
                        IsMeasuredDepCost: false));
                }
            }

            // Record baseline option for apples-to-apples BaselineMixLoss evaluation (C6).
            string baseTierKind = baseInst?.SidFontTierKind ?? (baseInst?.IsPerNoteFilter == true ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v);
            var matchedBase = options.FirstOrDefault(o => string.Equals(o.CellKey, resolvedCellKey, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(o.TierKind, baseTierKind, StringComparison.OrdinalIgnoreCase))
                ?? options.FirstOrDefault(o => string.Equals(o.TierKind, baseTierKind, StringComparison.OrdinalIgnoreCase))
                ?? options[0];
            baselineTrackOptions[idx] = matchedBase;

            if (!useLoadedInstrumentsOnly && options.Count > 1)
                options.Sort((a, b) => a.Loss.CompareTo(b.Loss));

            // Prune tail tracks beyond MaxBranchingTracksPerPhrase to cheapest 1V options to guarantee < 100 ms runtime.
            if (idx >= MaxBranchingTracksPerPhrase && options.Count > 2)
            {
                options = [.. options.Where(o => o.TotalVoices == 1).OrderBy(o => o.Loss).Take(2)];
                if (options.Count == 0)
                    options = [matchedBase];
            }

            result.Add(options);
        }

        return result;
    }

    private static TrackTierOption BuildTrackTierOptionFromSidFontTier(
        int trk,
        double prom,
        SidFontTier tier,
        string cellKey,
        int numSids,
        bool filterAllowed,
        float loss,
        double depCost,
        bool isMeasuredDepCost)
    {
        int voices = Math.Max(1, tier.Voices);
        int spread = (tier.Kind is SidFontTierKinds.CrossSid2v or SidFontTierKinds.CrossSid3v or SidFontTierKinds.CrossSid4v or SidFontTierKinds.CrossSid6v)
            ? Math.Min(numSids, tier.Layers.Count)
            : 1;

        int layerCount = tier.Layers.Count;
        var layerNeedsFilt = new bool[layerCount];
        var layerFilters = new NativeFilterSpec[layerCount];
        var layerSweeps = new bool[layerCount];
        var layerHasNoise = new bool[layerCount];
        var vols = new byte[layerCount];
        var baseSs = new int[layerCount];
        var layerVoiceCosts = new int[layerCount];
        var reqChips = new string[layerCount];

        for (int li = 0; li < layerCount; li++)
        {
            var layer = tier.Layers[li];
            var g = layer.ResolveGenome();
            var lf = (filterAllowed && tier.NeedsFilter) ? layer.ResolveFilter() : default;
            bool lNeedsFilt = lf.FiltEnabled != 0;
            layerNeedsFilt[li] = lNeedsFilt;
            layerFilters[li] = lNeedsFilt ? lf : default;
            layerSweeps[li] = lNeedsFilt && (lf.FiltEnvTicks > 0 || lf.FiltLfoTicks > 0 || lf.FiltStage2Delay > 0 || lf.FtLen > 2);
            layerHasNoise[li] = FilterMaskAndCoherencePrimitives.HasNoiseWaveform(in g);
            vols[li] = Math.Clamp(layer.LayerVol, (byte)1, (byte)15);
            baseSs[li] = (g.Sr >> 4) & 0x0F;
            layerVoiceCosts[li] = (spread > 1 && layer.HasModBits()) ? 2 : 1;
            reqChips[li] = !string.IsNullOrWhiteSpace(layer.Chip)
                ? layer.Chip
                : (li < tier.Chips.Count ? tier.Chips[li] : string.Empty);
        }

        return new TrackTierOption(
            TrackIndex: trk,
            Prominence: prom,
            TierKind: tier.Kind,
            TotalVoices: voices,
            ChipSpread: spread,
            FixedChipHint: -1,
            Loss: loss,
            FilterDeprivationCost: depCost,
            LayerNeedsFilter: layerNeedsFilt,
            LayerFilters: layerFilters,
            LayerHasActiveSweep: layerSweeps,
            LayerVols: vols,
            LayerBaseS: baseSs,
            LayerVoiceCosts: layerVoiceCosts,
            RequiredLayerChips: reqChips,
            CellKey: cellKey,
            LayerHasNoise: layerHasNoise,
            IsMeasuredDepCost: isMeasuredDepCost,
            ResolvedTier: tier);
    }

    private static List<PhraseState> GeneratePhraseStates(
        MusicalPhrase phrase,
        List<List<TrackTierOption>> trackOpts,
        int numSids,
        string[] chipModels,
        bool allowDynamicMasterVol,
        AudibilityMode audibilityMode,
        int? maxRamBytes,
        VoiceAllocationMode voiceAlloc,
        StereoStageMode stereoStage = StereoStageMode.Orchestral)
    {
        var states = new List<PhraseState>(64);
        int trackCount = trackOpts.Count;
        int lastChip = numSids - 1;
        bool strictPercReserve = phrase.HasPercussion && trackCount <= numSids * 3 - 1;

        // C4: When trackCount >= 5, never slice off Filtered1v & Dry1v; keep best 1V options ALWAYS alongside top multi-voice tiers.
        var boundedOptsByTrack = new List<TrackTierOption>[trackCount];
        for (int ti = 0; ti < trackCount; ti++)
        {
            var opts = trackOpts[ti];
            if (trackCount >= 5 && opts.Count > 3)
            {
                var oneVoice = opts.Where(o => o.TotalVoices == 1).OrderBy(o => o.Loss).Take(2).ToList();
                int multiCap = Math.Max(1, 3 - oneVoice.Count);
                var multiVoice = opts.Where(o => o.TotalVoices > 1).OrderBy(o => o.Loss).Take(multiCap).ToList();
                // Prioritize 1V options first under high voice pressure so 160-state cap never starves feasible 1V states.
                boundedOptsByTrack[ti] = trackCount >= numSids * 2
                    ? [.. oneVoice, .. multiVoice]
                    : [.. multiVoice, .. oneVoice];
            }
            else
            {
                boundedOptsByTrack[ti] = opts;
            }
        }

        // Beam search across tracks (sorted by prominence descending) instead of depth-first 160-state truncation:
        // explores balanced multi-SID layouts across all chips while accounting for intra-track polyphony (p90PolyVoices).
        const int BeamWidth = 48;
        var beam = new List<(TrackTierOption[] Opts, int[][] LayerChips, int[] VoicesUsed, double PartialScore)>
        {
            (new TrackTierOption[trackCount], new int[trackCount][], new int[numSids], 0.0),
        };

        for (int tIdx = 0; tIdx < trackCount; tIdx++)
        {
            var opts = boundedOptsByTrack[tIdx];
            var nextBeam = new List<(TrackTierOption[] Opts, int[][] LayerChips, int[] VoicesUsed, double PartialScore)>();

            foreach (var cur in beam)
            {
                bool anyForCur = false;
                for (int pass = 0; pass < 2 && !anyForCur; pass++)
                {
                    // Pass 0 enforces true intra-track polyphony (e.g. 3V chords on Electric Guitar);
                    // Pass 1 relaxes to opt.TotalVoices only if no chip combination has headroom (e.g. dense 1-SID).
                    bool useIntraTrackPoly = pass == 0;
                    for (int oi = 0; oi < opts.Count; oi++)
                    {
                        var opt = opts[oi];
                        int polyNeed = useIntraTrackPoly
                            && phrase.TrackAmbitus.TryGetValue(opt.TrackIndex, out var stPoly)
                            ? Math.Clamp(stPoly.P90PolyVoices, 1, 3)
                            : 1;

                        if (opt.ChipSpread > 1)
                        {
                            if (opt.ChipSpread > numSids)
                                continue;

                            var placements = EnumerateCrossChipPlacements(opt, cur.VoicesUsed, numSids, strictPercReserve, lastChip, chipModels);
                            var seenPrimaryChipModels = (tIdx == 0 && numSids > 1) ? new HashSet<string>(StringComparer.Ordinal) : null;
                            foreach (var layerChips in placements)
                            {
                                if (seenPrimaryChipModels is not null)
                                {
                                    int c0 = layerChips[0];
                                    if (cur.VoicesUsed[c0] == 0)
                                    {
                                        string modelKey = (phrase.HasPercussion && c0 == lastChip)
                                            ? $"{NormalizeChipModel(chipModels[c0])}_PERC"
                                            : NormalizeChipModel(chipModels[c0]);
                                        if (!seenPrimaryChipModels.Add(modelKey))
                                            continue;
                                    }
                                }
                                var nextVoices = (int[])cur.VoicesUsed.Clone();
                                for (int li = 0; li < layerChips.Length; li++)
                                {
                                    int lcCost = li < opt.LayerVoiceCosts.Length ? opt.LayerVoiceCosts[li] : 1;
                                    if (li == 0 && useIntraTrackPoly)
                                        lcCost = Math.Min(3, Math.Max(lcCost, polyNeed));
                                    nextVoices[layerChips[li]] += lcCost;
                                }
                                bool overCap = false;
                                for (int c = 0; c < numSids; c++)
                                {
                                    int cap = (strictPercReserve && c == lastChip) ? 2 : 3;
                                    if (nextVoices[c] > cap)
                                    {
                                        overCap = true;
                                        break;
                                    }
                                }
                                if (overCap)
                                    continue;

                                var nextOpts = (TrackTierOption[])cur.Opts.Clone();
                                var nextLayerChips = (int[][])cur.LayerChips.Clone();
                                nextOpts[tIdx] = opt;
                                nextLayerChips[tIdx] = layerChips;
                                double crowd = 0.0;
                                for (int c = 0; c < numSids; c++)
                                    crowd += 0.015 * nextVoices[c] * nextVoices[c];
                                double pScore = cur.PartialScore + opt.Prominence * opt.Loss + crowd;
                                nextBeam.Add((nextOpts, nextLayerChips, nextVoices, pScore));
                                anyForCur = true;
                            }
                        }
                        else
                        {
                            int vNeed = Math.Min(3, Math.Max(opt.TotalVoices, polyNeed));
                            var seenEmptyChipModels = new HashSet<string>(StringComparer.Ordinal);
                            for (int c = 0; c < numSids; c++)
                            {
                                int cap = (strictPercReserve && c == lastChip) ? 2 : 3;
                                if (cur.VoicesUsed[c] + vNeed > cap)
                                    continue;
                                if (!CanPlaceSingleChipOptionOnChip(opt, chipModels[c]))
                                    continue;

                                if (tIdx == 0 && cur.VoicesUsed[c] == 0 && numSids > 1)
                                {
                                    string modelKey = (phrase.HasPercussion && c == lastChip)
                                        ? $"{NormalizeChipModel(chipModels[c])}_PERC"
                                        : NormalizeChipModel(chipModels[c]);
                                    if (!seenEmptyChipModels.Add(modelKey))
                                        continue;
                                }

                                var layerChips = new int[opt.LayerVols.Length];
                                Array.Fill(layerChips, c);
                                var nextVoices = (int[])cur.VoicesUsed.Clone();
                                nextVoices[c] += vNeed;

                                var nextOpts = (TrackTierOption[])cur.Opts.Clone();
                                var nextLayerChips = (int[][])cur.LayerChips.Clone();
                                nextOpts[tIdx] = opt;
                                nextLayerChips[tIdx] = layerChips;
                                double crowd = 0.015 * nextVoices[c] * nextVoices[c];
                                double pScore = cur.PartialScore + opt.Prominence * opt.Loss + crowd;
                                nextBeam.Add((nextOpts, nextLayerChips, nextVoices, pScore));
                                anyForCur = true;
                            }
                        }
                    }
                }
            }

            if (nextBeam.Count == 0)
            {
                beam.Clear();
                break;
            }

            nextBeam.Sort((a, b) => a.PartialScore.CompareTo(b.PartialScore));
            if (nextBeam.Count > BeamWidth)
                nextBeam.RemoveRange(BeamWidth, nextBeam.Count - BeamWidth);
            beam = nextBeam;
        }

        foreach (var done in beam)
        {
            states.Add(EvaluatePhraseAssignment(
                phrase, done.Opts, done.LayerChips, done.VoicesUsed, numSids, chipModels,
                allowDynamicMasterVol: allowDynamicMasterVol, allowFilterResolution: true, audibilityMode: audibilityMode,
                maxRamBytes: maxRamBytes, voiceAlloc: voiceAlloc, stereoStage: stereoStage));
        }

        // Keep top diverse states by emission loss.
        states.Sort((a, b) => a.EmissionLoss.CompareTo(b.EmissionLoss));
        if (states.Count > 32)
            states.RemoveRange(32, states.Count - 32);
        return states;
    }

    private static PhraseState BuildFallbackPhraseState(
        MusicalPhrase phrase,
        List<List<TrackTierOption>> trackOpts,
        int numSids,
        string[] chipModels,
        bool allowDynamicMasterVol,
        AudibilityMode audibilityMode,
        int? maxRamBytes,
        VoiceAllocationMode voiceAlloc,
        StereoStageMode stereoStage = StereoStageMode.Orchestral)
    {
        int n = trackOpts.Count;
        var chosenOpt = new TrackTierOption[n];
        var chosenLayerChips = new int[n][];
        var chipVoices = new int[numSids];

        for (int i = 0; i < n; i++)
        {
            var opt = trackOpts[i].OrderBy(o => o.TotalVoices).ThenBy(o => o.Loss).First();
            if (opt.ChipSpread > 1 && opt.ChipSpread <= numSids)
            {
                var layerChips = PickGreedyCrossChipPlacement(opt, chipVoices, numSids, chipModels);
                for (int li = 0; li < layerChips.Length; li++)
                {
                    int vc = li < opt.LayerVoiceCosts.Length ? opt.LayerVoiceCosts[li] : 1;
                    chipVoices[layerChips[li]] = Math.Min(3, chipVoices[layerChips[li]] + vc);
                }
                chosenOpt[i] = opt;
                chosenLayerChips[i] = layerChips;
            }
            else
            {
                int bestChip = -1;
                for (int c = 0; c < numSids; c++)
                {
                    if (!CanPlaceSingleChipOptionOnChip(opt, chipModels[c]))
                        continue;
                    if (bestChip < 0 || chipVoices[c] < chipVoices[bestChip])
                        bestChip = c;
                }
                if (bestChip < 0)
                {
                    bestChip = 0;
                    for (int c = 1; c < numSids; c++)
                    {
                        if (chipVoices[c] < chipVoices[bestChip])
                            bestChip = c;
                    }
                }
                var layerChips = new int[opt.LayerVols.Length];
                Array.Fill(layerChips, bestChip);
                chosenOpt[i] = opt;
                chosenLayerChips[i] = layerChips;
                chipVoices[bestChip] = Math.Min(3, chipVoices[bestChip] + opt.TotalVoices);
            }
        }

        return EvaluatePhraseAssignment(
            phrase, chosenOpt, chosenLayerChips, chipVoices, numSids, chipModels,
            allowDynamicMasterVol: allowDynamicMasterVol, allowFilterResolution: true, audibilityMode: audibilityMode,
            maxRamBytes: maxRamBytes, voiceAlloc: voiceAlloc, stereoStage: stereoStage);
    }

    private static PhraseState EvaluateBaselinePhraseState(
        MusicalPhrase phrase,
        TrackTierOption[] baselineOpts,
        int numSids,
        string[] chipModels,
        AudibilityMode audibilityMode = AudibilityMode.Conservative,
        int? maxRamBytes = null,
        VoiceAllocationMode voiceAlloc = VoiceAllocationMode.Auto,
        bool preferTrackOverrides = true,
        bool useLoadedInstrumentsOnly = false,
        StereoStageMode stereoStage = StereoStageMode.Orchestral)
    {
        int n = baselineOpts.Length;
        var chosenLayerChips = new int[n][];
        var chipVoices = new int[numSids];

        for (int i = 0; i < n; i++)
        {
            var opt = baselineOpts[i];
            if (opt.ChipSpread > 1 && opt.ChipSpread <= numSids)
            {
                var layerChips = PickGreedyCrossChipPlacement(opt, chipVoices, numSids, chipModels);
                for (int li = 0; li < layerChips.Length; li++)
                {
                    int vc = li < opt.LayerVoiceCosts.Length ? opt.LayerVoiceCosts[li] : 1;
                    chipVoices[layerChips[li]] = Math.Min(3, chipVoices[layerChips[li]] + vc);
                }
                chosenLayerChips[i] = layerChips;
            }
            else
            {
                int pref = Math.Clamp(opt.TrackIndex % numSids, 0, numSids - 1);
                int chosen = -1;
                if (CanPlaceSingleChipOptionOnChip(opt, chipModels[pref]) && chipVoices[pref] + opt.TotalVoices <= 3)
                {
                    chosen = pref;
                }
                else
                {
                    for (int c = 0; c < numSids; c++)
                    {
                        if (CanPlaceSingleChipOptionOnChip(opt, chipModels[c]) && chipVoices[c] + opt.TotalVoices <= 3)
                        {
                            chosen = c;
                            break;
                        }
                    }
                }
                if (chosen < 0)
                {
                    chosen = pref;
                    for (int c = 0; c < numSids; c++)
                    {
                        if (CanPlaceSingleChipOptionOnChip(opt, chipModels[c]))
                        {
                            chosen = c;
                            break;
                        }
                    }
                }

                var layerChips = new int[opt.LayerVols.Length];
                Array.Fill(layerChips, chosen);
                chosenLayerChips[i] = layerChips;
                chipVoices[chosen] += opt.TotalVoices;
            }
        }

        return EvaluatePhraseAssignment(
            phrase, baselineOpts, chosenLayerChips, chipVoices, numSids, chipModels,
            allowDynamicMasterVol: false, allowFilterResolution: false, audibilityMode: audibilityMode,
            maxRamBytes: maxRamBytes, voiceAlloc: voiceAlloc,
            preferTrackOverrides: preferTrackOverrides, useLoadedInstrumentsOnly: useLoadedInstrumentsOnly,
            stereoStage: stereoStage);
    }

    private static bool AreEquivalentPhraseStates(PhraseState a, PhraseState b)
    {
        if (Math.Abs(a.EmissionLoss - b.EmissionLoss) > 1e-6)
            return false;
        if (a.TrackTiers.Count != b.TrackTiers.Count || a.ChipMasterVols.Count != b.ChipMasterVols.Count)
            return false;
        foreach (var (trk, tier) in a.TrackTiers)
        {
            if (!b.TrackTiers.TryGetValue(trk, out var otherTier) || !string.Equals(tier, otherTier, StringComparison.OrdinalIgnoreCase))
                return false;
            if (a.TrackPrimaryChips.GetValueOrDefault(trk, -1) != b.TrackPrimaryChips.GetValueOrDefault(trk, -1))
                return false;
        }
        foreach (var (chip, mv) in a.ChipMasterVols)
        {
            if (!b.ChipMasterVols.TryGetValue(chip, out var otherMv) || mv != otherMv)
                return false;
        }
        return true;
    }

    private static PhraseState EvaluatePhraseAssignment(
        MusicalPhrase phrase,
        TrackTierOption[] chosenOpt,
        int[][] chosenLayerChips,
        int[] chipVoicesUsed,
        int numSids,
        string[] chipModels,
        bool allowDynamicMasterVol,
        bool allowFilterResolution,
        AudibilityMode audibilityMode = AudibilityMode.Conservative,
        int? maxRamBytes = null,
        VoiceAllocationMode voiceAlloc = VoiceAllocationMode.Auto,
        bool preferTrackOverrides = true,
        bool useLoadedInstrumentsOnly = false,
        StereoStageMode stereoStage = StereoStageMode.Orchestral)
    {
        var trackTiers = new Dictionary<int, string>(chosenOpt.Length);
        var trackPrimaryChips = new Dictionary<int, int>(chosenOpt.Length);
        var trackLayerChips = new Dictionary<int, int[]>(chosenOpt.Length);
        var trackCellKeys = new Dictionary<int, string>(chosenOpt.Length);
        var trackResolvedTiers = new Dictionary<int, SidFontTier?>(chosenOpt.Length);
        var chipMasterVols = new Dictionary<int, byte>(numSids);
        var chipVolMismatch = new Dictionary<int, double>(numSids);
        var chipFilters = new Dictionary<int, ChipFilterDecision>(numSids);

        var voicesByChip = new List<PlacedChipVoice>[numSids];
        for (int c = 0; c < numSids; c++)
            voicesByChip[c] = [];

        // Compute relative SF2 loudness across active tracks in this phrase so 8580 multi-SID
        // $D418 grouping naturally isolates quiet background pads from loud foreground tracks.
        double maxPhraseRawSf2 = double.NegativeInfinity;
        if (numSids > 1 && allowDynamicMasterVol)
        {
            foreach (var st in phrase.TrackAmbitus.Values)
            {
                if (st.RawSf2LufsDb is { } ldb && double.IsFinite(ldb) && ldb > maxPhraseRawSf2)
                    maxPhraseRawSf2 = ldb;
            }
        }
        bool hasPhraseRawSf2 = double.IsFinite(maxPhraseRawSf2) && maxPhraseRawSf2 > -58.0;

        // Identify foreground melody tracks so $D418 never crushes main melodies on their chip,
        // while pure accompaniment/bass chips retain full $D418 < 15 dynamic range.
        int topPromTrack = -1;
        double topPromVal = -1.0;
        for (int i = 0; i < chosenOpt.Length; i++)
        {
            if (chosenOpt[i].Prominence > topPromVal)
            {
                topPromVal = chosenOpt[i].Prominence;
                topPromTrack = chosenOpt[i].TrackIndex;
            }
        }
        var chipHasForegroundMelody = new bool[numSids];
        var chipForegroundMelWeight = new double[numSids];
        var chipForegroundMelTargetVol = new byte[numSids];
        var chipMinQuietRelSf2 = new double[numSids];

        double totalLoss = 0.0;
        for (int i = 0; i < chosenOpt.Length; i++)
        {
            var opt = chosenOpt[i];
            var layerChips = chosenLayerChips[i];
            trackTiers[opt.TrackIndex] = opt.TierKind;
            trackPrimaryChips[opt.TrackIndex] = layerChips.Length > 0 ? layerChips[0] : 0;
            trackLayerChips[opt.TrackIndex] = [.. layerChips];
            trackCellKeys[opt.TrackIndex] = opt.CellKey;
            trackResolvedTiers[opt.TrackIndex] = opt.ResolvedTier;
            totalLoss += opt.Prominence * opt.Loss;
            if (opt.TotalVoices > 1 && (maxRamBytes is <= 5600 || voiceAlloc == VoiceAllocationMode.Fixed))
                totalLoss += 0.22 * (opt.TotalVoices - 1);

            bool hasAmb = phrase.TrackAmbitus.TryGetValue(opt.TrackIndex, out var trkAmb);
            bool isForegroundMelody = hasAmb && trkAmb!.IsMelodyRole;
            if (!isForegroundMelody && phrase.ActiveTrackIndices.Count > 1 && opt.TrackIndex == topPromTrack && (!hasAmb || !trkAmb!.IsAccompaniment))
                isForegroundMelody = true;

            double trackRelSf2Db = 0.0;
            if (hasPhraseRawSf2
                && hasAmb
                && trkAmb!.RawSf2LufsDb is { } trkSf2Db
                && double.IsFinite(trkSf2Db))
            {
                trackRelSf2Db = Math.Clamp(trkSf2Db - maxPhraseRawSf2, -24.0, 0.0);
            }

            int layerCount = Math.Max(1, Math.Min(layerChips.Length, opt.LayerVols.Length));
            double layerWeight = opt.Prominence / layerCount;
            for (int li = 0; li < layerCount; li++)
            {
                int targetChip = Math.Clamp(layerChips[li], 0, numSids - 1);
                byte vol = li < opt.LayerVols.Length ? opt.LayerVols[li] : (byte)15;
                if (isForegroundMelody && li == 0)
                {
                    chipHasForegroundMelody[targetChip] = true;
                    chipForegroundMelWeight[targetChip] += Math.Max(0.25, layerWeight);
                    if (vol > chipForegroundMelTargetVol[targetChip])
                        chipForegroundMelTargetVol[targetChip] = vol;
                }
                else if (!isForegroundMelody && hasPhraseRawSf2 && trackRelSf2Db < -3.0)
                {
                    // Map true SF2 attenuation gently into 8580 chip $D418 desired volume [4..15]
                    // for non-melody background tracks so quiet pads can share a lower-$D418 chip.
                    vol = (byte)Math.Clamp((int)Math.Round(vol * Math.Pow(10.0, trackRelSf2Db / 26.0)), 4, 15);
                    chipMinQuietRelSf2[targetChip] = Math.Min(chipMinQuietRelSf2[targetChip], trackRelSf2Db);
                }
                int baseS = li < opt.LayerBaseS.Length ? opt.LayerBaseS[li] : 8;
                bool needsFilt = li < opt.LayerNeedsFilter.Length && opt.LayerNeedsFilter[li];
                var fSpec = li < opt.LayerFilters.Length ? opt.LayerFilters[li] : default;
                bool hasSweep = li < opt.LayerHasActiveSweep.Length && opt.LayerHasActiveSweep[li];
                bool hasNoise = li < opt.LayerHasNoise.Length && opt.LayerHasNoise[li];

                voicesByChip[targetChip].Add(new PlacedChipVoice(
                    opt, li, layerWeight, vol, baseS, needsFilt, fSpec, hasSweep, hasNoise));
            }
        }

        // Continuous separation penalty when a chip mixes a foreground melody with heavily attenuated quiet tracks
        // (encourages beam search to place quiet accompaniment pads on their own chip).
        if (numSids > 1 && hasPhraseRawSf2)
        {
            for (int c = 0; c < numSids; c++)
            {
                if (chipHasForegroundMelody[c] && chipMinQuietRelSf2[c] < -6.0)
                    totalLoss += 0.018 * (-chipMinQuietRelSf2[c] - 6.0);
            }
        }

        // Continuous percussion slot contention penalty on last chip (SID 3 center in 3-SID Orchestral)
        // proportional to phrase.PercDensity so busy drum phrases protect their voice slot strongly.
        if (phrase.HasPercussion && chipVoicesUsed[numSids - 1] >= 3)
        {
            double percPressure = Math.Max(0.15, phrase.PercDensity);
            totalLoss += 0.65 * percPressure;
        }

        // Continuous stereo-stage balance across SID chips based on each track's loudness-weighted Prominence
        // plus equal-footed percussion prominence on the percussion chip (numSids - 1).
        if (numSids > 1 && phrase.ActiveTrackIndices.Count >= numSids)
        {
            var chipPrimaryProm = new double[numSids];
            double totalPrimaryProm = 0.0;
            for (int i = 0; i < chosenOpt.Length; i++)
            {
                int pc = Math.Clamp(trackPrimaryChips[chosenOpt[i].TrackIndex], 0, numSids - 1);
                double prom = Math.Max(0.0, chosenOpt[i].Prominence);
                chipPrimaryProm[pc] += prom;
                totalPrimaryProm += prom;
            }
            if (phrase.HasPercussion)
            {
                double percProm = (stereoStage == StereoStageMode.Orchestral && numSids >= 3 ? 0.35 : 0.30)
                    * Math.Max(0.15, phrase.PercDensity);
                chipPrimaryProm[numSids - 1] += percProm;
                totalPrimaryProm += percProm;
            }
            if (totalPrimaryProm > 1e-6)
            {
                double idealShare = 1.0 / numSids;
                double sumSqDev = 0.0;
                for (int c = 0; c < numSids; c++)
                {
                    double dev = (chipPrimaryProm[c] / totalPrimaryProm) - idealShare;
                    sumSqDev += dev * dev;
                }
                double rmsShareDev = Math.Sqrt(sumSqDev / numSids);
                totalLoss += 0.20 * rmsShareDev;
            }
        }

        for (int c = 0; c < numSids; c++)
        {
            var chipVoices = voicesByChip[c];
            if (chipVoices.Count == 0)
            {
                chipMasterVols[c] = 15;
                chipVolMismatch[c] = 0.0;
                chipFilters[c] = new ChipFilterDecision(ChipFilterPolicy.Bypass, null, default, []);
                continue;
            }

            if (numSids > 1 && phrase.ActiveTrackIndices.Count > 1 && chipVoices.Count > 1)
            {
                int distinctTracks = 0;
                for (int vi = 0; vi < chipVoices.Count; vi++)
                {
                    int trk = chipVoices[vi].Opt.TrackIndex;
                    bool seen = false;
                    for (int vj = 0; vj < vi; vj++)
                    {
                        if (chipVoices[vj].Opt.TrackIndex == trk)
                        {
                            seen = true;
                            break;
                        }
                    }
                    if (!seen)
                        distinctTracks++;
                }

                // Tiny quadratic chip-crowding tie-breaker so tied EmissionLoss states spread
                // tracks across available SID chips for stereo separation and $D417/$D418 headroom.
                totalLoss += 0.0012 * distinctTracks * (distinctTracks - 1)
                    + 0.0003 * chipVoices.Count * (chipVoices.Count - 1);
            }

            // 1. Dynamic $D418 Chip-Volume Tracking (8580 only; 6581 clicks on $D418 changes)
            byte bestVol = 15;
            double bestVolLoss = double.PositiveInfinity;
            bool chipSupportsDynamicMv = c < chipModels.Length
                && !DualSid.Is6581(chipModels[c]);
            List<byte> volCandidates;
            if (allowDynamicMasterVol && chipSupportsDynamicMv)
            {
                volCandidates = chipVoices.Select(v => v.DesiredVol).Distinct().ToList();
                if (!volCandidates.Contains((byte)15))
                    volCandidates.Add(15);
            }
            else
            {
                volCandidates = [15];
            }

            bool percActiveOnChip = phrase.HasPercussion && c == numSids - 1;
            double percMvWeight = percActiveOnChip ? Math.Max(0.25, 0.55 * Math.Max(0.25, phrase.PercDensity)) : 0.0;

            foreach (byte candVol in volCandidates)
            {
                double vLoss = 0.0;
                foreach (var v in chipVoices)
                {
                    if (candVol == v.DesiredVol)
                        continue;

                    double actualV = Math.Max(1.0, candVol);
                    double targetV = Math.Max(1.0, v.DesiredVol);
                    double deltaDb = Math.Abs(20.0 * Math.Log10(actualV / targetV));

                    double unabsorbableDb;
                    if (candVol > v.DesiredVol)
                    {
                        // Hardware 0x06 CmdSetSr only scales the 4-bit Sustain nibble (1..BaseS),
                        // NEVER the Attack-Decay peak (0xFF). Compute physically unabsorbable dB error.
                        double maxSustainAbsorbDb = v.BaseS >= 2 ? 20.0 * Math.Log10(v.BaseS) : 0.0;
                        double sustainResidualDb = Math.Max(0.0, deltaDb - 0.55 * maxSustainAbsorbDb);
                        double attackOvershootDb = 0.45 * deltaDb;
                        unabsorbableDb = sustainResidualDb + attackOvershootDb;
                    }
                    else
                    {
                        // Sustain cannot boost above BaseS: full deficit is unabsorbable.
                        unabsorbableDb = deltaDb;
                    }

                    double dbLoss = 0.025 * unabsorbableDb + 0.0020 * unabsorbableDb * unabsorbableDb;
                    vLoss += v.LayerWeight * dbLoss;
                }

                // Protect foreground melodies and active percussion on this chip from being crushed by
                // quiet accompaniment/sub-layers via $D418 (while pure accompaniment chips retain full $D418 < 15).
                if (percActiveOnChip && candVol < 15)
                {
                    double percDeltaDb = Math.Abs(20.0 * Math.Log10(Math.Max(1.0, candVol) / 15.0));
                    double percDbLoss = 0.025 * percDeltaDb + 0.0020 * percDeltaDb * percDeltaDb;
                    vLoss += percMvWeight * percDbLoss;
                }
                if (chipHasForegroundMelody[c] && candVol < chipForegroundMelTargetVol[c])
                {
                    double melTarget = Math.Max(1.0, chipForegroundMelTargetVol[c]);
                    double melDeltaDb = Math.Abs(20.0 * Math.Log10(Math.Max(1.0, candVol) / melTarget));
                    double melDbLoss = 0.030 * melDeltaDb + 0.0025 * melDeltaDb * melDeltaDb;
                    vLoss += Math.Max(0.45, chipForegroundMelWeight[c]) * melDbLoss;
                }

                if (vLoss < bestVolLoss)
                {
                    bestVolLoss = vLoss;
                    bestVol = candVol;
                }
            }

            double audibilityScale = audibilityMode == AudibilityMode.Relaxed ? 0.80 : 1.0;
            chipMasterVols[c] = bestVol;
            chipVolMismatch[c] = bestVolLoss * audibilityScale;
            totalLoss += bestVolLoss * audibilityScale;

            // 2. 3-Stage $D417 Filter Conflict Escalation (per-layer, NEVER dropping SL1/SL2)
            var filteredVoices = chipVoices.Where(v => v.NeedsFilter).ToList();

            if (filteredVoices.Count == 0)
            {
                chipFilters[c] = new ChipFilterDecision(ChipFilterPolicy.Bypass, null, default, []);
            }
            else if (filteredVoices.Count == 1)
            {
                var owner = filteredVoices[0];
                chipFilters[c] = new ChipFilterDecision(ChipFilterPolicy.ExclusiveOwner, owner.Opt.TrackIndex, owner.FilterSpec, []);
            }
            else if (filteredVoices.Select(v => v.Opt.TrackIndex).Distinct().Count() == 1
                && AreAllLayerFiltersEquivalent(filteredVoices))
            {
                // Multi-layer same-chip tier where all layers share the identical hardware filter spec: zero conflict.
                var owner = filteredVoices[0];
                chipFilters[c] = new ChipFilterDecision(ChipFilterPolicy.ExclusiveOwner, owner.Opt.TrackIndex, owner.FilterSpec, []);
            }
            else
            {
                var trackFilteredCounts = new Dictionary<int, int>();
                foreach (var fv in filteredVoices)
                    trackFilteredCounts[fv.Opt.TrackIndex] = trackFilteredCounts.GetValueOrDefault(fv.Opt.TrackIndex) + 1;

                // Stage 2: Evaluate shared compromise filter (when filter resolution is enabled)
                bool chipIs6581 = c < chipModels.Length && DualSid.Is6581(chipModels[c]);
                NativeFilterSpec sharedSpec = default;
                double sharedPenalty = 0.0;
                bool canShare = allowFilterResolution
                    && TryBuildSharedCompromiseFilter(filteredVoices, chipIs6581, out sharedSpec, out sharedPenalty);
                double sharedCost = canShare ? sharedPenalty : double.PositiveInfinity;

                // Stage 3: Exclusive owner — use measured SidFont deprivation cost directly (no double-counting);
                // apply physical per-layer filter sensitivity only to unmeasured synthetic/loaded fallback estimates.
                PlacedChipVoice bestOwner = filteredVoices[0];
                double bestExclCost = double.PositiveInfinity;
                foreach (var candOwner in filteredVoices)
                {
                    double depCost = 0.0;
                    foreach (var other in filteredVoices)
                    {
                        double effDep = other.Opt.IsMeasuredDepCost
                            ? other.Opt.FilterDeprivationCost
                            : other.Opt.FilterDeprivationCost * FilterMaskAndCoherencePrimitives.ComputeLayerFilterSensitivity(
                                other.HasNoise, other.FilterSpec.FiltMode, other.FilterSpec.FiltCutoff, other.FilterSpec.FiltRes, chipIs6581);
                        if (other.Opt.TrackIndex != candOwner.Opt.TrackIndex)
                        {
                            double w = other.Opt.Prominence / trackFilteredCounts[other.Opt.TrackIndex];
                            depCost += w * effDep;
                        }
                        else if (!AreFilterSpecsEquivalent(other.FilterSpec, candOwner.FilterSpec))
                        {
                            depCost += other.LayerWeight * effDep;
                        }
                    }
                    if (depCost < bestExclCost)
                    {
                        bestExclCost = depCost;
                        bestOwner = candOwner;
                    }
                }

                if (sharedCost <= bestExclCost && canShare)
                {
                    totalLoss += sharedCost;
                    int leadOwner = filteredVoices.OrderByDescending(v => v.Opt.Prominence).First().Opt.TrackIndex;
                    chipFilters[c] = new ChipFilterDecision(
                        ChipFilterPolicy.SharedCompromise,
                        leadOwner,
                        sharedSpec,
                        []);
                }
                else
                {
                    totalLoss += bestExclCost;
                    int ownerTrk = bestOwner.Opt.TrackIndex;
                    var dryTwins = allowFilterResolution
                        ? filteredVoices.Where(v => v.Opt.TrackIndex != ownerTrk).Select(v => v.Opt.TrackIndex).Distinct().ToList()
                        : [];
                    chipFilters[c] = new ChipFilterDecision(
                        allowFilterResolution ? ChipFilterPolicy.ExclusiveOwnerPlusDryTwins : ChipFilterPolicy.ExclusiveOwner,
                        ownerTrk,
                        bestOwner.FilterSpec,
                        dryTwins);
                }
            }
        }

        return new PhraseState(
            trackTiers, trackPrimaryChips, trackLayerChips, trackCellKeys, trackResolvedTiers,
            chipMasterVols, chipVolMismatch, chipFilters, totalLoss);
    }

    private static bool TryBuildSharedCompromiseFilter(
        IReadOnlyList<PlacedChipVoice> filteredVoices,
        bool is6581,
        out NativeFilterSpec compromiseSpec,
        out double compromisePenalty)
    {
        compromiseSpec = default;
        compromisePenalty = 0.0;

        if (filteredVoices.Count < 2)
            return false;

        var firstSpec = filteredVoices[0].FilterSpec;
        if (firstSpec.FiltEnabled == 0)
            return false;
        byte mode = (byte)(firstSpec.FiltMode & 0x70);
        double weightedLogHz = 0.0;
        double weightedRes = 0.0;
        double weightSum = 0.0;

        for (int i = 0; i < filteredVoices.Count; i++)
        {
            var vi = filteredVoices[i];
            if (vi.HasActiveSweep)
                return false;
            var fi = vi.FilterSpec;
            if (fi.FiltEnabled == 0)
                return false;

            for (int j = i + 1; j < filteredVoices.Count; j++)
            {
                var vj = filteredVoices[j];
                var fj = vj.FilterSpec;
                if (fj.FiltEnabled == 0)
                    return false;
                if (!FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
                        fi.FiltMode, fi.FiltCutoff, fi.FiltRes, vi.HasActiveSweep,
                        fj.FiltMode, fj.FiltCutoff, fj.FiltRes, vj.HasActiveSweep,
                        maxCutoffOctaves: 0.35, maxResDelta: 3, is6581: is6581))
                {
                    return false;
                }
            }

            double hz = Math.Max(1.0, FilterMaskAndCoherencePrimitives.CutoffByteToHzExact(fi.FiltCutoff, is6581));
            int res = fi.FiltRes & 0x0F;
            weightedLogHz += vi.LayerWeight * Math.Log2(hz);
            weightedRes += vi.LayerWeight * res;
            weightSum += vi.LayerWeight;
        }

        double targetLogHz = weightedLogHz / Math.Max(1e-6, weightSum);
        byte compCut = 4;
        double bestOctDist = double.PositiveInfinity;
        for (int c = 4; c <= 255; c++)
        {
            double dist = Math.Abs(Math.Log2(Math.Max(1.0, FilterMaskAndCoherencePrimitives.CutoffByteToHzExact(c, is6581))) - targetLogHz);
            if (dist < bestOctDist)
            {
                bestOctDist = dist;
                compCut = (byte)c;
            }
        }
        byte compRes = (byte)Math.Clamp((int)Math.Round(weightedRes / Math.Max(1e-6, weightSum)), 0, 15);

        compromiseSpec = new NativeFilterSpec
        {
            FiltEnabled = 1,
            FiltMode = (byte)(0x80 | mode),
            FiltCutoff = compCut,
            FiltRes = compRes,
            // Pre-allocation hardware-neutral mask; Stage3Fx.FilterSovereignty strips actual dry/percussion channels post-allocation.
            FiltVoiceMask = 0x07,
        };

        double compLogHz = Math.Log2(Math.Max(1.0, FilterMaskAndCoherencePrimitives.CutoffByteToHzExact(compCut, is6581)));
        double penalty = 0.0;
        foreach (var v in filteredVoices)
        {
            double vLogHz = Math.Log2(Math.Max(1.0, FilterMaskAndCoherencePrimitives.CutoffByteToHzExact(v.FilterSpec.FiltCutoff, is6581)));
            double cutShift = Math.Abs(vLogHz - compLogHz) / 0.35;
            double resShift = Math.Abs((v.FilterSpec.FiltRes & 0x0F) - compRes) / 15.0;
            double sens = FilterMaskAndCoherencePrimitives.ComputeLayerFilterSensitivity(
                v.HasNoise, v.FilterSpec.FiltMode, v.FilterSpec.FiltCutoff, v.FilterSpec.FiltRes, is6581);
            penalty += v.LayerWeight * sens * (0.045 * cutShift + 0.02 * resShift);
        }
        compromisePenalty = penalty;
        return true;
    }

    private static double ComputePhraseTransitionCost(
        MusicalPhrase prevPhrase,
        PhraseState prev,
        MusicalPhrase curPhrase,
        PhraseState cur,
        int numSids,
        StereoStageMode stereoStage = StereoStageMode.Orchestral)
    {
        double restDiscount = curPhrase.PrecededByRest ? 0.35 : 1.0; // Reduced by 65% if PrecededByRest
        double cost = 0.0;

        foreach (var (trk, curKind) in cur.TrackTiers)
        {
            if (!prev.TrackTiers.TryGetValue(trk, out var prevKind))
                continue;

            double prom = Math.Max(0.05, curPhrase.TrackProminence.GetValueOrDefault(trk, 0.25));
            bool tierKindChanged = !string.Equals(prevKind, curKind, StringComparison.OrdinalIgnoreCase);
            bool cellKeyChanged = prev.TrackCellKeys.TryGetValue(trk, out var prevCellKey)
                && cur.TrackCellKeys.TryGetValue(trk, out var curCellKey)
                && !string.Equals(prevCellKey, curCellKey, StringComparison.OrdinalIgnoreCase);
            var prevTier = prev.TrackResolvedTiers.GetValueOrDefault(trk);
            var curTier = cur.TrackResolvedTiers.GetValueOrDefault(trk);
            bool resolvedTierChanged = prevTier is not null && curTier is not null && !ReferenceEquals(prevTier, curTier);

            if (tierKindChanged || cellKeyChanged || resolvedTierChanged)
            {
                if (prevTier is not null && curTier is not null)
                {
                    double seamDist = FilterMaskAndCoherencePrimitives.ComputePatchSeamDistance(prevTier, curTier);
                    if (seamDist >= 1e-6)
                    {
                        cost += 0.55 * prom * seamDist * restDiscount;
                    }
                    else if (tierKindChanged)
                    {
                        int prevV = TierVoiceCount(prevKind);
                        int curV = TierVoiceCount(curKind);
                        double flipCost = prevV != curV ? 0.22 : 0.12;
                        cost += prom * flipCost * restDiscount;
                    }
                }
                else
                {
                    int prevV = TierVoiceCount(prevKind);
                    int curV = TierVoiceCount(curKind);
                    double flipCost = prevV != curV ? 0.22 : (tierKindChanged ? 0.12 : 0.15);
                    cost += prom * flipCost * restDiscount;
                }
            }

            double chipMovePenalty = stereoStage == StereoStageMode.Orchestral
                ? 8.0 * prom
                : prom * 0.14 * restDiscount;

            if (prev.TrackLayerChips.TryGetValue(trk, out var prevChips)
                && cur.TrackLayerChips.TryGetValue(trk, out var curChips))
            {
                if (!prevChips.SequenceEqual(curChips))
                    cost += chipMovePenalty;
            }
            else if (prev.TrackPrimaryChips.TryGetValue(trk, out int prevChip)
                && cur.TrackPrimaryChips.TryGetValue(trk, out int curChip)
                && prevChip != curChip)
            {
                cost += chipMovePenalty;
            }
        }

        // $D417 filter routing-shock & filter-mode-flip penalties + $D418 step smoothness
        for (int c = 0; c < numSids; c++)
        {
            var pf = prev.ChipFilters[c];
            var cf = cur.ChipFilters[c];

            if (pf.Policy != ChipFilterPolicy.Bypass && cf.Policy != ChipFilterPolicy.Bypass)
            {
                byte pMode = (byte)(pf.FilterSpec.FiltMode & 0x70);
                byte cMode = (byte)(cf.FilterSpec.FiltMode & 0x70);
                if (pMode != cMode)
                    cost += 0.15 * restDiscount;

                int cutDiff = Math.Abs(pf.FilterSpec.FiltCutoff - cf.FilterSpec.FiltCutoff);
                if (cutDiff > 24)
                    cost += 0.10 * (cutDiff / 255.0) * restDiscount;
            }
            else if (pf.Policy != cf.Policy)
            {
                cost += 0.04 * restDiscount;
            }

            byte pv = prev.ChipMasterVols.GetValueOrDefault(c, (byte)15);
            byte cv = cur.ChipMasterVols.GetValueOrDefault(c, (byte)15);
            int volJump = Math.Abs(pv - cv);
            if (volJump > 3)
                cost += 0.04 * (volJump / 15.0) * restDiscount;
        }

        _ = prevPhrase;
        return cost;
    }

    private static string NormalizeChipModel(string? chip)
    {
        if (string.IsNullOrWhiteSpace(chip))
            return string.Empty;
        if (DualSid.Is6581(chip))
            return "6581";
        if (chip.Contains("8580", StringComparison.OrdinalIgnoreCase))
            return "8580";
        return chip.Trim().ToLowerInvariant();
    }

    private static bool ChipsMatch(string required, string available)
    {
        string r = NormalizeChipModel(required);
        string a = NormalizeChipModel(available);
        return r.Length == 0 || a.Length == 0 || string.Equals(r, a, StringComparison.Ordinal);
    }

    internal static bool IsTierCompatibleWithChipModels(SidFontTier tier, string[] chipModels)
    {
        if (chipModels.Length == 0)
            return false;

        bool isCross = tier.Kind is SidFontTierKinds.CrossSid2v or SidFontTierKinds.CrossSid3v or SidFontTierKinds.CrossSid4v or SidFontTierKinds.CrossSid6v;
        if (isCross)
        {
            int spread = Math.Min(chipModels.Length, tier.Layers.Count > 0 ? tier.Layers.Count : tier.Chips.Count);
            if (spread <= 0 || spread > chipModels.Length)
                return false;

            var req = new string[spread];
            for (int li = 0; li < spread; li++)
            {
                req[li] = li < tier.Layers.Count && !string.IsNullOrWhiteSpace(tier.Layers[li].Chip)
                    ? tier.Layers[li].Chip
                    : (li < tier.Chips.Count ? tier.Chips[li] : string.Empty);
            }

            var used = new bool[chipModels.Length];
            bool CanMatch(int li)
            {
                if (li == spread)
                    return true;
                for (int ci = 0; ci < chipModels.Length; ci++)
                {
                    if (!used[ci] && ChipsMatch(req[li], chipModels[ci]))
                    {
                        used[ci] = true;
                        if (CanMatch(li + 1))
                            return true;
                        used[ci] = false;
                    }
                }
                return false;
            }
            return CanMatch(0);
        }

        // Single-chip tier (1V or SameChip*): at least one chip in chipModels must satisfy every layer/chip tag.
        for (int ci = 0; ci < chipModels.Length; ci++)
        {
            string avail = chipModels[ci];
            bool ok = true;
            foreach (var layer in tier.Layers)
            {
                if (!ChipsMatch(layer.Chip, avail))
                {
                    ok = false;
                    break;
                }
            }
            if (ok)
            {
                foreach (string reqChip in tier.Chips)
                {
                    if (!ChipsMatch(reqChip, avail))
                    {
                        ok = false;
                        break;
                    }
                }
            }
            if (ok)
                return true;
        }
        return false;
    }

    private static bool CanPlaceSingleChipOptionOnChip(TrackTierOption opt, string chipModel)
    {
        for (int i = 0; i < opt.RequiredLayerChips.Length; i++)
        {
            if (!ChipsMatch(opt.RequiredLayerChips[i], chipModel))
                return false;
        }
        return true;
    }

    private static List<int[]> EnumerateCrossChipPlacements(
        TrackTierOption opt,
        int[] chipVoicesUsed,
        int numSids,
        bool strictPercReserve,
        int lastChip,
        string[] chipModels)
    {
        int spread = Math.Min(numSids, opt.ChipSpread);
        var placements = new List<int[]>();
        var current = new int[spread];
        var used = new bool[numSids];

        void AssignLayer(int li)
        {
            if (li == spread)
            {
                placements.Add((int[])current.Clone());
                return;
            }

            string reqChip = li < opt.RequiredLayerChips.Length ? opt.RequiredLayerChips[li] : string.Empty;
            int vc = li < opt.LayerVoiceCosts.Length ? opt.LayerVoiceCosts[li] : 1;
            for (int c = 0; c < numSids; c++)
            {
                if (used[c])
                    continue;
                int cap = (strictPercReserve && c == lastChip) ? 2 : 3;
                if (chipVoicesUsed[c] + vc > cap)
                    continue;
                if (!ChipsMatch(reqChip, chipModels[c]))
                    continue;

                used[c] = true;
                current[li] = c;
                AssignLayer(li + 1);
                used[c] = false;
            }
        }

        AssignLayer(0);
        return placements;
    }

    private static int[] PickGreedyCrossChipPlacement(
        TrackTierOption opt,
        int[] chipVoicesUsed,
        int numSids,
        string[] chipModels)
    {
        int spread = Math.Min(numSids, opt.ChipSpread);
        var result = new int[spread];
        var used = new bool[numSids];

        for (int li = 0; li < spread; li++)
        {
            string reqChip = li < opt.RequiredLayerChips.Length ? opt.RequiredLayerChips[li] : string.Empty;
            int best = -1;
            for (int c = 0; c < numSids; c++)
            {
                if (used[c] || !ChipsMatch(reqChip, chipModels[c]))
                    continue;
                if (best < 0 || chipVoicesUsed[c] < chipVoicesUsed[best])
                    best = c;
            }
            if (best < 0)
            {
                for (int c = 0; c < numSids; c++)
                {
                    if (!used[c] && (best < 0 || chipVoicesUsed[c] < chipVoicesUsed[best]))
                        best = c;
                }
            }
            best = Math.Max(0, best);
            used[best] = true;
            result[li] = best;
        }
        return result;
    }

    private static bool AreFilterSpecsEquivalent(in NativeFilterSpec a, in NativeFilterSpec b)
    {
        if (a.FiltEnabled != b.FiltEnabled)
            return false;
        if (a.FiltEnabled == 0)
            return true;
        return (a.FiltMode & 0x70) == (b.FiltMode & 0x70)
            && a.FiltCutoff == b.FiltCutoff
            && (a.FiltRes & 0x0F) == (b.FiltRes & 0x0F)
            && a.FiltEnvTicks == b.FiltEnvTicks
            && a.FiltEnvStep == b.FiltEnvStep
            && a.FiltEnvDelta == b.FiltEnvDelta
            && a.FiltLfoTicks == b.FiltLfoTicks
            && a.FiltLfoSpeed == b.FiltLfoSpeed
            && a.FiltStage2Delay == b.FiltStage2Delay
            && a.FtLen == b.FtLen;
    }

    private static bool AreAllLayerFiltersEquivalent(IReadOnlyList<PlacedChipVoice> filteredVoices)
    {
        if (filteredVoices.Count <= 1)
            return true;
        var first = filteredVoices[0].FilterSpec;
        for (int i = 1; i < filteredVoices.Count; i++)
        {
            if (!AreFilterSpecsEquivalent(first, filteredVoices[i].FilterSpec))
                return false;
        }
        return true;
    }

    private static int TierVoiceCount(string tierKind) => tierKind switch
    {
        SidFontTierKinds.CrossSid6v => 6,
        SidFontTierKinds.CrossSid4v => 4,
        SidFontTierKinds.CrossSid3v => 3,
        SidFontTierKinds.SameChip3v => 3,
        SidFontTierKinds.CrossSid2v => 2,
        SidFontTierKinds.SameChip2v => 2,
        _ => 1,
    };

    private static bool HasLateTailModulationRisk(SidFontTier tier)
    {
        for (int li = 0; li < tier.Layers.Count; li++)
        {
            if (HasLateTailModulationRisk(tier.Layers[li]))
                return true;
        }
        return false;
    }

    private static bool HasLateTailModulationRisk(SidFontLayer layer)
    {
        var g = layer.ResolveGenome();
        var f = layer.ResolveFilter();
        return g.VibDelay > 0 || g.HasVib != 0 || g.PtLfoSpeed > 0 || f.FiltEnabled != 0;
    }

    private static bool HasPitchDriftHazard(SidFontTier tier)
    {
        for (int li = 0; li < tier.Layers.Count; li++)
        {
            if (HasPitchDriftHazard(tier.Layers[li]))
                return true;
        }
        return false;
    }

    private static bool HasPitchDriftHazard(SidFontLayer layer)
    {
        var g = layer.ResolveGenome();
        bool hasVib = g.VibDelay > 0 || g.HasVib != 0;
        if (hasVib && ((g.VibCmp & 0x01) != 0))
            return true;
        if (layer.Genome?.WtRows is { Count: > 0 } wtRows)
        {
            foreach (var row in wtRows)
            {
                if (row.Wave is 0xF1 or 0xF2)
                    return true;
            }
        }
        return false;
    }
}
