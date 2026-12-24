using System;
using System.Collections.Generic;

namespace ChipForge.Core.SidFont;

public readonly record struct SidSequenceNoteInput(
    float StartSec,
    float GateSec,
    int MidiPitch,
    float VelocityDyn = 0.85f,
    int Channel = -1,
    int TierIndex = 0);

/// <summary>
/// Safe managed wrappers around <see cref="NativeDsp.chipforge_render_cross_sid_note_exact"/>,
/// <see cref="NativeDsp.chipforge_render_cross_sid_note_stereo"/>, and
/// <see cref="NativeDsp.chipforge_render_sidfont_sequence_stereo"/> for <see cref="SidFontTier"/> auditioning
/// and live <see cref="SidFontVisualRecord"/> extraction.
/// </summary>
public static class SidFontRenderer
{
    public const uint DefaultSampleRate = 48000;

    internal static int ComputeProbeSampleCount(float totalSec, uint sampleRate) =>
        Math.Max(2048, (int)Math.Ceiling((double)totalSec * sampleRate));

    public static unsafe float[] RenderTierMono(
        SidFontTier tier,
        int midiPitch,
        float gateSec,
        float velocityDyn,
        int multispeed,
        uint sampleRate = DefaultSampleRate,
        bool aaDecimation = true,
        float? totalSecOverride = null,
        bool? is6581Override = null)
    {
        if (tier.Layers.Count == 0 || !NativeDsp.IsAvailable())
            return [];

        int layerCount = ExtractLayerSpecs(tier, out var genomes, out var filters, out var detunes, out var vols);

        byte is6581 = is6581Override is { } ov
            ? (ov ? (byte)1 : (byte)0)
            : (string.Equals(tier.Layers[0].Chip, "6581", StringComparison.OrdinalIgnoreCase) ? (byte)1 : (byte)0);
        // Match SidFontBuildCommand's SF2 probe window (gateSec + 0.25s tail, or dynamic drum duration) for exact 1:1 spectrogram/RMS alignment
        float totalSec = totalSecOverride is > 0f ? totalSecOverride.Value : (gateSec + 0.25f);
        int totalSamples = ComputeProbeSampleCount(totalSec, sampleRate);
        var outBuf = new float[totalSamples];

        nuint written;
        fixed (NativeSidGenome* pG = genomes)
        fixed (NativeFilterSpec* pF = filters)
        fixed (float* pD = detunes)
        fixed (byte* pV = vols)
        fixed (float* pOut = outBuf)
        {
            written = NativeDsp.chipforge_render_cross_sid_note_exact(
                pG, pF, pD, pV, (nuint)layerCount,
                midiPitch, gateSec, totalSec, velocityDyn,
                sampleRate, is6581, Math.Max(1, multispeed),
                aaDecimation ? (byte)1 : (byte)0,
                pOut, (nuint)outBuf.Length);
        }

        int len = Math.Min(outBuf.Length, (int)written);
        if (len <= 0)
            return [];

        return len == outBuf.Length ? outBuf : outBuf[..len];
    }

    public static (float[] MonoPcm, SidFontVisualRecord Visual) RenderTierMonoAndVisual(
        SidFontTier tier,
        int midiPitch,
        float gateSec,
        float velocityDyn,
        int multispeed,
        uint sampleRate = DefaultSampleRate,
        bool aaDecimation = true,
        float? totalSecOverride = null)
    {
        var mono = RenderTierMono(tier, midiPitch, gateSec, velocityDyn, multispeed, sampleRate, aaDecimation, totalSecOverride);
        if (mono.Length == 0)
            return ([], new SidFontVisualRecord());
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

        int layerCount = ExtractLayerSpecs(tier, out var genomes, out var filters, out var detunes, out var vols);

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
            writtenFrames = NativeDsp.chipforge_render_cross_sid_note_stereo(
                pG, pF, pD, pV, (nuint)layerCount,
                midiPitch, gateSec, velocityDyn,
                sampleRate, is6581, Math.Max(1, multispeed),
                aaDecimation ? (byte)1 : (byte)0,
                pOut, (nuint)outBuf.Length);
        }

        int floats = Math.Min(outBuf.Length, (int)writtenFrames * 2);
        return floats <= 0 ? [] : (floats == outBuf.Length ? outBuf : outBuf[..floats]);
    }

    /// <summary>
    /// Stateful persistent-SID sequence renderer supporting polyphonic chords (<c>Channel = -1</c> LRU voice stealing)
    /// and strict tracker channel retriggering (<c>Channel = 0..2</c>) across 1-SID and 2/3-SID tiers.
    /// </summary>
    public static float[] RenderTierStereoSequence(
        SidFontTier tier,
        IReadOnlyList<SidSequenceNoteInput> notes,
        float totalSec,
        int multispeed = 1,
        int sampleRate = (int)DefaultSampleRate,
        bool aaDecimation = true) =>
        RenderMultiTierStereoSequence([tier], notes, totalSec, multispeed, sampleRate, aaDecimation);

    /// <summary>
    /// Multi-tier variant of <see cref="RenderTierStereoSequence"/> allowing individual notes
    /// to select distinct <see cref="SidFontTier"/> entries via <see cref="SidSequenceNoteInput.TierIndex"/>.
    /// </summary>
    public static unsafe float[] RenderMultiTierStereoSequence(
        IReadOnlyList<SidFontTier> tiers,
        IReadOnlyList<SidSequenceNoteInput> notes,
        float totalSec,
        int multispeed = 1,
        int sampleRate = (int)DefaultSampleRate,
        bool aaDecimation = true)
    {
        if (!TryPrepareSequenceArrays(tiers, notes, totalSec, out var prep))
            return [];

        uint sr = (uint)Math.Max(8000, sampleRate);
        int reqFrames = Math.Max(1, (int)Math.Round(Math.Max(0.05f, totalSec) * sr));
        var outBuf = new float[reqFrames * 2];

        nuint writtenFrames;
        fixed (NativeSidSequenceTier* pTiers = prep.NativeTiers)
        fixed (NativeSidGenome* pGenomes = prep.Genomes)
        fixed (NativeFilterSpec* pFilters = prep.Filters)
        fixed (float* pDetunes = prep.Detunes)
        fixed (byte* pVols = prep.Vols)
        fixed (NativeSidSequenceNote* pNotes = prep.NativeNotes)
        fixed (float* pOut = outBuf)
        {
            writtenFrames = NativeDsp.chipforge_render_sidfont_sequence_stereo(
                pTiers,
                (nuint)prep.NativeTiers.Length,
                pGenomes,
                pFilters,
                pDetunes,
                pVols,
                (nuint)prep.Genomes.Length,
                pNotes,
                (nuint)prep.NativeNotes.Length,
                totalSec,
                prep.Is6581,
                Math.Max(1, multispeed),
                aaDecimation ? (byte)1 : (byte)0,
                sr,
                pOut,
                (nuint)reqFrames);
        }

        int floats = Math.Min(outBuf.Length, (int)writtenFrames * 2);
        return floats <= 0 ? [] : (floats == outBuf.Length ? outBuf : outBuf[..floats]);
    }

    /// <summary>
    /// Renders a multi-tier SidFont sequence with true per-voice oscilloscope buffers (<c>3 * numChips</c>)
    /// and starts native audio playback immediately.
    /// </summary>
    public static unsafe void RenderAndPlayMultiTierStereoSequence(
        IReadOnlyList<SidFontTier> tiers,
        IReadOnlyList<SidSequenceNoteInput> notes,
        float totalSec,
        int multispeed = 1,
        int sampleRate = (int)DefaultSampleRate,
        bool aaDecimation = true,
        int viceStereoMode = 1,
        int centerChipIndex = 0)
    {
        if (!TryPrepareSequenceArrays(tiers, notes, totalSec, out var prep, centerChipIndex))
            return;

        var timeline = BuildPreviewTimeline(tiers, notes, centerChipIndex);
        int usedChips = 1;
        foreach (var nt in prep.NativeTiers)
        {
            int chips = nt.IsSameChip != 0 || nt.LayerCount <= 1
                ? nt.TargetChip + 1
                : (int)Math.Clamp(nt.LayerCount, 1, 3);
            if (chips > usedChips) usedChips = chips;
        }
        PreviewAudioService.SetPreviewTimeline(timeline, usedChips);
        uint sr = (uint)Math.Max(8000, sampleRate);
        fixed (NativeSidSequenceTier* pTiers = prep.NativeTiers)
        fixed (NativeSidGenome* pGenomes = prep.Genomes)
        fixed (NativeFilterSpec* pFilters = prep.Filters)
        fixed (float* pDetunes = prep.Detunes)
        fixed (byte* pVols = prep.Vols)
        fixed (NativeSidSequenceNote* pNotes = prep.NativeNotes)
        {
            _ = NativeDsp.chipforge_render_and_play_sidfont_sequence(
                pTiers,
                (nuint)prep.NativeTiers.Length,
                pGenomes,
                pFilters,
                pDetunes,
                pVols,
                (nuint)prep.Genomes.Length,
                pNotes,
                (nuint)prep.NativeNotes.Length,
                totalSec,
                prep.Is6581,
                Math.Max(1, multispeed),
                aaDecimation ? (byte)1 : (byte)0,
                sr,
                (byte)Math.Clamp(viceStereoMode, 0, 2));
        }
    }

    private static List<PreviewNoteEvent> BuildPreviewTimeline(
        IReadOnlyList<SidFontTier> tiers,
        IReadOnlyList<SidSequenceNoteInput> notes,
        int centerChipIndex = 0)
    {
        var timeline = new List<PreviewNoteEvent>(notes.Count * 2);
        foreach (var n in notes)
        {
            if (n.TierIndex < 0 || n.TierIndex >= tiers.Count || n.GateSec <= 0f)
                continue;
            var tier = tiers[n.TierIndex];
            bool isSameChip = tier.Kind is SidFontTierKinds.SameChip2v or SidFontTierKinds.SameChip3v
                || tier.Chips.Count <= 1;
            bool sameChipMultiLayer = isSameChip && tier.Layers.Count >= 2;
            int ch = Math.Clamp(n.Channel, 0, 2);
            int lc = Math.Clamp(tier.Layers.Count, 1, 3);
            for (int li = 0; li < lc; li++)
            {
                var layer = tier.Layers[li];
                bool allowMod = tier.Kind is SidFontTierKinds.SameChip2v or SidFontTierKinds.SameChip3v
                    or SidFontTierKinds.CrossSid4v or SidFontTierKinds.CrossSid6v;
                byte waveMask = 0x11;
                if (layer.Genome is { } g)
                {
                    if (g.WtRows.Count > 0)
                    {
                        byte first = g.WtRows[0].Wave;
                        waveMask = first is >= 0x10 and < 0xF0 ? first : (byte)0x11;
                        if (allowMod)
                        {
                            for (int w = 1; w < g.WtRows.Count; w++)
                            {
                                byte rw = g.WtRows[w].Wave;
                                if (rw is >= 0x10 and < 0xF0)
                                    waveMask |= (byte)(rw & 0x06);
                            }
                        }
                    }
                    if (!allowMod)
                        waveMask &= 0xF9; // strip Ring-Mod/Sync bits on 1V / Cross-SID tiers
                }
                int chipIdx = (isSameChip || lc == 1) ? Math.Clamp(centerChipIndex, 0, 2) : li;
                int voiceIdx = sameChipMultiLayer ? chipIdx * 3 + li : chipIdx * 3 + ch;
                timeline.Add(new PreviewNoteEvent(
                    n.StartSec,
                    n.StartSec + n.GateSec + 0.65f,
                    voiceIdx,
                    n.MidiPitch,
                    waveMask,
                    0,
                    0,
                    tier.Kind));
            }
        }
        return timeline;
    }

    private readonly record struct PreparedSequenceArrays(
        NativeSidSequenceTier[] NativeTiers,
        NativeSidGenome[] Genomes,
        NativeFilterSpec[] Filters,
        float[] Detunes,
        byte[] Vols,
        NativeSidSequenceNote[] NativeNotes,
        byte Is6581);

    private static bool TryPrepareSequenceArrays(
        IReadOnlyList<SidFontTier> tiers,
        IReadOnlyList<SidSequenceNoteInput> notes,
        float totalSec,
        out PreparedSequenceArrays prepared,
        int centerChipIndex = 0)
    {
        prepared = default;
        if (tiers.Count == 0 || notes.Count == 0 || totalSec <= 0f || !NativeDsp.IsAvailable())
            return false;

        var nativeTiers = new NativeSidSequenceTier[tiers.Count];
        var genomeList = new List<NativeSidGenome>(tiers.Count * 2);
        var filterList = new List<NativeFilterSpec>(tiers.Count * 2);
        var detuneList = new List<float>(tiers.Count * 2);
        var volList = new List<byte>(tiers.Count * 2);
        byte is6581 = 0;

        for (int ti = 0; ti < tiers.Count; ti++)
        {
            var t = tiers[ti];
            if (t.Layers.Count == 0)
                return false;
            if (ti == 0 && string.Equals(t.Layers[0].Chip, "6581", StringComparison.OrdinalIgnoreCase))
                is6581 = 1;

            int lc = Math.Clamp(t.Layers.Count, 1, 3);
            bool isSameChip = t.Kind is SidFontTierKinds.SameChip2v or SidFontTierKinds.SameChip3v
                || t.Chips.Count <= 1;
            bool isCrossMod = t.Kind is SidFontTierKinds.CrossSid4v or SidFontTierKinds.CrossSid6v;
            byte vp = (isSameChip || lc == 1)
                ? (byte)Math.Clamp(t.Voices, 1, 3)
                : (isCrossMod ? (byte)2 : (byte)1);
            byte targetChip = (isSameChip || lc == 1)
                ? (byte)Math.Clamp(centerChipIndex, 0, 2)
                : (byte)0;
            byte sameChipFlag = (isSameChip || lc == 1) ? (byte)1 : (byte)0;
            nativeTiers[ti] = new NativeSidSequenceTier
            {
                LayerOffset = (uint)genomeList.Count,
                LayerCount = (uint)lc,
                VoicesPerChip = vp,
                TargetChip = targetChip,
                IsSameChip = sameChipFlag,
            };
            for (int li = 0; li < lc; li++)
            {
                var layer = t.Layers[li];
                genomeList.Add(layer.ResolveGenome());
                filterList.Add(layer.ResolveFilter());
                detuneList.Add(layer.DetuneCents);
                volList.Add(Math.Clamp(layer.LayerVol, (byte)1, (byte)15));
            }
        }

        var nativeNotes = new NativeSidSequenceNote[notes.Count];
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            nativeNotes[i] = new NativeSidSequenceNote
            {
                StartSec = n.StartSec,
                GateSec = n.GateSec,
                MidiPitch = n.MidiPitch,
                VelocityDyn = n.VelocityDyn,
                Channel = n.Channel,
                TierIndex = n.TierIndex,
            };
        }

        prepared = new PreparedSequenceArrays(
            nativeTiers,
            [.. genomeList],
            [.. filterList],
            [.. detuneList],
            [.. volList],
            nativeNotes,
            is6581);
        return true;
    }

    /// <summary>
    /// Renders a mono SoundFont (.sf2) reference note via <see cref="NativeDsp.chipforge_render_sf2_probe_vel"/>,
    /// honoring MIDI velocity (<c>48=soft, 96=mid, 127=hard</c>) and soft-onset legato shaping when requested.
    /// </summary>
    public static unsafe float[] RenderSf2ReferenceMono(
        string? sf2Path,
        int gmProgramOrPerc,
        bool isPercussion,
        int midiPitch,
        float gateSec,
        uint sampleRate = DefaultSampleRate,
        int midiVelocity = 96,
        bool legato = false)
    {
        if (string.IsNullOrWhiteSpace(sf2Path) || !File.Exists(sf2Path) || !NativeDsp.IsAvailable())
            return [];

        float totalSec = gateSec + 0.55f;
        int totalSamples = Math.Max(2048, (int)(totalSec * sampleRate));
        var outBuf = new float[totalSamples];
        int prog = isPercussion ? 0 : Math.Clamp(gmProgramOrPerc, 0, 127);
        byte vel = (byte)Math.Clamp(midiVelocity, 1, 127);

        nuint written;
        fixed (float* pOut = outBuf)
        {
            written = NativeDsp.chipforge_render_sf2_probe_vel(
                sf2Path, &prog, 1,
                midiPitch, gateSec, totalSec,
                sampleRate, isPercussion ? (byte)1 : (byte)0,
                vel,
                pOut, (nuint)outBuf.Length);
        }

        int len = Math.Min(outBuf.Length, (int)written);
        if (len <= 0) return [];
        var result = len == outBuf.Length ? outBuf : outBuf[..len];

        // Legato audition: soften the hard initial attack transient (24 ms smooth cosine-squared fade-in)
        // so the SF2 reference matches a bound legato entry without percussive re-attack click.
        if (legato && !isPercussion)
        {
            int fadeSamples = Math.Min(result.Length, (int)(sampleRate * 0.024f));
            for (int i = 0; i < fadeSamples; i++)
            {
                float t = i / (float)Math.Max(1, fadeSamples);
                float env = 0.5f - 0.5f * MathF.Cos(t * MathF.PI);
                result[i] *= env;
            }
        }

        return result;
    }

    /// <summary>
    /// Renders a multi-layer SF2 combo reference note via <see cref="NativeDsp.chipforge_render_sf2_combo_probe"/>.
    /// Falls back to a deterministic synthetic probe in native code if <paramref name="sf2Path"/> is empty or missing.
    /// </summary>
    public static unsafe float[] RenderSf2ComboReferenceMono(
        string sf2Path,
        IReadOnlyList<SidFontComboLayer> layers,
        int midiPitch,
        float gateSec,
        float totalSec,
        uint sampleRate,
        byte velocity)
    {
        if (!NativeDsp.IsAvailable())
            return [];

        uint sr = Math.Max(8000u, sampleRate);
        int layerCount = layers?.Count ?? 0;
        var nativeLayers = new NativeSf2MixLayer[layerCount];
        for (int i = 0; i < layerCount; i++)
        {
            var l = layers![i];
            nativeLayers[i] = new NativeSf2MixLayer
            {
                Bank = l.Bank,
                Prog = l.Program,
                Gain = l.Gain,
                Transpose = l.Transpose,
            };
        }

        byte vel = Math.Clamp(velocity, (byte)1, (byte)127);

        fixed (NativeSf2MixLayer* pLayers = nativeLayers)
        {
            nuint needed = NativeDsp.chipforge_render_sf2_combo_probe(
                sf2Path,
                layerCount > 0 ? pLayers : null,
                (nuint)layerCount,
                midiPitch,
                gateSec,
                totalSec,
                sr,
                vel,
                null,
                0);
            if (needed == 0)
                return [];

            var outBuf = new float[(int)needed];
            nuint written;
            fixed (float* pOut = outBuf)
            {
                written = NativeDsp.chipforge_render_sf2_combo_probe(
                    sf2Path,
                    layerCount > 0 ? pLayers : null,
                    (nuint)layerCount,
                    midiPitch,
                    gateSec,
                    totalSec,
                    sr,
                    vel,
                    pOut,
                    (nuint)outBuf.Length);
            }

            int len = Math.Min(outBuf.Length, (int)written);
            return len <= 0 ? [] : (len == outBuf.Length ? outBuf : outBuf[..len]);
        }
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

    private static int ExtractLayerSpecs(
        SidFontTier tier,
        out NativeSidGenome[] genomes,
        out NativeFilterSpec[] filters,
        out float[] detunes,
        out byte[] vols)
    {
        int layerCount = Math.Min(3, tier.Layers.Count);
        genomes = new NativeSidGenome[layerCount];
        filters = new NativeFilterSpec[layerCount];
        detunes = new float[layerCount];
        vols = new byte[layerCount];
        for (int i = 0; i < layerCount; i++)
        {
            var layer = tier.Layers[i];
            genomes[i] = layer.ResolveGenome();
            filters[i] = layer.ResolveFilter();
            detunes[i] = layer.DetuneCents;
            vols[i] = Math.Clamp(layer.LayerVol, (byte)0, (byte)15);
        }
        return layerCount;
    }
}
