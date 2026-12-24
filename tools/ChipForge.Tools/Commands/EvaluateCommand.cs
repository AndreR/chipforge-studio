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
        double NoteRetention,
        int RamBytes,
        int Zx02Bytes,
        double? SpectralDrift,
        double? MaxSectionDeviationDb,
        int? ClippedSamples,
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
        bool audio = false;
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
                case "--audio":
                    audio = true;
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

        if (audio && (string.IsNullOrWhiteSpace(sf2Path) || !File.Exists(sf2Path)))
        {
            Console.Error.WriteLine("WARN: --audio requested without a valid --sf2 path; audio fidelity metrics will be skipped.");
            audio = false;
        }
        else if (audio && !NativeDsp.IsAvailable())
        {
            Console.Error.WriteLine("WARN: --audio requested but native chipforge_dsp library is unavailable; audio fidelity metrics will be skipped.");
            audio = false;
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
                    FidelityReport = true,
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
                    var f = res.FidelityReport ?? new ConversionFidelityReport();
                    SidAudioAuditReport? audioReport = audio ? SidAudioVerifier.VerifyConversionResult(opts, res) : null;
                    entries.Add(new EvalEntry(
                        rel, f.NoteRetention,
                        res.RelocatedBytes, res.Zx02Bytes,
                        audioReport?.SpectralDrift, audioReport?.MaxSectionDeviationDb, audioReport?.ClippedSamples,
                        null));
                }
                catch (Exception ex)
                {
                    entries.Add(new EvalEntry(rel, 0, 0, 0, null, null, null, ex.Message));
                }
            }
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }

        var sorted = entries
            .OrderBy(e => e.Error is not null ? 1 : 0)
            .ThenByDescending(e => e.NoteRetention)
            .ThenBy(e => e.File, StringComparer.OrdinalIgnoreCase)
            .ToList();
        Console.WriteLine($"EVAL-DIR: {sorted.Count} MIDI(s) in '{dir}' [SIDs={numSids}, {multispeed}x, MixOpt={mixOpt}]");
        Console.WriteLine($"{"Kept",6} {"Drift",7} {"SecDev",7} {"Clip",6} {"RAM/ZX02",11}  File");
        foreach (var e in sorted)
        {
            string kept = e.Error is not null ? "ERR" : e.NoteRetention.ToString("P0", CultureInfo.InvariantCulture);
            string sz = e.Zx02Bytes > 0 ? $"{e.Zx02Bytes}B" : (e.RamBytes > 0 ? $"{e.RamBytes}B" : "-");
            string drift = e.SpectralDrift is { } d ? d.ToString("F4", CultureInfo.InvariantCulture) : "-";
            string dev = e.MaxSectionDeviationDb is { } v ? v.ToString("F1", CultureInfo.InvariantCulture) : "-";
            string clip = e.ClippedSamples?.ToString(CultureInfo.InvariantCulture) ?? "-";
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{kept,6} {drift,7} {dev,7} {clip,6} {sz,11}  {e.File}"));
        }

        if (!string.IsNullOrWhiteSpace(jsonOut))
        {
            File.WriteAllText(jsonOut, JsonSerializer.Serialize(sorted, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"  -> JSON: {jsonOut}");
        }
        if (!string.IsNullOrWhiteSpace(csvOut))
        {
            var sb = new StringBuilder();
            sb.AppendLine("File,NoteRetention,RamBytes,Zx02Bytes,SpectralDrift,MaxSectionDeviationDb,ClippedSamples,Error");
            foreach (var e in sorted)
            {
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "\"{0}\",{1:F4},{2},{3},{4},{5},{6},\"{7}\"",
                    e.File.Replace("\"", "\"\""), e.NoteRetention, e.RamBytes, e.Zx02Bytes,
                    e.SpectralDrift?.ToString("F4", CultureInfo.InvariantCulture) ?? "",
                    e.MaxSectionDeviationDb?.ToString("F2", CultureInfo.InvariantCulture) ?? "",
                    e.ClippedSamples?.ToString(CultureInfo.InvariantCulture) ?? "",
                    (e.Error ?? "").Replace("\"", "\"\"")));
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
              --audio                Also measure spectral drift / loudness stability / clipping against the SoundFont (needs --sf2; slow)
              --json <path>          Export ranked results as JSON
              --csv <path>           Export ranked results as CSV
              --limit N              Evaluate at most N MIDI files
            """);
    }
}
