using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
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
        File.WriteAllBytes(midiPath, BuildSmfType0CMajorArp());

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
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
            Assert.Equal(
                vm.Conversion.CanPlayVsid || vm.Conversion.CanOpenGt2 || vm.Conversion.CanPlayU64,
                vm.Conversion.CanPlayAny);
            Assert.Equal(0, vm.Log.ErrorCount);
            Assert.Contains("-> SNG:", vm.Log.ExportText(visibleOnly: false));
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
