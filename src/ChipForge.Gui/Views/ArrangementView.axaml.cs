using Avalonia.Controls;
using Avalonia.Interactivity;
using ChipForge.Gui.Controls;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Views;

/// <summary>Strophes overview timeline + lead/accompaniment slot arranger.</summary>
public partial class ArrangementView : UserControl
{
    public ArrangementView()
    {
        InitializeComponent();
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private void OnOctaveStepperLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is ValueStepper stepper)
            stepper.Formatter = ValueStepper.OctaveFormatter;
    }

    private void OnOpenMidiClick(object? sender, RoutedEventArgs e)
        => Vm.RunSafe(vm => vm.Actions.OpenMidiAsync(), "OpenMidi", showToast: true);

    private void OnSelectStropheClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is Button { Tag: StropheVm st })
            Vm.Arrangement.Selected = st;
    }

    private void OnPlayStropheClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: StropheVm st })
        {
            Vm.RunSafe(vm =>
            {
                vm.Arrangement.Selected = st;
                return vm.Preview.JumpToStropheAsync(st.Position, loopStrophe: false);
            }, "PlayStrophe");
        }
    }

    private void OnCreateComboFromStropheClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Vm is not null && sender is Button { Tag: StropheVm st })
            Vm.Arrangement.RequestComboForStrophe(st);
    }

    private void OnLoopStropheClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: StropheVm st })
        {
            Vm.RunSafe(vm =>
            {
                vm.Arrangement.Selected = st;
                return vm.Preview.JumpToStropheAsync(st.Position, loopStrophe: true);
            }, "LoopStrophe");
        }
    }

    private void OnAddStropheClick(object? sender, RoutedEventArgs e) => Vm?.Arrangement.AddStrophe();
    private void OnDuplicateStropheClick(object? sender, RoutedEventArgs e) => Vm?.Arrangement.DuplicateSelectedStrophe();
    private void OnMoveLeftClick(object? sender, RoutedEventArgs e) => Vm?.Arrangement.MoveSelectedStrophe(-1);
    private void OnMoveRightClick(object? sender, RoutedEventArgs e) => Vm?.Arrangement.MoveSelectedStrophe(1);
    private void OnDeleteStropheClick(object? sender, RoutedEventArgs e) => Vm?.Arrangement.DeleteSelectedStrophe();
    private void OnRegenerateClick(object? sender, RoutedEventArgs e) => Vm.RunSafe(vm => vm.Arrangement.RegenerateAutoPlan(), "RegeneratePlan");
    private void OnAddSlotClick(object? sender, RoutedEventArgs e) => Vm?.Arrangement.AddSlot();
    private void OnCreateInstClick(object? sender, RoutedEventArgs e) => Vm?.Arrangement.CreateInstrumentAndEdit();

    private void OnPresetClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is Button { Tag: string preset })
            Vm.Arrangement.ApplyStrophePreset(preset);
    }

    private void OnAuditionTrackClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackVm track })
            Vm.RunSafe(vm => vm.Preview.ToggleTrackAuditionAsync(track.TrackIndex), "AuditionTrack");
    }

    private void OnEditMidiVoiceInstClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is Button { Tag: MidiVoiceVm mv })
            Vm.Arrangement.RequestEditInstrument(mv.SidInstrumentId);
    }

    private void OnAuditionMidiVoiceClick(object? sender, RoutedEventArgs e)
    {
        if (Vm?.Arrangement.Selected is { } sel && sender is Button { Tag: MidiVoiceVm mv })
            Vm.RunSafe(vm => vm.Preview.ToggleSlotAuditionAsync(sel.Position, mv.Slot), "AuditionMidiVoice");
    }

    private void OnCycleMidiVoiceOrnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MidiVoiceVm mv })
            mv.CycleOrnament();
    }

    private void OnCycleMidiVoicePanClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MidiVoiceVm mv })
            mv.CyclePan();
    }

    private void OnEditSlotInstClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is Button { Tag: SlotVm slot })
            Vm.Arrangement.RequestEditInstrument(slot.Slot.SidInstrumentId);
    }

    private void OnRemoveSlotClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is Button { Tag: SlotVm slot })
            Vm.Arrangement.RemoveSlot(slot);
    }

    private void OnCycleSlotOrnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SlotVm slot })
            slot.CycleOrnament();
    }

    private void OnAuditionSlotClick(object? sender, RoutedEventArgs e)
    {
        if (Vm?.Arrangement.Selected is { } sel && sender is Button { Tag: SlotVm slot })
            Vm.RunSafe(vm => vm.Preview.ToggleSlotAuditionAsync(sel.Position, slot.Slot), "AuditionSlot");
    }

    private void OnCycleLeadPanClick(object? sender, RoutedEventArgs e)
    {
        Vm?.Arrangement.Selected?.CycleLeadPan();
    }

    private void OnCycleSlotPanClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SlotVm slot })
            slot.CyclePan();
    }
}
