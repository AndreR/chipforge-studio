using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ChipForge.Core;
using ChipForge.Gui.Controls;
using ChipForge.Gui.ViewModels;
using ChipForge.Gui.Views;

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

    [AvaloniaFact]
    public async Task Tracker_TrailingPaddedRowEdit_AutoExtendsOrderList_AndBlocksAtPatternCapWithNotice()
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

            // Shorten Ch1 to 1 slot (16 rows) while Ch0/Ch2 remain 2 slots (32 rows) -> rows 16..31 on Ch1 are padded
            vm.Tracker.DeleteOrderSlot(1, 1);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(32, vm.Tracker.Snapshot!.TotalRows);
            Assert.Single(vm.Tracker.Snapshot.ChannelOrders[1]);

            // Editing trailing padded row 20 on Ch1 auto-extends Ch1's orderlist and persists in arrangement
            vm.Tracker.IsEditMode = true;
            vm.Tracker.SelectCell(row: 20, channel: 1, TrackerSubColumn.Note);
            byte noteC4 = (byte)(Gt2Constants.NoteMin + 48);
            vm.Tracker.EditSetNote(noteC4, applyCurrentInst: true);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(2, vm.Tracker.Snapshot.ChannelOrders[1].Count);
            var arr = vm.Session.StandaloneSong!.Arrangement!;
            Assert.Equal(2, arr.ChannelOrders[1].Slots.Count);
            var expanded = arr.ExpandToChannelRows(3, out int _);
            Assert.Equal(noteC4, expanded[1][20].Note);

            // Shorten Ch1 again and fill all 208 patterns as non-empty -> trailing edit must block cleanly & notify
            vm.Tracker.DeleteOrderSlot(1, 1);
            Dispatcher.UIThread.RunJobs();
            Assert.Single(arr.ChannelOrders[1].Slots);

            var nonEmptyRows = Enumerable.Repeat(TrackerRow.Empty, 16).ToArray();
            nonEmptyRows[0] = new TrackerRow { Note = noteC4, Inst = 1 };
            while (arr.Patterns.Count < Gt2Constants.MaxPatterns)
                arr.Patterns.Add(MutablePatternData.FromTrackerRows(nonEmptyRows));
            for (int pid = 0; pid < arr.Patterns.Count; pid++)
                arr.SetPatternRow(pid, 0, nonEmptyRows[0]);

            var notices = new List<string>();
            vm.Session.StatusNoticeRequested += msg => notices.Add(msg);

            vm.Tracker.SelectCell(row: 20, channel: 1, TrackerSubColumn.Note);
            vm.Tracker.EditSetNote(noteC4, applyCurrentInst: true);
            Dispatcher.UIThread.RunJobs();

            Assert.Single(arr.ChannelOrders[1].Slots);
            Assert.Equal(Gt2Constants.NoteRest, vm.Tracker.Snapshot.ChannelRows[1][20].Note);
            Assert.DoesNotContain(vm.Session.TrackerOverrides, o => o.Channel == 1 && o.Row == 20);
            Assert.NotEmpty(notices);
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task OrderMatrix_ViewportHeightRowCount_Supports4K_AndSurfacesInvalidPatternIdNotice()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.Tracker;
            await vm.Tracker.CreateNewStandaloneSongAsync(bpm: 120.0, bars: 100, tsNum: 4);
            Dispatcher.UIThread.RunJobs();

            var trackerView = win.GetVisualDescendants().OfType<TrackerView>().Single();
            var orderMatrix = trackerView.FindControl<TrackerOrderMatrixControl>("OrderMatrix");
            Assert.NotNull(orderMatrix);

            // Simulate a 4K viewport height (2160 px -> > 100 rows at 21 px/row, well past old +64 cap)
            orderMatrix!.ViewportOffsetY = 0;
            orderMatrix.ViewportHeight = 2160;
            var (firstIdx, lastIdx) = orderMatrix.GetVisibleRowRange();
            Assert.Equal(0, firstIdx);
            Assert.Equal(99, lastIdx);

            // Typing invalid pattern ID D0 (208 >= MaxPatterns) in OrderMatrix must raise StatusNoticeRequested
            var notices = new List<string>();
            vm.Session.StatusNoticeRequested += msg => notices.Add(msg);

            orderMatrix.SetFocusedSlot(0, 0);
            orderMatrix.Focus();
            Dispatcher.UIThread.RunJobs();

            var keyD = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.D,
                KeyModifiers = KeyModifiers.None,
            };
            var key0 = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.D0,
                PhysicalKey = PhysicalKey.Digit0,
                KeyModifiers = KeyModifiers.None,
            };
            orderMatrix.RaiseEvent(keyD);
            orderMatrix.RaiseEvent(key0);
            Dispatcher.UIThread.RunJobs();

            Assert.True(keyD.Handled);
            Assert.True(key0.Handled);
            Assert.NotEmpty(notices);
            Assert.Contains("208", notices[^1]);
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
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
