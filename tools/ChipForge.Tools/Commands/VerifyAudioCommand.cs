using System.Text;
using ChipForge.Core;
using ChipForge.Core.Diagnostics;

namespace ChipForge.Tools.Commands;

public static class VerifyAudioCommand
{
    public static int Run(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintUsage();
            return args.Length == 0 ? 1 : 0;
        }

        string sngPath = "";
        string? midiPath = null;
        string? sf2Path = null;
        string sidModel = "8580";
        string? sidWavPath = null;
        string? refWavPath = null;
        int? multispeed = null;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for '{a}'.");
            switch (a)
            {
                case "--midi":
                    midiPath = Next();
                    break;
                case "--sf2":
                    sf2Path = Next();
                    break;
                case "--sid-model":
                    sidModel = Next();
                    break;
                case "--multispeed":
                    multispeed = int.Parse(Next());
                    break;
                case "--sid-wav":
                    sidWavPath = Next();
                    break;
                case "--ref-wav":
                    refWavPath = Next();
                    break;
                default:
                    if (!a.StartsWith('-') && string.IsNullOrWhiteSpace(sngPath))
                        sngPath = a;
                    else
                        throw new ArgumentException($"Unknown option '{a}' in verify-audio.");
                    break;
            }
        }

        var report = SidAudioVerifier.VerifySngFile(sngPath, midiPath, sf2Path, sidModel, sidWavPath, refWavPath, multispeed);
        if (report.JudgeReport is not null)
        {
            Console.Write(Ccf1Formatter.Format(report.JudgeReport));
            return report.Passed ? 0 : 2;
        }

        Console.WriteLine($"VERIFY-AUDIO: {Path.GetFileName(sngPath)} -> {(report.Passed ? "PASS" : "FAIL")}");
        Console.WriteLine($"  Duration={report.DurationSec:F1}s | Peak={report.PeakAbs:F4} | Clipped={report.ClippedSamples} | DC={report.DcOffset:F5}");
        foreach (string issue in report.Issues)
            Console.WriteLine($"  [ISSUE] {issue}");
        return report.Passed ? 0 : 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Usage: ChipForge.Tools verify-audio <input.sng> [options]

            Options:
              --midi <path>         Optional source MIDI for dry A/B comparison
              --sf2 <path>          Optional SoundFont (.sf2) for dry A/B comparison
              --sid-model 8580|6581 Target SID model (default: 8580)
              --multispeed N        Playback speed multiplier override
              --sid-wav <path>      Write stateless dry 48 kHz SID WAV
              --ref-wav <path>      Write stateless dry 48 kHz SF2 WAV (needs --midi and --sf2)
            """);
    }
}
