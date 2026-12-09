using System.Globalization;
using System.Runtime.InteropServices;
using ChipForge.Core.Accompaniment;
using ChipForge.Core.Audio2Sid;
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

public sealed record PreviewNoteEvent(
    double StartSec,
    double EndSec,
    int VoiceIdx,
    int Pitch,
    byte WaveMask,
    int Prog,
    int SidInstId = 0,
    string? SidInstName = null,
    bool IsInaudibleModulator = false);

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
    private static readonly Lock _stateLock = new();
    private static SongTables? _lastTables;
    private static readonly Dictionary<int, List<(byte Wave, byte Note)>> _customWavetables = [];
    private static readonly Dictionary<int, NativeSidGenome> _customGenomes = [];
    private static readonly Dictionary<int, NativeFilterSpec> _customFilters = [];
    private static readonly Dictionary<int, string> _customRegressionInfo = [];
    private static readonly Dictionary<int, InstrumentVariantRule> _variantRules = [];
    private static readonly Dictionary<int, InstrumentDef> _customizedInstruments = [];
    private static readonly Dictionary<int, ProjectInstrumentSnapshot> _instrumentBaselines = [];
    private static readonly Dictionary<int, ProjectInstrumentProvenance> _instrumentProvenance = [];
    private static readonly HashSet<int> _manualAllowedIds = [];
    private static bool _manualInstrumentMode;
    private static bool _suppressAutoAllocation;
    private static PreparedSidAllocation? _lastPreparedAlloc;
    private static string? _lastPreparedStructKey;
    private static long _stateEpoch;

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
                {
                    var wt = new List<(byte Wave, byte Note)>();
                    int idx = ins.WtPtr - 1;
                    int step = 0;
                    while (idx < tables.WtL.Count && step < 32)
                    {
                        byte w = tables.WtL[idx];
                        byte n = idx < tables.WtR.Count ? tables.WtR[idx] : (byte)0;
                        if (w == 0xFF)
                        {
                            byte loopRel = n > 0
                                ? (byte)Math.Clamp(n - ins.WtPtr + 1, 1, Math.Max(1, wt.Count))
                                : (byte)0;
                            wt.Add((0xFF, loopRel));
                            break;
                        }
                        wt.Add((w, n));
                        idx++;
                        step++;
                    }
                    if (wt.Count > 0)
                        _customWavetables[ins.Id] = wt;
                }
                if (!_customGenomes.ContainsKey(ins.Id))
                    _customGenomes[ins.Id] = BuildGenomeFromInstrumentLocked(ins, tables, 12, _customGenomes, _customWavetables);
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
            _customGenomes.Clear();
            _customFilters.Clear();
            _customRegressionInfo.Clear();
            _variantRules.Clear();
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

            var remaining = LastSidInstruments.Where(i => !idsToRemove.Contains(i.Id)).ToList();
            static void ClearRemovedLayerRefs(InstrumentDef ins, HashSet<int> removedIds)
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
            foreach (var rem in remaining)
                ClearRemovedLayerRefs(rem, idsToRemove);

            LastSidInstruments = remaining;
            _suppressAutoAllocation = true;
            foreach (int id in idsToRemove)
                RemoveInstrumentStateLocked(id);
            foreach (var cust in _customizedInstruments.Values)
                ClearRemovedLayerRefs(cust, idsToRemove);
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

            var remaining = LastSidInstruments.Where(i => !idsToRemove.Contains(i.Id)).ToList();

            foreach (var rem in remaining)
            {
                if (idsToRemove.Contains(rem.DualLayerInstId))
                    rem.DualLayerInstId = 0;
                if (rem.ExtraLayers is { Count: > 0 })
                {
                    rem.ExtraLayers = rem.ExtraLayers.Where(e => !idsToRemove.Contains(e.InstId)).ToList();
                    if (rem.ExtraLayers.Count == 0)
                        rem.ExtraLayers = null;
                }
            }

            LastSidInstruments = remaining;
            _suppressAutoAllocation = true;
            foreach (int id in idsToRemove)
                RemoveInstrumentStateLocked(id);
            foreach (var cust in _customizedInstruments.Values)
            {
                if (idsToRemove.Contains(cust.DualLayerInstId))
                    cust.DualLayerInstId = 0;
                if (cust.ExtraLayers is { Count: > 0 })
                {
                    cust.ExtraLayers = cust.ExtraLayers.Where(e => !idsToRemove.Contains(e.InstId)).ToList();
                    if (cust.ExtraLayers.Count == 0)
                        cust.ExtraLayers = null;
                }
            }
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
        InstrumentsCustomized?.Invoke();
        return true;
    }

    public static List<MidiTrackSummary> InspectTracks(string midiPath)
    {
        var parsed = MidiParser.ParseMidiFull(midiPath);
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
        var parsed = MidiParser.ParseMidiFull(opts.MidiPath, out var trackPan);
        var tracks = ApplyTrackFilter(parsed.Tracks, opts.TrackOverrides);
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
        var parsed = MidiParser.ParseMidiFull(opts.MidiPath, out var trackPan);
        var tracks = ApplyTrackFilter(parsed.Tracks, opts.TrackOverrides);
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
        var parsed = MidiParser.ParseMidiFull(midiPath);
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
        var timeline = new List<PreviewNoteEvent>(1024);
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

            bool isPerc = ov?.Role == TrackRoleOverride.Percussion || trk.Any(n => n.RawDrumNote.HasValue);
            int ch = isPerc ? 9 : melodicChCounter++;
            if (!isPerc && ch >= 9) ch++;
            ch = Math.Min(15, ch);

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
                    Pitch = clampedPitch,
                    Vel = Math.Clamp(n.Velocity, 1, 127),
                    Prog = clampedProg,
                });
                timeline.Add(new PreviewNoteEvent(startSec, startSec + durSec, ti % 9, clampedPitch, isPerc ? (byte)0x81 : (byte)0x21, clampedProg));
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
        fixed (NativeMidiPreviewNote* pNotes = arr)
        {
            return (ulong)NativeDsp.chipforge_audio_load_midi_preview(
                string.IsNullOrWhiteSpace(sf2Path) ? null : sf2Path,
                pNotes,
                (nuint)arr.Length,
                DefaultSampleRate);
        }
    }

    private readonly record struct PreparedSidAllocation(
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
            trkParts, planParts, manualKey, variantKey);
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

    private static SongTables CloneTables(SongTables src)
    {
        var t = new SongTables();
        t.WtL.AddRange(src.WtL); t.WtR.AddRange(src.WtR);
        t.PtL.AddRange(src.PtL); t.PtR.AddRange(src.PtR);
        t.FtL.AddRange(src.FtL); t.FtR.AddRange(src.FtR);
        t.StL.AddRange(src.StL); t.StR.AddRange(src.StR);
        return t;
    }

    private static PreparedSidAllocation PrepareSidAllocation(ConversionOptions opts)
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

        ApplyCustomizedInstruments(instruments, tables);

        var preservedIds = CollectPreservedInstrumentIds(opts, instruments);
        CompactUsedInstruments(chRows, instruments, preservedIds, keepStableIds: manualMode);
        TrackerCellOverride.ApplyTo(chRows, opts.TrackerOverrides);

        double[]? rowTimes = basePrep.RowTimesSec;
        if (opts.TrackerOverrides is { Count: > 0 })
            rowTimes = ComputeSidAllocationRowTimes(chRows, tables, basePrep.TotRows, basePrep.Ms, opts.VideoStandard, basePrep.SecPerRow);

        var finalAlloc = new AllocationResult(chRows, instruments, tables, sounding);
        return basePrep with { Alloc = finalAlloc, RowTimesSec = rowTimes, StateEpoch = capturedEpoch };
    }

    private static double[] ComputeSidAllocationRowTimes(
        TrackerRow[][] chRows,
        SongTables tables,
        int totalRows,
        int ms,
        VideoStandard videoStandard,
        double fallbackSecPerRow)
    {
        double frameHz = videoStandard == VideoStandard.Ntsc ? 60.0 : GmPrograms.PalFps;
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

    private static PreparedSidAllocation PrepareSidAllocationCore(ConversionOptions opts)
    {
        var parsed = MidiParser.ParseMidiFull(opts.MidiPath, out var trackPan);
        var tracks = ApplyTrackFilter(parsed.Tracks, opts.TrackOverrides);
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

        bool hasActiveSynthSlotInPlan = opts.StrophePlan?.Any(sp =>
            sp.AccompanimentSlots.Any(sl =>
                !sl.Muted &&
                sl.SourceTrackIndex is null &&
                !string.Equals(sl.RoleId, "percussion", StringComparison.OrdinalIgnoreCase))) ?? false;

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
        if ((opts.Strophes != 1 || opts.StrophePlan is { Count: > 0 })
            && (opts.Accompany != AccompanimentMode.Off || opts.Strophes is >= 2 || opts.StrophePlan is { Count: > 0 }))
        {
            var effectivePlan = ConversionPipeline.SanitizePlanForAccompanyMode(opts.StrophePlan, opts.Accompany);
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
        string sidModelStr = chipModels[0];
        bool suppressAuto;
        List<InstrumentDef>? preseeded = null;
        Dictionary<int, IReadOnlyList<(byte Wave, byte Note)>>? preseededWavetables = null;
        lock (_stateLock)
        {
            suppressAuto = _suppressAutoAllocation;
            if (_customizedInstruments.Count > 0)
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
        SidFontStack? sidFontStack = suppressAuto ? null : (opts.SidFontStack ?? SidFontStack.LoadFromPathSpec(opts.SidFontPath));
        AudioRefMap? audioRefMap = suppressAuto ? null : (opts.AudioRefMap
            ?? (string.IsNullOrWhiteSpace(opts.AudioRefMapPath) ? null : AudioRefMap.Load(opts.AudioRefMapPath)));
        bool useAutotunePipeline = opts.Autotune
            || opts.SidFontStack is not null
            || !string.IsNullOrWhiteSpace(opts.SidFontPath)
            || opts.AudioRefMap is not null
            || !string.IsNullOrWhiteSpace(opts.AudioRefMapPath);
        IAutotuneHook? autotuneHook = suppressAuto ? null : ConversionPipeline.CreateEffectiveAutotuneHook(opts, sidFontStack, audioRefMap);

        var alloc = ChannelAllocator.AllocateThreeChannels(
            qEvs, totRows,
            returnSounding: true,
            autotune: useAutotunePipeline,
            secPerRow: secPerRow,
            sidModel: sidModelStr,
            barRows: meter.BarRows,
            autotuneHook: autotuneHook,
            multispeed: ms,
            reverb: opts.Reverb,
            maxRamBytes: opts.MaxRamBytes,
            voiceAlloc: opts.VoiceAlloc.ToCliString(),
            brightness: opts.Brightness,
            filterRouting: opts.FilterRouting.ToCliString(),
            audibilityMode: opts.AudibilityMode.ToCliString(),
            layering: opts.Layering,
            numSids: numSids,
            sidModels: chipModels,
            stereoStage: opts.StereoStage.ToCliString(),
            allowClassicFallback: false,
            preseededInstruments: preseeded,
            preseededWavetables: preseededWavetables);

        var soundingQ = (alloc.SoundingEvents ?? [])
            .Select(s => new QuantizedEvent { R0 = s.R0, R1 = s.R1, Pitch = s.Pitch, Prog = s.Prog, Dyn = s.Dyn })
            .ToList();

        ChannelAllocator.ApplyExpressiveMidiTempos(
            alloc.ChRows, parsed.Tempos, minT, grid, parsed.Division, totRows,
            overrideTempo: opts.TrackerTempo,
            quantizedEvents: soundingQ,
            origTotalRows: origTotalRows,
            stropheStride: stropheStrideRows,
            enableMicroEq: true,
            noMasterVol: opts.NoMasterVol,
            tables: alloc.Tables,
            multispeed: ms,
            sidModel: sidModelStr,
            instruments: alloc.Instruments,
            sidModels: chipModels);

        double[] rowTimes = ComputeSidAllocationRowTimes(alloc.ChRows, alloc.Tables, totRows, ms, opts.VideoStandard, secPerRow);
        return new PreparedSidAllocation(alloc, totRows, secPerRow, meter, stropheStrideRows, origTotalRows, numSids, chipModels, ms, rowTimes);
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

    private static void ApplyCustomizedInstruments(List<InstrumentDef> instruments, SongTables tables)
    {
        lock (_stateLock)
        {
            if (_customizedInstruments.Count == 0)
                return;
            foreach (var (id, cust) in _customizedInstruments.OrderBy(kv => kv.Key))
            {
                var clone = cust.Clone();
                int idx = instruments.FindIndex(i => i.Id == id);
                if (_customWavetables.TryGetValue(id, out var wt) && wt.Count > 0)
                {
                    bool alreadyPresent = false;
                    int basePtr = idx >= 0 && instruments[idx].WtPtr > 0 ? instruments[idx].WtPtr : clone.WtPtr;
                    if (basePtr > 0)
                    {
                        int baseIdx = basePtr - 1;
                        if (baseIdx + wt.Count <= tables.WtL.Count && baseIdx + wt.Count <= tables.WtR.Count)
                        {
                            alreadyPresent = true;
                            for (int wi = 0; wi < wt.Count; wi++)
                            {
                                var (w, n) = wt[wi];
                                byte expectedNr = w == Gt2Constants.TableEndJump && n > 0
                                    ? (byte)Math.Clamp(basePtr + n - 1, 1, Gt2Constants.MaxTableRows)
                                    : n;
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
                    else if (tables.WtL.Count + wt.Count <= Gt2Constants.MaxTableRows)
                    {
                        int startPtr = tables.WtL.Count + 1;
                        foreach (var (w, n) in wt)
                        {
                            byte nr = w == Gt2Constants.TableEndJump && n > 0
                                ? (byte)Math.Clamp(startPtr + n - 1, 1, Gt2Constants.MaxTableRows)
                                : n;
                            tables.WtL.Add(w);
                            tables.WtR.Add(nr);
                        }
                        clone.WtPtr = startPtr;
                    }
                }
                if (idx >= 0)
                    instruments[idx] = clone;
                else
                    instruments.Add(clone);
            }
            instruments.Sort((a, b) => a.Id.CompareTo(b.Id));
        }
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
                    .Where(ins => _manualAllowedIds.Contains(ins.Id))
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
                if (!_instrumentBaselines.ContainsKey(ins.Id))
                    RecordBaselineLocked(ins, "autotune", _customRegressionInfo.GetValueOrDefault(ins.Id), overwrite: false);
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
        LastTrackerSnapshot = PreviewTrackerSnapshot.Build(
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
        var (_, _, timeline) = BuildSidPreviewEvents(opts, prep, activeVoices: null);
        LastSidPreviewChipCount = 0;
        lock (_stateLock)
        {
            if (_stateEpoch == prep.StateEpoch)
                LastPreviewTimeline = timeline;
        }
    }

    private static (List<NativeSidPreviewNote> Notes, List<byte> Voices, List<PreviewNoteEvent> Timeline)
        BuildSidPreviewEvents(
            ConversionOptions opts,
            PreparedSidAllocation prep,
            IReadOnlySet<int>? activeVoices)
    {
        var alloc = prep.Alloc;
        double secPerRow = prep.SecPerRow;
        int totalVoices = prep.NumSids * 3;
        Dictionary<int, NativeSidGenome> customGenomesSnap;
        Dictionary<int, List<(byte Wave, byte Note)>> customWavetablesSnap;
        Dictionary<int, NativeFilterSpec> customFiltersSnap;
        lock (_stateLock)
        {
            customGenomesSnap = new Dictionary<int, NativeSidGenome>(_customGenomes);
            customWavetablesSnap = _customWavetables.ToDictionary(kv => kv.Key, kv => kv.Value.ToList());
            customFiltersSnap = new Dictionary<int, NativeFilterSpec>(_customFilters);
        }
        var sounding = alloc.SoundingEvents ?? [];
        var previewNotes = new List<NativeSidPreviewNote>(sounding.Count);
        var voiceIndices = new List<byte>(sounding.Count);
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
            var genome = BuildGenomeFromInstrumentLocked(ins, alloc.Tables, durRows, customGenomesSnap, customWavetablesSnap);
            var hasFilt = customFiltersSnap.TryGetValue(ins.Id, out var custFilt) && custFilt.FiltEnabled != 0;
            double startSec = RowTimeAt(prep.RowTimesSec, ev.R0, secPerRow);
            double endSec = RowTimeAt(prep.RowTimesSec, ev.R0 + durRows, secPerRow);
            double durSec = Math.Max(0.03, endSec - startSec);
            int effectivePitch = ev.Pitch;
            if (ev.Ch < alloc.ChRows.Length && ev.R0 < alloc.ChRows[ev.Ch].Length)
            {
                byte rowNote = alloc.ChRows[ev.Ch][ev.R0].Note;
                if (rowNote >= Gt2Constants.NoteMin && rowNote <= Gt2Constants.NoteMax)
                    effectivePitch = (rowNote - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset;
            }
            int clampedPitch = Math.Clamp(effectivePitch, 12, 108);
            byte waveMask = genome.WtWave[0];
            emittedStarts.Add((ev.Ch, ev.R0));
            previewNotes.Add(new NativeSidPreviewNote
            {
                StartSec = (float)startSec,
                DurSec = (float)durSec,
                Pitch = clampedPitch,
                DynVal = (float)Math.Clamp(ev.Dyn, 0.1, 1.0),
                Genome = genome,
                Filter = hasFilt ? custFilt : default,
                HasFilter = hasFilt ? (byte)1 : (byte)0,
            });
            voiceIndices.Add((byte)ev.Ch);
            timeline.Add(new PreviewNoteEvent(startSec, startSec + durSec, ev.Ch, clampedPitch, waveMask, ev.Prog, ins.Id, ins.Name, IsPhysicallyInaudibleModulator(ins, waveMask)));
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
                if (rowInstId == 0)
                    continue;
                if (emittedStarts.Contains((ch, r)))
                    continue;

                var ins = alloc.Instruments.FirstOrDefault(x => x.Id == rowInstId);
                if (ins is null)
                    continue;

                bool isPercInst = ins.IsAutotunedPerc || GmPrograms.PercussionTransientInsts.Contains(ins.Id) || ins.BaseS == 0;
                int maxSpan = isPercInst ? 4 : 16;
                int endR = r + 1;
                while (endR < rows.Length && endR - r < maxSpan)
                {
                    byte nextN = rows[endR].Note;
                    if (nextN != Gt2Constants.NoteRest)
                        break;
                    endR++;
                }

                int durRows = Math.Max(1, endR - r);
                var genome = BuildGenomeFromInstrumentLocked(ins, alloc.Tables, durRows, customGenomesSnap, customWavetablesSnap);
                var hasFilt = customFiltersSnap.TryGetValue(ins.Id, out var custFilt) && custFilt.FiltEnabled != 0;
                double startSec = RowTimeAt(prep.RowTimesSec, r, secPerRow);
                double endSec = RowTimeAt(prep.RowTimesSec, r + durRows, secPerRow);
                double durSec = Math.Max(0.03, endSec - startSec);
                int clampedPitch = Math.Clamp((row.Note - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset, 12, 108);
                double dyn = 0.85;
                if (row.Cmd == Gt2Constants.CmdSetSr && ins.BaseS > 0)
                    dyn = Math.Clamp(((row.Data >> 4) & 0x0F) / (double)ins.BaseS, 0.20, 1.0);
                byte waveMask = genome.WtWave[0];

                previewNotes.Add(new NativeSidPreviewNote
                {
                    StartSec = (float)startSec,
                    DurSec = (float)durSec,
                    Pitch = clampedPitch,
                    DynVal = (float)dyn,
                    Genome = genome,
                    Filter = hasFilt ? custFilt : default,
                    HasFilter = hasFilt ? (byte)1 : (byte)0,
                });
                voiceIndices.Add((byte)ch);
                timeline.Add(new PreviewNoteEvent(startSec, startSec + durSec, ch, clampedPitch, waveMask, isPercInst ? 47 : 0, ins.Id, ins.Name, IsPhysicallyInaudibleModulator(ins, waveMask)));
            }
        }

        timeline.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
        return (previewNotes, voiceIndices, timeline);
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
        int ms = prep.Ms;
        var (previewNotes, voiceIndices, timeline) = BuildSidPreviewEvents(opts, prep, activeVoices);

        LastSidPreviewChipCount = 0;
        lock (_stateLock)
        {
            if (_stateEpoch == prep.StateEpoch)
                LastPreviewTimeline = timeline;
        }
        if (previewNotes.Count == 0)
        {
            NativeDsp.chipforge_audio_stop();
            return (0, totalVoices);
        }

        var arr = previewNotes.ToArray();
        var vArr = voiceIndices.ToArray();
        byte is6581 = opts.SidModel == SidChipModel.Mos6581 ? (byte)1 : (byte)0;
        byte stereoMode = numSids >= 2 ? (byte)Math.Clamp(opts.ViceStereoPreviewMode, 0, 2) : (byte)0;
        SetViceStereoMode(stereoMode);
        fixed (NativeSidPreviewNote* pNotes = arr)
        fixed (byte* pVoices = vArr)
        {
            try
            {
                ulong frames = (ulong)NativeDsp.chipforge_audio_load_sid_preview_voices_progressive(
                    pNotes, pVoices, (nuint)arr.Length, DefaultSampleRate, is6581, ms);
                return (frames, totalVoices);
            }
            catch (EntryPointNotFoundException)
            {
                try
                {
                    ulong frames = (ulong)NativeDsp.chipforge_audio_load_sid_preview_voices(
                        pNotes, pVoices, (nuint)arr.Length, DefaultSampleRate, is6581, ms);
                    return (frames, totalVoices);
                }
                catch (EntryPointNotFoundException)
                {
                    ulong frames = (ulong)NativeDsp.chipforge_audio_load_sid_preview(
                        pNotes, (nuint)arr.Length, DefaultSampleRate, is6581, ms);
                    return (frames, totalVoices);
                }
            }
        }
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
        ApplyCustomizedInstruments(prep.Alloc.Instruments, prep.Alloc.Tables);
        TrackerCellOverride.ApplyTo(prep.Alloc.ChRows, opts.TrackerOverrides);
        if (opts.TrackerOverrides is { Count: > 0 })
        {
            prep = prep with
            {
                RowTimesSec = ComputeSidAllocationRowTimes(prep.Alloc.ChRows, prep.Alloc.Tables, prep.TotRows, prep.Ms, opts.VideoStandard, prep.SecPerRow)
            };
        }
        var (previewNotes, voiceIndices, timeline) = BuildSidPreviewEvents(opts, prep, activeVoices);
        LastSidPreviewChipCount = 0;
        lock (_stateLock)
        {
            if (_stateEpoch == capturedEpoch)
                LastPreviewTimeline = timeline;
        }
        if (previewNotes.Count == 0)
        {
            NativeDsp.chipforge_audio_stop();
            return 0;
        }

        var arr = previewNotes.ToArray();
        var vArr = voiceIndices.ToArray();
        byte is6581 = opts.SidModel == SidChipModel.Mos6581 ? (byte)1 : (byte)0;
        byte stereoMode = prep.NumSids >= 2 ? (byte)Math.Clamp(opts.ViceStereoPreviewMode, 0, 2) : (byte)0;
        SetViceStereoMode(stereoMode);
        fixed (NativeSidPreviewNote* pNotes = arr)
        fixed (byte* pVoices = vArr)
        {
            return (ulong)NativeDsp.chipforge_audio_load_sid_preview_voices_progressive(
                pNotes, pVoices, (nuint)arr.Length, DefaultSampleRate, is6581, prep.Ms);
        }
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
        string sidModelStr = chipModels[0];

        List<InstrumentDef> instruments;
        SongTables tables;
        int totalRows;
        double secPerRow;
        int barRows;
        int beatRows = Math.Clamp(spec.RowsPerBeat, 2, 8);
        TrackerRow[][] chRows;

        int initialTempoTicks = 6;
        bool isImportedSng = !string.IsNullOrWhiteSpace(spec.ImportedSngPath) && File.Exists(spec.ImportedSngPath);
        if (isImportedSng)
        {
            var sng = SngReader.ReadFile(spec.ImportedSngPath!, ms, spec.ImportedSngSubtuneIndex);
            numSids = Math.Clamp(sng.NumSids, 1, 3);
            totalVoices = numSids * 3;
            instruments = sng.Instruments;
            tables = sng.Tables;
            totalRows = Math.Max(sng.TotalRows, spec.TotalRows);
            secPerRow = sng.SecPerRow;
            barRows = sng.BarRows;
            initialTempoTicks = sng.InitialTempoTicks;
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
            totalRows = spec.TotalRows;
            secPerRow = spec.SecPerRow;
            barRows = spec.BarRows;
            chRows = new TrackerRow[totalVoices][];
            for (int ch = 0; ch < totalVoices; ch++)
            {
                var col = new TrackerRow[totalRows];
                for (int r = 0; r < totalRows; r++)
                    col[r] = new TrackerRow { Note = Gt2Constants.NoteRest };
                chRows[ch] = col;
            }
        }
        TrackerCellOverride.ApplyTo(chRows, opts.TrackerOverrides);
        ApplyCustomizedInstruments(instruments, tables);

        Dictionary<int, NativeSidGenome> customGenomesSnap;
        Dictionary<int, List<(byte Wave, byte Note)>> customWavetablesSnap;
        Dictionary<int, NativeFilterSpec> customFiltersSnap;
        lock (_stateLock)
        {
            if (_manualInstrumentMode)
                instruments = instruments.Where(ins => _manualAllowedIds.Contains(ins.Id)).ToList();
            LastSidInstruments = instruments;
            _lastTables = tables;
            foreach (var ins in instruments)
                RecordBaselineLocked(ins, "standalone", null, overwrite: false);
            customGenomesSnap = new Dictionary<int, NativeSidGenome>(_customGenomes);
            customWavetablesSnap = _customWavetables.ToDictionary(kv => kv.Key, kv => kv.Value.ToList());
            customFiltersSnap = new Dictionary<int, NativeFilterSpec>(_customFilters);
        }
        double frameHz = opts.VideoStandard == VideoStandard.Ntsc ? 60.0 : 50.0;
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
        LastTrackerSnapshot = PreviewTrackerSnapshot.Build(
            chRows, totalRows, avgSecPerRow, barRows, beatRows, totalRows, 1,
            spec.TsNum, spec.TsDen, numSids, chipModelEnums, instruments, tables, effectivePatternLen, rowTimes, opts.ChannelPatternLens);

        var previewNotes = new List<NativeSidPreviewNote>();
        var voiceIndices = new List<byte>();
        var timeline = new List<PreviewNoteEvent>();

        // Precompute global Master Volume contour (CmdSetMasterVol = 0x0D, 0..15) per row
        var masterVolByRow = new byte[Math.Max(1, totalRows)];
        byte curMasterVol = 15;
        for (int r = 0; r < totalRows; r++)
        {
            for (int c = 0; c < totalVoices; c++)
            {
                if (r < chRows[c].Length && chRows[c][r].Cmd == Gt2Constants.CmdSetMasterVol)
                    curMasterVol = (byte)(chRows[c][r].Data & 0x0F);
            }
            masterVolByRow[r] = curMasterVol;
        }

        for (int ch = 0; ch < totalVoices; ch++)
        {
            if (activeVoices is not null && !activeVoices.Contains(ch))
                continue;
            var col = chRows[ch];
            int activeInst = 1;
            for (int r = 0; r < totalRows; r++)
            {
                var row = col[r];
                if (row.Inst > 0) activeInst = row.Inst;
                if (row.Note < Gt2Constants.NoteMin || row.Note > Gt2Constants.NoteMax)
                    continue;

                var ins = instruments.FirstOrDefault(x => x.Id == activeInst) ?? instruments.FirstOrDefault();
                if (ins is null) continue;

                int endR = r + 1;
                while (endR < totalRows && col[endR].Note == Gt2Constants.NoteRest)
                    endR++;
                int durRows = Math.Max(1, endR - r);
                var genome = BuildGenomeFromInstrumentLocked(ins, tables, durRows, customGenomesSnap, customWavetablesSnap);
                // Honor per-note AD (0x05) and SR (0x06) dynamics commands from .sng
                if (row.Cmd == Gt2Constants.CmdSetAd)
                    genome.Ad = row.Data;
                else if (row.Cmd == Gt2Constants.CmdSetSr)
                    genome.Sr = row.Data;

                var hasFilt = customFiltersSnap.TryGetValue(ins.Id, out var custFilt) && custFilt.FiltEnabled != 0;
                double startSec = rowTimes[r];
                double endSec = rowTimes[Math.Min(endR, totalRows)];
                double durSec = Math.Max(0.03, endSec - startSec);
                int clampedPitch = Math.Clamp((row.Note - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset, 12, 108);
                byte waveMask = genome.WtWave[0];
                float mVolScale = masterVolByRow[r] / 15.0f;

                previewNotes.Add(new NativeSidPreviewNote
                {
                    StartSec = (float)startSec,
                    DurSec = (float)durSec,
                    Pitch = clampedPitch,
                    DynVal = 0.85f * mVolScale,
                    Genome = genome,
                    Filter = hasFilt ? custFilt : default,
                    HasFilter = hasFilt ? (byte)1 : (byte)0,
                });
                voiceIndices.Add((byte)ch);
                timeline.Add(new PreviewNoteEvent(startSec, startSec + durSec, ch, clampedPitch, waveMask, 0, ins.Id, ins.Name, IsPhysicallyInaudibleModulator(ins, waveMask)));
            }
        }

        timeline.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
        LastSidPreviewChipCount = 0;
        LastPreviewTimeline = timeline;
        if (previewNotes.Count == 0)
        {
            NativeDsp.chipforge_audio_stop();
            return (0, totalVoices);
        }

        var arr = previewNotes.ToArray();
        var vArr = voiceIndices.ToArray();
        byte is6581 = opts.SidModel == SidChipModel.Mos6581 ? (byte)1 : (byte)0;
        byte stereoMode = numSids >= 2 ? (byte)Math.Clamp(opts.ViceStereoPreviewMode, 0, 2) : (byte)0;
        SetViceStereoMode(stereoMode);
        fixed (NativeSidPreviewNote* pNotes = arr)
        fixed (byte* pVoices = vArr)
        {
            try
            {
                ulong frames = (ulong)NativeDsp.chipforge_audio_load_sid_preview_voices_progressive(
                    pNotes, pVoices, (nuint)arr.Length, DefaultSampleRate, is6581, ms);
                return (frames, totalVoices);
            }
            catch (EntryPointNotFoundException)
            {
                try
                {
                    ulong frames = (ulong)NativeDsp.chipforge_audio_load_sid_preview_voices(
                        pNotes, pVoices, (nuint)arr.Length, DefaultSampleRate, is6581, ms);
                    return (frames, totalVoices);
                }
                catch (EntryPointNotFoundException)
                {
                    ulong frames = (ulong)NativeDsp.chipforge_audio_load_sid_preview(
                        pNotes, (nuint)arr.Length, DefaultSampleRate, is6581, ms);
                    return (frames, totalVoices);
                }
            }
        }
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

    private static bool IsPhysicallyInaudibleModulator(InstrumentDef ins, byte waveMask) =>
        ins.IsRingmodModulator
        || (ins.Ad == 0 && ins.Sr == 0 && (waveMask & Gt2Constants.WaveGate) == 0 && (ins.FirstWave & Gt2Constants.WaveGate) == 0);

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

    public static void AuditionSidInstrument(InstrumentDef ins, int pitch = 60, bool is6581 = false, int multispeed = 1, float gateSec = 0.0f) =>
        AuditionSidInstrumentLayers([(ins, 0.0f, (byte)15)], pitch, is6581, multispeed, gateSec);

    internal static NativeSidPreviewNote[] BuildLiveAuditionNotes(
        IReadOnlyList<(InstrumentDef Inst, float DetuneCents, byte LayerVol)> layers,
        int pitch,
        int multispeed,
        float gateSec)
    {
        if (layers.Count == 0)
            return [];

        int keyPitch = Math.Clamp(pitch, 24, 96);
        var notes = new NativeSidPreviewNote[layers.Count];
        lock (_stateLock)
        {
            var tables = _lastTables ?? new SongTables();
            for (int i = 0; i < layers.Count; i++)
            {
                var (ins, detuneCents, layerVol) = layers[i];
                var genome = BuildGenomeFromInstrumentLocked(ins, tables, 12, _customGenomes, _customWavetables);
                bool hasFilt = _customFilters.TryGetValue(ins.Id, out var custFilt) && custFilt.FiltEnabled != 0;
                int transposeSemis = (int)Math.Round(detuneCents / 100.0f);
                int layerPitch = Math.Clamp(keyPitch + transposeSemis, 12, 107);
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
                notes[i] = new NativeSidPreviewNote
                {
                    StartSec = 0.0f,
                    DurSec = gateSec > 0.0f ? gateSec : 1.0f,
                    Pitch = layerPitch,
                    DynVal = dynVal,
                    Genome = genome,
                    Filter = hasFilt ? custFilt : default,
                    HasFilter = hasFilt ? (byte)1 : (byte)0,
                };
            }
        }
        return notes;
    }

    public static void AuditionSidInstrumentLayers(
        IReadOnlyList<(InstrumentDef Ins, float DetuneCents, byte LayerVol)> layers,
        int pitch = 60,
        bool is6581 = false,
        int multispeed = 1,
        float gateSec = 0.0f)
    {
        if (layers.Count == 0)
            return;

        int keyPitch = Math.Clamp(pitch, 24, 96);
        var notes = BuildLiveAuditionNotes(layers, pitch, multispeed, gateSec);

        unsafe
        {
            fixed (NativeSidPreviewNote* pNotes = notes)
            {
                NativeDsp.chipforge_audio_live_notes_on(
                    pNotes,
                    (nuint)notes.Length,
                    keyPitch,
                    is6581 ? (byte)1 : (byte)0,
                    multispeed,
                    Math.Max(0.0f, gateSec));
            }
        }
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
            _customGenomes.Clear();
            _customFilters.Clear();
            _customRegressionInfo.Clear();
            _variantRules.Clear();
            _customizedInstruments.Clear();
            _instrumentBaselines.Clear();
            _instrumentProvenance.Clear();
            _manualAllowedIds.Clear();
            _manualInstrumentMode = false;
            _suppressAutoAllocation = false;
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
            _customWavetables[ins.Id] = [.. steps];
            _customizedInstruments[ins.Id] = ins.Clone();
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
            var steps = new List<(int, byte, byte)>();
            if (tables is null || ins.WtPtr <= 0)
                return steps;
            int idx = ins.WtPtr - 1;
            int step = 1;
            while (idx < tables.WtL.Count && step <= 32)
            {
                byte w = tables.WtL[idx];
                byte n = idx < tables.WtR.Count ? tables.WtR[idx] : (byte)0;
                steps.Add((step, w, n));
                if (w == 0xFF)
                    break;
                idx++;
                step++;
            }
            return steps;
        }
    }

    public static InstrumentDef CreateCustomInstrument(string name = "Custom SID")
    {
        InstrumentDef ins;
        lock (_stateLock)
        {
            EnterManualModeLocked();
            int nextId = LastSidInstruments.Count > 0 ? LastSidInstruments.Max(i => i.Id) + 1 : 1;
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
                return BuildGenomeFromInstrumentLocked(ins, _lastTables, 12, _customGenomes, _customWavetables);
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
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
        InstrumentsCustomized?.Invoke();
    }

    public static NativeFilterSpec GetInstrumentFilter(int instId)
    {
        lock (_stateLock)
            return _customFilters.TryGetValue(instId, out var f)
                ? f
                : new NativeFilterSpec { FiltEnabled = 0, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x80, FiltRes = 0, FiltVoiceMask = 0x07 };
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
            _lastPreparedAlloc = null;
            _lastPreparedStructKey = null;
            _stateEpoch++;
        }
        InstrumentsCustomized?.Invoke();
    }

    public static InstrumentDef BuildInstrumentFromSf2Progs(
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
            EnterManualModeLocked();
            int nextId = LastSidInstruments.Count > 0 ? LastSidInstruments.Max(i => i.Id) + 1 : 1;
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
                            if (r >= ins.PtPtr && r < ins.PtPtr + count)
                                jumpOffset = r - ins.PtPtr;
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
            EnterManualModeLocked();
            var list = LastSidInstruments.ToList();
            var src = list.FirstOrDefault(i => i.Id == sourceInstId);
            if (src is null) return null;
            int newId = list.Count > 0 ? list.Max(i => i.Id) + 1 : 1;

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
                PtPtr = g.PtInit > 0 ? 1 : 0,
                FtPtr = f.FiltEnabled != 0 ? 1 : 0,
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
            _customGenomes[def.Id] = g;
            _customFilters[def.Id] = f;
            _customRegressionInfo[def.Id] = regInfo;
            return def;
        }

        InstrumentDef ins;
        lock (_stateLock)
        {
            EnterManualModeLocked();
            var list = LastSidInstruments.ToList();
            int existingIdx = replaceInstrumentId is { } rid
                ? list.FindIndex(i => i.Id == rid)
                : -1;
            int id = existingIdx >= 0
                ? list[existingIdx].Id
                : (list.Count > 0 ? list.Max(i => i.Id) + 1 : 1);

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
        _customGenomes.Remove(id);
        _customFilters.Remove(id);
        _customRegressionInfo.Remove(id);
        _variantRules.Remove(id);
    }

    private static ProjectInstrumentSnapshot CaptureSnapshotLocked(InstrumentDef ins)
    {
        var tables = _lastTables ?? new SongTables();
        List<SidFont.SidFontWtRow> wtRows;
        if (_customWavetables.TryGetValue(ins.Id, out var cwt))
        {
            wtRows = cwt.Select(s => new SidFont.SidFontWtRow(s.Wave, s.Note)).ToList();
        }
        else if (ins.WtPtr > 0)
        {
            wtRows = [];
            int idx = ins.WtPtr - 1;
            int step = 0;
            while (idx < tables.WtL.Count && step < 32)
            {
                byte w = tables.WtL[idx];
                byte n = idx < tables.WtR.Count ? tables.WtR[idx] : (byte)0;
                if (w == 0xFF)
                {
                    byte loopRel = n > 0
                        ? (byte)Math.Clamp(n - ins.WtPtr + 1, 1, Math.Max(1, wtRows.Count))
                        : (byte)0;
                    wtRows.Add(new SidFont.SidFontWtRow(0xFF, loopRel));
                    break;
                }
                wtRows.Add(new SidFont.SidFontWtRow(w, n));
                idx++;
                step++;
            }
        }
        else
        {
            wtRows = [];
        }

        var g = BuildGenomeFromInstrumentLocked(ins, tables, 12, _customGenomes, _customWavetables);
        var f = _customFilters.TryGetValue(ins.Id, out var cf) ? cf : default;
        return new ProjectInstrumentSnapshot
        {
            Def = ins.Clone(),
            Wavetable = wtRows,
            Genome = SidFont.SidFontGenomeData.FromNative(in g),
            Filter = SidFont.SidFontFilterData.FromNative(in f),
        };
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
                _customWavetables[restored.Id] = baseline.Wavetable.Select(r => (r.Wave, r.Note)).ToList();
            else
                _customWavetables.Remove(restored.Id);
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
            };
        }
    }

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
            _customGenomes.Clear();
            _customFilters.Clear();
            _customRegressionInfo.Clear();
            _variantRules.Clear();
            _manualAllowedIds.Clear();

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
                if (eff.Wavetable.Count > 0)
                    _customWavetables[def.Id] = eff.Wavetable.Select(r => (r.Wave, r.Note)).ToList();
                _customGenomes[def.Id] = eff.Genome.ToNative();
                if (eff.Filter.Enabled != 0)
                    _customFilters[def.Id] = eff.Filter.ToNative();
                if (!string.IsNullOrWhiteSpace(entry.Provenance?.Info))
                    _customRegressionInfo[def.Id] = entry.Provenance.Info;
            }

            LastSidInstruments = list;
            LastPreviewTimeline = [];
            LastTimelineMeta = null;
            LastTrackerSnapshot = null;
            _lastTables = null;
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
            &note, 1, DefaultSampleRate);
        NativeDsp.chipforge_audio_play();
    }

    private static NativeSidGenome BuildGenomeFromInstrument(InstrumentDef ins, SongTables tables, int durRows)
    {
        lock (_stateLock)
            return BuildGenomeFromInstrumentLocked(ins, tables, durRows, _customGenomes, _customWavetables);
    }

    private static NativeSidGenome BuildGenomeFromInstrumentLocked(
        InstrumentDef ins,
        SongTables tables,
        int durRows,
        IReadOnlyDictionary<int, NativeSidGenome> customGenomes,
        IReadOnlyDictionary<int, List<(byte Wave, byte Note)>> customWavetables)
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
                int pIdx = ins.PtPtr - 1;
                byte pL = tables.PtL[pIdx];
                byte pR = tables.PtR[pIdx];
                if (pL >= 0x80 && pL != 0xFF)
                {
                    g.PtInit = (ushort)(((pL & 0x0F) << 8) | pR);
                    // Read following PWM LFO step if present (GT2 pulse table: (ticks < 0x80, signed speed))
                    if (pIdx + 1 < tables.PtL.Count && pIdx + 1 < tables.PtR.Count)
                    {
                        byte l1 = tables.PtL[pIdx + 1];
                        byte r1 = tables.PtR[pIdx + 1];
                        if (l1 > 0 && l1 < 0x80)
                        {
                            g.PtLfoTicks = l1;
                            g.PtLfoSpeed = r1 < 0x80 ? r1 : (byte)(256 - r1);
                        }
                    }
                }
            }
            if (ins.StPtr > 0 && ins.StPtr <= tables.StL.Count && ins.StPtr <= tables.StR.Count)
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

        int wtCount = 0;
        if (customWavetables.TryGetValue(ins.Id, out var customWt))
        {
            for (int i = 0; i < customWt.Count && wtCount < 16; i++)
            {
                var (w, n) = customWt[i];
                if (w == 0xFF)
                {
                    g.WtLoop = (sbyte)(n > 0 ? Math.Min(wtCount - 1, n - 1) : -1);
                    break;
                }
                g.WtWave[wtCount] = w;
                g.WtNote[wtCount] = n;
                wtCount++;
            }
        }
        else if (ins.WtPtr > 0)
        {
            int idx = ins.WtPtr - 1;
            while (idx < tables.WtL.Count && wtCount < 16)
            {
                byte w = tables.WtL[idx];
                byte n = idx < tables.WtR.Count ? tables.WtR[idx] : (byte)0;
                if (w == 0xFF)
                {
                    g.WtLoop = (sbyte)(n > 0 ? Math.Min(wtCount - 1, Math.Max(0, n - ins.WtPtr)) : -1);
                    break;
                }
                g.WtWave[wtCount] = w;
                g.WtNote[wtCount] = n;
                wtCount++;
                idx++;
            }
        }
        g.WtLen = (byte)Math.Max(1, wtCount);
        if (wtCount == 0)
        {
            g.WtWave[0] = 0x21;
            g.WtNote[0] = 0x00;
            g.WtLoop = -1;
        }
        return g;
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
}
