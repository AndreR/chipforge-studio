using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using ChipForge.Gui.ViewModels;
using ChipForge.Gui.Views;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class PatchBankAndInsIoTests : IDisposable
{
    private readonly string _tempDir;

    public PatchBankAndInsIoTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_BankInsIo_{Guid.NewGuid():N}");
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
    public async Task InstrumentBank_ExportImportRoundtrip_PreservesPulseFilterVibratoAndWtSteps()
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
            vm.Synth.InstName = "LeadFull";
            vm.Synth.CommitName();
            vm.Synth.Attack = 2;
            vm.Synth.Decay = 10;
            vm.Synth.Sustain = 11;
            vm.Synth.Release = 5;
            vm.Synth.FirstWaveText = "0x49";
            vm.Synth.GateTimerText = "0x03";
            vm.Synth.CommitRegisters();
            vm.Synth.PulseWidth = 1312;
            vm.Synth.PulseLfo = 10;
            vm.Synth.FilterEnabled = true;
            vm.Synth.FilterLp = false;
            vm.Synth.FilterBp = true;
            vm.Synth.FilterHp = false;
            vm.Synth.Cutoff = 110;
            vm.Synth.Resonance = 9;
            vm.Synth.VibratoEnabled = true;
            vm.Synth.VibratoDelay = 16;
            vm.Synth.VibratoDepth = 4; // VibShift = 4
            vm.Synth.PresetMajor();

            // Also add an instrument with explicit raw PtRows and FtRows to verify table-row fidelity.
            var rawInst = PreviewAudioService.ImportInstrumentPatch(
                name: "ComplexTbl",
                ad: 0x1B,
                sr: 0xC4,
                gateTimer: 0x02,
                firstWave: 0x49,
                vibDelay: 0x0E,
                wtSteps: [new SidFontWtRow(0x41, 0x00), new SidFontWtRow(0x41, 0x0C), new SidFontWtRow(0xFF, 0x01)],
                genome: new SidFontGenomeData
                {
                    Ad = 0x1B,
                    Sr = 0xC4,
                    GateTimer = 0x02,
                    FirstWave = 0x49,
                    HasVib = 1,
                    VibDelay = 0x0E,
                    VibCmp = 6,
                    VibShift = 3,
                    WtLoop = 0,
                    WtRows = [new SidFontWtRow(0x41, 0x00), new SidFontWtRow(0x41, 0x0C)],
                    PtInit = 0x0600,
                    PtLoop = 1,
                    PtRows =
                    [
                        new SidFontWtRow(0x86, 0x00),
                        new SidFontWtRow(0x08, 0x10),
                        new SidFontWtRow(0x08, 0xF0),
                    ],
                },
                filter: new SidFontFilterData
                {
                    Enabled = 1,
                    Mode = Gt2Constants.FilterHp,
                    Cutoff = 0x70,
                    Res = 11,
                    VoiceMask = 0x07,
                    FtLoop = 2,
                    FtRows =
                    [
                        new SidFontWtRow(0xC0, 0xB7),
                        new SidFontWtRow(0x00, 0x70),
                        new SidFontWtRow(0x04, 0x06),
                        new SidFontWtRow(0x04, 0xFA),
                    ],
                });
            Assert.NotNull(rawInst);

            string bankPath = Path.Combine(_tempDir, "full_bank.chipforge-bank.json");
            vm.Tracker.ExportInstrumentBank(bankPath);
            Assert.True(File.Exists(bankPath));

            int expectedCount = PreviewAudioService.LastSidInstruments.Count;

            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            Assert.Empty(PreviewAudioService.LastSidInstruments);

            int imported = vm.Tracker.ImportInstrumentBank(bankPath);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(expectedCount, imported);
            Assert.Equal(expectedCount, PreviewAudioService.LastSidInstruments.Count);

            var rtLead = Assert.Single(PreviewAudioService.LastSidInstruments, i => i.Name == "LeadFull");
            Assert.Equal((byte)0x2A, rtLead.Ad);
            Assert.Equal((byte)0xB5, rtLead.Sr);
            Assert.Equal((byte)0x03, rtLead.GateTimer);
            Assert.Equal((byte)0x49, rtLead.FirstWave);
            Assert.Equal((byte)16, rtLead.VibDelay);
            Assert.True(rtLead.PtPtr > 0);
            Assert.True(rtLead.FtPtr > 0);
            Assert.True(rtLead.StPtr > 0);

            var leadSnap = PreviewAudioService.ExportInstrumentPatch(rtLead);
            Assert.Equal(4, leadSnap.Wavetable.Count);
            Assert.Equal(new SidFontWtRow(0x41, 0x00), leadSnap.Wavetable[0]);
            Assert.Equal(new SidFontWtRow(0x41, 0x04), leadSnap.Wavetable[1]);
            Assert.Equal(new SidFontWtRow(0x41, 0x07), leadSnap.Wavetable[2]);
            Assert.Equal(new SidFontWtRow(0xFF, 0x01), leadSnap.Wavetable[3]);
            Assert.Equal((ushort)1312, leadSnap.Genome.PtInit);
            Assert.Equal((byte)10, leadSnap.Genome.PtLfoSpeed);
            Assert.Equal((byte)24, leadSnap.Genome.PtLfoTicks);
            Assert.Equal((byte)1, leadSnap.Genome.HasVib);
            Assert.Equal((byte)16, leadSnap.Genome.VibDelay);
            Assert.Equal((byte)4, leadSnap.Genome.VibShift);
            Assert.Equal((byte)1, leadSnap.Filter.Enabled);
            Assert.Equal(Gt2Constants.FilterBp, leadSnap.Filter.Mode);
            Assert.Equal((byte)110, leadSnap.Filter.Cutoff);
            Assert.Equal((byte)9, leadSnap.Filter.Res);

            var rtComplex = Assert.Single(PreviewAudioService.LastSidInstruments, i => i.Name == "ComplexTbl");
            var complexSnap = PreviewAudioService.ExportInstrumentPatch(rtComplex);
            Assert.NotNull(complexSnap.Genome.PtRows);
            Assert.Equal(3, complexSnap.Genome.PtRows!.Count);
            Assert.Equal((sbyte)1, complexSnap.Genome.PtLoop);
            Assert.NotNull(complexSnap.Filter.FtRows);
            Assert.Equal(4, complexSnap.Filter.FtRows!.Count);
            Assert.Equal((sbyte)2, complexSnap.Filter.FtLoop);
            Assert.Equal((byte)6, complexSnap.Genome.VibCmp);
            Assert.Equal((byte)3, complexSnap.Genome.VibShift);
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
    public void SynthView_InsExportImportRoundtrip_WorksAndPreservesSoundDesign()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.Synth;
            Dispatcher.UIThread.RunJobs();

            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            vm.Synth.RefreshInstruments();
            Dispatcher.UIThread.RunJobs();

            var synthView = win.GetVisualDescendants().OfType<SynthView>().Single();
            var importInsBtn = synthView.FindControl<Button>("ImportInsBtn");
            var exportInsBtn = synthView.FindControl<Button>("ExportInsBtn");
            Assert.NotNull(importInsBtn);
            Assert.NotNull(exportInsBtn);
            Assert.True(vm.Synth.CanImportIns);
            Assert.False(vm.Synth.CanExportSelectedToIns);

            vm.Synth.CreateFreeInstrument();
            vm.Synth.InstName = "Acid Ins Test";
            vm.Synth.CommitName();
            vm.Synth.Attack = 1;
            vm.Synth.Decay = 9;
            vm.Synth.Sustain = 12;
            vm.Synth.Release = 8;
            vm.Synth.FirstWaveText = "0x49";
            vm.Synth.GateTimerText = "0x02";
            vm.Synth.CommitRegisters();
            vm.Synth.PulseWidth = 1024;
            vm.Synth.PulseLfo = 12;
            vm.Synth.FilterEnabled = true;
            vm.Synth.FilterLp = true;
            vm.Synth.FilterBp = false;
            vm.Synth.FilterHp = false;
            vm.Synth.Cutoff = 96;
            vm.Synth.Resonance = 9;
            vm.Synth.VibratoEnabled = true;
            vm.Synth.VibratoDelay = 18;
            vm.Synth.VibratoDepth = 4;
            vm.Synth.PresetMajor();
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.Synth.CanExportSelectedToIns);

            string insPath = Path.Combine(_tempDir, "acid_test.ins");
            vm.Synth.ExportSelectedToIns(insPath);
            Assert.True(File.Exists(insPath));
            byte[] raw = File.ReadAllBytes(insPath);
            Assert.Equal("GTI5", Encoding.ASCII.GetString(raw, 0, 4));

            // Clear instruments, then import back from .ins into an empty bank
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            vm.Synth.RefreshInstruments();
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(vm.Synth.Instruments);

            var imported = vm.Synth.ImportFromIns(insPath);
            Dispatcher.UIThread.RunJobs();

            Assert.NotNull(imported);
            Assert.Equal("Acid Ins Test", imported!.Name);
            Assert.Equal(imported.Id, vm.Synth.Selected?.Id);
            Assert.Equal(0, vm.Synth.WorkspaceModeIndex);
            Assert.True(vm.Synth.CanExportSelectedToIns);

            Assert.Equal(1, vm.Synth.Attack);
            Assert.Equal(9, vm.Synth.Decay);
            Assert.Equal(12, vm.Synth.Sustain);
            Assert.Equal(8, vm.Synth.Release);
            Assert.Equal("0x49", vm.Synth.FirstWaveText);
            Assert.Equal("0x02", vm.Synth.GateTimerText);
            Assert.Equal(1024, vm.Synth.PulseWidth);
            Assert.Equal(12, vm.Synth.PulseLfo);
            Assert.True(vm.Synth.FilterEnabled);
            Assert.True(vm.Synth.FilterLp);
            Assert.False(vm.Synth.FilterBp);
            Assert.False(vm.Synth.FilterHp);
            Assert.Equal(96, vm.Synth.Cutoff);
            Assert.Equal(9, vm.Synth.Resonance);
            Assert.True(vm.Synth.VibratoEnabled);
            Assert.Equal(18, vm.Synth.VibratoDelay);
            Assert.Equal(4, vm.Synth.VibratoDepth);
            Assert.Equal(3, vm.Synth.WtSteps.Count);
            Assert.Equal((byte)0x41, vm.Synth.WtSteps[0].Wave);
            Assert.Equal((byte)0, vm.Synth.WtSteps[0].Note);
            Assert.Equal((byte)0x41, vm.Synth.WtSteps[1].Wave);
            Assert.Equal((byte)4, vm.Synth.WtSteps[1].Note);
            Assert.Equal((byte)0x41, vm.Synth.WtSteps[2].Wave);
            Assert.Equal((byte)7, vm.Synth.WtSteps[2].Note);
            Assert.Equal(1, vm.Synth.LoopIndex);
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
}
