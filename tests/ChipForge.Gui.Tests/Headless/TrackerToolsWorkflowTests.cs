using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ChipForge.Core;
using ChipForge.Gui.ViewModels;
using ChipForge.Gui.Views;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class TrackerToolsWorkflowTests
{
    [AvaloniaFact]
    public async Task TrackerPowerTools_FindReplaceTransposeInterpolateDrumsBookmarksChords_WorkCleanly()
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

            var tr = vm.Tracker;
            Assert.True(tr.HasSnapshot);
            tr.IsEditMode = true;

            // Populate rows 0..2 on channel 0 with notes and FX endpoints
            byte n0 = (byte)(Gt2Constants.NoteMin + 36);
            byte n1 = (byte)(Gt2Constants.NoteMin + 40);
            byte n2 = (byte)(Gt2Constants.NoteMin + 43);

            tr.SelectCell(0, 0, TrackerSubColumn.Note);
            tr.EditSetNote(n0, applyCurrentInst: true);
            tr.SelectCell(1, 0, TrackerSubColumn.Note);
            tr.EditSetNote(n1, applyCurrentInst: true);
            tr.SelectCell(2, 0, TrackerSubColumn.Note);
            tr.EditSetNote(n2, applyCurrentInst: true);

            tr.SelectCell(0, 0, TrackerSubColumn.FxCmd);
            tr.EditSetFx(Gt2Constants.CmdSetFilterPtr, 0x10);
            tr.SelectCell(2, 0, TrackerSubColumn.FxCmd);
            tr.EditSetFx(Gt2Constants.CmdSetFilterPtr, 0x30);

            // Multi-row block selection + FX interpolation + Transpose
            tr.SelectCell(0, 0, TrackerSubColumn.Note, extendSelection: false);
            tr.SelectCell(2, 0, TrackerSubColumn.Note, extendSelection: true);
            Assert.True(tr.HasBlockSelection);

            tr.InterpolateFxInSelection();
            Assert.Equal(Gt2Constants.CmdSetFilterPtr, tr.Snapshot!.ChannelRows[0][1].Cmd);
            Assert.Equal((byte)0x20, tr.Snapshot.ChannelRows[0][1].Data);

            tr.TransposeSelection(+2);
            Assert.Equal((byte)(n0 + 2), tr.Snapshot.ChannelRows[0][0].Note);
            Assert.Equal((byte)(n1 + 2), tr.Snapshot.ChannelRows[0][1].Note);
            Assert.Equal((byte)(n2 + 2), tr.Snapshot.ChannelRows[0][2].Note);

            tr.TransposeSelection(-2);
            Assert.Equal(n0, tr.Snapshot.ChannelRows[0][0].Note);

            // Find & Replace (Ctrl+H)
            tr.FindInstHex = $"{tr.Snapshot.ChannelRows[0][0].Inst:X2}";
            tr.ReplaceInstHex = "02";
            int replaced = tr.ReplaceInstrumentInSong();
            Assert.True(replaced >= 3);
            Assert.Equal((byte)2, tr.Snapshot.ChannelRows[0][0].Inst);

            int stripped = tr.StripAllFxInSelectionOrVoice();
            Assert.True(stripped >= 3);
            Assert.Equal((byte)0, tr.Snapshot.ChannelRows[0][0].Cmd);
            Assert.Equal((byte)0, tr.Snapshot.ChannelRows[0][1].Cmd);
            Assert.Equal((byte)0, tr.Snapshot.ChannelRows[0][2].Cmd);

            // 16-Step Drum Sequencer
            tr.ClearBlockSelection();
            tr.SelectCell(0, 1, TrackerSubColumn.Note);
            tr.ApplyDrumPreset("estampie");
            tr.WriteDrumPatternToCurrentBar();
            Assert.NotEqual(Gt2Constants.NoteRest, tr.Snapshot.ChannelRows[1][0].Note);

            // Bookmarks
            tr.SelectCell(0, 0, TrackerSubColumn.Note);
            tr.AddOrUpdateBookmarkAtCursor("Verse A");
            Assert.True(tr.HasBookmarks);
            Assert.Equal("Verse A", tr.GetBookmarkLabelAtRow(0));
            tr.RemoveBookmarkAtRow(0);
            Assert.False(tr.HasBookmarks);
            Assert.Null(tr.GetBookmarkLabelAtRow(0));

            // Chord track
            int bar = tr.Snapshot.BarForRow(0);
            tr.SetChordAtCurrentBar("Am");
            Assert.Equal("Am", tr.GetChordAtBar(bar));
            tr.SetChordAtCurrentBar("");
            Assert.Null(tr.GetChordAtBar(bar));

            Dispatcher.UIThread.RunJobs();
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
    public async Task CreateStandardSidDrumKit_PopulatesDrumPatches_ClearsFallback_AndWritesNonFallbackDrumsWithUndo()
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

            var tr = vm.Tracker;
            tr.ShowDrumSequencer = true;
            Dispatcher.UIThread.RunJobs();

            var view = win.GetVisualDescendants().OfType<TrackerView>().Single();
            var kitBtn = view.FindControl<Button>("CreateSidDrumKitBtn");
            Assert.NotNull(kitBtn);

            Assert.True(tr.HasFallbackDrumInstruments);
            Assert.All(tr.DrumTracks, d => Assert.Equal(1, d.InstId));

            vm.Session.UndoHistory.Clear();
            int created = tr.CreateStandardSidDrumKit();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(4, created);
            Assert.False(tr.HasFallbackDrumInstruments);
            Assert.Equal(4, tr.DrumTracks.Select(d => d.InstId).Distinct().Count());
            Assert.All(tr.DrumTracks, d => Assert.True(d.InstId > 1));

            // Write Pop preset and verify non-fallback Kick ID lands on row 0
            tr.SelectCell(0, 0, TrackerSubColumn.Note);
            tr.ApplyDrumPreset("pop");
            tr.WriteDrumPatternToCurrentBar();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((byte)tr.DrumTracks[0].InstId, tr.Snapshot!.ChannelRows[0][0].Inst);

            // Undo write + Undo drum kit creation
            Assert.True(vm.Session.UndoHistory.CanUndo);
            vm.Session.UndoHistory.Undo();
            vm.Session.UndoHistory.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.True(tr.HasFallbackDrumInstruments);
            Assert.All(tr.DrumTracks, d => Assert.Equal(1, d.InstId));

            // Redo drum kit creation
            vm.Session.UndoHistory.Redo();
            Dispatcher.UIThread.RunJobs();
            Assert.False(tr.HasFallbackDrumInstruments);
            Assert.Equal(4, tr.DrumTracks.Select(d => d.InstId).Distinct().Count());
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
