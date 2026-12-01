namespace Midi2Sid.Core;

public sealed class AutotuneResult
{
    public Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int> InstMap { get; init; } = [];
    public List<(int R0, int R1)> Sections { get; init; } = [];
    public Dictionary<(int SecId, string ProgKey), int>? ChipAffinityMap { get; init; }
    public Dictionary<int, int>? SectionFtPtrs { get; init; }
    public Dictionary<int, Dictionary<int, int>>? SectionFtPtrsByChip { get; init; }
    public Dictionary<int, int>? PercInstMap { get; init; }
    public object? State { get; set; }
}

public sealed record AutotuneRequest(
    IReadOnlyList<QuantizedEvent> ActiveCleanEvents,
    List<InstrumentDef> Instruments,
    SongTables Tables,
    IReadOnlyDictionary<string, int> FxPtrs,
    Dictionary<string, LoudnessProfileEntry> LoudnessProfileDict,
    double SecPerRow,
    string SidModel,
    int BarRows,
    int Multispeed,
    double Brightness,
    string FilterRouting,
    IReadOnlySet<int> ExtraRingmodProgs,
    IReadOnlyList<QuantizedEvent> PercEvents,
    int NumSids,
    IReadOnlyList<string> SidModels,
    string StereoStage,
    bool Layering,
    int? MaxClustersOverride,
    object? CachedState,
    bool ReturnState
);

public interface IAutotuneHook
{
    AutotuneResult AutotuneSongInstruments(AutotuneRequest request);
}

public sealed record SoundingEvent(int R0, int R1, int Ch, double Dyn, int Prog, int Pitch);

public sealed record AllocationResult(
    TrackerRow[][] ChRows,
    List<InstrumentDef> Instruments,
    SongTables Tables,
    IReadOnlyList<SoundingEvent>? SoundingEvents = null
);

public static class ChannelAllocator
{
    private static readonly string[] BowedOrWindKeywords =
    [
        "fiedel", "viol", "cello", "gamba", "streicher", "floete", "flute",
        "blockfl", "schalmei", "chalumeau", "dulzian", "pommer", "bordun",
        "oboe", "krummhorn", "zink", "pfeife", "orgel", "organ"
    ];

    private static readonly HashSet<int> PortaCapableBaseInsts =
        [3, 5, 8, 10, 19, 20, 32, 40, 41, 44, 50, 51, 62, 65];

    private static readonly HashSet<int> PortaCapableProgs =
        [40, 41, 42, 43, 44, 48, 49, 50, 51, 52, 53, 54, 57];

    private static readonly string[] NonPortaKeywords =
    [
        "orgel", "organ", "floete", "flute", "blockfl", "schalmei",
        "oboe", "krummhorn", "gemshorn", "portativ", "zink", "cembalo", "laute", "harfe"
    ];

    private static readonly double[] SidAttS =
        [0.002, 0.008, 0.016, 0.024, 0.038, 0.056, 0.068, 0.080, 0.100, 0.250, 0.500, 0.800];

    private static bool GetExtraBool(QuantizedEvent ev, string key) =>
        ev.Extra.TryGetValue(key, out object? val) && val is true;

    private static int? GetExtraInt(QuantizedEvent ev, string key) =>
        ev.Extra.TryGetValue(key, out object? val) && val is int i ? i : null;

    private static string MakeProgKey(IEnumerable<int> progs) =>
        string.Join(",", progs.OrderBy(p => p));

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
        int d = PyMath.Mod(diff, 12);
        if (d == 0)
            return null;
        if (d is 3 or 4 or 5 or 7 or 8 or 9)
            return d;
        return null;
    }

    public static void SyncSid3TempoRows(TrackerRow[][] chRows, int totalRows, List<InstrumentDef>? instruments = null)
    {
        if (chRows.Length < 9 || totalRows <= 0)
            return;

        var sid3BakeCache = new Dictionary<(string Kind, int Ins, byte Arg), int>();
        for (int r = 0; r < totalRows; r++)
        {
            (byte Cmd, byte Arg)? globT = null;
            for (int cg = 0; cg < 6; cg++)
            {
                byte cmdG = chRows[cg][r].Cmd;
                byte argG = chRows[cg][r].Data;
                if (cmdG == 0x0E)
                {
                    globT = (0x0E, 0x00);
                    break;
                }
                if (cmdG == 0x0F && argG < 0x80)
                {
                    globT = (0x0F, argG);
                    break;
                }
            }
            if (globT is not { } gt)
                continue;

            byte sid3Arg = (byte)(0x80 | (gt.Arg & 0x7F));
            foreach (int c3 in new[] { 6, 7, 8 })
            {
                byte curCmd = chRows[c3][r].Cmd;
                byte curArg = chRows[c3][r].Data;
                int curIns = chRows[c3][r].Inst;
                if (curCmd == 0x0F && curArg == sid3Arg)
                    continue;

                if (curCmd == 0x0A)
                {
                    if (curIns > 0 && instruments is not null && curIns <= instruments.Count)
                    {
                        var bkK = ("fp", curIns, curArg);
                        if (!sid3BakeCache.TryGetValue(bkK, out int newId))
                        {
                            var cl = instruments[curIns - 1].Clone();
                            cl.Id = instruments.Count + 1;
                            cl.FtPtr = curArg;
                            cl.IsPerNoteFilter = true;
                            instruments.Add(cl);
                            newId = cl.Id;
                            sid3BakeCache[bkK] = newId;
                        }
                        chRows[c3][r].Inst = (byte)newId;
                    }
                    else if (r + 1 < totalRows)
                    {
                        foreach (int cDef in new[] { 6, 7, 8 })
                        {
                            if (chRows[cDef][r + 1].Cmd == 0)
                            {
                                chRows[cDef][r + 1].Cmd = 0x0A;
                                chRows[cDef][r + 1].Data = curArg;
                                break;
                            }
                        }
                    }
                }
                else if (curCmd == 0x06 && curIns > 0 && instruments is not null && curIns <= instruments.Count)
                {
                    var bkK = ("sr", curIns, curArg);
                    if (!sid3BakeCache.TryGetValue(bkK, out int newId))
                    {
                        var cl = instruments[curIns - 1].Clone();
                        cl.Id = instruments.Count + 1;
                        cl.Sr = curArg;
                        instruments.Add(cl);
                        newId = cl.Id;
                        sid3BakeCache[bkK] = newId;
                    }
                    chRows[c3][r].Inst = (byte)newId;
                }

                chRows[c3][r].Cmd = 0x0F;
                chRows[c3][r].Data = sid3Arg;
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
        IEnumerable<string>? sidModels = null)
    {
        if (totalRows <= 0)
            return (0.0, []);

        var effTempos = tempos is { Count: > 0 } ? tempos : [(0, 500000)];
        int numCh = chRows.Length;
        int[] revTChs = numCh >= 6 ? [2, 1, 0] : Enumerable.Range(0, numCh).Reverse().ToArray();
        double msT = multispeed == 0 ? 0.5 : Math.Max(1, multispeed);
        double effFps = GmPrograms.PalFps * msT;
        double totalFrames = 0.0;
        var tempoLog = new List<(int Row, double Tempo)>();

        if (overrideTempo is { } ovTempo)
        {
            int ot = Math.Max(3, Math.Min(0x7F, PyMath.RoundToInt(ovTempo * msT)));
            int freeC = revTChs.FirstOrDefault(c => chRows[c][0].Cmd == 0, -1);
            if (freeC < 0)
                freeC = revTChs.FirstOrDefault(c => chRows[c][0].Cmd is not (0x0A or 0x03 or 0x06), 0);
            chRows[freeC][0].Cmd = 0x0F;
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
                if (tables.StL.Count >= 255)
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
                    ? (r >= finalStropheStart ? (r - finalStropheStart) : PyMath.Mod(r, sm3))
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
                            tCmd = 0x0E;
                            tArg = (byte)sp;
                        }
                        else
                        {
                            newTempo = Math.Max(3, Math.Min(0x7F, (int)(ef + 0.5)));
                            tCmd = 0x0F;
                            tArg = (byte)newTempo;
                        }
                    }
                    else
                    {
                        newTempo = Math.Max(3, Math.Min(0x7F, (int)(ef + 0.5)));
                        tCmd = 0x0F;
                        tArg = (byte)newTempo;
                    }
                }
                else
                {
                    newTempo = curTempo.Value;
                }

                if (curTempo is null || newTempo != curTempo.Value)
                {
                    int existingT = revTChs.FirstOrDefault(c => chRows[c][r].Cmd is 0x0F or 0x0E, -1);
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
                    var freeChs = revTChs.Where(c => chRows[c][r].Cmd == 0).ToList();
                    if (freeChs.Count > 0)
                    {
                        freeChs.Sort((a, b) => (chRows[a][r].Note is >= 0x60 and <= 0xBC ? 1 : 0).CompareTo(chRows[b][r].Note is >= 0x60 and <= 0xBC ? 1 : 0));
                        tCh = freeChs[0];
                    }
                    else
                    {
                        var candChs = revTChs.Where(c => chRows[c][r].Cmd is not (0x0A or 0x03 or 0x06 or 0x0E or 0x0F or 0x01 or 0x02 or 0x05)).ToList();
                        if (candChs.Count > 0)
                        {
                            candChs.Sort((a, b) => (chRows[a][r].Note is >= 0x60 and <= 0xBC ? 1 : 0).CompareTo(chRows[b][r].Note is >= 0x60 and <= 0xBC ? 1 : 0));
                            tCh = candChs[0];
                        }
                    }

                    if (tCh < 0 && r == 0)
                    {
                        tCh = revTChs.FirstOrDefault(c => chRows[c][0].Cmd is not (0x0A or 0x03 or 0x05 or 0x01 or 0x02), revTChs[0]);
                        if (chRows[tCh][0].Cmd == 0x06)
                        {
                            byte sr0Arg = chRows[tCh][0].Data;
                            int ins0T = chRows[tCh][0].Inst;
                            var usedT0 = new HashSet<int>();
                            foreach (var chX in chRows)
                                foreach (var rx in chX)
                                    if (rx.Inst > 0) usedT0.Add(rx.Inst);
                            if (instruments is not null && ins0T >= 1 && ins0T <= instruments.Count && usedT0.Count < 63)
                            {
                                var clT0 = instruments[ins0T - 1].Clone();
                                clT0.Id = instruments.Count + 1;
                                clT0.Sr = sr0Arg;
                                instruments.Add(clT0);
                                chRows[tCh][0].Inst = (byte)clT0.Id;
                            }
                            else if (totalRows > 1 && chRows[tCh][1].Cmd == 0)
                            {
                                chRows[tCh][1].Cmd = 0x06;
                                chRows[tCh][1].Data = sr0Arg;
                            }
                        }
                    }
                    else if (tCh < 0)
                    {
                        int cNext = revTChs.FirstOrDefault(c => r + 1 < totalRows && chRows[c][r + 1].Cmd == 0 && chRows[c][r + 1].Note is not (>= 0x60 and <= 0xBC), -1);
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
                        tCh = revTChs.FirstOrDefault(c => chRows[c][r].Cmd is not (0x0A or 0x03 or 0x05 or 0x01 or 0x02), revTChs[0]);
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
                HashSet<byte> protectedFx = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x08, 0x09, 0x0A, 0x0D, 0x0E, 0x0F];
                int minSafeEqT = Math.Max(3, (int)Math.Ceiling(0.034 * 50.124542124542126 * msT) + 1);
                var eqClaimedRows = new HashSet<int>();
                int[] eqChOrder = numCh == 3 ? [1, 0, 2] : Enumerable.Range(0, numCh).ToArray();

                foreach (int chM in eqChOrder)
                {
                    var onsetsM = new List<int>();
                    for (int r = 0; r < totalRows; r++)
                    {
                        if (chRows[chM][r].Note is >= 0x60 and <= 0xBC)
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
                        double activeTVal = PyMath.RoundToInt(6.0 * msT);
                        foreach (var (tkR, tkV) in tempoLog)
                        {
                            if (tkR <= rStart)
                                activeTVal = tkV;
                            else
                                break;
                        }

                        bool isIntTempo = Math.Abs(activeTVal - Math.Round(activeTVal)) < 1e-9;
                        int activeT = (int)Math.Round(activeTVal);
                        int t2RowCand = isIntTempo ? PyMath.RoundToInt((3.0 * activeT) / 4.0) : 0;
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
                                        if (chRows[c][rk].Cmd is 0x0F or 0x0E)
                                            hasExisting0F = true;
                                    }
                                }

                                (int? Ch, bool Bake) PickEqSlot(int rSlot)
                                {
                                    var freeS = new[] { 2, 1, 0 }.Where(c => c < numCh && chRows[c][rSlot].Cmd == 0).ToList();
                                    if (freeS.Count > 0)
                                    {
                                        freeS.Sort((a, b) => (chRows[a][rSlot].Note is >= 0x60 and <= 0xBC ? 1 : 0).CompareTo(chRows[b][rSlot].Note is >= 0x60 and <= 0xBC ? 1 : 0));
                                        return (freeS[0], false);
                                    }
                                    int nonProt = new[] { 2, 1, 0 }.FirstOrDefault(c => c < numCh && !protectedFx.Contains(chRows[c][rSlot].Cmd), -1);
                                    if (nonProt >= 0)
                                        return (nonProt, false);
                                    int srC = new[] { 2, 1, 0 }.FirstOrDefault(c => c < numCh && chRows[c][rSlot].Cmd == 0x06 && chRows[c][rSlot].Inst > 0, -1);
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
                                            if (oc != chM && chRows[oc][rk].Note is >= 0x60 and <= 0xBC)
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
                                        if (chRows[oc][rk].Note is >= 0x60 and <= 0xBC)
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
                                            chRows[tc][rStep].Cmd = 0x0F;
                                            chRows[tc][rStep].Data = (byte)tVal;
                                        }
                                        if (resBake)
                                            BakeSrSlot(rCh, rRestore);
                                        chRows[rCh][rRestore].Cmd = 0x0F;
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

        SyncSid3TempoRows(chRows, totalRows, instruments);

        int numSidsMv = Math.Max(1, numCh / 3);
        string[] chipModelsMv = DualSid.ResolveSidModels(sidModel, numSidsMv, sidModels);
        if (!noMasterVol && chipModelsMv.All(m => m == "8580") && quantizedEvents is { Count: > 0 } && totalRows > 0)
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
                    foreach (int c in chipChs.OrderBy(ck => chRows[ck][rMv].Note is >= 0x60 and <= 0xBC ? 1 : 0))
                    {
                        if (chRows[c][rMv].Cmd == 0)
                        {
                            chRows[c][rMv].Cmd = 0x0D;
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
                        foreach (int c in chipChs.OrderBy(ck => chRows[ck][rTry].Note is >= 0x60 and <= 0xBC ? 1 : 0))
                        {
                            if (chRows[c][rTry].Cmd == 0)
                            {
                                chRows[c][rTry].Cmd = 0x0D;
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

        return (totalFrames / effFps, tempoLog);
    }

    public static AllocationResult AllocateThreeChannels(
        IReadOnlyList<QuantizedEvent> quantizedEvents,
        int totalRows,
        bool autotune = false,
        double secPerRow = 0.08,
        string sidModel = "8580",
        int barRows = 16,
        int? autotuneMaxClusters = null,
        IAutotuneHook? autotuneHook = null,
        AutotuneResult? autotuneCache = null,
        int multispeed = 1,
        bool? reverb = null,
        int? maxRamBytes = null,
        bool returnSounding = false,
        string voiceAlloc = "auto",
        double brightness = 0.0,
        string filterRouting = "auto",
        string audibilityMode = "conservative",
        int numSids = 1,
        IEnumerable<string>? sidModels = null,
        string stereoStage = "orchestral",
        bool layering = true) =>
        AllocateChannels(
            quantizedEvents, totalRows, autotune, secPerRow, sidModel, barRows,
            autotuneMaxClusters, autotuneHook, autotuneCache, multispeed, reverb,
            maxRamBytes, returnSounding, voiceAlloc, brightness, filterRouting,
            audibilityMode, numSids, sidModels, stereoStage, layering);

    public static AllocationResult AllocateChannels(
        IReadOnlyList<QuantizedEvent> quantizedEvents,
        int totalRows,
        bool autotune = false,
        double secPerRow = 0.08,
        string sidModel = "8580",
        int barRows = 16,
        int? autotuneMaxClusters = null,
        IAutotuneHook? autotuneHook = null,
        AutotuneResult? autotuneCache = null,
        int multispeed = 1,
        bool? reverb = null,
        int? maxRamBytes = null,
        bool returnSounding = false,
        string voiceAlloc = "auto",
        double brightness = 0.0,
        string filterRouting = "auto",
        string audibilityMode = "conservative",
        int numSids = 1,
        IEnumerable<string>? sidModels = null,
        string stereoStage = "orchestral",
        bool layering = true)
    {
        numSids = Math.Max(1, Math.Min(3, numSids));
        int numCh = numSids * 3;
        string[] chipModels = DualSid.ResolveSidModels(sidModel, numSids, sidModels);
        sidModel = chipModels[0];
        int[] allChTuple = Enumerable.Range(0, numCh).ToArray();
        static bool IsPerc(QuantizedEvent ev) => GmPrograms.AllPercProgs.Contains(ev.Prog);
        barRows = Math.Max(4, barRows > 0 ? barRows : 16);

        // Precompute per-track mean pitch
        var rawTrkPSum = new Dictionary<int, double>();
        var rawTrkPCnt = new Dictionary<int, int>();
        foreach (var evP in quantizedEvents)
        {
            if (!IsPerc(evP))
            {
                rawTrkPSum[evP.Trk] = rawTrkPSum.GetValueOrDefault(evP.Trk) + evP.Pitch;
                rawTrkPCnt[evP.Trk] = rawTrkPCnt.GetValueOrDefault(evP.Trk) + 1;
            }
        }
        var rawTrkAvgP = new Dictionary<int, double>();
        foreach (var kv in rawTrkPSum)
            rawTrkAvgP[kv.Key] = kv.Value / rawTrkPCnt[kv.Key];

        // Merge unison notes starting at the same (r0, pitch, is_perc)
        var dedupMap = new Dictionary<(int Tier, int R0, int Pitch, int Trk, int Prog, bool IsP, int? ChScope), QuantizedEvent>();
        foreach (var ev in quantizedEvents)
        {
            bool isP = IsPerc(ev);
            bool isSynthAcc = ev.IsAccompaniment || GetExtraBool(ev, "is_synth_accompany");
            int? chScope = (ev.LockCh is not null || isSynthAcc) ? ev.PrefCh : null;
            var key = (0, ev.R0, ev.Pitch, 0, isP ? ev.Prog : 0, isP, chScope);
            if (!dedupMap.TryGetValue(key, out var existing))
            {
                var copyEv = ev.Clone();
                if (copyEv.Progs.Count == 0)
                    copyEv.Progs.Add(copyEv.Prog);
                if (copyEv.ProgVels.Count == 0)
                    copyEv.ProgVels[copyEv.Prog] = copyEv.Vel;
                if (copyEv.ProgDyns.Count == 0)
                    copyEv.ProgDyns[copyEv.Prog] = copyEv.Dyn;
                dedupMap[key] = copyEv;
            }
            else
            {
                bool evTrem = GetExtraBool(ev, "is_trem_pad");
                bool exTrem = GetExtraBool(existing, "is_trem_pad");
                bool durMatch = Math.Abs(ev.R1 - existing.R1) <= 1 ||
                                ev.Trk == existing.Trk ||
                                (Math.Min(ev.R1 - ev.R0, existing.R1 - existing.R0) >= 16 &&
                                 Math.Abs(ev.Vel - existing.Vel) < 15);
                bool tremMismatch = evTrem != exTrem && Math.Abs(ev.Vel - existing.Vel) >= 12;

                if (durMatch && !tremMismatch)
                {
                    existing.Progs.UnionWith(ev.Progs);
                    if (exTrem && !evTrem)
                    {
                        existing.Trk = ev.Trk;
                        existing.Extra["is_trem_pad"] = false;
                    }
                    existing.R1 = Math.Max(existing.R1, ev.R1);
                    bool evHigherVoice = !isP && !evTrem && ev.Trk != existing.Trk &&
                                         rawTrkAvgP.GetValueOrDefault(ev.Trk) > rawTrkAvgP.GetValueOrDefault(existing.Trk) + 1.0;
                    bool evWinsPrio = ev.Prio > existing.Prio ||
                                      (ev.Prio == existing.Prio &&
                                       (evHigherVoice ||
                                        (ev.Dyn > existing.Dyn &&
                                         !(!isP && rawTrkAvgP.GetValueOrDefault(existing.Trk) > rawTrkAvgP.GetValueOrDefault(ev.Trk) + 1.0))));
                    if (evWinsPrio)
                    {
                        bool strictlyHigherPrio = ev.Prio > existing.Prio;
                        existing.Prio = ev.Prio;
                        existing.Prog = ev.Prog;
                        if (evHigherVoice || strictlyHigherPrio)
                            existing.Trk = ev.Trk;
                        if (existing.LockCh is null && ev.PrefCh is { } evPc)
                        {
                            if (existing.PrefCh is not { } exPc || evPc <= exPc || strictlyHigherPrio)
                                existing.PrefCh = evPc;
                        }
                    }
                    if (ev.LockCh is not null && existing.LockCh is null)
                        existing.LockCh = ev.LockCh;
                    existing.Vel = Math.Max(existing.Vel, ev.Vel);
                    existing.Dyn = Math.Max(existing.Dyn, ev.Dyn);
                    if (ev.ProgVels.Count > 0)
                    {
                        foreach (var (pk, vk) in ev.ProgVels)
                            existing.ProgVels[pk] = Math.Max(existing.ProgVels.GetValueOrDefault(pk), vk);
                    }
                    else
                    {
                        existing.ProgVels[ev.Prog] = Math.Max(existing.ProgVels.GetValueOrDefault(ev.Prog), ev.Vel);
                    }
                    if (ev.ProgDyns.Count > 0)
                    {
                        foreach (var (pk, dk) in ev.ProgDyns)
                            existing.ProgDyns[pk] = Math.Max(existing.ProgDyns.GetValueOrDefault(pk), dk);
                    }
                    else
                    {
                        existing.ProgDyns[ev.Prog] = Math.Max(existing.ProgDyns.GetValueOrDefault(ev.Prog), ev.Dyn);
                    }
                }
                else
                {
                    var altKey = (1, ev.R0, ev.Pitch, ev.Trk, isP ? ev.Prog : 0, isP, chScope);
                    var copyEv = ev.Clone();
                    if (copyEv.Progs.Count == 0)
                        copyEv.Progs.Add(copyEv.Prog);
                    if (copyEv.ProgVels.Count == 0)
                        copyEv.ProgVels[copyEv.Prog] = copyEv.Vel;
                    if (copyEv.ProgDyns.Count == 0)
                        copyEv.ProgDyns[copyEv.Prog] = copyEv.Dyn;
                    dedupMap[altKey] = copyEv;
                }
            }
        }

        var allCleanEvents = dedupMap.Values
            .OrderBy(x => x.R0)
            .ThenByDescending(x => x.Prio)
            .ThenByDescending(x => x.Pitch)
            .ToList();

        var percEvents = allCleanEvents.Where(IsPerc).ToList();
        var cleanEvents = allCleanEvents.Where(ev => !IsPerc(ev)).ToList();
        if (cleanEvents.Count == 0)
        {
            cleanEvents = allCleanEvents;
            percEvents = [];
        }

        // Strip redundant simultaneous same-track pianistic octave doublings
        if (cleanEvents.Count >= 2)
        {
            var byTrkR0 = new Dictionary<(int Trk, int R0), List<QuantizedEvent>>();
            var octRowBuckets = new List<QuantizedEvent>[totalRows];
            for (int r = 0; r < totalRows; r++)
                octRowBuckets[r] = [];

            foreach (var ev in cleanEvents)
            {
                var k = (ev.Trk, ev.R0);
                if (!byTrkR0.TryGetValue(k, out var list))
                {
                    list = [];
                    byTrkR0[k] = list;
                }
                list.Add(ev);
                int rEnd = Math.Min(totalRows, ev.R1);
                for (int rx = Math.Max(0, ev.R0); rx < rEnd; rx++)
                    octRowBuckets[rx].Add(ev);
            }

            var soloHighR0sByTrk = new Dictionary<int, List<int>>();
            foreach (var (tk, grpK) in byTrkR0)
            {
                bool hasSoloHigh = grpK.Any(o =>
                    o.Pitch >= 80 &&
                    !grpK.Any(o2 => !ReferenceEquals(o2, o) && Math.Abs(o2.R1 - o.R1) <= 2 && (o.Pitch - o2.Pitch) is 12 or 24));
                if (hasSoloHigh)
                {
                    if (!soloHighR0sByTrk.TryGetValue(tk.Trk, out var r0List))
                    {
                        r0List = [];
                        soloHighR0sByTrk[tk.Trk] = r0List;
                    }
                    r0List.Add(tk.R0);
                }
            }
            foreach (var r0List in soloHighR0sByTrk.Values)
                r0List.Sort();

            var octFiltered = new List<QuantizedEvent>(cleanEvents.Count);
            foreach (var ev in cleanEvents)
            {
                var grpTr = byTrkR0[(ev.Trk, ev.R0)];
                var octPairs = new List<(QuantizedEvent Lo, QuantizedEvent Hi)>();
                foreach (var eLo in grpTr)
                {
                    foreach (var eHi in grpTr)
                    {
                        if (eHi.Pitch > eLo.Pitch &&
                            Math.Abs(eHi.R1 - eLo.R1) <= 2 &&
                            (eHi.Pitch - eLo.Pitch) is 12 or 24)
                        {
                            octPairs.Add((eLo, eHi));
                        }
                    }
                }

                if (octPairs.Count > 0)
                {
                    var octNotes = new HashSet<int>();
                    foreach (var (lo, hi) in octPairs)
                    {
                        octNotes.Add(lo.Pitch);
                        octNotes.Add(hi.Pitch);
                    }
                    int minP = octNotes.Min();
                    int maxP = octNotes.Max();
                    int evTrk = ev.Trk;
                    int evR0 = ev.R0;
                    int evR1 = Math.Min(totalRows, ev.R1);
                    int evVel = ev.Vel;
                    bool otherActive = false;
                    bool hasLowerOrEqOther = false;
                    bool hasLouderOther = false;

                    for (int rx = Math.Max(0, evR0); rx < evR1; rx++)
                    {
                        foreach (var o in octRowBuckets[rx])
                        {
                            if (o.Trk != evTrk || o.R0 != evR0)
                            {
                                otherActive = true;
                                if (o.Trk != evTrk)
                                {
                                    if (o.Pitch <= minP + 4)
                                        hasLowerOrEqOther = true;
                                    if (o.Vel >= evVel + 15)
                                        hasLouderOther = true;
                                }
                            }
                        }
                        if (otherActive && hasLowerOrEqOther && hasLouderOther)
                            break;
                    }

                    if (otherActive)
                    {
                        bool isBassOctave = minP < 48 ||
                                            (minP < 55 && !hasLowerOrEqOther) ||
                                            (grpTr.Count >= 3 && evVel <= 55 && hasLouderOther);
                        if (isBassOctave)
                        {
                            if (numSids == 1 && octNotes.Contains(ev.Pitch) && ev.Pitch > minP)
                                continue;
                        }
                        else
                        {
                            bool hasHighSoloContext = false;
                            if (soloHighR0sByTrk.TryGetValue(evTrk, out var hsList))
                            {
                                int idxHs = hsList.BinarySearch(evR0 - 24);
                                if (idxHs < 0) idxHs = ~idxHs;
                                if (idxHs < hsList.Count && hsList[idxHs] <= evR0 + 24)
                                    hasHighSoloContext = true;
                            }

                            if (maxP > 91 && !hasHighSoloContext)
                            {
                                if (octNotes.Contains(ev.Pitch) && ev.Pitch > minP)
                                    continue;
                                if (minP < ev.Pitch && ev.Pitch < maxP &&
                                    Math.Abs(ev.R1 - octPairs.Max(p => p.Lo.R1)) <= 2)
                                {
                                    ev.Pitch -= 12;
                                }
                                else if (ev.Pitch == minP)
                                {
                                    foreach (var (_, eHi) in octPairs)
                                    {
                                        if (eHi.Prio >= ev.Prio)
                                        {
                                            ev.Progs = [.. eHi.Progs];
                                            ev.Prog = eHi.Prog;
                                            ev.Prio = eHi.Prio;
                                        }
                                    }
                                }
                            }
                            else
                            {
                                bool isRolledChord = ev.Extra.ContainsKey("roll_step_frames") && grpTr.Count >= 3;
                                if (numSids == 1 && octNotes.Contains(ev.Pitch) && ev.Pitch != maxP && !isRolledChord)
                                    continue;
                            }
                        }
                    }
                }
                octFiltered.Add(ev);
            }
            cleanEvents = octFiltered;
        }

        var allProgs = cleanEvents.Select(ev => ev.Prog).ToHashSet();
        bool homogeneousEnsemble = allProgs.Count == 1;

        // Automatic Track-Role Classification & Channel Pinning for Multi-Track Ensembles
        if (cleanEvents.Count > 0 && cleanEvents.Count(ev => ev.PrefCh is not null) < cleanEvents.Count / 2)
        {
            var byT = new Dictionary<int, List<QuantizedEvent>>();
            foreach (var ev in cleanEvents)
            {
                if (!byT.TryGetValue(ev.Trk, out var list))
                {
                    list = [];
                    byT[ev.Trk] = list;
                }
                list.Add(ev);
            }

            if (byT.Count == 2)
            {
                var tKeys = byT.Keys.OrderByDescending(t => byT[t].Average(e => e.Pitch)).ToList();
                int tHi = tKeys[0];
                int tLo = tKeys[1];
                double avgHi = byT[tHi].Average(e => e.Pitch);
                double avgLo = byT[tLo].Average(e => e.Pitch);
                if (avgHi - avgLo >= 4.0)
                {
                    var hiEvs = byT[tHi];
                    var loEvs = byT[tLo];
                    foreach (var e in hiEvs)
                    {
                        bool overlappedBySoprano = hiEvs.Any(o =>
                            !ReferenceEquals(o, e) && o.Pitch >= e.Pitch + 3 && o.R0 <= e.R0 && o.R1 >= e.R0 + 2);
                        if (overlappedBySoprano)
                        {
                            e.PrefCh = 1;
                            e.Prio = 5;
                        }
                        else
                        {
                            e.PrefCh = 0;
                            e.Prio = Math.Max(e.Prio, 12);
                        }
                    }

                    int loSpan = loEvs.Count > 0 ? (loEvs.Max(e => e.Pitch) - loEvs.Min(e => e.Pitch)) : 0;
                    var loByBar = new Dictionary<int, List<QuantizedEvent>>();
                    foreach (var e in loEvs)
                    {
                        int b = PyMath.FloorDiv(e.R0, barRows);
                        if (!loByBar.TryGetValue(b, out var list))
                        {
                            list = [];
                            loByBar[b] = list;
                        }
                        list.Add(e);
                    }
                    foreach (var e in loEvs)
                    {
                        var barEvs = loByBar.GetValueOrDefault(PyMath.FloorDiv(e.R0, barRows), loEvs);
                        int barMinP = barEvs.Min(o => o.Pitch);
                        int barMaxP = barEvs.Max(o => o.Pitch);
                        bool underlappedByBass = loEvs.Any(o =>
                            !ReferenceEquals(o, e) && o.Pitch < e.Pitch && o.R0 <= e.R0 && o.R1 > e.R0);
                        bool isUpperBrokenChord = underlappedByBass ||
                                                  ((barMaxP - barMinP) >= 8 && e.Pitch >= barMinP + 6 && e.Pitch >= 53) ||
                                                  (loSpan >= 14 && e.Pitch >= 58);
                        if (!isUpperBrokenChord)
                        {
                            e.PrefCh = 2;
                            e.Prio = 8;
                        }
                        else
                        {
                            e.PrefCh = 1;
                            e.Prio = 5;
                        }
                    }
                }
            }
            else if (byT.Count >= 3)
            {
                var trkStats = new Dictionary<int, (int N, int UniqR0, double Poly, double AvgDur, double AvgPitch)>();
                foreach (var (t, evs) in byT)
                {
                    var r0Cnts = new Dictionary<int, int>();
                    foreach (var e in evs)
                        r0Cnts[e.R0] = r0Cnts.GetValueOrDefault(e.R0) + 1;
                    int uniqR0 = Math.Max(1, r0Cnts.Count);
                    double polyRatio = r0Cnts.Values.Count(c => c >= 2) / (double)uniqR0;
                    double avgDur = evs.Average(e => (double)(e.R1 - e.R0));
                    double avgPitch = evs.Average(e => (double)e.Pitch);
                    trkStats[t] = (evs.Count, uniqR0, polyRatio, avgDur, avgPitch);
                }

                var droneTrks = new HashSet<int>();
                foreach (var (t, st) in trkStats)
                {
                    if (st.UniqR0 <= 16 &&
                        st.AvgDur >= 36.0 &&
                        (st.AvgPitch < 58.0 || byT[t].Select(e => e.Pitch).Distinct().Count() <= 2) &&
                        byT[t].Min(e => e.R0) < totalRows * 0.50)
                    {
                        droneTrks.Add(t);
                        foreach (var e in byT[t])
                        {
                            e.PrefCh = 2;
                            e.Prio = 2;
                        }
                    }
                }

                var nonDrone = byT.Keys.Where(t => !droneTrks.Contains(t)).ToList();
                var padTrks = new HashSet<int>();
                if (byT.Count <= 6)
                {
                    foreach (int t in nonDrone)
                    {
                        var st = trkStats[t];
                        if (st.Poly >= 0.50 && st.AvgDur >= 6.0)
                        {
                            if (nonDrone.Any(t2 => t2 != t &&
                                trkStats[t2].AvgDur <= st.AvgDur * 0.65 &&
                                trkStats[t2].Poly < 0.50))
                            {
                                padTrks.Add(t);
                            }
                        }
                    }
                }

                var melTrksActive = nonDrone.Where(t => !padTrks.Contains(t)).ToList();
                if (padTrks.Count > 0 && melTrksActive.Count > 0)
                {
                    var rebuiltEvents = new List<QuantizedEvent>();
                    foreach (var (t, evs) in byT)
                    {
                        if (!padTrks.Contains(t))
                        {
                            rebuiltEvents.AddRange(evs);
                            continue;
                        }
                        var byR0 = new Dictionary<int, List<QuantizedEvent>>();
                        foreach (var e in evs)
                        {
                            if (!byR0.TryGetValue(e.R0, out var gList))
                            {
                                gList = [];
                                byR0[e.R0] = gList;
                            }
                            gList.Add(e);
                        }
                        foreach (var (r0K, grp) in byR0.OrderBy(kv => kv.Key))
                        {
                            int r1Max = grp.Max(e => e.R1);
                            bool melOverlapping = melTrksActive.Any(mt =>
                                byT[mt].Any(me => me.R0 < r1Max && me.R1 > r0K));
                            if (!melOverlapping || grp.Count < 2)
                            {
                                rebuiltEvents.AddRange(grp);
                                continue;
                            }
                            var lowGrp = grp.Where(e => e.Pitch < 55).OrderBy(x => x.Pitch).ToList();
                            var hiGrp = grp.Where(e => e.Pitch >= 55).OrderBy(x => x.Pitch).ToList();
                            if (lowGrp.Count > 0)
                            {
                                var bEv = lowGrp[0].Clone();
                                bEv.PrefCh = 2;
                                bEv.Prio = 5;
                                rebuiltEvents.Add(bEv);
                            }
                            if (hiGrp.Count > 0)
                            {
                                var baseEv = hiGrp[0].Clone();
                                baseEv.PrefCh = 1;
                                baseEv.Prio = 4;
                                if (hiGrp.Count >= 2)
                                {
                                    var ivs = new List<int> { 0 };
                                    foreach (var mv in hiGrp.Skip(1))
                                    {
                                        int? folded = FoldChordInterval(mv.Pitch - baseEv.Pitch);
                                        if (folded is { } fVal && !ivs.Contains(fVal))
                                            ivs.Add(fVal);
                                        if (ivs.Count == 3)
                                            break;
                                    }
                                    if (ivs.Count >= 2)
                                    {
                                        var sortedRest = ivs.Skip(1).OrderBy(x => x).ToList();
                                        baseEv.PadChordIvs = [0, .. sortedRest];
                                    }
                                }
                                rebuiltEvents.Add(baseEv);
                            }
                        }
                    }

                    cleanEvents = rebuiltEvents
                        .OrderBy(x => x.R0)
                        .ThenByDescending(x => x.Prio)
                        .ThenByDescending(x => x.Pitch)
                        .ToList();
                    byT.Clear();
                    foreach (var ev in cleanEvents)
                    {
                        if (!byT.TryGetValue(ev.Trk, out var list))
                        {
                            list = [];
                            byT[ev.Trk] = list;
                        }
                        list.Add(ev);
                    }
                }

                var candTrks = byT.Keys.Where(t => !droneTrks.Contains(t) && !padTrks.Contains(t)).ToList();
                int maxTLen = candTrks.Count > 0 ? candTrks.Max(t => byT[t].Count) : 0;
                var substTrks = candTrks.Where(t => byT[t].Count >= Math.Max(12, (int)(0.15 * maxTLen))).ToList();
                if (substTrks.Count >= 3)
                {
                    foreach (int t in substTrks.ToList())
                    {
                        var evsT = byT[t];
                        if (evsT.All(e => GmPrograms.Choirs.Contains(e.Prog)))
                        {
                            foreach (int t2 in substTrks)
                            {
                                if (t2 == t) continue;
                                var evsT2 = byT[t2];
                                if (!evsT2.All(e => GmPrograms.Choirs.Contains(e.Prog)) || evsT.Count != evsT2.Count)
                                    continue;
                                if (trkStats[t].AvgPitch > trkStats[t2].AvgPitch &&
                                    evsT.Zip(evsT2).All(pair =>
                                        Math.Abs(pair.First.R0 - pair.Second.R0) <= 1 &&
                                        (pair.First.Pitch - pair.Second.Pitch) is 3 or 4 or 5 or 7 or 8 or 9 or 12))
                                {
                                    substTrks.Remove(t);
                                    foreach (var e1 in evsT)
                                        e1.R1 = e1.R0;
                                    break;
                                }
                            }
                        }
                    }
                }

                bool IsMotoricStringOstinato(int tId)
                {
                    var evsO = byT[tId];
                    if (evsO.Count < 80 || trkStats[tId].AvgDur > 2.5 || trkStats[tId].AvgPitch < 52.0)
                        return false;
                    if (!evsO.Any(e => GmPrograms.Violins.Contains(e.Prog) || GmPrograms.Gambas.Contains(e.Prog) || e.Prog is 48 or 49 or 50 or 51))
                        return false;
                    var sO = evsO.OrderBy(x => x.R0).ToList();
                    var chunks = new List<int>();
                    for (int k = 0; k <= sO.Count - 16; k += 16)
                        chunks.Add(sO.Skip(k).Take(16).Select(x => x.Pitch).Distinct().Count());
                    if (chunks.Count == 0)
                        return false;
                    chunks.Sort();
                    return chunks[chunks.Count / 2] <= 4;
                }

                bool IsKeyboardOrHarpOst(int tId) =>
                    byT[tId].Any(e => GmPrograms.Pianos.Contains(e.Prog) || GmPrograms.Virginal.Contains(e.Prog) || GmPrograms.Harps.Contains(e.Prog)) &&
                    trkStats[tId].AvgDur <= 5.0 &&
                    trkStats[tId].AvgPitch >= 60.0;

                bool hasLongOstinato = candTrks.Any(t => (IsKeyboardOrHarpOst(t) && byT[t].Count >= 80) || IsMotoricStringOstinato(t));
                var ostinatoTrks = hasLongOstinato
                    ? candTrks.Where(t => IsKeyboardOrHarpOst(t) || IsMotoricStringOstinato(t)).ToList()
                    : new List<int>();
                bool hasOrchSolos = candTrks.Any(t =>
                    !ostinatoTrks.Contains(t) &&
                    byT[t].Any(e => GmPrograms.Flutes.Contains(e.Prog) ||
                                    GmPrograms.Cornetts.Contains(e.Prog) ||
                                    GmPrograms.Shawms.Contains(e.Prog) ||
                                    GmPrograms.Choirs.Contains(e.Prog) ||
                                    GmPrograms.Violins.Contains(e.Prog) ||
                                    GmPrograms.Gambas.Contains(e.Prog)));

                if (ostinatoTrks.Count > 0 && hasOrchSolos && candTrks.Count >= 5)
                {
                    var bassTrks = candTrks.Where(t =>
                        !ostinatoTrks.Contains(t) &&
                        (trkStats[t].AvgPitch <= 54.0 ||
                         byT[t].Any(e => GmPrograms.BassLute.Contains(e.Prog) || GmPrograms.Cellos.Contains(e.Prog) || GmPrograms.Dulzian.Contains(e.Prog)) ||
                         (byT[t].Any(e => GmPrograms.Pizzicato.Contains(e.Prog)) && trkStats[t].AvgPitch < 56.0))).ToList();

                    var rawStrTrks = candTrks.Where(t =>
                        !ostinatoTrks.Contains(t) && !bassTrks.Contains(t) &&
                        byT[t].Any(e => e.Prog is 48 or 49 or 50 or 51)).ToList();

                    bool hasNonStrHighSolo = candTrks.Any(t =>
                        !ostinatoTrks.Contains(t) && !bassTrks.Contains(t) && !rawStrTrks.Contains(t) &&
                        trkStats[t].AvgPitch >= 64.0);

                    List<int> strPadTrks;
                    if (!hasNonStrHighSolo && rawStrTrks.Count > 0)
                    {
                        var movingStrs = rawStrTrks.Where(t => trkStats[t].AvgDur <= 15.0 && trkStats[t].AvgPitch >= 65.0).ToList();
                        int? topMovStr = movingStrs.Count > 0 ? movingStrs.MaxBy(t => trkStats[t].AvgPitch) : null;
                        strPadTrks = rawStrTrks.Where(t => t != topMovStr).ToList();
                    }
                    else
                    {
                        strPadTrks = rawStrTrks.Where(t =>
                            trkStats[t].AvgDur >= 8.0 || (trkStats[t].AvgDur * secPerRow) >= 0.60).ToList();
                    }

                    var soloTrks = candTrks.Where(t =>
                        !ostinatoTrks.Contains(t) && !strPadTrks.Contains(t) && !bassTrks.Contains(t)).ToList();

                    // 3a. Normalize High-Register Ostinato
                    foreach (int t in ostinatoTrks)
                    {
                        var validPitches = byT[t].Where(e => e.Pitch >= 48).Select(e => e.Pitch).ToList();
                        double effAvgP = validPitches.Count > 0 ? validPitches.Average() : trkStats[t].AvgPitch;
                        int shiftOct = effAvgP >= 94.0 ? -24 : (effAvgP >= 80.0 ? -12 : 0);
                        var evsOst = byT[t].OrderBy(x => x.R0).ToList();
                        for (int idxOe = 0; idxOe < evsOst.Count; idxOe++)
                        {
                            var e = evsOst[idxOe];
                            if (e.Pitch < 48 && effAvgP >= 68.0)
                            {
                                e.R1 = e.R0;
                                continue;
                            }
                            if (idxOe + 1 < evsOst.Count && (e.R1 - e.R0) <= 2 && (evsOst[idxOe + 1].R0 - e.R1) == 1)
                                e.R1 = evsOst[idxOe + 1].R0;
                            if (shiftOct != 0)
                                e.Pitch += shiftOct;
                            while (e.Pitch > 91)
                                e.Pitch -= 12;
                            if (GmPrograms.Pianos.Contains(e.Prog))
                            {
                                e.Prog = 46;
                                e.Progs = [46];
                            }
                            e.PrefCh = 1;
                            e.Prio = 7;
                            e.Dyn = Math.Min(0.76, Math.Max(0.22, e.Dyn * 0.85));
                        }
                    }

                    // 3b. Pin Bass tracks to Ch 2
                    int? primaryBassT = bassTrks.Count > 0
                        ? bassTrks.OrderBy(t => PyMath.Round(trkStats[t].AvgPitch, 1)).ThenByDescending(t => byT[t].Count).First()
                        : null;
                    foreach (int t in bassTrks)
                    {
                        bool isPrimB = t == primaryBassT;
                        bool isMonoPedal = byT[t].Select(e => e.Pitch).Distinct().Count() <= 2 && bassTrks.Count >= 2 && !isPrimB;
                        bool isPadBass = byT[t].Any(e => e.Prog is 48 or 49 or 50 or 51) && trkStats[t].AvgDur >= 20.0 && bassTrks.Count >= 2 && !isPrimB;
                        foreach (var e in byT[t])
                        {
                            if (isMonoPedal)
                            {
                                e.R1 = e.R0;
                                continue;
                            }
                            if (e.Prog == 0 && trkStats[t].AvgPitch <= 48.0)
                            {
                                e.Prog = 33;
                                e.Progs = [33];
                            }
                            e.PrefCh = 2;
                            e.Prio = isPrimB ? 10 : (isPadBass ? 3 : 8);
                            e.Dyn = Math.Max(0.80, Math.Min(0.96, e.Dyn * 1.15));
                        }
                    }

                    // 3c. Route multi-track String Pads
                    if (strPadTrks.Count > 0)
                    {
                        int lowStrT = strPadTrks.MinBy(t => trkStats[t].AvgPitch);
                        int topStrT = strPadTrks.MaxBy(t => trkStats[t].AvgPitch);
                        foreach (int t in strPadTrks)
                        {
                            bool isLowS = t == lowStrT && trkStats[t].AvgPitch < 66.0;
                            foreach (var e in byT[t])
                            {
                                e.PrefCh = isLowS ? 2 : 1;
                                e.Prio = 4;
                                e.Dyn = Math.Max(0.68, Math.Min(0.85, e.Dyn));
                            }
                        }

                        var topStrEvs = byT[topStrT].OrderBy(x => x.R0).ToList();
                        for (int idxSe = 0; idxSe < topStrEvs.Count; idxSe++)
                        {
                            var e = topStrEvs[idxSe];
                            int durSe = e.R1 - e.R0;
                            bool hasNeighborShort =
                                (idxSe > 0 && (topStrEvs[idxSe - 1].R1 - topStrEvs[idxSe - 1].R0) <= 4 && (e.R0 - topStrEvs[idxSe - 1].R0) <= 4) ||
                                (idxSe + 1 < topStrEvs.Count && (topStrEvs[idxSe + 1].R1 - topStrEvs[idxSe + 1].R0) <= 4 && (topStrEvs[idxSe + 1].R0 - e.R0) <= 4);
                            bool noSoloOverlapping = !soloTrks.Any(stT => byT[stT].Any(so => so.R0 < e.R1 && so.R1 > e.R0));
                            if ((durSe <= 4 && hasNeighborShort) || (noSoloOverlapping && trkStats[topStrT].AvgDur <= 12.0))
                            {
                                bool activeSoloNew = soloTrks.Any(stT => byT[stT].Any(so => so.R0 < e.R1 && so.R1 > e.R0 && (e.R0 - so.R0) < 12));
                                if (!activeSoloNew)
                                {
                                    e.PrefCh = 0;
                                    e.Prio = 12;
                                    e.Dyn = Math.Max(0.88, Math.Min(1.00, e.Dyn * 1.20));
                                    foreach (int stT in soloTrks)
                                    {
                                        foreach (var so in byT[stT])
                                        {
                                            if (so.R0 <= e.R0 - 12 && so.R1 > e.R0)
                                                so.R1 = e.R0;
                                        }
                                    }
                                }
                            }
                        }

                        foreach (int stT in soloTrks)
                        {
                            foreach (var so in byT[stT])
                            {
                                if (so.Progs.Overlaps(GmPrograms.Choirs))
                                {
                                    bool matchedStr = false;
                                    foreach (int strT in strPadTrks)
                                    {
                                        foreach (var es in byT[strT])
                                        {
                                            if (es.R0 < so.R1 && es.R1 > so.R0)
                                            {
                                                so.Progs.UnionWith(es.Progs);
                                                matchedStr = true;
                                                break;
                                            }
                                        }
                                        if (matchedStr)
                                            break;
                                    }
                                }
                            }
                        }
                    }

                    // 3d. Sectional Solo Lead & Duet Voice Sovereignty
                    (double Sal, double AvgP) SoloSalienceInWindow(int trkId, int w0, int w1)
                    {
                        var wEvs = byT[trkId].Where(x => x.R0 < w1 && x.R1 > w0).ToList();
                        if (wEvs.Count == 0)
                            return (-1e9, 0.0);
                        double spanBars = Math.Max(1.0, (w1 - w0) / (double)Math.Max(4, barRows));
                        int uniqP = wEvs.Select(x => x.Pitch).Distinct().Count();
                        double rawAct = Math.Min(2.2, wEvs.Count / (spanBars * 1.5));
                        double varietyScale = wEvs.Count >= 12 ? Math.Min(1.0, uniqP / 5.0) : 1.0;
                        double activity = rawAct * (0.35 + 0.65 * varietyScale);
                        double contour = Math.Min(1.5, uniqP / 4.0);
                        double avgP = wEvs.Average(x => x.Pitch);
                        double avgD = wEvs.Average(x => x.Dyn);
                        double regScore = Math.Max(-0.5, Math.Min(1.2, (avgP - 58.0) / 18.0));
                        return (1.15 * activity + 0.70 * contour + 0.60 * avgD + 0.55 * regScore, avgP);
                    }

                    foreach (int t in soloTrks)
                    {
                        var evsT = byT[t];
                        if (evsT.Count == 0)
                            continue;
                        int r0T = evsT.Min(e => e.R0);
                        int r1T = evsT.Max(e => e.R1);
                        int superiorOvlCnt = 0;
                        var supFlags = new List<bool>(evsT.Count);
                        var salCache = new Dictionary<int, bool>();

                        foreach (var e in evsT)
                        {
                            bool isSup = false;
                            foreach (int tO in soloTrks)
                            {
                                if (tO == t) continue;
                                var ovlEos = byT[tO].Where(eo => eo.R0 < e.R1 && eo.R1 > e.R0).ToList();
                                if (ovlEos.Count > 0)
                                {
                                    if (!salCache.TryGetValue(tO, out bool otWins))
                                    {
                                        int r0O = byT[tO].Min(x => x.R0);
                                        int r1O = byT[tO].Max(x => x.R1);
                                        int w0 = Math.Max(r0T, r0O);
                                        int w1 = Math.Min(r1T, r1O);
                                        var (sMe, pMe) = SoloSalienceInWindow(t, w0, w1);
                                        var (sOt, pOt) = SoloSalienceInWindow(tO, w0, w1);
                                        otWins = (sOt > sMe + 0.25) || (Math.Abs(sOt - sMe) <= 0.25 && pOt >= pMe + 3.0);
                                        salCache[tO] = otWins;
                                    }
                                    if (otWins)
                                    {
                                        if (ovlEos.All(eo => eo.Pitch <= e.Pitch - 2 && (eo.R1 - eo.R0) >= 24))
                                            continue;
                                        isSup = true;
                                        break;
                                    }
                                }
                            }
                            supFlags.Add(isSup);
                            if (isSup)
                                superiorOvlCnt++;
                        }

                        bool hasSuperiorLead = superiorOvlCnt >= 0.50 * evsT.Count;
                        if (!hasSuperiorLead)
                        {
                            foreach (var e in evsT)
                            {
                                e.PrefCh = 0;
                                e.Prio = 12;
                                e.Dyn = Math.Max(0.88, Math.Min(1.00, e.Dyn * 1.25));
                            }
                        }
                        else
                        {
                            bool ostActiveHere = ostinatoTrks.Any(ot => byT[ot].Any(oe => oe.R0 < r1T && oe.R1 > r0T));
                            if (ostActiveHere && evsT.Any(e => e.Prog is 48 or 49 or 50 or 51) && trkStats[t].AvgDur >= 6.0)
                            {
                                foreach (var e in evsT)
                                {
                                    bool hasHigherNow = soloTrks.Any(tO => tO != t &&
                                        byT[tO].Any(eo => eo.R0 < e.R1 && eo.R1 > e.R0 && eo.Pitch >= e.Pitch + 2));
                                    if (!hasHigherNow)
                                    {
                                        e.PrefCh = 0;
                                        e.Prio = 11;
                                        e.Dyn = Math.Max(0.85, Math.Min(0.98, e.Dyn * 1.20));
                                    }
                                    else
                                    {
                                        e.R1 = e.R0;
                                    }
                                }
                            }
                            else
                            {
                                int duetPrio = ostActiveHere ? 5 : 8;
                                for (int idxE = 0; idxE < evsT.Count; idxE++)
                                {
                                    var e = evsT[idxE];
                                    if (!supFlags[idxE])
                                    {
                                        e.PrefCh = 0;
                                        e.Prio = 11;
                                        e.Dyn = Math.Max(0.86, Math.Min(1.00, e.Dyn * 1.20));
                                    }
                                    else
                                    {
                                        e.PrefCh = 1;
                                        e.Prio = duetPrio;
                                        e.Dyn = Math.Max(0.78, Math.Min(0.92, e.Dyn * 1.15));
                                    }
                                }
                            }
                        }
                    }
                }
                else if (padTrks.Count > 0 && candTrks.Count > 0)
                {
                    var rankedMel = candTrks
                        .OrderByDescending(t => PyMath.Round(trkStats[t].AvgPitch, 1))
                        .ThenByDescending(t => byT[t].Count)
                        .ThenBy(t => t)
                        .ToList();
                    double topAvg = trkStats[rankedMel[0]].AvgPitch;
                    for (int idxM = 0; idxM < rankedMel.Count; idxM++)
                    {
                        int t = rankedMel[idxM];
                        if (trkStats[t].AvgPitch >= topAvg - 3.0 && trkStats[t].Poly <= 0.50)
                        {
                            int melPrio = idxM == 0 ? 12 : 11;
                            foreach (var e in byT[t])
                            {
                                e.PrefCh = 0;
                                e.Prio = Math.Max(e.Prio, melPrio);
                            }
                        }
                        else
                        {
                            foreach (var e in byT[t])
                            {
                                e.PrefCh = 1;
                                e.Prio = Math.Max(e.Prio, 6);
                            }
                        }
                    }
                }
                else if (substTrks.Count >= 3)
                {
                    var monoTrks = substTrks.Where(t => trkStats[t].Poly <= 0.20).ToList();
                    if (monoTrks.Count == substTrks.Count)
                    {
                        var rankedT = substTrks
                            .OrderByDescending(t => PyMath.Round(trkStats[t].AvgPitch, 1))
                            .ThenBy(t => t)
                            .ToList();
                        int topT = rankedT[0];
                        double topAvg = trkStats[topT].AvgPitch;
                        if (topAvg >= 84.0 && rankedT.Count >= 2 && (topAvg - trkStats[rankedT[1]].AvgPitch) >= 14.0)
                        {
                            foreach (var e in byT[topT])
                                e.Pitch -= 12;
                            var st = trkStats[topT];
                            trkStats[topT] = st with { AvgPitch = st.AvgPitch - 12.0 };
                        }
                        int lowestT = rankedT[^1];
                        double lowestAvg = trkStats[lowestT].AvgPitch;
                        var trkRole = new Dictionary<int, int> { [topT] = 0, [lowestT] = 2 };
                        for (int i = 1; i < rankedT.Count - 1; i++)
                        {
                            int t = rankedT[i];
                            trkRole[t] = (trkStats[t].AvgPitch - lowestAvg <= 3.0 && trkStats[t].AvgPitch < 60.5) ? 2 : 1;
                        }
                        var lowTrks = rankedT.Where(t => trkRole.GetValueOrDefault(t) == 2).ToList();
                        if (lowTrks.Count >= 2)
                        {
                            var lowProgs = lowTrks.Select(t => byT[t][0].Prog).ToList();
                            if (lowProgs.Distinct().Count() > 1)
                            {
                                int canonBassProg = lowProgs.Contains(70) ? 70 : lowProgs[^1];
                                foreach (int t in lowTrks)
                                {
                                    foreach (var e in byT[t])
                                    {
                                        e.Prog = canonBassProg;
                                        e.Progs = [canonBassProg];
                                    }
                                }
                            }
                        }
                        foreach (var ev in cleanEvents)
                        {
                            if (trkRole.TryGetValue(ev.Trk, out int role))
                            {
                                ev.PrefCh = role;
                                if (role == 0)
                                {
                                    ev.Prio = Math.Max(ev.Prio, 12);
                                    ev.Dyn = Math.Max(0.85, Math.Min(1.00, ev.Dyn * 1.25));
                                }
                                else if (role == 1 && ev.Trk == rankedT[1] && rankedT.Count >= 4)
                                {
                                    ev.Prio = Math.Max(ev.Prio, 8);
                                }
                                else if (role == 2 && lowestAvg >= 58.0)
                                {
                                    ev.Pitch -= 12;
                                    ev.Prio = Math.Max(ev.Prio, 9);
                                }
                            }
                        }
                    }
                    else if (monoTrks.Count >= 2 && substTrks.Count == 3)
                    {
                        var rankedMono = monoTrks
                            .OrderByDescending(t => PyMath.Round(trkStats[t].AvgPitch, 1))
                            .ThenBy(t => t)
                            .ToList();
                        var trkRole = new Dictionary<int, int>
                        {
                            [rankedMono[0]] = 0,
                            [rankedMono[1]] = 1,
                        };
                        foreach (int ct in substTrks.Where(t => !monoTrks.Contains(t)))
                            trkRole[ct] = 2;
                        foreach (var ev in cleanEvents)
                        {
                            if (trkRole.TryGetValue(ev.Trk, out int role))
                                ev.PrefCh = role;
                        }
                    }
                    else if (substTrks.Count >= 4 || candTrks.Count >= 5)
                    {
                        bool hasPianoArp = substTrks.Any(t =>
                            byT[t].Any(e => GmPrograms.Pianos.Contains(e.Prog)) && trkStats[t].AvgDur <= 4.0);
                        if (hasPianoArp)
                        {
                            foreach (int t in candTrks)
                            {
                                var st = trkStats[t];
                                var tProgs = byT[t].Select(e => e.Prog).ToHashSet();
                                if (st.AvgPitch <= 52.0)
                                {
                                    foreach (var e in byT[t])
                                        e.PrefCh = 2;
                                }
                                else if (tProgs.Any(p => GmPrograms.Cornetts.Contains(p) || GmPrograms.Sackbuts.Contains(p) || GmPrograms.Shawms.Contains(p) || GmPrograms.Flutes.Contains(p) || GmPrograms.Violins.Contains(p)) &&
                                         !tProgs.Overlaps(GmPrograms.Pianos) &&
                                         st.Poly <= 0.15 && st.AvgDur >= 4.0 && st.AvgPitch >= 60.0)
                                {
                                    if (st.AvgDur <= 8.5 || st.AvgPitch >= 68.0 || tProgs.Any(p => GmPrograms.Cornetts.Contains(p) || GmPrograms.Sackbuts.Contains(p) || GmPrograms.Shawms.Contains(p) || GmPrograms.Flutes.Contains(p)))
                                    {
                                        foreach (var e in byT[t])
                                        {
                                            e.PrefCh = 0;
                                            e.Prio = Math.Max(e.Prio, 12);
                                        }
                                    }
                                    else
                                    {
                                        foreach (var e in byT[t])
                                        {
                                            e.PrefCh = 1;
                                            e.Prio = Math.Min(e.Prio, 6);
                                        }
                                    }
                                }
                                else if (tProgs.Overlaps(GmPrograms.Pianos) &&
                                         substTrks.Any(t2 => t2 != t && trkStats[t2].AvgPitch >= 66.0 && !byT[t2].Any(e => GmPrograms.Pianos.Contains(e.Prog))))
                                {
                                    foreach (var e in byT[t])
                                    {
                                        e.PrefCh = 1;
                                        e.Prio = Math.Min(e.Prio, 5);
                                    }
                                }
                            }
                        }
                        else
                        {
                            // Full Symphonic / Large Orchestral Score
                            var non80Buckets = new List<(int Idx, QuantizedEvent Ev)>[totalRows];
                            for (int r = 0; r < totalRows; r++)
                                non80Buckets[r] = [];
                            for (int oIdx = 0; oIdx < cleanEvents.Count; oIdx++)
                            {
                                var o = cleanEvents[oIdx];
                                if (o.Vel != 80)
                                {
                                    int rEnd = Math.Min(totalRows, o.R1);
                                    for (int rx = Math.Max(0, o.R0); rx < rEnd; rx++)
                                        non80Buckets[rx].Add((oIdx, o));
                                }
                            }
                            foreach (var e in cleanEvents)
                            {
                                if (e.Vel == 80)
                                {
                                    var seenOids = new HashSet<int>();
                                    int maxOvlV = -1;
                                    bool tooLoud = false;
                                    int rEnd = Math.Min(totalRows, e.R1);
                                    for (int rx = Math.Max(0, e.R0); rx < rEnd; rx++)
                                    {
                                        foreach (var (oIdx, o) in non80Buckets[rx])
                                        {
                                            if (o.Trk != e.Trk && seenOids.Add(oIdx))
                                            {
                                                if (o.Vel > 55)
                                                {
                                                    tooLoud = true;
                                                    break;
                                                }
                                                if (o.Vel > maxOvlV)
                                                    maxOvlV = o.Vel;
                                            }
                                        }
                                        if (tooLoud)
                                            break;
                                    }
                                    if (!tooLoud && seenOids.Count >= 3 && maxOvlV <= 55)
                                    {
                                        int newV = maxOvlV + 6;
                                        e.Dyn *= newV / 80.0;
                                        e.Vel = newV;
                                    }
                                }
                            }

                            var symBassTrks = candTrks.Where(t =>
                                trkStats[t].AvgPitch <= 48.0 ||
                                (trkStats[t].AvgPitch <= 53.0 && !byT[t].Any(e => GmPrograms.Cornetts.Contains(e.Prog) || GmPrograms.Flutes.Contains(e.Prog) || GmPrograms.Shawms.Contains(e.Prog) || GmPrograms.Chalumeau.Contains(e.Prog))) ||
                                (byT[t].Any(e => GmPrograms.Cellos.Contains(e.Prog) || GmPrograms.BassLute.Contains(e.Prog) || GmPrograms.Dulzian.Contains(e.Prog)) && trkStats[t].AvgPitch < 56.0)).ToList();

                            int? primSymBass = symBassTrks.Count > 0
                                ? symBassTrks.OrderBy(t => byT[t].Any(e => GmPrograms.Cellos.Contains(e.Prog) || GmPrograms.BassLute.Contains(e.Prog) || e.Prog is 48 or 49) ? 0 : 1)
                                             .ThenBy(t => PyMath.Round(trkStats[t].AvgPitch, 1))
                                             .ThenByDescending(t => byT[t].Count)
                                             .First()
                                : null;

                            foreach (int t in symBassTrks)
                            {
                                bool isPb = t == primSymBass;
                                var evsSb = byT[t].OrderBy(x => x.R0).ToList();
                                for (int idxSb = 0; idxSb < evsSb.Count; idxSb++)
                                {
                                    var e = evsSb[idxSb];
                                    if (GetExtraBool(e, "is_coda_synth"))
                                        continue;
                                    if (e.Pitch >= 55 && cleanEvents.Any(o => !ReferenceEquals(o, e) && o.Pitch < 55 && o.R0 <= e.R0 && e.R0 < o.R1))
                                    {
                                        e.PrefCh = 1;
                                        e.Prio = e.Vel >= 60 ? 8 : 5;
                                        continue;
                                    }
                                    e.PrefCh = 2;
                                    e.Prio = (!isPb && (e.R1 - e.R0) <= 32) ? 11 : (isPb ? 10 : 8);
                                    if (isPb && (e.R1 - e.R0) >= 32 && idxSb + 1 < evsSb.Count)
                                    {
                                        int gapSb = evsSb[idxSb + 1].R0 - e.R1;
                                        if (gapSb > 0 && gapSb <= 16 &&
                                            cleanEvents.Any(o => !symBassTrks.Contains(o.Trk) && o.R0 <= e.R1 && o.R1 >= evsSb[idxSb + 1].R0))
                                        {
                                            e.R1 = evsSb[idxSb + 1].R0;
                                        }
                                    }
                                }
                            }

                            var symPadTrks = candTrks.Where(t =>
                                !symBassTrks.Contains(t) &&
                                !byT[t].Any(e => GmPrograms.Cornetts.Contains(e.Prog) || GmPrograms.Shawms.Contains(e.Prog) || GmPrograms.Flutes.Contains(e.Prog)) &&
                                ((trkStats[t].Poly >= 0.45 && trkStats[t].AvgPitch < 66.0) || byT[t].Any(e => GetExtraBool(e, "is_trem_pad")))).ToList();

                            foreach (int t in symPadTrks)
                            {
                                foreach (var e in byT[t])
                                {
                                    if (GetExtraBool(e, "is_coda_synth"))
                                        continue;
                                    e.PrefCh = symBassTrks.Count > 0 ? 1 : (e.Pitch < 50 ? 2 : 1);
                                    e.Prio = e.Pitch < 50 ? 3 : 4;
                                }
                            }

                            var symMelTrks = candTrks.Where(t => !symBassTrks.Contains(t) && !symPadTrks.Contains(t)).ToList();
                            var topMelNotes = new List<QuantizedEvent>();
                            foreach (int t in symMelTrks)
                            {
                                var byR0M = new Dictionary<int, List<QuantizedEvent>>();
                                foreach (var e in byT[t])
                                {
                                    if (!byR0M.TryGetValue(e.R0, out var gList))
                                    {
                                        gList = [];
                                        byR0M[e.R0] = gList;
                                    }
                                    gList.Add(e);
                                }
                                foreach (var grpM in byR0M.Values)
                                {
                                    grpM.Sort((a, b) => b.Pitch.CompareTo(a.Pitch));
                                    topMelNotes.Add(grpM[0]);
                                    foreach (var lowE in grpM.Skip(1))
                                    {
                                        lowE.PrefCh = symBassTrks.Count > 0 ? 1 : (lowE.Pitch <= 50 ? 2 : 1);
                                        lowE.Prio = 3;
                                    }
                                }
                            }

                            var movingMelNotes = topMelNotes.Where(e => (e.R1 - e.R0) is >= 2 and <= 24).ToList();
                            var movingByTrk = new Dictionary<int, List<QuantizedEvent>>();
                            foreach (var mo in topMelNotes)
                            {
                                if (mo.R1 - mo.R0 <= 16)
                                {
                                    if (!movingByTrk.TryGetValue(mo.Trk, out var mList))
                                    {
                                        mList = [];
                                        movingByTrk[mo.Trk] = mList;
                                    }
                                    mList.Add(mo);
                                }
                            }

                            foreach (var e in topMelNotes)
                            {
                                if (GetExtraBool(e, "is_coda_synth"))
                                    continue;
                                int durE = e.R1 - e.R0;
                                var ovlMoving = movingMelNotes.Where(o => !ReferenceEquals(o, e) && o.Trk != e.Trk && o.R0 < e.R1 && o.R1 > e.R0).ToList();
                                int ovlSpan = ovlMoving.Sum(o => Math.Min(e.R1, o.R1) - Math.Max(e.R0, o.R0));
                                bool isPhraseResolution = movingByTrk.TryGetValue(e.Trk, out var mTrkList) &&
                                    mTrkList.Any(prevM => !ReferenceEquals(prevM, e) && prevM.R0 < e.R0 && (e.R0 - prevM.R1) is >= 0 and <= 4);

                                if (durE >= 32 && !isPhraseResolution && ovlMoving.Count >= 3 && ovlSpan >= durE * 0.50)
                                {
                                    bool isLouderSoloHold = ovlMoving.All(o => e.Vel >= o.Vel + 12);
                                    e.PrefCh = 1;
                                    e.Prio = isLouderSoloHold ? 11 : 4;
                                    continue;
                                }

                                bool hasHigherMoving = ovlMoving.Any(o => o.Trk != e.Trk && o.Pitch >= e.Pitch + 4 && o.R0 <= e.R0 && e.R0 < o.R1);
                                if (!hasHigherMoving)
                                {
                                    e.PrefCh = 0;
                                    e.Prio = (e.Vel >= 95 && e.Progs.Any(p => GmPrograms.Cornetts.Contains(p) || GmPrograms.Sackbuts.Contains(p))) ? 13 : 12;
                                }
                                else
                                {
                                    bool isHeroicCounter = e.Vel >= 52 || e.Progs.Any(p => GmPrograms.Cornetts.Contains(p) || GmPrograms.Sackbuts.Contains(p) || GmPrograms.Shawms.Contains(p));
                                    e.PrefCh = 1;
                                    e.Prio = isHeroicCounter ? 11 : 7;
                                }
                            }
                        }
                    }
                }
            }
        }

        var rowActive = new List<QuantizedEvent>[totalRows];
        for (int r = 0; r < totalRows; r++)
            rowActive[r] = [];
        for (int evId = 0; evId < cleanEvents.Count; evId++)
        {
            var ev = cleanEvents[evId];
            ev.Id = evId;
            int rEnd = Math.Min(totalRows, ev.R1);
            for (int r = Math.Max(0, ev.R0); r < rEnd; r++)
                rowActive[r].Add(ev);
        }

        Stage2Percussion.ApplyKthPhraseDynamics(cleanEvents, barRows);

        double msAlloc = multispeed == 0 ? 0.5 : Math.Max(1, multispeed);
        int defChordStepF = Math.Max(2, Math.Min(64, PyMath.RoundToInt(1.0 * msAlloc)));
        var chordCounter = new Dictionary<(string IvsKey, string Fam, int StepF), (ChordSpec Spec, int Count)>();
        var rowChordSpec = new (int BaseP, int[] Ivs, string Fam, int StepF, int CR0, int CR1, double CDyn, HashSet<int> AbsIds)?[totalRows];

        foreach (var ev in cleanEvents)
        {
            if (ev.PadChordIvs is { Count: > 0 } padIvs && ev.R0 < totalRows)
            {
                string fam = SidTables.GetInstrumentFamily(ev.Progs);
                int[] ivsArr = [.. padIvs];
                int stepF = GetExtraInt(ev, "roll_step_frames") ?? defChordStepF;
                string ivsKey = string.Join(",", ivsArr);
                var ck = (ivsKey, fam, stepF);
                chordCounter[ck] = chordCounter.TryGetValue(ck, out var cur)
                    ? (cur.Spec, cur.Count + 1)
                    : (new ChordSpec(ivsArr, fam, stepF), 1);
                rowChordSpec[ev.R0] = (ev.Pitch, ivsArr, fam, stepF, ev.R0, ev.R1, ev.Dyn, [ev.Id]);
            }
        }

        for (int r = 0; r < totalRows; r++)
        {
            var acts = rowActive[r];
            if (acts.Count == 0)
                continue;

            var byPitch = new Dictionary<(int? PrefCh, int Pitch), QuantizedEvent>();
            foreach (var ev in acts)
            {
                var p = (ev.PrefCh, ev.Pitch);
                if (!byPitch.TryGetValue(p, out var cur) ||
                    (ev.R0, ev.Prio, ev.R1).CompareTo((cur.R0, cur.Prio, cur.R1)) > 0)
                {
                    byPitch[p] = ev;
                }
            }

            var distinct = byPitch.Values
                .OrderByDescending(x => x.Pitch)
                .ThenByDescending(x => x.Prio)
                .ToList();
            rowActive[r] = distinct;

            int chordBundleMinV = numCh <= 3 ? 3 : (numCh - ((numCh >= 9 && percEvents.Count >= 8) ? 1 : 0) + 1);
            if (distinct.Count >= chordBundleMinV && rowChordSpec[r] is null)
            {
                var innerPool = distinct[^1].PrefCh == 1 ? distinct.Skip(1).ToList() : distinct.Skip(1).SkipLast(1).ToList();
                var middle = innerPool.Where(e => e.PrefCh is not (0 or 2)).OrderBy(x => x.Pitch).ToList();
                if (middle.Count < 2 && distinct.Count >= 4)
                    middle = distinct.Skip(1).SkipLast(1).Where(e => e.PrefCh != 0).OrderBy(x => x.Pitch).ToList();
                var midNew = middle.Where(mv => mv.R0 == r).ToList();

                bool hasActive1RowRun = midNew.Any(mv =>
                    (mv.R1 - mv.R0) <= 1 &&
                    new[] { r - 1, r + 1 }.Any(rAdj =>
                        rAdj >= 0 && rAdj < totalRows &&
                        rowActive[rAdj].Any(eAdj => eAdj.Trk == mv.Trk && eAdj.R0 == rAdj && (eAdj.R1 - eAdj.R0) <= 2)));

                if (midNew.Count >= 2 && !hasActive1RowRun)
                {
                    int baseP = midNew[0].Pitch;
                    var allMidProgs = midNew.SelectMany(mv => mv.Progs).ToHashSet();
                    string fam = SidTables.GetInstrumentFamily(allMidProgs);
                    bool sameMidTrk = midNew.Select(mv => mv.Trk).Distinct().Count() == 1;
                    bool allowArpBundle = fam == "pluck";
                    int minChordBase = (sameMidTrk || midNew.All(mv => mv.PrefCh == 1)) ? 48 : 55;
                    if (baseP >= minChordBase && allowArpBundle)
                    {
                        var ivs = new List<int> { 0 };
                        foreach (var mv in midNew.Skip(1))
                        {
                            int? folded = FoldChordInterval(mv.Pitch - baseP);
                            if (folded is { } fVal && !ivs.Contains(fVal))
                                ivs.Add(fVal);
                            if (ivs.Count == 3)
                                break;
                        }
                        if (ivs.Count >= 2)
                        {
                            int[] ivsArr = [0, .. ivs.Skip(1).OrderBy(x => x)];
                            int? rollStep = midNew.Select(mv => GetExtraInt(mv, "roll_step_frames")).FirstOrDefault(x => x is not null);
                            int stepF = rollStep ?? defChordStepF;
                            int chordDurR = Math.Max(1, midNew.Max(mv => mv.R1) - r);
                            double availGateS = Math.Max(0.040, chordDurR * secPerRow - 0.035);
                            int maxFitF = Math.Max(2, (int)((availGateS * 0.35 * (GmPrograms.PalFps * msAlloc)) / Math.Max(1, ivsArr.Length - 1)));
                            stepF = Math.Min(stepF, maxFitF);
                            string ivsKey = string.Join(",", ivsArr);
                            var ck = (ivsKey, fam, stepF);
                            chordCounter[ck] = chordCounter.TryGetValue(ck, out var cur)
                                ? (cur.Spec, cur.Count + 1)
                                : (new ChordSpec(ivsArr, fam, stepF), 1);
                            rowChordSpec[r] = (baseP, ivsArr, fam, stepF, r, midNew.Max(mv => mv.R1), midNew[0].Dyn, midNew.Select(mv => mv.Id).ToHashSet());
                        }
                    }
                }
            }
        }

        var topChords = chordCounter.Values
            .OrderByDescending(x => x.Count)
            .Take(16)
            .Select(x => x.Spec)
            .ToList();

        var buildRes = SidTables.BuildTablesAndInstruments(topChords, sidModel, multispeed);
        var instruments = buildRes.Instruments;
        var chordInstMap = buildRes.ChordInstMap;
        var tables = buildRes.Tables;
        var fxPtrs = buildRes.FxPtrs;

        var activeCleanEvents = cleanEvents.Where(e => e.R1 > e.R0).ToList();
        if (numSids >= 2)
            DualSid.AssignDualSidRoles(activeCleanEvents, numSids);

        var songLufsProfile = new Dictionary<string, LoudnessProfileEntry>(MidiParser.GetLoudnessProfile(sidModel), StringComparer.Ordinal);

        AutotuneResult? autotuneRes = null;
        if (autotune && autotuneHook is not null)
        {
            var extraRmProgs = percEvents.Select(ev => ev.Prog).ToHashSet();
            var req = new AutotuneRequest(
                activeCleanEvents,
                instruments,
                tables,
                fxPtrs,
                songLufsProfile,
                secPerRow,
                sidModel,
                barRows,
                multispeed,
                brightness,
                filterRouting,
                extraRmProgs,
                percEvents,
                numSids,
                chipModels,
                stereoStage,
                layering && maxRamBytes is null,
                autotuneMaxClusters,
                autotuneCache?.State,
                autotuneCache is not null && autotuneCache.State is null
            );
            autotuneRes = autotuneHook.AutotuneSongInstruments(req);
            if (autotuneCache is not null && autotuneRes.State is not null)
                autotuneCache.State = autotuneRes.State;
        }

        int stPortaFast = fxPtrs["porta_fast"];
        int stPortaExpr = fxPtrs["porta_expr"];
        int stDetune = fxPtrs["detune"];
        int stVibExpr = fxPtrs["vib_expr"];

        var cantabileSlurInsts = new HashSet<int> { 1, 2, 3, 4, 5, 10, 11, 12, 13, 18, 19, 20, 29, 30, 31, 32, 40, 41, 43, 44, 50, 51 };
        if (autotune)
        {
            for (int iIdx = 1; iIdx <= instruments.Count; iIdx++)
            {
                var insDef = instruments[iIdx - 1];
                if (insDef.IsAutotunedMelodic)
                {
                    if (insDef.BaseS >= 8 && ((insDef.GateTimer & 0xC0) != 0 || insDef.BaseS >= 9))
                        cantabileSlurInsts.Add(iIdx);
                    else
                        cantabileSlurInsts.Remove(iIdx);
                }
            }
        }

        var instMaxWtRel = new Dictionary<int, int>();
        for (int insI = 1; insI <= instruments.Count; insI++)
        {
            int wPtr = instruments[insI - 1].WtPtr;
            int maxRel = 0;
            int idxW = wPtr;
            var visW = new HashSet<int>();
            while (idxW >= 1 && idxW <= tables.WtL.Count && visW.Add(idxW))
            {
                byte lw = tables.WtL[idxW - 1];
                byte rw = tables.WtR[idxW - 1];
                if (lw == 0xFF)
                    break;
                if (lw is >= 0x10 and < 0xF0 && rw < 0x60 && rw > maxRel)
                    maxRel = rw;
                idxW++;
            }
            instMaxWtRel[insI] = maxRel;
        }

        var autotunedChordCache = new Dictionary<(int BaseInstId, string IvsKey, int StepF), int>();
        int maxAutotunedChords = Math.Max(12, topChords.Count + 4);

        int? GetAutotunedChordInst(int baseInstId, int[] ivsT, int stepF)
        {
            if (!autotune || baseInstId < 1 || baseInstId > instruments.Count)
                return null;
            var baseIns = instruments[baseInstId - 1];
            if (!baseIns.IsAutotunedMelodic)
                return null;
            string ivsKey = string.Join(",", ivsT);
            var key = (baseInstId, ivsKey, stepF);
            if (autotunedChordCache.TryGetValue(key, out int cached))
                return cached;
            if (autotunedChordCache.Count >= maxAutotunedChords)
                return null;

            byte sustW = 0x41;
            int idxWb = baseIns.WtPtr;
            var visWb = new HashSet<int>();
            while (idxWb >= 1 && idxWb <= tables.WtL.Count && visWb.Add(idxWb))
            {
                byte lwB = tables.WtL[idxWb - 1];
                if (lwB == 0xFF)
                    break;
                if (lwB is >= 0x10 and < 0xF0)
                    sustW = lwB;
                idxWb++;
            }
            if (sustW is 0x61 or 0x71)
                sustW = baseIns.PtPtr > 0 ? (byte)0x41 : (byte)0x21;

            byte d0 = (byte)ivsT[0];
            byte d1 = (byte)ivsT[1];
            byte? d2 = ivsT.Length >= 3 ? (byte)ivsT[2] : null;
            var rowsC = new List<(byte W, byte R)>();
            int sf = Math.Max(1, Math.Min(15, stepF));
            rowsC.Add((sustW, d0));
            if (sf >= 2)
                rowsC.Add(((byte)(sf - 1), d0));
            rowsC.Add((sustW, d1));
            if (d2 is { } d2Val)
            {
                if (sf >= 2)
                    rowsC.Add(((byte)(sf - 1), d1));
                rowsC.Add((sustW, d2Val));
            }

            int newWp = tables.WtL.Count + 1;
            foreach (var (lwC, rwC) in rowsC)
            {
                tables.WtL.Add(lwC);
                tables.WtR.Add(rwC);
            }
            tables.WtL.Add(0xFF);
            tables.WtR.Add(0x00);

            string baseNm = string.IsNullOrEmpty(baseIns.Name) ? "Chord" : (baseIns.Name.Length > 8 ? baseIns.Name[..8] : baseIns.Name).TrimEnd();
            string ivTag = $"+{d1}" + (d2 is { } d2v ? $"+{d2v}" : "");
            string fullNm = $"{baseNm} {ivTag}";
            int newId = instruments.Count + 1;
            instruments.Add(new InstrumentDef
            {
                Id = newId,
                Name = fullNm.Length > 15 ? fullNm[..15] : fullNm,
                Ad = baseIns.Ad,
                Sr = baseIns.Sr,
                WtPtr = newWp,
                PtPtr = baseIns.PtPtr,
                FtPtr = baseIns.FtPtr,
                StPtr = baseIns.StPtr,
                VibDelay = baseIns.VibDelay,
                GateTimer = baseIns.GateTimer,
                FirstWave = baseIns.FirstWave,
                IsChord = true,
            });
            instMaxWtRel[newId] = ivsT.Max();
            autotunedChordCache[key] = newId;
            return newId;
        }

        var autotuneSecs = autotuneRes?.Sections ?? [];
        var chipAffinityMap = (autotune && numSids >= 2) ? autotuneRes?.ChipAffinityMap : null;
        int percReservedCh = (numSids >= 3 && percEvents.Count >= 8) ? 8 : -1;
        var secFtMapInit = autotune ? autotuneRes?.SectionFtPtrs : null;
        var secFtMapByChipInit = autotune ? autotuneRes?.SectionFtPtrsByChip : null;
        var secMaskById = new Dictionary<int, int>();
        var secMaskByChipId = new Dictionary<int, Dictionary<int, int>>();
        for (int ci = 0; ci < numSids; ci++)
            secMaskByChipId[ci] = new Dictionary<int, int>();

        if (secFtMapInit is not null)
        {
            foreach (var (sIdF, fpF) in secFtMapInit)
            {
                secMaskById[sIdF] = (fpF >= 1 && fpF <= tables.FtR.Count && tables.FtL[fpF - 1] >= 0x80 && tables.FtL[fpF - 1] != 0xFF)
                    ? (tables.FtR[fpF - 1] & 0x07)
                    : 0x07;
            }
        }
        if (secFtMapByChipInit is not null)
        {
            foreach (var (ci, fmC) in secFtMapByChipInit)
            {
                if (!secMaskByChipId.TryGetValue(ci, out var d))
                {
                    d = new Dictionary<int, int>();
                    secMaskByChipId[ci] = d;
                }
                foreach (var (sIdF, fpF) in fmC)
                {
                    d[sIdF] = (fpF >= 1 && fpF <= tables.FtR.Count && tables.FtL[fpF - 1] >= 0x80 && tables.FtL[fpF - 1] != 0xFF)
                        ? (tables.FtR[fpF - 1] & 0x07)
                        : 0x07;
                }
            }
        }
        else
        {
            secMaskByChipId[0] = new Dictionary<int, int>(secMaskById);
        }

        int GetSecId(int rIdx)
        {
            if (autotuneSecs.Count == 0)
                return 0;
            if (rIdx >= autotuneSecs[^1].R1)
                return autotuneSecs.Count - 1;
            for (int si = 0; si < autotuneSecs.Count; si++)
            {
                if (autotuneSecs[si].R0 <= rIdx && rIdx < autotuneSecs[si].R1)
                    return si;
            }
            return 0;
        }

        (int InstId, int? TunedInst) ResolveInstForEv(QuantizedEvent evCand, int chCand, int secIdVal, int fluteCntVal, bool isTuttiVal)
        {
            string pkC = MakeProgKey(evCand.Progs);
            int dbC = MidiParser.QuantizeDurationToMusicalBin(Math.Max(1, evCand.R1 - evCand.R0), secPerRow);
            string stC = dbC <= 3 ? "short" : "long";
            int localCh = PyMath.Mod(chCand, 3);

            if (autotuneRes is { InstMap: { Count: > 0 } imap })
            {
                if (imap.TryGetValue((secIdVal, pkC, chCand, dbC, null), out int ti) ||
                    imap.TryGetValue((secIdVal, pkC, localCh, dbC, null), out ti) ||
                    imap.TryGetValue((secIdVal, pkC, null, dbC, null), out ti) ||
                    imap.TryGetValue((secIdVal, pkC, null, null, stC), out ti) ||
                    imap.TryGetValue((secIdVal, pkC, null, null, null), out ti) ||
                    imap.TryGetValue((null, pkC, chCand, dbC, null), out ti) ||
                    imap.TryGetValue((null, pkC, localCh, dbC, null), out ti) ||
                    imap.TryGetValue((null, pkC, null, dbC, null), out ti) ||
                    imap.TryGetValue((null, pkC, null, null, stC), out ti) ||
                    imap.TryGetValue((null, pkC, null, null, null), out ti))
                {
                    return (ti, ti);
                }
            }

            bool d2fl = fluteCntVal >= 2 && localCh > 0 && evCand.Progs.Overlaps(GmPrograms.Flutes);
            return (SidTables.MapProgsAndRoleToInst(
                evCand.Progs, localCh, d2fl, homogeneousEnsemble, isTuttiVal, evCand.Vel), null);
        }

        var phraseMaxVoices = new int[totalRows];
        for (int r = 0; r < totalRows; r++)
        {
            int w0 = Math.Max(0, r - 8);
            int w1 = Math.Min(totalRows, r + 12);
            int mx = 0;
            for (int k = w0; k < w1; k++)
            {
                if (rowActive[k].Count > mx)
                    mx = rowActive[k].Count;
            }
            phraseMaxVoices[r] = mx;
        }

        // Bar-wise stream role locking & time-dependent prominence model
        var barTuttiMap = new Dictionary<int, bool>();
        var barPrimaryBassTrk = new Dictionary<int, int>();
        int numBars = (totalRows + barRows - 1) / barRows;
        bool prevTutti = false;

        for (int bIdx = 0; bIdx < numBars; bIdx++)
        {
            int bR0 = bIdx * barRows;
            int bR1 = Math.Min(totalRows, bR0 + barRows);
            var seenBIds = new HashSet<int>();
            var bEvs = new List<QuantizedEvent>();
            for (int rk = bR0; rk < bR1; rk++)
            {
                foreach (var e in rowActive[rk])
                {
                    if (seenBIds.Add(e.Id))
                        bEvs.Add(e);
                }
            }
            if (bEvs.Count == 0)
            {
                barTuttiMap[bIdx] = prevTutti;
                continue;
            }

            int maxVBar = 0;
            int loudRows = 0;
            for (int rk = bR0; rk < bR1; rk++)
            {
                if (rowActive[rk].Count > maxVBar)
                    maxVBar = rowActive[rk].Count;
                if (rowActive[rk].Count >= 4 && rowActive[rk].Count(e => e.Dyn >= 0.76) >= 3)
                    loudRows++;
            }
            if (maxVBar >= 5 && loudRows >= 4)
                prevTutti = true;
            else if (maxVBar <= 3 || loudRows == 0)
                prevTutti = false;
            barTuttiMap[bIdx] = prevTutti;

            var bassCandsByTrk = new Dictionary<int, List<QuantizedEvent>>();
            foreach (var e in bEvs)
            {
                if (e.LockCh is null && e.PrefCh == 2 && e.Pitch >= 55 &&
                    bEvs.Any(o => !ReferenceEquals(o, e) && o.Pitch < 55 && o.R0 < e.R1 && o.R1 > e.R0))
                {
                    e.PrefCh = 1;
                    e.Prio = Math.Min(e.Prio, 8);
                }
                else if (!(e.LockCh is not null && e.PrefCh == 1) &&
                         (e.Pitch < 55 || e.PrefCh == 2) &&
                         (e.PrefCh is 2 or null || (e.PrefCh == 1 && e.Pitch < 50)))
                {
                    if (!bassCandsByTrk.TryGetValue(e.Trk, out var bList))
                    {
                        bList = [];
                        bassCandsByTrk[e.Trk] = bList;
                    }
                    bList.Add(e);
                }
            }

            if (bassCandsByTrk.Count > 0)
            {
                int primBTrk = bassCandsByTrk.Keys
                    .OrderBy(tId =>
                    {
                        var tEs = bassCandsByTrk[tId];
                        bool isExplicitB = tEs.Any(x => GmPrograms.Cellos.Contains(x.Prog) || GmPrograms.BassLute.Contains(x.Prog) || GmPrograms.Dulzian.Contains(x.Prog));
                        return isExplicitB ? 0 : 1;
                    })
                    .ThenBy(tId => PyMath.Round(bassCandsByTrk[tId].Average(x => x.Pitch), 1))
                    .ThenByDescending(tId => bassCandsByTrk[tId].Count)
                    .First();
                barPrimaryBassTrk[bIdx] = primBTrk;

                foreach (var (tId, tEs) in bassCandsByTrk)
                {
                    if (tId != primBTrk)
                    {
                        foreach (var e in tEs)
                        {
                            if (e.LockCh is null && e.Pitch >= 46 &&
                                bassCandsByTrk[primBTrk].Any(pbE => pbE.R0 < e.R1 && pbE.R1 > e.R0))
                            {
                                e.PrefCh = 1;
                                e.Prio = Math.Min(e.Prio, 6);
                            }
                        }
                    }
                }
            }
        }

        var lockedBassInst = new Dictionary<(int Trk, bool IsTutti, int SecId, bool IsShort), int>();

        double ComputeEventProminence(QuantizedEvent ev, int rNow, int rkIdx, int nActive)
        {
            int age = Math.Max(0, rNow - ev.R0);
            string fam = SidTables.GetInstrumentFamily(ev.Progs);
            double decayF = fam == "pluck"
                ? Math.Max(0.28, Math.Pow(0.84, age))
                : Math.Max(0.68, Math.Pow(0.97, age));
            double attackBoost = age == 0 ? 6.0 : (age == 1 ? 2.0 : 0.0);
            int? prefC = ev.PrefCh;
            double roleW;
            if (prefC == 0 || (prefC is null && rkIdx == 0))
                roleW = 5.5;
            else if (prefC == 2 && (barPrimaryBassTrk.TryGetValue(PyMath.FloorDiv(rNow, barRows), out int pbTrk) && ev.Trk == pbTrk || rkIdx == nActive - 1))
                roleW = 4.5;
            else
                roleW = 2.0;
            int dur = Math.Max(1, ev.R1 - ev.R0);
            double motionBonus = dur <= 6 ? 1.8 : (dur <= 16 ? 0.0 : -1.2 * Math.Min(1.0, age / 8.0));
            return (ev.Prio * 1.2 + roleW + motionBonus) * decayF * (0.6 + 0.4 * ev.Dyn) + attackBoost;
        }

        // Channel 2 activation & hysteresis
        var ch2Active = new bool[totalRows];
        bool c2State = false;
        for (int r = 0; r < totalRows; r++)
        {
            int cnt = rowActive[r].Count;
            bool hasCh2Pref = rowActive[r].Any(e =>
                e.PrefCh == 2 || (cnt >= 2 && e.PrefCh == 1 && e.LockCh is null && e.Pitch <= 52));
            bool lookahead3V = false;
            int laEnd = Math.Min(totalRows, r + 16);
            for (int k = r; k < laEnd; k++)
            {
                if (rowActive[k].Count >= 3)
                {
                    lookahead3V = true;
                    break;
                }
            }
            if (cnt >= 3 || hasCh2Pref || lookahead3V)
            {
                c2State = true;
            }
            else if (c2State)
            {
                int wEnd = Math.Min(totalRows, r + 32);
                bool allSimple = true;
                for (int k = r; k < wEnd; k++)
                {
                    if (rowActive[k].Count > 2 || rowActive[k].Any(e => e.PrefCh == 2))
                    {
                        allSimple = false;
                        break;
                    }
                }
                if (allSimple)
                    c2State = false;
            }
            ch2Active[r] = c2State;
        }

        var chRows = new TrackerRow[numCh][];
        var chActiveEv = new QuantizedEvent?[numCh][];
        var chPitchAt = new int[numCh][];
        var chR0At = new int[numCh][];
        var chInstAt = new int[numCh][];
        for (int c = 0; c < numCh; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            Array.Fill(chRows[c], TrackerRow.Empty);
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            chPitchAt[c] = new int[totalRows];
            chR0At[c] = new int[totalRows];
            chInstAt[c] = new int[totalRows];
        }

        string effVoiceAlloc = voiceAlloc == "auto" ? (maxRamBytes is not null ? "fixed" : "poly") : voiceAlloc;
        var chReleaseEnd = new int[numCh];
        bool[][]? chTailRing = effVoiceAlloc == "poly" ? new bool[numCh][] : null;
        if (chTailRing is not null)
        {
            for (int c = 0; c < numCh; c++)
                chTailRing[c] = new bool[totalRows];
        }
        int polySpillCount = 0;
        var droppedAtRow = new List<QuantizedEvent>[totalRows];
        for (int r = 0; r < totalRows; r++)
            droppedAtRow[r] = [];

        var curEvId = new int?[numCh];
        var curEvObj = new QuantizedEvent?[numCh];
        var curEnd = new int[numCh];
        var curR0 = new int[numCh];
        var curGtNote = new int[numCh];
        var curSoundingInst = new int[numCh];
        var curSlurRows = new int[numCh];
        var curSlurNotes = new int[numCh];
        var srCloneCache = new Dictionary<(int Inst, byte SoftAd, byte SrArg), int>();
        var usedInstSet = new HashSet<int>();
        var silentRows = new int[numCh];
        Array.Fill(silentRows, 999);
        var lastPlayedEv = new QuantizedEvent?[numCh];
        var echoStepCnt = new int[numCh];
        int lastLeadInstCh0 = 0;
        int? lastLeadPitchCh0 = null;
        int lastLeadRCh0 = -999;
        var evAssignedCh = new Dictionary<int, int?>();

        void MarkReleaseTail(int chIdx, int startR)
        {
            if (effVoiceAlloc != "poly" || chTailRing is null)
                return;
            int insC = curSoundingInst[chIdx];
            if (insC < 1 || insC > instruments.Count || GmPrograms.UnpitchedPercInsts.Contains(insC))
                return;
            int bR = instruments[insC - 1].BaseR;
            if (bR < 7)
                return;
            double tailSec = Math.Min(1.2, Stage3Fx.SidRelSecTable[Math.Min(15, bR)] * 0.45);
            int tailRows = Math.Max(1, Math.Min(12, PyMath.RoundToInt(tailSec / Math.Max(0.02, secPerRow))));
            int endT = Math.Min(totalRows, startR + tailRows);
            chReleaseEnd[chIdx] = Math.Max(chReleaseEnd[chIdx], endT);
            for (int kt = startR; kt < endT; kt++)
                chTailRing[chIdx][kt] = true;
        }

        void ClearReleaseTail(int chIdx, int startR)
        {
            if (effVoiceAlloc == "poly" && chTailRing is not null && chReleaseEnd[chIdx] > startR)
            {
                int endK = Math.Min(totalRows, chReleaseEnd[chIdx]);
                for (int kt = startR; kt < endK; kt++)
                    chTailRing[chIdx][kt] = false;
            }
            chReleaseEnd[chIdx] = 0;
        }

        for (int r = 0; r < totalRows; r++)
        {
            var distinct = rowActive[r];
            var prevEndedObj = new QuantizedEvent?[numCh];
            var prevEndedEnd = new int[numCh];
            for (int ch = 0; ch < numCh; ch++)
            {
                if (curEvId[ch] is not null && r >= curEnd[ch])
                {
                    MarkReleaseTail(ch, r);
                    prevEndedObj[ch] = curEvObj[ch];
                    prevEndedEnd[ch] = curEnd[ch];
                    curEvId[ch] = null;
                    curEvObj[ch] = null;
                    curR0[ch] = 0;
                    curGtNote[ch] = 0;
                }
            }

            if (distinct.Count == 0)
            {
                for (int ch = 0; ch < numCh; ch++)
                {
                    if (curEvId[ch] is not null)
                        MarkReleaseTail(ch, r);
                    curEvId[ch] = null;
                    curEvObj[ch] = null;
                    curR0[ch] = 0;
                    curGtNote[ch] = 0;
                    curSoundingInst[ch] = 0;
                    curSlurRows[ch] = 0;
                    curSlurNotes[ch] = 0;
                    if (silentRows[ch] == 0)
                        chRows[ch][r].Note = 0xBE;
                    silentRows[ch]++;
                }
                continue;
            }

            var chBusy = new bool[numCh];
            for (int c = 0; c < numCh; c++)
            {
                chBusy[c] = curEvId[c] is not null;
                if (chBusy[c])
                    silentRows[c] = 0;
            }

            var unassigned = new List<QuantizedEvent>();
            foreach (var ev in distinct)
            {
                int eid = ev.Id;
                if (evAssignedCh.TryGetValue(eid, out int? assignedC))
                {
                    if (assignedC is { } ac && curEvId[ac] == eid)
                    {
                        chBusy[ac] = true;
                        silentRows[ac] = 0;
                    }
                }
                else if (ev.R0 == r)
                {
                    unassigned.Add(ev);
                }
            }

            if (unassigned.Count > 0)
            {
                _ = phraseMaxVoices[r];
                int fluteCount = distinct.Count(ev => ev.Progs.Overlaps(GmPrograms.Flutes));
                var rankOf = new Dictionary<int, int>(distinct.Count);
                for (int idx = 0; idx < distinct.Count; idx++)
                    rankOf[distinct[idx].Id] = idx;
                int nNow = distinct.Count;
                bool allowCh2 = ch2Active[r];
                bool isSectionTutti = barTuttiMap.GetValueOrDefault(PyMath.FloorDiv(r, barRows), false);
                var cSpec = rowChordSpec[r];
                bool chordAssigned = false;

                (int Onset, int RolePrio, double Prom, int NegRk) AllocSortKey(QuantizedEvent ev)
                {
                    int rk = rankOf[ev.Id];
                    int? prefC = ev.PrefCh;
                    bool isMelody = prefC == 0 || (prefC is null && rk == 0);
                    bool isBass = prefC == 2 && ((barPrimaryBassTrk.TryGetValue(PyMath.FloorDiv(r, barRows), out int pbT) && ev.Trk == pbT) || rk == nNow - 1);
                    bool isCh1RunCont = prefC == 1 &&
                                        (ev.R1 - ev.R0) <= 2 &&
                                        curEvObj[1] is { } c1Obj &&
                                        c1Obj.Trk == ev.Trk &&
                                        (r - curR0[1]) == 1;
                    int rolePrio = isMelody ? 3 : ((isBass || isCh1RunCont) ? 2 : 1);
                    double prom = ComputeEventProminence(ev, r, rk, nNow);
                    return (ev.R0 == r ? 1 : 0, rolePrio, PyMath.Round(prom, 3), -rk);
                }

                unassigned.Sort((a, b) => AllocSortKey(b).CompareTo(AllocSortKey(a)));

                foreach (var ev in unassigned)
                {
                    int eid = ev.Id;
                    if (evAssignedCh.ContainsKey(eid))
                        continue;
                    int rk = rankOf[eid];

                    int[] freeChPool = (numSids >= 2 || allowCh2) ? allChTuple : [0, 1];
                    int freeChCnt = freeChPool.Count(cf => !chBusy[cf]);
                    int remUnassigned = unassigned.Count(uE => !evAssignedCh.ContainsKey(uE.Id));
                    bool canPlayTruePoly = (numSids >= 2 || allowCh2) &&
                                           distinct.Count <= numCh &&
                                           remUnassigned <= freeChCnt &&
                                           !ev.Extra.ContainsKey("roll_step_frames");

                    if (cSpec is { } cs && !chordAssigned && !canPlayTruePoly && cs.AbsIds.Contains(eid))
                    {
                        int? arpInst = null;
                        if (autotune)
                        {
                            int secIdC = GetSecId(r);
                            var (baseTunedC, _) = ResolveInstForEv(ev, 1, secIdC, fluteCount, isSectionTutti);
                            arpInst = GetAutotunedChordInst(baseTunedC, cs.Ivs, cs.StepF);
                        }
                        if (arpInst is null)
                        {
                            string k1 = SidTables.MakeChordKey(cs.Ivs, cs.Fam, cs.StepF);
                            string k2 = SidTables.MakeChordKey(cs.Ivs, cs.Fam);
                            string k3 = cs.Ivs.Length >= 2 ? SidTables.MakeChordKey(cs.Ivs[..2], cs.Fam, cs.StepF) : k1;
                            string k4 = cs.Ivs.Length >= 2 ? SidTables.MakeChordKey(cs.Ivs[..2], cs.Fam) : k2;
                            string k5 = SidTables.MakeChordKey(cs.Ivs);
                            if (chordInstMap.TryGetValue(k1, out int ci) ||
                                chordInstMap.TryGetValue(k2, out ci) ||
                                chordInstMap.TryGetValue(k3, out ci) ||
                                chordInstMap.TryGetValue(k4, out ci) ||
                                chordInstMap.TryGetValue(k5, out ci))
                            {
                                arpInst = ci;
                            }
                        }
                        bool canUseCh1 = !chBusy[1] || (curEvId[1] is not null && curR0[1] < r);
                        if (arpInst is { } aInst && (cs.CR1 - r) >= 2 && canUseCh1)
                        {
                            int gtN = MidiParser.MidiPitchToGt(cs.BaseP, instMaxWtRel.GetValueOrDefault(aInst, 0));
                            chRows[1][r].Note = (byte)gtN;
                            chRows[1][r].Inst = (byte)aInst;
                            var insDefC = instruments[aInst - 1];
                            int minSC = Math.Min(4, insDefC.BaseS);
                            int scaledSc = Math.Max(minSC, Math.Min(insDefC.BaseS, (int)(insDefC.BaseS * cs.CDyn + 0.5)));
                            if (scaledSc < insDefC.BaseS)
                            {
                                chRows[1][r].Cmd = 0x06;
                                chRows[1][r].Data = (byte)((scaledSc << 4) | insDefC.BaseR);
                            }
                            ev.OrigInst = aInst;
                            ev.OrigSr = scaledSc < insDefC.BaseS ? (byte)((scaledSc << 4) | insDefC.BaseR) : (byte)0;
                            curEvId[1] = eid;
                            curEvObj[1] = ev;
                            curEnd[1] = cs.CR1;
                            curR0[1] = r;
                            curGtNote[1] = gtN;
                            curSoundingInst[1] = aInst;
                            curSlurRows[1] = 0;
                            curSlurNotes[1] = 0;
                            echoStepCnt[1] = 0;
                            lastPlayedEv[1] = ev;
                            chBusy[1] = true;
                            silentRows[1] = 0;
                            foreach (int midId in cs.AbsIds)
                                evAssignedCh[midId] = 1;
                            chordAssigned = true;
                            continue;
                        }
                    }

                    int? prefCh = ev.PrefCh;
                    bool isTrueBass = eid == distinct[^1].Id;
                    List<int> primaryPref;
                    List<int> spillPref;

                    if (ev.LockCh is not null && prefCh is { } lockedPc && lockedPc >= 0 && lockedPc < numCh)
                    {
                        primaryPref = [lockedPc];
                        spillPref = [];
                    }
                    else if (numSids >= 2)
                    {
                        int? affChip = null;
                        if (chipAffinityMap is not null &&
                            chipAffinityMap.TryGetValue((GetSecId(r), MakeProgKey(ev.Progs)), out int acVal))
                        {
                            affChip = acVal;
                        }
                        if (affChip is { } afc && afc >= 0 && afc < numSids)
                        {
                            int ownBase = afc * 3;
                            if (percReservedCh >= 0 && ownBase + 2 == percReservedCh)
                            {
                                var localOrder = (prefCh is 0 or 3 or 6 || (prefCh is null && rk == 0)) ? (0, 1) : (1, 0);
                                primaryPref = [ownBase + localOrder.Item1];
                                spillPref = [ownBase + localOrder.Item2];
                            }
                            else
                            {
                                (int L0, int L1, int L2) localOrder;
                                if (prefCh is 0 or 3 or 6 || (prefCh is null && rk == 0))
                                    localOrder = (0, 1, 2);
                                else if (prefCh is 2 or 5 or 8 || (isTrueBass && ev.Pitch <= 50))
                                    localOrder = (2, 1, 0);
                                else
                                    localOrder = (1, 0, 2);
                                primaryPref = [ownBase + localOrder.L0];
                                spillPref = [ownBase + localOrder.L1, ownBase + localOrder.L2];
                            }
                        }
                        else if (prefCh == 0) { primaryPref = [0]; spillPref = [3, 4, 1, 5, 2]; }
                        else if (prefCh == 1) { primaryPref = [1]; spillPref = [4, 3, 5, 0, 2]; }
                        else if (prefCh == 2) { primaryPref = [2]; spillPref = ev.Pitch >= 48 ? [5, 4, 1] : [5]; }
                        else if (prefCh == 3) { primaryPref = [3]; spillPref = [4, 0, 1, 5]; }
                        else if (prefCh == 4) { primaryPref = [4]; spillPref = [3, 5, 1, 2]; }
                        else if (prefCh == 5) { primaryPref = [5]; spillPref = [4, 2, 1]; }
                        else
                        {
                            if (rk == 0) { primaryPref = [0, 3, 1, 4]; spillPref = [5, 2]; }
                            else if (isTrueBass && (nNow >= 3 || ev.Pitch <= 50)) { primaryPref = [2, 5, 1, 4]; spillPref = [3]; }
                            else { primaryPref = [1, 4, 3, 5, 0, 2]; spillPref = []; }
                        }
                    }
                    else if (!allowCh2)
                    {
                        if (prefCh is 0 or 1) { primaryPref = [prefCh.Value]; spillPref = []; }
                        else if (rk == 0) { primaryPref = [0, 1]; spillPref = []; }
                        else { primaryPref = [1, 0]; spillPref = []; }
                    }
                    else
                    {
                        bool hasActiveBassOnRow = distinct.Any(e => e.PrefCh == 2);
                        bool isSustHarmony = (ev.R1 - ev.R0) >= 8;
                        if (prefCh == 0)
                        {
                            primaryPref = [0];
                            bool ch0HasPrimMel = chBusy[0] && curEvObj[0] is { } c0o && c0o.PrefCh == 0 && c0o.Prio > ev.Prio;
                            if (ch0HasPrimMel)
                                spillPref = (!hasActiveBassOnRow && isSustHarmony) ? [2] : [];
                            else
                                spillPref = (!hasActiveBassOnRow && isSustHarmony) ? [1, 2] : [1];
                        }
                        else if (prefCh == 1)
                        {
                            bool hasActiveMel0OnRow = distinct.Any(e => e.PrefCh == 0);
                            bool hasSimCh1Mate = distinct.Any(e => e.Id != eid && e.PrefCh == 1 && e.R0 == r);
                            bool noUpcomingMel0 = true;
                            int laLimit = Math.Min(totalRows, (ev.R1 - ev.R0) >= 16 ? Math.Max(r + 12, ev.R1) : ev.R1);
                            for (int kla = r; kla < laLimit; kla++)
                            {
                                if (rowActive[kla].Any(e => e.PrefCh == 0))
                                {
                                    noUpcomingMel0 = false;
                                    break;
                                }
                            }
                            if (rk == 0 && ((ev.R1 - ev.R0) >= 16 || hasSimCh1Mate) && noUpcomingMel0)
                                primaryPref = [0, 1];
                            else
                                primaryPref = [1];

                            spillPref = [];
                            if (chBusy[1] && curR0[1] == r && !hasActiveMel0OnRow)
                                spillPref.Add(0);
                            if (!hasActiveBassOnRow && ((isTrueBass && ev.Pitch < 52) || isSustHarmony || (chBusy[1] && curR0[1] == r)))
                                spillPref.Add(2);
                        }
                        else if (prefCh == 2)
                        {
                            primaryPref = [2];
                            spillPref = ev.Pitch >= 53 ? [1] : [];
                        }
                        else
                        {
                            if (rk == 0) { primaryPref = [0, 1]; spillPref = []; }
                            else if (isTrueBass && (nNow >= 3 || ev.Pitch <= 50)) { primaryPref = [2, 1]; spillPref = []; }
                            else { primaryPref = [1, 0, 2]; spillPref = []; }
                        }
                    }

                    bool IsPitchDoubledOnOther(int candCh)
                    {
                        foreach (var e in distinct)
                        {
                            if (e.Id == eid || e.Pitch != ev.Pitch)
                                continue;
                            if (evAssignedCh.TryGetValue(e.Id, out int? ocN) && ocN is { } oc && oc != candCh && curEvId[oc] == e.Id)
                            {
                                if (candCh == prefCh)
                                {
                                    if (curR0[oc] < r)
                                        continue;
                                    bool hasOtherHarmony = unassigned.Any(u => u.R0 == r && u.PrefCh == prefCh && u.Pitch != ev.Pitch);
                                    if (!hasOtherHarmony && e.PrefCh != prefCh && !e.Progs.SetEquals(ev.Progs))
                                        continue;
                                }
                                return true;
                            }
                        }
                        return false;
                    }

                    int? targetCh = null;

                    // Step 1: Primary preferred channel(s)
                    foreach (int c in primaryPref)
                    {
                        if (!chBusy[c] && !IsPitchDoubledOnOther(c))
                        {
                            targetCh = c;
                            break;
                        }
                    }

                    // Step 2: Self-Channel Pre-Emption
                    if (targetCh is null && ev.R0 == r)
                    {
                        List<int> stealCandidates;
                        if (numSids >= 2 && primaryPref.Count > 0)
                            stealCandidates = [.. primaryPref];
                        else if (prefCh is 0 or 3 or 6)
                            stealCandidates = [prefCh.Value];
                        else if (prefCh is 1 or 4 or 7)
                            stealCandidates = [prefCh.Value];
                        else if (prefCh is 2 or 5 or 8)
                        {
                            int pc2 = prefCh.Value;
                            stealCandidates = ((numSids >= 2 || allowCh2) &&
                                               (isTrueBass || (curEvObj[pc2] is not null && ev.Prio >= curEvObj[pc2]!.Prio)))
                                ? [pc2]
                                : [];
                        }
                        else
                        {
                            stealCandidates = rk == 0 ? [0] : primaryPref.Where(c => c != 0).ToList();
                        }

                        foreach (int c in stealCandidates)
                        {
                            var curObj = curEvObj[c];
                            bool sameTrkBass = c == 2 && curObj is not null && ev.Trk == curObj.Trk;
                            int minHold = (c == 2 && prefCh == 2 && !sameTrkBass && curObj is not null && curObj.Prio > 2) ? 2 : 1;
                            if (curEvId[c] is not null && (r - curR0[c]) >= minHold)
                            {
                                if (curObj is not null)
                                {
                                    int curRk = rankOf.GetValueOrDefault(curObj.Id, 1);
                                    double curProm = ComputeEventProminence(curObj, r, curRk, nNow);
                                    double newProm = ComputeEventProminence(ev, r, rk, nNow);
                                    if (c == 0 && ev.Trk != curObj.Trk && ev.Prio < curObj.Prio)
                                        continue;
                                    if (c == 1 && ev.Trk != curObj.Trk && (ev.Prio < curObj.Prio || newProm + 1.5 < curProm))
                                        continue;
                                    if (c == 2 && barPrimaryBassTrk.TryGetValue(PyMath.FloorDiv(r, barRows), out int pbTrk2) &&
                                        curObj.Trk == pbTrk2 && ev.Trk != curObj.Trk)
                                        continue;
                                }
                                if (!IsPitchDoubledOnOther(c))
                                {
                                    targetCh = c;
                                    break;
                                }
                            }
                        }
                    }

                    bool FilterRoutingOk(int? srcCN, int dstC)
                    {
                        if (!autotune || srcCN is not { } srcC || srcC < 0 || srcC >= numCh || srcC == dstC)
                            return true;
                        if (DualSid.SidChipOf(srcC) != DualSid.SidChipOf(dstC))
                            return true;
                        int chipI = DualSid.SidChipOf(srcC);
                        var smDict = secMaskByChipId.TryGetValue(chipI, out var cd) ? cd : secMaskById;
                        int sm = smDict.GetValueOrDefault(GetSecId(r), 0x07);
                        if ((sm & (1 << DualSid.LocalVoiceOf(srcC))) != 0 && (sm & (1 << DualSid.LocalVoiceOf(dstC))) == 0)
                            return false;
                        return true;
                    }

                    // Step 3: Virtual Voice Spillover
                    if (targetCh is null && ev.R0 == r && spillPref.Count > 0)
                    {
                        foreach (int c in spillPref)
                        {
                            if (!chBusy[c] && !IsPitchDoubledOnOther(c) && FilterRoutingOk(prefCh, c))
                            {
                                if (prefCh != c && unassigned.Any(u => u.R0 == r && u.PrefCh == c && !evAssignedCh.ContainsKey(u.Id)))
                                    continue;
                                if (c == 1 && chBusy[2] && curEvObj[2] is not null && ev.Pitch < curEvObj[2]!.Pitch)
                                    continue;
                                if (c == 2 && chBusy[1] && curEvObj[1] is not null && ev.Pitch > curEvObj[1]!.Pitch)
                                    continue;
                                targetCh = c;
                                break;
                            }
                        }
                    }

                    // Step 3a: Chip-Local Pre-Emption on spill_pref
                    if (targetCh is null && ev.R0 == r && numSids >= 2 && spillPref.Count > 0)
                    {
                        int? bestSpillSteal = null;
                        int bestSpillAge = -1;
                        foreach (int c in spillPref)
                        {
                            if (curEvId[c] is null || curR0[c] >= r)
                                continue;
                            if (IsPitchDoubledOnOther(c) || !FilterRoutingOk(prefCh, c))
                                continue;
                            var curObj = curEvObj[c];
                            if (curObj is not null)
                            {
                                if (ev.Trk != curObj.Trk && ev.Prio < curObj.Prio)
                                    continue;
                                if (c == 2 && barPrimaryBassTrk.TryGetValue(PyMath.FloorDiv(r, barRows), out int pbTrk3) &&
                                    curObj.Trk == pbTrk3 && ev.Trk != curObj.Trk)
                                    continue;
                            }
                            int ageC = r - curR0[c];
                            if (ageC > bestSpillAge)
                            {
                                bestSpillAge = ageC;
                                bestSpillSteal = c;
                            }
                        }
                        if (bestSpillSteal is not null)
                            targetCh = bestSpillSteal;
                    }

                    bool ChIsFreeAcross(int candC, int spanEnd)
                    {
                        if (chBusy[candC] || IsPitchDoubledOnOther(candC))
                            return false;
                        if (effVoiceAlloc == "poly" && chReleaseEnd[candC] > r)
                            return false;
                        int endChk = Math.Min(totalRows, spanEnd);
                        for (int kla = r; kla < endChk; kla++)
                        {
                            foreach (var uLa in rowActive[kla])
                            {
                                if (!ReferenceEquals(uLa, ev) && uLa.R0 == kla)
                                {
                                    int? uPc = uLa.PrefCh;
                                    if (uPc == candC || (uLa.LockCh is not null && uPc == candC) || (candC == 2 && uLa.Pitch < 52))
                                        return false;
                                }
                            }
                        }
                        return true;
                    }

                    // Step 3b: Opportunistic Channel Sharing
                    if (targetCh is null &&
                        ev.R0 == r &&
                        ev.LockCh is null &&
                        (ev.R1 - r) >= 2 &&
                        !GmPrograms.AllPercProgs.Contains(ev.Prog) &&
                        !ev.IsChord &&
                        !isTrueBass &&
                        prefCh != 2)
                    {
                        int[] candShare;
                        if (numSids >= 2 && chipAffinityMap is not null &&
                            chipAffinityMap.TryGetValue((GetSecId(r), MakeProgKey(ev.Progs)), out int affSh) &&
                            affSh >= 0 && affSh < numSids)
                        {
                            var (sc0, sc1, sc2) = DualSid.ChipChannels(affSh);
                            candShare = [sc0, sc1, sc2];
                        }
                        else if (numSids >= 3)
                            candShare = [6, 7, 8, 4, 3, 5, 1, 2, 0];
                        else if (numSids >= 2)
                            candShare = [4, 3, 5, 1, 2, 0];
                        else if (effVoiceAlloc == "poly")
                            candShare = [1, 2, 0];
                        else
                            candShare = [1, 0];

                        foreach (int altC in candShare)
                        {
                            if (altC == percReservedCh)
                                continue;
                            if (FilterRoutingOk(prefCh, altC) && ChIsFreeAcross(altC, ev.R1))
                            {
                                targetCh = altC;
                                break;
                            }
                        }
                    }

                    // Step 4: Dynamic Polyphonic Release-Tail Spillover
                    int? spilledFromCh = null;
                    if (effVoiceAlloc == "poly" &&
                        targetCh is { } tCh4 &&
                        (numSids >= 2 ? (tCh4 is 0 or 1 or 3 or 4) : (tCh4 is 0 or 1)) &&
                        ev.R0 == r &&
                        (ev.R1 - r) >= 2 &&
                        ev.LockCh is null &&
                        chReleaseEnd[tCh4] > r)
                    {
                        var prevRc = prevEndedObj[tCh4];
                        int prevInsRc = curSoundingInst[tCh4] > 0 ? curSoundingInst[tCh4]
                            : (r > 0 && chActiveEv[tCh4][r - 1] is not null ? chInstAt[tCh4][r - 1] : 0);
                        var prevInsObj = (prevInsRc >= 1 && prevInsRc <= instruments.Count) ? instruments[prevInsRc - 1] : null;
                        bool isSlowNohrLegato = prevInsObj is not null &&
                                                (prevInsObj.GateTimer & 0xC0) != 0 &&
                                                ((prevInsObj.Ad >> 4) & 0x0F) >= 8;
                        bool mayBeLegato = isSlowNohrLegato ||
                                           (prevRc is not null &&
                                            (prevEndedEnd[tCh4] == r || prevRc.R1 == r) &&
                                            PyMath.Mod(r, barRows) != 0 &&
                                            Math.Abs(ev.Dyn - prevRc.Dyn) < 0.20 &&
                                            Math.Abs(ev.Pitch - prevRc.Pitch) <= 16 &&
                                            r > 0 &&
                                            chRows[tCh4][r - 1].Note != 0xBE &&
                                            prevInsObj is not null &&
                                            prevInsObj.BaseS >= 8);
                        if (!mayBeLegato)
                        {
                            int tgtChip = DualSid.SidChipOf(tCh4);
                            var smDict = secMaskByChipId.TryGetValue(tgtChip, out var cd) ? cd : secMaskById;
                            int secMask = smDict.GetValueOrDefault(GetSecId(r), 0x07);
                            int tgtFbit = (secMask >> DualSid.LocalVoiceOf(tCh4)) & 1;
                            bool isRmBellEv = GmPrograms.RingModBellProgs.Contains(ev.Prog);
                            int[] altPool = isRmBellEv
                                ? [DualSid.RingmodModulatorOf(tCh4), DualSid.RingmodOtherVoiceOf(tCh4)]
                                : (DualSid.LocalVoiceOf(tCh4) == 0 ? [tgtChip * 3 + 1, tgtChip * 3 + 2] : [tgtChip * 3 + 2, tgtChip * 3]);

                            foreach (int altC in altPool)
                            {
                                if (((secMask >> DualSid.LocalVoiceOf(altC)) & 1) == tgtFbit && ChIsFreeAcross(altC, ev.R1))
                                {
                                    spilledFromCh = tCh4;
                                    targetCh = altC;
                                    polySpillCount++;
                                    break;
                                }
                            }
                        }
                    }

                    // Step 4b: Hardware RingMod Topology Alignment for Exposed Bells in Poly Mode
                    if (effVoiceAlloc == "poly" &&
                        targetCh is { } tCh4b &&
                        ev.R0 == r &&
                        ev.LockCh is null &&
                        GmPrograms.RingModBellProgs.Contains(ev.Prog))
                    {
                        int curModV = DualSid.RingmodModulatorOf(tCh4b);
                        if (chBusy[curModV] || chReleaseEnd[curModV] > r)
                        {
                            int tgtChipRm = DualSid.SidChipOf(tCh4b);
                            var smDictRm = secMaskByChipId.TryGetValue(tgtChipRm, out var cd) ? cd : secMaskById;
                            int secMaskRm = smDictRm.GetValueOrDefault(GetSecId(r), 0x07);
                            int tgtFbitRm = (secMaskRm >> DualSid.LocalVoiceOf(tCh4b)) & 1;
                            foreach (int altC in new[] { DualSid.RingmodOtherVoiceOf(tCh4b), DualSid.RingmodModulatorOf(tCh4b) })
                            {
                                int altModV = DualSid.RingmodModulatorOf(altC);
                                if (((secMaskRm >> DualSid.LocalVoiceOf(altC)) & 1) == tgtFbitRm &&
                                    ChIsFreeAcross(altC, ev.R1) &&
                                    !chBusy[altModV] &&
                                    chReleaseEnd[altModV] <= r)
                                {
                                    spilledFromCh ??= tCh4b;
                                    targetCh = altC;
                                    break;
                                }
                            }
                        }
                    }

                    if (targetCh is { } tCh)
                    {
                        ClearReleaseTail(tCh, r);
                        int secIdR = GetSecId(r);
                        int roleChInst = spilledFromCh is { } sfCh
                            ? (prefCh is { } pcV && pcV >= 0 && pcV < numCh ? pcV : sfCh)
                            : tCh;
                        var (inst, tunedInst) = ResolveInstForEv(ev, roleChInst, secIdR, fluteCount, isSectionTutti);
                        bool isLeadVoice = numSids == 1 ? tCh == 0 : ev.PrefCh == 0;
                        bool isBassVoice = numSids == 1 ? tCh == 2 : ev.PrefCh == 2;

                        if (isBassVoice && !GmPrograms.PercussionTransientInsts.Contains(inst))
                        {
                            if (ev.Pitch >= 53 && inst is (35 or 38 or 71) && !instruments[inst - 1].IsAutotunedMelodic)
                            {
                                int fbInst = ev.Progs.Any(p => GmPrograms.Violins.Contains(p) || GmPrograms.Gambas.Contains(p) || GmPrograms.Cellos.Contains(p)) ? 8 : 9;
                                if (!instruments[fbInst - 1].IsAutotunedMelodic)
                                    inst = fbInst;
                            }
                            else if (tunedInst is null)
                            {
                                var bKey = (ev.Trk, isSectionTutti, secIdR, Math.Max(1, ev.R1 - ev.R0) <= 3);
                                if (lockedBassInst.TryGetValue(bKey, out int lockedB))
                                    inst = lockedB;
                                else
                                    lockedBassInst[bKey] = inst;
                            }
                        }

                        var prevLp = lastPlayedEv[tCh];
                        bool isHarpEcho = false;
                        if (inst == 7 &&
                            !instruments[inst - 1].IsAutotunedMelodic &&
                            instruments.Count >= 39 &&
                            !instruments[38].IsAutotunedMelodic &&
                            prevLp is not null &&
                            prevLp.Pitch == ev.Pitch &&
                            (r - prevLp.R0) <= 6 &&
                            (ev.Dyn < prevLp.Dyn - 0.02 || (echoStepCnt[tCh] >= 1 && ev.Dyn <= prevLp.Dyn + 0.02)))
                        {
                            echoStepCnt[tCh]++;
                            isHarpEcho = true;
                            inst = 39;
                        }
                        else
                        {
                            echoStepCnt[tCh] = 0;
                        }
                        lastPlayedEv[tCh] = ev;

                        int gtN = MidiParser.MidiPitchToGt(ev.Pitch, instMaxWtRel.GetValueOrDefault(inst, 0));
                        chRows[tCh][r].Note = (byte)gtN;
                        chRows[tCh][r].Inst = (byte)inst;
                        usedInstSet.Add(inst);
                        if (isLeadVoice && inst > 0 && inst <= instruments.Count && !instruments[inst - 1].IsChord && !GmPrograms.PercussionTransientInsts.Contains(inst))
                        {
                            lastLeadInstCh0 = inst;
                            lastLeadPitchCh0 = ev.Pitch;
                            lastLeadRCh0 = Math.Max(lastLeadRCh0, ev.R1);
                        }

                        var insDef = instruments[inst - 1];
                        int scaledS = (int)(insDef.BaseS * ev.Dyn + 0.5);
                        double curLufs = MidiParser.GetInstLufs(inst, ev.Pitch, profileDict: songLufsProfile);
                        int targetChip = DualSid.SidChipOf(tCh);

                        var activeVoicesLufs = new List<double>
                        {
                            MidiParser.GetInstLufs(inst, ev.Pitch, forDucking: true, profileDict: songLufsProfile)
                        };
                        int chipActiveCnt = 1;
                        double? ch0Lufs = isLeadVoice ? activeVoicesLufs[0] : null;

                        foreach (int c in allChTuple)
                        {
                            if (c == tCh)
                                continue;
                            if (curEvObj[c] is { } curC && curEnd[c] > r)
                            {
                                if (DualSid.SidChipOf(c) == targetChip)
                                    chipActiveCnt++;
                                int cInst = curSoundingInst[c];
                                if (cInst == 0 && curR0[c] >= 0 && curR0[c] < chRows[c].Length)
                                    cInst = chRows[c][curR0[c]].Inst;
                                if (cInst > 0 && cInst <= instruments.Count && !instruments[cInst - 1].IsChord)
                                {
                                    double vLufs = MidiParser.GetInstLufs(cInst, curC.Pitch, forDucking: true, profileDict: songLufsProfile);
                                    int cBaseS = instruments[cInst - 1].BaseS;
                                    byte cOrigSr = curC.OrigSr ?? 0;
                                    if (cBaseS > 0 && cOrigSr != 0)
                                    {
                                        int cActS = (cOrigSr >> 4) & 0x0F;
                                        if (cActS > 0 && cActS < cBaseS)
                                            vLufs += 20.0 * Math.Log10(cActS / (double)cBaseS);
                                    }
                                    activeVoicesLufs.Add(vLufs);
                                    bool cIsLead = numSids == 1 ? c == 0 : curC.PrefCh == 0;
                                    if (cIsLead)
                                    {
                                        ch0Lufs = vLufs;
                                        lastLeadInstCh0 = cInst;
                                        lastLeadPitchCh0 = curC.Pitch;
                                        lastLeadRCh0 = Math.Max(lastLeadRCh0, curEnd[c]);
                                    }
                                }
                            }
                            else
                            {
                                foreach (var dEv in distinct)
                                {
                                    if (dEv.Id == eid || dEv.R0 != r)
                                        continue;
                                    if (!evAssignedCh.ContainsKey(dEv.Id) && dEv.PrefCh == c)
                                    {
                                        if (DualSid.SidChipOf(c) == targetChip)
                                            chipActiveCnt++;
                                        var (pInst, _) = ResolveInstForEv(dEv, c, secIdR, fluteCount, isSectionTutti);
                                        if (pInst > 0 && pInst <= instruments.Count && !instruments[pInst - 1].IsChord)
                                        {
                                            double vLufs = MidiParser.GetInstLufs(pInst, dEv.Pitch, forDucking: true, profileDict: songLufsProfile);
                                            int pBaseS = instruments[pInst - 1].BaseS;
                                            if (pBaseS > 0 && dEv.Dyn < 0.99)
                                            {
                                                int pActS = Math.Max(1, (int)(pBaseS * dEv.Dyn + 0.5));
                                                if (pActS < pBaseS)
                                                    vLufs += 20.0 * Math.Log10(pActS / (double)pBaseS);
                                            }
                                            activeVoicesLufs.Add(vLufs);
                                            bool dIsLead = numSids == 1 ? c == 0 : dEv.PrefCh == 0;
                                            if (dIsLead)
                                                ch0Lufs = vLufs;
                                        }
                                        break;
                                    }
                                }
                            }
                        }

                        if (ch0Lufs is null)
                        {
                            if (lastLeadInstCh0 > 0 && (r - lastLeadRCh0) <= 24)
                            {
                                ch0Lufs = MidiParser.GetInstLufs(lastLeadInstCh0, lastLeadPitchCh0, forDucking: true, profileDict: songLufsProfile);
                            }
                            else
                            {
                                int laEnd2 = Math.Min(totalRows, r + 16);
                                for (int kla = r + 1; kla < laEnd2; kla++)
                                {
                                    var laActs = rowActive[kla];
                                    if (laActs.Count > 0)
                                    {
                                        var laLead = laActs.FirstOrDefault(e => e.PrefCh == 0) ?? laActs[0];
                                        int laFl = laActs.Count(e => e.Progs.Overlaps(GmPrograms.Flutes));
                                        var (laInst, _) = ResolveInstForEv(laLead, 0, GetSecId(kla), laFl, barTuttiMap.GetValueOrDefault(PyMath.FloorDiv(kla, barRows), false));
                                        if (laInst > 0 && laInst <= instruments.Count && !instruments[laInst - 1].IsChord)
                                            ch0Lufs = MidiParser.GetInstLufs(laInst, laLead.Pitch, forDucking: true, profileDict: songLufsProfile);
                                        break;
                                    }
                                }
                            }
                        }

                        double minVoiceLufs = activeVoicesLufs.Count > 0 ? activeVoicesLufs.Min() : curLufs;
                        double softThresh = isBassVoice ? -26.0 : -28.0;

                        if (curLufs <= softThresh && ev.Dyn >= 0.45 && !GmPrograms.UnpitchedPercInsts.Contains(inst))
                        {
                            scaledS = Math.Max(insDef.BaseS - 1, scaledS);
                        }
                        else if (isLeadVoice)
                        {
                            double maxAccDyn = ev.Vel >= 60
                                ? distinct.Where(e => e.Id != eid).Select(e => e.Dyn).DefaultIfEmpty(0.0).Max()
                                : ev.Dyn;
                            var accLufsList = activeVoicesLufs.Skip(1).ToList();
                            double maxAccLufs = accLufsList.Count > 0 ? accLufsList.Max() : curLufs;
                            bool isPadOverDelicateSolo = minVoiceLufs < -30.0 &&
                                                         curLufs > minVoiceLufs + 3.5 &&
                                                         ((ev.R1 - ev.R0) >= 8 || ev.PrefCh != 0);
                            double curActLufs = curLufs;
                            if (insDef.BaseS > 0 && scaledS > 0 && scaledS < insDef.BaseS)
                                curActLufs += 20.0 * Math.Log10(scaledS / (double)insDef.BaseS);
                            bool isLoudLeadOverSoftAcc = accLufsList.Count > 0 &&
                                                         insDef.BaseS >= 11 &&
                                                         curActLufs > maxAccLufs + 4.5;
                            if (isPadOverDelicateSolo)
                            {
                                int duckAmount = (int)(Math.Min(3.0, Math.Max(0.0, (curLufs - minVoiceLufs) / 3.0) * ev.Dyn) + 0.5);
                                scaledS = Math.Max(Math.Min(8, scaledS), scaledS - duckAmount);
                            }
                            else if (isLoudLeadOverSoftAcc)
                            {
                                double excessDb = curActLufs - (maxAccLufs + 3.5);
                                int targetS = PyMath.RoundToInt(scaledS * Math.Pow(10.0, -excessDb / 20.0));
                                scaledS = Math.Max(Math.Min(8, scaledS), Math.Min(scaledS - 1, targetS));
                            }
                            else if (!insDef.IsAutotunedMelodic)
                            {
                                if (ev.Dyn >= 0.65 || maxAccDyn >= 0.70)
                                    scaledS = Math.Max(insDef.BaseS - 1, scaledS);
                                else
                                {
                                    double leadDyn = Math.Min(1.0, Math.Max(ev.Dyn, maxAccDyn) * 1.15);
                                    scaledS = Math.Max(scaledS, (int)(insDef.BaseS * leadDyn + 0.5));
                                }
                            }
                        }
                        else
                        {
                            bool isTuttiBass = isBassVoice && inst is (35 or 38 or 71) && isSectionTutti;
                            if (!isBassVoice && minVoiceLufs < -30.0 && curLufs > minVoiceLufs + 2.5)
                            {
                                int duckAmount = (int)(Math.Min(4.0, Math.Max(0.0, (curLufs - minVoiceLufs) / 2.5) * ev.Dyn) + 0.5);
                                scaledS = Math.Max(Math.Min(6, scaledS), scaledS - duckAmount);
                            }
                            else if (!isTuttiBass && ch0Lufs is { } c0L && curLufs > c0L + 1.2)
                            {
                                int duckAmount = (int)(Math.Min(3.0, Math.Max(0.0, (curLufs - c0L) / 2.5) * ev.Dyn) + 0.5);
                                scaledS = Math.Max(Math.Min(6, scaledS), scaledS - duckAmount);
                            }
                            if (isTuttiBass && minVoiceLufs >= -29.0)
                                scaledS = Math.Max(insDef.BaseS - 1, scaledS);
                        }

                        int minSFloor = (ev.Dyn < 0.35 && insDef.BaseS >= 2)
                            ? 1
                            : (insDef.BaseS >= 2 ? Math.Min(4, Math.Max(1, insDef.BaseS / 2)) : 0);
                        scaledS = Math.Max(minSFloor, Math.Min(insDef.BaseS, scaledS));

                        // Cantabile Legato Transition
                        var prevEvC = prevEndedObj[tCh];
                        int prevR0Ins = curSoundingInst[tCh] > 0 ? curSoundingInst[tCh]
                            : (r > 0 && chActiveEv[tCh][r - 1] is not null ? chInstAt[tCh][r - 1] : 0);
                        string insName = insDef.Name;
                        var prevInsDef = (prevR0Ins >= 1 && prevR0Ins <= instruments.Count) ? instruments[prevR0Ins - 1] : insDef;
                        string prevInsName = prevInsDef.Name;

                        string insLow = insName.ToLowerInvariant();
                        string prevInsLow = prevInsName.ToLowerInvariant();
                        bool isBowedOrWind = BowedOrWindKeywords.Any(k => insLow.Contains(k, StringComparison.Ordinal)) || cantabileSlurInsts.Contains(inst);
                        bool prevIsBowedOrWind = BowedOrWindKeywords.Any(k => prevInsLow.Contains(k, StringComparison.Ordinal)) || cantabileSlurInsts.Contains(prevR0Ins);
                        bool isSlurCapable = isBowedOrWind && prevIsBowedOrWind &&
                                             !GmPrograms.PercussionTransientInsts.Contains(inst) &&
                                             !isHarpEcho &&
                                             insDef.BaseS >= 8 &&
                                             prevInsDef.BaseS >= 8;

                        int prevDur = prevEvC is not null ? (prevEvC.R1 - prevEvC.R0) : 0;
                        bool isBarDownbeat = PyMath.Mod(r, barRows) == 0;
                        bool bowExhausted = prevDur >= 6 || curSlurRows[tCh] >= 8 || curSlurNotes[tCh] >= 4;
                        bool hasDynamicAccent = prevEvC is not null && Math.Abs(ev.Dyn - prevEvC.Dyn) >= 0.20;

                        bool canLegatoTransition = tCh is (0 or 1) &&
                                                   prevR0Ins > 0 &&
                                                   inst == prevR0Ins &&
                                                   isSlurCapable &&
                                                   prevEvC is not null &&
                                                   (prevEndedEnd[tCh] == r || prevEvC.R1 == r) &&
                                                   !isBarDownbeat &&
                                                   !bowExhausted &&
                                                   !hasDynamicAccent &&
                                                   Math.Abs(ev.Pitch - prevEvC.Pitch) <= 16 &&
                                                   r > 0 &&
                                                   chRows[tCh][r - 1].Note != 0xBE;

                        bool canPortamento = PortaCapableBaseInsts.Contains(inst) ||
                                             ((insDef.IsAutotunedMelodic || insDef.IsMelodicClone) &&
                                              !NonPortaKeywords.Any(k => insLow.Contains(k, StringComparison.Ordinal)) &&
                                              ((insDef.BaseProg is { } bp && PortaCapableProgs.Contains(bp)) ||
                                               ev.Progs.Any(p => PortaCapableProgs.Contains(p))));

                        bool hasMidiBend = ev.Pb != 0;
                        int dpSlur = prevEvC is not null ? Math.Abs(ev.Pitch - prevEvC.Pitch) : 99;
                        int dpSigned = prevEvC is not null ? (ev.Pitch - prevEvC.Pitch) : 0;
                        int curAttNib = (insDef.Ad >> 4) & 0x0F;
                        bool isCantabileStepSlur = canLegatoTransition &&
                                                   dpSlur is >= 1 and <= 4 &&
                                                   (ev.R1 - ev.R0) <= 12 &&
                                                   scaledS >= 10 &&
                                                   curAttNib <= 4;
                        bool isLyricalLeapUp = canLegatoTransition &&
                                               canPortamento &&
                                               isLeadVoice &&
                                               dpSigned is 5 or 7 &&
                                               (ev.R1 - ev.R0) >= 6;

                        if (canLegatoTransition && hasMidiBend)
                        {
                            curSlurRows[tCh] += ev.R1 - ev.R0;
                            curSlurNotes[tCh]++;
                            chRows[tCh][r].Inst = 0;
                            chRows[tCh][r].Cmd = 0x03;
                            chRows[tCh][r].Data = (byte)stPortaFast;
                            if (curSoundingInst[tCh] == 0) curSoundingInst[tCh] = inst;
                        }
                        else if (isLyricalLeapUp)
                        {
                            curSlurRows[tCh] += ev.R1 - ev.R0;
                            curSlurNotes[tCh]++;
                            chRows[tCh][r].Inst = 0;
                            chRows[tCh][r].Cmd = 0x03;
                            chRows[tCh][r].Data = (byte)stPortaExpr;
                            if (curSoundingInst[tCh] == 0) curSoundingInst[tCh] = inst;
                        }
                        else if (isCantabileStepSlur)
                        {
                            curSlurRows[tCh] += ev.R1 - ev.R0;
                            curSlurNotes[tCh]++;
                            chRows[tCh][r].Inst = 0;
                            chRows[tCh][r].Cmd = 0x03;
                            chRows[tCh][r].Data = 0x00;
                            if (curSoundingInst[tCh] == 0) curSoundingInst[tCh] = inst;
                        }
                        else
                        {
                            curSlurRows[tCh] = ev.R1 - ev.R0;
                            curSlurNotes[tCh] = 1;
                            curSoundingInst[tCh] = inst;
                            if (isHarpEcho)
                            {
                                byte[] echoSrTable = [0x79, 0x59, 0x49, 0x39];
                                chRows[tCh][r].Cmd = 0x06;
                                chRows[tCh][r].Data = echoSrTable[Math.Min(echoStepCnt[tCh] - 1, echoSrTable.Length - 1)];
                            }
                            else if (scaledS < insDef.BaseS)
                            {
                                chRows[tCh][r].Cmd = 0x06;
                                chRows[tCh][r].Data = (byte)((scaledS << 4) | insDef.BaseR);
                            }

                            bool isSustAdInst = insDef.BaseS >= 4 &&
                                                !insDef.IsChord &&
                                                !GmPrograms.PercussionTransientInsts.Contains(inst) &&
                                                !isHarpEcho;
                            if (isSustAdInst && ev.Dyn < 0.48)
                            {
                                int baseA = (insDef.Ad >> 4) & 0x0F;
                                int baseD = insDef.Ad & 0x0F;
                                double evDurS = Math.Max(1, ev.R1 - ev.R0) * secPerRow;
                                int softA = baseA;
                                if (baseA >= 3 && insDef.BaseS >= 8)
                                {
                                    softA = Math.Min(11, baseA + 1);
                                    while (softA > baseA && SidAttS[softA] > 0.30 * evDurS)
                                        softA--;
                                }
                                int softD = baseD;
                                if (baseA <= 3 && baseD >= 7 && evDurS <= 0.45 && ev.Dyn < 0.42)
                                {
                                    int dDrop = ev.Dyn < 0.16 ? 4 : (ev.Dyn < 0.26 ? 3 : (ev.Dyn < 0.34 ? 2 : 1));
                                    softD = Math.Max(4, baseD - dDrop);
                                }
                                if (softA > baseA || softD < baseD)
                                {
                                    byte softAd = (byte)((softA << 4) | softD);
                                    int maxCloneCap = maxRamBytes is not null ? 56 : 60;
                                    if (chRows[tCh][r].Cmd == 0x06 && usedInstSet.Count < maxCloneCap && srCloneCache.Count < 12)
                                    {
                                        byte srArg = chRows[tCh][r].Data;
                                        var ckSrAd = (inst, softAd, srArg);
                                        if (!srCloneCache.TryGetValue(ckSrAd, out int cid))
                                        {
                                            var cloneIns = insDef.Clone();
                                            cloneIns.Id = instruments.Count + 1;
                                            cloneIns.Ad = softAd;
                                            cloneIns.Sr = srArg;
                                            cloneIns.IsMelodicClone = true;
                                            instruments.Add(cloneIns);
                                            cid = cloneIns.Id;
                                            instMaxWtRel[cid] = instMaxWtRel.GetValueOrDefault(inst, 0);
                                            if (cantabileSlurInsts.Contains(inst))
                                                cantabileSlurInsts.Add(cid);
                                            srCloneCache[ckSrAd] = cid;
                                        }
                                        inst = cid;
                                        insDef = instruments[inst - 1];
                                        curSoundingInst[tCh] = inst;
                                        usedInstSet.Add(inst);
                                        chRows[tCh][r].Inst = (byte)inst;
                                        chRows[tCh][r].Cmd = 0;
                                        chRows[tCh][r].Data = 0;
                                        scaledS = insDef.BaseS;
                                    }
                                    else if (chRows[tCh][r].Cmd == 0)
                                    {
                                        chRows[tCh][r].Cmd = 0x05;
                                        chRows[tCh][r].Data = softAd;
                                    }
                                }
                            }
                        }

                        int prevHoldEnd = (curEvObj[tCh] is { } co && co.Pitch == ev.Pitch) ? curEnd[tCh] : 0;
                        int sameRoleUnisonEnd = distinct
                            .Where(e => e.PrefCh == tCh && e.Pitch == ev.Pitch)
                            .Select(e => e.R1)
                            .DefaultIfEmpty(ev.R1)
                            .Max();
                        ev.OrigInst = inst;
                        ev.OrigSr = scaledS < insDef.BaseS ? (byte)((scaledS << 4) | insDef.BaseR) : (byte)0;
                        curEvId[tCh] = eid;
                        curEvObj[tCh] = ev;
                        curEnd[tCh] = Math.Max(ev.R1, Math.Max(prevHoldEnd, sameRoleUnisonEnd));
                        curR0[tCh] = ev.R0;
                        curGtNote[tCh] = gtN;
                        evAssignedCh[eid] = tCh;
                        chBusy[tCh] = true;
                        silentRows[tCh] = 0;
                    }
                    else
                    {
                        evAssignedCh[eid] = null;
                        if (ev.R0 == r)
                            droppedAtRow[r].Add(ev);
                    }
                }
            }

            // Split-and-Resume: Restore Interrupted Sustaining Notes (Stage 1)
            for (int ch = 0; ch < numCh; ch++)
            {
                if (!chBusy[ch] && silentRows[ch] == 0 && prevEndedObj[ch] is { } prevEnded)
                {
                    var activeIdsNow = new HashSet<int>();
                    var activePitchesNow = new HashSet<int>();
                    for (int c = 0; c < numCh; c++)
                    {
                        if (chBusy[c] && curEvId[c] is { } cid)
                            activeIdsNow.Add(cid);
                        if (chBusy[c] && curEvObj[c] is { } co)
                            activePitchesNow.Add(co.Pitch);
                    }
                    int endedP = prevEnded.Pitch;
                    string endedFam = SidTables.GetInstrumentFamily(prevEnded.Progs);
                    int endedPrio = prevEnded.Prio;

                    var sustainCands = distinct.Where(e =>
                        e.PrefCh == ch &&
                        e.R0 < r && r < e.R1 &&
                        (e.R1 - r) >= 2 &&
                        !activeIdsNow.Contains(e.Id) &&
                        !activePitchesNow.Contains(e.Pitch) &&
                        (e.Pitch == endedP ||
                         (ch == 2 && (e.R1 - r) >= 2) ||
                         (SidTables.GetInstrumentFamily(e.Progs) == endedFam && e.Prio >= endedPrio && (e.R1 - r) >= 6))).ToList();

                    if (sustainCands.Count > 0)
                    {
                        int nActS = distinct.Count;
                        sustainCands.Sort((a, b) =>
                        {
                            var ka = (a.Pitch == endedP ? 1 : 0, evAssignedCh.GetValueOrDefault(a.Id) == ch ? 1 : 0, ComputeEventProminence(a, r, 0, nActS), a.R1 - r);
                            var kb = (b.Pitch == endedP ? 1 : 0, evAssignedCh.GetValueOrDefault(b.Id) == ch ? 1 : 0, ComputeEventProminence(b, r, 0, nActS), b.R1 - r);
                            return kb.CompareTo(ka);
                        });

                        var sEv = sustainCands[0];
                        int fluteCountS = distinct.Count(evX => evX.Progs.Overlaps(GmPrograms.Flutes));
                        bool isTuttiS = barTuttiMap.GetValueOrDefault(PyMath.FloorDiv(r, barRows), false);
                        int instS = sEv.OrigInst ?? 0;
                        if (instS == 0)
                        {
                            (instS, _) = ResolveInstForEv(sEv, ch, GetSecId(r), fluteCountS, isTuttiS);
                            sEv.OrigInst = instS;
                        }
                        int gtN = MidiParser.MidiPitchToGt(sEv.Pitch, instMaxWtRel.GetValueOrDefault(instS, 0));

                        int prevInsOnCh = curSoundingInst[ch] > 0 ? curSoundingInst[ch]
                            : (r > 0 && chActiveEv[ch][r - 1] is not null ? chInstAt[ch][r - 1] : 0);
                        var insDefS = instruments[instS - 1];
                        var prevInsDefS = (prevInsOnCh >= 1 && prevInsOnCh <= instruments.Count) ? instruments[prevInsOnCh - 1] : insDefS;
                        string sNameLow = insDefS.Name.ToLowerInvariant();
                        string pNameLow = prevInsDefS.Name.ToLowerInvariant();
                        bool isLegatoResume = ch != 2 &&
                                              prevInsOnCh > 0 &&
                                              instS == prevInsOnCh &&
                                              insDefS.BaseS >= 8 &&
                                              prevInsDefS.BaseS >= 8 &&
                                              (BowedOrWindKeywords.Any(k => sNameLow.Contains(k, StringComparison.Ordinal)) || cantabileSlurInsts.Contains(instS)) &&
                                              (BowedOrWindKeywords.Any(k => pNameLow.Contains(k, StringComparison.Ordinal)) || cantabileSlurInsts.Contains(prevInsOnCh)) &&
                                              endedP >= 0 &&
                                              Math.Abs(sEv.Pitch - endedP) <= 16 &&
                                              r > 0 &&
                                              chRows[ch][r - 1].Note != 0xBE;

                        bool needRetrigger = (sEv.Pitch != endedP) || (prevInsOnCh != instS);
                        if (isLegatoResume)
                        {
                            if (sEv.Pitch != endedP)
                            {
                                chRows[ch][r].Note = (byte)gtN;
                                chRows[ch][r].Inst = 0;
                                chRows[ch][r].Cmd = 0x03;
                                chRows[ch][r].Data = 0x00;
                                needRetrigger = true;
                            }
                            else
                            {
                                needRetrigger = false;
                            }
                        }
                        else if (needRetrigger)
                        {
                            chRows[ch][r].Note = (byte)gtN;
                            chRows[ch][r].Inst = (byte)instS;
                            int scaledSCont = (int)(insDefS.BaseS * sEv.Dyn + 0.5);
                            double curLufsS = MidiParser.GetInstLufs(instS, sEv.Pitch, profileDict: songLufsProfile);
                            bool isLeadS = numSids == 1 ? ch == 0 : sEv.PrefCh == 0;
                            bool isBassS = numSids == 1 ? ch == 2 : sEv.PrefCh == 2;
                            var otherLufsS = new List<double>();
                            double? ch0LufsS = null;
                            foreach (int oc in allChTuple)
                            {
                                if (oc == ch || curEvObj[oc] is null || curEnd[oc] <= r)
                                    continue;
                                int ocInst = curSoundingInst[oc] > 0 ? curSoundingInst[oc] : chRows[oc][curR0[oc]].Inst;
                                if (ocInst <= 0 || ocInst > instruments.Count || instruments[ocInst - 1].IsChord)
                                    continue;
                                double vLs = MidiParser.GetInstLufs(ocInst, curEvObj[oc]!.Pitch, forDucking: true, profileDict: songLufsProfile);
                                otherLufsS.Add(vLs);
                                bool ocIsLead = numSids == 1 ? oc == 0 : curEvObj[oc]!.PrefCh == 0;
                                if (ocIsLead)
                                    ch0LufsS = vLs;
                            }
                            double selfDuckLufs = MidiParser.GetInstLufs(instS, sEv.Pitch, forDucking: true, profileDict: songLufsProfile);
                            double minLufsS = otherLufsS.Count > 0 ? Math.Min(selfDuckLufs, otherLufsS.Min()) : selfDuckLufs;
                            double softThreshS = isBassS ? -26.0 : -28.0;

                            if (curLufsS <= softThreshS && sEv.Dyn >= 0.45 && !GmPrograms.UnpitchedPercInsts.Contains(instS))
                            {
                                scaledSCont = Math.Max(insDefS.BaseS - 1, scaledSCont);
                            }
                            else if (isLeadS)
                            {
                                double maxAccLufsS = otherLufsS.Count > 0 ? otherLufsS.Max() : curLufsS;
                                if (minLufsS < -30.0 && curLufsS > minLufsS + 3.5 && ((sEv.R1 - sEv.R0) >= 8 || sEv.PrefCh != 0))
                                {
                                    int duckS = (int)(Math.Min(3.0, Math.Max(0.0, (curLufsS - minLufsS) / 3.0) * sEv.Dyn) + 0.5);
                                    scaledSCont = Math.Max(Math.Min(8, scaledSCont), scaledSCont - duckS);
                                }
                                else if (otherLufsS.Count > 0 && insDefS.BaseS >= 11 && curLufsS > maxAccLufsS + 4.5)
                                {
                                    double excessS = curLufsS - (maxAccLufsS + 3.5);
                                    int duckS = (int)(Math.Min(5.0, Math.Max(1.0, excessS / 2.0)) + 0.5);
                                    scaledSCont = Math.Max(Math.Min(8, scaledSCont), scaledSCont - duckS);
                                }
                            }
                            else
                            {
                                bool isTbS = isBassS && instS is (35 or 38 or 71) && isTuttiS;
                                if (!isBassS && minLufsS < -30.0 && curLufsS > minLufsS + 2.5)
                                {
                                    int duckS = (int)(Math.Min(4.0, Math.Max(0.0, (curLufsS - minLufsS) / 2.5) * sEv.Dyn) + 0.5);
                                    scaledSCont = Math.Max(Math.Min(6, scaledSCont), scaledSCont - duckS);
                                }
                                else if (!isTbS && ch0LufsS is { } c0Ls && curLufsS > c0Ls + 1.2)
                                {
                                    int duckS = (int)(Math.Min(3.0, Math.Max(0.0, (curLufsS - c0Ls) / 2.5) * sEv.Dyn) + 0.5);
                                    scaledSCont = Math.Max(Math.Min(6, scaledSCont), scaledSCont - duckS);
                                }
                            }

                            int minSSr = insDefS.BaseS >= 2 ? Math.Min(4, Math.Max(1, insDefS.BaseS / 2)) : 0;
                            scaledSCont = Math.Max(minSSr, Math.Min(insDefS.BaseS, scaledSCont));
                            if (scaledSCont < insDefS.BaseS)
                            {
                                chRows[ch][r].Cmd = 0x06;
                                chRows[ch][r].Data = (byte)((scaledSCont << 4) | insDefS.BaseR);
                                sEv.OrigSr = chRows[ch][r].Data;
                            }
                            else
                            {
                                sEv.OrigSr = 0;
                            }
                            curSoundingInst[ch] = instS;
                        }

                        curEvId[ch] = sEv.Id;
                        curEvObj[ch] = sEv;
                        curEnd[ch] = sEv.R1;
                        if (needRetrigger)
                            curR0[ch] = r;
                        else if (evAssignedCh.TryGetValue(sEv.Id, out int? acS) && acS == ch)
                            curR0[ch] = sEv.R0;
                        else
                            curR0[ch] = r > 0 ? chR0At[ch][r - 1] : r;
                        curGtNote[ch] = gtN;
                        evAssignedCh[sEv.Id] = ch;
                        chBusy[ch] = true;
                        silentRows[ch] = 0;
                    }
                }

                if (!chBusy[ch])
                {
                    curEvId[ch] = null;
                    curEvObj[ch] = null;
                    curR0[ch] = 0;
                    curGtNote[ch] = 0;
                    curSoundingInst[ch] = 0;
                    curSlurRows[ch] = 0;
                    curSlurNotes[ch] = 0;
                    if (silentRows[ch] == 0)
                        chRows[ch][r].Note = 0xBE;
                    silentRows[ch]++;
                }
                else
                {
                    chActiveEv[ch][r] = curEvObj[ch];
                    chPitchAt[ch][r] = curGtNote[ch];
                    chR0At[ch][r] = curR0[ch];
                    chInstAt[ch][r] = curSoundingInst[ch];
                    if (chRows[ch][r].Note == 0xBD && chRows[ch][r].Cmd == 0 && curEvObj[ch] is { } evS)
                    {
                        int relR = r - curR0[ch];
                        int r0Ins = chInstAt[ch][r] != 0 ? chInstAt[ch][r] : chRows[ch][curR0[ch]].Inst;
                        bool canCc1Vib = numCh == 3 ? (ch is 0 or 1) : (evS.PrefCh != 2);
                        if (canCc1Vib && relR >= 2 && evS.Cc1 >= 32)
                        {
                            if (r0Ins >= 1 && r0Ins <= instruments.Count && instruments[r0Ins - 1].StPtr == 0)
                            {
                                chRows[ch][r].Cmd = 0x04;
                                chRows[ch][r].Data = (byte)stVibExpr;
                            }
                        }
                    }
                }
            }
        }

        // Ensemble Micro-Detune (1xx)
        double detuneRowTicks = Math.Max(1.0, secPerRow * GmPrograms.PalFps * msAlloc);
        var detunePairs = new List<(int Ca, int Cb)>();
        if (numCh == 3)
        {
            detunePairs.Add((0, 1));
        }
        else
        {
            for (int cb = 1; cb < numCh; cb++)
                for (int ca = 0; ca < cb; ca++)
                    detunePairs.Add((ca, cb));
        }

        for (int r = 0; r < totalRows - 2; r++)
        {
            var detunedAtR = new HashSet<int>();
            foreach (var (cA, cB) in detunePairs)
            {
                if (detunedAtR.Contains(cB))
                    continue;
                if (chRows[cB][r].Note is not (>= 0x60 and <= 0xBC))
                    continue;
                var ev1 = chActiveEv[cB][r];
                var ev0 = chActiveEv[cA][r];
                if (ev1 is null || ev0 is null)
                    continue;
                if (GetExtraBool(ev1, "is_drum") || GetExtraBool(ev0, "is_drum") || ev1.IsChord || GetExtraBool(ev1, "is_layer_secondary"))
                    continue;
                int ins1 = chInstAt[cB][r] != 0 ? chInstAt[cB][r] : chRows[cB][r].Inst;
                if (GmPrograms.PercussionTransientInsts.Contains(ins1) ||
                    (ins1 >= 1 && ins1 <= instruments.Count && (instruments[ins1 - 1].IsChord || instruments[ins1 - 1].IsAutotunedPerc)))
                    continue;
                if ((ev1.R1 - r) < 6 || (ev0.R1 - r) < 6)
                    continue;
                if (PyMath.Mod(ev0.Pitch - ev1.Pitch, 12) != 0)
                    continue;
                string fam0 = SidTables.GetInstrumentFamily(ev0.Progs);
                if (fam0 is not ("string" or "wind" or "organ" or "choir") || fam0 != SidTables.GetInstrumentFamily(ev1.Progs))
                    continue;

                double hzEv1 = 440.0 * Math.Pow(2.0, (ev1.Pitch - 69) / 12.0);
                double fWordEv1 = Math.Max(1.0, hzEv1 / 0.058725357);
                double bendCents = 1200.0 * Math.Log2((fWordEv1 + detuneRowTicks) / fWordEv1);
                if (bendCents > 5.0)
                    continue;

                if (ReferenceEquals(chActiveEv[cB][r + 1], ev1) &&
                    ReferenceEquals(chActiveEv[cB][r + 2], ev1) &&
                    chRows[cB][r + 1].Note == 0xBD && chRows[cB][r + 1].Cmd == 0 &&
                    chRows[cB][r + 2].Note == 0xBD && chRows[cB][r + 2].Cmd == 0)
                {
                    chRows[cB][r + 1].Cmd = 0x01;
                    chRows[cB][r + 1].Data = (byte)stDetune;
                    chRows[cB][r + 2].Cmd = 0x00;
                    chRows[cB][r + 2].Data = 0x00;
                    detunedAtR.Add(cB);
                }
            }
        }

        // High-Speed Octave-Bass Flipping & 2-Voice Harmonic Multiplexing (multispeed >= 2)
        if (msAlloc >= 2)
        {
            var octBassCache = new Dictionary<(int BaseInstId, string ExtraIvsKey), int>();
            var muxPadCache = new Dictionary<(int BaseInstId, string ExtraIvsKey), int>();

            int? CloneWtLoopInst(int baseInstId, int[] extraIvs, string tagSuffix, Dictionary<(int, string), int> cacheDict)
            {
                string ivsKey = string.Join(",", extraIvs);
                var ck = (baseInstId, ivsKey);
                if (cacheDict.TryGetValue(ck, out int cached))
                    return cached;
                if (usedInstSet.Count >= 61)
                    return null;

                var baseDef = instruments[baseInstId - 1];
                int idxW = baseDef.WtPtr;
                var baseRows = new List<(byte W, byte R)>();
                var visW = new HashSet<int>();
                while (idxW >= 1 && idxW <= tables.WtL.Count && visW.Add(idxW) && baseRows.Count < 16)
                {
                    byte lw = tables.WtL[idxW - 1];
                    byte rw = tables.WtR[idxW - 1];
                    if (lw == 0xFF)
                        break;
                    baseRows.Add((lw, rw));
                    idxW++;
                }
                if (baseRows.Count == 0 || baseRows[^1].W is not (>= 0x10 and < 0x80))
                    return null;

                byte wSust = baseRows[^1].W;
                int stepFrames = Math.Max(1, PyMath.RoundToInt(msAlloc));
                bool hasExistingDelays = baseRows.Any(x => x.W is >= 1 and <= 0x0F);
                var prefixRows = new List<(byte W, byte R)>();
                for (int i = 0; i < baseRows.Count - 1; i++)
                {
                    var (bw, br) = baseRows[i];
                    prefixRows.Add((bw, br));
                    if (!hasExistingDelays && !baseDef.IsWtScaled && bw is >= 0x10 and < 0xF0)
                    {
                        int remP = stepFrames - 1;
                        while (remP >= 2)
                        {
                            int dP = Math.Min(0x0F, remP - 1);
                            prefixRows.Add(((byte)dP, 0x80));
                            remP -= (dP + 1);
                        }
                        if (remP == 1)
                            prefixRows.Add((bw, 0x80));
                    }
                }

                var loopRows = new List<(byte W, byte R)>();
                foreach (byte ivStep in new byte[] { 0x00 }.Concat(extraIvs.Select(iv => (byte)(iv & 0xFF))))
                {
                    loopRows.Add((wSust, ivStep));
                    int remL = stepFrames - 1;
                    while (remL >= 2)
                    {
                        int dL = Math.Min(0x0F, remL - 1);
                        loopRows.Add(((byte)dL, 0x80));
                        remL -= (dL + 1);
                    }
                    if (remL == 1)
                        loopRows.Add((wSust, 0x80));
                }

                var newRows = prefixRows.Concat(loopRows).ToList();
                if (tables.WtL.Count + newRows.Count + 1 > 245)
                    return null;

                int startPtr = tables.WtL.Count + 1;
                foreach (var (lwN, rwN) in newRows)
                {
                    tables.WtL.Add(lwN);
                    tables.WtR.Add(rwN);
                }
                tables.WtL.Add(0xFF);
                tables.WtR.Add((byte)((startPtr + prefixRows.Count) & 0xFF));

                var cloneIns = baseDef.Clone();
                int cid = instruments.Count + 1;
                cloneIns.Id = cid;
                string bNm = string.IsNullOrEmpty(baseDef.Name) ? "Mux" : baseDef.Name;
                string cNm = (bNm.Length > 11 ? bNm[..11] : bNm) + tagSuffix;
                cloneIns.Name = cNm.Length > 15 ? cNm[..15] : cNm;
                cloneIns.WtPtr = startPtr;
                cloneIns.IsMelodicClone = true;
                cloneIns.IsWtScaled = true;
                instruments.Add(cloneIns);
                instMaxWtRel[cid] = Math.Max(instMaxWtRel.GetValueOrDefault(baseInstId, 0), extraIvs.Max());
                usedInstSet.Add(cid);
                cacheDict[ck] = cid;
                return cid;
            }

            // 3b-1: Octave-Bass Flipping
            var octBassSlots = new HashSet<(int Ch, int R)>();
            int[] bassChPool = effVoiceAlloc == "poly" ? [2, 1, 0] : [2];
            var bassTotalByGrp = new Dictionary<(int SecId, int Ch, string Fam), int>();
            var bassEligByGrp = new Dictionary<(int SecId, int Ch, string Fam), List<(int R, int Cb, QuantizedEvent EvB, int InsB)>>();
            var bassHitsByGrp = new Dictionary<(int SecId, int Ch, string Fam), int>();

            for (int r = 0; r < totalRows; r++)
            {
                int secIdR = GetSecId(r);
                foreach (int cB in bassChPool)
                {
                    if (chRows[cB][r].Note is not (>= 0x60 and <= 0xBC))
                        continue;
                    var evB = chActiveEv[cB][r];
                    if (evB is null || GetExtraBool(evB, "is_drum") || evB.Pitch > 57)
                        continue;
                    var grpB = (secIdR, cB, SidTables.GetInstrumentFamily(evB.Progs));
                    bassTotalByGrp[grpB] = bassTotalByGrp.GetValueOrDefault(grpB) + 1;
                    if (chRows[cB][r].Cmd == 0x03 || (evB.R1 - r) < 4)
                        continue;
                    int insB = chRows[cB][r].Inst;
                    if (insB < 1 || insB > instruments.Count)
                        continue;
                    var insBD = instruments[insB - 1];
                    if (insBD.IsChord || GmPrograms.PercussionTransientInsts.Contains(insB) || insBD.BaseS < 7)
                        continue;
                    bool nextLegatoDepB = false;
                    int endLeg = Math.Min(totalRows, evB.R1 + 2);
                    for (int rk = r + 1; rk < endLeg; rk++)
                    {
                        if (chRows[cB][rk].Note is >= 0x60 and <= 0xBC && chRows[cB][rk].Inst == 0)
                        {
                            nextLegatoDepB = true;
                            break;
                        }
                    }
                    if (nextLegatoDepB)
                        continue;

                    bool hasOctDrop = false;
                    for (int rk = Math.Max(0, r - 1); rk < Math.Min(totalRows, r + 2); rk++)
                    {
                        if (droppedAtRow[rk].Any(dEv => !GmPrograms.AllPercProgs.Contains(dEv.Prog) && dEv.Pitch == evB.Pitch + 12))
                        {
                            hasOctDrop = true;
                            break;
                        }
                    }
                    if (!bassEligByGrp.TryGetValue(grpB, out var bList))
                    {
                        bList = [];
                        bassEligByGrp[grpB] = bList;
                    }
                    bList.Add((r, cB, evB, insB));
                    if (hasOctDrop)
                        bassHitsByGrp[grpB] = bassHitsByGrp.GetValueOrDefault(grpB) + 1;
                }
            }

            var activeBassEntries = new List<(int R, int Cb, QuantizedEvent EvB, int InsB)>();
            var bassCloneFreq = new Dictionary<int, int>();
            foreach (var (grpB, entriesB) in bassEligByGrp)
            {
                int nHitsB = bassHitsByGrp.GetValueOrDefault(grpB);
                int nTotB = Math.Max(1, bassTotalByGrp.GetValueOrDefault(grpB, entriesB.Count));
                if (nHitsB >= 2 && (nHitsB / (double)nTotB) >= 0.40)
                {
                    foreach (var itemB in entriesB)
                    {
                        activeBassEntries.Add(itemB);
                        bassCloneFreq[itemB.InsB] = bassCloneFreq.GetValueOrDefault(itemB.InsB) + 1;
                    }
                }
            }
            foreach (var kv in bassCloneFreq.OrderByDescending(x => x.Value))
                CloneWtLoopInst(kv.Key, [0x0C], "+8v", octBassCache);
            foreach (var (r, cB, evB, insB) in activeBassEntries)
            {
                if (octBassCache.TryGetValue((insB, "12"), out int octId))
                {
                    chRows[cB][r].Inst = (byte)octId;
                    chRows[cB][r].Note = (byte)MidiParser.MidiPitchToGt(evB.Pitch, instMaxWtRel[octId]);
                    octBassSlots.Add((cB, r));
                }
            }

            // 3b-2: 2-Voice Harmonic Multiplexing
            int[] muxChPool = effVoiceAlloc == "poly" ? [1, 2, 0] : [1, 0];
            var muxTotalByGrp = new Dictionary<(int SecId, int Ch, string Fam), int>();
            var muxEligByGrp = new Dictionary<(int SecId, int Ch, string Fam), List<(int R, int Cm, QuantizedEvent EvM, int InsM, int[] DroppedIvs)>>();

            for (int r = 0; r < totalRows; r++)
            {
                int secIdR = GetSecId(r);
                foreach (int cM in muxChPool)
                {
                    if (octBassSlots.Contains((cM, r)))
                        continue;
                    if (chRows[cM][r].Note is not (>= 0x60 and <= 0xBC))
                        continue;
                    var evM = chActiveEv[cM][r];
                    if (evM is null || GetExtraBool(evM, "is_drum") || evM.IsChord)
                        continue;
                    var grpM = (secIdR, cM, SidTables.GetInstrumentFamily(evM.Progs));
                    muxTotalByGrp[grpM] = muxTotalByGrp.GetValueOrDefault(grpM) + 1;
                    if (chRows[cM][r].Cmd == 0x03 || evM.PrefCh == 0 || evM.Prio >= 11 || evM.Pitch < 52 || (evM.R1 - r) < 6)
                        continue;
                    int insM = chRows[cM][r].Inst;
                    if (insM < 1 || insM > instruments.Count)
                        continue;
                    var insMD = instruments[insM - 1];
                    if (insMD.IsChord || GmPrograms.PercussionTransientInsts.Contains(insM) || insMD.BaseS < 8)
                        continue;
                    bool nextLegatoDep = false;
                    int endLegM = Math.Min(totalRows, evM.R1 + 2);
                    for (int rk = r + 1; rk < endLegM; rk++)
                    {
                        if (chRows[cM][rk].Note is >= 0x60 and <= 0xBC && chRows[cM][rk].Inst == 0)
                        {
                            nextLegatoDep = true;
                            break;
                        }
                    }
                    if (nextLegatoDep)
                        continue;

                    var droppedIvsSet = new HashSet<int>();
                    for (int rk = Math.Max(0, r - 1); rk < Math.Min(totalRows, r + 2); rk++)
                    {
                        foreach (var dEv in droppedAtRow[rk])
                        {
                            if (!GmPrograms.AllPercProgs.Contains(dEv.Prog) && dEv.R1 >= r + 3)
                            {
                                int iv = dEv.Pitch - evM.Pitch;
                                if (iv is >= 3 and <= 12)
                                    droppedIvsSet.Add(iv);
                            }
                        }
                    }
                    int[] droppedIvs = droppedIvsSet.OrderBy(x => x).Take(2).ToArray();
                    if (!muxEligByGrp.TryGetValue(grpM, out var mList))
                    {
                        mList = [];
                        muxEligByGrp[grpM] = mList;
                    }
                    mList.Add((r, cM, evM, insM, droppedIvs));
                }
            }

            var activeMuxGroups = new List<(int GrpRows, List<(int R, int Cm, QuantizedEvent EvM, int InsM, int[] FinalIvs)> Entries)>();
            foreach (var (grpM, entriesM) in muxEligByGrp)
            {
                int nTotalM = muxTotalByGrp.GetValueOrDefault(grpM, entriesM.Count);
                int nEligM = entriesM.Count;
                int nHitsM = entriesM.Count(it => it.DroppedIvs.Length > 0);
                if (nEligM < 2 || (nEligM / (double)Math.Max(1, nTotalM)) < 0.50)
                    continue;
                bool hasConsecM = false;
                for (int i = 0; i < entriesM.Count - 1; i++)
                {
                    if (entriesM[i].DroppedIvs.Length > 0 && entriesM[i + 1].DroppedIvs.Length > 0)
                    {
                        hasConsecM = true;
                        break;
                    }
                }
                if (!((nHitsM >= 2 && (nHitsM / (double)Math.Max(1, nEligM)) >= 0.40) || hasConsecM))
                    continue;

                var grpIvCnt = new Dictionary<int, int>();
                foreach (var it in entriesM)
                    foreach (int iv in it.DroppedIvs)
                        grpIvCnt[iv] = grpIvCnt.GetValueOrDefault(iv) + 1;
                int modeIv = grpIvCnt.Count > 0 ? grpIvCnt.OrderByDescending(kv => kv.Value).First().Key : 12;
                int[] fallbackIvs = modeIv == 7 ? [7] : [12];

                var grpEntries = new List<(int R, int Cm, QuantizedEvent EvM, int InsM, int[] FinalIvs)>(entriesM.Count);
                int grpRows = 0;
                foreach (var (r, cM, evM, insM, droppedIvs) in entriesM)
                {
                    int[] finalIvs;
                    if (droppedIvs.Length > 0)
                    {
                        finalIvs = droppedIvs;
                    }
                    else
                    {
                        var otherIvs = new HashSet<int>();
                        for (int oc = 0; oc <= 2; oc++)
                        {
                            if (oc == cM) continue;
                            var evO = chActiveEv[oc][r];
                            if (evO is not null &&
                                !GetExtraBool(evO, "is_drum") &&
                                !GetExtraBool(evO, "is_reverb_echo") &&
                                !GmPrograms.AllPercProgs.Contains(evO.Prog))
                            {
                                int ivO = evO.Pitch - evM.Pitch;
                                if (ivO is >= 3 and <= 12)
                                    otherIvs.Add(ivO);
                            }
                        }
                        for (int rk = Math.Max(0, r - 1); rk < Math.Min(totalRows, r + 2); rk++)
                        {
                            foreach (var dEv in droppedAtRow[rk])
                            {
                                if (!GmPrograms.AllPercProgs.Contains(dEv.Prog))
                                {
                                    int ivD = dEv.Pitch - evM.Pitch;
                                    if (ivD is >= 3 and <= 12)
                                        otherIvs.Add(ivD);
                                }
                            }
                        }
                        finalIvs = otherIvs.Count > 0 ? otherIvs.OrderBy(x => x).Take(2).ToArray() : fallbackIvs;
                    }
                    grpEntries.Add((r, cM, evM, insM, finalIvs));
                    grpRows += Math.Max(1, evM.R1 - r);
                }
                activeMuxGroups.Add((grpRows, grpEntries));
            }

            activeMuxGroups.Sort((a, b) => b.GrpRows.CompareTo(a.GrpRows));
            foreach (var (_, grpEntries) in activeMuxGroups)
            {
                var neededKeys = new List<(int InsM, string IvsKey, int[] Ivs)>();
                foreach (var (_, _, _, insM, finalIvs) in grpEntries)
                {
                    string ivKey = string.Join(",", finalIvs);
                    if (!muxPadCache.ContainsKey((insM, ivKey)) && !neededKeys.Any(k => k.InsM == insM && k.IvsKey == ivKey))
                        neededKeys.Add((insM, ivKey, finalIvs));
                }
                if (usedInstSet.Count + neededKeys.Count > 61)
                    continue;
                bool clonedOk = true;
                foreach (var (insM, _, finalIvs) in neededKeys)
                {
                    if (CloneWtLoopInst(insM, finalIvs, "Mux", muxPadCache) is null)
                    {
                        clonedOk = false;
                        break;
                    }
                }
                if (!clonedOk)
                    continue;
                foreach (var (r, cM, evM, insM, finalIvs) in grpEntries)
                {
                    if (muxPadCache.TryGetValue((insM, string.Join(",", finalIvs)), out int muxId))
                    {
                        chRows[cM][r].Inst = (byte)muxId;
                        chRows[cM][r].Note = (byte)MidiParser.MidiPitchToGt(evM.Pitch, instMaxWtRel[muxId]);
                    }
                }
            }
        }

        var percPlacedMeta = new Dictionary<(int Ch, int Row), PercPlacedMeta>();
        var percInstMap = autotune ? autotuneRes?.PercInstMap : null;
        var secFtMapPerc = autotune ? autotuneRes?.SectionFtPtrsByChip : null;

        Stage2Percussion.MultiplexStage2Percussion(
            percEvents, totalRows, barRows, chRows, chActiveEv,
            chPitchAt, chR0At, chInstAt, instruments, instMaxWtRel,
            songLufsProfile, percPlacedMeta, percInstMap, tables,
            multispeed, secFtMapPerc, GetSecId);

        var droppedMelEvents = new List<QuantizedEvent>();
        foreach (var rEvs in droppedAtRow)
        {
            foreach (var ev in rEvs)
            {
                if ((!evAssignedCh.TryGetValue(ev.Id, out int? ac) || ac is null) &&
                    !GetExtraBool(ev, "is_drum") &&
                    !GmPrograms.AllPercProgs.Contains(ev.Prog) &&
                    ev.Dyn >= 0.55 &&
                    ev.R1 > ev.R0 &&
                    !ev.IsChord &&
                    !GetExtraBool(ev, "is_reverb_echo"))
                {
                    droppedMelEvents.Add(ev);
                }
            }
        }

        var audibilityMap = Stage3Fx.ComputeChannelAudibilityMap(
            chRows, chActiveEv, chInstAt, totalRows, instruments, tables, secPerRow, audibilityMode);

        if (maxRamBytes is null && droppedMelEvents.Count > 0)
        {
            int oppFilled = Stage2Percussion.FillOpportunisticVoiceSlots(
                droppedMelEvents, totalRows, chRows, chActiveEv,
                chPitchAt, chR0At, chInstAt, instruments, instMaxWtRel,
                evAssignedCh, usedInstSet, ResolveInstForEv, GetSecId,
                rowActive, barTuttiMap, barRows, chTailRing, maxRamBytes,
                audibilityMap, chipAffinityMap);
            if (oppFilled > 0)
            {
                audibilityMap = Stage3Fx.ComputeChannelAudibilityMap(
                    chRows, chActiveEv, chInstAt, totalRows, instruments, tables, secPerRow, audibilityMode);
            }
        }

        Stage3Fx.ApplyRingmodBells(
            chRows, chActiveEv, chInstAt, totalRows, instruments, instMaxWtRel,
            tables, secPerRow, multispeed, chTailRing, percPlacedMeta,
            sidModel, autotune, audibilityMap);

        if (layering && autotune && numSids >= 2 && maxRamBytes is null)
        {
            Stage3Fx.ApplyDualVoiceLayering(
                chRows, chActiveEv, chInstAt, totalRows, instruments, instMaxWtRel,
                audibilityMap, chTailRing);
        }

        if (!(effVoiceAlloc == "poly" && reverb is null && polySpillCount > 0))
        {
            Stage3Fx.InjectHardwareReverbEcho(
                chRows, chActiveEv, totalRows, instruments, instMaxWtRel,
                secPerRow, reverb, maxRamBytes, barRows, chTailRing, tables, multispeed);
        }

        var origInstFp = new Dictionary<int, int>(instruments.Count);
        for (int idxIns = 1; idxIns <= instruments.Count; idxIns++)
        {
            var insD = instruments[idxIns - 1];
            origInstFp[idxIns] = insD.FtPtr;
            if (!(insD.IsPerNoteFilter && insD.FtPtr > 0))
                insD.FtPtr = 0;
        }

        var secFtMap = autotune ? autotuneRes?.SectionFtPtrs : null;
        var secFtMapByChip = autotune ? autotuneRes?.SectionFtPtrsByChip : null;
        var globalFiltInstsBySec = new Dictionary<int, HashSet<int>>();

        if (numSids >= 2 && totalRows > 0 && (secFtMap is not null || secFtMapByChip is not null))
        {
            var lbToParentG = new Dictionary<int, int>();
            for (int pIdxG = 1; pIdxG <= instruments.Count; pIdxG++)
            {
                int lbG = instruments[pIdxG - 1].DualLayerInstId;
                if (lbG > 0)
                    lbToParentG[lbG] = pIdxG;
            }
            for (int chipG = 0; chipG < numSids; chipG++)
            {
                IReadOnlyDictionary<int, int>? cFtG = (secFtMapByChip is not null && secFtMapByChip.TryGetValue(chipG, out var fmG))
                    ? fmG
                    : (chipG == 0 ? secFtMap : null);
                if (cFtG is null || cFtG.Count == 0)
                    continue;
                var (cc0, cc1, cc2) = DualSid.ChipChannels(chipG);
                int[] cChsG = [cc0, cc1, cc2];
                for (int rg = 0; rg < totalRows; rg++)
                {
                    int sIdG = GetSecId(rg);
                    int fpG = cFtG.GetValueOrDefault(sIdG, 0);
                    if (fpG < 1 || fpG > tables.FtL.Count || tables.FtL[fpG - 1] < 0x80 || tables.FtL[fpG - 1] == 0xFF)
                        continue;
                    int maskG = tables.FtR[fpG - 1] & 0x07;
                    if (maskG == 0)
                        continue;
                    for (int lcG = 0; lcG < 3; lcG++)
                    {
                        if ((maskG & (1 << lcG)) == 0)
                            continue;
                        int chG = cChsG[lcG];
                        byte nbG = chRows[chG][rg].Note;
                        int insG = chRows[chG][rg].Inst;
                        if (nbG < 0x60 || nbG > 0xBC || insG <= 0 || insG > instruments.Count)
                            continue;
                        var insDg = instruments[insG - 1];
                        if (GmPrograms.PercussionTransientInsts.Contains(insG) || insDg.IsAutotunedPerc || insDg.IsRingmodModulator)
                            continue;
                        if (!globalFiltInstsBySec.TryGetValue(sIdG, out var gSet))
                        {
                            gSet = [];
                            globalFiltInstsBySec[sIdG] = gSet;
                        }
                        gSet.Add(lbToParentG.GetValueOrDefault(insG, insG));
                    }
                }
            }
        }

        for (int chipI = 0; chipI < numSids; chipI++)
        {
            IReadOnlyDictionary<int, int>? chipSecFt = (secFtMapByChip is not null && secFtMapByChip.TryGetValue(chipI, out var fm))
                ? fm
                : (chipI == 0 ? secFtMap : null);
            Stage3Fx.ApplyStage3FilterSovereignty(
                chRows, chActiveEv, totalRows, instruments, tables, origInstFp, chipSecFt, GetSecId,
                chipModels[chipI], multispeed, barRows, DualSid.ChipChannels(chipI), globalFiltInstsBySec);
        }

        for (int idxLp = 1; idxLp <= instruments.Count; idxLp++)
        {
            if (songLufsProfile.TryGetValue(idxLp.ToString(), out var lpEntry))
                instruments[idxLp - 1].LufsProfile = lpEntry;
        }

        if (returnSounding)
        {
            var soundingEvents = new List<SoundingEvent>();
            for (int c = 0; c < numCh; c++)
            {
                QuantizedEvent? curEvS = null;
                int spanR0 = 0;
                for (int r = 0; r < totalRows; r++)
                {
                    var evR = chActiveEv[c][r];
                    if (evR is not null && (GetExtraBool(evR, "is_reverb_echo") || GetExtraBool(evR, "is_ringmod_mod")))
                        evR = null;
                    if (!ReferenceEquals(evR, curEvS))
                    {
                        if (curEvS is not null && r > spanR0)
                            soundingEvents.Add(new SoundingEvent(spanR0, r, c, curEvS.Dyn, curEvS.Prog, curEvS.Pitch));
                        curEvS = evR;
                        spanR0 = r;
                    }
                }
                if (curEvS is not null && totalRows > spanR0)
                    soundingEvents.Add(new SoundingEvent(spanR0, totalRows, c, curEvS.Dyn, curEvS.Prog, curEvS.Pitch));
            }
            return new AllocationResult(chRows, instruments, tables, soundingEvents);
        }

        return new AllocationResult(chRows, instruments, tables);
    }
}
