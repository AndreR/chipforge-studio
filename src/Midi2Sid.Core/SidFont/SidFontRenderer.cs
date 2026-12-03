using System;

namespace Midi2Sid.Core.SidFont;

/// <summary>
/// Safe managed wrappers around <see cref="NativeDsp.midi2sid_render_cross_sid_note"/> and
/// <see cref="NativeDsp.midi2sid_render_cross_sid_note_stereo"/> for <see cref="SidFontTier"/> auditioning
/// and live <see cref="SidFontVisualRecord"/> extraction.
/// </summary>
public static class SidFontRenderer
{
    public const uint DefaultSampleRate = 48000;

    public static unsafe (float[] MonoPcm, SidFontVisualRecord Visual) RenderTierMonoAndVisual(
        SidFontTier tier,
        int midiPitch,
        float gateSec,
        float velocityDyn,
        int multispeed,
        uint sampleRate = DefaultSampleRate,
        bool aaDecimation = true)
    {
        if (tier.Layers.Count == 0 || !NativeDsp.IsAvailable())
            return ([], new SidFontVisualRecord());

        int layerCount = Math.Min(3, tier.Layers.Count);
        var genomes = new NativeSidGenome[layerCount];
        var filters = new NativeFilterSpec[layerCount];
        var detunes = new float[layerCount];
        var vols = new byte[layerCount];

        for (int i = 0; i < layerCount; i++)
        {
            var layer = tier.Layers[i];
            genomes[i] = layer.ResolveGenome();
            filters[i] = layer.ResolveFilter();
            detunes[i] = layer.DetuneCents;
            vols[i] = Math.Clamp(layer.LayerVol, (byte)1, (byte)15);
        }

        byte is6581 = string.Equals(tier.Layers[0].Chip, "6581", StringComparison.OrdinalIgnoreCase) ? (byte)1 : (byte)0;
        // Match SidFontBuildCommand's SF2 probe window (gateSec + 0.25s tail) for exact 1:1 spectrogram/RMS alignment
        int totalSamples = (int)((gateSec + 0.25f) * sampleRate);
        var outBuf = new float[Math.Max(2048, totalSamples)];

        nuint written;
        fixed (NativeSidGenome* pG = genomes)
        fixed (NativeFilterSpec* pF = filters)
        fixed (float* pD = detunes)
        fixed (byte* pV = vols)
        fixed (float* pOut = outBuf)
        {
            written = NativeDsp.midi2sid_render_cross_sid_note(
                pG, pF, pD, pV, (nuint)layerCount,
                midiPitch, gateSec, velocityDyn,
                sampleRate, is6581, Math.Max(1, multispeed),
                aaDecimation ? (byte)1 : (byte)0,
                pOut, (nuint)outBuf.Length);
        }

        int len = Math.Min(outBuf.Length, (int)written);
        if (len <= 0)
            return ([], new SidFontVisualRecord());

        var mono = len == outBuf.Length ? outBuf : outBuf[..len];
        var vis = SidFontVisuals.ComputeVisualRecord(mono, (int)sampleRate);
        return (mono, vis);
    }

    public static unsafe float[] RenderTierStereoNote(
        SidFontTier tier,
        int midiPitch,
        float gateSec,
        float velocityDyn,
        int multispeed,
        uint sampleRate = DefaultSampleRate,
        bool aaDecimation = true)
    {
        if (tier.Layers.Count == 0 || !NativeDsp.IsAvailable())
            return [];

        int layerCount = Math.Min(3, tier.Layers.Count);
        var genomes = new NativeSidGenome[layerCount];
        var filters = new NativeFilterSpec[layerCount];
        var detunes = new float[layerCount];
        var vols = new byte[layerCount];

        for (int i = 0; i < layerCount; i++)
        {
            var layer = tier.Layers[i];
            genomes[i] = layer.ResolveGenome();
            filters[i] = layer.ResolveFilter();
            detunes[i] = layer.DetuneCents;
            vols[i] = Math.Clamp(layer.LayerVol, (byte)1, (byte)15);
        }

        byte is6581 = string.Equals(tier.Layers[0].Chip, "6581", StringComparison.OrdinalIgnoreCase) ? (byte)1 : (byte)0;
        int totalFrames = (int)((gateSec + 0.55f) * sampleRate);
        var outBuf = new float[Math.Max(2048, totalFrames) * 2];

        nuint writtenFrames;
        fixed (NativeSidGenome* pG = genomes)
        fixed (NativeFilterSpec* pF = filters)
        fixed (float* pD = detunes)
        fixed (byte* pV = vols)
        fixed (float* pOut = outBuf)
        {
            writtenFrames = NativeDsp.midi2sid_render_cross_sid_note_stereo(
                pG, pF, pD, pV, (nuint)layerCount,
                midiPitch, gateSec, velocityDyn,
                sampleRate, is6581, Math.Max(1, multispeed),
                aaDecimation ? (byte)1 : (byte)0,
                pOut, (nuint)outBuf.Length);
        }

        int floats = Math.Min(outBuf.Length, (int)writtenFrames * 2);
        return floats <= 0 ? [] : (floats == outBuf.Length ? outBuf : outBuf[..floats]);
    }

    /// <summary>Renders a mono SoundFont (.sf2) reference note via <see cref="NativeDsp.midi2sid_render_sf2_probe"/>.</summary>
    public static unsafe float[] RenderSf2ReferenceMono(
        string? sf2Path,
        int gmProgramOrPerc,
        bool isPercussion,
        int midiPitch,
        float gateSec,
        uint sampleRate = DefaultSampleRate)
    {
        if (string.IsNullOrWhiteSpace(sf2Path) || !File.Exists(sf2Path) || !NativeDsp.IsAvailable())
            return [];

        float totalSec = gateSec + 0.55f;
        int totalSamples = Math.Max(2048, (int)(totalSec * sampleRate));
        var outBuf = new float[totalSamples];
        int prog = isPercussion ? 0 : Math.Clamp(gmProgramOrPerc, 0, 127);

        nuint written;
        fixed (float* pOut = outBuf)
        {
            written = NativeDsp.midi2sid_render_sf2_probe(
                sf2Path, &prog, 1,
                midiPitch, gateSec, totalSec,
                sampleRate, isPercussion ? (byte)1 : (byte)0,
                pOut, (nuint)outBuf.Length);
        }

        int len = Math.Min(outBuf.Length, (int)written);
        return len <= 0 ? [] : (len == outBuf.Length ? outBuf : outBuf[..len]);
    }

    /// <summary>Converts mono float PCM into interleaved stereo (L=R).</summary>
    public static float[] MonoToStereo(float[] mono)
    {
        if (mono.Length == 0) return [];
        var stereo = new float[mono.Length * 2];
        for (int i = 0; i < mono.Length; i++)
        {
            stereo[i * 2] = mono[i];
            stereo[i * 2 + 1] = mono[i];
        }
        return stereo;
    }

    /// <summary>Concatenates two stereo clips with a short silence gap for instant A/B auditioning.</summary>
    public static float[] ConcatStereoWithGap(float[] firstStereo, float[] secondStereo, float gapSec = 0.18f, uint sampleRate = DefaultSampleRate)
    {
        if (firstStereo.Length == 0) return secondStereo;
        if (secondStereo.Length == 0) return firstStereo;
        int gapFloats = Math.Max(0, (int)(gapSec * sampleRate)) * 2;
        var combined = new float[firstStereo.Length + gapFloats + secondStereo.Length];
        Array.Copy(firstStereo, 0, combined, 0, firstStereo.Length);
        Array.Copy(secondStereo, 0, combined, firstStereo.Length + gapFloats, secondStereo.Length);
        return combined;
    }
}
