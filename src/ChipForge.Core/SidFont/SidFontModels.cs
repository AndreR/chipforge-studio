using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChipForge.Core.Autotune;

namespace ChipForge.Core.SidFont;

/// <summary>
/// Shared JSON serialization options for <c>.sidfont</c> v2 archives (<c>manifest.json</c> and split <c>entries/*/*.json</c>).
/// </summary>
public static class SidFontJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static readonly JsonSerializerOptions CompactOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>
/// Canonical tier kinds ordered from lowest to highest resource cost.
/// </summary>
public static class SidFontTierKinds
{
    public const string Minimal = "minimal";
    public const string Compact = "compact";
    public const string Dry1v = "dry_1v";
    public const string Filtered1v = "filtered_1v";
    public const string SameChip2v = "same_chip_2v";
    public const string SameChip3v = "same_chip_3v";
    public const string CrossSid2v = "cross_sid_2v";
    public const string CrossSid3v = "cross_sid_3v";
    public const string CrossSid4v = "cross_sid_4v";
    public const string CrossSid6v = "cross_sid_6v";

    public static int GetOrderRank(string? kind) => kind switch
    {
        Minimal => 0,
        Compact => 1,
        Dry1v => 2,
        Filtered1v => 3,
        SameChip2v => 4,
        SameChip3v => 5,
        CrossSid2v => 6,
        CrossSid3v => 7,
        CrossSid4v => 8,
        CrossSid6v => 9,
        _ => 99,
    };

    /// <summary>
    /// Computes the peak simultaneous voices consumed on a single SID chip for a tier
    /// (<c>1</c> for 1V / CrossSid2v / CrossSid3v, <c>2</c> for SameChip2v / CrossSid4v / CrossSid6v,
    /// <c>3</c> for SameChip3v).
    /// </summary>
    public static int ComputeMaxVoicesPerChip(int voices, int chipCount)
    {
        int v = Math.Max(1, voices);
        int c = Math.Max(1, chipCount);
        return (v + c - 1) / c;
    }
}

/// <summary>
/// Provenance values for <see cref="SidFontTier.Origin"/> indicating whether a tier was
/// optimized natively at the pack's multispeed or inherited/rescaled from a lower-speed pack.
/// </summary>
public static class SidFontTierOrigins
{
    public const string Native = "native";
    public const string Inherited = "inherited";
    public const string InheritedPolished = "inherited_polished";
}

/// <summary>
/// Deterministic SplitMix64 seeding helpers so successive <c>--improve</c> passes explore disjoint search trajectories.
/// </summary>
public static class SidFontSeedHelper
{
    public const ulong GoldenRatioStep = 0x9E37_79B9_7F4A_7C15UL;

    public static ulong SplitMix64(ulong x)
    {
        x += 0x9E37_79B9_7F4A_7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58_476D_1CE4_E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D0_49BB_1331_11EBUL;
        return x ^ (x >> 31);
    }

    public static ulong ComputeSeedForRestartPass(ulong baseSeed, int prevRestarts) =>
        SplitMix64(baseSeed ^ ((ulong)Math.Max(0, prevRestarts) * GoldenRatioStep));
}

/// <summary>
/// Standard SidFont cell duration specifications (<c>short</c>, <c>long</c>, <c>sustained</c>) and sustain-ratio check.
/// </summary>
public static class SidFontDurationSpecs
{
    public const float SustainedMinRatio = 0.25f;

    public static readonly IReadOnlyDictionary<string, (int Order, float GateSec)> Specs =
        new Dictionary<string, (int Order, float GateSec)>(StringComparer.OrdinalIgnoreCase)
        {
            ["short"] = (0, 0.18f),
            ["long"] = (1, 1.00f),
            ["sustained"] = (2, 2.40f),
        };

    public static string[] Parse(string raw)
    {
        var list = new List<string>();
        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string norm = part.ToLowerInvariant();
            if (!Specs.ContainsKey(norm))
                throw new ArgumentException($"Invalid value '{part}' in --durs. Allowed: {string.Join(", ", Specs.Keys)}");
            if (!list.Contains(norm))
                list.Add(norm);
        }
        if (list.Count == 0)
            throw new ArgumentException("--durs must not be empty.");
        return [.. list];
    }

    /// <summary>
    /// Computes the ratio between late RMS (<c>0.85..1.05s</c>) and early peak (<c>0..0.30s</c>)
    /// on a 1.0s probe WAV to detect whether an instrument sustains strongly enough for a 2.40s tier.
    /// </summary>
    public static float ComputeSustainRatio(ReadOnlySpan<float> probe1sWav, int sampleRate)
    {
        if (probe1sWav.IsEmpty || sampleRate <= 0)
            return 0f;

        int earlyEnd = Math.Min(probe1sWav.Length, (int)Math.Round(0.30 * sampleRate));
        float earlyPeak = 0f;
        for (int i = 0; i < earlyEnd; i++)
        {
            float a = Math.Abs(probe1sWav[i]);
            if (a > earlyPeak)
                earlyPeak = a;
        }
        if (earlyPeak <= 1e-6f)
            return 0f;

        int lateStart = Math.Clamp((int)Math.Round(0.85 * sampleRate), 0, probe1sWav.Length);
        int lateEnd = Math.Clamp((int)Math.Round(1.05 * sampleRate), lateStart, probe1sWav.Length);
        if (lateEnd <= lateStart)
            return 0f;

        double sumSq = 0.0;
        for (int i = lateStart; i < lateEnd; i++)
        {
            double v = probe1sWav[i];
            sumSq += v * v;
        }
        float lateRms = (float)Math.Sqrt(sumSq / (lateEnd - lateStart));
        return lateRms / earlyPeak;
    }
}

/// <summary>
/// Per-instrument register anchor and 3-pitch probe calculation from SF2 playable keyranges.
/// </summary>
public static class SidFontRegisterSpecs
{
    public static readonly IReadOnlyDictionary<string, int> Order =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["low"] = 0,
            ["mid"] = 1,
            ["high"] = 2,
        };

    public static readonly int[] DefaultAnchors = [43, 60, 79];

    public static (int[] Anchors, Dictionary<string, int[]> Pitches) ComputeFromKeyrange(int minKey, int maxKey)
    {
        if (minKey > maxKey || maxKey < 0 || minKey > 127)
            return ComputeFromAnchors(null);

        int loKey = Math.Clamp(minKey, 0, 127);
        int hiKey = Math.Clamp(maxKey, loKey, 127);
        double span = hiKey - loKey;
        int lowC = Math.Clamp((int)Math.Round(loKey + 0.15 * span), 24, 103);
        int midC = Math.Clamp((int)Math.Round(loKey + 0.50 * span), 24, 103);
        int highC = Math.Clamp((int)Math.Round(loKey + 0.85 * span), 24, 103);

        if (loKey > 103 || hiKey < 24)
        {
            lowC = Math.Clamp((int)Math.Round(loKey + 0.15 * span), loKey, hiKey);
            midC = Math.Clamp((int)Math.Round(loKey + 0.50 * span), loKey, hiKey);
            highC = Math.Clamp((int)Math.Round(loKey + 0.85 * span), loKey, hiKey);
        }

        int[] anchors = [lowC, midC, highC];
        var pitches = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["low"] = BuildProbeTriplet(lowC, loKey, hiKey),
            ["mid"] = BuildProbeTriplet(midC, loKey, hiKey),
            ["high"] = BuildProbeTriplet(highC, loKey, hiKey),
        };
        return (anchors, pitches);
    }

    public static (int[] Anchors, Dictionary<string, int[]> Pitches) ComputeFromAnchors(int[]? anchors)
    {
        if (anchors is null || anchors.Length != 3
            || (anchors[0] == DefaultAnchors[0] && anchors[1] == DefaultAnchors[1] && anchors[2] == DefaultAnchors[2]))
        {
            return (
                [.. DefaultAnchors],
                new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase)
                {
                    ["low"] = [36, 43, 48],
                    ["mid"] = [55, 60, 67],
                    ["high"] = [72, 79, 84],
                });
        }

        int a0 = Math.Clamp(anchors[0], 0, 127);
        int a1 = Math.Clamp(anchors[1], a0, 127);
        int a2 = Math.Clamp(anchors[2], a1, 127);
        int[] norm = [a0, a1, a2];
        var pitches = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["low"] = BuildProbeTriplet(a0, 0, 127),
            ["mid"] = BuildProbeTriplet(a1, 0, 127),
            ["high"] = BuildProbeTriplet(a2, 0, 127),
        };
        return (norm, pitches);
    }

    private static int[] BuildProbeTriplet(int center, int minKey, int maxKey)
    {
        int c = Math.Clamp(center, minKey, maxKey);
        int lo = Math.Clamp(c - 5, minKey, maxKey);
        int hi = Math.Clamp(c + 5, minKey, maxKey);

        if (maxKey - minKey >= 2)
        {
            if (lo >= c)
            {
                lo = c;
                c = Math.Min(maxKey - 1, c + 2);
                hi = Math.Min(maxKey, Math.Max(c + 2, hi));
            }
            if (hi <= c)
            {
                hi = c;
                c = Math.Max(minKey + 1, c - 2);
                lo = Math.Max(minKey, Math.Min(c - 2, lo));
            }
            if (lo >= c)
                c = Math.Min(maxKey - 1, lo + 1);
            if (hi <= c)
                hi = Math.Min(maxKey, c + 1);
            if (lo >= c)
                lo = Math.Max(minKey, c - 1);
        }

        return [lo, c, hi];
    }
}

/// <summary>
/// Standard General MIDI categories, melodic names (0..127), and GM2/GS percussion names (27..87).
/// </summary>
public static class SidFontCategories
{
    public const string Drums = "Drums";
    public const string Combo = "Combo";
    public const string C64Classics = "C64 Classics";
    public const string User = "User";

    private static readonly string[] GmFamilyCategories =
    [
        "Piano",           // 0..7
        "Chromatic Perc",  // 8..15
        "Organ",           // 16..23
        "Guitar",          // 24..31
        "Bass",            // 32..39
        "Strings",         // 40..47
        "Ensemble",        // 48..55
        "Brass",           // 56..63
        "Reed",            // 64..71
        "Pipe",            // 72..79
        "Synth Lead",      // 80..87
        "Synth Pad",       // 88..95
        "Synth Effects",   // 96..103
        "Ethnic",          // 104..111
        "Percussive",      // 112..119
        "Sound Effects",   // 120..127
    ];

    public static string ForGmProgram(int prog)
    {
        if (prog < 0 || prog > 127)
            return User;
        return GmFamilyCategories[prog / 8];
    }

    public static IReadOnlyList<string> AllCategories { get; } =
    [
        .. GmFamilyCategories,
        Drums,
        Combo,
        C64Classics,
        User,
    ];
}

/// <summary>
/// General MIDI melodic program names (0..127) and standard GM2/GS percussion note names (27..87).
/// </summary>
public static class SidFontGmCatalog
{
    public const int MinPercNote = 27;
    public const int MaxPercNote = 87;

    public static readonly string[] MelodicNames =
    [
        "Acoustic Grand Piano", "Bright Acoustic Piano", "Electric Grand Piano", "Honky-tonk Piano",
        "Electric Piano 1", "Electric Piano 2", "Harpsichord", "Clavi",
        "Celesta", "Glockenspiel", "Music Box", "Vibraphone",
        "Marimba", "Xylophone", "Tubular Bells", "Dulcimer",
        "Drawbar Organ", "Percussive Organ", "Rock Organ", "Church Organ",
        "Reed Organ", "Accordion", "Harmonica", "Tango Accordion",
        "Acoustic Guitar (nylon)", "Acoustic Guitar (steel)", "Electric Guitar (jazz)", "Electric Guitar (clean)",
        "Electric Guitar (muted)", "Overdriven Guitar", "Distortion Guitar", "Guitar harmonics",
        "Acoustic Bass", "Electric Bass (finger)", "Electric Bass (pick)", "Fretless Bass",
        "Slap Bass 1", "Slap Bass 2", "Synth Bass 1", "Synth Bass 2",
        "Violin", "Viola", "Cello", "Contrabass",
        "Tremolo Strings", "Pizzicato Strings", "Orchestral Harp", "Timpani",
        "String Ensemble 1", "String Ensemble 2", "SynthStrings 1", "SynthStrings 2",
        "Choir Aahs", "Voice Oohs", "Synth Voice", "Orchestra Hit",
        "Trumpet", "Trombone", "Tuba", "Muted Trumpet",
        "French Horn", "Brass Section", "SynthBrass 1", "SynthBrass 2",
        "Soprano Sax", "Alto Sax", "Tenor Sax", "Baritone Sax",
        "Oboe", "English Horn", "Bassoon", "Clarinet",
        "Piccolo", "Flute", "Recorder", "Pan Flute",
        "Blown Bottle", "Shakuhachi", "Whistle", "Ocarina",
        "Lead 1 (square)", "Lead 2 (sawtooth)", "Lead 3 (calliope)", "Lead 4 (chiff)",
        "Lead 5 (charang)", "Lead 6 (voice)", "Lead 7 (fifths)", "Lead 8 (bass + lead)",
        "Pad 1 (new age)", "Pad 2 (warm)", "Pad 3 (polysynth)", "Pad 4 (choir)",
        "Pad 5 (bowed)", "Pad 6 (metallic)", "Pad 7 (halo)", "Pad 8 (sweep)",
        "FX 1 (rain)", "FX 2 (soundtrack)", "FX 3 (crystal)", "FX 4 (atmosphere)",
        "FX 5 (brightness)", "FX 6 (goblins)", "FX 7 (echoes)", "FX 8 (sci-fi)",
        "Sitar", "Banjo", "Shamisen", "Koto",
        "Kalimba", "Bag pipe", "Fiddle", "Shanai",
        "Tinkle Bell", "Agogo", "Steel Drums", "Woodblock",
        "Taiko Drum", "Melodic Tom", "Synth Drum", "Reverse Cymbal",
        "Guitar Fret Noise", "Breath Noise", "Seashore", "Bird Tweet",
        "Telephone Ring", "Helicopter", "Applause", "Gunshot"
    ];

    public static readonly string[] PercussionNames =
    [
        "High Q",             // 27 (GM2/GS)
        "Slap",               // 28 (GM2/GS)
        "Scratch Push",       // 29 (GM2/GS)
        "Scratch Pull",       // 30 (GM2/GS)
        "Sticks",             // 31 (GM2/GS)
        "Square Click",       // 32 (GM2/GS)
        "Metronome Click",    // 33 (GM2/GS)
        "Metronome Bell",     // 34 (GM2/GS)
        "Acoustic Bass Drum", // 35
        "Bass Drum 1",        // 36
        "Side Stick",         // 37
        "Acoustic Snare",     // 38
        "Hand Clap",          // 39
        "Electric Snare",     // 40
        "Low Floor Tom",      // 41
        "Closed Hi-Hat",      // 42
        "High Floor Tom",     // 43
        "Pedal Hi-Hat",       // 44
        "Low Tom",            // 45
        "Open Hi-Hat",        // 46
        "Low-Mid Tom",        // 47
        "Hi-Mid Tom",         // 48
        "Crash Cymbal 1",     // 49
        "High Tom",           // 50
        "Ride Cymbal 1",      // 51
        "Chinese Cymbal",     // 52
        "Ride Bell",          // 53
        "Tambourine",         // 54
        "Splash Cymbal",      // 55
        "Cowbell",            // 56
        "Crash Cymbal 2",     // 57
        "Vibraslap",          // 58
        "Ride Cymbal 2",      // 59
        "Hi Bongo",           // 60
        "Low Bongo",          // 61
        "Mute Hi Conga",      // 62
        "Open Hi Conga",      // 63
        "Low Conga",          // 64
        "High Timbale",       // 65
        "Low Timbale",        // 66
        "High Agogo",         // 67
        "Low Agogo",          // 68
        "Cabasa",             // 69
        "Maracas",            // 70
        "Short Whistle",      // 71
        "Long Whistle",       // 72
        "Short Guiro",        // 73
        "Long Guiro",         // 74
        "Claves",             // 75
        "Hi Wood Block",      // 76
        "Low Wood Block",     // 77
        "Mute Cuica",         // 78
        "Open Cuica",         // 79
        "Mute Triangle",      // 80
        "Open Triangle",      // 81
        "Shaker",             // 82 (GM2/GS)
        "Jingle Bell",        // 83 (GM2/GS)
        "Bell Tree",          // 84 (GM2/GS)
        "Castanet",           // 85 (GM2/GS)
        "Mute Surdo",         // 86 (GM2/GS)
        "Open Surdo",         // 87 (GM2/GS)
    ];

    public static string GetMelodicName(int program) =>
        program >= 0 && program < MelodicNames.Length ? MelodicNames[program] : $"Prog {program}";

    public static string GetPercussionName(int note) =>
        note >= MinPercNote && note <= MaxPercNote ? PercussionNames[note - MinPercNote] : $"Perc {note}";
}

public static class SidFontLossScale
{
    public const float MelodicVeryCloseMax = 0.55f;
    public const float MelodicGoodMax = 0.95f;
    public const float MelodicCompromiseMax = 1.50f;

    public const float DrumVeryCloseMax = 1.60f;
    public const float DrumGoodMax = 2.30f;
    public const float DrumCompromiseMax = 3.20f;

    /// <summary>
    /// Returns the calibrated 4-tier quality thresholds (VeryClose, Good, Compromise) for Loss v8.4+.
    /// </summary>
    public static (float VeryCloseMax, float GoodMax, float CompromiseMax) GetThresholds(bool isDrum) =>
        isDrum
            ? (DrumVeryCloseMax, DrumGoodMax, DrumCompromiseMax)
            : (MelodicVeryCloseMax, MelodicGoodMax, MelodicCompromiseMax);
}

public sealed record SidFontEngineInfo
{
    public int DspVersion { get; init; } = 1;
    public string LossVersion { get; init; } = "v8.2";
    public string Effort { get; init; } = "normal";
    public uint SampleRate { get; init; } = 48000;
    public bool AaDecimation { get; init; } = true;
}

public sealed record SidFontSourceSf2Info
{
    public string FileName { get; init; } = "";
    public long SizeBytes { get; init; }

    [JsonPropertyName("sha256_1mb")]
    public string Sha2561mb { get; init; } = "";
}

public sealed record SidFontCoverageInfo
{
    public int MelodicEntries { get; init; }
    public int PercussionEntries { get; init; }
    public int CustomEntries { get; init; }

    [JsonPropertyName("median_loss_1v")]
    public float? MedianLoss1v { get; init; }

    public float? MedianLossBest { get; init; }
}

public sealed record SidFontManifest
{
    public int FormatVersion { get; init; } = 2;
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Author { get; init; } = "ChipForge";
    public string Version { get; init; } = "1.0.0";
    public string? Description { get; init; }
    public string? License { get; init; }
    public string CreatedUtc { get; init; } = "";
    public string UpdatedUtc { get; init; } = "";
    public int Multispeed { get; init; } = 1;
    public string PrimaryChip { get; init; } = "8580";
    public string? DefaultProfile { get; init; }
    public List<string> Profiles { get; init; } = [];
    public List<List<string>> SupportedChipProfiles { get; init; } = [];
    public SidFontEngineInfo? Engine { get; init; }
    public Dictionary<string, SidFontEngineInfo>? ProfileEngines { get; init; }
    public SidFontSourceSf2Info? SourceSf2 { get; init; }
    public SidFontCoverageInfo? Coverage { get; init; }
    public Dictionary<string, SidFontCoverageInfo>? ProfileCoverages { get; init; }

    public static string BuildProfileKey(string chip, int multispeed)
    {
        string normChip = string.IsNullOrWhiteSpace(chip) ? "8580" : chip.Trim().ToLowerInvariant();
        return $"{normChip}_{Math.Max(1, multispeed)}x";
    }

    public static (string Chip, int Multispeed) ParseProfileKey(string profile)
    {
        if (string.IsNullOrWhiteSpace(profile))
            return ("8580", 1);

        string trimmed = profile.Trim().ToLowerInvariant();
        int sep = trimmed.LastIndexOf('_');
        if (sep > 0 && sep < trimmed.Length - 1)
        {
            string chip = trimmed[..sep];
            string speedPart = trimmed[(sep + 1)..].TrimEnd('x');
            if (int.TryParse(speedPart, out int ms) && ms >= 1)
                return (chip, ms);
        }

        return (trimmed, 1);
    }

    public static bool IsValidProfileKey(string? profile)
    {
        if (string.IsNullOrWhiteSpace(profile) || profile.Length > 64)
            return false;
        if (!char.IsAsciiLetterOrDigit(profile[0]))
            return false;
        for (int i = 0; i < profile.Length; i++)
        {
            char c = profile[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-'))
                return false;
        }
        return true;
    }

    public static bool IsValidSha256Hex(string? hash)
    {
        if (hash is null || hash.Length != 64)
            return false;
        for (int i = 0; i < hash.Length; i++)
        {
            if (!char.IsAsciiHexDigit(hash[i]))
                return false;
        }
        return true;
    }

    public string ResolveDefaultProfile()
    {
        if (!string.IsNullOrWhiteSpace(DefaultProfile)
            && (Profiles.Count == 0 || Profiles.Contains(DefaultProfile, StringComparer.OrdinalIgnoreCase)))
            return DefaultProfile;
        if (Profiles.Count > 0)
            return Profiles[0];
        return BuildProfileKey(PrimaryChip, Multispeed);
    }
}

public sealed record SidFontEntryMeta
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Category { get; init; } = "";
    public List<string>? Tags { get; init; }
    public int? GmProgram { get; init; }
    public int? GmPercNote { get; init; }

    [JsonPropertyName("gm_drum_kit")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? GmDrumKit { get; init; }
    public IReadOnlyList<SidFontComboLayer>? ComboLayers { get; init; }
    public bool UserLocked { get; init; }
    public string VelocityMode { get; init; } = "cutoff_and_sustain";
    public string? PreviewPattern { get; init; }
    public List<string>? SimilarIds { get; init; }

    [JsonPropertyName("register_anchors")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? RegisterAnchors { get; init; }

    [JsonPropertyName("key_range")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? KeyRange { get; init; }

    [JsonPropertyName("updated_utc")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UpdatedUtc { get; init; }

    public static SidFontEntryMeta FromEntry(SidFontEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new SidFontEntryMeta
        {
            Id = entry.Id,
            Name = entry.Name,
            Category = entry.Category,
            Tags = entry.Tags,
            GmProgram = entry.GmProgram,
            GmPercNote = entry.GmPercNote,
            GmDrumKit = entry.GmDrumKit is > 0 ? entry.GmDrumKit : null,
            ComboLayers = entry.ComboLayers,
            UserLocked = entry.UserLocked,
            VelocityMode = entry.VelocityMode,
            PreviewPattern = entry.PreviewPattern,
            SimilarIds = entry.SimilarIds,
            RegisterAnchors = entry.RegisterAnchors,
            KeyRange = entry.KeyRange,
            UpdatedUtc = entry.UpdatedUtc,
        };
    }

    public SidFontEntry ToEntry(SidFontEntryProfileData? profileData) => new()
    {
        Id = Id,
        Name = Name,
        Category = Category,
        Tags = Tags is null ? null : [.. Tags],
        GmProgram = GmProgram,
        GmPercNote = GmPercNote,
        GmDrumKit = GmDrumKit is > 0 ? GmDrumKit : null,
        ComboLayers = ComboLayers is null ? null : [.. ComboLayers],
        UserLocked = UserLocked,
        VelocityMode = VelocityMode,
        PreviewPattern = PreviewPattern,
        SimilarIds = SimilarIds is null ? null : [.. SimilarIds],
        RegisterAnchors = RegisterAnchors is null ? null : (int[])RegisterAnchors.Clone(),
        KeyRange = KeyRange is null ? null : (int[])KeyRange.Clone(),
        Cells = profileData?.Cells ?? [],
        Aliases = profileData?.Aliases,
        CrossEvalMatrix = profileData?.CrossEvalMatrix,
        UpdatedUtc = profileData?.UpdatedUtc ?? UpdatedUtc,
    };
}

public sealed record SidFontEntryProfileData
{
    public IReadOnlyList<SidFontCell> Cells { get; init; } = [];

    [JsonPropertyName("aliases")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, SidFontCellAlias>? Aliases { get; init; }

    [JsonPropertyName("cross_eval_matrix")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, Dictionary<string, float>>? CrossEvalMatrix { get; init; }

    [JsonPropertyName("updated_utc")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UpdatedUtc { get; init; }

    public static SidFontEntryProfileData FromEntry(SidFontEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new SidFontEntryProfileData
        {
            Cells = entry.Cells,
            Aliases = entry.Aliases,
            CrossEvalMatrix = entry.CrossEvalMatrix,
            UpdatedUtc = entry.UpdatedUtc,
        };
    }
}

public sealed record SidFontVisualLock
{
    public int FormatVersion { get; init; } = 1;
    public string? ReleaseTag { get; init; }
    public string? BundleFile { get; init; }
    public string? BundleSha256 { get; init; }
    public List<string> VisualHashes { get; init; } = [];
}

public sealed record SidFontBank
{
    public List<SidFontEntry> Entries { get; init; } = [];
}

public sealed record SidFontCellAlias
{
    public const string SilentProbeReason = "silent_probe";

    [JsonPropertyName("target")]
    public string Target { get; init; } = "";

    [JsonPropertyName("reason")]
    public string Reason { get; init; } = "";

    [JsonIgnore]
    public bool IsSilentProbe => string.Equals(Reason, SilentProbeReason, StringComparison.OrdinalIgnoreCase);

    [JsonPropertyName("eval_loss")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? EvalLoss { get; init; }

    [JsonPropertyName("delta_loss")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? DeltaLoss { get; init; }

    [JsonPropertyName("total_restarts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int TotalRestarts { get; init; }
}

public static class SidFontCellKey
{
    public static string Format(
        string register,
        string duration,
        string velocityBand = "mid",
        string articulation = "retrigger")
    {
        string r = string.IsNullOrWhiteSpace(register) ? "mid" : register.Trim().ToLowerInvariant();
        string d = string.IsNullOrWhiteSpace(duration) ? "any" : duration.Trim().ToLowerInvariant();
        string v = string.IsNullOrWhiteSpace(velocityBand) ? "mid" : velocityBand.Trim().ToLowerInvariant();
        string a = string.IsNullOrWhiteSpace(articulation) ? "retrigger" : articulation.Trim().ToLowerInvariant();
        return $"{r}/{d}/{v}/{a}";
    }

    public static bool TryParse(
        string key,
        out string register,
        out string duration,
        out string velocityBand,
        out string articulation)
    {
        register = duration = velocityBand = articulation = "";
        if (string.IsNullOrWhiteSpace(key))
            return false;
        string[] parts = key.Split('/');
        if (parts.Length != 4)
            return false;
        register = parts[0].Trim().ToLowerInvariant();
        duration = parts[1].Trim().ToLowerInvariant();
        velocityBand = parts[2].Trim().ToLowerInvariant();
        articulation = parts[3].Trim().ToLowerInvariant();
        return register.Length > 0 && duration.Length > 0 && velocityBand.Length > 0 && articulation.Length > 0;
    }
}

public sealed record SidFontComboLayer
{
    public int Bank { get; init; }
    public int Program { get; init; }
    public float Gain { get; init; } = 1.0f;
    public int Transpose { get; init; }
}

public sealed record SidFontEntry
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Category { get; init; } = "";
    public List<string>? Tags { get; init; }
    public int? GmProgram { get; init; }
    public int? GmPercNote { get; init; }

    [JsonPropertyName("gm_drum_kit")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? GmDrumKit { get; init; }
    public IReadOnlyList<SidFontComboLayer>? ComboLayers { get; init; }
    public bool UserLocked { get; init; }
    public string VelocityMode { get; init; } = "cutoff_and_sustain";
    public string? PreviewPattern { get; init; }
    public List<string>? SimilarIds { get; init; }

    [JsonPropertyName("register_anchors")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? RegisterAnchors { get; set; }

    [JsonPropertyName("key_range")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? KeyRange { get; set; }

    public IReadOnlyList<SidFontCell> Cells { get; init; } = [];

    [JsonPropertyName("aliases")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, SidFontCellAlias>? Aliases { get; init; }

    /// <summary>
    /// Optional cell-to-cell loss matrix: <c>CrossEvalMatrix[sourceCellKey][targetRefCellKey] = loss</c>,
    /// measuring how well the best tier of <c>sourceCellKey</c> approximates the SF2 reference of <c>targetRefCellKey</c>.
    /// </summary>
    [JsonPropertyName("cross_eval_matrix")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, Dictionary<string, float>>? CrossEvalMatrix { get; init; }

    [JsonPropertyName("updated_utc")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UpdatedUtc { get; init; }

    public static string BuildComboProgramKey(IEnumerable<int> progs)
    {
        ArgumentNullException.ThrowIfNull(progs);
        return string.Join('+', progs.OrderBy(p => p));
    }

    public static int PackPercKey(int drumNote, int drumKit = 0)
    {
        int n = Math.Clamp(drumNote, 0, 127);
        int k = Math.Clamp(drumKit, 0, 127);
        return k > 0 ? (k << 8) | n : n;
    }

    public static string BuildDrumEntryId(int drumNote, int drumKit = 0)
    {
        int n = Math.Clamp(drumNote, 0, 127);
        int k = Math.Clamp(drumKit, 0, 127);
        return k > 0 ? $"perc:k{k:D3}:{n:D2}" : $"perc:{n:D2}";
    }
}

public sealed record SidFontCell
{
    public string Register { get; init; } = "mid";
    public string Duration { get; init; } = "any";
    public string VelocityBand { get; init; } = "mid";
    public string Articulation { get; init; } = "retrigger";
    public float LoudnessDb { get; init; }
    public int? VisualId { get; init; }
    public int TotalRestarts { get; init; }

    [JsonPropertyName("effort")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Effort { get; init; }

    [JsonPropertyName("user_locked")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UserLocked { get; init; }

    public IReadOnlyList<SidFontTier> Tiers { get; init; } = [];
}

public sealed record SidFontLossBreakdown
{
    public float Erb { get; init; }
    public float Env { get; init; }
    public float Vib { get; init; }
    public float Chroma { get; init; }
    public float Click { get; init; }
}

/// <summary>
/// Time-resolved perceptual and physical quality profile attached to a <see cref="SidFontTier"/>.
/// Aggregated across all anchor pitches in the cell (max for risk axes, mean for ERB windows).
/// Smaller values are better on every axis (&gt;= 0).
/// </summary>
public sealed record SidFontQualityProfile
{
    [JsonPropertyName("attack_slope_err")]
    public float AttackSlopeErr { get; init; }

    [JsonPropertyName("sustain_dropout_frac")]
    public float SustainDropoutFrac { get; init; }

    [JsonPropertyName("erb_attack")]
    public float ErbAttack { get; init; }

    [JsonPropertyName("erb_early_sustain")]
    public float ErbEarlySustain { get; init; }

    [JsonPropertyName("erb_late_sustain")]
    public float ErbLateSustain { get; init; }

    [JsonPropertyName("erb_release")]
    public float ErbRelease { get; init; }

    [JsonPropertyName("roughness_excess")]
    public float RoughnessExcess { get; init; }

    [JsonPropertyName("dc_drift_excess")]
    public float DcDriftExcess { get; init; }

    /// <summary>True hardware resonance nibble (<c>filt_res &amp; 0x0F</c>, 0..15; 0 when dry).</summary>
    [JsonPropertyName("filter_resonance")]
    public float FilterResonance { get; init; }

    [JsonPropertyName("cross_eval_median")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? CrossEvalMedian { get; init; }

    [JsonPropertyName("cross_eval_p90")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? CrossEvalP90 { get; init; }
}

public sealed record SidFontTableCost
{
    public int WtRows { get; init; }
    public int PtRows { get; init; }
    public int FtRows { get; init; }

    /// <summary>Estimated C64 GT2/GTS5 player memory in bytes (9-byte instrument header per layer + 2 bytes per WT/PT/FT row).</summary>
    public int SidMemoryBytes(int layerCount = 1) =>
        Math.Max(1, layerCount) * 9 + (WtRows + PtRows + FtRows) * 2;
}

public sealed record SidFontTier
{
    public string Kind { get; init; } = SidFontTierKinds.Dry1v;
    public int Voices { get; init; } = 1;
    public List<string> Chips { get; init; } = ["8580"];
    public bool NeedsFilter { get; init; }
    public float Loss { get; init; }

    public int EstimateSidMemoryBytes()
    {
        if (TableCost is { } tc)
            return tc.SidMemoryBytes(Layers.Count);
        int total = 0;
        foreach (var l in Layers)
            total += l.ComputeTableCost().SidMemoryBytes(1);
        return total;
    }

    public int EstimateWtRows()
    {
        if (TableCost is { } tc)
            return tc.WtRows;
        int max = 0;
        foreach (var l in Layers)
            max = Math.Max(max, l.ComputeTableCost().WtRows);
        return max;
    }

    /// <summary>
    /// Returns true if any layer in this tier carries a short-to-sustained leak hazard
    /// (<c>#82</c> WT gate-off row, <c>0xF6</c> <c>SETSR</c> with sustain &lt;= 1, or <c>pt_loop &gt;= 0</c>).
    /// </summary>
    public bool HasShortToSustainedLeakHazard() =>
        Layers.Count > 0 && Layers.Any(l => l.HasShortToSustainedLeakHazard());

    /// <summary>
    /// Returns true when aliasing or inheriting <paramref name="sourceTier"/> from a <c>short</c>
    /// source cell into a <c>long</c> or <c>sustained</c> target cell would leak a duration-unsafe
    /// feature (<c>#82</c> WT gate-off, <c>0xF6</c> low sustain &lt;= 1, or <c>pt_loop &gt;= 0</c>).
    /// </summary>
    public static bool IsCrossDurationLeakUnsafe(string? sourceDur, string? targetDur, SidFontTier sourceTier)
    {
        ArgumentNullException.ThrowIfNull(sourceTier);
        return string.Equals(sourceDur, "short", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(targetDur, "long", StringComparison.OrdinalIgnoreCase)
                || string.Equals(targetDur, "sustained", StringComparison.OrdinalIgnoreCase))
            && sourceTier.HasShortToSustainedLeakHazard();
    }

    [JsonPropertyName("loudness_db")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? LoudnessDb { get; init; }

    [JsonPropertyName("spec_delta_db")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? SpecDeltaDb { get; init; }

    [JsonPropertyName("spec_corr_2d")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? SpecCorr2D { get; init; }

    /// <summary>
    /// Optional per-tier cross-evaluation loss map (<c>targetRefCellKey -> loss</c>)
    /// measuring how well this specific tier approximates the SF2 reference of each cell in the entry.
    /// </summary>
    [JsonPropertyName("cross_eval_matrix")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, float>? CrossEvalMatrix { get; init; }

    public SidFontLossBreakdown? LossBreakdown { get; init; }

    [JsonPropertyName("quality_profile")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SidFontQualityProfile? QualityProfile { get; init; }

    public SidFontTableCost? TableCost { get; init; }
    public List<SidFontLayer> Layers { get; init; } = [];

    /// <summary>
    /// Optional provenance tag (<c>native</c>, <c>inherited</c>, or <c>inherited_polished</c>).
    /// Null is treated as <c>native</c>.
    /// </summary>
    [JsonPropertyName("origin")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Origin { get; init; }

    /// <summary>
    /// Multispeed of the source pack from which this tier was originally imported (e.g. <c>1</c> when imported into <c>2x</c>).
    /// </summary>
    [JsonPropertyName("source_multispeed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SourceMultispeed { get; init; }

    /// <summary>
    /// UTC timestamp (<c>updated_utc</c>) of the source entry/pack at the time this tier was imported.
    /// </summary>
    [JsonPropertyName("source_updated_utc")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceUpdatedUtc { get; init; }

    [JsonIgnore]
    public bool IsInherited => string.Equals(Origin, SidFontTierOrigins.Inherited, StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsInheritedPolished => string.Equals(Origin, SidFontTierOrigins.InheritedPolished, StringComparison.OrdinalIgnoreCase);
}

public sealed record SidFontWtRow(byte Wave, byte Note);

public sealed record SidFontGenomeData
{
    public byte Ad { get; init; }
    public byte Sr { get; init; }
    public byte GateTimer { get; init; } = Gt2Constants.DefaultGateTimer;
    public byte FirstWave { get; init; } = Gt2Constants.FirstWaveTestGate;
    public byte RoleCh { get; init; }
    public byte HasVib { get; init; }
    public byte VibDelay { get; init; }
    public byte VibCmp { get; init; }
    public byte VibShift { get; init; }
    public sbyte WtLoop { get; init; } = -1;
    public List<SidFontWtRow> WtRows { get; init; } = [];
    public ushort PtInit { get; init; } = 0x0800;
    public byte PtAttTicks { get; init; }
    public sbyte PtAttDelta { get; init; }
    public byte PtLfoTicks { get; init; }
    public byte PtLfoSpeed { get; init; }
    public float RingModRatio { get; init; } = 1.498f;
    public float MaxGateSec { get; init; } = -1.0f;
    public int DurRows { get; init; } = -1;
    public sbyte? PtLoop { get; init; }
    public List<SidFontWtRow>? PtRows { get; init; }
    public float? ModRatioEnd { get; init; }
    public byte? ModSweepTicks { get; init; }

    public static unsafe SidFontGenomeData FromNative(in NativeSidGenome g)
    {
        int wtCount = Math.Clamp((int)g.WtLen, 0, 16);
        var rows = new List<SidFontWtRow>(wtCount);
        for (int i = 0; i < wtCount; i++)
            rows.Add(new SidFontWtRow(g.WtWave[i], g.WtNote[i]));

        int ptCount = Math.Clamp((int)g.PtLen, 0, 16);
        List<SidFontWtRow>? ptRows = null;
        if (ptCount > 0)
        {
            ptRows = new List<SidFontWtRow>(ptCount);
            for (int i = 0; i < ptCount; i++)
                ptRows.Add(new SidFontWtRow(g.PtL[i], g.PtR[i]));
        }

        return new SidFontGenomeData
        {
            Ad = g.Ad,
            Sr = g.Sr,
            GateTimer = g.GateTimer,
            FirstWave = g.FirstWave,
            RoleCh = g.RoleCh,
            HasVib = g.HasVib,
            VibDelay = g.VibDelay,
            VibCmp = g.VibCmp,
            VibShift = g.VibShift,
            WtLoop = g.WtLoop,
            WtRows = rows,
            PtInit = g.PtInit,
            PtAttTicks = g.PtAttTicks,
            PtAttDelta = g.PtAttDelta,
            PtLfoTicks = g.PtLfoTicks,
            PtLfoSpeed = g.PtLfoSpeed,
            RingModRatio = g.RingModRatio,
            MaxGateSec = g.MaxGateSec,
            DurRows = g.DurRows,
            PtLoop = ptCount > 0 ? g.PtLoop : null,
            PtRows = ptRows,
            ModRatioEnd = g.ModSweepTicks > 0 ? g.ModRatioEnd : null,
            ModSweepTicks = g.ModSweepTicks > 0 ? g.ModSweepTicks : null,
        };
    }

    public unsafe NativeSidGenome ToNative()
    {
        int count = Math.Clamp(WtRows.Count, 0, 16);
        int ptCount = PtRows is not null ? Math.Clamp(PtRows.Count, 0, 16) : 0;
        var g = new NativeSidGenome
        {
            Ad = Ad,
            Sr = Sr,
            GateTimer = GateTimer,
            FirstWave = FirstWave,
            RoleCh = RoleCh,
            HasVib = HasVib,
            VibDelay = VibDelay,
            VibCmp = VibCmp,
            VibShift = VibShift,
            WtLen = (byte)count,
            WtLoop = WtLoop,
            PtInit = PtInit,
            PtAttTicks = PtAttTicks,
            PtAttDelta = PtAttDelta,
            PtLfoTicks = PtLfoTicks,
            PtLfoSpeed = PtLfoSpeed,
            RingModRatio = RingModRatio,
            MaxGateSec = MaxGateSec,
            DurRows = DurRows,
            PtLen = (byte)ptCount,
            PtLoop = PtLoop ?? -1,
            ModRatioEnd = ModRatioEnd ?? 0.0f,
            ModSweepTicks = ModSweepTicks ?? 0,
        };
        for (int i = 0; i < count; i++)
        {
            g.WtWave[i] = WtRows[i].Wave;
            g.WtNote[i] = WtRows[i].Note;
        }
        for (int i = 0; i < ptCount; i++)
        {
            g.PtL[i] = PtRows![i].Wave;
            g.PtR[i] = PtRows[i].Note;
        }
        return g;
    }
}

public sealed record SidFontFilterData
{
    public byte Enabled { get; init; }
    public byte Mode { get; init; }
    public byte Cutoff { get; init; }
    public byte Res { get; init; }
    public byte VoiceMask { get; init; }
    public byte EnvStart { get; init; }
    public byte EnvTicks { get; init; }
    public sbyte EnvStep { get; init; }
    public sbyte EnvDelta { get; init; }
    public byte LfoTicks { get; init; }
    public byte LfoSpeed { get; init; }
    public byte Stage2Delay { get; init; }
    public byte Stage2Mode { get; init; }
    public byte Stage2Cutoff { get; init; }
    public byte Stage2ResMask { get; init; }
    public sbyte? FtLoop { get; init; }
    public List<SidFontWtRow>? FtRows { get; init; }

    public static unsafe SidFontFilterData FromNative(in NativeFilterSpec f)
    {
        int ftCount = Math.Clamp((int)f.FtLen, 0, 16);
        List<SidFontWtRow>? ftRows = null;
        if (ftCount > 0)
        {
            ftRows = new List<SidFontWtRow>(ftCount);
            for (int i = 0; i < ftCount; i++)
                ftRows.Add(new SidFontWtRow(f.FtL[i], f.FtR[i]));
        }

        return new()
        {
            Enabled = f.FiltEnabled,
            Mode = f.FiltMode,
            Cutoff = f.FiltCutoff,
            Res = f.FiltRes,
            VoiceMask = f.FiltVoiceMask,
            EnvStart = f.FiltEnvStart,
            EnvTicks = f.FiltEnvTicks,
            EnvStep = f.FiltEnvStep,
            EnvDelta = f.FiltEnvDelta,
            LfoTicks = f.FiltLfoTicks,
            LfoSpeed = f.FiltLfoSpeed,
            Stage2Delay = f.FiltStage2Delay,
            Stage2Mode = f.FiltStage2Mode,
            Stage2Cutoff = f.FiltStage2Cutoff,
            Stage2ResMask = f.FiltStage2ResMask,
            FtLoop = ftCount > 0 ? f.FtLoop : null,
            FtRows = ftRows,
        };
    }

    public unsafe NativeFilterSpec ToNative()
    {
        int ftCount = FtRows is not null ? Math.Clamp(FtRows.Count, 0, 16) : 0;
        var f = new NativeFilterSpec
        {
            FiltEnabled = Enabled,
            FiltMode = Mode,
            FiltCutoff = Cutoff,
            FiltRes = Res,
            FiltVoiceMask = VoiceMask,
            FiltEnvStart = EnvStart,
            FiltEnvTicks = EnvTicks,
            FiltEnvStep = EnvStep,
            FiltEnvDelta = EnvDelta,
            FiltLfoTicks = LfoTicks,
            FiltLfoSpeed = LfoSpeed,
            FiltStage2Delay = Stage2Delay,
            FiltStage2Mode = Stage2Mode,
            FiltStage2Cutoff = Stage2Cutoff,
            FiltStage2ResMask = Stage2ResMask,
            FtLen = (byte)ftCount,
            FtLoop = FtLoop ?? -1,
        };
        for (int i = 0; i < ftCount; i++)
        {
            f.FtL[i] = FtRows![i].Wave;
            f.FtR[i] = FtRows[i].Note;
        }
        return f;
    }
}

public sealed record SidFontLayer
{
    public string Chip { get; init; } = "8580";
    public string? GenomeHex { get; init; }
    public SidFontGenomeData? Genome { get; init; }
    public SidFontFilterData? Filter { get; init; }
    public float DetuneCents { get; init; }
    public byte LayerVol { get; init; } = 15;

    public static unsafe SidFontLayer FromNative(
        in NativeSidGenome genome,
        in NativeFilterSpec filter,
        string chip = "8580",
        float detuneCents = 0f,
        byte layerVol = 15)
    {
        NativeSidGenome g = genome;
        var bytes = new byte[sizeof(NativeSidGenome)];
        MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref g, 1)).CopyTo(bytes);

        return new SidFontLayer
        {
            Chip = string.IsNullOrWhiteSpace(chip) ? "8580" : chip,
            GenomeHex = Convert.ToHexString(bytes).ToLowerInvariant(),
            Genome = SidFontGenomeData.FromNative(in g),
            Filter = filter.FiltEnabled != 0 ? SidFontFilterData.FromNative(in filter) : null,
            DetuneCents = detuneCents,
            LayerVol = layerVol,
        };
    }

    public unsafe NativeSidGenome ResolveGenome()
    {
        if (!string.IsNullOrWhiteSpace(GenomeHex))
        {
            byte[] raw = Convert.FromHexString(GenomeHex);
            if (raw.Length == sizeof(NativeSidGenome))
            {
                NativeSidGenome g = default;
                raw.AsSpan().CopyTo(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref g, 1)));
                return g;
            }
        }

        if (Genome is not null)
            return Genome.ToNative();

        throw new InvalidOperationException("SidFontLayer contains neither a valid GenomeHex nor structured Genome data.");
    }

    public NativeFilterSpec ResolveFilter() =>
        Filter is { Enabled: not 0 } f ? f.ToNative() : default;

    public SidFontTableCost ComputeTableCost()
    {
        var g = ResolveGenome();
        var f = ResolveFilter();
        var tables = new SongTables();
        var emitter = new TableEmitter();
        bool is6581 = DualSid.Is6581(Chip);

        emitter.AppendWavetable(tables, in g);
        if (GenomeTables.GenomeUsesPulse(in g))
            emitter.AppendPulseTable(tables, in g);
        if (f.FiltEnabled != 0)
            emitter.AppendFilterProgram(tables, in f, is6581);

        return new SidFontTableCost
        {
            WtRows = tables.WtL.Count,
            PtRows = tables.PtL.Count,
            FtRows = tables.FtL.Count,
        };
    }

    /// <summary>
    /// Returns true if this layer uses Ring-Mod (<c>0x04</c>) or Hard-Sync (<c>0x02</c>)
    /// in <see cref="NativeSidGenome.FirstWave"/>, wavetable waveform rows (<c>0x10..0xEF</c>),
    /// or GT2 <c>0xF7</c> (<c>SETWAVE</c>) operands. GT2 delay rows (<c>0x00..0x0F</c>) are never mod bits.
    /// </summary>
    public bool HasModBits()
    {
        var g = ResolveGenome();
        if (g.FirstWave >= 0x10 && g.FirstWave < 0xF0 && (g.FirstWave & 0x06) != 0)
            return true;
        int n = Math.Clamp((int)g.WtLen, 0, 16);
        unsafe
        {
            for (int i = 0; i < n; i++)
            {
                byte w = g.WtWave[i];
                if (w >= 0x10 && w < 0xF0 && (w & 0x06) != 0)
                    return true;
                if (w == 0xF7)
                {
                    byte op = g.WtNote[i];
                    if (op >= 0x10 && op < 0xF0 && (op & 0x06) != 0)
                        return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Returns a copy of this layer with Ring-Mod (<c>0x04</c>) and Hard-Sync (<c>0x02</c>) bits masked out
    /// for single-voice-per-chip tiers where no modulator voice is allocated on the same SID,
    /// preserving GT2 delay rows (<c>0x00..0x0F</c>) and also sanitizing <c>0xF7</c> (<c>SETWAVE</c>) operands.
    /// </summary>
    public SidFontLayer WithoutModBits()
    {
        if (!HasModBits())
            return this;
        var g = ResolveGenome();
        if (g.FirstWave >= 0x10 && g.FirstWave < 0xF0)
            g.FirstWave = (byte)(g.FirstWave & 0xF9);
        int n = Math.Clamp((int)g.WtLen, 0, 16);
        unsafe
        {
            for (int i = 0; i < n; i++)
            {
                byte w = g.WtWave[i];
                if (w >= 0x10 && w < 0xF0)
                {
                    g.WtWave[i] = (byte)(w & 0xF9);
                }
                else if (w == 0xF7)
                {
                    byte op = g.WtNote[i];
                    if (op >= 0x10 && op < 0xF0)
                        g.WtNote[i] = (byte)(op & 0xF9);
                }
            }
        }
        g.RingModRatio = 1.498f;
        var f = ResolveFilter();
        return FromNative(in g, in f, Chip, DetuneCents, LayerVol);
    }

    /// <summary>
    /// Returns a copy of this layer with the 4-bit Sustain nibble (<c>SR &gt;&gt; 4</c>) replaced,
    /// keeping <see cref="GenomeHex"/>, <see cref="Genome"/>, and <see cref="Filter"/> synchronized.
    /// </summary>
    public SidFontLayer WithSustain(int newSustain)
    {
        var g = ResolveGenome();
        byte clampedS = (byte)Math.Clamp(newSustain, 0, 15);
        byte newSr = (byte)((clampedS << 4) | (g.Sr & 0x0F));
        if (newSr == g.Sr)
            return this;
        g.Sr = newSr;
        var f = ResolveFilter();
        return FromNative(in g, in f, Chip, DetuneCents, LayerVol);
    }

    /// <summary>
    /// Returns true if this layer contains any feature that is unsafe to leak from a <c>short</c>
    /// cell into a <c>long</c> or <c>sustained</c> cell (Issue #95):
    /// <list type="number">
    /// <item>Early gate-off in wavetable (<c>#82</c>): explicit waveform row <c>0x10..0xDF</c> with
    /// gate bit 0 clear, or GT2 <c>0xF7</c> (<c>SETWAVE</c>) with operand gate bit 0 clear.</item>
    /// <item><c>0xF6</c> (<c>SETSR</c>) wavetable override setting Sustain nibble <c>&lt;= 1</c>.</item>
    /// <item>Explicit looping pulse table (<c>PtLen &gt; 0 &amp;&amp; PtLoop &gt;= 0</c>).</item>
    /// </list>
    /// </summary>
    public bool HasShortToSustainedLeakHazard()
    {
        var g = ResolveGenome();
        if (g.PtLen > 0 && g.PtLoop >= 0)
            return true;

        int n = Math.Clamp((int)g.WtLen, 0, 16);
        unsafe
        {
            for (int i = 0; i < n; i++)
            {
                byte w = g.WtWave[i];
                byte note = g.WtNote[i];
                if (w is >= 0x10 and <= 0xDF && (w & 1) == 0)
                    return true;
                if (w == 0xF7 && (note & 1) == 0)
                    return true;
                if (w == 0xF6 && ((note >> 4) & 0x0F) <= 1)
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Returns a copy of this layer with vibrato cleared (<c>HasVib=0</c>, <c>VibDelay=0</c>,
    /// <c>VibCmp=0</c>, <c>VibShift=0</c>), keeping <see cref="GenomeHex"/>, <see cref="Genome"/>,
    /// and <see cref="Filter"/> synchronized.
    /// </summary>
    public SidFontLayer WithVibratoCleared()
    {
        var g = ResolveGenome();
        if (g.HasVib == 0 && g.VibDelay == 0 && g.VibCmp == 0 && g.VibShift == 0)
            return this;
        g.HasVib = 0;
        g.VibDelay = 0;
        g.VibCmp = 0;
        g.VibShift = 0;
        var f = ResolveFilter();
        return FromNative(in g, in f, Chip, DetuneCents, LayerVol);
    }
}

/// <summary>
/// Complete in-memory representation of a <c>.sidfont</c> v2 multi-profile archive.
/// </summary>
public sealed class SidFontFile
{
    public SidFontManifest Manifest { get; set; } = new();
    public SidFontBank Bank { get; set; } = new();
    public List<SidFontVisualRecord> Visuals { get; set; } = [];
    public string ActiveProfile { get; set; } = "";
    public Dictionary<string, SidFontBank> ProfileBanks { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool IsPartialLoad { get; set; }
    public string? SourcePath { get; set; }

    public string ResolveActiveProfile() =>
        !string.IsNullOrWhiteSpace(ActiveProfile) ? ActiveProfile : Manifest.ResolveDefaultProfile();

    public int GetActiveMultispeed() =>
        ProfileBanks.Count > 1 || Manifest.Profiles.Count > 1
            ? SidFontManifest.ParseProfileKey(ResolveActiveProfile()).Multispeed
            : Math.Max(1, Manifest.Multispeed);

    public Dictionary<string, SidFontBank> GetAllProfileBanksSnapshot()
    {
        var map = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in ProfileBanks)
            map[k] = v;
        string active = ResolveActiveProfile();
        map[active] = Bank;
        return map;
    }

    public bool SwitchProfile(string profile)
    {
        if (string.IsNullOrWhiteSpace(profile))
            return false;

        string? canonicalKey = null;
        foreach (string key in ProfileBanks.Keys)
        {
            if (string.Equals(key, profile, StringComparison.OrdinalIgnoreCase))
            {
                canonicalKey = key;
                break;
            }
        }
        if (canonicalKey is null)
            return false;

        string prev = ResolveActiveProfile();
        if (!string.IsNullOrWhiteSpace(prev))
            ProfileBanks[prev] = Bank;
        ActiveProfile = canonicalKey;
        Bank = ProfileBanks[canonicalKey];

        var (chip, ms) = SidFontManifest.ParseProfileKey(canonicalKey);
        SidFontEngineInfo? engine = Manifest.ProfileEngines is not null
            && Manifest.ProfileEngines.TryGetValue(canonicalKey, out var pe) ? pe : null;
        SidFontCoverageInfo? cov = Manifest.ProfileCoverages is not null
            && Manifest.ProfileCoverages.TryGetValue(canonicalKey, out var pc) ? pc : null;
        Manifest = Manifest with
        {
            PrimaryChip = chip,
            Multispeed = ms,
            Engine = engine,
            Coverage = cov,
        };
        return true;
    }
}
