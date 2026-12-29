namespace ChipForge.Core;

/// <summary>
/// Adaptive Multi-Pass Pattern &amp; Orderlist Optimizer for GoatTracker 2 (1-, 2-, and 3-SID).
/// </summary>
public static partial class PatternOptimizer
{
    private sealed class RowSeqKey : IEquatable<RowSeqKey>
    {
        public readonly TrackerRow[] Rows;
        private readonly int _hash;

        public RowSeqKey(TrackerRow[] rows)
        {
            Rows = rows;
            var hc = new HashCode();
            for (int i = 0; i < rows.Length; i++)
            {
                TrackerRow r = rows[i];
                hc.Add(r.Note);
                hc.Add(r.Inst);
                hc.Add(r.Cmd);
                hc.Add(r.Data);
            }
            _hash = hc.ToHashCode();
        }

        public bool Equals(RowSeqKey? other)
        {
            if (other is null || Rows.Length != other.Rows.Length || _hash != other._hash)
                return false;
            for (int i = 0; i < Rows.Length; i++)
            {
                TrackerRow a = Rows[i];
                TrackerRow b = other.Rows[i];
                if (a.Note != b.Note || a.Inst != b.Inst || a.Cmd != b.Cmd || a.Data != b.Data)
                    return false;
            }
            return true;
        }

        public override bool Equals(object? obj) => obj is RowSeqKey other && Equals(other);
        public override int GetHashCode() => _hash;
    }

    private readonly record struct CanonRow(int NoteOrDelta, byte Inst, byte Cmd, byte Data);

    private sealed class CanonSeqKey : IEquatable<CanonSeqKey>
    {
        public readonly CanonRow[] Rows;
        private readonly int _hash;

        public CanonSeqKey(CanonRow[] rows)
        {
            Rows = rows;
            var hc = new HashCode();
            for (int i = 0; i < rows.Length; i++)
            {
                CanonRow r = rows[i];
                hc.Add(r.NoteOrDelta);
                hc.Add(r.Inst);
                hc.Add(r.Cmd);
                hc.Add(r.Data);
            }
            _hash = hc.ToHashCode();
        }

        public bool Equals(CanonSeqKey? other)
        {
            if (other is null || Rows.Length != other.Rows.Length || _hash != other._hash)
                return false;
            for (int i = 0; i < Rows.Length; i++)
            {
                if (Rows[i] != other.Rows[i])
                    return false;
            }
            return true;
        }

        public override bool Equals(object? obj) => obj is CanonSeqKey other && Equals(other);
        public override int GetHashCode() => _hash;
    }

    private sealed class TranspositionContext
    {
        public readonly Dictionary<int, InstrumentDef> InstById = [];
        public readonly Dictionary<int, int> InstMaxWtRel = [];

        public TranspositionContext(List<InstrumentDef>? instruments, SongTables? tables)
        {
            if (instruments is null)
                return;
            foreach (var insObj in instruments)
                InstById[insObj.Id] = insObj;

            if (tables is null)
                return;
            var wtLRef = tables.WtL;
            var wtRRef = tables.WtR;
            for (int i = 0; i < instruments.Count; i++)
            {
                int insI = instruments[i].Id;
                int maxRel = 0;
                int idxW = instruments[i].WtPtr;
                var visW = new HashSet<int>();
                while (idxW >= 1 && idxW <= wtLRef.Count && visW.Add(idxW))
                {
                    byte lw = wtLRef[idxW - 1];
                    byte rw = wtRRef[idxW - 1];
                    if (lw == 0xFF)
                        break;
                    if (lw is >= 0x10 and < 0xF0 && rw < 0x60 && rw > maxRel)
                        maxRel = rw;
                    idxW++;
                }
                InstMaxWtRel[insI] = maxRel;
            }
        }

        private bool IsInstTransposable(int ins)
        {
            if (ins <= 0)
                return true;
            if (InstById.TryGetValue(ins, out var insD))
            {
                if (insD.IsChord || insD.IsRingmodCarrier || insD.IsRingmodModulator
                    || insD.IsNonTransposable || insD.IsPercussion || insD.IsSongLocalCombo)
                    return false;
                return true;
            }
            return !(GmPrograms.NonTransposableClassicInsts.Contains(ins) || ins > SidTables.BaseInstCount);
        }

        public (CanonSeqKey CanonRows, int P0, int MinIdx, int MaxIdx, int MaxWtRel)? CanTransposePat(
            TrackerRow[] patData,
            int carriedInst = 0)
        {
            int noteCount = 0;
            int p0 = 0;
            int minPPat = int.MaxValue;
            int maxPPat = int.MinValue;
            for (int i = 0; i < patData.Length; i++)
            {
                byte n = patData[i].Note;
                if (n is >= 0x60 and <= 0xBC)
                {
                    if (noteCount == 0)
                        p0 = n;
                    noteCount++;
                    if (n < minPPat) minPPat = n;
                    if (n > maxPPat) maxPPat = n;
                }
            }
            if (noteCount < 2)
                return null;

            int curIns = carriedInst;
            int maxWtRel = 0;
            for (int i = 0; i < patData.Length; i++)
            {
                byte ins = patData[i].Inst;
                if (ins > 0)
                    curIns = ins;
                if (patData[i].Note is >= 0x60 and <= 0xBC)
                {
                    if (!IsInstTransposable(curIns))
                        return null;
                    if (InstMaxWtRel.TryGetValue(curIns, out int mwr) && mwr > maxWtRel)
                        maxWtRel = mwr;
                }
            }

            if (minPPat < 0x60 || maxPPat + maxWtRel > 0x60 + 95)
                return null;

            var canonArr = new CanonRow[patData.Length];
            for (int i = 0; i < patData.Length; i++)
            {
                TrackerRow r = patData[i];
                int nVal = r.Note is >= 0x60 and <= 0xBC ? (r.Note - p0) : r.Note;
                canonArr[i] = new CanonRow(nVal, r.Inst, r.Cmd, r.Data);
            }
            return (new CanonSeqKey(canonArr), p0, minPPat - 0x60, maxPPat - 0x60, maxWtRel);
        }
    }

    public static (List<List<TrackerRow>> Patterns, List<byte[]> ChOrders, int BestCand, double ReusePct)
        OptimizePatternsAndOrderlists(
            List<List<TrackerRow>> chRows,
            int totalRows,
            int? overridePlen = null,
            List<InstrumentDef>? instruments = null,
            SongTables? tables = null,
            int?[]? channelPatternLens = null)
    {
        bool hasExplicitPerCh = channelPatternLens is not null && channelPatternLens.Any(x => x is >= 4 and <= 128);
        int[] candidates = overridePlen is { } ov && ov is >= 4 and <= 128
            ? [ov]
            : [4, 6, 8, 12, 16, 24, 32, 48, 64, 72, 96, 128];

        var tCtx = new TranspositionContext(instruments, tables);
        int numChAll = chRows.Count;
        var workRows = new List<List<TrackerRow>>(numChAll);
        for (int c = 0; c < numChAll; c++)
            workRows.Add([.. chRows[c]]);

        RelocateUniqueChipwideFx(workRows, totalRows);

        int bestCand = 0;
        double bestCost = double.PositiveInfinity;
        (List<List<TrackerRow>> Patterns, List<List<(int Pid, int Transp)>> ChOrders, HashSet<int> UsedPats)? bestState = null;

        foreach (int candLen in candidates)
        {
            if (TryOptimizeFixedCandidate(
                workRows, totalRows, candLen, overridePlen, hasExplicitPerCh, channelPatternLens, tCtx) is { } cand
                && cand.Cost < bestCost)
            {
                bestCost = cand.Cost;
                bestCand = candLen;
                bestState = (cand.Patterns, cand.ChOrders, cand.UsedPats);
            }
        }

        if (overridePlen is null && !hasExplicitPerCh && totalRows >= 32)
        {
            if (TryOptimizeTwoStage(workRows, totalRows, tCtx) is { } ts && ts.Cost < bestCost)
            {
                bestCost = ts.Cost;
                bestCand = ts.AvgPatLen;
                bestState = (ts.Patterns, ts.ChOrders, ts.UsedPats);
            }
        }

        if (bestState is null && numChAll >= 6 && instruments is not null)
        {
            var chRowsFb = StripRedundantSetSrCommands(chRows, tCtx.InstById);
            return OptimizePatternsAndOrderlists(chRowsFb, totalRows, overridePlen: null, instruments: null, tables: tables);
        }

        if (bestState is null)
            throw new InvalidOperationException("Could not find a valid pattern configuration within GoatTracker limits!");

        return FinalizeCompactedResult(bestState.Value, bestCand);
    }

    private static (List<List<TrackerRow>> Patterns, List<List<(int Pid, int Transp)>> ChOrders, HashSet<int> UsedPats, double Cost)?
        TryOptimizeFixedCandidate(
            List<List<TrackerRow>> workRows,
            int totalRows,
            int candLen,
            int? overridePlen,
            bool hasExplicitPerCh,
            int?[]? channelPatternLens,
            TranspositionContext tCtx)
    {
        int numPats = (totalRows + candLen - 1) / candLen;
        var patterns = new List<List<TrackerRow>>();
        int numCh = workRows.Count;
        var patCache = new Dictionary<RowSeqKey, int>();
        var canonCache = new Dictionary<CanonSeqKey, (int BasePid, int BaseP0, int BaseWtRel)>();
        var chOrders = new List<List<(int Pid, int Transp)>>(numCh);
        for (int ch = 0; ch < numCh; ch++)
            chOrders.Add([]);
        int[] chCarriedInst = new int[numCh];

        void ProcessChannelSlice(int ch, int sR, int eR)
        {
            var rawSlice = new TrackerRow[eR - sR];
            for (int k = 0; k < rawSlice.Length; k++)
                rawSlice[k] = workRows[ch][sR + k];

            var subSlices = new List<TrackerRow[]>();
            var stackS = new Stack<TrackerRow[]>();
            stackS.Push(rawSlice);
            while (stackS.Count > 0)
            {
                TrackerRow[] curS = stackS.Pop();
                if (curS.Length > 1 && EstimateGt2PackedBytes(curS) > 250)
                {
                    int midS = curS.Length / 2;
                    stackS.Push(curS[midS..]);
                    stackS.Push(curS[..midS]);
                }
                else
                {
                    subSlices.Add(curS);
                }
            }

            foreach (TrackerRow[] patData in subSlices)
            {
                int carriedBefore = chCarriedInst[ch];
                for (int k = 0; k < patData.Length; k++)
                {
                    if (patData[k].Inst > 0)
                        chCarriedInst[ch] = patData[k].Inst;
                }

                var patKey = new RowSeqKey(patData);
                if (patCache.TryGetValue(patKey, out int existingPid))
                {
                    chOrders[ch].Add((existingPid, 0));
                    continue;
                }

                var ct = tCtx.CanTransposePat(patData, carriedBefore);
                if (ct is { } ctVal && canonCache.TryGetValue(ctVal.CanonRows, out var cEntry))
                {
                    int diffT = ctVal.P0 - cEntry.BaseP0;
                    int effWtRel = Math.Max(ctVal.MaxWtRel, cEntry.BaseWtRel);
                    if (diffT is >= -16 and <= 14 && (ctVal.MinIdx + diffT) >= 0 && (ctVal.MaxIdx + diffT + effWtRel) <= 95)
                    {
                        chOrders[ch].Add((cEntry.BasePid, diffT));
                        continue;
                    }
                }

                int newPid = patterns.Count;
                patCache[patKey] = newPid;
                patterns.Add([.. patData]);
                if (ct is { } ctVal2 && !canonCache.ContainsKey(ctVal2.CanonRows))
                    canonCache[ctVal2.CanonRows] = (newPid, ctVal2.P0, ctVal2.MaxWtRel);
                chOrders[ch].Add((newPid, 0));
            }
        }

        if (hasExplicitPerCh)
        {
            for (int ch = 0; ch < numCh; ch++)
            {
                int chLen = (channelPatternLens is not null && ch < channelPatternLens.Length && channelPatternLens[ch] is { } cl && cl is >= 4 and <= 128)
                    ? cl
                    : candLen;
                for (int sR = 0; sR < totalRows; sR += chLen)
                {
                    int eR = Math.Min(totalRows, sR + chLen);
                    ProcessChannelSlice(ch, sR, eR);
                }
            }
        }
        else
        {
            for (int pIdx = 0; pIdx < numPats; pIdx++)
            {
                int sR = pIdx * candLen;
                int eR = Math.Min(totalRows, sR + candLen);
                for (int ch = 0; ch < numCh; ch++)
                    ProcessChannelSlice(ch, sR, eR);
            }
        }

        if (patterns.Count > 900)
            return null;

        if (overridePlen is null && !hasExplicitPerCh)
            RunBondedPairConsolidation(patterns, chOrders);

        return TryEvaluateConfiguration(patterns, chOrders, numCh, out var usedPats, out double cost)
            ? (patterns, chOrders, usedPats, cost)
            : null;
    }

    private static bool TryEvaluateConfiguration(
        List<List<TrackerRow>> patterns,
        List<List<(int Pid, int Transp)>> chOrders,
        int numCh,
        out HashSet<int> usedPats,
        out double cost)
    {
        usedPats = [];
        for (int ch = 0; ch < numCh; ch++)
        {
            foreach (var (pid, _) in chOrders[ch])
                usedPats.Add(pid);
        }

        int finalPatCnt = usedPats.Count;
        int maxOrdLen = 0;
        int sumOrdLen = 0;
        for (int ch = 0; ch < numCh; ch++)
        {
            byte[] encoded = EncodeOrderlistBytes(chOrders[ch]);
            if (encoded.Length > maxOrdLen)
                maxOrdLen = encoded.Length;
            sumOrdLen += encoded.Length;
        }

        bool hasEmptyPat = usedPats.Any(pid => patterns[pid].All(r => r.Note == 0xBD && r.Inst == 0 && r.Cmd == 0));
        int patLimit = (numCh >= 9 && !hasEmptyPat) ? 207 : 208;
        if (finalPatCnt > patLimit || maxOrdLen > 254 || usedPats.Any(pid => EstimateGt2PackedBytes(patterns[pid]) > 255))
        {
            cost = double.PositiveInfinity;
            return false;
        }

        int headroomPen = (numCh >= 6 && finalPatCnt > 180) ? ((finalPatCnt - 180) * 6) : 0;
        cost = usedPats.Sum(pid => EstimateGt2PackedBytes(patterns[pid]))
            + 2 * finalPatCnt
            + sumOrdLen
            + headroomPen;
        return true;
    }

    private static List<List<TrackerRow>> StripRedundantSetSrCommands(
        List<List<TrackerRow>> chRows,
        Dictionary<int, InstrumentDef> instById)
    {
        var chRowsFb = new List<List<TrackerRow>>(chRows.Count);
        for (int chI = 0; chI < chRows.Count; chI++)
        {
            var copyCh = new List<TrackerRow>(chRows[chI].Count);
            int curI = 1;
            foreach (TrackerRow rOrig in chRows[chI])
            {
                TrackerRow row = rOrig;
                if (row.Inst > 0)
                    curI = row.Inst;
                if (row.Cmd == 0x06 && instById.TryGetValue(curI, out var insD))
                {
                    int sV = (row.Data >> 4) & 0x0F;
                    int rV = row.Data & 0x0F;
                    if (rV == insD.BaseR && Math.Abs(insD.BaseS - sV) <= 3)
                    {
                        row.Cmd = 0;
                        row.Data = 0;
                    }
                }
                copyCh.Add(row);
            }
            chRowsFb.Add(copyCh);
        }
        return chRowsFb;
    }

    private static (List<List<TrackerRow>> Patterns, List<byte[]> ChOrders, int BestCand, double ReusePct)
        FinalizeCompactedResult(
            (List<List<TrackerRow>> Patterns, List<List<(int Pid, int Transp)>> ChOrders, HashSet<int> UsedPats) state,
            int bestCand)
    {
        var (bestPatterns, bestChOrders, bestUsedPats) = state;

        var oldToNew = new Dictionary<int, int>();
        var finalPatterns = new List<List<TrackerRow>>(bestUsedPats.Count);
        for (int oldId = 0; oldId < bestPatterns.Count; oldId++)
        {
            if (bestUsedPats.Contains(oldId))
            {
                oldToNew[oldId] = finalPatterns.Count;
                finalPatterns.Add(bestPatterns[oldId]);
            }
        }

        int numChFinal = bestChOrders.Count;
        int totalInstances = bestChOrders.Sum(o => o.Count);
        var finalOrders = new List<byte[]>(numChFinal);
        for (int ch = 0; ch < numChFinal; ch++)
            finalOrders.Add(EncodeOrderlistBytes(bestChOrders[ch], oldToNew));

        double reusePct = totalInstances > 0
            ? (1.0 - (finalPatterns.Count / (double)totalInstances)) * 100.0
            : 0.0;

        return (finalPatterns, finalOrders, bestCand, reusePct);
    }
}
