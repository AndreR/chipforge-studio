using System.Globalization;
using System.Text;
using System.Text.Json;
using ChipForge.Core;
using ChipForge.Core.MixOptimization;

namespace ChipForge.Tools.Commands;

public static class EvaluateCommand
{
    public sealed record EvalEntry(
        string File,
        double Total,
        string Tier,
        double Polyphony,
        double Harmonic,
        double RhythmPerc,
        double Duration,
        double Footprint,
        int RamBytes,
        int Zx02Bytes,
        string? Error);

    public static int Run(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintUsage();
            return args.Length == 0 ? 1 : 0;
        }

        string dir = "";
        var sidFontPaths = new List<string>();
        string? sf2Path = null;
        int numSids = 1;
        int multispeed = 1;
        string sidModel = "8580";
        bool mixOpt = false;
        string? jsonOut = null;
        string? csvOut = null;
        int? limit = null;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for '{a}'.");
            switch (a)
            {
                case "--dir":
                case "--eval-dir":
                    dir = Next();
                    break;
                case "--sidfont":
                    sidFontPaths.Add(Next());
                    break;
                case "--sf2":
                    sf2Path = Next();
                    break;
                case "--sids":
                    numSids = int.Parse(Next());
                    break;
                case "--multispeed":
                    multispeed = int.Parse(Next());
                    break;
                case "--sid-model":
                    sidModel = Next();
                    break;
                case "--mix-opt":
                    mixOpt = true;
                    break;
                case "--json":
                    jsonOut = Next();
                    break;
                case "--csv":
                    csvOut = Next();
                    break;
                case "--limit":
                    limit = int.Parse(Next());
                    break;
                default:
                    if (!a.StartsWith('-') && string.IsNullOrWhiteSpace(dir))
                        dir = a;
                    else
                        throw new ArgumentException($"Unknown option '{a}' in eval-dir.");
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            throw new DirectoryNotFoundException($"Directory not found: '{dir}'");

        var midis = Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories)
            .Where(p => p.EndsWith(".mid", StringComparison.OrdinalIgnoreCase)
                     || p.EndsWith(".midi", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (limit is > 0 && midis.Count > limit.Value)
            midis = midis.Take(limit.Value).ToList();

        if (midis.Count == 0)
        {
            Console.WriteLine($"No .mid/.midi files found under '{dir}'.");
            return 0;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_EvalDir_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var entries = new List<EvalEntry>(midis.Count);
        try
        {
            string? sfPack = sidFontPaths.Count > 0 ? string.Join(";", sidFontPaths) : null;
            for (int idx = 0; idx < midis.Count; idx++)
            {
                string midi = midis[idx];
                string rel = Path.GetRelativePath(dir, midi);
                string sngOut = Path.Combine(tempDir, $"{idx:D4}.sng");
                var opts = new ConversionOptions
                {
                    MidiPath = midi,
                    SngPath = sngOut,
                    SidFontPath = sfPack,
                    SoundFontPath = sf2Path,
                    NumSids = numSids,
                    Multispeed = multispeed,
                    SidModel = OptionEnumExtensions.ParseSidChipModel(sidModel),
                    Score = true,
                };
                try
                {
                    IAutotuneHook? hook = null;
                    if (mixOpt)
                    {
                        PreviewAudioService.ClearMixOptimizationOverlay();
                        PreviewAudioService.RunPostImportMixOptimization(opts, MixOptimizationEffort.Fast);
                        hook = PreviewAudioService.TryCreateActiveMixOverlayHook();
                    }
                    var res = new ConversionPipeline(autotuneHook: hook).Convert(opts, _ => { });
                    var s = res.ScoreReport ?? new QualityScoreReport();
                    entries.Add(new EvalEntry(
                        rel, s.Total, s.Tier,
                        s.Breakdown.Polyphony, s.Breakdown.Harmonic, s.Breakdown.RhythmPerc,
                        s.Breakdown.Duration, s.Breakdown.Footprint,
                        res.RelocatedBytes, res.Zx02Bytes, null));
                }
                catch (Exception ex)
                {
                    entries.Add(new EvalEntry(rel, 0, "ERR", 0, 0, 0, 0, 0, 0, 0, ex.Message));
                }
            }
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }

        var sorted = entries.OrderByDescending(e => e.Total).ThenBy(e => e.File, StringComparer.OrdinalIgnoreCase).ToList();
        Console.WriteLine($"EVAL-DIR: {sorted.Count} MIDI(s) in '{dir}' [SIDs={numSids}, {multispeed}x, MixOpt={mixOpt}]");
        Console.WriteLine($"{"Total",6} {"Tier",-24} {"3V",5} {"Harm",5} {"Rhy",5} {"Dur",5} {"RAM/ZX02",11}  File");
        foreach (var e in sorted)
        {
            string sz = e.Zx02Bytes > 0 ? $"{e.Zx02Bytes}B" : (e.RamBytes > 0 ? $"{e.RamBytes}B" : "-");
            Console.WriteLine($"{e.Total,6:F1} {e.Tier,-24} {e.Polyphony,5:F1} {e.Harmonic,5:F1} {e.RhythmPerc,5:F1} {e.Duration,5:F1} {sz,11}  {e.File}");
        }

        if (!string.IsNullOrWhiteSpace(jsonOut))
        {
            File.WriteAllText(jsonOut, JsonSerializer.Serialize(sorted, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"  -> JSON: {jsonOut}");
        }
        if (!string.IsNullOrWhiteSpace(csvOut))
        {
            var sb = new StringBuilder();
            sb.AppendLine("File,Total,Tier,Polyphony,Harmonic,RhythmPerc,Duration,Footprint,RamBytes,Zx02Bytes,Error");
            foreach (var e in sorted)
            {
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "\"{0}\",{1:F1},\"{2}\",{3:F1},{4:F1},{5:F1},{6:F1},{7:F1},{8},{9},\"{10}\"",
                    e.File.Replace("\"", "\"\""), e.Total, e.Tier.Replace("\"", "\"\""),
                    e.Polyphony, e.Harmonic, e.RhythmPerc, e.Duration, e.Footprint,
                    e.RamBytes, e.Zx02Bytes, (e.Error ?? "").Replace("\"", "\"\"")));
            }
            File.WriteAllText(csvOut, sb.ToString());
            Console.WriteLine($"  -> CSV: {csvOut}");
        }

        return 0;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Usage: ChipForge.Tools eval-dir <directory> [options]

            Options:
              --sidfont <path>       .sidfont pack path (repeatable)
              --sf2 <path>           SoundFont (.sf2) path
              --sids 1|2|3           Number of SID chips (default: 1)
              --multispeed 1|2|4     Player speed multiplier (default: 1)
              --sid-model 8580|6581  Target SID model (default: 8580)
              --mix-opt              Enable post-import Mix & Filter optimization
              --json <path>          Export ranked results as JSON
              --csv <path>           Export ranked results as CSV
              --limit N              Evaluate at most N MIDI files
            """);
    }
}
