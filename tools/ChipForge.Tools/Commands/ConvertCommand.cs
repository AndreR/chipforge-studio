using ChipForge.Core;
using ChipForge.Core.Autotune;
using ChipForge.Core.MixOptimization;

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

        var parsed = ConversionCliHelper.ParseArgs(args, allowBatch: false, allowMixOpt: true);
        var opts = parsed.Options;

        if (string.IsNullOrWhiteSpace(opts.MidiPath))
            throw new ArgumentException("Input MIDI path is required.");
        if (!File.Exists(opts.MidiPath))
            throw new FileNotFoundException($"MIDI file not found: '{opts.MidiPath}'", opts.MidiPath);

        IAutotuneHook? activeOverlayHook = null;
        if (parsed.MixOpt)
        {
            PreviewAudioService.ClearMixOptimizationOverlay();
            var mixSw = System.Diagnostics.Stopwatch.StartNew();
            string lastStage = string.Empty;
            int lastPctBucket = -1;
            int lastLineLen = 0;
            bool tty = !Console.IsOutputRedirected;
            var cliProgress = new Progress<MixOptimizationProgress>(p =>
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
            var mixRes = PreviewAudioService.RunPostImportMixOptimization(opts, parsed.MixOptEffort, cliProgress);
            if (tty && lastLineLen > 0)
                Console.Write($"\r{new string(' ', lastLineLen)}\r");
            foreach (string line in mixRes.Report.SummaryLines)
                Console.WriteLine($"  [MixOpt] {line}");
            activeOverlayHook = PreviewAudioService.TryCreateActiveMixOverlayHook();
        }

        var res = new ConversionPipeline(autotuneHook: activeOverlayHook).Convert(opts);
        ConversionCliHelper.PrintConversionSummary(opts, res);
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
