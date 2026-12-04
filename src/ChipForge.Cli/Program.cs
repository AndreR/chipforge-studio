using ChipForge.Core;
using ChipForge.Core.Accompaniment;

namespace ChipForge.Cli;

public static class Program
{
    private sealed class CliArgs
    {
        public ConversionOptions Options { get; } = new();
        public string? BatchDir { get; set; }
        public bool Recursive { get; set; }
    }

    public static int Main(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintUsage();
            return args.Length == 0 ? 1 : 0;
        }

        CliArgs? parsed;
        try
        {
            parsed = ParseArgs(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
        if (parsed is null)
            return 1;

        var pipeline = new ConversionPipeline();

        if (!string.IsNullOrWhiteSpace(parsed.BatchDir))
        {
            if (!Directory.Exists(parsed.BatchDir))
            {
                Console.Error.WriteLine($"Error: directory not found: {parsed.BatchDir}");
                return 1;
            }
            var searchOpt = parsed.Recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            var midFiles = Directory.GetFiles(parsed.BatchDir, "*.mid", searchOpt)
                .Concat(Directory.GetFiles(parsed.BatchDir, "*.midi", searchOpt))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            Console.WriteLine($"Batch converting {midFiles.Count} MIDI file(s) in '{parsed.BatchDir}'...");
            int okCount = 0;
            foreach (string mid in midFiles)
            {
                try
                {
                    var fileOpts = CloneOptionsForBatch(parsed.Options, mid);
                    var res = pipeline.Convert(fileOpts);
                    Console.WriteLine($"  [OK] {Path.GetFileName(mid)} -> {Path.GetFileName(res.SngPath)}");
                    okCount++;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"  [ERR] {Path.GetFileName(mid)}: {ex.Message}");
                }
            }
            Console.WriteLine($"Batch finished: {okCount}/{midFiles.Count} succeeded.");
            return okCount == midFiles.Count ? 0 : 1;
        }

        var opts = parsed.Options;
        if (string.IsNullOrWhiteSpace(opts.MidiPath))
        {
            Console.Error.WriteLine("Error: missing MIDI input path.");
            return 1;
        }

        if (!File.Exists(opts.MidiPath))
        {
            Console.Error.WriteLine($"Error: file not found: {opts.MidiPath}");
            return 1;
        }

        try
        {
            var singleRes = pipeline.Convert(opts);
            Console.WriteLine($"  -> SNG: {singleRes.SngPath}");
            if (singleRes.SidPath is not null)
                Console.WriteLine($"  -> SID: {singleRes.SidPath} ({singleRes.RelocatedBytes} B)");
            if (singleRes.Zx02Path is not null)
                Console.WriteLine($"  -> ZX02: {singleRes.Zx02Path} ({singleRes.Zx02Bytes} B)");
            if (opts.Score && singleRes.ScoreReport is not null)
            {
                var s = singleRes.ScoreReport;
                Console.WriteLine($"  -> Score: {s.Total:F1}/100.0 [{s.Tier}] (Poly={s.Breakdown.Polyphony:F1}, Harm={s.Breakdown.Harmonic:F1}, Rhy={s.Breakdown.RhythmPerc:F1}, Dur={s.Breakdown.Duration:F1}, Foot={s.Breakdown.Footprint:F1})");
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static ConversionOptions CloneOptionsForBatch(ConversionOptions src, string midPath) => new()
    {
        MidiPath = midPath,
        SongTitle = src.SongTitle,
        Author = src.Author,
        Copyright = src.Copyright,
        TrackerTempo = src.TrackerTempo,
        PatternLen = src.PatternLen,
        Accompany = src.Accompany,
        AccompanyStyle = src.AccompanyStyle,
        Score = src.Score,
        Autotune = src.Autotune,
        AutotuneAlways = src.AutotuneAlways,
        AutotuneEffort = src.AutotuneEffort,
        SoundFontPath = src.SoundFontPath,
        SidFontStack = src.SidFontStack,
        SidFontPath = src.SidFontPath,
        AudioRefMap = src.AudioRefMap,
        AudioRefMapPath = src.AudioRefMapPath,
        SidModel = src.SidModel,
        SidModels = src.SidModels,
        NumSids = src.NumSids,
        Sid2Address = src.Sid2Address,
        StereoStage = src.StereoStage,
        MaxRamBytes = src.MaxRamBytes,
        NoMasterVol = src.NoMasterVol,
        Multispeed = src.Multispeed,
        Reverb = src.Reverb,
        VoiceAlloc = src.VoiceAlloc,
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
    };

    private static CliArgs? ParseArgs(string[] args)
    {
        var parsed = new CliArgs();
        var opts = parsed.Options;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => (i + 1 < args.Length) ? args[++i] : throw new ArgumentException($"Missing value for {a}");

            switch (a)
            {
                case "-d":
                case "--dir":
                    parsed.BatchDir = (i + 1 < args.Length && !args[i + 1].StartsWith('-')) ? args[++i] : ".";
                    break;
                case "-r":
                case "--recursive":
                    parsed.Recursive = true;
                    break;
                case "-o":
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
                    opts.TrackerTempo = int.Parse(Next());
                    break;
                case "--pattern-len":
                    opts.PatternLen = int.Parse(Next());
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
                case "-s":
                case "--score":
                    opts.Score = true;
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
                    opts.NumSids = int.Parse(Next());
                    break;
                case "--sid2-addr":
                    opts.Sid2Address = Convert.ToInt32(Next().Replace("$", "0x"), 16);
                    break;
                case "--stereo-stage":
                    opts.StereoStage = OptionEnumExtensions.ParseStereoStageMode(Next());
                    break;
                case "--max-ram-bytes":
                    opts.MaxRamBytes = int.Parse(Next());
                    break;
                case "--no-master-vol":
                    opts.NoMasterVol = true;
                    break;
                case "--multispeed":
                    opts.Multispeed = int.Parse(Next());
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
                case "--brightness":
                    opts.Brightness = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture);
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
                case "--strophes":
                {
                    string val = Next().Trim();
                    opts.Strophes = string.Equals(val, "auto", StringComparison.OrdinalIgnoreCase)
                        ? null
                        : int.Parse(val);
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
                    var proj = ArrangementProjectSerializer.Load(Next());
                    ArrangementProjectSerializer.ApplyToOptions(proj, opts);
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

    private static void PrintUsage()
    {
        Console.WriteLine("ChipForge.Cli - Standalone MIDI-to-SID / GoatTracker2 Converter (.NET 10 + Rust DSP)");
        Console.WriteLine("Usage: ChipForge.Cli [options] <input.mid>");
        Console.WriteLine("Options: -o <out.sng>, -d|--dir <dir>, -r|--recursive, --sid-model 8580|6581, --num-sids 1|2|3,");
        Console.WriteLine("         --sid2-addr <hex>, --stereo-stage <0..100>, --multispeed N, --tempo N, --pattern-len N,");
        Console.WriteLine("         --max-ram-bytes N, --no-master-vol, --reverb|--no-reverb, --voice-alloc <mode>,");
        Console.WriteLine("         --accompany|--no-accompany, --accompany-style auto|bordun|discantus|estampie|organum|arpeggio|none,");
        Console.WriteLine("         --autotune [always], --autotune-effort fast|normal|thorough|exhaustive, --brightness N,");
        Console.WriteLine("         --filter-routing auto|separate|all, --audibility-mode <mode>, --sf2 <path>, --audio-refs <audio_refs.json>,");
        Console.WriteLine("         --sidfont <pack.sidfont>, --strophes auto|1..8, --video-standard pal|ntsc, --arrangement <file.chipforge.json>,");
        Console.WriteLine("         --gt2reloc <path>, --zx02 <path>, --copyright <text>, --score");
    }
}
