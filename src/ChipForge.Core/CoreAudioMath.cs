using System.Numerics;

namespace ChipForge.Core;

/// <summary>
/// Shared audio DSP math primitives for Core (Hann windowing, in-place Radix-2 FFT,
/// RMS energy, and 12-band log-spaced spectral profiling).
/// </summary>
public static class CoreAudioMath
{
    /// <summary>
    /// Computes the symmetric Hann window coefficient at sample <paramref name="index"/>
    /// of a window of length <paramref name="count"/>.
    /// </summary>
    public static double HannWindow(int index, int count) =>
        0.5 * (1.0 - Math.Cos(2.0 * Math.PI * index / Math.Max(1, count - 1)));

    /// <summary>
    /// Computes the RMS level of <paramref name="samples"/>, skipping non-finite values.
    /// </summary>
    public static double ComputeRms(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
            return 0.0;

        double sum = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            float x = samples[i];
            if (!float.IsFinite(x))
                continue;
            sum += (double)x * x;
        }
        return Math.Sqrt(sum / samples.Length);
    }

    /// <summary>
    /// Performs an in-place Cooley-Tukey decimation-in-time Radix-2 FFT on
    /// power-of-two real/imaginary buffers of equal length.
    /// </summary>
    public static void Radix2Fft(Span<double> re, Span<double> im)
    {
        int n = re.Length;
        if (n != im.Length)
            throw new ArgumentException("Real and imaginary buffers must have the same length.");
        if (n <= 1)
            return;
        if (!BitOperations.IsPow2(n))
            throw new ArgumentException($"FFT length must be a power of two (got {n}).", nameof(re));

        int j = 0;
        for (int i = 1; i < n; i++)
        {
            int bit = n >> 1;
            while ((j & bit) != 0)
            {
                j ^= bit;
                bit >>= 1;
            }
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            double wlenRe = Math.Cos(ang);
            double wlenIm = Math.Sin(ang);
            int half = len >> 1;
            for (int i = 0; i < n; i += len)
            {
                double wRe = 1.0;
                double wIm = 0.0;
                for (int k = 0; k < half; k++)
                {
                    int u = i + k;
                    int v = u + half;
                    double tRe = re[v] * wRe - im[v] * wIm;
                    double tIm = re[v] * wIm + im[v] * wRe;
                    re[v] = re[u] - tRe;
                    im[v] = im[u] - tIm;
                    re[u] += tRe;
                    im[u] += tIm;
                    double nextRe = wRe * wlenRe - wIm * wlenIm;
                    wIm = wRe * wlenIm + wIm * wlenRe;
                    wRe = nextRe;
                }
            }
        }
    }

    /// <summary>
    /// Computes 12 log-spaced spectral energy bands (60 Hz .. min(10 kHz, 0.45*sr))
    /// from an RMS-normalized, Hann-windowed 1024-point FFT.
    /// </summary>
    public static double[] ComputeLogBandSpectrum(ReadOnlySpan<float> window, double normRms, uint sampleRate)
    {
        const int n = 1024;
        var re = new double[n];
        var im = new double[n];
        int count = Math.Min(n, window.Length);
        double invRms = 1.0 / Math.Max(1e-6, normRms);
        for (int i = 0; i < count; i++)
        {
            float s = float.IsFinite(window[i]) ? window[i] : 0.0f;
            re[i] = s * invRms * HannWindow(i, count);
        }

        Radix2Fft(re, im);

        const int numBands = 12;
        var bands = new double[numBands];
        double fMin = 60.0;
        double fMax = Math.Min(10000.0, sampleRate * 0.45);
        double ratio = fMax / fMin;

        for (int b = 0; b < numBands; b++)
        {
            double loHz = fMin * Math.Pow(ratio, b / (double)numBands);
            double hiHz = fMin * Math.Pow(ratio, (b + 1) / (double)numBands);
            int k0 = Math.Clamp((int)Math.Floor(loHz * n / sampleRate), 1, n / 2 - 1);
            int k1 = Math.Clamp((int)Math.Ceiling(hiHz * n / sampleRate), k0, n / 2 - 1);
            double energy = 0.0;
            for (int k = k0; k <= k1; k++)
                energy += re[k] * re[k] + im[k] * im[k];
            double mean = energy / Math.Max(1, k1 - k0 + 1);
            bands[b] = Math.Log10(Math.Max(1e-7, mean)) * 0.1;
        }

        return bands;
    }
}
