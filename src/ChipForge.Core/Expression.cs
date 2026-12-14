namespace ChipForge.Core;

/// <summary>
/// Expressive MIDI tempo agogics (0x0F/0x0E), micro-timing equalizer,
/// adaptive multi-rate row compaction, and global 0x0D master-volume contour.
/// </summary>
public static class Expression
{

    public static (double DurationSec, List<(int Row, double Tempo)> TempoLog) ApplyExpressiveMidiTempos(
        List<List<TrackerRow>> chRows,
        IReadOnlyList<(int Tick, int TempoUs)>? tempos,
        int minT,
        int grid,
        int division,
        int totalRows,
        int? overrideTempo = null,
        IReadOnlyList<QuantizedEvent>? quantizedEvents = null,
        int? origTotalRows = null,
        int? stropheStride = null,
        bool enableMicroEq = true,
        bool noMasterVol = false,
        SongTables? tables = null,
        int multispeed = 1,
        string sidModel = "8580",
        List<InstrumentDef>? instruments = null,
        IEnumerable<string>? sidModels = null)
    {
        if (totalRows <= 0)
            return (0.0, []);

        IReadOnlyList<(int Tick, int TempoUs)> tempoList =
            (tempos is null || tempos.Count == 0) ? [(0, 500000)] : tempos;

        int numCh = chRows.Count;
        int[] revTChs = numCh >= 6
            ? [2, 1, 0]
            : Enumerable.Range(0, numCh).Reverse().ToArray();

        double msT = multispeed == 0 ? 0.5 : Math.Max(1, multispeed);
        double effFps = GmPrograms.PalFps * msT;
        double totalFrames = 0.0;
        var tempoLog = new List<(int Row, double Tempo, bool IsInt)>();

        if (overrideTempo is { } otRaw)
        {
            byte ot = (byte)Math.Max(3, Math.Min(0x7F, MusicMath.RoundToInt(otRaw * msT)));
            int freeC = -1;
            foreach (int c in revTChs)
            {
                if (chRows[c][0].Cmd == 0)
                {
                    freeC = c;
                    break;
                }
            }
            if (freeC < 0)
            {
                freeC = 0;
                foreach (int c in revTChs)
                {
                    if (chRows[c][0].Cmd is not (0x0A or 0x03 or 0x06 or 0x0D))
                    {
                        freeC = c;
                        break;
                    }
                }
            }

            TrackerRow row0 = chRows[freeC][0];
            row0.Cmd = 0x0F;
            row0.Data = ot;
            chRows[freeC][0] = row0;
            totalFrames = totalRows * (double)ot;
            tempoLog.Add((0, ot, true));
        }
        else
        {
            byte? AddStPair(int lV, int rV)
            {
                if (tables is null)
                    return null;
                byte lB = (byte)(lV & 0xFF);
                byte rB = (byte)(rV & 0xFF);
                for (int idxS = 0; idxS < tables.StL.Count; idxS++)
                {
                    if (tables.StL[idxS] == lB && tables.StR[idxS] == rB)
                        return (byte)(idxS + 1);
                }
                if (tables.StL.Count >= 255)
                    return null;
                tables.StL.Add(lB);
                tables.StR.Add(rB);
                return (byte)tables.StL.Count;
            }

            int GetTempoUsAt(int tick)
            {
                int curUs = tempoList[0].TempoUs;
                for (int i = 0; i < tempoList.Count; i++)
                {
                    var (tk, tus) = tempoList[i];
                    if (tk <= tick)
                        curUs = tus;
                    else
                        break;
                }
                return curUs;
            }

            double? curTempo = null;
            bool curTempoIsInt = true;

            int? stropheMod = null;
            if (stropheStride is { } ss && ss > 16 && totalRows > ss)
                stropheMod = ss;
            else if (origTotalRows is { } otr && otr > 16 && totalRows > otr)
                stropheMod = otr - 2;

            int finalStropheStart = stropheMod is { } sm1 ? (Math.Max(0, totalRows - 4) / sm1) * sm1 : 0;
            int ritCutoffR = stropheMod is { } sm2 ? (int)(sm2 * 0.88) : 0;
            int preRitTus = GetTempoUsAt(minT + Math.Min(10, Math.Max(1, MusicMath.FloorDiv(grid, 4))));

            for (int r = 0; r < totalRows; r++)
            {
                int effR = stropheMod is { } sm
                    ? (r >= finalStropheStart ? (r - finalStropheStart) : (r % sm))
                    : r;

                int tick = minT + effR * grid;
                int sampleTick = effR == 0
                    ? tick + Math.Min(10, Math.Max(1, MusicMath.FloorDiv(grid, 4)))
                    : tick;

                int tus;
                if (stropheStride is not null && stropheMod is not null && r < finalStropheStart && effR >= ritCutoffR)
                {
                    tus = preRitTus;
                }
                else
                {
                    tus = GetTempoUsAt(sampleTick);
                    if (stropheMod is not null && effR < ritCutoffR)
                        preRitTus = tus;
                }

                double ef = (grid / (double)Math.Max(1, division)) * (tus / 1000000.0) * effFps;
                ef = Math.Max(3.0, Math.Min((double)0x7F, Math.Min(64.0 * msT, ef)));

                int nFloor = (int)Math.Floor(ef);
                bool useFunk =
                    tables is not null
                    && nFloor >= 3
                    && (nFloor + 1) <= 0x7F
                    && (ef - nFloor) >= 0.28
                    && (ef - nFloor) <= 0.72;

                double newTempo;
                bool newTempoIsInt;
                byte tCmd = 0;
                byte tArg = 0;

                if (curTempo is null || Math.Abs(ef - curTempo.Value) >= 0.65)
                {
                    if (useFunk)
                    {
                        byte? stPtr = AddStPair(nFloor, nFloor + 1);
                        if (stPtr is { } stVal)
                        {
                            newTempo = nFloor + 0.5;
                            newTempoIsInt = false;
                            tCmd = 0x0E;
                            tArg = stVal;
                        }
                        else
                        {
                            int nt = Math.Max(3, Math.Min(0x7F, (int)(ef + 0.5)));
                            newTempo = nt;
                            newTempoIsInt = true;
                            tCmd = 0x0F;
                            tArg = (byte)nt;
                        }
                    }
                    else
                    {
                        int nt = Math.Max(3, Math.Min(0x7F, (int)(ef + 0.5)));
                        newTempo = nt;
                        newTempoIsInt = true;
                        tCmd = 0x0F;
                        tArg = (byte)nt;
                    }
                }
                else
                {
                    newTempo = curTempo.Value;
                    newTempoIsInt = curTempoIsInt;
                }

                if (curTempo is null || newTempo != curTempo.Value)
                {
                    int existingT = -1;
                    foreach (int c in revTChs)
                    {
                        if (chRows[c][r].Cmd is 0x0F or 0x0E)
                        {
                            existingT = c;
                            break;
                        }
                    }

                    if (existingT >= 0)
                    {
                        TrackerRow rowEx = chRows[existingT][r];
                        rowEx.Cmd = tCmd;
                        rowEx.Data = tArg;
                        chRows[existingT][r] = rowEx;

                        curTempo = newTempo;
                        curTempoIsInt = newTempoIsInt;
                        if (tempoLog.Count > 0 && tempoLog[^1].Row == r)
                            tempoLog[^1] = (r, curTempo.Value, curTempoIsInt);
                        else
                            tempoLog.Add((r, curTempo.Value, curTempoIsInt));
                        totalFrames += curTempo.Value;
                        continue;
                    }

                    var freeChs = revTChs.Where(c => chRows[c][r].Cmd == 0).ToList();
                    int? tCh = null;
                    if (freeChs.Count > 0)
                    {
                        tCh = freeChs.OrderBy(cK => chRows[cK][r].Note is >= 0x60 and <= 0xBC ? 1 : 0).First();
                    }
                    else
                    {
                        var candChs = revTChs
                            .Where(c => chRows[c][r].Cmd is not (0x0A or 0x03 or 0x06 or 0x0E or 0x0F or 0x01 or 0x02 or 0x05 or 0x0D))
                            .ToList();
                        if (candChs.Count > 0)
                            tCh = candChs.OrderBy(cK => chRows[cK][r].Note is >= 0x60 and <= 0xBC ? 1 : 0).First();
                    }

                    if (tCh is null && r == 0)
                    {
                        int fallback0 = revTChs[0];
                        foreach (int c in revTChs)
                        {
                            if (chRows[c][0].Cmd is not (0x0A or 0x03 or 0x05 or 0x01 or 0x02 or 0x0D))
                            {
                                fallback0 = c;
                                break;
                            }
                        }
                        tCh = fallback0;

                        if (chRows[fallback0][0].Cmd == 0x06)
                        {
                            byte sr0Arg = chRows[fallback0][0].Data;
                            byte ins0T = chRows[fallback0][0].Inst;
                            int curUsedT0 = chRows.SelectMany(chX => chX).Where(rx => rx.Inst > 0).Select(rx => rx.Inst).Distinct().Count();
                            if (instruments is not null && curUsedT0 < 63
                                && instruments.FirstOrDefault(i => i.Id == ins0T) is { } srcT0)
                            {
                                int nextId = (instruments.Count > 0 ? instruments.Max(i => i.Id) : 0) + 1;
                                if (nextId <= 63)
                                {
                                    InstrumentDef clT0 = srcT0.Clone();
                                    clT0.Sr = sr0Arg;
                                    clT0.Id = nextId;
                                    instruments.Add(clT0);
                                    TrackerRow r0 = chRows[fallback0][0];
                                    r0.Inst = (byte)nextId;
                                    chRows[fallback0][0] = r0;
                                }
                            }
                            else if (totalRows > 1 && chRows[fallback0][1].Cmd == 0)
                            {
                                TrackerRow r1 = chRows[fallback0][1];
                                r1.Cmd = 0x06;
                                r1.Data = sr0Arg;
                                chRows[fallback0][1] = r1;
                            }
                        }
                        else if (chRows[fallback0][0].Cmd == 0x0D && totalRows > 1)
                        {
                            byte mv0Arg = chRows[fallback0][0].Data;
                            if (!revTChs.Any(c => chRows[c][1].Cmd == 0x0D))
                            {
                                int mvNext = revTChs.FirstOrDefault(c => chRows[c][1].Cmd == 0, -1);
                                if (mvNext >= 0)
                                {
                                    TrackerRow r1 = chRows[mvNext][1];
                                    r1.Cmd = 0x0D;
                                    r1.Data = mv0Arg;
                                    chRows[mvNext][1] = r1;
                                }
                            }
                        }
                    }
                    else if (tCh is null)
                    {
                        int cNext = -1;
                        if (r + 1 < totalRows)
                        {
                            foreach (int c in revTChs)
                            {
                                if (chRows[c][r + 1].Cmd == 0 && chRows[c][r + 1].Note is not (>= 0x60 and <= 0xBC))
                                {
                                    cNext = c;
                                    break;
                                }
                            }
                        }

                        if (cNext >= 0)
                        {
                            double prevT = curTempo ?? (6.0 * msT);
                            TrackerRow nextR = chRows[cNext][r + 1];
                            nextR.Cmd = tCmd;
                            nextR.Data = tArg;
                            chRows[cNext][r + 1] = nextR;

                            curTempo = newTempo;
                            curTempoIsInt = newTempoIsInt;
                            tempoLog.Add((r + 1, curTempo.Value, curTempoIsInt));
                            totalFrames += prevT;
                            continue;
                        }

                        int fallbackR = revTChs[0];
                        foreach (int c in revTChs)
                        {
                            if (chRows[c][r].Cmd is not (0x0A or 0x03 or 0x05 or 0x01 or 0x02 or 0x0D))
                            {
                                fallbackR = c;
                                break;
                            }
                        }
                        tCh = fallbackR;
                        if (chRows[fallbackR][r].Cmd == 0x0D && r + 1 < totalRows)
                        {
                            byte mvRArg = chRows[fallbackR][r].Data;
                            if (!revTChs.Any(c => chRows[c][r + 1].Cmd == 0x0D))
                            {
                                int mvNext = revTChs.FirstOrDefault(c => chRows[c][r + 1].Cmd == 0, -1);
                                if (mvNext >= 0)
                                {
                                    TrackerRow r1 = chRows[mvNext][r + 1];
                                    r1.Cmd = 0x0D;
                                    r1.Data = mvRArg;
                                    chRows[mvNext][r + 1] = r1;
                                }
                            }
                        }
                    }

                    int chosen = tCh.Value;
                    TrackerRow chosenRow = chRows[chosen][r];
                    chosenRow.Cmd = tCmd;
                    chosenRow.Data = tArg;
                    chRows[chosen][r] = chosenRow;

                    curTempo = newTempo;
                    curTempoIsInt = newTempoIsInt;
                    if (tempoLog.Count > 0 && tempoLog[^1].Row == r)
                        tempoLog[^1] = (r, curTempo.Value, curTempoIsInt);
                    else
                        tempoLog.Add((r, curTempo.Value, curTempoIsInt));
                }

                totalFrames += curTempo.Value;
            }

            if (enableMicroEq && msT >= 1.0)
            {
                static bool IsProtectedFx(byte cmd) =>
                    cmd is 0x01 or 0x02 or 0x03 or 0x04 or 0x05 or 0x06 or 0x08 or 0x09 or 0x0A or 0x0D or 0x0E or 0x0F;

                int minSafeEqT = Math.Max(3, (int)Math.Ceiling(0.034 * 50.124542124542126 * msT) + 1);
                var eqClaimedRows = new HashSet<int>();
                int[] eqChOrder = numCh == 3 ? [1, 0, 2] : Enumerable.Range(0, numCh).ToArray();
                int[] allEqChs = Enumerable.Range(0, numCh).ToArray();

                foreach (int chM in eqChOrder)
                {
                    var onsetsM = new List<int>();
                    for (int r = 0; r < totalRows; r++)
                    {
                        if (chRows[chM][r].Note is >= 0x60 and <= 0xBC)
                            onsetsM.Add(r);
                    }

                    int idxO = 0;
                    int minPairs = chM == 2 ? 2 : 3;

                    (List<(int R0, int D1, int R1, int D2)> Pairs, int NextIdx) Collect3RowPairs(int startI)
                    {
                        int kI = startI;
                        var pList = new List<(int, int, int, int)>();
                        while (kI + 2 < onsetsM.Count)
                        {
                            int d1 = onsetsM[kI + 1] - onsetsM[kI];
                            int d2 = onsetsM[kI + 2] - onsetsM[kI + 1];
                            if (d1 + d2 == 3 && (d1 == 1 || d1 == 2) && (d2 == 1 || d2 == 2))
                            {
                                pList.Add((onsetsM[kI], d1, onsetsM[kI + 1], d2));
                                kI += 2;
                            }
                            else
                            {
                                break;
                            }
                        }
                        return (pList, kI);
                    }

                    (int? Ch, bool NeedBake) PickEqSlot(int rSlot)
                    {
                        var freeS = new[] { 2, 1, 0 }.Where(c => c < numCh && chRows[c][rSlot].Cmd == 0).ToList();
                        if (freeS.Count > 0)
                        {
                            int picked = freeS.OrderBy(cK => chRows[cK][rSlot].Note is >= 0x60 and <= 0xBC ? 1 : 0).First();
                            return (picked, false);
                        }
                        foreach (int c in new[] { 2, 1, 0 })
                        {
                            if (c < numCh && !IsProtectedFx(chRows[c][rSlot].Cmd))
                                return (c, false);
                        }
                        int srC = -1;
                        foreach (int c in new[] { 2, 1, 0 })
                        {
                            if (c < numCh && chRows[c][rSlot].Cmd == 0x06 && chRows[c][rSlot].Inst > 0)
                            {
                                srC = c;
                                break;
                            }
                        }
                        if (srC >= 0 && instruments is not null)
                        {
                            int usedCnt = chRows.SelectMany(chX => chX).Where(rx => rx.Inst > 0).Select(rx => rx.Inst).Distinct().Count();
                            if (usedCnt < 62)
                                return (srC, true);
                        }
                        return (null, false);
                    }

                    while (idxO + (minPairs * 2 - 1) < onsetsM.Count)
                    {
                        int rStart = onsetsM[idxO];
                        double activeTVal = MusicMath.RoundToInt(6.0 * msT);
                        bool activeTIsInt = true;
                        foreach (var (tkR, tkV, tkIsInt) in tempoLog)
                        {
                            if (tkR <= rStart)
                            {
                                activeTVal = tkV;
                                activeTIsInt = tkIsInt;
                            }
                            else
                            {
                                break;
                            }
                        }

                        int activeT = activeTIsInt ? (int)activeTVal : 0;
                        int t2RowCand = activeTIsInt ? MusicMath.RoundToInt((3.0 * activeT) / 4.0) : 0;
                        int t1RowCand = activeTIsInt ? (3 * activeT - 2 * t2RowCand) : 0;
                        bool canEqTempo =
                            activeTIsInt
                            && activeT >= 4
                            && t2RowCand >= minSafeEqT
                            && t2RowCand != activeT
                            && t1RowCand <= 0x7F;

                        if (canEqTempo && (onsetsM[idxO + 1] - rStart) is 1 or 2 && (onsetsM[idxO + 2] - rStart) == 3)
                        {
                            var (pairsList, kO) = Collect3RowPairs(idxO);
                            if (idxO + 1 < onsetsM.Count)
                            {
                                var (altPairs, altK) = Collect3RowPairs(idxO + 1);
                                if (altPairs.Count > pairsList.Count)
                                {
                                    idxO++;
                                    rStart = onsetsM[idxO];
                                    pairsList = altPairs;
                                    kO = altK;
                                }
                            }

                            if (pairsList.Count >= minPairs)
                            {
                                int rRestore = onsetsM[kO];
                                bool hasExisting0F = false;
                                bool hasOverlap = false;
                                for (int rk = rStart; rk <= rRestore; rk++)
                                {
                                    if (eqClaimedRows.Contains(rk))
                                    {
                                        hasOverlap = true;
                                        break;
                                    }
                                    foreach (int c in allEqChs)
                                    {
                                        if (chRows[c][rk].Cmd is 0x0F or 0x0E)
                                        {
                                            hasExisting0F = true;
                                            break;
                                        }
                                    }
                                    if (hasExisting0F)
                                        break;
                                }

                                var (resCh, resBake) = PickEqSlot(rRestore);

                                var pairOnsetsSet = new HashSet<int>();
                                foreach (var (rA, _, rB, _) in pairsList)
                                {
                                    pairOnsetsSet.Add(rA);
                                    pairOnsetsSet.Add(rB);
                                }

                                int otherConflicts = 0;
                                for (int rk = rStart; rk < rRestore; rk++)
                                {
                                    if (!pairOnsetsSet.Contains(rk))
                                    {
                                        if (allEqChs.Any(oc => oc != chM && chRows[oc][rk].Note is >= 0x60 and <= 0xBC))
                                            otherConflicts++;
                                    }
                                }

                                bool otherEvenMeter = false;
                                foreach (int oc in allEqChs)
                                {
                                    if (oc == chM)
                                        continue;
                                    var ocOns = new List<int>();
                                    for (int rk = rStart; rk <= rRestore; rk++)
                                    {
                                        if (chRows[oc][rk].Note is >= 0x60 and <= 0xBC)
                                            ocOns.Add(rk);
                                    }
                                    if (ocOns.Count >= 3)
                                    {
                                        int evenSteps = 0;
                                        for (int j = 0; j < ocOns.Count - 1; j++)
                                        {
                                            if ((ocOns[j + 1] - ocOns[j]) is 2 or 4)
                                                evenSteps++;
                                        }
                                        if (evenSteps >= 2)
                                        {
                                            otherEvenMeter = true;
                                            break;
                                        }
                                    }
                                }

                                if (!hasExisting0F && !hasOverlap && resCh is { } resChVal && otherConflicts == 0 && !otherEvenMeter)
                                {
                                    int t2Row = t2RowCand;
                                    int t1Row = t1RowCand;
                                    var plannedWrites = new List<(int Ch, int Row, int TVal, bool NeedBake)>();
                                    bool allSlotsValid = true;

                                    foreach (var (rA, dA, rB, dB) in pairsList)
                                    {
                                        int tA = dA == 2 ? t2Row : t1Row;
                                        int tB = dB == 2 ? t2Row : t1Row;
                                        foreach (var (rStep, tVal) in new[] { (rA, tA), (rB, tB) })
                                        {
                                            var (tC, needBake) = PickEqSlot(rStep);
                                            if (tC is not { } tCVal)
                                            {
                                                allSlotsValid = false;
                                                break;
                                            }
                                            plannedWrites.Add((tCVal, rStep, tVal, needBake));
                                        }
                                        if (!allSlotsValid)
                                            break;
                                    }

                                    if (allSlotsValid)
                                    {
                                        var eqBakeCache = new Dictionary<(byte Ins, byte Sr), byte>();
                                        void BakeSrSlot(int cBk, int rBk)
                                        {
                                            if (instruments is null)
                                                return;
                                            TrackerRow bkRow = chRows[cBk][rBk];
                                            byte insBk = bkRow.Inst;
                                            byte srBk = bkRow.Data;
                                            var bkKey = (insBk, srBk);
                                            if (eqBakeCache.TryGetValue(bkKey, out byte cachedNewId))
                                            {
                                                bkRow.Inst = cachedNewId;
                                                chRows[cBk][rBk] = bkRow;
                                                return;
                                            }
                                            if (instruments.FirstOrDefault(i => i.Id == insBk) is { } srcBk)
                                            {
                                                int nextId = (instruments.Count > 0 ? instruments.Max(i => i.Id) : 0) + 1;
                                                if (nextId <= 63)
                                                {
                                                    InstrumentDef cloneIns = srcBk.Clone();
                                                    cloneIns.Sr = srBk;
                                                    cloneIns.Id = nextId;
                                                    instruments.Add(cloneIns);
                                                    byte newId = (byte)nextId;
                                                    eqBakeCache[bkKey] = newId;
                                                    bkRow.Inst = newId;
                                                    chRows[cBk][rBk] = bkRow;
                                                }
                                            }
                                        }

                                        foreach (var (tC, rStep, tVal, needBake) in plannedWrites)
                                        {
                                            if (needBake)
                                                BakeSrSlot(tC, rStep);
                                            TrackerRow rw = chRows[tC][rStep];
                                            rw.Cmd = 0x0F;
                                            rw.Data = (byte)tVal;
                                            chRows[tC][rStep] = rw;
                                        }

                                        if (resBake)
                                            BakeSrSlot(resChVal, rRestore);
                                        TrackerRow resRow = chRows[resChVal][rRestore];
                                        resRow.Cmd = 0x0F;
                                        resRow.Data = (byte)activeT;
                                        chRows[resChVal][rRestore] = resRow;

                                        for (int rk = rStart; rk <= rRestore; rk++)
                                            eqClaimedRows.Add(rk);
                                        tempoLog.Add((rStart, t2Row, true));
                                        tempoLog.Add((rRestore, activeT, true));
                                        tempoLog.Sort((a, b) => a.Row.CompareTo(b.Row));
                                        idxO = kO;
                                        continue;
                                    }
                                }
                            }
                        }

                        idxO++;
                    }
                }
            }
        }

        ChannelAllocator.SyncSid3TempoRows(chRows, totalRows, instruments, tables);

        bool hasExplicitMasterVol = false;
        for (int cMv = 0; cMv < numCh && !hasExplicitMasterVol; cMv++)
        {
            int rLim = Math.Min(totalRows, chRows[cMv].Count);
            for (int rMv = 0; rMv < rLim; rMv++)
            {
                if (chRows[cMv][rMv].Cmd == Gt2Constants.CmdSetMasterVol)
                {
                    hasExplicitMasterVol = true;
                    break;
                }
            }
        }

        int numSidsMv = Math.Max(1, chRows.Count / 3);
        string[] chipModelsMv = DualSid.ResolveSidModels(sidModel, numSidsMv, sidModels);
        if (!hasExplicitMasterVol && !noMasterVol && chipModelsMv.All(m => m == "8580") && quantizedEvents is { Count: > 0 } && totalRows > 0)
        {
            var rowActiveDyns = new List<double>[totalRows];
            for (int r = 0; r < totalRows; r++)
                rowActiveDyns[r] = [];

            foreach (QuantizedEvent e in quantizedEvents)
            {
                int er0 = Math.Max(0, e.R0);
                int er1 = Math.Min(totalRows, e.R1);
                double edyn = e.Dyn;
                for (int rk = er0; rk < er1; rk++)
                    rowActiveDyns[rk].Add(edyn);
            }

            double?[] rowDyn = new double?[totalRows];
            for (int r = 0; r < totalRows; r++)
            {
                if (rowActiveDyns[r].Count > 0)
                    rowDyn[r] = rowActiveDyns[r].Average();
            }

            var validAvgs = new List<double>();
            double lastValid = 0.75;
            double[] smoothedDyn = new double[totalRows];
            for (int r = 0; r < totalRows; r++)
            {
                int wStart = Math.Max(0, r - 3);
                int wEnd = Math.Min(totalRows, r + 5);
                double sumW = 0.0;
                int cntW = 0;
                for (int k = wStart; k < wEnd; k++)
                {
                    if (rowDyn[k] is { } v)
                    {
                        sumW += v;
                        cntW++;
                    }
                }

                double avgV;
                if (cntW > 0)
                {
                    avgV = sumW / cntW;
                    lastValid = avgV;
                    validAvgs.Add(avgV);
                }
                else
                {
                    avgV = lastValid;
                }
                smoothedDyn[r] = avgV;
            }

            if (validAvgs.Count == 0)
                validAvgs.Add(0.75);
            validAvgs.Sort();

            int nSa = validAvgs.Count;
            double p15 = validAvgs[Math.Max(0, (int)(0.15 * (nSa - 1)))];
            double p50 = validAvgs[Math.Max(0, (int)(0.50 * (nSa - 1)))];
            double p90 = validAvgs[Math.Max(0, (int)(0.90 * (nSa - 1)))];
            double dynSpan = p90 - p15;

            byte DynToMv(double avgV)
            {
                if (dynSpan < 0.06)
                {
                    if (p50 >= 0.85) return 15;
                    if (p50 >= 0.72) return 14;
                    if (p50 >= 0.58) return 13;
                    return 12;
                }
                double rel = (avgV - p15) / Math.Max(0.08, dynSpan);
                if (avgV < 0.35) return 10;
                if (rel < 0.15) return 11;
                if (rel < 0.38) return 12;
                if (rel < 0.65) return 13;
                if (rel < 0.88) return 14;
                return 15;
            }

            byte[] desiredMv = new byte[totalRows];
            for (int r = 0; r < totalRows; r++)
                desiredMv[r] = DynToMv(smoothedDyn[r]);

            int[] chipChs = new[] { 2, 1, 0 }.Where(cK => cK < chRows.Count).ToArray();
            if (chipChs.Length > 0)
            {
                int curV = 15;
                byte target0 = desiredMv[0];
                int lastMvR = 0;
                bool placedMv = false;
                foreach (int rMv in new[] { 0, 1 })
                {
                    if (rMv >= totalRows)
                        break;
                    foreach (int c in chipChs.OrderBy(cK => chRows[cK][rMv].Note is >= 0x60 and <= 0xBC ? 1 : 0))
                    {
                        if (chRows[c][rMv].Cmd == 0)
                        {
                            TrackerRow rw = chRows[c][rMv];
                            rw.Cmd = 0x0D;
                            rw.Data = target0;
                            chRows[c][rMv] = rw;
                            curV = target0;
                            lastMvR = rMv;
                            placedMv = true;
                            break;
                        }
                    }
                    if (placedMv)
                        break;
                }

                for (int r = 4; r < totalRows; r++)
                {
                    int t = desiredMv[r];
                    if (t == curV)
                        continue;
                    int stepDir = t > curV ? 1 : -1;
                    int minStepGap = Math.Abs(t - curV) >= 2 ? 4 : 6;
                    if ((r - lastMvR) < minStepGap)
                        continue;

                    int checkEnd = Math.Min(totalRows, r + 4);
                    bool sustained = true;
                    for (int k = r; k < checkEnd; k++)
                    {
                        if ((desiredMv[k] - curV) * stepDir <= 0)
                        {
                            sustained = false;
                            break;
                        }
                    }
                    if (!sustained)
                        continue;

                    byte nextV = (byte)(curV + stepDir);
                    foreach (int rTry in new[] { r, Math.Min(totalRows - 1, r + 1) })
                    {
                        bool placedStep = false;
                        foreach (int c in chipChs.OrderBy(cK => chRows[cK][rTry].Note is >= 0x60 and <= 0xBC ? 1 : 0))
                        {
                            if (chRows[c][rTry].Cmd == 0)
                            {
                                TrackerRow rw = chRows[c][rTry];
                                rw.Cmd = 0x0D;
                                rw.Data = nextV;
                                chRows[c][rTry] = rw;
                                curV = nextV;
                                lastMvR = rTry;
                                placedStep = true;
                                break;
                            }
                        }
                        if (placedStep)
                            break;
                    }
                }
            }
        }

        var publicLog = tempoLog.Select(x => (x.Row, x.Tempo)).ToList();
        return (totalFrames / effFps, publicLog);
    }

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
            if (tables.StL.Count < 250)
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
