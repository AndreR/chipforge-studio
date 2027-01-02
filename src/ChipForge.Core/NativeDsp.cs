using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace ChipForge.Core;

[StructLayout(LayoutKind.Sequential)]
public unsafe struct NativeSidGenome
{
    public byte Ad;
    public byte Sr;
    public byte GateTimer;
    public byte FirstWave;
    public byte RoleCh;
    public byte HasVib;
    public byte VibDelay;
    public byte VibCmp;
    public byte VibShift;
    public byte WtLen;
    public sbyte WtLoop;
    public byte Pad0;
    public fixed byte WtWave[16];
    public fixed byte WtNote[16];
    public ushort PtInit;
    public byte PtAttTicks;
    public sbyte PtAttDelta;
    public byte PtLfoTicks;
    public byte PtLfoSpeed;
    public ushort Pad1;
    public float RingModRatio;
    public float MaxGateSec;
    public int DurRows;
    public byte PtLen;
    public sbyte PtLoop;
    public ushort Pad2;
    public fixed byte PtL[16];
    public fixed byte PtR[16];
    public float ModRatioEnd;
    public byte ModSweepTicks;
    public fixed byte Pad3[3];
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct NativeFilterSpec
{
    public byte FiltEnabled;
    public byte FiltMode;
    public byte FiltCutoff;
    public byte FiltRes;
    public byte FiltVoiceMask;
    public byte FiltEnvStart;
    public byte FiltEnvTicks;
    public sbyte FiltEnvStep;
    public sbyte FiltEnvDelta;
    public byte FiltLfoTicks;
    public byte FiltLfoSpeed;
    public byte FiltStage2Delay;
    public byte FiltStage2Mode;
    public byte FiltStage2Cutoff;
    public byte FiltStage2ResMask;
    public byte FtLen;
    public sbyte FtLoop;
    public fixed byte FtL[16];
    public fixed byte FtR[16];
}

[StructLayout(LayoutKind.Sequential)]
public struct NativeSf2MixLayer
{
    public int Bank;
    public int Prog;
    public float Gain;
    public int Transpose;
}

[StructLayout(LayoutKind.Sequential)]
public struct NativeNoteSample
{
    public int MidiPitch;
    public float GateSec;
    public float VelocityDyn;
}

[StructLayout(LayoutKind.Sequential)]
public struct NativeMidiPreviewNote
{
    public float StartSec;
    public float DurSec;
    public int Channel;
    public int Pitch;
    public int Vel;
    public int Prog;
}

/// <summary>
/// Channel controller / pitch-bend event of the SoundFont MIDI preview.
/// <see cref="Kind"/> 0 = control change (<see cref="Number"/> = controller, <see cref="Value"/> 0..127),
/// 1 = pitch bend (<see cref="Value"/> = raw 14-bit 0..16383).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct NativeMidiPreviewCtrl
{
    public const int KindControlChange = 0;
    public const int KindPitchBend = 1;

    public float TimeSec;
    public int Channel;
    public int Kind;
    public int Number;
    public int Value;
}

[StructLayout(LayoutKind.Sequential)]
public struct NativeSidSequenceNote
{
    public float StartSec;
    public float GateSec;
    public int MidiPitch;
    public float VelocityDyn;
    public int Channel;
    public int TierIndex;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct NativeSidSequenceTier
{
    public uint LayerOffset;
    public uint LayerCount;
    public byte VoicesPerChip;
    public byte TargetChip;
    public byte IsSameChip;
    public byte Pad;
}

[StructLayout(LayoutKind.Sequential)]
public struct NativeSidPreviewNote
{
    public float StartSec;
    public float DurSec;
    public int Pitch;
    public float DynVal;
    public NativeSidGenome Genome;
    public NativeFilterSpec Filter;
    public byte HasFilter;
}

[StructLayout(LayoutKind.Sequential)]
public struct NativeSidSynthPatch
{
    public NativeSidGenome Genome;
    public NativeFilterSpec Filter;
    public byte HasFilter;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct NativeTrackerPreviewRow
{
    public byte Note;
    public byte Inst;
    public byte Cmd;
    public byte Data;
}

[StructLayout(LayoutKind.Sequential)]
public struct NativeTrackerPreviewInst
{
    public byte Ad;
    public byte Sr;
    public byte GateTimer;
    public byte FirstWave;
    public byte VibDelay;
    public byte IsPerNoteFilter;
    public ushort Pad;
    public ushort WtPtr;
    public ushort PtPtr;
    public ushort FtPtr;
    public ushort StPtr;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct NativeTrackerPreviewSong
{
    public uint NumSids;
    public int Multispeed;
    public uint SampleRate;
    public ushort MutedVoiceMask;
    public byte IsNtsc;
    public byte Pad0;
    public byte* ChipIs6581;
    public nuint TotalRows;
    public double* RowTimes;
    public NativeTrackerPreviewRow* Rows;
    public NativeTrackerPreviewInst* Insts;
    public nuint NumInsts;
    public byte* WtL;
    public byte* WtR;
    public nuint WtLen;
    public byte* PtL;
    public byte* PtR;
    public nuint PtLen;
    public byte* FtL;
    public byte* FtR;
    public nuint FtLen;
    public byte* StL;
    public byte* StR;
    public nuint StLen;
}

[StructLayout(LayoutKind.Sequential)]
public struct NativeSearchOptions
{
    public uint StructSize;
    public byte MaxWtRows;
    public byte AllowWtLoop;
    public byte AllowNoiseChiffCrisp;
    public byte EnableCmdSetadSetsr;
    public byte EnableCmdPorta;
    public byte EnableWaveAlternation;
    public byte WildcardPct;
    public byte Restarts;
    public byte Population;
    public byte ParallelRestarts;
    public byte SweepCountsInBudget;
    public byte PolishPct;
    public byte EnableOnsetAlign;
    public byte EnableAnalyticalSeeds;
    public byte EnableCoordPolish;
    public byte EnableAaDecimation;
    public byte Enable48kPolish;
    /// <summary>0 = global Rayon work-stealing; 1 = inline single-thread per caller worker.</summary>
    public byte MaxInnerThreads;
    public byte EnableGreenfield;
    public byte UseNeuralSeeds;
    public float TargetLoss;
    public byte SkipCoarseSweep;

    public static unsafe NativeSearchOptions CreateDefault() => new()
    {
        StructSize = (uint)sizeof(NativeSearchOptions),
        MaxWtRows = 5,
        AllowWtLoop = 0,
        AllowNoiseChiffCrisp = 0,
        EnableCmdSetadSetsr = 0,
        EnableCmdPorta = 0,
        EnableWaveAlternation = 0,
        WildcardPct = 0,
        Restarts = 3,
        Population = 1,
        ParallelRestarts = 0,
        SweepCountsInBudget = 1,
        PolishPct = 25,
        EnableOnsetAlign = 0,
        EnableAnalyticalSeeds = 0,
        EnableCoordPolish = 0,
        EnableAaDecimation = 0,
        Enable48kPolish = 0,
        MaxInnerThreads = 0,
        EnableGreenfield = 1,
        UseNeuralSeeds = 1,
        TargetLoss = 0f,
        SkipCoarseSweep = 0,
    };
}

[StructLayout(LayoutKind.Sequential)]
public struct NativeInstrumentVariantsResult
{
    public byte HasFiltered1v;
    public byte Has2v;
    public byte Has3v;
    public byte Pad0;
    public float Dry1vLoss;
    public NativeSidGenome Filtered1vGenome;
    public NativeFilterSpec Filtered1vFilter;
    public float Filtered1vLoss;
    public NativeSidGenome V2Genome;
    public NativeFilterSpec V2Filter;
    public float V2Loss;
    public byte V2IsRingmod;
    public byte HasRmCand;
    public byte Pad1b;
    public byte Pad1c;
    public NativeSidGenome V3Genome;
    public NativeFilterSpec V3Filter;
    public float V3Loss;
    public NativeSidGenome RmCandGenome;
    public NativeFilterSpec RmCandFilter;
    public float RmCandLoss;
}

[StructLayout(LayoutKind.Sequential)]
public struct NativeCrossSidVariantsResult
{
    public byte HasCross2v;
    public byte HasCross3v;
    public ushort Pad0;
    public float Cross2vLoss;
    public NativeSidGenome Cross2vGenome0;
    public NativeSidGenome Cross2vGenome1;
    public NativeFilterSpec Cross2vFilter0;
    public NativeFilterSpec Cross2vFilter1;
    public float Cross3vLoss;
    public NativeSidGenome Cross3vGenome0;
    public NativeSidGenome Cross3vGenome1;
    public NativeSidGenome Cross3vGenome2;
    public NativeFilterSpec Cross3vFilter0;
    public NativeFilterSpec Cross3vFilter1;
    public NativeFilterSpec Cross3vFilter2;
    public float Cross2vDetuneCents0;
    public float Cross2vDetuneCents1;
    public float Cross3vDetuneCents0;
    public float Cross3vDetuneCents1;
    public float Cross3vDetuneCents2;
    public byte Cross2vLayerVol0;
    public byte Cross2vLayerVol1;
    public byte Cross3vLayerVol0;
    public byte Cross3vLayerVol1;
    public byte Cross3vLayerVol2;
    public byte PadVol0;
    public byte PadVol1;
    public byte PadVol2;
}

[StructLayout(LayoutKind.Sequential)]
public struct NativeDrum2SidResult
{
    public NativeSidGenome G1;
    public NativeFilterSpec F1;
    public float Loss1v;
    public byte Has2sid;
    public byte Vol2;
    public ushort Pad0;
    public NativeSidGenome G2;
    public NativeFilterSpec F2;
    public float Loss2sid;
    public float Detune2Cents;
}

[StructLayout(LayoutKind.Sequential)]
public struct NativeDrum3SidResult
{
    public NativeSidGenome G1;
    public NativeFilterSpec F1;
    public NativeSidGenome G2;
    public NativeFilterSpec F2;
    public NativeSidGenome G3;
    public NativeFilterSpec F3;
    public float Detune1Cents;
    public float Detune2Cents;
    public float Detune3Cents;
    public float Loss2sid;
    public float Loss3sid;
    public byte Vol1;
    public byte Vol2;
    public byte Vol3;
    public byte Has3sid;
}

public static unsafe partial class NativeDsp
{
    private const string LibName = "chipforge_dsp";
    public static string ActiveSimdProfile { get; }

    static NativeDsp()
    {
        string? overridePath = Environment.GetEnvironmentVariable("CHIPFORGE_DSP_PATH");
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
        {
            ActiveSimdProfile = $"Override({Path.GetFileName(overridePath)})";
            RegisterDllPath(overridePath);
            return;
        }

        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            ActiveSimdProfile = RuntimeInformation.ProcessArchitecture.ToString();
            return;
        }

        // 1. Local -C target-cpu=native build (only present when explicitly built locally)
        string nativePath = Path.Combine(AppContext.BaseDirectory, VariantFileName("native"));
        if (File.Exists(nativePath))
        {
            ActiveSimdProfile = "Native";
            RegisterDllPath(nativePath);
            return;
        }

        // 2. Generic x86-64-v4 (AVX-512)
        string v4Path = Path.Combine(AppContext.BaseDirectory, VariantFileName("v4"));
        if (IsX86_64V4Supported() && File.Exists(v4Path))
        {
            ActiveSimdProfile = "x86-64-v4 (AVX-512)";
            RegisterDllPath(v4Path);
            return;
        }

        // 3. AMD Zen 3+ tuned build (safe on AuthenticAMD Family >= 0x19)
        string zen3Path = Path.Combine(AppContext.BaseDirectory, VariantFileName("zen3"));
        if (IsAmdZen3OrNewer() && File.Exists(zen3Path))
        {
            ActiveSimdProfile = "Zen3";
            RegisterDllPath(zen3Path);
            return;
        }

        // 4. Generic x86-64-v3 (AVX2 + FMA + BMI1/2 + LZCNT)
        string v3Path = Path.Combine(AppContext.BaseDirectory, VariantFileName("v3"));
        if (IsX86_64V3Supported() && File.Exists(v3Path))
        {
            ActiveSimdProfile = "x86-64-v3 (AVX2+FMA)";
            RegisterDllPath(v3Path);
            return;
        }

        // 5. Legacy AVX2+FMA alias (target/release_avx2 -> chipforge_dsp_avx2.dll)
        string avx2Path = Path.Combine(AppContext.BaseDirectory, VariantFileName("avx2"));
        if (Avx2.IsSupported && Fma.IsSupported && File.Exists(avx2Path))
        {
            ActiveSimdProfile = "AVX2+FMA";
            RegisterDllPath(avx2Path);
            return;
        }

        ActiveSimdProfile = "SSE2";
    }

    private static void RegisterDllPath(string fullPath)
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeDsp).Assembly, (name, _, _) =>
        {
            if (name == LibName && NativeLibrary.TryLoad(fullPath, out nint handle))
                return handle;
            return IntPtr.Zero;
        });
    }

    private static string VariantFileName(string suffix)
    {
        if (OperatingSystem.IsWindows())
            return $"chipforge_dsp_{suffix}.dll";
        if (OperatingSystem.IsLinux())
            return $"libchipforge_dsp_{suffix}.so";
        if (OperatingSystem.IsMacOS())
            return $"libchipforge_dsp_{suffix}.dylib";
        return $"chipforge_dsp_{suffix}.dll";
    }

    private static bool IsX86_64V3Supported() =>
        Avx2.IsSupported
        && Fma.IsSupported
        && Bmi1.IsSupported
        && Bmi2.IsSupported
        && Lzcnt.IsSupported
        && Popcnt.IsSupported;

    private static bool IsX86_64V4Supported() =>
        IsX86_64V3Supported()
        && Avx512F.IsSupported
        && Avx512F.VL.IsSupported
        && Avx512BW.IsSupported
        && Avx512BW.VL.IsSupported
        && Avx512CD.IsSupported
        && Avx512DQ.IsSupported
        && Avx512DQ.VL.IsSupported;

    private static bool IsAmdZen3OrNewer()
    {
        if (!X86Base.IsSupported || !IsX86_64V3Supported())
            return false;

        var (maxLeaf, ebx, ecx, edx) = X86Base.CpuId(0, 0);
        if (ebx != 0x68747541 || edx != 0x69746E65 || ecx != 0x444D4163 || maxLeaf < 1)
            return false;

        var (eax1, _, _, _) = X86Base.CpuId(1, 0);
        int baseFamily = (eax1 >> 8) & 0x0F;
        int extFamily = (eax1 >> 20) & 0xFF;
        int family = baseFamily == 0x0F ? baseFamily + extFamily : baseFamily;

        return family >= 0x19;
    }

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint chipforge_dsp_version();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint chipforge_synth_genome(
        in NativeSidGenome genome,
        in NativeFilterSpec filter,
        int midiPitch,
        float gateSec,
        float velocityDyn,
        int voicesMode,
        uint sampleRate,
        byte is6581,
        int multispeed,
        byte trimTestF0,
        float* outBuf,
        nuint outLen,
        out float outEnvPeak);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint chipforge_synth_genome_exact(
        in NativeSidGenome genome,
        in NativeFilterSpec filter,
        int midiPitch,
        float gateSec,
        float totalSec,
        float velocityDyn,
        int voicesMode,
        uint sampleRate,
        byte is6581,
        int multispeed,
        byte enableAaDecimation,
        byte trimTestF0,
        float* outBuf,
        nuint outLen,
        out float outEnvPeak);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint chipforge_synth_genome_raw(
        in NativeSidGenome genome,
        in NativeFilterSpec filter,
        int midiPitch,
        float gateSec,
        float velocityDyn,
        int voicesMode,
        uint sampleRate,
        byte is6581,
        int multispeed,
        byte trimTestF0,
        float* outBuf,
        nuint outLen,
        out float outEnvPeak);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern float chipforge_eval_loss_ex(
        float** refWavs,
        nuint* refLens,
        NativeNoteSample* samples,
        nuint numSamples,
        in NativeSidGenome genome,
        in NativeFilterSpec filter,
        uint sampleRate,
        byte is6581,
        int multispeed,
        int voicesMode,
        float brightness,
        byte enableAaDecimation,
        byte enableOnsetAlign);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_eval_genome_loss_batch_ex(
        float** refsPtrs,
        nuint* refsLens,
        NativeNoteSample* samples,
        nuint sampleCount,
        NativeSidGenome* genomes,
        NativeFilterSpec* filters,
        nuint pairCount,
        uint sampleRate,
        byte is6581,
        int multispeed,
        int voicesMode,
        float brightness,
        byte enableAaDecimation,
        byte enableOnsetAlign,
        float* outLosses);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern float chipforge_eval_cross_sid_loss_ex(
        float** refWavs,
        nuint* refLens,
        NativeNoteSample* samples,
        nuint numSamples,
        NativeSidGenome* genomes,
        NativeFilterSpec* filters,
        float* detunesCents,
        byte* layerVols,
        nuint numLayers,
        uint sampleRate,
        byte is6581,
        int multispeed,
        int voicesMode,
        float brightness,
        byte enableAaDecimation,
        byte enableOnsetAlign);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern float chipforge_eval_drum_loss_ex(
        float* refWav,
        nuint refLen,
        in NativeNoteSample sample,
        NativeSidGenome* genomes,
        NativeFilterSpec* filters,
        float* detunesCents,
        byte* layerVols,
        nuint numLayers,
        uint sampleRate,
        byte is6581,
        int multispeed,
        byte enableAaDecimation);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_optimize_instrument(
        float** refWavs,
        nuint* refLens,
        NativeNoteSample* samples,
        nuint numSamples,
        in NativeSidGenome seedGenome,
        in NativeFilterSpec sectionFilter,
        uint iterations,
        ulong taskSeed,
        int voicesMode,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness,
        out NativeSidGenome outBestGenome,
        out float outInitLoss,
        out float outBestLoss);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_optimize_instrument_ex(
        float** refWavs,
        nuint* refLens,
        NativeNoteSample* samples,
        nuint numSamples,
        in NativeSidGenome seedGenome,
        in NativeFilterSpec sectionFilter,
        uint iterations,
        ulong taskSeed,
        int voicesMode,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness,
        out NativeSidGenome outBestGenome,
        out float outInitLoss,
        out float outBestLoss,
        in NativeSearchOptions opts);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_optimize_instrument_multi_seed_ex(
        float** refWavs,
        nuint* refLens,
        NativeNoteSample* samples,
        nuint numSamples,
        NativeSidGenome* seedGenomes,
        nuint numSeeds,
        NativeFilterSpec* sectionFilter,
        uint iterations,
        ulong taskSeed,
        int voicesMode,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness,
        in NativeSearchOptions opts,
        out NativeSidGenome outBestGenome,
        out float outInitLoss,
        out float outBestLoss,
        NativeSidGenome* outCompact2Genome,
        float* outCompact2Loss,
        NativeSidGenome* outCompact4Genome,
        float* outCompact4Loss);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_optimize_instrument_multi_seed_pairs_ex(
        float** refWavs,
        nuint* refLens,
        NativeNoteSample* samples,
        nuint numSamples,
        NativeSidGenome* seedGenomes,
        NativeFilterSpec* seedFilters,
        nuint numSeeds,
        uint iterations,
        ulong taskSeed,
        int voicesMode,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness,
        in NativeSearchOptions opts,
        out NativeSidGenome outBestGenome,
        out NativeFilterSpec outBestFilter,
        out float outBestLoss);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_polish_ringmod_seeds_ex(
        float** refWavs,
        nuint* refLens,
        NativeNoteSample* samples,
        nuint numSamples,
        NativeSidGenome* seedGenomes,
        NativeFilterSpec* seedFilters,
        nuint numSeeds,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness,
        in NativeSearchOptions opts,
        out NativeSidGenome outBestGenome,
        out NativeFilterSpec outBestFilter,
        out float outBestLoss);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_eval_cross_matrix_batch_ex(
        float** targetRefWavs,
        nuint* targetRefLens,
        NativeNoteSample* targetSamples,
        nuint* targetNumSamples,
        float* targetBrightness,
        nuint numTargets,
        byte* tierLayerCounts,
        NativeSidGenome* tierGenomes,
        NativeFilterSpec* tierFilters,
        float* tierDetunesCents,
        byte* tierLayerVols,
        int* tierVoicesModes,
        nuint numTiers,
        uint sampleRate,
        byte is6581,
        int multispeed,
        byte enableAaDecimation,
        byte enableOnsetAlign,
        float* outLosses);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_eval_filter_grid(
        float** refWavs,
        nuint* refLens,
        NativeNoteSample* samples,
        nuint numSamples,
        NativeSidGenome* genomes,
        nuint numGenomes,
        NativeFilterSpec* filters,
        nuint numFilters,
        uint sampleRate,
        byte is6581,
        int multispeed,
        int voicesMode,
        float brightness,
        float* outLosses);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_refine_instrument_variants_ex(
        float** refWavs,
        nuint* refLens,
        NativeNoteSample* samples,
        nuint numSamples,
        in NativeSidGenome dryWinner,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness,
        in NativeSearchOptions opts,
        out NativeInstrumentVariantsResult outResult);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_refine_filtered_1v_ex(
        in NativeSidGenome baseG1,
        float** refWavPtrs,
        nuint* refWavLens,
        NativeNoteSample* samples,
        nuint numSamples,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness,
        in NativeSearchOptions opts,
        out NativeSidGenome outFiltGenome,
        out NativeFilterSpec outFiltSpec,
        out float outFiltLoss,
        out byte outHasFiltered);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_refine_cross_sid_mod_variants_ex(
        in NativeCrossSidVariantsResult inCross,
        float base1vLoss,
        in NativeSidGenome rm2vGenome,
        in NativeFilterSpec rm2vFilter,
        float rm2vLoss,
        float** refWavPtrs,
        nuint* refWavLens,
        NativeNoteSample* samples,
        nuint numSamples,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness,
        in NativeSearchOptions opts,
        out NativeCrossSidVariantsResult outRes);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_optimize_melodic_same_chip_ex(
        in NativeCrossSidVariantsResult inCross,
        float base1vLoss,
        byte hasRm2v,
        in NativeSidGenome rm2vGenome,
        in NativeFilterSpec rm2vFilter,
        float rm2vLoss,
        float** refWavPtrs,
        nuint* refWavLens,
        NativeNoteSample* samples,
        nuint numSamples,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness,
        in NativeSearchOptions opts,
        out NativeCrossSidVariantsResult outRes);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_refine_cross_sid_variants_with_buckets_ex(
        in NativeSidGenome baseG1,
        in NativeFilterSpec baseF1,
        float** refWavs,
        nuint* refLens,
        NativeNoteSample* samples,
        nuint numSamples,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness,
        in NativeSearchOptions opts,
        NativeSidGenome* extra1vGenomes,
        NativeFilterSpec* extra1vFilters,
        nuint extra1vCount,
        NativeDiscoverMultiHit* extraMultiHits,
        nuint extraMultiCount,
        out NativeCrossSidVariantsResult outResult);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte chipforge_cuda_available();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void chipforge_set_worker_slot(int slot);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void chipforge_set_active_workers_hint(nuint workers);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern ulong chipforge_get_worker_subprogress(int slot);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_get_worker_detail(
        int slot,
        out ulong outStepTemp,
        float* outTopLosses,
        int maxLosses);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint chipforge_render_cross_sid_note_exact(
        NativeSidGenome* genomes,
        NativeFilterSpec* filters,
        float* detuneCents,
        byte* layerVol,
        nuint numLayers,
        int midiPitch,
        float gateSec,
        float totalSec,
        float velocityDyn,
        uint sampleRate,
        byte is6581,
        int multispeed,
        byte enableAaDecimation,
        float* outBuf,
        nuint outLen);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint chipforge_render_cross_sid_note_stereo(
        NativeSidGenome* genomes,
        NativeFilterSpec* filters,
        float* detuneCents,
        byte* layerVol,
        nuint numLayers,
        int midiPitch,
        float gateSec,
        float velocityDyn,
        uint sampleRate,
        byte is6581,
        int multispeed,
        byte enableAaDecimation,
        float* outBuf,
        nuint outLen);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint chipforge_render_sidfont_sequence_stereo(
        NativeSidSequenceTier* tiers,
        nuint nTiers,
        NativeSidGenome* layerGenomes,
        NativeFilterSpec* layerFilters,
        float* layerDetuneCents,
        byte* layerVols,
        nuint nLayers,
        NativeSidSequenceNote* notes,
        nuint nNotes,
        float totalSec,
        byte is6581,
        int multispeed,
        byte enableAaDecimation,
        uint sampleRate,
        float* outInterleavedStereo,
        nuint outFrames);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint chipforge_render_and_play_sidfont_sequence(
        NativeSidSequenceTier* tiers,
        nuint nTiers,
        NativeSidGenome* layerGenomes,
        NativeFilterSpec* layerFilters,
        float* layerDetuneCents,
        byte* layerVols,
        nuint nLayers,
        NativeSidSequenceNote* notes,
        nuint nNotes,
        float totalSec,
        byte is6581,
        int multispeed,
        byte enableAaDecimation,
        uint sampleRate,
        byte viceStereoMode);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_optimize_drum_ex(
        float* refWav,
        nuint refLen,
        in NativeNoteSample sample,
        in NativeSidGenome seedGenome,
        uint iterations,
        ulong taskSeed,
        uint sampleRate,
        byte is6581,
        int multispeed,
        byte enableFilter,
        out NativeSidGenome outGenome,
        out NativeFilterSpec outFilter,
        out float outInitLoss,
        out float outBestLoss);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_optimize_drum_2sid_ex(
        float* refWav,
        nuint refLen,
        in NativeNoteSample sample,
        in NativeSidGenome seedGenome,
        uint iterations,
        ulong taskSeed,
        uint sampleRate,
        byte is6581,
        int multispeed,
        out NativeDrum2SidResult outResult);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_optimize_drum_all_tiers_ex(
        float* refWav,
        nuint refLen,
        float gateSec,
        int midiPitch,
        uint sampleRate,
        byte is6581,
        int multispeed,
        uint iterations,
        ulong taskSeed,
        byte enableCrossSid,
        byte enableSameChipMv,
        byte enable3sid,
        NativeSidGenome* seedGenome,
        NativeSidGenome* outDryGenome,
        float* outDryLoss,
        NativeDrum2SidResult* out2sidRes,
        NativeDrum2SidResult* outSameChipRes,
        NativeDrum3SidResult* outSameChip3vRes,
        NativeDrum3SidResult* out3sidRes);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_refine_legato_retrigger(
        float* refWav,
        nuint refLen,
        in NativeNoteSample sample,
        in NativeSidGenome genome,
        in NativeFilterSpec filter,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness,
        out NativeSidGenome outGenome);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint chipforge_render_sf2_probe(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? sf2Path,
        int* progs,
        nuint numProgs,
        int midiPitch,
        float gateSec,
        float totalSec,
        uint sampleRate,
        byte isPerc,
        float* outBuf,
        nuint outLen);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint chipforge_render_sf2_probe_vel(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? sf2Path,
        int* progs,
        nuint numProgs,
        int midiPitch,
        float gateSec,
        float totalSec,
        uint sampleRate,
        byte isPerc,
        byte velocity,
        float* outBuf,
        nuint outLen);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint chipforge_render_sf2_probe_raw(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? sf2Path,
        int* progs,
        nuint numProgs,
        int midiPitch,
        float gateSec,
        float totalSec,
        uint sampleRate,
        byte isPerc,
        byte velocity,
        byte cc7,
        byte cc11,
        float* outBuf,
        nuint outLen);

    /// <summary>
    /// Renders a normalized SF2 probe for the given GM program(s), MIDI pitch, gate/total durations, and velocity.
    /// </summary>
    public static float[] RenderSf2Probe(
        string sf2,
        int[] progs,
        int pitch,
        float gateSec,
        float totalSec,
        uint sampleRate,
        bool isPerc,
        int velocity = 96)
    {
        if (string.IsNullOrWhiteSpace(sf2) || !File.Exists(sf2))
            throw new FileNotFoundException($"SoundFont file not found: '{sf2}'", sf2);

        int[] safeProgs = progs.Length > 0 ? progs : [0];
        nuint numProgs = (nuint)progs.Length;
        byte percFlag = isPerc ? (byte)1 : (byte)0;
        byte velClamped = (byte)Math.Clamp(velocity, 1, 127);

        int estCap = Math.Max(256, (int)Math.Ceiling(Math.Max(totalSec, gateSec) * sampleRate) + 128);
        var buf = new float[estCap];
        fixed (int* pProgs = safeProgs)
        {
            nuint written;
            fixed (float* pBuf = buf)
            {
                written = chipforge_render_sf2_probe_vel(
                    sf2, pProgs, numProgs, pitch, gateSec, totalSec, sampleRate, percFlag, velClamped, pBuf, (nuint)buf.Length);
            }
            if (written > (nuint)buf.Length)
            {
                buf = new float[(int)written];
                fixed (float* pBuf2 = buf)
                {
                    written = chipforge_render_sf2_probe_vel(
                        sf2, pProgs, numProgs, pitch, gateSec, totalSec, sampleRate, percFlag, velClamped, pBuf2, (nuint)buf.Length);
                }
            }
            int actual = Math.Clamp((int)written, 0, buf.Length);
            return actual == buf.Length ? buf : buf[..actual];
        }
    }

    /// <summary>
    /// Renders an unnormalized SF2 probe with explicit velocity, CC7, and CC11 so song-level
    /// loudness calibration sees real SoundFont preset gain + MIDI channel volume/expression.
    /// Returns an empty array if native DSP or SF2 is unavailable.
    /// </summary>
    public static float[] RenderSf2ProbeRaw(
        string? sf2Path,
        ReadOnlySpan<int> progs,
        int midiPitch,
        float gateSec,
        float totalSec,
        uint sampleRate,
        bool isPerc,
        int velocity,
        int cc7 = 100,
        int cc11 = 127)
    {
        if (!IsAvailable() || string.IsNullOrWhiteSpace(sf2Path))
            return [];
        byte velB = (byte)Math.Clamp(velocity, 1, 127);
        byte cc7B = (byte)Math.Clamp(cc7, 0, 127);
        byte cc11B = (byte)Math.Clamp(cc11, 0, 127);
        byte percB = isPerc ? (byte)1 : (byte)0;
        fixed (int* pProgs = progs)
        {
            nuint req = chipforge_render_sf2_probe_raw(
                sf2Path, pProgs, (nuint)progs.Length, midiPitch, gateSec, totalSec, sampleRate, percB, velB, cc7B, cc11B, null, 0);
            if (req == 0)
                return [];
            var buf = new float[(int)req];
            fixed (float* pOut = buf)
            {
                nuint written = chipforge_render_sf2_probe_raw(
                    sf2Path, pProgs, (nuint)progs.Length, midiPitch, gateSec, totalSec, sampleRate, percB, velB, cc7B, cc11B, pOut, req);
                if (written == 0)
                    return [];
                return (int)written == buf.Length ? buf : buf[..(int)written];
            }
        }
    }

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint chipforge_render_sf2_combo_probe(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? sf2Path,
        NativeSf2MixLayer* layers,
        nuint numLayers,
        int midiPitch,
        float gateSec,
        float totalSec,
        uint sampleRate,
        byte velocity,
        float* outBuf,
        nuint outLen);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte chipforge_apply_filter_keytrack(
        byte cutoff,
        int midiPitch,
        byte filtRes,
        byte is6581);

    public static byte ApplyFilterKeytrack(byte cutoff, int midiPitch, byte filtRes, bool is6581) =>
        chipforge_apply_filter_keytrack(cutoff, midiPitch, filtRes, is6581 ? (byte)1 : (byte)0);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern ulong chipforge_get_sf2_drum_note_hash(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? sf2Path,
        int kitProg,
        int midiNote);

    public static ulong GetSf2DrumNoteHash(string? sf2Path, int kitProg, int midiNote)
    {
        if (!IsAvailable() || string.IsNullOrWhiteSpace(sf2Path) || kitProg is < 0 or > 127 || midiNote is < 0 or > 127)
            return 0;
        return chipforge_get_sf2_drum_note_hash(sf2Path, kitProg, midiNote);
    }

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_get_sf2_program_keyrange(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? sf2Path,
        int gmProgram,
        out int minKey,
        out int maxKey);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint chipforge_audio_load_midi_preview(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? sf2Path,
        NativeMidiPreviewNote* notes,
        nuint numNotes,
        NativeMidiPreviewCtrl* ctrls,
        nuint numCtrls,
        uint sampleRate);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint chipforge_audio_load_sid_preview_chips_progressive(
        NativeTrackerPreviewSong* song);

    /// <summary>
    /// Pins managed tracker-row, instrument, timing, and GT2 table spans and loads them into the
    /// progressive multi-chip <c>StatefulSidChip</c> audio player.
    /// </summary>
    public static ulong LoadSidPreviewChipsProgressive(
        uint numSids,
        int multispeed,
        uint sampleRate,
        ushort mutedVoiceMask,
        ReadOnlySpan<byte> chipIs6581,
        int totalRows,
        ReadOnlySpan<double> rowTimes,
        ReadOnlySpan<NativeTrackerPreviewRow> rows,
        ReadOnlySpan<NativeTrackerPreviewInst> insts,
        ReadOnlySpan<byte> wtL,
        ReadOnlySpan<byte> wtR,
        ReadOnlySpan<byte> ptL,
        ReadOnlySpan<byte> ptR,
        ReadOnlySpan<byte> ftL,
        ReadOnlySpan<byte> ftR,
        ReadOnlySpan<byte> stL,
        ReadOnlySpan<byte> stR,
        bool isNtsc = false)
    {
        uint clampedSids = Math.Clamp(numSids, 1u, 3u);
        int numVoices = (int)clampedSids * 3;
        if (totalRows <= 0)
            return 0;
        if (chipIs6581.Length < (int)clampedSids)
            throw new ArgumentException($"chipIs6581 length ({chipIs6581.Length}) must be >= {clampedSids}.", nameof(chipIs6581));
        if (rowTimes.Length < totalRows + 1)
            throw new ArgumentException($"rowTimes length ({rowTimes.Length}) must be >= totalRows + 1 ({totalRows + 1}).", nameof(rowTimes));
        if (rows.Length < numVoices * totalRows)
            throw new ArgumentException($"rows length ({rows.Length}) must be >= {numVoices * totalRows}.", nameof(rows));

        nuint wtLen = (nuint)Math.Min(wtL.Length, wtR.Length);
        nuint ptLen = (nuint)Math.Min(ptL.Length, ptR.Length);
        nuint ftLen = (nuint)Math.Min(ftL.Length, ftR.Length);
        nuint stLen = (nuint)Math.Min(stL.Length, stR.Length);

        fixed (byte* pChip6581 = chipIs6581)
        fixed (double* pRowTimes = rowTimes)
        fixed (NativeTrackerPreviewRow* pRows = rows)
        fixed (NativeTrackerPreviewInst* pInsts = insts)
        fixed (byte* pWtL = wtL)
        fixed (byte* pWtR = wtR)
        fixed (byte* pPtL = ptL)
        fixed (byte* pPtR = ptR)
        fixed (byte* pFtL = ftL)
        fixed (byte* pFtR = ftR)
        fixed (byte* pStL = stL)
        fixed (byte* pStR = stR)
        {
            var song = new NativeTrackerPreviewSong
            {
                NumSids = clampedSids,
                Multispeed = multispeed,
                SampleRate = sampleRate,
                MutedVoiceMask = mutedVoiceMask,
                IsNtsc = (byte)(isNtsc ? 1 : 0),
                Pad0 = 0,
                ChipIs6581 = pChip6581,
                TotalRows = (nuint)totalRows,
                RowTimes = pRowTimes,
                Rows = pRows,
                Insts = pInsts,
                NumInsts = (nuint)insts.Length,
                WtL = wtLen > 0 ? pWtL : null,
                WtR = wtLen > 0 ? pWtR : null,
                WtLen = wtLen,
                PtL = ptLen > 0 ? pPtL : null,
                PtR = ptLen > 0 ? pPtR : null,
                PtLen = ptLen,
                FtL = ftLen > 0 ? pFtL : null,
                FtR = ftLen > 0 ? pFtR : null,
                FtLen = ftLen,
                StL = stLen > 0 ? pStL : null,
                StR = stLen > 0 ? pStR : null,
                StLen = stLen,
            };
            return (ulong)chipforge_audio_load_sid_preview_chips_progressive(&song);
        }
    }

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint chipforge_audio_buffered_frames();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte chipforge_audio_get_voice_scope(
        uint voiceIdx,
        float* outScope,
        nuint scopeLen);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_audio_get_voice_ctrl(uint voiceIdx);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte chipforge_audio_get_chip_scope(
        uint chipIdx,
        float* outScope,
        nuint scopeLen);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte chipforge_audio_get_voice_scope_at(
        uint voiceIdx,
        nuint framePos,
        float* outScope,
        nuint scopeLen);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_audio_get_voice_ctrl_at(uint voiceIdx, nuint framePos);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte chipforge_audio_get_chip_scope_at(
        uint chipIdx,
        nuint framePos,
        float* outScope,
        nuint scopeLen);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_audio_get_chip_regs(
        uint chipIdx,
        byte* outRegs,
        uint len);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_audio_get_chip_regs_at(
        nuint frameIdx,
        uint chipIdx,
        byte* outRegs,
        uint len);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void chipforge_audio_set_vice_stereo(byte mode);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void chipforge_audio_set_live_voice_mute_mask(ushort mask);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern unsafe nuint chipforge_audio_load_stereo_pcm(
        float* pcm,
        nuint frames,
        uint sampleRate);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern unsafe void chipforge_audio_live_notes_on(
        NativeSidPreviewNote* notes,
        ushort* instIds,
        nuint count,
        int keyPitch,
        float velocity,
        byte is6581,
        int multispeed,
        float autoReleaseSec);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void chipforge_audio_live_update_params(
        ushort instId,
        in NativeSidSynthPatch patch);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern unsafe void chipforge_audio_live_set_speed_table(
        byte* stL,
        byte* stR,
        nuint len);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void chipforge_audio_live_note_off(int pitch);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void chipforge_audio_live_all_notes_off();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte chipforge_audio_play();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void chipforge_audio_pause();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void chipforge_audio_stop();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void chipforge_audio_seek(nuint frameIndex);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void chipforge_audio_status(
        out nuint outFrame,
        out nuint outTotalFrames,
        out uint outSampleRate,
        out byte outIsPlaying,
        out nuint outBufferedFrames,
        out byte outIsRendering);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void chipforge_audio_get_scope(
        float* outScope,
        nuint scopeLen,
        float* outBins,
        nuint numBins);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void chipforge_audio_get_scope_at(
        nuint framePos,
        float* outScope,
        nuint scopeLen,
        float* outBins,
        nuint numBins);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void chipforge_audio_set_loop(nuint startFrame, nuint endFrame);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void chipforge_audio_set_speed(uint speedPct);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void chipforge_audio_set_gain_db(float gainDb);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte chipforge_audio_export_wav(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte chipforge_audio_export_wav_normalized(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        float gainDb);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte chipforge_analyze_sng_loudness(
        byte* bytes,
        nuint len,
        nuint subtune,
        byte chipIs6581Mask,
        int multispeedOverride,
        int ntscOverride,
        byte stereoMode,
        NativeLoudnessReport* outReport);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte chipforge_analyze_sid_loudness(
        byte* bytes,
        nuint len,
        nuint subtune,
        byte chipIs6581Mask,
        int ntscOverride,
        byte stereoMode,
        double durationSec,
        NativeLoudnessReport* outReport);

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeSidFileInfo
    {
        public byte Format;
        public byte Version;
        public byte NumSids;
        public byte Clock;
        public fixed byte SidModels[3];
        public byte EndKind;
        public ushort Songs;
        public ushort StartSong;
        public ushort ActiveSubtune;
        public ushort Pad0;
        public fixed ushort SidAddresses[3];
        public ushort Pad1;
        public ushort LoadAddr;
        public ushort InitAddr;
        public ushort PlayAddr;
        public ushort Pad2;
        public uint SpeedFlags;
        public uint PadDur;
        public double DurationSec;
        public double LoopStartSec;
        public double LoopEndSec;
        public fixed byte Md5[33];
        public fixed byte Pad3[7];
    }

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern byte chipforge_sid_inspect(
        byte* bytes,
        nuint len,
        int subtune,
        int ntscOverride,
        double maxScanSec,
        NativeSidFileInfo* outInfo,
        byte* titleBuf,
        nuint titleCap,
        byte* authorBuf,
        nuint authorCap,
        byte* releasedBuf,
        nuint releasedCap);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint chipforge_audio_load_sid_progressive(
        byte* bytes,
        nuint len,
        int subtune,
        int chipIs6581Mask,
        int ntscOverride,
        byte stereoMode,
        double durationSec,
        uint sampleRate);

    /// <summary>
    /// Parses a PSID/RSID byte buffer and runs a fast CPU-only structure/duration scan for <paramref name="subtune"/>.
    /// Returns <c>null</c> if the native DSP is unavailable or the file is unsupported/corrupt.
    /// </summary>
    public static SidFileSpec? InspectSidFile(
        string filePath,
        ReadOnlySpan<byte> bytes,
        int? subtune = null,
        bool? ntscOverride = null,
        double maxScanSec = 240.0)
    {
        if (bytes.IsEmpty || !IsAvailable())
            return null;
        int subArg = subtune ?? -1;
        int ntscArg = ntscOverride switch { false => 0, true => 1, null => -1 };
        byte[] titleBuf = new byte[128];
        byte[] authorBuf = new byte[128];
        byte[] releasedBuf = new byte[128];
        NativeSidFileInfo info;
        byte ok;
        fixed (byte* pBytes = bytes)
        fixed (byte* pTitle = titleBuf)
        fixed (byte* pAuthor = authorBuf)
        fixed (byte* pReleased = releasedBuf)
        {
            ok = chipforge_sid_inspect(
                pBytes,
                (nuint)bytes.Length,
                subArg,
                ntscArg,
                maxScanSec,
                &info,
                pTitle,
                (nuint)titleBuf.Length,
                pAuthor,
                (nuint)authorBuf.Length,
                pReleased,
                (nuint)releasedBuf.Length);
        }
        if (ok == 0)
            return null;

        static string ReadUtf8Z(byte[] buf)
        {
            int end = Array.IndexOf(buf, (byte)0);
            if (end < 0) end = buf.Length;
            return System.Text.Encoding.UTF8.GetString(buf, 0, end).Trim();
        }

        byte[] md5Bytes = new byte[32];
        for (int i = 0; i < 32; i++)
            md5Bytes[i] = info.Md5[i];
        int md5Len = Array.IndexOf(md5Bytes, (byte)0);
        if (md5Len < 0) md5Len = 32;

        return new SidFileSpec
        {
            Path = filePath,
            Format = info.Format == 1 ? "RSID" : "PSID",
            Version = info.Version,
            Title = ReadUtf8Z(titleBuf),
            Author = ReadUtf8Z(authorBuf),
            Released = ReadUtf8Z(releasedBuf),
            Md5 = System.Text.Encoding.ASCII.GetString(md5Bytes, 0, md5Len),
            NumSids = Math.Clamp((int)info.NumSids, 1, 3),
            SidModels = [info.SidModels[0], info.SidModels[1], info.SidModels[2]],
            SidAddresses = [info.SidAddresses[0], info.SidAddresses[1], info.SidAddresses[2]],
            Clock = info.Clock,
            SubtuneCount = Math.Max(1, (int)info.Songs),
            StartSubtune = Math.Max(0, info.StartSong - 1),
            ActiveSubtune = Math.Clamp((int)info.ActiveSubtune, 0, Math.Max(0, (int)info.Songs - 1)),
            EndKind = info.EndKind,
            DurationSec = double.IsFinite(info.DurationSec) && info.DurationSec > 0.0 ? info.DurationSec : 180.0,
            LoopStartSec = double.IsFinite(info.LoopStartSec) && info.LoopStartSec >= 0.0 ? info.LoopStartSec : 0.0,
            LoopEndSec = double.IsFinite(info.LoopEndSec) && info.LoopEndSec >= 0.0 ? info.LoopEndSec : 0.0,
        };
    }

    public static ulong LoadSidFileProgressive(
        ReadOnlySpan<byte> bytes,
        int subtune,
        int chipIs6581Mask,
        int ntscOverride,
        byte stereoMode,
        double durationSec,
        uint sampleRate)
    {
        if (bytes.IsEmpty || !IsAvailable())
            return 0;
        fixed (byte* pBytes = bytes)
        {
            return chipforge_audio_load_sid_progressive(
                pBytes,
                (nuint)bytes.Length,
                subtune,
                chipIs6581Mask,
                ntscOverride,
                stereoMode,
                durationSec,
                sampleRate);
        }
    }

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int chipforge_load_neural_seed_model(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        byte maxSeeds);

    public static bool TryLoadNeuralSeedModel(string path, byte maxSeeds = 24)
    {
        try
        {
            return !string.IsNullOrEmpty(path) && chipforge_load_neural_seed_model(path, maxSeeds) > 0;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    public static bool IsAvailable()
    {
        try
        {
            return chipforge_dsp_version() >= 1;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    /// <summary>Pins a list of managed float[] waveforms for native FFI calls and frees all handles on Dispose.</summary>
    public sealed class PinnedWaveBatch : IDisposable
    {
        private readonly GCHandle[] _handles;
        public float*[] Ptrs { get; }
        public nuint[] Lens { get; }
        public int Count => _handles.Length;

        public PinnedWaveBatch(IReadOnlyList<float[]> wavs)
        {
            ArgumentNullException.ThrowIfNull(wavs);
            int n = wavs.Count;
            _handles = new GCHandle[n];
            Ptrs = new float*[n];
            Lens = new nuint[n];
            try
            {
                for (int i = 0; i < n; i++)
                {
                    _handles[i] = GCHandle.Alloc(wavs[i], GCHandleType.Pinned);
                    Ptrs[i] = (float*)_handles[i].AddrOfPinnedObject();
                    Lens[i] = (nuint)wavs[i].Length;
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            for (int i = 0; i < _handles.Length; i++)
            {
                if (_handles[i].IsAllocated)
                    _handles[i].Free();
            }
        }
    }

    /// <summary>
    /// Single-genome loss with the same canonical settings as tier evaluation, search and <c>--reevaluate</c>
    /// (anti-aliased decimation and onset pre-roll alignment enabled by default).
    /// </summary>
    public static float EvalGenomeLoss(
        IReadOnlyList<float[]> refWavs,
        NativeNoteSample[] samples,
        in NativeSidGenome genome,
        in NativeFilterSpec filter,
        uint sampleRate,
        bool is6581,
        int multispeed,
        int voicesMode = 1,
        float brightness = 0f,
        byte enableAaDecimation = 1,
        byte enableOnsetAlign = 1)
    {
        using var batch = new PinnedWaveBatch(refWavs);
        fixed (float** ppWavs = batch.Ptrs)
        fixed (nuint* pLens = batch.Lens)
        fixed (NativeNoteSample* pSamples = samples)
        {
            return chipforge_eval_loss_ex(
                ppWavs, pLens, pSamples, (nuint)batch.Count,
                in genome, in filter, sampleRate,
                is6581 ? (byte)1 : (byte)0, multispeed,
                voicesMode, brightness, enableAaDecimation, enableOnsetAlign);
        }
    }

    public static unsafe float[] EvalGenomeLossBatch(
        IReadOnlyList<float[]> refs,
        NativeNoteSample[] samples,
        ReadOnlySpan<NativeSidGenome> genomes,
        ReadOnlySpan<NativeFilterSpec> filters,
        uint sampleRate,
        bool is6581,
        int multispeed = 1,
        int voicesMode = 1,
        float brightness = 0f,
        byte enableAaDecimation = 1,
        byte enableOnsetAlign = 1)
    {
        ArgumentNullException.ThrowIfNull(refs);
        ArgumentNullException.ThrowIfNull(samples);
        if (refs.Count == 0 || refs.Count != samples.Length || refs.Count > 64)
            throw new ArgumentException($"refs/samples length mismatch or out of bounds (refs={refs.Count}, samples={samples.Length}).", nameof(refs));
        for (int i = 0; i < refs.Count; i++)
        {
            if (refs[i] is null || refs[i].Length == 0)
                throw new ArgumentException($"refs[{i}] must be non-null and non-empty.", nameof(refs));
        }
        if (genomes.Length != filters.Length)
            throw new ArgumentException($"genomes length ({genomes.Length}) must match filters length ({filters.Length}).", nameof(filters));
        if (genomes.IsEmpty)
            return [];
        if (genomes.Length > 65536)
            throw new ArgumentOutOfRangeException(nameof(genomes), genomes.Length, "pairCount must be <= 65536.");
        if (sampleRate == 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "sampleRate must be > 0.");

        var outLosses = new float[genomes.Length];
        using var batch = new PinnedWaveBatch(refs);
        fixed (float** ppRefs = batch.Ptrs)
        fixed (nuint* pLens = batch.Lens)
        fixed (NativeNoteSample* pSamples = samples)
        fixed (NativeSidGenome* pGenomes = genomes)
        fixed (NativeFilterSpec* pFilters = filters)
        fixed (float* pOut = outLosses)
        {
            int rc = chipforge_eval_genome_loss_batch_ex(
                ppRefs,
                pLens,
                pSamples,
                (nuint)batch.Count,
                pGenomes,
                pFilters,
                (nuint)genomes.Length,
                sampleRate,
                is6581 ? (byte)1 : (byte)0,
                multispeed,
                voicesMode,
                brightness,
                enableAaDecimation,
                enableOnsetAlign,
                pOut);
            if (rc != 0)
                throw new InvalidOperationException($"chipforge_eval_genome_loss_batch_ex failed with rc={rc}.");
        }
        return outLosses;
    }

    public static unsafe (NativeSidGenome BestGenome, NativeFilterSpec BestFilter, float BestLoss) OptimizeInstrumentMultiSeedPairsEx(
        IReadOnlyList<float[]> refs,
        NativeNoteSample[] samples,
        ReadOnlySpan<NativeSidGenome> seedGenomes,
        ReadOnlySpan<NativeFilterSpec> seedFilters,
        uint iterations,
        ulong taskSeed,
        uint sampleRate,
        bool is6581,
        in NativeSearchOptions searchOptions,
        int multispeed = 1,
        int voicesMode = 1,
        float brightness = 0f)
    {
        ArgumentNullException.ThrowIfNull(refs);
        ArgumentNullException.ThrowIfNull(samples);
        if (refs.Count == 0 || refs.Count != samples.Length || refs.Count > 64)
            throw new ArgumentException($"refs/samples length mismatch or out of bounds (refs={refs.Count}, samples={samples.Length}).", nameof(refs));
        for (int i = 0; i < refs.Count; i++)
        {
            if (refs[i] is null || refs[i].Length == 0)
                throw new ArgumentException($"refs[{i}] must be non-null and non-empty.", nameof(refs));
        }
        if (seedGenomes.Length != seedFilters.Length)
            throw new ArgumentException($"seedGenomes length ({seedGenomes.Length}) must match seedFilters length ({seedFilters.Length}).", nameof(seedFilters));
        if (seedGenomes.IsEmpty || seedGenomes.Length > 64)
            throw new ArgumentOutOfRangeException(nameof(seedGenomes), seedGenomes.Length, "numSeeds must be in 1..64.");
        if (sampleRate == 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "sampleRate must be > 0.");

        using var waveBatch = new PinnedWaveBatch(refs);
        fixed (float** ppRefs = waveBatch.Ptrs)
        fixed (nuint* pLens = waveBatch.Lens)
        fixed (NativeNoteSample* pSamples = samples)
        fixed (NativeSidGenome* pSeedGenomes = seedGenomes)
        fixed (NativeFilterSpec* pSeedFilters = seedFilters)
        {
            int rc = chipforge_optimize_instrument_multi_seed_pairs_ex(
                ppRefs,
                pLens,
                pSamples,
                (nuint)waveBatch.Count,
                pSeedGenomes,
                pSeedFilters,
                (nuint)seedGenomes.Length,
                iterations,
                taskSeed,
                voicesMode,
                sampleRate,
                is6581 ? (byte)1 : (byte)0,
                multispeed,
                brightness,
                in searchOptions,
                out NativeSidGenome bestGenome,
                out NativeFilterSpec bestFilter,
                out float bestLoss);
            if (rc != 0)
                throw new InvalidOperationException($"chipforge_optimize_instrument_multi_seed_pairs_ex returned error code {rc}.");
            return (bestGenome, bestFilter, bestLoss);
        }
    }

    public static (NativeSidGenome Genome, NativeFilterSpec Filter, float Loss) PolishRingmodSeedsEx(
        IReadOnlyList<float[]> refs,
        ReadOnlySpan<NativeNoteSample> samples,
        ReadOnlySpan<NativeSidGenome> seedGenomes,
        ReadOnlySpan<NativeFilterSpec> seedFilters,
        uint sampleRate,
        bool is6581,
        in NativeSearchOptions searchOptions,
        int multispeed = 1,
        float brightness = 0f)
    {
        ArgumentNullException.ThrowIfNull(refs);
        if (refs.Count == 0 || refs.Count != samples.Length || refs.Count > 64)
            throw new ArgumentException($"refs/samples length mismatch or out of bounds (refs={refs.Count}, samples={samples.Length}).", nameof(refs));
        for (int i = 0; i < refs.Count; i++)
        {
            if (refs[i] is null || refs[i].Length == 0)
                throw new ArgumentException($"refs[{i}] must be non-null and non-empty.", nameof(refs));
        }
        if (seedGenomes.Length != seedFilters.Length)
            throw new ArgumentException($"seedGenomes length ({seedGenomes.Length}) must match seedFilters length ({seedFilters.Length}).", nameof(seedFilters));
        if (seedGenomes.IsEmpty || seedGenomes.Length > 64)
            throw new ArgumentOutOfRangeException(nameof(seedGenomes), seedGenomes.Length, "numSeeds must be in 1..64.");
        if (sampleRate == 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "sampleRate must be > 0.");

        using var waveBatch = new PinnedWaveBatch(refs);
        fixed (float** ppRefs = waveBatch.Ptrs)
        fixed (nuint* pLens = waveBatch.Lens)
        fixed (NativeNoteSample* pSamples = samples)
        fixed (NativeSidGenome* pSeedGenomes = seedGenomes)
        fixed (NativeFilterSpec* pSeedFilters = seedFilters)
        {
            int rc = chipforge_polish_ringmod_seeds_ex(
                ppRefs,
                pLens,
                pSamples,
                (nuint)waveBatch.Count,
                pSeedGenomes,
                pSeedFilters,
                (nuint)seedGenomes.Length,
                sampleRate,
                is6581 ? (byte)1 : (byte)0,
                multispeed,
                brightness,
                in searchOptions,
                out NativeSidGenome bestGenome,
                out NativeFilterSpec bestFilter,
                out float bestLoss);
            if (rc != 0)
                throw new InvalidOperationException($"chipforge_polish_ringmod_seeds_ex returned error code {rc}.");
            return (bestGenome, bestFilter, bestLoss);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeDiscoverHit
    {
        public uint TargetIdx;
        public float Score;
        public ulong PatchHash;
        public NativeSidGenome Genome;
        public NativeFilterSpec Filter;
        public byte IsRingModOrSync;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeDiscoverMultiHit
    {
        public uint TargetIdx;
        public byte Voices;
        public byte Vol2;
        public byte Vol3;
        public byte Pad;
        public float Score;
        public ulong ComboHash;
        public NativeSidGenome G1;
        public NativeFilterSpec F1;
        public NativeSidGenome G2;
        public NativeFilterSpec F2;
        public NativeSidGenome G3;
        public NativeFilterSpec F3;
    }

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int chipforge_discover_greenfield_2v3v_batch(
        NativeSidGenome* seedGenomes,
        NativeFilterSpec* seedFilters,
        nuint seedCount,
        int anchorPitch,
        int isDrum,
        float gateSec,
        float totalSec,
        uint sr,
        int is6581,
        int multispeed,
        float* targetSigsPtr,
        int numTargets,
        float scoreThreshold,
        NativeDiscoverMultiHit* outHits,
        int maxHits);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int chipforge_extract_ref_erb_sig(
        float* wavPtr,
        int wavLen,
        uint sr,
        int midiPitch,
        float gateSec,
        float* outSig444);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int chipforge_discover_score_batch(
        ulong seedBase,
        int batchCount,
        int anchorPitch,
        float gateSec,
        float totalSec,
        uint sr,
        int is6581,
        int multispeed,
        float* targetSigsPtr,
        int numTargets,
        float scoreThreshold,
        NativeDiscoverHit* outHits,
        int maxHits);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int chipforge_discover_drum_score_batch(
        ulong seedBase,
        int batchCount,
        uint sr,
        int is6581,
        int multispeed,
        float* targetSigsPtr,
        int numTargets,
        float scoreThreshold,
        NativeDiscoverHit* outHits,
        int maxHits);

    public static bool TryGetSf2ProgramKeyrange(
        string sf2Path,
        int gmProgram,
        out int minKey,
        out int maxKey)
    {
        minKey = 0;
        maxKey = 127;
        if (string.IsNullOrWhiteSpace(sf2Path) || gmProgram is < 0 or > 127)
            return false;
        return chipforge_get_sf2_program_keyrange(sf2Path, gmProgram, out minKey, out maxKey) != 0
            && minKey >= 0
            && maxKey <= 127
            && minKey <= maxKey;
    }

    public static bool TryExtractRefErbSig(
        ReadOnlySpan<float> wav,
        uint sampleRate,
        int midiPitch,
        float gateSec,
        Span<float> outSig444)
    {
        if (wav.IsEmpty || outSig444.Length < 444)
            return false;
        fixed (float* pWav = wav)
        fixed (float* pOut = outSig444)
        {
            return chipforge_extract_ref_erb_sig(pWav, wav.Length, sampleRate, midiPitch, gateSec, pOut) == 0;
        }
    }

    public static int DiscoverScoreBatch(
        ulong seedBase,
        int batchCount,
        int anchorPitch,
        float gateSec,
        float totalSec,
        uint sampleRate,
        bool is6581,
        int multispeed,
        ReadOnlySpan<float> targetSigs444,
        int numTargets,
        float scoreThreshold,
        Span<NativeDiscoverHit> outHits)
    {
        if (numTargets <= 0 || outHits.IsEmpty || targetSigs444.Length < numTargets * 444)
            return 0;
        fixed (float* pSigs = targetSigs444)
        fixed (NativeDiscoverHit* pOut = outHits)
        {
            int n = chipforge_discover_score_batch(
                seedBase,
                batchCount,
                anchorPitch,
                gateSec,
                totalSec,
                sampleRate,
                is6581 ? 1 : 0,
                multispeed,
                pSigs,
                numTargets,
                scoreThreshold,
                pOut,
                outHits.Length);
            return Math.Max(0, n);
        }
    }

    public static int DiscoverDrumScoreBatch(
        ulong seedBase,
        int batchCount,
        uint sampleRate,
        bool is6581,
        int multispeed,
        ReadOnlySpan<float> targetSigs444,
        int numTargets,
        float scoreThreshold,
        Span<NativeDiscoverHit> outHits)
    {
        if (numTargets <= 0 || outHits.IsEmpty || targetSigs444.Length < numTargets * 444)
            return 0;
        fixed (float* pSigs = targetSigs444)
        fixed (NativeDiscoverHit* pOut = outHits)
        {
            int n = chipforge_discover_drum_score_batch(
                seedBase,
                batchCount,
                sampleRate,
                is6581 ? 1 : 0,
                multispeed,
                pSigs,
                numTargets,
                scoreThreshold,
                pOut,
                outHits.Length);
            return Math.Max(0, n);
        }
    }

    public static int DiscoverGreenfield2v3vBatch(
        ReadOnlySpan<NativeSidGenome> seedGenomes,
        ReadOnlySpan<NativeFilterSpec> seedFilters,
        int anchorPitch,
        bool isDrum,
        float gateSec,
        float totalSec,
        uint sampleRate,
        bool is6581,
        int multispeed,
        ReadOnlySpan<float> targetSigs444,
        int numTargets,
        float scoreThreshold,
        Span<NativeDiscoverMultiHit> outHits)
    {
        if (numTargets <= 0 || outHits.IsEmpty || targetSigs444.Length < numTargets * 444)
            return 0;
        int sc = Math.Min(seedGenomes.Length, seedFilters.Length);
        fixed (NativeSidGenome* pSg = seedGenomes)
        fixed (NativeFilterSpec* pSf = seedFilters)
        fixed (float* pSigs = targetSigs444)
        fixed (NativeDiscoverMultiHit* pOut = outHits)
        {
            int n = chipforge_discover_greenfield_2v3v_batch(
                sc > 0 ? pSg : null,
                sc > 0 ? pSf : null,
                (nuint)sc,
                anchorPitch,
                isDrum ? 1 : 0,
                gateSec,
                totalSec,
                sampleRate,
                is6581 ? 1 : 0,
                multispeed,
                pSigs,
                numTargets,
                scoreThreshold,
                pOut,
                outHits.Length);
            return Math.Max(0, n);
        }
    }
}
