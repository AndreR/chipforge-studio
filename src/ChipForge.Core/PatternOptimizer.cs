namespace ChipForge.Core;

/// <summary>
/// Adaptive Multi-Pass Pattern &amp; Orderlist Optimizer for GoatTracker 2 (1-, 2-, and 3-SID).
/// </summary>
public static class PatternOptimizer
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

    private static readonly HashSet<int> NonTransposableInsts =
    [
        21, 22, 23, 28, 35, 36, 37, 38, 42, 46, 47, 48, 49, 54, 55, 58, 64, 67, 69, 70, 71
    ];

    public static byte[] EncodeOrderlistBytes(
        IReadOnlyList<(int Pid, int Transp)> ordItems,
        Dictionary<int, int>? idMap = null,
        byte loopOrderIndex = 0)
    {
        var runs = new List<(int MappedPid, int Transp, int RunLen)>(ordItems.Count);
        int idx = 0;
        int n = ordItems.Count;
        while (idx < n)
        {
            var (pid, t) = ordItems[idx];
            int runLen = 1;
            while (idx + runLen < n && ordItems[idx + runLen] == (pid, t) && runLen < 16)
                runLen++;
            int mappedPid = idMap is not null ? idMap[pid] : pid;
            runs.Add((mappedPid, t, runLen));
            idx += runLen;
        }

        var outBytes = new List<byte>(runs.Count * 2 + 4);
        var runStartBytes = new List<int>(runs.Count);
        bool hasAnyTranspose = runs.Any(x => x.Transp != 0);
        int targetLoopRun = runs.Count > 0
            ? Math.Clamp((int)loopOrderIndex, 0, runs.Count - 1)
            : 0;
        bool loopNeedsExplicitTransp = runs.Count > 0
            && runs[^1].Transp != runs[targetLoopRun].Transp;

        int curT = 0;
        for (int r = 0; r < runs.Count; r++)
        {
            var (mappedPid, t, runLen) = runs[r];
            bool emitTransp = t != curT
                || (r == targetLoopRun && (loopNeedsExplicitTransp || (r == 0 && hasAnyTranspose && t == 0)));

            runStartBytes.Add(outBytes.Count);
            if (emitTransp)
            {
                outBytes.Add((byte)((0xF0 + t) & 0xFF));
                curT = t;
            }
            if (runLen >= 2)
                outBytes.Add((byte)(0xD0 + (runLen - 1)));
            outBytes.Add((byte)mappedPid);
        }

        byte loopByteOffset = runStartBytes.Count > 0
            ? (byte)Math.Clamp(runStartBytes[targetLoopRun], 0, 255)
            : (byte)0;
        outBytes.Add(0xFF);
        outBytes.Add(loopByteOffset);
        return [.. outBytes];
    }

    public static byte[] EncodeMutableOrderlistBytes(
        MutableChannelOrderList order,
        IReadOnlyDictionary<int, int>? idMap = null)
    {
        ArgumentNullException.ThrowIfNull(order);

        static (byte[] Bytes, int OverflowAt) TryEncodePrefix(
            MutableChannelOrderList ord,
            IReadOnlyDictionary<int, int>? map,
            int slotLimit)
        {
            var outBytes = new List<byte>(Math.Min(slotLimit * 2 + 4, Gt2Constants.MaxOrderBytes + 2));
            var slotStartBytes = new List<int>(slotLimit);
            int targetLoopSlot = slotLimit > 0 ? Math.Clamp(ord.LoopOrderIndex, 0, slotLimit - 1) : 0;
            int targetTransp = slotLimit > 0 ? Math.Clamp(ord.Slots[targetLoopSlot].Transpose, -16, 14) : 0;
            int endTransp = slotLimit > 0 ? Math.Clamp(ord.Slots[slotLimit - 1].Transpose, -16, 14) : 0;
            bool loopNeedsExplicitTransp = slotLimit > 0 && endTransp != targetTransp;

            int curTransp = 0;
            for (int i = 0; i < slotLimit; i++)
            {
                var slot = ord.Slots[i];
                int rep = Math.Clamp(slot.RepeatCount, 1, 16);
                int transp = Math.Clamp(slot.Transpose, -16, 14);
                int mappedPid = map is not null && map.TryGetValue(slot.PatternId, out int mp) ? mp : slot.PatternId;
                mappedPid = Math.Clamp(mappedPid, 0, Gt2Constants.MaxPatterns - 1);

                bool emitTransp = transp != curTransp || (i == targetLoopSlot && loopNeedsExplicitTransp);
                int need = (emitTransp ? 1 : 0) + (rep > 1 ? 1 : 0) + 1;
                if (outBytes.Count + need > Gt2Constants.MaxOrderBytes)
                    return ([], i);

                slotStartBytes.Add(outBytes.Count);
                if (emitTransp)
                {
                    outBytes.Add((byte)((0xF0 + transp) & 0xFF));
                    curTransp = transp;
                }
                if (rep > 1)
                    outBytes.Add((byte)(0xD0 + (rep - 1)));
                outBytes.Add((byte)mappedPid);
            }

            byte loopByteOffset = slotStartBytes.Count > 0
                ? (byte)Math.Clamp(slotStartBytes[targetLoopSlot], 0, Gt2Constants.MaxOrderBytes - 1)
                : (byte)0;
            outBytes.Add(0xFF);
            outBytes.Add(loopByteOffset);
            return ([.. outBytes], slotLimit);
        }

        int limit = order.Slots.Count;
        while (true)
        {
            var (bytes, overflowAt) = TryEncodePrefix(order, idMap, limit);
            if (bytes.Length > 0)
                return bytes;
            limit = overflowAt;
        }
    }

    public static int EstimateGt2PackedBytes(IReadOnlyList<TrackerRow> patRows)
    {
        // Exact greloc.c:packpattern() byte estimator (hard GT2 limit = 256 bytes, max 255):
        int totalB = 1; // endmark 0x00
        int prevIns = 0;
        int prevCmd = -1;
        int prevCdata = -1;
        int restRun = 0;

        for (int idx = 0; idx < patRows.Count; idx++)
        {
            TrackerRow row = patRows[idx];
            byte note = row.Note;
            byte ins = row.Inst;
            byte cmd = row.Cmd;
            byte cdata = row.Data;

            if (idx > 0 && note == 0xBD && ins == 0 && cmd == prevCmd && cdata == prevCdata)
            {
                restRun++;
                continue;
            }
            if (restRun > 0)
            {
                totalB += (restRun + 63) / 64;
                restRun = 0;
            }
            if (note == 0xBD && ins == 0 && (cmd != prevCmd || cdata != prevCdata))
            {
                totalB += cmd > 0 ? 2 : 1;
                prevCmd = cmd;
                prevCdata = cdata;
                continue;
            }
            totalB += 1;
            if (ins > 0 && ins != prevIns)
            {
                totalB += 1;
                prevIns = ins;
            }
            if (cmd > 0)
            {
                if (cmd != prevCmd || cdata != prevCdata)
                {
                    totalB += 2;
                    prevCmd = cmd;
                    prevCdata = cdata;
                }
            }
            else if (prevCmd != 0)
            {
                totalB += 1;
                prevCmd = 0;
                prevCdata = 0;
            }
        }
        if (restRun > 0)
            totalB += (restRun + 63) / 64;
        return totalB;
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

        var instById = new Dictionary<int, InstrumentDef>();
        var instMaxWtRel = new Dictionary<int, int>();
        if (instruments is not null)
        {
            foreach (var insObj in instruments)
                instById[insObj.Id] = insObj;
        }
        if (tables is not null && instruments is not null)
        {
            var wtLRef = tables.WtL;
            var wtRRef = tables.WtR;
            for (int i = 0; i < instruments.Count; i++)
            {
                int insI = instruments[i].Id;
                int wPtr = instruments[i].WtPtr;
                int maxRel = 0;
                int idxW = wPtr;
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
                instMaxWtRel[insI] = maxRel;
            }
        }

        bool IsInstTransposable(int ins)
        {
            if (ins <= 0)
                return true;
            if (instById.TryGetValue(ins, out var insD))
            {
                if (insD.IsChord || insD.IsRingmodCarrier || insD.IsRingmodModulator)
                    return false;
                if (!insD.IsAutotunedMelodic && !insD.IsMelodicClone && (NonTransposableInsts.Contains(ins) || ins > SidTables.BaseInstCount))
                    return false;
                return true;
            }
            return !(NonTransposableInsts.Contains(ins) || ins > SidTables.BaseInstCount);
        }

        (CanonSeqKey CanonRows, int P0, int MinIdx, int MaxIdx, int MaxWtRel)? CanTransposePat(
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
                    if (instMaxWtRel.TryGetValue(curIns, out int mwr) && mwr > maxWtRel)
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

        int numChAll = chRows.Count;
        var workRows = new List<List<TrackerRow>>(numChAll);
        for (int c = 0; c < numChAll; c++)
            workRows.Add([.. chRows[c]]);

        static bool IsChipwideFx(byte cmd, byte dat) =>
            cmd == 0x0D || cmd == 0x0E || (cmd == 0x0F && dat is >= 0x03 and < 0x80);

        static byte FxCat(byte cmd) => cmd == 0x0D ? (byte)0x0D : (byte)0x0F;

        if (numChAll >= 2 && totalRows >= 32)
        {
            const int WBlk = 16;
            var rawBlkCnt = new Dictionary<RowSeqKey, int>();
            var cleanBlkCnt = new Dictionary<RowSeqKey, int>();

            for (int c = 0; c < numChAll; c++)
            {
                for (int b = 0; b < totalRows; b += WBlk)
                {
                    int be = Math.Min(totalRows, b + WBlk);
                    int len = be - b;
                    var rbArr = new TrackerRow[len];
                    var cbArr = new TrackerRow[len];
                    for (int k = 0; k < len; k++)
                    {
                        TrackerRow row = workRows[c][b + k];
                        rbArr[k] = row;
                        cbArr[k] = IsChipwideFx(row.Cmd, row.Data)
                            ? new TrackerRow { Note = row.Note, Inst = row.Inst, Cmd = 0, Data = 0 }
                            : row;
                    }
                    var rbKey = new RowSeqKey(rbArr);
                    var cbKey = new RowSeqKey(cbArr);
                    rawBlkCnt[rbKey] = rawBlkCnt.GetValueOrDefault(rbKey) + 1;
                    cleanBlkCnt[cbKey] = cleanBlkCnt.GetValueOrDefault(cbKey) + 1;
                }
            }

            RowSeqKey MakeBlkKey(int chIdx, int b, int be)
            {
                int len = be - b;
                var arr = new TrackerRow[len];
                for (int k = 0; k < len; k++)
                    arr[k] = workRows[chIdx][b + k];
                return new RowSeqKey(arr);
            }

            for (int chipBase = 0; chipBase < numChAll; chipBase += 3)
            {
                int chipEnd = Math.Min(numChAll, chipBase + 3);
                if (chipEnd - chipBase < 2)
                    continue;

                for (int b = 0; b < totalRows; b += WBlk)
                {
                    int be = Math.Min(totalRows, b + WBlk);
                    for (int ch = chipBase; ch < chipEnd; ch++)
                    {
                        var fxRows = new List<int>();
                        for (int r = b; r < be; r++)
                        {
                            if (IsChipwideFx(workRows[ch][r].Cmd, workRows[ch][r].Data))
                                fxRows.Add(r);
                        }
                        if (fxRows.Count == 0)
                            continue;

                        RowSeqKey rbCh = MakeBlkKey(ch, b, be);
                        if (rawBlkCnt.GetValueOrDefault(rbCh) != 1)
                            continue;

                        var cbArr = new TrackerRow[be - b];
                        for (int k = 0; k < cbArr.Length; k++)
                        {
                            TrackerRow row = rbCh.Rows[k];
                            cbArr[k] = IsChipwideFx(row.Cmd, row.Data)
                                ? new TrackerRow { Note = row.Note, Inst = row.Inst, Cmd = 0, Data = 0 }
                                : row;
                        }
                        if (cleanBlkCnt.GetValueOrDefault(new RowSeqKey(cbArr)) < 2)
                            continue;

                        var plan = new List<(int Row, int TargetC2, byte Cmd, byte Dat)>();
                        bool okAll = true;
                        foreach (int r in fxRows)
                        {
                            byte cmdR = workRows[ch][r].Cmd;
                            byte datR = workRows[ch][r].Data;
                            byte catR = FxCat(cmdR);

                            bool sameCatOther = false;
                            for (int cO = chipBase; cO < chipEnd; cO++)
                            {
                                if (cO != ch && IsChipwideFx(workRows[cO][r].Cmd, workRows[cO][r].Data) && FxCat(workRows[cO][r].Cmd) == catR)
                                {
                                    sameCatOther = true;
                                    break;
                                }
                            }
                            if (sameCatOther)
                            {
                                okAll = false;
                                break;
                            }

                            int? targetC2 = null;
                            for (int c2 = chipBase; c2 < chipEnd; c2++)
                            {
                                if (c2 == ch || workRows[c2][r].Cmd != 0)
                                    continue;
                                RowSeqKey rbC2 = MakeBlkKey(c2, b, be);
                                if (rawBlkCnt.GetValueOrDefault(rbC2) != 1)
                                    continue;
                                bool allEmpty = rbC2.Rows.All(row => row.Note == 0xBD && row.Inst == 0 && row.Cmd == 0 && row.Data == 0);
                                if (allEmpty)
                                    continue;
                                targetC2 = c2;
                                break;
                            }

                            if (targetC2 is null)
                            {
                                okAll = false;
                                break;
                            }
                            plan.Add((r, targetC2.Value, cmdR, datR));
                        }

                        if (okAll && plan.Count > 0)
                        {
                            rawBlkCnt[rbCh] = rawBlkCnt.GetValueOrDefault(rbCh, 1) - 1;
                            var touchedC2 = new HashSet<int>(plan.Select(p => p.TargetC2));
                            foreach (int c2 in touchedC2)
                            {
                                RowSeqKey rbC2Old = MakeBlkKey(c2, b, be);
                                rawBlkCnt[rbC2Old] = rawBlkCnt.GetValueOrDefault(rbC2Old, 1) - 1;
                            }

                            foreach (var (r, c2, cmdR, datR) in plan)
                            {
                                TrackerRow srcRow = workRows[ch][r];
                                srcRow.Cmd = 0;
                                srcRow.Data = 0;
                                workRows[ch][r] = srcRow;

                                TrackerRow dstRow = workRows[c2][r];
                                dstRow.Cmd = cmdR;
                                dstRow.Data = datR;
                                workRows[c2][r] = dstRow;
                            }

                            RowSeqKey rbChNew = MakeBlkKey(ch, b, be);
                            rawBlkCnt[rbChNew] = rawBlkCnt.GetValueOrDefault(rbChNew) + 1;
                            foreach (int c2 in touchedC2)
                            {
                                RowSeqKey rbC2New = MakeBlkKey(c2, b, be);
                                rawBlkCnt[rbC2New] = rawBlkCnt.GetValueOrDefault(rbC2New) + 1;
                            }
                        }
                    }
                }
            }
        }

        int bestCand = 0;
        double bestCost = double.PositiveInfinity;
        (List<List<TrackerRow>> Patterns, List<List<(int Pid, int Transp)>> ChOrders, HashSet<int> UsedPats)? bestState = null;

        int RunBondedPairConsolidation(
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

        foreach (int candLen in candidates)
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

                    var ct = CanTransposePat(patData, carriedBefore);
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
                continue;

            if (overridePlen is null && !hasExplicitPerCh)
                RunBondedPairConsolidation(patterns, chOrders);

            var usedPats = new HashSet<int>();
            for (int ch = 0; ch < numCh; ch++)
            {
                foreach (var (pid, _) in chOrders[ch])
                    usedPats.Add(pid);
            }

            int finalPatCnt = usedPats.Count;
            var encodedCh = new byte[numCh][];
            int maxOrdLen = 0;
            int sumOrdLen = 0;
            for (int ch = 0; ch < numCh; ch++)
            {
                encodedCh[ch] = EncodeOrderlistBytes(chOrders[ch]);
                if (encodedCh[ch].Length > maxOrdLen)
                    maxOrdLen = encodedCh[ch].Length;
                sumOrdLen += encodedCh[ch].Length;
            }

            bool hasEmptyPat = usedPats.Any(pid => patterns[pid].All(r => r.Note == 0xBD && r.Inst == 0 && r.Cmd == 0));
            int patLimit = (numCh >= 9 && !hasEmptyPat) ? 207 : 208;
            if (finalPatCnt > patLimit || maxOrdLen > 254 || usedPats.Any(pid => EstimateGt2PackedBytes(patterns[pid]) > 255))
                continue;

            int headroomPen = (numCh >= 6 && finalPatCnt > 180) ? ((finalPatCnt - 180) * 6) : 0;
            double cost =
                usedPats.Sum(pid => EstimateGt2PackedBytes(patterns[pid]))
                + 2 * finalPatCnt
                + sumOrdLen
                + headroomPen;

            if (cost < bestCost)
            {
                bestCost = cost;
                bestCand = candLen;
                bestState = (patterns, chOrders, usedPats);
            }
        }

        if (overridePlen is null && !hasExplicitPerCh && totalRows >= 32)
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

                var ct = CanTransposePat(patData, cInst);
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
                var exactOcc = new Dictionary<RowSeqKey, List<(int Ch, int Pos)>>();
                for (int ch = 0; ch < numCh2s; ch++)
                {
                    foreach (var (s0, s1) in UncoveredSpans(ch))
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
                        bool anyClaimed = false;
                        for (int k = rO; k < rO + motifLen; k++)
                        {
                            if (claimed[chO][k])
                            {
                                anyClaimed = true;
                                break;
                            }
                        }
                        if (anyClaimed)
                            continue;

                        bool selfOverlap = false;
                        foreach (var (vc, vr) in validOccs)
                        {
                            if (chO == vc && !(rO + motifLen <= vr || rO >= vr + motifLen))
                            {
                                selfOverlap = true;
                                break;
                            }
                        }
                        if (!selfOverlap)
                            validOccs.Add((chO, rO));
                    }

                    if (validOccs.Count >= 2)
                    {
                        var (pidM, trM) = GetOrAddPat2s(slKey.Rows, carriedAt[validOccs[0].Ch][validOccs[0].Pos]);
                        foreach (var (chO, rO) in validOccs)
                        {
                            chSegs[chO].Add((rO, rO + motifLen, pidM, trM));
                            for (int kC = rO; kC < rO + motifLen; kC++)
                                claimed[chO][kC] = true;
                        }
                    }
                }

                if (motifLen >= 12)
                {
                    var transOcc = new Dictionary<CanonSeqKey, List<(int Ch, int Pos, int P0, TrackerRow[] Sl)>>();
                    for (int ch = 0; ch < numCh2s; ch++)
                    {
                        foreach (var (s0, s1) in UncoveredSpans(ch))
                        {
                            if ((s1 - s0) < motifLen)
                                continue;
                            int posM = s0;
                            while (posM + motifLen <= s1)
                            {
                                var sl = new TrackerRow[motifLen];
                                Array.Copy(rowTuples[ch], posM, sl, 0, motifLen);
                                var ct = CanTransposePat(sl, carriedAt[ch][posM]);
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
                        bool hasExistingBase = canonCache2s.TryGetValue(canon, out var existingBase);
                        int? baseP0T = hasExistingBase ? existingBase.BaseP0 : null;
                        var validT = new List<(int Ch, int Pos, int DiffT, TrackerRow[] Sl)>();

                        foreach (var (chO, rO, p0O, slO) in occs)
                        {
                            bool anyClaimed = false;
                            for (int k = rO; k < rO + motifLen; k++)
                            {
                                if (claimed[chO][k])
                                {
                                    anyClaimed = true;
                                    break;
                                }
                            }
                            if (anyClaimed)
                                continue;

                            bool selfOverlap = false;
                            foreach (var (vc, vr, _, _) in validT)
                            {
                                if (chO == vc && !(rO + motifLen <= vr || rO >= vr + motifLen))
                                {
                                    selfOverlap = true;
                                    break;
                                }
                            }
                            if (selfOverlap)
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
                                (pidT, tr0) = GetOrAddPat2s(sl0, carriedAt[ch0][r0]);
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

            var usedPats2s = new HashSet<int>();
            for (int ch = 0; ch < numCh2s; ch++)
            {
                foreach (var (pid, _) in chOrders2s[ch])
                    usedPats2s.Add(pid);
            }

            int finalPatCnt2s = usedPats2s.Count;
            var encodedCh2s = new byte[numCh2s][];
            int maxOrdLen2s = 0;
            int sumOrdLen2s = 0;
            for (int ch = 0; ch < numCh2s; ch++)
            {
                encodedCh2s[ch] = EncodeOrderlistBytes(chOrders2s[ch]);
                if (encodedCh2s[ch].Length > maxOrdLen2s)
                    maxOrdLen2s = encodedCh2s[ch].Length;
                sumOrdLen2s += encodedCh2s[ch].Length;
            }

            bool hasEmpty2s = usedPats2s.Any(pid => patterns2s[pid].All(r => r.Note == 0xBD && r.Inst == 0 && r.Cmd == 0));
            int patLimit2s = (numCh2s >= 9 && !hasEmpty2s) ? 207 : 208;

            if (finalPatCnt2s <= patLimit2s &&
                maxOrdLen2s <= 254 &&
                usedPats2s.All(pid => EstimateGt2PackedBytes(patterns2s[pid]) <= 255))
            {
                int headroomPen2s = (numCh2s >= 6 && finalPatCnt2s > 180) ? ((finalPatCnt2s - 180) * 6) : 0;
                double cost2s =
                    usedPats2s.Sum(pid => EstimateGt2PackedBytes(patterns2s[pid]))
                    + 2 * finalPatCnt2s
                    + sumOrdLen2s
                    + headroomPen2s;

                if (cost2s < bestCost)
                {
                    bestCost = cost2s;
                    int sumRows = usedPats2s.Sum(pid => patterns2s[pid].Count);
                    bestCand = MusicMath.RoundToInt(sumRows / (double)Math.Max(1, finalPatCnt2s));
                    bestState = (patterns2s, chOrders2s, usedPats2s);
                }
            }
        }

        if (bestState is null && numChAll >= 6 && instruments is not null)
        {
            var chRowsFb = new List<List<TrackerRow>>(numChAll);
            for (int chI = 0; chI < numChAll; chI++)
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
            return OptimizePatternsAndOrderlists(chRowsFb, totalRows, overridePlen: null, instruments: null, tables: tables);
        }

        if (bestState is null)
            throw new InvalidOperationException("Could not find a valid pattern configuration within GoatTracker limits!");

        var (bestPatterns, bestChOrders, bestUsedPats) = bestState.Value;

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
