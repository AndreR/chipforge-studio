using System.Security.Cryptography;
using System.Text;

namespace ChipForge.Core;

public sealed record ChordSpec(IReadOnlyList<int> Intervals, InstrumentFamily Family = InstrumentFamily.Pluck, int? StepFrames = null);

public sealed record SidTableBuildResult(
    List<InstrumentDef> Instruments,
    SongTables Tables,
    Dictionary<string, int> ChordInstMap,
    Dictionary<string, int> FxPtrs);

public static partial class SidTables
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
        bool is6581 = DualSid.Is6581(sidModel);
        var state = new TableBuilderState(is6581, multispeed);

        Dictionary<string, int> stPtrs = BuildClassicSpeedEntries(state);
        Dictionary<FilterRole, int> ftPtrs = BuildClassicFilterPrograms(state);
        List<InstrumentDef> instruments = BuildClassicInstruments(state, stPtrs, ftPtrs, out int ptConsort);
        Dictionary<string, int> chordInstMap = BuildChordInstruments(state, chordSpecs, instruments, stPtrs, ptConsort);

        CompactPulseTable(state.Tables, instruments, ref ptConsort);

        var fxPtrs = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["porta_med"] = stPtrs["porta_med"],
            ["porta_fast"] = stPtrs["porta_fast"],
            ["porta_expr"] = stPtrs["porta_expr"],
            ["detune"] = stPtrs["detune"],
            ["vib_expr"] = stPtrs["vib_expr"],
            ["pt_consort"] = ptConsort,
        };

        return new SidTableBuildResult(instruments, state.Tables, chordInstMap, fxPtrs);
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
