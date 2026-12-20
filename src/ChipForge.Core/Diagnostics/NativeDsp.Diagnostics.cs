using System.Runtime.InteropServices;

namespace ChipForge.Core;

public static class DiagAttrFlags
{
    public const ushort ComboDrum = 1 << 0;
    public const ushort InlineArp = 1 << 1;
    public const ushort PerNoteFilter = 1 << 2;
}

/// <summary>
/// Blittable per-cell attribution matching Rust <c>NativeTickAttribution</c> byte-for-byte (20 bytes, align 4).
/// Channel-major array of length <c>numVoices * totalRows</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct NativeTickAttribution
{
    public int RowIndex;
    public short Bar;
    public short BeatX100;
    public short PatternIndex;
    public sbyte MidiChannel;
    public sbyte MidiNote;
    public ushort PresetId;
    public ushort TierCellId;
    public ushort Flags;
    public byte ComboDrumTicks;
    public byte AccompanimentStyleId;
}

/// <summary>
/// Blittable diagnostic capture configuration matching Rust <c>NativeDiagCaptureConfig</c> (28 bytes, align 4).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct NativeDiagCaptureConfig
{
    public uint SampleRate;
    public byte StereoMode;
    public byte NormalizeLufs;
    public ushort Pad0;
    public float TargetLufs;
    public uint PrerollMs;
    public uint LfsrSeed;
    public int LoopRow;
    public uint LoopWrapMs;

    public static NativeDiagCaptureConfig CreateDefault(
        uint sampleRate = 48_000,
        byte stereoMode = 0,
        bool normalizeLufs = true,
        float targetLufs = -16.0f,
        uint prerollMs = 250,
        uint lfsrSeed = 0x5A7E_3C19,
        int loopRow = -1,
        uint loopWrapMs = 0) => new()
    {
        SampleRate = sampleRate,
        StereoMode = stereoMode,
        NormalizeLufs = (byte)(normalizeLufs ? 1 : 0),
        Pad0 = 0,
        TargetLufs = targetLufs,
        PrerollMs = prerollMs,
        LfsrSeed = lfsrSeed,
        LoopRow = loopRow,
        LoopWrapMs = loopWrapMs,
    };
}

/// <summary>
/// Flat blittable diagnostic capture summary matching Rust <c>NativeDiagCaptureReport</c> (216 bytes, align 8).
/// Zero pointers and zero strings; managed strings live in <see cref="Diagnostics.TickAttributionMap"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NativeDiagCaptureReport
{
    public uint SampleRate;
    public uint NumSids;
    public ulong TotalFrames;
    public ulong FirstActiveFrame;
    public ulong LastActiveFrame;
    public long LoopSeamFrame;
    public float SidLufsRaw;
    public float SidTruePeakDbtp;
    public float SidDcOffset;
    public float SidSubRumbleDb;
    public uint SidClippedSamples;
    public ushort ActiveRefChannelMask;
    public byte StereoMode;
    public byte Pad0;
    public fixed float ChipPanL[3];
    public fixed float ChipPanR[3];
    public fixed float ChipMaxImdResidual[3];
    public fixed float ChipRmsImdResidual[3];
    public fixed float ChipMaxQuiescentPop[3];
    public fixed float VoicePreRms[9];
    public fixed float VoicePostRms[9];
    public float LoopSeamMaxStep;
    public float RefLufsRaw;
    public float RefTruePeakDbtp;
    public uint TickSnapshotCount;
    public uint Pad1;
}

public static unsafe partial class NativeDsp
{
    [LibraryImport(LibName)]
    public static partial int chipforge_diag_capture_sng(
        NativeTrackerPreviewSong* song,
        NativeDiagCaptureConfig* config,
        NativeTickAttribution* attrs,
        nuint attrLen,
        NativeDiagCaptureReport* outReport);

    [LibraryImport(LibName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int chipforge_diag_capture_ab(
        NativeTrackerPreviewSong* song,
        NativeDiagCaptureConfig* config,
        NativeTickAttribution* attrs,
        nuint attrLen,
        string? sf2Path,
        NativeMidiPreviewNote* notes,
        nuint numNotes,
        NativeMidiPreviewCtrl* ctrls,
        nuint numCtrls,
        NativeDiagCaptureReport* outReport);
}
