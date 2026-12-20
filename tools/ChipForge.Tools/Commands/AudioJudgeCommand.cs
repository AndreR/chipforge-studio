using System.Text;
using ChipForge.Core;
using ChipForge.Core.Diagnostics;

namespace ChipForge.Tools.Commands;

/// <summary>
/// Developer &amp; agent CLI command for ChipForge Audio Judge (<c>wav</c>, <c>sng</c>, <c>ab</c>, <c>diff</c>, <c>corpus-diff</c>).
/// Prints compact <c>CCF-1</c> diagnostics to stdout and returns:
/// <c>0</c> = pass, <c>2</c> = HIGH defect cluster / regression, <c>3</c> = vitality guardrail breach, <c>1</c> = CLI error.
/// </summary>
public static class AudioJudgeCommand
{
    public static int Run(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length < 2)
        {
            PrintUsage();
            return 1;
        }

        string mode = args[0].ToLowerInvariant();
        return mode switch
        {
            "wav" => RunWav(args[1..]),
            "sng" => RunSng(args[1..]),
            "ab" => RunAb(args[1..]),
            "diff" => RunDiff(args[1..]),
            "corpus-diff" => RunCorpusDiff(args[1..]),
            _ => UnknownMode(mode),
        };
    }

    private static int UnknownMode(string mode)
    {
        Console.Error.WriteLine($"Error: Unknown audio-judge mode '{mode}'.");
        PrintUsage();
        return 1;
    }

    private static int RunWav(string[] args)
    {
        string inputPath = args[0];
        if (!File.Exists(inputPath))
        {
            Console.Error.WriteLine($"Error: File not found '{inputPath}'.");
            return 1;
        }

        string? jsonPath = null;
        string? savePath = null;
        bool includeAll = false;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--json" when i + 1 < args.Length: jsonPath = args[++i]; break;
                case "--save" when i + 1 < args.Length: savePath = args[++i]; break;
                case "--all": includeAll = true; break;
                default:
                    Console.Error.WriteLine($"Error: Unknown option '{args[i]}'.");
                    return 1;
            }
        }

        var report = AudioJudgeAnalyzer.AnalyzeWavFile(inputPath);
        WriteOutputs(report, jsonPath, savePath, includeAll);
        return report.ExitCode;
    }

    private static int RunSng(string[] args)
    {
        string inputPath = args[0];
        if (!File.Exists(inputPath))
        {
            Console.Error.WriteLine($"Error: File not found '{inputPath}'.");
            return 1;
        }

        string? jsonPath = null;
        string? savePath = null;
        bool includeAll = false;
        SidChipModel model = SidChipModel.Mos8580;
        int? multispeed = null;
        byte stereoMode = 0;
        bool noLoopWrap = false;

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--json" when i + 1 < args.Length: jsonPath = args[++i]; break;
                case "--save" when i + 1 < args.Length: savePath = args[++i]; break;
                case "--all": includeAll = true; break;
                case "--model" when i + 1 < args.Length:
                    model = args[++i] == "6581" ? SidChipModel.Mos6581 : SidChipModel.Mos8580;
                    break;
                case "--multispeed" when i + 1 < args.Length:
                    multispeed = int.Parse(args[++i]);
                    break;
                case "--stereo" when i + 1 < args.Length:
                    stereoMode = byte.Parse(args[++i]);
                    break;
                case "--no-loop-wrap": noLoopWrap = true; break;
                default:
                    Console.Error.WriteLine($"Error: Unknown option '{args[i]}'.");
                    return 1;
            }
        }

        var report = AudioJudgeAnalyzer.AnalyzeSngFile(inputPath, new DiagnosticCaptureOptions
        {
            ChipModels = [model],
            MultispeedOverride = multispeed,
            StereoMode = stereoMode,
            LoopWrapMs = noLoopWrap ? 0u : 2500u,
        });
        WriteOutputs(report, jsonPath, savePath, includeAll);
        return report.ExitCode;
    }

    private static int RunAb(string[] args)
    {
        string midiPath = args[0];
        if (!File.Exists(midiPath))
        {
            Console.Error.WriteLine($"Error: MIDI file not found '{midiPath}'.");
            return 1;
        }

        string? sf2Path = null;
        string? sngPath = null;
        string? sidFontPath = null;
        string? jsonPath = null;
        string? savePath = null;
        string? style = null;
        AccompanimentMode accompany = AccompanimentMode.Auto;
        SidChipModel model = SidChipModel.Mos8580;
        int numSids = 1;
        int multispeed = 1;
        byte stereoMode = 0;
        bool includeAll = false;

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--sf2" when i + 1 < args.Length: sf2Path = args[++i]; break;
                case "--sng" when i + 1 < args.Length: sngPath = args[++i]; break;
                case "--sidfont" when i + 1 < args.Length: sidFontPath = args[++i]; break;
                case "--sids" when i + 1 < args.Length: numSids = Math.Clamp(int.Parse(args[++i]), 1, 3); break;
                case "--multispeed" when i + 1 < args.Length: multispeed = int.Parse(args[++i]); break;
                case "--model" when i + 1 < args.Length:
                    model = args[++i] == "6581" ? SidChipModel.Mos6581 : SidChipModel.Mos8580;
                    break;
                case "--stereo" when i + 1 < args.Length: stereoMode = byte.Parse(args[++i]); break;
                case "--accompany" when i + 1 < args.Length:
                    accompany = args[++i].ToLowerInvariant() switch
                    {
                        "on" => AccompanimentMode.On,
                        "off" => AccompanimentMode.Off,
                        _ => AccompanimentMode.Auto,
                    };
                    break;
                case "--style" when i + 1 < args.Length: style = args[++i]; break;
                case "--mix-opt": break; // reserved hook
                case "--json" when i + 1 < args.Length: jsonPath = args[++i]; break;
                case "--save" when i + 1 < args.Length: savePath = args[++i]; break;
                case "--all": includeAll = true; break;
                default:
                    Console.Error.WriteLine($"Error: Unknown option '{args[i]}'.");
                    return 1;
            }
        }

        if (string.IsNullOrWhiteSpace(sf2Path) || !File.Exists(sf2Path))
        {
            Console.Error.WriteLine("Error: --sf2 <existing.sf2> is required for audio-judge ab.");
            return 1;
        }

        string? tmpDir = null;
        try
        {
            AudioJudgeReport report;
            if (!string.IsNullOrWhiteSpace(sngPath))
            {
                if (!File.Exists(sngPath))
                {
                    Console.Error.WriteLine($"Error: SNG file not found '{sngPath}'.");
                    return 1;
                }
                report = AudioJudgeAnalyzer.AnalyzeAb(sngPath, midiPath, sf2Path, new DiagnosticCaptureOptions
                {
                    ChipModels = [model],
                    MultispeedOverride = multispeed,
                    StereoMode = stereoMode,
                    LoopWrapMs = 0,
                });
            }
            else
            {
                tmpDir = Path.Combine(Path.GetTempPath(), $"cf_aj_ab_{Guid.NewGuid():N}");
                Directory.CreateDirectory(tmpDir);
                string outSng = Path.Combine(tmpDir, "converted.sng");
                var opts = new ConversionOptions
                {
                    MidiPath = midiPath,
                    SngPath = outSng,
                    SoundFontPath = sf2Path,
                    SidFontPath = sidFontPath,
                    NumSids = numSids,
                    Multispeed = multispeed,
                    SidModel = model,
                    Accompany = accompany,
                    AccompanyStyle = style ?? "auto",
                };
                var convRes = new ConversionPipeline().Convert(opts, _ => { });
                var parsed = SngReader.ReadFile(convRes.SngPath, multispeed);
                var attr = TickAttributionMap.FromConversion(opts, convRes, parsed);
                report = AudioJudgeAnalyzer.AnalyzeAb(parsed, midiPath, sf2Path, new DiagnosticCaptureOptions
                {
                    ChipModels = [model],
                    MultispeedOverride = multispeed,
                    StereoMode = stereoMode,
                    LoopWrapMs = 0,
                }, attribution: attr, sourceName: Path.GetFileName(midiPath));
            }

            WriteOutputs(report, jsonPath, savePath, includeAll);
            bool vitalityOk = report.AbMetrics is null
                || (report.AbMetrics.BrightnessOk && report.AbMetrics.DutyOk && report.AbMetrics.CrestOk);
            return !vitalityOk ? 3 : report.ExitCode;
        }
        finally
        {
            if (tmpDir is not null)
            {
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        }
    }

    private static int RunDiff(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: ChipForge.Tools audio-judge diff <before.cfj> <after.cfj>");
            return 1;
        }
        var before = AudioJudgeSnapshot.Load(args[0]);
        var after = AudioJudgeSnapshot.Load(args[1]);
        var diff = AudioJudgeDiffer.Compare(before, after);
        Console.Write(AudioJudgeDiffer.FormatCompact(diff));
        return diff.ExitCode;
    }

    private static int RunCorpusDiff(string[] args)
    {
        string midiDir = args[0];
        if (!Directory.Exists(midiDir))
        {
            Console.Error.WriteLine($"Error: Directory not found '{midiDir}'.");
            return 1;
        }

        string? sf2Path = null;
        string? baselinePath = null;
        string? savePath = null;
        string? sidFontPath = null;
        SidChipModel model = SidChipModel.Mos8580;
        int numSids = 1;
        int multispeed = 1;
        int limit = 20;

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--sf2" when i + 1 < args.Length: sf2Path = args[++i]; break;
                case "--baseline" when i + 1 < args.Length: baselinePath = args[++i]; break;
                case "--save" when i + 1 < args.Length: savePath = args[++i]; break;
                case "--sidfont" when i + 1 < args.Length: sidFontPath = args[++i]; break;
                case "--sids" when i + 1 < args.Length: numSids = Math.Clamp(int.Parse(args[++i]), 1, 3); break;
                case "--multispeed" when i + 1 < args.Length: multispeed = int.Parse(args[++i]); break;
                case "--model" when i + 1 < args.Length:
                    model = args[++i] == "6581" ? SidChipModel.Mos6581 : SidChipModel.Mos8580;
                    break;
                case "--limit" when i + 1 < args.Length: limit = Math.Max(1, int.Parse(args[++i])); break;
                case "--mix-opt": break;
                default:
                    Console.Error.WriteLine($"Error: Unknown option '{args[i]}'.");
                    return 1;
            }
        }

        if (string.IsNullOrWhiteSpace(sf2Path) || !File.Exists(sf2Path))
        {
            Console.Error.WriteLine("Error: --sf2 <existing.sf2> is required for corpus-diff.");
            return 1;
        }

        var midis = Directory.EnumerateFiles(midiDir, "*.mid", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();

        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_aj_corp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var reports = new List<AudioJudgeReport>(midis.Count);
            var pipeline = new ConversionPipeline();
            foreach (string mid in midis)
            {
                string outSng = Path.Combine(tmpDir, $"{Guid.NewGuid():N}.sng");
                var opts = new ConversionOptions
                {
                    MidiPath = mid,
                    SngPath = outSng,
                    SoundFontPath = sf2Path,
                    SidFontPath = sidFontPath,
                    NumSids = numSids,
                    Multispeed = multispeed,
                    SidModel = model,
                };
                var convRes = pipeline.Convert(opts, _ => { });
                var parsed = SngReader.ReadFile(convRes.SngPath, multispeed);
                var attr = TickAttributionMap.FromConversion(opts, convRes, parsed);
                reports.Add(AudioJudgeAnalyzer.AnalyzeAb(parsed, mid, sf2Path, new DiagnosticCaptureOptions
                {
                    ChipModels = [model],
                    MultispeedOverride = multispeed,
                    LoopWrapMs = 0,
                }, attribution: attr, sourceName: Path.GetRelativePath(midiDir, mid)));
            }

            var snap = AudioJudgeSnapshot.FromCorpus(reports);
            if (!string.IsNullOrWhiteSpace(savePath))
                snap.Save(savePath);

            if (!string.IsNullOrWhiteSpace(baselinePath) && File.Exists(baselinePath))
            {
                var baseline = AudioJudgeSnapshot.Load(baselinePath);
                var diff = AudioJudgeDiffer.Compare(baseline, snap);
                Console.Write(AudioJudgeDiffer.FormatCompact(diff));
                return diff.ExitCode;
            }

            Console.Write(AudioJudgeDiffer.FormatCorpusSummary(snap));
            return reports.Any(r => r.HasHighSeverity) ? 2 : 0;
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void WriteOutputs(AudioJudgeReport report, string? jsonPath, string? savePath, bool includeAll)
    {
        if (!string.IsNullOrWhiteSpace(jsonPath))
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(jsonPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(jsonPath, report.ToJson());
        }
        if (!string.IsNullOrWhiteSpace(savePath))
            AudioJudgeSnapshot.FromSingle(report).Save(savePath);
        Console.Write(Ccf1Formatter.Format(report, includeAll));
    }

    private static void PrintUsage()
    {
        Console.Error.WriteLine("""
            Usage:
              ChipForge.Tools audio-judge wav <input.wav> [--json <out.json>] [--save <out.cfj>] [--all]
              ChipForge.Tools audio-judge sng <input.sng> [--model 8580|6581] [--multispeed N] [--stereo 0|1|2] [--no-loop-wrap] [--json <out.json>] [--save <out.cfj>] [--all]
              ChipForge.Tools audio-judge ab <input.mid> --sf2 <ref.sf2> [--sng <in.sng>] [--sidfont <pack.sidfont>] [--sids 1|2|3] [--multispeed N] [--model 8580|6581] [--stereo 0|1|2] [--accompany auto|on|off] [--style <id>] [--save <out.cfj>] [--json <out.json>] [--all]
              ChipForge.Tools audio-judge diff <before.cfj> <after.cfj>
              ChipForge.Tools audio-judge corpus-diff <midi_dir> --sf2 <ref.sf2> [--baseline <base.cfj>] [--save <out.cfj>] [--sidfont <pack.sidfont>] [--sids 1|2|3] [--multispeed N] [--model 8580|6581] [--limit N]
            """);
    }
}
