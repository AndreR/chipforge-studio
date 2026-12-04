using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using ChipForge.Core;

namespace ChipForge.Gui;

/// <summary>
/// Exports the currently loaded audio preview + SidVisualizerControl frames as an MP4 video via ffmpeg.
/// </summary>
public static class SidVideoExporter
{
    public static void ExportMp4(
        string outMp4Path,
        int voiceCount,
        IReadOnlyList<PreviewNoteEvent> timeline,
        int width = 1280,
        int height = 720,
        int fps = 30)
    {
        var st = PreviewAudioService.GetStatus();
        if (st.TotalFrames == 0 || st.SampleRate == 0)
            throw new InvalidOperationException("No audio buffer loaded for video export.");

        string tmpWav = Path.Combine(Path.GetTempPath(), $"m2s_vid_{Guid.NewGuid():N}.wav");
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
            psi.ArgumentList.Add("libx264");
            psi.ArgumentList.Add("-preset");
            psi.ArgumentList.Add("fast");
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
            var stderrTask = proc.StandardError.ReadToEndAsync();

            double totalSec = st.TotalSec;
            int totalVideoFrames = Math.Max(1, (int)Math.Ceiling(totalSec * fps));
            int stride = width * 4;
            byte[] frameBytes = new byte[stride * height];

            SidVisualizerControl? vis = null;
            Dispatcher.UIThread.Invoke(() =>
            {
                vis = new SidVisualizerControl
                {
                    Width = width,
                    Height = height
                };
                vis.Measure(new Size(width, height));
                vis.Arrange(new Rect(0, 0, width, height));
            });

            using var rtb = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
            var handle = GCHandle.Alloc(frameBytes, GCHandleType.Pinned);
            try
            {
                IntPtr ptr = handle.AddrOfPinnedObject();
                var stdin = proc.StandardInput.BaseStream;
                for (int vf = 0; vf < totalVideoFrames; vf++)
                {
                    double sec = vf / (double)fps;
                    ulong audioFrame = Math.Min(st.TotalFrames - 1, (ulong)(sec * st.SampleRate));
                    Dispatcher.UIThread.Invoke(() =>
                    {
                        vis!.UpdateFrameAt(audioFrame, sec, voiceCount, timeline);
                        rtb.Render(vis);
                        rtb.CopyPixels(new PixelRect(0, 0, width, height), ptr, frameBytes.Length, stride);
                    });
                    stdin.Write(frameBytes, 0, frameBytes.Length);
                }
                stdin.Flush();
                stdin.Close();
            }
            finally
            {
                handle.Free();
            }

            string stderr = stderrTask.GetAwaiter().GetResult();
            proc.WaitForExit();
            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"ffmpeg failed (exit {proc.ExitCode}): {stderr}");
        }
        finally
        {
            try { if (File.Exists(tmpWav)) File.Delete(tmpWav); } catch { }
        }
    }
}
