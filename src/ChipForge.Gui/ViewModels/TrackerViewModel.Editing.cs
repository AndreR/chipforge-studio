using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core;
using ChipForge.Gui.Services;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

public sealed partial class TrackerViewModel
{
    public ObservableCollection<string> MidiInDevices { get; } = ["MIDI-In: Aus"];

    [ObservableProperty] private int _selectionAnchorRow = -1;
    [ObservableProperty] private int _selectionAnchorChannel = -1;
    [ObservableProperty] private TrackerSubColumn _selectedSubColumn = TrackerSubColumn.Note;
    [ObservableProperty] private bool _isEditMode;
    [ObservableProperty] private bool _isPolyChordMode;
    [ObservableProperty] private bool _hasCapturedNotes;
    [ObservableProperty] private int _editOctave = 4;
    [ObservableProperty] private int _editStep = 1;
    [ObservableProperty] private int _scaleIndex; // 0 = Off, 1.. = named scales
    [ObservableProperty] private int _midiInDeviceIndex; // 0 = Off, 1.. = WinMM device index + 1
    [ObservableProperty] private int _overrideCount;
    [ObservableProperty] private bool _bypassEdits;
    [ObservableProperty] private bool _canUndo;
    [ObservableProperty] private bool _canRedo;
    [ObservableProperty] private bool _hasClipboard;

    public bool HasBlockSelection => SelectionAnchorRow >= 0 && SelectionAnchorChannel >= 0
        && (SelectionAnchorRow != SelectedRow || SelectionAnchorChannel != SelectedChannel);
    public bool HasOverrides => OverrideCount > 0;
    public string OverrideBadgeText => OverrideCount == 1 ? "1 Edit" : $"{OverrideCount} Edits";

    partial void OnIsEditModeChanged(bool value) => VisualsChanged?.Invoke();
    partial void OnSelectedSubColumnChanged(TrackerSubColumn value) => VisualsChanged?.Invoke();

    partial void OnOverrideCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasOverrides));
        OnPropertyChanged(nameof(OverrideBadgeText));
    }

    partial void OnBypassEditsChanged(bool value)
    {
        _session.BypassTrackerEdits = value;
        _session.NotifyTrackerOverridesChanged();
        if (_session.HasActiveSong && !_preview.IsRendering)
            _preview.RenderAndLoadAsync(_preview.PositionSec, _preview.IsPlaying).FireAndForget(context: "Tracker");
        VisualsChanged?.Invoke();
    }

    private readonly Stack<List<TrackerCellOverride>> _undoStack = new();
    private readonly Stack<List<TrackerCellOverride>> _redoStack = new();
    private readonly HashSet<(int Ch, int Row)> _overrideLookup = [];
    private TrackerRow[,]? _clipboard;

    private DateTime _lastPolyNoteUtc = DateTime.MinValue;
    private int _polyVoiceOffset;
    private int _polyAnchorRow;
    private readonly List<(DateTime AtUtc, byte Gt2Note, byte Inst)> _captureRing = [];

    private static readonly (string Name, int Root, int[] Intervals)[] ScaleDefs =
    [
        ("Skala: Aus", 0, []),
        ("C-Dur", 0, [0, 2, 4, 5, 7, 9, 11]),
        ("A-Moll", 9, [0, 2, 3, 5, 7, 8, 10]),
        ("D-Dorisch", 2, [0, 2, 3, 5, 7, 9, 10]),
        ("G-Mixolydisch", 7, [0, 2, 4, 5, 7, 9, 10]),
        ("E-Phrygisch", 4, [0, 1, 3, 5, 7, 8, 10]),
        ("D-Moll", 2, [0, 2, 3, 5, 7, 8, 10]),
        ("G-Dur", 7, [0, 2, 4, 5, 7, 9, 11]),
        ("F-Dur", 5, [0, 2, 4, 5, 7, 9, 11]),
    ];

    public IReadOnlyList<int> OctaveChoices => [1, 2, 3, 4, 5, 6];
    public IReadOnlyList<int> StepChoices => [0, 1, 2, 4, 8];
    public IReadOnlyList<string> ScaleNames => ScaleDefs.Select(s => s.Name).ToList();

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

    public void RefreshMidiInputDevices()
    {
        MidiInDevices.Clear();
        MidiInDevices.Add("MIDI-In: Aus");
        foreach (var dev in MidiInputService.ListDeviceNames())
            MidiInDevices.Add($"MIDI: {dev}");
        if (MidiInDeviceIndex >= MidiInDevices.Count)
            MidiInDeviceIndex = 0;
    }

    partial void OnMidiInDeviceIndexChanged(int value)
    {
        if (value <= 0)
            _midiIn.Close();
        else
            _midiIn.Open(value - 1);
    }

    private void HandleMidiKeyboardNoteOn(int midiPitch)
    {
        if (Snapshot is not { } snap) return;
        byte gt2Note = (byte)Math.Clamp(Gt2Constants.NoteMin + (midiPitch - Gt2Constants.MidiNoteOffset), Gt2Constants.NoteMin, Gt2Constants.NoteMax);

        if (IsEditMode)
        {
            if (_preview.IsPlaying)
            {
                // Real-time quantized recording onto current playhead row
                int liveRow = snap.RowForTime(_preview.PositionSec);
                SelectedRow = liveRow;
                PushUndoState();
                var ov = GetOrCreateOverride(SelectedChannel, liveRow);
                ov.Note = gt2Note;
                ov.Inst = (byte)Math.Clamp(FocusedInstrumentId > 0 ? FocusedInstrumentId : 1, 1, Gt2Constants.MaxInstruments);
                CommitLiveEdit(advanceRow: false);
            }
            else
            {
                // Step-recording with automatic EditStep advance & SID audition
                EditSetNote(gt2Note, applyCurrentInst: true);
            }
        }
        else
        {
            int instId = FocusedInstrumentId > 0 ? FocusedInstrumentId : 1;
            RecordCapturedNote(gt2Note, (byte)Math.Clamp(instId, 1, Gt2Constants.MaxInstruments));
            if (!_preview.IsPlaying && snap.FindInstrument(instId) is { } ins)
                PreviewAudioService.AuditionSidInstrument(ins, midiPitch, _session.Is6581, _session.Multispeed, 0.25f);
        }
    }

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

    public void SelectCell(int row, int channel, TrackerSubColumn subCol, bool seekIfRequested = false, bool extendSelection = false)
    {
        if (extendSelection)
        {
            if (SelectionAnchorRow < 0 || SelectionAnchorChannel < 0)
            {
                SelectionAnchorRow = SelectedRow;
                SelectionAnchorChannel = SelectedChannel;
            }
        }
        else
        {
            ClearBlockSelection();
        }
        SelectedSubColumn = subCol;
        SelectCell(row, channel, seekIfRequested);
    }

    public void ClearBlockSelection()
    {
        SelectionAnchorRow = -1;
        SelectionAnchorChannel = -1;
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
        CommitLiveEdit(advanceRow: false);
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

    public void PasteAtCursor()
    {
        if (_clipboard is null || Snapshot is not { } snap) return;
        int cols = _clipboard.GetLength(0);
        int rows = _clipboard.GetLength(1);
        PushUndoState();

        for (int c = 0; c < cols; c++)
        {
            int dstCh = SelectedChannel + c;
            if (dstCh < 0 || dstCh >= snap.TotalVoices) continue;
            for (int r = 0; r < rows; r++)
            {
                int dstR = SelectedRow + r;
                if (dstR < 0 || dstR >= snap.TotalRows) continue;
                var src = _clipboard[c, r];
                var ov = GetOrCreateOverride(dstCh, dstR);
                ov.Note = src.Note;
                ov.Inst = src.Inst;
                ov.Cmd = src.Cmd;
                ov.Data = src.Data;
            }
        }
        CommitLiveEdit(advanceRow: false);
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
        for (int ch = c0; ch <= c1; ch++)
        {
            if (ch < 0 || ch >= snap.TotalVoices) continue;
            for (int r = r0; r <= r1; r++)
            {
                if (r < 0 || r >= snap.TotalRows) continue;
                var ov = GetOrCreateOverride(ch, r);
                ov.Note = Gt2Constants.NoteRest;
                ov.Inst = 0;
                ov.Cmd = 0;
                ov.Data = 0;
            }
        }
        ClearBlockSelection();
        CommitLiveEdit(advanceRow: false);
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
            CommitLiveEdit(advanceRow: false);
        else if (_undoStack.Count > 0)
        {
            _undoStack.Pop();
            UpdateUndoFlags();
        }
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

            double v0 = startCell.Data;
            double v1 = endCell.Data;
            int span = r1 - r0;
            for (int r = r0; r <= r1; r++)
            {
                double t = (r - r0) / (double)span;
                byte val = (byte)Math.Clamp((int)Math.Round(v0 + (v1 - v0) * t), 0, 255);
                var ov = GetOrCreateOverride(ch, r);
                ov.Cmd = cmd;
                ov.Data = val;
                any = true;
            }
        }

        if (any)
            CommitLiveEdit(advanceRow: false);
        else if (_undoStack.Count > 0)
        {
            _undoStack.Pop();
            UpdateUndoFlags();
        }
    }

    public void InsertRowOnCurrentVoice()
    {
        if (Snapshot is not { } snap || SelectedChannel < 0 || SelectedChannel >= snap.TotalVoices) return;
        int ch = SelectedChannel;
        int startR = Math.Clamp(SelectedRow, 0, snap.TotalRows - 1);
        var col = snap.ChannelRows[ch];

        PushUndoState();
        for (int r = snap.TotalRows - 1; r > startR; r--)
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
        CommitLiveEdit(advanceRow: false);
    }

    public void DeleteRowOnCurrentVoice()
    {
        if (Snapshot is not { } snap || SelectedChannel < 0 || SelectedChannel >= snap.TotalVoices) return;
        int ch = SelectedChannel;
        int startR = Math.Clamp(SelectedRow, 0, snap.TotalRows - 1);
        var col = snap.ChannelRows[ch];

        PushUndoState();
        for (int r = startR; r < snap.TotalRows - 1; r++)
        {
            var next = col[r + 1];
            var ov = GetOrCreateOverride(ch, r);
            ov.Note = next.Note;
            ov.Inst = next.Inst;
            ov.Cmd = next.Cmd;
            ov.Data = next.Data;
        }
        var tail = GetOrCreateOverride(ch, snap.TotalRows - 1);
        tail.Note = Gt2Constants.NoteRest;
        tail.Inst = 0;
        tail.Cmd = 0;
        tail.Data = 0;
        CommitLiveEdit(advanceRow: false);
    }

    public void ApplyInstrumentFromDock(int instId)
    {
        FocusInstrument(instId);
        if (!IsEditMode || Snapshot is not { } snap)
            return;
        if (SelectedSubColumn is not (TrackerSubColumn.InstHi or TrackerSubColumn.InstLo))
            return;
        if (SelectedChannel < 0 || SelectedChannel >= snap.TotalVoices || SelectedRow < 0 || SelectedRow >= snap.TotalRows)
            return;

        byte clamped = (byte)Math.Clamp(instId, 1, Gt2Constants.MaxInstruments);
        PushUndoState();
        var ov = GetOrCreateOverride(SelectedChannel, SelectedRow);
        ov.Inst = clamped;

        var cell = snap.ChannelRows[SelectedChannel][SelectedRow];
        if (!_preview.IsPlaying && cell.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax && snap.FindInstrument(clamped) is { } ins)
        {
            int midiPitch = Math.Clamp((cell.Note - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset, 12, 108);
            PreviewAudioService.AuditionSidInstrument(ins, midiPitch, _session.Is6581, _session.Multispeed, 0.24f);
        }

        CommitLiveEdit(advanceRow: false);
    }

    public void StepEditOctave(int delta)
        => EditOctave = Math.Clamp(EditOctave + delta, 1, 6);

    public void EditSetNote(byte gt2Note, bool applyCurrentInst = true)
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
            if (!_preview.IsPlaying && snap.FindInstrument(instId) is { } ins)
            {
                int midiPitch = Math.Clamp((gt2Note - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset, 12, 108);
                PreviewAudioService.AuditionSidInstrument(ins, midiPitch, _session.Is6581, _session.Multispeed, 0.24f);
            }
        }
        else if (gt2Note is Gt2Constants.NoteKeyOff or Gt2Constants.NoteRest)
        {
            ov.Inst = 0;
        }

        CommitLiveEdit(advanceRow: advanceRow);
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
            CommitLiveEdit(advanceRow: false);
        else if (_undoStack.Count > 0)
        {
            _undoStack.Pop();
            UpdateUndoFlags();
        }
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
                CommitLiveEdit(advanceRow: true);
                break;
            case TrackerSubColumn.InstHi:
            case TrackerSubColumn.InstLo:
                ov.Inst = 0;
                CommitLiveEdit(advanceRow: false);
                break;
            case TrackerSubColumn.FxCmd:
            case TrackerSubColumn.FxDataHi:
            case TrackerSubColumn.FxDataLo:
                ov.Cmd = 0;
                ov.Data = 0;
                CommitLiveEdit(advanceRow: false);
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
                CommitLiveEdit(advanceRow: false);
                break;
            }
            case TrackerSubColumn.InstLo:
            {
                byte next = (byte)Math.Clamp((cur.Inst & 0xF0) | nibble, 0, Gt2Constants.MaxInstruments);
                ov.Inst = next;
                SelectedSubColumn = TrackerSubColumn.InstHi;
                CommitLiveEdit(advanceRow: true);
                break;
            }
            case TrackerSubColumn.FxCmd:
            {
                ov.Cmd = nibble;
                SelectedSubColumn = TrackerSubColumn.FxDataHi;
                CommitLiveEdit(advanceRow: false);
                break;
            }
            case TrackerSubColumn.FxDataHi:
            {
                ov.Data = (byte)((nibble << 4) | (cur.Data & 0x0F));
                SelectedSubColumn = TrackerSubColumn.FxDataLo;
                CommitLiveEdit(advanceRow: false);
                break;
            }
            case TrackerSubColumn.FxDataLo:
            {
                ov.Data = (byte)((cur.Data & 0xF0) | nibble);
                SelectedSubColumn = TrackerSubColumn.FxCmd;
                CommitLiveEdit(advanceRow: true);
                break;
            }
        }
    }

    public void ResetSelectedCellOverride()
    {
        int idx = _session.TrackerOverrides.FindIndex(o => o.Channel == SelectedChannel && o.Row == SelectedRow);
        if (idx < 0) return;
        PushUndoState();
        _session.TrackerOverrides.RemoveAt(idx);
        RebuildOverrideLookup();
        _session.NotifyTrackerOverridesChanged();
        if (_session.HasActiveSong && !_preview.IsRendering)
            _preview.RenderAndLoadAsync(_preview.PositionSec, _preview.IsPlaying).FireAndForget(context: "Tracker");
        VisualsChanged?.Invoke();
    }

    public void ResetAllOverrides()
    {
        if (_session.TrackerOverrides.Count == 0) return;
        PushUndoState();
        _session.TrackerOverrides.Clear();
        RebuildOverrideLookup();
        _session.NotifyTrackerOverridesChanged();
        if (_session.HasActiveSong && !_preview.IsRendering)
            _preview.RenderAndLoadAsync(_preview.PositionSec, _preview.IsPlaying).FireAndForget(context: "Tracker");
        VisualsChanged?.Invoke();
    }

    public void Undo()
    {
        if (_undoStack.Count == 0) return;
        _redoStack.Push(CloneOverrides(_session.TrackerOverrides));
        RestoreOverrides(_undoStack.Pop());
    }

    public void Redo()
    {
        if (_redoStack.Count == 0) return;
        _undoStack.Push(CloneOverrides(_session.TrackerOverrides));
        RestoreOverrides(_redoStack.Pop());
    }

    private void PushUndoState()
    {
        _undoStack.Push(CloneOverrides(_session.TrackerOverrides));
        if (_undoStack.Count > 100)
        {
            var items = _undoStack.ToArray();
            _undoStack.Clear();
            for (int i = Math.Min(items.Length - 1, 99); i >= 0; i--)
                _undoStack.Push(items[i]);
        }
        _redoStack.Clear();
        UpdateUndoFlags();
    }

    private void RestoreOverrides(List<TrackerCellOverride> state)
    {
        _session.TrackerOverrides.Clear();
        _session.TrackerOverrides.AddRange(state);
        RebuildOverrideLookup();
        UpdateUndoFlags();
        _session.NotifyTrackerOverridesChanged();
        if (_session.HasActiveSong && !_preview.IsRendering)
            _preview.RenderAndLoadAsync(_preview.PositionSec, _preview.IsPlaying).FireAndForget(context: "Tracker");
        VisualsChanged?.Invoke();
    }

    private TrackerCellOverride GetOrCreateOverride(int ch, int row)
    {
        var existing = _session.TrackerOverrides.FirstOrDefault(o => o.Channel == ch && o.Row == row);
        if (existing is not null) return existing;
        var created = new TrackerCellOverride { Channel = ch, Row = row };
        _session.TrackerOverrides.Add(created);
        return created;
    }

    private void CommitLiveEdit(bool advanceRow)
    {
        if (Snapshot is { } snap)
        {
            TrackerCellOverride.ApplyTo(snap.ChannelRows, _session.TrackerOverrides);
            UpdateBudgetMetrics(snap);
        }

        RebuildOverrideLookup();
        UpdateUndoFlags();
        if (advanceRow && EditStep > 0 && Snapshot is { } s)
            SelectedRow = Math.Clamp(SelectedRow + EditStep, 0, Math.Max(0, s.TotalRows - 1));

        UpdateCellSummary();
        _session.NotifyTrackerOverridesChanged();
        VisualsChanged?.Invoke();
    }

    private void RebuildOverrideLookup()
    {
        _overrideLookup.Clear();
        foreach (var ov in _session.TrackerOverrides)
            if (ov.HasAnyChange)
                _overrideLookup.Add((ov.Channel, ov.Row));
        OverrideCount = _overrideLookup.Count;
    }

    private void UpdateUndoFlags()
    {
        CanUndo = _undoStack.Count > 0;
        CanRedo = _redoStack.Count > 0;
    }

    private static List<TrackerCellOverride> CloneOverrides(List<TrackerCellOverride> list)
        => list.Select(o => o.Clone()).ToList();
}
