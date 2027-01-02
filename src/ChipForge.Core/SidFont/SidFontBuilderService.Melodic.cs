using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChipForge.Core.Autotune;

namespace ChipForge.Core.SidFont;

public sealed partial class SidFontBuilderService
{
    private static readonly bool s_stageProf = Environment.GetEnvironmentVariable("CHIPFORGE_STAGE_PROF") == "1";

    internal static readonly float[] MosDecaySec =
    [
        0.006f, 0.024f, 0.048f, 0.072f,
        0.114f, 0.168f, 0.204f, 0.240f,
        0.300f, 0.750f, 1.500f, 2.400f,
        3.000f, 9.000f, 15.000f, 24.000f,
    ];

    /// <summary>
    /// Resolves Sustain (<c>S</c>) under-identifiability on <c>short</c> (<c>0.18s</c>) cells whenever
    /// a layer's physical MOS decay time <c>T_decay(D)</c> exceeds the training gate and <c>S &gt; 0</c>.
    /// Probes the upper edge of the <c>short</c> bucket (<c>ShortBucketMaxGateSec - 0.01s</c>) against
    /// the real SF2 so genuinely sustaining instruments stay untouched while decaying ones stop
    /// drifting to artificially flat high-<c>S</c> plateaus.
    /// </summary>
    private static bool HasUnderIdentifiedSustain(SidFontTier tier, float shortGateSec)
    {
        if (!float.IsFinite(tier.Loss) || tier.Loss <= 0f || tier.Layers.Count == 0)
            return false;
        for (int li = 0; li < tier.Layers.Count; li++)
        {
            var g = tier.Layers[li].ResolveGenome();
            if (((g.Sr >> 4) & 0x0F) > 0 && MosDecaySec[g.Ad & 0x0F] > shortGateSec)
                return true;
        }
        return false;
    }

    private const double PalFpsExact = 985248.0 / 19656.0;

    private static double GetEffectiveFps(int multispeed) =>
        PalFpsExact * (multispeed == 0 ? 0.5 : Math.Clamp(multispeed, 1, 16));

    private static bool IsVibratoUnderIdentified(in NativeSidGenome g, float shortGateSec, int multispeed)
    {
        if (g.HasVib == 0 && g.VibDelay == 0)
            return false;
        double effFps = GetEffectiveFps(multispeed);
        return (g.VibDelay > 1 ? g.VibDelay - 1 : 0) >= shortGateSec * 0.5 * effFps;
    }

    private static bool HasUnderIdentifiedVibrato(SidFontTier tier, float shortGateSec, int multispeed)
    {
        if (!float.IsFinite(tier.Loss) || tier.Loss <= 0f || tier.Layers.Count == 0)
            return false;
        for (int li = 0; li < tier.Layers.Count; li++)
        {
            var g = tier.Layers[li].ResolveGenome();
            if (IsVibratoUnderIdentified(in g, shortGateSec, multispeed))
                return true;
        }
        return false;
    }

    private static void RefineShortBucketIdentifiability(
        BuildRunContext ctx,
        MelodicWorkItem item,
        int[] progsArr,
        byte midiVel,
        float velDyn,
        float[][] refs,
        NativeNoteSample[] samples,
        List<SidFontTier> candidates)
    {
        bool anySustain = false;
        bool anyVibrato = false;
        for (int ci = 0; ci < candidates.Count; ci++)
        {
            if (!anySustain && HasUnderIdentifiedSustain(candidates[ci], item.GateSec))
                anySustain = true;
            if (!anyVibrato && HasUnderIdentifiedVibrato(candidates[ci], item.GateSec, ctx.Multispeed))
                anyVibrato = true;
            if (anySustain && anyVibrato)
                break;
        }
        if (!anySustain && !anyVibrato)
            return;

        float upperGateSec = (float)(SidFontAutotuneHook.ShortBucketMaxGateSec - 0.01);
        if (upperGateSec <= item.GateSec + 0.02f)
            return;

        float totalUpperSec = upperGateSec + 0.25f;
        var samplesUpper = new NativeNoteSample[item.Pitches.Length];
        var refsUpper = new float[item.Pitches.Length][];
        bool anyUpperAudible = false;
        for (int k = 0; k < item.Pitches.Length; k++)
        {
            samplesUpper[k] = new NativeNoteSample
            {
                MidiPitch = item.Pitches[k],
                GateSec = upperGateSec,
                VelocityDyn = velDyn,
            };
            refsUpper[k] = RenderMelodicItemProbe(ctx, item, progsArr, item.Pitches[k], upperGateSec, totalUpperSec, midiVel);
            if (!IsWavSilent(refsUpper[k]))
                anyUpperAudible = true;
        }
        if (!anyUpperAudible)
            return;

        byte enableAa = ctx.Preset.Options.EnableAaDecimation != 0 ? (byte)1 : (byte)0;
        float Eval(SidFontTier tier, bool isUpper) => EvalMelodicTierLossEx(
            isUpper ? refsUpper : refs,
            isUpper ? samplesUpper : samples,
            tier, ctx.SampleRate, ctx.Is6581, ctx.Multispeed,
            ResolveTierVoicesMode(tier.Kind), enableAaDecimation: enableAa, enableOnsetAlign: 1);

        var preLayers = candidates.Select(c => c.Layers).ToArray();
        if (anySustain)
            RefineShortSustainIdentifiabilityCore(candidates, item.GateSec, Eval);
        if (anyVibrato)
            RefineShortVibratoIdentifiabilityCore(candidates, item.GateSec, totalUpperSec, ctx.Multispeed, Eval);
        MarkMutatedInheritedTiersPolished(candidates, preLayers, ctx.Multispeed);
    }

    internal static void MarkMutatedInheritedTiersPolished(
        List<SidFontTier> candidates,
        IReadOnlyList<IReadOnlyList<SidFontLayer>> preLayers,
        int targetMultispeed)
    {
        int count = Math.Min(candidates.Count, preLayers.Count);
        for (int ci = 0; ci < count; ci++)
        {
            var cand = candidates[ci];
            if (!ReferenceEquals(cand.Layers, preLayers[ci]) && cand.IsInherited)
            {
                candidates[ci] = cand with
                {
                    Origin = SidFontTierOrigins.InheritedPolished,
                    SourceMultispeed = targetMultispeed,
                };
            }
        }
    }

    internal static void RefineShortVibratoIdentifiabilityCore(
        List<SidFontTier> candidates,
        float shortGateSec,
        float upperTotalSec,
        int multispeed,
        Func<SidFontTier, bool, float> evalLoss)
    {
        double effFps = GetEffectiveFps(multispeed);
        int maxUpperFrames = Math.Max(6, (int)Math.Round(upperTotalSec * effFps));
        for (int ci = 0; ci < candidates.Count; ci++)
        {
            var cand = candidates[ci];
            if (!HasUnderIdentifiedVibrato(cand, shortGateSec, multispeed))
                continue;

            var curLayers = cand.Layers.ToArray();
            bool deadCleared = false;
            var probeIndices = new List<int>(curLayers.Length);
            for (int li = 0; li < curLayers.Length; li++)
            {
                var g = curLayers[li].ResolveGenome();
                if (g.HasVib == 0 && g.VibDelay == 0)
                    continue;
                if (g.VibDelay > maxUpperFrames)
                {
                    // Provably dead across the entire short bucket (0..maxUpperFrames ticks,
                    // exact 1:1 parity with canonicalize_dead_vibrato in native/chipforge_dsp).
                    curLayers[li] = curLayers[li].WithVibratoCleared();
                    deadCleared = true;
                }
                else if (IsVibratoUnderIdentified(in g, shortGateSec, multispeed))
                {
                    probeIndices.Add(li);
                }
            }

            if (deadCleared)
            {
                cand = cand with { Layers = [.. curLayers] };
                candidates[ci] = cand;
            }
            if (probeIndices.Count == 0)
                continue;

            // Fresh baseline evaluation so stale Loss values never mask dormant vibrato.
            float bestShort = evalLoss(cand, false);
            if (!float.IsFinite(bestShort) || bestShort <= 0f)
                continue;
            float bestUpper = evalLoss(cand, true);
            if (!float.IsFinite(bestUpper) || bestUpper <= 0f)
                continue;
            float bestObj = 0.5f * bestShort + 0.5f * bestUpper;
            bool changed = deadCleared;

            foreach (int li in probeIndices)
            {
                SidFontLayer origLayer = curLayers[li];
                curLayers[li] = origLayer.WithVibratoCleared();
                var probeTier = cand with { Layers = [.. curLayers] };
                float cShort = evalLoss(probeTier, false);
                float cUpper = evalLoss(probeTier, true);
                if (float.IsFinite(cShort) && cShort > 0f && float.IsFinite(cUpper) && cUpper > 0f)
                {
                    float cObj = 0.5f * cShort + 0.5f * cUpper;
                    // Prefer the simpler vibrato-free patch when clearing ties or improves the
                    // short + upper-bucket objective (eliminates unvalidated dormant landmines).
                    if (cObj <= bestObj + 1e-3f)
                    {
                        bestShort = cShort;
                        bestUpper = cUpper;
                        bestObj = cObj;
                        changed = true;
                        continue;
                    }
                }
                curLayers[li] = origLayer;
            }

            if (changed)
            {
                candidates[ci] = cand with
                {
                    Layers = [.. curLayers],
                    Loss = bestShort,
                    LossBreakdown = null,
                    LoudnessDb = null,
                    SpecDeltaDb = null,
                    SpecCorr2D = null,
                    CrossEvalMatrix = null,
                    QualityProfile = null,
                };
            }
        }
    }

    internal static void RefineShortSustainIdentifiabilityCore(
        List<SidFontTier> candidates,
        float shortGateSec,
        Func<SidFontTier, bool, float> evalLoss)
    {
        for (int ci = 0; ci < candidates.Count; ci++)
        {
            var cand = candidates[ci];
            if (!HasUnderIdentifiedSustain(cand, shortGateSec))
                continue;

            // Re-evaluate both short (0.18s) and upper-bucket (0.44s) baselines freshly so
            // potentially stale Loss values on ExistingCell.Tiers can never skew the comparison.
            float baseShort = evalLoss(cand, false);
            if (!float.IsFinite(baseShort) || baseShort <= 0f)
                continue;
            float baseUpper = evalLoss(cand, true);
            if (!float.IsFinite(baseUpper) || baseUpper <= 0f)
                continue;

            var curLayers = cand.Layers.ToArray();
            float bestShort = baseShort;
            float bestUpper = baseUpper;
            float bestObj = 0.5f * bestShort + 0.5f * bestUpper;
            bool changed = false;

            for (int li = 0; li < curLayers.Length; li++)
            {
                var g = curLayers[li].ResolveGenome();
                int d = g.Ad & 0x0F;
                int curS = (g.Sr >> 4) & 0x0F;
                if (curS <= 0 || MosDecaySec[d] <= shortGateSec)
                    continue;

                SidFontLayer origLayer = curLayers[li];
                int chosenS = curS;
                float chosenShort = bestShort;
                float chosenUpper = bestUpper;
                float chosenObj = bestObj;
                float prevObj = bestObj;
                int worsenStreak = 0;

                for (int candS = curS - 1; candS >= 0; candS--)
                {
                    curLayers[li] = origLayer.WithSustain(candS);
                    var probeTier = cand with { Layers = [.. curLayers] };
                    float cShort = evalLoss(probeTier, false);
                    if (!float.IsFinite(cShort) || cShort <= 0f)
                        continue;
                    float cUpper = evalLoss(probeTier, true);
                    if (!float.IsFinite(cUpper) || cUpper <= 0f)
                        continue;
                    float cObj = 0.5f * cShort + 0.5f * cUpper;
                    if (cObj < chosenObj - 1e-3f)
                    {
                        chosenObj = cObj;
                        chosenS = candS;
                        chosenShort = cShort;
                        chosenUpper = cUpper;
                        worsenStreak = 0;
                    }
                    else if (cObj > prevObj + 1e-3f)
                    {
                        worsenStreak++;
                        if (worsenStreak >= 3 && cUpper > chosenUpper + 0.05f)
                            break;
                    }
                    else
                    {
                        worsenStreak = 0;
                    }
                    prevObj = cObj;
                }

                if (chosenS != curS)
                {
                    curLayers[li] = origLayer.WithSustain(chosenS);
                    bestShort = chosenShort;
                    bestUpper = chosenUpper;
                    bestObj = chosenObj;
                    changed = true;
                }
                else
                {
                    curLayers[li] = origLayer;
                }
            }

            if (changed)
            {
                candidates[ci] = cand with
                {
                    Layers = [.. curLayers],
                    Loss = bestShort,
                    LossBreakdown = null,
                    LoudnessDb = null,
                    SpecDeltaDb = null,
                    SpecCorr2D = null,
                    CrossEvalMatrix = null,
                    QualityProfile = null,
                };
            }
        }
    }

    private void ProcessMelodicItem(
        BuildRunContext ctx,
        MelodicWorkItem item,
        int workerId,
        bool forceNativeOverride = false,
        bool mvOnlyOverride = false,
        bool ignoreWarmSeedOverride = false)
    {
        NativeFilterSpec sectionFilter = ctx.SectionFilter;
            bool forceNative = item.ForceNative || forceNativeOverride;
            bool onlyMv = ctx.Options.OnlyMultiVoiceCandidates || mvOnlyOverride;
            if (ctx.Ct.IsCancellationRequested) return;
            try { _pauseGate.Wait(ctx.Ct); } catch (OperationCanceledException) { return; }
            if (ctx.Ct.IsCancellationRequested) return;

            if (ctx.Options.LimitMinutes > 0.0 && ctx.SwTotal.Elapsed.TotalMinutes >= ctx.Options.LimitMinutes)
            {
                Interlocked.Exchange(ref ctx.StoppedByTimeLimit, 1);
                return;
            }

            string prefix = item.ComboLayers is { Count: >= 2 }
                ? (item.EntryId.StartsWith("combo:", StringComparison.OrdinalIgnoreCase)
                    ? item.EntryId
                    : $"CMB({SidFontEntry.BuildComboProgramKey(item.ComboLayers.Select(l => l.Program))})")
                : $"GM{item.Program:D3}";
            string label = string.Equals(item.Vel, "mid", StringComparison.OrdinalIgnoreCase)
                ? $"{prefix}[{item.Reg}/{item.Dur}]"
                : $"{prefix}[{item.Reg}/{item.Dur}/{item.Vel}]";
            byte midiVel = (byte)VelocityBandToMidi(item.Vel);
            float velDyn = VelocityBandToDyn(item.Vel);
            try
            {
                NativeDsp.chipforge_set_worker_slot(workerId);
                var spTotal = s_stageProf ? System.Diagnostics.Stopwatch.StartNew() : null;
                long spProbeMs = 0, sp1vMs = 0, spCs23Ms = 0, spCs46Ms = 0, spCeTargetsMs = 0, spCeEvalMs = 0, spSaveMs = 0;
                long spMark = 0;
                OnCellStarted?.Invoke(item.SlotIndex, workerId, item.EntryId, item.CellKey);
                ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.Sf2Probe);
                int[] progsArr = [item.Program];


                if (!item.LegatoRepairOnly)
                {
                    if (TryHandleSustainedAlias(ctx, item, workerId, label, midiVel, velDyn, progsArr, forceNative))
                        return;
                }

                float totalSec = item.GateSec + 0.25f;
                int centerIdx = item.Pitches.Length / 2;
                int centerPitch = item.Pitches[centerIdx];
                float[]? precomputedCenterRef = null;
                if (!item.LegatoRepairOnly
                    && TryHandleVelocityInvariantAlias(ctx, item, workerId, label, midiVel, velDyn, progsArr, totalSec, centerPitch, forceNative, out precomputedCenterRef))
                    return;


                string probeCeTargetKey = item.ComboLayers is { Count: >= 2 }
                    ? BuildComboTargetCacheKey(item.ComboLayers)
                    : $"gm:{item.Program}";
                float[][]? cachedTargetRefs = null;
                if ((ctx.CrossEvalTargetsCache.TryGetValue(probeCeTargetKey, out var probeLazyTargets) && probeLazyTargets.IsValueCreated)
                    || (ctx.CrossEvalTargetsCache.TryGetValue(item.EntryId, out probeLazyTargets) && probeLazyTargets.IsValueCreated))
                {
                    string expectedRetrigKey = SidFontCellKey.Format(item.Reg, item.Dur, item.Vel, "retrigger");
                    foreach (var ceTarget in probeLazyTargets.Value)
                    {
                        if (string.Equals(ceTarget.RetrigKey, expectedRetrigKey, StringComparison.OrdinalIgnoreCase)
                            && ceTarget.Refs.Length == item.Pitches.Length
                            && ceTarget.Samples.Length == item.Pitches.Length)
                        {
                            bool match = true;
                            for (int pk = 0; pk < item.Pitches.Length; pk++)
                            {
                                if (ceTarget.Samples[pk].MidiPitch != item.Pitches[pk]
                                    || Math.Abs(ceTarget.Samples[pk].GateSec - item.GateSec) >= 1e-6f
                                    || Math.Abs(ceTarget.Samples[pk].VelocityDyn - velDyn) >= 1e-6f)
                                {
                                    match = false;
                                    break;
                                }
                            }
                            if (match)
                            {
                                cachedTargetRefs = ceTarget.Refs;
                                break;
                            }
                        }
                    }
                }

                var samples = new NativeNoteSample[item.Pitches.Length];
                var refs = new float[item.Pitches.Length][];
                for (int k = 0; k < item.Pitches.Length; k++)
                {
                    samples[k] = new NativeNoteSample
                    {
                        MidiPitch = item.Pitches[k],
                        GateSec = item.GateSec,
                        VelocityDyn = velDyn,
                    };
                    refs[k] = (k == centerIdx && precomputedCenterRef is not null)
                        ? precomputedCenterRef
                        : (cachedTargetRefs is not null
                            ? cachedTargetRefs[k]
                            : RenderMelodicItemProbe(ctx, item, progsArr, item.Pitches[k], item.GateSec, totalSec, midiVel));
                }

                bool allSilent = true;
                for (int k = 0; k < refs.Length; k++)
                {
                    if (!IsWavSilent(refs[k]))
                    {
                        allSilent = false;
                        break;
                    }
                }
                if (allSilent)
                {
                    HandleSilentMelodicProbe(ctx, item, workerId, label);
                    return;
                }

                SidFontVisualRecord? existingCenterVis = null;
                if (item.ExistingCell?.VisualId is int existingVisId)
                {
                    lock (ctx.Sync)
                    {
                        if (existingVisId >= 0 && existingVisId < ctx.Visuals.Count)
                            existingCenterVis = ctx.Visuals[existingVisId];
                    }
                }
                SidFontVisualRecord? visualRec = ctx.Options.IncludeVisuals && existingCenterVis is null
                    ? SidFontVisuals.ComputeVisualRecord(refs[refs.Length / 2], (int)ctx.SampleRate)
                    : null;


                if (item.LegatoRepairOnly)
                {
                    ProcessMelodicLegatoRepairOnly(
                        ctx, item, workerId, label, refs, samples, velDyn,
                        centerIdx, centerPitch, existingCenterVis, visualRec);
                    return;
                }

                if (TryHandleCrossCellAnchorAlias(ctx, item, workerId, label, refs, samples, forceNative, onlyMv))
                    return;


                bool hasBest = false;
                NativeSidGenome bestGenome = default;
                float bestLoss = float.PositiveInfinity;

                var searchOpts = ctx.Preset.Options;
                searchOpts.MaxInnerThreads = ctx.MaxInnerThreads;
                searchOpts.TargetLoss = ctx.TargetLoss;
                searchOpts.UseNeuralSeeds = ctx.Options.UseNeuralSeeds ? (byte)1 : (byte)0;
                if (ctx.Restarts > 1)
                {
                    searchOpts.Restarts = (byte)Math.Clamp(ctx.Restarts, 1, 255);
                    searchOpts.ParallelRestarts = 1;
                }
                else
                {
                    searchOpts.Restarts = 1;
                    searchOpts.ParallelRestarts = 0;
                }
                int effectiveRestarts = Math.Max(1, (int)searchOpts.Restarts);

                // Targeted 2V/3V-only pass: skip cells already well-solved in 1V or already having 2V/3V
                if (ctx.Options.OnlyMultiVoiceCandidates && item.ExistingCell is not null && item.ExistingCell.Tiers.Count > 0)
                {
                    float exBest = item.ExistingCell.Tiers.Min(t => t.Loss);
                    bool hasMv = item.ExistingCell.Tiers.Any(t => t.Kind is SidFontTierKinds.SameChip2v or SidFontTierKinds.SameChip3v);
                    if (exBest < 0.22f || hasMv)
                    {
                        HandleMvNotNeededSkip(ctx, item, workerId, label, exBest);
                        return;
                    }
                }

                (NativeSidGenome Genome, NativeFilterSpec Filter, float Loss)? warmSeed = null;
                if (!ignoreWarmSeedOverride)
                {
                    lock (ctx.Sync)
                    {
                        if (ctx.EntryMap.TryGetValue(item.EntryId, out var curEntry) && curEntry.Cells.Count > 0)
                            warmSeed = SelectCrossCellSeedWithLoss(curEntry.Cells, item.Reg, item.Dur, item.Vel);
                        else if (item.ExistingCell is not null)
                            warmSeed = SelectCrossCellSeedWithLoss([item.ExistingCell], item.Reg, item.Dur, item.Vel);
                    }
                }

                // SF2 neighbor similarity warm-start: reuse solved genome from a near-identical timbre
                float[] specSig = ComputeFastSpectrumSig(refs[centerIdx]);
                string sigBucket = $"{item.Reg}|{item.Dur}|{item.Vel}";
                (NativeSidGenome Genome, NativeFilterSpec Filter, float Loss)? neighborSeed = null;
                List<string>? neighborDonorEntryIds = null;
                if (ctx.NeighborCache.TryGetValue(sigBucket, out var nList))
                {
                    bool wantNeighborWarm = !ignoreWarmSeedOverride && (warmSeed is null || ctx.Options.BucketDrainOnly) && !onlyMv;
                    bool wantCrossDonors = ctx.BucketStore is not null;
                    if (wantNeighborWarm || wantCrossDonors)
                    {
                        lock (nList)
                        {
                            float bestCos = 0.992f;
                            foreach (var nb in nList)
                            {
                                float cos = CosineSim(specSig, nb.Sig);
                                if (wantNeighborWarm && cos >= bestCos)
                                {
                                    bestCos = cos;
                                    neighborSeed = (nb.Genome, nb.Filter, nb.Loss);
                                }
                                if (wantCrossDonors
                                    && cos >= 0.99f
                                    && !string.Equals(nb.EntryId, item.EntryId, StringComparison.OrdinalIgnoreCase))
                                {
                                    neighborDonorEntryIds ??= [];
                                    neighborDonorEntryIds.Add(nb.EntryId);
                                }
                            }
                        }
                    }
                }

                static bool AddUniqueSeed(List<NativeSidGenome> list, in NativeSidGenome g, int maxCount = 8)
                {
                    for (int si = 0; si < list.Count; si++)
                    {
                        var cur = list[si];
                        if (GenomesEqual(in cur, in g))
                            return true;
                    }
                    if (list.Count >= maxCount)
                        return false;
                    list.Add(g);
                    return true;
                }

                bool wantCompact = ctx.Options.Compact && !ctx.Options.OnlyMultiVoiceCandidates;
                NativeSidGenome? dryCompact2G = null;
                float dryCompact2L = float.PositiveInfinity;
                NativeSidGenome? dryCompact4G = null;
                float dryCompact4L = float.PositiveInfinity;

                SidFontTier? bestMvTier = !onlyMv && item.ExistingCell is not null
                    ? item.ExistingCell.Tiers
                        .Where(t => t.Voices >= 2 && t.Layers.Count >= 2)
                        .OrderBy(t => t.Loss)
                        .FirstOrDefault()
                    : null;

                string bucketKey = $"{item.EntryId}|{item.CellKey}";
                int bucketFetchCount = Math.Max(16, (int)searchOpts.Restarts * 2);
                var bucketSeeds = ctx.BucketStore is { } bsPre
                    ? bsPre.GetUnconsumedSeeds(bucketKey, maxCount: bucketFetchCount)
                    : [];
                var eliteSeeds = ctx.BucketStore is { } bsElites
                    ? bsElites.GetElites(bucketKey)
                    : [];
                if (ctx.BucketStore is { } bsCross && bucketSeeds.Count < 8 && neighborDonorEntryIds is { Count: > 0 })
                {
                    var excludeHashes = new HashSet<ulong>(bucketSeeds.Count + eliteSeeds.Count);
                    foreach (var s in bucketSeeds)
                        excludeHashes.Add(s.PatchHash);
                    foreach (var e in eliteSeeds)
                        excludeHashes.Add(e.PatchHash);
                    var donorBucketKeys = neighborDonorEntryIds
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Select(donorId => SidFontBucketStore.FormatBucketKey(donorId, item.CellKey));
                    var crossSeeds = bsCross.GetCrossEntrySeeds(
                        donorBucketKeys,
                        excludeHashes,
                        maxCount: Math.Max(8, bucketFetchCount - bucketSeeds.Count));
                    if (crossSeeds.Count > 0)
                    {
                        foreach (var cs in crossSeeds)
                        {
                            if (bsCross.IsConsumed(bucketKey, cs.PatchHash))
                                continue;
                            bucketSeeds.Add(cs);
                        }
                    }
                }
                HashSet<ulong>? screenedBucketHashes = null;

                // Fast path for targeted 2V/3V pass when 1V genome already exists
                if (ctx.Options.BucketDrainOnly)
                {
                    hasBest = false;
                    effectiveRestarts = 1;
                }
                else if (onlyMv && warmSeed is { } existingWarm && item.ExistingCell is not null)
                {
                    hasBest = true;
                    bestGenome = existingWarm.Genome;
                    bestLoss = item.ExistingCell.Tiers.Where(t => t.Voices == 1).Select(t => t.Loss).DefaultIfEmpty(float.PositiveInfinity).Min();
                    effectiveRestarts = 1;
                }
                else if (neighborSeed is { } nbSeed)
                {
                    ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.Search1v);
                    OnWorkerPassChanged?.Invoke(workerId, 1, 1, nbSeed.Loss);
                    var nbOpts = searchOpts;
                    nbOpts.Restarts = (byte)Math.Clamp((int)searchOpts.Restarts / 2, 1, 255);
                    nbOpts.ParallelRestarts = nbOpts.Restarts > 1 ? (byte)1 : (byte)0;
                    uint nbIters = (uint)Math.Max(200, ctx.Iters / 2);
                    int maxNbSeeds = Math.Max(4, (int)nbOpts.Restarts);
                    var nbSeeds = new List<NativeSidGenome>(maxNbSeeds);
                    AddUniqueSeed(nbSeeds, in nbSeed.Genome, maxNbSeeds);
                    foreach (var (eG, eF, _, _, isRm) in eliteSeeds)
                    {
                        if (!isRm && eF.FiltEnabled == 0)
                            AddUniqueSeed(nbSeeds, in eG, maxNbSeeds);
                    }
                    var (nbG, _, nbLoss, nbC2G, nbC2L, nbC4G, nbC4L) = OptimizeInstrumentMultiSeedEx(
                        refs, samples, nbSeeds, ctx.SectionFilter,
                        nbIters, item.BaseSeed ^ 0x4E42_5345_4544UL, ctx.SampleRate, ctx.Is6581,
                        in nbOpts, wantCompact: wantCompact, multispeed: ctx.Multispeed, voicesMode: 1, brightness: 0f);
                    hasBest = true;
                    bestGenome = nbG;
                    bestLoss = nbLoss;
                    dryCompact2G = nbC2G;
                    dryCompact2L = nbC2L;
                    dryCompact4G = nbC4G;
                    dryCompact4L = nbC4L;
                    effectiveRestarts = Math.Max(1, (int)nbOpts.Restarts);
                    ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.Search1v, bestLoss);
                }
                else
                {
                    int maxActiveSeeds = Math.Max(4, (int)searchOpts.Restarts);
                    var activeSeeds = item.SeedCandidates;
                    if (activeSeeds.Count > maxActiveSeeds)
                    {
                        activeSeeds = activeSeeds
                            .Select(sc =>
                            {
                                var sg = sc.SeedGenome;
                                float l = EvalGenomeLoss(
                                    refs, samples, in sg, in sectionFilter,
                                    ctx.SampleRate, ctx.Is6581, ctx.Multispeed, 1);
                                return (Seed: sc, Loss: float.IsFinite(l) ? l : float.MaxValue);
                            })
                            .OrderBy(x => x.Loss)
                            .Take(maxActiveSeeds)
                            .Select(x => x.Seed)
                            .ToList();
                    }

                    ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.Search1v);

                    bool didDeltaPath = false;
                    if (!forceNative && !ignoreWarmSeedOverride && !onlyMv && warmSeed is { } wsDelta && item.ExistingCell is null)
                    {
                        didDeltaPath = true;
                        var deltaSeeds = new List<NativeSidGenome>(2);
                        AddUniqueSeed(deltaSeeds, in wsDelta.Genome);
                        if (activeSeeds.Count > 0)
                            AddUniqueSeed(deltaSeeds, activeSeeds[0].SeedGenome);

                        var deltaOpts = searchOpts;
                        int deltaRestarts = Math.Clamp((int)searchOpts.Restarts / 2, 1, 255);
                        deltaOpts.Restarts = (byte)deltaRestarts;
                        deltaOpts.ParallelRestarts = deltaRestarts > 1 ? (byte)1 : (byte)0;
                        uint deltaIters = (uint)Math.Max(180, ctx.Iters / 4);

                        OnWorkerPassChanged?.Invoke(workerId, 1, 1, wsDelta.Loss);
                        var (deltaG, _, deltaLoss, dC2G, dC2L, dC4G, dC4L) = OptimizeInstrumentMultiSeedEx(
                            refs, samples, deltaSeeds, ctx.SectionFilter,
                            deltaIters, item.BaseSeed ^ 0x4445_4C54_4131UL, ctx.SampleRate, ctx.Is6581,
                            in deltaOpts, wantCompact: wantCompact, multispeed: ctx.Multispeed, voicesMode: 1, brightness: 0f);

                        hasBest = float.IsFinite(deltaLoss);
                        bestGenome = deltaG;
                        bestLoss = deltaLoss;
                        dryCompact2G = dC2G;
                        dryCompact2L = dC2L;
                        dryCompact4G = dC4G;
                        dryCompact4L = dC4L;
                        effectiveRestarts = Math.Max(1, (int)deltaOpts.Restarts);
                        ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.Search1v, hasBest ? bestLoss : null);

                        bool escalate = !float.IsFinite(deltaLoss) || (deltaLoss > wsDelta.Loss + 0.08f || deltaLoss > wsDelta.Loss * 1.35f);
                        if (escalate && !(ctx.TargetLoss > 0f && hasBest && bestLoss <= ctx.TargetLoss))
                        {
                            int maxFullSeeds = Math.Max(8, (int)searchOpts.Restarts);
                            var fullSeeds = new List<NativeSidGenome>(maxFullSeeds);
                            if (hasBest)
                                AddUniqueSeed(fullSeeds, in deltaG, maxFullSeeds);
                            AddUniqueSeed(fullSeeds, in wsDelta.Genome, maxFullSeeds);
                            foreach (var (eG, eF, _, _, isRm) in eliteSeeds)
                            {
                                if (!isRm && eF.FiltEnabled == 0)
                                    AddUniqueSeed(fullSeeds, in eG, maxFullSeeds);
                            }
                            foreach (var sc in activeSeeds)
                                AddUniqueSeed(fullSeeds, sc.SeedGenome, maxFullSeeds);
                            int fullDryBucket = 0;
                            int maxBucketAdd = Math.Max(4, (int)searchOpts.Restarts);
                            foreach (var (bG, bF, bHash, _, isRm) in bucketSeeds)
                            {
                                if (!isRm && bF.FiltEnabled == 0)
                                {
                                    if (AddUniqueSeed(fullSeeds, in bG, maxFullSeeds))
                                        (screenedBucketHashes ??= []).Add(bHash);
                                    if (++fullDryBucket >= maxBucketAdd) break;
                                }
                            }

                            OnWorkerPassChanged?.Invoke(workerId, 1, 1, hasBest ? bestLoss : null);
                            var (fullG, _, fullLoss, fC2G, fC2L, fC4G, fC4L) = OptimizeInstrumentMultiSeedEx(
                                refs, samples, fullSeeds, ctx.SectionFilter,
                                (uint)ctx.Iters, item.BaseSeed, ctx.SampleRate, ctx.Is6581,
                                in searchOpts, wantCompact: wantCompact, multispeed: ctx.Multispeed, voicesMode: 1, brightness: 0f);
                            effectiveRestarts = Math.Max(1, (int)searchOpts.Restarts);
                            if (!hasBest || (float.IsFinite(fullLoss) && fullLoss < bestLoss))
                            {
                                hasBest = true;
                                bestGenome = fullG;
                                bestLoss = fullLoss;
                                dryCompact2G = fC2G;
                                dryCompact2L = fC2L;
                                dryCompact4G = fC4G;
                                dryCompact4L = fC4L;
                                ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.Search1v, bestLoss);
                            }
                        }
                    }

                    if (!didDeltaPath)
                    {
                        int maxDrySeeds = Math.Max(8, (int)searchOpts.Restarts);
                        var drySeeds = new List<NativeSidGenome>(maxDrySeeds);
                        if (warmSeed is { } wsDry && !ctx.Options.OnlyMultiVoiceCandidates)
                            AddUniqueSeed(drySeeds, in wsDry.Genome, maxDrySeeds);
                        foreach (var (eG, eF, _, _, isRm) in eliteSeeds)
                        {
                            if (!isRm && eF.FiltEnabled == 0)
                                AddUniqueSeed(drySeeds, in eG, maxDrySeeds);
                        }
                        foreach (var sc in activeSeeds)
                            AddUniqueSeed(drySeeds, sc.SeedGenome, maxDrySeeds);
                        int dryBucketAdded = 0;
                        int maxDryBucketAdd = Math.Max(4, (int)searchOpts.Restarts);
                        foreach (var (bG, bF, bHash, _, isRm) in bucketSeeds)
                        {
                            if (!isRm && bF.FiltEnabled == 0)
                            {
                                if (AddUniqueSeed(drySeeds, in bG, maxDrySeeds))
                                    (screenedBucketHashes ??= []).Add(bHash);
                                if (++dryBucketAdded >= maxDryBucketAdd) break;
                            }
                        }
                        if (bestMvTier is not null)
                        {
                            for (int li = 1; li < bestMvTier.Layers.Count; li++)
                            {
                                var secG = bestMvTier.Layers[li].ResolveGenome();
                                AddUniqueSeed(drySeeds, in secG, maxDrySeeds);
                            }
                        }
                        if (drySeeds.Count == 0)
                        {
                            var fallbackG = new NativeSidGenome
                            {
                                Ad = 0x09,
                                Sr = 0xA0,
                                GateTimer = Gt2Constants.DefaultGateTimer,
                                FirstWave = Gt2Constants.FirstWaveTestGate,
                                WtLen = 1,
                                WtLoop = -1,
                                PtInit = 0x0800,
                                RingModRatio = 1.498f,
                                MaxGateSec = -1f,
                                DurRows = -1,
                            };
                            unsafe { fallbackG.WtWave[0] = 0x41; fallbackG.WtNote[0] = 0x00; }
                            drySeeds.Add(fallbackG);
                        }

                        OnWorkerPassChanged?.Invoke(workerId, 1, 1, null);
                        var (multiG, _, multiLoss, mC2G, mC2L, mC4G, mC4L) = OptimizeInstrumentMultiSeedEx(
                            refs, samples, drySeeds, ctx.SectionFilter,
                            (uint)ctx.Iters, item.BaseSeed, ctx.SampleRate, ctx.Is6581,
                            in searchOpts, wantCompact: wantCompact, multispeed: ctx.Multispeed, voicesMode: 1, brightness: 0f);
                        hasBest = true;
                        bestGenome = multiG;
                        bestLoss = multiLoss;
                        dryCompact2G = mC2G;
                        dryCompact2L = mC2L;
                        dryCompact4G = mC4G;
                        dryCompact4L = mC4L;
                        ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.Search1v, bestLoss);
                    }
                }

                SidFontTier? warmFilteredTier = null;
                NativeSidGenome warmFilteredGenome = default;
                NativeFilterSpec warmFilteredFilter = default;
                NativeSidGenome? filtCompact2G = null;
                float filtCompact2L = float.PositiveInfinity;
                NativeSidGenome? filtCompact4G = null;
                float filtCompact4L = float.PositiveInfinity;
                bool hasFiltCompact = false;

                if (!ctx.Options.OnlyMultiVoiceCandidates && neighborSeed is null && !(ctx.TargetLoss > 0f && hasBest && bestLoss <= ctx.TargetLoss))
                {
                    var filtCandidates = new List<(NativeSidGenome Genome, NativeFilterSpec Filter)>(4);
                    if (warmSeed is { } wsFilt && wsFilt.Filter.FiltEnabled != 0)
                        filtCandidates.Add((wsFilt.Genome, wsFilt.Filter));
                    foreach (var (eG, eF, _, _, isRm) in eliteSeeds)
                    {
                        if (!isRm && eF.FiltEnabled != 0)
                            filtCandidates.Add((eG, eF));
                    }
                    if (!ctx.Options.BucketDrainOnly)
                    {
                        int filtBucketAdded = 0;
                        int maxFiltBucketAdd = Math.Max(3, (int)searchOpts.Restarts);
                        foreach (var (bG, bF, bHash, _, isRm) in bucketSeeds)
                        {
                            if (!isRm && bF.FiltEnabled != 0)
                            {
                                filtCandidates.Add((bG, bF));
                                (screenedBucketHashes ??= []).Add(bHash);
                                if (++filtBucketAdded >= maxFiltBucketAdd) break;
                            }
                        }
                    }
                    if (bestMvTier is not null)
                    {
                        for (int li = 1; li < bestMvTier.Layers.Count; li++)
                        {
                            var secLayer = bestMvTier.Layers[li];
                            var secF = secLayer.ResolveFilter();
                            if (secF.FiltEnabled != 0)
                                filtCandidates.Add((secLayer.ResolveGenome(), secF));
                        }
                    }

                    if (filtCandidates.Count > 0)
                    {
                        var chosenFilt = filtCandidates[0];
                        if (filtCandidates.Count > 1)
                        {
                            var fcGenomes = new NativeSidGenome[filtCandidates.Count];
                            var fcFilters = new NativeFilterSpec[filtCandidates.Count];
                            for (int fci = 0; fci < filtCandidates.Count; fci++)
                            {
                                fcGenomes[fci] = filtCandidates[fci].Genome;
                                fcFilters[fci] = filtCandidates[fci].Filter;
                            }
                            float[] fcLosses = NativeDsp.EvalGenomeLossBatch(
                                refs, samples, fcGenomes, fcFilters,
                                ctx.SampleRate, ctx.Is6581, ctx.Multispeed, voicesMode: 1, brightness: 0f);
                            float bestInitF = float.PositiveInfinity;
                            for (int fci = 0; fci < filtCandidates.Count; fci++)
                            {
                                float fl = fcLosses[fci];
                                if (float.IsFinite(fl) && fl < bestInitF)
                                {
                                    bestInitF = fl;
                                    chosenFilt = filtCandidates[fci];
                                }
                            }
                        }

                        var wfOpts = searchOpts;
                        int wfRestarts = Math.Clamp((int)searchOpts.Restarts / 2, 1, 255);
                        wfOpts.Restarts = (byte)wfRestarts;
                        wfOpts.ParallelRestarts = wfRestarts > 1 ? (byte)1 : (byte)0;
                        uint wfIters = (uint)Math.Max(180, ctx.Iters / 2);
                        var wfSeeds = new List<NativeSidGenome>(Math.Max(1, filtCandidates.Count));
                        AddUniqueSeed(wfSeeds, in chosenFilt.Genome, Math.Max(8, wfRestarts));
                        foreach (var fc in filtCandidates)
                            AddUniqueSeed(wfSeeds, in fc.Genome, Math.Max(8, wfRestarts));
                        var (warmFiltG, _, warmFiltLoss, wfC2G, wfC2L, wfC4G, wfC4L) = OptimizeInstrumentMultiSeedEx(
                            refs, samples, wfSeeds, chosenFilt.Filter,
                            wfIters, item.BaseSeed ^ 0x46494C54_53454544UL, ctx.SampleRate, ctx.Is6581,
                            in wfOpts, wantCompact: wantCompact, multispeed: ctx.Multispeed, voicesMode: 1, brightness: 0f);
                        if (float.IsFinite(warmFiltLoss))
                        {
                            warmFilteredGenome = warmFiltG;
                            warmFilteredFilter = chosenFilt.Filter;
                            filtCompact2G = wfC2G;
                            filtCompact2L = wfC2L;
                            filtCompact4G = wfC4G;
                            filtCompact4L = wfC4L;
                            hasFiltCompact = wantCompact;
                            var wfLayer = SidFontLayer.FromNative(in warmFiltG, in chosenFilt.Filter, ctx.ModelNorm);
                            warmFilteredTier = new SidFontTier
                            {
                                Kind = SidFontTierKinds.Filtered1v,
                                Voices = 1,
                                Chips = [ctx.ModelNorm],
                                NeedsFilter = true,
                                Loss = warmFiltLoss,
                                TableCost = wfLayer.ComputeTableCost(),
                                Layers = [wfLayer],
                            };
                        }
                    }
                }

                var candidates = new List<SidFontTier>(7);
                var dryLayer = SidFontLayer.FromNative(in bestGenome, in sectionFilter, ctx.ModelNorm);
                var dryCost = dryLayer.ComputeTableCost();
                if (float.IsFinite(bestLoss))
                {
                    candidates.Add(new SidFontTier
                    {
                        Kind = SidFontTierKinds.Dry1v,
                        Voices = 1,
                        Chips = [ctx.ModelNorm],
                        NeedsFilter = false,
                        Loss = bestLoss,
                        TableCost = dryCost,
                        Layers = [dryLayer],
                    });
                }
                if (warmFilteredTier is not null)
                    candidates.Add(warmFilteredTier);

                spProbeMs = spTotal?.ElapsedMilliseconds ?? 0;
                NativeSidGenome winner1vG = bestGenome;
                NativeFilterSpec winner1vF = ctx.SectionFilter;
                float winner1vLoss = bestLoss;
                float currentBest = bestLoss;

                if (warmFilteredTier is not null && warmFilteredTier.Loss < winner1vLoss)
                {
                    winner1vG = warmFilteredGenome;
                    winner1vF = warmFilteredFilter;
                    winner1vLoss = warmFilteredTier.Loss;
                    currentBest = Math.Min(currentBest, warmFilteredTier.Loss);
                }

                var pendingConsumeHashes = new List<(string BucketKey, ulong Hash)>();
                if (ctx.BucketStore is { } bucketStore)
                {
                    var evaluated1v = new List<(float Loss, NativeSidGenome Genome, NativeFilterSpec Filter)>(bucketSeeds.Count);
                    var evaluatedRm = new List<(float Loss, NativeSidGenome Genome, NativeFilterSpec Filter)>(bucketSeeds.Count);
                    SidFontTier? bestBucketDry = null;
                    SidFontTier? bestBucketFilt = null;
                    SidFontTier? bestBucketSc2v = null;
                    var toEval1v = new List<(NativeSidGenome Genome, NativeFilterSpec Filter)>(bucketSeeds.Count);
                    var toEval2v = new List<(NativeSidGenome Genome, NativeFilterSpec Filter)>(bucketSeeds.Count);
                    foreach (var (bG, bF, bHash, _, isRm) in bucketSeeds)
                    {
                        if (ctx.Options.OnlyMissing1v && isRm)
                            continue;
                        pendingConsumeHashes.Add((bucketKey, bHash));
                        // In normal mode after Search1v, 1V Dry & Filtered bucket seeds that were actually
                        // screened in drySeeds/fullSeeds/filtCandidates do not need a duplicate Zero-Shot eval.
                        if (screenedBucketHashes is not null && screenedBucketHashes.Contains(bHash) && !isRm)
                            continue;
                        if (isRm)
                            toEval2v.Add((bG, bF));
                        else
                            toEval1v.Add((bG, bF));
                    }
                    if (ctx.Options.BucketDrainOnly)
                    {
                        foreach (var (eG, eF, _, _, isRm) in eliteSeeds)
                        {
                            if (!isRm)
                                toEval1v.Add((eG, eF));
                        }
                        if (neighborSeed is { } drainNb)
                            toEval1v.Add((drainNb.Genome, drainNb.Filter));
                    }

                    void EvalBucketBatch(List<(NativeSidGenome Genome, NativeFilterSpec Filter)> list, bool isRm)
                    {
                        if (list.Count == 0) return;
                        float[] losses;
                        if (list.Count == 1)
                        {
                            var g0 = list[0].Genome;
                            var f0 = list[0].Filter;
                            losses = [NativeDsp.EvalGenomeLoss(
                                refs, samples, in g0, in f0, ctx.SampleRate, ctx.Is6581, ctx.Multispeed,
                                voicesMode: 1, brightness: 0f)];
                        }
                        else
                        {
                            var bGenomes = new NativeSidGenome[list.Count];
                            var bFilters = new NativeFilterSpec[list.Count];
                            for (int bi = 0; bi < list.Count; bi++)
                            {
                                bGenomes[bi] = list[bi].Genome;
                                bFilters[bi] = list[bi].Filter;
                            }
                            losses = NativeDsp.EvalGenomeLossBatch(
                                refs, samples, bGenomes, bFilters,
                                ctx.SampleRate, ctx.Is6581, ctx.Multispeed,
                                voicesMode: 1, brightness: 0f);
                        }

                        for (int bi = 0; bi < list.Count; bi++)
                        {
                            var (bG, bF) = list[bi];
                            float bLoss = losses[bi];
                            if (!float.IsFinite(bLoss) || bLoss <= 0f) continue;

                            var bLayer = SidFontLayer.FromNative(in bG, in bF, ctx.ModelNorm);
                            bool actualRm = isRm && bLayer.HasModBits();
                            if (actualRm)
                                evaluatedRm.Add((bLoss, bG, bF));
                            else
                                evaluated1v.Add((bLoss, bG, bF));
                            currentBest = Math.Min(currentBest, bLoss);
                            if (!actualRm && bF.FiltEnabled == 0 && bLoss < bestLoss)
                            {
                                bestLoss = bLoss;
                                bestGenome = bG;
                                hasBest = true;
                            }
                            if (!actualRm && bLoss < winner1vLoss)
                            {
                                winner1vG = bG;
                                winner1vF = bF;
                                winner1vLoss = bLoss;
                                hasFiltCompact = false;
                            }
                            var bTier = new SidFontTier
                            {
                                Kind = actualRm ? SidFontTierKinds.SameChip2v : (bF.FiltEnabled != 0 ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v),
                                Voices = actualRm ? 2 : 1,
                                Chips = [ctx.ModelNorm],
                                NeedsFilter = bF.FiltEnabled != 0,
                                Loss = bLoss,
                                TableCost = bLayer.ComputeTableCost(),
                                Layers = [bLayer],
                            };
                            if (actualRm)
                            {
                                if (bestBucketSc2v is null || bLoss < bestBucketSc2v.Loss)
                                    bestBucketSc2v = bTier;
                            }
                            else if (bF.FiltEnabled != 0)
                            {
                                if (bestBucketFilt is null || bLoss < bestBucketFilt.Loss)
                                    bestBucketFilt = bTier;
                            }
                            else
                            {
                                if (bestBucketDry is null || bLoss < bestBucketDry.Loss)
                                    bestBucketDry = bTier;
                            }
                        }
                    }

                    EvalBucketBatch(toEval1v, isRm: false);
                    if (!ctx.Options.OnlyMissing1v)
                        EvalBucketBatch(toEval2v, isRm: true);
                    if (bestBucketDry is not null) candidates.Add(bestBucketDry);
                    if (bestBucketFilt is not null) candidates.Add(bestBucketFilt);
                    if (!ctx.Options.OnlyMissing1v && bestBucketSc2v is not null) candidates.Add(bestBucketSc2v);
                    if (ctx.Options.BucketDrainOnly && (evaluated1v.Count > 0 || (ctx.Options.SameChipMultiVoice && !ctx.Options.OnlyMissing1v && evaluatedRm.Count > 0)))
                    {
                        evaluated1v.Sort((a, b) => a.Loss.CompareTo(b.Loss));
                        int polishCount1v = Math.Min(Math.Max(1, (int)searchOpts.Restarts), evaluated1v.Count);
                        int polishCountRm = (ctx.Options.SameChipMultiVoice && !ctx.Options.OnlyMissing1v)
                            ? Math.Min(64, Math.Min(Math.Max(1, (int)searchOpts.Restarts), evaluatedRm.Count))
                            : 0;
                        effectiveRestarts = Math.Max(1, Math.Max(polishCount1v, polishCountRm));
                        var drainOpts = searchOpts;
                        drainOpts.UseNeuralSeeds = 0;
                        drainOpts.EnableAnalyticalSeeds = 1;
                        drainOpts.WildcardPct = 0;
                        drainOpts.SkipCoarseSweep = 1;

                        var dryBucketSeeds = new List<NativeSidGenome>(polishCount1v);
                        var filtBucketGenomes = new List<NativeSidGenome>(polishCount1v);
                        var filtBucketFilters = new List<NativeFilterSpec>(polishCount1v);
                        for (int pi = 0; pi < polishCount1v; pi++)
                        {
                            var (_, candG, candF) = evaluated1v[pi];
                            if (candF.FiltEnabled == 0)
                            {
                                AddUniqueSeed(dryBucketSeeds, in candG, Math.Max(8, polishCount1v));
                            }
                            else
                            {
                                filtBucketGenomes.Add(candG);
                                filtBucketFilters.Add(candF);
                            }
                        }

                        int totalPasses = (filtBucketGenomes.Count > 0 ? 1 : 0)
                            + (evaluated1v.Count > 0 ? 1 : 0)
                            + (polishCountRm > 0 ? 1 : 0);
                        int passIdx = 0;

                        if (filtBucketGenomes.Count > 0)
                        {
                            var filtOpts = drainOpts;
                            filtOpts.Restarts = (byte)Math.Clamp(filtBucketGenomes.Count, 1, 255);
                            filtOpts.ParallelRestarts = filtBucketGenomes.Count > 1 ? (byte)1 : (byte)0;
                            OnWorkerPassChanged?.Invoke(workerId, ++passIdx, totalPasses, float.IsFinite(currentBest) ? currentBest : null);
                            var (polG, polF, polL) = NativeDsp.OptimizeInstrumentMultiSeedPairsEx(
                                refs, samples, filtBucketGenomes.ToArray(), filtBucketFilters.ToArray(),
                                (uint)ctx.Iters, item.BaseSeed ^ 0x4452_4149_4E31UL, ctx.SampleRate, ctx.Is6581,
                                in filtOpts, multispeed: ctx.Multispeed, voicesMode: 1, brightness: 0f);
                            if (float.IsFinite(polL))
                            {
                                NativeFilterSpec normPolF = polF.FiltEnabled == 0 ? default : polF;
                                if (polL < winner1vLoss)
                                {
                                    winner1vG = polG;
                                    winner1vF = normPolF;
                                    winner1vLoss = polL;
                                    hasFiltCompact = false;
                                }
                                if (normPolF.FiltEnabled == 0 && polL < bestLoss)
                                {
                                    bestLoss = polL;
                                    bestGenome = polG;
                                    hasBest = true;
                                }
                                currentBest = Math.Min(currentBest, polL);
                                var polLayer = SidFontLayer.FromNative(in polG, in normPolF, ctx.ModelNorm);
                                candidates.Add(new SidFontTier
                                {
                                    Kind = normPolF.FiltEnabled != 0 ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v,
                                    Voices = 1,
                                    Chips = [ctx.ModelNorm],
                                    NeedsFilter = normPolF.FiltEnabled != 0,
                                    Loss = polL,
                                    TableCost = polLayer.ComputeTableCost(),
                                    Layers = [polLayer],
                                });
                            }
                        }

                        // Always polish Dry 1V (from dry bucket seeds or best 1V winners) so Dry1v & Minimal/Compact tiers are never skipped or unpolished
                        var dryPolishSeeds = new List<NativeSidGenome>(Math.Max(1, polishCount1v));
                        foreach (var dg in dryBucketSeeds)
                            AddUniqueSeed(dryPolishSeeds, in dg, Math.Max(8, polishCount1v));
                        if (dryPolishSeeds.Count == 0 && !float.IsInfinity(winner1vLoss))
                        {
                            AddUniqueSeed(dryPolishSeeds, in winner1vG, Math.Max(8, polishCount1v));
                            for (int pi = 0; pi < polishCount1v && dryPolishSeeds.Count < polishCount1v; pi++)
                            {
                                var (_, candG, _) = evaluated1v[pi];
                                AddUniqueSeed(dryPolishSeeds, in candG, Math.Max(8, polishCount1v));
                            }
                        }
                        if (dryPolishSeeds.Count > 0)
                        {
                            var drySeedF = default(NativeFilterSpec);
                            var dryPolishOpts = drainOpts;
                            dryPolishOpts.Restarts = (byte)Math.Clamp(dryPolishSeeds.Count, 1, 255);
                            dryPolishOpts.ParallelRestarts = dryPolishSeeds.Count > 1 ? (byte)1 : (byte)0;
                            OnWorkerPassChanged?.Invoke(workerId, ++passIdx, totalPasses, float.IsFinite(currentBest) ? currentBest : null);
                            var (dryPolG, _, dryPolL, dC2G, dC2L, dC4G, dC4L) = OptimizeInstrumentMultiSeedEx(
                                refs, samples, dryPolishSeeds, drySeedF,
                                (uint)ctx.Iters, item.BaseSeed ^ 0x4452_5931_5631UL, ctx.SampleRate, ctx.Is6581,
                                in dryPolishOpts, wantCompact: wantCompact, multispeed: ctx.Multispeed, voicesMode: 1, brightness: 0f);
                            if (float.IsFinite(dryPolL))
                            {
                                if (dryPolL < bestLoss || !hasBest)
                                {
                                    bestLoss = dryPolL;
                                    bestGenome = dryPolG;
                                    hasBest = true;
                                }
                                if (wantCompact)
                                {
                                    if (float.IsFinite(dC2L) && dC2L < dryCompact2L)
                                    {
                                        dryCompact2L = dC2L;
                                        dryCompact2G = dC2G;
                                    }
                                    if (float.IsFinite(dC4L) && dC4L < dryCompact4L)
                                    {
                                        dryCompact4L = dC4L;
                                        dryCompact4G = dC4G;
                                    }
                                }
                                currentBest = Math.Min(currentBest, dryPolL);
                                if (dryPolL < winner1vLoss)
                                {
                                    winner1vG = dryPolG;
                                    winner1vF = drySeedF;
                                    winner1vLoss = dryPolL;
                                }
                                var drainDryLayer = SidFontLayer.FromNative(in dryPolG, in drySeedF, ctx.ModelNorm);
                                candidates.Add(new SidFontTier
                                {
                                    Kind = SidFontTierKinds.Dry1v,
                                    Voices = 1,
                                    Chips = [ctx.ModelNorm],
                                    NeedsFilter = false,
                                    Loss = dryPolL,
                                    TableCost = drainDryLayer.ComputeTableCost(),
                                    Layers = [drainDryLayer],
                                });
                            }
                        }

                        if (polishCountRm > 0)
                        {
                            evaluatedRm.Sort((a, b) => a.Loss.CompareTo(b.Loss));
                            var rmBucketGenomes = new NativeSidGenome[polishCountRm];
                            var rmBucketFilters = new NativeFilterSpec[polishCountRm];
                            for (int ri = 0; ri < polishCountRm; ri++)
                            {
                                rmBucketGenomes[ri] = evaluatedRm[ri].Genome;
                                rmBucketFilters[ri] = evaluatedRm[ri].Filter;
                            }
                            var rmOpts = drainOpts;
                            rmOpts.Restarts = (byte)Math.Clamp(polishCountRm, 1, 255);
                            rmOpts.ParallelRestarts = polishCountRm > 1 ? (byte)1 : (byte)0;
                            OnWorkerPassChanged?.Invoke(workerId, ++passIdx, totalPasses, float.IsFinite(currentBest) ? currentBest : null);
                            var (rmPolG, rmPolF, rmPolL) = NativeDsp.PolishRingmodSeedsEx(
                                refs, samples, rmBucketGenomes, rmBucketFilters,
                                ctx.SampleRate, ctx.Is6581, in rmOpts, multispeed: ctx.Multispeed, brightness: 0f);
                            if (float.IsFinite(rmPolL))
                            {
                                NativeFilterSpec normRmF = rmPolF.FiltEnabled == 0 ? default : rmPolF;
                                var rmLayer = SidFontLayer.FromNative(in rmPolG, in normRmF, ctx.ModelNorm);
                                if (rmLayer.HasModBits())
                                {
                                    currentBest = Math.Min(currentBest, rmPolL);
                                    candidates.Add(new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.SameChip2v,
                                        Voices = 2,
                                        Chips = [ctx.ModelNorm],
                                        NeedsFilter = normRmF.FiltEnabled != 0,
                                        Loss = rmPolL,
                                        TableCost = rmLayer.ComputeTableCost(),
                                        Layers = [rmLayer],
                                    });
                                }
                            }
                        }
                    }
                }

                if (wantCompact && hasBest && float.IsFinite(bestLoss))
                {
                    var effDryCost = SidFontLayer.FromNative(in bestGenome, in sectionFilter, ctx.ModelNorm).ComputeTableCost();
                    if (effDryCost.WtRows > 2 || effDryCost.WtRows > 4)
                    {
                        ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.Compact, bestLoss);
                        if (effDryCost.WtRows > 2)
                        {
                            var proj2G = TruncateGenomeWt(bestGenome, 2);
                            float proj2L = EvalGenomeLoss(refs, samples, in proj2G, in sectionFilter, ctx.SampleRate, ctx.Is6581, ctx.Multispeed);
                            if (float.IsFinite(proj2L) && (!dryCompact2G.HasValue || !float.IsFinite(dryCompact2L) || proj2L < dryCompact2L))
                            {
                                dryCompact2G = proj2G;
                                dryCompact2L = proj2L;
                            }
                        }
                        if (effDryCost.WtRows > 2 && dryCompact2G is { } c2G && float.IsFinite(dryCompact2L))
                        {
                            var minLayer = SidFontLayer.FromNative(in c2G, in sectionFilter, ctx.ModelNorm);
                            var minCost = minLayer.ComputeTableCost();
                            if (minCost.WtRows <= 2)
                            {
                                candidates.Add(new SidFontTier
                                {
                                    Kind = SidFontTierKinds.Minimal,
                                    Voices = 1,
                                    Chips = [ctx.ModelNorm],
                                    NeedsFilter = ctx.SectionFilter.FiltEnabled != 0,
                                    Loss = dryCompact2L,
                                    TableCost = minCost,
                                    Layers = [minLayer],
                                });
                            }
                        }
                        if (effDryCost.WtRows > 4)
                        {
                            var proj4G = TruncateGenomeWt(bestGenome, 4);
                            float proj4L = EvalGenomeLoss(refs, samples, in proj4G, in sectionFilter, ctx.SampleRate, ctx.Is6581, ctx.Multispeed);
                            if (float.IsFinite(proj4L) && (!dryCompact4G.HasValue || !float.IsFinite(dryCompact4L) || proj4L < dryCompact4L))
                            {
                                dryCompact4G = proj4G;
                                dryCompact4L = proj4L;
                            }
                        }
                        if (effDryCost.WtRows > 4 && dryCompact4G is { } c4G && float.IsFinite(dryCompact4L))
                        {
                            var cmpLayer = SidFontLayer.FromNative(in c4G, in sectionFilter, ctx.ModelNorm);
                            var cmpCost = cmpLayer.ComputeTableCost();
                            if (cmpCost.WtRows <= 4)
                            {
                                candidates.Add(new SidFontTier
                                {
                                    Kind = SidFontTierKinds.Compact,
                                    Voices = 1,
                                    Chips = [ctx.ModelNorm],
                                    NeedsFilter = ctx.SectionFilter.FiltEnabled != 0,
                                    Loss = dryCompact4L,
                                    TableCost = cmpCost,
                                    Layers = [cmpLayer],
                                });
                            }
                        }
                    }
                }

                bool hasVarRm = false;
                NativeSidGenome varRmG = default;
                NativeFilterSpec varRmF = default;
                float varRmL = float.PositiveInfinity;

                if (ctx.Options.Effort is not AutotuneEffort.Fast && !(ctx.TargetLoss > 0f && currentBest <= ctx.TargetLoss))
                {
                    if (!ctx.Options.OnlyMissing1v && (ctx.Options.SameChipMultiVoice || ctx.Options.CrossSid) && (!float.IsInfinity(bestLoss) || !float.IsInfinity(winner1vLoss)))
                    {
                        var varSeed = !float.IsInfinity(bestLoss) ? bestGenome : winner1vG;
                        OnWorkerPassChanged?.Invoke(workerId, 1, 1, currentBest);
                        ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.FilterGrid, currentBest);
                        var varRes = RefineInstrumentVariantsEx(
                            refs, samples, varSeed, ctx.SampleRate, ctx.Is6581, in searchOpts,
                            multispeed: ctx.Multispeed, brightness: 0f);

                        if (varRes.HasFiltered1v != 0)
                        {
                            if (varRes.Filtered1vLoss < winner1vLoss)
                            {
                                winner1vG = varRes.Filtered1vGenome;
                                winner1vF = varRes.Filtered1vFilter;
                                winner1vLoss = varRes.Filtered1vLoss;
                                hasFiltCompact = false;
                            }
                            currentBest = Math.Min(currentBest, varRes.Filtered1vLoss);
                            var fLayer = SidFontLayer.FromNative(in varRes.Filtered1vGenome, in varRes.Filtered1vFilter, ctx.ModelNorm);
                            candidates.Add(new SidFontTier
                            {
                                Kind = SidFontTierKinds.Filtered1v,
                                Voices = 1,
                                Chips = [ctx.ModelNorm],
                                NeedsFilter = varRes.Filtered1vFilter.FiltEnabled != 0,
                                Loss = varRes.Filtered1vLoss,
                                TableCost = fLayer.ComputeTableCost(),
                                Layers = [fLayer],
                            });
                        }
                        if (varRes.Has2v != 0 || varRes.Has3v != 0)
                            ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.SameChipMultiVoice, currentBest);

                        if (varRes.HasRmCand != 0 && float.IsFinite(varRes.RmCandLoss))
                        {
                            hasVarRm = true;
                            varRmG = varRes.RmCandGenome;
                            varRmF = varRes.RmCandFilter;
                            varRmL = varRes.RmCandLoss;
                        }
                        if (ctx.Options.SameChipMultiVoice && varRes.Has2v != 0)
                        {
                            currentBest = Math.Min(currentBest, varRes.V2Loss);
                            var l2 = SidFontLayer.FromNative(in varRes.V2Genome, in varRes.V2Filter, ctx.ModelNorm);
                            candidates.Add(new SidFontTier
                            {
                                Kind = SidFontTierKinds.SameChip2v,
                                Voices = 2,
                                Chips = [ctx.ModelNorm],
                                NeedsFilter = varRes.V2Filter.FiltEnabled != 0,
                                Loss = varRes.V2Loss,
                                TableCost = l2.ComputeTableCost(),
                                Layers = [l2],
                            });
                        }
                        if (ctx.Options.SameChipMultiVoice && varRes.Has3v != 0)
                        {
                            currentBest = Math.Min(currentBest, varRes.V3Loss);
                            var l3 = SidFontLayer.FromNative(in varRes.V3Genome, in varRes.V3Filter, ctx.ModelNorm);
                            candidates.Add(new SidFontTier
                            {
                                Kind = SidFontTierKinds.SameChip3v,
                                Voices = 3,
                                Chips = [ctx.ModelNorm],
                                NeedsFilter = varRes.V3Filter.FiltEnabled != 0,
                                Loss = varRes.V3Loss,
                                TableCost = l3.ComputeTableCost(),
                                Layers = [l3],
                            });
                        }
                    }
                    else if (hasBest && float.IsFinite(bestLoss) && (warmFilteredTier is null || warmFilteredTier.Loss > bestLoss - 0.005f) && !ctx.Options.OnlyMultiVoiceCandidates)
                    {
                        // Fast 1V filtered pass (GPU analytic filter grid + top-2 polish) without 2V/3V same-chip search
                        OnWorkerPassChanged?.Invoke(workerId, 1, 1, currentBest);
                        ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.FilterGrid, currentBest);
                        var (filtG, filtSpec, filtLoss, hasFiltered) = RefineFiltered1vEx(
                            refs, samples, bestGenome, ctx.SampleRate, ctx.Is6581, in searchOpts,
                            multispeed: ctx.Multispeed, brightness: 0f);
                        if (hasFiltered && float.IsFinite(filtLoss) && filtLoss > 0f)
                        {
                            if (filtLoss < winner1vLoss)
                            {
                                winner1vG = filtG;
                                winner1vF = filtSpec;
                                winner1vLoss = filtLoss;
                                hasFiltCompact = false;
                            }
                            currentBest = Math.Min(currentBest, filtLoss);
                            var fLayer = SidFontLayer.FromNative(in filtG, in filtSpec, ctx.ModelNorm);
                            candidates.Add(new SidFontTier
                            {
                                Kind = SidFontTierKinds.Filtered1v,
                                Voices = 1,
                                Chips = [ctx.ModelNorm],
                                NeedsFilter = filtSpec.FiltEnabled != 0,
                                Loss = filtLoss,
                                TableCost = fLayer.ComputeTableCost(),
                                Layers = [fLayer],
                            });
                        }
                    }
                }

                if (wantCompact && winner1vF.FiltEnabled != 0)
                {
                    var filtCost = SidFontLayer.FromNative(in winner1vG, in winner1vF, ctx.ModelNorm).ComputeTableCost();
                    bool hasComplexFilter = HasComplexFilter(in winner1vF);

                    void TryAddBestFilteredCompactTier(
                        string kind,
                        byte maxWtRows,
                        NativeSidGenome? optGenome,
                        float optLoss,
                        bool tryStaticFilter)
                    {
                        SidFontTier? bestCompactTier = null;
                        void Consider(in NativeSidGenome g, in NativeFilterSpec f, float loss)
                        {
                            if (!float.IsFinite(loss) || loss <= 0f)
                                return;
                            var layer = SidFontLayer.FromNative(in g, in f, ctx.ModelNorm);
                            var cost = layer.ComputeTableCost();
                            if (cost.WtRows > maxWtRows)
                                return;
                            if (bestCompactTier is null || loss < bestCompactTier.Loss)
                            {
                                bestCompactTier = new SidFontTier
                                {
                                    Kind = kind,
                                    Voices = 1,
                                    Chips = [ctx.ModelNorm],
                                    NeedsFilter = true,
                                    Loss = loss,
                                    TableCost = cost,
                                    Layers = [layer],
                                };
                            }
                        }

                        if (optGenome is { } og)
                            Consider(in og, in winner1vF, optLoss);

                        var projG = TruncateGenomeWt(winner1vG, maxWtRows);
                        float projL = EvalGenomeLoss(refs, samples, in projG, in winner1vF, ctx.SampleRate, ctx.Is6581, ctx.Multispeed);
                        Consider(in projG, in winner1vF, projL);

                        if (tryStaticFilter && hasComplexFilter)
                        {
                            var staticF = SimplifyStaticFilter(in winner1vF);
                            float staticL = EvalGenomeLoss(refs, samples, in projG, in staticF, ctx.SampleRate, ctx.Is6581, ctx.Multispeed);
                            Consider(in projG, in staticF, staticL);
                        }

                        if (bestCompactTier is not null)
                            candidates.Add(bestCompactTier);
                    }

                    if (filtCost.WtRows > 2 || hasComplexFilter)
                    {
                        NativeSidGenome? optMinG = null;
                        float optMinL = float.PositiveInfinity;
                        if (hasFiltCompact)
                        {
                            if (filtCost.WtRows > 2 && filtCompact2G is { } fc2G && float.IsFinite(filtCompact2L))
                            {
                                optMinG = fc2G;
                                optMinL = filtCompact2L;
                            }
                        }
                        else if (filtCost.WtRows > 2 && winner1vLoss < bestLoss - 0.005f)
                        {
                            var minFOpts = searchOpts;
                            minFOpts.MaxWtRows = 2;
                            minFOpts.Restarts = 1;
                            minFOpts.ParallelRestarts = 0;
                            minFOpts.Population = 8;
                            minFOpts.SweepCountsInBudget = 0;
                            var minFSeed = TruncateGenomeWt(winner1vG, 2);
                            var (minFG, _, minFLoss) = OptimizeInstrumentEx(
                                refs, samples, minFSeed, winner1vF,
                                (uint)Math.Max(40, ctx.Iters / 12), item.BaseSeed + 41, ctx.SampleRate, ctx.Is6581,
                                in minFOpts, multispeed: ctx.Multispeed, voicesMode: 1, brightness: 0f);
                            optMinG = minFG;
                            optMinL = minFLoss;
                        }
                        TryAddBestFilteredCompactTier(SidFontTierKinds.Minimal, 2, optMinG, optMinL, tryStaticFilter: true);
                    }

                    if (filtCost.WtRows > 4)
                    {
                        NativeSidGenome? optCmpG = null;
                        float optCmpL = float.PositiveInfinity;
                        if (hasFiltCompact)
                        {
                            if (filtCompact4G is { } fc4G && float.IsFinite(filtCompact4L))
                            {
                                optCmpG = fc4G;
                                optCmpL = filtCompact4L;
                            }
                        }
                        else if (winner1vLoss < bestLoss - 0.005f)
                        {
                            var cmpFOpts = searchOpts;
                            cmpFOpts.MaxWtRows = 4;
                            cmpFOpts.Restarts = 1;
                            cmpFOpts.ParallelRestarts = 0;
                            cmpFOpts.Population = 8;
                            cmpFOpts.SweepCountsInBudget = 0;
                            var cmpFSeed = TruncateGenomeWt(winner1vG, 4);
                            var (cmpFG, _, cmpFLoss) = OptimizeInstrumentEx(
                                refs, samples, cmpFSeed, winner1vF,
                                (uint)Math.Max(40, ctx.Iters / 12), item.BaseSeed + 53, ctx.SampleRate, ctx.Is6581,
                                in cmpFOpts, multispeed: ctx.Multispeed, voicesMode: 1, brightness: 0f);
                            optCmpG = cmpFG;
                            optCmpL = cmpFLoss;
                        }
                        TryAddBestFilteredCompactTier(SidFontTierKinds.Compact, 4, optCmpG, optCmpL, tryStaticFilter: false);
                    }
                }

                var nbBucket = ctx.NeighborCache.GetOrAdd(sigBucket, _ => []);
                lock (nbBucket)
                {
                    if (nbBucket.Count < 64 && float.IsFinite(currentBest))
                        nbBucket.Add((item.EntryId, specSig, winner1vG, winner1vF, currentBest));
                }

                sp1vMs = (spTotal?.ElapsedMilliseconds ?? 0) - spProbeMs;
                if (!ctx.Options.OnlyMissing1v && ctx.Options.CrossSid && !(ctx.TargetLoss > 0f && currentBest <= ctx.TargetLoss))
                {
                    if (float.IsInfinity(winner1vLoss) && item.ExistingCell is { Tiers.Count: > 0 } exCell)
                    {
                        var exTier = exCell.Tiers.Where(t => t.Voices == 1 && t.Layers.Count > 0)
                            .OrderBy(t => t.Loss)
                            .FirstOrDefault() ?? exCell.Tiers.OrderBy(t => t.Loss).FirstOrDefault();
                        if (exTier is { Layers.Count: > 0 })
                        {
                            winner1vG = exTier.Layers[0].ResolveGenome();
                            winner1vF = exTier.Layers[0].ResolveFilter();
                            winner1vLoss = exTier.Loss;
                            currentBest = Math.Min(currentBest, exTier.Loss);
                        }
                    }
                    OnWorkerPassChanged?.Invoke(workerId, 1, 1, currentBest);
                    ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.CrossSid, currentBest);
                    string crossBucketKey = $"{item.EntryId}|{item.CellKey}";
                    var extra1vSeeds = ctx.BucketStore?.GetTopSeeds(crossBucketKey, maxCount: Math.Max(32, (int)searchOpts.Restarts * 2));
                    if (eliteSeeds.Count > 0)
                    {
                        extra1vSeeds ??= new List<(NativeSidGenome Genome, NativeFilterSpec Filter)>(eliteSeeds.Count);
                        foreach (var (eG, eF, _, _, isRm) in eliteSeeds)
                        {
                            if (!isRm)
                                extra1vSeeds.Add((eG, eF));
                        }
                    }
                    var extraMultiHits = ctx.BucketStore?.GetTopMultiSeeds(
                        crossBucketKey,
                        max2v: Math.Max(6, (int)searchOpts.Restarts),
                        max3v: Math.Max(4, (int)searchOpts.Restarts / 2));
                    var crossOpts = searchOpts;
                    if (ctx.Options.BucketDrainOnly || (extraMultiHits is { Count: > 0 }))
                        crossOpts.EnableGreenfield = 0;
                    spMark = spTotal?.ElapsedMilliseconds ?? 0;
                    var crossRes = RefineCrossSidVariantsEx(
                        refs, samples, winner1vG, winner1vF, ctx.SampleRate, ctx.Is6581, in crossOpts,
                        multispeed: ctx.Multispeed, brightness: 0f,
                        extra1vSeeds: extra1vSeeds, extraMultiHits: extraMultiHits);
                    if (ctx.BucketStore is { } crossMultiStore && extraMultiHits is { Count: > 0 })
                    {
                        foreach (var mh in extraMultiHits)
                            crossMultiStore.MarkMultiConsumed(crossBucketKey, mh.ComboHash, compactConsumed: true);
                    }

                    if (crossRes.HasCross2v != 0)
                    {
                        currentBest = Math.Min(currentBest, crossRes.Cross2vLoss);
                        var cl0 = SidFontLayer.FromNative(in crossRes.Cross2vGenome0, in crossRes.Cross2vFilter0, ctx.ModelNorm, crossRes.Cross2vDetuneCents0, crossRes.Cross2vLayerVol0);
                        var cl1 = SidFontLayer.FromNative(in crossRes.Cross2vGenome1, in crossRes.Cross2vFilter1, ctx.ModelNorm, crossRes.Cross2vDetuneCents1, crossRes.Cross2vLayerVol1);
                        candidates.Add(new SidFontTier
                        {
                            Kind = SidFontTierKinds.CrossSid2v,
                            Voices = 2,
                            Chips = [ctx.ModelNorm, ctx.ModelNorm],
                            NeedsFilter = crossRes.Cross2vFilter0.FiltEnabled != 0 || crossRes.Cross2vFilter1.FiltEnabled != 0,
                            Loss = crossRes.Cross2vLoss,
                            TableCost = CombineTableCost(cl0.ComputeTableCost(), cl1.ComputeTableCost()),
                            Layers = [cl0, cl1],
                        });
                    }
                    if (crossRes.HasCross3v != 0)
                    {
                        currentBest = Math.Min(currentBest, crossRes.Cross3vLoss);
                        var cl0 = SidFontLayer.FromNative(in crossRes.Cross3vGenome0, in crossRes.Cross3vFilter0, ctx.ModelNorm, crossRes.Cross3vDetuneCents0, crossRes.Cross3vLayerVol0);
                        var cl1 = SidFontLayer.FromNative(in crossRes.Cross3vGenome1, in crossRes.Cross3vFilter1, ctx.ModelNorm, crossRes.Cross3vDetuneCents1, crossRes.Cross3vLayerVol1);
                        var cl2 = SidFontLayer.FromNative(in crossRes.Cross3vGenome2, in crossRes.Cross3vFilter2, ctx.ModelNorm, crossRes.Cross3vDetuneCents2, crossRes.Cross3vLayerVol2);
                        candidates.Add(new SidFontTier
                        {
                            Kind = SidFontTierKinds.CrossSid3v,
                            Voices = 3,
                            Chips = [ctx.ModelNorm, ctx.ModelNorm, ctx.ModelNorm],
                            NeedsFilter = crossRes.Cross3vFilter0.FiltEnabled != 0 || crossRes.Cross3vFilter1.FiltEnabled != 0 || crossRes.Cross3vFilter2.FiltEnabled != 0,
                            Loss = crossRes.Cross3vLoss,
                            TableCost = CombineTableCost(cl0.ComputeTableCost(), cl1.ComputeTableCost(), cl2.ComputeTableCost()),
                            Layers = [cl0, cl1, cl2],
                        });
                    }

                    spCs23Ms = (spTotal?.ElapsedMilliseconds ?? 0) - spMark;
                    var bestRm2vTier = candidates
                        .Concat(item.ExistingCell?.Tiers ?? [])
                        .Where(t => t.Kind == SidFontTierKinds.SameChip2v && t.Layers.Count == 1 && t.Layers[0].HasModBits())
                        .OrderBy(t => t.Loss)
                        .FirstOrDefault();
                    bool hasRm2v = bestRm2vTier is not null || hasVarRm;
                    bool useVarRm = hasVarRm && (bestRm2vTier is null || varRmL < bestRm2vTier.Loss);
                    NativeSidGenome rm2vG = useVarRm ? varRmG : (bestRm2vTier is not null ? bestRm2vTier.Layers[0].ResolveGenome() : default);
                    NativeFilterSpec rm2vF = useVarRm ? varRmF : (bestRm2vTier is not null ? bestRm2vTier.Layers[0].ResolveFilter() : default);
                    float rm2vL = useVarRm ? varRmL : (bestRm2vTier is not null ? bestRm2vTier.Loss : float.PositiveInfinity);

                    if (hasRm2v)
                    {
                        spMark = spTotal?.ElapsedMilliseconds ?? 0;
                        NativeCrossSidVariantsResult modCrossRes;
                        unsafe
                        {
                            int nRef = refs.Length;
                            var handles = new GCHandle[nRef];
                            var ptrs = new float*[nRef];
                            var lens = new nuint[nRef];
                            try
                            {
                                for (int ri = 0; ri < nRef; ri++)
                                {
                                    handles[ri] = GCHandle.Alloc(refs[ri], GCHandleType.Pinned);
                                    ptrs[ri] = (float*)handles[ri].AddrOfPinnedObject();
                                    lens[ri] = (nuint)refs[ri].Length;
                                }
                                fixed (float** ppW = ptrs)
                                fixed (nuint* pL = lens)
                                fixed (NativeNoteSample* pS = samples)
                                {
                                    int rcMod = NativeDsp.chipforge_refine_cross_sid_mod_variants_ex(
                                        in crossRes, winner1vLoss,
                                        in rm2vG, in rm2vF, rm2vL,
                                        ppW, pL, pS, (nuint)nRef,
                                        ctx.SampleRate, ctx.Is6581 ? (byte)1 : (byte)0, ctx.Multispeed, 0f,
                                        in searchOpts, out modCrossRes);
                                    if (rcMod != 0)
                                        modCrossRes = default;
                                }
                            }
                            finally
                            {
                                for (int ri = 0; ri < nRef; ri++)
                                    if (handles[ri].IsAllocated) handles[ri].Free();
                            }
                        }
                        if (modCrossRes.HasCross2v != 0 && float.IsFinite(modCrossRes.Cross2vLoss))
                        {
                            currentBest = Math.Min(currentBest, modCrossRes.Cross2vLoss);
                            var cl0 = SidFontLayer.FromNative(in modCrossRes.Cross2vGenome0, in modCrossRes.Cross2vFilter0, ctx.ModelNorm, modCrossRes.Cross2vDetuneCents0, modCrossRes.Cross2vLayerVol0);
                            var cl1 = SidFontLayer.FromNative(in modCrossRes.Cross2vGenome1, in modCrossRes.Cross2vFilter1, ctx.ModelNorm, modCrossRes.Cross2vDetuneCents1, modCrossRes.Cross2vLayerVol1);
                            candidates.Add(new SidFontTier
                            {
                                Kind = SidFontTierKinds.CrossSid4v,
                                Voices = 4,
                                Chips = [ctx.ModelNorm, ctx.ModelNorm],
                                NeedsFilter = modCrossRes.Cross2vFilter0.FiltEnabled != 0 || modCrossRes.Cross2vFilter1.FiltEnabled != 0,
                                Loss = modCrossRes.Cross2vLoss,
                                TableCost = CombineTableCost(cl0.ComputeTableCost(), cl1.ComputeTableCost()),
                                Layers = [cl0, cl1],
                            });
                        }
                        if (modCrossRes.HasCross3v != 0 && float.IsFinite(modCrossRes.Cross3vLoss))
                        {
                            currentBest = Math.Min(currentBest, modCrossRes.Cross3vLoss);
                            var cl0 = SidFontLayer.FromNative(in modCrossRes.Cross3vGenome0, in modCrossRes.Cross3vFilter0, ctx.ModelNorm, modCrossRes.Cross3vDetuneCents0, modCrossRes.Cross3vLayerVol0);
                            var cl1 = SidFontLayer.FromNative(in modCrossRes.Cross3vGenome1, in modCrossRes.Cross3vFilter1, ctx.ModelNorm, modCrossRes.Cross3vDetuneCents1, modCrossRes.Cross3vLayerVol1);
                            var cl2 = SidFontLayer.FromNative(in modCrossRes.Cross3vGenome2, in modCrossRes.Cross3vFilter2, ctx.ModelNorm, modCrossRes.Cross3vDetuneCents2, modCrossRes.Cross3vLayerVol2);
                            candidates.Add(new SidFontTier
                            {
                                Kind = SidFontTierKinds.CrossSid6v,
                                Voices = 6,
                                Chips = [ctx.ModelNorm, ctx.ModelNorm, ctx.ModelNorm],
                                NeedsFilter = modCrossRes.Cross3vFilter0.FiltEnabled != 0 || modCrossRes.Cross3vFilter1.FiltEnabled != 0 || modCrossRes.Cross3vFilter2.FiltEnabled != 0,
                                Loss = modCrossRes.Cross3vLoss,
                                TableCost = CombineTableCost(cl0.ComputeTableCost(), cl1.ComputeTableCost(), cl2.ComputeTableCost()),
                                Layers = [cl0, cl1, cl2],
                            });
                        }
                        spCs46Ms = (spTotal?.ElapsedMilliseconds ?? 0) - spMark;
                    }

                    // Real independent Single-SID SameChip2v / SameChip3v with per-Voice $D417 routing (#16),
                    // plus optional RingMod/Sync(2V) + 1 independent voice SameChip3v (2 layers, 3 hardware voices).

                    if (ctx.Options.SameChipMultiVoice && (crossRes.HasCross2v != 0 || crossRes.HasCross3v != 0 || hasRm2v))
                    {
                        NativeCrossSidVariantsResult scRes;
                        unsafe
                        {
                            int nRef = refs.Length;
                            var handles = new GCHandle[nRef];
                            var ptrs = new float*[nRef];
                            var lens = new nuint[nRef];
                            try
                            {
                                for (int ri = 0; ri < nRef; ri++)
                                {
                                    handles[ri] = GCHandle.Alloc(refs[ri], GCHandleType.Pinned);
                                    ptrs[ri] = (float*)handles[ri].AddrOfPinnedObject();
                                    lens[ri] = (nuint)refs[ri].Length;
                                }
                                fixed (float** ppW = ptrs)
                                fixed (nuint* pL = lens)
                                fixed (NativeNoteSample* pS = samples)
                                {
                                    int rcSc = NativeDsp.chipforge_optimize_melodic_same_chip_ex(
                                        in crossRes, winner1vLoss,
                                        hasRm2v ? (byte)1 : (byte)0, in rm2vG, in rm2vF, rm2vL,
                                        ppW, pL, pS, (nuint)nRef,
                                        ctx.SampleRate, ctx.Is6581 ? (byte)1 : (byte)0, ctx.Multispeed, 0f,
                                        in searchOpts, out scRes);
                                    if (rcSc != 0)
                                        scRes = default;
                                }
                            }
                            finally
                            {
                                for (int ri = 0; ri < nRef; ri++)
                                    if (handles[ri].IsAllocated) handles[ri].Free();
                            }
                        }
                        if (scRes.HasCross2v != 0 && float.IsFinite(scRes.Cross2vLoss))
                        {
                            currentBest = Math.Min(currentBest, scRes.Cross2vLoss);
                            var sl0 = SidFontLayer.FromNative(in scRes.Cross2vGenome0, in scRes.Cross2vFilter0, ctx.ModelNorm, scRes.Cross2vDetuneCents0, scRes.Cross2vLayerVol0);
                            var sl1 = SidFontLayer.FromNative(in scRes.Cross2vGenome1, in scRes.Cross2vFilter1, ctx.ModelNorm, scRes.Cross2vDetuneCents1, scRes.Cross2vLayerVol1);
                            candidates.Add(new SidFontTier
                            {
                                Kind = SidFontTierKinds.SameChip2v,
                                Voices = 2,
                                Chips = [ctx.ModelNorm],
                                NeedsFilter = scRes.Cross2vFilter0.FiltEnabled != 0 || scRes.Cross2vFilter1.FiltEnabled != 0,
                                Loss = scRes.Cross2vLoss,
                                TableCost = CombineTableCost(sl0.ComputeTableCost(), sl1.ComputeTableCost()),
                                Layers = [sl0, sl1],
                            });
                        }
                        if (scRes.HasCross3v != 0 && float.IsFinite(scRes.Cross3vLoss))
                        {
                            currentBest = Math.Min(currentBest, scRes.Cross3vLoss);
                            var sl0 = SidFontLayer.FromNative(in scRes.Cross3vGenome0, in scRes.Cross3vFilter0, ctx.ModelNorm, scRes.Cross3vDetuneCents0, scRes.Cross3vLayerVol0);
                            var sl1 = SidFontLayer.FromNative(in scRes.Cross3vGenome1, in scRes.Cross3vFilter1, ctx.ModelNorm, scRes.Cross3vDetuneCents1, scRes.Cross3vLayerVol1);
                            bool isRmPlus1v = scRes.Cross3vLayerVol2 == 0;
                            if (isRmPlus1v)
                            {
                                candidates.Add(new SidFontTier
                                {
                                    Kind = SidFontTierKinds.SameChip3v,
                                    Voices = 3,
                                    Chips = [ctx.ModelNorm],
                                    NeedsFilter = scRes.Cross3vFilter0.FiltEnabled != 0 || scRes.Cross3vFilter1.FiltEnabled != 0,
                                    Loss = scRes.Cross3vLoss,
                                    TableCost = CombineTableCost(sl0.ComputeTableCost(), sl1.ComputeTableCost()),
                                    Layers = [sl0, sl1],
                                });
                            }
                            else
                            {
                                var sl2 = SidFontLayer.FromNative(in scRes.Cross3vGenome2, in scRes.Cross3vFilter2, ctx.ModelNorm, scRes.Cross3vDetuneCents2, scRes.Cross3vLayerVol2);
                                candidates.Add(new SidFontTier
                                {
                                    Kind = SidFontTierKinds.SameChip3v,
                                    Voices = 3,
                                    Chips = [ctx.ModelNorm],
                                    NeedsFilter = scRes.Cross3vFilter0.FiltEnabled != 0 || scRes.Cross3vFilter1.FiltEnabled != 0 || scRes.Cross3vFilter2.FiltEnabled != 0,
                                    Loss = scRes.Cross3vLoss,
                                    TableCost = CombineTableCost(sl0.ComputeTableCost(), sl1.ComputeTableCost(), sl2.ComputeTableCost()),
                                    Layers = [sl0, sl1, sl2],
                                });
                            }
                        }
                    }
                }

                if (ctx.BucketStore is { } consumeStore && pendingConsumeHashes.Count > 0)
                {
                    foreach (var (bk, bh) in pendingConsumeHashes)
                        consumeStore.MarkConsumed(bk, bh, compactConsumed: true);
                }

                int newlyComputedCount = candidates.Count;
                if ((ctx.Improve || ctx.Options.BucketDrainOnly || ctx.Options.OnlyMissing1v) && item.ExistingCell is not null)
                    candidates.AddRange(item.ExistingCell.Tiers);

                for (int ci = 0; ci < candidates.Count; ci++)
                {
                    var cand = candidates[ci];
                    bool illegalMod = (cand.Kind is SidFontTierKinds.Minimal or SidFontTierKinds.Compact
                            or SidFontTierKinds.Dry1v or SidFontTierKinds.Filtered1v
                            or SidFontTierKinds.CrossSid2v or SidFontTierKinds.CrossSid3v
                        || (cand.Kind == SidFontTierKinds.SameChip2v && cand.Layers.Count >= 2)
                        || (cand.Kind == SidFontTierKinds.SameChip3v && cand.Layers.Count >= 3))
                        && cand.Layers.Any(l => l.HasModBits());
                    bool illegalSecondaryRm = cand.Kind == SidFontTierKinds.SameChip3v && cand.Layers.Count == 2 && cand.Layers[1].HasModBits();
                    if (illegalMod || illegalSecondaryRm)
                    {
                        // Ring/Sync exist in hardware only for 1-layer SameChip2v, Layer 0 of 2-layer SameChip3v, or CrossSid4v/6v.
                        cand = illegalSecondaryRm
                            ? cand with { Layers = [cand.Layers[0], cand.Layers[1].WithoutModBits()] }
                            : cand with { Layers = [.. cand.Layers.Select(l => l.WithoutModBits())] };
                        float strippedLoss = EvalMelodicTierLossEx(
                            refs, samples, cand, ctx.SampleRate, ctx.Is6581, ctx.Multispeed,
                            ResolveTierVoicesMode(cand.Kind), enableAaDecimation: 1, enableOnsetAlign: 1);
                        cand = cand with
                        {
                            Loss = float.IsFinite(strippedLoss) && strippedLoss > 0f ? strippedLoss : float.PositiveInfinity,
                            LossBreakdown = null,
                            LoudnessDb = null,
                            SpecDeltaDb = null,
                            SpecCorr2D = null,
                            CrossEvalMatrix = null,
                            QualityProfile = null,
                        };
                    }
                    if (cand.Origin is null)
                    {
                        cand = cand with
                        {
                            Origin = SidFontTierOrigins.Native,
                            SourceMultispeed = ctx.Multispeed,
                        };
                    }
                    candidates[ci] = cand;
                }

                SidFontTier? newlyComputedBestTier = candidates
                    .Take(newlyComputedCount)
                    .Where(t => t.Layers.Count > 0 && float.IsFinite(t.Loss) && t.Loss > 0f)
                    .OrderBy(t => t.Loss)
                    .FirstOrDefault();

                if (string.Equals(item.Dur, "short", StringComparison.OrdinalIgnoreCase) && !item.LegatoRepairOnly)
                    RefineShortBucketIdentifiability(ctx, item, progsArr, midiVel, velDyn, refs, samples, candidates);

                float[] centerRef = refs[centerIdx];
                bool aaDecimation = ctx.Preset.Options.EnableAaDecimation != 0;
                SidFontVisualRecord? centerRefVis = visualRec ?? existingCenterVis;

                // Evaluate QualityProfile across ALL anchor pitches BEFORE ParetoPruneTiers so both
                // Stage 1 (per-kind pick) and Stage 2 (cost dominance) operate on time-resolved metrics.
                for (int ci = 0; ci < candidates.Count; ci++)
                {
                    var t = candidates[ci];
                    if (!float.IsFinite(t.Loss) || t.Layers.Count == 0)
                        continue;
                    if (t.QualityProfile is not null && t.LoudnessDb.HasValue && t.SpecDeltaDb.HasValue && t.SpecCorr2D.HasValue)
                        continue;

                    var anchorWavs = new List<float[]>(item.Pitches.Length);
                    var anchorRefs = new List<float[]>(item.Pitches.Length);
                    float[]? centerTWav = null;
                    for (int ai = 0; ai < item.Pitches.Length && ai < refs.Length; ai++)
                    {
                        float[] aWav = RenderTierMonoForLoudness(
                            t, item.Pitches[ai], item.GateSec, velDyn,
                            ctx.Multispeed, ctx.SampleRate, ctx.Is6581, aaDecimation);
                        anchorWavs.Add(aWav);
                        anchorRefs.Add(refs[ai]);
                        if (ai == centerIdx)
                            centerTWav = aWav;
                    }
                    SidFontQualityProfile? qp = SidFontQualityGate.EvaluateProfileForAnchors(
                        anchorWavs, anchorRefs, ctx.SampleRate, item.GateSec, t);
                    if (t.LoudnessDb.HasValue && t.SpecDeltaDb.HasValue && t.SpecCorr2D.HasValue)
                    {
                        candidates[ci] = t with { QualityProfile = qp };
                    }
                    else
                    {
                        float[] tWav = centerTWav ?? RenderTierMonoForLoudness(
                            t, centerPitch, item.GateSec, velDyn,
                            ctx.Multispeed, ctx.SampleRate, ctx.Is6581, aaDecimation);
                        centerRefVis ??= SidFontVisuals.ComputeVisualRecord(centerRef, (int)ctx.SampleRate);
                        var sidVis = SidFontVisuals.ComputeVisualRecord(tWav, (int)ctx.SampleRate);
                        var metrics = SidFontVisuals.ComputeSpectrogramMetrics(centerRefVis, sidVis);
                        candidates[ci] = t with
                        {
                            LoudnessDb = t.LoudnessDb ?? SidFontVisuals.ComputeGainDb(centerRef, tWav),
                            SpecDeltaDb = t.SpecDeltaDb ?? (float)Math.Round(metrics.SpecDeltaDb, 2, MidpointRounding.AwayFromZero),
                            SpecCorr2D = t.SpecCorr2D ?? (float)Math.Round(metrics.SpecCorr2D, 4, MidpointRounding.AwayFromZero),
                            QualityProfile = qp,
                        };
                    }
                }

                List<SidFontTier> pruned = SidFontArchive.ParetoPruneTiers(candidates)
                    .Select((t, idx) =>
                    {
                        if (t.LoudnessDb.HasValue && t.SpecDeltaDb.HasValue && t.SpecCorr2D.HasValue)
                            return t;
                        int pct = Math.Clamp((idx * 100) / Math.Max(1, candidates.Count), 0, 99);
                        s_managedSubProgress[workerId] = new SidFontWorkerSubProgress(
                            "Finalize", pct, idx + 1, candidates.Count,
                            float.IsFinite(currentBest) ? currentBest : null);
                        float[] tWav = RenderTierMonoForLoudness(
                            t, centerPitch, item.GateSec, velDyn,
                            ctx.Multispeed, ctx.SampleRate, ctx.Is6581, aaDecimation);
                        centerRefVis ??= SidFontVisuals.ComputeVisualRecord(centerRef, (int)ctx.SampleRate);
                        var sidVis = SidFontVisuals.ComputeVisualRecord(tWav, (int)ctx.SampleRate);
                        var metrics = SidFontVisuals.ComputeSpectrogramMetrics(centerRefVis, sidVis);
                        return t with
                        {
                            LoudnessDb = t.LoudnessDb ?? SidFontVisuals.ComputeGainDb(centerRef, tWav),
                            SpecDeltaDb = t.SpecDeltaDb ?? (float)Math.Round(metrics.SpecDeltaDb, 2, MidpointRounding.AwayFromZero),
                            SpecCorr2D = t.SpecCorr2D ?? (float)Math.Round(metrics.SpecCorr2D, 4, MidpointRounding.AwayFromZero),
                        };
                    })
                    .ToList();

                if (pruned.Count == 0)
                {
                    HandleNoValidMelodicCandidate(ctx, item, workerId, label);
                    return;
                }

                SidFontTier bestTier = pruned
                    .OrderBy(SidFontQualityGate.ComputeCompositeScore)
                    .ThenBy(t => t.Loss)
                    .First();
                float prunedBestLoss = bestTier.Loss;
                string tierKinds = string.Join(",", pruned.Select(t => t.Kind));
                int cumulativeRestarts = (item.ExistingCell?.TotalRestarts ?? 0) + effectiveRestarts;
                float cellLoudnessDb = bestTier.LoudnessDb ?? 0f;

                if (ctx.BucketStore is { } eliteWriteStore)
                {
                    var bestDry1v = candidates
                        .Where(t => t.Voices == 1 && !t.NeedsFilter && t.Layers.Count == 1 && float.IsFinite(t.Loss))
                        .OrderBy(t => t.Loss)
                        .FirstOrDefault();
                    if (bestDry1v is not null)
                    {
                        var eg = bestDry1v.Layers[0].ResolveGenome();
                        var ef = bestDry1v.Layers[0].ResolveFilter();
                        if (ef.FiltEnabled != 0)
                            ef = default;
                        eliteWriteStore.AddElite(bucketKey, bestDry1v.Loss, in eg, in ef, isRingModOrSync: false);
                    }

                    var bestFilt1v = candidates
                        .Where(t => t.Voices == 1 && t.NeedsFilter && t.Layers.Count == 1 && float.IsFinite(t.Loss))
                        .OrderBy(t => t.Loss)
                        .FirstOrDefault();
                    if (bestFilt1v is not null)
                    {
                        var eg = bestFilt1v.Layers[0].ResolveGenome();
                        var ef = bestFilt1v.Layers[0].ResolveFilter();
                        if (ef.FiltEnabled != 0)
                            eliteWriteStore.AddElite(bucketKey, bestFilt1v.Loss, in eg, in ef, isRingModOrSync: false);
                    }
                }

                SidFontCell? existingLegatoCell = null;
                bool legatoUserLocked = false;
                lock (ctx.Sync)
                {
                    if (ctx.EntryMap.TryGetValue(item.EntryId, out var curLegE))
                    {
                        var matchedLegatoCell = curLegE.Cells.FirstOrDefault(c =>
                            string.Equals(c.Register, item.Reg, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(c.Duration, item.Dur, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(c.VelocityBand, item.Vel, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(c.Articulation, "legato", StringComparison.OrdinalIgnoreCase));
                        legatoUserLocked = matchedLegatoCell is { UserLocked: true };
                        if (!legatoUserLocked && matchedLegatoCell is { Tiers.Count: > 0 })
                            existingLegatoCell = matchedLegatoCell;
                    }
                }

                SidFontTier? legatoTier = null;
                List<SidFontTier>? legatoMergedTiers = null;
                float legatoLoudnessDb = 0f;
                bool legatoIdentical = false;
                float? legatoIdenticalEvalLoss = null;
                if (!legatoUserLocked && (ctx.Options.Legato || existingLegatoCell is not null))
                {
                    s_managedSubProgress[workerId] = new SidFontWorkerSubProgress(
                        "Legato", 50, 1, 1, prunedBestLoss);
                    NativeNoteSample centerSample = samples[centerIdx];
                    // Legato refinement must start from the hardware-realizable (Ring/Sync-free) winner.
                    NativeSidGenome legatoBaseGenome = SidFontLayer.FromNative(in winner1vG, in winner1vF, ctx.ModelNorm).WithoutModBits().ResolveGenome();
                    int legatoRc;
                    NativeSidGenome legatoGenome;
                    unsafe
                    {
                        fixed (float* pCenter = centerRef)
                        {
                            legatoRc = NativeDsp.chipforge_refine_legato_retrigger(
                                pCenter,
                                (nuint)centerRef.Length,
                                in centerSample,
                                in legatoBaseGenome,
                                in winner1vF,
                                ctx.SampleRate,
                                ctx.Is6581 ? (byte)1 : (byte)0,
                                ctx.Multispeed,
                                0f,
                                out legatoGenome);
                        }
                    }

                    if (legatoRc == 0)
                    {
                        if (!GenomesEqual(in legatoBaseGenome, in legatoGenome))
                        {
                            // Evaluate the genome that is actually stored (no hardware Ring/Sync on a single voice).
                            var legLayer = SidFontLayer.FromNative(in legatoGenome, in winner1vF, ctx.ModelNorm).WithoutModBits();
                            NativeSidGenome legatoStoredGenome = legLayer.ResolveGenome();
                            float legatoLoss = EvalGenomeLoss(
                                refs, samples, in legatoStoredGenome, in winner1vF,
                                ctx.SampleRate, ctx.Is6581, ctx.Multispeed);
                            bool legFiltered = winner1vF.FiltEnabled != 0;
                            var rawLegTier = new SidFontTier
                            {
                                Kind = legFiltered ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v,
                                Voices = 1,
                                Chips = [ctx.ModelNorm],
                                NeedsFilter = legFiltered,
                                Loss = float.IsFinite(legatoLoss) && legatoLoss > 0f ? legatoLoss : currentBest,
                                TableCost = legLayer.ComputeTableCost(),
                                Layers = [legLayer],
                                Origin = SidFontTierOrigins.Native,
                                SourceMultispeed = ctx.Multispeed,
                            };
                            float[] legSidWav = RenderTierMonoForLoudness(
                                rawLegTier, centerPitch, item.GateSec, velDyn,
                                ctx.Multispeed, ctx.SampleRate, ctx.Is6581, aaDecimation);
                            legatoLoudnessDb = SidFontVisuals.ComputeGainDb(centerRef, legSidWav);
                            var legAnchorWavs = new List<float[]>(item.Pitches.Length);
                            var legAnchorRefs = new List<float[]>(item.Pitches.Length);
                            for (int ai = 0; ai < item.Pitches.Length && ai < refs.Length; ai++)
                            {
                                legAnchorWavs.Add(ai == centerIdx
                                    ? legSidWav
                                    : RenderTierMonoForLoudness(
                                        rawLegTier, item.Pitches[ai], item.GateSec, velDyn,
                                        ctx.Multispeed, ctx.SampleRate, ctx.Is6581, aaDecimation));
                                legAnchorRefs.Add(refs[ai]);
                            }
                            SidFontQualityProfile? legQp = SidFontQualityGate.EvaluateProfileForAnchors(
                                legAnchorWavs, legAnchorRefs, ctx.SampleRate, item.GateSec, rawLegTier);
                            legatoTier = rawLegTier with { LoudnessDb = legatoLoudnessDb, QualityProfile = legQp };
                        }
                        else
                        {
                            legatoIdentical = existingLegatoCell is null;
                            float evalRetrig = EvalGenomeLoss(
                                [centerRef], [centerSample], in legatoBaseGenome, in winner1vF,
                                ctx.SampleRate, ctx.Is6581, ctx.Multispeed);
                            legatoIdenticalEvalLoss = float.IsFinite(evalRetrig) && evalRetrig > 0f ? evalRetrig : currentBest;
                        }
                    }

                    SidFontTier? mvLegatoTier = null;
                    SidFontTier? bestMvRetrig = pruned
                        .Where(t => t.Voices >= 2 && t.Layers.Count > 0)
                        .OrderBy(SidFontQualityGate.ComputeCompositeScore)
                        .ThenBy(t => t.Loss)
                        .FirstOrDefault();
                    if (bestMvRetrig is not null)
                    {
                        mvLegatoTier = TryRefineMultiVoiceLegatoTier(
                            bestMvRetrig, refs, samples, centerIdx, item.GateSec, velDyn,
                            ctx.SampleRate, ctx.Is6581, ctx.Multispeed, aaDecimation, centerRefVis);
                        if (mvLegatoTier is not null)
                            legatoIdentical = false;
                    }

                    // Keep-better-only merge for legato: include refined 1V, refined 2V/3V, existing legato tiers, and best realizable retrigger tiers.
                    if (legatoTier is not null || mvLegatoTier is not null || existingLegatoCell is not null)
                    {
                        IReadOnlyList<SidFontTier>? extraLeg = mvLegatoTier is not null ? [mvLegatoTier] : null;
                        var legPruned = MergeLegatoAndRetriggerTiers(legatoTier, existingLegatoCell, pruned, extraLeg);
                        if (legPruned.Count > 0)
                        {
                            legatoMergedTiers = legPruned;
                            legatoTier = legPruned
                                .OrderBy(SidFontQualityGate.ComputeCompositeScore)
                                .ThenBy(t => t.Loss)
                                .First();
                            legatoLoudnessDb = legatoTier.LoudnessDb ?? legatoLoudnessDb;
                            legatoIdentical = false;
                        }
                    }
                }

                bool wasImproved = false;
                bool wasTierImproved = false;
                string improveNote = "";
                if (item.ExistingCell is null && item.ExistingAlias is { EvalLoss: { } oldAliasLoss })
                {
                    if (prunedBestLoss >= oldAliasLoss - 1e-4f)
                    {
                        string? bestHitTarget = null;
                        float bestHitLoss = float.PositiveInfinity;
                        if (newlyComputedBestTier is not null)
                            TryPlaceBestHitCandidateOnBetterTarget(ctx, item, newlyComputedBestTier, out bestHitTarget, out bestHitLoss);

                        HandleKeptMelodicAlias(ctx, item, workerId, label, oldAliasLoss, prunedBestLoss, effectiveRestarts, bestHitTarget, bestHitLoss);
                        return;
                    }
                    wasImproved = true;
                    improveNote = $" [alias-broken {oldAliasLoss:F4}->{prunedBestLoss:F4}]";
                }
                else if (ctx.Improve && item.ExistingCell is not null)
                {
                    float oldBest = item.ExistingCell.Tiers.Min(t => t.Loss);
                    wasImproved = prunedBestLoss < oldBest - 1e-4f;
                    wasTierImproved = !wasImproved && AnyTierImproved(item.ExistingCell.Tiers, pruned);
                    if (!wasImproved && !wasTierImproved && newlyComputedBestTier is not null)
                    {
                        if (TryPlaceBestHitCandidateOnBetterTarget(ctx, item, newlyComputedBestTier, out string? bhTarget, out float bhLoss))
                            improveNote = $" [kept {oldBest:F4}, best-hit -> {bhTarget} ({bhLoss:F4})]";
                        else
                            improveNote = $" [kept {oldBest:F4}]";
                    }
                    else
                    {
                        improveNote = wasImproved
                            ? $" [improved {oldBest:F4}->{prunedBestLoss:F4}]"
                            : (wasTierImproved ? $" [tier-improved, kept {oldBest:F4}]" : $" [kept {oldBest:F4}]");
                    }
                }

                if (pruned.Any(t => t.CrossEvalMatrix is null)
                    || (legatoMergedTiers is { Count: > 0 }
                        ? legatoMergedTiers.Any(t => t.CrossEvalMatrix is null)
                        : (legatoTier is not null && legatoTier.CrossEvalMatrix is null)))
                {
                    spMark = spTotal?.ElapsedMilliseconds ?? 0;
                    string ceTargetKey = item.ComboLayers is { Count: >= 2 }
                        ? BuildComboTargetCacheKey(item.ComboLayers)
                        : $"gm:{item.Program}";
                    var ceTargets = ctx.CrossEvalTargetsCache.GetOrAdd(
                        ceTargetKey,
                        _ => new Lazy<List<CrossEvalTarget>>(
                            () => BuildCrossEvalTargets(item.Program, item.ComboLayers, ctx.Sf2Path, ctx.SampleRate, sharedProbeCache: null, registerAnchors: item.RegisterAnchors, keyRange: item.KeyRange),
                            LazyThreadSafetyMode.ExecutionAndPublication)).Value;
                    spCeTargetsMs = (spTotal?.ElapsedMilliseconds ?? 0) - spMark;
                    if (ceTargets.Count > 0)
                    {
                        string srcRetrigKey = item.CellKey;
                        var batchItems = new List<(SidFontTier Tier, string SrcKey)>(pruned.Count + 1);
                        var dirtyTierIndices = new List<int>(pruned.Count);
                        for (int ti = 0; ti < pruned.Count; ti++)
                        {
                            if (pruned[ti].CrossEvalMatrix is null && pruned[ti].Layers.Count > 0)
                            {
                                dirtyTierIndices.Add(ti);
                                batchItems.Add((pruned[ti], srcRetrigKey));
                            }
                        }
                        string srcLegKey = SidFontCellKey.Format(item.Reg, item.Dur, item.Vel, "legato");
                        var dirtyLegatoIndices = new List<int>();
                        bool dirtySingleLegato = false;
                        if (legatoMergedTiers is { Count: > 0 })
                        {
                            for (int li = 0; li < legatoMergedTiers.Count; li++)
                            {
                                if (legatoMergedTiers[li].CrossEvalMatrix is null && legatoMergedTiers[li].Layers.Count > 0)
                                {
                                    dirtyLegatoIndices.Add(li);
                                    batchItems.Add((legatoMergedTiers[li], srcLegKey));
                                }
                            }
                        }
                        else if (legatoTier is not null && legatoTier.CrossEvalMatrix is null && legatoTier.Layers.Count > 0)
                        {
                            dirtySingleLegato = true;
                            batchItems.Add((legatoTier, srcLegKey));
                        }

                        if (batchItems.Count > 0)
                        {
                            s_managedSubProgress[workerId] = new SidFontWorkerSubProgress(
                                "CrossEval", 50, batchItems.Count, batchItems.Count, prunedBestLoss);
                            spMark = spTotal?.ElapsedMilliseconds ?? 0;
                            var rows = ComputeTiersCrossEvalMatrixBatched(batchItems, ceTargets, ctx.SampleRate, ctx.Is6581, ctx.Multispeed);
                            spCeEvalMs = (spTotal?.ElapsedMilliseconds ?? 0) - spMark;
                            var retrigMetaCell = new SidFontCell
                            {
                                Register = item.Reg,
                                Duration = item.Dur,
                                VelocityBand = item.Vel,
                                Articulation = "retrigger",
                            };
                            for (int bi = 0; bi < dirtyTierIndices.Count; bi++)
                            {
                                int ti = dirtyTierIndices[bi];
                                if (rows[bi].Count > 0)
                                    pruned[ti] = SidFontQualityGate.AttachCompatibleCrossEvalStats(
                                        pruned[ti] with { CrossEvalMatrix = rows[bi] }, retrigMetaCell);
                            }
                            bestTier = pruned
                                .OrderBy(SidFontQualityGate.ComputeCompositeScore)
                                .ThenBy(t => t.Loss)
                                .First();
                            var legMetaCell = retrigMetaCell with { Articulation = "legato" };
                            if (legatoMergedTiers is { Count: > 0 } && dirtyLegatoIndices.Count > 0)
                            {
                                int legOffset = dirtyTierIndices.Count;
                                for (int bi = 0; bi < dirtyLegatoIndices.Count; bi++)
                                {
                                    int li = dirtyLegatoIndices[bi];
                                    if (rows[legOffset + bi].Count > 0)
                                        legatoMergedTiers[li] = SidFontQualityGate.AttachCompatibleCrossEvalStats(
                                            legatoMergedTiers[li] with { CrossEvalMatrix = rows[legOffset + bi] }, legMetaCell);
                                }
                                legatoTier = legatoMergedTiers
                                    .OrderBy(SidFontQualityGate.ComputeCompositeScore)
                                    .ThenBy(t => t.Loss)
                                    .First();
                            }
                            else if (dirtySingleLegato)
                            {
                                var legRow = rows[^1];
                                if (legRow.Count > 0)
                                {
                                    legatoTier = SidFontQualityGate.AttachCompatibleCrossEvalStats(
                                        legatoTier! with { CrossEvalMatrix = legRow }, legMetaCell);
                                }
                            }
                        }
                    }
                }

                if (spTotal is not null)
                {
                    spSaveMs = spTotal.ElapsedMilliseconds - (spProbeMs + sp1vMs + spCs23Ms + spCs46Ms + spCeTargetsMs + spCeEvalMs);
                    Console.Error.WriteLine($"[STAGE_PROF] {label} W{workerId} total={spTotal.ElapsedMilliseconds}ms | probe={spProbeMs}ms 1v={sp1vMs}ms cs23={spCs23Ms}ms cs46={spCs46Ms}ms ceTargets={spCeTargetsMs}ms ceEval={spCeEvalMs}ms other={spSaveMs}ms");
                }
                CommitMelodicCellResult(
                    ctx, item, workerId, label,
                    visualRec, pruned, bestTier, prunedBestLoss, cellLoudnessDb,
                    legatoTier, legatoMergedTiers, legatoLoudnessDb, legatoIdentical, legatoIdenticalEvalLoss,
                    cumulativeRestarts, wasImproved, wasTierImproved, improveNote, tierKinds);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                OnLog?.Invoke($"[sidfont-build] Error on {label}: {ex.Message}");
                OnCellCompleted?.Invoke(
                    item.SlotIndex, workerId, item.EntryId, item.CellKey,
                    SidFontClusterState.Failed, null, ex.Message, false, item.ExistingCell?.TotalRestarts ?? 0);
                throw;
            }
            finally
            {
                s_managedSubProgress.TryRemove(workerId, out _);
                NativeDsp.chipforge_set_worker_slot(-1);
            }
    }

    private void HandleSilentMelodicProbe(BuildRunContext ctx, MelodicWorkItem item, int workerId, string label)
    {
        var silentAlias = new SidFontCellAlias
        {
            Target = "",
            Reason = SidFontCellAlias.SilentProbeReason,
        };
        string entryUpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        string silentName = item.EntryName;
        float silentLoss = float.PositiveInfinity;
        int silentCells = 0;
        lock (ctx.Sync)
        {
            if (!ctx.EntryMap.TryGetValue(item.EntryId, out var existingEntry))
            {
                existingEntry = new SidFontEntry
                {
                    Id = item.EntryId,
                    Name = item.EntryName,
                    Category = item.ComboLayers is { Count: >= 2 }
                        ? SidFontCategories.Combo
                        : SidFontCategories.ForGmProgram(item.Program),
                    GmProgram = item.ComboLayers is { Count: >= 2 } ? null : item.Program,
                    ComboLayers = item.ComboLayers,
                    RegisterAnchors = item.RegisterAnchors,
                    KeyRange = item.KeyRange,
                    Cells = [],
                };
            }
            var aliasMap = existingEntry.Aliases is not null
                ? new Dictionary<string, SidFontCellAlias>(existingEntry.Aliases, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase);
            aliasMap[item.CellKey] = silentAlias;
            existingEntry = existingEntry with
            {
                Aliases = aliasMap,
                RegisterAnchors = existingEntry.RegisterAnchors ?? item.RegisterAnchors,
                KeyRange = existingEntry.KeyRange ?? item.KeyRange,
                Cells = existingEntry.Cells
                    .Where(c => !string.Equals(SidFontCellKey.Format(c.Register, c.Duration, c.VelocityBand, c.Articulation), item.CellKey, StringComparison.OrdinalIgnoreCase))
                    .ToList(),
                UpdatedUtc = entryUpdatedUtc,
            };
            ctx.EntryMap[item.EntryId] = existingEntry;
            ctx.EntryVersions.AddOrUpdate(item.EntryId, 1, (_, v) => v + 1);
            silentName = existingEntry.Name;
            silentCells = existingEntry.Cells.Count;
            if (existingEntry.Cells.Count > 0)
                silentLoss = existingEntry.Cells.Where(c => c.Tiers.Count > 0).Select(c => c.Tiers.Min(t => t.Loss)).DefaultIfEmpty(float.PositiveInfinity).Min();
            Interlocked.Increment(ref ctx.Skipped);
            ctx.CheckpointWriter.RequestSave();
        }
        bool silentEntryDone = ctx.PendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
        if (silentEntryDone)
        {
            FinalizeAndSaveEntryIfDone(ctx, item.EntryId, ref silentName, ref silentLoss, ref silentCells, true);
            OnInstrumentCompleted?.Invoke(item.EntryId, silentName, silentLoss, silentCells, ctx.OutPath);
        }
        ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.Skipped);
        ctx.Tracker.MarkSkipped(1);
        ctx.EmitProgress(ctx.Tracker.GetSnapshot());
        OnCellCompleted?.Invoke(item.SlotIndex, workerId, item.EntryId, item.CellKey, SidFontClusterState.Skipped, null, SidFontCellAlias.SilentProbeReason, false, 0);
        OnMutation?.Invoke(new SidFontMutationEvent(
            DateTime.UtcNow, item.EntryId, item.EntryName, item.CellKey,
            SidFontMutationKind.SilentSkipped, null, null, null,
            "SF2 probe silent (n/a)", [], workerId,
            SidFontMutationReason.SilentSf2Probe));
    }

    private void HandleMvNotNeededSkip(BuildRunContext ctx, MelodicWorkItem item, int workerId, string label, float exBest)
    {
        Interlocked.Increment(ref ctx.Skipped);
        bool mvEntryDone = ctx.PendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
        if (mvEntryDone)
        {
            string mvName = item.EntryName;
            float mvLoss = exBest;
            int mvCells = 0;
            lock (ctx.Sync)
            {
                if (ctx.EntryMap.TryGetValue(item.EntryId, out var exE))
                {
                    mvName = exE.Name;
                    mvCells = exE.Cells.Count;
                }
            }
            FinalizeAndSaveEntryIfDone(ctx, item.EntryId, ref mvName, ref mvLoss, ref mvCells, true);
            OnInstrumentCompleted?.Invoke(item.EntryId, mvName, mvLoss, mvCells, ctx.OutPath);
        }
        ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.Skipped);
        ctx.Tracker.MarkSkipped(1);
        ctx.EmitProgress(ctx.Tracker.GetSnapshot());
        OnCellCompleted?.Invoke(
            item.SlotIndex, workerId, item.EntryId, item.CellKey,
            SidFontClusterState.Skipped, exBest, "mv_not_needed", false, item.ExistingCell!.TotalRestarts);
        OnMutation?.Invoke(new SidFontMutationEvent(
            DateTime.UtcNow, item.EntryId, item.EntryName, item.CellKey,
            SidFontMutationKind.NoImprovement, null, exBest, exBest,
            string.Create(CultureInfo.InvariantCulture, $"MV not needed (1V already {exBest:F3})"), [], workerId,
            SidFontMutationReason.MvNotNeeded));
    }

    private void HandleNoValidMelodicCandidate(BuildRunContext ctx, MelodicWorkItem item, int workerId, string label)
    {
        float? fallbackLoss = item.ExistingCell is { Tiers.Count: > 0 } ? item.ExistingCell.Tiers.Min(t => t.Loss) : null;
        string skipEntryName = item.EntryName;
        float skipEntryBest = fallbackLoss ?? float.PositiveInfinity;
        int skipEntryCells = 0;
        bool entryDoneSkip;
        lock (ctx.Sync)
        {
            if (ctx.EntryMap.TryGetValue(item.EntryId, out var curE))
            {
                skipEntryName = curE.Name;
                skipEntryCells = curE.Cells.Count;
                if (curE.Cells.Count > 0)
                {
                    skipEntryBest = curE.Cells
                        .Where(c => c.Tiers.Count > 0)
                        .Select(c => c.Tiers.Min(t => t.Loss))
                        .DefaultIfEmpty(skipEntryBest)
                        .Min();
                }
            }
            entryDoneSkip = ctx.PendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
            if (!entryDoneSkip)
                ctx.CheckpointWriter.RequestSave();
        }
        FinalizeAndSaveEntryIfDone(ctx, item.EntryId, ref skipEntryName, ref skipEntryBest, ref skipEntryCells, entryDoneSkip);
        var skipSnap = ctx.Tracker.MarkCompleted(workerId, label, fallbackLoss ?? float.NaN);
        ctx.EmitProgress(skipSnap);
        OnCellCompleted?.Invoke(item.SlotIndex, workerId, item.EntryId, item.CellKey, SidFontClusterState.Skipped, fallbackLoss, item.ExistingAlias?.Reason, false, item.ExistingCell?.TotalRestarts ?? 0);
        OnMutation?.Invoke(new SidFontMutationEvent(
            DateTime.UtcNow, item.EntryId, item.EntryName, item.CellKey,
            SidFontMutationKind.NoImprovement, item.ExistingAlias?.Target, fallbackLoss, fallbackLoss,
            "No valid candidate (kept existing)", [], workerId,
            SidFontMutationReason.NoValidCandidate));
        if (entryDoneSkip)
            OnInstrumentCompleted?.Invoke(item.EntryId, skipEntryName, skipEntryBest, skipEntryCells, ctx.OutPath);
    }

    private void HandleKeptMelodicAlias(
        BuildRunContext ctx,
        MelodicWorkItem item,
        int workerId,
        string label,
        float oldAliasLoss,
        float prunedBestLoss,
        int effectiveRestarts,
        string? bestHitTarget,
        float bestHitLoss)
    {
        int aliasRestarts = item.ExistingAlias!.TotalRestarts + effectiveRestarts;
        bool entryDoneKeepAlias;
        lock (ctx.Sync)
        {
            if (ctx.EntryMap.TryGetValue(item.EntryId, out var curE) && curE.Aliases is { } alMap)
            {
                SidFontCellAlias currentAlias = alMap.TryGetValue(item.CellKey, out var curAl) ? curAl : item.ExistingAlias;
                string nextReason = string.Equals(currentAlias.Reason, "cross_eval_fill", StringComparison.OrdinalIgnoreCase)
                    ? "cross_eval_upgrade"
                    : currentAlias.Reason;
                var clonedAliases = new Dictionary<string, SidFontCellAlias>(alMap, StringComparer.OrdinalIgnoreCase)
                {
                    [item.CellKey] = currentAlias with { Reason = nextReason, TotalRestarts = aliasRestarts },
                };
                ctx.EntryMap[item.EntryId] = curE with { Aliases = clonedAliases };
                ctx.EntryVersions.AddOrUpdate(item.EntryId, 1, (_, v) => v + 1);
            }
            entryDoneKeepAlias = ctx.PendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
            if (!entryDoneKeepAlias)
                ctx.CheckpointWriter.RequestSave();
        }
        string keepAliasName = item.EntryName;
        float keepAliasBest = oldAliasLoss;
        int keepAliasCount = 0;
        FinalizeAndSaveEntryIfDone(ctx, item.EntryId, ref keepAliasName, ref keepAliasBest, ref keepAliasCount, entryDoneKeepAlias);
        var keepSnap = ctx.Tracker.MarkCompleted(workerId, label, oldAliasLoss);
        ctx.EmitProgress(keepSnap);
        string bestHitNote = bestHitTarget is not null ? $" -> placed on {bestHitTarget} ({bestHitLoss:F4})" : "";
        OnLog?.Invoke(FormatCompletedLine(keepSnap, $"{label} ({item.EntryName}) [kept alias {oldAliasLoss:F4} vs {prunedBestLoss:F4}{bestHitNote}]", oldAliasLoss, "alias"));
        OnCellCompleted?.Invoke(
            item.SlotIndex, workerId, item.EntryId, item.CellKey,
            SidFontClusterState.Aliased, oldAliasLoss, item.ExistingAlias.Reason, false, aliasRestarts);
        OnMutation?.Invoke(new SidFontMutationEvent(
            DateTime.UtcNow, item.EntryId, item.EntryName, item.CellKey,
            SidFontMutationKind.NoImprovement, bestHitTarget ?? item.ExistingAlias.Target,
            oldAliasLoss, oldAliasLoss,
            string.Create(CultureInfo.InvariantCulture, $"Alias kept ({oldAliasLoss:F3} vs {prunedBestLoss:F3}){bestHitNote}"), [], workerId,
            SidFontMutationReason.AliasKept,
            Detail: prunedBestLoss.ToString("F3", CultureInfo.InvariantCulture)));
        if (entryDoneKeepAlias)
            OnInstrumentCompleted?.Invoke(item.EntryId, keepAliasName, keepAliasBest, keepAliasCount, ctx.OutPath);
    }

    private void CommitMelodicCellResult(
        BuildRunContext ctx,
        MelodicWorkItem item,
        int workerId,
        string label,
        SidFontVisualRecord? visualRec,
        List<SidFontTier> pruned,
        SidFontTier bestTier,
        float prunedBestLoss,
        float cellLoudnessDb,
        SidFontTier? legatoTier,
        List<SidFontTier>? legatoMergedTiers,
        float legatoLoudnessDb,
        bool legatoIdentical,
        float? legatoIdenticalEvalLoss,
        int cumulativeRestarts,
        bool wasImproved,
        bool wasTierImproved,
        string improveNote,
        string tierKinds)
    {
        SidFontEntry entrySnap;
        IReadOnlyList<SidFontVisualRecord>? visualsSnap;
        float entryBestLossSnap;
        int entryCellsCountSnap;
        bool entryDone;

        lock (ctx.Sync)
        {
            int? visualId = null;
            if (visualRec is not null)
            {
                if (item.ExistingCell?.VisualId is int exVis && exVis >= 0 && exVis < ctx.Visuals.Count)
                {
                    visualId = exVis;
                    ctx.Visuals[exVis] = visualRec;
                }
                else
                {
                    visualId = ctx.Visuals.Count;
                    ctx.Visuals.Add(visualRec);
                }
            }
            else if (item.ExistingCell?.VisualId is int keepVis)
            {
                visualId = keepVis;
            }

            var newCell = new SidFontCell
            {
                Register = item.Reg,
                Duration = item.Dur,
                VelocityBand = item.Vel,
                Articulation = "retrigger",
                LoudnessDb = cellLoudnessDb,
                VisualId = visualId,
                TotalRestarts = cumulativeRestarts,
                Effort = ctx.EffortLabel,
                Tiers = pruned,
            };

            SidFontCell? legatoCell = legatoMergedTiers is { Count: > 0 }
                ? new SidFontCell
                {
                    Register = item.Reg,
                    Duration = item.Dur,
                    VelocityBand = item.Vel,
                    Articulation = "legato",
                    LoudnessDb = legatoLoudnessDb,
                    VisualId = visualId,
                    TotalRestarts = cumulativeRestarts,
                    Effort = ctx.EffortLabel,
                    Tiers = legatoMergedTiers,
                }
                : (legatoTier is null
                    ? null
                    : new SidFontCell
                    {
                        Register = item.Reg,
                        Duration = item.Dur,
                        VelocityBand = item.Vel,
                        Articulation = "legato",
                        LoudnessDb = legatoLoudnessDb,
                        VisualId = visualId,
                        TotalRestarts = cumulativeRestarts,
                        Effort = ctx.EffortLabel,
                        Tiers = [legatoTier],
                    });

            string retriggerKey = item.CellKey;
            string legatoKey = SidFontCellKey.Format(item.Reg, item.Dur, item.Vel, "legato");
            string entryUpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

            if (!ctx.EntryMap.TryGetValue(item.EntryId, out var entry))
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

                Dictionary<string, Dictionary<string, float>>? initMatrix = null;
                if (bestTier.CrossEvalMatrix is { Count: > 0 } bestCe)
                {
                    initMatrix = new Dictionary<string, Dictionary<string, float>>(StringComparer.OrdinalIgnoreCase)
                    {
                        [retriggerKey] = bestCe,
                    };
                    if (legatoTier?.CrossEvalMatrix is { Count: > 0 } legCe)
                        initMatrix[legatoKey] = legCe;
                }

                entry = CreateNewMelodicEntry(item, initialCells, initAliases, initMatrix, entryUpdatedUtc) with
                {
                    RegisterAnchors = item.RegisterAnchors,
                    KeyRange = item.KeyRange,
                };
            }
            else
            {
                bool hasLockedLegato = entry.Cells.Any(c =>
                    string.Equals(c.Register, item.Reg, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.Duration, item.Dur, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.VelocityBand, item.Vel, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.Articulation, "legato", StringComparison.OrdinalIgnoreCase)
                    && c.UserLocked);

                var updatedCells = entry.Cells
                    .Where(c =>
                        !(string.Equals(c.Register, item.Reg, StringComparison.OrdinalIgnoreCase)
                          && string.Equals(c.Duration, item.Dur, StringComparison.OrdinalIgnoreCase)
                          && string.Equals(c.VelocityBand, item.Vel, StringComparison.OrdinalIgnoreCase)
                          && (string.Equals(c.Articulation, "retrigger", StringComparison.OrdinalIgnoreCase)
                              || (!hasLockedLegato && (legatoCell is not null || legatoIdentical) && string.Equals(c.Articulation, "legato", StringComparison.OrdinalIgnoreCase)))))
                    .ToList();
                updatedCells.Add(newCell);
                if (!hasLockedLegato && legatoCell is not null)
                    updatedCells.Add(legatoCell);

                var aliasMap = entry.Aliases is not null
                    ? new Dictionary<string, SidFontCellAlias>(entry.Aliases, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase);

                aliasMap.Remove(retriggerKey);
                if (!hasLockedLegato)
                {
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
                }

                Dictionary<string, Dictionary<string, float>>? updatedMatrix = entry.CrossEvalMatrix is not null
                    ? new Dictionary<string, Dictionary<string, float>>(entry.CrossEvalMatrix, StringComparer.OrdinalIgnoreCase)
                    : null;
                if (bestTier.CrossEvalMatrix is { Count: > 0 } bestCe)
                {
                    updatedMatrix ??= new Dictionary<string, Dictionary<string, float>>(StringComparer.OrdinalIgnoreCase);
                    updatedMatrix[retriggerKey] = bestCe;
                }
                if (!hasLockedLegato && legatoTier?.CrossEvalMatrix is { Count: > 0 } legCe)
                {
                    updatedMatrix ??= new Dictionary<string, Dictionary<string, float>>(StringComparer.OrdinalIgnoreCase);
                    updatedMatrix[legatoKey] = legCe;
                }

                entry = entry with
                {
                    RegisterAnchors = entry.RegisterAnchors ?? item.RegisterAnchors,
                    KeyRange = entry.KeyRange ?? item.KeyRange,
                    Cells = updatedCells,
                    Aliases = aliasMap.Count > 0 ? aliasMap : null,
                    CrossEvalMatrix = updatedMatrix,
                    ComboLayers = item.ComboLayers is { Count: >= 2 }
                        ? item.ComboLayers.Select(l => new SidFontComboLayer
                        {
                            Bank = l.Bank,
                            Program = l.Program,
                            Gain = l.Gain,
                            Transpose = l.Transpose,
                        }).ToList()
                        : entry.ComboLayers,
                    UpdatedUtc = entryUpdatedUtc,
                };
            }

            ctx.EntryMap[item.EntryId] = entry;
            ctx.EntryVersions.AddOrUpdate(item.EntryId, 1, (_, v) => v + 1);
            entrySnap = entry;
            visualsSnap = ctx.Visuals.Count > 0 ? ctx.Visuals.ToArray() : null;
            ctx.NewlyComputed++;
            entryCellsCountSnap = entry.Cells.Count;
            entryBestLossSnap = entry.Cells.Where(c => c.Tiers.Count > 0).Select(c => c.Tiers.Min(t => t.Loss)).DefaultIfEmpty(prunedBestLoss).Min();
            entryDone = ctx.PendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
            if (!entryDone)
                ctx.CheckpointWriter.RequestSave();
        }

        string legatoTag = legatoTier is not null ? "+legato" : "";
        bool wasAliasBreak = item.ExistingCell is null && item.ExistingAlias is not null;
        float? beforeBest = item.ExistingCell is { Tiers.Count: > 0 }
            ? item.ExistingCell.Tiers.Min(t => t.Loss)
            : item.ExistingAlias?.EvalLoss;
        SidFontMutationKind mKind = wasAliasBreak
            ? SidFontMutationKind.AliasBreak
            : (wasImproved
                ? SidFontMutationKind.CellImproved
                : (wasTierImproved ? SidFontMutationKind.TierImproved : SidFontMutationKind.NoImprovement));
        SidFontMutationReason mReason = mKind switch
        {
            SidFontMutationKind.AliasBreak => SidFontMutationReason.AliasBrokenToOwnCell,
            SidFontMutationKind.CellImproved => beforeBest.HasValue
                ? SidFontMutationReason.CellBestImproved
                : SidFontMutationReason.CellBuilt,
            SidFontMutationKind.TierImproved => SidFontMutationReason.TierImproved,
            _ => SidFontMutationReason.NoImprovement,
        };
        string mSummary = mKind switch
        {
            SidFontMutationKind.AliasBreak => string.Create(CultureInfo.InvariantCulture, $"Alias -> own cell ({beforeBest:F3} -> {prunedBestLoss:F3})"),
            SidFontMutationKind.CellImproved => beforeBest.HasValue
                ? string.Create(CultureInfo.InvariantCulture, $"Best loss {beforeBest.Value:F3} -> {prunedBestLoss:F3}")
                : string.Create(CultureInfo.InvariantCulture, $"Built ({prunedBestLoss:F3})"),
            SidFontMutationKind.TierImproved => string.Create(CultureInfo.InvariantCulture, $"Tier gain (Best {prunedBestLoss:F3})"),
            _ => string.Create(CultureInfo.InvariantCulture, $"No improvement ({prunedBestLoss:F3})"),
        };
        var diffs = OnMutation is not null ? BuildTierDiffs(item.ExistingCell?.Tiers, pruned) : [];

        CommitEntryUpdateAndNotify(
            ctx, item.SlotIndex, workerId, item.EntryId, item.EntryName, item.CellKey,
            label, prunedBestLoss, cumulativeRestarts, wasImproved, wasTierImproved,
            entrySnap, visualsSnap, ref entryBestLossSnap, ref entryCellsCountSnap,
            entryDone, finalizeIfDone: true, logSuffix: $"{improveNote}{legatoTag}", tierKinds: tierKinds,
            mKind: mKind, sourceKey: item.ExistingAlias?.Target, beforeBest: beforeBest,
            mSummary: mSummary, mReason: mReason, diffs: diffs);
    }

    private static bool HasComplexFilter(in NativeFilterSpec f)
        => f.FtLen > 0 || f.FiltEnvTicks > 0 || f.FiltLfoTicks > 0 || f.FiltStage2Delay > 0;

    private static NativeFilterSpec SimplifyStaticFilter(in NativeFilterSpec f) => new()
    {
        FiltEnabled = f.FiltEnabled,
        FiltMode = f.FiltMode,
        FiltCutoff = f.FiltCutoff,
        FiltRes = f.FiltRes,
        FiltVoiceMask = f.FiltVoiceMask,
        FtLoop = -1,
    };

    private bool TryPlaceBestHitCandidateOnBetterTarget(
        BuildRunContext ctx,
        MelodicWorkItem item,
        SidFontTier candidateTier,
        out string? placedTargetKey,
        out float placedLoss)
    {
        placedTargetKey = null;
        placedLoss = float.PositiveInfinity;
        if (candidateTier.Layers.Count == 0 || !float.IsFinite(candidateTier.Loss) || candidateTier.Loss <= 0f)
            return false;

        string ceTargetKey = item.ComboLayers is { Count: >= 2 }
            ? BuildComboTargetCacheKey(item.ComboLayers)
            : $"gm:{item.Program}";
        var ceTargets = ctx.CrossEvalTargetsCache.GetOrAdd(
            ceTargetKey,
            _ => new Lazy<List<CrossEvalTarget>>(
                () => BuildCrossEvalTargets(
                    item.Program, item.ComboLayers, ctx.Sf2Path, ctx.SampleRate,
                    sharedProbeCache: null, registerAnchors: item.RegisterAnchors, keyRange: item.KeyRange),
                LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        if (ceTargets.Count == 0)
            return false;

        Dictionary<string, float> matrix = candidateTier.CrossEvalMatrix is { Count: > 0 } existingMat
            ? existingMat
            : ComputeTiersCrossEvalMatrixBatched([(candidateTier, item.CellKey)], ceTargets, ctx.SampleRate, ctx.Is6581, ctx.Multispeed)[0];
        if (matrix.Count == 0)
            return false;

        Dictionary<string, float> curLosses = new(StringComparer.OrdinalIgnoreCase);
        var silentAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (ctx.Sync)
        {
            if (!ctx.EntryMap.TryGetValue(item.EntryId, out var curEntry))
                return false;
            foreach (var c in curEntry.Cells)
            {
                if (c.Tiers.Count == 0) continue;
                string ck = SidFontCellKey.Format(c.Register, c.Duration, c.VelocityBand, c.Articulation);
                curLosses[ck] = c.Tiers.Min(t => t.Loss);
            }
            if (curEntry.Aliases is not null)
            {
                foreach (var (ak, al) in curEntry.Aliases)
                {
                    if (al.IsSilentProbe)
                    {
                        silentAliases.Add(ak);
                        continue;
                    }
                    if (!curLosses.ContainsKey(ak) && al.EvalLoss is { } el && float.IsFinite(el))
                        curLosses[ak] = el;
                }
            }
        }

        var ceByRetrig = new Dictionary<string, CrossEvalTarget>(StringComparer.OrdinalIgnoreCase);
        foreach (var ct in ceTargets)
            ceByRetrig[ct.RetrigKey] = ct;

        // Check retrigger targets where matrix predicts improvement over current target loss, sorted by lowest matrix loss.
        var shortlist = new List<(string Key, float MatrixLoss, float CurLoss)>();
        foreach (var (mk, ml) in matrix)
        {
            if (!SidFontCellKey.TryParse(mk, out _, out _, out _, out string art)
                || !string.Equals(art, "retrigger", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mk, item.CellKey, StringComparison.OrdinalIgnoreCase))
                continue;
            if (silentAliases.Contains(mk) || !float.IsFinite(ml) || ml <= 0f || !ceByRetrig.ContainsKey(mk))
                continue;
            float curL = curLosses.GetValueOrDefault(mk, float.PositiveInfinity);
            if (float.IsInfinity(curL) || ml < curL + 0.015f)
                shortlist.Add((mk, ml, curL));
        }
        if (shortlist.Count == 0)
            return false;

        shortlist.Sort((a, b) => a.MatrixLoss.CompareTo(b.MatrixLoss));
        int voicesMode = ResolveTierVoicesMode(candidateTier.Kind);
        string? winKey = null;
        float winLoss = float.PositiveInfinity;
        for (int i = 0; i < shortlist.Count && i < 4; i++)
        {
            var (tk, _, curL) = shortlist[i];
            if (SidFontCellKey.TryParse(tk, out _, out string candDur, out _, out _)
                && SidFontTier.IsCrossDurationLeakUnsafe(item.Dur, candDur, candidateTier))
            {
                continue;
            }
            var ct = ceByRetrig[tk];
            float exactLoss = EvalMelodicTierLossEx(
                ct.Refs, ct.Samples, candidateTier,
                ctx.SampleRate, ctx.Is6581, ctx.Multispeed, voicesMode,
                enableAaDecimation: 1, enableOnsetAlign: 1);
            if (float.IsFinite(exactLoss) && exactLoss > 0f && exactLoss < curL - 1e-4f && exactLoss < winLoss)
            {
                if (!SidFontCascadeSync.IsPlausibleNewBackport(candidateTier, candidateTier with { Loss = exactLoss }))
                    continue;
                winKey = tk;
                winLoss = exactLoss;
            }
        }
        if (winKey is null || !SidFontCellKey.TryParse(winKey, out string wReg, out string wDur, out string wVel, out string wArt))
            return false;

        var winTarget = ceByRetrig[winKey];
        var placedMatrix = ComputeTiersCrossEvalMatrixBatched([(candidateTier with { Loss = winLoss }, winKey)], ceTargets, ctx.SampleRate, ctx.Is6581, ctx.Multispeed)[0];
        float? winLoudness = candidateTier.LoudnessDb;
        float? winSpecDelta = candidateTier.SpecDeltaDb;
        float? winSpecCorr = candidateTier.SpecCorr2D;
        SidFontQualityProfile? winQp = null;
        if (winTarget.Refs.Length > 0 && winTarget.Samples.Length == winTarget.Refs.Length)
        {
            bool aaDecim = ctx.Preset.Options.EnableAaDecimation != 0;
            var anchorWavs = new List<float[]>(winTarget.Refs.Length);
            for (int ai = 0; ai < winTarget.Refs.Length; ai++)
            {
                var aSamp = winTarget.Samples[ai];
                anchorWavs.Add(RenderTierMonoForLoudness(
                    candidateTier, aSamp.MidiPitch, aSamp.GateSec, aSamp.VelocityDyn,
                    ctx.Multispeed, ctx.SampleRate, ctx.Is6581, aaDecim));
            }
            int cIdx = winTarget.Refs.Length / 2;
            float[] cRef = winTarget.Refs[cIdx];
            float[] cWav = anchorWavs[cIdx];
            var refVis = SidFontVisuals.ComputeVisualRecord(cRef, (int)ctx.SampleRate);
            var sidVis = SidFontVisuals.ComputeVisualRecord(cWav, (int)ctx.SampleRate);
            var metrics = SidFontVisuals.ComputeSpectrogramMetrics(refVis, sidVis);
            winLoudness = SidFontVisuals.ComputeGainDb(cRef, cWav);
            winSpecDelta = (float)Math.Round(metrics.SpecDeltaDb, 2, MidpointRounding.AwayFromZero);
            winSpecCorr = (float)Math.Round(metrics.SpecCorr2D, 4, MidpointRounding.AwayFromZero);
            winQp = SidFontQualityGate.EvaluateProfileForAnchors(
                anchorWavs, winTarget.Refs, ctx.SampleRate, winTarget.Samples[cIdx].GateSec, candidateTier);
        }
        if (winQp is null || SidFontQualityGate.HasCriticalDefect(winQp))
            return false;

        var placedMetaCell = new SidFontCell
        {
            Register = wReg,
            Duration = wDur,
            VelocityBand = wVel,
            Articulation = wArt,
        };
        var placedTier = SidFontQualityGate.AttachCompatibleCrossEvalStats(
            candidateTier with
            {
                Loss = winLoss,
                Origin = SidFontTierOrigins.Inherited,
                SourceMultispeed = candidateTier.SourceMultispeed,
                LossBreakdown = null,
                LoudnessDb = winLoudness,
                SpecDeltaDb = winSpecDelta,
                SpecCorr2D = winSpecCorr,
                CrossEvalMatrix = placedMatrix.Count > 0 ? placedMatrix : null,
                QualityProfile = winQp,
            },
            placedMetaCell);
        SidFontEntry? snapEntry = null;
        IReadOnlyList<SidFontVisualRecord>? visualsSnap = null;
        lock (ctx.Sync)
        {
            if (!ctx.EntryMap.TryGetValue(item.EntryId, out var entry))
                return false;
            var existingTargetCell = entry.Cells.FirstOrDefault(c =>
                string.Equals(c.Register, wReg, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Duration, wDur, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.VelocityBand, wVel, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Articulation, wArt, StringComparison.OrdinalIgnoreCase));
            var mergedTiers = new List<SidFontTier>();
            if (existingTargetCell is not null)
            {
                var existingSameKind = existingTargetCell.Tiers.FirstOrDefault(t =>
                    string.Equals(t.Kind, placedTier.Kind, StringComparison.OrdinalIgnoreCase));
                if (existingSameKind is not null && !SidFontQualityGate.ShouldReplaceTier(existingSameKind, placedTier))
                    return false;
                mergedTiers.AddRange(existingTargetCell.Tiers);
            }
            mergedTiers.Add(placedTier);
            var prunedPlaced = SidFontArchive.ParetoPruneTiers(mergedTiers);
            if (prunedPlaced.Count == 0 || !prunedPlaced.Any(t => ReferenceEquals(t, placedTier)))
                return false;

            var nextCell = existingTargetCell is not null
                ? existingTargetCell with { Tiers = prunedPlaced }
                : new SidFontCell
                {
                    Register = wReg,
                    Duration = wDur,
                    VelocityBand = wVel,
                    Articulation = wArt,
                    TotalRestarts = 0,
                    Effort = ctx.EffortLabel,
                    Tiers = prunedPlaced,
                };
            var updatedCells = entry.Cells
                .Where(c => !ReferenceEquals(c, existingTargetCell))
                .ToList();
            updatedCells.Add(nextCell);

            Dictionary<string, SidFontCellAlias>? aliasMap = entry.Aliases is not null
                ? new Dictionary<string, SidFontCellAlias>(entry.Aliases, StringComparer.OrdinalIgnoreCase)
                : null;
            if (aliasMap is not null && aliasMap.TryGetValue(winKey, out var winAlias) && winAlias.IsSilentProbe)
                return false;
            aliasMap?.Remove(winKey);
            if (aliasMap is not null && item.ExistingAlias is not null
                && !SidFontTier.IsCrossDurationLeakUnsafe(wDur, item.Dur, placedTier)
                && aliasMap.TryGetValue(item.CellKey, out var curSelfAlias) && !curSelfAlias.IsSilentProbe
                && placedMatrix.TryGetValue(item.CellKey, out float selfMat) && float.IsFinite(selfMat) && selfMat > 0f
                && (!curSelfAlias.EvalLoss.HasValue || selfMat < curSelfAlias.EvalLoss.Value - 1e-4f))
            {
                aliasMap[item.CellKey] = curSelfAlias with
                {
                    Target = winKey,
                    Reason = "cross_eval_upgrade",
                    EvalLoss = selfMat,
                    DeltaLoss = selfMat - winLoss,
                };
            }

            entry = entry with
            {
                Cells = updatedCells,
                Aliases = aliasMap is { Count: > 0 } ? aliasMap : null,
                UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            };
            ctx.EntryMap[item.EntryId] = entry;
            ctx.EntryVersions.AddOrUpdate(item.EntryId, 1, (_, v) => v + 1);
            snapEntry = entry;
            visualsSnap = ctx.Visuals.Count > 0 ? ctx.Visuals.ToArray() : null;
        }
        if (snapEntry is not null)
            OnEntryUpdated?.Invoke(ctx.OutPath, snapEntry, visualsSnap);

        placedTargetKey = winKey;
        placedLoss = winLoss;
        return true;
    }

    private void ProcessMelodicLegatoRepairOnly(
        BuildRunContext ctx,
        MelodicWorkItem item,
        int workerId,
        string label,
        float[][] refs,
        NativeNoteSample[] samples,
        float velDyn,
        int centerIdx,
        int centerPitch,
        SidFontVisualRecord? existingCenterVis,
        SidFontVisualRecord? visualRec)
    {
        string legatoKey = SidFontCellKey.Format(item.Reg, item.Dur, item.Vel, "legato");
        SidFontCell? sourceRetrigCell = item.ExistingCell;
        SidFontCell? existingLegatoCell = null;
        lock (ctx.Sync)
        {
            if (ctx.EntryMap.TryGetValue(item.EntryId, out var curE))
            {
                if (sourceRetrigCell is null && item.ExistingAlias is { Target: { Length: > 0 } tgt })
                    sourceRetrigCell = ResolveAliasTargetCell(curE, tgt, maxHops: 4);
                existingLegatoCell = curE.Cells.FirstOrDefault(c =>
                    string.Equals(c.Register, item.Reg, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.Duration, item.Dur, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.VelocityBand, item.Vel, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.Articulation, "legato", StringComparison.OrdinalIgnoreCase));
            }
        }

        if (sourceRetrigCell is null || sourceRetrigCell.Tiers.Count == 0)
        {
            string nsEntryName = item.EntryName;
            float nsBestLoss = float.PositiveInfinity;
            int nsCellsCount = 0;
            bool nsDone;
            lock (ctx.Sync)
            {
                if (ctx.EntryMap.TryGetValue(item.EntryId, out var curE))
                {
                    nsEntryName = curE.Name;
                    nsCellsCount = curE.Cells.Count;
                    nsBestLoss = curE.Cells.Where(c => c.Tiers.Count > 0).Select(c => c.Tiers.Min(t => t.Loss)).DefaultIfEmpty(float.PositiveInfinity).Min();
                }
                nsDone = ctx.PendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
                if (!nsDone)
                    ctx.CheckpointWriter.RequestSave();
            }
            FinalizeAndSaveEntryIfDone(ctx, item.EntryId, ref nsEntryName, ref nsBestLoss, ref nsCellsCount, nsDone);
            var skipSnap = ctx.Tracker.MarkCompleted(workerId, label, float.NaN);
            ctx.EmitProgress(skipSnap);
            OnCellCompleted?.Invoke(item.SlotIndex, workerId, item.EntryId, item.CellKey, SidFontClusterState.Skipped, null, "legato_repair_no_source", false, 0);
            if (nsDone)
                OnInstrumentCompleted?.Invoke(item.EntryId, nsEntryName, nsBestLoss, nsCellsCount, ctx.OutPath);
            return;
        }

        float oldLegBest = existingLegatoCell is { Tiers.Count: > 0 }
            ? existingLegatoCell.Tiers.Min(t => t.Loss)
            : float.PositiveInfinity;

        var candidateTiers = new List<SidFontTier>();
        if (existingLegatoCell is not null)
            candidateTiers.AddRange(existingLegatoCell.Tiers.Where(t => float.IsFinite(t.Loss) && t.Loss > 0f));

        // 1. Evaluate source retrigger tiers (1V + 2V/3V) directly on this cell's target.
        foreach (var rt in sourceRetrigCell.Tiers)
        {
            if (rt.Layers.Count == 0) continue;
            float rtLoss = EvalMelodicTierLossEx(
                refs, samples, rt, ctx.SampleRate, ctx.Is6581, ctx.Multispeed,
                ResolveTierVoicesMode(rt.Kind), enableAaDecimation: 1, enableOnsetAlign: 1);
            if (float.IsFinite(rtLoss) && rtLoss > 0f && SidFontCascadeSync.IsPlausibleNewBackport(rt, rt with { Loss = rtLoss }))
            {
                candidateTiers.Add(rt with
                {
                    Loss = rtLoss,
                    Origin = SidFontTierOrigins.Inherited,
                    SourceMultispeed = rt.SourceMultispeed,
                    LossBreakdown = null,
                    LoudnessDb = null,
                    SpecDeltaDb = null,
                    SpecCorr2D = null,
                    CrossEvalMatrix = null,
                    QualityProfile = null,
                });
            }
        }

        // 2. Refine 1V legato retrigger from best 1V realizable layer of sourceRetrigCell.
        var base1vTier = sourceRetrigCell.Tiers
            .Where(t => t.Voices == 1 && t.Layers.Count > 0)
            .OrderBy(t => t.Loss)
            .FirstOrDefault() ?? sourceRetrigCell.Tiers.First(t => t.Layers.Count > 0);
        var baseLayer = base1vTier.Layers[0].WithoutModBits();
        var baseG = baseLayer.ResolveGenome();
        var baseF = baseLayer.ResolveFilter();
        float[] centerRef = refs[centerIdx];
        NativeNoteSample centerSample = samples[centerIdx];
        s_managedSubProgress[workerId] = new SidFontWorkerSubProgress("Legato", 50, 1, 1, oldLegBest);
        int legRc;
        NativeSidGenome legG;
        unsafe
        {
            fixed (float* pCenter = centerRef)
            {
                legRc = NativeDsp.chipforge_refine_legato_retrigger(
                    pCenter, (nuint)centerRef.Length, in centerSample, in baseG, in baseF,
                    ctx.SampleRate, ctx.Is6581 ? (byte)1 : (byte)0, ctx.Multispeed, 0f, out legG);
            }
        }
        if (legRc == 0 && !GenomesEqual(in baseG, in legG))
        {
            var legLayer = SidFontLayer.FromNative(in legG, in baseF, ctx.ModelNorm).WithoutModBits();
            var legStoredG = legLayer.ResolveGenome();
            float legLoss = EvalGenomeLoss(refs, samples, in legStoredG, in baseF, ctx.SampleRate, ctx.Is6581, ctx.Multispeed);
            if (float.IsFinite(legLoss) && legLoss > 0f)
            {
                bool legFilt = baseF.FiltEnabled != 0;
                candidateTiers.Add(new SidFontTier
                {
                    Kind = legFilt ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v,
                    Voices = 1,
                    Chips = [ctx.ModelNorm],
                    NeedsFilter = legFilt,
                    Loss = legLoss,
                    TableCost = legLayer.ComputeTableCost(),
                    Layers = [legLayer],
                    Origin = SidFontTierOrigins.Native,
                    SourceMultispeed = ctx.Multispeed,
                });
            }
        }

        bool aaDecimation = ctx.Preset.Options.EnableAaDecimation != 0;
        SidFontVisualRecord? centerRefVis = visualRec ?? existingCenterVis;

        // 2b. Also refine the best realizable 2V/3V tier so multi-voice retrigger winners
        // are not stranded on weak 1V legato tiers.
        var bestMvRetrig = candidateTiers
            .Where(t => t.Origin == SidFontTierOrigins.Inherited
                && t.Voices >= 2 && t.Layers.Count > 0 && float.IsFinite(t.Loss) && t.Loss > 0f)
            .OrderBy(SidFontQualityGate.ComputeCompositeScore)
            .ThenBy(t => t.Loss)
            .FirstOrDefault();
        if (bestMvRetrig is not null)
        {
            var mvLegTier = TryRefineMultiVoiceLegatoTier(
                bestMvRetrig, refs, samples, centerIdx, item.GateSec, velDyn,
                ctx.SampleRate, ctx.Is6581, ctx.Multispeed, aaDecimation, centerRefVis);
            if (mvLegTier is not null)
                candidateTiers.Add(mvLegTier);
        }
        var profiledLegCandidates = candidateTiers
            .Select(t =>
            {
                if (t.LoudnessDb.HasValue && t.SpecDeltaDb.HasValue && t.SpecCorr2D.HasValue && t.QualityProfile is not null)
                    return t;
                var anchorWavs = new List<float[]>(refs.Length);
                for (int ai = 0; ai < refs.Length; ai++)
                {
                    anchorWavs.Add(RenderTierMonoForLoudness(
                        t, samples[ai].MidiPitch, samples[ai].GateSec, samples[ai].VelocityDyn,
                        ctx.Multispeed, ctx.SampleRate, ctx.Is6581, aaDecimation));
                }
                float[] tWav = anchorWavs[centerIdx];
                centerRefVis ??= SidFontVisuals.ComputeVisualRecord(centerRef, (int)ctx.SampleRate);
                var sidVis = SidFontVisuals.ComputeVisualRecord(tWav, (int)ctx.SampleRate);
                var metrics = SidFontVisuals.ComputeSpectrogramMetrics(centerRefVis, sidVis);
                var qp = t.QualityProfile ?? SidFontQualityGate.EvaluateProfileForAnchors(
                    anchorWavs, refs, ctx.SampleRate, item.GateSec, t);
                return t with
                {
                    LoudnessDb = t.LoudnessDb ?? SidFontVisuals.ComputeGainDb(centerRef, tWav),
                    SpecDeltaDb = t.SpecDeltaDb ?? (float)Math.Round(metrics.SpecDeltaDb, 2, MidpointRounding.AwayFromZero),
                    SpecCorr2D = t.SpecCorr2D ?? (float)Math.Round(metrics.SpecCorr2D, 4, MidpointRounding.AwayFromZero),
                    QualityProfile = qp,
                };
            })
            .Where(t => t.QualityProfile is not null)
            .ToList();
        var prunedLeg = SidFontArchive.ParetoPruneTiers(profiledLegCandidates);

        if (prunedLeg.Count == 0)
        {
            string emEntryName = item.EntryName;
            float emBestLoss = oldLegBest;
            int emCellsCount = 0;
            bool emDone;
            lock (ctx.Sync)
            {
                if (ctx.EntryMap.TryGetValue(item.EntryId, out var curE))
                {
                    emEntryName = curE.Name;
                    emCellsCount = curE.Cells.Count;
                    emBestLoss = curE.Cells.Where(c => c.Tiers.Count > 0).Select(c => c.Tiers.Min(t => t.Loss)).DefaultIfEmpty(oldLegBest).Min();
                }
                emDone = ctx.PendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
                if (!emDone)
                    ctx.CheckpointWriter.RequestSave();
            }
            FinalizeAndSaveEntryIfDone(ctx, item.EntryId, ref emEntryName, ref emBestLoss, ref emCellsCount, emDone);
            var skipSnap = ctx.Tracker.MarkCompleted(workerId, label, oldLegBest);
            ctx.EmitProgress(skipSnap);
            OnCellCompleted?.Invoke(item.SlotIndex, workerId, item.EntryId, item.CellKey, SidFontClusterState.Skipped, oldLegBest, "legato_repair_empty", false, existingLegatoCell?.TotalRestarts ?? 0);
            if (emDone)
                OnInstrumentCompleted?.Invoke(item.EntryId, emEntryName, emBestLoss, emCellsCount, ctx.OutPath);
            return;
        }

        var bestLegTier = prunedLeg
            .OrderBy(SidFontQualityGate.ComputeCompositeScore)
            .ThenBy(t => t.Loss)
            .First();
        float newLegBest = bestLegTier.Loss;
        bool improved = newLegBest < oldLegBest - 1e-4f;
        int nextLegRestarts = (existingLegatoCell?.TotalRestarts ?? 0) + 1;

        SidFontEntry? entrySnap = null;
        IReadOnlyList<SidFontVisualRecord>? visualsSnap = null;
        string entryNameFinal = item.EntryName;
        float entryBestLossSnap = newLegBest;
        int entryCellsCountSnap = 0;
        bool entryDone;
        lock (ctx.Sync)
        {
            if (ctx.EntryMap.TryGetValue(item.EntryId, out var entry))
            {
                var updatedLegCell = new SidFontCell
                {
                    Register = item.Reg,
                    Duration = item.Dur,
                    VelocityBand = item.Vel,
                    Articulation = "legato",
                    LoudnessDb = bestLegTier.LoudnessDb ?? 0f,
                    VisualId = existingLegatoCell?.VisualId ?? item.ExistingCell?.VisualId,
                    TotalRestarts = nextLegRestarts,
                    Effort = ctx.EffortLabel,
                    Tiers = prunedLeg,
                };
                var updatedCells = entry.Cells
                    .Where(c => !(string.Equals(c.Register, item.Reg, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(c.Duration, item.Dur, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(c.VelocityBand, item.Vel, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(c.Articulation, "legato", StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                updatedCells.Add(updatedLegCell);
                var aliasMap = entry.Aliases is not null
                    ? new Dictionary<string, SidFontCellAlias>(entry.Aliases, StringComparer.OrdinalIgnoreCase)
                    : null;
                aliasMap?.Remove(legatoKey);
                entry = entry with
                {
                    Cells = updatedCells,
                    Aliases = aliasMap is { Count: > 0 } ? aliasMap : null,
                    UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                };
                ctx.EntryMap[item.EntryId] = entry;
                ctx.EntryVersions.AddOrUpdate(item.EntryId, 1, (_, v) => v + 1);
                entrySnap = entry;
                visualsSnap = ctx.Visuals.Count > 0 ? ctx.Visuals.ToArray() : null;
                ctx.NewlyComputed++;
                entryNameFinal = entry.Name;
                entryCellsCountSnap = entry.Cells.Count;
                entryBestLossSnap = entry.Cells.Where(c => c.Tiers.Count > 0).Select(c => c.Tiers.Min(t => t.Loss)).DefaultIfEmpty(newLegBest).Min();
            }
            entryDone = ctx.PendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
            if (!entryDone)
                ctx.CheckpointWriter.RequestSave();
        }
        if (entrySnap is not null)
            OnEntryUpdated?.Invoke(ctx.OutPath, entrySnap, visualsSnap);
        FinalizeAndSaveEntryIfDone(ctx, item.EntryId, ref entryNameFinal, ref entryBestLossSnap, ref entryCellsCountSnap, entryDone);

        var snap = ctx.Tracker.MarkCompleted(workerId, label, newLegBest);
        ctx.EmitProgress(snap);
        OnLog?.Invoke(FormatCompletedLine(snap, $"{label} ({item.EntryName}) [legato-repair {oldLegBest:F4}->{newLegBest:F4}]", newLegBest, bestLegTier.Kind));
        OnCellCompleted?.Invoke(item.SlotIndex, workerId, item.EntryId, item.CellKey, improved ? SidFontClusterState.Improved : SidFontClusterState.Done, newLegBest, null, improved, nextLegRestarts);
        if (entryDone)
            OnInstrumentCompleted?.Invoke(item.EntryId, entryNameFinal, entryBestLossSnap, entryCellsCountSnap, ctx.OutPath);
    }

    internal static SidFontTier? TryRefineMultiVoiceLegatoTier(
        SidFontTier sourceTier,
        float[][] refs,
        NativeNoteSample[] samples,
        int centerIdx,
        float gateSec,
        float velDyn,
        uint sampleRate,
        bool is6581,
        int multispeed,
        bool aaDecimation,
        SidFontVisualRecord? centerRefVis = null)
    {
        if (sourceTier.Voices < 2 || sourceTier.Layers.Count == 0 || refs.Length == 0 || samples.Length == 0)
            return null;
        if (centerIdx < 0 || centerIdx >= refs.Length || centerIdx >= samples.Length)
            return null;

        float[] centerRef = refs[centerIdx];
        NativeNoteSample centerSample = samples[centerIdx];
        var refinedLayers = new List<SidFontLayer>(sourceTier.Layers.Count);
        bool anyChanged = false;

        for (int li = 0; li < sourceTier.Layers.Count; li++)
        {
            SidFontLayer origLayer = sourceTier.Layers[li];
            bool stripMod = sourceTier.Kind is SidFontTierKinds.CrossSid2v or SidFontTierKinds.CrossSid3v
                || (sourceTier.Kind == SidFontTierKinds.SameChip2v && sourceTier.Layers.Count >= 2)
                || (sourceTier.Kind == SidFontTierKinds.SameChip3v && sourceTier.Layers.Count >= 3)
                || (sourceTier.Kind == SidFontTierKinds.SameChip3v && sourceTier.Layers.Count == 2 && li >= 1);
            SidFontLayer baseLayer = stripMod ? origLayer.WithoutModBits() : origLayer;
            NativeSidGenome baseG = baseLayer.ResolveGenome();
            NativeFilterSpec baseF = baseLayer.ResolveFilter();

            int legRc;
            NativeSidGenome legG;
            unsafe
            {
                fixed (float* pCenter = centerRef)
                {
                    legRc = NativeDsp.chipforge_refine_legato_retrigger(
                        pCenter,
                        (nuint)centerRef.Length,
                        in centerSample,
                        in baseG,
                        in baseF,
                        sampleRate,
                        is6581 ? (byte)1 : (byte)0,
                        multispeed,
                        0f,
                        out legG);
                }
            }

            if (legRc == 0 && !GenomesEqual(in baseG, in legG))
            {
                var updated = SidFontLayer.FromNative(in legG, in baseF, baseLayer.Chip) with
                {
                    DetuneCents = baseLayer.DetuneCents,
                    LayerVol = baseLayer.LayerVol,
                };
                if (stripMod)
                    updated = updated.WithoutModBits();
                NativeSidGenome storedG = updated.ResolveGenome();
                if (!GenomesEqual(in baseG, in storedG))
                    anyChanged = true;
                refinedLayers.Add(updated);
            }
            else
            {
                refinedLayers.Add(baseLayer);
            }
        }

        if (!anyChanged)
            return null;

        SidFontTableCost combinedCost = refinedLayers[0].ComputeTableCost();
        for (int li = 1; li < refinedLayers.Count; li++)
            combinedCost = CombineTableCost(combinedCost, refinedLayers[li].ComputeTableCost());

        var rawTier = sourceTier with
        {
            Layers = refinedLayers,
            TableCost = combinedCost,
            Origin = SidFontTierOrigins.Native,
            SourceMultispeed = multispeed,
            LossBreakdown = null,
            LoudnessDb = null,
            SpecDeltaDb = null,
            SpecCorr2D = null,
            CrossEvalMatrix = null,
            QualityProfile = null,
        };

        float mvLoss = EvalMelodicTierLossEx(
            refs, samples, rawTier, sampleRate, is6581, multispeed,
            ResolveTierVoicesMode(rawTier.Kind), enableAaDecimation: 1, enableOnsetAlign: 1);
        if (!float.IsFinite(mvLoss) || mvLoss <= 0f || mvLoss >= sourceTier.Loss)
            return null;

        var anchorWavs = new List<float[]>(refs.Length);
        var anchorRefs = new List<float[]>(refs.Length);
        for (int ai = 0; ai < refs.Length && ai < samples.Length; ai++)
        {
            anchorWavs.Add(RenderTierMonoForLoudness(
                rawTier, samples[ai].MidiPitch, gateSec, velDyn,
                multispeed, sampleRate, is6581, aaDecimation));
            anchorRefs.Add(refs[ai]);
        }
        float[] centerWav = anchorWavs[centerIdx];
        float loudnessDb = SidFontVisuals.ComputeGainDb(centerRef, centerWav);
        centerRefVis ??= SidFontVisuals.ComputeVisualRecord(centerRef, (int)sampleRate);
        var sidVis = SidFontVisuals.ComputeVisualRecord(centerWav, (int)sampleRate);
        var metrics = SidFontVisuals.ComputeSpectrogramMetrics(centerRefVis, sidVis);
        SidFontQualityProfile? qp = SidFontQualityGate.EvaluateProfileForAnchors(
            anchorWavs, anchorRefs, sampleRate, gateSec, rawTier);

        return rawTier with
        {
            Loss = mvLoss,
            LoudnessDb = loudnessDb,
            SpecDeltaDb = (float)Math.Round(metrics.SpecDeltaDb, 2, MidpointRounding.AwayFromZero),
            SpecCorr2D = (float)Math.Round(metrics.SpecCorr2D, 4, MidpointRounding.AwayFromZero),
            QualityProfile = qp,
        };
    }

    internal static List<SidFontTier> MergeLegatoAndRetriggerTiers(
        SidFontTier? legatoTier,
        SidFontCell? existingLegatoCell,
        IReadOnlyList<SidFontTier> prunedRetriggerTiers,
        IReadOnlyList<SidFontTier>? extraLegatoTiers = null)
    {
        var legCandidates = new List<SidFontTier>();
        if (legatoTier is not null)
            legCandidates.Add(legatoTier);
        if (extraLegatoTiers is not null)
            legCandidates.AddRange(extraLegatoTiers.Where(t => float.IsFinite(t.Loss) && t.Loss > 0f));
        if (existingLegatoCell is not null)
            legCandidates.AddRange(existingLegatoCell.Tiers.Where(t => float.IsFinite(t.Loss) && t.Loss > 0f));

        var baseLegTiers = legCandidates.ToArray();
        foreach (var rt in prunedRetriggerTiers)
        {
            if (rt.Layers.Count == 0 || !float.IsFinite(rt.Loss) || rt.Loss <= 0f)
                continue;
            var rtForLeg = rt with
            {
                Origin = SidFontTierOrigins.Inherited,
                SourceMultispeed = rt.SourceMultispeed,
                LossBreakdown = null,
                LoudnessDb = rt.LoudnessDb,
                SpecDeltaDb = rt.SpecDeltaDb,
                SpecCorr2D = rt.SpecCorr2D,
                CrossEvalMatrix = null,
                QualityProfile = rt.QualityProfile is { } rqp
                    ? rqp with { CrossEvalMedian = null, CrossEvalP90 = null }
                    : null,
            };
            bool rtHasDefect = rtForLeg.QualityProfile is { } rtQp && SidFontQualityGate.HasCriticalDefect(rtQp);
            float rtScore = SidFontQualityGate.ComputeCompositeScore(rtForLeg);
            bool rescuesCatastrophic = baseLegTiers.Length > 0 && baseLegTiers.All(existingLeg =>
                SidFontQualityGate.IsCatastrophicRelativeTo(existingLeg, rtForLeg.Loss, rtScore));
            // Preserve missing 1V/1-chip budget classes (dry_1v vs filtered_1v) from retrigger so
            // ParetoPruneTiers makes the single authoritative budget-class decision (#94, #136).
            bool fillsMissing1vBudgetClass =
                rtForLeg.Voices == 1
                && rtForLeg.Chips.Count == 1
                && !baseLegTiers.Any(existingLeg =>
                    existingLeg.Voices == 1
                    && existingLeg.Chips.Count == 1
                    && (existingLeg.NeedsFilter ? 1 : 0) <= (rtForLeg.NeedsFilter ? 1 : 0)
                    && !SidFontQualityGate.HasTierQualityOrVibratoDefect(existingLeg));
            if (rtHasDefect && !rescuesCatastrophic && !fillsMissing1vBudgetClass)
                continue;
            if (legatoTier is null
                || fillsMissing1vBudgetClass
                || (rtScore < SidFontQualityGate.ComputeCompositeScore(legatoTier)
                    && SidFontQualityGate.ShouldReplaceTier(legatoTier, rtForLeg)))
            {
                legCandidates.Add(rtForLeg);
            }
        }
        return SidFontArchive.ParetoPruneTiers(legCandidates);
    }
}
