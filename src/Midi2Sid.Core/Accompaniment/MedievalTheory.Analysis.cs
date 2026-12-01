namespace Midi2Sid.Core.Accompaniment;

public sealed record MeterAndKeyInfo(
    int BarRows,
    int BeatRows,
    int NumBeats,
    bool IsTriple,
    bool IsCompoundDuple,
    int TsNum,
    int TsDen,
    int? KsSf,
    int? KsMi
);

public sealed record FictaProfile(
    bool HasBMolle,
    int B6Pc,
    int Nat6Pc
);

public sealed record MedievalModeInfo(
    int Finalis,
    string ModeName,
    int[] ScalePcs,
    FictaProfile Ficta
);

internal sealed class BarInfo
{
    public int MStart { get; init; }
    public int MEnd { get; init; }
    public List<QuantizedEvent> MLead { get; init; } = [];
    public List<QuantizedEvent> MOther { get; init; } = [];
    public QuantizedEvent? LastM { get; init; }
    public int CadSpanStart { get; init; }
    public List<QuantizedEvent> NextM { get; init; } = [];
    public int GapAfter { get; init; }
    public bool IsCadence { get; init; }
    public bool IsOuvert { get; init; }
    public int CadPc { get; init; }
    public int PhraseIdx { get; init; }
    public int BarInPhrase { get; init; }
}

/// <summary>
/// 1364 Late-Medieval (Ars Nova / Trecento / Hanseatic) music theory, modal detection,
/// counterpoint scoring, cadence synthesis, Multi-SID consort expansion, and strophe arrangement.
/// </summary>
public static partial class MedievalTheory
{
    public static readonly IReadOnlyDictionary<string, int[]> MedievalModes =
        new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["dorian"] = [0, 2, 3, 5, 7, 9, 10],
            ["phrygian"] = [0, 1, 3, 5, 7, 8, 10],
            ["lydian"] = [0, 2, 4, 6, 7, 9, 11],
            ["mixolydian"] = [0, 2, 4, 5, 7, 9, 10],
            ["aeolian"] = [0, 2, 3, 5, 7, 8, 10],
            ["ionian"] = [0, 2, 4, 5, 7, 9, 11],
        };

    public static readonly string[] SacredKeywords =
    [
        "mariam", "ave_maria", "salve", "kyrie", "gloria", "credo", "sanctus", "agnus",
        "benedicamus", "motet", "choral", "liturg", "psalm", "hymn", "vesper", "requiem",
        "organum", "gradual", "imperayritz", "o_virgo", "lauda", "magnificat",
    ];

    public static readonly string[] SereneKeywords =
    [
        .. SacredKeywords,
        "lullaby", "nocturne", "adagio", "largo", "berceuse",
    ];

    public static readonly string[] DanceKeywords =
    [
        "estampie", "saltarello", "ductia", "dance", "tanz", "branle", "bransle",
        "tourdion", "galliard", "pavane", "rotta", "troto", "stella", "jig",
    ];

    public static string GetInstrumentFamily(HashSet<int> progsSet)
    {
        if (progsSet.Overlaps(GmPrograms.Violins) || progsSet.Overlaps(GmPrograms.Gambas)
            || progsSet.Overlaps(GmPrograms.Cellos) || progsSet.Overlaps(GmPrograms.Pizzicato))
            return "string";

        if (progsSet.Overlaps(GmPrograms.Organs) || progsSet.Overlaps(GmPrograms.Cornetts)
            || progsSet.Overlaps(GmPrograms.Sackbuts) || progsSet.Overlaps(GmPrograms.Choirs)
            || progsSet.Overlaps(GmPrograms.Bells) || progsSet.Overlaps(GmPrograms.HighBells)
            || progsSet.Overlaps(GmPrograms.Accordion))
            return "organ";

        if (progsSet.Overlaps(GmPrograms.Lutes) || progsSet.Overlaps(GmPrograms.Harps)
            || progsSet.Overlaps(GmPrograms.Virginal) || progsSet.Overlaps(GmPrograms.Pianos)
            || progsSet.Overlaps(GmPrograms.Honky) || progsSet.Overlaps(GmPrograms.Psaltery)
            || progsSet.Overlaps(GmPrograms.Dulcimer) || progsSet.Overlaps(GmPrograms.BassLute))
            return "pluck";

        return "wind";
    }

    private static bool IsTruthyExtra(QuantizedEvent ev, string key) =>
        ev.Extra.TryGetValue(key, out object? val) && val is true;

    private static bool IsSynthAccompany(QuantizedEvent ev) =>
        ev.IsAccompaniment || IsTruthyExtra(ev, "is_synth_accompany");

    private static bool IsLockCh(QuantizedEvent ev) =>
        ev.LockCh is not null && ev.LockCh != 0;

    private static HashSet<int> EffectiveProgs(QuantizedEvent ev) =>
        ev.Progs.Count > 0 ? ev.Progs : [ev.Prog];

    public static MeterAndKeyInfo ExtractMeterAndKey(
        MidiMetadata? midiMeta,
        string? midiPath,
        IReadOnlyList<QuantizedEvent> quantizedEvents,
        int division,
        int grid)
    {
        int tsNum = 4, tsDen = 4;
        bool hasExplicitTs = false;
        int? ksSf = null;
        int? ksMi = null;

        if (midiMeta is not null)
        {
            tsNum = midiMeta.TimeSig.Num;
            tsDen = midiMeta.TimeSig.Den;
            hasExplicitTs = midiMeta.HasExplicitTs;
            if (midiMeta.KeySig is { } ks)
            {
                ksSf = ks.Sf;
                ksMi = ks.Mi;
            }
        }
        else if (!string.IsNullOrEmpty(midiPath) && File.Exists(midiPath))
        {
            try
            {
                byte[] raw = File.ReadAllBytes(midiPath);
                bool foundTs = false;
                for (int i = 0; i < raw.Length - 6; i++)
                {
                    if (raw[i] == 0xFF && raw[i + 1] == 0x58 && raw[i + 2] == 0x04 && !foundTs)
                    {
                        tsNum = Math.Max(1, (int)raw[i + 3]);
                        tsDen = 1 << Math.Min(6, (int)raw[i + 4]);
                        foundTs = true;
                        hasExplicitTs = true;
                    }
                    else if (raw[i] == 0xFF && raw[i + 1] == 0x59 && raw[i + 2] == 0x02 && ksSf is null)
                    {
                        ksSf = (sbyte)raw[i + 3];
                        ksMi = raw[i + 4];
                    }
                    if (foundTs && ksSf is not null)
                        break;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        int barTicks = division * 4 * tsNum / Math.Max(1, tsDen);
        int barRows = Math.Max(4, MusicMath.RoundToInt(barTicks / (double)Math.Max(1, grid)));
        if (barRows > 32 && barRows % 2 == 0)
            barRows /= 2;

        if (!hasExplicitTs && quantizedEvents.Count > 0)
        {
            int maxR = quantizedEvents.Max(e => e.R1);
            double NormMeterScore(int k)
            {
                int nSlots = Math.Max(1, (maxR + k - 1) / k);
                int sum = 0;
                foreach (var e in quantizedEvents)
                {
                    if (MusicMath.Mod(e.R0, k) == 0)
                        sum += e.R1 - e.R0;
                }
                return sum / (double)nSlots;
            }

            double m12 = NormMeterScore(12);
            double m16 = NormMeterScore(16);
            double m18 = NormMeterScore(18);
            double m24 = NormMeterScore(24);
            int div6 = Math.Max(1, MusicMath.FloorDiv(division, 6));

            if (barRows == 24)
            {
                if (grid == div6 && m18 > m24 * 1.20)
                    barRows = 18;
                else if (m12 > m24 * 1.25 && m12 > m16 * 1.25)
                    barRows = 12;
            }
            else if (barRows is not (6 or 8 or 9 or 12 or 16 or 18 or 24 or 32) || (tsNum == 4 && tsDen == 4))
            {
                if (grid == div6 && m18 > m16 * 1.15 && m18 > m24 * 1.10)
                    barRows = 18;
                else if (tsNum == 4 && tsDen == 4 && m12 > m16 * 1.30 && m12 > m24 * 1.30)
                    barRows = 12;
                else if (m24 > m16 * 1.20)
                    barRows = 24;
                else if (barRows is not (6 or 8 or 9 or 12 or 16 or 18 or 24 or 32))
                    barRows = 16;
            }
        }

        bool isCompoundDuple = (tsNum is 6 or 12 && tsDen == 8) || (tsNum == 6 && tsDen == 4);
        bool isTriple;
        int numBeats;
        int beatRows;

        if (isCompoundDuple)
        {
            isTriple = false;
            numBeats = (tsNum == 12 && barRows % 4 == 0) ? 4 : 2;
            beatRows = Math.Max(2, barRows / numBeats);
        }
        else if ((tsNum is 3 or 9 && tsDen is 2 or 4 or 8) || (!hasExplicitTs && barRows is 9 or 12 or 18))
        {
            isTriple = true;
            numBeats = 3;
            beatRows = Math.Max(2, barRows / 3);
        }
        else if (tsNum is 5 or 7)
        {
            isTriple = false;
            numBeats = (barRows % tsNum == 0 && barRows / tsNum >= 2) ? tsNum : (tsNum == 7 ? 3 : 2);
            beatRows = Math.Max(2, barRows / numBeats);
        }
        else
        {
            isTriple = false;
            numBeats = (barRows >= 24 && barRows % 4 == 0) ? 4 : 2;
            beatRows = Math.Max(2, barRows / numBeats);
        }

        return new MeterAndKeyInfo(barRows, beatRows, numBeats, isTriple, isCompoundDuple, tsNum, tsDen, ksSf, ksMi);
    }

    public static int DetectPickupRows(
        IReadOnlyList<QuantizedEvent> quantizedEvents,
        MidiMetadata? midiMeta,
        int division,
        int grid,
        int barRows,
        int tsNum,
        int tsDen,
        int firstR0)
    {
        if (quantizedEvents.Count == 0 || barRows <= 2)
            return 0;

        int barTicks = division * 4 * tsNum / Math.Max(1, tsDen);
        if (barTicks <= 0)
            return 0;

        double minTVal = midiMeta is not null
            ? midiMeta.MinTick
            : quantizedEvents.Min(e => e.RawStk);

        double remT = minTVal % barTicks;
        if (remT < 0) remT += barTicks;
        if (remT == 0.0)
            return 0;

        int cand = MusicMath.RoundToInt((barTicks - remT) / (double)Math.Max(1, grid));
        if (cand <= 0 || cand >= barRows)
            return 0;

        int wShifted = 0, wOrig = 0;
        foreach (var e in quantizedEvents)
        {
            int w = 1 + Math.Max(0, e.R1 - e.R0);
            if (MusicMath.Mod(e.R0 - firstR0 - cand, barRows) == 0)
                wShifted += w;
            if (MusicMath.Mod(e.R0 - firstR0, barRows) == 0)
                wOrig += w;
        }

        if (wShifted > 0 && wShifted >= wOrig * 0.80)
            return cand;
        return 0;
    }

    public static MedievalModeInfo DetectMedievalMode(
        IReadOnlyList<QuantizedEvent> quantizedEvents,
        IReadOnlyList<QuantizedEvent> leadEvs,
        int? ksSf = null,
        int? ksMi = null,
        int beatRows = 8)
    {
        int maxR1 = quantizedEvents.Max(e => e.R1);
        int winStart = maxR1 - Math.Max(2, beatRows / 2);
        var endEvs = quantizedEvents.Where(e => e.R1 >= winStart).ToList();
        if (endEvs.Count == 0)
            endEvs = [.. quantizedEvents];

        int? leadLastPc = leadEvs.Count > 0 ? MusicMath.Mod(leadEvs[^1].Pitch, 12) : null;
        int minEndP = endEvs.Min(e => e.Pitch);

        var finalisEv = endEvs
            .OrderBy(x => (x.R1 - x.R0) >= 2 ? 0 : 1)
            .ThenBy(x => (leadLastPc is int lpc && MusicMath.Mod(x.Pitch, 12) == lpc && x.Pitch <= minEndP + 12) ? 0 : 1)
            .ThenBy(x => x.Pitch)
            .ThenBy(x => -(x.R1 - x.R0))
            .First();

        int finalis = MusicMath.Mod(finalisEv.Pitch, 12);

        var pcWeights = new Dictionary<int, int>();
        int totW = 0;
        foreach (var e in quantizedEvents)
        {
            int pc = MusicMath.Mod(e.Pitch, 12);
            int w = Math.Max(1, e.R1 - e.R0);
            pcWeights[pc] = pcWeights.GetValueOrDefault(pc) + w;
            totW += w;
        }
        totW = Math.Max(1, totW);

        int b6Pc = MusicMath.Mod(finalis + 8, 12);
        int nat6Pc = MusicMath.Mod(finalis + 9, 12);
        int deg5Pc = MusicMath.Mod(finalis + 7, 12);
        int sharp7Pc = MusicMath.Mod(finalis + 11, 12);

        int unaNotaW = 0;
        int cadSharp7W = 0;
        for (int idxL = 0; idxL < leadEvs.Count; idxL++)
        {
            var le = leadEvs[idxL];
            int lPc = MusicMath.Mod(le.Pitch, 12);
            int lW = Math.Max(1, le.R1 - le.R0);
            if (lPc == b6Pc && idxL > 0 && idxL < leadEvs.Count - 1)
            {
                if (MusicMath.Mod(leadEvs[idxL - 1].Pitch, 12) == deg5Pc
                    && MusicMath.Mod(leadEvs[idxL + 1].Pitch, 12) == deg5Pc)
                {
                    unaNotaW += lW;
                }
            }
            else if (lPc == sharp7Pc && idxL + 1 < leadEvs.Count)
            {
                if (MusicMath.Mod(leadEvs[idxL + 1].Pitch, 12) == finalis)
                    cadSharp7W += lW;
            }
        }

        HashSet<int> ksPcs = [];
        if (ksSf is >= -7 and <= 7)
        {
            int tonicPc = MusicMath.Mod(ksSf.Value * 7, 12);
            foreach (int iv in new[] { 0, 2, 4, 5, 7, 9, 11 })
                ksPcs.Add(MusicMath.Mod(tonicPc + iv, 12));
        }

        string bestMode = "dorian";
        double bestSc = -1e9;
        foreach (var (mName, ivs) in MedievalModes)
        {
            var mPcs = ivs.Select(iv => MusicMath.Mod(finalis + iv, 12)).ToHashSet();
            double inW = 0, outW = 0;
            foreach (var (pc, w) in pcWeights)
            {
                if (mPcs.Contains(pc)) inW += w;
                else outW += w;
            }

            if (mName is "dorian" or "mixolydian")
            {
                double fictaExc = Math.Min(outW, unaNotaW + cadSharp7W);
                outW -= fictaExc;
            }

            double ksBonus = (ksPcs.Count > 0 && mPcs.SetEquals(ksPcs)) ? 0.04 * totW : 0.0;
            double miBonus = 0.0;
            if (ksMi == 1 && mName is "dorian" or "aeolian" or "phrygian")
                miBonus = 0.02 * totW;
            else if (ksMi == 0 && mName is "ionian" or "mixolydian" or "lydian")
                miBonus = 0.02 * totW;

            double histTie = mName == "dorian"
                ? 0.005 * totW
                : (mName is "mixolydian" or "phrygian" ? 0.003 * totW : 0.0);

            double sc = inW - 1.5 * outW + ksBonus + miBonus + histTie;
            if (sc > bestSc)
            {
                bestSc = sc;
                bestMode = mName;
            }
        }

        int[] coreScalePcs = MedievalModes[bestMode]
            .Select(iv => MusicMath.Mod(finalis + iv, 12))
            .OrderBy(pc => pc)
            .ToArray();

        bool hasBMolle =
            bestMode is "phrygian" or "aeolian"
            || unaNotaW > 0
            || (ksSf is not null && ksSf < 0)
            || (bestMode is "dorian" or "mixolydian" or "lydian" && pcWeights.GetValueOrDefault(b6Pc) > 0);

        return new MedievalModeInfo(finalis, bestMode, coreScalePcs, new FictaProfile(hasBMolle, b6Pc, nat6Pc));
    }

    public static string SelectAutoStyle(AccompanimentContext context)
    {
        var melEvs = context.Events.Where(e => !GmPrograms.AllPercProgs.Contains(e.Prog)).ToList();
        if (melEvs.Count == 0)
            return "discantus";

        var rowCounts = new int[Math.Max(1, context.TotalRows)];
        foreach (var ev in melEvs)
        {
            int end = Math.Min(context.TotalRows, ev.R1);
            for (int r = Math.Max(0, ev.R0); r < end; r++)
                rowCounts[r]++;
        }

        int activeRows = rowCounts.Count(rc => rc > 0);
        double monoRatio = rowCounts.Count(rc => rc == 1) / (double)Math.Max(1, activeRows);

        var meter = ExtractMeterAndKey(context.Metadata, context.MidiPath, melEvs, context.Division, context.Grid);

        var allProgs = new HashSet<int>();
        foreach (var e in melEvs)
            allProgs.UnionWith(EffectiveProgs(e));

        string baseName = Path.GetFileName(context.MidiPath ?? string.Empty).ToLowerInvariant();
        bool isBowed = allProgs.Overlaps(GmPrograms.Violins) || allProgs.Overlaps(GmPrograms.Gambas) || allProgs.Overlaps(GmPrograms.Cellos);
        bool isOrgan = allProgs.Overlaps(GmPrograms.Organs) || allProgs.Overlaps(GmPrograms.Choirs);
        bool isDrone = allProgs.Overlaps(GmPrograms.Bagpipes) || allProgs.Overlaps(GmPrograms.HurdyGurdy);
        bool isSacredName = SacredKeywords.Any(k => baseName.Contains(k, StringComparison.Ordinal));
        bool isDanceName = DanceKeywords.Any(k => baseName.Contains(k, StringComparison.Ordinal));

        double pieceBpm = context.Metadata.Bpm > 0 ? context.Metadata.Bpm : 100.0;

        if (isDrone)
            return "bordun";
        if (isSacredName || (isOrgan && !isDanceName && !(meter.IsCompoundDuple && pieceBpm >= 115.0)))
            return "organum";
        if (isDanceName || meter.IsCompoundDuple)
            return "estampie";
        if (isBowed && monoRatio >= 0.85)
            return "bordun";
        return "discantus";
    }
}
