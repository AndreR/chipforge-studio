using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ChipForge.Core;
using ChipForge.Gui.Controls;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Views;

public partial class TimelineView : UserControl
{
    private MainViewModel? _vm;
    private bool _syncingScroll;
    private bool _didInitialRollScroll;
    private bool _openingEmptyFile;
    private (bool ShowRoll, bool MaxRoll)? _lastLayoutMode;

    public TimelineView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;

        PlaylistScroll.AddHandler(PointerWheelChangedEvent, OnTimelineWheelChanged, RoutingStrategies.Tunnel);
        PianoRollScroll.AddHandler(PointerWheelChangedEvent, OnPianoRollWheelChanged, RoutingStrategies.Tunnel);
        AutomationScroll.AddHandler(PointerWheelChangedEvent, OnTimelineWheelChanged, RoutingStrategies.Tunnel);

        PlaylistControl.SelectionChanged += sel => _vm?.Timeline.Select(sel);
        PlaylistControl.CellMutePainted += (lane, strophe, bar, muted) => _vm?.Timeline.SetBarMuted(lane, strophe, bar, muted);
        PlaylistControl.CellDoubleClicked += sel =>
        {
            if (_vm is null) return;
            if (_vm.Timeline.TryOpenGt2PatternInTracker(sel))
                return;
            _vm.Timeline.ShowPianoRoll = true;
            _vm.Timeline.VoiceFilterIndex = 1; // Focus selected lane with Ghost Notes!
            _vm.Timeline.Select(sel);
        };
        PlaylistControl.SeekRequested += sec => _vm?.Preview.Seek(sec);
        PlaylistControl.LoopRangeRequested += (s0, s1) => _vm?.Preview.SetLoop(s0, s1);
        PlaylistControl.LoopClearRequested += () => _vm?.Preview.ClearLoop();

        PianoRoll.SeekRequested += sec => _vm?.Preview.Seek(sec);
        PianoRoll.LoopRangeRequested += (s0, s1) => _vm?.Preview.SetLoop(s0, s1);
        PianoRoll.LoopClearRequested += () => _vm?.Preview.ClearLoop();
        PianoRoll.VoiceFocusClicked += v =>
        {
            if (_vm is not null)
                _vm.Timeline.VoiceFilterIndex = v < 0 ? 0 : v + 2;
        };
        PianoRoll.NoteDrawRequested += (v, sec, pitch) => _vm?.Timeline.DrawNoteInPianoRoll(v, sec, pitch);
        PianoRoll.NoteDeleteRequested += (v, sec, pitch) => _vm?.Timeline.DeleteNoteInPianoRoll(v, sec, pitch);
        PianoRoll.NoteResizeRequested += (v, s0, s1) => _vm?.Timeline.ResizeNoteInPianoRoll(v, s0, s1);
        PianoRoll.NoteMovePitchRequested += (v, s0, p0, p1) => _vm?.Timeline.MoveNotePitchInPianoRoll(v, s0, p0, p1);
        AutomationLane.AutomationDrawn += (sec, val) => _vm?.Timeline.ApplyAutomationPoint(sec, val);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.Timeline.DataChanged -= RefreshControls;
            _vm.Preview.Tick -= OnPreviewTick;
        }
        _vm = DataContext as MainViewModel;
        if (_vm is not null)
        {
            _vm.Timeline.DataChanged += RefreshControls;
            _vm.Preview.Tick += OnPreviewTick;
            RefreshControls();
        }
    }

    private void RefreshControls()
    {
        if (_vm is null) return;
        var tl = _vm.Timeline;
        var meta = tl.Meta;
        var notes = PreviewAudioService.LastPreviewTimeline;

        PlaylistControl.BarWidth = tl.BarWidth;
        PlaylistControl.SetData(
            tl.Lanes,
            meta.StropheCount,
            meta.BarsPerStrophe,
            meta.BarDurationSec,
            meta.TotalSec,
            notes,
            tl.GetCellState);
        PlaylistControl.SetSelection(tl.Selection);

        PianoRoll.BarWidth = tl.BarWidth;
        PianoRoll.NoteHeight = tl.NoteHeight;
        PianoRoll.FocusedVoice = tl.EffectiveFocusedVoice;
        PianoRoll.ShowGhostNotes = tl.ShowGhostNotes;
        PianoRoll.IsEditMode = tl.IsPianoRollEditMode;
        PianoRoll.SetData(
            notes,
            meta.StropheCount,
            meta.BarsPerStrophe,
            meta.BarDurationSec,
            meta.TotalSec);

        AutomationLane.BarWidth = tl.BarWidth;
        AutomationLane.Mode = tl.AutomationMode;
        AutomationLane.SetData(
            PreviewAudioService.LastTrackerSnapshot,
            tl.EffectiveFocusedVoice,
            meta.StropheCount,
            meta.BarsPerStrophe,
            meta.BarDurationSec,
            meta.TotalSec);
        if (Math.Abs(AutomationScroll.Offset.X - PianoRollScroll.Offset.X) > 0.5)
        {
            _syncingScroll = true;
            try
            {
                AutomationScroll.Offset = new Vector(PianoRollScroll.Offset.X, 0);
            }
            finally { _syncingScroll = false; }
        }
        AutomationLane.ScrollX = AutomationScroll.Offset.X;

        UpdateSplitRowHeights();

        if (!_didInitialRollScroll && tl.ShowPianoRoll)
        {
            _didInitialRollScroll = true;
            // Center Piano Roll on the midpoint of the piece's actual pitch range
            int midPitch = (PianoRoll.MinPitch + PianoRoll.MaxPitch) / 2;
            double midY = (PianoRoll.MaxPitch - midPitch) * PianoRoll.NoteHeight;
            PianoRollScroll.Offset = new Vector(PianoRollScroll.Offset.X, Math.Max(0, midY - 120));
        }
    }

    private void UpdateSplitRowHeights()
    {
        if (_vm is null || SplitGrid.RowDefinitions.Count < 3) return;
        var tl = _vm.Timeline;
        var mode = (tl.ShowPianoRoll, tl.PianoRollMaximized);
        if (_lastLayoutMode == mode)
            return; // Preserve user's manually dragged GridSplitter position!
        _lastLayoutMode = mode;

        if (tl.PianoRollMaximized)
        {
            SplitGrid.RowDefinitions[0].Height = new GridLength(0, GridUnitType.Pixel);
            SplitGrid.RowDefinitions[1].Height = new GridLength(0, GridUnitType.Pixel);
            SplitGrid.RowDefinitions[2].Height = new GridLength(1, GridUnitType.Star);
        }
        else if (!tl.ShowPianoRoll)
        {
            SplitGrid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
            SplitGrid.RowDefinitions[1].Height = new GridLength(0, GridUnitType.Pixel);
            SplitGrid.RowDefinitions[2].Height = new GridLength(0, GridUnitType.Pixel);
        }
        else
        {
            SplitGrid.RowDefinitions[0].Height = new GridLength(1.15, GridUnitType.Star);
            SplitGrid.RowDefinitions[1].Height = new GridLength(5, GridUnitType.Pixel);
            SplitGrid.RowDefinitions[2].Height = new GridLength(1.0, GridUnitType.Star);
        }
    }

    private void OnPreviewTick()
    {
        if (_vm is null || !IsVisible) return;
        double pos = _vm.Preview.PositionSec;
        double l0 = _vm.Preview.LoopStartSec;
        double l1 = _vm.Preview.LoopEndSec;
        PlaylistControl.UpdatePlayback(pos, l0, l1);
        PianoRoll.UpdatePlayback(pos, l0, l1);
        AutomationLane.PlayheadSec = pos;

        // Auto-follow playhead while playing
        if (_vm.Preview.IsPlaying && _vm.Timeline.FollowPlayhead && _vm.Timeline.Meta.TotalSec > 0)
        {
            double gridW = PlaylistControl.TotalBars * PlaylistControl.BarWidth;
            double playX = TimelinePlaylistControl.TrackHeaderWidth + Math.Clamp(pos / _vm.Timeline.Meta.TotalSec, 0.0, 1.0) * gridW;
            var activeScroll = _vm.Timeline.ShowPlaylist ? PlaylistScroll : PianoRollScroll;
            double viewW = Math.Max(100, activeScroll.Viewport.Width - TimelinePlaylistControl.TrackHeaderWidth);
            double curX = activeScroll.Offset.X;
            double relX = playX - TimelinePlaylistControl.TrackHeaderWidth - curX;

            if (relX < 0 || relX > viewW * 0.85)
            {
                double targetX = Math.Max(0, playX - TimelinePlaylistControl.TrackHeaderWidth - viewW * 0.15);
                _syncingScroll = true;
                try
                {
                    PlaylistScroll.Offset = new Vector(targetX, PlaylistScroll.Offset.Y);
                    PianoRollScroll.Offset = new Vector(targetX, PianoRollScroll.Offset.Y);
                    AutomationScroll.Offset = new Vector(targetX, 0);
                    PlaylistControl.SetScrollOffset(targetX, PlaylistScroll.Offset.Y);
                    PianoRoll.SetScrollOffset(targetX, PianoRollScroll.Offset.Y);
                    AutomationLane.ScrollX = targetX;
                }
                finally { _syncingScroll = false; }
            }
        }
    }

    private void OnPlaylistScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        PlaylistControl.SetScrollOffset(PlaylistScroll.Offset.X, PlaylistScroll.Offset.Y);
        if (_syncingScroll) return;
        _syncingScroll = true;
        try
        {
            if (Math.Abs(PianoRollScroll.Offset.X - PlaylistScroll.Offset.X) > 0.5)
            {
                PianoRollScroll.Offset = new Vector(PlaylistScroll.Offset.X, PianoRollScroll.Offset.Y);
                PianoRoll.SetScrollOffset(PianoRollScroll.Offset.X, PianoRollScroll.Offset.Y);
            }
            if (Math.Abs(AutomationScroll.Offset.X - PlaylistScroll.Offset.X) > 0.5)
            {
                AutomationScroll.Offset = new Vector(PlaylistScroll.Offset.X, 0);
                AutomationLane.ScrollX = AutomationScroll.Offset.X;
            }
        }
        finally { _syncingScroll = false; }
    }

    private void OnPianoRollScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        PianoRoll.SetScrollOffset(PianoRollScroll.Offset.X, PianoRollScroll.Offset.Y);
        if (_syncingScroll) return;
        _syncingScroll = true;
        try
        {
            if (Math.Abs(PlaylistScroll.Offset.X - PianoRollScroll.Offset.X) > 0.5)
            {
                PlaylistScroll.Offset = new Vector(PianoRollScroll.Offset.X, PlaylistScroll.Offset.Y);
                PlaylistControl.SetScrollOffset(PlaylistScroll.Offset.X, PlaylistScroll.Offset.Y);
            }
            if (Math.Abs(AutomationScroll.Offset.X - PianoRollScroll.Offset.X) > 0.5)
            {
                AutomationScroll.Offset = new Vector(PianoRollScroll.Offset.X, 0);
                AutomationLane.ScrollX = AutomationScroll.Offset.X;
            }
        }
        finally { _syncingScroll = false; }
    }

    private void OnAutomationScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        AutomationLane.ScrollX = AutomationScroll.Offset.X;
        if (_syncingScroll) return;
        _syncingScroll = true;
        try
        {
            if (Math.Abs(PianoRollScroll.Offset.X - AutomationScroll.Offset.X) > 0.5)
            {
                PianoRollScroll.Offset = new Vector(AutomationScroll.Offset.X, PianoRollScroll.Offset.Y);
                PianoRoll.SetScrollOffset(PianoRollScroll.Offset.X, PianoRollScroll.Offset.Y);
            }
            if (Math.Abs(PlaylistScroll.Offset.X - AutomationScroll.Offset.X) > 0.5)
            {
                PlaylistScroll.Offset = new Vector(AutomationScroll.Offset.X, PlaylistScroll.Offset.Y);
                PlaylistControl.SetScrollOffset(PlaylistScroll.Offset.X, PlaylistScroll.Offset.Y);
            }
        }
        finally { _syncingScroll = false; }
    }

    private void OnTimelineWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_vm is null) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            double factor = e.Delta.Y > 0 ? 1.22 : (1.0 / 1.22);
            _vm.Timeline.BarWidth = Math.Clamp(_vm.Timeline.BarWidth * factor, 16.0, 420.0);
            e.Handled = true;
        }
    }

    private void OnPianoRollWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_vm is null) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            double factor = e.Delta.Y > 0 ? 1.22 : (1.0 / 1.22);
            _vm.Timeline.BarWidth = Math.Clamp(_vm.Timeline.BarWidth * factor, 16.0, 420.0);
            e.Handled = true;
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            double delta = e.Delta.Y > 0 ? 2.0 : -2.0;
            _vm.Timeline.NoteHeight = Math.Clamp(_vm.Timeline.NoteHeight + delta, 6.0, 34.0);
            e.Handled = true;
        }
    }

    private void OnZoomOutClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.Timeline.BarWidth = Math.Max(16.0, _vm.Timeline.BarWidth / 1.25);
    }

    private void OnZoomInClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.Timeline.BarWidth = Math.Min(420.0, _vm.Timeline.BarWidth * 1.25);
    }

    private void OnLoopSelectionClick(object? sender, RoutedEventArgs e) => _vm?.Timeline.LoopAndPlaySelection();
    private void OnResetBarsClick(object? sender, RoutedEventArgs e) => _vm?.Timeline.ResetSelectedBars();

    private async void OnEmptyOpenMidiClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || _openingEmptyFile) return;
        _openingEmptyFile = true;
        try { await _vm.Actions.OpenMidiAsync(); }
        catch (Exception ex) { _vm.Log.Append($"ERROR: {ex.Message}"); }
        finally { _openingEmptyFile = false; }
    }

    private async void OnEmptyOpenSngClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || _openingEmptyFile) return;
        _openingEmptyFile = true;
        try { await _vm.Actions.OpenSngAsync(); }
        catch (Exception ex) { _vm.Log.Append($"ERROR: {ex.Message}"); }
        finally { _openingEmptyFile = false; }
    }
}
