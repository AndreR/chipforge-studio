using System;
using System.ComponentModel;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ChipForge.Core;
using ChipForge.Gui.Controls;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Views;

public partial class TrackerView : UserControl
{
    public static readonly IValueConverter ChipFilterAddrRangeConverter =
        new FuncValueConverter<string?, string>(FormatChipFilterAddrRange);

    private static string FormatChipFilterAddrRange(string? chipAddr)
    {
        string hex = (chipAddr ?? "$D400").Trim().TrimStart('$');
        ushort baseAddr = ushort.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort parsed)
            ? parsed
            : (ushort)0xD400;
        return $"${baseAddr + 0x15:X4}–${baseAddr + 0x18:X4}";
    }

    private MainViewModel? _vm;
    private int _lastPlayRow = -1;
    private bool _subtuneOpInFlight;

    public TrackerView()
    {
        InitializeComponent();
        UpdateLocalizedShortcutLabels();
        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += (_, _) =>
        {
            Loc.Instance.PropertyChanged -= OnLocPropertyChanged;
            Loc.Instance.PropertyChanged += OnLocPropertyChanged;
            UpdateLocalizedShortcutLabels();
            RestoreMidiInComboSelection();
        };
        DetachedFromVisualTree += (_, _) => Loc.Instance.PropertyChanged -= OnLocPropertyChanged;
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && IsVisible)
                RestoreMidiInComboSelection();
        };

        GridScroll.ScrollChanged += (_, _) =>
        {
            TrackerGrid.ViewportOffsetX = GridScroll.Offset.X;
            TrackerGrid.ViewportOffsetY = GridScroll.Offset.Y;
            TrackerGrid.ViewportWidth = GridScroll.Viewport.Width;
            TrackerGrid.ViewportHeight = GridScroll.Viewport.Height;
            TrackerGrid.InvalidateVisual();
        };

        GridScroll.SizeChanged += (_, _) =>
        {
            TrackerGrid.ViewportWidth = GridScroll.Viewport.Width;
            TrackerGrid.ViewportHeight = GridScroll.Viewport.Height;
            TrackerGrid.InvalidateMeasure();
            TrackerGrid.InvalidateVisual();
        };

        OrderScroll.ScrollChanged += (_, _) =>
        {
            OrderMatrix.ViewportOffsetY = OrderScroll.Offset.Y;
            OrderMatrix.ViewportHeight = OrderScroll.Viewport.Height;
            OrderMatrix.InvalidateVisual();
        };

        OrderScroll.SizeChanged += (_, _) =>
        {
            OrderMatrix.ViewportHeight = OrderScroll.Viewport.Height;
            OrderMatrix.InvalidateVisual();
        };

        TrackerGrid.CellClicked += (row, ch, subCol, doubleClickSeek, extendSel) =>
        {
            if (_vm is null) return;
            _vm.Tracker.SelectCell(row, ch, subCol, seekIfRequested: doubleClickSeek, extendSelection: extendSel);
            EnsureRowVisible(row, centered: false);
        };

        TrackerGrid.CellContextMenuRequested += (_, _) =>
        {
            FxAssistantBtn.Flyout?.ShowAt(FxAssistantBtn);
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

        TrackerGrid.JamNoteOnRequested += midiPitch => _vm?.Tracker.JamNoteOn(midiPitch);
        TrackerGrid.JamNoteOffRequested += midiPitch => _vm?.Tracker.JamNoteOff(midiPitch);

        TrackerGrid.HexNibbleInputRequested += nibble =>
        {
            if (_vm is null) return;
            _vm.Tracker.EditHexNibble(nibble);
            EnsureRowVisible(_vm.Tracker.SelectedRow, centered: false);
        };

        TrackerGrid.FxCommandInputRequested += cmd =>
        {
            if (_vm is null) return;
            _vm.Tracker.EditFxCommand(cmd);
            EnsureRowVisible(_vm.Tracker.SelectedRow, centered: false);
        };

        TrackerGrid.ExpandPatternRequested += () =>
        {
            if (_vm is null) return;
            _vm.Tracker.ExpandCurrentPattern();
            EnsureRowVisible(_vm.Tracker.SelectedRow, centered: false);
        };

        TrackerGrid.ShrinkPatternRequested += () =>
        {
            if (_vm is null) return;
            _vm.Tracker.ShrinkCurrentPattern();
            EnsureRowVisible(_vm.Tracker.SelectedRow, centered: false);
        };

        TrackerGrid.ClearSubColumnRequested += () =>
        {
            if (_vm is null) return;
            _vm.Tracker.ClearSelectionBlock();
            EnsureRowVisible(_vm.Tracker.SelectedRow, centered: false);
        };

        TrackerGrid.UndoRequested += () => _vm?.Tracker.Undo();
        TrackerGrid.RedoRequested += () => _vm?.Tracker.Redo();
        TrackerGrid.ResetCellRequested += () => _vm?.Tracker.ResetSelectedCellOverride();
        TrackerGrid.OctaveStepRequested += delta => _vm?.Tracker.StepEditOctave(delta);
        TrackerGrid.CopyRequested += () => _vm?.Tracker.CopySelection();
        TrackerGrid.CutRequested += () => _vm?.Tracker.CutSelection();
        TrackerGrid.PasteRequested += () => _vm?.Tracker.PasteAtCursor(mix: false);
        TrackerGrid.MixPasteRequested += () => _vm?.Tracker.PasteAtCursor(mix: true);
        TrackerGrid.FloodRequested += () => _vm?.Tracker.FloodSelection();
        TrackerGrid.SelectAllRequested += () => _vm?.Tracker.SelectAllCycle();
        TrackerGrid.TransposeRequested += semi => _vm?.Tracker.TransposeSelection(semi);
        TrackerGrid.InterpolateFxRequested += () => _vm?.Tracker.InterpolateFxInSelection();
        TrackerGrid.InsertRowRequested += () => _vm?.Tracker.InsertRowOnCurrentVoice();
        TrackerGrid.InsertRowAllVoicesRequested += () => _vm?.Tracker.InsertRowOnCurrentVoice(allVoices: true);
        TrackerGrid.DeleteRowRequested += () => _vm?.Tracker.DeleteRowOnCurrentVoice();
        TrackerGrid.DeleteRowAllVoicesRequested += () => _vm?.Tracker.DeleteRowOnCurrentVoice(allVoices: true);
        TrackerGrid.ClearSelectionRequested += () =>
        {
            if (_vm is not null)
            {
                if (_vm.Tracker.IsShortcutsHelpOpen)
                    _vm.Tracker.IsShortcutsHelpOpen = false;
                if (_vm.Tracker.IsCommandPaletteOpen)
                    _vm.Tracker.CloseCommandPalette();
                if (_vm.Tracker.IsFindReplaceOpen)
                    _vm.Tracker.CloseFindReplace();
            }
            _vm?.Tracker.ClearBlockSelection();
            RefreshControls();
        };
        TrackerGrid.RowAuditionRequested += () => _vm?.Tracker.AuditionCurrentRowChord();
        TrackerGrid.CommandPaletteRequested += OpenCommandPaletteFromUi;
        TrackerGrid.FindReplaceRequested += OpenFindReplaceFromUi;
        TrackerGrid.ShortcutsHelpRequested += () => _vm?.Tracker.ToggleShortcutsHelp();
        TrackerGrid.PlayFromCursorRequested += async () =>
        {
            if (_vm is not null)
                await RunSafeAsync(() => _vm.Tracker.PlayFromCursorAsync(), "PlayFromCursor");
        };
        TrackerGrid.LoopFocusedPatternRequested += () => _vm?.Tracker.LoopFocusedPattern();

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
                await RunSafeAsync(() => _vm.Tracker.ToggleVoiceMuteAsync(ch), "VoiceMute");
        };

        TrackerGrid.VoiceSoloToggled += async ch =>
        {
            if (_vm is not null)
                await RunSafeAsync(() => _vm.Tracker.SoloVoiceAsync(ch), "VoiceSolo");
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

        OrderMatrix.OrderPatternAssignedRequested += (ch, slotIdx, pid) =>
        {
            _vm?.Tracker.AssignOrderSlotPattern(ch, slotIdx, pid);
            OrderMatrix.Focus();
        };
        OrderMatrix.OrderSlotInsertRequested += (ch, slotIdx) =>
        {
            _vm?.Tracker.InsertOrderSlot(ch, slotIdx);
            OrderMatrix.Focus();
        };
        OrderMatrix.OrderSlotDeleteRequested += (ch, slotIdx) =>
        {
            _vm?.Tracker.DeleteOrderSlot(ch, slotIdx);
            OrderMatrix.Focus();
        };
        OrderMatrix.OrderMakeUniqueRequested += (ch, slotIdx) =>
        {
            _vm?.Tracker.MakeOrderSlotUnique(ch, slotIdx);
            OrderMatrix.Focus();
        };
        OrderMatrix.OrderLoopToggleRequested += (ch, slotIdx) =>
        {
            _vm?.Tracker.SetChannelLoopOrderIndex(ch, slotIdx);
            OrderMatrix.Focus();
        };
        OrderMatrix.OrderTransposeDeltaRequested += (ch, slotIdx, delta) =>
        {
            if (_vm?.Tracker.Snapshot is { } s && ch >= 0 && ch < s.ChannelOrders.Count && slotIdx >= 0 && slotIdx < s.ChannelOrders[ch].Count)
            {
                _vm.Tracker.SetOrderSlotTranspose(ch, slotIdx, s.ChannelOrders[ch][slotIdx].Transpose + delta);
                OrderMatrix.Focus();
            }
        };
        OrderMatrix.OrderRepeatDeltaRequested += (ch, slotIdx, delta) =>
        {
            if (_vm?.Tracker.Snapshot is { } s && ch >= 0 && ch < s.ChannelOrders.Count && slotIdx >= 0 && slotIdx < s.ChannelOrders[ch].Count)
            {
                _vm.Tracker.SetOrderSlotRepeat(ch, slotIdx, s.ChannelOrders[ch][slotIdx].RepeatCount + delta);
                OrderMatrix.Focus();
            }
        };
        OrderMatrix.OrderContextActionRequested += (ch, slotIdx, action) =>
        {
            _vm?.Tracker.ExecuteOrderContextAction(ch, slotIdx, action);
            OrderMatrix.Focus();
        };
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.Tracker.VisualsChanged -= RefreshControls;
            _vm.Tracker.OrderSlotFocused -= OnTrackerOrderSlotFocused;
            _vm.Preview.Tick -= OnPreviewTick;
            _vm.MidiInput.DevicesRefreshed -= OnMidiDevicesRefreshed;
        }

        _vm = DataContext as MainViewModel;
        if (_vm is not null)
        {
            TrackerGrid.IsVoiceMutedProvider = ch => _vm.Tracker.IsVoiceMuted(ch);
            TrackerGrid.HasCellOverrideProvider = (ch, row) => _vm.Tracker.HasCellOverride(ch, row);
            TrackerGrid.BookmarkLabelProvider = row => _vm.Tracker.GetBookmarkLabelAtRow(row);
            TrackerGrid.BarChordProvider = bar => _vm.Tracker.GetChordAtBar(bar);
            _vm.Tracker.VisualsChanged += RefreshControls;
            _vm.Tracker.OrderSlotFocused += OnTrackerOrderSlotFocused;
            _vm.Preview.Tick += OnPreviewTick;
            _vm.MidiInput.DevicesRefreshed += OnMidiDevicesRefreshed;
            RefreshControls();
            RestoreMidiInComboSelection();
        }
    }

    private void OnLocPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or "Item[]")) return;
        UpdateLocalizedShortcutLabels();
        RefreshControls();
        RestoreMidiInComboSelection();
    }

    private void OnMidiDevicesRefreshed() => RestoreMidiInComboSelection();

    private void RestoreMidiInComboSelection()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_vm is null) return;
            int targetIdx = _vm.Tracker.MidiInDeviceIndex;
            if (targetIdx >= 0 && targetIdx < _vm.Tracker.MidiInDevices.Count)
            {
                if (TrackerMidiInCombo.SelectedIndex != targetIdx)
                    TrackerMidiInCombo.SelectedIndex = targetIdx;
                else if (TrackerMidiInCombo.SelectedItem is null)
                {
                    TrackerMidiInCombo.SelectedIndex = -1;
                    TrackerMidiInCombo.SelectedIndex = targetIdx;
                }
            }
        }, DispatcherPriority.Loaded);
    }

    private void UpdateLocalizedShortcutLabels()
    {
        string loopPat = Loc.Instance["TrackerScLoopPattern"];
        string loopOrd = Loc.Instance["TrackerOrdMenuSetLoop"];
        ShortcutsLoopDescText.Text = $"{loopPat} · {loopOrd}";
    }

    private void OnTrackerOrderSlotFocused(int ch, int slotIdx)
        => OrderMatrix.SetFocusedSlot(ch, slotIdx);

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
        TrackerGrid.ScalePitchMask = trk.CurrentScalePitchMask;
        TrackerGrid.SelectedSubColumn = trk.SelectedSubColumn;
        TrackerGrid.SelectedRow = trk.SelectedRow;
        TrackerGrid.SelectedChannel = trk.SelectedChannel;
        TrackerGrid.SelectionAnchorRow = trk.SelectionAnchorRow;
        TrackerGrid.SelectionAnchorChannel = trk.SelectionAnchorChannel;
        TrackerGrid.SelectionColumnMask = trk.SelectionColumnMask;
        TrackerGrid.HoveredPatternId = trk.HoveredPatternId;
        TrackerGrid.SinglePatternStartRow = trk.FocusedPatternStartRow;
        TrackerGrid.SinglePatternLength = trk.FocusedPatternLength;
        TrackerGrid.ViewportOffsetX = GridScroll.Offset.X;
        TrackerGrid.ViewportOffsetY = GridScroll.Offset.Y;
        TrackerGrid.ViewportWidth = GridScroll.Viewport.Width;
        TrackerGrid.ViewportHeight = GridScroll.Viewport.Height;

        if (measureChanged)
            TrackerGrid.InvalidateMeasure();

        OrderMatrix.SelectedRow = trk.SelectedRow;
        OrderMatrix.HoveredPatternId = trk.HoveredPatternId;
        OrderMatrix.ViewportOffsetY = OrderScroll.Offset.Y;
        OrderMatrix.ViewportHeight = OrderScroll.Viewport.Height;
        if (!OrderMatrix.IsKeyboardFocusWithin && snap is not null)
        {
            var (fCh, fSlot) = trk.ResolveFocusedOrderSlot();
            OrderMatrix.FocusedOrderChannel = fCh;
            OrderMatrix.FocusedOrderSlotIndex = fSlot;
        }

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
        trk.OnPlaybackRowChanged(playRow);

        bool rowChanged = playRow != _lastPlayRow;
        if (rowChanged)
        {
            _lastPlayRow = playRow;
            TrackerGrid.PlayheadRow = playRow;
            OrderMatrix.PlayheadRow = playRow;

            if (trk.FollowPlayhead && _vm.Preview.IsPlaying)
                EnsureRowVisible(playRow, centered: true);

            TrackerGrid.InvalidateVisual();
            OrderMatrix.InvalidateVisual();
        }

        // Refresh live $D400-$D418 registers while actively playing (sub-row ticks mutate registers
        // within the same row) or when the playhead row changes.
        if (_vm.Preview.IsPlaying || rowChanged)
            trk.UpdateLiveRegisters(_vm.Preview.IsPlaying ? playRow : trk.SelectedRow);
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

    private async Task RunSafeAsync(Func<Task> action, string context)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            _vm?.Log.Append($"ERROR ({context}): {ex.Message}");
        }
    }

    private async void OnRenderSnapshotClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            await RunSafeAsync(() => _vm.Tracker.EnsureSnapshotAsync(), "RenderSnapshot");
    }

    private async void OnNewStandaloneSongClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        await RunSafeAsync(async () =>
        {
            if (!await _vm.Actions.ConfirmReplaceActiveAsync()) return;
            await _vm.Tracker.CreateNewStandaloneSongAsync();
            _vm.Session.ClearDirty();
            TrackerGrid.Focus();
        }, "NewStandaloneSong");
    }

    private async Task RunSubtuneOpAsync(Func<Task> action, string context)
    {
        if (_vm is null || _subtuneOpInFlight)
            return;
        _subtuneOpInFlight = true;
        try
        {
            await RunSafeAsync(async () =>
            {
                await action();
                TrackerGrid.Focus();
            }, context);
        }
        finally
        {
            _subtuneOpInFlight = false;
        }
    }

    private async void OnAddSubtuneClick(object? sender, RoutedEventArgs e)
    {
        await RunSubtuneOpAsync(() => _vm!.Tracker.AddNewSubtuneAsync(), "AddSubtune");
    }

    private void BeginRenameSubtuneFromUi()
    {
        if (_vm is null || !_vm.Tracker.CanRenameSubtune) return;
        _vm.Tracker.BeginRenameSubtune();
        Dispatcher.UIThread.Post(() =>
        {
            SubtuneRenameBox.Focus();
            SubtuneRenameBox.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void OnRenameSubtuneClick(object? sender, RoutedEventArgs e)
        => BeginRenameSubtuneFromUi();

    private void OnConfirmRenameSubtuneClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (_vm.Tracker.IsRenamingSubtune)
            _vm.Tracker.CommitRenameSubtune(SubtuneRenameBox.Text);
        TrackerGrid.Focus();
    }

    private void OnSubtuneRenameBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _vm.Tracker.CommitRenameSubtune(SubtuneRenameBox.Text);
            TrackerGrid.Focus();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _vm.Tracker.CancelRenameSubtune();
            TrackerGrid.Focus();
        }
    }

    private void OnSubtuneRenameBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || !_vm.Tracker.IsRenamingSubtune) return;
        _vm.Tracker.CommitRenameSubtune(SubtuneRenameBox.Text);
    }

    private async void OnCloneSubtuneClick(object? sender, RoutedEventArgs e)
    {
        await RunSubtuneOpAsync(() => _vm!.Tracker.CloneCurrentSubtuneAsync(), "CloneSubtune");
    }

    private async void OnDeleteSubtuneClick(object? sender, RoutedEventArgs e)
    {
        await RunSubtuneOpAsync(() => _vm!.Tracker.DeleteCurrentSubtuneAsync(), "DeleteSubtune");
    }

    private async void OnMoveSubtuneUpClick(object? sender, RoutedEventArgs e)
    {
        await RunSubtuneOpAsync(() => _vm!.Tracker.MoveCurrentSubtuneAsync(-1), "MoveSubtuneUp");
    }

    private async void OnMoveSubtuneDownClick(object? sender, RoutedEventArgs e)
    {
        await RunSubtuneOpAsync(() => _vm!.Tracker.MoveCurrentSubtuneAsync(+1), "MoveSubtuneDown");
    }

    private async void OnSongTemplateClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not MenuItem { Tag: string tpl }) return;
        await RunSafeAsync(async () =>
        {
            if (!await _vm.Actions.ConfirmReplaceActiveAsync()) return;
            await _vm.Tracker.ApplySongTemplateAsync(tpl);
            TrackerGrid.Focus();
        }, "ApplyTemplate");
    }

    private async void OnRestoreAutoSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        await RunSafeAsync(async () =>
        {
            if (!_vm.Session.HasAutoSaveRecovery)
            {
                _vm.Log.Append(Loc.Instance["TrackerNoAutoSave"]);
                TrackerGrid.Focus();
                return;
            }
            if (!await _vm.Actions.ConfirmReplaceActiveAsync()) return;
            if (_vm.Session.TryRestoreAutoSave())
            {
                _vm.Session.MarkDirty();
                if (!_vm.Preview.IsSidPreview && _vm.Session.HasActiveSong)
                    await _vm.Preview.SetSourceAsync(true, triggerRender: false);
                await _vm.Preview.RenderAndLoadAsync(0, false);
                _vm.Tracker.RefreshFromPreview();
                _vm.Log.Append(Loc.Instance["TrackerAutoSaveRestored"]);
                _vm.ShowToast(Loc.Instance["TrackerAutoSaveRestored"]);
            }
            else
            {
                _vm.Log.Append(Loc.Instance["TrackerNoAutoSave"]);
            }
            TrackerGrid.Focus();
        }, "RestoreAutoSave");
    }

    private async void OnBpmDownClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            await RunSafeAsync(() => _vm.Tracker.AdjustStandaloneBpmAsync(-5.0), "BpmDown");
    }

    private async void OnBpmUpClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            await RunSafeAsync(() => _vm.Tracker.AdjustStandaloneBpmAsync(+5.0), "BpmUp");
    }

    private async void OnAddBarsClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            await RunSafeAsync(() => _vm.Tracker.AddStandaloneBarsAsync(4), "AddBars");
    }

    private async void OnCycleMeterClick(object? sender, RoutedEventArgs e)
    {
        if (_vm?.Session.StandaloneSong is not { } s) return;
        var (n, d) = (s.TsNum, s.TsDen) switch
        {
            (4, 4) => (3, 4),
            (3, 4) => (6, 8),
            _ => (4, 4),
        };
        await RunSafeAsync(() => _vm.Tracker.SetStandaloneMeterAsync(n, d), "CycleMeter");
    }

    private async void OnImportSngClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(ImportSngInteractiveAsync, "ImportSng");

    private async Task ImportSngInteractiveAsync()
    {
        if (_vm is null) return;
        await _vm.Actions.OpenSngAsync();
        TrackerGrid.Focus();
    }

    private async void OnPlayFromCursorClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            await RunSafeAsync(() => _vm.Tracker.PlayFromCursorAsync(), "PlayFromCursor");
    }

    private void OnFxPresetClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not MenuItem { Tag: string hex }) return;
        if (Gt2Formatter.TryParseFxHex(hex, out byte cmd, out byte data))
        {
            _vm.Tracker.ApplyFxPreset(cmd, data);
            TrackerGrid.Focus();
        }
    }

    private void OnExpandPatternClick(object? sender, RoutedEventArgs e)
    {
        _vm?.Tracker.ExpandCurrentPattern();
        TrackerGrid.Focus();
    }

    private void OnShrinkPatternClick(object? sender, RoutedEventArgs e)
    {
        _vm?.Tracker.ShrinkCurrentPattern();
        TrackerGrid.Focus();
    }

    private void OnInterpolateFxClick(object? sender, RoutedEventArgs e)
    {
        _vm?.Tracker.InterpolateFxInSelection();
        TrackerGrid.Focus();
    }

    private void OnCompHelperClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is MenuItem { Tag: string m } && int.TryParse(m, out int mode))
        {
            _vm.Tracker.ApplyCompositionHelper(mode);
            TrackerGrid.Focus();
        }
    }

    private (int Ch, int SlotIdx) ResolveActiveOrderTarget()
    {
        if (_vm is null) return (0, 0);
        return OrderMatrix.IsKeyboardFocusWithin
            ? (OrderMatrix.FocusedOrderChannel, OrderMatrix.FocusedOrderSlotIndex)
            : _vm.Tracker.ResolveFocusedOrderSlot();
    }

    private void OnNewOrderPatternClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var (ch, slotIdx) = ResolveActiveOrderTarget();
        _vm.Tracker.ExecuteOrderContextAction(ch, slotIdx, OrderContextAction.NewEmpty);
        OrderMatrix.Focus();
    }

    private void OnMakeOrderSlotUniqueClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var (ch, slotIdx) = ResolveActiveOrderTarget();
        _vm.Tracker.MakeOrderSlotUnique(ch, slotIdx);
        OrderMatrix.Focus();
    }

    private void OnInsertOrderSlotClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var (ch, slotIdx) = ResolveActiveOrderTarget();
        _vm.Tracker.InsertOrderSlot(ch, slotIdx);
        OrderMatrix.Focus();
    }

    private void OnDeleteOrderSlotClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var (ch, slotIdx) = ResolveActiveOrderTarget();
        _vm.Tracker.DeleteOrderSlot(ch, slotIdx);
        OrderMatrix.Focus();
    }

    private void OnMoveOrderSlotUpClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var (ch, slotIdx) = ResolveActiveOrderTarget();
        _vm.Tracker.MoveOrderSlot(ch, slotIdx, -1);
        OrderMatrix.Focus();
    }

    private void OnMoveOrderSlotDownClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var (ch, slotIdx) = ResolveActiveOrderTarget();
        _vm.Tracker.MoveOrderSlot(ch, slotIdx, +1);
        OrderMatrix.Focus();
    }

    private void OnSetOrderLoopPointClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var (ch, slotIdx) = ResolveActiveOrderTarget();
        _vm.Tracker.SetChannelLoopOrderIndex(ch, slotIdx);
        OrderMatrix.Focus();
    }

    private async void OnOptimizePatternsClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            await RunSafeAsync(() => _vm.Tracker.OptimizeAndDeduplicatePatternsAsync(), "OptimizePatterns");
    }

    private void OnAuditionInstClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is Button { Tag: int id })
            _vm.Tracker.AuditionInstrumentById(id);
        e.Handled = true;
    }

    private void OnGrooveHelperClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is MenuItem { Tag: string m } && int.TryParse(m, out int mode))
        {
            _vm.Tracker.ApplyGrooveHelper(mode);
            TrackerGrid.Focus();
        }
    }

    private void OnPackArpClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (!_vm.Tracker.PackSelectionToSingleVoiceArpeggio())
            _vm.Log.Append(Loc.Instance["TrackerPackArpHint"]);
        TrackerGrid.Focus();
    }

    private async void OnExportBankClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        await RunSafeAsync(async () =>
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Loc.Instance["TrackerExportBankTitle"],
                DefaultExtension = "chipforge-bank.json",
                SuggestedFileName = "sid_favorites.chipforge-bank.json",
                FileTypeChoices = [new FilePickerFileType(Loc.Instance["TrackerPatchBankFileType"]) { Patterns = ["*.chipforge-bank.json", "*.json"] }],
            });
            var path = file?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
            {
                _vm.Tracker.ExportInstrumentBank(path);
                _vm.Log.Append(Loc.Format("TrackerExportBankOk", path));
            }
        }, "ExportBank");
    }

    private async void OnImportBankClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        await RunSafeAsync(async () =>
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Loc.Instance["TrackerImportBankTitle"],
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(Loc.Instance["TrackerPatchBankFileType"]) { Patterns = ["*.chipforge-bank.json", "*.json"] }],
            });
            var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
            if (!string.IsNullOrWhiteSpace(path))
            {
                int count = _vm.Tracker.ImportInstrumentBank(path);
                _vm.Log.Append(Loc.Format("TrackerImportBankOk", count));
            }
        }, "ImportBank");
    }

    private async void OnStreamU64Click(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(StreamU64InteractiveAsync, "StreamU64");

    private async Task StreamU64InteractiveAsync()
    {
        if (_vm is null) return;
        string msg = await _vm.Tracker.StreamCurrentToUltimate64Async();
        _vm.Log.Append($"[U64] {msg}");
    }

    private async void OnExportMidiClick(object? sender, RoutedEventArgs e)
        => await RunSafeAsync(ExportMidiInteractiveAsync, "ExportMidi");

    private async Task ExportMidiInteractiveAsync()
    {
        if (_vm is null || !_vm.Tracker.HasSnapshot) return;
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Loc.Instance["TrackerExportMidiTitle"],
            DefaultExtension = "mid",
            SuggestedFileName = "sid_song.mid",
            FileTypeChoices = [new FilePickerFileType(Loc.Instance["TrackerMidiFileType"]) { Patterns = ["*.mid"] }],
        });
        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            _vm.Tracker.ExportCurrentToMidi(path);
            _vm.Log.Append(Loc.Format("TrackerExportMidiOk", path));
        }
    }

    private void OnAddBookmarkClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is MenuItem { Tag: string lbl })
        {
            _vm.Tracker.AddOrUpdateBookmarkAtCursor(lbl);
            TrackerGrid.Focus();
        }
    }

    private void OnRemoveBookmarkAtCursorClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.Tracker.RemoveBookmarkAtRow(_vm.Tracker.SelectedRow);
            TrackerGrid.Focus();
        }
    }

    private void OnSetChordClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is MenuItem { Tag: string sym })
        {
            _vm.Tracker.SetChordAtCurrentBar(sym);
            TrackerGrid.Focus();
        }
    }

    private void OnApplyChordTriadClick(object? sender, RoutedEventArgs e)
    {
        _vm?.Tracker.ApplyChordTrackTriadAtCursor();
        TrackerGrid.Focus();
    }

    private void OnRemoveChordClick(object? sender, RoutedEventArgs e)
    {
        _vm?.Tracker.SetChordAtCurrentBar("");
        TrackerGrid.Focus();
    }

    private void OnJumpBookmarkClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is Button { Tag: int row })
        {
            _vm.Tracker.JumpToBookmark(row);
            EnsureRowVisible(row, centered: true);
            TrackerGrid.Focus();
        }
    }

    private void OnInstrumentCardPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm is not null && sender is Border { Tag: int id })
        {
            bool forceAssign = e.KeyModifiers.HasFlag(KeyModifiers.Control);
            _vm.Tracker.ApplyInstrumentFromDock(id, forceAssign: forceAssign);
            TrackerGrid.Focus();
        }
    }

    private void OnApplyFocusedInstToSelectionClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.Tracker.ApplyInstrumentFromDock(_vm.Tracker.FocusedInstrumentId, forceAssign: true);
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

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || _vm is null) return;

        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

        if (ctrl && !alt && e.Key == Key.K)
        {
            OpenCommandPaletteFromUi();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F1 && !ctrl && !alt && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            _vm.Tracker.ToggleShortcutsHelp();
            e.Handled = true;
            return;
        }
        if (e.Key is Key.F6 or Key.F7 && !ctrl && !alt)
        {
            e.Handled = true;
            _ = RunSafeAsync(() => _vm.Tracker.PlayFromCursorAsync(), "PlayFromCursor");
            return;
        }
        if (e.Key == Key.F8 && !ctrl && !alt)
        {
            e.Handled = true;
            _vm.Preview.Stop();
            return;
        }
        if (ctrl && !alt && e.Key == Key.H)
        {
            OpenFindReplaceFromUi();
            e.Handled = true;
            return;
        }
        if (alt && !ctrl && e.Key == Key.Space)
        {
            _vm.Tracker.AuditionCurrentRowChord();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (_vm.Tracker.IsShortcutsHelpOpen)
            {
                _vm.Tracker.IsShortcutsHelpOpen = false;
                TrackerGrid.Focus();
                e.Handled = true;
            }
            else if (_vm.Tracker.IsCommandPaletteOpen)
            {
                _vm.Tracker.CloseCommandPalette();
                TrackerGrid.Focus();
                e.Handled = true;
            }
            else if (_vm.Tracker.IsFindReplaceOpen)
            {
                _vm.Tracker.CloseFindReplace();
                TrackerGrid.Focus();
                e.Handled = true;
            }
        }
    }

    private void OnAuditionRowClick(object? sender, RoutedEventArgs e)
    {
        _vm?.Tracker.AuditionCurrentRowChord();
        TrackerGrid.Focus();
    }

    // ───────────────────────────── Command Palette (Ctrl+K) ─────────────────────────────

    private void OpenCommandPaletteFromUi()
    {
        if (_vm is null) return;
        _vm.Tracker.OpenCommandPalette();
        Dispatcher.UIThread.Post(() =>
        {
            CommandSearchBox.Focus();
            CommandSearchBox.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void OnCloseCommandPaletteClick(object? sender, RoutedEventArgs e)
    {
        _vm?.Tracker.CloseCommandPalette();
        TrackerGrid.Focus();
    }

    private async void OnCommandSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null) return;
        if (e.Key == Key.Escape)
        {
            _vm.Tracker.CloseCommandPalette();
            TrackerGrid.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (_vm.Tracker.FilteredCommands.Count > 0)
            {
                string id = _vm.Tracker.FilteredCommands[0].Id;
                await RunSafeAsync(() => ExecutePaletteCommandAsync(id), "CommandPalette");
            }
        }
    }

    private async void OnCommandPaletteItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            await RunSafeAsync(() => ExecutePaletteCommandAsync(id), "CommandPalette");
    }

    private async Task ExecutePaletteCommandAsync(string id)
    {
        if (_vm is null) return;
        _vm.Tracker.CloseCommandPalette();

        switch (id)
        {
            case "new_song":
                if (!await _vm.Actions.ConfirmReplaceActiveAsync()) return;
                await _vm.Tracker.CreateNewStandaloneSongAsync();
                _vm.Session.ClearDirty();
                TrackerGrid.Focus();
                return;
            case "import_sng":
                await ImportSngInteractiveAsync();
                return;
            case "export_mid":
                await ExportMidiInteractiveAsync();
                TrackerGrid.Focus();
                return;
            case "stream_u64":
                await StreamU64InteractiveAsync();
                TrackerGrid.Focus();
                return;
            case "pack_arp":
                if (!_vm.Tracker.PackSelectionToSingleVoiceArpeggio())
                    _vm.Log.Append(Loc.Instance["TrackerPackArpHint"]);
                TrackerGrid.Focus();
                return;
            case "find_replace":
                OpenFindReplaceFromUi();
                return;
            case "next_conflict":
                if (_vm.Tracker.JumpToNextFilterConflict())
                    EnsureRowVisible(_vm.Tracker.SelectedRow, centered: true);
                else
                    _vm.Log.Append(Loc.Instance["TrackerNoFilterConflicts"]);
                TrackerGrid.Focus();
                return;
            case "capture_notes":
                OnCaptureNotesClick(this, new RoutedEventArgs());
                return;
            case "add_subtune":
                await RunSubtuneOpAsync(() => _vm.Tracker.AddNewSubtuneAsync(), "AddSubtune");
                TrackerGrid.Focus();
                return;
            case "rename_subtune":
                BeginRenameSubtuneFromUi();
                return;
            case "clone_subtune":
                await RunSubtuneOpAsync(() => _vm.Tracker.CloneCurrentSubtuneAsync(), "CloneSubtune");
                TrackerGrid.Focus();
                return;
            case "delete_subtune":
                await RunSubtuneOpAsync(() => _vm.Tracker.DeleteCurrentSubtuneAsync(), "DeleteSubtune");
                TrackerGrid.Focus();
                return;
            case "move_subtune_up":
                await RunSubtuneOpAsync(() => _vm.Tracker.MoveCurrentSubtuneAsync(-1), "MoveSubtuneUp");
                TrackerGrid.Focus();
                return;
            case "move_subtune_down":
                await RunSubtuneOpAsync(() => _vm.Tracker.MoveCurrentSubtuneAsync(+1), "MoveSubtuneDown");
                TrackerGrid.Focus();
                return;
            case "optimize_patterns":
                await _vm.Tracker.OptimizeAndDeduplicatePatternsAsync();
                TrackerGrid.Focus();
                return;
            default:
                _vm.Tracker.ExecuteBuiltInCommand(id);
                TrackerGrid.Focus();
                return;
        }
    }

    // ───────────────────────────── Find & Replace (Ctrl+H) ─────────────────────────────

    private void OpenFindReplaceFromUi()
    {
        if (_vm is null) return;
        _vm.Tracker.OpenFindReplace();
        Dispatcher.UIThread.Post(() =>
        {
            FindInstBox.Focus();
            FindInstBox.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void OnCloseFindReplaceClick(object? sender, RoutedEventArgs e)
    {
        _vm?.Tracker.CloseFindReplace();
        TrackerGrid.Focus();
    }

    private void OnFindReplaceKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _vm?.Tracker.CloseFindReplace();
            TrackerGrid.Focus();
            e.Handled = true;
        }
    }

    private void OnReplaceInstClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        int n = _vm.Tracker.ReplaceInstrumentInSong();
        _vm.Log.Append(n > 0
            ? Loc.Format("TrackerReplaceInstOk", _vm.Tracker.FindInstHex, _vm.Tracker.ReplaceInstHex, n)
            : Loc.Instance["TrackerReplaceInstNone"]);
    }

    private void OnStripFxClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        int n = _vm.Tracker.StripAllFxInSelectionOrVoice();
        _vm.Log.Append(n > 0 ? Loc.Format("TrackerStripFxOk", n) : Loc.Instance["TrackerStripFxNone"]);
    }

    private void OnJumpNextConflictClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (_vm.Tracker.JumpToNextFilterConflict())
        {
            EnsureRowVisible(_vm.Tracker.SelectedRow, centered: true);
            TrackerGrid.Focus();
        }
        else
        {
            _vm.Log.Append(Loc.Instance["TrackerNoFilterConflicts"]);
        }
    }

    // ───────────────────────────── 16-Step C64 Drum Sequencer ─────────────────────────────

    private void OnDrumPresetClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is Button { Tag: string preset })
            _vm.Tracker.ApplyDrumPreset(preset);
    }

    private void OnToggleShortcutsHelpClick(object? sender, RoutedEventArgs e)
    {
        _vm?.Tracker.ToggleShortcutsHelp();
        TrackerGrid.Focus();
    }

    private void OnCloseShortcutsHelpClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            _vm.Tracker.IsShortcutsHelpOpen = false;
        TrackerGrid.Focus();
    }

    private void OnOverlayBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm is null) return;
        _vm.Tracker.CloseAllOverlays();
        e.Handled = true;
        TrackerGrid.Focus();
    }

    private void OnInsertGateOffClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.Tracker.EditSetNote(Gt2Constants.NoteKeyOff);
        EnsureRowVisible(_vm.Tracker.SelectedRow, centered: false);
        TrackerGrid.Focus();
    }

    private void OnCaptureNotesClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        int n = _vm.Tracker.CaptureRecentNotesToCursor();
        if (n > 0)
            _vm.Log.Append(Loc.Format("TrackerCaptureOk", n));
        else
            _vm.Log.Append(Loc.Instance["TrackerCaptureNone"]);
        TrackerGrid.Focus();
    }

    private void OnCreateSidDrumKitClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        int created = _vm.Tracker.CreateStandardSidDrumKit();
        if (created > 0)
            _vm.ShowToast(Loc.Format("TrackerDrumKitCreatedToast", created));
        TrackerGrid.Focus();
    }

    private void OnWriteDrumPatternClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.Tracker.WriteDrumPatternToCurrentBar();
        TrackerGrid.Focus();
    }

    private void OnCloseRegisterInspectorClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            _vm.Tracker.ShowRegisterInspector = false;
        TrackerGrid.Focus();
    }

    private void OnRefreshMidiInClick(object? sender, RoutedEventArgs e)
    {
        _vm?.Tracker.RefreshMidiInputDevices();
        TrackerGrid.Focus();
    }
}
