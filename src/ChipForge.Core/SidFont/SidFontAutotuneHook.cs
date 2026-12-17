using ChipForge.Core.Autotune;

namespace ChipForge.Core.SidFont;

/// <summary>
/// <see cref="IAutotuneHook"/> implementation that resolves GM melodic instruments and GM drum notes
/// from a <see cref="SidFontStack"/> (honoring register, duration, velocity, articulation, explicit aliases,
/// chip model/count, Cross-SID 2V/3V &amp; Same-Chip 2V layering, and LUFS loudness profiles), optionally
/// falling back to live <see cref="RustAutotuneHook"/> for programs missing from the stack.
/// </summary>
public sealed class SidFontAutotuneHook : IAutotuneHook
{
    private const int MaxFineGrainedExportBudget = 36;

    private readonly SidFontStack _stack;
    private readonly IAutotuneHook? _fallbackHook;
    private readonly Action<string>? _log;
    private readonly Dictionary<int, TrackOverride> _trackOverrides;

    public SidFontAutotuneHook(
        SidFontStack stack,
        IAutotuneHook? fallbackHook = null,
        Action<string>? log = null,
        IReadOnlyList<TrackOverride>? trackOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(stack);
        _stack = stack;
        _fallbackHook = fallbackHook;
        _log = log;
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

    public static string ClassifyDuration(double gateSec) => gateSec switch
    {
        < 0.45 => "short",
        < 1.65 => "long",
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

        SidFontTierSelection? sel = SidFontStack.SelectBestTier(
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
        if (f.FiltEnabled != 0 && (f.FiltVoiceMask & 0x07) is 0 or 0x01)
            f = f with { FiltVoiceMask = 0x07 };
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
            SidFontTierSelection? sel = SidFontStack.SelectBestTier(
                resolved.Cell,
                availableVoices: 1,
                availableChips: chipModels,
                filterAllowed: filterAllowed,
                maxWtRows: 16);
            if (sel is null || sel.Tier.Layers.Count == 0)
                continue;

            SidFontLayer layer0 = sel.Tier.Layers[0];
            NativeSidGenome g = layer0.ResolveGenome();
            bool is6581 = string.Equals(layer0.Chip, "6581", StringComparison.OrdinalIgnoreCase);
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
                exported.IsExplicitlyDryLayer = pnf is null || pnf.Value.FiltEnabled == 0;
                exported.PrimaryLayerVol = layer0.LayerVol;
                exported.SidFontEntryId = resolved.Entry.Id;
                exported.SidFontCellKey = $"{resolved.Cell.Register}/{resolved.Cell.Duration}/{resolved.Cell.VelocityBand}/{resolved.Cell.Articulation}";
                exported.SidFontTierKind = sel.Tier.Kind;
                instruments[slotId - 1] = exported;
            }
        }
    }

    public AutotuneResult AutotuneSongInstruments(AutotuneRequest request)
    {
        if (request.ActiveCleanEvents.Count == 0 && request.PercEvents.Count == 0)
            return new AutotuneResult();

        int numSids = Math.Clamp(request.NumSids, 1, 3);
        string[] chipModels = DualSid.ResolveSidModels(request.SidModel, numSids, request.SidModels);
        bool filterAllowed = !string.Equals(request.FilterRouting, "off", StringComparison.OrdinalIgnoreCase);
        int maxWtRows = request.MaxClustersOverride is <= 12 ? 4 : 16;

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

        // Per-section polyphony headroom: activePoly + (tierVoices - 1) <= availableMelodicVoices.
        // Evaluated per section so a solo intro keeps rich 2V/3V layers even if a dense chorus follows.
        var secMaxVoices = new int[sections.Count];
        {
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
        }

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
        var exportedTierCache = new Dictionary<(string EntryId, SidFontCell Cell, SidFontTier Tier, int KeytrackPitch), int>();
        var groupPrimaryByEntry = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var tierKindsUsed = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        bool canMeasureNativeLufs = NativeDsp.IsAvailable();

        static bool TierHasFilterKeytrack(SidFontTier tier) =>
            tier.Layers.Any(l => l.Filter is { Enabled: not 0 } f && GenomeTables.FilterKeytrackFactor(f.Res) > 0.0f);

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
                if ((filter.FiltVoiceMask & 0x07) is 0 or 0x01)
                    filter = filter with { FiltVoiceMask = 0x07 };
                bool is6581 = string.Equals(layer.Chip, "6581", StringComparison.OrdinalIgnoreCase);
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
            var cacheKey = (resolved.Entry.Id, resolved.Cell, selection.Tier, ktPitch);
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
                        subLayer, subName, baseProg: baseProg, isPerc: false, midiPitch: ktPitch);
                    if (subIdOpt is not { } subId)
                        continue;

                    LoudnessProfileEntry subLufs = ComputeLayerLufsProfile(subLayer, request.Multispeed, loudnessDb, canMeasureNativeLufs);
                    InstrumentDef subInst = instruments[subId - 1];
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
                    primaryInst.DualLayerInstId = extraSpecs[0].InstId;
                }
            }

            exportedTierCache[cacheKey] = primaryId;
            return primaryId;
        }

        var exportedMetaByInstId = new Dictionary<int, (SidFontResolvedCell Resolved, SidFontTier Tier, string FallbackLabel, int Pitch, int UsageCount)>();

        // 1. Melodic resolution
        if (request.ActiveCleanEvents.Count > 0)
        {
            HashSet<int> legatoIds = DetectLegatoEventIds(request.ActiveCleanEvents, request.SecPerRow);

            var eventQueries = new List<(QuantizedEvent Ev, string ProgKey, int Prog, string Reg, string Dur, string Vel, string Art, SidFontResolvedCell? Resolved, SidFontTierSelection? Selection)>(request.ActiveCleanEvents.Count);
            var uniqueFineKeys = new HashSet<(string EntryId, SidFontCell Cell, SidFontTier Tier, int KeytrackPitch)>();
            var comboEntryIdCache = new Dictionary<string, string?>(StringComparer.Ordinal);

            SidFontResolvedCell? ResolveMelodicCellForPitch(
                int pitch,
                TrackOverride? trkOv,
                string pk,
                int prog,
                IReadOnlyCollection<int> progs,
                string dur,
                string vel,
                string art,
                out string reg)
            {
                reg = ClassifyRegister(pitch);
                SidFontResolvedCell? resolved = null;
                if (!string.IsNullOrWhiteSpace(trkOv?.SidFontEntryId))
                {
                    resolved = _stack.ResolveEntryCell(trkOv.SidFontEntryId!, reg, dur, vel, art, request.Multispeed);
                }
                else
                {
                    if (progs.Count >= 2)
                    {
                        if (!comboEntryIdCache.TryGetValue(pk, out string? comboId))
                        {
                            comboId = _stack.ResolveComboPrograms(progs, request.Multispeed)?.Id;
                            comboEntryIdCache[pk] = comboId;
                        }
                        if (!string.IsNullOrEmpty(comboId))
                            resolved = _stack.ResolveEntryCell(comboId, reg, dur, vel, art, request.Multispeed);
                    }
                    resolved ??= _stack.ResolveGmProgram(prog, reg, dur, vel, art, request.Multispeed);
                }

                if (resolved?.Entry.RegisterAnchors is { Length: 3 } anchors)
                {
                    string anchoredReg = ClassifyRegister(pitch, anchors);
                    if (!string.Equals(anchoredReg, reg, StringComparison.Ordinal))
                    {
                        reg = anchoredReg;
                        resolved = _stack.ResolveEntryCell(resolved.Entry.Id, anchoredReg, dur, vel, art, request.Multispeed) ?? resolved;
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
                    ev.Pitch, trkOv, pk, prog, ev.Progs, dur, vel, art, out string reg);
                int evSec = ResolveSectionId(ev.R0);
                int evMaxVoices = secMaxVoices[Math.Clamp(evSec, 0, secMaxVoices.Length - 1)];
                int? evMaxPerChip = Math.Min(3, evMaxVoices);
                SidFontTierSelection? sel = resolved is not null
                    ? SidFontStack.SelectBestTier(resolved.Cell, evMaxVoices, chipModels, filterAllowed, maxWtRows, trkOv?.SidFontTierKind, evMaxPerChip)
                    : null;

                if (resolved is not null && sel is not null)
                    uniqueFineKeys.Add((resolved.Entry.Id, resolved.Cell, sel.Tier, TierHasFilterKeytrack(sel.Tier) ? ev.Pitch : 60));

                eventQueries.Add((ev, pk, prog, reg, dur, vel, art, resolved, sel));
            }

            // Count SL1/SL2 sub-layers toward the export budget so multi-voice tiers never blow past the 63-slot cap.
            int uniqueFineInstSlots = 0;
            foreach (var fk in uniqueFineKeys)
                uniqueFineInstSlots += request.Layering ? Math.Max(1, fk.Tier.Layers.Count) : 1;

            bool useTrackCoalescing = uniqueFineInstSlots > MaxFineGrainedExportBudget;
            if (!useTrackCoalescing)
            {
                foreach (var item in eventQueries)
                {
                    if (item.Resolved is null || item.Selection is null)
                        continue;

                    int? instId = ExportResolvedTier(item.Resolved, item.Selection, $"GM{item.Prog:D3}", item.Ev.Pitch);
                    if (instId is not { } idVal)
                        continue;

                    if (exportedMetaByInstId.TryGetValue(idVal, out var prevMeta))
                        exportedMetaByInstId[idVal] = prevMeta with { UsageCount = prevMeta.UsageCount + 1 };
                    else
                        exportedMetaByInstId[idVal] = (item.Resolved, item.Selection.Tier, $"GM{item.Prog:D3}", item.Ev.Pitch, 1);

                    eventInstMap[item.Ev.Id] = idVal;
                    matchedEventIds.Add(item.Ev.Id);

                    int secId = ResolveSectionId(item.Ev.R0);
                    string shortOrLong = string.Equals(item.Dur, "short", StringComparison.OrdinalIgnoreCase) ? "short" : "long";
                    instMap.TryAdd((secId, item.ProgKey, null, null, shortOrLong), idVal);
                    instMap.TryAdd((null, item.ProgKey, null, null, shortOrLong), idVal);
                    instMap.TryAdd((null, item.ProgKey, null, null, null), idVal);
                }
            }
            else
            {
                // Coalesce to dominant cell per (Trk, ProgKey) so total instruments stay comfortably below GT2's 63 cap.
                foreach (var trkGrp in eventQueries.GroupBy(q => (q.Ev.Trk, q.ProgKey, q.Prog)))
                {
                    var items = trkGrp.ToList();
                    var sortedPitches = items.Select(x => x.Ev.Pitch).OrderBy(p => p).ToList();
                    int medPitch = sortedPitches[sortedPitches.Count / 2];
                    double medGate = items.Select(x => Math.Max(1, x.Ev.R1 - x.Ev.R0) * request.SecPerRow).OrderBy(d => d).ElementAt(items.Count / 2);
                    int medVel = items.Select(x => x.Ev.Vel).OrderBy(v => v).ElementAt(items.Count / 2);
                    double medDyn = items.Select(x => x.Ev.Dyn).OrderBy(d => d).ElementAt(items.Count / 2);
                    bool domLegato = items.Count(x => x.Art == "legato") * 2 >= items.Count;

                    string dur = ClassifyDuration(medGate);
                    string vel = ClassifyVelocity(medVel, medDyn);
                    string art = domLegato ? "legato" : "retrigger";

                    int trkMaxVoices = items
                        .Select(x => secMaxVoices[Math.Clamp(ResolveSectionId(x.Ev.R0), 0, secMaxVoices.Length - 1)])
                        .Min();

                    _trackOverrides.TryGetValue(trkGrp.Key.Trk, out var trkOv);
                    SidFontResolvedCell? resolved = ResolveMelodicCellForPitch(
                        medPitch, trkOv, trkGrp.Key.ProgKey, trkGrp.Key.Prog, items[0].Ev.Progs, dur, vel, art, out _);
                    SidFontTierSelection? sel = resolved is not null
                        ? SidFontStack.SelectBestTier(resolved.Cell, trkMaxVoices, chipModels, filterAllowed, maxWtRows, trkOv?.SidFontTierKind, Math.Min(3, trkMaxVoices))
                        : null;
                    if (resolved is null || sel is null)
                        continue;

                    int? instId = ExportResolvedTier(resolved, sel, $"GM{trkGrp.Key.Prog:D3}", medPitch);
                    if (instId is not { } idVal)
                        continue;

                    exportedMetaByInstId[idVal] = (resolved, sel.Tier, $"GM{trkGrp.Key.Prog:D3}", medPitch, items.Count);

                    string shortOrLong = dur == "short" ? "short" : "long";
                    foreach (var item in items)
                    {
                        eventInstMap[item.Ev.Id] = idVal;
                        matchedEventIds.Add(item.Ev.Id);
                        instMap.TryAdd((ResolveSectionId(item.Ev.R0), trkGrp.Key.ProgKey, null, null, shortOrLong), idVal);
                    }
                    instMap.TryAdd((null, trkGrp.Key.ProgKey, null, null, shortOrLong), idVal);
                    instMap.TryAdd((null, trkGrp.Key.ProgKey, null, null, null), idVal);
                }
            }
        }

        // 2. Percussion resolution (GM drum notes 35..81)
        var unmatchedPerc = new List<QuantizedEvent>();
        if (request.PercEvents.Count > 0)
        {
            foreach (var pGrp in request.PercEvents.GroupBy(e => e.RawDrumNote))
            {
                var pList = pGrp.ToList();
                if (pGrp.Key is not int drumNote)
                {
                    unmatchedPerc.AddRange(pList);
                    continue;
                }

                int medVel = pList.Select(e => e.Vel).OrderBy(v => v).ElementAt(pList.Count / 2);
                double medDyn = pList.Select(e => e.Dyn).OrderBy(d => d).ElementAt(pList.Count / 2);
                string velBand = ClassifyVelocity(medVel, medDyn);

                int percMaxVoices = pList
                    .Select(e => secMaxVoices[Math.Clamp(ResolveSectionId(e.R0), 0, secMaxVoices.Length - 1)])
                    .Min();
                SidFontResolvedCell? resolved = _stack.ResolveGmPercussion(drumNote, velBand, "retrigger", request.Multispeed);
                SidFontTierSelection? sel = resolved is not null
                    ? SidFontStack.SelectBestTier(resolved.Cell, percMaxVoices, chipModels, filterAllowed, maxWtRows, maxVoicesPerChip: Math.Min(3, percMaxVoices))
                    : null;

                if (resolved is null || sel is null)
                {
                    unmatchedPerc.AddRange(pList);
                    continue;
                }

                int? pidOpt = ExportResolvedTier(resolved, sel, $"Perc {drumNote}", 60);
                if (pidOpt is not { } pid)
                {
                    unmatchedPerc.AddRange(pList);
                    continue;
                }

                percInstMap[drumNote] = pid;
                matchedPercNotes.Add(drumNote);
            }
        }

        // 3. Optional fallback to live Rust autotuner ONLY for events/drums absent from the SidFontStack
        Dictionary<int, int>? sectionFtPtrs = null;
        Dictionary<int, Dictionary<int, int>>? sectionFtPtrsByChip = null;
        Dictionary<(int SecId, string ProgKey), int>? chipAffinityMap = null;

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
            }
        }

        // 3b. Budgeted Dry1v twin export for filtered melodic primaries so FilterSovereignty Viterbi can
        // engage cleanly without overflowing GT2's 63-instrument ceiling.
        var dryTwinMap = new Dictionary<int, Stage3Fx.DryTwinFallback>();
        if (filterAllowed && exportedMetaByInstId.Count > 0)
        {
            var filteredPrimaries = exportedMetaByInstId
                .Where(kv => kv.Key >= 1 && kv.Key <= instruments.Count
                    && (instruments[kv.Key - 1].FtPtr > 0 || instruments[kv.Key - 1].IsPerNoteFilter))
                .OrderByDescending(kv => kv.Value.UsageCount)
                .ThenBy(kv => kv.Key)
                .ToList();

            if (filteredPrimaries.Count > 0)
            {
                const int SafeTwinCeiling = Gt2Constants.MaxInstruments - 4;
                int freeSlots = Math.Max(0, SafeTwinCeiling - instruments.Count);
                // Share dry twins per (EntryId, Register) when slots are tighter than filtered primaries.
                bool shareByRegister = filteredPrimaries.Count > freeSlots;
                var sharedDryCache = new Dictionary<(string EntryId, string Register), (int DryId, float DryLoss)>();

                foreach (var (filtInstId, meta) in filteredPrimaries)
                {
                    var drySel = SidFontStack.SelectBestTier(
                        meta.Resolved.Cell,
                        availableVoices: 1,
                        chipModels,
                        filterAllowed: false,
                        maxWtRows: maxWtRows,
                        preferredTierKind: SidFontTierKinds.Dry1v);
                    if (drySel is null || drySel.Tier.NeedsFilter || drySel.Tier.Layers.Count == 0)
                        continue;

                    var shareKey = (meta.Resolved.Entry.Id, meta.Resolved.Cell.Register);
                    int dryId;
                    float dryLoss;
                    if (shareByRegister && sharedDryCache.TryGetValue(shareKey, out var cachedDry))
                    {
                        dryId = cachedDry.DryId;
                        dryLoss = cachedDry.DryLoss;
                    }
                    else
                    {
                        if (instruments.Count >= SafeTwinCeiling)
                        {
                            if (sharedDryCache.TryGetValue(shareKey, out var fallbackCached))
                            {
                                dryId = fallbackCached.DryId;
                                dryLoss = fallbackCached.DryLoss;
                            }
                            else
                            {
                                continue;
                            }
                        }
                        else
                        {
                            int? expDryId = ExportResolvedTier(meta.Resolved, drySel, meta.FallbackLabel, meta.Pitch);
                            if (expDryId is not { } dId || dId < 1 || dId > instruments.Count)
                                continue;
                            if (instruments[dId - 1].FtPtr != 0 || instruments[dId - 1].IsPerNoteFilter)
                                continue;
                            dryId = dId;
                            dryLoss = drySel.Tier.Loss;
                            sharedDryCache.TryAdd(shareKey, (dryId, dryLoss));
                        }
                    }

                    double depCost = Math.Clamp((double)(dryLoss - meta.Tier.Loss), 0.15, 4.0);
                    dryTwinMap[filtInstId] = new Stage3Fx.DryTwinFallback(dryId, depCost);
                }
            }
        }

        // 4. Post-resolution filter alignment & song-calibrated LUFS profiling
        var postOpt = SidFontPostOptimizer.Optimize(
            request,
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
            percInstMap);
        chipAffinityMap = postOpt.ChipAffinityMap ?? chipAffinityMap;
        sectionFtPtrs = postOpt.SectionFtPtrs ?? sectionFtPtrs;
        sectionFtPtrsByChip = postOpt.SectionFtPtrsByChip ?? sectionFtPtrsByChip;

        if (exportedTierCache.Count > 0 || percInstMap.Count > 0)
        {
            string tiersTag = tierKindsUsed.Count > 0 ? string.Join(",", tierKindsUsed) : "none";
            _log?.Invoke($"  [SidFont] Resolved {matchedEventIds.Count}/{request.ActiveCleanEvents.Count} melodic events ({exportedTierCache.Count} instruments, {dryTwinMap.Count} dry twins), {matchedPercNotes.Count} drum notes [tiers={tiersTag}]");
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
        };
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
                bool is6581 = string.Equals(layer.Chip, "6581", StringComparison.OrdinalIgnoreCase);
                return LoudnessProfiler.MeasureGenomeProfile(in g, in f, is6581, multispeed);
            }
            catch
            {
                // Fall back to metadata-derived LUFS entry if native render is unavailable.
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
