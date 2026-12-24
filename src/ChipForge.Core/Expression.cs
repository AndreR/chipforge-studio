namespace ChipForge.Core;

/// <summary>
/// Adaptive multi-rate row compaction.
/// </summary>
public static class Expression
{
    public static (List<List<TrackerRow>> ChRows, int TotalRows, int CompactedBarsTotal) CompactEvenBarsMultirate(
        List<List<TrackerRow>> chRows,
        int totalRows,
        int barRows,
        SongTables? tables = null,
        int multispeed = 1,
        List<InstrumentDef>? instruments = null)
    {
        if (totalRows < 16 || chRows.Count == 0)
            return (chRows, totalRows, 0);

        double msT = multispeed == 0 ? 0.5 : Math.Max(1, multispeed);
        int numCh = chRows.Count;
        int[] sid1Rev = numCh >= 3
            ? [2, 1, 0]
            : Enumerable.Range(0, numCh).Reverse().ToArray();

        IReadOnlyList<byte> stLRef = tables?.StL ?? (IReadOnlyList<byte>)[];
        IReadOnlyList<byte> stRRef = tables?.StR ?? (IReadOnlyList<byte>)[];

        var stHalfCache = new Dictionary<byte, byte>();
        bool IsHalvableDetuneOnEvenRow(TrackerRow evenCell)
        {
            if (evenCell.Cmd is not (0x01 or 0x02))
                return false;
            if (tables is null || evenCell.Note is < 0x60 or > 0xBC)
                return false;
            int stPtr = evenCell.Data;
            return stPtr >= 1 && stPtr <= tables.StL.Count && tables.StL[stPtr - 1] == 0;
        }

        byte GetHalvedDetuneStPtr(byte origPtr)
        {
            if (stHalfCache.TryGetValue(origPtr, out byte cached))
                return cached;
            if (tables is null || origPtr < 1 || origPtr > tables.StR.Count)
                return origPtr;
            byte origR = tables.StR[origPtr - 1];
            byte halfR = (byte)Math.Max(1, origR / 2);
            if (halfR == origR)
            {
                stHalfCache[origPtr] = origPtr;
                return origPtr;
            }
            for (int i = 0; i < tables.StL.Count && i < tables.StR.Count; i++)
            {
                if (tables.StL[i] == 0 && tables.StR[i] == halfR)
                {
                    byte existing = (byte)(i + 1);
                    stHalfCache[origPtr] = existing;
                    return existing;
                }
            }
            if (tables.StL.Count < Gt2Constants.MaxTableRows)
            {
                tables.StL.Add(0x00);
                tables.StR.Add(halfR);
                byte added = (byte)tables.StL.Count;
                stHalfCache[origPtr] = added;
                return added;
            }
            return origPtr;
        }

        List<List<TrackerRow>> curRows = chRows;
        int curTotal = totalRows;
        int curSlice = (barRows >= 8 && barRows % 2 == 0) ? barRows : 16;
        int totalHalvedSlices = 0;

        while (curTotal >= 16 && curSlice >= 4 && (curSlice % 2) == 0)
        {
            byte[] rowTCmd = new byte[curTotal];
            byte[] rowTArg = new byte[curTotal];
            double[] rowEffF = new double[curTotal];

            byte curTc = 0x0F;
            byte curTa = (byte)Math.Max(3, Math.Min(0x7F, MusicMath.RoundToInt(6.0 * msT)));
            double curEf = curTa;

            int limCh = Math.Min(3, numCh);
            for (int r = 0; r < curTotal; r++)
            {
                for (int c = 0; c < limCh; c++)
                {
                    byte cmd = curRows[c][r].Cmd;
                    byte arg = curRows[c][r].Data;
                    if (cmd == 0x0F && arg is >= 3 and <= 0x7F)
                    {
                        curTc = 0x0F;
                        curTa = arg;
                        curEf = arg;
                    }
                    else if (cmd == 0x0E && arg >= 1 && arg <= stLRef.Count)
                    {
                        byte lv = stLRef[arg - 1];
                        byte rv = stRRef[arg - 1];
                        if (lv >= 3 && rv >= 3)
                        {
                            curTc = 0x0E;
                            curTa = arg;
                            curEf = 0.5 * (lv + rv);
                        }
                    }
                }
                rowTCmd[r] = curTc;
                rowTArg[r] = curTa;
                rowEffF[r] = curEf;
            }

            var slices = new List<(int R0, int R1)>();
            int rPos = 0;
            while (rPos < curTotal)
            {
                int rEnd = Math.Min(curTotal, rPos + curSlice);
                if ((rEnd - rPos) % 2 != 0)
                    rEnd--;
                if (rEnd > rPos)
                    slices.Add((rPos, rEnd));
                if (rEnd < curTotal && (curTotal - rEnd) == 1)
                {
                    slices.Add((rEnd, curTotal));
                    break;
                }
                rPos = rEnd;
            }

            bool HasTempoSlot(int rIdx)
            {
                foreach (int c in sid1Rev)
                {
                    if (curRows[c][rIdx].Cmd is 0 or 0x0F or 0x0E)
                        return true;
                }
                return false;
            }

            bool IsSliceHalvable(int r0, int r1)
            {
                if ((r1 - r0) < 4 || ((r1 - r0) % 2) != 0)
                    return false;

                for (int r = r0 + 1; r < r1; r += 2)
                {
                    for (int c = 0; c < numCh; c++)
                    {
                        TrackerRow cell = curRows[c][r];
                        if (cell.Note != 0xBD || cell.Inst != 0 || cell.Cmd != 0)
                            return false;
                        TrackerRow evenCell = curRows[c][r - 1];
                        if (evenCell.Cmd is 0x03 or 0x04)
                            return false;
                        if (evenCell.Cmd is 0x01 or 0x02 && !IsHalvableDetuneOnEvenRow(evenCell))
                            return false;
                    }
                }

                for (int r = r0; r < r1; r += 2)
                {
                    double dEf = 2.0 * rowEffF[r];
                    if (dEf > 0x7F || Math.Abs(dEf - MusicMath.Round(dEf, 0)) > 1e-6)
                        return false;
                }

                return true;
            }

            bool[] halvable = slices.Select(s => IsSliceHalvable(s.R0, s.R1)).ToArray();

            var runs = new List<(int Si, int Sj)>();
            int si = 0;
            while (si < slices.Count)
            {
                if (!halvable[si])
                {
                    si++;
                    continue;
                }
                int sj = si;
                while (sj < slices.Count && halvable[sj])
                    sj++;

                int rStart = slices[si].R0;
                int rEnd = slices[sj - 1].R1;
                bool startOk = HasTempoSlot(rStart);
                bool endOk = (rEnd >= curTotal) || HasTempoSlot(rEnd);
                if (startOk && endOk)
                {
                    runs.Add((si, sj));
                }
                else
                {
                    for (int sk = si; sk < sj; sk++)
                        halvable[sk] = false;
                }
                si = sj;
            }

            int nHalvedSlices = runs.Sum(x => x.Sj - x.Si);
            int rowsSaved = 0;
            foreach (var (rSi, rSj) in runs)
            {
                for (int sk = rSi; sk < rSj; sk++)
                    rowsSaved += (slices[sk].R1 - slices[sk].R0) / 2;
            }

            if (nHalvedSlices < 2 && rowsSaved < Math.Max(16, curTotal / 12))
                break;

            var newRows = new List<List<TrackerRow>>(numCh);
            for (int c = 0; c < numCh; c++)
                newRows.Add([]);

            bool[] inHalvedSlice = new bool[slices.Count];
            var runStarts = new HashSet<int>();
            var runResumes = new HashSet<int>();
            foreach (var (rSi, rSj) in runs)
            {
                for (int sk = rSi; sk < rSj; sk++)
                    inHalvedSlice[sk] = true;
                runStarts.Add(slices[rSi].R0);
                int rEnd = slices[rSj - 1].R1;
                if (rEnd < curTotal)
                    runResumes.Add(rEnd);
            }

            bool SetTempoOnRow(TrackerRow[] rowCells, byte tc, byte ta)
            {
                foreach (int c in sid1Rev)
                {
                    if (rowCells[c].Cmd is 0x0F or 0x0E)
                    {
                        rowCells[c].Cmd = tc;
                        rowCells[c].Data = ta;
                        return true;
                    }
                }
                var freeC = sid1Rev.Where(c => rowCells[c].Cmd == 0).ToList();
                if (freeC.Count > 0)
                {
                    int picked = freeC.OrderBy(cK => rowCells[cK].Note is >= 0x60 and <= 0xBC ? 1 : 0).First();
                    rowCells[picked].Cmd = tc;
                    rowCells[picked].Data = ta;
                    return true;
                }
                return false;
            }

            TrackerRow[] cells = new TrackerRow[numCh];
            for (int sk = 0; sk < slices.Count; sk++)
            {
                var (r0, r1) = slices[sk];
                if (inHalvedSlice[sk])
                {
                    for (int r = r0; r < r1; r += 2)
                    {
                        for (int c = 0; c < numCh; c++)
                        {
                            cells[c] = curRows[c][r];
                            if (IsHalvableDetuneOnEvenRow(cells[c]))
                                cells[c].Data = GetHalvedDetuneStPtr(cells[c].Data);
                        }
                        byte dT = (byte)MusicMath.RoundToInt(2.0 * rowEffF[r]);
                        bool hasTCmd = sid1Rev.Any(c => cells[c].Cmd is 0x0F or 0x0E);
                        if (runStarts.Contains(r) || hasTCmd)
                            SetTempoOnRow(cells, 0x0F, dT);
                        for (int c = 0; c < numCh; c++)
                            newRows[c].Add(cells[c]);
                    }
                }
                else
                {
                    for (int r = r0; r < r1; r++)
                    {
                        for (int c = 0; c < numCh; c++)
                            cells[c] = curRows[c][r];
                        if (runResumes.Contains(r))
                        {
                            bool hasTCmd = sid1Rev.Any(c => cells[c].Cmd is 0x0F or 0x0E);
                            if (!hasTCmd)
                                SetTempoOnRow(cells, rowTCmd[r], rowTArg[r]);
                        }
                        for (int c = 0; c < numCh; c++)
                            newRows[c].Add(cells[c]);
                    }
                }
            }

            curRows = newRows;
            curTotal = curRows[0].Count;
            if (numCh >= 9)
                ChannelAllocator.SyncSid3TempoRows(curRows, curTotal, instruments, tables);
            totalHalvedSlices += nHalvedSlices;
            curSlice = (curSlice / 2 >= 4 && (curSlice / 2) % 2 == 0) ? (curSlice / 2) : 0;
        }

        return (curRows, curTotal, totalHalvedSlices);
    }
}
