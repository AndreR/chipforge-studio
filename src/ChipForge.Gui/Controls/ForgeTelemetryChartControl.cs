using System;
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

        var cpuCopy = new float[_count];
        var gpuCopy = new float[_count];
        int start = (_head - _count + Capacity) % Capacity;
        for (int i = 0; i < _count; i++)
        {
            int idx = (start + i) % Capacity;
            cpuCopy[i] = _cpuHistory[idx];
            gpuCopy[i] = _gpuHistory[idx];
        }

        context.Custom(new ChartDrawOp(bounds, cpuCopy, gpuCopy, _hasGpu, _headerText));
    }

    private sealed class ChartDrawOp(Rect bounds, float[] cpu, float[] gpu, bool hasGpu, string header) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public void Dispose() { }
        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p) => bounds.Contains(p);

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null) return;
            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;

            float w = (float)bounds.Width;
            float h = (float)bounds.Height;

            // Dark instrument display background
            using var bgPaint = new SKPaint { Color = new SKColor(0x0B, 0x0E, 0x14), Style = SKPaintStyle.Fill };
            canvas.DrawRoundRect(new SKRoundRect(new SKRect(0, 0, w, h), 5, 5), bgPaint);

            using var borderPaint = new SKPaint { Color = new SKColor(0x23, 0x2B, 0x3B), Style = SKPaintStyle.Stroke, StrokeWidth = 1 };
            canvas.DrawRoundRect(new SKRoundRect(new SKRect(0.5f, 0.5f, w - 0.5f, h - 0.5f), 5, 5), borderPaint);

            float topPad = 18f;
            float botPad = 5f;
            float leftPad = 6f;
            float rightPad = 6f;
            float plotW = MathF.Max(10, w - leftPad - rightPad);
            float plotH = MathF.Max(10, h - topPad - botPad);

            // Horizontal 25/50/75% grid lines
            using var gridPaint = new SKPaint { Color = new SKColor(0x1B, 0x22, 0x30), StrokeWidth = 1 };
            for (int g = 1; g <= 3; g++)
            {
                float gy = topPad + plotH * (1f - g * 0.25f);
                canvas.DrawLine(leftPad, gy, leftPad + plotW, gy, gridPaint);
            }

            // Header telemetry readout
            using var textFont = new SKFont(SKTypeface.FromFamilyName("Cascadia Mono", SKFontStyle.Normal), 10f);
            using var textPaint = new SKPaint { Color = new SKColor(0xC8, 0xD6, 0xEA), IsAntialias = true };
            canvas.DrawText(header, leftPad + 2, 13f, SKTextAlign.Left, textFont, textPaint);

            if (cpu.Length >= 2)
            {
                DrawSeries(canvas, cpu, leftPad, topPad, plotW, plotH, new SKColor(0xFF, 0x9F, 0x2E));
                if (hasGpu)
                    DrawSeries(canvas, gpu, leftPad, topPad, plotW, plotH, new SKColor(0x3D, 0xD6, 0xC6));
            }
        }

        private static void DrawSeries(SKCanvas canvas, float[] data, float x0, float y0, float w, float h, SKColor color)
        {
            using var path = new SKPath();
            using var fillPath = new SKPath();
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

            using var fillPaint = new SKPaint
            {
                Color = color.WithAlpha(36),
                Style = SKPaintStyle.Fill,
                IsAntialias = true,
            };
            canvas.DrawPath(fillPath, fillPaint);

            using var strokePaint = new SKPaint
            {
                Color = color,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.6f,
                IsAntialias = true,
            };
            canvas.DrawPath(path, strokePaint);
        }
    }
}
