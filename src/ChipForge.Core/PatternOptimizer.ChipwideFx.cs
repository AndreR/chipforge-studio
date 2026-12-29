namespace ChipForge.Core;

public static partial class PatternOptimizer
{
    private static void RelocateUniqueChipwideFx(List<List<TrackerRow>> workRows, int totalRows)
    {
        int numChAll = workRows.Count;
        if (numChAll < 2 || totalRows < 32)
            return;

        static bool IsChipwideFx(byte cmd, byte dat) =>
            cmd == 0x0D || cmd == 0x0E || (cmd == 0x0F && dat is >= 0x03 and < 0x80);

        static byte FxCat(byte cmd) => cmd == 0x0D ? (byte)0x0D : (byte)0x0F;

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
}
