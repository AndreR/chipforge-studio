using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Midi2Sid.Core;
using Midi2Sid.Gui.Controls;
using Midi2Sid.Gui.ViewModels;

namespace Midi2Sid.Gui.Views;

public partial class TrackerView : UserControl
{
    private MainViewModel? _vm;
    private int _lastPlayRow = -1;

    public TrackerView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;

        GridScroll.ScrollChanged += (_, _) =>
        {
            TrackerGrid.ViewportOffsetX = GridScroll.Offset.X;
            TrackerGrid.ViewportOffsetY = GridScroll.Offset.Y;
            TrackerGrid.ViewportHeight = GridScroll.Viewport.Height;
            TrackerGrid.InvalidateVisual();
        };

        OrderScroll.ScrollChanged += (_, _) =>
        {
            OrderMatrix.ViewportOffsetY = OrderScroll.Offset.Y;
            OrderMatrix.InvalidateVisual();
        };

        TrackerGrid.CellClicked += (row, ch, subCol, doubleClickSeek) =>
        {
            if (_vm is null) return;
            _vm.Tracker.SelectCell(row, ch, subCol, seekIfRequested: doubleClickSeek);
            EnsureRowVisible(row, centered: false);
        };

        TrackerGrid.EditModeToggleRequested += () =>
        {
            if (_vm is not null) _vm.Tracker.IsEditMode = !_vm.Tracker.IsEditMode;
        };

        TrackerGrid.NoteInputRequested += gt2Note =>
        {
            if (_vm is null) return;
            _vm.Tracker.EditSetNote(gt2Note);
            EnsureRowVisible(_vm.Tracker.SelectedRow, centered: false);
        };

        TrackerGrid.HexNibbleInputRequested += nibble =>
        {
            if (_vm is null) return;
            _vm.Tracker.EditHexNibble(nibble);
            EnsureRowVisible(_vm.Tracker.SelectedRow, centered: false);
        };

        TrackerGrid.ClearSubColumnRequested += () =>
        {
            if (_vm is null) return;
            _vm.Tracker.EditClearCurrentSubColumn();
            EnsureRowVisible(_vm.Tracker.SelectedRow, centered: false);
        };

        TrackerGrid.UndoRequested += () => _vm?.Tracker.Undo();
        TrackerGrid.RedoRequested += () => _vm?.Tracker.Redo();
        TrackerGrid.ResetCellRequested += () => _vm?.Tracker.ResetSelectedCellOverride();
        TrackerGrid.OctaveStepRequested += delta => _vm?.Tracker.StepEditOctave(delta);

        TrackerGrid.RowSeekRequested += row =>
        {
            _vm?.Tracker.SeekToRow(row);
        };

        TrackerGrid.InstrumentJumpRequested += instId =>
        {
            _vm?.Tracker.OpenInstrumentInSynth(instId);
        };

        TrackerGrid.VoiceMuteToggled += async ch =>
        {
            if (_vm is not null)
                await _vm.Tracker.ToggleVoiceMuteAsync(ch);
        };

        TrackerGrid.VoiceSoloToggled += async ch =>
        {
            if (_vm is not null)
                await _vm.Tracker.SoloVoiceAsync(ch);
        };

        OrderMatrix.OrderCellClicked += (ch, entry) =>
        {
            if (_vm is null) return;
            _vm.Tracker.JumpToOrderEntry(ch, entry, seekPlayback: true, enterSinglePattern: false);
            EnsureRowVisible(entry.StartRow, centered: true);
        };

        OrderMatrix.OrderCellDoubleClicked += (ch, entry) =>
        {
            if (_vm is null) return;
            _vm.Tracker.JumpToOrderEntry(ch, entry, seekPlayback: true, enterSinglePattern: true);
            GridScroll.Offset = new Vector(GridScroll.Offset.X, 0);
        };

        OrderMatrix.PatternHovered += pid =>
        {
            if (_vm is null) return;
            _vm.Tracker.HoveredPatternId = pid;
        };
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.Tracker.VisualsChanged -= RefreshControls;
            _vm.Preview.Tick -= OnPreviewTick;
        }

        _vm = DataContext as MainViewModel;
        if (_vm is not null)
        {
            TrackerGrid.IsVoiceMutedProvider = ch => _vm.Tracker.IsVoiceMuted(ch);
            TrackerGrid.HasCellOverrideProvider = (ch, row) => _vm.Tracker.HasCellOverride(ch, row);
            _vm.Tracker.VisualsChanged += RefreshControls;
            _vm.Preview.Tick += OnPreviewTick;
            RefreshControls();
        }
    }

    private void RefreshControls()
    {
        if (_vm is null) return;
        var trk = _vm.Tracker;
        var snap = trk.Snapshot;

        if (!ReferenceEquals(TrackerGrid.Snapshot, snap))
        {
            TrackerGrid.SetSnapshot(snap);
            OrderMatrix.SetSnapshot(snap);
        }

        bool measureChanged =
            TrackerGrid.IsWideMode != trk.IsWideMode ||
            TrackerGrid.ChipFilter != trk.ChipFilter ||
            TrackerGrid.ViewMode != trk.ViewMode ||
            TrackerGrid.SinglePatternScope != trk.SinglePatternScope ||
            TrackerGrid.SinglePatternStartRow != trk.FocusedPatternStartRow ||
            TrackerGrid.SinglePatternLength != trk.FocusedPatternLength;

        TrackerGrid.ViewMode = trk.ViewMode;
        TrackerGrid.SinglePatternScope = trk.SinglePatternScope;
        TrackerGrid.IsWideMode = trk.IsWideMode;
        TrackerGrid.ChipFilter = trk.ChipFilter;
        TrackerGrid.HexRowNumbers = trk.HexRowNumbers;
        TrackerGrid.IsEditMode = trk.IsEditMode;
        TrackerGrid.EditOctave = trk.EditOctave;
        TrackerGrid.SelectedSubColumn = trk.SelectedSubColumn;
        TrackerGrid.SelectedRow = trk.SelectedRow;
        TrackerGrid.SelectedChannel = trk.SelectedChannel;
        TrackerGrid.HoveredPatternId = trk.HoveredPatternId;
        TrackerGrid.SinglePatternStartRow = trk.FocusedPatternStartRow;
        TrackerGrid.SinglePatternLength = trk.FocusedPatternLength;
        TrackerGrid.ViewportOffsetX = GridScroll.Offset.X;
        TrackerGrid.ViewportOffsetY = GridScroll.Offset.Y;
        TrackerGrid.ViewportHeight = GridScroll.Viewport.Height;

        if (measureChanged)
            TrackerGrid.InvalidateMeasure();

        OrderMatrix.SelectedRow = trk.SelectedRow;
        OrderMatrix.HoveredPatternId = trk.HoveredPatternId;
        OrderMatrix.ViewportOffsetY = OrderScroll.Offset.Y;

        TrackerGrid.InvalidateVisual();
        OrderMatrix.InvalidateVisual();
    }

    private void OnPreviewTick()
    {
        if (_vm is null || !IsVisible) return;
        var trk = _vm.Tracker;
        var snap = trk.Snapshot;
        if (snap is null || snap.TotalRows <= 0) return;

        int playRow = snap.RowForTime(_vm.Preview.PositionSec);
        if (playRow == _lastPlayRow) return;
        _lastPlayRow = playRow;

        TrackerGrid.PlayheadRow = playRow;
        OrderMatrix.PlayheadRow = playRow;

        if (trk.FollowPlayhead && _vm.Preview.IsPlaying)
            EnsureRowVisible(playRow, centered: true);

        TrackerGrid.InvalidateVisual();
        OrderMatrix.InvalidateVisual();
    }

    private void EnsureRowVisible(int row, bool centered)
    {
        double targetY = TrackerGrid.GetYForRow(row);
        double vpH = GridScroll.Viewport.Height;
        if (vpH <= TrackerGridControl.HeaderHeight + 40) return;

        double curY = GridScroll.Offset.Y;
        if (centered)
        {
            double desired = Math.Max(0, targetY - (vpH * 0.45));
            GridScroll.Offset = new Vector(GridScroll.Offset.X, desired);
        }
        else
        {
            double topBound = curY + TrackerGridControl.HeaderHeight + 16;
            double botBound = curY + vpH - 28;
            if (targetY < topBound)
                GridScroll.Offset = new Vector(GridScroll.Offset.X, Math.Max(0, targetY - TrackerGridControl.HeaderHeight - 16));
            else if (targetY > botBound)
                GridScroll.Offset = new Vector(GridScroll.Offset.X, Math.Max(0, targetY - vpH + 40));
        }

        // Also keep OrderMatrix gently scrolled to the active position
        double ordY = OrderMatrix.GetYForRow(row);
        double ordVp = OrderScroll.Viewport.Height;
        if (ordVp > TrackerOrderMatrixControl.HeaderHeight + 30)
        {
            double ordCur = OrderScroll.Offset.Y;
            if (ordY < ordCur + TrackerOrderMatrixControl.HeaderHeight + 12 || ordY > ordCur + ordVp - 24)
            {
                OrderScroll.Offset = new Vector(OrderScroll.Offset.X, Math.Max(0, ordY - ordVp * 0.4));
            }
        }
    }

    private async void OnRenderSnapshotClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            await _vm.Tracker.EnsureSnapshotAsync();
    }

    private async void OnNewStandaloneSongClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        await _vm.Tracker.CreateNewStandaloneSongAsync();
        TrackerGrid.Focus();
    }

    private async void OnBpmDownClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            await _vm.Tracker.AdjustStandaloneBpmAsync(-5.0);
    }

    private async void OnBpmUpClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            await _vm.Tracker.AdjustStandaloneBpmAsync(+5.0);
    }

    private async void OnAddBarsClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            await _vm.Tracker.AddStandaloneBarsAsync(4);
    }

    private void OnInstrumentCardPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm is not null && sender is Border { Tag: int id })
        {
            _vm.Tracker.ApplyInstrumentFromDock(id);
            TrackerGrid.Focus();
        }
    }

    private void OnInstrumentCardDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_vm is not null && sender is Border { Tag: int id })
            _vm.Tracker.OpenInstrumentInSynth(id);
    }

    private void OnOpenInSynthClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is Button { Tag: int id })
            _vm.Tracker.OpenInstrumentInSynth(id);
    }

    private void OnOpenFocusedInSynthClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && _vm.Tracker.FocusedInstrumentId > 0)
            _vm.Tracker.OpenInstrumentInSynth(_vm.Tracker.FocusedInstrumentId);
    }

    private void OnPrevPatternClick(object? sender, RoutedEventArgs e)
        => _vm?.Tracker.StepFocusedPattern(-1);

    private void OnNextPatternClick(object? sender, RoutedEventArgs e)
        => _vm?.Tracker.StepFocusedPattern(+1);

    private void OnLoopPatternClick(object? sender, RoutedEventArgs e)
        => _vm?.Tracker.LoopFocusedPattern();

    private void OnExitSinglePatternClick(object? sender, RoutedEventArgs e)
        => _vm?.Tracker.ExitSinglePatternMode();

    private void OnUndoClick(object? sender, RoutedEventArgs e)
    {
        _vm?.Tracker.Undo();
        TrackerGrid.Focus();
    }

    private void OnRedoClick(object? sender, RoutedEventArgs e)
    {
        _vm?.Tracker.Redo();
        TrackerGrid.Focus();
    }

    private void OnResetCellClick(object? sender, RoutedEventArgs e)
    {
        _vm?.Tracker.ResetSelectedCellOverride();
        TrackerGrid.Focus();
    }

    private void OnResetAllClick(object? sender, RoutedEventArgs e)
    {
        _vm?.Tracker.ResetAllOverrides();
        TrackerGrid.Focus();
    }
}
