using ChipForge.Core;
using ChipForge.Core.Autotune;

namespace ChipForge.Tools.Commands;

/// <summary>
/// Converts a MIDI file to GT2 <c>.sng</c> / PSID <c>.sid</c> using <see cref="ConversionPipeline"/>,
/// supporting stacked <c>--sidfont</c> packs, Multi-SID, and optional Rust autotune fallback.
/// </summary>
public static class ConvertCommand
{
    public static int Run(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintUsage();
            return args.Length == 0 ? 1 : 0;
        }
        if (args.Contains("--eval-dir"))
            return EvaluateCommand.Run(args);

        var opts = new ConversionOptions();
        var sidFontPaths = new List<string>();
        bool mixOpt = false;
        var mixOptEffort = ChipForge.Core.MixOptimization.MixOptimizationEffort.Fast;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => (i + 1 < args.Length) ? args[++i] : throw new ArgumentException($"Missing value for {a}");

            switch (a)
            {
                case "-o":
                case "--out":
                case "--output":
                    opts.SngPath = Next();
                    break;
                case "--sidfont":
                    sidFontPaths.Add(Next());
                    break;
                case "--sf2":
                    opts.SoundFontPath = Next();
                    break;
                case "--audio-refs":
                    opts.AudioRefMapPath = Next();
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
                    opts.NumSids = int.Parse(Next());
                    break;
                case "--multispeed":
                    opts.Multispeed = int.Parse(Next());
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
                case "--no-layering":
                    opts.Layering = false;
                    break;
                case "--no-master-vol":
                    opts.NoMasterVol = true;
                    break;
                case "--mix-opt":
                    mixOpt = true;
                    break;
                case "--mix-opt-effort":
                    mixOptEffort = Next().ToLowerInvariant() switch
                    {
                        "fast" => ChipForge.Core.MixOptimization.MixOptimizationEffort.Fast,
                        "thorough" => ChipForge.Core.MixOptimization.MixOptimizationEffort.Thorough,
                        _ => ChipForge.Core.MixOptimization.MixOptimizationEffort.Standard,
                    };
                    break;
                case "--fidelity":
                    opts.FidelityReport = true;
                    break;
                case "--title":
                    opts.SongTitle = Next();
                    break;
                case "--author":
                    opts.Author = Next();
                    break;
                default:
                    if (!a.StartsWith('-'))
                    {
                        if (string.IsNullOrWhiteSpace(opts.MidiPath))
                            opts.MidiPath = a;
                        else if (string.IsNullOrWhiteSpace(opts.SngPath))
                            opts.SngPath = a;
                    }
                    else
                    {
                        throw new ArgumentException($"Unknown option '{a}' in convert command.");
                    }
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(opts.MidiPath))
            throw new ArgumentException("Input MIDI path is required.");
        if (!File.Exists(opts.MidiPath))
            throw new FileNotFoundException($"MIDI file not found: '{opts.MidiPath}'", opts.MidiPath);

        if (sidFontPaths.Count > 0)
            opts.SidFontPath = string.Join(";", sidFontPaths);

        IAutotuneHook? activeOverlayHook = null;
        if (mixOpt)
        {
            PreviewAudioService.ClearMixOptimizationOverlay();
            var mixSw = System.Diagnostics.Stopwatch.StartNew();
            string lastStage = string.Empty;
            int lastPctBucket = -1;
            int lastLineLen = 0;
            bool tty = !Console.IsOutputRedirected;
            var cliProgress = new Progress<ChipForge.Core.MixOptimization.MixOptimizationProgress>(p =>
            {
                string line = $"  [MixOpt] {p.Percent,3}% [{p.Stage}] {p.Message} ({(int)mixSw.Elapsed.TotalSeconds}s)";
                if (tty)
                {
                    int pad = Math.Max(0, lastLineLen - line.Length);
                    Console.Write($"\r{line}{new string(' ', pad)}");
                    lastLineLen = line.Length;
                }
                else if (!string.Equals(p.Stage, lastStage, StringComparison.Ordinal) || p.Percent / 10 != lastPctBucket)
                {
                    lastStage = p.Stage;
                    lastPctBucket = p.Percent / 10;
                    Console.WriteLine(line);
                }
            });
            var mixRes = PreviewAudioService.RunPostImportMixOptimization(opts, mixOptEffort, cliProgress);
            if (tty && lastLineLen > 0)
                Console.Write($"\r{new string(' ', lastLineLen)}\r");
            foreach (string line in mixRes.Report.SummaryLines)
                Console.WriteLine($"  [MixOpt] {line}");
            activeOverlayHook = PreviewAudioService.TryCreateActiveMixOverlayHook();
        }

        var res = new ConversionPipeline(autotuneHook: activeOverlayHook).Convert(opts);
        Console.WriteLine($"  -> SNG: {res.SngPath}");
        if (res.SidPath is not null)
            Console.WriteLine($"  -> SID: {res.SidPath} ({res.RelocatedBytes} B)");
        if (opts.FidelityReport && res.FidelityReport is { } fidelity)
        {
            string ramText = fidelity.RamBudgetBytes is int budget
                ? FormattableString.Invariant($" (RAM {fidelity.RelocatedBytes} / {budget} B)")
                : string.Empty;
            Console.WriteLine(FormattableString.Invariant(
                $"  -> Fidelity: notes kept {fidelity.NoteRetention:P1}, ZX02 {fidelity.FootprintBytes} B{ramText}"));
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
        return 0;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Usage: ChipForge.Tools convert <input.mid> [-o <out.sng>] [options]

            Options:
              --sidfont <path>       .sidfont pack path (repeatable or comma/semicolon-separated for stacking)
              --autotune [always]    Enable live Rust autotuner fallback (or 'always' to re-tune with .sidfont seed)
              --autotune-effort E    fast|normal|thorough|exhaustive
              --sf2 <path>           SoundFont path for live autotuner
              --audio-refs <path>    audio_refs.json path for direct-audio autotuning
              --sids 1|2|3           Number of SID chips (or --dual-sid / --triple-sid)
              --sid-model 8580|6581  Primary SID model (--sid-models 8580,6581,... for mixed chips)
              --multispeed 1|2|4     Player speed multiplier
              --accompany / --no-accompany / --accompany-style <style>
              --no-layering / --no-master-vol / --fidelity
              --mix-opt              Run post-import Mix & Filter optimization pass
              --mix-opt-effort E     fast|standard|thorough (default: fast)
            """);
    }
}
