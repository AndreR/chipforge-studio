using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using Midi2Sid.Core;
using Midi2Sid.Tools.Common;

namespace Midi2Sid.Tools.Commands;

/// <summary>
/// Generates a resumable, pre-tuned GM instrument bank (program x register x duration)
/// using the native SID optimizer and atomic per-cell JSON persistence.
/// </summary>
public static class GmBankCommand
{
    public const string DefaultSf2 = @"C:\C64\SoundFonts\FluidR3_GM.sf2";
    public const string DefaultCoverageCsv = BenchInstrCommand.DefaultCoverageCsv;
    private const float VelocityDyn = 0.8f;

    private static readonly Dictionary<string, (int Order, int[] Pitches)> RegisterSpecs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["low"] = (0, [36, 43, 48]),
        ["mid"] = (1, [55, 60, 67]),
        ["high"] = (2, [72, 79, 84]),
    };

    private static readonly Dictionary<string, (int Order, float GateSec)> DurationSpecs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["short"] = (0, 0.18f),
        ["long"] = (1, 0.70f),
    };

    public static int Run(string[] args)
    {
        var swTotal = Stopwatch.StartNew();
        var ap = ArgParser.Parse(args, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "resume" });

        string? outDir = ap.GetString("out");
        if (string.IsNullOrWhiteSpace(outDir))
        {
            Console.Error.WriteLine("Error: --out <dir> is required.");
            return 1;
        }

        string sf2Path = ap.GetString("sf2", DefaultSf2)!;
        if (!File.Exists(sf2Path))
        {
            Console.Error.WriteLine($"Error: SoundFont not found: '{sf2Path}'");
            return 1;
        }

        uint sampleRate = (uint)Math.Max(8000, ap.GetInt("rate", 22050));
        string modelArg = ap.GetString("model", "8580")!;
        bool is6581 = string.Equals(modelArg, "6581", StringComparison.OrdinalIgnoreCase);
        string modelNorm = is6581 ? "6581" : "8580";
        int iters = Math.Max(1, ap.GetInt("iters", 400));

        int[] programs = ParsePrograms(ap.GetString("programs", "all")!);
        string[] regs = ParseEnumList(ap.GetString("regs", "low,mid,high")!, RegisterSpecs.Keys, "regs");
        string[] durs = ParseEnumList(ap.GetString("durs", "short,long")!, DurationSpecs.Keys, "durs");

        string seedMode = (ap.GetString("seed-mode", "best")!).ToLowerInvariant();
        if (seedMode is not ("mapped" or "best"))
            throw new ArgumentException($"Invalid --seed-mode '{seedMode}'. Expected mapped|best.");

        string? coveragePath = ap.GetString("coverage", DefaultCoverageCsv);
        Dictionary<int, (int InstId, float Loss)>? bestStaticMap = null;
        if (seedMode == "best")
        {
            if (string.IsNullOrWhiteSpace(coveragePath))
                throw new ArgumentException("--coverage <coverage_matrix.csv> is required when --seed-mode is 'best'.");
            bestStaticMap = CoverageMatrix.LoadBestStaticPerProgram(coveragePath, GmPrograms.BaseInstCount);
        }

        bool resume = ap.HasFlag("resume");
        double limitMinutes = ap.GetDouble("limit-minutes", 0.0);

        Directory.CreateDirectory(outDir);

        string sf2NameStem = SanitizeFileName(Path.GetFileNameWithoutExtension(sf2Path));
        string jsonPath = Path.Combine(outDir, $"gm_bank_{modelNorm}_{sf2NameStem}.json");
        string summaryPath = Path.Combine(outDir, "gm_bank_summary.md");

        var (sf2Size, sf2Sha1Mb) = Sf2Probe.ComputeFingerprint(sf2Path);
        uint dspVersion = NativeDsp.midi2sid_dsp_version();
        string toolVersion = GetToolVersionString();

        var cellMap = new Dictionary<(int Program, string Reg, string Dur), GmBankCell>();
        if (resume && File.Exists(jsonPath))
        {
            var existing = Json.ReadFile<GmBankFile>(jsonPath);
            if (existing is not null)
            {
                if (!string.Equals(existing.Metadata.Model, modelNorm, StringComparison.OrdinalIgnoreCase)
                    || existing.Metadata.SampleRate != sampleRate
                    || !string.Equals(existing.Metadata.Sf2Sha256First1MbPlusSize, sf2Sha1Mb, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Existing bank '{jsonPath}' metadata mismatch (model={existing.Metadata.Model}, rate={existing.Metadata.SampleRate}, sha={existing.Metadata.Sf2Sha256First1MbPlusSize}).");
                }
                if (existing.Metadata.Iterations != iters || !string.Equals(existing.Metadata.SeedMode, seedMode, StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine($"[gm-bank] Warning: resuming existing bank with different iterations/seed-mode (existing={existing.Metadata.Iterations}/{existing.Metadata.SeedMode}, current={iters}/{seedMode}).");
                }

                foreach (var cell in existing.Cells)
                {
                    cellMap[(cell.Program, cell.Reg.ToLowerInvariant(), cell.Dur.ToLowerInvariant())] = cell;
                }
                Console.WriteLine($"[gm-bank] Resuming from '{jsonPath}': loaded {cellMap.Count} existing cells.");
            }
        }

        Console.WriteLine($"[gm-bank] Out={jsonPath}");
        Console.WriteLine($"[gm-bank] SF2={Path.GetFileName(sf2Path)} (size={sf2Size}, sha256_1mb={sf2Sha1Mb[..12]}...) | Model={modelNorm} | Rate={sampleRate} Hz | Iters={iters} | Seed={seedMode} | DSP=v{dspVersion} ({NativeDsp.ActiveSimdProfile})");

        int totalRequested = programs.Length * regs.Length * durs.Length;
        int skipped = 0;
        int newlyComputed = 0;
        bool stoppedByTimeLimit = false;

        var build = SidTables.BuildTablesAndInstruments(new List<List<int>>(), modelNorm, 1);
        var sectionFilter = new NativeFilterSpec(); // disabled

        var meta = new GmBankMetadata(
            Sf2FileName: Path.GetFileName(sf2Path),
            Sf2SizeBytes: sf2Size,
            Sf2Sha256First1MbPlusSize: sf2Sha1Mb,
            SampleRate: sampleRate,
            Model: modelNorm,
            Iterations: iters,
            SeedMode: seedMode,
            NativeDspVersion: dspVersion,
            ToolVersion: toolVersion,
            UtcTimestamp: DateTime.UtcNow.ToString("O"));

        // Ensure JSON exists with metadata even if all cells were skipped or 0 run
        GmBankFile BuildSnapshot() => new(
            meta with { UtcTimestamp = DateTime.UtcNow.ToString("O") },
            cellMap.Values
                .OrderBy(c => c.Program)
                .ThenBy(c => RegisterSpecs[c.Reg].Order)
                .ThenBy(c => DurationSpecs[c.Dur].Order)
                .ToList());

        foreach (int prog in programs)
        {
            if (stoppedByTimeLimit)
                break;

            string progName = GmProgramNames.GetName(prog);
            int seedInstId = seedMode == "mapped"
                ? Math.Clamp(SidTables.MapProgsAndRoleToInst(new HashSet<int> { prog }, 0), 1, GmPrograms.BaseInstCount)
                : bestStaticMap![prog].InstId;
            var seedIns = build.Instruments[seedInstId - 1];
            var (seedGenome, _, _, _) = InstrumentGenomes.FromInstrument(seedIns, build.Tables, 1);

            foreach (string reg in regs)
            {
                if (stoppedByTimeLimit)
                    break;

                var (regOrder, pitches) = RegisterSpecs[reg];
                foreach (string dur in durs)
                {
                    var key = (prog, reg, dur);
                    if (resume && cellMap.ContainsKey(key))
                    {
                        skipped++;
                        continue;
                    }

                    if (limitMinutes > 0.0 && swTotal.Elapsed.TotalMinutes >= limitMinutes)
                    {
                        Console.WriteLine($"[gm-bank] Time limit reached ({swTotal.Elapsed.TotalMinutes:F2}m >= {limitMinutes:F2}m). Stopping cleanly.");
                        stoppedByTimeLimit = true;
                        break;
                    }

                    var (durOrder, gateSec) = DurationSpecs[dur];
                    float totalSec = gateSec + 0.25f;

                    var samples = new NativeNoteSample[pitches.Length];
                    var refs = new float[pitches.Length][];
                    int[] progsArr = [prog];
                    for (int k = 0; k < pitches.Length; k++)
                    {
                        samples[k] = new NativeNoteSample
                        {
                            MidiPitch = pitches[k],
                            GateSec = gateSec,
                            VelocityDyn = VelocityDyn,
                        };
                        refs[k] = Sf2Probe.Render(sf2Path, progsArr, pitches[k], gateSec, totalSec, sampleRate, isPerc: false);
                    }

                    ulong taskSeed = (ulong)(1364 + prog * 100 + regOrder * 10 + durOrder);
                    var swCell = Stopwatch.StartNew();
                    var (bestGenome, initLoss, bestLoss) = Optimizer.OptimizeInstrument(
                        refs, samples, seedGenome, sectionFilter,
                        (uint)iters, taskSeed, sampleRate, is6581,
                        multispeed: 1, voicesMode: 1, brightness: 0f);
                    swCell.Stop();

                    var cell = new GmBankCell(
                        Program: prog,
                        ProgramName: progName,
                        Reg: reg,
                        Dur: dur,
                        Pitches: pitches,
                        SeedInstrumentId: seedInstId,
                        InitLoss: initLoss,
                        BestLoss: bestLoss,
                        Seconds: Math.Round(swCell.Elapsed.TotalSeconds, 4),
                        Genome: GenomeCodec.ToDto(bestGenome));

                    cellMap[key] = cell;
                    newlyComputed++;

                    Json.WriteFileAtomic(jsonPath, BuildSnapshot());

                    double impr = initLoss > 0f ? (initLoss - bestLoss) / initLoss * 100.0 : 0.0;
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "  [{0}/{1}] prog={2,3} ({3,-20}) {4,-4} {5,-5} seed=#{6,2} init={7:F4} best={8:F4} ({9:+0.0;-0.0;0.0}%) {10:F2}s",
                        skipped + newlyComputed, totalRequested, prog, Truncate(progName, 20), reg, dur,
                        seedInstId, initLoss, bestLoss, -impr, swCell.Elapsed.TotalSeconds));
                }
            }
        }

        if (!File.Exists(jsonPath))
        {
            Json.WriteFileAtomic(jsonPath, BuildSnapshot());
        }

        swTotal.Stop();
        var finalSnap = BuildSnapshot();
        WriteSummaryMd(summaryPath, jsonPath, finalSnap, totalRequested, skipped, newlyComputed, stoppedByTimeLimit, swTotal.Elapsed);

        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "[gm-bank] Done in {0:F2}s: newly_computed={1}, skipped={2}, total_in_bank={3} -> {4}",
            swTotal.Elapsed.TotalSeconds, newlyComputed, skipped, finalSnap.Cells.Count, jsonPath));
        return 0;
    }

    public sealed record GmBankMetadata(
        string Sf2FileName,
        long Sf2SizeBytes,
        string Sf2Sha256First1MbPlusSize,
        uint SampleRate,
        string Model,
        int Iterations,
        string SeedMode,
        uint NativeDspVersion,
        string ToolVersion,
        string UtcTimestamp);

    public sealed record GmBankCell(
        int Program,
        string ProgramName,
        string Reg,
        string Dur,
        int[] Pitches,
        int SeedInstrumentId,
        float InitLoss,
        float BestLoss,
        double Seconds,
        GenomeDto Genome);

    public sealed record GmBankFile(
        GmBankMetadata Metadata,
        List<GmBankCell> Cells);

    private static void WriteSummaryMd(
        string summaryPath,
        string jsonPath,
        GmBankFile bank,
        int totalRequested,
        int skipped,
        int newlyComputed,
        bool stoppedByTimeLimit,
        TimeSpan elapsed)
    {
        var sb = new StringBuilder();
        var cells = bank.Cells;
        sb.AppendLine("# Midi2Sid – GM-Bank Zusammenfassung (`gm-bank`)");
        sb.AppendLine();
        sb.AppendLine($"- **Ausgabe-JSON:** `{Path.GetFileName(jsonPath)}`");
        sb.AppendLine($"- **SoundFont:** `{bank.Metadata.Sf2FileName}` ({bank.Metadata.Sf2SizeBytes} Bytes, SHA-256(1MB+Size) = `{bank.Metadata.Sf2Sha256First1MbPlusSize}`)");
        sb.AppendLine($"- **Modell / Rate / Budget / Seed:** MOS {bank.Metadata.Model} | {bank.Metadata.SampleRate} Hz | {bank.Metadata.Iterations} iters | `{bank.Metadata.SeedMode}`");
        sb.AppendLine($"- **Native DSP / Tool:** v{bank.Metadata.NativeDspVersion} | {bank.Metadata.ToolVersion}");
        sb.AppendLine($"- **Zellen:** {cells.Count} in Bank (dieser Lauf: {newlyComputed} neu berechnet, {skipped} per `--resume` übersprungen, {totalRequested} angefordert{(stoppedByTimeLimit ? ", durch `--limit-minutes` gestoppt" : "")})");
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "- **Laufzeit dieses Laufs:** {0:F2}s", elapsed.TotalSeconds));

        if (cells.Count > 0)
        {
            double meanInit = cells.Average(c => (double)c.InitLoss);
            double meanBest = cells.Average(c => (double)c.BestLoss);
            double meanAbsGain = meanInit - meanBest;
            double meanRelPct = cells.Where(c => c.InitLoss > 0f).Select(c => (c.InitLoss - c.BestLoss) / c.InitLoss * 100.0).DefaultIfEmpty(0.0).Average();
            double meanSec = cells.Average(c => c.Seconds);
            double totalCellSec = cells.Sum(c => c.Seconds);

            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- **Mittlere Verbesserung (`init -> best`):** {0:F4} -> {1:F4} (Δ = {2:F4}, mittlere rel. Reduktion = {3:F2}%)",
                meanInit, meanBest, meanAbsGain, meanRelPct));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- **Zeit pro Zelle (Mittel über Bank):** {0:F2}s (Summe Zellenzeit: {1:F2}s)",
                meanSec, totalCellSec));
            sb.AppendLine();
            sb.AppendLine("## Die 20 schlechtesten Zellen (höchster `best_loss`)");
            sb.AppendLine();
            sb.AppendLine("| Rang | Prog | GM Name | Reg | Dur | Seed-Inst | Init Loss | Best Loss | Verbess. | Zeit (s) |");
            sb.AppendLine("|---:|---:|---|---|---|---:|---:|---:|---:|---:|");
            int rank = 1;
            foreach (var c in cells.OrderByDescending(x => x.BestLoss).Take(20))
            {
                double impr = c.InitLoss > 0f ? (c.InitLoss - c.BestLoss) / c.InitLoss * 100.0 : 0.0;
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "| {0} | {1} | {2} | {3} | {4} | {5} | {6:F4} | {7:F4} | {8:F1}% | {9:F2} |",
                    rank++, c.Program, c.ProgramName, c.Reg, c.Dur, c.SeedInstrumentId,
                    c.InitLoss, c.BestLoss, impr, c.Seconds));
            }
        }

        File.WriteAllText(summaryPath, sb.ToString());
    }

    private static int[] ParsePrograms(string raw)
    {
        if (string.Equals(raw.Trim(), "all", StringComparison.OrdinalIgnoreCase))
            return Enumerable.Range(0, 128).ToArray();

        var list = new List<int>();
        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) || p < 0 || p > 127)
                throw new ArgumentException($"Invalid GM program '{part}' in --programs (expected 0..127 or 'all').");
            if (!list.Contains(p))
                list.Add(p);
        }
        if (list.Count == 0)
            throw new ArgumentException("--programs must contain at least one program or 'all'.");
        return [.. list];
    }

    private static string[] ParseEnumList(string raw, IEnumerable<string> allowed, string optName)
    {
        var allowedSet = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string norm = part.ToLowerInvariant();
            if (!allowedSet.Contains(norm))
                throw new ArgumentException($"Invalid value '{part}' in --{optName}. Allowed: {string.Join(", ", allowedSet)}");
            if (!list.Contains(norm))
                list.Add(norm);
        }
        if (list.Count == 0)
            throw new ArgumentException($"--{optName} must not be empty.");
        return [.. list];
    }

    private static string GetToolVersionString()
    {
        var asm = typeof(GmBankCommand).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
            return $"Midi2Sid.Tools/{info}";
        var ver = asm.GetName().Version?.ToString() ?? "1.0.0";
        return $"Midi2Sid.Tools/{ver}";
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + ".";

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(invalid.Contains(c) || c == ' ' ? '_' : c);
        return sb.ToString();
    }
}
