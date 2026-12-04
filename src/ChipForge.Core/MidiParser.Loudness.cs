using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChipForge.Core;

public sealed class LoudnessRegisterEntry
{
    [JsonPropertyName("sustain_lufs")]
    public double? SustainLufs { get; set; }
}

public sealed class LoudnessProfileEntry
{
    [JsonPropertyName("avg_sustain_lufs")]
    public double AvgSustainLufs { get; set; } = -26.0;

    [JsonPropertyName("pitch_anchors")]
    public List<List<double>>? PitchAnchors { get; set; }

    [JsonPropertyName("registers")]
    public Dictionary<string, LoudnessRegisterEntry>? Registers { get; set; }
}

public static partial class MidiParser
{
    public static string Gt2RelocExe =>
        Environment.GetEnvironmentVariable("GT2RELOC") is { Length: > 0 } env ? env : "gt2reloc";

    public static string Zx02Exe =>
        Environment.GetEnvironmentVariable("ZX02_EXE") is { Length: > 0 } env ? env : "zx02";

    private static readonly Lazy<Dictionary<string, LoudnessProfileEntry>> LazyLoudnessProfile8580 =
        new(() => LoadLoudnessProfile("8580"));

    private static readonly Lazy<Dictionary<string, LoudnessProfileEntry>> LazyLoudnessProfile6581 =
        new(() => LoadLoudnessProfile("6581"));

    public static Dictionary<string, LoudnessProfileEntry> LoudnessProfile => LazyLoudnessProfile8580.Value;

    public static Dictionary<string, LoudnessProfileEntry> GetLoudnessProfile(string? sidModel = "8580") =>
        string.Equals(sidModel, "6581", StringComparison.Ordinal)
            ? LazyLoudnessProfile6581.Value
            : LazyLoudnessProfile8580.Value;

    public static Dictionary<string, LoudnessProfileEntry> LoadLoudnessProfile(string sidModel = "8580")
    {
        string model = string.Equals(sidModel, "6581", StringComparison.Ordinal) ? "6581" : "8580";
        var result = new Dictionary<string, LoudnessProfileEntry>(StringComparer.Ordinal);
        string fileName = $"instrument_loudness_profile_{model}.json";
        string overridePath = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        if (!File.Exists(overridePath) && model == "8580")
            overridePath = Path.Combine(AppContext.BaseDirectory, "Assets", "instrument_loudness_profile.json");

        try
        {
            using Stream? stream = File.Exists(overridePath)
                ? File.OpenRead(overridePath)
                : typeof(MidiParser).Assembly.GetManifestResourceStream($"ChipForge.Core.Assets.{fileName}");
            if (stream is null)
                return result;

            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return result;

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name.StartsWith('_') || prop.Value.ValueKind != JsonValueKind.Object)
                    continue;
                var entry = prop.Value.Deserialize<LoudnessProfileEntry>();
                if (entry is not null)
                    result[prop.Name] = entry;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [WARN] Could not load loudness profile ({model}): {ex.Message}");
            return [];
        }

        return result;
    }

    public static double GetInstLufs(
        int instId,
        double? pitch = null,
        bool forDucking = false,
        IReadOnlyDictionary<string, LoudnessProfileEntry>? profileDict = null)
    {
        if (forDucking && GmPrograms.PercussionTransientInsts.Contains(instId))
            return -25.0;

        var prof = profileDict ?? LoudnessProfile;
        string sId = instId.ToString();
        if (!prof.TryGetValue(sId, out var pData))
            return -26.0;

        double avgLufs = pData.AvgSustainLufs;
        if (pitch is not { } pVal)
            return avgLufs;

        var anchors = new List<(double Pitch, double Lufs)>();
        if (pData.PitchAnchors is { Count: > 0 } paList)
        {
            foreach (var pair in paList)
            {
                if (pair.Count >= 2)
                    anchors.Add((pair[0], pair[1]));
            }
            anchors = anchors.OrderBy(a => a.Pitch).ToList();
        }
        else if (pData.Registers is { Count: > 0 } regs)
        {
            ReadOnlySpan<(string Key, double Pitch)> regMap =
            [
                ("c2", 36.0),
                ("c3", 48.0),
                ("c4", 60.0),
                ("c5", 72.0),
            ];
            foreach (var (regK, regP) in regMap)
            {
                if (regs.TryGetValue(regK, out var regEntry) && regEntry.SustainLufs is { } sLufs)
                    anchors.Add((regP, sLufs));
            }
        }

        if (anchors.Count == 0)
            return avgLufs;
        if (anchors.Count == 1)
            return anchors[0].Lufs;

        if (pVal <= anchors[0].Pitch)
        {
            var (p0, l0) = anchors[0];
            var (p1, l1) = anchors[1];
            double t = Math.Max(-1.0, (pVal - p0) / Math.Max(1e-6, p1 - p0));
            return l0 + t * (l1 - l0);
        }

        for (int idxA = 0; idxA < anchors.Count - 1; idxA++)
        {
            var (p0, l0) = anchors[idxA];
            var (p1, l1) = anchors[idxA + 1];
            if (pVal <= p1 || idxA == anchors.Count - 2)
            {
                double t = Math.Min(2.0, (pVal - p0) / Math.Max(1e-6, p1 - p0));
                return l0 + t * (l1 - l0);
            }
        }

        return avgLufs;
    }

    public static int QuantizeDurationToMusicalBin(int durRows, double? secPerRow = null)
    {
        if (secPerRow is not null)
            return 8;
        if (durRows <= 1)
            return 1;

        int bestBin = GmPrograms.StandardDurBins[0];
        double bestErr = double.MaxValue;
        foreach (int b in GmPrograms.StandardDurBins)
        {
            double err = Math.Abs(Math.Log2(b / (double)durRows));
            if (err < bestErr)
            {
                bestErr = err;
                bestBin = b;
            }
        }
        return bestBin;
    }

    public static int MidiPitchToGt(int pitch, int maxWtRel = 0)
    {
        while (pitch >= Gt2Constants.MidiNoteOffset * 2 && (pitch - Gt2Constants.MidiNoteOffset) + maxWtRel > Gt2Constants.MaxFreqTableIndex)
            pitch -= 12;
        if (pitch < Gt2Constants.MidiNoteOffset)
            pitch = Gt2Constants.MidiNoteOffset;
        if (pitch > 104)
            pitch = 104;
        return Gt2Constants.NoteMin + (pitch - Gt2Constants.MidiNoteOffset);
    }
}
