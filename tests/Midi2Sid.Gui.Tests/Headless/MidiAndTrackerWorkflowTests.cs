using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Midi2Sid.Gui.ViewModels;

namespace Midi2Sid.Gui.Tests.Headless;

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
