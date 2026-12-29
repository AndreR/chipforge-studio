using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core;
using ChipForge.Gui.Controls;
using ChipForge.Gui.Services;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

/// <summary>
/// ViewModel for the hybrid FL-Studio-inspired Timeline (Playlist + Clip Inspector + Collapsible Piano Roll).
/// Operates live on <see cref="ProjectSession.StrophePlan"/> via <see cref="BarOverride"/> entries.
/// </summary>
public sealed partial class TimelineViewModel : ObservableObject
{
    private readonly ProjectSession _session;
    private readonly PreviewController _preview;
    private bool _syncingInspector;
    private bool _pendingPreviewRender;
    private bool _previewRenderLoopActive;

    public TimelineViewModel(ProjectSession session, PreviewController preview)
    {
        _session = session;
        _preview = preview;
        _session.StrophePlanReplaced += Rebuild;
        _session.TracksChanged += Rebuild;
        _session.OptionsChanged += OnSessionOptionsChanged;
        _session.TrackerStateRestored += OnTrackerStateRestored;
        _preview.SidInstrumentsRefreshed += OnPreviewRefreshed;
        var weakThis = new WeakReference<TimelineViewModel>(this);
        PropertyChangedEventHandler? locHandler = null;
        locHandler = (s, e) =>
        {
            if (weakThis.TryGetTarget(out var target))
                target.OnLocaleChanged(s, e);
            else
                Loc.Instance.PropertyChanged -= locHandler;
        };
        Loc.Instance.PropertyChanged += locHandler;
        Rebuild();
    }

    private void OnLocaleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or "Item[]"))
            return;
        int savedVoiceFilter = VoiceFilterIndex;
        int savedAutoMode = AutomationMode;
        int savedOctave = ClipOctaveIndex;
        int savedActivity = ClipActivityIndex;
        int savedDynamics = ClipDynamicsIndex;
        int savedOrnament = ClipOrnamentIndex;
        int savedPan = ClipPanIndex;

        _syncingInspector = true;
        try
        {
            OnPropertyChanged(nameof(VoiceFilterItems));
            OnPropertyChanged(nameof(AutomationModeItems));
            OnPropertyChanged(nameof(ClipOctaveItems));
            OnPropertyChanged(nameof(ClipActivityItems));
            OnPropertyChanged(nameof(ClipDynamicsItems));
            OnPropertyChanged(nameof(ClipOrnamentItems));
            OnPropertyChanged(nameof(ClipPanItems));

            VoiceFilterIndex = savedVoiceFilter;
            AutomationMode = savedAutoMode;
            ClipOctaveIndex = savedOctave;
            ClipActivityIndex = savedActivity;
            ClipDynamicsIndex = savedDynamics;
            ClipOrnamentIndex = savedOrnament;
            ClipPanIndex = savedPan;

            OnPropertyChanged(nameof(VoiceFilterIndex));
            OnPropertyChanged(nameof(AutomationMode));
            OnPropertyChanged(nameof(ClipOctaveIndex));
            OnPropertyChanged(nameof(ClipActivityIndex));
            OnPropertyChanged(nameof(ClipDynamicsIndex));
            OnPropertyChanged(nameof(ClipOrnamentIndex));
            OnPropertyChanged(nameof(ClipPanIndex));
        }
        finally
        {
            _syncingInspector = false;
        }

        Rebuild();
    }

    private void OnTrackerStateRestored(TrackerStateSnapshot _) => Rebuild();

    public ProjectSession Session => _session;
    public PreviewController Preview => _preview;

    private readonly record struct LaneKey(bool IsLead, int? SourceTrackIndex, string RoleId, int Occurrence);
    private List<LaneKey> _laneKeys = [];
    private List<StropheAccompanimentSlot?> _laneTemplates = [];

    public IReadOnlyList<PlaylistLaneInfo> Lanes { get; private set; } = [];
    public PreviewTimelineMeta Meta { get; private set; } = new(8, 1, 8, 16.0, 2.0, 4, 4);

    public event Action? DataChanged;
    public event Action<int, TrackerOrderEntry>? OpenPatternInTrackerRequested;

    [ObservableProperty] private PlaylistSelection? _selection;
    [ObservableProperty] private bool _showGt2Patterns;
    [ObservableProperty] private bool _isPianoRollEditMode;
    [ObservableProperty] private bool _showPianoRoll = true;
    [ObservableProperty] private bool _pianoRollMaximized;
    [ObservableProperty] private bool _showGhostNotes = true;
    [ObservableProperty] private bool _showAutomationLane;
    [ObservableProperty] private int _automationMode; // 0 = Dynamik (SR), 1 = Filter (Axx)
    [ObservableProperty] private bool _followPlayhead = true;
    [ObservableProperty] private double _barWidth = 52.0;
    [ObservableProperty] private double _noteHeight = 11.0;
    [ObservableProperty] private int _voiceFilterIndex; // 0 = All, 1 = Selected Lane, 2..10 = V1..V9

    // Clip Inspector properties
    [ObservableProperty] private bool _hasSelection;
    [ObservableProperty] private string _selectionHeader = "";
    [ObservableProperty] private bool _isSelectedSynthSlot;
    [ObservableProperty] private bool _clipMuted;
    [ObservableProperty] private int _clipInstrumentIndex; // 0 = Inherit (Strophe), 1.. = SID inst
    [ObservableProperty] private int _clipOctaveIndex;     // 0 = Inherit, 1=-2, 2=-1, 3=0, 4=+1, 5=+2
    [ObservableProperty] private int _clipActivityIndex;   // 0 = Inherit, 1=Sparsam, 2=Ruhig, 3=Normal, 4=Bewegt, 5=Lebendig
    [ObservableProperty] private int _clipDynamicsIndex;   // 0 = Inherit, 1=60%, 2=75%, 3=90%, 4=100%, 5=115%, 6=125%
    [ObservableProperty] private int _clipOrnamentIndex;   // 0 = Inherit, 1=Aus, 2=I, 3=II, 4=III
    [ObservableProperty] private int _clipPanIndex;        // 0 = Inherit, 1=Auto, 2=L, 3=C, 4=R
    [ObservableProperty] private bool _hasSelectionOverrides;

    public List<string> ClipInstrumentItems { get; private set; } = [Loc.Instance["TimelineInheritStropheLong"]];
    public IReadOnlyList<string> ClipOctaveItems => [Loc.Instance["TimelineInheritStrophe"], "-2 Oct", "-1 Oct", "±0 Oct", "+1 Oct", "+2 Oct"];
    public IReadOnlyList<string> ClipActivityItems => [
        Loc.Instance["TimelineInheritStrophe"],
        Loc.Instance["ActSparse"],
        Loc.Instance["ActCalm"],
        Loc.Instance["ActNormal"],
        Loc.Instance["ActLively"],
        Loc.Instance["ActBusy"]
    ];
    public IReadOnlyList<string> ClipDynamicsItems => [Loc.Instance["TimelineInheritStrophe"], "60 %", "75 %", "90 %", "100 %", "115 %", "125 %"];
    public IReadOnlyList<string> ClipOrnamentItems => [
        Loc.Instance["TimelineInheritStrophe"],
        Loc.Instance["OrnOff"],
        $"I · {Loc.Instance["OrnSubtle"]}",
        $"II · {Loc.Instance["OrnMedium"]}",
        $"III · {Loc.Instance["OrnRich"]}"
    ];
    public IReadOnlyList<string> ClipPanItems => [Loc.Instance["TimelineInheritStrophe"], "Auto", "L · SID 1", "C · SID 3", "R · SID 2"];
    public IReadOnlyList<string> VoiceFilterItems => [Loc.Instance["TimelineAllVoices"], Loc.Instance["TimelineActiveLane"], "V1", "V2", "V3", "V4", "V5", "V6", "V7", "V8", "V9"];
    public IReadOnlyList<string> AutomationModeItems => [Loc.Instance["TimelineAutoDyn"], "Filter (Axx)"];

    public int EffectiveFocusedVoice
    {
        get
        {
            if (VoiceFilterIndex <= 0) return -1;
            if (VoiceFilterIndex == 1)
            {
                if (Selection is { } sel && sel.LaneIndex >= 0 && sel.LaneIndex < Lanes.Count)
                    return Lanes[sel.LaneIndex].VoiceHint;
                return -1;
            }
            return VoiceFilterIndex - 2; // V1..V9 -> 0..8
        }
    }

    public bool ShowPlaylist => !PianoRollMaximized;
    public bool IsAutomationLaneVisible => ShowPianoRoll && ShowAutomationLane;

    partial void OnPianoRollMaximizedChanged(bool value)
    {
        if (value) ShowPianoRoll = true;
        OnPropertyChanged(nameof(ShowPlaylist));
        DataChanged?.Invoke();
    }

    partial void OnShowPianoRollChanged(bool value)
    {
        if (!value) PianoRollMaximized = false;
        OnPropertyChanged(nameof(IsAutomationLaneVisible));
        DataChanged?.Invoke();
    }

    partial void OnShowAutomationLaneChanged(bool value)
    {
        OnPropertyChanged(nameof(IsAutomationLaneVisible));
        DataChanged?.Invoke();
    }

    partial void OnAutomationModeChanged(int value) => DataChanged?.Invoke();
    partial void OnVoiceFilterIndexChanged(int value) => DataChanged?.Invoke();
    partial void OnShowGhostNotesChanged(bool value) => DataChanged?.Invoke();
    partial void OnBarWidthChanged(double value) => DataChanged?.Invoke();
    partial void OnNoteHeightChanged(double value) => DataChanged?.Invoke();

    private bool IsGt2VoicePlaylist => ShowGt2Patterns || _session.StrophePlan.Count == 0;

    private void OnSessionOptionsChanged()
    {
        if (IsGt2VoicePlaylist)
        {
            Rebuild();
            return;
        }
        RefreshMetaFromCacheOrEstimate();
        DataChanged?.Invoke();
    }

    private void OnPreviewRefreshed() => Rebuild();

    public void RefreshInstrumentItems()
    {
        var list = new List<string> { Loc.Instance["TimelineInheritStropheLong"] };
        foreach (var ins in PreviewAudioService.LastSidInstruments)
            list.Add($"#{ins.Id:D2} {ins.Name}");
        if (list.SequenceEqual(ClipInstrumentItems))
            return;

        _syncingInspector = true;
        try
        {
            ClipInstrumentItems = list;
            OnPropertyChanged(nameof(ClipInstrumentItems));
            SyncInspectorFromSelection();
        }
        finally
        {
            _syncingInspector = false;
        }
    }

    private void RefreshMetaFromCacheOrEstimate()
    {
        int stropheCount = Math.Max(1, _session.StrophePlan.Count);
        if (PreviewAudioService.LastTimelineMeta is { } cached && cached.StropheCount == stropheCount)
        {
            Meta = cached;
            return;
        }
        if (_session.IsStandaloneMode && _session.StandaloneSong is { } spec)
        {
            int bars = Math.Max(1, spec.Bars);
            double beatSec = 60.0 / Math.Clamp(spec.Bpm, 40.0, 240.0);
            double barDurSec = beatSec * Math.Max(1, spec.TsNum) * (4.0 / Math.Max(1, spec.TsDen));
            Meta = new PreviewTimelineMeta(bars, 1, bars, bars * barDurSec, barDurSec, spec.TsNum, spec.TsDen);
            return;
        }
        if (_session.HasMidi)
        {
            try
            {
                var opts = _session.BuildPreviewOptions();
                Meta = PreviewAudioService.EstimateTimelineMeta(opts);
                return;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Timeline] EstimateTimelineMeta failed: {ex.Message}");
            }
        }
        Meta = new PreviewTimelineMeta(8, stropheCount, 8 * stropheCount, 16.0 * stropheCount, 2.0, 4, 4);
    }

    public void Rebuild()
    {
        RefreshInstrumentItems();
        RefreshMetaFromCacheOrEstimate();

        var lanes = new List<PlaylistLaneInfo>();
        var laneKeys = new List<LaneKey>();
        var laneTemplates = new List<StropheAccompanimentSlot?>();

        if (IsGt2VoicePlaylist)
        {
            int totalVoices = PreviewAudioService.LastTrackerSnapshot is { } snap
                ? snap.TotalVoices
                : Math.Clamp(_session.NumSids * 3, 3, 9);
            for (int ch = 0; ch < totalVoices; ch++)
            {
                int chip = (ch / 3) + 1;
                int vInChip = (ch % 3) + 1;
                var col = Catalog.TraceColor(ch);
                lanes.Add(new PlaylistLaneInfo(
                    ch,
                    $"SID {chip} · V{vInChip}",
                    $"V{ch + 1}",
                    new SolidColorBrush(col),
                    col,
                    IsLead: ch == 0,
                    SourceTrackIndex: null,
                    VoiceHint: ch));
                laneKeys.Add(new LaneKey(ch == 0, null, $"v{ch}", 0));
                laneTemplates.Add(null);
            }
        }
        else if (_session.StrophePlan.Count > 0)
        {
            // Lane 0: Lead
            string leadTitle = Loc.Instance["LeadMelody"];
            Color leadColor = Catalog.TraceColor(0);
            var activeTracks = _session.TrackSummaries
                .Select((s, pos) => (Summary: s, Pos: pos, Override: _session.TrackOverrides.FirstOrDefault(o => o.TrackIndex == s.TrackIndex)))
                .Where(x => x.Override is null || x.Override.Enabled)
                .ToList();
            if (activeTracks.Count > 0)
            {
                int maxLen = activeTracks.Max(x => x.Summary.NoteCount);
                var lead = activeTracks.MaxBy(x =>
                    (x.Override?.Role == TrackRoleOverride.Lead ? 100.0 : 0.0)
                    + x.Summary.AvgPitch
                    + (x.Summary.NoteCount >= 0.4 * maxLen ? 12.0 : -24.0));
                int prog = lead.Override?.ProgramOverride ?? lead.Summary.DefaultProgram;
                leadTitle = $"{Loc.Instance["ColTrack"]} {lead.Summary.TrackIndex} · {Catalog.GmShortName(prog)}";
                leadColor = Catalog.TraceColor(lead.Pos);
            }
            lanes.Add(new PlaylistLaneInfo(0, leadTitle, "Lead", new SolidColorBrush(leadColor), leadColor, IsLead: true, SourceTrackIndex: null, VoiceHint: 0));
            laneKeys.Add(new LaneKey(true, null, "lead", 0));
            laneTemplates.Add(null);

            // Union of all slots across ALL strophes (original MIDI tracks first, then generated roles)
            var discovered = new List<(LaneKey Key, StropheAccompanimentSlot Template)>();
            var seenKeys = new HashSet<LaneKey>();

            foreach (var strophe in _session.StrophePlan)
            {
                var occByTrk = new Dictionary<int, int>();
                var occByRole = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var slot in strophe.AccompanimentSlots)
                {
                    LaneKey key;
                    if (slot.SourceTrackIndex is { } trkIdx)
                    {
                        int occ = occByTrk.GetValueOrDefault(trkIdx, 0);
                        occByTrk[trkIdx] = occ + 1;
                        key = new LaneKey(false, trkIdx, "midi", occ);
                    }
                    else
                    {
                        string role = (slot.RoleId ?? "bordun").ToLowerInvariant();
                        int occ = occByRole.GetValueOrDefault(role, 0);
                        occByRole[role] = occ + 1;
                        key = new LaneKey(false, null, role, occ);
                    }

                    if (seenKeys.Add(key))
                        discovered.Add((key, slot));
                }
            }

            // Sort: original MIDI tracks first (by track index), then generated roles in discovery order
            var ordered = discovered
                .OrderBy(x => x.Key.SourceTrackIndex.HasValue ? 0 : 1)
                .ThenBy(x => x.Key.SourceTrackIndex ?? int.MaxValue)
                .ToList();

            int laneIdx = 1;
            int bassCount = 0;
            int percCount = 0;
            foreach (var (key, slot) in ordered)
            {
                if (key.SourceTrackIndex is { } trkIdx)
                {
                    int pos = _session.TrackSummaries.FindIndex(t => t.TrackIndex == trkIdx);
                    var sum = pos >= 0 ? _session.TrackSummaries[pos] : null;
                    int prog = slot.ProgramOverride ?? sum?.DefaultProgram ?? 73;
                    string title = $"{Loc.Instance["ColTrack"]} {trkIdx} · {Catalog.GmShortName(prog)}";
                    Color col = Catalog.TraceColor(pos >= 0 ? pos : trkIdx);
                    lanes.Add(new PlaylistLaneInfo(laneIdx++, title, "MIDI", new SolidColorBrush(col), col, IsLead: false, SourceTrackIndex: trkIdx, VoiceHint: 1));
                }
                else
                {
                    string role = key.RoleId;
                    Color col = role switch
                    {
                        "bass" => Catalog.TraceColor(2),
                        "percussion" => Catalog.TraceColor(4),
                        "discantus" => Catalog.TraceColor(3),
                        "arpeggio" => Catalog.TraceColor(6),
                        "organum" => Catalog.TraceColor(5),
                        _ => Catalog.TraceColor(1)
                    };
                    string instLabel = slot.SidInstrumentId is { } sidId
                        ? $"#{sidId:D2}"
                        : Catalog.GmShortName(slot.ProgramOverride ?? 46);
                    string occSuffix = key.Occurrence > 0 ? $" #{key.Occurrence + 1}" : "";
                    int vHint = role switch
                    {
                        "bass" => (bassCount++ % Math.Max(1, _session.NumSids)) * 3 + 2,
                        "percussion" => (percCount++ % Math.Max(1, _session.NumSids)) * 3 + 2,
                        _ => 1
                    };
                    lanes.Add(new PlaylistLaneInfo(laneIdx++, $"{role}{occSuffix} · {instLabel}", role, new SolidColorBrush(col), col, IsLead: false, SourceTrackIndex: null, VoiceHint: vHint));
                }
                laneKeys.Add(key);
                laneTemplates.Add(slot);
            }
        }

        _laneKeys = laneKeys;
        _laneTemplates = laneTemplates;
        Lanes = lanes;
        if (Selection is { } sel && (sel.LaneIndex >= Lanes.Count || sel.StropheIndex >= Math.Max(1, _session.StrophePlan.Count)))
            Selection = Lanes.Count > 0 ? new PlaylistSelection(0, 0, 1, 1) : null;
        else if (Selection is null && Lanes.Count > 0)
            Selection = new PlaylistSelection(0, 0, 1, 1);

        SyncInspectorFromSelection();
        DataChanged?.Invoke();
    }

    private StropheAccompanimentSlot? ResolveSlot(int laneIdx, int stropheIdx, bool createIfMissing = false)
    {
        if (laneIdx <= 0 || laneIdx >= _laneKeys.Count || stropheIdx < 0 || stropheIdx >= _session.StrophePlan.Count)
            return null;
        var key = _laneKeys[laneIdx];
        var slots = _session.StrophePlan[stropheIdx].AccompanimentSlots;

        int seen = 0;
        foreach (var sl in slots)
        {
            bool match = key.SourceTrackIndex.HasValue
                ? sl.SourceTrackIndex == key.SourceTrackIndex
                : !sl.SourceTrackIndex.HasValue && string.Equals(sl.RoleId, key.RoleId, StringComparison.OrdinalIgnoreCase);
            if (match)
            {
                if (seen == key.Occurrence)
                    return sl;
                seen++;
            }
        }

        if (!createIfMissing)
            return null;

        // Auto-clone template slot (muted by default for the strophe) so FL-style bar painting works across all strophes!
        var template = laneIdx < _laneTemplates.Count ? _laneTemplates[laneIdx] : null;
        var created = template?.Clone() ?? new StropheAccompanimentSlot
        {
            RoleId = key.RoleId,
            SourceTrackIndex = key.SourceTrackIndex
        };
        created.Muted = true;
        created.BarOverrides = [];
        slots.Add(created);
        return created;
    }

    partial void OnShowGt2PatternsChanged(bool value) => Rebuild();
    partial void OnIsPianoRollEditModeChanged(bool value) => DataChanged?.Invoke();

    private TrackerCellOverride UpsertTrackerOverride(int ch, int row)
    {
        var ov = _session.TrackerOverrides.FirstOrDefault(o => o.Channel == ch && o.Row == row);
        if (ov is null)
        {
            ov = new TrackerCellOverride { Channel = ch, Row = row };
            _session.TrackerOverrides.Add(ov);
        }
        return ov;
    }

    private void CommitTrackerOverrideEdit(bool triggerPreviewRender = true)
    {
        _session.MarkDirty();
        _session.NotifyTrackerOverridesChanged();
        if (triggerPreviewRender && _session.HasActiveSong && _preview.IsSidPreview)
            QueueCoalescedPreviewRender();
    }

    private void QueueCoalescedPreviewRender()
    {
        _pendingPreviewRender = true;
        if (_previewRenderLoopActive)
            return;
        _previewRenderLoopActive = true;
        FlushCoalescedPreviewRenderAsync().FireAndForget(context: "Timeline");
    }

    private async Task FlushCoalescedPreviewRenderAsync()
    {
        try
        {
            while (_pendingPreviewRender)
            {
                if (_preview.IsRendering)
                    await WaitForPreviewRenderIdleAsync();
                if (!_pendingPreviewRender)
                    break;
                _pendingPreviewRender = false;
                if (!_session.HasActiveSong || !_preview.IsSidPreview)
                    break;
                await _preview.RenderAndLoadAsync(_preview.PositionSec, _preview.IsPlaying);
            }
        }
        finally
        {
            _previewRenderLoopActive = false;
            if (_pendingPreviewRender && _session.HasActiveSong && _preview.IsSidPreview)
                QueueCoalescedPreviewRender();
        }
    }

    private Task WaitForPreviewRenderIdleAsync()
    {
        if (!_preview.IsRendering)
            return Task.CompletedTask;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnPropChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(PreviewController.IsRendering) && !_preview.IsRendering)
                tcs.TrySetResult();
        }
        _preview.PropertyChanged += OnPropChanged;
        if (!_preview.IsRendering)
        {
            _preview.PropertyChanged -= OnPropChanged;
            return Task.CompletedTask;
        }
        return AwaitAndDetachAsync(tcs.Task, OnPropChanged);
    }

    private async Task AwaitAndDetachAsync(Task waitTask, PropertyChangedEventHandler handler)
    {
        try { await waitTask; }
        finally { _preview.PropertyChanged -= handler; }
    }

    public void DrawNoteInPianoRoll(int voiceIdx, double timeSec, int midiPitch)
    {
        var snap = PreviewAudioService.LastTrackerSnapshot;
        if (snap is null || snap.TotalRows <= 0 || snap.TotalVoices <= 0) return;
        int ch = Math.Clamp(voiceIdx, 0, snap.TotalVoices - 1);
        int row = snap.RowForTime(timeSec);
        byte gt2Note = (byte)Math.Clamp(Gt2Constants.NoteMin + (midiPitch - Gt2Constants.MidiNoteOffset), Gt2Constants.NoteMin, Gt2Constants.NoteMax);

        byte instId = 1;
        var col = snap.ChannelRows[ch];
        for (int r = row; r >= 0; r--)
            if (col[r].Inst > 0) { instId = col[r].Inst; break; }

        _session.EnsureTrackerBaselineArrangement(snap);
        var before = _session.CaptureTrackerState();

        var existing = UpsertTrackerOverride(ch, row);
        existing.Note = gt2Note;
        existing.Inst = instId;

        _session.ApplyEditedCellsToArrangementAndSnapshot(snap, [(ch, row)]);
        PreviewAudioService.RebuildPreviewTimelineFromSnapshot(snap);

        if (!_preview.IsPlaying && snap.FindInstrument(instId) is { } ins)
            PreviewAudioService.AuditionSidInstrument(ins, midiPitch, _session.Is6581, _session.Multispeed, 0.24f);

        var after = _session.CaptureTrackerState();
        _session.UndoHistory.Push(new DelegateUndoCommand(
            "Draw Note",
            undo: () => _session.RestoreTrackerState(before),
            redo: () => _session.RestoreTrackerState(after)));
        CommitTrackerOverrideEdit();
    }

    public void DeleteNoteInPianoRoll(int voiceIdx, double timeSec, int midiPitch)
    {
        var snap = PreviewAudioService.LastTrackerSnapshot;
        if (snap is null || snap.TotalRows <= 0 || snap.TotalVoices <= 0) return;
        int ch = Math.Clamp(voiceIdx, 0, snap.TotalVoices - 1);
        int row = snap.RowForTime(timeSec);

        _session.EnsureTrackerBaselineArrangement(snap);
        var before = _session.CaptureTrackerState();

        var editedCells = new List<(int Ch, int Row)> { (ch, row) };
        var col = snap.ChannelRows[ch];
        if (row < col.Length && col[row].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
        {
            int endR = row + 1;
            while (endR < snap.TotalRows && endR < col.Length && col[endR].Note == Gt2Constants.NoteRest)
                endR++;
            if (endR < snap.TotalRows && endR < col.Length && col[endR].Note == Gt2Constants.NoteKeyOff)
            {
                var keyOffOv = UpsertTrackerOverride(ch, endR);
                keyOffOv.Note = Gt2Constants.NoteRest;
                keyOffOv.Inst = 0;
                editedCells.Add((ch, endR));
            }
        }

        var existing = UpsertTrackerOverride(ch, row);
        existing.Note = Gt2Constants.NoteRest;
        existing.Inst = 0;

        _session.ApplyEditedCellsToArrangementAndSnapshot(snap, editedCells);
        PreviewAudioService.RebuildPreviewTimelineFromSnapshot(snap);

        var after = _session.CaptureTrackerState();
        _session.UndoHistory.Push(new DelegateUndoCommand(
            "Delete Note",
            undo: () => _session.RestoreTrackerState(before),
            redo: () => _session.RestoreTrackerState(after)));
        CommitTrackerOverrideEdit();
    }

    public void ResizeNoteInPianoRoll(int voiceIdx, double startSec, double newEndSec)
    {
        var snap = PreviewAudioService.LastTrackerSnapshot;
        if (snap is null || snap.TotalRows <= 0 || snap.TotalVoices <= 0) return;
        int ch = Math.Clamp(voiceIdx, 0, snap.TotalVoices - 1);
        int startRow = snap.RowForTime(startSec);
        int endRow = Math.Clamp(snap.RowForTime(newEndSec), startRow + 1, snap.TotalRows - 1);

        _session.EnsureTrackerBaselineArrangement(snap);
        var before = _session.CaptureTrackerState();
        var editedCells = new List<(int Ch, int Row)>();

        // Clear any intermediate gate-offs between startRow+1 and endRow-1
        var col = snap.ChannelRows[ch];
        for (int r = startRow + 1; r < endRow; r++)
        {
            if (col[r].Note == Gt2Constants.NoteKeyOff)
            {
                var clr = UpsertTrackerOverride(ch, r);
                clr.Note = Gt2Constants.NoteRest;
                editedCells.Add((ch, r));
            }
        }

        // Place Gate-Off (===) at endRow if no new note starts there
        if (col[endRow].Note is Gt2Constants.NoteRest or Gt2Constants.NoteKeyOff)
        {
            var ov = UpsertTrackerOverride(ch, endRow);
            ov.Note = Gt2Constants.NoteKeyOff;
            ov.Inst = 0;
            editedCells.Add((ch, endRow));
        }

        if (editedCells.Count == 0)
            return;

        _session.ApplyEditedCellsToArrangementAndSnapshot(snap, editedCells);
        PreviewAudioService.RebuildPreviewTimelineFromSnapshot(snap);

        var after = _session.CaptureTrackerState();
        _session.UndoHistory.Push(new DelegateUndoCommand(
            "Resize Note",
            undo: () => _session.RestoreTrackerState(before),
            redo: () => _session.RestoreTrackerState(after)));
        CommitTrackerOverrideEdit();
    }

    public void MoveNotePitchInPianoRoll(int voiceIdx, double startSec, int oldPitch, int newPitch)
    {
        var snap = PreviewAudioService.LastTrackerSnapshot;
        if (snap is null || snap.TotalRows <= 0 || snap.TotalVoices <= 0) return;
        int ch = Math.Clamp(voiceIdx, 0, snap.TotalVoices - 1);
        int row = snap.RowForTime(startSec);
        byte gt2Note = (byte)Math.Clamp(Gt2Constants.NoteMin + (newPitch - Gt2Constants.MidiNoteOffset), Gt2Constants.NoteMin, Gt2Constants.NoteMax);

        _session.EnsureTrackerBaselineArrangement(snap);
        var before = _session.CaptureTrackerState();

        var ov = UpsertTrackerOverride(ch, row);
        ov.Note = gt2Note;

        _session.ApplyEditedCellsToArrangementAndSnapshot(snap, [(ch, row)]);
        PreviewAudioService.RebuildPreviewTimelineFromSnapshot(snap);

        byte instId = snap.ChannelRows[ch][row].Inst;
        if (instId == 0) instId = 1;
        if (!_preview.IsPlaying && snap.FindInstrument(instId) is { } ins)
            PreviewAudioService.AuditionSidInstrument(ins, newPitch, _session.Is6581, _session.Multispeed, 0.22f);

        var after = _session.CaptureTrackerState();
        _session.UndoHistory.Push(new DelegateUndoCommand(
            "Move Note",
            undo: () => _session.RestoreTrackerState(before),
            redo: () => _session.RestoreTrackerState(after)));
        CommitTrackerOverrideEdit();
    }

    public void ApplyAutomationPoint(double timeSec, double normalized01)
    {
        var snap = PreviewAudioService.LastTrackerSnapshot;
        if (snap is null || snap.TotalRows <= 0 || snap.TotalVoices <= 0) return;

        int ch = EffectiveFocusedVoice >= 0 ? EffectiveFocusedVoice : 0;
        ch = Math.Clamp(ch, 0, snap.TotalVoices - 1);
        int row = snap.RowForTime(timeSec);

        _session.EnsureTrackerBaselineArrangement(snap);
        var before = _session.CaptureTrackerState();

        var ov = UpsertTrackerOverride(ch, row);

        if (AutomationMode == 0)
        {
            int sr = Math.Clamp((int)Math.Round(normalized01 * 15.0), 1, 15);
            ov.Cmd = Gt2Constants.CmdSetSr;
            ov.Data = (byte)((sr << 4) | 0x06);
        }
        else
        {
            int fVal = Math.Clamp((int)Math.Round(normalized01 * 15.0), 0, 15);
            if (fVal == 0)
            {
                ov.Cmd = Gt2Constants.CmdStopFilter;
                ov.Data = 0;
            }
            else
            {
                ov.Cmd = Gt2Constants.CmdSetFilterPtr;
                ov.Data = (byte)fVal;
            }
        }

        _session.ApplyEditedCellsToArrangementAndSnapshot(snap, [(ch, row)]);
        var after = _session.CaptureTrackerState();
        _session.UndoHistory.PushCoalesced(
            "timeline:auto",
            "Automation",
            undo: () => _session.RestoreTrackerState(before),
            redo: () => _session.RestoreTrackerState(after));
        CommitTrackerOverrideEdit(triggerPreviewRender: false);
        DataChanged?.Invoke();
    }

    public bool TryOpenGt2PatternInTracker(PlaylistSelection sel)
    {
        if (!IsGt2VoicePlaylist || PreviewAudioService.LastTrackerSnapshot is not { } snap)
            return false;
        int ch = Math.Clamp(sel.LaneIndex, 0, snap.TotalVoices - 1);
        int globalBar0 = sel.StropheIndex * Meta.BarsPerStrophe + (sel.StartBar - 1);
        int row = Math.Clamp(globalBar0 * snap.BarRows, 0, Math.Max(0, snap.TotalRows - 1));
        var entry = snap.FindOrderEntryAtRow(ch, row);
        if (entry is null) return false;
        OpenPatternInTrackerRequested?.Invoke(ch, entry);
        return true;
    }

    public PlaylistCellState GetCellState(int laneIdx, int stropheIdx, int bar1Based)
    {
        if (IsGt2VoicePlaylist && PreviewAudioService.LastTrackerSnapshot is { } snap)
        {
            if (laneIdx < 0 || laneIdx >= snap.TotalVoices)
                return new PlaylistCellState(false, false, null);
            int globalBar0 = stropheIdx * Meta.BarsPerStrophe + (bar1Based - 1);
            int row = Math.Clamp(globalBar0 * snap.BarRows, 0, Math.Max(0, snap.TotalRows - 1));
            var ordEntry = snap.FindOrderEntryAtRow(laneIdx, row);
            if (ordEntry is null)
                return new PlaylistCellState(false, false, null);
            bool hasNotes = false;
            var col = snap.ChannelRows[laneIdx];
            int endR = Math.Min(snap.TotalRows, row + snap.BarRows);
            for (int r = row; r < endR; r++)
                if (col[r].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax) { hasNotes = true; break; }
            if (!hasNotes && Meta.BarDurationSec > 0)
            {
                double t0 = globalBar0 * Meta.BarDurationSec;
                double t1 = t0 + Meta.BarDurationSec;
                var timeline = PreviewAudioService.LastPreviewTimeline;
                for (int i = 0; i < timeline.Count; i++)
                {
                    var n = timeline[i];
                    if (n.VoiceIdx == laneIdx && n.EndSec > t0 && n.StartSec < t1)
                    {
                        hasNotes = true;
                        break;
                    }
                }
            }
            bool isPatStart = ordEntry.StartRow >= row && ordEntry.StartRow < endR;
            string tag = ordEntry.Transpose != 0
                ? $"P{ordEntry.PatternId:X2}{Gt2Formatter.FormatTranspose(ordEntry.Transpose)}"
                : (ordEntry.RepeatCount > 1 ? $"P{ordEntry.PatternId:X2}×{ordEntry.RepeatCount}" : $"P{ordEntry.PatternId:X2}");
            return new PlaylistCellState(hasNotes, isPatStart, tag);
        }

        if (stropheIdx < 0 || stropheIdx >= _session.StrophePlan.Count)
            return new PlaylistCellState(false, false, null);
        var entry = _session.StrophePlan[stropheIdx];
        if (laneIdx == 0)
        {
            var ov = BarOverride.ResolveForBar(entry.LeadBarOverrides, bar1Based);
            bool muted = ov?.Muted ?? entry.LeadMuted;
            bool hasNonMuteOv = ov is not null && (ov.SidInstrumentId.HasValue || ov.OctaveShift.HasValue || ov.DynamicsScale.HasValue || ov.OrnamentLevel.HasValue || ov.StereoPan.HasValue);
            bool hasAnyOv = hasNonMuteOv || (ov?.Muted.HasValue == true && ov.Muted.Value != entry.LeadMuted);
            return new PlaylistCellState(!muted, hasAnyOv, FormatOverrideTag(ov));
        }

        var slot = ResolveSlot(laneIdx, stropheIdx);
        if (slot is null) return new PlaylistCellState(false, false, null);
        var sOv = BarOverride.ResolveForBar(slot.BarOverrides, bar1Based);
        bool sMuted = sOv?.Muted ?? slot.Muted;
        bool sNonMute = sOv is not null && (sOv.SidInstrumentId.HasValue || sOv.OctaveShift.HasValue || sOv.DynamicsScale.HasValue || sOv.ActivityScale.HasValue || sOv.OrnamentLevel.HasValue || sOv.StereoPan.HasValue);
        bool sAny = sNonMute || (sOv?.Muted.HasValue == true && sOv.Muted.Value != slot.Muted);
        return new PlaylistCellState(!sMuted, sAny, FormatOverrideTag(sOv));
    }

    private static string? FormatOverrideTag(BarOverride? ov)
    {
        if (ov is null) return null;
        if (ov.SidInstrumentId is { } id) return $"#{id:D2}";
        if (ov.OrnamentLevel is > 0) return ov.OrnamentLevel switch { 1 => "Orn I", 2 => "Orn II", _ => "Orn III" };
        if (ov.OctaveShift is { } oct and not 0) return oct > 0 ? $"+{oct}o" : $"{oct}o";
        if (ov.StereoPan is > 0) return ov.StereoPan switch { 1 => "L", 2 => "C", _ => "R" };
        if (ov.ActivityScale is { } act) return act >= 1.35 ? Loc.Instance["TimelineTagBusy"] : (act > 1.15 ? Loc.Instance["TimelineTagLively"] : (act < 0.55 ? Loc.Instance["TimelineTagSparse"] : (act < 0.85 ? Loc.Instance["TimelineTagCalm"] : "Nor")));
        if (ov.DynamicsScale is { } dyn) return $"{(int)Math.Round(dyn * 100)} %";
        return null;
    }

    // ───────────────────────────── Editing & Clip Inspector ─────────────────────────────

    public void Select(PlaylistSelection sel)
    {
        Selection = sel;
        SyncInspectorFromSelection();
        if (VoiceFilterIndex == 1)
            DataChanged?.Invoke();
    }

    public void SetBarMuted(int laneIdx, int stropheIdx, int bar1Based, bool muted)
    {
        ApplyBarMutation(laneIdx, stropheIdx, bar1Based, bar1Based, (ov, defaultMuted) =>
        {
            ov.Muted = muted == defaultMuted ? null : muted;
        });
    }

    public void LoopAndPlaySelection()
    {
        if (Selection is not { } sel || Meta.BarDurationSec <= 0) return;
        int g0 = sel.StropheIndex * Meta.BarsPerStrophe + (sel.StartBar - 1);
        int g1 = sel.StropheIndex * Meta.BarsPerStrophe + sel.EndBar;
        double s0 = g0 * Meta.BarDurationSec;
        double s1 = g1 * Meta.BarDurationSec;
        _preview.SetLoop(s0, s1);
        _preview.PlayAsync().FireAndForget(context: "Timeline");
        _preview.Seek(s0);
    }

    public void ResetSelectedBars()
    {
        if (Selection is not { } sel) return;
        if (sel.StropheIndex < 0 || sel.StropheIndex >= _session.StrophePlan.Count) return;
        var entry = _session.StrophePlan[sel.StropheIndex];
        List<BarOverride>? list = sel.LaneIndex == 0 ? entry.LeadBarOverrides : ResolveSlot(sel.LaneIndex, sel.StropheIndex)?.BarOverrides;
        if (list is null) return;

        bool beforeEdited = _session.IsArrangementEdited;
        var beforePlan = ProjectSession.CloneStrophePlan(_session.StrophePlan);
        bool removed = false;
        for (int b = sel.StartBar; b <= sel.EndBar; b++)
            removed |= RemoveBarFromList(list, b);
        if (!removed)
            return;

        _session.MarkArrangementEdited();
        SyncInspectorFromSelection();
        DataChanged?.Invoke();
        var afterPlan = ProjectSession.CloneStrophePlan(_session.StrophePlan);
        if (!_session.UndoHistory.IsRestoring)
        {
            _session.UndoHistory.Push(new DelegateUndoCommand(
                "Reset Bars",
                undo: () => _session.RestoreStrophePlan(beforePlan, beforeEdited),
                redo: () => _session.RestoreStrophePlan(afterPlan, markEdited: true)));
        }
    }

    private void ApplyBarMutation(int laneIdx, int stropheIdx, int startBar, int endBar, Action<BarOverride, bool> mutate)
    {
        if (stropheIdx < 0 || stropheIdx >= _session.StrophePlan.Count) return;
        bool beforeEdited = _session.IsArrangementEdited;
        var beforePlan = ProjectSession.CloneStrophePlan(_session.StrophePlan);
        var entry = _session.StrophePlan[stropheIdx];
        List<BarOverride> list;
        bool defaultMuted;

        if (laneIdx == 0)
        {
            entry.LeadBarOverrides ??= [];
            list = entry.LeadBarOverrides;
            defaultMuted = entry.LeadMuted;
        }
        else
        {
            var slot = ResolveSlot(laneIdx, stropheIdx, createIfMissing: true);
            if (slot is null) return;
            slot.BarOverrides ??= [];
            list = slot.BarOverrides;
            defaultMuted = slot.Muted;
        }

        for (int b = startBar; b <= endBar; b++)
        {
            var existing = BarOverride.ResolveForBar(list, b) ?? new BarOverride { StartBar = b, EndBar = b };
            existing.StartBar = b;
            existing.EndBar = b;
            RemoveBarFromList(list, b);
            mutate(existing, defaultMuted);
            if (existing.HasAnyOverride)
                list.Add(existing);
        }

        _session.MarkArrangementEdited();
        SyncInspectorFromSelection();
        DataChanged?.Invoke();
        var afterPlan = ProjectSession.CloneStrophePlan(_session.StrophePlan);
        if (!_session.UndoHistory.IsRestoring)
        {
            _session.UndoHistory.Push(new DelegateUndoCommand(
                "Timeline Clip Edit",
                undo: () => _session.RestoreStrophePlan(beforePlan, beforeEdited),
                redo: () => _session.RestoreStrophePlan(afterPlan, markEdited: true)));
        }
    }

    private static bool RemoveBarFromList(List<BarOverride> list, int bar)
    {
        bool anyRemoved = false;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var ov = list[i];
            if (bar < ov.StartBar || bar > ov.EndBar) continue;
            list.RemoveAt(i);
            anyRemoved = true;
            if (ov.StartBar < bar)
            {
                var left = ov.Clone();
                left.EndBar = bar - 1;
                list.Add(left);
            }
            if (ov.EndBar > bar)
            {
                var right = ov.Clone();
                right.StartBar = bar + 1;
                list.Add(right);
            }
        }
        return anyRemoved;
    }

    private void SyncInspectorFromSelection()
    {
        _syncingInspector = true;
        try
        {
            if (Selection is not { } sel || sel.LaneIndex < 0 || sel.LaneIndex >= Lanes.Count || sel.StropheIndex >= _session.StrophePlan.Count)
            {
                HasSelection = false;
                SelectionHeader = "";
                return;
            }

            HasSelection = true;
            var lane = Lanes[sel.LaneIndex];
            IsSelectedSynthSlot = !lane.IsLead && !lane.SourceTrackIndex.HasValue;
            string barRange = sel.StartBar == sel.EndBar ? Loc.Format("TimelineBarSingle", sel.StartBar) : Loc.Format("TimelineBarRange", sel.StartBar, sel.EndBar);
            SelectionHeader = Loc.Format("TimelineSelectionHeader", sel.StropheIndex + 1, barRange, lane.Title);

            var entry = _session.StrophePlan[sel.StropheIndex];
            BarOverride? ov;
            bool defaultMuted;
            if (sel.LaneIndex == 0)
            {
                ov = BarOverride.ResolveForBar(entry.LeadBarOverrides, sel.StartBar);
                defaultMuted = entry.LeadMuted;
            }
            else
            {
                var slot = ResolveSlot(sel.LaneIndex, sel.StropheIndex);
                ov = BarOverride.ResolveForBar(slot?.BarOverrides, sel.StartBar);
                defaultMuted = slot?.Muted ?? false;
            }

            HasSelectionOverrides = ov is not null;
            ClipMuted = ov?.Muted ?? defaultMuted;
            ClipInstrumentIndex = ov?.SidInstrumentId is { } sidId ? ArrangementViewModel.FindInstrumentIndex(sidId) : 0;
            ClipOctaveIndex = ov?.OctaveShift is { } oct ? Math.Clamp(oct + 3, 1, 5) : 0;
            ClipActivityIndex = ov?.ActivityScale is { } act ? act switch { < 0.55 => 1, < 0.85 => 2, <= 1.15 => 3, < 1.35 => 4, _ => 5 } : 0;
            ClipDynamicsIndex = ov?.DynamicsScale is { } dyn ? dyn switch { <= 0.67 => 1, <= 0.82 => 2, <= 0.95 => 3, <= 1.07 => 4, <= 1.20 => 5, _ => 6 } : 0;
            ClipOrnamentIndex = ov?.OrnamentLevel is { } orn ? Math.Clamp(orn + 1, 1, 4) : 0;
            ClipPanIndex = ov?.StereoPan is { } pan ? Math.Clamp(pan + 1, 1, 4) : 0;
        }
        finally
        {
            _syncingInspector = false;
        }
    }

    partial void OnClipMutedChanged(bool value)
    {
        if (_syncingInspector || Selection is not { } sel) return;
        ApplyBarMutation(sel.LaneIndex, sel.StropheIndex, sel.StartBar, sel.EndBar, (ov, defMuted) =>
            ov.Muted = value == defMuted ? null : value);
    }

    partial void OnClipInstrumentIndexChanged(int value)
    {
        if (_syncingInspector || value < 0 || Selection is not { } sel) return;
        int? sidId = value == 0 ? null : ArrangementViewModel.InstrumentIdAt(value);
        ApplyBarMutation(sel.LaneIndex, sel.StropheIndex, sel.StartBar, sel.EndBar, (ov, _) =>
            ov.SidInstrumentId = sidId);
    }

    partial void OnClipOctaveIndexChanged(int value)
    {
        if (_syncingInspector || value < 0 || Selection is not { } sel) return;
        int? oct = value == 0 ? null : value - 3;
        ApplyBarMutation(sel.LaneIndex, sel.StropheIndex, sel.StartBar, sel.EndBar, (ov, _) => ov.OctaveShift = oct);
    }

    partial void OnClipActivityIndexChanged(int value)
    {
        if (_syncingInspector || value < 0 || Selection is not { } sel) return;
        double? act = value switch { 1 => 0.40, 2 => 0.65, 3 => 1.00, 4 => 1.25, 5 => 1.45, _ => null };
        ApplyBarMutation(sel.LaneIndex, sel.StropheIndex, sel.StartBar, sel.EndBar, (ov, _) => ov.ActivityScale = act);
    }

    partial void OnClipDynamicsIndexChanged(int value)
    {
        if (_syncingInspector || value < 0 || Selection is not { } sel) return;
        double? dyn = value switch { 1 => 0.60, 2 => 0.75, 3 => 0.90, 4 => 1.00, 5 => 1.15, 6 => 1.25, _ => null };
        ApplyBarMutation(sel.LaneIndex, sel.StropheIndex, sel.StartBar, sel.EndBar, (ov, _) => ov.DynamicsScale = dyn);
    }

    partial void OnClipOrnamentIndexChanged(int value)
    {
        if (_syncingInspector || value < 0 || Selection is not { } sel) return;
        int? orn = value == 0 ? null : value - 1;
        ApplyBarMutation(sel.LaneIndex, sel.StropheIndex, sel.StartBar, sel.EndBar, (ov, _) => ov.OrnamentLevel = orn);
    }

    partial void OnClipPanIndexChanged(int value)
    {
        if (_syncingInspector || value < 0 || Selection is not { } sel) return;
        int? pan = value == 0 ? null : value - 1;
        ApplyBarMutation(sel.LaneIndex, sel.StropheIndex, sel.StartBar, sel.EndBar, (ov, _) => ov.StereoPan = pan);
    }
}
