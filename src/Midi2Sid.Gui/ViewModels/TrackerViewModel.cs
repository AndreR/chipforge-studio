using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Midi2Sid.Core;
using Midi2Sid.Gui.Services;
using Midi2Sid.Gui.State;

namespace Midi2Sid.Gui.ViewModels;

public sealed partial class TrackerInstrumentCard : ObservableObject
{
    public required int Id { get; init; }
    public required string IdHex { get; init; }
    public required string Name { get; init; }
    public required string WaveTag { get; init; }
    public required string AdsrText { get; init; }
    public required int TriggerCount { get; init; }
    public required Color AccentColor { get; init; }
    [ObservableProperty] private bool _isSelected;
    public IBrush AccentBrush => new SolidColorBrush(AccentColor);
    public IBrush AccentSoftBrush => new SolidColorBrush(Color.FromArgb(36, AccentColor.R, AccentColor.G, AccentColor.B));
    public string CountText => TriggerCount > 0 ? $"{TriggerCount}×" : "—";
}

public enum TrackerViewMode
{
    Patterns = 0,
    SinglePattern = 1,
    SongFlow = 2,
}

public enum TrackerSubColumn
{
    Note = 0,
    InstHi = 1,
    InstLo = 2,
    FxCmd = 3,
    FxDataHi = 4,
    FxDataLo = 5,
}

public sealed record TrackerTableRow(string IndexHex, string LeftHex, string RightHex, string Meaning);

public sealed record TrackerCommandItem(string Id, string Title, string Shortcut, string Category);

public sealed partial class DrumStepVm : ObservableObject
{
    public int StepIndex { get; init; }
    [ObservableProperty] private bool _isActive;
    public bool IsBeatStart => (StepIndex % 4) == 0;
}

public sealed partial class DrumTrackRowVm : ObservableObject
{
    public required string Name { get; init; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InstTag))]
    private int _instId = 28;
    public byte DefaultGt2Note { get; init; }
    public ObservableCollection<DrumStepVm> Steps { get; } = [];
    public string InstTag => $"#{InstId:X2} · {Gt2Formatter.FormatNote(DefaultGt2Note)}";
}

/// <summary>
/// ViewModel for the modern 3/6/9-channel SID Tracker workspace (Pattern Order Matrix,
/// multi-channel GT2 Pattern/Song Grid, live playhead sync and Synth-tab shortcuts).
/// </summary>
public sealed partial class TrackerViewModel : ObservableObject
{
    private readonly ProjectSession _session;
    private readonly PreviewController _preview;
    private readonly MidiInputService _midiIn = new();

    public TrackerViewModel(ProjectSession session, PreviewController preview)
    {
        _session = session;
        _preview = preview;
        _session.MidiLoaded += OnDataInvalidated;
        _preview.SidInstrumentsRefreshed += RefreshFromPreview;
        _midiIn.NoteOn += (pitch, _) => Dispatcher.UIThread.Post(() => HandleMidiKeyboardNoteOn(pitch));
        InitializeDrumTracks();
        RefreshFilteredCommands();
        RefreshMidiInputDevices();
        RefreshFromPreview();
    }

    public ProjectSession Session => _session;
    public PreviewController Preview => _preview;

    /// <summary>Raised when the user wants to jump directly to an instrument in the Synth workspace.</summary>
    public event Action<int>? EditInstrumentRequested;

    /// <summary>Raised when the underlying tracker snapshot or highlight state changed so custom controls repaint.</summary>
    public event Action? VisualsChanged;

    public PreviewTrackerSnapshot? Snapshot { get; private set; }

    public ObservableCollection<TrackerInstrumentCard> Instruments { get; } = [];
    public ObservableCollection<TrackerBookmark> Bookmarks { get; } = [];
    public ObservableCollection<string> SubtuneNames { get; } = ["00 Main"];
    public ObservableCollection<TrackerTableRow> WaveTableRows { get; } = [];
    public ObservableCollection<TrackerTableRow> PulseTableRows { get; } = [];
    public ObservableCollection<TrackerTableRow> FilterTableRows { get; } = [];

    [ObservableProperty] private int _selectedSubtuneIndex;
    private bool _syncingSubtune;
    [ObservableProperty] private bool _metronomeEnabled;
    [ObservableProperty] private bool _isBeatPulseActive;
    private int _lastMetronomeBeat = -1;

    [ObservableProperty] private bool _hasSnapshot;
    [ObservableProperty] private string _statsText = "";
    [ObservableProperty] private TrackerViewMode _viewMode = TrackerViewMode.Patterns;
    [ObservableProperty] private int _singlePatternScope = 1; // 0 = 1V, 1 = SID (3V), 2 = All
    [ObservableProperty] private bool _isWideMode;
    [ObservableProperty] private int _chipFilter; // 0 = All, 1 = SID 1, 2 = SID 2, 3 = SID 3
    [ObservableProperty] private bool _hasMultiSid;
    [ObservableProperty] private bool _hasThirdSid;
    [ObservableProperty] private bool _followPlayhead = true;
    [ObservableProperty] private bool _hexRowNumbers = true;
    [ObservableProperty] private bool _showOrderMatrix = true;
    [ObservableProperty] private bool _showInstrumentDock = true;
    [ObservableProperty] private bool _showBudgetBar = true;
    [ObservableProperty] private bool _showAllInstruments;
    [ObservableProperty] private double _orderMatrixWidth = 304.0;

    // Budget metrics
    [ObservableProperty] private string _ramUsageText = "—";
    [ObservableProperty] private double _ramProgressPct;
    [ObservableProperty] private IBrush _ramStatusBrush = new SolidColorBrush(Color.Parse("#4ADE80"));
    [ObservableProperty] private string _ramTooltip = "";
    [ObservableProperty] private string _patternsBudgetText = "—";
    [ObservableProperty] private IBrush _patternsStatusBrush = new SolidColorBrush(Color.Parse("#B8C7DE"));
    [ObservableProperty] private string _instBudgetText = "—";
    [ObservableProperty] private string _tablesBudgetText = "—";
    [ObservableProperty] private string _orderPeakText = "—";
    [ObservableProperty] private IBrush _orderStatusBrush = new SolidColorBrush(Color.Parse("#B8C7DE"));
    [ObservableProperty] private string _rasterBudgetText = "—";
    [ObservableProperty] private IBrush _rasterStatusBrush = new SolidColorBrush(Color.Parse("#4ADE80"));
    [ObservableProperty] private string _liveRegisterStrip = "";

    // Command Palette (Ctrl+K)
    [ObservableProperty] private bool _isCommandPaletteOpen;
    [ObservableProperty] private string _commandSearchText = "";
    public ObservableCollection<TrackerCommandItem> FilteredCommands { get; } = [];

    // Find & Replace (Ctrl+H)
    [ObservableProperty] private bool _isFindReplaceOpen;
    [ObservableProperty] private string _findInstHex = "01";
    [ObservableProperty] private string _replaceInstHex = "03";
    [ObservableProperty] private bool _findCurrentVoiceOnly;

    // Shortcut Cheat-Sheet Overlay (F1)
    [ObservableProperty] private bool _isShortcutsHelpOpen;

    // 16-Step C64 Drum Sequencer
    [ObservableProperty] private bool _showDrumSequencer;
    public ObservableCollection<DrumTrackRowVm> DrumTracks { get; } = [];

    [ObservableProperty] private int _selectedRow;
    [ObservableProperty] private int _selectedChannel;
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

    private DateTime _lastPolyNoteUtc = DateTime.MinValue;
    private int _polyVoiceOffset;
    private int _polyAnchorRow;
    private readonly List<(DateTime AtUtc, byte Gt2Note, byte Inst)> _captureRing = [];

    public ObservableCollection<string> MidiInDevices { get; } = ["MIDI-In: Aus"];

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
    [ObservableProperty] private bool _canUndo;
    [ObservableProperty] private bool _canRedo;
    [ObservableProperty] private bool _hasClipboard;
    [ObservableProperty] private int _hoveredPatternId = -1;

    private readonly Stack<List<TrackerCellOverride>> _undoStack = new();
    private readonly Stack<List<TrackerCellOverride>> _redoStack = new();
    private readonly HashSet<(int Ch, int Row)> _overrideLookup = [];
    private TrackerRow[,]? _clipboard;

    public bool HasBlockSelection => SelectionAnchorRow >= 0 && SelectionAnchorChannel >= 0
        && (SelectionAnchorRow != SelectedRow || SelectionAnchorChannel != SelectedChannel);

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

    public bool HasOverrides => OverrideCount > 0;
    public string OverrideBadgeText => OverrideCount == 1 ? "1 Edit" : $"{OverrideCount} Edits";
    public IReadOnlyList<int> OctaveChoices => [1, 2, 3, 4, 5, 6];
    public IReadOnlyList<int> StepChoices => [0, 1, 2, 4, 8];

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
            _ = _preview.RenderAndLoadAsync(_preview.PositionSec, _preview.IsPlaying);
        VisualsChanged?.Invoke();
    }

    public bool HasBookmarks => Bookmarks.Count > 0;

    public void AddOrUpdateBookmarkAtCursor(string label)
    {
        if (Snapshot is null) return;
        int row = Math.Clamp(SelectedRow, 0, Math.Max(0, Snapshot.TotalRows - 1));
        var existing = _session.TrackerBookmarks.FirstOrDefault(b => b.Row == row);
        if (existing is not null)
            existing.Label = label;
        else
            _session.TrackerBookmarks.Add(new TrackerBookmark { Row = row, Label = label });
        _session.TrackerBookmarks.Sort((a, b) => a.Row.CompareTo(b.Row));
        SyncBookmarksCollection();
        VisualsChanged?.Invoke();
    }

    public void RemoveBookmarkAtRow(int row)
    {
        int removed = _session.TrackerBookmarks.RemoveAll(b => b.Row == row);
        if (removed > 0)
        {
            SyncBookmarksCollection();
            VisualsChanged?.Invoke();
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
        }
    }

    partial void OnSelectedSubtuneIndexChanged(int value)
    {
        if (_syncingSubtune || value < 0 || value >= _session.Subtunes.Count)
            return;
        _ = SwitchSubtuneAsync(value);
    }

    private async Task SwitchSubtuneAsync(int value)
    {
        _undoStack.Clear();
        _redoStack.Clear();
        UpdateUndoFlags();
        ClearBlockSelection();
        _session.SwitchSubtune(value);
        if (!_preview.IsSidPreview && _session.HasActiveSong)
            await _preview.SetSourceAsync(true, triggerRender: false);
        await _preview.RenderAndLoadAsync(0, false);
        RefreshFromPreview();
        OnPropertyChanged(nameof(StandaloneBpmText));
        OnPropertyChanged(nameof(StandaloneMeterText));
    }

    public async Task AddNewSubtuneAsync(string? name = null)
    {
        _undoStack.Clear();
        _redoStack.Clear();
        UpdateUndoFlags();
        ClearBlockSelection();
        _session.AddNewSubtune(name);
        SyncSubtunesFromSession();
        IsEditMode = true;
        ShowAllInstruments = true;
        if (!_preview.IsSidPreview)
            await _preview.SetSourceAsync(true, triggerRender: false);
        await _preview.RenderAndLoadAsync(0, false);
        RefreshFromPreview();
        OnPropertyChanged(nameof(StandaloneBpmText));
        OnPropertyChanged(nameof(StandaloneMeterText));
    }

    // ───────────────────────────── Chord Track (Akkord-Spur) ─────────────────────────────

    public void SetChordAtCurrentBar(string symbol)
    {
        if (Snapshot is not { } snap) return;
        int bar = snap.BarForRow(SelectedRow);
        if (string.IsNullOrWhiteSpace(symbol))
        {
            _session.ChordTrack.RemoveAll(c => c.Bar == bar);
        }
        else
        {
            string trimmed = symbol.Trim();
            var existing = _session.ChordTrack.FirstOrDefault(c => c.Bar == bar);
            if (existing is not null)
            {
                existing.Symbol = trimmed;
            }
            else
            {
                _session.ChordTrack.Add(new ChordTrackEntry { Bar = bar, Symbol = trimmed });
                _session.ChordTrack.Sort((a, b) => a.Bar.CompareTo(b.Bar));
            }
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
        CommitLiveEdit(advanceRow: false);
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
        int clickInstId = ResolveDrumInst(snap, ["tamburin", "tamb", "schell", "hat", "hi-hat", "hihat", "kick", "snare"]);
        var clickInst = snap.FindInstrument(clickInstId) ?? snap.Instruments.FirstOrDefault();
        if (clickInst is not null)
            PreviewAudioService.AuditionSidInstrument(clickInst, isDownbeat ? 84 : 72, _session.Is6581, _session.Multispeed, 0.035f);
    }

    public void ExportCurrentToMidi(string path)
    {
        if (Snapshot is not { } snap) return;
        string title = string.IsNullOrWhiteSpace(_session.SongTitle) ? "SID Song" : _session.SongTitle;
        MidiExporter.ExportToFile(snap, path, title);
    }
    [ObservableProperty] private int _focusedPatternStartRow;
    [ObservableProperty] private int _focusedPatternLength = 16;
    [ObservableProperty] private int _focusedPatternId;
    [ObservableProperty] private string _focusedPatternHeader = "";
    [ObservableProperty] private int _focusedInstrumentId;
    [ObservableProperty] private string _focusedInstrumentTitle = "";
    [ObservableProperty] private string _focusedInstrumentMeta = "";
    [ObservableProperty] private string _selectedCellSummary = "";
    [ObservableProperty] private bool _hasFocusedInstrument;

    public bool IsPatternMode
    {
        get => ViewMode == TrackerViewMode.Patterns;
        set { if (value) ViewMode = TrackerViewMode.Patterns; }
    }

    public bool IsSinglePatternMode
    {
        get => ViewMode == TrackerViewMode.SinglePattern;
        set { if (value) ViewMode = TrackerViewMode.SinglePattern; }
    }

    public bool IsSongFlowMode
    {
        get => ViewMode == TrackerViewMode.SongFlow;
        set { if (value) ViewMode = TrackerViewMode.SongFlow; }
    }

    public bool IsChipAll { get => ChipFilter == 0; set { if (value) ChipFilter = 0; } }
    public bool IsChip1 { get => ChipFilter == 1; set { if (value) ChipFilter = 1; } }
    public bool IsChip2 { get => ChipFilter == 2; set { if (value) ChipFilter = 2; } }
    public bool IsChip3 { get => ChipFilter == 3; set { if (value) ChipFilter = 3; } }

    public bool IsScope1V { get => SinglePatternScope == 0; set { if (value) SinglePatternScope = 0; } }
    public bool IsScopeSid { get => SinglePatternScope == 1; set { if (value) SinglePatternScope = 1; } }
    public bool IsScopeAll { get => SinglePatternScope == 2; set { if (value) SinglePatternScope = 2; } }

    partial void OnSinglePatternScopeChanged(int value)
    {
        OnPropertyChanged(nameof(IsScope1V));
        OnPropertyChanged(nameof(IsScopeSid));
        OnPropertyChanged(nameof(IsScopeAll));
        VisualsChanged?.Invoke();
    }

    partial void OnViewModeChanged(TrackerViewMode value)
    {
        OnPropertyChanged(nameof(IsPatternMode));
        OnPropertyChanged(nameof(IsSinglePatternMode));
        OnPropertyChanged(nameof(IsSongFlowMode));
        if (value == TrackerViewMode.SinglePattern)
            SyncFocusedPatternFromSelection();
        VisualsChanged?.Invoke();
    }

    partial void OnIsWideModeChanged(bool value) => VisualsChanged?.Invoke();

    partial void OnChipFilterChanged(int value)
    {
        OnPropertyChanged(nameof(IsChipAll));
        OnPropertyChanged(nameof(IsChip1));
        OnPropertyChanged(nameof(IsChip2));
        OnPropertyChanged(nameof(IsChip3));
        VisualsChanged?.Invoke();
    }

    partial void OnHexRowNumbersChanged(bool value) => VisualsChanged?.Invoke();
    partial void OnHoveredPatternIdChanged(int value) => VisualsChanged?.Invoke();
    partial void OnShowAllInstrumentsChanged(bool value) => RebuildInstrumentCards();

    private void OnDataInvalidated() => RefreshFromPreview();

    private void RebuildInstrumentCards()
    {
        Instruments.Clear();
        if (Snapshot is not { } snap || !HasSnapshot)
            return;

        var counts = snap.CountInstrumentTriggers();
        var list = snap.Instruments.OrderBy(i => i.Id).ToList();
        bool anyUsed = counts.Values.Any(v => v > 0);
        foreach (var ins in list)
        {
            counts.TryGetValue(ins.Id, out int trig);
            if (!ShowAllInstruments && anyUsed && trig == 0)
                continue;

            byte firstWave = ins.WtPtr > 0 && ins.WtPtr <= snap.Tables.WtL.Count
                ? snap.Tables.WtL[ins.WtPtr - 1]
                : ins.FirstWave;
            var accent = Catalog.TraceColor((ins.Id - 1) % 9);
            Instruments.Add(new TrackerInstrumentCard
            {
                Id = ins.Id,
                IdHex = $"{ins.Id:X2}",
                Name = ins.Name,
                WaveTag = Gt2Formatter.FormatWaveShort(firstWave),
                AdsrText = $"{ins.Ad:X2}·{ins.Sr:X2}",
                TriggerCount = trig,
                AccentColor = accent,
                IsSelected = ins.Id == FocusedInstrumentId,
            });
        }
    }

    public void RefreshFromPreview()
    {
        SyncSubtunesFromSession();
        Snapshot = PreviewAudioService.LastTrackerSnapshot;
        HasSnapshot = Snapshot is not null && Snapshot.TotalRows > 0;
        Instruments.Clear();

        if (Snapshot is { } snap && HasSnapshot)
        {
            var models = string.Join("/", snap.ChipModels.Select(m => m == SidChipModel.Mos6581 ? "6581" : "8580"));
            StatsText = $"{snap.NumSids}× SID ({models}) · {snap.TotalVoices}V · {snap.Patterns.Count} Patterns · {snap.ReusePct:F0}% Dedup · {snap.TsNum}/{snap.TsDen}";
            OrderMatrixWidth = snap.NumSids switch { 1 => 142.0, 2 => 224.0, _ => 306.0 };
            HasMultiSid = snap.NumSids >= 2;
            HasThirdSid = snap.NumSids >= 3;
            if (ChipFilter > snap.NumSids)
                ChipFilter = 0;

            RebuildInstrumentCards();
            ResolveDrumTrackInstruments(snap);
            RebuildOverrideLookup();
            SyncBookmarksCollection();
            UpdateBudgetMetrics(snap);

            SelectedRow = Math.Clamp(SelectedRow, 0, Math.Max(0, snap.TotalRows - 1));
            SelectedChannel = Math.Clamp(SelectedChannel, 0, Math.Max(0, snap.TotalVoices - 1));
            SyncFocusedPatternFromSelection();
            UpdateCellSummary();

            if (FocusedInstrumentId <= 0 || snap.FindInstrument(FocusedInstrumentId) is null)
            {
                var firstUsed = Instruments.FirstOrDefault(c => c.TriggerCount > 0) ?? Instruments.FirstOrDefault();
                if (firstUsed is not null)
                    FocusInstrument(firstUsed.Id);
                else
                    ClearFocusedInstrument();
            }
            else
            {
                FocusInstrument(FocusedInstrumentId);
            }
        }
        else
        {
            StatsText = _session.HasMidi ? Loc.Instance["TrackerNoSnapshotHint"] : Loc.Instance["NoMidiLoaded"];
            SelectedCellSummary = "";
            LiveRegisterStrip = "";
            RasterBudgetText = "—";
            ClearFocusedInstrument();
        }

        VisualsChanged?.Invoke();
    }

    public async Task EnsureSnapshotAsync()
    {
        if (HasSnapshot || !_session.HasActiveSong || _preview.IsRendering)
            return;
        if (!_preview.IsSidPreview)
            await _preview.SetSourceAsync(true, triggerRender: false);
        await _preview.RenderAndLoadAsync(0.0, autoPlay: false);
        RefreshFromPreview();
    }

    public async Task CreateNewStandaloneSongAsync(double bpm = 120.0, int bars = 16, int tsNum = 4)
    {
        _undoStack.Clear();
        _redoStack.Clear();
        UpdateUndoFlags();
        _session.StartNewStandaloneSong(bpm, bars, tsNum);
        ShowAllInstruments = true;
        IsEditMode = true;
        if (!_preview.IsSidPreview)
            await _preview.SetSourceAsync(true, triggerRender: false);
        await _preview.RenderAndLoadAsync(0.0, autoPlay: false);
        RefreshFromPreview();
        OnPropertyChanged(nameof(StandaloneBpmText));
    }

    public string StandaloneBpmText => _session.StandaloneSong is { } s ? $"{s.Bpm:F0} BPM" : "";

    public async Task AdjustStandaloneBpmAsync(double delta)
    {
        if (_session.StandaloneSong is not { } s) return;
        _session.UpdateStandaloneSong(bpm: s.Bpm + delta);
        OnPropertyChanged(nameof(StandaloneBpmText));
        if (!_preview.IsRendering)
            await _preview.RenderAndLoadAsync(_preview.PositionSec, _preview.IsPlaying);
        RefreshFromPreview();
    }

    public async Task AddStandaloneBarsAsync(int extraBars = 4)
    {
        if (_session.StandaloneSong is not { } s) return;
        _session.UpdateStandaloneSong(bars: s.Bars + extraBars);
        if (!_preview.IsRendering)
            await _preview.RenderAndLoadAsync(_preview.PositionSec, _preview.IsPlaying);
        RefreshFromPreview();
    }

    public string StandaloneMeterText => _session.StandaloneSong is { } s ? $"{s.TsNum}/{s.TsDen}" : "4/4";

    public async Task SetStandaloneMeterAsync(int tsNum, int tsDen)
    {
        if (_session.StandaloneSong is not { } s) return;
        _session.UpdateStandaloneSong(tsNum: tsNum, tsDen: tsDen);
        OnPropertyChanged(nameof(StandaloneMeterText));
        if (!_preview.IsRendering)
            await _preview.RenderAndLoadAsync(_preview.PositionSec, _preview.IsPlaying);
        RefreshFromPreview();
    }

    public async Task ImportSngFileAsync(string sngPath)
    {
        _undoStack.Clear();
        _redoStack.Clear();
        UpdateUndoFlags();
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

    public async Task PlayFromCursorAsync()
    {
        if (Snapshot is not { } snap) return;
        double startSec = snap.TimeForRow(SelectedRow);
        if (!_preview.IsSidPreview)
            await _preview.SetSourceAsync(true, triggerRender: false);
        await _preview.RenderAndLoadAsync(startSec, autoPlay: true);
    }

    public void SelectCell(int row, int channel, bool seekIfRequested = false)
    {
        if (Snapshot is not { } snap) return;
        SelectedRow = Math.Clamp(row, 0, Math.Max(0, snap.TotalRows - 1));
        SelectedChannel = Math.Clamp(channel, 0, Math.Max(0, snap.TotalVoices - 1));

        var cell = snap.ChannelRows[SelectedChannel][SelectedRow];
        int instId = cell.Inst;
        if (instId == 0)
        {
            // Look backwards for the active instrument on this voice
            var col = snap.ChannelRows[SelectedChannel];
            for (int r = SelectedRow; r >= 0; r--)
            {
                if (col[r].Inst > 0) { instId = col[r].Inst; break; }
            }
        }
        if (instId > 0)
            FocusInstrument(instId);

        UpdateCellSummary();
        if (seekIfRequested)
            SeekToRow(SelectedRow);
        VisualsChanged?.Invoke();
    }

    public void SeekToRow(int row)
    {
        if (Snapshot is not { } snap) return;
        int clamped = Math.Clamp(row, 0, Math.Max(0, snap.TotalRows - 1));
        SelectedRow = clamped;
        UpdateCellSummary();
        _preview.Seek(snap.TimeForRow(clamped));
        VisualsChanged?.Invoke();
    }

    public void JumpToOrderEntry(int channel, TrackerOrderEntry entry, bool seekPlayback = true, bool enterSinglePattern = false)
    {
        if (Snapshot is null) return;
        SelectedChannel = Math.Clamp(channel, 0, Snapshot.TotalVoices - 1);
        SelectedRow = Math.Clamp(entry.StartRow, 0, Math.Max(0, Snapshot.TotalRows - 1));
        ApplyFocusedPattern(SelectedChannel, entry);
        if (enterSinglePattern)
            ViewMode = TrackerViewMode.SinglePattern;
        UpdateCellSummary();
        if (seekPlayback)
            _preview.Seek(Snapshot.TimeForRow(SelectedRow));
        VisualsChanged?.Invoke();
    }

    public void StepFocusedPattern(int delta)
    {
        if (Snapshot is not { } snap || SelectedChannel < 0 || SelectedChannel >= snap.ChannelOrders.Count) return;
        var list = snap.ChannelOrders[SelectedChannel];
        if (list.Count == 0) return;

        var cur = snap.FindOrderEntryAtRow(SelectedChannel, FocusedPatternStartRow);
        int idx = cur is not null ? cur.OrderIndex : 0;
        int nextIdx = Math.Clamp(idx + delta, 0, list.Count - 1);
        JumpToOrderEntry(SelectedChannel, list[nextIdx], seekPlayback: true, enterSinglePattern: false);
    }

    public void LoopFocusedPattern()
    {
        if (Snapshot is not { } snap || FocusedPatternLength <= 0) return;
        double startSec = snap.TimeForRow(FocusedPatternStartRow);
        double endSec = snap.TimeForRow(Math.Min(snap.TotalRows, FocusedPatternStartRow + FocusedPatternLength));
        if (endSec <= startSec) return;
        _preview.SetLoop(startSec, endSec);
        _preview.Seek(startSec);
        if (!_preview.IsPlaying)
            _ = _preview.PlayAsync();
    }

    public void ExitSinglePatternMode() => ViewMode = TrackerViewMode.Patterns;

    private void SyncFocusedPatternFromSelection()
    {
        if (Snapshot is not { } snap) return;
        var entry = snap.FindOrderEntryAtRow(SelectedChannel, SelectedRow);
        if (entry is not null)
        {
            ApplyFocusedPattern(SelectedChannel, entry);
        }
        else
        {
            FocusedPatternStartRow = Math.Max(0, (SelectedRow / snap.BarRows) * snap.BarRows);
            FocusedPatternLength = Math.Min(snap.BarRows, Math.Max(1, snap.TotalRows - FocusedPatternStartRow));
            FocusedPatternId = 0;
            FocusedPatternHeader = $"Takt {snap.BarForRow(FocusedPatternStartRow)} · {FocusedPatternLength} Rows";
        }
    }

    private void ApplyFocusedPattern(int channel, TrackerOrderEntry entry)
    {
        if (Snapshot is not { } snap) return;
        FocusedPatternStartRow = entry.StartRow;
        FocusedPatternLength = Math.Min(entry.PatternLength, Math.Max(1, snap.TotalRows - entry.StartRow));
        FocusedPatternId = entry.PatternId;

        var occ = snap.FindPatternOccurrences(entry.PatternId);
        var bars = occ.Select(o => $"T{snap.BarForRow(o.Entry.StartRow)}").Distinct().Take(6).ToList();
        string barsList = bars.Count > 0 ? string.Join(", ", bars) + (occ.Count > 6 ? ", …" : "") : "";
        string tr = entry.Transpose != 0 ? $" · {Gt2Formatter.FormatTranspose(entry.Transpose)} st" : "";
        string rep = entry.RepeatCount > 1 ? $" · ×{entry.RepeatCount}" : "";
        FocusedPatternHeader = $"Pattern P{entry.PatternId:X2} (V{channel + 1}) · {FocusedPatternLength} Rows{rep}{tr} · Takt {snap.BarForRow(entry.StartRow)} · {occ.Count}× im Song ({barsList})";
    }

    public void OpenInstrumentInSynth(int instId)
    {
        if (instId <= 0) return;
        FocusInstrument(instId);
        EditInstrumentRequested?.Invoke(instId);
    }

    public void FocusInstrument(int instId)
    {
        if (Snapshot is not { } snap)
        {
            ClearFocusedInstrument();
            return;
        }
        var ins = snap.FindInstrument(instId);
        if (ins is null)
        {
            ClearFocusedInstrument();
            return;
        }

        FocusedInstrumentId = ins.Id;
        FocusedInstrumentTitle = $"#{ins.Id:X2} · {ins.Name}";
        FocusedInstrumentMeta = $"AD {ins.Ad:X2} · SR {ins.Sr:X2} · GT {ins.GateTimer:X2} · 1st {ins.FirstWave:X2}";
        HasFocusedInstrument = true;
        foreach (var card in Instruments)
            card.IsSelected = card.Id == ins.Id;

        PopulateTablePreview(WaveTableRows, snap.Tables.WtL, snap.Tables.WtR, ins.WtPtr, isWave: true, isFilter: false);
        PopulateTablePreview(PulseTableRows, snap.Tables.PtL, snap.Tables.PtR, ins.PtPtr, isWave: false, isFilter: false);
        PopulateTablePreview(FilterTableRows, snap.Tables.FtL, snap.Tables.FtR, ins.FtPtr, isWave: false, isFilter: true);
    }

    private void ClearFocusedInstrument()
    {
        FocusedInstrumentId = 0;
        FocusedInstrumentTitle = "";
        FocusedInstrumentMeta = "";
        HasFocusedInstrument = false;
        WaveTableRows.Clear();
        PulseTableRows.Clear();
        FilterTableRows.Clear();
    }

    private static void PopulateTablePreview(
        ObservableCollection<TrackerTableRow> target,
        List<byte> left,
        List<byte> right,
        int startPtr1Based,
        bool isWave,
        bool isFilter)
    {
        target.Clear();
        if (startPtr1Based <= 0 || startPtr1Based > left.Count)
            return;

        int idx = startPtr1Based;
        int guard = 0;
        while (idx >= 1 && idx <= left.Count && guard++ < 16)
        {
            byte l = left[idx - 1];
            byte r = idx <= right.Count ? right[idx - 1] : (byte)0;
            string meaning;
            if (l == Gt2Constants.TableEndJump)
            {
                meaning = r == 0 ? "Stop" : $"Jump -> ${r:X2}";
                target.Add(new TrackerTableRow($"{idx:X2}", $"{l:X2}", $"{r:X2}", meaning));
                break;
            }
            if (isWave)
            {
                string w = l is >= 0x01 and <= 0x0F ? $"Hold {l}t" : Gt2Formatter.FormatWaveShort(l);
                string n = r == 0 ? "+0" : (r < 0x60 ? $"+{r}" : (r >= 0x80 ? $"Abs ${r:X2}" : $"${r:X2}"));
                meaning = $"{w} · {n}";
            }
            else if (isFilter)
            {
                meaning = l >= 0x80
                    ? $"{Gt2Formatter.FormatFilterMode(l)} · Res {(r >> 4) & 0xF:X1}"
                    : (l == 0 ? $"Cutoff ${r:X2}" : $"Sweep {l}t Δ{(sbyte)r:+#;-#;0}");
            }
            else
            {
                meaning = l >= 0x80
                    ? $"Set PW ${((l & 0x0F) << 8) | r:X3}"
                    : $"Mod {l}t Δ{(sbyte)r:+#;-#;0}";
            }
            target.Add(new TrackerTableRow($"{idx:X2}", $"{l:X2}", $"{r:X2}", meaning));
            idx++;
        }
    }

    public async Task ToggleVoiceMuteAsync(int ch)
    {
        if (!_preview.IsSidPreview || ch < 0 || ch >= _preview.Channels.Count) return;
        _preview.Channels[ch].IsEnabled = !_preview.Channels[ch].IsEnabled;
        VisualsChanged?.Invoke();
        var st = PreviewAudioService.GetStatus();
        if (_session.HasMidi && !_preview.IsRendering)
            await _preview.RenderAndLoadAsync(st.CurrentSec, st.IsPlaying);
    }

    public async Task SoloVoiceAsync(int ch)
    {
        if (!_preview.IsSidPreview || ch < 0 || ch >= _preview.Channels.Count) return;
        bool alreadySolo = _preview.Channels.All(c => c.Index == ch ? c.IsEnabled : !c.IsEnabled);
        for (int i = 0; i < _preview.Channels.Count; i++)
            _preview.Channels[i].IsEnabled = alreadySolo || i == ch;
        VisualsChanged?.Invoke();
        var st = PreviewAudioService.GetStatus();
        if (_session.HasMidi && !_preview.IsRendering)
            await _preview.RenderAndLoadAsync(st.CurrentSec, st.IsPlaying);
    }

    public bool IsVoiceMuted(int ch)
    {
        if (!_preview.IsSidPreview || ch < 0 || ch >= _preview.Channels.Count) return false;
        return !_preview.Channels[ch].IsEnabled;
    }

    // ───────────────────────────── Non-destructive Cell Editing & Undo/Redo ─────────────────────────────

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

    // ───────────────────────────── Scale & Chord Composition Helpers ─────────────────────────────

    /// <summary>
    /// Harmonizes all notes in the current selection (or cursor row) onto the sibling voices of the same SID chip.
    /// mode: 0 = Diatonic Triad (V+1, V+2), 1 = Medieval Fifth Bordun (+7 st on next voice), 2 = Octave Bass (-12 st on V3 of chip).
    /// </summary>
    public void ApplyCompositionHelper(int mode)
    {
        if (Snapshot is not { } snap) return;
        var (r0, r1, c0, _) = GetEffectiveSelectionRange();
        int srcCh = Math.Clamp(c0, 0, snap.TotalVoices - 1);
        int chipBase = (srcCh / 3) * 3;
        int sibling1 = chipBase + ((srcCh - chipBase + 1) % 3);
        int sibling2 = chipBase + ((srcCh - chipBase + 2) % 3);
        int bassVoice = chipBase + 2;

        PushUndoState();
        bool any = false;
        int mask = CurrentScalePitchMask;

        for (int r = r0; r <= r1; r++)
        {
            if (r < 0 || r >= snap.TotalRows) continue;
            var src = snap.ChannelRows[srcCh][r];
            if (src.Note is < Gt2Constants.NoteMin or > Gt2Constants.NoteMax) continue;

            byte inst = src.Inst > 0 ? src.Inst : (byte)Math.Clamp(FocusedInstrumentId > 0 ? FocusedInstrumentId : 1, 1, Gt2Constants.MaxInstruments);

            if (mode == 0) // Triad across the 3 voices of this SID chip
            {
                int third = FindDiatonicStep(src.Note, 2, mask, fallbackSemitones: 4);
                int fifth = FindDiatonicStep(src.Note, 4, mask, fallbackSemitones: 7);
                var ov1 = GetOrCreateOverride(sibling1, r);
                ov1.Note = (byte)Math.Clamp(third, Gt2Constants.NoteMin, Gt2Constants.NoteMax);
                ov1.Inst = inst;
                var ov2 = GetOrCreateOverride(sibling2, r);
                ov2.Note = (byte)Math.Clamp(fifth, Gt2Constants.NoteMin, Gt2Constants.NoteMax);
                ov2.Inst = inst;
                any = true;
            }
            else if (mode == 1) // Fifth / Bordun (+7 st) on sibling voice
            {
                var ov1 = GetOrCreateOverride(sibling1, r);
                ov1.Note = (byte)Math.Clamp(src.Note + 7, Gt2Constants.NoteMin, Gt2Constants.NoteMax);
                ov1.Inst = inst;
                any = true;
            }
            else if (mode == 2) // Octave Bass (-12 st) on V3 of chip
            {
                int targetCh = srcCh == bassVoice ? sibling1 : bassVoice;
                var ovB = GetOrCreateOverride(targetCh, r);
                ovB.Note = (byte)Math.Clamp(src.Note - 12, Gt2Constants.NoteMin, Gt2Constants.NoteMax);
                ovB.Inst = inst;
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

    public void AuditionInstrumentById(int instId)
    {
        if (Snapshot?.FindInstrument(instId) is { } ins)
            PreviewAudioService.AuditionSidInstrument(ins, 60, _session.Is6581, _session.Multispeed, 0.35f);
    }

    /// <summary>
    /// Applies groove/expression helpers to the selected range:
    /// 0 = Beat Dynamics Humanize (SR accent on beat 1/3, softer offbeats),
    /// 1 = Legato Chain (300 Tone-Porta on consecutive notes),
    /// 2 = Swing Funk-Tempo (E01 on start row).
    /// </summary>
    public void ApplyGrooveHelper(int mode)
    {
        if (Snapshot is not { } snap) return;
        var (r0, r1, c0, c1) = GetEffectiveSelectionRange();
        int barRows = Math.Max(4, snap.BarRows);
        int beatRows = Math.Max(1, snap.BeatRows);

        PushUndoState();
        bool any = false;

        if (mode == 2) // Swing Funk-Tempo
        {
            var ov = GetOrCreateOverride(c0, r0);
            ov.Cmd = Gt2Constants.CmdFunkTempo;
            ov.Data = 0x01;
            any = true;
        }
        else
        {
            for (int ch = c0; ch <= c1; ch++)
            {
                if (ch < 0 || ch >= snap.TotalVoices) continue;
                bool seenFirstNote = false;
                for (int r = r0; r <= r1; r++)
                {
                    if (r < 0 || r >= snap.TotalRows) continue;
                    var cur = snap.ChannelRows[ch][r];
                    if (cur.Note is < Gt2Constants.NoteMin or > Gt2Constants.NoteMax)
                    {
                        if (cur.Note == Gt2Constants.NoteKeyOff) seenFirstNote = false;
                        continue;
                    }

                    if (mode == 0) // Beat dynamics accentuation via CmdSetSr (6xy)
                    {
                        int inBar = r % barRows;
                        byte srData = inBar == 0 ? (byte)0xE6
                            : (inBar == barRows / 2 ? (byte)0xC6
                            : ((inBar % beatRows) == 0 ? (byte)0xA6 : (byte)0x76));
                        var ov = GetOrCreateOverride(ch, r);
                        ov.Cmd = Gt2Constants.CmdSetSr;
                        ov.Data = srData;
                        any = true;
                    }
                    else if (mode == 1) // Legato chain (300)
                    {
                        if (seenFirstNote)
                        {
                            var ov = GetOrCreateOverride(ch, r);
                            ov.Cmd = Gt2Constants.CmdTonePorta;
                            ov.Data = 0x00;
                            any = true;
                        }
                        seenFirstNote = true;
                    }
                }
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

    /// <summary>
    /// Packs a multi-voice chord on the selected row (or selected block) into a classic C64
    /// 1-voice Wavetable Arpeggio instrument, freeing up the other SID voices.
    /// </summary>
    public bool PackSelectionToSingleVoiceArpeggio()
    {
        if (Snapshot is not { } snap) return false;
        var (r0, r1, c0, c1) = GetEffectiveSelectionRange();

        // Collect unique pitches across selected channels at r0 (or across [r0..r1] if single channel)
        var notes = new List<(int Ch, int Row, byte Note)>();
        for (int r = r0; r <= r1; r++)
        {
            if (r < 0 || r >= snap.TotalRows) continue;
            for (int ch = c0; ch <= c1; ch++)
            {
                if (ch < 0 || ch >= snap.TotalVoices) continue;
                byte n = snap.ChannelRows[ch][r].Note;
                if (n is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                    notes.Add((ch, r, n));
            }
        }

        var distinctPitches = notes.Select(x => (int)x.Note).Distinct().OrderBy(x => x).ToList();
        if (distinctPitches.Count < 2)
            return false;

        int root = distinctPitches[0];
        var intervals = distinctPitches.Skip(1).Take(3).Select(p => Math.Clamp(p - root, 1, 24)).ToList();
        string arpLabel = intervals switch
        {
            [4, 7] => "Arp Dur",
            [3, 7] => "Arp Moll",
            [3, 7, 10] => "Arp m7",
            [4, 7, 11] => "Arp Maj7",
            [7] => "Arp Quint",
            _ => $"Arp +{string.Join("/", intervals)}",
        };

        var arpInst = PreviewAudioService.CreateCustomInstrument(arpLabel);
        arpInst.Ad = 0x19;
        arpInst.Sr = 0xC8;
        var wtSteps = new List<(byte Wave, byte Note)> { (0x41, 0x00) };
        foreach (int iv in intervals)
            wtSteps.Add((0x41, (byte)iv));
        PreviewAudioService.SetInstrumentWavetableSteps(arpInst, wtSteps);

        PushUndoState();
        // Place root + new arp instrument on (c0, r0) and clear the chord notes on sibling channels
        var ovRoot = GetOrCreateOverride(c0, r0);
        ovRoot.Note = (byte)root;
        ovRoot.Inst = (byte)Math.Clamp(arpInst.Id, 1, Gt2Constants.MaxInstruments);
        foreach (var (ch, r, _) in notes)
        {
            if (ch == c0 && r == r0) continue;
            var ovClr = GetOrCreateOverride(ch, r);
            ovClr.Note = Gt2Constants.NoteRest;
            ovClr.Inst = 0;
        }

        FocusInstrument(arpInst.Id);
        RebuildInstrumentCards();
        CommitLiveEdit(advanceRow: false);
        AuditionInstrumentById(arpInst.Id);
        return true;
    }

    public sealed record SavedPatchEntry(string Name, byte Ad, byte Sr, byte GateTimer, byte FirstWave, List<byte[]> WtSteps);

    public void ExportInstrumentBank(string path)
    {
        var list = new List<SavedPatchEntry>();
        foreach (var ins in PreviewAudioService.LastSidInstruments)
        {
            var wt = PreviewAudioService.GetInstrumentWavetableSteps(ins)
                .Select(s => new[] { s.Wave, s.Note }).ToList();
            list.Add(new SavedPatchEntry(ins.Name, ins.Ad, ins.Sr, ins.GateTimer, ins.FirstWave, wt));
        }
        string json = JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json);
    }

    public int ImportInstrumentBank(string path)
    {
        string json = File.ReadAllText(path);
        var entries = JsonSerializer.Deserialize<List<SavedPatchEntry>>(json);
        if (entries is null || entries.Count == 0) return 0;

        int added = 0;
        foreach (var e in entries)
        {
            if (PreviewAudioService.LastSidInstruments.Count >= Gt2Constants.MaxInstruments)
                break;
            var ins = PreviewAudioService.CreateCustomInstrument(e.Name);
            ins.Ad = e.Ad;
            ins.Sr = e.Sr;
            ins.GateTimer = e.GateTimer;
            ins.FirstWave = e.FirstWave;
            if (e.WtSteps is { Count: > 0 })
                PreviewAudioService.SetInstrumentWavetableSteps(ins, e.WtSteps.Select(a => (a[0], a[1])).ToList());
            added++;
        }
        ShowAllInstruments = true;
        RebuildInstrumentCards();
        return added;
    }

    public async Task<string> StreamCurrentToUltimate64Async()
    {
        string? host = ProjectSession.NullIfBlank(_session.Ultimate64Host);
        if (host is null)
            return "Kein Ultimate-64-Host konfiguriert (bitte im Tools-Tab eintragen).";
        if (!_session.HasActiveSong)
            return "Kein aktiver Song geladen.";

        string tmpSng = Path.Combine(Path.GetTempPath(), $"m2s_u64_live_{Guid.NewGuid():N}.sng");
        try
        {
            var opts = _session.BuildPreviewOptions();
            opts.SngPath = tmpSng;
            var res = await Task.Run(() => new ConversionPipeline().Convert(opts, _ => { }));
            string target = !string.IsNullOrWhiteSpace(res.SidPath) && File.Exists(res.SidPath) ? res.SidPath : res.SngPath;
            if (string.IsNullOrWhiteSpace(target) || !File.Exists(target))
                return "SID-Export für Ultimate 64 fehlgeschlagen.";
            await Ultimate64Client.PlaySidOrPrgAsync(host, target);
            return $"An Ultimate 64 ({host}) gestreamt!";
        }
        catch (Exception ex)
        {
            return $"U64-Fehler: {ex.Message}";
        }
    }

    private static int FindDiatonicStep(int gt2Note, int scaleSteps, int pitchMask, int fallbackSemitones)
    {
        if (pitchMask == 0) return gt2Note + fallbackSemitones;
        int cur = gt2Note;
        int found = 0;
        for (int s = 1; s <= 12 && found < scaleSteps; s++)
        {
            cur = gt2Note + s;
            int pc = (cur - Gt2Constants.NoteMin) % 12;
            if ((pitchMask & (1 << pc)) != 0)
                found++;
        }
        return found == scaleSteps ? cur : gt2Note + fallbackSemitones;
    }

    // ───────────────────────────── Order-Matrix Block Operations ─────────────────────────────

    private (int BlockStart, int BlockLen) GetCurrentBarBlockRange()
    {
        if (Snapshot is not { } snap) return (0, 16);
        int bl = Math.Max(1, snap.BarRows);
        int start = (Math.Clamp(SelectedRow, 0, Math.Max(0, snap.TotalRows - 1)) / bl) * bl;
        int len = Math.Min(bl, Math.Max(1, snap.TotalRows - start));
        return (start, len);
    }

    public void DuplicateCurrentOrderBlock()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0) return;
        var (start, len) = GetCurrentBarBlockRange();
        if (start + len >= snap.TotalRows) return;

        PushUndoState();
        // Shift rows after the block down by len, then copy block into [start+len .. start+2*len-1]
        for (int ch = 0; ch < snap.TotalVoices; ch++)
        {
            var col = snap.ChannelRows[ch];
            for (int r = snap.TotalRows - 1; r >= start + len * 2; r--)
            {
                var src = col[r - len];
                WriteFullOverride(ch, r, src);
            }
            for (int i = 0; i < len && start + len + i < snap.TotalRows; i++)
            {
                var src = col[start + i];
                WriteFullOverride(ch, start + len + i, src);
            }
        }
        SelectedRow = Math.Min(snap.TotalRows - 1, start + len);
        CommitLiveEdit(advanceRow: false);
    }

    public void MoveCurrentOrderBlock(int deltaBlocks)
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0 || deltaBlocks == 0) return;
        var (start, len) = GetCurrentBarBlockRange();
        int target = start + deltaBlocks * len;
        if (target < 0 || target + len > snap.TotalRows) return;

        PushUndoState();
        for (int ch = 0; ch < snap.TotalVoices; ch++)
        {
            var col = snap.ChannelRows[ch];
            for (int i = 0; i < len; i++)
            {
                var a = col[start + i];
                var b = col[target + i];
                WriteFullOverride(ch, start + i, b);
                WriteFullOverride(ch, target + i, a);
            }
        }
        SelectedRow = target;
        CommitLiveEdit(advanceRow: false);
    }

    public void DeleteCurrentOrderBlock()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0) return;
        var (start, len) = GetCurrentBarBlockRange();

        PushUndoState();
        var empty = new TrackerRow { Note = Gt2Constants.NoteRest };
        for (int ch = 0; ch < snap.TotalVoices; ch++)
        {
            var col = snap.ChannelRows[ch];
            for (int r = start; r < snap.TotalRows - len; r++)
                WriteFullOverride(ch, r, col[r + len]);
            for (int r = Math.Max(start, snap.TotalRows - len); r < snap.TotalRows; r++)
                WriteFullOverride(ch, r, empty);
        }
        CommitLiveEdit(advanceRow: false);
    }

    private void WriteFullOverride(int ch, int row, TrackerRow src)
    {
        var ov = GetOrCreateOverride(ch, row);
        ov.Note = src.Note;
        ov.Inst = src.Inst;
        ov.Cmd = src.Cmd;
        ov.Data = src.Data;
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

    public async Task ApplySongTemplateAsync(string templateId)
    {
        switch ((templateId ?? "").Trim().ToLowerInvariant())
        {
            case "c64_game":
                _session.NumSidsIndex = 0;
                _session.MaxRamBytesText = "6138";
                await CreateNewStandaloneSongAsync(bpm: 125, bars: 16, tsNum: 4);
                break;
            case "orchestral_3sid":
                _session.NumSidsIndex = 2;
                _session.MaxRamBytesText = "";
                await CreateNewStandaloneSongAsync(bpm: 108, bars: 16, tsNum: 4);
                break;
            case "medieval_waltz":
                _session.NumSidsIndex = 1;
                ScaleIndex = 3; // D-Dorisch
                await CreateNewStandaloneSongAsync(bpm: 132, bars: 16, tsNum: 3);
                break;
        }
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
            _ = _preview.RenderAndLoadAsync(_preview.PositionSec, _preview.IsPlaying);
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
            _ = _preview.RenderAndLoadAsync(_preview.PositionSec, _preview.IsPlaying);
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
            _ = _preview.RenderAndLoadAsync(_preview.PositionSec, _preview.IsPlaying);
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

    private void UpdateBudgetMetrics(PreviewTrackerSnapshot snap)
    {
        int? maxRam = int.TryParse(_session.MaxRamBytesText?.Trim(), out int parsedRam) && parsedRam > 0 ? parsedRam : null;
        var m = snap.ComputeBudgetMetrics(maxRam);

        RamUsageText = $"{m.EstimatedTotalRamBytes / 1024.0:F1} / {m.TargetRamBytes / 1024.0:F1} KB";
        RamProgressPct = Math.Clamp(m.RamRatio * 100.0, 0.0, 100.0);
        RamStatusBrush = BrushForRatio(m.RamRatio);
        RamTooltip =
            $"Geschätzter C64-RAM-Bedarf ({m.EstimatedTotalRamBytes:N0} B / Limit {m.TargetRamBytes:N0} B):\n" +
            $"• GT2-Player ({snap.NumSids}-SID): ~{m.PlayerOverheadBytes:N0} B\n" +
            $"• Gepackte Patterns ({m.PatternCount}): {m.PackedPatternBytes:N0} B\n" +
            $"• Orderlists ({snap.TotalVoices}V): {m.OrderTotalBytes:N0} B (Peak {m.OrderPeakChannelBytes} B)\n" +
            $"• Instrumente ({m.ActiveInstrumentCount}) + Tabellen: {(m.ActiveInstrumentCount * 9) + ((m.WtRows + m.PtRows + m.FtRows + m.StRows) * 2):N0} B";

        PatternsBudgetText = $"{m.PatternCount}/{m.MaxPatterns} ({snap.ReusePct:F0}% Dedup)";
        PatternsStatusBrush = BrushForRatio(m.PatternRatio);
        InstBudgetText = $"{m.ActiveInstrumentCount}/{m.MaxInstruments}";
        TablesBudgetText = $"WT {m.WtRows} · PT {m.PtRows} · FT {m.FtRows} / {m.MaxTableRows}";
        OrderPeakText = $"{m.OrderPeakChannelBytes}/{m.MaxOrderBytes} B";
        OrderStatusBrush = BrushForRatio(m.OrderPeakRatio);

        var r = snap.EstimateRasterTime(_session.Multispeed, _session.VideoStandardIndex == 1);
        RasterBudgetText = $"~{r.EstimatedLines}/{r.FrameLines} Z. ({r.CpuPct:F0}%)";
        RasterStatusBrush = r.CpuPct switch
        {
            > 70.0 => new SolidColorBrush(Color.Parse("#F87171")),
            >= 40.0 => new SolidColorBrush(Color.Parse("#F0B45A")),
            _ => new SolidColorBrush(Color.Parse("#4ADE80")),
        };
    }

    private static IBrush BrushForRatio(double ratio) => ratio switch
    {
        > 1.0 => new SolidColorBrush(Color.Parse("#F87171")),   // red (over limit)
        >= 0.80 => new SolidColorBrush(Color.Parse("#F0B45A")), // amber (warning)
        _ => new SolidColorBrush(Color.Parse("#4ADE80")),       // emerald (healthy)
    };

    private void UpdateCellSummary()
    {
        if (Snapshot is not { } snap || SelectedChannel < 0 || SelectedChannel >= snap.TotalVoices || SelectedRow < 0 || SelectedRow >= snap.TotalRows)
        {
            SelectedCellSummary = "";
            LiveRegisterStrip = "";
            return;
        }

        var row = snap.ChannelRows[SelectedChannel][SelectedRow];
        int chip = (SelectedChannel / 3) + 1;
        int voiceInChip = (SelectedChannel % 3) + 1;
        int bar = snap.BarForRow(SelectedRow);
        string rowLbl = HexRowNumbers ? $"{SelectedRow:X3}" : $"{SelectedRow:D4}";
        var ord = snap.FindOrderEntryAtRow(SelectedChannel, SelectedRow);
        string patLbl = ord is not null ? $"P{ord.PatternId:X2}" : "—";
        string noteLbl = Gt2Formatter.FormatNote(row.Note);

        var parts = new List<string>
        {
            $"SID {chip} · V{voiceInChip}",
            $"Takt {bar}",
            $"Row {rowLbl}",
            patLbl,
            noteLbl,
        };

        if (row.Inst > 0)
        {
            var ins = snap.FindInstrument(row.Inst);
            parts.Add(ins is not null ? $"Inst {row.Inst:X2} ({ins.Name})" : $"Inst {row.Inst:X2}");
        }
        string fxDesc = Gt2Formatter.DescribeCmd(row.Cmd, row.Data);
        if (!string.IsNullOrEmpty(fxDesc))
            parts.Add($"FX {Gt2Formatter.FormatCmd(row.Cmd, row.Data)} ({fxDesc})");

        SelectedCellSummary = string.Join("  ·  ", parts);
        UpdateLiveRegisterStrip(SelectedRow);
    }

    // ───────────────────────────── Live SID Register Strip ($D400–$D418) ─────────────────────────────

    public void UpdateLiveRegisterStrip(int refRow)
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0 || SelectedChannel < 0 || SelectedChannel >= snap.TotalVoices)
        {
            LiveRegisterStrip = "";
            return;
        }

        var s = snap.GetVoiceRegisterSummaryAt(SelectedChannel, refRow);
        int regBase = 0xD400 + (s.Channel / 3) * 0x20 + (s.Channel % 3) * 7;
        string waveTxt = Gt2Formatter.FormatWaveShort(s.WaveBits);
        if (s.GateOn)
            waveTxt = waveTxt == "—" ? "GATE" : $"{waveTxt}+GATE";

        LiveRegisterStrip = $"${regBase:X4} · V{s.Channel + 1} · {s.NoteText} · WAVE {waveTxt} · AD {s.Ad:X2} · SR {s.Sr:X2} · FLT {s.FilterTag}";
    }

    // ───────────────────────────── Row-Audition (Alt+Space) ─────────────────────────────

    public void AuditionCurrentRowChord()
    {
        if (Snapshot is not { } snap || SelectedRow < 0 || SelectedRow >= snap.TotalRows)
            return;

        for (int ch = 0; ch < snap.TotalVoices; ch++)
        {
            var cell = snap.ChannelRows[ch][SelectedRow];
            if (cell.Note is < Gt2Constants.NoteMin or > Gt2Constants.NoteMax)
                continue;

            int instId = cell.Inst;
            if (instId <= 0)
            {
                var col = snap.ChannelRows[ch];
                for (int r = SelectedRow - 1; r >= 0; r--)
                {
                    if (col[r].Inst > 0) { instId = col[r].Inst; break; }
                }
            }
            if (instId <= 0)
                instId = FocusedInstrumentId > 0 ? FocusedInstrumentId : 1;

            if (snap.FindInstrument(instId) is { } ins)
            {
                int midiPitch = Math.Clamp((cell.Note - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset, 12, 108);
                PreviewAudioService.AuditionSidInstrument(ins, midiPitch, _session.Is6581, _session.Multispeed, 0.30f);
            }
        }
    }

    // ───────────────────────────── Command Palette (Ctrl+K) ─────────────────────────────

    private static readonly TrackerCommandItem[] AllCommands =
    [
        new("new_song", "Neuer leerer SID-Song", "", "Datei"),
        new("import_sng", "GoatTracker .sng-Datei öffnen…", "", "Datei"),
        new("export_mid", "Song als Standard-MIDI (.mid) exportieren…", "", "Datei"),
        new("toggle_edit", "Edit-Modus umschalten", "Space", "Editor"),
        new("toggle_wide", "Wide-Modus (Klartext-Namen) umschalten", "", "Ansicht"),
        new("audition_row", "Aktuelle Zeile als SID-Akkord vorhören", "Alt+Space", "Playback"),
        new("pack_arp", "Akkord in 1-Stimmen-Arpeggio packen", "", "Komposition"),
        new("triad", "Diatonischen Dreiklang auf V1–V3 verteilen", "", "Komposition"),
        new("bordun", "Quint-Bordun (+7 st) auf Nachbarstimme", "", "Komposition"),
        new("humanize", "Groove: Beat-Dynamik (Humanize)", "", "Groove"),
        new("legato", "Groove: Legato-Kette (300)", "", "Groove"),
        new("swing", "Groove: Swing Funk-Tempo (E01)", "", "Groove"),
        new("interp_fx", "FX-Werte in Markierung interpolieren", "Ctrl+I", "Editor"),
        new("toggle_drums", "16-Step C64 Drum-Sequencer ein-/ausblenden", "", "Werkzeuge"),
        new("find_replace", "Instrument suchen & ersetzen / FX bereinigen", "Ctrl+H", "Werkzeuge"),
        new("next_conflict", "Zum nächsten SID-Filter-Konflikt springen", "", "Diagnose"),
        new("stream_u64", "Song direkt auf Ultimate 64 streamen", "", "Hardware"),
        new("bypass_edits", "A/B-Bypass (Original vs. Tracker-Edits)", "", "Editor"),
        new("capture_notes", "Retrospective Capture: letzte Noten einfügen", "", "Editor"),
        new("shortcuts_help", "Tastenkürzel-Übersicht anzeigen", "F1", "Hilfe"),
    ];

    partial void OnCommandSearchTextChanged(string value) => RefreshFilteredCommands();

    public void RefreshFilteredCommands()
    {
        FilteredCommands.Clear();
        string q = (CommandSearchText ?? "").Trim();
        foreach (var cmd in AllCommands)
        {
            if (string.IsNullOrEmpty(q)
                || cmd.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                || cmd.Category.Contains(q, StringComparison.OrdinalIgnoreCase)
                || cmd.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
                || cmd.Shortcut.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredCommands.Add(cmd);
            }
        }
    }

    public void OpenCommandPalette()
    {
        IsFindReplaceOpen = false;
        IsShortcutsHelpOpen = false;
        CommandSearchText = "";
        RefreshFilteredCommands();
        IsCommandPaletteOpen = true;
    }

    public void CloseCommandPalette() => IsCommandPaletteOpen = false;

    public void OpenFindReplace()
    {
        IsCommandPaletteOpen = false;
        IsShortcutsHelpOpen = false;
        if (FocusedInstrumentId > 0)
            FindInstHex = $"{FocusedInstrumentId:X2}";
        IsFindReplaceOpen = true;
    }

    public void CloseFindReplace() => IsFindReplaceOpen = false;

    public void ToggleShortcutsHelp()
    {
        bool next = !IsShortcutsHelpOpen;
        if (next)
        {
            IsCommandPaletteOpen = false;
            IsFindReplaceOpen = false;
        }
        IsShortcutsHelpOpen = next;
    }

    public bool ExecuteBuiltInCommand(string id)
    {
        switch (id)
        {
            case "toggle_edit":
                IsEditMode = !IsEditMode;
                return true;
            case "toggle_wide":
                IsWideMode = !IsWideMode;
                return true;
            case "audition_row":
                AuditionCurrentRowChord();
                return true;
            case "triad":
                ApplyCompositionHelper(0);
                return true;
            case "bordun":
                ApplyCompositionHelper(1);
                return true;
            case "humanize":
                ApplyGrooveHelper(0);
                return true;
            case "legato":
                ApplyGrooveHelper(1);
                return true;
            case "swing":
                ApplyGrooveHelper(2);
                return true;
            case "interp_fx":
                InterpolateFxInSelection();
                return true;
            case "toggle_drums":
                ShowDrumSequencer = !ShowDrumSequencer;
                return true;
            case "find_replace":
                OpenFindReplace();
                return true;
            case "next_conflict":
                JumpToNextFilterConflict();
                return true;
            case "bypass_edits":
                if (HasOverrides)
                    BypassEdits = !BypassEdits;
                return true;
            case "capture_notes":
                CaptureRecentNotesToCursor();
                return true;
            case "shortcuts_help":
                ToggleShortcutsHelp();
                return true;
            default:
                return false;
        }
    }

    // ───────────────────────────── Find & Replace (Ctrl+H) ─────────────────────────────

    public int ReplaceInstrumentInSong()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0) return 0;
        if (!byte.TryParse((FindInstHex ?? "").Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte fromInst)
            || !byte.TryParse((ReplaceInstHex ?? "").Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte toInst))
            return 0;

        if (fromInst == 0 || toInst == 0 || fromInst > Gt2Constants.MaxInstruments || toInst > Gt2Constants.MaxInstruments || fromInst == toInst)
            return 0;

        int c0 = FindCurrentVoiceOnly ? Math.Clamp(SelectedChannel, 0, snap.TotalVoices - 1) : 0;
        int c1 = FindCurrentVoiceOnly ? c0 : snap.TotalVoices - 1;
        int count = 0;
        bool pushed = false;

        for (int ch = c0; ch <= c1; ch++)
        {
            var col = snap.ChannelRows[ch];
            for (int r = 0; r < snap.TotalRows; r++)
            {
                if (col[r].Inst != fromInst) continue;
                if (!pushed) { PushUndoState(); pushed = true; }
                var ov = GetOrCreateOverride(ch, r);
                ov.Inst = toInst;
                count++;
            }
        }

        if (count > 0)
            CommitLiveEdit(advanceRow: false);
        return count;
    }

    public int StripAllFxInSelectionOrVoice()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0) return 0;

        int r0, r1, c0, c1;
        if (HasBlockSelection)
        {
            (r0, r1, c0, c1) = GetEffectiveSelectionRange();
            r0 = Math.Clamp(r0, 0, snap.TotalRows - 1);
            r1 = Math.Clamp(r1, r0, snap.TotalRows - 1);
            c0 = Math.Clamp(c0, 0, snap.TotalVoices - 1);
            c1 = Math.Clamp(c1, c0, snap.TotalVoices - 1);
        }
        else
        {
            r0 = 0;
            r1 = snap.TotalRows - 1;
            c0 = FindCurrentVoiceOnly || SelectedChannel >= 0
                ? Math.Clamp(SelectedChannel, 0, snap.TotalVoices - 1)
                : 0;
            c1 = c0;
        }

        int count = 0;
        bool pushed = false;
        for (int ch = c0; ch <= c1; ch++)
        {
            var col = snap.ChannelRows[ch];
            for (int r = r0; r <= r1; r++)
            {
                if (col[r].Cmd == 0 && col[r].Data == 0) continue;
                if (!pushed) { PushUndoState(); pushed = true; }
                var ov = GetOrCreateOverride(ch, r);
                ov.Cmd = 0;
                ov.Data = 0;
                count++;
            }
        }

        if (count > 0)
            CommitLiveEdit(advanceRow: false);
        return count;
    }

    public bool JumpToNextFilterConflict()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0) return false;
        int start = Math.Clamp(SelectedRow, 0, snap.TotalRows - 1);
        for (int offset = 1; offset <= snap.TotalRows; offset++)
        {
            int r = (start + offset) % snap.TotalRows;
            for (int chip = 0; chip < snap.NumSids; chip++)
            {
                if (!snap.GetChipFilterStateAt(chip, r).HasConflict)
                    continue;
                int targetCh = (SelectedChannel / 3 == chip) ? SelectedChannel : chip * 3;
                SelectCell(r, targetCh, seekIfRequested: true);
                return true;
            }
        }
        return false;
    }

    // ───────────────────────────── 16-Step C64 Drum Sequencer ─────────────────────────────

    private void InitializeDrumTracks()
    {
        DrumTracks.Clear();
        DrumTracks.Add(CreateDrumTrack("Kick", 28, (byte)(Gt2Constants.NoteMin + 24)));      // C-2
        DrumTracks.Add(CreateDrumTrack("Snare", 28, (byte)(Gt2Constants.NoteMin + 38)));     // D-3
        DrumTracks.Add(CreateDrumTrack("Tamburin", 28, (byte)(Gt2Constants.NoteMin + 54)));  // F#4
        DrumTracks.Add(CreateDrumTrack("Hi-Hat", 28, (byte)(Gt2Constants.NoteMin + 70)));    // A#5
        ApplyDrumPreset("estampie");
    }

    private static DrumTrackRowVm CreateDrumTrack(string name, int instId, byte note)
    {
        var row = new DrumTrackRowVm
        {
            Name = name,
            InstId = instId,
            DefaultGt2Note = note,
        };
        for (int i = 0; i < 16; i++)
            row.Steps.Add(new DrumStepVm { StepIndex = i });
        return row;
    }

    private void ResolveDrumTrackInstruments(PreviewTrackerSnapshot snap)
    {
        if (DrumTracks.Count < 4) return;
        DrumTracks[0].InstId = ResolveDrumInst(snap, ["pauke", "kick", "bassdrum"]);
        DrumTracks[1].InstId = ResolveDrumInst(snap, ["snare", "tabor", "kastagn"]);
        DrumTracks[2].InstId = ResolveDrumInst(snap, ["tamburin", "tamb"]);
        DrumTracks[3].InstId = ResolveDrumInst(snap, ["schell", "hat", "hi-hat", "hihat", "cymbal"]);
    }

    private static int ResolveDrumInst(PreviewTrackerSnapshot snap, string[] keywords)
    {
        foreach (var ins in snap.Instruments)
        {
            if (ins.Id < 1 || ins.Id > Gt2Constants.MaxInstruments) continue;
            foreach (var kw in keywords)
                if (ins.Name.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    return ins.Id;
        }
        if (snap.FindInstrument(28) is not null)
            return 28;
        foreach (var ins in snap.Instruments)
        {
            if (ins.Id < 1 || ins.Id > Gt2Constants.MaxInstruments) continue;
            if (ins.Name.Contains("perc", StringComparison.OrdinalIgnoreCase)
                || ins.Name.Contains("drum", StringComparison.OrdinalIgnoreCase)
                || ins.Name.Contains("tamb", StringComparison.OrdinalIgnoreCase)
                || ins.Name.Contains("pauke", StringComparison.OrdinalIgnoreCase)
                || ins.Name.Contains("schell", StringComparison.OrdinalIgnoreCase))
                return ins.Id;
        }
        return 1;
    }

    public void ApplyDrumPreset(string preset)
    {
        if (DrumTracks.Count < 4) return;

        int[][] pattern = (preset ?? "").Trim().ToLowerInvariant() switch
        {
            "estampie" =>
            [
                [0, 6, 8],
                [4, 12],
                [2, 6, 10, 14],
                [0, 3, 6, 9, 12, 15],
            ],
            "march" =>
            [
                [0, 4, 8, 12],
                [4, 12, 14, 15],
                [0, 8],
                [2, 6, 10, 14],
            ],
            "waltz" =>
            [
                [0, 12],
                [4, 8],
                [2, 6, 10, 14],
                [4, 8, 12],
            ],
            "pop" =>
            [
                [0, 8, 10],
                [4, 12],
                [4, 12],
                [0, 2, 4, 6, 8, 10, 12, 14],
            ],
            _ => [[], [], [], []], // "clear"
        };

        for (int t = 0; t < 4; t++)
        {
            var activeSet = new HashSet<int>(pattern[t]);
            foreach (var step in DrumTracks[t].Steps)
                step.IsActive = activeSet.Contains(step.StepIndex);
        }
    }

    public void WriteDrumPatternToCurrentBar()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0 || SelectedChannel < 0 || SelectedChannel >= snap.TotalVoices)
            return;
        if (DrumTracks.Count < 4) return;

        var (barStart, barLen) = GetCurrentBarBlockRange();
        int stride = barLen >= 32 ? Math.Max(1, barLen / 16) : 1;
        int stepsToWrite = Math.Min(16, Math.Max(1, barLen / stride));

        PushUndoState();
        for (int step = 0; step < stepsToWrite; step++)
        {
            int row = barStart + step * stride;
            if (row < 0 || row >= snap.TotalRows) break;

            // Priority: Kick > Snare > Tamburin > Hi-Hat
            DrumTrackRowVm? chosen = null;
            for (int t = 0; t < DrumTracks.Count; t++)
            {
                if (step < DrumTracks[t].Steps.Count && DrumTracks[t].Steps[step].IsActive)
                {
                    chosen = DrumTracks[t];
                    break;
                }
            }

            var ov = GetOrCreateOverride(SelectedChannel, row);
            if (chosen is not null)
            {
                ov.Note = chosen.DefaultGt2Note;
                ov.Inst = (byte)Math.Clamp(chosen.InstId, 1, Gt2Constants.MaxInstruments);
            }
            else
            {
                ov.Note = Gt2Constants.NoteRest;
                ov.Inst = 0;
            }
        }

        CommitLiveEdit(advanceRow: false);
    }
}
