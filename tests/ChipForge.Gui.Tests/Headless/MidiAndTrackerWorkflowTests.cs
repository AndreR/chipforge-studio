using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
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
            PreviewAudioService.Stop();
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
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
            PreviewAudioService.Stop();
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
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
            PreviewAudioService.Stop();
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task TrackerJamMode_NoteOnOffRepeatAndOctave_CapturesWithoutOverriding()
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

            Assert.True(vm.Tracker.IsEditMode);
            vm.Tracker.IsEditMode = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Tracker.IsEditMode);
            Assert.Equal(4, vm.Tracker.EditOctave);

            var trackerView = win.GetVisualDescendants().OfType<TrackerView>().Single();
            var grid = trackerView.FindControl<TrackerGridControl>("TrackerGrid");
            Assert.NotNull(grid);

            var noteOns = new List<int>();
            var noteOffs = new List<int>();
            grid!.JamNoteOnRequested += p => noteOns.Add(p);
            grid.JamNoteOffRequested += p => noteOffs.Add(p);

            grid.Focus();
            Dispatcher.UIThread.RunJobs();

            // KeyDown Z at octave 4 -> MIDI 60 (C4), records to capture ring without writing TrackerOverrides
            var zDown1 = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Z,
                PhysicalKey = PhysicalKey.Z,
                KeyModifiers = KeyModifiers.None,
            };
            grid.RaiseEvent(zDown1);
            Assert.True(zDown1.Handled);
            Assert.Equal([60], noteOns);
            Assert.Empty(noteOffs);
            Assert.True(vm.Tracker.HasCapturedNotes);
            Assert.False(vm.Tracker.HasOverrides);
            Assert.Empty(vm.Session.TrackerOverrides);
            Assert.Equal(Gt2Constants.NoteRest, vm.Tracker.Snapshot!.ChannelRows[0][0].Note);

            // Held-key OS repeat must be suppressed (Handled = true, no extra JamNoteOnRequested)
            var zRepeat = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Z,
                PhysicalKey = PhysicalKey.Z,
                KeyModifiers = KeyModifiers.None,
            };
            grid.RaiseEvent(zRepeat);
            Assert.True(zRepeat.Handled);
            Assert.Single(noteOns);

            // KeyUp Z -> releases exact MIDI 60
            var zUp = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyUpEvent,
                Key = Key.Z,
                PhysicalKey = PhysicalKey.Z,
                KeyModifiers = KeyModifiers.None,
            };
            grid.RaiseEvent(zUp);
            Assert.True(zUp.Handled);
            Assert.Equal([60], noteOffs);

            // '.' shifts octave up even when !IsEditMode
            var octUp = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.OemPeriod,
                PhysicalKey = PhysicalKey.Period,
                KeyModifiers = KeyModifiers.None,
            };
            grid.RaiseEvent(octUp);
            Dispatcher.UIThread.RunJobs();
            Assert.True(octUp.Handled);
            Assert.Equal(5, vm.Tracker.EditOctave);
            Assert.Equal(5, grid.EditOctave);

            // KeyDown Z at octave 5 -> MIDI 72 (C5)
            var zDown2 = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Z,
                PhysicalKey = PhysicalKey.Z,
                KeyModifiers = KeyModifiers.None,
            };
            grid.RaiseEvent(zDown2);
            Assert.Equal([60, 72], noteOns);

            // Switching to Edit mode while holding a key releases held jam notes cleanly
            vm.Tracker.IsEditMode = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal([60, 72], noteOffs);

            // Losing focus while holding a key in jam mode also releases held notes
            vm.Tracker.IsEditMode = false;
            Dispatcher.UIThread.RunJobs();
            var xDown = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.X,
                PhysicalKey = PhysicalKey.X,
                KeyModifiers = KeyModifiers.None,
            };
            grid.RaiseEvent(xDown);
            Assert.Equal([60, 72, 74], noteOns);
            grid.RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));
            Assert.Equal([60, 72, 74], noteOffs);

            // Verify capture ring recorded exactly 3 unique notes (no duplicate from repeat)
            vm.Tracker.SelectCell(0, 0, TrackerSubColumn.Note);
            int captured = vm.Tracker.CaptureRecentNotesToCursor();
            Assert.Equal(3, captured);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 48), vm.Tracker.Snapshot.ChannelRows[0][0].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 60), vm.Tracker.Snapshot.ChannelRows[0][1].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 62), vm.Tracker.Snapshot.ChannelRows[0][2].Note);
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
            PreviewAudioService.Stop();
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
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
            PreviewAudioService.Stop();
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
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
            vm.Synth.FilterLp = false;
            vm.Synth.FilterBp = true; // Bandpass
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
            PreviewAudioService.Stop();
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task P16_DirtyStateGuards_SaveInPlace_ArchiveCompleteness_AndAutoSaveRecovery_WorkCleanly()
    {
        using var _ = new SettingsBackupScope();
        string autoSavePath = ChipForge.Gui.State.ProjectSession.AutoSavePath;
        bool hadAutoSave = File.Exists(autoSavePath);
        byte[]? origAutoSave = hadAutoSave ? File.ReadAllBytes(autoSavePath) : null;
        if (hadAutoSave) ChipForge.Gui.State.ProjectSession.DeleteAutoSaveFile();

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.Tracker;

            // 1. Fresh standalone song must start clean (HasUnsavedChanges == false)
            await vm.Tracker.CreateNewStandaloneSongAsync(bpm: 120.0, bars: 4, tsNum: 4);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Session.HasUnsavedChanges);
            Assert.Null(vm.Session.ActiveProjectPath);

            // 2. Bookmark and chord edits mark dirty
            vm.Tracker.SelectCell(0, 0, TrackerSubColumn.Note);
            vm.Tracker.AddOrUpdateBookmarkAtCursor("Intro");
            Assert.True(vm.Session.HasUnsavedChanges);
            vm.Session.ClearDirty();
            Assert.False(vm.Session.HasUnsavedChanges);

            vm.Tracker.SetChordAtCurrentBar("Am");
            Assert.True(vm.Session.HasUnsavedChanges);
            vm.Session.ClearDirty();

            vm.Tracker.RemoveBookmarkAtRow(0);
            Assert.True(vm.Session.HasUnsavedChanges);

            // 3. ConfirmReplaceActiveAsync blocks replacement when ConfirmDiscardChangesAsync returns false
            var origConfirm = vm.Actions.ConfirmDiscardChangesAsync;
            vm.Actions.ConfirmDiscardChangesAsync = () => Task.FromResult(false);
            Assert.False(await vm.Actions.ConfirmReplaceActiveAsync());
            vm.Actions.ConfirmDiscardChangesAsync = origConfirm;

            // 4. SaveProject sets ActiveProjectPath, preserves CreatedUtc, and SaveProjectAsync overwrites in-place
            string sf2Dummy = Path.Combine(_tempDir, "dummy.sf2");
            string refsJson = Path.Combine(_tempDir, "audio_refs.json");
            File.WriteAllBytes(sf2Dummy, [0x52, 0x49, 0x46, 0x46]);
            File.WriteAllText(refsJson, "{\"melodic\":{},\"drums\":{}}");
            vm.Session.SoundFontPath = sf2Dummy;

            string proj1Path = Path.Combine(_tempDir, "save_in_place.chipforge");
            vm.Preview.SetLoop(1.0, 3.0);
            vm.Session.SaveProject(proj1Path);
            vm.Session.ClearDirty();
            Assert.Equal(Path.GetFullPath(proj1Path), vm.Session.ActiveProjectPath);

            var raw1 = ProjectArchive.Load(proj1Path);
            string createdUtc1 = raw1.Manifest.CreatedUtc;
            Assert.False(string.IsNullOrWhiteSpace(createdUtc1));
            Assert.Equal((int)Workspace.Tracker, raw1.Manifest.ActiveWorkspace);
            Assert.Equal(1.0, raw1.Manifest.LoopStartSec, precision: 2);
            Assert.Equal(3.0, raw1.Manifest.LoopEndSec, precision: 2);

            // Modify song title and call SaveProjectAsync -> saves in-place without opening picker
            vm.Session.SongTitle = "Updated In Place";
            Assert.True(await vm.Actions.SaveProjectAsync());
            Assert.False(vm.Session.HasUnsavedChanges);
            var raw2 = ProjectArchive.Load(proj1Path);
            Assert.Equal("Updated In Place", raw2.Manifest.SongTitle);
            Assert.Equal(createdUtc1, raw2.Manifest.CreatedUtc);

            // 5. Project without SoundFont resets previous SoundFontPath and restores AudioRefMapPath + Workspace + Loop
            string proj2Path = Path.Combine(_tempDir, "no_sf2_with_refs.chipforge");
            ProjectArchive.Save(proj2Path, new ChipForgeProjectFile
            {
                Manifest = new ProjectManifest
                {
                    ActiveWorkspace = (int)Workspace.Arrangement,
                    LoopStartSec = 2.0,
                    LoopEndSec = 5.5,
                    Source = new ProjectSourceSpec
                    {
                        InputKind = "none",
                        AudioRefMapPath = refsJson,
                    },
                },
            });

            vm.Session.LoadProject(proj2Path);
            vm.Session.ClearDirty();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("", vm.Session.SoundFontPath);
            Assert.Equal(Path.GetFullPath(refsJson), vm.Session.ActiveAudioRefMapPath);
            Assert.NotNull(vm.Session.ActiveAudioRefMap);
            Assert.Equal(Workspace.Arrangement, vm.ActiveWorkspace);
            Assert.Equal(2.0, vm.Preview.LoopStartSec, precision: 2);
            Assert.Equal(5.5, vm.Preview.LoopEndSec, precision: 2);
            Assert.Equal(Path.GetFullPath(proj2Path), vm.Session.ActiveProjectPath);

            // 6. Missing non-embedded MIDI source sets MissingProjectSourcePath
            string missingMidiProj = Path.Combine(_tempDir, "missing_midi.chipforge");
            ProjectArchive.Save(missingMidiProj, new ChipForgeProjectFile
            {
                Manifest = new ProjectManifest
                {
                    Source = new ProjectSourceSpec
                    {
                        InputKind = "midi",
                        OriginalFileName = "vanished.mid",
                        MidiPath = Path.Combine(_tempDir, "vanished.mid"),
                        EmbedSourceMidi = false,
                    },
                },
            });
            vm.Session.LoadProject(missingMidiProj);
            vm.Session.ClearDirty();
            Assert.Equal("vanished.mid", vm.Session.MissingProjectSourcePath);

            // 7. Startup crash recovery dialog appears when AutoSavePath exists
            vm.Session.StartNewStandaloneSong(bpm: 130.0, bars: 4, tsNum: 4);
            vm.Session.SaveAutoSaveSnapshot();
            Assert.True(File.Exists(autoSavePath));

            var recoveryWin = new MainWindow();
            try
            {
                recoveryWin.Show();
                Dispatcher.UIThread.RunJobs();

                var recoveryDlg = recoveryWin.OwnedWindows.FirstOrDefault();
                Assert.NotNull(recoveryDlg);
                Assert.Equal(Loc.Instance["AutoSaveRecoveryTitle"], recoveryDlg!.Title);
                recoveryDlg.Close();
                Dispatcher.UIThread.RunJobs();
            }
            finally
            {
                recoveryWin.ViewModel.Session.ClearDirty();
                recoveryWin.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
            ChipForge.Gui.State.ProjectSession.DeleteAutoSaveFile();
            if (hadAutoSave && origAutoSave is not null)
            {
                var dir = Path.GetDirectoryName(autoSavePath);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                File.WriteAllBytes(autoSavePath, origAutoSave);
            }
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

    [AvaloniaFact]
    public async Task OrderMatrix_HexEntryMakeUniqueInsertDeleteLoopResizeAndSharedEdit_WorkCleanly()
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

            var trackerView = win.GetVisualDescendants().OfType<TrackerView>().Single();
            var orderMatrix = trackerView.FindControl<TrackerOrderMatrixControl>("OrderMatrix");
            Assert.NotNull(orderMatrix);
            Assert.NotNull(vm.Tracker.Snapshot);

            // Share Pattern 00 on Ch0 Slot 1 and Ch1 Slot 0
            vm.Tracker.AssignOrderSlotPattern(0, 1, 0);
            vm.Tracker.AssignOrderSlotPattern(1, 0, 0);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(0, vm.Tracker.Snapshot!.ChannelOrders[0][1].PatternId);
            Assert.Equal(0, vm.Tracker.Snapshot.ChannelOrders[1][0].PatternId);

            // Shared pattern edit at (ch=0, row=2) propagates to Ch0 Slot 1 (row=18) and Ch1 Slot 0 (row=2)
            vm.Tracker.IsEditMode = true;
            vm.Tracker.SelectCell(row: 2, channel: 0, TrackerSubColumn.Note);
            byte noteD4 = (byte)(Gt2Constants.NoteMin + 38);
            vm.Tracker.EditSetNote(noteD4, applyCurrentInst: true);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(noteD4, vm.Tracker.Snapshot.ChannelRows[0][2].Note);
            Assert.Equal(noteD4, vm.Tracker.Snapshot.ChannelRows[0][18].Note);
            Assert.Equal(noteD4, vm.Tracker.Snapshot.ChannelRows[1][2].Note);

            // Exercise real keyboard dispatch on TrackerOrderMatrixControl:
            // Ctrl+D (Make Unique), Ctrl+L (Set Loop), Insert, Delete, Add/Subtract Repeat, Bracket Transpose
            orderMatrix!.SetFocusedSlot(1, 0);
            orderMatrix.Focus();
            Dispatcher.UIThread.RunJobs();

            // 1. Ctrl+D -> MakeOrderSlotUnique on Ch1 Slot 0 isolates it from Ch0
            var ctrlD = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.D,
                KeyModifiers = KeyModifiers.Control,
            };
            orderMatrix.RaiseEvent(ctrlD);
            Dispatcher.UIThread.RunJobs();
            Assert.True(ctrlD.Handled);
            int uniquePid = vm.Tracker.Snapshot.ChannelOrders[1][0].PatternId;
            Assert.NotEqual(0, uniquePid);

            vm.Tracker.SelectCell(row: 2, channel: 1, TrackerSubColumn.Note);
            byte noteE4 = (byte)(Gt2Constants.NoteMin + 40);
            vm.Tracker.EditSetNote(noteE4, applyCurrentInst: true);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(noteE4, vm.Tracker.Snapshot.ChannelRows[1][2].Note);
            Assert.Equal(noteD4, vm.Tracker.Snapshot.ChannelRows[0][2].Note);

            // 2. 2-digit hex keyboard entry on OrderMatrix ('0', '0' assigns Pattern 00 to Ch1 Slot 1)
            orderMatrix.SetFocusedSlot(1, 1);
            orderMatrix.Focus();
            Dispatcher.UIThread.RunJobs();

            var key0First = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.D0,
                PhysicalKey = PhysicalKey.Digit0,
                KeyModifiers = KeyModifiers.None,
            };
            var key0Second = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.D0,
                PhysicalKey = PhysicalKey.Digit0,
                KeyModifiers = KeyModifiers.None,
            };
            orderMatrix.RaiseEvent(key0First);
            orderMatrix.RaiseEvent(key0Second);
            Dispatcher.UIThread.RunJobs();
            Assert.True(key0First.Handled);
            Assert.True(key0Second.Handled);
            Assert.Equal(0, vm.Tracker.Snapshot.ChannelOrders[1][1].PatternId);

            // 3. Insert & Delete via KeyDown
            orderMatrix.SetFocusedSlot(0, 0);
            int ch0SlotsBefore = vm.Tracker.Snapshot.ChannelOrders[0].Count;
            var keyIns = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Insert, KeyModifiers = KeyModifiers.None };
            orderMatrix.RaiseEvent(keyIns);
            Dispatcher.UIThread.RunJobs();
            Assert.True(keyIns.Handled);
            Assert.Equal(ch0SlotsBefore + 1, vm.Tracker.Snapshot.ChannelOrders[0].Count);

            orderMatrix.SetFocusedSlot(0, 1);
            var keyDel = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Delete, KeyModifiers = KeyModifiers.None };
            orderMatrix.RaiseEvent(keyDel);
            Dispatcher.UIThread.RunJobs();
            Assert.True(keyDel.Handled);
            Assert.Equal(ch0SlotsBefore, vm.Tracker.Snapshot.ChannelOrders[0].Count);

            // 4. Ctrl+L (SetLoop) and Add/Subtract Repeat & Brackets Transpose
            orderMatrix.SetFocusedSlot(0, 2);
            var ctrlL = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.L, KeyModifiers = KeyModifiers.Control };
            orderMatrix.RaiseEvent(ctrlL);
            Dispatcher.UIThread.RunJobs();
            Assert.True(ctrlL.Handled);
            Assert.Equal(2, vm.Tracker.Snapshot.ChannelLoopOrderIndices[0]);
            Assert.Equal(2, vm.Session.StandaloneSong!.Arrangement!.ChannelOrders[0].LoopOrderIndex);

            int repBefore = vm.Tracker.Snapshot.ChannelOrders[0][2].RepeatCount;
            var keyPlus = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Add, KeyModifiers = KeyModifiers.None };
            orderMatrix.RaiseEvent(keyPlus);
            Dispatcher.UIThread.RunJobs();
            Assert.True(keyPlus.Handled);
            Assert.Equal(repBefore + 1, vm.Tracker.Snapshot.ChannelOrders[0][2].RepeatCount);

            var keyMinus = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Subtract, KeyModifiers = KeyModifiers.None };
            orderMatrix.RaiseEvent(keyMinus);
            Dispatcher.UIThread.RunJobs();
            Assert.True(keyMinus.Handled);
            Assert.Equal(repBefore, vm.Tracker.Snapshot.ChannelOrders[0][2].RepeatCount);

            int transpBefore = vm.Tracker.Snapshot.ChannelOrders[0][2].Transpose;
            var keyTrUp = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.OemCloseBrackets, KeyModifiers = KeyModifiers.None };
            orderMatrix.RaiseEvent(keyTrUp);
            Dispatcher.UIThread.RunJobs();
            Assert.True(keyTrUp.Handled);
            Assert.Equal(transpBefore + 1, vm.Tracker.Snapshot.ChannelOrders[0][2].Transpose);

            var keyTrDn = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.OemOpenBrackets, KeyModifiers = KeyModifiers.None };
            orderMatrix.RaiseEvent(keyTrDn);
            Dispatcher.UIThread.RunJobs();
            Assert.True(keyTrDn.Handled);
            Assert.Equal(transpBefore, vm.Tracker.Snapshot.ChannelOrders[0][2].Transpose);

            // ResizeFocusedPattern (1..128)
            vm.Tracker.SelectCell(row: 0, channel: 0, TrackerSubColumn.Note);
            vm.Tracker.ViewMode = TrackerViewMode.SinglePattern;
            vm.Tracker.ResizeFocusedPattern(32);
            Dispatcher.UIThread.RunJobs();
            int focusedPid = vm.Tracker.Snapshot.ChannelOrders[0][0].PatternId;
            Assert.Equal(32, vm.Tracker.Snapshot.Patterns[focusedPid].Count);
            Assert.Equal(32m, vm.Tracker.FocusedPatternLengthSpin);

            vm.Tracker.ResizeFocusedPattern(128);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(128, vm.Tracker.Snapshot.Patterns[focusedPid].Count);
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
    public async Task FxAssistantPresetsAndSwingGroove_AutoCreateStblFtblAndExportCleanlyToSng()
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

            vm.Tracker.IsEditMode = true;
            vm.Tracker.SelectCell(0, 0, TrackerSubColumn.Note);
            vm.Tracker.EditSetNote((byte)(Gt2Constants.NoteMin + 48), applyCurrentInst: true);

            // 414 Vibrato -> auto STBL (0x82, 0x04)
            vm.Tracker.SelectCell(0, 0, TrackerSubColumn.FxCmd);
            vm.Tracker.ApplyFxPreset(Gt2Constants.CmdVibrato, 0x14);

            // 118 PortaUp -> auto STBL (0x00, 0x18)
            vm.Tracker.SelectCell(1, 0, TrackerSubColumn.FxCmd);
            vm.Tracker.ApplyFxPreset(Gt2Constants.CmdPortaUp, 0x18);

            // A01 Filter -> auto FTBL (0x90, 0x57), (0x00, 0x68), (0xFF, 0x00)
            vm.Tracker.SelectCell(2, 0, TrackerSubColumn.FxCmd);
            vm.Tracker.ApplyFxPreset(Gt2Constants.CmdSetFilterPtr, 0x01);

            // 741 SetWave -> raw 0x07 / 0x41
            vm.Tracker.SelectCell(3, 0, TrackerSubColumn.FxCmd);
            vm.Tracker.ApplyFxPreset(Gt2Constants.CmdSetWave, 0x41);

            // C80 SetFilterCutoff -> raw 0x0C / 0x80
            vm.Tracker.SelectCell(4, 0, TrackerSubColumn.FxCmd);
            vm.Tracker.ApplyFxPreset(Gt2Constants.CmdSetFilterCutoff, 0x80);

            // Groove Swing (mode 2) -> auto STBL (0x08, 0x04) + CmdFunkTempo
            vm.Tracker.SelectCell(5, 0, TrackerSubColumn.FxCmd);
            vm.Tracker.ApplyGrooveHelper(2);
            Dispatcher.UIThread.RunJobs();

            var snap = vm.Tracker.Snapshot!;
            Assert.Equal(Gt2Constants.CmdVibrato, snap.ChannelRows[0][0].Cmd);
            byte vibPtr = snap.ChannelRows[0][0].Data;
            Assert.True(vibPtr >= 1 && vibPtr <= snap.Tables.StL.Count);
            Assert.Equal((byte)0x82, snap.Tables.StL[vibPtr - 1]);
            Assert.Equal((byte)0x04, snap.Tables.StR[vibPtr - 1]);

            Assert.Equal(Gt2Constants.CmdPortaUp, snap.ChannelRows[0][1].Cmd);
            byte portaPtr = snap.ChannelRows[0][1].Data;
            Assert.True(portaPtr >= 1 && portaPtr <= snap.Tables.StL.Count);
            Assert.Equal((byte)0x00, snap.Tables.StL[portaPtr - 1]);
            Assert.Equal((byte)0x18, snap.Tables.StR[portaPtr - 1]);

            Assert.Equal(Gt2Constants.CmdSetFilterPtr, snap.ChannelRows[0][2].Cmd);
            byte filtPtr = snap.ChannelRows[0][2].Data;
            Assert.True(filtPtr >= 1 && filtPtr + 2 <= snap.Tables.FtL.Count);
            Assert.Equal(Gt2Constants.FilterLp, snap.Tables.FtL[filtPtr - 1]);
            Assert.Equal((byte)0x57, snap.Tables.FtR[filtPtr - 1]);
            Assert.Equal((byte)0x00, snap.Tables.FtL[filtPtr]);
            Assert.Equal((byte)0x68, snap.Tables.FtR[filtPtr]);

            Assert.Equal(Gt2Constants.CmdSetWave, snap.ChannelRows[0][3].Cmd);
            Assert.Equal((byte)0x41, snap.ChannelRows[0][3].Data);

            Assert.Equal(Gt2Constants.CmdSetFilterCutoff, snap.ChannelRows[0][4].Cmd);
            Assert.Equal((byte)0x80, snap.ChannelRows[0][4].Data);

            Assert.Equal(Gt2Constants.CmdFunkTempo, snap.ChannelRows[0][5].Cmd);
            byte swingPtr = snap.ChannelRows[0][5].Data;
            Assert.True(swingPtr >= 1 && swingPtr <= snap.Tables.StL.Count);
            Assert.Equal((byte)0x08, snap.Tables.StL[swingPtr - 1]);
            Assert.Equal((byte)0x04, snap.Tables.StR[swingPtr - 1]);

            // Export standalone song to .sng and verify SngReader reads back STBL, FTBL, 0x07, and 0x0C
            string sngPath = Path.Combine(_tempDir, "fx_assistant_scratch.sng");
            var opts = vm.Session.BuildPreviewOptions();
            opts.SngPath = sngPath;
            opts.Gt2RelocPath = Path.Combine(_tempDir, "missing_gt2reloc.exe");
            var convRes = new ConversionPipeline().Convert(opts, _ => { });
            Assert.True(File.Exists(convRes.SngPath));

            var parsed = SngReader.ReadFile(convRes.SngPath);
            Assert.Contains(Enumerable.Range(0, parsed.Tables.StL.Count),
                i => parsed.Tables.StL[i] == 0x82 && parsed.Tables.StR[i] == 0x04);
            Assert.Contains(Enumerable.Range(0, parsed.Tables.StL.Count),
                i => parsed.Tables.StL[i] == 0x00 && parsed.Tables.StR[i] == 0x18);
            Assert.Contains(Enumerable.Range(0, parsed.Tables.StL.Count),
                i => parsed.Tables.StL[i] == 0x08 && parsed.Tables.StR[i] == 0x04);
            Assert.Contains(Enumerable.Range(0, parsed.Tables.FtL.Count - 1),
                i => parsed.Tables.FtL[i] == Gt2Constants.FilterLp && parsed.Tables.FtR[i] == 0x57
                     && parsed.Tables.FtL[i + 1] == 0x00 && parsed.Tables.FtR[i + 1] == 0x68);

            Assert.Equal(Gt2Constants.CmdSetWave, parsed.ExpandedRows[0][3].Cmd);
            Assert.Equal((byte)0x41, parsed.ExpandedRows[0][3].Data);
            Assert.Equal(Gt2Constants.CmdSetFilterCutoff, parsed.ExpandedRows[0][4].Cmd);
            Assert.Equal((byte)0x80, parsed.ExpandedRows[0][4].Data);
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
    public async Task ResetAllOverrides_AndSubtuneOrSongSwitch_ResetBypassEditsStateCleanly()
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

            vm.Tracker.SelectCell(0, 0, TrackerSubColumn.Note);
            vm.Tracker.EditSetNote((byte)(Gt2Constants.NoteMin + 48), applyCurrentInst: true);
            vm.Tracker.BypassEdits = true;
            Assert.True(vm.Tracker.BypassEdits);
            Assert.True(vm.Session.BypassTrackerEdits);

            vm.Tracker.ResetAllOverrides();
            Assert.False(vm.Tracker.BypassEdits);
            Assert.False(vm.Session.BypassTrackerEdits);
            Assert.False(vm.Tracker.HasOverrides);

            // Now verify SwitchSubtuneAsync & CreateNewStandaloneSongAsync also reset BypassEdits
            await vm.Tracker.AddNewSubtuneAsync("Sub 2");
            vm.Tracker.BypassEdits = true;
            Assert.True(vm.Tracker.BypassEdits);
            await vm.Tracker.SwitchSubtuneAsync(0);
            Assert.False(vm.Tracker.BypassEdits);
            Assert.False(vm.Session.BypassTrackerEdits);

            vm.Tracker.BypassEdits = true;
            await vm.Tracker.CreateNewStandaloneSongAsync(bpm: 125.0, bars: 2, tsNum: 4);
            Assert.False(vm.Tracker.BypassEdits);
            Assert.False(vm.Session.BypassTrackerEdits);

            // Verify LoadProject on standalone .chipforge syncs BypassTrackerEdits & clears prior _bypassedEditedArrangement
            string projNormalPath = Path.Combine(_tempDir, "standalone_normal.chipforge");
            string projBypassPath = Path.Combine(_tempDir, "standalone_bypass.chipforge");
            vm.Session.SaveProject(projNormalPath);

            vm.Tracker.SelectCell(0, 0, TrackerSubColumn.Note);
            vm.Tracker.EditSetNote((byte)(Gt2Constants.NoteMin + 52), applyCurrentInst: true);
            vm.Tracker.BypassEdits = true;
            vm.Session.SaveProject(projBypassPath);

            // Active BypassEdits=true before loading standalone projNormal -> must reset to false & NOT leak old arrangement!
            await vm.Tracker.CreateNewStandaloneSongAsync(bpm: 140.0, bars: 2, tsNum: 4);
            vm.Tracker.SelectCell(0, 0, TrackerSubColumn.Note);
            vm.Tracker.EditSetNote((byte)(Gt2Constants.NoteMin + 60), applyCurrentInst: true);
            vm.Tracker.BypassEdits = true;
            Assert.True(vm.Tracker.BypassEdits);

            vm.Session.LoadProject(projNormalPath);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Tracker.BypassEdits);
            Assert.False(vm.Session.BypassTrackerEdits);
            Assert.Equal(125.0, vm.Session.StandaloneSong!.Bpm);

            // Loading project saved with BypassTrackerEdits=true -> Tracker.BypassEdits must sync to true
            vm.Session.LoadProject(projBypassPath);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Tracker.BypassEdits);
            Assert.True(vm.Session.BypassTrackerEdits);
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
    public async Task CtrlN_DefaultPlayableLaunch_AndDeBiasedStandaloneUi_WorkCleanly()
    {
        using var _ = new SettingsBackupScope();
        PreviewAudioService.ResetInstrumentCustomizations();
        PreviewAudioService.ClearSidInstruments();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            Assert.True(vm.AutoCreateBlankSongOnLaunch);
            Assert.False(vm.ShowCliPreview);
            Assert.Equal(Loc.Instance["StatusBarStandaloneHint"], vm.StatusBarContextText);

            // Empty SynthView exposes + Freehand CTA directly
            vm.ActiveWorkspace = Workspace.Synth;
            Dispatcher.UIThread.RunJobs();
            var synthView = win.GetVisualDescendants().OfType<SynthView>().Single();
            var emptyFreeBtn = synthView.FindControl<Button>("EmptyNewFreeBtn");
            Assert.NotNull(emptyFreeBtn);
            Assert.True(vm.Synth.ShowEmptyState);
            Assert.False(vm.Synth.ShowVariantRouting);
            Assert.False(vm.Synth.ShowSf2SpectrogramHint);

            // Interactive launch initializer creates playable song + switches to Tracker
            await vm.InitializeDefaultPlayableLaunchAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Session.HasActiveSong);
            Assert.True(vm.Session.IsStandaloneMode);
            Assert.False(vm.Session.HasUnsavedChanges);
            Assert.False(vm.ShowCliPreview);
            Assert.False(vm.Synth.ShowVariantRouting);
            Assert.NotEmpty(PreviewAudioService.LastSidInstruments);

            // Ctrl+N honors ConfirmDiscardChangesAsync when dirty
            vm.Session.MarkDirty();
            bool confirmCalled = false;
            vm.Actions.ConfirmDiscardChangesAsync = () =>
            {
                confirmCalled = true;
                return Task.FromResult(false);
            };
            var ctrlNCancel = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.N,
                KeyModifiers = KeyModifiers.Control,
            };
            win.RaiseEvent(ctrlNCancel);
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.True(ctrlNCancel.Handled);
            Assert.True(confirmCalled);

            // Confirming Ctrl+N creates a fresh standalone song and activates Tracker
            vm.ActiveWorkspace = Workspace.Project;
            vm.Actions.ConfirmDiscardChangesAsync = () => Task.FromResult(true);
            var ctrlNOk = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.N,
                KeyModifiers = KeyModifiers.Control,
            };
            win.RaiseEvent(ctrlNOk);
            Dispatcher.UIThread.RunJobs();
            for (int i = 0; i < 100 && !(vm.Session.IsStandaloneMode && vm.ActiveWorkspace == Workspace.Tracker); i++)
            {
                await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.True(ctrlNOk.Handled);
            Assert.Equal(Workspace.Tracker, vm.ActiveWorkspace);
            Assert.True(vm.Session.IsStandaloneMode);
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
    public async Task PatternScopedEdit_SubColumnSelection_WideModeHitTest_AndDockAssign_Work()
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

            var trk = vm.Tracker;
            trk.IsEditMode = true;
            trk.EditStep = 0;
            var view = win.GetVisualDescendants().OfType<TrackerView>().Single();
            var grid = view.FindControl<TrackerGridControl>("TrackerGrid")!;

            Assert.NotNull(trk.Snapshot);
            var orders0 = trk.Snapshot!.ChannelOrders[0];
            Assert.True(orders0.Count >= 2);
            int pat1Start = orders0[1].StartRow;
            Assert.True(pat1Start >= 4);

            void SeedCell(int ch, int row, int semitone, byte inst, byte cmd, byte data)
            {
                trk.FocusedInstrumentId = inst;
                trk.SelectCell(row, ch, TrackerSubColumn.Note);
                trk.EditSetNote((byte)(Gt2Constants.NoteMin + semitone), applyCurrentInst: true);
                trk.SelectCell(row, ch, TrackerSubColumn.FxCmd);
                trk.EditSetFx(cmd, data);
            }

            // Seed notes across pat0 (rows 0..2) and pat1 (pat1Start)
            SeedCell(0, 0, 36, 1, 0x06, 0x0F); // C-3 inst 1, SR=0F
            SeedCell(0, 1, 38, 1, 0, 0);
            SeedCell(0, 2, 40, 1, 0x06, 0xF0); // E-3 inst 1, SR=F0
            SeedCell(0, pat1Start, 48, 2, 0, 0); // Next pattern row 0
            SeedCell(1, 0, 43, 1, 0, 0);
            SeedCell(1, pat1Start, 55, 2, 0, 0);

            // 1. Pattern-bounded Ins / Shift+Back / Ctrl+Ins / Ctrl+Shift+Back must NOT touch pat1Start (next pattern)
            trk.SelectCell(0, 0, TrackerSubColumn.Note);
            grid.Focus();
            grid.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Insert });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Gt2Constants.NoteRest, trk.Snapshot!.ChannelRows[0][0].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 36), trk.Snapshot.ChannelRows[0][1].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 48), trk.Snapshot.ChannelRows[0][pat1Start].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 43), trk.Snapshot.ChannelRows[1][0].Note); // ch1 untouched

            grid.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Back,
                KeyModifiers = KeyModifiers.Shift,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((byte)(Gt2Constants.NoteMin + 36), trk.Snapshot!.ChannelRows[0][0].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 48), trk.Snapshot.ChannelRows[0][pat1Start].Note);

            // Ctrl+Insert shifts ch0..ch2 within pattern 0 only, leaving pat1Start untouched
            grid.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Insert,
                KeyModifiers = KeyModifiers.Control,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Gt2Constants.NoteRest, trk.Snapshot!.ChannelRows[0][0].Note);
            Assert.Equal(Gt2Constants.NoteRest, trk.Snapshot.ChannelRows[1][0].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 43), trk.Snapshot.ChannelRows[1][1].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 55), trk.Snapshot.ChannelRows[1][pat1Start].Note);

            // Restore with Ctrl+Shift+Back
            grid.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Back,
                KeyModifiers = KeyModifiers.Control | KeyModifiers.Shift,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((byte)(Gt2Constants.NoteMin + 36), trk.Snapshot!.ChannelRows[0][0].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 43), trk.Snapshot.ChannelRows[1][0].Note);

            // 2. Nibble-aware FX Interpolation (Ctrl+I) on 6xy SR: 60F -> 6F0
            trk.SelectCell(0, 0, TrackerSubColumn.FxCmd);
            trk.SelectCell(2, 0, TrackerSubColumn.FxDataLo, extendSelection: true);
            grid.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.I,
                KeyModifiers = KeyModifiers.Control,
            });
            Dispatcher.UIThread.RunJobs();
            var mid = trk.Snapshot!.ChannelRows[0][1];
            Assert.Equal(Gt2Constants.CmdSetSr, mid.Cmd);
            Assert.Equal(0x88, mid.Data);

            // 3. Sub-column selection (FX-only) Copy + Clear + Mix-Paste preserves Note & Inst
            trk.SelectCell(0, 0, TrackerSubColumn.FxCmd);
            trk.SelectCell(2, 0, TrackerSubColumn.FxDataLo, extendSelection: true);
            Assert.Equal(TrackerSelectionColumns.Fx, trk.SelectionColumnMask);
            trk.CopySelection();
            trk.ClearSelectionBlock();
            Assert.Equal((byte)(Gt2Constants.NoteMin + 36), trk.Snapshot!.ChannelRows[0][0].Note); // Note intact!
            Assert.Equal((byte)1, trk.Snapshot.ChannelRows[0][0].Inst); // Inst intact!
            Assert.Equal((byte)0, trk.Snapshot.ChannelRows[0][0].Cmd); // FX cleared!

            // Mix-Paste FX back onto ch1 (preserving existing FX on row 1 and filling row 2)
            SeedCell(1, 1, 45, 2, 0x0C, 0x40);
            Assert.Equal(Gt2Constants.NoteRest, trk.Snapshot!.ChannelRows[1][2].Note);
            Assert.Equal((byte)0, trk.Snapshot.ChannelRows[1][2].Cmd);
            trk.SelectCell(0, 1, TrackerSubColumn.Note);
            grid.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.V,
                KeyModifiers = KeyModifiers.Control | KeyModifiers.Shift,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Gt2Constants.CmdSetSr, trk.Snapshot!.ChannelRows[1][0].Cmd);
            Assert.Equal(0x0C, trk.Snapshot.ChannelRows[1][1].Cmd);
            Assert.Equal(0x40, trk.Snapshot.ChannelRows[1][1].Data);
            Assert.Equal(Gt2Constants.NoteRest, trk.Snapshot.ChannelRows[1][2].Note);
            Assert.Equal(Gt2Constants.CmdSetSr, trk.Snapshot.ChannelRows[1][2].Cmd);
            Assert.Equal((byte)0xF0, trk.Snapshot.ChannelRows[1][2].Data);

            // Full-cell Mix-Paste onto truly fresh unedited cell in pattern 1 (ch1, pat1Start+1, HasCellOverride == false)
            int untouchedRow = pat1Start + 1;
            Assert.False(trk.HasCellOverride(1, untouchedRow));
            Assert.Equal(Gt2Constants.NoteRest, trk.Snapshot.ChannelRows[1][untouchedRow].Note);
            trk.SelectCell(0, 0, TrackerSubColumn.Note);
            trk.SelectCell(0, 0, TrackerSubColumn.FxDataLo, extendSelection: true);
            trk.CopySelection();
            trk.ClearBlockSelection();
            trk.SelectCell(untouchedRow, 1, TrackerSubColumn.Note);
            grid.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.V,
                KeyModifiers = KeyModifiers.Control | KeyModifiers.Shift,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((byte)(Gt2Constants.NoteMin + 36), trk.Snapshot!.ChannelRows[1][untouchedRow].Note);
            Assert.Equal((byte)1, trk.Snapshot.ChannelRows[1][untouchedRow].Inst);
            // Reset untouchedRow cleanly so subsequent assertions remain isolated
            trk.SelectCell(untouchedRow, 1, TrackerSubColumn.Note);
            trk.EditClearCurrentSubColumn();
            trk.SelectCell(untouchedRow, 1, TrackerSubColumn.InstHi);
            trk.EditClearCurrentSubColumn();

            // 4. Ctrl+F: block fill when HasBlockSelection + clipboard flood inside pattern bounds (NOT touching pat1Start)
            SeedCell(2, 0, 60, 1, 0, 0);
            trk.SelectCell(0, 2, TrackerSubColumn.Note);
            trk.SelectCell(1, 2, TrackerSubColumn.FxDataLo, extendSelection: true);
            grid.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.F,
                KeyModifiers = KeyModifiers.Control,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((byte)(Gt2Constants.NoteMin + 60), trk.Snapshot!.ChannelRows[2][1].Note);

            // Reset row 1 to rest, copy rows 0..1, move to row 2 without block selection, Ctrl+F floods through pat1Start-1
            trk.SelectCell(1, 2, TrackerSubColumn.Note);
            trk.EditClearCurrentSubColumn();
            trk.SelectCell(0, 2, TrackerSubColumn.Note);
            trk.SelectCell(1, 2, TrackerSubColumn.FxDataLo, extendSelection: true);
            trk.CopySelection();
            trk.SelectCell(2, 2, TrackerSubColumn.Note); // clears block selection
            grid.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.F,
                KeyModifiers = KeyModifiers.Control,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((byte)(Gt2Constants.NoteMin + 60), trk.Snapshot!.ChannelRows[2][2].Note);
            Assert.Equal(Gt2Constants.NoteRest, trk.Snapshot.ChannelRows[2][3].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 60), trk.Snapshot.ChannelRows[2][pat1Start - 2].Note);
            Assert.Equal(Gt2Constants.NoteRest, trk.Snapshot.ChannelRows[2][pat1Start].Note);

            // 5. Ctrl+A 3-step cycle: active voice pattern -> all voices pattern -> current voice full song
            trk.SelectCell(0, 0, TrackerSubColumn.InstHi);
            grid.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.A, KeyModifiers = KeyModifiers.Control });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(TrackerSelectionColumns.All, trk.SelectionColumnMask);
            Assert.Equal(0, trk.SelectionAnchorChannel);
            Assert.Equal(0, trk.SelectedChannel);
            Assert.Equal(pat1Start - 1, trk.SelectedRow);

            grid.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.A, KeyModifiers = KeyModifiers.Control });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, trk.SelectionAnchorChannel);
            Assert.Equal(trk.Snapshot.TotalVoices - 1, trk.SelectedChannel);
            Assert.Equal(pat1Start - 1, trk.SelectedRow);

            grid.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.A, KeyModifiers = KeyModifiers.Control });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(trk.Snapshot.TotalRows - 1, trk.SelectedRow);

            // 6. IsWideMode HitTestSubColumn & GetSubColumnRect alignment
            grid.IsWideMode = true;
            var allSubs = new[]
            {
                TrackerSubColumn.Note, TrackerSubColumn.InstHi, TrackerSubColumn.InstLo,
                TrackerSubColumn.FxCmd, TrackerSubColumn.FxDataHi, TrackerSubColumn.FxDataLo
            };
            var rects = allSubs.Select(s => grid.GetSubColumnRect(0, 0, s)).ToArray();
            for (int i = 0; i < rects.Length - 1; i++)
                Assert.True(rects[i].Right <= rects[i + 1].Left + 0.01);
            foreach (var s in allSubs)
            {
                var r = grid.GetSubColumnRect(0, 0, s);
                Assert.Equal(s, grid.HitTestSubColumn((r.Left + r.Right) * 0.5));
            }

            // 7. ApplyInstToSelBtn / ApplyInstrumentFromDock(forceAssign: true) on Note column & block selection
            trk.SelectCell(0, 0, TrackerSubColumn.Note);
            trk.SelectCell(2, 0, TrackerSubColumn.Note, extendSelection: true);
            trk.FocusedInstrumentId = 2;
            var applyBtn = view.FindControl<Button>("ApplyInstToSelBtn")!;
            applyBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((byte)2, trk.Snapshot!.ChannelRows[0][0].Inst);
            Assert.Equal((byte)2, trk.Snapshot.ChannelRows[0][1].Inst);
            Assert.Equal((byte)2, trk.Snapshot.ChannelRows[0][2].Inst);

            // 8. GetActivePatternBounds & Ins/Del stay within a single patLen repetition when RepeatCount > 1
            trk.SetOrderSlotRepeat(0, 0, 2);
            Dispatcher.UIThread.RunJobs();
            int patLen = trk.Snapshot!.ChannelOrders[0][0].PatternLength;
            int nextSlotStart = trk.Snapshot.ChannelOrders[0][1].StartRow;
            Assert.Equal(patLen * 2, nextSlotStart);
            Assert.Equal((0, patLen - 1), TrackerViewModel.GetActivePatternBounds(trk.Snapshot, 0, 0));
            Assert.Equal((patLen, patLen * 2 - 1), TrackerViewModel.GetActivePatternBounds(trk.Snapshot, 0, patLen));

            SeedCell(0, nextSlotStart, 62, 2, 0, 0);
            trk.SelectCell(patLen, 0, TrackerSubColumn.Note);
            grid.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Insert });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Gt2Constants.NoteRest, trk.Snapshot!.ChannelRows[0][patLen].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 62), trk.Snapshot.ChannelRows[0][nextSlotStart].Note);

            grid.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Back,
                KeyModifiers = KeyModifiers.Shift,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((byte)(Gt2Constants.NoteMin + 62), trk.Snapshot!.ChannelRows[0][nextSlotStart].Note);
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
    public async Task TrackerTransportAndLiveMuteShortcuts_OperateWithoutRerender_AndSupportEmptyPlayback()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            await vm.Preview.SetSourceAsync(false, triggerRender: false);
            Assert.False(vm.Preview.IsSidPreview);
            var nonSidAlt = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.D2,
                KeyModifiers = KeyModifiers.Alt,
            };
            win.RaiseEvent(nonSidAlt);
            Assert.False(nonSidAlt.Handled);

            vm.ActiveWorkspace = Workspace.Tracker;
            await vm.Tracker.CreateNewStandaloneSongAsync(bpm: 120.0, bars: 4, tsNum: 4);
            Dispatcher.UIThread.RunJobs();

            var trk = vm.Tracker;
            var view = win.GetVisualDescendants().OfType<TrackerView>().Single();
            var grid = view.FindControl<TrackerGridControl>("TrackerGrid")!;
            var orderMatrix = view.FindControl<TrackerOrderMatrixControl>("OrderMatrix")!;

            // 1. A-03 + Ctrl+F5: empty blank song renders silent buffer & starts playback from start
            vm.Preview.Stop();
            var ctrlF5 = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.F5,
                KeyModifiers = KeyModifiers.Control,
            };
            win.RaiseEvent(ctrlF5);
            Assert.True(ctrlF5.Handled);
            for (int i = 0; i < 100 && (vm.Preview.IsRendering || PreviewAudioService.GetStatus().TotalFrames == 0); i++)
            {
                await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.True(PreviewAudioService.GetStatus().TotalFrames > 0);
            Assert.True(PreviewAudioService.GetStatus().IsPlaying);

            // 2. F9 / F10 / Alt+1..9 / Shift+Alt+1..9 toggle live mute mask instantaneously without re-render
            grid.Focus();
            Dispatcher.UIThread.RunJobs();
            trk.SelectCell(0, 0, TrackerSubColumn.Note);

            grid.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F9 });
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Preview.Channels[0].IsEnabled);
            Assert.Equal((ushort)0b001, vm.Preview.GetSidVoiceMuteMask());
            Assert.False(vm.Preview.IsRendering);

            grid.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F9 });
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Preview.Channels[0].IsEnabled);
            Assert.Equal((ushort)0, vm.Preview.GetSidVoiceMuteMask());

            grid.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F10 });
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Preview.Channels.Count >= 3);
            Assert.True(vm.Preview.Channels[0].IsEnabled);
            Assert.False(vm.Preview.Channels[1].IsEnabled);
            Assert.False(vm.Preview.Channels[2].IsEnabled);
            ushort allVoicesMask = (ushort)((1 << vm.Preview.Channels.Count) - 1);
            Assert.Equal((ushort)(allVoicesMask & ~1), vm.Preview.GetSidVoiceMuteMask());
            Assert.False(vm.Preview.IsRendering);

            grid.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F10 });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((ushort)0, vm.Preview.GetSidVoiceMuteMask());

            // Alt+2 mutes V2 (index 1); Shift+Alt+3 solos V3 (index 2) globally from MainWindow
            win.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.D2,
                KeyModifiers = KeyModifiers.Alt,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Preview.Channels[1].IsEnabled);
            Assert.Equal((ushort)0b010, vm.Preview.GetSidVoiceMuteMask());

            win.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.D3,
                KeyModifiers = KeyModifiers.Alt | KeyModifiers.Shift,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Preview.Channels[0].IsEnabled);
            Assert.False(vm.Preview.Channels[1].IsEnabled);
            Assert.True(vm.Preview.Channels[2].IsEnabled);
            Assert.Equal((ushort)(allVoicesMask & ~(1 << 2)), vm.Preview.GetSidVoiceMuteMask());

            win.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.D3,
                KeyModifiers = KeyModifiers.Alt | KeyModifiers.Shift,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((ushort)0, vm.Preview.GetSidVoiceMuteMask());

            // 3. Ctrl+L on TrackerGrid loops focused pattern in Patterns mode while OrderMatrix Ctrl+L still sets order loop point
            trk.ViewMode = TrackerViewMode.Patterns;
            trk.SelectCell(0, 0, TrackerSubColumn.Note);
            vm.Preview.ClearLoop();
            grid.Focus();
            Dispatcher.UIThread.RunJobs();
            grid.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.L,
                KeyModifiers = KeyModifiers.Control,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Preview.LoopEndSec > vm.Preview.LoopStartSec);

            orderMatrix.Focus();
            orderMatrix.FocusedOrderChannel = 0;
            orderMatrix.FocusedOrderSlotIndex = 1;
            Dispatcher.UIThread.RunJobs();
            orderMatrix.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.L,
                KeyModifiers = KeyModifiers.Control,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, trk.Snapshot!.ChannelLoopOrderIndices[0]);

            // 4. Shift+Escape Panic stops playback and releases held jam keys (and works across workspaces)
            var jamOffs = new List<int>();
            grid.JamNoteOffRequested += p => jamOffs.Add(p);
            trk.IsEditMode = false;
            grid.Focus();
            Dispatcher.UIThread.RunJobs();
            grid.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Z,
                PhysicalKey = PhysicalKey.Z,
            });
            var shiftEsc = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Escape,
                KeyModifiers = KeyModifiers.Shift,
            };
            win.RaiseEvent(shiftEsc);
            Dispatcher.UIThread.RunJobs();
            Assert.True(shiftEsc.Handled);
            Assert.False(PreviewAudioService.GetStatus().IsPlaying);
            Assert.Contains(60, jamOffs);

            vm.ActiveWorkspace = Workspace.Synth;
            await vm.Preview.PlayAsync();
            Assert.True(PreviewAudioService.GetStatus().IsPlaying);
            win.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Escape,
                KeyModifiers = KeyModifiers.Shift,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.False(PreviewAudioService.GetStatus().IsPlaying);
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
    public async Task Sid2AddressLock_TablesBudgetColorThresholds_AndPrgWarnings_Work()
    {
        using var scope = new SettingsBackupScope();
        var win = new MainWindow();
        string tmpDir = Path.Combine(Path.GetTempPath(), $"ChipForge_P2_5_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;

            // 1. Sid2Address is clamped to $D420 cleanly on TryBuildOptions & SettingsStore load boundary
            await vm.Tracker.CreateNewStandaloneSongAsync(bpm: 120.0, bars: 2, tsNum: 4);
            Dispatcher.UIThread.RunJobs();
            vm.Session.NumSidsIndex = 1;
            vm.Session.Sid2Address = "$D500";
            Assert.True(vm.Session.TryBuildOptions(out var builtOpts, out _));
            Assert.NotNull(builtOpts);
            Assert.Equal(DualSid.DefaultSid2Address, builtOpts!.Sid2Address);
            Assert.Equal("$D500", vm.Session.Sid2Address); // no re-entrant mutation inside TryBuildOptions
            ChipForge.Gui.State.SettingsStore.ApplyTo(
                new ChipForge.Gui.State.GuiToolSettings { Sid2Address = "0xD420" },
                vm.Session);
            Assert.Equal("$D420", vm.Session.Sid2Address);

            // 2. TABLES budget text includes ST and color-codes Amber (>=220) and Red (>=255)
            var neutralBrush = vm.Tracker.TablesStatusBrush;
            vm.Tracker.IsEditMode = true;
            vm.Tracker.SelectCell(0, 0, TrackerSubColumn.Note);
            vm.Tracker.EditSetNote((byte)(Gt2Constants.NoteMin + 36), applyCurrentInst: true);
            int stPtr = PreviewAudioService.EnsureSpeedTableRow(0x04, 0x12);
            vm.Tracker.SelectCell(0, 0, TrackerSubColumn.FxCmd);
            vm.Tracker.EditSetFx(Gt2Constants.CmdVibrato, (byte)stPtr);
            var inst1 = PreviewAudioService.LastSidInstruments.First(i => i.Id == 1);
            inst1.StPtr = (byte)stPtr;
            PreviewAudioService.MarkInstrumentCustomized(inst1);
            var amberSteps = Enumerable.Repeat(((byte)0x41, (byte)0x00), 224).Append(((byte)0xFF, (byte)0x00)).ToList();
            PreviewAudioService.SetInstrumentWavetableSteps(inst1, amberSteps);
            await vm.Preview.RenderAndLoadAsync(0.0, autoPlay: false);
            vm.Tracker.RefreshFromPreview();
            Dispatcher.UIThread.RunJobs();

            Assert.Contains("ST 1", vm.Tracker.TablesBudgetText, StringComparison.Ordinal);
            Assert.Contains("WT 225", vm.Tracker.TablesBudgetText, StringComparison.Ordinal);
            var amberBrush = vm.Tracker.TablesStatusBrush;
            Assert.NotEqual(neutralBrush, amberBrush);

            var redSteps = Enumerable.Repeat(((byte)0x41, (byte)0x00), 10).Append(((byte)0xFF, (byte)0x00)).ToList();
            PreviewAudioService.SetInstrumentWavetableSteps(inst1, redSteps);
            vm.Tracker.EditStep = 0;
            for (int k = 0; k < 85; k++)
            {
                int fPtr = PreviewAudioService.EnsureFilterTableEntry(false, Gt2Constants.FilterLp, (byte)(0x10 + k));
                Assert.True(fPtr > 0);
                vm.Tracker.SelectCell(k / 3, k % 3, TrackerSubColumn.FxCmd);
                vm.Tracker.EditSetFx(Gt2Constants.CmdSetFilterPtr, (byte)fPtr);
            }
            await vm.Preview.RenderAndLoadAsync(0.0, autoPlay: false);
            vm.Tracker.RefreshFromPreview();
            Dispatcher.UIThread.RunJobs();

            Assert.Contains("FT 255", vm.Tracker.TablesBudgetText, StringComparison.Ordinal);
            var redBrush = vm.Tracker.TablesStatusBrush;
            Assert.NotEqual(neutralBrush, redBrush);
            Assert.NotEqual(amberBrush, redBrush);

            // 3. ConversionController.ExportPrg surfaces multi-SID + multispeed + NTSC warnings
            string sidPath = Path.Combine(tmpDir, "warn.sid");
            string prgPath = Path.Combine(tmpDir, "warn.prg");
            byte[] psid = new byte[124 + 32];
            "PSID"u8.CopyTo(psid);
            psid[5] = 3; // version 3
            psid[7] = 124; // dataOffset
            psid[0x08] = 0x10; // initAddr = $1000
            psid[0x0A] = 0x10;
            psid[0x0B] = 0x03; // playAddr = $1003
            psid[0x77] = 0x08; // NTSC flag bit
            psid[0x7A] = 0x42; // 2nd SID @ $D420
            File.WriteAllBytes(sidPath, psid);

            vm.Conversion.LastSidPath = sidPath;
            vm.Session.Multispeed = 2;
            var res = vm.Conversion.ExportPrg(prgPath);
            Assert.True(res.Ok);
            Assert.True(File.Exists(prgPath));
            Assert.Contains("PrgWarnMultiSid", res.WarningKeys);
            Assert.Contains("PrgWarnMultispeed", res.WarningKeys);
            Assert.Contains("PrgWarnNtsc", res.WarningKeys);
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task PianoKeyboard_DynamicKeyHints_SwitchWithLanguage_AndInvalidate()
    {
        using var _ = new SettingsBackupScope();
        string origLang = Loc.Instance.CurrentLanguage;
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            await vm.Tracker.CreateNewStandaloneSongAsync(bpm: 120.0, bars: 2, tsNum: 4);
            vm.ActiveWorkspace = Workspace.Synth;
            Dispatcher.UIThread.RunJobs();

            var synthView = win.GetVisualDescendants().OfType<SynthView>().Single();
            var kb = synthView.FindControl<PianoKeyboard>("Keyboard");
            Assert.NotNull(kb);
            Assert.NotNull(kb!.GetVisualParent());
            Assert.True(kb.IsEffectivelyVisible);

            byte[] CaptureControlPixels(Control ctrl)
            {
                using var frame = win.CaptureRenderedFrame();
                Assert.NotNull(frame);
                Avalonia.Point origin = default;
                for (Avalonia.Visual? cur = ctrl; cur is not null && !ReferenceEquals(cur, win); cur = cur.GetVisualParent())
                    origin += cur.Bounds.Position;
                using var fb = frame!.Lock();
                byte[] full = new byte[fb.RowBytes * fb.Size.Height];
                System.Runtime.InteropServices.Marshal.Copy(fb.Address, full, 0, full.Length);
                int x = Math.Clamp((int)Math.Floor(origin.X), 0, Math.Max(0, fb.Size.Width - 1));
                int y = Math.Clamp((int)Math.Floor(origin.Y), 0, Math.Max(0, fb.Size.Height - 1));
                int w = Math.Clamp((int)Math.Floor(ctrl.Bounds.Width), 1, Math.Max(1, fb.Size.Width - x));
                int h = Math.Clamp((int)Math.Floor(ctrl.Bounds.Height), 1, Math.Max(1, fb.Size.Height - y));
                int rowBytes = w * 4;
                var px = new byte[rowBytes * h];
                for (int r = 0; r < h; r++)
                    Array.Copy(full, (y + r) * fb.RowBytes + x * 4, px, r * rowBytes, rowBytes);
                return px;
            }

            Loc.Instance.SetLanguage("de");
            Dispatcher.UIThread.RunJobs();
            Assert.True(PianoKeyboard.UsesQwertzLayout("de"));
            Assert.Equal("Y", PianoKeyboard.KeyHints[0]);
            Assert.Equal("Z", PianoKeyboard.KeyHints[21]);
            byte[] pxDe = CaptureControlPixels(kb);

            Loc.Instance.SetLanguage("hu");
            Dispatcher.UIThread.RunJobs();
            Assert.True(PianoKeyboard.UsesQwertzLayout("hu"));
            Assert.Equal("Y", PianoKeyboard.KeyHints[0]);
            Assert.Equal("Z", PianoKeyboard.KeyHints[21]);

            Loc.Instance.SetLanguage("en");
            Dispatcher.UIThread.RunJobs();
            Assert.False(PianoKeyboard.UsesQwertzLayout("en"));
            Assert.Equal("Z", PianoKeyboard.KeyHints[0]);
            Assert.Equal("Y", PianoKeyboard.KeyHints[21]);
            Assert.True(kb.IsEffectivelyVisible);
            byte[] pxEn = CaptureControlPixels(kb);
            Assert.False(pxDe.SequenceEqual(pxEn));

            Loc.Instance.SetLanguage("fr");
            Dispatcher.UIThread.RunJobs();
            Assert.False(PianoKeyboard.UsesQwertzLayout("fr"));
            Assert.Equal("Z", PianoKeyboard.KeyHints[0]);
            Assert.Equal("Y", PianoKeyboard.KeyHints[21]);
        }
        finally
        {
            Loc.Instance.SetLanguage(origLang);
            Dispatcher.UIThread.RunJobs();
            PreviewAudioService.Stop();
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task BundledExamples_LoadCleanly_AndFxStatusBarHintShowsOnFxColumn()
    {
        using var scope = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();
            var vm = win.ViewModel;

            var examples = ChipForge.Gui.State.ProjectSession.GetBundledExamplePaths();
            Assert.Equal(3, examples.Count);
            Assert.Contains(examples, p => Path.GetFileName(p) == "cyber_arp_1sid.chipforge");
            Assert.Contains(examples, p => Path.GetFileName(p) == "midnight_pulse_2sid.chipforge");
            Assert.Contains(examples, p => Path.GetFileName(p) == "chiptune_march.sng");

            var projectView = win.GetVisualDescendants().OfType<ProjectView>().Single();
            var quickPanel = projectView.FindControl<WrapPanel>("QuickExamplesPanel");
            Assert.NotNull(quickPanel);
            Assert.Equal(3, quickPanel!.Children.Count);

            foreach (string exPath in examples)
            {
                await vm.Actions.OpenExampleAsync(exPath);
                Dispatcher.UIThread.RunJobs();
                Assert.True(vm.Session.HasActiveSong, $"HasActiveSong false after loading {exPath}");
                Assert.True(vm.Tracker.HasSnapshot, $"HasSnapshot false after loading {exPath}");
                Assert.NotNull(vm.Tracker.Snapshot);
                Assert.True(vm.Tracker.Snapshot!.TotalRows > 0, $"Empty snapshot for {exPath}");
                Assert.Equal(Workspace.Tracker, vm.ActiveWorkspace);
                vm.Session.ClearDirty();
            }

            vm.Tracker.SelectCell(0, 0, TrackerSubColumn.FxCmd);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Loc.Instance["StatusBarTrackerFxHint"], vm.StatusBarContextText);

            vm.Tracker.SelectCell(0, 0, TrackerSubColumn.Note);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Loc.Instance["StatusBarStandaloneHint"], vm.StatusBarContextText);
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
}
