using System.Diagnostics;
using System.Globalization;
using System.Text;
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

    private static readonly Dictionary<string, (int Order, float GateSec)> DurationSpecs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["short"] = (0, 0.18f),
        ["long"] = (1, 1.00f),
    };

    public static int Run(string[] args)
    {
        var swTotal = Stopwatch.StartNew();
        var ap = ArgParser.Parse(args, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "resume", "cross-sid", "compact"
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
        string[] durs = ParseEnumList(ap.GetString("durs", "short,long")!, DurationSpecs.Keys, "durs");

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

        bool resume = ap.HasFlag("resume");
        bool crossSid = ap.HasFlag("cross-sid");
        bool compact = ap.HasFlag("compact");
        double limitMinutes = ap.GetDouble("limit-minutes", 0.0);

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
                    if (resume && existingEntry is not null && existingEntry.Cells.Any(c =>
                            string.Equals(c.Register, reg, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(c.Duration, dur, StringComparison.OrdinalIgnoreCase)
                            && c.Tiers.Count > 0))
                    {
                        skipped++;
                        continue;
                    }

                    var (durOrder, gateSec) = DurationSpecs[dur];
                    ulong baseSeed = (ulong)(1364 + prog * 100 + regOrder * 10 + durOrder);
                    melodicWork.Add(new MelodicWorkItem(prog, entryId, reg, dur, pitches, gateSec, baseSeed, seedCandidates));
                }
            }
        }

        var drumWork = new List<DrumWorkItem>();
        foreach (int note in drumNotes)
        {
            string entryId = $"perc:{note:D2}";
            if (entryMap.TryGetValue(entryId, out var existingDrum) && (existingDrum.UserLocked || (resume && existingDrum.Cells.Any(c => c.Tiers.Count > 0))))
            {
                skipped++;
                continue;
            }
            drumWork.Add(new DrumWorkItem(note, entryId));
        }

        int totalPending = melodicWork.Count + drumWork.Count;
        byte maxInnerThreads = ResolveIntraThreads(intraMode, totalPending, workers, Environment.ProcessorCount);
        Console.WriteLine($"[sidfont-build] Out={outPath} | Chip={modelNorm} {multispeed}x | Rate={sampleRate}Hz | Effort={effortLabel} ({iters} iters) | Melodic={melodicWork.Count} | Drums={drumWork.Count} | Skipped={skipped} | Workers={workers}");

        if (melodicWork.Count > 0)
            _ = Sf2Probe.Render(sf2Path, [melodicWork[0].Program], melodicWork[0].Pitches[0], melodicWork[0].GateSec, melodicWork[0].GateSec + 0.25f, sampleRate, isPerc: false);
        else if (drumWork.Count > 0)
            _ = Sf2Probe.Render(sf2Path, [0], drumWork[0].Note, 0.14f, 0.32f, sampleRate, isPerc: true);

        var sync = new object();
        int newlyComputed = 0;
        int stoppedByTimeLimit = 0;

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

                foreach (var sc in item.SeedCandidates)
                {
                    for (int r = 0; r < restarts; r++)
                    {
                        ulong taskSeed = item.BaseSeed + 7919UL * (ulong)r;
                        var (candGenome, _, candLoss) = Optimizer.OptimizeInstrumentEx(
                            refs, samples, sc.SeedGenome, sectionFilter,
                            (uint)iters, taskSeed, sampleRate, is6581,
                            in searchOpts, multispeed: multispeed, voicesMode: 1, brightness: 0f);
                        if (!hasBest || candLoss < bestLoss)
                        {
                            hasBest = true;
                            bestGenome = candGenome;
                            bestLoss = candLoss;
                        }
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

                if (compact)
                {
                    if (dryCost.WtRows > 2)
                    {
                        var minOpts = searchOpts;
                        minOpts.MaxWtRows = 2;
                        var (minG, _, minLoss) = Optimizer.OptimizeInstrumentEx(
                            refs, samples, bestGenome, sectionFilter,
                            (uint)Math.Max(60, iters / 2), item.BaseSeed + 17, sampleRate, is6581,
                            in minOpts, multispeed: multispeed, voicesMode: 1, brightness: 0f);
                        var minLayer = SidFontLayer.FromNative(in minG, in sectionFilter, modelNorm);
                        candidates.Add(new SidFontTier
                        {
                            Kind = SidFontTierKinds.Minimal,
                            Voices = 1,
                            Chips = [modelNorm],
                            NeedsFilter = false,
                            Loss = minLoss,
                            TableCost = minLayer.ComputeTableCost(),
                            Layers = [minLayer],
                        });
                    }
                    if (dryCost.WtRows > 4)
                    {
                        var cmpOpts = searchOpts;
                        cmpOpts.MaxWtRows = 4;
                        var (cmpG, _, cmpLoss) = Optimizer.OptimizeInstrumentEx(
                            refs, samples, bestGenome, sectionFilter,
                            (uint)Math.Max(80, iters / 2), item.BaseSeed + 31, sampleRate, is6581,
                            in cmpOpts, multispeed: multispeed, voicesMode: 1, brightness: 0f);
                        var cmpLayer = SidFontLayer.FromNative(in cmpG, in sectionFilter, modelNorm);
                        candidates.Add(new SidFontTier
                        {
                            Kind = SidFontTierKinds.Compact,
                            Voices = 1,
                            Chips = [modelNorm],
                            NeedsFilter = false,
                            Loss = cmpLoss,
                            TableCost = cmpLayer.ComputeTableCost(),
                            Layers = [cmpLayer],
                        });
                    }
                }

                NativeSidGenome winner1vG = bestGenome;
                NativeFilterSpec winner1vF = sectionFilter;

                if (effort is not AutotuneEffort.Fast)
                {
                    var varRes = Optimizer.RefineInstrumentVariantsEx(
                        refs, samples, bestGenome, sampleRate, is6581, in searchOpts,
                        multispeed: multispeed, brightness: 0f);

                    if (varRes.HasFiltered1v != 0)
                    {
                        winner1vG = varRes.Filtered1vGenome;
                        winner1vF = varRes.Filtered1vFilter;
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
                    if (varRes.Has2v != 0)
                    {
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
                    var crossRes = Optimizer.RefineCrossSidVariantsEx(
                        refs, samples, winner1vG, winner1vF, sampleRate, is6581, in searchOpts,
                        multispeed: multispeed, brightness: 0f);

                    if (crossRes.HasCross2v != 0)
                    {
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

                List<SidFontTier> pruned = SidFontArchive.ParetoPruneTiers(candidates);

                lock (sync)
                {
                    int visualId = visuals.Count;
                    visuals.Add(visualRec);

                    var newCell = new SidFontCell
                    {
                        Register = item.Reg,
                        Duration = item.Dur,
                        VelocityBand = "mid",
                        Articulation = "retrigger",
                        LoudnessDb = 0f,
                        VisualId = visualId,
                        Tiers = pruned,
                    };

                    if (!entryMap.TryGetValue(item.EntryId, out var entry))
                    {
                        entry = new SidFontEntry
                        {
                            Id = item.EntryId,
                            Name = SidFontGmCatalog.GetMelodicName(item.Program),
                            Category = SidFontCategories.ForGmProgram(item.Program),
                            GmProgram = item.Program,
                            PreviewPattern = GmPrograms.BassRoleProgs.Contains(item.Program) ? "bass_octave" : "chord_arp",
                            Cells = [newCell],
                        };
                    }
                    else
                    {
                        var updatedCells = entry.Cells
                            .Where(c => !(string.Equals(c.Register, item.Reg, StringComparison.OrdinalIgnoreCase)
                                          && string.Equals(c.Duration, item.Dur, StringComparison.OrdinalIgnoreCase)))
                            .ToList();
                        updatedCells.Add(newCell);
                        entry = entry with { Cells = updatedCells };
                    }

                    entryMap[item.EntryId] = entry;
                    newlyComputed++;
                    SidFontArchive.Save(outPath, BuildSnapshot());
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "  [{0}/{1}] {2} ({3}) {4}/{5} tiers={6} best={7:F4}",
                        newlyComputed, totalPending, item.EntryId, entry.Name, item.Reg, item.Dur,
                        pruned.Count, pruned.Min(t => t.Loss)));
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

                    float[] wav = Sf2Probe.Render(sf2Path, [0], item.Note, 0.14f, 0.32f, sampleRate, isPerc: true);
                    SidFontVisualRecord visualRec = SidFontVisuals.ComputeVisualRecord(wav, (int)sampleRate);

                    var sample = new NativeNoteSample { MidiPitch = item.Note, GateSec = 0.14f, VelocityDyn = 1.0f };
                    NativeSidGenome seedP = CreateDrumSeedGenome();

                    unsafe
                    {
                        fixed (float* pWav = wav)
                        {
                            int rc = NativeDsp.midi2sid_optimize_drum(
                                pWav, (nuint)wav.Length, in sample, in seedP,
                                (uint)Math.Clamp(iters, 60, 400),
                                (ulong)(10000 + item.Note * 131),
                                sampleRate, is6581 ? (byte)1 : (byte)0, multispeed,
                                out NativeSidGenome bestDrum, out _, out float bestDrumLoss);

                            if (rc != 0)
                                throw new InvalidOperationException($"midi2sid_optimize_drum failed for note {item.Note} with code {rc}.");

                            var noFilt = new NativeFilterSpec();
                            var layer = SidFontLayer.FromNative(in bestDrum, in noFilt, modelNorm);
                            var tier = new SidFontTier
                            {
                                Kind = SidFontTierKinds.Dry1v,
                                Voices = 1,
                                Chips = [modelNorm],
                                NeedsFilter = false,
                                Loss = bestDrumLoss,
                                TableCost = layer.ComputeTableCost(),
                                Layers = [layer],
                            };

                            lock (sync)
                            {
                                int visualId = visuals.Count;
                                visuals.Add(visualRec);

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
                                            LoudnessDb = 0f,
                                            VisualId = visualId,
                                            Tiers = [tier],
                                        }
                                    ],
                                };

                                entryMap[item.EntryId] = entry;
                                newlyComputed++;
                                SidFontArchive.Save(outPath, BuildSnapshot());
                                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                                    "  [{0}/{1}] {2} ({3}) loss={4:F4}",
                                    newlyComputed, totalPending, item.EntryId, entry.Name, bestDrumLoss));
                            }
                        }
                    }
                });
        }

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

    private static int[] ParsePrograms(string raw)
    {
        string trimmed = raw.Trim();
        if (string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
            return [];
        if (string.Equals(trimmed, "all", StringComparison.OrdinalIgnoreCase))
            return Enumerable.Range(0, 128).ToArray();

        var list = new List<int>();
        foreach (string part in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) || p < 0 || p > 127)
                throw new ArgumentException($"Invalid GM program '{part}' in --programs (expected 0..127, 'all', or 'none').");
            if (!list.Contains(p))
                list.Add(p);
        }
        return [.. list];
    }

    private static int[] ParseDrums(string raw)
    {
        string trimmed = raw.Trim();
        if (string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
            return [];
        if (string.Equals(trimmed, "all", StringComparison.OrdinalIgnoreCase))
            return Enumerable.Range(SidFontGmCatalog.MinPercNote, SidFontGmCatalog.MaxPercNote - SidFontGmCatalog.MinPercNote + 1).ToArray();

        var list = new List<int>();
        foreach (string part in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)
                || n < SidFontGmCatalog.MinPercNote
                || n > SidFontGmCatalog.MaxPercNote)
            {
                throw new ArgumentException($"Invalid GM percussion note '{part}' in --drums (expected 35..81, 'all', or 'none').");
            }
            if (!list.Contains(n))
                list.Add(n);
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
        List<SeedCandidate> SeedCandidates);

    private sealed record DrumWorkItem(int Note, string EntryId);
}
