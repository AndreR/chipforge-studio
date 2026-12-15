using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core;
using ChipForge.Gui.Services;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

public sealed partial class TrackerInstrumentCard : ObservableObject
{
    private static readonly ConcurrentDictionary<uint, (IImmutableSolidColorBrush Solid, IImmutableSolidColorBrush Soft)> BrushCache = new();

    public required int Id { get; init; }
    public required string IdHex { get; init; }
    public required string Name { get; init; }
    public required string WaveTag { get; init; }
    public required string AdsrText { get; init; }
    public required int TriggerCount { get; init; }
    public required Color AccentColor { get; init; }
    [ObservableProperty] private bool _isSelected;
    public IBrush AccentBrush => GetOrCreateBrushes(AccentColor).Solid;
    public IBrush AccentSoftBrush => GetOrCreateBrushes(AccentColor).Soft;
    public string CountText => TriggerCount > 0 ? $"{TriggerCount}×" : "—";

    private static (IImmutableSolidColorBrush Solid, IImmutableSolidColorBrush Soft) GetOrCreateBrushes(Color color)
        => BrushCache.GetOrAdd(color.ToUInt32(), _ => (
            new ImmutableSolidColorBrush(color),
            new ImmutableSolidColorBrush(Color.FromArgb(36, color.R, color.G, color.B))));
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

public enum OrderContextAction
{
    NewEmpty,
    MakeUnique,
    InsertSlot,
    DuplicateSlot,
    DeleteSlot,
    RepeatIncrement,
    RepeatDecrement,
    TransposeIncrement,
    TransposeDecrement,
    TransposeReset,
    SetLoop,
}

public sealed record TrackerTableRow(string IndexHex, string LeftHex, string RightHex, string Meaning);

/// <summary>
/// ViewModel for the modern 3/6/9-channel SID Tracker workspace (Pattern Order Matrix,
/// multi-channel GT2 Pattern/Song Grid, live playhead sync and Synth-tab shortcuts).
/// </summary>
public sealed partial class TrackerViewModel : ObservableObject, IDisposable
{
    private static IBrush ResolveThemeBrush(string key, string fallbackHex)
        => Avalonia.Application.Current is { } app
           && Avalonia.Controls.ResourceNodeExtensions.TryFindResource(app, key, out var res)
           && res is IBrush b
            ? b
            : new ImmutableSolidColorBrush(Color.Parse(fallbackHex));

    private static IBrush StatusGreenBrush => ResolveThemeBrush("OkBrush", "#16A36A");
    private static IBrush StatusAmberBrush => ResolveThemeBrush("WarnBrush", "#C98A06");
    private static IBrush StatusRedBrush => ResolveThemeBrush("ErrorBrush", "#D63A3F");
    private static IBrush StatusNeutralBrush => ResolveThemeBrush("TextPrimaryBrush", "#475062");

    private readonly ProjectSession _session;
    private readonly PreviewController _preview;
    private readonly MidiInputService _midiIn;
    private readonly bool _ownsMidiIn;
    private readonly HashSet<int> _heldMidiNotes = [];
    private bool _disposed;

    public TrackerViewModel(ProjectSession session, PreviewController preview, MidiInputService? midiInput = null)
    {
        _session = session;
        _preview = preview;
        _ownsMidiIn = midiInput is null;
        _midiIn = midiInput ?? new MidiInputService();
        _session.MidiLoaded += OnDataInvalidated;
        _session.ProjectLoaded += OnProjectLoaded;
        _session.PropertyChanged += OnSessionPropertyChanged;
        _session.UndoHistory.HistoryChanged += OnUndoHistoryChanged;
        _session.TrackerStateRestored += OnTrackerStateRestored;
        _session.CaptureTrackerCursor = () => (SelectedRow, SelectedChannel);
        _preview.SidInstrumentsRefreshed += RefreshFromPreview;
        _midiIn.NoteOn += OnMidiNoteOn;
        _midiIn.NoteOff += OnMidiNoteOff;
        _midiIn.SelectedDeviceIndexChanged += OnMidiSelectedDeviceIndexChanged;
        _midiIn.DevicesRefreshed += OnMidiDevicesRefreshed;
        Loc.Instance.PropertyChanged += OnLocalePropertyChanged;
        InitializeDrumTracks();
        RefreshFilteredCommands();
        if (_ownsMidiIn)
            _midiIn.RefreshDevices();
        RefreshFromPreview();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _session.MidiLoaded -= OnDataInvalidated;
        _session.ProjectLoaded -= OnProjectLoaded;
        _session.PropertyChanged -= OnSessionPropertyChanged;
        _session.UndoHistory.HistoryChanged -= OnUndoHistoryChanged;
        _session.TrackerStateRestored -= OnTrackerStateRestored;
        if (_session.CaptureTrackerCursor is not null)
            _session.CaptureTrackerCursor = null;
        _preview.SidInstrumentsRefreshed -= RefreshFromPreview;
        _midiIn.NoteOn -= OnMidiNoteOn;
        _midiIn.NoteOff -= OnMidiNoteOff;
        _midiIn.SelectedDeviceIndexChanged -= OnMidiSelectedDeviceIndexChanged;
        _midiIn.DevicesRefreshed -= OnMidiDevicesRefreshed;
        Loc.Instance.PropertyChanged -= OnLocalePropertyChanged;
        ReleaseAllMidiNotes();
        if (_ownsMidiIn)
            _midiIn.Dispose();
    }

    private void OnSessionPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProjectSession.NumSidsIndex)
            or nameof(ProjectSession.HasActiveSong)
            or nameof(ProjectSession.ActiveSubtuneIndex))
        {
            NotifySubtuneActionStatesChanged();
        }
    }

    private void OnLocalePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or "Item[]"))
            return;

        if (_ownsMidiIn)
            _midiIn.RefreshDevices();
        RefreshFilteredCommands();

        int savedScale = ScaleIndex;
        OnPropertyChanged(nameof(ScaleNames));
        ScaleIndex = savedScale;
        OnPropertyChanged(nameof(ScaleIndex));

        string autoPatLen = Loc.Instance["TrackerPatLenAuto"];
        if (PatternLengthChoices[0] != autoPatLen)
        {
            PatternLengthChoices[0] = autoPatLen;
            OnPropertyChanged(nameof(SelectedColumnPatternLengthIndex));
        }

        OnPropertyChanged(nameof(DrumWriteBarTip));
        OnPropertyChanged(nameof(StandaloneBpmText));

        if (Snapshot is { } snap && HasSnapshot)
        {
            StatsText = FormatStatsText(snap);
            UpdateBudgetMetrics(snap);
        }
        else
        {
            StatsText = _session.HasMidi ? Loc.Instance["TrackerNoSnapshotHint"] : Loc.Instance["NoMidiLoaded"];
        }

        UpdateCellSummary();
        VisualsChanged?.Invoke();
    }

    private static string FormatStatsText(PreviewTrackerSnapshot snap)
    {
        var models = string.Join("/", snap.ChipModels.Select(m => m == SidChipModel.Mos6581 ? "6581" : "8580"));
        string dedup = snap.ReusePct.ToString("F0", Loc.Instance.CurrentCulture);
        return $"{snap.NumSids}× SID ({models}) · {snap.TotalVoices}V · {snap.Patterns.Count} Patterns · {dedup} % Dedup · {snap.TsNum}/{snap.TsDen}";
    }

    public ProjectSession Session => _session;
    public PreviewController Preview => _preview;

    /// <summary>Raised when the user wants to jump directly to an instrument in the Synth workspace.</summary>
    public event Action<int>? EditInstrumentRequested;

    /// <summary>Raised when the underlying tracker snapshot or highlight state changed so custom controls repaint.</summary>
    public event Action? VisualsChanged;

    /// <summary>Raised when an orderlist slot should be focused in the Order Matrix.</summary>
    public event Action<int, int>? OrderSlotFocused;

    /// <summary>Raised when a non-blocking status notice or limit warning should be displayed.</summary>
    public event Action<string>? StatusNoticeRequested;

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
    [ObservableProperty] private bool _showRegisterInspector;
    [ObservableProperty] private int _inspectorChipIndex;
    private bool _suppressInspectorChipRefresh;
    [ObservableProperty] private bool _showAllInstruments;
    [ObservableProperty] private double _orderMatrixWidth = 304.0;

    // Budget metrics
    [ObservableProperty] private string _ramUsageText = "—";
    [ObservableProperty] private double _ramProgressPct;
    [ObservableProperty] private IBrush _ramStatusBrush = StatusGreenBrush;
    [ObservableProperty] private string _ramTooltip = "";
    [ObservableProperty] private string _patternsBudgetText = "—";
    [ObservableProperty] private IBrush _patternsStatusBrush = StatusNeutralBrush;
    [ObservableProperty] private string _instBudgetText = "—";
    [ObservableProperty] private IBrush _instStatusBrush = StatusNeutralBrush;
    [ObservableProperty] private string _tablesBudgetText = "—";
    [ObservableProperty] private IBrush _tablesStatusBrush = StatusNeutralBrush;
    [ObservableProperty] private string _orderPeakText = "—";
    [ObservableProperty] private IBrush _orderStatusBrush = StatusNeutralBrush;
    [ObservableProperty] private string _rasterBudgetText = "—";
    [ObservableProperty] private IBrush _rasterStatusBrush = StatusGreenBrush;
    [ObservableProperty] private string _liveRegisterStrip = "";

    // Cursor, Pattern & Instrument Focus
    [ObservableProperty] private int _selectedRow;
    [ObservableProperty] private int _selectedChannel;
    [ObservableProperty] private int _hoveredPatternId = -1;
    [ObservableProperty] private int _focusedPatternStartRow;
    [ObservableProperty] private int _focusedPatternLength = 16;
    [ObservableProperty] private int _focusedPatternId;
    [ObservableProperty] private string _focusedPatternHeader = "";
    [ObservableProperty] private int _focusedInstrumentId;
    [ObservableProperty] private string _focusedInstrumentTitle = "";
    [ObservableProperty] private string _focusedInstrumentMeta = "";
    [ObservableProperty] private string _selectedCellSummary = "";
    [ObservableProperty] private bool _hasFocusedInstrument;

    private static readonly int?[] PatternLengthValues = [null, 8, 12, 16, 24, 32, 48, 64, 128];

    public ObservableCollection<string> PatternLengthChoices { get; } =
        [Loc.Instance["TrackerPatLenAuto"], "8", "12", "16", "24", "32", "48", "64", "128"];

    public decimal? FocusedPatternLengthSpin
    {
        get => FocusedPatternLength;
        set
        {
            if (value is null) return;
            int next = Math.Clamp((int)Math.Round(value.Value), 1, Gt2Constants.MaxPatternRows);
            if (next == FocusedPatternLength) return;
            ResizeFocusedPattern(next);
        }
    }

    partial void OnFocusedPatternLengthChanged(int value)
        => OnPropertyChanged(nameof(FocusedPatternLengthSpin));

    public string SelectedColumnPatternLengthLabel => $"V{Math.Clamp(SelectedChannel, 0, 8) + 1} Pat";

    public int SelectedColumnPatternLengthIndex
    {
        get
        {
            int ch = Math.Clamp(SelectedChannel, 0, _session.ChannelPatternLens.Length - 1);
            int? cur = _session.ChannelPatternLens[ch];
            int idx = Array.IndexOf(PatternLengthValues, cur);
            return idx >= 0 ? idx : 0;
        }
        set
        {
            if (value < 0) return;
            int ch = Math.Clamp(SelectedChannel, 0, _session.ChannelPatternLens.Length - 1);
            int clamped = Math.Clamp(value, 0, PatternLengthValues.Length - 1);
            int? next = PatternLengthValues[clamped];
            if (_session.ChannelPatternLens[ch] == next) return;
            var before = _session.CaptureTrackerState();
            _session.ChannelPatternLens[ch] = next;
            OnPropertyChanged();
            ApplyChannelPatternLengthToArrangement(ch, next);
            _session.MarkDirty();
            _session.NotifyTrackerOverridesChanged();
            var after = _session.CaptureTrackerState();
            _session.UndoHistory.Push(new DelegateUndoCommand(
                "Pattern Length",
                undo: () => _session.RestoreTrackerState(before),
                redo: () => _session.RestoreTrackerState(after)));
            if (_session.HasActiveSong && !_preview.IsRendering)
                _preview.RenderAndLoadAsync(_preview.PositionSec, _preview.IsPlaying).FireAndForget(context: "Tracker");
        }
    }

    partial void OnSelectedChannelChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedColumnPatternLengthLabel));
        OnPropertyChanged(nameof(SelectedColumnPatternLengthIndex));
    }

    public bool IsPatternMode { get => ViewMode == TrackerViewMode.Patterns; set { if (value) ViewMode = TrackerViewMode.Patterns; } }
    public bool IsSinglePatternMode { get => ViewMode == TrackerViewMode.SinglePattern; set { if (value) ViewMode = TrackerViewMode.SinglePattern; } }
    public bool IsSongFlowMode { get => ViewMode == TrackerViewMode.SongFlow; set { if (value) ViewMode = TrackerViewMode.SongFlow; } }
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

    partial void OnChipFilterChanged(int value)
    {
        OnPropertyChanged(nameof(IsChipAll));
        OnPropertyChanged(nameof(IsChip1));
        OnPropertyChanged(nameof(IsChip2));
        OnPropertyChanged(nameof(IsChip3));
        VisualsChanged?.Invoke();
    }

    public bool IsOrderMatrixVisible => HasSnapshot && ShowOrderMatrix;
    public bool IsInstrumentDockVisible => HasSnapshot && ShowInstrumentDock;
    public bool IsRegisterInspectorVisible => HasSnapshot && ShowRegisterInspector;
    public bool IsInspectorChip1 { get => InspectorChipIndex == 0; set { if (value) InspectorChipIndex = 0; } }
    public bool IsInspectorChip2 { get => InspectorChipIndex == 1; set { if (value) InspectorChipIndex = 1; } }
    public bool IsInspectorChip3 { get => InspectorChipIndex == 2; set { if (value) InspectorChipIndex = 2; } }

    partial void OnHasSnapshotChanged(bool value)
    {
        OnPropertyChanged(nameof(IsOrderMatrixVisible));
        OnPropertyChanged(nameof(IsInstrumentDockVisible));
        OnPropertyChanged(nameof(IsRegisterInspectorVisible));
    }

    partial void OnShowOrderMatrixChanged(bool value) => OnPropertyChanged(nameof(IsOrderMatrixVisible));
    partial void OnShowInstrumentDockChanged(bool value) => OnPropertyChanged(nameof(IsInstrumentDockVisible));

    partial void OnShowRegisterInspectorChanged(bool value)
    {
        OnPropertyChanged(nameof(IsRegisterInspectorVisible));
        if (value)
        {
            int refRow = _preview.IsPlaying && Snapshot is { TotalRows: > 0 } s
                ? s.RowForTime(_preview.PositionSec)
                : SelectedRow;
            UpdateLiveRegisters(refRow);
        }
    }

    partial void OnInspectorChipIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsInspectorChip1));
        OnPropertyChanged(nameof(IsInspectorChip2));
        OnPropertyChanged(nameof(IsInspectorChip3));
        if (_suppressInspectorChipRefresh)
            return;
        int refRow = _preview.IsPlaying && Snapshot is { TotalRows: > 0 } s
            ? s.RowForTime(_preview.PositionSec)
            : SelectedRow;
        UpdateLiveRegisters(refRow);
    }

    partial void OnIsWideModeChanged(bool value) => VisualsChanged?.Invoke();
    partial void OnHexRowNumbersChanged(bool value) => VisualsChanged?.Invoke();
    partial void OnHoveredPatternIdChanged(int value) => VisualsChanged?.Invoke();
    partial void OnShowAllInstrumentsChanged(bool value) => RebuildInstrumentCards();

    private void OnDataInvalidated()
    {
        ResetBypassEditsQuietly();
        _pendingEditedCells.Clear();
        _pendingUndoBefore = null;
        RefreshFromPreview();
    }

    private void OnProjectLoaded()
    {
        SyncBypassEditsFromSession(clearCachedArrangement: true);
        _pendingEditedCells.Clear();
        _pendingUndoBefore = null;
        RefreshFromPreview();
    }

    public void RefreshFromPreview()
    {
        SyncBypassEditsFromSession(clearCachedArrangement: false);
        SyncSubtunesFromSession();
        Snapshot = PreviewAudioService.LastTrackerSnapshot;
        if (Snapshot is null
            && PreviewAudioService.LastSidInstruments.Count > 0
            && (GetActiveMutableArrangement() ?? _session.TrackerBaselineArrangement) is { Patterns.Count: > 0 } fallbackArr)
        {
            RebuildSnapshotImmediate(fallbackArr);
            return;
        }
        HasSnapshot = Snapshot is not null && Snapshot.TotalRows > 0;
        Instruments.Clear();

        if (Snapshot is { } snap && HasSnapshot)
        {
            StatsText = FormatStatsText(snap);
            OrderMatrixWidth = snap.NumSids switch { 1 => 148.0, 2 => 238.0, _ => 328.0 };
            HasMultiSid = snap.NumSids >= 2;
            HasThirdSid = snap.NumSids >= 3;
            if (ChipFilter > snap.NumSids)
                ChipFilter = 0;
            if (InspectorChipIndex >= snap.NumSids)
                InspectorChipIndex = 0;

            RebuildInstrumentCards();
            ResolveDrumTrackInstruments(snap);
            RebuildOverrideLookup();
            SyncBookmarksCollection();
            UpdateBudgetMetrics(snap);

            SelectedRow = Math.Clamp(SelectedRow, 0, Math.Max(0, snap.TotalRows - 1));
            SelectedChannel = Math.Clamp(SelectedChannel, 0, Math.Max(0, snap.TotalVoices - 1));
            OnPropertyChanged(nameof(SelectedColumnPatternLengthLabel));
            OnPropertyChanged(nameof(SelectedColumnPatternLengthIndex));
            SyncFocusedPatternFromSelection();
            UpdateCellSummary();

            if (FocusedInstrumentId <= 0 || snap.FindInstrument(FocusedInstrumentId) is null)
            {
                var firstUsed = Instruments.FirstOrDefault(c => c.TriggerCount > 0) ?? Instruments.FirstOrDefault();
                if (firstUsed is not null) FocusInstrument(firstUsed.Id);
                else ClearFocusedInstrument();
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
            InstStatusBrush = StatusNeutralBrush;
            RasterBudgetText = "—";
            ClearFocusedInstrument();
        }

        VisualsChanged?.Invoke();
    }

    private Task? _ensureSnapshotTask;

    public Task EnsureSnapshotAsync()
    {
        if (HasSnapshot || !_session.HasActiveSong)
            return Task.CompletedTask;
        if (_ensureSnapshotTask is { IsCompleted: false } inFlight)
            return inFlight;
        return _ensureSnapshotTask = EnsureSnapshotCoreAsync();
    }

    private async Task EnsureSnapshotCoreAsync()
    {
        try
        {
            await _preview.WaitForPrewarmAsync();
            while (_preview.IsRendering)
                await Task.Delay(15);
            RefreshFromPreview();
            if (HasSnapshot || !_session.HasActiveSong)
                return;
            if (!_preview.IsSidPreview)
                await _preview.SetSourceAsync(true, triggerRender: false);
            await _preview.RenderAndLoadAsync(0.0, autoPlay: false);
            RefreshFromPreview();
        }
        finally
        {
            _ensureSnapshotTask = null;
        }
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
            var col = snap.ChannelRows[SelectedChannel];
            for (int r = SelectedRow; r >= 0; r--)
                if (col[r].Inst > 0) { instId = col[r].Inst; break; }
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
        _preview.Seek(snap.TimeForRow(clamped));
        UpdateCellSummary();
        VisualsChanged?.Invoke();
    }

    public void OpenInstrumentInSynth(int instId)
    {
        if (instId <= 0) return;
        FocusInstrument(instId);
        EditInstrumentRequested?.Invoke(instId);
    }

    public void FocusInstrument(int instId)
    {
        if (Snapshot is not { } snap || snap.FindInstrument(instId) is not { } ins)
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
        string patLbl = "—";
        if (ord is not null && SelectedRow >= ord.StartRow && SelectedRow < ord.EndRow)
        {
            patLbl = $"P{ord.PatternId:X2}";
            int sharedChannels = snap.FindPatternOccurrences(ord.PatternId)
                .Select(o => o.Channel)
                .Distinct()
                .Count();
            if (sharedChannels > 1)
                patLbl = $"{patLbl} ({Loc.Format("TrackerPatternSharedFmt", sharedChannels)})";
        }
        string noteLbl = Gt2Formatter.FormatNote(row.Note);

        var parts = new List<string>
        {
            $"SID {chip} · V{voiceInChip}",
            Loc.Format("TrackerCellBar", bar),
            Loc.Format("TrackerCellRow", rowLbl),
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
}
