using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace ChipForge.Core.SidFont;

public sealed partial class SidFontBuilderService
{
    private sealed record DiscoverTargetSlot(
        string BucketKey,
        int Program,
        string Register,
        int AnchorPitch,
        string Duration,
        float GateSec,
        string Velocity,
        int MidiVel,
        float[] Sig436);

    private SidFontBuildSummary RunDiscoverCore(SidFontBuildOptions options, CancellationToken ct)
    {
        if (options.Multispeed is not (1 or 2 or 4))
            throw new ArgumentException($"Invalid Multispeed '{options.Multispeed}'. Expected 1|2|4.", nameof(options));

        var swTotal = Stopwatch.StartNew();
        bool is6581 = string.Equals(options.Chip, "6581", StringComparison.OrdinalIgnoreCase);
        int multispeed = options.Multispeed;
        uint sampleRate = options.SampleRateOverride is { } srOv ? Math.Max(8000u, srOv) : 24000u;

        int[] programs = ResolvePrograms(options.Programs, options.IncludeMelodic);
        int[] drumNotes = ResolveDrums(options.Drums, options.IncludeDrums);
        string[] regs = NormalizeList(options.Registers, RegisterSpecs.Keys, "Registers", ["low", "mid", "high"]);
        string[] durs = SidFontDurationSpecs.Parse(string.Join(",", options.Durations is { Count: > 0 } ? options.Durations : ["short", "long"]));
        string[] vels = NormalizeVelocities(options.Velocities);

        var store = SidFontBucketStore.LoadOrCreate(
            options.OutputPath,
            options.DiscoverBucketCapacity,
            options.DiscoverBucketTarget);

        // Build target signatures grouped by (register, duration) so time axes match 1:1
        var byGroup = new Dictionary<(string Reg, string Dur), List<DiscoverTargetSlot>>();
        foreach (string r in regs)
            foreach (string d in durs)
                byGroup[(r, d)] = [];

        var comboEntries = new List<(string Id, IReadOnlyList<SidFontComboLayer> Layers)>();
        var seenCombo = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (options.Combos is { Count: > 0 })
        {
            foreach (var c in options.Combos)
            {
                if (c.Layers is { Count: >= 2 } && seenCombo.Add(c.Id))
                    comboEntries.Add((c.Id, c.Layers));
            }
        }
        if (options.IncludeCombos && File.Exists(options.OutputPath))
        {
            HashSet<string>? comboIdFilter = options.ComboIds is not null
                ? new HashSet<string>(options.ComboIds, StringComparer.OrdinalIgnoreCase)
                : null;
            if (comboIdFilter is null || comboIdFilter.Count > 0)
            {
                try
                {
                    var existingPack = SidFontArchive.Load(options.OutputPath);
                    foreach (var e in existingPack.Bank.Entries)
                    {
                        if (e.ComboLayers is { Count: >= 2 }
                            && (comboIdFilter is null || comboIdFilter.Contains(e.Id))
                            && seenCombo.Add(e.Id))
                        {
                            comboEntries.Add((e.Id, e.ComboLayers));
                        }
                    }
                }
                catch (Exception ex)
                {
                    OnLog?.Invoke($"[sidfont-discover] Warning: could not read existing combos from '{options.OutputPath}': {ex.Message}");
                }
            }
        }

        int totalCells = (programs.Length + comboEntries.Count) * regs.Length * durs.Length * vels.Length + drumNotes.Length;
        int prepared = 0;
        int silentSkipped = 0;

        foreach (int prog in programs)
        {
            if (ct.IsCancellationRequested)
                break;
            string entryId = $"gm:{prog:D3}";
            foreach (string reg in regs)
            {
                int anchorPitch = reg switch
                {
                    "low" => 48,
                    "high" => 79,
                    _ => 60,
                };
                foreach (string dur in durs)
                {
                    float gateSec = dur switch
                    {
                        "short" => 0.18f,
                        "sustained" => 2.40f,
                        _ => 1.00f,
                    };
                    float totalSec = gateSec + 0.25f;
                    foreach (string vel in vels)
                    {
                        int midiVel = vel switch
                        {
                            "soft" => 48,
                            "hard" => 127,
                            _ => 96,
                        };
                        float[] wav = RenderSf2Probe(options.Sf2Path, [prog], anchorPitch, gateSec, totalSec, sampleRate, isPerc: false, midiVel);
                        if (IsWavSilent(wav))
                        {
                            silentSkipped++;
                        }
                        else
                        {
                            float[] sig = new float[436];
                            if (NativeDsp.TryExtractRefErbSig(wav, sampleRate, anchorPitch, gateSec, sig))
                            {
                                string bucketKey = SidFontBucketStore.FormatBucketKey(entryId, SidFontCellKey.Format(reg, dur, vel, "retrigger"));
                                byGroup[(reg, dur)].Add(new DiscoverTargetSlot(
                                    bucketKey, prog, reg, anchorPitch, dur, gateSec, vel, midiVel, sig));
                            }
                        }
                        prepared++;
                        if (prepared % 32 == 0)
                        {
                            OnProgress?.Invoke(new SidFontProgressSnapshot(
                                prepared,
                                Math.Max(1, totalCells),
                                0,
                                swTotal.Elapsed.TotalSeconds,
                                prepared / Math.Max(0.01, swTotal.Elapsed.TotalMinutes),
                                null,
                                null,
                                $"Discover Prep: {entryId} ({prepared}/{totalCells})",
                                []));
                        }
                    }
                }
            }
        }

        foreach (var (comboId, comboLayers) in comboEntries)
        {
            if (ct.IsCancellationRequested)
                break;
            int baseProg = Math.Clamp(comboLayers[0].Program, 0, 127);
            foreach (string reg in regs)
            {
                int anchorPitch = reg switch
                {
                    "low" => 48,
                    "high" => 79,
                    _ => 60,
                };
                foreach (string dur in durs)
                {
                    float gateSec = dur switch
                    {
                        "short" => 0.18f,
                        "sustained" => 2.40f,
                        _ => 1.00f,
                    };
                    float totalSec = gateSec + 0.25f;
                    foreach (string vel in vels)
                    {
                        int midiVel = vel switch
                        {
                            "soft" => 48,
                            "hard" => 127,
                            _ => 96,
                        };
                        float[] wav = RenderSf2ComboProbe(options.Sf2Path, comboLayers, anchorPitch, gateSec, totalSec, sampleRate, midiVel);
                        if (IsWavSilent(wav))
                        {
                            silentSkipped++;
                        }
                        else
                        {
                            float[] sig = new float[436];
                            if (NativeDsp.TryExtractRefErbSig(wav, sampleRate, anchorPitch, gateSec, sig))
                            {
                                string bucketKey = SidFontBucketStore.FormatBucketKey(comboId, SidFontCellKey.Format(reg, dur, vel, "retrigger"));
                                byGroup[(reg, dur)].Add(new DiscoverTargetSlot(
                                    bucketKey, baseProg, reg, anchorPitch, dur, gateSec, vel, midiVel, sig));
                            }
                        }
                        prepared++;
                        if (prepared % 32 == 0)
                        {
                            OnProgress?.Invoke(new SidFontProgressSnapshot(
                                prepared,
                                Math.Max(1, totalCells),
                                0,
                                swTotal.Elapsed.TotalSeconds,
                                prepared / Math.Max(0.01, swTotal.Elapsed.TotalMinutes),
                                null,
                                null,
                                $"Discover Prep: {comboId} ({prepared}/{totalCells})",
                                []));
                        }
                    }
                }
            }
        }

        var drumSlots = new List<DiscoverTargetSlot>(drumNotes.Length);
        foreach (int note in drumNotes)
        {
            if (ct.IsCancellationRequested)
                break;
            string entryId = $"perc:{note:D2}";
            float[] wav = RenderSf2Probe(options.Sf2Path, [0], note, 0.14f, 0.32f, sampleRate, isPerc: true);
            if (IsWavSilent(wav))
            {
                silentSkipped++;
            }
            else
            {
                float[] sig = new float[436];
                if (NativeDsp.TryExtractRefErbSig(wav, sampleRate, 48, 0.14f, sig))
                {
                    string bucketKey = SidFontBucketStore.FormatBucketKey(entryId, SidFontCellKey.Format("any", "short", "mid", "retrigger"));
                    drumSlots.Add(new DiscoverTargetSlot(bucketKey, note, "drums", 48, "short", 0.14f, "mid", 100, sig));
                }
            }
            prepared++;
            if (prepared % 16 == 0)
            {
                OnProgress?.Invoke(new SidFontProgressSnapshot(
                    prepared, Math.Max(1, totalCells), 0, swTotal.Elapsed.TotalSeconds,
                    prepared / Math.Max(0.01, swTotal.Elapsed.TotalMinutes), null, null,
                    $"Discover Prep: {entryId} ({prepared}/{totalCells})", []));
            }
        }
        float[]? flatDrumSigs = null;
        if (drumSlots.Count > 0)
        {
            flatDrumSigs = new float[drumSlots.Count * 436];
            for (int i = 0; i < drumSlots.Count; i++)
                Array.Copy(drumSlots[i].Sig436, 0, flatDrumSigs, i * 436, 436);
        }

        if (silentSkipped > 0)
            OnLog?.Invoke($"[sidfont-discover] Skipped {silentSkipped} silent SF2 probe(s).");

        int totalTargetBuckets = byGroup.Values.Sum(l => l.Count) + drumSlots.Count;
        if (totalTargetBuckets == 0)
        {
            return new SidFontBuildSummary(
                options.OutputPath, 0, 0, 0, 0, swTotal.Elapsed.TotalSeconds, false, ct.IsCancellationRequested);
        }

        var targetBucketKeys = new List<string>(totalTargetBuckets);
        foreach (var list in byGroup.Values)
            foreach (var s in list)
                targetBucketKeys.Add(s.BucketKey);
        foreach (var s in drumSlots)
            targetBucketKeys.Add(s.BucketKey);

        // Flatten target signatures per (register, duration)
        var regFlat = new List<(string Reg, string Dur, int AnchorPitch, float GateSec, float TotalSec, List<DiscoverTargetSlot> Slots, float[] FlatSigs)>();
        foreach (var ((reg, dur), slots) in byGroup)
        {
            if (slots.Count == 0)
                continue;
            var flat = new float[slots.Count * 436];
            for (int i = 0; i < slots.Count; i++)
                Array.Copy(slots[i].Sig436, 0, flat, i * 436, 436);
            regFlat.Add((reg, dur, slots[0].AnchorPitch, slots[0].GateSec, slots[0].GateSec + 0.25f, slots, flat));
        }

        const int BatchSize = 1024;
        int maxBatchesPerReg = (options.LimitMinutes > 0 || options.DiscoverPatchesPerRegister <= 0)
            ? int.MaxValue
            : Math.Max(1, (options.DiscoverPatchesPerRegister + BatchSize - 1) / BatchSize);
        int maxSlotsInGroup = Math.Max(regFlat.Count > 0 ? regFlat.Max(g => g.Slots.Count) : 0, drumSlots.Count);
        var hitBuf = new NativeDsp.NativeDiscoverHit[Math.Max(2048, maxSlotsInGroup * 4)];

        long totalPatches = 0;
        var swUi = Stopwatch.StartNew();
        var swSave = Stopwatch.StartNew();
        bool stoppedByTime = false;

        for (int round = 0; round < maxBatchesPerReg; round++)
        {
            if (ct.IsCancellationRequested)
                break;
            if (options.LimitMinutes > 0 && swTotal.Elapsed.TotalMinutes >= options.LimitMinutes)
            {
                stoppedByTime = true;
                break;
            }

            try { _pauseGate.Wait(ct); } catch (OperationCanceledException) { break; }

            foreach (var (reg, dur, anchorPitch, gateSec, totalSec, slots, flatSigs) in regFlat)
            {
                if (ct.IsCancellationRequested)
                    break;
                if (options.LimitMinutes > 0 && swTotal.Elapsed.TotalMinutes >= options.LimitMinutes)
                {
                    stoppedByTime = true;
                    break;
                }

                ulong seedBase = 0xD15C_0000_0000_0000UL + store.GetAndAdvanceSeedOffset(BatchSize);

                int nHits = NativeDsp.DiscoverScoreBatch(
                    seedBase,
                    BatchSize,
                    anchorPitch,
                    gateSec,
                    totalSec,
                    sampleRate,
                    is6581,
                    multispeed,
                    flatSigs,
                    slots.Count,
                    options.DiscoverScoreThreshold,
                    hitBuf);

                totalPatches += BatchSize;

                for (int h = 0; h < nHits; h++)
                {
                    ref readonly var hit = ref hitBuf[h];
                    int ti = (int)hit.TargetIdx;
                    if ((uint)ti < (uint)slots.Count)
                        store.TryAddHit(slots[ti].BucketKey, in hit);
                }

                // Throttle UI updates to every ~2.0 seconds so GPU throughput isn't slowed down
                if (swUi.Elapsed.TotalSeconds >= 2.0)
                {
                    swUi.Restart();
                    var stats = store.GetStats(totalTargetBuckets);
                    double pps = totalPatches / Math.Max(0.05, swTotal.Elapsed.TotalSeconds);
                    DiscoverProgress?.Invoke(new SidFontDiscoverProgress(
                        stats, totalPatches, pps, swTotal.Elapsed.TotalSeconds, $"{reg}/{dur}", store.GetInstrumentSummaries()));
                    OnProgress?.Invoke(new SidFontProgressSnapshot(
                        stats.BucketsFull,
                        Math.Max(1, stats.TotalTargetBuckets),
                        0,
                        swTotal.Elapsed.TotalSeconds,
                        pps * 60.0,
                        null,
                        null,
                        $"Discover [{reg}/{dur}]: {stats.BucketsFull}/{stats.TotalTargetBuckets} full | {stats.TotalActiveHits} hits",
                        []));
                }

                if (swSave.Elapsed.TotalSeconds >= 60.0)
                {
                    swSave.Restart();
                    store.Save();
                }
            }

            // Option B (2V) & Option C (3V) Green-Field discovery every 16th round (and final round) using top bucket seeds + base pool
            if (round % 16 == 0 || round == maxBatchesPerReg - 1)
            {
                foreach (var (reg, dur, anchorPitch, gateSec, totalSec, slots, flatSigs) in regFlat)
                {
                    if (ct.IsCancellationRequested)
                        break;
                    if (options.LimitMinutes > 0 && swTotal.Elapsed.TotalMinutes >= options.LimitMinutes)
                    {
                        stoppedByTime = true;
                        break;
                    }
                    if (slots.Count == 0)
                        continue;
                    var poolSeeds = store.GetSamplePoolSeedsForRegister(reg, maxTotal: 48);
                    var seedG = new NativeSidGenome[poolSeeds.Count];
                    var seedF = new NativeFilterSpec[poolSeeds.Count];
                    for (int si = 0; si < poolSeeds.Count; si++)
                    {
                        seedG[si] = poolSeeds[si].Genome;
                        seedF[si] = poolSeeds[si].Filter;
                    }
                    var multiBuf = new NativeDsp.NativeDiscoverMultiHit[slots.Count * 3];
                    int nMulti = NativeDsp.DiscoverGreenfield2v3vBatch(
                        seedG, seedF, anchorPitch, isDrum: false, gateSec, totalSec,
                        sampleRate, is6581, multispeed,
                        flatSigs, slots.Count, options.DiscoverScoreThreshold, multiBuf);
                    for (int mi = 0; mi < nMulti; mi++)
                    {
                        ref readonly var mh = ref multiBuf[mi];
                        int ti = (int)mh.TargetIdx;
                        if ((uint)ti < (uint)slots.Count)
                            store.TryAddMultiHit(slots[ti].BucketKey, in mh);
                    }
                }
            }

            if (flatDrumSigs is not null && !ct.IsCancellationRequested)
            {
                if (options.LimitMinutes > 0 && swTotal.Elapsed.TotalMinutes >= options.LimitMinutes)
                {
                    stoppedByTime = true;
                    break;
                }
                ulong seedBase = 0xD15C_D400_0000_0000UL + store.GetAndAdvanceSeedOffset(BatchSize);
                int nHits = NativeDsp.DiscoverDrumScoreBatch(
                    seedBase, BatchSize, sampleRate, is6581, multispeed,
                    flatDrumSigs, drumSlots.Count, options.DiscoverScoreThreshold, hitBuf);
                totalPatches += BatchSize;
                for (int h = 0; h < nHits; h++)
                {
                    ref readonly var hit = ref hitBuf[h];
                    int ti = (int)hit.TargetIdx;
                    if ((uint)ti < (uint)drumSlots.Count)
                        store.TryAddHit(drumSlots[ti].BucketKey, in hit);
                }

                if (round % 16 == 0 || round == maxBatchesPerReg - 1)
                {
                    var drumPoolSeeds = store.GetSamplePoolSeedsForRegister("any", maxTotal: 48);
                    var dSeedG = new NativeSidGenome[drumPoolSeeds.Count];
                    var dSeedF = new NativeFilterSpec[drumPoolSeeds.Count];
                    for (int si = 0; si < drumPoolSeeds.Count; si++)
                    {
                        dSeedG[si] = drumPoolSeeds[si].Genome;
                        dSeedF[si] = drumPoolSeeds[si].Filter;
                    }
                    var dMultiBuf = new NativeDsp.NativeDiscoverMultiHit[drumSlots.Count * 3];
                    int nDrumMulti = NativeDsp.DiscoverGreenfield2v3vBatch(
                        dSeedG, dSeedF, 48, isDrum: true, 0.14f, 0.32f,
                        sampleRate, is6581, multispeed,
                        flatDrumSigs, drumSlots.Count, options.DiscoverScoreThreshold, dMultiBuf);
                    for (int mi = 0; mi < nDrumMulti; mi++)
                    {
                        ref readonly var mh = ref dMultiBuf[mi];
                        int ti = (int)mh.TargetIdx;
                        if ((uint)ti < (uint)drumSlots.Count)
                            store.TryAddMultiHit(drumSlots[ti].BucketKey, in mh);
                    }
                }
            }
            if (!options.DiscoverContinueWhenFull && store.CountFullBuckets(targetBucketKeys) >= targetBucketKeys.Count)
                break;
        }

        store.Save();
        var finalStats = store.GetStats(totalTargetBuckets);
        double finalPps = totalPatches / Math.Max(0.05, swTotal.Elapsed.TotalSeconds);
        DiscoverProgress?.Invoke(new SidFontDiscoverProgress(
            finalStats, totalPatches, finalPps, swTotal.Elapsed.TotalSeconds, "done", store.GetInstrumentSummaries()));
        OnProgress?.Invoke(new SidFontProgressSnapshot(
            finalStats.BucketsFull,
            Math.Max(1, finalStats.TotalTargetBuckets),
            0,
            swTotal.Elapsed.TotalSeconds,
            finalPps * 60.0,
            0,
            null,
            $"Discover: {finalStats.BucketsFull}/{finalStats.TotalTargetBuckets} full | {finalStats.ConsumedHashCount} consumed",
            []));

        return new SidFontBuildSummary(
            options.OutputPath,
            finalStats.BucketsWithAny,
            0,
            totalPatches > 0 ? programs.Length + drumNotes.Length : 0,
            0,
            swTotal.Elapsed.TotalSeconds,
            stoppedByTime,
            ct.IsCancellationRequested);
    }
}
