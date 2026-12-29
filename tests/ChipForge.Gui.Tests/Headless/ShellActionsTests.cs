using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using ChipForge.Gui.Services;
using ChipForge.Gui.ViewModels;
using Xunit;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class ShellActionsTests : IDisposable
{
    private readonly string _tempDir;

    public ShellActionsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_ActionsTests_{Guid.NewGuid():N}");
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

    private static byte[] BuildTestMidi()
    {
        var track = new List<byte>
        {
            0x00, 0xFF, 0x58, 0x04, 0x04, 0x02, 0x18, 0x08,
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,
            0x00, 0xC0, 0x00,
            0x00, 0x90, 0x3C, 0x64,
            0x60, 0x80, 0x3C, 0x40,
            0x00, 0xFF, 0x2F, 0x00,
        };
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

    private static SidFontFile BuildMinimalSidFont() => new()
    {
        Manifest = new SidFontManifest
        {
            FormatVersion = SidFontArchive.FormatVersion,
            Id = "actions_test_pack",
            Name = "Actions Test Pack",
            PrimaryChip = "8580",
            Multispeed = 1,
            DefaultProfile = "8580_1x",
            Profiles = ["8580_1x"],
            SupportedChipProfiles = [["8580"]],
        },
        Bank = new SidFontBank
        {
            Entries =
            [
                new SidFontEntry
                {
                    Id = "gm:000",
                    Name = "Acoustic Grand Piano",
                    Category = "melodic",
                    GmProgram = 0,
                    Cells =
                    [
                        new SidFontCell
                        {
                            Register = "mid",
                            Duration = "long",
                            VelocityBand = "mid",
                            Articulation = "retrigger",
                            Tiers =
                            [
                                new SidFontTier
                                {
                                    Kind = SidFontTierKinds.Dry1v,
                                    Voices = 1,
                                    Chips = ["8580"],
                                    Loss = 0.25f,
                                    Layers =
                                    [
                                        new SidFontLayer
                                        {
                                            Chip = "8580",
                                            LayerVol = 15,
                                            Genome = new SidFontGenomeData
                                            {
                                                Ad = 0x09,
                                                Sr = 0xA8,
                                                PtInit = 0x0800,
                                                WtRows = [new SidFontWtRow(0x41, 0x00)],
                                            },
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
    };

    private static string FindBundledExampleSng()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Examples", "chiptune_march.sng");
        Assert.True(File.Exists(path), $"Expected bundled example at {path}");
        return path;
    }

    [AvaloniaFact]
    public async Task OnDragOverAndOnDropAsync_RouteAllSupportedFileTypesAndFolder()
    {
        using var _ = new SettingsBackupScope();
        string sf2Path = Path.Combine(_tempDir, "test.sf2");
        string midiPath = Path.Combine(_tempDir, "drop_test.mid");
        string sidFontPath = Path.Combine(_tempDir, "drop_test.sidfont");
        string sngPath = Path.Combine(_tempDir, "drop_test.sng");
        string projPath = Path.Combine(_tempDir, "drop_test.chipforge");
        string txtPath = Path.Combine(_tempDir, "notes.txt");
        string batchDir = Path.Combine(_tempDir, "batch_folder");

        File.WriteAllText(sf2Path, "RIFF");
        File.WriteAllBytes(midiPath, BuildTestMidi());
        SidFontArchive.Save(sidFontPath, BuildMinimalSidFont());
        File.Copy(FindBundledExampleSng(), sngPath);
        File.WriteAllText(txtPath, "hello");
        Directory.CreateDirectory(batchDir);

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.Actions.ConfirmDiscardChangesAsync = () => Task.FromResult(true);

            // Save a valid .chipforge project for drop testing
            vm.Session.StartNewStandaloneSong(bpm: 125.0, bars: 2, tsNum: 4);
            vm.Session.SaveProject(projPath);
            vm.Session.ClearDirty();

            // 1. OnDragOver with empty DataTransfer -> None
            var emptyDt = new DataTransfer();
            var emptyDrag = new DragEventArgs(DragDrop.DragOverEvent, emptyDt, win, new Point(10, 10), KeyModifiers.None);
            ShellActions.OnDragOver(emptyDrag);
            Assert.Equal(DragDropEffects.None, emptyDrag.DragEffects);

            // 2. OnDragOver with file DataTransfer -> Copy
            var sf2Storage = await win.StorageProvider.TryGetFileFromPathAsync(new Uri(sf2Path));
            Assert.NotNull(sf2Storage);
            var fileDt = new DataTransfer();
            fileDt.Add(DataTransferItem.CreateFile(sf2Storage!));
            var fileDrag = new DragEventArgs(DragDrop.DragOverEvent, fileDt, win, new Point(10, 10), KeyModifiers.None);
            ShellActions.OnDragOver(fileDrag);
            Assert.Equal(DragDropEffects.Copy, fileDrag.DragEffects);

            async Task DropPathAsync(string path, bool isFolder = false)
            {
                var dt = new DataTransfer();
                if (isFolder)
                {
                    var folder = await win.StorageProvider.TryGetFolderFromPathAsync(new Uri(path));
                    Assert.NotNull(folder);
                    dt.Add(DataTransferItem.CreateFile(folder!));
                }
                else
                {
                    var file = await win.StorageProvider.TryGetFileFromPathAsync(new Uri(path));
                    Assert.NotNull(file);
                    dt.Add(DataTransferItem.CreateFile(file!));
                }
                var dropArgs = new DragEventArgs(DragDrop.DropEvent, dt, win, new Point(10, 10), KeyModifiers.None);
                await vm.Actions.OnDropAsync(dropArgs);
                Dispatcher.UIThread.RunJobs();
            }

            // Drop .sf2
            await DropPathAsync(sf2Path);
            Assert.True(vm.Session.Autotune);
            Assert.Equal(sf2Path, vm.Session.SoundFontPath);

            // Drop .mid
            await DropPathAsync(midiPath);
            Assert.Equal(midiPath, vm.Session.InputPath);
            Assert.False(vm.Session.HasUnsavedChanges);

            // Drop .sidfont
            await DropPathAsync(sidFontPath);
            Assert.Equal(Workspace.SidFont, vm.ActiveWorkspace);
            Assert.True(vm.SidFont.HasPacks);

            // Drop .sng
            await DropPathAsync(sngPath);
            Assert.Equal(Workspace.Tracker, vm.ActiveWorkspace);

            // Drop .chipforge
            await DropPathAsync(projPath);
            Assert.Equal(projPath, vm.Session.ActiveProjectPath);

            // Drop folder -> batch input on Project workspace
            await DropPathAsync(batchDir, isFolder: true);
            Assert.True(vm.Session.IsBatch);
            Assert.Equal(batchDir, vm.Session.InputPath);
            Assert.Equal(Workspace.Project, vm.ActiveWorkspace);

            // Drop unsupported extension -> toast message without throwing
            await DropPathAsync(txtPath);
            Assert.True(vm.IsToastVisible);
            Assert.Contains("notes.txt", vm.ToastMessage);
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

    [AvaloniaFact]
    public async Task OpenRecentSaveProjectExportPrgAndSanitizeFileName_WorkAcrossAllPaths()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "recent.mid");
        string sngPath = Path.Combine(_tempDir, "recent.sng");
        string sidFontPath = Path.Combine(_tempDir, "recent.sidfont");
        string projPath = Path.Combine(_tempDir, "recent.chipforge");
        string badSidPath = Path.Combine(_tempDir, "invalid.sid");

        File.WriteAllBytes(midiPath, BuildTestMidi());
        File.Copy(FindBundledExampleSng(), sngPath);
        SidFontArchive.Save(sidFontPath, BuildMinimalSidFont());
        File.WriteAllText(badSidPath, "NOT_A_PSID_FILE");

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.Actions.ConfirmDiscardChangesAsync = () => Task.FromResult(true);

            // 1. OpenRecentFileAsync: missing file
            await vm.Actions.OpenRecentFileAsync(Path.Combine(_tempDir, "missing.mid"));
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsToastVisible);

            // 2. OpenRecentFileAsync: .mid, .sng, .sidfont, .chipforge
            await vm.Actions.OpenRecentFileAsync(midiPath);
            Assert.Equal(midiPath, vm.Session.InputPath);

            await vm.Actions.OpenRecentFileAsync(sngPath);
            Assert.Equal(Workspace.Tracker, vm.ActiveWorkspace);

            await vm.Actions.OpenRecentFileAsync(sidFontPath);
            Assert.Equal(Workspace.SidFont, vm.ActiveWorkspace);

            vm.Session.SaveProject(projPath);
            vm.Session.ClearDirty();
            vm.Session.StartNewStandaloneSong(bpm: 140.0, bars: 2, tsNum: 4);
            await vm.Actions.OpenRecentFileAsync(projPath);
            Assert.Equal(projPath, vm.Session.ActiveProjectPath);
            Assert.False(vm.Session.HasUnsavedChanges);

            // 3. SaveProjectAsync: direct save when directory exists
            vm.Session.SongTitle = "Updated Title";
            Assert.True(await vm.Actions.SaveProjectAsync());
            Assert.False(vm.Session.HasUnsavedChanges);

            // SaveProjectAsync fallback to SaveProjectAsAsync when directory does not exist (returns false from headless null picker)
            vm.Session.ActiveProjectPath = Path.Combine(_tempDir, "non_existent_dir", "missing.chipforge");
            Assert.False(await vm.Actions.SaveProjectAsync());

            // 4. ExportPrgAsync precheck error path on invalid PSID
            vm.Conversion.LastSidPath = badSidPath;
            int prevErrors = vm.Log.ErrorCount;
            await vm.Actions.ExportPrgAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Log.ErrorCount > prevErrors);
            Assert.True(vm.IsToastVisible);

            // 5. SanitizeFileName removes invalid characters & handles blanks
            var sanitizeMethod = typeof(ShellActions).GetMethod("SanitizeFileName", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(sanitizeMethod);
            Assert.Equal("untitled_sid", sanitizeMethod!.Invoke(null, ["   "]));
            string sanitized = Assert.IsType<string>(sanitizeMethod.Invoke(null, ["My:Song*Name?"]));
            Assert.DoesNotContain(':', sanitized);
            Assert.DoesNotContain('*', sanitized);
            Assert.DoesNotContain('?', sanitized);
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
