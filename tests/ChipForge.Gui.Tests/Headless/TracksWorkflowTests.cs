using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using ChipForge.Gui.ViewModels;
using Xunit;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class TracksWorkflowTests : IDisposable
{
    private readonly string _tempDir;

    public TracksWorkflowTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_TracksTests_{Guid.NewGuid():N}");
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

    private static byte[] BuildMultiTrackMidi()
    {
        static List<byte> MakeTrack(byte channel, byte program, byte[] pitches)
        {
            var t = new List<byte> { 0x00, (byte)(0xC0 | channel), program };
            foreach (byte p in pitches)
            {
                t.AddRange([0x00, (byte)(0x90 | channel), p, 0x64]);
                t.AddRange([0x83, 0x60, (byte)(0x80 | channel), p, 0x40]);
            }
            t.AddRange([0x00, 0xFF, 0x2F, 0x00]);
            return t;
        }

        var tempoTrack = new List<byte>
        {
            0x00, 0xFF, 0x58, 0x04, 0x04, 0x02, 0x18, 0x08,
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,
            0x00, 0xFF, 0x2F, 0x00,
        };
        var t1 = MakeTrack(0, 0, [72, 76, 79]);    // Piano (high)
        var t2 = MakeTrack(1, 48, [48, 52, 55]);   // Strings (low)
        var t3 = MakeTrack(9, 0, [36, 38, 42]);    // Ch10 Percussion

        var allTracks = new[] { tempoTrack, t1, t2, t3 };
        var midi = new List<byte>();
        midi.AddRange(Encoding.ASCII.GetBytes("MThd"));
        midi.AddRange([0x00, 0x00, 0x00, 0x06, 0x00, 0x01, 0x00, 0x04, 0x01, 0xE0]);
        foreach (var trk in allTracks)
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

    [AvaloniaFact]
    public void TracksViewModel_ProgramRoleUndoComboSelectionAndSidFontAssignment_WorkCleanly()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "multi_track.mid");
        File.WriteAllBytes(midiPath, BuildMultiTrackMidi());

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.Session.SetMidiInput(midiPath);
            Dispatcher.UIThread.RunJobs();

            var tracksVm = vm.Tracks;
            Assert.True(tracksVm.HasTracks);
            Assert.Equal(3, tracksVm.Tracks.Count);

            var piano = tracksVm.Tracks[0];
            var strings = tracksVm.Tracks[1];
            var drums = tracksVm.Tracks[2];

            // Percussion track cannot be selected for melodic combo
            Assert.True(piano.CanSelectForCombo);
            Assert.True(strings.CanSelectForCombo);
            Assert.False(drums.CanSelectForCombo);

            // Setting role to Percussion disqualifies track from combo; Undo restores it
            strings.RoleIndex = (int)TrackRoleOverride.Percussion;
            Assert.False(strings.CanSelectForCombo);
            Assert.True(vm.CanUndo);

            vm.Undo();
            Assert.Equal((int)TrackRoleOverride.Auto, tracksVm.Tracks[1].RoleIndex);
            Assert.True(tracksVm.Tracks[1].CanSelectForCombo);

            // ProgramIndex change + Undo + Redo
            int origProgIdx = tracksVm.Tracks[0].ProgramIndex;
            tracksVm.Tracks[0].ProgramIndex = 81; // GM 80 Lead 1 (square)
            Assert.Equal(81, tracksVm.Tracks[0].ProgramIndex);
            Assert.Equal(80, tracksVm.Tracks[0].Override.ProgramOverride);

            vm.Undo();
            Assert.Equal(origProgIdx, tracksVm.Tracks[0].ProgramIndex);
            Assert.Null(tracksVm.Tracks[0].Override.ProgramOverride);

            vm.Redo();
            Assert.Equal(81, tracksVm.Tracks[0].ProgramIndex);

            // Combo selection & RequestComboFromSelection event
            tracksVm.Tracks[0].IsSelectedForCombo = true;
            Assert.False(tracksVm.CanCreateComboFromSelection); // only 1 selected
            tracksVm.Tracks[1].IsSelectedForCombo = true;
            Assert.Equal(2, tracksVm.SelectedComboTrackCount);
            Assert.True(tracksVm.CanCreateComboFromSelection);

            IReadOnlyList<int>? requestedProgs = null;
            string? suggestedName = null;
            tracksVm.OpenComboComposerRequested += (progs, name) =>
            {
                requestedProgs = progs;
                suggestedName = name;
            };
            tracksVm.RequestComboFromSelection();
            Assert.NotNull(requestedProgs);
            Assert.Equal([80, 48], requestedProgs);
            Assert.Contains("+", suggestedName);

            // Manual SidFont assignment & ClearTrackSidFont (deterministic synthetic pack)
            string synthPackPath = Path.Combine(_tempDir, "tracks_synth.sidfont");
            ChipForge.Core.SidFont.SidFontArchive.Save(synthPackPath, new ChipForge.Core.SidFont.SidFontFile
            {
                Manifest = new ChipForge.Core.SidFont.SidFontManifest
                {
                    FormatVersion = ChipForge.Core.SidFont.SidFontArchive.FormatVersion,
                    Id = "tracks_synth",
                    Name = "Tracks Synth",
                    PrimaryChip = "8580",
                    Multispeed = 1,
                    DefaultProfile = "8580_1x",
                    Profiles = ["8580_1x"],
                    SupportedChipProfiles = [["8580"]],
                },
                Bank = new ChipForge.Core.SidFont.SidFontBank
                {
                    Entries =
                    [
                        new ChipForge.Core.SidFont.SidFontEntry
                        {
                            Id = "gm_000",
                            Name = "Acoustic Grand",
                            Category = "Piano",
                            GmProgram = 0,
                            Cells =
                            [
                                new ChipForge.Core.SidFont.SidFontCell
                                {
                                    Register = "mid",
                                    Duration = "short",
                                    VelocityBand = "mid",
                                    Articulation = "retrigger",
                                    Tiers =
                                    [
                                        new ChipForge.Core.SidFont.SidFontTier
                                        {
                                            Kind = ChipForge.Core.SidFont.SidFontTierKinds.Dry1v,
                                            Voices = 1,
                                            Loss = 0.5f,
                                            Layers =
                                            [
                                                new ChipForge.Core.SidFont.SidFontLayer
                                                {
                                                    Genome = new ChipForge.Core.SidFont.SidFontGenomeData { Ad = 0x09, Sr = 0xA8 },
                                                },
                                            ],
                                        },
                                    ],
                                },
                            ],
                        },
                    ],
                },
                ActiveProfile = "8580_1x",
            });
            vm.SidFont.LoadPackFile(synthPackPath, append: false);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.SidFont.HasPacks);
            Assert.NotEmpty(vm.SidFont.CategoryGroups);

            tracksVm.PickingForTrack = tracksVm.Tracks[0];
            Assert.True(tracksVm.IsPickingSidFont);
            tracksVm.AssignSidFontToPickingTrack(vm.SidFont);
            Assert.False(tracksVm.IsPickingSidFont);
            Assert.True(tracksVm.Tracks[0].HasManualSidFont);

            tracksVm.ClearTrackSidFont(tracksVm.Tracks[0]);
            Assert.False(tracksVm.Tracks[0].HasManualSidFont);

            // Solo & EnableAll
            tracksVm.Tracks[0].IsSolo = true;
            Assert.True(tracksVm.Tracks[0].IsSolo);
            Assert.True(tracksVm.Tracks[1].IsMuted);
            Assert.True(tracksVm.Tracks[2].IsMuted);
            tracksVm.EnableAll();
            Assert.All(tracksVm.Tracks, t => Assert.False(t.IsMuted));
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
