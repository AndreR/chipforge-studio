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
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class UnifiedUndoRedoTests : IDisposable
{
    private readonly string _tempDir;

    public UnifiedUndoRedoTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_UndoTests_{Guid.NewGuid():N}");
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
    public async Task SynthEdits_AdsrFilterAndDeleteInstrument_UndoAndRedoCleanly()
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
            vm.Synth.CreateFreeInstrument();
            Dispatcher.UIThread.RunJobs();

            int countBeforeEdits = vm.Synth.Instruments.Count;
            int targetId = vm.Synth.Current!.Id;
            int initialAttack = vm.Synth.Attack;
            bool initialFilterEnabled = vm.Synth.FilterEnabled;

            // Reset undo history baseline after setup so we test the 3 Synth edits cleanly
            vm.Session.UndoHistory.Clear();
            Assert.False(vm.CanUndo);

            int nextAttack = initialAttack == 9 ? 4 : 9;
            vm.Synth.Attack = nextAttack;
            vm.Synth.FilterEnabled = !initialFilterEnabled;
            vm.Synth.DeleteSelectedInstrument();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(countBeforeEdits - 1, vm.Synth.Instruments.Count);
            Assert.DoesNotContain(vm.Synth.Instruments, i => i.Id == targetId);
            Assert.True(vm.CanUndo);

            // 1. Undo DeleteSelectedInstrument
            vm.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(countBeforeEdits, vm.Synth.Instruments.Count);
            Assert.Contains(vm.Synth.Instruments, i => i.Id == targetId);
            Assert.Equal(targetId, vm.Synth.Current?.Id);
            Assert.Equal(!initialFilterEnabled, vm.Synth.FilterEnabled);
            Assert.Equal(nextAttack, vm.Synth.Attack);

            // 2. Undo FilterEnabled
            vm.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(initialFilterEnabled, vm.Synth.FilterEnabled);
            Assert.Equal(nextAttack, vm.Synth.Attack);

            // 3. Undo Attack
            vm.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(initialAttack, vm.Synth.Attack);
            Assert.False(vm.CanUndo);
            Assert.True(vm.CanRedo);

            // Redo all 3
            vm.Redo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(nextAttack, vm.Synth.Attack);

            vm.Redo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(!initialFilterEnabled, vm.Synth.FilterEnabled);

            vm.Redo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(countBeforeEdits - 1, vm.Synth.Instruments.Count);
            Assert.DoesNotContain(vm.Synth.Instruments, i => i.Id == targetId);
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
    public async Task TimelineEdits_PianoRollAutomationCoalescingAndBarMute_UndoFromTrackerAndRedoCleanly()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "timeline_undo.mid");
        File.WriteAllBytes(midiPath, BuildSmfType0CMajorArp());

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.Session.SetMidiInput(midiPath);
            await vm.Session.RegenerateDefaultPlanAsync(markEdited: false);
            vm.ActiveWorkspace = Workspace.Timeline;
            await vm.Tracker.EnsureSnapshotAsync();
            vm.Timeline.Rebuild();
            Dispatcher.UIThread.RunJobs();

            vm.Session.UndoHistory.Clear();
            Assert.NotNull(vm.Tracker.Snapshot);
            Assert.NotEmpty(vm.Timeline.Lanes);

            // 1. Bar mute in Playlist
            bool wasMuted = !vm.Timeline.GetCellState(0, 0, 1).IsActive;
            vm.Timeline.SetBarMuted(laneIdx: 0, stropheIdx: 0, bar1Based: 1, muted: !wasMuted);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(!wasMuted, !vm.Timeline.GetCellState(0, 0, 1).IsActive);

            // 2. PianoRoll DrawNote
            byte origNoteRow0 = vm.Tracker.Snapshot!.ChannelRows[0][0].Note;
            byte origCmdRow0 = vm.Tracker.Snapshot.ChannelRows[0][0].Cmd;
            int drawMidiPitch = 65; // F4
            byte expectedDrawGt2 = (byte)(Gt2Constants.NoteMin + (drawMidiPitch - Gt2Constants.MidiNoteOffset));
            vm.Timeline.DrawNoteInPianoRoll(voiceIdx: 0, timeSec: 0.0, midiPitch: drawMidiPitch);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(expectedDrawGt2, vm.Tracker.Snapshot.ChannelRows[0][0].Note);

            // 3. Automation coalescing (multiple rapid points within 450ms -> single undo step)
            vm.Timeline.AutomationMode = 0;
            vm.Timeline.VoiceFilterIndex = 0;
            vm.Timeline.ApplyAutomationPoint(0.0, 0.25);
            vm.Timeline.ApplyAutomationPoint(0.0, 0.80);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Gt2Constants.CmdSetSr, vm.Tracker.Snapshot.ChannelRows[0][0].Cmd);

            // Switch to Tracker and Undo via Tracker.Undo() -> reverts entire coalesced automation
            vm.ActiveWorkspace = Workspace.Tracker;
            Dispatcher.UIThread.RunJobs();

            vm.Tracker.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(origCmdRow0, vm.Tracker.Snapshot.ChannelRows[0][0].Cmd);
            Assert.Equal(expectedDrawGt2, vm.Tracker.Snapshot.ChannelRows[0][0].Note);

            // Undo DrawNote via MainWindow Ctrl+Z -> reverts note in Tracker & overrides
            win.Focus();
            Dispatcher.UIThread.RunJobs();
            win.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Z,
                KeyModifiers = KeyModifiers.Control,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(origNoteRow0, vm.Tracker.Snapshot.ChannelRows[0][0].Note);

            // Undo BarMute -> reverts Timeline bar mute cleanly
            vm.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(wasMuted, !vm.Timeline.GetCellState(0, 0, 1).IsActive);
            Assert.False(vm.CanUndo);

            // Redo all 3 steps
            vm.Redo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(!wasMuted, !vm.Timeline.GetCellState(0, 0, 1).IsActive);

            vm.Redo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(expectedDrawGt2, vm.Tracker.Snapshot.ChannelRows[0][0].Note);

            vm.Redo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Gt2Constants.CmdSetSr, vm.Tracker.Snapshot.ChannelRows[0][0].Cmd);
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
    public async Task ArrangementAndTracks_Mutations_UndoAndRedoViaMainViewModel()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "arr_tracks_undo.mid");
        File.WriteAllBytes(midiPath, BuildTwoTrackMidi());

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.Session.SetMidiInput(midiPath);
            await vm.Session.RegenerateDefaultPlanAsync(markEdited: false);
            Dispatcher.UIThread.RunJobs();

            vm.Session.UndoHistory.Clear();

            // Arrangement: AddStrophe & DeleteSelectedStrophe
            vm.ActiveWorkspace = Workspace.Arrangement;
            Dispatcher.UIThread.RunJobs();
            int initialStrophes = vm.Arrangement.Strophes.Count;

            vm.Arrangement.AddStrophe();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(initialStrophes + 1, vm.Arrangement.Strophes.Count);

            vm.Arrangement.DeleteSelectedStrophe();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(initialStrophes, vm.Arrangement.Strophes.Count);

            // Tracks: ToggleSolo & EnableAll
            vm.ActiveWorkspace = Workspace.Tracks;
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Tracks.Tracks.Count >= 2);

            vm.Tracks.ToggleSolo(vm.Tracks.Tracks[0]);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Tracks.Tracks[0].IsMuted);
            Assert.True(vm.Tracks.Tracks[1].IsMuted);

            vm.Tracks.EnableAll();
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Tracks.Tracks[1].IsMuted);

            // Undo EnableAll
            vm.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Tracks.Tracks[1].IsMuted);

            // Undo ToggleSolo
            vm.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Tracks.Tracks[0].IsMuted);
            Assert.False(vm.Tracks.Tracks[1].IsMuted);

            // Undo DeleteSelectedStrophe
            vm.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(initialStrophes + 1, vm.Arrangement.Strophes.Count);

            // Undo AddStrophe
            vm.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(initialStrophes, vm.Arrangement.Strophes.Count);
            Assert.False(vm.CanUndo);

            // Redo back through all 4 steps
            vm.Redo();
            Assert.Equal(initialStrophes + 1, vm.Arrangement.Strophes.Count);
            vm.Redo();
            Assert.Equal(initialStrophes, vm.Arrangement.Strophes.Count);
            vm.Redo();
            Assert.True(vm.Tracks.Tracks[1].IsMuted);
            vm.Redo();
            Assert.False(vm.Tracks.Tracks[1].IsMuted);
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
    public async Task Tracker_SubtuneSwitchPreservesUndo_AndPackArpUndoRemovesInstrumentAndCells()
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

            int initialInstCount = PreviewAudioService.LastSidInstruments.Count;

            // Write a C-4 / E-4 / G-4 triad across V1..V3 on row 0 in Subtune 0
            byte c4 = (byte)(Gt2Constants.NoteMin + 36);
            byte e4 = (byte)(Gt2Constants.NoteMin + 40);
            byte g4 = (byte)(Gt2Constants.NoteMin + 43);

            vm.Tracker.SelectCell(0, 0, TrackerSubColumn.Note);
            vm.Tracker.EditSetNote(c4, applyCurrentInst: true);
            vm.Tracker.SelectCell(0, 1, TrackerSubColumn.Note);
            vm.Tracker.EditSetNote(e4, applyCurrentInst: true);
            vm.Tracker.SelectCell(0, 2, TrackerSubColumn.Note);
            vm.Tracker.EditSetNote(g4, applyCurrentInst: true);

            // Select block V1..V3 row 0 and pack into single-voice arpeggio
            vm.Tracker.SelectCell(0, 0, TrackerSubColumn.Note, extendSelection: false);
            vm.Tracker.SelectCell(0, 2, TrackerSubColumn.Note, extendSelection: true);
            bool packed = vm.Tracker.PackSelectionToSingleVoiceArpeggio();
            Dispatcher.UIThread.RunJobs();

            Assert.True(packed);
            Assert.Equal(initialInstCount + 1, PreviewAudioService.LastSidInstruments.Count);
            Assert.Equal(c4, vm.Tracker.Snapshot!.ChannelRows[0][0].Note);
            Assert.Equal(Gt2Constants.NoteRest, vm.Tracker.Snapshot.ChannelRows[1][0].Note);
            Assert.Equal(Gt2Constants.NoteRest, vm.Tracker.Snapshot.ChannelRows[2][0].Note);

            // Add a new subtune & switch back/forth: UndoHistory must be preserved!
            await vm.Tracker.AddNewSubtuneAsync("Sub 2");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, vm.Session.ActiveSubtuneIndex);
            Assert.True(vm.CanUndo);
            Assert.True(vm.Tracker.CanUndo);

            await vm.Tracker.SwitchSubtuneAsync(0);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, vm.Session.ActiveSubtuneIndex);
            Assert.True(vm.CanUndo);

            // Switch to Subtune 1 again and Undo from Subtune 1 -> 1st Undo removes Subtune 1, 2nd Undo switches back to Subtune 0 and reverts PackArp + removes instrument!
            await vm.Tracker.SwitchSubtuneAsync(1);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, vm.Session.ActiveSubtuneIndex);

            vm.Undo(); // Undoes Add Subtune
            Dispatcher.UIThread.RunJobs();
            Assert.Single(vm.Session.Subtunes);
            Assert.Equal(0, vm.Session.ActiveSubtuneIndex);
            Assert.Equal(initialInstCount + 1, PreviewAudioService.LastSidInstruments.Count);
            Assert.Equal(Gt2Constants.NoteRest, vm.Tracker.Snapshot!.ChannelRows[1][0].Note);

            vm.Undo(); // Undoes Pack Arpeggio
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, vm.Session.ActiveSubtuneIndex);
            Assert.Equal(initialInstCount, PreviewAudioService.LastSidInstruments.Count);
            Assert.Equal(c4, vm.Tracker.Snapshot!.ChannelRows[0][0].Note);
            Assert.Equal(e4, vm.Tracker.Snapshot.ChannelRows[1][0].Note);
            Assert.Equal(g4, vm.Tracker.Snapshot.ChannelRows[2][0].Note);

            // Redo restores the arpeggio instrument and clears sibling voices again, then restores Subtune 1
            vm.Redo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(initialInstCount + 1, PreviewAudioService.LastSidInstruments.Count);
            Assert.Equal(Gt2Constants.NoteRest, vm.Tracker.Snapshot!.ChannelRows[1][0].Note);
            Assert.Equal(Gt2Constants.NoteRest, vm.Tracker.Snapshot.ChannelRows[2][0].Note);

            vm.Redo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, vm.Session.Subtunes.Count);
            Assert.Equal(1, vm.Session.ActiveSubtuneIndex);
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
    public async Task MainWindow_KeyboardUndoRedo_RespectsTextBoxFocus()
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

            byte c4 = (byte)(Gt2Constants.NoteMin + 36);
            vm.Tracker.SelectCell(0, 0, TrackerSubColumn.Note);
            vm.Tracker.EditSetNote(c4, applyCurrentInst: true);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.CanUndo);
            Assert.Equal(c4, vm.Tracker.Snapshot!.ChannelRows[0][0].Note);

            // When focus is inside a TextBox, MainWindow must NOT intercept Ctrl+Z for studio undo
            var textBox = win.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(tb => tb.IsEffectivelyVisible && tb.IsEffectivelyEnabled);
            if (textBox is null)
            {
                vm.ActiveWorkspace = Workspace.Project;
                Dispatcher.UIThread.RunJobs();
                textBox = win.GetVisualDescendants().OfType<TextBox>().First(tb => tb.IsEffectivelyVisible && tb.IsEffectivelyEnabled);
            }
            Assert.True(textBox.Focus());
            Dispatcher.UIThread.RunJobs();

            var ctrlZInText = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Z,
                KeyModifiers = KeyModifiers.Control,
            };
            win.RaiseEvent(ctrlZInText);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.CanUndo);
            Assert.Equal(c4, vm.Tracker.Snapshot.ChannelRows[0][0].Note);

            // When focus is outside a TextBox, Ctrl+Z triggers Undo and Ctrl+Y triggers Redo
            vm.ActiveWorkspace = Workspace.Tracker;
            Dispatcher.UIThread.RunJobs();
            var grid = win.GetVisualDescendants().OfType<ChipForge.Gui.Controls.TrackerGridControl>().First();
            Assert.True(grid.Focus());
            Dispatcher.UIThread.RunJobs();

            var ctrlZGlobal = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Z,
                KeyModifiers = KeyModifiers.Control,
            };
            win.RaiseEvent(ctrlZGlobal);
            Dispatcher.UIThread.RunJobs();
            Assert.True(ctrlZGlobal.Handled);
            Assert.Equal(Gt2Constants.NoteRest, vm.Tracker.Snapshot.ChannelRows[0][0].Note);
            Assert.True(vm.CanRedo);

            var ctrlYGlobal = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Y,
                KeyModifiers = KeyModifiers.Control,
            };
            win.RaiseEvent(ctrlYGlobal);
            Dispatcher.UIThread.RunJobs();
            Assert.True(ctrlYGlobal.Handled);
            Assert.Equal(c4, vm.Tracker.Snapshot.ChannelRows[0][0].Note);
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
    public async Task SwitchSubtune_FromStandaloneBackToMidi_PreservesMidiModeAndMutableArrangement()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "subtune_midi_preserve.mid");
        File.WriteAllBytes(midiPath, BuildSmfType0CMajorArp());

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.Session.SetMidiInput(midiPath);
            await vm.Session.RegenerateDefaultPlanAsync(markEdited: false);
            vm.ActiveWorkspace = Workspace.Tracker;
            await vm.Tracker.EnsureSnapshotAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.Session.IsStandaloneMode);
            Assert.True(vm.Session.HasMidi);

            Assert.NotNull(vm.Tracker.EnsureMutableArrangement());
            vm.Tracker.SetOrderSlotRepeat(0, 0, 2);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, vm.Session.MutableArrangement!.ChannelOrders[0].Slots[0].RepeatCount);

            await vm.Tracker.AddNewSubtuneAsync("Sub 2");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, vm.Session.ActiveSubtuneIndex);
            Assert.True(vm.Session.IsStandaloneMode);
            Assert.Null(vm.Session.MutableArrangement);

            await vm.Tracker.SwitchSubtuneAsync(0);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, vm.Session.ActiveSubtuneIndex);
            Assert.False(vm.Session.IsStandaloneMode);
            Assert.True(vm.Session.HasMidi);
            Assert.NotNull(vm.Session.MutableArrangement);
            Assert.Equal(2, vm.Session.MutableArrangement!.ChannelOrders[0].Slots[0].RepeatCount);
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
    public async Task CancellingSidReduction_PreservesAllChannelOrdersWithoutDataLoss()
    {
        using var settings = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.Tracker;
            vm.Session.NumSidsIndex = 1; // 2 SIDs (6 voices)
            await vm.Tracker.CreateNewStandaloneSongAsync(bpm: 120.0, bars: 2, tsNum: 4);
            Dispatcher.UIThread.RunJobs();

            byte noteE4 = (byte)(Gt2Constants.NoteMin + 40);
            vm.Tracker.SelectCell(0, 4, TrackerSubColumn.Note);
            vm.Tracker.EditSetNote(noteE4, applyCurrentInst: true);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(6, vm.Session.StandaloneSong!.Arrangement!.ChannelOrders.Count);
            Assert.Equal(noteE4, vm.Tracker.Snapshot!.ChannelRows[4][0].Note);

            int confirmCalls = 0;
            vm.ConfirmReduceSidCountAsync = (_, _) =>
            {
                confirmCalls++;
                return Task.FromResult(false);
            };

            vm.Session.NumSidsIndex = 0;
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(1, confirmCalls);
            Assert.Equal(1, vm.Session.NumSidsIndex);
            Assert.Equal(6, vm.Session.StandaloneSong.Arrangement.ChannelOrders.Count);
            var restoredRows = vm.Session.StandaloneSong.Arrangement.ExpandToChannelRows(6, out _);
            Assert.Equal(noteE4, restoredRows[4][0].Note);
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
    public async Task EditingPastShorterChannelEndRow_DoesNotWrapIntoLastPattern()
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

            // Shorten channel 0 to 1 bar (16 rows) while channels 1..2 stay 2 bars (32 rows)
            vm.Tracker.DeleteOrderSlot(0, 1);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(32, vm.Tracker.Snapshot!.TotalRows);
            Assert.Single(vm.Tracker.Snapshot.ChannelOrders[0]);
            Assert.Equal(16, vm.Tracker.Snapshot.ChannelOrders[0][0].EndRow);

            int pid0 = vm.Tracker.Snapshot.ChannelOrders[0][0].PatternId;
            Assert.Equal(Gt2Constants.NoteRest, vm.Session.StandaloneSong!.Arrangement!.GetPatternRows(pid0)[0].Note);

            // Edit row 16 on shorter channel 0 -> must NOT wrap to pattern row 0
            vm.Tracker.SelectCell(16, 0, TrackerSubColumn.Note);
            vm.Tracker.EditSetNote((byte)(Gt2Constants.NoteMin + 36), applyCurrentInst: true);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(Gt2Constants.NoteRest, vm.Session.StandaloneSong.Arrangement.GetPatternRows(pid0)[0].Note);
            Assert.Equal(Gt2Constants.NoteRest, vm.Tracker.Snapshot.ChannelRows[0][0].Note);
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
    public async Task OptimizeAndDeduplicatePatternsAsync_ResetsBypassEditsAndPreservesUndo()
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

            byte c4 = (byte)(Gt2Constants.NoteMin + 36);
            vm.Tracker.SelectCell(0, 0, TrackerSubColumn.Note);
            vm.Tracker.EditSetNote(c4, applyCurrentInst: true);
            vm.Tracker.BypassEdits = true;
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.Tracker.BypassEdits);
            Assert.True(vm.Session.BypassTrackerEdits);
            Assert.True(vm.Tracker.HasOverrides);

            await vm.Tracker.OptimizeAndDeduplicatePatternsAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.Tracker.BypassEdits);
            Assert.False(vm.Session.BypassTrackerEdits);
            Assert.False(vm.Tracker.HasOverrides);
            Assert.True(vm.CanUndo);

            vm.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Tracker.HasOverrides);
            Assert.Equal(c4, vm.Tracker.Snapshot!.ChannelRows[0][0].Note);

            vm.Redo();
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Tracker.HasOverrides);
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
    public async Task ImportInstrumentBank_PushesUndoAndMarksSessionDirty()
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

            string bankPath = Path.Combine(_tempDir, "undo_bank.chipforge-bank.json");
            vm.Tracker.ExportInstrumentBank(bankPath);
            Assert.True(File.Exists(bankPath));

            vm.Session.ClearDirty();
            vm.Session.UndoHistory.Clear();
            int countBefore = PreviewAudioService.LastSidInstruments.Count;

            int added = vm.Tracker.ImportInstrumentBank(bankPath);
            Dispatcher.UIThread.RunJobs();

            Assert.True(added > 0);
            Assert.Equal(countBefore + added, PreviewAudioService.LastSidInstruments.Count);
            Assert.True(vm.Session.HasUnsavedChanges);
            Assert.True(vm.CanUndo);

            vm.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(countBefore, PreviewAudioService.LastSidInstruments.Count);

            vm.Redo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(countBefore + added, PreviewAudioService.LastSidInstruments.Count);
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
    public async Task TracksViewModel_UndoOfNumSidsIndex_DoesNotTriggerConfirmReduceSidCount()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "tracks_undo_numsids.mid");
        File.WriteAllBytes(midiPath, BuildTwoTrackMidi());

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.Session.SetMidiInput(midiPath);
            await vm.Session.RegenerateDefaultPlanAsync(markEdited: false);
            vm.ActiveWorkspace = Workspace.Tracker;
            await vm.Tracker.EnsureSnapshotAsync();
            Dispatcher.UIThread.RunJobs();

            vm.Session.NumSidsIndex = 0;
            vm.Session.UndoHistory.Clear();

            int confirmCalls = 0;
            vm.ConfirmReduceSidCountAsync = (_, _) =>
            {
                confirmCalls++;
                return Task.FromResult(false);
            };

            vm.Tracks.ExecuteTrackEdit("Increase SIDs", () => vm.Session.NumSidsIndex = 1);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, vm.Session.NumSidsIndex);
            Assert.Equal(0, confirmCalls);

            vm.Undo();
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, vm.Session.NumSidsIndex);
            Assert.Equal(0, confirmCalls);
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
    public async Task PausedMidi_PianoRollUndoRedo_UpdatesLastPreviewTimelineImmediately_AndPreservesArrangementEdited()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "paused_midi_pianoroll_undo.mid");
        File.WriteAllBytes(midiPath, BuildSmfType0CMajorArp());

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.Session.SetMidiInput(midiPath);
            await vm.Session.RegenerateDefaultPlanAsync(markEdited: false);
            vm.ActiveWorkspace = Workspace.Timeline;
            await vm.Tracker.EnsureSnapshotAsync();
            vm.Timeline.Rebuild();
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.Preview.IsPlaying);
            Assert.False(vm.Session.IsStandaloneMode);
            Assert.Null(vm.Session.MutableArrangement);
            Assert.False(vm.Session.ArrangementEdited);

            // TimelineViewModel bar mute undo/redo preserves ArrangementEdited = false
            vm.Session.UndoHistory.Clear();
            vm.Timeline.SetBarMuted(laneIdx: 0, stropheIdx: 0, bar1Based: 1, muted: true);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Session.ArrangementEdited);

            vm.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Session.ArrangementEdited);

            vm.Redo();
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Session.ArrangementEdited);

            vm.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Session.ArrangementEdited);

            // PianoRoll DrawNote + Undo/Redo in paused MIDI mode updates LastPreviewTimeline immediately
            vm.Session.UndoHistory.Clear();
            int dataChangedCount = 0;
            vm.Timeline.DataChanged += () => dataChangedCount++;

            Assert.DoesNotContain(PreviewAudioService.LastPreviewTimeline, e => e.VoiceIdx == 1 && e.Pitch == 69);

            vm.Timeline.DrawNoteInPianoRoll(voiceIdx: 1, timeSec: 0.0, midiPitch: 69);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(PreviewAudioService.LastPreviewTimeline, e => e.VoiceIdx == 1 && e.Pitch == 69);
            Assert.True(dataChangedCount > 0);

            for (int i = 0; i < 200 && vm.Preview.IsRendering; i++)
                await Task.Delay(15);
            Assert.False(vm.Preview.IsRendering);
            Dispatcher.UIThread.RunJobs();

            dataChangedCount = 0;
            vm.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(PreviewAudioService.LastPreviewTimeline, e => e.VoiceIdx == 1 && e.Pitch == 69);
            Assert.True(dataChangedCount > 0);
            Assert.False(vm.Preview.IsPlaying);

            dataChangedCount = 0;
            vm.Redo();
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(PreviewAudioService.LastPreviewTimeline, e => e.VoiceIdx == 1 && e.Pitch == 69);
            Assert.True(dataChangedCount > 0);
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
    public async Task Synth_AutotuneAllAsync_IsUndoableAndRedoableViaCtrlZAndCtrlY()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "synth_autotune_undo.mid");
        File.WriteAllBytes(midiPath, BuildSmfType0CMajorArp());

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.Session.SetMidiInput(midiPath);
            await vm.Session.RegenerateDefaultPlanAsync(markEdited: false);
            await vm.Preview.WaitForPrewarmAsync();
            vm.ActiveWorkspace = Workspace.Synth;
            Dispatcher.UIThread.RunJobs();

            PreviewAudioService.ClearSidInstruments();
            vm.Synth.RefreshInstruments();
            vm.Session.UndoHistory.Clear();
            Assert.Empty(vm.Synth.Instruments);
            Assert.False(vm.CanUndo);

            await vm.Synth.AutotuneAllAsync();
            Dispatcher.UIThread.RunJobs();

            int afterCount = vm.Synth.Instruments.Count;
            Assert.True(afterCount > 0);
            Assert.True(vm.CanUndo);

            win.Focus();
            Dispatcher.UIThread.RunJobs();

            var ctrlZ = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Z,
                KeyModifiers = KeyModifiers.Control,
            };
            win.RaiseEvent(ctrlZ);
            Dispatcher.UIThread.RunJobs();

            Assert.True(ctrlZ.Handled);
            Assert.Empty(vm.Synth.Instruments);
            Assert.True(vm.CanRedo);

            var ctrlY = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Y,
                KeyModifiers = KeyModifiers.Control,
            };
            win.RaiseEvent(ctrlY);
            Dispatcher.UIThread.RunJobs();

            Assert.True(ctrlY.Handled);
            Assert.Equal(afterCount, vm.Synth.Instruments.Count);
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
    public async Task DeleteNoteInPianoRoll_ClearsTrailingKeyOff_AndTrackerRestoresBeforeTimelineOnUndoRedo()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "pianoroll_del_keyoff_order.mid");
        File.WriteAllBytes(midiPath, BuildSmfType0CMajorArp());

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.Session.ReverbIndex = 2; // Keep ch=1 row=1 free of auto reverb echo for trailing KeyOff delete check.
            vm.Session.SetMidiInput(midiPath);
            await vm.Session.RegenerateDefaultPlanAsync(markEdited: false);
            vm.ActiveWorkspace = Workspace.Timeline;
            await vm.Tracker.EnsureSnapshotAsync();
            vm.Timeline.Rebuild();
            Dispatcher.UIThread.RunJobs();

            vm.Session.UndoHistory.Clear();
            byte expectedNote = (byte)(Gt2Constants.NoteMin + (69 - Gt2Constants.MidiNoteOffset));

            // Draw note at voice 1 row 0 and resize end to row 2 (writes trailing === at row 2)
            vm.Timeline.DrawNoteInPianoRoll(voiceIdx: 1, timeSec: 0.0, midiPitch: 69);
            double row2Sec = vm.Tracker.Snapshot!.TimeForRow(2);
            vm.Timeline.ResizeNoteInPianoRoll(voiceIdx: 1, startSec: 0.0, newEndSec: row2Sec);
            Dispatcher.UIThread.RunJobs();

            for (int i = 0; i < 200 && vm.Preview.IsRendering; i++)
                await Task.Delay(15);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(expectedNote, vm.Tracker.Snapshot.ChannelRows[1][0].Note);
            Assert.Equal(Gt2Constants.NoteKeyOff, vm.Tracker.Snapshot.ChannelRows[1][2].Note);

            var observedAtTimelineDataChanged = new List<(byte Row0Note, byte Row2Note, bool HasTimelineNote)>();
            vm.Timeline.DataChanged += () =>
            {
                var snap = vm.Tracker.Snapshot!;
                observedAtTimelineDataChanged.Add((
                    snap.ChannelRows[1][0].Note,
                    snap.ChannelRows[1][2].Note,
                    PreviewAudioService.LastPreviewTimeline.Any(e => e.VoiceIdx == 1 && e.Pitch == 69)));
            };

            // DeleteNoteInPianoRoll must clear both row 0 note and trailing === at row 2
            vm.Timeline.DeleteNoteInPianoRoll(voiceIdx: 1, timeSec: 0.0, midiPitch: 69);
            Dispatcher.UIThread.RunJobs();

            for (int i = 0; i < 200 && vm.Preview.IsRendering; i++)
                await Task.Delay(15);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(Gt2Constants.NoteRest, vm.Tracker.Snapshot.ChannelRows[1][0].Note);
            Assert.Equal(Gt2Constants.NoteRest, vm.Tracker.Snapshot.ChannelRows[1][2].Note);

            // Undo: Tracker must restore Snapshot + LastPreviewTimeline BEFORE Timeline.Rebuild() fires DataChanged
            observedAtTimelineDataChanged.Clear();
            vm.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.NotEmpty(observedAtTimelineDataChanged);
            Assert.All(observedAtTimelineDataChanged, obs =>
            {
                Assert.Equal(expectedNote, obs.Row0Note);
                Assert.Equal(Gt2Constants.NoteKeyOff, obs.Row2Note);
                Assert.True(obs.HasTimelineNote);
            });

            // Redo: Tracker must again update Snapshot + LastPreviewTimeline BEFORE Timeline.Rebuild() fires DataChanged
            observedAtTimelineDataChanged.Clear();
            vm.Redo();
            Dispatcher.UIThread.RunJobs();
            Assert.NotEmpty(observedAtTimelineDataChanged);
            Assert.All(observedAtTimelineDataChanged, obs =>
            {
                Assert.Equal(Gt2Constants.NoteRest, obs.Row0Note);
                Assert.Equal(Gt2Constants.NoteRest, obs.Row2Note);
                Assert.False(obs.HasTimelineNote);
            });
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
    public async Task MidiMode_PianoRollEdit_PreservesEditedLastPreviewTimeline_AcrossMidiRender()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "midi_mode_pianoroll_preserve.mid");
        File.WriteAllBytes(midiPath, BuildSmfType0CMajorArp());

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.Session.SetMidiInput(midiPath);
            await vm.Session.RegenerateDefaultPlanAsync(markEdited: false);
            vm.ActiveWorkspace = Workspace.Timeline;
            await vm.Tracker.EnsureSnapshotAsync();
            await vm.Preview.SetSourceAsync(isSid: false, triggerRender: false);
            vm.Timeline.Rebuild();
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.Preview.IsSidPreview);
            Assert.DoesNotContain(PreviewAudioService.LastPreviewTimeline, e => e.VoiceIdx == 1 && e.Pitch == 69);

            // Edit in PianoRoll while !IsSidPreview -> LastPreviewTimeline updates and stays preserved even if LoadMidiPreview runs
            vm.Timeline.DrawNoteInPianoRoll(voiceIdx: 1, timeSec: 0.0, midiPitch: 69);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(PreviewAudioService.LastPreviewTimeline, e => e.VoiceIdx == 1 && e.Pitch == 69);

            await vm.Preview.RenderAndLoadAsync(0.0, autoPlay: false);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(PreviewAudioService.LastPreviewTimeline, e => e.VoiceIdx == 1 && e.Pitch == 69);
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

        return WrapSmf(format: 0, trackCount: 1, [track]);
    }

    private static byte[] BuildTwoTrackMidi()
    {
        var t1 = new List<byte>
        {
            0x00, 0xFF, 0x58, 0x04, 0x04, 0x02, 0x18, 0x08,
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,
            0x00, 0xC0, 0x49,
            0x00, 0x90, 72, 0x64, 0x83, 0x60, 0x80, 72, 0x40,
            0x00, 0x90, 74, 0x64, 0x83, 0x60, 0x80, 74, 0x40,
            0x00, 0xFF, 0x2F, 0x00,
        };
        var t2 = new List<byte>
        {
            0x00, 0xC1, 0x21,
            0x00, 0x91, 48, 0x64, 0x83, 0x60, 0x81, 48, 0x40,
            0x00, 0x91, 50, 0x64, 0x83, 0x60, 0x81, 50, 0x40,
            0x00, 0xFF, 0x2F, 0x00,
        };
        return WrapSmf(format: 1, trackCount: 2, [t1, t2]);
    }

    private static byte[] WrapSmf(int format, int trackCount, IReadOnlyList<List<byte>> tracks)
    {
        var midi = new List<byte>();
        midi.AddRange(Encoding.ASCII.GetBytes("MThd"));
        midi.AddRange([0x00, 0x00, 0x00, 0x06, 0x00, (byte)format, 0x00, (byte)trackCount, 0x01, 0xE0]);
        foreach (var trk in tracks)
        {
            midi.AddRange(Encoding.ASCII.GetBytes("MTrk"));
            int len = trk.Count;
            midi.Add((byte)((len >> 24) & 0xFF));
            midi.Add((byte)((len >> 16) & 0xFF));
            midi.Add((byte)((len >> 8) & 0xFF));
            midi.Add((byte)(len & 0xFF));
            midi.AddRange(trk);
        }
        return midi.ToArray();
    }
}
