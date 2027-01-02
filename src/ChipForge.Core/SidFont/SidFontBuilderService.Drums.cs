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
    public static int ComputeDrumPassBudget(int requestedRestarts, int maxRestarts, int prevRestarts)
    {
        int clampedRestarts = Math.Max(1, requestedRestarts);
        if (maxRestarts <= 0)
            return clampedRestarts;
        int remainingCap = Math.Max(0, maxRestarts - Math.Max(0, prevRestarts));
        return Math.Min(clampedRestarts, remainingCap);
    }

    private static unsafe NativeSidGenome CreateDrumSeedGenome(float maxGateSec = DefaultDrumGateSec)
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
            MaxGateSec = maxGateSec,
            DurRows = 2,
        };
        seedP.WtWave[0] = 0x81;
        seedP.WtNote[0] = 0xD0;
        seedP.WtWave[1] = 0x11;
        seedP.WtNote[1] = 0x00;
        return seedP;
    }

    private void RunDrumWorkerLoop(BuildRunContext ctx, List<DrumWorkItem> drumWork)
    {
        var drumQueue = new ConcurrentQueue<DrumWorkItem>(drumWork);
            int drumWorkerCount = Math.Min(ctx.Workers, drumWork.Count);
            var drumTasks = new Task[drumWorkerCount];
            for (int dw = 0; dw < drumWorkerCount; dw++)
            {
                int workerId = dw;
                drumTasks[dw] = Task.Run(() =>
                {
                    while (!ctx.Ct.IsCancellationRequested && Volatile.Read(ref ctx.StoppedByTimeLimit) == 0)
                    {
                        if (drumQueue.IsEmpty)
                        {
                            lock (_dynamicWorkerLock) Monitor.PulseAll(_dynamicWorkerLock);
                            return;
                        }
                        if (ctx.Options.DynamicWorkers)
                            WaitForDynamicWorkerGate(workerId, ctx.Ct, () => !drumQueue.IsEmpty);
                        if (ctx.Ct.IsCancellationRequested || Volatile.Read(ref ctx.StoppedByTimeLimit) != 0)
                            return;

                        if (!drumQueue.TryDequeue(out var item))
                        {
                            lock (_dynamicWorkerLock) Monitor.PulseAll(_dynamicWorkerLock);
                            return;
                        }

                        ProcessDrumItem(ctx, item, workerId);
                    }
                }, ctx.Ct);
            }
            Task.WaitAll(drumTasks);
    }

    private void ProcessDrumItem(BuildRunContext ctx, DrumWorkItem item, int workerId)
    {
        if (ctx.Ct.IsCancellationRequested || Volatile.Read(ref ctx.StoppedByTimeLimit) != 0)
            return;

        try { _pauseGate.Wait(ctx.Ct); } catch (OperationCanceledException) { return; }
        if (ctx.Ct.IsCancellationRequested) return;

        if (ctx.Options.LimitMinutes > 0.0 && ctx.SwTotal.Elapsed.TotalMinutes >= ctx.Options.LimitMinutes)
        {
            Interlocked.Exchange(ref ctx.StoppedByTimeLimit, 1);
            return;
        }

        string label = item.DrumKit > 0 ? $"PERC_K{item.DrumKit}_{item.Note:D2}" : $"PERC{item.Note:D2}";
        try
        {
            int prevRestarts = item.ExistingCell?.TotalRestarts ?? 0;
            int drumPasses = ComputeDrumPassBudget(ctx.Options.Restarts, ctx.MaxRestarts, prevRestarts);
            if (drumPasses <= 0)
            {
                SkipDrumItemNoBudget(ctx, item, workerId, label, prevRestarts);
                return;
            }

            NativeDsp.chipforge_set_worker_slot(workerId);
            OnCellStarted?.Invoke(item.SlotIndex, workerId, item.EntryId, item.CellKey);
            ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.Sf2Probe);

            float drumGateSec = ResolveDynamicDrumGateSec(ctx.Sf2Path, item.Note, ctx.SampleRate, item.DrumKit, ctx.Sf2ProbeCache);
            float[] wav = RenderDynamicDrumProbe(ctx.Sf2Path, item.Note, ctx.SampleRate, gateSec: drumGateSec, drumKit: item.DrumKit, probeCache: ctx.Sf2ProbeCache);
            SidFontVisualRecord? visualRec = ctx.Options.IncludeVisuals
                ? SidFontVisuals.ComputeVisualRecord(wav, (int)ctx.SampleRate)
                : null;

            var (defaultDrumSeed, drumTopSeeds) = PrepareDrumBucketSeeds(ctx, item, wav, drumGateSec);

            if (ctx.Ct.IsCancellationRequested)
                return;
            try { _pauseGate.Wait(ctx.Ct); } catch (OperationCanceledException) { return; }
            if (ctx.Ct.IsCancellationRequested)
                return;

            OnWorkerPassChanged?.Invoke(workerId, 1, 1, null);
            ulong passSeed = SidFontSeedHelper.ComputeSeedForRestartPass(item.BaseSeed, prevRestarts);
            ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.DrumOptimize, null);

            var (drumCandidates, executedPasses) = OptimizeDrumTiersAndSeeds(
                ctx, item, wav, drumGateSec, defaultDrumSeed, drumTopSeeds, drumPasses, passSeed);

            List<SidFontTier> drumPruned = EnrichAndPruneDrumCandidates(ctx, item, wav, drumGateSec, visualRec, drumCandidates);

            if (drumPruned.Count == 0)
            {
                SkipDrumItemNoCandidate(ctx, item, workerId, label, prevRestarts);
                return;
            }

            CommitDrumResult(ctx, item, workerId, label, prevRestarts, executedPasses, visualRec, drumPruned);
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
            NativeDsp.chipforge_set_worker_slot(-1);
        }
    }

    private void SkipDrumItemNoBudget(BuildRunContext ctx, DrumWorkItem item, int workerId, string label, int prevRestarts)
    {
        bool skipEntryDone;
        string skipEntryName = item.EntryName;
        float skipBestLoss = item.ExistingCell is { Tiers.Count: > 0 } ecL
            ? ecL.Tiers.Where(t => float.IsFinite(t.Loss) && t.Loss > 0f).Select(t => t.Loss).DefaultIfEmpty(0f).Min()
            : 0f;
        int skipCellsCount = 0;
        lock (ctx.Sync)
        {
            Interlocked.Increment(ref ctx.Skipped);
            skipEntryDone = ctx.PendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
            if (!skipEntryDone)
                ctx.CheckpointWriter.RequestSave();
        }
        if (skipEntryDone)
            FinalizeAndSaveEntryIfDone(ctx, item.EntryId, ref skipEntryName, ref skipBestLoss, ref skipCellsCount, true);
        ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.Skipped);
        ctx.Tracker.MarkSkipped(1);
        ctx.EmitProgress(ctx.Tracker.GetSnapshot());
        float? skipLoss = item.ExistingCell is { Tiers.Count: > 0 } ec
            ? ec.Tiers.Where(t => float.IsFinite(t.Loss) && t.Loss > 0f).Select(t => (float?)t.Loss).Min()
            : null;
        OnCellCompleted?.Invoke(
            item.SlotIndex, workerId, item.EntryId, item.CellKey,
            SidFontClusterState.Skipped, skipLoss, null, false, prevRestarts);
        if (skipEntryDone)
            OnInstrumentCompleted?.Invoke(item.EntryId, skipEntryName, skipBestLoss, skipCellsCount, ctx.OutPath);
    }

    private void SkipDrumItemNoCandidate(BuildRunContext ctx, DrumWorkItem item, int workerId, string label, int prevRestarts)
    {
        lock (ctx.Sync)
        {
            _ = ctx.PendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1));
        }
        float? fallbackLoss = item.ExistingCell is { Tiers.Count: > 0 } ? item.ExistingCell.Tiers.Min(t => t.Loss) : null;
        var skipSnap = ctx.Tracker.MarkCompleted(workerId, label, fallbackLoss ?? float.NaN);
        ctx.EmitProgress(skipSnap);
        OnCellCompleted?.Invoke(item.SlotIndex, workerId, item.EntryId, item.CellKey, SidFontClusterState.Skipped, fallbackLoss, null, false, prevRestarts);
        OnMutation?.Invoke(new SidFontMutationEvent(
            DateTime.UtcNow, item.EntryId, item.EntryName, item.CellKey,
            SidFontMutationKind.NoImprovement, null, fallbackLoss, fallbackLoss,
            "No valid drum candidate (kept existing)", [], workerId,
            SidFontMutationReason.DrumNoValidCandidate));
    }

    private (NativeSidGenome DefaultSeed, List<(float Loss, NativeSidGenome Genome, NativeFilterSpec Filter)> TopSeeds)
        PrepareDrumBucketSeeds(BuildRunContext ctx, DrumWorkItem item, float[] wav, float drumGateSec)
    {
        NativeSidGenome defaultDrumSeed = CreateDrumSeedGenome(drumGateSec);
        var drumTopSeeds = new List<(float Loss, NativeSidGenome Genome, NativeFilterSpec Filter)>(4);
        if (ctx.BucketStore is { } drumBucketStore)
        {
            string dBucketKey = $"{item.EntryId}|{item.CellKey}";
            int dMax = ctx.Options.BucketDrainOnly ? 16 : 6;
            var dSeeds = drumBucketStore.GetUnconsumedSeeds(dBucketKey, maxCount: dMax);
            float bestSeedLoss = float.PositiveInfinity;
            var dSample1v = new NativeNoteSample { MidiPitch = item.Note, GateSec = drumGateSec, VelocityDyn = 1.0f };
            foreach (var (dG, dF, dHash, _, _) in dSeeds)
            {
                var dLayer = SidFontLayer.FromNative(in dG, in dF, ctx.ModelNorm).WithoutModBits();
                var cleanDG = dLayer.ResolveGenome();
                var dTierCand = new SidFontTier
                {
                    Kind = dF.FiltEnabled != 0 ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v,
                    Voices = 1,
                    Chips = [ctx.ModelNorm],
                    NeedsFilter = dF.FiltEnabled != 0,
                    Loss = float.PositiveInfinity,
                    TableCost = dLayer.ComputeTableCost(),
                    Layers = [dLayer],
                };
                float dLoss = EvalDrumTierLossEx(
                    wav, in dSample1v, dTierCand, ctx.SampleRate, ctx.Is6581, ctx.Multispeed);
                if (float.IsFinite(dLoss) && dLoss > 0f)
                {
                    drumTopSeeds.Add((dLoss, cleanDG, dF));
                    if (dLoss < bestSeedLoss)
                    {
                        bestSeedLoss = dLoss;
                        defaultDrumSeed = cleanDG;
                    }
                }
                drumBucketStore.MarkConsumed(dBucketKey, dHash, compactConsumed: true);
            }
            if (drumTopSeeds.Count > 1)
                drumTopSeeds.Sort((a, b) => a.Loss.CompareTo(b.Loss));
        }
        return (defaultDrumSeed, drumTopSeeds);
    }

    private (List<SidFontTier> Candidates, int ExecutedPasses) OptimizeDrumTiersAndSeeds(
        BuildRunContext ctx,
        DrumWorkItem item,
        float[] wav,
        float drumGateSec,
        NativeSidGenome defaultDrumSeed,
        List<(float Loss, NativeSidGenome Genome, NativeFilterSpec Filter)> drumTopSeeds,
        int drumPasses,
        ulong passSeed)
    {
        uint drumIters = (uint)Math.Max(120, ctx.Iters / 2 + Math.Max(0, drumPasses - 1) * 40);
        byte chip6581Flag = ctx.Is6581 ? (byte)1 : (byte)0;

        SidFontTier? bestDryTier = null;
        SidFontTier? bestFiltTier = null;
        SidFontTier? bestSameChip2vTier = null;
        SidFontTier? bestSameChip3vTier = null;
        SidFontTier? bestCross2vTier = null;
        SidFontTier? bestCross3vTier = null;

        NativeSidGenome dryG = default;
        float dryL = float.PositiveInfinity;
        NativeSidGenome best1vG = default;
        NativeFilterSpec best1vF = default;
        float best1vLoss = float.PositiveInfinity;
        NativeDrum2SidResult drum2Res = default;
        drum2Res.Loss1v = float.PositiveInfinity;
        drum2Res.Loss2sid = float.PositiveInfinity;
        NativeDrum2SidResult sc2Res = default;
        sc2Res.Loss2sid = float.PositiveInfinity;
        NativeDrum3SidResult sc3Res = default;
        sc3Res.Loss3sid = float.PositiveInfinity;
        NativeDrum3SidResult drum3Res = default;
        drum3Res.Loss3sid = float.PositiveInfinity;

        string dMultiKey = $"{item.EntryId}|{item.CellKey}";
        List<NativeDsp.NativeDiscoverMultiHit>? dMultiSeeds = (ctx.Options.CrossSid && !ctx.Options.OnlyMissing1v && ctx.BucketStore is { } drumMultiStorePre)
            ? drumMultiStorePre.GetTopMultiSeeds(dMultiKey, max2v: 4, max3v: 2)
            : null;
        byte enableDrumCross2v3v = (ctx.Options.CrossSid && !ctx.Options.OnlyMissing1v) ? (byte)1 : (byte)0;

        int executedPasses = 1;
        unsafe
        {
            fixed (float* pWav = wav)
            {
                int dPolishCount = drumTopSeeds.Count > 1
                    ? Math.Min(
                        Math.Max(1, drumPasses),
                        ctx.Options.BucketDrainOnly ? drumTopSeeds.Count : Math.Min(4, drumTopSeeds.Count))
                    : 1;
                executedPasses = dPolishCount;
                for (int di = 0; di < dPolishCount; di++)
                {
                    NativeSidGenome seedCopy = di < drumTopSeeds.Count ? drumTopSeeds[di].Genome : defaultDrumSeed;
                    NativeSidGenome candDryG = default;
                    float candDryL = float.PositiveInfinity;
                    NativeDrum2SidResult candDrum2 = default;
                    candDrum2.Loss1v = float.PositiveInfinity;
                    candDrum2.Loss2sid = float.PositiveInfinity;
                    NativeDrum2SidResult candSc2 = default;
                    candSc2.Loss2sid = float.PositiveInfinity;
                    NativeDrum3SidResult candSc3 = default;
                    candSc3.Loss3sid = float.PositiveInfinity;
                    NativeDrum3SidResult candDrum3 = default;
                    candDrum3.Loss3sid = float.PositiveInfinity;

                    int rcAll = NativeDsp.chipforge_optimize_drum_all_tiers_ex(
                        pWav,
                        (nuint)wav.Length,
                        drumGateSec,
                        item.Note,
                        ctx.SampleRate,
                        chip6581Flag,
                        ctx.Multispeed,
                        drumIters,
                        passSeed ^ (ulong)di,
                        enableDrumCross2v3v,
                        (ctx.Options.SameChipMultiVoice && !ctx.Options.OnlyMissing1v) ? (byte)1 : (byte)0,
                        enableDrumCross2v3v,
                        &seedCopy,
                        &candDryG,
                        &candDryL,
                        &candDrum2,
                        &candSc2,
                        &candSc3,
                        &candDrum3);
                    if (rcAll != 0)
                        throw new InvalidOperationException($"chipforge_optimize_drum_all_tiers_ex failed for note {item.Note} with code {rcAll}.");

                    if (float.IsFinite(candDryL) && candDryL > 0f && candDryL < dryL)
                    {
                        dryG = candDryG;
                        dryL = candDryL;
                    }
                    if (float.IsFinite(candDrum2.Loss1v) && candDrum2.Loss1v > 0f && candDrum2.Loss1v < best1vLoss)
                    {
                        best1vG = candDrum2.G1;
                        best1vF = candDrum2.F1;
                        best1vLoss = candDrum2.Loss1v;
                    }
                    if (candDrum2.Has2sid != 0 && float.IsFinite(candDrum2.Loss2sid) && candDrum2.Loss2sid > 0f && candDrum2.Loss2sid < drum2Res.Loss2sid)
                        drum2Res = candDrum2;
                    if (candSc2.Has2sid != 0 && float.IsFinite(candSc2.Loss2sid) && candSc2.Loss2sid > 0f && candSc2.Loss2sid < sc2Res.Loss2sid)
                        sc2Res = candSc2;
                    if (candSc3.Has3sid != 0 && float.IsFinite(candSc3.Loss3sid) && candSc3.Loss3sid > 0f && candSc3.Loss3sid < sc3Res.Loss3sid)
                        sc3Res = candSc3;
                    if (candDrum3.Has3sid != 0 && float.IsFinite(candDrum3.Loss3sid) && candDrum3.Loss3sid > 0f && candDrum3.Loss3sid < drum3Res.Loss3sid)
                        drum3Res = candDrum3;
                }
            }
        }

        if (float.IsFinite(dryL) && dryL > 0f)
        {
            var dryLayer = SidFontLayer.FromNative(in dryG, default, ctx.ModelNorm);
            bestDryTier = new SidFontTier
            {
                Kind = SidFontTierKinds.Dry1v,
                Voices = 1,
                Chips = [ctx.ModelNorm],
                NeedsFilter = false,
                Loss = dryL,
                TableCost = dryLayer.ComputeTableCost(),
                Layers = [dryLayer],
            };
        }

        if (float.IsFinite(best1vLoss) && best1vLoss > 0f)
        {
            bool filt1vActive = best1vF.FiltEnabled != 0;
            if (filt1vActive)
            {
                var l1v = SidFontLayer.FromNative(in best1vG, in best1vF, ctx.ModelNorm);
                bestFiltTier = new SidFontTier
                {
                    Kind = SidFontTierKinds.Filtered1v,
                    Voices = 1,
                    Chips = [ctx.ModelNorm],
                    NeedsFilter = true,
                    Loss = best1vLoss,
                    TableCost = l1v.ComputeTableCost(),
                    Layers = [l1v],
                };
            }
            else if (bestDryTier is null || best1vLoss < bestDryTier.Loss)
            {
                var l1vDry = SidFontLayer.FromNative(in best1vG, in best1vF, ctx.ModelNorm);
                bestDryTier = new SidFontTier
                {
                    Kind = SidFontTierKinds.Dry1v,
                    Voices = 1,
                    Chips = [ctx.ModelNorm],
                    NeedsFilter = false,
                    Loss = best1vLoss,
                    TableCost = l1vDry.ComputeTableCost(),
                    Layers = [l1vDry],
                };
            }
        }

        if (!ctx.Options.OnlyMissing1v && ctx.Options.CrossSid && drum2Res.Has2sid != 0 && float.IsFinite(drum2Res.Loss2sid) && drum2Res.Loss2sid > 0f)
        {
            var l2v0 = SidFontLayer.FromNative(in drum2Res.G1, in drum2Res.F1, ctx.ModelNorm, detuneCents: 0f, layerVol: 15);
            byte vol2 = Math.Clamp(drum2Res.Vol2, (byte)1, (byte)15);
            var l2v1 = SidFontLayer.FromNative(in drum2Res.G2, in drum2Res.F2, ctx.ModelNorm, detuneCents: drum2Res.Detune2Cents, layerVol: vol2);
            bestCross2vTier = new SidFontTier
            {
                Kind = SidFontTierKinds.CrossSid2v,
                Voices = 2,
                Chips = [ctx.ModelNorm, ctx.ModelNorm],
                NeedsFilter = drum2Res.F1.FiltEnabled != 0 || drum2Res.F2.FiltEnabled != 0,
                Loss = drum2Res.Loss2sid,
                TableCost = CombineTableCost(l2v0.ComputeTableCost(), l2v1.ComputeTableCost()),
                Layers = [l2v0, l2v1],
            };
        }

        if (!ctx.Options.OnlyMissing1v && ctx.Options.SameChipMultiVoice && sc2Res.Has2sid != 0 && float.IsFinite(sc2Res.Loss2sid) && sc2Res.Loss2sid > 0f)
        {
            var sc0 = SidFontLayer.FromNative(in sc2Res.G1, in sc2Res.F1, ctx.ModelNorm, detuneCents: 0f, layerVol: 15);
            byte scVol2 = Math.Clamp(sc2Res.Vol2, (byte)1, (byte)15);
            var sc1 = SidFontLayer.FromNative(in sc2Res.G2, in sc2Res.F2, ctx.ModelNorm, detuneCents: sc2Res.Detune2Cents, layerVol: scVol2);
            bestSameChip2vTier = new SidFontTier
            {
                Kind = SidFontTierKinds.SameChip2v,
                Voices = 2,
                Chips = [ctx.ModelNorm],
                NeedsFilter = sc2Res.F1.FiltEnabled != 0 || sc2Res.F2.FiltEnabled != 0,
                Loss = sc2Res.Loss2sid,
                TableCost = CombineTableCost(sc0.ComputeTableCost(), sc1.ComputeTableCost()),
                Layers = [sc0, sc1],
            };
        }

        if (!ctx.Options.OnlyMissing1v && ctx.Options.SameChipMultiVoice && sc3Res.Has3sid != 0 && float.IsFinite(sc3Res.Loss3sid) && sc3Res.Loss3sid > 0f)
            bestSameChip3vTier = BuildSameChip3vDrumTier(in sc3Res, ctx.ModelNorm);

        if (!ctx.Options.OnlyMissing1v && ctx.Options.CrossSid && drum3Res.Has3sid != 0 && float.IsFinite(drum3Res.Loss3sid) && drum3Res.Loss3sid > 0f)
        {
            byte v1 = Math.Clamp(drum3Res.Vol1, (byte)1, (byte)15);
            byte v2 = Math.Clamp(drum3Res.Vol2, (byte)1, (byte)15);
            byte v3 = Math.Clamp(drum3Res.Vol3, (byte)1, (byte)15);
            var l3v0 = SidFontLayer.FromNative(in drum3Res.G1, in drum3Res.F1, ctx.ModelNorm, detuneCents: drum3Res.Detune1Cents, layerVol: v1);
            var l3v1 = SidFontLayer.FromNative(in drum3Res.G2, in drum3Res.F2, ctx.ModelNorm, detuneCents: drum3Res.Detune2Cents, layerVol: v2);
            var l3v2 = SidFontLayer.FromNative(in drum3Res.G3, in drum3Res.F3, ctx.ModelNorm, detuneCents: drum3Res.Detune3Cents, layerVol: v3);
            bestCross3vTier = new SidFontTier
            {
                Kind = SidFontTierKinds.CrossSid3v,
                Voices = 3,
                Chips = [ctx.ModelNorm, ctx.ModelNorm, ctx.ModelNorm],
                NeedsFilter = drum3Res.F1.FiltEnabled != 0 || drum3Res.F2.FiltEnabled != 0 || drum3Res.F3.FiltEnabled != 0,
                Loss = drum3Res.Loss3sid,
                TableCost = CombineTableCost(CombineTableCost(l3v0.ComputeTableCost(), l3v1.ComputeTableCost()), l3v2.ComputeTableCost()),
                Layers = [l3v0, l3v1, l3v2],
            };
        }

        EvaluateDrumMultiBucketSeeds(ctx, item, wav, drumGateSec, dMultiKey, dMultiSeeds, ref bestCross2vTier, ref bestCross3vTier);

        // Preserve any filtered 1V bucket seed that beats the native 1V filtered result
        var dSampleFilt = new NativeNoteSample { MidiPitch = item.Note, GateSec = drumGateSec, VelocityDyn = 1.0f };
        foreach (var (_, bG, bF) in drumTopSeeds)
        {
            if (bF.FiltEnabled == 0)
                continue;
            var bLayer = SidFontLayer.FromNative(in bG, in bF, ctx.ModelNorm);
            var candFilt = new SidFontTier
            {
                Kind = SidFontTierKinds.Filtered1v,
                Voices = 1,
                Chips = [ctx.ModelNorm],
                NeedsFilter = true,
                Loss = float.PositiveInfinity,
                TableCost = bLayer.ComputeTableCost(),
                Layers = [bLayer],
            };
            float fLoss = EvalDrumTierLossEx(wav, in dSampleFilt, candFilt, ctx.SampleRate, ctx.Is6581, ctx.Multispeed);
            if (float.IsFinite(fLoss) && fLoss > 0f && fLoss < (bestFiltTier?.Loss ?? float.PositiveInfinity))
                bestFiltTier = candFilt with { Loss = fLoss };
        }

        var drumCandidates = new List<SidFontTier>(7);
        if (bestDryTier is not null) drumCandidates.Add(WithTierMaxGateSec(bestDryTier, drumGateSec));
        if (bestFiltTier is not null) drumCandidates.Add(WithTierMaxGateSec(bestFiltTier, drumGateSec));
        if (bestSameChip2vTier is not null) drumCandidates.Add(WithTierMaxGateSec(bestSameChip2vTier, drumGateSec));
        if (bestSameChip3vTier is not null) drumCandidates.Add(WithTierMaxGateSec(bestSameChip3vTier, drumGateSec));
        if (bestCross2vTier is not null) drumCandidates.Add(WithTierMaxGateSec(bestCross2vTier, drumGateSec));
        if (bestCross3vTier is not null) drumCandidates.Add(WithTierMaxGateSec(bestCross3vTier, drumGateSec));
        if ((ctx.Improve || ctx.Options.BucketDrainOnly || ctx.Options.OnlyMissing1v) && item.ExistingCell is not null)
            drumCandidates.AddRange(item.ExistingCell.Tiers);

        return (drumCandidates, executedPasses);
    }

    internal static SidFontTier? BuildSameChip3vDrumTier(in NativeDrum3SidResult sc3Res, string modelNorm)
    {
        if (sc3Res.Has3sid == 0 || !float.IsFinite(sc3Res.Loss3sid) || sc3Res.Loss3sid <= 0f)
            return null;

        bool isRmPlus1v = sc3Res.Vol3 == 0;
        var sc3v0 = SidFontLayer.FromNative(in sc3Res.G1, in sc3Res.F1, modelNorm, detuneCents: 0f, layerVol: 15);
        var sc3v1 = SidFontLayer.FromNative(in sc3Res.G2, in sc3Res.F2, modelNorm, detuneCents: sc3Res.Detune2Cents, layerVol: 15);
        if (isRmPlus1v)
        {
            if (!sc3v0.HasModBits() || sc3v1.HasModBits())
                return null;
            return new SidFontTier
            {
                Kind = SidFontTierKinds.SameChip3v,
                Voices = 3,
                Chips = [modelNorm],
                NeedsFilter = sc3Res.F1.FiltEnabled != 0 || sc3Res.F2.FiltEnabled != 0,
                Loss = sc3Res.Loss3sid,
                TableCost = CombineTableCost(sc3v0.ComputeTableCost(), sc3v1.ComputeTableCost()),
                Layers = [sc3v0, sc3v1],
            };
        }

        var sc3v2 = SidFontLayer.FromNative(in sc3Res.G3, in sc3Res.F3, modelNorm, detuneCents: sc3Res.Detune3Cents, layerVol: 15);
        if (sc3v0.HasModBits() || sc3v1.HasModBits() || sc3v2.HasModBits())
            return null;
        return new SidFontTier
        {
            Kind = SidFontTierKinds.SameChip3v,
            Voices = 3,
            Chips = [modelNorm],
            NeedsFilter = sc3Res.F1.FiltEnabled != 0 || sc3Res.F2.FiltEnabled != 0 || sc3Res.F3.FiltEnabled != 0,
            Loss = sc3Res.Loss3sid,
            TableCost = CombineTableCost(sc3v0.ComputeTableCost(), sc3v1.ComputeTableCost(), sc3v2.ComputeTableCost()),
            Layers = [sc3v0, sc3v1, sc3v2],
        };
    }

    private void EvaluateDrumMultiBucketSeeds(
        BuildRunContext ctx,
        DrumWorkItem item,
        float[] wav,
        float drumGateSec,
        string dMultiKey,
        List<NativeDsp.NativeDiscoverMultiHit>? dMultiSeeds,
        ref SidFontTier? bestCross2vTier,
        ref SidFontTier? bestCross3vTier)
    {
        if (ctx.Options.OnlyMissing1v || !ctx.Options.CrossSid || ctx.BucketStore is not { } drumMultiStore || dMultiSeeds is not { Count: > 0 })
            return;

        var dSample = new NativeNoteSample { MidiPitch = item.Note, GateSec = drumGateSec, VelocityDyn = 1.0f };
        foreach (var mh in dMultiSeeds)
        {
            if (mh.Voices == 2)
            {
                var ml0 = SidFontLayer.FromNative(in mh.G1, in mh.F1, ctx.ModelNorm, 0f, 15).WithoutModBits();
                var ml1 = SidFontLayer.FromNative(in mh.G2, in mh.F2, ctx.ModelNorm, 0f, Math.Clamp(mh.Vol2, (byte)1, (byte)15)).WithoutModBits();
                var cand2 = new SidFontTier
                {
                    Kind = SidFontTierKinds.CrossSid2v,
                    Voices = 2,
                    Chips = [ctx.ModelNorm, ctx.ModelNorm],
                    NeedsFilter = mh.F1.FiltEnabled != 0 || mh.F2.FiltEnabled != 0,
                    Loss = float.PositiveInfinity,
                    TableCost = CombineTableCost(ml0.ComputeTableCost(), ml1.ComputeTableCost()),
                    Layers = [ml0, ml1],
                };
                float mLoss = EvalDrumTierLossEx(wav, in dSample, cand2, ctx.SampleRate, ctx.Is6581, ctx.Multispeed);
                if (float.IsFinite(mLoss) && mLoss > 0f && mLoss < (bestCross2vTier?.Loss ?? float.PositiveInfinity))
                    bestCross2vTier = cand2 with { Loss = mLoss };
            }
            else if (mh.Voices == 3)
            {
                var ml0 = SidFontLayer.FromNative(in mh.G1, in mh.F1, ctx.ModelNorm, 0f, 15).WithoutModBits();
                var ml1 = SidFontLayer.FromNative(in mh.G2, in mh.F2, ctx.ModelNorm, 0f, Math.Clamp(mh.Vol2, (byte)1, (byte)15)).WithoutModBits();
                var ml2 = SidFontLayer.FromNative(in mh.G3, in mh.F3, ctx.ModelNorm, 0f, Math.Clamp(mh.Vol3, (byte)1, (byte)15)).WithoutModBits();
                var cand3 = new SidFontTier
                {
                    Kind = SidFontTierKinds.CrossSid3v,
                    Voices = 3,
                    Chips = [ctx.ModelNorm, ctx.ModelNorm, ctx.ModelNorm],
                    NeedsFilter = mh.F1.FiltEnabled != 0 || mh.F2.FiltEnabled != 0 || mh.F3.FiltEnabled != 0,
                    Loss = float.PositiveInfinity,
                    TableCost = CombineTableCost(CombineTableCost(ml0.ComputeTableCost(), ml1.ComputeTableCost()), ml2.ComputeTableCost()),
                    Layers = [ml0, ml1, ml2],
                };
                float mLoss = EvalDrumTierLossEx(wav, in dSample, cand3, ctx.SampleRate, ctx.Is6581, ctx.Multispeed);
                if (float.IsFinite(mLoss) && mLoss > 0f && mLoss < (bestCross3vTier?.Loss ?? float.PositiveInfinity))
                    bestCross3vTier = cand3 with { Loss = mLoss };
            }
            drumMultiStore.MarkMultiConsumed(dMultiKey, mh.ComboHash, compactConsumed: true);
        }
    }

    private List<SidFontTier> EnrichAndPruneDrumCandidates(
        BuildRunContext ctx,
        DrumWorkItem item,
        float[] wav,
        float drumGateSec,
        SidFontVisualRecord? visualRec,
        List<SidFontTier> drumCandidates)
    {
        bool drumAaDecimation = ctx.Preset.Options.EnableAaDecimation != 0;
        var drumEvalSample = new NativeNoteSample
        {
            MidiPitch = item.Note,
            GateSec = drumGateSec,
            VelocityDyn = 1.0f,
        };
        for (int ci = 0; ci < drumCandidates.Count; ci++)
        {
            var cand = drumCandidates[ci];
            bool illegalMod = (cand.Kind is SidFontTierKinds.Minimal or SidFontTierKinds.Compact
                    or SidFontTierKinds.Dry1v or SidFontTierKinds.Filtered1v
                    or SidFontTierKinds.CrossSid2v or SidFontTierKinds.CrossSid3v
                || (cand.Kind == SidFontTierKinds.SameChip2v && cand.Layers.Count >= 2)
                || (cand.Kind == SidFontTierKinds.SameChip3v && cand.Layers.Count >= 3))
                && cand.Layers.Any(l => l.HasModBits());
            bool illegalSecondaryRm = cand.Kind == SidFontTierKinds.SameChip3v
                && cand.Layers.Count == 2
                && cand.Layers[1].HasModBits();
            bool staleLongGate = drumGateSec > DefaultDrumGateSec + 1e-4f
                && !HasMatchingDrumMaxGateSec(cand, drumGateSec);
            if (illegalMod || illegalSecondaryRm || staleLongGate)
            {
                if (illegalMod || illegalSecondaryRm)
                {
                    cand = illegalSecondaryRm
                        ? cand with { Layers = [cand.Layers[0], cand.Layers[1].WithoutModBits()] }
                        : cand with { Layers = [.. cand.Layers.Select(l => l.WithoutModBits())] };
                }
                if (staleLongGate)
                    cand = WithTierMaxGateSec(cand, drumGateSec);
                float strippedLoss = EvalDrumTierLossEx(
                    wav, in drumEvalSample, cand, ctx.SampleRate, ctx.Is6581, ctx.Multispeed,
                    enableAaDecimation: drumAaDecimation ? (byte)1 : (byte)0);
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
            drumCandidates[ci] = cand;
        }

        SidFontVisualRecord? drumRefVis = visualRec;
        float drumTotalSec = wav.Length / (float)ctx.SampleRate;
        // Evaluate QualityProfile + visual metrics BEFORE ParetoPruneTiers so drum tiers
        // go through the same Two-Stage Quality Gate as melodic tiers.
        for (int ci = 0; ci < drumCandidates.Count; ci++)
        {
            var t = drumCandidates[ci];
            if (!float.IsFinite(t.Loss) || t.Layers.Count == 0)
                continue;
            if (t.QualityProfile is not null && t.LoudnessDb.HasValue && t.SpecDeltaDb.HasValue && t.SpecCorr2D.HasValue)
                continue;
            float[] tWav = RenderTierMonoForLoudness(
                t, item.Note, drumGateSec, 1.0f,
                ctx.Multispeed, ctx.SampleRate, ctx.Is6581, drumAaDecimation,
                totalSecOverride: drumTotalSec);
            SidFontQualityProfile? qp = SidFontQualityGate.EvaluateProfile(
                tWav, wav, ctx.SampleRate, drumGateSec, t);
            if (t.LoudnessDb.HasValue && t.SpecDeltaDb.HasValue && t.SpecCorr2D.HasValue)
            {
                drumCandidates[ci] = t with { QualityProfile = qp };
            }
            else
            {
                drumRefVis ??= SidFontVisuals.ComputeVisualRecord(wav, (int)ctx.SampleRate);
                var sidVis = SidFontVisuals.ComputeVisualRecord(tWav, (int)ctx.SampleRate);
                var metrics = SidFontVisuals.ComputeSpectrogramMetrics(drumRefVis, sidVis);
                drumCandidates[ci] = t with
                {
                    LoudnessDb = SidFontVisuals.ComputeGainDb(wav, tWav),
                    SpecDeltaDb = (float)Math.Round(metrics.SpecDeltaDb, 2, MidpointRounding.AwayFromZero),
                    SpecCorr2D = (float)Math.Round(metrics.SpecCorr2D, 4, MidpointRounding.AwayFromZero),
                    QualityProfile = qp,
                };
            }
        }

        return SidFontArchive.ParetoPruneTiers(drumCandidates);
    }

    private void CommitDrumResult(
        BuildRunContext ctx,
        DrumWorkItem item,
        int workerId,
        string label,
        int prevRestarts,
        int executedPasses,
        SidFontVisualRecord? visualRec,
        List<SidFontTier> drumPruned)
    {
        SidFontTier drumBestTier = drumPruned
            .OrderBy(SidFontQualityGate.ComputeCompositeScore)
            .ThenBy(t => t.Loss)
            .First();
        float drumPrunedBest = drumBestTier.Loss;
        int drumRestarts = prevRestarts + executedPasses;
        float drumLoudnessDb = drumBestTier.LoudnessDb ?? 0f;

        bool wasImproved = false;
        bool wasTierImproved = false;
        if (ctx.Improve && item.ExistingCell is not null)
        {
            float oldDrumBest = item.ExistingCell.Tiers
                .Where(t => float.IsFinite(t.Loss) && t.Loss > 0f)
                .Select(t => t.Loss)
                .DefaultIfEmpty(float.PositiveInfinity)
                .Min();
            wasImproved = drumPrunedBest < oldDrumBest - 1e-4f;
            wasTierImproved = !wasImproved && AnyTierImproved(item.ExistingCell.Tiers, drumPruned);
        }

        int entryCellsCountSnap;
        bool entryDone;
        SidFontEntry drumEntrySnap;
        IReadOnlyList<SidFontVisualRecord>? drumVisualsSnap;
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

            ctx.EntryMap.TryGetValue(item.EntryId, out var prevDrumEntry);
            IReadOnlyDictionary<string, SidFontCellAlias>? keptDrumAliases = prevDrumEntry?.Aliases;
            if (keptDrumAliases is { Count: > 0 } && keptDrumAliases.Keys.Any(k => string.Equals(k, item.CellKey, StringComparison.OrdinalIgnoreCase)))
            {
                var filteredDrumAliases = keptDrumAliases
                    .Where(kv => !string.Equals(kv.Key, item.CellKey, StringComparison.OrdinalIgnoreCase))
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                keptDrumAliases = filteredDrumAliases.Count > 0 ? filteredDrumAliases : null;
            }
            var entry = new SidFontEntry
            {
                Id = item.EntryId,
                Name = item.EntryName,
                Category = SidFontCategories.Drums,
                GmPercNote = item.Note,
                GmDrumKit = item.DrumKit > 0 ? item.DrumKit : null,
                PreviewPattern = prevDrumEntry?.PreviewPattern ?? "drum_beat",
                Tags = prevDrumEntry?.Tags,
                SimilarIds = prevDrumEntry?.SimilarIds,
                Aliases = keptDrumAliases,
                UserLocked = prevDrumEntry?.UserLocked ?? false,
                UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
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
                        Effort = ctx.EffortLabel,
                        Tiers = drumPruned,
                    }
                ],
            };

            ctx.EntryMap[item.EntryId] = entry;
            ctx.EntryVersions.AddOrUpdate(item.EntryId, 1, (_, v) => v + 1);
            drumEntrySnap = entry;
            drumVisualsSnap = ctx.Visuals.Count > 0 ? ctx.Visuals.ToArray() : null;
            ctx.NewlyComputed++;
            entryCellsCountSnap = entry.Cells.Count;
            ctx.CheckpointWriter.RequestSave();
            entryDone = ctx.PendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
        }

        string drumTierKinds = string.Join(",", drumPruned.Select(t => t.Kind));
        float? beforeBest = item.ExistingCell is { Tiers.Count: > 0 }
            ? item.ExistingCell.Tiers.Where(t => float.IsFinite(t.Loss) && t.Loss > 0f).Select(t => (float?)t.Loss).Min()
            : null;
        SidFontMutationKind mKind = wasImproved
            ? SidFontMutationKind.CellImproved
            : (wasTierImproved ? SidFontMutationKind.TierImproved : SidFontMutationKind.NoImprovement);
        SidFontMutationReason mReason = mKind switch
        {
            SidFontMutationKind.CellImproved => beforeBest.HasValue
                ? SidFontMutationReason.DrumBestImproved
                : SidFontMutationReason.DrumBuilt,
            SidFontMutationKind.TierImproved => SidFontMutationReason.DrumTierImproved,
            _ => SidFontMutationReason.DrumUnchanged,
        };
        string mSummary = mKind switch
        {
            SidFontMutationKind.CellImproved => beforeBest.HasValue
                ? string.Create(CultureInfo.InvariantCulture, $"Drum best loss {beforeBest.Value:F3} -> {drumPrunedBest:F3}")
                : string.Create(CultureInfo.InvariantCulture, $"Drum new ({drumPrunedBest:F3})"),
            SidFontMutationKind.TierImproved => string.Create(CultureInfo.InvariantCulture, $"Drum tier gain ({drumPrunedBest:F3})"),
            _ => string.Create(CultureInfo.InvariantCulture, $"Drum unchanged ({drumPrunedBest:F3})"),
        };
        var diffs = OnMutation is not null ? BuildTierDiffs(item.ExistingCell?.Tiers, drumPruned) : [];
        float drumBestSnap = drumPrunedBest;

        CommitEntryUpdateAndNotify(
            ctx, item.SlotIndex, workerId, item.EntryId, item.EntryName, item.CellKey,
            label, drumPrunedBest, drumRestarts, wasImproved, wasTierImproved,
            drumEntrySnap, drumVisualsSnap, ref drumBestSnap, ref entryCellsCountSnap,
            entryDone, finalizeIfDone: false, logSuffix: "", tierKinds: drumTierKinds,
            mKind: mKind, sourceKey: null, beforeBest: beforeBest,
            mSummary: mSummary, mReason: mReason, diffs: diffs);
    }
}
