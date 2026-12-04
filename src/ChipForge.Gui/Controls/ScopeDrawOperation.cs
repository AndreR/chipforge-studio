using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace ChipForge.Gui.Controls;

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
    public float[]? SpecPeaks { get; init; }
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
    public bool IsModulatorOnly { get; init; }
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
    [ThreadStatic] private static SKPathEffect? t_modDash;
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
                // Right-aligned studio hardware indicators: [3 Voice LEDs] [Res 4-LED] [Cutoff Gauge] [Filter LED]
                float rx = hr.Right - 14f;

                // 3 Larger Glowing Voice Activity LEDs (V1, V2, V3)
                Color[] vCols = [ch.V0Color, ch.V1Color, ch.V2Color];
                for (int vi = 2; vi >= 0; vi--)
                {
                    bool on = (ch.ActiveVoiceMask & (1 << vi)) != 0;
                    if (on)
                    {
                        fill.MaskFilter = LedBlur;
                        fill.Color = Sk(vCols[vi], 0.90);
                        canvas.DrawCircle(rx, midY, 8.2f, fill);
                        fill.MaskFilter = null;
                    }
                    fill.Color = on ? Sk(vCols[vi], 1.0) : new SKColor(38, 48, 66, 255);
                    canvas.DrawCircle(rx, midY, 4.4f, fill);
                    if (on)
                    {
                        fill.Color = new SKColor(255, 255, 255, 140);
                        canvas.DrawCircle(rx - 1.1f, midY - 1.1f, 1.3f, fill);
                    }
                    rx -= 15.5f;
                }
                rx -= 10f;

                // Resonance 4-segment glowing studio LED bar (0..15)
                if (hr.Width >= 300)
                {
                    float resNorm = ch.Resonance / 15f;
                    for (int ri = 3; ri >= 0; ri--)
                    {
                        bool lit = ch.FilterActive && resNorm >= (ri + 0.5f) / 4f;
                        var segCol = ri == 3 ? new SKColor(255, 102, 92, 255) : new SKColor(245, 184, 84, 255);
                        var segR = new SKRect(rx - 6.5f, midY - 6f, rx, midY + 6f);
                        if (lit)
                        {
                            fill.MaskFilter = LedBlur;
                            fill.Color = segCol.WithAlpha(150);
                            canvas.DrawRoundRect(segR, 2f, 2f, fill);
                            fill.MaskFilter = null;
                        }
                        fill.Color = lit ? segCol : new SKColor(32, 41, 56, 255);
                        canvas.DrawRoundRect(segR, 1.8f, 1.8f, fill);
                        rx -= 9.5f;
                    }
                    rx -= 12f;
                }

                // Wide Cutoff horizontal phosphor gauge ($00..$FF)
                if (hr.Width >= 240)
                {
                    float barW = Math.Clamp(hr.Width * 0.14f, 84f, 150f);
                    float bx0 = rx - barW;
                    var track = new SKRect(bx0, midY - 4.5f, rx, midY + 4.5f);
                    fill.Color = new SKColor(20, 27, 40, 255);
                    canvas.DrawRoundRect(track, 3.5f, 3.5f, fill);
                    if (ch.FilterActive && ch.Cutoff > 0)
                    {
                        float fw = Math.Max(4f, barW * (ch.Cutoff / 255f));
                        var barCol = ch.FilterConflict
                            ? new SKColor(255, 92, 92, 255)
                            : new SKColor(61, 214, 198, 255);
                        var fillR = new SKRect(bx0, midY - 4.5f, bx0 + fw, midY + 4.5f);
                        fill.MaskFilter = LedBlur;
                        fill.Color = barCol.WithAlpha(130);
                        canvas.DrawRoundRect(fillR, 3.5f, 3.5f, fill);
                        fill.MaskFilter = null;
                        fill.Color = barCol;
                        canvas.DrawRoundRect(fillR, 3.5f, 3.5f, fill);
                    }
                    stroke.Color = new SKColor(52, 66, 92, 255);
                    canvas.DrawRoundRect(track, 3.5f, 3.5f, stroke);
                    rx = bx0 - 12f;
                }

                // Filter status LED dot
                Color fDotCol = ch.FilterConflict
                    ? Color.Parse("#FF5C5C")
                    : (ch.FilterActive ? Color.Parse("#F0B45A") : Color.Parse("#364663"));
                if (ch.FilterActive || ch.FilterConflict)
                {
                    fill.MaskFilter = LedBlur;
                    fill.Color = Sk(fDotCol, 0.85);
                    canvas.DrawCircle(rx - 2f, midY, 7.5f, fill);
                    fill.MaskFilter = null;
                }
                fill.Color = Sk(fDotCol, 1.0);
                canvas.DrawCircle(rx - 2f, midY, 3.8f, fill);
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
                if (!c.Muted && !c.IsModulatorOnly)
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
                stroke.StrokeWidth = c.IsModulatorOnly ? Math.Max(1.1f, traceWidth * 0.85f) : traceWidth;
                stroke.Color = Sk(c.Color, c.IsModulatorOnly ? 0.62 * dim : dim);
                if (c.IsModulatorOnly)
                    stroke.PathEffect = t_modDash ??= SKPathEffect.CreateDash([4f, 3f], 0f);
                canvas.DrawPath(path, stroke);
                if (c.IsModulatorOnly)
                    stroke.PathEffect = null;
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

        // Stage Mode: 24-segment Studio LED VU Meter with Phosphor Glow & Peak-Hold inside MASTER cell header
        if (_f.StageMode && _f.Cells.Length > 0)
        {
            var mf = _f.Cells[^1].Frame;
            if (mf.Width >= 230)
            {
                int segs = mf.Width >= 420 ? 24 : 16;
                float segW = mf.Width >= 420 ? 7.5f : 6.0f;
                float segGap = 2.5f;
                float totalW = segs * segW + (segs - 1) * segGap;
                float x0 = (float)mf.Right - totalW - 12f;
                float y0 = (float)mf.Y + 7.5f;
                float segH = 11.0f;
                int rmsLit = (int)Math.Round(Math.Clamp(_f.MasterRms * 1.45f, 0f, 1f) * segs);
                int peakIdx = (int)Math.Round(Math.Clamp(_f.MasterPeak, 0f, 1f) * (segs - 1));
                int amberStart = (int)(segs * 0.65);
                int redStart = (int)(segs * 0.84);
                for (int i = 0; i < segs; i++)
                {
                    float sx = x0 + i * (segW + segGap);
                    bool isPeak = _f.MasterPeak > 0.04f && i == peakIdx;
                    bool isLit = i < rmsLit || isPeak;
                    SKColor segCol = i >= redStart
                        ? new SKColor(255, 86, 86, 255)    // red clip zone
                        : i >= amberStart
                            ? new SKColor(245, 184, 76, 255) // amber hot zone
                            : new SKColor(58, 214, 152, 255); // emerald normal zone
                    var segR = new SKRect(sx, y0, sx + segW, y0 + segH);
                    if (isLit && (_f.EnhancedGlow || isPeak))
                    {
                        fill.MaskFilter = LedBlur;
                        fill.Color = segCol.WithAlpha(isPeak ? (byte)200 : (byte)110);
                        canvas.DrawRoundRect(segR, 2f, 2f, fill);
                        fill.MaskFilter = null;
                    }
                    fill.Color = isLit ? segCol : new SKColor(28, 36, 50, 255);
                    canvas.DrawRoundRect(segR, 1.8f, 1.8f, fill);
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

        // Spectrum (Modern Mastering Analyzer: dB/Hz grid + smooth phosphor curve + neon gradient fill + falling peak caps)
        if (_f.Bins is { Length: > 1 } bins)
        {
            var sr = _f.SpecRect;
            int n = bins.Length;
            float left = (float)sr.X + 4f;
            float right = (float)sr.Right - 4f;
            float top = (float)(sr.Y + (_f.StageMode ? 26 : 16));
            float bottom = (float)(sr.Bottom - (_f.StageMode ? 16 : 4));
            float plotW = Math.Max(10f, right - left);
            float plotH = Math.Max(8f, bottom - top);

            canvas.Save();
            canvas.ClipRect(Sk(sr));

            // Matching subtle dB & frequency grid
            stroke.StrokeWidth = 1f;
            stroke.Color = Sk(_f.Grid);
            for (int g = 1; g < 4; g++)
            {
                float gy = (float)Math.Round(top + plotH * g / 4f) + 0.5f;
                canvas.DrawLine(left, gy, right, gy, stroke);
            }
            for (int g = 1; g < 5; g++)
            {
                float gx = (float)Math.Round(left + plotW * g / 5f) + 0.5f;
                canvas.DrawLine(gx, top, gx, bottom, stroke);
            }
            stroke.Color = Sk(_f.Frame);
            canvas.DrawLine(left, (float)Math.Round(bottom) + 0.5f, right, (float)Math.Round(bottom) + 0.5f, stroke);

            // Subtle CRT scanlines in Stage mode
            if (_f.StageMode && _f.EnhancedGlow && plotH >= 40)
            {
                stroke.Color = new SKColor(0, 0, 0, 24);
                for (float sy = top + 2f; sy < bottom; sy += 3f)
                    canvas.DrawLine(left, sy, right, sy, stroke);
            }

            // Compute bin vertices
            Span<float> xs = stackalloc float[n];
            Span<float> ys = stackalloc float[n];
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)(n - 1);
                xs[i] = left + t * plotW;
                float mag = Math.Clamp(bins[i], 0f, 1f);
                ys[i] = bottom - mag * plotH;
            }

            // Build smooth quadratic-midpoint curve path + closed area fill path
            using var curvePath = new SKPath();
            using var areaPath = new SKPath();
            curvePath.MoveTo(xs[0], ys[0]);
            areaPath.MoveTo(xs[0], bottom);
            areaPath.LineTo(xs[0], ys[0]);
            for (int i = 1; i < n - 1; i++)
            {
                float mx = (xs[i] + xs[i + 1]) * 0.5f;
                float my = (ys[i] + ys[i + 1]) * 0.5f;
                curvePath.QuadTo(xs[i], ys[i], mx, my);
                areaPath.QuadTo(xs[i], ys[i], mx, my);
            }
            curvePath.LineTo(xs[n - 1], ys[n - 1]);
            areaPath.LineTo(xs[n - 1], ys[n - 1]);
            areaPath.LineTo(xs[n - 1], bottom);
            areaPath.Close();

            // Translucent neon gradient fill under the spectrum curve
            using var fillShader = SKShader.CreateLinearGradient(
                new SKPoint(left, top),
                new SKPoint(left, bottom),
                [new SKColor(61, 214, 198, 120), new SKColor(143, 140, 255, 58), new SKColor(255, 122, 144, 10)],
                [0f, 0.55f, 1f],
                SKShaderTileMode.Clamp);
            fill.Shader = fillShader;
            canvas.DrawPath(areaPath, fill);
            fill.Shader = null;

            // Subtle slim vertical bar accents under the curve for rhythmic punch
            float barW = Math.Max(1.5f, (plotW / n) * 0.48f);
            for (int i = 0; i < n; i++)
            {
                float mag = Math.Clamp(bins[i], 0f, 1f);
                if (mag < 0.015f) continue;
                float bh = mag * plotH;
                double t = i / (double)(n - 1);
                var col = Lerp(_f.SpecLow, _f.SpecHigh, t);
                fill.Color = Sk(col, 0.34);
                canvas.DrawRect(new SKRect(xs[i] - barW * 0.5f, bottom - bh, xs[i] + barW * 0.5f, bottom), fill);
            }

            // Horizontal neon gradient stroke (Cyan -> Amber -> Coral) with phosphor bloom
            using var strokeShader = SKShader.CreateLinearGradient(
                new SKPoint(left, top),
                new SKPoint(right, top),
                [new SKColor(61, 214, 198, 255), new SKColor(255, 178, 91, 255), new SKColor(255, 122, 144, 255)],
                [0f, 0.52f, 1f],
                SKShaderTileMode.Clamp);

            glow.Shader = strokeShader;
            glow.StrokeWidth = _f.StageMode ? 5.5f : 3.5f;
            glow.Color = new SKColor(255, 255, 255, _f.EnhancedGlow ? (byte)175 : (byte)120);
            canvas.DrawPath(curvePath, glow);
            glow.Shader = null;

            stroke.Shader = strokeShader;
            stroke.StrokeWidth = _f.StageMode ? 2.0f : 1.4f;
            stroke.Color = SKColors.White;
            canvas.DrawPath(curvePath, stroke);
            stroke.Shader = null;

            // Floating glowing Peak-Hold caps
            if (_f.SpecPeaks is { Length: > 0 } peaks)
            {
                int pn = Math.Min(n, peaks.Length);
                float capW = Math.Max(3f, (plotW / n) * 0.62f);
                for (int i = 0; i < pn; i++)
                {
                    float pk = Math.Clamp(peaks[i], 0f, 1f);
                    if (pk < 0.025f) continue;
                    float py = bottom - pk * plotH;
                    double t = i / (double)(n - 1);
                    var col = Lerp(_f.SpecLow, _f.SpecHigh, t);
                    fill.Color = Sk(col, 0.92);
                    canvas.DrawRoundRect(new SKRect(xs[i] - capW * 0.5f, py - 1.4f, xs[i] + capW * 0.5f, py + 0.8f), 1f, 1f, fill);
                }
            }

            canvas.Restore();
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
