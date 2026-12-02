using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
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

/// <summary>
/// ViewModel for the modern 3/6/9-channel SID Tracker workspace (Pattern Order Matrix,
/// multi-channel GT2 Pattern/Song Grid, live playhead sync and Synth-tab shortcuts).
/// </summary>
public sealed partial class TrackerViewModel : ObservableObject
{
    private readonly ProjectSession _session;
    private readonly PreviewController _preview;

    public TrackerViewModel(ProjectSession session, PreviewController preview)
    {
        _session = session;
        _preview = preview;
        _session.MidiLoaded += OnDataInvalidated;
        _preview.SidInstrumentsRefreshed += RefreshFromPreview;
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
    public ObservableCollection<TrackerTableRow> WaveTableRows { get; } = [];
    public ObservableCollection<TrackerTableRow> PulseTableRows { get; } = [];
    public ObservableCollection<TrackerTableRow> FilterTableRows { get; } = [];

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

    [ObservableProperty] private int _selectedRow;
    [ObservableProperty] private int _selectedChannel;
    [ObservableProperty] private TrackerSubColumn _selectedSubColumn = TrackerSubColumn.Note;
    [ObservableProperty] private bool _isEditMode;
    [ObservableProperty] private int _editOctave = 4;
    [ObservableProperty] private int _editStep = 1;
    [ObservableProperty] private int _overrideCount;
    [ObservableProperty] private bool _canUndo;
    [ObservableProperty] private bool _canRedo;
    [ObservableProperty] private int _hoveredPatternId = -1;

    private readonly Stack<List<TrackerCellOverride>> _undoStack = new();
    private readonly Stack<List<TrackerCellOverride>> _redoStack = new();
    private readonly HashSet<(int Ch, int Row)> _overrideLookup = [];

    public bool HasOverrides => OverrideCount > 0;
    public string OverrideBadgeText => OverrideCount == 1 ? "1 Edit" : $"{OverrideCount} Edits";
    public IReadOnlyList<int> OctaveChoices => [1, 2, 3, 4, 5, 6];
    public IReadOnlyList<int> StepChoices => [0, 1, 2, 4, 8];

    partial void OnIsEditModeChanged(bool value) => VisualsChanged?.Invoke();
    partial void OnSelectedSubColumnChanged(TrackerSubColumn value) => VisualsChanged?.Invoke();
    partial void OnOverrideCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasOverrides));
        OnPropertyChanged(nameof(OverrideBadgeText));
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
            RebuildOverrideLookup();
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

    public void SelectCell(int row, int channel, TrackerSubColumn subCol, bool seekIfRequested = false)
    {
        SelectedSubColumn = subCol;
        SelectCell(row, channel, seekIfRequested);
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

        PushUndoState();
        var ov = GetOrCreateOverride(SelectedChannel, SelectedRow);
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

        CommitLiveEdit(advanceRow: true);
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
    }
}
