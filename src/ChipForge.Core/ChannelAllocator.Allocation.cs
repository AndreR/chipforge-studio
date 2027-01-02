namespace ChipForge.Core;

public static partial class ChannelAllocator
{
    public static AllocationResult AllocateThreeChannels(
        IReadOnlyList<QuantizedEvent> quantizedEvents,
        int totalRows,
        bool autotune = false,
        double secPerRow = 0.08,
        string sidModel = "8580",
        int barRows = 16,
        int? autotuneMaxClusters = null,
        IAutotuneHook? autotuneHook = null,
        AutotuneResult? autotuneCache = null,
        int multispeed = 1,
        bool? reverb = null,
        int? maxRamBytes = null,
        bool returnSounding = false,
        string voiceAlloc = "auto",
        double brightness = 0.0,
        string filterRouting = "auto",
        string audibilityMode = "conservative",
        int numSids = 1,
        IEnumerable<string>? sidModels = null,
        string stereoStage = "orchestral",
        bool layering = true,
        bool allowClassicFallback = true,
        IReadOnlyList<InstrumentDef>? preseededInstruments = null,
        IReadOnlyDictionary<int, IReadOnlyList<(byte Wave, byte Note)>>? preseededWavetables = null,
        bool isNtsc = false,
        bool noMasterVol = false,
        ArpeggioPolicy arpeggioPolicy = ArpeggioPolicy.Auto) =>
        AllocateChannels(
            quantizedEvents, totalRows, autotune, secPerRow, sidModel, barRows,
            autotuneMaxClusters, autotuneHook, autotuneCache, multispeed, reverb,
            maxRamBytes, returnSounding, voiceAlloc, brightness, filterRouting,
            audibilityMode, numSids, sidModels, stereoStage, layering, allowClassicFallback, preseededInstruments, preseededWavetables, isNtsc, noMasterVol, arpeggioPolicy);

    public static AllocationResult AllocateChannels(
        IReadOnlyList<QuantizedEvent> quantizedEvents,
        int totalRows,
        bool autotune = false,
        double secPerRow = 0.08,
        string sidModel = "8580",
        int barRows = 16,
        int? autotuneMaxClusters = null,
        IAutotuneHook? autotuneHook = null,
        AutotuneResult? autotuneCache = null,
        int multispeed = 1,
        bool? reverb = null,
        int? maxRamBytes = null,
        bool returnSounding = false,
        string voiceAlloc = "auto",
        double brightness = 0.0,
        string filterRouting = "auto",
        string audibilityMode = "conservative",
        int numSids = 1,
        IEnumerable<string>? sidModels = null,
        string stereoStage = "orchestral",
        bool layering = true,
        bool allowClassicFallback = true,
        IReadOnlyList<InstrumentDef>? preseededInstruments = null,
        IReadOnlyDictionary<int, IReadOnlyList<(byte Wave, byte Note)>>? preseededWavetables = null,
        bool isNtsc = false,
        bool noMasterVol = false,
        ArpeggioPolicy arpeggioPolicy = ArpeggioPolicy.Auto)
    {
        numSids = Math.Max(1, Math.Min(3, numSids));
        int numCh = numSids * 3;
        string[] chipModels = DualSid.ResolveSidModels(sidModel, numSids, sidModels);
        sidModel = chipModels[0];
        int[] allChTuple = Enumerable.Range(0, numCh).ToArray();
        barRows = Math.Max(4, barRows > 0 ? barRows : 16);

        var (cleanEvents, percEvents) = DeduplicateQuantizedEvents(quantizedEvents, numSids);
        cleanEvents = StripOctaveDoublings(cleanEvents, totalRows, numSids);

        var allProgs = cleanEvents.Select(ev => ev.Prog).ToHashSet();
        bool homogeneousEnsemble = allProgs.Count == 1;

        cleanEvents = ClassifyTrackRolesAndPinChannels(cleanEvents, totalRows, barRows, secPerRow, numSids);

        var rowActive = new List<QuantizedEvent>[totalRows];
        for (int r = 0; r < totalRows; r++)
            rowActive[r] = [];
        for (int evId = 0; evId < cleanEvents.Count; evId++)
        {
            var ev = cleanEvents[evId];
            ev.Id = evId;
            int rEnd = Math.Min(totalRows, ev.R1);
            for (int r = Math.Max(0, ev.R0); r < rEnd; r++)
                rowActive[r].Add(ev);
        }

        Stage2Percussion.ApplyKthPhraseDynamics(cleanEvents, barRows);

        static bool IsAcousticGentleProg(int p) => p is >= 0 and <= 7 or 24 or 25 or 46 or 48 or 49;
        static bool ShouldUseOneShotGentleRoll(
            ArpeggioPolicy policy,
            bool hasExplicitRoll,
            bool allAcousticGentle,
            double secPerRowVal,
            double avgDynVal)
        {
            if (hasExplicitRoll) return true;
            return policy switch
            {
                ArpeggioPolicy.PianoNatural or ArpeggioPolicy.RollOnly => true,
                ArpeggioPolicy.ClassicC64 or ArpeggioPolicy.Off => false,
                _ => allAcousticGentle && (secPerRowVal >= 0.085 || avgDynVal <= 0.78),
            };
        }

        double msAlloc = multispeed == 0 ? 0.5 : Math.Max(1, multispeed);
        int defChordStepF = Math.Max(2, Math.Min(64, MusicMath.RoundToInt(1.0 * msAlloc)));
        var chordCounter = new Dictionary<(string IvsKey, InstrumentFamily Fam, int StepF), (ChordSpec Spec, int Count)>();
        var rowChordSpec = new (int BaseP, int[] Ivs, InstrumentFamily Fam, int StepF, int CR0, int CR1, double CDyn, HashSet<int> AbsIds, bool IsOneShotRoll)?[totalRows];

        foreach (var ev in cleanEvents)
        {
            if (ev.PadChordIvs is { Count: > 0 } padIvs && ev.R0 < totalRows && arpeggioPolicy != ArpeggioPolicy.Off)
            {
                bool hasPadRoll = ev.RollStepFrames is not null;
                if (arpeggioPolicy == ArpeggioPolicy.RollOnly && !hasPadRoll)
                    continue;
                InstrumentFamily fam = SidTables.GetInstrumentFamily(ev.Progs);
                int[] ivsArr = [.. padIvs];
                bool isOneShotPad = ShouldUseOneShotGentleRoll(
                    arpeggioPolicy, hasPadRoll, ev.Progs.All(IsAcousticGentleProg), secPerRow, ev.Dyn);
                int gentlePadStepF = Math.Clamp(MusicMath.RoundToInt(Math.Max(2.0, msAlloc * (secPerRow >= 0.12 ? 3.0 : 2.0))), 2, 10);
                int stepF = ev.RollStepFrames ?? (isOneShotPad ? gentlePadStepF : defChordStepF);
                string ivsKey = string.Join(",", ivsArr);
                var ck = (ivsKey, fam, stepF);
                chordCounter[ck] = chordCounter.TryGetValue(ck, out var cur)
                    ? (cur.Spec, cur.Count + 1)
                    : (new ChordSpec(ivsArr, fam, stepF), 1);
                rowChordSpec[ev.R0] = (ev.Pitch, ivsArr, fam, stepF, ev.R0, ev.R1, ev.Dyn, [ev.Id], isOneShotPad);
            }
        }

        for (int r = 0; r < totalRows; r++)
        {
            var acts = rowActive[r];
            if (acts.Count == 0)
                continue;

            int melodicCap = numCh - ((numCh >= 9 && percEvents.Count >= 8) ? 1 : 0);
            var byPitch = new Dictionary<(int? PrefCh, int Pitch, int Prog, int ForcedInst), QuantizedEvent>();
            foreach (var ev in acts)
            {
                int progK = acts.Count <= melodicCap ? ev.Prog : 0;
                var p = (ev.PrefCh, ev.Pitch, progK, ev.ForcedInst ?? 0);
                if (!byPitch.TryGetValue(p, out var cur) ||
                    (ev.R0, ev.Prio, ev.R1).CompareTo((cur.R0, cur.Prio, cur.R1)) > 0)
                {
                    byPitch[p] = ev;
                }
            }

            var distinct = byPitch.Values
                .OrderByDescending(x => x.Pitch)
                .ThenByDescending(x => x.Prio)
                .ToList();
            rowActive[r] = distinct;
            int chordBundleMinV = numCh <= 3 ? 3 : (melodicCap + 1);
            List<QuantizedEvent>? trackLocalPluckChord = null;
            if (numCh > 3 && distinct.Count > melodicCap && rowChordSpec[r] is null)
            {
                trackLocalPluckChord = distinct
                    .Where(e => e.R0 == r && e.PrefCh is not (0 or 2))
                    .GroupBy(e => e.Trk)
                    .Where(g => g.Count() >= 3
                        && SidTables.GetInstrumentFamily(g.SelectMany(x => x.Progs).ToHashSet()) == InstrumentFamily.Pluck)
                    .OrderByDescending(g => g.Count())
                    .FirstOrDefault()
                    ?.OrderBy(x => x.Pitch)
                    .ToList();
            }
            if ((distinct.Count >= chordBundleMinV || trackLocalPluckChord is not null) && rowChordSpec[r] is null)
            {
                List<QuantizedEvent> midNew;
                if (trackLocalPluckChord is not null)
                {
                    midNew = trackLocalPluckChord;
                }
                else
                {
                    var innerPool = distinct[^1].PrefCh == 1 ? distinct.Skip(1).ToList() : distinct.Skip(1).SkipLast(1).ToList();
                    var middle = innerPool.Where(e => e.PrefCh is not (0 or 2)).OrderBy(x => x.Pitch).ToList();
                    if (middle.Count < 2 && distinct.Count >= 4)
                        middle = distinct.Skip(1).SkipLast(1).Where(e => e.PrefCh != 0).OrderBy(x => x.Pitch).ToList();
                    midNew = middle.Where(mv => mv.R0 == r).ToList();
                }

                // Simultaneous 3+-note track-local pluck chord strums are NOT monophonic 16th-note runs.
                bool hasActive1RowRun = trackLocalPluckChord is null && midNew.Any(mv =>
                    (mv.R1 - mv.R0) <= 1 &&
                    new[] { r - 1, r + 1 }.Any(rAdj =>
                        rAdj >= 0 && rAdj < totalRows &&
                        rowActive[rAdj].Any(eAdj => eAdj.Trk == mv.Trk && eAdj.R0 == rAdj && (eAdj.R1 - eAdj.R0) <= 2)));

                if (midNew.Count >= 2 && !hasActive1RowRun)
                {
                    int baseP = midNew[0].Pitch;
                    var allMidProgs = midNew.SelectMany(mv => mv.Progs).ToHashSet();
                    InstrumentFamily fam = SidTables.GetInstrumentFamily(allMidProgs);
                    bool sameMidTrk = midNew.Select(mv => mv.Trk).Distinct().Count() == 1;
                    bool allowArpBundle = fam == InstrumentFamily.Pluck;
                    // Allow standard guitar low-E2 (MIDI 40, 82 Hz) voicings for simultaneous 3+-note pluck chords
                    // without pulling bass lines into cross-track arpeggio bundles.
                    int minChordBase = trackLocalPluckChord is not null
                        ? 40
                        : ((sameMidTrk || midNew.All(mv => mv.PrefCh == 1)) ? 48 : 55);
                    if (baseP >= minChordBase && allowArpBundle)
                    {
                        var ivs = new List<int> { 0 };
                        foreach (var mv in midNew.Skip(1))
                        {
                            int? folded = FoldChordInterval(mv.Pitch - baseP);
                            if (folded is { } fVal && !ivs.Contains(fVal))
                                ivs.Add(fVal);
                            if (ivs.Count == 3)
                                break;
                        }
                        if (ivs.Count >= 2 && arpeggioPolicy != ArpeggioPolicy.Off)
                        {
                            int? rollStep = midNew.Select(mv => mv.RollStepFrames).FirstOrDefault(x => x is not null);
                            if (arpeggioPolicy == ArpeggioPolicy.RollOnly && rollStep is null)
                                continue;
                            int[] ivsArr = [0, .. ivs.Skip(1).OrderBy(x => x)];
                            double avgMidDyn = midNew.Average(mv => mv.Dyn);
                            bool useGentleRoll = ShouldUseOneShotGentleRoll(
                                arpeggioPolicy, rollStep is not null, allMidProgs.All(IsAcousticGentleProg), secPerRow, avgMidDyn);
                            int gentleStepF = Math.Clamp(MusicMath.RoundToInt(Math.Max(2.0, msAlloc * (secPerRow >= 0.12 ? 3.0 : 2.0))), 2, 10);
                            int stepF = rollStep ?? (useGentleRoll ? gentleStepF : defChordStepF);
                            int chordDurR = Math.Max(1, midNew.Max(mv => mv.R1) - r);
                            double availGateS = Math.Max(0.040, chordDurR * secPerRow - 0.035);
                            double baseFps = isNtsc ? GmPrograms.NtscFps : GmPrograms.PalFps;
                            int maxFitF = Math.Max(2, (int)((availGateS * 0.35 * (baseFps * msAlloc)) / Math.Max(1, ivsArr.Length - 1)));
                            stepF = Math.Min(stepF, maxFitF);
                            string ivsKey = string.Join(",", ivsArr);
                            var ck = (ivsKey, fam, stepF);
                            chordCounter[ck] = chordCounter.TryGetValue(ck, out var cur)
                                ? (cur.Spec, cur.Count + 1)
                                : (new ChordSpec(ivsArr, fam, stepF), 1);
                            rowChordSpec[r] = (baseP, ivsArr, fam, stepF, r, midNew.Max(mv => mv.R1), avgMidDyn, midNew.Select(mv => mv.Id).ToHashSet(), useGentleRoll);
                        }
                    }
                }
            }
        }

        var topChords = chordCounter.Values
            .OrderByDescending(x => x.Count)
            .Take(16)
            .Select(x => x.Spec)
            .ToList();

        var buildRes = allowClassicFallback
            ? SidTables.BuildTablesAndInstruments(topChords, sidModel, multispeed)
            : SidTables.BuildMinimalFxTables(multispeed);
        var instruments = buildRes.Instruments;
        var chordInstMap = buildRes.ChordInstMap;
        var tables = buildRes.Tables;
        var fxPtrs = buildRes.FxPtrs;
        var gapPlaceholderIds = new HashSet<int>();
        if (preseededInstruments is { Count: > 0 })
        {
            foreach (var p in preseededInstruments)
            {
                var clone = p.Clone();
                while (instruments.Count < clone.Id)
                {
                    int gapId = instruments.Count + 1;
                    instruments.Add(new InstrumentDef { Id = gapId, Name = $"Slot #{gapId:D2}" });
                    gapPlaceholderIds.Add(gapId);
                }
                gapPlaceholderIds.Remove(clone.Id);
                if (preseededWavetables is not null
                    && preseededWavetables.TryGetValue(clone.Id, out var wt)
                    && wt.Count > 0)
                {
                    int startPtr = tables.WtL.Count + 1;
                    foreach (var (w, n) in wt)
                    {
                        if (w == Gt2Constants.TableEndJump)
                        {
                            int target = n > 0 ? startPtr + n - 1 : 0;
                            tables.AppendWtJump(target);
                        }
                        else if (w == 0xF8)
                        {
                            int target = n > 0 ? startPtr + n - 1 : 0;
                            tables.WtL.Add(0xF8);
                            tables.WtR.Add(target is > 0 and <= Gt2Constants.MaxTableRows ? (byte)target : (byte)0x00);
                            if (target > 0)
                                tables.WtJumpTargets[tables.WtL.Count] = target;
                        }
                        else
                        {
                            tables.WtL.Add(w);
                            tables.WtR.Add(n);
                        }
                    }
                    clone.WtPtr = startPtr;
                }
                instruments[clone.Id - 1] = clone;
            }
        }

        var activeCleanEvents = cleanEvents.Where(e => e.R1 > e.R0).ToList();
        if (numSids >= 2)
            DualSid.AssignDualSidRoles(activeCleanEvents, numSids);

        var songLufsProfile = new Dictionary<string, LoudnessProfileEntry>(MidiParser.GetLoudnessProfile(sidModel), StringComparer.Ordinal);

        InstrumentDef? classicSlot1BeforeHook = allowClassicFallback && instruments.Count > 0 ? instruments[0] : null;
        int classicCountBeforeHook = instruments.Count;

        var prep = PrepareAutotuneContext(
            activeCleanEvents, instruments, tables, fxPtrs, songLufsProfile,
            secPerRow, sidModel, barRows, multispeed, brightness, filterRouting,
            percEvents, numSids, chipModels, stereoStage, layering, maxRamBytes,
            autotune, autotuneMaxClusters, autotuneHook, autotuneCache, noMasterVol,
            allowClassicFallback);

        // If an autotune hook (e.g. MixOverlayAutotuneHook) replaced/cleared the classic 1..72 bank,
        // hardcoded classic IDs no longer exist at those slots and must not collide with overlay slots.
        bool classicBankReplaced = allowClassicFallback
            && (instruments.Count < classicCountBeforeHook
                || (classicSlot1BeforeHook is not null && (instruments.Count == 0 || !ReferenceEquals(instruments[0], classicSlot1BeforeHook))));
        bool effectiveClassicFallback = allowClassicFallback && !classicBankReplaced;
        if (classicBankReplaced)
        {
            chordInstMap.Clear();
            prep.CantabileSlurInsts.RemoveWhere(id =>
                id < 1 || id > instruments.Count || !instruments[id - 1].IsAutotunedMelodic);
            for (int gi = 0; gi < instruments.Count; gi++)
            {
                if (instruments[gi].WtPtr == 0 && instruments[gi].Name.StartsWith("Slot #", StringComparison.Ordinal))
                    gapPlaceholderIds.Add(instruments[gi].Id);
            }
        }

        var autotuneRes = prep.AutotuneRes;
        var cantabileSlurInsts = prep.CantabileSlurInsts;
        var instMaxWtRel = prep.InstMaxWtRel;
        var autotuneSecs = prep.AutotuneSecs;
        var chipAffinityMap = prep.ChipAffinityMap;
        int percReservedCh = prep.PercReservedCh;
        bool[]? ch7DrumDemand = prep.Ch7DrumDemand;
        bool SpanHasCh7DrumDemand(int r0, int r1)
        {
            if (ch7DrumDemand is null || ch7DrumDemand.Length == 0)
                return false;
            int endR = Math.Max(r0 + 1, r1);
            if (r0 >= ch7DrumDemand.Length || endR <= 0)
                return false;
            int lo = Math.Clamp(r0, 0, ch7DrumDemand.Length - 1);
            int hi = Math.Clamp(endR, lo + 1, ch7DrumDemand.Length);
            for (int rr = lo; rr < hi; rr++)
            {
                if (ch7DrumDemand[rr])
                    return true;
            }
            return false;
        }
        var secMaskById = prep.SecMaskById;
        var secMaskByChipId = prep.SecMaskByChipId;
        var quietDropSpansByChip = new List<(int R0, int R1)>[numSids];
        bool hasAnyQuietDropSpans = false;
        if (autotune && numSids >= 2 && autotuneRes?.ChipMasterVolTimeline is { Count: > 0 } mvInit)
        {
            for (int ci = 0; ci < numSids; ci++)
            {
                var cEntries = mvInit
                    .Where(kv => kv.Key.ChipIdx == ci && kv.Key.Row >= 0 && kv.Key.Row < totalRows)
                    .OrderBy(kv => kv.Key.Row)
                    .ToList();
                if (cEntries.Count == 0)
                    continue;
                int dropStart = -1;
                foreach (var ((_, row), vol) in cEntries)
                {
                    if (vol < 15)
                    {
                        if (dropStart < 0)
                            dropStart = row;
                    }
                    else if (dropStart >= 0)
                    {
                        (quietDropSpansByChip[ci] ??= []).Add((dropStart, Math.Max(dropStart + 1, row)));
                        hasAnyQuietDropSpans = true;
                        dropStart = -1;
                    }
                }
                if (dropStart >= 0)
                {
                    (quietDropSpansByChip[ci] ??= []).Add((dropStart, Math.Max(dropStart + 1, totalRows)));
                    hasAnyQuietDropSpans = true;
                }
            }
        }
        bool HasActiveMasterVolDrop(int chipIdx, int r0, int r1)
        {
            if (!hasAnyQuietDropSpans || chipIdx < 0 || chipIdx >= numSids)
                return false;
            var spans = quietDropSpansByChip[chipIdx];
            if (spans is null || spans.Count == 0)
                return false;
            int endR = Math.Max(r0 + 1, r1);
            for (int i = 0; i < spans.Count; i++)
            {
                if (spans[i].R1 <= r0)
                    continue;
                if (spans[i].R0 >= endR)
                    break;
                return true;
            }
            return false;
        }
        bool IsCrossBusForbidden(int srcChip, int dstChip, int r0, int r1) =>
            hasAnyQuietDropSpans && srcChip != dstChip
            && (HasActiveMasterVolDrop(srcChip, r0, r1) || HasActiveMasterVolDrop(dstChip, r0, r1));

        int stPortaMed = fxPtrs["porta_med"];
        int stPortaFast = fxPtrs["porta_fast"];
        int stPortaExpr = fxPtrs["porta_expr"];
        int stDetune = fxPtrs["detune"];
        int stVibExpr = fxPtrs["vib_expr"];

        var autotunedChordCache = new Dictionary<(int BaseInstId, string IvsKey, int StepF, bool IsOneShot), int>();
        int maxAutotunedChords = Math.Max(12, topChords.Count + 4);

        int GetSecId(int rIdx) => GetSectionId(autotuneSecs, rIdx);

        (int InstId, int? TunedInst) ResolveInstForEv(QuantizedEvent evCand, int chCand, int secIdVal, int fluteCntVal, bool isTuttiVal)
        {
            var res = ResolveInstForEvent(evCand, chCand, secIdVal, fluteCntVal, isTuttiVal, autotuneRes, secPerRow, homogeneousEnsemble, effectiveClassicFallback, instruments);
            if (!effectiveClassicFallback)
                return (res.InstId >= 1 && res.InstId <= instruments.Count && !gapPlaceholderIds.Contains(res.InstId)) ? res : (0, null);
            if (res.InstId < 1 || res.InstId > instruments.Count)
                return (Math.Clamp(res.InstId, 1, instruments.Count), res.TunedInst is { } ti ? Math.Clamp(ti, 1, instruments.Count) : null);
            return res;
        }

        // In .sidfont/autotune mode without classic fallback, strip events that cannot resolve to any
        // instrument BEFORE voice-count/tutti/chord/spillover analysis so missing entries (already
        // warned by SidFontAutotuneHook) never reserve channels or distort polyphony regardless of priority.
        if (!effectiveClassicFallback && autotuneHook is not null)
        {
            var unresolvedIds = new HashSet<int>();
            foreach (var ev in activeCleanEvents)
            {
                int secId0 = GetSecId(ev.R0);
                bool anyResolved = false;
                for (int cCheck = 0; cCheck < numCh; cCheck++)
                {
                    if (ResolveInstForEv(ev, cCheck, secId0, 0, false).InstId > 0)
                    {
                        anyResolved = true;
                        break;
                    }
                }
                if (!anyResolved)
                    unresolvedIds.Add(ev.Id);
            }
            if (unresolvedIds.Count > 0)
            {
                for (int rIdx = 0; rIdx < totalRows; rIdx++)
                {
                    if (rowActive[rIdx].Count > 0)
                        rowActive[rIdx].RemoveAll(e => unresolvedIds.Contains(e.Id));
                    if (rowChordSpec[rIdx] is { } csR && csR.AbsIds.Overlaps(unresolvedIds))
                        rowChordSpec[rIdx] = null;
                }
            }
        }

        var phraseMaxVoices = new int[totalRows];
        for (int r = 0; r < totalRows; r++)
        {
            int w0 = Math.Max(0, r - 8);
            int w1 = Math.Min(totalRows, r + 12);
            int mx = 0;
            for (int k = w0; k < w1; k++)
            {
                if (rowActive[k].Count > mx)
                    mx = rowActive[k].Count;
            }
            phraseMaxVoices[r] = mx;
        }

        // Bar-wise stream role locking & time-dependent prominence model
        var barTuttiMap = new Dictionary<int, bool>();
        var barPrimaryBassTrk = new Dictionary<int, int>();
        int numBars = (totalRows + barRows - 1) / barRows;
        bool prevTutti = false;

        for (int bIdx = 0; bIdx < numBars; bIdx++)
        {
            int bR0 = bIdx * barRows;
            int bR1 = Math.Min(totalRows, bR0 + barRows);
            var seenBIds = new HashSet<int>();
            var bEvs = new List<QuantizedEvent>();
            for (int rk = bR0; rk < bR1; rk++)
            {
                foreach (var e in rowActive[rk])
                {
                    if (seenBIds.Add(e.Id))
                        bEvs.Add(e);
                }
            }
            if (bEvs.Count == 0)
            {
                barTuttiMap[bIdx] = prevTutti;
                continue;
            }

            int maxVBar = 0;
            int loudRows = 0;
            for (int rk = bR0; rk < bR1; rk++)
            {
                if (rowActive[rk].Count > maxVBar)
                    maxVBar = rowActive[rk].Count;
                if (rowActive[rk].Count >= 4 && rowActive[rk].Count(e => e.Dyn >= 0.76) >= 3)
                    loudRows++;
            }
            if (maxVBar >= 5 && loudRows >= 4)
                prevTutti = true;
            else if (maxVBar <= 3 || loudRows == 0)
                prevTutti = false;
            barTuttiMap[bIdx] = prevTutti;

            var bassCandsByTrk = new Dictionary<int, List<QuantizedEvent>>();
            foreach (var e in bEvs)
            {
                if (e.LockCh is null && e.PrefCh == 2 && e.Pitch >= 55 &&
                    bEvs.Any(o => !ReferenceEquals(o, e) && o.Pitch < 55 && o.R0 < e.R1 && o.R1 > e.R0))
                {
                    e.PrefCh = 1;
                    e.Prio = Math.Min(e.Prio, 8);
                }
                else if (!(e.LockCh is not null && e.PrefCh == 1) &&
                         (e.Pitch < 55 || e.PrefCh == 2) &&
                         (e.PrefCh is 2 or null || (e.PrefCh == 1 && e.Pitch < 50)))
                {
                    if (!bassCandsByTrk.TryGetValue(e.Trk, out var bList))
                    {
                        bList = [];
                        bassCandsByTrk[e.Trk] = bList;
                    }
                    bList.Add(e);
                }
            }

            if (bassCandsByTrk.Count > 0)
            {
                int primBTrk = bassCandsByTrk.Keys
                    .OrderBy(tId =>
                    {
                        var tEs = bassCandsByTrk[tId];
                        bool isExplicitB = tEs.Any(x => GmPrograms.Cellos.Contains(x.Prog) || GmPrograms.BassLute.Contains(x.Prog) || GmPrograms.Dulzian.Contains(x.Prog));
                        return isExplicitB ? 0 : 1;
                    })
                    .ThenBy(tId => MusicMath.Round(bassCandsByTrk[tId].Average(x => x.Pitch), 1))
                    .ThenByDescending(tId => bassCandsByTrk[tId].Count)
                    .First();
                barPrimaryBassTrk[bIdx] = primBTrk;

                foreach (var (tId, tEs) in bassCandsByTrk)
                {
                    if (tId != primBTrk)
                    {
                        foreach (var e in tEs)
                        {
                            if (e.LockCh is null && e.Pitch >= 46 &&
                                bassCandsByTrk[primBTrk].Any(pbE => pbE.R0 < e.R1 && pbE.R1 > e.R0))
                            {
                                e.PrefCh = 1;
                                e.Prio = Math.Min(e.Prio, 6);
                            }
                        }
                    }
                }
            }
        }

        var lockedBassInst = new Dictionary<(int Trk, bool IsTutti, int SecId, bool IsShort), int>();

        // Channel 2 activation & hysteresis
        var ch2Active = new bool[totalRows];
        bool c2State = false;
        for (int r = 0; r < totalRows; r++)
        {
            int cnt = rowActive[r].Count;
            bool hasCh2Pref = rowActive[r].Any(e =>
                e.PrefCh == 2 || (cnt >= 2 && e.PrefCh == 1 && e.LockCh is null && e.Pitch <= 52));
            bool lookahead3V = false;
            int laEnd = Math.Min(totalRows, r + 16);
            for (int k = r; k < laEnd; k++)
            {
                if (rowActive[k].Count >= 3)
                {
                    lookahead3V = true;
                    break;
                }
            }
            if (cnt >= 3 || hasCh2Pref || lookahead3V)
            {
                c2State = true;
            }
            else if (c2State)
            {
                int wEnd = Math.Min(totalRows, r + 32);
                bool allSimple = true;
                for (int k = r; k < wEnd; k++)
                {
                    if (rowActive[k].Count > 2 || rowActive[k].Any(e => e.PrefCh == 2))
                    {
                        allSimple = false;
                        break;
                    }
                }
                if (allSimple)
                    c2State = false;
            }
            ch2Active[r] = c2State;
        }

        var chRows = new TrackerRow[numCh][];
        var chActiveEv = new QuantizedEvent?[numCh][];
        var bundledChordNoteCounts = new Dictionary<QuantizedEvent, int>(ReferenceEqualityComparer.Instance);
        var chPitchAt = new int[numCh][];
        var chR0At = new int[numCh][];
        var chInstAt = new int[numCh][];
        for (int c = 0; c < numCh; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            Array.Fill(chRows[c], TrackerRow.Empty);
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            chPitchAt[c] = new int[totalRows];
            chR0At[c] = new int[totalRows];
            chInstAt[c] = new int[totalRows];
        }

        string effVoiceAlloc = voiceAlloc == "auto" ? (maxRamBytes is not null ? "fixed" : "poly") : voiceAlloc;
        var chReleaseEnd = new int[numCh];
        bool[][]? chTailRing = effVoiceAlloc == "poly" ? new bool[numCh][] : null;
        if (chTailRing is not null)
        {
            for (int c = 0; c < numCh; c++)
                chTailRing[c] = new bool[totalRows];
        }
        int polySpillCount = 0;
        var droppedAtRow = new List<QuantizedEvent>[totalRows];
        for (int r = 0; r < totalRows; r++)
            droppedAtRow[r] = [];

        var curEvId = new int?[numCh];
        var curEvObj = new QuantizedEvent?[numCh];
        var curEnd = new int[numCh];
        var curR0 = new int[numCh];
        var curGtNote = new int[numCh];
        var curSoundingInst = new int[numCh];
        var curSoundingAd = new byte[numCh];
        var curSoundingSr = new byte[numCh];
        var curSoundingHasAdSr = new bool[numCh];
        var chHasWrittenInst = new bool[numCh];
        var curSlurRows = new int[numCh];
        var curSlurNotes = new int[numCh];
        var srCloneCache = new Dictionary<(int Inst, byte SoftAd, byte SrArg), int>();
        var usedInstSet = new HashSet<int>();
        var silentRows = new int[numCh];
        Array.Fill(silentRows, 999);
        var lastPlayedEv = new QuantizedEvent?[numCh];
        var echoStepCnt = new int[numCh];
        int lastLeadInstCh0 = 0;
        int? lastLeadPitchCh0 = null;
        double lastLeadDynCh0 = 1.0;
        int lastLeadRCh0 = -999;
        var evAssignedCh = new Dictionary<int, int?>();

        void MarkReleaseTail(int chIdx, int startR)
        {
            if (effVoiceAlloc != "poly" || chTailRing is null)
                return;
            int insC = curSoundingInst[chIdx];
            if (insC < 1 || insC > instruments.Count || instruments[insC - 1].IsUnpitchedPerc)
                return;
            int bR = instruments[insC - 1].BaseR;
            if (bR < 7)
                return;
            double tailSec = Math.Min(1.2, Stage3Fx.SidRelSecTable[Math.Min(15, bR)] * 0.45);
            int tailRows = Math.Max(1, Math.Min(12, MusicMath.RoundToInt(tailSec / Math.Max(0.02, secPerRow))));
            int endT = Math.Min(totalRows, startR + tailRows);
            chReleaseEnd[chIdx] = Math.Max(chReleaseEnd[chIdx], endT);
            for (int kt = startR; kt < endT; kt++)
                chTailRing[chIdx][kt] = true;
        }

        void ClearReleaseTail(int chIdx, int startR)
        {
            if (effVoiceAlloc == "poly" && chTailRing is not null && chReleaseEnd[chIdx] > startR)
            {
                int endK = Math.Min(totalRows, chReleaseEnd[chIdx]);
                for (int kt = startR; kt < endK; kt++)
                    chTailRing[chIdx][kt] = false;
            }
            chReleaseEnd[chIdx] = 0;
        }

        for (int r = 0; r < totalRows; r++)
        {
            var distinct = rowActive[r];
            var prevEndedObj = new QuantizedEvent?[numCh];
            var prevEndedEnd = new int[numCh];
            var prevEndedAd = new byte[numCh];
            var prevEndedSr = new byte[numCh];
            var prevEndedHasAdSr = new bool[numCh];
            for (int ch = 0; ch < numCh; ch++)
            {
                if (curEvId[ch] is not null && r >= curEnd[ch])
                {
                    MarkReleaseTail(ch, r);
                    prevEndedObj[ch] = curEvObj[ch];
                    prevEndedEnd[ch] = curEnd[ch];
                    prevEndedAd[ch] = curSoundingAd[ch];
                    prevEndedSr[ch] = curSoundingSr[ch];
                    prevEndedHasAdSr[ch] = curSoundingHasAdSr[ch];
                    curEvId[ch] = null;
                    curEvObj[ch] = null;
                    curR0[ch] = 0;
                    curGtNote[ch] = 0;
                    curSoundingAd[ch] = 0;
                    curSoundingSr[ch] = 0;
                    curSoundingHasAdSr[ch] = false;
                }
            }

            if (distinct.Count == 0)
            {
                for (int ch = 0; ch < numCh; ch++)
                {
                    if (curEvId[ch] is not null)
                        MarkReleaseTail(ch, r);
                    curEvId[ch] = null;
                    curEvObj[ch] = null;
                    curR0[ch] = 0;
                    curGtNote[ch] = 0;
                    curSoundingAd[ch] = 0;
                    curSoundingSr[ch] = 0;
                    curSoundingInst[ch] = 0;
                    curSoundingHasAdSr[ch] = false;
                    curSlurRows[ch] = 0;
                    curSlurNotes[ch] = 0;
                    if (silentRows[ch] == 0)
                        chRows[ch][r].Note = Gt2Constants.NoteKeyOff;
                    silentRows[ch]++;
                }
                continue;
            }

            var chBusy = new bool[numCh];
            for (int c = 0; c < numCh; c++)
            {
                chBusy[c] = curEvId[c] is not null;
                if (chBusy[c])
                    silentRows[c] = 0;
            }

            var unassigned = new List<QuantizedEvent>();
            foreach (var ev in distinct)
            {
                int eid = ev.Id;
                if (evAssignedCh.TryGetValue(eid, out int? assignedC))
                {
                    if (assignedC is { } ac && curEvId[ac] == eid)
                    {
                        chBusy[ac] = true;
                        silentRows[ac] = 0;
                    }
                }
                else if (ev.R0 == r)
                {
                    unassigned.Add(ev);
                }
            }

            if (unassigned.Count > 0)
            {
                _ = phraseMaxVoices[r];
                int fluteCount = distinct.Count(ev => ev.Progs.Overlaps(GmPrograms.Flutes));
                var rankOf = new Dictionary<int, int>(distinct.Count);
                for (int idx = 0; idx < distinct.Count; idx++)
                    rankOf[distinct[idx].Id] = idx;
                int nNow = distinct.Count;
                bool allowCh2 = ch2Active[r];
                bool isSectionTutti = barTuttiMap.GetValueOrDefault(MusicMath.FloorDiv(r, barRows), false);
                var cSpec = rowChordSpec[r];
                bool chordAssigned = false;

                (int Onset, int RolePrio, double Prom, int NegRk) AllocSortKey(QuantizedEvent ev)
                {
                    int rk = rankOf[ev.Id];
                    int? prefC = ev.PrefCh;
                    bool isMelody = prefC == 0 || (prefC is null && rk == 0);
                    bool isBass = prefC == 2 && ((barPrimaryBassTrk.TryGetValue(MusicMath.FloorDiv(r, barRows), out int pbT) && ev.Trk == pbT) || rk == nNow - 1);
                    bool isCh1RunCont = prefC == 1 &&
                                        (ev.R1 - ev.R0) <= 2 &&
                                        curEvObj[1] is { } c1Obj &&
                                        c1Obj.Trk == ev.Trk &&
                                        (r - curR0[1]) == 1;
                    int rolePrio = isMelody ? 3 : ((isBass || isCh1RunCont) ? 2 : 1);
                    double prom = ComputeEventProminence(ev, r, rk, nNow, barPrimaryBassTrk, barRows);
                    return (ev.R0 == r ? 1 : 0, rolePrio, MusicMath.Round(prom, 3), -rk);
                }

                double EstimateActiveVoiceEnvFrac(int chIdx)
                {
                    if (!curSoundingHasAdSr[chIdx])
                        return 1.0;
                    double elapsedSec = Math.Max(0.0, (r - curR0[chIdx]) * secPerRow);
                    int actA = (curSoundingAd[chIdx] >> 4) & 0x0F;
                    int actD = curSoundingAd[chIdx] & 0x0F;
                    int actS = (curSoundingSr[chIdx] >> 4) & 0x0F;
                    return FilterMaskAndCoherencePrimitives.EstimateSidEnvelopeLevelAtGateOff(actA, actD, actS, elapsedSec) / 255.0;
                }

                bool FilterRoutingOkForRow(int? srcCN, int dstC)
                {
                    if (!autotune || srcCN is not { } srcC || srcC < 0 || srcC >= numCh || srcC == dstC)
                        return true;
                    if (DualSid.SidChipOf(srcC) != DualSid.SidChipOf(dstC))
                        return true;
                    int chipI = DualSid.SidChipOf(srcC);
                    var smDict = secMaskByChipId.TryGetValue(chipI, out var cd) ? cd : secMaskById;
                    int sm = smDict.GetValueOrDefault(GetSecId(r), 0x07);
                    if (sm == 0x07 || sm == 0x00)
                        return true;
                    bool srcFiltered = (sm & (1 << DualSid.LocalVoiceOf(srcC))) != 0;
                    bool dstFiltered = (sm & (1 << DualSid.LocalVoiceOf(dstC))) != 0;
                    return srcFiltered == dstFiltered;
                }

                (List<int> Primary, List<int> Spill) ComputeMultiSidPrefs(QuantizedEvent prefEv, int prefRk, bool prefIsTrueBass)
                {
                    int? pCh = prefEv.PrefCh;
                    if (prefEv.LockCh is not null && pCh is { } lPc && lPc >= 0 && lPc < numCh)
                        return ([lPc], []);
                    int? affChip = null;
                    if (chipAffinityMap is not null &&
                        chipAffinityMap.TryGetValue((GetSecId(r), SidFont.SidFontPostOptimizer.BuildProgKey(prefEv)), out int acVal))
                    {
                        affChip = acVal;
                    }
                    if (affChip is { } afc && afc >= 0 && afc < numSids)
                    {
                        int ownBase = afc * 3;
                        if (percReservedCh >= 0 && ownBase + 2 == percReservedCh)
                        {
                            var localOrder = (pCh is 0 or 3 or 6 || (pCh is null && prefRk == 0)) ? (0, 1) : (1, 0);
                            return ([ownBase + localOrder.Item1], [ownBase + localOrder.Item2]);
                        }
                        (int L0, int L1, int L2) order3;
                        if (pCh is 0 or 3 or 6 || (pCh is null && prefRk == 0))
                            order3 = (0, 1, 2);
                        else if (pCh is 2 or 5 or 8 || (prefIsTrueBass && prefEv.Pitch <= 50))
                            order3 = (2, 1, 0);
                        else
                            order3 = (1, 0, 2);
                        return ([ownBase + order3.L0], [ownBase + order3.L1, ownBase + order3.L2]);
                    }
                    if (pCh == 0) return ([0], [3, 4, 1, 5, 2]);
                    if (pCh == 1) return ([1], [4, 3, 5, 0, 2]);
                    if (pCh == 2) return ([2], prefEv.Pitch >= 48 ? [5, 4, 1] : [5]);
                    if (pCh == 3) return ([3], [4, 0, 1, 5]);
                    if (pCh == 4) return ([4], [3, 5, 1, 2]);
                    if (pCh == 5) return ([5], [4, 2, 1]);
                    if (prefRk == 0) return ([0, 3, 1, 4], [5, 2]);
                    if (prefIsTrueBass && (nNow >= 3 || prefEv.Pitch <= 50)) return ([2, 5, 1, 4], [3]);
                    return ([1, 4, 3, 5, 0, 2], []);
                }

                // Decide true-poly vs chord-arpeggio ONCE per row so a single chord never splits into
                // an individual note plus a full arpeggio, and only count voices that Step 2/3a can
                // actually steal under identical reachability, priority, filter-routing, and decayed-energy checks.
                bool? rowChordCanPlayTruePoly = null;
                bool rowChordHasRoll = false;
                if (cSpec is { } csRow)
                {
                    int[] rowPool = (numSids >= 2 || allowCh2) ? allChTuple : [0, 1];
                    int rowFreeCnt = rowPool.Count(cf => cf != percReservedCh && !chBusy[cf]);
                    var chordEvsRow = unassigned.Where(u => csRow.AbsIds.Contains(u.Id)).ToList();
                    rowChordHasRoll = chordEvsRow.Any(u => u.RollStepFrames is not null);
                    bool preserveRollRow = numSids == 1 && rowChordHasRoll;
                    if (preserveRollRow || !(numSids >= 2 || allowCh2))
                    {
                        rowChordCanPlayTruePoly = false;
                    }
                    else if (unassigned.Count <= rowFreeCnt)
                    {
                        rowChordCanPlayTruePoly = true;
                    }
                    else if (chordEvsRow.Count > 0 && numSids >= 2)
                    {
                        var weakest = chordEvsRow
                            .OrderBy(u => u.Prio)
                            .ThenBy(u => u.Dyn)
                            .First();
                        int weakRk = rankOf.GetValueOrDefault(weakest.Id, 1);
                        bool weakIsTrueBass = weakest.Id == distinct[^1].Id;
                        var (weakPrim, weakSpill) = ComputeMultiSidPrefs(weakest, weakRk, weakIsTrueBass);
                        var weakReachable = new HashSet<int>(weakPrim);
                        foreach (int sc in weakSpill)
                        {
                            if (FilterRoutingOkForRow(weakest.PrefCh, sc))
                                weakReachable.Add(sc);
                        }
                        double weakProm = ComputeEventProminence(weakest, r, weakRk, nNow, barPrimaryBassTrk, barRows);
                        int barIdxRow = MusicMath.FloorDiv(r, barRows);
                        int rowStealableCnt = 0;
                        foreach (int cf in weakReachable)
                        {
                            if (cf == percReservedCh || cf < 0 || cf >= numCh || !chBusy[cf] || curEvId[cf] is null || curR0[cf] >= r)
                                continue;
                            if (curEvObj[cf] is not { } actEv || csRow.AbsIds.Contains(actEv.Id))
                                continue;
                            if (actEv.Trk != weakest.Trk)
                            {
                                if (weakest.Prio < actEv.Prio)
                                    continue;
                                if (weakest.Prio == actEv.Prio)
                                {
                                    if (weakest.Dyn <= 0.0 && actEv.Dyn > 0.0)
                                        continue;
                                    int incDur = Math.Max(1, weakest.R1 - weakest.R0);
                                    int actEnd = curEnd[cf] > 0 ? curEnd[cf] : actEv.R1;
                                    int actRem = Math.Max(0, actEnd - r);
                                    double actEffDyn = actEv.Dyn * EstimateActiveVoiceEnvFrac(cf);
                                    if (weakest.Dyn < actEffDyn * 0.85 && actRem > incDur)
                                        continue;
                                }
                            }
                            if (cf == 1 && weakest.Trk != actEv.Trk)
                            {
                                int curRk = rankOf.GetValueOrDefault(actEv.Id, 1);
                                double curProm = ComputeEventProminence(actEv, r, curRk, nNow, barPrimaryBassTrk, barRows);
                                if (weakProm + 1.5 < curProm)
                                    continue;
                            }
                            if (cf == 2 && barPrimaryBassTrk.TryGetValue(barIdxRow, out int pbTrkR) &&
                                actEv.Trk == pbTrkR && weakest.Trk != actEv.Trk)
                                continue;
                            double incAtkAmp = Math.Max(0.05, weakest.Dyn);
                            double actRemAmp = Math.Max(0.05, actEv.Dyn) * EstimateActiveVoiceEnvFrac(cf);
                            if (actRemAmp < incAtkAmp)
                                rowStealableCnt++;
                        }
                        rowChordCanPlayTruePoly = unassigned.Count <= (rowFreeCnt + rowStealableCnt);
                    }
                    else
                    {
                        rowChordCanPlayTruePoly = false;
                    }
                }

                unassigned.Sort((a, b) => AllocSortKey(b).CompareTo(AllocSortKey(a)));

                foreach (var ev in unassigned)
                {
                    int eid = ev.Id;
                    if (evAssignedCh.ContainsKey(eid))
                        continue;
                    int rk = rankOf[eid];

                    int[] freeChPool = (numSids >= 2 || allowCh2) ? allChTuple : [0, 1];
                    int freeChCnt = freeChPool.Count(cf => cf != percReservedCh && !chBusy[cf]);
                    int remUnassigned = unassigned.Count(uE => !evAssignedCh.ContainsKey(uE.Id));
                    bool preserveSingleSidRoll = numSids == 1 && ev.RollStepFrames is not null;
                    bool canPlayTruePoly = (cSpec is not null && rowChordCanPlayTruePoly is { } rcPoly)
                        ? rcPoly
                        : ((numSids >= 2 || allowCh2) && remUnassigned <= freeChCnt && !preserveSingleSidRoll);

                    bool rollOnlyBlocked = arpeggioPolicy == ArpeggioPolicy.RollOnly && !rowChordHasRoll && ev.RollStepFrames is null;
                    if (cSpec is { } cs && !chordAssigned && !canPlayTruePoly && cs.AbsIds.Contains(eid) && arpeggioPolicy != ArpeggioPolicy.Off && !rollOnlyBlocked)
                    {
                        bool allowChordAsOneShot = cs.IsOneShotRoll || rowChordHasRoll || ev.RollStepFrames is not null;
                        int arpCh = -1;
                        if (numSids == 1)
                        {
                            if (!chBusy[1] || (curEvId[1] is not null && curR0[1] < r))
                                arpCh = 1;
                        }
                        else
                        {
                            int? affChipC = null;
                            if (chipAffinityMap is not null &&
                                chipAffinityMap.TryGetValue((GetSecId(r), SidFont.SidFontPostOptimizer.BuildProgKey(ev)), out int acValC))
                            {
                                affChipC = acValC;
                            }
                            else if (ev.PrefCh is { } pCh && pCh >= 0 && pCh < numCh)
                            {
                                affChipC = pCh / 3;
                            }

                            int[] candChs = Enumerable.Range(0, numCh)
                                .Where(c => c != percReservedCh)
                                .OrderBy(c => (affChipC is { } ac && c / 3 == ac) ? 0 : 1)
                                .ThenBy(c => (c % 3) switch { 1 => 0, 0 => 1, _ => 2 })
                                .ToArray();

                            foreach (int c in candChs)
                            {
                                if (!chBusy[c]) { arpCh = c; break; }
                            }
                            if (arpCh < 0)
                            {
                                foreach (int c in candChs)
                                {
                                    if (curEvId[c] is not null && curR0[c] < r && (c % 3) != 0)
                                    {
                                        arpCh = c;
                                        break;
                                    }
                                }
                            }
                            if (arpCh < 0)
                            {
                                foreach (int c in candChs)
                                {
                                    if (curEvId[c] is not null && curR0[c] < r)
                                    {
                                        arpCh = c;
                                        break;
                                    }
                                }
                            }
                        }

                        double rowFps = (isNtsc ? GmPrograms.NtscFps : GmPrograms.PalFps) * msAlloc;
                        double chordFrames = Math.Max(1, cs.CR1 - r) * secPerRow * rowFps;
                        bool chordFitsGate = chordFrames >= Math.Max(1, cs.Ivs.Length - 1) * cs.StepF + 2;
                        if (arpCh >= 0 && chordFitsGate)
                        {
                            int? arpInst = null;
                            if (autotune)
                            {
                                int secIdC = GetSecId(r);
                                var (baseInstC, tunedInstC) = ResolveInstForEv(ev, arpCh, secIdC, fluteCount, isSectionTutti);
                                arpInst = GetAutotunedChordInst(
                                    tunedInstC ?? baseInstC, cs.Ivs, cs.StepF, msAlloc, autotune, instruments, tables,
                                    instMaxWtRel, autotunedChordCache, maxAutotunedChords,
                                    isOneShotRoll: allowChordAsOneShot);
                            }
                            if (arpInst is null && !allowChordAsOneShot)
                            {
                                string k1 = SidTables.MakeChordKey(cs.Ivs, cs.Fam, cs.StepF);
                                string k2 = SidTables.MakeChordKey(cs.Ivs, cs.Fam);
                                string k3 = cs.Ivs.Length >= 2 ? SidTables.MakeChordKey(cs.Ivs[..2], cs.Fam, cs.StepF) : k1;
                                string k4 = cs.Ivs.Length >= 2 ? SidTables.MakeChordKey(cs.Ivs[..2], cs.Fam) : k2;
                                string k5 = SidTables.MakeChordKey(cs.Ivs);
                                if (chordInstMap.TryGetValue(k1, out int ci) ||
                                    chordInstMap.TryGetValue(k2, out ci) ||
                                    chordInstMap.TryGetValue(k3, out ci) ||
                                    chordInstMap.TryGetValue(k4, out ci) ||
                                    chordInstMap.TryGetValue(k5, out ci))
                                {
                                    arpInst = ci;
                                }
                            }
                            if (arpInst is { } aInst)
                            {
                                int gtN = MidiParser.MidiPitchToGt(cs.BaseP, instMaxWtRel.GetValueOrDefault(aInst, 0));
                                chRows[arpCh][r].Note = (byte)gtN;
                                chRows[arpCh][r].Inst = (byte)aInst;
                                var insDefC = instruments[aInst - 1];
                                int minSC = Math.Min(4, insDefC.BaseS);
                                int scaledSc = Math.Max(minSC, Math.Min(insDefC.BaseS, (int)(insDefC.BaseS * cs.CDyn + 0.5)));
                                if (scaledSc < insDefC.BaseS)
                                {
                                    chRows[arpCh][r].Cmd = Gt2Constants.CmdSetSr;
                                    chRows[arpCh][r].Data = (byte)((scaledSc << 4) | insDefC.BaseR);
                                }
                                ev.OrigInst = aInst;
                                ev.OrigSr = scaledSc < insDefC.BaseS ? (byte)((scaledSc << 4) | insDefC.BaseR) : (byte)0;
                                curEvId[arpCh] = eid;
                                curEvObj[arpCh] = ev;
                                curEnd[arpCh] = cs.CR1;
                                curR0[arpCh] = r;
                                curGtNote[arpCh] = gtN;
                                curSoundingInst[arpCh] = aInst;
                                curSoundingAd[arpCh] = insDefC.Ad;
                                curSoundingSr[arpCh] = chRows[arpCh][r].Cmd == Gt2Constants.CmdSetSr ? chRows[arpCh][r].Data : insDefC.Sr;
                                curSoundingHasAdSr[arpCh] = true;
                                curSlurRows[arpCh] = 0;
                                curSlurNotes[arpCh] = 0;
                                echoStepCnt[arpCh] = 0;
                                lastPlayedEv[arpCh] = ev;
                                chBusy[arpCh] = true;
                                silentRows[arpCh] = 0;
                                if (cs.Ivs.Length > 1)
                                    bundledChordNoteCounts[ev] = cs.Ivs.Length;
                                foreach (int midId in cs.AbsIds)
                                    evAssignedCh[midId] = arpCh;
                                chordAssigned = true;
                                continue;
                            }
                        }
                    }

                    int? prefCh = ev.PrefCh;
                    bool isTrueBass = eid == distinct[^1].Id;
                    List<int> primaryPref;
                    List<int> spillPref;

                    if (ev.LockCh is not null && prefCh is { } lockedPc && lockedPc >= 0 && lockedPc < numCh)
                    {
                        primaryPref = [lockedPc];
                        spillPref = [];
                    }
                    else if (numSids >= 2)
                    {
                        (primaryPref, spillPref) = ComputeMultiSidPrefs(ev, rk, isTrueBass);
                    }
                    else if (!allowCh2)
                    {
                        if (prefCh is 0 or 1) { primaryPref = [prefCh.Value]; spillPref = []; }
                        else if (rk == 0) { primaryPref = [0, 1]; spillPref = []; }
                        else { primaryPref = [1, 0]; spillPref = []; }
                    }
                    else
                    {
                        bool hasActiveBassOnRow = distinct.Any(e => e.PrefCh == 2);
                        bool isSustHarmony = (ev.R1 - ev.R0) >= 8;
                        if (prefCh == 0)
                        {
                            primaryPref = [0];
                            bool ch0HasPrimMel = chBusy[0] && curEvObj[0] is { } c0o && c0o.PrefCh == 0 && c0o.Prio > ev.Prio;
                            if (ch0HasPrimMel)
                                spillPref = (!hasActiveBassOnRow && isSustHarmony) ? [2] : [];
                            else
                                spillPref = (!hasActiveBassOnRow && isSustHarmony) ? [1, 2] : [1];
                        }
                        else if (prefCh == 1)
                        {
                            bool hasActiveMel0OnRow = distinct.Any(e => e.PrefCh == 0);
                            bool hasSimCh1Mate = distinct.Any(e => e.Id != eid && e.PrefCh == 1 && e.R0 == r);
                            bool noUpcomingMel0 = true;
                            int laLimit = Math.Min(totalRows, Math.Max(r + 8, ev.R1));
                            for (int kla = r; kla < laLimit; kla++)
                            {
                                if (rowActive[kla].Any(e => e.PrefCh == 0))
                                {
                                    noUpcomingMel0 = false;
                                    break;
                                }
                            }
                            if (rk == 0 && !hasActiveMel0OnRow && noUpcomingMel0 && (!chBusy[0] || (ev.R1 - ev.R0) >= 8 || hasSimCh1Mate))
                                primaryPref = [0, 1];
                            else
                                primaryPref = [1];

                            spillPref = [];
                            if (chBusy[1] && curR0[1] == r && !hasActiveMel0OnRow)
                                spillPref.Add(0);
                            if (!hasActiveBassOnRow && ((isTrueBass && ev.Pitch < 52) || isSustHarmony || (chBusy[1] && curR0[1] == r)))
                                spillPref.Add(2);
                        }
                        else if (prefCh == 2)
                        {
                            primaryPref = [2];
                            spillPref = (ev.Pitch >= 53 || ev.ForcedInst is not null) ? [1] : [];
                        }
                        else
                        {
                            if (rk == 0) { primaryPref = [0, 1]; spillPref = []; }
                            else if (isTrueBass && (nNow >= 3 || ev.Pitch <= 50)) { primaryPref = [2, 1]; spillPref = []; }
                            else { primaryPref = [1, 0, 2]; spillPref = []; }
                        }
                    }

                    bool IsPitchDoubledOnOther(int candCh)
                    {
                        foreach (var e in distinct)
                        {
                            if (e.Id == eid || e.Pitch != ev.Pitch)
                                continue;
                            if (ev.ForcedInst is not null && e.ForcedInst != ev.ForcedInst)
                                continue;
                            if (evAssignedCh.TryGetValue(e.Id, out int? ocN) && ocN is { } oc && oc != candCh && curEvId[oc] == e.Id)
                            {
                                bool isPrimaryHome = (numSids >= 2 && primaryPref.Count > 0)
                                    ? primaryPref.Contains(candCh)
                                    : candCh == prefCh;
                                if (isPrimaryHome)
                                {
                                    if (curR0[oc] < r)
                                        continue;
                                    bool hasOtherHarmony = unassigned.Any(u => u.R0 == r && u.PrefCh == prefCh && u.Pitch != ev.Pitch);
                                    if (!hasOtherHarmony && !e.Progs.SetEquals(ev.Progs)
                                        && (e.PrefCh != prefCh || (numSids >= 2 && DualSid.SidChipOf(oc) != DualSid.SidChipOf(candCh))))
                                        continue;
                                }
                                return true;
                            }
                        }
                        return false;
                    }

                    bool ChipHasFilterConflict(int candChip, int evInstId, byte evMode, int evCut, byte evRes, bool evSweep)
                    {
                        bool chipIs6581 = candChip >= 0 && candChip < chipModels.Length
                            && DualSid.Is6581(chipModels[candChip]);
                        var (fc0, fc1, fc2) = DualSid.ChipChannels(candChip);
                        for (int vi = 0; vi < 3; vi++)
                        {
                            int oc = vi == 0 ? fc0 : (vi == 1 ? fc1 : fc2);
                            if (oc < 0 || oc >= numCh)
                                continue;
                            bool activeOrReleasing = chBusy[oc] || (effVoiceAlloc == "poly" && chReleaseEnd[oc] > r);
                            if (!activeOrReleasing)
                                continue;
                            int oInstId = curSoundingInst[oc];
                            if (oInstId < 1 || oInstId > instruments.Count || oInstId == evInstId)
                                continue;
                            var oDef = instruments[oInstId - 1];
                            if (!oDef.IsPerNoteFilter || oDef.FtPtr <= 0)
                                continue;
                            if (!Stage3Fx.TryGetFilterHardwareProps(tables, oDef.FtPtr, out byte oMode, out int oCut, out byte oRes, out bool oSweep))
                                continue;
                            if ((oMode & 0x70) == 0)
                                continue;
                            if (!FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
                                    evMode, evCut, evRes, evSweep,
                                    oMode, oCut, oRes, oSweep,
                                    maxCutoffOctaves: 0.35, maxResDelta: 3, is6581: chipIs6581))
                            {
                                return true;
                            }
                        }
                        return false;
                    }

                    int? targetCh = null;

                    // Step 1: Primary preferred channel(s) (filter-conflict-aware on multi-SID)
                    int? conflictFallbackCh = null;
                    int? ch7YieldFallback = null;
                    int secIdStep1 = GetSecId(r);
                    bool evHitsCh7Drum = numSids >= 3 && ev.LockCh is null && SpanHasCh7DrumDemand(r, ev.R1);
                    foreach (int c in primaryPref)
                    {
                        if (chBusy[c] || IsPitchDoubledOnOther(c))
                            continue;
                        if (evHitsCh7Drum && c == 7)
                        {
                            ch7YieldFallback ??= c;
                            continue;
                        }
                        if (numSids >= 2 && ev.LockCh is null && ev.R0 == r)
                        {
                            var (bInstF, tInstF) = ResolveInstForEv(ev, c, secIdStep1, fluteCount, isSectionTutti);
                            int evInstId = tInstF ?? bInstF;
                            if (evInstId >= 1 && evInstId <= instruments.Count)
                            {
                                var evDefF = instruments[evInstId - 1];
                                if (evDefF.IsPerNoteFilter && evDefF.FtPtr > 0
                                    && Stage3Fx.TryGetFilterHardwareProps(tables, evDefF.FtPtr, out byte eMode, out int eCut, out byte eRes, out bool eSweep)
                                    && (eMode & 0x70) != 0
                                    && ChipHasFilterConflict(DualSid.SidChipOf(c), evInstId, eMode, eCut, eRes, eSweep))
                                {
                                    conflictFallbackCh ??= c;
                                    continue;
                                }
                            }
                        }
                        targetCh = c;
                        break;
                    }

                    // Redirect away from an incompatible active filter chip when another chip is idle or compatible.
                    if (targetCh is null && conflictFallbackCh is { } fbCh && numSids >= 2)
                    {
                        int fbChip = DualSid.SidChipOf(fbCh);
                        int prefLocal = DualSid.LocalVoiceOf(fbCh);
                        int? bestAltCh = null;
                        int bestAltRank = int.MaxValue;
                        for (int altChip = 0; altChip < numSids; altChip++)
                        {
                            if (altChip == fbChip || IsCrossBusForbidden(fbChip, altChip, r, ev.R1))
                                continue;
                            var (ac0, ac1, ac2) = DualSid.ChipChannels(altChip);
                            int busyOnAlt = (chBusy[ac0] || ac0 == percReservedCh ? 1 : 0)
                                          + (chBusy[ac1] || ac1 == percReservedCh ? 1 : 0)
                                          + (chBusy[ac2] || ac2 == percReservedCh ? 1 : 0);
                            int chipRank = busyOnAlt == 0 ? 0 : 1; // Prefer completely empty (bypass) chips first
                            int[] localOrder = prefLocal switch
                            {
                                0 => [ac0, ac1, ac2],
                                2 => [ac2, ac1, ac0],
                                _ => [ac1, ac0, ac2],
                            };
                            foreach (int altC in localOrder)
                            {
                                if (altC == percReservedCh || chBusy[altC] || IsPitchDoubledOnOther(altC))
                                    continue;
                                // Re-resolve for altC in case chip model (6581 vs 8580) selects a different instrument/filter.
                                var (altBase, altTuned) = ResolveInstForEv(ev, altC, secIdStep1, fluteCount, isSectionTutti);
                                int altInstId = altTuned ?? altBase;
                                if (altInstId >= 1 && altInstId <= instruments.Count)
                                {
                                    var altDef = instruments[altInstId - 1];
                                    if (altDef.IsPerNoteFilter && altDef.FtPtr > 0
                                        && Stage3Fx.TryGetFilterHardwareProps(tables, altDef.FtPtr, out byte aMode, out int aCut, out byte aRes, out bool aSweep)
                                        && (aMode & 0x70) != 0
                                        && ChipHasFilterConflict(altChip, altInstId, aMode, aCut, aRes, aSweep))
                                    {
                                        break;
                                    }
                                }
                                int rank = chipRank * 10 + busyOnAlt + (evHitsCh7Drum && altC == 7 ? 100 : 0);
                                if (rank < bestAltRank)
                                {
                                    bestAltRank = rank;
                                    bestAltCh = altC;
                                }
                                if (!(evHitsCh7Drum && altC == 7))
                                    break;
                            }
                        }
                        targetCh = bestAltCh ?? fbCh;
                    }
                    if (targetCh is null && ch7YieldFallback is { } ch7Fb)
                    {
                        bool hasFreeNonPercVoice = false;
                        int spanLen = ev.R1 - r;
                        bool canReachStep3b = spanLen >= 2 && !ev.IsChord && !GmPrograms.AllPercProgs.Contains(ev.Prog) && ev.R0 == r;
                        for (int fc = 0; fc < numCh; fc++)
                        {
                            if (fc == 7 || fc == percReservedCh || chBusy[fc] || IsPitchDoubledOnOther(fc))
                                continue;
                            if (effVoiceAlloc == "poly" && chReleaseEnd[fc] > r)
                                continue;
                            if (!FilterRoutingOkForRow(prefCh, fc) || IsCrossBusForbidden(DualSid.SidChipOf(ch7Fb), DualSid.SidChipOf(fc), r, ev.R1))
                                continue;
                            bool reachable = ev.R0 == r && (spillPref.Contains(fc) || canReachStep3b);
                            if (!reachable)
                                continue;
                            if (canReachStep3b && !spillPref.Contains(fc))
                            {
                                bool blockedNow = false;
                                int checkHi = Math.Min(totalRows, r + 2);
                                for (int kr = r; kr < checkHi && !blockedNow; kr++)
                                {
                                    foreach (var uKr in rowActive[kr])
                                    {
                                        if (!ReferenceEquals(uKr, ev) && uKr.R0 == kr && RowEventBlocksCand(uKr, fc, kr))
                                        {
                                            blockedNow = true;
                                            break;
                                        }
                                    }
                                }
                                if (blockedNow)
                                    continue;
                            }
                            hasFreeNonPercVoice = true;
                            break;
                        }
                        if (!hasFreeNonPercVoice)
                            targetCh = ch7Fb;
                    }

                    bool FilterRoutingOk(int? srcCN, int dstC) => FilterRoutingOkForRow(srcCN, dstC);

                    bool IsCrossTrackStealBlocked(QuantizedEvent incoming, QuantizedEvent active, int chIdx)
                    {
                        if (incoming.Trk == active.Trk)
                            return false;
                        if (incoming.Prio < active.Prio)
                            return true;
                        if (incoming.Prio > active.Prio)
                            return false;
                        if (incoming.Dyn <= 0.0 && active.Dyn > 0.0)
                            return true;
                        int incDur = Math.Max(1, incoming.R1 - incoming.R0);
                        int actEnd = curEnd[chIdx] > 0 ? curEnd[chIdx] : active.R1;
                        int actRem = Math.Max(0, actEnd - r);
                        // Equal priority: do not let a quieter, shorter event cut off a louder, longer sustaining voice.
                        // Scale active.Dyn by its current physical ADSR envelope fraction so decayed tails match pre-checks.
                        double actEffDyn = active.Dyn * EstimateActiveVoiceEnvFrac(chIdx);
                        return incoming.Dyn < actEffDyn * 0.85 && actRem > incDur;
                    }

                    bool CanIdleSpillTo(int sc)
                    {
                        if (chBusy[sc] || IsPitchDoubledOnOther(sc) || !FilterRoutingOk(prefCh, sc))
                            return false;
                        int srcChip = primaryPref.Count > 0 ? DualSid.SidChipOf(primaryPref[0])
                            : (prefCh is { } srcPc && srcPc >= 0 && srcPc < numCh ? DualSid.SidChipOf(srcPc) : -1);
                        if (srcChip >= 0 && IsCrossBusForbidden(srcChip, DualSid.SidChipOf(sc), r, ev.R1))
                            return false;
                        if (prefCh != sc && unassigned.Any(u => u.R0 == r && u.PrefCh == sc && !evAssignedCh.ContainsKey(u.Id)))
                            return false;
                        if (numSids < 2 && sc == 1 && chBusy[2] && curEvObj[2] is not null && ev.Pitch < curEvObj[2]!.Pitch)
                            return false;
                        if (numSids < 2 && sc == 2 && chBusy[1] && curEvObj[1] is not null && ev.Pitch > curEvObj[1]!.Pitch)
                            return false;
                        return true;
                    }

                    bool HasIdleSpillCandidate() => spillPref.Any(CanIdleSpillTo);

                    bool hasIdleCrossChipForStep3b = false;
                    if (targetCh is null &&
                        ev.R0 == r &&
                        numSids >= 2 &&
                        effVoiceAlloc == "poly" &&
                        ev.LockCh is null &&
                        (ev.R1 - r) >= 2 &&
                        !GmPrograms.AllPercProgs.Contains(ev.Prog) &&
                        !ev.IsChord)
                    {
                        int? affSh3a = null;
                        if (chipAffinityMap is not null &&
                            chipAffinityMap.TryGetValue((GetSecId(r), SidFont.SidFontPostOptimizer.BuildProgKey(ev)), out int affVal3a) &&
                            affVal3a >= 0 && affVal3a < numSids)
                        {
                            affSh3a = affVal3a;
                        }
                        int checkEnd3a = Math.Min(totalRows, Math.Min(ev.R1, r + 2));
                        for (int altC = 0; altC < numCh; altC++)
                        {
                            if (primaryPref.Contains(altC) || spillPref.Contains(altC))
                                continue;
                            if (numSids >= 3 && evHitsCh7Drum && affSh3a is null && altC == 8)
                                continue;
                            if (altC == percReservedCh || chBusy[altC] || chReleaseEnd[altC] > r
                                || IsPitchDoubledOnOther(altC) || !FilterRoutingOk(prefCh, altC))
                                continue;
                            if (affSh3a is { } a3a && IsCrossBusForbidden(a3a, DualSid.SidChipOf(altC), r, ev.R1))
                                continue;
                            bool blocked3a = false;
                            for (int kla = r; kla < checkEnd3a && !blocked3a; kla++)
                            {
                                foreach (var uLa in rowActive[kla])
                                {
                                    if (!ReferenceEquals(uLa, ev) && uLa.R0 == kla && RowEventBlocksCand(uLa, altC, kla))
                                    {
                                        blocked3a = true;
                                        break;
                                    }
                                }
                            }
                            if (!blocked3a)
                            {
                                hasIdleCrossChipForStep3b = true;
                                break;
                            }
                        }
                    }

                    // Step 2: Self-Channel Pre-Emption
                    if (targetCh is null && ev.R0 == r)
                    {
                        List<int> stealCandidates;
                        if (numSids >= 2 && primaryPref.Count > 0)
                            stealCandidates = [.. primaryPref];
                        else if (prefCh is 0 or 3 or 6)
                            stealCandidates = [prefCh.Value];
                        else if (prefCh is 1 or 4 or 7)
                            stealCandidates = [prefCh.Value];
                        else if (prefCh is 2 or 5 or 8)
                        {
                            int pc2 = prefCh.Value;
                            stealCandidates = ((numSids >= 2 || allowCh2) &&
                                               (isTrueBass || (curEvObj[pc2] is not null && ev.Prio >= curEvObj[pc2]!.Prio)))
                                ? [pc2]
                                : [];
                        }
                        else
                        {
                            stealCandidates = rk == 0 ? [0] : primaryPref.Where(c => c != 0).ToList();
                        }

                        bool idleSpillAvail = HasIdleSpillCandidate();
                        bool hasAnyIdlePolyTarget = idleSpillAvail || hasIdleCrossChipForStep3b;
                        foreach (int c in stealCandidates)
                        {
                            var curObj = curEvObj[c];
                            bool sameTrkBass = c == 2 && curObj is not null && ev.Trk == curObj.Trk;
                            int minHold = (c == 2 && prefCh == 2 && !sameTrkBass && curObj is not null && curObj.Prio > 2) ? 2 : 1;
                            if (curEvId[c] is not null && (r - curR0[c]) >= minHold)
                            {
                                if (curObj is not null)
                                {
                                    if (idleSpillAvail && ev.Trk != curObj.Trk && ev.Prio <= curObj.Prio)
                                        continue;
                                    if (hasAnyIdlePolyTarget && effVoiceAlloc == "poly" && curObj.R1 > r && ev.Pitch != curObj.Pitch)
                                        continue;
                                    if (IsCrossTrackStealBlocked(ev, curObj, c))
                                        continue;
                                    int curRk = rankOf.GetValueOrDefault(curObj.Id, 1);
                                    double curProm = ComputeEventProminence(curObj, r, curRk, nNow, barPrimaryBassTrk, barRows);
                                    double newProm = ComputeEventProminence(ev, r, rk, nNow, barPrimaryBassTrk, barRows);
                                    if (c == 1 && ev.Trk != curObj.Trk && newProm + 1.5 < curProm)
                                        continue;
                                    if (c == 2 && barPrimaryBassTrk.TryGetValue(MusicMath.FloorDiv(r, barRows), out int pbTrk2) &&
                                        curObj.Trk == pbTrk2 && ev.Trk != curObj.Trk)
                                        continue;
                                }
                                if (!IsPitchDoubledOnOther(c))
                                {
                                    targetCh = c;
                                    break;
                                }
                            }
                        }
                    }

                    // Step 3: Virtual Voice Spillover
                    if (targetCh is null && ev.R0 == r && spillPref.Count > 0)
                    {
                        foreach (int c in spillPref)
                        {
                            if (CanIdleSpillTo(c))
                            {
                                targetCh = c;
                                break;
                            }
                        }
                    }

                    // Step 3a: Chip-Local Pre-Emption on spill_pref
                    if (targetCh is null && ev.R0 == r && numSids >= 2 && spillPref.Count > 0)
                    {
                        int? bestSpillSteal = null;
                        int bestSpillAge = -1;
                        foreach (int c in spillPref)
                        {
                            if (curEvId[c] is null || curR0[c] >= r)
                                continue;
                            if (IsPitchDoubledOnOther(c) || !FilterRoutingOk(prefCh, c))
                                continue;
                            var curObj = curEvObj[c];
                            if (curObj is not null)
                            {
                                if (hasIdleCrossChipForStep3b && curObj.R1 > r && ev.Pitch != curObj.Pitch)
                                    continue;
                                if (IsCrossTrackStealBlocked(ev, curObj, c))
                                    continue;
                                if (c == 2 && barPrimaryBassTrk.TryGetValue(MusicMath.FloorDiv(r, barRows), out int pbTrk3) &&
                                    curObj.Trk == pbTrk3 && ev.Trk != curObj.Trk)
                                    continue;
                            }
                            int ageC = r - curR0[c];
                            if (ageC > bestSpillAge)
                            {
                                bestSpillAge = ageC;
                                bestSpillSteal = c;
                            }
                        }
                        if (bestSpillSteal is not null)
                            targetCh = bestSpillSteal;
                    }

                    bool RowEventBlocksCand(QuantizedEvent uLa, int candC, int startRow)
                    {
                        if (uLa.LockCh is null && numSids >= 2 && chipAffinityMap is not null &&
                            chipAffinityMap.TryGetValue((GetSecId(startRow), SidFont.SidFontPostOptimizer.BuildProgKey(uLa)), out int uAff) &&
                            uAff >= 0 && uAff < numSids)
                        {
                            int ownBase = uAff * 3;
                            if (uLa.PrefCh is { } uPcAff && uPcAff >= 0 && uPcAff < numCh &&
                                ownBase + DualSid.LocalVoiceOf(uPcAff) == candC)
                                return true;
                            return uLa.Pitch < 52 && (candC % 3) == 2 && DualSid.SidChipOf(candC) == uAff;
                        }
                        if (uLa.PrefCh == candC)
                            return true;
                        if (uLa.Pitch >= 52 || (candC % 3) != 2)
                            return false;
                        // Single-SID has only one bass voice (ch 2). On multi-SID, keep the bass voice
                        // reservation local to the event's preferred chip (or ch 2 if unassigned/out-of-range)
                        // instead of blocking V2/V5/V8 across all chips.
                        return numSids < 2
                            || (uLa.PrefCh is { } uPc && uPc >= 0 && uPc < numCh
                                ? DualSid.SidChipOf(uPc) == DualSid.SidChipOf(candC)
                                : candC == 2);
                    }

                    bool ChIsFreeAcross(int candC, int spanEnd)
                    {
                        if (chBusy[candC] || IsPitchDoubledOnOther(candC))
                            return false;
                        if (effVoiceAlloc == "poly" && chReleaseEnd[candC] > r)
                            return false;
                        int endChk = Math.Min(totalRows, spanEnd);
                        for (int kla = r; kla < endChk; kla++)
                        {
                            foreach (var uLa in rowActive[kla])
                            {
                                if (!ReferenceEquals(uLa, ev) && uLa.R0 == kla && RowEventBlocksCand(uLa, candC, kla))
                                    return false;
                            }
                        }
                        return true;
                    }

                    // Step 3b: Opportunistic Channel Sharing (allow multi-SID bass/voice notes to spill
                    // onto idle voices of other chips instead of dropping while hardware voices sit silent).
                    int? step3bFreeUntil = null;
                    if (targetCh is null &&
                        ev.R0 == r &&
                        ev.LockCh is null &&
                        (ev.R1 - r) >= 2 &&
                        !GmPrograms.AllPercProgs.Contains(ev.Prog) &&
                        !ev.IsChord &&
                        (numSids >= 2 || (!isTrueBass && prefCh != 2)))
                    {
                        bool HasShareFilterConflict(int candCh)
                        {
                            if (numSids < 2)
                                return false;
                            var (altBase, altTuned) = ResolveInstForEv(ev, candCh, secIdStep1, fluteCount, isSectionTutti);
                            int altInstId = altTuned ?? altBase;
                            if (altInstId < 1 || altInstId > instruments.Count)
                                return false;
                            var altDef = instruments[altInstId - 1];
                            return altDef.IsPerNoteFilter && altDef.FtPtr > 0
                                && Stage3Fx.TryGetFilterHardwareProps(tables, altDef.FtPtr, out byte aMode, out int aCut, out byte aRes, out bool aSweep)
                                && (aMode & 0x70) != 0
                                && ChipHasFilterConflict(DualSid.SidChipOf(candCh), altInstId, aMode, aCut, aRes, aSweep);
                        }

                        int[] candShare;
                        if (numSids >= 2 && chipAffinityMap is not null &&
                            chipAffinityMap.TryGetValue((GetSecId(r), SidFont.SidFontPostOptimizer.BuildProgKey(ev)), out int affSh) &&
                            affSh >= 0 && affSh < numSids)
                        {
                            bool preferLeadSlot = prefCh is 0 or 3 or 6;
                            var shareList = new List<int>(numCh);
                            void AddChipOrdered(int chipIdx)
                            {
                                var (c0, c1, c2) = DualSid.ChipChannels(chipIdx);
                                if (preferLeadSlot)
                                {
                                    shareList.Add(c0);
                                    shareList.Add(c1);
                                    shareList.Add(c2);
                                }
                                else
                                {
                                    shareList.Add(c1);
                                    shareList.Add(c2);
                                    shareList.Add(c0);
                                }
                            }
                            AddChipOrdered(affSh);
                            // Fall back to idle voices on other chips once the affinity chip is full
                            // so dense multi-track arrangements do not starve under-loaded SIDs.
                            for (int oc = 0; oc < numSids; oc++)
                            {
                                if (oc != affSh && !IsCrossBusForbidden(affSh, oc, r, ev.R1))
                                    AddChipOrdered(oc);
                            }
                            candShare = [.. shareList];
                        }
                        else if (numSids >= 3)
                            candShare = evHitsCh7Drum ? [4, 3, 5, 1, 2, 0, 6, 7] : [6, 7, 8, 4, 3, 5, 1, 2, 0];
                        else if (numSids >= 2)
                            candShare = [4, 3, 5, 1, 2, 0];
                        else if (effVoiceAlloc == "poly")
                            candShare = [1, 2, 0];
                        else
                            candShare = [1, 0];

                        int spanLimit = Math.Min(totalRows, ev.R1);
                        int fullSpanRows = Math.Max(1, spanLimit - r);
                        int bestShareCh = -1;
                        int bestShareFreeUntil = 0;
                        int bestShareFreeRows = 0;
                        bool bestShareNoConflict = false;
                        double bestShareScore = -1.0;

                        foreach (int altC in candShare)
                        {
                            if (altC == percReservedCh || chBusy[altC] || IsPitchDoubledOnOther(altC) || !FilterRoutingOk(prefCh, altC))
                                continue;
                            if (effVoiceAlloc == "poly" && chReleaseEnd[altC] > r)
                                continue;

                            int freeUntil = spanLimit;
                            for (int kla = r; kla < spanLimit; kla++)
                            {
                                bool blocked = false;
                                foreach (var uLa in rowActive[kla])
                                {
                                    if (!ReferenceEquals(uLa, ev) && uLa.R0 == kla && RowEventBlocksCand(uLa, altC, kla))
                                    {
                                        blocked = true;
                                        break;
                                    }
                                }
                                if (blocked)
                                {
                                    freeUntil = kla;
                                    break;
                                }
                            }

                            int freeRows = freeUntil - r;
                            if (numSids < 2)
                            {
                                if (freeUntil == spanLimit)
                                {
                                    targetCh = altC;
                                    break;
                                }
                                continue;
                            }
                            if (freeRows < 2)
                                continue;

                            bool noConflict = !HasShareFilterConflict(altC);
                            bool yieldsToDrums = evHitsCh7Drum && altC == 7;
                            if (freeUntil == spanLimit && noConflict && !yieldsToDrums)
                            {
                                targetCh = altC;
                                break;
                            }

                            double score = (freeRows / (double)fullSpanRows) * (noConflict ? 1.0 : 0.65) * (yieldsToDrums ? 0.50 : 1.0);
                            if (score > bestShareScore + 1e-9
                                || (Math.Abs(score - bestShareScore) <= 1e-9 && (freeRows > bestShareFreeRows || (freeRows == bestShareFreeRows && noConflict && !bestShareNoConflict))))
                            {
                                bestShareScore = score;
                                bestShareFreeRows = freeRows;
                                bestShareFreeUntil = freeUntil;
                                bestShareNoConflict = noConflict;
                                bestShareCh = altC;
                            }
                        }

                        if (targetCh is null && bestShareCh >= 0)
                        {
                            targetCh = bestShareCh;
                            if (bestShareFreeUntil < ev.R1)
                                step3bFreeUntil = bestShareFreeUntil;
                        }
                    }

                    // Step 4: Dynamic Polyphonic Release-Tail Spillover
                    int? spilledFromCh = null;
                    bool polySpilledThisEv = false;
                    if (effVoiceAlloc == "poly" &&
                        targetCh is { } tCh4 &&
                        (numSids >= 2 ? (tCh4 is 0 or 1 or 3 or 4) : (tCh4 is 0 or 1)) &&
                        ev.R0 == r &&
                        (ev.R1 - r) >= 2 &&
                        ev.LockCh is null &&
                        chReleaseEnd[tCh4] > r)
                    {
                        var prevRc = prevEndedObj[tCh4];
                        int prevInsRc = curSoundingInst[tCh4] > 0 ? curSoundingInst[tCh4]
                            : (r > 0 && chActiveEv[tCh4][r - 1] is not null ? chInstAt[tCh4][r - 1] : 0);
                        var prevInsObj = (prevInsRc >= 1 && prevInsRc <= instruments.Count) ? instruments[prevInsRc - 1] : null;
                        bool isSlowNohrLegato = prevInsObj is not null &&
                                                (prevInsObj.GateTimer & (Gt2Constants.GateTimerNoHardRestart | Gt2Constants.GateTimerNoGateOff)) != 0 &&
                                                ((prevInsObj.Ad >> 4) & 0x0F) >= 8;
                        bool mayBeLegato = isSlowNohrLegato ||
                                           (prevRc is not null &&
                                            (prevEndedEnd[tCh4] == r || prevRc.R1 == r) &&
                                            MusicMath.Mod(r, barRows) != 0 &&
                                            Math.Abs(ev.Dyn - prevRc.Dyn) < 0.20 &&
                                            Math.Abs(ev.Pitch - prevRc.Pitch) <= 16 &&
                                            r > 0 &&
                                            chRows[tCh4][r - 1].Note != Gt2Constants.NoteKeyOff &&
                                            prevInsObj is not null &&
                                            prevInsObj.BaseS >= 8);
                        if (!mayBeLegato)
                        {
                            int tgtChip = DualSid.SidChipOf(tCh4);
                            var smDict = secMaskByChipId.TryGetValue(tgtChip, out var cd) ? cd : secMaskById;
                            int secMask = smDict.GetValueOrDefault(GetSecId(r), 0x07);
                            int tgtFbit = (secMask >> DualSid.LocalVoiceOf(tCh4)) & 1;
                            bool isRmBellEv = GmPrograms.RingModBellProgs.Contains(ev.Prog);
                            int[] altPool = isRmBellEv
                                ? [DualSid.RingmodModulatorOf(tCh4), DualSid.RingmodOtherVoiceOf(tCh4)]
                                : (DualSid.LocalVoiceOf(tCh4) == 0 ? [tgtChip * 3 + 1, tgtChip * 3 + 2] : [tgtChip * 3 + 2, tgtChip * 3]);

                            foreach (int altC in altPool)
                            {
                                if (((secMask >> DualSid.LocalVoiceOf(altC)) & 1) == tgtFbit && ChIsFreeAcross(altC, ev.R1))
                                {
                                    spilledFromCh = tCh4;
                                    targetCh = altC;
                                    polySpilledThisEv = true;
                                    break;
                                }
                            }
                        }
                    }

                    // Step 4b: Hardware RingMod Topology Alignment for Exposed Bells in Poly Mode
                    if (effVoiceAlloc == "poly" &&
                        targetCh is { } tCh4b &&
                        ev.R0 == r &&
                        ev.LockCh is null &&
                        GmPrograms.RingModBellProgs.Contains(ev.Prog))
                    {
                        int curModV = DualSid.RingmodModulatorOf(tCh4b);
                        if (chBusy[curModV] || chReleaseEnd[curModV] > r)
                        {
                            int tgtChipRm = DualSid.SidChipOf(tCh4b);
                            var smDictRm = secMaskByChipId.TryGetValue(tgtChipRm, out var cd) ? cd : secMaskById;
                            int secMaskRm = smDictRm.GetValueOrDefault(GetSecId(r), 0x07);
                            int tgtFbitRm = (secMaskRm >> DualSid.LocalVoiceOf(tCh4b)) & 1;
                            foreach (int altC in new[] { DualSid.RingmodOtherVoiceOf(tCh4b), DualSid.RingmodModulatorOf(tCh4b) })
                            {
                                int altModV = DualSid.RingmodModulatorOf(altC);
                                if (((secMaskRm >> DualSid.LocalVoiceOf(altC)) & 1) == tgtFbitRm &&
                                    ChIsFreeAcross(altC, ev.R1) &&
                                    !chBusy[altModV] &&
                                    chReleaseEnd[altModV] <= r)
                                {
                                    spilledFromCh ??= tCh4b;
                                    targetCh = altC;
                                    step3bFreeUntil = null;
                                    break;
                                }
                            }
                        }
                    }

                    if (targetCh is { } tCh)
                    {
                        int secIdR = GetSecId(r);
                        int roleChInst = spilledFromCh is { } sfCh
                            ? (prefCh is { } pcV && pcV >= 0 && pcV < numCh ? pcV : sfCh)
                            : tCh;
                        var (inst, tunedInst) = ResolveInstForEv(ev, roleChInst, secIdR, fluteCount, isSectionTutti);
                        // In .sidfont/autotune mode without classic fallback, cleanly skip unresolved
                        // events (warned by SidFontAutotuneHook) instead of occupying a voice or writing
                        // ghost notes. In manual GUI preview mode (autotuneHook == null), keep the row
                        // marker so PreviewAudioService.ValidateSidPreviewInstruments can flag missing channels.
                        if (!effectiveClassicFallback && inst <= 0 && autotuneHook is not null)
                        {
                            evAssignedCh[eid] = null;
                            continue;
                        }
                        if (polySpilledThisEv)
                            polySpillCount++;
                        ClearReleaseTail(tCh, r);
                        static bool IsLeadRole(int chIdx, int? prefCh) =>
                            prefCh is { } pc ? pc is 0 or 3 or 6 : (chIdx % 3) == 0;
                        static bool IsBassRole(int chIdx, int? prefCh) =>
                            prefCh is { } pc ? pc is 2 or 5 or 8 : (chIdx % 3) == 2;
                        bool isLeadVoice = IsLeadRole(tCh, ev.PrefCh);
                        bool isBassVoice = IsBassRole(tCh, ev.PrefCh);

                        if (isBassVoice && !(inst >= 1 && inst <= instruments.Count && instruments[inst - 1].IsPercussion))
                        {
                            if (effectiveClassicFallback && ev.Pitch >= 53 && inst is (35 or 38 or 71) && inst <= instruments.Count && !instruments[inst - 1].IsAutotunedMelodic)
                            {
                                int fbInst = ev.Progs.Any(p => GmPrograms.Violins.Contains(p) || GmPrograms.Gambas.Contains(p) || GmPrograms.Cellos.Contains(p)) ? 8 : 9;
                                if (fbInst <= instruments.Count && !instruments[fbInst - 1].IsAutotunedMelodic)
                                    inst = fbInst;
                            }
                            else if (tunedInst is null && inst > 0)
                            {
                                var bKey = (ev.Trk, isSectionTutti, secIdR, Math.Max(1, ev.R1 - ev.R0) <= 3);
                                if (lockedBassInst.TryGetValue(bKey, out int lockedB))
                                    inst = lockedB;
                                else
                                    lockedBassInst[bKey] = inst;
                            }
                        }

                        var prevLp = lastPlayedEv[tCh];
                        bool isHarpEcho = false;
                        if (effectiveClassicFallback &&
                            inst == 7 &&
                            inst <= instruments.Count &&
                            !instruments[inst - 1].IsAutotunedMelodic &&
                            instruments.Count >= 39 &&
                            !instruments[38].IsAutotunedMelodic &&
                            prevLp is not null &&
                            prevLp.Pitch == ev.Pitch &&
                            (r - prevLp.R0) <= 6 &&
                            (ev.Dyn < prevLp.Dyn - 0.02 || (echoStepCnt[tCh] >= 1 && ev.Dyn <= prevLp.Dyn + 0.02)))
                        {
                            echoStepCnt[tCh]++;
                            isHarpEcho = true;
                            inst = 39;
                        }
                        else
                        {
                            echoStepCnt[tCh] = 0;
                        }
                        lastPlayedEv[tCh] = ev;

                        int gtN = MidiParser.MidiPitchToGt(ev.Pitch, instMaxWtRel.GetValueOrDefault(inst, 0));
                        chRows[tCh][r].Note = (byte)gtN;
                        bool hasPrevActiveInstOnCh = curSoundingInst[tCh] > 0
                            || (r > 0 && chInstAt[tCh][r - 1] > 0)
                            || chHasWrittenInst[tCh];
                        if (inst > 0)
                        {
                            chRows[tCh][r].Inst = (byte)inst;
                            usedInstSet.Add(inst);
                            chHasWrittenInst[tCh] = true;
                        }
                        else if (hasPrevActiveInstOnCh)
                        {
                            byte missingSentinel = (byte)Math.Min(255, Math.Max(Gt2Constants.MaxInstruments + 1, instruments.Count + 1));
                            chRows[tCh][r].Inst = missingSentinel;
                        }
                        else
                        {
                            chRows[tCh][r].Inst = 0;
                        }
                        if (isLeadVoice && inst > 0 && inst <= instruments.Count && !instruments[inst - 1].IsChord && !instruments[inst - 1].IsPercussion)
                        {
                            lastLeadInstCh0 = inst;
                            lastLeadPitchCh0 = ev.Pitch;
                            lastLeadDynCh0 = ev.Dyn;
                            lastLeadRCh0 = Math.Max(lastLeadRCh0, ev.R1);
                        }

                        var insDef = (inst >= 1 && inst <= instruments.Count) ? instruments[inst - 1] : null;
                        int effBaseS = insDef is not null ? EffectiveBaseS(insDef) : 10;
                        int scaledS = effBaseS > 0 && ev.Dyn > 0.0
                            ? Math.Max(1, Math.Min(effBaseS, (int)(effBaseS * ev.Dyn + 0.5)))
                            : 0;
                        double curLufs = MidiParser.GetInstLufs(inst, ev.Pitch, profileDict: songLufsProfile);

                        var otherMelodicLufs = new List<double>();
                        double? leadRefLufs = null;

                        foreach (int c in allChTuple)
                        {
                            if (c == tCh)
                                continue;
                            if (curEvObj[c] is { } curC && curEnd[c] > r)
                            {
                                int cInst = curSoundingInst[c];
                                if (cInst == 0 && curR0[c] >= 0 && curR0[c] < chRows[c].Length)
                                    cInst = chRows[c][curR0[c]].Inst;
                                if (cInst > 0 && cInst <= instruments.Count && !instruments[cInst - 1].IsChord)
                                {
                                    var cIns = instruments[cInst - 1];
                                    if (!cIns.IsPercussion)
                                    {
                                        // Use immutable MIDI velocity (Dyn), never previously ducked OrigSr, to prevent feedback cascades.
                                        double vLufs = MidiParser.GetInstLufs(cInst, curC.Pitch, profileDict: songLufsProfile)
                                            + 20.0 * Math.Log10(Math.Clamp(curC.Dyn, 1.0 / 15.0, 1.0));
                                        otherMelodicLufs.Add(vLufs);
                                        if (IsLeadRole(c, curC.PrefCh))
                                        {
                                            leadRefLufs = leadRefLufs is { } prevL ? Math.Max(prevL, vLufs) : vLufs;
                                            lastLeadInstCh0 = cInst;
                                            lastLeadPitchCh0 = curC.Pitch;
                                            lastLeadDynCh0 = curC.Dyn;
                                            lastLeadRCh0 = Math.Max(lastLeadRCh0, curEnd[c]);
                                        }
                                    }
                                }
                            }
                            else
                            {
                                foreach (var dEv in distinct)
                                {
                                    if (dEv.Id == eid || dEv.R0 != r)
                                        continue;
                                    if (!evAssignedCh.ContainsKey(dEv.Id) && dEv.PrefCh == c)
                                    {
                                        var (pInst, _) = ResolveInstForEv(dEv, c, secIdR, fluteCount, isSectionTutti);
                                        if (pInst > 0 && pInst <= instruments.Count && !instruments[pInst - 1].IsChord)
                                        {
                                            var pIns = instruments[pInst - 1];
                                            if (!pIns.IsPercussion)
                                            {
                                                double vLufs = MidiParser.GetInstLufs(pInst, dEv.Pitch, profileDict: songLufsProfile)
                                                    + 20.0 * Math.Log10(Math.Clamp(dEv.Dyn, 1.0 / 15.0, 1.0));
                                                otherMelodicLufs.Add(vLufs);
                                                if (IsLeadRole(c, dEv.PrefCh))
                                                    leadRefLufs = leadRefLufs is { } prevL ? Math.Max(prevL, vLufs) : vLufs;
                                            }
                                        }
                                        break;
                                    }
                                }
                            }
                        }

                        if (!isLeadVoice && leadRefLufs is null)
                        {
                            if (lastLeadInstCh0 > 0 && (r - lastLeadRCh0) <= 24)
                            {
                                bool lastIsPerc = lastLeadInstCh0 <= instruments.Count && instruments[lastLeadInstCh0 - 1].IsPercussion;
                                if (!lastIsPerc)
                                    leadRefLufs = MidiParser.GetInstLufs(lastLeadInstCh0, lastLeadPitchCh0, profileDict: songLufsProfile)
                                        + 20.0 * Math.Log10(Math.Clamp(lastLeadDynCh0, 1.0 / 15.0, 1.0));
                            }
                            else
                            {
                                int laEnd2 = Math.Min(totalRows, r + 16);
                                for (int kla = r + 1; kla < laEnd2; kla++)
                                {
                                    var laActs = rowActive[kla];
                                    var laLead = laActs.FirstOrDefault(e => e.PrefCh is 0 or 3 or 6);
                                    if (laLead is null)
                                        continue;
                                    int laFl = laActs.Count(e => e.Progs.Overlaps(GmPrograms.Flutes));
                                    var (laInst, _) = ResolveInstForEv(laLead, 0, GetSecId(kla), laFl, barTuttiMap.GetValueOrDefault(MusicMath.FloorDiv(kla, barRows), false));
                                    if (laInst > 0 && laInst <= instruments.Count && !instruments[laInst - 1].IsChord && !instruments[laInst - 1].IsPercussion)
                                    {
                                        leadRefLufs = MidiParser.GetInstLufs(laInst, laLead.Pitch, profileDict: songLufsProfile)
                                            + 20.0 * Math.Log10(Math.Clamp(laLead.Dyn, 1.0 / 15.0, 1.0));
                                        break;
                                    }
                                }
                            }
                        }

                        if (insDef is not null)
                        {
                            scaledS = ComputeBalancedSustain(
                                effBaseS, scaledS, curLufs,
                                isLeadVoice, isBassVoice, insDef.IsPercussion,
                                otherMelodicLufs, leadRefLufs);
                        }

                        // Cantabile Legato Transition
                        var prevEvC = prevEndedObj[tCh];
                        int prevR0Ins = curSoundingInst[tCh] > 0 ? curSoundingInst[tCh]
                            : (r > 0 && chActiveEv[tCh][r - 1] is not null ? chInstAt[tCh][r - 1] : 0);
                        string insName = insDef?.Name ?? "";
                        var prevInsDef = (prevR0Ins >= 1 && prevR0Ins <= instruments.Count) ? instruments[prevR0Ins - 1] : insDef;
                        string prevInsName = prevInsDef?.Name ?? "";

                        string insLow = insName.ToLowerInvariant();
                        string prevInsLow = prevInsName.ToLowerInvariant();
                        bool isBowedOrWind = BowedOrWindKeywords.Any(k => insLow.Contains(k, StringComparison.Ordinal)) || cantabileSlurInsts.Contains(inst);
                        bool prevIsBowedOrWind = BowedOrWindKeywords.Any(k => prevInsLow.Contains(k, StringComparison.Ordinal)) || cantabileSlurInsts.Contains(prevR0Ins);
                        bool isSlurCapable = insDef is not null && prevInsDef is not null &&
                                             isBowedOrWind && prevIsBowedOrWind &&
                                             !insDef.IsPercussion &&
                                             !isHarpEcho &&
                                             insDef.BaseS >= 8 &&
                                             prevInsDef.BaseS >= 8;

                        int prevDur = prevEvC is not null ? (prevEvC.R1 - prevEvC.R0) : 0;
                        bool isBarDownbeat = MusicMath.Mod(r, barRows) == 0;
                        bool bowExhausted = prevDur >= 6 || curSlurRows[tCh] >= 8 || curSlurNotes[tCh] >= 4;
                        bool hasDynamicAccent = prevEvC is not null && Math.Abs(ev.Dyn - prevEvC.Dyn) >= 0.20;

                        bool canLegatoTransition = tCh is (0 or 1) &&
                                                   prevR0Ins > 0 &&
                                                   inst == prevR0Ins &&
                                                   isSlurCapable &&
                                                   prevEvC is not null &&
                                                   (prevEndedEnd[tCh] == r || prevEvC.R1 == r) &&
                                                   !isBarDownbeat &&
                                                   !bowExhausted &&
                                                   !hasDynamicAccent &&
                                                   Math.Abs(ev.Pitch - prevEvC.Pitch) <= 16 &&
                                                   r > 0 &&
                                                   chRows[tCh][r - 1].Note != Gt2Constants.NoteKeyOff;

                        bool canPortamento = (effectiveClassicFallback &&
                                              insDef is not null &&
                                              !insDef.IsAutotunedMelodic &&
                                              !insDef.IsAutotunedPerc &&
                                              string.IsNullOrEmpty(insDef.SidFontEntryId) &&
                                              PortaCapableBaseInsts.Contains(inst)) ||
                                             (insDef is not null &&
                                              (insDef.IsAutotunedMelodic || insDef.IsMelodicClone) &&
                                              !NonPortaKeywords.Any(k => insLow.Contains(k, StringComparison.Ordinal)) &&
                                              ((insDef.BaseProg is { } bp && PortaCapableProgs.Contains(bp)) ||
                                               ev.Progs.Any(p => PortaCapableProgs.Contains(p))));

                        bool hasMidiBend = ev.Pb != 0;
                        int dpSlur = prevEvC is not null ? Math.Abs(ev.Pitch - prevEvC.Pitch) : 99;
                        int dpSigned = prevEvC is not null ? (ev.Pitch - prevEvC.Pitch) : 0;
                        int curAttNib = insDef is not null ? ((insDef.Ad >> 4) & 0x0F) : 0;
                        bool isCantabileStepSlur = canLegatoTransition &&
                                                   dpSlur is >= 1 and <= 4 &&
                                                   (ev.R1 - ev.R0) <= 12 &&
                                                   scaledS >= 10 &&
                                                   curAttNib <= 4;
                        bool isLyricalLeapUp = canLegatoTransition &&
                                               canPortamento &&
                                               isLeadVoice &&
                                               dpSigned is 5 or 7 &&
                                               (ev.R1 - ev.R0) >= 6;

                        bool samePatchForPorta = prevR0Ins > 0 &&
                                                 (inst == prevR0Ins ||
                                                  (insDef is not null && prevInsDef is not null &&
                                                   !string.IsNullOrEmpty(insDef.SidFontEntryId) &&
                                                   string.Equals(insDef.SidFontEntryId, prevInsDef.SidFontEntryId, StringComparison.Ordinal) &&
                                                   string.Equals(insDef.SidFontCellKey, prevInsDef.SidFontCellKey, StringComparison.Ordinal)));

                        bool midiPortaEnvOk = curSlurNotes[tCh] <= 1;
                        if (!midiPortaEnvOk && ev.PortaTime > 0 && prevEvC is not null)
                        {
                            // Measure decay against the exact AD/SR actually emitted onto hardware for the
                            // currently sounding voice (covering sr/ad clones, 5xy, and 6xy across slur chains).
                            int pBaseA, pBaseD, pEffS;
                            bool hasHwState = false;
                            if (curSoundingHasAdSr[tCh])
                            {
                                pBaseA = (curSoundingAd[tCh] >> 4) & 0x0F;
                                pBaseD = curSoundingAd[tCh] & 0x0F;
                                pEffS = (curSoundingSr[tCh] >> 4) & 0x0F;
                                hasHwState = true;
                            }
                            else if (prevEndedHasAdSr[tCh])
                            {
                                pBaseA = (prevEndedAd[tCh] >> 4) & 0x0F;
                                pBaseD = prevEndedAd[tCh] & 0x0F;
                                pEffS = (prevEndedSr[tCh] >> 4) & 0x0F;
                                hasHwState = true;
                            }
                            else if (prevR0Ins >= 1 && prevR0Ins <= instruments.Count)
                            {
                                var fbHw = instruments[prevR0Ins - 1];
                                pBaseA = (fbHw.Ad >> 4) & 0x0F;
                                pBaseD = fbHw.Ad & 0x0F;
                                pEffS = EffectiveBaseS(fbHw);
                                hasHwState = true;
                            }
                            else
                            {
                                pBaseA = pBaseD = pEffS = 0;
                            }
                            if (hasHwState)
                            {
                                // Always honor the initial MIDI portamento glide; only break further un-retriggered
                                // 3xx chaining once the SID ADSR envelope would drop more than ~3 dB below peak.
                                double chainDurS = (curSlurRows[tCh] + Math.Max(1, ev.R1 - ev.R0)) * secPerRow;
                                double envDropDb = FilterMaskAndCoherencePrimitives.EstimateSidDecayDropDb(pBaseA, pBaseD, pEffS, chainDurS);
                                midiPortaEnvOk = envDropDb <= 3.0;
                            }
                        }

                        bool isMidiPortamento = ev.PortaTime > 0 &&
                                                midiPortaEnvOk &&
                                                samePatchForPorta &&
                                                prevEvC is not null &&
                                                prevEvC.Trk == ev.Trk &&
                                                prevEvC.Pitch != ev.Pitch &&
                                                (ev.PortaSourceNote is null || ev.PortaSourceNote == prevEvC.Pitch) &&
                                                Math.Abs(ev.Pitch - prevEvC.Pitch) <= 24 &&
                                                (prevEndedEnd[tCh] == r || prevEvC.R1 == r) &&
                                                r > 0 &&
                                                chRows[tCh][r - 1].Note != Gt2Constants.NoteKeyOff;

                        int? slurPortaData = isMidiPortamento
                            ? (ev.PortaTime <= 20 ? stPortaFast : (ev.PortaTime <= 60 ? stPortaExpr : stPortaMed))
                            : (canLegatoTransition && hasMidiBend) ? stPortaFast
                            : isLyricalLeapUp ? stPortaExpr
                            : isCantabileStepSlur ? 0x00
                            : null;

                        if (slurPortaData is { } portaData)
                        {
                            curSlurRows[tCh] += ev.R1 - ev.R0;
                            curSlurNotes[tCh]++;
                            chRows[tCh][r].Inst = 0;
                            chRows[tCh][r].Cmd = Gt2Constants.CmdTonePorta;
                            chRows[tCh][r].Data = (byte)portaData;
                            if (curSoundingInst[tCh] == 0)
                                curSoundingInst[tCh] = inst;
                            if (prevEndedHasAdSr[tCh] && !curSoundingHasAdSr[tCh])
                            {
                                curSoundingAd[tCh] = prevEndedAd[tCh];
                                curSoundingSr[tCh] = prevEndedSr[tCh];
                                curSoundingHasAdSr[tCh] = true;
                            }
                            else if (!curSoundingHasAdSr[tCh] && insDef is not null)
                            {
                                curSoundingAd[tCh] = insDef.Ad;
                                curSoundingSr[tCh] = insDef.Sr;
                                curSoundingHasAdSr[tCh] = true;
                            }
                        }
                        else
                        {
                            curSlurRows[tCh] = ev.R1 - ev.R0;
                            curSlurNotes[tCh] = 1;
                            curSoundingInst[tCh] = inst;
                            if (isHarpEcho)
                            {
                                byte[] echoSrTable = [0x79, 0x59, 0x49, 0x39];
                                chRows[tCh][r].Cmd = Gt2Constants.CmdSetSr;
                                chRows[tCh][r].Data = echoSrTable[Math.Min(echoStepCnt[tCh] - 1, echoSrTable.Length - 1)];
                            }
                            else if (insDef is not null && scaledS < insDef.BaseS)
                            {
                                chRows[tCh][r].Cmd = Gt2Constants.CmdSetSr;
                                chRows[tCh][r].Data = (byte)((scaledS << 4) | insDef.BaseR);
                            }

                            if (insDef is not null && !insDef.IsChord && !isHarpEcho)
                            {
                                static double GetSidAttS(int attackNibble) =>
                                    FilterMaskAndCoherencePrimitives.SidAttackSecTable[Math.Clamp(attackNibble, 0, 15)];

                                int baseA = (insDef.Ad >> 4) & 0x0F;
                                int baseD = insDef.Ad & 0x0F;
                                double evDurS = Math.Max(1, ev.R1 - ev.R0) * secPerRow;
                                double maxAttS = 0.65 * evDurS;
                                bool slowAttackForNote = baseA > 0 && GetSidAttS(baseA) > maxAttS;
                                int targetA = baseA;
                                int targetD = baseD;

                                if (slowAttackForNote && (chRows[tCh][r].Cmd == Gt2Constants.CmdNone || chRows[tCh][r].Cmd == Gt2Constants.CmdSetSr))
                                {
                                    int shortA = baseA;
                                    while (shortA > 0 && GetSidAttS(shortA) > maxAttS)
                                        shortA--;
                                    targetA = shortA;
                                }

                                bool isSustAdInst = insDef.BaseS >= 4 &&
                                                    !insDef.IsPercussion;
                                // Do not shorten Decay right before a contiguous MIDI portamento glide or a
                                // feasible bowed/wind legato slur continuation on the same track.
                                bool canNextSlurHere = tCh is (0 or 1)
                                    && isBowedOrWind
                                    && insDef.BaseS >= 8
                                    && MusicMath.Mod(ev.R1, barRows) != 0
                                    && (ev.R1 - ev.R0) < 6;
                                bool hasPortaOrSlurContinuation = isSustAdInst && ev.R1 >= 0 && ev.R1 < totalRows
                                    && rowActive[ev.R1].Any(nx =>
                                        nx.Id != eid && nx.R0 == ev.R1 && nx.Trk == ev.Trk
                                        && nx.Pitch != ev.Pitch
                                        && ((nx.PortaTime > 0 && Math.Abs(nx.Pitch - ev.Pitch) <= 24)
                                            || (canNextSlurHere
                                                && Math.Abs(nx.Pitch - ev.Pitch) <= 16
                                                && Math.Abs(nx.Dyn - ev.Dyn) < 0.20)));
                                bool slowDecayForSustain = false;
                                if (isSustAdInst && ev.Dyn < 0.48)
                                {
                                    if (!slowAttackForNote && baseA >= 3 && insDef.BaseS >= 8)
                                    {
                                        int softA = Math.Min(11, baseA + 1);
                                        while (softA > baseA && GetSidAttS(softA) > 0.30 * evDurS)
                                            softA--;
                                        targetA = softA;
                                    }
                                    if (baseA <= 3 && baseD >= 7 && evDurS <= 0.45 && ev.Dyn < 0.42 && !hasPortaOrSlurContinuation)
                                    {
                                        int dDrop = ev.Dyn < 0.16 ? 4 : (ev.Dyn < 0.26 ? 3 : (ev.Dyn < 0.34 ? 2 : 1));
                                        int minTargetD = Math.Max(4, baseD - dDrop);
                                        // Guard against double envelope collapse on short notes when Sustain was already lowered:
                                        // only step Decay down while the extra drop over this note's own duration stays modest.
                                        double baseDropDb = FilterMaskAndCoherencePrimitives.EstimateSidDecayDropDb(targetA, baseD, scaledS, evDurS);
                                        int chosenD = baseD;
                                        for (int candD = baseD - 1; candD >= minTargetD; candD--)
                                        {
                                            double candDropDb = FilterMaskAndCoherencePrimitives.EstimateSidDecayDropDb(targetA, candD, scaledS, evDurS);
                                            if (candDropDb - baseDropDb <= 4.5)
                                                chosenD = candD;
                                            else
                                                break;
                                        }
                                        targetD = chosenD;
                                    }
                                }
                                else if (insDef.BaseS == 0 && ev.Dyn < 0.72 && chRows[tCh][r].Cmd == Gt2Constants.CmdNone)
                                {
                                    // Pluck/percussive instruments have Sustain=0, so 6xy has no effect.
                                    // Gently tighten Decay via 5xy (CmdSetAd) for softer dynamics.
                                    if (baseD >= 5)
                                    {
                                        int dDrop = (int)Math.Round(Math.Clamp((0.72 - ev.Dyn) / 0.64, 0.0, 1.0) * 3.0);
                                        if (dDrop > 0)
                                        {
                                            int softD = Math.Max(3, baseD - dDrop);
                                            if (softD != baseD)
                                                targetD = softD;
                                        }
                                    }
                                }

                                // On slow-decay patches (e.g. AD=3E, D=14=15 s) short notes never leave the 0xFF
                                // peak, so 6xy (CmdSetSr) delivers ~0 dB attenuation. Physically tighten Decay
                                // toward the requested Sustain attenuation when the envelope lags behind it.
                                if (isSustAdInst && scaledS < insDef.BaseS && !hasPortaOrSlurContinuation
                                    && TryTightenSlowDecayForSustain(targetA, targetD, insDef.BaseS, scaledS, evDurS) is { } tightenedD)
                                {
                                    targetD = tightenedD;
                                    slowDecayForSustain = true;
                                }

                                if (targetA != baseA || targetD < baseD)
                                {
                                    byte softAd = (byte)((targetA << 4) | targetD);
                                    int maxCloneCap = maxRamBytes is not null ? 56 : byte.MaxValue;
                                    if ((slowAttackForNote || slowDecayForSustain || (isSustAdInst && ev.Dyn < 0.48)) &&
                                        chRows[tCh][r].Cmd == Gt2Constants.CmdSetSr &&
                                        usedInstSet.Count < maxCloneCap && instruments.Count < byte.MaxValue && srCloneCache.Count < 12)
                                    {
                                        byte srArg = chRows[tCh][r].Data;
                                        var ckSrAd = (inst, softAd, srArg);
                                        if (!srCloneCache.TryGetValue(ckSrAd, out int cid))
                                        {
                                            var cloneIns = insDef.Clone();
                                            cloneIns.Id = instruments.Count + 1;
                                            cloneIns.Ad = softAd;
                                            cloneIns.Sr = srArg;
                                            cloneIns.PrimaryLayerVol = 15; // srArg already incorporates PrimaryLayerVol + dynamics scaling
                                            cloneIns.BakedFromInstId = insDef.BakedFromInstId > 0 ? insDef.BakedFromInstId : inst;
                                            cloneIns.DualLayerInstId = 0;
                                            cloneIns.ExtraLayers = null;
                                            cloneIns.IsMelodicClone = true;
                                            instruments.Add(cloneIns);
                                            cid = cloneIns.Id;
                                            if (cloneIns.LufsProfile is not null)
                                                songLufsProfile[cid.ToString()] = cloneIns.LufsProfile;
                                            instMaxWtRel[cid] = instMaxWtRel.GetValueOrDefault(inst, 0);
                                            if (cantabileSlurInsts.Contains(inst))
                                                cantabileSlurInsts.Add(cid);
                                            srCloneCache[ckSrAd] = cid;
                                        }
                                        inst = cid;
                                        insDef = instruments[inst - 1];
                                        curSoundingInst[tCh] = inst;
                                        usedInstSet.Add(inst);
                                        chRows[tCh][r].Inst = (byte)inst;
                                        chRows[tCh][r].Cmd = Gt2Constants.CmdNone;
                                        chRows[tCh][r].Data = 0;
                                        scaledS = insDef.BaseS;
                                    }
                                    else if (chRows[tCh][r].Cmd == Gt2Constants.CmdNone
                                        || ((slowAttackForNote || slowDecayForSustain) && chRows[tCh][r].Cmd == Gt2Constants.CmdSetSr))
                                    {
                                        if (chRows[tCh][r].Cmd == Gt2Constants.CmdSetSr)
                                            scaledS = EffectiveBaseS(insDef); // 5xy replaces 6xy, so keep ev.OrigSr aligned with emitted hardware sustain.
                                        chRows[tCh][r].Cmd = Gt2Constants.CmdSetAd;
                                        chRows[tCh][r].Data = softAd;
                                    }
                                }
                            }
                        }

                        if (slurPortaData is null && insDef is not null)
                        {
                            var (effHdrAd, effHdrSr) = FilterMaskAndCoherencePrimitives.ResolveEffectiveAdsr(insDef, tables);
                            curSoundingAd[tCh] = chRows[tCh][r].Cmd == Gt2Constants.CmdSetAd ? chRows[tCh][r].Data : effHdrAd;
                            curSoundingSr[tCh] = chRows[tCh][r].Cmd == Gt2Constants.CmdSetSr ? chRows[tCh][r].Data : effHdrSr;
                            curSoundingHasAdSr[tCh] = true;
                        }

                        int prevHoldEnd = (curEvObj[tCh] is { } co && co.Pitch == ev.Pitch) ? curEnd[tCh] : 0;
                        int sameRoleUnisonEnd = distinct
                            .Where(e => e.PrefCh == tCh && e.Pitch == ev.Pitch)
                            .Select(e => e.R1)
                            .DefaultIfEmpty(ev.R1)
                            .Max();
                        ev.OrigInst = inst;
                        int evEffBaseS = insDef is not null ? EffectiveBaseS(insDef) : 0;
                        ev.OrigSr = (insDef is not null && scaledS < evEffBaseS) ? (byte)((scaledS << 4) | insDef.BaseR) : (byte)0;
                        curEvId[tCh] = eid;
                        curEvObj[tCh] = ev;
                        curEnd[tCh] = step3bFreeUntil ?? Math.Max(ev.R1, Math.Max(prevHoldEnd, sameRoleUnisonEnd));
                        curR0[tCh] = ev.R0;
                        curGtNote[tCh] = gtN;
                        evAssignedCh[eid] = tCh;
                        chBusy[tCh] = true;
                        silentRows[tCh] = 0;
                    }
                    else
                    {
                        evAssignedCh[eid] = null;
                        if (ev.R0 == r)
                            droppedAtRow[r].Add(ev);
                    }
                }
            }

            // Split-and-Resume: Restore Interrupted Sustaining Notes (Stage 1)
            for (int ch = 0; ch < numCh; ch++)
            {
                if (!chBusy[ch] && silentRows[ch] == 0 && prevEndedObj[ch] is { } prevEnded)
                {
                    var activeIdsNow = new HashSet<int>();
                    var activePitchesNow = new HashSet<int>();
                    for (int c = 0; c < numCh; c++)
                    {
                        if (chBusy[c] && curEvId[c] is { } cid)
                            activeIdsNow.Add(cid);
                        if (chBusy[c] && curEvObj[c] is { } co)
                            activePitchesNow.Add(co.Pitch);
                    }
                    int endedP = prevEnded.Pitch;
                    InstrumentFamily endedFam = SidTables.GetInstrumentFamily(prevEnded.Progs);
                    int endedPrio = prevEnded.Prio;

                    var sustainCands = distinct.Where(e =>
                        e.PrefCh == ch &&
                        e.R0 < r && r < e.R1 &&
                        (e.R1 - r) >= 2 &&
                        !activeIdsNow.Contains(e.Id) &&
                        !activePitchesNow.Contains(e.Pitch) &&
                        ((e.Pitch == endedP && (SidTables.GetInstrumentFamily(e.Progs) == endedFam || e.Trk == prevEnded.Trk)) ||
                         (ch == 2 && (e.R1 - r) >= 2 && (SidTables.GetInstrumentFamily(e.Progs) == endedFam || e.Trk == prevEnded.Trk)) ||
                         (SidTables.GetInstrumentFamily(e.Progs) == endedFam && e.Prio >= endedPrio && (e.R1 - r) >= 6))).ToList();

                    if (sustainCands.Count > 0)
                    {
                        int nActS = distinct.Count;
                        sustainCands.Sort((a, b) =>
                        {
                            var ka = (a.Pitch == endedP ? 1 : 0, evAssignedCh.GetValueOrDefault(a.Id) == ch ? 1 : 0, ComputeEventProminence(a, r, 0, nActS, barPrimaryBassTrk, barRows), a.R1 - r);
                            var kb = (b.Pitch == endedP ? 1 : 0, evAssignedCh.GetValueOrDefault(b.Id) == ch ? 1 : 0, ComputeEventProminence(b, r, 0, nActS, barPrimaryBassTrk, barRows), b.R1 - r);
                            return kb.CompareTo(ka);
                        });

                        int fluteCountS = distinct.Count(evX => evX.Progs.Overlaps(GmPrograms.Flutes));
                        bool isTuttiS = barTuttiMap.GetValueOrDefault(MusicMath.FloorDiv(r, barRows), false);
                        QuantizedEvent? chosenS = null;
                        int instS = 0;
                        foreach (var candS in sustainCands)
                        {
                            int candInst = candS.OrigInst ?? 0;
                            if (candInst == 0)
                            {
                                (candInst, _) = ResolveInstForEv(candS, ch, GetSecId(r), fluteCountS, isTuttiS);
                                if (candInst >= 1 && candInst <= instruments.Count)
                                    candS.OrigInst = candInst;
                            }
                            if (candInst >= 1 && candInst <= instruments.Count)
                            {
                                chosenS = candS;
                                instS = candInst;
                                break;
                            }
                        }
                        if (chosenS is null)
                            continue;
                        var sEv = chosenS;
                        int gtN = MidiParser.MidiPitchToGt(sEv.Pitch, instMaxWtRel.GetValueOrDefault(instS, 0));

                        int prevInsOnCh = curSoundingInst[ch] > 0 ? curSoundingInst[ch]
                            : (r > 0 && chActiveEv[ch][r - 1] is not null ? chInstAt[ch][r - 1] : 0);
                        var insDefS = instruments[instS - 1];
                        var prevInsDefS = (prevInsOnCh >= 1 && prevInsOnCh <= instruments.Count) ? instruments[prevInsOnCh - 1] : insDefS;
                        string sNameLow = insDefS.Name.ToLowerInvariant();
                        string pNameLow = prevInsDefS.Name.ToLowerInvariant();
                        bool isLegatoResume = ch != 2 &&
                                              prevInsOnCh > 0 &&
                                              instS == prevInsOnCh &&
                                              !insDefS.IsPercussion &&
                                              !prevInsDefS.IsPercussion &&
                                              insDefS.BaseS >= 8 &&
                                              prevInsDefS.BaseS >= 8 &&
                                              (BowedOrWindKeywords.Any(k => sNameLow.Contains(k, StringComparison.Ordinal)) || cantabileSlurInsts.Contains(instS)) &&
                                              (BowedOrWindKeywords.Any(k => pNameLow.Contains(k, StringComparison.Ordinal)) || cantabileSlurInsts.Contains(prevInsOnCh)) &&
                                              endedP >= 0 &&
                                              Math.Abs(sEv.Pitch - endedP) <= 16 &&
                                              r > 0 &&
                                              chRows[ch][r - 1].Note != Gt2Constants.NoteKeyOff;

                        bool needRetrigger = (sEv.Pitch != endedP) || (prevInsOnCh != instS);
                        if (isLegatoResume)
                        {
                            if (sEv.Pitch != endedP)
                            {
                                chRows[ch][r].Note = (byte)gtN;
                                chRows[ch][r].Inst = 0;
                                chRows[ch][r].Cmd = Gt2Constants.CmdTonePorta;
                                chRows[ch][r].Data = 0x00;
                                needRetrigger = true;
                            }
                            else
                            {
                                needRetrigger = false;
                            }
                        }
                        else if (needRetrigger)
                        {
                            chRows[ch][r].Note = (byte)gtN;
                            chRows[ch][r].Inst = (byte)instS;
                            int effBaseSCont = EffectiveBaseS(insDefS);
                            int scaledSCont = effBaseSCont > 0 && sEv.Dyn > 0.0
                                ? Math.Max(1, Math.Min(effBaseSCont, (int)(effBaseSCont * sEv.Dyn + 0.5)))
                                : 0;
                            double curLufsS = MidiParser.GetInstLufs(instS, sEv.Pitch, profileDict: songLufsProfile);
                            bool isLeadS = sEv.PrefCh is { } pCs ? pCs is 0 or 3 or 6 : ch == 0;
                            bool isBassS = sEv.PrefCh is { } pCb ? pCb is 2 or 5 or 8 : ch == 2;
                            if (isLeadS && instS > 0 && instS <= instruments.Count && !insDefS.IsChord && !insDefS.IsPercussion)
                            {
                                lastLeadInstCh0 = instS;
                                lastLeadPitchCh0 = sEv.Pitch;
                                lastLeadDynCh0 = sEv.Dyn;
                                lastLeadRCh0 = Math.Max(lastLeadRCh0, sEv.R1);
                            }
                            var otherLufsS = new List<double>();
                            double? ch0LufsS = null;
                            foreach (int oc in allChTuple)
                            {
                                if (oc == ch || curEvObj[oc] is null || curEnd[oc] <= r)
                                    continue;
                                int ocInst = curSoundingInst[oc] > 0 ? curSoundingInst[oc] : chRows[oc][curR0[oc]].Inst;
                                if (ocInst <= 0 || ocInst > instruments.Count || instruments[ocInst - 1].IsChord)
                                    continue;
                                var ocIns = instruments[ocInst - 1];
                                if (ocIns.IsPercussion)
                                    continue;
                                double vLs = MidiParser.GetInstLufs(ocInst, curEvObj[oc]!.Pitch, profileDict: songLufsProfile)
                                    + 20.0 * Math.Log10(Math.Clamp(curEvObj[oc]!.Dyn, 1.0 / 15.0, 1.0));
                                otherLufsS.Add(vLs);
                                bool ocIsLead = curEvObj[oc]!.PrefCh is { } oPc ? oPc is 0 or 3 or 6 : oc == 0;
                                if (ocIsLead)
                                    ch0LufsS = ch0LufsS is { } prevLs ? Math.Max(prevLs, vLs) : vLs;
                            }

                            if (!isLeadS && ch0LufsS is null && lastLeadInstCh0 > 0 && (r - lastLeadRCh0) <= 24)
                            {
                                bool lastIsPerc = lastLeadInstCh0 <= instruments.Count && instruments[lastLeadInstCh0 - 1].IsPercussion;
                                if (!lastIsPerc)
                                    ch0LufsS = MidiParser.GetInstLufs(lastLeadInstCh0, lastLeadPitchCh0, profileDict: songLufsProfile)
                                        + 20.0 * Math.Log10(Math.Clamp(lastLeadDynCh0, 1.0 / 15.0, 1.0));
                            }

                            scaledSCont = ComputeBalancedSustain(
                                effBaseSCont, scaledSCont, curLufsS,
                                isLeadS, isBassS, insDefS.IsPercussion,
                                otherLufsS, ch0LufsS);

                            if (scaledSCont < insDefS.BaseS)
                            {
                                int baseAS = (insDefS.Ad >> 4) & 0x0F;
                                int baseDS = insDefS.Ad & 0x0F;
                                double sEvDurS = Math.Max(1, sEv.R1 - r) * secPerRow;
                                byte srArgS = (byte)((scaledSCont << 4) | insDefS.BaseR);
                                if (!insDefS.IsPercussion && !insDefS.IsChord
                                    && TryTightenSlowDecayForSustain(baseAS, baseDS, insDefS.BaseS, scaledSCont, sEvDurS) is { } tightenedDS)
                                {
                                    byte softAdS = (byte)((baseAS << 4) | tightenedDS);
                                    int maxCloneCapS = maxRamBytes is not null ? 56 : byte.MaxValue;
                                    if (usedInstSet.Count < maxCloneCapS && instruments.Count < byte.MaxValue && srCloneCache.Count < 12)
                                    {
                                        var ckSrAdS = (instS, softAdS, srArgS);
                                        if (!srCloneCache.TryGetValue(ckSrAdS, out int cidS))
                                        {
                                            var cloneInsS = insDefS.Clone();
                                            cloneInsS.Id = instruments.Count + 1;
                                            cloneInsS.Ad = softAdS;
                                            cloneInsS.Sr = srArgS;
                                            cloneInsS.PrimaryLayerVol = 15;
                                            cloneInsS.BakedFromInstId = insDefS.BakedFromInstId > 0 ? insDefS.BakedFromInstId : instS;
                                            cloneInsS.DualLayerInstId = 0;
                                            cloneInsS.ExtraLayers = null;
                                            cloneInsS.IsMelodicClone = true;
                                            instruments.Add(cloneInsS);
                                            cidS = cloneInsS.Id;
                                            if (cloneInsS.LufsProfile is not null)
                                                songLufsProfile[cidS.ToString()] = cloneInsS.LufsProfile;
                                            instMaxWtRel[cidS] = instMaxWtRel.GetValueOrDefault(instS, 0);
                                            if (cantabileSlurInsts.Contains(instS))
                                                cantabileSlurInsts.Add(cidS);
                                            srCloneCache[ckSrAdS] = cidS;
                                        }
                                        instS = cidS;
                                        insDefS = instruments[instS - 1];
                                        usedInstSet.Add(instS);
                                        chRows[ch][r].Inst = (byte)instS;
                                        chRows[ch][r].Cmd = Gt2Constants.CmdNone;
                                        chRows[ch][r].Data = 0;
                                        sEv.OrigSr = 0;
                                        curSoundingAd[ch] = softAdS;
                                        curSoundingSr[ch] = srArgS;
                                    }
                                    else
                                    {
                                        chRows[ch][r].Cmd = Gt2Constants.CmdSetAd;
                                        chRows[ch][r].Data = softAdS;
                                        sEv.OrigSr = 0;
                                        curSoundingAd[ch] = softAdS;
                                        curSoundingSr[ch] = insDefS.Sr;
                                    }
                                }
                                else
                                {
                                    chRows[ch][r].Cmd = Gt2Constants.CmdSetSr;
                                    chRows[ch][r].Data = srArgS;
                                    sEv.OrigSr = scaledSCont < effBaseSCont ? srArgS : (byte)0;
                                    var (effAdS, _) = FilterMaskAndCoherencePrimitives.ResolveEffectiveAdsr(insDefS, tables);
                                    curSoundingAd[ch] = effAdS;
                                    curSoundingSr[ch] = srArgS;
                                }
                            }
                            else
                            {
                                sEv.OrigSr = 0;
                                var (effAdS, effSrS) = FilterMaskAndCoherencePrimitives.ResolveEffectiveAdsr(insDefS, tables);
                                curSoundingAd[ch] = effAdS;
                                curSoundingSr[ch] = effSrS;
                            }
                            curSoundingInst[ch] = instS;
                            curSoundingHasAdSr[ch] = true;
                        }

                        curEvId[ch] = sEv.Id;
                        curEvObj[ch] = sEv;
                        curEnd[ch] = sEv.R1;
                        if (needRetrigger)
                            curR0[ch] = r;
                        else if (evAssignedCh.TryGetValue(sEv.Id, out int? acS) && acS == ch)
                            curR0[ch] = sEv.R0;
                        else
                            curR0[ch] = r > 0 ? chR0At[ch][r - 1] : r;
                        curGtNote[ch] = gtN;
                        evAssignedCh[sEv.Id] = ch;
                        chBusy[ch] = true;
                        silentRows[ch] = 0;
                    }
                }

                if (!chBusy[ch])
                {
                    curEvId[ch] = null;
                    curEvObj[ch] = null;
                    curR0[ch] = 0;
                    curGtNote[ch] = 0;
                    curSoundingAd[ch] = 0;
                    curSoundingSr[ch] = 0;
                    curSoundingInst[ch] = 0;
                    curSoundingHasAdSr[ch] = false;
                    curSlurRows[ch] = 0;
                    curSlurNotes[ch] = 0;
                    if (silentRows[ch] == 0)
                        chRows[ch][r].Note = Gt2Constants.NoteKeyOff;
                    silentRows[ch]++;
                }
                else
                {
                    chActiveEv[ch][r] = curEvObj[ch];
                    chPitchAt[ch][r] = curGtNote[ch];
                    chR0At[ch][r] = curR0[ch];
                    chInstAt[ch][r] = curSoundingInst[ch];
                    if (chRows[ch][r].Note == Gt2Constants.NoteRest && chRows[ch][r].Cmd == Gt2Constants.CmdNone && curEvObj[ch] is { } evS)
                    {
                        int relR = r - curR0[ch];
                        int r0Ins = chInstAt[ch][r] != 0 ? chInstAt[ch][r] : chRows[ch][curR0[ch]].Inst;
                        bool canCc1Vib = numCh == 3 ? (ch is 0 or 1) : (evS.PrefCh != 2);
                        if (canCc1Vib && relR >= 2 && evS.Cc1 >= 32)
                        {
                            if (r0Ins >= 1 && r0Ins <= instruments.Count && instruments[r0Ins - 1].StPtr == 0)
                            {
                                chRows[ch][r].Cmd = Gt2Constants.CmdVibrato;
                                chRows[ch][r].Data = (byte)stVibExpr;
                            }
                        }
                    }
                }
            }
        }

        ApplyEnsembleMicroDetune(
            chRows, chActiveEv, chInstAt, instruments, totalRows, numCh, secPerRow, msAlloc, stDetune, isNtsc);

        if (msAlloc >= 2)
        {
            ApplyHighSpeedMultiplexing(
                chRows, chActiveEv, droppedAtRow, instruments, tables, instMaxWtRel,
                usedInstSet, totalRows, numCh, effVoiceAlloc, msAlloc, autotuneSecs);
        }

        var percPlacedMeta = new Dictionary<(int Ch, int Row), PercPlacedMeta>();
        var percInstMap = autotune ? autotuneRes?.PercInstMap : null;
        var secFtMapPerc = autotune ? autotuneRes?.SectionFtPtrsByChip : null;

        int stage2FusedDrums = Stage2Percussion.MultiplexStage2Percussion(
            percEvents, totalRows, barRows, chRows, chActiveEv,
            chPitchAt, chR0At, chInstAt, instruments, instMaxWtRel,
            songLufsProfile, percPlacedMeta, percInstMap, tables,
            multispeed, secFtMapPerc, GetSecId, effectiveClassicFallback, chipModels,
            hasAnyQuietDropSpans ? HasActiveMasterVolDrop : null,
            secPerRow);

        var droppedMelEvents = new List<QuantizedEvent>();
        foreach (var rEvs in droppedAtRow)
        {
            foreach (var ev in rEvs)
            {
                if ((!evAssignedCh.TryGetValue(ev.Id, out int? ac) || ac is null) &&
                    !ev.IsDrum &&
                    !GmPrograms.AllPercProgs.Contains(ev.Prog) &&
                    ev.Dyn >= 0.55 &&
                    ev.R1 > ev.R0 &&
                    !ev.IsChord &&
                    !ev.IsReverbEcho)
                {
                    droppedMelEvents.Add(ev);
                }
            }
        }

        var audibilityMap = Stage3Fx.ComputeChannelAudibilityMap(
            chRows, chActiveEv, chInstAt, totalRows, instruments, tables, secPerRow, audibilityMode);

        if (maxRamBytes is null && droppedMelEvents.Count > 0)
        {
            int oppFilled = Stage2Percussion.FillOpportunisticVoiceSlots(
                droppedMelEvents, totalRows, chRows, chActiveEv,
                chPitchAt, chR0At, chInstAt, instruments, instMaxWtRel,
                evAssignedCh, usedInstSet, ResolveInstForEv, GetSecId,
                rowActive, barTuttiMap, barRows, chTailRing, maxRamBytes,
                audibilityMap, chipAffinityMap);
            if (oppFilled > 0)
            {
                audibilityMap = Stage3Fx.ComputeChannelAudibilityMap(
                    chRows, chActiveEv, chInstAt, totalRows, instruments, tables, secPerRow, audibilityMode);
            }
        }

        Stage3Fx.ApplyRingmodBells(
            chRows, chActiveEv, chInstAt, totalRows, instruments, instMaxWtRel,
            tables, secPerRow, multispeed, chTailRing, percPlacedMeta,
            sidModel, autotune, audibilityMap);

        bool hasExtraVoiceLayers = instruments.Any(ins => ins.ExtraLayers is { Count: > 0 });
        if (layering && ((autotune && numSids >= 2) || hasExtraVoiceLayers) && maxRamBytes is null)
        {
            Stage3Fx.ApplyDualVoiceLayering(
                chRows, chActiveEv, chInstAt, totalRows, instruments, instMaxWtRel,
                audibilityMap, chTailRing, tables, multispeed, secPerRow, chipModels);
        }

        if (!(reverb is null && (autotune || (effVoiceAlloc == "poly" && polySpillCount > 0))))
        {
            Stage3Fx.InjectHardwareReverbEcho(
                chRows, chActiveEv, totalRows, instruments, instMaxWtRel,
                secPerRow, reverb, maxRamBytes, barRows, chTailRing);
        }

        var origInstFp = new Dictionary<int, int>(instruments.Count);
        for (int idxIns = 1; idxIns <= instruments.Count; idxIns++)
        {
            var insD = instruments[idxIns - 1];
            origInstFp[idxIns] = insD.FtPtr;
            if (!(insD.IsPerNoteFilter && insD.FtPtr > 0))
                insD.FtPtr = 0;
        }

        var secFtMap = autotune ? autotuneRes?.SectionFtPtrs : null;
        var secFtMapByChip = autotune ? autotuneRes?.SectionFtPtrsByChip : null;
        var globalFiltInstsBySec = new Dictionary<int, HashSet<int>>();

        if (numSids >= 2 && totalRows > 0 && (secFtMap is not null || secFtMapByChip is not null))
        {
            var lbToParentG = new Dictionary<int, int>();
            for (int pIdxG = 1; pIdxG <= instruments.Count; pIdxG++)
            {
                int lbG = instruments[pIdxG - 1].DualLayerInstId;
                if (lbG > 0)
                    lbToParentG[lbG] = pIdxG;
            }
            for (int chipG = 0; chipG < numSids; chipG++)
            {
                IReadOnlyDictionary<int, int>? cFtG = (secFtMapByChip is not null && secFtMapByChip.TryGetValue(chipG, out var fmG))
                    ? fmG
                    : (chipG == 0 ? secFtMap : null);
                if (cFtG is null || cFtG.Count == 0)
                    continue;
                var (cc0, cc1, cc2) = DualSid.ChipChannels(chipG);
                int[] cChsG = [cc0, cc1, cc2];
                for (int rg = 0; rg < totalRows; rg++)
                {
                    int sIdG = GetSecId(rg);
                    int fpG = cFtG.GetValueOrDefault(sIdG, 0);
                    if (fpG < 1 || fpG > tables.FtL.Count || tables.FtL[fpG - 1] < 0x80 || tables.FtL[fpG - 1] == Gt2Constants.TableEndJump)
                        continue;
                    int maskG = tables.FtR[fpG - 1] & 0x07;
                    if (maskG == 0)
                        continue;
                    for (int lcG = 0; lcG < 3; lcG++)
                    {
                        if ((maskG & (1 << lcG)) == 0)
                            continue;
                        int chG = cChsG[lcG];
                        byte nbG = chRows[chG][rg].Note;
                        int insG = chRows[chG][rg].Inst;
                        if (nbG < Gt2Constants.NoteMin || nbG > Gt2Constants.NoteMax || insG <= 0 || insG > instruments.Count)
                            continue;
                        var insDg = instruments[insG - 1];
                        if (insDg.IsPercussion || insDg.IsRingmodModulator)
                            continue;
                        if (!globalFiltInstsBySec.TryGetValue(sIdG, out var gSet))
                        {
                            gSet = [];
                            globalFiltInstsBySec[sIdG] = gSet;
                        }
                        gSet.Add(lbToParentG.GetValueOrDefault(insG, insG));
                    }
                }
            }
        }

        // GT2-accurate 3xx (CmdTonePorta) continuation: GT2 only steps toneportamento on rows
        // where 3xx is explicitly present. Repeat 3xx on subsequent free sustain (NoteRest/CmdNone)
        // rows until target_freq is reached so large intervals never stall flat mid-glide.
        if (tables.StL.Count > 0 && tables.StR.Count > 0 && secPerRow > 0.0)
        {
            double clkHz = isNtsc ? 1022727.0 : 985248.0;
            double fpsHz = isNtsc ? GmPrograms.NtscFps : GmPrograms.PalFps;
            double effMs = multispeed == 0 ? 0.5 : Math.Max(1, multispeed);
            // Conservative tick count per row (tick 0 prepares note state; remaining ticks step glide).
            int ticksPerRow = Math.Max(1, (int)Math.Floor(secPerRow * fpsHz * effMs) - 1);

            int Gt2NoteFreqWord(int gtNote)
            {
                int n = Math.Clamp(gtNote, 0, 95);
                double hz = 440.0 * Math.Pow(2.0, (n - 57) / 12.0);
                return Math.Clamp((int)Math.Round(hz * 16777216.0 / clkHz), 0, 0xFFFF);
            }

            for (int chP = 0; chP < numCh; chP++)
            {
                int prevGtNote = -1;
                for (int rP = 0; rP < totalRows; rP++)
                {
                    var rowP = chRows[chP][rP];
                    if (rowP.Note is < Gt2Constants.NoteMin or > Gt2Constants.NoteMax)
                    {
                        if (rowP.Note == Gt2Constants.NoteKeyOff)
                            prevGtNote = -1;
                        continue;
                    }
                    int curGtNoteP = rowP.Note - Gt2Constants.NoteMin;
                    if (rowP.Cmd == Gt2Constants.CmdTonePorta && rowP.Data > 0 && prevGtNote >= 0 && prevGtNote != curGtNoteP)
                    {
                        int stIdx = rowP.Data - 1;
                        if (stIdx < tables.StL.Count && stIdx < tables.StR.Count)
                        {
                            byte sL = tables.StL[stIdx];
                            byte sR = tables.StR[stIdx];
                            int stepPerTick;
                            if ((sL & 0x80) != 0)
                            {
                                int n0 = Math.Clamp(curGtNoteP, 0, 95);
                                int n1 = Math.Clamp(n0 + 1, 0, 95);
                                int semitoneDiff = Math.Max(0, Gt2NoteFreqWord(n1) - Gt2NoteFreqWord(n0));
                                stepPerTick = sR < 32 ? (semitoneDiff >> sR) : 0;
                            }
                            else
                            {
                                stepPerTick = (sL << 8) | sR;
                            }

                            if (stepPerTick > 0)
                            {
                                int freqDelta = Math.Abs(Gt2NoteFreqWord(curGtNoteP) - Gt2NoteFreqWord(prevGtNote));
                                int ticksNeeded = (int)Math.Ceiling(freqDelta / (double)stepPerTick);
                                int rowsNeeded = (int)Math.Ceiling(ticksNeeded / (double)ticksPerRow);
                                byte portaData = rowP.Data;
                                for (int rr = rP + 1; rr < totalRows && rr < rP + rowsNeeded; rr++)
                                {
                                    if (chRows[chP][rr].Note != Gt2Constants.NoteRest || chRows[chP][rr].Cmd != Gt2Constants.CmdNone)
                                        break;
                                    chRows[chP][rr].Cmd = Gt2Constants.CmdTonePorta;
                                    chRows[chP][rr].Data = portaData;
                                }
                            }
                        }
                    }
                    prevGtNote = curGtNoteP;
                }
            }
        }

        var dryTwinFallbacks = autotune ? autotuneRes?.DryTwinMap : null;
        var phraseDryTwinTracksByChip = autotune ? autotuneRes?.PhraseDryTwinTracksByChip : null;
        for (int chipI = 0; chipI < numSids; chipI++)
        {
            IReadOnlyDictionary<int, int>? chipSecFt = (secFtMapByChip is not null && secFtMapByChip.TryGetValue(chipI, out var fm))
                ? fm
                : (chipI == 0 ? secFtMap : null);
            Stage3Fx.ApplyStage3FilterSovereignty(
                chRows, chActiveEv, totalRows, instruments, tables, origInstFp, chipSecFt, GetSecId,
                chipModels[chipI], multispeed, barRows, DualSid.ChipChannels(chipI), globalFiltInstsBySec, dryTwinFallbacks, secPerRow,
                chipIdx: chipI, phraseDryTwinTracksByChip: phraseDryTwinTracksByChip);
        }

        var sharedWtScaleCache = new Dictionary<(int WtPtr, string Sig), int>();
        var chipMasterVolTimeline = autotune ? autotuneRes?.ChipMasterVolTimeline : null;
        var residualAttenInstIds = autotune ? autotuneRes?.ResidualAttenInstIds : null;
        if (chipMasterVolTimeline is { Count: > 0 } && totalRows > 0)
        {
            // Validate speculative pre-allocation $D418 drops against the FINAL post-spillover,
            // post-layering, post-reverb channel placement so a melody, drum (incl. Stage-2 drums),
            // or any non-residual instrument that landed on this chip never suffers sudden ±9.5 dB
            // master-volume jumps mid-phrase.
            var validatedMv = new Dictionary<(int ChipIdx, int Row), byte>();
            var blockedResidualSpans = new List<(int ChipIdx, int R0, int R1, byte TargetVol)>();
            for (int cIdx = 0; cIdx < numSids; cIdx++)
            {
                var entries = chipMasterVolTimeline
                    .Where(kv => kv.Key.ChipIdx == cIdx && kv.Key.Row >= 0 && kv.Key.Row < totalRows)
                    .OrderBy(kv => kv.Key.Row)
                    .ToList();
                if (entries.Count == 0)
                    continue;
                var (vc0, vc1, vc2) = DualSid.ChipChannels(cIdx);
                byte prevEffective = 15;
                for (int ei = 0; ei < entries.Count; ei++)
                {
                    int rStart = entries[ei].Key.Row;
                    int rEnd = ei + 1 < entries.Count ? entries[ei + 1].Key.Row : totalRows;
                    byte targetVol = Math.Clamp(entries[ei].Value, (byte)1, (byte)15);
                    if (targetVol < 15)
                    {
                        bool blockedByPlacedForeground = false;
                        for (int vi = 0; vi < 3 && !blockedByPlacedForeground; vi++)
                        {
                            int vc = vi == 0 ? vc0 : (vi == 1 ? vc1 : vc2);
                            if (vc < 0 || vc >= numCh) continue;
                            var colRows = chRows[vc];
                            var colActive = chActiveEv[vc];

                            int curInst = 0;
                            bool gateOpen = false;
                            bool foundNoteState = false;
                            for (int back = rStart - 1; back >= 0 && (curInst == 0 || !foundNoteState); back--)
                            {
                                var br = colRows[back];
                                if (curInst == 0 && br.Inst > 0)
                                    curInst = br.Inst;
                                if (!foundNoteState)
                                {
                                    if (br.Note is (>= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax) or Gt2Constants.NoteKeyOn)
                                    {
                                        gateOpen = true;
                                        foundNoteState = true;
                                    }
                                    else if (br.Note == Gt2Constants.NoteKeyOff)
                                    {
                                        gateOpen = false;
                                        foundNoteState = true;
                                    }
                                }
                            }

                            for (int rr = rStart; rr < rEnd; rr++)
                            {
                                var row = colRows[rr];
                                if (row.Inst > 0)
                                    curInst = row.Inst;
                                bool isNoteOn = row.Note is (>= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax) or Gt2Constants.NoteKeyOn;
                                if (isNoteOn)
                                    gateOpen = true;
                                else if (row.Note == Gt2Constants.NoteKeyOff)
                                    gateOpen = false;

                                var aEv = colActive[rr];
                                if (aEv is not null && (aEv.IsMelodyRole || aEv.IsDrum))
                                {
                                    blockedByPlacedForeground = true;
                                    break;
                                }

                                bool voiceSounding = aEv is not null || isNoteOn || gateOpen;
                                if (voiceSounding && curInst >= 1 && curInst <= instruments.Count)
                                {
                                    var curDef = instruments[curInst - 1];
                                    bool isResidualInst = residualAttenInstIds is null
                                        || residualAttenInstIds.Contains(curInst)
                                        || (curDef.BakedFromInstId > 0 && residualAttenInstIds.Contains(curDef.BakedFromInstId));
                                    if (curDef.IsPercussion || !isResidualInst)
                                    {
                                        blockedByPlacedForeground = true;
                                        break;
                                    }
                                }
                            }
                        }
                        if (blockedByPlacedForeground)
                        {
                            blockedResidualSpans.Add((cIdx, rStart, rEnd, targetVol));
                            targetVol = 15;
                        }
                    }
                    if (targetVol != prevEffective)
                    {
                        validatedMv[(cIdx, rStart)] = targetVol;
                        prevEffective = targetVol;
                    }
                }
            }
            chipMasterVolTimeline = validatedMv;

            var mvSrBakeCache = new Dictionary<(int OrigInst, byte Sr), int>();
            bool TryBakeInstSrClone(int srcInstId, byte srArg, out int bakedInstId)
            {
                var bakeKey = (srcInstId, srArg);
                if (mvSrBakeCache.TryGetValue(bakeKey, out bakedInstId))
                    return true;
                if (instruments.Count >= byte.MaxValue || usedInstSet.Count >= byte.MaxValue)
                {
                    bakedInstId = 0;
                    return false;
                }
                var srcIns = instruments[srcInstId - 1];
                var cloneIns = srcIns.Clone();
                cloneIns.Id = instruments.Count + 1;
                cloneIns.Sr = srArg;
                if (cloneIns.WtPtr > 0 && cloneIns.WtPtr <= tables.WtL.Count)
                {
                    int origHdrS = srcIns.BaseS;
                    int targetS = (srArg >> 4) & 0x0F;
                    if (origHdrS > 0 && targetS < origHdrS)
                    {
                        cloneIns.WtPtr = TryCloneScaledWtForSustain(
                            tables, cloneIns.WtPtr, origHdrS, targetS, sharedWtScaleCache);
                    }
                }
                cloneIns.IsMelodicClone = !srcIns.IsPercussion;
                cloneIns.BakedFromInstId = srcIns.BakedFromInstId > 0 ? srcIns.BakedFromInstId : srcInstId;
                cloneIns.DrumLayerInstId = 0;
                cloneIns.DualLayerInstId = 0;
                cloneIns.ExtraLayers = null;
                cloneIns.AutoVariantRule = null;
                instruments.Add(cloneIns);
                bakedInstId = cloneIns.Id;
                usedInstSet.Add(bakedInstId);
                if (songLufsProfile.TryGetValue(srcInstId.ToString(), out var srcMvLp))
                    songLufsProfile[bakedInstId.ToString()] = srcMvLp;
                else if (cloneIns.LufsProfile is not null)
                    songLufsProfile[bakedInstId.ToString()] = cloneIns.LufsProfile;
                instMaxWtRel[bakedInstId] = instMaxWtRel.GetValueOrDefault(srcInstId, 0);
                mvSrBakeCache[bakeKey] = bakedInstId;
                return true;
            }

            // Per-voice attenuation fallback for residual instruments on chips whose $D418 drop was
            // cancelled by a co-located foreground voice (preserves foreground loudness untouched).
            if (blockedResidualSpans.Count > 0 && residualAttenInstIds is { Count: > 0 })
            {
                foreach (var (cIdx, r0, r1, targetVol) in blockedResidualSpans)
                {
                    double volRatio = Math.Clamp(targetVol / 15.0, 1.0 / 15.0, 1.0);
                    var (vc0, vc1, vc2) = DualSid.ChipChannels(cIdx);
                    int[] cChs = [vc0, vc1, vc2];
                    foreach (int vc in cChs)
                    {
                        if (vc < 0 || vc >= numCh)
                            continue;
                        for (int rr = r0; rr < r1; rr++)
                        {
                            var row = chRows[vc][rr];
                            if (row.Note is < Gt2Constants.NoteMin or > Gt2Constants.NoteMax)
                                continue;
                            int insId = row.Inst;
                            if (insId == 0)
                            {
                                for (int back = rr - 1; back >= 0; back--)
                                {
                                    if (chRows[vc][back].Inst > 0)
                                    {
                                        insId = chRows[vc][back].Inst;
                                        break;
                                    }
                                }
                            }
                            if (insId < 1 || insId > instruments.Count)
                                continue;
                            var insDef = instruments[insId - 1];
                            if (insDef.IsPercussion)
                                continue;
                            bool isResidual = residualAttenInstIds.Contains(insId)
                                || (insDef.BakedFromInstId > 0 && residualAttenInstIds.Contains(insDef.BakedFromInstId));
                            if (!isResidual)
                                continue;
                            byte curSr = row.Cmd == Gt2Constants.CmdSetSr ? row.Data : insDef.Sr;
                            int curS = (curSr >> 4) & 0x0F;
                            int curR = curSr & 0x0F;
                            if (curS <= 1)
                                continue;
                            int scaledS = Math.Clamp((int)Math.Round(curS * volRatio), 1, curS);
                            if (scaledS >= curS)
                                continue;
                            byte scaledSr = (byte)((scaledS << 4) | curR);
                            if (row.Cmd == Gt2Constants.CmdNone || row.Cmd == Gt2Constants.CmdSetSr)
                            {
                                chRows[vc][rr].Cmd = Gt2Constants.CmdSetSr;
                                chRows[vc][rr].Data = scaledSr;
                            }
                            else if (insDef.DrumLayerInstId == 0
                                && insDef.DualLayerInstId == 0
                                && insDef.ExtraLayers is not { Count: > 0 }
                                && TryBakeInstSrClone(insId, scaledSr, out int bakedId))
                            {
                                chRows[vc][rr].Inst = (byte)bakedId;
                                // Prevent subsequent note-ons/key-ons that omit Inst (0) from inheriting the attenuated clone.
                                for (int rr2 = rr + 1; rr2 < totalRows; rr2++)
                                {
                                    if (chRows[vc][rr2].Inst > 0)
                                        break;
                                    if (chRows[vc][rr2].Note is (>= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax) or Gt2Constants.NoteKeyOn)
                                    {
                                        chRows[vc][rr2].Inst = (byte)insId;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            foreach (var ((chipIdx, row), vol) in chipMasterVolTimeline.OrderBy(kv => kv.Key.ChipIdx).ThenBy(kv => kv.Key.Row))
            {
                if (chipIdx < 0 || chipIdx >= numSids || row < 0 || row >= totalRows)
                    continue;

                byte clampedVol = Math.Clamp(vol, (byte)0, (byte)15);
                var (c0, c1, c2) = DualSid.ChipChannels(chipIdx);
                int[] chipChs = [c2, c1, c0];

                int? FindBestFreeMasterVolCh(int targetRow)
                {
                    int? bestCh = null;
                    int bestRank = int.MaxValue;
                    foreach (int c in chipChs)
                    {
                        if (c < 0 || c >= numCh || chRows[c][targetRow].Cmd != Gt2Constants.CmdNone)
                            continue;

                        bool hasNoteOn = chRows[c][targetRow].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax;
                        bool isActive = chActiveEv[c][targetRow] is not null;
                        int rank = (isActive ? 2 : 0) + (hasNoteOn ? 1 : 0);
                        if (rank < bestRank)
                        {
                            bestRank = rank;
                            bestCh = c;
                            if (rank == 0)
                                break;
                        }
                    }
                    return bestCh;
                }

                if (FindBestFreeMasterVolCh(row) is { } chSel)
                {
                    chRows[chSel][row].Cmd = Gt2Constants.CmdSetMasterVol;
                    chRows[chSel][row].Data = clampedVol;
                    continue;
                }

                // All 3 channels at `row` already have a non-zero Cmd: try baking CmdSetSr into an instrument clone (up to byte.MaxValue instruments).
                bool placedByBake = false;
                foreach (int c in chipChs)
                {
                    if (c < 0 || c >= numCh)
                        continue;
                    if (chRows[c][row].Cmd != Gt2Constants.CmdSetSr)
                        continue;
                    if (chRows[c][row].Note is not (>= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax))
                        continue;
                    int insId = chRows[c][row].Inst;
                    if (insId < 1 || insId > instruments.Count)
                        continue;

                    byte srArg = chRows[c][row].Data;
                    if (!TryBakeInstSrClone(insId, srArg, out int bakedId))
                        continue;

                    chRows[c][row].Inst = (byte)bakedId;
                    chRows[c][row].Cmd = Gt2Constants.CmdSetMasterVol;
                    chRows[c][row].Data = clampedVol;
                    placedByBake = true;
                    break;
                }
                if (placedByBake)
                    continue;

                // Fallback: place 0x0D at row + 1 (if CmdNone and row + 1 isn't superseded by another ChipMasterVolTimeline entry).
                if (row + 1 < totalRows && !chipMasterVolTimeline.ContainsKey((chipIdx, row + 1)))
                {
                    bool nextHasMv = chipChs.Any(c => c >= 0 && c < numCh && chRows[c][row + 1].Cmd == Gt2Constants.CmdSetMasterVol);
                    if (!nextHasMv && FindBestFreeMasterVolCh(row + 1) is { } nextCh)
                    {
                        chRows[nextCh][row + 1].Cmd = Gt2Constants.CmdSetMasterVol;
                        chRows[nextCh][row + 1].Data = clampedVol;
                    }
                }
            }
        }

        ApplyWtSrScaling(
            chRows, totalRows, numCh, instruments, tables, songLufsProfile, instMaxWtRel, usedInstSet, sharedWtScaleCache);

        ApplyMidiPitchBends(
            chRows, chActiveEv, tables, totalRows, numCh, secPerRow, msAlloc, isNtsc);

        for (int idxLp = 1; idxLp <= instruments.Count; idxLp++)
        {
            if (songLufsProfile.TryGetValue(idxLp.ToString(), out var lpEntry))
                instruments[idxLp - 1].LufsProfile = lpEntry;
        }

        var (placedMelodic, placedDrums) = CountPlacedSourceEvents(chActiveEv, numCh, totalRows, percPlacedMeta.Count + stage2FusedDrums, bundledChordNoteCounts);
        if (returnSounding)
        {
            var soundingEvents = BuildSoundingEvents(chActiveEv, numCh, totalRows);
            return new AllocationResult(chRows, instruments, tables, soundingEvents, chipMasterVolTimeline, placedMelodic, placedDrums);
        }

        return new AllocationResult(chRows, instruments, tables, ChipMasterVolTimeline: chipMasterVolTimeline, PlacedSourceMelodicCount: placedMelodic, PlacedSourceDrumCount: placedDrums);
    }

    /// <summary>
    /// Proportionally scales wavetable <c>0xF6</c> (<c>SETSR</c>) sustain nibbles whenever a note
    /// carries a tick-0 <see cref="Gt2Constants.CmdSetSr"/> attenuation command, so late WT
    /// <c>0xF6</c> overrides never clobber MIDI velocity/CC7 or mix-balancing dynamics back up.
    /// Never mutates shared/referenced <see cref="InstrumentDef.WtPtr"/> values in place; tracks
    /// running GT2 channel instrument state so <c>Inst == 0</c> continuations never silently
    /// inherit an attenuated clone.
    /// </summary>
    internal static void ApplyWtSrScaling(
        TrackerRow[][] chRows,
        int totalRows,
        int numCh,
        List<InstrumentDef> instruments,
        SongTables tables,
        Dictionary<string, LoudnessProfileEntry> songLufsProfile,
        Dictionary<int, int> instMaxWtRel,
        HashSet<int> usedInstSet,
        Dictionary<(int WtPtr, string Sig), int>? wtScaleCache = null)
    {
        if (instruments.Count == 0 || tables.WtL.Count == 0 || totalRows <= 0)
            return;

        wtScaleCache ??= new Dictionary<(int WtPtr, string Sig), int>();

        // Protect any instrument referenced as a sub-layer so its WtPtr is never silently mutated.
        var protectedInstIds = new HashSet<int>();
        foreach (var instDef in instruments)
        {
            if (instDef.DrumLayerInstId > 0)
                protectedInstIds.Add(instDef.DrumLayerInstId);
            if (instDef.DualLayerInstId > 0)
                protectedInstIds.Add(instDef.DualLayerInstId);
            if (instDef.ExtraLayers is { Count: > 0 } extras)
            {
                foreach (var ex in extras)
                {
                    if (ex.InstId > 0)
                        protectedInstIds.Add(ex.InstId);
                }
            }
        }

        // Collect all note-on sites per effective running GT2 instrument ID.
        var noteSitesByInst = new Dictionary<int, List<(int Ch, int Row, bool HasSetSr, int TargetS)>>();
        var origInstAtCell = new int[numCh][];
        for (int c = 0; c < numCh; c++)
        {
            origInstAtCell[c] = new int[totalRows];
            var col = chRows[c];
            int curInst = 0;
            for (int r = 0; r < totalRows; r++)
            {
                ref readonly var cell = ref col[r];
                bool isNoteOn = cell.Note is (>= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax) or Gt2Constants.NoteKeyOn;
                if (cell.Inst >= 1 && cell.Inst <= instruments.Count)
                {
                    curInst = cell.Inst;
                    if (!isNoteOn)
                        protectedInstIds.Add(curInst); // Explicit non-note/NoteRest instrument switch
                }
                else if (cell.Inst > instruments.Count)
                {
                    curInst = 0; // Preserve unresolved preview sentinel rows untouched
                }
                origInstAtCell[c][r] = curInst;
                if (!isNoteOn || curInst < 1 || curInst > instruments.Count)
                    continue;
                if (cell.Inst == 0 && cell.Cmd == Gt2Constants.CmdTonePorta)
                    continue; // Legato 3xx slur continues the prior note's instrument/envelope unchanged
                bool hasSetSr = cell.Cmd == Gt2Constants.CmdSetSr;
                int targetS = hasSetSr ? ((cell.Data >> 4) & 0x0F) : instruments[curInst - 1].BaseS;
                if (!noteSitesByInst.TryGetValue(curInst, out var list))
                {
                    list = [];
                    noteSitesByInst[curInst] = list;
                }
                list.Add((c, r, hasSetSr, targetS));
            }
        }

        bool anyInstRewritten = false;
        int origInstCount = instruments.Count;

        for (int insId = 1; insId <= origInstCount; insId++)
        {
            if (!noteSitesByInst.TryGetValue(insId, out var sites) || sites.Count == 0)
                continue;
            var ins = instruments[insId - 1];
            if (ins.WtPtr < 1 || ins.WtPtr > tables.WtL.Count || ins.BaseS <= 0)
                continue;

            var analysis = TryAnalyzeWtF6(tables, ins.WtPtr);
            if (analysis is null)
                continue;
            var (slice, f6Indices, origSig) = analysis.Value;

            int origWtPtr = ins.WtPtr;
            int hdrS = ins.BaseS;
            var groups = new Dictionary<string, (int RepTargetS, bool HasUnscaled, List<(int Ch, int Row)> Sites)>();
            foreach (var (ch, row, hasSetSr, targetS) in sites)
            {
                double ratio = hasSetSr ? Math.Clamp((double)targetS / hdrS, 0.0, 1.0) : 1.0;
                string sig = BuildWtF6Signature(tables, slice, f6Indices, ratio);
                if (!groups.TryGetValue(sig, out var grp))
                {
                    grp = (targetS, !hasSetSr, []);
                    groups[sig] = grp;
                }
                else if (!hasSetSr && !grp.HasUnscaled)
                {
                    grp.HasUnscaled = true;
                    groups[sig] = grp;
                }
                grp.Sites.Add((ch, row));
            }

            if (groups.Count == 1 && groups.ContainsKey(origSig))
                continue;

            // Keep `origSig` on `ins` whenever unscaled notes exist OR `insId` is referenced elsewhere.
            // Only replace `ins.WtPtr` when every reference to `insId` is accounted for in `groups`
            // and the largest group is attenuated (avoids burning an extra slot when 100% of notes scale).
            bool canRepointOriginal = !groups.ContainsKey(origSig) && !protectedInstIds.Contains(insId);
            string primarySig = canRepointOriginal
                ? groups.OrderByDescending(kv => kv.Value.Sites.Count).First().Key
                : origSig;

            if (canRepointOriginal && primarySig != origSig)
            {
                double primaryRatio = Math.Clamp((double)groups[primarySig].RepTargetS / hdrS, 0.0, 1.0);
                ins.WtPtr = GetOrCloneScaledWt(tables, origWtPtr, slice, f6Indices, primaryRatio, primarySig, wtScaleCache);
            }

            foreach (var (sig, grp) in groups.OrderByDescending(kv => kv.Value.Sites.Count))
            {
                if (sig == primarySig)
                    continue;
                if (instruments.Count >= byte.MaxValue || usedInstSet.Count >= byte.MaxValue)
                    break;

                double ratio = grp.HasUnscaled ? 1.0 : Math.Clamp((double)grp.RepTargetS / hdrS, 0.0, 1.0);
                int scaledWtPtr = sig == origSig
                    ? origWtPtr
                    : GetOrCloneScaledWt(tables, origWtPtr, slice, f6Indices, ratio, sig, wtScaleCache);

                var clone = ins.Clone();
                clone.Id = instruments.Count + 1;
                clone.WtPtr = scaledWtPtr;
                clone.IsMelodicClone = !ins.IsPercussion;
                clone.BakedFromInstId = ins.BakedFromInstId > 0 ? ins.BakedFromInstId : insId;
                clone.DrumLayerInstId = 0;
                clone.DualLayerInstId = 0;
                clone.ExtraLayers = null;
                clone.AutoVariantRule = null;
                instruments.Add(clone);
                usedInstSet.Add(clone.Id);
                if (songLufsProfile.TryGetValue(insId.ToString(), out var srcLp))
                    songLufsProfile[clone.Id.ToString()] = srcLp;
                else if (clone.LufsProfile is not null)
                    songLufsProfile[clone.Id.ToString()] = clone.LufsProfile;
                instMaxWtRel[clone.Id] = instMaxWtRel.GetValueOrDefault(insId, 0);

                foreach (var (ch, row) in grp.Sites)
                {
                    chRows[ch][row].Inst = (byte)clone.Id;
                    anyInstRewritten = true;
                }
            }
        }

        // Preserve GT2 running-instrument semantics: whenever a rewritten note changes the channel's
        // active instrument, explicitly stamp any subsequent non-slur NoteOn with Inst == 0 back to its original ID.
        if (anyInstRewritten)
        {
            for (int c = 0; c < numCh; c++)
            {
                var col = chRows[c];
                int emittedInst = 0;
                for (int r = 0; r < totalRows; r++)
                {
                    ref var cell = ref col[r];
                    bool isNoteOn = cell.Note is (>= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax) or Gt2Constants.NoteKeyOn;
                    if (cell.Inst > 0)
                    {
                        emittedInst = cell.Inst;
                    }
                    else if (isNoteOn && cell.Cmd != Gt2Constants.CmdTonePorta)
                    {
                        int origInst = origInstAtCell[c][r];
                        if (origInst > 0 && emittedInst != origInst)
                        {
                            cell.Inst = (byte)origInst;
                            emittedInst = origInst;
                        }
                    }
                }
            }
        }
    }

    private static (List<int> Slice, List<int> F6Indices, string OrigSig)? TryAnalyzeWtF6(
        SongTables tables,
        int wtPtr)
    {
        var slice = CollectReachableWtRows(tables, wtPtr);
        if (slice.Count == 0)
            return null;
        var f6Indices = new List<int>();
        for (int i = 0; i < slice.Count; i++)
        {
            if (tables.WtL[slice[i] - 1] == 0xF6)
                f6Indices.Add(i);
        }
        if (f6Indices.Count == 0)
            return null;
        string origSig = BuildWtF6Signature(tables, slice, f6Indices, 1.0);
        return (slice, f6Indices, origSig);
    }

    private static int TryCloneScaledWtForSustain(
        SongTables tables,
        int wtPtr,
        int origHdrS,
        int targetS,
        Dictionary<(int WtPtr, string Sig), int> wtScaleCache)
    {
        var analysis = TryAnalyzeWtF6(tables, wtPtr);
        if (analysis is null)
            return wtPtr;
        var (slice, f6Indices, origSig) = analysis.Value;
        double ratio = Math.Clamp((double)targetS / origHdrS, 0.0, 1.0);
        string sig = BuildWtF6Signature(tables, slice, f6Indices, ratio);
        if (sig == origSig)
            return wtPtr;
        return GetOrCloneScaledWt(tables, wtPtr, slice, f6Indices, ratio, sig, wtScaleCache);
    }

    private static List<int> CollectReachableWtRows(SongTables tables, int startPtr1Based)
    {
        var ordered = new List<int>();
        var visited = new HashSet<int>();
        var queue = new Queue<int>();
        queue.Enqueue(startPtr1Based);
        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            while (cur >= 1 && cur <= tables.WtL.Count && visited.Add(cur))
            {
                ordered.Add(cur);
                byte w = tables.WtL[cur - 1];
                if (w == Gt2Constants.TableEndJump || w == 0xF8)
                {
                    int target = tables.GetWtJumpTarget(cur);
                    if (target >= 1 && target <= tables.WtL.Count && !visited.Contains(target))
                        queue.Enqueue(target);
                    break;
                }
                cur++;
            }
        }
        return ordered;
    }

    private static byte ScaleWtF6SrByte(byte origSr, double ratio)
    {
        int origS = (origSr >> 4) & 0x0F;
        int origR = origSr & 0x0F;
        int scaledS = Math.Clamp((int)Math.Round(origS * ratio), 0, origS);
        return (byte)((scaledS << 4) | origR);
    }

    private static string BuildWtF6Signature(
        SongTables tables,
        List<int> slice,
        List<int> f6Indices,
        double ratio)
    {
        var sb = new System.Text.StringBuilder(f6Indices.Count * 3);
        foreach (int idx in f6Indices)
        {
            byte sr = tables.WtR[slice[idx] - 1];
            sb.Append(ScaleWtF6SrByte(sr, ratio).ToString("X2"));
        }
        return sb.ToString();
    }

    private static int GetOrCloneScaledWt(
        SongTables tables,
        int origWtPtr,
        List<int> slice,
        List<int> f6Indices,
        double ratio,
        string sig,
        Dictionary<(int WtPtr, string Sig), int> wtScaleCache)
    {
        var key = (origWtPtr, sig);
        if (wtScaleCache.TryGetValue(key, out int cached))
            return cached;

        var f6Set = new HashSet<int>(f6Indices);
        int basePtr = tables.WtL.Count + 1;
        var oldToNew = new Dictionary<int, int>(slice.Count);
        for (int i = 0; i < slice.Count; i++)
            oldToNew[slice[i]] = basePtr + i;

        for (int i = 0; i < slice.Count; i++)
        {
            int oldR1 = slice[i];
            byte w = tables.WtL[oldR1 - 1];
            byte r = tables.WtR[oldR1 - 1];
            if (w == Gt2Constants.TableEndJump)
            {
                int oldTgt = tables.GetWtJumpTarget(oldR1);
                int newTgt = oldToNew.TryGetValue(oldTgt, out int mapped) ? mapped : oldTgt;
                tables.AppendWtJump(newTgt);
            }
            else if (w == 0xF8)
            {
                int oldTgt = tables.GetWtJumpTarget(oldR1);
                int newTgt = oldToNew.TryGetValue(oldTgt, out int mapped) ? mapped : oldTgt;
                tables.WtL.Add(0xF8);
                tables.WtR.Add(newTgt is > 0 and <= 255 ? (byte)newTgt : (byte)0x00);
                if (newTgt > 0)
                    tables.WtJumpTargets[tables.WtL.Count] = newTgt;
            }
            else if (f6Set.Contains(i))
            {
                tables.WtL.Add(w);
                tables.WtR.Add(ScaleWtF6SrByte(r, ratio));
            }
            else
            {
                tables.WtL.Add(w);
                tables.WtR.Add(r);
            }
        }

        int newStart = oldToNew.TryGetValue(origWtPtr, out int s) ? s : basePtr;
        wtScaleCache[key] = newStart;
        return newStart;
    }

    private static void ApplyMidiPitchBends(
        TrackerRow[][] chRows,
        QuantizedEvent?[][] chActiveEv,
        SongTables tables,
        int totalRows,
        int numCh,
        double secPerRow,
        double msAlloc,
        bool isNtsc)
    {
        if (totalRows <= 0 || numCh <= 0)
            return;

        double clk = isNtsc ? 1022727.0 : 985248.0;
        double baseFps = isNtsc ? GmPrograms.NtscFps : GmPrograms.PalFps;
        // GT2 applies 0x01/0x02 slide speed on ticks 1..nTicks-1 (tick 0 loads note/cmd).
        double ticksPerRow = Math.Max(1.0, Math.Round(secPerRow * baseFps * Math.Max(1.0, msAlloc)));
        double effTicksPerRow = Math.Max(1.0, ticksPerRow - 1.0);

        double MidiPitchToSidFreq(double midiPitch)
        {
            double hz = 440.0 * Math.Pow(2.0, (Math.Clamp(midiPitch, 12.0, 107.0) - 69.0) / 12.0);
            return Math.Clamp(hz * 16777216.0 / clk, 1.0, 65535.0);
        }

        double SampleCurveAt(IReadOnlyList<PitchBendRowPoint> curve, double deltaRow)
        {
            if (curve.Count == 1 || deltaRow <= curve[0].DeltaRow)
                return curve[0].Semitones;
            if (deltaRow >= curve[^1].DeltaRow)
                return curve[^1].Semitones;
            for (int i = 0; i < curve.Count - 1; i++)
            {
                var a = curve[i];
                var b = curve[i + 1];
                if (deltaRow >= a.DeltaRow && deltaRow <= b.DeltaRow)
                {
                    double span = b.DeltaRow - a.DeltaRow;
                    if (span <= 1e-9)
                        return b.Semitones;
                    double t = (deltaRow - a.DeltaRow) / span;
                    return a.Semitones + ((b.Semitones - a.Semitones) * t);
                }
            }
            return curve[^1].Semitones;
        }

        // Only write pitch-bend commands into free FX slots so no note-on or mid-note FX (filter, ADSR, wave, vibrato, inline arp) is ever clobbered.
        static bool CanWriteBendFx(byte cmd, byte data) =>
            cmd == Gt2Constants.CmdNone && data == 0;

        var stSpeedCache = new Dictionary<int, int>();
        for (int i = 0; i < tables.StL.Count && i < tables.StR.Count; i++)
        {
            byte l = tables.StL[i];
            byte r = tables.StR[i];
            if (l <= 0x7F)
            {
                int val = (l << 8) | r;
                if (val > 0)
                    stSpeedCache.TryAdd(val, i + 1);
            }
        }

        int GetOrAddLiteralStSpeed(int magnitude)
        {
            int mag = Math.Clamp(magnitude, 1, 0x7FFF);
            if (stSpeedCache.TryGetValue(mag, out int cached))
                return cached;

            if (tables.StL.Count < Gt2Constants.MaxTableRows && tables.StR.Count < Gt2Constants.MaxTableRows)
            {
                tables.StL.Add((byte)((mag >> 8) & 0x7F));
                tables.StR.Add((byte)(mag & 0xFF));
                int ptr = tables.StL.Count;
                stSpeedCache[mag] = ptr;
                return ptr;
            }

            // Table full: reuse nearest existing literal speed entry (never exceed 255 rows).
            int bestPtr = 0;
            int bestDiff = int.MaxValue;
            foreach (var (spd, ptr) in stSpeedCache)
            {
                int diff = Math.Abs(spd - mag);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestPtr = ptr;
                }
            }
            return bestPtr;
        }

        for (int ch = 0; ch < numCh; ch++)
        {
            var col = chRows[ch];
            var evCol = chActiveEv[ch];
            int r = 0;
            while (r < totalRows)
            {
                var ev = evCol[r];
                if (ev is null || ev.IsDrum || ev.PbCurve is not { Count: >= 1 } curve)
                {
                    r++;
                    continue;
                }

                int runR0 = r;
                while (r < totalRows && ReferenceEquals(evCol[r], ev))
                    r++;
                int runR1 = r;
                if (runR1 - runR0 <= 0)
                    continue;

                // Use emitted tracker note pitch when available so WT octave folding in MidiPitchToGt
                // stays aligned with the actual $D400 base frequency on hardware.
                int basePitch = col[runR0].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax
                    ? (col[runR0].Note - Gt2Constants.NoteMin + Gt2Constants.MidiNoteOffset)
                    : ev.Pitch;
                double baseFreq = MidiPitchToSidFreq(basePitch);
                double curFreq = baseFreq;
                int prevStPtr = 0;
                int prevSignedSpd = 0;

                for (int rr = runR0; rr < runR1; rr++)
                {
                    // In GT2 (gplay.c:408-418) and audio_player.rs, CmdNone (0x00) stops any active 0x01/0x02
                    // slide immediately, so every bending row must emit its own 0x01/0x02 + STBL pointer.
                    if (!CanWriteBendFx(col[rr].Cmd, col[rr].Data))
                    {
                        prevStPtr = 0;
                        prevSignedSpd = 0;
                        continue;
                    }

                    double nextDeltaRow = (rr + 1) - ev.R0;
                    double targetSt = SampleCurveAt(curve, nextDeltaRow);
                    double targetFreq = MidiPitchToSidFreq(basePitch + targetSt);
                    int desiredSpd = (int)Math.Clamp(Math.Round((targetFreq - curFreq) / effTicksPerRow), -0x7FFF, 0x7FFF);

                    if (desiredSpd == 0 || Math.Abs(targetFreq - curFreq) < 2.0)
                    {
                        prevStPtr = 0;
                        prevSignedSpd = 0;
                        continue;
                    }

                    int tol = Math.Max(2, (int)Math.Round(Math.Abs(prevSignedSpd) * 0.12));
                    int stPtr;
                    int signedQ;
                    if (prevStPtr > 0 && prevSignedSpd != 0 && Math.Sign(desiredSpd) == Math.Sign(prevSignedSpd) && Math.Abs(desiredSpd - prevSignedSpd) <= tol)
                    {
                        stPtr = prevStPtr;
                        signedQ = prevSignedSpd;
                    }
                    else
                    {
                        stPtr = GetOrAddLiteralStSpeed(Math.Abs(desiredSpd));
                        if (stPtr <= 0)
                        {
                            prevStPtr = 0;
                            prevSignedSpd = 0;
                            continue;
                        }
                        int qMag = (tables.StL[stPtr - 1] << 8) | tables.StR[stPtr - 1];
                        signedQ = desiredSpd > 0 ? qMag : -qMag;
                    }

                    col[rr].Cmd = signedQ > 0 ? Gt2Constants.CmdPortaUp : Gt2Constants.CmdPortaDown;
                    col[rr].Data = (byte)stPtr;
                    prevStPtr = stPtr;
                    prevSignedSpd = signedQ;
                    curFreq = Math.Clamp(curFreq + (signedQ * effTicksPerRow), 1.0, 65535.0);
                }
            }
        }
    }

    private static void ApplyEnsembleMicroDetune(
        TrackerRow[][] chRows,
        QuantizedEvent?[][] chActiveEv,
        int[][] chInstAt,
        List<InstrumentDef> instruments,
        int totalRows,
        int numCh,
        double secPerRow,
        double msAlloc,
        int stDetune,
        bool isNtsc = false)
    {
        double baseFps = isNtsc ? GmPrograms.NtscFps : GmPrograms.PalFps;
        double detuneRowTicks = Math.Max(1.0, secPerRow * baseFps * msAlloc);
        var detunePairs = new List<(int Ca, int Cb)>();
        if (numCh == 3)
        {
            detunePairs.Add((0, 1));
        }
        else
        {
            for (int cb = 1; cb < numCh; cb++)
                for (int ca = 0; ca < cb; ca++)
                    detunePairs.Add((ca, cb));
        }

        for (int r = 0; r < totalRows - 2; r++)
        {
            var detunedAtR = new HashSet<int>();
            foreach (var (cA, cB) in detunePairs)
            {
                if (detunedAtR.Contains(cB))
                    continue;
                if (chRows[cB][r].Note is not (>= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax))
                    continue;
                var ev1 = chActiveEv[cB][r];
                var ev0 = chActiveEv[cA][r];
                if (ev1 is null || ev0 is null)
                    continue;
                if (ev1.IsDrum || ev0.IsDrum || ev1.IsChord || ev1.IsLayerSecondary)
                    continue;
                int ins1 = chInstAt[cB][r] != 0 ? chInstAt[cB][r] : chRows[cB][r].Inst;
                if (ins1 >= 1 && ins1 <= instruments.Count
                    && (instruments[ins1 - 1].IsChord || instruments[ins1 - 1].IsPercussion))
                    continue;
                if ((ev1.R1 - r) < 6 || (ev0.R1 - r) < 6)
                    continue;
                if (MusicMath.Mod(ev0.Pitch - ev1.Pitch, 12) != 0)
                    continue;
                InstrumentFamily fam0 = SidTables.GetInstrumentFamily(ev0.Progs);
                if (fam0 is not (InstrumentFamily.String or InstrumentFamily.Wind or InstrumentFamily.Organ or InstrumentFamily.Choir) || fam0 != SidTables.GetInstrumentFamily(ev1.Progs))
                    continue;

                double hzEv1 = 440.0 * Math.Pow(2.0, (ev1.Pitch - 69) / 12.0);
                double fWordEv1 = Math.Max(1.0, hzEv1 / 0.058725357);
                double bendCents = 1200.0 * Math.Log2((fWordEv1 + detuneRowTicks) / fWordEv1);
                if (bendCents > 5.0)
                    continue;

                if (ReferenceEquals(chActiveEv[cB][r + 1], ev1) &&
                    ReferenceEquals(chActiveEv[cB][r + 2], ev1) &&
                    chRows[cB][r + 1].Note == Gt2Constants.NoteRest && chRows[cB][r + 1].Cmd == Gt2Constants.CmdNone &&
                    chRows[cB][r + 2].Note == Gt2Constants.NoteRest && chRows[cB][r + 2].Cmd == Gt2Constants.CmdNone)
                {
                    chRows[cB][r + 1].Cmd = Gt2Constants.CmdPortaUp;
                    chRows[cB][r + 1].Data = (byte)stDetune;
                    chRows[cB][r + 2].Cmd = Gt2Constants.CmdNone;
                    chRows[cB][r + 2].Data = 0x00;
                    detunedAtR.Add(cB);
                }
            }
        }
    }

    private static (int Melodic, int Drums) CountPlacedSourceEvents(
        QuantizedEvent?[][] chActiveEv,
        int numCh,
        int totalRows,
        int stage2PlacedDrums,
        Dictionary<QuantizedEvent, int>? bundledChordNoteCounts = null)
    {
        var seen = new HashSet<QuantizedEvent>(ReferenceEqualityComparer.Instance);
        int melodic = 0;
        int drums = stage2PlacedDrums;
        for (int c = 0; c < numCh; c++)
        {
            for (int r = 0; r < totalRows; r++)
            {
                var ev = chActiveEv[c][r];
                if (ev is null || !seen.Add(ev))
                    continue;
                if (ev.IsReverbEcho || ev.IsLayerSecondary || ev.IsRingmodMod || ev.IsStrumOvertone
                    || ev.IsSynthAccompany || ev.IsCodaSynth || ev.IsStropheRepeat || ev.FromShadow || ev.IsTremPad)
                    continue;
                int noteWeight = 1;
                if (ev.PadChordIvs is { Count: > 1 } padIvs)
                    noteWeight = Math.Max(noteWeight, padIvs.Count);
                if (bundledChordNoteCounts is not null && bundledChordNoteCounts.TryGetValue(ev, out int bundled))
                    noteWeight = Math.Max(noteWeight, bundled);
                if (ev.IsDrum || ev.RawDrumNote.HasValue || GmPrograms.AllPercProgs.Contains(ev.Prog))
                    drums += noteWeight;
                else
                    melodic += noteWeight;
            }
        }
        return (melodic, drums);
    }

    private static void ApplyHighSpeedMultiplexing(
        TrackerRow[][] chRows,
        QuantizedEvent?[][] chActiveEv,
        List<QuantizedEvent>[] droppedAtRow,
        List<InstrumentDef> instruments,
        SongTables tables,
        Dictionary<int, int> instMaxWtRel,
        HashSet<int> usedInstSet,
        int totalRows,
        int numCh,
        string effVoiceAlloc,
        double msAlloc,
        List<(int R0, int R1)> autotuneSecs)
    {
        var octBassCache = new Dictionary<(int BaseInstId, string ExtraIvsKey), int>();
        var muxPadCache = new Dictionary<(int BaseInstId, string ExtraIvsKey), int>();

        int? CloneWtLoopInst(int baseInstId, int[] extraIvs, string tagSuffix, Dictionary<(int, string), int> cacheDict)
        {
            string ivsKey = string.Join(",", extraIvs);
            var ck = (baseInstId, ivsKey);
            if (cacheDict.TryGetValue(ck, out int cached))
                return cached;
            if (instruments.Count >= byte.MaxValue || usedInstSet.Count >= byte.MaxValue)
                return null;

            var baseDef = instruments[baseInstId - 1];
            int idxW = baseDef.WtPtr;
            var baseRows = new List<(byte W, byte R)>();
            var visW = new HashSet<int>();
            while (idxW >= 1 && idxW <= tables.WtL.Count && visW.Add(idxW) && baseRows.Count < 16)
            {
                byte lw = tables.WtL[idxW - 1];
                byte rw = tables.WtR[idxW - 1];
                if (lw == Gt2Constants.TableEndJump)
                    break;
                baseRows.Add((lw, rw));
                idxW++;
            }
            if (baseRows.Count == 0 || baseRows[^1].W is not (>= 0x10 and < 0x80))
                return null;

            byte wSust = baseRows[^1].W;
            int stepFrames = Math.Max(1, MusicMath.RoundToInt(msAlloc));
            bool hasExistingDelays = baseRows.Any(x => x.W is >= 1 and <= 0x0F);
            var prefixRows = new List<(byte W, byte R)>();
            for (int i = 0; i < baseRows.Count - 1; i++)
            {
                var (bw, br) = baseRows[i];
                prefixRows.Add((bw, br));
                if (!hasExistingDelays && !baseDef.IsWtScaled && bw is >= 0x10 and < 0xF0)
                {
                    int remP = stepFrames - 1;
                    while (remP >= 2)
                    {
                        int dP = Math.Min(0x0F, remP - 1);
                        prefixRows.Add(((byte)dP, 0x80));
                        remP -= (dP + 1);
                    }
                    if (remP == 1)
                        prefixRows.Add((bw, 0x80));
                }
            }

            var loopRows = new List<(byte W, byte R)>();
            foreach (byte ivStep in new byte[] { 0x00 }.Concat(extraIvs.Select(iv => (byte)(iv & 0xFF))))
            {
                loopRows.Add((wSust, ivStep));
                int remL = stepFrames - 1;
                while (remL >= 2)
                {
                    int dL = Math.Min(0x0F, remL - 1);
                    loopRows.Add(((byte)dL, 0x80));
                    remL -= (dL + 1);
                }
                if (remL == 1)
                    loopRows.Add((wSust, 0x80));
            }

            var newRows = prefixRows.Concat(loopRows).ToList();
            if (tables.WtL.Count + newRows.Count + 1 > 245)
                return null;

            int startPtr = tables.WtL.Count + 1;
            foreach (var (lwN, rwN) in newRows)
            {
                tables.WtL.Add(lwN);
                tables.WtR.Add(rwN);
            }
            tables.WtL.Add(Gt2Constants.TableEndJump);
            tables.WtR.Add((byte)((startPtr + prefixRows.Count) & 0xFF));

            var cloneIns = baseDef.Clone();
            int cid = instruments.Count + 1;
            cloneIns.Id = cid;
            string bNm = string.IsNullOrEmpty(baseDef.Name) ? "Mux" : baseDef.Name;
            cloneIns.Name = bNm + tagSuffix;
            cloneIns.WtPtr = startPtr;
            cloneIns.IsMelodicClone = true;
            cloneIns.IsWtScaled = true;
            instruments.Add(cloneIns);
            instMaxWtRel[cid] = Math.Max(instMaxWtRel.GetValueOrDefault(baseInstId, 0), extraIvs.Max());
            usedInstSet.Add(cid);
            cacheDict[ck] = cid;
            return cid;
        }

        // 3b-1: Octave-Bass Flipping (across all chips & channels in the active layout)
        var octBassSlots = new HashSet<(int Ch, int R)>();
        int numChips = Math.Max(1, numCh / 3);
        var bassPoolList = new List<int>(numCh);
        for (int chip = 0; chip < numChips; chip++)
        {
            int cb = chip * 3;
            if (effVoiceAlloc == "poly")
            {
                if (cb + 2 < numCh) bassPoolList.Add(cb + 2);
                if (cb + 1 < numCh) bassPoolList.Add(cb + 1);
                if (cb < numCh) bassPoolList.Add(cb);
            }
            else if (cb + 2 < numCh)
            {
                bassPoolList.Add(cb + 2);
            }
        }
        int[] bassChPool = [.. bassPoolList];
        var bassTotalByGrp = new Dictionary<(int SecId, int Ch, InstrumentFamily Fam), int>();
        var bassEligByGrp = new Dictionary<(int SecId, int Ch, InstrumentFamily Fam), List<(int R, int Cb, QuantizedEvent EvB, int InsB)>>();
        var bassHitsByGrp = new Dictionary<(int SecId, int Ch, InstrumentFamily Fam), int>();

        for (int r = 0; r < totalRows; r++)
        {
            int secIdR = GetSectionId(autotuneSecs, r);
            foreach (int cB in bassChPool)
            {
                if (chRows[cB][r].Note is not (>= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax))
                    continue;
                var evB = chActiveEv[cB][r];
                if (evB is null || evB.IsDrum || evB.Pitch > 57)
                    continue;
                var grpB = (secIdR, cB, SidTables.GetInstrumentFamily(evB.Progs));
                bassTotalByGrp[grpB] = bassTotalByGrp.GetValueOrDefault(grpB) + 1;
                if (chRows[cB][r].Cmd == Gt2Constants.CmdTonePorta || (evB.R1 - r) < 4)
                    continue;
                int insB = chRows[cB][r].Inst;
                if (insB < 1 || insB > instruments.Count)
                    continue;
                var insBD = instruments[insB - 1];
                if (insBD.IsChord || insBD.IsPercussion || insBD.BaseS < 7 || !string.IsNullOrEmpty(insBD.SidFontEntryId))
                    continue;
                bool nextLegatoDepB = false;
                int endLeg = Math.Min(totalRows, evB.R1 + 2);
                for (int rk = r + 1; rk < endLeg; rk++)
                {
                    if (chRows[cB][rk].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax && chRows[cB][rk].Inst == 0)
                    {
                        nextLegatoDepB = true;
                        break;
                    }
                }
                if (nextLegatoDepB)
                    continue;

                bool hasOctDrop = false;
                for (int rk = Math.Max(0, r - 1); rk < Math.Min(totalRows, r + 2); rk++)
                {
                    if (droppedAtRow[rk].Any(dEv => !GmPrograms.AllPercProgs.Contains(dEv.Prog) && dEv.Pitch == evB.Pitch + 12))
                    {
                        hasOctDrop = true;
                        break;
                    }
                }
                if (!bassEligByGrp.TryGetValue(grpB, out var bList))
                {
                    bList = [];
                    bassEligByGrp[grpB] = bList;
                }
                bList.Add((r, cB, evB, insB));
                if (hasOctDrop)
                    bassHitsByGrp[grpB] = bassHitsByGrp.GetValueOrDefault(grpB) + 1;
            }
        }

        var activeBassEntries = new List<(int R, int Cb, QuantizedEvent EvB, int InsB)>();
        var bassCloneFreq = new Dictionary<int, int>();
        foreach (var (grpB, entriesB) in bassEligByGrp)
        {
            int nHitsB = bassHitsByGrp.GetValueOrDefault(grpB);
            int nTotB = Math.Max(1, bassTotalByGrp.GetValueOrDefault(grpB, entriesB.Count));
            if (nHitsB >= 2 && (nHitsB / (double)nTotB) >= 0.40)
            {
                foreach (var itemB in entriesB)
                {
                    activeBassEntries.Add(itemB);
                    bassCloneFreq[itemB.InsB] = bassCloneFreq.GetValueOrDefault(itemB.InsB) + 1;
                }
            }
        }
        foreach (var kv in bassCloneFreq.OrderByDescending(x => x.Value))
            CloneWtLoopInst(kv.Key, [0x0C], "+8v", octBassCache);
        foreach (var (r, cB, evB, insB) in activeBassEntries)
        {
            if (octBassCache.TryGetValue((insB, "12"), out int octId))
            {
                chRows[cB][r].Inst = (byte)octId;
                chRows[cB][r].Note = (byte)MidiParser.MidiPitchToGt(evB.Pitch, instMaxWtRel[octId]);
                octBassSlots.Add((cB, r));
            }
        }

        // 3b-2: 2-Voice Harmonic Multiplexing (across all chips & channels)
        var muxPoolList = new List<int>(numCh);
        for (int chip = 0; chip < numChips; chip++)
        {
            int cb = chip * 3;
            if (cb + 1 < numCh) muxPoolList.Add(cb + 1);
            if (effVoiceAlloc == "poly" && cb + 2 < numCh) muxPoolList.Add(cb + 2);
            if (cb < numCh) muxPoolList.Add(cb);
        }
        int[] muxChPool = [.. muxPoolList];
        var muxTotalByGrp = new Dictionary<(int SecId, int Ch, InstrumentFamily Fam), int>();
        var muxEligByGrp = new Dictionary<(int SecId, int Ch, InstrumentFamily Fam), List<(int R, int Cm, QuantizedEvent EvM, int InsM, int[] DroppedIvs)>>();

        for (int r = 0; r < totalRows; r++)
        {
            int secIdR = GetSectionId(autotuneSecs, r);
            foreach (int cM in muxChPool)
            {
                if (octBassSlots.Contains((cM, r)))
                    continue;
                if (chRows[cM][r].Note is not (>= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax))
                    continue;
                var evM = chActiveEv[cM][r];
                if (evM is null || evM.IsDrum || evM.IsChord)
                    continue;
                var grpM = (secIdR, cM, SidTables.GetInstrumentFamily(evM.Progs));
                muxTotalByGrp[grpM] = muxTotalByGrp.GetValueOrDefault(grpM) + 1;
                if (chRows[cM][r].Cmd == Gt2Constants.CmdTonePorta || evM.PrefCh == 0 || evM.Prio >= 11 || evM.Pitch < 52 || (evM.R1 - r) < 6)
                    continue;
                int insM = chRows[cM][r].Inst;
                if (insM < 1 || insM > instruments.Count)
                    continue;
                var insMD = instruments[insM - 1];
                if (insMD.IsChord || insMD.IsPercussion || insMD.BaseS < 8 || !string.IsNullOrEmpty(insMD.SidFontEntryId))
                    continue;
                bool nextLegatoDep = false;
                int endLegM = Math.Min(totalRows, evM.R1 + 2);
                for (int rk = r + 1; rk < endLegM; rk++)
                {
                    if (chRows[cM][rk].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax && chRows[cM][rk].Inst == 0)
                    {
                        nextLegatoDep = true;
                        break;
                    }
                }
                if (nextLegatoDep)
                    continue;

                var droppedIvsSet = new HashSet<int>();
                for (int rk = Math.Max(0, r - 1); rk < Math.Min(totalRows, r + 2); rk++)
                {
                    foreach (var dEv in droppedAtRow[rk])
                    {
                        if (!GmPrograms.AllPercProgs.Contains(dEv.Prog) && dEv.R1 >= r + 3)
                        {
                            int iv = dEv.Pitch - evM.Pitch;
                            if (iv is >= 3 and <= 12)
                                droppedIvsSet.Add(iv);
                        }
                    }
                }
                int[] droppedIvs = droppedIvsSet.OrderBy(x => x).Take(2).ToArray();
                if (!muxEligByGrp.TryGetValue(grpM, out var mList))
                {
                    mList = [];
                    muxEligByGrp[grpM] = mList;
                }
                mList.Add((r, cM, evM, insM, droppedIvs));
            }
        }

        var activeMuxGroups = new List<(int GrpRows, List<(int R, int Cm, QuantizedEvent EvM, int InsM, int[] FinalIvs)> Entries)>();
        foreach (var (grpM, entriesM) in muxEligByGrp)
        {
            int nTotalM = muxTotalByGrp.GetValueOrDefault(grpM, entriesM.Count);
            int nEligM = entriesM.Count;
            int nHitsM = entriesM.Count(it => it.DroppedIvs.Length > 0);
            if (nEligM < 2 || (nEligM / (double)Math.Max(1, nTotalM)) < 0.50)
                continue;
            bool hasConsecM = false;
            for (int i = 0; i < entriesM.Count - 1; i++)
            {
                if (entriesM[i].DroppedIvs.Length > 0 && entriesM[i + 1].DroppedIvs.Length > 0)
                {
                    hasConsecM = true;
                    break;
                }
            }
            if (!((nHitsM >= 2 && (nHitsM / (double)Math.Max(1, nEligM)) >= 0.40) || hasConsecM))
                continue;

            var grpIvCnt = new Dictionary<int, int>();
            foreach (var it in entriesM)
                foreach (int iv in it.DroppedIvs)
                    grpIvCnt[iv] = grpIvCnt.GetValueOrDefault(iv) + 1;
            int modeIv = grpIvCnt.Count > 0 ? grpIvCnt.OrderByDescending(kv => kv.Value).First().Key : 12;
            int[] fallbackIvs = modeIv == 7 ? [7] : [12];

            var grpEntries = new List<(int R, int Cm, QuantizedEvent EvM, int InsM, int[] FinalIvs)>(entriesM.Count);
            int grpRows = 0;
            foreach (var (r, cM, evM, insM, droppedIvs) in entriesM)
            {
                int[] finalIvs;
                if (droppedIvs.Length > 0)
                {
                    finalIvs = droppedIvs;
                }
                else
                {
                    var otherIvs = new HashSet<int>();
                    for (int oc = 0; oc < numCh; oc++)
                    {
                        if (oc == cM) continue;
                        var evO = chActiveEv[oc][r];
                        if (evO is not null &&
                            !evO.IsDrum &&
                            !evO.IsReverbEcho &&
                            !GmPrograms.AllPercProgs.Contains(evO.Prog))
                        {
                            int ivO = evO.Pitch - evM.Pitch;
                            if (ivO is >= 3 and <= 12)
                                otherIvs.Add(ivO);
                        }
                    }
                    for (int rk = Math.Max(0, r - 1); rk < Math.Min(totalRows, r + 2); rk++)
                    {
                        foreach (var dEv in droppedAtRow[rk])
                        {
                            if (!GmPrograms.AllPercProgs.Contains(dEv.Prog))
                            {
                                int ivD = dEv.Pitch - evM.Pitch;
                                if (ivD is >= 3 and <= 12)
                                    otherIvs.Add(ivD);
                            }
                        }
                    }
                    finalIvs = otherIvs.Count > 0 ? otherIvs.OrderBy(x => x).Take(2).ToArray() : fallbackIvs;
                }
                grpEntries.Add((r, cM, evM, insM, finalIvs));
                grpRows += Math.Max(1, evM.R1 - r);
            }
            activeMuxGroups.Add((grpRows, grpEntries));
        }

        activeMuxGroups.Sort((a, b) => b.GrpRows.CompareTo(a.GrpRows));
        foreach (var (_, grpEntries) in activeMuxGroups)
        {
            var neededKeys = new List<(int InsM, string IvsKey, int[] Ivs)>();
            foreach (var (_, _, _, insM, finalIvs) in grpEntries)
            {
                string ivKey = string.Join(",", finalIvs);
                if (!muxPadCache.ContainsKey((insM, ivKey)) && !neededKeys.Any(k => k.InsM == insM && k.IvsKey == ivKey))
                    neededKeys.Add((insM, ivKey, finalIvs));
            }
            if (usedInstSet.Count + neededKeys.Count > byte.MaxValue)
                continue;
            bool clonedOk = true;
            foreach (var (insM, _, finalIvs) in neededKeys)
            {
                if (CloneWtLoopInst(insM, finalIvs, "Mux", muxPadCache) is null)
                {
                    clonedOk = false;
                    break;
                }
            }
            if (!clonedOk)
                continue;
            foreach (var (r, cM, evM, insM, finalIvs) in grpEntries)
            {
                if (muxPadCache.TryGetValue((insM, string.Join(",", finalIvs)), out int muxId))
                {
                    chRows[cM][r].Inst = (byte)muxId;
                    chRows[cM][r].Note = (byte)MidiParser.MidiPitchToGt(evM.Pitch, instMaxWtRel[muxId]);
                }
            }
        }
    }

    private static List<SoundingEvent> BuildSoundingEvents(
        QuantizedEvent?[][] chActiveEv,
        int numCh,
        int totalRows)
    {
        var soundingEvents = new List<SoundingEvent>();
        for (int c = 0; c < numCh; c++)
        {
            QuantizedEvent? curEvS = null;
            int spanR0 = 0;
            for (int r = 0; r < totalRows; r++)
            {
                var evR = chActiveEv[c][r];
                if (evR is not null && (evR.IsReverbEcho || evR.IsRingmodMod))
                    evR = null;
                if (!ReferenceEquals(evR, curEvS))
                {
                    if (curEvS is not null && r > spanR0)
                        soundingEvents.Add(new SoundingEvent(spanR0, r, c, curEvS.Dyn, curEvS.Prog, curEvS.Pitch));
                    curEvS = evR;
                    spanR0 = r;
                }
            }
            if (curEvS is not null && totalRows > spanR0)
                soundingEvents.Add(new SoundingEvent(spanR0, totalRows, c, curEvS.Dyn, curEvS.Prog, curEvS.Pitch));
        }
        return soundingEvents;
    }

    internal static int? TryTightenSlowDecayForSustain(int targetA, int curD, int baseS, int scaledS, double evDurS)
    {
        if (baseS < 4 || scaledS >= baseS || curD <= 3 || evDurS <= FilterMaskAndCoherencePrimitives.SidAttackSecTable[Math.Clamp(targetA, 0, 15)])
            return null;
        double targetDropDb = 20.0 * Math.Log10(baseS / Math.Max(1.0, scaledS));
        double curDropDb = FilterMaskAndCoherencePrimitives.EstimateSidDecayDropDb(targetA, curD, scaledS, evDurS);
        if (curDropDb >= targetDropDb - 2.0)
            return null;
        int chosenD = curD;
        for (int candD = curD - 1; candD >= 3; candD--)
        {
            chosenD = candD;
            if (FilterMaskAndCoherencePrimitives.EstimateSidDecayDropDb(targetA, candD, scaledS, evDurS) >= targetDropDb - 0.5)
                break;
        }
        return chosenD < curD ? chosenD : null;
    }
}
