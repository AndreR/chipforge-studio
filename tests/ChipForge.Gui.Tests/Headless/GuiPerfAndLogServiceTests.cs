using System;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ChipForge.Gui.Controls;
using ChipForge.Gui.State;

namespace ChipForge.Gui.Tests.Headless;

public sealed class GuiPerfAndLogServiceTests
{
    [Fact]
    public void LogService_CapsHistoryInBatches_AndAdjustsCounters()
    {
        var log = new LogService();
        int resetEvents = 0;
        int removeEvents = 0;
        log.Visible.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) resetEvents++;
            else if (e.Action == NotifyCollectionChangedAction.Remove) removeEvents++;
        };

        // First 10 lines include 2 warnings and 1 error (will be trimmed once MaxHistoryEntries is exceeded).
        log.Append("WARN: early warning 1");
        log.Append("ERROR: early error 1");
        log.Append("WARN: early warning 2");
        for (int i = 3; i < LogService.MaxHistoryEntries - 2; i++)
            log.Append($"info line {i}");

        // Recent lines include 1 warning and 1 error (retained after trim).
        log.Append("WARN: recent warning");
        log.Append("ERROR: recent error");
        Assert.Equal(LogService.MaxHistoryEntries, log.Visible.Count);
        Assert.Equal(3, log.WarningCount);
        Assert.Equal(2, log.ErrorCount);

        // One more line triggers batch trim down to TrimRetainEntries.
        log.Append("trigger trim");

        Assert.Equal(LogService.TrimRetainEntries, log.Visible.Count);
        Assert.Equal(1, log.WarningCount);
        Assert.Equal(1, log.ErrorCount);
        Assert.Equal(1, resetEvents);
        Assert.Equal(0, removeEvents);
        Assert.Equal("trigger trim", log.LastLine?.Text);
        Assert.DoesNotContain(log.Visible, l => l.Text.Contains("early warning", StringComparison.Ordinal));
        Assert.Contains(log.Visible, l => l.Text == "WARN: recent warning");
        Assert.Contains(log.Visible, l => l.Text == "ERROR: recent error");
    }

    [Fact]
    public void LogService_WarnOnlyMode_RemainsSynchronizedAcrossBatchTrim()
    {
        var log = new LogService { WarnOnly = true };

        log.Append("WARN: oldest warn");
        log.Append("ERROR: oldest error");
        int trimBatch = LogService.MaxHistoryEntries - LogService.TrimRetainEntries;
        for (int i = 2; i < trimBatch; i++)
            log.Append($"info {i}");

        // Fill remainder so next append triggers trim of exactly the first (trimBatch + 1) items.
        int remaining = LogService.MaxHistoryEntries - trimBatch;
        for (int i = 0; i < remaining - 1; i++)
            log.Append($"tail info {i}");
        log.Append("WARN: retained warn");

        Assert.Equal(3, log.Visible.Count); // oldest warn + oldest error + retained warn
        log.Append("ERROR: retained error"); // triggers trim removing first (trimBatch + 1) items

        Assert.Equal(1, log.WarningCount);
        Assert.Equal(1, log.ErrorCount);
        Assert.Equal(["WARN: retained warn", "ERROR: retained error"], log.Visible.Select(l => l.Text).ToArray());

        log.WarnOnly = false;
        Assert.Equal(LogService.TrimRetainEntries, log.Visible.Count);
    }

    [AvaloniaFact]
    public void PianoKeyboard_ReusesFlashTimer_AndStopsOnDetach()
    {
        var kb = new PianoKeyboard { Width = 320, Height = 80 };
        var win = new Window { Width = 400, Height = 120, Content = kb };
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var timerField = typeof(PianoKeyboard).GetField("_flashTimer", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(timerField);

            kb.HighlightMidi(60, autoClear: true);
            var firstTimer = Assert.IsType<DispatcherTimer>(timerField.GetValue(kb));
            Assert.True(firstTimer.IsEnabled);

            kb.HighlightMidi(64, autoClear: true);
            var secondTimer = Assert.IsType<DispatcherTimer>(timerField.GetValue(kb));
            Assert.Same(firstTimer, secondTimer);
            Assert.True(secondTimer.IsEnabled);

            win.Content = null;
            Dispatcher.UIThread.RunJobs();
            Assert.False(firstTimer.IsEnabled);
        }
        finally
        {
            win.Close();
        }
    }

    [AvaloniaFact]
    public void ValueStepper_ReusesRepeatTimer_AndStopsOnDetach()
    {
        var stepper = new ValueStepper
        {
            Width = 100,
            Height = 24,
            Minimum = 0,
            Maximum = 20,
            Value = 5,
        };
        var win = new Window { Width = 200, Height = 80, Content = stepper };
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var repeatField = typeof(ValueStepper).GetField("_repeat", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(repeatField);

            var rightArrowPt = stepper.TranslatePoint(new Point(stepper.Bounds.Width - 6, stepper.Bounds.Height * 0.5), win)!.Value;

            // Press right arrow zone -> starts repeat timer
            win.MouseDown(rightArrowPt, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(6, stepper.Value);

            var firstTimer = Assert.IsType<DispatcherTimer>(repeatField.GetValue(stepper));
            Assert.True(firstTimer.IsEnabled);

            win.MouseUp(rightArrowPt, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.False(firstTimer.IsEnabled);

            // Press again -> reuses exact same DispatcherTimer instance
            win.MouseDown(rightArrowPt, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(7, stepper.Value);
            Assert.Same(firstTimer, repeatField.GetValue(stepper));
            Assert.True(firstTimer.IsEnabled);

            // Detach while still pressed -> StopRepeat stops timer cleanly
            win.Content = null;
            Dispatcher.UIThread.RunJobs();
            Assert.False(firstTimer.IsEnabled);
        }
        finally
        {
            win.Close();
        }
    }

    private static byte[] EncodeRenderTarget(RenderTargetBitmap rtb)
    {
        var size = rtb.PixelSize;
        int stride = size.Width * 4;
        int len = stride * size.Height;
        var buf = new byte[len];
        IntPtr ptr = Marshal.AllocHGlobal(len);
        try
        {
            rtb.CopyPixels(new PixelRect(size), ptr, len, stride);
            Marshal.Copy(ptr, buf, 0, len);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
        return buf;
    }

    [AvaloniaFact]
    public void ForgeTelemetryChartControl_RendersPooledSamplesAcrossFrames()
    {
        var chart = new ForgeTelemetryChartControl { Width = 240, Height = 90 };
        var win = new Window { Width = 260, Height = 110, Content = chart };
        try
        {
            win.Show();
            chart.Measure(new Size(240, 90));
            chart.Arrange(new Rect(0, 0, 240, 90));

            using var rtb = new RenderTargetBitmap(new PixelSize(240, 90), new Vector(96, 96));

            // Render with < 2 samples (empty/1-sample path)
            rtb.Render(chart);
            byte[] emptyBytes = EncodeRenderTarget(rtb);
            chart.PushSample(25.0, hasGpu: false, gpuPct: 0, gpuTempC: 0, gpuPowerW: 0);
            rtb.Render(chart);
            byte[] oneSampleBytes = EncodeRenderTarget(rtb);

            byte[]? cpuOnlyBytes = null;
            byte[]? cpuGpuBytes = null;
            // Wrap ring buffer beyond Capacity (60) and render CPU-only and CPU+GPU frames
            for (int i = 0; i < 75; i++)
            {
                bool hasGpu = i >= 10;
                chart.PushSample(
                    cpuPct: (i * 7) % 100,
                    hasGpu: hasGpu,
                    gpuPct: (i * 11) % 100,
                    gpuTempC: 55 + (i % 15),
                    gpuPowerW: 180.0 + i);
                if (i == 9)
                {
                    rtb.Render(chart);
                    cpuOnlyBytes = EncodeRenderTarget(rtb);
                }
                else if (i == 74)
                {
                    rtb.Render(chart);
                    cpuGpuBytes = EncodeRenderTarget(rtb);
                }
            }

            Assert.NotNull(cpuOnlyBytes);
            Assert.NotNull(cpuGpuBytes);
            Assert.NotEqual(emptyBytes, cpuOnlyBytes!);
            Assert.NotEqual(oneSampleBytes, cpuOnlyBytes!);
            Assert.NotEqual(cpuOnlyBytes!, cpuGpuBytes!);
        }
        finally
        {
            win.Close();
        }
    }
}
