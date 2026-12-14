using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

public sealed partial class TrackerViewModel
{
    public ObservableCollection<TrackerBookmark> Bookmarks { get; } = [];
    public ObservableCollection<string> SubtuneNames { get; } = ["00 Main"];

    [ObservableProperty] private int _selectedSubtuneIndex;
    [ObservableProperty] private bool _isRenamingSubtune;
    [ObservableProperty] private string _subtuneRenameText = "";
    [ObservableProperty] private bool _metronomeEnabled;
    [ObservableProperty] private bool _isBeatPulseActive;

    public bool HasBookmarks => Bookmarks.Count > 0;
    public string StandaloneBpmText => _session.StandaloneSong is { } s ? $"{s.Bpm:F0} BPM" : "";
    public string StandaloneMeterText => _session.StandaloneSong is { } s ? $"{s.TsNum}/{s.TsDen}" : "4/4";
    public bool CanAddSubtune => _session.Subtunes.Count < _session.MaxSubtuneCount;
    public bool CanRenameSubtune => _session.HasActiveSong && _session.Subtunes.Count > 0 && !IsRenamingSubtune;
    public bool CanCloneSubtune => _session.HasActiveSong && _session.Subtunes.Count > 0 && _session.Subtunes.Count < _session.MaxSubtuneCount;
    public bool CanDeleteSubtune => _session.Subtunes.Count > 1;
    public bool CanMoveSubtuneUp => SelectedSubtuneIndex > 0;
    public bool CanMoveSubtuneDown => SelectedSubtuneIndex >= 0 && SelectedSubtuneIndex < _session.Subtunes.Count - 1;

    partial void OnIsRenamingSubtuneChanged(bool value) => OnPropertyChanged(nameof(CanRenameSubtune));

    private void NotifySubtuneActionStatesChanged()
    {
        OnPropertyChanged(nameof(CanAddSubtune));
        OnPropertyChanged(nameof(CanRenameSubtune));
        OnPropertyChanged(nameof(CanCloneSubtune));
        OnPropertyChanged(nameof(CanDeleteSubtune));
        OnPropertyChanged(nameof(CanMoveSubtuneUp));
        OnPropertyChanged(nameof(CanMoveSubtuneDown));
    }

    private bool _syncingSubtune;
    private int _lastMetronomeBeat = -1;

    // ───────────────────────────── Bookmarks ─────────────────────────────

    public void AddOrUpdateBookmarkAtCursor(string label)
    {
        if (Snapshot is null) return;
        var before = _session.CaptureTrackerState();
        int row = Math.Clamp(SelectedRow, 0, Math.Max(0, Snapshot.TotalRows - 1));
        var existing = _session.TrackerBookmarks.FirstOrDefault(b => b.Row == row);
        if (existing is not null)
            existing.Label = label;
        else
            _session.TrackerBookmarks.Add(new TrackerBookmark { Row = row, Label = label });
        _session.TrackerBookmarks.Sort((a, b) => a.Row.CompareTo(b.Row));
        _session.MarkDirty();
        _session.MarkAutoSaveDirty();
        SyncBookmarksCollection();
        VisualsChanged?.Invoke();
        var after = _session.CaptureTrackerState();
        _session.UndoHistory.Push(new DelegateUndoCommand(
            "Bookmark",
            undo: () => _session.RestoreTrackerState(before),
            redo: () => _session.RestoreTrackerState(after)));
    }

    public void RemoveBookmarkAtRow(int row)
    {
        var before = _session.CaptureTrackerState();
        int removed = _session.TrackerBookmarks.RemoveAll(b => b.Row == row);
        if (removed > 0)
        {
            _session.MarkDirty();
            _session.MarkAutoSaveDirty();
            SyncBookmarksCollection();
            VisualsChanged?.Invoke();
            var after = _session.CaptureTrackerState();
            _session.UndoHistory.Push(new DelegateUndoCommand(
                "Remove Bookmark",
                undo: () => _session.RestoreTrackerState(before),
                redo: () => _session.RestoreTrackerState(after)));
        }
    }

    public void JumpToBookmark(int row)
    {
        if (Snapshot is null) return;
        SelectedRow = Math.Clamp(row, 0, Math.Max(0, Snapshot.TotalRows - 1));
        UpdateCellSummary();
        _preview.Seek(Snapshot.TimeForRow(SelectedRow));
        VisualsChanged?.Invoke();
    }

    public string? GetBookmarkLabelAtRow(int row)
    {
        for (int i = 0; i < _session.TrackerBookmarks.Count; i++)
            if (_session.TrackerBookmarks[i].Row == row)
                return _session.TrackerBookmarks[i].Label;
        return null;
    }

    private void SyncBookmarksCollection()
    {
        Bookmarks.Clear();
        foreach (var b in _session.TrackerBookmarks.OrderBy(x => x.Row))
            Bookmarks.Add(b);
        OnPropertyChanged(nameof(HasBookmarks));
    }

    // ───────────────────────────── Multi-Subtune Switcher ─────────────────────────────

    public void SyncSubtunesFromSession()
    {
        _syncingSubtune = true;
        try
        {
            var desired = _session.Subtunes.Count > 0
                ? _session.Subtunes.Select(s => s.Name).ToList()
                : ["00 Main"];
            bool same = desired.Count == SubtuneNames.Count;
            if (same)
            {
                for (int i = 0; i < desired.Count; i++)
                {
                    if (SubtuneNames[i] != desired[i]) { same = false; break; }
                }
            }
            if (!same)
            {
                SubtuneNames.Clear();
                foreach (var n in desired)
                    SubtuneNames.Add(n);
            }
            SelectedSubtuneIndex = Math.Clamp(_session.ActiveSubtuneIndex, 0, Math.Max(0, SubtuneNames.Count - 1));
        }
        finally
        {
            _syncingSubtune = false;
            NotifySubtuneActionStatesChanged();
        }
    }

    partial void OnSelectedSubtuneIndexChanged(int value)
    {
        NotifySubtuneActionStatesChanged();
        if (_syncingSubtune || value < 0 || value >= _session.Subtunes.Count)
            return;
        SwitchSubtuneAsync(value).FireAndForget(context: "Tracker");
    }

    public async Task SwitchSubtuneAsync(int value)
    {
        CancelRenameSubtune();
        ResetBypassEditsQuietly();
        _pendingEditedCells.Clear();
        _pendingUndoBefore = null;
        ClearBlockSelection();
        _session.SwitchSubtune(value);
        if (!_preview.IsSidPreview && _session.HasActiveSong)
            await _preview.SetSourceAsync(true, triggerRender: false);
        await _preview.RenderAndLoadAsync(0, false);
        RefreshFromPreview();
        OnPropertyChanged(nameof(StandaloneBpmText));
        OnPropertyChanged(nameof(StandaloneMeterText));
    }

    public async Task<bool> AddNewSubtuneAsync(string? name = null)
    {
        if (_session.Subtunes.Count >= _session.MaxSubtuneCount)
        {
            NotifySubtuneLimitReached();
            return false;
        }

        CancelRenameSubtune();
        var before = _session.CaptureSubtuneListState();
        ResetBypassEditsQuietly();
        _pendingEditedCells.Clear();
        _pendingUndoBefore = null;
        ClearBlockSelection();

        int idx = _session.AddNewSubtune(name);
        if (idx < 0)
        {
            NotifySubtuneLimitReached();
            return false;
        }

        _session.MarkDirty();
        SyncSubtunesFromSession();
        IsEditMode = true;
        ShowAllInstruments = true;
        if (!_preview.IsSidPreview)
            await _preview.SetSourceAsync(true, triggerRender: false);
        await _preview.RenderAndLoadAsync(0, false);
        RefreshFromPreview();
        OnPropertyChanged(nameof(StandaloneBpmText));
        OnPropertyChanged(nameof(StandaloneMeterText));

        var after = _session.CaptureSubtuneListState();
        PushSubtuneListUndo("Add Subtune", before, after);
        return true;
    }

    public void BeginRenameSubtune()
    {
        if (!CanRenameSubtune)
            return;
        int idx = Math.Clamp(_session.ActiveSubtuneIndex, 0, _session.Subtunes.Count - 1);
        SubtuneRenameText = _session.Subtunes[idx].Name;
        IsRenamingSubtune = true;
    }

    public bool CommitRenameSubtune(string? explicitName = null)
    {
        string candidate = (explicitName ?? SubtuneRenameText ?? "").Trim();
        IsRenamingSubtune = false;
        SubtuneRenameText = "";
        if (string.IsNullOrEmpty(candidate) || _session.Subtunes.Count == 0)
            return false;

        int idx = Math.Clamp(_session.ActiveSubtuneIndex, 0, _session.Subtunes.Count - 1);
        if (string.Equals(_session.Subtunes[idx].Name, candidate, StringComparison.Ordinal))
            return false;

        var before = _session.CaptureSubtuneListState();
        if (!_session.RenameSubtune(idx, candidate))
            return false;

        _session.MarkDirty();
        SyncSubtunesFromSession();
        var after = _session.CaptureSubtuneListState();
        PushSubtuneListUndo("Rename Subtune", before, after);
        return true;
    }

    public void CancelRenameSubtune()
    {
        IsRenamingSubtune = false;
        SubtuneRenameText = "";
    }

    public async Task<bool> CloneCurrentSubtuneAsync()
    {
        if (_session.Subtunes.Count >= _session.MaxSubtuneCount)
        {
            NotifySubtuneLimitReached();
            return false;
        }

        CancelRenameSubtune();
        int srcIdx = Math.Clamp(_session.ActiveSubtuneIndex, 0, Math.Max(0, _session.Subtunes.Count - 1));
        var before = _session.CaptureSubtuneListState();
        ResetBypassEditsQuietly();
        _pendingEditedCells.Clear();
        _pendingUndoBefore = null;
        ClearBlockSelection();

        int newIdx = _session.CloneSubtune(srcIdx, Snapshot);
        if (newIdx < 0)
        {
            NotifySubtuneLimitReached();
            return false;
        }

        _session.MarkDirty();
        SyncSubtunesFromSession();
        if (!_preview.IsSidPreview && _session.HasActiveSong)
            await _preview.SetSourceAsync(true, triggerRender: false);
        await _preview.RenderAndLoadAsync(0, false);
        RefreshFromPreview();
        OnPropertyChanged(nameof(StandaloneBpmText));
        OnPropertyChanged(nameof(StandaloneMeterText));

        var after = _session.CaptureSubtuneListState();
        PushSubtuneListUndo("Clone Subtune", before, after);
        return true;
    }

    public async Task<bool> DeleteCurrentSubtuneAsync()
    {
        if (_session.Subtunes.Count <= 1)
            return false;

        CancelRenameSubtune();
        int idx = Math.Clamp(_session.ActiveSubtuneIndex, 0, _session.Subtunes.Count - 1);
        var before = _session.CaptureSubtuneListState();
        ResetBypassEditsQuietly();
        _pendingEditedCells.Clear();
        _pendingUndoBefore = null;
        ClearBlockSelection();

        if (!_session.DeleteSubtune(idx))
            return false;

        _session.MarkDirty();
        SyncSubtunesFromSession();
        if (!_preview.IsSidPreview && _session.HasActiveSong)
            await _preview.SetSourceAsync(true, triggerRender: false);
        await _preview.RenderAndLoadAsync(0, false);
        RefreshFromPreview();
        OnPropertyChanged(nameof(StandaloneBpmText));
        OnPropertyChanged(nameof(StandaloneMeterText));

        var after = _session.CaptureSubtuneListState();
        PushSubtuneListUndo("Delete Subtune", before, after);
        return true;
    }

    public Task<bool> MoveCurrentSubtuneAsync(int delta)
    {
        if (delta == 0 || _session.Subtunes.Count <= 1)
            return Task.FromResult(false);

        CancelRenameSubtune();
        int idx = Math.Clamp(_session.ActiveSubtuneIndex, 0, _session.Subtunes.Count - 1);
        int target = idx + delta;
        if (target < 0 || target >= _session.Subtunes.Count)
            return Task.FromResult(false);

        var before = _session.CaptureSubtuneListState();
        if (!_session.MoveSubtune(idx, delta))
            return Task.FromResult(false);

        _session.MarkDirty();
        SyncSubtunesFromSession();
        var after = _session.CaptureSubtuneListState();
        PushSubtuneListUndo(delta < 0 ? "Move Subtune Up" : "Move Subtune Down", before, after);
        return Task.FromResult(true);
    }

    private void NotifySubtuneLimitReached()
    {
        string msg = Loc.Format("TrackerSubtuneLimitReached", _session.MaxSubtuneCount, _session.NumSids);
        _session.NotifyMessage(msg);
        StatusNoticeRequested?.Invoke(msg);
    }

    private void PushSubtuneListUndo(string label, SubtuneListUndoSnapshot before, SubtuneListUndoSnapshot after)
    {
        if (_session.UndoHistory.IsRestoring)
            return;
        _session.UndoHistory.Push(new DelegateUndoCommand(
            label,
            undo: () => RestoreSubtuneListFromUndo(before),
            redo: () => RestoreSubtuneListFromUndo(after)));
    }

    private void RestoreSubtuneListFromUndo(SubtuneListUndoSnapshot state)
    {
        CancelRenameSubtune();
        _pendingEditedCells.Clear();
        _pendingUndoBefore = null;
        ClearBlockSelection();
        _session.RestoreSubtuneListState(state);
        SyncBypassEditsFromSession(clearCachedArrangement: true);
        SyncSubtunesFromSession();
        OnPropertyChanged(nameof(StandaloneBpmText));
        OnPropertyChanged(nameof(StandaloneMeterText));
        OnPropertyChanged(nameof(SelectedColumnPatternLengthLabel));
        OnPropertyChanged(nameof(SelectedColumnPatternLengthIndex));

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
            RefreshFromPreview();
        }

        SyncPreviewAfterSubtuneChangeAsync().FireAndForget(context: "Tracker");
    }

    private async Task SyncPreviewAfterSubtuneChangeAsync()
    {
        if (!_session.HasActiveSong)
            return;
        if (!_preview.IsSidPreview)
            await _preview.SetSourceAsync(true, triggerRender: false);
        await _preview.RenderAndLoadAsync(0, false);
        RefreshFromPreview();
    }

    // ───────────────────────────── Chord Track (Akkord-Spur) ─────────────────────────────

    public void SetChordAtCurrentBar(string symbol)
    {
        if (Snapshot is not { } snap) return;
        var before = _session.CaptureTrackerState();
        int bar = snap.BarForRow(SelectedRow);
        bool changed = false;
        if (string.IsNullOrWhiteSpace(symbol))
        {
            changed = _session.ChordTrack.RemoveAll(c => c.Bar == bar) > 0;
        }
        else
        {
            string trimmed = symbol.Trim();
            var existing = _session.ChordTrack.FirstOrDefault(c => c.Bar == bar);
            if (existing is not null)
            {
                if (!string.Equals(existing.Symbol, trimmed, StringComparison.Ordinal))
                {
                    existing.Symbol = trimmed;
                    changed = true;
                }
            }
            else
            {
                _session.ChordTrack.Add(new ChordTrackEntry { Bar = bar, Symbol = trimmed });
                _session.ChordTrack.Sort((a, b) => a.Bar.CompareTo(b.Bar));
                changed = true;
            }
        }
        if (changed)
        {
            _session.MarkDirty();
            _session.MarkAutoSaveDirty();
            var after = _session.CaptureTrackerState();
            _session.UndoHistory.Push(new DelegateUndoCommand(
                "Chord Track",
                undo: () => _session.RestoreTrackerState(before),
                redo: () => _session.RestoreTrackerState(after)));
        }
        VisualsChanged?.Invoke();
    }

    public string? GetChordAtBar(int bar)
    {
        for (int i = 0; i < _session.ChordTrack.Count; i++)
            if (_session.ChordTrack[i].Bar == bar)
                return _session.ChordTrack[i].Symbol;
        return null;
    }

    public void ApplyChordTrackTriadAtCursor()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0 || snap.TotalVoices <= 0) return;
        int row = Math.Clamp(SelectedRow, 0, snap.TotalRows - 1);
        int bar = snap.BarForRow(row);
        string? symbol = GetChordAtBar(bar);
        if (string.IsNullOrWhiteSpace(symbol) || !TryParseChordTriad(symbol, out var notes))
            return;

        int chipBase = (Math.Clamp(SelectedChannel, 0, snap.TotalVoices - 1) / 3) * 3;
        byte fallbackInst = (byte)Math.Clamp(FocusedInstrumentId > 0 ? FocusedInstrumentId : 1, 1, Gt2Constants.MaxInstruments);

        PushUndoState();
        for (int i = 0; i < 3; i++)
        {
            int ch = chipBase + i;
            if (ch >= snap.TotalVoices) break;
            var cur = snap.ChannelRows[ch][row];
            var ov = GetOrCreateOverride(ch, row);
            ov.Note = notes[i];
            ov.Inst = cur.Inst > 0 ? cur.Inst : fallbackInst;
        }
        CommitLiveEdit(advanceRow: false, "Apply Chord");
    }

    private static bool TryParseChordTriad(string symbol, out byte[] notes)
    {
        notes = [];
        string s = symbol.Trim();
        if (s.Length == 0) return false;

        int semi = char.ToUpperInvariant(s[0]) switch
        {
            'C' => 0,
            'D' => 2,
            'E' => 4,
            'F' => 5,
            'G' => 7,
            'A' => 9,
            'B' => 11,
            _ => -1,
        };
        if (semi < 0) return false;

        int pos = 1;
        if (pos < s.Length)
        {
            if (s[pos] == '#') { semi = (semi + 1) % 12; pos++; }
            else if (s[pos] == 'b') { semi = (semi + 11) % 12; pos++; }
        }

        string suffix = s[pos..].Trim();
        bool isMinor = suffix.StartsWith("m", StringComparison.Ordinal)
                       && !suffix.StartsWith("maj", StringComparison.OrdinalIgnoreCase);

        int rootIdx = (semi >= 9 ? 36 : 48) + semi;
        int third = isMinor ? 3 : 4;
        int fifth = suffix.Contains("dim", StringComparison.OrdinalIgnoreCase) ? 6
                  : (suffix.Contains("aug", StringComparison.OrdinalIgnoreCase) ? 8 : 7);

        notes =
        [
            (byte)Math.Clamp(Gt2Constants.NoteMin + rootIdx, Gt2Constants.NoteMin, Gt2Constants.NoteMax),
            (byte)Math.Clamp(Gt2Constants.NoteMin + rootIdx + third, Gt2Constants.NoteMin, Gt2Constants.NoteMax),
            (byte)Math.Clamp(Gt2Constants.NoteMin + rootIdx + fifth, Gt2Constants.NoteMin, Gt2Constants.NoteMax),
        ];
        return true;
    }

    // ───────────────────────────── Live Beat Metronome ─────────────────────────────

    public void OnPlaybackRowChanged(int playRow)
    {
        if (Snapshot is not { } snap || !_preview.IsPlaying)
        {
            _lastMetronomeBeat = -1;
            IsBeatPulseActive = false;
            return;
        }

        int beatRows = Math.Max(1, snap.BeatRows);
        int beatIdx = Math.Max(0, playRow) / beatRows;
        if (beatIdx == _lastMetronomeBeat)
            return;

        _lastMetronomeBeat = beatIdx;
        IsBeatPulseActive = (beatIdx & 1) == 0;

        if (!MetronomeEnabled)
            return;

        int beatsPerBar = Math.Max(1, Math.Max(1, snap.BarRows) / beatRows);
        bool isDownbeat = (beatIdx % beatsPerBar) == 0;
        int clickInstId = ResolveDrumInst(
            snap,
            ["tamb", "perc", "clap", "cowbell", "hat", "hi-hat", "hihat", "cymb", "kick", "snare"],
            static bp => GmPrograms.AllPercProgs.Contains(bp));
        var clickInst = snap.FindInstrument(clickInstId) ?? snap.Instruments.FirstOrDefault();
        if (clickInst is not null)
            PreviewAudioService.AuditionSidInstrument(clickInst, isDownbeat ? 84 : 72, _session.Is6581, _session.Multispeed, 0.035f);
    }

    // ───────────────────────────── Standalone Song, Templates, .sng & .mid ─────────────────────────────

    public async Task CreateNewStandaloneSongAsync(double bpm = 120.0, int bars = 16, int tsNum = 4, int? numSidsIndex = null)
    {
        ResetBypassEditsQuietly();
        _pendingEditedCells.Clear();
        _pendingUndoBefore = null;
        _session.StartNewStandaloneSong(bpm, bars, tsNum, numSidsIndex: numSidsIndex);
        ShowAllInstruments = true;
        IsEditMode = true;
        if (!_preview.IsSidPreview)
            await _preview.SetSourceAsync(true, triggerRender: false);
        await _preview.RenderAndLoadAsync(0.0, autoPlay: false);
        RefreshFromPreview();
        OnPropertyChanged(nameof(StandaloneBpmText));
        OnPropertyChanged(nameof(StandaloneMeterText));
        _session.ClearDirty();
    }

    public async Task ApplySongTemplateAsync(string templateId)
    {
        switch ((templateId ?? "").Trim().ToLowerInvariant())
        {
            case "c64_game":
                _session.MaxRamBytesText = "6138";
                await CreateNewStandaloneSongAsync(bpm: 125, bars: 16, tsNum: 4, numSidsIndex: 0);
                break;
            case "orchestral_3sid":
                _session.MaxRamBytesText = "";
                await CreateNewStandaloneSongAsync(bpm: 108, bars: 16, tsNum: 4, numSidsIndex: 2);
                break;
            case "medieval_waltz":
                ScaleIndex = 3; // D-Dorisch
                await CreateNewStandaloneSongAsync(bpm: 132, bars: 16, tsNum: 3, numSidsIndex: 1);
                break;
        }
    }

    public async Task AdjustStandaloneBpmAsync(double delta)
    {
        if (_session.StandaloneSong is not { } s) return;
        var before = _session.CaptureTrackerState();
        _session.UpdateStandaloneSong(bpm: s.Bpm + delta);
        OnPropertyChanged(nameof(StandaloneBpmText));
        if (!_preview.IsRendering)
            await _preview.RenderAndLoadAsync(_preview.PositionSec, _preview.IsPlaying);
        RefreshFromPreview();
        var after = _session.CaptureTrackerState();
        _session.UndoHistory.Push(new DelegateUndoCommand(
            "Song BPM",
            undo: () => _session.RestoreTrackerState(before),
            redo: () => _session.RestoreTrackerState(after)));
    }

    public async Task AddStandaloneBarsAsync(int extraBars = 4)
    {
        if (_session.StandaloneSong is not { } s) return;
        var before = _session.CaptureTrackerState();
        _session.UpdateStandaloneSong(bars: s.Bars + extraBars);
        if (!_preview.IsRendering)
            await _preview.RenderAndLoadAsync(_preview.PositionSec, _preview.IsPlaying);
        RefreshFromPreview();
        var after = _session.CaptureTrackerState();
        _session.UndoHistory.Push(new DelegateUndoCommand(
            "Add Bars",
            undo: () => _session.RestoreTrackerState(before),
            redo: () => _session.RestoreTrackerState(after)));
    }

    public async Task SetStandaloneMeterAsync(int tsNum, int tsDen)
    {
        if (_session.StandaloneSong is not { } s) return;
        var before = _session.CaptureTrackerState();
        _session.UpdateStandaloneSong(tsNum: tsNum, tsDen: tsDen);
        OnPropertyChanged(nameof(StandaloneMeterText));
        if (!_preview.IsRendering)
            await _preview.RenderAndLoadAsync(_preview.PositionSec, _preview.IsPlaying);
        RefreshFromPreview();
        var after = _session.CaptureTrackerState();
        _session.UndoHistory.Push(new DelegateUndoCommand(
            "Time Signature",
            undo: () => _session.RestoreTrackerState(before),
            redo: () => _session.RestoreTrackerState(after)));
    }

    public async Task ImportSngFileAsync(string sngPath)
    {
        ResetBypassEditsQuietly();
        _pendingEditedCells.Clear();
        _pendingUndoBefore = null;
        ClearBlockSelection();
        _session.LoadSngFile(sngPath);
        ShowAllInstruments = false;
        if (!_preview.IsSidPreview)
            await _preview.SetSourceAsync(true, triggerRender: false);
        await _preview.RenderAndLoadAsync(0.0, autoPlay: false);
        RefreshFromPreview();
        OnPropertyChanged(nameof(StandaloneBpmText));
        OnPropertyChanged(nameof(StandaloneMeterText));
    }

    public void ExportCurrentToMidi(string path)
    {
        if (Snapshot is not { } snap) return;
        string title = string.IsNullOrWhiteSpace(_session.SongTitle) ? "SID Song" : _session.SongTitle;
        MidiExporter.ExportToFile(snap, path, title);
    }

    public async Task PlayFromCursorAsync()
    {
        if (Snapshot is not { } snap) return;
        double startSec = snap.TimeForRow(SelectedRow);
        if (!_preview.IsSidPreview)
            await _preview.SetSourceAsync(true, triggerRender: false);
        await _preview.RenderAndLoadAsync(startSec, autoPlay: true);
    }
}
