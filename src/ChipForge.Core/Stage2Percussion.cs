namespace ChipForge.Core;

public sealed record PercPlacedMeta(
    int Prog,
    int R0,
    int R1,
    int Pitch,
    int Vel,
    int? GmDrumNote = null
);

public static class Stage2Percussion
{
    private static readonly HashSet<int> BaseSustainedMelInsts =
    [
        1, 2, 3, 4, 5, 10, 11, 12, 13, 17, 18, 19, 20, 22, 24, 27, 29,
        30, 31, 32, 33, 40, 41, 43, 44, 50, 51, 52, 53, 56, 57, 58, 60,
        61, 62, 63, 65, 66, 68, 70
    ];

    private static readonly HashSet<int> PluckFuseInsts = [6, 7, 14, 15, 16, 25, 34, 59];

    /// <summary>
    /// Universal KTH Performance-Rule Phrase-Arch &amp; Melodic-Contour Dynamics for Flat-Velocity MIDIs:
    /// Checked per original non-synthetic track so flat tracks in mixed MIDIs still get phrase shaping,
    /// while tracks with genuine MIDI velocity/CC11 curves remain untouched.
    /// </summary>
    public static void ApplyKthPhraseDynamics(IList<QuantizedEvent> cleanEvents, int barRows)
    {
        var byTrkDyn = new Dictionary<int, List<QuantizedEvent>>();
        foreach (var e in cleanEvents)
        {
            if (e.R1 > e.R0 &&
                !GmPrograms.AllPercProgs.Contains(e.Prog) &&
                !e.IsAccompaniment &&
                !e.IsSynthAccompany)
            {
                if (!byTrkDyn.TryGetValue(e.Trk, out var list))
                {
                    list = [];
                    byTrkDyn[e.Trk] = list;
                }
                list.Add(e);
            }
        }

        int phraseLenDefault = Math.Max(16, barRows * 4);
        foreach (var trkEvs in byTrkDyn.Values)
        {
            if (trkEvs.Count < 12)
                continue;

            var velsM = new List<double>(trkEvs.Count);
            var dynsM = new List<double>(trkEvs.Count);
            double sumV = 0.0;
            double minD = double.MaxValue;
            double maxD = double.MinValue;

            foreach (var e in trkEvs)
            {
                double v = e.OrigVel ?? e.Vel;
                double d = e.OrigDyn ?? e.Dyn;
                velsM.Add(v);
                dynsM.Add(d);
                sumV += v;
                if (d < minD) minD = d;
                if (d > maxD) maxD = d;
            }

            double meanV = sumV / velsM.Count;
            double varSum = 0.0;
            foreach (double v in velsM)
                varSum += (v - meanV) * (v - meanV);
            double velStd = Math.Sqrt(varSum / velsM.Count);
            double dynRange = maxD - minD;

            if (velStd < 3.5 && dynRange < 0.08)
            {
                trkEvs.Sort((a, b) => a.R0.CompareTo(b.R0));
                var pitchesT = trkEvs.Select(e => e.Pitch).OrderBy(p => p).ToList();
                int medP = pitchesT[pitchesT.Count / 2];

                var phrases = new List<List<QuantizedEvent>>();
                var curPh = new List<QuantizedEvent> { trkEvs[0] };
                int curPhMaxR1 = trkEvs[0].R1;
                for (int i = 1; i < trkEvs.Count; i++)
                {
                    var evP = trkEvs[i];
                    int gap = evP.R0 - curPhMaxR1;
                    int span = evP.R0 - curPh[0].R0;
                    if (gap >= Math.Max(4, barRows / 2) || span >= phraseLenDefault)
                    {
                        phrases.Add(curPh);
                        curPh = [evP];
                        curPhMaxR1 = evP.R1;
                    }
                    else
                    {
                        curPh.Add(evP);
                        curPhMaxR1 = Math.Max(curPhMaxR1, evP.R1);
                    }
                }
                if (curPh.Count > 0)
                    phrases.Add(curPh);

                foreach (var ph in phrases)
                {
                    int phR0 = ph[0].R0;
                    int phSpan = Math.Max(1, ph.Max(e => e.R1) - phR0);
                    foreach (var evP in ph)
                    {
                        double u = (evP.R0 - phR0) / (double)phSpan;
                        double arch = Math.Sin(Math.PI * Math.Pow(u, 0.78));
                        double pitchLift = Math.Max(-0.05, Math.Min(0.06, (evP.Pitch - medP) * 0.006));
                        double metricLift = MusicMath.Mod(evP.R0, barRows) == 0 ? 0.025 : 0.0;
                        double scale = 0.87 + 0.16 * arch + pitchLift + metricLift;
                        evP.Dyn = Math.Max(0.08, Math.Min(1.0, evP.Dyn * scale));
                    }
                }
            }
        }
    }

    private readonly record struct PercParams(int Pr, int PInst, int EffPPitch, int PNote, int PDur, bool IsAccent);

    private readonly record struct PlannedPercHit(
        int C,
        int R,
        int Pr,
        int PInst,
        int EffPPitch,
        int PNote,
        int PDur,
        int PevVel,
        int SubRowDelayFrames = 0);

    private readonly record struct BarSimResult(
        int BIdx,
        double Ratio,
        List<PlannedPercHit> Plan,
        int? DomC);

    private readonly record struct PercStreamKey(int Kind, int Val, int LockCh, int ForcedInst);

    private sealed class PercussionMuxContext
    {
        public required IReadOnlyList<QuantizedEvent> PercEvents { get; init; }
        public required int TotalRows { get; init; }
        public required int BarRows { get; init; }
        public required TrackerRow[][] ChRows { get; init; }
        public required QuantizedEvent?[][] ChActiveEv { get; init; }
        public required int[][] ChPitchAt { get; init; }
        public required int[][] ChR0At { get; init; }
        public required int[][] ChInstAt { get; init; }
        public required IReadOnlyList<InstrumentDef> Instruments { get; init; }
        public required IReadOnlyDictionary<int, int> InstMaxWtRel { get; init; }
        public required IReadOnlyDictionary<string, LoudnessProfileEntry>? SongLufsProfile { get; init; }
        public required Dictionary<(int Ch, int Row), PercPlacedMeta>? PercPlacedMeta { get; init; }
        public required IReadOnlyDictionary<int, int>? PercInstMap { get; init; }
        public required SongTables? Tables { get; init; }
        public required IReadOnlyDictionary<int, Dictionary<int, int>>? SecFtMapByChip { get; init; }
        public required Func<int, int>? GetSecIdFn { get; init; }
        public required bool AllowClassicFallback { get; init; }
        public required IReadOnlyList<string>? ChipModels { get; init; }
        public required Func<int, int, int, bool>? IsChipQuietAtSpanFn { get; init; }
        public required double SecPerRow { get; init; }
        public required int NumCh { get; init; }
        public required bool[][] PercBusy { get; init; }
        public required int[][] PercBusyInst { get; init; }
        public required int[][] PercBusyVel { get; init; }
        public required bool[][] PercBusyIsCymbal { get; init; }
        public required HashSet<int> SustainedMelInsts { get; init; }
        public Dictionary<int, HashSet<int>> UsedPercByRow { get; } = [];
        public Dictionary<(int Chip, int SecId), int> SecLpMaskCache { get; } = [];
        public HashSet<int> CymbalRows { get; } = [];
        public Dictionary<(int InstId, byte Cmd, byte Data), int> DelayedVelBakeCache { get; } = [];
        public HashSet<int> CymbalPlacedRows { get; } = [];
        public int LastCh2FusedR { get; set; } = -999;

        public bool IsCh1Pluck(int instId, int rowIdx) =>
            (instId >= 1 && instId <= Instruments.Count
                && !Instruments[instId - 1].IsAutotunedMelodic
                && !Instruments[instId - 1].IsAutotunedPerc
                && string.IsNullOrEmpty(Instruments[instId - 1].SidFontEntryId)
                && PluckFuseInsts.Contains(instId)) ||
            (!SustainedMelInsts.Contains(instId) &&
             ChActiveEv[1][rowIdx] is { } active1 &&
             SidTables.GetInstrumentFamily(active1.Progs) == InstrumentFamily.Pluck);
    }

    /// <summary>Stage 2: Zero-Latency Percussion Multiplexing &amp; 50 Hz Wavetable Transient Fusion. Returns the count of placed 1-SID fused/re-articulated hits not tracked in <paramref name="percPlacedMeta"/>.</summary>
    public static int MultiplexStage2Percussion(
        IReadOnlyList<QuantizedEvent> percEvents,
        int totalRows,
        int barRows,
        TrackerRow[][] chRows,
        QuantizedEvent?[][] chActiveEv,
        int[][] chPitchAt,
        int[][] chR0At,
        int[][] chInstAt,
        IReadOnlyList<InstrumentDef> instruments,
        IReadOnlyDictionary<int, int> instMaxWtRel,
        IReadOnlyDictionary<string, LoudnessProfileEntry>? songLufsProfile = null,
        Dictionary<(int Ch, int Row), PercPlacedMeta>? percPlacedMeta = null,
        IReadOnlyDictionary<int, int>? percInstMap = null,
        SongTables? tables = null,
        int multispeed = 1,
        IReadOnlyDictionary<int, Dictionary<int, int>>? secFtMapByChip = null,
        Func<int, int>? getSecIdFn = null,
        bool allowClassicFallback = true,
        IReadOnlyList<string>? chipModels = null,
        Func<int, int, int, bool>? isChipQuietAtSpanFn = null,
        double secPerRow = 0.0)
    {
        if (percEvents.Count == 0 || totalRows <= 0)
            return 0;

        _ = multispeed;

        var ctx = BuildPercussionMuxContext(
            percEvents, totalRows, barRows, chRows, chActiveEv, chPitchAt, chR0At, chInstAt,
            instruments, instMaxWtRel, songLufsProfile, percPlacedMeta, percInstMap, tables,
            secFtMapByChip, getSecIdFn, allowClassicFallback, chipModels, isChipQuietAtSpanFn, secPerRow);

        return ctx.NumCh >= 6
            ? MultiplexMultiSidPercussion(ctx)
            : MultiplexSingleSidPercussion(ctx);
    }

    private static PercussionMuxContext BuildPercussionMuxContext(
        IReadOnlyList<QuantizedEvent> percEvents,
        int totalRows,
        int barRows,
        TrackerRow[][] chRows,
        QuantizedEvent?[][] chActiveEv,
        int[][] chPitchAt,
        int[][] chR0At,
        int[][] chInstAt,
        IReadOnlyList<InstrumentDef> instruments,
        IReadOnlyDictionary<int, int> instMaxWtRel,
        IReadOnlyDictionary<string, LoudnessProfileEntry>? songLufsProfile,
        Dictionary<(int Ch, int Row), PercPlacedMeta>? percPlacedMeta,
        IReadOnlyDictionary<int, int>? percInstMap,
        SongTables? tables,
        IReadOnlyDictionary<int, Dictionary<int, int>>? secFtMapByChip,
        Func<int, int>? getSecIdFn,
        bool allowClassicFallback,
        IReadOnlyList<string>? chipModels,
        Func<int, int, int, bool>? isChipQuietAtSpanFn,
        double secPerRow)
    {
        var sustainedMelInsts = new HashSet<int>();
        for (int iIdx = 1; iIdx <= instruments.Count; iIdx++)
        {
            var insDef = instruments[iIdx - 1];
            if (insDef.IsAutotunedMelodic)
            {
                if (insDef.BaseS >= 8)
                    sustainedMelInsts.Add(iIdx);
            }
            else if (!insDef.IsPercussion && string.IsNullOrEmpty(insDef.SidFontEntryId) && BaseSustainedMelInsts.Contains(iIdx))
            {
                sustainedMelInsts.Add(iIdx);
            }
        }

        int numCh = chRows.Length;
        var percBusy = new bool[numCh][];
        var percBusyInst = new int[numCh][];
        var percBusyVel = new int[numCh][];
        var percBusyIsCymbal = new bool[numCh][];
        for (int c = 0; c < numCh; c++)
        {
            percBusy[c] = new bool[totalRows];
            percBusyInst[c] = new int[totalRows];
            percBusyVel[c] = new int[totalRows];
            percBusyIsCymbal[c] = new bool[totalRows];
        }

        return new PercussionMuxContext
        {
            PercEvents = percEvents,
            TotalRows = totalRows,
            BarRows = barRows,
            ChRows = chRows,
            ChActiveEv = chActiveEv,
            ChPitchAt = chPitchAt,
            ChR0At = chR0At,
            ChInstAt = chInstAt,
            Instruments = instruments,
            InstMaxWtRel = instMaxWtRel,
            SongLufsProfile = songLufsProfile,
            PercPlacedMeta = percPlacedMeta,
            PercInstMap = percInstMap,
            Tables = tables,
            SecFtMapByChip = secFtMapByChip,
            GetSecIdFn = getSecIdFn,
            AllowClassicFallback = allowClassicFallback,
            ChipModels = chipModels,
            IsChipQuietAtSpanFn = isChipQuietAtSpanFn,
            SecPerRow = secPerRow,
            NumCh = numCh,
            PercBusy = percBusy,
            PercBusyInst = percBusyInst,
            PercBusyVel = percBusyVel,
            PercBusyIsCymbal = percBusyIsCymbal,
            SustainedMelInsts = sustainedMelInsts,
        };
    }

    private static int PercPrioKey(QuantizedEvent pEv)
    {
        int pr = pEv.Prog;
        if (pr == 118 || pr == GmPrograms.PercSnare)
            return 0;
        if (GmPrograms.Timpani.Contains(pr))
            return 1;
        if (pr == GmPrograms.PercCymbal)
            return 2;
        if (GmPrograms.HighBells.Contains(pr))
            return 3;
        if (GmPrograms.Woodblock.Contains(pr))
            return 4;
        return 5;
    }

    private static PercParams ResolvePercParams(PercussionMuxContext ctx, QuantizedEvent pev)
    {
        int pr = pev.Prog;
        bool isTimp = GmPrograms.Timpani.Contains(pr);
        bool isSnare = pr == 118 || pr == GmPrograms.PercSnare;
        bool isCymbal = pr == GmPrograms.PercCymbal;
        bool isBell = GmPrograms.HighBells.Contains(pr);
        bool isWood = GmPrograms.Woodblock.Contains(pr);
        bool isShaker = GmPrograms.Shaker.Contains(pr);
        bool isAccent = isTimp || isSnare || isCymbal || isBell;

        int pInst = ctx.AllowClassicFallback
            ? (isTimp ? 23
                : isSnare ? 46
                : isCymbal ? 47
                : isBell ? 54
                : isWood ? 55
                : isShaker ? 64
                : 28)
            : 0;

        if (ctx.PercInstMap is not null && pev.RawDrumNote is { } gmDn &&
            ctx.PercInstMap.TryGetValue(SidFont.SidFontEntry.PackPercKey(gmDn, pev.DrumKit), out int mappedInst))
        {
            if (ctx.AllowClassicFallback || (mappedInst >= 1 && mappedInst <= ctx.Instruments.Count))
                pInst = mappedInst;
        }
        if (pev.ForcedInst is { } forcedId && forcedId >= 1 && forcedId <= ctx.Instruments.Count)
            pInst = forcedId;

        int effPPitch = (isTimp && pev.Pitch > 72) ? (36 + MusicMath.Mod(pev.Pitch, 12)) : pev.Pitch;
        if (isBell && effPPitch > 71)
            effPPitch = 71;
        else if (isWood && effPPitch > 59)
            effPPitch = 59;

        int maxWt = ctx.InstMaxWtRel.GetValueOrDefault(pInst, 0);
        int pNote = MidiParser.MidiPitchToGt(effPPitch, maxWt);
        int pDur = isAccent ? 2 : 1;
        return new PercParams(pr, pInst, effPPitch, pNote, pDur, isAccent);
    }

    private static (byte Cmd, byte Data) PercVelFx(IReadOnlyList<InstrumentDef> instruments, int pInstId, int pevVel)
    {
        if (pInstId < 1 || pInstId > instruments.Count)
            return (0, 0);
        double velNorm = Math.Max(0.15, Math.Min(1.0, pevVel / 110.0));
        if (velNorm >= 0.88)
            return (0, 0);
        var insD = instruments[pInstId - 1];
        byte adV = insD.Ad;
        byte srV = insD.Sr;
        int aN = (adV >> 4) & 0x0F;
        int dN = adV & 0x0F;
        int sN = (srV >> 4) & 0x0F;
        int rN = srV & 0x0F;
        if (sN >= 2)
        {
            int newS = Math.Max(0, Math.Min(sN, MusicMath.RoundToInt(sN * Math.Pow(velNorm, 1.35))));
            int newR = rN > 1 ? Math.Max(1, rN - (velNorm < 0.55 ? 1 : 0)) : rN;
            byte newSr = (byte)((newS << 4) | newR);
            if (newSr != srV)
                return (Gt2Constants.CmdSetSr, newSr);
        }
        if (dN >= 2)
        {
            int dDrop = velNorm < 0.45 ? 2 : (velNorm < 0.78 ? 1 : 0);
            int newD = Math.Max(0, dN - dDrop);
            if (newD != dN)
                return (Gt2Constants.CmdSetAd, (byte)((aN << 4) | newD));
        }
        return (0, 0);
    }

    private static int ScaleVelByLayerVol(int vel, byte? layerVol) =>
        layerVol is >= 1 and < 15
            ? Math.Clamp((int)Math.Round(vel * (layerVol.Value / 15.0)), 1, 127)
            : vel;

    private static bool IsLeadGuardBlocked(QuantizedEvent?[][] chActiveEv, TrackerRow[][] chRows, int totalRows, int c, int r)
    {
        int wStart = Math.Max(0, r - 4);
        int wEnd = Math.Min(totalRows, r + 4);
        for (int kc = wStart; kc < wEnd; kc++)
        {
            if (chActiveEv[c][kc] is not null || (chRows[c][kc].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax))
                return true;
        }
        return false;
    }

    private static bool IsPerNoteFilteredDrum(IReadOnlyList<InstrumentDef> instruments, int pInst) =>
        pInst >= 1 && pInst <= instruments.Count &&
        instruments[pInst - 1].IsPerNoteFilter &&
        instruments[pInst - 1].FtPtr > 0;

    private static bool IsHighFreqPercProg(int pr) =>
        pr == GmPrograms.PercCymbal || pr == GmPrograms.PercSnare ||
        GmPrograms.HighBells.Contains(pr) || GmPrograms.Shaker.Contains(pr);

    // Multi-SID Bar-Coherent Percussion ("Beat Preserver")
    private static int MultiplexMultiSidPercussion(PercussionMuxContext ctx)
    {
        int effBarRows = Math.Max(4, ctx.BarRows > 0 ? ctx.BarRows : 16);
        int[] baseFreeOrder = ctx.NumCh >= 9
            ? [8, 7, 6, 5, 4, 2, 1, 3, 0]
            : [5, 4, 3, 2, 1, 0];
        int primaryPercCh = ctx.NumCh >= 9 ? 8 : 5;
        int primaryPercChip = primaryPercCh / 3;
        HashSet<int> leadGuardChs = ctx.NumCh >= 9 ? [0, 3, 6] : [0, 3];

        foreach (var pev in ctx.PercEvents)
        {
            if (pev.Prog == GmPrograms.PercCymbal && pev.R0 >= 0 && pev.R0 < ctx.TotalRows)
                ctx.CymbalRows.Add(pev.R0);
        }

        var (streamBars, streamMinPrio, streamTotalHits) = GroupPercussionStreams(ctx, effBarRows);
        var orderedGlobalStreams = streamBars.Keys
            .OrderBy(sk => streamMinPrio[sk])
            .ThenByDescending(sk => streamTotalHits[sk])
            .ThenBy(sk => sk.Kind)
            .ThenBy(sk => sk.Val)
            .ToList();

        foreach (var sKey in orderedGlobalStreams)
        {
            var barsDict = streamBars[sKey];
            var sortedB = barsDict.Keys.OrderBy(b => b).ToList();
            foreach (int bI in sortedB)
            {
                barsDict[bI].Sort((a, b) =>
                {
                    int cmp = a.R0.CompareTo(b.R0);
                    return cmp != 0 ? cmp : b.Vel.CompareTo(a.Vel);
                });
            }

            if (streamMinPrio[sKey] <= 1)
            {
                PlaceCorePercussionStream(ctx, barsDict, sortedB, baseFreeOrder, primaryPercCh, leadGuardChs);
                continue;
            }

            var phrases = GroupContiguousBarPhrases(sortedB);
            foreach (var phBars in phrases)
            {
                int phTotalHits = phBars.Sum(bI => barsDict[bI].Count);
                bool isGroovePhrase = (phBars.Count >= 2 && phTotalHits >= 4) || (phBars.Count == 1 && phTotalHits >= 3);
                if (!isGroovePhrase)
                {
                    PlaceSparsePhraseHits(ctx, phBars, barsDict, baseFreeOrder, primaryPercCh, primaryPercChip, leadGuardChs);
                    continue;
                }

                PlaceGroovePhraseWithThinning(
                    ctx, effBarRows, phBars, barsDict, baseFreeOrder, primaryPercCh, primaryPercChip, leadGuardChs);
            }
        }

        if (ctx.PercPlacedMeta is not null)
            PlaceUniformMultiVoiceDrumLayers(ctx, baseFreeOrder, leadGuardChs);

        return 0;
    }

    private static (
        Dictionary<PercStreamKey, Dictionary<int, List<QuantizedEvent>>> StreamBars,
        Dictionary<PercStreamKey, int> StreamMinPrio,
        Dictionary<PercStreamKey, int> StreamTotalHits)
        GroupPercussionStreams(PercussionMuxContext ctx, int effBarRows)
    {
        var streamBars = new Dictionary<PercStreamKey, Dictionary<int, List<QuantizedEvent>>>();
        var streamMinPrio = new Dictionary<PercStreamKey, int>();
        var streamTotalHits = new Dictionary<PercStreamKey, int>();

        foreach (var pev in ctx.PercEvents)
        {
            int r = pev.R0;
            if (r < 0 || r >= ctx.TotalRows)
                continue;
            int bIdx = MusicMath.FloorDiv(r, effBarRows);
            var sKey = pev.RawDrumNote is { } dn
                ? new PercStreamKey(0, dn, pev.LockCh ?? -1, pev.ForcedInst ?? -1)
                : new PercStreamKey(1, pev.Prog, pev.LockCh ?? -1, pev.ForcedInst ?? -1);
            if (!streamBars.TryGetValue(sKey, out var bDict))
            {
                bDict = new Dictionary<int, List<QuantizedEvent>>();
                streamBars[sKey] = bDict;
            }
            if (!bDict.TryGetValue(bIdx, out var bList))
            {
                bList = [];
                bDict[bIdx] = bList;
            }
            bList.Add(pev);
            int prK = PercPrioKey(pev);
            if (!streamMinPrio.TryGetValue(sKey, out int curP) || prK < curP)
                streamMinPrio[sKey] = prK;
            streamTotalHits[sKey] = streamTotalHits.GetValueOrDefault(sKey) + 1;
        }

        return (streamBars, streamMinPrio, streamTotalHits);
    }

    private static List<List<int>> GroupContiguousBarPhrases(List<int> sortedBars)
    {
        var phrases = new List<List<int>>();
        var curPh = new List<int> { sortedBars[0] };
        for (int i = 1; i < sortedBars.Count; i++)
        {
            int bI = sortedBars[i];
            if (bI - curPh[^1] <= 1)
            {
                curPh.Add(bI);
            }
            else
            {
                phrases.Add(curPh);
                curPh = [bI];
            }
        }
        if (curPh.Count > 0)
            phrases.Add(curPh);
        return phrases;
    }

    private static void PlaceCorePercussionStream(
        PercussionMuxContext ctx,
        Dictionary<int, List<QuantizedEvent>> barsDict,
        List<int> sortedB,
        int[] baseFreeOrder,
        int primaryPercCh,
        HashSet<int> leadGuardChs)
    {
        foreach (int bI in sortedB)
        {
            foreach (var pev in barsDict[bI])
            {
                int r = pev.R0;
                var pp = ResolvePercParams(ctx, pev);
                if (!ctx.AllowClassicFallback && (pp.PInst < 1 || pp.PInst > ctx.Instruments.Count))
                    continue;
                int pevVel = pev.Vel;
                int[] coreOrd;
                if (pev.LockCh is { } lockedC && lockedC >= 0 && lockedC < ctx.NumCh)
                    coreOrd = [lockedC];
                else if (GmPrograms.Timpani.Contains(pp.Pr) && ctx.CymbalRows.Contains(r))
                    coreOrd = [.. baseFreeOrder.Where(c => c != primaryPercCh), primaryPercCh];
                else if (pp.Pr == GmPrograms.PercSnare && !IsPerNoteFilteredDrum(ctx.Instruments, pp.PInst))
                    coreOrd = baseFreeOrder.OrderBy(ck => IsChLpFiltered(ctx, ck, r) ? 1 : 0).ToArray();
                else
                    coreOrd = baseFreeOrder;

                foreach (int c in coreOrd)
                {
                    if (CanPlaceMulti(
                        ctx, c, r, pp.PInst, pevVel, pp.IsAccent, isShortNonAccent: false,
                        primaryPercCh, leadGuardChs, ctx.PercBusy, ctx.PercBusyInst, ctx.PercBusyVel,
                        ctx.PercBusyIsCymbal, ctx.UsedPercByRow, simNotes: null))
                    {
                        CommitHitMulti(ctx, c, r, pp, pevVel, pev.SubRowDelayFrames);
                        break;
                    }
                }
            }
        }
    }

    private static void PlaceSparsePhraseHits(
        PercussionMuxContext ctx,
        List<int> phBars,
        Dictionary<int, List<QuantizedEvent>> barsDict,
        int[] baseFreeOrder,
        int primaryPercCh,
        int primaryPercChip,
        HashSet<int> leadGuardChs)
    {
        foreach (int bI in phBars)
        {
            foreach (var pev in barsDict[bI])
            {
                int r = pev.R0;
                var pp = ResolvePercParams(ctx, pev);
                if (!ctx.AllowClassicFallback && (pp.PInst < 1 || pp.PInst > ctx.Instruments.Count))
                    continue;
                int pevVel = pev.Vel;
                bool isHf = IsHighFreqPercProg(pp.Pr);
                bool isPerNoteDrum = IsPerNoteFilteredDrum(ctx.Instruments, pp.PInst);
                int[] phraseOrd = pev.LockCh is { } lockedC && lockedC >= 0 && lockedC < ctx.NumCh
                    ? [lockedC]
                    : (!isPerNoteDrum && isHf
                        ? baseFreeOrder.OrderBy(ck => IsChLpFiltered(ctx, ck, r) ? 1 : 0).ToArray()
                        : baseFreeOrder);
                bool isShortNonAccent = !pp.IsAccent && pp.PDur == 1;
                var (chosenC, _) = PickPercussionChannel(
                    ctx, phraseOrd, r, pp.PInst, pevVel, pp.IsAccent, isPerNoteDrum, isShortNonAccent,
                    primaryPercCh, primaryPercChip, leadGuardChs,
                    ctx.PercBusy, ctx.PercBusyInst, ctx.PercBusyVel, ctx.PercBusyIsCymbal, ctx.UsedPercByRow, notes: null);
                if (chosenC >= 0)
                    CommitHitMulti(ctx, chosenC, r, pp, pevVel, pev.SubRowDelayFrames);
            }
        }
    }

    private static void PlaceGroovePhraseWithThinning(
        PercussionMuxContext ctx,
        int effBarRows,
        List<int> phBars,
        Dictionary<int, List<QuantizedEvent>> barsDict,
        int[] baseFreeOrder,
        int primaryPercCh,
        int primaryPercChip,
        HashSet<int> leadGuardChs)
    {
        var barSims = new List<BarSimResult>(phBars.Count);
        int? prefCh = null;
        foreach (int bI in phBars)
        {
            var sim = SimulateBarHits(ctx, effBarRows, bI, barsDict[bI], prefCh, baseFreeOrder, primaryPercCh, primaryPercChip, leadGuardChs);
            barSims.Add(sim);
            if (sim.Ratio >= 0.85 && sim.DomC is not null)
                prefCh = sim.DomC;
        }

        int nPb = barSims.Count;
        var chosenSims = barSims;
        var keep = BuildKeepWithRunFilter(barSims, minRunLen: 1);
        if (nPb >= 2)
        {
            if (keep.Count(x => x) / (double)nPb >= 0.70)
            {
                if (nPb >= 3)
                    keep = BuildKeepWithRunFilter(barSims, minRunLen: 2);
            }
            else if (TryFindMeterAwareThinning(
                ctx, effBarRows, phBars, barsDict, baseFreeOrder, primaryPercCh, primaryPercChip, leadGuardChs,
                out var thinSims, out var thinKeep))
            {
                chosenSims = thinSims;
                keep = thinKeep;
            }
            else
            {
                keep = BuildKeepWithRunFilter(barSims, minRunLen: 4);
                if (!keep.Any(x => x))
                    return;
            }
        }

        for (int idxK = 0; idxK < nPb; idxK++)
        {
            if (keep[idxK])
            {
                foreach (var hit in chosenSims[idxK].Plan)
                    CommitHitMulti(ctx, hit.C, hit.R, new PercParams(hit.Pr, hit.PInst, hit.EffPPitch, hit.PNote, hit.PDur, IsAccent: false), hit.PevVel, hit.SubRowDelayFrames);
            }
        }
    }

    private static bool TryFindMeterAwareThinning(
        PercussionMuxContext ctx,
        int effBarRows,
        List<int> phBars,
        Dictionary<int, List<QuantizedEvent>> barsDict,
        int[] baseFreeOrder,
        int primaryPercCh,
        int primaryPercChip,
        HashSet<int> leadGuardChs,
        out List<BarSimResult> bestThinSims,
        out bool[] bestThinKeep)
    {
        bestThinSims = [];
        bestThinKeep = [];

        int nPb = phBars.Count;
        int fullHitCount = 0;
        double fullVelSum = 0.0;
        var activePhases = new SortedSet<int>();
        foreach (int bI in phBars)
        {
            foreach (var evP in barsDict[bI])
            {
                fullHitCount++;
                fullVelSum += evP.Vel;
                activePhases.Add(MusicMath.Mod(evP.R0, effBarRows));
            }
        }

        var phArr = activePhases.ToArray();
        int firstPhase = phArr.Length > 0 ? phArr[0] : 0;
        int baseStep = 0;
        for (int pi = 1; pi < phArr.Length; pi++)
            baseStep = baseStep == 0 ? (phArr[pi] - phArr[pi - 1]) : Gcd(baseStep, phArr[pi] - phArr[pi - 1]);
        if (baseStep <= 0 && phArr.Length == 1)
            baseStep = Math.Max(1, effBarRows);
        if (baseStep <= 0)
            baseStep = 1;

        var candidatePreds = new List<Func<int, bool>>();
        int fp = firstPhase;
        int twoStep = baseStep * 2;
        if (twoStep <= effBarRows)
        {
            int ts = twoStep;
            int bs = baseStep;
            candidatePreds.Add(ph => MusicMath.Mod(ph - fp, ts) == bs);
            candidatePreds.Add(ph => MusicMath.Mod(ph - fp, ts) == 0);
        }
        if (effBarRows >= 6 && (effBarRows % 3) == 0)
        {
            int third = effBarRows / 3;
            if (third > baseStep)
            {
                int th = third;
                candidatePreds.Add(ph => MusicMath.Mod(ph - fp, th) == 0);
            }
        }
        int fourStep = baseStep * 4;
        if (fourStep <= effBarRows)
        {
            int fs = fourStep;
            int ts = twoStep;
            candidatePreds.Add(ph => MusicMath.Mod(ph - fp, fs) == ts);
            candidatePreds.Add(ph => MusicMath.Mod(ph - fp, fs) == 0);
        }

        double bestThinScore = double.NegativeInfinity;
        bool found = false;
        int minRetainedHits = Math.Max(nPb, (int)Math.Ceiling(fullHitCount * 0.25));

        foreach (var pred in candidatePreds)
        {
            int candHits = 0;
            double candVel = 0.0;
            var filteredByBar = new Dictionary<int, List<QuantizedEvent>>(nPb);
            foreach (int bI in phBars)
            {
                var sub = new List<QuantizedEvent>();
                foreach (var evP in barsDict[bI])
                {
                    if (pred(MusicMath.Mod(evP.R0, effBarRows)))
                    {
                        sub.Add(evP);
                        candHits++;
                        candVel += evP.Vel;
                    }
                }
                filteredByBar[bI] = sub;
            }
            if (candHits == 0 || candHits < minRetainedHits || candHits >= fullHitCount)
                continue;

            var tSims = new List<BarSimResult>(nPb);
            int? tPrefCh = null;
            foreach (int bI in phBars)
            {
                var subEvs = filteredByBar[bI];
                if (subEvs.Count == 0)
                {
                    tSims.Add(new BarSimResult(bI, 0.0, [], tPrefCh));
                    continue;
                }
                var sim = SimulateBarHits(ctx, effBarRows, bI, subEvs, tPrefCh, baseFreeOrder, primaryPercCh, primaryPercChip, leadGuardChs);
                tSims.Add(sim);
                if (sim.Ratio >= 0.85 && sim.DomC is not null)
                    tPrefCh = sim.DomC;
            }

            var tKeep = BuildKeepWithRunFilter(tSims, nPb >= 3 ? 2 : 1);
            double coverage = tKeep.Count(x => x) / (double)nPb;
            if (coverage < 0.70)
                continue;

            double velShare = fullVelSum > 0.0 ? candVel / fullVelSum : 0.0;
            double hitRatio = fullHitCount > 0 ? candHits / (double)fullHitCount : 0.0;
            double gapPenalty = CountInteriorGaps(tKeep) / (double)nPb;
            double score = coverage + 0.35 * velShare + 0.15 * hitRatio - 0.50 * gapPenalty;
            if (score > bestThinScore)
            {
                bestThinScore = score;
                bestThinSims = tSims;
                bestThinKeep = tKeep;
                found = true;
            }
        }

        return found;
    }

    private static bool[] BuildKeepWithRunFilter(List<BarSimResult> sims, int minRunLen)
    {
        int n = sims.Count;
        var k = sims.Select(bs => bs.Plan.Count > 0 && bs.Ratio >= 0.85).ToArray();
        if (n >= 2)
        {
            for (int ki = 1; ki < n - 1; ki++)
            {
                if (!k[ki] && sims[ki].Ratio >= 0.75 && k[ki - 1] && k[ki + 1])
                    k[ki] = true;
            }
            if (minRunLen > 1)
            {
                int ri = 0;
                while (ri < n)
                {
                    if (!k[ri])
                    {
                        ri++;
                        continue;
                    }
                    int rEnd = ri;
                    while (rEnd < n && k[rEnd])
                        rEnd++;
                    if (rEnd - ri < minRunLen)
                    {
                        for (int z = ri; z < rEnd; z++)
                            k[z] = false;
                    }
                    ri = rEnd;
                }
            }
        }
        return k;
    }

    private static int CountInteriorGaps(bool[] k)
    {
        int first = Array.IndexOf(k, true);
        int last = Array.LastIndexOf(k, true);
        if (first < 0 || last <= first)
            return 0;
        int gaps = 0;
        for (int gi = first; gi <= last; gi++)
        {
            if (!k[gi])
                gaps++;
        }
        return gaps;
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0)
        {
            int t = a % b;
            a = b;
            b = t;
        }
        return Math.Abs(a);
    }

    private static bool IsChLpFiltered(PercussionMuxContext ctx, int cIdx, int rIdx)
    {
        var ftLP = ctx.Tables?.FtL;
        var ftRP = ctx.Tables?.FtR;
        if (ctx.SecFtMapByChip is null || ftLP is null || ftRP is null || ftLP.Count == 0 || ctx.GetSecIdFn is null)
            return false;

        int chipI = MusicMath.FloorDiv(cIdx, 3);
        int sId = ctx.GetSecIdFn(rIdx);
        var ck = (chipI, sId);
        if (!ctx.SecLpMaskCache.TryGetValue(ck, out int maskLp))
        {
            int fp = 0;
            if (ctx.SecFtMapByChip.TryGetValue(chipI, out var cMap))
                cMap.TryGetValue(sId, out fp);
            if (fp >= 1 && fp <= ftLP.Count && ftLP[fp - 1] >= 0x80 && ftLP[fp - 1] != Gt2Constants.TableEndJump)
            {
                int fMode = ftLP[fp - 1] & 0xF0;
                maskLp = (fMode == Gt2Constants.FilterLp || fMode == Gt2Constants.FilterLpBp) ? (ftRP[fp - 1] & 0x07) : 0;
            }
            else
            {
                maskLp = 0;
            }
            ctx.SecLpMaskCache[ck] = maskLp;
        }
        return (maskLp & (1 << MusicMath.Mod(cIdx, 3))) != 0;
    }

    private static bool CanPlaceMulti(
        PercussionMuxContext ctx,
        int c, int r, int pInst, int pevVel, bool isAccent, bool isShortNonAccent,
        int primaryPercCh,
        HashSet<int> leadGuardChs,
        bool[][] busyMap, int[][] busyInstMap, int[][] busyVelMap, bool[][] busyCymbalMap,
        Dictionary<int, HashSet<int>> usedRowMap,
        Dictionary<(int C, int R), int>? simNotes)
    {
        if (usedRowMap.TryGetValue(r, out var usedSet) && usedSet.Contains(c))
            return false;
        if (ctx.IsChipQuietAtSpanFn is not null && ctx.IsChipQuietAtSpanFn(c / 3, r, r + 1))
            return false;

        byte GetRow0(int chIdx, int rowIdx) =>
            simNotes is not null && simNotes.TryGetValue((chIdx, rowIdx), out int sn)
                ? (byte)sn
                : ctx.ChRows[chIdx][rowIdx].Note;

        if (busyMap[c][r])
        {
            byte row0B = GetRow0(c, r);
            bool isTailRow = row0B is Gt2Constants.NoteRest or Gt2Constants.NoteKeyOff;
            bool canRetrigTail = isTailRow && (
                (busyInstMap[c][r] == pInst && pevVel >= busyVelMap[c][r]) ||
                (c == primaryPercCh && isAccent && pevVel >= 60) ||
                (isShortNonAccent && !busyCymbalMap[c][r]));
            if (!canRetrigTail)
                return false;
        }
        if (leadGuardChs.Contains(c) && IsLeadGuardBlocked(ctx.ChActiveEv, ctx.ChRows, ctx.TotalRows, c, r))
            return false;

        byte row0 = GetRow0(c, r);
        return ctx.ChActiveEv[c][r] is null && (row0 is Gt2Constants.NoteRest or Gt2Constants.NoteKeyOff);
    }

    private static int TryBakeDelayedVelInst(PercussionMuxContext ctx, int instId, byte fxCmd, byte fxData)
    {
        if (fxCmd is not (Gt2Constants.CmdSetSr or Gt2Constants.CmdSetAd))
            return instId;
        if (instId < 1 || instId > ctx.Instruments.Count)
            return instId;
        var key = (instId, fxCmd, fxData);
        if (ctx.DelayedVelBakeCache.TryGetValue(key, out int cached))
            return cached;
        if (ctx.Instruments is not List<InstrumentDef> mutInsts || mutInsts.Count >= byte.MaxValue)
            return instId;

        var cl = mutInsts[instId - 1].Clone();
        cl.Id = mutInsts.Count + 1;
        if (fxCmd == Gt2Constants.CmdSetSr)
            cl.Sr = fxData;
        else
            cl.Ad = fxData;
        cl.BakedFromInstId = mutInsts[instId - 1].BakedFromInstId > 0 ? mutInsts[instId - 1].BakedFromInstId : instId;
        mutInsts.Add(cl);
        ctx.DelayedVelBakeCache[key] = cl.Id;
        return cl.Id;
    }

    private static (int InstId, byte Cmd, byte Data) ResolvePercInstAndFx(
        PercussionMuxContext ctx,
        int instId,
        int effVel,
        int subRowDelayFrames)
    {
        var (velCmd, velData) = PercVelFx(ctx.Instruments, instId, effVel);
        if (subRowDelayFrames <= 0)
            return (instId, velCmd, velData);

        int bakedInst = TryBakeDelayedVelInst(ctx, instId, velCmd, velData);
        return (bakedInst, Gt2Constants.CmdNoteDelay, (byte)Math.Clamp(subRowDelayFrames, 1, 0x7F));
    }

    private static void CommitHitMulti(PercussionMuxContext ctx, int c, int r, PercParams pp, int pevVel, int subRowDelayFrames = 0)
    {
        int pDurEff = (pp.PDur == 2 && r + 1 < ctx.TotalRows &&
                       (ctx.ChActiveEv[c][r + 1] is not null || ctx.PercBusy[c][r + 1])) ? 1 : pp.PDur;
        byte? primaryVol = (pp.PInst >= 1 && pp.PInst <= ctx.Instruments.Count)
            ? ctx.Instruments[pp.PInst - 1].PrimaryLayerVol
            : null;
        var (finalInst, pFxC, pFxD) = ResolvePercInstAndFx(
            ctx, pp.PInst, ScaleVelByLayerVol(pevVel, primaryVol), subRowDelayFrames);
        ctx.ChRows[c][r].Note = (byte)pp.PNote;
        ctx.ChRows[c][r].Inst = (byte)finalInst;
        ctx.ChRows[c][r].Cmd = pFxC;
        ctx.ChRows[c][r].Data = pFxD;
        if (pDurEff == 2 && r + 1 < ctx.TotalRows && ctx.ChRows[c][r + 1].Note == Gt2Constants.NoteKeyOff)
            ctx.ChRows[c][r + 1].Note = Gt2Constants.NoteRest;

        bool isRingPerc = pp.PDur == 2 && (
            pp.Pr == GmPrograms.PercCymbal ||
            GmPrograms.HighBells.Contains(pp.Pr) ||
            GmPrograms.Timpani.Contains(pp.Pr) ||
            (pp.PInst >= 1 && pp.PInst <= ctx.Instruments.Count && (ctx.Instruments[pp.PInst - 1].Ad & 0x0F) >= 8));

        int ringLen = pDurEff;
        if (isRingPerc)
        {
            int maxRing = Math.Min(ctx.TotalRows, r + 8);
            while (r + ringLen < maxRing &&
                   ctx.ChActiveEv[c][r + ringLen] is null &&
                   !ctx.PercBusy[c][r + ringLen] &&
                   ctx.ChRows[c][r + ringLen].Note == Gt2Constants.NoteRest)
            {
                ringLen++;
            }
        }
        else if (subRowDelayFrames > 0 && ringLen == 1 &&
                 r + 1 < ctx.TotalRows &&
                 ctx.ChActiveEv[c][r + 1] is null &&
                 !ctx.PercBusy[c][r + 1] &&
                 ctx.ChRows[c][r + 1].Note == Gt2Constants.NoteRest)
        {
            // Keep sub-row delayed hits audible past the row boundary instead of cutting to 1 frame.
            ringLen = 2;
        }
        int rOff = r + ringLen;
        if (rOff < ctx.TotalRows && ctx.ChActiveEv[c][rOff] is null && ctx.ChRows[c][rOff].Note == Gt2Constants.NoteRest)
            ctx.ChRows[c][rOff].Note = Gt2Constants.NoteKeyOff;

        int endP = Math.Min(ctx.TotalRows, r + pDurEff);
        bool isCymHit = pp.Pr == GmPrograms.PercCymbal;
        if (isCymHit)
            ctx.CymbalPlacedRows.Add(r);
        for (int kp = r; kp < endP; kp++)
        {
            ctx.PercBusy[c][kp] = true;
            ctx.PercBusyInst[c][kp] = pp.PInst;
            ctx.PercBusyVel[c][kp] = pevVel;
            ctx.PercBusyIsCymbal[c][kp] = isCymHit;
        }
        if (ctx.PercPlacedMeta is not null)
            ctx.PercPlacedMeta[(c, r)] = new PercPlacedMeta(pp.Pr, r, endP, pp.EffPPitch, pevVel);
        if (!ctx.UsedPercByRow.TryGetValue(r, out var set))
        {
            set = [];
            ctx.UsedPercByRow[r] = set;
        }
        set.Add(c);
    }

    private static bool IsChipFilterCompat(
        PercussionMuxContext ctx,
        int chipI,
        int rStart,
        int rEnd,
        byte subMode,
        int subCutoff,
        byte subRes,
        bool subSweep,
        int[][] busyInstMap)
    {
        int hiR = Math.Min(ctx.TotalRows, Math.Max(rStart + 1, rEnd));
        bool chipIs6581 = ctx.ChipModels is not null && chipI < ctx.ChipModels.Count
            && DualSid.Is6581(ctx.ChipModels[chipI]);

        if (ctx.Tables is not null && ctx.SecFtMapByChip is not null && ctx.GetSecIdFn is not null
            && ctx.SecFtMapByChip.TryGetValue(chipI, out var cMap))
        {
            int lastSecId = int.MinValue;
            for (int rr = rStart; rr < hiR; rr++)
            {
                int sId = ctx.GetSecIdFn(rr);
                if (sId == lastSecId)
                    continue;
                lastSecId = sId;
                if (cMap.TryGetValue(sId, out int secFp) && secFp > 0
                    && Stage3Fx.TryGetFilterHardwareProps(ctx.Tables, secFp, out byte cMode, out int cCut, out byte cRes, out bool cSweep)
                    && !FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
                        cMode, cCut, cRes, cSweep,
                        subMode, subCutoff, subRes, subSweep,
                        maxCutoffOctaves: 0.35, maxResDelta: 3, is6581: chipIs6581))
                {
                    return false;
                }
            }
        }

        if (ctx.Tables is null)
            return true;

        var (cc0, cc1, cc2) = DualSid.ChipChannels(chipI);
        int maxPossibleRelRows = ctx.SecPerRow > 1e-4
            ? (int)Math.Ceiling(Stage3Fx.SidRelSecTable[15] / ctx.SecPerRow)
            : 0;

        foreach (int c in new[] { cc0, cc1, cc2 })
        {
            if (c < 0 || c >= ctx.NumCh)
                continue;

            bool sawActiveAtStart = false;
            for (int rr = rStart; rr < hiR; rr++)
            {
                int mInstId = ResolveActiveInstAtRow(ctx, c, rr, busyInstMap);
                if (mInstId > 0 && rr == rStart)
                    sawActiveAtStart = true;
                if (mInstId < 1 || mInstId > ctx.Instruments.Count)
                    continue;
                var mDef = ctx.Instruments[mInstId - 1];
                if (!mDef.IsPerNoteFilter || mDef.FtPtr <= 0)
                    continue;
                if (Stage3Fx.TryGetFilterHardwareProps(ctx.Tables, mDef.FtPtr, out byte mMode, out int mCut, out byte mRes, out bool mSweep)
                    && !FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
                        mMode, mCut, mRes, mSweep,
                        subMode, subCutoff, subRes, subSweep,
                        maxCutoffOctaves: 0.35, maxResDelta: 3, is6581: chipIs6581))
                {
                    return false;
                }
            }

            if (!sawActiveAtStart && maxPossibleRelRows > 0 && rStart > 0)
            {
                int minLookback = Math.Max(0, rStart - maxPossibleRelRows);
                for (int rr = rStart - 1; rr >= minLookback; rr--)
                {
                    int mInstId = ResolveActiveInstAtRow(ctx, c, rr, busyInstMap);
                    if (mInstId < 1 || mInstId > ctx.Instruments.Count)
                    {
                        if (ctx.ChRows[c][rr].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                            break;
                        continue;
                    }
                    var mDef = ctx.Instruments[mInstId - 1];
                    int relRows = (int)Math.Ceiling(Stage3Fx.SidRelSecTable[Math.Clamp(mDef.BaseR, 0, 15)] / ctx.SecPerRow);
                    if (rr + relRows > rStart && mDef.IsPerNoteFilter && mDef.FtPtr > 0
                        && Stage3Fx.TryGetFilterHardwareProps(ctx.Tables, mDef.FtPtr, out byte mMode, out int mCut, out byte mRes, out bool mSweep)
                        && !FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
                            mMode, mCut, mRes, mSweep,
                            subMode, subCutoff, subRes, subSweep,
                            maxCutoffOctaves: 0.35, maxResDelta: 3, is6581: chipIs6581))
                    {
                        return false;
                    }
                    break;
                }
            }
        }

        return true;
    }

    private static int ResolveActiveInstAtRow(PercussionMuxContext ctx, int c, int rr, int[][] busyInstMap)
    {
        var ev = ctx.ChActiveEv[c][rr];
        if (ev is not null && !ev.IsDrum)
            return ctx.ChRows[c][Math.Clamp(ev.R0, 0, ctx.TotalRows - 1)].Inst;
        if (ctx.ChRows[c][rr].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
            return ctx.ChRows[c][rr].Inst;
        return busyInstMap[c][rr] > 0 ? busyInstMap[c][rr] : 0;
    }

    private static (int ChosenC, bool UsedTailRetrig) PickPercussionChannel(
        PercussionMuxContext ctx,
        int[] effOrd,
        int r,
        int pInst,
        int pevVel,
        bool isAccent,
        bool isPerNoteDrum,
        bool isShortNonAccent,
        int primaryPercCh,
        int primaryPercChip,
        HashSet<int> leadGuardChs,
        bool[][] busy,
        int[][] busyInst,
        int[][] busyVel,
        bool[][] busyCymbal,
        Dictionary<int, HashSet<int>> usedByRow,
        Dictionary<(int C, int R), int>? notes)
    {
        bool hasDrumFt = false;
        byte dMode = 0, dRes = 0;
        int dCut = 0;
        bool dSweep = false;
        if (isPerNoteDrum && ctx.Tables is not null && pInst >= 1 && pInst <= ctx.Instruments.Count)
        {
            var dDef = ctx.Instruments[pInst - 1];
            hasDrumFt = dDef.FtPtr > 0
                && Stage3Fx.TryGetFilterHardwareProps(ctx.Tables, dDef.FtPtr, out dMode, out dCut, out dRes, out dSweep);
        }

        bool IsDrumChCompat(int c)
        {
            int ci = MusicMath.FloorDiv(c, 3);
            return ci == primaryPercChip || !hasDrumFt || IsChipFilterCompat(ctx, ci, r, r + 2, dMode, dCut, dRes, dSweep, busyInst);
        }

        if (isPerNoteDrum)
        {
            foreach (int c in effOrd)
            {
                if (c / 3 == primaryPercChip && !busy[c][r] &&
                    CanPlaceMulti(ctx, c, r, pInst, pevVel, isAccent, isShortNonAccent, primaryPercCh, leadGuardChs, busy, busyInst, busyVel, busyCymbal, usedByRow, notes))
                    return (c, false);
            }
            foreach (int c in effOrd)
            {
                if (c / 3 == primaryPercChip && busy[c][r] &&
                    CanPlaceMulti(ctx, c, r, pInst, pevVel, isAccent, isShortNonAccent, primaryPercCh, leadGuardChs, busy, busyInst, busyVel, busyCymbal, usedByRow, notes))
                    return (c, true);
            }
        }
        foreach (int c in effOrd)
        {
            if (!busy[c][r] && IsDrumChCompat(c) &&
                CanPlaceMulti(ctx, c, r, pInst, pevVel, isAccent, isShortNonAccent, primaryPercCh, leadGuardChs, busy, busyInst, busyVel, busyCymbal, usedByRow, notes))
                return (c, false);
        }
        foreach (int c in effOrd)
        {
            if (busy[c][r] && IsDrumChCompat(c) &&
                CanPlaceMulti(ctx, c, r, pInst, pevVel, isAccent, isShortNonAccent, primaryPercCh, leadGuardChs, busy, busyInst, busyVel, busyCymbal, usedByRow, notes))
                return (c, true);
        }
        if (hasDrumFt)
        {
            foreach (int c in effOrd)
            {
                if (!busy[c][r] &&
                    CanPlaceMulti(ctx, c, r, pInst, pevVel, isAccent, isShortNonAccent, primaryPercCh, leadGuardChs, busy, busyInst, busyVel, busyCymbal, usedByRow, notes))
                    return (c, false);
            }
            foreach (int c in effOrd)
            {
                if (busy[c][r] &&
                    CanPlaceMulti(ctx, c, r, pInst, pevVel, isAccent, isShortNonAccent, primaryPercCh, leadGuardChs, busy, busyInst, busyVel, busyCymbal, usedByRow, notes))
                    return (c, true);
            }
        }
        return (-1, false);
    }

    private static BarSimResult SimulateBarHits(
        PercussionMuxContext ctx,
        int effBarRows,
        int bIdx,
        List<QuantizedEvent> sEvs,
        int? prefCh,
        int[] baseFreeOrder,
        int primaryPercCh,
        int primaryPercChip,
        HashSet<int> leadGuardChs)
    {
        int bR0 = bIdx * effBarRows;
        int bR1 = Math.Min(ctx.TotalRows, bR0 + effBarRows + 2);
        var orderTrials = new List<int[]>();
        if (prefCh is { } pc && (!leadGuardChs.Contains(pc) || pc / 3 == primaryPercChip))
            orderTrials.Add([pc, .. baseFreeOrder.Where(x => x != pc)]);
        orderTrials.Add(baseFreeOrder);
        foreach (int anchorC in baseFreeOrder)
        {
            if ((!leadGuardChs.Contains(anchorC) || anchorC / 3 == primaryPercChip) && anchorC != prefCh)
                orderTrials.Add([anchorC, .. baseFreeOrder.Where(x => x != anchorC)]);
        }

        double bestScore = -1.0;
        var bestRes = new BarSimResult(bIdx, 0.0, [], prefCh);

        foreach (int[] trialOrd in orderTrials)
        {
            var simBusy = new bool[ctx.NumCh][];
            var simInst = new int[ctx.NumCh][];
            var simVel = new int[ctx.NumCh][];
            var simCymbal = new bool[ctx.NumCh][];
            for (int ci = 0; ci < ctx.NumCh; ci++)
            {
                simBusy[ci] = (bool[])ctx.PercBusy[ci].Clone();
                simInst[ci] = (int[])ctx.PercBusyInst[ci].Clone();
                simVel[ci] = (int[])ctx.PercBusyVel[ci].Clone();
                simCymbal[ci] = (bool[])ctx.PercBusyIsCymbal[ci].Clone();
            }
            var simUsed = new Dictionary<int, HashSet<int>>();
            foreach (var kv in ctx.UsedPercByRow)
            {
                if (kv.Key >= bR0 && kv.Key < bR1)
                    simUsed[kv.Key] = [.. kv.Value];
            }
            var simNotes = new Dictionary<(int C, int R), int>();
            var plan = new List<PlannedPercHit>(sEvs.Count);
            var chCounts = new Dictionary<int, int>();
            int lpHfHits = 0;
            int tailRetrigHits = 0;
            int coveredByCymbal = 0;

            foreach (var pev in sEvs)
            {
                int r = pev.R0;
                var pp = ResolvePercParams(ctx, pev);
                if (!ctx.AllowClassicFallback && (pp.PInst < 1 || pp.PInst > ctx.Instruments.Count))
                    continue;
                int pevVel = pev.Vel;
                bool isShortNonAccent = !pp.IsAccent && pp.PDur == 1;
                bool isHf = IsHighFreqPercProg(pp.Pr);
                bool isPerNoteDrum = IsPerNoteFilteredDrum(ctx.Instruments, pp.PInst);
                int[] effOrd = pev.LockCh is { } lockedC && lockedC >= 0 && lockedC < ctx.NumCh
                    ? [lockedC]
                    : (!isPerNoteDrum && isHf
                        ? trialOrd.OrderBy(ck => IsChLpFiltered(ctx, ck, r) ? 1 : 0).ToArray()
                        : trialOrd);
                var (chosenC, usedTailRetrig) = PickPercussionChannel(
                    ctx, effOrd, r, pp.PInst, pevVel, pp.IsAccent, isPerNoteDrum, isShortNonAccent,
                    primaryPercCh, primaryPercChip, leadGuardChs,
                    simBusy, simInst, simVel, simCymbal, simUsed, simNotes);
                if (chosenC >= 0)
                {
                    int c = chosenC;
                    int pDurEff = (pp.PDur == 2 && r + 1 < ctx.TotalRows &&
                                   (ctx.ChActiveEv[c][r + 1] is not null || simBusy[c][r + 1])) ? 1 : pp.PDur;
                    simNotes[(c, r)] = pp.PNote;
                    bool isCymHit = pp.Pr == GmPrograms.PercCymbal;
                    int endP = Math.Min(ctx.TotalRows, r + pDurEff);
                    for (int kp = r; kp < endP; kp++)
                    {
                        simBusy[c][kp] = true;
                        simInst[c][kp] = pp.PInst;
                        simVel[c][kp] = pevVel;
                        simCymbal[c][kp] = isCymHit;
                    }
                    if (!simUsed.TryGetValue(r, out var sSet))
                    {
                        sSet = [];
                        simUsed[r] = sSet;
                    }
                    sSet.Add(c);
                    chCounts[c] = chCounts.GetValueOrDefault(c) + 1;
                    if (!isPerNoteDrum && isHf && IsChLpFiltered(ctx, c, r))
                        lpHfHits++;
                    if (usedTailRetrig)
                        tailRetrigHits++;
                    plan.Add(new PlannedPercHit(c, r, pp.Pr, pp.PInst, pp.EffPPitch, pp.PNote, pp.PDur, pevVel, pev.SubRowDelayFrames));
                }
                else if (pp.Pr == GmPrograms.PercShaker && ctx.CymbalPlacedRows.Contains(r))
                {
                    coveredByCymbal++;
                }
            }

            double ratio = (plan.Count + coveredByCymbal) / (double)sEvs.Count;
            int? domC = chCounts.Count > 0
                ? chCounts.OrderByDescending(kv => kv.Value).First().Key
                : prefCh;
            double contBonus = (prefCh is not null && domC == prefCh && chCounts.Count == 1) ? 0.03 : 0.0;
            double lpPen = 0.25 * (lpHfHits / (double)Math.Max(1, sEvs.Count));
            double tailPen = 0.01 * (tailRetrigHits / (double)Math.Max(1, sEvs.Count));
            double scoreTrial = ratio - 0.02 * Math.Max(0, chCounts.Count - 1) + contBonus - lpPen - tailPen;
            if (scoreTrial > bestScore)
            {
                bestScore = scoreTrial;
                bestRes = new BarSimResult(bIdx, ratio, plan, domC);
                if (ratio >= 1.0 && lpHfHits == 0 && tailRetrigHits == 0 && chCounts.Count == 1 && (prefCh is null || domC == prefCh))
                    break;
            }
        }
        return bestRes;
    }

    private static void PlaceUniformMultiVoiceDrumLayers(
        PercussionMuxContext ctx,
        int[] baseFreeOrder,
        HashSet<int> leadGuardChs)
    {
        const double UniformLayerCommitmentRatio = 0.85;
        int numSidsPerc = Math.Max(1, ctx.NumCh / 3);
        var tierGroups = new Dictionary<(int SrcInst, int SecId), (IReadOnlyList<ExtraVoiceLayerSpec> Layers, List<(int CSrc, int RSrc, PercPlacedMeta Meta)> Hits)>();

        foreach (var kv in ctx.PercPlacedMeta!.OrderBy(x => x.Key.Row).ThenBy(x => x.Key.Ch))
        {
            var (cSrc, rSrc) = kv.Key;
            var pmeta = kv.Value;
            int pInstSrc = ctx.ChRows[cSrc][rSrc].Inst;
            if (pInstSrc < 1 || pInstSrc > ctx.Instruments.Count)
                continue;
            var pDef = ctx.Instruments[pInstSrc - 1];
            bool hasExplicitExtraLayers = pDef.ExtraLayers is { Count: > 0 };
            IReadOnlyList<ExtraVoiceLayerSpec>? drumLayers = hasExplicitExtraLayers
                ? pDef.ExtraLayers
                : (pDef.DrumLayerInstId >= 1 && pDef.DrumLayerInstId <= ctx.Instruments.Count
                    ? [new ExtraVoiceLayerSpec(pDef.DrumLayerInstId, CrossChip: false)]
                    : null);
            if (drumLayers is null || (!hasExplicitExtraLayers && pmeta.Vel < 65))
                continue;

            int pInstGroup = pDef.BakedFromInstId > 0 ? pDef.BakedFromInstId : pInstSrc;
            int secId = ctx.GetSecIdFn?.Invoke(rSrc) ?? 0;
            var gk = (pInstGroup, secId);
            if (!tierGroups.TryGetValue(gk, out var grp))
            {
                grp = (drumLayers, []);
                tierGroups[gk] = grp;
            }
            grp.Hits.Add((cSrc, rSrc, pmeta));
        }

        foreach (var (_, (drumLayers, hits)) in tierGroups.OrderBy(g => g.Key.SecId).ThenBy(g => g.Key.SrcInst))
        {
            if (hits.Count == 0 || drumLayers.Count == 0)
                continue;

            var simBusy = new HashSet<(int Ch, int Row)>();
            var simUsedByRow = new Dictionary<int, HashSet<int>>();
            var simUsedChipsByHit = new Dictionary<(int CSrc, int RSrc), HashSet<int>>();
            var allPlanned = new List<(int LayerId, int CSrc, int RSrc, int CLay, int PDurL, int LNote, int EffVel, bool IsCym)>(hits.Count * drumLayers.Count);
            bool fullTierViable = true;

            for (int li = 0; li < drumLayers.Count; li++)
            {
                var layerSpec = drumLayers[li];
                int layerId = layerSpec.InstId;
                if (layerId < 1 || layerId > ctx.Instruments.Count)
                {
                    fullTierViable = false;
                    break;
                }
                var subDef = ctx.Instruments[layerId - 1];
                bool isPerNoteSub = subDef.IsPerNoteFilter && subDef.FtPtr > 0;
                byte subMode = 0, subRes = 0;
                int subCut = 0x7C;
                bool subSweep = false;
                bool hasSubFt = isPerNoteSub && ctx.Tables is not null
                    && Stage3Fx.TryGetFilterHardwareProps(ctx.Tables, subDef.FtPtr, out subMode, out subCut, out subRes, out subSweep);

                int layerPlannedCount = 0;
                foreach (var (cSrc, rSrc, pmeta) in hits)
                {
                    int ownChip = MusicMath.FloorDiv(cSrc, 3);
                    var hitKey = (cSrc, rSrc);
                    if (!simUsedChipsByHit.TryGetValue(hitKey, out var usedChips))
                    {
                        usedChips = [ownChip];
                        simUsedChipsByHit[hitKey] = usedChips;
                    }

                    bool isCymHit = pmeta.Prog == GmPrograms.PercCymbal;
                    bool isHfLayer = IsHighFreqPercProg(pmeta.Prog);
                    int pDurMax = Math.Max(1, Math.Min(2, pmeta.R1 - rSrc));

                    var chipCandidates = BuildLayerChipCandidates(ctx, ownChip, numSidsPerc, rSrc, pDurMax, layerSpec);
                    var candLayerChs = new List<int>(ctx.NumCh);
                    foreach (int ci in chipCandidates)
                    {
                        if (layerSpec.CrossChip && ci != ownChip && usedChips.Contains(ci))
                            continue;
                        if (hasSubFt && !IsChipFilterCompat(ctx, ci, rSrc, rSrc + pDurMax, subMode, subCut, subRes, subSweep, ctx.PercBusyInst))
                            continue;

                        var (cc0, cc1, cc2) = DualSid.ChipChannels(ci);
                        var chipChs = baseFreeOrder.Where(c => c == cc0 || c == cc1 || c == cc2).ToList();
                        foreach (int c in new[] { cc0, cc1, cc2 })
                        {
                            if (c < ctx.NumCh && !chipChs.Contains(c))
                                chipChs.Add(c);
                        }
                        if (ci == ownChip)
                            chipChs.Remove(cSrc);
                        if (!isPerNoteSub && isHfLayer)
                            chipChs = chipChs.OrderBy(c => IsChLpFiltered(ctx, c, rSrc) ? 1 : 0).ToList();
                        candLayerChs.AddRange(chipChs);
                    }

                    int effLayerVel = ScaleVelByLayerVol(pmeta.Vel, layerSpec.LayerVol);
                    foreach (int cLay in candLayerChs)
                    {
                        if (leadGuardChs.Contains(cLay))
                            continue;
                        if (ctx.UsedPercByRow.TryGetValue(rSrc, out var uSet) && uSet.Contains(cLay))
                            continue;
                        if (simUsedByRow.TryGetValue(rSrc, out var sSet) && sSet.Contains(cLay))
                            continue;
                        if (ctx.PercBusy[cLay][rSrc] || simBusy.Contains((cLay, rSrc)))
                            continue;
                        if (ctx.ChActiveEv[cLay][rSrc] is null && (ctx.ChRows[cLay][rSrc].Note is Gt2Constants.NoteRest or Gt2Constants.NoteKeyOff))
                        {
                            int lNote = MidiParser.MidiPitchToGt(pmeta.Pitch, ctx.InstMaxWtRel.GetValueOrDefault(layerId, 0));
                            int pDurL = pDurMax;
                            if (pDurL == 2 && rSrc + 1 < ctx.TotalRows &&
                                (ctx.ChActiveEv[cLay][rSrc + 1] is not null || ctx.PercBusy[cLay][rSrc + 1] || simBusy.Contains((cLay, rSrc + 1))))
                                pDurL = 1;
                            allPlanned.Add((layerId, cSrc, rSrc, cLay, pDurL, lNote, effLayerVel, isCymHit));
                            layerPlannedCount++;
                            usedChips.Add(MusicMath.FloorDiv(cLay, 3));
                            int endSim = Math.Min(ctx.TotalRows, rSrc + pDurL);
                            for (int kl = rSrc; kl < endSim; kl++)
                                simBusy.Add((cLay, kl));
                            if (!simUsedByRow.TryGetValue(rSrc, out var srSet))
                            {
                                srSet = [];
                                simUsedByRow[rSrc] = srSet;
                            }
                            srSet.Add(cLay);
                            break;
                        }
                    }
                }

                if (layerPlannedCount / (double)hits.Count < UniformLayerCommitmentRatio)
                {
                    fullTierViable = false;
                    break;
                }
            }

            if (!fullTierViable)
                continue;

            foreach (var (layerId, cSrc, rSrc, cLay, pDurL, lNote, effLayerVel, isCymHit) in allPlanned)
            {
                int srcDelayF = ctx.ChRows[cSrc][rSrc].Cmd == Gt2Constants.CmdNoteDelay ? ctx.ChRows[cSrc][rSrc].Data : 0;
                var (finalLayerId, lFxC, lFxD) = ResolvePercInstAndFx(ctx, layerId, effLayerVel, srcDelayF);
                ctx.ChRows[cLay][rSrc].Note = (byte)lNote;
                ctx.ChRows[cLay][rSrc].Inst = (byte)finalLayerId;
                ctx.ChRows[cLay][rSrc].Cmd = lFxC;
                ctx.ChRows[cLay][rSrc].Data = lFxD;
                if (pDurL == 2 && rSrc + 1 < ctx.TotalRows && ctx.ChRows[cLay][rSrc + 1].Note == Gt2Constants.NoteKeyOff)
                    ctx.ChRows[cLay][rSrc + 1].Note = Gt2Constants.NoteRest;
                int ringLenL = pDurL;
                if (srcDelayF > 0 && ringLenL == 1 &&
                    rSrc + 1 < ctx.TotalRows &&
                    ctx.ChActiveEv[cLay][rSrc + 1] is null &&
                    !ctx.PercBusy[cLay][rSrc + 1] &&
                    ctx.ChRows[cLay][rSrc + 1].Note == Gt2Constants.NoteRest)
                {
                    ringLenL = 2;
                }
                int rOffL = rSrc + ringLenL;
                if (rOffL < ctx.TotalRows && ctx.ChActiveEv[cLay][rOffL] is null && ctx.ChRows[cLay][rOffL].Note == Gt2Constants.NoteRest)
                    ctx.ChRows[cLay][rOffL].Note = Gt2Constants.NoteKeyOff;
                int endL = Math.Min(ctx.TotalRows, rSrc + pDurL);
                for (int kl = rSrc; kl < endL; kl++)
                {
                    ctx.PercBusy[cLay][kl] = true;
                    ctx.PercBusyInst[cLay][kl] = layerId;
                    ctx.PercBusyVel[cLay][kl] = effLayerVel;
                    ctx.PercBusyIsCymbal[cLay][kl] = isCymHit;
                }
                if (!ctx.UsedPercByRow.TryGetValue(rSrc, out var setL))
                {
                    setL = [];
                    ctx.UsedPercByRow[rSrc] = setL;
                }
                setL.Add(cLay);
            }
        }
    }

    private static List<int> BuildLayerChipCandidates(
        PercussionMuxContext ctx,
        int ownChip,
        int numSidsPerc,
        int rSrc,
        int pDurMax,
        ExtraVoiceLayerSpec layerSpec)
    {
        var chipCandidates = new List<int>(numSidsPerc);
        if (layerSpec.CrossChip && numSidsPerc >= 2)
        {
            int prefChip = (ownChip + Math.Max(1, layerSpec.TargetChipOffset)) % numSidsPerc;
            if (ctx.IsChipQuietAtSpanFn is null || !ctx.IsChipQuietAtSpanFn(prefChip, rSrc, rSrc + pDurMax))
                chipCandidates.Add(prefChip);
            for (int ci = 0; ci < numSidsPerc; ci++)
            {
                if (ci != prefChip && ci != ownChip && (ctx.IsChipQuietAtSpanFn is null || !ctx.IsChipQuietAtSpanFn(ci, rSrc, rSrc + pDurMax)))
                    chipCandidates.Add(ci);
            }
            chipCandidates.Add(ownChip);
        }
        else
        {
            chipCandidates.Add(ownChip);
        }
        return chipCandidates;
    }

    // 1-SID (3-channel) Percussion Multiplexing + 50 Hz Wavetable Transient Fusion
    private static int MultiplexSingleSidPercussion(PercussionMuxContext ctx)
    {
        var percByR = new Dictionary<int, List<QuantizedEvent>>();
        foreach (var pev in ctx.PercEvents.OrderBy(x => x.R0).ThenBy(PercPrioKey))
        {
            if (pev.R0 >= 0 && pev.R0 < ctx.TotalRows)
            {
                if (!percByR.TryGetValue(pev.R0, out var list))
                {
                    list = [];
                    percByR[pev.R0] = list;
                }
                list.Add(pev);
            }
        }

        int fusedPlacedCount = 0;
        foreach (var kv in percByR.OrderBy(x => x.Key))
        {
            int r = kv.Key;
            var pevs = kv.Value;
            pevs.Sort((a, b) => PercPrioKey(a).CompareTo(PercPrioKey(b)));
            var usedPercCh = new HashSet<int>();
            bool fusedOnRow = false;

            foreach (var pev in pevs)
            {
                var pp = ResolvePercParams(ctx, pev);
                if (!ctx.AllowClassicFallback && (pp.PInst < 1 || pp.PInst > ctx.Instruments.Count))
                    continue;

                if (TryPlaceSingleSidFreeSlot(ctx, pev, pp, r, usedPercCh))
                    continue;

                if (fusedOnRow || !ctx.AllowClassicFallback || pev.Vel <= 52)
                    continue;

                if (TryPlaceSingleSidOnsetFusion(ctx, pev, pp, r, percByR, usedPercCh)
                    || TryPlaceSingleSidSustainedFusion(ctx, pev, pp, r, percByR, usedPercCh))
                {
                    fusedOnRow = true;
                    fusedPlacedCount++;
                }
            }
        }
        return fusedPlacedCount;
    }

    private static bool TryPlaceSingleSidFreeSlot(
        PercussionMuxContext ctx,
        QuantizedEvent pev,
        PercParams pp,
        int r,
        HashSet<int> usedPercCh)
    {
        bool isTimpOrSnare = GmPrograms.Timpani.Contains(pp.Pr) || pp.Pr == 118 || pp.Pr == GmPrograms.PercSnare;
        int[] freeOrder = pev.LockCh is { } lockedC && lockedC >= 0 && lockedC < ctx.NumCh
            ? [lockedC]
            : (isTimpOrSnare ? [2, 1] : [1, 2, 0]);
        const int primaryPercCh = -1;

        foreach (int c in freeOrder)
        {
            if (usedPercCh.Contains(c))
                continue;
            if (ctx.PercBusy[c][r])
            {
                bool isTailRow = ctx.ChRows[c][r].Note is Gt2Constants.NoteRest or Gt2Constants.NoteKeyOff;
                bool canRetrigTail = isTailRow && (
                    (ctx.PercBusyInst[c][r] == pp.PInst && pev.Vel >= ctx.PercBusyVel[c][r]) ||
                    (c == primaryPercCh && pp.IsAccent && pev.Vel >= 60));
                if (!canRetrigTail)
                    continue;
            }
            if (c == 0 && IsLeadGuardBlocked(ctx.ChActiveEv, ctx.ChRows, ctx.TotalRows, c, r))
                continue;

            if (ctx.ChActiveEv[c][r] is null && (ctx.ChRows[c][r].Note is Gt2Constants.NoteRest or Gt2Constants.NoteKeyOff))
            {
                int pDurEff = (pp.PDur == 2 && r + 1 < ctx.TotalRows &&
                               (ctx.ChActiveEv[c][r + 1] is not null || ctx.PercBusy[c][r + 1])) ? 1 : pp.PDur;
                byte? primaryVol = pp.PInst >= 1 && pp.PInst <= ctx.Instruments.Count
                    ? ctx.Instruments[pp.PInst - 1].PrimaryLayerVol
                    : null;
                var (finalInst, pFxC, pFxD) = ResolvePercInstAndFx(
                    ctx, pp.PInst, ScaleVelByLayerVol(pev.Vel, primaryVol), pev.SubRowDelayFrames);
                ctx.ChRows[c][r].Note = (byte)pp.PNote;
                ctx.ChRows[c][r].Inst = (byte)finalInst;
                ctx.ChRows[c][r].Cmd = pFxC;
                ctx.ChRows[c][r].Data = pFxD;
                if (pDurEff == 2 && r + 1 < ctx.TotalRows && ctx.ChRows[c][r + 1].Note == Gt2Constants.NoteKeyOff)
                    ctx.ChRows[c][r + 1].Note = Gt2Constants.NoteRest;
                int ringLenSingle = pDurEff;
                if (pev.SubRowDelayFrames > 0 && ringLenSingle == 1 &&
                    r + 1 < ctx.TotalRows &&
                    ctx.ChActiveEv[c][r + 1] is null &&
                    !ctx.PercBusy[c][r + 1] &&
                    ctx.ChRows[c][r + 1].Note == Gt2Constants.NoteRest)
                {
                    ringLenSingle = 2;
                }
                int rOff = r + ringLenSingle;
                if (rOff < ctx.TotalRows && ctx.ChActiveEv[c][rOff] is null && ctx.ChRows[c][rOff].Note == Gt2Constants.NoteRest)
                    ctx.ChRows[c][rOff].Note = Gt2Constants.NoteKeyOff;
                int endP = Math.Min(ctx.TotalRows, r + pDurEff);
                for (int kp = r; kp < endP; kp++)
                {
                    ctx.PercBusy[c][kp] = true;
                    ctx.PercBusyInst[c][kp] = pp.PInst;
                    ctx.PercBusyVel[c][kp] = pev.Vel;
                }
                if (ctx.PercPlacedMeta is not null)
                    ctx.PercPlacedMeta[(c, r)] = new PercPlacedMeta(pp.Pr, r, endP, pp.EffPPitch, pev.Vel);
                usedPercCh.Add(c);
                return true;
            }
        }
        return false;
    }

    private static int ResolveFusedBassInst(int pr, int curC2Inst)
    {
        if (GmPrograms.Timpani.Contains(pr))
            return (curC2Inst == 35 || curC2Inst == 71) ? 71 : 38;
        if (pr == 118 || pr == GmPrograms.PercSnare)
            return 48;
        if (pr == GmPrograms.PercCymbal)
            return 49;
        return 36;
    }

    private static void ApplyFusedSr(
        PercussionMuxContext ctx,
        QuantizedEvent pev,
        bool isAccentPerc,
        int chIdx,
        int rowIdx,
        int fInst,
        int origInst)
    {
        if ((chIdx != 1 && chIdx != 2) || fInst < 1 || fInst > ctx.Instruments.Count)
            return;
        var insDF = ctx.Instruments[fInst - 1];
        int origBaseS = (origInst > 0 && origInst <= ctx.Instruments.Count) ? ctx.Instruments[origInst - 1].BaseS : insDF.BaseS;
        int stage1S;
        if (ctx.ChRows[chIdx][rowIdx].Cmd == Gt2Constants.CmdSetSr)
        {
            stage1S = (ctx.ChRows[chIdx][rowIdx].Data >> 4) & 0x0F;
        }
        else
        {
            byte evSr = ctx.ChActiveEv[chIdx][rowIdx]?.OrigSr ?? 0;
            stage1S = evSr != 0 ? ((evSr >> 4) & 0x0F) : origBaseS;
        }
        int duckDelta = Math.Max(0, origBaseS - stage1S);

        int lufsSTarget;
        if (origInst > 0 && origInst <= ctx.Instruments.Count)
        {
            byte nByte = ctx.ChRows[chIdx][rowIdx].Note;
            int bPitch = (nByte >= Gt2Constants.NoteMin && nByte <= Gt2Constants.NoteMax) ? (nByte - Gt2Constants.NoteMin + 12) : 48;
            double origLufs = MidiParser.GetInstLufs(origInst, bPitch, profileDict: ctx.SongLufsProfile);
            double fusedLufs = MidiParser.GetInstLufs(fInst, bPitch, profileDict: ctx.SongLufsProfile);
            double deltaDb = Math.Max(0.0, fusedLufs - origLufs - (isAccentPerc ? 2.0 : 0.0));
            lufsSTarget = Math.Max(1, MusicMath.RoundToInt(insDF.BaseS * Math.Pow(10.0, -deltaDb / 20.0)));
        }
        else
        {
            lufsSTarget = insDF.BaseS;
        }

        int sCap = Math.Min(insDF.BaseS, Math.Min(lufsSTarget, Math.Max(1, (origBaseS + (isAccentPerc ? 2 : 0)) - duckDelta)));
        int scS;
        if (pev.Vel >= 85)
        {
            scS = sCap;
        }
        else
        {
            var bEv = ctx.ChActiveEv[chIdx][rowIdx];
            double bDyn = bEv is not null ? bEv.Dyn : 0.70;
            double fDyn = Math.Max(bDyn, pev.Dyn);
            int minSF = insDF.BaseS >= 2 ? Math.Min(4, Math.Max(1, insDF.BaseS / 2)) : 0;
            int rawSc = Math.Max(minSF, Math.Min(insDF.BaseS, (int)(insDF.BaseS * fDyn + 0.5)));
            scS = Math.Min(sCap, rawSc);
        }

        if (scS < insDF.BaseS && (ctx.ChRows[chIdx][rowIdx].Cmd == 0 || ctx.ChRows[chIdx][rowIdx].Cmd == Gt2Constants.CmdSetSr))
        {
            ctx.ChRows[chIdx][rowIdx].Cmd = Gt2Constants.CmdSetSr;
            ctx.ChRows[chIdx][rowIdx].Data = (byte)((scS << 4) | insDF.BaseR);
        }
        else if (scS >= insDF.BaseS && ctx.ChRows[chIdx][rowIdx].Cmd == Gt2Constants.CmdSetSr)
        {
            ctx.ChRows[chIdx][rowIdx].Cmd = 0;
            ctx.ChRows[chIdx][rowIdx].Data = 0;
        }
    }

    private static bool TryPlaceSingleSidOnsetFusion(
        PercussionMuxContext ctx,
        QuantizedEvent pev,
        PercParams pp,
        int r,
        Dictionary<int, List<QuantizedEvent>> percByR,
        HashSet<int> usedPercCh)
    {
        int[] onsetOrder = pp.IsAccent ? [2] : [1, 2];
        foreach (int c in onsetOrder)
        {
            if (usedPercCh.Contains(c))
                continue;
            int[] candRows = (c == 2 && r >= 1 && MusicMath.Mod(r, ctx.BarRows) != 0 && ctx.ChRows[2][r].Note == Gt2Constants.NoteRest && !percByR.ContainsKey(r - 1))
                ? [r, r - 1]
                : [r];
            foreach (int rFuse in candRows)
            {
                if (ctx.PercBusy[c][rFuse])
                    continue;
                if (ctx.ChRows[c][rFuse].Note is < Gt2Constants.NoteMin or > Gt2Constants.NoteMax)
                    continue;

                int curInst = ctx.ChInstAt[c][rFuse] != 0 ? ctx.ChInstAt[c][rFuse] : ctx.ChRows[c][rFuse].Inst;
                if (ctx.ChRows[c][rFuse].Cmd is Gt2Constants.CmdTonePorta or Gt2Constants.CmdVibrato)
                    continue;
                if (c == 1 && (pp.IsAccent || !ctx.IsCh1Pluck(curInst, rFuse)))
                    continue;
                if (c == 1)
                {
                    int ch1Dur = 1;
                    while (rFuse + ch1Dur < ctx.TotalRows && ctx.ChRows[1][rFuse + ch1Dur].Note == Gt2Constants.NoteRest)
                        ch1Dur++;
                    if (ch1Dur <= 2)
                        continue;
                }
                if (c == 2)
                {
                    int bassDur = 1;
                    while (rFuse + bassDur < ctx.TotalRows && ctx.ChRows[2][rFuse + bassDur].Note == Gt2Constants.NoteRest)
                        bassDur++;
                    if (bassDur <= 3 && (!pp.IsAccent || (rFuse - ctx.LastCh2FusedR) < 4))
                        continue;
                }
                if (curInst > 0 && curInst <= ctx.Instruments.Count &&
                    !ctx.Instruments[curInst - 1].IsChord &&
                    curInst is not (36 or 37 or 38 or 48 or 49 or 71))
                {
                    int fIns = c == 2 ? ResolveFusedBassInst(pp.Pr, curInst) : 37;
                    ctx.ChRows[c][rFuse].Inst = (byte)fIns;
                    ApplyFusedSr(ctx, pev, pp.IsAccent, c, rFuse, fIns, curInst);
                    ctx.PercBusy[c][rFuse] = true;
                    if (c == 2)
                        ctx.LastCh2FusedR = rFuse;
                    usedPercCh.Add(c);
                    return true;
                }
            }
        }
        return false;
    }

    private static bool TryPlaceSingleSidSustainedFusion(
        PercussionMuxContext ctx,
        QuantizedEvent pev,
        PercParams pp,
        int r,
        Dictionary<int, List<QuantizedEvent>> percByR,
        HashSet<int> usedPercCh)
    {
        bool isSnare = pp.Pr == 118 || pp.Pr == GmPrograms.PercSnare;
        int[] sustOrder = pp.IsAccent ? [2] : [1, 2];
        foreach (int c in sustOrder)
        {
            if (usedPercCh.Contains(c) || ctx.PercBusy[c][r])
                continue;
            int gapReq = (c == 2 && !isSnare) ? 2 : 4;
            if (ctx.ChRows[c][r].Note != Gt2Constants.NoteRest || ctx.ChPitchAt[c][r] < Gt2Constants.NoteMin || (r - ctx.ChR0At[c][r]) < gapReq)
                continue;

            int r0InsC = ctx.ChInstAt[c][r] != 0 ? ctx.ChInstAt[c][r] : ctx.ChRows[c][ctx.ChR0At[c][r]].Inst;
            if (r0InsC <= 0 || r0InsC > ctx.Instruments.Count ||
                ctx.Instruments[r0InsC - 1].IsChord ||
                r0InsC is (36 or 37 or 38 or 48 or 49 or 71))
                continue;
            if (c == 1 && (pp.IsAccent || !ctx.IsCh1Pluck(r0InsC, r)))
                continue;
            if (c == 2 && r + 1 < ctx.TotalRows && MusicMath.Mod(r + 1, ctx.BarRows) != 0 &&
                ctx.ChRows[2][r + 1].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
            {
                if (pp.IsAccent && !percByR.ContainsKey(r + 1) && !ctx.PercBusy[2][r + 1])
                {
                    int origNextIns = ctx.ChRows[2][r + 1].Inst;
                    if (origNextIns > 0 && origNextIns <= ctx.Instruments.Count &&
                        ctx.ChRows[2][r + 1].Cmd is not (Gt2Constants.CmdTonePorta or Gt2Constants.CmdVibrato) &&
                        !ctx.Instruments[origNextIns - 1].IsChord &&
                        origNextIns is not (36 or 37 or 38 or 48 or 49 or 71))
                    {
                        int fInsNext = ResolveFusedBassInst(pp.Pr, origNextIns);
                        ctx.ChRows[2][r + 1].Inst = (byte)fInsNext;
                        ApplyFusedSr(ctx, pev, pp.IsAccent, 2, r + 1, fInsNext, origNextIns);
                        ctx.PercBusy[2][r + 1] = true;
                        ctx.LastCh2FusedR = r + 1;
                        usedPercCh.Add(2);
                        return true;
                    }
                }
                continue;
            }

            int fInsCur = c == 2 ? ResolveFusedBassInst(pp.Pr, r0InsC) : 37;
            ctx.ChRows[c][r].Note = (byte)ctx.ChPitchAt[c][r];
            ctx.ChRows[c][r].Inst = (byte)fInsCur;
            if (ctx.ChRows[c][r].Cmd is not (0 or Gt2Constants.CmdSetSr))
            {
                ctx.ChRows[c][r].Cmd = 0;
                ctx.ChRows[c][r].Data = 0;
            }
            ApplyFusedSr(ctx, pev, pp.IsAccent, c, r, fInsCur, r0InsC);
            ctx.PercBusy[c][r] = true;
            if (c == 2)
                ctx.LastCh2FusedR = r;
            var curEvR = ctx.ChActiveEv[c][r];
            for (int kr = r; kr < ctx.TotalRows; kr++)
            {
                if (ReferenceEquals(ctx.ChActiveEv[c][kr], curEvR))
                    ctx.ChR0At[c][kr] = r;
                else
                    break;
            }
            usedPercCh.Add(c);
            return true;
        }
        return false;
    }

    public static int FillOpportunisticVoiceSlots(
        IReadOnlyList<QuantizedEvent> droppedMelEvents,
        int totalRows,
        TrackerRow[][] chRows,
        QuantizedEvent?[][] chActiveEv,
        int[][] chPitchAt,
        int[][] chR0At,
        int[][] chInstAt,
        IReadOnlyList<InstrumentDef> instruments,
        IReadOnlyDictionary<int, int> instMaxWtRel,
        Dictionary<int, int?> evAssignedCh,
        HashSet<int> usedInstSet,
        Func<QuantizedEvent, int, int, int, bool, (int InstId, int? TunedInst)> resolveInstFn,
        Func<int, int> getSecIdFn,
        IReadOnlyList<List<QuantizedEvent>> rowActive,
        IReadOnlyDictionary<int, bool> barTuttiMap,
        int barRows,
        bool[][]? chTailRing = null,
        int? maxRamBytes = null,
        ChannelAudibilityMap? audibilityMap = null,
        IReadOnlyDictionary<(int SecId, string ProgKey), int>? chipAffinityMap = null)
    {
        if (maxRamBytes is not null || droppedMelEvents.Count == 0 || totalRows <= 0)
            return 0;

        var byTrkProg = new Dictionary<(int Trk, int Prog), List<QuantizedEvent>>();
        foreach (var ev in droppedMelEvents)
        {
            if (ev.IsDrum || GmPrograms.AllPercProgs.Contains(ev.Prog))
                continue;
            if (ev.Dyn < 0.55 || ev.R1 <= ev.R0)
                continue;
            var keyTp = (ev.Trk, ev.Prog);
            if (!byTrkProg.TryGetValue(keyTp, out var list))
            {
                list = [];
                byTrkProg[keyTp] = list;
            }
            list.Add(ev);
        }

        var candidateMotifs = new List<List<QuantizedEvent>>();
        foreach (var trkEvs in byTrkProg.Values)
        {
            trkEvs.Sort((a, b) =>
            {
                int c = a.R0.CompareTo(b.R0);
                if (c != 0) return c;
                c = b.Prio.CompareTo(a.Prio);
                if (c != 0) return c;
                c = b.Dyn.CompareTo(a.Dyn);
                return c != 0 ? c : b.Pitch.CompareTo(a.Pitch);
            });

            var curMotif = new List<QuantizedEvent>();
            int curEndR = -999;
            foreach (var ev in trkEvs)
            {
                int r0E = ev.R0;
                int r1E = Math.Min(totalRows, ev.R1);
                if (r0E < 0 || r0E >= totalRows || r1E <= r0E)
                    continue;
                if (curMotif.Count == 0)
                {
                    curMotif = [ev];
                    curEndR = r1E;
                }
                else if (r0E < curEndR)
                {
                    continue;
                }
                else if (r0E - curEndR <= 4)
                {
                    curMotif.Add(ev);
                    curEndR = r1E;
                }
                else
                {
                    candidateMotifs.Add(curMotif);
                    curMotif = [ev];
                    curEndR = r1E;
                }
            }
            if (curMotif.Count > 0)
                candidateMotifs.Add(curMotif);
        }

        var qualifiedMotifs = new List<List<QuantizedEvent>>();
        foreach (var m in candidateMotifs)
        {
            if (m.Count >= 2)
            {
                qualifiedMotifs.Add(m);
            }
            else
            {
                var e0 = m[0];
                int dur0 = Math.Min(totalRows, e0.R1) - e0.R0;
                if (e0.Dyn >= 0.78 && dur0 >= 2)
                    qualifiedMotifs.Add(m);
            }
        }

        if (qualifiedMotifs.Count == 0)
            return 0;

        qualifiedMotifs = qualifiedMotifs
            .OrderByDescending(m => m.Count >= 2 ? 1 : 0)
            .ThenByDescending(m => m.Sum(e => Math.Min(totalRows, e.R1) - e.R0))
            .ThenByDescending(m => m.Max(e => e.Dyn))
            .ThenBy(m => m[0].R0)
            .ToList();

        int numCh = chRows.Length;
        var usedInstsNow = new HashSet<int>();
        var progToUsedInst = new Dictionary<int, int>();

        for (int c = 0; c < numCh; c++)
        {
            for (int r = 0; r < totalRows; r++)
            {
                int insId = chRows[c][r].Inst;
                if (insId > 0)
                    usedInstsNow.Add(insId);
                var evAt = chActiveEv[c][r];
                if (insId > 0 && evAt is not null &&
                    !evAt.IsDrum &&
                    !evAt.IsReverbEcho &&
                    insId <= instruments.Count &&
                    !instruments[insId - 1].IsChord &&
                    !instruments[insId - 1].IsPercussion)
                {
                    progToUsedInst.TryAdd(evAt.Prog, insId);
                }
            }
        }

        bool IsWindowFree(int candC, int mR0, int mR1)
        {
            int wStart = Math.Max(0, mR0 - 1);
            int wEnd = Math.Min(totalRows, mR1 + 2);
            for (int k = wStart; k < wEnd; k++)
            {
                if (chActiveEv[candC][k] is not null)
                    return false;
                if (chTailRing is not null && chTailRing[candC][k])
                {
                    if (audibilityMap is null || !audibilityMap.IsMasked(candC, k))
                        return false;
                }
                var rowK = chRows[candC][k];
                if (rowK.Inst != 0 || rowK.Cmd != 0)
                    return false;
                if (k == mR0 - 1 || k == mR1 + 1)
                {
                    if (rowK.Note >= 0x60 && rowK.Note <= 0xBC)
                        return false;
                }
                else
                {
                    if (rowK.Note != 0xBD)
                        return false;
                }
            }
            return true;
        }

        bool MotifFitsMusically(int candC, List<QuantizedEvent> m)
        {
            foreach (var ev in m)
            {
                if (ev.LockCh is not null && ev.PrefCh is { } pc && pc >= 0 && pc < numCh && pc != candC)
                    return false;
                int r0E = ev.R0;
                for (int oc = 0; oc < numCh; oc++)
                {
                    if (oc == candC)
                        continue;
                    var evOc = chActiveEv[oc][r0E];
                    if (evOc is not null && !evOc.IsDrum && evOc.Pitch == ev.Pitch)
                        return false;
                }
                if (candC == 1 && ev.Pitch < 48 &&
                    chActiveEv[2][r0E] is { } ev2 && !ev2.IsDrum && ev.Pitch < ev2.Pitch)
                    return false;
            }
            return true;
        }

        int filledNotes = 0;
        int[] oppCandChs = numCh >= 9 ? [6, 7, 8, 3, 4, 5, 1, 2]
            : (numCh >= 6 ? [3, 4, 5, 1, 2] : [1, 2]);

        foreach (var m in qualifiedMotifs)
        {
            int mR0 = m[0].R0;
            int mR1 = Math.Min(totalRows, m.Max(e => e.R1));
            if (mR1 <= mR0)
                continue;

            int? chosenCh = null;
            List<int>? chosenInsts = null;
            int[] motifCands = oppCandChs;

            if (chipAffinityMap is not null && numCh >= 6)
            {
                string progsKey = SidFont.SidFontPostOptimizer.BuildProgKey(m[0]);
                if (chipAffinityMap.TryGetValue((getSecIdFn(mR0), progsKey), out int mAff))
                {
                    var (c0, c1, c2) = DualSid.ChipChannels(mAff);
                    int[] chipChs = [c0, c1, c2];
                    int[] filtered = oppCandChs.Where(c => chipChs.Contains(c)).ToArray();
                    motifCands = filtered.Length > 0 ? filtered : chipChs;
                }
            }

            foreach (int candC in motifCands)
            {
                if (!IsWindowFree(candC, mR0, mR1))
                    continue;
                if (!MotifFitsMusically(candC, m))
                    continue;

                var resolvedInsts = new List<int>(m.Count);
                var newInstsNeeded = new HashSet<int>();
                bool budgetOk = true;
                foreach (var ev in m)
                {
                    int r0E = ev.R0;
                    var actsR = r0E < rowActive.Count ? rowActive[r0E] : [];
                    int flCnt = actsR.Count(e => e.Progs.Overlaps(GmPrograms.Flutes));
                    bool isTutti = barTuttiMap.GetValueOrDefault(MusicMath.FloorDiv(r0E, barRows), false);
                    var (instId, _) = resolveInstFn(ev, candC, getSecIdFn(r0E), flCnt, isTutti);
                    if (instId < 1 || instId > instruments.Count)
                    {
                        budgetOk = false;
                        break;
                    }
                    if (!usedInstsNow.Contains(instId) && !newInstsNeeded.Contains(instId))
                    {
                        if (usedInstsNow.Count + newInstsNeeded.Count >= 58)
                        {
                            if (progToUsedInst.TryGetValue(ev.Prog, out int fbId) && usedInstsNow.Contains(fbId))
                                instId = fbId;
                            else
                            {
                                budgetOk = false;
                                break;
                            }
                        }
                        else
                        {
                            newInstsNeeded.Add(instId);
                        }
                    }
                    resolvedInsts.Add(instId);
                }

                if (budgetOk)
                {
                    chosenCh = candC;
                    chosenInsts = resolvedInsts;
                    break;
                }
            }

            if (chosenCh is not { } chChosen || chosenInsts is null)
                continue;

            for (int idxM = 0; idxM < m.Count; idxM++)
            {
                var ev = m[idxM];
                int instId = chosenInsts[idxM];
                int r0E = ev.R0;
                int r1E = Math.Min(totalRows, ev.R1);
                int gtN = MidiParser.MidiPitchToGt(ev.Pitch, instMaxWtRel.GetValueOrDefault(instId, 0));
                chRows[chChosen][r0E].Note = (byte)gtN;
                chRows[chChosen][r0E].Inst = (byte)instId;
                var insDef = instruments[instId - 1];
                int minSFloor = insDef.BaseS >= 2 ? 1 : 0;
                int scaledS = Math.Max(minSFloor, Math.Min(insDef.BaseS, (int)(insDef.BaseS * ev.Dyn + 0.5)));
                if (scaledS < insDef.BaseS && chRows[chChosen][r0E].Cmd == 0)
                {
                    chRows[chChosen][r0E].Cmd = 0x06;
                    chRows[chChosen][r0E].Data = (byte)((scaledS << 4) | insDef.BaseR);
                }
                ev.OrigInst = instId;
                for (int rk = r0E; rk < r1E; rk++)
                {
                    chActiveEv[chChosen][rk] = ev;
                    chPitchAt[chChosen][rk] = gtN;
                    chR0At[chChosen][rk] = r0E;
                    chInstAt[chChosen][rk] = instId;
                }
                int? nextR0 = idxM + 1 < m.Count ? m[idxM + 1].R0 : null;
                if (r1E < totalRows && (nextR0 is null || r1E < nextR0.Value))
                    chRows[chChosen][r1E].Note = 0xBE;
                evAssignedCh[ev.Id] = chChosen;
                usedInstsNow.Add(instId);
                usedInstSet.Add(instId);
                progToUsedInst.TryAdd(ev.Prog, instId);
                filledNotes++;
            }
        }

        return filledNotes;
    }
}
