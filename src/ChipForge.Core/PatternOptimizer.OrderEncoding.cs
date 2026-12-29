namespace ChipForge.Core;

public static partial class PatternOptimizer
{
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
}
