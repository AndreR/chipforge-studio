using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core;
using ChipForge.Gui.Services;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

[Flags]
public enum TrackerSelectionColumns
{
    Note = 1,
    Inst = 2,
    Fx = 4,
    All = Note | Inst | Fx,
}

public sealed partial class TrackerViewModel
{
    public ObservableCollection<string> MidiInDevices => _midiIn.DeviceNames;

    [ObservableProperty] private int _selectionAnchorRow = -1;
    [ObservableProperty] private int _selectionAnchorChannel = -1;
    [ObservableProperty] private TrackerSelectionColumns _selectionColumnMask = TrackerSelectionColumns.All;
    private TrackerSubColumn _selectionAnchorSubColumn = TrackerSubColumn.Note;
    private TrackerSelectionColumns _clipboardColumnMask = TrackerSelectionColumns.All;
    [ObservableProperty] private TrackerSubColumn _selectedSubColumn = TrackerSubColumn.Note;
    [ObservableProperty] private bool _isEditMode;
    [ObservableProperty] private bool _isPolyChordMode;
    [ObservableProperty] private bool _hasCapturedNotes;
    [ObservableProperty] private int _editOctave = 4;
    [ObservableProperty] private int _editStep = 1;
    [ObservableProperty] private int _scaleIndex; // 0 = Off, 1.. = named scales
    [ObservableProperty] private int _overrideCount;
    [ObservableProperty] private bool _bypassEdits;
    private bool _suppressBypassSync;
    [ObservableProperty] private bool _hasClipboard;

    public bool IsMidiRoutingActive { get; set; } = true;

    public bool HasHeldMidiNotes => _heldMidiNotes.Count > 0;
    public event Action<int, bool>? MidiHeldNoteChanged;

    private int? _pendingRevertedMidiIndex;
    public int MidiInDeviceIndex
    {
        get => _pendingRevertedMidiIndex ?? _midiIn.SelectedDeviceIndex;
        set
        {
            _midiIn.SelectedDeviceIndex = value;
            if (_midiIn.SelectedDeviceIndex != value)
            {
                _pendingRevertedMidiIndex = value;
                OnPropertyChanged(nameof(MidiInDeviceIndex));
                Dispatcher.UIThread.Post(() =>
                {
                    _pendingRevertedMidiIndex = null;
                    if (!_disposed)
                        OnPropertyChanged(nameof(MidiInDeviceIndex));
                }, DispatcherPriority.Loaded);
            }
            else if (_pendingRevertedMidiIndex is not null)
            {
                _pendingRevertedMidiIndex = null;
                OnPropertyChanged(nameof(MidiInDeviceIndex));
            }
        }
    }

    private void OnMidiSelectedDeviceIndexChanged(int idx)
    {
        OnPropertyChanged(nameof(MidiInDeviceIndex));
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                OnPropertyChanged(nameof(MidiInDeviceIndex));
        }, DispatcherPriority.Loaded);
    }

    private void OnMidiDevicesRefreshed()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                OnPropertyChanged(nameof(MidiInDeviceIndex));
        }, DispatcherPriority.Loaded);
    }

    private void OnMidiNoteOn(int pitch, int velocity) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && IsMidiRoutingActive)
                HandleMidiKeyboardNoteOn(pitch, velocity);
        });

    private void OnMidiNoteOff(int pitch) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && IsMidiRoutingActive)
                HandleMidiKeyboardNoteOff(pitch);
        });

    public bool CanUndo => _session.UndoHistory.CanUndo;
    public bool CanRedo => _session.UndoHistory.CanRedo;

    public bool HasBlockSelection => SelectionAnchorRow >= 0 && SelectionAnchorChannel >= 0
        && (SelectionAnchorRow != SelectedRow || SelectionAnchorChannel != SelectedChannel || SelectionColumnMask != TrackerSelectionColumns.All);
    public bool HasOverrides => OverrideCount > 0;
    public string OverrideBadgeText => OverrideCount == 1 ? "1 Edit" : $"{OverrideCount} Edits";

    partial void OnIsEditModeChanged(bool value) => VisualsChanged?.Invoke();
    partial void OnEditOctaveChanged(int value) => VisualsChanged?.Invoke();
    partial void OnSelectedSubColumnChanged(TrackerSubColumn value) => VisualsChanged?.Invoke();

    partial void OnOverrideCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasOverrides));
        OnPropertyChanged(nameof(OverrideBadgeText));
    }

    partial void OnBypassEditsChanged(bool value)
    {
        if (_suppressBypassSync) return;
        if (value)
        {
            if (_session.TrackerBaselineArrangement is not null && GetActiveMutableArrangement() is { } curArr)
            {
                _bypassedEditedArrangement = curArr.Clone();
                SetActiveMutableArrangement(_session.TrackerBaselineArrangement.Clone());
            }
        }
        else if (_bypassedEditedArrangement is not null)
        {
            SetActiveMutableArrangement(_bypassedEditedArrangement);
            _bypassedEditedArrangement = null;
        }
        _session.BypassTrackerEdits = value;
        if ((GetActiveMutableArrangement() ?? _session.TrackerBaselineArrangement) is { Patterns.Count: > 0 } arr)
            RebuildSnapshotImmediate(arr);
        _session.NotifyTrackerOverridesChanged();
        VisualsChanged?.Invoke();
    }

    private readonly HashSet<(int Ch, int Row)> _overrideLookup = [];
    private readonly HashSet<(int Ch, int Row)> _pendingEditedCells = [];
    private MutableArrangementData? _bypassedEditedArrangement;
    private TrackerStateSnapshot? _pendingUndoBefore;
    private TrackerRow[,]? _clipboard;

    private DateTime _lastPolyNoteUtc = DateTime.MinValue;
    private int _polyVoiceOffset;
    private int _polyAnchorRow;
    private readonly List<(DateTime AtUtc, byte Gt2Note, byte Inst)> _captureRing = [];

    private static readonly (string Key, int Root, int[] Intervals)[] ScaleDefs =
    [
        ("TrackerScaleOff", 0, []),
        ("TrackerScaleCMajor", 0, [0, 2, 4, 5, 7, 9, 11]),
        ("TrackerScaleAMinor", 9, [0, 2, 3, 5, 7, 8, 10]),
        ("TrackerScaleDDorian", 2, [0, 2, 3, 5, 7, 9, 10]),
        ("TrackerScaleGMixolydian", 7, [0, 2, 4, 5, 7, 9, 10]),
        ("TrackerScaleEPhrygian", 4, [0, 1, 3, 5, 7, 8, 10]),
        ("TrackerScaleDMinor", 2, [0, 2, 3, 5, 7, 8, 10]),
        ("TrackerScaleGMajor", 7, [0, 2, 4, 5, 7, 9, 11]),
        ("TrackerScaleFMajor", 5, [0, 2, 4, 5, 7, 9, 11]),
    ];

    public IReadOnlyList<int> OctaveChoices => [1, 2, 3, 4, 5, 6];
    public IReadOnlyList<int> StepChoices => [0, 1, 2, 4, 8];
    public IReadOnlyList<string> ScaleNames => ScaleDefs.Select(s => Loc.Instance[s.Key]).ToList();

    public int CurrentScalePitchMask
    {
        get
        {
            if (ScaleIndex <= 0 || ScaleIndex >= ScaleDefs.Length) return 0;
            var (_, root, ivs) = ScaleDefs[ScaleIndex];
            int mask = 0;
            foreach (int iv in ivs)
                mask |= 1 << ((root + iv) % 12);
            return mask;
        }
    }

    partial void OnScaleIndexChanged(int value) => VisualsChanged?.Invoke();

    public void RefreshMidiInputDevices() => _midiIn.RefreshDevices();

    private byte ResolveLiveAuditionInstrumentId(PreviewTrackerSnapshot snap)
    {
        int instId = FocusedInstrumentId;
        if ((instId <= 0 || snap.FindInstrument(instId) is null)
            && SelectedChannel >= 0 && SelectedChannel < snap.ChannelRows.Length
            && SelectedRow >= 0 && SelectedRow < snap.TotalRows)
        {
            var col = snap.ChannelRows[SelectedChannel];
            for (int r = Math.Min(SelectedRow, col.Length - 1); r >= 0; r--)
            {
                if (col[r].Inst > 0) { instId = col[r].Inst; break; }
            }
        }
        if (instId <= 0)
            instId = snap.Instruments.FirstOrDefault()?.Id ?? 1;
        return (byte)Math.Clamp(instId, 1, Gt2Constants.MaxInstruments);
    }

    public void HandleMidiKeyboardNoteOn(int midiPitch, int velocity = 127)
    {
        if (Snapshot is not { } snap) return;
        int clampedPitch = Math.Clamp(midiPitch, 24, 96);
        byte gt2Note = (byte)Math.Clamp(Gt2Constants.NoteMin + (clampedPitch - Gt2Constants.MidiNoteOffset), Gt2Constants.NoteMin, Gt2Constants.NoteMax);
        float velNorm = Math.Clamp(velocity / 127.0f, 0.0f, 1.0f);
        byte capInst = ResolveLiveAuditionInstrumentId(snap);

        if (IsEditMode)
        {
            bool isPlaying = _preview.IsPlaying || PreviewAudioService.GetStatus().IsPlaying;
            if (isPlaying)
            {
                // Real-time quantized recording onto current playhead row without re-render dropout
                int liveRow = snap.RowForTime(_preview.PositionSec);
                SelectedRow = liveRow;
                PushUndoState();
                var ov = GetOrCreateOverride(SelectedChannel, liveRow);
                ov.Note = gt2Note;
                ov.Inst = capInst;
                using (_preview.BeginLiveRecordingEditScope())
                    CommitLiveEdit(advanceRow: false, "Record Note");

                if (snap.FindInstrument(capInst) is { } ins)
                {
                    if (_heldMidiNotes.Add(clampedPitch))
                        MidiHeldNoteChanged?.Invoke(clampedPitch, true);
                    PreviewAudioService.AuditionSidInstrument(ins, clampedPitch, _session.Is6581, _session.Multispeed, gateSec: 0.0f, velocity: velNorm);
                }
            }
            else
            {
                // Step-recording with automatic EditStep advance & sustained MIDI audition
                if (_heldMidiNotes.Add(clampedPitch))
                    MidiHeldNoteChanged?.Invoke(clampedPitch, true);
                EditSetNote(gt2Note, applyCurrentInst: true, velocity: velNorm, autoReleaseSec: 0.0f);
            }
        }
        else
        {
            if (_heldMidiNotes.Add(clampedPitch))
                MidiHeldNoteChanged?.Invoke(clampedPitch, true);
            JamNoteOn(clampedPitch, velocity);
        }
    }

    public void HandleMidiKeyboardNoteOff(int midiPitch)
    {
        int clampedPitch = Math.Clamp(midiPitch, 24, 96);
        bool wasHeld = _heldMidiNotes.Remove(clampedPitch);
        if (wasHeld || !IsEditMode)
            JamNoteOff(clampedPitch);
        if (wasHeld)
            MidiHeldNoteChanged?.Invoke(clampedPitch, false);
    }

    public void ReleaseAllMidiNotes()
    {
        if (_heldMidiNotes.Count == 0) return;
        foreach (int p in _heldMidiNotes.ToList())
        {
            PreviewAudioService.ReleaseAuditionNote(p);
            MidiHeldNoteChanged?.Invoke(p, false);
        }
        _heldMidiNotes.Clear();
    }

    public void JamNoteOn(int midiPitch, int velocity = 127)
    {
        if (Snapshot is not { } snap) return;
        int clampedPitch = Math.Clamp(midiPitch, 24, 96);
        byte gt2Note = (byte)Math.Clamp(Gt2Constants.NoteMin + (clampedPitch - Gt2Constants.MidiNoteOffset), Gt2Constants.NoteMin, Gt2Constants.NoteMax);
        byte capInst = ResolveLiveAuditionInstrumentId(snap);
        float velNorm = Math.Clamp(velocity / 127.0f, 0.0f, 1.0f);

        RecordCapturedNote(gt2Note, capInst);
        if (snap.FindInstrument(capInst) is { } ins)
            PreviewAudioService.AuditionSidInstrument(ins, clampedPitch, _session.Is6581, _session.Multispeed, gateSec: 0.0f, velocity: velNorm);
    }

    public void JamNoteOff(int midiPitch)
        => PreviewAudioService.ReleaseAuditionNote(Math.Clamp(midiPitch, 24, 96));

    // ───────────────────────────── Non-destructive Cell Editing & Undo/Redo ─────────────────────────────

    public (int MinRow, int MaxRow, int MinCh, int MaxCh) GetEffectiveSelectionRange()
    {
        if (SelectionAnchorRow < 0 || SelectionAnchorChannel < 0)
            return (SelectedRow, SelectedRow, SelectedChannel, SelectedChannel);
        return (
            Math.Min(SelectionAnchorRow, SelectedRow),
            Math.Max(SelectionAnchorRow, SelectedRow),
            Math.Min(SelectionAnchorChannel, SelectedChannel),
            Math.Max(SelectionAnchorChannel, SelectedChannel));
    }

    public bool HasCellOverride(int ch, int row) => _overrideLookup.Contains((ch, row));

    public static bool TryGetActivePatternBounds(PreviewTrackerSnapshot snap, int ch, int row, out int startRow, out int endRowInclusive)
    {
        if (snap.TotalRows <= 0 || row < 0 || row >= snap.TotalRows)
        {
            startRow = -1;
            endRowInclusive = -1;
            return false;
        }
        var entry = snap.FindOrderEntryAtRow(ch, row);
        if (entry is not null && row >= entry.StartRow && row < entry.EndRow)
        {
            int patLen = Math.Max(1, entry.PatternLength);
            int repIdx = Math.Clamp((row - entry.StartRow) / patLen, 0, Math.Max(0, entry.RepeatCount - 1));
            startRow = Math.Clamp(entry.StartRow + repIdx * patLen, 0, snap.TotalRows - 1);
            endRowInclusive = Math.Clamp(Math.Min(entry.EndRow - 1, startRow + patLen - 1), startRow, snap.TotalRows - 1);
            return true;
        }
        startRow = -1;
        endRowInclusive = -1;
        return false;
    }

    public static (int StartRow, int EndRowInclusive) GetActivePatternBounds(PreviewTrackerSnapshot snap, int ch, int row, int focusedStart = 0, int focusedLen = 0)
    {
        if (snap.TotalRows <= 0)
            return (0, 0);
        int clampedRow = Math.Clamp(row, 0, snap.TotalRows - 1);
        if (TryGetActivePatternBounds(snap, ch, clampedRow, out int startRow, out int endRowInclusive))
            return (startRow, endRowInclusive);
        if (focusedLen > 0)
        {
            int s = Math.Clamp(focusedStart, 0, snap.TotalRows - 1);
            int e = Math.Clamp(s + focusedLen - 1, s, snap.TotalRows - 1);
            if (clampedRow >= s && clampedRow <= e)
                return (s, e);
        }
        return (0, snap.TotalRows - 1);
    }

    private static TrackerSelectionColumns SubColumnToGroup(TrackerSubColumn sub) => sub switch
    {
        TrackerSubColumn.Note => TrackerSelectionColumns.Note,
        TrackerSubColumn.InstHi or TrackerSubColumn.InstLo => TrackerSelectionColumns.Inst,
        _ => TrackerSelectionColumns.Fx,
    };

    private static TrackerSelectionColumns CombineColumnMask(TrackerSubColumn a, TrackerSubColumn b)
    {
        int ga = (int)SubColumnToGroup(a);
        int gb = (int)SubColumnToGroup(b);
        int lo = Math.Min(ga, gb);
        int hi = Math.Max(ga, gb);
        // Preserve full-cell Shift+Nav from Note unless user deliberately narrowed into Inst/Fx
        if (ga == (int)TrackerSelectionColumns.Note && gb == (int)TrackerSelectionColumns.Note)
            return TrackerSelectionColumns.All;
        TrackerSelectionColumns mask = 0;
        for (int bit = lo; bit <= hi; bit <<= 1)
            mask |= (TrackerSelectionColumns)bit;
        return mask == 0 ? TrackerSelectionColumns.All : mask;
    }

    public void SelectCell(int row, int channel, TrackerSubColumn subCol, bool seekIfRequested = false, bool extendSelection = false)
    {
        if (extendSelection)
        {
            if (SelectionAnchorRow < 0 || SelectionAnchorChannel < 0)
            {
                SelectionAnchorRow = SelectedRow;
                SelectionAnchorChannel = SelectedChannel;
                _selectionAnchorSubColumn = SelectedSubColumn;
            }
            SelectionColumnMask = SelectionAnchorChannel == channel
                ? CombineColumnMask(_selectionAnchorSubColumn, subCol)
                : TrackerSelectionColumns.All;
        }
        else
        {
            ClearBlockSelection();
        }
        SelectedSubColumn = subCol;
        SelectCell(row, channel, seekIfRequested);
    }

    public void SelectAllCycle()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0) return;
        int ch = Math.Clamp(SelectedChannel, 0, Math.Max(0, snap.TotalVoices - 1));
        var (patStart, patEnd) = GetActivePatternBounds(snap, ch, SelectedRow, FocusedPatternStartRow, FocusedPatternLength);
        var (r0, r1, c0, c1) = GetEffectiveSelectionRange();

        bool isVoicePattern = HasBlockSelection && SelectionColumnMask == TrackerSelectionColumns.All
            && r0 == patStart && r1 == patEnd && c0 == ch && c1 == ch;
        bool isAllVoicesPattern = HasBlockSelection && SelectionColumnMask == TrackerSelectionColumns.All
            && r0 == patStart && r1 == patEnd && c0 == 0 && c1 == snap.TotalVoices - 1;

        SelectionColumnMask = TrackerSelectionColumns.All;
        if (!isVoicePattern && !isAllVoicesPattern)
        {
            SelectionAnchorRow = patStart;
            SelectionAnchorChannel = ch;
            SelectedRow = patEnd;
            SelectedChannel = ch;
        }
        else if (isVoicePattern && snap.TotalVoices > 1)
        {
            SelectionAnchorRow = patStart;
            SelectionAnchorChannel = 0;
            SelectedRow = patEnd;
            SelectedChannel = snap.TotalVoices - 1;
        }
        else
        {
            SelectionAnchorRow = 0;
            SelectionAnchorChannel = ch;
            SelectedRow = snap.TotalRows - 1;
            SelectedChannel = ch;
        }
        OnPropertyChanged(nameof(HasBlockSelection));
        UpdateCellSummary();
        VisualsChanged?.Invoke();
    }

    public void ClearBlockSelection()
    {
        SelectionAnchorRow = -1;
        SelectionAnchorChannel = -1;
        SelectionColumnMask = TrackerSelectionColumns.All;
        _selectionAnchorSubColumn = SelectedSubColumn;
    }

    public void EditSetFx(byte cmd, byte data)
    {
        if (Snapshot is not { } snap || SelectedChannel < 0 || SelectedChannel >= snap.TotalVoices || SelectedRow < 0 || SelectedRow >= snap.TotalRows)
            return;

        PushUndoState();
        var (r0, r1, c0, c1) = GetEffectiveSelectionRange();
        for (int ch = c0; ch <= c1; ch++)
        {
            for (int r = r0; r <= r1; r++)
            {
                var ov = GetOrCreateOverride(ch, r);
                ov.Cmd = cmd;
                ov.Data = data;
            }
        }
        CommitLiveEdit(advanceRow: false, "Edit FX");
    }

    public void CopySelection()
    {
        if (Snapshot is not { } snap) return;
        var (r0, r1, c0, c1) = GetEffectiveSelectionRange();
        r0 = Math.Clamp(r0, 0, snap.TotalRows - 1);
        r1 = Math.Clamp(r1, r0, snap.TotalRows - 1);
        c0 = Math.Clamp(c0, 0, snap.TotalVoices - 1);
        c1 = Math.Clamp(c1, c0, snap.TotalVoices - 1);

        int rows = r1 - r0 + 1;
        int cols = c1 - c0 + 1;
        _clipboard = new TrackerRow[cols, rows];
        _clipboardColumnMask = HasBlockSelection ? SelectionColumnMask : TrackerSelectionColumns.All;
        for (int c = 0; c < cols; c++)
            for (int r = 0; r < rows; r++)
                _clipboard[c, r] = snap.ChannelRows[c0 + c][r0 + r];
        HasClipboard = true;
    }

    public void CutSelection()
    {
        CopySelection();
        ClearSelectionBlock();
    }

    public void PasteAtCursor(bool mix = false)
    {
        if (_clipboard is null || Snapshot is not { } snap) return;
        int cols = _clipboard.GetLength(0);
        int rows = _clipboard.GetLength(1);
        var mask = _clipboardColumnMask == 0 ? TrackerSelectionColumns.All : _clipboardColumnMask;
        PushUndoState();

        bool anyChanged = false;
        for (int c = 0; c < cols; c++)
        {
            int dstCh = SelectedChannel + c;
            if (dstCh < 0 || dstCh >= snap.TotalVoices) continue;
            for (int r = 0; r < rows; r++)
            {
                int dstR = SelectedRow + r;
                if (dstR < 0 || dstR >= snap.TotalRows) continue;
                var src = _clipboard[c, r];
                var cur = snap.ChannelRows[dstCh][dstR];
                bool pasteNote = mask.HasFlag(TrackerSelectionColumns.Note)
                    && (!mix || ((cur.Note == 0 || cur.Note == Gt2Constants.NoteRest) && src.Note != 0 && src.Note != Gt2Constants.NoteRest));
                bool pasteInst = mask.HasFlag(TrackerSelectionColumns.Inst)
                    && (!mix || (cur.Inst == 0 && src.Inst > 0));
                bool pasteFx = mask.HasFlag(TrackerSelectionColumns.Fx)
                    && (!mix || (cur.Cmd == 0 && cur.Data == 0 && (src.Cmd != 0 || src.Data != 0)));
                if (!pasteNote && !pasteInst && !pasteFx)
                    continue;

                var ov = GetOrCreateOverride(dstCh, dstR);
                if (pasteNote) ov.Note = src.Note;
                if (pasteInst) ov.Inst = src.Inst;
                if (pasteFx)
                {
                    ov.Cmd = src.Cmd;
                    ov.Data = src.Data;
                }
                anyChanged = true;
            }
        }
        if (anyChanged)
            CommitLiveEdit(advanceRow: false, mix ? "Mix Paste" : "Paste");
        else
            DiscardPendingUndo();
    }

    public void FloodSelection()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0) return;

        if (HasBlockSelection)
        {
            var (r0, r1, c0, c1) = GetEffectiveSelectionRange();
            r0 = Math.Clamp(r0, 0, snap.TotalRows - 1);
            r1 = Math.Clamp(r1, r0, snap.TotalRows - 1);
            c0 = Math.Clamp(c0, 0, snap.TotalVoices - 1);
            c1 = Math.Clamp(c1, c0, snap.TotalVoices - 1);
            if (r1 <= r0) return;

            var mask = SelectionColumnMask == 0 ? TrackerSelectionColumns.All : SelectionColumnMask;
            PushUndoState();
            for (int ch = c0; ch <= c1; ch++)
            {
                var src = snap.ChannelRows[ch][r0];
                for (int r = r0 + 1; r <= r1; r++)
                {
                    var ov = GetOrCreateOverride(ch, r);
                    if (mask.HasFlag(TrackerSelectionColumns.Note)) ov.Note = src.Note;
                    if (mask.HasFlag(TrackerSelectionColumns.Inst)) ov.Inst = src.Inst;
                    if (mask.HasFlag(TrackerSelectionColumns.Fx)) { ov.Cmd = src.Cmd; ov.Data = src.Data; }
                }
            }
            CommitLiveEdit(advanceRow: false, "Flood Selection");
        }
        else if (_clipboard is not null)
        {
            int clipCols = _clipboard.GetLength(0);
            int clipRows = Math.Max(1, _clipboard.GetLength(1));
            var mask = _clipboardColumnMask == 0 ? TrackerSelectionColumns.All : _clipboardColumnMask;
            var (patStart, patEnd) = GetActivePatternBounds(snap, SelectedChannel, SelectedRow, FocusedPatternStartRow, FocusedPatternLength);
            int startRow = Math.Clamp(SelectedRow, patStart, patEnd);
            PushUndoState();

            for (int c = 0; c < clipCols; c++)
            {
                int dstCh = SelectedChannel + c;
                if (dstCh < 0 || dstCh >= snap.TotalVoices) continue;
                for (int r = startRow; r <= patEnd; r++)
                {
                    var src = _clipboard[c, (r - startRow) % clipRows];
                    var ov = GetOrCreateOverride(dstCh, r);
                    if (mask.HasFlag(TrackerSelectionColumns.Note)) ov.Note = src.Note;
                    if (mask.HasFlag(TrackerSelectionColumns.Inst)) ov.Inst = src.Inst;
                    if (mask.HasFlag(TrackerSelectionColumns.Fx)) { ov.Cmd = src.Cmd; ov.Data = src.Data; }
                }
            }
            CommitLiveEdit(advanceRow: false, "Flood Clipboard");
        }
    }

    public void ClearSelectionBlock()
    {
        if (Snapshot is not { } snap) return;
        if (!HasBlockSelection)
        {
            EditClearCurrentSubColumn();
            return;
        }

        PushUndoState();
        var (r0, r1, c0, c1) = GetEffectiveSelectionRange();
        var mask = SelectionColumnMask == 0 ? TrackerSelectionColumns.All : SelectionColumnMask;
        for (int ch = c0; ch <= c1; ch++)
        {
            if (ch < 0 || ch >= snap.TotalVoices) continue;
            for (int r = r0; r <= r1; r++)
            {
                if (r < 0 || r >= snap.TotalRows) continue;
                var ov = GetOrCreateOverride(ch, r);
                if (mask.HasFlag(TrackerSelectionColumns.Note))
                    ov.Note = Gt2Constants.NoteRest;
                if (mask.HasFlag(TrackerSelectionColumns.Inst))
                    ov.Inst = 0;
                if (mask.HasFlag(TrackerSelectionColumns.Fx))
                {
                    ov.Cmd = 0;
                    ov.Data = 0;
                }
            }
        }
        ClearBlockSelection();
        CommitLiveEdit(advanceRow: false, "Clear Block");
    }

    public void TransposeSelection(int semitones)
    {
        if (semitones == 0 || Snapshot is not { } snap) return;
        var (r0, r1, c0, c1) = GetEffectiveSelectionRange();
        bool changed = false;
        PushUndoState();

        for (int ch = c0; ch <= c1; ch++)
        {
            if (ch < 0 || ch >= snap.TotalVoices) continue;
            for (int r = r0; r <= r1; r++)
            {
                if (r < 0 || r >= snap.TotalRows) continue;
                var cur = snap.ChannelRows[ch][r];
                if (cur.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                {
                    byte next = (byte)Math.Clamp(cur.Note + semitones, Gt2Constants.NoteMin, Gt2Constants.NoteMax);
                    if (next != cur.Note)
                    {
                        var ov = GetOrCreateOverride(ch, r);
                        ov.Note = next;
                        changed = true;
                    }
                }
            }
        }

        if (changed)
            CommitLiveEdit(advanceRow: false, "Transpose");
        else
            DiscardPendingUndo();
    }

    public void InterpolateFxInSelection()
    {
        if (Snapshot is not { } snap) return;
        var (r0, r1, c0, c1) = GetEffectiveSelectionRange();
        if (r1 - r0 < 2) return;

        PushUndoState();
        bool any = false;
        for (int ch = c0; ch <= c1; ch++)
        {
            if (ch < 0 || ch >= snap.TotalVoices) continue;
            var startCell = snap.ChannelRows[ch][r0];
            var endCell = snap.ChannelRows[ch][r1];
            byte cmd = startCell.Cmd != 0 ? startCell.Cmd : endCell.Cmd;
            if (cmd == 0) continue;

            bool nibbleWise = cmd is Gt2Constants.CmdSetAd or Gt2Constants.CmdSetSr or Gt2Constants.CmdStopFilter;
            double v0 = startCell.Data;
            double v1 = endCell.Data;
            int hi0 = (startCell.Data >> 4) & 0x0F, hi1 = (endCell.Data >> 4) & 0x0F;
            int lo0 = startCell.Data & 0x0F, lo1 = endCell.Data & 0x0F;
            int span = r1 - r0;
            for (int r = r0; r <= r1; r++)
            {
                double t = (r - r0) / (double)span;
                byte val = nibbleWise
                    ? (byte)((Math.Clamp((int)Math.Round(hi0 + (hi1 - hi0) * t), 0, 15) << 4)
                             | Math.Clamp((int)Math.Round(lo0 + (lo1 - lo0) * t), 0, 15))
                    : (byte)Math.Clamp((int)Math.Round(v0 + (v1 - v0) * t), 0, 255);
                var ov = GetOrCreateOverride(ch, r);
                ov.Cmd = cmd;
                ov.Data = val;
                any = true;
            }
        }

        if (any)
            CommitLiveEdit(advanceRow: false, "Interpolate FX");
        else
            DiscardPendingUndo();
    }

    public void InsertRowOnCurrentVoice(bool allVoices = false)
    {
        if (Snapshot is not { } snap || SelectedChannel < 0 || SelectedChannel >= snap.TotalVoices || snap.TotalRows <= 0) return;
        int startR = Math.Clamp(SelectedRow, 0, snap.TotalRows - 1);

        PushUndoState();
        int c0 = allVoices ? 0 : SelectedChannel;
        int c1 = allVoices ? snap.TotalVoices - 1 : SelectedChannel;
        bool anyChanged = false;
        for (int ch = c0; ch <= c1; ch++)
        {
            if (!TryGetActivePatternBounds(snap, ch, startR, out int patStart, out int patEnd))
                continue;
            if (startR < patStart || startR > patEnd)
                continue;
            var col = snap.ChannelRows[ch];
            for (int r = patEnd; r > startR; r--)
            {
                var prev = col[r - 1];
                var ov = GetOrCreateOverride(ch, r);
                ov.Note = prev.Note;
                ov.Inst = prev.Inst;
                ov.Cmd = prev.Cmd;
                ov.Data = prev.Data;
            }
            var blank = GetOrCreateOverride(ch, startR);
            blank.Note = Gt2Constants.NoteRest;
            blank.Inst = 0;
            blank.Cmd = 0;
            blank.Data = 0;
            anyChanged = true;
        }
        if (anyChanged)
            CommitLiveEdit(advanceRow: false, allVoices ? "Insert Row (All Voices)" : "Insert Row");
        else
            DiscardPendingUndo();
    }

    public void DeleteRowOnCurrentVoice(bool allVoices = false)
    {
        if (Snapshot is not { } snap || SelectedChannel < 0 || SelectedChannel >= snap.TotalVoices || snap.TotalRows <= 0) return;
        int startR = Math.Clamp(SelectedRow, 0, snap.TotalRows - 1);

        PushUndoState();
        int c0 = allVoices ? 0 : SelectedChannel;
        int c1 = allVoices ? snap.TotalVoices - 1 : SelectedChannel;
        bool anyChanged = false;
        for (int ch = c0; ch <= c1; ch++)
        {
            if (!TryGetActivePatternBounds(snap, ch, startR, out int patStart, out int patEnd))
                continue;
            if (startR < patStart || startR > patEnd)
                continue;
            var col = snap.ChannelRows[ch];
            for (int r = startR; r < patEnd; r++)
            {
                var next = col[r + 1];
                var ov = GetOrCreateOverride(ch, r);
                ov.Note = next.Note;
                ov.Inst = next.Inst;
                ov.Cmd = next.Cmd;
                ov.Data = next.Data;
            }
            var tail = GetOrCreateOverride(ch, patEnd);
            tail.Note = Gt2Constants.NoteRest;
            tail.Inst = 0;
            tail.Cmd = 0;
            tail.Data = 0;
            anyChanged = true;
        }
        if (anyChanged)
            CommitLiveEdit(advanceRow: false, allVoices ? "Delete Row (All Voices)" : "Delete Row");
        else
            DiscardPendingUndo();
    }

    public void ApplyInstrumentFromDock(int instId, bool forceAssign = false)
    {
        FocusInstrument(instId);
        if (Snapshot is not { } snap)
            return;
        if (!forceAssign && (!IsEditMode || SelectedSubColumn is not (TrackerSubColumn.InstHi or TrackerSubColumn.InstLo)))
            return;
        if (SelectedChannel < 0 || SelectedChannel >= snap.TotalVoices || SelectedRow < 0 || SelectedRow >= snap.TotalRows)
            return;

        byte clamped = (byte)Math.Clamp(instId, 1, Gt2Constants.MaxInstruments);
        PushUndoState();
        bool changed = false;

        if (HasBlockSelection)
        {
            var (r0, r1, c0, c1) = GetEffectiveSelectionRange();
            r0 = Math.Clamp(r0, 0, snap.TotalRows - 1);
            r1 = Math.Clamp(r1, r0, snap.TotalRows - 1);
            c0 = Math.Clamp(c0, 0, snap.TotalVoices - 1);
            c1 = Math.Clamp(c1, c0, snap.TotalVoices - 1);
            for (int ch = c0; ch <= c1; ch++)
            {
                for (int r = r0; r <= r1; r++)
                {
                    if (snap.ChannelRows[ch][r].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                    {
                        var ov = GetOrCreateOverride(ch, r);
                        ov.Inst = clamped;
                        changed = true;
                    }
                }
            }
        }

        if (!changed)
        {
            var ov = GetOrCreateOverride(SelectedChannel, SelectedRow);
            ov.Inst = clamped;
        }

        var cell = snap.ChannelRows[SelectedChannel][SelectedRow];
        if (!_preview.IsPlaying && cell.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax && snap.FindInstrument(clamped) is { } ins)
        {
            int midiPitch = Math.Clamp((cell.Note - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset, 12, 108);
            PreviewAudioService.AuditionSidInstrument(ins, midiPitch, _session.Is6581, _session.Multispeed, 0.24f);
        }

        CommitLiveEdit(advanceRow: false, "Assign Instrument");
    }

    public void StepEditOctave(int delta)
        => EditOctave = Math.Clamp(EditOctave + delta, 1, 6);

    public void EditSetNote(byte gt2Note, bool applyCurrentInst = true, float velocity = 1.0f, float autoReleaseSec = 0.24f)
    {
        if (Snapshot is not { } snap || SelectedChannel < 0 || SelectedChannel >= snap.TotalVoices || SelectedRow < 0 || SelectedRow >= snap.TotalRows)
            return;

        int targetCh = SelectedChannel;
        int targetRow = SelectedRow;
        bool advanceRow = true;

        if (gt2Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
        {
            byte capInst = (byte)Math.Clamp(FocusedInstrumentId > 0 ? FocusedInstrumentId : 1, 1, Gt2Constants.MaxInstruments);
            RecordCapturedNote(gt2Note, capInst);

            if (IsPolyChordMode)
            {
                var now = DateTime.UtcNow;
                if ((now - _lastPolyNoteUtc).TotalMilliseconds < 220)
                {
                    int chipBase = (SelectedChannel / 3) * 3;
                    int nextOffset = ++_polyVoiceOffset;
                    targetCh = Math.Clamp(chipBase + ((SelectedChannel - chipBase + nextOffset) % 3), 0, snap.TotalVoices - 1);
                    targetRow = Math.Clamp(_polyAnchorRow, 0, snap.TotalRows - 1);
                    advanceRow = false;
                }
                else
                {
                    _polyVoiceOffset = 0;
                    _polyAnchorRow = SelectedRow;
                }
                _lastPolyNoteUtc = now;
            }
        }

        PushUndoState();
        var ov = GetOrCreateOverride(targetCh, targetRow);
        ov.Note = gt2Note;
        if (applyCurrentInst && gt2Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
        {
            byte instId = (byte)Math.Clamp(FocusedInstrumentId > 0 ? FocusedInstrumentId : 1, 1, Gt2Constants.MaxInstruments);
            ov.Inst = instId;
            if (snap.FindInstrument(instId) is { } ins)
            {
                int midiPitch = Math.Clamp((gt2Note - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset, 12, 108);
                PreviewAudioService.AuditionSidInstrument(ins, midiPitch, _session.Is6581, _session.Multispeed, autoReleaseSec, velocity);
            }
        }
        else if (gt2Note is Gt2Constants.NoteKeyOff or Gt2Constants.NoteRest)
        {
            ov.Inst = 0;
        }

        bool isPlaying = _preview.IsPlaying || PreviewAudioService.GetStatus().IsPlaying;
        if (isPlaying)
        {
            using (_preview.BeginLiveRecordingEditScope())
                CommitLiveEdit(advanceRow: advanceRow, "Edit Note");
        }
        else
        {
            CommitLiveEdit(advanceRow: advanceRow, "Edit Note");
        }
    }

    private void RecordCapturedNote(byte gt2Note, byte inst)
    {
        if (gt2Note is < Gt2Constants.NoteMin or > Gt2Constants.NoteMax)
            return;
        _captureRing.Add((DateTime.UtcNow, gt2Note, inst));
        while (_captureRing.Count > 32)
            _captureRing.RemoveAt(0);
        HasCapturedNotes = _captureRing.Count > 0;
    }

    public int CaptureRecentNotesToCursor()
    {
        if (Snapshot is not { } snap || SelectedChannel < 0 || SelectedChannel >= snap.TotalVoices || SelectedRow < 0 || SelectedRow >= snap.TotalRows)
            return 0;

        DateTime cutoff = DateTime.UtcNow.AddSeconds(-60);
        var recent = _captureRing.Where(x => x.AtUtc >= cutoff).TakeLast(16).ToList();
        if (recent.Count == 0)
        {
            _captureRing.Clear();
            HasCapturedNotes = false;
            return 0;
        }

        int step = Math.Max(1, EditStep);
        int ch = SelectedChannel;
        int written = 0;
        PushUndoState();

        for (int i = 0; i < recent.Count; i++)
        {
            int row = SelectedRow + i * step;
            if (row < 0 || row >= snap.TotalRows)
                break;
            var ov = GetOrCreateOverride(ch, row);
            ov.Note = recent[i].Gt2Note;
            ov.Inst = recent[i].Inst;
            written++;
        }

        if (written > 0)
            CommitLiveEdit(advanceRow: false, "Capture Notes");
        else
            DiscardPendingUndo();
        return written;
    }

    public void EditClearCurrentSubColumn()
    {
        if (Snapshot is not { } snap || SelectedChannel < 0 || SelectedChannel >= snap.TotalVoices || SelectedRow < 0 || SelectedRow >= snap.TotalRows)
            return;

        PushUndoState();
        var ov = GetOrCreateOverride(SelectedChannel, SelectedRow);
        switch (SelectedSubColumn)
        {
            case TrackerSubColumn.Note:
                ov.Note = Gt2Constants.NoteRest;
                ov.Inst = 0;
                CommitLiveEdit(advanceRow: true, "Clear Cell");
                break;
            case TrackerSubColumn.InstHi:
            case TrackerSubColumn.InstLo:
                ov.Inst = 0;
                CommitLiveEdit(advanceRow: false, "Clear Cell");
                break;
            case TrackerSubColumn.FxCmd:
            case TrackerSubColumn.FxDataHi:
            case TrackerSubColumn.FxDataLo:
                ov.Cmd = 0;
                ov.Data = 0;
                CommitLiveEdit(advanceRow: false, "Clear Cell");
                break;
        }
    }

    public void EditHexNibble(byte nibble)
    {
        if (Snapshot is not { } snap || SelectedChannel < 0 || SelectedChannel >= snap.TotalVoices || SelectedRow < 0 || SelectedRow >= snap.TotalRows)
            return;

        nibble = (byte)(nibble & 0x0F);
        var cur = snap.ChannelRows[SelectedChannel][SelectedRow];
        PushUndoState();
        var ov = GetOrCreateOverride(SelectedChannel, SelectedRow);

        switch (SelectedSubColumn)
        {
            case TrackerSubColumn.InstHi:
            {
                byte next = (byte)Math.Clamp((nibble << 4) | (cur.Inst & 0x0F), 0, Gt2Constants.MaxInstruments);
                ov.Inst = next;
                SelectedSubColumn = TrackerSubColumn.InstLo;
                CommitLiveEdit(advanceRow: false, "Edit Hex");
                break;
            }
            case TrackerSubColumn.InstLo:
            {
                byte next = (byte)Math.Clamp((cur.Inst & 0xF0) | nibble, 0, Gt2Constants.MaxInstruments);
                ov.Inst = next;
                SelectedSubColumn = TrackerSubColumn.InstHi;
                CommitLiveEdit(advanceRow: true, "Edit Hex");
                break;
            }
            case TrackerSubColumn.FxCmd:
            {
                ov.Cmd = nibble;
                SelectedSubColumn = TrackerSubColumn.FxDataHi;
                CommitLiveEdit(advanceRow: false, "Edit Hex");
                break;
            }
            case TrackerSubColumn.FxDataHi:
            {
                ov.Data = (byte)((nibble << 4) | (cur.Data & 0x0F));
                SelectedSubColumn = TrackerSubColumn.FxDataLo;
                CommitLiveEdit(advanceRow: false, "Edit Hex");
                break;
            }
            case TrackerSubColumn.FxDataLo:
            {
                ov.Data = (byte)((cur.Data & 0xF0) | nibble);
                SelectedSubColumn = TrackerSubColumn.FxCmd;
                CommitLiveEdit(advanceRow: true, "Edit Hex");
                break;
            }
        }
    }

    public void EditFxCommand(byte cmd)
    {
        if (Snapshot is not { } snap || SelectedChannel < 0 || SelectedChannel >= snap.TotalVoices || SelectedRow < 0 || SelectedRow >= snap.TotalRows)
            return;

        var cur = snap.ChannelRows[SelectedChannel][SelectedRow];
        PushUndoState();
        var ov = GetOrCreateOverride(SelectedChannel, SelectedRow);
        ov.Cmd = cmd;
        if (cmd is Gt2Constants.CmdNoteDelay or Gt2Constants.CmdNoteCut && cur.Data == 0)
            ov.Data = 0x02;
        SelectedSubColumn = TrackerSubColumn.FxDataHi;
        CommitLiveEdit(advanceRow: false, "Edit FX");
    }

    public void ResetSelectedCellOverride()
    {
        int idx = _session.TrackerOverrides.FindIndex(o => o.Channel == SelectedChannel && o.Row == SelectedRow);
        if (idx < 0) return;
        PushUndoState();
        _session.TrackerOverrides.RemoveAt(idx);

        var activeArr = GetActiveMutableArrangement();
        var baseArr = _session.TrackerBaselineArrangement;
        if (Snapshot is { } snap && (activeArr ?? baseArr) is { Patterns.Count: > 0 } arr)
        {
            var entry = snap.FindOrderEntryAtRow(SelectedChannel, SelectedRow);
            if (entry is not null && SelectedRow >= entry.StartRow && SelectedRow < entry.EndRow
                && baseArr is not null
                && entry.PatternId >= 0 && entry.PatternId < baseArr.Patterns.Count
                && entry.PatternId < arr.Patterns.Count)
            {
                int patRow = (SelectedRow - entry.StartRow) % Math.Max(1, entry.PatternLength);
                var baseRows = baseArr.GetPatternRows(entry.PatternId);
                if (patRow >= 0 && patRow < baseRows.Count && patRow < arr.Patterns[entry.PatternId].RowCount)
                {
                    var patCell = baseRows[patRow];
                    if (activeArr is not null)
                    {
                        activeArr.SetPatternRow(entry.PatternId, patRow, patCell);
                        _session.PropagatePatternRowToSnapshot(snap, entry.PatternId, patRow, patCell, skipCh: -1, skipRow: -1);
                        RebuildSnapshotImmediate(activeArr, snap.ChannelRows, snap.TotalRows);
                    }
                    else
                    {
                        RebuildSnapshotImmediate(arr);
                    }
                }
            }
            else
            {
                RebuildSnapshotImmediate(arr);
            }
        }

        RebuildOverrideLookup();
        UpdateCellSummary();
        _session.MarkDirty();
        _session.NotifyTrackerOverridesChanged();
        VisualsChanged?.Invoke();
        CommitPendingUndo("Reset Cell");
    }

    public void ResetAllOverrides()
    {
        if (_session.TrackerOverrides.Count == 0 && _bypassedEditedArrangement is null) return;
        PushUndoState();
        _session.TrackerOverrides.Clear();
        _pendingEditedCells.Clear();
        if (_session.TrackerBaselineArrangement is { } baseArr)
        {
            if (GetActiveMutableArrangement() is not null)
                SetActiveMutableArrangement(baseArr.Clone());
            RebuildSnapshotImmediate(baseArr);
            _session.TrackerBaselineArrangement = null;
        }
        else if (GetActiveMutableArrangement() is { Patterns.Count: > 0 } arr)
        {
            RebuildSnapshotImmediate(arr);
        }
        ResetBypassEditsQuietly();
        RebuildOverrideLookup();
        UpdateCellSummary();
        _session.MarkDirty();
        _session.NotifyTrackerOverridesChanged();
        VisualsChanged?.Invoke();
        CommitPendingUndo("Reset All Edits");
    }

    public void Undo()
    {
        if (_session.UndoHistory.Undo())
            _session.MarkDirty();
    }

    public void Redo()
    {
        if (_session.UndoHistory.Redo())
            _session.MarkDirty();
    }

    private void OnUndoHistoryChanged()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
    }

    internal void SyncBypassEditsFromSession(bool clearCachedArrangement)
    {
        if (clearCachedArrangement)
            _bypassedEditedArrangement = null;
        if (BypassEdits == _session.BypassTrackerEdits)
            return;
        _suppressBypassSync = true;
        try { BypassEdits = _session.BypassTrackerEdits; }
        finally { _suppressBypassSync = false; }
    }

    internal void ResetBypassEditsQuietly()
    {
        _bypassedEditedArrangement = null;
        _session.BypassTrackerEdits = false;
        _suppressBypassSync = true;
        try { BypassEdits = false; }
        finally { _suppressBypassSync = false; }
    }

    private void OnTrackerStateRestored(TrackerStateSnapshot state)
    {
        _pendingEditedCells.Clear();
        _pendingUndoBefore = null;
        ResetBypassEditsQuietly();

        SyncSubtunesFromSession();
        if ((GetActiveMutableArrangement() ?? _session.TrackerBaselineArrangement) is { Patterns.Count: > 0 } arr)
        {
            RebuildSnapshotImmediate(arr);
            if (Snapshot is { } rebuiltSnap)
            {
                RebuildInstrumentCards();
                ResolveDrumTrackInstruments(rebuiltSnap);
            }
        }
        else
        {
            if (!_session.IsStandaloneMode && _session.HasMidi)
                PreviewAudioService.PrewarmSidSnapshot(_session.BuildPreviewOptions(includePlan: true));
            RefreshFromPreview();
        }

        if (state.Instruments is not null)
            _preview.NotifySidInstrumentsRefreshed();

        if (Snapshot is { } snap)
        {
            SelectedRow = Math.Clamp(state.SelectedRow, 0, Math.Max(0, snap.TotalRows - 1));
            SelectedChannel = Math.Clamp(state.SelectedChannel, 0, Math.Max(0, snap.TotalVoices - 1));
        }
        RebuildOverrideLookup();
        SyncBookmarksCollection();
        OnPropertyChanged(nameof(StandaloneBpmText));
        OnPropertyChanged(nameof(StandaloneMeterText));
        OnPropertyChanged(nameof(SelectedColumnPatternLengthLabel));
        OnPropertyChanged(nameof(SelectedColumnPatternLengthIndex));
        SyncFocusedPatternFromSelection();
        UpdateCellSummary();
        VisualsChanged?.Invoke();
    }

    private void PushUndoState()
    {
        _pendingEditedCells.Clear();
        _session.EnsureTrackerBaselineArrangement(Snapshot);
        _pendingUndoBefore = _session.CaptureTrackerState();
    }

    private void DiscardPendingUndo()
    {
        _pendingEditedCells.Clear();
        _pendingUndoBefore = null;
    }

    private void CommitPendingUndo(string label)
    {
        if (_pendingUndoBefore is not { } before)
            return;
        _pendingUndoBefore = null;
        if (_session.UndoHistory.IsRestoring)
            return;
        var after = _session.CaptureTrackerState();
        _session.UndoHistory.Push(new DelegateUndoCommand(
            label,
            undo: () => _session.RestoreTrackerState(before),
            redo: () => _session.RestoreTrackerState(after)));
    }

    private TrackerCellOverride GetOrCreateOverride(int ch, int row)
    {
        _pendingEditedCells.Add((ch, row));
        var existing = _session.TrackerOverrides.FirstOrDefault(o => o.Channel == ch && o.Row == row);
        if (existing is not null) return existing;
        var created = new TrackerCellOverride { Channel = ch, Row = row };
        _session.TrackerOverrides.Add(created);
        return created;
    }

    private void CommitLiveEdit(bool advanceRow, string? undoLabel = "Edit Cells")
    {
        if (Snapshot is { } snap)
        {
            var editedCells = _pendingEditedCells.ToList();
            _pendingEditedCells.Clear();
            bool updatedArr = _session.ApplyEditedCellsToArrangementAndSnapshot(snap, editedCells);
            if (updatedArr && GetActiveMutableArrangement() is { Patterns.Count: > 0 } arr)
            {
                int arrTotalRows = 0;
                for (int ch = 0; ch < snap.TotalVoices && ch < arr.ChannelOrders.Count; ch++)
                    arrTotalRows = Math.Max(arrTotalRows, arr.GetChannelRowLength(ch));
                arrTotalRows = Math.Max(1, arrTotalRows);
                if (arrTotalRows != snap.TotalRows)
                    RebuildSnapshotImmediate(arr);
                else
                    RebuildSnapshotImmediate(arr, snap.ChannelRows, snap.TotalRows);
            }
            else
            {
                PreviewAudioService.RebuildPreviewTimelineFromSnapshot(snap);
                UpdateBudgetMetrics(snap);
            }
        }
        else
        {
            _pendingEditedCells.Clear();
        }

        RebuildOverrideLookup();
        if (advanceRow && EditStep > 0 && Snapshot is { } s)
            SelectedRow = Math.Clamp(SelectedRow + EditStep, 0, Math.Max(0, s.TotalRows - 1));

        UpdateCellSummary();
        _session.MarkDirty();
        _session.NotifyTrackerOverridesChanged();
        VisualsChanged?.Invoke();
        if (undoLabel is not null)
            CommitPendingUndo(undoLabel);
        else
            _pendingUndoBefore = null;
    }

    private void RebuildOverrideLookup()
    {
        _overrideLookup.Clear();
        foreach (var ov in _session.TrackerOverrides)
            if (ov.HasAnyChange)
                _overrideLookup.Add((ov.Channel, ov.Row));
        OverrideCount = _overrideLookup.Count;
    }
}
