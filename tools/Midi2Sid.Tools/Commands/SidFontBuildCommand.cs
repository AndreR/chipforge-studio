using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Midi2Sid.Core;
using Midi2Sid.Core.SidFont;
using Midi2Sid.Tools.Common;

namespace Midi2Sid.Tools.Commands;

/// <summary>
/// Builds and inspects resumable <c>.sidfont</c> v1 archives (ZIP container with
/// <c>manifest.json</c>, Pareto-pruned <c>bank.json</c>, and <c>visuals.bin</c> thumbnails).
/// </summary>
public static class SidFontBuildCommand
{
    private static readonly Dictionary<string, (int Order, int[] Pitches)> RegisterSpecs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["low"] = (0, [36, 43, 48]),
        ["mid"] = (1, [55, 60, 67]),
        ["high"] = (2, [72, 79, 84]),
    };

    public static int Run(string[] args)
    {
        var swTotal = Stopwatch.StartNew();
        var ap = ArgParser.Parse(args, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "resume", "cross-sid", "compact", "improve", "legato"
        });

        string? outPath = ap.GetString("out");
        if (string.IsNullOrWhiteSpace(outPath))
        {
            Console.Error.WriteLine("Error: --out <file.sidfont> is required.");
            return 1;
        }

        string sf2Path = ap.GetString("sf2", GmBankCommand.DefaultSf2)!;
        if (!File.Exists(sf2Path))
        {
            Console.Error.WriteLine($"Error: SoundFont not found: '{sf2Path}'");
            return 1;
        }

        string modelArg = ap.GetString("model", "8580")!;
        bool is6581 = string.Equals(modelArg, "6581", StringComparison.OrdinalIgnoreCase);
        string modelNorm = is6581 ? "6581" : "8580";

        int multispeed = ap.GetInt("multispeed", 1);
        if (multispeed is not (1 or 2 or 4))
            throw new ArgumentException($"Invalid --multispeed '{multispeed}'. Expected 1|2|4.");

        string? effortArg = ap.GetString("effort");
        AutotuneEffort effort = effortArg is not null ? SearchOptionsPresets.Parse(effortArg) : AutotuneEffort.Normal;
        AutotuneEffortConfig preset = SearchOptionsPresets.Get(effort);
        string effortLabel = effort.ToString().ToLowerInvariant();

        uint sampleRate = ap.GetString("rate") is not null
            ? (uint)Math.Max(8000, ap.GetInt("rate", (int)preset.SampleRateHint))
            : preset.SampleRateHint;

        int iters = ap.GetString("iters") is not null
            ? Math.Max(1, ap.GetInt("iters", (int)preset.Iterations))
            : (int)preset.Iterations;

        int workers = Math.Max(1, ap.GetInt("workers", 1));
        int restarts = Math.Max(1, ap.GetInt("restarts", 1));
        string intraMode = (ap.GetString("intra-threads", "auto")!).ToLowerInvariant();
        if (intraMode is not ("auto" or "0" or "1"))
            throw new ArgumentException($"Invalid --intra-threads '{intraMode}'. Expected auto|0|1.");

        int[] programs = ParsePrograms(ap.GetString("programs", "all")!);
        int[] drumNotes = ParseDrums(ap.GetString("drums", "all")!);
        string[] regs = ParseEnumList(ap.GetString("regs", "low,mid,high")!, RegisterSpecs.Keys, "regs");
        string[] durs = SidFontDurationSpecs.Parse(ap.GetString("durs", "short,long")!);

        string? explicitCoverage = ap.GetString("coverage");
        string seedModeArg = (ap.GetString("seed-mode", "best")!).ToLowerInvariant();
        if (seedModeArg is not ("mapped" or "best" or "both"))
            throw new ArgumentException($"Invalid --seed-mode '{seedModeArg}'. Expected mapped|best|both.");

        string? coveragePath = explicitCoverage ?? GmBankCommand.DefaultCoverageCsv;
        Dictionary<int, (int InstId, float Loss)>? bestStaticMap = null;
        string effectiveSeedMode = seedModeArg;
        if (seedModeArg is "best" or "both")
        {
            if (File.Exists(coveragePath))
            {
                bestStaticMap = CoverageMatrix.LoadBestStaticPerProgram(coveragePath, GmPrograms.BaseInstCount);
            }
            else if (explicitCoverage is not null)
            {
                throw new FileNotFoundException($"Coverage matrix CSV not found: '{coveragePath}'", coveragePath);
            }
            else
            {
                effectiveSeedMode = "mapped";
                Console.WriteLine("[sidfont-build] Default coverage_matrix.csv not found; falling back to --seed-mode mapped.");
            }
        }

        bool improve = ap.HasFlag("improve") || ap.GetString("improve-above") is not null;
        double improveAbove = ap.GetString("improve-above") is not null
            ? Math.Max(0.0, ap.GetDouble("improve-above", 0.0))
            : 0.0;
        int maxRestarts = Math.Max(0, ap.GetInt("max-restarts", 0));
        bool resume = ap.HasFlag("resume") || improve;
        bool crossSid = ap.HasFlag("cross-sid");
        bool compact = ap.HasFlag("compact");
        bool legato = ap.HasFlag("legato");
        double limitMinutes = ap.GetDouble("limit-minutes", 0.0);
        string? progressJsonPath = ap.GetString("progress-json");

        string sf2NameStem = SanitizeId(Path.GetFileNameWithoutExtension(sf2Path));
        string packId = ap.GetString("id") ?? $"gm_{modelNorm}_{sf2NameStem}_{multispeed}x";
        string packName = ap.GetString("name") ?? $"Midi2Sid {Path.GetFileNameWithoutExtension(sf2Path)} (MOS {modelNorm}, {multispeed}x)";
        string author = ap.GetString("author", "Midi2Sid")!;
        string? description = ap.GetString("description");
        string? license = ap.GetString("license", "MIT");

        var (sf2Size, sf2Sha1Mb) = Sf2Probe.ComputeFingerprint(sf2Path);
        uint dspVersion = NativeDsp.midi2sid_dsp_version();
        string nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        var entryMap = new Dictionary<string, SidFontEntry>(StringComparer.Ordinal);
        var visuals = new List<SidFontVisualRecord>();
        string createdUtc = nowUtc;

        if (resume && File.Exists(outPath))
        {
            var existing = SidFontArchive.Load(outPath);
            if (!string.Equals(existing.Manifest.PrimaryChip, modelNorm, StringComparison.OrdinalIgnoreCase)
                || existing.Manifest.Multispeed != multispeed)
            {
                throw new InvalidOperationException(
                    $"Existing archive '{outPath}' mismatch (chip={existing.Manifest.PrimaryChip}, multispeed={existing.Manifest.Multispeed}).");
            }
            createdUtc = string.IsNullOrWhiteSpace(existing.Manifest.CreatedUtc) ? nowUtc : existing.Manifest.CreatedUtc;
            visuals.AddRange(existing.Visuals);
            foreach (var entry in existing.Bank.Entries)
                entryMap[entry.Id] = entry;
            Console.WriteLine($"[sidfont-build] Resuming '{outPath}': {entryMap.Count} entries, {visuals.Count} visuals.");
        }

        var supportedProfiles = new List<List<string>>
        {
            new() { modelNorm },
            new() { modelNorm, modelNorm },
            new() { modelNorm, modelNorm, modelNorm },
        };

        var baseManifest = new SidFontManifest
        {
            FormatVersion = 1,
            Id = packId,
            Name = packName,
            Author = author,
            Version = "1.0.0",
            Description = description ?? $"Pre-tuned {programs.Length} melodic + {drumNotes.Length} drum SidFont from {Path.GetFileName(sf2Path)}",
            License = license,
            CreatedUtc = createdUtc,
            UpdatedUtc = nowUtc,
            Multispeed = multispeed,
            PrimaryChip = modelNorm,
            SupportedChipProfiles = supportedProfiles,
            Engine = new SidFontEngineInfo
            {
                DspVersion = (int)dspVersion,
                LossVersion = "v8.2",
                Effort = effortLabel,
                SampleRate = sampleRate,
                AaDecimation = preset.Options.EnableAaDecimation != 0,
            },
            SourceSf2 = new SidFontSourceSf2Info
            {
                FileName = Path.GetFileName(sf2Path),
                SizeBytes = sf2Size,
                Sha2561mb = sf2Sha1Mb,
            },
        };

        SidFontFile BuildSnapshot()
        {
            var sortedEntries = entryMap.Values
                .OrderBy(e => e.GmProgram ?? (e.GmPercNote.HasValue ? 1000 + e.GmPercNote.Value : 2000))
                .ThenBy(e => e.Id, StringComparer.Ordinal)
                .ToList();

            var manifest = baseManifest with
            {
                UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                Coverage = SidFontArchive.ComputeCoverage(sortedEntries),
            };
            return new SidFontFile
            {
                Manifest = manifest,
                Bank = new SidFontBank { Entries = sortedEntries },
                Visuals = visuals.Select(v => v.Clone()).ToList(),
            };
        }

        var build = SidTables.BuildTablesAndInstruments(new List<List<int>>(), modelNorm, multispeed);
        var sectionFilter = new NativeFilterSpec();

        var melodicWork = new List<MelodicWorkItem>();
        int skipped = 0;

        foreach (int prog in programs)
        {
            string entryId = $"gm:{prog:D3}";
            entryMap.TryGetValue(entryId, out var existingEntry);
            if (existingEntry is { UserLocked: true })
            {
                skipped += regs.Length * durs.Length;
                continue;
            }

            var seedCandidates = new List<SeedCandidate>(2);
            if (effectiveSeedMode is "mapped" or "both")
            {
                int mappedId = Math.Clamp(SidTables.MapProgsAndRoleToInst(new HashSet<int> { prog }, 0), 1, GmPrograms.BaseInstCount);
                var mappedIns = build.Instruments[mappedId - 1];
                var (mappedGenome, _, _, _) = InstrumentGenomes.FromInstrument(mappedIns, build.Tables, multispeed);
                seedCandidates.Add(new SeedCandidate("mapped", mappedId, mappedGenome));
            }
            if (effectiveSeedMode is "best" or "both" && bestStaticMap is not null && bestStaticMap.TryGetValue(prog, out var bestHit))
            {
                var bestIns = build.Instruments[bestHit.InstId - 1];
                var (bestGenome, _, _, _) = InstrumentGenomes.FromInstrument(bestIns, build.Tables, multispeed);
                seedCandidates.Add(new SeedCandidate("best", bestHit.InstId, bestGenome));
            }
            if (seedCandidates.Count == 0)
            {
                int fallbackId = Math.Clamp(SidTables.MapProgsAndRoleToInst(new HashSet<int> { prog }, 0), 1, GmPrograms.BaseInstCount);
                var (fbGenome, _, _, _) = InstrumentGenomes.FromInstrument(build.Instruments[fallbackId - 1], build.Tables, multispeed);
                seedCandidates.Add(new SeedCandidate("mapped", fallbackId, fbGenome));
            }

            foreach (string reg in regs)
            {
                var (regOrder, pitches) = RegisterSpecs[reg];
                foreach (string dur in durs)
                {
                    SidFontCell? existingCell = existingEntry?.Cells.FirstOrDefault(c =>
                        string.Equals(c.Register, reg, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(c.Duration, dur, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(c.Articulation, "retrigger", StringComparison.OrdinalIgnoreCase)
                        && c.Tiers.Count > 0);

                    if (existingCell is not null)
                    {
                        if (!improve)
                        {
                            if (resume)
                            {
                                skipped++;
                                continue;
                            }
                        }
                        else
                        {
                            float oldBest = existingCell.Tiers.Min(t => t.Loss);
                            if (oldBest <= improveAbove || (maxRestarts > 0 && existingCell.TotalRestarts >= maxRestarts))
                            {
                                skipped++;
                                continue;
                            }
                        }
                    }
                    else if ((improve || resume)
                             && existingEntry?.Aliases is { } exAliases
                             && exAliases.TryGetValue(SidFontCellKey.Format(reg, dur, "mid", "retrigger"), out var exAlias))
                    {
                        bool shouldRetryImprove = improve
                            && !string.Equals(exAlias.Reason, "percussive_decay", StringComparison.OrdinalIgnoreCase)
                            && (!exAlias.EvalLoss.HasValue || exAlias.EvalLoss.Value > improveAbove)
                            && (maxRestarts <= 0 || exAlias.TotalRestarts < maxRestarts);
                        if (!shouldRetryImprove)
                        {
                            skipped++;
                            continue;
                        }
                    }

                    var (durOrder, gateSec) = SidFontDurationSpecs.Specs[dur];
                    int prevRestarts = existingCell?.TotalRestarts ?? 0;
                    ulong rawSeed = (ulong)(1364 + prog * 100 + regOrder * 10 + durOrder);
                    ulong baseSeed = SidFontSeedHelper.ComputeSeedForRestartPass(rawSeed, prevRestarts);
                    melodicWork.Add(new MelodicWorkItem(prog, entryId, reg, dur, pitches, gateSec, baseSeed, seedCandidates, existingCell));
                }
            }
        }

        var drumWork = new List<DrumWorkItem>();
        foreach (int note in drumNotes)
        {
            string entryId = $"perc:{note:D2}";
            SidFontCell? existingDrumCell = null;
            if (entryMap.TryGetValue(entryId, out var existingDrum))
            {
                if (existingDrum.UserLocked)
                {
                    skipped++;
                    continue;
                }
                existingDrumCell = existingDrum.Cells.FirstOrDefault(c => c.Tiers.Count > 0);
                if (existingDrumCell is not null)
                {
                    if (!improve)
                    {
                        if (resume)
                        {
                            skipped++;
                            continue;
                        }
                    }
                    else if (existingDrumCell.Tiers.Min(t => t.Loss) <= improveAbove
                             || (maxRestarts > 0 && existingDrumCell.TotalRestarts >= maxRestarts))
                    {
                        skipped++;
                        continue;
                    }
                }
            }
            int prevDrumRestarts = existingDrumCell?.TotalRestarts ?? 0;
            ulong drumSeed = SidFontSeedHelper.ComputeSeedForRestartPass((ulong)(10000 + note * 131), prevDrumRestarts);
            drumWork.Add(new DrumWorkItem(note, entryId, drumSeed, existingDrumCell));
        }

        int totalPending = melodicWork.Count + drumWork.Count;
        int totalRequested = totalPending + skipped;
        byte maxInnerThreads = ResolveIntraThreads(intraMode, totalPending, workers, Environment.ProcessorCount);
        Console.WriteLine($"[sidfont-build] Out={outPath} | Chip={modelNorm} {multispeed}x | Rate={sampleRate}Hz | Effort={effortLabel} ({iters} iters) | Melodic={melodicWork.Count} | Drums={drumWork.Count} | Skipped={skipped} | Workers={workers}");

        if (melodicWork.Count > 0)
            _ = Sf2Probe.Render(sf2Path, [melodicWork[0].Program], melodicWork[0].Pitches[0], melodicWork[0].GateSec, melodicWork[0].GateSec + 0.25f, sampleRate, isPerc: false);
        else if (drumWork.Count > 0)
            _ = Sf2Probe.Render(sf2Path, [0], drumWork[0].Note, 0.14f, 0.32f, sampleRate, isPerc: true);

        var tracker = new SidFontProgressTracker(totalRequested, workers, subProgressReader: ReadWorkerSubProgress);
        if (skipped > 0)
            tracker.MarkSkipped(skipped);

        var workerSlots = new ConcurrentQueue<int>();
        for (int w = 0; w < workers; w++)
            workerSlots.Enqueue(w);
        int fallbackWorkerId = workers;

        int RentWorkerSlot() =>
            workerSlots.TryDequeue(out int id) ? id : Interlocked.Increment(ref fallbackWorkerId) - 1;

        void ReturnWorkerSlot(int id)
        {
            if (id < workers)
                workerSlots.Enqueue(id);
        }

        var progressFileSync = new Lock();
        void WriteProgressJson(SidFontProgressSnapshot snap)
        {
            if (string.IsNullOrWhiteSpace(progressJsonPath))
                return;
            lock (progressFileSync)
            {
                WriteJsonAtomic(progressJsonPath, snap);
            }
        }

        WriteProgressJson(tracker.GetSnapshot());

        using var monitorCts = new CancellationTokenSource();
        Task monitorTask = Task.Run(async () =>
        {
            var jsonInterval = TimeSpan.FromSeconds(2);
            var consoleInterval = TimeSpan.FromSeconds(15);
            var swJson = Stopwatch.StartNew();
            var swConsole = Stopwatch.StartNew();

            while (!monitorCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(500, monitorCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(progressJsonPath) && swJson.Elapsed >= jsonInterval)
                {
                    WriteProgressJson(tracker.GetSnapshot());
                    swJson.Restart();
                }

                if (swConsole.Elapsed >= consoleInterval)
                {
                    var snap = tracker.GetSnapshot();
                    if (snap.ActiveWorkers.Count > 0)
                    {
                        string summary = string.Join(" ", snap.ActiveWorkers.Select(FormatActiveWorker));
                        Console.WriteLine($"Active({snap.ActiveWorkers.Count}): {summary}");
                    }
                    swConsole.Restart();
                }
            }
        }, monitorCts.Token);

        var sync = new object();
        int newlyComputed = 0;
        int stoppedByTimeLimit = 0;

        try
        {
            // 1. Melodic optimization
            Parallel.ForEach(
                melodicWork,
                new ParallelOptions { MaxDegreeOfParallelism = workers },
                item =>
                {
                    if (limitMinutes > 0.0 && swTotal.Elapsed.TotalMinutes >= limitMinutes)
                    {
                        Interlocked.Exchange(ref stoppedByTimeLimit, 1);
                        return;
                    }

                    int workerId = RentWorkerSlot();
                    string label = $"GM{item.Program:D3}[{item.Reg}/{item.Dur}]";
                    try
                    {
                        NativeDsp.midi2sid_set_worker_slot(workerId);
                        tracker.UpdateWorker(workerId, label, SidFontBuildStage.Sf2Probe);
                        int[] progsArr = [item.Program];

                        if (string.Equals(item.Dur, "sustained", StringComparison.OrdinalIgnoreCase))
                        {
                            int sustainedProbePitch = item.Pitches[item.Pitches.Length / 2];
                            float[] probe1s = Sf2Probe.Render(sf2Path, progsArr, sustainedProbePitch, 1.00f, 1.25f, sampleRate, isPerc: false);
                            float sustainRatio = SidFontDurationSpecs.ComputeSustainRatio(probe1s, (int)sampleRate);
                            if (sustainRatio < SidFontDurationSpecs.SustainedMinRatio)
                            {
                                string sustKey = SidFontCellKey.Format(item.Reg, "sustained", "mid", "retrigger");
                                string longKey = SidFontCellKey.Format(item.Reg, "long", "mid", "retrigger");

                                SidFontCell? longCell = null;
                                int prevAliasRestarts = 0;
                                lock (sync)
                                {
                                    if (entryMap.TryGetValue(item.EntryId, out var curEntry))
                                    {
                                        longCell = curEntry.Cells.FirstOrDefault(c =>
                                            string.Equals(c.Register, item.Reg, StringComparison.OrdinalIgnoreCase)
                                            && string.Equals(c.Duration, "long", StringComparison.OrdinalIgnoreCase)
                                            && string.Equals(c.Articulation, "retrigger", StringComparison.OrdinalIgnoreCase)
                                            && c.Tiers.Count > 0);
                                        if (curEntry.Aliases is not null && curEntry.Aliases.TryGetValue(sustKey, out var curAlias))
                                            prevAliasRestarts = curAlias.TotalRestarts;
                                    }
                                }

                                float? sustEvalLoss = null;
                                float? sustDeltaLoss = null;
                                if (longCell is not null)
                                {
                                    SidFontTier? longTier = longCell.Tiers
                                        .Where(t => t.Voices == 1 && t.Layers.Count > 0)
                                        .OrderBy(t => t.Loss)
                                        .FirstOrDefault()
                                        ?? longCell.Tiers.Where(t => t.Layers.Count > 0).OrderBy(t => t.Loss).FirstOrDefault();

                                    if (longTier is not null)
                                    {
                                        float[] probeSust = Sf2Probe.Render(
                                            sf2Path, progsArr, sustainedProbePitch,
                                            item.GateSec, item.GateSec + 0.25f, sampleRate, isPerc: false);
                                        var sustSample = new NativeNoteSample
                                        {
                                            MidiPitch = sustainedProbePitch,
                                            GateSec = item.GateSec,
                                            VelocityDyn = 0.8f,
                                        };
                                        NativeSidGenome longG = longTier.Layers[0].ResolveGenome();
                                        NativeFilterSpec longF = longTier.Layers[0].ResolveFilter();
                                        float rawEval = EvalGenomeLoss(
                                            [probeSust], [sustSample], in longG, in longF,
                                            sampleRate, is6581, multispeed, Math.Max(1, longTier.Voices));
                                        if (float.IsFinite(rawEval))
                                        {
                                            float longBestLoss = longCell.Tiers.Min(t => t.Loss);
                                            sustEvalLoss = rawEval;
                                            sustDeltaLoss = rawEval - longBestLoss;
                                        }
                                    }
                                }

                                var decayAlias = new SidFontCellAlias
                                {
                                    Target = longKey,
                                    Reason = "percussive_decay",
                                    EvalLoss = sustEvalLoss,
                                    DeltaLoss = sustDeltaLoss,
                                    TotalRestarts = prevAliasRestarts,
                                };

                                lock (sync)
                                {
                                    if (!entryMap.TryGetValue(item.EntryId, out var existingEntry))
                                    {
                                        entryMap[item.EntryId] = new SidFontEntry
                                        {
                                            Id = item.EntryId,
                                            Name = SidFontGmCatalog.GetMelodicName(item.Program),
                                            Category = SidFontCategories.ForGmProgram(item.Program),
                                            GmProgram = item.Program,
                                            PreviewPattern = GmPrograms.BassRoleProgs.Contains(item.Program) ? "bass_octave" : "chord_arp",
                                            Cells = [],
                                            Aliases = new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase)
                                            {
                                                [sustKey] = decayAlias,
                                            },
                                        };
                                    }
                                    else
                                    {
                                        var aliasMap = existingEntry.Aliases is not null
                                            ? new Dictionary<string, SidFontCellAlias>(existingEntry.Aliases, StringComparer.OrdinalIgnoreCase)
                                            : new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase);
                                        aliasMap[sustKey] = decayAlias;
                                        entryMap[item.EntryId] = existingEntry with { Aliases = aliasMap };
                                    }

                                    SidFontArchive.Save(outPath, BuildSnapshot());
                                    Interlocked.Increment(ref skipped);
                                    string lossDesc = sustEvalLoss.HasValue
                                        ? string.Create(CultureInfo.InvariantCulture, $" eval={sustEvalLoss.Value:F4} d={sustDeltaLoss!.Value:+0.0000;-0.0000;0.0000}")
                                        : "";
                                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                                        "  [skip-sustained] {0} ({1}) sustain_ratio={2:F3} < {3:F2} -> alias {4}{5}",
                                        label, SidFontGmCatalog.GetMelodicName(item.Program), sustainRatio, SidFontDurationSpecs.SustainedMinRatio, longKey, lossDesc));
                                }

                                tracker.UpdateWorker(workerId, label, SidFontBuildStage.Skipped);
                                tracker.MarkSkipped(1);
                                WriteProgressJson(tracker.GetSnapshot());
                                return;
                            }
                        }

                        float totalSec = item.GateSec + 0.25f;
                        var samples = new NativeNoteSample[item.Pitches.Length];
                        var refs = new float[item.Pitches.Length][];
                        for (int k = 0; k < item.Pitches.Length; k++)
                        {
                            samples[k] = new NativeNoteSample
                            {
                                MidiPitch = item.Pitches[k],
                                GateSec = item.GateSec,
                                VelocityDyn = 0.8f,
                            };
                            refs[k] = Sf2Probe.Render(sf2Path, progsArr, item.Pitches[k], item.GateSec, totalSec, sampleRate, isPerc: false);
                        }

                        SidFontVisualRecord visualRec = SidFontVisuals.ComputeVisualRecord(refs[refs.Length / 2], (int)sampleRate);

                        bool hasBest = false;
                        NativeSidGenome bestGenome = default;
                        float bestLoss = float.PositiveInfinity;

                        var searchOpts = preset.Options;
                        searchOpts.MaxInnerThreads = maxInnerThreads;
                        if (restarts > 1)
                        {
                            searchOpts.Restarts = (byte)Math.Clamp(restarts, 1, 24);
                            searchOpts.ParallelRestarts = 1;
                        }
                        int effectiveRestarts = Math.Max(1, (int)searchOpts.Restarts);

                        tracker.UpdateWorker(workerId, label, SidFontBuildStage.Search1v);
                        foreach (var sc in item.SeedCandidates)
                        {
                            ulong taskSeed = item.BaseSeed;
                            var (candGenome, _, candLoss) = Optimizer.OptimizeInstrumentEx(
                                refs, samples, sc.SeedGenome, sectionFilter,
                                (uint)iters, taskSeed, sampleRate, is6581,
                                in searchOpts, multispeed: multispeed, voicesMode: 1, brightness: 0f);
                            if (!hasBest || candLoss < bestLoss)
                            {
                                hasBest = true;
                                bestGenome = candGenome;
                                bestLoss = candLoss;
                                tracker.UpdateWorker(workerId, label, SidFontBuildStage.Search1v, bestLoss);
                            }
                        }

                        var candidates = new List<SidFontTier>(6);
                        var dryLayer = SidFontLayer.FromNative(in bestGenome, in sectionFilter, modelNorm);
                        var dryCost = dryLayer.ComputeTableCost();
                        candidates.Add(new SidFontTier
                        {
                            Kind = SidFontTierKinds.Dry1v,
                            Voices = 1,
                            Chips = [modelNorm],
                            NeedsFilter = false,
                            Loss = bestLoss,
                            TableCost = dryCost,
                            Layers = [dryLayer],
                        });

                        if (compact && (dryCost.WtRows > 2 || dryCost.WtRows > 4))
                        {
                            tracker.UpdateWorker(workerId, label, SidFontBuildStage.Compact, bestLoss);
                            if (dryCost.WtRows > 2)
                            {
                                var minOpts = searchOpts;
                                minOpts.MaxWtRows = 2;
                                var minSeed = TruncateGenomeWt(bestGenome, 2);
                                var (minG, _, minLoss) = Optimizer.OptimizeInstrumentEx(
                                    refs, samples, minSeed, sectionFilter,
                                    (uint)Math.Max(60, iters / 2), item.BaseSeed + 17, sampleRate, is6581,
                                    in minOpts, multispeed: multispeed, voicesMode: 1, brightness: 0f);
                                var minLayer = SidFontLayer.FromNative(in minG, in sectionFilter, modelNorm);
                                var minCost = minLayer.ComputeTableCost();
                                if (minCost.WtRows <= 2)
                                {
                                    candidates.Add(new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Minimal,
                                        Voices = 1,
                                        Chips = [modelNorm],
                                        NeedsFilter = false,
                                        Loss = minLoss,
                                        TableCost = minCost,
                                        Layers = [minLayer],
                                    });
                                }
                            }
                            if (dryCost.WtRows > 4)
                            {
                                var cmpOpts = searchOpts;
                                cmpOpts.MaxWtRows = 4;
                                var cmpSeed = TruncateGenomeWt(bestGenome, 4);
                                var (cmpG, _, cmpLoss) = Optimizer.OptimizeInstrumentEx(
                                    refs, samples, cmpSeed, sectionFilter,
                                    (uint)Math.Max(80, iters / 2), item.BaseSeed + 31, sampleRate, is6581,
                                    in cmpOpts, multispeed: multispeed, voicesMode: 1, brightness: 0f);
                                var cmpLayer = SidFontLayer.FromNative(in cmpG, in sectionFilter, modelNorm);
                                var cmpCost = cmpLayer.ComputeTableCost();
                                if (cmpCost.WtRows <= 4)
                                {
                                    candidates.Add(new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Compact,
                                        Voices = 1,
                                        Chips = [modelNorm],
                                        NeedsFilter = false,
                                        Loss = cmpLoss,
                                        TableCost = cmpCost,
                                        Layers = [cmpLayer],
                                    });
                                }
                            }
                        }

                        NativeSidGenome winner1vG = bestGenome;
                        NativeFilterSpec winner1vF = sectionFilter;
                        float currentBest = bestLoss;

                        if (effort is not AutotuneEffort.Fast)
                        {
                            tracker.UpdateWorker(workerId, label, SidFontBuildStage.FilterGrid, currentBest);
                            var varRes = Optimizer.RefineInstrumentVariantsEx(
                                refs, samples, bestGenome, sampleRate, is6581, in searchOpts,
                                multispeed: multispeed, brightness: 0f);

                            if (varRes.HasFiltered1v != 0)
                            {
                                winner1vG = varRes.Filtered1vGenome;
                                winner1vF = varRes.Filtered1vFilter;
                                currentBest = Math.Min(currentBest, varRes.Filtered1vLoss);
                                var fLayer = SidFontLayer.FromNative(in winner1vG, in winner1vF, modelNorm);
                                candidates.Add(new SidFontTier
                                {
                                    Kind = SidFontTierKinds.Filtered1v,
                                    Voices = 1,
                                    Chips = [modelNorm],
                                    NeedsFilter = winner1vF.FiltEnabled != 0,
                                    Loss = varRes.Filtered1vLoss,
                                    TableCost = fLayer.ComputeTableCost(),
                                    Layers = [fLayer],
                                });
                            }
                            if (varRes.Has2v != 0 || varRes.Has3v != 0)
                            {
                                tracker.UpdateWorker(workerId, label, SidFontBuildStage.SameChipMultiVoice, currentBest);
                            }
                            if (varRes.Has2v != 0)
                            {
                                currentBest = Math.Min(currentBest, varRes.V2Loss);
                                var l2 = SidFontLayer.FromNative(in varRes.V2Genome, in varRes.V2Filter, modelNorm);
                                candidates.Add(new SidFontTier
                                {
                                    Kind = SidFontTierKinds.SameChip2v,
                                    Voices = 2,
                                    Chips = [modelNorm],
                                    NeedsFilter = varRes.V2Filter.FiltEnabled != 0,
                                    Loss = varRes.V2Loss,
                                    TableCost = l2.ComputeTableCost(),
                                    Layers = [l2],
                                });
                            }
                            if (varRes.Has3v != 0)
                            {
                                currentBest = Math.Min(currentBest, varRes.V3Loss);
                                var l3 = SidFontLayer.FromNative(in varRes.V3Genome, in varRes.V3Filter, modelNorm);
                                candidates.Add(new SidFontTier
                                {
                                    Kind = SidFontTierKinds.SameChip3v,
                                    Voices = 3,
                                    Chips = [modelNorm],
                                    NeedsFilter = varRes.V3Filter.FiltEnabled != 0,
                                    Loss = varRes.V3Loss,
                                    TableCost = l3.ComputeTableCost(),
                                    Layers = [l3],
                                });
                            }
                        }

                        if (crossSid)
                        {
                            tracker.UpdateWorker(workerId, label, SidFontBuildStage.CrossSid, currentBest);
                            var crossRes = Optimizer.RefineCrossSidVariantsEx(
                                refs, samples, winner1vG, winner1vF, sampleRate, is6581, in searchOpts,
                                multispeed: multispeed, brightness: 0f);

                            if (crossRes.HasCross2v != 0)
                            {
                                currentBest = Math.Min(currentBest, crossRes.Cross2vLoss);
                                var cl0 = SidFontLayer.FromNative(in crossRes.Cross2vGenome0, in crossRes.Cross2vFilter0, modelNorm, crossRes.Cross2vDetuneCents0, crossRes.Cross2vLayerVol0);
                                var cl1 = SidFontLayer.FromNative(in crossRes.Cross2vGenome1, in crossRes.Cross2vFilter1, modelNorm, crossRes.Cross2vDetuneCents1, crossRes.Cross2vLayerVol1);
                                candidates.Add(new SidFontTier
                                {
                                    Kind = SidFontTierKinds.CrossSid2v,
                                    Voices = 2,
                                    Chips = [modelNorm, modelNorm],
                                    NeedsFilter = crossRes.Cross2vFilter0.FiltEnabled != 0 || crossRes.Cross2vFilter1.FiltEnabled != 0,
                                    Loss = crossRes.Cross2vLoss,
                                    TableCost = CombineTableCost(cl0.ComputeTableCost(), cl1.ComputeTableCost()),
                                    Layers = [cl0, cl1],
                                });
                            }
                            if (crossRes.HasCross3v != 0)
                            {
                                currentBest = Math.Min(currentBest, crossRes.Cross3vLoss);
                                var cl0 = SidFontLayer.FromNative(in crossRes.Cross3vGenome0, in crossRes.Cross3vFilter0, modelNorm, crossRes.Cross3vDetuneCents0, crossRes.Cross3vLayerVol0);
                                var cl1 = SidFontLayer.FromNative(in crossRes.Cross3vGenome1, in crossRes.Cross3vFilter1, modelNorm, crossRes.Cross3vDetuneCents1, crossRes.Cross3vLayerVol1);
                                var cl2 = SidFontLayer.FromNative(in crossRes.Cross3vGenome2, in crossRes.Cross3vFilter2, modelNorm, crossRes.Cross3vDetuneCents2, crossRes.Cross3vLayerVol2);
                                candidates.Add(new SidFontTier
                                {
                                    Kind = SidFontTierKinds.CrossSid3v,
                                    Voices = 3,
                                    Chips = [modelNorm, modelNorm, modelNorm],
                                    NeedsFilter = crossRes.Cross3vFilter0.FiltEnabled != 0 || crossRes.Cross3vFilter1.FiltEnabled != 0 || crossRes.Cross3vFilter2.FiltEnabled != 0,
                                    Loss = crossRes.Cross3vLoss,
                                    TableCost = CombineTableCost(cl0.ComputeTableCost(), cl1.ComputeTableCost(), cl2.ComputeTableCost()),
                                    Layers = [cl0, cl1, cl2],
                                });
                            }
                        }

                        if (improve && item.ExistingCell is not null)
                        {
                            candidates.AddRange(item.ExistingCell.Tiers);
                        }

                        int centerIdx = refs.Length / 2;
                        float[] centerRef = refs[centerIdx];
                        int centerPitch = item.Pitches[centerIdx];
                        bool aaDecimation = preset.Options.EnableAaDecimation != 0;

                        List<SidFontTier> pruned = SidFontArchive.ParetoPruneTiers(candidates)
                            .Select(t =>
                            {
                                if (t.LoudnessDb.HasValue)
                                    return t;
                                float[] tWav = RenderTierMonoForLoudness(
                                    t, centerPitch, item.GateSec, 0.8f,
                                    multispeed, sampleRate, is6581, aaDecimation);
                                return t with { LoudnessDb = SidFontVisuals.ComputeGainDb(centerRef, tWav) };
                            })
                            .ToList();
                        SidFontTier bestTier = pruned.OrderBy(t => t.Loss).First();
                        float prunedBestLoss = bestTier.Loss;
                        string tierKinds = string.Join(",", pruned.Select(t => t.Kind));
                        int cumulativeRestarts = (item.ExistingCell?.TotalRestarts ?? 0) + effectiveRestarts;
                        float cellLoudnessDb = bestTier.LoudnessDb ?? 0f;

                        SidFontTier? legatoTier = null;
                        float legatoLoudnessDb = 0f;
                        bool legatoIdentical = false;
                        float? legatoIdenticalEvalLoss = null;
                        if (legato)
                        {
                            NativeNoteSample centerSample = samples[centerIdx];
                            int legatoRc;
                            NativeSidGenome legatoGenome;
                            unsafe
                            {
                                fixed (float* pCenter = centerRef)
                                {
                                    legatoRc = NativeDsp.midi2sid_refine_legato_retrigger(
                                        pCenter,
                                        (nuint)centerRef.Length,
                                        in centerSample,
                                        in winner1vG,
                                        in winner1vF,
                                        sampleRate,
                                        is6581 ? (byte)1 : (byte)0,
                                        multispeed,
                                        0f,
                                        out legatoGenome);
                                }
                            }

                            if (legatoRc == 0)
                            {
                                if (!GenomesEqual(in winner1vG, in legatoGenome))
                                {
                                    float legatoLoss = EvalGenomeLoss(
                                        refs, samples, in legatoGenome, in winner1vF,
                                        sampleRate, is6581, multispeed);
                                    var legLayer = SidFontLayer.FromNative(in legatoGenome, in winner1vF, modelNorm);
                                    bool legFiltered = winner1vF.FiltEnabled != 0;
                                    var rawLegTier = new SidFontTier
                                    {
                                        Kind = legFiltered ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v,
                                        Voices = 1,
                                        Chips = [modelNorm],
                                        NeedsFilter = legFiltered,
                                        Loss = float.IsFinite(legatoLoss) ? legatoLoss : currentBest,
                                        TableCost = legLayer.ComputeTableCost(),
                                        Layers = [legLayer],
                                    };
                                    float[] legSidWav = RenderTierMonoForLoudness(
                                        rawLegTier, centerPitch, item.GateSec, 0.8f,
                                        multispeed, sampleRate, is6581, aaDecimation);
                                    legatoLoudnessDb = SidFontVisuals.ComputeGainDb(centerRef, legSidWav);
                                    legatoTier = rawLegTier with { LoudnessDb = legatoLoudnessDb };
                                }
                                else
                                {
                                    legatoIdentical = true;
                                    float evalRetrig = EvalGenomeLoss(
                                        [centerRef], [centerSample], in winner1vG, in winner1vF,
                                        sampleRate, is6581, multispeed);
                                    legatoIdenticalEvalLoss = float.IsFinite(evalRetrig) ? evalRetrig : currentBest;
                                }
                            }
                        }

                        string improveNote = "";
                        if (improve && item.ExistingCell is not null)
                        {
                            float oldBest = item.ExistingCell.Tiers.Min(t => t.Loss);
                            improveNote = prunedBestLoss < oldBest - 1e-4f
                                ? $" [improved {oldBest:F4}->{prunedBestLoss:F4}]"
                                : $" [kept {oldBest:F4}]";
                        }

                        lock (sync)
                        {
                            int visualId;
                            if (item.ExistingCell?.VisualId is int exVis && exVis >= 0 && exVis < visuals.Count)
                            {
                                visualId = exVis;
                                visuals[visualId] = visualRec;
                            }
                            else
                            {
                                visualId = visuals.Count;
                                visuals.Add(visualRec);
                            }

                            var newCell = new SidFontCell
                            {
                                Register = item.Reg,
                                Duration = item.Dur,
                                VelocityBand = "mid",
                                Articulation = "retrigger",
                                LoudnessDb = cellLoudnessDb,
                                VisualId = visualId,
                                TotalRestarts = cumulativeRestarts,
                                Effort = effortLabel,
                                Tiers = pruned,
                            };

                            SidFontCell? legatoCell = legatoTier is null
                                ? null
                                : new SidFontCell
                                {
                                    Register = item.Reg,
                                    Duration = item.Dur,
                                    VelocityBand = "mid",
                                    Articulation = "legato",
                                    LoudnessDb = legatoLoudnessDb,
                                    VisualId = visualId,
                                    TotalRestarts = cumulativeRestarts,
                                    Effort = effortLabel,
                                    Tiers = [legatoTier],
                                };

                            string retriggerKey = SidFontCellKey.Format(item.Reg, item.Dur, "mid", "retrigger");
                            string legatoKey = SidFontCellKey.Format(item.Reg, item.Dur, "mid", "legato");

                            if (!entryMap.TryGetValue(item.EntryId, out var entry))
                            {
                                var initialCells = new List<SidFontCell>(legatoCell is null ? 1 : 2) { newCell };
                                if (legatoCell is not null)
                                    initialCells.Add(legatoCell);

                                Dictionary<string, SidFontCellAlias>? initAliases = null;
                                if (legatoIdentical)
                                {
                                    initAliases = new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase)
                                    {
                                        [legatoKey] = new SidFontCellAlias
                                        {
                                            Target = retriggerKey,
                                            Reason = "legato_identical",
                                            EvalLoss = legatoIdenticalEvalLoss,
                                            DeltaLoss = 0f,
                                            TotalRestarts = 0,
                                        },
                                    };
                                }

                                entry = new SidFontEntry
                                {
                                    Id = item.EntryId,
                                    Name = SidFontGmCatalog.GetMelodicName(item.Program),
                                    Category = SidFontCategories.ForGmProgram(item.Program),
                                    GmProgram = item.Program,
                                    PreviewPattern = GmPrograms.BassRoleProgs.Contains(item.Program) ? "bass_octave" : "chord_arp",
                                    Cells = initialCells,
                                    Aliases = initAliases,
                                };
                            }
                            else
                            {
                                var updatedCells = entry.Cells
                                    .Where(c =>
                                        !(string.Equals(c.Register, item.Reg, StringComparison.OrdinalIgnoreCase)
                                          && string.Equals(c.Duration, item.Dur, StringComparison.OrdinalIgnoreCase)
                                          && (string.Equals(c.Articulation, "retrigger", StringComparison.OrdinalIgnoreCase)
                                              || ((legatoCell is not null || legatoIdentical) && string.Equals(c.Articulation, "legato", StringComparison.OrdinalIgnoreCase)))))
                                    .ToList();
                                updatedCells.Add(newCell);
                                if (legatoCell is not null)
                                    updatedCells.Add(legatoCell);

                                var aliasMap = entry.Aliases is not null
                                    ? new Dictionary<string, SidFontCellAlias>(entry.Aliases, StringComparer.OrdinalIgnoreCase)
                                    : new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase);

                                aliasMap.Remove(retriggerKey);
                                if (legatoCell is not null)
                                    aliasMap.Remove(legatoKey);
                                else if (legatoIdentical)
                                {
                                    int prevLegRestarts = aliasMap.TryGetValue(legatoKey, out var prevLegAlias) ? prevLegAlias.TotalRestarts : 0;
                                    aliasMap[legatoKey] = new SidFontCellAlias
                                    {
                                        Target = retriggerKey,
                                        Reason = "legato_identical",
                                        EvalLoss = legatoIdenticalEvalLoss,
                                        DeltaLoss = 0f,
                                        TotalRestarts = prevLegRestarts,
                                    };
                                }

                                entry = entry with
                                {
                                    Cells = updatedCells,
                                    Aliases = aliasMap.Count > 0 ? aliasMap : null,
                                };
                            }

                            entryMap[item.EntryId] = entry;
                            newlyComputed++;
                            SidFontArchive.Save(outPath, BuildSnapshot());

                            var snap = tracker.MarkCompleted(workerId, label, prunedBestLoss);
                            WriteProgressJson(snap);
                            string legatoTag = legatoCell is not null ? "+legato" : "";
                            PrintCompletedLine(snap, $"{label} ({entry.Name}){improveNote}{legatoTag}", prunedBestLoss, tierKinds);
                        }
                    }
                    finally
                    {
                        NativeDsp.midi2sid_set_worker_slot(-1);
                        ReturnWorkerSlot(workerId);
                    }
                });

            // 2. Percussion optimization
            if (stoppedByTimeLimit == 0 && drumWork.Count > 0)
            {
                Parallel.ForEach(
                    drumWork,
                    new ParallelOptions { MaxDegreeOfParallelism = workers },
                    item =>
                    {
                        if (limitMinutes > 0.0 && swTotal.Elapsed.TotalMinutes >= limitMinutes)
                        {
                            Interlocked.Exchange(ref stoppedByTimeLimit, 1);
                            return;
                        }

                        int workerId = RentWorkerSlot();
                        string label = $"PERC{item.Note:D2}";
                        try
                        {
                            NativeDsp.midi2sid_set_worker_slot(workerId);
                            tracker.UpdateWorker(workerId, label, SidFontBuildStage.Sf2Probe);
                            float[] wav = Sf2Probe.Render(sf2Path, [0], item.Note, 0.14f, 0.32f, sampleRate, isPerc: true);
                            SidFontVisualRecord visualRec = SidFontVisuals.ComputeVisualRecord(wav, (int)sampleRate);

                            var sample = new NativeNoteSample { MidiPitch = item.Note, GateSec = 0.14f, VelocityDyn = 1.0f };
                            NativeSidGenome seedP = CreateDrumSeedGenome();

                            tracker.UpdateWorker(workerId, label, SidFontBuildStage.DrumOptimize);
                            NativeSidGenome bestDrum;
                            float bestDrumLoss;
                            unsafe
                            {
                                fixed (float* pWav = wav)
                                {
                                    int rc = NativeDsp.midi2sid_optimize_drum(
                                        pWav, (nuint)wav.Length, in sample, in seedP,
                                        (uint)Math.Clamp(iters, 60, 400),
                                        item.BaseSeed,
                                        sampleRate, is6581 ? (byte)1 : (byte)0, multispeed,
                                        out bestDrum, out _, out bestDrumLoss);

                                    if (rc != 0)
                                        throw new InvalidOperationException($"midi2sid_optimize_drum failed for note {item.Note} with code {rc}.");
                                }
                            }

                            var noFilt = new NativeFilterSpec();
                            var layer = SidFontLayer.FromNative(in bestDrum, in noFilt, modelNorm);
                            var drumCandidates = new List<SidFontTier>(2)
                            {
                                new SidFontTier
                                {
                                    Kind = SidFontTierKinds.Dry1v,
                                    Voices = 1,
                                    Chips = [modelNorm],
                                    NeedsFilter = false,
                                    Loss = bestDrumLoss,
                                    TableCost = layer.ComputeTableCost(),
                                    Layers = [layer],
                                }
                            };
                            if (improve && item.ExistingCell is not null)
                                drumCandidates.AddRange(item.ExistingCell.Tiers);

                            bool drumAaDecimation = preset.Options.EnableAaDecimation != 0;
                            List<SidFontTier> drumPruned = SidFontArchive.ParetoPruneTiers(drumCandidates)
                                .Select(t =>
                                {
                                    if (t.LoudnessDb.HasValue)
                                        return t;
                                    float[] tWav = RenderTierMonoForLoudness(
                                        t, item.Note, 0.14f, 1.0f,
                                        multispeed, sampleRate, is6581, drumAaDecimation);
                                    return t with { LoudnessDb = SidFontVisuals.ComputeGainDb(wav, tWav) };
                                })
                                .ToList();
                            SidFontTier drumBestTier = drumPruned.OrderBy(t => t.Loss).First();
                            float drumPrunedBest = drumBestTier.Loss;
                            int drumRestarts = (item.ExistingCell?.TotalRestarts ?? 0) + 1;
                            float drumLoudnessDb = drumBestTier.LoudnessDb ?? 0f;

                            lock (sync)
                            {
                                int visualId;
                                if (item.ExistingCell?.VisualId is int exVis && exVis >= 0 && exVis < visuals.Count)
                                {
                                    visualId = exVis;
                                    visuals[visualId] = visualRec;
                                }
                                else
                                {
                                    visualId = visuals.Count;
                                    visuals.Add(visualRec);
                                }

                                var entry = new SidFontEntry
                                {
                                    Id = item.EntryId,
                                    Name = SidFontGmCatalog.GetPercussionName(item.Note),
                                    Category = SidFontCategories.Drums,
                                    GmPercNote = item.Note,
                                    PreviewPattern = "drum_beat",
                                    Cells =
                                    [
                                        new SidFontCell
                                        {
                                            Register = "any",
                                            Duration = "short",
                                            VelocityBand = "mid",
                                            Articulation = "retrigger",
                                            LoudnessDb = drumLoudnessDb,
                                            VisualId = visualId,
                                            TotalRestarts = drumRestarts,
                                            Effort = effortLabel,
                                            Tiers = drumPruned,
                                        }
                                    ],
                                };

                                entryMap[item.EntryId] = entry;
                                newlyComputed++;
                                SidFontArchive.Save(outPath, BuildSnapshot());

                                var snap = tracker.MarkCompleted(workerId, label, drumPrunedBest);
                                WriteProgressJson(snap);
                                PrintCompletedLine(snap, $"{label} ({entry.Name})", drumPrunedBest, SidFontTierKinds.Dry1v);
                            }
                        }
                        finally
                        {
                            NativeDsp.midi2sid_set_worker_slot(-1);
                            ReturnWorkerSlot(workerId);
                        }
                    });
            }
        }
        finally
        {
            monitorCts.Cancel();
            try
            {
                monitorTask.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
            }
        }

        WriteProgressJson(tracker.GetSnapshot());

        if (!File.Exists(outPath))
            SidFontArchive.Save(outPath, BuildSnapshot());

        swTotal.Stop();
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "[sidfont-build] Done in {0:F2}s: computed={1}, skipped={2}, entries={3}, visuals={4} -> {5}",
            swTotal.Elapsed.TotalSeconds, newlyComputed, skipped, entryMap.Count, visuals.Count, outPath));
        return 0;
    }

    public static int RunInfo(string[] args)
    {
        var ap = ArgParser.Parse(args);
        string? path = ap.Positional.FirstOrDefault() ?? ap.GetString("in") ?? ap.GetString("file");
        if (string.IsNullOrWhiteSpace(path))
        {
            Console.Error.WriteLine("Error: <file.sidfont> is required.");
            return 1;
        }
        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"Error: File not found: '{path}'");
            return 1;
        }

        var sw = Stopwatch.StartNew();
        SidFontFile file = SidFontArchive.Load(path);
        sw.Stop();

        var m = file.Manifest;
        var cov = m.Coverage ?? SidFontArchive.ComputeCoverage(file.Bank.Entries);
        long sizeBytes = new FileInfo(path).Length;

        int totalCells = file.Bank.Entries.Sum(e => e.Cells.Count);
        int totalTiers = file.Bank.Entries.Sum(e => e.Cells.Sum(c => c.Tiers.Count));

        Console.WriteLine($"SidFont Info: {Path.GetFileName(path)} ({sizeBytes:N0} bytes, loaded in {sw.Elapsed.TotalMilliseconds:F1} ms)");
        Console.WriteLine($"  ID / Name     : {m.Id} | {m.Name}");
        Console.WriteLine($"  Author / Ver  : {m.Author} | v{m.Version} (format v{m.FormatVersion})");
        Console.WriteLine($"  Chip / Speed  : MOS {m.PrimaryChip} | {m.Multispeed}x");
        if (m.SupportedChipProfiles.Count > 0)
            Console.WriteLine($"  Profiles      : {string.Join(", ", m.SupportedChipProfiles.Select(p => "[" + string.Join("+", p) + "]"))}");
        if (m.Engine is { } eng)
            Console.WriteLine($"  Engine        : DSP v{eng.DspVersion}, loss={eng.LossVersion}, effort={eng.Effort}, rate={eng.SampleRate}Hz, aa={eng.AaDecimation}");
        if (m.SourceSf2 is { } sf2)
            Console.WriteLine($"  Source SF2    : {sf2.FileName} ({sf2.SizeBytes:N0} bytes)");
        Console.WriteLine($"  Updated UTC   : {m.UpdatedUtc}");
        Console.WriteLine($"  Coverage      : melodic={cov.MelodicEntries}, percussion={cov.PercussionEntries}, custom={cov.CustomEntries}, entries={file.Bank.Entries.Count}, cells={totalCells}, tiers={totalTiers}, visuals={file.Visuals.Count}");
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "  Median Loss   : 1v={0}, best={1}",
            cov.MedianLoss1v.HasValue ? cov.MedianLoss1v.Value.ToString("F4", CultureInfo.InvariantCulture) : "n/a",
            cov.MedianLossBest.HasValue ? cov.MedianLossBest.Value.ToString("F4", CultureInfo.InvariantCulture) : "n/a"));

        var catCounts = file.Bank.Entries
            .GroupBy(e => string.IsNullOrWhiteSpace(e.Category) ? SidFontCategories.User : e.Category)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key}={g.Count()}");
        Console.WriteLine($"  Categories    : {string.Join(", ", catCounts)}");

        var tierCounts = file.Bank.Entries
            .SelectMany(e => e.Cells)
            .SelectMany(c => c.Tiers)
            .GroupBy(t => t.Kind)
            .OrderBy(g => SidFontTierKinds.GetOrderRank(g.Key))
            .Select(g => $"{g.Key}={g.Count()}");
        if (totalTiers > 0)
            Console.WriteLine($"  Tier Kinds    : {string.Join(", ", tierCounts)}");

        return 0;
    }

    private static unsafe NativeSidGenome CreateDrumSeedGenome()
    {
        var seedP = new NativeSidGenome
        {
            Ad = 0x06,
            Sr = 0x42,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
            WtLen = 2,
            WtLoop = -1,
            PtInit = 0x0400,
            RingModRatio = 1.498f,
            MaxGateSec = 0.14f,
            DurRows = 2,
        };
        seedP.WtWave[0] = 0x81;
        seedP.WtNote[0] = 0xD0;
        seedP.WtWave[1] = 0x11;
        seedP.WtNote[1] = 0x00;
        return seedP;
    }

    private static SidFontTableCost CombineTableCost(params SidFontTableCost[] costs) => new()
    {
        WtRows = costs.Sum(c => c.WtRows),
        PtRows = costs.Sum(c => c.PtRows),
        FtRows = costs.Sum(c => c.FtRows),
    };

    private static byte ResolveIntraThreads(string mode, int pendingCount, int workers, int cpuCount) => mode switch
    {
        "0" => 0,
        "1" => 1,
        "auto" => pendingCount > Math.Max(1, cpuCount) && workers >= Math.Max(2, (Math.Max(1, cpuCount) * 3) / 4)
            ? (byte)1
            : (byte)0,
        _ => throw new ArgumentException($"Invalid --intra-threads '{mode}'. Expected auto|0|1."),
    };

    private static SidFontWorkerSubProgress? ReadWorkerSubProgress(int workerId)
    {
        ulong packed = NativeDsp.midi2sid_get_worker_subprogress(workerId);
        if (packed == 0)
            return null;

        int subStageId = (int)(packed >> 56);
        string? subStage = subStageId switch
        {
            1 => "CoarseSweep",
            2 => "FunnelS1",
            3 => "FunnelS2",
            4 => "FunnelS3",
            5 => "LocalPolish",
            6 => "CoordPolish",
            7 => "FilterGrid",
            8 => "RingMod",
            9 => "Cross2v",
            10 => "Cross3v",
            _ => null,
        };
        if (subStage is null)
            return null;

        int subPct = (int)((packed >> 32) & 0xFF);
        int funnelActive = (int)((packed >> 40) & 0xFF);
        int funnelTotal = (int)((packed >> 48) & 0xFF);
        float bestLoss = BitConverter.UInt32BitsToSingle((uint)(packed & 0xFFFF_FFFFu));
        return new SidFontWorkerSubProgress(
            subStage,
            subPct,
            funnelActive,
            funnelTotal,
            float.IsFinite(bestLoss) ? bestLoss : null);
    }

    private static string FormatActiveWorker(SidFontWorkerStatus w)
    {
        string baseLabel = $"W{w.WorkerId}={w.ItemLabel}:{w.Stage}";
        if (string.IsNullOrEmpty(w.SubStage))
            return baseLabel;

        string detail = w.SubStage;
        if (w.FunnelTotal is > 1 && w.FunnelActive is > 0 && w.SubStage.StartsWith("Funnel", StringComparison.Ordinal))
        {
            detail = w.FunnelActive == w.FunnelTotal
                ? $"F{w.FunnelTotal}"
                : $"F{w.FunnelTotal}->{w.FunnelActive}";
        }
        string pctPart = w.SubPercent.HasValue ? $" {w.SubPercent.Value}%" : "";
        string lossPart = w.CurrentLoss is { } loss && float.IsFinite(loss)
            ? string.Create(CultureInfo.InvariantCulture, $" {loss:F3}")
            : "";
        return $"{baseLabel}({detail}{pctPart}{lossPart})";
    }

    private static void PrintCompletedLine(SidFontProgressSnapshot snap, string label, float bestLoss, string tiers)
    {
        int done = snap.CompletedItems + snap.SkippedItems;
        double pct = snap.TotalItems > 0 ? Math.Clamp(done * 100.0 / snap.TotalItems, 0.0, 100.0) : 100.0;
        string etaText = FormatEta(snap.EtaSec);
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "[{0}/{1} | {2:F1}% | {3:F2}/min | ETA {4}] {5} -> best={6:F4} (tiers={7})",
            done, snap.TotalItems, pct, snap.ItemsPerMin, etaText, label, bestLoss, tiers));
    }

    private static string FormatEta(double? etaSec)
    {
        if (!etaSec.HasValue)
            return "--";
        int totalSec = Math.Max(0, (int)Math.Round(etaSec.Value));
        if (totalSec < 60)
            return $"{totalSec}s";
        int mins = totalSec / 60;
        int secs = totalSec % 60;
        if (mins < 60)
            return $"{mins}m{secs:D2}s";
        int hrs = mins / 60;
        int remMins = mins % 60;
        return $"{hrs}h{remMins:D2}m";
    }

    private static void WriteJsonAtomic<T>(string path, T value)
    {
        string full = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string tmp = $"{full}.tmp.{Guid.NewGuid():N}";
        try
        {
            string json = JsonSerializer.Serialize(value, SidFontJson.Options);
            File.WriteAllText(tmp, json);
            File.Move(tmp, full, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmp))
                    File.Delete(tmp);
            }
            catch
            {
                // Ignore temp cleanup failure.
            }
            throw;
        }
    }

    private static int[] ParsePrograms(string raw)
    {
        string trimmed = raw.Trim();
        if (string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
            return [];
        if (string.Equals(trimmed, "all", StringComparison.OrdinalIgnoreCase))
            return Enumerable.Range(0, 128).ToArray();

        return ParseIntRangeList(trimmed, 0, 127, "programs", "GM program");
    }

    private static int[] ParseDrums(string raw)
    {
        string trimmed = raw.Trim();
        if (string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
            return [];
        if (string.Equals(trimmed, "all", StringComparison.OrdinalIgnoreCase))
            return Enumerable.Range(SidFontGmCatalog.MinPercNote, SidFontGmCatalog.MaxPercNote - SidFontGmCatalog.MinPercNote + 1).ToArray();

        return ParseIntRangeList(trimmed, SidFontGmCatalog.MinPercNote, SidFontGmCatalog.MaxPercNote, "drums", "GM percussion note");
    }

    private static int[] ParseIntRangeList(string raw, int minVal, int maxVal, string optName, string label)
    {
        var list = new List<int>();
        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int dash = part.IndexOf('-');
            if (dash > 0 && dash < part.Length - 1)
            {
                string loStr = part[..dash].Trim();
                string hiStr = part[(dash + 1)..].Trim();
                if (!int.TryParse(loStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lo)
                    || !int.TryParse(hiStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int hi)
                    || lo < minVal || hi > maxVal || lo > hi)
                {
                    throw new ArgumentException($"Invalid {label} range '{part}' in --{optName} (expected {minVal}..{maxVal}, e.g. {minVal}-{Math.Min(maxVal, minVal + 15)}).");
                }
                for (int v = lo; v <= hi; v++)
                {
                    if (!list.Contains(v))
                        list.Add(v);
                }
            }
            else
            {
                if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) || v < minVal || v > maxVal)
                    throw new ArgumentException($"Invalid {label} '{part}' in --{optName} (expected {minVal}..{maxVal}, 'all', or 'none').");
                if (!list.Contains(v))
                    list.Add(v);
            }
        }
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

    private static unsafe float[] RenderTierMonoForLoudness(
        SidFontTier tier,
        int midiPitch,
        float gateSec,
        float velocityDyn,
        int multispeed,
        uint sampleRate,
        bool is6581,
        bool aaDecimation)
    {
        if (tier.Layers.Count == 0)
            return [];

        if (tier.Layers.Count > 1)
        {
            return SidFontRenderer.RenderTierMonoAndVisual(
                tier, midiPitch, gateSec, velocityDyn, multispeed, sampleRate, aaDecimation).MonoPcm;
        }

        var layer = tier.Layers[0];
        NativeSidGenome g = layer.ResolveGenome();
        NativeFilterSpec f = layer.ResolveFilter();
        int totalSamples = Math.Max(2048, (int)Math.Ceiling((gateSec + 0.25f) * sampleRate));
        var buf = new float[totalSamples];
        fixed (float* pOut = buf)
        {
            nuint written = NativeDsp.midi2sid_synth_genome(
                in g, in f, midiPitch, gateSec, velocityDyn,
                Math.Max(1, tier.Voices), sampleRate,
                is6581 ? (byte)1 : (byte)0, Math.Max(1, multispeed),
                trimTestF0: 0, pOut, (nuint)buf.Length, out _);
            int actual = Math.Clamp((int)written, 0, buf.Length);
            return actual == buf.Length ? buf : buf[..actual];
        }
    }

    private static unsafe bool GenomesEqual(in NativeSidGenome a, in NativeSidGenome b)
    {
        NativeSidGenome ca = a;
        NativeSidGenome cb = b;
        return MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref ca, 1))
            .SequenceEqual(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref cb, 1)));
    }

    private static unsafe float EvalGenomeLoss(
        IReadOnlyList<float[]> refs,
        NativeNoteSample[] samples,
        in NativeSidGenome genome,
        in NativeFilterSpec filter,
        uint sampleRate,
        bool is6581,
        int multispeed,
        int voicesMode = 1)
    {
        int n = refs.Count;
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
            fixed (float** ppWavs = ptrs)
            fixed (nuint* pLens = lens)
            fixed (NativeNoteSample* pSamples = samples)
            {
                return NativeDsp.midi2sid_eval_loss(
                    ppWavs, pLens, pSamples, (nuint)n,
                    in genome, in filter, sampleRate,
                    is6581 ? (byte)1 : (byte)0, multispeed,
                    voicesMode: voicesMode, brightness: 0f);
            }
        }
        finally
        {
            for (int i = 0; i < n; i++)
            {
                if (handles[i].IsAllocated)
                    handles[i].Free();
            }
        }
    }

    private static NativeSidGenome TruncateGenomeWt(NativeSidGenome g, byte maxRows)
    {
        if (g.WtLen > maxRows)
        {
            g.WtLen = maxRows;
            if (g.WtLoop >= maxRows)
                g.WtLoop = -1;
        }
        return g;
    }

    private static string SanitizeId(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c) || c == '_')
                sb.Append(c);
            else if (c is ' ' or '-' or '.')
                sb.Append('_');
        }
        return sb.Length > 0 ? sb.ToString() : "custom";
    }

    private sealed record SeedCandidate(string SeedMode, int SeedInstId, NativeSidGenome SeedGenome);

    private sealed record MelodicWorkItem(
        int Program,
        string EntryId,
        string Reg,
        string Dur,
        int[] Pitches,
        float GateSec,
        ulong BaseSeed,
        List<SeedCandidate> SeedCandidates,
        SidFontCell? ExistingCell = null);

    private sealed record DrumWorkItem(
        int Note,
        string EntryId,
        ulong BaseSeed,
        SidFontCell? ExistingCell = null);
}
