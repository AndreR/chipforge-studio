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
        int totalSamples = (int)((gateSec + 0.55f) * sampleRate);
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
}
