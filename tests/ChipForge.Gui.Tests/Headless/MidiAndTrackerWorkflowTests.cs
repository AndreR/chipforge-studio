using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using ChipForge.Core;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Tests.Headless;

public sealed class MidiAndTrackerWorkflowTests : IDisposable
{
    private readonly string _tempDir;

    public MidiAndTrackerWorkflowTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Midi2Sid_GuiTests_{Guid.NewGuid():N}");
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
    public async Task LoadMidi_PopulatesTracksAndArrangement_AndTrackerSnapshotWorkflow()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "test_c_major.mid");
        File.WriteAllBytes(midiPath, BuildSmfType0CMajorArp());

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.Session.SetMidiInput(midiPath);
            await vm.Session.RegenerateDefaultPlanAsync(markEdited: false);
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.Session.HasMidi);
            Assert.True(vm.Tracks.HasTracks);
            Assert.NotEmpty(vm.Tracks.Tracks);
            Assert.Equal(4, vm.Tracks.Tracks[0].Summary.NoteCount);
            Assert.True(vm.Arrangement.HasPlan);
            Assert.NotEmpty(vm.Arrangement.Strophes);

            vm.ActiveWorkspace = Workspace.Tracker;
            await vm.Tracker.EnsureSnapshotAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.Tracker.HasSnapshot);
            Assert.NotNull(vm.Tracker.Snapshot);

            // Toggle all requested Tracker UI states cleanly
            vm.Tracker.IsWideMode = !vm.Tracker.IsWideMode;
            vm.Tracker.HexRowNumbers = !vm.Tracker.HexRowNumbers;
            vm.Tracker.ShowBudgetBar = !vm.Tracker.ShowBudgetBar;
            vm.Tracker.ShowOrderMatrix = !vm.Tracker.ShowOrderMatrix;
            vm.Tracker.ShowInstrumentDock = !vm.Tracker.ShowInstrumentDock;
            vm.Tracker.ShowDrumSequencer = !vm.Tracker.ShowDrumSequencer;
            vm.Tracker.OpenCommandPalette();
            Assert.True(vm.Tracker.IsCommandPaletteOpen);
            vm.Tracker.CloseCommandPalette();
            Assert.False(vm.Tracker.IsCommandPaletteOpen);
            vm.Tracker.ToggleShortcutsHelp();
            Assert.True(vm.Tracker.IsShortcutsHelpOpen);
            vm.Tracker.ToggleShortcutsHelp();
            Assert.False(vm.Tracker.IsShortcutsHelpOpen);

            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(win.CaptureRenderedFrame());
        }
        finally
        {
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task StandaloneSong_CreatesTrackerSnapshotCleanly()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.Tracker;
            vm.Session.StartNewStandaloneSong(bpm: 125.0, bars: 4, tsNum: 4, tsDen: 4, rowsPerBeat: 4);
            await vm.Tracker.EnsureSnapshotAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.Session.IsStandaloneMode);
            Assert.True(vm.Tracker.HasSnapshot);
            Assert.NotNull(vm.Tracker.Snapshot);
            Assert.NotNull(win.CaptureRenderedFrame());
        }
        finally
        {
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task TrackerEdit_UndoRedo_BypassAndReset_UpdatesUnsavedChangesCleanly()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            Assert.False(vm.Session.HasUnsavedChanges);

            vm.ActiveWorkspace = Workspace.Tracker;
            await vm.Tracker.CreateNewStandaloneSongAsync(bpm: 120.0, bars: 4, tsNum: 4);
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.Tracker.HasSnapshot);
            Assert.False(vm.Tracker.HasOverrides);

            vm.Tracker.IsEditMode = true;
            vm.Tracker.SelectCell(row: 0, channel: 0, TrackerSubColumn.Note);
            byte targetNote = (byte)(Gt2Constants.NoteMin + 36); // C4
            vm.Tracker.EditSetNote(targetNote, applyCurrentInst: true);
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.Tracker.HasOverrides);
            Assert.True(vm.Session.HasUnsavedChanges);
            Assert.True(vm.Tracker.CanUndo);
            Assert.Equal(targetNote, vm.Tracker.Snapshot!.ChannelRows[0][0].Note);

            vm.Tracker.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Tracker.HasOverrides);
            Assert.True(vm.Tracker.CanRedo);

            vm.Tracker.Redo();
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Tracker.HasOverrides);
            Assert.True(vm.Tracker.CanUndo);

            vm.Tracker.BypassEdits = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Tracker.BypassEdits);
            Assert.True(vm.Session.BypassTrackerEdits);

            vm.Tracker.BypassEdits = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Tracker.BypassEdits);
            Assert.False(vm.Session.BypassTrackerEdits);

            vm.Tracker.ResetAllOverrides();
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Tracker.HasOverrides);
            Assert.Empty(vm.Session.TrackerOverrides);
        }
        finally
        {
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task ImportMultiSubtuneSng_PopulatesSnapshotAndSwitchesSubtune()
    {
        using var _ = new SettingsBackupScope();
        string sngPath = Path.Combine(_tempDir, "multi_subtune.sng");
        File.WriteAllBytes(sngPath, BuildMultiSubtuneSng());

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.Tracker;
            await vm.Tracker.ImportSngFileAsync(sngPath);
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.Tracker.HasSnapshot);
            Assert.NotNull(vm.Tracker.Snapshot);
            Assert.Equal(2, vm.Tracker.SubtuneNames.Count);
            Assert.Equal(0, vm.Session.ActiveSubtuneIndex);

            vm.Tracker.SelectedSubtuneIndex = 1;
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                if (vm.Session.ActiveSubtuneIndex == 1 && !vm.Preview.IsRendering && vm.Tracker.HasSnapshot)
                    break;
                await Task.Delay(20);
            }

            Assert.Equal(1, vm.Session.ActiveSubtuneIndex);
            Assert.Equal(1, vm.Tracker.SelectedSubtuneIndex);
            Assert.True(vm.Tracker.HasSnapshot);
            Assert.NotNull(vm.Tracker.Snapshot);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 52), vm.Tracker.Snapshot!.ChannelRows[0][0].Note);
        }
        finally
        {
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void ProjectFile_SaveAndLoadRoundtripsSettingsAndClearsDirty()
    {
        using var _ = new SettingsBackupScope();
        string projPath = Path.Combine(_tempDir, "test_project.m2sproj");

        var win1 = new MainWindow();
        try
        {
            win1.Show();
            Dispatcher.UIThread.RunJobs();

            var s1 = win1.ViewModel.Session;
            s1.StartNewStandaloneSong(bpm: 132.0, bars: 8, tsNum: 3, tsDen: 4, rowsPerBeat: 4);
            s1.NumSidsIndex = 1; // 2 SIDs
            s1.Multispeed = 2;
            s1.StrophesIndex = 3;
            s1.AccompanyModeIndex = 1; // On
            s1.StrophePlan.Add(new StrophePlanEntry
            {
                StropheIndex = 1,
                LeadOctaveShift = 1,
                LeadDynamicsScale = 0.85,
            });
            s1.MarkArrangementEdited();
            s1.TrackerOverrides.Add(new TrackerCellOverride
            {
                Channel = 0,
                Row = 2,
                Note = (byte)(Gt2Constants.NoteMin + 40),
                Inst = 1,
            });

            Assert.Equal(2, s1.NumSids);
            Assert.Equal(2, s1.Multispeed);
            s1.SaveProject(projPath);
            Assert.True(File.Exists(projPath));
        }
        finally
        {
            win1.ViewModel.Session.ClearDirty();
            win1.Close();
            Dispatcher.UIThread.RunJobs();
        }

        var s2 = new ChipForge.Gui.State.ProjectSession();
        try
        {
            var arr2 = new ArrangementViewModel(s2);
            s2.LoadProject(projPath);
            s2.ClearDirty();

            Assert.False(s2.HasUnsavedChanges);
            Assert.Equal(3, s2.StrophesValue);
            Assert.Equal(1, s2.AccompanyModeIndex);
            Assert.True(s2.IsStandaloneMode);
            Assert.NotNull(s2.StandaloneSong);
            Assert.Equal(132.0, s2.StandaloneSong!.Bpm);
            Assert.Equal(8, s2.StandaloneSong.Bars);
            Assert.Equal(3, s2.StandaloneSong.TsNum);
            Assert.Single(s2.StrophePlan);
            Assert.Equal(1, s2.StrophePlan[0].LeadOctaveShift);
            Assert.Single(s2.TrackerOverrides);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 40), s2.TrackerOverrides[0].Note);
            Assert.True(arr2.HasPlan);
        }
        finally
        {
            s2.Shutdown();
        }
    }

    [AvaloniaFact]
    public async Task TrackerToSynthJump_EditsAdsrFilterAndWavetableCleanly()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.Tracker;
            await vm.Tracker.CreateNewStandaloneSongAsync(bpm: 120.0, bars: 4, tsNum: 4);
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.Tracker.HasSnapshot);
            vm.Tracker.OpenInstrumentInSynth(1);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(Workspace.Synth, vm.ActiveWorkspace);
            Assert.True(vm.CanReturnToTracker);
            Assert.NotNull(vm.Synth.Current);
            Assert.Equal(1, vm.Synth.Current!.Id);

            // Modify ADSR
            vm.Synth.Attack = 3;
            vm.Synth.Decay = 7;
            vm.Synth.Sustain = 11;
            vm.Synth.Release = 5;

            // Modify Filter
            vm.Synth.FilterEnabled = true;
            vm.Synth.FilterModeIndex = 1; // Bandpass
            vm.Synth.Cutoff = 160;
            vm.Synth.Resonance = 9;

            // Modify Wavetable step & add step
            int stepsBefore = vm.Synth.WtSteps.Count;
            vm.Synth.AddStep();
            Assert.Equal(stepsBefore + 1, vm.Synth.WtSteps.Count);
            int pulseWaveIdx = vm.Synth.WtSteps[^1].WaveChoices.FindIndex(w => w.Wave == 0x41);
            Assert.True(pulseWaveIdx >= 0);
            vm.Synth.WtSteps[^1].WaveIndex = pulseWaveIdx;
            Dispatcher.UIThread.RunJobs();

            var liveIns = PreviewAudioService.LastSidInstruments.Single(i => i.Id == 1);
            Assert.Equal(0x37, liveIns.Ad);
            Assert.Equal(0xB5, liveIns.Sr);
            Assert.True(liveIns.FtPtr > 0);

            var liveFilter = PreviewAudioService.GetInstrumentFilter(1);
            Assert.Equal((byte)1, liveFilter.FiltEnabled);
            Assert.Equal(Gt2Constants.FilterBp, liveFilter.FiltMode);
            Assert.Equal((byte)160, liveFilter.FiltCutoff);
            Assert.Equal((byte)9, liveFilter.FiltRes);

            var liveWt = PreviewAudioService.GetInstrumentWavetableSteps(liveIns);
            Assert.Contains(liveWt, s => s.Wave == 0x41);

            vm.ReturnToTracker();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Workspace.Tracker, vm.ActiveWorkspace);
            Assert.False(vm.CanReturnToTracker);
        }
        finally
        {
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static byte[] BuildMultiSubtuneSng()
    {
        var tables = new SongTables();
        tables.WtL.Add(0x41);
        tables.WtR.Add(0x00);
        tables.WtL.Add(0xFF);
        tables.WtR.Add(0x00);

        var instruments = new List<InstrumentDef>
        {
            new()
            {
                Id = 1,
                Name = "Test Lead",
                Ad = 0x19,
                Sr = 0xA4,
                WtPtr = 1,
                GateTimer = 2,
                FirstWave = 0x09,
            },
        };

        var pat0 = new TrackerRow[16];
        var pat1 = new TrackerRow[16];
        Array.Fill(pat0, TrackerRow.Empty);
        Array.Fill(pat1, TrackerRow.Empty);
        pat0[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1 };
        pat1[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 52), Inst = 1 };

        IReadOnlyList<IReadOnlyList<TrackerRow>> patterns = [pat0, pat1];
        IReadOnlyList<byte[]> sub0Orders = [[0x00, 0xFF, 0x00], [0x00, 0xFF, 0x00], [0x00, 0xFF, 0x00]];
        IReadOnlyList<byte[]> sub1Orders = [[0x01, 0xFF, 0x00], [0x01, 0xFF, 0x00], [0x01, 0xFF, 0x00]];

        return DualSid.SerializeMultiSubtuneSng(
            "Test MultiSub",
            "GuiTests",
            "2026",
            instruments,
            patterns,
            [sub0Orders, sub1Orders],
            tables,
            numSids: 1,
            sidModel: "8580",
            multispeed: 1);
    }

    /// <summary>Builds a minimal valid SMF Type 0 file (1 track, 480 PPQ, 120 BPM, C4-E4-G4-C5).</summary>
    private static byte[] BuildSmfType0CMajorArp()
    {
        var track = new List<byte>
        {
            0x00, 0xFF, 0x58, 0x04, 0x04, 0x02, 0x18, 0x08, // 4/4 time signature
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,       // 120 BPM (500,000 us/quarter)
            0x00, 0xC0, 0x00,                                // Program 0 (Acoustic Grand Piano)
        };

        byte[] notes = [60, 64, 67, 72]; // C4, E4, G4, C5
        foreach (byte note in notes)
        {
            track.AddRange([0x00, 0x90, note, 0x64]);       // Note On, delta 0, vel 100
            track.AddRange([0x83, 0x60, 0x80, note, 0x40]); // Note Off after 480 ticks (VLQ 0x83 0x60)
        }

        track.AddRange([0x00, 0xFF, 0x2F, 0x00]);           // End of Track

        var midi = new List<byte>();
        midi.AddRange(Encoding.ASCII.GetBytes("MThd"));
        midi.AddRange([0x00, 0x00, 0x00, 0x06]); // Header length = 6
        midi.AddRange([0x00, 0x00]);             // Format 0
        midi.AddRange([0x00, 0x01]);             // 1 track
        midi.AddRange([0x01, 0xE0]);             // Division = 480

        midi.AddRange(Encoding.ASCII.GetBytes("MTrk"));
        int len = track.Count;
        midi.Add((byte)((len >> 24) & 0xFF));
        midi.Add((byte)((len >> 16) & 0xFF));
        midi.Add((byte)((len >> 8) & 0xFF));
        midi.Add((byte)(len & 0xFF));
        midi.AddRange(track);

        return midi.ToArray();
    }
}
