using System.Globalization;
using System.Text;
using System.Text.Json;
using ChipForge.Core;
using ChipForge.Core.Diagnostics;
using ChipForge.Tools.Common;

namespace ChipForge.Tools.Commands;

/// <summary>
/// Developer &amp; agent CLI command for ChipForge Audio Judge
/// (<c>wav</c>, <c>sng</c>, <c>ab</c>, <c>diff</c>, <c>corpus-diff</c>, <c>slice</c>, <c>calibrate-hvsc</c>).
/// Prints compact <c>CCF-1</c> diagnostics to stdout and returns:
/// <c>0</c> = pass, <c>2</c> = HIGH defect cluster / regression, <c>3</c> = vitality guardrail breach, <c>1</c> = CLI error.
/// </summary>
public static class AudioJudgeCommand
{
    public static int Run(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length < 1)
        {
            PrintUsage();
            return 1;
        }

        string mode = args[0].ToLowerInvariant();
        if (mode == "calibrate-hvsc")
            return RunCalibrateHvsc(args[1..]);

        if (args.Length < 2)
        {
            PrintUsage();
            return 1;
        }

        return mode switch
        {
            "wav" => RunWav(args[1..]),
            "sng" => RunSng(args[1..]),
            "ab" => RunAb(args[1..]),
            "diff" => RunDiff(args[1..]),
            "corpus-diff" => RunCorpusDiff(args[1..]),
            "slice" => RunSlice(args[1..]),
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
        string? annotationsPath = null;
        string? momentumPath = null;
        bool includeAll = false;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--json" when i + 1 < args.Length: jsonPath = args[++i]; break;
                case "--save" when i + 1 < args.Length: savePath = args[++i]; break;
                case "--annotations" when i + 1 < args.Length: annotationsPath = args[++i]; break;
                case "--momentum" when i + 1 < args.Length: momentumPath = args[++i]; break;
                case "--all": includeAll = true; break;
                default:
                    Console.Error.WriteLine($"Error: Unknown option '{args[i]}'.");
                    return 1;
            }
        }

        var report = AudioJudgeAnalyzer.AnalyzeWavFile(inputPath);
        report = ApplyAnnotations(report, annotationsPath, inputPath);
        WriteOutputs(report, jsonPath, savePath, includeAll, ResolveMomentumPath(momentumPath, savePath));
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
        string? annotationsPath = null;
        string? momentumPath = null;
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
                case "--annotations" when i + 1 < args.Length: annotationsPath = args[++i]; break;
                case "--momentum" when i + 1 < args.Length: momentumPath = args[++i]; break;
                case "--all": includeAll = true; break;
                case "--model" when i + 1 < args.Length:
                    model = args[++i] == "6581" ? SidChipModel.Mos6581 : SidChipModel.Mos8580;
                    break;
                case "--multispeed" when i + 1 < args.Length:
                    multispeed = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--stereo" when i + 1 < args.Length:
                    stereoMode = byte.Parse(args[++i], CultureInfo.InvariantCulture);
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
        report = ApplyAnnotations(report, annotationsPath, inputPath);
        WriteOutputs(report, jsonPath, savePath, includeAll, ResolveMomentumPath(momentumPath, savePath));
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
        string? annotationsPath = null;
        string? momentumPath = null;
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
                case "--sids" when i + 1 < args.Length: numSids = Math.Clamp(int.Parse(args[++i], CultureInfo.InvariantCulture), 1, 3); break;
                case "--multispeed" when i + 1 < args.Length: multispeed = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--model" when i + 1 < args.Length:
                    model = args[++i] == "6581" ? SidChipModel.Mos6581 : SidChipModel.Mos8580;
                    break;
                case "--stereo" when i + 1 < args.Length: stereoMode = byte.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--accompany" when i + 1 < args.Length:
                    accompany = args[++i].ToLowerInvariant() switch
                    {
                        "on" => AccompanimentMode.On,
                        "off" => AccompanimentMode.Off,
                        _ => AccompanimentMode.Auto,
                    };
                    break;
                case "--style" when i + 1 < args.Length: style = args[++i]; break;
                case "--mix-opt": break;
                case "--json" when i + 1 < args.Length: jsonPath = args[++i]; break;
                case "--save" when i + 1 < args.Length: savePath = args[++i]; break;
                case "--annotations" when i + 1 < args.Length: annotationsPath = args[++i]; break;
                case "--momentum" when i + 1 < args.Length: momentumPath = args[++i]; break;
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

            report = ApplyAnnotations(report, annotationsPath, midiPath);
            WriteOutputs(report, jsonPath, savePath, includeAll, ResolveMomentumPath(momentumPath, savePath));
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
            Console.Error.WriteLine("Usage: ChipForge.Tools audio-judge diff <before.cfj> <after.cfj> [--momentum <judge_momentum.jsonl>] [--note <text>]");
            return 1;
        }

        string beforePath = args[0];
        string afterPath = args[1];
        string? momentumPath = null;
        string? note = null;
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--momentum" when i + 1 < args.Length: momentumPath = args[++i]; break;
                case "--note" when i + 1 < args.Length: note = args[++i]; break;
                default:
                    Console.Error.WriteLine($"Error: Unknown option '{args[i]}'.");
                    return 1;
            }
        }

        var before = AudioJudgeSnapshot.Load(beforePath);
        var after = AudioJudgeSnapshot.Load(afterPath);
        var diff = AudioJudgeDiffer.Compare(before, after);
        if (!string.IsNullOrWhiteSpace(momentumPath))
            AudioJudgeMomentumStore.AppendFromDiff(momentumPath, diff, before, after, note);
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
        string? annotationsDir = null;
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
                case "--annotations" when i + 1 < args.Length: annotationsDir = args[++i]; break;
                case "--sids" when i + 1 < args.Length: numSids = Math.Clamp(int.Parse(args[++i], CultureInfo.InvariantCulture), 1, 3); break;
                case "--multispeed" when i + 1 < args.Length: multispeed = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--model" when i + 1 < args.Length:
                    model = args[++i] == "6581" ? SidChipModel.Mos6581 : SidChipModel.Mos8580;
                    break;
                case "--limit" when i + 1 < args.Length: limit = Math.Max(1, int.Parse(args[++i], CultureInfo.InvariantCulture)); break;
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
                var rep = AudioJudgeAnalyzer.AnalyzeAb(parsed, mid, sf2Path, new DiagnosticCaptureOptions
                {
                    ChipModels = [model],
                    MultispeedOverride = multispeed,
                    LoopWrapMs = 0,
                }, attribution: attr, sourceName: Path.GetRelativePath(midiDir, mid));

                string? explicitAnn = !string.IsNullOrWhiteSpace(annotationsDir)
                    ? Path.Combine(annotationsDir, Path.GetFileName(mid) + ".annotations.json")
                    : null;
                rep = ApplyAnnotations(rep, explicitAnn, mid);
                reports.Add(rep);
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

    private static int RunSlice(string[] args)
    {
        string inputPath = args[0];
        if (!File.Exists(inputPath))
        {
            Console.Error.WriteLine($"Error: File not found '{inputPath}'.");
            return 1;
        }

        double t0 = 0.0;
        double t1 = 2.0;
        bool hasWindow = false;
        string? sf2Path = null;
        string? sngPath = null;
        string? sidFontPath = null;
        SidChipModel model = SidChipModel.Mos8580;
        int numSids = 1;
        int? multispeed = null;
        byte stereoMode = 0;
        int targetVoice = 0;
        int targetChannel = -1;
        string? momentumPath = null;
        string? probeDir = null;
        string? tag = null;
        bool linearHarmonics = false;
        bool noSom = false;

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--at" when i + 1 < args.Length:
                    if (!TryParseTimeRange(args[++i], out t0, out t1))
                    {
                        Console.Error.WriteLine("Error: Invalid --at range (expected <t0>..<t1>, e.g. 1.0..2.5).");
                        return 1;
                    }
                    hasWindow = true;
                    break;
                case "--sf2" when i + 1 < args.Length: sf2Path = args[++i]; break;
                case "--sng" when i + 1 < args.Length: sngPath = args[++i]; break;
                case "--sidfont" when i + 1 < args.Length: sidFontPath = args[++i]; break;
                case "--sids" when i + 1 < args.Length: numSids = Math.Clamp(int.Parse(args[++i], CultureInfo.InvariantCulture), 1, 3); break;
                case "--multispeed" when i + 1 < args.Length: multispeed = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--model" when i + 1 < args.Length:
                    model = args[++i] == "6581" ? SidChipModel.Mos6581 : SidChipModel.Mos8580;
                    break;
                case "--stereo" when i + 1 < args.Length: stereoMode = byte.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--voice" when i + 1 < args.Length: targetVoice = Math.Clamp(int.Parse(args[++i], CultureInfo.InvariantCulture), 0, 8); break;
                case "--channel" when i + 1 < args.Length: targetChannel = Math.Clamp(int.Parse(args[++i], CultureInfo.InvariantCulture), -1, 15); break;
                case "--momentum" when i + 1 < args.Length: momentumPath = args[++i]; break;
                case "--probe" when i + 1 < args.Length: probeDir = args[++i]; break;
                case "--tag" when i + 1 < args.Length: tag = args[++i]; break;
                case "--linear-harmonics": linearHarmonics = true; break;
                case "--no-som": noSom = true; break;
                default:
                    Console.Error.WriteLine($"Error: Unknown option '{args[i]}'.");
                    return 1;
            }
        }

        if (!hasWindow)
        {
            Console.Error.WriteLine("Error: --at <t0>..<t1> is required for audio-judge slice.");
            return 1;
        }

        string ext = Path.GetExtension(inputPath).ToLowerInvariant();
        string sourceName = Path.GetFileName(inputPath);
        var momentumLines = AudioJudgeMomentumStore.FormatMomentumLines(momentumPath, sourceName);

        if (ext == ".wav")
        {
            List<SomProbeMarker> markers = [];
            if (!noSom && !string.IsNullOrWhiteSpace(probeDir))
            {
                var rep = AudioJudgeAnalyzer.AnalyzeWavFile(inputPath);
                markers = CollectSomMarkers(rep, t0, t1);
            }
            var res = AudioJudgeSliceService.SliceWav(
                inputPath, t0, t1, probeDir, tag, linearHarmonics, momentumLines, markers);
            Console.Write(res.CcfSliceText);
            return 0;
        }

        var capOpts = new DiagnosticCaptureOptions
        {
            ChipModels = [model],
            MultispeedOverride = multispeed,
            StereoMode = stereoMode,
            LoopWrapMs = 0,
        };

        if (ext == ".sng")
        {
            var sng = SngReader.ReadFile(inputPath, multispeedOverride: multispeed);
            List<SomProbeMarker> markers = [];
            if (!noSom && !string.IsNullOrWhiteSpace(probeDir))
            {
                var rep = AudioJudgeAnalyzer.AnalyzeSng(sng, capOpts, sourceName);
                markers = CollectSomMarkers(rep, t0, t1);
                if (!linearHarmonics && rep.Clusters.Any(c => c.FactorCode == DiagFactorCode.DissonantClashIntra))
                    linearHarmonics = true;
            }
            var res = AudioJudgeSliceService.SliceSngOrAb(
                sng, capOpts, t0, t1, sourceName,
                targetVoice: targetVoice, targetChannel: targetChannel,
                probeOutDir: probeDir, tag: tag, linearHarmonics: linearHarmonics,
                momentumLines: momentumLines, markers: markers);
            Console.Write(res.CcfSliceText);
            return 0;
        }

        if (ext is ".mid" or ".midi")
        {
            if (string.IsNullOrWhiteSpace(sf2Path) || !File.Exists(sf2Path))
            {
                Console.Error.WriteLine("Error: --sf2 <existing.sf2> is required when slicing a MIDI file.");
                return 1;
            }

            string? tmpDir = null;
            try
            {
                ParsedSngSong sng;
                TickAttributionMap attr;
                if (!string.IsNullOrWhiteSpace(sngPath))
                {
                    if (!File.Exists(sngPath))
                    {
                        Console.Error.WriteLine($"Error: SNG file not found '{sngPath}'.");
                        return 1;
                    }
                    sng = SngReader.ReadFile(sngPath, multispeedOverride: multispeed);
                    var convOpts = new ConversionOptions { MidiPath = inputPath, SngPath = sngPath, SoundFontPath = sf2Path, NumSids = sng.NumSids, Multispeed = multispeed ?? sng.DetectedMultispeed };
                    attr = TickAttributionMap.FromConversion(convOpts, new ConversionResult { SngPath = sngPath }, sng);
                }
                else
                {
                    tmpDir = Path.Combine(Path.GetTempPath(), $"cf_aj_slc_{Guid.NewGuid():N}");
                    Directory.CreateDirectory(tmpDir);
                    string outSng = Path.Combine(tmpDir, "converted.sng");
                    var opts = new ConversionOptions
                    {
                        MidiPath = inputPath,
                        SngPath = outSng,
                        SoundFontPath = sf2Path,
                        SidFontPath = sidFontPath,
                        NumSids = numSids,
                        Multispeed = multispeed ?? 1,
                        SidModel = model,
                    };
                    var convRes = new ConversionPipeline().Convert(opts, _ => { });
                    sng = SngReader.ReadFile(convRes.SngPath, multispeed ?? 1);
                    attr = TickAttributionMap.FromConversion(opts, convRes, sng);
                }

                List<SomProbeMarker> markers = [];
                if (!noSom && !string.IsNullOrWhiteSpace(probeDir))
                {
                    var rep = AudioJudgeAnalyzer.AnalyzeAb(sng, inputPath, sf2Path, capOpts, attribution: attr, sourceName: sourceName);
                    markers = CollectSomMarkers(rep, t0, t1);
                    if (!linearHarmonics && rep.Clusters.Any(c => c.FactorCode == DiagFactorCode.DissonantClashIntra))
                        linearHarmonics = true;
                }
                var res = AudioJudgeSliceService.SliceSngOrAb(
                    sng, capOpts, t0, t1, sourceName,
                    midiPath: inputPath, sf2Path: sf2Path, attribution: attr,
                    targetVoice: targetVoice, targetChannel: targetChannel,
                    probeOutDir: probeDir, tag: tag, linearHarmonics: linearHarmonics,
                    momentumLines: momentumLines, markers: markers);
                Console.Write(res.CcfSliceText);
                return 0;
            }
            finally
            {
                if (tmpDir is not null)
                {
                    try { Directory.Delete(tmpDir, recursive: true); } catch { }
                }
            }
        }

        Console.Error.WriteLine($"Error: Unsupported file extension '{ext}' for slice (expected .wav, .sng, .mid).");
        return 1;
    }

    private static int RunCalibrateHvsc(string[] args)
    {
        string dir = Directory.GetCurrentDirectory();
        int maxFiles = 25;
        SidChipModel model = SidChipModel.Mos8580;
        string? outPath = null;
        int traceSeconds = 12;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--dir" when i + 1 < args.Length: dir = args[++i]; break;
                case "--max-files" when i + 1 < args.Length: maxFiles = Math.Max(1, int.Parse(args[++i], CultureInfo.InvariantCulture)); break;
                case "--seconds" when i + 1 < args.Length: traceSeconds = Math.Clamp(int.Parse(args[++i], CultureInfo.InvariantCulture), 2, 60); break;
                case "--model" when i + 1 < args.Length:
                    model = args[++i] == "6581" ? SidChipModel.Mos6581 : SidChipModel.Mos8580;
                    break;
                case "--out" when i + 1 < args.Length: outPath = args[++i]; break;
                default:
                    Console.Error.WriteLine($"Error: Unknown option '{args[i]}'.");
                    return 1;
            }
        }

        if (!Directory.Exists(dir))
        {
            Console.Error.WriteLine($"Error: Calibration directory not found '{dir}'.");
            return 1;
        }

        var files = Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories)
            .Where(p => Path.GetExtension(p).ToLowerInvariant() is ".sid" or ".sng" or ".wav")
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Take(maxFiles)
            .ToList();

        var sharpP50s = new List<float>();
        var sharpP95s = new List<float>();
        var promP95s = new List<float>();
        var roughP95s = new List<float>();
        int processed = 0;

        foreach (string file in files)
        {
            string ext = Path.GetExtension(file).ToLowerInvariant();
            try
            {
                if (ext == ".sid")
                {
                    byte[] data = File.ReadAllBytes(file);
                    if (!PsidRegisterTracer.TryParse(data, out var hdr, out _, out _))
                        continue;
                    double frameHz = hdr.IsNtsc ? 60.0 : 50.0;
                    int traceFrames = Math.Max(100, (int)Math.Round(frameHz * traceSeconds));
                    var tracer = new PsidRegisterTracer();
                    var frames = tracer.TraceSongFrames(data, Math.Max(0, hdr.StartSong - 1), traceFrames);
                    if (frames.Count < 25)
                        continue;
                    byte[] flat = new byte[frames.Count * 25];
                    for (int f = 0; f < frames.Count; f++)
                        Buffer.BlockCopy(frames[f], 0, flat, f * 25, 25);
                    bool is6581 = model == SidChipModel.Mos6581;
                    var (sPct, pPct, rPct) = AudioJudgeSliceService.ComputeRegFramesCalibrationStats(flat, frames.Count, frameHz, is6581);
                    sharpP50s.Add(sPct[0]);
                    sharpP95s.Add(sPct[2]);
                    promP95s.Add(pPct[2]);
                    roughP95s.Add(rPct[2]);
                    processed++;
                }
                else
                {
                    var rep = ext == ".sng"
                        ? AudioJudgeAnalyzer.AnalyzeSngFile(file, new DiagnosticCaptureOptions { ChipModels = [model], LoopWrapMs = 0 })
                        : AudioJudgeAnalyzer.AnalyzeWavFile(file);
                    float maxSharp = rep.Clusters.Where(c => c.FactorCode == DiagFactorCode.HarshSharpness).Select(c => c.PeakValue).DefaultIfEmpty(1.6f).Max();
                    float maxProm = rep.Clusters.Where(c => c.FactorCode == DiagFactorCode.ResonanceSpike).Select(c => c.PeakValue).DefaultIfEmpty(6.0f).Max();
                    float maxRough = rep.Clusters.Where(c => c.FactorCode == DiagFactorCode.RoughModulation).Select(c => c.PeakValue).DefaultIfEmpty(0.22f).Max();
                    sharpP50s.Add(maxSharp * 0.8f);
                    sharpP95s.Add(maxSharp);
                    promP95s.Add(maxProm);
                    roughP95s.Add(maxRough);
                    processed++;
                }
            }
            catch
            {
                // Skip unreadable/RSID files during empirical corpus scan.
            }
        }

        // Cross-check poisoned-audio anchors (unfiltered 8% duty A5 pulse & 440+468 Hz beating).
        var (harshPeak, roughPeak) = MeasurePoisonedAnchors();

        var summary = new
        {
            model = model == SidChipModel.Mos6581 ? "MOS6581" : "MOS8580",
            directory = Path.GetFullPath(dir),
            files_scanned = files.Count,
            files_processed = processed,
            sharpness_acum = BuildDist(sharpP95s),
            sharpness_p50_median = Percentile(sharpP50s, 0.50f),
            prominence_db = BuildDist(promP95s),
            roughness_asper = BuildDist(roughP95s),
            thresholds = new { sharpness_acum = 2.40f, prominence_db = 10.5f, roughness_asper = 0.48f },
            poisoned_anchors = new { harsh_8pct_a5_acum = harshPeak, beating_440_468_asper = roughPeak },
        };

        var inv = CultureInfo.InvariantCulture;
        Console.WriteLine($"# CCF-1-CALIBRATE | MODEL={summary.model} | FILES={processed}/{files.Count}");
        Console.WriteLine($"# SHARP(acum) P50={Percentile(sharpP95s, 0.50f).ToString("0.00", inv)} P90={Percentile(sharpP95s, 0.90f).ToString("0.00", inv)} P95={Percentile(sharpP95s, 0.95f).ToString("0.00", inv)} P98={Percentile(sharpP95s, 0.98f).ToString("0.00", inv)} | lim=2.40 | poison={harshPeak.ToString("0.00", inv)}");
        Console.WriteLine($"# PROM(dB)    P50={Percentile(promP95s, 0.50f).ToString("0.0", inv)} P90={Percentile(promP95s, 0.90f).ToString("0.0", inv)} P95={Percentile(promP95s, 0.95f).ToString("0.0", inv)} P98={Percentile(promP95s, 0.98f).ToString("0.0", inv)} | lim=10.5");
        Console.WriteLine($"# ROUGH(asp)  P50={Percentile(roughP95s, 0.50f).ToString("0.00", inv)} P90={Percentile(roughP95s, 0.90f).ToString("0.00", inv)} P95={Percentile(roughP95s, 0.95f).ToString("0.00", inv)} P98={Percentile(roughP95s, 0.98f).ToString("0.00", inv)} | lim=0.48 | poison={roughPeak.ToString("0.00", inv)}");

        if (!string.IsNullOrWhiteSpace(outPath))
        {
            string full = Path.GetFullPath(outPath);
            string? outDir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
            File.WriteAllText(full, JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
        }
        return 0;
    }

    private static (float HarshAcum, float RoughAsper) MeasurePoisonedAnchors()
    {
        const uint sr = 48_000;
        const int n = 48_000 * 2;
        var pulse = new float[n];
        var beat = new float[n];
        double p0 = 0, p1 = 0, p2 = 0;
        for (int i = 0; i < n; i++)
        {
            p0 = (p0 + 880.0 / sr) % 1.0;
            pulse[i] = p0 < 0.08 ? 0.5f : -0.5f;

            p1 = (p1 + 440.0 / sr) % 1.0;
            p2 = (p2 + 468.0 / sr) % 1.0;
            beat[i] = 0.25f * ((float)(2.0 * p1 - 1.0) + (float)(2.0 * p2 - 1.0));
        }
        var hRep = AudioJudgeAnalyzer.AnalyzeWavSamples(pulse, pulse, sr, "poison_harsh.wav");
        var rRep = AudioJudgeAnalyzer.AnalyzeWavSamples(beat, beat, sr, "poison_beat.wav");
        float hVal = hRep.Clusters.Where(c => c.FactorCode == DiagFactorCode.HarshSharpness).Select(c => c.PeakValue).DefaultIfEmpty(0f).Max();
        float rVal = rRep.Clusters.Where(c => c.FactorCode == DiagFactorCode.RoughModulation).Select(c => c.PeakValue).DefaultIfEmpty(0f).Max();
        return (hVal, rVal);
    }

    private static object BuildDist(List<float> values) => new
    {
        p50 = Percentile(values, 0.50f),
        p90 = Percentile(values, 0.90f),
        p95 = Percentile(values, 0.95f),
        p98 = Percentile(values, 0.98f),
    };

    private static float Percentile(List<float> values, float p)
    {
        if (values.Count == 0) return 0f;
        var sorted = values.OrderBy(v => v).ToArray();
        int idx = Math.Clamp((int)Math.Round(p * (sorted.Length - 1)), 0, sorted.Length - 1);
        return sorted[idx];
    }

    private static List<SomProbeMarker> CollectSomMarkers(AudioJudgeReport rep, double t0, double t1)
    {
        var markers = new List<SomProbeMarker>();
        int idx = 1;
        foreach (var c in rep.Clusters)
        {
            foreach (var ex in c.TopExemplars)
            {
                if (ex.EndSec >= t0 && ex.StartSec <= t1)
                {
                    markers.Add(new SomProbeMarker(idx++, ex.StartSec, ex.EndSec, c.FactorCode.ToString()));
                    if (markers.Count >= 6) return markers;
                }
            }
        }
        return markers;
    }

    private static bool TryParseTimeRange(string spec, out double t0, out double t1)
    {
        t0 = 0;
        t1 = 0;
        string[] parts = spec.Split("..", StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2) return false;
        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out t0)) return false;
        if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out t1)) return false;
        return t1 > t0 && t0 >= 0;
    }

    private static AudioJudgeReport ApplyAnnotations(AudioJudgeReport report, string? explicitPath, string inputPath)
    {
        var ann = AudioJudgeAnnotationsFile.TryLoad(explicitPath, inputPath);
        return ann is null ? report : ann.ApplyTo(report);
    }

    private static string? ResolveMomentumPath(string? explicitPath, string? savePath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return explicitPath;
        if (!string.IsNullOrWhiteSpace(savePath))
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(savePath));
            if (!string.IsNullOrEmpty(dir))
            {
                string auto = Path.Combine(dir, "judge_momentum.jsonl");
                if (File.Exists(auto)) return auto;
            }
        }
        return null;
    }

    private static void WriteOutputs(
        AudioJudgeReport report,
        string? jsonPath,
        string? savePath,
        bool includeAll,
        string? momentumPath)
    {
        if (!string.IsNullOrWhiteSpace(jsonPath))
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(jsonPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(jsonPath, report.ToJson());
        }
        if (!string.IsNullOrWhiteSpace(savePath))
            AudioJudgeSnapshot.FromSingle(report).Save(savePath);
        var keys = report.Clusters.Select(c => AudioJudgeMomentumStore.BuildCanonicalKey(report.SourceName, c)).ToList();
        var mLines = AudioJudgeMomentumStore.FormatMomentumLines(momentumPath, report.SourceName, keys);
        Console.Write(Ccf1Formatter.Format(report, includeAll, mLines));
    }

    private static void PrintUsage()
    {
        Console.Error.WriteLine("""
            Usage:
              ChipForge.Tools audio-judge wav <input.wav> [--annotations <file>] [--momentum <jsonl>] [--json <out.json>] [--save <out.cfj>] [--all]
              ChipForge.Tools audio-judge sng <input.sng> [--model 8580|6581] [--multispeed N] [--stereo 0|1|2] [--no-loop-wrap] [--annotations <file>] [--momentum <jsonl>] [--json <out.json>] [--save <out.cfj>] [--all]
              ChipForge.Tools audio-judge ab <input.mid> --sf2 <ref.sf2> [--sng <in.sng>] [--sidfont <pack.sidfont>] [--sids 1|2|3] [--multispeed N] [--model 8580|6581] [--stereo 0|1|2] [--accompany auto|on|off] [--style <id>] [--annotations <file>] [--momentum <jsonl>] [--save <out.cfj>] [--json <out.json>] [--all]
              ChipForge.Tools audio-judge diff <before.cfj> <after.cfj> [--momentum <judge_momentum.jsonl>] [--note <text>]
              ChipForge.Tools audio-judge corpus-diff <midi_dir> --sf2 <ref.sf2> [--baseline <base.cfj>] [--save <out.cfj>] [--sidfont <pack.sidfont>] [--sids 1|2|3] [--multispeed N] [--model 8580|6581] [--annotations <dir>] [--limit N]
              ChipForge.Tools audio-judge slice <input.wav|sng|mid> --at <t0>..<t1> [--sf2 <ref.sf2>] [--sng <in.sng>] [--sidfont <pack.sidfont>] [--model 8580|6581] [--multispeed N] [--stereo 0|1|2] [--voice V] [--channel K] [--momentum <jsonl>] [--probe <out_dir>] [--tag <id>] [--linear-harmonics] [--no-som]
              ChipForge.Tools audio-judge calibrate-hvsc [--dir <hvsc_or_sng_dir>] [--max-files N] [--seconds S] [--model 8580|6581] [--out <calibration.json>]
            """);
    }
}
