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
        int chipCount = p.IsPlaying && p.IsSidPreview && PreviewAudioService.LastSidPreviewChipCount > 0
            ? System.Math.Max(_vm.Session.NumSids, PreviewAudioService.LastSidPreviewChipCount)
            : _vm.Session.NumSids;
        int voiceCount = p.IsSidPreview
            ? System.Math.Max(p.MonitorVoiceCount, chipCount * 3)
            : p.MonitorVoiceCount;
        ScopeStrip.Update(
            p.PositionSec,
            voiceCount,
            chipCount,
            PreviewAudioService.LastPreviewTimeline,
            p.IsSidPreview,
            p.MutedChannelPositions);
    }
}
