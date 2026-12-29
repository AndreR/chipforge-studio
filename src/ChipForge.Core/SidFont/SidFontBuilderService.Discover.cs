using System;
using System.Collections.Concurrent;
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
        float[] Sig444,
        int[]? Pitches = null,
        IReadOnlyList<SidFontComboLayer>? ComboLayers = null,
        bool IsPerc = false);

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
        string[] regs = NormalizeList(options.Registers, SidFontRegisterSpecs.Order.Keys, "Registers", ["low", "mid", "high"]);
        string[] durs = SidFontDurationSpecs.Parse(string.Join(",", options.Durations is { Count: > 0 } ? options.Durations : ["short", "long"]));
        string[] vels = NormalizeVelocities(options.Velocities);

        var store = SidFontBucketStore.LoadOrCreate(
            options.OutputPath,
            options.DiscoverBucketCapacity,
            options.DiscoverBucketTarget);
        var probeCache = new Sf2ProbeCache(Sf2ProbeCacheMaxEntries);

        // Build target signatures grouped by (anchorPitchBucket, duration) so each program is discovered
        // at its own playable register pitch while still sharing GPU synthesis batches in 3-semitone buckets.
        var byGroup = new Dictionary<(int AnchorPitchBucket, string Dur), List<DiscoverTargetSlot>>();
        var progRegCache = new ConcurrentDictionary<int, (int[] Anchors, Dictionary<string, int[]> Pitches)>();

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
                    var existingPack = SidFontArchive.Load(options.OutputPath, loadAllProfiles: true);
                    foreach (var e in existingPack.GetAllProfileBanksSnapshot().Values.SelectMany(b => b.Entries))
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
            var (_, entryPitches) = ResolveProgramRegisterSpec(options.Sf2Path, prog, progRegCache);
            foreach (string reg in regs)
            {
                int[] regPitches = entryPitches[reg];
                int anchorPitch = regPitches[regPitches.Length / 2];
                int anchorPitchBucket = anchorPitch; // render candidates at the exact target pitch (no 3-semitone bucketing)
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
                        float[] wav = RenderSf2Probe(options.Sf2Path, [prog], anchorPitch, gateSec, totalSec, sampleRate, isPerc: false, midiVel, probeCache);
                        if (IsWavSilent(wav))
                        {
                            silentSkipped++;
                        }
                        else
                        {
                            float[] sig = new float[444];
                            if (NativeDsp.TryExtractRefErbSig(wav, sampleRate, anchorPitch, gateSec, sig))
                            {
                                string bucketKey = SidFontBucketStore.FormatBucketKey(entryId, SidFontCellKey.Format(reg, dur, vel, "retrigger"));
                                var groupKey = (anchorPitchBucket, dur);
                                if (!byGroup.TryGetValue(groupKey, out var groupList))
                                {
                                    groupList = [];
                                    byGroup[groupKey] = groupList;
                                }
                                groupList.Add(new DiscoverTargetSlot(
                                    bucketKey, prog, reg, anchorPitch, dur, gateSec, vel, midiVel, sig, regPitches));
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
            var (_, entryPitches) = ResolveComboRegisterSpec(options.Sf2Path, comboLayers);
            foreach (string reg in regs)
            {
                int[] regPitches = entryPitches[reg];
                int anchorPitch = regPitches[regPitches.Length / 2];
                int anchorPitchBucket = anchorPitch; // render candidates at the exact target pitch (no 3-semitone bucketing)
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
                        float[] wav = RenderSf2ComboProbe(options.Sf2Path, comboLayers, anchorPitch, gateSec, totalSec, sampleRate, midiVel, probeCache);
                        if (IsWavSilent(wav))
                        {
                            silentSkipped++;
                        }
                        else
                        {
                            float[] sig = new float[444];
                            if (NativeDsp.TryExtractRefErbSig(wav, sampleRate, anchorPitch, gateSec, sig))
                            {
                                string bucketKey = SidFontBucketStore.FormatBucketKey(comboId, SidFontCellKey.Format(reg, dur, vel, "retrigger"));
                                var groupKey = (anchorPitchBucket, dur);
                                if (!byGroup.TryGetValue(groupKey, out var groupList))
                                {
                                    groupList = [];
                                    byGroup[groupKey] = groupList;
                                }
                                groupList.Add(new DiscoverTargetSlot(
                                    bucketKey, baseProg, reg, anchorPitch, dur, gateSec, vel, midiVel, sig, regPitches, comboLayers));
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
            // Extract proxy ERB signature over the same fixed 0.32s window used by
            // DiscoverDrumScoreBatch / DiscoverGreenfield2v3vBatch; EvaluateBucketTrueLoss
            // switches to RenderDynamicDrumProbe (0.32..1.25s) for true loss evaluation.
            float[] wav = RenderSf2Probe(options.Sf2Path, [0], note, 0.14f, 0.32f, sampleRate, isPerc: true, probeCache: probeCache);
            if (IsWavSilent(wav))
            {
                silentSkipped++;
            }
            else
            {
                float[] sig = new float[444];
                if (NativeDsp.TryExtractRefErbSig(wav, sampleRate, 48, 0.14f, sig))
                {
                    string bucketKey = SidFontBucketStore.FormatBucketKey(entryId, SidFontCellKey.Format("any", "short", "mid", "retrigger"));
                    // Keep the drum's own key note as its probe pitch so EvaluateBucketTrueLoss can
                    // re-render the dynamic perc reference (0.32..1.25 s) at this note.
                    drumSlots.Add(new DiscoverTargetSlot(bucketKey, note, "drums", 48, "short", 0.14f, "mid", 100, sig, [note], ComboLayers: null, IsPerc: true));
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
            flatDrumSigs = new float[drumSlots.Count * 444];
            for (int i = 0; i < drumSlots.Count; i++)
                Array.Copy(drumSlots[i].Sig444, 0, flatDrumSigs, i * 444, 444);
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

        // Flatten target signatures per (anchorPitchBucket, duration)
        var regFlat = new List<(int AnchorPitchBucket, string Dur, float GateSec, float TotalSec, string DominantReg, List<DiscoverTargetSlot> Slots, float[] FlatSigs)>();
        foreach (var ((anchorPitchBucket, dur), slots) in byGroup.OrderBy(kv => kv.Key.AnchorPitchBucket).ThenBy(kv => kv.Key.Dur, StringComparer.Ordinal))
        {
            if (slots.Count == 0)
                continue;
            var flat = new float[slots.Count * 444];
            for (int i = 0; i < slots.Count; i++)
                Array.Copy(slots[i].Sig444, 0, flat, i * 444, 444);
            string dominantReg = slots
                .GroupBy(s => s.Register, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .First().Key;
            regFlat.Add((anchorPitchBucket, dur, slots[0].GateSec, slots[0].GateSec + 0.25f, dominantReg, slots, flat));
        }

        uint trueEvalRate = SearchOptionsPresets.Get(options.Effort).SampleRateHint;
        var slotByBucket = new Dictionary<string, DiscoverTargetSlot>(StringComparer.Ordinal);
        foreach (var list in byGroup.Values)
            foreach (var s in list)
                slotByBucket[s.BucketKey] = s;
        // Drum buckets must be resolvable here too, otherwise their proxy-only entries never get real losses.
        foreach (var s in drumSlots)
            slotByBucket[s.BucketKey] = s;

        const int BatchSize = 1024;
        int maxBatchesPerReg = options.DiscoverEvaluateOnly
            ? 0
            : (options.LimitMinutes > 0 || options.DiscoverPatchesPerRegister <= 0)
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

            foreach (var (anchorPitchBucket, dur, gateSec, totalSec, _, slots, flatSigs) in regFlat)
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
                    anchorPitchBucket,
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

                // A full bucket is full of proxy-scored patches: measure their real loss now, keep only the
                // statistically promising ones and free the rest for new hits.
                foreach (var slot in slots)
                {
                    if (store.IsBucketFull(slot.BucketKey))
                        EvaluateBucketTrueLoss(store, slot, trueEvalRate, is6581, multispeed, options.Sf2Path, probeCache);
                }

                // Throttle UI updates to every ~2.0 seconds so GPU throughput isn't slowed down
                if (swUi.Elapsed.TotalSeconds >= 2.0)
                {
                    swUi.Restart();
                    var stats = store.GetStats(totalTargetBuckets);
                    double pps = totalPatches / Math.Max(0.05, swTotal.Elapsed.TotalSeconds);
                    DiscoverProgress?.Invoke(new SidFontDiscoverProgress(
                        stats, totalPatches, pps, swTotal.Elapsed.TotalSeconds, $"p{anchorPitchBucket}/{dur}", store.GetInstrumentSummaries()));
                    OnProgress?.Invoke(new SidFontProgressSnapshot(
                        stats.BucketsFull,
                        Math.Max(1, stats.TotalTargetBuckets),
                        0,
                        swTotal.Elapsed.TotalSeconds,
                        pps * 60.0,
                        null,
                        null,
                        $"Discover [p{anchorPitchBucket}/{dur}]: {stats.BucketsFull}/{stats.TotalTargetBuckets} full | {stats.TotalActiveHits} hits",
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
                foreach (var (anchorPitchBucket, dur, gateSec, totalSec, dominantReg, slots, flatSigs) in regFlat)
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
                    var poolSeeds = store.GetSamplePoolSeedsForRegister(dominantReg, maxTotal: 48);
                    var seedG = new NativeSidGenome[poolSeeds.Count];
                    var seedF = new NativeFilterSpec[poolSeeds.Count];
                    for (int si = 0; si < poolSeeds.Count; si++)
                    {
                        seedG[si] = poolSeeds[si].Genome;
                        seedF[si] = poolSeeds[si].Filter;
                    }
                    var multiBuf = new NativeDsp.NativeDiscoverMultiHit[slots.Count * 3];
                    int nMulti = NativeDsp.DiscoverGreenfield2v3vBatch(
                        seedG, seedF, anchorPitchBucket, isDrum: false, gateSec, totalSec,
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

                // Drum buckets fill up the same way: measure their real loss as soon as they are full.
                foreach (var slot in drumSlots)
                {
                    if (store.IsBucketFull(slot.BucketKey))
                        EvaluateBucketTrueLoss(store, slot, trueEvalRate, is6581, multispeed, options.Sf2Path, probeCache);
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

        // Final pass: measure the real loss of everything that is still proxy-only (also covers --evaluate-only).
        var pendingKeys = store.GetBucketKeysNeedingEvaluation(1);
        int evalDone = 0;
        foreach (string pk in pendingKeys)
        {
            if (ct.IsCancellationRequested)
                break;
            if (slotByBucket.TryGetValue(pk, out var pslot))
                EvaluateBucketTrueLoss(store, pslot, trueEvalRate, is6581, multispeed, options.Sf2Path, probeCache);
            else
                OnLog?.Invoke($"[sidfont-discover] Bucket {pk}: no target slot in this run, true-loss skipped (bucket {evalDone + 1}/{pendingKeys.Count}).");
            if (++evalDone % 50 == 0)
            {
                OnLog?.Invoke($"[sidfont-discover] true-loss evaluation {evalDone}/{pendingKeys.Count} buckets");
                store.SaveIfDirty();
            }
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

    /// <summary>
    /// Measures the real multi-pitch loss (same references, pitches, velocity band and loss settings as the
    /// forward search) of all proxy-only entries of one bucket and prunes the bucket statistically.
    /// </summary>
    private void EvaluateBucketTrueLoss(
        SidFontBucketStore store,
        DiscoverTargetSlot slot,
        uint sampleRate,
        bool is6581,
        int multispeed,
        string sf2Path,
        Sf2ProbeCache probeCache)
    {
        if (slot.Pitches is not { Length: > 0 } pitches)
        {
            OnLog?.Invoke($"[sidfont-discover] Bucket {slot.BucketKey}: no probe pitches recorded, true-loss skipped.");
            return;
        }
        var pending = store.GetUnevaluated(slot.BucketKey);
        if (pending.Count == 0)
            return;

        // Melodic slots use gate + 0.25 s release tail; drum true-loss uses RenderDynamicDrumProbe (0.32..1.25 s).
        float melodicTotalSec = slot.GateSec + 0.25f;
        float dyn = slot.IsPerc ? 1.0f : VelocityBandToDyn(slot.Velocity);
        var samples = new NativeNoteSample[pitches.Length];
        var refs = new float[pitches.Length][];
        bool anyAudible = false;
        for (int k = 0; k < pitches.Length; k++)
        {
            samples[k] = new NativeNoteSample { MidiPitch = pitches[k], GateSec = slot.GateSec, VelocityDyn = dyn };
            refs[k] = slot.IsPerc
                ? RenderDynamicDrumProbe(sf2Path, pitches[k], sampleRate, gateSec: slot.GateSec, drumKit: 0, probeCache: probeCache)
                : slot.ComboLayers is { Count: >= 2 } layers
                    ? RenderSf2ComboProbe(sf2Path, layers, pitches[k], slot.GateSec, melodicTotalSec, sampleRate, slot.MidiVel, probeCache)
                    : RenderSf2Probe(sf2Path, [slot.Program], pitches[k], slot.GateSec, melodicTotalSec, sampleRate, isPerc: false, slot.MidiVel, probeCache);
            if (!IsWavSilent(refs[k]))
                anyAudible = true;
        }
        if (!anyAudible || refs.Any(r => r.Length == 0))
        {
            OnLog?.Invoke($"[sidfont-discover] Bucket {slot.BucketKey}: no audible SF2 reference, true-loss skipped.");
            return;
        }

        var measured = new (ulong PatchHash, float Loss)[pending.Count];
        if (slot.IsPerc)
        {
            // Drum buckets must be pruned using drum loss (`compute_drum_patch_loss`),
            // never melodic `EvalGenomeLossBatch`, so P25 preserves drum-optimal seeds.
            string modelNorm = is6581 ? "6581" : "8580";
            byte aaFlag = sampleRate >= 44100 ? (byte)1 : (byte)0;
            System.Threading.Tasks.Parallel.For(0, pending.Count, i =>
            {
                var (dG, dF, dHash) = pending[i];
                var dLayer = SidFontLayer.FromNative(in dG, in dF, modelNorm);
                var dTier = new SidFontTier
                {
                    Kind = dF.FiltEnabled != 0 ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v,
                    Voices = 1,
                    Chips = [modelNorm],
                    NeedsFilter = dF.FiltEnabled != 0,
                    Loss = float.PositiveInfinity,
                    TableCost = dLayer.ComputeTableCost(),
                    Layers = [dLayer],
                };
                float dLoss = EvalDrumTierLossEx(refs[0], in samples[0], dTier, sampleRate, is6581, multispeed, aaFlag);
                measured[i] = (dHash, float.IsFinite(dLoss) && dLoss > 0f ? dLoss : float.NaN);
            });
        }
        else
        {
            var genomes = new NativeSidGenome[pending.Count];
            var filters = new NativeFilterSpec[pending.Count];
            for (int i = 0; i < pending.Count; i++)
            {
                genomes[i] = pending[i].Genome;
                filters[i] = pending[i].Filter;
            }

            float[] losses = NativeDsp.EvalGenomeLossBatch(refs, samples, genomes, filters, sampleRate, is6581, multispeed, 1, 0f);
            for (int i = 0; i < pending.Count; i++)
                measured[i] = (pending[i].PatchHash, i < losses.Length && float.IsFinite(losses[i]) && losses[i] > 0f ? losses[i] : float.NaN);
        }
        store.ApplyTrueLossesAndPrune(slot.BucketKey, measured);
    }
}
