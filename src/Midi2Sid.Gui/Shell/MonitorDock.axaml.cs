using Avalonia.Controls;
using Midi2Sid.Core;
using Midi2Sid.Gui.ViewModels;

namespace Midi2Sid.Gui.Shell;

/// <summary>Persistent oscilloscope / piano-roll / spectrum monitor dock below the transport bar.</summary>
public partial class MonitorDock : UserControl
{
    private MainViewModel? _vm;

    public MonitorDock()
    {
        InitializeComponent();
    }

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
