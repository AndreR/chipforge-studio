namespace ChipForge.Core;

public static partial class ChannelAllocator
{
    /// <summary>
    /// Folds a raw semitone interval above the bass into close position (3..9 or 12 semitones)
    /// without inventing non-chord fifths from octave doublings.
    /// </summary>
    public static int? FoldChordInterval(int diff)
    {
        if (diff <= 0)
            return null;
        if (diff == 12)
            return 12;
        int d = MusicMath.Mod(diff, 12);
        if (d == 0)
            return null;
        if (d is 3 or 4 or 5 or 7 or 8 or 9)
            return d;
        return null;
    }

    public static void SyncSid3TempoRows(TrackerRow[][] chRows, int totalRows, List<InstrumentDef>? instruments = null, SongTables? tables = null) =>
        SyncSid3TempoRowsCore(chRows, totalRows, instruments, tables);

    internal static void SyncSid3TempoRows(IReadOnlyList<IList<TrackerRow>> chRows, int totalRows, List<InstrumentDef>? instruments = null, SongTables? tables = null) =>
        SyncSid3TempoRowsCore(chRows, totalRows, instruments, tables);

    private static void SyncSid3TempoRowsCore(IReadOnlyList<IList<TrackerRow>> chRows, int totalRows, List<InstrumentDef>? instruments, SongTables? tables)
    {
        if (chRows.Count < 9 || totalRows <= 0)
            return;

        var sid3BakeCache = new Dictionary<(string Kind, int Ins, byte Arg), int>();
        var activeSid3Inst = new int[3];
        bool touchedSid3Filter = false;

        for (int r = 0; r < totalRows; r++)
        {
            for (int c3 = 6; c3 <= 8; c3++)
            {
                if (chRows[c3][r].Inst > 0)
                    activeSid3Inst[c3 - 6] = chRows[c3][r].Inst;
            }

            (byte Cmd, byte Arg)? globT = null;
            for (int cg = 0; cg < 6; cg++)
            {
                byte cmdG = chRows[cg][r].Cmd;
                byte argG = chRows[cg][r].Data;
                if (cmdG == Gt2Constants.CmdFunkTempo)
                {
                    globT = (Gt2Constants.CmdFunkTempo, 0x00);
                    break;
                }
                if (cmdG == Gt2Constants.CmdSetTempo && argG < 0x80)
                {
                    globT = (Gt2Constants.CmdSetTempo, argG);
                    break;
                }
            }
            if (globT is not { } gt)
                continue;

            byte sid3Arg = (byte)(0x80 | (gt.Arg & 0x7F));
            for (int c3 = 6; c3 <= 8; c3++)
            {
                var row3 = chRows[c3][r];
                byte curCmd = row3.Cmd;
                byte curArg = row3.Data;
                int curIns = row3.Inst;
                if (curCmd == Gt2Constants.CmdSetTempo && curArg == sid3Arg)
                    continue;

                if (curCmd == Gt2Constants.CmdSetFilterPtr)
                {
                    touchedSid3Filter = true;
                    bool canBakeFp = curIns > 0
                        && instruments is not null
                        && curIns <= instruments.Count
                        && row3.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax;

                    if (canBakeFp)
                    {
                        for (int oc = 6; oc <= 8; oc++)
                        {
                            if (oc == c3)
                                continue;
                            var oCell = chRows[oc][r];
                            if (oCell.Cmd == Gt2Constants.CmdSetFilterPtr && oCell.Data > 0 && oCell.Data != curArg)
                            {
                                canBakeFp = false;
                                break;
                            }
                            if (oCell.Cmd != Gt2Constants.CmdSetFilterPtr
                                && oCell.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax
                                && oCell.Cmd != Gt2Constants.CmdTonePorta)
                            {
                                int oInst = activeSid3Inst[oc - 6];
                                if (oInst >= 1 && oInst <= instruments!.Count
                                    && instruments[oInst - 1].FtPtr > 0
                                    && instruments[oInst - 1].FtPtr != curArg)
                                {
                                    canBakeFp = false;
                                    break;
                                }
                            }
                        }
                    }

                    bool bakedFp = false;
                    if (canBakeFp)
                    {
                        var bkK = ("fp", curIns, curArg);
                        if (sid3BakeCache.TryGetValue(bkK, out int newId))
                        {
                            row3.Inst = (byte)newId;
                            activeSid3Inst[c3 - 6] = newId;
                            bakedFp = true;
                        }
                        else if (instruments!.Count < Gt2Constants.MaxInstruments)
                        {
                            var cl = instruments[curIns - 1].Clone();
                            cl.Id = instruments.Count + 1;
                            cl.FtPtr = curArg;
                            cl.IsPerNoteFilter = true;
                            instruments.Add(cl);
                            newId = cl.Id;
                            sid3BakeCache[bkK] = newId;
                            row3.Inst = (byte)newId;
                            activeSid3Inst[c3 - 6] = newId;
                            bakedFp = true;
                        }
                    }
                    if (!bakedFp && r + 1 < totalRows)
                    {
                        bool nextHasFpCmd = chRows[6][r + 1].Cmd == Gt2Constants.CmdSetFilterPtr
                            || chRows[7][r + 1].Cmd == Gt2Constants.CmdSetFilterPtr
                            || chRows[8][r + 1].Cmd == Gt2Constants.CmdSetFilterPtr;
                        if (!nextHasFpCmd)
                        {
                            foreach (int cDef in new[] { 8, 7, 6 })
                            {
                                if (chRows[cDef][r + 1].Cmd != Gt2Constants.CmdNone)
                                    continue;
                                bool higherOverwrites = false;
                                if (instruments is not null)
                                {
                                    for (int hc = cDef + 1; hc <= 8; hc++)
                                    {
                                        var hCell = chRows[hc][r + 1];
                                        if (hCell.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax
                                            && hCell.Cmd != Gt2Constants.CmdTonePorta)
                                        {
                                            int hInst = hCell.Inst > 0 ? hCell.Inst : activeSid3Inst[hc - 6];
                                            if (hInst >= 1 && hInst <= instruments.Count
                                                && instruments[hInst - 1].FtPtr > 0
                                                && instruments[hInst - 1].FtPtr != curArg)
                                            {
                                                higherOverwrites = true;
                                                break;
                                            }
                                        }
                                    }
                                }
                                if (higherOverwrites)
                                    continue;

                                var nextRow = chRows[cDef][r + 1];
                                nextRow.Cmd = Gt2Constants.CmdSetFilterPtr;
                                nextRow.Data = curArg;
                                chRows[cDef][r + 1] = nextRow;
                                break;
                            }
                        }
                    }
                }
                else if (curCmd == Gt2Constants.CmdSetSr && curIns > 0 && instruments is not null && curIns <= instruments.Count)
                {
                    var bkK = ("sr", curIns, curArg);
                    if (sid3BakeCache.TryGetValue(bkK, out int newId))
                    {
                        row3.Inst = (byte)newId;
                        activeSid3Inst[c3 - 6] = newId;
                    }
                    else if (instruments.Count < Gt2Constants.MaxInstruments)
                    {
                        var cl = instruments[curIns - 1].Clone();
                        cl.Id = instruments.Count + 1;
                        cl.Sr = curArg;
                        instruments.Add(cl);
                        newId = cl.Id;
                        sid3BakeCache[bkK] = newId;
                        row3.Inst = (byte)newId;
                        activeSid3Inst[c3 - 6] = newId;
                    }
                }
                else if (curCmd == Gt2Constants.CmdSetMasterVol)
                {
                    bool preservedMv = false;
                    if (r + 1 < totalRows)
                    {
                        bool nextRowHasMv = chRows[6][r + 1].Cmd == Gt2Constants.CmdSetMasterVol
                            || chRows[7][r + 1].Cmd == Gt2Constants.CmdSetMasterVol
                            || chRows[8][r + 1].Cmd == Gt2Constants.CmdSetMasterVol;
                        if (nextRowHasMv)
                        {
                            preservedMv = true;
                        }
                        else
                        {
                            foreach (int cDef in new[] { 6, 7, 8 })
                            {
                                if (chRows[cDef][r + 1].Cmd == Gt2Constants.CmdNone)
                                {
                                    var nextRow = chRows[cDef][r + 1];
                                    nextRow.Cmd = Gt2Constants.CmdSetMasterVol;
                                    nextRow.Data = curArg;
                                    chRows[cDef][r + 1] = nextRow;
                                    preservedMv = true;
                                    break;
                                }
                            }
                            if (!preservedMv && instruments is not null)
                            {
                                foreach (int cDef in new[] { 6, 7, 8 })
                                {
                                    byte nextCmd = chRows[cDef][r + 1].Cmd;
                                    byte nextArg = chRows[cDef][r + 1].Data;
                                    int nextIns = chRows[cDef][r + 1].Inst;
                                    byte nextNote = chRows[cDef][r + 1].Note;
                                    if (nextCmd == Gt2Constants.CmdSetSr
                                        && nextNote is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax
                                        && nextIns > 0 && nextIns <= instruments.Count)
                                    {
                                        var bkSr = ("sr", nextIns, nextArg);
                                        if (!sid3BakeCache.TryGetValue(bkSr, out int newId))
                                        {
                                            if (instruments.Count >= Gt2Constants.MaxInstruments)
                                                continue;
                                            var cl = instruments[nextIns - 1].Clone();
                                            cl.Id = instruments.Count + 1;
                                            cl.Sr = nextArg;
                                            instruments.Add(cl);
                                            newId = cl.Id;
                                            sid3BakeCache[bkSr] = newId;
                                        }
                                        var nextRow = chRows[cDef][r + 1];
                                        nextRow.Inst = (byte)newId;
                                        nextRow.Cmd = Gt2Constants.CmdSetMasterVol;
                                        nextRow.Data = curArg;
                                        chRows[cDef][r + 1] = nextRow;
                                        preservedMv = true;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                    if (!preservedMv && r == totalRows - 1)
                        continue;
                }

                row3.Cmd = Gt2Constants.CmdSetTempo;
                row3.Data = sid3Arg;
                chRows[c3][r] = row3;
            }
        }

        if (touchedSid3Filter && instruments is not null && tables is not null && chRows is not TrackerRow[][])
        {
            var sid3Arr = new TrackerRow[chRows.Count][];
            for (int c = 0; c < chRows.Count; c++)
                sid3Arr[c] = chRows[c] is TrackerRow[] arr ? arr : chRows[c].ToArray();
            Stage3Fx.EnforceChipZeroFilterConflicts(sid3Arr, totalRows, instruments, tables, DualSid.ChipChannels(2));
            for (int c = 6; c < 9; c++)
            {
                var src = sid3Arr[c];
                var dst = chRows[c];
                for (int r = 0; r < totalRows; r++)
                    dst[r] = src[r];
            }
        }
    }

    public static (double DurationSec, List<(int Row, double Tempo)> TempoLog) ApplyExpressiveMidiTempos(
        TrackerRow[][] chRows,
        IReadOnlyList<(int Tick, int TempoUs)>? tempos,
        int minT,
        double grid,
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
        IEnumerable<string>? sidModels = null,
        bool isNtsc = false)
    {
        if (totalRows <= 0)
            return (0.0, []);

        var effTempos = tempos is { Count: > 0 } ? tempos : [(0, 500000)];
        int numCh = chRows.Length;
        int[] revTChs = numCh >= 6 ? [2, 1, 0] : Enumerable.Range(0, numCh).Reverse().ToArray();
        double msT = multispeed == 0 ? 0.5 : Math.Max(1, multispeed);
        double baseFps = isNtsc ? GmPrograms.NtscFps : GmPrograms.PalFps;
        double effFps = baseFps * msT;
        double totalFrames = 0.0;
        var tempoLog = new List<(int Row, double Tempo)>();

        if (overrideTempo is { } ovTempo)
        {
            int ot = Math.Max(3, Math.Min(0x7F, MusicMath.RoundToInt(ovTempo * msT)));
            int freeC = revTChs.FirstOrDefault(c => chRows[c][0].Cmd == Gt2Constants.CmdNone, -1);
            if (freeC < 0)
                freeC = revTChs.FirstOrDefault(c => chRows[c][0].Cmd is not (Gt2Constants.CmdSetFilterPtr or Gt2Constants.CmdTonePorta or Gt2Constants.CmdSetSr or Gt2Constants.CmdSetMasterVol), 0);
            chRows[freeC][0].Cmd = Gt2Constants.CmdSetTempo;
            chRows[freeC][0].Data = (byte)ot;
            totalFrames = totalRows * (double)ot;
            tempoLog.Add((0, ot));
        }
        else
        {
            int? AddStPair(int lV, int rV)
            {
                if (tables is null)
                    return null;
                byte lB = (byte)(lV & 0xFF);
                byte rB = (byte)(rV & 0xFF);
                for (int idxS = 0; idxS < tables.StL.Count; idxS++)
                {
                    if (tables.StL[idxS] == lB && tables.StR[idxS] == rB)
                        return idxS + 1;
                }
                if (tables.StL.Count >= Gt2Constants.MaxTableRows)
                    return null;
                tables.StL.Add(lB);
                tables.StR.Add(rB);
                return tables.StL.Count;
            }

            int GetTempoUsAt(double tick)
            {
                int curUs = effTempos[0].TempoUs;
                foreach (var (tk, tus) in effTempos)
                {
                    if (tk <= tick)
                        curUs = tus;
                    else
                        break;
                }
                return curUs;
            }

            double? curTempo = null;
            int? stropheMod = null;
            if (stropheStride is { } ss && totalRows > ss && ss > 16)
                stropheMod = ss;
            else if (origTotalRows is { } otr && totalRows > otr && otr > 16)
                stropheMod = otr - 2;

            int finalStropheStart = stropheMod is { } sm ? (Math.Max(0, totalRows - 4) / sm) * sm : 0;
            int ritCutoffR = stropheMod is { } sm2 ? (int)(sm2 * 0.88) : 0;
            int preRitTus = GetTempoUsAt(minT + Math.Min(10, Math.Max(1, (int)(grid / 4.0))));

            for (int r = 0; r < totalRows; r++)
            {
                int effR = stropheMod is { } sm3
                    ? (r >= finalStropheStart ? (r - finalStropheStart) : MusicMath.Mod(r, sm3))
                    : r;
                double tick = minT + effR * grid;
                double sampleTick = effR == 0 ? (tick + Math.Min(10, Math.Max(1, (int)(grid / 4.0)))) : tick;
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

                double ef = (grid / Math.Max(1, division)) * (tus / 1000000.0) * effFps;
                ef = Math.Max(3.0, Math.Min(0x7F, Math.Min(64.0 * msT, ef)));

                int nFloor = (int)Math.Floor(ef);
                bool useFunk = tables is not null &&
                               nFloor >= 3 &&
                               nFloor + 1 <= 0x7F &&
                               (ef - nFloor) >= 0.28 &&
                               (ef - nFloor) <= 0.72;

                double newTempo;
                byte? tCmd = null;
                byte? tArg = null;
                if (curTempo is null || Math.Abs(ef - curTempo.Value) >= 0.65)
                {
                    if (useFunk)
                    {
                        int? stPtr = AddStPair(nFloor, nFloor + 1);
                        if (stPtr is { } sp)
                        {
                            newTempo = nFloor + 0.5;
                            tCmd = Gt2Constants.CmdFunkTempo;
                            tArg = (byte)sp;
                        }
                        else
                        {
                            newTempo = Math.Max(3, Math.Min(0x7F, (int)(ef + 0.5)));
                            tCmd = Gt2Constants.CmdSetTempo;
                            tArg = (byte)newTempo;
                        }
                    }
                    else
                    {
                        newTempo = Math.Max(3, Math.Min(0x7F, (int)(ef + 0.5)));
                        tCmd = Gt2Constants.CmdSetTempo;
                        tArg = (byte)newTempo;
                    }
                }
                else
                {
                    newTempo = curTempo.Value;
                }

                if (curTempo is null || newTempo != curTempo.Value)
                {
                    int existingT = revTChs.FirstOrDefault(c => chRows[c][r].Cmd is Gt2Constants.CmdSetTempo or Gt2Constants.CmdFunkTempo, -1);
                    if (existingT >= 0 && tCmd is { } tc && tArg is { } ta)
                    {
                        chRows[existingT][r].Cmd = tc;
                        chRows[existingT][r].Data = ta;
                        curTempo = newTempo;
                        if (tempoLog.Count > 0 && tempoLog[^1].Row == r)
                            tempoLog[^1] = (r, curTempo.Value);
                        else
                            tempoLog.Add((r, curTempo.Value));
                        totalFrames += curTempo.Value;
                        continue;
                    }

                    int tCh = -1;
                    var freeChs = revTChs.Where(c => chRows[c][r].Cmd == Gt2Constants.CmdNone).ToList();
                    if (freeChs.Count > 0)
                    {
                        freeChs.Sort((a, b) => (chRows[a][r].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax ? 1 : 0).CompareTo(chRows[b][r].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax ? 1 : 0));
                        tCh = freeChs[0];
                    }
                    else
                    {
                        var candChs = revTChs.Where(c => chRows[c][r].Cmd is not (Gt2Constants.CmdSetFilterPtr or Gt2Constants.CmdTonePorta or Gt2Constants.CmdSetSr or Gt2Constants.CmdFunkTempo or Gt2Constants.CmdSetTempo or Gt2Constants.CmdPortaUp or Gt2Constants.CmdPortaDown or Gt2Constants.CmdSetAd or Gt2Constants.CmdSetMasterVol)).ToList();
                        if (candChs.Count > 0)
                        {
                            candChs.Sort((a, b) => (chRows[a][r].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax ? 1 : 0).CompareTo(chRows[b][r].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax ? 1 : 0));
                            tCh = candChs[0];
                        }
                    }

                    if (tCh < 0 && r == 0)
                    {
                        tCh = revTChs.FirstOrDefault(c => chRows[c][0].Cmd is not (Gt2Constants.CmdSetFilterPtr or Gt2Constants.CmdTonePorta or Gt2Constants.CmdSetAd or Gt2Constants.CmdPortaUp or Gt2Constants.CmdPortaDown or Gt2Constants.CmdSetMasterVol), revTChs[0]);
                        if (chRows[tCh][0].Cmd == Gt2Constants.CmdSetSr)
                        {
                            byte sr0Arg = chRows[tCh][0].Data;
                            int ins0T = chRows[tCh][0].Inst;
                            var usedT0 = new HashSet<int>();
                            foreach (var chX in chRows)
                                foreach (var rx in chX)
                                    if (rx.Inst > 0) usedT0.Add(rx.Inst);
                            if (instruments is not null && ins0T >= 1 && ins0T <= instruments.Count && usedT0.Count < Gt2Constants.MaxInstruments)
                            {
                                var clT0 = instruments[ins0T - 1].Clone();
                                clT0.Id = instruments.Count + 1;
                                clT0.Sr = sr0Arg;
                                instruments.Add(clT0);
                                chRows[tCh][0].Inst = (byte)clT0.Id;
                            }
                            else if (totalRows > 1 && chRows[tCh][1].Cmd == Gt2Constants.CmdNone)
                            {
                                chRows[tCh][1].Cmd = Gt2Constants.CmdSetSr;
                                chRows[tCh][1].Data = sr0Arg;
                            }
                        }
                        else if (chRows[tCh][0].Cmd == Gt2Constants.CmdSetMasterVol && totalRows > 1)
                        {
                            byte mv0Arg = chRows[tCh][0].Data;
                            if (!revTChs.Any(c => chRows[c][1].Cmd == Gt2Constants.CmdSetMasterVol))
                            {
                                int mvNext = revTChs.FirstOrDefault(c => chRows[c][1].Cmd == Gt2Constants.CmdNone, -1);
                                if (mvNext >= 0)
                                {
                                    chRows[mvNext][1].Cmd = Gt2Constants.CmdSetMasterVol;
                                    chRows[mvNext][1].Data = mv0Arg;
                                }
                            }
                        }
                    }
                    else if (tCh < 0)
                    {
                        int cNext = revTChs.FirstOrDefault(c => r + 1 < totalRows && chRows[c][r + 1].Cmd == Gt2Constants.CmdNone && chRows[c][r + 1].Note is not (>= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax), -1);
                        if (cNext >= 0 && tCmd is { } tc2 && tArg is { } ta2)
                        {
                            double prevT = curTempo ?? (6.0 * msT);
                            chRows[cNext][r + 1].Cmd = tc2;
                            chRows[cNext][r + 1].Data = ta2;
                            curTempo = newTempo;
                            tempoLog.Add((r + 1, curTempo.Value));
                            totalFrames += prevT;
                            continue;
                        }
                        tCh = revTChs.FirstOrDefault(c => chRows[c][r].Cmd is not (Gt2Constants.CmdSetFilterPtr or Gt2Constants.CmdTonePorta or Gt2Constants.CmdSetAd or Gt2Constants.CmdPortaUp or Gt2Constants.CmdPortaDown or Gt2Constants.CmdSetMasterVol), revTChs[0]);
                        if (chRows[tCh][r].Cmd == Gt2Constants.CmdSetMasterVol && r + 1 < totalRows)
                        {
                            byte mvRArg = chRows[tCh][r].Data;
                            if (!revTChs.Any(c => chRows[c][r + 1].Cmd == Gt2Constants.CmdSetMasterVol))
                            {
                                int mvNext = revTChs.FirstOrDefault(c => chRows[c][r + 1].Cmd == Gt2Constants.CmdNone, -1);
                                if (mvNext >= 0)
                                {
                                    chRows[mvNext][r + 1].Cmd = Gt2Constants.CmdSetMasterVol;
                                    chRows[mvNext][r + 1].Data = mvRArg;
                                }
                            }
                        }
                    }

                    if (tCmd is { } tc3 && tArg is { } ta3)
                    {
                        chRows[tCh][r].Cmd = tc3;
                        chRows[tCh][r].Data = ta3;
                    }
                    curTempo = newTempo;
                    if (tempoLog.Count > 0 && tempoLog[^1].Row == r)
                        tempoLog[^1] = (r, curTempo.Value);
                    else
                        tempoLog.Add((r, curTempo.Value));
                }

                totalFrames += curTempo.Value;
            }

            if (enableMicroEq && msT >= 1.0)
            {
                HashSet<byte> protectedFx =
                [
                    Gt2Constants.CmdPortaUp,
                    Gt2Constants.CmdPortaDown,
                    Gt2Constants.CmdTonePorta,
                    Gt2Constants.CmdVibrato,
                    Gt2Constants.CmdSetAd,
                    Gt2Constants.CmdSetSr,
                    Gt2Constants.CmdSetWavePtr,
                    Gt2Constants.CmdSetPulsePtr,
                    Gt2Constants.CmdSetFilterPtr,
                    Gt2Constants.CmdSetMasterVol,
                    Gt2Constants.CmdFunkTempo,
                    Gt2Constants.CmdSetTempo
                ];
                int minSafeEqT = Math.Max(3, (int)Math.Ceiling(0.034 * effFps) + 1);
                var eqClaimedRows = new HashSet<int>();
                int[] eqChOrder = numCh == 3 ? [1, 0, 2] : Enumerable.Range(0, numCh).ToArray();

                foreach (int chM in eqChOrder)
                {
                    var onsetsM = new List<int>();
                    for (int r = 0; r < totalRows; r++)
                    {
                        if (chRows[chM][r].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                            onsetsM.Add(r);
                    }

                    (List<(int Ra, int Da, int Rb, int Db)> PList, int Ki) Collect3RowPairs(int startI)
                    {
                        int ki = startI;
                        var pList = new List<(int, int, int, int)>();
                        while (ki + 2 < onsetsM.Count)
                        {
                            int d1 = onsetsM[ki + 1] - onsetsM[ki];
                            int d2 = onsetsM[ki + 2] - onsetsM[ki + 1];
                            if (d1 + d2 == 3 && (d1 is 1 or 2) && (d2 is 1 or 2))
                            {
                                pList.Add((onsetsM[ki], d1, onsetsM[ki + 1], d2));
                                ki += 2;
                            }
                            else
                            {
                                break;
                            }
                        }
                        return (pList, ki);
                    }

                    int idxO = 0;
                    int minPairs = chM == 2 ? 2 : 3;
                    while (idxO + (minPairs * 2 - 1) < onsetsM.Count)
                    {
                        int rStart = onsetsM[idxO];
                        double activeTVal = MusicMath.RoundToInt(6.0 * msT);
                        foreach (var (tkR, tkV) in tempoLog)
                        {
                            if (tkR <= rStart)
                                activeTVal = tkV;
                            else
                                break;
                        }

                        bool isIntTempo = Math.Abs(activeTVal - Math.Round(activeTVal)) < 1e-9;
                        int activeT = (int)Math.Round(activeTVal);
                        int t2RowCand = isIntTempo ? MusicMath.RoundToInt((3.0 * activeT) / 4.0) : 0;
                        int t1RowCand = isIntTempo ? (3 * activeT - 2 * t2RowCand) : 0;
                        bool canEqTempo = isIntTempo &&
                                          activeT >= 4 &&
                                          t2RowCand >= minSafeEqT &&
                                          t2RowCand != activeT &&
                                          t1RowCand <= 0x7F;

                        if (canEqTempo && (onsetsM[idxO + 1] - rStart) is (1 or 2) && (onsetsM[idxO + 2] - rStart) == 3)
                        {
                            var (pairsList, ko) = Collect3RowPairs(idxO);
                            if (idxO + 1 < onsetsM.Count)
                            {
                                var (altPairs, altK) = Collect3RowPairs(idxO + 1);
                                if (altPairs.Count > pairsList.Count)
                                {
                                    idxO++;
                                    rStart = onsetsM[idxO];
                                    pairsList = altPairs;
                                    ko = altK;
                                }
                            }

                            if (pairsList.Count >= minPairs)
                            {
                                int rRestore = onsetsM[ko];
                                bool hasExisting0F = false;
                                bool hasOverlap = false;
                                for (int rk = rStart; rk <= rRestore; rk++)
                                {
                                    if (eqClaimedRows.Contains(rk))
                                        hasOverlap = true;
                                    for (int c = 0; c < numCh; c++)
                                    {
                                        if (chRows[c][rk].Cmd is Gt2Constants.CmdSetTempo or Gt2Constants.CmdFunkTempo)
                                            hasExisting0F = true;
                                    }
                                }

                                (int? Ch, bool Bake) PickEqSlot(int rSlot)
                                {
                                    var freeS = new[] { 2, 1, 0 }.Where(c => c < numCh && chRows[c][rSlot].Cmd == Gt2Constants.CmdNone).ToList();
                                    if (freeS.Count > 0)
                                    {
                                        freeS.Sort((a, b) => (chRows[a][rSlot].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax ? 1 : 0).CompareTo(chRows[b][rSlot].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax ? 1 : 0));
                                        return (freeS[0], false);
                                    }
                                    int nonProt = new[] { 2, 1, 0 }.FirstOrDefault(c => c < numCh && !protectedFx.Contains(chRows[c][rSlot].Cmd), -1);
                                    if (nonProt >= 0)
                                        return (nonProt, false);
                                    int srC = new[] { 2, 1, 0 }.FirstOrDefault(c => c < numCh && chRows[c][rSlot].Cmd == Gt2Constants.CmdSetSr && chRows[c][rSlot].Inst > 0, -1);
                                    if (srC >= 0 && instruments is not null)
                                    {
                                        var usedEq = new HashSet<int>();
                                        foreach (var chX in chRows)
                                            foreach (var rx in chX)
                                                if (rx.Inst > 0) usedEq.Add(rx.Inst);
                                        if (usedEq.Count < 62)
                                            return (srC, true);
                                    }
                                    return (null, false);
                                }

                                var (resCh, resBake) = PickEqSlot(rRestore);
                                var pairOnsetsSet = new HashSet<int>();
                                foreach (var (ra, _, rb, _) in pairsList)
                                {
                                    pairOnsetsSet.Add(ra);
                                    pairOnsetsSet.Add(rb);
                                }
                                int otherConflicts = 0;
                                for (int rk = rStart; rk < rRestore; rk++)
                                {
                                    if (!pairOnsetsSet.Contains(rk))
                                    {
                                        for (int oc = 0; oc < numCh; oc++)
                                        {
                                            if (oc != chM && chRows[oc][rk].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                                                otherConflicts++;
                                        }
                                    }
                                }
                                bool otherEvenMeter = false;
                                for (int oc = 0; oc < numCh; oc++)
                                {
                                    if (oc == chM)
                                        continue;
                                    var ocOns = new List<int>();
                                    for (int rk = rStart; rk <= rRestore; rk++)
                                    {
                                        if (chRows[oc][rk].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                                            ocOns.Add(rk);
                                    }
                                    if (ocOns.Count >= 3)
                                    {
                                        int evenSteps = 0;
                                        for (int k = 0; k < ocOns.Count - 1; k++)
                                        {
                                            if ((ocOns[k + 1] - ocOns[k]) is 2 or 4)
                                                evenSteps++;
                                        }
                                        if (evenSteps >= 2)
                                        {
                                            otherEvenMeter = true;
                                            break;
                                        }
                                    }
                                }

                                if (!hasExisting0F && !hasOverlap && resCh is { } rCh && otherConflicts == 0 && !otherEvenMeter)
                                {
                                    int t2Row = t2RowCand;
                                    int t1Row = t1RowCand;
                                    var plannedWrites = new List<(int Tc, int RStep, int TVal, bool NeedBake)>();
                                    bool allSlotsValid = true;
                                    foreach (var (ra, da, rb, db) in pairsList)
                                    {
                                        int tA = da == 2 ? t2Row : t1Row;
                                        int tB = db == 2 ? t2Row : t1Row;
                                        foreach (var (rStep, tVal) in new[] { (ra, tA), (rb, tB) })
                                        {
                                            var (tc, needBake) = PickEqSlot(rStep);
                                            if (tc is not { } tcVal)
                                            {
                                                allSlotsValid = false;
                                                break;
                                            }
                                            plannedWrites.Add((tcVal, rStep, tVal, needBake));
                                        }
                                        if (!allSlotsValid)
                                            break;
                                    }

                                    if (allSlotsValid)
                                    {
                                        var eqBakeCache = new Dictionary<(int Ins, byte Sr), int>();
                                        void BakeSrSlot(int cBk, int rBk)
                                        {
                                            int insBk = chRows[cBk][rBk].Inst;
                                            byte srBk = chRows[cBk][rBk].Data;
                                            var bkKey = (insBk, srBk);
                                            if (eqBakeCache.TryGetValue(bkKey, out int cachedId))
                                            {
                                                chRows[cBk][rBk].Inst = (byte)cachedId;
                                                return;
                                            }
                                            if (instruments is not null && insBk >= 1 && insBk <= instruments.Count)
                                            {
                                                var cloneIns = instruments[insBk - 1].Clone();
                                                cloneIns.Id = instruments.Count + 1;
                                                cloneIns.Sr = srBk;
                                                instruments.Add(cloneIns);
                                                eqBakeCache[bkKey] = cloneIns.Id;
                                                chRows[cBk][rBk].Inst = (byte)cloneIns.Id;
                                            }
                                        }

                                        foreach (var (tc, rStep, tVal, needBake) in plannedWrites)
                                        {
                                            if (needBake)
                                                BakeSrSlot(tc, rStep);
                                            chRows[tc][rStep].Cmd = Gt2Constants.CmdSetTempo;
                                            chRows[tc][rStep].Data = (byte)tVal;
                                        }
                                        if (resBake)
                                            BakeSrSlot(rCh, rRestore);
                                        chRows[rCh][rRestore].Cmd = Gt2Constants.CmdSetTempo;
                                        chRows[rCh][rRestore].Data = (byte)activeT;
                                        for (int rk = rStart; rk <= rRestore; rk++)
                                            eqClaimedRows.Add(rk);
                                        tempoLog.Add((rStart, t2Row));
                                        tempoLog.Add((rRestore, activeT));
                                        tempoLog.Sort((a, b) => a.Row.CompareTo(b.Row));
                                        idxO = ko;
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

        SyncSid3TempoRows(chRows, totalRows, instruments, tables);

        bool hasExplicitMasterVol = false;
        for (int cMv = 0; cMv < numCh && !hasExplicitMasterVol; cMv++)
        {
            int rLim = Math.Min(totalRows, chRows[cMv].Length);
            for (int rMv = 0; rMv < rLim; rMv++)
            {
                if (chRows[cMv][rMv].Cmd == Gt2Constants.CmdSetMasterVol)
                {
                    hasExplicitMasterVol = true;
                    break;
                }
            }
        }

        int numSidsMv = Math.Max(1, numCh / 3);
        string[] chipModelsMv = DualSid.ResolveSidModels(sidModel, numSidsMv, sidModels);
        if (!hasExplicitMasterVol && !noMasterVol && chipModelsMv.All(m => m == "8580") && quantizedEvents is { Count: > 0 } && totalRows > 0)
        {
            var rowActiveDyns = new List<double>[totalRows];
            for (int r = 0; r < totalRows; r++)
                rowActiveDyns[r] = [];
            foreach (var e in quantizedEvents)
            {
                int er0 = Math.Max(0, e.R0);
                int er1 = Math.Min(totalRows, e.R1);
                for (int rk = er0; rk < er1; rk++)
                    rowActiveDyns[rk].Add(e.Dyn);
            }

            var rowDyn = new double?[totalRows];
            for (int r = 0; r < totalRows; r++)
            {
                if (rowActiveDyns[r].Count > 0)
                    rowDyn[r] = rowActiveDyns[r].Average();
            }

            var validAvgs = new List<double>();
            double lastValid = 0.75;
            var smoothedDyn = new double[totalRows];
            for (int r = 0; r < totalRows; r++)
            {
                double sumW = 0.0;
                int cntW = 0;
                int wEnd = Math.Min(totalRows, r + 5);
                for (int k = Math.Max(0, r - 3); k < wEnd; k++)
                {
                    if (rowDyn[k] is { } dVal)
                    {
                        sumW += dVal;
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

            int DynToMv(double avgV)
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

            var desiredMv = new int[totalRows];
            for (int r = 0; r < totalRows; r++)
                desiredMv[r] = DynToMv(smoothedDyn[r]);

            int[] chipChs = new[] { 2, 1, 0 }.Where(ck => ck < numCh).ToArray();
            if (chipChs.Length > 0)
            {
                int curV = 15;
                int target0 = desiredMv[0];
                int lastMvR = 0;
                bool placedMv = false;
                for (int rMv = 0; rMv <= 1 && rMv < totalRows; rMv++)
                {
                    foreach (int c in chipChs.OrderBy(ck => chRows[ck][rMv].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax ? 1 : 0))
                    {
                        if (chRows[c][rMv].Cmd == Gt2Constants.CmdNone)
                        {
                            chRows[c][rMv].Cmd = Gt2Constants.CmdSetMasterVol;
                            chRows[c][rMv].Data = (byte)target0;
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
                    if (r - lastMvR < minStepGap)
                        continue;

                    bool sustainedDir = true;
                    int endChk = Math.Min(totalRows, r + 4);
                    for (int k = r; k < endChk; k++)
                    {
                        if ((desiredMv[k] - curV) * stepDir <= 0)
                        {
                            sustainedDir = false;
                            break;
                        }
                    }
                    if (!sustainedDir)
                        continue;

                    int nextV = curV + stepDir;
                    foreach (int rTry in new[] { r, Math.Min(totalRows - 1, r + 1) })
                    {
                        bool placedStep = false;
                        foreach (int c in chipChs.OrderBy(ck => chRows[ck][rTry].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax ? 1 : 0))
                        {
                            if (chRows[c][rTry].Cmd == Gt2Constants.CmdNone)
                            {
                                chRows[c][rTry].Cmd = Gt2Constants.CmdSetMasterVol;
                                chRows[c][rTry].Data = (byte)nextV;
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

        if (tables is not null && instruments is not null)
            Stage3Fx.EnforceAllChipsZeroFilterConflicts(chRows, instruments, tables, Math.Max(1, numCh / 3), totalRows);

        return (totalFrames / effFps, tempoLog);
    }
}
