using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ChipForge.Core;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Shell;

/// <summary>Persistent oscilloscope / piano-roll / spectrum monitor dock below the transport bar.</summary>
public partial class MonitorDock : UserControl
{
    private MainViewModel? _vm;
    private bool _isAttached;
    private bool _rafScheduled;
    private bool _rafRunning;

    public MonitorDock()
    {
        InitializeComponent();
        ScopeStrip.SeekRequested += sec =>
        {
            if (_vm is null) return;
            _vm.Preview.Seek(sec);
            UpdateStrip();
        };
    }

    private void OnCycleViceStereoClick(object? sender, RoutedEventArgs e) =>
        _vm?.Session.CycleViceStereoMode();

    private void OnChannelChipPointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        if (_vm is null || sender is not Control { DataContext: Services.MonitorChannel ch })
            return;
        if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
        {
            int pos = _vm.Preview.Channels.IndexOf(ch);
            if (pos >= 0)
            {
                _vm.Preview.ToggleChannelSolo(pos);
                e.Handled = true;
            }
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.Preview.Tick -= OnTick;
            _vm.Preview.PropertyChanged -= OnPreviewPropertyChanged;
        }
        _vm = DataContext as MainViewModel;
        if (_vm is not null)
        {
            _vm.Preview.Tick += OnTick;
            _vm.Preview.PropertyChanged += OnPreviewPropertyChanged;
            if (ShouldRunRaf())
                EnsureRafStarted();
        }
        else
        {
            StopRaf();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        if (IsVisible && _vm is not null)
        {
            UpdateStrip();
            EnsureRafStarted();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _isAttached = false;
        StopRaf();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty)
        {
            if (IsVisible)
            {
                UpdateStrip();
                EnsureRafStarted();
            }
            else
            {
                StopRaf();
            }
        }
    }

    private void OnPreviewPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Services.PreviewController.IsPlaying) or nameof(Services.PreviewController.IsBusy))
        {
            if (ShouldRunRaf())
                EnsureRafStarted();
            else
                StopRaf();
        }
    }

    private bool ShouldRunRaf() =>
        _isAttached && IsVisible && _vm is not null && (_vm.Preview.IsPlaying || _vm.Preview.IsBusy);

    private void EnsureRafStarted()
    {
        if (_rafScheduled || !ShouldRunRaf())
            return;
        var top = TopLevel.GetTopLevel(this);
        if (top is null)
            return;
        _rafScheduled = true;
        _rafRunning = true;
        top.RequestAnimationFrame(OnRafFrame);
    }

    private void StopRaf() => _rafRunning = false;

    private void OnRafFrame(TimeSpan _)
    {
        _rafScheduled = false;
        if (!ShouldRunRaf())
        {
            _rafRunning = false;
            return;
        }

        UpdateStrip();

        if (ShouldRunRaf())
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is not null)
            {
                _rafScheduled = true;
                _rafRunning = true;
                top.RequestAnimationFrame(OnRafFrame);
                return;
            }
        }
        _rafRunning = false;
    }

    private void OnTick()
    {
        if (_vm is null || !IsVisible) return;
        if (ShouldRunRaf())
        {
            if (!_rafRunning)
                EnsureRafStarted();
            if (_rafRunning)
                return;
        }
        _rafRunning = false;
        UpdateStrip();
    }

    private void UpdateStrip()
    {
        if (_vm is null || !IsVisible) return;
        var p = _vm.Preview;
        int chipCount = p.IsPlaying && p.IsSidPreview && PreviewAudioService.LastSidPreviewChipCount > 0
            ? Math.Max(_vm.Session.NumSids, PreviewAudioService.LastSidPreviewChipCount)
            : _vm.Session.NumSids;
        int voiceCount = p.IsSidPreview
            ? Math.Max(p.MonitorVoiceCount, chipCount * 3)
            : p.MonitorVoiceCount;
        ScopeStrip.DurationSec = PreviewAudioService.GetStatus().TotalFrames > 0 ? p.DurationSec : 0.0;
        ScopeStrip.Update(
            p.PositionSec,
            voiceCount,
            chipCount,
            PreviewAudioService.LastPreviewTimeline,
            p.IsSidPreview,
            p.MutedChannelPositions);
    }
}
