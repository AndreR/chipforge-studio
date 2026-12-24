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

public enum DiagFactorCode : ushort
{
    Unknown = 0,
    PitchDetune = 1,
    VibratoDrift = 2,
    RoughModulation = 3,
    DissonantClashIntra = 4,
    DissonantClashInter = 5,
    HarshSharpness = 6,
    ResonanceSpike = 7,
    IntrusiveDominance = 8,
    ClickGlitch = 9,
    SustainChop = 10,
    Filter6581Collapse = 11,
    Filter6581Imd = 12,
    Filter6581CornerRisk = 13,
    AdsrMissedAttack = 14,
    OctaveOrArpError = 15,
    EnvelopeMismatch = 16,
    TimbreClash = 17,
    MaskedInMix = 18,
    OverpoweringInMix = 19,
    SalienceNoteDrop = 20,
    StereoPhaseCancel = 21,
    UserReportedDefect = 22,
    FilterLeakOrJump = 23,
    IllegalModulation = 24,
    HardCutRelease = 25,
}

public static class DiagVitalityFlags
{
    public const uint BrightnessCollapsed = 1u << 0;
    public const uint DutyThinned = 1u << 1;
    public const uint TransientCrestLost = 1u << 2;
    public const uint TransientCrestChopped = 1u << 3;
}

/// <summary>
/// Blittable A/B comparison &amp; anti-reward-hacking vitality metrics matching Rust <c>NativeAbMetrics</c> (64 bytes, align 8).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 64)]
public struct NativeAbMetrics
{
    [FieldOffset(0)] public float BrightnessRetention;
    [FieldOffset(4)] public float SidHighErbShare;
    [FieldOffset(8)] public float VoicedDutyCycle;
    [FieldOffset(12)] public float SidActiveVoiceSec;
    [FieldOffset(16)] public float TransientCrestRatio;
    [FieldOffset(20)] public float SidTransientCrest;
    [FieldOffset(24)] public float WindowedChromaCosineMean;
    [FieldOffset(28)] public float SalienceNoteRecall;
    [FieldOffset(32)] public float MacroDynamicsCorr;
    [FieldOffset(36)] public uint CeilingConstrainedFrames;
    [FieldOffset(40)] public uint TotalEvaluatedFrames;
    [FieldOffset(44)] public uint VitalityFlags;
    [FieldOffset(48)] public float RefHighErbShare;
    [FieldOffset(52)] public float RefActiveVoiceSec;
    [FieldOffset(56)] public float RefTransientCrest;
    [FieldOffset(60)] public uint Pad0;
    // Anchor 8-byte CLR alignment to match Rust #[repr(C, align(8))].
    [FieldOffset(56)] private readonly ulong _align8Anchor;
}

public enum DiagSeverity : byte
{
    Low = 1,
    Med = 2,
    High = 3,
}

public enum DiagFaultDomain : byte
{
    UnknownExternalWav = 0,
    SidFontPatchDesign = 1,
    AccompanimentVoiceLeading = 2,
    EngineTimingOrFilter = 3,
    VoiceAllocatorPriority = 4,
    HardwarePolyphonyCeiling = 5,
}

/// <summary>
/// Blittable standalone WAV hygiene report matching Rust <c>NativeWavHygieneReport</c> (56 bytes, align 8).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct NativeWavHygieneReport
{
    public uint SampleRate;
    public uint ClippedSamples;
    public ulong TotalFrames;
    public ulong FirstActiveFrame;
    public ulong LastActiveFrame;
    public float IntegratedLufs;
    public float TruePeakDbtp;
    public float RawPeak;
    public float DcOffset;
    public float SubRumbleDb;
    public uint Pad0;
}

/// <summary>
/// Blittable defect event span matching Rust <c>NativeDefectSpan</c> (80 bytes, align 8).
/// Zero pointers and zero strings; managed attribution &amp; <c>∇_text</c> live in <see cref="Diagnostics.AudioJudgeAnalyzer"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NativeDefectSpan
{
    public ushort FactorCode;
    public byte Severity;
    public byte FaultDomain;
    public sbyte TargetVoice;
    public sbyte AntagonistVoice;
    public sbyte ChipIdx;
    public byte Pad0;
    public ulong StartFrame;
    public ulong EndFrame;
    public ulong PeakFrame;
    public int StartRow;
    public int EndRow;
    public int PeakRow;
    public float PeakValue;
    public float MeanValue;
    public float ThresholdValue;
    public float FreqLoHz;
    public float FreqHiHz;
    public fixed byte TargetRegs[7];
    public fixed byte ChipFilterRegs[4];
    public byte Pad1;
    public uint Pad2;
}

/// Flat blittable Zoom-2 time-slice frame matching Rust <c>NativeTimeSliceFrame</c> (256 bytes, align 4).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 256)]
public unsafe struct NativeTimeSliceFrame
{
    public float TimeSec;
    public int RowIdx;
    public ushort TickInRow;
    public ushort ActiveVoiceMask;
    public float SharpnessAcum;
    public float RoughnessAsper;
    public float SmrSf2Db;
    public float SmrSidDb;
    public float ChromaCos;
    public sbyte DominantMaskerVoice;
    public byte HasAb;
    public ushort Pad0;
    public fixed float VoiceF0Hz[9];
    public fixed float VoiceDetuneCents[9];
    public fixed float VoicePreDb[9];
    public fixed float VoicePostDb[9];
    public fixed byte VoiceRegs[63];
    public fixed byte FilterRegs[12];
    public byte Pad1;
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

    [LibraryImport(LibName)]
    public static partial int chipforge_diag_analyze_wav(
        float* left,
        float* right,
        nuint numFrames,
        uint sampleRate,
        NativeWavHygieneReport* outHygiene,
        NativeDefectSpan* outSpans,
        nuint maxSpans);

    [LibraryImport(LibName)]
    public static partial int chipforge_diag_analyze_sng(
        NativeTrackerPreviewSong* song,
        NativeDiagCaptureConfig* config,
        NativeTickAttribution* attrs,
        nuint attrLen,
        NativeDiagCaptureReport* outReport,
        NativeDefectSpan* outSpans,
        nuint maxSpans);

    [LibraryImport(LibName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int chipforge_diag_analyze_ab(
        NativeTrackerPreviewSong* song,
        NativeDiagCaptureConfig* config,
        NativeTickAttribution* attrs,
        nuint attrLen,
        string? sf2Path,
        NativeMidiPreviewNote* notes,
        nuint numNotes,
        NativeMidiPreviewCtrl* ctrls,
        nuint numCtrls,
        NativeDiagCaptureReport* outReport,
        NativeAbMetrics* outAb,
        NativeDefectSpan* outSpans,
        nuint maxSpans);

    [LibraryImport(LibName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int chipforge_diag_render_ab_wavs(
        NativeTrackerPreviewSong* song,
        NativeDiagCaptureConfig* config,
        string? sidWavPath,
        string? refWavPath,
        string? sf2Path,
        NativeMidiPreviewNote* notes,
        nuint numNotes,
        NativeMidiPreviewCtrl* ctrls,
        nuint numCtrls);

    [LibraryImport(LibName)]
    public static partial int chipforge_diag_downsample_24k_kaiser127(
        float* src,
        nuint srcLen,
        uint srcSr,
        float* dst,
        nuint dstCap);

    [LibraryImport(LibName)]
    public static partial int chipforge_diag_slice_probe_wav(
        float* left,
        float* right,
        nuint numFrames,
        uint sampleRate,
        float startSec,
        float endSec,
        nuint numCols,
        NativeTimeSliceFrame* outFrames,
        nuint maxFrames,
        float* outTopErb,
        float* outMidErb,
        float* outMidLin,
        float* outWav24k,
        nuint maxWav24k,
        nuint* outWavLen);

    [LibraryImport(LibName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int chipforge_diag_slice_probe_sng(
        NativeTrackerPreviewSong* song,
        NativeDiagCaptureConfig* config,
        NativeTickAttribution* attrs,
        nuint attrLen,
        string? sf2Path,
        NativeMidiPreviewNote* notes,
        nuint numNotes,
        NativeMidiPreviewCtrl* ctrls,
        nuint numCtrls,
        float startSec,
        float endSec,
        nuint numCols,
        sbyte targetVoice,
        sbyte targetChannel,
        NativeTimeSliceFrame* outFrames,
        nuint maxFrames,
        float* outTopErb,
        float* outMidErb,
        float* outMidLin,
        float* outWav24k,
        nuint maxWav24k,
        nuint* outWavLen);

    [LibraryImport(LibName)]
    public static partial int chipforge_diag_render_reg_frames_stats(
        byte* regFrames,
        nuint numFrames,
        double frameHz,
        byte is6581,
        float* outSharpPcts,
        float* outPromPcts,
        float* outRoughPcts);

    [LibraryImport(LibName)]
    public static partial int chipforge_eval_quality_profile(
        float* candPtr,
        float* refPtr,
        nuint len,
        uint sampleRate,
        float gateSec,
        NativeQualityProfile* outProfile);
}

/// <summary>
/// Blittable time-resolved note quality profile matching Rust <c>NativeQualityProfile</c> (32 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 32)]
public struct NativeQualityProfile
{
    public float AttackSlopeErr;
    public float SustainDropoutFrac;
    public float ErbAttack;
    public float ErbEarlySustain;
    public float ErbLateSustain;
    public float ErbRelease;
    public float RoughnessExcess;
    public float DcDriftExcess;
}
