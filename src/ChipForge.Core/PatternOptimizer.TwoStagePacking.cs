namespace ChipForge.Core;

public static partial class PatternOptimizer
{
    private static int RunBondedPairConsolidation(
        List<List<TrackerRow>> patterns,
        List<List<(int Pid, int Transp)>> chOrders)
    {
        while (true)
        {
            var nextMap = new Dictionary<int, HashSet<int>>();
            var prevMap = new Dictionary<int, HashSet<int>>();

            static void AddEdge(Dictionary<int, HashSet<int>> map, int key, int val)
            {
                if (!map.TryGetValue(key, out var set))
                {
                    set = [];
                    map[key] = set;
                }
                set.Add(val);
            }

            for (int ch = 0; ch < chOrders.Count; ch++)
            {
                var ord = chOrders[ch];
                if (ord.Count > 0)
                {
                    AddEdge(prevMap, ord[0].Pid, -1);
                    AddEdge(nextMap, ord[^1].Pid, -1);
                }
                for (int i = 0; i < ord.Count - 1; i++)
                {
                    var (a, ta) = ord[i];
                    var (b, tb) = ord[i + 1];
                    if (ta == tb)
                    {
                        AddEdge(nextMap, a, b);
                        AddEdge(prevMap, b, a);
                    }
                    else
                    {
                        AddEdge(nextMap, a, -1);
                        AddEdge(prevMap, b, -1);
                    }
                }
            }

            var mergePairs = new Dictionary<(int A, int B), int>();
            var usedInPass = new HashSet<int>();
            foreach (var (a, bSet) in nextMap)
            {
                if (usedInPass.Contains(a) || bSet.Count != 1)
                    continue;
                int b = bSet.First();
                if (b >= 0 && !usedInPass.Contains(b) && prevMap.TryGetValue(b, out var pSet) && pSet.Count == 1 && a != b)
                {
                    if (patterns[a].Count + patterns[b].Count <= 128)
                    {
                        var abData = new List<TrackerRow>(patterns[a].Count + patterns[b].Count);
                        abData.AddRange(patterns[a]);
                        abData.AddRange(patterns[b]);
                        if (EstimateGt2PackedBytes(abData) <= 240)
                        {
                            int newAbId = patterns.Count;
                            patterns.Add(abData);
                            mergePairs[(a, b)] = newAbId;
                            usedInPass.Add(a);
                            usedInPass.Add(b);
                        }
                    }
                }
            }

            if (mergePairs.Count == 0)
                break;

            for (int ch = 0; ch < chOrders.Count; ch++)
            {
                var newOrd = new List<(int Pid, int Transp)>();
                var ordC = chOrders[ch];
                int nOc = ordC.Count;
                int i = 0;
                while (i < nOc)
                {
                    if (i + 1 < nOc && ordC[i].Transp == ordC[i + 1].Transp &&
                        mergePairs.TryGetValue((ordC[i].Pid, ordC[i + 1].Pid), out int nid))
                    {
                        newOrd.Add((nid, ordC[i].Transp));
                        i += 2;
                        continue;
                    }
                    newOrd.Add(ordC[i]);
                    i++;
                }
                chOrders[ch] = newOrd;
            }
        }
        return patterns.Count;
    }

    private static (List<List<TrackerRow>> Patterns, List<List<(int Pid, int Transp)>> ChOrders, HashSet<int> UsedPats, int AvgPatLen, double Cost)?
        TryOptimizeTwoStage(
            List<List<TrackerRow>> workRows,
            int totalRows,
            TranspositionContext tCtx)
    {
        int numCh2s = workRows.Count;
        var rowTuples = new TrackerRow[numCh2s][];
        var carriedAt = new int[numCh2s][];
        for (int ch = 0; ch < numCh2s; ch++)
        {
            rowTuples[ch] = new TrackerRow[totalRows];
            carriedAt[ch] = new int[totalRows];
            int curCi = 0;
            for (int r = 0; r < totalRows; r++)
            {
                rowTuples[ch][r] = workRows[ch][r];
                carriedAt[ch][r] = curCi;
                if (workRows[ch][r].Inst > 0)
                    curCi = workRows[ch][r].Inst;
            }
        }

        var patterns2s = new List<List<TrackerRow>>();
        var patCache2s = new Dictionary<RowSeqKey, int>();
        var canonCache2s = new Dictionary<CanonSeqKey, (int BasePid, int BaseP0, int BaseWtRel)>();
        var chSegs = new List<(int StartR, int EndR, int Pid, int Transp)>[numCh2s];
        var claimed = new bool[numCh2s][];
        for (int ch = 0; ch < numCh2s; ch++)
        {
            chSegs[ch] = [];
            claimed[ch] = new bool[totalRows];
        }

        (int Pid, int Transp) GetOrAddPat2s(TrackerRow[] patData, int cInst = 0)
        {
            var patKey = new RowSeqKey(patData);
            if (patCache2s.TryGetValue(patKey, out int existingPid))
                return (existingPid, 0);

            var ct = tCtx.CanTransposePat(patData, cInst);
            if (ct is { } ctVal && canonCache2s.TryGetValue(ctVal.CanonRows, out var cEntry))
            {
                int diffT = ctVal.P0 - cEntry.BaseP0;
                int effWtR = Math.Max(ctVal.MaxWtRel, cEntry.BaseWtRel);
                if (diffT is >= -16 and <= 14 && (ctVal.MinIdx + diffT) >= 0 && (ctVal.MaxIdx + diffT + effWtR) <= 95)
                    return (cEntry.BasePid, diffT);
            }

            int newPid = patterns2s.Count;
            patCache2s[patKey] = newPid;
            patterns2s.Add([.. patData]);
            if (ct is { } ctVal2 && !canonCache2s.ContainsKey(ctVal2.CanonRows))
                canonCache2s[ctVal2.CanonRows] = (newPid, ctVal2.P0, ctVal2.MaxWtRel);
            return (newPid, 0);
        }

        // Stage 1a: Global Silence RLE for contiguous silent spans >= 16 rows
        TrackerRow emptyRow = TrackerRow.Empty;
        static bool IsEmptyRow(TrackerRow r) => r.Note == 0xBD && r.Inst == 0 && r.Cmd == 0 && r.Data == 0;
        for (int ch = 0; ch < numCh2s; ch++)
        {
            int r = 0;
            while (r < totalRows)
            {
                if (IsEmptyRow(rowTuples[ch][r]))
                {
                    int rEnd = r + 1;
                    while (rEnd < totalRows && IsEmptyRow(rowTuples[ch][rEnd]))
                        rEnd++;
                    if (rEnd - r >= 16)
                    {
                        int posS = r;
                        foreach (int blkL in new[] { 128, 64, 32, 16 })
                        {
                            while ((rEnd - posS) >= blkL)
                            {
                                var emptyPat = new TrackerRow[blkL];
                                Array.Fill(emptyPat, emptyRow);
                                var (pidE, _) = GetOrAddPat2s(emptyPat, 0);
                                chSegs[ch].Add((posS, posS + blkL, pidE, 0));
                                for (int kC = posS; kC < posS + blkL; kC++)
                                    claimed[ch][kC] = true;
                                posS += blkL;
                            }
                        }
                    }
                    r = rEnd;
                }
                else
                {
                    r++;
                }
            }
        }

        List<(int S0, int S1)> UncoveredSpans(int chIdx)
        {
            var spans = new List<(int, int)>();
            int r = 0;
            while (r < totalRows)
            {
                if (!claimed[chIdx][r])
                {
                    int s0 = r;
                    while (r < totalRows && !claimed[chIdx][r])
                        r++;
                    spans.Add((s0, r));
                }
                else
                {
                    r++;
                }
            }
            return spans;
        }

        // Stage 1b: Phase-Independent Global Repetition Mining
        int[] motifLens2s = totalRows > 4000
            ? [64, 48, 32, 24, 16]
            : [64, 48, 32, 24, 16, 12, 8];

        foreach (int motifLen in motifLens2s)
        {
            int stride = (totalRows > 4000 && motifLen >= 24) ? 8 : (motifLen >= 16 ? 4 : 2);
            MineExactMotifs(numCh2s, motifLen, stride, rowTuples, carriedAt, claimed, chSegs, UncoveredSpans, GetOrAddPat2s);

            if (motifLen >= 12)
                MineTransposedMotifs(numCh2s, motifLen, stride, rowTuples, carriedAt, claimed, chSegs, canonCache2s, tCtx, UncoveredSpans, GetOrAddPat2s);
        }

        // Stage 2: Channel-Independent Maximal Greedy Packing of remaining unique spans
        for (int ch = 0; ch < numCh2s; ch++)
        {
            foreach (var (s0, s1) in UncoveredSpans(ch))
            {
                int posU = s0;
                while (posU < s1)
                {
                    int rem = s1 - posU;
                    int hiL = Math.Min(128, rem);
                    var candSl = new TrackerRow[hiL];
                    Array.Copy(rowTuples[ch], posU, candSl, 0, hiL);
                    int bestL;
                    if (EstimateGt2PackedBytes(candSl) <= 250)
                    {
                        bestL = hiL;
                    }
                    else
                    {
                        int loB = 1;
                        int hiB = hiL;
                        bestL = 1;
                        while (loB <= hiB)
                        {
                            int midB = (loB + hiB) / 2;
                            var testSlice = new ArraySegment<TrackerRow>(rowTuples[ch], posU, midB);
                            if (EstimateGt2PackedBytes(testSlice) <= 250)
                            {
                                bestL = midB;
                                loB = midB + 1;
                            }
                            else
                            {
                                hiB = midB - 1;
                            }
                        }
                        candSl = new TrackerRow[bestL];
                        Array.Copy(rowTuples[ch], posU, candSl, 0, bestL);
                    }
                    var (pidU, trU) = GetOrAddPat2s(candSl, carriedAt[ch][posU]);
                    chSegs[ch].Add((posU, posU + bestL, pidU, trU));
                    posU += bestL;
                }
            }
        }

        // Assemble per-channel orderlists in chronological order
        var chOrders2s = new List<List<(int Pid, int Transp)>>(numCh2s);
        for (int ch = 0; ch < numCh2s; ch++)
        {
            chSegs[ch].Sort((a, b) => a.StartR.CompareTo(b.StartR));
            chOrders2s.Add(chSegs[ch].Select(x => (x.Pid, x.Transp)).ToList());
        }

        // Stage 3: Bonded Pair Consolidation on the 2-stage result
        RunBondedPairConsolidation(patterns2s, chOrders2s);

        if (TryEvaluateConfiguration(patterns2s, chOrders2s, numCh2s, out var usedPats2s, out double cost2s))
        {
            int sumRows = usedPats2s.Sum(pid => patterns2s[pid].Count);
            int avgLen = MusicMath.RoundToInt(sumRows / (double)Math.Max(1, usedPats2s.Count));
            return (patterns2s, chOrders2s, usedPats2s, avgLen, cost2s);
        }

        return null;
    }

    private static void MineExactMotifs(
        int numCh,
        int motifLen,
        int stride,
        TrackerRow[][] rowTuples,
        int[][] carriedAt,
        bool[][] claimed,
        List<(int StartR, int EndR, int Pid, int Transp)>[] chSegs,
        Func<int, List<(int S0, int S1)>> uncoveredSpans,
        Func<TrackerRow[], int, (int Pid, int Transp)> getOrAddPat)
    {
        var exactOcc = new Dictionary<RowSeqKey, List<(int Ch, int Pos)>>();
        for (int ch = 0; ch < numCh; ch++)
        {
            foreach (var (s0, s1) in uncoveredSpans(ch))
            {
                if ((s1 - s0) < motifLen)
                    continue;
                int posM = s0;
                while (posM + motifLen <= s1)
                {
                    var sl = new TrackerRow[motifLen];
                    Array.Copy(rowTuples[ch], posM, sl, 0, motifLen);
                    var slKey = new RowSeqKey(sl);
                    if (!exactOcc.TryGetValue(slKey, out var list))
                    {
                        list = [];
                        exactOcc[slKey] = list;
                    }
                    list.Add((ch, posM));
                    posM += stride;
                }
            }
        }

        var repMotifs = exactOcc
            .Where(kv => kv.Value.Count >= 2 && EstimateGt2PackedBytes(kv.Key.Rows) <= 250)
            .OrderByDescending(kv => (kv.Value.Count - 1) * motifLen)
            .ThenBy(kv => kv.Value[0].Ch)
            .ThenBy(kv => kv.Value[0].Pos)
            .ToList();

        foreach (var (slKey, occs) in repMotifs)
        {
            var validOccs = new List<(int Ch, int Pos)>();
            foreach (var (chO, rO) in occs)
            {
                if (IsRangeClaimedOrOverlapping(claimed, chO, rO, motifLen, validOccs))
                    continue;
                validOccs.Add((chO, rO));
            }

            if (validOccs.Count >= 2)
            {
                var (pidM, trM) = getOrAddPat(slKey.Rows, carriedAt[validOccs[0].Ch][validOccs[0].Pos]);
                foreach (var (chO, rO) in validOccs)
                {
                    chSegs[chO].Add((rO, rO + motifLen, pidM, trM));
                    for (int kC = rO; kC < rO + motifLen; kC++)
                        claimed[chO][kC] = true;
                }
            }
        }
    }

    private static void MineTransposedMotifs(
        int numCh,
        int motifLen,
        int stride,
        TrackerRow[][] rowTuples,
        int[][] carriedAt,
        bool[][] claimed,
        List<(int StartR, int EndR, int Pid, int Transp)>[] chSegs,
        Dictionary<CanonSeqKey, (int BasePid, int BaseP0, int BaseWtRel)> canonCache,
        TranspositionContext tCtx,
        Func<int, List<(int S0, int S1)>> uncoveredSpans,
        Func<TrackerRow[], int, (int Pid, int Transp)> getOrAddPat)
    {
        var transOcc = new Dictionary<CanonSeqKey, List<(int Ch, int Pos, int P0, TrackerRow[] Sl)>>();
        for (int ch = 0; ch < numCh; ch++)
        {
            foreach (var (s0, s1) in uncoveredSpans(ch))
            {
                if ((s1 - s0) < motifLen)
                    continue;
                int posM = s0;
                while (posM + motifLen <= s1)
                {
                    var sl = new TrackerRow[motifLen];
                    Array.Copy(rowTuples[ch], posM, sl, 0, motifLen);
                    var ct = tCtx.CanTransposePat(sl, carriedAt[ch][posM]);
                    if (ct is { } ctVal)
                    {
                        if (!transOcc.TryGetValue(ctVal.CanonRows, out var list))
                        {
                            list = [];
                            transOcc[ctVal.CanonRows] = list;
                        }
                        list.Add((ch, posM, ctVal.P0, sl));
                    }
                    posM += stride;
                }
            }
        }

        var repTrans = transOcc
            .Where(kv => kv.Value.Count >= 2 && EstimateGt2PackedBytes(kv.Value[0].Sl) <= 250)
            .OrderByDescending(kv => (kv.Value.Count - 1) * motifLen)
            .ThenBy(kv => kv.Value[0].Ch)
            .ThenBy(kv => kv.Value[0].Pos)
            .ToList();

        foreach (var (canon, occs) in repTrans)
        {
            bool hasExistingBase = canonCache.TryGetValue(canon, out var existingBase);
            int? baseP0T = hasExistingBase ? existingBase.BaseP0 : null;
            var validT = new List<(int Ch, int Pos, int DiffT, TrackerRow[] Sl)>();

            foreach (var (chO, rO, p0O, slO) in occs)
            {
                if (IsRangeClaimedOrOverlapping(claimed, chO, rO, motifLen, validT))
                    continue;

                int refP0 = baseP0T ?? p0O;
                int diffT = p0O - refP0;
                if (diffT is >= -16 and <= 14)
                {
                    baseP0T ??= p0O;
                    validT.Add((chO, rO, diffT, slO));
                }
            }

            if (validT.Count >= 2)
            {
                int pidT;
                if (hasExistingBase)
                {
                    pidT = existingBase.BasePid;
                }
                else
                {
                    var (ch0, r0, _, sl0) = validT[0];
                    int tr0;
                    (pidT, tr0) = getOrAddPat(sl0, carriedAt[ch0][r0]);
                    if (tr0 != 0)
                    {
                        validT = validT
                            .Where(x => (x.DiffT + tr0) is >= -16 and <= 14)
                            .Select(x => (x.Ch, x.Pos, x.DiffT + tr0, x.Sl))
                            .ToList();
                        if (validT.Count < 2)
                            continue;
                    }
                }

                foreach (var (chO, rO, diffT, _) in validT)
                {
                    chSegs[chO].Add((rO, rO + motifLen, pidT, diffT));
                    for (int kC = rO; kC < rO + motifLen; kC++)
                        claimed[chO][kC] = true;
                }
            }
        }
    }

    private static bool IsRangeClaimedOrOverlapping(
        bool[][] claimed,
        int chO,
        int rO,
        int motifLen,
        List<(int Ch, int Pos)> validOccs)
    {
        for (int k = rO; k < rO + motifLen; k++)
        {
            if (claimed[chO][k])
                return true;
        }
        foreach (var (vc, vr) in validOccs)
        {
            if (chO == vc && !(rO + motifLen <= vr || rO >= vr + motifLen))
                return true;
        }
        return false;
    }

    private static bool IsRangeClaimedOrOverlapping(
        bool[][] claimed,
        int chO,
        int rO,
        int motifLen,
        List<(int Ch, int Pos, int DiffT, TrackerRow[] Sl)> validOccs)
    {
        for (int k = rO; k < rO + motifLen; k++)
        {
            if (claimed[chO][k])
                return true;
        }
        foreach (var (vc, vr, _, _) in validOccs)
        {
            if (chO == vc && !(rO + motifLen <= vr || rO >= vr + motifLen))
                return true;
        }
        return false;
    }
}
