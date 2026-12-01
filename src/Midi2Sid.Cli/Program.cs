using Midi2Sid.Core;
using Midi2Sid.Core.Accompaniment;

namespace Midi2Sid.Cli;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintUsage();
            return args.Length == 0 ? 1 : 0;
        }

        var opts = ParseArgs(args);
        if (opts is null || string.IsNullOrWhiteSpace(opts.MidiPath))
        {
            Console.Error.WriteLine("Error: missing MIDI input path.");
            return 1;
        }

        if (!File.Exists(opts.MidiPath))
        {
            Console.Error.WriteLine($"Error: file not found: {opts.MidiPath}");
            return 1;
        }

        var pipeline = new ConversionPipeline();
        var res = pipeline.Convert(opts);
        Console.WriteLine($"  -> SNG: {res.SngPath}");
        if (res.SidPath is not null)
            Console.WriteLine($"  -> SID: {res.SidPath} ({res.RelocatedBytes} B)");
        if (res.Zx02Path is not null)
            Console.WriteLine($"  -> ZX02: {res.Zx02Path} ({res.Zx02Bytes} B)");
        if (opts.Score && res.ScoreReport is not null)
        {
            var s = res.ScoreReport;
            Console.WriteLine($"  -> Score: {s.Total:F1}/100.0 [{s.Tier}] (Poly={s.Breakdown.Polyphony:F1}, Harm={s.Breakdown.Harmonic:F1}, Rhy={s.Breakdown.RhythmPerc:F1}, Dur={s.Breakdown.Duration:F1}, Foot={s.Breakdown.Footprint:F1})");
        }
        return 0;
    }

    private static ConversionOptions? ParseArgs(string[] args)
    {
        var opts = new ConversionOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => (i + 1 < args.Length) ? args[++i] : throw new ArgumentException($"Missing value for {a}");

            switch (a)
            {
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
                case "--score":
                    opts.Score = true;
                    break;
                case "--autotune":
                    opts.Autotune = true;
                    break;
                case "--sf2":
                    opts.SoundFontPath = Next();
                    break;
                case "--sid-model":
                    opts.SidModel = OptionEnumExtensions.ParseSidChipModel(Next());
                    break;
                case "--sid-models":
                    opts.SidModels = Next()
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(OptionEnumExtensions.ParseSidChipModel)
                        .ToArray();
                    break;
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
                case "--gt2reloc":
                    opts.Gt2RelocPath = Next();
                    break;
                case "--zx02":
                    opts.Zx02Path = Next();
                    break;
                default:
                    if (!a.StartsWith('-') && string.IsNullOrWhiteSpace(opts.MidiPath))
                        opts.MidiPath = a;
                    break;
            }
        }
        return opts;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Midi2Sid.Cli - Standalone MIDI-to-SID / GoatTracker2 Converter (.NET 10 + Rust DSP)");
        Console.WriteLine("Usage: Midi2Sid.Cli [options] <input.mid>");
        Console.WriteLine("Options: -o <out.sng>, --sid-model 8580|6581, --num-sids 1|2|3, --max-ram-bytes N,");
        Console.WriteLine("         --no-master-vol, --accompany|--no-accompany, --accompany-style auto|bordun|discantus|estampie|organum|arpeggio|none,");
        Console.WriteLine("         --autotune, --sf2 <path>, --multispeed N, --score");
    }
}
