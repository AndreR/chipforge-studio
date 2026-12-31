using ChipForge.Core.Autotune;

namespace ChipForge.Core.SidFont;

/// <summary>
/// Per-phrase observation bucket for <see cref="SidFontAutotuneHook.SolveTrackPhraseViterbi"/>,
/// aggregating all cell observations and total duration weight in a single musical phrase.
/// </summary>
internal sealed record PhraseCellObservation(
    IReadOnlyList<(string CellKey, SidFontCell Cell, SidFontTier Tier, double Weight)> Observations,
    bool PrecededByRest,
    double TotalWeight,
    IReadOnlyList<double>? ObservationDurationsSec);

/// <summary>
/// <see cref="IAutotuneHook"/> implementation that resolves GM melodic instruments and GM drum notes
/// from a <see cref="SidFontStack"/> (honoring register, duration, velocity, articulation, explicit aliases,
/// chip model/count, Cross-SID 2V/3V &amp; Same-Chip 2V layering, and LUFS loudness profiles), optionally
/// falling back to live <see cref="RustAutotuneHook"/> for programs missing from the stack.
/// </summary>
public sealed class SidFontAutotuneHook : IAutotuneHook
{
    private const int MaxFineGrainedExportBudget = 36;

    private readonly record struct MelodicEventQuery(
        QuantizedEvent Ev,
        string ProgKey,
        int Prog,
        SidFontResolvedCell? Resolved,
        SidFontTierSelection? Selection);

    private sealed record TrackPhraseGroup(
        SidFontEntry Entry,
        TrackOverride? TrackOverride,
        List<PhraseCellObservation> PhraseObservations,
        List<List<MelodicEventQuery>> PhraseItems);

    private readonly SidFontStack _stack;
    private readonly IAutotuneHook? _fallbackHook;
    private readonly Action<string>? _log;
    private readonly Dictionary<int, TrackOverride> _trackOverrides;
    private readonly string? _sf2Path;

    public SidFontAutotuneHook(
        SidFontStack stack,
        IAutotuneHook? fallbackHook = null,
        Action<string>? log = null,
        IReadOnlyList<TrackOverride>? trackOverrides = null,
        string? sf2Path = null)
    {
        ArgumentNullException.ThrowIfNull(stack);
        _stack = stack;
        _fallbackHook = fallbackHook;
        _log = log;
        _sf2Path = sf2Path;
        _trackOverrides = [];
        if (trackOverrides is not null)
        {
            foreach (var ov in trackOverrides)
            {
                if (!string.IsNullOrWhiteSpace(ov.SidFontEntryId) || !string.IsNullOrWhiteSpace(ov.SidFontTierKind))
                    _trackOverrides[ov.TrackIndex] = ov;
            }
        }
    }

    public static string ClassifyRegister(int midiPitch) => midiPitch switch
    {
        < 52 => "low",
        <= 69 => "mid",
        _ => "high",
    };

    public static string ClassifyRegister(int midiPitch, int[]? registerAnchors)
    {
        if (registerAnchors is not { Length: 3 })
            return ClassifyRegister(midiPitch);
        int lowMidCut = (registerAnchors[0] + registerAnchors[1]) / 2;
        int midHighCut = (registerAnchors[1] + registerAnchors[2]) / 2;
        if (midiPitch < lowMidCut)
            return "low";
        if (midiPitch <= midHighCut)
            return "mid";
        return "high";
    }

    public const double ShortBucketMaxGateSec = 0.45;
    public const double LongBucketMaxGateSec = 1.65;

    public static string ClassifyDuration(double gateSec) => gateSec switch
    {
        < ShortBucketMaxGateSec => "short",
        < LongBucketMaxGateSec => "long",
        _ => "sustained",
    };

    public static string ClassifyVelocity(int vel, double dyn)
    {
        if (vel < 72 || dyn < 0.56)
            return "soft";
        if (vel >= 112 && dyn >= 0.88)
            return "hard";
        return "mid";
    }

    public static HashSet<int> DetectLegatoEventIds(IReadOnlyList<QuantizedEvent> events, double secPerRow)
    {
        var legatoIds = new HashSet<int>();
        if (events.Count == 0)
            return legatoIds;

        foreach (var trkGroup in events.GroupBy(e => e.Trk))
        {
            var ordered = trkGroup.OrderBy(e => e.R0).ThenBy(e => e.Pitch).ToList();
            for (int i = 0; i < ordered.Count; i++)
            {
                QuantizedEvent ev = ordered[i];
                if (ev.Legato)
                {
                    legatoIds.Add(ev.Id);
                    continue;
                }

                if (i == 0)
                    continue;

                QuantizedEvent prev = ordered[i - 1];
                double prevDurSec = Math.Max(1, prev.R1 - prev.R0) * secPerRow;
                int deltaPitch = Math.Abs(ev.Pitch - prev.Pitch);
                if (ev.R0 > prev.R0
                    && Math.Abs(ev.R0 - prev.R1) <= 1
                    && prevDurSec >= 0.12
                    && deltaPitch is >= 1 and <= 12)
                {
                    legatoIds.Add(ev.Id);
                }
            }
        }

        return legatoIds;
    }

    public static (NativeSidGenome Genome, NativeFilterSpec Filter)? ResolveWarmStartSeed(
        SidFontStack stack,
        int prog,
        string reg,
        string dur,
        string vel,
        string art,
        string[] availableChips,
        bool filterAllowed)
    {
        ArgumentNullException.ThrowIfNull(stack);
        SidFontResolvedCell? resolved = stack.ResolveGmProgram(prog, reg, dur, vel, art);
        if (resolved is null)
            return null;

        SidFontTierSelection? sel = SelectExportableBestTier(
            resolved.Cell,
            availableVoices: 1,
            availableChips: availableChips,
            filterAllowed: filterAllowed,
            maxWtRows: 16);
        if (sel is null || sel.Tier.Layers.Count == 0)
            return null;

        SidFontLayer layer0 = sel.Tier.Layers[0];
        NativeSidGenome g = layer0.ResolveGenome();
        NativeFilterSpec f = layer0.ResolveFilter();
        if (f.FiltEnabled != 0 && (f.FiltVoiceMask & 0x07) == 0)
            f = f with { FiltVoiceMask = 0x01 };
        return (g, f);
    }

    private static readonly int[] ComboSlotIds = [36, 38, 48, 49];

    /// <summary>
    /// Overrides the built-in Bass+Drum combo slots (36, 38, 48, 49) from the cascading
    /// <see cref="SidFontStack"/> when provided by a loaded pack (e.g. <c>medieval:36_tamb_bass</c>
    /// or <c>combo:36_*</c>), avoiding duplication with <see cref="SidTables"/>.
    /// </summary>
    public void ApplyComboOverrides(
        List<InstrumentDef> instruments,
        SongTables tables,
        string[] chipModels,
        bool filterAllowed,
        int multispeed = 1)
    {
        var emitter = new TableEmitter();
        foreach (int slotId in ComboSlotIds)
        {
            if (slotId < 1 || slotId > instruments.Count)
                continue;
            SidFontResolvedCell? resolved = _stack.ResolveComboSlot(slotId, multispeed);
            if (resolved is null)
                continue;
            SidFontTierSelection? sel = SelectExportableBestTier(
                resolved.Cell,
                availableVoices: 1,
                availableChips: chipModels,
                filterAllowed: filterAllowed,
                maxWtRows: 16);
            if (sel is null || sel.Tier.Layers.Count == 0)
                continue;

            SidFontLayer layer0 = sel.Tier.Layers[0];
            NativeSidGenome g = layer0.ResolveGenome();
            bool is6581 = DualSid.Is6581(layer0.Chip);
            NativeFilterSpec? pnf = filterAllowed ? layer0.ResolveFilter() : null;
            int? appendedId = GenomeTables.ExportGenomeAsInstrument(
                instruments, tables, emitter, in g,
                resolved.Entry.Name,
                baseProg: null,
                isPerc: false,
                perNoteFilter: pnf,
                is6581: is6581);
            if (appendedId is { } tmpId && tmpId == instruments.Count)
            {
                var exported = instruments[^1];
                instruments.RemoveAt(instruments.Count - 1);
                exported.Id = slotId;
                exported.IsAutotunedMelodic = false;
                exported.IsAutotunedPerc = false;
                exported.IsNonTransposable = true;
                exported.IsExplicitlyDryLayer = pnf is null || pnf.Value.FiltEnabled == 0;
                exported.PrimaryLayerVol = layer0.LayerVol;
                exported.SidFontEntryId = resolved.Entry.Id;
                exported.SidFontCellKey = $"{resolved.Cell.Register}/{resolved.Cell.Duration}/{resolved.Cell.VelocityBand}/{resolved.Cell.Articulation}";
                exported.SidFontTierKind = sel.Tier.Kind;
                instruments[slotId - 1] = exported;
            }
        }
    }

    internal static bool IsSameInstrumentKind(SidFontTier a, SidFontTier b)
    {
        if (Math.Max(1, a.Voices) != Math.Max(1, b.Voices))
            return false;
        if (!string.Equals(a.Kind, b.Kind, StringComparison.OrdinalIgnoreCase))
            return false;
        if (a.NeedsFilter != b.NeedsFilter)
            return false;
        return true;
    }

    private static bool IsTierWithinHeadroom(SidFontTier tier, int maxVoices, int maxVoicesPerChip)
    {
        int voices = Math.Max(1, tier.Voices);
        if (voices > maxVoices)
            return false;
        int tierChips = tier.Chips is { Count: > 0 } ? tier.Chips.Count : 1;
        return SidFontTierKinds.ComputeMaxVoicesPerChip(voices, tierChips) <= maxVoicesPerChip;
    }

    /// <summary>
    /// Solves per-phrase cell assignment for a single track via exact forward Viterbi DP over the
    /// track's observed cells, balancing cross-evaluated stay-loss against seam-aware switch cost.
    /// Switching instrument kinds (1V/2V/3V, dry vs. filtered) is permitted only across an audible
    /// rest (<see cref="PhraseCellObservation.PrecededByRest"/>) or when headroom forces a downgrade.
    /// </summary>
    internal static IReadOnlyList<(string CellKey, SidFontCell Cell, SidFontTier Tier)> SolveTrackPhraseViterbi(
        SidFontEntry entry,
        IReadOnlyList<PhraseCellObservation> phrases,
        double lambdaBudget,
        IReadOnlyList<(int MaxVoices, int MaxVoicesPerChip)>? phraseHeadrooms)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(phrases);

        if (phrases.Count == 0)
            return [];

        var byKey = new Dictionary<string, (string CellKey, SidFontCell Cell, Dictionary<SidFontTier, double> TierWeights)>(
            StringComparer.OrdinalIgnoreCase);
        for (int p = 0; p < phrases.Count; p++)
        {
            var obsList = phrases[p].Observations;
            for (int oi = 0; oi < obsList.Count; oi++)
            {
                var obs = obsList[oi];
                double w = Math.Max(0.0, obs.Weight);
                if (!byKey.TryGetValue(obs.CellKey, out var bucket))
                {
                    bucket = (obs.CellKey, obs.Cell, new Dictionary<SidFontTier, double>(ReferenceEqualityComparer.Instance));
                    byKey[obs.CellKey] = bucket;
                }
                bucket.TierWeights[obs.Tier] = bucket.TierWeights.GetValueOrDefault(obs.Tier, 0.0) + w;
            }
        }

        if (byKey.Count == 0)
            return [];

        var candidates = new List<(string CellKey, SidFontCell Cell, SidFontTier Tier)>(byKey.Count);
        foreach (var (_, bucket) in byKey)
        {
            SidFontTier repTier = bucket.TierWeights
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => float.IsFinite(kv.Key.Loss) ? kv.Key.Loss : float.MaxValue)
                .First().Key;
            candidates.Add((bucket.CellKey, bucket.Cell, repTier));
        }

        int pCount = phrases.Count;
        int kCount = candidates.Count;
        if (kCount == 1)
        {
            var single = candidates[0];
            var singleResult = new (string CellKey, SidFontCell Cell, SidFontTier Tier)[pCount];
            Array.Fill(singleResult, single);
            return singleResult;
        }

        var phraseWeights = new double[pCount];
        for (int p = 0; p < pCount; p++)
            phraseWeights[p] = Math.Max(0.0, phrases[p].TotalWeight);
        Array.Sort(phraseWeights);
        double medianPhraseWeight = phraseWeights[pCount / 2];
        double refPhraseWeight = Math.Max(1.0, medianPhraseWeight);

        var seamDist = new double[kCount, kCount];
        for (int i = 0; i < kCount; i++)
        {
            for (int j = i + 1; j < kCount; j++)
            {
                double d = FilterMaskAndCoherencePrimitives.ComputePatchSeamDistance(
                    candidates[i].Tier, candidates[j].Tier);
                seamDist[i, j] = d;
                seamDist[j, i] = d;
            }
        }

        double ComputeEmissionCost(int pIdx, int cIdx)
        {
            var phrase = phrases[pIdx];
            if (phrase.Observations.Count == 0)
                return 0.0;

            double denom = phrase.TotalWeight > 0.0 ? phrase.TotalWeight : 0.0;
            if (denom <= 0.0)
            {
                for (int oi = 0; oi < phrase.Observations.Count; oi++)
                    denom += Math.Max(0.0, phrase.Observations[oi].Weight);
            }
            if (denom <= 0.0)
                return 0.0;

            var cand = candidates[cIdx];
            double weightedAvgStayLoss = 0.0;
            for (int oi = 0; oi < phrase.Observations.Count; oi++)
            {
                var obs = phrase.Observations[oi];
                double w = Math.Max(0.0, obs.Weight);
                if (w <= 0.0)
                    continue;
                double stayLoss = FilterMaskAndCoherencePrimitives.ResolveCrossEvalStayLoss(
                    entry, cand.CellKey, cand.Tier, obs.CellKey, obs.Tier);
                if (phrase.ObservationDurationsSec is { } obsDurs && oi < obsDurs.Count && obsDurs[oi] > 0.0)
                {
                    stayLoss += FilterMaskAndCoherencePrimitives.ComputeSustainDropMismatchPenalty(
                        cand.Tier, obs.Tier, obsDurs[oi]);
                }
                weightedAvgStayLoss += (w / denom) * stayLoss;
            }

            double phraseWeightFactor = Math.Clamp(Math.Max(0.0, phrase.TotalWeight) / refPhraseWeight, 0.25, 2.5);
            return phraseWeightFactor * weightedAvgStayLoss;
        }

        double safeLambda = Math.Max(0.0, lambdaBudget);
        var dpPrev = new double[kCount];
        var dpCurr = new double[kCount];
        var backPtr = new int[pCount, kCount];

        bool IsCandidateAllowedInPhrase(int pIdx, int cIdx)
        {
            if (phraseHeadrooms is null || pIdx >= phraseHeadrooms.Count)
                return true;
            var (maxV, maxPerChip) = phraseHeadrooms[pIdx];
            return IsTierWithinHeadroom(candidates[cIdx].Tier, maxV, maxPerChip);
        }

        const double BlockedTransitionPenalty = 1e6;
        for (int ci = 0; ci < kCount; ci++)
        {
            dpPrev[ci] = ComputeEmissionCost(0, ci) + (IsCandidateAllowedInPhrase(0, ci) ? 0.0 : BlockedTransitionPenalty);
            backPtr[0, ci] = ci;
        }

        for (int p = 1; p < pCount; p++)
        {
            bool hasRest = phrases[p].PrecededByRest;
            double restDiscount = hasRest ? 0.35 : 1.0;
            for (int nextIdx = 0; nextIdx < kCount; nextIdx++)
            {
                bool nextAllowed = IsCandidateAllowedInPhrase(p, nextIdx);
                int bestPrev = nextIdx;
                double bestCost = dpPrev[nextIdx];

                for (int prevIdx = 0; prevIdx < kCount; prevIdx++)
                {
                    if (prevIdx == nextIdx)
                        continue;
                    bool isKindSwitch = !IsSameInstrumentKind(candidates[prevIdx].Tier, candidates[nextIdx].Tier);
                    // Block mid-phrase instrument-kind switches (1V/2V/3V, dry/filtered) when
                    // the previous tier is still playable in this phrase; allow freely after a rest.
                    if (!hasRest && isKindSwitch && IsCandidateAllowedInPhrase(p, prevIdx))
                        continue;
                    double switchCost = (safeLambda + 0.65 * seamDist[prevIdx, nextIdx]) * restDiscount;
                    double candCost = dpPrev[prevIdx] + switchCost;
                    if (candCost < bestCost - 1e-12)
                    {
                        bestCost = candCost;
                        bestPrev = prevIdx;
                    }
                }

                double headroomPenalty = nextAllowed ? 0.0 : BlockedTransitionPenalty;
                dpCurr[nextIdx] = bestCost + ComputeEmissionCost(p, nextIdx) + headroomPenalty;
                backPtr[p, nextIdx] = bestPrev;
            }
            (dpPrev, dpCurr) = (dpCurr, dpPrev);
        }

        int bestLast = 0;
        double bestTotal = dpPrev[0];
        for (int ci = 1; ci < kCount; ci++)
        {
            if (dpPrev[ci] < bestTotal - 1e-12)
            {
                bestTotal = dpPrev[ci];
                bestLast = ci;
            }
        }

        var chosen = new (string CellKey, SidFontCell Cell, SidFontTier Tier)[pCount];
        int cur = bestLast;
        for (int p = pCount - 1; p >= 0; p--)
        {
            chosen[p] = candidates[cur];
            cur = backPtr[p, cur];
        }
        return chosen;
    }

    public AutotuneResult AutotuneSongInstruments(AutotuneRequest request)
    {
        if (request.ActiveCleanEvents.Count == 0 && request.PercEvents.Count == 0)
            return new AutotuneResult();

        int numSids = Math.Clamp(request.NumSids, 1, 3);
        string[] chipModels = DualSid.ResolveSidModels(request.SidModel, numSids, request.SidModels);
        bool filterAllowed = !string.Equals(request.FilterRouting, "off", StringComparison.OrdinalIgnoreCase);
        int maxWtRows = request.MaxClustersOverride is <= 12 ? 4 : 16;

        var (sections, secMaxVoices, maxRow) = BuildSongSectionsAndVoiceBudgets(request, numSids);

        int ResolveSectionId(int row)
        {
            for (int si = 0; si < sections.Count; si++)
            {
                if (row >= sections[si].R0 && row < sections[si].R1)
                    return si;
            }
            return Math.Max(0, sections.Count - 1);
        }

        var instruments = request.Instruments;
        var tables = request.Tables;
        var emitter = new TableEmitter(tables);
        var lufsProfiles = new Dictionary<string, LoudnessProfileEntry>(StringComparer.Ordinal);
        var instMap = new Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int>();
        var eventInstMap = new Dictionary<int, int>();
        var percInstMap = new Dictionary<int, int>();
        var matchedEventIds = new HashSet<int>();
        var matchedPercNotes = new HashSet<int>();
        var exportedTierCache = new Dictionary<(string EntryId, SidFontCell Cell, SidFontTier Tier, string KeytrackKey), int>();
        var groupPrimaryByEntry = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var tierKindsUsed = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        bool canMeasureNativeLufs = NativeDsp.IsAvailable();

        static bool TierHasFilterKeytrack(SidFontTier tier) =>
            tier.Layers.Any(l => l.Filter is { Enabled: not 0 } f && GenomeTables.FilterKeytrackFactor(f.Res) > 0.0f);

        string ResolveEffectiveKeytrackKey(SidFontTier tier, int midiPitch)
        {
            if (!TierHasFilterKeytrack(tier))
                return "";
            if (!canMeasureNativeLufs)
                return midiPitch.ToString(System.Globalization.CultureInfo.InvariantCulture);

            // Key by physical 0.35-octave reSID-fp cutoff equivalence bins (matching
            // FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible) so adjacent
            // keytracked MIDI pitches within the same perceptual filter band share one slot.
            static int CutoffOctaveBin(byte cutoffByte, bool is6581)
            {
                double hz = Math.Max(1.0, FilterMaskAndCoherencePrimitives.CutoffByteToHzExact(cutoffByte, is6581));
                return (int)Math.Floor(Math.Log2(hz) / 0.35);
            }

            var parts = new List<string>(tier.Layers.Count);
            foreach (var layer in tier.Layers)
            {
                if (layer.Filter is not { Enabled: not 0 } f || GenomeTables.FilterKeytrackFactor(f.Res) <= 0.0f)
                {
                    parts.Add("-");
                    continue;
                }
                bool is6581 = DualSid.Is6581(layer.Chip);
                byte cutFloor = is6581 ? (byte)0x34 : (byte)0x04;
                if (f.FtRows is { Count: > 0 })
                {
                    int len = Math.Clamp(f.FtRows.Count, 1, 16);
                    var rawParts = new List<string>(len + 1);
                    for (int i = 0; i < len; i++)
                    {
                        byte l = f.FtRows[i].Wave;
                        byte r = f.FtRows[i].Note;
                        if (l == 0x00)
                        {
                            if (midiPitch != 60)
                                r = GenomeTables.ApplyFilterKeytrack(Math.Clamp(r, cutFloor, (byte)0xFF), midiPitch, f.Res, is6581);
                            rawParts.Add($"00:b{CutoffOctaveBin(r, is6581)}");
                        }
                        else
                        {
                            rawParts.Add($"{l:X2}{r:X2}");
                        }
                    }
                    rawParts.Add(f.FtLoop?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "n");
                    parts.Add("r" + string.Join(",", rawParts));
                    continue;
                }

                byte effCut = Math.Clamp(
                    GenomeTables.ApplyFilterKeytrack(Math.Clamp(f.Cutoff, cutFloor, (byte)0xFF), midiPitch, f.Res, is6581),
                    cutFloor,
                    (byte)0xFF);
                int cutBin = CutoffOctaveBin(effCut, is6581);
                if (f.Stage2Delay > 0)
                {
                    byte effS2 = Math.Clamp(
                        GenomeTables.ApplyFilterKeytrack(Math.Clamp(f.Stage2Cutoff, cutFloor, (byte)0xFF), midiPitch, f.Res, is6581),
                        cutFloor,
                        (byte)0xFF);
                    parts.Add($"s2:b{cutBin}:b{CutoffOctaveBin(effS2, is6581)}");
                }
                else if (f.EnvTicks > 0 && f.EnvStep != 0)
                {
                    byte effEnv = GenomeTables.ApplyFilterKeytrack(
                        Math.Clamp(f.EnvStart, cutFloor, (byte)0xFF),
                        midiPitch,
                        f.Res,
                        is6581);
                    parts.Add($"e:b{cutBin}:b{CutoffOctaveBin(effEnv, is6581)}");
                }
                else
                {
                    parts.Add($"b{cutBin}");
                }
            }
            return string.Join("|", parts);
        }

        int? ExportLayerWithPitch(
            SidFontLayer layer,
            string instrumentName,
            int? baseProg,
            bool isPerc,
            int midiPitch)
        {
            NativeFilterSpec filter = layer.ResolveFilter();
            if (filter.FiltEnabled != 0 && GenomeTables.FilterKeytrackFactor(filter.FiltRes) > 0.0f && midiPitch != 60)
            {
                NativeSidGenome genome = layer.ResolveGenome();
                if ((filter.FiltVoiceMask & 0x07) == 0)
                    filter = filter with { FiltVoiceMask = 0x01 };
                bool is6581 = DualSid.Is6581(layer.Chip);
                string safeName = string.IsNullOrWhiteSpace(instrumentName) ? "SidFont Inst" : instrumentName.Trim();
                return GenomeTables.ExportGenomeAsInstrument(
                    instruments,
                    tables,
                    emitter,
                    in genome,
                    safeName,
                    baseProg: baseProg,
                    isPerc: isPerc,
                    perNoteFilter: filter,
                    is6581: is6581,
                    midiPitch: midiPitch);
            }

            return SidFontInsCodec.ExportLayerAsInstrument(
                layer, instrumentName, instruments, tables, emitter, baseProg: baseProg, isPerc: isPerc);
        }

        int? ExportResolvedTier(SidFontResolvedCell resolved, SidFontTierSelection selection, string labelTag, int midiPitch)
        {
            int ktPitch = TierHasFilterKeytrack(selection.Tier) ? midiPitch : 60;
            string ktKey = ResolveEffectiveKeytrackKey(selection.Tier, ktPitch);
            var cacheKey = (resolved.Entry.Id, resolved.Cell, selection.Tier, ktKey);
            if (exportedTierCache.TryGetValue(cacheKey, out int cachedId))
                return cachedId;

            if (selection.Tier.Layers.Count == 0)
                return null;

            bool isPerc = resolved.Entry.GmPercNote.HasValue;
            int? baseProg = isPerc ? null : resolved.Entry.GmProgram;
            string prefix = isPerc ? "SF Dr" : "SF";
            string shortTitle = string.IsNullOrWhiteSpace(resolved.Entry.Name)
                ? labelTag
                : resolved.Entry.Name.Trim();
            string primaryName = $"{prefix} {shortTitle}";

            SidFontLayer layer0 = selection.Tier.Layers[0];
            int? primaryIdOpt = ExportLayerWithPitch(
                layer0, primaryName, baseProg: baseProg, isPerc: isPerc, midiPitch: ktPitch);
            if (primaryIdOpt is not { } primaryId)
                return null;

            tierKindsUsed.Add(selection.Tier.Kind);
            if (!groupPrimaryByEntry.TryGetValue(resolved.Entry.Id, out int groupPrimaryId))
            {
                groupPrimaryId = primaryId;
                groupPrimaryByEntry[resolved.Entry.Id] = primaryId;
            }
            var (minP, maxP) = InstrumentVariantRule.RegisterBounds(resolved.Cell.Register);
            var (minV, maxV) = InstrumentVariantRule.VelocityBounds(resolved.Cell.VelocityBand);
            var (minD, maxD) = InstrumentVariantRule.DurationBounds(resolved.Cell.Duration);
            var cellRule = new InstrumentVariantRule
            {
                GroupId = groupPrimaryId,
                GroupName = shortTitle,
                MinPitch = minP,
                MaxPitch = maxP,
                MinVelocity = minV,
                MaxVelocity = maxV,
                MinDurationSec = minD,
                MaxDurationSec = maxD,
                Articulation = resolved.Cell.Articulation is "legato" or "retrigger" ? resolved.Cell.Articulation : "any",
            };

            string cellKey = $"{resolved.Cell.Register}/{resolved.Cell.Duration}/{resolved.Cell.VelocityBand}/{resolved.Cell.Articulation}";
            InstrumentDef primaryInst = instruments[primaryId - 1];
            primaryInst.PrimaryLayerVol = layer0.LayerVol;
            primaryInst.SidFontEntryId = resolved.Entry.Id;
            primaryInst.SidFontCellKey = cellKey;
            primaryInst.SidFontTierKind = selection.Tier.Kind;
            primaryInst.AutoVariantRule = cellRule;
            float? loudnessDb = selection.Tier.LoudnessDb ?? resolved.Cell.LoudnessDb;
            LoudnessProfileEntry primaryLufs = ComputeLayerLufsProfile(layer0, request.Multispeed, loudnessDb, canMeasureNativeLufs);
            primaryInst.LufsProfile = primaryLufs;
            lufsProfiles[primaryId.ToString()] = primaryLufs;

            if (selection.Tier.Layers.Count > 1 && request.Layering)
            {
                bool isCrossSid = string.Equals(selection.Tier.Kind, SidFontTierKinds.CrossSid2v, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(selection.Tier.Kind, SidFontTierKinds.CrossSid3v, StringComparison.OrdinalIgnoreCase)
                    || selection.Tier.Chips.Count > 1;
                var extraSpecs = new List<ExtraVoiceLayerSpec>(selection.Tier.Layers.Count - 1);

                for (int li = 1; li < selection.Tier.Layers.Count; li++)
                {
                    SidFontLayer subLayer = selection.Tier.Layers[li];
                    string subName = $"SL{li} {shortTitle}";
                    int? subIdOpt = ExportLayerWithPitch(
                        subLayer, subName, baseProg: baseProg, isPerc: isPerc, midiPitch: ktPitch);
                    if (subIdOpt is not { } subId)
                        continue;

                    LoudnessProfileEntry subLufs = ComputeLayerLufsProfile(subLayer, request.Multispeed, loudnessDb, canMeasureNativeLufs);
                    InstrumentDef subInst = instruments[subId - 1];
                    subInst.PrimaryLayerVol = subLayer.LayerVol;
                    subInst.LufsProfile = subLufs;
                    subInst.AutoVariantRule = cellRule;
                    subInst.SidFontEntryId = resolved.Entry.Id;
                    subInst.SidFontCellKey = cellKey;
                    subInst.SidFontTierKind = selection.Tier.Kind;
                    lufsProfiles[subId.ToString()] = subLufs;

                    extraSpecs.Add(new ExtraVoiceLayerSpec(
                        InstId: subId,
                        CrossChip: isCrossSid,
                        TargetChipOffset: li,
                        DetuneCents: subLayer.DetuneCents,
                        LayerVol: subLayer.LayerVol));
                }

                if (extraSpecs.Count > 0)
                {
                    primaryInst.ExtraLayers = extraSpecs;
                    if (isPerc)
                        primaryInst.DrumLayerInstId = extraSpecs[0].InstId;
                    else
                        primaryInst.DualLayerInstId = extraSpecs[0].InstId;
                }
            }

            exportedTierCache[cacheKey] = primaryId;
            return primaryId;
        }

        var exportedMetaByInstId = new Dictionary<int, (SidFontResolvedCell Resolved, SidFontTier Tier, string FallbackLabel, int Pitch, int UsageCount)>();
        var exportedPercMetaByInstId = new Dictionary<int, (SidFontResolvedCell Resolved, SidFontTier Tier, string FallbackLabel, int UsageCount)>();

        // 1. Melodic resolution via per-track Phrase-Viterbi coherence
        if (request.ActiveCleanEvents.Count > 0)
        {
            HashSet<int> legatoIds = DetectLegatoEventIds(request.ActiveCleanEvents, request.SecPerRow);

            var eventQueries = new List<MelodicEventQuery>(request.ActiveCleanEvents.Count);
            var comboEntryIdCache = new Dictionary<string, string?>(StringComparer.Ordinal);

            SidFontResolvedCell? ResolveMelodicCellForPitch(
                int pitch,
                TrackOverride? trkOv,
                int prog,
                IReadOnlyCollection<int> progs,
                string dur,
                string vel,
                string art,
                out string reg,
                out bool isSilentProbe)
            {
                reg = ClassifyRegister(pitch);
                isSilentProbe = false;
                SidFontResolvedCell? resolved = null;
                if (!string.IsNullOrWhiteSpace(trkOv?.SidFontEntryId))
                {
                    var lu = _stack.LookupEntryCell(trkOv.SidFontEntryId!, reg, dur, vel, art, request.Multispeed);
                    if (lu.IsSilentProbe)
                    {
                        isSilentProbe = true;
                        return null;
                    }
                    resolved = lu.Resolved;
                }
                else
                {
                    if (progs.Count >= 2)
                    {
                        string comboKey = string.Join(",", progs.OrderBy(p => p));
                        if (!comboEntryIdCache.TryGetValue(comboKey, out string? comboId))
                        {
                            comboId = _stack.ResolveComboPrograms(progs, request.Multispeed)?.Id;
                            comboEntryIdCache[comboKey] = comboId;
                        }
                        if (!string.IsNullOrEmpty(comboId))
                        {
                            var comboLu = _stack.LookupEntryCell(comboId, reg, dur, vel, art, request.Multispeed);
                            if (comboLu.IsSilentProbe)
                            {
                                isSilentProbe = true;
                                return null;
                            }
                            resolved = comboLu.Resolved;
                        }
                    }
                    if (resolved is null)
                    {
                        var gmLu = _stack.LookupGmProgram(prog, reg, dur, vel, art, request.Multispeed);
                        if (gmLu.IsSilentProbe)
                        {
                            isSilentProbe = true;
                            return null;
                        }
                        resolved = gmLu.Resolved;
                    }
                }

                if (resolved?.Entry.RegisterAnchors is { Length: 3 } anchors)
                {
                    string anchoredReg = ClassifyRegister(pitch, anchors);
                    if (!string.Equals(anchoredReg, reg, StringComparison.Ordinal))
                    {
                        reg = anchoredReg;
                        var anchorLu = SidFontStack.LookupCellStatic(resolved.Entry, anchoredReg, dur, vel, art);
                        if (anchorLu.IsSilentProbe)
                        {
                            isSilentProbe = true;
                            return null;
                        }
                        if (anchorLu.Cell is not null)
                            resolved = resolved with { Cell = anchorLu.Cell, IsExactMatch = anchorLu.IsExactMatch, ResolvedAlias = anchorLu.ResolvedAlias };
                    }
                }
                return resolved;
            }

            foreach (QuantizedEvent ev in request.ActiveCleanEvents)
            {
                string pk = SidFontPostOptimizer.BuildProgKey(ev);
                int prog = ev.Prog;
                double gateSec = Math.Max(1, ev.R1 - ev.R0) * request.SecPerRow;
                string dur = ClassifyDuration(gateSec);
                string vel = ClassifyVelocity(ev.Vel, ev.Dyn);
                string art = legatoIds.Contains(ev.Id) ? "legato" : "retrigger";

                _trackOverrides.TryGetValue(ev.Trk, out var trkOv);
                SidFontResolvedCell? resolved = ResolveMelodicCellForPitch(
                    ev.Pitch, trkOv, prog, ev.Progs, dur, vel, art, out _, out bool isSilentProbe);
                if (isSilentProbe)
                {
                    matchedEventIds.Add(ev.Id);
                    continue;
                }
                int evSec = ResolveSectionId(ev.R0);
                int evMaxVoices = secMaxVoices[Math.Clamp(evSec, 0, secMaxVoices.Length - 1)];
                int? evMaxPerChip = Math.Min(3, evMaxVoices);
                SidFontTierSelection? sel = resolved is not null
                    ? SelectExportableBestTier(resolved.Cell, evMaxVoices, chipModels, filterAllowed, maxWtRows, trkOv?.SidFontTierKind, evMaxPerChip)
                    : null;

                eventQueries.Add(new MelodicEventQuery(ev, pk, prog, resolved, sel));
            }

            var songPhrases = MixOptimization.PhraseSegmenter.SegmentPhrases(
                request.ActiveCleanEvents,
                maxRow,
                request.BarRows,
                request.SecPerRow,
                sf2Path: null,
                percEvents: request.PercEvents);

            int ResolvePhraseIndex(QuantizedEvent ev)
            {
                if (songPhrases.Count == 0)
                    return 0;
                for (int pi = 0; pi < songPhrases.Count; pi++)
                {
                    if (ev.R0 >= songPhrases[pi].StartRow && ev.R0 < songPhrases[pi].EndRow)
                        return pi;
                }
                for (int pi = 0; pi < songPhrases.Count; pi++)
                {
                    if (ev.R0 < songPhrases[pi].EndRow && ev.R1 > songPhrases[pi].StartRow)
                        return pi;
                }
                int bestIdx = 0;
                int bestDist = int.MaxValue;
                for (int pi = 0; pi < songPhrases.Count; pi++)
                {
                    int dist = ev.R0 < songPhrases[pi].StartRow
                        ? songPhrases[pi].StartRow - ev.R0
                        : ev.R0 - songPhrases[pi].EndRow;
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestIdx = pi;
                    }
                }
                return bestIdx;
            }

            static int ComputeMedianPitch(IReadOnlyList<MelodicEventQuery> items)
            {
                var pitches = new int[items.Count];
                for (int i = 0; i < items.Count; i++)
                    pitches[i] = items[i].Ev.Pitch;
                Array.Sort(pitches);
                return pitches[pitches.Length / 2];
            }

            var trackGroups = new List<TrackPhraseGroup>();
            foreach (var trkGrp in eventQueries
                .Where(q => q.Resolved is not null && q.Selection is not null)
                // Group by (Track, EntryId) rather than ProgKey so unison-merged events carrying extra
                // co-sounding Progs (e.g. "48,87" alongside "87" resolving to the same gm:087 entry)
                // stay unified inside one SolveTrackPhraseViterbi sequence instead of flipping timbres.
                .GroupBy(q => (q.Ev.Trk, EntryId: q.Resolved!.Entry.Id)))
            {
                var itemsByPhrase = new SortedDictionary<int, List<MelodicEventQuery>>();
                SidFontEntry? grpEntry = null;
                foreach (var item in trkGrp)
                {
                    grpEntry ??= item.Resolved!.Entry;
                    int pIdx = ResolvePhraseIndex(item.Ev);
                    if (!itemsByPhrase.TryGetValue(pIdx, out var pList))
                    {
                        pList = [];
                        itemsByPhrase[pIdx] = pList;
                    }
                    pList.Add(item);
                }

                if (grpEntry is null || itemsByPhrase.Count == 0)
                    continue;

                var phraseItemsList = new List<List<MelodicEventQuery>>(itemsByPhrase.Count);
                var phraseObsList = new List<PhraseCellObservation>(itemsByPhrase.Count);
                int prevActivePhraseIdx = -1;
                foreach (var (pIdx, pItems) in itemsByPhrase)
                {
                    bool baseRest = pIdx < songPhrases.Count && songPhrases[pIdx].PrecededByRest;
                    bool phrasePrecededByRest = prevActivePhraseIdx < 0
                        ? baseRest
                        : (baseRest || pIdx > prevActivePhraseIdx + 1);
                    prevActivePhraseIdx = pIdx;

                    // Split contiguous runs that change cell duration class (short/long/sustained)
                    // within the same phrase into sub-buckets with PrecededByRest = false so
                    // instrument kinds (1V/2V/3V, dry/filtered) stay locked while incompatible ADSR
                    // sustain envelopes can adapt continuously via ComputeSustainDropMismatchPenalty.
                    pItems.Sort((a, b) =>
                    {
                        int cmp = a.Ev.R0.CompareTo(b.Ev.R0);
                        return cmp != 0 ? cmp : a.Ev.Id.CompareTo(b.Ev.Id);
                    });

                    int runStart = 0;
                    bool isFirstRunInPhrase = true;
                    while (runStart < pItems.Count)
                    {
                        string runDur = pItems[runStart].Resolved!.Cell.Duration;
                        int runEnd = runStart + 1;
                        while (runEnd < pItems.Count
                            && string.Equals(pItems[runEnd].Resolved!.Cell.Duration, runDur, StringComparison.OrdinalIgnoreCase))
                        {
                            runEnd++;
                        }

                        int count = runEnd - runStart;
                        var subItems = new List<MelodicEventQuery>(count);
                        var obsList = new List<(string CellKey, SidFontCell Cell, SidFontTier Tier, double Weight)>(count);
                        var obsDurs = new List<double>(count);
                        double totalWeight = 0.0;
                        for (int i = runStart; i < runEnd; i++)
                        {
                            var it = pItems[i];
                            subItems.Add(it);
                            SidFontCell cell = it.Resolved!.Cell;
                            string cellKey = SidFontCellKey.Format(cell.Register, cell.Duration, cell.VelocityBand, cell.Articulation);
                            double weight = Math.Max(1.0, it.Ev.R1 - it.Ev.R0);
                            obsList.Add((cellKey, cell, it.Selection!.Tier, weight));
                            obsDurs.Add(Math.Max(1, it.Ev.R1 - it.Ev.R0) * request.SecPerRow);
                            totalWeight += weight;
                        }

                        phraseItemsList.Add(subItems);
                        phraseObsList.Add(new PhraseCellObservation(
                            obsList,
                            isFirstRunInPhrase && phrasePrecededByRest,
                            totalWeight,
                            obsDurs));
                        isFirstRunInPhrase = false;
                        runStart = runEnd;
                    }
                }

                _trackOverrides.TryGetValue(trkGrp.Key.Trk, out var trkOv);
                trackGroups.Add(new TrackPhraseGroup(
                    grpEntry,
                    trkOv,
                    phraseObsList,
                    phraseItemsList));
            }

            if (trackGroups.Count > 0)
            {
                IReadOnlyList<(string CellKey, SidFontCell Cell, SidFontTier Tier)>[] SolveAllGroups(double lambda)
                {
                    var results = new IReadOnlyList<(string CellKey, SidFontCell Cell, SidFontTier Tier)>[trackGroups.Count];
                    for (int gi = 0; gi < trackGroups.Count; gi++)
                    {
                        var grp = trackGroups[gi];
                        var headrooms = new (int MaxVoices, int MaxVoicesPerChip)[grp.PhraseItems.Count];
                        for (int bi = 0; bi < grp.PhraseItems.Count; bi++)
                        {
                            int minV = int.MaxValue;
                            foreach (var it in grp.PhraseItems[bi])
                            {
                                int sec = ResolveSectionId(it.Ev.R0);
                                int mv = secMaxVoices[Math.Clamp(sec, 0, secMaxVoices.Length - 1)];
                                if (mv < minV) minV = mv;
                            }
                            int effMinV = minV == int.MaxValue ? 1 : minV;
                            headrooms[bi] = (effMinV, Math.Min(3, effMinV));
                        }
                        results[gi] = SolveTrackPhraseViterbi(grp.Entry, grp.PhraseObservations, lambda, headrooms);
                    }
                    return results;
                }

                var phraseDowngradeCache = new Dictionary<(TrackPhraseGroup Group, SidFontCell Cell, SidFontTier Tier, int MaxV, int MaxPerChip), (SidFontCell Cell, SidFontTier Tier)>();

                (SidFontCell Cell, SidFontTier Tier) ResolvePhraseHeadroomTier(
                    TrackPhraseGroup grp,
                    SidFontCell chosenCell,
                    SidFontTier chosenTier,
                    int minMaxVoices,
                    int minMaxPerChip)
                {
                    if (IsTierWithinHeadroom(chosenTier, minMaxVoices, minMaxPerChip))
                        return (chosenCell, chosenTier);

                    var cacheKey = (grp, chosenCell, chosenTier, minMaxVoices, minMaxPerChip);
                    if (phraseDowngradeCache.TryGetValue(cacheKey, out var cached))
                        return cached;

                    // Prefer a compatible tier inside the exact same cell first.
                    var sameCellSel = SelectExportableBestTier(
                        chosenCell, minMaxVoices, chipModels, filterAllowed, maxWtRows, grp.TrackOverride?.SidFontTierKind, minMaxPerChip);
                    if (sameCellSel is not null)
                    {
                        var res = (chosenCell, sameCellSel.Tier);
                        phraseDowngradeCache[cacheKey] = res;
                        return res;
                    }

                    // Otherwise pick the single phrase-wide playable tier minimizing timbre seam distance.
                    SidFontCell bestCell = chosenCell;
                    SidFontTier bestTier = chosenTier;
                    double bestDist = double.PositiveInfinity;
                    foreach (var candCell in grp.Entry.Cells)
                    {
                        var candSel = SelectExportableBestTier(
                            candCell, minMaxVoices, chipModels, filterAllowed, maxWtRows, grp.TrackOverride?.SidFontTierKind, minMaxPerChip);
                        if (candSel is null)
                            continue;
                        double d = FilterMaskAndCoherencePrimitives.ComputePatchSeamDistance(chosenTier, candSel.Tier);
                        if (d < bestDist - 1e-9 || (Math.Abs(d - bestDist) <= 1e-9 && candSel.Tier.Loss < bestTier.Loss))
                        {
                            bestDist = d;
                            bestCell = candCell;
                            bestTier = candSel.Tier;
                        }
                    }

                    var chosen = (bestCell, bestTier);
                    phraseDowngradeCache[cacheKey] = chosen;
                    return chosen;
                }

                (SidFontCell Cell, SidFontTier Tier) ResolveEffectiveCellAndTier(
                    TrackPhraseGroup grp,
                    MelodicEventQuery item,
                    SidFontCell chosenCell,
                    SidFontTier chosenTier)
                {
                    int evSec = ResolveSectionId(item.Ev.R0);
                    int evMaxVoices = secMaxVoices[Math.Clamp(evSec, 0, secMaxVoices.Length - 1)];
                    int evMaxPerChip = Math.Min(3, evMaxVoices);
                    var resolved = ResolvePhraseHeadroomTier(grp, chosenCell, chosenTier, evMaxVoices, evMaxPerChip);
                    if (!IsTierWithinHeadroom(resolved.Tier, evMaxVoices, evMaxPerChip)
                        && item.Resolved is { } rawResolved && item.Selection is { } rawSel
                        && IsTierWithinHeadroom(rawSel.Tier, evMaxVoices, evMaxPerChip))
                    {
                        return (rawResolved.Cell, rawSel.Tier);
                    }
                    return resolved;
                }

                Dictionary<(int GroupIdx, string CellKey), int> BuildCellMedianPitches(
                    IReadOnlyList<(string CellKey, SidFontCell Cell, SidFontTier Tier)>[] solutions)
                {
                    var pitchesByGroupCell = new Dictionary<(int GroupIdx, string CellKey), List<int>>();
                    for (int gi = 0; gi < trackGroups.Count; gi++)
                    {
                        var grp = trackGroups[gi];
                        var sol = solutions[gi];
                        for (int bi = 0; bi < grp.PhraseItems.Count; bi++)
                        {
                            string ck = sol[bi].CellKey;
                            var k = (gi, ck);
                            if (!pitchesByGroupCell.TryGetValue(k, out var list))
                            {
                                list = [];
                                pitchesByGroupCell[k] = list;
                            }
                            foreach (var it in grp.PhraseItems[bi])
                                list.Add(it.Ev.Pitch);
                        }
                    }

                    var medians = new Dictionary<(int GroupIdx, string CellKey), int>(pitchesByGroupCell.Count);
                    foreach (var (k, list) in pitchesByGroupCell)
                    {
                        list.Sort();
                        medians[k] = list[list.Count / 2];
                    }
                    return medians;
                }

                (int TotalSlots, bool AnyMultiCell) EvaluateSlotBudget(
                    IReadOnlyList<(string CellKey, SidFontCell Cell, SidFontTier Tier)>[] solutions,
                    int keytrackMode)
                {
                    var slotKeys = new HashSet<(string EntryId, SidFontCell Cell, SidFontTier Tier, string KtKey)>();
                    int totalSlots = 0;
                    bool anyMultiCell = false;
                    var cellMedians = keytrackMode == 2 ? BuildCellMedianPitches(solutions) : null;

                    for (int gi = 0; gi < trackGroups.Count; gi++)
                    {
                        var grp = trackGroups[gi];
                        var sol = solutions[gi];
                        var grpCells = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                        for (int bi = 0; bi < grp.PhraseItems.Count; bi++)
                        {
                            var (cellKey, chosenCell, chosenTier) = sol[bi];
                            var pItems = grp.PhraseItems[bi];
                            int phraseMedianPitch = keytrackMode == 1 ? ComputeMedianPitch(pItems) : 60;

                            for (int ii = 0; ii < pItems.Count; ii++)
                            {
                                var item = pItems[ii];
                                var (effCell, effTier) = ResolveEffectiveCellAndTier(grp, item, chosenCell, chosenTier);
                                string effCellKey = SidFontCellKey.Format(effCell.Register, effCell.Duration, effCell.VelocityBand, effCell.Articulation);
                                grpCells.Add(effCellKey);
                                int ktPitch = 60;
                                if (TierHasFilterKeytrack(effTier))
                                {
                                    ktPitch = keytrackMode switch
                                    {
                                        1 => phraseMedianPitch,
                                        2 => cellMedians!.TryGetValue((gi, effCellKey), out int cm) ? cm : cellMedians[(gi, cellKey)],
                                        _ => item.Ev.Pitch,
                                    };
                                }

                                var sk = (grp.Entry.Id, effCell, effTier, ResolveEffectiveKeytrackKey(effTier, ktPitch));
                                if (slotKeys.Add(sk))
                                    totalSlots += request.Layering ? Math.Max(1, effTier.Layers.Count) : 1;
                            }
                        }

                        if (grpCells.Count > 1)
                            anyMultiCell = true;
                    }

                    return (totalSlots, anyMultiCell);
                }

                double lambdaBudget = 0.14 + 0.04 * Math.Max(0, trackGroups.Count - 3);
                var bestSolutions = SolveAllGroups(lambdaBudget);
                var (bestSlots, anyMultiCell) = EvaluateSlotBudget(bestSolutions, keytrackMode: 0);

                for (int step = 0; step < 8 && bestSlots > MaxFineGrainedExportBudget && anyMultiCell; step++)
                {
                    lambdaBudget = lambdaBudget * 1.85 + 0.12;
                    var candSolutions = SolveAllGroups(lambdaBudget);
                    var (candSlots, candMultiCell) = EvaluateSlotBudget(candSolutions, keytrackMode: 0);
                    if (candSlots < bestSlots)
                    {
                        bestSlots = candSlots;
                        bestSolutions = candSolutions;
                    }
                    anyMultiCell = candMultiCell;
                }

                int keytrackMode = 0;
                if (bestSlots > MaxFineGrainedExportBudget)
                {
                    var (phraseKtSlots, _) = EvaluateSlotBudget(bestSolutions, keytrackMode: 1);
                    if (phraseKtSlots < bestSlots)
                    {
                        bestSlots = phraseKtSlots;
                        keytrackMode = 1;
                    }
                }
                if (bestSlots > MaxFineGrainedExportBudget)
                {
                    var (cellKtSlots, _) = EvaluateSlotBudget(bestSolutions, keytrackMode: 2);
                    if (cellKtSlots < bestSlots)
                    {
                        bestSlots = cellKtSlots;
                        keytrackMode = 2;
                    }
                }

                var finalCellMedians = keytrackMode == 2 ? BuildCellMedianPitches(bestSolutions) : null;

                // Post-Viterbi zero-slot-bloat register rescue: after the Lagrangian slot budget
                // has chosen the song's exact set of (EntryId, Cell, Tier[, KtKey]) instruments,
                // redirect cross-register smoothed notes onto the best-matching already-exported
                // slot of the SAME instrument (zero new slots, zero budget bypass) whenever
                // CrossEvalMatrix confirms degradation exceeding ComputePatchSeamDistance.
                var selectedSlotsByEntry = new Dictionary<string, List<(SidFontCell Cell, SidFontTier Tier)>>(StringComparer.Ordinal);
                var selectedSlotTuples = new HashSet<(string EntryId, SidFontCell Cell, SidFontTier Tier)>();
                var selectedKtSlotKeys = new HashSet<(string EntryId, SidFontCell Cell, SidFontTier Tier, string KtKey)>();
                for (int gi = 0; gi < trackGroups.Count; gi++)
                {
                    var grp = trackGroups[gi];
                    var sol = bestSolutions[gi];
                    for (int bi = 0; bi < grp.PhraseItems.Count; bi++)
                    {
                        var (cellKey, chosenCell, chosenTier) = sol[bi];
                        var pItems = grp.PhraseItems[bi];
                        int phraseMedianPitch = keytrackMode == 1 ? ComputeMedianPitch(pItems) : 60;
                        for (int ii = 0; ii < pItems.Count; ii++)
                        {
                            var item = pItems[ii];
                            var (effCell, effTier) = ResolveEffectiveCellAndTier(grp, item, chosenCell, chosenTier);
                            if (selectedSlotTuples.Add((grp.Entry.Id, effCell, effTier)))
                            {
                                if (!selectedSlotsByEntry.TryGetValue(grp.Entry.Id, out var list))
                                {
                                    list = [];
                                    selectedSlotsByEntry[grp.Entry.Id] = list;
                                }
                                list.Add((effCell, effTier));
                            }
                            if (TierHasFilterKeytrack(effTier))
                            {
                                int ktPitch = keytrackMode switch
                                {
                                    1 => phraseMedianPitch,
                                    2 => finalCellMedians!.TryGetValue((gi, SidFontCellKey.Format(effCell.Register, effCell.Duration, effCell.VelocityBand, effCell.Articulation)), out int fcm)
                                        ? fcm
                                        : finalCellMedians[(gi, cellKey)],
                                    _ => item.Ev.Pitch,
                                };
                                selectedKtSlotKeys.Add((grp.Entry.Id, effCell, effTier, ResolveEffectiveKeytrackKey(effTier, ktPitch)));
                            }
                        }
                    }
                }

                var rawRegisterOverrides = new Dictionary<int, (SidFontCell Cell, SidFontTier Tier)>();
                for (int gi = 0; gi < trackGroups.Count; gi++)
                {
                    var grp = trackGroups[gi];
                    if (!selectedSlotsByEntry.TryGetValue(grp.Entry.Id, out var entrySlots) || entrySlots.Count < 2)
                        continue;
                    // Count simultaneous chord rows across the ENTIRE track group (before duration
                    // sub-bucket splitting) so mixed-duration chord notes sharing R0 are never split
                    // onto different instrument kinds.
                    var rowCounts = new Dictionary<int, int>();
                    for (int biAll = 0; biAll < grp.PhraseItems.Count; biAll++)
                    {
                        var allItems = grp.PhraseItems[biAll];
                        for (int ri = 0; ri < allItems.Count; ri++)
                            rowCounts[allItems[ri].Ev.R0] = rowCounts.GetValueOrDefault(allItems[ri].Ev.R0) + 1;
                    }
                    var sol = bestSolutions[gi];
                    for (int bi = 0; bi < grp.PhraseItems.Count; bi++)
                    {
                        var (cellKey, chosenCell, chosenTier) = sol[bi];
                        var pItems = grp.PhraseItems[bi];
                        int phraseMedianPitch = keytrackMode == 1 ? ComputeMedianPitch(pItems) : 60;
                        for (int ii = 0; ii < pItems.Count; ii++)
                        {
                            var item = pItems[ii];
                            if (rowCounts.GetValueOrDefault(item.Ev.R0) > 1)
                                continue;
                            if (item.Resolved is not { } rawResolved || item.Selection is not { } rawSel)
                                continue;
                            var (effCell, effTier) = ResolveEffectiveCellAndTier(grp, item, chosenCell, chosenTier);
                            int evSec = ResolveSectionId(item.Ev.R0);
                            int evMaxVoices = secMaxVoices[Math.Clamp(evSec, 0, secMaxVoices.Length - 1)];
                            int evMaxPerChip = Math.Min(3, evMaxVoices);
                            var eligibleSlots = entrySlots.Where(s =>
                            {
                                if (!IsSameInstrumentKind(effTier, s.Tier))
                                    return false;
                                if (!IsTierWithinHeadroom(s.Tier, evMaxVoices, evMaxPerChip))
                                    return false;
                                if (!TierHasFilterKeytrack(s.Tier))
                                    return true;
                                int candKtPitch = keytrackMode switch
                                {
                                    1 => phraseMedianPitch,
                                    2 => finalCellMedians!.TryGetValue((gi, SidFontCellKey.Format(s.Cell.Register, s.Cell.Duration, s.Cell.VelocityBand, s.Cell.Articulation)), out int fcm)
                                        ? fcm
                                        : finalCellMedians[(gi, cellKey)],
                                    _ => item.Ev.Pitch,
                                };
                                return selectedKtSlotKeys.Contains((grp.Entry.Id, s.Cell, s.Tier, ResolveEffectiveKeytrackKey(s.Tier, candKtPitch)));
                            });
                            if (FilterMaskAndCoherencePrimitives.TryPickBetterExistingRegisterSlot(
                                    grp.Entry, effCell, effTier, rawResolved.Cell, rawSel.Tier,
                                    eligibleSlots, out var bestCell, out var bestTier))
                            {
                                rawRegisterOverrides[item.Ev.Id] = (bestCell, bestTier);
                            }
                        }
                    }
                }

                // Precompute order-independent median pitch per 0.35-octave keytrack bin so the
                // representative hardware cutoff never depends on which note appeared first.
                var ktBinMedianPitch = new Dictionary<(string EntryId, SidFontCell Cell, SidFontTier Tier, string KtKey), int>();
                if (keytrackMode == 0)
                {
                    var ktBinSamples = new Dictionary<(string EntryId, SidFontCell Cell, SidFontTier Tier, string KtKey), List<int>>();
                    for (int gi = 0; gi < trackGroups.Count; gi++)
                    {
                        var grp = trackGroups[gi];
                        var sol = bestSolutions[gi];
                        for (int bi = 0; bi < grp.PhraseItems.Count; bi++)
                        {
                            var (_, chosenCell, chosenTier) = sol[bi];
                            var pItems = grp.PhraseItems[bi];
                            for (int ii = 0; ii < pItems.Count; ii++)
                            {
                                var item = pItems[ii];
                                var (effCell, effTier) = rawRegisterOverrides.TryGetValue(item.Ev.Id, out var ovPair)
                                    ? ovPair
                                    : ResolveEffectiveCellAndTier(grp, item, chosenCell, chosenTier);
                                if (!TierHasFilterKeytrack(effTier))
                                    continue;
                                var bk = (grp.Entry.Id, effCell, effTier, ResolveEffectiveKeytrackKey(effTier, item.Ev.Pitch));
                                if (!ktBinSamples.TryGetValue(bk, out var samples))
                                {
                                    samples = [];
                                    ktBinSamples[bk] = samples;
                                }
                                samples.Add(item.Ev.Pitch);
                            }
                        }
                    }
                    foreach (var (bk, samples) in ktBinSamples)
                    {
                        samples.Sort();
                        ktBinMedianPitch[bk] = samples[samples.Count / 2];
                    }
                }

                for (int gi = 0; gi < trackGroups.Count; gi++)
                {
                    var grp = trackGroups[gi];
                    var sol = bestSolutions[gi];

                    for (int bi = 0; bi < grp.PhraseItems.Count; bi++)
                    {
                        var (cellKey, chosenCell, chosenTier) = sol[bi];
                        var pItems = grp.PhraseItems[bi];
                        int phraseMedianPitch = keytrackMode == 1 ? ComputeMedianPitch(pItems) : 60;

                        for (int ii = 0; ii < pItems.Count; ii++)
                        {
                            var item = pItems[ii];
                            var (effCell, effTier) = rawRegisterOverrides.TryGetValue(item.Ev.Id, out var ovPair)
                                ? ovPair
                                : ResolveEffectiveCellAndTier(grp, item, chosenCell, chosenTier);
                            string effCellKey = SidFontCellKey.Format(effCell.Register, effCell.Duration, effCell.VelocityBand, effCell.Articulation);
                            int effPitch = keytrackMode switch
                            {
                                1 when TierHasFilterKeytrack(effTier) => phraseMedianPitch,
                                2 when TierHasFilterKeytrack(effTier) => finalCellMedians!.TryGetValue((gi, effCellKey), out int fcm) ? fcm : finalCellMedians[(gi, cellKey)],
                                _ when TierHasFilterKeytrack(effTier) => ktBinMedianPitch.GetValueOrDefault(
                                    (grp.Entry.Id, effCell, effTier, ResolveEffectiveKeytrackKey(effTier, item.Ev.Pitch)),
                                    item.Ev.Pitch),
                                _ => item.Ev.Pitch,
                            };

                            var chosenResolved = item.Resolved! with { Cell = effCell };
                            var chosenSelection = new SidFontTierSelection(effTier, effTier, 0f);
                            int? instId = ExportResolvedTier(chosenResolved, chosenSelection, $"GM{item.Prog:D3}", effPitch);
                            if (instId is not { } idVal)
                                continue;

                            if (exportedMetaByInstId.TryGetValue(idVal, out var prevMeta))
                                exportedMetaByInstId[idVal] = prevMeta with { UsageCount = prevMeta.UsageCount + 1 };
                            else
                                exportedMetaByInstId[idVal] = (chosenResolved, effTier, $"GM{item.Prog:D3}", effPitch, 1);

                            eventInstMap[item.Ev.Id] = idVal;
                            matchedEventIds.Add(item.Ev.Id);

                            int secId = ResolveSectionId(item.Ev.R0);
                            string shortOrLong = string.Equals(effCell.Duration, "short", StringComparison.OrdinalIgnoreCase)
                                ? "short"
                                : "long";
                            if (!chosenResolved.Entry.Id.StartsWith("combo:", StringComparison.OrdinalIgnoreCase))
                            {
                                instMap.TryAdd((secId, item.ProgKey, null, null, shortOrLong), idVal);
                                instMap.TryAdd((null, item.ProgKey, null, null, shortOrLong), idVal);
                                instMap.TryAdd((null, item.ProgKey, null, null, null), idVal);
                            }
                        }
                    }
                }
            }
        }

        // 2. Percussion resolution (GM2/GS drum notes 27..87)
        var unmatchedPerc = ResolvePercussionEvents(
            request, numSids, chipModels, filterAllowed, maxWtRows, secMaxVoices,
            ResolveSectionId, percInstMap, matchedPercNotes, exportedPercMetaByInstId, ExportResolvedTier);

        // 3. Optional fallback to live Rust autotuner ONLY for events/drums absent from the SidFontStack
        Dictionary<int, int>? sectionFtPtrs = null;
        Dictionary<int, Dictionary<int, int>>? sectionFtPtrsByChip = null;
        Dictionary<(int SecId, string ProgKey), int>? chipAffinityMap = null;

        Dictionary<int, Stage3Fx.DryTwinFallback>? fbDryTwinMap = null;
        Dictionary<(int ChipIdx, int Row), byte>? fbChipMasterVolTimeline = null;
        IReadOnlySet<int>? fbResidualAttenInstIds = null;
        Dictionary<(int ChipIdx, int SecId), HashSet<int>>? fbPhraseDryTwinTracksByChip = null;

        var unmatchedMelodic = request.ActiveCleanEvents.Where(e => !matchedEventIds.Contains(e.Id)).ToList();
        if (_fallbackHook is not null && (unmatchedMelodic.Count > 0 || unmatchedPerc.Count > 0))
        {
            var subReq = request with
            {
                ActiveCleanEvents = unmatchedMelodic,
                PercEvents = unmatchedPerc,
            };
            AutotuneResult fbRes = _fallbackHook.AutotuneSongInstruments(subReq);

            foreach (var kv in fbRes.InstMap)
                instMap.TryAdd(kv.Key, kv.Value);
            if (fbRes.EventInstMap is not null)
            {
                foreach (var kv in fbRes.EventInstMap)
                    eventInstMap.TryAdd(kv.Key, kv.Value);
            }
            if (fbRes.PercInstMap is not null)
            {
                foreach (var kv in fbRes.PercInstMap)
                    percInstMap.TryAdd(kv.Key, kv.Value);
            }
            if (fbRes.LufsProfiles is not null)
            {
                foreach (var kv in fbRes.LufsProfiles)
                    lufsProfiles.TryAdd(kv.Key, kv.Value);
            }
            bool isFullFallback = matchedEventIds.Count == 0;
            if (isFullFallback)
            {
                sectionFtPtrs = fbRes.SectionFtPtrs;
                sectionFtPtrsByChip = fbRes.SectionFtPtrsByChip;
                chipAffinityMap = fbRes.ChipAffinityMap;
                fbDryTwinMap = fbRes.DryTwinMap;
                fbChipMasterVolTimeline = fbRes.ChipMasterVolTimeline;
                fbResidualAttenInstIds = fbRes.ResidualAttenInstIds;
                fbPhraseDryTwinTracksByChip = fbRes.PhraseDryTwinTracksByChip;
            }
            else if (fbRes.DryTwinMap is { Count: > 0 })
            {
                fbDryTwinMap = new Dictionary<int, Stage3Fx.DryTwinFallback>(fbRes.DryTwinMap);
            }
        }

        // 3b. Dry1v twin export for filtered melodic & drum primaries so FilterSovereignty Viterbi
        // can engage cleanly within the byte-indexed instrument space (TablePruner compacts >63 at .sng export).
        var dryTwinMap = new Dictionary<int, Stage3Fx.DryTwinFallback>();
        if (filterAllowed)
        {
            ExportMelodicDryTwins(
                exportedMetaByInstId, instruments, chipModels, maxWtRows, dryTwinMap, ExportResolvedTier);
            ExportPercussionDryTwins(
                exportedPercMetaByInstId, instruments, chipModels, maxWtRows, exportedTierCache, dryTwinMap, ResolveEffectiveKeytrackKey, ExportResolvedTier);
        }

        // 4. Post-resolution filter alignment & song-calibrated LUFS profiling.
        // Restrict ActiveCleanEvents to events actually resolved into eventInstMap so skipped
        // (missing-SidFont) notes cannot block quiet-bus $D418 drops in SidFontPostOptimizer.
        var resolvedMelodic = request.ActiveCleanEvents.Where(e => eventInstMap.ContainsKey(e.Id)).ToList();
        var postOptReq = resolvedMelodic.Count < request.ActiveCleanEvents.Count
            ? request with { ActiveCleanEvents = resolvedMelodic }
            : request;
        var postOpt = SidFontPostOptimizer.Optimize(
            postOptReq,
            sections,
            eventInstMap,
            instruments,
            tables,
            emitter,
            chipModels,
            filterAllowed,
            canMeasureNativeLufs,
            lufsProfiles,
            chipAffinityMap,
            sectionFtPtrs,
            sectionFtPtrsByChip,
            percInstMap,
            dryTwinMap,
            _sf2Path);
        chipAffinityMap = postOpt.ChipAffinityMap ?? chipAffinityMap;
        sectionFtPtrs = postOpt.SectionFtPtrs ?? sectionFtPtrs;
        sectionFtPtrsByChip = postOpt.SectionFtPtrsByChip ?? sectionFtPtrsByChip;

        if (exportedTierCache.Count > 0 || percInstMap.Count > 0)
        {
            string tiersTag = tierKindsUsed.Count > 0 ? string.Join(",", tierKindsUsed) : "none";
            _log?.Invoke($"  [SidFont] Resolved {matchedEventIds.Count}/{request.ActiveCleanEvents.Count} melodic events ({exportedTierCache.Count} instruments, {dryTwinMap.Count} dry twins), {matchedPercNotes.Count} drum notes [tiers={tiersTag}]");
        }

        if (unmatchedMelodic.Count > 0 || unmatchedPerc.Count > 0)
            LogUnmatchedSidFontItems(unmatchedMelodic, unmatchedPerc, instMap, eventInstMap, percInstMap);

        if (fbDryTwinMap is { Count: > 0 })
        {
            foreach (var kv in fbDryTwinMap)
                dryTwinMap.TryAdd(kv.Key, kv.Value);
        }

        return new AutotuneResult
        {
            InstMap = instMap,
            EventInstMap = eventInstMap.Count > 0 ? eventInstMap : null,
            Sections = sections,
            ChipAffinityMap = chipAffinityMap,
            SectionFtPtrs = sectionFtPtrs,
            SectionFtPtrsByChip = sectionFtPtrsByChip,
            PercInstMap = percInstMap.Count > 0 ? percInstMap : null,
            LufsProfiles = lufsProfiles.Count > 0 ? lufsProfiles : null,
            DryTwinMap = dryTwinMap.Count > 0 ? dryTwinMap : null,
            ChipMasterVolTimeline = postOpt.ChipMasterVolTimeline ?? fbChipMasterVolTimeline,
            ResidualAttenInstIds = postOpt.ResidualAttenInstIds ?? fbResidualAttenInstIds,
            PhraseDryTwinTracksByChip = fbPhraseDryTwinTracksByChip,
        };
    }

    private static (List<(int R0, int R1)> Sections, int[] SecMaxVoices, int MaxRow) BuildSongSectionsAndVoiceBudgets(
        AutotuneRequest request,
        int numSids)
    {
        int maxRow = request.ActiveCleanEvents.Count > 0 ? request.ActiveCleanEvents.Max(e => e.R1) : 1;
        if (request.PercEvents.Count > 0)
            maxRow = Math.Max(maxRow, request.PercEvents.Max(e => e.R1));
        maxRow = Math.Max(1, maxRow);

        int secSpan = Math.Max(request.BarRows * 4, 32);
        var sections = new List<(int R0, int R1)>();
        for (int r0 = 0; r0 < maxRow; r0 += secSpan)
        {
            int r1 = Math.Min(maxRow, r0 + secSpan);
            sections.Add((r0, r1));
            if (sections.Count >= 8 && r1 < maxRow)
            {
                sections[^1] = (sections[^1].R0, maxRow);
                break;
            }
        }
        if (sections.Count == 0)
            sections.Add((0, maxRow));

        var secMaxVoices = new int[sections.Count];
        var melPolyByRow = new int[maxRow];
        foreach (var ev in request.ActiveCleanEvents)
        {
            int r0 = Math.Clamp(ev.R0, 0, maxRow - 1);
            int r1 = Math.Clamp(ev.R1, r0 + 1, maxRow);
            for (int r = r0; r < r1; r++)
                melPolyByRow[r]++;
        }
        var secPercCount = new int[sections.Count];
        foreach (var pe in request.PercEvents)
        {
            int sIdx = 0;
            for (int si = 0; si < sections.Count; si++)
            {
                if (pe.R0 >= sections[si].R0 && pe.R0 < sections[si].R1) { sIdx = si; break; }
                if (pe.R0 >= sections[si].R0) sIdx = si;
            }
            secPercCount[sIdx]++;
        }
        for (int si = 0; si < sections.Count; si++)
        {
            if (!request.Layering)
            {
                secMaxVoices[si] = 1;
                continue;
            }
            int r0 = sections[si].R0;
            int r1 = Math.Min(maxRow, sections[si].R1);
            var activeCounts = new List<int>(Math.Max(1, r1 - r0));
            for (int r = r0; r < r1; r++)
            {
                if (melPolyByRow[r] > 0)
                    activeCounts.Add(melPolyByRow[r]);
            }
            int activePoly = 1;
            if (activeCounts.Count > 0)
            {
                activeCounts.Sort();
                int p90Idx = Math.Clamp((int)(0.90 * (activeCounts.Count - 1)), 0, activeCounts.Count - 1);
                activePoly = activeCounts[p90Idx];
            }
            int secAvailVoices = secPercCount[si] >= 4 ? Math.Max(1, numSids * 3 - 1) : (numSids * 3);
            secMaxVoices[si] = Math.Clamp(secAvailVoices - activePoly + 1, 1, numSids * 3);
        }
        return (sections, secMaxVoices, maxRow);
    }

    private List<QuantizedEvent> ResolvePercussionEvents(
        AutotuneRequest request,
        int numSids,
        string[] chipModels,
        bool filterAllowed,
        int maxWtRows,
        int[] secMaxVoices,
        Func<int, int> resolveSectionId,
        Dictionary<int, int> percInstMap,
        HashSet<int> matchedPercNotes,
        Dictionary<int, (SidFontResolvedCell Resolved, SidFontTier Tier, string FallbackLabel, int UsageCount)> exportedPercMetaByInstId,
        Func<SidFontResolvedCell, SidFontTierSelection, string, int, int?> exportResolvedTier)
    {
        var unmatchedPerc = new List<QuantizedEvent>();
        if (request.PercEvents.Count == 0)
            return unmatchedPerc;

        foreach (var pGrp in request.PercEvents.GroupBy(e => (Note: e.RawDrumNote, e.DrumKit)))
        {
            var pList = pGrp.ToList();
            if (pGrp.Key.Note is not int drumNote)
            {
                unmatchedPerc.AddRange(pList);
                continue;
            }
            int drumKit = pGrp.Key.DrumKit;

            int medVel = pList.Select(e => e.Vel).OrderBy(v => v).ElementAt(pList.Count / 2);
            double medDyn = pList.Select(e => e.Dyn).OrderBy(d => d).ElementAt(pList.Count / 2);
            string velBand = ClassifyVelocity(medVel, medDyn);

            int minSecVoices = pList
                .Select(e => secMaxVoices[Math.Clamp(resolveSectionId(e.R0), 0, secMaxVoices.Length - 1)])
                .Min();
            int percMaxVoices = (request.Layering && numSids >= 2) ? Math.Max(minSecVoices, 2) : minSecVoices;
            int percMaxVoicesPerChip = Math.Min(3, minSecVoices);
            var percLu = _stack.LookupGmPercussion(drumNote, velBand, "retrigger", request.Multispeed, drumKit);
            if (percLu.IsSilentProbe)
                continue;
            SidFontResolvedCell? resolved = percLu.Resolved;
            int effectiveKit = resolved?.Entry.GmDrumKit ?? 0;
            SidFontCell? repricedDrumCell = (resolved is not null && request.Layering && percMaxVoices >= 2)
                ? RepriceLowVolDrumCell(resolved.Cell, drumNote, chipModels, request.Multispeed, _sf2Path, resolved.SourcePack.Manifest.Engine?.SampleRate ?? 48000, effectiveKit)
                : resolved?.Cell;
            SidFontTierSelection? sel = repricedDrumCell is not null
                ? SelectExportableBestTier(repricedDrumCell, percMaxVoices, chipModels, filterAllowed, maxWtRows, maxVoicesPerChip: percMaxVoicesPerChip)
                : null;

            if (resolved is null || sel is null)
            {
                unmatchedPerc.AddRange(pList);
                continue;
            }

            string drumLabel = effectiveKit > 0 ? $"Perc K{effectiveKit} {drumNote}" : $"Perc {drumNote}";
            if (exportResolvedTier(resolved, sel, drumLabel, 60) is not { } pid)
            {
                unmatchedPerc.AddRange(pList);
                continue;
            }

            int percMapKey = SidFontEntry.PackPercKey(drumNote, drumKit);
            percInstMap[percMapKey] = pid;
            matchedPercNotes.Add(drumNote);
            if (exportedPercMetaByInstId.TryGetValue(pid, out var prevPercMeta))
                exportedPercMetaByInstId[pid] = prevPercMeta with { UsageCount = prevPercMeta.UsageCount + pList.Count };
            else
                exportedPercMetaByInstId[pid] = (resolved, sel.Tier, drumLabel, pList.Count);
        }
        return unmatchedPerc;
    }

    private static void ExportMelodicDryTwins(
        Dictionary<int, (SidFontResolvedCell Resolved, SidFontTier Tier, string FallbackLabel, int Pitch, int UsageCount)> exportedMetaByInstId,
        List<InstrumentDef> instruments,
        string[] chipModels,
        int maxWtRows,
        Dictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        Func<SidFontResolvedCell, SidFontTierSelection, string, int, int?> exportResolvedTier)
    {
        if (exportedMetaByInstId.Count == 0)
            return;

        var filteredPrimaries = exportedMetaByInstId
            .Where(kv => kv.Key >= 1 && kv.Key <= instruments.Count
                && (instruments[kv.Key - 1].FtPtr > 0 || instruments[kv.Key - 1].IsPerNoteFilter))
            .OrderByDescending(kv => kv.Value.UsageCount)
            .ThenBy(kv => kv.Key)
            .ToList();
        if (filteredPrimaries.Count == 0)
            return;

        int freeSlots = Math.Max(0, byte.MaxValue - instruments.Count);
        bool shareByRegister = filteredPrimaries.Count > freeSlots;
        var sharedDryCache = new Dictionary<(string EntryId, string Register), (int DryId, float DryLoss)>();

        foreach (var (filtInstId, meta) in filteredPrimaries)
        {
            var dryCandidate = FindHealthyDry1vTier(meta.Resolved, chipModels, maxWtRows);
            if (dryCandidate is not var (dryResolved, drySel))
                continue;

            var shareKey = (meta.Resolved.Entry.Id, meta.Resolved.Cell.Register);
            int dryId;
            float dryLoss;
            if (shareByRegister && sharedDryCache.TryGetValue(shareKey, out var cachedDry))
            {
                dryId = cachedDry.DryId;
                dryLoss = cachedDry.DryLoss;
            }
            else if (instruments.Count >= byte.MaxValue)
            {
                if (!sharedDryCache.TryGetValue(shareKey, out var fallbackCached))
                    continue;
                dryId = fallbackCached.DryId;
                dryLoss = fallbackCached.DryLoss;
            }
            else
            {
                if (exportResolvedTier(dryResolved, drySel, meta.FallbackLabel, meta.Pitch) is not { } dId
                    || dId < 1 || dId > instruments.Count
                    || instruments[dId - 1].FtPtr != 0 || instruments[dId - 1].IsPerNoteFilter)
                    continue;
                dryId = dId;
                dryLoss = drySel.Tier.Loss;
                sharedDryCache.TryAdd(shareKey, (dryId, dryLoss));
            }

            dryTwinMap[filtInstId] = new Stage3Fx.DryTwinFallback(dryId, Math.Clamp((double)(dryLoss - meta.Tier.Loss), 0.0, 4.0));
        }
    }

    private static void ExportPercussionDryTwins(
        Dictionary<int, (SidFontResolvedCell Resolved, SidFontTier Tier, string FallbackLabel, int UsageCount)> exportedPercMetaByInstId,
        List<InstrumentDef> instruments,
        string[] chipModels,
        int maxWtRows,
        Dictionary<(string EntryId, SidFontCell Cell, SidFontTier Tier, string KeytrackKey), int> exportedTierCache,
        Dictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        Func<SidFontTier, int, string> resolveEffectiveKeytrackKey,
        Func<SidFontResolvedCell, SidFontTierSelection, string, int, int?> exportResolvedTier)
    {
        if (exportedPercMetaByInstId.Count == 0)
            return;

        var filteredPercs = exportedPercMetaByInstId
            .Where(kv => kv.Key >= 1 && kv.Key <= instruments.Count
                && (instruments[kv.Key - 1].FtPtr > 0 || instruments[kv.Key - 1].IsPerNoteFilter))
            .OrderByDescending(kv => kv.Value.UsageCount)
            .ThenBy(kv => kv.Key)
            .ToList();

        foreach (var (percInstId, meta) in filteredPercs)
        {
            var dryCandidate = FindHealthyDry1vTier(meta.Resolved, chipModels, maxWtRows);
            if (dryCandidate is not var (dryResolved, drySel))
                continue;

            var dryCacheKey = (dryResolved.Entry.Id, dryResolved.Cell, drySel.Tier, resolveEffectiveKeytrackKey(drySel.Tier, 60));
            if (!exportedTierCache.ContainsKey(dryCacheKey) && instruments.Count >= byte.MaxValue)
                continue;

            if (exportResolvedTier(dryResolved, drySel, meta.FallbackLabel, 60) is not { } dryTwinId
                || dryTwinId < 1 || dryTwinId > instruments.Count)
                continue;

            var dryInst = instruments[dryTwinId - 1];
            if (dryInst.FtPtr != 0 || dryInst.IsPerNoteFilter)
                continue;

            dryInst.IsExplicitlyDryLayer = true;
            dryInst.SidFontTierKind = SidFontTierKinds.Dry1v;
            dryInst.IsAutotunedPerc = true;

            dryTwinMap[percInstId] = new Stage3Fx.DryTwinFallback(dryTwinId, Math.Clamp((double)(drySel.Tier.Loss - meta.Tier.Loss), 0.0, 4.0));
        }
    }

    private void LogUnmatchedSidFontItems(
        List<QuantizedEvent> unmatchedMelodic,
        List<QuantizedEvent> unmatchedPerc,
        Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int> instMap,
        Dictionary<int, int> eventInstMap,
        Dictionary<int, int> percInstMap)
    {
        var resolvedProgKeys = instMap.Keys.Select(k => k.ProgKey).ToHashSet(StringComparer.Ordinal);
        var stillUnmatchedProgs = unmatchedMelodic
            .Where(e => !eventInstMap.ContainsKey(e.Id) && !resolvedProgKeys.Contains(SidFontPostOptimizer.BuildProgKey(e)))
            .Select(e => e.Prog)
            .Distinct()
            .OrderBy(p => p)
            .ToList();
        var stillUnmatchedDrums = unmatchedPerc
            .Where(e => e.RawDrumNote is int dn && !percInstMap.ContainsKey(SidFontEntry.PackPercKey(dn, e.DrumKit)))
            .Select(e => e.DrumKit > 0 ? $"K{e.DrumKit}:{e.RawDrumNote!.Value}" : $"{e.RawDrumNote!.Value}")
            .Distinct()
            .OrderBy(d => d, StringComparer.Ordinal)
            .ToList();
        int unkeyedPercCount = unmatchedPerc.Count(e => !e.RawDrumNote.HasValue);
        if (stillUnmatchedProgs.Count == 0 && stillUnmatchedDrums.Count == 0 && unkeyedPercCount == 0)
            return;

        var missingParts = new List<string>(3);
        if (stillUnmatchedProgs.Count > 0)
            missingParts.Add($"GM programs [{string.Join(", ", stillUnmatchedProgs)}]");
        if (stillUnmatchedDrums.Count > 0)
            missingParts.Add($"drums [{string.Join(", ", stillUnmatchedDrums)}]");
        if (unkeyedPercCount > 0)
            missingParts.Add($"unkeyed percussion ({unkeyedPercCount} events)");
        _log?.Invoke($"  -> WARN [SidFont]: Missing in loaded pack(s) (skipped, no classic fallback): {string.Join("; ", missingParts)}");
    }

    /// <summary>
    /// Returns true for any tier carrying hardware RingMod/HardSync bits (<c>0x02</c>/<c>0x04</c>) because
    /// the current GT2/SNG export pipeline (<c>ExportResolvedTier</c> + <c>ApplyDualVoiceLayering</c>)
    /// does not yet reserve or drive the required <c>(ch + 2) % 3</c> modulator partner voice.
    /// </summary>
    internal static bool IsUnexportableRingSyncTier(SidFontTier tier) =>
        tier.Layers.Any(l => l.HasModBits());

    /// <summary>
    /// Wraps <see cref="SidFontStack.SelectBestTier"/> for real GT2/SNG export, filtering out
    /// unexportable RingMod/HardSync tiers while keeping <see cref="SidFontStack.SelectBestTier"/>
    /// untouched for pure library queries and tests.
    /// </summary>
    internal static SidFontTierSelection? SelectExportableBestTier(
        SidFontCell cell,
        int availableVoices,
        string[] availableChips,
        bool filterAllowed = true,
        int maxWtRows = 16,
        string? preferredTierKind = null,
        int? maxVoicesPerChip = null)
    {
        var sel = SidFontStack.SelectBestTier(
            cell, availableVoices, availableChips, filterAllowed, maxWtRows, preferredTierKind, maxVoicesPerChip);
        if (sel is null || !IsUnexportableRingSyncTier(sel.Tier))
            return sel;

        var exportableTiers = cell.Tiers.Where(t => !IsUnexportableRingSyncTier(t)).ToList();
        if (exportableTiers.Count == 0)
            return null;
        var filteredCell = cell with { Tiers = exportableTiers };
        return SidFontStack.SelectBestTier(
            filteredCell, availableVoices, availableChips, filterAllowed, maxWtRows, preferredTierKind, maxVoicesPerChip);
    }

    private static (SidFontResolvedCell Resolved, SidFontTierSelection Selection)? FindHealthyDry1vTier(
        SidFontResolvedCell resolved,
        string[] chipModels,
        int maxWtRows)
    {
        static bool IsHealthyDry1v(SidFontTierSelection? sel) =>
            sel is not null
            && string.Equals(sel.Tier.Kind, SidFontTierKinds.Dry1v, StringComparison.OrdinalIgnoreCase)
            && !sel.Tier.NeedsFilter
            && sel.Tier.Layers.Count > 0
            && !SidFontArchive.TierHasNoWaveform(sel.Tier)
            && !IsUnexportableRingSyncTier(sel.Tier)
            && sel.Tier.Layers[0].ResolveFilter().FiltEnabled == 0;

        static SidFontTierSelection? SelectHealthyDry1v(SidFontCell cell, string[] chips, int maxWt)
        {
            var direct = SidFontStack.SelectBestTier(
                cell,
                availableVoices: 1,
                chips,
                filterAllowed: false,
                maxWtRows: maxWt,
                preferredTierKind: SidFontTierKinds.Dry1v);
            if (IsHealthyDry1v(direct))
                return direct;

            var healthyTiers = cell.Tiers.Where(t => !SidFontArchive.TierHasNoWaveform(t) && !IsUnexportableRingSyncTier(t)).ToList();
            if (healthyTiers.Count == 0 || healthyTiers.Count == cell.Tiers.Count)
                return null;
            var filtered = cell with { Tiers = healthyTiers };
            var retry = SidFontStack.SelectBestTier(
                filtered,
                availableVoices: 1,
                chips,
                filterAllowed: false,
                maxWtRows: maxWt,
                preferredTierKind: SidFontTierKinds.Dry1v);
            return IsHealthyDry1v(retry) ? retry : null;
        }

        var directMatch = SelectHealthyDry1v(resolved.Cell, chipModels, maxWtRows);
        if (directMatch is not null)
            return (resolved, directMatch);

        SidFontCell? bestCell = null;
        SidFontTierSelection? bestSel = null;
        bool bestSameReg = false;
        foreach (var cell in resolved.Entry.Cells)
        {
            if (ReferenceEquals(cell, resolved.Cell))
                continue;
            var candSel = SelectHealthyDry1v(cell, chipModels, maxWtRows);
            if (candSel is null || !float.IsFinite(candSel.Tier.Loss) || candSel.Tier.Loss <= 0f)
                continue;
            bool sameReg = string.Equals(cell.Register, resolved.Cell.Register, StringComparison.OrdinalIgnoreCase);
            if (bestSel is null
                || (sameReg && !bestSameReg)
                || (sameReg == bestSameReg && SidFontQualityGate.ComputeCompositeScore(candSel.Tier) < SidFontQualityGate.ComputeCompositeScore(bestSel.Tier)))
            {
                bestCell = cell;
                bestSel = candSel;
                bestSameReg = sameReg;
            }
        }

        return bestCell is not null && bestSel is not null
            ? (resolved with { Cell = bestCell }, bestSel)
            : null;
    }

    private static unsafe SidFontCell RepriceLowVolDrumCell(
        SidFontCell cell,
        int drumNote,
        string[] chipModels,
        int multispeed,
        string? sf2Path,
        uint packSampleRate,
        int drumKit = 0)
    {
        if (string.IsNullOrWhiteSpace(sf2Path) || !File.Exists(sf2Path))
            return cell;

        bool hasLowVolMulti = false;
        foreach (var t in cell.Tiers)
        {
            if (t.Layers.Count > 1 && t.Layers.Any(l => l.LayerVol is >= 1 and < 15))
            {
                hasLowVolMulti = true;
                break;
            }
        }
        if (!hasLowVolMulti)
            return cell;

        // Match the pack's own evaluation sample rate and AA rule (render_drum_wav_for_gate_detuned
        // enables AA decimation only at sr >= 44100) so repriced losses compare apples-to-apples.
        uint sampleRate = packSampleRate >= 22050 ? packSampleRate : 48000;
        byte enableAa = sampleRate >= 44100 ? (byte)1 : (byte)0;
        float drumGateSec;
        float[] refWav;
        try
        {
            drumGateSec = SidFontBuilderService.ResolveDynamicDrumGateSec(sf2Path, drumNote, sampleRate, drumKit);
            refWav = SidFontBuilderService.RenderDynamicDrumProbe(sf2Path, drumNote, sampleRate, drumGateSec, drumKit);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            System.Diagnostics.Debug.WriteLine($"[SidFontAutotuneHook] Drum probe render failed for perc:{drumNote}: {ex.Message}");
            return cell;
        }
        if (refWav.Length == 0)
            return cell;

        string fallbackDrumChip = chipModels.Length > 0 ? chipModels[^1] : "8580";
        int effMultispeed = Math.Clamp(multispeed, 0, 16);
        var sample = new NativeNoteSample
        {
            MidiPitch = drumNote,
            GateSec = drumGateSec,
            VelocityDyn = 1.0f,
        };

        var genomes = stackalloc NativeSidGenome[3];
        var filters = stackalloc NativeFilterSpec[3];
        var detunes = stackalloc float[3];
        var effVols = stackalloc byte[3];

        var updatedTiers = new List<SidFontTier>(cell.Tiers.Count);
        bool anyChanged = false;
        fixed (float* pWav = refWav)
        {
            foreach (var tier in cell.Tiers)
            {
                if (tier.Layers.Count <= 1 || !tier.Layers.Any(l => l.LayerVol is >= 1 and < 15))
                {
                    updatedTiers.Add(tier);
                    continue;
                }

                string tierChip = !string.IsNullOrWhiteSpace(tier.Layers[0].Chip)
                    ? tier.Layers[0].Chip
                    : fallbackDrumChip;
                bool is6581 = DualSid.Is6581(tierChip);

                int layerCount = Math.Clamp(tier.Layers.Count, 1, 3);
                for (int i = 0; i < layerCount; i++)
                {
                    var layer = tier.Layers[i];
                    genomes[i] = layer.ResolveGenome();
                    filters[i] = layer.ResolveFilter();
                    detunes[i] = layer.DetuneCents;
                    // Real shared-chip playback runs at $D418 = 15 (attack peak is unattenuated);
                    // evaluate the honest [15, 15, ...] hardware loss without hard-banning the tier.
                    effVols[i] = 15;
                }

                try
                {
                    float realLoss = NativeDsp.chipforge_eval_drum_loss_ex(
                        pWav, (nuint)refWav.Length, in sample,
                        genomes, filters, detunes, effVols, (nuint)layerCount,
                        sampleRate, is6581 ? (byte)1 : (byte)0, effMultispeed,
                        enableAaDecimation: enableAa);
                    // Native evaluator returns -1.0f on invalid input or panic; accept only valid positive losses.
                    if (float.IsFinite(realLoss) && realLoss > 0f)
                    {
                        updatedTiers.Add(tier with { Loss = realLoss });
                        anyChanged = true;
                        continue;
                    }
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
                {
                    System.Diagnostics.Debug.WriteLine($"[SidFontAutotuneHook] Drum loss eval unavailable for perc:{drumNote}: {ex.Message}");
                }
                updatedTiers.Add(tier);
            }
        }
        return anyChanged ? cell with { Tiers = updatedTiers } : cell;
    }

    private static LoudnessProfileEntry ComputeLayerLufsProfile(
        SidFontLayer layer,
        int multispeed,
        float? cellLoudnessDb,
        bool canMeasureNative)
    {
        if (canMeasureNative)
        {
            try
            {
                NativeSidGenome g = layer.ResolveGenome();
                NativeFilterSpec f = layer.ResolveFilter();
                if (layer.LayerVol is >= 1 and < 15)
                {
                    int baseS = (g.Sr >> 4) & 0x0F;
                    int baseR = g.Sr & 0x0F;
                    if (baseS > 0)
                    {
                        int scS = Math.Max(1, Math.Min(baseS, (int)(baseS * (layer.LayerVol / 15.0) + 0.5)));
                        g.Sr = (byte)((scS << 4) | baseR);
                    }
                }
                bool is6581 = DualSid.Is6581(layer.Chip);
                return LoudnessProfiler.MeasureGenomeProfile(in g, in f, is6581, multispeed);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
            {
                System.Diagnostics.Trace.TraceWarning($"[SidFontAutotuneHook] Native LUFS profile unavailable; using metadata fallback: {ex.Message}");
            }
        }

        // LoudnessDb is 20*log10(sf2Rms / sidRms); negative means SID voice is hotter -> higher LUFS.
        double avgLufs = Math.Clamp(-16.0 - (cellLoudnessDb ?? 0f), -35.0, -4.0);
        double rounded = Math.Round(avgLufs, 1);
        return new LoudnessProfileEntry
        {
            AvgSustainLufs = rounded,
            PitchAnchors =
            [
                [36, rounded],
                [48, rounded],
                [60, rounded],
                [72, rounded],
                [84, rounded],
            ],
            Registers = new Dictionary<string, LoudnessRegisterEntry>(StringComparer.Ordinal)
            {
                ["c2"] = new() { SustainLufs = rounded },
                ["c3"] = new() { SustainLufs = rounded },
                ["c4"] = new() { SustainLufs = rounded },
                ["c5"] = new() { SustainLufs = rounded },
            },
        };
    }
}
