using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using ChipForge.Gui.Controls;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class ArrangementAndTimelineTests : IDisposable
{
    private readonly string _tempDir;

    public ArrangementAndTimelineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Midi2Sid_ArrTimelineTests_{Guid.NewGuid():N}");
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
    public async Task ArrangementStrophesAndSlots_AndTimelineBarOverrides_WorkCleanly()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "arr_test.mid");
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

            Assert.True(vm.Arrangement.HasPlan);
            int initialCount = vm.Arrangement.Strophes.Count;
            Assert.True(initialCount >= 1);

            vm.ActiveWorkspace = Workspace.Arrangement;
            Dispatcher.UIThread.RunJobs();

            // Add & Duplicate strophe
            vm.Arrangement.AddStrophe();
            Assert.Equal(initialCount + 1, vm.Arrangement.Strophes.Count);

            vm.Arrangement.DuplicateSelectedStrophe();
            Assert.Equal(initialCount + 2, vm.Arrangement.Strophes.Count);
            Assert.NotNull(vm.Arrangement.Selected);

            // Move left and right
            var movingEntry = vm.Arrangement.Selected!.Entry;
            int posBeforeMove = vm.Arrangement.Selected.Position;
            Assert.True(posBeforeMove > 0);

            vm.Arrangement.MoveSelectedStrophe(-1);
            Assert.Equal(posBeforeMove - 1, vm.Arrangement.Selected!.Position);
            Assert.Same(movingEntry, vm.Arrangement.Selected.Entry);

            vm.Arrangement.MoveSelectedStrophe(+1);
            Assert.Equal(posBeforeMove, vm.Arrangement.Selected!.Position);
            Assert.Same(movingEntry, vm.Arrangement.Selected.Entry);

            // Delete strophe
            vm.Arrangement.DeleteSelectedStrophe();
            Assert.Equal(initialCount + 1, vm.Arrangement.Strophes.Count);

            // Add & mute accompaniment slot
            int slotsBefore = vm.Arrangement.Slots.Count;
            vm.Arrangement.AddSlot();
            Assert.Equal(slotsBefore + 1, vm.Arrangement.Slots.Count);
            var addedSlot = vm.Arrangement.Slots[^1];
            addedSlot.IsMuted = true;
            Assert.True(addedSlot.IsMuted);

            // Timeline bar overrides & reset
            vm.ActiveWorkspace = Workspace.Timeline;
            vm.Timeline.Rebuild();
            Dispatcher.UIThread.RunJobs();

            Assert.NotEmpty(vm.Timeline.Lanes);
            vm.Timeline.Select(new PlaylistSelection(LaneIndex: 0, StropheIndex: 0, StartBar: 1, EndBar: 1));
            vm.Timeline.SetBarMuted(laneIdx: 0, stropheIdx: 0, bar1Based: 1, muted: true);
            vm.Timeline.ClipOctaveIndex = 4; // +1 Oct override
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.Timeline.HasSelectionOverrides);
            Assert.True(vm.Timeline.GetCellState(0, 0, 1).HasOverride);

            vm.Timeline.ResetSelectedBars();
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.Timeline.HasSelectionOverrides);
            Assert.False(vm.Timeline.GetCellState(0, 0, 1).HasOverride);
        }
        finally
        {
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static byte[] BuildSmfType0CMajorArp()
    {
        var track = new List<byte>
        {
            0x00, 0xFF, 0x58, 0x04, 0x04, 0x02, 0x18, 0x08,
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,
            0x00, 0xC0, 0x00,
        };

        byte[] notes = [60, 64, 67, 72];
        foreach (byte note in notes)
        {
            track.AddRange([0x00, 0x90, note, 0x64]);
            track.AddRange([0x83, 0x60, 0x80, note, 0x40]);
        }
        track.AddRange([0x00, 0xFF, 0x2F, 0x00]);

        var midi = new List<byte>();
        midi.AddRange(Encoding.ASCII.GetBytes("MThd"));
        midi.AddRange([0x00, 0x00, 0x00, 0x06, 0x00, 0x00, 0x00, 0x01, 0x01, 0xE0]);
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
