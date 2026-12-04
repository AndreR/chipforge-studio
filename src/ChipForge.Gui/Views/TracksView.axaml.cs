using Avalonia.Controls;
using Avalonia.Interactivity;
using Midi2Sid.Gui.ViewModels;

namespace Midi2Sid.Gui.Views;

/// <summary>MIDI tracks channel strips + audio mix inspector.</summary>
public partial class TracksView : UserControl
{
    public TracksView()
    {
        InitializeComponent();
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private async void OnOpenMidiClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null) await Vm.Actions.OpenMidiAsync();
    }

    private void OnEnableAllClick(object? sender, RoutedEventArgs e) => Vm?.Tracks.EnableAll();

    private void OnAuditionTrackClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is Button { Tag: TrackVm track })
            Vm.Tracks.Audition(track);
    }
}
