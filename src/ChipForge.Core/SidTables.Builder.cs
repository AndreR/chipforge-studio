namespace ChipForge.Core;

public static partial class SidTables
{
    private sealed class TableBuilderState
    {
        public readonly SongTables Tables = new();
        public readonly double MsScale;
        public readonly int ShiftAdd;
        public readonly byte SustChoirWave;

        private readonly Dictionary<string, int> _wtCache = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _ptCache = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _ftCache = new(StringComparer.Ordinal);
        private readonly Dictionary<(byte L, byte R), int> _stCache = [];

        public TableBuilderState(bool is6581, int multispeed)
        {
            MsScale = multispeed == 0 ? 0.5 : Math.Max(1, multispeed);
            ShiftAdd = MsScale > 1.0 ? MusicMath.RoundToInt(Math.Log2(MsScale)) : 0;
            SustChoirWave = is6581 ? (byte)0x41 : (byte)0x51;
        }

        public int AddWt(IReadOnlyList<(int W, int R)> rows, int? loopOffset = null, bool scaleMs = false)
        {
            var rawRows = new List<(int W, int R)>(rows.Count);
            foreach (var (w, r) in rows)
                rawRows.Add((w == SustChoirWaveToken ? SustChoirWave : w, r));

            if (scaleMs && MsScale > 1.0 && loopOffset is null && rawRows.Count >= 2)
            {
                int stepWtF = Math.Max(2, MusicMath.RoundToInt(MsScale));
                var expRows = new List<(int W, int R)>(rawRows.Count * 2);
                for (int jW = 0; jW < rawRows.Count; jW++)
                {
                    byte wb = (byte)(rawRows[jW].W & 0xFF);
                    byte rb = (byte)(rawRows[jW].R & 0xFF);
                    expRows.Add((wb, rb));
                    if (jW < rawRows.Count - 1 && wb is >= 0x10 and < 0xF0)
                    {
                        int remW = stepWtF - 1;
                        while (remW >= 2)
                        {
                            int dW = Math.Min(0x0F, remW - 1);
                            expRows.Add((dW, 0x80));
                            remW -= dW + 1;
                        }
                        if (remW == 1)
                            expRows.Add((wb, 0x80));
                    }
                }
                rawRows = expRows;
            }

            var normRows = new List<(byte W, byte R)>(rawRows.Count);
            foreach (var (w, r) in rawRows)
                normRows.Add(((byte)(w & 0xFF), (byte)(r & 0xFF)));

            string key = string.Join(";", normRows.Select(x => $"{x.W:X2}:{x.R:X2}")) + "|" + (loopOffset?.ToString() ?? "N");
            if (_wtCache.TryGetValue(key, out int cached))
                return cached;

            int startPtr = Tables.WtL.Count + 1;
            foreach (var (wB, rB) in normRows)
            {
                Tables.WtL.Add(wB);
                Tables.WtR.Add(rB);
            }
            Tables.WtL.Add(0xFF);
            Tables.WtR.Add(loopOffset is null ? (byte)0x00 : (byte)((startPtr + loopOffset.Value) & 0xFF));
            _wtCache[key] = startPtr;
            return startPtr;
        }

        public int AddPt(IReadOnlyList<(int L, int R)> rows, int? loopOffset = null)
        {
            var norm = new List<(byte L, byte R)>(rows.Count);
            foreach (var (lB, rB) in rows)
            {
                byte lb = (byte)(lB & 0xFF);
                byte rb = (byte)(rB & 0xFF);
                if (MsScale != 1.0 && lb is >= 0x01 and < 0x80)
                {
                    int sd = rb >= 128 ? rb - 256 : rb;
                    lb = (byte)Math.Max(1, Math.Min(0x7F, MusicMath.RoundToInt(lb * MsScale)));
                    if (sd != 0)
                    {
                        int newMag = Math.Max(1, Math.Min(0x7F, MusicMath.RoundToInt(Math.Abs(sd) / MsScale)));
                        rb = (byte)((sd > 0 ? newMag : -newMag) & 0xFF);
                    }
                }
                norm.Add((lb, rb));
            }

            string key = string.Join(";", norm.Select(x => $"{x.L:X2}:{x.R:X2}")) + "|" + (loopOffset?.ToString() ?? "N");
            if (_ptCache.TryGetValue(key, out int cached))
                return cached;

            int startPtr = Tables.PtL.Count + 1;
            foreach (var (lB, rB) in norm)
            {
                Tables.PtL.Add(lB);
                Tables.PtR.Add(rB);
            }
            Tables.PtL.Add(0xFF);
            Tables.PtR.Add(loopOffset is null ? (byte)0x00 : (byte)((startPtr + loopOffset.Value) & 0xFF));
            _ptCache[key] = startPtr;
            return startPtr;
        }

        public int AddFt(IReadOnlyList<(int L, int R)> rows, int? loopOffset = null)
        {
            var norm = new List<(byte L, byte R)>(rows.Count * 2);
            var idxMap = new List<int>(rows.Count);
            foreach (var (lB, rB) in rows)
            {
                idxMap.Add(norm.Count);
                byte lb = (byte)(lB & 0xFF);
                byte rb = (byte)(rB & 0xFF);
                if (MsScale != 1.0 && lb is >= 0x01 and < 0x80)
                {
                    int sd = rb >= 128 ? rb - 256 : rb;
                    if (sd == 0)
                    {
                        norm.Add(((byte)Math.Max(1, Math.Min(0x7F, MusicMath.RoundToInt(lb * MsScale))), 0));
                    }
                    else if (MsScale < 1.0)
                    {
                        int newMag = Math.Max(1, Math.Min(0x7F, MusicMath.RoundToInt(Math.Abs(sd) / MsScale)));
                        norm.Add(((byte)Math.Max(1, Math.Min(0x7F, MusicMath.RoundToInt(lb * MsScale))), (byte)((sd > 0 ? newMag : -newMag) & 0xFF)));
                    }
                    else if (Math.Abs(sd) >= MsScale)
                    {
                        int newMag = Math.Max(1, MusicMath.RoundToInt(Math.Abs(sd) / MsScale));
                        norm.Add(((byte)Math.Max(1, Math.Min(0x7F, MusicMath.RoundToInt(lb * MsScale))), (byte)((sd > 0 ? newMag : -newMag) & 0xFF)));
                    }
                    else
                    {
                        byte holdTicks = (byte)Math.Max(1, Math.Min(0x7F, MusicMath.RoundToInt(lb * (MsScale - 1.0))));
                        norm.Add((lb, rb));
                        norm.Add((holdTicks, 0x00));
                    }
                }
                else
                {
                    norm.Add((lb, rb));
                }
            }

            int? remappedLoop = loopOffset is { } lo ? idxMap[lo] : null;
            string key = string.Join(";", norm.Select(x => $"{x.L:X2}:{x.R:X2}")) + "|" + (remappedLoop?.ToString() ?? "N");
            if (_ftCache.TryGetValue(key, out int cached))
                return cached;

            int startPtr = Tables.FtL.Count + 1;
            foreach (var (lB, rB) in norm)
            {
                Tables.FtL.Add(lB);
                Tables.FtR.Add(rB);
            }
            Tables.FtL.Add(0xFF);
            Tables.FtR.Add(remappedLoop is null ? (byte)0x00 : (byte)((startPtr + remappedLoop.Value) & 0xFF));
            _ftCache[key] = startPtr;
            return startPtr;
        }

        public int AddSt(int lB, int rB)
        {
            var key = ((byte)(lB & 0xFF), (byte)(rB & 0xFF));
            if (_stCache.TryGetValue(key, out int cached))
                return cached;
            Tables.StL.Add(key.Item1);
            Tables.StR.Add(key.Item2);
            int ptr = Tables.StL.Count;
            _stCache[key] = ptr;
            return ptr;
        }

        public int AddVibSt(int cmpEven, int shiftB)
        {
            int scaledCmp = Math.Max(2, Math.Min(0x7E, MusicMath.RoundToInt(cmpEven * MsScale) & 0xFE));
            int scaledShift = Math.Min(7, shiftB + ShiftAdd);
            return AddSt(0x80 | scaledCmp, scaledShift);
        }
    }

    private static Dictionary<string, int> BuildClassicSpeedEntries(TableBuilderState state)
    {
        return new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["flute"]      = state.AddVibSt(0x04, 0x04),
            ["bowed"]      = state.AddVibSt(0x02, 0x04),
            ["tenor"]      = state.AddVibSt(0x04, 0x05),
            ["choir"]      = state.AddVibSt(0x04, 0x05),
            ["porta_med"]  = state.AddSt(0x80, Math.Min(7, 0x01 + state.ShiftAdd)),
            ["porta_fast"] = state.AddSt(0x80, Math.Min(7, Math.Max(0, state.ShiftAdd - 1))),
            ["porta_expr"] = state.AddSt(0x80, Math.Min(7, state.ShiftAdd)),
            ["detune"]     = state.AddSt(0x80, Math.Min(15, 0x07 + state.ShiftAdd)),
            ["vib_expr"]   = state.AddVibSt(0x02, 0x03),
        };
    }

    private static Dictionary<FilterRole, int> BuildClassicFilterPrograms(TableBuilderState state)
    {
        var map = new Dictionary<FilterRole, int>(FilterProgramDefs.Length);
        foreach (var def in FilterProgramDefs)
        {
            int ptr = state.AddFt(def.Rows, def.LoopOffset);
            FilterRole role = def.Key switch
            {
                "warm_consort" => FilterRole.Consort,
                "reed_nasal"   => FilterRole.Reed,
                "noble_brass"  => FilterRole.Brass,
                "tutti_cathed" => FilterRole.Tutti,
                "muted_pp"     => FilterRole.Muted,
                _ => FilterRole.None,
            };
            map[role] = ptr;
        }
        return map;
    }

    private static List<InstrumentDef> BuildClassicInstruments(
        TableBuilderState state,
        IReadOnlyDictionary<string, int> stPtrs,
        IReadOnlyDictionary<FilterRole, int> ftPtrs,
        out int ptConsort)
    {
        var wtPtrs = new Dictionary<string, int>(WavetableDefs.Length, StringComparer.Ordinal);
        foreach (var wt in WavetableDefs)
            wtPtrs[wt.Key] = state.AddWt(wt.Rows, scaleMs: wt.ScaleMs);

        var ptPtrs = new Dictionary<string, int>(PulseTableDefs.Length, StringComparer.Ordinal);
        foreach (var pt in PulseTableDefs)
            ptPtrs[pt.Key] = state.AddPt(pt.Rows, pt.LoopOffset);
        ptConsort = ptPtrs["ptConsort"];

        var instruments = new List<InstrumentDef>(ClassicInstrumentDefs.Length);
        foreach (var def in ClassicInstrumentDefs)
        {
            byte vibDelay = def.VibDelay;
            if (state.MsScale != 1.0 && vibDelay > 0)
                vibDelay = (byte)Math.Max(1, Math.Min(255, MusicMath.RoundToInt(vibDelay * state.MsScale)));

            var ins = new InstrumentDef
            {
                Id = def.Id,
                Name = def.Name,
                Ad = def.Ad,
                Sr = def.Sr,
                WtPtr = wtPtrs[def.WtKey],
                PtPtr = def.PtKey is not null ? ptPtrs[def.PtKey] : 0,
                FtPtr = def.Filter != FilterRole.None ? ftPtrs[def.Filter] : 0,
                StPtr = def.VibKey is not null ? stPtrs[def.VibKey] : 0,
                VibDelay = vibDelay,
                GateTimer = def.GateTimer,
                FirstWave = def.FirstWave,
                IsPercussionTransient = GmPrograms.PercussionTransientInsts.Contains(def.Id),
                IsUnpitchedPerc = GmPrograms.UnpitchedPercInsts.Contains(def.Id),
                IsNonTransposable = GmPrograms.NonTransposableClassicInsts.Contains(def.Id),
            };
            instruments.Add(ins);
        }

        OptimizeStaticPulsePointers(state, instruments);
        return instruments;
    }

    private static void OptimizeStaticPulsePointers(TableBuilderState state, List<InstrumentDef> instruments)
    {
        var wtL = state.Tables.WtL;
        var ptL = state.Tables.PtL;
        var ptR = state.Tables.PtR;

        foreach (var ins in instruments)
        {
            int pPtr = ins.PtPtr;
            int wPtr = ins.WtPtr;
            if (pPtr <= 0 || wPtr <= 0)
                continue;

            int wIdx = wPtr - 1;
            var wWaves = new List<byte>();
            var visitedW = new HashSet<int>();
            while (wIdx >= 0 && wIdx < wtL.Count && visitedW.Add(wIdx))
            {
                byte lw = wtL[wIdx];
                if (lw == 0xFF)
                    break;
                if (lw is >= 0x10 and < 0xF0)
                    wWaves.Add(lw);
                wIdx++;
            }
            if (wWaves.Count == 0)
                continue;

            bool anyPulse = wWaves.Any(w => (w & 0x40) != 0);
            bool sustPulse = (wWaves[^1] & 0x40) != 0;
            if (!anyPulse)
            {
                ins.PtPtr = 0;
            }
            else if (!sustPulse)
            {
                int p0Idx = pPtr - 1;
                if (p0Idx >= 0 && p0Idx < ptL.Count && (ptL[p0Idx] & 0x80) != 0)
                    ins.PtPtr = state.AddPt([(ptL[p0Idx], ptR[p0Idx])]);
            }
        }
    }

    private static Dictionary<string, int> BuildChordInstruments(
        TableBuilderState state,
        IEnumerable<ChordSpec> chordSpecs,
        List<InstrumentDef> instruments,
        IReadOnlyDictionary<string, int> stPtrs,
        int ptConsort)
    {
        var chordInstMap = new Dictionary<string, int>(StringComparer.Ordinal);
        int defChordStepF = Math.Max(2, Math.Min(64, MusicMath.RoundToInt(1.0 * state.MsScale)));
        int chordAttTicks = Math.Max(1, Math.Min(4, MusicMath.RoundToInt(0.75 * state.MsScale)));

        int ptStreicher = state.AddPt([(0x83, 0x80), (0x24, 0x20), (0x24, 0xE0)], 1);
        int ptOrgan = state.AddPt([(0x86, 0x00), (0x30, 0x08), (0x30, 0xF8)], 1);
        int ptLute = state.AddPt([(0x83, 0x00), (0x34, 0x14), (0x34, 0xEC)], 1);

        static void EmitHoldTicks(List<(int W, int R)> rowsList, int holdW, int nTicks)
        {
            int rem = nTicks;
            while (rem >= 2)
            {
                int dVal = Math.Min(0x0F, rem - 1);
                rowsList.Add((dVal, 0x80));
                rem -= dVal + 1;
            }
            if (rem == 1)
                rowsList.Add((holdW, 0x80));
        }

        void AppendChordStep(List<(int W, int R)> rowsList, int attW, int sustW, int noteOff, int stepFrames, int? firstSustOff = null)
        {
            int sOff = firstSustOff ?? noteOff;
            if (stepFrames <= 1)
            {
                rowsList.Add((attW, noteOff));
                return;
            }
            int attUse = Math.Max(1, Math.Min(chordAttTicks, stepFrames - 1));
            rowsList.Add((attW, noteOff));
            EmitHoldTicks(rowsList, attW, attUse - 1);
            rowsList.Add((sustW, sOff));
            EmitHoldTicks(rowsList, sustW, stepFrames - attUse - 1);
        }

        void AppendChordTail(List<(int W, int R)> rowsList, int attW, int sustW, int noteOff, int sustOff)
        {
            rowsList.Add((attW, noteOff));
            EmitHoldTicks(rowsList, attW, chordAttTicks - 1);
            rowsList.Add((sustW, sustOff));
        }

        foreach (var spec in chordSpecs)
        {
            var ivs = spec.Intervals;
            InstrumentFamily fam = spec.Family;
            int stepF = Math.Max(1, Math.Min(64, spec.StepFrames ?? defChordStepF));
            if (ivs.Count < 2)
                continue;

            int d0 = ivs[0];
            int d1 = ivs[1];
            int? d2 = ivs.Count >= 3 ? ivs[2] : null;
            int dSust = (d2 is { } d2Val && d2Val != 12) ? d2Val : (d1 != 12 ? d1 : d0);

            byte ad, sr;
            int pulsePtr, speedPtr;
            byte vibdelay;
            string name;
            var rows = new List<(int W, int R)>();

            if (fam == InstrumentFamily.Wind)
            {
                ad = 0x19; sr = 0xD6;
                pulsePtr = ptConsort;
                speedPtr = stPtrs["flute"];
                vibdelay = (byte)Math.Min(0xFF, Math.Max(1, MusicMath.RoundToInt(0x14 * state.MsScale)));
                name = $"Blaeser 0+{d1}" + (d2 is { } d2v ? $"+{d2v}" : "");
                AppendChordStep(rows, 0x51, 0x41, d0, stepF);
                if (d2 is { } d2v2)
                {
                    AppendChordStep(rows, 0x11, 0x41, d1, stepF);
                    rows.Add((0x11, d2v2));
                    rows.Add((0x41, dSust));
                }
                else
                {
                    rows.Add((0x11, d1));
                    rows.Add((0x41, dSust));
                }
            }
            else if (fam == InstrumentFamily.String)
            {
                ad = 0x24; sr = 0xBA;
                pulsePtr = ptStreicher;
                speedPtr = stPtrs["bowed"];
                vibdelay = (byte)Math.Min(0xFF, Math.Max(1, MusicMath.RoundToInt(0x10 * state.MsScale)));
                name = $"Streicher 0+{d1}" + (d2 is { } d2v ? $"+{d2v}" : "");
                AppendChordStep(rows, 0x51, 0x21, d0, stepF);
                if (d2 is { } d2v2)
                {
                    AppendChordStep(rows, 0x51, 0x21, d1, stepF);
                    rows.Add((0x51, d2v2));
                    rows.Add((0x41, dSust));
                }
                else
                {
                    rows.Add((0x51, d1));
                    rows.Add((0x41, dSust));
                }
            }
            else if (fam == InstrumentFamily.Organ)
            {
                ad = 0x19; sr = 0xD6;
                pulsePtr = ptOrgan;
                speedPtr = 0;
                vibdelay = 0x00;
                name = $"Orgel 0+{d1}" + (d2 is { } d2v ? $"+{d2v}" : "");
                AppendChordStep(rows, 0x11, 0x41, 0x0C, Math.Max(2, stepF), firstSustOff: d0);
                if (d2 is { } d2v2)
                {
                    AppendChordStep(rows, 0x11, 0x41, d1, stepF);
                    rows.Add((0x11, d2v2));
                    rows.Add((0x41, dSust));
                }
                else
                {
                    rows.Add((0x11, d1));
                    rows.Add((0x41, dSust));
                }
            }
            else
            {
                ad = 0x0A; sr = 0x69;
                pulsePtr = ptLute;
                speedPtr = 0;
                vibdelay = 0x00;
                name = stepF != defChordStepF
                    ? $"Laute0+{d1}" + (d2 is { } d2v ? $"+{d2v}" : "") + $"@{stepF}f"
                    : $"Laute 0+{d1}" + (d2 is { } d2v2 ? $"+{d2v2}" : "");
                AppendChordStep(rows, 0x51, 0x41, d0, stepF);
                if (d2 is { } d2v3)
                {
                    AppendChordStep(rows, 0x51, 0x41, d1, stepF);
                    if (dSust == d2v3)
                        AppendChordTail(rows, 0x51, 0x41, d2v3, d2v3);
                    else
                    {
                        AppendChordStep(rows, 0x51, 0x41, d2v3, stepF);
                        rows.Add((0x41, dSust));
                    }
                }
                else
                {
                    if (dSust == d1)
                        AppendChordTail(rows, 0x51, 0x41, d1, d1);
                    else
                    {
                        AppendChordStep(rows, 0x51, 0x41, d1, stepF);
                        rows.Add((0x41, dSust));
                    }
                }
            }

            int wPtr = state.AddWt(rows, loopOffset: null);
            int instId = instruments.Count + 1;
            instruments.Add(new InstrumentDef
            {
                Id = instId,
                Name = name,
                Ad = ad,
                Sr = sr,
                WtPtr = wPtr,
                PtPtr = pulsePtr,
                FtPtr = 0,
                StPtr = speedPtr,
                VibDelay = vibdelay,
                GateTimer = 0x02,
                FirstWave = 0x09,
                IsChord = true,
            });

            chordInstMap[MakeChordKey(ivs, fam, stepF)] = instId;
            chordInstMap.TryAdd(MakeChordKey(ivs, fam), instId);
            chordInstMap.TryAdd(MakeChordKey(ivs), instId);
        }

        return chordInstMap;
    }

    private static void CompactPulseTable(SongTables tables, List<InstrumentDef> instruments, ref int ptConsort)
    {
        var ptL = tables.PtL;
        var ptR = tables.PtR;
        var usedPtPtrs = new HashSet<int>(instruments.Where(ins => ins.PtPtr > 0).Select(ins => ins.PtPtr));
        if (ptConsort > 0)
            usedPtPtrs.Add(ptConsort);

        var ptReach = new HashSet<int>();
        foreach (int pStart in usedPtPtrs)
        {
            int idxP = pStart;
            var visP = new HashSet<int>();
            while (idxP >= 1 && idxP <= ptL.Count && visP.Add(idxP))
            {
                ptReach.Add(idxP);
                byte pl = ptL[idxP - 1];
                byte pr = ptR[idxP - 1];
                if (pl == 0xFF)
                {
                    if (pr > 0 && !visP.Contains(pr))
                        idxP = pr;
                    else
                        break;
                }
                else
                {
                    idxP++;
                }
            }
        }

        var sortedPtReach = ptReach.OrderBy(x => x).ToList();
        var ptRemap = new Dictionary<int, int>(sortedPtReach.Count);
        for (int i = 0; i < sortedPtReach.Count; i++)
            ptRemap[sortedPtReach[i]] = i + 1;

        var compPtL = new List<byte>(sortedPtReach.Count);
        var compPtR = new List<byte>(sortedPtReach.Count);
        foreach (int oldP in sortedPtReach)
        {
            byte pl = ptL[oldP - 1];
            byte pr = ptR[oldP - 1];
            if (pl == 0xFF && pr > 0)
                pr = (byte)ptRemap.GetValueOrDefault(pr, 0);
            compPtL.Add(pl);
            compPtR.Add(pr);
        }
        ptL.Clear();
        ptL.AddRange(compPtL);
        ptR.Clear();
        ptR.AddRange(compPtR);

        foreach (var ins in instruments)
        {
            if (ins.PtPtr > 0)
                ins.PtPtr = ptRemap.GetValueOrDefault(ins.PtPtr, 0);
        }
        ptConsort = ptConsort > 0 ? ptRemap.GetValueOrDefault(ptConsort, 0) : 0;
    }
}
