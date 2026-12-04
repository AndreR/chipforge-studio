using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;

namespace ChipForge.Gui.Tests.Headless;

public sealed class ErrorHandlingTests : IDisposable
{
    private readonly string _tempDir;

    public ErrorHandlingTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Midi2Sid_ErrTests_{Guid.NewGuid():N}");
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
    public async Task CorruptInputs_FailGracefully_AndClearDirtyStaysFalseOnMainViewModel()
    {
        using var _ = new SettingsBackupScope();
        string badSidFont = Path.Combine(_tempDir, "corrupt.sidfont");
        string badSng = Path.Combine(_tempDir, "corrupt.sng");
        string badMidi = Path.Combine(_tempDir, "corrupt.mid");
        string badProj = Path.Combine(_tempDir, "corrupt.m2sproj");

        File.WriteAllText(badSidFont, "NOT_A_ZIP_SIDFONT");
        File.WriteAllText(badSng, "BAD_SNG_HEADER_DATA");
        File.WriteAllText(badMidi, "BAD_MIDI_DATA");
        File.WriteAllText(badProj, "{ not valid json !!!");

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;

            // 1. Corrupt .sidfont -> sets HasError cleanly without crashing
            vm.SidFont.ClearPacks();
            vm.SidFont.LoadPackFile(badSidFont, append: false);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.SidFont.HasError);
            Assert.False(string.IsNullOrWhiteSpace(vm.SidFont.ErrorMessage));
            Assert.False(vm.SidFont.HasPacks);

            // 2. Corrupt .sng -> throws expected InvalidDataException without overwriting current snapshot/session
            var prevSnapshot = vm.Tracker.Snapshot;
            await Assert.ThrowsAnyAsync<InvalidDataException>(() => vm.Tracker.ImportSngFileAsync(badSng));
            Assert.Same(prevSnapshot, vm.Tracker.Snapshot);
            Assert.NotEqual(badSng, vm.Session.StandaloneSong?.ImportedSngPath);

            // 3. Corrupt .mid -> handled gracefully without unhandled crash
            vm.Session.SetMidiInput(badMidi);
            await vm.Session.RegenerateDefaultPlanAsync(markEdited: false);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Tracks.HasTracks);
            Assert.False(vm.Arrangement.HasPlan);

            // 4. Corrupt .m2sproj -> throws clean JsonException without corrupting existing session state
            vm.Session.StartNewStandaloneSong(bpm: 128.0, bars: 4, tsNum: 4);
            vm.Session.StrophesIndex = 3;
            Assert.ThrowsAny<JsonException>(() => vm.Session.LoadProject(badProj));
            Assert.True(vm.Session.IsStandaloneMode);
            Assert.Equal(3, vm.Session.StrophesIndex);

            // 5. Verify fixed ProjectSession.ClearDirty() stays false on full MainViewModel with HasActiveSong == true
            Assert.True(vm.Session.HasActiveSong);
            vm.Session.ClearDirty();
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Session.HasUnsavedChanges);
        }
        finally
        {
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
