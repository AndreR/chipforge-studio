using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace Midi2Sid.Gui.Controls;

/// <summary>Immutable per-frame snapshot rendered by <see cref="ScopeDrawOperation"/> on the render thread.</summary>
internal sealed class ScopeFrame
{
    public required Rect Bounds { get; init; }
    public required Color Background { get; init; }
    public required Color CellBackground { get; init; }
    public required Color Grid { get; init; }
    public required Color Frame { get; init; }
    public required Color Accent { get; init; }
    public required ScopeCell[] Cells { get; init; }
    public required (Rect Rect, string Text)[] Groups { get; init; }
    public Rect RollRect { get; init; }
    public RollNote[]? RollNotes { get; init; }
    public double PlayheadX { get; init; }
    public Rect SpecRect { get; init; }
    public float[]? Bins { get; init; }
    public Color SpecLow { get; init; }
    public Color SpecHigh { get; init; }
    public bool StageMode { get; init; }
    public bool EnhancedGlow { get; init; }
    public StageChipTelemetry[]? ChipTelemetry { get; init; }
    public float MasterRms { get; init; }
    public float MasterPeak { get; init; }
}

/// <summary>Per-SID chip-global hardware telemetry rendered in StageMode chip column headers.</summary>
internal readonly record struct StageChipTelemetry(
    Rect Rect,
    string ChipTitle,
    string FilterMode,
    byte Cutoff,
    byte Resonance,
    bool FilterActive,
    bool FilterConflict,
    byte ActiveVoiceMask,
    Color AccentColor,
    Color V0Color,
    Color V1Color,
    Color V2Color,
    string VolumeLabel);

/// <summary>One scope cell (voice or master).</summary>
internal sealed class ScopeCell
{
    public required Rect Frame { get; init; }
    public required Rect Body { get; init; }
    public required Color Color { get; init; }
    public required float[]? Samples { get; init; } // null = flat idle line
    public float Led { get; init; }                  // 0..1 activity
    public Point LedPos { get; init; }
    public bool Muted { get; init; }
    public bool Highlight { get; init; }
}

internal readonly record struct RollNote(float X0, float X1, float Y, Color Color, bool Playing);

/// <summary>
/// Custom draw operation: draws the scope strip with direct Skia (phosphor glow via blur mask filter)
/// or falls back to <see cref="ImmediateDrawingContext"/> primitives when no Skia lease is available.
/// </summary>
internal sealed class ScopeDrawOperation : ICustomDrawOperation
{
    private readonly ScopeFrame _f;

    public ScopeDrawOperation(ScopeFrame frame) => _f = frame;

    public Rect Bounds => _f.Bounds;

    public bool HitTest(Point p) => _f.Bounds.Contains(p);

    public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);

    public void Dispose() { }

    public void Render(ImmediateDrawingContext context)
    {
        var lease = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
        if (lease is not null)
        {
            using var l = lease.Lease();
            RenderSkia(l.SkCanvas);
        }
        else
        {
            RenderFallback(context);
        }
    }

    // --------------------------------------------------------------------------- Skia path
    [ThreadStatic] private static SKPaint? t_fill, t_stroke, t_glow, t_stageGlow;
    private static readonly SKMaskFilter GlowBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 2.4f);
    private static readonly SKMaskFilter StageGlowBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 5.2f);
    private static readonly SKMaskFilter LedBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 2.0f);

    private static SKColor Sk(Color c, double alpha = 1) =>
        new(c.R, c.G, c.B, (byte)Math.Clamp(c.A * alpha, 0, 255));

    private static SKRect Sk(Rect r) => new((float)r.X, (float)r.Y, (float)r.Right, (float)r.Bottom);

    private void RenderSkia(SKCanvas canvas)
    {
        var fill = t_fill ??= new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        var stroke = t_stroke ??= new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
        var glow = t_glow ??= new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, MaskFilter = GlowBlur };
        var stageGlow = t_stageGlow ??= new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, MaskFilter = StageGlowBlur };
        float cellRadius = _f.StageMode ? 7f : 4f;
        float traceWidth = _f.StageMode ? 2.2f : 1.4f;
        float ledRadius = _f.StageMode ? 3.8f : 2.6f;
        float ledHaloRadius = _f.StageMode ? 7.0f : 4.5f;

        canvas.Save();
        canvas.ClipRect(Sk(_f.Bounds));

        // Strip background
        fill.Color = Sk(_f.Background);
        canvas.DrawRoundRect(Sk(_f.Bounds), _f.StageMode ? 0 : 6, _f.StageMode ? 0 : 6, fill);

        // Group headers (underline in dock mode; full hardware telemetry strip in stage mode)
        stroke.StrokeWidth = 1;
        if (_f.StageMode && _f.ChipTelemetry is { Length: > 0 } chips)
        {
            foreach (var ch in chips)
            {
                var hr = Sk(ch.Rect);
                fill.Color = new SKColor(15, 20, 30, 255);
                canvas.DrawRoundRect(hr, 5, 5, fill);
                // Top accent line in chip primary color
                fill.Color = Sk(ch.AccentColor, 0.85);
                canvas.DrawRect(new SKRect(hr.Left + 4, hr.Top, hr.Right - 4, hr.Top + 2f), fill);
                stroke.Color = Sk(_f.Frame);
                canvas.DrawRoundRect(new SKRect(hr.Left + 0.5f, hr.Top + 0.5f, hr.Right - 0.5f, hr.Bottom - 0.5f), 5, 5, stroke);

                float midY = hr.MidY + 1f;
                // Right-aligned hardware indicators: [3 Voice LEDs] [Filter Pill] [Cutoff Bar] [Res 4-LED]
                float rx = hr.Right - 10f;

                // 3 Voice Activity LEDs (V1, V2, V3)
                Color[] vCols = [ch.V0Color, ch.V1Color, ch.V2Color];
                for (int vi = 2; vi >= 0; vi--)
                {
                    bool on = (ch.ActiveVoiceMask & (1 << vi)) != 0;
                    if (on)
                    {
                        fill.MaskFilter = LedBlur;
                        fill.Color = Sk(vCols[vi], 0.85);
                        canvas.DrawCircle(rx, midY, 5.0f, fill);
                        fill.MaskFilter = null;
                    }
                    fill.Color = on ? Sk(vCols[vi], 1.0) : new SKColor(38, 48, 66, 255);
                    canvas.DrawCircle(rx, midY, 2.8f, fill);
                    rx -= 9.5f;
                }
                rx -= 6f;

                // Resonance 4-segment micro LED bar (0..15)
                if (hr.Width >= 250)
                {
                    float resNorm = ch.Resonance / 15f;
                    for (int ri = 3; ri >= 0; ri--)
                    {
                        bool lit = ch.FilterActive && resNorm >= (ri + 0.5f) / 4f;
                        fill.Color = lit
                            ? (ri == 3 ? new SKColor(255, 110, 96, 255) : new SKColor(240, 180, 90, 255))
                            : new SKColor(32, 41, 56, 255);
                        canvas.DrawRoundRect(new SKRect(rx - 4f, midY - 4f, rx, midY + 4f), 1.2f, 1.2f, fill);
                        rx -= 6f;
                    }
                    rx -= 8f;
                }

                // Cutoff horizontal phosphor gauge ($00..$FF)
                if (hr.Width >= 200)
                {
                    float barW = Math.Clamp(hr.Width * 0.16f, 38f, 76f);
                    float bx0 = rx - barW;
                    var track = new SKRect(bx0, midY - 3.5f, rx, midY + 3.5f);
                    fill.Color = new SKColor(22, 29, 43, 255);
                    canvas.DrawRoundRect(track, 2.5f, 2.5f, fill);
                    if (ch.FilterActive && ch.Cutoff > 0)
                    {
                        float fw = Math.Max(3f, barW * (ch.Cutoff / 255f));
                        var barCol = ch.FilterConflict
                            ? new SKColor(255, 92, 92, 255)
                            : new SKColor(61, 214, 198, 255);
                        fill.Color = barCol;
                        canvas.DrawRoundRect(new SKRect(bx0, midY - 3.5f, bx0 + fw, midY + 3.5f), 2.5f, 2.5f, fill);
                    }
                    stroke.Color = new SKColor(46, 59, 82, 255);
                    canvas.DrawRoundRect(track, 2.5f, 2.5f, stroke);
                    rx = bx0 - 8f;
                }

                // Filter status LED dot
                Color fDotCol = ch.FilterConflict
                    ? Color.Parse("#FF5C5C")
                    : (ch.FilterActive ? Color.Parse("#F0B45A") : Color.Parse("#364663"));
                if (ch.FilterActive || ch.FilterConflict)
                {
                    fill.MaskFilter = LedBlur;
                    fill.Color = Sk(fDotCol, 0.8);
                    canvas.DrawCircle(rx - 2f, midY, 4.5f, fill);
                    fill.MaskFilter = null;
                }
                fill.Color = Sk(fDotCol, 1.0);
                canvas.DrawCircle(rx - 2f, midY, 2.5f, fill);
            }
        }
        else
        {
            foreach (var (r, _) in _f.Groups)
            {
                stroke.Color = Sk(_f.Frame);
                float y = (float)r.Bottom - 2.5f;
                float xStart = (float)r.X + (_f.StageMode ? 76 : 30);
                if (xStart < r.Right - 4)
                    canvas.DrawLine(xStart, y, (float)r.Right - 2, y, stroke);
            }
        }

        using var path = new SKPath();
        foreach (var c in _f.Cells)
        {
            var fr = Sk(c.Frame);
            fill.Color = Sk(_f.CellBackground);
            canvas.DrawRoundRect(fr, cellRadius, cellRadius, fill);

            // Grid
            var b = c.Body;
            stroke.StrokeWidth = 1;
            stroke.Color = Sk(_f.Grid);
            float cy = (float)(b.Y + b.Height / 2);
            for (int g = 1; g < 4; g++)
            {
                float gy = (float)Math.Round(b.Y + b.Height * g / 4) + 0.5f;
                if (g == 2) continue;
                canvas.DrawLine((float)b.X, gy, (float)b.Right, gy, stroke);
            }
            int vDivs = _f.StageMode ? 8 : 6;
            for (int g = 1; g < vDivs; g++)
            {
                float gx = (float)Math.Round(b.X + b.Width * g / vDivs) + 0.5f;
                canvas.DrawLine(gx, (float)b.Y, gx, (float)b.Bottom, stroke);
            }
            stroke.Color = Sk(_f.Frame);
            canvas.DrawLine((float)b.X, (float)Math.Round(cy) + 0.5f, (float)b.Right, (float)Math.Round(cy) + 0.5f, stroke);

            // Optional subtle CRT scanlines in Stage mode
            if (_f.StageMode && _f.EnhancedGlow && b.Height >= 40)
            {
                stroke.StrokeWidth = 1;
                stroke.Color = new SKColor(0, 0, 0, 26);
                for (float sy = (float)b.Y + 2; sy < (float)b.Bottom; sy += 3f)
                    canvas.DrawLine((float)b.X, sy, (float)b.Right, sy, stroke);
            }

            // Trace
            double dim = c.Muted ? 0.35 : 1.0;
            path.Reset();
            if (c.Samples is { Length: > 1 } s)
            {
                double amp = b.Height * (_f.StageMode ? 0.43 : 0.42);
                for (int i = 0; i < s.Length; i++)
                {
                    float x = (float)(b.X + 2 + i / (double)(s.Length - 1) * (b.Width - 4));
                    float y = (float)(cy - s[i] * amp);
                    if (i == 0) path.MoveTo(x, y); else path.LineTo(x, y);
                }
                if (!c.Muted)
                {
                    if (_f.StageMode && _f.EnhancedGlow)
                    {
                        stageGlow.StrokeWidth = 8.0f;
                        stageGlow.Color = Sk(c.Color, 0.42);
                        canvas.DrawPath(path, stageGlow);
                        glow.StrokeWidth = 4.2f;
                        glow.Color = Sk(c.Color, 0.65);
                        canvas.DrawPath(path, glow);
                    }
                    else
                    {
                        glow.StrokeWidth = _f.StageMode ? 5.0f : 4f;
                        glow.Color = Sk(c.Color, 0.55);
                        canvas.DrawPath(path, glow);
                    }
                }
                stroke.StrokeWidth = traceWidth;
                stroke.Color = Sk(c.Color, dim);
                canvas.DrawPath(path, stroke);
            }
            else
            {
                stroke.StrokeWidth = _f.StageMode ? 1.5f : 1.2f;
                stroke.Color = Sk(c.Color, 0.28 * dim);
                canvas.DrawLine((float)b.X + 2, cy, (float)b.Right - 2, cy, stroke);
            }

            // Frame
            stroke.StrokeWidth = 1;
            stroke.Color = c.Highlight && !c.Muted ? Sk(c.Color, _f.StageMode ? 0.65 : 0.55) : Sk(_f.Frame);
            canvas.DrawRoundRect(new SKRect(fr.Left + 0.5f, fr.Top + 0.5f, fr.Right - 0.5f, fr.Bottom - 0.5f), cellRadius, cellRadius, stroke);

            // LED
            if (c.LedPos != default)
            {
                float lx = (float)c.LedPos.X, ly = (float)c.LedPos.Y;
                if (c.Led > 0.01f && !c.Muted)
                {
                    fill.MaskFilter = LedBlur;
                    fill.Color = Sk(c.Color, 0.85 * c.Led);
                    canvas.DrawCircle(lx, ly, ledHaloRadius, fill);
                    fill.MaskFilter = null;
                }
                fill.Color = c.Led > 0.01f && !c.Muted ? Sk(c.Color, 0.35 + 0.65 * c.Led) : Sk(_f.Frame);
                canvas.DrawCircle(lx, ly, ledRadius, fill);
            }
        }

        // Roll / spectrum cell backgrounds
        fill.Color = Sk(_f.CellBackground);
        if (_f.RollNotes is not null) canvas.DrawRoundRect(Sk(_f.RollRect), cellRadius, cellRadius, fill);
        if (_f.Bins is not null) canvas.DrawRoundRect(Sk(_f.SpecRect), cellRadius, cellRadius, fill);

        // Stage Mode: 16-segment Studio LED VU Meter with Peak-Hold inside MASTER cell header
        if (_f.StageMode && _f.Cells.Length > 0)
        {
            var mf = _f.Cells[^1].Frame;
            if (mf.Width >= 210)
            {
                const int segs = 16;
                float segW = 5.5f, segGap = 2.5f;
                float totalW = segs * segW + (segs - 1) * segGap;
                float x0 = (float)mf.Right - totalW - 10f;
                float y0 = (float)mf.Y + 8.5f;
                float segH = 8.5f;
                int rmsLit = (int)Math.Round(Math.Clamp(_f.MasterRms * 1.45f, 0f, 1f) * segs);
                int peakIdx = (int)Math.Round(Math.Clamp(_f.MasterPeak, 0f, 1f) * (segs - 1));
                for (int i = 0; i < segs; i++)
                {
                    float sx = x0 + i * (segW + segGap);
                    bool isPeak = _f.MasterPeak > 0.04f && i == peakIdx;
                    bool isLit = i < rmsLit || isPeak;
                    SKColor segCol = i >= 13
                        ? new SKColor(255, 86, 86, 255)    // red clip zone
                        : i >= 10
                            ? new SKColor(245, 184, 76, 255) // amber hot zone
                            : new SKColor(58, 214, 152, 255); // emerald normal zone
                    fill.Color = isLit ? segCol : new SKColor(28, 36, 50, 255);
                    canvas.DrawRoundRect(new SKRect(sx, y0, sx + segW, y0 + segH), 1.5f, 1.5f, fill);
                }
            }
        }

        // Piano roll
        if (_f.RollNotes is { } notes)
        {
            var rr = Sk(_f.RollRect);
            canvas.Save();
            canvas.ClipRect(rr);
            foreach (var n in notes)
            {
                var nr = new SKRect(n.X0, n.Y - 2f, Math.Max(n.X0 + 2.5f, n.X1), n.Y + 2f);
                if (n.Playing)
                {
                    fill.MaskFilter = LedBlur;
                    fill.Color = Sk(n.Color, 0.6);
                    canvas.DrawRoundRect(nr, 2, 2, fill);
                    fill.MaskFilter = null;
                }
                fill.Color = Sk(n.Color, n.Playing ? 1.0 : 0.6);
                canvas.DrawRoundRect(nr, 1.5f, 1.5f, fill);
            }
            stroke.StrokeWidth = 1.2f;
            stroke.Color = Sk(_f.Accent);
            float px = (float)Math.Round(_f.PlayheadX) + 0.5f;
            canvas.DrawLine(px, rr.Top + 15, px, rr.Bottom - 2, stroke);
            canvas.Restore();
        }

        // Spectrum
        if (_f.Bins is { Length: > 0 } bins)
        {
            var sr = _f.SpecRect;
            int n = bins.Length;
            double gap = 1.5;
            double top = sr.Y + 16, bottom = sr.Bottom - 3;
            double barW = Math.Max(1.5, (sr.Width - 8 - gap * (n - 1)) / n);
            for (int i = 0; i < n; i++)
            {
                double mag = Math.Clamp(bins[i], 0, 1);
                double bh = Math.Max(1.5, mag * (bottom - top));
                double x = sr.X + 4 + i * (barW + gap);
                double t = i / (double)Math.Max(1, n - 1);
                var col = Lerp(_f.SpecLow, _f.SpecHigh, t);
                fill.Color = Sk(col, 0.9);
                canvas.DrawRoundRect(new SKRect((float)x, (float)(bottom - bh), (float)(x + barW), (float)bottom), 1.5f, 1.5f, fill);
            }
        }

        canvas.Restore();
    }

    internal static Color Lerp(Color a, Color b, double t) => Color.FromArgb(
        (byte)(a.A + (b.A - a.A) * t), (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    // --------------------------------------------------------------------------- Fallback path
    private void RenderFallback(ImmediateDrawingContext ctx)
    {
        ctx.DrawRectangle(new ImmutableSolidColorBrush(_f.Background), null, _f.Bounds, 6, 6);
        var cellBg = new ImmutableSolidColorBrush(_f.CellBackground);
        var framePen = new ImmutablePen(new ImmutableSolidColorBrush(_f.Frame), 1);
        var gridPen = new ImmutablePen(new ImmutableSolidColorBrush(_f.Grid), 1);
        foreach (var c in _f.Cells)
        {
            ctx.DrawRectangle(cellBg, framePen, c.Frame, 4, 4);
            var b = c.Body;
            double cy = b.Y + b.Height / 2;
            for (int g = 1; g < 4; g++)
            {
                double gy = b.Y + b.Height * g / 4;
                ctx.DrawLine(g == 2 ? framePen : gridPen, new Point(b.X, gy), new Point(b.Right, gy));
            }
            double dim = c.Muted ? 0.35 : 1.0;
            if (c.Samples is { Length: > 1 } s)
            {
                var glowPen = new ImmutablePen(new ImmutableSolidColorBrush(WidgetBase.WithAlpha(c.Color, 0.25 * dim)), 4, lineCap: PenLineCap.Round);
                var pen = new ImmutablePen(new ImmutableSolidColorBrush(WidgetBase.WithAlpha(c.Color, dim)), 1.4, lineCap: PenLineCap.Round);
                double amp = b.Height * 0.42;
                Point prev = default;
                for (int i = 0; i < s.Length; i++)
                {
                    var p = new Point(b.X + 2 + i / (double)(s.Length - 1) * (b.Width - 4), cy - s[i] * amp);
                    if (i > 0)
                    {
                        ctx.DrawLine(glowPen, prev, p);
                        ctx.DrawLine(pen, prev, p);
                    }
                    prev = p;
                }
            }
            else
            {
                ctx.DrawLine(new ImmutablePen(new ImmutableSolidColorBrush(WidgetBase.WithAlpha(c.Color, 0.28 * dim)), 1.2), new Point(b.X + 2, cy), new Point(b.Right - 2, cy));
            }
            if (c.LedPos != default)
            {
                var ledCol = c.Led > 0.01f && !c.Muted ? WidgetBase.WithAlpha(c.Color, 0.35 + 0.65 * c.Led) : _f.Frame;
                ctx.DrawEllipse(new ImmutableSolidColorBrush(ledCol), null, c.LedPos, 2.6, 2.6);
            }
        }
        if (_f.RollNotes is not null) ctx.DrawRectangle(cellBg, null, _f.RollRect, 4, 4);
        if (_f.Bins is not null) ctx.DrawRectangle(cellBg, null, _f.SpecRect, 4, 4);
        if (_f.RollNotes is { } notes)
        {
            using (ctx.PushClip(_f.RollRect))
            {
                foreach (var n in notes)
                    ctx.DrawRectangle(new ImmutableSolidColorBrush(WidgetBase.WithAlpha(n.Color, n.Playing ? 1 : 0.6)), null,
                        new Rect(n.X0, n.Y - 2, Math.Max(2.5, n.X1 - n.X0), 4), 1.5, 1.5);
                ctx.DrawLine(new ImmutablePen(new ImmutableSolidColorBrush(_f.Accent), 1.2),
                    new Point(_f.PlayheadX, _f.RollRect.Y + 15), new Point(_f.PlayheadX, _f.RollRect.Bottom - 2));
            }
        }
        if (_f.Bins is { Length: > 0 } bins)
        {
            var sr = _f.SpecRect;
            int n = bins.Length;
            double gap = 1.5, top = sr.Y + 16, bottom = sr.Bottom - 3;
            double barW = Math.Max(1.5, (sr.Width - 8 - gap * (n - 1)) / n);
            for (int i = 0; i < n; i++)
            {
                double bh = Math.Max(1.5, Math.Clamp(bins[i], 0, 1) * (bottom - top));
                double x = sr.X + 4 + i * (barW + gap);
                var col = Lerp(_f.SpecLow, _f.SpecHigh, i / (double)Math.Max(1, n - 1));
                ctx.DrawRectangle(new ImmutableSolidColorBrush(WidgetBase.WithAlpha(col, 0.9)), null, new Rect(x, bottom - bh, barW, bh), 1.5, 1.5);
            }
        }
    }
}
