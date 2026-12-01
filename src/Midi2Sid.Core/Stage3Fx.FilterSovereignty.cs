namespace Midi2Sid.Core;

public static partial class Stage3Fx
{
    private sealed record FtProgInfo(int Mode, int ResMask, int Cutoff, int SteadyCutoff, int ContPtr);

    public static void ApplyStage3FilterSovereignty(
        TrackerRow[][] chRows,
        QuantizedEvent?[][] chActiveEv,
        int totalRows,
        List<InstrumentDef> instruments,
        SongTables tables,
        IReadOnlyDictionary<int, int> origInstFp,
        IReadOnlyDictionary<int, int>? secFtMap,
        Func<int, int> getSecIdFn,
        string sidModel = "8580",
        int multispeed = 1,
        int barRows = 16,
        (int C0, int C1, int C2)? chipChTuple = null,
        IReadOnlyDictionary<int, HashSet<int>>? globalFiltInstsBySec = null)
    {
        var (c0, c1, c2) = chipChTuple ?? (0, 1, 2);
        int[] chipChArr = [c0, c1, c2];
        int[] chipRevTuple = [c2, c1, c0];
        var ftLRef = tables.FtL;
        var ftRRef = tables.FtR;
        int? ftBypassFp = null;
        double msScale = multispeed == 0 ? 0.5 : Math.Max(1, multispeed);

        int GetOrCreateBypassFp()
        {
            if (ftBypassFp is { } cached)
                return cached;
            for (int idxB = 0; idxB < ftLRef.Count - 1; idxB++)
            {
                if (ftLRef[idxB] == Gt2Constants.FilterLp && ftRRef[idxB] == 0x00 &&
                    ftLRef[idxB + 1] == Gt2Constants.TableEndJump && ftRRef[idxB + 1] == 0x00)
                {
                    ftBypassFp = idxB + 1;
                    return ftBypassFp.Value;
                }
            }
            if (ftLRef.Count <= 253)
            {
                ftBypassFp = ftLRef.Count + 1;
                ftLRef.Add(Gt2Constants.FilterLp); ftLRef.Add(Gt2Constants.TableEndJump);
                ftRRef.Add(0x00); ftRRef.Add(0x00);
                return ftBypassFp.Value;
            }
            return 0;
        }

        FtProgInfo? ParseFtProg(int fpPtr)
        {
            if (fpPtr < 1 || fpPtr > ftLRef.Count)
                return null;
            int idx = fpPtr - 1;
            if (ftLRef[idx] < 0x80 || ftLRef[idx] == Gt2Constants.TableEndJump)
                return null;
            int mode = ftLRef[idx] & 0xF0;
            int resMask = ftRRef[idx] & 0xFF;
            int cutoff = (idx + 1 < ftLRef.Count && ftLRef[idx + 1] == 0x00) ? (ftRRef[idx + 1] & 0xFF) : 0x7C;
            int cur = idx + 1;
            var visitedF = new HashSet<int>();
            int stepsSim = 0;
            int simCutoff = cutoff;
            var cutoffsSeen = new List<int>();
            while (cur >= 0 && cur < ftLRef.Count && !visitedF.Contains(cur) && stepsSim < 32)
            {
                visitedF.Add(cur);
                byte fl = ftLRef[cur];
                byte fr = ftRRef[cur];
                if (fl == Gt2Constants.TableEndJump)
                {
                    if (fr == 0 || fr > ftLRef.Count)
                        break;
                    cur = fr - 1;
                    if (visitedF.Contains(cur))
                        break;
                    continue;
                }
                if (fl >= 0x80)
                {
                }
                else if (fl == 0x00)
                {
                    simCutoff = fr & 0xFF;
                    cutoffsSeen.Add(simCutoff);
                }
                else
                {
                    int deltaS = fr >= 128 ? fr - 256 : fr;
                    simCutoff = Math.Max(0, Math.Min(255, simCutoff + fl * deltaS));
                    cutoffsSeen.Add(simCutoff);
                }
                cur++;
                stepsSim++;
            }
            int steadyCutoff = cutoffsSeen.Count > 0 ? cutoffsSeen[^1] : cutoff;
            int contPtr = fpPtr + 2;
            if (contPtr > ftLRef.Count)
                contPtr = 0;
            return new FtProgInfo(mode, resMask, cutoff, steadyCutoff, contPtr);
        }

        var ftFadeCache = new Dictionary<(int SrcFp, int DstFp, int? OverrideC0), int>();

        int GetOrBuildFadeFp(int srcFp, int dstFp, int? overrideC0 = null)
        {
            if (dstFp == 0)
                return srcFp > 0 ? GetOrCreateBypassFp() : 0;
            if (srcFp == dstFp && overrideC0 is null)
                return dstFp;
            if (srcFp <= 0)
                return dstFp;

            var cacheK = (srcFp, dstFp, overrideC0);
            if (ftFadeCache.TryGetValue(cacheK, out int cached))
                return cached;

            var srcInfo = ParseFtProg(srcFp);
            var dstInfo = ParseFtProg(dstFp);
            if (srcInfo is null || dstInfo is null || ftLRef.Count > 246)
                return dstFp;

            int c0Val = overrideC0 ?? srcInfo.SteadyCutoff;
            int c1Val = dstInfo.Cutoff;
            int diff = c1Val - c0Val;
            if (diff == 0)
                return dstFp;

            bool needHdr = srcInfo.Mode != dstInfo.Mode || srcInfo.ResMask != dstInfo.ResMask;
            if (Math.Abs(diff) <= 3 && !needHdr)
                return dstFp;

            int fadeStart = ftLRef.Count + 1;
            ftLRef.Add((byte)dstInfo.Mode);
            ftRRef.Add((byte)dstInfo.ResMask);
            ftLRef.Add(0x00);
            ftRRef.Add((byte)(c0Val & 0xFF));

            int absDiff = Math.Abs(diff);
            if (absDiff > 0)
            {
                int stepMag1x = absDiff <= 28 ? 1 : (absDiff <= 64 ? 2 : 3);
                int minFade1x = absDiff >= 6 ? 16 : 8;
                int ticks1x = Math.Max(minFade1x, Math.Min(64, absDiff / stepMag1x));
                if (msScale == 1.0)
                {
                    int delta = diff > 0 ? stepMag1x : (256 - stepMag1x);
                    ftLRef.Add((byte)(ticks1x & 0xFF));
                    ftRRef.Add((byte)(delta & 0xFF));
                }
                else
                {
                    int targetTicks = Math.Max(1, Math.Min(127, MusicMath.RoundToInt(ticks1x * msScale)));
                    if (msScale < 1.0 || absDiff >= targetTicks)
                    {
                        int stepMag = Math.Max(1, Math.Min(127, MusicMath.RoundToInt(absDiff / (double)targetTicks)));
                        int ticks = Math.Max(1, Math.Min(127, absDiff / stepMag));
                        int delta = diff > 0 ? stepMag : (256 - stepMag);
                        ftLRef.Add((byte)(ticks & 0xFF));
                        ftRRef.Add((byte)(delta & 0xFF));
                    }
                    else if (ftLRef.Count < 200 && targetTicks - absDiff >= 4)
                    {
                        int nChunks = Math.Min(absDiff, Math.Min(6, Math.Max(2, (215 - ftLRef.Count) / 2)));
                        int baseS = absDiff / nChunks;
                        int remS = absDiff % nChunks;
                        int totalHold = Math.Min(127 * nChunks, Math.Max(nChunks, targetTicks - absDiff));
                        int baseH = totalHold / nChunks;
                        int remH = totalHold % nChunks;
                        byte delta1 = (byte)(diff > 0 ? 1 : 255);
                        for (int ci = 0; ci < nChunks; ci++)
                        {
                            int cs = baseS + (ci < remS ? 1 : 0);
                            int ch = baseH + (ci < remH ? 1 : 0);
                            if (cs > 0)
                            {
                                ftLRef.Add((byte)(cs & 0xFF));
                                ftRRef.Add(delta1);
                            }
                            if (ch > 0 && ci < nChunks - 1)
                            {
                                ftLRef.Add((byte)(Math.Min(127, ch) & 0xFF));
                                ftRRef.Add(0x00);
                            }
                        }
                    }
                    else
                    {
                        byte delta1 = (byte)(diff > 0 ? 1 : 255);
                        ftLRef.Add((byte)(Math.Min(127, absDiff) & 0xFF));
                        ftRRef.Add(delta1);
                    }
                }
            }

            int jmpDst = (dstFp < ftLRef.Count && ftLRef[dstFp] == 0x00) ? (dstFp + 1) : dstFp;
            ftLRef.Add(Gt2Constants.TableEndJump);
            ftRRef.Add((byte)(jmpDst & 0xFF));
            ftFadeCache[cacheK] = fadeStart;
            return fadeStart;
        }

        Dictionary<int, int>? effSecFtMap = secFtMap is not null ? new Dictionary<int, int>(secFtMap) : null;
        if (effSecFtMap is not null && totalRows > 0)
        {
            var layerBToParent = new Dictionary<int, int>();
            for (int pIdx = 1; pIdx <= instruments.Count; pIdx++)
            {
                int lbId = instruments[pIdx - 1].DualLayerInstId;
                if (lbId > 0)
                    layerBToParent[lbId] = pIdx;
            }
            var secRowsMap = new Dictionary<int, List<int>>();
            for (int r = 0; r < totalRows; r++)
            {
                int sId = getSecIdFn(r);
                if (!secRowsMap.TryGetValue(sId, out var rList))
                {
                    rList = [];
                    secRowsMap[sId] = rList;
                }
                rList.Add(r);
            }
            var maskCloneCache = new Dictionary<(int FpS, int NewResMask), int>();
            var secScan = new Dictionary<int, (int FpS, int ModeS, int CurResMask, int CurMask, HashSet<int> FiltInsts, HashSet<int>[] UnfiltInstsByLc, bool[] PercByLc)>();
            var chipFiltInstsByMode = new Dictionary<int, HashSet<int>>();

            foreach (var (sId, sRows) in secRowsMap)
            {
                int fpS = effSecFtMap.GetValueOrDefault(sId, 0);
                if (fpS < 1 || fpS > ftLRef.Count || ftLRef[fpS - 1] < 0x80 || ftLRef[fpS - 1] == Gt2Constants.TableEndJump)
                    continue;
                int modeS = ftLRef[fpS - 1] & 0xF0;
                int curResMask = ftRRef[fpS - 1] & 0xFF;
                int curMask = curResMask & 0x07;
                if (curMask == 0)
                    continue;

                var filtInsts = globalFiltInstsBySec is not null && globalFiltInstsBySec.TryGetValue(sId, out var gSet)
                    ? new HashSet<int>(gSet)
                    : new HashSet<int>();
                var unfiltInstsByLc = new HashSet<int>[] { [], [], [] };
                var percByLc = new bool[3];

                foreach (int r in sRows)
                {
                    for (int lc = 0; lc < 3; lc++)
                    {
                        int chIdx = chipChArr[lc];
                        byte nb = chRows[chIdx][r].Note;
                        int insId = chRows[chIdx][r].Inst;
                        if (nb < Gt2Constants.NoteMin || nb > Gt2Constants.NoteMax || insId <= 0 || insId > instruments.Count)
                            continue;
                        var insD = instruments[insId - 1];
                        if (GmPrograms.PercussionTransientInsts.Contains(insId) || insD.IsAutotunedPerc)
                        {
                            percByLc[lc] = true;
                            continue;
                        }
                        if (insD.IsRingmodModulator)
                            continue;
                        int canonId = layerBToParent.GetValueOrDefault(insId, insId);
                        if ((curMask & (1 << lc)) != 0)
                            filtInsts.Add(canonId);
                        else
                            unfiltInstsByLc[lc].Add(canonId);
                    }
                }

                if (!chipFiltInstsByMode.TryGetValue(modeS, out var modeSet))
                {
                    modeSet = [];
                    chipFiltInstsByMode[modeS] = modeSet;
                }
                modeSet.UnionWith(filtInsts);
                if (curMask != 0x07)
                    secScan[sId] = (fpS, modeS, curResMask, curMask, filtInsts, unfiltInstsByLc, percByLc);
            }

            foreach (var (sId, item) in secScan)
            {
                var effFiltInsts = new HashSet<int>(item.FiltInsts);
                if (chipFiltInstsByMode.TryGetValue(item.ModeS, out var mSet))
                    effFiltInsts.UnionWith(mSet);
                int addBits = 0;
                for (int lc = 0; lc < 3; lc++)
                {
                    if ((item.CurMask & (1 << lc)) == 0 &&
                        !item.PercByLc[lc] &&
                        item.UnfiltInstsByLc[lc].Overlaps(effFiltInsts))
                    {
                        addBits |= (1 << lc);
                    }
                }
                if (addBits != 0)
                {
                    int newResMask = (item.CurResMask & 0xF8) | (item.CurMask | addBits);
                    var ck = (item.FpS, newResMask);
                    if (maskCloneCache.TryGetValue(ck, out int cachedFp))
                    {
                        effSecFtMap[sId] = cachedFp;
                    }
                    else if (ftLRef.Count + 4 <= 253)
                    {
                        int newFp = ftLRef.Count + 1;
                        ftLRef.Add(ftLRef[item.FpS - 1]);
                        ftRRef.Add((byte)newResMask);
                        int nxtI = item.FpS;
                        int copied = 0;
                        while (nxtI < ftLRef.Count && copied < 6 && ftLRef.Count < Gt2Constants.MaxOrderBytes)
                        {
                            byte flC = ftLRef[nxtI];
                            byte frC = ftRRef[nxtI];
                            ftLRef.Add(flC);
                            ftRRef.Add(frC);
                            copied++;
                            nxtI++;
                            if (flC == Gt2Constants.TableEndJump)
                                break;
                        }
                        maskCloneCache[ck] = newFp;
                        effSecFtMap[sId] = newFp;
                    }
                }
            }
        }

        var rowDesiredFp = new int[totalRows];
        int lastSeenFp = 0;
        int? firstCh0MelR = null;
        for (int r = 0; r < totalRows; r++)
        {
            if (effSecFtMap is not null)
            {
                rowDesiredFp[r] = effSecFtMap.GetValueOrDefault(getSecIdFn(r), 0);
                continue;
            }
            int ins0 = chRows[c0][r].Inst;
            if (ins0 > 0 &&
                !GmPrograms.PercussionTransientInsts.Contains(ins0) &&
                !instruments[ins0 - 1].IsChord &&
                !instruments[ins0 - 1].IsAutotunedPerc)
            {
                firstCh0MelR ??= r;
                lastSeenFp = origInstFp.GetValueOrDefault(ins0, 0);
            }
            else if (chActiveEv[c0][r] is null && ins0 == 0)
            {
                foreach (int cF in new[] { c1, c2 })
                {
                    int insF = chRows[cF][r].Inst;
                    if (insF > 0 && origInstFp.GetValueOrDefault(insF, 0) > 0)
                    {
                        lastSeenFp = origInstFp[insF];
                        break;
                    }
                }
            }
            rowDesiredFp[r] = lastSeenFp;
        }

        if (secFtMap is null && totalRows > 0)
        {
            if (firstCh0MelR is { } fR)
            {
                if (fR > 0 && rowDesiredFp[0] == 0 && rowDesiredFp[fR] > 0)
                {
                    int leadFp = rowDesiredFp[fR];
                    for (int r = 0; r < fR; r++)
                    {
                        if (rowDesiredFp[r] == 0)
                            rowDesiredFp[r] = leadFp;
                        else
                            break;
                    }
                }
            }
            else
            {
                int firstNzFp = rowDesiredFp.FirstOrDefault(fp => fp > 0);
                if (firstNzFp > 0)
                {
                    for (int r = 0; r < totalRows; r++)
                    {
                        if (rowDesiredFp[r] == 0)
                            rowDesiredFp[r] = firstNzFp;
                        else
                            break;
                    }
                }
            }
        }

        bool StartsPerNoteFilter(int chIdx, int rowIdx)
        {
            var row = chRows[chIdx][rowIdx];
            int insId = row.Inst;
            return row.Note >= Gt2Constants.NoteMin && row.Note <= Gt2Constants.NoteMax &&
                   insId >= 1 && insId <= instruments.Count &&
                   instruments[insId - 1].IsPerNoteFilter;
        }

        int initFp = totalRows > 0 ? rowDesiredFp[0] : 0;
        int activeFp = initFp;
        int lastFpChangeR = initFp > 0 ? 0 : -24;
        bool hasAnyFp = rowDesiredFp.Any(fp => fp > 0);
        int r0Fp = initFp > 0 ? initFp : ((totalRows > 0 && hasAnyFp) ? GetOrCreateBypassFp() : 0);

        if (r0Fp > 0)
        {
            bool placedInit = false;
            foreach (int cFp in chipRevTuple)
            {
                if (chRows[cFp][0].Cmd == Gt2Constants.CmdNone && !StartsPerNoteFilter(cFp, 0))
                {
                    chRows[cFp][0].Cmd = Gt2Constants.CmdSetFilterPtr;
                    chRows[cFp][0].Data = (byte)r0Fp;
                    placedInit = true;
                    break;
                }
            }
            if (!placedInit)
            {
                int[] fbChs = new[] { c1, c2, c0 }.Where(cFb => !StartsPerNoteFilter(cFb, 0)).ToArray();
                if (fbChs.Length > 0)
                {
                    int cFb = fbChs[0];
                    byte prevCmd = chRows[cFb][0].Cmd;
                    byte prevArg = chRows[cFb][0].Data;
                    int insR0 = chRows[cFb][0].Inst;
                    if (prevCmd == Gt2Constants.CmdSetSr && insR0 > 0)
                    {
                        var usedSet = new HashSet<int>();
                        foreach (var chX in chRows)
                            foreach (var rx in chX)
                                if (rx.Inst > 0) usedSet.Add(rx.Inst);
                        if (usedSet.Count < Gt2MaxInstruments)
                        {
                            var cloneIns = instruments[insR0 - 1].Clone();
                            cloneIns.Id = instruments.Count + 1;
                            cloneIns.Sr = prevArg;
                            instruments.Add(cloneIns);
                            chRows[cFb][0].Inst = (byte)cloneIns.Id;
                        }
                        else if (totalRows > 1 && chRows[cFb][1].Cmd == Gt2Constants.CmdNone)
                        {
                            chRows[cFb][1].Cmd = Gt2Constants.CmdSetSr;
                            chRows[cFb][1].Data = prevArg;
                        }
                    }
                    chRows[cFb][0].Cmd = Gt2Constants.CmdSetFilterPtr;
                    chRows[cFb][0].Data = (byte)r0Fp;
                }
            }
        }

        var secFpByRow = new int[totalRows];
        Array.Fill(secFpByRow, initFp);
        var secTransRows = new HashSet<int>();
        if (r0Fp > 0)
            secTransRows.Add(0);

        if (hasAnyFp)
        {
            int endLoop = Math.Max(8, totalRows - 16);
            for (int r = 8; r < endLoop; r++)
            {
                int candFp = rowDesiredFp[r];
                int minGap = activeFp == 0 ? 8 : 24;
                if (candFp != activeFp && r - lastFpChangeR >= minGap)
                {
                    bool onsetOk;
                    if (secFtMap is not null)
                    {
                        onsetOk = true;
                    }
                    else if (candFp == 0)
                    {
                        int ins0R = chRows[c0][r].Inst;
                        onsetOk = ins0R > 0 &&
                                  !GmPrograms.PercussionTransientInsts.Contains(ins0R) &&
                                  !instruments[ins0R - 1].IsChord &&
                                  !instruments[ins0R - 1].IsAutotunedPerc &&
                                  origInstFp.GetValueOrDefault(ins0R, 0) == 0;
                    }
                    else
                    {
                        onsetOk = chipChArr.Any(cChk =>
                            chRows[cChk][r].Inst > 0 &&
                            origInstFp.GetValueOrDefault(chRows[cChk][r].Inst, 0) == candFp);
                    }

                    bool stable16 = true;
                    int checkEnd = Math.Min(totalRows, r + 16);
                    for (int k = r; k < checkEnd; k++)
                    {
                        if (rowDesiredFp[k] != candFp)
                        {
                            stable16 = false;
                            break;
                        }
                    }

                    if (onsetOk && stable16)
                    {
                        int fadeFp = GetOrBuildFadeFp(activeFp, candFp);
                        if (fadeFp > 0)
                        {
                            bool placedFpSec = false;
                            (int RTry, bool AllowStealSr)[] searchPlan =
                            [
                                (r, false),
                                (r, true),
                                (Math.Min(totalRows - 1, r + 1), false),
                            ];
                            foreach (var (rTry, allowStealSr) in searchPlan)
                            {
                                var chOrder = chipRevTuple.OrderBy(ck => (chRows[ck][rTry].Note >= Gt2Constants.NoteMin && chRows[ck][rTry].Note <= Gt2Constants.NoteMax) ? 1 : 0);
                                foreach (int cFp in chOrder)
                                {
                                    byte fxCur = chRows[cFp][rTry].Cmd;
                                    bool canUse = fxCur == Gt2Constants.CmdNone || (allowStealSr && fxCur == Gt2Constants.CmdSetSr);
                                    if (canUse && !StartsPerNoteFilter(cFp, rTry))
                                    {
                                        chRows[cFp][rTry].Cmd = Gt2Constants.CmdSetFilterPtr;
                                        chRows[cFp][rTry].Data = (byte)fadeFp;
                                        activeFp = candFp;
                                        lastFpChangeR = r;
                                        for (int rk = rTry; rk < totalRows; rk++)
                                            secFpByRow[rk] = candFp;
                                        secTransRows.Add(rTry);
                                        placedFpSec = true;
                                        break;
                                    }
                                }
                                if (placedFpSec)
                                    break;
                            }
                        }
                    }
                }
            }
        }

        var breathRows = new List<int>();
        if (hasAnyFp && totalRows >= 16 && ftLRef.Count < 245)
        {
            bool is6581F = string.Equals(sidModel, "6581", StringComparison.Ordinal);
            int stepSzF = is6581F ? 10 : 6;
            int minCF = is6581F ? 0x36 : 0x0A;
            int maxCF = is6581F ? 0xEC : 0xE4;

            var rowMelDyn = new double?[totalRows];
            var secDynVals = new Dictionary<int, List<double>>();
            for (int r = 0; r < totalRows; r++)
            {
                double sumD = 0.0;
                int cntD = 0;
                foreach (int c in chipChArr)
                {
                    var ev = chActiveEv[c][r];
                    if (ev is not null &&
                        !GetExtraBool(ev, "is_reverb_echo") &&
                        !GetExtraBool(ev, "is_ringmod_mod") &&
                        !GetExtraBool(ev, "is_drum"))
                    {
                        sumD += ev.Dyn;
                        cntD++;
                    }
                }
                if (cntD > 0)
                {
                    double dR = sumD / cntD;
                    rowMelDyn[r] = dR;
                    int sId = getSecIdFn(r);
                    if (!secDynVals.TryGetValue(sId, out var list))
                    {
                        list = [];
                        secDynVals[sId] = list;
                    }
                    list.Add(dR);
                }
            }

            var secMedDyn = new Dictionary<int, double>();
            foreach (var (sk, sv) in secDynVals)
            {
                sv.Sort();
                secMedDyn[sk] = sv[sv.Count / 2];
            }

            var ftBreathCache = new Dictionary<(int FromC, string SweepKey, int LoopDst), int>();

            int GetBreathFp(int baseFp, int fromC, int targetC)
            {
                var infoB = ParseFtProg(baseFp);
                if (infoB is null || infoB.Mode is not (Gt2Constants.FilterLp or Gt2Constants.FilterLpBp))
                    return 0;
                int loopDst;
                if (baseFp < ftLRef.Count && ftLRef[baseFp] == 0x00)
                    loopDst = (baseFp + 1 < ftLRef.Count && ftLRef[baseFp + 1] != Gt2Constants.TableEndJump) ? (baseFp + 2) : 0;
                else
                    loopDst = baseFp;

                int diffC = targetC - fromC;
                if (diffC == 0)
                    return 0;

                var sweepRows = new List<(byte L, byte R)>();
                int absDiff = Math.Abs(diffC);
                int reachedC;

                if (msScale == 1.0)
                {
                    int ticksR = absDiff >= 9 ? 3 : 2;
                    int stepMag = Math.Max(1, absDiff / ticksR);
                    byte deltaB = (byte)((diffC > 0 ? stepMag : (256 - stepMag)) & 0xFF);
                    sweepRows.Add(((byte)(ticksR & 0xFF), deltaB));
                    reachedC = fromC + (diffC > 0 ? ticksR * stepMag : -ticksR * stepMag);
                }
                else if (msScale < 1.0)
                {
                    int ticks1x = absDiff >= 9 ? 3 : 2;
                    int ticksR = Math.Max(1, MusicMath.RoundToInt(ticks1x * msScale));
                    int stepMag = Math.Max(1, Math.Min(127, absDiff / ticksR));
                    byte deltaB = (byte)((diffC > 0 ? stepMag : (256 - stepMag)) & 0xFF);
                    sweepRows.Add(((byte)(ticksR & 0xFF), deltaB));
                    reachedC = fromC + (diffC > 0 ? ticksR * stepMag : -ticksR * stepMag);
                }
                else
                {
                    int targetTicks = Math.Max(1, Math.Min(127, MusicMath.RoundToInt(0.080 * GmPrograms.PalFps * msScale)));
                    double durStep1Ms = absDiff * (1000.0 / (GmPrograms.PalFps * msScale));
                    if (absDiff >= targetTicks)
                    {
                        int stepMag = Math.Max(1, Math.Min(127, MusicMath.RoundToInt(absDiff / (double)targetTicks)));
                        int ticksR = Math.Max(1, Math.Min(127, absDiff / stepMag));
                        byte deltaB = (byte)((diffC > 0 ? stepMag : (256 - stepMag)) & 0xFF);
                        sweepRows.Add(((byte)(ticksR & 0xFF), deltaB));
                        reachedC = fromC + (diffC > 0 ? ticksR * stepMag : -ticksR * stepMag);
                    }
                    else if (durStep1Ms >= 40.0 || ftLRef.Count >= 200)
                    {
                        int ticksR = Math.Min(127, absDiff);
                        byte deltaB = (byte)(diffC > 0 ? 1 : 255);
                        sweepRows.Add(((byte)(ticksR & 0xFF), deltaB));
                        reachedC = fromC + (diffC > 0 ? ticksR : -ticksR);
                    }
                    else
                    {
                        int goalTicks = Math.Max(absDiff, Math.Min(127, MusicMath.RoundToInt(0.060 * GmPrograms.PalFps * msScale)));
                        int nSegs = Math.Min(absDiff, 3);
                        int baseS = absDiff / nSegs;
                        int remS = absDiff % nSegs;
                        int totalHold = Math.Max(0, goalTicks - absDiff);
                        int nHolds = Math.Max(1, nSegs - 1);
                        int baseH = totalHold / nHolds;
                        int remH = totalHold % nHolds;
                        byte delta1 = (byte)(diffC > 0 ? 1 : 255);
                        for (int si = 0; si < nSegs; si++)
                        {
                            int cs = baseS + (si < remS ? 1 : 0);
                            if (cs > 0)
                                sweepRows.Add(((byte)(cs & 0xFF), delta1));
                            if (si < nSegs - 1)
                            {
                                int ch = baseH + (si < remH ? 1 : 0);
                                if (ch > 0)
                                    sweepRows.Add(((byte)(Math.Min(127, ch) & 0xFF), 0x00));
                            }
                        }
                        reachedC = targetC;
                    }
                }

                if (reachedC != targetC)
                    sweepRows.Add((0x00, (byte)(targetC & 0xFF)));

                string sweepKey = string.Join(";", sweepRows.Select(x => $"{x.L:X2}:{x.R:X2}"));
                var ck = (fromC, sweepKey, loopDst);
                if (ftBreathCache.TryGetValue(ck, out int cached))
                    return cached;
                if (ftLRef.Count + sweepRows.Count + 2 >= 252)
                    return 0;

                int bPtr = ftLRef.Count + 1;
                ftLRef.Add(0x00);
                ftRRef.Add((byte)(fromC & 0xFF));
                foreach (var (swL, swR) in sweepRows)
                {
                    ftLRef.Add(swL);
                    ftRRef.Add(swR);
                }
                ftLRef.Add(Gt2Constants.TableEndJump);
                ftRRef.Add((byte)(loopDst & 0xFF));
                ftBreathCache[ck] = bPtr;
                return bPtr;
            }

            int prevBBase = totalRows > 0 ? secFpByRow[0] : 0;
            var initInfoB = prevBBase > 0 ? ParseFtProg(prevBBase) : null;
            int curBC = initInfoB is not null ? initInfoB.Cutoff : -1;
            int lastBR = -24;

            for (int r = 8; r < totalRows - 8; r++)
            {
                int baseFp = secFpByRow[r];
                if (baseFp <= 0)
                {
                    prevBBase = 0;
                    curBC = -1;
                    continue;
                }
                var infoCur = ParseFtProg(baseFp);
                if (infoCur is null || infoCur.Mode is not (Gt2Constants.FilterLp or Gt2Constants.FilterLpBp))
                {
                    prevBBase = baseFp;
                    curBC = -1;
                    continue;
                }
                int baseC = infoCur.Cutoff;
                int baseRes = 0;
                if (baseFp != prevBBase || curBC < 0)
                {
                    if (baseFp != prevBBase && prevBBase > 0 && curBC >= 0 && secTransRows.Contains(r))
                    {
                        var prevInfoTr = ParseFtProg(prevBBase);
                        if (prevInfoTr is not null && curBC != prevInfoTr.SteadyCutoff)
                        {
                            int liveFadeFp = GetOrBuildFadeFp(prevBBase, baseFp, curBC);
                            if (liveFadeFp > 0)
                            {
                                foreach (int cTr in chipChArr)
                                {
                                    if (chRows[cTr][r].Cmd == Gt2Constants.CmdSetFilterPtr)
                                    {
                                        chRows[cTr][r].Data = (byte)liveFadeFp;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                    prevBBase = baseFp;
                    curBC = baseC;
                }

                if (r - lastBR < Math.Max(16, barRows) || secTransRows.Any(trR => Math.Abs(r - trR) < 8))
                    continue;

                int halfW = Math.Max(4, barRows / 2);
                int wStart = Math.Max(0, r - halfW);
                int wEnd = Math.Min(totalRows, r + halfW + 1);
                double sumWin = 0.0;
                int cntWin = 0;
                for (int k = wStart; k < wEnd; k++)
                {
                    if (rowMelDyn[k] is { } dVal)
                    {
                        sumWin += dVal;
                        cntWin++;
                    }
                }
                if (cntWin == 0)
                    continue;

                double dAvg = sumWin / cntWin;
                double secMed = secMedDyn.GetValueOrDefault(getSecIdFn(r), dAvg);
                double dRel = dAvg - secMed;
                int wantStep = dRel >= 0.16 ? 2 : (dRel >= 0.09 ? 1 : (dRel <= -0.10 ? -1 : 0));
                if (baseRes >= 5)
                    wantStep = 0;

                int localStep, effMinC;
                if (is6581F)
                {
                    localStep = baseRes >= 4 ? stepSzF / 2 : stepSzF;
                    effMinC = Math.Min(minCF, baseC);
                }
                else
                {
                    localStep = Math.Max(1, Math.Min(stepSzF, MusicMath.RoundToInt(baseC * (baseRes >= 4 ? 0.06 : 0.10))));
                    effMinC = Math.Min(baseC, Math.Max(minCF, MusicMath.RoundToInt(baseC * 0.85)));
                }
                int effMaxC = Math.Max(maxCF, baseC);
                int targetC = Math.Max(effMinC, Math.Min(effMaxC, baseC + wantStep * localStep));
                if (targetC == curBC)
                    continue;

                int targetFp = GetBreathFp(baseFp, curBC, targetC);
                if (targetFp <= 0)
                    continue;

                var chOrder = chipRevTuple.OrderBy(ck => (chRows[ck][r].Note >= Gt2Constants.NoteMin && chRows[ck][r].Note <= Gt2Constants.NoteMax) ? 1 : 0);
                foreach (int cFp in chOrder)
                {
                    if (chRows[cFp][r].Cmd == Gt2Constants.CmdNone && !StartsPerNoteFilter(cFp, r))
                    {
                        chRows[cFp][r].Cmd = Gt2Constants.CmdSetFilterPtr;
                        chRows[cFp][r].Data = (byte)targetFp;
                        curBC = targetC;
                        lastBR = r;
                        breathRows.Add(r);
                        break;
                    }
                }
            }
        }

        if (hasAnyFp && totalRows >= 8 && ftLRef.Count < 235)
        {
            var ftRouteCache = new Dictionary<(int Mode, int NewResMask, int LoopDst), int>();
            var ftPluckCache = new Dictionary<(int StartC, int TicksP, byte DeltaP, int SnapC, int LoopDst), int>();

            int GetLoopDst(int baseFp)
            {
                if (baseFp < ftLRef.Count && ftLRef[baseFp] == 0x00)
                    return (baseFp + 1 < ftLRef.Count && ftLRef[baseFp + 1] != Gt2Constants.TableEndJump) ? (baseFp + 2) : 0;
                return baseFp;
            }

            int GetRouteFp(int baseFp, int newMask)
            {
                var infoR = ParseFtProg(baseFp);
                if (infoR is null)
                    return 0;
                int loopDst = GetLoopDst(baseFp);
                int newResMask = (infoR.ResMask & 0xF0) | (newMask & 0x07);
                var ck = (infoR.Mode, newResMask, loopDst);
                if (ftRouteCache.TryGetValue(ck, out int cached))
                    return cached;
                if (ftLRef.Count >= 245)
                    return 0;
                int rPtr = ftLRef.Count + 1;
                ftLRef.Add((byte)(infoR.Mode & 0xFF)); ftLRef.Add(Gt2Constants.TableEndJump);
                ftRRef.Add((byte)(newResMask & 0xFF)); ftRRef.Add((byte)(loopDst & 0xFF));
                ftRouteCache[ck] = rPtr;
                return rPtr;
            }

            int GetPluckFp(int baseFp, int baseC, int effMaxC)
            {
                var infoP = ParseFtProg(baseFp);
                if (infoP is null || infoP.Mode is not (Gt2Constants.FilterLp or Gt2Constants.FilterLpBp))
                    return 0;
                int startC = Math.Min(effMaxC, baseC + 18);
                int diffP = startC - baseC;
                if (diffP < 6)
                    return 0;
                int loopDst = GetLoopDst(baseFp);
                int ticksTarget = Math.Max(1, Math.Min(127, MusicMath.RoundToInt(3.0 * msScale)));
                int ticksP, stepP;
                if (msScale == 1.0)
                {
                    ticksP = 3;
                    stepP = Math.Max(1, diffP / ticksP);
                }
                else if (msScale > 1.0)
                {
                    if (diffP <= ticksTarget * 1.5)
                    {
                        stepP = 1;
                        ticksP = Math.Min(127, diffP);
                    }
                    else
                    {
                        stepP = Math.Max(1, Math.Min(127, MusicMath.RoundToInt(diffP / (double)ticksTarget)));
                        ticksP = Math.Max(1, Math.Min(127, diffP / stepP));
                    }
                }
                else
                {
                    ticksP = ticksTarget;
                    stepP = Math.Max(1, Math.Min(127, diffP / ticksP));
                }

                byte deltaP = (byte)((256 - stepP) & 0xFF);
                int reachedP = startC - ticksP * stepP;
                bool needSnap = reachedP != baseC;
                var ck = (startC, ticksP, deltaP, needSnap ? baseC : -1, loopDst);
                if (ftPluckCache.TryGetValue(ck, out int cached))
                    return cached;
                if (ftLRef.Count + (needSnap ? 4 : 3) >= 250)
                    return 0;

                int pPtr = ftLRef.Count + 1;
                ftLRef.Add(0x00); ftLRef.Add((byte)(ticksP & 0xFF));
                ftRRef.Add((byte)(startC & 0xFF)); ftRRef.Add(deltaP);
                if (needSnap)
                {
                    ftLRef.Add(0x00);
                    ftRRef.Add((byte)(baseC & 0xFF));
                }
                ftLRef.Add(Gt2Constants.TableEndJump);
                ftRRef.Add((byte)(loopDst & 0xFF));
                ftPluckCache[ck] = pPtr;
                return pPtr;
            }

            var activeMaskByRow = new int[totalRows];
            for (int r = 0; r < totalRows; r++)
            {
                int mask = 0;
                for (int idxL = 0; idxL < 3; idxL++)
                {
                    int cm = chipChArr[idxL];
                    var evM = chActiveEv[cm][r];
                    if (evM is not null && !GetExtraBool(evM, "is_reverb_echo"))
                        mask |= (1 << idxL);
                }
                activeMaskByRow[r] = mask;
            }

            var effectiveFpByRow = (int[])secFpByRow.Clone();
            int? overriddenMask = null;
            int lastRouteBase = -1;
            for (int r = 0; r < totalRows; r++)
            {
                int baseFp = secFpByRow[r];
                if (baseFp <= 0)
                {
                    overriddenMask = null;
                    lastRouteBase = -1;
                    continue;
                }
                var infoM = ParseFtProg(baseFp);
                if (infoM is null)
                    continue;
                if (baseFp != lastRouteBase)
                {
                    overriddenMask = null;
                    lastRouteBase = baseFp;
                }
                int baseMask = infoM.ResMask & 0x07;
                int actM = activeMaskByRow[r];
                if (secTransRows.Any(trR => Math.Abs(r - trR) < 4))
                    continue;

                if (overriddenMask is null)
                {
                    if (actM != 0 && (actM & baseMask) == 0)
                    {
                        int wEnd = Math.Min(totalRows, r + 16);
                        bool allExposed = (wEnd - r) >= 16;
                        if (allExposed)
                        {
                            for (int k = r; k < wEnd; k++)
                            {
                                if (activeMaskByRow[k] == 0 || (activeMaskByRow[k] & baseMask) != 0)
                                {
                                    allExposed = false;
                                    break;
                                }
                            }
                        }
                        if (allExposed)
                        {
                            int needMask = baseMask | actM;
                            int routeFp = GetRouteFp(baseFp, needMask);
                            if (routeFp > 0)
                            {
                                foreach (int cFp in chipRevTuple.OrderBy(ck => (chRows[ck][r].Note >= Gt2Constants.NoteMin && chRows[ck][r].Note <= Gt2Constants.NoteMax) ? 1 : 0))
                                {
                                    if (chRows[cFp][r].Cmd == Gt2Constants.CmdNone && !StartsPerNoteFilter(cFp, r))
                                    {
                                        chRows[cFp][r].Cmd = Gt2Constants.CmdSetFilterPtr;
                                        chRows[cFp][r].Data = (byte)routeFp;
                                        overriddenMask = needMask;
                                        for (int rk = r; rk < totalRows; rk++)
                                        {
                                            if (secFpByRow[rk] != baseFp)
                                                break;
                                            effectiveFpByRow[rk] = routeFp;
                                        }
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
                else
                {
                    if (actM != 0 && (actM & baseMask) != 0)
                    {
                        foreach (int cFp in chipRevTuple.OrderBy(ck => (chRows[ck][r].Note >= Gt2Constants.NoteMin && chRows[ck][r].Note <= Gt2Constants.NoteMax) ? 1 : 0))
                        {
                            if (chRows[cFp][r].Cmd == Gt2Constants.CmdNone && !StartsPerNoteFilter(cFp, r))
                            {
                                chRows[cFp][r].Cmd = Gt2Constants.CmdSetFilterPtr;
                                chRows[cFp][r].Data = (byte)baseFp;
                                overriddenMask = null;
                                for (int rk = r; rk < totalRows; rk++)
                                {
                                    if (secFpByRow[rk] != baseFp)
                                        break;
                                    effectiveFpByRow[rk] = baseFp;
                                }
                                break;
                            }
                        }
                    }
                }
            }

            if (secFtMap is null)
            {
                bool is6581P = string.Equals(sidModel, "6581", StringComparison.Ordinal);
                int maxCP = is6581P ? 0xEC : 0xE4;
                int lastPluckR = -16;
                for (int r = 0; r < totalRows; r++)
                {
                    if (chRows[c2][r].Note < Gt2Constants.NoteMin || chRows[c2][r].Note > Gt2Constants.NoteMax)
                        continue;
                    if (StartsPerNoteFilter(c2, r))
                        continue;
                    if (r - lastPluckR < 6 ||
                        breathRows.Any(br => Math.Abs(r - br) < 12) ||
                        secTransRows.Any(trR => Math.Abs(r - trR) < 4))
                        continue;
                    int baseFp = effectiveFpByRow[r];
                    if (baseFp <= 0)
                        continue;
                    var infoP = ParseFtProg(baseFp);
                    if (infoP is null || infoP.Mode is not (Gt2Constants.FilterLp or Gt2Constants.FilterLpBp))
                        continue;
                    var ev2P = chActiveEv[c2][r];
                    if (ev2P is null || GetExtraBool(ev2P, "is_reverb_echo") || GetExtraBool(ev2P, "is_drum"))
                        continue;
                    int effMaskP = infoP.ResMask & 0x07;
                    if ((effMaskP & 0x04) == 0)
                        continue;
                    bool bassOwnsFilter = effMaskP == 0x04;
                    bool melSilent = chActiveEv[c0][r] is null &&
                                     chActiveEv[c1][r] is null &&
                                     !(chRows[c0][r].Note >= Gt2Constants.NoteMin && chRows[c0][r].Note <= Gt2Constants.NoteMax) &&
                                     !(chRows[c1][r].Note >= Gt2Constants.NoteMin && chRows[c1][r].Note <= Gt2Constants.NoteMax);
                    bool exposedBassAccent = ev2P.Dyn >= 0.80 && melSilent;
                    if (!(bassOwnsFilter || exposedBassAccent))
                        continue;
                    int pluckFp = GetPluckFp(baseFp, infoP.Cutoff, Math.Max(maxCP, infoP.Cutoff));
                    if (pluckFp <= 0)
                        continue;
                    foreach (int cFp in chipRevTuple)
                    {
                        if (chRows[cFp][r].Cmd == Gt2Constants.CmdNone && !StartsPerNoteFilter(cFp, r))
                        {
                            chRows[cFp][r].Cmd = Gt2Constants.CmdSetFilterPtr;
                            chRows[cFp][r].Data = (byte)pluckFp;
                            lastPluckR = r;
                            break;
                        }
                    }
                }
            }
        }

        // Ensure Row 0 has up to TWO free FX slots so 0x0A, 0x0F, and 0x0D can all fire on Row 0:
        if (totalRows > 0)
        {
            foreach (int cBake in new[] { c0, c2, c1 })
            {
                if (chipChArr.Count(c => chRows[c][0].Cmd == Gt2Constants.CmdNone) >= 2)
                    break;
                if (chRows[cBake][0].Cmd == Gt2Constants.CmdSetSr && chRows[cBake][0].Inst > 0)
                {
                    var usedSetB = new HashSet<int>();
                    foreach (var chX in chRows)
                        foreach (var rx in chX)
                            if (rx.Inst > 0) usedSetB.Add(rx.Inst);
                    if (usedSetB.Count < Gt2MaxInstruments)
                    {
                        byte srArg = chRows[cBake][0].Data;
                        var cloneIns = instruments[chRows[cBake][0].Inst - 1].Clone();
                        cloneIns.Id = instruments.Count + 1;
                        cloneIns.Sr = srArg;
                        instruments.Add(cloneIns);
                        chRows[cBake][0].Inst = (byte)cloneIns.Id;
                        chRows[cBake][0].Cmd = Gt2Constants.CmdNone;
                        chRows[cBake][0].Data = 0;
                    }
                }
            }
        }
    }
}
