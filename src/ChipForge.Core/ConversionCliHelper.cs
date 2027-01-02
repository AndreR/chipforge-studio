using System.Globalization;
using ChipForge.Core.Accompaniment;
using ChipForge.Core.MixOptimization;

namespace ChipForge.Core;

public sealed class ParsedConversionArgs
{
    public ConversionOptions Options { get; } = new();
    public string? BatchDir { get; set; }
    public bool Recursive { get; set; }
    public bool MixOpt { get; set; }
    public MixOptimizationEffort MixOptEffort { get; set; } = MixOptimizationEffort.Fast;
}

/// <summary>
/// Shared CLI option parser, batch option cloner, and fidelity summary printer for
/// <c>ChipForge.Cli</c> and <c>ChipForge.Tools convert</c>.
/// </summary>
public static class ConversionCliHelper
{
    public static ParsedConversionArgs ParseArgs(string[] args, bool allowBatch = true, bool allowMixOpt = true)
    {
        var parsed = new ParsedConversionArgs();
        var opts = parsed.Options;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => (i + 1 < args.Length) ? args[++i] : throw new ArgumentException($"Missing value for {a}");

            switch (a)
            {
                case "-d":
                case "--dir":
                    if (!allowBatch)
                        throw new ArgumentException($"Unknown option: '{a}'");
                    parsed.BatchDir = (i + 1 < args.Length && !args[i + 1].StartsWith('-')) ? args[++i] : ".";
                    break;
                case "-r":
                case "--recursive":
                    if (!allowBatch)
                        throw new ArgumentException($"Unknown option: '{a}'");
                    parsed.Recursive = true;
                    break;
                case "-o":
                case "--out":
                case "--output":
                    opts.SngPath = Next();
                    break;
                case "--title":
                    opts.SongTitle = Next();
                    break;
                case "--author":
                    opts.Author = Next();
                    break;
                case "--copyright":
                    opts.Copyright = Next();
                    break;
                case "--tempo":
                    opts.TrackerTempo = int.Parse(Next(), CultureInfo.InvariantCulture);
                    break;
                case "--pattern-len":
                    opts.PatternLen = int.Parse(Next(), CultureInfo.InvariantCulture);
                    break;
                case "--accompany":
                    opts.Accompany = AccompanimentMode.On;
                    break;
                case "--no-accompany":
                    opts.Accompany = AccompanimentMode.Off;
                    break;
                case "--accompany-style":
                    opts.AccompanyStyle = Next();
                    break;
                case "--fidelity":
                    opts.FidelityReport = true;
                    break;
                case "--autotune":
                    opts.Autotune = true;
                    if (i + 1 < args.Length && string.Equals(args[i + 1], "always", StringComparison.OrdinalIgnoreCase))
                    {
                        opts.AutotuneAlways = true;
                        i++;
                    }
                    break;
                case "--autotune-always":
                    opts.Autotune = true;
                    opts.AutotuneAlways = true;
                    break;
                case "--autotune-effort":
                    opts.AutotuneEffort = SearchOptionsPresets.Parse(Next());
                    break;
                case "--sf2":
                    opts.SoundFontPath = Next();
                    break;
                case "--audio-refs":
                    opts.AudioRefMapPath = Next();
                    break;
                case "--sidfont":
                {
                    string sfPath = Next();
                    opts.SidFontPath = string.IsNullOrWhiteSpace(opts.SidFontPath)
                        ? sfPath
                        : $"{opts.SidFontPath};{sfPath}";
                    break;
                }
                case "--model":
                case "--sid-model":
                    opts.SidModel = OptionEnumExtensions.ParseSidChipModel(Next());
                    break;
                case "--sid-models":
                    opts.SidModels = Next()
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(OptionEnumExtensions.ParseSidChipModel)
                        .ToArray();
                    break;
                case "--dual-sid":
                    opts.NumSids = 2;
                    break;
                case "--triple-sid":
                    opts.NumSids = 3;
                    break;
                case "--sids":
                case "--num-sids":
                    opts.NumSids = int.Parse(Next(), CultureInfo.InvariantCulture);
                    break;
                case "--sid2-addr":
                    opts.Sid2Address = Convert.ToInt32(Next().Replace("$", "0x"), 16);
                    break;
                case "--stereo-stage":
                    opts.StereoStage = OptionEnumExtensions.ParseStereoStageMode(Next());
                    break;
                case "--max-ram-bytes":
                    opts.MaxRamBytes = int.Parse(Next(), CultureInfo.InvariantCulture);
                    break;
                case "--no-master-vol":
                    opts.NoMasterVol = true;
                    break;
                case "--multispeed":
                    opts.Multispeed = int.Parse(Next(), CultureInfo.InvariantCulture);
                    break;
                case "--reverb":
                    opts.Reverb = true;
                    break;
                case "--no-reverb":
                    opts.Reverb = false;
                    break;
                case "--voice-alloc":
                    opts.VoiceAlloc = OptionEnumExtensions.ParseVoiceAllocationMode(Next());
                    break;
                case "--arpeggio-policy":
                    opts.ArpeggioPolicy = OptionEnumExtensions.ParseArpeggioPolicy(Next());
                    break;
                case "--brightness":
                    opts.Brightness = double.Parse(Next(), CultureInfo.InvariantCulture);
                    break;
                case "--filter-routing":
                    opts.FilterRouting = OptionEnumExtensions.ParseFilterRoutingMode(Next());
                    break;
                case "--audibility-mode":
                    opts.AudibilityMode = OptionEnumExtensions.ParseAudibilityMode(Next());
                    break;
                case "--no-layering":
                    opts.Layering = false;
                    break;
                case "--mix-opt":
                    if (!allowMixOpt)
                        throw new ArgumentException($"Unknown option: '{a}'");
                    parsed.MixOpt = true;
                    break;
                case "--mix-opt-effort":
                    if (!allowMixOpt)
                        throw new ArgumentException($"Unknown option: '{a}'");
                    parsed.MixOptEffort = Next().Trim().ToLowerInvariant() switch
                    {
                        "fast" => MixOptimizationEffort.Fast,
                        "standard" => MixOptimizationEffort.Standard,
                        "thorough" => MixOptimizationEffort.Thorough,
                        var bogus => throw new ArgumentException($"Invalid --mix-opt-effort '{bogus}'. Expected 'fast', 'standard', or 'thorough'."),
                    };
                    break;
                case "--strophes":
                {
                    string val = Next().Trim();
                    opts.Strophes = string.Equals(val, "auto", StringComparison.OrdinalIgnoreCase)
                        ? null
                        : int.Parse(val, CultureInfo.InvariantCulture);
                    break;
                }
                case "--video-standard":
                {
                    string vs = Next().Trim();
                    opts.VideoStandard = string.Equals(vs, "ntsc", StringComparison.OrdinalIgnoreCase)
                        ? VideoStandard.Ntsc
                        : VideoStandard.Pal;
                    break;
                }
                case "--arrangement":
                {
                    string arrPath = Next();
                    var proj = ProjectArchive.Load(arrPath);
                    ProjectArchive.ApplyToOptions(proj, opts, Path.GetDirectoryName(Path.GetFullPath(arrPath)));
                    break;
                }
                case "--gt2reloc":
                    opts.Gt2RelocPath = Next();
                    break;
                case "--zx02":
                    opts.Zx02Path = Next();
                    break;
                default:
                    if (a.StartsWith('-'))
                        throw new ArgumentException($"Unknown option: '{a}'");
                    if (string.IsNullOrWhiteSpace(opts.MidiPath))
                        opts.MidiPath = a;
                    else if (string.IsNullOrWhiteSpace(opts.SngPath))
                        opts.SngPath = a;
                    break;
            }
        }
        return parsed;
    }

    public static ConversionOptions CloneOptionsForMidi(ConversionOptions src, string midPath) => new()
    {
        MidiPath = midPath,
        SongTitle = src.SongTitle,
        Author = src.Author,
        Copyright = src.Copyright,
        TrackerTempo = src.TrackerTempo,
        PatternLen = src.PatternLen,
        ChannelPatternLens = src.ChannelPatternLens?.ToArray(),
        Accompany = src.Accompany,
        AccompanyStyle = src.AccompanyStyle,
        FidelityReport = src.FidelityReport,
        Autotune = src.Autotune,
        AutotuneAlways = src.AutotuneAlways,
        AutotuneEffort = src.AutotuneEffort,
        AutotuneIterations = src.AutotuneIterations,
        AutotuneSeed = src.AutotuneSeed,
        SoundFontPath = src.SoundFontPath,
        SidFontStack = src.SidFontStack,
        SidFontPath = src.SidFontPath,
        AudioRefMap = src.AudioRefMap,
        AudioRefMapPath = src.AudioRefMapPath,
        SidModel = src.SidModel,
        SidModels = src.SidModels?.ToArray(),
        NumSids = src.NumSids,
        Sid2Address = src.Sid2Address,
        StereoStage = src.StereoStage,
        ViceStereoPreviewMode = src.ViceStereoPreviewMode,
        MaxRamBytes = src.MaxRamBytes,
        NoMasterVol = src.NoMasterVol,
        Multispeed = src.Multispeed,
        Reverb = src.Reverb,
        VoiceAlloc = src.VoiceAlloc,
        ArpeggioPolicy = src.ArpeggioPolicy,
        Brightness = src.Brightness,
        FilterRouting = src.FilterRouting,
        AudibilityMode = src.AudibilityMode,
        Layering = src.Layering,
        Gt2RelocPath = src.Gt2RelocPath,
        Zx02Path = src.Zx02Path,
        Strophes = src.Strophes,
        VideoStandard = src.VideoStandard,
        TrackOverrides = src.TrackOverrides,
        StrophePlan = src.StrophePlan,
        TrackerOverrides = src.TrackerOverrides,
        Subtunes = src.Subtunes,
        StandaloneSong = src.StandaloneSong,
        MutableArrangement = src.MutableArrangement,
        CustomInstruments = src.CustomInstruments,
    };

    public static void PrintConversionSummary(ConversionOptions opts, ConversionResult res)
    {
        Console.WriteLine($"  -> SNG: {res.SngPath}");
        if (res.SidPath is not null)
            Console.WriteLine($"  -> SID: {res.SidPath} ({res.RelocatedBytes} B)");
        if (res.Zx02Path is not null)
            Console.WriteLine($"  -> ZX02: {res.Zx02Path} ({res.Zx02Bytes} B)");
        if (opts.FidelityReport && res.FidelityReport is { } fidelity)
        {
            string budgetText = fidelity.RamBudgetBytes is int budget
                ? FormattableString.Invariant($" (RAM {fidelity.RelocatedBytes} / {budget} B)")
                : string.Empty;
            Console.WriteLine(FormattableString.Invariant(
                $"  -> Fidelity: notes kept {fidelity.NoteRetention:P1}, ZX02 {fidelity.FootprintBytes} B{budgetText}"));
            var audio = SidAudioVerifier.VerifyConversionResult(opts, res);
            if (audio is null)
            {
                Console.WriteLine("  -> Audio fidelity: skipped (needs --sf2, the source MIDI and the native DSP library)");
            }
            else
            {
                Console.WriteLine($"  -> Audio fidelity: {SidAudioVerifier.FormatSummary(audio)}");
                foreach (string issue in audio.Issues)
                    Console.WriteLine($"     [ISSUE] {issue}");
            }
        }
    }
}
