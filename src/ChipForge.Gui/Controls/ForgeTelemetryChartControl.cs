using System;
using System.Buffers;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace ChipForge.Gui.Controls;

/// <summary>
/// Compact 60-second SkiaSharp dual-curve sparkline for live GPU % (cyan) and CPU % (amber) telemetry.
/// </summary>
public sealed class ForgeTelemetryChartControl : Control
{
    private const int Capacity = 60;
    private readonly float[] _cpuHistory = new float[Capacity];
    private readonly float[] _gpuHistory = new float[Capacity];
    private int _count;
    private int _head;
    private bool _hasGpu;
    private string _headerText = "CPU 0 %";

    public ForgeTelemetryChartControl()
    {
        ClipToBounds = true;
    }

    public void PushSample(double cpuPct, bool hasGpu, double gpuPct, int gpuTempC, double gpuPowerW)
    {
        _cpuHistory[_head] = (float)Math.Clamp(cpuPct, 0, 100);
        _gpuHistory[_head] = (float)Math.Clamp(gpuPct, 0, 100);
        _head = (_head + 1) % Capacity;
        if (_count < Capacity) _count++;
        _hasGpu = hasGpu;

        _headerText = hasGpu
            ? $"GPU {gpuPct:F0}% · {gpuTempC}°C · {gpuPowerW:F0}W   |   CPU {cpuPct:F0}%"
            : $"CPU {cpuPct:F0}%";

        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 4 || bounds.Height <= 4) return;

        int count = _count;
        bool hasGpu = _hasGpu;
        float[] cpuCopy;
        float[] gpuCopy;
        if (count >= 2)
        {
            cpuCopy = ArrayPool<float>.Shared.Rent(count);
            gpuCopy = hasGpu ? ArrayPool<float>.Shared.Rent(count) : Array.Empty<float>();
            int start = (_head - count + Capacity) % Capacity;
            for (int i = 0; i < count; i++)
            {
                int idx = (start + i) % Capacity;
                cpuCopy[i] = _cpuHistory[idx];
                if (hasGpu)
                    gpuCopy[i] = _gpuHistory[idx];
            }
        }
        else
        {
            count = 0;
            cpuCopy = Array.Empty<float>();
            gpuCopy = Array.Empty<float>();
        }

        context.Custom(new ChartDrawOp(bounds, cpuCopy, gpuCopy, count, hasGpu, _headerText));
    }

    private sealed class ChartDrawOp(Rect bounds, float[] cpu, float[] gpu, int count, bool hasGpu, string header) : ICustomDrawOperation
    {
        private static readonly SKTypeface SharedHeaderTypeface = SKTypeface.FromFamilyName("Cascadia Mono", SKFontStyle.Normal);
        private static readonly SKColor BgColor = new(0x0B, 0x0E, 0x14);
        private static readonly SKColor BorderColor = new(0x23, 0x2B, 0x3B);
        private static readonly SKColor GridColor = new(0x1B, 0x22, 0x30);
        private static readonly SKColor HeaderTextColor = new(0xC8, 0xD6, 0xEA);
        private static readonly SKColor CpuColor = new(0xFF, 0x9F, 0x2E);
        private static readonly SKColor GpuColor = new(0x3D, 0xD6, 0xC6);

        [ThreadStatic] private static SKPaint? t_fillPaint;
        [ThreadStatic] private static SKPaint? t_strokePaint;
        [ThreadStatic] private static SKPaint? t_textPaint;
        [ThreadStatic] private static SKFont? t_headerFont;
        [ThreadStatic] private static SKPath? t_strokePath;
        [ThreadStatic] private static SKPath? t_fillPath;

        private float[]? _cpu = cpu;
        private float[]? _gpu = gpu;
        private int _disposed;

        private static (SKPaint Fill, SKPaint Stroke, SKPaint Text, SKFont Font, SKPath StrokePath, SKPath FillPath) GetThreadResources()
        {
            t_fillPaint ??= new SKPaint { Style = SKPaintStyle.Fill };
            t_strokePaint ??= new SKPaint { Style = SKPaintStyle.Stroke };
            t_textPaint ??= new SKPaint { Color = HeaderTextColor, IsAntialias = true };
            t_headerFont ??= new SKFont(SharedHeaderTypeface, 10f);
            t_strokePath ??= new SKPath();
            t_fillPath ??= new SKPath();
            return (t_fillPaint, t_strokePaint, t_textPaint, t_headerFont, t_strokePath, t_fillPath);
        }

        public Rect Bounds => bounds;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            var cpuBuf = Interlocked.Exchange(ref _cpu, null);
            if (cpuBuf is { Length: > 0 })
                ArrayPool<float>.Shared.Return(cpuBuf);
            var gpuBuf = Interlocked.Exchange(ref _gpu, null);
            if (gpuBuf is { Length: > 0 })
                ArrayPool<float>.Shared.Return(gpuBuf);
        }

        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p) => bounds.Contains(p);

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null) return;
            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;

            var (fillPaint, strokePaint, textPaint, textFont, strokePath, fillPath) = GetThreadResources();

            float w = (float)bounds.Width;
            float h = (float)bounds.Height;

            // Dark instrument display background
            fillPaint.IsAntialias = false;
            fillPaint.Color = BgColor;
            canvas.DrawRoundRect(new SKRect(0, 0, w, h), 5f, 5f, fillPaint);

            strokePaint.IsAntialias = false;
            strokePaint.Color = BorderColor;
            strokePaint.StrokeWidth = 1f;
            canvas.DrawRoundRect(new SKRect(0.5f, 0.5f, w - 0.5f, h - 0.5f), 5f, 5f, strokePaint);

            float topPad = 18f;
            float botPad = 5f;
            float leftPad = 6f;
            float rightPad = 6f;
            float plotW = MathF.Max(10, w - leftPad - rightPad);
            float plotH = MathF.Max(10, h - topPad - botPad);

            // Horizontal 25/50/75% grid lines
            strokePaint.Color = GridColor;
            strokePaint.StrokeWidth = 1f;
            for (int g = 1; g <= 3; g++)
            {
                float gy = topPad + plotH * (1f - g * 0.25f);
                canvas.DrawLine(leftPad, gy, leftPad + plotW, gy, strokePaint);
            }

            // Header telemetry readout
            canvas.DrawText(header, leftPad + 2, 13f, SKTextAlign.Left, textFont, textPaint);

            var cpuArr = _cpu;
            var gpuArr = _gpu;
            if (count >= 2 && cpuArr is not null && cpuArr.Length >= count)
            {
                DrawSeries(canvas, cpuArr.AsSpan(0, count), leftPad, topPad, plotW, plotH, CpuColor, fillPaint, strokePaint, strokePath, fillPath);
                if (hasGpu && gpuArr is not null && gpuArr.Length >= count)
                    DrawSeries(canvas, gpuArr.AsSpan(0, count), leftPad, topPad, plotW, plotH, GpuColor, fillPaint, strokePaint, strokePath, fillPath);
            }
        }

        private static void DrawSeries(
            SKCanvas canvas,
            ReadOnlySpan<float> data,
            float x0,
            float y0,
            float w,
            float h,
            SKColor color,
            SKPaint fillPaint,
            SKPaint strokePaint,
            SKPath path,
            SKPath fillPath)
        {
            path.Rewind();
            fillPath.Rewind();
            float stepX = w / MathF.Max(1, Capacity - 1);
            float offsetX = x0 + (Capacity - data.Length) * stepX;

            for (int i = 0; i < data.Length; i++)
            {
                float px = offsetX + i * stepX;
                float py = y0 + h * (1f - Math.Clamp(data[i], 0f, 100f) / 100f);
                if (i == 0)
                {
                    path.MoveTo(px, py);
                    fillPath.MoveTo(px, y0 + h);
                    fillPath.LineTo(px, py);
                }
                else
                {
                    path.LineTo(px, py);
                    fillPath.LineTo(px, py);
                }
            }
            fillPath.LineTo(offsetX + (data.Length - 1) * stepX, y0 + h);
            fillPath.Close();

            fillPaint.IsAntialias = true;
            fillPaint.Color = color.WithAlpha(36);
            canvas.DrawPath(fillPath, fillPaint);

            strokePaint.IsAntialias = true;
            strokePaint.Color = color;
            strokePaint.StrokeWidth = 1.6f;
            canvas.DrawPath(path, strokePaint);
        }
    }
}
