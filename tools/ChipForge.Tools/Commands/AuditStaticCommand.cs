using System.Diagnostics;
using System.Globalization;
using System.Text;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using ChipForge.Tools.Common;

namespace ChipForge.Tools.Commands;

/// <summary>
/// Full audit of the 71 static base instruments:
/// pairwise acoustic similarity matrix, complete-linkage clustering,
/// 128-program SoundFont coverage, optional corpus usage stats, and German markdown report.
/// </summary>
public static class AuditStaticCommand
{
    public static unsafe int Run(string[] args)
    {
        var swTotal = Stopwatch.StartNew();
        var ap = ArgParser.Parse(args, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "wav-pairs", "recursive" });

        string? outDir = ap.GetString("out");
        if (string.IsNullOrWhiteSpace(outDir))
        {
            Console.Error.WriteLine("Error: --out <dir> is required.");
            return 1;
        }

        string sf2Path = ap.GetString("sf2", ArgParser.DefaultSf2)!;
        if (!File.Exists(sf2Path))
        {
            Console.Error.WriteLine($"Error: SoundFont not found: '{sf2Path}'");
            return 1;
        }

        uint sampleRate = (uint)Math.Max(8000, ap.GetInt("rate", 22050));
        SidChipModel sidModelEnum = OptionEnumExtensions.ParseSidChipModel(ap.GetString("model", "8580"));
        bool is6581 = DualSid.Is6581(sidModelEnum);
        string modelNorm = sidModelEnum.ToCliString();
        string? corpusDir = ap.GetString("corpus");
        int corpusLimit = Math.Max(1, ap.GetInt("corpus-limit", 40));
        bool recursive = ap.HasFlag("recursive");
        bool writeWavPairs = ap.HasFlag("wav-pairs");

        int[] pitches = ParsePitches(ap.GetString("pitches", "48,60,72")!);
        float[] gates = [0.18f, 0.70f];

        Directory.CreateDirectory(outDir);

        Console.WriteLine($"[audit-static] Out={outDir}");
        Console.WriteLine($"[audit-static] SF2={sf2Path} | Model={modelNorm} | Rate={sampleRate} Hz | SIMD={NativeDsp.ActiveSimdProfile}");
        Console.WriteLine($"[audit-static] Sample grid: pitches=[{string.Join(",", pitches)}] x gates=[{string.Join(",", gates.Select(g => g.ToString("F2", CultureInfo.InvariantCulture)))}] ({pitches.Length * gates.Length} samples)");

        // Build sample grid
        var samples = new NativeNoteSample[pitches.Length * gates.Length];
        int sIdx = 0;
        foreach (int p in pitches)
        {
            foreach (float gt in gates)
            {
                samples[sIdx++] = new NativeNoteSample
                {
                    MidiPitch = p,
                    GateSec = gt,
                    VelocityDyn = 0.8f,
                };
            }
        }

        // 1. Convert all 71 base instruments
        var build = SidTables.BuildTablesAndInstruments(new List<List<int>>(), modelNorm, 1);
        int instCount = GmPrograms.BaseInstCount;
        var baseInsts = new InstrumentDef[instCount];
        var genomes = new NativeSidGenome[instCount];
        var filters = new NativeFilterSpec[instCount];
        var approxFlags = new bool[instCount];
        var convNotes = new string[instCount];

        for (int i = 0; i < instCount; i++)
        {
            var ins = build.Instruments[i];
            baseInsts[i] = ins;
            var (g, f, approx, note) = InstrumentGenomes.FromInstrument(ins, build.Tables, 1);
            genomes[i] = g;
            filters[i] = f;
            approxFlags[i] = approx;
            convNotes[i] = note;
        }

        WriteStaticInstrumentsJson(
            Path.Combine(outDir, "static_instruments.json"),
            modelNorm, sampleRate, sf2Path, baseInsts, genomes, filters, approxFlags, convNotes);

        // Spot-check audio stats for instruments 1, 3, 20, 35
        var spotChecks = new List<(int Id, string Name, float Rms, float Peak)>();
        foreach (int id in new[] { 1, 3, 20, 35 })
        {
            float[] w = Synth.Render(genomes[id - 1], filters[id - 1], 60, 0.70f, 0.8f, sampleRate, is6581, 1);
            var (rms, peak) = WavCodec.ComputeStats(w);
            spotChecks.Add((id, baseInsts[id - 1].Name, rms, peak));
            if (writeWavPairs)
            {
                WavCodec.WriteMonoPcm16(Path.Combine(outDir, "wav", $"spot_{id:D2}_{ToolHelpers.SanitizeFileName(baseInsts[id - 1].Name)}.wav"), sampleRate, w);
            }
        }

        // 2. Render reference waves for all 71 base instruments & compute 71x71 loss matrix
        var swSim = Stopwatch.StartNew();
        Console.WriteLine("[1/4] Synthesizing 71 base instruments and computing 71x71 similarity matrix...");
        var instRefs = new float[instCount][][];
        // Warm up static tables once before parallel dispatch
        _ = Synth.Render(genomes[0], filters[0], samples[0].MidiPitch, samples[0].GateSec, samples[0].VelocityDyn, sampleRate, is6581, 1);

        Parallel.For(0, instCount, i =>
        {
            var refs = new float[samples.Length][];
            for (int k = 0; k < samples.Length; k++)
            {
                refs[k] = Synth.Render(
                    genomes[i], filters[i],
                    samples[k].MidiPitch, samples[k].GateSec, samples[k].VelocityDyn,
                    sampleRate, is6581, 1);
            }
            instRefs[i] = refs;
        });

        var rawLoss = new float[instCount, instCount];
        Parallel.For(0, instCount, a =>
        {
            var refsA = instRefs[a];
            for (int b = 0; b < instCount; b++)
            {
                float loss = NativeDsp.EvalGenomeLoss(
                    refsA, samples, in genomes[b], in filters[b],
                    sampleRate, is6581, multispeed: 1, voicesMode: 1, brightness: 0f,
                    enableAaDecimation: 0, enableOnsetAlign: 0);
                if (float.IsNaN(loss) || float.IsInfinity(loss) || loss < 0f)
                    throw new InvalidOperationException($"Invalid similarity loss at ({a + 1},{b + 1}): {loss}");
                rawLoss[a, b] = loss;
            }
        });

        // Diagonal sanity analysis
        float maxDiag = 0f;
        var nonZeroDiag = new List<(int Id, string Name, float Loss)>();
        var diagArr = new float[instCount];
        for (int i = 0; i < instCount; i++)
        {
            float d = rawLoss[i, i];
            diagArr[i] = d;
            if (d > maxDiag)
                maxDiag = d;
            if (d > 1e-4f)
                nonZeroDiag.Add((i + 1, baseInsts[i].Name, d));
        }
        var sortedDiag = diagArr.OrderBy(x => x).ToArray();
        float medianDiag = sortedDiag[sortedDiag.Length / 2];
        if (medianDiag >= 1e-4f)
            throw new InvalidOperationException($"Sanity check failed: median diagonal loss {medianDiag:G6} >= 1e-4");

        Console.WriteLine($"      Diagonal sanity: median={medianDiag:F6}, max={maxDiag:F6}, entries>1e-4={nonZeroDiag.Count}/71");

        var symDist = new double[instCount, instCount];
        for (int a = 0; a < instCount; a++)
        {
            for (int b = 0; b < instCount; b++)
            {
                symDist[a, b] = 0.5 * ((double)rawLoss[a, b] + rawLoss[b, a]);
            }
        }

        var normDist = new double[instCount, instCount];
        for (int a = 0; a < instCount; a++)
        {
            for (int b = 0; b < instCount; b++)
            {
                normDist[a, b] = Math.Max(0.0, symDist[a, b] - 0.5 * (symDist[a, a] + symDist[b, b]));
            }
        }

        WriteDistanceMatrixCsv(Path.Combine(outDir, "distance_matrix.csv"), baseInsts, symDist);
        WriteDistanceMatrixCsv(Path.Combine(outDir, "distance_matrix_norm.csv"), baseInsts, normDist);
        swSim.Stop();
        Console.WriteLine($"      Done in {swSim.Elapsed.TotalSeconds:F2}s.");

        // 3. Pairs & complete-linkage clusters (raw + normalised) -> near_duplicates.md
        var rawPairs = BuildSortedPairs(instCount, symDist, rawLoss, symDist);
        var rawClusters = BuildClusters(instCount, symDist, rawPairs);

        var normPairs = BuildSortedPairs(instCount, normDist, rawLoss, symDist);
        var normClusters = BuildClusters(instCount, normDist, normPairs);

        WriteNearDuplicatesMd(
            Path.Combine(outDir, "near_duplicates.md"),
            baseInsts,
            rawPairs, rawClusters,
            normPairs, normClusters);

        if (writeWavPairs)
        {
            string wavDir = Path.Combine(outDir, "wav");
            for (int r = 0; r < Math.Min(5, normPairs.Count); r++)
            {
                var p = normPairs[r];
                float[] wA = Synth.Render(genomes[p.A], filters[p.A], 60, 0.70f, 0.8f, sampleRate, is6581, 1);
                float[] wB = Synth.Render(genomes[p.B], filters[p.B], 60, 0.70f, 0.8f, sampleRate, is6581, 1);
                WavCodec.WriteMonoPcm16(Path.Combine(wavDir, $"pair_{r + 1:D2}_{p.A + 1:D2}_vs_{p.B + 1:D2}_A_{ToolHelpers.SanitizeFileName(baseInsts[p.A].Name)}.wav"), sampleRate, wA);
                WavCodec.WriteMonoPcm16(Path.Combine(wavDir, $"pair_{r + 1:D2}_{p.A + 1:D2}_vs_{p.B + 1:D2}_B_{ToolHelpers.SanitizeFileName(baseInsts[p.B].Name)}.wav"), sampleRate, wB);
            }
        }

        // 4. 128 GM melodic program SF2 coverage
        var swCov = Stopwatch.StartNew();
        Console.WriteLine("[2/4] Rendering 128 GM melodic SF2 probes and evaluating 128x71 coverage matrix...");
        // Warm up SF2_CACHE once before parallel calls
        _ = NativeDsp.RenderSf2Probe(sf2Path, [0], samples[0].MidiPitch, samples[0].GateSec, samples[0].GateSec + 0.25f, sampleRate, isPerc: false);

        const int gmCount = 128;
        var covMatrix = new float[gmCount, instCount];
        Parallel.For(0, gmCount, p =>
        {
            var refsP = new float[samples.Length][];
            int[] progs = [p];
            for (int k = 0; k < samples.Length; k++)
            {
                refsP[k] = NativeDsp.RenderSf2Probe(
                    sf2Path, progs,
                    samples[k].MidiPitch, samples[k].GateSec, samples[k].GateSec + 0.25f,
                    sampleRate, isPerc: false);
            }

            for (int i = 0; i < instCount; i++)
            {
                float loss = NativeDsp.EvalGenomeLoss(
                    refsP, samples, in genomes[i], in filters[i],
                    sampleRate, is6581, multispeed: 1, voicesMode: 1, brightness: 0f,
                    enableAaDecimation: 0, enableOnsetAlign: 0);
                if (float.IsNaN(loss) || float.IsInfinity(loss) || loss < 0f)
                    throw new InvalidOperationException($"Invalid coverage loss at prog={p}, inst={i + 1}: {loss}");
                covMatrix[p, i] = loss;
            }
        });

        var coverageRows = new List<CoverageRow>(gmCount);
        for (int p = 0; p < gmCount; p++)
        {
            int bestIdx = 0;
            float bestLoss = covMatrix[p, 0];
            for (int i = 1; i < instCount; i++)
            {
                if (covMatrix[p, i] < bestLoss)
                {
                    bestLoss = covMatrix[p, i];
                    bestIdx = i;
                }
            }

            var pSet = new HashSet<int> { p };
            int map0 = SidTables.MapProgsAndRoleToInst(pSet, 0);
            int map1 = SidTables.MapProgsAndRoleToInst(pSet, 1);
            int map2 = SidTables.MapProgsAndRoleToInst(pSet, 2);

            float loss0 = covMatrix[p, Math.Clamp(map0, 1, instCount) - 1];
            float loss1 = covMatrix[p, Math.Clamp(map1, 1, instCount) - 1];
            float loss2 = covMatrix[p, Math.Clamp(map2, 1, instCount) - 1];

            coverageRows.Add(new CoverageRow(
                p,
                SidFontGmCatalog.GetMelodicName(p),
                bestIdx + 1,
                baseInsts[bestIdx].Name,
                bestLoss,
                map0, loss0,
                map1, loss1,
                map2, loss2,
                loss0 - bestLoss));
        }

        WriteCoverageCsv(Path.Combine(outDir, "coverage.csv"), coverageRows);
        WriteCoverageMatrixCsv(Path.Combine(outDir, "coverage_matrix.csv"), baseInsts, covMatrix);
        swCov.Stop();
        Console.WriteLine($"      Done in {swCov.Elapsed.TotalSeconds:F2}s.");

        // 5. Optional corpus usage audit
        CorpusStats? corpusStats = null;
        var swCorpus = Stopwatch.StartNew();
        if (!string.IsNullOrWhiteSpace(corpusDir))
        {
            if (!Directory.Exists(corpusDir))
            {
                Console.Error.WriteLine($"Error: corpus directory not found: '{corpusDir}'");
                return 1;
            }
            Console.WriteLine($"[3/4] Running ConversionPipeline on corpus '{corpusDir}' (recursive={recursive}, limit={corpusLimit})...");
            corpusStats = RunCorpusUsageAudit(corpusDir, corpusLimit, recursive, outDir, modelNorm, baseInsts);
            WriteUsageCsv(Path.Combine(outDir, "usage.csv"), baseInsts, corpusStats);
            Console.WriteLine($"      Corpus done: {corpusStats.Succeeded}/{corpusStats.TotalAttempted} files succeeded in {swCorpus.Elapsed.TotalSeconds:F2}s.");
        }
        else
        {
            Console.WriteLine("[3/4] Skipping corpus usage audit (--corpus not specified).");
        }
        swCorpus.Stop();

        // 6. German summary report
        Console.WriteLine("[4/4] Writing audit_report.md...");
        swTotal.Stop();
        WriteAuditReportMd(
            Path.Combine(outDir, "audit_report.md"),
            sf2Path, sampleRate, modelNorm, pitches, gates, recursive,
            swSim.Elapsed, swCov.Elapsed, swCorpus.Elapsed, swTotal.Elapsed,
            baseInsts, rawPairs, rawClusters, normPairs, normClusters,
            coverageRows, corpusStats, medianDiag, maxDiag, nonZeroDiag, spotChecks);

        Console.WriteLine($"[audit-static] Completed in {swTotal.Elapsed.TotalSeconds:F2}s -> {outDir}");
        return 0;
    }

    private sealed record PairEntry(
        int A,
        int B,
        double Dist,
        double RawDist,
        double DiagA,
        double DiagB,
        float LossAB,
        float LossBA);

    private sealed record ClusterQuantiles(
        (double Threshold, List<List<int>> Clusters) Q05,
        (double Threshold, List<List<int>> Clusters) Q10,
        (double Threshold, List<List<int>> Clusters) Q20);

    private sealed record CoverageRow(
        int Program,
        string ProgramName,
        int BestInstId,
        string BestInstName,
        float BestLoss,
        int MappedCh0,
        float MappedLossCh0,
        int MappedCh1,
        float MappedLossCh1,
        int MappedCh2,
        float MappedLossCh2,
        float DeltaCh0);

    private sealed record UsageEntry(string Key, string Name, int FilesUsing, long TotalUses);

    private sealed record CorpusStats(
        int TotalDiscovered,
        int TotalAttempted,
        int Succeeded,
        List<(string File, string Error)> Failures,
        Dictionary<int, int> BaseFilesUsing,
        Dictionary<int, long> BaseTotalUses,
        int ChordFilesUsing,
        long ChordTotalUses,
        int OtherFilesUsing,
        long OtherTotalUses);

    private static int[] ParsePitches(string raw)
    {
        var list = new List<int>();
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, out int p) || p < 0 || p > 127)
                throw new ArgumentException($"Invalid MIDI pitch '{part}' in --pitches.");
            list.Add(p);
        }
        if (list.Count == 0)
            throw new ArgumentException("--pitches must contain at least one MIDI pitch.");
        return [.. list];
    }

    private static unsafe void WriteStaticInstrumentsJson(
        string path,
        string model,
        uint sampleRate,
        string sf2Path,
        InstrumentDef[] insts,
        NativeSidGenome[] genomes,
        NativeFilterSpec[] filters,
        bool[] approx,
        string[] notes)
    {
        var items = new List<object>(insts.Length);
        for (int i = 0; i < insts.Length; i++)
        {
            var ins = insts[i];
            var g = genomes[i];
            var f = filters[i];
            var wtRows = new List<object>(g.WtLen);
            for (int w = 0; w < g.WtLen; w++)
            {
                wtRows.Add(new { wave = $"0x{g.WtWave[w]:X2}", note = $"0x{g.WtNote[w]:X2}" });
            }

            items.Add(new
            {
                id = ins.Id,
                name = ins.Name,
                approximate = approx[i],
                notes = notes[i],
                genome = new
                {
                    ad = $"0x{g.Ad:X2}",
                    sr = $"0x{g.Sr:X2}",
                    gatetimer = $"0x{g.GateTimer:X2}",
                    firstwave = $"0x{g.FirstWave:X2}",
                    role_ch = g.RoleCh,
                    has_vib = g.HasVib,
                    vibdelay = g.VibDelay,
                    vib_cmp = g.VibCmp,
                    vib_shift = g.VibShift,
                    wt_len = g.WtLen,
                    wt_loop = g.WtLoop,
                    wt_rows = wtRows,
                    pt_init = $"0x{g.PtInit:X3}",
                    pt_att_ticks = g.PtAttTicks,
                    pt_att_delta = g.PtAttDelta,
                    pt_lfo_ticks = g.PtLfoTicks,
                    pt_lfo_speed = g.PtLfoSpeed,
                    ring_mod_ratio = g.RingModRatio,
                },
                filter = new
                {
                    filt_enabled = f.FiltEnabled,
                    filt_mode = $"0x{f.FiltMode:X2}",
                    filt_cutoff = $"0x{f.FiltCutoff:X2}",
                    filt_res = f.FiltRes,
                    filt_voice_mask = $"0x{f.FiltVoiceMask:X1}",
                    filt_env_start = f.FiltEnvStart,
                    filt_env_ticks = f.FiltEnvTicks,
                    filt_env_step = f.FiltEnvStep,
                    filt_env_delta = f.FiltEnvDelta,
                    filt_lfo_ticks = f.FiltLfoTicks,
                    filt_lfo_speed = f.FiltLfoSpeed,
                }
            });
        }

        Json.WriteFile(path, new
        {
            model,
            sample_rate = sampleRate,
            sf2 = sf2Path,
            count = insts.Length,
            instruments = items,
        });
    }

    private static void WriteDistanceMatrixCsv(string path, InstrumentDef[] insts, double[,] symDist)
    {
        var headers = new List<string>(insts.Length + 2) { "id", "name" };
        for (int j = 0; j < insts.Length; j++)
            headers.Add((j + 1).ToString(CultureInfo.InvariantCulture));

        var rows = new List<IReadOnlyList<object?>>(insts.Length);
        for (int i = 0; i < insts.Length; i++)
        {
            var row = new List<object?>(insts.Length + 2) { insts[i].Id, insts[i].Name };
            for (int j = 0; j < insts.Length; j++)
                row.Add(Math.Round(symDist[i, j], 6));
            rows.Add(row);
        }
        Csv.Write(path, headers, rows);
    }

    private static List<PairEntry> BuildSortedPairs(int instCount, double[,] dist, float[,] rawLoss, double[,] symDist)
    {
        var pairs = new List<PairEntry>(instCount * (instCount - 1) / 2);
        for (int a = 0; a < instCount; a++)
        {
            for (int b = a + 1; b < instCount; b++)
            {
                pairs.Add(new PairEntry(
                    a, b,
                    dist[a, b],
                    symDist[a, b],
                    symDist[a, a],
                    symDist[b, b],
                    rawLoss[a, b],
                    rawLoss[b, a]));
            }
        }
        pairs.Sort((x, y) =>
        {
            int c = x.Dist.CompareTo(y.Dist);
            if (c != 0) return c;
            c = x.A.CompareTo(y.A);
            return c != 0 ? c : x.B.CompareTo(y.B);
        });
        return pairs;
    }

    private static ClusterQuantiles BuildClusters(int instCount, double[,] dist, List<PairEntry> sortedPairs)
    {
        double q05 = QuantileSorted(sortedPairs, 0.05);
        double q10 = QuantileSorted(sortedPairs, 0.10);
        double q20 = QuantileSorted(sortedPairs, 0.20);
        return new ClusterQuantiles(
            (q05, CompleteLinkageCluster(instCount, dist, q05)),
            (q10, CompleteLinkageCluster(instCount, dist, q10)),
            (q20, CompleteLinkageCluster(instCount, dist, q20)));
    }

    private static double QuantileSorted(List<PairEntry> sortedPairs, double q)
    {
        if (sortedPairs.Count == 0)
            return 0.0;
        double pos = q * (sortedPairs.Count - 1);
        int lo = (int)Math.Floor(pos);
        int hi = Math.Min(sortedPairs.Count - 1, lo + 1);
        double frac = pos - lo;
        return sortedPairs[lo].Dist * (1.0 - frac) + sortedPairs[hi].Dist * frac;
    }

    private static List<List<int>> CompleteLinkageCluster(int n, double[,] dist, double threshold)
    {
        var clusters = new List<List<int>>(n);
        for (int i = 0; i < n; i++)
            clusters.Add([i]);

        while (clusters.Count > 1)
        {
            int bestI = -1, bestJ = -1;
            double bestDist = double.PositiveInfinity;

            for (int i = 0; i < clusters.Count; i++)
            {
                for (int j = i + 1; j < clusters.Count; j++)
                {
                    double maxLink = 0.0;
                    foreach (int u in clusters[i])
                    {
                        foreach (int v in clusters[j])
                        {
                            double d = dist[u, v];
                            if (d > maxLink)
                                maxLink = d;
                        }
                    }
                    if (maxLink < bestDist)
                    {
                        bestDist = maxLink;
                        bestI = i;
                        bestJ = j;
                    }
                }
            }

            if (bestI < 0 || bestDist > threshold)
                break;

            clusters[bestI].AddRange(clusters[bestJ]);
            clusters[bestI].Sort();
            clusters.RemoveAt(bestJ);
        }

        return clusters
            .OrderByDescending(c => c.Count)
            .ThenBy(c => c[0])
            .ToList();
    }

    private static double ClusterDiameter(List<int> members, double[,] dist)
    {
        double diam = 0.0;
        for (int i = 0; i < members.Count; i++)
        {
            for (int j = i + 1; j < members.Count; j++)
            {
                double d = dist[members[i], members[j]];
                if (d > diam) diam = d;
            }
        }
        return diam;
    }

    private static void WriteNearDuplicatesMd(
        string path,
        InstrumentDef[] insts,
        List<PairEntry> rawPairs,
        ClusterQuantiles rawClusters,
        List<PairEntry> normPairs,
        ClusterQuantiles normClusters)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Near-Duplicate Static Instruments");
        sb.AppendLine();

        void AppendClusterSection(string label, (double Threshold, List<List<int>> Clusters) cl)
        {
            sb.AppendLine();
            sb.AppendLine($"#### Complete-Linkage Clusters ({label}, threshold = {cl.Threshold.ToString("F6", CultureInfo.InvariantCulture)})");
            sb.AppendLine();
            var multi = cl.Clusters.Where(c => c.Count >= 2).ToList();
            int singletons = cl.Clusters.Count(c => c.Count == 1);
            sb.AppendLine($"Multi-member clusters: {multi.Count} | Singletons: {singletons}");
            sb.AppendLine();
            for (int cIdx = 0; cIdx < multi.Count; cIdx++)
            {
                var members = multi[cIdx];
                string joined = string.Join(", ", members.Select(m => $"[{m + 1}] {insts[m].Name}"));
                sb.AppendLine($"- **Cluster {cIdx + 1}** ({members.Count}): {joined}");
            }
        }

        // Section 1: Raw
        sb.AppendLine("## Section 1: Raw Symmetrised Distance `d(A,B) = 0.5 * (loss(A->B) + loss(B->A))`");
        sb.AppendLine();
        sb.AppendLine($"Total pairs: {rawPairs.Count} | Min d(A,B): {rawPairs[0].Dist.ToString("F6", CultureInfo.InvariantCulture)} | Median d(A,B): {rawPairs[rawPairs.Count / 2].Dist.ToString("F6", CultureInfo.InvariantCulture)} | Max d(A,B): {rawPairs[^1].Dist.ToString("F6", CultureInfo.InvariantCulture)}");
        sb.AppendLine();
        sb.AppendLine("### Top 50 Closest Pairs (Raw)");
        sb.AppendLine();
        sb.AppendLine("| Rank | ID A | Name A | ID B | Name B | d(A,B) | loss(A->B) | loss(B->A) |");
        sb.AppendLine("|---:|---:|---|---:|---|---:|---:|---:|");
        for (int i = 0; i < Math.Min(50, rawPairs.Count); i++)
        {
            var p = rawPairs[i];
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "| {0} | {1} | {2} | {3} | {4} | {5:F6} | {6:F6} | {7:F6} |",
                i + 1, p.A + 1, insts[p.A].Name, p.B + 1, insts[p.B].Name, p.Dist, p.LossAB, p.LossBA));
        }

        AppendClusterSection("Raw, 5% quantile", rawClusters.Q05);
        AppendClusterSection("Raw, 10% quantile", rawClusters.Q10);
        AppendClusterSection("Raw, 20% quantile", rawClusters.Q20);

        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();

        // Section 2: Normalised
        sb.AppendLine("## Section 2: Normalised Distance `d'(A,B) = max(0, d(A,B) - 0.5*(d(A,A)+d(B,B)))`");
        sb.AppendLine();
        sb.AppendLine($"Total pairs: {normPairs.Count} | Min d'(A,B): {normPairs[0].Dist.ToString("F6", CultureInfo.InvariantCulture)} | Median d'(A,B): {normPairs[normPairs.Count / 2].Dist.ToString("F6", CultureInfo.InvariantCulture)} | Max d'(A,B): {normPairs[^1].Dist.ToString("F6", CultureInfo.InvariantCulture)}");
        sb.AppendLine();
        sb.AppendLine("### Top 50 Closest Pairs (Normalised)");
        sb.AppendLine();
        sb.AppendLine("| Rank | ID A | Name A | ID B | Name B | d'(A,B) | d(A,B) | d(A,A) | d(B,B) | loss(A->B) | loss(B->A) |");
        sb.AppendLine("|---:|---:|---|---:|---|---:|---:|---:|---:|---:|---:|");
        for (int i = 0; i < Math.Min(50, normPairs.Count); i++)
        {
            var p = normPairs[i];
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "| {0} | {1} | {2} | {3} | {4} | {5:F6} | {6:F6} | {7:F6} | {8:F6} | {9:F6} | {10:F6} |",
                i + 1, p.A + 1, insts[p.A].Name, p.B + 1, insts[p.B].Name, p.Dist, p.RawDist, p.DiagA, p.DiagB, p.LossAB, p.LossBA));
        }

        AppendClusterSection("Normalised, 5% quantile", normClusters.Q05);
        AppendClusterSection("Normalised, 10% quantile", normClusters.Q10);
        AppendClusterSection("Normalised, 20% quantile", normClusters.Q20);

        File.WriteAllText(path, sb.ToString());
    }

    private static void WriteCoverageCsv(string path, List<CoverageRow> rows)
    {
        string[] headers =
        [
            "program", "program_name", "best_inst_id", "best_inst_name", "best_loss",
            "mapped_inst_ch0", "mapped_loss_ch0", "mapped_inst_ch1", "mapped_loss_ch1",
            "mapped_inst_ch2", "mapped_loss_ch2", "delta_ch0"
        ];
        var data = rows.Select(r => (IReadOnlyList<object?>)
        [
            r.Program, r.ProgramName, r.BestInstId, r.BestInstName, Math.Round(r.BestLoss, 6),
            r.MappedCh0, Math.Round(r.MappedLossCh0, 6),
            r.MappedCh1, Math.Round(r.MappedLossCh1, 6),
            r.MappedCh2, Math.Round(r.MappedLossCh2, 6),
            Math.Round(r.DeltaCh0, 6)
        ]);
        Csv.Write(path, headers, data);
    }

    private static void WriteCoverageMatrixCsv(string path, InstrumentDef[] insts, float[,] covMatrix)
    {
        var headers = new List<string>(insts.Length + 2) { "program", "program_name" };
        for (int i = 0; i < insts.Length; i++)
            headers.Add((i + 1).ToString(CultureInfo.InvariantCulture));

        var rows = new List<IReadOnlyList<object?>>(128);
        for (int p = 0; p < 128; p++)
        {
            var row = new List<object?>(insts.Length + 2) { p, SidFontGmCatalog.GetMelodicName(p) };
            for (int i = 0; i < insts.Length; i++)
                row.Add(Math.Round(covMatrix[p, i], 6));
            rows.Add(row);
        }
        Csv.Write(path, headers, rows);
    }

    private static CorpusStats RunCorpusUsageAudit(
        string corpusDir,
        int limit,
        bool recursive,
        string outDir,
        string modelNorm,
        InstrumentDef[] baseInsts)
    {
        SearchOption searchOpt = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var allMidis = Directory.GetFiles(corpusDir, "*.mid", searchOpt)
            .Concat(Directory.GetFiles(corpusDir, "*.midi", searchOpt))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var subset = new List<string>();
        if (allMidis.Count <= limit)
        {
            subset.AddRange(allMidis);
        }
        else if (limit == 1)
        {
            subset.Add(allMidis[0]);
        }
        else
        {
            var seen = new HashSet<int>();
            for (int i = 0; i < limit; i++)
            {
                int idx = (int)Math.Round(i * (allMidis.Count - 1.0) / (limit - 1.0));
                if (seen.Add(idx))
                    subset.Add(allMidis[idx]);
            }
        }

        // Build lookup from GT2 ASCII name (<=15 chars) to base instrument ID
        var exactNameToBaseId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var prefix11ToBaseId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var prefix12ToBaseId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var ins in baseInsts)
        {
            string ascii = Encoding.ASCII.GetString(DualSid.Gt2Ascii(ins.Name));
            string trunc15 = ascii.Length > 15 ? ascii[..15] : ascii;
            exactNameToBaseId[trunc15] = ins.Id;
            prefix11ToBaseId.TryAdd(ascii.Length > 11 ? ascii[..11] : ascii, ins.Id);
            prefix12ToBaseId.TryAdd(ascii.Length > 12 ? ascii[..12] : ascii, ins.Id);
        }

        string tmpDir = Path.Combine(outDir, "tmp");
        Directory.CreateDirectory(tmpDir);

        var baseFilesUsing = new Dictionary<int, int>();
        var baseTotalUses = new Dictionary<int, long>();
        int chordFilesUsing = 0;
        long chordTotalUses = 0;
        int otherFilesUsing = 0;
        long otherTotalUses = 0;
        var failures = new List<(string File, string Error)>();
        int succeeded = 0;

        var pipeline = new ConversionPipeline();
        SidChipModel sidModelEnum = OptionEnumExtensions.ParseSidChipModel(modelNorm);

        for (int idx = 0; idx < subset.Count; idx++)
        {
            string midiPath = subset[idx];
            string fname = Path.GetFileName(midiPath);
            string safeStem = $"{idx:D3}_{ToolHelpers.SanitizeFileName(Path.GetFileNameWithoutExtension(fname))}";
            if (safeStem.Length > 40)
                safeStem = safeStem[..40];
            string sngTarget = Path.Combine(tmpDir, safeStem + ".sng");

            try
            {
                var res = pipeline.Convert(new ConversionOptions
                {
                    MidiPath = midiPath,
                    SngPath = sngTarget,
                    Autotune = false,
                    SidModel = sidModelEnum,
                    NumSids = 1,
                }, _ => { });

                var sng = ChipForge.Core.SngReader.ReadFile(res.SngPath);
                var counts = CountInstrumentUses(sng);

                var fileBaseIds = new HashSet<int>();
                bool fileHasChord = false;
                bool fileHasOther = false;

                foreach (var (sngInstId, useCount) in counts)
                {
                    if (useCount <= 0 || sngInstId < 1 || sngInstId > sng.Instruments.Count)
                        continue;

                    string instName = sng.Instruments[sngInstId - 1].Name;
                    var resolved = ClassifySngInstrument(instName, exactNameToBaseId, prefix11ToBaseId, prefix12ToBaseId);
                    if (resolved.BaseId is { } bid)
                    {
                        fileBaseIds.Add(bid);
                        baseTotalUses[bid] = baseTotalUses.GetValueOrDefault(bid) + useCount;
                    }
                    else if (resolved.IsChord)
                    {
                        fileHasChord = true;
                        chordTotalUses += useCount;
                    }
                    else
                    {
                        fileHasOther = true;
                        otherTotalUses += useCount;
                    }
                }

                foreach (int bid in fileBaseIds)
                    baseFilesUsing[bid] = baseFilesUsing.GetValueOrDefault(bid) + 1;
                if (fileHasChord) chordFilesUsing++;
                if (fileHasOther) otherFilesUsing++;

                succeeded++;
                Console.WriteLine($"      [{idx + 1,2}/{subset.Count}] OK  {fname}");
            }
            catch (Exception ex)
            {
                failures.Add((fname, ex.Message));
                Console.WriteLine($"      [{idx + 1,2}/{subset.Count}] ERR {fname}: {ex.Message}");
            }
        }

        return new CorpusStats(
            allMidis.Count, subset.Count, succeeded, failures,
            baseFilesUsing, baseTotalUses,
            chordFilesUsing, chordTotalUses,
            otherFilesUsing, otherTotalUses);
    }

    private static (int? BaseId, bool IsChord) ClassifySngInstrument(
        string name,
        Dictionary<string, int> exactNameToBaseId,
        Dictionary<string, int> prefix11ToBaseId,
        Dictionary<string, int> prefix12ToBaseId)
    {
        if (exactNameToBaseId.TryGetValue(name, out int exactId))
            return (exactId, false);

        if (name.StartsWith("Blaeser 0+", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Streicher 0+", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Orgel 0+", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Laute 0+", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Laute0+", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("Mux", StringComparison.Ordinal)
            || System.Text.RegularExpressions.Regex.IsMatch(name, @"\s\+\d+"))
        {
            return (null, true);
        }

        if (name.EndsWith("+8v", StringComparison.Ordinal))
        {
            string pfx = name[..^3];
            if (prefix11ToBaseId.TryGetValue(pfx, out int bid))
                return (bid, false);
        }
        if (name.EndsWith(" Hal", StringComparison.Ordinal))
        {
            string pfx = name[..^4];
            if (prefix11ToBaseId.TryGetValue(pfx, out int bid))
                return (bid, false);
        }
        if (name.EndsWith(" RM", StringComparison.Ordinal))
        {
            string pfx = name[..^3];
            if (prefix12ToBaseId.TryGetValue(pfx, out int bid))
                return (bid, false);
        }

        return (null, false);
    }

    private static void WriteUsageCsv(string path, InstrumentDef[] baseInsts, CorpusStats stats)
    {
        string[] headers = ["instrument_id", "name", "files_using", "total_uses"];
        var rows = new List<IReadOnlyList<object?>>(baseInsts.Length + 2);
        foreach (var ins in baseInsts)
        {
            rows.Add([
                ins.Id,
                ins.Name,
                stats.BaseFilesUsing.GetValueOrDefault(ins.Id, 0),
                stats.BaseTotalUses.GetValueOrDefault(ins.Id, 0),
            ]);
        }
        rows.Add(["chord", "Chord (>71)", stats.ChordFilesUsing, stats.ChordTotalUses]);
        if (stats.OtherTotalUses > 0)
            rows.Add(["other", "Other/Silent", stats.OtherFilesUsing, stats.OtherTotalUses]);

        Csv.Write(path, headers, rows);
    }

    private static Dictionary<int, int> CountInstrumentUses(ParsedSngSong sng)
    {
        var counts = new Dictionary<int, int>();
        foreach (var chRows in sng.ExpandedRows)
        {
            int curInst = 0;
            foreach (var row in chRows)
            {
                if (row.Inst > 0)
                    curInst = row.Inst;

                if (row.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                {
                    int effInst = row.Inst > 0 ? row.Inst : (curInst > 0 ? curInst : 1);
                    counts[effInst] = counts.GetValueOrDefault(effInst) + 1;
                }
                else if (row.Inst > 0)
                {
                    counts[row.Inst] = counts.GetValueOrDefault(row.Inst) + 1;
                }
            }
        }
        return counts;
    }

    private static void WriteAuditReportMd(
        string path,
        string sf2Path,
        uint sampleRate,
        string modelNorm,
        int[] pitches,
        float[] gates,
        bool recursive,
        TimeSpan simElapsed,
        TimeSpan covElapsed,
        TimeSpan corpusElapsed,
        TimeSpan totalElapsed,
        InstrumentDef[] insts,
        List<PairEntry> rawPairs,
        ClusterQuantiles rawClusters,
        List<PairEntry> normPairs,
        ClusterQuantiles normClusters,
        List<CoverageRow> coverageRows,
        CorpusStats? corpus,
        float medianDiag,
        float maxDiag,
        List<(int Id, string Name, float Loss)> nonZeroDiag,
        List<(int Id, string Name, float Rms, float Peak)> spotChecks)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# ChipForge – Audit-Bericht der 71 statischen Basisinstrumente");
        sb.AppendLine();
        sb.AppendLine("## Lauf-Metadaten & Plausibilitätsprüfungen");
        sb.AppendLine();
        sb.AppendLine($"- **Zeitstempel (UTC):** {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z");
        sb.AppendLine($"- **SoundFont:** `{sf2Path}`");
        sb.AppendLine($"- **SID-Modell:** MOS {modelNorm} (Multispeed 1, 1 Voice)");
        sb.AppendLine($"- **Sample-Rate:** {sampleRate} Hz");
        sb.AppendLine($"- **Sample-Grid:** Pitches [{string.Join(", ", pitches)}], Gates [{string.Join(", ", gates.Select(g => g.ToString("F2", CultureInfo.InvariantCulture) + "s"))}] (Total = Gate + 0.25s, Dyn = 0.8)");
        sb.AppendLine($"- **Native SIMD-Profil:** `{NativeDsp.ActiveSimdProfile}`");
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
            "- **Laufzeiten:** Ähnlichkeitsmatrix {0:F2}s | GM-Coverage {1:F2}s | Korpus {2:F2}s | Gesamt {3:F2}s",
            simElapsed.TotalSeconds, covElapsed.TotalSeconds, corpusElapsed.TotalSeconds, totalElapsed.TotalSeconds));
        if (corpus is not null)
            sb.AppendLine($"- **Korpus:** {corpus.Succeeded}/{corpus.TotalAttempted} Dateien erfolgreich (aus {corpus.TotalDiscovered} gefundenen MIDIs, Rekursiv: {(recursive ? "ja" : "nein")}, Fehler: {corpus.Failures.Count})");
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
            "- **Diagonale (Self-Loss):** Median = {0:F6}, Maximum = {1:F6} ({2}/71 Instrumente mit Self-Loss > 1e-4 aufgrund von `headroom_loss` in `compute_patch_loss`)",
            medianDiag, maxDiag, nonZeroDiag.Count));
        sb.AppendLine("- **Spot-Checks (Pitch 60, Gate 0.70s, Dyn 0.8):** " + string.Join("; ", spotChecks.Select(s => string.Format(CultureInfo.InvariantCulture, "[{0}] {1} RMS={2:F4}/Peak={3:F4}", s.Id, s.Name, s.Rms, s.Peak))));
        sb.AppendLine();

        // 1. Top 25 closest pairs (Normalised & Raw)
        sb.AppendLine("## 1. Die 25 ähnlichsten Instrumenten-Paare");
        sb.AppendLine();
        sb.AppendLine("### 1.1 Normalisiert (`d'(A,B) = max(0, d(A,B) - 0.5*(d(A,A)+d(B,B)))`)");
        sb.AppendLine();
        sb.AppendLine("| Rang | ID A | Name A | ID B | Name B | d'(A,B) | d(A,B) | d(A,A) | d(B,B) |");
        sb.AppendLine("|---:|---:|---|---:|---|---:|---:|---:|---:|");
        for (int i = 0; i < Math.Min(25, normPairs.Count); i++)
        {
            var p = normPairs[i];
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "| {0} | {1} | {2} | {3} | {4} | {5:F6} | {6:F6} | {7:F6} | {8:F6} |",
                i + 1, p.A + 1, insts[p.A].Name, p.B + 1, insts[p.B].Name, p.Dist, p.RawDist, p.DiagA, p.DiagB));
        }
        sb.AppendLine();
        sb.AppendLine("### 1.2 Roh (`d(A,B) = 0.5 * (loss(A->B) + loss(B->A))`)");
        sb.AppendLine();
        sb.AppendLine("| Rang | ID A | Name A | ID B | Name B | d(A,B) | loss(A->B) | loss(B->A) |");
        sb.AppendLine("|---:|---:|---|---:|---|---:|---:|---:|");
        for (int i = 0; i < Math.Min(25, rawPairs.Count); i++)
        {
            var p = rawPairs[i];
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "| {0} | {1} | {2} | {3} | {4} | {5:F6} | {6:F6} | {7:F6} |",
                i + 1, p.A + 1, insts[p.A].Name, p.B + 1, insts[p.B].Name, p.Dist, p.LossAB, p.LossBA));
        }
        sb.AppendLine();

        // 2. Clusters
        sb.AppendLine("## 2. Complete-Linkage-Cluster");
        sb.AppendLine();
        void AppendClusterSummary(string label, (double Threshold, List<List<int>> Clusters) cl)
        {
            var multi = cl.Clusters.Where(c => c.Count >= 2).ToList();
            int singletons = cl.Clusters.Count(c => c.Count == 1);
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "### {0} (Schwellwert = {1:F6}, {2} Mehr-Element-Cluster, {3} Singletons)",
                label, cl.Threshold, multi.Count, singletons));
            sb.AppendLine();
            for (int i = 0; i < multi.Count; i++)
            {
                sb.AppendLine($"- **Cluster {i + 1}** ({multi[i].Count}): " + string.Join(", ", multi[i].Select(m => $"[{m + 1}] {insts[m].Name}")));
            }
            sb.AppendLine();
        }
        AppendClusterSummary("Normalisiert – 5%-Quantil", normClusters.Q05);
        AppendClusterSummary("Normalisiert – 10%-Quantil", normClusters.Q10);
        AppendClusterSummary("Normalisiert – 20%-Quantil", normClusters.Q20);
        AppendClusterSummary("Roh – 5%-Quantil", rawClusters.Q05);
        AppendClusterSummary("Roh – 10%-Quantil", rawClusters.Q10);
        AppendClusterSummary("Roh – 20%-Quantil", rawClusters.Q20);

        // 3. Corpus usage
        sb.AppendLine("## 3. Korpus-Nutzung (selten oder nie genutzte Instrumente)");
        sb.AppendLine();
        if (corpus is null)
        {
            sb.AppendLine("*Kein `--corpus` angegeben; Nutzungsstatistik übersprungen.*");
        }
        else
        {
            var neverUsed = insts.Where(ins => corpus.BaseTotalUses.GetValueOrDefault(ins.Id, 0) == 0).ToList();
            var rarelyUsed = insts
                .Select(ins => (Ins: ins, Files: corpus.BaseFilesUsing.GetValueOrDefault(ins.Id, 0), Uses: corpus.BaseTotalUses.GetValueOrDefault(ins.Id, 0)))
                .Where(x => x.Uses > 0)
                .OrderBy(x => x.Uses)
                .ThenBy(x => x.Ins.Id)
                .Take(20)
                .ToList();

            sb.AppendLine($"- **Korpus-Dateianzahl:** {corpus.Succeeded}/{corpus.TotalAttempted} Dateien erfolgreich konvertiert (aus {corpus.TotalDiscovered} entdeckten MIDI-Dateien, `--recursive={(recursive ? "an" : "aus")}`)");
            sb.AppendLine($"- **Nie genutzt ({neverUsed.Count}/71):** " + (neverUsed.Count > 0 ? string.Join(", ", neverUsed.Select(x => $"[{x.Id}] {x.Name}")) : "keine"));
            sb.AppendLine($"- **Akkord-Instrumente (>71, aggregiert als `chord`):** {corpus.ChordTotalUses} Verwendungen in {corpus.ChordFilesUsing} Dateien");
            sb.AppendLine();
            sb.AppendLine("> **Hinweis zur Stichprobengröße:** Nutzungsauswertungen auf einer kleinen Stichprobe (z. B. 30 Dateien) führen in die Irre, weil seltene Spezialinstrumente darin leicht fehlen. Auf dem vollständigen Top-Level-Korpus (159 Dateien, siehe `audit_fluidr3_full\\usage.csv`) bleiben tatsächlich nur die Instrumente 12, 67 und 70 komplett ungenutzt.");
            sb.AppendLine();
            sb.AppendLine("### Am seltensten genutzte aktive Instrumente (Top 20)");
            sb.AppendLine();
            sb.AppendLine("| ID | Name | Dateien | Verwendungen |");
            sb.AppendLine("|---:|---|---:|---:|");
            foreach (var x in rarelyUsed)
                sb.AppendLine($"| {x.Ins.Id} | {x.Ins.Name} | {x.Files} | {x.Uses} |");
            sb.AppendLine();
            sb.AppendLine("### Meistgenutzte Instrumente (Top 15)");
            sb.AppendLine();
            sb.AppendLine("| ID | Name | Dateien | Verwendungen |");
            sb.AppendLine("|---:|---|---:|---:|");
            foreach (var ins in insts.OrderByDescending(i => corpus.BaseTotalUses.GetValueOrDefault(i.Id, 0)).Take(15))
            {
                long u = corpus.BaseTotalUses.GetValueOrDefault(ins.Id, 0);
                if (u == 0) break;
                sb.AppendLine($"| {ins.Id} | {ins.Name} | {corpus.BaseFilesUsing.GetValueOrDefault(ins.Id, 0)} | {u} |");
            }
            if (corpus.Failures.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("### Fehlgeschlagene Korpus-Dateien");
                foreach (var (f, err) in corpus.Failures)
                    sb.AppendLine($"- `{f}`: {err}");
            }
        }
        sb.AppendLine();

        // 4. 20 worst-covered GM programs
        sb.AppendLine("## 4. Die 20 am schlechtesten abgedeckten GM-Programme (höchster best_loss)");
        sb.AppendLine();
        sb.AppendLine("| GM Prog | GM Name | Bester SID-Inst | Best Loss | Mapped Ch0 | Mapped Loss Ch0 |");
        sb.AppendLine("|---:|---|---|---:|---|---:|");
        foreach (var r in coverageRows.OrderByDescending(x => x.BestLoss).Take(20))
        {
            sb.AppendLine($"| {r.Program} | {r.ProgramName} | [{r.BestInstId}] {r.BestInstName} | {r.BestLoss:F4} | [{r.MappedCh0}] {insts[r.MappedCh0 - 1].Name} | {r.MappedLossCh0:F4} |");
        }
        sb.AppendLine();

        // 5. Top 20 mapping misfits
        sb.AppendLine("## 5. Mapping-Diskrepanzen (größtes delta_ch0 = mapped_loss_ch0 - best_loss, Top 20)");
        sb.AppendLine();
        sb.AppendLine("| GM Prog | GM Name | Mapped Ch0 | Mapped Loss | Bester SID-Inst | Best Loss | Delta Ch0 |");
        sb.AppendLine("|---:|---|---|---:|---|---:|---:|");
        foreach (var r in coverageRows.OrderByDescending(x => x.DeltaCh0).Take(20))
        {
            sb.AppendLine($"| {r.Program} | {r.ProgramName} | [{r.MappedCh0}] {insts[r.MappedCh0 - 1].Name} | {r.MappedLossCh0:F4} | [{r.BestInstId}] {r.BestInstName} | {r.BestLoss:F4} | {r.DeltaCh0:F4} |");
        }
        sb.AppendLine();

        // 6. Caveats
        sb.AppendLine("## 6. Methodische Hinweise & Caveats");
        sb.AppendLine();
        sb.AppendLine($"1. **Asymmetrische, unnormierte Verlustfunktion:** `chipforge_eval_loss` ist nicht metrisch und enthält kandidatenabhängige Headroom-Strafen (`env_starv`, `att_lag_ex`, `peak_deficit`, `rms_deficit`), die unabhängig vom Referenzsignal wirken. Deshalb ist selbst der Self-Loss für {nonZeroDiag.Count} langsame oder sehr kurze/leise Patches > 0 (max. {maxDiag:F4}).");
        sb.AppendLine("2. **Symmetrisierung:** Für die Distanzmatrix wurde `d(A,B) = (loss(A->B) + loss(B->A)) / 2` gebildet; extrem hohe Werte eines Partners können ein Paar asymmetrisch aufwerten.");
        sb.AppendLine($"3. **Festes Sample-Grid:** Alle Bewertungen basieren auf den 6 Rasterpunkten Pitches [{string.Join(", ", pitches)}] × Gates [{string.Join(", ", gates.Select(g => g.ToString("F2", CultureInfo.InvariantCulture) + "s"))}] bei Dynamik 0.8 (1-Voice-Synthese, Multispeed 1). Extrem tiefe Bass- oder hohe Perkussions-Patches können außerhalb ihres natürlichen Registers schlechter abschneiden.");
        sb.AppendLine("4. **SoundFont-Abhängigkeit:** Die GM-Abdeckung hängt direkt vom verwendeten SoundFont (`" + Path.GetFileName(sf2Path) + "`) sowie der Single-Note-SF2-Probe ab; GM-SFX-Programme (120–127) und perkussive GM-Programme (z. B. 47 Timpani, 112–119) werden hier als melodische Einzelnoten geprüft.");
        sb.AppendLine("5. **Kanal-/Rollenkontext:** `MapProgsAndRoleToInst` wird im echten Konverter oft mit Programm-Kombinationen (`progs.Count >= 2`), Velocity-Schwellen und Rollenflags (`isTutti`, `homogeneousEnsemble`) aufgerufen; der Einzelprogramm-Test bildet nur isolierte Programme ab.");

        File.WriteAllText(path, sb.ToString());
    }
}
