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

        static int PercPrioKey(QuantizedEvent pEv)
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

        var percByR = new Dictionary<int, List<QuantizedEvent>>();
        foreach (var pev in percEvents.OrderBy(x => x.R0).ThenBy(PercPrioKey))
        {
            if (pev.R0 >= 0 && pev.R0 < totalRows)
            {
                if (!percByR.TryGetValue(pev.R0, out var list))
                {
                    list = [];
                    percByR[pev.R0] = list;
                }
                list.Add(pev);
            }
        }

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

        bool IsCh1Pluck(int instId, int rowIdx) =>
            (instId >= 1 && instId <= instruments.Count
                && !instruments[instId - 1].IsAutotunedMelodic
                && !instruments[instId - 1].IsAutotunedPerc
                && string.IsNullOrEmpty(instruments[instId - 1].SidFontEntryId)
                && PluckFuseInsts.Contains(instId)) ||
            (!sustainedMelInsts.Contains(instId) &&
             chActiveEv[1][rowIdx] is { } active1 &&
             SidTables.GetInstrumentFamily(active1.Progs) == InstrumentFamily.Pluck);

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
        int lastCh2FusedR = -999;

        (int Pr, int PInst, int EffPPitch, int PNote, int PDur, bool IsAccent) ResolvePercParams(QuantizedEvent pev)
        {
            int pr = pev.Prog;
            bool isTimp = GmPrograms.Timpani.Contains(pr);
            bool isSnare = pr == 118 || pr == GmPrograms.PercSnare;
            bool isCymbal = pr == GmPrograms.PercCymbal;
            bool isBell = GmPrograms.HighBells.Contains(pr);
            bool isWood = GmPrograms.Woodblock.Contains(pr);
            bool isShaker = GmPrograms.Shaker.Contains(pr);
            bool isAccent = isTimp || isSnare || isCymbal || isBell;

            int pInst = allowClassicFallback
                ? (isTimp ? 23
                    : isSnare ? 46
                    : isCymbal ? 47
                    : isBell ? 54
                    : isWood ? 55
                    : isShaker ? 64
                    : 28)
                : 0;

            if (percInstMap is not null && pev.RawDrumNote is { } gmDn &&
                percInstMap.TryGetValue(SidFont.SidFontEntry.PackPercKey(gmDn, pev.DrumKit), out int mappedInst))
            {
                if (allowClassicFallback || (mappedInst >= 1 && mappedInst <= instruments.Count))
                    pInst = mappedInst;
            }
            if (pev.ForcedInst is { } forcedId && forcedId >= 1 && forcedId <= instruments.Count)
                pInst = forcedId;

            int effPPitch = (isTimp && pev.Pitch > 72) ? (36 + MusicMath.Mod(pev.Pitch, 12)) : pev.Pitch;
            if (isBell && effPPitch > 71)
                effPPitch = 71;
            else if (isWood && effPPitch > 59)
                effPPitch = 59;

            int maxWt = instMaxWtRel.GetValueOrDefault(pInst, 0);
            int pNote = MidiParser.MidiPitchToGt(effPPitch, maxWt);
            int pDur = (isTimp || isSnare || isCymbal || isBell) ? 2 : 1;
            return (pr, pInst, effPPitch, pNote, pDur, isAccent);
        }

        (byte Cmd, byte Data) PercVelFx(int pInstId, int pevVel)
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
                    return (0x06, newSr);
            }
            if (dN >= 2)
            {
                int dDrop = velNorm < 0.45 ? 2 : (velNorm < 0.78 ? 1 : 0);
                int newD = Math.Max(0, dN - dDrop);
                if (newD != dN)
                    return (0x05, (byte)((aN << 4) | newD));
            }
            return (0, 0);
        }

        static int ScaleVelByLayerVol(int vel, byte? layerVol) =>
            layerVol is >= 1 and < 15
                ? Math.Clamp((int)Math.Round(vel * (layerVol.Value / 15.0)), 1, 127)
                : vel;

        // Multi-SID Bar-Coherent Percussion ("Beat Preserver")
        if (numCh >= 6)
        {
            int effBarRows = Math.Max(4, barRows > 0 ? barRows : 16);
            int[] baseFreeOrder = numCh >= 9
                ? [8, 7, 6, 5, 4, 2, 1, 3, 0]
                : [5, 4, 3, 2, 1, 0];
            int primaryPercCh = numCh >= 9 ? 8 : 5;
            int primaryPercChip = primaryPercCh / 3;
            HashSet<int> leadGuardChs = numCh >= 9 ? [0, 3, 6] : [0, 3];

            var usedPercByRow = new Dictionary<int, HashSet<int>>();
            var ftLP = tables?.FtL;
            var ftRP = tables?.FtR;
            var secLpMaskCache = new Dictionary<(int Chip, int SecId), int>();

            bool IsChLpFiltered(int cIdx, int rIdx)
            {
                if (secFtMapByChip is null || ftLP is null || ftRP is null || ftLP.Count == 0 || getSecIdFn is null)
                    return false;
                int chipI = MusicMath.FloorDiv(cIdx, 3);
                int sId = getSecIdFn(rIdx);
                var ck = (chipI, sId);
                if (!secLpMaskCache.TryGetValue(ck, out int maskLp))
                {
                    int fp = 0;
                    if (secFtMapByChip.TryGetValue(chipI, out var cMap))
                        cMap.TryGetValue(sId, out fp);
                    if (fp >= 1 && fp <= ftLP.Count && ftLP[fp - 1] >= 0x80 && ftLP[fp - 1] != 0xFF)
                    {
                        int fMode = ftLP[fp - 1] & 0xF0;
                        maskLp = (fMode == 0x90 || fMode == 0xB0) ? (ftRP[fp - 1] & 0x07) : 0;
                    }
                    else
                    {
                        maskLp = 0;
                    }
                    secLpMaskCache[ck] = maskLp;
                }
                return (maskLp & (1 << MusicMath.Mod(cIdx, 3))) != 0;
            }

            var cymbalRows = new HashSet<int>();
            foreach (var pev in percEvents)
            {
                if (pev.Prog == GmPrograms.PercCymbal && pev.R0 >= 0 && pev.R0 < totalRows)
                    cymbalRows.Add(pev.R0);
            }
            var cymbalPlacedRows = new HashSet<int>();

            bool CanPlaceMulti(
                int c, int r, int pInst, int pevVel, bool isAccent, bool isShortNonAccent,
                bool[][] busyMap, int[][] busyInstMap, int[][] busyVelMap, bool[][] busyCymbalMap,
                Dictionary<int, HashSet<int>> usedRowMap,
                Dictionary<(int C, int R), int>? simNotes)
            {
                if (usedRowMap.TryGetValue(r, out var usedSet) && usedSet.Contains(c))
                    return false;
                if (isChipQuietAtSpanFn is not null && isChipQuietAtSpanFn(c / 3, r, r + 1))
                    return false;

                byte GetRow0(int chIdx, int rowIdx) =>
                    simNotes is not null && simNotes.TryGetValue((chIdx, rowIdx), out int sn)
                        ? (byte)sn
                        : chRows[chIdx][rowIdx].Note;

                if (busyMap[c][r])
                {
                    byte row0B = GetRow0(c, r);
                    bool isTailRow = row0B == 0xBD || row0B == 0xBE;
                    bool canRetrigTail = isTailRow && (
                        (busyInstMap[c][r] == pInst && pevVel >= busyVelMap[c][r]) ||
                        (c == primaryPercCh && isAccent && pevVel >= 60) ||
                        (isShortNonAccent && !busyCymbalMap[c][r]));
                    if (!canRetrigTail)
                        return false;
                }
                if (leadGuardChs.Contains(c))
                {
                    int wStart = Math.Max(0, r - 4);
                    int wEnd = Math.Min(totalRows, r + 4);
                    for (int kc = wStart; kc < wEnd; kc++)
                    {
                        if (chActiveEv[c][kc] is not null || (chRows[c][kc].Note >= 0x60 && chRows[c][kc].Note <= 0xBC))
                            return false;
                    }
                }
                byte row0 = GetRow0(c, r);
                return chActiveEv[c][r] is null && (row0 == 0xBD || row0 == 0xBE);
            }

            void CommitHitMulti(int c, int r, int pr, int pInst, int effPPitch, int pNote, int pDur, int pevVel)
            {
                int pDurEff = (pDur == 2 && r + 1 < totalRows &&
                               (chActiveEv[c][r + 1] is not null || percBusy[c][r + 1])) ? 1 : pDur;
                byte? primaryVol = (pInst >= 1 && pInst <= instruments.Count)
                    ? instruments[pInst - 1].PrimaryLayerVol
                    : null;
                var (pFxC, pFxD) = PercVelFx(pInst, ScaleVelByLayerVol(pevVel, primaryVol));
                chRows[c][r].Note = (byte)pNote;
                chRows[c][r].Inst = (byte)pInst;
                chRows[c][r].Cmd = pFxC;
                chRows[c][r].Data = pFxD;
                if (pDurEff == 2 && r + 1 < totalRows && chRows[c][r + 1].Note == 0xBE)
                    chRows[c][r + 1].Note = 0xBD;

                bool isRingPerc = pDur == 2 && (
                    pr == GmPrograms.PercCymbal ||
                    GmPrograms.HighBells.Contains(pr) ||
                    GmPrograms.Timpani.Contains(pr) ||
                    (pInst >= 1 && pInst <= instruments.Count && (instruments[pInst - 1].Ad & 0x0F) >= 8));

                int ringLen = pDurEff;
                if (isRingPerc)
                {
                    int maxRing = Math.Min(totalRows, r + 8);
                    while (r + ringLen < maxRing &&
                           chActiveEv[c][r + ringLen] is null &&
                           !percBusy[c][r + ringLen] &&
                           chRows[c][r + ringLen].Note == 0xBD)
                    {
                        ringLen++;
                    }
                }
                int rOff = r + ringLen;
                if (rOff < totalRows && chActiveEv[c][rOff] is null && chRows[c][rOff].Note == 0xBD)
                    chRows[c][rOff].Note = 0xBE;

                int endP = Math.Min(totalRows, r + pDurEff);
                bool isCymHit = pr == GmPrograms.PercCymbal;
                if (isCymHit)
                    cymbalPlacedRows.Add(r);
                for (int kp = r; kp < endP; kp++)
                {
                    percBusy[c][kp] = true;
                    percBusyInst[c][kp] = pInst;
                    percBusyVel[c][kp] = pevVel;
                    percBusyIsCymbal[c][kp] = isCymHit;
                }
                if (percPlacedMeta is not null)
                    percPlacedMeta[(c, r)] = new PercPlacedMeta(pr, r, endP, effPPitch, pevVel);
                if (!usedPercByRow.TryGetValue(r, out var set))
                {
                    set = [];
                    usedPercByRow[r] = set;
                }
                set.Add(c);
            }

            bool IsChipFilterCompat(int chipI, int rStart, int rEnd, byte subMode, int subCutoff, byte subRes, bool subSweep, int[][] busyInstMap)
            {
                int hiR = Math.Min(totalRows, Math.Max(rStart + 1, rEnd));
                bool chipIs6581 = chipModels is not null && chipI < chipModels.Count
                    && string.Equals(chipModels[chipI], "6581", StringComparison.Ordinal);
                if (tables is not null && secFtMapByChip is not null && getSecIdFn is not null && secFtMapByChip.TryGetValue(chipI, out var cMap))
                {
                    int lastSecId = int.MinValue;
                    for (int rr = rStart; rr < hiR; rr++)
                    {
                        int sId = getSecIdFn(rr);
                        if (sId == lastSecId)
                            continue;
                        lastSecId = sId;
                        if (cMap.TryGetValue(sId, out int secFp) && secFp > 0
                            && Stage3Fx.TryGetFilterHardwareProps(tables, secFp, out byte cMode, out int cCut, out byte cRes, out bool cSweep)
                            && !FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
                                cMode, cCut, cRes, cSweep,
                                subMode, subCutoff, subRes, subSweep,
                                maxCutoffOctaves: 0.35, maxResDelta: 3, is6581: chipIs6581))
                        {
                            return false;
                        }
                    }
                }

                if (tables is null)
                    return true;

                var (cc0, cc1, cc2) = DualSid.ChipChannels(chipI);
                int maxPossibleRelRows = secPerRow > 1e-4
                    ? (int)Math.Ceiling(Stage3Fx.SidRelSecTable[15] / secPerRow)
                    : 0;

                foreach (int c in new[] { cc0, cc1, cc2 })
                {
                    if (c < 0 || c >= numCh)
                        continue;

                    bool sawActiveAtStart = false;
                    for (int rr = rStart; rr < hiR; rr++)
                    {
                        int mInstId = 0;
                        var ev = chActiveEv[c][rr];
                        if (ev is not null && !ev.IsDrum)
                        {
                            int r0Ev = Math.Clamp(ev.R0, 0, totalRows - 1);
                            mInstId = chRows[c][r0Ev].Inst;
                            if (rr == rStart) sawActiveAtStart = true;
                        }
                        else if (chRows[c][rr].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                        {
                            mInstId = chRows[c][rr].Inst;
                            if (rr == rStart) sawActiveAtStart = true;
                        }
                        else if (busyInstMap[c][rr] > 0)
                        {
                            mInstId = busyInstMap[c][rr];
                            if (rr == rStart) sawActiveAtStart = true;
                        }
                        if (mInstId < 1 || mInstId > instruments.Count)
                            continue;
                        var mDef = instruments[mInstId - 1];
                        if (!mDef.IsPerNoteFilter || mDef.FtPtr <= 0)
                            continue;
                        if (Stage3Fx.TryGetFilterHardwareProps(tables, mDef.FtPtr, out byte mMode, out int mCut, out byte mRes, out bool mSweep)
                            && !FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
                                mMode, mCut, mRes, mSweep,
                                subMode, subCutoff, subRes, subSweep,
                                maxCutoffOctaves: 0.35, maxResDelta: 3, is6581: chipIs6581))
                        {
                            return false;
                        }
                    }

                    // Also guard against overwriting an incompatible per-note filter whose previous
                    // melodic or percussion voice is still audibly ringing in its hardware release tail.
                    if (!sawActiveAtStart && maxPossibleRelRows > 0 && rStart > 0)
                    {
                        int minLookback = Math.Max(0, rStart - maxPossibleRelRows);
                        for (int rr = rStart - 1; rr >= minLookback; rr--)
                        {
                            int mInstId = 0;
                            var evPrev = chActiveEv[c][rr];
                            if (evPrev is not null && !evPrev.IsDrum)
                            {
                                int r0Ev = Math.Clamp(evPrev.R0, 0, totalRows - 1);
                                mInstId = chRows[c][r0Ev].Inst;
                            }
                            else if (chRows[c][rr].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                            {
                                mInstId = chRows[c][rr].Inst;
                            }
                            else if (busyInstMap[c][rr] > 0)
                            {
                                mInstId = busyInstMap[c][rr];
                            }
                            if (mInstId < 1 || mInstId > instruments.Count)
                            {
                                if (chRows[c][rr].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                                    break;
                                continue;
                            }
                            var mDef = instruments[mInstId - 1];
                            int relRows = (int)Math.Ceiling(Stage3Fx.SidRelSecTable[Math.Clamp(mDef.BaseR, 0, 15)] / secPerRow);
                            if (rr + relRows > rStart && mDef.IsPerNoteFilter && mDef.FtPtr > 0
                                && Stage3Fx.TryGetFilterHardwareProps(tables, mDef.FtPtr, out byte mMode, out int mCut, out byte mRes, out bool mSweep)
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

            (int ChosenC, bool UsedTailRetrig) PickPercussionChannel(
                int[] effOrd,
                int r,
                int pInst,
                int pevVel,
                bool isAccent,
                bool isPerNoteDrum,
                bool isShortNonAccent,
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
                if (isPerNoteDrum && tables is not null && pInst >= 1 && pInst <= instruments.Count)
                {
                    var dDef = instruments[pInst - 1];
                    hasDrumFt = dDef.FtPtr > 0
                        && Stage3Fx.TryGetFilterHardwareProps(tables, dDef.FtPtr, out dMode, out dCut, out dRes, out dSweep);
                }

                bool IsDrumChCompat(int c)
                {
                    int ci = MusicMath.FloorDiv(c, 3);
                    return ci == primaryPercChip || !hasDrumFt || IsChipFilterCompat(ci, r, r + 2, dMode, dCut, dRes, dSweep, busyInst);
                }

                if (isPerNoteDrum)
                {
                    // For filtered per-note drums (including hats, shakers, and cymbals), keep writes on the
                    // primary percussion chip (idle first, then non-cymbal tail retrigger) before spilling a
                    // shared-filter write onto a melodic chip.
                    foreach (int c in effOrd)
                    {
                        if (c / 3 == primaryPercChip && !busy[c][r] &&
                            CanPlaceMulti(c, r, pInst, pevVel, isAccent, isShortNonAccent, busy, busyInst, busyVel, busyCymbal, usedByRow, notes))
                            return (c, false);
                    }
                    foreach (int c in effOrd)
                    {
                        if (c / 3 == primaryPercChip && busy[c][r] &&
                            CanPlaceMulti(c, r, pInst, pevVel, isAccent, isShortNonAccent, busy, busyInst, busyVel, busyCymbal, usedByRow, notes))
                            return (c, true);
                    }
                }
                // Pass 1: strictly prefer truly idle, filter-compatible channels.
                foreach (int c in effOrd)
                {
                    if (!busy[c][r] && IsDrumChCompat(c) &&
                        CanPlaceMulti(c, r, pInst, pevVel, isAccent, isShortNonAccent, busy, busyInst, busyVel, busyCymbal, usedByRow, notes))
                        return (c, false);
                }
                // Pass 2: allow eligible tail retriggers on filter-compatible channels.
                foreach (int c in effOrd)
                {
                    if (busy[c][r] && IsDrumChCompat(c) &&
                        CanPlaceMulti(c, r, pInst, pevVel, isAccent, isShortNonAccent, busy, busyInst, busyVel, busyCymbal, usedByRow, notes))
                        return (c, true);
                }
                // Pass 3: last-resort spillover only if no filter-compatible chip is available.
                if (hasDrumFt)
                {
                    foreach (int c in effOrd)
                    {
                        if (!busy[c][r] &&
                            CanPlaceMulti(c, r, pInst, pevVel, isAccent, isShortNonAccent, busy, busyInst, busyVel, busyCymbal, usedByRow, notes))
                            return (c, false);
                    }
                    foreach (int c in effOrd)
                    {
                        if (busy[c][r] &&
                            CanPlaceMulti(c, r, pInst, pevVel, isAccent, isShortNonAccent, busy, busyInst, busyVel, busyCymbal, usedByRow, notes))
                            return (c, true);
                    }
                }
                return (-1, false);
            }

            (double Ratio, List<(int C, int R, int Pr, int PInst, int EffPPitch, int PNote, int PDur, int PevVel)> Plan, int? DomC) SimulateBarHits(
                int bIdx, List<QuantizedEvent> sEvs, int? prefCh)
            {
                int bR0 = bIdx * effBarRows;
                int bR1 = Math.Min(totalRows, bR0 + effBarRows + 2);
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
                (double Ratio, List<(int C, int R, int Pr, int PInst, int EffPPitch, int PNote, int PDur, int PevVel)> Plan, int? DomC) bestRes =
                    (0.0, [], prefCh);

                foreach (int[] trialOrd in orderTrials)
                {
                    var simBusy = new bool[numCh][];
                    var simInst = new int[numCh][];
                    var simVel = new int[numCh][];
                    var simCymbal = new bool[numCh][];
                    for (int ci = 0; ci < numCh; ci++)
                    {
                        simBusy[ci] = (bool[])percBusy[ci].Clone();
                        simInst[ci] = (int[])percBusyInst[ci].Clone();
                        simVel[ci] = (int[])percBusyVel[ci].Clone();
                        simCymbal[ci] = (bool[])percBusyIsCymbal[ci].Clone();
                    }
                    var simUsed = new Dictionary<int, HashSet<int>>();
                    foreach (var kv in usedPercByRow)
                    {
                        if (kv.Key >= bR0 && kv.Key < bR1)
                            simUsed[kv.Key] = [.. kv.Value];
                    }
                    var simNotes = new Dictionary<(int C, int R), int>();
                    var plan = new List<(int, int, int, int, int, int, int, int)>(sEvs.Count);
                    var chCounts = new Dictionary<int, int>();
                    int lpHfHits = 0;
                    int tailRetrigHits = 0;
                    int coveredByCymbal = 0;

                    foreach (var pev in sEvs)
                    {
                        int r = pev.R0;
                        var (pr, pInst, effPPitch, pNote, pDur, isAccent) = ResolvePercParams(pev);
                        if (!allowClassicFallback && (pInst < 1 || pInst > instruments.Count))
                            continue;
                        int pevVel = pev.Vel;
                        bool isShortNonAccent = !isAccent && pDur == 1;
                        bool isHf = pr == GmPrograms.PercCymbal || pr == GmPrograms.PercSnare ||
                                    GmPrograms.HighBells.Contains(pr) || GmPrograms.Shaker.Contains(pr);
                        bool isPerNoteDrum = pInst >= 1 && pInst <= instruments.Count &&
                                             instruments[pInst - 1].IsPerNoteFilter &&
                                             instruments[pInst - 1].FtPtr > 0;
                        int[] effOrd = pev.LockCh is { } lockedC && lockedC >= 0 && lockedC < numCh
                            ? [lockedC]
                            : (!isPerNoteDrum && isHf
                                ? trialOrd.OrderBy(ck => IsChLpFiltered(ck, r) ? 1 : 0).ToArray()
                                : trialOrd);
                        var (chosenC, usedTailRetrig) = PickPercussionChannel(
                            effOrd, r, pInst, pevVel, isAccent, isPerNoteDrum, isShortNonAccent,
                            simBusy, simInst, simVel, simCymbal, simUsed, simNotes);
                        if (chosenC >= 0)
                        {
                            int c = chosenC;
                            int pDurEff = (pDur == 2 && r + 1 < totalRows &&
                                           (chActiveEv[c][r + 1] is not null || simBusy[c][r + 1])) ? 1 : pDur;
                            simNotes[(c, r)] = pNote;
                            bool isCymHit = pr == GmPrograms.PercCymbal;
                            int endP = Math.Min(totalRows, r + pDurEff);
                            for (int kp = r; kp < endP; kp++)
                            {
                                simBusy[c][kp] = true;
                                simInst[c][kp] = pInst;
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
                            if (!isPerNoteDrum && isHf && IsChLpFiltered(c, r))
                                lpHfHits++;
                            if (usedTailRetrig)
                                tailRetrigHits++;
                            plan.Add((c, r, pr, pInst, effPPitch, pNote, pDur, pevVel));
                        }
                        else if (pr == GmPrograms.PercShaker && cymbalPlacedRows.Contains(r))
                        {
                            // Physically masked by a Crash/Splash/Open-Hat cymbal actually placed on this exact row.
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
                        bestRes = (ratio, plan, domC);
                        if (ratio >= 1.0 && lpHfHits == 0 && tailRetrigHits == 0 && chCounts.Count == 1 && (prefCh is null || domC == prefCh))
                            break;
                    }
                }
                return bestRes;
            }

            var streamBars = new Dictionary<(int Kind, int Val, int LockCh, int ForcedInst), Dictionary<int, List<QuantizedEvent>>>();
            var streamMinPrio = new Dictionary<(int Kind, int Val, int LockCh, int ForcedInst), int>();
            var streamTotalHits = new Dictionary<(int Kind, int Val, int LockCh, int ForcedInst), int>();

            foreach (var pev in percEvents)
            {
                int r = pev.R0;
                if (r >= 0 && r < totalRows)
                {
                    int bIdx = MusicMath.FloorDiv(r, effBarRows);
                    var sKey = pev.RawDrumNote is { } dn
                        ? (0, dn, pev.LockCh ?? -1, pev.ForcedInst ?? -1)
                        : (1, pev.Prog, pev.LockCh ?? -1, pev.ForcedInst ?? -1);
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
            }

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
                    barsDict[bI].Sort((a, b) =>
                    {
                        int c = a.R0.CompareTo(b.R0);
                        return c != 0 ? c : b.Vel.CompareTo(a.Vel);
                    });

                if (streamMinPrio[sKey] <= 1)
                {
                    foreach (int bI in sortedB)
                    {
                        foreach (var pev in barsDict[bI])
                        {
                            int r = pev.R0;
                            var (pr, pInst, effPPitch, pNote, pDur, isAccent) = ResolvePercParams(pev);
                            if (!allowClassicFallback && (pInst < 1 || pInst > instruments.Count))
                                continue;
                            int pevVel = pev.Vel;
                            int[] coreOrd;
                            if (pev.LockCh is { } lockedC && lockedC >= 0 && lockedC < numCh)
                                coreOrd = [lockedC];
                            else if (GmPrograms.Timpani.Contains(pr) && cymbalRows.Contains(r))
                                coreOrd = [.. baseFreeOrder.Where(c => c != primaryPercCh), primaryPercCh];
                            else if (pr == GmPrograms.PercSnare)
                            {
                                bool isPerNoteSnare = pInst >= 1 && pInst <= instruments.Count &&
                                                      instruments[pInst - 1].IsPerNoteFilter &&
                                                      instruments[pInst - 1].FtPtr > 0;
                                coreOrd = !isPerNoteSnare
                                    ? baseFreeOrder.OrderBy(ck => IsChLpFiltered(ck, r) ? 1 : 0).ToArray()
                                    : baseFreeOrder;
                            }
                            else
                                coreOrd = baseFreeOrder;

                            foreach (int c in coreOrd)
                            {
                                if (CanPlaceMulti(c, r, pInst, pevVel, isAccent, false, percBusy, percBusyInst, percBusyVel, percBusyIsCymbal, usedPercByRow, null))
                                {
                                    CommitHitMulti(c, r, pr, pInst, effPPitch, pNote, pDur, pevVel);
                                    break;
                                }
                            }
                        }
                    }
                    continue;
                }

                var phrases = new List<List<int>>();
                var curPh = new List<int> { sortedB[0] };
                for (int i = 1; i < sortedB.Count; i++)
                {
                    int bI = sortedB[i];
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

                foreach (var phBars in phrases)
                {
                    int phTotalHits = phBars.Sum(bI => barsDict[bI].Count);
                    bool isGroovePhrase = (phBars.Count >= 2 && phTotalHits >= 4) || (phBars.Count == 1 && phTotalHits >= 3);
                    if (!isGroovePhrase)
                    {
                        foreach (int bI in phBars)
                        {
                            foreach (var pev in barsDict[bI])
                            {
                                int r = pev.R0;
                                var (pr, pInst, effPPitch, pNote, pDur, isAccent) = ResolvePercParams(pev);
                                if (!allowClassicFallback && (pInst < 1 || pInst > instruments.Count))
                                    continue;
                                int pevVel = pev.Vel;
                                bool isHf = pr == GmPrograms.PercCymbal || pr == GmPrograms.PercSnare ||
                                            GmPrograms.HighBells.Contains(pr) || GmPrograms.Shaker.Contains(pr);
                                bool isPerNoteDrum = pInst >= 1 && pInst <= instruments.Count &&
                                                     instruments[pInst - 1].IsPerNoteFilter &&
                                                     instruments[pInst - 1].FtPtr > 0;
                                int[] phraseOrd = pev.LockCh is { } lockedC && lockedC >= 0 && lockedC < numCh
                                    ? [lockedC]
                                    : (!isPerNoteDrum && isHf
                                        ? baseFreeOrder.OrderBy(ck => IsChLpFiltered(ck, r) ? 1 : 0).ToArray()
                                        : baseFreeOrder);
                                bool isShortNonAccent = !isAccent && pDur == 1;
                                var (chosenC, _) = PickPercussionChannel(
                                    phraseOrd, r, pInst, pevVel, isAccent, isPerNoteDrum, isShortNonAccent,
                                    percBusy, percBusyInst, percBusyVel, percBusyIsCymbal, usedPercByRow, null);
                                if (chosenC >= 0)
                                    CommitHitMulti(chosenC, r, pr, pInst, effPPitch, pNote, pDur, pevVel);
                            }
                        }
                        continue;
                    }

                    var barSims = new List<(int BIdx, double Ratio, List<(int C, int R, int Pr, int PInst, int EffPPitch, int PNote, int PDur, int PevVel)> Plan, int? DomC)>(phBars.Count);
                    int? prefCh = null;
                    foreach (int bI in phBars)
                    {
                        var (ratioB, planB, domC) = SimulateBarHits(bI, barsDict[bI], prefCh);
                        barSims.Add((bI, ratioB, planB, domC));
                        if (ratioB >= 0.85 && domC is not null)
                            prefCh = domC;
                    }

                    static bool[] BuildKeepWithRunFilter(
                        List<(int BIdx, double Ratio, List<(int C, int R, int Pr, int PInst, int EffPPitch, int PNote, int PDur, int PevVel)> Plan, int? DomC)> sims,
                        int minRunLen)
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
                                    if (!k[ri]) { ri++; continue; }
                                    int rEnd = ri;
                                    while (rEnd < n && k[rEnd]) rEnd++;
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

                    static int CountInteriorGaps(bool[] k)
                    {
                        int first = Array.IndexOf(k, true);
                        int last = Array.LastIndexOf(k, true);
                        if (first < 0 || last <= first) return 0;
                        int gaps = 0;
                        for (int gi = first; gi <= last; gi++)
                            if (!k[gi]) gaps++;
                        return gaps;
                    }

                    static int Gcd(int a, int b)
                    {
                        while (b != 0) { int t = a % b; a = b; b = t; }
                        return Math.Abs(a);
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
                        else
                        {
                            // Full groove fell below phrase continuity (< 70% passing bars).
                            // Evaluate meter-aware, phrase-uniform rhythmic thinnings (e.g. off-beats,
                            // quarters, or triple subdivisions) before falling back to contiguous runs
                            // so single bars never drop out mid-groove.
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
                                candidatePreds.Add(ph => MusicMath.Mod(ph - fp, ts) == bs); // off-phase half (often dodges Kick/Snare)
                                candidatePreds.Add(ph => MusicMath.Mod(ph - fp, ts) == 0);  // even-phase half (e.g. 8ths -> quarters)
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
                            List<(int BIdx, double Ratio, List<(int C, int R, int Pr, int PInst, int EffPPitch, int PNote, int PDur, int PevVel)> Plan, int? DomC)>? bestThinSims = null;
                            bool[]? bestThinKeep = null;

                            int minRetainedHits = Math.Max(nPb, (int)Math.Ceiling(fullHitCount * 0.25));
                            foreach (var pred in candidatePreds)
                            {
                                int candHits = 0;
                                double candVel = 0.0;
                                var filteredByBar = new Dictionary<int, List<QuantizedEvent>>(phBars.Count);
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

                                var tSims = new List<(int BIdx, double Ratio, List<(int C, int R, int Pr, int PInst, int EffPPitch, int PNote, int PDur, int PevVel)> Plan, int? DomC)>(phBars.Count);
                                int? tPrefCh = null;
                                foreach (int bI in phBars)
                                {
                                    var subEvs = filteredByBar[bI];
                                    if (subEvs.Count == 0)
                                    {
                                        tSims.Add((bI, 0.0, [], tPrefCh));
                                        continue;
                                    }
                                    var (ratioB, planB, domC) = SimulateBarHits(bI, subEvs, tPrefCh);
                                    tSims.Add((bI, ratioB, planB, domC));
                                    if (ratioB >= 0.85 && domC is not null)
                                        tPrefCh = domC;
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
                                }
                            }

                            if (bestThinSims is not null && bestThinKeep is not null)
                            {
                                chosenSims = bestThinSims;
                                keep = bestThinKeep;
                            }
                            else
                            {
                                // Last resort: keep only sustained contiguous runs (>= 4 consecutive bars)
                                // so stable multi-bar sections survive without flickering single bars.
                                keep = BuildKeepWithRunFilter(barSims, minRunLen: 4);
                                if (!keep.Any(x => x))
                                    continue;
                            }
                        }
                    }

                    for (int idxK = 0; idxK < nPb; idxK++)
                    {
                        if (keep[idxK])
                        {
                            foreach (var (c, r, pr, pInst, effPPitch, pNote, pDur, pevVel) in chosenSims[idxK].Plan)
                                CommitHitMulti(c, r, pr, pInst, effPPitch, pNote, pDur, pevVel);
                        }
                    }
                }
            }

            // Multi-SID Uniform Per-Drum Multi-Voice Layering (supports 2V DrumLayerInstId and 2V/3V ExtraLayers)
            // Enforces two invariants:
            //   1. Filter compatibility: filtered SL1/SL2 drum companions never spill onto a chip hosting an
            //      incompatible active filter (section filter across [rStart, rEnd) or held per-note filter note,
            //      including filtered drums, reusing Stage3Fx.TryGetFilterHardwareProps + maxCutoffOctaves: 0.35).
            //   2. Atomic section-level commitment: all companion layers of a (drum, section) tier are committed
            //      together only if the full tier meets the Beat-Preserver consistency threshold (0.85), preventing
            //      both per-hit timbre roulette and asymmetric [L0, L1] half-tiers on 3V drums.
            if (percPlacedMeta is not null)
            {
                const double UniformLayerCommitmentRatio = 0.85;

                bool IsChipFilterCompatForSub(int chipI, int rStart, int rEnd, byte subMode, int subCutoff, byte subRes, bool subSweep) =>
                    IsChipFilterCompat(chipI, rStart, rEnd, subMode, subCutoff, subRes, subSweep, percBusyInst);

                int numSidsPerc = Math.Max(1, numCh / 3);
                var tierGroups = new Dictionary<(int SrcInst, int SecId), (IReadOnlyList<ExtraVoiceLayerSpec> Layers, List<(int CSrc, int RSrc, PercPlacedMeta Meta)> Hits)>();
                foreach (var kv in percPlacedMeta.OrderBy(x => x.Key.Row).ThenBy(x => x.Key.Ch))
                {
                    var (cSrc, rSrc) = kv.Key;
                    var pmeta = kv.Value;
                    int pInstSrc = chRows[cSrc][rSrc].Inst;
                    if (pInstSrc < 1 || pInstSrc > instruments.Count)
                        continue;
                    var pDef = instruments[pInstSrc - 1];
                    bool hasExplicitExtraLayers = pDef.ExtraLayers is { Count: > 0 };
                    IReadOnlyList<ExtraVoiceLayerSpec>? drumLayers = hasExplicitExtraLayers
                        ? pDef.ExtraLayers
                        : (pDef.DrumLayerInstId >= 1 && pDef.DrumLayerInstId <= instruments.Count
                            ? [new ExtraVoiceLayerSpec(pDef.DrumLayerInstId, CrossChip: false)]
                            : null);
                    if (drumLayers is null)
                        continue;
                    if (!hasExplicitExtraLayers && pmeta.Vel < 65)
                        continue;

                    int secId = getSecIdFn?.Invoke(rSrc) ?? 0;
                    var gk = (pInstSrc, secId);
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
                        if (layerId < 1 || layerId > instruments.Count)
                        {
                            fullTierViable = false;
                            break;
                        }
                        var subDef = instruments[layerId - 1];
                        bool isPerNoteSub = subDef.IsPerNoteFilter && subDef.FtPtr > 0;
                        byte subMode = 0, subRes = 0;
                        int subCut = 0x7C;
                        bool subSweep = false;
                        bool hasSubFt = isPerNoteSub && tables is not null
                            && Stage3Fx.TryGetFilterHardwareProps(tables, subDef.FtPtr, out subMode, out subCut, out subRes, out subSweep);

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
                            bool isHfLayer = isCymHit || pmeta.Prog == GmPrograms.PercSnare
                                || GmPrograms.HighBells.Contains(pmeta.Prog) || GmPrograms.Shaker.Contains(pmeta.Prog);

                            int pDurMax = Math.Max(1, Math.Min(2, pmeta.R1 - rSrc));
                            var candLayerChs = new List<int>(numCh);
                            var chipCandidates = new List<int>(numSidsPerc);
                            if (layerSpec.CrossChip && numSidsPerc >= 2)
                            {
                                int prefChip = (ownChip + Math.Max(1, layerSpec.TargetChipOffset)) % numSidsPerc;
                                if (isChipQuietAtSpanFn is null || !isChipQuietAtSpanFn(prefChip, rSrc, rSrc + pDurMax))
                                    chipCandidates.Add(prefChip);
                                for (int ci = 0; ci < numSidsPerc; ci++)
                                {
                                    if (ci != prefChip && ci != ownChip && (isChipQuietAtSpanFn is null || !isChipQuietAtSpanFn(ci, rSrc, rSrc + pDurMax)))
                                        chipCandidates.Add(ci);
                                }
                                // Allow falling back to ownChip if compatible (never onto an incompatible melodic or quiet-bus chip).
                                chipCandidates.Add(ownChip);
                            }
                            else
                            {
                                chipCandidates.Add(ownChip);
                            }

                            foreach (int ci in chipCandidates)
                            {
                                if (layerSpec.CrossChip && ci != ownChip && usedChips.Contains(ci))
                                    continue;
                                if (hasSubFt && !IsChipFilterCompatForSub(ci, rSrc, rSrc + pDurMax, subMode, subCut, subRes, subSweep))
                                    continue;

                                var (cc0, cc1, cc2) = DualSid.ChipChannels(ci);
                                var chipChs = baseFreeOrder.Where(c => c == cc0 || c == cc1 || c == cc2).ToList();
                                foreach (int c in new[] { cc0, cc1, cc2 })
                                {
                                    if (c < numCh && !chipChs.Contains(c))
                                        chipChs.Add(c);
                                }
                                if (ci == ownChip)
                                    chipChs.Remove(cSrc);
                                if (!isPerNoteSub && isHfLayer)
                                    chipChs = chipChs.OrderBy(c => IsChLpFiltered(c, rSrc) ? 1 : 0).ToList();
                                candLayerChs.AddRange(chipChs);
                            }

                            int effLayerVel = ScaleVelByLayerVol(pmeta.Vel, layerSpec.LayerVol);
                            foreach (int cLay in candLayerChs)
                            {
                                if (leadGuardChs.Contains(cLay))
                                    continue;
                                if (usedPercByRow.TryGetValue(rSrc, out var uSet) && uSet.Contains(cLay))
                                    continue;
                                if (simUsedByRow.TryGetValue(rSrc, out var sSet) && sSet.Contains(cLay))
                                    continue;
                                if (percBusy[cLay][rSrc] || simBusy.Contains((cLay, rSrc)))
                                    continue;
                                if (chActiveEv[cLay][rSrc] is null && (chRows[cLay][rSrc].Note == 0xBD || chRows[cLay][rSrc].Note == 0xBE))
                                {
                                    int lNote = MidiParser.MidiPitchToGt(pmeta.Pitch, instMaxWtRel.GetValueOrDefault(layerId, 0));
                                    int pDurL = pDurMax;
                                    if (pDurL == 2 && rSrc + 1 < totalRows &&
                                        (chActiveEv[cLay][rSrc + 1] is not null || percBusy[cLay][rSrc + 1] || simBusy.Contains((cLay, rSrc + 1))))
                                        pDurL = 1;
                                    allPlanned.Add((layerId, cSrc, rSrc, cLay, pDurL, lNote, effLayerVel, isCymHit));
                                    layerPlannedCount++;
                                    usedChips.Add(MusicMath.FloorDiv(cLay, 3));
                                    int endSim = Math.Min(totalRows, rSrc + pDurL);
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

                    foreach (var (layerId, _, rSrc, cLay, pDurL, lNote, effLayerVel, isCymHit) in allPlanned)
                    {
                        var (lFxC, lFxD) = PercVelFx(layerId, effLayerVel);
                        chRows[cLay][rSrc].Note = (byte)lNote;
                        chRows[cLay][rSrc].Inst = (byte)layerId;
                        chRows[cLay][rSrc].Cmd = lFxC;
                        chRows[cLay][rSrc].Data = lFxD;
                        if (pDurL == 2 && rSrc + 1 < totalRows && chRows[cLay][rSrc + 1].Note == 0xBE)
                            chRows[cLay][rSrc + 1].Note = 0xBD;
                        int rOffL = rSrc + pDurL;
                        if (rOffL < totalRows && chActiveEv[cLay][rOffL] is null && chRows[cLay][rOffL].Note == 0xBD)
                            chRows[cLay][rOffL].Note = 0xBE;
                        int endL = Math.Min(totalRows, rSrc + pDurL);
                        for (int kl = rSrc; kl < endL; kl++)
                        {
                            percBusy[cLay][kl] = true;
                            percBusyInst[cLay][kl] = layerId;
                            percBusyVel[cLay][kl] = effLayerVel;
                            percBusyIsCymbal[cLay][kl] = isCymHit;
                        }
                        if (!usedPercByRow.TryGetValue(rSrc, out var setL))
                        {
                            setL = [];
                            usedPercByRow[rSrc] = setL;
                        }
                        setL.Add(cLay);
                    }
                }
            }
            return 0;
        }

        // 1-SID (3-channel) Percussion Multiplexing + 50 Hz Wavetable Transient Fusion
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
                int pr = pev.Prog;
                bool isTimp = GmPrograms.Timpani.Contains(pr);
                bool isSnare = pr == 118 || pr == GmPrograms.PercSnare;
                bool isCymbal = pr == GmPrograms.PercCymbal;
                bool isBell = GmPrograms.HighBells.Contains(pr);
                bool isWood = GmPrograms.Woodblock.Contains(pr);
                bool isShaker = GmPrograms.Shaker.Contains(pr);
                bool isAccentPerc = isTimp || isSnare || isCymbal || isBell;

                int pInst = allowClassicFallback
                    ? (isTimp ? 23
                        : isSnare ? 46
                        : isCymbal ? 47
                        : isBell ? 54
                        : isWood ? 55
                        : isShaker ? 64
                        : 28)
                    : 0;

                if (percInstMap is not null && pev.RawDrumNote is { } gmDn &&
                    percInstMap.TryGetValue(SidFont.SidFontEntry.PackPercKey(gmDn, pev.DrumKit), out int mappedInst))
                {
                    if (allowClassicFallback || (mappedInst >= 1 && mappedInst <= instruments.Count))
                        pInst = mappedInst;
                }
                if (pev.ForcedInst is { } forcedId && forcedId >= 1 && forcedId <= instruments.Count)
                    pInst = forcedId;
                if (!allowClassicFallback && (pInst < 1 || pInst > instruments.Count))
                    continue;

                int effPPitch = (isTimp && pev.Pitch > 72) ? (36 + MusicMath.Mod(pev.Pitch, 12)) : pev.Pitch;
                if (isBell && effPPitch > 71)
                    effPPitch = 71;
                else if (isWood && effPPitch > 59)
                    effPPitch = 59;
                int pNote = MidiParser.MidiPitchToGt(effPPitch, instMaxWtRel.GetValueOrDefault(pInst, 0));
                int pDur = (isTimp || isSnare || isCymbal || isBell) ? 2 : 1;

                int[] freeOrder = pev.LockCh is { } lockedC && lockedC >= 0 && lockedC < numCh
                    ? [lockedC]
                    : ((isTimp || isSnare) ? [2, 1] : [1, 2, 0]);
                const int primaryPercCh = -1;
                bool placed = false;

                foreach (int c in freeOrder)
                {
                    if (usedPercCh.Contains(c))
                        continue;
                    if (percBusy[c][r])
                    {
                        bool isTailRow = chRows[c][r].Note == 0xBD || chRows[c][r].Note == 0xBE;
                        bool canRetrigTail = isTailRow && (
                            (percBusyInst[c][r] == pInst && pev.Vel >= percBusyVel[c][r]) ||
                            (c == primaryPercCh && isAccentPerc && pev.Vel >= 60));
                        if (!canRetrigTail)
                            continue;
                    }
                    if (c == 0)
                    {
                        bool guardBusy = false;
                        int gStart = Math.Max(0, r - 4);
                        int gEnd = Math.Min(totalRows, r + 4);
                        for (int kc = gStart; kc < gEnd; kc++)
                        {
                            if (chActiveEv[c][kc] is not null || (chRows[c][kc].Note >= 0x60 && chRows[c][kc].Note <= 0xBC))
                            {
                                guardBusy = true;
                                break;
                            }
                        }
                        if (guardBusy)
                            continue;
                    }
                    if (chActiveEv[c][r] is null && (chRows[c][r].Note == 0xBD || chRows[c][r].Note == 0xBE))
                    {
                        int pDurEff = (pDur == 2 && r + 1 < totalRows &&
                                       (chActiveEv[c][r + 1] is not null || percBusy[c][r + 1])) ? 1 : pDur;
                        byte? primaryVol = pInst >= 1 && pInst <= instruments.Count
                            ? instruments[pInst - 1].PrimaryLayerVol
                            : null;
                        var (pFxC, pFxD) = PercVelFx(pInst, ScaleVelByLayerVol(pev.Vel, primaryVol));
                        chRows[c][r].Note = (byte)pNote;
                        chRows[c][r].Inst = (byte)pInst;
                        chRows[c][r].Cmd = pFxC;
                        chRows[c][r].Data = pFxD;
                        if (pDurEff == 2 && r + 1 < totalRows && chRows[c][r + 1].Note == 0xBE)
                            chRows[c][r + 1].Note = 0xBD;
                        int rOff = r + pDurEff;
                        if (rOff < totalRows && chActiveEv[c][rOff] is null && chRows[c][rOff].Note == 0xBD)
                            chRows[c][rOff].Note = 0xBE;
                        int endP = Math.Min(totalRows, r + pDurEff);
                        for (int kp = r; kp < endP; kp++)
                        {
                            percBusy[c][kp] = true;
                            percBusyInst[c][kp] = pInst;
                            percBusyVel[c][kp] = pev.Vel;
                        }
                        if (percPlacedMeta is not null)
                            percPlacedMeta[(c, r)] = new PercPlacedMeta(pr, r, endP, effPPitch, pev.Vel);
                        usedPercCh.Add(c);
                        placed = true;
                        break;
                    }
                }

                if (placed || fusedOnRow || numCh >= 6 || !allowClassicFallback)
                    continue;
                if (pev.Vel <= 52)
                    continue;

                int FusedBassInst(int curC2Inst = 0)
                {
                    if (isTimp)
                        return (curC2Inst == 35 || curC2Inst == 71) ? 71 : 38;
                    if (isSnare)
                        return 48;
                    if (isCymbal)
                        return 49;
                    return 36;
                }

                void ApplyFusedSr(int chIdx, int rowIdx, int fInst, int origInst = 0)
                {
                    if ((chIdx != 1 && chIdx != 2) || fInst < 1 || fInst > instruments.Count)
                        return;
                    var insDF = instruments[fInst - 1];
                    int origBaseS = (origInst > 0 && origInst <= instruments.Count) ? instruments[origInst - 1].BaseS : insDF.BaseS;
                    int stage1S;
                    if (chRows[chIdx][rowIdx].Cmd == 0x06)
                    {
                        stage1S = (chRows[chIdx][rowIdx].Data >> 4) & 0x0F;
                    }
                    else
                    {
                        byte evSr = chActiveEv[chIdx][rowIdx]?.OrigSr ?? 0;
                        stage1S = evSr != 0 ? ((evSr >> 4) & 0x0F) : origBaseS;
                    }
                    int duckDelta = Math.Max(0, origBaseS - stage1S);

                    int lufsSTarget;
                    if (origInst > 0 && origInst <= instruments.Count)
                    {
                        byte nByte = chRows[chIdx][rowIdx].Note;
                        int bPitch = (nByte >= 0x60 && nByte <= 0xBC) ? (nByte - 0x60 + 12) : 48;
                        double origLufs = MidiParser.GetInstLufs(origInst, bPitch, profileDict: songLufsProfile);
                        double fusedLufs = MidiParser.GetInstLufs(fInst, bPitch, profileDict: songLufsProfile);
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
                        var bEv = chActiveEv[chIdx][rowIdx];
                        double bDyn = bEv is not null ? bEv.Dyn : 0.70;
                        double fDyn = Math.Max(bDyn, pev.Dyn);
                        int minSF = insDF.BaseS >= 2 ? Math.Min(4, Math.Max(1, insDF.BaseS / 2)) : 0;
                        int rawSc = Math.Max(minSF, Math.Min(insDF.BaseS, (int)(insDF.BaseS * fDyn + 0.5)));
                        scS = Math.Min(sCap, rawSc);
                    }

                    if (scS < insDF.BaseS && (chRows[chIdx][rowIdx].Cmd == 0 || chRows[chIdx][rowIdx].Cmd == 0x06))
                    {
                        chRows[chIdx][rowIdx].Cmd = 0x06;
                        chRows[chIdx][rowIdx].Data = (byte)((scS << 4) | insDF.BaseR);
                    }
                    else if (scS >= insDF.BaseS && chRows[chIdx][rowIdx].Cmd == 0x06)
                    {
                        chRows[chIdx][rowIdx].Cmd = 0;
                        chRows[chIdx][rowIdx].Data = 0;
                    }
                }

                // Priority 2: Simultaneous Onset Wavetable Fusion on Ch 2 or Ch 1
                int[] onsetOrder = isAccentPerc ? [2] : [1, 2];
                foreach (int c in onsetOrder)
                {
                    if (usedPercCh.Contains(c))
                        continue;
                    int[] candRows = (c == 2 && r >= 1 && MusicMath.Mod(r, barRows) != 0 && chRows[2][r].Note == 0xBD && !percByR.ContainsKey(r - 1))
                        ? [r, r - 1]
                        : [r];
                    foreach (int rFuse in candRows)
                    {
                        if (percBusy[c][rFuse])
                            continue;
                        if (chRows[c][rFuse].Note >= 0x60 && chRows[c][rFuse].Note <= 0xBC)
                        {
                            int curInst = chInstAt[c][rFuse] != 0 ? chInstAt[c][rFuse] : chRows[c][rFuse].Inst;
                            if (chRows[c][rFuse].Cmd == 0x03 || chRows[c][rFuse].Cmd == 0x04)
                                continue;
                            if (c == 1 && (isAccentPerc || !IsCh1Pluck(curInst, rFuse)))
                                continue;
                            if (c == 1)
                            {
                                int ch1Dur = 1;
                                while (rFuse + ch1Dur < totalRows && chRows[1][rFuse + ch1Dur].Note == 0xBD)
                                    ch1Dur++;
                                if (ch1Dur <= 2)
                                    continue;
                            }
                            if (c == 2)
                            {
                                int bassDur = 1;
                                while (rFuse + bassDur < totalRows && chRows[2][rFuse + bassDur].Note == 0xBD)
                                    bassDur++;
                                if (bassDur <= 3 && (!isAccentPerc || (rFuse - lastCh2FusedR) < 4))
                                    continue;
                            }
                            if (curInst > 0 && curInst <= instruments.Count &&
                                !instruments[curInst - 1].IsChord &&
                                curInst is not (36 or 37 or 38 or 48 or 49 or 71))
                            {
                                int fIns = c == 2 ? FusedBassInst(curInst) : 37;
                                chRows[c][rFuse].Inst = (byte)fIns;
                                ApplyFusedSr(c, rFuse, fIns, curInst);
                                percBusy[c][rFuse] = true;
                                if (c == 2)
                                    lastCh2FusedR = rFuse;
                                usedPercCh.Add(c);
                                placed = true;
                                fusedOnRow = true;
                                fusedPlacedCount++;
                                break;
                            }
                        }
                    }
                    if (placed)
                        break;
                }

                if (placed)
                    continue;

                // Priority 3: Sustained-Note Wavetable Re-Articulation on Beat r (Ch 2 or Ch 1)
                int[] sustOrder = isAccentPerc ? [2] : [1, 2];
                foreach (int c in sustOrder)
                {
                    if (usedPercCh.Contains(c) || percBusy[c][r])
                        continue;
                    int gapReq = (c == 2 && !isSnare) ? 2 : 4;
                    if (chRows[c][r].Note == 0xBD && chPitchAt[c][r] >= 0x60 && (r - chR0At[c][r]) >= gapReq)
                    {
                        int r0InsC = chInstAt[c][r] != 0 ? chInstAt[c][r] : chRows[c][chR0At[c][r]].Inst;
                        if (r0InsC <= 0 || r0InsC > instruments.Count ||
                            instruments[r0InsC - 1].IsChord ||
                            r0InsC is (36 or 37 or 38 or 48 or 49 or 71))
                            continue;
                        if (c == 1 && (isAccentPerc || !IsCh1Pluck(r0InsC, r)))
                            continue;
                        if (c == 2 && r + 1 < totalRows && MusicMath.Mod(r + 1, barRows) != 0 &&
                            chRows[2][r + 1].Note >= 0x60 && chRows[2][r + 1].Note <= 0xBC)
                        {
                            if (isAccentPerc && !percByR.ContainsKey(r + 1) && !percBusy[2][r + 1])
                            {
                                int origNextIns = chRows[2][r + 1].Inst;
                                if (origNextIns > 0 && origNextIns <= instruments.Count &&
                                    chRows[2][r + 1].Cmd is not (0x03 or 0x04) &&
                                    !instruments[origNextIns - 1].IsChord &&
                                    origNextIns is not (36 or 37 or 38 or 48 or 49 or 71))
                                {
                                    int fInsNext = FusedBassInst(origNextIns);
                                    chRows[2][r + 1].Inst = (byte)fInsNext;
                                    ApplyFusedSr(2, r + 1, fInsNext, origNextIns);
                                    percBusy[2][r + 1] = true;
                                    lastCh2FusedR = r + 1;
                                    usedPercCh.Add(2);
                                    placed = true;
                                    fusedOnRow = true;
                                    fusedPlacedCount++;
                                    break;
                                }
                            }
                            continue;
                        }

                        int fInsCur = c == 2 ? FusedBassInst(r0InsC) : 37;
                        chRows[c][r].Note = (byte)chPitchAt[c][r];
                        chRows[c][r].Inst = (byte)fInsCur;
                        if (chRows[c][r].Cmd is not (0 or 0x06))
                        {
                            chRows[c][r].Cmd = 0;
                            chRows[c][r].Data = 0;
                        }
                        ApplyFusedSr(c, r, fInsCur, r0InsC);
                        percBusy[c][r] = true;
                        if (c == 2)
                            lastCh2FusedR = r;
                        var curEvR = chActiveEv[c][r];
                        for (int kr = r; kr < totalRows; kr++)
                        {
                            if (ReferenceEquals(chActiveEv[c][kr], curEvR))
                                chR0At[c][kr] = r;
                            else
                                break;
                        }
                        usedPercCh.Add(c);
                        placed = true;
                        fusedOnRow = true;
                        fusedPlacedCount++;
                        break;
                    }
                }
            }
        }
        return fusedPlacedCount;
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
