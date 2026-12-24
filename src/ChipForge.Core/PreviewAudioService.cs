using System.Globalization;
using System.Runtime.InteropServices;
using ChipForge.Core.Accompaniment;
using ChipForge.Core.Audio2Sid;
using ChipForge.Core.Autotune;
using ChipForge.Core.MixOptimization;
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
    bool IsPlaying)
{
    public double CurrentSec => SampleRate > 0 ? CurrentFrame / (double)SampleRate : 0.0;
    public double TotalSec => SampleRate > 0 ? TotalFrames / (double)SampleRate : 0.0;
}

public sealed record PreviewTimelineMeta(
    int BarsPerStrophe,
    int StropheCount,
    int TotalBars,
    double TotalSec,
    double BarDurationSec,
    int TsNum,
    int TsDen);

public static unsafe class PreviewAudioService
{
    public const uint DefaultSampleRate = 44100;
    public static IReadOnlyList<PreviewNoteEvent> LastPreviewTimeline { get; private set; } = [];
    public static int LastSidPreviewChipCount { get; private set; }
    public static PreviewTimelineMeta? LastTimelineMeta { get; private set; }
    public static PreviewTrackerSnapshot? LastTrackerSnapshot { get; private set; }
    public static List<InstrumentDef> LastSidInstruments { get; private set; } = [];
    public static bool IsAutoAllocationSuppressed { get { lock (_stateLock) return _suppressAutoAllocation; } }
    public static bool IsManualInstrumentMode { get { lock (_stateLock) return _manualInstrumentMode; } }
    public static bool HasExportableCustomInstruments
    {
        get
        {
            lock (_stateLock)
                return _manualInstrumentMode || _customizedInstruments.Count > 0 || LastSidInstruments.Count > 0;
        }
    }
    private static readonly Lock _stateLock = new();
    private static SongTables? _lastTables;
    private static readonly Dictionary<int, List<(byte Wave, byte Note)>> _customWavetables = [];
    private static readonly Dictionary<int, HashSet<int>> _customWavetableExternalSteps = [];
    private static readonly Dictionary<int, NativeSidGenome> _customGenomes = [];
    private static readonly Dictionary<int, NativeFilterSpec> _customFilters = [];
    private static readonly Dictionary<int, string> _customRegressionInfo = [];
    private static readonly Dictionary<int, InstrumentVariantRule> _variantRules = [];
    private static readonly Dictionary<int, InstrumentDef> _customizedInstruments = [];
    private static readonly Dictionary<int, ProjectInstrumentSnapshot> _instrumentBaselines = [];
    private static readonly Dictionary<int, ProjectInstrumentProvenance> _instrumentProvenance = [];
    private static readonly HashSet<int> _manualAllowedIds = [];
    private static readonly List<(byte L, byte R)> _customSpeedTable = [];
    private static bool _hasCustomSpeedTable;
    private static readonly List<(byte L, byte R)> _customFilterTable = [];
    private static bool _hasCustomFilterTable;
    private static bool _manualInstrumentMode;
    private static bool _suppressAutoAllocation;
    private static PreparedSidAllocation? _lastPreparedAlloc;
    private static string? _lastPreparedStructKey;
    private static long _stateEpoch;
    private static ProjectMixOptimizationLayer? _activeMixOptimizationLayer;
    private static AutotuneResult? _mixOptimizedAutotuneOverlay;
    private static SongTables? _mixOptimizedTables;
    private static List<InstrumentDef>? _mixOptimizedInstruments;
    private static readonly HashSet<int> _mixOptimizedInstIds = [];
    private static readonly HashSet<int> _mixCreatedInstIds = [];
    private static SongTables? _preMixTables;
    private static List<InstrumentDef>? _preMixInstruments;
    private static readonly Dictionary<int, InstrumentDef> _preMixCustomized = [];
    private static readonly Dictionary<int, List<(byte Wave, byte Note)>> _preMixCustomWavetables = [];
    private static readonly Dictionary<int, HashSet<int>> _preMixCustomWavetableExternalSteps = [];
    private static readonly Dictionary<int, NativeSidGenome> _preMixCustomGenomes = [];
    private static readonly Dictionary<int, NativeFilterSpec> _preMixCustomFilters = [];
    private static readonly Dictionary<int, string> _preMixCustomRegressionInfo = [];
    private static readonly Dictionary<int, InstrumentVariantRule> _preMixVariantRules = [];
    private static readonly HashSet<int> _preMixManualAllowedIds = [];
    private static bool _preMixManualInstrumentMode;
    private static bool _preMixSuppressAutoAllocation;
    private static bool _preMixIs6581;
    private static bool _lastIs6581;
    private static readonly Dictionary<int, Dictionary<int, int>> _comboPreviousEventInstMap = [];

    private static byte RelativizeWtOperand(byte w, byte n, int wtPtr, int ptPtr, int ftPtr) =>
        RelativizeWtOperand(w, n, wtPtr, ptPtr, ftPtr, out _);

    private static byte RelativizeWtOperand(byte w, byte n, int wtPtr, int ptPtr, int ftPtr, out bool isExternal)
    {
        isExternal = false;
        if (n == 0)
            return 0;
        switch (w)
        {
            case 0xF8:
                if (wtPtr > 0 && n >= wtPtr)
                    return (byte)Math.Clamp(n - wtPtr + 1, 1, Gt2Constants.MaxTableRows);
                isExternal = true;
                return n;
            case 0xF9:
                if (ptPtr > 0 && n >= ptPtr)
                    return (byte)Math.Clamp(n - ptPtr + 1, 1, Gt2Constants.MaxTableRows);
                isExternal = true;
                return n;
            case 0xFA:
                if (ftPtr > 0 && n >= ftPtr)
                    return (byte)Math.Clamp(n - ftPtr + 1, 1, Gt2Constants.MaxTableRows);
                isExternal = true;
                return n;
            default:
                return n;
        }
    }

    internal static List<(byte Wave, byte Note)> ReadWavetableStepsFromTables(
        SongTables tables,
        int wtPtr,
        int ptPtr = 0,
        int ftPtr = 0,
        HashSet<int>? externalSteps = null)
    {
        var wt = new List<(byte Wave, byte Note)>();
        externalSteps?.Clear();
        if (wtPtr <= 0)
            return wt;
        int idx = wtPtr - 1;
        int step = 0;
        while (idx < tables.WtL.Count && step < 32)
        {
            byte w = tables.WtL[idx];
            byte n = idx < tables.WtR.Count ? tables.WtR[idx] : (byte)0;
            if (w == Gt2Constants.TableEndJump)
            {
                int jumpTgt = tables.GetWtJumpTarget(idx + 1);
                bool isExternalLoop = jumpTgt > 0 && jumpTgt < wtPtr;
                if (isExternalLoop)
                    externalSteps?.Add(wt.Count);
                byte loopRel = jumpTgt <= 0
                    ? (byte)0
                    : (isExternalLoop
                        ? (byte)Math.Clamp(jumpTgt, 1, 255)
                        : (byte)Math.Clamp(jumpTgt - wtPtr + 1, 1, Math.Max(1, wt.Count)));
                wt.Add((Gt2Constants.TableEndJump, loopRel));
                break;
            }
            if (w == 0xF8)
            {
                int jumpTgt = tables.GetWtJumpTarget(idx + 1);
                bool isExternalOp = jumpTgt > 0 && jumpTgt < wtPtr;
                if (isExternalOp)
                    externalSteps?.Add(wt.Count);
                byte relN = jumpTgt <= 0
                    ? (byte)0
                    : (isExternalOp
                        ? (byte)Math.Clamp(jumpTgt, 1, 255)
                        : (byte)Math.Clamp(jumpTgt - wtPtr + 1, 1, 255));
                wt.Add((w, relN));
                idx++;
                step++;
                continue;
            }
            byte relN2 = RelativizeWtOperand(w, n, wtPtr, ptPtr, ftPtr, out bool isExternalOp2);
            if (isExternalOp2)
                externalSteps?.Add(wt.Count);
            wt.Add((w, relN2));
            idx++;
            step++;
        }
        return wt;
    }

    private static List<(byte Wave, byte Note)> CacheCustomWavetableFromTablesLocked(
        int instId,
        SongTables tables,
        InstrumentDef ins)
    {
        var ext = new HashSet<int>();
        var wt = ReadWavetableStepsFromTables(tables, ins.WtPtr, ins.PtPtr, ins.FtPtr, ext);
        if (wt.Count > 0)
        {
            _customWavetables[instId] = wt;
            if (ext.Count > 0)
                _customWavetableExternalSteps[instId] = ext;
            else
                _customWavetableExternalSteps.Remove(instId);
        }
        else
        {
            _customWavetables.Remove(instId);
            _customWavetableExternalSteps.Remove(instId);
        }
        return wt;
    }

    private static void EnterManualModeLocked()
    {
        if (_manualInstrumentMode) return;
        _manualInstrumentMode = true;
        _manualAllowedIds.Clear();
        var tables = _lastTables;
        foreach (var ins in LastSidInstruments)
        {
            _manualAllowedIds.Add(ins.Id);
            if (!_customizedInstruments.ContainsKey(ins.Id))
                _customizedInstruments[ins.Id] = ins.Clone();
            if (tables is not null)
            {
                if (!_customWavetables.ContainsKey(ins.Id) && ins.WtPtr > 0)
                    CacheCustomWavetableFromTablesLocked(ins.Id, tables, ins);
                if (!_customGenomes.ContainsKey(ins.Id))
                {
                    var (g, f, _, _) = GenomeTables.ReadGenomeDetailed(ins, tables);
                    if (g.MaxGateSec <= 0.0f) g.MaxGateSec = 4.0f;
                    _customGenomes[ins.Id] = g;
                    if (ins.IsPerNoteFilter && ins.FtPtr > 0 && f.FiltEnabled != 0 && !_customFilters.ContainsKey(ins.Id))
                        _customFilters[ins.Id] = f;
                }
            }
            if (!_instrumentBaselines.ContainsKey(ins.Id))
                RecordBaselineLocked(ins, "autotune", _customRegressionInfo.GetValueOrDefault(ins.Id), overwrite: false);
        }
    }

    /// <summary>Raised whenever an instrument is manually created, replaced, or edited in Synth/Tracker.</summary>
    public static event Action? InstrumentsCustomized;

    /// <summary>Raised when manual instrument customizations are reset back to auto allocation.</summary>
    public static event Action? InstrumentsReset;

    /// <summary>Clears all manual instrument edits, replacements, and deletions so the next render rebuilds auto instruments.</summary>
    public static void ResetInstrumentCustomizations()
    {
        lock (_stateLock)
        {
            _customizedInstruments.Clear();
            _instrumentBaselines.Clear();
            _instrumentProvenance.Clear();
            _manualAllowedIds.Clear();
            _manualInstrumentMode = false;
            _suppressAutoAllocation = false;
            _customWavetables.Clear();
            _customWavetableExternalSteps.Clear();
            _customGenomes.Clear();
            _customFilters.Clear();
            _customSpeedTable.Clear();
            _hasCustomSpeedTable = false;
            _customFilterTable.Clear();
            _hasCustomFilterTable = false;
            _customRegressionInfo.Clear();
            _variantRules.Clear();
            _activeMixOptimizationLayer = null;
            _mixOptimizedAutotuneOverlay = null;
            _mixOptimizedTables = null;
            _mixOptimizedInstruments = null;
            _mixOptimizedInstIds.Clear();
            _mixCreatedInstIds.Clear();
            ClearPreMixSnapshotLocked();
            _comboPreviousEventInstMap.Clear();
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
        InstrumentsReset?.Invoke();
        InstrumentsCustomized?.Invoke();
    }

    /// <summary>Marks an instrument as user-customized so subsequent preview renders preserve it instead of overwriting it.</summary>
    public static void MarkInstrumentCustomized(InstrumentDef ins)
    {
        ArgumentNullException.ThrowIfNull(ins);
        lock (_stateLock)
        {
            EnterManualModeLocked();
            _manualAllowedIds.Add(ins.Id);
            _customizedInstruments[ins.Id] = ins.Clone();
            int idx = LastSidInstruments.FindIndex(i => i.Id == ins.Id);
            if (idx >= 0)
            {
                var updated = LastSidInstruments.ToList();
                updated[idx] = ins.Clone();
                LastSidInstruments = updated;
            }
            _mixOptimizedInstIds.Remove(ins.Id);
            _mixCreatedInstIds.Remove(ins.Id);
            SyncInstrumentEditToMixOverlayLocked(ins.Id);
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
        InstrumentsCustomized?.Invoke();
    }

    /// <summary>
    /// Removes an instrument (and any unshared extra-layer sub-instruments) from the active list and
    /// customization state.
    /// </summary>
    public static bool DeleteInstrument(int instId)
    {
        lock (_stateLock)
        {
            var target = LastSidInstruments.FirstOrDefault(i => i.Id == instId);
            if (target is null)
                return false;
            EnterManualModeLocked();
            _suppressAutoAllocation = true;

            var idsToRemove = new HashSet<int> { instId };
            if (target.DualLayerInstId > 0)
                idsToRemove.Add(target.DualLayerInstId);
            if (target.ExtraLayers is { Count: > 0 })
            {
                foreach (var ex in target.ExtraLayers)
                    if (ex.InstId > 0) idsToRemove.Add(ex.InstId);
            }

            // Never delete a sub-layer ID if another surviving instrument still references it,
            // unless the user explicitly asked to delete instId itself.
            foreach (var other in LastSidInstruments)
            {
                if (other.Id == instId) continue;
                if (other.DualLayerInstId > 0 && other.DualLayerInstId != instId)
                    idsToRemove.Remove(other.DualLayerInstId);
                if (other.ExtraLayers is { Count: > 0 })
                {
                    foreach (var ex in other.ExtraLayers)
                        if (ex.InstId != instId) idsToRemove.Remove(ex.InstId);
                }
            }
            foreach (var ins in LastSidInstruments)
            {
                if (ins.BakedFromInstId > 0 && idsToRemove.Contains(ins.BakedFromInstId))
                    idsToRemove.Add(ins.Id);
            }

            var remaining = LastSidInstruments.Where(i => !idsToRemove.Contains(i.Id)).ToList();
            foreach (var rem in remaining)
                ClearRemovedLayerRefs(rem, idsToRemove);

            LastSidInstruments = remaining;
            _suppressAutoAllocation = true;
            foreach (int id in idsToRemove)
                RemoveInstrumentStateLocked(id);
            foreach (var cust in _customizedInstruments.Values)
                ClearRemovedLayerRefs(cust, idsToRemove);
            CleanupMixOverlayAfterDeleteLocked(idsToRemove);
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;

            // Re-home any variant group whose header (GroupId) was deleted so remaining members aren't orphaned.
            var remainingIds = remaining.Select(r => r.Id).ToHashSet();
            var orphanedGroups = _variantRules
                .Where(kv => remainingIds.Contains(kv.Key) && kv.Value.GroupId > 0 && !remainingIds.Contains(kv.Value.GroupId))
                .GroupBy(kv => kv.Value.GroupId)
                .ToList();
            foreach (var grp in orphanedGroups)
            {
                var members = remaining.Where(r => _variantRules.TryGetValue(r.Id, out var vr) && vr.GroupId == grp.Key)
                    .OrderBy(r => r.Id)
                    .ToList();
                if (members.Count == 0)
                    continue;
                int newGid = members[0].Id;
                string newGname = string.IsNullOrWhiteSpace(members[0].Name) ? grp.First().Value.GroupName : members[0].Name;
                foreach (var m in members)
                {
                    if (_variantRules.TryGetValue(m.Id, out var vr))
                    {
                        var updatedRule = vr with { GroupId = newGid, GroupName = newGname };
                        _variantRules[m.Id] = updatedRule;
                        m.AutoVariantRule = updatedRule;
                        if (_customizedInstruments.TryGetValue(m.Id, out var custM))
                            custM.AutoVariantRule = updatedRule;
                    }
                }
            }
        }
        InstrumentsCustomized?.Invoke();
        return true;
    }

    /// <summary>
    /// Removes all instruments belonging to <paramref name="groupId"/> (plus any unshared extra-layer
    /// sub-instruments) from the active list, provided at least one instrument outside the group remains.
    /// </summary>
    public static bool DeleteInstrumentGroup(int groupId)
    {
        if (groupId <= 0)
            return false;
        lock (_stateLock)
        {
            var groupMembers = LastSidInstruments
                .Where(i => _variantRules.TryGetValue(i.Id, out var vr) && vr.GroupId == groupId)
                .ToList();
            if (groupMembers.Count == 0)
                return false;
            EnterManualModeLocked();

            var idsToRemove = new HashSet<int>(groupMembers.Select(m => m.Id));
            foreach (var m in groupMembers)
            {
                if (m.DualLayerInstId > 0) idsToRemove.Add(m.DualLayerInstId);
                if (m.ExtraLayers is { Count: > 0 })
                {
                    foreach (var ex in m.ExtraLayers)
                        if (ex.InstId > 0) idsToRemove.Add(ex.InstId);
                }
            }

            foreach (var other in LastSidInstruments)
            {
                if (idsToRemove.Contains(other.Id)) continue;
                if (other.DualLayerInstId > 0) idsToRemove.Remove(other.DualLayerInstId);
                if (other.ExtraLayers is { Count: > 0 })
                {
                    foreach (var ex in other.ExtraLayers)
                        idsToRemove.Remove(ex.InstId);
                }
            }
            foreach (var ins in LastSidInstruments)
            {
                if (ins.BakedFromInstId > 0 && idsToRemove.Contains(ins.BakedFromInstId))
                    idsToRemove.Add(ins.Id);
            }

            var remaining = LastSidInstruments.Where(i => !idsToRemove.Contains(i.Id)).ToList();

            foreach (var rem in remaining)
                ClearRemovedLayerRefs(rem, idsToRemove);

            LastSidInstruments = remaining;
            _suppressAutoAllocation = true;
            foreach (int id in idsToRemove)
                RemoveInstrumentStateLocked(id);
            foreach (var cust in _customizedInstruments.Values)
                ClearRemovedLayerRefs(cust, idsToRemove);
            CleanupMixOverlayAfterDeleteLocked(idsToRemove);
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
        InstrumentsCustomized?.Invoke();
        return true;
    }

    public static List<MidiTrackSummary> InspectTracks(string midiPath)
    {
        var parsed = MidiParser.ParseMidiFull(midiPath, includeInaudibleNotes: true);
        int maxEndTick = parsed.Tracks
            .SelectMany(t => t)
            .Select(n => n.StartTick + Math.Max(1, n.DurTick))
            .DefaultIfEmpty(1)
            .Max();
        var list = new List<MidiTrackSummary>();
        for (int i = 0; i < parsed.Tracks.Count; i++)
        {
            var trk = parsed.Tracks[i];
            if (trk.Count == 0)
                continue;
            int minP = trk.Min(n => n.Pitch);
            int maxP = trk.Max(n => n.Pitch);
            double avgP = trk.Average(n => n.Pitch);
            int prog = trk[0].Program;
            bool isPerc = trk.Any(n => n.RawDrumNote.HasValue) || GmPrograms.AllPercProgs.Contains(prog);
            double startFrac = Math.Clamp(trk.Min(n => n.StartTick) / (double)maxEndTick, 0.0, 1.0);
            double endFrac = Math.Clamp(trk.Max(n => n.StartTick + Math.Max(1, n.DurTick)) / (double)maxEndTick, 0.0, 1.0);
            list.Add(new MidiTrackSummary(i, trk.Count, minP, maxP, prog, isPerc, startFrac, endFrac, avgP));
        }
        return list;
    }

    public static List<StrophePlanEntry> BuildDefaultStrophePlan(ConversionOptions opts)
    {
        var parsed = MidiParser.ParseMidiFull(opts.MidiPath, out var trackPan, includeInaudibleNotes: true);
        var tracks = ApplyTrackFilter(MidiParser.FilterAudibleNotes(parsed.Tracks), opts.TrackOverrides);
        int ms = Math.Clamp(opts.Multispeed, 0, 16);
        double grid = MidiParser.DetectOptimalGrid(tracks, parsed.Division, parsed.MainBpm, multispeed: ms, maxRows: 4000);
        var (baseEvents, _, origTotalRows) = MidiParser.NormalizeAndQuantizeTracks(
            tracks, grid: grid, division: parsed.Division, tempos: parsed.Tempos, multispeed: ms, trackPan: trackPan, numSids: opts.NumSids);
        ConversionPipeline.ApplyTrackRolesToQuantizedEvents(baseEvents, opts.TrackOverrides);

        var meter = MedievalTheory.ExtractMeterAndKey(parsed.Metadata, opts.MidiPath, baseEvents, parsed.Division, (int)Math.Round(grid));
        var qEvs = baseEvents;
        int totRows = origTotalRows;
        if (opts.Accompany != AccompanimentMode.Off)
        {
            var registry = AccompanimentStyleRegistry.CreateDefault();
            var ctx = new AccompanimentContext
            {
                Events = qEvs,
                TotalRows = totRows,
                Division = parsed.Division,
                Grid = (int)Math.Round(grid),
                MidiPath = opts.MidiPath,
                Metadata = parsed.Metadata,
                NumSids = opts.NumSids,
                Force = opts.Accompany == AccompanimentMode.On,
                BarRows = meter.BarRows,
                BeatRows = meter.BeatRows,
                TsNum = meter.TsNum,
                TsDen = meter.TsDen,
                IsCompoundTriple = meter.IsCompoundDuple,
            };
            var style = registry.Resolve(opts.AccompanyStyle, ctx);
            var accRes = style.Generate(ctx);
            qEvs = accRes.Events;
            if (accRes.TotalRows > 0) totRows = accRes.TotalRows;
        }

        return MedievalTheory.BuildDefaultStrophePlan(qEvs, totRows, opts.Strophes);
    }

    public static PreviewTimelineMeta EstimateTimelineMeta(ConversionOptions opts)
    {
        var parsed = MidiParser.ParseMidiFull(opts.MidiPath, out var trackPan, includeInaudibleNotes: true);
        var tracks = ApplyTrackFilter(MidiParser.FilterAudibleNotes(parsed.Tracks), opts.TrackOverrides);
        int ms = Math.Clamp(opts.Multispeed, 0, 16);
        double grid = MidiParser.DetectOptimalGrid(tracks, parsed.Division, parsed.MainBpm, multispeed: ms, maxRows: 6000);
        var (baseEvents, _, origTotalRows) = MidiParser.NormalizeAndQuantizeTracks(
            tracks, grid: grid, division: parsed.Division, tempos: parsed.Tempos, multispeed: ms, trackPan: trackPan, numSids: Math.Clamp(opts.NumSids, 1, 3));
        var meter = MedievalTheory.ExtractMeterAndKey(parsed.Metadata, opts.MidiPath, baseEvents, parsed.Division, (int)Math.Round(grid));
        double domUs = parsed.MainBpm > 10.0 ? (60_000_000.0 / parsed.MainBpm) : 500_000.0;
        double secPerRow = Math.Clamp((grid / Math.Max(1, parsed.Division)) * (domUs / 1_000_000.0), 0.04, 0.40);

        int barRowsEff = Math.Max(4, meter.BarRows);
        int stropheCount = Math.Max(1, opts.StrophePlan?.Count ?? (opts.Strophes is >= 1 ? opts.Strophes.Value : (origTotalRows <= 330 ? 3 : 2)));
        int barsPerStrophe = Math.Max(1, (int)Math.Ceiling(origTotalRows / (double)barRowsEff));
        int totalBars = barsPerStrophe * stropheCount;
        double barDurSec = barRowsEff * secPerRow;
        var meta = new PreviewTimelineMeta(
            barsPerStrophe,
            stropheCount,
            totalBars,
            totalBars * barDurSec,
            barDurSec,
            meter.TsNum,
            meter.TsDen);
        LastTimelineMeta = meta;
        return meta;
    }

    public static ulong LoadMidiPreview(
        string midiPath,
        string? sf2Path,
        IReadOnlyList<TrackOverride>? trackOverrides = null,
        IReadOnlySet<int>? activeTracks = null)
    {
        var parsed = MidiParser.ParseMidiFull(midiPath, includeInaudibleNotes: true);
        var byTrack = trackOverrides?.ToDictionary(o => o.TrackIndex);
        var tempos = parsed.Tempos.OrderBy(t => t.Tick).ToList();
        int div = Math.Max(1, parsed.Division);

        double TickToSec(int tick)
        {
            if (tempos.Count == 0)
            {
                double bpm = parsed.MainBpm > 0 ? parsed.MainBpm : 120.0;
                return (tick / (double)div) * (60.0 / bpm);
            }
            double sec = 0.0;
            int prevTick = 0;
            int curTempoUs = tempos[0].TempoUs;
            foreach (var (tTick, tUs) in tempos)
            {
                if (tick <= tTick)
                    break;
                if (tTick > prevTick)
                {
                    sec += ((tTick - prevTick) / (double)div) * (curTempoUs / 1_000_000.0);
                    prevTick = tTick;
                }
                curTempoUs = tUs;
            }
            if (tick > prevTick)
                sec += ((tick - prevTick) / (double)div) * (curTempoUs / 1_000_000.0);
            return sec;
        }

        var notes = new List<NativeMidiPreviewNote>(1024);
        var ctrls = new List<NativeMidiPreviewCtrl>(1024);
        var timeline = new List<PreviewNoteEvent>(1024);
        var emittedSynthChCtrls = new HashSet<int>();
        var emittedPercSourceCtrls = new HashSet<int>();
        int melodicChCounter = 0;
        for (int ti = 0; ti < parsed.Tracks.Count; ti++)
        {
            if (activeTracks is not null && !activeTracks.Contains(ti))
                continue;
            TrackOverride? ov = null;
            if (byTrack is not null && byTrack.TryGetValue(ti, out ov) && !ov.Enabled)
                continue;

            var trk = parsed.Tracks[ti];
            if (trk.Count == 0)
                continue;

            int sourceCh = ti < parsed.TrackChannels.Count ? parsed.TrackChannels[ti] : -1;
            bool isSourcePerc = sourceCh == 9 || trk.Any(n => n.RawDrumNote.HasValue);
            bool isPerc = ov?.Role == TrackRoleOverride.Percussion || isSourcePerc;
            bool melodicOverflow = false;
            int ch;
            if (isPerc)
            {
                ch = 9;
            }
            else
            {
                ch = melodicChCounter++;
                if (ch >= 9) ch++;
                if (ch > 15)
                {
                    ch = 15;
                    melodicOverflow = true;
                }
            }

            if (ti < parsed.TrackChannelEvents.Count)
            {
                if (isPerc)
                {
                    // Only forward genuine percussion-channel events (never redirect melodic bends onto ch9),
                    // and emit each shared source channel's stream once to avoid duplicated CCs/bends.
                    if (isSourcePerc && sourceCh == 9 && emittedPercSourceCtrls.Add(sourceCh))
                        ctrls.AddRange(BuildMidiPreviewControls(parsed.TrackChannelEvents[ti], ch, TickToSec));
                }
                else if (!melodicOverflow && emittedSynthChCtrls.Add(ch))
                {
                    ctrls.AddRange(BuildMidiPreviewControls(parsed.TrackChannelEvents[ti], ch, TickToSec));
                }
            }

            foreach (var n in trk)
            {
                double startSec = TickToSec(n.StartTick);
                double endSec = TickToSec(n.StartTick + Math.Max(1, n.DurTick));
                double durSec = Math.Max(0.03, endSec - startSec);
                int prog = ov?.ProgramOverride ?? n.Program;
                int clampedPitch = Math.Clamp(n.Pitch, 0, 127);
                int clampedProg = Math.Clamp(prog, 0, 127);
                notes.Add(new NativeMidiPreviewNote
                {
                    StartSec = (float)startSec,
                    DurSec = (float)durSec,
                    Channel = ch,
                    Pitch = ResolveMidiPreviewPitch(n, isPerc),
                    Vel = Math.Clamp(n.Velocity, 1, 127),
                    Prog = clampedProg,
                });
                PitchCurveSample[]? midiPitchCurve = null;
                if (!isPerc && n.PitchBendCurve is { Count: > 0 } pbCurve)
                    midiPitchCurve = BuildMidiNotePitchCurve(n.StartTick, n.StartTick + Math.Max(1, n.DurTick), startSec, endSec, clampedPitch, pbCurve, TickToSec);
                timeline.Add(new PreviewNoteEvent(startSec, startSec + durSec, ti % 9, clampedPitch, isPerc ? (byte)0x81 : (byte)0x21, clampedProg, PitchCurve: midiPitchCurve));
            }
        }

        LastSidPreviewChipCount = 0;
        LastPreviewTimeline = timeline;
        if (notes.Count == 0)
        {
            NativeDsp.chipforge_audio_stop();
            return 0;
        }

        var arr = notes.ToArray();
        var ctrlArr = ctrls.ToArray();
        fixed (NativeMidiPreviewNote* pNotes = arr)
        fixed (NativeMidiPreviewCtrl* pCtrls = ctrlArr)
        {
            return (ulong)NativeDsp.chipforge_audio_load_midi_preview(
                string.IsNullOrWhiteSpace(sf2Path) ? null : sf2Path,
                pNotes,
                (nuint)arr.Length,
                pCtrls,
                (nuint)ctrlArr.Length,
                DefaultSampleRate);
        }
    }

    /// <summary>
    /// Pitch sent to the SoundFont: percussion notes carry the original GM drum key (<see cref="MidiNoteRaw.RawDrumNote"/>);
    /// <see cref="MidiNoteRaw.Pitch"/> is only the SID-oriented remapped pitch and would select the wrong drum sample.
    /// </summary>
    internal static int ResolveMidiPreviewPitch(MidiNoteRaw n, bool isPerc) =>
        Math.Clamp(isPerc && n.RawDrumNote.HasValue ? n.RawDrumNote.Value : n.Pitch, 0, 127);

    /// <summary>Converts the source-file controller / pitch-bend events of one channel into timed preview events.</summary>
    internal static IEnumerable<NativeMidiPreviewCtrl> BuildMidiPreviewControls(
        IReadOnlyList<MidiChannelEvent> events,
        int synthChannel,
        Func<int, double> tickToSec)
    {
        foreach (var e in events)
        {
            yield return new NativeMidiPreviewCtrl
            {
                TimeSec = (float)tickToSec(e.Tick),
                Channel = synthChannel,
                Kind = e.IsPitchBend ? NativeMidiPreviewCtrl.KindPitchBend : NativeMidiPreviewCtrl.KindControlChange,
                Number = e.IsPitchBend ? 0 : e.Number,
                Value = e.Value,
            };
        }
    }

    internal readonly record struct PreparedSidAllocation(
        AllocationResult Alloc,
        int TotRows,
        double SecPerRow,
        MeterAndKeyInfo Meter,
        int? StropheStrideRows,
        int OrigTotalRows,
        int NumSids,
        string[] ChipModels,
        int Ms,
        double[]? RowTimesSec = null,
        long StateEpoch = 0);

    private static string ComputeStructuralAllocKey(ConversionOptions opts)
    {
        static string FormatBarOverrides(IReadOnlyList<BarOverride>? bars)
        {
            if (bars is not { Count: > 0 }) return "";
            return string.Join(",", bars.Select(b =>
                $"{b.StartBar}-{b.EndBar}:{b.Muted?.ToString() ?? "-"}:{b.SidInstrumentId?.ToString() ?? "-"}:{b.OctaveShift?.ToString() ?? "-"}:{(b.DynamicsScale.HasValue ? Math.Round(b.DynamicsScale.Value, 2).ToString(CultureInfo.InvariantCulture) : "-")}:{(b.ActivityScale.HasValue ? Math.Round(b.ActivityScale.Value, 2).ToString(CultureInfo.InvariantCulture) : "-")}:{b.OrnamentLevel?.ToString() ?? "-"}:{b.StereoPan?.ToString() ?? "-"}"));
        }

        var trkParts = opts.TrackOverrides is { Count: > 0 }
            ? string.Join(";", opts.TrackOverrides.OrderBy(t => t.TrackIndex).Select(t =>
                $"{t.TrackIndex}:{(t.Enabled ? 1 : 0)}:{t.ProgramOverride?.ToString() ?? "-"}:{(int)t.Role}:{t.SidFontEntryId ?? "-"}:{t.SidFontTierKind ?? "-"}"))
            : "";
        var planParts = opts.StrophePlan is { Count: > 0 }
            ? string.Join("|", opts.StrophePlan.Select(s =>
                $"{s.LeadMuted}:{s.LeadProgramOverride}:{s.LeadSidInstrumentId}:{s.LeadStereoPan}:{s.LeadOctaveShift}:{Math.Round(s.LeadDynamicsScale, 2).ToString(CultureInfo.InvariantCulture)}:{s.LeadOrnamentLevel}:[{FormatBarOverrides(s.LeadBarOverrides)}]:{string.Join(",", s.AccompanimentSlots.Select(sl => $"{sl.RoleId}:{sl.SourceTrackIndex}:{sl.ProgramOverride}:{sl.SidInstrumentId}:{sl.OctaveShift}:{sl.StereoPan}:{Math.Round(sl.DynamicsScale, 2).ToString(CultureInfo.InvariantCulture)}:{Math.Round(sl.ActivityScale, 2).ToString(CultureInfo.InvariantCulture)}:{sl.OrnamentLevel}:{sl.Muted}:[{FormatBarOverrides(sl.BarOverrides)}]"))}"))
            : "";
        string sidModelsKey = opts.SidModels is { Length: > 0 } ? string.Join(",", opts.SidModels) : "";
        string sidFontStackKey = opts.SidFontStack is { } stack
            ? $"{stack.Packs.Count}:{string.Join(",", stack.Packs.Select(p => $"{p.Manifest.Id}:{p.Manifest.Name}:{p.Manifest.Version}:{p.Manifest.UpdatedUtc}:{p.Bank.Entries.Count}"))}"
            : "";
        string audioRefMapKey = opts.AudioRefMap is { } arm
            ? $"{arm.Melodic.Count}:{arm.Drums.Count}:{string.Join(",", arm.Melodic.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value.Count}"))}:{string.Join(",", arm.Drums.Keys.OrderBy(k => k))}"
            : "";
        string manualKey;
        string variantKey;
        string mixKey;
        lock (_stateLock)
        {
            manualKey = (_manualInstrumentMode
                ? $"M:{string.Join(",", _manualAllowedIds.OrderBy(x => x))}"
                : "A") + (_suppressAutoAllocation ? "|S1" : "|S0");
            variantKey = _variantRules.Count == 0
                ? ""
                : string.Join(";", _variantRules.OrderBy(kv => kv.Key).Select(kv =>
                {
                    var r = kv.Value;
                    return $"{kv.Key}={r.GroupId}:{r.GroupName}:{r.MinPitch}-{r.MaxPitch}:{r.MinVelocity}-{r.MaxVelocity}:{r.MinDurationSec.ToString("R", CultureInfo.InvariantCulture)}-{r.MaxDurationSec.ToString("R", CultureInfo.InvariantCulture)}:{r.Articulation}";
                }));
            mixKey = _mixOptimizedAutotuneOverlay is not null
                ? $"MIX1:{_activeMixOptimizationLayer?.AppliedUtc ?? "1"}:{_activeMixOptimizationLayer?.Effort ?? ""}"
                : (_activeMixOptimizationLayer is { IsActive: true } al
                    ? $"MIXL:{al.AppliedUtc ?? "1"}:{al.Effort}"
                    : "MIX0");
        }
        return string.Join("||",
            opts.MidiPath, opts.NumSids, opts.SidModel, sidModelsKey, opts.Multispeed,
            opts.Accompany, opts.AccompanyStyle, opts.Strophes, opts.VoiceAlloc,
            opts.Reverb?.ToString() ?? "auto", opts.AudibilityMode,
            Math.Round(opts.Brightness, 3).ToString(CultureInfo.InvariantCulture), opts.FilterRouting, opts.Layering,
            opts.SidFontPath ?? "", sidFontStackKey, opts.SoundFontPath ?? "",
            opts.AudioRefMapPath ?? "", audioRefMapKey,
            opts.MaxRamBytes?.ToString(CultureInfo.InvariantCulture) ?? "",
            opts.Autotune, opts.AutotuneAlways,
            opts.AutotuneEffort?.ToString() ?? "",
            opts.AutotuneIterations.ToString(CultureInfo.InvariantCulture),
            opts.AutotuneSeed.ToString(CultureInfo.InvariantCulture),
            opts.StereoStage,
            opts.TrackerTempo?.ToString(CultureInfo.InvariantCulture) ?? "",
            opts.NoMasterVol,
            opts.VideoStandard,
            trkParts, planParts, manualKey, variantKey, mixKey);
    }

    private static TrackerRow[][] CloneChRows(TrackerRow[][] src)
    {
        var copy = new TrackerRow[src.Length][];
        for (int ch = 0; ch < src.Length; ch++)
        {
            copy[ch] = new TrackerRow[src[ch].Length];
            Array.Copy(src[ch], copy[ch], src[ch].Length);
        }
        return copy;
    }

    private static SongTables CloneTables(SongTables src) => src.Clone();

    public static void SetTrackerSnapshot(PreviewTrackerSnapshot? snapshot)
    {
        lock (_stateLock)
        {
            LastTrackerSnapshot = snapshot;
            _stateEpoch++;
        }
    }

    internal static PreparedSidAllocation PrepareSidAllocation(ConversionOptions opts)
    {
        long capturedEpoch;
        string structKey = ComputeStructuralAllocKey(opts);
        PreparedSidAllocation? cachedPrep = null;
        lock (_stateLock)
        {
            capturedEpoch = _stateEpoch;
            if (_lastPreparedAlloc is { } cached && string.Equals(_lastPreparedStructKey, structKey, StringComparison.Ordinal))
                cachedPrep = cached;
        }
        PreparedSidAllocation basePrep;
        if (cachedPrep is { } hit)
        {
            basePrep = hit;
        }
        else
        {
            basePrep = PrepareSidAllocationCore(opts);
            lock (_stateLock)
            {
                if (_stateEpoch == capturedEpoch)
                {
                    _lastPreparedAlloc = basePrep;
                    _lastPreparedStructKey = structKey;
                }
            }
        }

        var chRows = CloneChRows(basePrep.Alloc.ChRows);
        var instruments = basePrep.Alloc.Instruments.Select(i => i.Clone()).ToList();
        var tables = CloneTables(basePrep.Alloc.Tables);
        var sounding = basePrep.Alloc.SoundingEvents?.ToList();

        bool manualMode;
        lock (_stateLock)
            manualMode = _manualInstrumentMode;

        bool is6581 = basePrep.ChipModels.Length > 0
            && basePrep.ChipModels[0].Contains("6581", StringComparison.OrdinalIgnoreCase);
        ApplyCustomizedInstruments(instruments, tables, is6581);

        int effTotRows = basePrep.TotRows;
        double[]? rowTimes = basePrep.RowTimesSec;
        bool hasMutArr = opts.MutableArrangement is { Patterns.Count: > 0 };
        bool hasOverrides = opts.TrackerOverrides is { Count: > 0 };
        if (opts.MutableArrangement is { Patterns.Count: > 0 } mutArr)
            chRows = mutArr.ExpandToChannelRows(basePrep.NumSids * 3, out effTotRows);
        TrackerCellOverride.ApplyTo(chRows, opts.TrackerOverrides);

        var preservedIds = CollectPreservedInstrumentIds(opts, instruments);
        CompactUsedInstruments(chRows, instruments, preservedIds, keepStableIds: manualMode || hasMutArr);
        Stage3Fx.EnforceAllChipsZeroFilterConflicts(chRows, instruments, tables, basePrep.NumSids, effTotRows);

        if (hasMutArr || hasOverrides)
            rowTimes = ComputeSidAllocationRowTimes(chRows, tables, effTotRows, basePrep.Ms, opts.VideoStandard, basePrep.SecPerRow);

        var finalAlloc = new AllocationResult(chRows, instruments, tables, sounding, basePrep.Alloc.ChipMasterVolTimeline);
        return basePrep with { Alloc = finalAlloc, TotRows = effTotRows, RowTimesSec = rowTimes, StateEpoch = capturedEpoch };
    }

    private static double[] ComputeSidAllocationRowTimes(
        TrackerRow[][] chRows,
        SongTables tables,
        int totalRows,
        int ms,
        VideoStandard videoStandard,
        double fallbackSecPerRow)
    {
        double frameHz = videoStandard == VideoStandard.Ntsc ? GmPrograms.NtscFps : GmPrograms.PalFps;
        double tickHz = frameHz * (ms == 0 ? 0.5 : Math.Max(1, ms));
        int fallbackTicks = Math.Clamp((int)Math.Round(fallbackSecPerRow * tickHz), 2, 127);
        return SngReader.ComputeRowTimestamps(chRows, tables, totalRows, tickHz, fallbackTicks);
    }

    private static double RowTimeAt(double[]? rowTimes, int row, double fallbackSecPerRow)
    {
        if (rowTimes is { Length: > 0 })
        {
            if (row <= 0) return rowTimes[0];
            if (row < rowTimes.Length) return rowTimes[row];
            return rowTimes[^1] + (row - (rowTimes.Length - 1)) * fallbackSecPerRow;
        }
        return row * fallbackSecPerRow;
    }

    private sealed record ArrangedMidiData(
        ParsedMidi Parsed,
        double Grid,
        int MinT,
        int OrigTotalRows,
        MeterAndKeyInfo Meter,
        double SecPerRow,
        List<QuantizedEvent> QEvs,
        int TotRows,
        int? StropheStrideRows,
        int NumSids,
        string[] ChipModels,
        int Ms,
        SidFontStack? SidFontStack,
        AudioRefMap? AudioRefMap,
        bool UseAutotunePipeline);

    private static ArrangedMidiData ArrangeMidiForAllocation(ConversionOptions opts, bool suppressAuto = false)
    {
        var parsed = MidiParser.ParseMidiFull(opts.MidiPath, out var trackPan, includeInaudibleNotes: true);
        var tracks = ApplyTrackFilter(MidiParser.FilterAudibleNotes(parsed.Tracks), opts.TrackOverrides);
        int ms = Math.Clamp(opts.Multispeed, 0, 16);
        int numSids = Math.Clamp(opts.NumSids, 1, 3);

        double grid = MidiParser.DetectOptimalGrid(tracks, parsed.Division, parsed.MainBpm, multispeed: ms, maxRows: 6000);
        var (baseEvents, minT, origTotalRows) = MidiParser.NormalizeAndQuantizeTracks(
            tracks, grid: grid, division: parsed.Division, tempos: parsed.Tempos, multispeed: ms, trackPan: trackPan, numSids: numSids);
        ConversionPipeline.ApplyTrackRolesToQuantizedEvents(baseEvents, opts.TrackOverrides);

        var meter = MedievalTheory.ExtractMeterAndKey(parsed.Metadata, opts.MidiPath, baseEvents, parsed.Division, (int)Math.Round(grid));
        double domUs = parsed.MainBpm > 10.0 ? (60_000_000.0 / parsed.MainBpm) : 500_000.0;
        double secPerRow = Math.Clamp((grid / Math.Max(1, parsed.Division)) * (domUs / 1_000_000.0), 0.04, 0.40);

        var qEvs = baseEvents;
        int totRows = origTotalRows;
        string resolvedStyle = "none";

        var (isNeutralPlan, hasActiveSynthSlotInPlan, shouldRunAccompaniment, shouldExpandStrophes) =
            MedievalTheory.EvaluateAccompanimentAndStropheGating(opts.StrophePlan, opts.Accompany, opts.Strophes);

        if (shouldRunAccompaniment)
        {
            var registry = AccompanimentStyleRegistry.CreateDefault();
            var ctx = new AccompanimentContext
            {
                Events = qEvs,
                TotalRows = totRows,
                Division = parsed.Division,
                Grid = (int)Math.Round(grid),
                MidiPath = opts.MidiPath,
                Metadata = parsed.Metadata,
                NumSids = numSids,
                Force = opts.Accompany == AccompanimentMode.On || hasActiveSynthSlotInPlan,
                BarRows = meter.BarRows,
                BeatRows = meter.BeatRows,
                TsNum = meter.TsNum,
                TsDen = meter.TsDen,
                IsCompoundTriple = meter.IsCompoundDuple,
            };
            var style = registry.Resolve(opts.AccompanyStyle, ctx);
            var accRes = style.Generate(ctx);
            qEvs = accRes.Events;
            resolvedStyle = accRes.ResolvedStyleId;
            if (accRes.TotalRows > 0) totRows = accRes.TotalRows;
        }

        int? stropheStrideRows = null;
        if (shouldExpandStrophes)
        {
            var effectivePlan = isNeutralPlan
                ? null
                : ConversionPipeline.SanitizePlanForAccompanyMode(opts.StrophePlan, opts.Accompany);
            var stropheRes = MedievalTheory.ExpandShortPieceStrophes(
                qEvs, origTotalRows, parsed.Division, (int)Math.Round(grid), opts.MidiPath, parsed.Metadata, resolvedStyle, numSids,
                forcedStrophes: opts.Strophes, strophePlan: effectivePlan);
            qEvs = stropheRes.Events;
            totRows = stropheRes.NewTotalRows;
            stropheStrideRows = stropheRes.StropheStride;
        }

        var chipModels = DualSid.ResolveSidModels(
            opts.SidModel.ToCliString(),
            numSids,
            opts.SidModels?.Select(m => m.ToCliString()));
        SidFontStack? sidFontStack = suppressAuto ? null : (opts.SidFontStack ?? SidFontStack.LoadFromPathSpec(opts.SidFontPath));
        AudioRefMap? audioRefMap = suppressAuto ? null : (opts.AudioRefMap
            ?? (string.IsNullOrWhiteSpace(opts.AudioRefMapPath) ? null : AudioRefMap.Load(opts.AudioRefMapPath)));
        bool useAutotunePipeline = opts.Autotune
            || opts.SidFontStack is not null
            || !string.IsNullOrWhiteSpace(opts.SidFontPath)
            || opts.AudioRefMap is not null
            || !string.IsNullOrWhiteSpace(opts.AudioRefMapPath);

        return new ArrangedMidiData(
            parsed, grid, minT, origTotalRows, meter, secPerRow, qEvs, totRows,
            stropheStrideRows, numSids, chipModels, ms, sidFontStack, audioRefMap, useAutotunePipeline);
    }

    private sealed class MixOverlayAutotuneHook(
        AutotuneResult overlay,
        SongTables? overlayTables,
        IReadOnlyList<InstrumentDef>? overlayInstruments) : IAutotuneHook
    {
        public AutotuneResult AutotuneSongInstruments(AutotuneRequest request)
        {
            if (overlayTables is not null)
                request.Tables.CopyFrom(overlayTables);

            if (overlayInstruments is { Count: > 0 })
            {
                int maxId = overlayInstruments.Max(i => i.Id);
                request.Instruments.Clear();
                for (int id = 1; id <= maxId; id++)
                    request.Instruments.Add(new InstrumentDef { Id = id, Name = $"Slot #{id:D2}" });
                foreach (var ins in overlayInstruments)
                {
                    if (ins.Id >= 1 && ins.Id <= request.Instruments.Count)
                        request.Instruments[ins.Id - 1] = ins.Clone();
                }
            }

            // Ensure InstMap has fallback program mappings from overlayInstruments if empty (e.g. after .chipforge reload).
            var effInstMap = new Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int>(overlay.InstMap);
            if (effInstMap.Count == 0 && overlayInstruments is { Count: > 0 })
            {
                var secondaryIds = new HashSet<int>();
                foreach (var ins in overlayInstruments)
                {
                    if (ins.DualLayerInstId > 0) secondaryIds.Add(ins.DualLayerInstId);
                    if (ins.ExtraLayers is { Count: > 0 })
                        foreach (var ex in ins.ExtraLayers)
                            if (ex.InstId > 0) secondaryIds.Add(ex.InstId);
                }
                foreach (var ins in overlayInstruments)
                {
                    if (ins.BaseProg is int bp && !secondaryIds.Contains(ins.Id) && !ins.IsSongLocalCombo)
                    {
                        string pk = bp.ToString(CultureInfo.InvariantCulture);
                        effInstMap.TryAdd((null, pk, null, null, null), ins.Id);
                    }
                }
            }

            // Detect grid or strophe count changes (e.g. Pipeline 2800/12000 grid, gridTry, Tier 2, or RamBudgetAdvisor.TryAutoFit).
            // If event count or total row span diverged, drop shifted ev.Id keys (falling back to ProgKey InstMap)
            // and proportionally rescale Sections and ChipMasterVolTimeline to the active row span.
            int reqMaxRow = request.ActiveCleanEvents.Count > 0 ? request.ActiveCleanEvents.Max(e => e.R1) : 1;
            int ovMaxRow = overlay.Sections.Count > 0 ? overlay.Sections[^1].R1 : reqMaxRow;
            bool eventIdsAligned = overlay.EventInstMap is { Count: > 0 } eim
                && request.ActiveCleanEvents.Count > 0
                && Math.Abs(eim.Count - request.ActiveCleanEvents.Count) <= Math.Max(2, request.ActiveCleanEvents.Count / 20)
                && Math.Abs(reqMaxRow - ovMaxRow) <= Math.Max(4, ovMaxRow / 10);

            if (eventIdsAligned && effInstMap.Count == overlay.InstMap.Count)
                return overlay;

            double rowScale = ovMaxRow > 0 ? reqMaxRow / (double)ovMaxRow : 1.0;
            var rescaledSections = overlay.Sections
                .Select(s => (
                    R0: Math.Clamp((int)Math.Round(s.R0 * rowScale), 0, Math.Max(0, reqMaxRow - 1)),
                    R1: Math.Clamp((int)Math.Round(s.R1 * rowScale), 1, Math.Max(1, reqMaxRow))))
                .ToList();
            Dictionary<(int ChipIdx, int Row), byte>? rescaledVols = null;
            if (overlay.ChipMasterVolTimeline is { Count: > 0 } cvol)
            {
                rescaledVols = [];
                foreach (var ((chip, r), vol) in cvol)
                {
                    int nr = Math.Clamp((int)Math.Round(r * rowScale), 0, Math.Max(0, reqMaxRow - 1));
                    rescaledVols[(chip, nr)] = vol;
                }
            }

            return new AutotuneResult
            {
                InstMap = effInstMap,
                EventInstMap = eventIdsAligned ? overlay.EventInstMap : null,
                Sections = rescaledSections,
                ChipAffinityMap = overlay.ChipAffinityMap,
                SectionFtPtrs = overlay.SectionFtPtrs,
                SectionFtPtrsByChip = overlay.SectionFtPtrsByChip,
                PercInstMap = overlay.PercInstMap,
                LufsProfiles = overlay.LufsProfiles,
                DryTwinMap = overlay.DryTwinMap,
                PhraseDryTwinTracksByChip = overlay.PhraseDryTwinTracksByChip,
                ChipMasterVolTimeline = rescaledVols,
            };
        }
    }

    private sealed class RestoredLayerAutotuneHook(
        IAutotuneHook? inner,
        ProjectMixOptimizationLayer layer) : IAutotuneHook
    {
        public AutotuneResult AutotuneSongInstruments(AutotuneRequest request)
        {
            var baseRes = inner?.AutotuneSongInstruments(request) ?? new AutotuneResult();
            var volTimeline = baseRes.ChipMasterVolTimeline is not null
                ? new Dictionary<(int ChipIdx, int Row), byte>(baseRes.ChipMasterVolTimeline)
                : new Dictionary<(int ChipIdx, int Row), byte>();
            foreach (var dec in layer.PhraseDecisions)
            {
                foreach (var (chipIdx, vol) in dec.ChipMasterVols)
                    volTimeline[(chipIdx, dec.StartRow)] = Math.Clamp(vol, (byte)1, (byte)15);
            }
            return new AutotuneResult
            {
                InstMap = baseRes.InstMap,
                EventInstMap = baseRes.EventInstMap,
                Sections = baseRes.Sections,
                ChipAffinityMap = baseRes.ChipAffinityMap,
                SectionFtPtrs = baseRes.SectionFtPtrs,
                SectionFtPtrsByChip = baseRes.SectionFtPtrsByChip,
                PercInstMap = baseRes.PercInstMap,
                LufsProfiles = baseRes.LufsProfiles,
                DryTwinMap = baseRes.DryTwinMap,
                PhraseDryTwinTracksByChip = baseRes.PhraseDryTwinTracksByChip,
                ChipMasterVolTimeline = volTimeline.Count > 0 ? volTimeline : null,
                State = baseRes.State,
            };
        }
    }

    private sealed class CapturingAutotuneHook(IAutotuneHook? inner) : IAutotuneHook
    {
        public IReadOnlyList<QuantizedEvent> CapturedCleanEvents { get; private set; } = [];
        public IReadOnlyList<QuantizedEvent> CapturedPercEvents { get; private set; } = [];
        public AutotuneResult? CapturedResult { get; private set; }

        public AutotuneResult AutotuneSongInstruments(AutotuneRequest request)
        {
            CapturedCleanEvents = request.ActiveCleanEvents.Select(e => e.Clone()).ToList();
            CapturedPercEvents = request.PercEvents.Select(e => e.Clone()).ToList();
            var res = inner?.AutotuneSongInstruments(request) ?? new AutotuneResult();
            CapturedResult = res;
            return res;
        }
    }

    private static PreparedSidAllocation PrepareSidAllocationCore(
        ConversionOptions opts,
        bool ignoreMixOverlay = false,
        IAutotuneHook? hookOverride = null)
    {
        bool suppressAuto;
        List<InstrumentDef>? preseeded = null;
        Dictionary<int, IReadOnlyList<(byte Wave, byte Note)>>? preseededWavetables = null;
        AutotuneResult? activeMixOverlay;
        SongTables? activeMixTables;
        List<InstrumentDef>? activeMixInstruments;
        ProjectMixOptimizationLayer? activeMixLayer;
        lock (_stateLock)
        {
            suppressAuto = _suppressAutoAllocation;
            activeMixOverlay = (!ignoreMixOverlay && !suppressAuto) ? _mixOptimizedAutotuneOverlay : null;
            activeMixTables = activeMixOverlay is not null ? _mixOptimizedTables : null;
            activeMixInstruments = activeMixOverlay is not null ? _mixOptimizedInstruments : null;
            activeMixLayer = (!ignoreMixOverlay && !suppressAuto) ? _activeMixOptimizationLayer : null;
            if (activeMixOverlay is null && _customizedInstruments.Count > 0)
            {
                preseeded = _customizedInstruments.Values.OrderBy(i => i.Id).Select(i => i.Clone()).ToList();
                if (_customWavetables.Count > 0)
                {
                    preseededWavetables = new Dictionary<int, IReadOnlyList<(byte Wave, byte Note)>>(_customWavetables.Count);
                    foreach (var (id, wt) in _customWavetables)
                        preseededWavetables[id] = wt.ToArray();
                }
            }
        }

        var arr = ArrangeMidiForAllocation(opts, suppressAuto);
        string sidModelStr = arr.ChipModels[0];
        bool arrIs6581 = sidModelStr.Contains("6581", StringComparison.OrdinalIgnoreCase);
        lock (_stateLock)
            _lastIs6581 = arrIs6581;
        bool useAutotunePipeline = arr.UseAutotunePipeline;
        IAutotuneHook? autotuneHook;
        if (hookOverride is not null)
        {
            autotuneHook = hookOverride;
            useAutotunePipeline = true;
        }
        else if (activeMixOverlay is not null)
        {
            autotuneHook = new MixOverlayAutotuneHook(activeMixOverlay, activeMixTables, activeMixInstruments);
            useAutotunePipeline = true;
        }
        else if (activeMixLayer is { IsActive: true, PhraseDecisions.Count: > 0 } && !suppressAuto)
        {
            var baseHook = ConversionPipeline.CreateEffectiveAutotuneHook(opts, arr.SidFontStack, arr.AudioRefMap);
            autotuneHook = new RestoredLayerAutotuneHook(baseHook, activeMixLayer);
            useAutotunePipeline = true;
        }
        else
        {
            autotuneHook = suppressAuto ? null : ConversionPipeline.CreateEffectiveAutotuneHook(opts, arr.SidFontStack, arr.AudioRefMap);
        }

        var alloc = ChannelAllocator.AllocateThreeChannels(
            arr.QEvs, arr.TotRows,
            returnSounding: true,
            autotune: useAutotunePipeline,
            secPerRow: arr.SecPerRow,
            sidModel: sidModelStr,
            barRows: arr.Meter.BarRows,
            autotuneHook: autotuneHook,
            multispeed: arr.Ms,
            reverb: opts.Reverb,
            maxRamBytes: opts.MaxRamBytes,
            voiceAlloc: opts.VoiceAlloc.ToCliString(),
            brightness: opts.Brightness,
            filterRouting: opts.FilterRouting.ToCliString(),
            audibilityMode: opts.AudibilityMode.ToCliString(),
            layering: opts.Layering,
            numSids: arr.NumSids,
            sidModels: arr.ChipModels,
            stereoStage: opts.StereoStage.ToCliString(),
            allowClassicFallback: false,
            preseededInstruments: preseeded,
            preseededWavetables: preseededWavetables,
            isNtsc: opts.VideoStandard == VideoStandard.Ntsc,
            noMasterVol: opts.NoMasterVol);

        ChannelAllocator.ApplyExpressiveMidiTempos(
            alloc.ChRows, arr.Parsed.Tempos, arr.MinT, arr.Grid, arr.Parsed.Division, arr.TotRows,
            overrideTempo: opts.TrackerTempo,
            origTotalRows: arr.OrigTotalRows,
            stropheStride: arr.StropheStrideRows,
            enableMicroEq: true,
            tables: alloc.Tables,
            multispeed: arr.Ms,
            instruments: alloc.Instruments,
            isNtsc: opts.VideoStandard == VideoStandard.Ntsc);

        double[] rowTimes = ComputeSidAllocationRowTimes(alloc.ChRows, alloc.Tables, arr.TotRows, arr.Ms, opts.VideoStandard, arr.SecPerRow);
        return new PreparedSidAllocation(alloc, arr.TotRows, arr.SecPerRow, arr.Meter, arr.StropheStrideRows, arr.OrigTotalRows, arr.NumSids, arr.ChipModels, arr.Ms, rowTimes);
    }

    private static HashSet<int> CollectPreservedInstrumentIds(ConversionOptions opts, List<InstrumentDef> instruments)
    {
        var preserved = new HashSet<int>();
        lock (_stateLock)
        {
            foreach (int id in _customizedInstruments.Keys)
                preserved.Add(id);
        }
        if (opts.TrackerOverrides is { Count: > 0 })
        {
            foreach (var ov in opts.TrackerOverrides)
                if (ov.Inst is > 0) preserved.Add(ov.Inst.Value);
        }
        if (opts.StrophePlan is { Count: > 0 })
        {
            foreach (var sp in opts.StrophePlan)
            {
                if (sp.LeadSidInstrumentId is > 0) preserved.Add(sp.LeadSidInstrumentId.Value);
                if (sp.LeadBarOverrides is { Count: > 0 })
                {
                    foreach (var b in sp.LeadBarOverrides)
                        if (b.SidInstrumentId is > 0) preserved.Add(b.SidInstrumentId.Value);
                }
                foreach (var sl in sp.AccompanimentSlots)
                    if (sl.SidInstrumentId is > 0) preserved.Add(sl.SidInstrumentId.Value);
            }
        }
        if (preserved.Count > 0)
        {
            foreach (var ins in instruments)
            {
                if (!preserved.Contains(ins.Id)) continue;
                if (ins.DualLayerInstId > 0) preserved.Add(ins.DualLayerInstId);
                if (ins.ExtraLayers is { Count: > 0 })
                {
                    foreach (var ex in ins.ExtraLayers)
                        if (ex.InstId > 0) preserved.Add(ex.InstId);
                }
            }
        }
        return preserved;
    }

    private static bool TableSequenceMatches(
        IReadOnlyList<byte> tblL,
        IReadOnlyList<byte> tblR,
        int ptr,
        int len,
        byte* expectedL,
        byte* expectedR,
        sbyte expectedLoop,
        IReadOnlyDictionary<int, int>? jumpTargets = null)
    {
        if (ptr < 1 || len <= 0)
            return false;
        int effLen = Math.Min(len, 16);
        int startIdx = ptr - 1;
        if (startIdx + effLen + 1 > tblL.Count || startIdx + effLen + 1 > tblR.Count)
            return false;
        for (int i = 0; i < effLen; i++)
        {
            if (tblL[startIdx + i] != expectedL[i] || tblR[startIdx + i] != expectedR[i])
                return false;
        }
        int expectedJump = expectedLoop >= 0 && expectedLoop < effLen
            ? (ptr + expectedLoop)
            : 0;
        int jumpRow1Based = ptr + effLen;
        int actualJump = jumpTargets is not null && jumpTargets.TryGetValue(jumpRow1Based, out int sym)
            ? sym
            : tblR[startIdx + effLen];
        return tblL[startIdx + effLen] == Gt2Constants.TableEndJump
            && actualJump == expectedJump;
    }

    private static byte RelocateWtOperand(byte w, byte n, int wtBase, int ptBase, int ftBase, bool isExternal = false)
    {
        if (n == 0 || isExternal)
            return n;
        return w switch
        {
            Gt2Constants.TableEndJump or 0xF8 when wtBase > 0 =>
                (byte)Math.Clamp(wtBase + n - 1, 1, Gt2Constants.MaxTableRows),
            0xF9 when ptBase > 0 =>
                (byte)Math.Clamp(ptBase + n - 1, 1, Gt2Constants.MaxTableRows),
            0xFA when ftBase > 0 =>
                (byte)Math.Clamp(ftBase + n - 1, 1, Gt2Constants.MaxTableRows),
            _ => n,
        };
    }

    private static bool IsMatchingExternalJumpInTable(
        byte w, byte n, byte tblL, byte tblR, int wtBase, int ptBase, int ftBase)
    {
        if (n == 0 || tblL != w || tblR != n)
            return false;
        return w switch
        {
            Gt2Constants.TableEndJump or 0xF8 => wtBase <= 0 || n < wtBase,
            0xF9 => ptBase <= 0 || n < ptBase,
            0xFA => ftBase <= 0 || n < ftBase,
            _ => false,
        };
    }

    internal static void ApplyCustomInstrumentToTables(
        InstrumentDef clone,
        SongTables tables,
        TableEmitter emitter,
        bool is6581,
        IReadOnlyList<(byte Wave, byte Note)>? customWt,
        NativeSidGenome? customG,
        NativeFilterSpec? customF,
        IReadOnlySet<int>? externalWtSteps = null)
    {
        if (customG is { } gVal)
        {
            var g = gVal;
            if (g.PtLen > 0 && g.PtL[0] >= 0x80 && g.PtL[0] != Gt2Constants.TableEndJump)
            {
                g.PtInit = (ushort)(((g.PtL[0] & 0x0F) << 8) | g.PtR[0]);
            }

            if (clone.PtPtr == 0 && g.PtInit == 0 && g.PtLfoSpeed == 0 && g.PtAttDelta == 0 && g.PtLen == 0)
            {
                clone.PtPtr = 0;
            }
            else if (clone.PtPtr > 0 || GenomeTables.GenomeUsesPulse(in g) || g.PtLen > 0)
            {
                bool ptMatches = false;
                if (clone.PtPtr >= 1 && clone.PtPtr <= tables.PtL.Count)
                {
                    if (g.PtLen > 0)
                    {
                        ptMatches = TableSequenceMatches(tables.PtL, tables.PtR, clone.PtPtr, g.PtLen, g.PtL, g.PtR, g.PtLoop, tables.PtJumpTargets);
                    }
                    else
                    {
                        var (curG, _, _, _) = GenomeTables.ReadGenomeDetailed(clone, tables);
                        ptMatches = curG.PtLen == 0
                            && curG.PtInit == g.PtInit
                            && curG.PtAttTicks == g.PtAttTicks
                            && curG.PtAttDelta == g.PtAttDelta
                            && curG.PtLfoTicks == g.PtLfoTicks
                            && curG.PtLfoSpeed == g.PtLfoSpeed;
                    }
                }
                if (!ptMatches)
                    clone.PtPtr = emitter.AppendPulseTable(tables, in g);
            }

            if (g.HasVib != 0 && g.VibShift > 0)
            {
                byte vibCmp = g.VibCmp >= 2 ? g.VibCmp : (byte)4;
                byte stL = (byte)(0x80 | (vibCmp & 0x7F));
                byte stR = Math.Clamp(g.VibShift, (byte)2, (byte)7);
                bool stMatches = clone.StPtr >= 1
                    && clone.StPtr <= tables.StL.Count
                    && clone.StPtr <= tables.StR.Count
                    && tables.StL[clone.StPtr - 1] == stL
                    && tables.StR[clone.StPtr - 1] == stR;
                if (!stMatches && tables.StL.Count < Gt2Constants.MaxTableRows)
                    clone.StPtr = emitter.AppendVibratoSpeedRow(tables, vibCmp, g.VibShift);
            }
            else if (clone.StPtr >= 1
                     && clone.StPtr <= tables.StL.Count
                     && (tables.StL[clone.StPtr - 1] & 0x80) == 0)
            {
                // Preserve explicit non-vibrato speedtable binding (e.g., 16-bit porta or swing row).
            }
            else
            {
                clone.StPtr = 0;
            }
        }

        if (customF is { } f)
        {
            if (f.FiltEnabled != 0)
            {
                bool ftMatches = false;
                if (clone.IsPerNoteFilter && clone.FtPtr >= 1 && clone.FtPtr <= tables.FtL.Count)
                {
                    if (f.FtLen > 0)
                    {
                        ftMatches = TableSequenceMatches(tables.FtL, tables.FtR, clone.FtPtr, f.FtLen, f.FtL, f.FtR, f.FtLoop, tables.FtJumpTargets);
                    }
                    else
                    {
                        var (_, curF, _, _) = GenomeTables.ReadGenomeDetailed(clone, tables);
                        ftMatches = curF.FtLen == 0
                            && curF.FiltEnabled != 0
                            && curF.FiltMode == f.FiltMode
                            && curF.FiltCutoff == f.FiltCutoff
                            && curF.FiltRes == f.FiltRes
                            && curF.FiltVoiceMask == f.FiltVoiceMask
                            && curF.FiltEnvStart == f.FiltEnvStart
                            && curF.FiltEnvTicks == f.FiltEnvTicks
                            && curF.FiltEnvStep == f.FiltEnvStep
                            && curF.FiltEnvDelta == f.FiltEnvDelta
                            && curF.FiltLfoTicks == f.FiltLfoTicks
                            && curF.FiltLfoSpeed == f.FiltLfoSpeed
                            && curF.FiltStage2Delay == f.FiltStage2Delay
                            && curF.FiltStage2Mode == f.FiltStage2Mode
                            && curF.FiltStage2Cutoff == f.FiltStage2Cutoff
                            && curF.FiltStage2ResMask == f.FiltStage2ResMask;
                    }
                }
                if (!ftMatches)
                {
                    int ftPtr = emitter.AppendFilterProgram(tables, in f, is6581);
                    clone.FtPtr = ftPtr;
                    clone.IsPerNoteFilter = ftPtr > 0;
                }
            }
            else
            {
                clone.FtPtr = 0;
                clone.IsPerNoteFilter = false;
            }
        }

        if (customWt is { Count: > 0 })
        {
            bool alreadyPresent = false;
            int basePtr = clone.WtPtr;
            if (basePtr > 0)
            {
                int baseIdx = basePtr - 1;
                if (baseIdx + customWt.Count <= tables.WtL.Count && baseIdx + customWt.Count <= tables.WtR.Count)
                {
                    alreadyPresent = true;
                    for (int wi = 0; wi < customWt.Count; wi++)
                    {
                        var (w, n) = customWt[wi];
                        bool stepIsExternal = externalWtSteps?.Contains(wi) == true
                            || (externalWtSteps is null
                                && IsMatchingExternalJumpInTable(w, n, tables.WtL[baseIdx + wi], tables.WtR[baseIdx + wi], basePtr, clone.PtPtr, clone.FtPtr));
                        if (w is Gt2Constants.TableEndJump or 0xF8)
                        {
                            int expectedTarget = n == 0 ? 0 : (stepIsExternal ? n : basePtr + n - 1);
                            if (tables.WtL[baseIdx + wi] != w || tables.GetWtJumpTarget(basePtr + wi) != expectedTarget)
                            {
                                alreadyPresent = false;
                                break;
                            }
                            continue;
                        }
                        byte expectedNr = RelocateWtOperand(w, n, basePtr, clone.PtPtr, clone.FtPtr, stepIsExternal);
                        if (tables.WtL[baseIdx + wi] != w || tables.WtR[baseIdx + wi] != expectedNr)
                        {
                            alreadyPresent = false;
                            break;
                        }
                    }
                }
            }

            if (alreadyPresent)
            {
                clone.WtPtr = basePtr;
            }
            else
            {
                int startPtr = tables.WtL.Count + 1;
                for (int wi = 0; wi < customWt.Count; wi++)
                {
                    var (w, n) = customWt[wi];
                    bool stepIsExternal = externalWtSteps?.Contains(wi) == true;
                    if (w == Gt2Constants.TableEndJump)
                    {
                        int target = n == 0 ? 0 : (stepIsExternal ? n : startPtr + n - 1);
                        tables.AppendWtJump(target);
                        continue;
                    }
                    if (w == 0xF8)
                    {
                        int target = n == 0 ? 0 : (stepIsExternal ? n : startPtr + n - 1);
                        tables.WtL.Add(0xF8);
                        tables.WtR.Add(target <= Gt2Constants.MaxTableRows ? (byte)target : (byte)0);
                        if (target > Gt2Constants.MaxTableRows)
                            tables.WtJumpTargets[tables.WtL.Count] = target;
                        continue;
                    }
                    byte nr = RelocateWtOperand(w, n, startPtr, clone.PtPtr, clone.FtPtr, stepIsExternal);
                    tables.WtL.Add(w);
                    tables.WtR.Add(nr);
                }
                clone.WtPtr = startPtr;
            }
        }
    }

    private static List<(byte Wave, byte Note)>? ExtractWavetableSteps(ProjectInstrumentSnapshot snap)
    {
        if (snap.Wavetable.Count > 0)
            return snap.Wavetable.Select(r => (r.Wave, r.Note)).ToList();
        if (snap.Genome.WtRows.Count > 0)
        {
            int wtLen = Math.Clamp(snap.Genome.WtRows.Count, 1, 16);
            var wt = new List<(byte Wave, byte Note)>(wtLen + 1);
            for (int i = 0; i < wtLen; i++)
                wt.Add((snap.Genome.WtRows[i].Wave, snap.Genome.WtRows[i].Note));
            byte loopTarget = snap.Genome.WtLoop >= 0 && snap.Genome.WtLoop < wtLen
                ? (byte)(snap.Genome.WtLoop + 1)
                : (byte)0;
            wt.Add((Gt2Constants.TableEndJump, loopTarget));
            return wt;
        }
        return null;
    }

    private static HashSet<int>? ExtractExternalWavetableSteps(
        ProjectInstrumentSnapshot snap,
        SongTables? tables = null,
        int wtPtr = 0,
        int ptPtr = 0,
        int ftPtr = 0)
    {
        if (snap.ExternalWtSteps is { Count: > 0 } explicitSteps)
            return [.. explicitSteps];
        var wt = snap.Wavetable;
        if (wt.Count == 0)
            return null;

        bool hasPopulatedGenomeWt = snap.Genome.WtRows.Count > 0;
        HashSet<int>? externalSteps = null;
        for (int i = 0; i < wt.Count; i++)
        {
            byte w = wt[i].Wave;
            byte n = wt[i].Note;
            bool isExt = false;
            if (w == Gt2Constants.TableEndJump && n > 0 && hasPopulatedGenomeWt && snap.Genome.WtLoop < 0)
            {
                isExt = true;
            }
            else if (w is 0xF8 or 0xF9 or 0xFA
                     && n > 0
                     && i < snap.Genome.WtRows.Count
                     && snap.Genome.WtRows[i].Wave == w
                     && snap.Genome.WtRows[i].Note == 0)
            {
                isExt = true;
            }
            else if (tables is not null && wtPtr > 0)
            {
                int rowIdx = wtPtr - 1 + i;
                if (rowIdx < tables.WtL.Count
                    && rowIdx < tables.WtR.Count
                    && IsMatchingExternalJumpInTable(w, n, tables.WtL[rowIdx], tables.WtR[rowIdx], wtPtr, ptPtr, ftPtr))
                {
                    isExt = true;
                }
            }

            if (isExt)
                (externalSteps ??= []).Add(i);
        }
        return externalSteps;
    }

    private static InstrumentDef MaterializeSnapshotToTables(
        ProjectInstrumentSnapshot snap,
        int entryId,
        SongTables tables,
        TableEmitter emitter,
        bool is6581,
        bool resetExistingPtrs,
        IReadOnlyDictionary<int, InstrumentVariantRule>? variantRules,
        int? fallbackWtPtr = null,
        bool preserveCustomSpeedPtr = false,
        bool preserveCustomFilterPtr = false)
    {
        var clone = snap.Def.Clone();
        if (entryId > 0)
            clone.Id = entryId;
        if (resetExistingPtrs)
        {
            clone.WtPtr = 0;
            clone.PtPtr = 0;
            clone.FtPtr = preserveCustomFilterPtr && clone.FtPtr >= 1 && clone.FtPtr <= tables.FtL.Count
                ? clone.FtPtr
                : 0;
            if (clone.FtPtr == 0)
                clone.IsPerNoteFilter = false;
            clone.StPtr = preserveCustomSpeedPtr && clone.StPtr >= 1 && clone.StPtr <= tables.StL.Count
                ? clone.StPtr
                : 0;
        }
        else
        {
            if (clone.WtPtr <= 0 && fallbackWtPtr is > 0)
                clone.WtPtr = fallbackWtPtr.Value;
            if (clone.PtPtr > tables.PtL.Count)
                clone.PtPtr = 0;
            if (clone.FtPtr > tables.FtL.Count)
            {
                clone.FtPtr = 0;
                clone.IsPerNoteFilter = false;
            }
            if (clone.StPtr > tables.StL.Count)
                clone.StPtr = 0;
        }

        if (variantRules is not null && variantRules.TryGetValue(clone.Id, out var vr))
            clone.AutoVariantRule = vr;

        var wt = ExtractWavetableSteps(snap);
        if (!resetExistingPtrs && wt is null && clone.WtPtr > tables.WtL.Count)
            clone.WtPtr = 0;

        var externalWtSteps = ExtractExternalWavetableSteps(snap, tables, clone.WtPtr, clone.PtPtr, clone.FtPtr);

        NativeSidGenome g = snap.Genome.ToNative();
        if (wt is { Count: > 0 } && g.WtLen == 0)
            ApplyCustomWavetableToGenome(ref g, wt, externalWtSteps);
        NativeFilterSpec f = snap.Filter.ToNative();

        ApplyCustomInstrumentToTables(clone, tables, emitter, is6581, wt, g, f, externalWtSteps);
        return clone;
    }

    public static HashSet<int> ApplyProjectInstrumentsToExport(
        List<InstrumentDef> instruments,
        SongTables tables,
        ProjectInstrumentsData? data,
        bool is6581 = false,
        bool standaloneMode = false,
        bool isImportedSng = false)
    {
        var manualIds = new HashSet<int>();
        if (data is null || (!data.ManualInstrumentMode && data.Entries.Count == 0 && data.SpeedTable is not { Count: > 0 } && data.FilterTable is not { Count: > 0 }))
            return manualIds;

        if (standaloneMode && !isImportedSng)
        {
            instruments.Clear();
            tables.WtL.Clear();
            tables.WtR.Clear();
            tables.WtJumpTargets.Clear();
            tables.PtL.Clear();
            tables.PtR.Clear();
            tables.PtJumpTargets.Clear();
            tables.FtL.Clear();
            tables.FtR.Clear();
            tables.FtJumpTargets.Clear();
            tables.StL.Clear();
            tables.StR.Clear();

            bool hasCustomSt = data.SpeedTable is { Count: > 0 };
            if (data.SpeedTable is { Count: > 0 } speedRows)
            {
                foreach (var row in speedRows.Take(Gt2Constants.MaxTableRows))
                {
                    tables.StL.Add(row.Wave);
                    tables.StR.Add(row.Note);
                }
            }

            bool hasCustomFt = data.FilterTable is { Count: > 0 };
            if (data.FilterTable is { Count: > 0 } filterRows)
            {
                foreach (var row in filterRows.Take(Gt2Constants.MaxTableRows))
                {
                    tables.FtL.Add(row.Wave);
                    tables.FtR.Add(row.Note);
                }
            }

            var cleanEmitter = new TableEmitter(tables);
            foreach (var entry in data.Entries.OrderBy(e => e.Id))
            {
                var snap = entry.Current ?? entry.Baseline;
                var clone = MaterializeSnapshotToTables(
                    snap,
                    entry.Id,
                    tables,
                    cleanEmitter,
                    is6581,
                    resetExistingPtrs: true,
                    data.VariantRules,
                    preserveCustomSpeedPtr: hasCustomSt,
                    preserveCustomFilterPtr: hasCustomFt);
                instruments.Add(clone);
                manualIds.Add(clone.Id);
            }

            instruments.Sort((a, b) => a.Id.CompareTo(b.Id));
            return manualIds;
        }

        if (data.SpeedTable is { Count: > 0 } stRows)
        {
            tables.StL.Clear();
            tables.StR.Clear();
            foreach (var row in stRows.Take(Gt2Constants.MaxTableRows))
            {
                tables.StL.Add(row.Wave);
                tables.StR.Add(row.Note);
            }
        }

        if (data.FilterTable is { Count: > 0 } ftRows)
        {
            tables.FtL.Clear();
            tables.FtR.Clear();
            tables.FtJumpTargets.Clear();
            foreach (var row in ftRows.Take(Gt2Constants.MaxTableRows))
            {
                tables.FtL.Add(row.Wave);
                tables.FtR.Add(row.Note);
            }
        }

        var emitter = new TableEmitter(tables);

        if (data.ManualInstrumentMode)
        {
            var allowed = data.ManualAllowedIds.Count > 0
                ? data.ManualAllowedIds.ToHashSet()
                : data.Entries.Select(e => e.Id).ToHashSet();
            instruments.RemoveAll(i => !allowed.Contains(i.Id)
                && !(i.BakedFromInstId > 0 && allowed.Contains(i.BakedFromInstId)));
        }

        foreach (var entry in data.Entries.OrderBy(e => e.Id))
        {
            int idx = instruments.FindIndex(i => i.Id == entry.Id);
            bool isManualSource = entry.Provenance?.SourceKind is "free" or "bank" or "ins" or "manual";
            bool shouldApply = entry.Current is not null
                || data.ManualInstrumentMode
                || isManualSource
                || (standaloneMode && isImportedSng && idx < 0);

            if (!shouldApply)
                continue;

            var snap = entry.Current ?? entry.Baseline;
            int? fallbackWtPtr = idx >= 0 && instruments[idx].WtPtr > 0 ? instruments[idx].WtPtr : null;
            var clone = MaterializeSnapshotToTables(
                snap,
                entry.Id,
                tables,
                emitter,
                is6581,
                resetExistingPtrs: false,
                data.VariantRules,
                fallbackWtPtr: fallbackWtPtr);

            if (idx >= 0)
                instruments[idx] = clone;
            else
                instruments.Add(clone);
            manualIds.Add(clone.Id);
        }

        instruments.Sort((a, b) => a.Id.CompareTo(b.Id));
        return manualIds;
    }

    private static void ApplyCustomizedInstruments(List<InstrumentDef> instruments, SongTables tables, bool is6581 = false)
    {
        lock (_stateLock)
            ApplyCustomizedInstrumentsLocked(instruments, tables, is6581);
    }

    private static void ApplyCustomizedInstrumentsLocked(List<InstrumentDef> instruments, SongTables tables, bool is6581 = false)
    {
        if (_customizedInstruments.Count == 0 && !_hasCustomSpeedTable && !_hasCustomFilterTable)
            return;
        if (_hasCustomSpeedTable)
        {
            tables.StL.Clear();
            tables.StR.Clear();
            foreach (var (l, r) in _customSpeedTable)
            {
                tables.StL.Add(l);
                tables.StR.Add(r);
            }
        }
        if (_hasCustomFilterTable)
        {
            tables.FtL.Clear();
            tables.FtR.Clear();
            tables.FtJumpTargets.Clear();
            foreach (var (l, r) in _customFilterTable)
            {
                tables.FtL.Add(l);
                tables.FtR.Add(r);
            }
        }
        var emitter = new TableEmitter(tables);
        foreach (var (id, cust) in _customizedInstruments.OrderBy(kv => kv.Key))
        {
            var clone = cust.Clone();
            int idx = instruments.FindIndex(i => i.Id == id);
            if (idx >= 0 && clone.WtPtr <= 0 && instruments[idx].WtPtr > 0)
                clone.WtPtr = instruments[idx].WtPtr;

            _customWavetables.TryGetValue(id, out var customWt);
            _customWavetableExternalSteps.TryGetValue(id, out var extWt);
            NativeSidGenome? customG = _customGenomes.TryGetValue(id, out var cg) ? cg : null;
            NativeFilterSpec? customF = _customFilters.TryGetValue(id, out var cf) ? cf : null;

            ApplyCustomInstrumentToTables(clone, tables, emitter, is6581, customWt, customG, customF, extWt);

            if (idx >= 0)
                instruments[idx] = clone;
            else
                instruments.Add(clone);
        }
        instruments.Sort((a, b) => a.Id.CompareTo(b.Id));
    }

    private static void CompactUsedInstruments(TrackerRow[][] chRows, List<InstrumentDef> instruments, HashSet<int>? preservedIds = null, bool keepStableIds = false)
    {
        var usedIds = new SortedSet<int>();
        for (int ch = 0; ch < chRows.Length; ch++)
            foreach (var row in chRows[ch])
                if (row.Inst > 0) usedIds.Add(row.Inst);
        if (preservedIds is { Count: > 0 })
        {
            foreach (int pid in preservedIds)
                if (instruments.Any(i => i.Id == pid)) usedIds.Add(pid);
        }
        bool addedLayer;
        do
        {
            addedLayer = false;
            foreach (var ins in instruments)
            {
                if (!usedIds.Contains(ins.Id)) continue;
                if (ins.DualLayerInstId > 0 && instruments.Any(i => i.Id == ins.DualLayerInstId))
                    addedLayer |= usedIds.Add(ins.DualLayerInstId);
                if (ins.ExtraLayers is { Count: > 0 })
                {
                    foreach (var ex in ins.ExtraLayers)
                    {
                        if (ex.InstId > 0 && instruments.Any(i => i.Id == ex.InstId))
                            addedLayer |= usedIds.Add(ex.InstId);
                    }
                }
            }
        } while (addedLayer);
        if (usedIds.Count == 0)
            return;

        // When external IDs (customized/manual Synth instruments, TrackerCellOverrides, or StrophePlan) are present,
        // keep existing IDs stable so those references never silently point to a different instrument.
        if (preservedIds is { Count: > 0 } || keepStableIds)
        {
            var kept = instruments.Where(ins => usedIds.Contains(ins.Id)).ToList();
            instruments.Clear();
            instruments.AddRange(kept);
            return;
        }

        var idMap = new Dictionary<int, int>(usedIds.Count);
        int nextId = 1;
        foreach (int oldId in usedIds)
            idMap[oldId] = nextId++;

        for (int ch = 0; ch < chRows.Length; ch++)
        {
            var rows = chRows[ch];
            for (int r = 0; r < rows.Length; r++)
            {
                if (rows[r].Inst > 0 && idMap.TryGetValue(rows[r].Inst, out int mapped))
                    rows[r].Inst = (byte)mapped;
            }
        }

        var compacted = new List<InstrumentDef>(usedIds.Count);
        foreach (var ins in instruments)
        {
            if (!idMap.TryGetValue(ins.Id, out int newId))
                continue;
            ins.Id = newId;
            if (ins.DualLayerInstId > 0)
                ins.DualLayerInstId = idMap.TryGetValue(ins.DualLayerInstId, out int newDualId) ? newDualId : 0;
            if (ins.BakedFromInstId > 0)
                ins.BakedFromInstId = idMap.TryGetValue(ins.BakedFromInstId, out int newBakedId) ? newBakedId : 0;
            if (ins.ExtraLayers is { Count: > 0 })
            {
                var remappedExtra = new List<ExtraVoiceLayerSpec>(ins.ExtraLayers.Count);
                foreach (var ex in ins.ExtraLayers)
                {
                    if (idMap.TryGetValue(ex.InstId, out int newExId))
                        remappedExtra.Add(ex with { InstId = newExId });
                }
                ins.ExtraLayers = remappedExtra.Count > 0 ? remappedExtra : null;
            }
            if (ins.AutoVariantRule is { GroupId: > 0 } ar && idMap.TryGetValue(ar.GroupId, out int newGid))
                ins.AutoVariantRule = ar with { GroupId = newGid };
            compacted.Add(ins);
        }
        instruments.Clear();
        instruments.AddRange(compacted);
    }

    private static void PublishSidSnapshotState(ConversionOptions opts, PreparedSidAllocation prep)
    {
        var alloc = prep.Alloc;
        lock (_stateLock)
        {
            if (_stateEpoch != prep.StateEpoch)
                return;
            if (_suppressAutoAllocation)
            {
                LastSidInstruments = alloc.Instruments
                    .Where(ins => _manualAllowedIds.Contains(ins.Id)
                        || (ins.BakedFromInstId > 0 && _manualAllowedIds.Contains(ins.BakedFromInstId)))
                    .ToList();
            }
            else
            {
                LastSidInstruments = alloc.Instruments.ToList();
                if (_manualInstrumentMode)
                {
                    foreach (var ins in alloc.Instruments)
                        _manualAllowedIds.Add(ins.Id);
                }
            }
            foreach (var ins in LastSidInstruments)
            {
                if (ins.AutoVariantRule is { } ar)
                    _variantRules.TryAdd(ins.Id, ar);
            }
            _lastTables = alloc.Tables;
            foreach (var ins in LastSidInstruments)
            {
                bool overwriteFromStandalone = !_customizedInstruments.ContainsKey(ins.Id)
                    && _instrumentProvenance.TryGetValue(ins.Id, out var prevProv)
                    && prevProv.SourceKind == "standalone";
                if (!_instrumentBaselines.ContainsKey(ins.Id) || overwriteFromStandalone)
                    RecordBaselineLocked(ins, "autotune", _customRegressionInfo.GetValueOrDefault(ins.Id), overwrite: overwriteFromStandalone);
            }
        }

        int barRowsEff = Math.Max(4, prep.Meter.BarRows);
        int stropheCountEff = Math.Max(1, opts.StrophePlan?.Count ?? (opts.Strophes is >= 1 ? opts.Strophes.Value : (prep.OrigTotalRows <= 330 ? 3 : 2)));
        int strideEff = prep.StropheStrideRows is > 0 ? prep.StropheStrideRows.Value : prep.OrigTotalRows;
        int barsPerStrophe = Math.Max(1, (int)Math.Round(strideEff / (double)barRowsEff));
        int totalBarsEff = Math.Max(barsPerStrophe, barsPerStrophe * stropheCountEff);
        double[]? rowTimes = prep.RowTimesSec;
        double totalDurSec = rowTimes is { Length: > 0 } && rowTimes.Length > prep.TotRows
            ? rowTimes[prep.TotRows]
            : totalBarsEff * ((strideEff / (double)barsPerStrophe) * prep.SecPerRow);
        double avgSecPerRow = prep.TotRows > 0 && totalDurSec > 0 ? totalDurSec / prep.TotRows : prep.SecPerRow;
        double barDurSec = totalBarsEff > 0 ? totalDurSec / totalBarsEff : barRowsEff * prep.SecPerRow;
        LastTimelineMeta = new PreviewTimelineMeta(
            barsPerStrophe,
            stropheCountEff,
            totalBarsEff,
            totalDurSec,
            barDurSec,
            prep.Meter.TsNum,
            prep.Meter.TsDen);

        var chipModelEnums = prep.ChipModels
            .Select(m => string.Equals(m, "6581", StringComparison.OrdinalIgnoreCase) ? SidChipModel.Mos6581 : SidChipModel.Mos8580)
            .ToArray();
        LastTrackerSnapshot = opts.MutableArrangement is { Patterns.Count: > 0 } mutArr
            ? PreviewTrackerSnapshot.BuildFromArrangement(
                mutArr,
                alloc.ChRows,
                prep.TotRows,
                avgSecPerRow,
                barRowsEff,
                prep.Meter.BeatRows,
                strideEff,
                stropheCountEff,
                prep.Meter.TsNum,
                prep.Meter.TsDen,
                prep.NumSids,
                chipModelEnums,
                alloc.Instruments,
                alloc.Tables,
                rowTimes)
            : PreviewTrackerSnapshot.Build(
                alloc.ChRows,
                prep.TotRows,
                avgSecPerRow,
                barRowsEff,
                prep.Meter.BeatRows,
                strideEff,
                stropheCountEff,
                prep.Meter.TsNum,
                prep.Meter.TsDen,
                prep.NumSids,
                chipModelEnums,
                alloc.Instruments,
                alloc.Tables,
                opts.PatternLen,
                rowTimes,
                opts.ChannelPatternLens);
    }

    /// <summary>
    /// Returns true if a MIDI song has neither a SidFont/AudioRefMap/Autotune source nor any manually created instruments.
    /// </summary>
    public static bool HasMissingSidFontOrInstruments(ConversionOptions opts)
    {
        if (opts.StandaloneSong is not null || string.IsNullOrWhiteSpace(opts.MidiPath))
            return false;
        bool hasAutoSource = opts.SidFontStack is not null
            || !string.IsNullOrWhiteSpace(opts.SidFontPath)
            || opts.AudioRefMap is not null
            || !string.IsNullOrWhiteSpace(opts.AudioRefMapPath)
            || opts.Autotune
            || opts.AutotuneAlways;
        if (hasAutoSource)
            return false;
        lock (_stateLock)
            return _customizedInstruments.Count == 0;
    }

    /// <summary>
    /// Pre-computes <see cref="LastTrackerSnapshot"/>, <see cref="LastSidInstruments"/>, and
    /// <see cref="LastTimelineMeta"/> in the background without touching audio playback.
    /// </summary>
    public static void PrewarmSidSnapshot(ConversionOptions opts)
    {
        if (opts.StandaloneSong is not null || string.IsNullOrWhiteSpace(opts.MidiPath))
            return;
        if (HasMissingSidFontOrInstruments(opts))
        {
            lock (_stateLock)
            {
                LastSidInstruments = [];
                LastTrackerSnapshot = null;
                LastPreviewTimeline = [];
                LastTimelineMeta = null;
            }
            return;
        }
        var prep = PrepareSidAllocation(opts);
        PublishSidSnapshotState(opts, prep);
        var timeline = BuildPreviewTimeline(opts, prep, activeVoices: null);
        LastSidPreviewChipCount = 0;
        lock (_stateLock)
        {
            if (_stateEpoch == prep.StateEpoch)
                LastPreviewTimeline = timeline;
        }
    }

    private static byte ResolveInstrumentWaveMask(
        InstrumentDef ins,
        SongTables tables,
        IReadOnlyDictionary<int, List<(byte Wave, byte Note)>> customWavetablesSnap)
    {
        if (customWavetablesSnap.TryGetValue(ins.Id, out var cwt))
        {
            foreach (var (w, _) in cwt)
            {
                if (w is >= 0x10 and < 0xF0)
                    return w;
            }
        }
        if (ins.WtPtr >= 1 && ins.WtPtr <= tables.WtL.Count)
        {
            for (int idx = ins.WtPtr - 1; idx < tables.WtL.Count && idx < ins.WtPtr + 15; idx++)
            {
                byte w = tables.WtL[idx];
                if (w == Gt2Constants.TableEndJump)
                    break;
                if (w is >= 0x10 and < 0xF0)
                    return w;
            }
        }
        return (byte)(ins.FirstWave >= 0x10 ? ins.FirstWave : 0x41);
    }

    private static bool IsPhysicallyInaudibleModulator(InstrumentDef ins, byte waveMask) =>
        ins.IsRingmodModulator
        || (ins.Ad == 0 && ins.Sr == 0 && (waveMask & Gt2Constants.WaveGate) == 0 && (ins.FirstWave & Gt2Constants.WaveGate) == 0);

    private static List<PreviewNoteEvent> BuildPreviewTimeline(
        ConversionOptions opts,
        PreparedSidAllocation prep,
        IReadOnlySet<int>? activeVoices)
    {
        var alloc = prep.Alloc;
        double secPerRow = prep.SecPerRow;
        int totalVoices = prep.NumSids * 3;
        Dictionary<int, List<(byte Wave, byte Note)>> customWavetablesSnap;
        lock (_stateLock)
            customWavetablesSnap = _customWavetables.ToDictionary(kv => kv.Key, kv => kv.Value.ToList());

        var sounding = alloc.SoundingEvents ?? [];
        var timeline = new List<PreviewNoteEvent>(sounding.Count);
        var emittedStarts = new HashSet<(int Ch, int R0)>(sounding.Count);

        static int ResolveActiveInstAt(TrackerRow[][] chRows, int ch, int r0)
        {
            if (ch < 0 || ch >= chRows.Length) return 0;
            var rows = chRows[ch];
            int start = Math.Min(r0, rows.Length - 1);
            for (int r = start; r >= 0; r--)
            {
                if (rows[r].Inst > 0)
                    return rows[r].Inst;
            }
            return 0;
        }

        var overriddenCells = new HashSet<(int Ch, int Row)>();
        if (opts.TrackerOverrides is { Count: > 0 })
        {
            foreach (var ov in opts.TrackerOverrides)
                if (ov.HasAnyChange)
                    overriddenCells.Add((ov.Channel, ov.Row));
        }

        var pendingEntries = new List<(int Ch, int R0, int DurRows, int ClampedPitch, int Prog, InstrumentDef Ins, byte WaveMask, bool InaudibleMod)>(sounding.Count);
        foreach (var ev in sounding)
        {
            if (ev.Ch < 0 || ev.Ch >= totalVoices)
                continue;
            if (activeVoices is not null && !activeVoices.Contains(ev.Ch))
                continue;
            if (overriddenCells.Contains((ev.Ch, ev.R0)))
                continue;

            int instId = ResolveActiveInstAt(alloc.ChRows, ev.Ch, ev.R0);
            if (instId <= 0)
                continue;
            var ins = alloc.Instruments.FirstOrDefault(x => x.Id == instId);
            if (ins is null)
                continue;

            int endRowEff = ev.R1;
            if (overriddenCells.Count > 0 && ev.Ch < alloc.ChRows.Length)
            {
                var chCol = alloc.ChRows[ev.Ch];
                int lim = Math.Min(endRowEff, chCol.Length);
                for (int rCheck = ev.R0 + 1; rCheck < lim; rCheck++)
                {
                    if (overriddenCells.Contains((ev.Ch, rCheck)) && chCol[rCheck].Note != Gt2Constants.NoteRest)
                    {
                        endRowEff = rCheck;
                        break;
                    }
                }
            }
            int durRows = Math.Max(1, endRowEff - ev.R0);
            int effectivePitch = ev.Pitch;
            if (ev.Ch < alloc.ChRows.Length && ev.R0 < alloc.ChRows[ev.Ch].Length)
            {
                byte rowNote = alloc.ChRows[ev.Ch][ev.R0].Note;
                if (rowNote >= Gt2Constants.NoteMin && rowNote <= Gt2Constants.NoteMax)
                    effectivePitch = (rowNote - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset;
            }
            int clampedPitch = Math.Clamp(effectivePitch, 12, 108);
            byte waveMask = ResolveInstrumentWaveMask(ins, alloc.Tables, customWavetablesSnap);
            bool inaudibleMod = IsPhysicallyInaudibleModulator(ins, waveMask);
            emittedStarts.Add((ev.Ch, ev.R0));
            pendingEntries.Add((ev.Ch, ev.R0, durRows, clampedPitch, ev.Prog, ins, waveMask, inaudibleMod));
        }

        int chLimit = Math.Min(totalVoices, alloc.ChRows.Length);
        for (int ch = 0; ch < chLimit; ch++)
        {
            if (activeVoices is not null && !activeVoices.Contains(ch))
                continue;
            var rows = alloc.ChRows[ch];
            for (int r = 0; r < rows.Length; r++)
            {
                var row = rows[r];
                if (row.Note < Gt2Constants.NoteMin || row.Note > Gt2Constants.NoteMax)
                    continue;
                int rowInstId = row.Inst > 0 ? row.Inst : (overriddenCells.Contains((ch, r)) ? ResolveActiveInstAt(alloc.ChRows, ch, r) : 0);
                if (rowInstId == 0 || emittedStarts.Contains((ch, r)))
                    continue;

                var ins = alloc.Instruments.FirstOrDefault(x => x.Id == rowInstId);
                if (ins is null)
                    continue;

                bool isPercInst = ins.IsPercussion || ins.BaseS == 0;
                int maxSpan = isPercInst ? 4 : 16;
                int endR = r + 1;
                while (endR < rows.Length && endR - r < maxSpan)
                {
                    if (rows[endR].Note != Gt2Constants.NoteRest)
                        break;
                    endR++;
                }

                int durRows = Math.Max(1, endR - r);
                int clampedPitch = Math.Clamp((row.Note - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset, 12, 108);
                byte waveMask = ResolveInstrumentWaveMask(ins, alloc.Tables, customWavetablesSnap);
                bool inaudibleMod = IsPhysicallyInaudibleModulator(ins, waveMask);
                pendingEntries.Add((ch, r, durRows, clampedPitch, isPercInst ? 47 : 0, ins, waveMask, inaudibleMod));
            }
        }

        pendingEntries.Sort(static (a, b) =>
        {
            int c = a.Ch.CompareTo(b.Ch);
            return c != 0 ? c : a.R0.CompareTo(b.R0);
        });

        var prevFreqByCh = new Dictionary<int, double>();
        foreach (var entry in pendingEntries)
        {
            double startSec = RowTimeAt(prep.RowTimesSec, entry.R0, secPerRow);
            double endSec = RowTimeAt(prep.RowTimesSec, entry.R0 + entry.DurRows, secPerRow);
            double durSec = Math.Max(0.03, endSec - startSec);
            PitchCurveSample[]? sidCurve = null;
            if (entry.Ch < alloc.ChRows.Length)
            {
                double prevFw = prevFreqByCh.GetValueOrDefault(entry.Ch, 0.0);
                sidCurve = SampleTrackerPitchCurve(
                    alloc.ChRows[entry.Ch], entry.R0, entry.R0 + entry.DurRows, entry.ClampedPitch, alloc.Tables,
                    prep.RowTimesSec, secPerRow, prevFw, out double endFw);
                prevFreqByCh[entry.Ch] = endFw;
            }
            timeline.Add(new PreviewNoteEvent(startSec, startSec + durSec, entry.Ch, entry.ClampedPitch, entry.WaveMask, entry.Prog, entry.Ins.Id, entry.Ins.Name, entry.InaudibleMod, sidCurve));
        }

        timeline.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
        return timeline;
    }

    private static List<PreviewNoteEvent> BuildStandalonePreviewTimeline(
        TrackerRow[][] chRows,
        int totalRows,
        IReadOnlyList<InstrumentDef> instruments,
        SongTables tables,
        double[] rowTimes,
        IReadOnlySet<int>? activeVoices)
    {
        int totalVoices = chRows.Length;
        Dictionary<int, List<(byte Wave, byte Note)>> customWavetablesSnap;
        lock (_stateLock)
            customWavetablesSnap = _customWavetables.ToDictionary(kv => kv.Key, kv => kv.Value.ToList());

        var timeline = new List<PreviewNoteEvent>();
        for (int ch = 0; ch < totalVoices; ch++)
        {
            if (activeVoices is not null && !activeVoices.Contains(ch))
                continue;
            var col = chRows[ch];
            int activeInst = 1;
            double prevFwS = 0.0;
            for (int r = 0; r < totalRows && r < col.Length; r++)
            {
                var row = col[r];
                if (row.Inst > 0) activeInst = row.Inst;
                if (row.Note < Gt2Constants.NoteMin || row.Note > Gt2Constants.NoteMax)
                    continue;

                var ins = instruments.FirstOrDefault(x => x.Id == activeInst) ?? instruments.FirstOrDefault();
                if (ins is null) continue;

                int endR = r + 1;
                while (endR < totalRows && endR < col.Length && col[endR].Note == Gt2Constants.NoteRest)
                    endR++;
                double startSec = rowTimes[r];
                double endSec = rowTimes[Math.Min(endR, totalRows)];
                double durSec = Math.Max(0.03, endSec - startSec);
                int clampedPitch = Math.Clamp((row.Note - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset, 12, 108);
                byte waveMask = ResolveInstrumentWaveMask(ins, tables, customWavetablesSnap);
                bool inaudibleMod = IsPhysicallyInaudibleModulator(ins, waveMask);
                var sidCurveS = SampleTrackerPitchCurve(
                    col, r, endR, clampedPitch, tables,
                    rowTimes, Math.Max(0.02, durSec / Math.Max(1, endR - r)), prevFwS, out double endFwS);
                prevFwS = endFwS;
                timeline.Add(new PreviewNoteEvent(startSec, startSec + durSec, ch, clampedPitch, waveMask, 0, ins.Id, ins.Name, inaudibleMod, sidCurveS));
            }
        }

        timeline.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
        return timeline;
    }

    private const double PalFreqWordHz = 0.058725357;

    private static double MidiToPalFreqWord(double midiPitch) =>
        Math.Clamp(440.0 * Math.Pow(2.0, (midiPitch - 69.0) / 12.0) / PalFreqWordHz, 1.0, 65535.0);

    private static double PalFreqWordToMidi(double freqWord) =>
        69.0 + 12.0 * Math.Log2(Math.Max(1.0, freqWord) * PalFreqWordHz / 440.0);

    private static PitchCurveSample[]? BuildMidiNotePitchCurve(
        int startTick,
        int endTick,
        double startSec,
        double endSec,
        int basePitch,
        IReadOnlyList<PitchBendPoint> curve,
        Func<int, double> tickToSec)
    {
        if (curve.Count == 0)
            return null;
        double maxAbs = 0.0;
        for (int i = 0; i < curve.Count; i++)
        {
            double a = Math.Abs(curve[i].Semitones);
            if (a > maxAbs) maxAbs = a;
        }
        if (maxAbs < 0.08)
            return null;

        float durSec = (float)Math.Max(0.03, endSec - startSec);
        var pts = new List<PitchCurveSample>(curve.Count + 2);
        double firstOff = Math.Clamp(tickToSec(startTick + curve[0].DeltaTick) - startSec, 0.0, durSec);
        if (firstOff > 0.004)
            pts.Add(new PitchCurveSample(0f, basePitch));
        for (int i = 0; i < curve.Count; i++)
        {
            int tick = Math.Clamp(startTick + curve[i].DeltaTick, startTick, endTick);
            float off = (float)Math.Clamp(tickToSec(tick) - startSec, 0.0, durSec);
            float p = (float)Math.Clamp(basePitch + curve[i].Semitones, 0.0, 127.0);
            if (pts.Count > 0 && Math.Abs(pts[^1].OffsetSec - off) < 0.001f && Math.Abs(pts[^1].PitchFloat - p) < 0.02f)
                continue;
            pts.Add(new PitchCurveSample(off, p));
        }
        if (pts.Count > 0 && pts[^1].OffsetSec < durSec - 0.004f)
            pts.Add(new PitchCurveSample(durSec, pts[^1].PitchFloat));
        return pts.Count >= 2 ? [.. pts] : null;
    }

    private static PitchCurveSample[]? SampleTrackerPitchCurve(
        TrackerRow[] col,
        int rStart,
        int rEnd,
        int targetMidiPitch,
        SongTables tables,
        double[]? rowTimes,
        double fallbackSecPerRow,
        double prevFreqWord,
        out double endFreqWord)
    {
        double targetFw = MidiToPalFreqWord(targetMidiPitch);
        double curFw = targetFw;
        double startSec = RowTimeAt(rowTimes, rStart, fallbackSecPerRow);
        bool hasAnySlide = false;
        int lim = Math.Min(rEnd, col.Length);

        for (int r = rStart; r < lim; r++)
        {
            if (col[r].Cmd is Gt2Constants.CmdPortaUp or Gt2Constants.CmdPortaDown or Gt2Constants.CmdTonePorta)
            {
                hasAnySlide = true;
                break;
            }
        }
        if (!hasAnySlide)
        {
            endFreqWord = targetFw;
            return null;
        }

        double maxDevSt = 0.0;
        var pts = new List<PitchCurveSample>(Math.Min(64, (lim - rStart) * 2 + 2));
        byte activeCmd = Gt2Constants.CmdNone;
        byte activePtr = 0;

        for (int r = rStart; r < lim; r++)
        {
            var row = col[r];
            double rt0 = RowTimeAt(rowTimes, r, fallbackSecPerRow);
            double rt1 = RowTimeAt(rowTimes, r + 1, fallbackSecPerRow);
            double rDur = Math.Max(0.01, rt1 - rt0);
            int ticks = Math.Clamp((int)Math.Round(rDur * 50.0), 1, 24);

            if (row.Cmd is Gt2Constants.CmdPortaUp or Gt2Constants.CmdPortaDown or Gt2Constants.CmdTonePorta)
            {
                activeCmd = row.Cmd;
                activePtr = row.Data;
                if (activeCmd == Gt2Constants.CmdTonePorta && r == rStart && prevFreqWord > 1.0 && Math.Abs(prevFreqWord - targetFw) > 1.0)
                    curFw = prevFreqWord;
            }
            else if (row.Cmd != Gt2Constants.CmdNone || row.Data != 0)
            {
                activeCmd = Gt2Constants.CmdNone;
                activePtr = 0;
            }

            double pStart = PalFreqWordToMidi(curFw);
            double dSt0 = Math.Abs(pStart - targetMidiPitch);
            if (dSt0 > maxDevSt) maxDevSt = dSt0;
            float off0 = (float)Math.Max(0.0, rt0 - startSec);
            if (pts.Count == 0 || Math.Abs(pts[^1].OffsetSec - off0) > 0.001f || Math.Abs(pts[^1].PitchFloat - pStart) > 0.02)
                pts.Add(new PitchCurveSample(off0, (float)Math.Clamp(pStart, 0.0, 127.0)));

            if (activeCmd != Gt2Constants.CmdNone && activePtr > 0 && activePtr <= Math.Min(tables.StL.Count, tables.StR.Count))
            {
                byte stL = tables.StL[activePtr - 1];
                byte stR = tables.StR[activePtr - 1];
                double deltaFwPerTick;
                if ((stL & 0x80) != 0)
                {
                    double nextSemiFw = MidiToPalFreqWord(Math.Min(127.0, targetMidiPitch + 1.0));
                    double semitoneDiff = Math.Max(0.0, nextSemiFw - targetFw);
                    deltaFwPerTick = stR < 32 ? Math.Floor(semitoneDiff / (1L << stR)) : 0.0;
                }
                else
                {
                    deltaFwPerTick = (stL << 8) | stR;
                }
                if (deltaFwPerTick > 0.0)
                {
                    double step = deltaFwPerTick * ticks;
                    if (activeCmd == Gt2Constants.CmdPortaUp)
                        curFw = Math.Min(65535.0, curFw + step);
                    else if (activeCmd == Gt2Constants.CmdPortaDown)
                        curFw = Math.Max(1.0, curFw - step);
                    else if (activeCmd == Gt2Constants.CmdTonePorta)
                    {
                        if (curFw < targetFw)
                            curFw = Math.Min(targetFw, curFw + step);
                        else if (curFw > targetFw)
                            curFw = Math.Max(targetFw, curFw - step);
                    }
                }
            }
            else if (activeCmd == Gt2Constants.CmdTonePorta && activePtr == 0 && r == rStart && prevFreqWord > 1.0)
            {
                curFw = targetFw;
            }

            double pEnd = PalFreqWordToMidi(curFw);
            double dSt1 = Math.Abs(pEnd - targetMidiPitch);
            if (dSt1 > maxDevSt) maxDevSt = dSt1;
            float off1 = (float)Math.Max(0.0, rt1 - startSec);
            if (Math.Abs(pEnd - pStart) > 0.02 || r == lim - 1)
                pts.Add(new PitchCurveSample(off1, (float)Math.Clamp(pEnd, 0.0, 127.0)));
        }

        endFreqWord = curFw;
        return maxDevSt >= 0.08 && pts.Count >= 2 ? [.. pts] : null;
    }

    private static ulong LoadTrackerChipsProgressive(
        TrackerRow[][] chRows,
        int totalRows,
        IReadOnlyList<InstrumentDef> instruments,
        SongTables tables,
        double[]? rowTimesSec,
        double secPerRow,
        int numSids,
        string[] chipModels,
        int ms,
        int viceStereoMode,
        IReadOnlySet<int>? activeVoices,
        bool isNtsc = false)
    {
        if (totalRows <= 0)
        {
            NativeDsp.chipforge_audio_stop();
            return 0;
        }

        int safeNumSids = Math.Clamp(numSids, 1, 3);
        int totalVoices = safeNumSids * 3;

        // Compact on a deep playback-snapshot clone whenever raw tables exceed 255 rows or have >255 jump targets,
        // leaving caller instruments / interactive Tracker IDs completely untouched.
        (instruments, chRows, tables) = TablePruner.CompactForPlaybackSnapshot(
            instruments, chRows, totalRows, tables, multispeed: ms, isNtsc: isNtsc);

        ushort mutedVoiceMask = 0;
        if (activeVoices is not null)
        {
            for (int v = 0; v < totalVoices; v++)
            {
                if (!activeVoices.Contains(v))
                    mutedVoiceMask |= (ushort)(1 << v);
            }
        }

        var chipIs6581 = new byte[safeNumSids];
        for (int c = 0; c < safeNumSids; c++)
        {
            string model = c < chipModels.Length ? chipModels[c] : (chipModels.Length > 0 ? chipModels[0] : "8580");
            chipIs6581[c] = model.Contains("6581", StringComparison.OrdinalIgnoreCase) ? (byte)1 : (byte)0;
        }

        var rowTimes = new double[totalRows + 1];
        for (int r = 0; r <= totalRows; r++)
        {
            double t = RowTimeAt(rowTimesSec, r, secPerRow);
            rowTimes[r] = r > 0 && t < rowTimes[r - 1] ? rowTimes[r - 1] : t;
        }
        // Add release tail duration for the final row so sustained/releasing notes ring out naturally.
        rowTimes[totalRows] += 0.50;

        var rows = new NativeTrackerPreviewRow[totalVoices * totalRows];
        for (int ch = 0; ch < totalVoices; ch++)
        {
            var col = ch < chRows.Length ? chRows[ch] : [];
            int baseIdx = ch * totalRows;
            for (int r = 0; r < totalRows; r++)
            {
                if (r < col.Length)
                {
                    var src = col[r];
                    rows[baseIdx + r] = new NativeTrackerPreviewRow
                    {
                        Note = src.Note,
                        Inst = src.Inst,
                        Cmd = src.Cmd,
                        Data = src.Data,
                    };
                }
                else
                {
                    rows[baseIdx + r] = new NativeTrackerPreviewRow
                    {
                        Note = Gt2Constants.NoteRest,
                        Inst = 0,
                        Cmd = 0,
                        Data = 0,
                    };
                }
            }
        }

        int maxInstId = 0;
        foreach (var ins in instruments)
        {
            if (ins.Id > maxInstId)
                maxInstId = ins.Id;
        }
        var insts = new NativeTrackerPreviewInst[Math.Max(1, maxInstId)];
        for (int i = 0; i < insts.Length; i++)
        {
            insts[i] = new NativeTrackerPreviewInst
            {
                Ad = 0x09,
                Sr = 0xA6,
                GateTimer = Gt2Constants.DefaultGateTimer,
                FirstWave = Gt2Constants.FirstWaveTestGate,
            };
        }
        foreach (var ins in instruments)
        {
            if (ins.Id < 1 || ins.Id > insts.Length)
                continue;
            insts[ins.Id - 1] = new NativeTrackerPreviewInst
            {
                Ad = ins.Ad,
                Sr = ins.Sr,
                GateTimer = ins.GateTimer,
                FirstWave = ins.FirstWave,
                VibDelay = ins.VibDelay,
                IsPerNoteFilter = ins.IsPerNoteFilter ? (byte)1 : (byte)0,
                Pad = 0,
                WtPtr = (ushort)Math.Clamp(ins.WtPtr, 0, ushort.MaxValue),
                PtPtr = (ushort)Math.Clamp(ins.PtPtr, 0, ushort.MaxValue),
                FtPtr = (ushort)Math.Clamp(ins.FtPtr, 0, ushort.MaxValue),
                StPtr = (ushort)Math.Clamp(ins.StPtr, 0, ushort.MaxValue),
            };
        }

        byte stereoMode = safeNumSids >= 2 ? (byte)Math.Clamp(viceStereoMode, 0, 2) : (byte)0;
        SetViceStereoMode(stereoMode);

        return NativeDsp.LoadSidPreviewChipsProgressive(
            (uint)safeNumSids,
            ms,
            DefaultSampleRate,
            mutedVoiceMask,
            chipIs6581,
            totalRows,
            rowTimes,
            rows,
            insts,
            CollectionsMarshal.AsSpan(tables.WtL),
            CollectionsMarshal.AsSpan(tables.WtR),
            CollectionsMarshal.AsSpan(tables.PtL),
            CollectionsMarshal.AsSpan(tables.PtR),
            CollectionsMarshal.AsSpan(tables.FtL),
            CollectionsMarshal.AsSpan(tables.FtR),
            CollectionsMarshal.AsSpan(tables.StL),
            CollectionsMarshal.AsSpan(tables.StR),
            isNtsc: isNtsc);
    }

    /// <summary>
    /// Returns 1-based SID voice/channel numbers (1..totalVoices) that contain active notes without a valid
    /// assigned instrument (e.g. after deleting an instrument in Synth without reassigning).
    /// </summary>
    public static IReadOnlyList<int> ValidateSidPreviewInstruments(ConversionOptions opts)
    {
        if (opts.StandaloneSong is not null || string.IsNullOrWhiteSpace(opts.MidiPath))
            return [];

        var prep = PrepareSidAllocation(opts);
        var chRows = prep.Alloc.ChRows;
        var validIds = prep.Alloc.Instruments.Select(i => i.Id).ToHashSet();
        int chLimit = Math.Min(prep.NumSids * 3, chRows.Length);

        var missingChannels = new List<int>();
        for (int ch = 0; ch < chLimit; ch++)
        {
            var rows = chRows[ch];
            int activeInst = 0;
            bool chMissing = false;
            for (int r = 0; r < rows.Length; r++)
            {
                if (rows[r].Inst > 0)
                    activeInst = rows[r].Inst;
                if (rows[r].Note >= Gt2Constants.NoteMin && rows[r].Note <= Gt2Constants.NoteMax)
                {
                    if (activeInst <= 0 || !validIds.Contains(activeInst))
                    {
                        chMissing = true;
                        break;
                    }
                }
            }
            if (chMissing)
                missingChannels.Add(ch + 1);
        }
        return missingChannels;
    }

    public static (ulong TotalFrames, int VoiceCount) LoadSidPreview(
        ConversionOptions opts,
        IReadOnlySet<int>? activeVoices = null)
    {
        if (opts.StandaloneSong is { } standalone)
            return LoadStandaloneSidPreview(opts, standalone, activeVoices);

        var prep = PrepareSidAllocation(opts);
        PublishSidSnapshotState(opts, prep);
        int numSids = prep.NumSids;
        int totalVoices = numSids * 3;
        var timeline = opts.MutableArrangement is { Patterns.Count: > 0 } && prep.RowTimesSec is { } mutRowTimes
            ? BuildStandalonePreviewTimeline(prep.Alloc.ChRows, prep.TotRows, prep.Alloc.Instruments, prep.Alloc.Tables, mutRowTimes, activeVoices)
            : BuildPreviewTimeline(opts, prep, activeVoices);

        if (timeline.Count == 0)
        {
            LastSidPreviewChipCount = 0;
            lock (_stateLock)
            {
                if (_stateEpoch == prep.StateEpoch)
                    LastPreviewTimeline = timeline;
            }
            NativeDsp.chipforge_audio_stop();
            return (0, totalVoices);
        }

        ulong frames = LoadTrackerChipsProgressive(
            prep.Alloc.ChRows,
            prep.TotRows,
            prep.Alloc.Instruments,
            prep.Alloc.Tables,
            prep.RowTimesSec,
            prep.SecPerRow,
            numSids,
            prep.ChipModels,
            prep.Ms,
            opts.ViceStereoPreviewMode,
            activeVoices,
            isNtsc: opts.VideoStandard == VideoStandard.Ntsc);

        LastSidPreviewChipCount = frames > 0 ? numSids : 0;
        lock (_stateLock)
        {
            if (_stateEpoch == prep.StateEpoch)
                LastPreviewTimeline = timeline;
        }
        return (frames, totalVoices);
    }

    /// <summary>
    /// Renders and loads a temporary isolated slot audition into the audio player without mutating
    /// <see cref="LastSidInstruments"/>, <see cref="LastTrackerSnapshot"/>, or the cached song allocation.
    /// </summary>
    public static ulong LoadSidSlotAuditionPreview(
        ConversionOptions opts,
        IReadOnlySet<int>? activeVoices = null)
    {
        if (opts.StandaloneSong is not null || string.IsNullOrWhiteSpace(opts.MidiPath))
            return 0;

        long capturedEpoch;
        lock (_stateLock)
            capturedEpoch = _stateEpoch;
        var prep = PrepareSidAllocationCore(opts);
        bool is6581 = prep.ChipModels.Length > 0 && prep.ChipModels[0].Contains("6581", StringComparison.OrdinalIgnoreCase);
        ApplyCustomizedInstruments(prep.Alloc.Instruments, prep.Alloc.Tables, is6581);
        Stage3Fx.EnforceAllChipsZeroFilterConflicts(prep.Alloc.ChRows, prep.Alloc.Instruments, prep.Alloc.Tables, prep.NumSids, prep.TotRows);
        TrackerCellOverride.ApplyTo(prep.Alloc.ChRows, opts.TrackerOverrides);
        if (opts.TrackerOverrides is { Count: > 0 })
        {
            prep = prep with
            {
                RowTimesSec = ComputeSidAllocationRowTimes(prep.Alloc.ChRows, prep.Alloc.Tables, prep.TotRows, prep.Ms, opts.VideoStandard, prep.SecPerRow)
            };
        }
        var timeline = BuildPreviewTimeline(opts, prep, activeVoices);
        if (timeline.Count == 0)
        {
            LastSidPreviewChipCount = 0;
            lock (_stateLock)
            {
                if (_stateEpoch == capturedEpoch)
                    LastPreviewTimeline = timeline;
            }
            NativeDsp.chipforge_audio_stop();
            return 0;
        }

        ulong frames = LoadTrackerChipsProgressive(
            prep.Alloc.ChRows,
            prep.TotRows,
            prep.Alloc.Instruments,
            prep.Alloc.Tables,
            prep.RowTimesSec,
            prep.SecPerRow,
            prep.NumSids,
            prep.ChipModels,
            prep.Ms,
            opts.ViceStereoPreviewMode,
            activeVoices,
            isNtsc: opts.VideoStandard == VideoStandard.Ntsc);

        LastSidPreviewChipCount = frames > 0 ? prep.NumSids : 0;
        lock (_stateLock)
        {
            if (_stateEpoch == capturedEpoch)
                LastPreviewTimeline = timeline;
        }
        return frames;
    }

    private static (ulong TotalFrames, int VoiceCount) LoadStandaloneSidPreview(
        ConversionOptions opts,
        StandaloneSongSpec spec,
        IReadOnlySet<int>? activeVoices)
    {
        int ms = Math.Clamp(opts.Multispeed, 0, 16);
        int numSids = Math.Clamp(opts.NumSids, 1, 3);
        int totalVoices = numSids * 3;
        var chipModels = DualSid.ResolveSidModels(
            opts.SidModel.ToCliString(),
            numSids,
            opts.SidModels?.Select(m => m.ToCliString()));

        List<InstrumentDef> instruments;
        SongTables tables;
        int totalRows;
        double secPerRow;
        int barRows;
        int beatRows = Math.Clamp(spec.RowsPerBeat, 2, 8);
        TrackerRow[][] chRows;

        int initialTempoTicks = 6;
        bool isImportedSng = !string.IsNullOrWhiteSpace(spec.ImportedSngPath) && File.Exists(spec.ImportedSngPath);
        MutableArrangementData? effectiveArrangement = spec.Arrangement is { Patterns.Count: > 0 } ? spec.Arrangement : null;
        if (isImportedSng)
        {
            var sng = SngReader.ReadFile(spec.ImportedSngPath!, ms, spec.ImportedSngSubtuneIndex);
            numSids = Math.Clamp(sng.NumSids, 1, 3);
            totalVoices = numSids * 3;
            chipModels = DualSid.ResolveSidModels(
                opts.SidModel.ToCliString(),
                numSids,
                opts.SidModels?.Select(m => m.ToCliString()));
            instruments = sng.Instruments;
            tables = sng.Tables;
            secPerRow = sng.SecPerRow;
            barRows = sng.BarRows;
            initialTempoTicks = sng.InitialTempoTicks;
            if (effectiveArrangement is not null)
            {
                chRows = effectiveArrangement.ExpandToChannelRows(totalVoices, out totalRows);
                totalRows = Math.Max(1, totalRows);
            }
            else
            {
                totalRows = Math.Max(sng.TotalRows, spec.TotalRows);
                chRows = new TrackerRow[totalVoices][];
                for (int ch = 0; ch < totalVoices; ch++)
                {
                    var col = new TrackerRow[totalRows];
                    var src = ch < sng.ExpandedRows.Length ? sng.ExpandedRows[ch] : [];
                    for (int r = 0; r < totalRows; r++)
                        col[r] = r < src.Length ? src[r] : new TrackerRow { Note = Gt2Constants.NoteRest };
                    chRows[ch] = col;
                }
            }
        }
        else
        {
            tables = new SongTables();
            tables.WtL.Add(0x41); tables.WtR.Add(0x00);
            tables.WtL.Add(0xFF); tables.WtR.Add(0x01);
            instruments =
            [
                new InstrumentDef
                {
                    Id = 1,
                    Name = "Init SID",
                    Ad = 0x1A,
                    Sr = 0xA6,
                    FirstWave = 0x09,
                    GateTimer = 0x02,
                    VibDelay = 0x14,
                    WtPtr = 1,
                }
            ];
            secPerRow = spec.SecPerRow;
            barRows = spec.BarRows;
            if (effectiveArrangement is not null)
            {
                chRows = effectiveArrangement.ExpandToChannelRows(totalVoices, out totalRows);
                totalRows = Math.Max(1, totalRows);
            }
            else
            {
                totalRows = spec.TotalRows;
                chRows = new TrackerRow[totalVoices][];
                for (int ch = 0; ch < totalVoices; ch++)
                {
                    var col = new TrackerRow[totalRows];
                    for (int r = 0; r < totalRows; r++)
                        col[r] = new TrackerRow { Note = Gt2Constants.NoteRest };
                    chRows[ch] = col;
                }
            }
        }
        TrackerCellOverride.ApplyTo(chRows, opts.TrackerOverrides);
        bool is6581 = chipModels.Length > 0 && chipModels[0].Contains("6581", StringComparison.OrdinalIgnoreCase);
        ApplyCustomizedInstruments(instruments, tables, is6581);

        lock (_stateLock)
        {
            if (_manualInstrumentMode)
            {
                instruments = instruments
                    .Where(ins => _manualAllowedIds.Contains(ins.Id)
                        || (ins.BakedFromInstId > 0 && _manualAllowedIds.Contains(ins.BakedFromInstId)))
                    .ToList();
                var presentIds = instruments.Select(i => i.Id).ToHashSet();
                foreach (int allowedId in _manualAllowedIds.OrderBy(x => x))
                {
                    if (!presentIds.Contains(allowedId) && _customizedInstruments.TryGetValue(allowedId, out var cust))
                        instruments.Add(cust.Clone());
                }
            }
            LastSidInstruments = instruments;
            _lastTables = tables;
            foreach (var ins in instruments)
            {
                bool overwriteFromMidi = !_customizedInstruments.ContainsKey(ins.Id)
                    && !_manualInstrumentMode
                    && _instrumentProvenance.TryGetValue(ins.Id, out var prevProv)
                    && prevProv.SourceKind == "autotune";
                RecordBaselineLocked(ins, "standalone", null, overwrite: overwriteFromMidi);
            }
        }
        double frameHz = opts.VideoStandard == VideoStandard.Ntsc ? GmPrograms.NtscFps : GmPrograms.PalFps;
        double tickHz = frameHz * (ms == 0 ? 0.5 : Math.Max(1, ms));
        int fallbackTicks = isImportedSng
            ? initialTempoTicks
            : Math.Clamp((int)Math.Round(secPerRow * tickHz), 2, 127);
        double[] rowTimes = SngReader.ComputeRowTimestamps(chRows, tables, totalRows, tickHz, fallbackTicks);
        double totalDurSec = rowTimes.Length > totalRows ? rowTimes[totalRows] : totalRows * secPerRow;
        double avgSecPerRow = totalRows > 0 && totalDurSec > 0 ? totalDurSec / totalRows : secPerRow;
        double barDurSec = barRows * avgSecPerRow;
        LastTimelineMeta = new PreviewTimelineMeta(
            spec.Bars, 1, spec.Bars, totalDurSec, barDurSec, spec.TsNum, spec.TsDen);

        var chipModelEnums = chipModels
            .Select(m => string.Equals(m, "6581", StringComparison.OrdinalIgnoreCase) ? SidChipModel.Mos6581 : SidChipModel.Mos8580)
            .ToArray();
        int? effectivePatternLen = opts.PatternLen ?? (!isImportedSng ? Math.Clamp(barRows, 4, 128) : null);
        LastTrackerSnapshot = effectiveArrangement is not null
            ? PreviewTrackerSnapshot.BuildFromArrangement(
                effectiveArrangement, chRows, totalRows, avgSecPerRow, barRows, beatRows, totalRows, 1,
                spec.TsNum, spec.TsDen, numSids, chipModelEnums, instruments, tables, rowTimes)
            : PreviewTrackerSnapshot.Build(
                chRows, totalRows, avgSecPerRow, barRows, beatRows, totalRows, 1,
                spec.TsNum, spec.TsDen, numSids, chipModelEnums, instruments, tables, effectivePatternLen, rowTimes, opts.ChannelPatternLens);

        var timeline = BuildStandalonePreviewTimeline(chRows, totalRows, instruments, tables, rowTimes, activeVoices);
        LastPreviewTimeline = timeline;
        if (totalRows <= 0 || rowTimes.Length <= totalRows)
        {
            LastSidPreviewChipCount = 0;
            NativeDsp.chipforge_audio_stop();
            return (0, totalVoices);
        }

        ulong frames = LoadTrackerChipsProgressive(
            chRows,
            totalRows,
            instruments,
            tables,
            rowTimes,
            avgSecPerRow,
            numSids,
            chipModels,
            ms,
            opts.ViceStereoPreviewMode,
            activeVoices,
            isNtsc: opts.VideoStandard == VideoStandard.Ntsc);

        LastSidPreviewChipCount = frames > 0 ? numSids : 0;
        return (frames, totalVoices);
    }

    public static void SetViceStereoMode(byte mode)
    {
        try
        {
            NativeDsp.chipforge_audio_set_vice_stereo(mode);
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    public static void SetLiveVoiceMuteMask(ushort mask)
    {
        try
        {
            NativeDsp.chipforge_audio_set_live_voice_mute_mask(mask);
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    public static void ClearPreviewTimeline()
    {
        lock (_stateLock)
        {
            LastPreviewTimeline = [];
            LastSidPreviewChipCount = 0;
        }
    }

    public static void SetPreviewTimeline(IReadOnlyList<PreviewNoteEvent> events, int sidChipCount = 0)
    {
        lock (_stateLock)
        {
            LastPreviewTimeline = events ?? [];
            LastSidPreviewChipCount = Math.Clamp(sidChipCount, 0, 3);
        }
    }

    public static void RebuildPreviewTimelineFromSnapshot(PreviewTrackerSnapshot snap)
    {
        if (snap is null || snap.TotalRows <= 0)
            return;
        double[] rowTimes = snap.RowTimesSec is { Length: > 0 } rt && rt.Length > snap.TotalRows
            ? rt
            : Enumerable.Range(0, snap.TotalRows + 1).Select(r => r * Math.Max(0.001, snap.SecPerRow)).ToArray();
        var timeline = BuildStandalonePreviewTimeline(
            snap.ChannelRows,
            snap.TotalRows,
            snap.Instruments,
            snap.Tables,
            rowTimes,
            activeVoices: null);
        lock (_stateLock)
        {
            LastPreviewTimeline = timeline;
            LastSidPreviewChipCount = Math.Clamp(snap.NumSids, 0, 3);
        }
    }

    /// <summary>Loads an interleaved stereo float PCM buffer into the native audio player and starts playback (feeding scopes &amp; spectrum).</summary>
    public static unsafe void LoadStereoPcmAndPlay(float[] interleavedStereo, uint sampleRate, int viceStereoMode = 1)
    {
        if (interleavedStereo is null || interleavedStereo.Length < 2)
        {
            Stop();
            return;
        }
        lock (_stateLock)
        {
            LastPreviewTimeline = [];
            LastSidPreviewChipCount = 0;
        }
        SetViceStereoMode((byte)Math.Clamp(viceStereoMode, 0, 2));
        nuint frames = (nuint)(interleavedStereo.Length / 2);
        fixed (float* pPcm = interleavedStereo)
            _ = NativeDsp.chipforge_audio_load_stereo_pcm(pPcm, frames, Math.Max(8000u, sampleRate));
        Play();
    }

    public static bool TryGetVoiceScope(int voiceIdx, float[] outScope)
    {
        if (voiceIdx < 0 || outScope.Length == 0)
            return false;
        try
        {
            fixed (float* pScope = outScope)
            {
                return NativeDsp.chipforge_audio_get_voice_scope((uint)voiceIdx, pScope, (nuint)outScope.Length) != 0;
            }
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    public static bool TryGetVoiceCtrl(int voiceIdx, out byte ctrl)
    {
        ctrl = 0;
        if (voiceIdx < 0)
            return false;
        try
        {
            int raw = NativeDsp.chipforge_audio_get_voice_ctrl((uint)voiceIdx);
            if (raw < 0) return false;
            ctrl = (byte)raw;
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    public static bool TryGetChipScope(int chipIdx, float[] outScope)
    {
        if (chipIdx < 0 || outScope.Length == 0)
            return false;
        try
        {
            fixed (float* pScope = outScope)
            {
                return NativeDsp.chipforge_audio_get_chip_scope((uint)chipIdx, pScope, (nuint)outScope.Length) != 0;
            }
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    public static bool TryGetVoiceScopeAt(int voiceIdx, ulong framePos, float[] outScope)
    {
        if (voiceIdx < 0 || outScope is null || outScope.Length == 0)
            return false;
        fixed (float* pScope = outScope)
        {
            return NativeDsp.chipforge_audio_get_voice_scope_at((uint)voiceIdx, (nuint)framePos, pScope, (nuint)outScope.Length) != 0;
        }
    }

    public static bool TryGetVoiceCtrlAt(int voiceIdx, ulong framePos, out byte ctrl)
    {
        ctrl = 0;
        if (voiceIdx < 0)
            return false;
        int raw = NativeDsp.chipforge_audio_get_voice_ctrl_at((uint)voiceIdx, (nuint)framePos);
        if (raw < 0) return false;
        ctrl = (byte)raw;
        return true;
    }

    public static bool TryGetChipScopeAt(int chipIdx, ulong framePos, float[] outScope)
    {
        if (chipIdx < 0 || outScope is null || outScope.Length == 0)
            return false;
        fixed (float* pScope = outScope)
        {
            return NativeDsp.chipforge_audio_get_chip_scope_at((uint)chipIdx, (nuint)framePos, pScope, (nuint)outScope.Length) != 0;
        }
    }

    public static bool TryGetChipRegisters(int chipIndex, Span<byte> dest)
    {
        if (chipIndex < 0 || dest.Length < 25)
            return false;
        fixed (byte* pRegs = dest)
        {
            return NativeDsp.chipforge_audio_get_chip_regs((uint)chipIndex, pRegs, (uint)dest.Length) != 0;
        }
    }

    public static bool TryGetChipRegistersAt(long frameIdx, int chipIndex, Span<byte> dest)
    {
        if (frameIdx < 0 || chipIndex < 0 || dest.Length < 25)
            return false;
        fixed (byte* pRegs = dest)
        {
            return NativeDsp.chipforge_audio_get_chip_regs_at((nuint)frameIdx, (uint)chipIndex, pRegs, (uint)dest.Length) != 0;
        }
    }

    public static bool Play() => NativeDsp.chipforge_audio_play() != 0;
    public static void Pause() => NativeDsp.chipforge_audio_pause();
    public static void Stop() => NativeDsp.chipforge_audio_stop();
    public static void Seek(ulong frame) => NativeDsp.chipforge_audio_seek((nuint)frame);
    public static void SetLoop(ulong startFrame, ulong endFrame) => NativeDsp.chipforge_audio_set_loop((nuint)startFrame, (nuint)endFrame);
    public static void SetSpeed(uint speedPct) => NativeDsp.chipforge_audio_set_speed(speedPct);

    public static AudioPlayerStatus GetStatus()
    {
        NativeDsp.chipforge_audio_status(out var frame, out var total, out var sr, out var playing);
        return new AudioPlayerStatus(frame, total, sr, playing != 0);
    }

    public static ulong GetBufferedFrames()
    {
        try
        {
            return (ulong)NativeDsp.chipforge_audio_buffered_frames();
        }
        catch (EntryPointNotFoundException)
        {
            return GetStatus().TotalFrames;
        }
    }

    public static void GetScopeAndSpectrum(float[] scopeBuf, float[] spectrumBins)
    {
        if (scopeBuf is null || scopeBuf.Length == 0 || spectrumBins is null || spectrumBins.Length == 0)
            return;
        fixed (float* pScope = scopeBuf)
        fixed (float* pBins = spectrumBins)
        {
            NativeDsp.chipforge_audio_get_scope(
                pScope, (nuint)scopeBuf.Length,
                pBins, (nuint)spectrumBins.Length);
        }
    }

    public static void GetScopeAndSpectrumAt(ulong framePos, float[] scopeBuf, float[] spectrumBins)
    {
        if (scopeBuf is null || scopeBuf.Length == 0 || spectrumBins is null || spectrumBins.Length == 0)
            return;
        fixed (float* pScope = scopeBuf)
        fixed (float* pBins = spectrumBins)
        {
            NativeDsp.chipforge_audio_get_scope_at(
                (nuint)framePos,
                pScope, (nuint)scopeBuf.Length,
                pBins, (nuint)spectrumBins.Length);
        }
    }

    public static void AuditionSidInstrument(
        InstrumentDef ins,
        int pitch = 60,
        bool is6581 = false,
        int multispeed = 1,
        float gateSec = 0.0f,
        float velocity = 1.0f) =>
        AuditionSidInstrumentLayers([(ins, 0.0f, (byte)15)], pitch, is6581, multispeed, gateSec, velocity);

    private static (NativeSidGenome Genome, NativeFilterSpec Filter, bool HasFilter) BuildLiveGenomeAndFilterLocked(
        InstrumentDef ins,
        SongTables tables,
        int multispeed)
    {
        var genome = BuildGenomeFromInstrumentLocked(
            ins, tables, 12, _customGenomes, _customWavetables, _customWavetableExternalSteps, sanitizeExternalJumps: true);
        bool hasFilt = _customFilters.TryGetValue(ins.Id, out var custFilt) && custFilt.FiltEnabled != 0;
        if (!hasFilt && ins.IsPerNoteFilter && ins.FtPtr > 0)
        {
            var (_, tableFilt, _, _) = GenomeTables.ReadGenomeDetailed(ins, tables, Math.Max(1, multispeed));
            if (tableFilt.FiltEnabled != 0)
            {
                custFilt = tableFilt;
                hasFilt = true;
            }
        }
        return (genome, hasFilt ? custFilt : default, hasFilt);
    }

    internal static NativeSidPreviewNote[] BuildLiveAuditionNotes(
        IReadOnlyList<(InstrumentDef Inst, float DetuneCents, byte LayerVol)> layers,
        int pitch,
        int multispeed,
        float gateSec) =>
        BuildLiveAuditionNotesWithInstIds(layers, pitch, multispeed, gateSec).Notes;

    private static (NativeSidPreviewNote[] Notes, ushort[] InstIds) BuildLiveAuditionNotesWithInstIds(
        IReadOnlyList<(InstrumentDef Inst, float DetuneCents, byte LayerVol)> layers,
        int pitch,
        int multispeed,
        float gateSec)
    {
        if (layers.Count == 0)
            return ([], []);

        int keyPitch = Math.Clamp(pitch, 24, 96);
        var builtNotes = new List<NativeSidPreviewNote>(layers.Count);
        var builtInstIds = new List<ushort>(layers.Count);
        lock (_stateLock)
        {
            var tables = _lastTables ?? new SongTables();
            for (int i = 0; i < layers.Count; i++)
            {
                var (ins, detuneCents, layerVol) = layers[i];
                var (genome, filt, hasFilt) = BuildLiveGenomeAndFilterLocked(ins, tables, multispeed);
                int transposeSemis = (int)Math.Round(detuneCents / 100.0f);
                int rawLayerPitch = keyPitch + transposeSemis;
                if (i > 0 && (rawLayerPitch < Gt2Constants.MidiNoteOffset || rawLayerPitch > 107))
                    continue;
                int layerPitch = Math.Clamp(rawLayerPitch, Gt2Constants.MidiNoteOffset, 107);
                int maxWtRel = 0;
                int wtLen = Math.Clamp((int)genome.WtLen, 1, 16);
                unsafe
                {
                    for (int wi = 0; wi < wtLen; wi++)
                    {
                        byte w = genome.WtWave[wi];
                        byte n = genome.WtNote[wi];
                        if (w is >= 0x10 and < 0xF0 && n < Gt2Constants.NoteMin && n > maxWtRel)
                            maxWtRel = n;
                    }
                }
                if (maxWtRel > 0 && (layerPitch - Gt2Constants.MidiNoteOffset) + maxWtRel > Gt2Constants.MaxFreqTableIndex)
                {
                    int gtNote = MidiParser.MidiPitchToGt(layerPitch, maxWtRel);
                    layerPitch = Math.Clamp((gtNote - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset, 12, 107);
                }

                float dynVal = Math.Clamp(0.95f * (Math.Clamp(layerVol, (byte)1, (byte)15) / 15.0f), 0.1f, 1.0f);
                builtNotes.Add(new NativeSidPreviewNote
                {
                    StartSec = 0.0f,
                    DurSec = gateSec > 0.0f ? gateSec : 1.0f,
                    Pitch = layerPitch,
                    DynVal = dynVal,
                    Genome = genome,
                    Filter = filt,
                    HasFilter = hasFilt ? (byte)1 : (byte)0,
                });
                builtInstIds.Add((ushort)Math.Clamp(ins.Id, 0, ushort.MaxValue));
            }
        }
        return (builtNotes.ToArray(), builtInstIds.ToArray());
    }

    public static void AuditionSidInstrumentLayers(
        IReadOnlyList<(InstrumentDef Ins, float DetuneCents, byte LayerVol)> layers,
        int pitch = 60,
        bool is6581 = false,
        int multispeed = 1,
        float gateSec = 0.0f,
        float velocity = 1.0f)
    {
        if (layers.Count == 0)
            return;

        var (notes, instIds) = BuildLiveAuditionNotesWithInstIds(layers, pitch, multispeed, gateSec);
        if (notes.Length == 0)
            return;

        int keyPitch = Math.Clamp(pitch, 24, 96);
        SyncLiveSpeedTable();
        float clampedVel = Math.Clamp(velocity, 0.0f, 1.0f);
        unsafe
        {
            fixed (NativeSidPreviewNote* pNotes = notes)
            fixed (ushort* pInstIds = instIds)
            {
                NativeDsp.chipforge_audio_live_notes_on(
                    pNotes,
                    pInstIds,
                    (nuint)notes.Length,
                    keyPitch,
                    clampedVel,
                    is6581 ? (byte)1 : (byte)0,
                    multispeed,
                    Math.Max(0.0f, gateSec));
            }
        }
    }

    private static void SyncLiveSpeedTable()
    {
        var st = GetCustomSpeedTable();
        if (st.Count == 0)
        {
            unsafe
            {
                NativeDsp.chipforge_audio_live_set_speed_table(null, null, 0);
            }
            return;
        }
        int len = Math.Min(st.Count, 256);
        var stL = new byte[len];
        var stR = new byte[len];
        for (int i = 0; i < len; i++)
        {
            stL[i] = st[i].L;
            stR[i] = st[i].R;
        }
        unsafe
        {
            fixed (byte* pStL = stL)
            fixed (byte* pStR = stR)
            {
                NativeDsp.chipforge_audio_live_set_speed_table(pStL, pStR, (nuint)len);
            }
        }
    }

    public static void UpdateLiveAuditionParams(InstrumentDef ins, int multispeed = 1)
    {
        ArgumentNullException.ThrowIfNull(ins);
        SyncLiveSpeedTable();
        NativeSidSynthPatch patch;
        lock (_stateLock)
        {
            var tables = _lastTables ?? new SongTables();
            var (genome, filt, hasFilt) = BuildLiveGenomeAndFilterLocked(ins, tables, multispeed);
            patch = new NativeSidSynthPatch
            {
                Genome = genome,
                Filter = filt,
                HasFilter = hasFilt ? (byte)1 : (byte)0,
            };
        }
        NativeDsp.chipforge_audio_live_update_params((ushort)Math.Clamp(ins.Id, 0, ushort.MaxValue), in patch);
    }

    public static void ReleaseAuditionNote(int pitch) =>
        NativeDsp.chipforge_audio_live_note_off(pitch >= 0 ? Math.Clamp(pitch, 24, 96) : pitch);

    public static void ReleaseAudition() => NativeDsp.chipforge_audio_live_all_notes_off();

    public static void StopAudition() => NativeDsp.chipforge_audio_live_all_notes_off();

    public static void ClearSidInstruments()
    {
        lock (_stateLock)
        {
            LastSidInstruments = [];
            LastPreviewTimeline = [];
            LastTimelineMeta = null;
            LastTrackerSnapshot = null;
            _lastTables = null;
            _customWavetables.Clear();
            _customWavetableExternalSteps.Clear();
            _customGenomes.Clear();
            _customFilters.Clear();
            _customSpeedTable.Clear();
            _hasCustomSpeedTable = false;
            _customFilterTable.Clear();
            _hasCustomFilterTable = false;
            _customRegressionInfo.Clear();
            _variantRules.Clear();
            _customizedInstruments.Clear();
            _instrumentBaselines.Clear();
            _instrumentProvenance.Clear();
            _manualAllowedIds.Clear();
            _manualInstrumentMode = false;
            _suppressAutoAllocation = false;
            _activeMixOptimizationLayer = null;
            _mixOptimizedAutotuneOverlay = null;
            _mixOptimizedTables = null;
            _mixOptimizedInstruments = null;
            _mixOptimizedInstIds.Clear();
            _mixCreatedInstIds.Clear();
            ClearPreMixSnapshotLocked();
            _comboPreviousEventInstMap.Clear();
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
    }

    public static void EnsureDefaultSidInstrumentsLoaded(bool is6581 = false, int multispeed = 1)
    {
        lock (_stateLock)
        {
            if (LastSidInstruments.Count > 0 && _lastTables is not null)
                return;
            var built = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), is6581 ? "6581" : "8580", multispeed);
            LastSidInstruments = built.Instruments;
            _lastTables = built.Tables;
            foreach (var ins in built.Instruments)
                RecordBaselineLocked(ins, "default", null, overwrite: false);
            _stateEpoch++;
        }
    }

    public static void SetInstrumentWavetableSteps(InstrumentDef ins, IReadOnlyList<(byte Wave, byte Note)> steps)
    {
        lock (_stateLock)
        {
            EnterManualModeLocked();
            _manualAllowedIds.Add(ins.Id);
            HashSet<int>? newExt = null;
            if (_customWavetables.TryGetValue(ins.Id, out var prevWt)
                && _customWavetableExternalSteps.TryGetValue(ins.Id, out var prevExt)
                && prevExt.Count > 0)
            {
                var prevExtPairs = new HashSet<(byte Wave, byte Note)>();
                foreach (int extIdx in prevExt)
                {
                    if (extIdx >= 0 && extIdx < prevWt.Count)
                        prevExtPairs.Add(prevWt[extIdx]);
                }
                for (int si = 0; si < steps.Count; si++)
                {
                    if (prevExtPairs.Contains(steps[si]))
                    {
                        newExt ??= [];
                        newExt.Add(si);
                    }
                }
            }
            _customWavetables[ins.Id] = [.. steps];
            if (newExt is { Count: > 0 })
                _customWavetableExternalSteps[ins.Id] = newExt;
            else
                _customWavetableExternalSteps.Remove(ins.Id);
            _customizedInstruments[ins.Id] = ins.Clone();
            _mixOptimizedInstIds.Remove(ins.Id);
            _mixCreatedInstIds.Remove(ins.Id);
            SyncInstrumentEditToMixOverlayLocked(ins.Id);
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
        InstrumentsCustomized?.Invoke();
    }

    public static List<(int Step, byte Wave, byte Note)> GetInstrumentWavetableSteps(InstrumentDef ins)
    {
        SongTables? tables;
        lock (_stateLock)
        {
            if (_customWavetables.TryGetValue(ins.Id, out var custom))
            {
                return custom.Select((s, i) => (i + 1, s.Wave, s.Note)).ToList();
            }
            tables = _lastTables;
        }
        lock (_stateLock)
        {
            if (tables is null || ins.WtPtr <= 0)
                return [];
            return ReadWavetableStepsFromTables(tables, ins.WtPtr, ins.PtPtr, ins.FtPtr)
                .Select((s, i) => (i + 1, s.Wave, s.Note))
                .ToList();
        }
    }

    public static InstrumentDef? CreateCustomInstrument(string name = "Custom SID")
    {
        InstrumentDef ins;
        lock (_stateLock)
        {
            if (LastSidInstruments.Count >= Gt2Constants.MaxInstruments)
                return null;
            var usedIds = LastSidInstruments.Select(i => i.Id).ToHashSet();
            int nextId = AllocateInstrumentIdLocked(usedIds);
            if (nextId <= 0)
                return null;

            EnterManualModeLocked();
            ins = new InstrumentDef
            {
                Id = nextId,
                Name = name,
                Ad = 0x1A,
                Sr = 0xA6,
                FirstWave = 0x09,
                GateTimer = 0x02,
                VibDelay = 0x14,
                WtPtr = 1
            };
            _customWavetables[ins.Id] = [(0x41, 0x00), (0xFF, 0x01)];
            _customWavetableExternalSteps.Remove(ins.Id);
            var list = LastSidInstruments.ToList();
            list.Add(ins);
            LastSidInstruments = list;
            _manualAllowedIds.Add(ins.Id);
            _customizedInstruments[ins.Id] = ins.Clone();
            RecordBaselineLocked(ins, "custom", overwrite: true);
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
        InstrumentsCustomized?.Invoke();
        return ins;
    }

    public static string? GetInstrumentRegressionInfo(int instId)
    {
        lock (_stateLock)
            return _customRegressionInfo.TryGetValue(instId, out var info) ? info : null;
    }

    public static NativeSidGenome GetInstrumentGenome(int instId, InstrumentDef? ins = null)
    {
        lock (_stateLock)
        {
            if (_customGenomes.TryGetValue(instId, out var g))
                return g;
            if (ins is not null && _lastTables is not null)
                return BuildGenomeFromInstrumentLocked(ins, _lastTables, 12, _customGenomes, _customWavetables, _customWavetableExternalSteps);
        }
        return new NativeSidGenome
        {
            Ad = ins?.Ad ?? 0x19,
            Sr = ins?.Sr ?? 0xA6,
            GateTimer = ins?.GateTimer ?? 0x02,
            FirstWave = ins?.FirstWave ?? 0x09,
            VibDelay = ins?.VibDelay ?? 0,
            HasVib = (ins?.VibDelay ?? 0) > 0 ? (byte)1 : (byte)0,
            VibCmp = 4,
            VibShift = 5,
            PtInit = (ins?.PtPtr ?? 0) > 0 ? (ushort)0x800 : (ushort)0,
            MaxGateSec = 4.0f,
        };
    }

    public static void SetInstrumentGenome(int instId, NativeSidGenome genome)
    {
        lock (_stateLock)
        {
            EnterManualModeLocked();
            _manualAllowedIds.Add(instId);
            _customGenomes[instId] = genome;
            var existing = LastSidInstruments.FirstOrDefault(i => i.Id == instId);
            if (existing is not null)
                _customizedInstruments[instId] = existing.Clone();
            _mixOptimizedInstIds.Remove(instId);
            _mixCreatedInstIds.Remove(instId);
            SyncInstrumentEditToMixOverlayLocked(instId);
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
        InstrumentsCustomized?.Invoke();
    }

    public static NativeFilterSpec GetInstrumentFilter(int instId)
    {
        lock (_stateLock)
        {
            if (_customFilters.TryGetValue(instId, out var f))
                return f;
            if (_lastTables is not null && LastSidInstruments.FirstOrDefault(i => i.Id == instId) is { FtPtr: > 0 } ins)
            {
                var (_, rf, _, _) = GenomeTables.ReadGenomeDetailed(ins, _lastTables);
                if (rf.FiltEnabled != 0)
                    return rf;
            }
            return new NativeFilterSpec { FiltEnabled = 0, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x80, FiltRes = 0, FiltVoiceMask = 0x07 };
        }
    }

    public static void SetInstrumentFilter(int instId, NativeFilterSpec filter)
    {
        lock (_stateLock)
        {
            EnterManualModeLocked();
            _manualAllowedIds.Add(instId);
            _customFilters[instId] = filter;
            var existing = LastSidInstruments.FirstOrDefault(i => i.Id == instId);
            if (existing is not null)
                _customizedInstruments[instId] = existing.Clone();
            _mixOptimizedInstIds.Remove(instId);
            _mixCreatedInstIds.Remove(instId);
            SyncInstrumentEditToMixOverlayLocked(instId);
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
        InstrumentsCustomized?.Invoke();
    }

    public static SidFont.SidFontGenomeData GetInstrumentGenomeData(int instId, InstrumentDef? ins = null)
    {
        var g = GetInstrumentGenome(instId, ins);
        return SidFont.SidFontGenomeData.FromNative(in g);
    }

    public static void SetInstrumentGenomeData(int instId, SidFont.SidFontGenomeData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        SetInstrumentGenome(instId, data.ToNative());
    }

    public static SidFont.SidFontFilterData GetInstrumentFilterData(int instId)
    {
        var f = GetInstrumentFilter(instId);
        return SidFont.SidFontFilterData.FromNative(in f);
    }

    public static void SetInstrumentFilterData(int instId, SidFont.SidFontFilterData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        SetInstrumentFilter(instId, data.ToNative());
    }

    public static bool GenomeUsesPulse(SidFont.SidFontGenomeData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var g = data.ToNative();
        return GenomeTables.GenomeUsesPulse(in g);
    }

    public static List<(byte L, byte R)> GetCustomSpeedTable()
    {
        lock (_stateLock)
        {
            if (_hasCustomSpeedTable)
                return [.. _customSpeedTable];
            if (_lastTables is { } t && t.StL.Count > 0)
            {
                int n = Math.Min(Gt2Constants.MaxTableRows, Math.Min(t.StL.Count, t.StR.Count));
                var res = new List<(byte L, byte R)>(n);
                for (int i = 0; i < n; i++)
                    res.Add((t.StL[i], t.StR[i]));
                return res;
            }
            return [];
        }
    }

    public static void SetCustomSpeedTable(IReadOnlyList<(byte L, byte R)> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        lock (_stateLock)
        {
            EnterManualModeLocked();
            _hasCustomSpeedTable = true;
            _customSpeedTable.Clear();
            int n = Math.Min(Gt2Constants.MaxTableRows, rows.Count);
            for (int i = 0; i < n; i++)
                _customSpeedTable.Add(rows[i]);
            if (_lastTables is not null)
            {
                _lastTables.StL.Clear();
                _lastTables.StR.Clear();
                foreach (var (l, r) in _customSpeedTable)
                {
                    _lastTables.StL.Add(l);
                    _lastTables.StR.Add(r);
                }
            }
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
        InstrumentsCustomized?.Invoke();
    }

    public static int EnsureSpeedTableRow(byte l, byte r)
    {
        int ptr = 0;
        bool added = false;
        lock (_stateLock)
        {
            if (!_hasCustomSpeedTable && _lastTables is { } t && t.StL.Count > 0)
            {
                int n = Math.Min(Gt2Constants.MaxTableRows, Math.Min(t.StL.Count, t.StR.Count));
                for (int i = 0; i < n; i++)
                {
                    if (t.StL[i] == l && t.StR[i] == r)
                        return i + 1;
                }
            }
            for (int i = 0; i < _customSpeedTable.Count; i++)
            {
                if (_customSpeedTable[i].L == l && _customSpeedTable[i].R == r)
                    return i + 1;
            }
            if (!_hasCustomSpeedTable && _lastTables is { } lt && lt.StL.Count > 0)
            {
                int n = Math.Min(Gt2Constants.MaxTableRows, Math.Min(lt.StL.Count, lt.StR.Count));
                if (n >= Gt2Constants.MaxTableRows)
                    return 0;
                EnterManualModeLocked();
                for (int i = 0; i < n; i++)
                    _customSpeedTable.Add((lt.StL[i], lt.StR[i]));
                _hasCustomSpeedTable = true;
            }
            else if (_customSpeedTable.Count >= Gt2Constants.MaxTableRows)
            {
                return 0;
            }
            else
            {
                EnterManualModeLocked();
                _hasCustomSpeedTable = true;
            }
            _customSpeedTable.Add((l, r));
            ptr = _customSpeedTable.Count;
            if (_lastTables is not null)
            {
                while (_lastTables.StL.Count < ptr - 1)
                {
                    _lastTables.StL.Add(0);
                    _lastTables.StR.Add(0);
                }
                if (_lastTables.StL.Count == ptr - 1)
                {
                    _lastTables.StL.Add(l);
                    _lastTables.StR.Add(r);
                }
                else
                {
                    _lastTables.StL[ptr - 1] = l;
                    _lastTables.StR[ptr - 1] = r;
                }
            }
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
            added = true;
        }
        if (added)
            InstrumentsCustomized?.Invoke();
        return ptr;
    }

    public static List<(byte L, byte R)> GetCustomFilterTable()
    {
        lock (_stateLock)
        {
            if (_hasCustomFilterTable)
                return [.. _customFilterTable];
            if (_lastTables is { } t && t.FtL.Count > 0)
            {
                int n = Math.Min(Gt2Constants.MaxTableRows, Math.Min(t.FtL.Count, t.FtR.Count));
                var res = new List<(byte L, byte R)>(n);
                for (int i = 0; i < n; i++)
                    res.Add((t.FtL[i], t.FtR[i]));
                return res;
            }
            return [];
        }
    }

    public static int EnsureFilterTableEntry(
        bool is6581,
        byte mode = Gt2Constants.FilterLp,
        byte cutoff = 0x68,
        byte res = 0x05,
        byte voiceMask = 0x07)
    {
        _ = is6581;
        byte row0L = (byte)(0x80 | (mode & 0x70));
        if ((row0L & 0x70) == 0)
            row0L = Gt2Constants.FilterLp;
        byte row0R = (byte)(((res & 0x0F) << 4) | (voiceMask & 0x0F));
        int ptr = 0;
        bool added = false;

        lock (_stateLock)
        {
            if (!_hasCustomFilterTable && _lastTables is { } t && t.FtL.Count > 0)
            {
                int n = Math.Min(Gt2Constants.MaxTableRows, Math.Min(t.FtL.Count, t.FtR.Count));
                for (int i = 0; i + 2 < n; i++)
                {
                    if (t.FtL[i] == row0L
                        && t.FtR[i] == row0R
                        && t.FtL[i + 1] == 0x00
                        && t.FtR[i + 1] == cutoff
                        && t.FtL[i + 2] == Gt2Constants.TableEndJump
                        && t.FtR[i + 2] == 0x00)
                    {
                        return i + 1;
                    }
                }
            }

            for (int i = 0; i + 2 < _customFilterTable.Count; i++)
            {
                if (_customFilterTable[i].L == row0L
                    && _customFilterTable[i].R == row0R
                    && _customFilterTable[i + 1].L == 0x00
                    && _customFilterTable[i + 1].R == cutoff
                    && _customFilterTable[i + 2].L == Gt2Constants.TableEndJump
                    && _customFilterTable[i + 2].R == 0x00)
                {
                    return i + 1;
                }
            }

            if (!_hasCustomFilterTable && _lastTables is { } lt && lt.FtL.Count > 0)
            {
                int n = Math.Min(Gt2Constants.MaxTableRows, Math.Min(lt.FtL.Count, lt.FtR.Count));
                if (n + 3 > Gt2Constants.MaxTableRows)
                    return 0;
                EnterManualModeLocked();
                for (int i = 0; i < n; i++)
                    _customFilterTable.Add((lt.FtL[i], lt.FtR[i]));
                _hasCustomFilterTable = true;
            }
            else if (_customFilterTable.Count + 3 > Gt2Constants.MaxTableRows)
            {
                return 0;
            }
            else
            {
                EnterManualModeLocked();
                _hasCustomFilterTable = true;
            }
            ptr = _customFilterTable.Count + 1;
            _customFilterTable.Add((row0L, row0R));
            _customFilterTable.Add((0x00, cutoff));
            _customFilterTable.Add((Gt2Constants.TableEndJump, 0x00));

            if (_lastTables is not null)
            {
                _lastTables.FtL.Clear();
                _lastTables.FtR.Clear();
                _lastTables.FtJumpTargets.Clear();
                foreach (var (fl, fr) in _customFilterTable)
                {
                    _lastTables.FtL.Add(fl);
                    _lastTables.FtR.Add(fr);
                }
            }
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
            added = true;
        }
        if (added)
            InstrumentsCustomized?.Invoke();
        return ptr;
    }

    public static InstrumentDef? BuildInstrumentFromSf2Progs(
        string? sf2Path,
        int[] gmProgs,
        string name,
        bool is6581,
        int multispeed = 1,
        double brightness = 0.0)
    {
        int[] progs = gmProgs.Length > 0 ? gmProgs : [73];
        const uint sr = 44100;
        byte is6581Byte = is6581 ? (byte)1 : (byte)0;
        string? cleanSf2 = string.IsNullOrWhiteSpace(sf2Path) ? null : sf2Path;

        // 1. Multi-pitch & multi-gate reference probes rendered in unison from SF2
        (int Pitch, float GateSec, float TotalSec)[] probeSpecs =
        [
            (48, 0.45f, 0.65f),
            (60, 0.20f, 0.38f),
            (60, 0.60f, 0.80f),
            (72, 0.40f, 0.60f),
        ];

        var refWavs = new List<float[]>(probeSpecs.Length);
        var samples = new NativeNoteSample[probeSpecs.Length];
        fixed (int* pProgs = progs)
        {
            for (int i = 0; i < probeSpecs.Length; i++)
            {
                var (p, gSec, tSec) = probeSpecs[i];
                nuint needed = NativeDsp.chipforge_render_sf2_probe(
                    cleanSf2, pProgs, (nuint)progs.Length, p, gSec, tSec, sr, 0, null, 0);
                if (needed == 0)
                    throw new InvalidOperationException($"SF2 probe returned 0 samples for pitch {p}.");
                float[] wav = new float[(int)needed];
                fixed (float* pWav = wav)
                {
                    NativeDsp.chipforge_render_sf2_probe(
                        cleanSf2, pProgs, (nuint)progs.Length, p, gSec, tSec, sr, 0, pWav, (nuint)wav.Length);
                }
                refWavs.Add(wav);
                samples[i] = new NativeNoteSample { MidiPitch = p, GateSec = gSec, VelocityDyn = 0.95f };
            }
        }

        // 2. Seed genome (with pulse & vibrato enabled so SA can explore full timbre space)
        bool isNoiseSfx = progs.Any(p => p is 121 or 122 or 125 or 126 or 127);
        var seed = new NativeSidGenome
        {
            Ad = isNoiseSfx ? (byte)0x58 : (byte)0x19,
            Sr = isNoiseSfx ? (byte)0xC4 : (byte)0xA6,
            GateTimer = 0x02,
            FirstWave = 0x09,
            HasVib = isNoiseSfx ? (byte)0 : (byte)1,
            VibDelay = 0x12,
            VibCmp = 0x04,
            VibShift = 0x20,
            PtInit = isNoiseSfx ? (ushort)0 : (ushort)0x400,
            PtAttTicks = 8,
            PtAttDelta = 16,
            PtLfoTicks = 24,
            PtLfoSpeed = 12,
            WtLen = isNoiseSfx ? (byte)1 : (byte)2,
            WtLoop = isNoiseSfx ? (sbyte)0 : (sbyte)1,
            DurRows = 12,
            MaxGateSec = 2.0f
        };
        if (isNoiseSfx)
        {
            seed.WtWave[0] = 0x81; seed.WtNote[0] = 0xD0;
        }
        else
        {
            seed.WtWave[0] = 0x41; seed.WtNote[0] = 0x00;
            seed.WtWave[1] = 0x21; seed.WtNote[1] = 0x00;
        }

        // 3. Build Filter Grid (Bypass + LP/BP/HP cutoffs & resonances + filter envelopes)
        var gridArr = RustAutotuneHook.BuildFilterGrid(
            cutoffs: [0x20, 0x38, 0x50, 0x68, 0x80, 0xA0, 0xC0],
            resonances: [1, 4, 8]);

        NativeSidGenome best = seed;
        NativeFilterSpec bestFilt = default;
        float initLoss = 0f;
        float bestLoss = 0f;

        using (var waveBatch = new NativeDsp.PinnedWaveBatch(refWavs))
        {
            fixed (float** ppWav = waveBatch.Ptrs)
            fixed (nuint* pLens = waveBatch.Lens)
            fixed (NativeNoteSample* pSamples = samples)
            {
                // Stage A: Initial filter grid evaluation
                var seedGenomes = Enumerable.Repeat(seed, refWavs.Count).ToArray();
                float[] gridLosses = new float[gridArr.Length];
                fixed (NativeSidGenome* pSeedG = seedGenomes)
                fixed (NativeFilterSpec* pGrid = gridArr)
                fixed (float* pLosses = gridLosses)
                {
                    NativeDsp.chipforge_eval_filter_grid(
                        ppWav, pLens, pSamples, (nuint)samples.Length,
                        pSeedG, (nuint)seedGenomes.Length,
                        pGrid, (nuint)gridArr.Length,
                        sr, is6581Byte, multispeed, 1, (float)brightness, pLosses);
                }
                int bestGridIdx = 0;
                for (int gi = 1; gi < gridLosses.Length; gi++)
                {
                    if (gridLosses[gi] >= 0f && (gridLosses[bestGridIdx] < 0f || gridLosses[gi] < gridLosses[bestGridIdx]))
                        bestGridIdx = gi;
                }
                bestFilt = gridArr[bestGridIdx];

                // Stage B: Full Simulated Annealing regression (240 iterations across all 4 samples)
                NativeDsp.chipforge_optimize_instrument(
                    ppWav, pLens, pSamples, (nuint)samples.Length,
                    in seed, in bestFilt,
                    240, 1364, 1, sr,
                    is6581Byte, multispeed, (float)brightness,
                    out best, out initLoss, out bestLoss);

                // Stage C: Fine filter polish on optimized genome
                var bestGenomes = Enumerable.Repeat(best, refWavs.Count).ToArray();
                fixed (NativeSidGenome* pBestG = bestGenomes)
                fixed (NativeFilterSpec* pGrid = gridArr)
                fixed (float* pLosses = gridLosses)
                {
                    NativeDsp.chipforge_eval_filter_grid(
                        ppWav, pLens, pSamples, (nuint)samples.Length,
                        pBestG, (nuint)bestGenomes.Length,
                        pGrid, (nuint)gridArr.Length,
                        sr, is6581Byte, multispeed, 1, (float)brightness, pLosses);
                }
                int fineIdx = 0;
                for (int gi = 1; gi < gridLosses.Length; gi++)
                {
                    if (gridLosses[gi] >= 0f && (gridLosses[fineIdx] < 0f || gridLosses[gi] < gridLosses[fineIdx]))
                        fineIdx = gi;
                }
                if (gridLosses[fineIdx] >= 0f && gridLosses[fineIdx] < bestLoss)
                {
                    bestFilt = gridArr[fineIdx];
                    bestLoss = gridLosses[fineIdx];
                }
            }
        }

        InstrumentDef ins;
        lock (_stateLock)
        {
            if (LastSidInstruments.Count >= Gt2Constants.MaxInstruments)
                return null;
            var usedIds = LastSidInstruments.Select(i => i.Id).ToHashSet();
            int nextId = AllocateInstrumentIdLocked(usedIds);
            if (nextId <= 0)
                return null;
            EnterManualModeLocked();
            ins = new InstrumentDef
            {
                Id = nextId,
                Name = name,
                Ad = best.Ad,
                Sr = best.Sr,
                GateTimer = best.GateTimer,
                FirstWave = best.FirstWave,
                VibDelay = best.VibDelay,
                WtPtr = 1,
                PtPtr = best.PtInit > 0 ? 1 : 0,
                FtPtr = bestFilt.FiltEnabled != 0 ? 1 : 0,
            };

            var wt = new List<(byte Wave, byte Note)>();
            int wtLen = Math.Clamp((int)best.WtLen, 1, 16);
            for (int i = 0; i < wtLen; i++)
                wt.Add((best.WtWave[i], best.WtNote[i]));
            byte loopTarget = best.WtLoop >= 0 && best.WtLoop < wtLen ? (byte)(best.WtLoop + 1) : (byte)0;
            wt.Add((0xFF, loopTarget));
            _customWavetables[ins.Id] = wt;
            _customWavetableExternalSteps.Remove(ins.Id);
            _customGenomes[ins.Id] = best;
            _customFilters[ins.Id] = bestFilt;

            string filtTxt = bestFilt.FiltEnabled != 0
                ? $"Filt ${(bestFilt.FiltMode):X2} Cut ${bestFilt.FiltCutoff:X2} Res {bestFilt.FiltRes}"
                : "Filt Bypass";
            _customRegressionInfo[ins.Id] = $"Loss {initLoss:F3} -> {bestLoss:F3} | {filtTxt} | Pt ${best.PtInit:X3}";

            var list = LastSidInstruments.ToList();
            list.Add(ins);
            LastSidInstruments = list;
            _manualAllowedIds.Add(ins.Id);
            _customizedInstruments[ins.Id] = ins.Clone();
            RecordBaselineLocked(ins, "sf2", _customRegressionInfo.GetValueOrDefault(ins.Id), overwrite: true);
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
        InstrumentsCustomized?.Invoke();
        return ins;
    }

    public static InstrumentVariantRule? GetVariantRule(int instId)
    {
        lock (_stateLock)
            return _variantRules.TryGetValue(instId, out var r) ? r : null;
    }

    public static unsafe bool TryGetPulseInfo(int instId, out ushort pulseInit, out byte pwmTicks, out byte pwmSpeed, out sbyte attDelta)
    {
        pulseInit = 0;
        pwmTicks = 0;
        pwmSpeed = 0;
        attDelta = 0;
        if (instId <= 0) return false;

        static bool IsOppositePair(byte a, byte b, out byte speed)
        {
            int sa = unchecked((sbyte)a);
            int sb = unchecked((sbyte)b);
            if (sa != 0 && sa == -sb && sa != -128)
            {
                speed = (byte)Math.Abs(sa);
                return true;
            }
            speed = 0;
            return false;
        }

        static bool ExtractFromPtRows(ReadOnlySpan<(byte L, byte R)> rows, int jumpOffset0Based,
            out ushort init, out byte ticks, out byte speed, out sbyte att)
        {
            init = 0;
            ticks = 0;
            speed = 0;
            att = 0;
            if (rows.Length == 0 || rows[0].L < 0x80 || rows[0].L == 0xFF)
                return false;

            init = (ushort)(((rows[0].L & 0x0F) << 8) | rows[0].R);
            if (rows.Length == 2 && jumpOffset0Based < 0 && rows[1].L is >= 1 and < 0x80 && rows[1].R != 0)
            {
                att = unchecked((sbyte)rows[1].R);
            }
            else if (rows.Length == 3 && jumpOffset0Based == 1
                     && rows[1].L is >= 1 and < 0x80 && rows[2].L == rows[1].L
                     && IsOppositePair(rows[1].R, rows[2].R, out byte sp3))
            {
                ticks = rows[1].L;
                speed = sp3;
            }
            else if (rows.Length == 4 && jumpOffset0Based == 2
                     && rows[1].L is >= 1 and < 0x80
                     && rows[2].L is >= 1 and < 0x80 && rows[3].L == rows[2].L
                     && IsOppositePair(rows[2].R, rows[3].R, out byte sp4))
            {
                att = unchecked((sbyte)rows[1].R);
                ticks = rows[2].L;
                speed = sp4;
            }
            else if (rows.Length >= 2)
            {
                // Generic raw PTBL: prefer a looped modulation step if present, else first step
                int start = jumpOffset0Based >= 1 && jumpOffset0Based < rows.Length ? jumpOffset0Based : 1;
                for (int i = start; i < rows.Length; i++)
                {
                    if (rows[i].L is >= 1 and < 0x80 && rows[i].R != 0)
                    {
                        if (i + 1 < rows.Length && rows[i + 1].L == rows[i].L
                            && IsOppositePair(rows[i].R, rows[i + 1].R, out byte spPair))
                        {
                            ticks = rows[i].L;
                            speed = spPair;
                        }
                        else
                        {
                            att = unchecked((sbyte)rows[i].R);
                        }
                        break;
                    }
                }
            }
            return init > 0 || speed > 0 || att != 0;
        }

        lock (_stateLock)
        {
            if (_customGenomes.TryGetValue(instId, out var g))
            {
                if (g.PtLen > 0)
                {
                    int len = Math.Clamp((int)g.PtLen, 1, 16);
                    Span<(byte L, byte R)> raw = stackalloc (byte, byte)[16];
                    for (int i = 0; i < len; i++)
                        raw[i] = (g.PtL[i], g.PtR[i]);
                    return ExtractFromPtRows(raw[..len], g.PtLoop, out pulseInit, out pwmTicks, out pwmSpeed, out attDelta);
                }
                pulseInit = g.PtInit;
                pwmTicks = g.PtLfoTicks;
                pwmSpeed = g.PtLfoSpeed;
                attDelta = g.PtAttDelta;
                return pulseInit > 0 || pwmSpeed > 0 || attDelta != 0;
            }
            if (_lastTables is { } tables)
            {
                var ins = LastSidInstruments.FirstOrDefault(i => i.Id == instId);
                if (ins is not null && ins.PtPtr >= 1 && ins.PtPtr <= tables.PtL.Count && ins.PtPtr <= tables.PtR.Count)
                {
                    Span<(byte L, byte R)> rows = stackalloc (byte, byte)[16];
                    int count = 0;
                    int jumpOffset = -1;
                    for (int idx0 = ins.PtPtr - 1; idx0 < tables.PtL.Count && idx0 < tables.PtR.Count; idx0++)
                    {
                        byte l = tables.PtL[idx0];
                        byte r = tables.PtR[idx0];
                        if (l == 0xFF)
                        {
                            int jumpTgt = tables.GetPtJumpTarget(idx0 + 1);
                            if (jumpTgt >= ins.PtPtr && jumpTgt < ins.PtPtr + count)
                                jumpOffset = jumpTgt - ins.PtPtr;
                            break;
                        }
                        if (count >= 16) break;
                        rows[count++] = (l, r);
                    }
                    return ExtractFromPtRows(rows[..count], jumpOffset, out pulseInit, out pwmTicks, out pwmSpeed, out attDelta);
                }
            }
        }
        return false;
    }

    public static bool TryGetSubInstrumentParent(int instId, out int parentInstId, out string kind)
    {
        if (instId > 0)
        {
            lock (_stateLock)
            {
                foreach (var ins in LastSidInstruments)
                {
                    if (ins.Id == instId)
                        continue;
                    if (ins.DualLayerInstId == instId
                        || (ins.ExtraLayers is { Count: > 0 } && ins.ExtraLayers.Any(ex => ex.InstId == instId)))
                    {
                        parentInstId = ins.Id;
                        kind = "layer";
                        return true;
                    }
                }
                if (_variantRules.TryGetValue(instId, out var vr) && vr.GroupId > 0 && vr.GroupId != instId)
                {
                    parentInstId = vr.GroupId;
                    kind = "variant";
                    return true;
                }
            }
        }
        parentInstId = 0;
        kind = "";
        return false;
    }

    public static void SetVariantRule(int instId, InstrumentVariantRule? rule)
    {
        lock (_stateLock)
        {
            if (rule is null)
                _variantRules.Remove(instId);
            else
                _variantRules[instId] = rule;
            var existing = LastSidInstruments.FirstOrDefault(i => i.Id == instId);
            if (existing is not null)
                existing.AutoVariantRule = rule;
            if (_customizedInstruments.TryGetValue(instId, out var cust))
                cust.AutoVariantRule = rule;
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
    }

    public static IReadOnlyDictionary<int, InstrumentVariantRule> GetAllVariantRules()
    {
        lock (_stateLock)
            return new Dictionary<int, InstrumentVariantRule>(_variantRules);
    }

    public static void RestoreVariantRules(IReadOnlyDictionary<int, InstrumentVariantRule>? rules)
    {
        lock (_stateLock)
        {
            _variantRules.Clear();
            if (rules is not null)
            {
                foreach (var (id, r) in rules)
                {
                    if (id > 0 && r is not null)
                        _variantRules[id] = r;
                }
            }
            foreach (var ins in LastSidInstruments)
                ins.AutoVariantRule = _variantRules.TryGetValue(ins.Id, out var vr) ? vr : null;
            foreach (var cust in _customizedInstruments.Values)
                cust.AutoVariantRule = _variantRules.TryGetValue(cust.Id, out var vr) ? vr : null;
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
    }

    public static int ResolveVariantInstrumentId(
        int primaryOrAnyInstId,
        int pitch,
        int velocity,
        float durationSec,
        bool isLegato)
    {
        lock (_stateLock)
        {
            var subLayerIds = new HashSet<int>();
            foreach (var ins in LastSidInstruments)
            {
                if (ins.DualLayerInstId > 0) subLayerIds.Add(ins.DualLayerInstId);
                if (ins.ExtraLayers is { Count: > 0 })
                {
                    foreach (var ex in ins.ExtraLayers)
                        if (ex.InstId > 0) subLayerIds.Add(ex.InstId);
                }
            }

            // If the caller explicitly targeted a sub-layer instrument, honor it directly.
            if (subLayerIds.Contains(primaryOrAnyInstId))
                return primaryOrAnyInstId;

            if (!_variantRules.TryGetValue(primaryOrAnyInstId, out var baseRule) || baseRule.GroupId <= 0)
                return primaryOrAnyInstId;

            int gid = baseRule.GroupId;
            int bestId = primaryOrAnyInstId;
            double bestScore = double.MaxValue;
            foreach (var (id, rule) in _variantRules)
            {
                if (rule.GroupId != gid) continue;
                if (subLayerIds.Contains(id)) continue;
                if (!rule.Matches(pitch, velocity, durationSec, isLegato)) continue;
                double sc = rule.SpecificityScore();
                if (sc < bestScore || (sc == bestScore && id == primaryOrAnyInstId))
                {
                    bestScore = sc;
                    bestId = id;
                }
            }
            return bestId;
        }
    }

    public static InstrumentDef? CloneAsVariant(int sourceInstId, InstrumentVariantRule? rule = null)
    {
        InstrumentDef clone;
        lock (_stateLock)
        {
            var list = LastSidInstruments.ToList();
            var src = list.FirstOrDefault(i => i.Id == sourceInstId);
            if (src is null) return null;
            if (list.Count >= Gt2Constants.MaxInstruments) return null;
            var usedIds = list.Select(i => i.Id).ToHashSet();
            int newId = AllocateInstrumentIdLocked(usedIds);
            if (newId <= 0) return null;
            EnterManualModeLocked();

            // Ensure source has a group rule pointing to itself if not already grouped
            if (!_variantRules.TryGetValue(src.Id, out var srcRule) || srcRule.GroupId <= 0)
            {
                srcRule = new InstrumentVariantRule { GroupId = src.Id, GroupName = src.Name };
                _variantRules[src.Id] = srcRule;
                src.AutoVariantRule = srcRule;
                if (_customizedInstruments.TryGetValue(src.Id, out var custSrc))
                    custSrc.AutoVariantRule = srcRule;
            }

            clone = new InstrumentDef
            {
                Id = newId,
                Name = src.Name,
                Ad = src.Ad,
                Sr = src.Sr,
                GateTimer = src.GateTimer,
                FirstWave = src.FirstWave,
                VibDelay = src.VibDelay,
                WtPtr = src.WtPtr,
                PtPtr = src.PtPtr,
                FtPtr = src.FtPtr,
                StPtr = src.StPtr,
            };

            if (_customWavetables.TryGetValue(src.Id, out var wt))
                _customWavetables[newId] = [.. wt];
            if (_customWavetableExternalSteps.TryGetValue(src.Id, out var ext))
                _customWavetableExternalSteps[newId] = [.. ext];
            else
                _customWavetableExternalSteps.Remove(newId);
            if (_customGenomes.TryGetValue(src.Id, out var g))
                _customGenomes[newId] = g;
            if (_customFilters.TryGetValue(src.Id, out var f))
                _customFilters[newId] = f;
            if (_customRegressionInfo.TryGetValue(src.Id, out var info))
                _customRegressionInfo[newId] = info;

            var cloneRule = (rule ?? new InstrumentVariantRule()) with
            {
                GroupId = srcRule.GroupId,
                GroupName = srcRule.GroupName,
            };
            _variantRules[newId] = cloneRule;
            clone.AutoVariantRule = cloneRule;

            list.Add(clone);
            LastSidInstruments = list;
            _manualAllowedIds.Add(clone.Id);
            _customizedInstruments[clone.Id] = clone.Clone();
            RecordBaselineLocked(clone, "variant", _customRegressionInfo.GetValueOrDefault(clone.Id), overwrite: true);
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
        InstrumentsCustomized?.Invoke();
        return clone;
    }

    private static int AllocateInstrumentIdLocked(HashSet<int> usedIds)
    {
        int next = usedIds.Count > 0 ? usedIds.Max() + 1 : 1;
        if (next <= Gt2Constants.MaxInstruments)
        {
            usedIds.Add(next);
            return next;
        }
        for (int candidate = 1; candidate <= Gt2Constants.MaxInstruments; candidate++)
        {
            if (usedIds.Add(candidate))
                return candidate;
        }
        return 0;
    }

    private static InstrumentDef CloneSingleInstrumentLocked(InstrumentDef src, int newId, string newName)
    {
        var snap = CaptureSnapshotLocked(src);
        var copy = snap.Def.Clone();
        copy.Id = newId;
        copy.Name = newName;
        copy.AutoVariantRule = null;

        if (snap.Wavetable.Count > 0)
            _customWavetables[newId] = snap.Wavetable.Select(s => (s.Wave, s.Note)).ToList();
        else if (_customWavetables.TryGetValue(src.Id, out var wt))
            _customWavetables[newId] = [.. wt];
        if (_customWavetableExternalSteps.TryGetValue(src.Id, out var ext))
            _customWavetableExternalSteps[newId] = [.. ext];
        else
            _customWavetableExternalSteps.Remove(newId);

        _customGenomes[newId] = _customGenomes.TryGetValue(src.Id, out var cg) ? cg : snap.Genome.ToNative();
        if (_customFilters.TryGetValue(src.Id, out var cf))
            _customFilters[newId] = cf;
        else if (HasNonZeroFilterData(snap.Filter))
            _customFilters[newId] = snap.Filter.ToNative();
        if (_customRegressionInfo.TryGetValue(src.Id, out var info))
            _customRegressionInfo[newId] = info;

        _variantRules.Remove(newId);
        return copy;
    }

    public static int DuplicateInstrument(int sourceInstId)
    {
        int newId;
        lock (_stateLock)
        {
            var list = LastSidInstruments.ToList();
            var src = list.FirstOrDefault(i => i.Id == sourceInstId);
            if (src is null)
                return 0;

            var byId = list.ToDictionary(i => i.Id);
            var subIds = new List<int>();
            var subSet = new HashSet<int> { src.Id };
            if (src.ExtraLayers is { Count: > 0 } extra)
            {
                foreach (var ex in extra)
                {
                    if (ex.InstId > 0 && byId.ContainsKey(ex.InstId) && subSet.Add(ex.InstId))
                        subIds.Add(ex.InstId);
                }
            }
            if (src.DualLayerInstId > 0 && byId.ContainsKey(src.DualLayerInstId) && subSet.Add(src.DualLayerInstId))
                subIds.Add(src.DualLayerInstId);

            if (list.Count + 1 + subIds.Count > Gt2Constants.MaxInstruments)
                return 0;

            var usedIds = list.Select(i => i.Id).ToHashSet();
            newId = AllocateInstrumentIdLocked(usedIds);
            if (newId <= 0)
                return 0;

            var subIdMap = new Dictionary<int, int>(subIds.Count);
            foreach (int oldSubId in subIds)
            {
                int newSubId = AllocateInstrumentIdLocked(usedIds);
                if (newSubId <= 0)
                    return 0;
                subIdMap[oldSubId] = newSubId;
            }

            EnterManualModeLocked();

            static string CopyName(InstrumentDef d) =>
                $"{(string.IsNullOrWhiteSpace(d.Name) ? $"Inst #{d.Id:D2}" : d.Name.Trim())} (Copy)";

            var copy = CloneSingleInstrumentLocked(src, newId, CopyName(src));
            if (src.DualLayerInstId > 0)
                copy.DualLayerInstId = subIdMap.GetValueOrDefault(src.DualLayerInstId, 0);
            if (src.ExtraLayers is { Count: > 0 } srcExtra)
            {
                var mappedExtra = srcExtra
                    .Select(ex => ex with { InstId = subIdMap.GetValueOrDefault(ex.InstId, 0) })
                    .Where(ex => ex.InstId > 0)
                    .ToList();
                copy.ExtraLayers = mappedExtra.Count > 0 ? mappedExtra : null;
            }

            list.Add(copy);
            _manualAllowedIds.Add(newId);
            _customizedInstruments[newId] = copy.Clone();
            RecordBaselineLocked(copy, "manual", _customRegressionInfo.GetValueOrDefault(newId), overwrite: true);

            foreach (int oldSubId in subIds)
            {
                var subSrc = byId[oldSubId];
                int newSubId = subIdMap[oldSubId];
                var subCopy = CloneSingleInstrumentLocked(subSrc, newSubId, CopyName(subSrc));
                subCopy.DualLayerInstId = 0;
                subCopy.ExtraLayers = null;
                list.Add(subCopy);
                _manualAllowedIds.Add(newSubId);
                _customizedInstruments[newSubId] = subCopy.Clone();
                RecordBaselineLocked(subCopy, "manual", _customRegressionInfo.GetValueOrDefault(newSubId), overwrite: true);
            }

            LastSidInstruments = list;
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
        InstrumentsCustomized?.Invoke();
        return newId;
    }

    public static InstrumentDef? ImportOrReplaceFromSidFontTier(
        SidFont.SidFontTier tier,
        string name,
        int? replaceInstrumentId = null,
        InstrumentVariantRule? variantRule = null,
        int? attachToGroupId = null)
    {
        ArgumentNullException.ThrowIfNull(tier);
        if (tier.Layers.Count == 0)
            return null;

        static InstrumentDef BuildCustomFromLayer(SidFont.SidFontLayer layer, int id, string instName, string regInfo)
        {
            var g = layer.ResolveGenome();
            var f = layer.ResolveFilter();
            var def = new InstrumentDef
            {
                Id = id,
                Name = instName,
                Ad = g.Ad,
                Sr = g.Sr,
                GateTimer = g.GateTimer,
                FirstWave = g.FirstWave,
                VibDelay = g.VibDelay,
                WtPtr = 1,
                PtPtr = (GenomeTables.GenomeUsesPulse(in g) || g.PtLen > 0) ? 1 : 0,
                FtPtr = f.FiltEnabled != 0 ? 1 : 0,
                StPtr = (g.HasVib != 0 && g.VibShift > 0) ? 1 : 0,
                IsPerNoteFilter = f.FiltEnabled != 0,
            };

            var wt = new List<(byte Wave, byte Note)>();
            int wtLen = Math.Clamp((int)g.WtLen, 1, 16);
            unsafe
            {
                for (int i = 0; i < wtLen; i++)
                    wt.Add((g.WtWave[i], g.WtNote[i]));
            }
            byte loopTarget = g.WtLoop >= 0 && g.WtLoop < wtLen ? (byte)(g.WtLoop + 1) : (byte)0;
            wt.Add((0xFF, loopTarget));

            _customWavetables[def.Id] = wt;
            _customWavetableExternalSteps.Remove(def.Id);
            _customGenomes[def.Id] = g;
            _customFilters[def.Id] = f;
            _customRegressionInfo[def.Id] = regInfo;
            return def;
        }

        InstrumentDef ins;
        lock (_stateLock)
        {
            var list = LastSidInstruments.ToList();
            int existingIdx = replaceInstrumentId is { } rid
                ? list.FindIndex(i => i.Id == rid)
                : -1;
            if (existingIdx < 0 && list.Count >= Gt2Constants.MaxInstruments)
                return null;
            int id;
            if (existingIdx >= 0)
            {
                id = list[existingIdx].Id;
            }
            else
            {
                var usedIds = list.Select(i => i.Id).ToHashSet();
                id = AllocateInstrumentIdLocked(usedIds);
                if (id <= 0)
                    return null;
            }
            EnterManualModeLocked();

            string cleanName = string.IsNullOrWhiteSpace(name) ? $"SidFont #{id:D2}" : name.Trim();
            string regInfo = $"SidFont · {tier.Kind} · Loss {tier.Loss:F3}";
            ins = BuildCustomFromLayer(tier.Layers[0], id, cleanName, regInfo);

            var oldSubLayerIds = new HashSet<int>();
            if (existingIdx >= 0)
            {
                var oldIns = list[existingIdx];
                if (oldIns.DualLayerInstId > 0) oldSubLayerIds.Add(oldIns.DualLayerInstId);
                if (oldIns.ExtraLayers is { Count: > 0 })
                {
                    foreach (var ex in oldIns.ExtraLayers)
                        if (ex.InstId > 0) oldSubLayerIds.Add(ex.InstId);
                }
                list[existingIdx] = ins;
            }
            else
            {
                list.Add(ins);
            }

            // Remove orphaned SL* sub-layers from the replaced slot if no other instrument references them.
            if (oldSubLayerIds.Count > 0)
            {
                foreach (var other in list)
                {
                    if (other.Id == ins.Id) continue;
                    if (other.DualLayerInstId > 0) oldSubLayerIds.Remove(other.DualLayerInstId);
                    if (other.ExtraLayers is { Count: > 0 })
                    {
                        foreach (var ex in other.ExtraLayers)
                            oldSubLayerIds.Remove(ex.InstId);
                    }
                }
                if (oldSubLayerIds.Count > 0)
                {
                    list.RemoveAll(i => oldSubLayerIds.Contains(i.Id));
                    foreach (int oldSubId in oldSubLayerIds)
                        RemoveInstrumentStateLocked(oldSubId);
                }
            }

            if (tier.Layers.Count > 1)
            {
                bool isCrossSid = string.Equals(tier.Kind, SidFontTierKinds.CrossSid2v, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(tier.Kind, SidFontTierKinds.CrossSid3v, StringComparison.OrdinalIgnoreCase)
                    || tier.Chips.Count > 1;
                var extraSpecs = new List<ExtraVoiceLayerSpec>(tier.Layers.Count - 1);
                int nextSubId = list.Count > 0 ? list.Max(i => i.Id) + 1 : id + 1;

                for (int li = 1; li < tier.Layers.Count; li++)
                {
                    var subLayer = tier.Layers[li];
                    int subId = nextSubId++;
                    var subDef = BuildCustomFromLayer(subLayer, subId, $"SL{li} {cleanName}", regInfo);
                    list.Add(subDef);
                    _manualAllowedIds.Add(subDef.Id);
                    _customizedInstruments[subDef.Id] = subDef.Clone();
                    RecordBaselineLocked(subDef, "sidfont", regInfo, overwrite: true);
                    extraSpecs.Add(new ExtraVoiceLayerSpec(
                        InstId: subId,
                        CrossChip: isCrossSid,
                        TargetChipOffset: li,
                        DetuneCents: subLayer.DetuneCents,
                        LayerVol: subLayer.LayerVol));
                }

                if (extraSpecs.Count > 0)
                {
                    ins.ExtraLayers = extraSpecs;
                    ins.DualLayerInstId = extraSpecs[0].InstId;
                }
            }

            if (attachToGroupId is { } gid && gid > 0)
            {
                var grpPrimary = list.FirstOrDefault(i => i.Id == gid);
                string grpName = grpPrimary?.Name ?? ins.Name;
                if (!_variantRules.TryGetValue(gid, out var pRule) || pRule.GroupId <= 0)
                {
                    pRule = new InstrumentVariantRule { GroupId = gid, GroupName = grpName };
                    _variantRules[gid] = pRule;
                    if (grpPrimary is not null)
                        grpPrimary.AutoVariantRule = pRule;
                    if (_customizedInstruments.TryGetValue(gid, out var custGrp))
                        custGrp.AutoVariantRule = pRule;
                }
                var insRule = (variantRule ?? new InstrumentVariantRule()) with
                {
                    GroupId = gid,
                    GroupName = grpName,
                };
                _variantRules[ins.Id] = insRule;
                ins.AutoVariantRule = insRule;
            }
            else if (variantRule is not null)
            {
                var insRule = variantRule with
                {
                    GroupId = variantRule.GroupId > 0 ? variantRule.GroupId : ins.Id,
                    GroupName = string.IsNullOrWhiteSpace(variantRule.GroupName) ? ins.Name : variantRule.GroupName,
                };
                _variantRules[ins.Id] = insRule;
                ins.AutoVariantRule = insRule;
            }

            LastSidInstruments = list;
            _manualAllowedIds.Add(ins.Id);
            _customizedInstruments[ins.Id] = ins.Clone();
            RecordBaselineLocked(ins, "sidfont", regInfo, overwrite: true);
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
        InstrumentsCustomized?.Invoke();
        return ins;
    }

    private static void RemoveInstrumentStateLocked(int id)
    {
        _manualAllowedIds.Remove(id);
        _customizedInstruments.Remove(id);
        _instrumentBaselines.Remove(id);
        _instrumentProvenance.Remove(id);
        _customWavetables.Remove(id);
        _customWavetableExternalSteps.Remove(id);
        _customGenomes.Remove(id);
        _customFilters.Remove(id);
        _customRegressionInfo.Remove(id);
        _variantRules.Remove(id);
        _mixOptimizedInstIds.Remove(id);
        _mixCreatedInstIds.Remove(id);
    }

    private static NativeFilterSpec ResolveInstrumentFilterLocked(InstrumentDef ins, SongTables tables)
    {
        if (_customFilters.TryGetValue(ins.Id, out var cf))
            return cf;
        if (ins.FtPtr > 0 && ins.FtPtr <= tables.FtL.Count)
        {
            var (_, rf, _, _) = GenomeTables.ReadGenomeDetailed(ins, tables);
            if (rf.FiltEnabled != 0)
                return rf;
        }
        return default;
    }

    private static ProjectInstrumentSnapshot CaptureSnapshotLocked(InstrumentDef ins)
    {
        var tables = _lastTables ?? new SongTables();
        HashSet<int>? capturedExtSteps = _customWavetableExternalSteps.TryGetValue(ins.Id, out var storedExt) && storedExt.Count > 0
            ? [.. storedExt]
            : null;
        List<SidFont.SidFontWtRow> wtRows;
        if (_customWavetables.TryGetValue(ins.Id, out var cwt))
        {
            wtRows = cwt.Select(s => new SidFont.SidFontWtRow(s.Wave, s.Note)).ToList();
        }
        else
        {
            var extFromWt = new HashSet<int>();
            wtRows = ReadWavetableStepsFromTables(tables, ins.WtPtr, ins.PtPtr, ins.FtPtr, extFromWt)
                .Select(s => new SidFont.SidFontWtRow(s.Wave, s.Note))
                .ToList();
            if (extFromWt.Count > 0)
                capturedExtSteps ??= extFromWt;
        }

        NativeSidGenome g;
        if (_customGenomes.ContainsKey(ins.Id))
        {
            g = BuildGenomeFromInstrumentLocked(
                ins, tables, 12, _customGenomes, _customWavetables, _customWavetableExternalSteps, sanitizeExternalJumps: true);
        }
        else
        {
            var (rg, _, _, _) = GenomeTables.ReadGenomeDetailed(ins, tables);
            if (rg.MaxGateSec <= 0.0f) rg.MaxGateSec = 4.0f;
            if (_customWavetables.TryGetValue(ins.Id, out var customWt))
                ApplyCustomWavetableToGenome(ref rg, customWt, _customWavetableExternalSteps.GetValueOrDefault(ins.Id), sanitizeExternalJumps: true);
            else if (ins.WtPtr > 0)
            {
                var extFromTables = new HashSet<int>();
                var wtFromTables = ReadWavetableStepsFromTables(tables, ins.WtPtr, ins.PtPtr, ins.FtPtr, extFromTables);
                if (wtFromTables.Count > 0)
                {
                    ApplyCustomWavetableToGenome(ref rg, wtFromTables, extFromTables, sanitizeExternalJumps: true);
                    if (extFromTables.Count > 0)
                        capturedExtSteps ??= extFromTables;
                }
            }
            g = rg;
        }
        NativeFilterSpec f = ResolveInstrumentFilterLocked(ins, tables);

        return new ProjectInstrumentSnapshot
        {
            Def = ins.Clone(),
            Wavetable = wtRows,
            Genome = SidFont.SidFontGenomeData.FromNative(in g),
            Filter = SidFont.SidFontFilterData.FromNative(in f),
            ExternalWtSteps = capturedExtSteps is { Count: > 0 } ? [.. capturedExtSteps.OrderBy(x => x)] : null,
        };
    }

    public static ProjectInstrumentSnapshot ExportInstrumentPatch(InstrumentDef ins)
    {
        ArgumentNullException.ThrowIfNull(ins);
        lock (_stateLock)
            return CaptureSnapshotLocked(ins);
    }

    public static InstrumentDef? ImportInstrumentPatch(
        string name,
        byte ad,
        byte sr,
        byte gateTimer,
        byte firstWave,
        byte vibDelay,
        IReadOnlyList<SidFont.SidFontWtRow>? wtSteps,
        SidFont.SidFontGenomeData? genome,
        SidFont.SidFontFilterData? filter)
    {
        NativeSidGenome g = genome is not null
            ? genome.ToNative()
            : new NativeSidGenome
            {
                Ad = ad,
                Sr = sr,
                GateTimer = gateTimer,
                FirstWave = firstWave,
                VibDelay = vibDelay,
                HasVib = vibDelay > 0 ? (byte)1 : (byte)0,
                VibCmp = 4,
                VibShift = 5,
                PtInit = 0x0800,
                MaxGateSec = 4.0f,
            };

        g.Ad = ad;
        g.Sr = sr;
        g.GateTimer = gateTimer;
        g.FirstWave = firstWave;
        if (g.HasVib != 0)
            g.VibDelay = vibDelay;

        NativeFilterSpec f = filter is not null ? filter.ToNative() : default;
        var wt = new List<(byte Wave, byte Note)>();
        if (wtSteps is { Count: > 0 })
        {
            foreach (var row in wtSteps)
                wt.Add((row.Wave, row.Note));
        }
        else if (g.WtLen > 0)
        {
            int wtLen = Math.Clamp((int)g.WtLen, 1, 16);
            for (int i = 0; i < wtLen; i++)
                wt.Add((g.WtWave[i], g.WtNote[i]));
            byte loopTarget = g.WtLoop >= 0 && g.WtLoop < wtLen ? (byte)(g.WtLoop + 1) : (byte)0;
            wt.Add((Gt2Constants.TableEndJump, loopTarget));
        }

        InstrumentDef? ins;
        lock (_stateLock)
        {
            ins = AddCustomInstrumentFromNativeLocked(name, in g, in f, wt, vibDelay, "bank", null);
        }
        if (ins is not null)
            InstrumentsCustomized?.Invoke();
        return ins;
    }

    public static void ExportInstrumentToIns(string path, int instId, string sidModel = "8580", int multispeed = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        SidFont.SidFontLayer layer;
        string instName;
        lock (_stateLock)
        {
            var ins = LastSidInstruments.FirstOrDefault(i => i.Id == instId)
                ?? (_customizedInstruments.TryGetValue(instId, out var cust) ? cust : null);
            if (ins is null)
                throw new KeyNotFoundException($"Instrument #{instId} not found in active song.");

            var snap = CaptureSnapshotLocked(ins);
            var g = snap.Genome.ToNative();
            var f = snap.Filter.ToNative();
            string chip = (!string.IsNullOrWhiteSpace(sidModel) && sidModel.Contains("6581", StringComparison.OrdinalIgnoreCase))
                ? "6581"
                : "8580";
            layer = SidFont.SidFontLayer.FromNative(in g, in f, chip);
            instName = ins.Name;
        }
        SidFont.SidFontInsCodec.ExportToInsFile(path, layer, instName, Math.Max(1, multispeed));
    }

    public static InstrumentDef? ImportInstrumentFromIns(string path, string sidModel = "8580", int multispeed = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string chip = (!string.IsNullOrWhiteSpace(sidModel) && sidModel.Contains("6581", StringComparison.OrdinalIgnoreCase))
            ? "6581"
            : "8580";
        int safeMs = Math.Max(1, multispeed);
        var entry = SidFont.SidFontInsCodec.ImportFromInsFile(path, chip: chip, multispeed: safeMs);
        var layer = entry.Cells[0].Tiers[0].Layers[0];
        var g = layer.ResolveGenome();
        var f = layer.ResolveFilter();

        var wt = new List<(byte Wave, byte Note)>();
        int wtLen = Math.Clamp((int)g.WtLen, 0, 16);
        for (int i = 0; i < wtLen; i++)
            wt.Add((g.WtWave[i], g.WtNote[i]));
        if (wt.Count > 0)
        {
            byte loopTarget = g.WtLoop >= 0 && g.WtLoop < wtLen ? (byte)(g.WtLoop + 1) : (byte)0;
            wt.Add((Gt2Constants.TableEndJump, loopTarget));
        }

        string info = $"GT2 .ins · {Path.GetFileName(path)}";
        InstrumentDef? ins;
        lock (_stateLock)
        {
            ins = AddCustomInstrumentFromNativeLocked(entry.Name, in g, in f, wt, g.VibDelay, "ins", info);
        }
        if (ins is not null)
            InstrumentsCustomized?.Invoke();
        return ins;
    }

    private static InstrumentDef? AddCustomInstrumentFromNativeLocked(
        string name,
        in NativeSidGenome genome,
        in NativeFilterSpec filter,
        IReadOnlyList<(byte Wave, byte Note)> wtSteps,
        byte vibDelay,
        string sourceKind,
        string? regressionInfo)
    {
        if (LastSidInstruments.Count >= Gt2Constants.MaxInstruments)
            return null;
        var usedIds = LastSidInstruments.Select(i => i.Id).ToHashSet();
        int nextId = AllocateInstrumentIdLocked(usedIds);
        if (nextId <= 0)
            return null;

        EnterManualModeLocked();
        string cleanName = string.IsNullOrWhiteSpace(name) ? $"Custom #{nextId:D2}" : name.Trim();

        var g = genome;
        if (g.MaxGateSec <= 0.0f) g.MaxGateSec = 4.0f;

        List<(byte Wave, byte Note)> wt;
        if (wtSteps.Count > 0)
        {
            wt = [.. wtSteps];
            if (!wt.Any(s => s.Wave == Gt2Constants.TableEndJump))
            {
                byte loop = g.WtLoop >= 0 && g.WtLoop < wt.Count ? (byte)(g.WtLoop + 1) : (byte)0;
                wt.Add((Gt2Constants.TableEndJump, loop));
            }
            ApplyCustomWavetableToGenome(ref g, wt);
        }
        else
        {
            wt = [];
            g.WtLen = 0;
            g.WtLoop = -1;
        }

        bool usesPulse = GenomeTables.GenomeUsesPulse(in g) || g.PtLen > 0 || g.PtAttDelta != 0 || g.PtLfoSpeed > 0;
        bool hasVib = g.HasVib != 0 && g.VibShift > 0;
        bool hasFilter = filter.FiltEnabled != 0;

        var ins = new InstrumentDef
        {
            Id = nextId,
            Name = cleanName,
            Ad = g.Ad,
            Sr = g.Sr,
            GateTimer = g.GateTimer,
            FirstWave = g.FirstWave,
            VibDelay = vibDelay,
            WtPtr = wt.Count > 0 ? 1 : 0,
            PtPtr = usesPulse ? 1 : 0,
            FtPtr = hasFilter ? 1 : 0,
            StPtr = hasVib ? 1 : 0,
            IsPerNoteFilter = hasFilter,
        };

        var list = LastSidInstruments.ToList();
        list.Add(ins);
        LastSidInstruments = list;
        _manualAllowedIds.Add(ins.Id);
        _customizedInstruments[ins.Id] = ins.Clone();
        if (wt.Count > 0)
            _customWavetables[ins.Id] = wt;
        else
            _customWavetables.Remove(ins.Id);
        _customWavetableExternalSteps.Remove(ins.Id);
        _customGenomes[ins.Id] = g;
        if (hasFilter)
            _customFilters[ins.Id] = filter;
        else
            _customFilters.Remove(ins.Id);
        if (!string.IsNullOrWhiteSpace(regressionInfo))
            _customRegressionInfo[ins.Id] = regressionInfo;
        RecordBaselineLocked(ins, sourceKind, regressionInfo, overwrite: true);
        _lastPreparedAlloc = null;
        _lastPreparedStructKey = null;
        _stateEpoch++;
        return ins;
    }

    private static void RecordBaselineLocked(InstrumentDef ins, string sourceKind, string? info = null, bool overwrite = false)
    {
        if (!overwrite && _instrumentBaselines.ContainsKey(ins.Id))
            return;
        _instrumentBaselines[ins.Id] = CaptureSnapshotLocked(ins);
        _instrumentProvenance[ins.Id] = new ProjectInstrumentProvenance
        {
            SourceKind = sourceKind,
            Info = info ?? (_customRegressionInfo.TryGetValue(ins.Id, out var ri) ? ri : null),
            ImportedUtc = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    public static bool IsInstrumentModifiedFromBaseline(int instId)
    {
        lock (_stateLock)
        {
            if (!_instrumentBaselines.TryGetValue(instId, out var baseline))
                return false;
            var ins = LastSidInstruments.FirstOrDefault(i => i.Id == instId);
            if (ins is null)
                return false;
            return !CaptureSnapshotLocked(ins).ValueEquals(baseline);
        }
    }

    public static bool ResetInstrumentToBaseline(int instId)
    {
        lock (_stateLock)
        {
            if (!_instrumentBaselines.TryGetValue(instId, out var baseline))
                return false;
            int idx = LastSidInstruments.FindIndex(i => i.Id == instId);
            if (idx < 0)
                return false;

            var restored = baseline.Def.Clone();
            var list = LastSidInstruments.ToList();
            list[idx] = restored;
            LastSidInstruments = list;

            EnterManualModeLocked();
            _manualAllowedIds.Add(restored.Id);
            _customizedInstruments[restored.Id] = restored.Clone();
            if (baseline.Wavetable.Count > 0)
            {
                _customWavetables[restored.Id] = baseline.Wavetable.Select(r => (r.Wave, r.Note)).ToList();
                if (ExtractExternalWavetableSteps(baseline) is { Count: > 0 } extBase)
                    _customWavetableExternalSteps[restored.Id] = extBase;
                else
                    _customWavetableExternalSteps.Remove(restored.Id);
            }
            else
            {
                _customWavetables.Remove(restored.Id);
                _customWavetableExternalSteps.Remove(restored.Id);
            }
            _customGenomes[restored.Id] = baseline.Genome.ToNative();
            if (baseline.Filter.Enabled != 0)
                _customFilters[restored.Id] = baseline.Filter.ToNative();
            else
                _customFilters.Remove(restored.Id);
            if (restored.AutoVariantRule is { } avr)
                _variantRules[restored.Id] = avr;
            else
                _variantRules.Remove(restored.Id);
            if (_instrumentProvenance.TryGetValue(restored.Id, out var prov) && !string.IsNullOrWhiteSpace(prov.Info))
                _customRegressionInfo[restored.Id] = prov.Info;

            _mixOptimizedInstIds.Remove(restored.Id);
            _mixCreatedInstIds.Remove(restored.Id);
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
        InstrumentsCustomized?.Invoke();
        return true;
    }

    public static ProjectInstrumentsData ExportProjectInstruments()
    {
        lock (_stateLock)
        {
            var entries = new List<ProjectInstrumentEntry>(LastSidInstruments.Count);
            foreach (var ins in LastSidInstruments)
            {
                var curSnap = CaptureSnapshotLocked(ins);
                var baseSnap = _instrumentBaselines.TryGetValue(ins.Id, out var b)
                    ? b.DeepClone()
                    : curSnap.DeepClone();
                _instrumentProvenance.TryGetValue(ins.Id, out var prov);
                bool modified = !curSnap.ValueEquals(baseSnap);
                entries.Add(new ProjectInstrumentEntry
                {
                    Id = ins.Id,
                    Provenance = prov ?? new ProjectInstrumentProvenance
                    {
                        SourceKind = _manualInstrumentMode ? "manual" : "auto",
                        Info = _customRegressionInfo.GetValueOrDefault(ins.Id),
                    },
                    Baseline = baseSnap,
                    Current = modified ? curSnap : null,
                });
            }

            return new ProjectInstrumentsData
            {
                ManualInstrumentMode = _manualInstrumentMode,
                SuppressAutoAllocation = _suppressAutoAllocation,
                ManualAllowedIds = [.. _manualAllowedIds.OrderBy(x => x)],
                VariantRules = new Dictionary<int, InstrumentVariantRule>(_variantRules),
                Entries = entries,
                SpeedTable = _hasCustomSpeedTable
                    ? _customSpeedTable.Select(r => new SidFont.SidFontWtRow(r.L, r.R)).ToList()
                    : null,
                FilterTable = _hasCustomFilterTable
                    ? _customFilterTable.Select(r => new SidFont.SidFontWtRow(r.L, r.R)).ToList()
                    : null,
            };
        }
    }

    private static bool HasNonZeroFilterData(SidFont.SidFontFilterData f) =>
        f.Enabled != 0
        || f.Mode != 0
        || f.Cutoff != 0
        || f.Res != 0
        || f.VoiceMask != 0
        || f.EnvStart != 0
        || f.EnvTicks != 0
        || f.EnvStep != 0
        || f.EnvDelta != 0
        || f.LfoTicks != 0
        || f.LfoSpeed != 0
        || f.Stage2Delay != 0
        || f.Stage2Mode != 0
        || f.Stage2Cutoff != 0
        || f.Stage2ResMask != 0
        || f.FtLoop.HasValue
        || f.FtRows is { Count: > 0 };

    public static void RestoreProjectInstruments(ProjectInstrumentsData? data)
    {
        if (data is null)
            return;

        lock (_stateLock)
        {
            _customizedInstruments.Clear();
            _instrumentBaselines.Clear();
            _instrumentProvenance.Clear();
            _customWavetables.Clear();
            _customWavetableExternalSteps.Clear();
            _customGenomes.Clear();
            _customFilters.Clear();
            _customSpeedTable.Clear();
            _hasCustomSpeedTable = false;
            _customFilterTable.Clear();
            _hasCustomFilterTable = false;
            _customRegressionInfo.Clear();
            _variantRules.Clear();
            _manualAllowedIds.Clear();

            if (data.SpeedTable is { Count: > 0 } st)
            {
                _hasCustomSpeedTable = true;
                foreach (var row in st.Take(Gt2Constants.MaxTableRows))
                    _customSpeedTable.Add((row.Wave, row.Note));
            }
            if (data.FilterTable is { Count: > 0 } ft)
            {
                _hasCustomFilterTable = true;
                foreach (var row in ft.Take(Gt2Constants.MaxTableRows))
                    _customFilterTable.Add((row.Wave, row.Note));
            }

            _manualInstrumentMode = data.ManualInstrumentMode || data.Entries.Count > 0;
            _suppressAutoAllocation = data.SuppressAutoAllocation;
            foreach (int id in data.ManualAllowedIds)
                _manualAllowedIds.Add(id);

            foreach (var (id, rule) in data.VariantRules)
                _variantRules[id] = rule;

            var list = new List<InstrumentDef>(data.Entries.Count);
            foreach (var entry in data.Entries)
            {
                var baseline = entry.Baseline.DeepClone();
                var eff = entry.Effective.DeepClone();
                var def = eff.Def.Clone();
                if (_variantRules.TryGetValue(def.Id, out var vr))
                    def.AutoVariantRule = vr;

                list.Add(def);
                _manualAllowedIds.Add(def.Id);
                _customizedInstruments[def.Id] = def.Clone();
                _instrumentBaselines[def.Id] = baseline;
                if (entry.Provenance is not null)
                    _instrumentProvenance[def.Id] = entry.Provenance;
                if (ExtractWavetableSteps(eff) is { Count: > 0 } wtSteps)
                {
                    _customWavetables[def.Id] = wtSteps;
                    if (ExtractExternalWavetableSteps(eff) is { Count: > 0 } extEff)
                        _customWavetableExternalSteps[def.Id] = extEff;
                }
                _customGenomes[def.Id] = eff.Genome.ToNative();
                if (HasNonZeroFilterData(eff.Filter))
                    _customFilters[def.Id] = eff.Filter.ToNative();
                if (!string.IsNullOrWhiteSpace(entry.Provenance?.Info))
                    _customRegressionInfo[def.Id] = entry.Provenance.Info;
            }

            if (LastTrackerSnapshot is { } prevSnap)
            {
                var updatedTables = CloneTables(_lastTables ?? prevSnap.Tables);
                ApplyCustomizedInstrumentsLocked(list, updatedTables, _lastIs6581);
                _lastTables = updatedTables;
                LastTrackerSnapshot = new PreviewTrackerSnapshot
                {
                    NumSids = prevSnap.NumSids,
                    ChipModels = prevSnap.ChipModels,
                    TotalRows = prevSnap.TotalRows,
                    SecPerRow = prevSnap.SecPerRow,
                    RowTimesSec = prevSnap.RowTimesSec,
                    BarRows = prevSnap.BarRows,
                    BeatRows = prevSnap.BeatRows,
                    StropheStrideRows = prevSnap.StropheStrideRows,
                    StropheCount = prevSnap.StropheCount,
                    TsNum = prevSnap.TsNum,
                    TsDen = prevSnap.TsDen,
                    ChannelRows = prevSnap.ChannelRows,
                    Patterns = prevSnap.Patterns,
                    ChannelOrders = prevSnap.ChannelOrders,
                    ChannelLoopOrderIndices = prevSnap.ChannelLoopOrderIndices,
                    BasePatternLen = prevSnap.BasePatternLen,
                    ReusePct = prevSnap.ReusePct,
                    Instruments = list.Select(i => i.Clone()).ToArray(),
                    Tables = updatedTables,
                };
            }
            else
            {
                LastPreviewTimeline = [];
                LastTimelineMeta = null;
                LastTrackerSnapshot = null;
                _lastTables = null;
            }
            LastSidInstruments = list;
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
        InstrumentsCustomized?.Invoke();
    }

    public static bool ExportWav(string path) =>
        !string.IsNullOrWhiteSpace(path) && NativeDsp.chipforge_audio_export_wav(path) != 0;

    /// <summary>
    /// Exports isolated WAV stems for each active SID voice (SID1_V1.wav .. SID3_V3.wav)
    /// plus a full Master.wav mix into <paramref name="outputDir"/>.
    /// </summary>
    public static List<string> ExportSidStems(ConversionOptions opts, string outputDir, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(opts);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDir);
        Directory.CreateDirectory(outputDir);

        int numSids = Math.Clamp(opts.NumSids, 1, 3);
        int totalVoices = numSids * 3;
        var exported = new List<string>();

        for (int v = 0; v < totalVoices; v++)
        {
            var (frames, _) = LoadSidPreview(opts, new HashSet<int> { v });
            if (frames == 0) continue;
            string stemName = $"SID{(v / 3) + 1}_V{(v % 3) + 1}.wav";
            string stemPath = Path.Combine(outputDir, stemName);
            if (ExportWav(stemPath))
            {
                exported.Add(stemPath);
                log?.Invoke($"  Stem exportiert: {stemName}");
            }
        }

        // Restore full master mix and export Master.wav
        var (masterFrames, _) = LoadSidPreview(opts, activeVoices: null);
        if (masterFrames > 0)
        {
            string masterPath = Path.Combine(outputDir, "Master.wav");
            if (ExportWav(masterPath))
            {
                exported.Add(masterPath);
                log?.Invoke("  Master exportiert: Master.wav");
            }
        }
        return exported;
    }

    public static void AuditionGmNote(int gmProg, int pitch = 60, string? sf2Path = null, bool isPerc = false)
    {
        var note = new NativeMidiPreviewNote
        {
            StartSec = 0.0f,
            DurSec = 0.45f,
            Channel = isPerc ? 9 : 0,
            Pitch = Math.Clamp(pitch, 24, 108),
            Vel = 105,
            Prog = Math.Clamp(gmProg, 0, 127),
        };
        LastSidPreviewChipCount = 0;
        LastPreviewTimeline = [new PreviewNoteEvent(0.0, 0.45, 0, note.Pitch, isPerc ? (byte)0x81 : (byte)0x21, note.Prog)];
        NativeDsp.chipforge_audio_load_midi_preview(
            string.IsNullOrWhiteSpace(sf2Path) ? null : sf2Path,
            &note, 1, null, 0, DefaultSampleRate);
        NativeDsp.chipforge_audio_play();
    }

    internal static NativeSidGenome BuildGenomeFromInstrument(
        InstrumentDef ins,
        SongTables tables,
        int durRows = 12,
        bool sanitizeExternalJumps = false)
    {
        lock (_stateLock)
            return BuildGenomeFromInstrumentLocked(
                ins, tables, durRows, _customGenomes, _customWavetables, _customWavetableExternalSteps, sanitizeExternalJumps);
    }

    private static NativeSidGenome BuildGenomeFromInstrumentLocked(
        InstrumentDef ins,
        SongTables tables,
        int durRows,
        IReadOnlyDictionary<int, NativeSidGenome> customGenomes,
        IReadOnlyDictionary<int, List<(byte Wave, byte Note)>> customWavetables,
        IReadOnlyDictionary<int, HashSet<int>>? customWavetableExternalSteps = null,
        bool sanitizeExternalJumps = false)
    {
        bool hasCustom = customGenomes.TryGetValue(ins.Id, out var baseG);
        var g = hasCustom
            ? baseG
            : new NativeSidGenome { MaxGateSec = 4.0f };

        g.Ad = ins.Ad;
        g.Sr = ins.Sr;
        g.GateTimer = ins.GateTimer;
        g.FirstWave = ins.FirstWave;
        g.VibDelay = ins.VibDelay;
        g.DurRows = durRows;
        if (g.MaxGateSec <= 0.0f) g.MaxGateSec = 4.0f;

        if (!hasCustom)
        {
            if (ins.PtPtr > 0 && ins.PtPtr <= tables.PtL.Count && ins.PtPtr <= tables.PtR.Count)
            {
                var (ptG, _, _, _) = GenomeTables.ReadGenomeDetailed(ins, tables);
                g.PtInit = ptG.PtInit;
                g.PtAttTicks = ptG.PtAttTicks;
                g.PtAttDelta = ptG.PtAttDelta;
                g.PtLfoTicks = ptG.PtLfoTicks;
                g.PtLfoSpeed = ptG.PtLfoSpeed;
                g.PtLen = ptG.PtLen;
                g.PtLoop = ptG.PtLoop;
                for (int i = 0; i < Math.Min(16, (int)ptG.PtLen); i++)
                {
                    g.PtL[i] = ptG.PtL[i];
                    g.PtR[i] = ptG.PtR[i];
                }
            }
            if (ins.StPtr > 0
                && ins.StPtr <= tables.StL.Count
                && ins.StPtr <= tables.StR.Count
                && (tables.StL[ins.StPtr - 1] & 0x80) != 0)
            {
                g.HasVib = 1;
                // Bit 7 in GT2 speedtable marks calculated vibrato; mask to 0x7E for even compare value!
                g.VibCmp = (byte)Math.Max(2, tables.StL[ins.StPtr - 1] & 0x7E);
                g.VibShift = (byte)Math.Clamp(tables.StR[ins.StPtr - 1] & 0x07, 2, 7);
            }
            else
            {
                g.HasVib = 0;
                g.VibDelay = 0;
            }
        }
        else if (g.HasVib == 0 || g.VibShift == 0)
        {
            g.HasVib = 0;
            g.VibDelay = 0;
        }

        if (customWavetables.TryGetValue(ins.Id, out var customWt))
        {
            ApplyCustomWavetableToGenome(
                ref g, customWt, customWavetableExternalSteps?.GetValueOrDefault(ins.Id), sanitizeExternalJumps);
            return g;
        }
        int wtCount = 0;
        if (ins.WtPtr > 0)
        {
            int idx = ins.WtPtr - 1;
            while (idx < tables.WtL.Count && wtCount < 16)
            {
                byte w = tables.WtL[idx];
                byte n = idx < tables.WtR.Count ? tables.WtR[idx] : (byte)0;
                if (w == Gt2Constants.TableEndJump)
                {
                    int jumpTgt = tables.GetWtJumpTarget(idx + 1);
                    g.WtLoop = (sbyte)(jumpTgt > 0 && jumpTgt >= ins.WtPtr ? Math.Min(wtCount - 1, jumpTgt - ins.WtPtr) : -1);
                    break;
                }
                if (w == 0xF8)
                {
                    int jumpTgt = tables.GetWtJumpTarget(idx + 1);
                    bool isExternalF8 = jumpTgt > 0 && jumpTgt < ins.WtPtr;
                    byte relF8 = jumpTgt <= 0
                        ? (byte)0
                        : (isExternalF8
                            ? (byte)Math.Clamp(jumpTgt, 1, 255)
                            : (byte)Math.Clamp(jumpTgt - ins.WtPtr + 1, 1, 255));
                    g.WtWave[wtCount] = w;
                    g.WtNote[wtCount] = sanitizeExternalJumps && isExternalF8 ? (byte)0 : relF8;
                    wtCount++;
                    idx++;
                    continue;
                }
                byte rel = RelativizeWtOperand(w, n, ins.WtPtr, ins.PtPtr, ins.FtPtr, out bool isExternal);
                g.WtWave[wtCount] = w;
                g.WtNote[wtCount] = sanitizeExternalJumps && isExternal ? (byte)0 : rel;
                wtCount++;
                idx++;
            }
        }
        g.WtLen = (byte)Math.Max(1, wtCount);
        if (wtCount == 0)
        {
            g.WtWave[0] = ins.FirstWave is >= 0x10 and <= 0xDF
                ? (byte)(ins.FirstWave | Gt2Constants.WaveGate)
                : (byte)0x21;
            g.WtNote[0] = 0x00;
            g.WtLoop = -1;
        }
        return g;
    }

    private static void ApplyCustomWavetableToGenome(
        ref NativeSidGenome g,
        IReadOnlyList<(byte Wave, byte Note)> customWt,
        IReadOnlySet<int>? externalWtSteps = null,
        bool sanitizeExternalJumps = false)
    {
        int wtCount = 0;
        sbyte loop = -1;
        for (int i = 0; i < customWt.Count; i++)
        {
            var (w, n) = customWt[i];
            if (w == Gt2Constants.TableEndJump)
            {
                bool isExternalLoop = externalWtSteps?.Contains(i) == true;
                loop = (sbyte)(!isExternalLoop && n > 0 ? Math.Min(wtCount - 1, n - 1) : -1);
                break;
            }
            if (wtCount >= 16)
                break;
            bool isExternalOp = sanitizeExternalJumps
                && externalWtSteps?.Contains(i) == true
                && w is 0xF8 or 0xF9 or 0xFA;
            g.WtWave[wtCount] = w;
            g.WtNote[wtCount] = isExternalOp ? (byte)0 : n;
            wtCount++;
        }
        g.WtLen = (byte)Math.Max(1, wtCount);
        g.WtLoop = loop;
        if (wtCount == 0)
        {
            g.WtWave[0] = 0x21;
            g.WtNote[0] = 0x00;
            g.WtLoop = -1;
        }
    }

    private static List<List<MidiNoteRaw>> ApplyTrackFilter(
        List<List<MidiNoteRaw>> rawTracks,
        IReadOnlyList<TrackOverride>? overrides)
    {
        if (overrides is null || overrides.Count == 0)
            return rawTracks;
        var byIdx = overrides.ToDictionary(o => o.TrackIndex);
        var res = new List<List<MidiNoteRaw>>(rawTracks.Count);
        for (int i = 0; i < rawTracks.Count; i++)
        {
            if (!byIdx.TryGetValue(i, out var ov)) { res.Add(rawTracks[i]); continue; }
            if (!ov.Enabled) { res.Add([]); continue; }
            res.Add(ov.ProgramOverride is { } p
                ? rawTracks[i].Select(n => n with { Program = Math.Clamp(p, 0, 127) }).ToList()
                : rawTracks[i]);
        }
        return res;
    }

    public static ProjectMixOptimizationLayer? GetActiveMixOptimizationLayer()
    {
        lock (_stateLock)
            return _activeMixOptimizationLayer;
    }

    /// <summary>
    /// Returns an <see cref="IAutotuneHook"/> backed by the active post-import mix optimization overlay
    /// (instruments, tables, filter/volume timelines, dry twins) so <see cref="ConversionPipeline"/> export
    /// matches preview 1:1 instead of re-running raw SidFont resolution.
    /// </summary>
    public static IAutotuneHook? TryCreateActiveMixOverlayHook()
    {
        lock (_stateLock)
        {
            if (_mixOptimizedAutotuneOverlay is null)
                return null;
            return new MixOverlayAutotuneHook(
                CloneAutotuneResult(_mixOptimizedAutotuneOverlay),
                _mixOptimizedTables is not null ? CloneTables(_mixOptimizedTables) : null,
                _mixOptimizedInstruments?.Select(i => i.Clone()).ToList());
        }
    }

    public static void SetActiveMixOptimizationLayer(ProjectMixOptimizationLayer? layer)
    {
        lock (_stateLock)
        {
            _activeMixOptimizationLayer = layer;
            _mixOptimizedInstIds.Clear();
            _mixCreatedInstIds.Clear();
            ClearPreMixSnapshotLocked();
            _comboPreviousEventInstMap.Clear();

            if (layer is null || !layer.IsActive)
            {
                _mixOptimizedAutotuneOverlay = null;
                _mixOptimizedTables = null;
                _mixOptimizedInstruments = null;
            }
            else
            {
                if (layer.MixOptimizedInstIds is { Count: > 0 })
                {
                    foreach (int id in layer.MixOptimizedInstIds)
                        _mixOptimizedInstIds.Add(id);
                }
                if (layer.MixCreatedInstIds is { Count: > 0 })
                {
                    foreach (int id in layer.MixCreatedInstIds)
                        _mixCreatedInstIds.Add(id);
                }

                if (layer.OverlayTables is { } ot)
                {
                    _mixOptimizedTables = ot.ToSongTables();
                    _lastTables ??= CloneTables(_mixOptimizedTables);
                }
                else
                {
                    _mixOptimizedTables = _lastTables is not null ? CloneTables(_lastTables) : null;
                }

                _mixOptimizedInstruments = LastSidInstruments.Count > 0
                    ? LastSidInstruments.Select(i => i.Clone()).ToList()
                    : null;

                bool hasRichOverlayData = layer.EventInstMap is not null
                    || layer.OverlayTables is not null
                    || layer.DryTwinMap is not null
                    || layer.SectionFtPtrsByChip is not null
                    || layer.ChipMasterVolTimeline is not null
                    || layer.PercInstMap is not null
                    || layer.ChipAffinityMap is not null
                    || LastSidInstruments.Count > 0;

                _mixOptimizedAutotuneOverlay = hasRichOverlayData
                    ? ReconstructAutotuneOverlayFromLayer(layer)
                    : null;
            }
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
    }

    public static MixOptimizationResult RunPostImportMixOptimization(
        ConversionOptions opts,
        MixOptimizationEffort effort = MixOptimizationEffort.Fast,
        IProgress<MixOptimizationProgress>? progress = null,
        CancellationToken ct = default,
        bool preferTrackOverrides = true,
        bool useLoadedInstrumentsOnly = false)
    {
        ArgumentNullException.ThrowIfNull(opts);
        if (opts.StandaloneSong is not null || string.IsNullOrWhiteSpace(opts.MidiPath))
            throw new InvalidOperationException("Post-import Mix Optimization requires an active MIDI song.");

        ct.ThrowIfCancellationRequested();

        lock (_stateLock)
        {
            if (_activeMixOptimizationLayer is not null
                || _mixOptimizedAutotuneOverlay is not null
                || _mixOptimizedTables is not null
                || _mixOptimizedInstruments is not null
                || _mixOptimizedInstIds.Count > 0
                || _mixCreatedInstIds.Count > 0)
            {
                ClearMixOptimizationOverlayInternalLocked();
            }
            CapturePreMixSnapshotLocked(opts);
            _suppressAutoAllocation = false;
        }

        var arr = ArrangeMidiForAllocation(opts, suppressAuto: useLoadedInstrumentsOnly);
        IAutotuneHook? baseHook = useLoadedInstrumentsOnly
            ? null
            : ConversionPipeline.CreateEffectiveAutotuneHook(opts, arr.SidFontStack, arr.AudioRefMap);
        CapturingAutotuneHook? captureHook = (!useLoadedInstrumentsOnly && arr.UseAutotunePipeline && baseHook is not null)
            ? new CapturingAutotuneHook(baseHook)
            : null;

        List<InstrumentDef> baselineInstruments;
        SongTables baselineTables;
        if (useLoadedInstrumentsOnly)
        {
            lock (_stateLock)
            {
                if (LastSidInstruments.Count == 0)
                    throw new InvalidOperationException("No loaded instruments available in the Synth list.");
                baselineInstruments = LastSidInstruments.Select(i => i.Clone()).ToList();
                baselineTables = _lastTables is not null ? CloneTables(_lastTables) : new SongTables();
            }
            bool is6581 = arr.ChipModels.Length > 0 && arr.ChipModels[0].Contains("6581", StringComparison.OrdinalIgnoreCase);
            ApplyCustomizedInstruments(baselineInstruments, baselineTables, is6581);
        }
        else
        {
            var baselinePrep = PrepareSidAllocationCore(opts, ignoreMixOverlay: true, hookOverride: captureHook);
            baselineInstruments = baselinePrep.Alloc.Instruments;
            baselineTables = baselinePrep.Alloc.Tables;
        }

        IReadOnlyList<QuantizedEvent> cleanEvents;
        IReadOnlyList<QuantizedEvent> percEvents;
        if (captureHook is not null && captureHook.CapturedCleanEvents.Count > 0)
        {
            cleanEvents = captureHook.CapturedCleanEvents;
            percEvents = captureHook.CapturedPercEvents;
        }
        else
        {
            var clean = new List<QuantizedEvent>();
            var perc = new List<QuantizedEvent>();
            foreach (var ev in arr.QEvs)
            {
                if (ev.R1 <= ev.R0)
                    continue;
                if (ev.IsDrum || ev.RawDrumNote.HasValue || GmPrograms.AllPercProgs.Contains(ev.Prog))
                    perc.Add(ev.Clone());
                else
                    clean.Add(ev.Clone());
            }
            for (int i = 0; i < clean.Count; i++)
                clean[i].Id = i;
            cleanEvents = clean;
            percEvents = perc;
        }

        // Capture untouched baseline instruments before applying mix optimization overrides.
        lock (_stateLock)
        {
            _preMixTables ??= CloneTables(baselineTables);
            if (_preMixInstruments is null || _preMixInstruments.Count == 0)
                _preMixInstruments = baselineInstruments.Select(i => i.Clone()).ToList();
            _lastTables ??= CloneTables(baselineTables);
            foreach (var ins in baselineInstruments)
                RecordBaselineLocked(ins, "autotune", _customRegressionInfo.GetValueOrDefault(ins.Id), overwrite: false);
        }

        int safeMs = Math.Max(1, arr.Ms);
        var request = new MixOptimizationRequest
        {
            ActiveCleanEvents = cleanEvents,
            PercEvents = percEvents,
            Instruments = baselineInstruments.Select(i => i.Clone()).ToList(),
            Tables = CloneTables(baselineTables),
            BaselineAutotuneResult = captureHook?.CapturedResult,
            SecPerRow = arr.SecPerRow,
            BarRows = arr.Meter.BarRows,
            TotalRows = arr.TotRows,
            NumSids = arr.NumSids,
            SidModel = arr.ChipModels[0],
            SidModels = arr.ChipModels,
            Multispeed = safeMs,
            Brightness = opts.Brightness,
            FilterRouting = opts.FilterRouting.ToCliString(),
            Layering = opts.Layering,
            SoundFontPath = opts.SoundFontPath,
            SidFontStack = useLoadedInstrumentsOnly ? null : arr.SidFontStack,
            TrackOverrides = opts.TrackOverrides,
            Effort = effort,
            StereoStage = opts.StereoStage,
            NoMasterVol = opts.NoMasterVol,
            AudibilityMode = opts.AudibilityMode,
            VideoStandard = opts.VideoStandard,
            MaxRamBytes = opts.MaxRamBytes,
            VoiceAlloc = opts.VoiceAlloc,
            PreferTrackOverrides = preferTrackOverrides,
            UseLoadedInstrumentsOnly = useLoadedInstrumentsOnly,
            EnableComboSuggestions = !useLoadedInstrumentsOnly,
            EnableSf2PostOptimization = !string.IsNullOrWhiteSpace(opts.SoundFontPath) && File.Exists(opts.SoundFontPath),
        };

        var result = SongMixPostOptimizer.Optimize(request, progress, ct);

        lock (_stateLock)
        {
            _mixOptimizedAutotuneOverlay = CloneAutotuneResult(result.AutotuneResult);
            _mixOptimizedTables = CloneTables(result.Tables);
            _mixOptimizedInstruments = result.Instruments.Select(i => i.Clone()).ToList();
            _lastTables = CloneTables(result.Tables);
            LastSidInstruments = result.Instruments.Select(i => i.Clone()).ToList();

            _mixOptimizedInstIds.Clear();
            _mixCreatedInstIds.Clear();
            _comboPreviousEventInstMap.Clear();

            foreach (var ins in result.Instruments)
            {
                var (g, f, _, _) = GenomeTables.ReadGenomeDetailed(ins, result.Tables, safeMs);
                if (g.MaxGateSec <= 0.0f) g.MaxGateSec = 4.0f;

                var custIns = ins.Clone();
                if (!custIns.IsPerNoteFilter)
                    custIns.FtPtr = 0;
                _customizedInstruments[ins.Id] = custIns;
                _customGenomes[ins.Id] = g;
                if (ins.IsPerNoteFilter && ins.FtPtr > 0 && f.FiltEnabled != 0)
                    _customFilters[ins.Id] = f;
                else
                    _customFilters.Remove(ins.Id);

                CacheCustomWavetableFromTablesLocked(ins.Id, result.Tables, ins);

                if (_manualInstrumentMode)
                    _manualAllowedIds.Add(ins.Id);

                _mixOptimizedInstIds.Add(ins.Id);
                if (!_instrumentBaselines.ContainsKey(ins.Id))
                {
                    _mixCreatedInstIds.Add(ins.Id);
                    _instrumentProvenance[ins.Id] = new ProjectInstrumentProvenance
                    {
                        SourceKind = "mix_opt",
                        Info = "Mix & Filter Optimization",
                        ImportedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    };
                }
            }

            _activeMixOptimizationLayer = BuildPersistedLayerLocked(result.Layer, _mixOptimizedAutotuneOverlay, _mixOptimizedTables);
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }

        InstrumentsCustomized?.Invoke();
        return result;
    }

    public static void ClearMixOptimizationOverlay()
    {
        bool cleared;
        lock (_stateLock)
            cleared = ClearMixOptimizationOverlayInternalLocked();
        if (cleared)
            InstrumentsCustomized?.Invoke();
    }

    public static BuiltComboInstrument? BuildSongLocalCombo(
        ConversionOptions opts,
        ComboInstrumentSuggestion suggestion,
        MixOptimizationEffort effort = MixOptimizationEffort.Fast,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(opts);
        ArgumentNullException.ThrowIfNull(suggestion);
        ct.ThrowIfCancellationRequested();

        if (opts.StandaloneSong is not null || string.IsNullOrWhiteSpace(opts.MidiPath))
            return null;

        var arr = ArrangeMidiForAllocation(opts, suppressAuto: false);

        IAutotuneHook? activeHook = TryCreateActiveMixOverlayHook()
            ?? ConversionPipeline.CreateEffectiveAutotuneHook(opts, arr.SidFontStack, arr.AudioRefMap);
        var captureHook = new CapturingAutotuneHook(activeHook);
        var allocPrep = PrepareSidAllocationCore(opts, ignoreMixOverlay: false, hookOverride: captureHook);

        IReadOnlyList<QuantizedEvent> cleanEvents = captureHook.CapturedCleanEvents.Count > 0
            ? captureHook.CapturedCleanEvents
            : arr.QEvs;

        List<InstrumentDef> workingInstruments;
        SongTables workingTables;
        lock (_stateLock)
        {
            if (LastSidInstruments.Count > 0 && _lastTables is not null)
            {
                workingInstruments = LastSidInstruments.Select(i => i.Clone()).ToList();
                workingTables = CloneTables(_lastTables);
            }
            else
            {
                workingInstruments = [];
                workingTables = new SongTables();
            }
        }

        if (workingInstruments.Count == 0)
        {
            PublishSidSnapshotState(opts, allocPrep);
            workingInstruments = allocPrep.Alloc.Instruments.Select(i => i.Clone()).ToList();
            workingTables = CloneTables(allocPrep.Alloc.Tables);
        }

        // Pad any sparse ID gaps temporarily so ExportGenomeAsInstrument assigns maxId + 1 cleanly.
        var placeholderIds = new HashSet<int>();
        int maxId = workingInstruments.Count > 0 ? workingInstruments.Max(i => i.Id) : 0;
        var byId = workingInstruments.ToDictionary(i => i.Id);
        var denseInstruments = new List<InstrumentDef>(maxId);
        for (int id = 1; id <= maxId; id++)
        {
            if (byId.TryGetValue(id, out var existing))
            {
                denseInstruments.Add(existing);
            }
            else
            {
                denseInstruments.Add(new InstrumentDef { Id = id, Name = $"Slot #{id:D2}" });
                placeholderIds.Add(id);
            }
        }

        AutotuneEffort atEffort = effort switch
        {
            MixOptimizationEffort.Fast => AutotuneEffort.Fast,
            MixOptimizationEffort.Thorough => AutotuneEffort.Thorough,
            _ => AutotuneEffort.Normal,
        };

        var built = ComboSuggestionAnalyzer.BuildSongLocalComboInstrument(
            suggestion,
            arr.QEvs,
            arr.SecPerRow,
            denseInstruments,
            workingTables,
            new TableEmitter(workingTables),
            opts.SoundFontPath,
            arr.ChipModels[0],
            Math.Max(1, arr.Ms),
            atEffort,
            arr.SidFontStack,
            opts.Brightness);

        if (built is null)
            return null;

        denseInstruments.RemoveAll(i => placeholderIds.Contains(i.Id));
        built.Instrument.IsSongLocalCombo = true;

        var subLayerIds = new HashSet<int>();
        if (built.Instrument.DualLayerInstId > 0)
            subLayerIds.Add(built.Instrument.DualLayerInstId);
        if (built.Instrument.ExtraLayers is { Count: > 0 })
        {
            foreach (var ex in built.Instrument.ExtraLayers)
                if (ex.InstId > 0) subLayerIds.Add(ex.InstId);
        }

        var addedInstruments = new List<InstrumentDef> { built.Instrument };
        foreach (var cand in denseInstruments)
        {
            if (cand.Id != built.InstrumentId && subLayerIds.Contains(cand.Id))
                addedInstruments.Add(cand);
        }

        int safeMs = Math.Max(1, arr.Ms);
        var trackSet = suggestion.TrackIndices.ToHashSet();

        lock (_stateLock)
        {
            if (LastSidInstruments.Count == 0)
            {
                var addedIds = addedInstruments.Select(a => a.Id).ToHashSet();
                LastSidInstruments = denseInstruments.Where(i => !addedIds.Contains(i.Id)).Select(i => i.Clone()).ToList();
                _lastTables = CloneTables(workingTables);
            }

            EnterManualModeLocked();
            var addedIdSet = addedInstruments.Select(a => a.Id).ToHashSet();
            var list = LastSidInstruments.Where(i => !addedIdSet.Contains(i.Id)).ToList();
            foreach (var addIns in addedInstruments)
                list.Add(addIns.Clone());
            list.Sort((a, b) => a.Id.CompareTo(b.Id));
            LastSidInstruments = list;
            _lastTables = CloneTables(workingTables);

            string regInfo = $"Song-Local Combo · Loss {built.InitLoss:F3} -> {built.BestLoss:F3}";
            foreach (var addIns in addedInstruments)
            {
                CacheCustomWavetableFromTablesLocked(addIns.Id, workingTables, addIns);

                if (addIns.Id == built.InstrumentId)
                {
                    _customGenomes[addIns.Id] = built.Genome;
                    if (built.Filter.FiltEnabled != 0)
                        _customFilters[addIns.Id] = built.Filter;
                    else
                        _customFilters.Remove(addIns.Id);
                    _customRegressionInfo[addIns.Id] = regInfo;
                }
                else
                {
                    var (sg, sf, _, _) = GenomeTables.ReadGenomeDetailed(addIns, workingTables, safeMs);
                    if (sg.MaxGateSec <= 0.0f) sg.MaxGateSec = 4.0f;
                    _customGenomes[addIns.Id] = sg;
                    if (addIns.IsPerNoteFilter && addIns.FtPtr > 0 && sf.FiltEnabled != 0)
                        _customFilters[addIns.Id] = sf;
                    else
                        _customFilters.Remove(addIns.Id);
                    _customRegressionInfo[addIns.Id] = $"Sub-Layer · {regInfo}";
                }

                _manualAllowedIds.Add(addIns.Id);
                var custAddIns = addIns.Clone();
                if (!custAddIns.IsPerNoteFilter)
                    custAddIns.FtPtr = 0;
                _customizedInstruments[addIns.Id] = custAddIns;
                _mixCreatedInstIds.Add(addIns.Id);
                _mixOptimizedInstIds.Add(addIns.Id);
                RecordBaselineLocked(addIns, "combo", _customRegressionInfo[addIns.Id], overwrite: true);
            }

            _mixOptimizedTables = CloneTables(workingTables);
            _mixOptimizedInstruments = LastSidInstruments.Select(i => i.Clone()).ToList();

            var baseOverlay = _mixOptimizedAutotuneOverlay
                ?? (captureHook.CapturedResult is { } capRes ? CloneAutotuneResult(capRes) : new AutotuneResult());
            var eventInstMap = baseOverlay.EventInstMap is not null
                ? new Dictionary<int, int>(baseOverlay.EventInstMap)
                : new Dictionary<int, int>();

            var prevComboMap = new Dictionary<int, int>();
            foreach (var ev in cleanEvents)
            {
                if (!trackSet.Contains(ev.Trk))
                    continue;
                if (eventInstMap.TryGetValue(ev.Id, out int prevId))
                    prevComboMap[ev.Id] = prevId;
                eventInstMap[ev.Id] = built.InstrumentId;
            }
            if (prevComboMap.Count > 0)
                _comboPreviousEventInstMap[built.InstrumentId] = prevComboMap;

            _mixOptimizedAutotuneOverlay = WithEventInstMap(baseOverlay, eventInstMap);

            if (_activeMixOptimizationLayer is not null)
            {
                if (_activeMixOptimizationLayer.Report?.ComboSuggestions is { } suggList)
                {
                    int sIdx = suggList.FindIndex(s => string.Equals(s.SuggestionId, suggestion.SuggestionId, StringComparison.Ordinal));
                    if (sIdx >= 0)
                        suggList[sIdx] = suggList[sIdx] with { IsApplied = true, BuiltInstrumentId = built.InstrumentId };
                }
                _activeMixOptimizationLayer = BuildPersistedLayerLocked(
                    _activeMixOptimizationLayer,
                    _mixOptimizedAutotuneOverlay,
                    _mixOptimizedTables);
            }

            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }

        InstrumentsCustomized?.Invoke();
        return built;
    }

    public static void ExportInstrumentToCustomSidFont(
        string targetSidFontPath,
        int instId,
        string sidModel,
        int multispeed,
        IReadOnlyList<int>? comboProgs = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetSidFontPath);

        InstrumentDef insCopy;
        SongTables tablesCopy;
        List<InstrumentDef> denseInstruments;
        bool is6581 = !string.IsNullOrWhiteSpace(sidModel) && sidModel.Contains("6581", StringComparison.OrdinalIgnoreCase);

        lock (_stateLock)
        {
            var found = LastSidInstruments.FirstOrDefault(i => i.Id == instId)
                ?? (_customizedInstruments.TryGetValue(instId, out var cust) ? cust : null);
            if (found is null)
                throw new KeyNotFoundException($"Instrument #{instId} not found in active song.");

            insCopy = found.Clone();
            tablesCopy = _lastTables is not null ? CloneTables(_lastTables) : new SongTables();
            var emitter = new TableEmitter(tablesCopy);

            void ApplyInstrumentState(InstrumentDef target)
            {
                _customWavetables.TryGetValue(target.Id, out var customWt);
                _customWavetableExternalSteps.TryGetValue(target.Id, out var extWt);
                NativeSidGenome? customG = _customGenomes.TryGetValue(target.Id, out var cg) ? cg : null;
                NativeFilterSpec? customF = _customFilters.TryGetValue(target.Id, out var cf) ? cf : null;
                ApplyCustomInstrumentToTables(target, tablesCopy, emitter, is6581, customWt, customG, customF, extWt);
            }

            ApplyInstrumentState(insCopy);

            int maxId = LastSidInstruments.Count > 0
                ? Math.Max(insCopy.Id, LastSidInstruments.Max(i => i.Id))
                : insCopy.Id;
            denseInstruments = new List<InstrumentDef>(maxId);
            for (int id = 1; id <= maxId; id++)
                denseInstruments.Add(new InstrumentDef { Id = id, Name = $"Slot #{id:D2}" });
            foreach (var ins in LastSidInstruments)
            {
                if (ins.Id < 1 || ins.Id > maxId)
                    continue;
                var clone = ins.Id == insCopy.Id ? insCopy : ins.Clone();
                if (ins.Id != insCopy.Id)
                    ApplyInstrumentState(clone);
                denseInstruments[ins.Id - 1] = clone;
            }
            if (insCopy.Id >= 1 && insCopy.Id <= maxId)
                denseInstruments[insCopy.Id - 1] = insCopy;
        }

        CustomSidFontExporter.ExportInstrumentToCustomSidFont(
            targetSidFontPath,
            insCopy,
            tablesCopy,
            sidModel,
            multispeed,
            comboProgs,
            allInstruments: denseInstruments);
    }

    private static void ClearRemovedLayerRefs(InstrumentDef ins, HashSet<int> removedIds)
    {
        if (removedIds.Contains(ins.DualLayerInstId))
            ins.DualLayerInstId = 0;
        if (ins.ExtraLayers is { Count: > 0 })
        {
            ins.ExtraLayers = ins.ExtraLayers.Where(e => !removedIds.Contains(e.InstId)).ToList();
            if (ins.ExtraLayers.Count == 0)
                ins.ExtraLayers = null;
        }
    }

    private static void ClearPreMixSnapshotLocked()
    {
        _preMixTables = null;
        _preMixInstruments = null;
        _preMixCustomized.Clear();
        _preMixCustomWavetables.Clear();
        _preMixCustomWavetableExternalSteps.Clear();
        _preMixCustomGenomes.Clear();
        _preMixCustomFilters.Clear();
        _preMixCustomRegressionInfo.Clear();
        _preMixVariantRules.Clear();
        _preMixManualAllowedIds.Clear();
        _preMixManualInstrumentMode = false;
        _preMixSuppressAutoAllocation = false;
        _preMixIs6581 = false;
    }

    private static void CapturePreMixSnapshotLocked(ConversionOptions opts)
    {
        ClearPreMixSnapshotLocked();
        _preMixManualInstrumentMode = _manualInstrumentMode;
        _preMixSuppressAutoAllocation = _suppressAutoAllocation;
        foreach (int id in _manualAllowedIds)
            _preMixManualAllowedIds.Add(id);
        _preMixInstruments = LastSidInstruments.Select(i => i.Clone()).ToList();
        _preMixTables = _lastTables is not null ? CloneTables(_lastTables) : null;
        foreach (var (id, ins) in _customizedInstruments)
            _preMixCustomized[id] = ins.Clone();
        foreach (var (id, wt) in _customWavetables)
            _preMixCustomWavetables[id] = [.. wt];
        foreach (var (id, ext) in _customWavetableExternalSteps)
            _preMixCustomWavetableExternalSteps[id] = [.. ext];
        foreach (var (id, g) in _customGenomes)
            _preMixCustomGenomes[id] = g;
        foreach (var (id, f) in _customFilters)
            _preMixCustomFilters[id] = f;
        foreach (var (id, info) in _customRegressionInfo)
            _preMixCustomRegressionInfo[id] = info;
        foreach (var (id, rule) in _variantRules)
            _preMixVariantRules[id] = rule;
        _preMixIs6581 = opts.SidModels is { Length: > 0 }
            ? opts.SidModels[0] == SidChipModel.Mos6581
            : opts.SidModel == SidChipModel.Mos6581;
        _lastIs6581 = _preMixIs6581;
    }

    private static bool ClearMixOptimizationOverlayInternalLocked()
    {
        if (_activeMixOptimizationLayer is null
            && _mixOptimizedAutotuneOverlay is null
            && _mixOptimizedTables is null
            && _mixOptimizedInstruments is null
            && _mixOptimizedInstIds.Count == 0
            && _mixCreatedInstIds.Count == 0)
        {
            return false;
        }

        _activeMixOptimizationLayer = null;
        _mixOptimizedAutotuneOverlay = null;
        _mixOptimizedTables = null;
        _mixOptimizedInstruments = null;
        _comboPreviousEventInstMap.Clear();

        bool hasPreMixSnapshot = _preMixTables is not null || _preMixInstruments is not null;
        bool hasPostMixManualEdits = _customizedInstruments.Keys
            .Any(k => !_mixOptimizedInstIds.Contains(k) && !_mixCreatedInstIds.Contains(k));
        bool keepManualForRestored = hasPreMixSnapshot
            ? (_preMixManualInstrumentMode || hasPostMixManualEdits)
            : _manualInstrumentMode;

        var list = LastSidInstruments.ToList();
        foreach (int id in _mixOptimizedInstIds.ToList())
        {
            if (_mixCreatedInstIds.Contains(id))
            {
                list.RemoveAll(i => i.Id == id);
                RemoveInstrumentStateLocked(id);
            }
            else if (_preMixCustomized.TryGetValue(id, out var preCust))
            {
                var restored = preCust.Clone();
                int idx = list.FindIndex(i => i.Id == id);
                if (idx >= 0)
                    list[idx] = restored;
                else
                    list.Add(restored);

                if (_preMixManualAllowedIds.Contains(id) || keepManualForRestored)
                    _manualAllowedIds.Add(id);
                else
                    _manualAllowedIds.Remove(id);

                _customizedInstruments[id] = restored.Clone();
                if (_preMixCustomWavetables.TryGetValue(id, out var preWt) && preWt.Count > 0)
                {
                    _customWavetables[id] = [.. preWt];
                    if (_preMixCustomWavetableExternalSteps.TryGetValue(id, out var preExt) && preExt.Count > 0)
                        _customWavetableExternalSteps[id] = [.. preExt];
                    else
                        _customWavetableExternalSteps.Remove(id);
                }
                else
                {
                    _customWavetables.Remove(id);
                    _customWavetableExternalSteps.Remove(id);
                }

                if (_preMixCustomGenomes.TryGetValue(id, out var preG))
                    _customGenomes[id] = preG;
                else
                    _customGenomes.Remove(id);

                if (_preMixCustomFilters.TryGetValue(id, out var preF) && preF.FiltEnabled != 0)
                    _customFilters[id] = preF;
                else
                    _customFilters.Remove(id);

                if (_preMixCustomRegressionInfo.TryGetValue(id, out var preInfo))
                    _customRegressionInfo[id] = preInfo;
                else
                    _customRegressionInfo.Remove(id);

                if (_preMixVariantRules.TryGetValue(id, out var preRule))
                {
                    _variantRules[id] = preRule;
                    restored.AutoVariantRule = preRule;
                }
                else
                {
                    _variantRules.Remove(id);
                    restored.AutoVariantRule = null;
                }
            }
            else if (_instrumentBaselines.TryGetValue(id, out var baseline))
            {
                var restored = baseline.Def.Clone();
                int idx = list.FindIndex(i => i.Id == id);
                if (idx >= 0)
                    list[idx] = restored;

                if (keepManualForRestored)
                {
                    _manualAllowedIds.Add(id);
                    _customizedInstruments[id] = restored.Clone();
                    if (baseline.Wavetable.Count > 0)
                        _customWavetables[id] = baseline.Wavetable.Select(r => (r.Wave, r.Note)).ToList();
                    else
                        _customWavetables.Remove(id);
                    var restoredExt = ExtractExternalWavetableSteps(baseline);
                    if (restoredExt is { Count: > 0 })
                        _customWavetableExternalSteps[id] = restoredExt;
                    else
                        _customWavetableExternalSteps.Remove(id);
                    _customGenomes[id] = baseline.Genome.ToNative();
                    if (baseline.Filter.Enabled != 0)
                        _customFilters[id] = baseline.Filter.ToNative();
                    else
                        _customFilters.Remove(id);
                }
                else
                {
                    _manualAllowedIds.Remove(id);
                    _customizedInstruments.Remove(id);
                    _customWavetables.Remove(id);
                    _customWavetableExternalSteps.Remove(id);
                    _customGenomes.Remove(id);
                    _customFilters.Remove(id);
                    _customRegressionInfo.Remove(id);
                }

                if (restored.AutoVariantRule is { } avr)
                    _variantRules[id] = avr;
                else
                    _variantRules.Remove(id);
            }
        }

        list.Sort((a, b) => a.Id.CompareTo(b.Id));
        LastSidInstruments = list;

        if (hasPreMixSnapshot)
        {
            _manualInstrumentMode = _preMixManualInstrumentMode || hasPostMixManualEdits;
            _suppressAutoAllocation = _preMixSuppressAutoAllocation;
            if (_preMixTables is not null)
            {
                _lastTables = CloneTables(_preMixTables);
                if (hasPostMixManualEdits)
                    ApplyCustomizedInstruments(list, _lastTables, _preMixIs6581);
            }
        }
        else if (list.Count > 0)
        {
            var rebuiltTables = new SongTables();
            ApplyCustomizedInstruments(list, rebuiltTables, _lastIs6581);
            _lastTables = rebuiltTables;
        }

        _mixOptimizedInstIds.Clear();
        _mixCreatedInstIds.Clear();
        ClearPreMixSnapshotLocked();
        _lastPreparedAlloc = null;
        _lastPreparedStructKey = null;
        _stateEpoch++;
        return true;
    }

    private static void SyncInstrumentEditToMixOverlayLocked(int instId)
    {
        if (_mixOptimizedAutotuneOverlay is null
            && _mixOptimizedInstruments is null
            && _mixOptimizedTables is null
            && _activeMixOptimizationLayer is not { IsActive: true })
        {
            return;
        }

        var source = _customizedInstruments.TryGetValue(instId, out var cust)
            ? cust
            : LastSidInstruments.FirstOrDefault(i => i.Id == instId);
        if (source is null)
            return;

        _mixOptimizedTables ??= _lastTables is not null ? CloneTables(_lastTables) : new SongTables();
        _mixOptimizedInstruments ??= LastSidInstruments.Select(i => i.Clone()).ToList();

        var clone = source.Clone();
        _customWavetables.TryGetValue(instId, out var customWt);
        _customWavetableExternalSteps.TryGetValue(instId, out var extWt);
        NativeSidGenome? customG = _customGenomes.TryGetValue(instId, out var cg) ? cg : null;
        NativeFilterSpec? customF = _customFilters.TryGetValue(instId, out var cf) ? cf : null;

        ApplyCustomInstrumentToTables(
            clone,
            _mixOptimizedTables,
            new TableEmitter(_mixOptimizedTables),
            _lastIs6581,
            customWt,
            customG,
            customF,
            extWt);

        int idx = _mixOptimizedInstruments.FindIndex(i => i.Id == instId);
        if (idx >= 0)
            _mixOptimizedInstruments[idx] = clone;
        else
        {
            _mixOptimizedInstruments.Add(clone);
            _mixOptimizedInstruments.Sort((a, b) => a.Id.CompareTo(b.Id));
        }

        if (_activeMixOptimizationLayer is { IsActive: true })
        {
            _activeMixOptimizationLayer = _activeMixOptimizationLayer with
            {
                MixOptimizedInstIds = _mixOptimizedInstIds.OrderBy(x => x).ToList(),
                MixCreatedInstIds = _mixCreatedInstIds.OrderBy(x => x).ToList(),
                OverlayTables = ProjectSongTablesSnapshot.FromSongTables(_mixOptimizedTables),
            };
        }
    }

    private static void CleanupMixOverlayAfterDeleteLocked(HashSet<int> idsToRemove)
    {
        if (idsToRemove.Count == 0)
            return;

        if (_mixOptimizedInstruments is not null)
        {
            _mixOptimizedInstruments.RemoveAll(i => idsToRemove.Contains(i.Id));
            foreach (var rem in _mixOptimizedInstruments)
                ClearRemovedLayerRefs(rem, idsToRemove);
        }

        if (_mixOptimizedAutotuneOverlay is not null)
        {
            var survivingIds = LastSidInstruments.Select(i => i.Id).ToHashSet();
            var newEventInstMap = _mixOptimizedAutotuneOverlay.EventInstMap is not null
                ? new Dictionary<int, int>(_mixOptimizedAutotuneOverlay.EventInstMap)
                : new Dictionary<int, int>();

            foreach (int removedId in idsToRemove)
            {
                if (_comboPreviousEventInstMap.TryGetValue(removedId, out var prevMap))
                {
                    foreach (var (evId, prevInstId) in prevMap)
                    {
                        if (!idsToRemove.Contains(prevInstId) && survivingIds.Contains(prevInstId))
                            newEventInstMap[evId] = prevInstId;
                        else
                            newEventInstMap.Remove(evId);
                    }
                    _comboPreviousEventInstMap.Remove(removedId);
                }
            }

            var staleKeys = newEventInstMap
                .Where(kv => idsToRemove.Contains(kv.Value))
                .Select(kv => kv.Key)
                .ToList();
            foreach (int sk in staleKeys)
                newEventInstMap.Remove(sk);

            _mixOptimizedAutotuneOverlay = WithEventInstMap(
                _mixOptimizedAutotuneOverlay,
                newEventInstMap.Count > 0 ? newEventInstMap : null);
        }

        if (_activeMixOptimizationLayer is not null)
        {
            if (_activeMixOptimizationLayer.Report?.ComboSuggestions is { } suggList)
            {
                for (int i = 0; i < suggList.Count; i++)
                {
                    if (suggList[i].BuiltInstrumentId is { } bid && idsToRemove.Contains(bid))
                        suggList[i] = suggList[i] with { IsApplied = false, BuiltInstrumentId = null };
                }
            }

            if (_activeMixOptimizationLayer.IsActive)
            {
                _activeMixOptimizationLayer = _activeMixOptimizationLayer with
                {
                    EventInstMap = _mixOptimizedAutotuneOverlay?.EventInstMap is { Count: > 0 } eim
                        ? new Dictionary<int, int>(eim)
                        : null,
                    MixOptimizedInstIds = _mixOptimizedInstIds.OrderBy(x => x).ToList(),
                    MixCreatedInstIds = _mixCreatedInstIds.OrderBy(x => x).ToList(),
                    OverlayTables = _mixOptimizedTables is not null
                        ? ProjectSongTablesSnapshot.FromSongTables(_mixOptimizedTables)
                        : _activeMixOptimizationLayer.OverlayTables,
                };
            }
        }
    }

    private static ProjectMixOptimizationLayer BuildPersistedLayerLocked(
        ProjectMixOptimizationLayer baseLayer,
        AutotuneResult overlay,
        SongTables tables)
    {
        return baseLayer with
        {
            EventInstMap = overlay.EventInstMap is { Count: > 0 } eim
                ? new Dictionary<int, int>(eim)
                : null,
            DryTwinMap = overlay.DryTwinMap is { Count: > 0 } dtm
                ? dtm.ToDictionary(kv => kv.Key, kv => new ProjectDryTwinEntry(kv.Value.DryInstId, kv.Value.FilterDeprivationCost))
                : null,
            ChipMasterVolTimeline = overlay.ChipMasterVolTimeline is { Count: > 0 } cmv
                ? cmv.OrderBy(kv => kv.Key.ChipIdx)
                    .ThenBy(kv => kv.Key.Row)
                    .Select(kv => new ProjectChipMasterVolEntry(kv.Key.ChipIdx, kv.Key.Row, kv.Value))
                    .ToList()
                : null,
            SectionFtPtrsByChip = overlay.SectionFtPtrsByChip is { Count: > 0 } sfc
                ? sfc.ToDictionary(kv => kv.Key, kv => new Dictionary<int, int>(kv.Value))
                : null,
            MixOptimizedInstIds = _mixOptimizedInstIds.OrderBy(x => x).ToList(),
            MixCreatedInstIds = _mixCreatedInstIds.OrderBy(x => x).ToList(),
            OverlayTables = ProjectSongTablesSnapshot.FromSongTables(tables),
            PercInstMap = overlay.PercInstMap is { Count: > 0 } pim
                ? new Dictionary<int, int>(pim)
                : null,
            ChipAffinityMap = overlay.ChipAffinityMap is { Count: > 0 } cam
                ? cam.Select(kv => new ProjectChipAffinityEntry(kv.Key.SecId, kv.Key.ProgKey, kv.Value)).ToList()
                : null,
            LufsProfiles = overlay.LufsProfiles is { Count: > 0 } lp
                ? new Dictionary<string, LoudnessProfileEntry>(lp, StringComparer.Ordinal)
                : null,
        };
    }

    private static AutotuneResult ReconstructAutotuneOverlayFromLayer(ProjectMixOptimizationLayer layer)
    {
        var sections = layer.PhraseDecisions.Count > 0
            ? layer.PhraseDecisions.Select(d => (d.StartRow, d.EndRow)).ToList()
            : [];

        var volTimeline = new Dictionary<(int ChipIdx, int Row), byte>();
        if (layer.ChipMasterVolTimeline is { Count: > 0 } cmvList)
        {
            foreach (var entry in cmvList)
                volTimeline[(entry.ChipIdx, entry.Row)] = Math.Clamp(entry.Vol, (byte)1, (byte)15);
        }
        else
        {
            foreach (var dec in layer.PhraseDecisions)
            {
                foreach (var (chipIdx, vol) in dec.ChipMasterVols)
                    volTimeline[(chipIdx, dec.StartRow)] = Math.Clamp(vol, (byte)1, (byte)15);
            }
        }

        Dictionary<int, Dictionary<int, int>>? secFtByChip = null;
        if (layer.SectionFtPtrsByChip is { Count: > 0 } rawByChip)
        {
            secFtByChip = rawByChip.ToDictionary(kv => kv.Key, kv => new Dictionary<int, int>(kv.Value));
        }
        else if (layer.PhraseDecisions.Count > 0)
        {
            var built = new Dictionary<int, Dictionary<int, int>>();
            for (int pIdx = 0; pIdx < layer.PhraseDecisions.Count; pIdx++)
            {
                foreach (var (chipIdx, ftPtr) in layer.PhraseDecisions[pIdx].ChipFtPtrs)
                {
                    if (ftPtr <= 0)
                        continue;
                    if (!built.TryGetValue(chipIdx, out var map))
                    {
                        map = [];
                        built[chipIdx] = map;
                    }
                    map[pIdx] = ftPtr;
                }
            }
            if (built.Count > 0)
                secFtByChip = built;
        }

        Dictionary<int, int>? secFtPtrs = null;
        if (secFtByChip is not null && secFtByChip.TryGetValue(0, out var chip0Ft) && chip0Ft.Count > 0)
            secFtPtrs = new Dictionary<int, int>(chip0Ft);

        Dictionary<(int SecId, string ProgKey), int>? chipAffinity = null;
        if (layer.ChipAffinityMap is { Count: > 0 } affList)
        {
            chipAffinity = [];
            foreach (var entry in affList)
                chipAffinity[(entry.SecId, entry.ProgKey)] = entry.ChipIdx;
        }

        return new AutotuneResult
        {
            EventInstMap = layer.EventInstMap is not null ? new Dictionary<int, int>(layer.EventInstMap) : null,
            Sections = sections,
            ChipAffinityMap = chipAffinity,
            SectionFtPtrs = secFtPtrs,
            SectionFtPtrsByChip = secFtByChip,
            PercInstMap = layer.PercInstMap is not null ? new Dictionary<int, int>(layer.PercInstMap) : null,
            LufsProfiles = layer.LufsProfiles is { Count: > 0 } lp
                ? new Dictionary<string, LoudnessProfileEntry>(lp, StringComparer.Ordinal)
                : null,
            DryTwinMap = layer.DryTwinMap is { Count: > 0 } dtm
                ? dtm.ToDictionary(kv => kv.Key, kv => new Stage3Fx.DryTwinFallback(kv.Value.DryInstId, kv.Value.FilterDeprivationCost))
                : null,
            ChipMasterVolTimeline = volTimeline.Count > 0 ? volTimeline : null,
        };
    }

    private static AutotuneResult CloneAutotuneResult(AutotuneResult src) => new()
    {
        InstMap = new Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int>(src.InstMap),
        EventInstMap = src.EventInstMap is not null ? new Dictionary<int, int>(src.EventInstMap) : null,
        Sections = [.. src.Sections],
        ChipAffinityMap = src.ChipAffinityMap is not null
            ? new Dictionary<(int SecId, string ProgKey), int>(src.ChipAffinityMap)
            : null,
        SectionFtPtrs = src.SectionFtPtrs is not null ? new Dictionary<int, int>(src.SectionFtPtrs) : null,
        SectionFtPtrsByChip = src.SectionFtPtrsByChip is not null
            ? src.SectionFtPtrsByChip.ToDictionary(kv => kv.Key, kv => new Dictionary<int, int>(kv.Value))
            : null,
        PercInstMap = src.PercInstMap is not null ? new Dictionary<int, int>(src.PercInstMap) : null,
        LufsProfiles = src.LufsProfiles is not null
            ? new Dictionary<string, LoudnessProfileEntry>(src.LufsProfiles, StringComparer.Ordinal)
            : null,
        DryTwinMap = src.DryTwinMap is not null
            ? new Dictionary<int, Stage3Fx.DryTwinFallback>(src.DryTwinMap)
            : null,
        ChipMasterVolTimeline = src.ChipMasterVolTimeline is not null
            ? new Dictionary<(int ChipIdx, int Row), byte>(src.ChipMasterVolTimeline)
            : null,
        ResidualAttenInstIds = src.ResidualAttenInstIds is not null
            ? new HashSet<int>(src.ResidualAttenInstIds)
            : null,
        State = src.State,
    };

    private static AutotuneResult WithEventInstMap(AutotuneResult src, Dictionary<int, int>? eventInstMap) => new()
    {
        InstMap = new Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int>(src.InstMap),
        EventInstMap = eventInstMap,
        Sections = [.. src.Sections],
        ChipAffinityMap = src.ChipAffinityMap is not null
            ? new Dictionary<(int SecId, string ProgKey), int>(src.ChipAffinityMap)
            : null,
        SectionFtPtrs = src.SectionFtPtrs is not null ? new Dictionary<int, int>(src.SectionFtPtrs) : null,
        SectionFtPtrsByChip = src.SectionFtPtrsByChip is not null
            ? src.SectionFtPtrsByChip.ToDictionary(kv => kv.Key, kv => new Dictionary<int, int>(kv.Value))
            : null,
        PercInstMap = src.PercInstMap is not null ? new Dictionary<int, int>(src.PercInstMap) : null,
        LufsProfiles = src.LufsProfiles is not null
            ? new Dictionary<string, LoudnessProfileEntry>(src.LufsProfiles, StringComparer.Ordinal)
            : null,
        DryTwinMap = src.DryTwinMap is not null
            ? new Dictionary<int, Stage3Fx.DryTwinFallback>(src.DryTwinMap)
            : null,
        ChipMasterVolTimeline = src.ChipMasterVolTimeline is not null
            ? new Dictionary<(int ChipIdx, int Row), byte>(src.ChipMasterVolTimeline)
            : null,
        ResidualAttenInstIds = src.ResidualAttenInstIds is not null
            ? new HashSet<int>(src.ResidualAttenInstIds)
            : null,
        State = src.State,
    };
}
