using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace Midi2Sid.Core;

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
}

[StructLayout(LayoutKind.Sequential)]
public struct NativeFilterSpec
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
    public byte Pad;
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
    };
}

public static unsafe partial class NativeDsp
{
    private const string LibName = "midi2sid_dsp";
    public static string ActiveSimdProfile { get; }

    static NativeDsp()
    {
        string? overridePath = Environment.GetEnvironmentVariable("MIDI2SID_DSP_PATH");
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
        {
            ActiveSimdProfile = $"Override({Path.GetFileName(overridePath)})";
            NativeLibrary.SetDllImportResolver(typeof(NativeDsp).Assembly, (name, _, _) =>
            {
                if (name == LibName && NativeLibrary.TryLoad(overridePath, out nint handle))
                    return handle;
                return IntPtr.Zero;
            });
            return;
        }

        bool useAvx2 = OperatingSystem.IsWindows()
            && RuntimeInformation.ProcessArchitecture == Architecture.X64
            && Avx2.IsSupported
            && Fma.IsSupported;

        string avx2Path = Path.Combine(AppContext.BaseDirectory, "midi2sid_dsp_avx2.dll");
        if (useAvx2 && File.Exists(avx2Path))
        {
            ActiveSimdProfile = "AVX2+FMA";
            NativeLibrary.SetDllImportResolver(typeof(NativeDsp).Assembly, (name, _, _) =>
            {
                if (name == LibName && NativeLibrary.TryLoad(avx2Path, out nint handle))
                    return handle;
                return IntPtr.Zero;
            });
        }
        else
        {
            ActiveSimdProfile = "SSE2";
        }
    }

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint midi2sid_dsp_version();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint midi2sid_synth_genome(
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
    public static extern float midi2sid_eval_loss(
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
        float brightness);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int midi2sid_optimize_instrument(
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
    public static extern int midi2sid_optimize_instrument_ex(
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
    public static extern int midi2sid_eval_filter_grid(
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
    public static extern int midi2sid_optimize_drum(
        float* refWav,
        nuint refLen,
        in NativeNoteSample sample,
        in NativeSidGenome seedGenome,
        uint iterations,
        ulong taskSeed,
        uint sampleRate,
        byte is6581,
        int multispeed,
        out NativeSidGenome outBestGenome,
        out float outInitLoss,
        out float outBestLoss);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int midi2sid_refine_legato_retrigger(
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
    public static extern nuint midi2sid_render_sf2_probe(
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
    public static extern nuint midi2sid_audio_load_midi_preview(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? sf2Path,
        NativeMidiPreviewNote* notes,
        nuint numNotes,
        uint sampleRate);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint midi2sid_audio_load_sid_preview(
        NativeSidPreviewNote* notes,
        nuint numNotes,
        uint sampleRate,
        byte is6581,
        int multispeed);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void midi2sid_audio_live_note_on(
        in NativeSidPreviewNote note,
        byte is6581,
        int multispeed,
        float autoReleaseSec);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void midi2sid_audio_live_note_off(int pitch);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void midi2sid_audio_live_all_notes_off();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint midi2sid_audio_load_sid_audition(
        in NativeSidPreviewNote note,
        uint sampleRate,
        byte is6581,
        int multispeed);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void midi2sid_audio_release_audition();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte midi2sid_audio_play();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void midi2sid_audio_pause();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void midi2sid_audio_stop();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void midi2sid_audio_seek(nuint frameIndex);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void midi2sid_audio_status(
        out nuint outFrame,
        out nuint outTotalFrames,
        out uint outSampleRate,
        out byte outIsPlaying);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void midi2sid_audio_get_scope(
        float* outScope,
        nuint scopeLen,
        float* outBins,
        nuint numBins);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void midi2sid_audio_get_scope_at(
        nuint framePos,
        float* outScope,
        nuint scopeLen,
        float* outBins,
        nuint numBins);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void midi2sid_audio_set_loop(nuint startFrame, nuint endFrame);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void midi2sid_audio_set_speed(uint speedPct);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte midi2sid_audio_export_wav(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    public static bool IsAvailable()
    {
        try
        {
            return midi2sid_dsp_version() >= 1;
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
}
