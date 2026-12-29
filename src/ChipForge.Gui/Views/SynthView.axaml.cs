using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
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

        PulseWidthKnob.ValueFormatter = v => $"{Math.Round(v * 100.0 / 4095.0).ToString("0", Loc.Instance.CurrentCulture)} %";

        Keyboard.NoteTriggered += midi => Vm?.Synth.Audition(midi, autoReleaseSec: 0.0f);
        Keyboard.NoteReleased += midi =>
        {
            if (Vm is { } vm) vm.Synth.ReleaseNote(midi);
            else SynthViewModel.ReleaseAuditionNote(midi);
        };
        Keyboard.OctavesChanged += (_, _) => PianoRangeText.Text = Keyboard.RangeLabel;
        PianoRangeText.Text = Keyboard.RangeLabel;

        AttachedToVisualTree += (_, _) =>
        {
            HookTopLevel();
            HookSynthVisuals();
            Loc.Instance.PropertyChanged -= OnLocaleChanged;
            Loc.Instance.PropertyChanged += OnLocaleChanged;
        };
        DetachedFromVisualTree += (_, _) =>
        {
            Loc.Instance.PropertyChanged -= OnLocaleChanged;
            UnhookTopLevel();
            UnhookSynthVisuals();
        };
        DataContextChanged += (_, _) => HookSynthVisuals();
    }

    private SynthViewModel? _visualsVm;

    private void OnLocaleChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or "Item[]"))
            return;
        PulseWidthKnob.InvalidateVisual();
        ScheduleMidiComboResync();
    }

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
            _visualsVm.MidiHeldNoteChanged += OnMidiHeldNoteChanged;
            _visualsVm.MidiDevicesRefreshed += OnMidiDevicesRefreshed;
            OnSynthVisualsUpdated();
            ScheduleMidiComboResync();
        }
    }

    private void UnhookSynthVisuals()
    {
        if (_visualsVm is null) return;
        _visualsVm.VisualsUpdated -= OnSynthVisualsUpdated;
        _visualsVm.MidiHeldNoteChanged -= OnMidiHeldNoteChanged;
        _visualsVm.MidiDevicesRefreshed -= OnMidiDevicesRefreshed;
        _visualsVm = null;
    }

    private void OnMidiHeldNoteChanged(int midi, bool held) => Keyboard.SetHeld(midi, held);

    private void OnMidiDevicesRefreshed() => ScheduleMidiComboResync();

    private void ScheduleMidiComboResync()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (Vm is not { } vm)
                return;
            int target = vm.Synth.MidiInDeviceIndex;
            if (target < 0 || target >= SynthMidiInCombo.ItemCount)
                return;
            using (vm.Synth.SuppressMidiSelectionScope())
            {
                if (SynthMidiInCombo.SelectedIndex == target
                    && (SynthMidiInCombo.SelectedItem is null
                        || (target < vm.Synth.MidiInDevices.Count
                            && !Equals(SynthMidiInCombo.SelectedItem, vm.Synth.MidiInDevices[target]))))
                {
                    SynthMidiInCombo.SelectedIndex = -1;
                }
                if (SynthMidiInCombo.SelectedIndex != target)
                    SynthMidiInCombo.SelectedIndex = target;
            }
        }, DispatcherPriority.Loaded);
    }

    private void OnRefreshMidiInClick(object? sender, RoutedEventArgs e) => Vm?.Synth.RefreshMidiDevices();

    private void OnSynthVisualsUpdated()
    {
        if (Vm is null) return;
        SynthSpectrogram.SidVisual = Vm.Synth.LiveSpecVisual;
        SynthSpectrogram.RefVisual = Vm.Synth.LiveRefVisual;
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private void OnBackToTrackerClick(object? sender, RoutedEventArgs e)
        => Vm?.ReturnToTracker();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && !IsVisible)
            ReleaseAllHeldKeys();
    }

    private void HookTopLevel()
    {
        UnhookTopLevel();
        _hookedTop = TopLevel.GetTopLevel(this);
        if (_hookedTop is null) return;
        _hookedTop.AddHandler(KeyDownEvent, OnGlobalKeyDown, RoutingStrategies.Tunnel);
        _hookedTop.AddHandler(KeyUpEvent, OnGlobalKeyUp, RoutingStrategies.Tunnel);
        if (_hookedTop is Window w)
            w.Deactivated += OnTopWindowDeactivated;
    }

    private void OnTopWindowDeactivated(object? sender, EventArgs e) => ReleaseAllHeldKeys();

    public void ReleaseAllHeldKeys()
    {
        if (_heldKeys.Count > 0)
        {
            foreach (int midi in _heldKeys.Values)
            {
                if (Vm is { } vm) vm.Synth.ReleaseNote(midi);
                else SynthViewModel.ReleaseAuditionNote(midi);
            }
            _heldKeys.Clear();
        }
        if (Vm is { } mvm)
            mvm.Synth.ReleaseAllAuditionNotes();
        else
            SynthViewModel.ReleaseAudition();
        Keyboard.ClearHeld();
    }

    private void UnhookTopLevel()
    {
        if (_hookedTop is not null || _heldKeys.Count > 0)
            ReleaseAllHeldKeys();
        if (_hookedTop is null) return;
        if (_hookedTop is Window w)
            w.Deactivated -= OnTopWindowDeactivated;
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
        if (Vm is { } vm) vm.Synth.ReleaseNote(midi);
        else SynthViewModel.ReleaseAuditionNote(midi);
        e.Handled = true;
    }

    private void OnBrowseSf2Click(object? sender, RoutedEventArgs e)
        => Vm.RunSafe(vm => vm.Actions.BrowseSoundFontAsync(), "BrowseSf2", showToast: true);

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
        var dlg = new Shell.StudioConfirmDialog(
                title: Loc.Instance["MixOptOverwriteManualTitle"],
                primaryText: Loc.Instance["MixOptOverwriteManualConfirm"],
                cancelText: Loc.Instance["CancelBtn"],
                tone: Shell.StudioDialogTone.Warning,
                iconResourceKey: "IconWarning")
            .WithMessage(Loc.Instance["MixOptOverwriteManualPrompt"]);

        return await dlg.ShowDialogAsync(owner) == Shell.StudioDialogResult.Primary;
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

    private async void OnImportInsClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || TopLevel.GetTopLevel(this) is not { } top)
            return;
        try
        {
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Loc.Instance["SynthInsImportTitle"],
                AllowMultiple = true,
                SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(top.StorageProvider, "ins", vm.Session.InputPath),
                FileTypeFilter =
                [
                    new FilePickerFileType("GoatTracker2 Instrument (.ins)") { Patterns = ["*.ins"] },
                    FilePickerFileTypes.All,
                ],
            });
            foreach (var file in files)
            {
                var path = file.TryGetLocalPath();
                if (string.IsNullOrWhiteSpace(path))
                    continue;
                PickerFolderHelper.Remember("ins", path);
                vm.Synth.ImportFromIns(path);
            }
        }
        catch (Exception ex)
        {
            vm.Log.Append($"ERROR importing .ins: {ex.Message}");
        }
    }

    private async void OnExportInsClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || vm.Synth.Current is not { } cur || TopLevel.GetTopLevel(this) is not { } top)
            return;
        try
        {
            char[] invalidChars = Path.GetInvalidFileNameChars();
            string sanitized = string.Concat(cur.Name.Select(c => invalidChars.Contains(c) ? '_' : c)).Trim();
            if (string.IsNullOrWhiteSpace(sanitized))
                sanitized = $"inst_{cur.Id:D2}";
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Loc.Instance["SynthInsExportTitle"],
                SuggestedFileName = $"{sanitized}.ins",
                DefaultExtension = "ins",
                SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(top.StorageProvider, "ins", vm.Session.InputPath),
                FileTypeChoices = [new FilePickerFileType("GoatTracker2 Instrument (.ins)") { Patterns = ["*.ins"] }],
            });
            var path = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path))
                return;
            PickerFolderHelper.Remember("ins", path);
            vm.Synth.ExportSelectedToIns(path);
        }
        catch (Exception ex)
        {
            vm.Log.Append($"ERROR exporting .ins: {ex.Message}");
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

    private void OnDuplicateInstrumentClick(object? sender, RoutedEventArgs e) => Vm?.Synth.DuplicateSelectedInstrument();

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

    private void OnBuildFromSf2Click(object? sender, RoutedEventArgs e)
    {
        Vm.RunSafe(async vm =>
        {
            await vm.Synth.BuildFromSf2Async();
            Sf2BuilderToggle.IsChecked = false;
        }, "BuildFromSf2", showToast: true);
    }

    private void OnNameLostFocus(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is TextBox tb && tb.Text is not null)
            Vm.Synth.InstName = tb.Text;
        Vm?.Synth.CommitName();
    }

    private void OnNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (Vm is not null && sender is TextBox tb && tb.Text is not null)
            Vm.Synth.InstName = tb.Text;
        Vm?.Synth.CommitName();
        e.Handled = true;
    }
    private void OnRegisterLostFocus(object? sender, RoutedEventArgs e) => Vm?.Synth.CommitRegisters();
    private void OnRegisterKeyDown(object? sender, KeyEventArgs e) => HandleHexEnter(e, () => Vm?.Synth.CommitRegisters());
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

    private static void HandleHexEnter(KeyEventArgs e, Action commit)
    {
        if (e.Key != Key.Enter) return;
        commit();
        e.Handled = true;
    }

    private void OnTableByte1HexLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { Tag: SynthTableRowVmBase row }) row.CommitByte1Hex();
    }

    private void OnTableByte1HexKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is TextBox { Tag: SynthTableRowVmBase row }) HandleHexEnter(e, row.CommitByte1Hex);
    }

    private void OnTableByte2HexLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { Tag: SynthTableRowVmBase row }) row.CommitByte2Hex();
    }

    private void OnTableByte2HexKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is TextBox { Tag: SynthTableRowVmBase row }) HandleHexEnter(e, row.CommitByte2Hex);
    }

    private void OnModTabPtClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null) Vm.Synth.TableEditorTabIndex = 0;
    }

    private void OnModTabFtClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null) Vm.Synth.TableEditorTabIndex = 1;
    }

    private void OnModTabStClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null) Vm.Synth.TableEditorTabIndex = 2;
    }

    private void OnAddPtStepClick(object? sender, RoutedEventArgs e) => Vm?.Synth.AddPtStep();
    private void OnPresetPtInitClick(object? sender, RoutedEventArgs e) => Vm?.Synth.PresetPtInit();
    private void OnPresetPtSlowClick(object? sender, RoutedEventArgs e) => Vm?.Synth.PresetPtSlowSweep();
    private void OnPresetPtFastClick(object? sender, RoutedEventArgs e) => Vm?.Synth.PresetPtFastPwm();

    private void OnMovePtUpClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is Button { Tag: PtStepVm s }) Vm.Synth.MovePtStep(s, -1);
    }

    private void OnMovePtDownClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is Button { Tag: PtStepVm s }) Vm.Synth.MovePtStep(s, +1);
    }

    private void OnDeletePtStepClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is Button { Tag: PtStepVm s }) Vm.Synth.DeletePtStep(s);
    }

    private void OnAddFtStepClick(object? sender, RoutedEventArgs e) => Vm?.Synth.AddFtStep();
    private void OnPresetFtLpClick(object? sender, RoutedEventArgs e) => Vm?.Synth.PresetFtLpSweep();
    private void OnPresetFtBpClick(object? sender, RoutedEventArgs e) => Vm?.Synth.PresetFtBpResonant();
    private void OnPresetFtHpClick(object? sender, RoutedEventArgs e) => Vm?.Synth.PresetFtHpCut();

    private void OnMoveFtUpClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is Button { Tag: FtStepVm s }) Vm.Synth.MoveFtStep(s, -1);
    }

    private void OnMoveFtDownClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is Button { Tag: FtStepVm s }) Vm.Synth.MoveFtStep(s, +1);
    }

    private void OnDeleteFtStepClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is Button { Tag: FtStepVm s }) Vm.Synth.DeleteFtStep(s);
    }

    private void OnAddStRowClick(object? sender, RoutedEventArgs e) => Vm?.Synth.AddStRow();
    private void OnPresetStVibClick(object? sender, RoutedEventArgs e) => Vm?.Synth.PresetStVib();
    private void OnPresetStPortaClick(object? sender, RoutedEventArgs e) => Vm?.Synth.PresetStPorta();
    private void OnPresetStSwingClick(object? sender, RoutedEventArgs e) => Vm?.Synth.PresetStSwing();

    private void OnBindStRowClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is Button { Tag: StRowVm row }) Vm.Synth.BindStRowToCurrent(row);
    }

    private void OnDeleteStRowClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is Button { Tag: StRowVm row }) Vm.Synth.DeleteStRow(row);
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
