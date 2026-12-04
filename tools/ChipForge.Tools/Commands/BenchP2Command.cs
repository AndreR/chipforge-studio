using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using ChipForge.Core;
using ChipForge.Tools.Common;

namespace ChipForge.Tools.Commands;

/// <summary>
/// Runs Phase-2 search experiments: Experiment A (Normal + Exotic 16-program benchmark across presets),
/// Ablation study on top of Normal at Thorough's budget, Violin/Oboe multi-start vs population/wildcards,
/// and CPU scaling / wall-time checks.
/// </summary>
public static class BenchP2Command
{
    public static string DefaultSf2 => Environment.GetEnvironmentVariable("CHIPFORGE_DEFAULT_SF2") ?? "";
    public static string DefaultCoverageCsv => BenchInstrCommand.DefaultCoverageCsv;
    private static readonly int[] ProbePitches = [48, 60, 72];
    private static readonly int[] NormalPrograms = [0, 19, 24, 40, 52, 56, 68, 73];
    private static readonly int[] ExoticPrograms = [14, 47, 55, 80, 81, 88, 98, 112];
    private const float GateSec = 0.70f;
    private const float TotalSec = GateSec + 0.25f;
    private const float VelocityDyn = 0.8f;

    public static int Run(string[] args)
    {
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

        string mode = (ap.GetString("mode", "exp-a")!).ToLowerInvariant();
        string modelArg = ap.GetString("model", "8580")!;
        bool is6581 = string.Equals(modelArg, "6581", StringComparison.OrdinalIgnoreCase);
        string modelNorm = is6581 ? "6581" : "8580";
        int workers = Math.Max(1, ap.GetInt("workers", 1));
        string seedMode = (ap.GetString("seed-mode", "best")!).ToLowerInvariant();
        string coveragePath = ap.GetString("coverage", DefaultCoverageCsv)!;

        Directory.CreateDirectory(outDir);

        var build = SidTables.BuildTablesAndInstruments(new List<List<int>>(), modelNorm, 1);
        var bestStaticMap = seedMode == "best"
            ? CoverageMatrix.LoadBestStaticPerProgram(coveragePath, GmPrograms.BaseInstCount)
            : null;

        return mode switch
        {
            "exp-a" => RunExperimentA(outDir, sf2Path, is6581, modelNorm, workers, seedMode, build, bestStaticMap),
            "ablation" => RunAblation(outDir, sf2Path, is6581, modelNorm, workers, seedMode, build, bestStaticMap),
            "ablation-p3" => RunAblationP3(outDir, sf2Path, is6581, modelNorm, workers, seedMode, build, bestStaticMap),
            "ablation-p3b" => RunAblationP3b(outDir, sf2Path, is6581, modelNorm, workers, seedMode, build, bestStaticMap),
            "multistart" => RunMultiStartViolinOboe(outDir, sf2Path, is6581, modelNorm, seedMode, build, bestStaticMap),
            "scaling" => RunScaling(outDir, sf2Path, is6581, modelNorm, seedMode, build, bestStaticMap),
            _ => throw new ArgumentException($"Invalid --mode '{mode}'. Expected exp-a|ablation|ablation-p3|ablation-p3b|multistart|scaling."),
        };
    }

    private static (NativeSidGenome SeedGenome, int SeedInstId, string SeedInstName) GetSeed(
        int prog,
        string seedMode,
        SidTableBuildResult build,
        Dictionary<int, (int InstId, float Loss)>? bestStaticMap)
    {
        int seedInstId = seedMode == "best" && bestStaticMap is not null
            ? bestStaticMap[prog].InstId
            : Math.Clamp(SidTables.MapProgsAndRoleToInst(new HashSet<int> { prog }, 0), 1, GmPrograms.BaseInstCount);
        var ins = build.Instruments[seedInstId - 1];
        var (seedGenome, _, _, _) = InstrumentGenomes.FromInstrument(ins, build.Tables, 1);
        return (seedGenome, seedInstId, ins.Name);
    }

    private static NativeNoteSample[] MakeSamples() =>
        ProbePitches.Select(p => new NativeNoteSample
        {
            MidiPitch = p,
            GateSec = GateSec,
            VelocityDyn = VelocityDyn,
        }).ToArray();

    private static Dictionary<(int Prog, uint Rate), float[][]> RenderRefs(string sf2Path, int[] programs, uint[] rates)
    {
        var cache = new Dictionary<(int, uint), float[][]>();
        foreach (int prog in programs)
        {
            int[] progsArr = [prog];
            foreach (uint rate in rates)
            {
                if (cache.ContainsKey((prog, rate)))
                    continue;
                var refs = new float[ProbePitches.Length][];
                for (int k = 0; k < ProbePitches.Length; k++)
                    refs[k] = Sf2Probe.Render(sf2Path, progsArr, ProbePitches[k], GateSec, TotalSec, rate, isPerc: false);
                cache[(prog, rate)] = refs;
            }
        }
        return cache;
    }

    private static unsafe float EvalLossAtRate(
        float[][] refs,
        NativeNoteSample[] samples,
        NativeSidGenome genome,
        NativeFilterSpec filter,
        uint sampleRate,
        bool is6581)
    {
        int n = refs.Length;
        var handles = new GCHandle[n];
        var ptrs = new float*[n];
        var lens = new nuint[n];
        try
        {
            for (int i = 0; i < n; i++)
            {
                handles[i] = GCHandle.Alloc(refs[i], GCHandleType.Pinned);
                ptrs[i] = (float*)handles[i].AddrOfPinnedObject();
                lens[i] = (nuint)refs[i].Length;
            }
            fixed (float** pp = ptrs)
            fixed (nuint* pl = lens)
            fixed (NativeNoteSample* ps = samples)
            {
                return NativeDsp.chipforge_eval_loss(
                    pp, pl, ps, (nuint)n, in genome, in filter,
                    sampleRate, is6581 ? (byte)1 : (byte)0, 1, 1, 0f);
            }
        }
        finally
        {
            for (int i = 0; i < n; i++)
                if (handles[i].IsAllocated) handles[i].Free();
        }
    }

    private static unsafe float EvalLossExAtRate(
        float[][] refs,
        NativeNoteSample[] samples,
        NativeSidGenome genome,
        NativeFilterSpec filter,
        uint sampleRate,
        bool is6581,
        bool enableAaDecimation,
        bool enableOnsetAlign)
    {
        int n = refs.Length;
        var handles = new GCHandle[n];
        var ptrs = new float*[n];
        var lens = new nuint[n];
        try
        {
            for (int i = 0; i < n; i++)
            {
                handles[i] = GCHandle.Alloc(refs[i], GCHandleType.Pinned);
                ptrs[i] = (float*)handles[i].AddrOfPinnedObject();
                lens[i] = (nuint)refs[i].Length;
            }
            fixed (float** pp = ptrs)
            fixed (nuint* pl = lens)
            fixed (NativeNoteSample* ps = samples)
            {
                return NativeDsp.chipforge_eval_loss_ex(
                    pp, pl, ps, (nuint)n, in genome, in filter,
                    sampleRate, is6581 ? (byte)1 : (byte)0, 1, 1, 0f,
                    enableAaDecimation ? (byte)1 : (byte)0,
                    enableOnsetAlign ? (byte)1 : (byte)0);
            }
        }
        finally
        {
            for (int i = 0; i < n; i++)
                if (handles[i].IsAllocated) handles[i].Free();
        }
    }

    private sealed record ExpARecord(
        int Program,
        string Group,
        string ProgramName,
        string ConfigName,
        bool IsBaselineFfi,
        int Iters,
        uint SampleRate,
        int SeedInstId,
        float InitLoss,
        float BestLoss,
        float LossAt22050,
        double WallSec,
        double CpuSec,
        double CpuUtilCores,
        GenomeDto Genome);

    private static int RunExperimentA(
        string outDir,
        string sf2Path,
        bool is6581,
        string modelNorm,
        int workers,
        string seedMode,
        SidTableBuildResult build,
        Dictionary<int, (int InstId, float Loss)>? bestStaticMap)
    {
        var swTotal = Stopwatch.StartNew();
        int[] allProgs = [.. NormalPrograms, .. ExoticPrograms];
        uint[] rates = [22050, 32000, 48000];
        var refsCache = RenderRefs(sf2Path, allProgs, rates);
        var samples = MakeSamples();
        var sectionFilter = new NativeFilterSpec();

        var configs = new (string Name, bool UseOldFfi, AutotuneEffortConfig Cfg)[]
        {
            ("baseline_140", true, new AutotuneEffortConfig(140, NativeSearchOptions.CreateDefault(), 22050)),
            ("baseline_1200", true, new AutotuneEffortConfig(1200, NativeSearchOptions.CreateDefault(), 22050)),
            ("fast", false, SearchOptionsPresets.Fast()),
            ("normal", false, SearchOptionsPresets.Normal()),
            ("thorough", false, SearchOptionsPresets.Thorough()),
            ("exhaustive", false, SearchOptionsPresets.Exhaustive()),
        };

        var work = new List<(int ProgIdx, int CfgIdx, int Prog, string Group, string Name, bool UseOldFfi, AutotuneEffortConfig Cfg, NativeSidGenome SeedG, int SeedInstId)>();
        for (int pIdx = 0; pIdx < allProgs.Length; pIdx++)
        {
            int prog = allProgs[pIdx];
            string group = pIdx < NormalPrograms.Length ? "normal" : "exotic";
            var (seedG, seedId, _) = GetSeed(prog, seedMode, build, bestStaticMap);
            for (int cIdx = 0; cIdx < configs.Length; cIdx++)
            {
                work.Add((pIdx, cIdx, prog, group, configs[cIdx].Name, configs[cIdx].UseOldFfi, configs[cIdx].Cfg, seedG, seedId));
            }
        }

        var results = new List<(int ProgIdx, int CfgIdx, ExpARecord Rec, NativeSidGenome BestG)>();
        var sync = new object();
        int done = 0;
        var proc = Process.GetCurrentProcess();

        Parallel.ForEach(
            work,
            new ParallelOptions { MaxDegreeOfParallelism = workers },
            item =>
            {
                ulong taskSeed = (ulong)(1364 + item.Prog);
                var refs = refsCache[(item.Prog, item.Cfg.SampleRateHint)];
                var opts = item.Cfg.Options;

                TimeSpan cpu0 = workers == 1 ? proc.TotalProcessorTime : TimeSpan.Zero;
                var sw = Stopwatch.StartNew();
                var (bestG, initL, bestL) = item.UseOldFfi
                    ? Optimizer.OptimizeInstrument(refs, samples, item.SeedG, sectionFilter, item.Cfg.Iterations, taskSeed, item.Cfg.SampleRateHint, is6581)
                    : Optimizer.OptimizeInstrumentEx(refs, samples, item.SeedG, sectionFilter, item.Cfg.Iterations, taskSeed, item.Cfg.SampleRateHint, is6581, in opts);
                sw.Stop();
                double cpuSec = workers == 1 ? (proc.TotalProcessorTime - cpu0).TotalSeconds : 0.0;
                double cpuCores = workers == 1 && sw.Elapsed.TotalSeconds > 1e-4 ? cpuSec / sw.Elapsed.TotalSeconds : 0.0;

                float loss22k = item.Cfg.SampleRateHint == 22050
                    ? bestL
                    : EvalLossAtRate(refsCache[(item.Prog, 22050)], samples, bestG, sectionFilter, 22050, is6581);

                var dto = GenomeCodec.ToDto(bestG);
                var rec = new ExpARecord(
                    item.Prog, item.Group, GmProgramNames.GetName(item.Prog),
                    item.Name, item.UseOldFfi, (int)item.Cfg.Iterations, item.Cfg.SampleRateHint,
                    item.SeedInstId, initL, bestL, loss22k,
                    sw.Elapsed.TotalSeconds, cpuSec, cpuCores, dto);

                lock (sync)
                {
                    results.Add((item.ProgIdx, item.CfgIdx, rec, bestG));
                    done++;
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "  [{0,2}/{1}] prog={2,3} ({3,-6}) {4,-13} rate={5} loss={6:F4} loss22k={7:F4} wall={8:F2}s cores={9:F1} wt={10} loop={11}",
                        done, work.Count, item.Prog, item.Group, item.Name, item.Cfg.SampleRateHint,
                        bestL, loss22k, sw.Elapsed.TotalSeconds, cpuCores, dto.WtLen, dto.WtLoop));
                }
            });

        swTotal.Stop();
        var ordered = results.OrderBy(r => r.ProgIdx).ThenBy(r => r.CfgIdx).ToList();
        var records = ordered.Select(r => r.Rec).ToList();

        // Write CSV
        string[] headers =
        [
            "program", "group", "program_name", "config", "is_baseline_ffi", "iters", "sample_rate",
            "seed_inst_id", "init_loss", "best_loss", "loss_at_22050", "wall_sec", "cpu_sec", "cpu_cores",
            "ad", "sr", "gatetimer", "firstwave", "wt_len", "wt_loop", "wt_rows", "genome_hex"
        ];
        Csv.Write(Path.Combine(outDir, "exp_a.csv"), headers, records.Select(r => (IReadOnlyList<object?>)
        [
            r.Program, r.Group, r.ProgramName, r.ConfigName, r.IsBaselineFfi, r.Iters, r.SampleRate,
            r.SeedInstId, Math.Round(r.InitLoss, 6), Math.Round(r.BestLoss, 6), Math.Round(r.LossAt22050, 6),
            Math.Round(r.WallSec, 4), Math.Round(r.CpuSec, 4), Math.Round(r.CpuUtilCores, 2),
            r.Genome.Ad, r.Genome.Sr, r.Genome.GateTimer, r.Genome.FirstWave, r.Genome.WtLen, r.Genome.WtLoop,
            GenomeCodec.FormatWtRowsCompact(r.Genome), r.Genome.Hex
        ]));

        // A/B WAVs for 3 programs where exhaustive differs most from baseline_1200 (at 22050 Hz)
        var byProgCfg = ordered.ToDictionary(x => (x.Rec.Program, x.Rec.ConfigName));
        var topDiffProgs = allProgs
            .Select(p =>
            {
                float b1200 = byProgCfg[(p, "baseline_1200")].Rec.LossAt22050;
                float exh = byProgCfg[(p, "exhaustive")].Rec.LossAt22050;
                double relImpr = b1200 > 0f ? (b1200 - exh) / b1200 * 100.0 : 0.0;
                return (Prog: p, RelImpr: relImpr);
            })
            .OrderByDescending(x => x.RelImpr)
            .Take(3)
            .ToList();

        string wavDir = Path.Combine(outDir, "wav");
        var wavFiles = new List<string>();
        int p60Idx = Array.IndexOf(ProbePitches, 60);
        foreach (var (prog, relImpr) in topDiffProgs)
        {
            string stem = $"prog_{prog:D3}_{SanitizeFileName(GmProgramNames.GetName(prog))}";
            float[] sf2Wav = refsCache[(prog, 22050)][p60Idx];
            Wav.Write16(Path.Combine(wavDir, $"{stem}_sf2_ref_p60.wav"), sf2Wav, 22050);
            wavFiles.Add($"{stem}_sf2_ref_p60.wav");

            var gBase = byProgCfg[(prog, "baseline_1200")].BestG;
            var gExh = byProgCfg[(prog, "exhaustive")].BestG;
            float[] wBase = Synth.Render(gBase, sectionFilter, 60, GateSec, VelocityDyn, 22050, is6581, 1, 1, true);
            float[] wExh = Synth.Render(gExh, sectionFilter, 60, GateSec, VelocityDyn, 22050, is6581, 1, 1, true);
            Wav.Write16(Path.Combine(wavDir, $"{stem}_baseline1200_p60.wav"), wBase, 22050);
            Wav.Write16(Path.Combine(wavDir, $"{stem}_exhaustive_p60.wav"), wExh, 22050);
            wavFiles.Add($"{stem}_baseline1200_p60.wav");
            wavFiles.Add($"{stem}_exhaustive_p60.wav");
        }

        // Write Markdown report
        var sb = new StringBuilder();
        sb.AppendLine("# Phase 2 Search – Experiment A: Presets vs Baseline (16 Programs)");
        sb.AppendLine();
        sb.AppendLine($"- **Model:** MOS {modelNorm} | **SeedMode:** `{seedMode}` | **Workers:** {workers} | **SIMD:** `{NativeDsp.ActiveSimdProfile}` | **Total Wall:** {swTotal.Elapsed.TotalSeconds:F2}s");
        sb.AppendLine();

        foreach (var (grpLabel, grpProgs) in new[] { ("Normal (8 Programs)", NormalPrograms), ("Exotic (8 Programs)", ExoticPrograms) })
        {
            sb.AppendLine($"## {grpLabel}");
            sb.AppendLine();
            sb.AppendLine("| Prog | GM Name | base@140 | base@1200 | Fast | Normal | Thorough (32k) | Exh. (48k) | Thorough@22k | Exh@22k | Impr Exh vs b1200 (22k) | Wall N/T/E (s) |");
            sb.AppendLine("|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|");
            var imprListN = new List<double>();
            var imprListT = new List<double>();
            var imprListE = new List<double>();
            var imprListE_native = new List<double>();
            foreach (int p in grpProgs)
            {
                var b140 = byProgCfg[(p, "baseline_140")].Rec;
                var b1200 = byProgCfg[(p, "baseline_1200")].Rec;
                var fast = byProgCfg[(p, "fast")].Rec;
                var norm = byProgCfg[(p, "normal")].Rec;
                var thor = byProgCfg[(p, "thorough")].Rec;
                var exh = byProgCfg[(p, "exhaustive")].Rec;
                double iN = (b1200.LossAt22050 - norm.LossAt22050) / b1200.LossAt22050 * 100.0;
                double iT = (b1200.LossAt22050 - thor.LossAt22050) / b1200.LossAt22050 * 100.0;
                double iE = (b1200.LossAt22050 - exh.LossAt22050) / b1200.LossAt22050 * 100.0;
                double iEnat = (b1200.BestLoss - exh.BestLoss) / b1200.BestLoss * 100.0;
                imprListN.Add(iN);
                imprListT.Add(iT);
                imprListE.Add(iE);
                imprListE_native.Add(iEnat);
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "| {0} | {1} | {2:F4} | {3:F4} | {4:F4} | {5:F4} | {6:F4} | {7:F4} | {8:F4} | {9:F4} | {10:+0.0;-0.0;0.0}% | {11:F2}/{12:F2}/{13:F2} |",
                    p, b140.ProgramName, b140.BestLoss, b1200.BestLoss, fast.BestLoss, norm.BestLoss,
                    thor.BestLoss, exh.BestLoss, thor.LossAt22050, exh.LossAt22050, iE,
                    norm.WallSec, thor.WallSec, exh.WallSec));
            }
            sb.AppendLine();
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "**Summary ({0}):** vs `baseline_1200` (evaluated at 22050 Hz) -> Normal: mean {1:+0.00;-0.00;0.00}% (median {2:+0.00;-0.00;0.00}%) | Thorough: mean {3:+0.00;-0.00;0.00}% (median {4:+0.00;-0.00;0.00}%) | Exhaustive: mean {5:+0.00;-0.00;0.00}% (median {6:+0.00;-0.00;0.00}%) [native rate mean {7:+0.00;-0.00;0.00}%].",
                grpLabel,
                imprListN.Average(), Median(imprListN),
                imprListT.Average(), Median(imprListT),
                imprListE.Average(), Median(imprListE),
                imprListE_native.Average()));
            sb.AppendLine();
        }

        sb.AppendLine("## A/B WAVs (Top 3 Exhaustive vs Baseline@1200 Delta)");
        foreach (var (p, rel) in topDiffProgs)
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "- Prog {0} ({1}): {2:+0.0;-0.0;0.0}%", p, GmProgramNames.GetName(p), rel));
        foreach (var wf in wavFiles)
            sb.AppendLine($"- `wav/{wf}`");

        File.WriteAllText(Path.Combine(outDir, "exp_a_report.md"), sb.ToString());
        Json.WriteFile(Path.Combine(outDir, "exp_a.json"), new
        {
            model = modelNorm,
            seed_mode = seedMode,
            workers,
            simd_profile = NativeDsp.ActiveSimdProfile,
            total_seconds = Math.Round(swTotal.Elapsed.TotalSeconds, 3),
            top_diff_programs = topDiffProgs.Select(x => new { x.Prog, rel_impr_pct = Math.Round(x.RelImpr, 3) }),
            records,
        });

        Console.WriteLine($"[bench-p2] Experiment A done in {swTotal.Elapsed.TotalSeconds:F2}s -> {outDir}");
        return 0;
    }

    private static int RunAblation(
        string outDir,
        string sf2Path,
        bool is6581,
        string modelNorm,
        int workers,
        string seedMode,
        SidTableBuildResult build,
        Dictionary<int, (int InstId, float Loss)>? bestStaticMap)
    {
        var swTotal = Stopwatch.StartNew();
        int[] allProgs = [.. NormalPrograms, .. ExoticPrograms];
        uint rate = 22050;
        uint budget = 1200; // Thorough's iteration budget
        var refsCache = RenderRefs(sf2Path, allProgs, [rate]);
        var samples = MakeSamples();
        var sectionFilter = new NativeFilterSpec();

        NativeSearchOptions MakeBaseNormalP16()
        {
            var o = SearchOptionsPresets.Normal().Options;
            o.Population = 16;
            return o;
        }

        var arms = new List<(string Name, string Desc, NativeSearchOptions Opts)>();

        {
            var o = NativeSearchOptions.CreateDefault();
            o.Population = 16;
            o.SweepCountsInBudget = 0;
            arms.Add(("00_base_clean_p16", "Defaults + pop=16 + sweep_extra", o));
        }
        {
            var o = MakeBaseNormalP16();
            arms.Add(("01_normal_p16", "Normal + pop=16 (base for feature toggles)", o));
        }
        {
            var o = MakeBaseNormalP16();
            o.MaxWtRows = 8;
            arms.Add(("02_wt_rows_8", "Normal_p16 + max_wt_rows=8", o));
        }
        {
            var o = MakeBaseNormalP16();
            o.AllowWtLoop = 1;
            arms.Add(("03_loops", "Normal_p16 + allow_wt_loop=1", o));
        }
        {
            var o = MakeBaseNormalP16();
            o.EnableCmdSetadSetsr = 1;
            arms.Add(("04_setad_setsr", "Normal_p16 + enable_cmd_setad_setsr=1", o));
        }
        {
            var o = MakeBaseNormalP16();
            o.EnableCmdPorta = 1;
            arms.Add(("05_porta_disabled_noop", "Normal_p16 + enable_cmd_porta=1 (no-op: GT2 mismatch)", o));
        }
        {
            var o = MakeBaseNormalP16();
            o.EnableWaveAlternation = 1;
            arms.Add(("06_alternation", "Normal_p16 + enable_wave_alternation=1", o));
        }
        {
            var o = MakeBaseNormalP16();
            o.AllowNoiseChiffCrisp = 0;
            arms.Add(("07a_no_noise_chiff", "Normal_p16 with allow_noise_chiff_crisp=0 (for delta)", o));
        }
        {
            var o = MakeBaseNormalP16();
            o.WildcardPct = 0;
            arms.Add(("08a_wildcards_0", "Normal_p16 with wildcard_pct=0 (for delta)", o));
        }
        {
            var o = MakeBaseNormalP16();
            o.WildcardPct = 15;
            arms.Add(("08b_wildcards_15", "Normal_p16 with wildcard_pct=15", o));
        }
        {
            var o = MakeBaseNormalP16();
            o.Population = 1;
            arms.Add(("09a_pop_1", "Normal with population=1 (vs pop=16)", o));
        }
        {
            var o = MakeBaseNormalP16();
            o.SweepCountsInBudget = 1;
            arms.Add(("10a_sweep_in_budget_1", "Normal_p16 with sweep_counts_in_budget=1 (vs 0)", o));
        }

        var records = new List<(int ArmIdx, int ProgIdx, string ArmName, int Prog, string Group, float Loss, double WallSec, int WtLen, sbyte WtLoop, string WtRows)>();
        var sync = new object();
        int done = 0;
        int total = arms.Count * allProgs.Length;

        var items = new List<(int ArmIdx, int ProgIdx, string ArmName, NativeSearchOptions Opts, int Prog, string Group, NativeSidGenome SeedG)>();
        for (int a = 0; a < arms.Count; a++)
        {
            for (int p = 0; p < allProgs.Length; p++)
            {
                int prog = allProgs[p];
                string grp = p < NormalPrograms.Length ? "normal" : "exotic";
                var (seedG, _, _) = GetSeed(prog, seedMode, build, bestStaticMap);
                items.Add((a, p, arms[a].Name, arms[a].Opts, prog, grp, seedG));
            }
        }

        Parallel.ForEach(
            items,
            new ParallelOptions { MaxDegreeOfParallelism = workers },
            item =>
            {
                var opts = item.Opts;
                var refs = refsCache[(item.Prog, rate)];
                var sw = Stopwatch.StartNew();
                var (bestG, _, bestL) = Optimizer.OptimizeInstrumentEx(
                    refs, samples, item.SeedG, sectionFilter, budget, (ulong)(1364 + item.Prog), rate, is6581, in opts);
                sw.Stop();
                var dto = GenomeCodec.ToDto(bestG);
                lock (sync)
                {
                    records.Add((item.ArmIdx, item.ProgIdx, item.ArmName, item.Prog, item.Group, bestL, sw.Elapsed.TotalSeconds, dto.WtLen, dto.WtLoop, GenomeCodec.FormatWtRowsCompact(dto)));
                    done++;
                    if (done % 16 == 0 || done == total)
                        Console.WriteLine($"  [ablation {done}/{total}] {item.ArmName} prog={item.Prog} loss={bestL:F4} t={sw.Elapsed.TotalSeconds:F2}s");
                }
            });

        swTotal.Stop();

        var ordered = records.OrderBy(r => r.ArmIdx).ThenBy(r => r.ProgIdx).ToList();
        Csv.Write(Path.Combine(outDir, "ablation.csv"),
            ["arm", "program", "group", "program_name", "best_loss", "wall_sec", "wt_len", "wt_loop", "wt_rows"],
            ordered.Select(r => (IReadOnlyList<object?>)[r.ArmName, r.Prog, r.Group, GmProgramNames.GetName(r.Prog), Math.Round(r.Loss, 6), Math.Round(r.WallSec, 4), r.WtLen, r.WtLoop, r.WtRows]));

        var byArm = ordered.GroupBy(r => r.ArmName).ToDictionary(g => g.Key, g => g.ToList());
        double meanNormP16 = byArm["01_normal_p16"].Average(r => r.Loss);

        var sb = new StringBuilder();
        sb.AppendLine("# Phase 2 Search – Ablation Study (Thorough Budget = 1200 iters, 22050 Hz)");
        sb.AppendLine();
        sb.AppendLine($"- **Total Wall:** {swTotal.Elapsed.TotalSeconds:F2}s | **Model:** MOS {modelNorm} | **Seed:** `{seedMode}` | **SIMD:** `{NativeDsp.ActiveSimdProfile}`");
        sb.AppendLine();
        sb.AppendLine("| Arm | Description | Mean All (16) | Mean Normal (8) | Mean Exotic (8) | Delta vs `01_normal_p16` | Avg Wall (s) |");
        sb.AppendLine("|---|---|---:|---:|---:|---:|---:|");
        foreach (var (name, desc, _) in arms)
        {
            var list = byArm[name];
            double mAll = list.Average(r => r.Loss);
            double mNorm = list.Where(r => r.Group == "normal").Average(r => r.Loss);
            double mEx = list.Where(r => r.Group == "exotic").Average(r => r.Loss);
            double delta = mAll - meanNormP16;
            double avgW = list.Average(r => r.WallSec);
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "| `{0}` | {1} | {2:F4} | {3:F4} | {4:F4} | {5:+0.0000;-0.0000;0.0000} | {6:F2} |",
                name, desc, mAll, mNorm, mEx, delta, avgW));
        }

        sb.AppendLine();
        sb.AppendLine("## Paired Isolated Contrasts");
        double dNoise = byArm["01_normal_p16"].Average(r => r.Loss) - byArm["07a_no_noise_chiff"].Average(r => r.Loss);
        double dWild15 = byArm["08b_wildcards_15"].Average(r => r.Loss) - byArm["08a_wildcards_0"].Average(r => r.Loss);
        double dPop = byArm["01_normal_p16"].Average(r => r.Loss) - byArm["09a_pop_1"].Average(r => r.Loss);
        double dSweep = byArm["01_normal_p16"].Average(r => r.Loss) - byArm["10a_sweep_in_budget_1"].Average(r => r.Loss);
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "- `allow_noise_chiff_crisp`: {0:+0.0000;-0.0000;0.0000} (1 vs 0)", dNoise));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "- `wildcard_pct=15` vs `0`: {0:+0.0000;-0.0000;0.0000}", dWild15));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "- `population=16` vs `1`: {0:+0.0000;-0.0000;0.0000}", dPop));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "- `sweep_counts_in_budget=0` vs `1`: {0:+0.0000;-0.0000;0.0000}", dSweep));

        File.WriteAllText(Path.Combine(outDir, "ablation_report.md"), sb.ToString());
        Json.WriteFile(Path.Combine(outDir, "ablation.json"), new
        {
            total_seconds = Math.Round(swTotal.Elapsed.TotalSeconds, 3),
            summary = arms.Select(a => new
            {
                arm = a.Name,
                desc = a.Desc,
                mean_all = Math.Round(byArm[a.Name].Average(r => r.Loss), 6),
                mean_normal = Math.Round(byArm[a.Name].Where(r => r.Group == "normal").Average(r => r.Loss), 6),
                mean_exotic = Math.Round(byArm[a.Name].Where(r => r.Group == "exotic").Average(r => r.Loss), 6),
            }),
        });

        Console.WriteLine($"[bench-p2] Ablation done in {swTotal.Elapsed.TotalSeconds:F2}s -> {outDir}");
        return 0;
    }

    private static double MeasurePrerollTrimmedMs(float[] wav, uint sr)
    {
        if (wav.Length < 64 || sr == 0)
            return 0.0;
        float maxAbs = 0f;
        for (int i = 0; i < wav.Length; i++)
        {
            float a = MathF.Abs(wav[i]);
            if (a > maxAbs) maxAbs = a;
        }
        if (maxAbs < 1e-5f)
            return 0.0;
        float thresh = maxAbs * 0.005f;
        int maxTrim = Math.Min((int)Math.Round(0.045 * sr), Math.Max(0, wav.Length - 64));
        int firstIdx = -1;
        for (int i = 0; i < maxTrim; i++)
        {
            if (MathF.Abs(wav[i]) >= thresh)
            {
                firstIdx = i;
                break;
            }
        }
        int lead = (int)Math.Round(0.001 * sr);
        int trimStart = firstIdx >= 0 ? Math.Max(0, firstIdx - lead) : maxTrim;
        if (trimStart <= 0 || wav.Length - trimStart < 64)
            return 0.0;
        return trimStart * 1000.0 / sr;
    }

    private static int RunAblationP3(
        string outDir,
        string sf2Path,
        bool is6581,
        string modelNorm,
        int workers,
        string seedMode,
        SidTableBuildResult build,
        Dictionary<int, (int InstId, float Loss)>? bestStaticMap)
    {
        var swTotal = Stopwatch.StartNew();
        int[] allProgs = [.. NormalPrograms, .. ExoticPrograms];
        uint rate = 22050;
        uint budget = 1200; // Thorough's iteration budget
        var refsCache = RenderRefs(sf2Path, allProgs, [rate]);
        var samples = MakeSamples();
        var sectionFilter = new NativeFilterSpec();

        NativeSearchOptions MakeBaseThoroughP2()
        {
            var o = SearchOptionsPresets.Thorough().Options;
            o.EnableOnsetAlign = 0;
            o.EnableAnalyticalSeeds = 0;
            o.EnableCoordPolish = 0;
            return o;
        }

        var arms = new List<(string Name, string Desc, NativeSearchOptions Opts)>();
        {
            var o = MakeBaseThoroughP2();
            arms.Add(("arm0_p2_thorough", "Phase-2 Thorough (all Phase-3 flags = 0)", o));
        }
        {
            var o = MakeBaseThoroughP2();
            o.EnableAnalyticalSeeds = 1;
            arms.Add(("arm1_analytical_seeds", "+ enable_analytical_seeds = 1", o));
        }
        {
            var o = MakeBaseThoroughP2();
            o.EnableCoordPolish = 1;
            arms.Add(("arm2_coord_polish", "+ enable_coord_polish = 1", o));
        }
        {
            var o = MakeBaseThoroughP2();
            o.EnableAnalyticalSeeds = 1;
            o.EnableCoordPolish = 1;
            arms.Add(("arm3_seeds_plus_coord", "+ analytical_seeds + coord_polish (unaligned)", o));
        }
        {
            var o = MakeBaseThoroughP2();
            o.EnableAnalyticalSeeds = 1;
            o.EnableCoordPolish = 1;
            o.EnableOnsetAlign = 1;
            arms.Add(("arm4_all_p3", "+ analytical_seeds + coord_polish + onset_align", o));
        }

        var trimMsByProg = new Dictionary<int, double[]>();
        foreach (int prog in allProgs)
        {
            var refs = refsCache[(prog, rate)];
            trimMsByProg[prog] = refs.Select(r => MeasurePrerollTrimmedMs(r, rate)).ToArray();
        }

        var records = new List<(int ArmIdx, int ProgIdx, string ArmName, int Prog, string Group, float InitLoss, float OptLoss, float Unaligned22kLoss, double WallSec, int SeedInstId, NativeSidGenome BestG, GenomeDto Dto)>();
        var sync = new object();
        int done = 0;
        int total = arms.Count * allProgs.Length;

        var items = new List<(int ArmIdx, int ProgIdx, string ArmName, NativeSearchOptions Opts, int Prog, string Group, NativeSidGenome SeedG, int SeedInstId)>();
        for (int a = 0; a < arms.Count; a++)
        {
            for (int p = 0; p < allProgs.Length; p++)
            {
                int prog = allProgs[p];
                string grp = p < NormalPrograms.Length ? "normal" : "exotic";
                var (seedG, seedId, _) = GetSeed(prog, seedMode, build, bestStaticMap);
                items.Add((a, p, arms[a].Name, arms[a].Opts, prog, grp, seedG, seedId));
            }
        }

        Parallel.ForEach(
            items,
            new ParallelOptions { MaxDegreeOfParallelism = workers },
            item =>
            {
                var opts = item.Opts;
                var refs = refsCache[(item.Prog, rate)];
                var sw = Stopwatch.StartNew();
                var (bestG, initL, optL) = Optimizer.OptimizeInstrumentEx(
                    refs, samples, item.SeedG, sectionFilter, budget, (ulong)(1364 + item.Prog), rate, is6581, in opts);
                sw.Stop();

                float unalignedLoss = opts.EnableOnsetAlign != 0
                    ? EvalLossAtRate(refs, samples, bestG, sectionFilter, rate, is6581)
                    : optL;

                var dto = GenomeCodec.ToDto(bestG);
                lock (sync)
                {
                    records.Add((item.ArmIdx, item.ProgIdx, item.ArmName, item.Prog, item.Group, initL, optL, unalignedLoss, sw.Elapsed.TotalSeconds, item.SeedInstId, bestG, dto));
                    done++;
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "  [ablation-p3 {0,2}/{1}] {2,-21} prog={3,3} opt={4:F4} unaligned22k={5:F4} t={6:F2}s",
                        done, total, item.ArmName, item.Prog, optL, unalignedLoss, sw.Elapsed.TotalSeconds));
                }
            });

        swTotal.Stop();

        var ordered = records.OrderBy(r => r.ArmIdx).ThenBy(r => r.ProgIdx).ToList();
        Csv.Write(Path.Combine(outDir, "ablation_p3.csv"),
            ["arm", "program", "group", "program_name", "init_loss", "opt_loss", "unaligned_22k_loss", "trim_p48_ms", "trim_p60_ms", "trim_p72_ms", "trim_mean_ms", "wall_sec", "ad", "sr", "wt_len", "wt_loop", "wt_rows", "genome_hex"],
            ordered.Select(r =>
            {
                var tr = trimMsByProg[r.Prog];
                return (IReadOnlyList<object?>)[
                    r.ArmName, r.Prog, r.Group, GmProgramNames.GetName(r.Prog),
                    Math.Round(r.InitLoss, 6), Math.Round(r.OptLoss, 6), Math.Round(r.Unaligned22kLoss, 6),
                    Math.Round(tr[0], 3), Math.Round(tr[1], 3), Math.Round(tr[2], 3), Math.Round(tr.Average(), 3),
                    Math.Round(r.WallSec, 4), r.Dto.Ad, r.Dto.Sr, r.Dto.WtLen, r.Dto.WtLoop,
                    GenomeCodec.FormatWtRowsCompact(r.Dto), r.Dto.Hex
                ];
            }));

        // Save Arm 3 and Arm 4 banks for roundtrip parity verification
        var (sf2Size, sf2Sha1Mb) = Sf2Probe.ComputeFingerprint(sf2Path);
        uint dspVersion = NativeDsp.chipforge_dsp_version();
        foreach (string bankArm in new[] { "arm3_seeds_plus_coord", "arm4_all_p3" })
        {
            var armCells = ordered
                .Where(r => r.ArmName == bankArm)
                .Select(r => new GmBankCommand.GmBankCell(
                    Program: r.Prog,
                    ProgramName: GmProgramNames.GetName(r.Prog),
                    Reg: "mid",
                    Dur: "long",
                    Pitches: ProbePitches,
                    SeedInstrumentId: r.SeedInstId,
                    InitLoss: r.InitLoss,
                    BestLoss: r.OptLoss,
                    Seconds: Math.Round(r.WallSec, 4),
                    Genome: r.Dto,
                    Runs: null))
                .ToList();
            var bankFile = new GmBankCommand.GmBankFile(
                new GmBankCommand.GmBankMetadata(
                    Sf2FileName: Path.GetFileName(sf2Path),
                    Sf2SizeBytes: sf2Size,
                    Sf2Sha256First1MbPlusSize: sf2Sha1Mb,
                    SampleRate: rate,
                    Model: modelNorm,
                    Iterations: (int)budget,
                    Restarts: 4,
                    Workers: workers,
                    SeedMode: seedMode,
                    NativeDspVersion: dspVersion,
                    ToolVersion: "ChipForge.Tools/ablation-p3",
                    UtcTimestamp: DateTime.UtcNow.ToString("O"),
                    Effort: "thorough"),
                armCells);
            Json.WriteFileAtomic(Path.Combine(outDir, $"{bankArm}_bank.json"), bankFile);
        }

        var byArm = ordered.GroupBy(r => r.ArmName).ToDictionary(g => g.Key, g => g.ToList());
        double baseMean = byArm["arm0_p2_thorough"].Average(r => (double)r.Unaligned22kLoss);

        var sb = new StringBuilder();
        sb.AppendLine("# Phase 3 Search Quality Boosters – Ablation Summary (16 Programs, 22050 Hz, Thorough Budget = 1200 iters, pop=16, r=4, par=1)");
        sb.AppendLine();
        sb.AppendLine($"- **Total Wall:** {swTotal.Elapsed.TotalSeconds:F2}s | **Model:** MOS {modelNorm} | **Seed:** `{seedMode}` | **SIMD:** `{NativeDsp.ActiveSimdProfile}`");
        sb.AppendLine();
        sb.AppendLine("| Arm | Description | Mean All (16) | Median All | Mean Normal (8) | Mean Exotic (8) | Delta vs Arm 0 | Avg Wall (s) |");
        sb.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|");
        foreach (var (name, desc, _) in arms)
        {
            var list = byArm[name];
            var uList = list.Select(r => (double)r.Unaligned22kLoss).ToList();
            double mAll = uList.Average();
            double medAll = Median(uList);
            double mNorm = list.Where(r => r.Group == "normal").Average(r => (double)r.Unaligned22kLoss);
            double mEx = list.Where(r => r.Group == "exotic").Average(r => (double)r.Unaligned22kLoss);
            double delta = mAll - baseMean;
            double avgW = list.Average(r => r.WallSec);
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "| `{0}` | {1} | {2:F4} | {3:F4} | {4:F4} | {5:F4} | {6:+0.0000;-0.0000;0.0000} | {7:F2} |",
                name, desc, mAll, medAll, mNorm, mEx, delta, avgW));
            if (name == "arm4_all_p3")
            {
                var aList = list.Select(r => (double)r.OptLoss).ToList();
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "| `arm4_all_p3 (aligned)` | Arm 4 evaluated on aligned ref | {0:F4} | {1:F4} | {2:F4} | {3:F4} | — | {4:F2} |",
                    aList.Average(),
                    Median(aList),
                    list.Where(r => r.Group == "normal").Average(r => (double)r.OptLoss),
                    list.Where(r => r.Group == "exotic").Average(r => (double)r.OptLoss),
                    avgW));
            }
        }

        File.WriteAllText(Path.Combine(outDir, "ablation_p3_summary.md"), sb.ToString());
        Json.WriteFile(Path.Combine(outDir, "ablation_p3.json"), new
        {
            total_seconds = Math.Round(swTotal.Elapsed.TotalSeconds, 3),
            simd_profile = NativeDsp.ActiveSimdProfile,
            arms = arms.Select(a => new
            {
                arm = a.Name,
                desc = a.Desc,
                mean_unaligned_all = Math.Round(byArm[a.Name].Average(r => (double)r.Unaligned22kLoss), 6),
                median_unaligned_all = Math.Round(Median(byArm[a.Name].Select(r => (double)r.Unaligned22kLoss).ToList()), 6),
                mean_aligned_all = Math.Round(byArm[a.Name].Average(r => (double)r.OptLoss), 6),
                median_aligned_all = Math.Round(Median(byArm[a.Name].Select(r => (double)r.OptLoss).ToList()), 6),
                mean_normal_unaligned = Math.Round(byArm[a.Name].Where(r => r.Group == "normal").Average(r => (double)r.Unaligned22kLoss), 6),
                mean_exotic_unaligned = Math.Round(byArm[a.Name].Where(r => r.Group == "exotic").Average(r => (double)r.Unaligned22kLoss), 6),
                avg_wall_sec = Math.Round(byArm[a.Name].Average(r => r.WallSec), 4),
            }),
            programs = allProgs.Select(p => new
            {
                program = p,
                name = GmProgramNames.GetName(p),
                trim_ms = trimMsByProg[p].Select(x => Math.Round(x, 3)).ToArray(),
                trim_mean_ms = Math.Round(trimMsByProg[p].Average(), 3),
                arm0 = Math.Round(byArm["arm0_p2_thorough"].First(r => r.Prog == p).OptLoss, 6),
                arm1 = Math.Round(byArm["arm1_analytical_seeds"].First(r => r.Prog == p).OptLoss, 6),
                arm2 = Math.Round(byArm["arm2_coord_polish"].First(r => r.Prog == p).OptLoss, 6),
                arm3 = Math.Round(byArm["arm3_seeds_plus_coord"].First(r => r.Prog == p).OptLoss, 6),
                arm4_aligned = Math.Round(byArm["arm4_all_p3"].First(r => r.Prog == p).OptLoss, 6),
                arm4_unaligned = Math.Round(byArm["arm4_all_p3"].First(r => r.Prog == p).Unaligned22kLoss, 6),
            }),
        });

        Console.WriteLine($"[bench-p2] Phase 3 Ablation done in {swTotal.Elapsed.TotalSeconds:F2}s -> {outDir}");
        return 0;
    }

    private static int RunAblationP3b(
        string outDir,
        string sf2Path,
        bool is6581,
        string modelNorm,
        int workers,
        string seedMode,
        SidTableBuildResult build,
        Dictionary<int, (int InstId, float Loss)>? bestStaticMap)
    {
        var swTotal = Stopwatch.StartNew();
        int[] allProgs = [.. NormalPrograms, .. ExoticPrograms];
        uint budget = 1200; // Thorough's iteration budget
        var refsCache = RenderRefs(sf2Path, allProgs, [22050, 48000]);
        var samples = MakeSamples();
        var sectionFilter = new NativeFilterSpec();

        NativeSearchOptions MakeBaseP3a()
        {
            var o = SearchOptionsPresets.Thorough().Options;
            o.EnableAaDecimation = 0;
            o.Enable48kPolish = 0;
            return o;
        }

        var arms = new List<(string Name, string Desc, uint Rate, NativeSearchOptions Opts)>();
        {
            var o = MakeBaseP3a();
            arms.Add(("arm0_p3a_22k_boxcar", "22050 Hz, aa=0, polish48k=0 (Phase 3a baseline)", 22050, o));
        }
        {
            var o = MakeBaseP3a();
            o.EnableAaDecimation = 1;
            arms.Add(("arm1_22k_aa", "22050 Hz, aa=1, polish48k=0", 22050, o));
        }
        {
            var o = SearchOptionsPresets.Thorough().Options;
            o.EnableAaDecimation = 1;
            o.Enable48kPolish = 1;
            arms.Add(("arm2_48k_2stage", "48000 Hz, aa=1, polish48k=1 (24k AA SA + 48k AA polish)", 48000, o));
        }

        var records = new List<(
            int ArmIdx,
            int ProgIdx,
            string ArmName,
            uint OptRate,
            int Prog,
            string Group,
            float InitLossNative,
            float OptLossNative,
            float Common48kAaAligned,
            float Common48kAaUnaligned,
            double WallSec,
            int SeedInstId,
            NativeSidGenome BestG,
            GenomeDto Dto)>();
        var sync = new object();
        int done = 0;
        int total = arms.Count * allProgs.Length;

        var items = new List<(int ArmIdx, int ProgIdx, string ArmName, string Desc, uint Rate, NativeSearchOptions Opts, int Prog, string Group, NativeSidGenome SeedG, int SeedInstId)>();
        for (int a = 0; a < arms.Count; a++)
        {
            for (int p = 0; p < allProgs.Length; p++)
            {
                int prog = allProgs[p];
                string grp = p < NormalPrograms.Length ? "normal" : "exotic";
                var (seedG, seedId, _) = GetSeed(prog, seedMode, build, bestStaticMap);
                items.Add((a, p, arms[a].Name, arms[a].Desc, arms[a].Rate, arms[a].Opts, prog, grp, seedG, seedId));
            }
        }

        Parallel.ForEach(
            items,
            new ParallelOptions { MaxDegreeOfParallelism = workers },
            item =>
            {
                var opts = item.Opts;
                var refs = refsCache[(item.Prog, item.Rate)];
                var sw = Stopwatch.StartNew();
                var (bestG, initL, optL) = Optimizer.OptimizeInstrumentEx(
                    refs, samples, item.SeedG, sectionFilter, budget, (ulong)(1364 + item.Prog), item.Rate, is6581, in opts);
                sw.Stop();

                var refs48 = refsCache[(item.Prog, 48000)];
                float loss48kAligned = EvalLossExAtRate(refs48, samples, bestG, sectionFilter, 48000, is6581, enableAaDecimation: true, enableOnsetAlign: true);
                float loss48kUnaligned = EvalLossExAtRate(refs48, samples, bestG, sectionFilter, 48000, is6581, enableAaDecimation: true, enableOnsetAlign: false);

                var dto = GenomeCodec.ToDto(bestG);
                lock (sync)
                {
                    records.Add((
                        item.ArmIdx, item.ProgIdx, item.ArmName, item.Rate, item.Prog, item.Group,
                        initL, optL, loss48kAligned, loss48kUnaligned,
                        sw.Elapsed.TotalSeconds, item.SeedInstId, bestG, dto));
                    done++;
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "  [ablation-p3b {0,2}/{1}] {2,-20} prog={3,3} rate={4} opt={5:F4} 48kAA_al={6:F4} 48kAA_un={7:F4} t={8:F2}s",
                        done, total, item.ArmName, item.Prog, item.Rate, optL, loss48kAligned, loss48kUnaligned, sw.Elapsed.TotalSeconds));
                }
            });

        swTotal.Stop();

        var ordered = records.OrderBy(r => r.ArmIdx).ThenBy(r => r.ProgIdx).ToList();
        Csv.Write(Path.Combine(outDir, "ablation_p3b.csv"),
            [
                "arm", "opt_rate", "program", "group", "program_name",
                "init_loss_native", "opt_loss_native", "common_48k_aa_aligned", "common_48k_aa_unaligned",
                "wall_sec", "ad", "sr", "pt_init", "wt_len", "wt_loop", "wt_rows", "genome_hex"
            ],
            ordered.Select(r => (IReadOnlyList<object?>)[
                r.ArmName, r.OptRate, r.Prog, r.Group, GmProgramNames.GetName(r.Prog),
                Math.Round(r.InitLossNative, 6), Math.Round(r.OptLossNative, 6),
                Math.Round(r.Common48kAaAligned, 6), Math.Round(r.Common48kAaUnaligned, 6),
                Math.Round(r.WallSec, 4), r.Dto.Ad, r.Dto.Sr, r.Dto.PtInit, r.Dto.WtLen, r.Dto.WtLoop,
                GenomeCodec.FormatWtRowsCompact(r.Dto), r.Dto.Hex
            ]));

        // Save arm2_48k_2stage bank for roundtrip parity verification
        var (sf2Size, sf2Sha1Mb) = Sf2Probe.ComputeFingerprint(sf2Path);
        uint dspVersion = NativeDsp.chipforge_dsp_version();
        var arm2Cells = ordered
            .Where(r => r.ArmName == "arm2_48k_2stage")
            .Select(r => new GmBankCommand.GmBankCell(
                Program: r.Prog,
                ProgramName: GmProgramNames.GetName(r.Prog),
                Reg: "mid",
                Dur: "long",
                Pitches: ProbePitches,
                SeedInstrumentId: r.SeedInstId,
                InitLoss: r.InitLossNative,
                BestLoss: r.Common48kAaAligned,
                Seconds: Math.Round(r.WallSec, 4),
                Genome: r.Dto,
                Runs: null))
            .ToList();
        var bankFile = new GmBankCommand.GmBankFile(
            new GmBankCommand.GmBankMetadata(
                Sf2FileName: Path.GetFileName(sf2Path),
                Sf2SizeBytes: sf2Size,
                Sf2Sha256First1MbPlusSize: sf2Sha1Mb,
                SampleRate: 48000,
                Model: modelNorm,
                Iterations: (int)budget,
                Restarts: 4,
                Workers: workers,
                SeedMode: seedMode,
                NativeDspVersion: dspVersion,
                ToolVersion: "ChipForge.Tools/ablation-p3b",
                UtcTimestamp: DateTime.UtcNow.ToString("O"),
                Effort: "thorough"),
            arm2Cells);
        Json.WriteFileAtomic(Path.Combine(outDir, "arm2_48k_2stage_bank.json"), bankFile);

        var byArm = ordered.GroupBy(r => r.ArmName).ToDictionary(g => g.Key, g => g.ToList());
        double baseMeanAl = byArm["arm0_p3a_22k_boxcar"].Average(r => (double)r.Common48kAaAligned);
        double baseMeanUn = byArm["arm0_p3a_22k_boxcar"].Average(r => (double)r.Common48kAaUnaligned);

        var sb = new StringBuilder();
        sb.AppendLine("# Phase 3b Ablation Summary (16 Programs, Thorough Budget = 1200 iters, pop=16, r=4, par=1)");
        sb.AppendLine();
        sb.AppendLine($"- **Total Wall:** {swTotal.Elapsed.TotalSeconds:F2}s | **Model:** MOS {modelNorm} | **Seed:** `{seedMode}` | **SIMD:** `{NativeDsp.ActiveSimdProfile}`");
        sb.AppendLine();
        sb.AppendLine("| Arm | Description | Rate | Mean 48k AA (Al.) | Median 48k AA (Al.) | Normal (8) | Exotic (8) | Delta vs Arm 0 | Mean 48k AA (Unal.) | Avg Wall (s) |");
        sb.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var (name, desc, rate, _) in arms)
        {
            var list = byArm[name];
            var alList = list.Select(r => (double)r.Common48kAaAligned).ToList();
            var unList = list.Select(r => (double)r.Common48kAaUnaligned).ToList();
            double mAl = alList.Average();
            double medAl = Median(alList);
            double mNorm = list.Where(r => r.Group == "normal").Average(r => (double)r.Common48kAaAligned);
            double mEx = list.Where(r => r.Group == "exotic").Average(r => (double)r.Common48kAaAligned);
            double delta = mAl - baseMeanAl;
            double mUn = unList.Average();
            double avgW = list.Average(r => r.WallSec);
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "| `{0}` | {1} | {2} | {3:F4} | {4:F4} | {5:F4} | {6:F4} | {7:+0.0000;-0.0000;0.0000} | {8:F4} | {9:F2} |",
                name, desc, rate, mAl, medAl, mNorm, mEx, delta, mUn, avgW));
        }

        File.WriteAllText(Path.Combine(outDir, "ablation_p3b_summary.md"), sb.ToString());
        Json.WriteFile(Path.Combine(outDir, "ablation_p3b.json"), new
        {
            total_seconds = Math.Round(swTotal.Elapsed.TotalSeconds, 3),
            simd_profile = NativeDsp.ActiveSimdProfile,
            base_mean_48k_aa_aligned = Math.Round(baseMeanAl, 6),
            base_mean_48k_aa_unaligned = Math.Round(baseMeanUn, 6),
            arms = arms.Select(a => new
            {
                arm = a.Name,
                desc = a.Desc,
                rate = a.Rate,
                mean_48k_aa_aligned = Math.Round(byArm[a.Name].Average(r => (double)r.Common48kAaAligned), 6),
                median_48k_aa_aligned = Math.Round(Median(byArm[a.Name].Select(r => (double)r.Common48kAaAligned).ToList()), 6),
                mean_48k_aa_unaligned = Math.Round(byArm[a.Name].Average(r => (double)r.Common48kAaUnaligned), 6),
                mean_normal_48k_aa_aligned = Math.Round(byArm[a.Name].Where(r => r.Group == "normal").Average(r => (double)r.Common48kAaAligned), 6),
                mean_exotic_48k_aa_aligned = Math.Round(byArm[a.Name].Where(r => r.Group == "exotic").Average(r => (double)r.Common48kAaAligned), 6),
                avg_wall_sec = Math.Round(byArm[a.Name].Average(r => r.WallSec), 4),
            }),
            programs = allProgs.Select(p => new
            {
                program = p,
                name = GmProgramNames.GetName(p),
                arm0_48k_aa_aligned = Math.Round(byArm["arm0_p3a_22k_boxcar"].First(r => r.Prog == p).Common48kAaAligned, 6),
                arm1_48k_aa_aligned = Math.Round(byArm["arm1_22k_aa"].First(r => r.Prog == p).Common48kAaAligned, 6),
                arm2_48k_aa_aligned = Math.Round(byArm["arm2_48k_2stage"].First(r => r.Prog == p).Common48kAaAligned, 6),
                arm0_48k_aa_unaligned = Math.Round(byArm["arm0_p3a_22k_boxcar"].First(r => r.Prog == p).Common48kAaUnaligned, 6),
                arm1_48k_aa_unaligned = Math.Round(byArm["arm1_22k_aa"].First(r => r.Prog == p).Common48kAaUnaligned, 6),
                arm2_48k_aa_unaligned = Math.Round(byArm["arm2_48k_2stage"].First(r => r.Prog == p).Common48kAaUnaligned, 6),
            }),
        });

        Console.WriteLine($"[bench-p2] Phase 3b Ablation done in {swTotal.Elapsed.TotalSeconds:F2}s -> {outDir}");
        return 0;
    }

    private static int RunMultiStartViolinOboe(
        string outDir,
        string sf2Path,
        bool is6581,
        string modelNorm,
        string seedMode,
        SidTableBuildResult build,
        Dictionary<int, (int InstId, float Loss)>? bestStaticMap)
    {
        // Check orchestrator finding: Violin (40) & Oboe (68) multimodality across 8 seeds vs population + wildcards + parallel_restarts
        int[] progs = [40, 68];
        uint rate = 22050;
        var refsCache = RenderRefs(sf2Path, progs, [rate]);
        var samples = MakeSamples();
        var sectionFilter = new NativeFilterSpec();

        var configs = new List<(string Name, uint Iters, NativeSearchOptions Opts)>
        {
            ("base_1200_r3", 1200, NativeSearchOptions.CreateDefault()),
        };

        {
            var o = SearchOptionsPresets.Thorough().Options;
            o.Restarts = 1;
            o.ParallelRestarts = 0;
            o.Population = 16;
            o.WildcardPct = 15;
            configs.Add(("thorough_r1_pop16_w15", 1200, o));
        }
        {
            var o = SearchOptionsPresets.Thorough().Options;
            o.Restarts = 4;
            o.ParallelRestarts = 1;
            configs.Add(("thorough_r4_pop16_w15", 1200, o));
        }
        {
            var o = SearchOptionsPresets.Thorough().Options;
            o.Restarts = 8;
            o.ParallelRestarts = 1;
            configs.Add(("thorough_r8_pop16_w15", 1200, o));
        }

        var rows = new List<(int Prog, string Config, int SeedIdx, ulong Seed, float Loss, double WallSec, string WtRows)>();
        foreach (int prog in progs)
        {
            var (seedG, _, _) = GetSeed(prog, seedMode, build, bestStaticMap);
            var refs = refsCache[(prog, rate)];
            foreach (var (cName, iters, opts) in configs)
            {
                var o = opts;
                for (int s = 0; s < 8; s++)
                {
                    ulong seed = (ulong)(1364 + prog + s * 1009);
                    var sw = Stopwatch.StartNew();
                    var (bestG, _, bestL) = Optimizer.OptimizeInstrumentEx(refs, samples, seedG, sectionFilter, iters, seed, rate, is6581, in o);
                    sw.Stop();
                    var dto = GenomeCodec.ToDto(bestG);
                    rows.Add((prog, cName, s, seed, bestL, sw.Elapsed.TotalSeconds, GenomeCodec.FormatWtRowsCompact(dto)));
                    Console.WriteLine($"  [multistart] prog={prog} {cName,-22} seed#{s} loss={bestL:F4} t={sw.Elapsed.TotalSeconds:F2}s");
                }
            }
        }

        Csv.Write(Path.Combine(outDir, "multistart_violin_oboe.csv"),
            ["program", "config", "seed_idx", "task_seed", "best_loss", "wall_sec", "wt_rows"],
            rows.Select(r => (IReadOnlyList<object?>)[r.Prog, r.Config, r.SeedIdx, r.Seed, Math.Round(r.Loss, 6), Math.Round(r.WallSec, 4), r.WtRows]));

        var sb = new StringBuilder();
        sb.AppendLine("# Violin (40) & Oboe (68) Multi-Start vs Population/Wildcards (8 RNG Seeds, 1200 Iters)");
        sb.AppendLine();
        sb.AppendLine("| Prog | Config | Min | Median | Mean | Max | Hits < 0.30 | Avg Wall (s) |");
        sb.AppendLine("|---:|---|---:|---:|---:|---:|---:|---:|");
        foreach (int prog in progs)
        {
            foreach (var (cName, _, _) in configs)
            {
                var sub = rows.Where(r => r.Prog == prog && r.Config == cName).ToList();
                var ls = sub.Select(r => (double)r.Loss).ToList();
                int hits = sub.Count(r => r.Loss < 0.30f);
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "| {0} | `{1}` | {2:F4} | {3:F4} | {4:F4} | {5:F4} | {6}/8 | {7:F2} |",
                    prog, cName, ls.Min(), Median(ls), ls.Average(), ls.Max(), hits, sub.Average(r => r.WallSec)));
            }
        }
        File.WriteAllText(Path.Combine(outDir, "multistart_report.md"), sb.ToString());
        return 0;
    }

    private static int RunScaling(
        string outDir,
        string sf2Path,
        bool is6581,
        string modelNorm,
        string seedMode,
        SidTableBuildResult build,
        Dictionary<int, (int InstId, float Loss)>? bestStaticMap)
    {
        int prog = 40; // Violin
        var (seedG, _, _) = GetSeed(prog, seedMode, build, bestStaticMap);
        var refs22 = RenderRefs(sf2Path, [prog], [22050, 32000, 48000]);
        var samples = MakeSamples();
        var sectionFilter = new NativeFilterSpec();
        var proc = Process.GetCurrentProcess();

        var sb = new StringBuilder();
        sb.AppendLine("# Wall-Time & CPU Scaling Check");
        sb.AppendLine();
        sb.AppendLine($"- **SIMD:** `{NativeDsp.ActiveSimdProfile}` | **Logical CPUs:** {Environment.ProcessorCount}");
        sb.AppendLine();
        sb.AppendLine("| Case | Rate | Iters | Pop | Restarts | ParRestarts | Wall (s) | CPU (s) | Avg Active Cores | Loss |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");

        var cases = new List<(string Name, AutotuneEffortConfig Cfg)>
        {
            ("baseline_1200_pop1", new AutotuneEffortConfig(1200, NativeSearchOptions.CreateDefault(), 22050)),
            ("normal_pop8", SearchOptionsPresets.Normal()),
            ("thorough_pop16_r4_par", SearchOptionsPresets.Thorough()),
            ("exhaustive_pop16_r6_par", SearchOptionsPresets.Exhaustive()),
        };

        foreach (var (name, cfg) in cases)
        {
            var opts = cfg.Options;
            var refs = refs22[(prog, cfg.SampleRateHint)];
            TimeSpan cpu0 = proc.TotalProcessorTime;
            var sw = Stopwatch.StartNew();
            var (_, _, bestL) = Optimizer.OptimizeInstrumentEx(refs, samples, seedG, sectionFilter, cfg.Iterations, 1404, cfg.SampleRateHint, is6581, in opts);
            sw.Stop();
            double cpu = (proc.TotalProcessorTime - cpu0).TotalSeconds;
            double cores = sw.Elapsed.TotalSeconds > 1e-4 ? cpu / sw.Elapsed.TotalSeconds : 0.0;
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "| `{0}` | {1} | {2} | {3} | {4} | {5} | {6:F3} | {7:F3} | {8:F2} | {9:F4} |",
                name, cfg.SampleRateHint, cfg.Iterations, opts.Population, opts.Restarts, opts.ParallelRestarts,
                sw.Elapsed.TotalSeconds, cpu, cores, bestL));
            Console.WriteLine($"  [scaling] {name}: wall={sw.Elapsed.TotalSeconds:F2}s cpu={cpu:F2}s cores={cores:F2} loss={bestL:F4}");
        }

        File.WriteAllText(Path.Combine(outDir, "scaling_report.md"), sb.ToString());
        return 0;
    }

    private static double Median(List<double> values)
    {
        if (values.Count == 0) return 0.0;
        var sorted = values.OrderBy(x => x).ToList();
        int mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : 0.5 * (sorted[mid - 1] + sorted[mid]);
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(invalid.Contains(c) || c == ' ' ? '_' : c);
        return sb.ToString();
    }
}
