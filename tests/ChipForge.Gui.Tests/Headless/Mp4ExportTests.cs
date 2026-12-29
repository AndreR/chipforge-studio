using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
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
            var compactOpts = win.BuildExportOptions();
            Assert.Equal(VideoExportMode.CompactVisualizer, compactOpts.Mode);
            Assert.Equal(1280, compactOpts.Width);
            Assert.Equal(720, compactOpts.Height);
            Assert.Equal(30, compactOpts.Fps);
            Assert.Equal(18, compactOpts.QualityCrf);
            Assert.Null(compactOpts.StageConfig);

            // Switch to Stage mode (defaults resolution to 1920x1080 and FPS to 60)
            win.ModeStageBtn.IsChecked = true;
            win.ModeStageBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(win.StageOptionsPanel.IsVisible);

            var stageOpts = win.BuildExportOptions();
            Assert.Equal(VideoExportMode.Stage, stageOpts.Mode);
            Assert.Equal(1920, stageOpts.Width);
            Assert.Equal(1080, stageOpts.Height);
            Assert.Equal(60, stageOpts.Fps);
            Assert.NotNull(stageOpts.StageConfig);
            Assert.Equal(60, stageOpts.StageConfig!.Value.TargetFps);

            // Switch to Custom resolution with odd dimensions (clamped to even), 50 fps, High CRF, CPU x264
            win.ResolutionCombo.SelectedIndex = 6;
            win.CustomWidthBox.Value = 1601;
            win.CustomHeightBox.Value = 901;
            win.FpsCombo.SelectedIndex = 2; // 50 fps (PAL)
            win.QualityCombo.SelectedIndex = 0; // High (CRF 15)
            win.CudaNvencCheck.IsChecked = false;
            Dispatcher.UIThread.RunJobs();
            Assert.True(win.CustomSizePanel.IsVisible);

            var customOpts = win.BuildExportOptions();
            Assert.Equal(1600, customOpts.Width);
            Assert.Equal(900, customOpts.Height);
            Assert.Equal(50, customOpts.Fps);
            Assert.Equal(15, customOpts.QualityCrf);
            Assert.False(customOpts.UseCudaNvenc);
            Assert.NotNull(customOpts.StageConfig);
            Assert.Equal(50, customOpts.StageConfig!.Value.TargetFps);

            // Switch back to Compact Visualizer
            win.ModeCompactBtn.IsChecked = true;
            win.ModeCompactBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.False(win.StageOptionsPanel.IsVisible);

            var backToCompactOpts = win.BuildExportOptions();
            Assert.Equal(VideoExportMode.CompactVisualizer, backToCompactOpts.Mode);
            Assert.Null(backToCompactOpts.StageConfig);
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

            string compactPath = Path.Combine(tmpDir, "compact_x264.mp4");
            string stagePath = Path.Combine(tmpDir, "stage_x264.mp4");
            IReadOnlyList<PreviewNoteEvent> timeline =
            [
                new PreviewNoteEvent(0.0, 0.3, 0, 60, 0x20, 0, 1, "Lead"),
                new PreviewNoteEvent(0.0, 0.3, 1, 48, 0x40, 0, 2, "Bass"),
            ];

            // Always verify CPU libx264 export deterministically regardless of host GPU
            SidVideoExporter.ExportMp4(
                compactPath,
                voiceCount: 3,
                timeline: timeline,
                options: new VideoExportOptions(
                    Mode: VideoExportMode.CompactVisualizer,
                    Width: 640,
                    Height: 360,
                    Fps: 15,
                    UseCudaNvenc: false,
                    QualityCrf: 23));

            Assert.True(File.Exists(compactPath));
            Assert.True(new FileInfo(compactPath).Length > 1024);
            AssertValidMp4Streams(compactPath, 640, 360);
            AssertNonBlackVideoFrame(compactPath, 640, 360, seekSec: 0.0);
            AssertNonBlackVideoFrame(compactPath, 640, 360, seekSec: 0.15);

            SidVideoExporter.ExportMp4(
                stagePath,
                voiceCount: 3,
                timeline: timeline,
                options: new VideoExportOptions(
                    Mode: VideoExportMode.Stage,
                    Width: 960,
                    Height: 540,
                    Fps: 15,
                    UseCudaNvenc: false,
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
            AssertValidMp4Streams(stagePath, 960, 540);
            AssertNonBlackVideoFrame(stagePath, 960, 540, seekSec: 0.0);
            AssertNonBlackVideoFrame(stagePath, 960, 540, seekSec: 0.15);

            if (SidVideoExporter.IsNvencAvailable())
            {
                string nvencPath = Path.Combine(tmpDir, "compact_nvenc.mp4");
                SidVideoExporter.ExportMp4(
                    nvencPath,
                    voiceCount: 3,
                    timeline: timeline,
                    options: new VideoExportOptions(
                        Mode: VideoExportMode.CompactVisualizer,
                        Width: 640,
                        Height: 360,
                        Fps: 15,
                        UseCudaNvenc: true,
                        QualityCrf: 23));

                Assert.True(File.Exists(nvencPath));
                AssertValidMp4Streams(nvencPath, 640, 360);
                AssertNonBlackVideoFrame(nvencPath, 640, 360, seekSec: 0.15);
            }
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

    private static void AssertValidMp4Streams(string mp4Path, int expectedW, int expectedH)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "ffprobe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-show_entries");
        psi.ArgumentList.Add("stream=codec_type,codec_name,width,height");
        psi.ArgumentList.Add("-show_entries");
        psi.ArgumentList.Add("format=duration");
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("json");
        psi.ArgumentList.Add(mp4Path);

        using var proc = System.Diagnostics.Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.Equal(0, proc.ExitCode);
        Assert.True(string.IsNullOrWhiteSpace(stderr), $"ffprobe reported errors: {stderr}");

        using var doc = JsonDocument.Parse(stdout);
        string? durationStr = doc.RootElement.GetProperty("format").GetProperty("duration").GetString();
        Assert.True(
            double.TryParse(durationStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double duration) && duration > 0.2,
            $"Expected MP4 duration > 0.2s for {Path.GetFileName(mp4Path)}, got '{durationStr}'.");

        bool hasH264Video = false;
        bool hasAacAudio = false;
        foreach (var stream in doc.RootElement.GetProperty("streams").EnumerateArray())
        {
            string? codecType = stream.GetProperty("codec_type").GetString();
            string? codecName = stream.GetProperty("codec_name").GetString();
            if (codecType == "video" && codecName == "h264")
            {
                Assert.Equal(expectedW, stream.GetProperty("width").GetInt32());
                Assert.Equal(expectedH, stream.GetProperty("height").GetInt32());
                hasH264Video = true;
            }
            else if (codecType == "audio" && codecName == "aac")
            {
                hasAacAudio = true;
            }
        }
        Assert.True(hasH264Video, $"Expected H.264 video stream in {Path.GetFileName(mp4Path)}.");
        Assert.True(hasAacAudio, $"Expected AAC audio stream in {Path.GetFileName(mp4Path)}.");
    }

    private static void AssertNonBlackVideoFrame(string mp4Path, int w, int h, double seekSec)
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
        if (seekSec > 0.0)
        {
            psi.ArgumentList.Add("-ss");
            psi.ArgumentList.Add(seekSec.ToString("F2", CultureInfo.InvariantCulture));
        }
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
        Assert.True(brightPixels > 500, $"Video {Path.GetFileName(mp4Path)} at t={seekSec:F2}s appears black (brightPixels={brightPixels}).");
    }
}
