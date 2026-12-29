using ChipForge.Core;
using ChipForge.Core.Accompaniment;
using ChipForge.Core.SidFont;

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
        if (args.Length > 0 && string.Equals(args[0], "sidfont-backport", StringComparison.OrdinalIgnoreCase))
            return RunSidFontBackport(args[1..]);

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
            if (opts.FidelityReport && singleRes.FidelityReport is { } fidelity)
            {
                string budgetText = fidelity.RamBudgetBytes is int budget
                    ? FormattableString.Invariant($" (RAM {fidelity.RelocatedBytes} / {budget} B)")
                    : string.Empty;
                Console.WriteLine(FormattableString.Invariant(
                    $"  -> Fidelity: notes kept {fidelity.NoteRetention:P1}, ZX02 {fidelity.FootprintBytes} B{budgetText}"));
                PrintAudioFidelity(opts, singleRes);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static void PrintAudioFidelity(ConversionOptions opts, ConversionResult res)
    {
        var audio = SidAudioVerifier.VerifyConversionResult(opts, res);
        if (audio is null)
        {
            Console.WriteLine("  -> Audio fidelity: skipped (needs --sf2, the source MIDI and the native DSP library)");
            return;
        }

        Console.WriteLine($"  -> Audio fidelity: {SidAudioVerifier.FormatSummary(audio)}");
        foreach (string issue in audio.Issues)
            Console.WriteLine($"     [ISSUE] {issue}");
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
        FidelityReport = src.FidelityReport,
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
        Console.WriteLine("         --sidfont <pack.sidfont>, --strophes auto|1..8, --video-standard pal|ntsc, --arrangement <file.chipforge>,");
        Console.WriteLine("         --gt2reloc <path>, --zx02 <path>, --copyright <text>, --fidelity");
        Console.WriteLine("         sidfont-backport --source <high.sidfont> --target <low.sidfont> --sf2 <file.sf2> [--source-profile <key>] [--target-profile <key>] [--out <out.sidfont>] [--workers N] [--force]");
    }

    private static int RunSidFontBackport(string[] args)
    {
        string? sourcePath = null, targetPath = null, sf2Path = null, outPath = null;
        string? sourceProfile = null, targetProfile = null;
        bool force = false;
        int workers = Math.Max(1, Environment.ProcessorCount);
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--source" when i + 1 < args.Length: sourcePath = args[++i]; break;
                case "--target" when i + 1 < args.Length: targetPath = args[++i]; break;
                case "--source-profile" when i + 1 < args.Length: sourceProfile = args[++i]; break;
                case "--target-profile" when i + 1 < args.Length: targetProfile = args[++i]; break;
                case "--sf2" when i + 1 < args.Length: sf2Path = args[++i]; break;
                case "--out" when i + 1 < args.Length: outPath = args[++i]; break;
                case "--workers" when i + 1 < args.Length:
                    string workersArg = args[++i];
                    if (!int.TryParse(workersArg, out int w) || w < 1)
                    {
                        Console.Error.WriteLine($"Invalid value for --workers: '{workersArg}' (expected positive integer).");
                        return 1;
                    }
                    workers = w;
                    break;
                case "--force": force = true; break;
                default:
                    Console.Error.WriteLine($"Unknown or incomplete option: {args[i]}");
                    return 1;
            }
        }

        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(targetPath) || string.IsNullOrWhiteSpace(sf2Path))
        {
            Console.Error.WriteLine("Usage: ChipForge.Cli sidfont-backport --source <high.sidfont> --target <low.sidfont> --sf2 <file.sf2> [--source-profile <key>] [--target-profile <key>] [--out <out.sidfont>] [--workers N] [--force]");
            return 1;
        }

        outPath ??= targetPath;
        var sourceFont = SidFontArchive.Load(sourcePath, profile: sourceProfile, loadAllProfiles: false);
        var targetFont = SidFontArchive.Load(targetPath, profile: targetProfile, loadAllProfiles: true);

        Console.WriteLine($"[backport] Source: {Path.GetFileName(sourcePath)} [{sourceFont.ResolveActiveProfile()}] ({sourceFont.Manifest.PrimaryChip} {sourceFont.Manifest.Multispeed}x, {sourceFont.Bank.Entries.Count} entries)");
        Console.WriteLine($"[backport] Target: {Path.GetFileName(targetPath)} [{targetFont.ResolveActiveProfile()}] ({targetFont.Manifest.PrimaryChip} {targetFont.Manifest.Multispeed}x, {targetFont.Bank.Entries.Count} entries)");
        Console.WriteLine($"[backport] SF2:    {sf2Path} (force={force})");

        var reevaluator = SidFontBuilderService.CreateCascadeReevaluator(
            sf2Path,
            targetFont.Manifest.PrimaryChip,
            targetFont.Manifest.Multispeed);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var res = SidFontCascadeSync.SyncFromHigherMultispeed(
            sourceFont,
            targetFont,
            reevaluator,
            forceReimport: force,
            onProgress: (done, total, name) =>
            {
                if (done % 25 == 0 || done == total)
                    Console.WriteLine($"[backport] {done}/{total}: {name}");
            },
            maxDegreeOfParallelism: workers);
        sw.Stop();

        SidFontArchive.Save(outPath, res.File);
        var s = res.Stats;
        Console.WriteLine($"[backport] Done in {sw.Elapsed.TotalSeconds:F1}s -> {outPath}");
        Console.WriteLine($"[backport] Stats: {s.SourceMultispeed}x -> {s.TargetMultispeed}x | New={s.ImportedNewTiers}, UpdatedInherited={s.UpdatedInheritedTiers}, ReplacedNativeBetter={s.ReplacedNativeWithBetterTiers}, KeptBetter={s.KeptBetterExistingTiers}, SkippedUnchanged={s.SkippedUnchangedTiers}, Locked={s.SkippedLockedEntries}");
        return 0;
    }
}
