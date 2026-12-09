using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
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
        if (Vm is not { } vm) return;
        try
        {
            await vm.Synth.AutotuneAllAsync();
        }
        catch (Exception ex)
        {
            vm.Log.Append($"ERROR running autotune: {ex.Message}");
        }
    }

    private async void OnOptimizeMixClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            if (vm.Synth.HasManualArrangementOrInstrumentEdits
                && TopLevel.GetTopLevel(this) is Window owner
                && !await ConfirmOverwriteManualMixAsync(owner))
            {
                return;
            }
            await vm.Synth.OptimizeMixAndFiltersAsync();
        }
        catch (Exception ex)
        {
            vm.Log.Append($"ERROR optimizing mix: {ex.Message}");
        }
    }

    private static async Task<bool> ConfirmOverwriteManualMixAsync(Window owner)
    {
        bool confirmed = false;
        var dlg = new Window
        {
            Title = Loc.Instance["MixOptOverwriteManualTitle"],
            Width = 440,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            ShowInTaskbar = false,
        };

        var btnConfirm = new Button
        {
            Content = Loc.Instance["MixOptOverwriteManualConfirm"],
            MinWidth = 110,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
        };
        btnConfirm.Classes.Add("primary");
        btnConfirm.Click += (_, _) => { confirmed = true; dlg.Close(); };

        var btnCancel = new Button
        {
            Content = Loc.Instance["CancelBtn"],
            MinWidth = 90,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
        };
        btnCancel.Classes.Add("ghost");
        btnCancel.Click += (_, _) => { confirmed = false; dlg.Close(); };

        dlg.Content = new Border
        {
            Padding = new Avalonia.Thickness(20),
            Child = new StackPanel
            {
                Spacing = 16,
                Children =
                {
                    new TextBlock
                    {
                        Text = Loc.Instance["MixOptOverwriteManualPrompt"],
                        FontSize = 12.5,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    },
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { btnCancel, btnConfirm },
                    },
                },
            },
        };

        await dlg.ShowDialog(owner);
        return confirmed;
    }

    private void OnCancelMixOptClick(object? sender, RoutedEventArgs e)
        => Vm?.Synth.CancelMixOptimization();

    private async void OnResetMixOptClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            await vm.Synth.ResetMixOptimizationOverlayAsync();
        }
        catch (Exception ex)
        {
            vm.Log.Append($"ERROR resetting mix optimization: {ex.Message}");
        }
    }

    private async void OnBuildComboSuggestionClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || sender is not Button { Tag: ComboSuggestionRowVm row }) return;
        try
        {
            await vm.Synth.BuildComboSuggestionAsync(row);
        }
        catch (Exception ex)
        {
            vm.Log.Append($"ERROR building combo instrument: {ex.Message}");
        }
    }

    private async void OnExportComboSuggestionToSidFontClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || sender is not Button { Tag: ComboSuggestionRowVm row } || row.BuiltInstrumentId is not { } instId)
            return;
        try
        {
            await PromptAndExportSidFontAsync(instId, row.Label, row.Model.GmPrograms);
        }
        catch (Exception ex)
        {
            vm.Log.Append($"ERROR exporting .sidfont: {ex.Message}");
        }
    }

    private async void OnExportSelectedToCustomSidFontClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || vm.Synth.Current is not { } cur)
            return;
        try
        {
            var matchedCombo = vm.Synth.ComboSuggestions.FirstOrDefault(c => c.BuiltInstrumentId == cur.Id);
            await PromptAndExportSidFontAsync(cur.Id, cur.Name, matchedCombo?.Model.GmPrograms);
        }
        catch (Exception ex)
        {
            vm.Log.Append($"ERROR exporting .sidfont: {ex.Message}");
        }
    }

    private async Task PromptAndExportSidFontAsync(int instId, string suggestedBaseName, IReadOnlyList<int>? comboProgs)
    {
        if (Vm is null || TopLevel.GetTopLevel(this) is not { } top)
            return;
        char[] invalidChars = Path.GetInvalidFileNameChars();
        string sanitized = string.Concat(suggestedBaseName.Select(c => invalidChars.Contains(c) ? '_' : c)).Trim();
        if (string.IsNullOrWhiteSpace(sanitized))
            sanitized = $"inst_{instId:D2}";
        string? fallbackDir = Vm.Session.ActiveSidFontPaths?
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Loc.Instance["MixOptExportCustomSidFontTitle"],
            SuggestedFileName = $"{sanitized}.sidfont",
            DefaultExtension = "sidfont",
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(top.StorageProvider, "sidfont", fallbackDir),
            FileTypeChoices = [new FilePickerFileType("ChipForge SidFont (.sidfont)") { Patterns = ["*.sidfont"] }],
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
            return;
        PickerFolderHelper.Remember("sidfont", path);
        await Vm.Synth.ExportComboToCustomSidFontAsync(path, instId, comboProgs);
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
