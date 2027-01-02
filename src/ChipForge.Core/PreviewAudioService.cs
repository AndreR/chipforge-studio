using ChipForge.Core.Autotune;
using ChipForge.Core.MixOptimization;
using ChipForge.Core.Preview;
using ChipForge.Core.SidFont;

namespace ChipForge.Core;

public sealed record MidiTrackSummary(
    int TrackIndex,
    int NoteCount,
    int MinPitch,
    int MaxPitch,
    int DefaultProgram,
    bool IsPercussion,
    double StartFrac = 0.0,
    double EndFrac = 1.0,
    double AvgPitch = 60.0);

/// <summary>Continuous pitch trajectory sample (offset from note start in seconds, MIDI pitch in semitones).</summary>
public readonly record struct PitchCurveSample(float OffsetSec, float PitchFloat);

public sealed record PreviewNoteEvent(
    double StartSec,
    double EndSec,
    int VoiceIdx,
    int Pitch,
    byte WaveMask,
    int Prog,
    int SidInstId = 0,
    string? SidInstName = null,
    bool IsInaudibleModulator = false,
    PitchCurveSample[]? PitchCurve = null);

public sealed record AudioPlayerStatus(
    ulong CurrentFrame,
    ulong TotalFrames,
    uint SampleRate,
    bool IsPlaying,
    ulong BufferedFrames,
    bool IsRendering)
{
    public double CurrentSec => SampleRate > 0 ? CurrentFrame / (double)SampleRate : 0.0;
    public double TotalSec => SampleRate > 0 ? TotalFrames / (double)SampleRate : 0.0;
    public double BufferedSec => SampleRate > 0 ? BufferedFrames / (double)SampleRate : 0.0;
    public bool IsRenderComplete => TotalFrames > 0 && BufferedFrames >= TotalFrames && !IsRendering;
    public bool IsBufferUsable => TotalFrames > 0 && (BufferedFrames >= TotalFrames || IsRendering);
}

public sealed record PreviewTimelineMeta(
    int BarsPerStrophe,
    int StropheCount,
    int TotalBars,
    double TotalSec,
    double BarDurationSec,
    int TsNum,
    int TsDen);

/// <summary>
/// Thin static facade over <see cref="DefaultSession"/> (<see cref="ProjectAudioSession"/>).
/// All domain state and logic live in <see cref="PlaybackEngine"/>, <see cref="CustomInstrumentStore"/>,
/// <see cref="ProjectInstrumentArchiveService"/>, <see cref="MixOptimizationSession"/>, and stateless Core utilities.
/// </summary>
public static unsafe class PreviewAudioService
{
    public const uint DefaultSampleRate = PlaybackEngine.DefaultSampleRate;

    /// <summary>
    /// Default process-wide audio/instrument session used by the GUI and static callers.
    /// Tests and headless callers needing isolation can instantiate <see cref="ProjectAudioSession"/> directly.
    /// </summary>
    public static ProjectAudioSession DefaultSession { get; } = new();

    public static IReadOnlyList<PreviewNoteEvent> LastPreviewTimeline => DefaultSession.Playback.LastPreviewTimeline;
    public static int LastSidPreviewChipCount => DefaultSession.Playback.LastSidPreviewChipCount;
    public static PreviewTimelineMeta? LastTimelineMeta => DefaultSession.Playback.LastTimelineMeta;
    public static PreviewTrackerSnapshot? LastTrackerSnapshot => DefaultSession.Playback.LastTrackerSnapshot;
    public static List<InstrumentDef> LastSidInstruments => DefaultSession.Instruments.LastSidInstruments;
    public static bool IsAutoAllocationSuppressed => DefaultSession.Instruments.IsAutoAllocationSuppressed;
    public static bool IsManualInstrumentMode => DefaultSession.Instruments.IsManualInstrumentMode;
    public static bool HasExportableCustomInstruments => DefaultSession.Instruments.HasExportableCustomInstruments;

    /// <summary>Raised whenever an instrument is manually created, replaced, or edited in Synth/Tracker.</summary>
    public static event Action? InstrumentsCustomized
    {
        add => DefaultSession.InstrumentsCustomized += value;
        remove => DefaultSession.InstrumentsCustomized -= value;
    }

    /// <summary>Raised when manual instrument customizations are reset back to auto allocation.</summary>
    public static event Action? InstrumentsReset
    {
        add => DefaultSession.InstrumentsReset += value;
        remove => DefaultSession.InstrumentsReset -= value;
    }

    internal static List<(byte Wave, byte Note)> ReadWavetableStepsFromTables(
        SongTables tables,
        int wtPtr,
        int ptPtr = 0,
        int ftPtr = 0,
        HashSet<int>? externalSteps = null) =>
        ProjectInstrumentApplier.ReadWavetableStepsFromTables(tables, wtPtr, ptPtr, ftPtr, externalSteps);

    public static void ResetInstrumentCustomizations() =>
        DefaultSession.Instruments.ResetInstrumentCustomizations();

    public static void MarkInstrumentCustomized(InstrumentDef ins) =>
        DefaultSession.Instruments.MarkInstrumentCustomized(ins);

    public static bool DeleteInstrument(int instId) =>
        DefaultSession.Instruments.DeleteInstrument(instId);

    public static bool DeleteInstrumentGroup(int groupId) =>
        DefaultSession.Instruments.DeleteInstrumentGroup(groupId);

    public static List<MidiTrackSummary> InspectTracks(string midiPath) =>
        SidAllocationPreparer.InspectTracks(midiPath);

    public static List<StrophePlanEntry> BuildDefaultStrophePlan(ConversionOptions opts) =>
        SidAllocationPreparer.BuildDefaultStrophePlan(opts);

    public static PreviewTimelineMeta EstimateTimelineMeta(ConversionOptions opts) =>
        DefaultSession.Playback.EstimateTimelineMeta(opts);

    public static ulong LoadMidiPreview(
        string midiPath,
        string? sf2Path,
        IReadOnlyList<TrackOverride>? trackOverrides = null,
        IReadOnlySet<int>? activeTracks = null) =>
        DefaultSession.Playback.LoadMidiPreview(midiPath, sf2Path, trackOverrides, activeTracks);

    internal static int ResolveMidiPreviewPitch(MidiNoteRaw n, bool isPerc) =>
        MidiPreviewBuilder.ResolveMidiPreviewPitch(n, isPerc);

    internal static IEnumerable<NativeMidiPreviewCtrl> BuildMidiPreviewControls(
        IReadOnlyList<MidiChannelEvent> events,
        int synthChannel,
        Func<int, double> tickToSec) =>
        MidiPreviewBuilder.BuildMidiPreviewControls(events, synthChannel, tickToSec);

    public static void SetTrackerSnapshot(PreviewTrackerSnapshot? snapshot) =>
        DefaultSession.Playback.SetTrackerSnapshot(snapshot);

    internal static PreparedSidAllocation PrepareSidAllocation(ConversionOptions opts) =>
        DefaultSession.Playback.PrepareSidAllocation(opts);

    internal static void ApplyCustomInstrumentToTables(
        InstrumentDef clone,
        SongTables tables,
        TableEmitter emitter,
        bool is6581,
        IReadOnlyList<(byte Wave, byte Note)>? customWt,
        NativeSidGenome? customG,
        NativeFilterSpec? customF,
        IReadOnlySet<int>? externalWtSteps = null) =>
        ProjectInstrumentApplier.ApplyCustomInstrumentToTables(
            clone, tables, emitter, is6581, customWt, customG, customF, externalWtSteps);

    public static HashSet<int> ApplyProjectInstrumentsToExport(
        List<InstrumentDef> instruments,
        SongTables tables,
        ProjectInstrumentsData? data,
        bool is6581 = false,
        bool standaloneMode = false,
        bool isImportedSng = false) =>
        ProjectInstrumentApplier.ApplyProjectInstrumentsToExport(
            instruments, tables, data, is6581, standaloneMode, isImportedSng);

    public static bool HasMissingSidFontOrInstruments(ConversionOptions opts) =>
        DefaultSession.Playback.HasMissingSidFontOrInstruments(opts);

    public static void PrewarmSidSnapshot(ConversionOptions opts) =>
        DefaultSession.Playback.PrewarmSidSnapshot(opts);

    public static IReadOnlyList<int> ValidateSidPreviewInstruments(ConversionOptions opts) =>
        DefaultSession.Playback.ValidateSidPreviewInstruments(opts);

    public static (ulong TotalFrames, int VoiceCount) LoadSidPreview(
        ConversionOptions opts,
        IReadOnlySet<int>? activeVoices = null) =>
        DefaultSession.Playback.LoadSidPreview(opts, activeVoices);

    public static (ulong TotalFrames, int VoiceCount) LoadSidFilePreview(
        ConversionOptions opts,
        SidFileSpec spec) =>
        DefaultSession.Playback.LoadSidFilePreview(opts, spec);

    public static ulong LoadSidSlotAuditionPreview(
        ConversionOptions opts,
        IReadOnlySet<int>? activeVoices = null) =>
        DefaultSession.Playback.LoadSidSlotAuditionPreview(opts, activeVoices);

    public static void SetViceStereoMode(byte mode) =>
        PlaybackEngine.SetViceStereoMode(mode);

    public static void SetLiveVoiceMuteMask(ushort mask) =>
        PlaybackEngine.SetLiveVoiceMuteMask(mask);

    public static void ClearPreviewTimeline() =>
        DefaultSession.Playback.ClearPreviewTimeline();

    public static void SetPreviewTimeline(IReadOnlyList<PreviewNoteEvent> events, int sidChipCount = 0) =>
        DefaultSession.Playback.SetPreviewTimeline(events, sidChipCount);

    public static void RebuildPreviewTimelineFromSnapshot(PreviewTrackerSnapshot snap) =>
        DefaultSession.Playback.RebuildPreviewTimelineFromSnapshot(snap);

    public static void LoadStereoPcmAndPlay(float[] interleavedStereo, uint sampleRate, int viceStereoMode = 1) =>
        DefaultSession.Playback.LoadStereoPcmAndPlay(interleavedStereo, sampleRate, viceStereoMode);

    public static bool TryGetVoiceScope(int voiceIdx, float[] outScope) =>
        PlaybackEngine.TryGetVoiceScope(voiceIdx, outScope);

    public static bool TryGetVoiceCtrl(int voiceIdx, out byte ctrl) =>
        PlaybackEngine.TryGetVoiceCtrl(voiceIdx, out ctrl);

    public static bool TryGetChipScope(int chipIdx, float[] outScope) =>
        PlaybackEngine.TryGetChipScope(chipIdx, outScope);

    public static bool TryGetVoiceScopeAt(int voiceIdx, ulong framePos, float[] outScope) =>
        PlaybackEngine.TryGetVoiceScopeAt(voiceIdx, framePos, outScope);

    public static bool TryGetVoiceCtrlAt(int voiceIdx, ulong framePos, out byte ctrl) =>
        PlaybackEngine.TryGetVoiceCtrlAt(voiceIdx, framePos, out ctrl);

    public static bool TryGetChipScopeAt(int chipIdx, ulong framePos, float[] outScope) =>
        PlaybackEngine.TryGetChipScopeAt(chipIdx, framePos, outScope);

    public static bool TryGetChipRegisters(int chipIndex, Span<byte> dest) =>
        PlaybackEngine.TryGetChipRegisters(chipIndex, dest);

    public static bool TryGetChipRegistersAt(long frameIdx, int chipIndex, Span<byte> dest) =>
        PlaybackEngine.TryGetChipRegistersAt(frameIdx, chipIndex, dest);

    public static bool Play() => PlaybackEngine.Play();
    public static void Pause() => PlaybackEngine.Pause();
    public static void Stop() => PlaybackEngine.Stop();
    public static void Seek(ulong frame) => PlaybackEngine.Seek(frame);
    public static void SetLoop(ulong startFrame, ulong endFrame) => PlaybackEngine.SetLoop(startFrame, endFrame);
    public static void SetSpeed(uint speedPct) => PlaybackEngine.SetSpeed(speedPct);
    public static AudioPlayerStatus GetStatus() => PlaybackEngine.GetStatus();
    public static ulong GetBufferedFrames() => PlaybackEngine.GetBufferedFrames();

    public static void GetScopeAndSpectrum(float[] scopeBuf, float[] spectrumBins) =>
        PlaybackEngine.GetScopeAndSpectrum(scopeBuf, spectrumBins);

    public static void GetScopeAndSpectrumAt(ulong framePos, float[] scopeBuf, float[] spectrumBins) =>
        PlaybackEngine.GetScopeAndSpectrumAt(framePos, scopeBuf, spectrumBins);

    public static void AuditionSidInstrument(
        InstrumentDef ins,
        int pitch = 60,
        bool is6581 = false,
        int multispeed = 1,
        float gateSec = 0.0f,
        float velocity = 1.0f) =>
        DefaultSession.Playback.AuditionSidInstrument(ins, pitch, is6581, multispeed, gateSec, velocity);

    internal static NativeSidPreviewNote[] BuildLiveAuditionNotes(
        IReadOnlyList<(InstrumentDef Inst, float DetuneCents, byte LayerVol)> layers,
        int pitch,
        int multispeed,
        float gateSec) =>
        DefaultSession.Playback.BuildLiveAuditionNotes(layers, pitch, multispeed, gateSec);

    public static void AuditionSidInstrumentLayers(
        IReadOnlyList<(InstrumentDef Ins, float DetuneCents, byte LayerVol)> layers,
        int pitch = 60,
        bool is6581 = false,
        int multispeed = 1,
        float gateSec = 0.0f,
        float velocity = 1.0f) =>
        DefaultSession.Playback.AuditionSidInstrumentLayers(layers, pitch, is6581, multispeed, gateSec, velocity);

    public static void UpdateLiveAuditionParams(InstrumentDef ins, int multispeed = 1) =>
        DefaultSession.Playback.UpdateLiveAuditionParams(ins, multispeed);

    public static void ReleaseAuditionNote(int pitch) => PlaybackEngine.ReleaseAuditionNote(pitch);
    public static void ReleaseAudition() => PlaybackEngine.ReleaseAudition();
    public static void StopAudition() => PlaybackEngine.StopAudition();

    public static void ClearSidInstruments() =>
        DefaultSession.Instruments.ClearSidInstruments();

    public static void EnsureDefaultSidInstrumentsLoaded(bool is6581 = false, int multispeed = 1) =>
        DefaultSession.Instruments.EnsureDefaultSidInstrumentsLoaded(is6581, multispeed);

    public static void SetInstrumentWavetableSteps(InstrumentDef ins, IReadOnlyList<(byte Wave, byte Note)> steps) =>
        DefaultSession.Instruments.SetInstrumentWavetableSteps(ins, steps);

    public static List<(int Step, byte Wave, byte Note)> GetInstrumentWavetableSteps(InstrumentDef ins) =>
        DefaultSession.Instruments.GetInstrumentWavetableSteps(ins);

    public static InstrumentDef? CreateCustomInstrument(string name = "Custom SID") =>
        DefaultSession.Instruments.CreateCustomInstrument(name);

    public static string? GetInstrumentRegressionInfo(int instId) =>
        DefaultSession.Instruments.GetInstrumentRegressionInfo(instId);

    public static NativeSidGenome GetInstrumentGenome(int instId, InstrumentDef? ins = null) =>
        DefaultSession.Instruments.GetInstrumentGenome(instId, ins);

    public static void SetInstrumentGenome(int instId, NativeSidGenome genome) =>
        DefaultSession.Instruments.SetInstrumentGenome(instId, genome);

    public static NativeFilterSpec GetInstrumentFilter(int instId) =>
        DefaultSession.Instruments.GetInstrumentFilter(instId);

    public static void SetInstrumentFilter(int instId, NativeFilterSpec filter) =>
        DefaultSession.Instruments.SetInstrumentFilter(instId, filter);

    public static SidFontGenomeData GetInstrumentGenomeData(int instId, InstrumentDef? ins = null) =>
        DefaultSession.Instruments.GetInstrumentGenomeData(instId, ins);

    public static void SetInstrumentGenomeData(int instId, SidFontGenomeData data) =>
        DefaultSession.Instruments.SetInstrumentGenomeData(instId, data);

    public static SidFontFilterData GetInstrumentFilterData(int instId) =>
        DefaultSession.Instruments.GetInstrumentFilterData(instId);

    public static void SetInstrumentFilterData(int instId, SidFontFilterData data) =>
        DefaultSession.Instruments.SetInstrumentFilterData(instId, data);

    public static bool GenomeUsesPulse(SidFontGenomeData data) =>
        CustomInstrumentStore.GenomeUsesPulse(data);

    public static List<(byte L, byte R)> GetCustomSpeedTable() =>
        DefaultSession.Instruments.GetCustomSpeedTable();

    public static void SetCustomSpeedTable(IReadOnlyList<(byte L, byte R)> rows) =>
        DefaultSession.Instruments.SetCustomSpeedTable(rows);

    public static int EnsureSpeedTableRow(byte l, byte r) =>
        DefaultSession.Instruments.EnsureSpeedTableRow(l, r);

    public static List<(byte L, byte R)> GetCustomFilterTable() =>
        DefaultSession.Instruments.GetCustomFilterTable();

    public static int EnsureFilterTableEntry(
        bool is6581,
        byte mode = Gt2Constants.FilterLp,
        byte cutoff = 0x68,
        byte res = 0x05,
        byte voiceMask = 0x07) =>
        DefaultSession.Instruments.EnsureFilterTableEntry(is6581, mode, cutoff, res, voiceMask);

    public static InstrumentDef? BuildInstrumentFromSf2Progs(
        string? sf2Path,
        int[] gmProgs,
        string name,
        bool is6581,
        int multispeed = 1,
        double brightness = 0.0) =>
        DefaultSession.Instruments.BuildInstrumentFromSf2Progs(sf2Path, gmProgs, name, is6581, multispeed, brightness);

    public static InstrumentVariantRule? GetVariantRule(int instId) =>
        DefaultSession.Instruments.GetVariantRule(instId);

    public static bool TryGetPulseInfo(int instId, out ushort pulseInit, out byte pwmTicks, out byte pwmSpeed, out sbyte attDelta) =>
        DefaultSession.Instruments.TryGetPulseInfo(instId, out pulseInit, out pwmTicks, out pwmSpeed, out attDelta);

    public static bool TryGetSubInstrumentParent(int instId, out int parentInstId, out string kind) =>
        DefaultSession.Instruments.TryGetSubInstrumentParent(instId, out parentInstId, out kind);

    public static void SetVariantRule(int instId, InstrumentVariantRule? rule) =>
        DefaultSession.Instruments.SetVariantRule(instId, rule);

    public static IReadOnlyDictionary<int, InstrumentVariantRule> GetAllVariantRules() =>
        DefaultSession.Instruments.GetAllVariantRules();

    public static void RestoreVariantRules(IReadOnlyDictionary<int, InstrumentVariantRule>? rules) =>
        DefaultSession.Instruments.RestoreVariantRules(rules);

    public static int ResolveVariantInstrumentId(
        int primaryOrAnyInstId,
        int pitch,
        int velocity,
        float durationSec,
        bool isLegato) =>
        DefaultSession.Instruments.ResolveVariantInstrumentId(primaryOrAnyInstId, pitch, velocity, durationSec, isLegato);

    public static InstrumentDef? CloneAsVariant(int sourceInstId, InstrumentVariantRule? rule = null) =>
        DefaultSession.Instruments.CloneAsVariant(sourceInstId, rule);

    public static int DuplicateInstrument(int sourceInstId) =>
        DefaultSession.Instruments.DuplicateInstrument(sourceInstId);

    public static InstrumentDef? ImportOrReplaceFromSidFontTier(
        SidFontTier tier,
        string name,
        int? replaceInstrumentId = null,
        InstrumentVariantRule? variantRule = null,
        int? attachToGroupId = null) =>
        DefaultSession.Instruments.ImportOrReplaceFromSidFontTier(tier, name, replaceInstrumentId, variantRule, attachToGroupId);

    public static ProjectInstrumentSnapshot ExportInstrumentPatch(InstrumentDef ins) =>
        DefaultSession.Instruments.ExportInstrumentPatch(ins);

    public static InstrumentDef? ImportInstrumentPatch(
        string name,
        byte ad,
        byte sr,
        byte gateTimer,
        byte firstWave,
        byte vibDelay,
        IReadOnlyList<SidFontWtRow>? wtSteps,
        SidFontGenomeData? genome,
        SidFontFilterData? filter) =>
        DefaultSession.Instruments.ImportInstrumentPatch(name, ad, sr, gateTimer, firstWave, vibDelay, wtSteps, genome, filter);

    public static void ExportInstrumentToIns(string path, int instId, string sidModel = "8580", int multispeed = 1) =>
        DefaultSession.Instruments.ExportInstrumentToIns(path, instId, sidModel, multispeed);

    public static InstrumentDef? ImportInstrumentFromIns(string path, string sidModel = "8580", int multispeed = 1) =>
        DefaultSession.Instruments.ImportInstrumentFromIns(path, sidModel, multispeed);

    public static bool IsInstrumentModifiedFromBaseline(int instId) =>
        DefaultSession.InstrumentArchive.IsInstrumentModifiedFromBaseline(instId);

    public static bool ResetInstrumentToBaseline(int instId) =>
        DefaultSession.InstrumentArchive.ResetInstrumentToBaseline(instId);

    public static ProjectInstrumentsData ExportProjectInstruments() =>
        DefaultSession.InstrumentArchive.ExportProjectInstruments();

    public static void RestoreProjectInstruments(ProjectInstrumentsData? data) =>
        DefaultSession.InstrumentArchive.RestoreProjectInstruments(data);

    public static bool ExportWav(string path) => PlaybackEngine.ExportWav(path);

    public static List<string> ExportSidStems(ConversionOptions opts, string outputDir, Action<string>? log = null) =>
        DefaultSession.Playback.ExportSidStems(opts, outputDir, log);

    public static void AuditionGmNote(int gmProg, int pitch = 60, string? sf2Path = null, bool isPerc = false) =>
        DefaultSession.Playback.AuditionGmNote(gmProg, pitch, sf2Path, isPerc);

    internal static NativeSidGenome BuildGenomeFromInstrument(
        InstrumentDef ins,
        SongTables tables,
        int durRows = 12,
        bool sanitizeExternalJumps = false) =>
        DefaultSession.Instruments.BuildGenomeFromInstrument(ins, tables, durRows, sanitizeExternalJumps);

    public static ProjectMixOptimizationLayer? GetActiveMixOptimizationLayer() =>
        DefaultSession.MixOptimization.GetActiveMixOptimizationLayer();

    public static IAutotuneHook? TryCreateActiveMixOverlayHook() =>
        DefaultSession.MixOptimization.TryCreateActiveMixOverlayHook();

    public static void SetActiveMixOptimizationLayer(ProjectMixOptimizationLayer? layer) =>
        DefaultSession.MixOptimization.SetActiveMixOptimizationLayer(layer);

    public static MixOptimizationResult RunPostImportMixOptimization(
        ConversionOptions opts,
        MixOptimizationEffort effort = MixOptimizationEffort.Fast,
        IProgress<MixOptimizationProgress>? progress = null,
        CancellationToken ct = default,
        bool preferTrackOverrides = true,
        bool useLoadedInstrumentsOnly = false) =>
        DefaultSession.MixOptimization.RunPostImportMixOptimization(
            opts, effort, progress, ct, preferTrackOverrides, useLoadedInstrumentsOnly);

    public static void ClearMixOptimizationOverlay() =>
        DefaultSession.MixOptimization.ClearMixOptimizationOverlay();

    public static BuiltComboInstrument? BuildSongLocalCombo(
        ConversionOptions opts,
        ComboInstrumentSuggestion suggestion,
        MixOptimizationEffort effort = MixOptimizationEffort.Fast,
        CancellationToken ct = default) =>
        DefaultSession.MixOptimization.BuildSongLocalCombo(opts, suggestion, effort, ct);

    public static void ExportInstrumentToCustomSidFont(
        string targetSidFontPath,
        int instId,
        string sidModel,
        int multispeed,
        IReadOnlyList<int>? comboProgs = null) =>
        DefaultSession.Instruments.ExportInstrumentToCustomSidFont(
            targetSidFontPath, instId, sidModel, multispeed, comboProgs);
}
