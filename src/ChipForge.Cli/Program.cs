using ChipForge.Core;
using ChipForge.Core.SidFont;

namespace ChipForge.Cli;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length > 0 && string.Equals(args[0], "sidfont-backport", StringComparison.OrdinalIgnoreCase))
            return SidFontSyncCliRunner.Run(args[1..], backportOnly: true);

        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintUsage();
            return args.Length == 0 ? 1 : 0;
        }

        ParsedConversionArgs parsed;
        try
        {
            parsed = ConversionCliHelper.ParseArgs(args, allowBatch: true, allowMixOpt: false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }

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
                    var fileOpts = ConversionCliHelper.CloneOptionsForMidi(parsed.Options, mid);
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
            ConversionCliHelper.PrintConversionSummary(opts, singleRes);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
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
}
