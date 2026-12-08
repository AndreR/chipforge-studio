using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Views;

/// <summary>Soft-synth SID instrument designer with interactive ADSR, knobs, wavetable sequencer and keyboard.</summary>
public partial class SynthView : UserControl
{
    private readonly Dictionary<PhysicalKey, int> _heldKeys = [];
    private TopLevel? _hookedTop;

    public SynthView()
    {
        InitializeComponent();

        PulseWidthKnob.ValueFormatter = v => $"{Math.Round(v * 100.0 / 4095.0):0}%";

        Keyboard.NoteTriggered += midi => Vm?.Synth.Audition(midi, autoReleaseSec: 0.0f);
        Keyboard.NoteReleased += midi => SynthViewModel.ReleaseAuditionNote(midi);
        Keyboard.OctavesChanged += (_, _) => PianoRangeText.Text = Keyboard.RangeLabel;
        PianoRangeText.Text = Keyboard.RangeLabel;

        AttachedToVisualTree += (_, _) =>
        {
            HookTopLevel();
            HookSynthVisuals();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            UnhookTopLevel();
            UnhookSynthVisuals();
        };
        DataContextChanged += (_, _) => HookSynthVisuals();
    }

    private SynthViewModel? _visualsVm;

    private void OnToggleGroupClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: InstrumentItem item })
        {
            Vm?.Synth.ToggleGroupCollapse(item);
            e.Handled = true;
        }
    }

    private void HookSynthVisuals()
    {
        UnhookSynthVisuals();
        _visualsVm = Vm?.Synth;
        if (_visualsVm is not null)
        {
            _visualsVm.VisualsUpdated += OnSynthVisualsUpdated;
            OnSynthVisualsUpdated();
        }
    }

    private void UnhookSynthVisuals()
    {
        if (_visualsVm is null) return;
        _visualsVm.VisualsUpdated -= OnSynthVisualsUpdated;
        _visualsVm = null;
    }

    private void OnSynthVisualsUpdated()
    {
        if (Vm is null) return;
        SynthSpectrogram.SidVisual = Vm.Synth.LiveSpecVisual;
        SynthSpectrogram.RefVisual = Vm.Synth.LiveRefVisual;
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private void OnBackToTrackerClick(object? sender, RoutedEventArgs e)
        => Vm?.ReturnToTracker();

    private void HookTopLevel()
    {
        UnhookTopLevel();
        _hookedTop = TopLevel.GetTopLevel(this);
        if (_hookedTop is null) return;
        _hookedTop.AddHandler(KeyDownEvent, OnGlobalKeyDown, RoutingStrategies.Tunnel);
        _hookedTop.AddHandler(KeyUpEvent, OnGlobalKeyUp, RoutingStrategies.Tunnel);
    }

    private void UnhookTopLevel()
    {
        if (_hookedTop is null) return;
        _hookedTop.RemoveHandler(KeyDownEvent, OnGlobalKeyDown);
        _hookedTop.RemoveHandler(KeyUpEvent, OnGlobalKeyUp);
        _hookedTop = null;
    }

    private void OnGlobalKeyDown(object? sender, KeyEventArgs e)
    {
        if (!IsVisible || Vm is not { IsSynth: true, Synth.HasSelection: true })
            return;
        if (e.KeyModifiers != KeyModifiers.None)
            return;
        if (_hookedTop?.FocusManager?.GetFocusedElement() is TextBox or ComboBox or NumericUpDown)
            return;

        if (e.Key == Key.OemComma) { OnOctaveDownClick(null, new RoutedEventArgs()); e.Handled = true; return; }
        if (e.Key == Key.OemPeriod) { OnOctaveUpClick(null, new RoutedEventArgs()); e.Handled = true; return; }

        int? offset = e.PhysicalKey switch
        {
            PhysicalKey.Z => 0, PhysicalKey.S => 1, PhysicalKey.X => 2, PhysicalKey.D => 3,
            PhysicalKey.C => 4, PhysicalKey.V => 5, PhysicalKey.G => 6, PhysicalKey.B => 7,
            PhysicalKey.H => 8, PhysicalKey.N => 9, PhysicalKey.J => 10, PhysicalKey.M => 11,
            PhysicalKey.Q => 12, PhysicalKey.Digit2 => 13, PhysicalKey.W => 14, PhysicalKey.Digit3 => 15,
            PhysicalKey.E => 16, PhysicalKey.R => 17, PhysicalKey.Digit5 => 18, PhysicalKey.T => 19,
            PhysicalKey.Digit6 => 20, PhysicalKey.Y => 21, PhysicalKey.Digit7 => 22, PhysicalKey.U => 23,
            PhysicalKey.I => 24,
            _ => null,
        };
        if (offset is not int off) return;

        if (_heldKeys.ContainsKey(e.PhysicalKey))
        {
            e.Handled = true; // ignore OS key-repeat so sustained notes don't stutter
            return;
        }
        int midi = Keyboard.BaseMidi + off;
        _heldKeys[e.PhysicalKey] = midi;
        Keyboard.SetHeld(midi, true);
        Vm.Synth.Audition(midi, autoReleaseSec: 0.0f);
        e.Handled = true;
    }

    private void OnGlobalKeyUp(object? sender, KeyEventArgs e)
    {
        if (!_heldKeys.Remove(e.PhysicalKey, out int midi)) return;
        Keyboard.SetHeld(midi, false);
        SynthViewModel.ReleaseAuditionNote(midi);
        e.Handled = true;
    }

    private async void OnBrowseSf2Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null) await Vm.Actions.BrowseSoundFontAsync();
    }

    private async void OnAutotuneAllClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        AutotuneAllBtn.IsEnabled = false;
        try { await Vm.Synth.AutotuneAllAsync(); }
        finally { AutotuneAllBtn.IsEnabled = Vm.Session.HasMidi; }
    }

    private void OnNewFreeClick(object? sender, RoutedEventArgs e) => Vm?.Synth.CreateFreeInstrument();

    private void OnDeleteInstrumentClick(object? sender, RoutedEventArgs e) => Vm?.Synth.DeleteSelectedInstrument();

    private void OnResetBaselineClick(object? sender, RoutedEventArgs e) => Vm?.Synth.ResetSelectedToBaseline();

    private async void OnResetAutoClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || vm.Synth.IsBusy) return;
        try
        {
            await vm.Synth.ResetAutoInstrumentsAsync();
        }
        catch (Exception ex)
        {
            vm.Log.Append($"ERROR resetting instruments: {ex.Message}");
        }
    }

    private async void OnBuildFromSf2Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        await Vm.Synth.BuildFromSf2Async();
        Sf2BuilderToggle.IsChecked = false;
    }

    private void OnNameLostFocus(object? sender, RoutedEventArgs e) => Vm?.Synth.CommitName();
    private void OnRegisterLostFocus(object? sender, RoutedEventArgs e) => Vm?.Synth.CommitRegisters();
    private void OnAuditionC4Click(object? sender, RoutedEventArgs e) => Vm?.Synth.Audition(60, 0.75f);

    private void OnOctaveDownClick(object? sender, RoutedEventArgs e)
    {
        Keyboard.BaseMidi -= 12;
        PianoRangeText.Text = Keyboard.RangeLabel;
    }

    private void OnOctaveUpClick(object? sender, RoutedEventArgs e)
    {
        Keyboard.BaseMidi += 12;
        PianoRangeText.Text = Keyboard.RangeLabel;
    }

    private void OnAddStepClick(object? sender, RoutedEventArgs e) => Vm?.Synth.AddStep();
    private void OnPresetMajorClick(object? sender, RoutedEventArgs e) => Vm?.Synth.PresetMajor();
    private void OnPresetMinorClick(object? sender, RoutedEventArgs e) => Vm?.Synth.PresetMinor();
    private void OnPresetOctaveClick(object? sender, RoutedEventArgs e) => Vm?.Synth.PresetOctave();
    private void OnPresetDrumClick(object? sender, RoutedEventArgs e) => Vm?.Synth.PresetDrum();

    private void OnMoveUpClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is Button { Tag: WtStepVm s }) Vm.Synth.MoveStep(s, -1);
    }

    private void OnMoveDownClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is Button { Tag: WtStepVm s }) Vm.Synth.MoveStep(s, +1);
    }

    private void OnDeleteStepClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is Button { Tag: WtStepVm s }) Vm.Synth.DeleteStep(s);
    }

    private void OnModeRackClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null) Vm.Synth.WorkspaceModeIndex = 0;
    }

    private void OnModeSpecClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null) Vm.Synth.WorkspaceModeIndex = 1;
    }

    private void OnModeSidFontClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null) Vm.Synth.WorkspaceModeIndex = 2;
    }

    private void OnOpenSidFontImportClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null) Vm.Synth.WorkspaceModeIndex = 2;
    }

    private void OnReplaceSlotFromSidFontClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null) Vm.Synth.ImportFromSidFont(Vm.SidFont, replaceSelected: true);
    }

    private void OnImportNewFromSidFontClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null) Vm.Synth.ImportFromSidFont(Vm.SidFont, replaceSelected: false, asVariant: false);
    }

    private void OnAddVariantFromSidFontClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null) Vm.Synth.ImportFromSidFont(Vm.SidFont, replaceSelected: false, asVariant: true);
    }

    private void OnCloneVariantClick(object? sender, RoutedEventArgs e)
    {
        Vm?.Synth.CloneCurrentAsVariant();
    }
}
