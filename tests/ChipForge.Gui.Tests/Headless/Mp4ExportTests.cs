using System;
using System.Collections.Generic;
using System.IO;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using ChipForge.Core;
using ChipForge.Gui.Shell;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class Mp4ExportTests
{
    [AvaloniaFact]
    public void Mp4ExportWindow_SwitchesModesAndResolutionPresets()
    {
        using var _ = new SettingsBackupScope();
        var vm = new MainViewModel();
        var win = new Mp4ExportWindow(vm);
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.True(win.IsVisible);

            // Switch to Stage mode
            win.ModeStageBtn.IsChecked = true;
            win.ModeStageBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(win.StageOptionsPanel.IsVisible);

            // Switch to Custom resolution
            win.ResolutionCombo.SelectedIndex = 6;
            Dispatcher.UIThread.RunJobs();
            Assert.True(win.CustomSizePanel.IsVisible);

            // Switch back to Compact Visualizer
            win.ModeCompactBtn.IsChecked = true;
            win.ModeCompactBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.False(win.StageOptionsPanel.IsVisible);
        }
        finally
        {
            win.Close();
            Dispatcher.UIThread.RunJobs();
            vm.Shutdown();
        }
    }

    [AvaloniaFact]
    public void SidVideoExporter_ExportsCompactAndStageMp4Cleanly()
    {
        using var _ = new SettingsBackupScope();
        var vm = new MainViewModel();
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_mp4_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            vm.Session.StartNewStandaloneSong(bpm: 120.0, bars: 1, tsNum: 4, tsDen: 4, rowsPerBeat: 4);
            uint sr = 44100;
            int frames = (int)(sr * 0.35);
            float[] pcm = new float[frames * 2];
            for (int i = 0; i < frames; i++)
            {
                float s = 0.25f * MathF.Sin(2f * MathF.PI * 440f * i / sr);
                pcm[i * 2] = s;
                pcm[i * 2 + 1] = s;
            }
            PreviewAudioService.LoadStereoPcmAndPlay(pcm, sr);
            PreviewAudioService.Stop();

            string compactPath = Path.Combine(tmpDir, "compact.mp4");
            string stagePath = Path.Combine(tmpDir, "stage.mp4");
            bool useNvenc = SidVideoExporter.IsNvencAvailable();
            IReadOnlyList<PreviewNoteEvent> timeline =
            [
                new PreviewNoteEvent(0.0, 0.3, 0, 60, 0x20, 0, 1, "Lead"),
                new PreviewNoteEvent(0.0, 0.3, 1, 48, 0x40, 0, 2, "Bass"),
            ];

            SidVideoExporter.ExportMp4(
                compactPath,
                voiceCount: 3,
                timeline: timeline,
                options: new VideoExportOptions(
                    Mode: VideoExportMode.CompactVisualizer,
                    Width: 640,
                    Height: 360,
                    Fps: 15,
                    UseCudaNvenc: useNvenc,
                    QualityCrf: 23));

            Assert.True(File.Exists(compactPath));
            Assert.True(new FileInfo(compactPath).Length > 1024);

            SidVideoExporter.ExportMp4(
                stagePath,
                voiceCount: 3,
                timeline: timeline,
                options: new VideoExportOptions(
                    Mode: VideoExportMode.Stage,
                    Width: 960,
                    Height: 540,
                    Fps: 15,
                    UseCudaNvenc: useNvenc,
                    QualityCrf: 23,
                    StageConfig: new ScopeStageView.OfflineStageConfig(
                        ShowHud: true,
                        StageGlow: true,
                        ShowVfd: true,
                        VfdLocalizeFilters: false,
                        ShowChipBus: true,
                        ShowRoll: true,
                        ShowSpectrum: true,
                        SwapSid23: false,
                        TargetFps: 15,
                        HideHeader: true)),
                stageVm: vm,
                chipCount: 1,
                isSidPreview: true);

            Assert.True(File.Exists(stagePath));
            Assert.True(new FileInfo(stagePath).Length > 1024);

            // Verify neither compact.mp4 nor stage.mp4 is an all-black frame
            AssertNonBlackVideoFrame(compactPath, 640, 360);
            AssertNonBlackVideoFrame(stagePath, 960, 540);
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            Dispatcher.UIThread.RunJobs();
            vm.Shutdown();
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private static void AssertNonBlackVideoFrame(string mp4Path, int w, int h)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "ffmpeg",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(mp4Path);
        psi.ArgumentList.Add("-vframes");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("rawvideo");
        psi.ArgumentList.Add("-pix_fmt");
        psi.ArgumentList.Add("rgb24");
        psi.ArgumentList.Add("-");

        using var proc = System.Diagnostics.Process.Start(psi)!;
        using var ms = new MemoryStream();
        proc.StandardOutput.BaseStream.CopyTo(ms);
        proc.WaitForExit();
        byte[] rgb = ms.ToArray();
        Assert.Equal(w * h * 3, rgb.Length);

        int brightPixels = 0;
        for (int i = 0; i < rgb.Length; i += 3)
        {
            if (rgb[i] > 24 || rgb[i + 1] > 24 || rgb[i + 2] > 24)
                brightPixels++;
        }
        Assert.True(brightPixels > 500, $"Video {Path.GetFileName(mp4Path)} appears black (brightPixels={brightPixels}).");
    }
}
