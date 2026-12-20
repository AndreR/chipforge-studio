using ChipForge.Core;
using ChipForge.Core.Diagnostics;

namespace ChipForge.Tools.Commands;

/// <summary>
/// Developer &amp; agent CLI command for ChipForge Audio Judge (<c>wav</c> and <c>sng</c> modes in Etappe 2).
/// Prints compact <c>CCF-1</c> diagnostics to stdout and returns exit code <c>0</c> (no HIGH clusters),
/// <c>2</c> (>= 1 HIGH cluster), or <c>1</c> (argument/file error).
/// </summary>
public static class AudioJudgeCommand
{
    public static int Run(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (args.Length < 2)
        {
            PrintUsage();
            return 1;
        }

        string mode = args[0].ToLowerInvariant();
        string inputPath = args[1];
        if (!File.Exists(inputPath))
        {
            Console.Error.WriteLine($"Error: File not found '{inputPath}'.");
            return 1;
        }

        string? jsonPath = null;
        bool includeAll = false;
        SidChipModel model = SidChipModel.Mos8580;
        int? multispeed = null;
        byte stereoMode = 0;
        bool noLoopWrap = false;

        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--json" when i + 1 < args.Length:
                    jsonPath = args[++i];
                    break;
                case "--all":
                    includeAll = true;
                    break;
                case "--model" when i + 1 < args.Length:
                    string m = args[++i].ToLowerInvariant();
                    model = m == "6581" ? SidChipModel.Mos6581 : SidChipModel.Mos8580;
                    break;
                case "--multispeed" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], out int msVal))
                    {
                        Console.Error.WriteLine("Error: Invalid --multispeed value.");
                        return 1;
                    }
                    multispeed = msVal;
                    break;
                case "--stereo" when i + 1 < args.Length:
                    if (!byte.TryParse(args[++i], out byte stVal))
                    {
                        Console.Error.WriteLine("Error: Invalid --stereo value (expected 0|1|2).");
                        return 1;
                    }
                    stereoMode = stVal;
                    break;
                case "--no-loop-wrap":
                    noLoopWrap = true;
                    break;
                default:
                    Console.Error.WriteLine($"Error: Unknown option '{args[i]}'.");
                    PrintUsage();
                    return 1;
            }
        }

        AudioJudgeReport report = mode switch
        {
            "wav" => AudioJudgeAnalyzer.AnalyzeWavFile(inputPath),
            "sng" => AudioJudgeAnalyzer.AnalyzeSngFile(inputPath, new DiagnosticCaptureOptions
            {
                ChipModels = [model],
                MultispeedOverride = multispeed,
                StereoMode = stereoMode,
                LoopWrapMs = noLoopWrap ? 0u : 2500u,
            }),
            _ => throw new ArgumentException($"Unknown audio-judge mode '{mode}' (expected 'wav' or 'sng')."),
        };

        if (!string.IsNullOrWhiteSpace(jsonPath))
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(jsonPath));
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(jsonPath, report.ToJson());
        }

        Console.Write(Ccf1Formatter.Format(report, includeAll));
        return report.ExitCode;
    }

    private static void PrintUsage()
    {
        Console.Error.WriteLine("""
            Usage:
              ChipForge.Tools audio-judge wav <input.wav> [--json <out.json>] [--all]
              ChipForge.Tools audio-judge sng <input.sng> [--model 8580|6581] [--multispeed N] [--stereo 0|1|2] [--no-loop-wrap] [--json <out.json>] [--all]
            """);
    }
}
