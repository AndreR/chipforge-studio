using System.Security.Cryptography;
using System.Text;

namespace ChipForge.Core;

public sealed record ChordSpec(IReadOnlyList<int> Intervals, InstrumentFamily Family = InstrumentFamily.Pluck, int? StepFrames = null);

public sealed record SidTableBuildResult(
    List<InstrumentDef> Instruments,
    SongTables Tables,
    Dictionary<string, int> ChordInstMap,
    Dictionary<string, int> FxPtrs);

public static class SidTables
{
    public const int BaseInstCount = GmPrograms.BaseInstCount;

    static SidTables()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static string MakeChordKey(IEnumerable<int> ivs, InstrumentFamily? fam = null, int? stepFrames = null)
    {
        string ivsPart = string.Join(",", ivs);
        if (fam is null)
            return ivsPart;
        return stepFrames is { } sf
            ? $"{ivsPart}|{fam.Value}|{sf}"
            : $"{ivsPart}|{fam.Value}";
    }

    /// <summary>
    /// Builds only the 5 minimal GT2 STBL effect pointers (<c>porta_med</c>, <c>porta_fast</c>,
    /// <c>porta_expr</c>, <c>detune</c>, <c>vib_expr</c>) with empty instrument/WT/PT/FT tables,
    /// used whenever a <c>.sidfont</c> stack or preseeded bank replaces the 71 classic slots.
    /// </summary>
    public static SidTableBuildResult BuildMinimalFxTables(int multispeed = 1)
    {
        double msScale = multispeed == 0 ? 0.5 : Math.Max(1, multispeed);
        var tables = new SongTables();
        var stL = tables.StL;
        var stR = tables.StR;
        var stCache = new Dictionary<(byte L, byte R), int>();

        int AddSt(int lB, int rB)
        {
            var key = ((byte)(lB & 0xFF), (byte)(rB & 0xFF));
            if (stCache.TryGetValue(key, out int cached))
                return cached;
            stL.Add(key.Item1);
            stR.Add(key.Item2);
            int ptr = stL.Count;
            stCache[key] = ptr;
            return ptr;
        }

        int shiftAdd = msScale > 1.0 ? MusicMath.RoundToInt(Math.Log2(msScale)) : 0;
        int scaledVibCmp = Math.Max(2, Math.Min(0x7E, MusicMath.RoundToInt(0x02 * msScale) & 0xFE));
        int scaledVibShift = Math.Min(7, 0x03 + shiftAdd);

        var fxPtrs = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["porta_med"] = AddSt(0x80, Math.Min(7, 0x01 + shiftAdd)),
            ["porta_fast"] = AddSt(0x80, Math.Min(7, Math.Max(0, shiftAdd - 1))),
            ["porta_expr"] = AddSt(0x80, Math.Min(7, shiftAdd)),
            ["detune"] = AddSt(0x80, Math.Min(15, 0x07 + shiftAdd)),
            ["vib_expr"] = AddSt(0x80 | scaledVibCmp, scaledVibShift),
            ["pt_consort"] = 0,
        };

        return new SidTableBuildResult([], tables, new Dictionary<string, int>(StringComparer.Ordinal), fxPtrs);
    }

    public static SidTableBuildResult BuildTablesAndInstruments(
        List<List<int>> chordIntervalsList,
        string sidModel = "8580",
        int multispeed = 1)
    {
        var specs = chordIntervalsList.Select(ivs => new ChordSpec(ivs));
        return BuildTablesAndInstruments(specs, sidModel, multispeed);
    }

    public static SidTableBuildResult BuildTablesAndInstruments(
        IEnumerable<ChordSpec> chordSpecs,
        string sidModel = "8580",
        int multispeed = 1)
    {
        bool is6581 = string.Equals(sidModel, "6581", StringComparison.Ordinal);
        double msScale = multispeed == 0 ? 0.5 : Math.Max(1, multispeed);
        byte sustChoirWave = is6581 ? (byte)0x41 : (byte)0x51;

        var tables = new SongTables();
        var wtL = tables.WtL;
        var wtR = tables.WtR;
        var ptL = tables.PtL;
        var ptR = tables.PtR;
        var ftL = tables.FtL;
        var ftR = tables.FtR;
        var stL = tables.StL;
        var stR = tables.StR;

        var wtCache = new Dictionary<string, int>(StringComparer.Ordinal);
        var ptCache = new Dictionary<string, int>(StringComparer.Ordinal);
        var ftCache = new Dictionary<string, int>(StringComparer.Ordinal);
        var stCache = new Dictionary<(byte L, byte R), int>();

        int AddWt(IReadOnlyList<(int W, int R)> rows, int? loopOffset = null, bool scaleMs = false)
        {
            var rawRows = new List<(int W, int R)>(rows);
            if (scaleMs && msScale > 1.0 && loopOffset is null && rawRows.Count >= 2)
            {
                int stepWtF = Math.Max(2, MusicMath.RoundToInt(msScale));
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
                            remW -= (dW + 1);
                        }
                        if (remW == 1)
                            expRows.Add((wb, 0x80));
                    }
                }
                rawRows = expRows;
            }

            var normRows = new List<(byte W, byte R)>(rawRows.Count);
            foreach (var (w, r) in rawRows)
            {
                byte wb = (byte)(w & 0xFF);
                byte rb = (byte)(r & 0xFF);
                normRows.Add((wb, rb));
            }

            string key = string.Join(";", normRows.Select(x => $"{x.W:X2}:{x.R:X2}")) + "|" + (loopOffset?.ToString() ?? "N");
            if (wtCache.TryGetValue(key, out int cached))
                return cached;

            int startPtr = wtL.Count + 1;
            foreach (var (wB, rB) in normRows)
            {
                wtL.Add(wB);
                wtR.Add(rB);
            }
            if (loopOffset is null)
            {
                wtL.Add(0xFF);
                wtR.Add(0x00);
            }
            else
            {
                wtL.Add(0xFF);
                wtR.Add((byte)((startPtr + loopOffset.Value) & 0xFF));
            }
            wtCache[key] = startPtr;
            return startPtr;
        }

        int AddPt(IReadOnlyList<(int L, int R)> rows, int? loopOffset = null)
        {
            var norm = new List<(byte L, byte R)>(rows.Count);
            foreach (var (lB, rB) in rows)
            {
                byte lb = (byte)(lB & 0xFF);
                byte rb = (byte)(rB & 0xFF);
                if (msScale != 1.0 && lb is >= 0x01 and < 0x80)
                {
                    int sd = rb >= 128 ? rb - 256 : rb;
                    lb = (byte)Math.Max(1, Math.Min(0x7F, MusicMath.RoundToInt(lb * msScale)));
                    if (sd != 0)
                    {
                        int newMag = Math.Max(1, Math.Min(0x7F, MusicMath.RoundToInt(Math.Abs(sd) / msScale)));
                        rb = (byte)((sd > 0 ? newMag : -newMag) & 0xFF);
                    }
                }
                norm.Add((lb, rb));
            }

            string key = string.Join(";", norm.Select(x => $"{x.L:X2}:{x.R:X2}")) + "|" + (loopOffset?.ToString() ?? "N");
            if (ptCache.TryGetValue(key, out int cached))
                return cached;

            int startPtr = ptL.Count + 1;
            foreach (var (lB, rB) in norm)
            {
                ptL.Add(lB);
                ptR.Add(rB);
            }
            if (loopOffset is null)
            {
                ptL.Add(0xFF);
                ptR.Add(0x00);
            }
            else
            {
                ptL.Add(0xFF);
                ptR.Add((byte)((startPtr + loopOffset.Value) & 0xFF));
            }
            ptCache[key] = startPtr;
            return startPtr;
        }

        int AddFt(IReadOnlyList<(int L, int R)> rows, int? loopOffset = null)
        {
            var norm = new List<(byte L, byte R)>(rows.Count * 2);
            var idxMap = new List<int>(rows.Count);
            foreach (var (lB, rB) in rows)
            {
                idxMap.Add(norm.Count);
                byte lb = (byte)(lB & 0xFF);
                byte rb = (byte)(rB & 0xFF);
                if (msScale != 1.0 && lb is >= 0x01 and < 0x80)
                {
                    int sd = rb >= 128 ? rb - 256 : rb;
                    if (sd == 0)
                    {
                        norm.Add(((byte)Math.Max(1, Math.Min(0x7F, MusicMath.RoundToInt(lb * msScale))), 0));
                    }
                    else if (msScale < 1.0)
                    {
                        int newMag = Math.Max(1, Math.Min(0x7F, MusicMath.RoundToInt(Math.Abs(sd) / msScale)));
                        norm.Add(((byte)Math.Max(1, Math.Min(0x7F, MusicMath.RoundToInt(lb * msScale))), (byte)((sd > 0 ? newMag : -newMag) & 0xFF)));
                    }
                    else if (Math.Abs(sd) >= msScale)
                    {
                        int newMag = Math.Max(1, MusicMath.RoundToInt(Math.Abs(sd) / msScale));
                        norm.Add(((byte)Math.Max(1, Math.Min(0x7F, MusicMath.RoundToInt(lb * msScale))), (byte)((sd > 0 ? newMag : -newMag) & 0xFF)));
                    }
                    else
                    {
                        byte holdTicks = (byte)Math.Max(1, Math.Min(0x7F, MusicMath.RoundToInt(lb * (msScale - 1.0))));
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
            if (ftCache.TryGetValue(key, out int cached))
                return cached;

            int startPtr = ftL.Count + 1;
            foreach (var (lB, rB) in norm)
            {
                ftL.Add(lB);
                ftR.Add(rB);
            }
            if (remappedLoop is null)
            {
                ftL.Add(0xFF);
                ftR.Add(0x00);
            }
            else
            {
                ftL.Add(0xFF);
                ftR.Add((byte)((startPtr + remappedLoop.Value) & 0xFF));
            }
            ftCache[key] = startPtr;
            return startPtr;
        }

        int AddSt(int lB, int rB)
        {
            var key = ((byte)(lB & 0xFF), (byte)(rB & 0xFF));
            if (stCache.TryGetValue(key, out int cached))
                return cached;
            stL.Add(key.Item1);
            stR.Add(key.Item2);
            int ptr = stL.Count;
            stCache[key] = ptr;
            return ptr;
        }

        int shiftAdd = msScale > 1.0 ? MusicMath.RoundToInt(Math.Log2(msScale)) : 0;

        int AddVibSt(int cmpEven, int shiftB)
        {
            int scaledCmp = Math.Max(2, Math.Min(0x7E, MusicMath.RoundToInt(cmpEven * msScale) & 0xFE));
            int scaledShift = Math.Min(7, shiftB + shiftAdd);
            return AddSt(0x80 | scaledCmp, scaledShift);
        }

        int stVibFlute = AddVibSt(0x04, 0x04);
        int stVibBowed = AddVibSt(0x02, 0x04);
        int stVibTenor = AddVibSt(0x04, 0x05);
        int stVibChoir = AddVibSt(0x04, 0x05);

        int stPortaMed = AddSt(0x80, Math.Min(7, 0x01 + shiftAdd));
        int stPortaFast = AddSt(0x80, Math.Min(7, Math.Max(0, shiftAdd - 1)));
        int stPortaExpr = AddSt(0x80, Math.Min(7, shiftAdd));
        int stDetune = AddSt(0x80, Math.Min(15, 0x07 + shiftAdd));
        int stVibExpr = AddVibSt(0x02, 0x03);

        int ftWarmConsort = AddFt([(0x90, 0x27), (0x00, 0x7C), (0x10, 0x01), (0x10, 0xFF)], loopOffset: 2);
        int ftReedNasal = AddFt([(0x90, 0x37), (0x00, 0x84), (0x10, 0x01), (0x10, 0xFF)], loopOffset: 2);
        int ftNobleBrass = AddFt([(0x90, 0x27), (0x00, 0x80), (0x12, 0x01), (0x12, 0xFF)], loopOffset: 2);
        int ftTuttiCathed = AddFt([(0x90, 0x27), (0x00, 0x88), (0x1E, 0x01), (0x1E, 0xFF)], loopOffset: 2);
        int ftMutedPp = AddFt([(0x90, 0x17), (0x00, 0x5C), (0x18, 0x01), (0x18, 0xFF)], loopOffset: 2);

        int wtFlute1 = AddWt([(0x41, 0x00), (0x11, 0x00)]);
        int wtFlute2 = AddWt([(0x41, 0x00), (0x11, 0x00)]);
        int wtFiddle = AddWt([(0x51, 0x00), (0x21, 0x00)]);
        int wtShawm = AddWt([(0x51, 0x00), (0x41, 0x00)]);
        int wtGamba = AddWt([(0x51, 0x00), (0x21, 0x00)]);
        int wtLute = AddWt([(0x51, 0x00), (0x21, 0x00), (0x41, 0x00)]);
        int wtHarp = AddWt([(0x41, 0x0C), (0x41, 0x00)]);
        int wtCello = AddWt([(0x51, 0x00), (0x21, 0x00)]);
        int wtDulz = AddWt([(0x11, 0x00), (0x41, 0x00)]);
        int wtHrpVln = AddWt([(0x41, 0x0C), (0x51, 0x00), (0x21, 0x00)]);
        int wtLutFlt = AddWt([(0x51, 0x0C), (0x41, 0x00), (0x11, 0x00)]);
        int wtConsort = AddWt([(0x51, 0x00), (0x21, 0x00), (0x41, 0x00)]);
        int wtStreicher = AddWt([(0x51, 0x00), (0x21, 0x00), (0x41, 0x00)]);
        int wtKrumm = AddWt([(0x21, 0x00), (0x41, 0x00)]);
        int wtVirginal = AddWt([(0x51, 0x0C), (0x41, 0x00)]);
        int wtPsalter = AddWt([(0x51, 0x00), (0x41, 0x00)]);
        int wtPizz = AddWt([(0x51, 0x00), (0x21, 0x00), (0x11, 0x00)]);
        int wtOrgan = AddWt([(0x11, 0x0C), (0x51, 0x00), (0x41, 0x00)]);
        int wtCornett = AddWt([(0x51, 0x00), (0x21, 0x00), (0x41, 0x00)]);
        int wtSackbut = AddWt([(0x11, 0x00), (0x21, 0x00), (0x41, 0x00)]);
        int wtChoir = AddWt([(0x11, 0x00), (sustChoirWave, 0x00)]);
        int wtBells = AddWt([(0x51, 0x0C), (0x41, 0x00), (0x11, 0x00)], scaleMs: true);
        int wtBagpipe = AddWt([(0x51, 0x02), (0x41, 0x00)]);
        int wtTimpani = AddWt([(0x81, 0xC8), (0x41, 0x03), (0x11, 0x01), (0x11, 0x00)], scaleMs: true);
        int wtOrgZink = AddWt([(0x11, 0x0C), (0x21, 0x00), (0x41, 0x00)]);
        int wtHackbrett = AddWt([(0x51, 0x0C), (0x21, 0x00), (0x41, 0x00)]);
        int wtTheorbe = AddWt([(0x51, 0x00), (0x21, 0x00), (0x41, 0x00)]);
        int wtDrehleier = AddWt([(0x21, 0x02), (0x51, 0x00), (0x41, 0x00)]);
        int wtTambourine = AddWt([(0x81, 0xDA), (0x81, 0xD6), (0x81, 0xD0), (0x80, 0x80)], scaleMs: true);
        int wtChalumeau = AddWt([(0x11, 0x00), (0x41, 0x00)]);
        int wtTuttiBass = AddWt([(0x81, 0xD0), (0x51, 0x0C), (0x21, 0x00), (0x41, 0x00)], scaleMs: true);
        int wtSymphBass = AddWt([(0x81, 0xCC), (0x51, 0x0C), (0x21, 0x00), (0x41, 0x00)], scaleMs: true);
        int wtTambBass = AddWt([(0x81, 0xDF), (0x41, 0x00)], scaleMs: true);
        int wtTambLute = AddWt([(0x81, 0xDF), (0x41, 0x00)], scaleMs: true);
        int wtPaukeBass = AddWt([(0x81, 0xCC), (0x21, 0x0C), (0x21, 0x00), (0x41, 0x00)], scaleMs: true);
        int wtEchoHarp = AddWt([(0x41, 0x00)]);
        int wtHrpStr = AddWt([(0x41, 0x0C), (0x51, 0x00), (0x21, 0x00)]);
        int wtStrPad = AddWt([(0x21, 0x00), (0x41, 0x00)]);
        int wtCelesta = AddWt([(0x41, 0x18), (0x11, 0x0C), (0x11, 0x00)], scaleMs: true);
        int wtFrenchHorn = AddWt([(0x11, 0x00), (0x41, 0x00)]);
        int wtFltStr = AddWt([(0x41, 0x0C), (0x21, 0x00)]);
        int wtCemCel = AddWt([(0x51, 0x0C), (0x21, 0x00), (0x41, 0x00)]);
        int wtSnare = AddWt([(0x41, 0xB8), (0x81, 0xD8), (0x81, 0xD2), (0x80, 0x80)], scaleMs: true);
        int wtCymbal = AddWt([(0x81, 0xDF), (0x51, 0xDC), (0x81, 0xDA), (0x81, 0xD6), (0x80, 0x80)], scaleMs: true);
        int wtSnareBass = AddWt([(0x81, 0xD4), (0x41, 0x00)], scaleMs: true);
        int wtCymBass = AddWt([(0x81, 0xDF), (0x41, 0x00)], scaleMs: true);
        int wtHornStr = AddWt([(0x11, 0x00), (0x51, 0x00), (0x21, 0x00)]);
        int wtStrConSord = AddWt([(0x51, 0x00), (0x11, 0x00)]);
        int wtAccordion = AddWt([(0x21, 0x00), (0x41, 0x00), (sustChoirWave, 0x00)]);
        int wtMoench = AddWt([(0x11, 0x00)]);
        int wtBellHigh = AddWt([(0x51, 0x18), (0x41, 0x0C), (0x11, 0x00)], scaleMs: true);
        int wtCastanets = AddWt([(0x41, 0x24), (0x41, 0x12), (0x11, 0x00)], scaleMs: true);
        int wtGemshorn = AddWt([(0x11, 0x00), (0x41, 0x00)]);
        int wtPortativ = AddWt([(0x41, 0x0C), (0x11, 0x00)]);
        int wtPipeTabor = AddWt([(0x81, 0xDA), (0x41, 0x00), (0x11, 0x00)], scaleMs: true);
        int wtZupfCont = AddWt([(0x51, 0x0C), (0x51, 0x00), (0x41, 0x00)]);
        int wtGaukler = AddWt([(0x21, 0x02), (0x51, 0x00), (0x21, 0x00)]);
        int wtCornetMuto = AddWt([(0x11, 0x00), (0x51, 0x00), (0x41, 0x00)]);
        int wtGambaSolo = AddWt([(0x41, 0x00), (0x21, 0x00)]);
        int wtKrummBass = AddWt([(0x21, 0x00), (0x41, 0x00)]);
        int wtShaker = AddWt([(0x81, 0xDE), (0x81, 0xD4), (0x80, 0x80)], scaleMs: true);
        int wtChoirStr = AddWt([(0x11, 0x0C), (0x51, 0x00), (0x21, 0x00)]);
        int wtOrganPlen = AddWt([(0x11, 0x18), (0x11, 0x0C), (0x51, 0x00), (0x41, 0x00)]);
        int wtPaukeCast = AddWt([(0x81, 0xC8), (0x41, 0x24), (0x41, 0x03), (0x11, 0x00)], scaleMs: true);
        int wtShepherd = AddWt([(0x41, 0x0C), (0x11, 0x00), (0x41, 0x00)]);
        int wtGlockLut = AddWt([(0x51, 0x18), (0x41, 0x00)], scaleMs: true);
        int wtTavern = AddWt([(0x81, 0xD0), (0x21, 0x00), (0x41, 0x00)], scaleMs: true);

        int ptFlute1 = AddPt([(0x87, 0x40), (0x28, 0x04), (0x28, 0xFC)], loopOffset: 1);
        int ptFlute2 = AddPt([(0x88, 0x00)]);
        int ptBassFixed = AddPt([(0x86, 0x00)]);
        int ptLuteFixed = AddPt([(0x85, 0x00)]);
        int ptFiddle = AddPt([(0x82, 0x80), (0x28, 0x18), (0x28, 0xE8)], loopOffset: 1);
        int ptShawm = AddPt([(0x82, 0x00), (0x22, 0x0C), (0x22, 0xF4)], loopOffset: 1);
        int ptLute = AddPt([(0x83, 0x00), (0x34, 0x14), (0x34, 0xEC)], loopOffset: 1);
        int ptCello = AddPt([(0x85, 0x00), (0x30, 0x0C), (0x30, 0xF4)], loopOffset: 1);
        int ptTuttiBass = AddPt([(0x86, 0x80), (0x24, 0x08), (0x24, 0xF8)], loopOffset: 1);
        int ptDulz = AddPt([(0x86, 0x80), (0x28, 0x06), (0x28, 0xFA)], loopOffset: 1);
        int ptConsort = AddPt([(0x83, 0x80), (0x1E, 0x20), (0x1E, 0xE0)], loopOffset: 1);
        int ptStreicher = AddPt([(0x83, 0x80), (0x24, 0x20), (0x24, 0xE0)], loopOffset: 1);
        int ptHarp = AddPt([(0x81, 0xE0), (0x22, 0x18), (0x22, 0xE8)], loopOffset: 1);
        int ptKrumm = AddPt([(0x81, 0x40), (0x24, 0x08), (0x24, 0xF8)], loopOffset: 1);
        int ptVirginal = AddPt([(0x82, 0x40), (0x28, 0x1C), (0x28, 0xE4)], loopOffset: 1);
        int ptPsalter = AddPt([(0x81, 0x20), (0x28, 0x16), (0x28, 0xEA)], loopOffset: 1);
        int ptOrgan = AddPt([(0x86, 0x00), (0x30, 0x08), (0x30, 0xF8)], loopOffset: 1);
        int ptCornett = AddPt([(0x83, 0x00), (0x24, 0x18), (0x24, 0xE8)], loopOffset: 1);
        int ptSackbut = AddPt([(0x84, 0x80), (0x28, 0x10), (0x28, 0xF0)], loopOffset: 1);
        int ptChoir = AddPt([(0x86, 0x80), (0x20, 0x08), (0x20, 0xF8)], loopOffset: 1);
        int ptBagpipe = AddPt([(0x81, 0xC0), (0x20, 0x0C), (0x20, 0xF4)], loopOffset: 1);
        int ptHackbrett = AddPt([(0x82, 0x80), (0x24, 0x18), (0x24, 0xE8)], loopOffset: 1);
        int ptTheorbe = AddPt([(0x85, 0x00), (0x20, 0x10), (0x20, 0xF0)], loopOffset: 1);
        int ptDrehleier = AddPt([(0x81, 0x80), (0x1C, 0x0C), (0x1C, 0xF4)], loopOffset: 1);
        int ptChalumeau = AddPt([(0x88, 0x00), (0x28, 0x08), (0x28, 0xF8)], loopOffset: 1);
        int ptStrPad = AddPt([(0x83, 0x80), (0x20, 0x14), (0x20, 0xEC)], loopOffset: 1);
        int ptFrenchHorn = AddPt([(0x82, 0x80), (0x18, 0x10), (0x18, 0xF0)], loopOffset: 1);
        int ptEchoHarp = AddPt([(0x81, 0x50), (0x22, 0x0C), (0x22, 0xF4)], loopOffset: 1);
        int ptHornStr = AddPt([(0x82, 0x60), (0x1C, 0x0E), (0x1C, 0xF2)], loopOffset: 1);
        int ptStrConSord = AddPt([(0x83, 0x80), (0x20, 0x04), (0x20, 0xFC)], loopOffset: 1);
        int ptAccordion = AddPt([(0x82, 0x60), (0x20, 0x10), (0x20, 0xF0)], loopOffset: 1);
        int ptBellSilver = AddPt([(0x81, 0x20), (0x18, 0x08), (0x18, 0xF8)], loopOffset: 1);
        int ptGemshorn = AddPt([(0x87, 0xC0), (0x24, 0x04), (0x24, 0xFC)], loopOffset: 1);
        int ptPortativ = AddPt([(0x86, 0x40), (0x20, 0x06), (0x20, 0xFA)], loopOffset: 1);
        int ptShepherd = AddPt([(0x87, 0x00), (0x24, 0x06), (0x24, 0xFA)], loopOffset: 1);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1,  Name = "Holzfloete",       Ad = 0x1A, Sr = 0xE6, WtPtr = wtFlute1,     PtPtr = ptFlute1,     FtPtr = 0, StPtr = stVibFlute, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 2,  Name = "Traversfloete",    Ad = 0x1A, Sr = 0xF6, WtPtr = wtFlute2,     PtPtr = ptFlute2,     FtPtr = 0, StPtr = stVibFlute, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 3,  Name = "Fiedel/Violine",   Ad = 0x29, Sr = 0xC6, WtPtr = wtFiddle,     PtPtr = ptFiddle,     FtPtr = 0, StPtr = stVibBowed, VibDelay = 0x14, GateTimer = 0x81, FirstWave = 0xFF },
            new() { Id = 4,  Name = "Schalmei/Pommer",  Ad = 0x19, Sr = 0xB5, WtPtr = wtShawm,      PtPtr = ptShawm,      FtPtr = 0, StPtr = stVibTenor, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 5,  Name = "Viola da Gamba",   Ad = 0x28, Sr = 0xA6, WtPtr = wtGamba,      PtPtr = ptFiddle,     FtPtr = 0, StPtr = stVibTenor, VibDelay = 0x14, GateTimer = 0x81, FirstWave = 0xFF },
            new() { Id = 6,  Name = "Renaiss.-Laute",   Ad = 0x0A, Sr = 0x49, WtPtr = wtLute,       PtPtr = ptLute,       FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 7,  Name = "Konzert-Harfe",    Ad = 0x08, Sr = 0x3A, WtPtr = wtHarp,       PtPtr = ptHarp,       FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 8,  Name = "Cello/Bassgambe",  Ad = 0x19, Sr = 0xB6, WtPtr = wtCello,      PtPtr = ptCello,      FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x81, FirstWave = 0xFF },
            new() { Id = 9,  Name = "Dulzian/Bordun",   Ad = 0x18, Sr = 0x85, WtPtr = wtDulz,       PtPtr = ptDulz,       FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 10, Name = "Harfe+Fiedel",     Ad = 0x09, Sr = 0xC6, WtPtr = wtHrpVln,     PtPtr = ptFiddle,     FtPtr = 0, StPtr = stVibBowed, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 11, Name = "Laute+Floete",     Ad = 0x09, Sr = 0xD6, WtPtr = wtLutFlt,     PtPtr = ptFlute1,     FtPtr = 0, StPtr = stVibFlute, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 12, Name = "Holzbl.-Consort",  Ad = 0x19, Sr = 0xC6, WtPtr = wtConsort,    PtPtr = ptConsort,    FtPtr = 0, StPtr = stVibBowed, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 13, Name = "Krummhorn/Regal",  Ad = 0x09, Sr = 0xC5, WtPtr = wtKrumm,      PtPtr = ptKrumm,      FtPtr = 0, StPtr = stVibTenor, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 14, Name = "Virginal/Cembal",  Ad = 0x09, Sr = 0x89, WtPtr = wtVirginal,   PtPtr = ptVirginal,   FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 15, Name = "Psalter/Zither",   Ad = 0x09, Sr = 0x69, WtPtr = wtPsalter,    PtPtr = ptPsalter,    FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 16, Name = "Pizzicato/Gittr",  Ad = 0x08, Sr = 0x48, WtPtr = wtPizz,       PtPtr = ptLute,       FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 17, Name = "Positiv-Orgel",    Ad = 0x19, Sr = 0xE6, WtPtr = wtOrgan,      PtPtr = ptOrgan,      FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 18, Name = "Zink/Trompete",    Ad = 0x09, Sr = 0xC6, WtPtr = wtCornett,    PtPtr = ptCornett,    FtPtr = 0, StPtr = stVibTenor, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 19, Name = "Barockposaune",    Ad = 0x19, Sr = 0xB6, WtPtr = wtSackbut,    PtPtr = ptSackbut,    FtPtr = 0, StPtr = stVibTenor, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 20, Name = "Vokal-Cantus",     Ad = 0x24, Sr = 0xDA, WtPtr = wtChoir,      PtPtr = ptChoir,      FtPtr = 0, StPtr = stVibChoir, VibDelay = 0x18, GateTimer = 0x81, FirstWave = 0xFF },
            new() { Id = 21, Name = "Glocken/Bells",    Ad = 0x0B, Sr = 0x4B, WtPtr = wtBells,      PtPtr = ptFlute2,     FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 22, Name = "Sackpfeife/Leier", Ad = 0x09, Sr = 0xD5, WtPtr = wtBagpipe,    PtPtr = ptBagpipe,    FtPtr = 0, StPtr = stVibTenor, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 23, Name = "Pauke/Tabor",      Ad = 0x08, Sr = 0x48, WtPtr = wtTimpani,    PtPtr = ptFlute2,     FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 24, Name = "Orgel+Zink",       Ad = 0x09, Sr = 0xD6, WtPtr = wtOrgZink,    PtPtr = ptConsort,    FtPtr = 0, StPtr = stVibTenor, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 25, Name = "Hackbrett/Dulcim", Ad = 0x09, Sr = 0x69, WtPtr = wtHackbrett,  PtPtr = ptHackbrett,  FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 26, Name = "Theorbe/Basslaut", Ad = 0x09, Sr = 0x7A, WtPtr = wtTheorbe,    PtPtr = ptTheorbe,    FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 27, Name = "Drehleier/Schnar", Ad = 0x18, Sr = 0xC5, WtPtr = wtDrehleier,  PtPtr = ptDrehleier,  FtPtr = 0, StPtr = stVibTenor, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 28, Name = "Tamburin/Schell",  Ad = 0x04, Sr = 0x26, WtPtr = wtTambourine, PtPtr = 0,            FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 29, Name = "Chalumeau/Klarin", Ad = 0x19, Sr = 0xD6, WtPtr = wtChalumeau,  PtPtr = ptChalumeau,  FtPtr = 0, StPtr = stVibFlute, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 30, Name = "Floete+Gamba",     Ad = 0x19, Sr = 0xB6, WtPtr = wtLutFlt,     PtPtr = ptConsort,    FtPtr = 0, StPtr = stVibTenor, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 31, Name = "Floete+Chalume",   Ad = 0x19, Sr = 0xD6, WtPtr = wtConsort,    PtPtr = ptChalumeau,  FtPtr = 0, StPtr = stVibFlute, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 32, Name = "Streicher-Tutti",  Ad = 0x24, Sr = 0xBA, WtPtr = wtStreicher,  PtPtr = ptStreicher,  FtPtr = 0, StPtr = stVibBowed, VibDelay = 0x0C, GateTimer = 0x81, FirstWave = 0xFF },
            new() { Id = 33, Name = "Blechbl.-Tutti",   Ad = 0x19, Sr = 0xC6, WtPtr = wtCornett,    PtPtr = ptCornett,    FtPtr = 0, StPtr = stVibTenor, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 34, Name = "Doppellaute",      Ad = 0x0A, Sr = 0x79, WtPtr = wtHrpVln,     PtPtr = ptLute,       FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 35, Name = "Orchester-Bass",   Ad = 0x0A, Sr = 0xFA, WtPtr = wtTuttiBass,  PtPtr = ptTuttiBass,  FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 36, Name = "Tamb.+Bass",       Ad = 0x0A, Sr = 0xDA, WtPtr = wtTambBass,   PtPtr = ptBassFixed,  FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 37, Name = "Tamb.+Laute",      Ad = 0x0A, Sr = 0x89, WtPtr = wtTambLute,   PtPtr = ptLuteFixed,  FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 38, Name = "Pauke+Bass",       Ad = 0x0A, Sr = 0xFA, WtPtr = wtPaukeBass,  PtPtr = ptBassFixed,  FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 39, Name = "Echo-Harfe",       Ad = 0x03, Sr = 0x99, WtPtr = wtEchoHarp,   PtPtr = ptEchoHarp,   FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 40, Name = "Harfe+Streicher",  Ad = 0x09, Sr = 0xB6, WtPtr = wtHrpStr,     PtPtr = ptFiddle,     FtPtr = 0, StPtr = stVibBowed, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 41, Name = "Streicher-Pad",    Ad = 0x34, Sr = 0xBA, WtPtr = wtStrPad,     PtPtr = ptStrPad,     FtPtr = 0, StPtr = stVibBowed, VibDelay = 0x18, GateTimer = 0x81, FirstWave = 0xFF },
            new() { Id = 42, Name = "Celesta/Glocke",   Ad = 0x07, Sr = 0x2A, WtPtr = wtCelesta,    PtPtr = ptHarp,       FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 43, Name = "Waldhorn-Ensem",   Ad = 0x24, Sr = 0xBA, WtPtr = wtFrenchHorn, PtPtr = ptFrenchHorn, FtPtr = 0, StPtr = stVibTenor, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 44, Name = "Floete+Streich",   Ad = 0x19, Sr = 0xC6, WtPtr = wtFltStr,     PtPtr = ptFlute1,     FtPtr = 0, StPtr = stVibFlute, VibDelay = 0x10, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 45, Name = "Cembalo+Cello",    Ad = 0x09, Sr = 0xB6, WtPtr = wtCemCel,     PtPtr = ptCello,      FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 46, Name = "Snare/Trommel",    Ad = 0x04, Sr = 0x48, WtPtr = wtSnare,      PtPtr = ptFlute2,     FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 47, Name = "Becken/Cymbal",    Ad = 0x06, Sr = 0x69, WtPtr = wtCymbal,     PtPtr = ptFlute2,     FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 48, Name = "Trommel+Bass",     Ad = 0x0A, Sr = 0xBA, WtPtr = wtSnareBass,  PtPtr = ptBassFixed,  FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 49, Name = "Becken+Bass",      Ad = 0x0A, Sr = 0xBA, WtPtr = wtCymBass,    PtPtr = ptBassFixed,  FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 50, Name = "Horn+Streicher",   Ad = 0x24, Sr = 0xBA, WtPtr = wtHornStr,    PtPtr = ptHornStr,    FtPtr = 0, StPtr = stVibTenor, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 51, Name = "Streicher-Ged.",   Ad = 0x54, Sr = 0x89, WtPtr = wtStrConSord, PtPtr = ptStrConSord, FtPtr = 0, StPtr = stVibBowed, VibDelay = 0x18, GateTimer = 0x81, FirstWave = 0xFF },
            new() { Id = 52, Name = "Akkordeon",        Ad = 0x08, Sr = 0xD6, WtPtr = wtAccordion,  PtPtr = ptAccordion,  FtPtr = 0, StPtr = stVibTenor, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 53, Name = "Chor-Bordun",      Ad = 0x75, Sr = 0xEB, WtPtr = wtMoench,     PtPtr = 0,            FtPtr = 0, StPtr = stVibChoir, VibDelay = 0x18, GateTimer = 0x81, FirstWave = 0xFF },
            new() { Id = 54, Name = "Triangel/Glocke",  Ad = 0x0B, Sr = 0x1C, WtPtr = wtBellHigh,   PtPtr = ptBellSilver, FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 55, Name = "Kastagnetten",     Ad = 0x04, Sr = 0x16, WtPtr = wtCastanets,  PtPtr = ptFlute2,     FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 56, Name = "Gemshorn/Okar.",   Ad = 0x28, Sr = 0xD6, WtPtr = wtGemshorn,   PtPtr = ptGemshorn,   FtPtr = 0, StPtr = stVibFlute, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 57, Name = "Portativ-Orgel",   Ad = 0x08, Sr = 0xE5, WtPtr = wtPortativ,   PtPtr = ptPortativ,   FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 58, Name = "Floete+Trommel",   Ad = 0x09, Sr = 0xD6, WtPtr = wtPipeTabor,  PtPtr = ptFlute1,     FtPtr = 0, StPtr = stVibFlute, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 59, Name = "Zupf-Continuo",    Ad = 0x09, Sr = 0x69, WtPtr = wtZupfCont,   PtPtr = ptLute,       FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 60, Name = "Fiedel+Leier",     Ad = 0x18, Sr = 0xC6, WtPtr = wtGaukler,    PtPtr = ptDrehleier,  FtPtr = 0, StPtr = stVibBowed, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 61, Name = "Cornetto Muto",    Ad = 0x18, Sr = 0xC6, WtPtr = wtCornetMuto, PtPtr = ptCornett,    FtPtr = 0, StPtr = stVibTenor, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 62, Name = "Diskant-Gambe",    Ad = 0x19, Sr = 0xB6, WtPtr = wtGambaSolo,  PtPtr = ptFiddle,     FtPtr = 0, StPtr = stVibBowed, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 63, Name = "Bass-Krummhorn",   Ad = 0x08, Sr = 0xA5, WtPtr = wtKrummBass,  PtPtr = ptKrumm,      FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 64, Name = "Schellenkranz",    Ad = 0x04, Sr = 0x16, WtPtr = wtShaker,     PtPtr = 0,            FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 65, Name = "Chor+Streicher",   Ad = 0x34, Sr = 0xDA, WtPtr = wtChoirStr,   PtPtr = ptStreicher,  FtPtr = 0, StPtr = stVibChoir, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 66, Name = "Orgel+Posit.",     Ad = 0x19, Sr = 0xE6, WtPtr = wtOrganPlen,  PtPtr = ptOrgan,      FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 67, Name = "Pauke+Kastagn.",   Ad = 0x04, Sr = 0x28, WtPtr = wtPaukeCast,  PtPtr = ptFlute2,     FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 68, Name = "Hirtenfloete",     Ad = 0x19, Sr = 0xD6, WtPtr = wtShepherd,   PtPtr = ptShepherd,   FtPtr = 0, StPtr = stVibFlute, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 69, Name = "Glocke+Laute",     Ad = 0x08, Sr = 0x4A, WtPtr = wtGlockLut,   PtPtr = ptLute,       FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 70, Name = "Akkordeon+Trom.",  Ad = 0x08, Sr = 0xD6, WtPtr = wtTavern,     PtPtr = ptAccordion,  FtPtr = 0, StPtr = stVibTenor, VibDelay = 0x14, GateTimer = 0x02, FirstWave = 0x09 },
            new() { Id = 71, Name = "Symphonie-Bass",   Ad = 0x0A, Sr = 0xFA, WtPtr = wtSymphBass,  PtPtr = ptTuttiBass,  FtPtr = 0, StPtr = 0,          VibDelay = 0x00, GateTimer = 0x02, FirstWave = 0x09 },
        };

        foreach (var ins in instruments)
        {
            ins.IsPercussionTransient = GmPrograms.PercussionTransientInsts.Contains(ins.Id);
            ins.IsUnpitchedPerc = GmPrograms.UnpitchedPercInsts.Contains(ins.Id);
            ins.IsNonTransposable = GmPrograms.NonTransposableClassicInsts.Contains(ins.Id);
        }

        // Phase 4 PTBL & CPU Optimization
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
                    ins.PtPtr = AddPt([(ptL[p0Idx], ptR[p0Idx])]);
            }
        }

        // Assign Analog SID Filtertable programs by hierarchical role & instrument family
        HashSet<int> mutedLeads = [51];
        HashSet<int> consortLeads = [1, 2, 3, 5, 10, 11, 12, 20, 29, 30, 31, 40, 41, 44, 56, 57, 58, 62, 65, 68];
        HashSet<int> reedLeads = [4, 13, 22, 27, 52, 60, 70];
        HashSet<int> brassLeads = [18, 24, 33, 43, 50, 61];
        HashSet<int> tuttiLeads = [17, 21, 32, 66];

        for (int i = 0; i < instruments.Count; i++)
        {
            int idxIns = i + 1;
            var insD = instruments[i];
            if (mutedLeads.Contains(idxIns))
                insD.FtPtr = ftMutedPp;
            else if (consortLeads.Contains(idxIns))
                insD.FtPtr = ftWarmConsort;
            else if (reedLeads.Contains(idxIns))
                insD.FtPtr = ftReedNasal;
            else if (brassLeads.Contains(idxIns))
                insD.FtPtr = ftNobleBrass;
            else if (tuttiLeads.Contains(idxIns))
                insD.FtPtr = ftTuttiCathed;
            else
                insD.FtPtr = 0;

            if (msScale != 1.0 && insD.VibDelay > 0)
                insD.VibDelay = (byte)Math.Max(1, Math.Min(255, MusicMath.RoundToInt(insD.VibDelay * msScale)));
        }

        // Authentic Ensemble-Matched Strum & Consort Chords (72..N)
        var chordInstMap = new Dictionary<string, int>(StringComparer.Ordinal);
        int defChordStepF = Math.Max(2, Math.Min(64, MusicMath.RoundToInt(1.0 * msScale)));
        int chordAttTicks = Math.Max(1, Math.Min(4, MusicMath.RoundToInt(0.75 * msScale)));

        static void EmitHoldTicks(List<(int W, int R)> rowsList, int holdW, int nTicks)
        {
            int rem = nTicks;
            while (rem >= 2)
            {
                int dVal = Math.Min(0x0F, rem - 1);
                rowsList.Add((dVal, 0x80));
                rem -= (dVal + 1);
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
                speedPtr = stVibFlute;
                vibdelay = (byte)Math.Min(0xFF, Math.Max(1, MusicMath.RoundToInt(0x14 * msScale)));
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
                speedPtr = stVibBowed;
                vibdelay = (byte)Math.Min(0xFF, Math.Max(1, MusicMath.RoundToInt(0x10 * msScale)));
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
                    {
                        AppendChordTail(rows, 0x51, 0x41, d2v3, d2v3);
                    }
                    else
                    {
                        AppendChordStep(rows, 0x51, 0x41, d2v3, stepF);
                        rows.Add((0x41, dSust));
                    }
                }
                else
                {
                    if (dSust == d1)
                    {
                        AppendChordTail(rows, 0x51, 0x41, d1, d1);
                    }
                    else
                    {
                        AppendChordStep(rows, 0x51, 0x41, d1, stepF);
                        rows.Add((0x41, dSust));
                    }
                }
            }

            int wPtr = AddWt(rows, loopOffset: null);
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

        // Compact PTBL to remove any orphaned pulse entries created by the static-PW post-loop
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

        var fxPtrs = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["porta_med"] = stPortaMed,
            ["porta_fast"] = stPortaFast,
            ["porta_expr"] = stPortaExpr,
            ["detune"] = stDetune,
            ["vib_expr"] = stVibExpr,
            ["pt_consort"] = ptConsort,
        };

        return new SidTableBuildResult(instruments, tables, chordInstMap, fxPtrs);
    }

    public static InstrumentFamily GetInstrumentFamily(ISet<int> progsSet)
    {
        if (Overlaps(progsSet, GmPrograms.Violins, GmPrograms.Gambas, GmPrograms.Cellos, GmPrograms.Pizzicato))
            return InstrumentFamily.String;
        if (Overlaps(progsSet, GmPrograms.Organs, GmPrograms.Cornetts, GmPrograms.Sackbuts, GmPrograms.Choirs, GmPrograms.Bells, GmPrograms.HighBells, GmPrograms.Accordion))
            return InstrumentFamily.Organ;
        if (Overlaps(progsSet, GmPrograms.Lutes, GmPrograms.Harps, GmPrograms.Virginal, GmPrograms.Pianos, GmPrograms.Honky, GmPrograms.Psaltery, GmPrograms.Dulcimer, GmPrograms.BassLute))
            return InstrumentFamily.Pluck;
        return InstrumentFamily.Wind;
    }

    public static int MapProgsAndRoleToInst(
        ISet<int> progsSet,
        int chIdx,
        bool isSecondFlute = false,
        bool homogeneousEnsemble = false,
        bool isTutti = false,
        int noteVel = 100)
    {
        var origProgs = new HashSet<int>(progsSet);
        var nonPercProgs = new HashSet<int>(origProgs);
        nonPercProgs.ExceptWith(GmPrograms.AllPercProgs);

        if (nonPercProgs.Count == 0)
        {
            if (origProgs.Overlaps(GmPrograms.Timpani) &&
                Overlaps(origProgs, GmPrograms.Woodblock, GmPrograms.Tambourine, GmPrograms.Shaker))
                return 67;
            if (origProgs.Overlaps(GmPrograms.HighBells))
                return 54;
            if (origProgs.Overlaps(GmPrograms.Woodblock))
                return 55;
            if (origProgs.Overlaps(GmPrograms.Shaker))
                return 64;
            if (origProgs.Overlaps(GmPrograms.Timpani))
                return 23;
            if (origProgs.Overlaps(GmPrograms.Tambourine))
            {
                if (origProgs.Contains(118) || origProgs.Contains(GmPrograms.PercSnare))
                    return 46;
                if (origProgs.Contains(GmPrograms.PercCymbal))
                    return 47;
                return 28;
            }
        }
        else
        {
            progsSet = nonPercProgs;
        }

        if (homogeneousEnsemble)
        {
            int p0 = progsSet.Count > 0 ? progsSet.First() : 0;
            if (GmPrograms.Accordion.Contains(p0))
                return chIdx == 0 ? 52 : (chIdx == 1 ? 13 : 9);
            if (GmPrograms.Pianos.Contains(p0) || GmPrograms.Virginal.Contains(p0))
                return chIdx == 0 ? 14 : (chIdx == 1 ? 6 : 26);
            if (GmPrograms.Dulcimer.Contains(p0) || GmPrograms.Honky.Contains(p0) || GmPrograms.Psaltery.Contains(p0))
                return chIdx == 0 ? 25 : (chIdx == 1 ? 15 : 26);
            if (GmPrograms.Organs.Contains(p0) || GmPrograms.Krummhorn.Contains(p0))
                return chIdx == 0 ? 17 : (chIdx == 1 ? 13 : 9);
            if (GmPrograms.Choirs.Contains(p0))
                return chIdx == 0 ? 20 : (chIdx == 1 ? 2 : 53);
            if (GmPrograms.Cornetts.Contains(p0) || GmPrograms.Sackbuts.Contains(p0))
                return chIdx == 0 ? 18 : (chIdx == 1 ? 4 : 19);
            if (GmPrograms.Violins.Contains(p0) || GmPrograms.Gambas.Contains(p0) || GmPrograms.Cellos.Contains(p0))
                return chIdx == 0 ? 3 : (chIdx == 1 ? 5 : 8);
            if (GmPrograms.Lutes.Contains(p0))
                return chIdx == 0 ? 6 : (chIdx == 1 ? 7 : 26);
            if (GmPrograms.Harps.Contains(p0))
                return chIdx == 0 ? 7 : (chIdx == 1 ? 6 : 26);
            if (GmPrograms.Flutes.Contains(p0) || GmPrograms.Ocarina.Contains(p0))
                return chIdx == 0 ? 1 : (chIdx == 1 ? 2 : 9);
            if (GmPrograms.Shawms.Contains(p0) || GmPrograms.Chalumeau.Contains(p0))
                return chIdx == 0 ? 4 : (chIdx == 1 ? 29 : 9);

            if (chIdx == 0)
                return progsSet.Count > 1 ? 11 : 1;
            if (chIdx == 1)
                return 6;
            return 9;
        }

        bool hasAccordion = progsSet.Overlaps(GmPrograms.Accordion);
        bool hasOcarina = progsSet.Overlaps(GmPrograms.Ocarina);
        bool hasHighBell = origProgs.Overlaps(GmPrograms.HighBells);
        bool hasPiano = progsSet.Overlaps(GmPrograms.Pianos);
        bool hasHonky = progsSet.Overlaps(GmPrograms.Honky);
        bool hasVirginal = progsSet.Overlaps(GmPrograms.Virginal);
        bool hasBells = origProgs.Overlaps(GmPrograms.Bells);
        bool hasDulcimer = progsSet.Overlaps(GmPrograms.Dulcimer);
        bool hasOrgan = progsSet.Overlaps(GmPrograms.Organs);
        bool hasKrumm = progsSet.Overlaps(GmPrograms.Krummhorn);
        bool hasLute = progsSet.Overlaps(GmPrograms.Lutes);
        bool hasPsalter = progsSet.Overlaps(GmPrograms.Psaltery);
        bool hasBassLute = progsSet.Overlaps(GmPrograms.BassLute);
        bool hasPizz = progsSet.Overlaps(GmPrograms.Pizzicato);
        bool hasViolin = progsSet.Overlaps(GmPrograms.Violins);
        bool hasGamba = progsSet.Overlaps(GmPrograms.Gambas);
        bool hasCello = progsSet.Overlaps(GmPrograms.Cellos);
        bool hasHarp = progsSet.Overlaps(GmPrograms.Harps);
        bool hasTimpani = origProgs.Overlaps(GmPrograms.Timpani);
        bool hasChoir = progsSet.Overlaps(GmPrograms.Choirs);
        bool hasCornett = progsSet.Overlaps(GmPrograms.Cornetts);
        bool hasSackbut = progsSet.Overlaps(GmPrograms.Sackbuts);
        bool hasDulz = progsSet.Overlaps(GmPrograms.Dulzian);
        bool hasShawm = progsSet.Overlaps(GmPrograms.Shawms);
        bool hasChalumeau = progsSet.Overlaps(GmPrograms.Chalumeau);
        bool hasFlute = progsSet.Overlaps(GmPrograms.Flutes);
        bool hasBagpipe = progsSet.Overlaps(GmPrograms.Bagpipes);
        bool hasHurdy = progsSet.Overlaps(GmPrograms.HurdyGurdy);
        bool hasTambour = origProgs.Overlaps(GmPrograms.Tambourine) || origProgs.Overlaps(GmPrograms.Shaker);

        if (origProgs.Count >= 2)
        {
            if (hasAccordion && hasTimpani)
                return 70;
            if (hasChoir && (hasViolin || hasGamba))
                return 65;
            if (hasFlute && (hasTimpani || hasTambour))
                return 58;
            if ((hasLute || hasHarp) && (hasBassLute || hasCello) && chIdx < 2)
                return 59;
            if ((hasHurdy || progsSet.Contains(110)) && (hasViolin || progsSet.Contains(40)))
                return 60;
            if (progsSet.Contains(19) && (progsSet.Contains(16) || progsSet.Contains(17)))
                return 66;
            if ((hasHarp || hasPiano) && (progsSet.Contains(48) || progsSet.Contains(49)))
                return 40;
            if ((hasHarp || hasLute || hasVirginal || hasPsalter || hasDulcimer || hasPiano) && (hasViolin || hasGamba))
                return 10;
            if ((hasLute || hasHarp || hasVirginal || hasPsalter || hasDulcimer || hasPiano) && hasFlute)
                return 11;
            if (hasFlute && (progsSet.Contains(48) || progsSet.Contains(49)))
                return 44;
            if (hasFlute && (hasGamba || hasViolin))
                return 30;
            if (hasFlute && (hasChalumeau || hasShawm || hasKrumm))
                return 31;
            if ((hasViolin || hasGamba) && hasCello)
                return 32;
            if ((progsSet.Contains(48) && progsSet.Contains(60)) ||
                (progsSet.Contains(49) && progsSet.Contains(60)) ||
                (hasViolin && hasSackbut && !hasOrgan && !hasCornett))
                return noteVel <= 52 ? (chIdx == 1 ? 43 : 51) : 50;
            if ((hasCornett || hasOrgan) && hasSackbut)
                return 33;
            if ((hasLute || hasVirginal) && hasHarp)
                return 34;
            if (hasOrgan && hasCornett)
                return 24;
            if ((hasVirginal || hasPiano) && hasCello)
                return 45;
            if (((hasHarp || hasLute) && (hasCello || hasBassLute)) || ((hasVirginal || hasPiano) && hasBassLute))
            {
                if (chIdx == 2)
                    return 26;
            }
            if ((hasCello || hasBassLute) && hasDulz && chIdx == 2)
                return (isTutti || hasTimpani) ? 71 : 35;
            if ((hasBells || hasHighBell) && (hasLute || hasHarp))
                return 69;
        }

        if (hasAccordion)
            return 52;
        if (hasOcarina)
            return 56;
        if (hasFlute)
        {
            if (progsSet.Contains(75) || progsSet.Contains(77))
                return 68;
            if (progsSet.Contains(73))
                return 2;
            if (progsSet.Contains(72) || progsSet.Contains(74))
                return 1;
            return (isSecondFlute || chIdx > 0) ? 2 : 1;
        }

        if (hasHurdy)
            return 27;
        if (hasBagpipe)
            return 22;

        if (hasChalumeau)
            return 29;
        if (hasShawm)
            return 4;
        if (hasKrumm)
            return chIdx == 2 ? 63 : 13;
        if (progsSet.Contains(58) && !(progsSet.Contains(66) || progsSet.Contains(67) || progsSet.Contains(70)))
            return chIdx < 2 ? 19 : (isTutti ? (hasTimpani ? 71 : 35) : 8);
        if (hasDulz || progsSet.Contains(70))
        {
            if (isTutti && chIdx == 2)
                return hasTimpani ? 71 : 35;
            return 9;
        }

        if (hasViolin)
        {
            if (progsSet.Contains(48) || progsSet.Contains(49))
            {
                if (chIdx == 2)
                    return hasTimpani ? 71 : (isTutti ? 35 : 8);
                if (noteVel <= 55)
                    return 51;
                if (isTutti && noteVel >= 90 && chIdx == 0)
                    return 32;
                return 41;
            }
            return 3;
        }
        if (hasGamba)
            return chIdx == 0 ? 62 : 5;
        if (hasCello)
        {
            if (progsSet.Contains(43) && isTutti && chIdx == 2)
                return hasTimpani ? 71 : 35;
            return 8;
        }

        if (progsSet.Contains(59))
            return chIdx == 0 ? 61 : 4;
        if (progsSet.Contains(60))
            return 43;
        if (hasCornett)
        {
            if (noteVel <= 58 && chIdx == 0)
                return 61;
            return chIdx == 2 ? 19 : 18;
        }
        if (hasSackbut)
            return 19;

        if (hasOrgan)
        {
            if ((progsSet.Contains(16) || noteVel <= 60) && !progsSet.Contains(19) && chIdx < 2)
                return 57;
            return chIdx < 2 ? 17 : 9;
        }
        if (hasChoir)
            return chIdx == 2 ? 53 : 20;
        if (hasBells)
        {
            if (progsSet.Contains(8) || progsSet.Contains(9) || progsSet.Contains(10) || progsSet.Contains(11))
                return 42;
            return 21;
        }

        if (hasDulcimer || hasHonky)
            return 25;
        if (hasVirginal || hasPiano)
            return chIdx == 0 ? 14 : (chIdx == 1 ? 6 : 26);
        if (hasPsalter)
            return 15;
        if (hasBassLute)
            return 26;
        if (hasLute)
            return 6;
        if (hasHarp)
            return 7;
        if (hasPizz)
            return 16;

        return chIdx == 0 ? 1 : (chIdx == 1 ? 5 : 8);
    }

    public static string MakeGt2SafeSngPath(string sngPath)
    {
        string outDir = Path.GetDirectoryName(Path.GetFullPath(sngPath)) ?? "";
        string baseName = Path.GetFileName(sngPath);
        string stem = Path.GetFileNameWithoutExtension(baseName);
        string ext = Path.GetExtension(baseName);
        if (string.IsNullOrEmpty(ext))
            ext = ".sng";

        Encoding cp1252 = Encoding.GetEncoding(1252);
        if (cp1252.GetByteCount(stem + ext) <= 56)
            return sngPath;

        byte[] hashBytes = MD5.HashData(Encoding.UTF8.GetBytes(stem));
        string h4 = Convert.ToHexStringLower(hashBytes)[..4];
        string prefix = stem.Length > 46 ? stem[..46] : stem;
        string newStem = prefix.TrimEnd(' ', '_', '-', '.') + "_" + h4;
        return Path.Combine(outDir, newStem + ext);
    }

    private static bool Overlaps(ISet<int> set, params HashSet<int>[] groups)
    {
        foreach (var g in groups)
        {
            if (set.Overlaps(g))
                return true;
        }
        return false;
    }
}
