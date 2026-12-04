using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using ChipForge.Core;
using ChipForge.Tools.Common;

namespace ChipForge.Tools.Commands;

/// <summary>
/// Generates a resumable, pre-tuned GM instrument bank (program x register x duration)
/// using the native SID optimizer, optional multi-worker cell parallelism, multi-restart
/// search, and atomic per-cell JSON persistence.
/// </summary>
public static class GmBankCommand
{
    public static string DefaultSf2 => Environment.GetEnvironmentVariable("CHIPFORGE_DEFAULT_SF2") ?? "";
    public static string DefaultCoverageCsv => BenchInstrCommand.DefaultCoverageCsv;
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
        ["long"] = (1, 1.00f),
    };

    public static int Run(string[] args)
    {
        var swTotal = Stopwatch.StartNew();
        var ap = ArgParser.Parse(args, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "resume", "cross-sid" });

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

        string? effortArg = ap.GetString("effort");
        AutotuneEffort? effort = effortArg is not null ? SearchOptionsPresets.Parse(effortArg) : null;
        AutotuneEffortConfig? preset = effort is { } eff ? SearchOptionsPresets.Get(eff) : null;
        string? effortLabel = effort?.ToString().ToLowerInvariant();

        uint defaultRate = preset?.SampleRateHint ?? 22050u;
        uint sampleRate = ap.GetString("rate") is not null
            ? (uint)Math.Max(8000, ap.GetInt("rate", (int)defaultRate))
            : defaultRate;
        string modelArg = ap.GetString("model", "8580")!;
        bool is6581 = string.Equals(modelArg, "6581", StringComparison.OrdinalIgnoreCase);
        string modelNorm = is6581 ? "6581" : "8580";
        int defaultIters = preset is { } pCfg ? (int)pCfg.Iterations : 400;
        int iters = ap.GetString("iters") is not null
            ? Math.Max(1, ap.GetInt("iters", defaultIters))
            : defaultIters;
        int workers = Math.Max(1, ap.GetInt("workers", 1));
        int restarts = Math.Max(1, ap.GetInt("restarts", 1));
        string intraMode = (ap.GetString("intra-threads", "auto")!).ToLowerInvariant();
        if (intraMode is not ("auto" or "0" or "1"))
            throw new ArgumentException($"Invalid --intra-threads '{intraMode}'. Expected auto|0|1.");
        int? maxWtRowsOverride = ap.GetString("max-wt-rows") is not null
            ? Math.Clamp(ap.GetInt("max-wt-rows", 16), 1, 16)
            : null;

        int[] programs = ParsePrograms(ap.GetString("programs", "all")!);
        string[] regs = ParseEnumList(ap.GetString("regs", "low,mid,high")!, RegisterSpecs.Keys, "regs");
        string[] durs = ParseEnumList(ap.GetString("durs", "short,long")!, DurationSpecs.Keys, "durs");

        string seedMode = (ap.GetString("seed-mode", "best")!).ToLowerInvariant();
        if (seedMode is not ("mapped" or "best" or "both"))
            throw new ArgumentException($"Invalid --seed-mode '{seedMode}'. Expected mapped|best|both.");

        string? coveragePath = ap.GetString("coverage", DefaultCoverageCsv);
        Dictionary<int, (int InstId, float Loss)>? bestStaticMap = null;
        if (seedMode is "best" or "both")
        {
            if (string.IsNullOrWhiteSpace(coveragePath))
                throw new ArgumentException("--coverage <coverage_matrix.csv> is required when --seed-mode is 'best' or 'both'.");
            bestStaticMap = CoverageMatrix.LoadBestStaticPerProgram(coveragePath, GmPrograms.BaseInstCount);
        }

        bool resume = ap.HasFlag("resume");
        bool crossSid = ap.HasFlag("cross-sid");
        double limitMinutes = ap.GetDouble("limit-minutes", 0.0);

        Directory.CreateDirectory(outDir);

        string sf2NameStem = SanitizeFileName(Path.GetFileNameWithoutExtension(sf2Path));
        string jsonPath = Path.Combine(outDir, $"gm_bank_{modelNorm}_{sf2NameStem}.json");
        string summaryPath = Path.Combine(outDir, "gm_bank_summary.md");

        var (sf2Size, sf2Sha1Mb) = Sf2Probe.ComputeFingerprint(sf2Path);
        uint dspVersion = NativeDsp.chipforge_dsp_version();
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
        int totalRequested = programs.Length * regs.Length * durs.Length;
        int skipped = 0;
        int newlyComputed = 0;
        int stoppedByTimeLimit = 0;

        var build = SidTables.BuildTablesAndInstruments(new List<List<int>>(), modelNorm, 1);
        var sectionFilter = new NativeFilterSpec(); // disabled

        var meta = new GmBankMetadata(
            Sf2FileName: Path.GetFileName(sf2Path),
            Sf2SizeBytes: sf2Size,
            Sf2Sha256First1MbPlusSize: sf2Sha1Mb,
            SampleRate: sampleRate,
            Model: modelNorm,
            Iterations: iters,
            Restarts: restarts,
            Workers: workers,
            SeedMode: seedMode,
            NativeDspVersion: dspVersion,
            ToolVersion: toolVersion,
            UtcTimestamp: DateTime.UtcNow.ToString("O"),
            Effort: effortLabel);

        GmBankFile BuildSnapshot() => new(
            meta with { UtcTimestamp = DateTime.UtcNow.ToString("O") },
            cellMap.Values
                .OrderBy(c => c.Program)
                .ThenBy(c => RegisterSpecs[c.Reg].Order)
                .ThenBy(c => DurationSpecs[c.Dur].Order)
                .ToList());

        // Precompute pending cell work items on the main thread
        var pendingCells = new List<CellWorkItem>();
        foreach (int prog in programs)
        {
            string progName = GmProgramNames.GetName(prog);
            var seedCandidates = new List<SeedCandidate>(2);

            if (seedMode is "mapped" or "both")
            {
                int mappedId = Math.Clamp(SidTables.MapProgsAndRoleToInst(new HashSet<int> { prog }, 0), 1, GmPrograms.BaseInstCount);
                var mappedIns = build.Instruments[mappedId - 1];
                var (mappedGenome, _, _, _) = InstrumentGenomes.FromInstrument(mappedIns, build.Tables, 1);
                seedCandidates.Add(new SeedCandidate("mapped", mappedId, mappedGenome));
            }
            if (seedMode is "best" or "both")
            {
                int bestId = bestStaticMap![prog].InstId;
                var bestIns = build.Instruments[bestId - 1];
                var (bestGenome, _, _, _) = InstrumentGenomes.FromInstrument(bestIns, build.Tables, 1);
                seedCandidates.Add(new SeedCandidate("best", bestId, bestGenome));
            }

            foreach (string reg in regs)
            {
                var (regOrder, pitches) = RegisterSpecs[reg];
                foreach (string dur in durs)
                {
                    var key = (prog, reg, dur);
                    if (resume && cellMap.ContainsKey(key))
                    {
                        skipped++;
                        continue;
                    }

                    var (durOrder, gateSec) = DurationSpecs[dur];
                    ulong baseSeed = (ulong)(1364 + prog * 100 + regOrder * 10 + durOrder);
                    pendingCells.Add(new CellWorkItem(
                        prog, progName, reg, dur, pitches, gateSec, baseSeed, seedCandidates));
                }
            }
        }

        byte maxInnerThreads = ResolveIntraThreads(intraMode, pendingCells.Count, workers, Environment.ProcessorCount);
        string intraDesc = intraMode == "auto" ? $"auto->{maxInnerThreads}" : intraMode;
        Console.WriteLine($"[gm-bank] SF2={Path.GetFileName(sf2Path)} (size={sf2Size}, sha256_1mb={sf2Sha1Mb[..12]}...) | Model={modelNorm} | Rate={sampleRate} Hz | Effort={effortLabel ?? "legacy"} | Iters={iters} | Restarts={restarts} | Workers={workers} | Intra={intraDesc} | Seed={seedMode} | CrossSID={(crossSid ? "on" : "off")} | DSP=v{dspVersion} ({NativeDsp.ActiveSimdProfile})");

        if (pendingCells.Count > 0)
        {
            // Warm up SF2_CACHE and reSID tables once on the main thread before parallel dispatch
            _ = Sf2Probe.Render(sf2Path, [pendingCells[0].Program], pendingCells[0].Pitches[0], pendingCells[0].GateSec, pendingCells[0].GateSec + 0.25f, sampleRate, isPerc: false);
        }

        var sync = new object();
        Parallel.ForEach(
            pendingCells,
            new ParallelOptions { MaxDegreeOfParallelism = workers },
            item =>
            {
                if (limitMinutes > 0.0 && swTotal.Elapsed.TotalMinutes >= limitMinutes)
                {
                    Interlocked.Exchange(ref stoppedByTimeLimit, 1);
                    return;
                }

                float totalSec = item.GateSec + 0.25f;
                var samples = new NativeNoteSample[item.Pitches.Length];
                var refs = new float[item.Pitches.Length][];
                int[] progsArr = [item.Program];
                for (int k = 0; k < item.Pitches.Length; k++)
                {
                    samples[k] = new NativeNoteSample
                    {
                        MidiPitch = item.Pitches[k],
                        GateSec = item.GateSec,
                        VelocityDyn = VelocityDyn,
                    };
                    refs[k] = Sf2Probe.Render(sf2Path, progsArr, item.Pitches[k], item.GateSec, totalSec, sampleRate, isPerc: false);
                }

                var swCell = Stopwatch.StartNew();
                var runs = new List<GmBankRunRecord>(item.SeedCandidates.Count * restarts);
                bool hasBest = false;
                NativeSidGenome bestGenome = default;
                float bestInitLoss = 0f;
                float bestRunLoss = float.PositiveInfinity;
                int bestSeedInstId = 0;

                foreach (var sc in item.SeedCandidates)
                {
                    for (int r = 0; r < restarts; r++)
                    {
                        ulong taskSeed = item.BaseSeed + 7919UL * (ulong)r;
                        var swRun = Stopwatch.StartNew();
                        (NativeSidGenome candGenome, float initLoss, float bestLoss) optResult;
                        if (preset is { } pConfig)
                        {
                            var searchOpts = pConfig.Options;
                            searchOpts.MaxInnerThreads = maxInnerThreads;
                            if (maxWtRowsOverride is { } mwr)
                                searchOpts.MaxWtRows = (byte)mwr;
                            optResult = Optimizer.OptimizeInstrumentEx(
                                refs, samples, sc.SeedGenome, sectionFilter,
                                (uint)iters, taskSeed, sampleRate, is6581,
                                in searchOpts,
                                multispeed: 1, voicesMode: 1, brightness: 0f);
                        }
                        else if (maxInnerThreads != 0 || maxWtRowsOverride is not null)
                        {
                            var searchOpts = NativeSearchOptions.CreateDefault();
                            searchOpts.MaxInnerThreads = maxInnerThreads;
                            if (maxWtRowsOverride is { } mwr)
                                searchOpts.MaxWtRows = (byte)mwr;
                            optResult = Optimizer.OptimizeInstrumentEx(
                                refs, samples, sc.SeedGenome, sectionFilter,
                                (uint)iters, taskSeed, sampleRate, is6581,
                                in searchOpts,
                                multispeed: 1, voicesMode: 1, brightness: 0f);
                        }
                        else
                        {
                            optResult = Optimizer.OptimizeInstrument(
                                refs, samples, sc.SeedGenome, sectionFilter,
                                (uint)iters, taskSeed, sampleRate, is6581,
                                multispeed: 1, voicesMode: 1, brightness: 0f);
                        }
                        var (candGenome, initLoss, bestLoss) = optResult;
                        swRun.Stop();

                        runs.Add(new GmBankRunRecord(
                            SeedMode: sc.SeedMode,
                            Restart: r,
                            SeedInstrumentId: sc.SeedInstId,
                            TaskSeed: taskSeed,
                            InitLoss: initLoss,
                            BestLoss: bestLoss,
                            Seconds: Math.Round(swRun.Elapsed.TotalSeconds, 4)));

                        if (!hasBest || bestLoss < bestRunLoss)
                        {
                            hasBest = true;
                            bestGenome = candGenome;
                            bestInitLoss = initLoss;
                            bestRunLoss = bestLoss;
                            bestSeedInstId = sc.SeedInstId;
                        }
                    }
                }
                FilterDto? preferredFilterDto = null;
                GenomeDto? filteredGenomeDto = null;
                float? filteredLoss = null;
                GmBankVariantDto? variant2vDto = null;
                GmBankVariantDto? variant3vDto = null;
                CrossSidVariantDto? crossSid2vDto = null;
                CrossSidVariantDto? crossSid3vDto = null;
                NativeSidGenome winner1vGenome = bestGenome;
                NativeFilterSpec winner1vFilter = sectionFilter;

                if (preset is { } pCfgVariants && effort is not AutotuneEffort.Fast)
                {
                    var varOpts = pCfgVariants.Options;
                    varOpts.MaxInnerThreads = maxInnerThreads;
                    if (maxWtRowsOverride is { } mwrV)
                        varOpts.MaxWtRows = (byte)mwrV;
                    var varRes = Optimizer.RefineInstrumentVariantsEx(
                        refs, samples, bestGenome, sampleRate, is6581, in varOpts,
                        multispeed: 1, brightness: 0f);

                    if (varRes.HasFiltered1v != 0)
                    {
                        preferredFilterDto = FilterCodec.ToDto(varRes.Filtered1vFilter);
                        filteredGenomeDto = GenomeCodec.ToDto(varRes.Filtered1vGenome);
                        filteredLoss = varRes.Filtered1vLoss;
                        winner1vGenome = varRes.Filtered1vGenome;
                        winner1vFilter = varRes.Filtered1vFilter;
                    }
                    if (varRes.Has2v != 0)
                    {
                        variant2vDto = new GmBankVariantDto(
                            VoicesMode: 2,
                            IsRingmod: varRes.V2IsRingmod != 0,
                            Loss: varRes.V2Loss,
                            Genome: GenomeCodec.ToDto(varRes.V2Genome),
                            Filter: varRes.V2Filter.FiltEnabled != 0 ? FilterCodec.ToDto(varRes.V2Filter) : null);
                    }
                    if (varRes.Has3v != 0)
                    {
                        variant3vDto = new GmBankVariantDto(
                            VoicesMode: 3,
                            IsRingmod: false,
                            Loss: varRes.V3Loss,
                            Genome: GenomeCodec.ToDto(varRes.V3Genome),
                            Filter: varRes.V3Filter.FiltEnabled != 0 ? FilterCodec.ToDto(varRes.V3Filter) : null);
                    }
                }

                if (crossSid)
                {
                    var crossOpts = preset is { } pCfgCross ? pCfgCross.Options : NativeSearchOptions.CreateDefault();
                    crossOpts.MaxInnerThreads = maxInnerThreads;
                    if (maxWtRowsOverride is { } mwrC)
                        crossOpts.MaxWtRows = (byte)mwrC;
                    var crossRes = Optimizer.RefineCrossSidVariantsEx(
                        refs, samples, winner1vGenome, winner1vFilter, sampleRate, is6581, in crossOpts,
                        multispeed: 1, brightness: 0f);

                    if (crossRes.HasCross2v != 0)
                    {
                        crossSid2vDto = new CrossSidVariantDto(
                            Loss: crossRes.Cross2vLoss,
                            Layers:
                            [
                                new CrossSidLayerDto(
                                    GenomeCodec.ToDto(crossRes.Cross2vGenome0),
                                    crossRes.Cross2vFilter0.FiltEnabled != 0 ? FilterCodec.ToDto(crossRes.Cross2vFilter0) : null,
                                    crossRes.Cross2vDetuneCents0,
                                    crossRes.Cross2vLayerVol0),
                                new CrossSidLayerDto(
                                    GenomeCodec.ToDto(crossRes.Cross2vGenome1),
                                    crossRes.Cross2vFilter1.FiltEnabled != 0 ? FilterCodec.ToDto(crossRes.Cross2vFilter1) : null,
                                    crossRes.Cross2vDetuneCents1,
                                    crossRes.Cross2vLayerVol1),
                            ]);
                    }
                    if (crossRes.HasCross3v != 0)
                    {
                        crossSid3vDto = new CrossSidVariantDto(
                            Loss: crossRes.Cross3vLoss,
                            Layers:
                            [
                                new CrossSidLayerDto(
                                    GenomeCodec.ToDto(crossRes.Cross3vGenome0),
                                    crossRes.Cross3vFilter0.FiltEnabled != 0 ? FilterCodec.ToDto(crossRes.Cross3vFilter0) : null,
                                    crossRes.Cross3vDetuneCents0,
                                    crossRes.Cross3vLayerVol0),
                                new CrossSidLayerDto(
                                    GenomeCodec.ToDto(crossRes.Cross3vGenome1),
                                    crossRes.Cross3vFilter1.FiltEnabled != 0 ? FilterCodec.ToDto(crossRes.Cross3vFilter1) : null,
                                    crossRes.Cross3vDetuneCents1,
                                    crossRes.Cross3vLayerVol1),
                                new CrossSidLayerDto(
                                    GenomeCodec.ToDto(crossRes.Cross3vGenome2),
                                    crossRes.Cross3vFilter2.FiltEnabled != 0 ? FilterCodec.ToDto(crossRes.Cross3vFilter2) : null,
                                    crossRes.Cross3vDetuneCents2,
                                    crossRes.Cross3vLayerVol2),
                            ]);
                    }
                }
                swCell.Stop();

                var cell = new GmBankCell(
                    Program: item.Program,
                    ProgramName: item.ProgramName,
                    Reg: item.Reg,
                    Dur: item.Dur,
                    Pitches: item.Pitches,
                    SeedInstrumentId: bestSeedInstId,
                    InitLoss: bestInitLoss,
                    BestLoss: bestRunLoss,
                    Seconds: Math.Round(swCell.Elapsed.TotalSeconds, 4),
                    Genome: GenomeCodec.ToDto(bestGenome),
                    Runs: runs,
                    PreferredFilter: preferredFilterDto,
                    FilteredGenome: filteredGenomeDto,
                    FilteredLoss: filteredLoss,
                    Variant2v: variant2vDto,
                    Variant3v: variant3vDto,
                    CrossSid2v: crossSid2vDto,
                    CrossSid3v: crossSid3vDto);

                lock (sync)
                {
                    cellMap[(item.Program, item.Reg, item.Dur)] = cell;
                    newlyComputed++;
                    Json.WriteFileAtomic(jsonPath, BuildSnapshot());

                    double impr = bestInitLoss > 0f ? (bestInitLoss - bestRunLoss) / bestInitLoss * 100.0 : 0.0;
                    string varInfo = "";
                    if (filteredLoss is { } fl && preferredFilterDto is { } pf)
                        varInfo += string.Format(CultureInfo.InvariantCulture, " filt={0:F4}({1}@{2})", fl, pf.FiltMode, pf.FiltCutoff);
                    if (variant2vDto is { } v2)
                        varInfo += string.Format(CultureInfo.InvariantCulture, " 2v={0:F4}({1})", v2.Loss, v2.IsRingmod ? "RM" : "ens");
                    if (variant3vDto is { } v3)
                        varInfo += string.Format(CultureInfo.InvariantCulture, " 3v={0:F4}", v3.Loss);
                    if (crossSid2vDto is { } c2)
                        varInfo += string.Format(CultureInfo.InvariantCulture, " cross2v={0:F4}", c2.Loss);
                    if (crossSid3vDto is { } c3)
                        varInfo += string.Format(CultureInfo.InvariantCulture, " cross3v={0:F4}", c3.Loss);

                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "  [{0}/{1}] prog={2,3} ({3,-20}) {4,-4} {5,-5} seed=#{6,2} init={7:F4} best={8:F4} ({9:+0.0;-0.0;0.0}%) runs={10} cell_t={11:F2}s{12}",
                        skipped + newlyComputed, totalRequested, item.Program, Truncate(item.ProgramName, 20), item.Reg, item.Dur,
                        bestSeedInstId, bestInitLoss, bestRunLoss, -impr, runs.Count, swCell.Elapsed.TotalSeconds, varInfo));
                }
            });

        if (stoppedByTimeLimit != 0)
        {
            Console.WriteLine($"[gm-bank] Time limit reached ({swTotal.Elapsed.TotalMinutes:F2}m >= {limitMinutes:F2}m). Stopped cleanly.");
        }

        if (!File.Exists(jsonPath))
        {
            Json.WriteFileAtomic(jsonPath, BuildSnapshot());
        }

        swTotal.Stop();
        var finalSnap = BuildSnapshot();
        WriteSummaryMd(summaryPath, jsonPath, finalSnap, totalRequested, skipped, newlyComputed, stoppedByTimeLimit != 0, swTotal.Elapsed);

        double cellsPerMin = swTotal.Elapsed.TotalMinutes > 0 && newlyComputed > 0
            ? newlyComputed / swTotal.Elapsed.TotalMinutes
            : 0.0;
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "[gm-bank] Done in {0:F2}s ({1:F2} cells/min): newly_computed={2}, skipped={3}, total_in_bank={4} -> {5}",
            swTotal.Elapsed.TotalSeconds, cellsPerMin, newlyComputed, skipped, finalSnap.Cells.Count, jsonPath));
        return 0;
    }

    /// <summary>
    /// Chooses per-worker inner threading (`0` = global Rayon work-stealing, `1` = inline on caller thread).
    /// Large batches with many workers run inline to saturate SMT across cells without pool overhead,
    /// whereas small/medium batches keep global Rayon work-stealing to accelerate restarts and tail cells.
    /// </summary>
    private static byte ResolveIntraThreads(string mode, int pendingCellsCount, int workers, int cpuCount) => mode switch
    {
        "0" => 0,
        "1" => 1,
        "auto" => pendingCellsCount > Math.Max(1, cpuCount) && workers >= Math.Max(2, (Math.Max(1, cpuCount) * 3) / 4)
            ? (byte)1
            : (byte)0,
        _ => throw new ArgumentException($"Invalid --intra-threads '{mode}'. Expected auto|0|1."),
    };

    private sealed record SeedCandidate(string SeedMode, int SeedInstId, NativeSidGenome SeedGenome);

    private sealed record CellWorkItem(
        int Program,
        string ProgramName,
        string Reg,
        string Dur,
        int[] Pitches,
        float GateSec,
        ulong BaseSeed,
        List<SeedCandidate> SeedCandidates);

    public sealed record GmBankMetadata(
        string Sf2FileName,
        long Sf2SizeBytes,
        string Sf2Sha256First1MbPlusSize,
        uint SampleRate,
        string Model,
        int Iterations,
        int Restarts,
        int Workers,
        string SeedMode,
        uint NativeDspVersion,
        string ToolVersion,
        string UtcTimestamp,
        string? Effort = null);

    public sealed record GmBankRunRecord(
        string SeedMode,
        int Restart,
        int SeedInstrumentId,
        ulong TaskSeed,
        float InitLoss,
        float BestLoss,
        double Seconds);

    public sealed record GmBankVariantDto(
        int VoicesMode,
        bool IsRingmod,
        float Loss,
        GenomeDto Genome,
        FilterDto? Filter = null);

    public sealed record CrossSidLayerDto(
        GenomeDto Genome,
        FilterDto? Filter = null,
        float DetuneCents = 0f,
        byte LayerVol = 15);

    public sealed record CrossSidVariantDto(
        float Loss,
        List<CrossSidLayerDto> Layers);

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
        GenomeDto Genome,
        List<GmBankRunRecord>? Runs = null,
        FilterDto? PreferredFilter = null,
        GenomeDto? FilteredGenome = null,
        float? FilteredLoss = null,
        GmBankVariantDto? Variant2v = null,
        GmBankVariantDto? Variant3v = null,
        CrossSidVariantDto? CrossSid2v = null,
        CrossSidVariantDto? CrossSid3v = null);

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
        sb.AppendLine("# ChipForge – GM-Bank Zusammenfassung (`gm-bank`)");
        sb.AppendLine();
        sb.AppendLine($"- **Ausgabe-JSON:** `{Path.GetFileName(jsonPath)}`");
        sb.AppendLine($"- **SoundFont:** `{bank.Metadata.Sf2FileName}` ({bank.Metadata.Sf2SizeBytes} Bytes, SHA-256(1MB+Size) = `{bank.Metadata.Sf2Sha256First1MbPlusSize}`)");
        sb.AppendLine($"- **Modell / Rate / Effort / Budget / Restarts / Workers / Seed:** MOS {bank.Metadata.Model} | {bank.Metadata.SampleRate} Hz | {bank.Metadata.Effort ?? "(legacy)"} | {bank.Metadata.Iterations} iters | {Math.Max(1, bank.Metadata.Restarts)} restarts | {Math.Max(1, bank.Metadata.Workers)} workers | `{bank.Metadata.SeedMode}`");
        sb.AppendLine($"- **Native DSP / Tool:** v{bank.Metadata.NativeDspVersion} | {bank.Metadata.ToolVersion}");
        sb.AppendLine($"- **Zellen:** {cells.Count} in Bank (dieser Lauf: {newlyComputed} neu berechnet, {skipped} per `--resume` übersprungen, {totalRequested} angefordert{(stoppedByTimeLimit ? ", durch `--limit-minutes` gestoppt" : "")})");
        double cellsPerMin = elapsed.TotalMinutes > 0 && newlyComputed > 0 ? newlyComputed / elapsed.TotalMinutes : 0.0;
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "- **Wall-Laufzeit dieses Laufs:** {0:F2}s ({1:F2} Zellen/Min)", elapsed.TotalSeconds, cellsPerMin));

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
            int nFilt = cells.Count(c => c.FilteredLoss.HasValue);
            int n2v = cells.Count(c => c.Variant2v is not null);
            int n3v = cells.Count(c => c.Variant3v is not null);
            int nCross2v = cells.Count(c => c.CrossSid2v is not null);
            int nCross3v = cells.Count(c => c.CrossSid3v is not null);
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- **Zeit pro Zelle (Mittel über Bank):** {0:F2}s (Summe Zellenzeit: {1:F2}s)",
                meanSec, totalCellSec));
            sb.AppendLine($"- **Optionale Varianten:** `preferred_filter`={nFilt}/{cells.Count}, `2v`={n2v}/{cells.Count}, `3v`={n3v}/{cells.Count}, `cross_2v`={nCross2v}/{cells.Count}, `cross_3v`={nCross3v}/{cells.Count}");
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
            return $"ChipForge.Tools/{info}";
        var ver = asm.GetName().Version?.ToString() ?? "1.0.0";
        return $"ChipForge.Tools/{ver}";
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
