using System.Buffers.Binary;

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
public static class MedievalTheory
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
        int barRows = Math.Max(4, PyMath.RoundToInt(barTicks / (double)Math.Max(1, grid)));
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
                    if (PyMath.Mod(e.R0, k) == 0)
                        sum += e.R1 - e.R0;
                }
                return sum / (double)nSlots;
            }

            double m12 = NormMeterScore(12);
            double m16 = NormMeterScore(16);
            double m18 = NormMeterScore(18);
            double m24 = NormMeterScore(24);
            int div6 = Math.Max(1, PyMath.FloorDiv(division, 6));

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

        int cand = PyMath.RoundToInt((barTicks - remT) / (double)Math.Max(1, grid));
        if (cand <= 0 || cand >= barRows)
            return 0;

        int wShifted = 0, wOrig = 0;
        foreach (var e in quantizedEvents)
        {
            int w = 1 + Math.Max(0, e.R1 - e.R0);
            if (PyMath.Mod(e.R0 - firstR0 - cand, barRows) == 0)
                wShifted += w;
            if (PyMath.Mod(e.R0 - firstR0, barRows) == 0)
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

        int? leadLastPc = leadEvs.Count > 0 ? PyMath.Mod(leadEvs[^1].Pitch, 12) : null;
        int minEndP = endEvs.Min(e => e.Pitch);

        var finalisEv = endEvs
            .OrderBy(x => (x.R1 - x.R0) >= 2 ? 0 : 1)
            .ThenBy(x => (leadLastPc is int lpc && PyMath.Mod(x.Pitch, 12) == lpc && x.Pitch <= minEndP + 12) ? 0 : 1)
            .ThenBy(x => x.Pitch)
            .ThenBy(x => -(x.R1 - x.R0))
            .First();

        int finalis = PyMath.Mod(finalisEv.Pitch, 12);

        var pcWeights = new Dictionary<int, int>();
        int totW = 0;
        foreach (var e in quantizedEvents)
        {
            int pc = PyMath.Mod(e.Pitch, 12);
            int w = Math.Max(1, e.R1 - e.R0);
            pcWeights[pc] = pcWeights.GetValueOrDefault(pc) + w;
            totW += w;
        }
        totW = Math.Max(1, totW);

        int b6Pc = PyMath.Mod(finalis + 8, 12);
        int nat6Pc = PyMath.Mod(finalis + 9, 12);
        int deg5Pc = PyMath.Mod(finalis + 7, 12);
        int sharp7Pc = PyMath.Mod(finalis + 11, 12);

        int unaNotaW = 0;
        int cadSharp7W = 0;
        for (int idxL = 0; idxL < leadEvs.Count; idxL++)
        {
            var le = leadEvs[idxL];
            int lPc = PyMath.Mod(le.Pitch, 12);
            int lW = Math.Max(1, le.R1 - le.R0);
            if (lPc == b6Pc && idxL > 0 && idxL < leadEvs.Count - 1)
            {
                if (PyMath.Mod(leadEvs[idxL - 1].Pitch, 12) == deg5Pc
                    && PyMath.Mod(leadEvs[idxL + 1].Pitch, 12) == deg5Pc)
                {
                    unaNotaW += lW;
                }
            }
            else if (lPc == sharp7Pc && idxL + 1 < leadEvs.Count)
            {
                if (PyMath.Mod(leadEvs[idxL + 1].Pitch, 12) == finalis)
                    cadSharp7W += lW;
            }
        }

        HashSet<int> ksPcs = [];
        if (ksSf is >= -7 and <= 7)
        {
            int tonicPc = PyMath.Mod(ksSf.Value * 7, 12);
            foreach (int iv in new[] { 0, 2, 4, 5, 7, 9, 11 })
                ksPcs.Add(PyMath.Mod(tonicPc + iv, 12));
        }

        string bestMode = "dorian";
        double bestSc = -1e9;
        foreach (var (mName, ivs) in MedievalModes)
        {
            var mPcs = ivs.Select(iv => PyMath.Mod(finalis + iv, 12)).ToHashSet();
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
            .Select(iv => PyMath.Mod(finalis + iv, 12))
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

    public static (List<QuantizedEvent> Events, string ResolvedStyle) GenerateMedievalAccompaniment(
        IReadOnlyList<QuantizedEvent> quantizedEvents,
        int totalRows,
        int division = 480,
        int grid = 120,
        string? midiPath = null,
        bool force = false,
        string style = "auto",
        MidiMetadata? midiMeta = null,
        int numSids = 1)
    {
        if (quantizedEvents.Count == 0)
            return ([.. quantizedEvents.Select(e => e.Clone())], "discantus");

        var percEvs = quantizedEvents.Where(e => GmPrograms.AllPercProgs.Contains(e.Prog)).Select(e => e.Clone()).ToList();
        var melEvs = quantizedEvents.Where(e => !GmPrograms.AllPercProgs.Contains(e.Prog)).ToList();
        if (melEvs.Count == 0)
            return ([.. quantizedEvents.Select(e => e.Clone())], "discantus");

        var rowCounts = new int[Math.Max(1, totalRows)];
        foreach (var ev in melEvs)
        {
            int end = Math.Min(totalRows, ev.R1);
            for (int r = Math.Max(0, ev.R0); r < end; r++)
                rowCounts[r]++;
        }

        int maxPoly = rowCounts.Length > 0 ? rowCounts.Max() : 0;
        int activeRows = rowCounts.Count(rc => rc > 0);
        double avgPoly = activeRows > 0 ? rowCounts.Sum() / (double)Math.Max(1, activeRows) : 0.0;
        double monoRatio = rowCounts.Count(rc => rc == 1) / (double)Math.Max(1, activeRows);

        var meter = ExtractMeterAndKey(midiMeta, midiPath, melEvs, division, grid);
        int barRows = meter.BarRows;
        int beatRows = meter.BeatRows;
        int numBeats = meter.NumBeats;
        bool isTriple = meter.IsTriple;
        bool isCompoundDuple = meter.IsCompoundDuple;

        var byTrk = new Dictionary<int, List<QuantizedEvent>>();
        foreach (var e in melEvs)
        {
            if (!byTrk.TryGetValue(e.Trk, out var list))
            {
                list = [];
                byTrk[e.Trk] = list;
            }
            list.Add(e);
        }
        int maxTrkLen = byTrk.Values.Max(v => v.Count);
        int leadTrk = byTrk.Keys.MaxBy(t =>
            byTrk[t].Average(e => e.Pitch) + (byTrk[t].Count >= 0.4 * maxTrkLen ? 12.0 : -24.0));
        var leadEvsInit = byTrk[leadTrk].OrderBy(x => x.R0).ToList();

        var modeInfo = DetectMedievalMode(melEvs, leadEvsInit, meter.KsSf, meter.KsMi, beatRows);
        int finalis = modeInfo.Finalis;
        string modeName = modeInfo.ModeName;
        int[] scalePcs = modeInfo.ScalePcs;
        var scaleSet = scalePcs.ToHashSet();
        var fictaProfile = modeInfo.Ficta;

        var allProgs = new HashSet<int>();
        foreach (var e in melEvs)
            allProgs.UnionWith(EffectiveProgs(e));

        string baseName = Path.GetFileName(midiPath ?? string.Empty).ToLowerInvariant();
        bool isBrass = allProgs.Overlaps(GmPrograms.Cornetts) || allProgs.Overlaps(GmPrograms.Sackbuts);
        bool isShawm = allProgs.Overlaps(GmPrograms.Shawms);
        bool isKrummOrig = allProgs.Overlaps(GmPrograms.Krummhorn);
        bool isBowed = allProgs.Overlaps(GmPrograms.Violins) || allProgs.Overlaps(GmPrograms.Gambas) || allProgs.Overlaps(GmPrograms.Cellos);
        bool isOrgan = allProgs.Overlaps(GmPrograms.Organs) || allProgs.Overlaps(GmPrograms.Choirs);
        bool isDrone = allProgs.Overlaps(GmPrograms.Bagpipes) || allProgs.Overlaps(GmPrograms.HurdyGurdy);
        bool isSacredName = SacredKeywords.Any(k => baseName.Contains(k, StringComparison.Ordinal));
        bool isDanceName = DanceKeywords.Any(k => baseName.Contains(k, StringComparison.Ordinal));

        double pieceBpm = (midiMeta is not null && midiMeta.Bpm > 0) ? midiMeta.Bpm : 100.0;
        string effStyle = string.IsNullOrWhiteSpace(style) ? "auto" : style.ToLowerInvariant();
        if (effStyle == "auto")
        {
            if (isDrone)
                effStyle = "bordun";
            else if (isSacredName || (isOrgan && !isDanceName && !(isCompoundDuple && pieceBpm >= 115.0)))
                effStyle = "organum";
            else if (isDanceName || isCompoundDuple)
                effStyle = "estampie";
            else if (isBowed && monoRatio >= 0.85)
                effStyle = "bordun";
            else
                effStyle = "discantus";
        }

        int numOrigTrks = melEvs.Select(e => e.Trk).Distinct().Count();
        if (!force)
        {
            if (numOrigTrks >= 3 && maxPoly >= 3 && avgPoly >= 2.0 && monoRatio < 0.20)
                return ([.. melEvs.Select(e => e.Clone()), .. percEvs], effStyle);
            if (maxPoly > 2 && avgPoly >= 1.85 && monoRatio < 0.25)
                return ([.. melEvs.Select(e => e.Clone()), .. percEvs], effStyle);
        }

        int contraProg, bassProg, altContraProg;
        if (effStyle == "organum")
        {
            contraProg = (!allProgs.Contains(16) && !allProgs.Contains(19)) ? 16 : 41;
            bassProg = (allProgs.Overlaps(GmPrograms.Choirs) || isSacredName) ? 52 : 70;
            altContraProg = contraProg == 16 ? 41 : 16;
        }
        else if (effStyle == "estampie")
        {
            if (isBrass || isShawm || isKrummOrig)
            {
                contraProg = 57;
                bassProg = allProgs.Contains(70) ? 20 : 70;
                altContraProg = 20;
            }
            else
            {
                contraProg = !allProgs.Contains(105) ? 105 : 24;
                bassProg = 70;
                altContraProg = contraProg == 105 ? 24 : 46;
            }
        }
        else if (effStyle == "bordun")
        {
            contraProg = !allProgs.Contains(24) ? 24 : 105;
            bassProg = isDrone ? 20 : 70;
            altContraProg = contraProg == 24 ? 105 : 46;
        }
        else
        {
            if (isBrass)
            {
                contraProg = 57;
                bassProg = allProgs.Contains(70) ? 20 : 70;
                altContraProg = 20;
            }
            else if (isBowed)
            {
                contraProg = 24;
                bassProg = 70;
                altContraProg = 105;
            }
            else
            {
                contraProg = !allProgs.Contains(24) ? 24 : 46;
                bassProg = !allProgs.Contains(32) ? 32 : 70;
                altContraProg = contraProg == 24 ? 46 : 105;
            }
        }

        var newEvents = new List<QuantizedEvent>(melEvs.Count + 64);
        var leadEvs = new List<QuantizedEvent>();
        var leadTrkEvs = byTrk[leadTrk];
        foreach (var e in melEvs)
        {
            var evCopy = e.Clone();
            bool isTopOnLead = evCopy.Trk == leadTrk
                && !leadTrkEvs.Any(o => o.R0 <= evCopy.R0 && evCopy.R0 < o.R1 && o.Pitch > evCopy.Pitch);
            if (isTopOnLead)
            {
                evCopy.Prio = Math.Max(evCopy.Prio, 12);
                evCopy.PrefCh = 0;
                leadEvs.Add(evCopy);
            }
            else
            {
                evCopy.Prio = Math.Min(evCopy.Prio, 9);
                if (evCopy.Trk == leadTrk)
                    evCopy.Trk = 97;
                if (evCopy.Pitch <= 53 && byTrk.GetValueOrDefault(e.Trk)?.Count <= 0.35 * leadTrkEvs.Count)
                {
                    evCopy.Prog = bassProg;
                    evCopy.Progs = [bassProg];
                    evCopy.PrefCh = 2;
                }
                else
                {
                    evCopy.PrefCh = 1;
                }
            }
            newEvents.Add(evCopy);
        }
        leadEvs.Sort((a, b) => a.R0.CompareTo(b.R0));

        int firstR0 = melEvs.Min(e => e.R0);
        int lastR1 = melEvs.Max(e => e.R1);
        int pickupRows = DetectPickupRows(melEvs, midiMeta, division, grid, barRows, meter.TsNum, meter.TsDen, firstR0);
        int firstBarR0 = firstR0 + pickupRows;

        var barStarts = new List<int>();
        for (int r = firstBarR0; r < lastR1; r += barRows)
            barStarts.Add(r);
        if (barStarts.Count == 0)
            barStarts.Add(firstR0);

        int totalBars = barStarts.Count;
        var barInfo = new List<BarInfo>(totalBars);
        int phraseIdx = 0;
        int barInPhrase = 0;

        for (int bI = 0; bI < totalBars; bI++)
        {
            int mStart = barStarts[bI];
            int mEnd = Math.Min(lastR1, mStart + barRows);
            var mLead = leadEvs.Where(e => !(e.R1 <= mStart || e.R0 >= mEnd)).ToList();
            var mOther = newEvents.Where(e => e.Trk is not (98 or 99) && e.Trk != leadTrk && !(e.R1 <= mStart || e.R0 >= mEnd)).ToList();
            var lastM = mLead.Count > 0 ? mLead[^1] : null;
            var nextM = leadEvs.Where(e => e.R0 >= mEnd).ToList();
            int gapAfter = (lastM is not null && nextM.Count > 0) ? (nextM[0].R0 - lastM.R1) : 99;

            int cadSpanStart = lastM?.R0 ?? mEnd;
            QuantizedEvent? prevM = null;
            if (lastM is not null)
            {
                for (int idxE = mLead.Count - 2; idxE >= 0; idxE--)
                {
                    var prevE = mLead[idxE];
                    if (prevE.Pitch == lastM.Pitch && prevE.R1 >= cadSpanStart - 1)
                    {
                        cadSpanStart = prevE.R0;
                    }
                    else
                    {
                        prevM = prevE;
                        break;
                    }
                }
                if (prevM is null && barInfo.Count > 0)
                    prevM = barInfo[^1].LastM;
            }
            int cadHoldRows = lastM is not null ? (Math.Min(mEnd, lastM.R1) - Math.Max(mStart, cadSpanStart)) : 0;

            bool isInteriorCad =
                barInPhrase >= 1
                && lastM is not null
                && (
                    gapAfter >= Math.Max(2, barRows / 4)
                    || cadHoldRows >= (barRows * 2) / 3
                    || (
                        cadHoldRows >= beatRows
                        && prevM is not null
                        && Math.Abs(lastM.Pitch - prevM.Pitch) is 1 or 2
                        && PyMath.Mod(lastM.Pitch - finalis, 12) is 0 or 7 or 5 or 4 or 3 or 2
                    )
                );
            bool isCadence = (mEnd >= lastR1) || isInteriorCad;
            int cadPc = lastM is not null ? PyMath.Mod(lastM.Pitch, 12) : finalis;
            bool isOuvert =
                isCadence
                && (mEnd < lastR1)
                && (phraseIdx % 2 == 0)
                && PyMath.Mod(cadPc - finalis, 12) is 2 or 7;

            barInfo.Add(new BarInfo
            {
                MStart = mStart,
                MEnd = mEnd,
                MLead = mLead,
                MOther = mOther,
                LastM = lastM,
                CadSpanStart = Math.Max(mStart, cadSpanStart),
                NextM = nextM,
                GapAfter = gapAfter,
                IsCadence = isCadence,
                IsOuvert = isOuvert,
                CadPc = cadPc,
                PhraseIdx = phraseIdx,
                BarInPhrase = barInPhrase,
            });

            if (isCadence)
            {
                phraseIdx++;
                barInPhrase = 0;
            }
            else
            {
                barInPhrase++;
            }
        }

        int? prevBassP = null;
        int? prevContraP = null;
        int? prevMelP = null;
        int? prevBeatBp = null;
        int? prevCaLoP = null;
        int? prevCaSynthP = null;
        bool prevCantusHadB6 = false;
        int? pendingResolveP = null;
        int b6Pc = fictaProfile.B6Pc;
        int nat6Pc = fictaProfile.Nat6Pc;

        int StepScalePitch(int pFrom, int direction = 1)
        {
            for (int delta = 1; delta <= 4; delta++)
            {
                int cand = pFrom + direction * delta;
                if (scaleSet.Contains(PyMath.Mod(cand, 12)))
                    return cand;
            }
            return pFrom + 2 * direction;
        }

        int PlaceInRange(int pc, int lo, int hi, int? refP = null)
        {
            if (hi < lo)
                lo = Math.Max(24, hi - 11);
            var cands = new List<int>();
            for (int p = lo; p <= hi; p++)
            {
                if (PyMath.Mod(p, 12) == pc)
                    cands.Add(p);
            }
            if (cands.Count == 0)
            {
                int p = lo + PyMath.Mod(pc - lo, 12);
                if (p > hi)
                {
                    int d1 = Math.Min(Math.Abs(p - lo), Math.Abs(p - hi));
                    int d2 = Math.Min(Math.Abs((p - 12) - lo), Math.Abs((p - 12) - hi));
                    return d1 <= d2 ? p : p - 12;
                }
                return p;
            }
            if (refP is null)
                return cands[0];
            return cands.MinBy(x => Math.Abs(x - refP.Value));
        }

        int TenorPenultPc(int tCadPc)
        {
            if (scaleSet.Contains(PyMath.Mod(tCadPc + 1, 12)) && !scaleSet.Contains(PyMath.Mod(tCadPc + 2, 12)))
                return PyMath.Mod(tCadPc + 1, 12);
            int cand2 = PyMath.Mod(tCadPc + 2, 12);
            if (scaleSet.Contains(cand2))
                return cand2;
            int candB2 = PyMath.Mod(tCadPc + 1, 12);
            if (scaleSet.Contains(candB2))
                return candB2;
            return PyMath.Mod(tCadPc + 7, 12);
        }

        int minMelP = leadEvs.Count > 0 ? leadEvs.Min(e => e.Pitch) : 60;
        int bassHi = Math.Max(40, Math.Min(52, minMelP - 3));
        int dronePitch = PlaceInRange(finalis, 40, Math.Min(51, bassHi));
        int subtoniumPc = PyMath.Mod(finalis + 10, 12);
        var allOtherEvs = barInfo.SelectMany(biX => biX.MOther).ToList();
        bool otherIsTenorGlobal = allOtherEvs.Count > 0 && allOtherEvs.Average(e => e.Pitch) < 56.0;

        static QuantizedEvent MakeSynthEv(int r0, int r1, int pitch, int vel, int prog, double dyn, int prio, int trk, int prefCh, bool lockCh = true)
        {
            var ev = new QuantizedEvent
            {
                R0 = r0,
                R1 = r1,
                Pitch = pitch,
                Vel = vel,
                Prog = prog,
                Progs = [prog],
                Dyn = dyn,
                Prio = prio,
                Trk = trk,
                PrefCh = prefCh,
                LockCh = lockCh ? 1 : null,
                IsAccompaniment = true,
            };
            ev.Extra["is_synth_accompany"] = true;
            return ev;
        }

        for (int bI = 0; bI < totalBars; bI++)
        {
            var bi = barInfo[bI];
            int mStart = bi.MStart;
            int mEnd = bi.MEnd;
            var mLead = bi.MLead;
            var mOther = bi.MOther;
            var lastM = bi.LastM;
            var nextM = bi.NextM;
            bool isCadence = bi.IsCadence;
            bool isOuvertBar = bi.IsOuvert;
            int cadPc = bi.CadPc;
            int pIdx = bi.PhraseIdx;
            int curBarInPhrase = bi.BarInPhrase;

            if (mLead.Count == 0 && mOther.Count == 0)
            {
                pendingResolveP = null;
                prevContraP = null;
                prevMelP = null;
                prevBassP = null;
                prevBeatBp = null;
                prevCaLoP = null;
                prevCaSynthP = null;
                prevCantusHadB6 = false;
                continue;
            }

            int barNumBeats = numBeats;
            int barBeatRows = beatRows;
            if (effStyle == "estampie" && !isTriple && !isCompoundDuple && barRows >= 12 && barRows % 4 == 0)
            {
                barNumBeats = 4;
                barBeatRows = barRows / 4;
            }
            else if (isCompoundDuple && barRows % 3 == 0 && barRows >= 9 && !isCadence && mLead.Count > 0)
            {
                int hStep = barRows / 3;
                var leadR0s = mLead.Select(e => e.R0).ToHashSet();
                if (leadR0s.Contains(mStart) && leadR0s.Contains(mStart + hStep) && leadR0s.Contains(mStart + 2 * hStep))
                {
                    barNumBeats = 3;
                    barBeatRows = hStep;
                }
            }

            BarInfo? nextBi = (bI + 1 < totalBars) ? barInfo[bI + 1] : null;
            bool isPenultimateBar =
                !isCadence
                && nextBi is not null
                && nextBi.IsCadence
                && nextBi.CadSpanStart < nextBi.MStart + barBeatRows;
            int nextCadPc = nextBi is not null ? nextBi.CadPc : finalis;
            bool nextIsOuvert = nextBi is not null && nextBi.IsOuvert;

            bool strophicActive = (totalBars < 8) || (pIdx >= 1) || (curBarInPhrase >= 2);
            int curContraProg = (totalBars >= 12 && pIdx % 3 == 1) ? altContraProg : contraProg;

            // CASE A: Bicinium bar
            if (mOther.Count > 0 && (mOther.Count >= 2 || !mOther.Any(e => e.PrefCh == 2)))
            {
                pendingResolveP = null;
                bool otherIsTenor = otherIsTenorGlobal;
                if (otherIsTenor)
                {
                    foreach (var oe in mOther)
                        oe.PrefCh = 2;
                }
                int synthTrk = otherIsTenor ? 98 : 99;
                int synthPrefCh = otherIsTenor ? 1 : 2;

                if (effStyle == "bordun" && synthTrk == 99)
                {
                    newEvents.Add(MakeSynthEv(mStart, mEnd, dronePitch, 76, bassProg, 0.74, 4, 99, 2));
                    prevBassP = dronePitch;
                    prevBeatBp = dronePitch;
                    prevCaSynthP = dronePitch;
                    prevCantusHadB6 = mLead.Any(e => PyMath.Mod(e.Pitch, 12) == b6Pc);
                    continue;
                }

                for (int bIdx = 0; bIdx < barNumBeats; bIdx++)
                {
                    int sR = mStart + bIdx * barBeatRows;
                    int eR = Math.Min(mEnd, sR + barBeatRows);
                    if (sR >= mEnd) break;
                    if (isCadence && bIdx > 0) continue;
                    if (isCadence) eR = mEnd;

                    var bEvs = mLead.Concat(mOther).Where(e => e.R0 < eR && e.R1 > sR).ToList();
                    if (bEvs.Count == 0) continue;

                    var startEvs = bEvs.Where(e => e.R0 <= sR && sR < e.R1).ToList();
                    if (startEvs.Count == 0) startEvs = bEvs;
                    int pHi = startEvs.Max(e => e.Pitch);
                    int pLo = startEvs.Min(e => e.Pitch);
                    bool isStrong = bIdx == 0;
                    bool isPenultBeat = isPenultimateBar && bIdx == barNumBeats - 1;

                    int penultTenPc = TenorPenultPc(nextCadPc);
                    bool loIsTenClaus = PyMath.Mod(pLo, 12) == penultTenPc;
                    int sharp7PcCa = PyMath.Mod(nextCadPc - 1, 12);
                    int nat7PcCa = PyMath.Mod(nextCadPc - 2, 12);
                    int sharp4PcCa = PyMath.Mod(nextCadPc + 6, 12);
                    int nat4PcCa = PyMath.Mod(nextCadPc + 5, 12);
                    bool isCaPhryg = scaleSet.Contains(PyMath.Mod(nextCadPc + 1, 12)) && !scaleSet.Contains(PyMath.Mod(nextCadPc + 2, 12));

                    int candLo = otherIsTenor ? Math.Max(45, pLo - 2) : 41;
                    int candHi = Math.Min(otherIsTenor ? 65 : 63, pHi - 2);
                    if (candHi < candLo)
                    {
                        candLo = Math.Max(36, candHi - 7);
                        candHi = Math.Max(candLo, candHi);
                    }

                    int bestP = PlaceInRange(finalis, Math.Max(40, candLo), Math.Max(52, candHi), prevCaSynthP ?? prevBassP);
                    double bestSc = -999.0;
                    for (int cand = candLo; cand <= candHi; cand++)
                    {
                        int cPc = PyMath.Mod(cand, 12);
                        bool allowPenultFicta =
                            isPenultBeat
                            && !isCaPhryg
                            && !nextIsOuvert
                            && (cPc == sharp4PcCa || cPc == sharp7PcCa)
                            && (PyMath.Mod(pHi, 12) == sharp7PcCa || PyMath.Mod(pHi, 12) == nat7PcCa || loIsTenClaus);
                        if ((!scaleSet.Contains(cPc) && !allowPenultFicta) || cand == pLo || cand == pHi)
                            continue;

                        double sc = 0.0;
                        for (int r = sR; r < eR; r++)
                        {
                            var rEvs = bEvs.Where(e => e.R0 <= r && r < e.R1).ToList();
                            if (rEvs.Count == 0) continue;
                            int rPLo = rEvs.Min(e => e.Pitch);
                            double w = r == sR ? 2.0 : 0.5;
                            foreach (var e in rEvs)
                            {
                                int lowV = Math.Min(cand, e.Pitch);
                                int hiV = Math.Max(cand, e.Pitch);
                                int d = PyMath.Mod(hiV - lowV, 12);
                                if (isCadence && !isOuvertBar)
                                    sc += (d is 0 or 7 ? 6.0 : -7.0) * w;
                                else if (d is 0 or 7)
                                    sc += (isStrong ? 4.0 : 2.5) * w;
                                else if (d is 3 or 4 or 8 or 9)
                                    sc += (isStrong ? 2.8 : 3.8) * w;
                                else if (d == 5)
                                    sc += (lowV == Math.Min(cand, rPLo) ? -7.0 : 0.5) * w;
                                else
                                    sc -= 5.5 * w;
                            }
                        }

                        if (prevCaSynthP is int prevCs)
                        {
                            int dc = cand - prevCs;
                            if (prevMelP is int prevM)
                            {
                                int pIv = PyMath.Mod(Math.Abs(prevM - prevCs), 12);
                                int cIv = PyMath.Mod(Math.Abs(pHi - cand), 12);
                                int dm = pHi - prevM;
                                if (cIv is 0 or 7 && pIv == cIv && dm != 0 && dc != 0 && (dm > 0) == (dc > 0))
                                    sc -= 11.5;
                                else if (cIv is 0 or 7 && dm != 0 && dc != 0 && (dm > 0) == (dc > 0) && Math.Abs(dm) > 2)
                                    sc -= 6.5;
                                else if (dm != 0 && dc != 0 && (dm > 0) != (dc > 0))
                                    sc += 3.0;
                                else if ((dm == 0) != (dc == 0))
                                    sc += 1.2;
                            }
                            if (prevCaLoP is int prevCl)
                            {
                                int pIvL = PyMath.Mod(Math.Abs(prevCl - prevCs), 12);
                                int cIvL = PyMath.Mod(Math.Abs(pLo - cand), 12);
                                int dl = pLo - prevCl;
                                if (cIvL is 0 or 7 && pIvL == cIvL && dl != 0 && dc != 0 && (dl > 0) == (dc > 0))
                                    sc -= 11.5;
                                else if (cIvL is 0 or 7 && dl != 0 && dc != 0 && (dl > 0) == (dc > 0) && Math.Max(Math.Abs(dl), Math.Abs(dc)) > 2)
                                    sc -= 6.5;
                            }
                        }

                        if (isPenultBeat)
                        {
                            if (otherIsTenor && loIsTenClaus)
                            {
                                if (PyMath.Mod(pHi, 12) == sharp7PcCa && cPc == sharp4PcCa)
                                    sc += 10.0;
                                else if (PyMath.Mod(pHi, 12) == nat7PcCa && cPc == nat4PcCa)
                                    sc += 9.5;
                                else if (!isCaPhryg && !nextIsOuvert && cPc == sharp7PcCa)
                                    sc += 9.0;
                                else if (cPc == nat4PcCa)
                                    sc += 7.0;
                            }
                            else if (cPc == penultTenPc)
                            {
                                sc += 9.0;
                            }
                        }

                        if (cand >= pLo + 3 && cand <= pHi - 3)
                            sc += 6.0;
                        else if (!otherIsTenor && cand <= pLo - 3 && cand >= 43)
                        {
                            if (cPc == finalis)
                                sc += 7.5;
                            else if (cPc == PyMath.Mod(finalis + 10, 12) || cPc == PyMath.Mod(finalis + 7, 12) || cPc == PyMath.Mod(finalis + 5, 12))
                                sc += 4.5;
                        }
                        else if (cand < 43)
                        {
                            sc -= 6.0;
                        }

                        if (mStart == firstBarR0 && bIdx == 0 && cPc == finalis && cand < pLo)
                            sc += 12.0;

                        if (prevCaSynthP is int prevCs2)
                        {
                            int dist = Math.Abs(cand - prevCs2);
                            if (dist is 6 or 10 or 11) sc -= 9.0;
                            else if (dist is >= 1 and <= 3) sc += 3.2;
                            else if (dist == 0) sc += 1.0;
                            else if (dist > 7) sc -= 3.5;
                        }

                        if (sc > bestSc)
                        {
                            bestSc = sc;
                            bestP = cand;
                        }
                    }

                    prevCaSynthP = bestP;
                    prevCaLoP = pLo;
                    prevMelP = pHi;
                    int useProg;
                    if (otherIsTenor)
                    {
                        prevContraP = bestP;
                        prevBassP = pLo;
                        prevBeatBp = pLo;
                        useProg = curContraProg;
                    }
                    else
                    {
                        prevBassP = bestP;
                        prevContraP = null;
                        prevBeatBp = bestP;
                        useProg = bestP < pLo ? bassProg : curContraProg;
                    }

                    var evCa = MakeSynthEv(sR, eR, bestP, 75, useProg, 0.74, 5, synthTrk, synthPrefCh);
                    if (isOuvertBar)
                        evCa.Extra["is_ouvert"] = true;
                    newEvents.Add(evCa);
                }

                prevCantusHadB6 = mLead.Any(e => PyMath.Mod(e.Pitch, 12) == b6Pc);
                continue;
            }

            // Reset Case A state when in Case B
            prevCaLoP = null;
            prevCaSynthP = null;

            // CASE B: Monophonic bar (or bar with a single sustained pedal in m_other)
            bool hasOrigBass = mOther.Count > 0;
            var barBassSpans = new List<(int R0, int R1, int Pitch)>();
            int cadSpanStart = bi.CadSpanStart;
            bool cadResolvesMidbar = isCadence && lastM is not null && cadSpanStart >= mStart + barBeatRows;
            int bPitch;
            int rootPc;

            if (hasOrigBass)
            {
                var lowEv = mOther.MinBy(x => x.Pitch)!;
                rootPc = PyMath.Mod(lowEv.Pitch, 12);
                bPitch = lowEv.Pitch;
                foreach (var oe in mOther)
                    barBassSpans.Add((Math.Max(mStart, oe.R0), Math.Min(mEnd, oe.R1), oe.Pitch));
                prevBassP = bPitch;
            }
            else
            {
                if (effStyle == "bordun")
                {
                    rootPc = finalis;
                }
                else if (isCadence && lastM is not null)
                {
                    if (isOuvertBar)
                        rootPc = scaleSet.Contains(cadPc) ? cadPc : PyMath.Mod(finalis + 7, 12);
                    else
                        rootPc = scaleSet.Contains(cadPc) ? cadPc : finalis;
                }
                else
                {
                    double bestScore = -999.0;
                    rootPc = finalis;
                    int firstMelP = mLead.Count > 0 ? mLead[0].Pitch : 62;
                    foreach (int cand in scalePcs)
                    {
                        double score = 0.0;
                        foreach (var e in mLead)
                        {
                            int ov = Math.Min(mEnd, e.R1) - Math.Max(mStart, e.R0);
                            if (ov <= 0) continue;
                            double w = ov * (e.R0 <= mStart ? 1.8 : 1.0);
                            int iv = PyMath.Mod(e.Pitch - cand, 12);
                            if (iv is 0 or 7)
                                score += (effStyle == "organum" ? 4.5 : 3.4) * w;
                            else if (iv is 3 or 4 or 8 or 9)
                                score += (effStyle == "organum" ? 1.8 : 2.5) * w;
                            else if (iv == 5)
                                score -= 5.0 * w;
                            else if (iv is 1 or 6 or 11)
                                score -= 8.0 * w;
                            else
                                score -= 4.0 * w;
                        }

                        if (mStart == firstBarR0 && cand == finalis)
                            score += 14.0;
                        else if (cand == finalis)
                            score += effStyle == "organum" ? 5.0 : 2.8;
                        else if (cand == PyMath.Mod(finalis + 7, 12) || cand == subtoniumPc)
                            score += 1.4;

                        if (prevBassP is int prevBp)
                        {
                            int candBp = PlaceInRange(cand, 40, bassHi, prevBp);
                            int stepD = Math.Abs(candBp - prevBp);
                            if (stepD is 6 or 10 or 11) score -= 9.0;
                            else if (stepD is >= 1 and <= 3) score += 3.0;
                            else if (stepD == 0 && effStyle != "organum") score -= 1.2;
                            else if (stepD > 7) score -= 2.5;

                            if (prevMelP is int prevMp)
                            {
                                int pIv = PyMath.Mod(Math.Abs(prevMp - prevBp), 12);
                                int cIv = PyMath.Mod(Math.Abs(firstMelP - candBp), 12);
                                int dm = firstMelP - prevMp;
                                int db = candBp - prevBp;
                                if (cIv is 0 or 7 && pIv == cIv && dm != 0 && db != 0 && (dm > 0) == (db > 0))
                                    score -= 12.0;
                                else if (cIv is 0 or 7 && dm != 0 && db != 0 && (dm > 0) == (db > 0) && Math.Abs(dm) > 2)
                                    score -= 6.5;
                                else if (dm != 0 && db != 0 && (dm > 0) != (db > 0))
                                    score += 3.5;
                            }
                        }

                        if (score > bestScore)
                        {
                            bestScore = score;
                            rootPc = cand;
                        }
                    }
                }

                bPitch = (effStyle == "bordun" && rootPc == finalis)
                    ? dronePitch
                    : PlaceInRange(rootPc, 40, bassHi, prevBassP);

                void EmitTenor(int r0T, int r1T, int pT, int velT = 76, double dynT = 0.74, bool tagOuvert = false)
                {
                    if (r1T <= r0T) return;
                    barBassSpans.Add((r0T, r1T, pT));
                    var evT = MakeSynthEv(r0T, r1T, pT, velT, bassProg, dynT, 4, 99, 2);
                    if (tagOuvert)
                        evT.Extra["is_ouvert"] = true;
                    newEvents.Add(evT);
                }

                if (effStyle == "bordun")
                {
                    EmitTenor(mStart, mEnd, dronePitch, 76, 0.74, isOuvertBar);
                    prevBassP = dronePitch;
                }
                else if (isCadence && !cadResolvesMidbar)
                {
                    EmitTenor(mStart, mEnd, bPitch, 78, 0.76, isOuvertBar);
                    prevBassP = bPitch;
                }
                else if (cadResolvesMidbar)
                {
                    int prepEnd = Math.Min(mEnd, cadSpanStart);
                    int tkPc = TenorPenultPc(cadPc);
                    int tkPitch = PlaceInRange(tkPc, 40, 53, bPitch);
                    if (prepEnd - mStart > barBeatRows)
                    {
                        EmitTenor(mStart, prepEnd - barBeatRows, bPitch, 76, 0.74);
                        EmitTenor(prepEnd - barBeatRows, prepEnd, tkPitch, 75, 0.73);
                    }
                    else
                    {
                        EmitTenor(mStart, prepEnd, tkPitch, 75, 0.73);
                    }
                    EmitTenor(prepEnd, mEnd, bPitch, 80, 0.78, isOuvertBar);
                    prevBassP = bPitch;
                }
                else if (effStyle == "organum" && !isPenultimateBar)
                {
                    EmitTenor(mStart, mEnd, bPitch, 76, 0.74);
                    prevBassP = bPitch;
                }
                else if (effStyle == "estampie" && barNumBeats >= 3 && !isCadence)
                {
                    int fifthBp = (bPitch + 7 <= Math.Min(56, minMelP - 2) && scaleSet.Contains(PyMath.Mod(bPitch + 7, 12)))
                        ? bPitch + 7
                        : bPitch;
                    if (fifthBp == bPitch && bPitch - 5 >= 38 && scaleSet.Contains(PyMath.Mod(bPitch - 5, 12)))
                        fifthBp = bPitch - 5;

                    for (int ebI = 0; ebI < barNumBeats; ebI++)
                    {
                        int ebS = mStart + ebI * barBeatRows;
                        int ebE = Math.Min(mEnd, ebS + barBeatRows);
                        if (ebS >= mEnd) break;

                        int bpCur, bvCur;
                        double bdCur;
                        if (ebI == 0)
                        {
                            bpCur = bPitch; bvCur = 82; bdCur = 0.78;
                        }
                        else if (ebI == barNumBeats - 1 && isPenultimateBar)
                        {
                            int tkPc = TenorPenultPc(nextCadPc);
                            bpCur = PlaceInRange(tkPc, 40, 54, bPitch);
                            bvCur = 76; bdCur = 0.74;
                        }
                        else if (ebI % 2 == 1)
                        {
                            var melEb = mLead.Where(e => e.R0 < ebE && e.R1 > ebS).Select(e => e.Pitch);
                            bool clash5 = melEb.Any(mpE => PyMath.Mod(Math.Abs(mpE - fifthBp), 12) is 1 or 2 or 5 or 6 or 10 or 11);
                            bpCur = clash5 ? bPitch : fifthBp;
                            bvCur = 68; bdCur = 0.65;
                        }
                        else
                        {
                            bpCur = bPitch; bvCur = 76; bdCur = 0.73;
                        }

                        int artE = (barBeatRows >= 4 && ebI % 2 == 1 && (ebE - ebS) >= 3) ? ebE - 1 : ebE;
                        EmitTenor(ebS, artE, bpCur, bvCur, bdCur);
                        prevBassP = bpCur;
                    }
                }
                else if (!strophicActive && !isPenultimateBar)
                {
                    EmitTenor(mStart, mEnd, bPitch, 76, 0.74);
                    prevBassP = bPitch;
                }
                else
                {
                    int splitR = mStart + ((barNumBeats - 1) * barBeatRows);
                    EmitTenor(mStart, Math.Min(mEnd, splitR), bPitch, 77, 0.75);
                    if (splitR < mEnd)
                    {
                        var melAtSplit = mLead.Where(e => e.R0 < mEnd && e.R1 > splitR).Select(e => e.Pitch).ToList();
                        var melBeforeSplit = mLead.Where(e => e.R0 < splitR && e.R1 > mStart).Select(e => e.Pitch).ToList();
                        int? prevMSplit = melBeforeSplit.Count > 0 ? melBeforeSplit[^1] : (mLead.Count > 0 ? mLead[0].Pitch : null);

                        int tkPc = TenorPenultPc(nextCadPc);
                        int[] candB = isPenultimateBar
                            ? [tkPc, PyMath.Mod(nextCadPc + 7, 12), rootPc]
                            : [PyMath.Mod(rootPc + 2, 12), PyMath.Mod(rootPc + 10, 12), PyMath.Mod(rootPc + 7, 12), PyMath.Mod(rootPc + 5, 12), rootPc];

                        int bestB2P = bPitch;
                        double bestB2Sc = -999.0;
                        foreach (int cb in candB)
                        {
                            if (!scaleSet.Contains(cb)) continue;
                            int cbP = PlaceInRange(cb, 40, 53, bPitch);
                            double scB = 0.0;
                            foreach (int mpS in melAtSplit)
                            {
                                int ivS = PyMath.Mod(Math.Abs(mpS - cbP), 12);
                                if (ivS is 0 or 7) scB += 3.5;
                                else if (ivS is 3 or 4 or 8 or 9) scB += 2.5;
                                else if (ivS == 5) scB -= 7.0;
                                else if (ivS is 1 or 6 or 11) scB -= 8.5;
                                else scB -= 4.0;
                            }
                            if (prevMSplit is int pms && melAtSplit.Count > 0)
                            {
                                int dmS = melAtSplit[0] - pms;
                                int dbS = cbP - bPitch;
                                int pIvS = PyMath.Mod(Math.Abs(pms - bPitch), 12);
                                int cIvS = PyMath.Mod(Math.Abs(melAtSplit[0] - cbP), 12);
                                if (cIvS is 0 or 7 && pIvS == cIvS && dmS != 0 && dbS != 0 && (dmS > 0) == (dbS > 0))
                                    scB -= 12.0;
                                else if (cIvS is 0 or 7 && dmS != 0 && dbS != 0 && (dmS > 0) == (dbS > 0) && Math.Abs(dmS) > 2)
                                    scB -= 6.5;
                                else if (dmS != 0 && dbS != 0 && (dmS > 0) != (dbS > 0))
                                    scB += 3.0;
                            }
                            int dStepB = Math.Abs(cbP - bPitch);
                            if (dStepB is 6 or 10 or 11) scB -= 9.0;
                            else if (dStepB is >= 1 and <= 3) scB += 2.5;
                            if (isPenultimateBar && cb == tkPc) scB += 8.0;
                            if (scB > bestB2Sc)
                            {
                                bestB2Sc = scB;
                                bestB2P = cbP;
                            }
                        }
                        EmitTenor(splitR, mEnd, bestB2P, 72, 0.70);
                        prevBassP = bestB2P;
                    }
                }
            }

            int GetBassPitchAt(int sR, int eR)
            {
                int bestBp = bPitch;
                int bestOv = -1;
                foreach (var (br0, br1, bp) in barBassSpans)
                {
                    int ov = Math.Min(eR, br1) - Math.Max(sR, br0);
                    if (ov > bestOv)
                    {
                        bestOv = ov;
                        bestBp = bp;
                    }
                }
                return bestBp;
            }

            // 2. Generate Contratenor / Discantus (Ch 1) beat-by-beat
            for (int bIdx = 0; bIdx < barNumBeats; bIdx++)
            {
                int sR = mStart + bIdx * barBeatRows;
                int eR = Math.Min(mEnd, sR + barBeatRows);
                if (sR >= mEnd) break;

                if (isCadence && !cadResolvesMidbar)
                {
                    if (bIdx > 0) continue;
                    eR = mEnd;
                }

                var melInBeat = mLead.Where(e => e.R0 < eR && e.R1 > sR).ToList();
                int curBp = GetBassPitchAt(sR, eR);
                bool isStrong = bIdx == 0;

                if (melInBeat.Count == 0)
                {
                    if (prevContraP is int prevCp)
                    {
                        int targetP = nextM.Count > 0 ? nextM[0].Pitch - 7 : curBp + 7;
                        int stepDir = targetP >= prevCp ? 1 : -1;

                        int? PickConsBridge(int startP, int prefDir)
                        {
                            int? bestBr = null;
                            double bestBrSc = -999.0;
                            for (int cpRaw = 48; cpRaw <= 65; cpRaw++)
                            {
                                if (!scaleSet.Contains(PyMath.Mod(cpRaw, 12))) continue;
                                int ivB = PyMath.Mod(Math.Abs(cpRaw - curBp), 12);
                                if (ivB is 1 or 2 or 5 or 6 or 10 or 11) continue;
                                int dS = Math.Abs(cpRaw - startP);
                                if (dS is 6 or 10 or 11) continue;
                                double scBr = 0.0;
                                if (ivB is 0 or 7) scBr += 3.5;
                                else if (ivB is 3 or 4 or 8 or 9) scBr += 2.5;
                                if (dS is >= 1 and <= 3) scBr += 3.5;
                                else if (dS == 0) scBr += 0.5;
                                else if (dS > 7) scBr -= 4.0;
                                if ((cpRaw - startP) * prefDir > 0) scBr += 1.5;
                                if (prevBeatBp is int prevBbp)
                                {
                                    int prevIvB = PyMath.Mod(Math.Abs(startP - prevBbp), 12);
                                    int dBp = curBp - prevBbp;
                                    int dCp = cpRaw - startP;
                                    if (ivB is 0 or 7 && prevIvB == ivB && dBp != 0 && dCp != 0 && (dBp > 0) == (dCp > 0))
                                        scBr -= 11.0;
                                }
                                if (scBr > bestBrSc)
                                {
                                    bestBrSc = scBr;
                                    bestBr = cpRaw;
                                }
                            }
                            return bestBr;
                        }

                        int? p1 = PickConsBridge(prevCp, stepDir);
                        if (p1 is int p1Val)
                        {
                            int halfB = (eR - sR) / 2;
                            int? p2 = (halfB >= Math.Max(2, barBeatRows / 2) && effStyle != "organum")
                                ? PickConsBridge(p1Val, stepDir)
                                : null;
                            if (p2 is int p2Val && p2Val != p1Val)
                            {
                                newEvents.Add(MakeSynthEv(sR, sR + halfB, p1Val, 71, curContraProg, 0.69, 6, 98, 1));
                                newEvents.Add(MakeSynthEv(sR + halfB, eR, p2Val, 69, curContraProg, 0.67, 6, 98, 1));
                                prevContraP = p2Val;
                            }
                            else
                            {
                                newEvents.Add(MakeSynthEv(sR, eR, p1Val, 71, curContraProg, 0.69, 6, 98, 1));
                                prevContraP = p1Val;
                            }
                            prevBeatBp = curBp;
                        }
                    }
                    prevCantusHadB6 = false;
                    continue;
                }

                int mp = melInBeat[0].Pitch;
                bool cantusHasB6Now = melInBeat.Any(me => PyMath.Mod(me.Pitch, 12) == b6Pc);
                bool isThisBeatCadenceRes = isCadence && (!cadResolvesMidbar || sR >= cadSpanStart);
                bool isThisBeatPenult =
                    (isPenultimateBar && bIdx == barNumBeats - 1)
                    || (cadResolvesMidbar && sR < cadSpanStart && cadSpanStart <= eR);
                int targetCadPc = cadResolvesMidbar ? cadPc : nextCadPc;

                void EmitUltimaContra(int resSR, int resER, int mpRes, int curBpRes, bool isOuvUlt = false)
                {
                    int cpU;
                    if (pendingResolveP is int pendP && pendP >= 48 && pendP <= mpRes
                        && PyMath.Mod(Math.Abs(pendP - curBpRes), 12) is 0 or 7)
                    {
                        cpU = pendP;
                    }
                    else if (!isOuvUlt && effStyle is "discantus" or "bordun" or "estampie"
                        && curContraProg is 24 or 46 or 105
                        && (curBpRes + 12) >= 55 && (curBpRes + 19) <= mpRes - 2)
                    {
                        cpU = curBpRes + 12;
                    }
                    else
                    {
                        cpU = curBpRes + 7;
                        if (!scaleSet.Contains(PyMath.Mod(cpU, 12)))
                            cpU = curBpRes + 12;
                        while (cpU < 50) cpU += 12;
                        while (cpU >= mpRes - 2 && cpU - 12 >= 46) cpU -= 12;
                    }

                    pendingResolveP = null;
                    prevContraP = cpU;
                    prevMelP = mpRes;
                    prevBeatBp = curBpRes;
                    var evU = MakeSynthEv(resSR, resER, cpU, 78, curContraProg, 0.76, 6, 98, 1);
                    if (isOuvUlt)
                        evU.Extra["is_ouvert"] = true;
                    newEvents.Add(evU);

                    if (!isOuvUlt
                        && effStyle is "discantus" or "bordun" or "estampie"
                        && curContraProg is 24 or 46 or 105
                        && cpU >= 55
                        && PyMath.Mod(cpU - curBpRes, 12) == 0)
                    {
                        if (scaleSet.Contains(PyMath.Mod(cpU + 7, 12)) && cpU + 7 <= mpRes - 2)
                        {
                            var evOver = MakeSynthEv(resSR, resER, cpU + 7, 75, curContraProg, 0.73, 6, 98, 1);
                            evOver.Extra["is_strum_overtone"] = true;
                            newEvents.Add(evOver);
                        }
                    }
                }

                if (isThisBeatCadenceRes)
                {
                    EmitUltimaContra(sR, mEnd, mp, curBp, isOuvertBar);
                    prevCantusHadB6 = false;
                    break;
                }

                if (isThisBeatPenult)
                {
                    bool splitMidCad = cadResolvesMidbar && sR < cadSpanStart && cadSpanStart < eR;
                    int penER = splitMidCad ? cadSpanStart : eR;
                    var melInPen = mLead.Where(e => e.R0 < penER && e.R1 > sR).ToList();
                    if (melInPen.Count == 0) melInPen = melInBeat;
                    int mpPen = melInPen[0].Pitch;
                    int curBpPen = GetBassPitchAt(sR, penER);
                    bool curIsOuvert = cadResolvesMidbar ? isOuvertBar : nextIsOuvert;

                    int penultMelP = melInPen[^1].Pitch;
                    int melPc = PyMath.Mod(penultMelP, 12);
                    var melPcsBeat = melInPen.Select(e => PyMath.Mod(e.Pitch, 12)).ToHashSet();
                    int sharp7Pc = PyMath.Mod(targetCadPc - 1, 12);
                    int nat7Pc = PyMath.Mod(targetCadPc - 2, 12);
                    bool isPhrygianCad = scaleSet.Contains(PyMath.Mod(targetCadPc + 1, 12))
                        && !scaleSet.Contains(PyMath.Mod(targetCadPc + 2, 12));
                    bool cantusHasSharp7 = (melPc == sharp7Pc) || melPcsBeat.Contains(sharp7Pc);
                    bool cantusHasNat7 = (melPc == nat7Pc) || (!cantusHasSharp7 && melPcsBeat.Contains(nat7Pc));

                    bool useLandini = false;
                    int leadPc, resPc;
                    if (curIsOuvert)
                    {
                        if (cantusHasNat7)
                        {
                            leadPc = PyMath.Mod(targetCadPc + 5, 12);
                            resPc = PyMath.Mod(targetCadPc + 7, 12);
                        }
                        else
                        {
                            leadPc = scaleSet.Contains(nat7Pc) ? nat7Pc : PyMath.Mod(targetCadPc + 5, 12);
                            resPc = targetCadPc;
                        }
                    }
                    else if (isPhrygianCad)
                    {
                        if (cantusHasNat7)
                        {
                            leadPc = PyMath.Mod(targetCadPc + 5, 12);
                            resPc = PyMath.Mod(targetCadPc + 7, 12);
                        }
                        else
                        {
                            leadPc = PyMath.Mod(targetCadPc + 10, 12);
                            resPc = targetCadPc;
                        }
                    }
                    else if (cantusHasSharp7)
                    {
                        leadPc = PyMath.Mod(targetCadPc + 6, 12);
                        resPc = PyMath.Mod(targetCadPc + 7, 12);
                    }
                    else if (cantusHasNat7)
                    {
                        leadPc = PyMath.Mod(targetCadPc + 5, 12);
                        resPc = PyMath.Mod(targetCadPc + 7, 12);
                    }
                    else
                    {
                        leadPc = PyMath.Mod(targetCadPc - 1, 12);
                        resPc = targetCadPc;
                        useLandini = effStyle != "organum";
                    }

                    int penLo = 50;
                    int penHi = Math.Min(65, mpPen - 2);
                    if (penHi < penLo)
                    {
                        penLo = Math.Max(36, penHi - 7);
                        penHi = Math.Max(penLo, penHi);
                    }
                    int cpPen = PlaceInRange(leadPc, penLo, penHi, prevContraP);

                    bool IsCadCpValid(int candCp)
                    {
                        if (PyMath.Mod(Math.Abs(candCp - curBpPen), 12) is 1 or 2 or 5 or 6 or 10 or 11)
                            return false;
                        foreach (var meP in melInPen)
                        {
                            if (PyMath.Mod(Math.Abs(meP.Pitch - candCp), 12) is 1 or 2 or 6 or 10 or 11)
                                return false;
                        }
                        return true;
                    }

                    if (!IsCadCpValid(cpPen))
                    {
                        useLandini = false;
                        int[] fallbackPcs =
                        [
                            PyMath.Mod(targetCadPc + 5, 12), PyMath.Mod(targetCadPc + 9, 12),
                            PyMath.Mod(targetCadPc + 10, 12), PyMath.Mod(targetCadPc + 4, 12),
                            PyMath.Mod(targetCadPc + 3, 12), PyMath.Mod(targetCadPc + 7, 12), targetCadPc,
                        ];
                        var fbCands = new List<int>();
                        foreach (int fpc in fallbackPcs.Concat(scalePcs.Where(pc => !fallbackPcs.Contains(pc))))
                        {
                            if (scaleSet.Contains(fpc))
                            {
                                int fbC = PlaceInRange(fpc, Math.Max(46, penLo - 2), penHi, prevContraP);
                                if (IsCadCpValid(fbC))
                                    fbCands.Add(fbC);
                            }
                        }
                        if (fbCands.Count > 0)
                            cpPen = fbCands[0];
                        resPc = PyMath.Mod(targetCadPc - PyMath.Mod(cpPen, 12), 12) <= 2
                            ? targetCadPc
                            : PyMath.Mod(targetCadPc + 7, 12);
                    }

                    pendingResolveP = PyMath.Mod(resPc - PyMath.Mod(cpPen, 12), 12) <= 3
                        ? PlaceInRange(resPc, cpPen + 1, cpPen + 3)
                        : null;

                    int halfB = (penER - sR) / 2;
                    int diat6Pc = scaleSet.Contains(PyMath.Mod(targetCadPc + 9, 12))
                        ? PyMath.Mod(targetCadPc + 9, 12)
                        : PyMath.Mod(targetCadPc + 8, 12);
                    int landiniP = PlaceInRange(diat6Pc, Math.Max(48, cpPen - 3), cpPen - 1);

                    if (useLandini
                        && halfB >= 2
                        && landiniP >= cpPen - 3 && landiniP <= cpPen - 1
                        && melInPen.All(meP => PyMath.Mod(Math.Abs(meP.Pitch - landiniP), 12) is not (1 or 2 or 6 or 10 or 11))
                        && PyMath.Mod(Math.Abs(landiniP - curBpPen), 12) is not (1 or 2 or 5 or 6 or 10 or 11))
                    {
                        newEvents.Add(MakeSynthEv(sR, sR + halfB, cpPen, 75, curContraProg, 0.74, 6, 98, 1));
                        newEvents.Add(MakeSynthEv(sR + halfB, penER, landiniP, 73, curContraProg, 0.72, 6, 98, 1));
                        prevContraP = landiniP;
                    }
                    else
                    {
                        newEvents.Add(MakeSynthEv(sR, penER, cpPen, 75, curContraProg, 0.74, 6, 98, 1));
                        prevContraP = cpPen;
                    }

                    prevMelP = mpPen;
                    prevBeatBp = curBpPen;
                    if (splitMidCad)
                    {
                        int mpRes = lastM?.Pitch ?? mpPen;
                        int curBpRes = GetBassPitchAt(cadSpanStart, mEnd);
                        EmitUltimaContra(cadSpanStart, mEnd, mpRes, curBpRes, isOuvertBar);
                        prevCantusHadB6 = false;
                        break;
                    }
                    prevCantusHadB6 = cantusHasB6Now;
                    continue;
                }

                // Normal beat Contratenor counterpoint scoring
                pendingResolveP = null;
                int loCand = effStyle is "discantus" or "organum" ? Math.Max(43, curBp - 7) : 50;
                int minMelBeatP = melInBeat.Min(e => e.Pitch);
                int hiCand = Math.Min(66, minMelBeatP - 2);
                if (hiCand < loCand)
                {
                    loCand = Math.Max(36, hiCand - 7);
                    hiCand = Math.Max(loCand, hiCand);
                }

                int cp = PlaceInRange(PyMath.Mod(curBp + 7, 12), loCand, hiCand, prevContraP);
                double bestCScore = -999.0;
                for (int candP = loCand; candP <= hiCand; candP++)
                {
                    int candPc = PyMath.Mod(candP, 12);
                    bool allowBMolleFicta = fictaProfile.HasBMolle && cantusHasB6Now && candPc == b6Pc;
                    if (!scaleSet.Contains(candPc) && !allowBMolleFicta)
                        continue;
                    if (PyMath.Mod(Math.Abs(melInBeat[0].Pitch - candP), 12) is 1 or 11)
                        continue;

                    int ivBas = PyMath.Mod(Math.Abs(candP - curBp), 12);
                    double cSc = 0.0;

                    if (prevCantusHadB6 && candPc == nat6Pc) cSc -= 5.0;
                    if (cantusHasB6Now && candPc == nat6Pc) cSc -= 6.0;

                    foreach (var me in melInBeat)
                    {
                        int mIv = PyMath.Mod(Math.Abs(me.Pitch - candP), 12);
                        int ov = Math.Min(eR, me.R1) - Math.Max(sR, me.R0);
                        double w = ov / (double)Math.Max(1, eR - sR);
                        if (mIv is 0 or 7)
                            cSc += ((isStrong || effStyle == "organum") ? 4.5 : 2.8) * w;
                        else if (mIv is 3 or 4 or 8 or 9)
                            cSc += (effStyle == "organum" ? 2.8 : (isStrong ? 3.4 : 4.6)) * w;
                        else if (mIv == 5)
                        {
                            if (candP > curBp && PyMath.Mod(candP - curBp, 12) == 7)
                                cSc += 1.4 * w;
                            else
                                cSc -= 5.0 * w;
                        }
                        else if (mIv is 1 or 11)
                            cSc -= 14.0 * w;
                        else
                            cSc -= 6.5 * w;

                        if (candP < curBp && PyMath.Mod(Math.Abs(me.Pitch - candP), 12) == 5)
                            cSc -= 7.0 * w;
                    }

                    if (ivBas is 7 or 0) cSc += (isStrong || effStyle == "organum") ? 4.8 : 3.6;
                    else if (ivBas is 3 or 4) cSc += effStyle == "organum" ? 2.2 : 3.4;
                    else if (ivBas == 9) cSc += candP > curBp ? 1.8 : -1.5;
                    else if (ivBas == 8) cSc += candP > curBp ? 0.4 : -2.5;
                    else if (ivBas == 5) cSc -= 7.0;
                    else cSc -= 5.5;

                    if (candP > curBp) cSc += 0.8;
                    else if (candP == curBp) cSc -= 1.2;

                    if (prevContraP is int prevCp2)
                    {
                        int dC = candP - prevCp2;
                        int dist = Math.Abs(dC);
                        if (dist is 6 or 10 or 11) cSc -= 9.0;
                        else if (dist is >= 1 and <= 3) cSc += 3.2;
                        else if (dist == 4) cSc += 1.8;
                        else if (dist == 0) cSc += 0.4;
                        else if (dist > 7) cSc -= 3.2;

                        if (prevMelP is int prevMp2)
                        {
                            int dM = mp - prevMp2;
                            int prevIvM = PyMath.Mod(Math.Abs(prevMp2 - prevCp2), 12);
                            int curIvM = PyMath.Mod(Math.Abs(mp - candP), 12);
                            if (curIvM is 0 or 7 && prevIvM == curIvM && dM != 0 && dC != 0 && (dM > 0) == (dC > 0))
                                cSc -= 11.5;
                            else if (curIvM is 0 or 7 && dM != 0 && dC != 0 && (dM > 0) == (dC > 0) && Math.Abs(dM) > 2)
                                cSc -= 6.5;
                            else if (dM != 0 && dC != 0 && (dM > 0) != (dC > 0))
                                cSc += 3.5;
                            else if ((dM == 0) != (dC == 0))
                                cSc += 1.5;
                        }

                        if (prevBeatBp is int prevBbp2)
                        {
                            int dB = curBp - prevBbp2;
                            int prevIvB = PyMath.Mod(Math.Abs(prevCp2 - prevBbp2), 12);
                            int curIvB = PyMath.Mod(Math.Abs(candP - curBp), 12);
                            int upperLeap = candP >= curBp ? Math.Abs(dC) : Math.Abs(dB);
                            if (curIvB is 0 or 7 && prevIvB == curIvB && dB != 0 && dC != 0 && (dB > 0) == (dC > 0))
                                cSc -= 11.0;
                            else if (curIvB is 0 or 7 && dB != 0 && dC != 0 && (dB > 0) == (dC > 0) && upperLeap > 2)
                                cSc -= 6.5;
                        }
                    }

                    if (cSc > bestCScore)
                    {
                        bestCScore = cSc;
                        cp = candP;
                    }
                }

                // Complementary Rhythm Diminution / Half-Bar Hoketus / Contrary-Motion Subdivision
                bool cantusHeldBeat = melInBeat.Count == 1
                    && (melInBeat[0].R1 - melInBeat[0].R0) >= barBeatRows
                    && melInBeat[0].R0 <= sR && melInBeat[0].R1 >= eR;
                int halfBeat = (eR - sR) / 2;
                int hoketusMin = Math.Max(2, barBeatRows / 2);
                bool cantusInH1 = melInBeat.Any(e => e.R0 < sR + halfBeat && e.R1 > sR);
                bool cantusInH2 = melInBeat.Any(e => e.R0 < eR && e.R1 > sR + halfBeat);
                bool halfBarRestHoketus = (halfBeat >= hoketusMin) && (cantusInH1 != cantusInH2);
                bool isOpeningStrum = mStart >= firstBarR0 && curBarInPhrase == 0 && bIdx == 0
                    && effStyle is "discantus" or "bordun" or "estampie"
                    && curContraProg is 24 or 46 or 105;

                double ScoreDimCp2(int cand2, int refMelP, int refCp)
                {
                    if (cand2 < loCand || cand2 > refMelP - 2 || cand2 == refCp)
                        return -999.0;
                    if (Math.Abs(cand2 - refCp) is 6 or 10 or 11)
                        return -999.0;
                    int ivM2 = PyMath.Mod(Math.Abs(refMelP - cand2), 12);
                    int ivB2 = PyMath.Mod(Math.Abs(cand2 - curBp), 12);
                    if (ivM2 is 1 or 2 or 6 or 10 or 11 || ivB2 is 1 or 2 or 5 or 6 or 10 or 11)
                        return -999.0;
                    if (refMelP != mp)
                    {
                        int dmD = refMelP - mp;
                        int dcD = cand2 - refCp;
                        int ivM1 = PyMath.Mod(Math.Abs(mp - refCp), 12);
                        if (ivM2 is 0 or 7 && ivM1 == ivM2 && dmD != 0 && dcD != 0 && (dmD > 0) == (dcD > 0))
                            return -999.0;
                    }
                    double scD = (ivM2 is 3 or 4 or 8 or 9 ? 4.0 : 2.5) + (ivB2 is 0 or 7 ? 3.5 : 2.0);
                    int dStep = Math.Abs(cand2 - refCp);
                    scD += (dStep is >= 1 and <= 3) ? 3.0 : -2.0;
                    return scD;
                }

                if (halfBarRestHoketus && !isOpeningStrum && effStyle != "organum")
                {
                    int hDir = cp < mp - 5 ? 1 : -1;
                    int? PickHoketus(int dir1, int dir2)
                    {
                        int[] hCands = [StepScalePitch(cp, dir1), StepScalePitch(cp, dir2)];
                        int? hBest = null;
                        double hBestSc = -999.0;
                        foreach (int hc in hCands)
                        {
                            if (hc < loCand || hc > 66 || hc == cp || Math.Abs(hc - cp) is 6 or 10 or 11)
                                continue;
                            int ivHb = PyMath.Mod(Math.Abs(hc - curBp), 12);
                            if (ivHb is 1 or 2 or 5 or 6 or 10 or 11)
                                continue;
                            double scH = (ivHb is 0 or 7 ? 3.5 : 2.5) + (Math.Abs(hc - cp) is >= 1 and <= 3 ? 3.0 : 0.0);
                            if (scH > hBestSc)
                            {
                                hBestSc = scH;
                                hBest = hc;
                            }
                        }
                        return hBest;
                    }

                    if (cantusInH1 && !cantusInH2)
                    {
                        int? hBest = PickHoketus(hDir, -hDir);
                        if (hBest is int hb)
                        {
                            newEvents.Add(MakeSynthEv(sR, sR + halfBeat, cp, 73, curContraProg, 0.71, 6, 98, 1));
                            newEvents.Add(MakeSynthEv(sR + halfBeat, eR, hb, 76, curContraProg, 0.74, 6, 98, 1));
                            prevContraP = hb;
                            prevMelP = mp;
                            prevBeatBp = curBp;
                            prevCantusHadB6 = cantusHasB6Now;
                            continue;
                        }
                    }
                    else if (cantusInH2 && !cantusInH1)
                    {
                        int? hBest = PickHoketus(-hDir, hDir);
                        if (hBest is int hb)
                        {
                            newEvents.Add(MakeSynthEv(sR, sR + halfBeat, hb, 73, curContraProg, 0.71, 6, 98, 1));
                            newEvents.Add(MakeSynthEv(sR + halfBeat, eR, cp, 76, curContraProg, 0.74, 6, 98, 1));
                            prevContraP = cp;
                            prevMelP = mp;
                            prevBeatBp = curBp;
                            prevCantusHadB6 = cantusHasB6Now;
                            continue;
                        }
                    }
                }
                else if (cantusHeldBeat && !isOpeningStrum && strophicActive && halfBeat >= 2 && effStyle != "organum")
                {
                    int dimDir = cp < mp - 5 ? 1 : -1;
                    int[] dimCands =
                    [
                        StepScalePitch(cp, dimDir),
                        StepScalePitch(cp, -dimDir),
                        StepScalePitch(StepScalePitch(cp, dimDir), dimDir),
                    ];
                    int bestCp2 = dimCands.MaxBy(c2 => ScoreDimCp2(c2, mp, cp));
                    if (ScoreDimCp2(bestCp2, mp, cp) > -100.0)
                    {
                        newEvents.Add(MakeSynthEv(sR, sR + halfBeat, cp, 74, curContraProg, 0.72, 6, 98, 1));
                        newEvents.Add(MakeSynthEv(sR + halfBeat, eR, bestCp2, 71, curContraProg, 0.69, 6, 98, 1));
                        prevContraP = bestCp2;
                        prevMelP = mp;
                        prevBeatBp = curBp;
                        prevCantusHadB6 = cantusHasB6Now;
                        continue;
                    }
                }
                else if (melInBeat.Count >= 2 && !isOpeningStrum && halfBeat >= 2 && effStyle != "organum")
                {
                    int mp2 = melInBeat[^1].Pitch;
                    bool clashesHalf2 = PyMath.Mod(Math.Abs(mp2 - cp), 12) is 1 or 2 or 6 or 10 or 11 || cp >= mp2 - 1;
                    if (clashesHalf2 || (strophicActive && mp2 != mp && bIdx % 2 == 1))
                    {
                        int cDir = mp2 > mp ? -1 : 1;
                        int[] dimCands2 =
                        [
                            StepScalePitch(cp, cDir),
                            StepScalePitch(cp, -cDir),
                            StepScalePitch(StepScalePitch(cp, cDir), cDir),
                        ];
                        int bestCp2 = dimCands2.MaxBy(c2 => ScoreDimCp2(c2, mp2, cp));
                        if (ScoreDimCp2(bestCp2, mp2, cp) > -100.0)
                        {
                            newEvents.Add(MakeSynthEv(sR, sR + halfBeat, cp, 74, curContraProg, 0.72, 6, 98, 1));
                            newEvents.Add(MakeSynthEv(sR + halfBeat, eR, bestCp2, 72, curContraProg, 0.70, 6, 98, 1));
                            prevContraP = bestCp2;
                            prevMelP = mp2;
                            prevBeatBp = curBp;
                            prevCantusHadB6 = cantusHasB6Now;
                            continue;
                        }
                    }
                }

                if (isOpeningStrum && cp >= curBp && cp < 55 && cp + 12 <= mp - 5)
                    cp += 12;

                prevContraP = cp;
                prevMelP = mp;
                prevBeatBp = curBp;
                prevCantusHadB6 = cantusHasB6Now;
                newEvents.Add(MakeSynthEv(sR, eR, cp, 74, curContraProg, 0.72, 6, 98, 1));

                if (isOpeningStrum && cp >= 55)
                {
                    int[] strumTries = effStyle == "bordun" ? [7] : [7, 4, 3];
                    foreach (int ivTry in strumTries)
                    {
                        int cpHi = cp + ivTry;
                        int basIv = PyMath.Mod(Math.Abs(cpHi - curBp), 12);
                        bool basOk = effStyle == "bordun" ? (basIv is 0 or 7) : (basIv is 0 or 3 or 4 or 7 or 8 or 9);
                        if (scaleSet.Contains(PyMath.Mod(cpHi, 12))
                            && cpHi <= mp - 2
                            && PyMath.Mod(Math.Abs(mp - cpHi), 12) is not (1 or 2 or 6 or 10 or 11)
                            && basOk)
                        {
                            var evOver = MakeSynthEv(sR, eR, cpHi, 73, curContraProg, 0.71, 6, 98, 1);
                            evOver.Extra["is_strum_overtone"] = true;
                            newEvents.Add(evOver);
                            break;
                        }
                    }
                }
            }
        }

        // Merge consecutive Tenor/Bordun (trk == 99) events in bordun/organum
        if (effStyle is "bordun" or "organum")
        {
            var cadenceEnds = barInfo.Where(bi => bi.IsCadence).Select(bi => bi.MEnd).ToHashSet();
            var tenor99 = newEvents.Where(e => IsSynthAccompany(e) && e.Trk == 99).OrderBy(x => x.R0).ToList();
            var otherEvs = newEvents.Where(e => !(IsSynthAccompany(e) && e.Trk == 99)).ToList();
            var merged99 = new List<QuantizedEvent>();
            foreach (var e in tenor99)
            {
                bool canMerge =
                    merged99.Count > 0
                    && e.R0 <= merged99[^1].R1
                    && e.Pitch == merged99[^1].Pitch
                    && e.Prog == merged99[^1].Prog
                    && (
                        effStyle == "bordun"
                        || (e.R1 - merged99[^1].R0 <= barRows * 4 && !cadenceEnds.Contains(merged99[^1].R1))
                    );
                if (canMerge)
                {
                    merged99[^1].R1 = Math.Max(merged99[^1].R1, e.R1);
                    merged99[^1].Vel = Math.Max(merged99[^1].Vel, e.Vel);
                    merged99[^1].Dyn = Math.Max(merged99[^1].Dyn, e.Dyn);
                    if (IsTruthyExtra(e, "is_ouvert"))
                        merged99[^1].Extra["is_ouvert"] = true;
                }
                else
                {
                    merged99.Add(e);
                }
            }
            newEvents = [.. otherEvs, .. merged99];
        }

        int clampedSids = PyMath.Clamp(numSids, 1, 3);
        if (clampedSids >= 2)
        {
            var msEvents = SynthesizeMultisidConsortVoices(
                newEvents,
                leadEvs,
                barInfo,
                scaleSet,
                finalis,
                effStyle,
                barRows,
                beatRows,
                numBeats,
                allProgs,
                contraProg,
                bassProg,
                isBrass,
                isShawm,
                isKrummOrig,
                clampedSids);
            newEvents.AddRange(msEvents);
        }

        newEvents.AddRange(percEvs);
        return (newEvents, effStyle);
    }

    private static List<QuantizedEvent> SynthesizeMultisidConsortVoices(
        List<QuantizedEvent> newEvents,
        List<QuantizedEvent> leadEvs,
        List<BarInfo> barInfo,
        HashSet<int> scaleSet,
        int finalis,
        string effStyle,
        int barRows,
        int beatRows,
        int numBeats,
        HashSet<int> allProgs,
        int contraProg,
        int bassProg,
        bool isBrass,
        bool isShawm,
        bool isKrummOrig,
        int numSids)
    {
        if (barInfo.Count == 0 || newEvents.Count == 0)
            return [];

        var usedProgs = new HashSet<int>(allProgs) { contraProg, bassProg };
        int PickDistinct(int[] candidates, int fallback)
        {
            foreach (int p in candidates)
            {
                if (usedProgs.Add(p))
                    return p;
            }
            return fallback;
        }

        bool isHaut = isBrass || isShawm || isKrummOrig;
        int triplumProg, drone5Prog, coriProg, subbassProg;
        if (effStyle == "organum")
        {
            triplumProg = PickDistinct([52, 41, 16, 74], 41);
            drone5Prog = PickDistinct([19, 16, 42, 70], 19);
            coriProg = PickDistinct([16, 52, 74, 41], 16);
            subbassProg = PickDistinct([19, 70, 52, 42], 19);
        }
        else if (effStyle == "estampie" && isHaut)
        {
            triplumProg = PickDistinct([68, 56, 74, 20], 68);
            drone5Prog = PickDistinct([20, 57, 70, 42], 20);
            coriProg = PickDistinct([56, 68, 74, 57], 56);
            subbassProg = PickDistinct([70, 20, 57, 42], 70);
        }
        else if (effStyle == "bordun")
        {
            triplumProg = PickDistinct([46, 74, 41, 105], 46);
            drone5Prog = PickDistinct([70, 20, 42, 32], 70);
            coriProg = PickDistinct([74, 40, 46, 41], 74);
            subbassProg = PickDistinct([20, 70, 42, 32], 20);
        }
        else
        {
            triplumProg = PickDistinct([46, 74, 41, 40, 105], 46);
            drone5Prog = PickDistinct([42, 32, 46, 70], 42);
            coriProg = PickDistinct([74, 40, 46, 105], 74);
            subbassProg = PickDistinct([32, 42, 70, 20], 32);
        }

        var coreEvs = newEvents.Where(e => !GmPrograms.AllPercProgs.Contains(e.Prog)).ToList();
        var tenorEvs = coreEvs.Where(e => e.PrefCh == 2 || e.Trk == 99).ToList();
        var contraEvs = coreEvs.Where(e => e.PrefCh == 1 || e.Trk == 98).ToList();

        static List<QuantizedEvent> SoundingAt(List<QuantizedEvent> evList, int sR, int eR) =>
            evList.Where(e => e.R0 < eR && e.R1 > sR).ToList();

        int StepScale(int pFrom, int direction = 1)
        {
            for (int d = 1; d <= 4; d++)
            {
                int cand = pFrom + direction * d;
                if (scaleSet.Contains(PyMath.Mod(cand, 12)))
                    return cand;
            }
            return pFrom + 2 * direction;
        }

        static QuantizedEvent MakeMsEv(int r0, int r1, int pitch, int vel, int prog, double dyn, int prio, int trk, int prefCh, int pan)
        {
            var ev = new QuantizedEvent
            {
                R0 = r0,
                R1 = r1,
                Pitch = pitch,
                Vel = vel,
                Prog = prog,
                Progs = [prog],
                Dyn = dyn,
                Prio = prio,
                Trk = trk,
                PrefCh = prefCh,
                LockCh = 1,
                Pan = pan,
                IsAccompaniment = true,
            };
            ev.Extra["is_synth_accompany"] = true;
            ev.Extra["has_explicit_pan"] = true;
            return ev;
        }

        var msEvents = new List<QuantizedEvent>();
        int? prevTripP = null;
        int? prevCantP = null;
        int? prevTenP = null;
        int? prevConP = null;

        foreach (var bi in barInfo)
        {
            int mStart = bi.MStart;
            int mEnd = bi.MEnd;
            bool isCadence = bi.IsCadence;
            bool isOuvertBar = bi.IsOuvert;
            int pIdx = bi.PhraseIdx;
            int curBarInPhrase = bi.BarInPhrase;

            var mCore = SoundingAt(coreEvs, mStart, mEnd);
            if (mCore.Count == 0)
            {
                prevTripP = null;
                prevCantP = null;
                prevTenP = null;
                prevConP = null;
                continue;
            }

            int barNumBeats = numBeats;
            int barBeatRows = beatRows;
            if (effStyle == "estampie" && barRows >= 12 && barRows % 4 == 0 && numBeats == 2)
            {
                barNumBeats = 4;
                barBeatRows = barRows / 4;
            }

            var beatSpans = new List<(int SR, int ER)>();
            if (isCadence)
            {
                beatSpans.Add((mStart, mEnd));
            }
            else
            {
                for (int bIdx = 0; bIdx < barNumBeats; bIdx++)
                {
                    int sR = mStart + bIdx * barBeatRows;
                    int eR = Math.Min(mEnd, sR + barBeatRows);
                    if (sR < mEnd)
                        beatSpans.Add((sR, eR));
                }
            }

            // Voice 4 (Ch 3, trk 96): Triplum / Descant (SID 2 Right)
            for (int bIdx = 0; bIdx < beatSpans.Count; bIdx++)
            {
                var (sR, eR) = beatSpans[bIdx];
                var bLead = SoundingAt(leadEvs, sR, eR);
                var bTen = SoundingAt(tenorEvs, sR, eR);
                var bCon = SoundingAt(contraEvs, sR, eR);
                var bAll = SoundingAt(coreEvs, sR, eR);
                if (bAll.Count == 0) continue;

                int mp = bLead.Count > 0 ? bLead[0].Pitch : bAll.Max(e => e.Pitch);
                int tp = bTen.Count > 0 ? bTen.Min(e => e.Pitch) : bAll.Min(e => e.Pitch);
                int? cp = bCon.Count > 0 ? bCon[0].Pitch : null;
                bool isStrong = bIdx == 0;

                int loT = Math.Max(50, tp + 7);
                int hiT = Math.Min(81, mp + (effStyle is "discantus" or "estampie" ? 4 : 0));
                if (hiT < loT)
                    loT = Math.Max(48, hiT - 7);

                int? bestP = null;
                double bestSc = -999.0;
                for (int cand = loT; cand <= hiT; cand++)
                {
                    if (!scaleSet.Contains(PyMath.Mod(cand, 12))) continue;
                    if (cand == mp || cand == tp || (cp is int cpv && cand == cpv)) continue;

                    int ivM = PyMath.Mod(Math.Abs(mp - cand), 12);
                    int ivT = PyMath.Mod(Math.Abs(cand - tp), 12);
                    int? ivC = cp is int cpv2 ? PyMath.Mod(Math.Abs(cand - cpv2), 12) : null;

                    if (ivT is 1 or 2 or 5 or 6 or 10 or 11) continue;
                    if (ivM is 1 or 2 or 6 or 10 or 11) continue;
                    if (ivC is int ivCv && ivCv is 1 or 2 or 6 or 10 or 11) continue;

                    double sc = 0.0;
                    if (isCadence && !isOuvertBar)
                    {
                        sc += (ivT is 0 or 7 && ivM is 0 or 7) ? 14.0 : -12.0;
                    }
                    else
                    {
                        if (ivT is 0 or 7) sc += isStrong ? 4.5 : 3.0;
                        else if (ivT is 3 or 4 or 8 or 9) sc += isStrong ? 3.5 : 4.5;

                        if (cp is not null && ivC is int ivCv2)
                        {
                            if (ivCv2 is 3 or 4 or 5 or 7 or 8 or 9) sc += 3.2;
                            else if (ivCv2 == 0) sc -= 2.5;
                        }

                        if (cp is int cpv3 && cand >= cpv3 + 2 && cand <= mp - 2) sc += 3.5;
                        else if (cand <= mp - 3) sc += 2.0;

                        if (ivM is 3 or 4 or 8 or 9) sc += 2.6;
                        else if (ivM is 0 or 7) sc += isStrong ? 1.5 : 0.5;
                    }

                    if (prevTripP is int prevTp)
                    {
                        int dt = cand - prevTp;
                        int dist = Math.Abs(dt);
                        if (dist is 6 or 10 or 11) sc -= 9.5;
                        else if (dist is >= 1 and <= 3) sc += 3.5;
                        else if (dist == 0) sc += effStyle == "organum" ? 0.6 : -0.4;
                        else if (dist > 7) sc -= 4.0;

                        if (prevCantP is int prevMp)
                        {
                            int dm = mp - prevMp;
                            int prevIvM = PyMath.Mod(Math.Abs(prevMp - prevTp), 12);
                            if (ivM is 0 or 7 && prevIvM == ivM && dm != 0 && dt != 0 && (dm > 0) == (dt > 0))
                                sc -= 14.0;
                            else if (dm != 0 && dt != 0 && (dm > 0) != (dt > 0))
                                sc += 3.2;
                        }
                        if (prevTenP is int prevTen)
                        {
                            int db = tp - prevTen;
                            int prevIvT = PyMath.Mod(Math.Abs(prevTp - prevTen), 12);
                            if (ivT is 0 or 7 && prevIvT == ivT && db != 0 && dt != 0 && (db > 0) == (dt > 0))
                                sc -= 14.0;
                        }
                        if (prevConP is int prevCon && cp is int cpv4 && ivC is int ivCv3)
                        {
                            int dc = cpv4 - prevCon;
                            int prevIvC = PyMath.Mod(Math.Abs(prevTp - prevCon), 12);
                            if (ivCv3 is 0 or 7 && prevIvC == ivCv3 && dc != 0 && dt != 0 && (dc > 0) == (dt > 0))
                                sc -= 12.0;
                        }
                    }

                    if (sc > bestSc)
                    {
                        bestSc = sc;
                        bestP = cand;
                    }
                }

                if (bestP is int bpVal && bestSc > -20.0)
                {
                    int halfB = (eR - sR) / 2;
                    bool cantusHeld = bLead.Count == 1 && bLead[0].R0 <= sR && bLead[0].R1 >= eR;
                    bool didDim = false;
                    int barPos = barInfo.IndexOf(bi);
                    if (cantusHeld && !isCadence && halfB >= 2 && effStyle is "discantus" or "estampie" && (barPos + bIdx) % 2 == 1)
                    {
                        int stepDir = bpVal > mp - 4 ? -1 : 1;
                        int pt2 = StepScale(bpVal, stepDir);
                        if (pt2 >= loT && pt2 <= hiT && pt2 != mp && pt2 != tp && (cp is null || pt2 != cp)
                            && PyMath.Mod(Math.Abs(pt2 - tp), 12) is not (1 or 2 or 5 or 6 or 10 or 11)
                            && PyMath.Mod(Math.Abs(pt2 - mp), 12) is not (1 or 2 or 6 or 10 or 11))
                        {
                            msEvents.Add(MakeMsEv(sR, sR + halfB, bpVal, 70, triplumProg, 0.68, 6, 96, 3, 96));
                            msEvents.Add(MakeMsEv(sR + halfB, eR, pt2, 66, triplumProg, 0.64, 6, 96, 3, 96));
                            prevTripP = pt2;
                            didDim = true;
                        }
                    }
                    if (!didDim)
                    {
                        msEvents.Add(MakeMsEv(sR, eR, bpVal, 70, triplumProg, 0.68, 6, 96, 3, 96));
                        prevTripP = bpVal;
                    }
                    prevCantP = mp;
                    prevTenP = tp;
                    prevConP = cp;
                }
            }

            // Voice 5 (Ch 4, trk 95): Sub-Bordun / Resonant Fifth-Pedal (SID 2 Right)
            var barTen = SoundingAt(tenorEvs, mStart, mEnd);
            int barRootP;
            if (effStyle == "bordun")
            {
                barRootP = 36 + finalis;
                while (barRootP < 40) barRootP += 12;
                int fifthP = barRootP + 7;
                if (!scaleSet.Contains(PyMath.Mod(fifthP, 12)))
                    fifthP = barRootP + 12;
                msEvents.Add(MakeMsEv(mStart, mEnd, PyMath.Clamp(fifthP, 33, 64), 66, drone5Prog, 0.64, 5, 95, 4, 92));
            }
            else if (effStyle == "organum")
            {
                barRootP = barTen.Count > 0 ? barTen.Min(e => e.Pitch) : (36 + finalis);
                int fifthP = barRootP + 7;
                if (!scaleSet.Contains(PyMath.Mod(fifthP, 12)))
                    fifthP = barRootP >= 48 ? barRootP - 12 : barRootP + 12;
                if (fifthP > 60 && barRootP >= 48)
                    fifthP = barRootP - 12;
                msEvents.Add(MakeMsEv(mStart, mEnd, PyMath.Clamp(fifthP, 33, 64), 66, drone5Prog, 0.64, 5, 95, 4, 92));
            }
            else if (effStyle == "estampie" && !isCadence && beatSpans.Count >= 2)
            {
                barRootP = barTen.Count > 0 ? barTen.Min(e => e.Pitch) : (36 + finalis);
                int[] offBeats = beatSpans.Count >= 4 ? [1, 3] : [1];
                foreach (int obI in offBeats)
                {
                    var (sR, eR) = beatSpans[obI];
                    var btHere = SoundingAt(tenorEvs, sR, eR);
                    int rp = btHere.Count > 0 ? btHere.Min(e => e.Pitch) : barRootP;
                    int p5 = rp + 7;
                    if (!scaleSet.Contains(PyMath.Mod(p5, 12)))
                        p5 = rp < 46 ? rp + 12 : rp - 12;
                    int artEnd = (eR - sR >= 3) ? Math.Max(sR + 1, eR - 1) : eR;
                    msEvents.Add(MakeMsEv(sR, artEnd, PyMath.Clamp(p5, 34, 62), 70, drone5Prog, 0.68, 5, 95, 4, 92));
                }
            }
            else
            {
                barRootP = barTen.Count > 0 ? barTen.Min(e => e.Pitch) : (36 + finalis);
                int[] pulseBeats = (isCadence || beatSpans.Count <= 2) ? [0] : [0, beatSpans.Count / 2];
                foreach (int pbI in pulseBeats)
                {
                    var (sR, eR) = beatSpans[pbI];
                    int spanEnd = (isCadence || pulseBeats.Length == 1)
                        ? mEnd
                        : (pbI == 0 ? beatSpans[pulseBeats[1]].SR : mEnd);
                    var btHere = SoundingAt(tenorEvs, sR, eR);
                    int rp = btHere.Count > 0 ? btHere.Min(e => e.Pitch) : barRootP;
                    int p5 = rp + 7;
                    if (!scaleSet.Contains(PyMath.Mod(p5, 12)))
                        p5 = rp < 46 ? rp + 12 : rp - 12;
                    msEvents.Add(MakeMsEv(sR, spanEnd, PyMath.Clamp(p5, 34, 62), pbI == 0 ? 68 : 62, drone5Prog, pbI == 0 ? 0.66 : 0.60, 5, 95, 4, 92));
                }
            }

            // Triple-SID Only (SID 3 Center Ch 6 & Ch 7)
            if (numSids >= 3)
            {
                if (isCadence || (pIdx % 2 == 1 && curBarInPhrase >= 1))
                {
                    foreach (var le in SoundingAt(leadEvs, mStart, mEnd))
                    {
                        int r0C = Math.Max(mStart, le.R0);
                        int r1C = Math.Min(mEnd, le.R1);
                        if (r1C <= r0C) continue;
                        int cP = (effStyle == "organum" && le.Pitch >= 64) ? le.Pitch - 12 : le.Pitch;
                        msEvents.Add(MakeMsEv(r0C, r1C, PyMath.Clamp(cP, 45, 84), isCadence ? 68 : 64, coriProg, isCadence ? 0.66 : 0.62, 5, 94, 6, 64));
                    }
                }

                int subP = barRootP >= 45 ? barRootP - 12 : barRootP;
                if (isCadence || effStyle is "bordun" or "organum" || curBarInPhrase % 2 == 0)
                {
                    msEvents.Add(MakeMsEv(mStart, mEnd, PyMath.Clamp(subP, 31, 52), isCadence ? 72 : 66, subbassProg, isCadence ? 0.70 : 0.64, 5, 93, 7, 64));
                }
            }
        }

        if (effStyle is "bordun" or "organum" && msEvents.Count > 0)
        {
            var cadenceEnds = barInfo.Where(bi => bi.IsCadence).Select(bi => bi.MEnd).ToHashSet();
            var mergedAll = new List<QuantizedEvent>();
            foreach (int mergeTrk in new[] { 95, 93 })
            {
                var tEvs = msEvents.Where(e => e.Trk == mergeTrk).OrderBy(x => x.R0).ToList();
                var mergedT = new List<QuantizedEvent>();
                foreach (var e in tEvs)
                {
                    bool canMerge =
                        mergedT.Count > 0
                        && e.R0 <= mergedT[^1].R1
                        && e.Pitch == mergedT[^1].Pitch
                        && e.Prog == mergedT[^1].Prog
                        && (
                            effStyle == "bordun"
                            || (e.R1 - mergedT[^1].R0 <= barRows * 4 && !cadenceEnds.Contains(mergedT[^1].R1))
                        );
                    if (canMerge)
                    {
                        mergedT[^1].R1 = Math.Max(mergedT[^1].R1, e.R1);
                        mergedT[^1].Vel = Math.Max(mergedT[^1].Vel, e.Vel);
                        mergedT[^1].Dyn = Math.Max(mergedT[^1].Dyn, e.Dyn);
                    }
                    else
                    {
                        mergedT.Add(e);
                    }
                }
                mergedAll.AddRange(mergedT);
            }
            var otherMs = msEvents.Where(e => e.Trk is not (95 or 93)).ToList();
            msEvents = [.. otherMs, .. mergedAll];
        }

        return msEvents;
    }

    public static (List<QuantizedEvent> Events, int NewTotalRows, int? StropheStride) ExpandShortPieceStrophes(
        IReadOnlyList<QuantizedEvent> quantizedEvents,
        int totalRows,
        int division = 480,
        int grid = 120,
        string? midiPath = null,
        MidiMetadata? midiMeta = null,
        string accompanyStyle = "auto",
        int numSids = 1)
    {
        if (quantizedEvents.Count == 0)
            return ([.. quantizedEvents.Select(e => e.Clone())], totalRows, null);

        var meter = ExtractMeterAndKey(midiMeta, midiPath, quantizedEvents, division, grid);
        int barRows = meter.BarRows;
        int beatRows = meter.BeatRows;
        bool isTriple = meter.IsTriple;
        bool isCompoundDuple = meter.IsCompoundDuple;
        int numBeats = meter.NumBeats;

        var melEvs = quantizedEvents.Where(e => !GmPrograms.AllPercProgs.Contains(e.Prog)).ToList();
        var percEvs = quantizedEvents.Where(e => GmPrograms.AllPercProgs.Contains(e.Prog)).ToList();
        if (melEvs.Count == 0)
            return ([.. quantizedEvents.Select(e => e.Clone())], totalRows, null);

        int firstR0 = melEvs.Min(e => e.R0);
        int pickupRows = DetectPickupRows(melEvs, midiMeta, division, grid, barRows, meter.TsNum, meter.TsDen, firstR0);
        int maxMelR1 = melEvs.Max(e => e.R1);
        int stropheStride = (maxMelR1 > barRows && PyMath.Mod(maxMelR1, barRows) is > 0 and <= 2)
            ? (maxMelR1 / barRows) * barRows
            : Math.Max(barRows, ((maxMelR1 + barRows - 1) / barRows) * barRows);

        var byTrk = new Dictionary<int, List<QuantizedEvent>>();
        foreach (var e in melEvs)
        {
            if (!byTrk.TryGetValue(e.Trk, out var list))
            {
                list = [];
                byTrk[e.Trk] = list;
            }
            list.Add(e);
        }
        int maxTLen = byTrk.Values.Max(v => v.Count);
        int leadTrk = byTrk.Keys.MaxBy(t =>
            (byTrk[t].Any(x => x.PrefCh == 0) ? 100.0 : 0.0)
            + byTrk[t].Average(x => x.Pitch)
            + (byTrk[t].Count >= 0.4 * maxTLen ? 12.0 : -24.0));
        int? bassTrk = byTrk.Count >= 2
            ? byTrk.Keys.Where(t => t != leadTrk).MinBy(t => byTrk[t].Average(x => x.Pitch))
            : null;
        var trkAvgP = byTrk.ToDictionary(kv => kv.Key, kv => kv.Value.Average(x => x.Pitch));

        var leadByR0 = new Dictionary<int, QuantizedEvent>();
        foreach (var x in byTrk[leadTrk])
        {
            if (!leadByR0.TryGetValue(x.R0, out var cur) || x.Pitch > cur.Pitch)
                leadByR0[x.R0] = x;
        }
        var leadSorted = leadByR0.Keys.OrderBy(k => k).Select(k => leadByR0[k]).ToList();

        var modeInfo = DetectMedievalMode(melEvs, leadSorted, meter.KsSf, meter.KsMi, beatRows);
        int finalisPc = modeInfo.Finalis;
        string modeName = modeInfo.ModeName;
        var scaleSet = modeInfo.ScalePcs.ToHashSet();
        int taborPitch = 36 + finalisPc;
        bool isHomogeneousMel = melEvs.Select(e => e.Prog).Distinct().Count() == 1;

        var allProgs = melEvs.SelectMany(e => EffectiveProgs(e)).ToHashSet();
        string baseName = Path.GetFileName(midiPath ?? string.Empty).ToLowerInvariant();
        double pieceBpm = (midiMeta is not null && midiMeta.Bpm > 0) ? midiMeta.Bpm : 100.0;
        var origTrks = melEvs.Where(e => !IsSynthAccompany(e) && e.Trk != 97).Select(e => e.Trk).ToHashSet();
        bool hasAnySynth = melEvs.Any(IsSynthAccompany);
        bool isCourtlyPoly = origTrks.Count >= 3 && !hasAnySynth;

        bool isSacred =
            accompanyStyle == "organum"
            || SacredKeywords.Any(k => baseName.Contains(k, StringComparison.Ordinal))
            || (
                (allProgs.Overlaps(GmPrograms.Organs) || allProgs.Overlaps(GmPrograms.Choirs))
                && accompanyStyle != "estampie"
                && !(isCompoundDuple && pieceBpm >= 115.0)
                && !DanceKeywords.Any(k => baseName.Contains(k, StringComparison.Ordinal))
            );
        bool isSerenePiece = isSacred || pieceBpm <= 84.0 || SereneKeywords.Any(k => baseName.Contains(k, StringComparison.Ordinal));
        bool isHautEnsemble = (allProgs.Overlaps(GmPrograms.Cornetts) || allProgs.Overlaps(GmPrograms.Sackbuts) || allProgs.Overlaps(GmPrograms.Shawms)) && !isSacred;

        int Strophe1ConsortProg(int prog, bool isLead, bool isBass)
        {
            if (!isHomogeneousMel || isLead) return prog;
            if (isSacred) return isBass ? 52 : 16;
            if (isHautEnsemble)
            {
                if (isBass) return GmPrograms.Krummhorn.Contains(prog) ? 20 : 70;
                return 57;
            }
            if (isBass)
            {
                if (GmPrograms.Cornetts.Contains(prog) || GmPrograms.Sackbuts.Contains(prog)) return 57;
                if (GmPrograms.Organs.Contains(prog) || GmPrograms.Krummhorn.Contains(prog) || GmPrograms.Choirs.Contains(prog) || GmPrograms.Shawms.Contains(prog)) return 70;
                if (GmPrograms.Violins.Contains(prog) || GmPrograms.Gambas.Contains(prog) || GmPrograms.Cellos.Contains(prog)) return 42;
                return 32;
            }
            if (GmPrograms.Cornetts.Contains(prog) || GmPrograms.Sackbuts.Contains(prog)) return 68;
            if (GmPrograms.Violins.Contains(prog) || GmPrograms.Gambas.Contains(prog) || GmPrograms.Cellos.Contains(prog)) return 41;
            if ((GmPrograms.Choirs.Contains(prog) || GmPrograms.Organs.Contains(prog) || GmPrograms.Krummhorn.Contains(prog)) && byTrk.Count >= 3) return 41;
            if (GmPrograms.Flutes.Contains(prog) || GmPrograms.Choirs.Contains(prog)) return 24;
            if (GmPrograms.Lutes.Contains(prog)) return 105;
            return 24;
        }

        int SwapStrophe2Prog(int prog, bool isLead, bool isBass)
        {
            if (isSacred)
            {
                if (isBass) return prog == 52 ? 70 : 52;
                if (isLead) return !GmPrograms.Choirs.Contains(prog) ? 52 : 16;
                return prog != 41 ? 41 : 16;
            }
            if (accompanyStyle == "bordun" || allProgs.Overlaps(GmPrograms.Bagpipes) || allProgs.Overlaps(GmPrograms.HurdyGurdy))
            {
                if (isBass) return prog != 20 ? 20 : 70;
                if (isLead)
                {
                    if (GmPrograms.Bagpipes.Contains(prog) || GmPrograms.HurdyGurdy.Contains(prog) || GmPrograms.Shawms.Contains(prog)) return 79;
                    return !GmPrograms.Violins.Contains(prog) ? 40 : 73;
                }
                return GmPrograms.Lutes.Contains(prog) ? 105 : 24;
            }
            if (isHautEnsemble)
            {
                if (isBass) return prog != 20 ? 20 : 70;
                if (isLead) return !GmPrograms.Cornetts.Contains(prog) ? 59 : 68;
                return prog != 57 ? 57 : 20;
            }
            if (isBass)
            {
                if (GmPrograms.Cellos.Contains(prog) || GmPrograms.Gambas.Contains(prog)) return 70;
                if (GmPrograms.Dulzian.Contains(prog)) return 32;
                return 42;
            }
            if (isLead)
            {
                if (GmPrograms.Flutes.Contains(prog) || GmPrograms.Pianos.Contains(prog) || GmPrograms.Virginal.Contains(prog)) return 40;
                if (GmPrograms.Shawms.Contains(prog) || GmPrograms.Bagpipes.Contains(prog) || GmPrograms.Chalumeau.Contains(prog)) return 79;
                if (GmPrograms.Violins.Contains(prog) || GmPrograms.Gambas.Contains(prog) || GmPrograms.HurdyGurdy.Contains(prog))
                    return GmPrograms.Gambas.Contains(prog) ? 73 : (GmPrograms.HurdyGurdy.Contains(prog) ? 79 : 74);
                if (GmPrograms.Lutes.Contains(prog) || GmPrograms.Harps.Contains(prog) || GmPrograms.Psaltery.Contains(prog) || GmPrograms.Dulcimer.Contains(prog))
                    return 40;
                return 73;
            }
            if (GmPrograms.Lutes.Contains(prog)) return 105;
            if (GmPrograms.Psaltery.Contains(prog)) return 46;
            if (GmPrograms.Harps.Contains(prog)) return 41;
            if (GmPrograms.Flutes.Contains(prog) || GmPrograms.Chalumeau.Contains(prog)) return 79;
            if (GmPrograms.Violins.Contains(prog) || GmPrograms.Gambas.Contains(prog) || GmPrograms.Cellos.Contains(prog)) return 24;
            return 46;
        }

        HashSet<int> TuttiStrophe3Progs(int prog, bool isLead, bool isBass)
        {
            if (isSacred)
            {
                if (isBass) return [52];
                if (isLead)
                {
                    if (GmPrograms.Choirs.Contains(prog)) return [52, 41];
                    if (GmPrograms.Organs.Contains(prog)) return [19, 16];
                    return [19, 56];
                }
                return [19, 16];
            }
            if (accompanyStyle == "bordun" || allProgs.Overlaps(GmPrograms.Bagpipes) || allProgs.Overlaps(GmPrograms.HurdyGurdy))
            {
                if (isBass) return [20];
                if (isLead) return [110, 40];
                if (GmPrograms.Lutes.Contains(prog) || GmPrograms.Pianos.Contains(prog) || GmPrograms.Virginal.Contains(prog) || GmPrograms.Flutes.Contains(prog))
                    return [24, 32];
                return [Strophe1ConsortProg(prog, false, false)];
            }
            if (isHautEnsemble)
            {
                if (isBass) return prog == 70 ? [20] : [70];
                if (isLead) return (GmPrograms.Cornetts.Contains(prog) || GmPrograms.Sackbuts.Contains(prog) || GmPrograms.Shawms.Contains(prog)) ? [56, 57] : [74, 47];
                return [57];
            }
            if (isBass)
            {
                if (GmPrograms.Lutes.Contains(prog) || GmPrograms.Harps.Contains(prog) || GmPrograms.Virginal.Contains(prog) || GmPrograms.Pianos.Contains(prog) || GmPrograms.Flutes.Contains(prog))
                    return [32];
                if (GmPrograms.Violins.Contains(prog) || GmPrograms.Gambas.Contains(prog) || GmPrograms.Cellos.Contains(prog))
                    return [42];
                return [70];
            }
            if (isLead)
            {
                if (accompanyStyle == "bordun" || GmPrograms.HurdyGurdy.Contains(prog) || GmPrograms.Bagpipes.Contains(prog))
                    return [110, 40];
                if (GmPrograms.Violins.Contains(prog) || GmPrograms.Gambas.Contains(prog))
                    return GmPrograms.Violins.Contains(prog) ? [40, 46] : [74, 41];
                if (GmPrograms.Lutes.Contains(prog) || GmPrograms.Harps.Contains(prog) || GmPrograms.Psaltery.Contains(prog)
                    || GmPrograms.Dulcimer.Contains(prog) || GmPrograms.Pianos.Contains(prog) || GmPrograms.Virginal.Contains(prog))
                    return [24, 74];
                if (GmPrograms.Shawms.Contains(prog) || GmPrograms.Chalumeau.Contains(prog) || GmPrograms.Dulzian.Contains(prog))
                    return [74, 71];
                return [74, 41];
            }
            if (GmPrograms.Lutes.Contains(prog) || GmPrograms.Pianos.Contains(prog) || GmPrograms.Virginal.Contains(prog) || GmPrograms.Flutes.Contains(prog))
                return [24, 32];
            return [Strophe1ConsortProg(prog, false, false)];
        }

        static int PrimaryNonPercProg(HashSet<int> progs)
        {
            foreach (int p in progs.OrderBy(x => x))
            {
                if (!GmPrograms.AllPercProgs.Contains(p))
                    return p;
            }
            return progs.Min();
        }

        static QuantizedEvent MakePercEv(int r0, int r1, int pitch, int vel, int prog, double dyn, int prio) => new()
        {
            R0 = r0,
            R1 = r1,
            Pitch = pitch,
            Vel = vel,
            Prog = prog,
            Progs = [prog],
            Dyn = dyn,
            Prio = prio,
            Trk = 97,
        };

        if (totalRows > 520)
        {
            if (isHomogeneousMel && byTrk.Count == 2)
            {
                int phrUnit = Math.Max(16, barRows * 4);
                int secUnit = Math.Max(phrUnit * 3, ((totalRows / 3) / phrUnit) * phrUnit);
                int sec1End = secUnit;
                int sec2End = secUnit * 2;

                var leadEvsAll = byTrk[leadTrk]
                    .Where(e => !byTrk[leadTrk].Any(o => o.Trk == leadTrk && o.R0 <= e.R0 && e.R0 < o.R1 && o.Pitch > e.Pitch))
                    .ToList();
                if (leadEvsAll.Count == 0) leadEvsAll = byTrk[leadTrk];

                var phrDurs = new Dictionary<int, List<int>>();
                foreach (var e in leadEvsAll)
                {
                    int key = e.R0 / phrUnit;
                    if (!phrDurs.TryGetValue(key, out var list))
                    {
                        list = [];
                        phrDurs[key] = list;
                    }
                    list.Add(e.R1 - e.R0);
                }
                var phrAvgDur = phrDurs.ToDictionary(kv => kv.Key, kv => kv.Value.Average());

                double overallAvgDur = leadEvsAll.Average(e => e.R1 - e.R0);
                double overallDensity = leadEvsAll.Count / (double)Math.Max(1, totalRows);
                double avgLeadPitch = leadEvsAll.Average(e => e.Pitch);
                bool isMinorMode = modeName is "dorian" or "phrygian" or "aeolian";
                bool isLyricalSlow = pieceBpm <= 92.0 || (overallAvgDur >= Math.Max(5.5, beatRows * 0.75) && pieceBpm < 110.0);
                bool isEnergeticMarch = !isSacred && !isLyricalSlow && (pieceBpm >= 108.0 || (isCompoundDuple && pieceBpm >= 96.0) || overallDensity >= 0.28);

                var updated = new List<QuantizedEvent>(melEvs.Count + 32);
                foreach (var ev in melEvs)
                {
                    var ne = ev.Clone();
                    bool isLead = ev.Trk == leadTrk && !melEvs.Any(o =>
                        o.Trk == leadTrk && o.R0 <= ev.R0 && o.R1 > ev.R0 && o.Pitch >= ev.Pitch + 3
                        && !(o.R0 == ev.R0 && Math.Abs(o.R1 - ev.R1) <= 2 && (o.Pitch - ev.Pitch) is 12 or 24));
                    bool isBass = ev.Trk != leadTrk && !melEvs.Any(o =>
                        o.Trk == ev.Trk && o.R0 <= ev.R0 && o.R1 > ev.R0 && o.Pitch < ev.Pitch);
                    double locDur = phrAvgDur.GetValueOrDefault(ev.R0 / phrUnit, 5.0);

                    if (isLead && locDur <= 2.2 && ev.R0 < sec1End)
                    {
                        int arpP = (isLyricalSlow || avgLeadPitch >= 67.0) ? 46 : 6;
                        ne.Prog = arpP;
                        ne.Progs = [arpP];
                    }
                    else if (ev.R0 < sec1End)
                    {
                        int p1 = (isLead && isLyricalSlow && (GmPrograms.Pianos.Contains(ev.Prog) || GmPrograms.Virginal.Contains(ev.Prog)))
                            ? (avgLeadPitch >= 66.0 ? 74 : 41)
                            : Strophe1ConsortProg(ev.Prog, isLead, isBass);
                        ne.Prog = p1;
                        ne.Progs = [p1];
                    }
                    else if (ev.R0 < sec2End)
                    {
                        int p2;
                        if (isLead && isEnergeticMarch) p2 = isCompoundDuple ? 40 : 68;
                        else if (isLead && isLyricalSlow) p2 = (isMinorMode && avgLeadPitch < 66.0) ? 52 : 73;
                        else p2 = SwapStrophe2Prog(ev.Prog, isLead, isBass);
                        ne.Prog = p2;
                        ne.Progs = [p2];
                    }
                    else
                    {
                        HashSet<int> tProgs;
                        if (isLead && isEnergeticMarch) tProgs = isCompoundDuple ? [40, 46] : [56, 57];
                        else if (isLead && isLyricalSlow) tProgs = !isMinorMode ? [74, 41] : [74, 71];
                        else tProgs = TuttiStrophe3Progs(ev.Prog, isLead, isBass);
                        ne.Progs = tProgs;
                        ne.Prog = PrimaryNonPercProg(tProgs);
                    }
                    updated.Add(ne);
                }

                if (percEvs.Count == 0 && !isSerenePiece && isEnergeticMarch)
                {
                    int percStart = Math.Max(firstR0 + pickupRows, (pieceBpm >= 115.0 || isCompoundDuple) ? sec1End : sec2End);
                    for (int bStart = percStart; bStart < maxMelR1 - beatRows; bStart += barRows)
                    {
                        if (!melEvs.Any(e => e.R0 < bStart + barRows && e.R1 > bStart)) continue;
                        updated.Add(MakePercEv(bStart, bStart + 2, taborPitch, 82, 47, 0.78, 7));
                        if (bStart >= sec2End && (pieceBpm >= 112.0 || isCompoundDuple))
                        {
                            int tRow = bStart + (isTriple ? 2 * beatRows : beatRows);
                            if (tRow < maxMelR1 - 2)
                                updated.Add(MakePercEv(tRow, tRow + 1, 62, 76, GmPrograms.PercTambourine, 0.74, 5));
                        }
                    }
                }
                updated.AddRange(percEvs.Select(e => e.Clone()));
                return (updated, totalRows, null);
            }
            return ([.. quantizedEvents.Select(e => e.Clone())], totalRows, null);
        }

        int numStrophes = totalRows <= 330 ? 3 : 2;
        bool hasSynthContra = melEvs.Any(e => IsSynthAccompany(e) && e.Trk == 98);
        bool hasAnyBass = melEvs.Any(e => e.PrefCh == 2 || e.Trk == 99);
        var ouvertBars = melEvs.Where(e => IsTruthyExtra(e, "is_ouvert")).Select(e => e.R0).ToHashSet();

        var nextLeadEv = new Dictionary<(int Trk, int R0, int Pitch), QuantizedEvent>();
        for (int li = 0; li < leadSorted.Count - 1; li++)
        {
            var curLe = leadSorted[li];
            var nxtLe = leadSorted[li + 1];
            if (nxtLe.R0 <= curLe.R1 + 1)
                nextLeadEv[(curLe.Trk, curLe.R0, curLe.Pitch)] = nxtLe;
        }

        var expanded = new List<QuantizedEvent>(melEvs.Count * numStrophes + 32);
        bool hasOrigPerc = percEvs.Count > 0;
        bool isDanceEligible =
            !isSerenePiece
            && !isCourtlyPoly
            && (accompanyStyle is "estampie" or "bordun" || pieceBpm >= 105.0 || isCompoundDuple);

        for (int sIdx = 0; sIdx < numStrophes; sIdx++)
        {
            int rOff = sIdx * stropheStride;
            bool isFinalStrophe = sIdx == numStrophes - 1;

            foreach (var ev in melEvs)
            {
                if (!isFinalStrophe && ev.R0 >= stropheStride) continue;
                if (numStrophes == 3 && sIdx == 0 && hasSynthContra && hasAnyBass && IsSynthAccompany(ev) && ev.Trk is 98 or 96 or 94)
                    continue;
                if (numStrophes == 3 && sIdx == 1 && IsSynthAccompany(ev) && ev.Trk == 94)
                    continue;

                var ne = ev.Clone();
                ne.R0 = ev.R0 + rOff;
                ne.R1 = ev.R1 + rOff;
                if (!isFinalStrophe && ne.R1 >= rOff + stropheStride)
                    ne.R1 = Math.Max(ne.R0 + 1, rOff + stropheStride - 1);

                if (IsSynthAccompany(ev) && ev.Trk is 93 or 94 or 95 or 96)
                {
                    ne.Progs = new HashSet<int>(EffectiveProgs(ev));
                    double dynScale = sIdx == 0 ? 0.86 : (!isFinalStrophe ? 0.96 : 1.05);
                    ne.Dyn = PyMath.Clamp(ev.Dyn * dynScale, 0.45, 1.0);
                    expanded.Add(ne);
                    continue;
                }

                bool hasHigherOnTrk = melEvs.Any(o => o.Trk == ev.Trk && o.R0 <= ev.R0 && ev.R0 < o.R1 && o.Pitch > ev.Pitch);
                bool isLead = (ev.Trk == leadTrk || ev.PrefCh == 0) && !hasHigherOnTrk;
                bool isBass = ev.PrefCh == 2 || (bassTrk is int bt && ev.Trk == bt && (byTrk.Count >= 3 || trkAvgP.GetValueOrDefault(ev.Trk, 60.0) < 57.0));
                int effProg = (!isLead && !isBass && ev.Trk == leadTrk) ? 24 : ev.Prog;

                if (sIdx == 0)
                {
                    int p1 = Strophe1ConsortProg(effProg, isLead, isBass);
                    ne.Prog = p1;
                    ne.Progs = isHomogeneousMel ? [p1] : new HashSet<int>(EffectiveProgs(ev));
                    ne.Dyn = Math.Min(1.0, ev.Dyn * 0.94);
                }
                else if (sIdx == 1 && !isFinalStrophe)
                {
                    int newP = SwapStrophe2Prog(effProg, isLead, isBass);
                    ne.Prog = newP;
                    ne.Progs = [newP];
                    ne.Dyn = Math.Min(1.0, Math.Max(0.75, ev.Dyn * 1.00));
                }
                else
                {
                    if (numStrophes == 2)
                    {
                        if (isLead)
                        {
                            var tProgs = TuttiStrophe3Progs(effProg, true, false);
                            ne.Progs = tProgs;
                            ne.Prog = PrimaryNonPercProg(tProgs);
                        }
                        else
                        {
                            int newP = SwapStrophe2Prog(effProg, false, isBass);
                            ne.Prog = newP;
                            ne.Progs = [newP];
                        }
                    }
                    else
                    {
                        var tProgs = TuttiStrophe3Progs(effProg, isLead, isBass);
                        ne.Progs = tProgs;
                        ne.Prog = PrimaryNonPercProg(tProgs);
                    }
                    ne.Dyn = Math.Min(1.0, Math.Max(0.85, ev.Dyn * 1.06));
                }

                if (IsTruthyExtra(ev, "is_strum_overtone") && GetInstrumentFamily(ne.Progs) != "pluck")
                    continue;

                int durR = ne.R1 - ne.R0;
                nextLeadEv.TryGetValue((ev.Trk, ev.R0, ev.Pitch), out var nxtLe);
                int? nxtP = nxtLe?.Pitch;
                bool canOrnS2 =
                    sIdx == 1 && isLead && !isSacred
                    && durR >= Math.Max(4, beatRows)
                    && ev.R1 < maxMelR1 - barRows
                    && nxtP is int np2 && Math.Abs(np2 - ev.Pitch) is 3 or 4;
                bool isPenultLandini =
                    nxtP is int npL && (npL - ev.Pitch) is 1 or 2
                    && durR >= Math.Max(4, beatRows);
                bool canOrnS3 =
                    sIdx == 2 && numStrophes == 3 && isLead && !isSacred
                    && nxtP is int np3
                    && ev.R1 <= maxMelR1 - barRows
                    && (durR >= barRows || isPenultLandini || (durR >= Math.Max(4, beatRows) && Math.Abs(np3 - ev.Pitch) is 3 or 4));

                if ((canOrnS2 || canOrnS3) && nxtLe is not null && nxtP is int nxtPVal)
                {
                    int ornLen = Math.Max(1, Math.Min(2, durR / (canOrnS2 ? 3 : 4)));
                    int splitRow = ne.R1 - ornLen;
                    if (splitRow > ne.R0 + 1)
                    {
                        int origSplit = splitRow - rOff;
                        int origEnd = ne.R1 - rOff;
                        int nxtR0 = nxtLe.R0;
                        var simEvs = melEvs.Where(o => !ReferenceEquals(o, ev) && (o.Trk != ev.Trk || o.Pitch != ev.Pitch) && o.R0 < origEnd && o.R1 > origSplit).ToList();
                        var nxtSimEvs = melEvs.Where(o => !ReferenceEquals(o, ev) && (o.Trk != ev.Trk || o.Pitch != ev.Pitch) && o.R0 <= nxtR0 && nxtR0 < o.R1).ToList();

                        var ornAttempts = new List<(int Dir, int[] Steps)>();
                        if (canOrnS2)
                        {
                            ornAttempts.Add((nxtPVal > ev.Pitch ? 1 : -1, [1, 2]));
                        }
                        else
                        {
                            ornAttempts.Add((nxtPVal > ev.Pitch ? -1 : 1, [1, 2, -1, -2]));
                            if (Math.Abs(nxtPVal - ev.Pitch) is 3 or 4)
                                ornAttempts.Add((nxtPVal > ev.Pitch ? 1 : -1, [1, 2]));
                        }

                        int? passP = null;
                        foreach (var (passDir, stepTries) in ornAttempts)
                        {
                            foreach (int dStep in stepTries)
                            {
                                int candPt = ev.Pitch + passDir * dStep;
                                if (!scaleSet.Contains(PyMath.Mod(candPt, 12)) || candPt == nxtPVal || candPt == ev.Pitch)
                                    continue;
                                if (simEvs.Any(o => PyMath.Mod(Math.Abs(candPt - o.Pitch), 12) is 1 or 6 or 11))
                                    continue;

                                bool createsParallel = false;
                                int dm = nxtPVal - candPt;
                                foreach (var o in simEvs)
                                {
                                    int ivPass = PyMath.Mod(Math.Abs(candPt - o.Pitch), 12);
                                    if (ivPass is not (0 or 7)) continue;
                                    foreach (var no in nxtSimEvs)
                                    {
                                        if (no.Trk == o.Trk || no.PrefCh == o.PrefCh)
                                        {
                                            int @do = no.Pitch - o.Pitch;
                                            int ivNxt = PyMath.Mod(Math.Abs(nxtPVal - no.Pitch), 12);
                                            if (ivNxt == ivPass && dm != 0 && @do != 0 && (dm > 0) == (@do > 0))
                                            {
                                                createsParallel = true;
                                                break;
                                            }
                                        }
                                    }
                                    if (createsParallel) break;
                                }
                                if (!createsParallel)
                                {
                                    passP = candPt;
                                    break;
                                }
                            }
                            if (passP is not null) break;
                        }

                        if (passP is int pp)
                        {
                            var ornEv = ne.Clone();
                            ne.R1 = splitRow;
                            ornEv.R0 = splitRow;
                            ornEv.Pitch = pp;
                            ornEv.Progs = new HashSet<int>(ne.Progs);
                            ornEv.Dyn = Math.Max(0.65, ne.Dyn * 0.92);
                            expanded.Add(ne);
                            expanded.Add(ornEv);
                            continue;
                        }
                    }
                }

                expanded.Add(ne);
            }

            // Percussion Accompaniment
            if (hasOrigPerc)
            {
                foreach (var pev in percEvs)
                {
                    if (!isFinalStrophe && pev.R0 >= stropheStride) continue;
                    var npEv = pev.Clone();
                    npEv.R0 = pev.R0 + rOff;
                    npEv.R1 = pev.R1 + rOff;
                    if (!isFinalStrophe && npEv.R1 >= rOff + stropheStride)
                        npEv.R1 = Math.Max(npEv.R0 + 1, rOff + stropheStride - 1);
                    npEv.Progs = new HashSet<int>(EffectiveProgs(pev));
                    expanded.Add(npEv);
                }
                if (isFinalStrophe && isDanceEligible && !percEvs.Any(p => GmPrograms.Tambourine.Contains(p.Prog) || GmPrograms.Shaker.Contains(p.Prog)))
                {
                    for (int bStart = firstR0 + pickupRows; bStart < maxMelR1 - beatRows; bStart += barRows)
                    {
                        int tRow = rOff + bStart + (isTriple ? 2 * beatRows : beatRows);
                        if (tRow < rOff + maxMelR1 - 2 && melEvs.Any(e => e.R0 <= bStart && bStart < e.R1))
                            expanded.Add(MakePercEv(tRow, tRow + 1, 62, 80, GmPrograms.PercTambourine, 0.78, 5));
                    }
                }
            }
            else if ((sIdx >= 1 || accompanyStyle == "estampie") && isDanceEligible)
            {
                bool isEst = accompanyStyle == "estampie";
                int qStep = (!isTriple && !isCompoundDuple && barRows >= 12 && barRows % 4 == 0)
                    ? barRows / 4
                    : Math.Max(2, beatRows / 2);

                for (int bStart = firstR0 + pickupRows; bStart < maxMelR1; bStart += barRows)
                {
                    if (!melEvs.Any(e => e.R0 < bStart + barRows && e.R1 > bStart)) continue;
                    bool isLastBar = bStart + barRows >= maxMelR1 - 2;
                    bool isOuvertCadBar = ouvertBars.Any(or0 => bStart <= or0 && or0 < bStart + barRows);
                    int barIdx = (bStart - (firstR0 + pickupRows)) / Math.Max(1, barRows);

                    if (isEst || isFinalStrophe || numStrophes == 2 || barIdx % 2 == 0)
                        expanded.Add(MakePercEv(rOff + bStart, rOff + bStart + 2, taborPitch, isEst ? 84 : 82, 47, isEst ? 0.80 : 0.78, 7));

                    if (!isLastBar || isOuvertCadBar)
                    {
                        if (isCompoundDuple)
                        {
                            int sub = Math.Max(1, beatRows / 3);
                            int[] cdBeats = numBeats == 4 ? [1, 2, 3] : [1];
                            foreach (int cdB in cdBeats)
                            {
                                int bOff = cdB * beatRows;
                                if ((isEst || isFinalStrophe || barIdx % 2 == 0) && bStart + bOff < maxMelR1 - 2)
                                    expanded.Add(MakePercEv(rOff + bStart + bOff, rOff + bStart + bOff + 2, taborPitch, 72, 47, 0.70, 6));
                            }
                            if ((isFinalStrophe || (isEst && sIdx >= 1)) && bStart + beatRows + 2 * sub < maxMelR1 - 2)
                            {
                                int pId = barIdx % 2 == 0 ? GmPrograms.PercTambourine : GmPrograms.PercShaker;
                                expanded.Add(MakePercEv(rOff + bStart + beatRows + 2 * sub, rOff + bStart + beatRows + 2 * sub + 1, 62, 76, pId, 0.73, 5));
                            }
                        }
                        else if (isTriple)
                        {
                            if ((isEst || isFinalStrophe || barIdx % 2 == 1) && bStart + 2 * beatRows < maxMelR1 - 2)
                                expanded.Add(MakePercEv(rOff + bStart + 2 * beatRows, rOff + bStart + 2 * beatRows + 2, taborPitch, 72, 47, 0.70, 6));
                            if ((isFinalStrophe || (isEst && sIdx >= 1)) && (isEst || barIdx % 2 == 1) && bStart + beatRows < maxMelR1 - 2)
                            {
                                int pId = barIdx % 2 == 0 ? GmPrograms.PercTambourine : GmPrograms.PercShaker;
                                expanded.Add(MakePercEv(rOff + bStart + beatRows, rOff + bStart + beatRows + 1, 62, 74, pId, 0.72, 5));
                            }
                        }
                        else if (isEst)
                        {
                            if (bStart + 2 * qStep < maxMelR1 - 2)
                                expanded.Add(MakePercEv(rOff + bStart + 2 * qStep, rOff + bStart + 2 * qStep + 2, taborPitch, 74, 47, 0.72, 6));
                            if (sIdx >= 1)
                            {
                                int pB2 = (barIdx % 2 == 0 || !isFinalStrophe) ? GmPrograms.PercTambourine : GmPrograms.PercShaker;
                                if (bStart + qStep < maxMelR1 - 1)
                                    expanded.Add(MakePercEv(rOff + bStart + qStep, rOff + bStart + qStep + 1, 62, 76, pB2, 0.73, 5));
                                if ((isFinalStrophe || barIdx % 2 == 1) && bStart + 3 * qStep < maxMelR1 - 1)
                                {
                                    int pB4 = isFinalStrophe ? GmPrograms.PercShaker : GmPrograms.PercTambourine;
                                    expanded.Add(MakePercEv(rOff + bStart + 3 * qStep, rOff + bStart + 3 * qStep + 1, 62, 74, pB4, 0.71, 5));
                                }
                            }
                            if (barIdx % 2 == 1 && qStep >= 4 && bStart + barRows - (qStep / 2) < maxMelR1 - 1)
                            {
                                int pickupR = rOff + bStart + barRows - (qStep / 2);
                                expanded.Add(MakePercEv(pickupR, pickupR + 1, taborPitch, 70, 47, 0.68, 6));
                            }
                        }
                        else
                        {
                            if (barIdx % 2 == 1 && beatRows >= 4)
                            {
                                int pickupR = rOff + bStart + barRows - (beatRows / 2);
                                if (pickupR < rOff + maxMelR1 - 2)
                                    expanded.Add(MakePercEv(pickupR, pickupR + 2, taborPitch, 70, 47, 0.68, 6));
                            }
                            if (isFinalStrophe && barIdx % 4 == 2 && bStart + beatRows < maxMelR1 - 1)
                            {
                                int pId = barIdx % 8 == 2 ? GmPrograms.PercTambourine : GmPrograms.PercShaker;
                                expanded.Add(MakePercEv(rOff + bStart + beatRows, rOff + bStart + beatRows + 1, 62, 72, pId, 0.70, 5));
                            }
                        }
                    }
                }
            }
        }

        int newTotalRows = expanded.Count > 0 ? expanded.Max(e => e.R1) + 2 : totalRows;
        return (expanded, newTotalRows, stropheStride);
    }
}
