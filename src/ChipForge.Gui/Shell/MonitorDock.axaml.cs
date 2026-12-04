using Avalonia.Controls;
using Avalonia.Interactivity;
using ChipForge.Core;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Shell;

/// <summary>Persistent oscilloscope / piano-roll / spectrum monitor dock below the transport bar.</summary>
public partial class MonitorDock : UserControl
{
    private MainViewModel? _vm;

    public MonitorDock()
    {
        InitializeComponent();
    }

    private void OnCycleViceStereoClick(object? sender, RoutedEventArgs e) =>
        _vm?.Session.CycleViceStereoMode();

    protected override void OnDataContextChanged(System.EventArgs e)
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
        ScopeStrip.Update(
            p.PositionSec,
            p.MonitorVoiceCount,
            _vm.Session.NumSids,
            PreviewAudioService.LastPreviewTimeline,
            p.IsSidPreview,
            p.MutedChannelPositions);
    }
}
