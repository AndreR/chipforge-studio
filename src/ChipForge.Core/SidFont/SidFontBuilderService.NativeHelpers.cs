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
    private readonly record struct Sf2ProbeCacheKey(
        string Sf2Path,
        string ProgsKey,
        int Pitch,
        int GateMs,
        int TotalMs,
        uint SampleRate,
        bool IsPerc,
        int Velocity);

    private const int Sf2ProbeCacheMaxEntries = 2048;
    private static readonly ConcurrentDictionary<Sf2ProbeCacheKey, float[]> s_sf2ProbeCache = new();
    private static readonly ConcurrentDictionary<int, SidFontWorkerSubProgress> s_managedSubProgress = new();

    public static SidFontWorkerSubProgress? ReadWorkerSubProgress(int workerId)
    {
        if (s_managedSubProgress.TryGetValue(workerId, out var managed))
            return managed;
        ulong packed = NativeDsp.chipforge_get_worker_subprogress(workerId);
        return DecodeWorkerSubProgress(packed);
    }

    public static SidFontWorkerSubProgress? DecodeWorkerSubProgress(ulong packed)
    {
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
            11 => "SameChip",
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

    public readonly record struct SidFontWorkerDetail(
        int Step,
        int TotalSteps,
        float Temperature,
        float[] TopRestartLosses);

    public static unsafe SidFontWorkerDetail? ReadWorkerDetail(int workerId)
    {
        float* buf = stackalloc float[8];
        int cnt = NativeDsp.chipforge_get_worker_detail(workerId, out ulong packed, buf, 8);
        if (packed == 0 && cnt <= 0)
            return null;
        int step = (int)(packed & 0xFFFF);
        int totalSteps = (int)((packed >> 16) & 0xFFFF);
        float temp = ((packed >> 32) & 0xFFFF) / 1000f;
        var losses = cnt > 0 ? new float[cnt] : [];
        for (int i = 0; i < cnt; i++)
            losses[i] = buf[i];
        return new SidFontWorkerDetail(step, totalSteps, temp, losses);
    }

    private static (long SizeBytes, string Sha256First1MbPlusSize) ComputeSf2Fingerprint(string sf2Path)
    {
        var fi = new FileInfo(sf2Path);
        const int OneMb = 1024 * 1024;
        int toRead = (int)Math.Min(OneMb, fi.Length);
        byte[] head = new byte[toRead];
        using (var fs = fi.OpenRead())
        {
            int readTotal = 0;
            while (readTotal < toRead)
            {
                int n = fs.Read(head, readTotal, toRead - readTotal);
                if (n <= 0) break;
                readTotal += n;
            }
            if (readTotal < toRead)
                head = head[..readTotal];
        }

        Span<byte> lenLe = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(lenLe, fi.Length);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(head);
        sha.AppendData(lenLe);
        string hex = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        return (fi.Length, hex);
    }

    private static SidFontEntry CreateNewMelodicEntry(
        MelodicWorkItem item,
        List<SidFontCell> cells,
        Dictionary<string, SidFontCellAlias>? aliases,
        Dictionary<string, Dictionary<string, float>>? matrix,
        string updatedUtc)
    {
        bool isCombo = item.ComboLayers is { Count: >= 2 };
        return new SidFontEntry
        {
            Id = item.EntryId,
            Name = item.EntryName,
            Category = isCombo ? SidFontCategories.Combo : SidFontCategories.ForGmProgram(item.Program),
            GmProgram = isCombo ? null : item.Program,
            ComboLayers = isCombo
                ? item.ComboLayers!.Select(l => new SidFontComboLayer
                {
                    Bank = l.Bank,
                    Program = l.Program,
                    Gain = l.Gain,
                    Transpose = l.Transpose,
                }).ToList()
                : null,
            PreviewPattern = !isCombo && GmPrograms.BassRoleProgs.Contains(item.Program) ? "bass_octave" : "chord_arp",
            Cells = cells,
            Aliases = aliases,
            CrossEvalMatrix = matrix,
            UpdatedUtc = updatedUtc,
        };
    }

    private static unsafe float[] RenderSf2Probe(
        string sf2,
        int[] progs,
        int pitch,
        float gateSec,
        float totalSec,
        uint sampleRate,
        bool isPerc,
        int velocity = 96)
    {
        byte velClamped = (byte)Math.Clamp(velocity, 1, 127);
        string progsKey = progs.Length switch
        {
            0 => "",
            1 => progs[0].ToString(CultureInfo.InvariantCulture),
            _ => string.Join(',', progs),
        };
        var cacheKey = new Sf2ProbeCacheKey(
            sf2,
            progsKey,
            pitch,
            (int)MathF.Round(gateSec * 1000f),
            (int)MathF.Round(totalSec * 1000f),
            sampleRate,
            isPerc,
            velClamped);
        if (s_sf2ProbeCache.TryGetValue(cacheKey, out float[]? cached))
            return cached;

        int[] safeProgs = progs.Length > 0 ? progs : [0];
        nuint numProgs = (nuint)progs.Length;
        byte percFlag = isPerc ? (byte)1 : (byte)0;

        int estCap = Math.Max(256, (int)Math.Ceiling(Math.Max(totalSec, gateSec) * sampleRate) + 128);
        var buf = new float[estCap];
        float[] result;
        fixed (int* pProgs = safeProgs)
        {
            nuint written;
            fixed (float* pBuf = buf)
            {
                written = NativeDsp.chipforge_render_sf2_probe_vel(
                    sf2, pProgs, numProgs, pitch, gateSec, totalSec, sampleRate, percFlag, velClamped, pBuf, (nuint)buf.Length);
            }
            if (written > (nuint)buf.Length)
            {
                buf = new float[(int)written];
                fixed (float* pBuf2 = buf)
                {
                    written = NativeDsp.chipforge_render_sf2_probe_vel(
                        sf2, pProgs, numProgs, pitch, gateSec, totalSec, sampleRate, percFlag, velClamped, pBuf2, (nuint)buf.Length);
                }
            }
            int actual = Math.Clamp((int)written, 0, buf.Length);
            result = actual == buf.Length ? buf : buf[..actual];
        }

        if (s_sf2ProbeCache.Count < Sf2ProbeCacheMaxEntries)
            s_sf2ProbeCache.TryAdd(cacheKey, result);
        return result;
    }

    /// <summary>
    /// Renders an SF2 percussion probe whose total duration scales dynamically with the instrument's
    /// real acoustic decay tail in <c>[0.32s, 1.25s]</c> (strictly <c>&lt;= 1.28s</c> so GPU
    /// <c>RESID_DRUM_MAX_CHAT_FRAMES = 128</c> and CPU stay 1:1). Short kicks/snares stay fast at
    /// ~0.32–0.45 s while long cymbals/open hi-hats expand to &gt;= 0.80 s so <c>far_tail_curve</c>
    /// activates and prevents 24-second <c>SR=FF</c> release tails.
    /// </summary>
    internal static float[] RenderDynamicDrumProbe(
        string sf2,
        int note,
        uint sampleRate,
        float gateSec = 0.14f,
        int drumKit = 0)
    {
        const float MaxDrumSec = 1.25f;
        float[] full = RenderSf2Probe(sf2, [Math.Clamp(drumKit, 0, 127)], note, gateSec, MaxDrumSec, sampleRate, isPerc: true);
        if (full.Length == 0)
            return full;

        int targetLen = ComputeDynamicDrumProbeLength(full, sampleRate);
        return targetLen == full.Length ? full : full[..targetLen];
    }

    internal static int ComputeDynamicDrumProbeLength(ReadOnlySpan<float> full, uint sampleRate)
    {
        const float MinDrumSec = 0.32f;
        const float MaxDrumSec = 1.25f;
        if (full.Length == 0)
            return 0;

        float peak = 0f;
        for (int i = 0; i < full.Length; i++)
        {
            float a = MathF.Abs(full[i]);
            if (a > peak)
                peak = a;
        }
        if (peak <= 1e-6f)
            return Math.Min(full.Length, Math.Max(256, (int)MathF.Ceiling(MinDrumSec * sampleRate)));

        // Scan backwards in 20 ms blocks for the last audible block (>= max(1e-4, peak * 0.015) ≈ -36.5 dB).
        float thresh = MathF.Max(1e-4f, peak * 0.015f);
        int block = Math.Max(64, (int)(sampleRate * 0.02f));
        int lastAudibleSample = Math.Min(full.Length, (int)(MinDrumSec * sampleRate));
        for (int end = full.Length; end > lastAudibleSample; end -= block)
        {
            int start = Math.Max(0, end - block);
            double sumSq = 0.0;
            for (int i = start; i < end; i++)
            {
                double v = full[i];
                sumSq += v * v;
            }
            float rms = (float)Math.Sqrt(sumSq / Math.Max(1, end - start));
            if (rms >= thresh)
            {
                lastAudibleSample = end;
                break;
            }
        }

        float audibleSec = lastAudibleSample / (float)sampleRate;
        // Quantize to 50 ms steps (+80 ms release margin) for cache stability while staying <= 1.25 s.
        float targetSec = Math.Clamp(MathF.Ceiling((audibleSec + 0.08f) * 20f) / 20f, MinDrumSec, MaxDrumSec);
        int minClamp = Math.Min(256, full.Length);
        return Math.Clamp((int)MathF.Ceiling(targetSec * sampleRate), minClamp, full.Length);
    }

    private static unsafe float[] RenderSf2ComboProbe(
        string sf2,
        IReadOnlyList<SidFontComboLayer> layers,
        int pitch,
        float gateSec,
        float totalSec,
        uint sampleRate,
        int velocity = 96)
    {
        byte velClamped = (byte)Math.Clamp(velocity, 1, 127);
        string progsKey = "combo:" + string.Join('|', layers.Select(l =>
            $"{l.Bank}:{l.Program}:{l.Gain.ToString("G9", CultureInfo.InvariantCulture)}:{l.Transpose}"));
        var cacheKey = new Sf2ProbeCacheKey(
            sf2,
            progsKey,
            pitch,
            (int)MathF.Round(gateSec * 1000f),
            (int)MathF.Round(totalSec * 1000f),
            sampleRate,
            false,
            velClamped);
        if (s_sf2ProbeCache.TryGetValue(cacheKey, out float[]? cached))
            return cached;

        int layerCount = layers.Count;
        var nativeLayers = new NativeSf2MixLayer[layerCount];
        for (int i = 0; i < layerCount; i++)
        {
            var l = layers[i];
            nativeLayers[i] = new NativeSf2MixLayer
            {
                Bank = l.Bank,
                Prog = l.Program,
                Gain = l.Gain,
                Transpose = l.Transpose,
            };
        }

        float[] result;
        fixed (NativeSf2MixLayer* pLayers = nativeLayers)
        {
            nuint needed = NativeDsp.chipforge_render_sf2_combo_probe(
                sf2,
                layerCount > 0 ? pLayers : null,
                (nuint)layerCount,
                pitch,
                gateSec,
                totalSec,
                sampleRate,
                velClamped,
                null,
                0);
            if (needed == 0)
            {
                result = [];
            }
            else
            {
                var buf = new float[(int)needed];
                nuint written;
                fixed (float* pBuf = buf)
                {
                    written = NativeDsp.chipforge_render_sf2_combo_probe(
                        sf2,
                        layerCount > 0 ? pLayers : null,
                        (nuint)layerCount,
                        pitch,
                        gateSec,
                        totalSec,
                        sampleRate,
                        velClamped,
                        pBuf,
                        (nuint)buf.Length);
                }
                int actual = Math.Clamp((int)written, 0, buf.Length);
                result = actual == buf.Length ? buf : buf[..actual];
            }
        }

        if (s_sf2ProbeCache.Count < Sf2ProbeCacheMaxEntries)
            s_sf2ProbeCache.TryAdd(cacheKey, result);
        return result;
    }

    private static float[] RenderMelodicItemProbe(
        BuildRunContext ctx,
        MelodicWorkItem item,
        int[] progsArr,
        int pitch,
        float gateSec,
        float totalSec,
        byte midiVel) =>
        item.ComboLayers is { Count: >= 2 } comboLayers
            ? RenderSf2ComboProbe(ctx.Sf2Path, comboLayers, pitch, gateSec, totalSec, ctx.SampleRate, midiVel)
            : RenderSf2Probe(ctx.Sf2Path, progsArr, pitch, gateSec, totalSec, ctx.SampleRate, isPerc: false, midiVel);

    private static unsafe (NativeSidGenome BestGenome, float InitLoss, float BestLoss) OptimizeInstrumentEx(
        IReadOnlyList<float[]> refs,
        NativeNoteSample[] samples,
        NativeSidGenome seedGenome,
        NativeFilterSpec sectionFilter,
        uint iterations,
        ulong taskSeed,
        uint sampleRate,
        bool is6581,
        in NativeSearchOptions searchOptions,
        int multispeed = 1,
        int voicesMode = 1,
        float brightness = 0f)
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
                int rc = NativeDsp.chipforge_optimize_instrument_ex(
                    ppWavs, pLens, pSamples, (nuint)n,
                    in seedGenome, in sectionFilter, iterations, taskSeed,
                    voicesMode, sampleRate, is6581 ? (byte)1 : (byte)0, multispeed, brightness,
                    out NativeSidGenome bestGenome, out float initLoss, out float bestLoss, in searchOptions);
                if (rc != 0)
                    throw new InvalidOperationException($"chipforge_optimize_instrument_ex returned error code {rc}.");
                return (bestGenome, initLoss, bestLoss);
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

    private static unsafe (
        NativeSidGenome BestGenome,
        float InitLoss,
        float BestLoss,
        NativeSidGenome? Compact2Genome,
        float Compact2Loss,
        NativeSidGenome? Compact4Genome,
        float Compact4Loss) OptimizeInstrumentMultiSeedEx(
        IReadOnlyList<float[]> refs,
        NativeNoteSample[] samples,
        IReadOnlyList<NativeSidGenome> seedGenomes,
        NativeFilterSpec sectionFilter,
        uint iterations,
        ulong taskSeed,
        uint sampleRate,
        bool is6581,
        in NativeSearchOptions searchOptions,
        bool wantCompact,
        int multispeed = 1,
        int voicesMode = 1,
        float brightness = 0f)
    {
        if (seedGenomes.Count == 0)
            throw new ArgumentException("At least one seed genome is required.", nameof(seedGenomes));

        int n = refs.Count;
        int seedCount = Math.Min(seedGenomes.Count, 8);
        var seedArr = new NativeSidGenome[seedCount];
        for (int i = 0; i < seedCount; i++)
            seedArr[i] = seedGenomes[i];

        using var waveBatch = new NativeDsp.PinnedWaveBatch(refs);
        fixed (float** ppWavs = waveBatch.Ptrs)
        fixed (nuint* pLens = waveBatch.Lens)
        fixed (NativeNoteSample* pSamples = samples)
        fixed (NativeSidGenome* pSeeds = seedArr)
        {
            NativeFilterSpec filterCopy = sectionFilter;
            NativeSidGenome c2g = default;
            float c2l = float.PositiveInfinity;
            NativeSidGenome c4g = default;
            float c4l = float.PositiveInfinity;

            int rc = NativeDsp.chipforge_optimize_instrument_multi_seed_ex(
                ppWavs,
                pLens,
                pSamples,
                (nuint)n,
                pSeeds,
                (nuint)seedCount,
                &filterCopy,
                iterations,
                taskSeed,
                voicesMode,
                sampleRate,
                is6581 ? (byte)1 : (byte)0,
                multispeed,
                brightness,
                in searchOptions,
                out NativeSidGenome bestGenome,
                out float initLoss,
                out float bestLoss,
                wantCompact ? &c2g : null,
                wantCompact ? &c2l : null,
                wantCompact ? &c4g : null,
                wantCompact ? &c4l : null);
            if (rc != 0)
                throw new InvalidOperationException($"chipforge_optimize_instrument_multi_seed_ex returned error code {rc}.");

            return (
                bestGenome,
                initLoss,
                bestLoss,
                wantCompact ? c2g : null,
                wantCompact ? c2l : float.PositiveInfinity,
                wantCompact ? c4g : null,
                wantCompact ? c4l : float.PositiveInfinity);
        }
    }

    private static unsafe NativeInstrumentVariantsResult RefineInstrumentVariantsEx(
        IReadOnlyList<float[]> refs,
        NativeNoteSample[] samples,
        NativeSidGenome dryWinner,
        uint sampleRate,
        bool is6581,
        in NativeSearchOptions searchOptions,
        int multispeed = 1,
        float brightness = 0f)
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
                int rc = NativeDsp.chipforge_refine_instrument_variants_ex(
                    ppWavs, pLens, pSamples, (nuint)n,
                    in dryWinner, sampleRate, is6581 ? (byte)1 : (byte)0, multispeed, brightness,
                    in searchOptions, out NativeInstrumentVariantsResult res);
                if (rc != 0)
                    throw new InvalidOperationException($"chipforge_refine_instrument_variants_ex returned error code {rc}.");
                return res;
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

    private static unsafe (NativeSidGenome FiltGenome, NativeFilterSpec FiltSpec, float FiltLoss, bool HasFiltered) RefineFiltered1vEx(
        IReadOnlyList<float[]> refs,
        NativeNoteSample[] samples,
        NativeSidGenome baseG1,
        uint sampleRate,
        bool is6581,
        in NativeSearchOptions searchOptions,
        int multispeed = 1,
        float brightness = 0f)
    {
        using var waveBatch = new NativeDsp.PinnedWaveBatch(refs);
        fixed (float** ppWavs = waveBatch.Ptrs)
        fixed (nuint* pLens = waveBatch.Lens)
        fixed (NativeNoteSample* pSamples = samples)
        {
            int rc = NativeDsp.chipforge_refine_filtered_1v_ex(
                in baseG1, ppWavs, pLens, pSamples, (nuint)waveBatch.Count,
                sampleRate, is6581 ? (byte)1 : (byte)0, multispeed, brightness,
                in searchOptions, out NativeSidGenome filtG, out NativeFilterSpec filtSpec, out float filtLoss, out byte hasFiltered);
            if (rc != 0)
                throw new InvalidOperationException($"chipforge_refine_filtered_1v_ex returned error code {rc}.");
            return (filtG, filtSpec, filtLoss, hasFiltered != 0);
        }
    }

    private static unsafe NativeCrossSidVariantsResult RefineCrossSidVariantsEx(
        IReadOnlyList<float[]> refs,
        NativeNoteSample[] samples,
        NativeSidGenome baseG1,
        NativeFilterSpec baseF1,
        uint sampleRate,
        bool is6581,
        in NativeSearchOptions searchOptions,
        int multispeed = 1,
        float brightness = 0f,
        IReadOnlyList<(NativeSidGenome Genome, NativeFilterSpec Filter)>? extra1vSeeds = null,
        IReadOnlyList<NativeDsp.NativeDiscoverMultiHit>? extraMultiHits = null)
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

            int e1c = extra1vSeeds?.Count ?? 0;
            var e1g = e1c > 0 ? new NativeSidGenome[e1c] : [];
            var e1f = e1c > 0 ? new NativeFilterSpec[e1c] : [];
            for (int i = 0; i < e1c; i++)
            {
                e1g[i] = extra1vSeeds![i].Genome;
                e1f[i] = extra1vSeeds[i].Filter;
            }
            int emc = extraMultiHits?.Count ?? 0;
            var em = emc > 0 ? new NativeDsp.NativeDiscoverMultiHit[emc] : [];
            for (int i = 0; i < emc; i++)
                em[i] = extraMultiHits![i];

            fixed (float** ppWavs = ptrs)
            fixed (nuint* pLens = lens)
            fixed (NativeNoteSample* pSamples = samples)
            fixed (NativeSidGenome* pE1g = e1g)
            fixed (NativeFilterSpec* pE1f = e1f)
            fixed (NativeDsp.NativeDiscoverMultiHit* pEm = em)
            {
                int rc = NativeDsp.chipforge_refine_cross_sid_variants_with_buckets_ex(
                    in baseG1, in baseF1, ppWavs, pLens, pSamples, (nuint)n,
                    sampleRate, is6581 ? (byte)1 : (byte)0, multispeed, brightness,
                    in searchOptions,
                    e1c > 0 ? pE1g : null, e1c > 0 ? pE1f : null, (nuint)e1c,
                    emc > 0 ? pEm : null, (nuint)emc,
                    out NativeCrossSidVariantsResult res);
                if (rc != 0)
                    throw new InvalidOperationException($"chipforge_refine_cross_sid_variants_with_buckets_ex returned error code {rc}.");
                return res;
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

    private static float EvalGenomeLoss(
        IReadOnlyList<float[]> refs,
        NativeNoteSample[] samples,
        in NativeSidGenome genome,
        in NativeFilterSpec filter,
        uint sampleRate,
        bool is6581,
        int multispeed,
        int voicesMode = 1)
        => NativeDsp.EvalGenomeLoss(refs, samples, in genome, in filter, sampleRate, is6581, multispeed, voicesMode);

    internal static unsafe float[] RenderTierMonoForLoudness(
        SidFontTier tier,
        int midiPitch,
        float gateSec,
        float velocityDyn,
        int multispeed,
        uint sampleRate,
        bool is6581,
        bool aaDecimation,
        float? totalSecOverride = null)
    {
        if (tier.Layers.Count == 0)
            return [];

        if (tier.Layers.Count > 1)
        {
            return SidFontRenderer.RenderTierMono(
                tier, midiPitch, gateSec, velocityDyn, multispeed, sampleRate, aaDecimation, totalSecOverride, is6581Override: is6581);
        }

        var layer = tier.Layers[0];
        NativeSidGenome g = layer.ResolveGenome();
        NativeFilterSpec f = layer.ResolveFilter();
        float totalSec = totalSecOverride is > 0f ? totalSecOverride.Value : (gateSec + 0.25f);
        int totalSamples = SidFontRenderer.ComputeProbeSampleCount(totalSec, sampleRate);
        var buf = new float[totalSamples];
        fixed (float* pOut = buf)
        {
            nuint written = NativeDsp.chipforge_synth_genome_exact(
                in g, in f, midiPitch, gateSec, totalSec, velocityDyn,
                Math.Max(1, tier.Voices), sampleRate,
                is6581 ? (byte)1 : (byte)0, Math.Max(1, multispeed),
                aaDecimation ? (byte)1 : (byte)0,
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

    private static SidFontTableCost CombineTableCost(params SidFontTableCost[] costs) => new()
    {
        WtRows = costs.Sum(c => c.WtRows),
        PtRows = costs.Sum(c => c.PtRows),
        FtRows = costs.Sum(c => c.FtRows),
    };

    private static unsafe NativeSidGenome TruncateGenomeWt(NativeSidGenome g, byte maxRows)
    {
        if (g.WtLen > maxRows && maxRows >= 1)
        {
            int n = Math.Min((int)g.WtLen, 16);
            int lastWaveIdx = -1;
            for (int i = maxRows - 1; i < n; i++)
            {
                byte w = g.WtWave[i];
                if (w >= 0x10 && w < 0xF0)
                    lastWaveIdx = i;
            }
            if (lastWaveIdx >= maxRows)
            {
                g.WtWave[maxRows - 1] = g.WtWave[lastWaveIdx];
                g.WtNote[maxRows - 1] = g.WtNote[lastWaveIdx];
            }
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

    public static Dictionary<int, (int InstId, float Loss)> LoadBestStaticPerProgram(string csvPath, int expectedInstCount = 71)
    {
        if (!File.Exists(csvPath))
            throw new FileNotFoundException($"Coverage matrix CSV not found: '{csvPath}'", csvPath);

        using var sr = new StreamReader(csvPath);
        string? headerLine = sr.ReadLine();
        if (string.IsNullOrWhiteSpace(headerLine))
            throw new InvalidDataException($"Coverage matrix CSV is empty: '{csvPath}'");

        string[] headers = headerLine.Split(',');
        int progCol = -1;
        var instCols = new List<(int ColIdx, int InstId)>();
        for (int c = 0; c < headers.Length; c++)
        {
            string h = headers[c].Trim().Trim('"');
            if (string.Equals(h, "program", StringComparison.OrdinalIgnoreCase))
            {
                progCol = c;
            }
            else if (int.TryParse(h, NumberStyles.Integer, CultureInfo.InvariantCulture, out int instId)
                     && instId >= 1 && instId <= expectedInstCount)
            {
                instCols.Add((c, instId));
            }
        }

        if (progCol < 0 || instCols.Count == 0)
            throw new InvalidDataException($"Invalid coverage_matrix.csv header in '{csvPath}'");

        var result = new Dictionary<int, (int InstId, float Loss)>();
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            string[] cells = line.Split(',');
            if (progCol >= cells.Length || !int.TryParse(cells[progCol].Trim().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out int prog))
                continue;

            int bestId = -1;
            float bestLoss = float.PositiveInfinity;
            foreach (var (colIdx, instId) in instCols)
            {
                if (colIdx >= cells.Length)
                    continue;
                if (float.TryParse(cells[colIdx].Trim().Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out float v)
                    && float.IsFinite(v)
                    && v < bestLoss)
                {
                    bestLoss = v;
                    bestId = instId;
                }
            }

            if (bestId > 0)
                result[prog] = (bestId, bestLoss);
        }

        return result;
    }

    private static int ResolveTierVoicesMode(string? tierKind) => tierKind switch
    {
        SidFontTierKinds.SameChip2v => 2,
        SidFontTierKinds.SameChip3v => 3,
        _ => 1,
    };

    private static (int MidiVel, float VelDyn) ParseVelocityBandOrDefault(string? velBand)
    {
        if (string.IsNullOrWhiteSpace(velBand) || string.Equals(velBand.Trim(), "any", StringComparison.OrdinalIgnoreCase))
            return (96, 0.80f);
        try
        {
            return (VelocityBandToMidi(velBand), VelocityBandToDyn(velBand));
        }
        catch (ArgumentException)
        {
            return (96, 0.80f);
        }
    }

    private static unsafe float EvalMelodicTierLossEx(
        IReadOnlyList<float[]> refs,
        NativeNoteSample[] samples,
        SidFontTier tier,
        uint sampleRate,
        bool is6581,
        int multispeed,
        int voicesMode,
        byte enableAaDecimation = 1,
        byte enableOnsetAlign = 1)
    {
        if (tier.Layers.Count == 0 || refs.Count == 0 || refs.Count != samples.Length)
            return float.NaN;

        int n = refs.Count;
        int layerCount = Math.Clamp(tier.Layers.Count, 1, 3);
        var genomes = stackalloc NativeSidGenome[layerCount];
        var filters = stackalloc NativeFilterSpec[layerCount];
        var detunes = stackalloc float[layerCount];
        var layerVols = stackalloc byte[layerCount];

        for (int i = 0; i < layerCount; i++)
        {
            var layer = tier.Layers[i];
            genomes[i] = layer.ResolveGenome();
            filters[i] = layer.ResolveFilter();
            detunes[i] = layer.DetuneCents;
            layerVols[i] = Math.Clamp(layer.LayerVol, (byte)0, (byte)15);
        }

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
                return NativeDsp.chipforge_eval_cross_sid_loss_ex(
                    ppWavs, pLens, pSamples, (nuint)n,
                    genomes, filters, detunes, layerVols, (nuint)layerCount,
                    sampleRate, is6581 ? (byte)1 : (byte)0, multispeed,
                    voicesMode, brightness: 0f,
                    enableAaDecimation: enableAaDecimation,
                    enableOnsetAlign: enableOnsetAlign);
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

    private static unsafe float EvalDrumTierLossEx(
        float[] refWav,
        in NativeNoteSample sample,
        SidFontTier tier,
        uint sampleRate,
        bool is6581,
        int multispeed,
        byte enableAaDecimation = 1)
    {
        if (tier.Layers.Count == 0 || refWav.Length == 0)
            return float.NaN;

        int layerCount = Math.Clamp(tier.Layers.Count, 1, 3);
        var genomes = stackalloc NativeSidGenome[layerCount];
        var filters = stackalloc NativeFilterSpec[layerCount];
        var detunes = stackalloc float[layerCount];
        var layerVols = stackalloc byte[layerCount];

        for (int i = 0; i < layerCount; i++)
        {
            var layer = tier.Layers[i];
            genomes[i] = layer.ResolveGenome();
            filters[i] = layer.ResolveFilter();
            detunes[i] = layer.DetuneCents;
            layerVols[i] = Math.Clamp(layer.LayerVol, (byte)0, (byte)15);
        }

        fixed (float* pWav = refWav)
        {
            return NativeDsp.chipforge_eval_drum_loss_ex(
                pWav, (nuint)refWav.Length, in sample,
                genomes, filters, detunes, layerVols, (nuint)layerCount,
                sampleRate, is6581 ? (byte)1 : (byte)0, multispeed,
                enableAaDecimation: enableAaDecimation);
        }
    }
}
