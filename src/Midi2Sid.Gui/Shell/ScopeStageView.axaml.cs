using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Midi2Sid.Core;
using Midi2Sid.Gui.ViewModels;

namespace Midi2Sid.Gui.Shell;

/// <summary>Full-workspace SID oscilloscope stage view (1×3 / 2×3 / 3×3 adaptive voice scopes + master/roll/spectrum).</summary>
public partial class ScopeStageView : UserControl
{
    private MainViewModel? _vm;

    public ScopeStageView()
    {
        InitializeComponent();
    }

    private void OnCycleViceStereoClick(object? sender, RoutedEventArgs e) =>
        _vm?.Session.CycleViceStereoMode();

    private void OnExitStageClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.MonitorStageOpen = false;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.Preview.Tick -= OnTick;
        _vm = DataContext as MainViewModel;
        if (_vm is not null) _vm.Preview.Tick += OnTick;
    }

    private void OnTick()
    {
        if (_vm is null || !IsVisible) return;
        var p = _vm.Preview;
        StageScope.Update(
            p.PositionSec,
            p.MonitorVoiceCount,
            _vm.Session.NumSids,
            PreviewAudioService.LastPreviewTimeline,
            p.IsSidPreview,
            p.MutedChannelPositions);
    }
}
