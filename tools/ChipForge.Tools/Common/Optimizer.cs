using ChipForge.Core;

namespace ChipForge.Tools.Common;

/// <summary>
/// Pinned-array wrapper around <see cref="NativeDsp"/> optimization entry points.
/// </summary>
public static class Optimizer
{
    public static unsafe (NativeSidGenome BestGenome, float InitLoss, float BestLoss) OptimizeInstrument(
        IReadOnlyList<float[]> refs,
        NativeNoteSample[] samples,
        NativeSidGenome seedGenome,
        NativeFilterSpec sectionFilter,
        uint iterations,
        ulong taskSeed,
        uint sampleRate,
        bool is6581,
        int multispeed = 1,
        int voicesMode = 1,
        float brightness = 0f)
    {
        if (refs.Count != samples.Length || refs.Count == 0)
            throw new ArgumentException("refs and samples must be non-empty and equal length.");

        using var waveBatch = new NativeDsp.PinnedWaveBatch(refs);
        fixed (float** ppWavs = waveBatch.Ptrs)
        fixed (nuint* pLens = waveBatch.Lens)
        fixed (NativeNoteSample* pSamples = samples)
        {
            int rc = NativeDsp.chipforge_optimize_instrument(
                ppWavs,
                pLens,
                pSamples,
                (nuint)waveBatch.Count,
                in seedGenome,
                in sectionFilter,
                iterations,
                taskSeed,
                voicesMode,
                sampleRate,
                is6581 ? (byte)1 : (byte)0,
                multispeed,
                brightness,
                out NativeSidGenome bestGenome,
                out float initLoss,
                out float bestLoss);
            if (rc != 0)
                throw new InvalidOperationException($"chipforge_optimize_instrument returned error code {rc}.");
            if (!float.IsFinite(initLoss) || !float.IsFinite(bestLoss))
                throw new InvalidOperationException($"Non-finite optimizer loss: init={initLoss}, best={bestLoss}");
            if (bestLoss > initLoss + 1e-6f)
                throw new InvalidOperationException($"Optimizer invariant violated: best_loss ({bestLoss}) > init_loss ({initLoss}).");

            return (bestGenome, initLoss, bestLoss);
        }
    }

    public static unsafe (NativeSidGenome BestGenome, float InitLoss, float BestLoss) OptimizeInstrumentEx(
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
        if (refs.Count != samples.Length || refs.Count == 0)
            throw new ArgumentException("refs and samples must be non-empty and equal length.");

        using var waveBatch = new NativeDsp.PinnedWaveBatch(refs);
        fixed (float** ppWavs = waveBatch.Ptrs)
        fixed (nuint* pLens = waveBatch.Lens)
        fixed (NativeNoteSample* pSamples = samples)
        {
            int rc = NativeDsp.chipforge_optimize_instrument_ex(
                ppWavs,
                pLens,
                pSamples,
                (nuint)waveBatch.Count,
                in seedGenome,
                in sectionFilter,
                iterations,
                taskSeed,
                voicesMode,
                sampleRate,
                is6581 ? (byte)1 : (byte)0,
                multispeed,
                brightness,
                out NativeSidGenome bestGenome,
                out float initLoss,
                out float bestLoss,
                in searchOptions);
            if (rc != 0)
                throw new InvalidOperationException($"chipforge_optimize_instrument_ex returned error code {rc}.");
            if (!float.IsFinite(initLoss) || !float.IsFinite(bestLoss))
                throw new InvalidOperationException($"Non-finite optimizer loss: init={initLoss}, best={bestLoss}");
            if (bestLoss > initLoss + 1e-6f)
                throw new InvalidOperationException($"Optimizer invariant violated: best_loss ({bestLoss}) > init_loss ({initLoss}).");

            return (bestGenome, initLoss, bestLoss);
        }
    }

    public static unsafe NativeInstrumentVariantsResult RefineInstrumentVariantsEx(
        IReadOnlyList<float[]> refs,
        NativeNoteSample[] samples,
        NativeSidGenome dryWinner,
        uint sampleRate,
        bool is6581,
        in NativeSearchOptions searchOptions,
        int multispeed = 1,
        float brightness = 0f)
    {
        if (refs.Count != samples.Length || refs.Count == 0)
            throw new ArgumentException("refs and samples must be non-empty and equal length.");

        using var waveBatch = new NativeDsp.PinnedWaveBatch(refs);
        fixed (float** ppWavs = waveBatch.Ptrs)
        fixed (nuint* pLens = waveBatch.Lens)
        fixed (NativeNoteSample* pSamples = samples)
        {
            int rc = NativeDsp.chipforge_refine_instrument_variants_ex(
                ppWavs,
                pLens,
                pSamples,
                (nuint)waveBatch.Count,
                in dryWinner,
                sampleRate,
                is6581 ? (byte)1 : (byte)0,
                multispeed,
                brightness,
                in searchOptions,
                out NativeInstrumentVariantsResult res);
            if (rc != 0)
                throw new InvalidOperationException($"chipforge_refine_instrument_variants_ex returned error code {rc}.");
            return res;
        }
    }

    public static unsafe NativeCrossSidVariantsResult RefineCrossSidVariantsEx(
        IReadOnlyList<float[]> refs,
        NativeNoteSample[] samples,
        NativeSidGenome baseG1,
        NativeFilterSpec baseF1,
        uint sampleRate,
        bool is6581,
        in NativeSearchOptions searchOptions,
        int multispeed = 1,
        float brightness = 0f)
    {
        if (refs.Count != samples.Length || refs.Count == 0)
            throw new ArgumentException("refs and samples must be non-empty and equal length.");

        using var waveBatch = new NativeDsp.PinnedWaveBatch(refs);
        fixed (float** ppWavs = waveBatch.Ptrs)
        fixed (nuint* pLens = waveBatch.Lens)
        fixed (NativeNoteSample* pSamples = samples)
        {
            int rc = NativeDsp.chipforge_refine_cross_sid_variants_with_buckets_ex(
                in baseG1,
                in baseF1,
                ppWavs,
                pLens,
                pSamples,
                (nuint)waveBatch.Count,
                sampleRate,
                is6581 ? (byte)1 : (byte)0,
                multispeed,
                brightness,
                in searchOptions,
                null,
                null,
                0,
                null,
                0,
                out NativeCrossSidVariantsResult res);
            if (rc != 0)
                throw new InvalidOperationException($"chipforge_refine_cross_sid_variants_with_buckets_ex returned error code {rc}.");
            return res;
        }
    }
}
