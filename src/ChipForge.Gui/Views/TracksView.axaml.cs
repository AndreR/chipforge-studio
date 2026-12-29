using Avalonia.Controls;
using Avalonia.Interactivity;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Views;

/// <summary>MIDI tracks channel strips + audio mix inspector.</summary>
public partial class TracksView : UserControl
{
    public TracksView()
    {
        InitializeComponent();
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private void OnOpenMidiClick(object? sender, RoutedEventArgs e)
        => Vm.RunSafe(vm => vm.Actions.OpenMidiAsync(), "OpenMidi", showToast: true);

    private void OnEnableAllClick(object? sender, RoutedEventArgs e) => Vm?.Tracks.EnableAll();

    private void OnAuditionTrackClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackVm track })
            Vm.RunSafe(vm => vm.Tracks.Audition(track), "AuditionTrack");
    }

    private void OnPickSidFontClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is Button { Tag: TrackVm track })
            Vm.Tracks.PickingForTrack = track;
    }

    private void OnClearSidFontClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is Button { Tag: TrackVm track })
            Vm.Tracks.ClearTrackSidFont(track);
    }

    private void OnCancelSidFontPickerClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null) Vm.Tracks.PickingForTrack = null;
    }

    private void OnAssignSidFontPickerClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null) Vm.Tracks.AssignSidFontToPickingTrack(Vm.SidFont);
    }

    private void OnCreateComboFromSelectionClick(object? sender, RoutedEventArgs e)
    {
        Vm?.Tracks.RequestComboFromSelection();
    }
}
