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

    /// <summary>
    /// Detects a genuine secondary re-attack (&gt; 60 ms) in a drum probe WAV (e.g. Vibraslap, Tambourine, Guiro)
    /// by finding a valley-then-peak in 10 ms RMS frames between 60 ms and 240 ms.
    /// </summary>
    public static (int DelayMs, float Gain)? DetectSecondaryGhostAttack(ReadOnlySpan<float> wav, uint sampleRate)
    {
        if (wav.IsEmpty || sampleRate < 4000)
            return null;

        int hop = Math.Max(1, (int)Math.Round(0.010 * sampleRate)); // 10 ms frames
        int nFrames = wav.Length / hop;
        if (nFrames < 10)
            return null;

        var rms = new float[nFrames];
        for (int f = 0; f < nFrames; f++)
        {
            int start = f * hop;
            int end = Math.Min(wav.Length, start + hop);
            double sumSq = 0.0;
            for (int i = start; i < end; i++)
            {
                double v = wav[i];
                sumSq += v * v;
            }
            rms[f] = (float)Math.Sqrt(sumSq / Math.Max(1, end - start));
        }

        int earlyEnd = Math.Min(nFrames, 5); // 0..50 ms
        int peakIdx = 0;
        float earlyPeak = 0f;
        for (int f = 0; f < earlyEnd; f++)
        {
            if (rms[f] > earlyPeak)
            {
                earlyPeak = rms[f];
                peakIdx = f;
            }
        }
        if (earlyPeak <= 1e-5f)
            return null;

        int searchStart = Math.Max(peakIdx + 2, 6); // >= 60 ms
        int searchEnd = Math.Min(nFrames - 1, 24); // <= 240 ms
        if (searchStart >= searchEnd)
            return null;

        float bestRatio = 0f;
        int bestFrame = -1;
        float preDipMin = rms[peakIdx];
        for (int f = peakIdx + 1; f < searchStart; f++)
            preDipMin = Math.Min(preDipMin, rms[f]);

        for (int f = searchStart; f < searchEnd; f++)
        {
            preDipMin = Math.Min(preDipMin, rms[f - 1]);
            float cur = rms[f];
            if (cur >= rms[f - 1] && cur >= rms[f + 1]
                && cur >= 0.25f * earlyPeak
                && cur >= 1.35f * Math.Max(preDipMin, 1e-6f))
            {
                float ratio = cur / earlyPeak;
                if (ratio > bestRatio)
                {
                    bestRatio = ratio;
                    bestFrame = f;
                }
            }
        }

        if (bestFrame < 0)
            return null;

        int delayMs = bestFrame * 10;
        float gain = Math.Clamp(bestRatio, 0.25f, 0.85f);
        return (delayMs, gain);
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

                    string label = $"PERC{item.Note:D2}";
                    try
                    {
                    int prevRestarts = item.ExistingCell?.TotalRestarts ?? 0;
                    int drumPasses = ComputeDrumPassBudget(ctx.Options.Restarts, ctx.MaxRestarts, prevRestarts);
                    if (drumPasses <= 0)
                    {
                        lock (ctx.Sync)
                        {
                            Interlocked.Increment(ref ctx.Skipped);
                            _ = ctx.PendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1));
                        }
                        ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.Skipped);
                        ctx.Tracker.MarkSkipped(1);
                        ctx.EmitProgress(ctx.Tracker.GetSnapshot());
                        float? skipLoss = item.ExistingCell is { Tiers.Count: > 0 } ec ? ec.Tiers.Min(t => t.Loss) : null;
                        OnCellCompleted?.Invoke(
                            item.SlotIndex, workerId, item.EntryId, item.CellKey,
                            SidFontClusterState.Skipped, skipLoss, null, false, prevRestarts);
                        return;
                    }

                    NativeDsp.chipforge_set_worker_slot(workerId);
                    OnCellStarted?.Invoke(item.SlotIndex, workerId, item.EntryId, item.CellKey);
                    ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.Sf2Probe);

                    float[] wav = RenderSf2Probe(ctx.Sf2Path, [0], item.Note, 0.14f, 0.32f, ctx.SampleRate, isPerc: true);
                    SidFontVisualRecord? existingDrumVis = null;
                    if (item.ExistingCell?.VisualId is int existingDrumVisId)
                    {
                        lock (ctx.Sync)
                        {
                            if (existingDrumVisId >= 0 && existingDrumVisId < ctx.Visuals.Count)
                                existingDrumVis = ctx.Visuals[existingDrumVisId];
                        }
                    }
                    SidFontVisualRecord? visualRec = ctx.Options.IncludeVisuals && existingDrumVis is null
                        ? SidFontVisuals.ComputeVisualRecord(wav, (int)ctx.SampleRate)
                        : null;

                    NativeSidGenome defaultDrumSeed = CreateDrumSeedGenome();
                    var drumTopSeeds = new List<(float Loss, NativeSidGenome Genome, NativeFilterSpec Filter)>(4);
                    if (ctx.BucketStore is { } drumBucketStore)
                    {
                        string dBucketKey = $"{item.EntryId}|{item.CellKey}";
                        int dMax = ctx.Options.BucketDrainOnly ? 16 : 6;
                        var dSeeds = drumBucketStore.GetUnconsumedSeeds(dBucketKey, maxCount: dMax);
                        float bestSeedLoss = float.PositiveInfinity;
                        var dSample1v = new NativeNoteSample { MidiPitch = item.Note, GateSec = 0.14f, VelocityDyn = 1.0f };
                        foreach (var (dG, dF, dHash, _, _) in dSeeds)
                        {
                            var dLayer = SidFontLayer.FromNative(in dG, in dF, ctx.ModelNorm);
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
                            if (float.IsFinite(dLoss))
                            {
                                drumTopSeeds.Add((dLoss, dG, dF));
                                if (dLoss < bestSeedLoss)
                                {
                                    bestSeedLoss = dLoss;
                                    defaultDrumSeed = dG;
                                }
                            }
                            drumBucketStore.MarkConsumed(dBucketKey, dHash, compactConsumed: true);
                        }
                        if (drumTopSeeds.Count > 1)
                            drumTopSeeds.Sort((a, b) => a.Loss.CompareTo(b.Loss));
                    }

                    uint drumIters = (uint)Math.Max(120, ctx.Iters / 2 + Math.Max(0, drumPasses - 1) * 40);
                    byte chip6581Flag = ctx.Is6581 ? (byte)1 : (byte)0;

                    SidFontTier? bestDryTier = null;
                    SidFontTier? bestFiltTier = null;
                    SidFontTier? bestSameChip2vTier = null;
                    SidFontTier? bestCross2vTier = null;
                    SidFontTier? bestCross3vTier = null;
                    float currentBestDrumLoss = float.PositiveInfinity;

                    if (ctx.Ct.IsCancellationRequested)
                        return;
                    try { _pauseGate.Wait(ctx.Ct); } catch (OperationCanceledException) { return; }
                    if (ctx.Ct.IsCancellationRequested)
                        return;

                    OnWorkerPassChanged?.Invoke(workerId, 1, 1, null);
                    ulong passSeed = SidFontSeedHelper.ComputeSeedForRestartPass(item.BaseSeed, prevRestarts);
                    ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.DrumOptimize, null);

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
                    NativeDrum3SidResult drum3Res = default;
                    drum3Res.Loss3sid = float.PositiveInfinity;

                    string dMultiKey = $"{item.EntryId}|{item.CellKey}";
                    List<NativeDsp.NativeDiscoverMultiHit>? dMultiSeeds = (ctx.Options.CrossSid && ctx.BucketStore is { } drumMultiStorePre)
                        ? drumMultiStorePre.GetTopMultiSeeds(dMultiKey, max2v: 4, max3v: 2)
                        : null;
                    byte enableDrumCross2v3v = (ctx.Options.CrossSid && !(ctx.Options.BucketDrainOnly && dMultiSeeds is { Count: > 0 }))
                        ? (byte)1
                        : (byte)0;

                    int executedPasses = 1;
                    unsafe
                    {
                        fixed (float* pWav = wav)
                        {
                            int dPolishCount = (ctx.Options.BucketDrainOnly && drumTopSeeds.Count > 1)
                                ? Math.Min(Math.Max(1, drumPasses), drumTopSeeds.Count)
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
                                NativeDrum3SidResult candDrum3 = default;
                                candDrum3.Loss3sid = float.PositiveInfinity;

                                int rcAll = NativeDsp.chipforge_optimize_drum_all_tiers_ex(
                                    pWav,
                                    (nuint)wav.Length,
                                    0.14f,
                                    item.Note,
                                    ctx.SampleRate,
                                    chip6581Flag,
                                    ctx.Multispeed,
                                    drumIters,
                                    passSeed ^ (ulong)di,
                                    enableDrumCross2v3v,
                                    ctx.Options.SameChipMultiVoice ? (byte)1 : (byte)0,
                                    enableDrumCross2v3v,
                                    &seedCopy,
                                    &candDryG,
                                    &candDryL,
                                    &candDrum2,
                                    &candSc2,
                                    &candDrum3);
                                if (rcAll != 0)
                                    throw new InvalidOperationException($"chipforge_optimize_drum_all_tiers_ex failed for note {item.Note} with code {rcAll}.");

                                if (float.IsFinite(candDryL) && candDryL < dryL)
                                {
                                    dryG = candDryG;
                                    dryL = candDryL;
                                }
                                if (float.IsFinite(candDrum2.Loss1v) && candDrum2.Loss1v < best1vLoss)
                                {
                                    best1vG = candDrum2.G1;
                                    best1vF = candDrum2.F1;
                                    best1vLoss = candDrum2.Loss1v;
                                }
                                if (candDrum2.Has2sid != 0 && float.IsFinite(candDrum2.Loss2sid) && candDrum2.Loss2sid < drum2Res.Loss2sid)
                                {
                                    drum2Res = candDrum2;
                                }
                                if (candSc2.Has2sid != 0 && float.IsFinite(candSc2.Loss2sid) && candSc2.Loss2sid < sc2Res.Loss2sid)
                                    sc2Res = candSc2;
                                if (candDrum3.Has3sid != 0 && float.IsFinite(candDrum3.Loss3sid) && candDrum3.Loss3sid < drum3Res.Loss3sid)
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
                        currentBestDrumLoss = Math.Min(currentBestDrumLoss, dryL);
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
                        currentBestDrumLoss = Math.Min(currentBestDrumLoss, best1vLoss);
                    }

                    if (ctx.Options.CrossSid && drum2Res.Has2sid != 0 && float.IsFinite(drum2Res.Loss2sid) && drum2Res.Loss2sid > 0f)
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
                        currentBestDrumLoss = Math.Min(currentBestDrumLoss, drum2Res.Loss2sid);
                    }

                    if (ctx.Options.SameChipMultiVoice && sc2Res.Has2sid != 0 && float.IsFinite(sc2Res.Loss2sid) && sc2Res.Loss2sid > 0f)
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
                        currentBestDrumLoss = Math.Min(currentBestDrumLoss, sc2Res.Loss2sid);
                    }

                    if (ctx.Options.CrossSid && drum3Res.Has3sid != 0 && float.IsFinite(drum3Res.Loss3sid) && drum3Res.Loss3sid > 0f)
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

                    if (ctx.Options.CrossSid && ctx.BucketStore is { } drumMultiStore && dMultiSeeds is { Count: > 0 })
                    {
                        var dSample = new NativeNoteSample { MidiPitch = item.Note, GateSec = 0.14f, VelocityDyn = 1.0f };
                        foreach (var mh in dMultiSeeds)
                        {
                            if (mh.Voices == 2)
                            {
                                var ml0 = SidFontLayer.FromNative(in mh.G1, in mh.F1, ctx.ModelNorm, 0f, 15);
                                var ml1 = SidFontLayer.FromNative(in mh.G2, in mh.F2, ctx.ModelNorm, 0f, Math.Clamp(mh.Vol2, (byte)1, (byte)15));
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
                                if (float.IsFinite(mLoss) && mLoss < (bestCross2vTier?.Loss ?? float.PositiveInfinity))
                                {
                                    bestCross2vTier = cand2 with { Loss = mLoss };
                                    currentBestDrumLoss = Math.Min(currentBestDrumLoss, mLoss);
                                }
                            }
                            else if (mh.Voices == 3)
                            {
                                var ml0 = SidFontLayer.FromNative(in mh.G1, in mh.F1, ctx.ModelNorm, 0f, 15);
                                var ml1 = SidFontLayer.FromNative(in mh.G2, in mh.F2, ctx.ModelNorm, 0f, Math.Clamp(mh.Vol2, (byte)1, (byte)15));
                                var ml2 = SidFontLayer.FromNative(in mh.G3, in mh.F3, ctx.ModelNorm, 0f, Math.Clamp(mh.Vol3, (byte)1, (byte)15));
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
                                if (float.IsFinite(mLoss) && mLoss < (bestCross3vTier?.Loss ?? float.PositiveInfinity))
                                {
                                    bestCross3vTier = cand3 with { Loss = mLoss };
                                    currentBestDrumLoss = Math.Min(currentBestDrumLoss, mLoss);
                                }
                            }
                            drumMultiStore.MarkMultiConsumed(dMultiKey, mh.ComboHash, compactConsumed: true);
                        }
                    }

                    // Preserve any filtered 1V bucket seed that beats the native 1V filtered result
                    var dSampleFilt = new NativeNoteSample { MidiPitch = item.Note, GateSec = 0.14f, VelocityDyn = 1.0f };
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
                        if (float.IsFinite(fLoss) && fLoss < (bestFiltTier?.Loss ?? float.PositiveInfinity))
                        {
                            bestFiltTier = candFilt with { Loss = fLoss };
                            currentBestDrumLoss = Math.Min(currentBestDrumLoss, fLoss);
                        }
                        break;
                    }

                    var drumCandidates = new List<SidFontTier>(6);
                    if (bestDryTier is not null)
                        drumCandidates.Add(bestDryTier);
                    if (bestFiltTier is not null)
                        drumCandidates.Add(bestFiltTier);
                    if (bestSameChip2vTier is not null)
                        drumCandidates.Add(bestSameChip2vTier);
                    if (bestCross2vTier is not null)
                        drumCandidates.Add(bestCross2vTier);
                    if (bestCross3vTier is not null)
                        drumCandidates.Add(bestCross3vTier);
                    var ghostHint = DetectSecondaryGhostAttack(wav, ctx.SampleRate);
                    for (int ci = 0; ci < drumCandidates.Count; ci++)
                    {
                        var cand = drumCandidates[ci];
                        if (cand.Kind is SidFontTierKinds.Minimal or SidFontTierKinds.Compact
                            or SidFontTierKinds.Dry1v or SidFontTierKinds.Filtered1v
                            or SidFontTierKinds.CrossSid2v or SidFontTierKinds.CrossSid3v
                            && cand.Layers.Any(l => l.HasModBits()))
                        {
                            cand = cand with { Layers = [.. cand.Layers.Select(l => l.WithoutModBits())] };
                        }
                        if (cand.Origin is null)
                        {
                            cand = cand with
                            {
                                Origin = SidFontTierOrigins.Native,
                                SourceMultispeed = ctx.Multispeed,
                            };
                        }
                        if (ghostHint is { } gh && !cand.GhostDelayMs.HasValue)
                        {
                            cand = cand with
                            {
                                GhostDelayMs = gh.DelayMs,
                                GhostGain = gh.Gain,
                            };
                        }
                        drumCandidates[ci] = cand;
                    }
                    bool drumAaDecimation = ctx.Preset.Options.EnableAaDecimation != 0;
                    if ((ctx.Improve || ctx.Options.BucketDrainOnly) && item.ExistingCell is not null)
                        drumCandidates.AddRange(item.ExistingCell.Tiers);

                    SidFontVisualRecord? drumRefVis = visualRec ?? existingDrumVis;
                    List<SidFontTier> drumPruned = SidFontArchive.ParetoPruneTiers(drumCandidates)
                        .Select(t =>
                        {
                            if (t.LoudnessDb.HasValue && t.SpecDeltaDb.HasValue && t.SpecCorr2D.HasValue)
                                return t;
                            float[] tWav = RenderTierMonoForLoudness(
                                t, item.Note, 0.14f, 1.0f,
                                ctx.Multispeed, ctx.SampleRate, ctx.Is6581, drumAaDecimation);
                            drumRefVis ??= SidFontVisuals.ComputeVisualRecord(wav, (int)ctx.SampleRate);
                            var sidVis = SidFontVisuals.ComputeVisualRecord(tWav, (int)ctx.SampleRate);
                            var metrics = SidFontVisuals.ComputeSpectrogramMetrics(drumRefVis, sidVis);
                            return t with
                            {
                                LoudnessDb = t.LoudnessDb ?? SidFontVisuals.ComputeGainDb(wav, tWav),
                                SpecDeltaDb = t.SpecDeltaDb ?? (float)Math.Round(metrics.SpecDeltaDb, 2, MidpointRounding.AwayFromZero),
                                SpecCorr2D = t.SpecCorr2D ?? (float)Math.Round(metrics.SpecCorr2D, 4, MidpointRounding.AwayFromZero),
                            };
                        })
                        .ToList();

                    if (drumPruned.Count == 0)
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
                            "Kein gültiger Drum-Kandidat (Bestand behalten)", [], workerId));
                        return;
                    }

                    SidFontTier drumBestTier = drumPruned.OrderBy(t => t.Loss).First();
                    float drumPrunedBest = drumBestTier.Loss;
                    int drumRestarts = prevRestarts + executedPasses;
                    float drumLoudnessDb = drumBestTier.LoudnessDb ?? 0f;

                    bool wasImproved = false;
                    bool wasTierImproved = false;
                    if (ctx.Improve && item.ExistingCell is not null)
                    {
                        wasImproved = drumPrunedBest < item.ExistingCell.Tiers.Min(t => t.Loss) - 1e-4f;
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

                        var entry = new SidFontEntry
                        {
                            Id = item.EntryId,
                            Name = item.EntryName,
                            Category = SidFontCategories.Drums,
                            GmPercNote = item.Note,
                            PreviewPattern = "drum_beat",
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
                    OnEntryUpdated?.Invoke(ctx.OutPath, drumEntrySnap, drumVisualsSnap);

                    var snap = ctx.Tracker.MarkCompleted(workerId, label, drumPrunedBest);
                    ctx.EmitProgress(snap);
                    string drumTierKinds = string.Join(",", drumPruned.Select(t => t.Kind));
                    OnLog?.Invoke(FormatCompletedLine(snap, $"{label} ({item.EntryName})", drumPrunedBest, drumTierKinds));

                    SidFontClusterState doneState = wasImproved
                    ? SidFontClusterState.Improved
                    : (wasTierImproved ? SidFontClusterState.TierImproved : SidFontClusterState.Done);
                    OnCellCompleted?.Invoke(
                        item.SlotIndex, workerId, item.EntryId, item.CellKey,
                        doneState, drumPrunedBest, null, wasImproved, drumRestarts);
                    if (OnMutation is not null)
                    {
                        float? beforeBest = item.ExistingCell is { Tiers.Count: > 0 }
                            ? item.ExistingCell.Tiers.Min(t => t.Loss)
                            : null;
                        SidFontMutationKind mKind = wasImproved
                            ? SidFontMutationKind.CellImproved
                            : (wasTierImproved ? SidFontMutationKind.TierImproved : SidFontMutationKind.NoImprovement);
                        var diffs = BuildTierDiffs(item.ExistingCell?.Tiers, drumPruned);
                        string mSummary = mKind switch
                        {
                            SidFontMutationKind.CellImproved => beforeBest.HasValue
                                ? $"Drum Best-Loss {beforeBest.Value:F3} -> {drumPrunedBest:F3}"
                                : $"Drum neu ({drumPrunedBest:F3})",
                            SidFontMutationKind.TierImproved => $"Drum Tier-Gewinn ({drumPrunedBest:F3})",
                            _ => $"Drum unverändert ({drumPrunedBest:F3})",
                        };
                        OnMutation.Invoke(new SidFontMutationEvent(
                            DateTime.UtcNow, item.EntryId, item.EntryName, item.CellKey,
                            mKind, null, beforeBest, drumPrunedBest, mSummary, diffs, workerId));
                    }
                    if (entryDone)
                        OnInstrumentCompleted?.Invoke(item.EntryId, item.EntryName, drumPrunedBest, entryCellsCountSnap, ctx.OutPath);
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
    }
}
