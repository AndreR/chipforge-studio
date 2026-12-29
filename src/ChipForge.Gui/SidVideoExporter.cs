using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ChipForge.Core;
using ChipForge.Gui.Shell;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui;

public enum VideoExportMode
{
    CompactVisualizer = 0,
    Stage = 1,
}

public sealed record VideoExportOptions(
    VideoExportMode Mode = VideoExportMode.CompactVisualizer,
    int Width = 1280,
    int Height = 720,
    int Fps = 30,
    bool UseCudaNvenc = true,
    int QualityCrf = 18,
    ScopeStageView.OfflineStageConfig? StageConfig = null);

/// <summary>
/// Exports the currently loaded audio preview + either <see cref="SidVisualizerControl"/>
/// or <see cref="ScopeStageView"/> frames as an MP4 video via ffmpeg (CPU libx264 or CUDA h264_nvenc).
/// </summary>
public static class SidVideoExporter
{
    private static readonly Lazy<bool> NvencSupported = new(ProbeNvencSupport);

    public static bool IsNvencAvailable() => NvencSupported.Value;

    private static bool ProbeNvencSupport()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("lavfi");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add("nullsrc=s=256x256");
            psi.ArgumentList.Add("-frames:v");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-c:v");
            psi.ArgumentList.Add("h264_nvenc");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("null");
            psi.ArgumentList.Add("-");
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            if (!proc.WaitForExit(5000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            proc.WaitForExit();
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static void ExportMp4(
        string outMp4Path,
        int voiceCount,
        IReadOnlyList<PreviewNoteEvent> timeline,
        VideoExportOptions? options = null,
        MainViewModel? stageVm = null,
        int chipCount = 1,
        bool isSidPreview = true,
        IReadOnlySet<int>? mutedVoices = null,
        IProgress<(int Frame, int TotalFrames)>? progress = null,
        CancellationToken ct = default)
    {
        var opts = options ?? new VideoExportOptions();
        int width = Math.Max(320, opts.Width & ~1);
        int height = Math.Max(240, opts.Height & ~1);
        int fps = Math.Clamp(opts.Fps, 12, 120);
        int crf = Math.Clamp(opts.QualityCrf, 10, 35);
        bool useNvenc = opts.UseCudaNvenc && IsNvencAvailable();

        if (opts.Mode == VideoExportMode.Stage && stageVm is null)
            throw new ArgumentNullException(nameof(stageVm), "Stage export requires MainViewModel.");

        var st = PreviewAudioService.GetStatus();
        if (st.TotalFrames == 0 || st.SampleRate == 0)
            throw new InvalidOperationException("No audio buffer loaded for video export.");

        string tmpWav = Path.Combine(Path.GetTempPath(), $"m2s_vid_{Guid.NewGuid():N}.wav");
        ScopeStageView? stage = null;
        Window? hostWin = null;
        bool completed = false;
        try
        {
            if (!PreviewAudioService.ExportWav(tmpWav))
                throw new IOException("Failed to export temporary WAV audio.");

            var psi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("warning");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("rawvideo");
            psi.ArgumentList.Add("-pix_fmt");
            psi.ArgumentList.Add("bgra");
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add($"{width}x{height}");
            psi.ArgumentList.Add("-r");
            psi.ArgumentList.Add(fps.ToString());
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add("-");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(tmpWav);
            psi.ArgumentList.Add("-c:v");
            if (useNvenc)
            {
                psi.ArgumentList.Add("h264_nvenc");
                psi.ArgumentList.Add("-preset");
                psi.ArgumentList.Add("p4");
                psi.ArgumentList.Add("-rc");
                psi.ArgumentList.Add("vbr");
                psi.ArgumentList.Add("-cq");
                psi.ArgumentList.Add(crf.ToString());
                psi.ArgumentList.Add("-b:v");
                psi.ArgumentList.Add("0");
            }
            else
            {
                psi.ArgumentList.Add("libx264");
                psi.ArgumentList.Add("-preset");
                psi.ArgumentList.Add("fast");
                psi.ArgumentList.Add("-crf");
                psi.ArgumentList.Add(crf.ToString());
            }
            psi.ArgumentList.Add("-pix_fmt");
            psi.ArgumentList.Add("yuv420p");
            psi.ArgumentList.Add("-c:a");
            psi.ArgumentList.Add("aac");
            psi.ArgumentList.Add("-b:a");
            psi.ArgumentList.Add("192k");
            psi.ArgumentList.Add("-shortest");
            psi.ArgumentList.Add(outMp4Path);

            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Could not start ffmpeg. Ensure ffmpeg is on PATH.");
            var stderrLines = new StringBuilder();
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    lock (stderrLines)
                        stderrLines.AppendLine(e.Data);
                }
            };
            proc.BeginErrorReadLine();

            double totalSec = st.TotalSec;
            int totalVideoFrames = Math.Max(1, (int)Math.Ceiling(totalSec * fps));
            double dtSec = 1.0 / fps;
            int stride = width * 4;
            byte[] frameBytes = new byte[stride * height];

            SidVisualizerControl? vis = null;
            Dispatcher.UIThread.Invoke(() =>
            {
                if (opts.Mode == VideoExportMode.Stage)
                {
                    stage = new ScopeStageView
                    {
                        Width = width,
                        Height = height,
                    };
                    var cfg = opts.StageConfig ?? new ScopeStageView.OfflineStageConfig(
                        ShowHud: stageVm!.StageHud,
                        StageGlow: stageVm.StageGlow,
                        ShowVfd: stageVm.StageVfdMode,
                        VfdLocalizeFilters: stageVm.StageVfdLocalizeFilters,
                        ShowChipBus: stageVm.StageChipBus,
                        ShowRoll: stageVm.StageRoll,
                        ShowSpectrum: stageVm.StageSpectrum,
                        SwapSid23: stageVm.StageSwapSid23,
                        TargetFps: fps,
                        HideHeader: true);
                    stage.ConfigureOfflineExport(stageVm!, cfg);

                    hostWin = new Window
                    {
                        Width = width,
                        Height = height,
                        ShowInTaskbar = false,
                        WindowDecorations = WindowDecorations.None,
                        Content = stage,
                    };
                    hostWin.ApplyTemplate();
                    hostWin.Measure(new Size(width, height));
                    hostWin.Arrange(new Rect(0, 0, width, height));
                    hostWin.UpdateLayout();
                }
                else
                {
                    vis = new SidVisualizerControl
                    {
                        Width = width,
                        Height = height,
                    };
                    vis.Measure(new Size(width, height));
                    vis.Arrange(new Rect(0, 0, width, height));
                    vis.UpdateLayout();
                }
            });

            using var rtb = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
            var handle = GCHandle.Alloc(frameBytes, GCHandleType.Pinned);
            try
            {
                IntPtr ptr = handle.AddrOfPinnedObject();
                var stdin = proc.StandardInput.BaseStream;
                for (int vf = 0; vf < totalVideoFrames; vf++)
                {
                    if (ct.IsCancellationRequested)
                    {
                        try { proc.Kill(entireProcessTree: true); } catch { }
                        ct.ThrowIfCancellationRequested();
                    }

                    double sec = vf / (double)fps;
                    ulong audioFrame = Math.Min(st.TotalFrames - 1, (ulong)(sec * st.SampleRate));
                    Dispatcher.UIThread.Invoke(() =>
                    {
                        if (stage is not null)
                        {
                            stage.UpdateOfflineFrame(audioFrame, sec, dtSec, voiceCount, chipCount, timeline, isSidPreview, mutedVoices);
                            stage.UpdateLayout();
                            rtb.Render(stage);
                        }
                        else
                        {
                            vis!.UpdateFrameAt(audioFrame, sec, voiceCount, timeline);
                            rtb.Render(vis);
                        }
                        rtb.CopyPixels(new PixelRect(0, 0, width, height), ptr, frameBytes.Length, stride);
                    });
                    stdin.Write(frameBytes, 0, frameBytes.Length);

                    if (vf == 0 || vf + 1 == totalVideoFrames || (vf % 5) == 0)
                        progress?.Report((vf + 1, totalVideoFrames));
                }
                stdin.Flush();
                stdin.Close();
            }
            finally
            {
                handle.Free();
            }

            proc.WaitForExit();
            if (proc.ExitCode != 0)
            {
                string stderr;
                lock (stderrLines)
                    stderr = stderrLines.ToString();
                throw new InvalidOperationException($"ffmpeg failed (exit {proc.ExitCode}): {stderr}");
            }
            completed = true;
        }
        finally
        {
            if (stage is not null || hostWin is not null)
            {
                Dispatcher.UIThread.Invoke(() =>
                {
                    stage?.DetachOfflineExport();
                    if (hostWin is not null)
                    {
                        hostWin.Content = null;
                        hostWin.Close();
                    }
                });
            }
            if (!completed)
            {
                try { if (File.Exists(outMp4Path)) File.Delete(outMp4Path); } catch { }
            }
            try { if (File.Exists(tmpWav)) File.Delete(tmpWav); } catch { }
        }
    }
}
