using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using ChipForge.Gui.ViewModels;
using ChipForge.Gui.Views;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class SynthTableEditorsTests : IDisposable
{
    private readonly string _tempDir;

    public SynthTableEditorsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_SynthTbl_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore transient cleanup failures.
        }
    }

    [AvaloniaFact]
    public async Task ApplyPulse_PreservesCustomPtRowsAndLoop_AndZeroWidthWithLfoKeepsPtPtr()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.Tracker;
            await vm.Tracker.CreateNewStandaloneSongAsync(bpm: 120.0, bars: 2, tsNum: 4);
            Dispatcher.UIThread.RunJobs();

            vm.ActiveWorkspace = Workspace.Synth;
            Dispatcher.UIThread.RunJobs();

            // 1. Without custom PtRows: Zero width + LFO keeps PtPtr > 0 and builds LFO genome fields
            vm.Synth.CreateFreeInstrument();
            var cur = vm.Synth.Current!;
            vm.Synth.PulseLfo = 14;
            vm.Synth.PulseWidth = 0;
            Dispatcher.UIThread.RunJobs();

            Assert.True(cur.PtPtr > 0);
            var autoData = PreviewAudioService.GetInstrumentGenomeData(cur.Id, cur);
            Assert.Null(autoData.PtRows);
            Assert.Equal((ushort)0, autoData.PtInit);
            Assert.Equal((byte)14, autoData.PtLfoSpeed);
            Assert.Equal((byte)24, autoData.PtLfoTicks);
            Assert.True(vm.Synth.PtSteps.Count >= 3);

            // 2. With custom PtRows (symmetric LFO + loop): PW & LFO slider tweaks preserve PtRows & PtLoop
            vm.Synth.ApplyPtPreset(2, (0x84, 0x00), (0x20, 0x0A), (0x20, 0xF6));
            var beforeData = PreviewAudioService.GetInstrumentGenomeData(cur.Id, cur);
            Assert.NotNull(beforeData.PtRows);
            Assert.Equal(3, beforeData.PtRows!.Count);
            Assert.Equal((sbyte)1, beforeData.PtLoop);

            vm.Synth.PulseLfo = 14;
            vm.Synth.PulseWidth = 0;
            Dispatcher.UIThread.RunJobs();

            Assert.True(cur.PtPtr > 0);
            var afterData = PreviewAudioService.GetInstrumentGenomeData(cur.Id, cur);
            Assert.NotNull(afterData.PtRows);
            Assert.Equal(3, afterData.PtRows!.Count);
            Assert.Equal((sbyte)1, afterData.PtLoop);
            Assert.Equal((byte)0x80, afterData.PtRows[0].Wave);
            Assert.Equal((byte)0x00, afterData.PtRows[0].Note);
            Assert.Equal((byte)0x20, afterData.PtRows[1].Wave);
            Assert.Equal((byte)14, afterData.PtRows[1].Note);
            Assert.Equal((byte)0x20, afterData.PtRows[2].Wave);
            Assert.Equal((byte)((256 - 14) & 0xFF), afterData.PtRows[2].Note);

            // 3. With custom non-LFO PTBL ramp: PW tweak updates SetPW row while preserving custom steps & loop
            vm.Synth.ApplyPtPreset(1, (0x84, 0x00), (0x10, 0x08), (0x10, 0x10));
            vm.Synth.PulseWidth = 0x600;
            Dispatcher.UIThread.RunJobs();
            var rampData = PreviewAudioService.GetInstrumentGenomeData(cur.Id, cur);
            Assert.NotNull(rampData.PtRows);
            Assert.Equal(3, rampData.PtRows!.Count);
            Assert.Equal((sbyte)0, rampData.PtLoop);
            Assert.Equal((byte)0x86, rampData.PtRows[0].Wave);
            Assert.Equal((byte)0x00, rampData.PtRows[0].Note);
            Assert.Equal((byte)0x10, rampData.PtRows[1].Wave);
            Assert.Equal((byte)0x08, rampData.PtRows[1].Note);
            Assert.Equal((byte)0x10, rampData.PtRows[2].Wave);
            Assert.Equal((byte)0x10, rampData.PtRows[2].Note);
        }
        finally
        {
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task ApplyFilter2_MultiModeLpBpAndVoiceMaskV1_AndRawFtStepsRoundTripViaProjectArchive()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.Tracker;
            await vm.Tracker.CreateNewStandaloneSongAsync(bpm: 120.0, bars: 2, tsNum: 4);
            Dispatcher.UIThread.RunJobs();

            vm.ActiveWorkspace = Workspace.Synth;
            Dispatcher.UIThread.RunJobs();

            vm.Synth.CreateFreeInstrument();
            vm.Synth.FilterEnabled = true;
            vm.Synth.FilterLp = true;
            vm.Synth.FilterBp = true;
            vm.Synth.FilterHp = false;
            vm.Synth.FilterV1 = true;
            vm.Synth.FilterV2 = false;
            vm.Synth.FilterV3 = false;
            vm.Synth.FilterExt = false;
            vm.Synth.Cutoff = 104;
            vm.Synth.Resonance = 11;
            Dispatcher.UIThread.RunJobs();

            var cur = vm.Synth.Current!;
            Assert.True(cur.IsPerNoteFilter);
            Assert.True(cur.FtPtr > 0);
            var filtData = PreviewAudioService.GetInstrumentFilterData(cur.Id);
            Assert.Equal((byte)1, filtData.Enabled);
            Assert.Equal(Gt2Constants.FilterLpBp, filtData.Mode);
            Assert.Equal((byte)0x01, filtData.VoiceMask);
            Assert.Equal((byte)104, filtData.Cutoff);
            Assert.Equal((byte)11, filtData.Res);

            // Author multi-row raw FTBL via FtSteps editor and round-trip through ProjectInstrumentsData
            vm.Synth.ApplyFtPreset(3, (0xB0, 0xB1), (0x00, 0x68), (0x08, 0x06), (0x08, 0xFA));
            vm.Synth.FtSteps[0].RightHex = "B9"; // Res=11, Mask=V1+Ext (0x09)
            vm.Synth.FtSteps[0].CommitRightHex();
            Dispatcher.UIThread.RunJobs();

            var exported = PreviewAudioService.ExportProjectInstruments();
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();

            PreviewAudioService.RestoreProjectInstruments(exported);
            vm.Synth.RefreshInstruments();
            vm.Synth.Select(cur.Id);
            Dispatcher.UIThread.RunJobs();

            var restored = vm.Synth.Current!;
            Assert.True(restored.IsPerNoteFilter);
            Assert.True(vm.Synth.FilterEnabled);
            Assert.True(vm.Synth.FilterLp);
            Assert.True(vm.Synth.FilterBp);
            Assert.False(vm.Synth.FilterHp);
            Assert.True(vm.Synth.FilterV1);
            Assert.False(vm.Synth.FilterV2);
            Assert.False(vm.Synth.FilterV3);
            Assert.True(vm.Synth.FilterExt);
            Assert.Equal(4, vm.Synth.FtSteps.Count);
            Assert.Equal("B0", vm.Synth.FtSteps[0].LeftHex);
            Assert.Equal("B9", vm.Synth.FtSteps[0].RightHex);
            Assert.Equal(3, vm.Synth.FtLoopIndex);
        }
        finally
        {
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task WtStepRawHexCommands_AndCustomStblRows_PersistInProjectArchiveAndStandalonePreview()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.Tracker;
            await vm.Tracker.CreateNewStandaloneSongAsync(bpm: 120.0, bars: 2, tsNum: 4);
            Dispatcher.UIThread.RunJobs();

            vm.ActiveWorkspace = Workspace.Synth;
            Dispatcher.UIThread.RunJobs();

            vm.Synth.CreateFreeInstrument();
            vm.Synth.AddStep();
            Assert.True(vm.Synth.WtSteps.Count >= 2);

            // Edit raw WTBL $F5 (Set AD -> 29) and $FC (Set Cutoff -> 80)
            vm.Synth.WtSteps[0].WaveHex = "F5";
            vm.Synth.WtSteps[0].CommitWaveHex();
            vm.Synth.WtSteps[0].NoteHex = "29";
            vm.Synth.WtSteps[0].CommitNoteHex();
            vm.Synth.WtSteps[1].WaveHex = "FC";
            vm.Synth.WtSteps[1].CommitWaveHex();
            vm.Synth.WtSteps[1].NoteHex = "80";
            vm.Synth.WtSteps[1].CommitNoteHex();

            var wt = PreviewAudioService.GetInstrumentWavetableSteps(vm.Synth.Current!);
            Assert.Equal((byte)0xF5, wt[0].Wave);
            Assert.Equal((byte)0x29, wt[0].Note);
            Assert.Equal((byte)0xFC, wt[1].Wave);
            Assert.Equal((byte)0x80, wt[1].Note);

            // Add custom STBL rows (Swing 08/04 and Porta 00/18) and bind Porta to Current
            vm.Synth.PresetStSwing();
            vm.Synth.PresetStPorta();
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Synth.StRows.Count >= 2);

            var swingRow = vm.Synth.StRows.Single(r => r.Left == 0x08 && r.Right == 0x04);
            var portaRow = vm.Synth.StRows.Single(r => r.Left == 0x00 && r.Right == 0x18);
            vm.Synth.BindStRowToCurrent(portaRow);
            Assert.Equal(portaRow.Ptr, vm.Synth.Current!.StPtr);
            Assert.False(vm.Synth.VibratoEnabled);

            // Also verify LoadStandaloneSidPreview applies custom STBL rows cleanly
            var standaloneOpts = vm.Session.BuildPreviewOptions();
            PreviewAudioService.LoadSidPreview(standaloneOpts);
            Assert.NotNull(PreviewAudioService.LastTrackerSnapshot);
            var snapTables = PreviewAudioService.LastTrackerSnapshot!.Tables;
            Assert.True(snapTables.StL.Count >= portaRow.Ptr);
            Assert.Equal((byte)0x08, snapTables.StL[swingRow.Ptr - 1]);
            Assert.Equal((byte)0x04, snapTables.StR[swingRow.Ptr - 1]);
            Assert.Equal((byte)0x00, snapTables.StL[portaRow.Ptr - 1]);
            Assert.Equal((byte)0x18, snapTables.StR[portaRow.Ptr - 1]);

            // Persist through ProjectInstrumentsData export/restore
            var exported = PreviewAudioService.ExportProjectInstruments();
            Assert.NotNull(exported.SpeedTable);
            Assert.Contains(exported.SpeedTable!, r => r.Wave == 0x08 && r.Note == 0x04);
            Assert.Contains(exported.SpeedTable!, r => r.Wave == 0x00 && r.Note == 0x18);

            int curId = vm.Synth.Current!.Id;
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            PreviewAudioService.RestoreProjectInstruments(exported);

            var restoredSt = PreviewAudioService.GetCustomSpeedTable();
            Assert.Contains(restoredSt, r => r.L == 0x08 && r.R == 0x04);
            Assert.Contains(restoredSt, r => r.L == 0x00 && r.R == 0x18);
            var restoredInst = PreviewAudioService.LastSidInstruments.Single(i => i.Id == curId);
            Assert.Equal(portaRow.Ptr, restoredInst.StPtr);
        }
        finally
        {
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task SynthReviewFixes_DeleteStRowAllInsts_ApplyVibratoPreservesSwing_FilterPreservesFtRows_VoiceMaskZero_HexNoKeystrokeUndoSpam()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.Tracker;
            await vm.Tracker.CreateNewStandaloneSongAsync(bpm: 120.0, bars: 2, tsNum: 4);
            Dispatcher.UIThread.RunJobs();

            vm.ActiveWorkspace = Workspace.Synth;
            Dispatcher.UIThread.RunJobs();

            vm.Synth.CreateFreeInstrument();
            var inst1 = vm.Synth.Current!;
            vm.Synth.CreateFreeInstrument();
            var inst2 = vm.Synth.Current!;

            // 1. Add Swing (row $01) + Vib (row $02), bind row $02 to inst1 and row $01 to inst2, then enable Vibrato on inst2
            vm.Synth.PresetStSwing();
            vm.Synth.PresetStVib();
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Synth.StRows.Count >= 2);
            var swingRow = vm.Synth.StRows[0];
            var vibRow = vm.Synth.StRows[1];

            vm.Synth.Select(inst1.Id);
            vm.Synth.BindStRowToCurrent(vibRow);
            Assert.Equal(vibRow.Ptr, inst1.StPtr);

            vm.Synth.Select(inst2.Id);
            vm.Synth.BindStRowToCurrent(swingRow);
            Assert.Equal(swingRow.Ptr, inst2.StPtr);

            // Enabling vibrato on inst2 must NOT overwrite/corrupt swingRow ($01), it must point StPtr to a valid vibrato row (> $01 or matched row)
            vm.Synth.VibratoSpeed = 6;
            vm.Synth.VibratoDepth = 3;
            vm.Synth.VibratoEnabled = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(inst2.StPtr >= 1);
            var inst2StRow = vm.Synth.StRows.Single(r => r.Ptr == inst2.StPtr);
            Assert.True((inst2StRow.Left & 0x80) != 0, "Vibrato must bind a CalcVib STBL row, not the Swing row.");
            Assert.Equal((byte)0x08, vm.Synth.StRows[0].Left); // Swing untouched!

            // 2. DeleteStRow on row $01 must decrement StPtr on ALL other instruments (inst1 and inst2)
            int oldInst1StPtr = inst1.StPtr;
            int oldInst2StPtr = inst2.StPtr;
            Assert.True(oldInst1StPtr > 1 && oldInst2StPtr > 1);
            vm.Synth.DeleteStRow(swingRow);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(oldInst1StPtr - 1, inst1.StPtr);
            Assert.Equal(oldInst2StPtr - 1, inst2.StPtr);

            // 3. ApplyFilter2 preserves multi-step FtRows & allows VoiceMask == 0 round-trip
            vm.Synth.ApplyFtPreset(3, (0x90, 0x71), (0x00, 0x40), (0x10, 0x08));
            Assert.Equal(3, vm.Synth.FtSteps.Count);
            vm.Synth.FilterV1 = false;
            vm.Synth.FilterV2 = false;
            vm.Synth.FilterV3 = false;
            vm.Synth.FilterExt = false;
            vm.Synth.Cutoff = 0x6A;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(3, vm.Synth.FtSteps.Count);
            var fData = PreviewAudioService.GetInstrumentFilterData(inst2.Id);
            Assert.NotNull(fData.FtRows);
            Assert.Equal(3, fData.FtRows!.Count);
            Assert.Equal((byte)0x00, fData.VoiceMask);
            Assert.Equal((byte)0x6A, fData.Cutoff);

            // Reload editor -> VoiceMask == 0 must stay 0 (not snap back to 0x07!)
            vm.Synth.Select(inst1.Id);
            vm.Synth.Select(inst2.Id);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Synth.FilterV1);
            Assert.False(vm.Synth.FilterV2);
            Assert.False(vm.Synth.FilterV3);
            Assert.False(vm.Synth.FilterExt);

            // 4. Intermediate Hex typing must NOT push Undo or mutate DSP until Commit*Hex()
            vm.Session.UndoHistory.Clear();
            var wt0 = vm.Synth.WtSteps[0];
            byte origWave = wt0.Wave;
            wt0.WaveHex = "F"; // partial keystroke
            Assert.Equal(origWave, wt0.Wave);
            Assert.False(vm.Session.UndoHistory.CanUndo);
            wt0.WaveHex = "F5"; // still uncommitted until LostFocus / Enter
            Assert.Equal(origWave, wt0.Wave);
            Assert.False(vm.Session.UndoHistory.CanUndo);
            wt0.CommitWaveHex();
            Assert.Equal((byte)0xF5, wt0.Wave);
            Assert.True(vm.Session.UndoHistory.CanUndo);
        }
        finally
        {
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task DuplicateInstrument_HardRestartToggles_WaveChoices_AndNameBoxEnter_WorkWithUndo()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.Tracker;
            await vm.Tracker.CreateNewStandaloneSongAsync(bpm: 120.0, bars: 2, tsNum: 4);
            Dispatcher.UIThread.RunJobs();

            vm.ActiveWorkspace = Workspace.Synth;
            Dispatcher.UIThread.RunJobs();

            var synthView = win.GetVisualDescendants().OfType<SynthView>().Single();
            Assert.NotNull(synthView.FindControl<Button>("DuplicatePatchBtn"));
            Assert.NotNull(synthView.FindControl<ToggleButton>("HardRestartToggle"));
            Assert.NotNull(synthView.FindControl<ToggleButton>("GateOffToggle"));
            Assert.NotNull(synthView.FindControl<NumericUpDown>("HrTicksUpDown"));
            Assert.NotNull(synthView.FindControl<ToggleButton>("FirstWaveTestGateToggle"));
            Assert.NotNull(synthView.FindControl<ToggleButton>("FirstWaveLegatoToggle"));

            vm.Synth.CreateFreeInstrument();
            var src = vm.Synth.Current!;
            vm.Synth.Attack = 3;
            vm.Synth.PulseWidth = 1024;
            vm.Synth.PulseLfo = 8;
            Dispatcher.UIThread.RunJobs();

            // 1. Plain Duplicate without VariantRule + Undo/Redo
            vm.Session.UndoHistory.Clear();
            vm.Synth.DuplicateSelectedInstrument();
            Dispatcher.UIThread.RunJobs();

            var dup = vm.Synth.Current!;
            Assert.NotEqual(src.Id, dup.Id);
            Assert.Equal($"{src.Name} (Copy)", dup.Name);
            Assert.Null(dup.AutoVariantRule);
            Assert.Null(PreviewAudioService.GetVariantRule(dup.Id));
            Assert.False(vm.Synth.ShowVariantRouting);
            Assert.Equal(src.Ad, dup.Ad);
            Assert.Equal(src.Sr, dup.Sr);
            Assert.Equal(src.GateTimer, dup.GateTimer);
            Assert.Equal(src.FirstWave, dup.FirstWave);
            Assert.True(vm.Session.UndoHistory.CanUndo);

            vm.Session.UndoHistory.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(PreviewAudioService.LastSidInstruments, i => i.Id == dup.Id);
            Assert.Equal(src.Id, vm.Synth.Current!.Id);

            vm.Session.UndoHistory.Redo();
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(PreviewAudioService.LastSidInstruments, i => i.Id == dup.Id);
            Assert.Equal(dup.Id, vm.Synth.Current!.Id);

            // 2. Hard-Restart & FirstWave toggles <-> Expert Register hex bidirectional sync
            vm.Synth.HardRestartEnabled = false;
            Assert.Equal((byte)0x82, vm.Synth.Current!.GateTimer);
            Assert.Equal("0x82", vm.Synth.GateTimerText);

            vm.Synth.GateOffEnabled = false;
            Assert.Equal((byte)0xC2, vm.Synth.Current!.GateTimer);
            Assert.Equal("0xC2", vm.Synth.GateTimerText);

            vm.Synth.HardRestartTicks = 5;
            Assert.Equal((byte)0xC5, vm.Synth.Current!.GateTimer);
            Assert.Equal("0xC5", vm.Synth.GateTimerText);

            vm.Synth.GateTimerText = "0x04";
            vm.Synth.CommitRegisters();
            Assert.True(vm.Synth.HardRestartEnabled);
            Assert.True(vm.Synth.GateOffEnabled);
            Assert.Equal(4, vm.Synth.HardRestartTicks);

            vm.Synth.FirstWaveLegatoNoReset = true;
            Assert.Equal((byte)0xFE, vm.Synth.Current!.FirstWave);
            Assert.Equal("0xFE", vm.Synth.FirstWaveText);
            Assert.False(vm.Synth.FirstWaveTestGate);

            vm.Synth.FirstWaveText = "0x09";
            vm.Synth.CommitRegisters();
            Assert.True(vm.Synth.FirstWaveTestGate);
            Assert.False(vm.Synth.FirstWaveLegatoNoReset);

            // 3. WaveChoices completeness
            var waves = SynthViewModel.WaveChoices.Select(w => w.Wave).ToHashSet();
            foreach (byte expectedWave in new byte[] { 0x00, 0x05, 0x07, 0x0A, 0x0C, 0x13, 0x15, 0x17, 0x35, 0x55, 0xE0, 0xE1, 0xE8, 0xE9 })
                Assert.Contains(expectedWave, waves);

            // 4. NameBox Enter commits rename immediately
            var nameBox = synthView.FindControl<TextBox>("NameBox")!;
            nameBox.Focus();
            nameBox.Text = "Renamed Lead";
            nameBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Renamed Lead", vm.Synth.Current!.Name);
        }
        finally
        {
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task SynthMidiIn_SustainVelocity_RefreshDevices_AndLiveKnobModulation_WorkCleanly()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.Tracker;
            await vm.Tracker.CreateNewStandaloneSongAsync(bpm: 120.0, bars: 2, tsNum: 4);
            Dispatcher.UIThread.RunJobs();

            vm.ActiveWorkspace = Workspace.Synth;
            Dispatcher.UIThread.RunJobs();

            var synthView = win.GetVisualDescendants().OfType<SynthView>().Single();
            Assert.NotNull(synthView.FindControl<ComboBox>("SynthMidiInCombo"));
            Assert.NotNull(synthView.FindControl<Button>("SynthMidiRefreshBtn"));

            // Shared device collection across Synth and Tracker
            Assert.Same(vm.MidiInput.DeviceNames, vm.Synth.MidiInDevices);
            Assert.Same(vm.MidiInput.DeviceNames, vm.Tracker.MidiInDevices);
            vm.Synth.RefreshMidiDevices();
            Assert.NotEmpty(vm.Synth.MidiInDevices);

            // Hot-plug device refresh with real Avalonia TwoWay ComboBox binding preserves selection without disconnecting,
            // follows device index changes by name, and resets safely on unplug or OpenDevice failure
            var fakeDevices = new System.Collections.Generic.List<string> { "KeyStep 37" };
            int openCalls = 0;
            int closeCalls = 0;
            bool allowOpen = true;
            using var hotPlugMidi = new ChipForge.Gui.Services.MidiInputService(
                () => [.. fakeDevices],
                () => "MIDI-In: Off",
                _ => { openCalls++; return allowOpen; },
                () => { closeCalls++; });
            var boundSynth = new SynthViewModel(vm.Session, vm.Preview, vm.Progress, hotPlugMidi);
            var boundCombo = new ComboBox
            {
                ItemsSource = boundSynth.MidiInDevices,
                [!SelectingItemsControl.SelectedIndexProperty] = new Avalonia.Data.ReflectionBinding(nameof(SynthViewModel.MidiInDeviceIndex))
                {
                    Mode = Avalonia.Data.BindingMode.TwoWay
                },
                DataContext = boundSynth
            };
            var hostWin = new Window { Content = boundCombo, Width = 300, Height = 120 };
            try
            {
                hostWin.Show();
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(2, hotPlugMidi.DeviceNames.Count);
                boundCombo.SelectedIndex = 1;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, hotPlugMidi.SelectedDeviceIndex);
                Assert.Equal(1, boundCombo.SelectedIndex);
                Assert.Equal(1, openCalls);

                // Refresh with unchanged list (e.g. locale switch): TwoWay ComboBox Clear/Add must NOT reset or close the open device!
                hotPlugMidi.RefreshDevices();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, hotPlugMidi.SelectedDeviceIndex);
                Assert.Equal(1, boundCombo.SelectedIndex);
                Assert.Equal(1, openCalls);
                Assert.Equal(0, closeCalls);

                // Insert another device ahead of KeyStep 37 -> selection follows KeyStep 37 to index 2
                fakeDevices.Insert(0, "Launchpad Mini");
                hotPlugMidi.RefreshDevices();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(3, hotPlugMidi.DeviceNames.Count);
                Assert.Equal(2, hotPlugMidi.SelectedDeviceIndex);
                Assert.Equal(2, boundCombo.SelectedIndex);

                // Remove KeyStep 37 -> closes and resets to 0
                fakeDevices.Remove("KeyStep 37");
                hotPlugMidi.RefreshDevices();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, hotPlugMidi.SelectedDeviceIndex);
                Assert.Equal(0, boundCombo.SelectedIndex);
                Assert.True(closeCalls >= 1);

                // Failed OpenDevice resets SelectedDeviceIndex and ComboBox back to 0
                allowOpen = false;
                boundCombo.SelectedIndex = 1;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, hotPlugMidi.SelectedDeviceIndex);
                Assert.Equal(0, boundCombo.SelectedIndex);
            }
            finally
            {
                boundSynth.Shutdown();
                hostWin.Close();
                Dispatcher.UIThread.RunJobs();
            }

            // Real MidiInputService.ProcessShortMessage decoding -> sustained NoteOn + velocity -> live PreviewAudioService param update -> NoteOff
            Assert.True(ChipForge.Gui.Services.MidiInputService.TryDecodeShortMessage((48u << 16) | (60u << 8) | 0x90u, out bool decOn, out int decPitch, out int decVel));
            Assert.True(decOn);
            Assert.Equal(60, decPitch);
            Assert.Equal(48, decVel);
            Assert.True(ChipForge.Gui.Services.MidiInputService.TryDecodeShortMessage((0u << 16) | (60u << 8) | 0x90u, out decOn, out decPitch, out decVel));
            Assert.False(decOn);
            Assert.Equal(60, decPitch);

            vm.Synth.CreateFreeInstrument();
            vm.Synth.FilterEnabled = true;
            Dispatcher.UIThread.RunJobs();

            int? heldCallbackPitch = null;
            bool? heldCallbackState = null;
            vm.Synth.MidiHeldNoteChanged += (p, h) => { heldCallbackPitch = p; heldCallbackState = h; };

            vm.MidiInput.ProcessShortMessage((48u << 16) | (60u << 8) | 0x90u);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Synth.HasHeldAuditionNotes);
            Assert.Equal(60, heldCallbackPitch);
            Assert.True(heldCallbackState);

            vm.Synth.Attack = 4;
            vm.Synth.Cutoff = 160;
            vm.Synth.PulseWidth = 0x600;
            vm.Synth.HardRestartEnabled = false;
            vm.Synth.WtSteps[0].WaveHex = "21";
            vm.Synth.WtSteps[0].CommitWaveHex();
            Dispatcher.UIThread.RunJobs();

            var cur = vm.Synth.Current!;
            Assert.Equal((byte)0x40, (byte)(cur.Ad & 0xF0));
            Assert.True((cur.GateTimer & 0x80) != 0);
            var liveGenome = PreviewAudioService.GetInstrumentGenome(cur.Id, cur);
            var liveFilter = PreviewAudioService.GetInstrumentFilter(cur.Id);
            var liveWt = PreviewAudioService.GetInstrumentWavetableSteps(cur);
            Assert.Equal(cur.Ad, liveGenome.Ad);
            Assert.Equal((ushort)0x600, liveGenome.PtInit);
            Assert.Equal((byte)160, liveFilter.FiltCutoff);
            Assert.Equal((byte)0x21, liveWt[0].Wave);
            PreviewAudioService.UpdateLiveAuditionParams(cur, vm.Session.Multispeed);
            Assert.True(vm.Synth.HasHeldAuditionNotes);

            vm.MidiInput.ProcessShortMessage((60u << 8) | 0x80u);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Synth.HasHeldAuditionNotes);
            Assert.Equal(60, heldCallbackPitch);
            Assert.False(heldCallbackState);
        }
        finally
        {
            PreviewAudioService.StopAudition();
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task InstrumentSwitch_ReleasesHeldAuditionNotes_BindStSyncsServiceList_AndDeleteStRow1ShiftsTempoF01()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.Tracker;
            await vm.Tracker.CreateNewStandaloneSongAsync(bpm: 120.0, bars: 2, tsNum: 4);
            Dispatcher.UIThread.RunJobs();

            vm.ActiveWorkspace = Workspace.Synth;
            Dispatcher.UIThread.RunJobs();

            vm.Synth.CreateFreeInstrument();
            var inst1 = vm.Synth.Current!;
            vm.Synth.CreateFreeInstrument();
            var inst2 = vm.Synth.Current!;
            vm.Synth.Select(inst1.Id);
            Dispatcher.UIThread.RunJobs();

            int? lastPitch = null;
            bool? lastHeld = null;
            vm.Synth.MidiHeldNoteChanged += (p, h) => { lastPitch = p; lastHeld = h; };

            // 1. Hold both MIDI and mouse audition notes on inst1, then switch via Select() -> must release all held notes
            vm.MidiInput.ProcessShortMessage((64u << 16) | (60u << 8) | 0x90u);
            vm.Synth.Audition(64, autoReleaseSec: 0.0f);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Synth.HasHeldAuditionNotes);
            Assert.Equal(60, lastPitch);
            Assert.True(lastHeld);

            vm.Synth.Select(inst2.Id);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Synth.HasHeldAuditionNotes);
            Assert.Equal(60, lastPitch);
            Assert.False(lastHeld);

            // Hold MIDI note on inst2, then switch via Selected property -> must also release
            vm.MidiInput.ProcessShortMessage((64u << 16) | (62u << 8) | 0x90u);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Synth.HasHeldAuditionNotes);
            vm.Synth.Selected = vm.Synth.Instruments.First(i => i.Id == inst1.Id);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Synth.HasHeldAuditionNotes);
            Assert.Equal(62, lastPitch);
            Assert.False(lastHeld);

            // 2. BindStRowToCurrent must sync StPtr into LastSidInstruments even when Current is a separate InstrumentDef instance
            vm.Synth.PresetStSwing();
            Dispatcher.UIThread.RunJobs();
            var row1 = vm.Synth.StRows[0];
            Assert.Equal(1, row1.Ptr);

            var serviceCopy = new InstrumentDef
            {
                Id = inst1.Id,
                Name = inst1.Name,
                Ad = inst1.Ad,
                Sr = inst1.Sr,
                FirstWave = inst1.FirstWave,
                GateTimer = inst1.GateTimer,
            };
            int svcIdx = PreviewAudioService.LastSidInstruments.FindIndex(i => i.Id == inst1.Id);
            Assert.True(svcIdx >= 0);
            PreviewAudioService.LastSidInstruments[svcIdx] = serviceCopy;

            vm.Synth.BindStRowToCurrent(row1);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(row1.Ptr, inst1.StPtr);
            Assert.Equal(row1.Ptr, serviceCopy.StPtr);

            // 3. DeleteStRow(row 1) shifts legacy CmdSetTempo F01/F00 funktempo cleanly to Data = 6
            vm.Tracker.SelectCell(row: 0, channel: 0, TrackerSubColumn.FxCmd);
            vm.Tracker.EditFxCommand(Gt2Constants.CmdSetTempo);
            vm.Tracker.EditHexNibble(0);
            vm.Tracker.EditHexNibble(1);
            vm.Session.TrackerOverrides.Add(new TrackerCellOverride
            {
                Channel = 0,
                Row = 1,
                Cmd = Gt2Constants.CmdSetTempo,
                Data = 0x00,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((byte)0x01, vm.Tracker.Snapshot!.ChannelRows[0][0].Data);

            vm.Synth.DeleteStRow(row1);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Gt2Constants.CmdSetTempo, vm.Tracker.Snapshot!.ChannelRows[0][0].Cmd);
            Assert.Equal((byte)6, vm.Tracker.Snapshot!.ChannelRows[0][0].Data);
            var ovRow1 = vm.Session.TrackerOverrides.Single(o => o.Channel == 0 && o.Row == 1);
            Assert.Equal((byte)6, ovRow1.Data);
        }
        finally
        {
            PreviewAudioService.StopAudition();
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
