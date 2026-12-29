using System.Runtime.InteropServices;
using ChipForge.Core;

namespace ChipForge.Tools.Common;

/// <summary>
/// Psychoacoustic patch loss evaluation via <see cref="NativeDsp.chipforge_eval_loss_ex"/>.
/// </summary>
public static class Loss
{
    public static unsafe float Eval(
        IReadOnlyList<float[]> refs,
        NativeNoteSample[] samples,
        NativeSidGenome g,
        NativeFilterSpec f,
        uint sr,
        bool is6581,
        int multispeed = 1,
        int voices = 1,
        float brightness = 0f)
    {
        if (refs.Count != samples.Length || refs.Count == 0)
            throw new ArgumentException("refs and samples must be non-empty and equal length.");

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
                return NativeDsp.chipforge_eval_loss_ex(
                    ppWavs,
                    pLens,
                    pSamples,
                    (nuint)n,
                    in g,
                    in f,
                    sr,
                    is6581 ? (byte)1 : (byte)0,
                    multispeed,
                    voices,
                    brightness,
                    0,
                    0);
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
}
