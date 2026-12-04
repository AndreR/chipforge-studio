using System.Diagnostics;
using System.Globalization;
using System.Text;
using ChipForge.Core;
using ChipForge.Tools.Common;

namespace ChipForge.Tools.Commands;

/// <summary>
/// Benchmarks the native single-instrument optimizer across iteration budgets and seed modes,
/// verifies bit-identical determinism across repeated runs, and emits CSV/JSON/Markdown + A/B WAVs.
/// </summary>
public static class BenchInstrCommand
{
    public const string DefaultSf2 = @"C:\C64\SoundFonts\FluidR3_GM.sf2";
    public const string DefaultCoverageCsv = @"C:\Users\Andre\.gemini\antigravity\brain\93520723-7ccb-40c8-8092-d019e77f2752\scratch\audit_fluidr3_full\coverage_matrix.csv";
    private static readonly int[] ProbePitches = [48, 60, 72];
    private const float GateSec = 0.70f;
    private const float TotalSec = GateSec + 0.25f;
    private const float VelocityDyn = 0.8f;

    public static int Run(string[] args)
    {
        var swTotal = Stopwatch.StartNew();
        var ap = ArgParser.Parse(args);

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

        uint? explicitRate = ap.GetString("rate") is not null
            ? (uint)Math.Max(8000, ap.GetInt("rate", 22050))
            : null;
        uint sampleRate = explicitRate ?? 22050;
        string modelArg = ap.GetString("model", "8580")!;
        bool is6581 = string.Equals(modelArg, "6581", StringComparison.OrdinalIgnoreCase);
        string modelNorm = is6581 ? "6581" : "8580";

        int[] programs = ParseIntList(ap.GetString("programs", "0,19,24,40,52,56,68,73")!, 0, 127, "programs");
        string? effortArg = ap.GetString("effort");
        if (!string.IsNullOrWhiteSpace(effortArg))
        {
            return RunWithEfforts(ap, outDir, sf2Path, explicitRate, is6581, modelNorm, programs, effortArg);
        }

        int[] itersList = ParseIntList(ap.GetString("iters", "140,400,1200")!, 1, 1_000_000, "iters");
        int workers = Math.Max(1, ap.GetInt("workers", 1));
        string seedModeArg = (ap.GetString("seed-mode", "both")!).ToLowerInvariant();
        string[] seedModes = seedModeArg switch
        {
            "mapped" => ["mapped"],
            "best" => ["best"],
            "both" => ["mapped", "best"],
            _ => throw new ArgumentException($"Invalid --seed-mode '{seedModeArg}'. Expected mapped|best|both."),
        };

        string coveragePath = ap.GetString("coverage", DefaultCoverageCsv)!;
        Dictionary<int, (int InstId, float Loss)>? bestStaticMap = null;
        if (seedModes.Contains("best"))
        {
            bestStaticMap = CoverageMatrix.LoadBestStaticPerProgram(coveragePath, GmPrograms.BaseInstCount);
        }

        Directory.CreateDirectory(outDir);

        Console.WriteLine($"[bench-instr] Out={outDir}");
        Console.WriteLine($"[bench-instr] SF2={sf2Path} | Model={modelNorm} | Rate={sampleRate} Hz | Workers={workers} | DSP=v{NativeDsp.chipforge_dsp_version()} | SIMD={NativeDsp.ActiveSimdProfile}");
        Console.WriteLine($"[bench-instr] Programs=[{string.Join(",", programs)}] | Iters=[{string.Join(",", itersList)}] | SeedMode={seedModeArg}");

        var build = SidTables.BuildTablesAndInstruments(new List<List<int>>(), modelNorm, 1);
        var samples = ProbePitches.Select(p => new NativeNoteSample
        {
            MidiPitch = p,
            GateSec = GateSec,
            VelocityDyn = VelocityDyn,
        }).ToArray();

        var sectionFilter = new NativeFilterSpec(); // disabled (all zeros)
        var recordsByOrder = new List<(int ProgIdx, int SeedIdx, int IterIdx, BenchRecord Record)>();
        var sf2RefsByProg = new Dictionary<int, float[][]>();
        var bestGenomeByKey = new Dictionary<(int Prog, string SeedMode, int Iters), (NativeSidGenome Genome, float BestLoss)>();

        // Pre-render SF2 probes and build immutable work items on the main thread
        var workItems = new List<(int ProgIdx, int SeedIdx, int IterIdx, int Prog, string ProgName, string SeedMode, int SeedInstId, string SeedInstName, NativeSidGenome SeedGenome, int Iters, ulong TaskSeed, float[][] Refs)>();
        for (int pIdx = 0; pIdx < programs.Length; pIdx++)
        {
            int prog = programs[pIdx];
            string progName = GmProgramNames.GetName(prog);
            var refs = new float[ProbePitches.Length][];
            int[] progsArr = [prog];
            for (int k = 0; k < ProbePitches.Length; k++)
            {
                refs[k] = Sf2Probe.Render(sf2Path, progsArr, ProbePitches[k], GateSec, TotalSec, sampleRate, isPerc: false);
            }
            sf2RefsByProg[prog] = refs;

            ulong taskSeed = (ulong)(1364 + prog);

            for (int sIdx = 0; sIdx < seedModes.Length; sIdx++)
            {
                string sm = seedModes[sIdx];
                int seedInstId = sm == "mapped"
                    ? Math.Clamp(SidTables.MapProgsAndRoleToInst(new HashSet<int> { prog }, 0), 1, GmPrograms.BaseInstCount)
                    : bestStaticMap![prog].InstId;
                var ins = build.Instruments[seedInstId - 1];
                var (seedGenome, _, _, _) = InstrumentGenomes.FromInstrument(ins, build.Tables, 1);

                for (int iIdx = 0; iIdx < itersList.Length; iIdx++)
                {
                    workItems.Add((pIdx, sIdx, iIdx, prog, progName, sm, seedInstId, ins.Name, seedGenome, itersList[iIdx], taskSeed, refs));
                }
            }
        }

        int totalConfigs = workItems.Count;
        int doneConfigs = 0;
        var sync = new object();

        Parallel.ForEach(
            workItems,
            new ParallelOptions { MaxDegreeOfParallelism = workers },
            item =>
            {
                var sw1 = Stopwatch.StartNew();
                var (g1, init1, best1) = Optimizer.OptimizeInstrument(
                    item.Refs, samples, item.SeedGenome, sectionFilter,
                    (uint)item.Iters, item.TaskSeed, sampleRate, is6581,
                    multispeed: 1, voicesMode: 1, brightness: 0f);
                sw1.Stop();

                var sw2 = Stopwatch.StartNew();
                var (g2, init2, best2) = Optimizer.OptimizeInstrument(
                    item.Refs, samples, item.SeedGenome, sectionFilter,
                    (uint)item.Iters, item.TaskSeed, sampleRate, is6581,
                    multispeed: 1, voicesMode: 1, brightness: 0f);
                sw2.Stop();

                var dto1 = GenomeCodec.ToDto(g1);
                string hex2 = GenomeCodec.ToHex(g2);
                bool bitIdentical = string.Equals(dto1.Hex, hex2, StringComparison.Ordinal)
                    && BitConverter.SingleToInt32Bits(init1) == BitConverter.SingleToInt32Bits(init2)
                    && BitConverter.SingleToInt32Bits(best1) == BitConverter.SingleToInt32Bits(best2);

                double imprPct = init1 > 0f ? (init1 - best1) / init1 * 100.0 : 0.0;

                var rec = new BenchRecord(
                    item.Prog, item.ProgName, item.Iters, item.SeedMode, item.SeedInstId, item.SeedInstName,
                    item.TaskSeed, init1, best1, imprPct,
                    sw1.Elapsed.TotalSeconds, sw2.Elapsed.TotalSeconds,
                    bitIdentical, dto1);

                lock (sync)
                {
                    recordsByOrder.Add((item.ProgIdx, item.SeedIdx, item.IterIdx, rec));
                    bestGenomeByKey[(item.Prog, item.SeedMode, item.Iters)] = (g1, best1);
                    doneConfigs++;
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "  [{0,2}/{1}] prog={2,3} ({3,-22}) iters={4,4} seed={5,-6} (#{6,2}) init={7:F4} best={8:F4} ({9:+0.0;-0.0;0.0}%) t={10:F2}s/{11:F2}s det={12}",
                        doneConfigs, totalConfigs, item.Prog, Truncate(item.ProgName, 22), item.Iters, item.SeedMode, item.SeedInstId,
                        init1, best1, -imprPct, sw1.Elapsed.TotalSeconds, sw2.Elapsed.TotalSeconds,
                        bitIdentical ? "OK" : "DIFF"));
                }
            });

        var records = recordsByOrder
            .OrderBy(x => x.ProgIdx)
            .ThenBy(x => x.SeedIdx)
            .ThenBy(x => x.IterIdx)
            .Select(x => x.Record)
            .ToList();

        swTotal.Stop();

        // Write CSV
        WriteBenchCsv(Path.Combine(outDir, "bench_instr.csv"), records);

        // Write JSON
        bool allBitIdentical = records.All(r => r.BitIdentical);
        Json.WriteFile(Path.Combine(outDir, "bench_instr.json"), new
        {
            utc_timestamp = DateTime.UtcNow.ToString("O"),
            sf2 = sf2Path,
            model = modelNorm,
            sample_rate = sampleRate,
            workers,
            native_dsp_version = NativeDsp.chipforge_dsp_version(),
            simd_profile = NativeDsp.ActiveSimdProfile,
            pitches = ProbePitches,
            gate_sec = GateSec,
            total_sec = TotalSec,
            velocity_dyn = VelocityDyn,
            programs,
            iters = itersList,
            seed_mode = seedModeArg,
            total_seconds = Math.Round(swTotal.Elapsed.TotalSeconds, 3),
            all_bit_identical = allBitIdentical,
            records,
        });

        // Write A/B WAVs for 3 programs at max budget
        int maxIter = itersList.Max();
        var wavProgs = SelectWavPrograms(programs, 3);
        string wavDir = Path.Combine(outDir, "wav");
        var wavFilesWritten = new List<string>();
        int pitch60Idx = Array.IndexOf(ProbePitches, 60);
        foreach (int prog in wavProgs)
        {
            string stem = $"prog_{prog:D3}_{SanitizeFileName(GmProgramNames.GetName(prog))}";
            float[] sf2Wav = pitch60Idx >= 0
                ? sf2RefsByProg[prog][pitch60Idx]
                : Sf2Probe.Render(sf2Path, [prog], 60, GateSec, TotalSec, sampleRate, isPerc: false);

            string refPath = Path.Combine(wavDir, $"{stem}_sf2_ref_p60.wav");
            Wav.Write16(refPath, sf2Wav, (int)sampleRate);
            wavFilesWritten.Add(Path.GetFileName(refPath));

            string bestSm = seedModes[0];
            var bestEntry = bestGenomeByKey[(prog, bestSm, maxIter)];
            foreach (string sm in seedModes.Skip(1))
            {
                var cand = bestGenomeByKey[(prog, sm, maxIter)];
                if (cand.BestLoss < bestEntry.BestLoss)
                {
                    bestEntry = cand;
                    bestSm = sm;
                }
            }

            float[] sidWav = Synth.Render(bestEntry.Genome, sectionFilter, 60, GateSec, VelocityDyn, sampleRate, is6581, 1, 1, true);
            string sidPath = Path.Combine(wavDir, $"{stem}_sid_{bestSm}_iter{maxIter}_p60.wav");
            Wav.Write16(sidPath, sidWav, (int)sampleRate);
            wavFilesWritten.Add(Path.GetFileName(sidPath));
        }

        // Write German Markdown report
        WriteBenchReportMd(
            Path.Combine(outDir, "bench_instr_report.md"),
            sf2Path, modelNorm, sampleRate, workers, programs, itersList, seedModes,
            swTotal.Elapsed, records, wavFilesWritten);

        Console.WriteLine($"[bench-instr] Completed in {swTotal.Elapsed.TotalSeconds:F2}s (all_bit_identical={allBitIdentical}) -> {outDir}");
        return 0;
    }

    private sealed record BenchRecord(
        int Program,
        string ProgramName,
        int Iters,
        string SeedMode,
        int SeedInstId,
        string SeedInstName,
        ulong TaskSeed,
        float InitLoss,
        float BestLoss,
        double ImprovementPct,
        double Run1Sec,
        double Run2Sec,
        bool BitIdentical,
        GenomeDto Genome);

    private static void WriteBenchCsv(string path, List<BenchRecord> records)
    {
        string[] headers =
        [
            "program", "program_name", "iters", "seed_mode", "seed_inst_id", "seed_inst_name",
            "task_seed", "init_loss", "best_loss", "improvement_pct", "run1_sec", "run2_sec",
            "bit_identical", "ad", "sr", "gatetimer", "firstwave", "wt_len", "wt_loop", "wt_rows",
            "pt_init", "pt_att_ticks", "pt_att_delta", "pt_lfo_ticks", "pt_lfo_speed",
            "has_vib", "vibdelay", "vib_cmp", "vib_shift", "genome_hex"
        ];
        var rows = records.Select(r => (IReadOnlyList<object?>)
        [
            r.Program, r.ProgramName, r.Iters, r.SeedMode, r.SeedInstId, r.SeedInstName,
            r.TaskSeed, Math.Round(r.InitLoss, 6), Math.Round(r.BestLoss, 6), Math.Round(r.ImprovementPct, 3),
            Math.Round(r.Run1Sec, 4), Math.Round(r.Run2Sec, 4), r.BitIdentical,
            r.Genome.Ad, r.Genome.Sr, r.Genome.GateTimer, r.Genome.FirstWave, r.Genome.WtLen, r.Genome.WtLoop,
            GenomeCodec.FormatWtRowsCompact(r.Genome),
            r.Genome.PtInit, r.Genome.PtAttTicks, r.Genome.PtAttDelta, r.Genome.PtLfoTicks, r.Genome.PtLfoSpeed,
            r.Genome.HasVib, r.Genome.VibDelay, r.Genome.VibCmp, r.Genome.VibShift, r.Genome.Hex
        ]);
        Csv.Write(path, headers, rows);
    }

    private static void WriteBenchReportMd(
        string path,
        string sf2Path,
        string modelNorm,
        uint sampleRate,
        int workers,
        int[] programs,
        int[] itersList,
        string[] seedModes,
        TimeSpan totalElapsed,
        List<BenchRecord> records,
        List<string> wavFiles)
    {
        var sb = new StringBuilder();
        int detOk = records.Count(r => r.BitIdentical);

        sb.AppendLine("# Midi2Sid – Benchmark: Iterationsbudget & Seed-Strategie (`bench-instr`)");
        sb.AppendLine();
        sb.AppendLine("## Lauf-Metadaten & Determinismus");
        sb.AppendLine();
        sb.AppendLine($"- **Zeitstempel (UTC):** {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z");
        sb.AppendLine($"- **SoundFont:** `{sf2Path}`");
        sb.AppendLine($"- **SID-Modell:** MOS {modelNorm} (1 Voice, Multispeed 1, Filter deaktiviert)");
        sb.AppendLine($"- **Sample-Rate:** {sampleRate} Hz | **Workers:** {workers} | **Pitches:** [{string.Join(", ", ProbePitches)}] | **Gate:** {GateSec.ToString("F2", CultureInfo.InvariantCulture)}s (Total {TotalSec.ToString("F2", CultureInfo.InvariantCulture)}s, Dyn {VelocityDyn.ToString("F1", CultureInfo.InvariantCulture)})");
        sb.AppendLine($"- **Native DSP:** v{NativeDsp.chipforge_dsp_version()} (`{NativeDsp.ActiveSimdProfile}`)");
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "- **Gesamtlaufzeit (inkl. Doppel-Lauf):** {0:F2}s", totalElapsed.TotalSeconds));
        sb.AppendLine($"- **Determinismus (je 2 Läufe mit identischem `task_seed`):** **{detOk}/{records.Count} Konfigurationen bit-identisch** (Struct-Bytes + `init_loss` + `best_loss`)");
        sb.AppendLine();

        // Main table
        sb.AppendLine("## 1. Ergebnisse (Programm × Budget × Seed-Modus)");
        sb.AppendLine();
        sb.AppendLine("| Prog | GM Name | Iters | Seed-Modus | Seed-Inst | Init Loss | Best Loss | Verbess. | Run1 (s) | Run2 (s) | Bit-Id. |");
        sb.AppendLine("|---:|---|---:|---|---|---:|---:|---:|---:|---:|:---:|");
        foreach (var r in records)
        {
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "| {0} | {1} | {2} | {3} | [{4}] {5} | {6:F4} | {7:F4} | {8:F1}% | {9:F2} | {10:F2} | {11} |",
                r.Program, r.ProgramName, r.Iters, r.SeedMode, r.SeedInstId, r.SeedInstName,
                r.InitLoss, r.BestLoss, r.ImprovementPct, r.Run1Sec, r.Run2Sec, r.BitIdentical ? "ja" : "NEIN"));
        }
        sb.AppendLine();

        // Budget progression
        var sortedIters = itersList.OrderBy(x => x).ToArray();
        if (sortedIters.Length >= 2)
        {
            sb.AppendLine("## 2. Effekt des Iterationsbudgets (Best-Loss-Reduktion über Budgets)");
            sb.AppendLine();
            var stepHeaders = new List<string>();
            for (int i = 0; i + 1 < sortedIters.Length; i++)
                stepHeaders.Add($"{sortedIters[i]} -> {sortedIters[i + 1]}");
            if (sortedIters.Length > 2)
                stepHeaders.Add($"{sortedIters[0]} -> {sortedIters[^1]}");

            sb.Append("| Prog | GM Name | Seed-Modus | ");
            sb.Append(string.Join(" | ", sortedIters.Select(b => $"Loss@{b}")));
            sb.Append(" | ");
            sb.Append(string.Join(" | ", stepHeaders));
            sb.AppendLine(" |");

            sb.Append("|---:|---|---|");
            foreach (var _ in sortedIters) sb.Append("---:|");
            foreach (var _ in stepHeaders) sb.Append("---:|");
            sb.AppendLine();

            var lookup = records.ToDictionary(r => (r.Program, r.SeedMode, r.Iters));
            var stepPctAccum = stepHeaders.Select(_ => new List<double>()).ToArray();

            foreach (int prog in programs)
            {
                foreach (string sm in seedModes)
                {
                    var losses = sortedIters.Select(b => lookup[(prog, sm, b)].BestLoss).ToArray();
                    var pcts = new List<double>();
                    for (int i = 0; i + 1 < sortedIters.Length; i++)
                        pcts.Add(losses[i] > 0f ? (losses[i] - losses[i + 1]) / losses[i] * 100.0 : 0.0);
                    if (sortedIters.Length > 2)
                        pcts.Add(losses[0] > 0f ? (losses[0] - losses[^1]) / losses[0] * 100.0 : 0.0);

                    for (int s = 0; s < pcts.Count; s++)
                        stepPctAccum[s].Add(pcts[s]);

                    sb.Append($"| {prog} | {GmProgramNames.GetName(prog)} | {sm} | ");
                    sb.Append(string.Join(" | ", losses.Select(l => l.ToString("F4", CultureInfo.InvariantCulture))));
                    sb.Append(" | ");
                    sb.Append(string.Join(" | ", pcts.Select(p => p.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + "%")));
                    sb.AppendLine(" |");
                }
            }

            sb.AppendLine();
            sb.AppendLine("**Mittlere Best-Loss-Reduktion über alle Programme/Seeds:** " +
                string.Join(" | ", stepHeaders.Select((h, idx) =>
                    string.Format(CultureInfo.InvariantCulture, "`{0}`: Mittel {1:F2}% (Median {2:F2}%)",
                        h, stepPctAccum[idx].Average(), Median(stepPctAccum[idx])))));
            sb.AppendLine();
        }

        // Seed mode comparison
        if (seedModes.Length == 2)
        {
            sb.AppendLine("## 3. Vergleich der Seed-Modi (`mapped` vs. `best` aus Coverage-Matrix)");
            sb.AppendLine();
            sb.AppendLine("| Iters | Ø Init `mapped` | Ø Init `best` | Ø Best `mapped` | Ø Best `best` | `best` besser (Init) | `best` besser (Best) | Ø Zeit/Lauf (s) |");
            sb.AppendLine("|---:|---:|---:|---:|---:|---:|---:|---:|");

            var lookup = records.ToDictionary(r => (r.Program, r.SeedMode, r.Iters));
            foreach (int b in sortedIters)
            {
                var mRecs = programs.Select(p => lookup[(p, "mapped", b)]).ToList();
                var bRecs = programs.Select(p => lookup[(p, "best", b)]).ToList();
                int initWins = programs.Count(p => lookup[(p, "best", b)].InitLoss < lookup[(p, "mapped", b)].InitLoss);
                int bestWins = programs.Count(p => lookup[(p, "best", b)].BestLoss < lookup[(p, "mapped", b)].BestLoss);
                double avgTime = mRecs.Concat(bRecs).Average(r => r.Run1Sec);

                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "| {0} | {1:F4} | {2:F4} | {3:F4} | {4:F4} | {5}/{6} | {7}/{6} | {8:F2} |",
                    b,
                    mRecs.Average(r => r.InitLoss),
                    bRecs.Average(r => r.InitLoss),
                    mRecs.Average(r => r.BestLoss),
                    bRecs.Average(r => r.BestLoss),
                    initWins, programs.Length, bestWins, avgTime));
            }
            sb.AppendLine();

            double meanMapped = records.Where(r => r.SeedMode == "mapped").Average(r => r.BestLoss);
            double meanBest = records.Where(r => r.SeedMode == "best").Average(r => r.BestLoss);
            string winner = meanBest < meanMapped ? "`best` (Coverage-Matrix)" : "`mapped` (`MapProgsAndRoleToInst`)";
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "**Fazit Seed-Modus:** Im Gesamtmittel über alle Budgets ist {0} besser (Ø Best-Loss `best` = {1:F4} vs. `mapped` = {2:F4}).",
                winner, meanBest, meanMapped));
            sb.AppendLine();
        }

        sb.AppendLine("## 4. A/B-Hörproben (`wav/`)");
        sb.AppendLine();
        foreach (string wf in wavFiles)
            sb.AppendLine($"- `wav/{wf}`");

        File.WriteAllText(path, sb.ToString());
    }

    private static double Median(List<double> values)
    {
        if (values.Count == 0) return 0.0;
        var sorted = values.OrderBy(x => x).ToList();
        int mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : 0.5 * (sorted[mid - 1] + sorted[mid]);
    }

    private static int[] SelectWavPrograms(int[] programs, int count)
    {
        if (programs.Length <= count)
            return programs;
        if (count == 3 && programs.Length >= 6)
            return [programs[0], programs[2], programs[5]];
        var res = new List<int>(count);
        for (int i = 0; i < count; i++)
        {
            int idx = (int)Math.Round(i * (programs.Length - 1.0) / (count - 1.0));
            if (!res.Contains(programs[idx]))
                res.Add(programs[idx]);
        }
        return [.. res];
    }

    private static int[] ParseIntList(string raw, int min, int max, string optName)
    {
        var list = new List<int>();
        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int val) || val < min || val > max)
                throw new ArgumentException($"Invalid integer '{part}' in --{optName} (expected [{min}..{max}]).");
            list.Add(val);
        }
        if (list.Count == 0)
            throw new ArgumentException($"--{optName} must contain at least one value.");
        return [.. list];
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

    private sealed record EffortBenchRecord(
        int Program,
        string ProgramName,
        string Effort,
        int Iters,
        uint SampleRate,
        string SeedMode,
        int SeedInstId,
        string SeedInstName,
        ulong TaskSeed,
        float InitLoss,
        float BestLoss,
        double ImprovementPct,
        double Run1Sec,
        double Run2Sec,
        bool BitIdentical,
        GenomeDto Genome);

    private static int RunWithEfforts(
        ArgParser ap,
        string outDir,
        string sf2Path,
        uint? explicitRate,
        bool is6581,
        string modelNorm,
        int[] programs,
        string effortArg)
    {
        var swTotal = Stopwatch.StartNew();
        int workers = Math.Max(1, ap.GetInt("workers", 1));
        string seedModeArg = (ap.GetString("seed-mode", "both")!).ToLowerInvariant();
        string[] seedModes = seedModeArg switch
        {
            "mapped" => ["mapped"],
            "best" => ["best"],
            "both" => ["mapped", "best"],
            _ => throw new ArgumentException($"Invalid --seed-mode '{seedModeArg}'. Expected mapped|best|both."),
        };

        var efforts = effortArg
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(SearchOptionsPresets.Parse)
            .ToArray();
        if (efforts.Length == 0)
            throw new ArgumentException("--effort must specify at least one preset (fast|normal|thorough|exhaustive).");

        string coveragePath = ap.GetString("coverage", DefaultCoverageCsv)!;
        Dictionary<int, (int InstId, float Loss)>? bestStaticMap = null;
        if (seedModes.Contains("best"))
            bestStaticMap = CoverageMatrix.LoadBestStaticPerProgram(coveragePath, GmPrograms.BaseInstCount);

        Directory.CreateDirectory(outDir);

        Console.WriteLine($"[bench-instr] Effort mode Out={outDir}");
        Console.WriteLine($"[bench-instr] SF2={sf2Path} | Model={modelNorm} | Rate={(explicitRate.HasValue ? explicitRate.Value + " Hz" : "preset")} | Workers={workers} | DSP=v{NativeDsp.chipforge_dsp_version()} | SIMD={NativeDsp.ActiveSimdProfile}");
        Console.WriteLine($"[bench-instr] Programs=[{string.Join(",", programs)}] | Efforts=[{string.Join(",", efforts.Select(e => e.ToString().ToLowerInvariant()))}] | SeedMode={seedModeArg}");

        var build = SidTables.BuildTablesAndInstruments(new List<List<int>>(), modelNorm, 1);
        var samples = ProbePitches.Select(p => new NativeNoteSample
        {
            MidiPitch = p,
            GateSec = GateSec,
            VelocityDyn = VelocityDyn,
        }).ToArray();

        var sectionFilter = new NativeFilterSpec();
        var sf2RefsCache = new Dictionary<(int Prog, uint Rate), float[][]>();
        foreach (int prog in programs)
        {
            foreach (var ef in efforts)
            {
                uint rate = explicitRate ?? SearchOptionsPresets.Get(ef).SampleRateHint;
                if (!sf2RefsCache.ContainsKey((prog, rate)))
                {
                    var refs = new float[ProbePitches.Length][];
                    int[] progsArr = [prog];
                    for (int k = 0; k < ProbePitches.Length; k++)
                        refs[k] = Sf2Probe.Render(sf2Path, progsArr, ProbePitches[k], GateSec, TotalSec, rate, isPerc: false);
                    sf2RefsCache[(prog, rate)] = refs;
                }
            }
        }

        var workItems = new List<(int ProgIdx, int SeedIdx, int EffortIdx, int Prog, string ProgName, string SeedMode, int SeedInstId, string SeedInstName, NativeSidGenome SeedGenome, AutotuneEffort Effort, AutotuneEffortConfig Config, uint Rate, ulong TaskSeed, float[][] Refs)>();
        for (int pIdx = 0; pIdx < programs.Length; pIdx++)
        {
            int prog = programs[pIdx];
            string progName = GmProgramNames.GetName(prog);
            ulong taskSeed = (ulong)(1364 + prog);

            for (int sIdx = 0; sIdx < seedModes.Length; sIdx++)
            {
                string sm = seedModes[sIdx];
                int seedInstId = sm == "mapped"
                    ? Math.Clamp(SidTables.MapProgsAndRoleToInst(new HashSet<int> { prog }, 0), 1, GmPrograms.BaseInstCount)
                    : bestStaticMap![prog].InstId;
                var ins = build.Instruments[seedInstId - 1];
                var (seedGenome, _, _, _) = InstrumentGenomes.FromInstrument(ins, build.Tables, 1);

                for (int eIdx = 0; eIdx < efforts.Length; eIdx++)
                {
                    var ef = efforts[eIdx];
                    var cfg = SearchOptionsPresets.Get(ef);
                    uint rate = explicitRate ?? cfg.SampleRateHint;
                    workItems.Add((pIdx, sIdx, eIdx, prog, progName, sm, seedInstId, ins.Name, seedGenome, ef, cfg, rate, taskSeed, sf2RefsCache[(prog, rate)]));
                }
            }
        }

        var recordsByOrder = new List<(int ProgIdx, int SeedIdx, int EffortIdx, EffortBenchRecord Record)>();
        int totalConfigs = workItems.Count;
        int doneConfigs = 0;
        var sync = new object();

        Parallel.ForEach(
            workItems,
            new ParallelOptions { MaxDegreeOfParallelism = workers },
            item =>
            {
                var opts = item.Config.Options;
                var sw1 = Stopwatch.StartNew();
                var (g1, init1, best1) = Optimizer.OptimizeInstrumentEx(
                    item.Refs, samples, item.SeedGenome, sectionFilter,
                    item.Config.Iterations, item.TaskSeed, item.Rate, is6581,
                    in opts, multispeed: 1, voicesMode: 1, brightness: 0f);
                sw1.Stop();

                var sw2 = Stopwatch.StartNew();
                var (g2, init2, best2) = Optimizer.OptimizeInstrumentEx(
                    item.Refs, samples, item.SeedGenome, sectionFilter,
                    item.Config.Iterations, item.TaskSeed, item.Rate, is6581,
                    in opts, multispeed: 1, voicesMode: 1, brightness: 0f);
                sw2.Stop();

                var dto1 = GenomeCodec.ToDto(g1);
                string hex2 = GenomeCodec.ToHex(g2);
                bool bitIdentical = string.Equals(dto1.Hex, hex2, StringComparison.Ordinal)
                    && BitConverter.SingleToInt32Bits(init1) == BitConverter.SingleToInt32Bits(init2)
                    && BitConverter.SingleToInt32Bits(best1) == BitConverter.SingleToInt32Bits(best2);

                double imprPct = init1 > 0f ? (init1 - best1) / init1 * 100.0 : 0.0;
                string efName = item.Effort.ToString().ToLowerInvariant();
                var rec = new EffortBenchRecord(
                    item.Prog, item.ProgName, efName, (int)item.Config.Iterations, item.Rate,
                    item.SeedMode, item.SeedInstId, item.SeedInstName,
                    item.TaskSeed, init1, best1, imprPct,
                    sw1.Elapsed.TotalSeconds, sw2.Elapsed.TotalSeconds,
                    bitIdentical, dto1);

                lock (sync)
                {
                    recordsByOrder.Add((item.ProgIdx, item.SeedIdx, item.EffortIdx, rec));
                    doneConfigs++;
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "  [{0,2}/{1}] prog={2,3} ({3,-20}) effort={4,-10} rate={5} seed={6,-6} init={7:F4} best={8:F4} ({9:+0.0;-0.0;0.0}%) t={10:F2}s/{11:F2}s det={12}",
                        doneConfigs, totalConfigs, item.Prog, Truncate(item.ProgName, 20), efName, item.Rate, item.SeedMode,
                        init1, best1, -imprPct, sw1.Elapsed.TotalSeconds, sw2.Elapsed.TotalSeconds,
                        bitIdentical ? "OK" : "DIFF"));
                }
            });

        var records = recordsByOrder
            .OrderBy(x => x.ProgIdx)
            .ThenBy(x => x.SeedIdx)
            .ThenBy(x => x.EffortIdx)
            .Select(x => x.Record)
            .ToList();

        swTotal.Stop();

        string[] headers =
        [
            "program", "program_name", "effort", "iters", "sample_rate", "seed_mode", "seed_inst_id", "seed_inst_name",
            "task_seed", "init_loss", "best_loss", "improvement_pct", "run1_sec", "run2_sec",
            "bit_identical", "ad", "sr", "gatetimer", "firstwave", "wt_len", "wt_loop", "wt_rows",
            "pt_init", "pt_att_ticks", "pt_att_delta", "pt_lfo_ticks", "pt_lfo_speed",
            "has_vib", "vibdelay", "vib_cmp", "vib_shift", "genome_hex"
        ];
        var csvRows = records.Select(r => (IReadOnlyList<object?>)
        [
            r.Program, r.ProgramName, r.Effort, r.Iters, r.SampleRate, r.SeedMode, r.SeedInstId, r.SeedInstName,
            r.TaskSeed, Math.Round(r.InitLoss, 6), Math.Round(r.BestLoss, 6), Math.Round(r.ImprovementPct, 3),
            Math.Round(r.Run1Sec, 4), Math.Round(r.Run2Sec, 4), r.BitIdentical,
            r.Genome.Ad, r.Genome.Sr, r.Genome.GateTimer, r.Genome.FirstWave, r.Genome.WtLen, r.Genome.WtLoop,
            GenomeCodec.FormatWtRowsCompact(r.Genome),
            r.Genome.PtInit, r.Genome.PtAttTicks, r.Genome.PtAttDelta, r.Genome.PtLfoTicks, r.Genome.PtLfoSpeed,
            r.Genome.HasVib, r.Genome.VibDelay, r.Genome.VibCmp, r.Genome.VibShift, r.Genome.Hex
        ]);
        Csv.Write(Path.Combine(outDir, "bench_instr.csv"), headers, csvRows);

        bool allBitIdentical = records.All(r => r.BitIdentical);
        Json.WriteFile(Path.Combine(outDir, "bench_instr.json"), new
        {
            utc_timestamp = DateTime.UtcNow.ToString("O"),
            sf2 = sf2Path,
            model = modelNorm,
            workers,
            native_dsp_version = NativeDsp.chipforge_dsp_version(),
            simd_profile = NativeDsp.ActiveSimdProfile,
            programs,
            efforts = efforts.Select(e => e.ToString().ToLowerInvariant()).ToArray(),
            seed_mode = seedModeArg,
            total_seconds = Math.Round(swTotal.Elapsed.TotalSeconds, 3),
            all_bit_identical = allBitIdentical,
            records,
        });

        Console.WriteLine($"[bench-instr] Effort benchmark completed in {swTotal.Elapsed.TotalSeconds:F2}s (all_bit_identical={allBitIdentical}) -> {outDir}");
        return 0;
    }
}
