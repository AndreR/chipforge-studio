using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using ChipForge.Core;
using Xunit;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class PreviewControllerTests : IDisposable
{
    private readonly string _tempDir;

    public PreviewControllerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_PreviewTests_{Guid.NewGuid():N}");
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

    private static byte[] BuildTestMidi(int noteCount = 5)
    {
        var track = new List<byte>
        {
            0x00, 0xFF, 0x58, 0x04, 0x04, 0x02, 0x18, 0x08,
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,
            0x00, 0xC0, 0x00,
        };
        byte[] scale = [60, 64, 67, 72, 76];
        for (int i = 0; i < noteCount; i++)
        {
            byte note = scale[i % scale.Length];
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

    [AvaloniaFact]
    public async Task ExportWavSeekLoopAndSpeedScaling_BehaveAccurately()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "preview_test.mid");
        string wavPath = Path.Combine(_tempDir, "preview_export.wav");
        File.WriteAllBytes(midiPath, BuildTestMidi());

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            var preview = vm.Preview;
            vm.Session.SetMidiInput(midiPath);
            Dispatcher.UIThread.RunJobs();

            Assert.True(await preview.RenderAndLoadAsync(0.0, autoPlay: false));
            var st = PreviewAudioService.GetStatus();
            Assert.True(st.TotalFrames > 0);
            var bufferDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (PreviewAudioService.GetBufferedFrames() < st.TotalFrames && DateTime.UtcNow < bufferDeadline)
            {
                await Task.Delay(20);
            }
            Assert.True(
                PreviewAudioService.GetBufferedFrames() >= st.TotalFrames,
                $"Progressive preview buffering timed out at {PreviewAudioService.GetBufferedFrames()}/{st.TotalFrames} frames.");
            double dur = st.TotalSec;
            Assert.True(dur > 0.5);

            // 1. Seek clamping: negative, NaN, and past duration
            preview.Seek(-5.0);
            Assert.Equal(0.0, preview.PositionSec, 2);

            preview.Seek(double.NaN);
            Assert.Equal(0.0, preview.PositionSec, 2);

            preview.Seek(dur + 100.0);
            Assert.InRange(preview.PositionSec, dur - 0.05, dur + 0.05);

            // 2. SetLoopA / SetLoopB / SetLoop / ClearLoop
            preview.Seek(0.25);
            preview.SetLoopA();
            Assert.InRange(preview.LoopStartSec, 0.20, 0.30);
            Assert.Equal(0.0, preview.LoopEndSec, 3);
            Assert.StartsWith("A ", preview.LoopText, StringComparison.Ordinal);

            preview.Seek(0.75);
            preview.SetLoopB();
            Assert.InRange(preview.LoopEndSec, 0.70, 0.80);
            Assert.Contains("–", preview.LoopText, StringComparison.Ordinal);

            preview.SetLoop(0.10, 0.50);
            Assert.InRange(preview.LoopStartSec, 0.09, 0.11);
            Assert.InRange(preview.LoopEndSec, 0.49, 0.51);

            preview.ClearLoop();
            Assert.Equal(0.0, preview.LoopStartSec, 5);
            Assert.Equal(0.0, preview.LoopEndSec, 5);
            Assert.Equal("", preview.LoopText);

            // 3. SpeedPct raises PropertyChanged notifications (OnSpeedPctChanged clamps native PreviewAudioService.SetSpeed to [25..200])
            var speedEvents = new List<int>();
            preview.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(preview.SpeedPct))
                    speedEvents.Add(preview.SpeedPct);
            };
            preview.SpeedPct = 10;
            preview.SpeedPct = 350;
            preview.SpeedPct = 125;
            Assert.Equal([10, 350, 125], speedEvents);

            // 4. ExportWavAsync produces valid RIFF/WAVE header & non-zero audio payload
            await preview.ExportWavAsync(wavPath);
            Assert.False(preview.IsExporting);
            Assert.True(File.Exists(wavPath));
            byte[] bytes = File.ReadAllBytes(wavPath);
            Assert.True(bytes.Length > 44);
            Assert.Equal("RIFF", Encoding.ASCII.GetString(bytes, 0, 4));
            Assert.Equal("WAVE", Encoding.ASCII.GetString(bytes, 8, 4));
            Assert.Contains("[WAV] Exported", vm.Log.ExportText(visibleOnly: false));
        }
        finally
        {
            win.ViewModel.Preview.SpeedPct = 100;
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task StopDuringProgressiveRender_ClearsIncompleteBuffer_AndEnsureRenderedReRendersFullSong()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "long_progressive_test.mid");
        string wavPath = Path.Combine(_tempDir, "long_progressive_export.wav");
        File.WriteAllBytes(midiPath, BuildTestMidi(noteCount: 120));

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            var preview = vm.Preview;
            vm.Session.SetMidiInput(midiPath);
            Dispatcher.UIThread.RunJobs();

            Assert.True(await preview.RenderAndLoadAsync(0.0, autoPlay: true));
            var stBeforeStop = PreviewAudioService.GetStatus();
            Assert.True(stBeforeStop.TotalFrames > 44100 * 30);
            Assert.True(
                stBeforeStop.BufferedFrames < stBeforeStop.TotalFrames,
                $"Expected progressive render in progress after initial chunk, got {stBeforeStop.BufferedFrames}/{stBeforeStop.TotalFrames}");
            Assert.True(stBeforeStop.IsRendering);

            preview.Stop();
            var stAfterStop = PreviewAudioService.GetStatus();
            Assert.Equal(0UL, stAfterStop.TotalFrames);
            Assert.Equal(0UL, stAfterStop.BufferedFrames);
            Assert.False(stAfterStop.IsRendering);
            Assert.False(stAfterStop.IsBufferUsable);

            Assert.True(await preview.EnsureRenderedAsync());
            var stAfterEnsure = PreviewAudioService.GetStatus();
            Assert.True(stAfterEnsure.TotalFrames > 44100 * 30);
            Assert.True(stAfterEnsure.IsBufferUsable);

            await preview.ExportWavAsync(wavPath);
            Assert.True(File.Exists(wavPath));
            var bytes = File.ReadAllBytes(wavPath);
            Assert.Equal(44 + (long)stAfterEnsure.TotalFrames * 4, bytes.LongLength);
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
