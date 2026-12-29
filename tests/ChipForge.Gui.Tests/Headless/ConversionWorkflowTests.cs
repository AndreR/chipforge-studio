using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class ConversionWorkflowTests : IDisposable
{
    private readonly string _tempDir;

    public ConversionWorkflowTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Midi2Sid_ConvTests_{Guid.NewGuid():N}");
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
    public async Task ConvertAsync_ProducesValidSngAndUpdatesControllerAndLogCleanly()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "convert_test.mid");
        string sngPath = Path.Combine(_tempDir, "convert_test_out.sng");
        File.WriteAllBytes(midiPath, GuiTestFixtures.BuildSmfType0CMajorArp());

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.Session.Gt2ExePath = "";
            vm.Session.VsidPath = "";
            vm.Session.Ultimate64Host = "";
            vm.Session.SetMidiInput(midiPath);
            vm.Session.OutputPath = sngPath;
            Dispatcher.UIThread.RunJobs();

            await vm.Conversion.ConvertAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.True(File.Exists(sngPath), $"Expected converted .sng file at {sngPath}");
            Assert.True(new FileInfo(sngPath).Length > 0);
            Assert.True(vm.Conversion.HasResult);
            Assert.NotNull(vm.Conversion.LastResult);
            Assert.Equal(sngPath, vm.Conversion.LastSngPath);
            Assert.True(vm.Conversion.CanOpenFolder);
            Assert.True(vm.Conversion.CanExportAny);
            Assert.False(vm.Conversion.CanOpenGt2);
            Assert.False(vm.Conversion.CanPlayVsid);
            Assert.False(vm.Conversion.CanPlayU64);
            Assert.False(vm.Conversion.CanPlayAny);
            Assert.Equal(0, vm.Log.ErrorCount);
            Assert.Contains("-> SNG:", vm.Log.ExportText(visibleOnly: false));

            string dummyGt2 = Path.Combine(_tempDir, "gt2_dummy.exe");
            File.WriteAllBytes(dummyGt2, [0x4D, 0x5A]);
            vm.Session.Gt2ExePath = dummyGt2;
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Conversion.CanOpenGt2);
            Assert.True(vm.Conversion.CanPlayAny);

            vm.Session.Gt2ExePath = "";
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Conversion.CanOpenGt2);
            Assert.False(vm.Conversion.CanPlayAny);

            if (!string.IsNullOrWhiteSpace(vm.Conversion.LastSidPath) && File.Exists(vm.Conversion.LastSidPath))
            {
                vm.Session.Ultimate64Host = "127.0.0.1";
                Dispatcher.UIThread.RunJobs();
                Assert.True(vm.Conversion.CanPlayU64);
                Assert.True(vm.Conversion.CanPlayAny);
            }
        }
        finally
        {
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
