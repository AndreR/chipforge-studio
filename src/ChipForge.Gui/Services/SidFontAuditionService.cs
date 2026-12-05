using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using ChipForge.Core;
using ChipForge.Core.SidFont;

namespace ChipForge.Gui.Services;

/// <summary>
/// Renders <see cref="SidFontTier"/> audio via <see cref="NativeDsp.chipforge_render_cross_sid_note_stereo"/>
/// for instant 1-SID / 2-SID / 3-SID stereo auditioning (single note, chord, or pattern) and computes
/// live 32×24 ERB spectrograms &amp; 64-point RMS envelopes matching <c>visuals.bin</c>.
/// </summary>
public sealed class SidFontAuditionService : IDisposable
{
    public const uint SampleRate = 48000;

    private const uint SndAsync = 0x0001;
    private const uint SndNodefault = 0x0002;
    private const uint SndMemory = 0x0004;

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern bool PlaySound(IntPtr pszSound, IntPtr hmod, uint fdwSound);

    private readonly object _playLock = new();
    private GCHandle _pinnedWav;
    private bool _disposed;

    /// <summary>Renders a single mono note for a <see cref="SidFontTier"/> and computes its <see cref="SidFontVisualRecord"/>.</summary>
    public static (float[] MonoPcm, SidFontVisualRecord Visual) RenderMonoAndVisual(
        SidFontTier tier,
        int midiPitch,
        float gateSec,
        float velocityDyn,
        int multispeed,
        bool aaDecimation = true) =>
        SidFontRenderer.RenderTierMonoAndVisual(tier, midiPitch, gateSec, velocityDyn, multispeed, SampleRate, aaDecimation);

    /// <summary>Renders interleaved stereo PCM (L, R, L, R...) for a single note using native cross-SID stereo panning.</summary>
    public static float[] RenderStereoNote(
        SidFontTier tier,
        int midiPitch,
        float gateSec,
        float velocityDyn,
        int multispeed,
        bool aaDecimation = true) =>
        SidFontRenderer.RenderTierStereoNote(tier, midiPitch, gateSec, velocityDyn, multispeed, SampleRate, aaDecimation);

    /// <summary>
    /// Renders a multi-note chord, arpeggio, or melody sequence through persistent native <c>resid_fp</c> SID chip(s)
    /// with true 3-voice polyphony, per-channel hard-restart voice stealing, shared chip filter, and stereo panning.
    /// </summary>
    public static float[] RenderStereoSequence(
        SidFontTier tier,
        IReadOnlyList<SidSequenceNoteInput> notes,
        int multispeed)
    {
        if (notes.Count == 0) return [];
        float maxEnd = 0f;
        foreach (var n in notes)
            maxEnd = MathF.Max(maxEnd, n.StartSec + n.GateSec + 0.65f);

        return SidFontRenderer.RenderTierStereoSequence(
            tier,
            notes,
            totalSec: MathF.Max(0.25f, maxEnd),
            multispeed: Math.Max(1, multispeed),
            sampleRate: (int)SampleRate,
            aaDecimation: true);
    }

    /// <summary>
    /// Multi-tier variant switching each note's resolved cell patch (<see cref="SidSequenceNoteInput.TierIndex"/>)
    /// across persistent <c>resid_fp</c> SID chip(s) for full-matrix showcase demos.
    /// </summary>
    public static float[] RenderMultiTierStereoSequence(
        IReadOnlyList<SidFontTier> tiers,
        IReadOnlyList<SidSequenceNoteInput> notes,
        int multispeed)
    {
        if (tiers.Count == 0 || notes.Count == 0) return [];
        float maxEnd = 0f;
        foreach (var n in notes)
            maxEnd = MathF.Max(maxEnd, n.StartSec + n.GateSec + 0.65f);

        return SidFontRenderer.RenderMultiTierStereoSequence(
            tiers,
            notes,
            totalSec: MathF.Max(0.25f, maxEnd),
            multispeed: Math.Max(1, multispeed),
            sampleRate: (int)SampleRate,
            aaDecimation: true);
    }

    /// <summary>Plays interleaved stereo float PCM asynchronously via in-memory WAV (Windows winmm).</summary>
    public void PlayStereoPcm(float[] interleavedStereo)
    {
        if (!OperatingSystem.IsWindows() || interleavedStereo.Length < 2) return;
        if (Environment.GetEnvironmentVariable("CHIPFORGE_HEADLESS_AUDIO") == "1") return;
        byte[] wav = EncodeStereoWav16(interleavedStereo, (int)SampleRate);

        lock (_playLock)
        {
            if (_disposed) return;
            StopUnlocked();
            _pinnedWav = GCHandle.Alloc(wav, GCHandleType.Pinned);
            PlaySound(_pinnedWav.AddrOfPinnedObject(), IntPtr.Zero, SndMemory | SndAsync | SndNodefault);
        }
    }

    public void Stop()
    {
        lock (_playLock)
            StopUnlocked();
    }

    private void StopUnlocked()
    {
        if (OperatingSystem.IsWindows())
            PlaySound(IntPtr.Zero, IntPtr.Zero, 0);
        if (_pinnedWav.IsAllocated)
            _pinnedWav.Free();
    }

    private static byte[] EncodeStereoWav16(float[] stereo, int sampleRate)
    {
        int sampleCount = stereo.Length;
        int dataBytes = sampleCount * 2;
        var wav = new byte[44 + dataBytes];
        var span = wav.AsSpan();

        "RIFF"u8.CopyTo(span[0..4]);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..8], 36 + dataBytes);
        "WAVE"u8.CopyTo(span[8..12]);
        "fmt "u8.CopyTo(span[12..16]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..20], 16); // PCM chunk
        BinaryPrimitives.WriteInt16LittleEndian(span[20..22], 1);  // PCM format
        BinaryPrimitives.WriteInt16LittleEndian(span[22..24], 2);  // Stereo
        BinaryPrimitives.WriteInt32LittleEndian(span[24..28], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..32], sampleRate * 4); // ByteRate
        BinaryPrimitives.WriteInt16LittleEndian(span[32..34], 4);  // BlockAlign
        BinaryPrimitives.WriteInt16LittleEndian(span[34..36], 16); // BitsPerSample
        "data"u8.CopyTo(span[36..40]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..44], dataBytes);

        int pos = 44;
        for (int i = 0; i < sampleCount; i++)
        {
            short s = (short)Math.Clamp((int)MathF.Round(stereo[i] * 32767f), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(pos, 2), s);
            pos += 2;
        }
        return wav;
    }

    public void Dispose()
    {
        lock (_playLock)
        {
            if (_disposed) return;
            _disposed = true;
            StopUnlocked();
        }
    }
}
