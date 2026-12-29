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
            var importInsBtn = synthView.FindControl<MenuItem>("ImportInsBtn");
            var exportInsBtn = synthView.FindControl<MenuItem>("ExportInsBtn");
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

    [AvaloniaFact]
    public async Task DeleteStRow_ShiftsWtblF1ToF4_And_PatternCmd1To4And14_WithUndo()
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
            var instA = vm.Synth.Current!;
            vm.Synth.AddStRow(0x08, 0x04); // Ptr = 1 (deleted target)
            vm.Synth.AddStRow(0x00, 0x18); // Ptr = 2 -> shifts to 1
            vm.Synth.AddStRow(0x84, 0x04); // Ptr = 3 -> shifts to 2
            Dispatcher.UIThread.RunJobs();

            instA.StPtr = 3;
            PreviewAudioService.MarkInstrumentCustomized(instA);
            PreviewAudioService.SetInstrumentWavetableSteps(instA,
            [
                (0x41, 0x00),
                (0xF1, 0x02),
                (0xF2, 0x01),
                (0xF3, 0x03),
                (0xF4, 0x02),
                (0xFF, 0x00),
            ]);
            vm.Synth.Select(instA.Id);
            Dispatcher.UIThread.RunJobs();

            var arr = vm.Session.StandaloneSong!.Arrangement!;
            arr.SetPatternRow(0, 0, new TrackerRow { Note = 0x70, Inst = 1, Cmd = Gt2Constants.CmdPortaUp, Data = 0x02 });
            arr.SetPatternRow(0, 1, new TrackerRow { Note = 0xBD, Inst = 0, Cmd = Gt2Constants.CmdPortaDown, Data = 0x01 });
            arr.SetPatternRow(0, 2, new TrackerRow { Note = 0x72, Inst = 1, Cmd = Gt2Constants.CmdTonePorta, Data = 0x03 });
            arr.SetPatternRow(0, 3, new TrackerRow { Note = 0xBD, Inst = 0, Cmd = Gt2Constants.CmdVibrato, Data = 0x02 });
            arr.SetPatternRow(0, 4, new TrackerRow { Note = 0xBD, Inst = 0, Cmd = Gt2Constants.CmdFunkTempo, Data = 0x03 });

            vm.Session.TrackerOverrides.Add(new TrackerCellOverride
            {
                Channel = 1,
                Row = 0,
                Cmd = Gt2Constants.CmdVibrato,
                Data = 0x03,
            });
            vm.Session.TrackerOverrides.Add(new TrackerCellOverride
            {
                Channel = 2,
                Row = 0,
                Cmd = Gt2Constants.CmdPortaUp,
                Data = 0x01,
            });

            vm.Session.UndoHistory.Clear();
            vm.Synth.DeleteStRow(vm.Synth.StRows[0]);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(2, vm.Synth.Current!.StPtr);
            var wtAfter = PreviewAudioService.GetInstrumentWavetableSteps(instA);
            Assert.Equal((byte)0x01, wtAfter[1].Note); // $F1 02 -> 01
            Assert.Equal((byte)0x00, wtAfter[2].Note); // $F2 01 -> 00
            Assert.Equal((byte)0x02, wtAfter[3].Note); // $F3 03 -> 02
            Assert.Equal((byte)0x01, wtAfter[4].Note); // $F4 02 -> 01

            var patRows = arr.GetPatternRows(0);
            Assert.Equal((byte)0x01, patRows[0].Data);
            Assert.Equal((byte)0x00, patRows[1].Data);
            Assert.Equal((byte)0x02, patRows[2].Data);
            Assert.Equal((byte)0x01, patRows[3].Data);
            Assert.Equal((byte)0x02, patRows[4].Data);

            Assert.Equal((byte)0x02, vm.Session.TrackerOverrides[0].Data);
            Assert.Equal((byte)0x00, vm.Session.TrackerOverrides[1].Data);

            Assert.True(vm.Session.UndoHistory.CanUndo);
            vm.Session.UndoHistory.Undo();
            Dispatcher.UIThread.RunJobs();

            var instAfterUndo = Assert.Single(PreviewAudioService.LastSidInstruments, i => i.Id == instA.Id);
            Assert.Equal(3, instAfterUndo.StPtr);
            var wtUndo = PreviewAudioService.GetInstrumentWavetableSteps(instAfterUndo);
            Assert.Equal((byte)0x02, wtUndo[1].Note);
            Assert.Equal((byte)0x01, wtUndo[2].Note);
            Assert.Equal((byte)0x03, wtUndo[3].Note);
            var patUndo = vm.Session.StandaloneSong!.Arrangement!.GetPatternRows(0);
            Assert.Equal((byte)0x02, patUndo[0].Data);
            Assert.Equal((byte)0x01, patUndo[1].Data);
            Assert.Equal((byte)0x03, patUndo[2].Data);
            Assert.Equal((byte)0x02, patUndo[3].Data);
            Assert.Equal((byte)0x03, patUndo[4].Data);
            Assert.Equal((byte)0x03, vm.Session.TrackerOverrides[0].Data);
            Assert.Equal((byte)0x01, vm.Session.TrackerOverrides[1].Data);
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
    public async Task DeleteStep_PtStep_FtStep_DecrementsLoopIndexWhenDeletingBeforeTarget()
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
            vm.Synth.ApplyPreset((0x41, 0), (0x41, 4), (0x41, 7), (0x41, 12), (0xFF, 3));
            Assert.Equal(3, vm.Synth.LoopIndex);
            Assert.Equal(4, vm.Synth.WtSteps.Count);

            vm.Synth.ApplyPtPreset(3, (0x86, 0x00), (0x08, 0x10), (0x08, 0xF0), (0x10, 0x08));
            Assert.Equal(3, vm.Synth.PtLoopIndex);
            Assert.Equal(4, vm.Synth.PtSteps.Count);

            vm.Synth.ApplyFtPreset(4, (0x90, 0x47), (0x00, 0x60), (0x10, 0x04), (0x10, 0xFC));
            Assert.Equal(4, vm.Synth.FtLoopIndex);
            Assert.Equal(4, vm.Synth.FtSteps.Count);

            vm.Session.UndoHistory.Clear();

            vm.Synth.DeleteStep(vm.Synth.WtSteps[0]); // before loop target (1 < 3)
            Assert.Equal(2, vm.Synth.LoopIndex);
            Assert.Equal(3, vm.Synth.WtSteps.Count);
            Assert.Equal((byte)7, vm.Synth.WtSteps[vm.Synth.LoopIndex - 1].Note);
            vm.Synth.DeleteStep(vm.Synth.WtSteps[2]); // after loop target (3 > 2)
            Assert.Equal(2, vm.Synth.LoopIndex);
            Assert.Equal(2, vm.Synth.WtSteps.Count);

            vm.Synth.DeletePtStep(vm.Synth.PtSteps[0]);
            Assert.Equal(2, vm.Synth.PtLoopIndex);
            Assert.Equal(3, vm.Synth.PtSteps.Count);

            vm.Synth.DeleteFtStep(vm.Synth.FtSteps[1]);
            Assert.Equal(3, vm.Synth.FtLoopIndex);
            Assert.Equal(3, vm.Synth.FtSteps.Count);

            // Undo FT delete -> restores all 4 FT rows and FtLoopIndex == 4
            Assert.True(vm.Session.UndoHistory.CanUndo);
            vm.Session.UndoHistory.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(4, vm.Synth.FtLoopIndex);
            Assert.Equal(4, vm.Synth.FtSteps.Count);
            Assert.Equal((byte)0x00, vm.Synth.FtSteps[1].Left);
            Assert.Equal((byte)0x60, vm.Synth.FtSteps[1].Right);

            // Undo PT delete -> restores all 4 PT rows and PtLoopIndex == 3
            vm.Session.UndoHistory.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, vm.Synth.PtLoopIndex);
            Assert.Equal(4, vm.Synth.PtSteps.Count);
            Assert.Equal((byte)0x86, vm.Synth.PtSteps[0].Left);
            Assert.Equal((byte)0x00, vm.Synth.PtSteps[0].Right);

            // Undo both WT deletes -> restores all 4 WT rows and LoopIndex == 3
            vm.Session.UndoHistory.Undo();
            vm.Session.UndoHistory.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, vm.Synth.LoopIndex);
            Assert.Equal(4, vm.Synth.WtSteps.Count);
            Assert.Equal((byte)0, vm.Synth.WtSteps[0].Note);
            Assert.Equal((byte)12, vm.Synth.WtSteps[3].Note);

            // Redo all 4 deletes -> re-applies deleted rows and decremented loop targets
            for (int i = 0; i < 4; i++)
                vm.Session.UndoHistory.Redo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, vm.Synth.LoopIndex);
            Assert.Equal(2, vm.Synth.WtSteps.Count);
            Assert.Equal((byte)4, vm.Synth.WtSteps[0].Note);
            Assert.Equal((byte)7, vm.Synth.WtSteps[1].Note);
            Assert.Equal(2, vm.Synth.PtLoopIndex);
            Assert.Equal(3, vm.Synth.PtSteps.Count);
            Assert.Equal(3, vm.Synth.FtLoopIndex);
            Assert.Equal(3, vm.Synth.FtSteps.Count);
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
    public void InsImport_NonPulseAndMissingWtbl_DoesNotForcePulseWtbl()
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

            static byte[] BuildRawIns(string name, byte firstWave, byte wtPtr, byte ptPtr)
            {
                using var ms = new MemoryStream();
                using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
                bw.Write("GTI5"u8);
                bw.Write((byte)0x19); // Ad
                bw.Write((byte)0xA6); // Sr
                bw.Write(wtPtr);
                bw.Write(ptPtr);
                bw.Write((byte)0); // FtPtr
                bw.Write((byte)0); // StPtr
                bw.Write((byte)0); // VibDelay
                bw.Write((byte)0x02); // GateTimer
                bw.Write(firstWave);
                Span<byte> nameBuf = stackalloc byte[16];
                nameBuf.Clear();
                Encoding.ASCII.GetBytes(name).AsSpan(0, Math.Min(16, name.Length)).CopyTo(nameBuf);
                bw.Write(nameBuf);
                bw.Write((byte)0); // WT len
                bw.Write((byte)0); // PT len
                bw.Write((byte)0); // FT len
                bw.Write((byte)0); // ST len
                bw.Flush();
                return ms.ToArray();
            }

            string sawPath = Path.Combine(_tempDir, "saw_nowt.ins");
            byte[] sawBytes = BuildRawIns("SawNoWt", firstWave: 0x21, wtPtr: 0, ptPtr: 0);
            File.WriteAllBytes(sawPath, sawBytes);

            var codecEntry = SidFontInsCodec.ImportFromInsBytes(sawBytes, out bool approx, out string? _, chip: "8580");
            Assert.False(approx);
            var codecGenome = codecEntry.Cells[0].Tiers[0].Layers[0].ResolveGenome();
            Assert.Equal((byte)1, codecGenome.WtLen);
            Assert.Equal((ushort)0, codecGenome.PtInit);

            var sawIns = vm.Synth.ImportFromIns(sawPath);
            Assert.NotNull(sawIns);
            Assert.Equal(0, sawIns!.PtPtr);
            Assert.Single(vm.Synth.WtSteps);
            Assert.Equal((byte)0x21, vm.Synth.WtSteps[0].Wave);
            Assert.Empty(vm.Synth.PtSteps);

            string emptyPath = Path.Combine(_tempDir, "empty_nowt.ins");
            byte[] emptyBytes = BuildRawIns("EmptyNoWt", firstWave: 0x09, wtPtr: 0, ptPtr: 0);
            File.WriteAllBytes(emptyPath, emptyBytes);

            var emptyIns = vm.Synth.ImportFromIns(emptyPath);
            Assert.NotNull(emptyIns);
            Assert.Equal(0, emptyIns!.WtPtr);
            Assert.Equal(0, emptyIns.PtPtr);
            Assert.Empty(vm.Synth.WtSteps);
            Assert.Empty(vm.Synth.PtSteps);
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
    public async Task SavedPatchEntry_PreservesNonVibratoStPtrAndBaseProg_And_SynthViewExposesBankButtons()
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
            var ioBtn = synthView.FindControl<Button>("SynthIoBtn")!;
            ioBtn.Flyout!.ShowAt(ioBtn);
            Dispatcher.UIThread.RunJobs();

            var importBankBtn = synthView.FindControl<MenuItem>("ImportBankBtn");
            var exportBankBtn = synthView.FindControl<MenuItem>("ExportBankBtn");
            Assert.NotNull(importBankBtn);
            Assert.True(importBankBtn!.IsVisible);
            Assert.True(importBankBtn.IsEnabled);
            Assert.NotNull(importBankBtn.Command);
            Assert.NotNull(exportBankBtn);
            Assert.True(exportBankBtn!.IsVisible);
            Assert.True(exportBankBtn.IsEnabled);
            Assert.NotNull(exportBankBtn.Command);
            ioBtn.Flyout.Hide();
            Dispatcher.UIThread.RunJobs();

            vm.Synth.CreateFreeInstrument();
            var swingInst = vm.Synth.Current!;
            swingInst.Name = "SwingLead";
            swingInst.BaseProg = 81;
            vm.Synth.PresetStSwing(); // (0x08, 0x04) at Ptr = 1
            Dispatcher.UIThread.RunJobs();
            vm.Synth.BindStRowToCurrent(vm.Synth.StRows[0]);
            Assert.Equal(1, swingInst.StPtr);

            string bankPath = Path.Combine(_tempDir, "swing_bank.chipforge-bank.json");
            vm.Synth.ExportInstrumentBank(bankPath);
            Assert.True(File.Exists(bankPath));

            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            PreviewAudioService.SetCustomSpeedTable([]);
            vm.Synth.RefreshInstruments();
            Dispatcher.UIThread.RunJobs();

            int added = vm.Synth.ImportInstrumentBank(bankPath);
            Dispatcher.UIThread.RunJobs();
            Assert.True(added >= 1);

            var rt = Assert.Single(PreviewAudioService.LastSidInstruments, i => i.Name == "SwingLead");
            Assert.Equal(81, rt.BaseProg);
            Assert.True(rt.StPtr >= 1);
            var stAfter = PreviewAudioService.GetCustomSpeedTable();
            Assert.Equal((byte)0x08, stAfter[rt.StPtr - 1].L);
            Assert.Equal((byte)0x04, stAfter[rt.StPtr - 1].R);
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
    public async Task DuplicateInstrument_ClonesSubLayersIndependently_And_NotifiesOn63Cap()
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

            var primary = PreviewAudioService.CreateCustomInstrument("ComboRoot");
            var sub1 = PreviewAudioService.CreateCustomInstrument("ComboSub1");
            var sub2 = PreviewAudioService.CreateCustomInstrument("ComboSub2");
            Assert.NotNull(primary);
            Assert.NotNull(sub1);
            Assert.NotNull(sub2);
            sub1!.Ad = 0x33;
            PreviewAudioService.MarkInstrumentCustomized(sub1);
            sub2!.Sr = 0x77;
            PreviewAudioService.MarkInstrumentCustomized(sub2);

            primary!.DualLayerInstId = sub1.Id;
            primary.ExtraLayers =
            [
                new ExtraVoiceLayerSpec(sub1.Id, false),
                new ExtraVoiceLayerSpec(sub2.Id, true),
            ];
            PreviewAudioService.MarkInstrumentCustomized(primary);
            vm.Synth.RefreshInstruments();
            vm.Synth.Select(primary.Id);
            Dispatcher.UIThread.RunJobs();

            vm.Synth.DuplicateSelectedInstrument();
            Dispatcher.UIThread.RunJobs();

            var dup = vm.Synth.Current!;
            Assert.NotEqual(primary.Id, dup.Id);
            Assert.NotNull(dup.ExtraLayers);
            Assert.Equal(2, dup.ExtraLayers!.Count);
            Assert.NotEqual(sub1.Id, dup.DualLayerInstId);
            Assert.Equal(dup.DualLayerInstId, dup.ExtraLayers[0].InstId);
            Assert.NotEqual(sub2.Id, dup.ExtraLayers[1].InstId);

            var dupSub1 = Assert.Single(PreviewAudioService.LastSidInstruments, i => i.Id == dup.ExtraLayers[0].InstId);
            var dupSub2 = Assert.Single(PreviewAudioService.LastSidInstruments, i => i.Id == dup.ExtraLayers[1].InstId);
            Assert.Equal((byte)0x33, dupSub1.Ad);
            Assert.Equal((byte)0x77, dupSub2.Sr);

            // Fill up to 63 instruments, then verify cap status notice fires cleanly.
            while (PreviewAudioService.LastSidInstruments.Count < Gt2Constants.MaxInstruments)
                PreviewAudioService.CreateCustomInstrument($"Pad{PreviewAudioService.LastSidInstruments.Count + 1}");

            vm.Synth.RefreshInstruments();
            vm.Synth.Select(primary.Id);
            Dispatcher.UIThread.RunJobs();

            string? capNotice = null;
            vm.Session.StatusNoticeRequested += msg => capNotice = msg;

            vm.Synth.DuplicateSelectedInstrument();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(Gt2Constants.MaxInstruments, PreviewAudioService.LastSidInstruments.Count);
            Assert.False(string.IsNullOrWhiteSpace(capNotice));
            Assert.Contains("63", capNotice!);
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
