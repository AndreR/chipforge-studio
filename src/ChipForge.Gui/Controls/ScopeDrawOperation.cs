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
    public bool ExpandedVfd { get; init; }
    public bool VfdMode { get; init; }
    public required int ChipCount { get; init; }
    public StageChipTelemetry[]? ChipTelemetry { get; init; }
    public ModBridge[]? ModBridges { get; init; }
    public float MasterRms { get; init; }
    public float MasterPeak { get; init; }
}

/// <summary>Hardware voice modulation bridge rendered between modulator and carrier scopes in StageMode.</summary>
internal readonly record struct ModBridge(
    Rect FromFrame,
    Rect ToFrame,
    byte ModFlags,
    bool SourceMuted,
    bool IsAudibleModulator,
    float FromModX = float.NaN,
    float ToSynX = float.NaN,
    float ToRngX = float.NaN);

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
    string VolumeLabel,
    string[] VoiceNotes,
    float ChipBusLevel);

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
    public string? VfdHeaderText { get; init; }
    public Color? VfdHeaderColor { get; init; }
    public string? VfdHeaderRightText { get; init; }
    public Color? VfdHeaderRightColor { get; init; }
    public IReadOnlyList<VfdAnnunciator>? VfdHeaderAnnunciators { get; init; }
    public float VfdRightReserved { get; init; }
    public string? VfdSegPrefix { get; init; }
    public string? VfdSegText { get; init; }
    public Color? VfdSegColor { get; init; }
    public string? VfdSeg2Prefix { get; init; }
    public string? VfdSeg2Text { get; init; }
    public Color? VfdSeg2Color { get; init; }
    public string? VfdSeg3Prefix { get; init; }
    public string? VfdSeg3Text { get; init; }
    public Color? VfdSeg3Color { get; init; }
    public float? VfdBusMeterLevel { get; init; }
    public string? ModReticleText { get; init; }
}

internal readonly record struct RollPitchPoint(float X, float Y);

internal readonly record struct RollNote(float X0, float X1, float Y, Color Color, bool Playing, byte ChipIndex = 0, RollPitchPoint[]? PitchPts = null);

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
    private static readonly SKTypeface SharedVfdTypeface = SKTypeface.FromFamilyName("Consolas", SKFontStyle.Bold);
    [ThreadStatic] private static SKPaint? t_fill, t_stroke, t_glow, t_bloomPaint;
    [ThreadStatic] private static SKPaint? t_vfdLabelPaint, t_expTextPaint, t_expGlowPaint;
    [ThreadStatic] private static SKFont? t_vfdFont, t_expFontTitle, t_expFontVal, t_expFontMicro;
    [ThreadStatic] private static SKPathEffect? t_modDash;
    [ThreadStatic] private static byte[]? t_rollGrid, t_rollAlpha;
    [ThreadStatic] private static SKPath[]? t_dimPaths, t_midPaths, t_litPaths, t_cellPaths;
    [ThreadStatic] private static SKPath? t_specCyanPath, t_specAmberPath, t_specRedPath;
    [ThreadStatic] private static SKPath? t_vuMeshPath, t_curvePath, t_areaPath;
    [ThreadStatic] private static SKPath? t_vuOffPath, t_vuNormPath, t_vuAmberPath, t_vuRedPath;
    [ThreadStatic] private static SKPath? t_hdrOffPath, t_hdrLit1Path, t_hdrLit2Path, t_expDotPath, t_bloomClipPath, t_bridgePath, t_pbPath;
    [ThreadStatic] private static Dictionary<uint, SKPath>? t_rollGlowPaths;
    [ThreadStatic] private static SKSurface? t_bloomSurface;
    [ThreadStatic] private static int t_bloomW, t_bloomH;
    [ThreadStatic] private static SKShader? t_specFillShader, t_specStrokeShader;
    [ThreadStatic] private static (float Left, float Top, float Right, float Bottom) t_specShaderBounds;
    private static readonly Dictionary<(int Cols, int Rows, int W, int H), SKImage> SpecGridCache = [];
    private static readonly Dictionary<(int W, int H), SKImage> StdHeaderBgCache = [];
    private static readonly System.Threading.Lock SpecGridCacheLock = new();
    private static readonly SKMaskFilter GlowBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 2.4f);
    private static readonly SKMaskFilter LedBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 2.0f);
    private static readonly SKMaskFilter VfdSpecBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 3.0f);
    private static readonly SKImageFilter GlowImgFilter = SKImageFilter.CreateBlur(2.4f, 2.4f);
    private static readonly SKImageFilter StageGlowImgFilter = SKImageFilter.CreateBlur(5.2f, 5.2f);
    private static readonly SKSamplingOptions BilinearSampling = new(SKFilterMode.Linear, SKMipmapMode.None);
    private static readonly SKShader CellScanlineShader = CreateScanlineShader(26);
    private static readonly SKShader SpecScanlineShader = CreateScanlineShader(24);

    private static SKShader CreateScanlineShader(byte alpha)
    {
        using var bmp = new SKBitmap(1, 3, SKColorType.Rgba8888, SKAlphaType.Premul);
        bmp.SetPixel(0, 0, SKColors.Transparent);
        bmp.SetPixel(0, 1, SKColors.Transparent);
        bmp.SetPixel(0, 2, new SKColor(0, 0, 0, alpha));
        return SKShader.CreateBitmap(bmp, SKShaderTileMode.Repeat, SKShaderTileMode.Repeat);
    }

    private static SKColor Sk(Color c, double alpha = 1) =>
        new(c.R, c.G, c.B, (byte)Math.Clamp(c.A * alpha, 0, 255));

    private static SKRect Sk(Rect r) => new((float)r.X, (float)r.Y, (float)r.Right, (float)r.Bottom);

    internal void RenderSkia(SKCanvas canvas)
    {
        var fill = t_fill ??= new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        var stroke = t_stroke ??= new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
        var glow = t_glow ??= new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, MaskFilter = GlowBlur };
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
        if (_f.StageMode && _f.ExpandedVfd && _f.ChipTelemetry is { Length: > 0 } vfdChips)
        {
            DrawExpandedVfdHeaders(canvas, vfdChips, fill, stroke);
        }
        else if (_f.StageMode && _f.ChipTelemetry is { Length: > 0 } chips)
        {
            var vfdFont = t_vfdFont ??= new SKFont(SharedVfdTypeface, 8.2f);
            var vfdLabelPaint = t_vfdLabelPaint ??= new SKPaint
            {
                IsAntialias = true,
                Color = new SKColor(125, 165, 190, 210),
            };

            var hdrOff = t_hdrOffPath ??= new SKPath();
            var hdrLit1 = t_hdrLit1Path ??= new SKPath();
            var hdrLit2 = t_hdrLit2Path ??= new SKPath();

            foreach (var ch in chips)
            {
                var hr = Sk(ch.Rect);
                // Cached dark-glass VFD bezel + dot-matrix phosphor grid + top reflection + border
                if (!DrawStdHeaderBgImage(canvas, hr.Left, hr.Top, (int)MathF.Ceiling(hr.Width), (int)MathF.Ceiling(hr.Height)))
                {
                    fill.Color = new SKColor(6, 10, 15, 255);
                    canvas.DrawRoundRect(hr, 5, 5, fill);
                    stroke.StrokeWidth = 1f;
                    stroke.Color = new SKColor(34, 52, 70, 255);
                    canvas.DrawRoundRect(new SKRect(hr.Left + 0.5f, hr.Top + 0.5f, hr.Right - 0.5f, hr.Bottom - 0.5f), 5, 5, stroke);
                }

                // Top accent line in chip primary color
                fill.Color = Sk(ch.AccentColor, 0.90);
                canvas.DrawRect(new SKRect(hr.Left + 4, hr.Top, hr.Right - 4, hr.Top + 2f), fill);

                float midY = hr.MidY + 2.5f;
                float labelY = hr.Top + 10.5f;
                // Right-aligned VFD indicators: [3 Voice LEDs] [Res 4-LED] [Cutoff 10-seg VFD] [Filter LED]
                float rx = hr.Right - 14f;

                // 3 Larger Glowing Voice Activity LEDs (V1, V2, V3) + micro-label "1 2 3"
                Color[] vCols = [ch.V0Color, ch.V1Color, ch.V2Color];
                for (int vi = 2; vi >= 0; vi--)
                {
                    bool on = (ch.ActiveVoiceMask & (1 << vi)) != 0;
                    if (on)
                    {
                        fill.MaskFilter = LedBlur;
                        fill.Color = Sk(vCols[vi], 0.92);
                        canvas.DrawCircle(rx, midY + 1f, 7.8f, fill);
                        fill.MaskFilter = null;
                    }
                    fill.Color = on ? Sk(vCols[vi], 1.0) : new SKColor(24, 34, 46, 255);
                    canvas.DrawCircle(rx, midY + 1f, 4.1f, fill);
                    if (on)
                    {
                        fill.Color = new SKColor(255, 255, 255, 150);
                        canvas.DrawCircle(rx - 1.0f, midY, 1.2f, fill);
                    }
                    rx -= 15.0f;
                }
                canvas.DrawText("1  2  3", rx + 11.5f, labelY, SKTextAlign.Left, vfdFont, vfdLabelPaint);
                rx -= 11f;

                // Resonance 4-segment glowing VFD bar (0..15) + micro-label "RES" (batched by color)
                if (hr.Width >= 300)
                {
                    hdrOff.Rewind();
                    hdrLit1.Rewind();
                    hdrLit2.Rewind();
                    float resNorm = ch.Resonance / 15f;
                    for (int ri = 3; ri >= 0; ri--)
                    {
                        bool lit = ch.FilterActive && resNorm >= (ri + 0.5f) / 4f;
                        var segR = new SKRect(rx - 6.0f, midY - 4.0f, rx, midY + 6.5f);
                        if (!lit) hdrOff.AddRoundRect(segR, 1.5f, 1.5f);
                        else if (ri == 3) hdrLit2.AddRoundRect(segR, 1.5f, 1.5f);
                        else hdrLit1.AddRoundRect(segR, 1.5f, 1.5f);
                        rx -= 8.8f;
                    }
                    if (!hdrOff.IsEmpty)
                    {
                        fill.Color = new SKColor(22, 32, 44, 255);
                        canvas.DrawPath(hdrOff, fill);
                    }
                    if (!hdrLit1.IsEmpty)
                    {
                        var amberCol = new SKColor(245, 184, 84, 255);
                        fill.MaskFilter = LedBlur;
                        fill.Color = amberCol.WithAlpha(155);
                        canvas.DrawPath(hdrLit1, fill);
                        fill.MaskFilter = null;
                        fill.Color = amberCol;
                        canvas.DrawPath(hdrLit1, fill);
                    }
                    if (!hdrLit2.IsEmpty)
                    {
                        var redCol = new SKColor(255, 102, 92, 255);
                        fill.MaskFilter = LedBlur;
                        fill.Color = redCol.WithAlpha(155);
                        canvas.DrawPath(hdrLit2, fill);
                        fill.MaskFilter = null;
                        fill.Color = redCol;
                        canvas.DrawPath(hdrLit2, fill);
                    }
                    canvas.DrawText("RES", rx + 5f, labelY, SKTextAlign.Left, vfdFont, vfdLabelPaint);
                    rx -= 12f;
                }

                // Segmented 10-bar VFD Cutoff gauge ($00..$FF) + micro-label "CUT" (batched)
                if (hr.Width >= 240)
                {
                    const int cutSegs = 10;
                    float segW = Math.Clamp(hr.Width * 0.011f, 5.5f, 8.5f);
                    float segGap = 2.0f;
                    float barW = cutSegs * segW + (cutSegs - 1) * segGap;
                    float bx0 = rx - barW;
                    int litSegs = ch.FilterActive && ch.Cutoff > 0
                        ? Math.Clamp((int)Math.Ceiling((ch.Cutoff / 255f) * cutSegs), 1, cutSegs)
                        : 0;
                    var barCol = ch.FilterConflict
                        ? new SKColor(255, 92, 92, 255)
                        : new SKColor(61, 214, 198, 255);
                    hdrOff.Rewind();
                    hdrLit1.Rewind();
                    for (int si = 0; si < cutSegs; si++)
                    {
                        bool lit = si < litSegs;
                        float sx = bx0 + si * (segW + segGap);
                        var segR = new SKRect(sx, midY - 3.5f, sx + segW, midY + 6.0f);
                        (lit ? hdrLit1 : hdrOff).AddRoundRect(segR, 1.2f, 1.2f);
                    }
                    if (!hdrOff.IsEmpty)
                    {
                        fill.Color = new SKColor(20, 30, 42, 255);
                        canvas.DrawPath(hdrOff, fill);
                    }
                    if (!hdrLit1.IsEmpty)
                    {
                        fill.MaskFilter = LedBlur;
                        fill.Color = barCol.WithAlpha(120);
                        canvas.DrawPath(hdrLit1, fill);
                        fill.MaskFilter = null;
                        fill.Color = barCol;
                        canvas.DrawPath(hdrLit1, fill);
                    }
                    canvas.DrawText("CUT", bx0, labelY, SKTextAlign.Left, vfdFont, vfdLabelPaint);
                    rx = bx0 - 14f;
                }

                // Filter status LED dot + micro-label "FLT" (or "CNF" on conflict)
                Color fDotCol = ch.FilterConflict
                    ? Color.Parse("#FF5C5C")
                    : (ch.FilterActive ? Color.Parse("#F0B45A") : Color.Parse("#2B3B4E"));
                if (ch.FilterActive || ch.FilterConflict)
                {
                    fill.MaskFilter = LedBlur;
                    fill.Color = Sk(fDotCol, 0.90);
                    canvas.DrawCircle(rx - 2f, midY + 1f, 7.5f, fill);
                    fill.MaskFilter = null;
                }
                fill.Color = Sk(fDotCol, 1.0);
                canvas.DrawCircle(rx - 2f, midY + 1f, 3.8f, fill);
                canvas.DrawText(ch.FilterConflict ? "CNF" : "FLT", rx - 10f, labelY, SKTextAlign.Left, vfdFont, vfdLabelPaint);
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

        int cellCount = _f.Cells.Length;
        var cellPaths = t_cellPaths;
        if (cellPaths is null || cellPaths.Length < cellCount)
        {
            int oldLen = cellPaths?.Length ?? 0;
            Array.Resize(ref cellPaths, Math.Max(cellCount, 16));
            for (int i = oldLen; i < cellPaths.Length; i++)
                cellPaths[i] = new SKPath();
            t_cellPaths = cellPaths;
        }

        // Pass 1: cell backgrounds, grids, CRT scanlines, and trace path construction
        bool hasActiveBloom = false;
        for (int ci = 0; ci < cellCount; ci++)
        {
            var c = _f.Cells[ci];
            var fr = Sk(c.Frame);
            Color cellBgCol = _f.StageMode && !c.Muted
                ? Lerp(_f.CellBackground, c.Color, c.Highlight ? 0.055 : 0.03)
                : _f.CellBackground;
            fill.Color = Sk(cellBgCol);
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

            // Optional subtle CRT scanlines in Stage mode (cached 1x3 bitmap shader)
            if (_f.StageMode && _f.EnhancedGlow && b.Height >= 40)
            {
                fill.IsAntialias = false;
                fill.Color = SKColors.White;
                fill.Shader = CellScanlineShader;
                canvas.DrawRect(Sk(b), fill);
                fill.Shader = null;
                fill.IsAntialias = true;
            }

            // Build trace path once for both bloom and sharp foreground passes
            var path = cellPaths[ci];
            path.Rewind();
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
                    hasActiveBloom = true;
            }
        }

        // Quarter-resolution offscreen bloom pass for all active oscilloscope traces combined
        if (hasActiveBloom)
        {
            int bloomW = Math.Max(1, (int)MathF.Ceiling((float)_f.Bounds.Width * 0.25f));
            int bloomH = Math.Max(1, (int)MathF.Ceiling((float)_f.Bounds.Height * 0.25f));
            if (t_bloomSurface is null || t_bloomW != bloomW || t_bloomH != bloomH)
            {
                t_bloomSurface?.Dispose();
                t_bloomSurface = SKSurface.Create(new SKImageInfo(bloomW, bloomH, SKColorType.Rgba8888, SKAlphaType.Premul));
                t_bloomW = bloomW;
                t_bloomH = bloomH;
            }
            if (t_bloomSurface is { } bloomSurf)
            {
                var bc = bloomSurf.Canvas;
                bc.Clear(SKColors.Transparent);
                bc.Save();
                bc.Scale(bloomW / Math.Max(1f, (float)_f.Bounds.Width), bloomH / Math.Max(1f, (float)_f.Bounds.Height));
                bc.Translate(-(float)_f.Bounds.Left, -(float)_f.Bounds.Top);

                stroke.PathEffect = null;
                stroke.Shader = null;
                float normalBloomWidth = (_f.StageMode && _f.EnhancedGlow) ? 7.0f : (_f.StageMode ? 5.0f : 4.0f);
                double bloomAlpha = (_f.StageMode && _f.EnhancedGlow) ? 0.50 : 0.55;
                var bloomClip = t_bloomClipPath ??= new SKPath();
                bloomClip.Rewind();
                for (int ci = 0; ci < cellCount; ci++)
                {
                    var c = _f.Cells[ci];
                    if (c.Samples is not { Length: > 1 } || c.Muted) continue;
                    var bodyRect = Sk(c.Body);
                    bloomClip.AddRect(bodyRect);
                    stroke.StrokeWidth = c.IsModulatorOnly
                        ? (_f.StageMode ? 3.2f : 2.6f)
                        : normalBloomWidth;
                    stroke.Color = Sk(c.Color, c.IsModulatorOnly ? bloomAlpha * 0.36 : bloomAlpha);
                    bc.Save();
                    bc.ClipRect(bodyRect);
                    bc.DrawPath(cellPaths[ci], stroke);
                    bc.Restore();
                }
                bc.Restore();

                using var bloomImg = bloomSurf.Snapshot();
                if (bloomImg is not null)
                {
                    var bloomPaint = t_bloomPaint ??= new SKPaint { IsAntialias = true };
                    bloomPaint.ImageFilter = (_f.StageMode && _f.EnhancedGlow) ? StageGlowImgFilter : GlowImgFilter;
                    canvas.Save();
                    canvas.ClipPath(bloomClip);
                    canvas.DrawImage(bloomImg, Sk(_f.Bounds), BilinearSampling, bloomPaint);
                    canvas.Restore();
                    bloomPaint.ImageFilter = null;
                }
            }
        }

        // Pass 2: sharp foreground traces, cell frames, and VFD header strips / LEDs
        for (int ci = 0; ci < cellCount; ci++)
        {
            var c = _f.Cells[ci];
            var fr = Sk(c.Frame);
            var b = c.Body;
            float cy = (float)(b.Y + b.Height / 2);
            double dim = c.Muted ? 0.35 : 1.0;

            if (c.Samples is { Length: > 1 })
            {
                if (c.IsModulatorOnly)
                {
                    stroke.StrokeWidth = 1.15f;
                    stroke.StrokeCap = SKStrokeCap.Round;
                    stroke.Color = Sk(c.Color, 0.62 * dim);
                    stroke.PathEffect = t_modDash ??= SKPathEffect.CreateDash([1.6f, 2.2f], 0f);
                    canvas.DrawPath(cellPaths[ci], stroke);
                    stroke.PathEffect = null;
                    stroke.StrokeCap = SKStrokeCap.Butt;
                }
                else
                {
                    stroke.StrokeWidth = traceWidth;
                    stroke.Color = Sk(c.Color, dim);
                    canvas.DrawPath(cellPaths[ci], stroke);
                }
            }
            else
            {
                stroke.StrokeWidth = _f.StageMode ? 1.5f : 1.2f;
                stroke.Color = Sk(c.Color, 0.28 * dim);
                canvas.DrawLine((float)b.X + 2, cy, (float)b.Right - 2, cy, stroke);
            }

            if (_f.StageMode && b.Height >= 30 && !string.IsNullOrEmpty(c.ModReticleText))
            {
                var retFont = t_vfdFont ??= new SKFont(SharedVfdTypeface, 9.2f);
                retFont.Size = 9.0f;
                fill.Color = new SKColor(255, 178, 91, c.Muted ? (byte)105 : (byte)175);
                canvas.DrawText(c.ModReticleText, (float)b.Left + 7f, (float)b.Bottom - 6f, SKTextAlign.Left, retFont, fill);
            }

            // Integrated VFD Header Strip above CRT waveform BEFORE cell border so top round corners stay crisp
            if (_f.StageMode && _f.VfdMode && (!string.IsNullOrEmpty(c.VfdHeaderText) || !string.IsNullOrEmpty(c.VfdSegText)))
            {
                var hRect = new SKRect(fr.Left + 1f, fr.Top + 1f, fr.Right - 1f, Math.Max(fr.Top + 14f, (float)c.Body.Top - 1f));
                VfdDisplayControl.DrawVfdStripHeader(
                    canvas,
                    hRect,
                    c.VfdHeaderText ?? "",
                    c.VfdHeaderColor ?? VfdDisplayControl.VfdCyan,
                    c.VfdHeaderAnnunciators,
                    fill,
                    stroke,
                    c.VfdRightReserved,
                    c.VfdSegPrefix,
                    c.VfdSegText,
                    c.VfdSegColor,
                    c.VfdSeg2Prefix,
                    c.VfdSeg2Text,
                    c.VfdSeg2Color,
                    topCornerRadius: Math.Max(1f, cellRadius - 1f),
                    busMeterLevel: c.VfdBusMeterLevel,
                    dotRightText: c.VfdHeaderRightText,
                    dotRightColor: c.VfdHeaderRightColor,
                    seg3PrefixLabel: c.VfdSeg3Prefix,
                    seg3Text: c.VfdSeg3Text,
                    seg3Color: c.VfdSeg3Color);
            }
            // LED (minimal mode)
            else if (c.LedPos != default)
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

            // Frame drawn AFTER header strip so upper rounded corners wrap the VFD bezel cleanly
            stroke.StrokeWidth = 1;
            stroke.Color = c.Highlight && !c.Muted ? Sk(c.Color, _f.StageMode ? 0.65 : 0.55) : Sk(_f.Frame);
            canvas.DrawRoundRect(new SKRect(fr.Left + 0.5f, fr.Top + 0.5f, fr.Right - 0.5f, fr.Bottom - 0.5f), cellRadius, cellRadius, stroke);
        }

        // Roll / spectrum cell backgrounds
        fill.Color = Sk(_f.CellBackground);
        if (_f.RollNotes is not null)
        {
            var rr = Sk(_f.RollRect);
            fill.Color = (_f.StageMode && _f.VfdMode) ? new SKColor(4, 9, 12, 255) : Sk(_f.CellBackground);
            canvas.DrawRoundRect(rr, cellRadius, cellRadius, fill);
            if (_f.StageMode && _f.VfdMode)
            {
                var rh = new SKRect(rr.Left + 1f, rr.Top + 1f, rr.Right - 1f, rr.Top + 21f);
                int chipCnt = Math.Clamp(_f.ChipCount, 1, 3);
                bool singleSid = chipCnt == 1;
                VfdAnnunciator[] rollAnns =
                [
                    new("SID1", true, VfdDisplayControl.VfdCyan),
                    new("SID2", !singleSid && chipCnt >= 2, VfdDisplayControl.VfdAmber),
                    new("SID3", !singleSid && chipCnt >= 3, Color.Parse("#78FF9C")),
                    new("V1", singleSid, VfdDisplayControl.VfdCyan),
                    new("V2", singleSid, VfdDisplayControl.VfdAmber),
                    new("V3", singleSid, Color.Parse("#78FF9C")),
                ];
                VfdDisplayControl.DrawVfdStripHeader(canvas, rh, "PIANO ROLL", VfdDisplayControl.VfdCyan,
                    rollAnns, fill, stroke);
            }
        }
        if (_f.Bins is not null)
        {
            var srBg = Sk(_f.SpecRect);
            fill.Color = (_f.StageMode && _f.VfdMode) ? new SKColor(4, 9, 12, 255) : Sk(_f.CellBackground);
            canvas.DrawRoundRect(srBg, cellRadius, cellRadius, fill);
            if (_f.StageMode && _f.VfdMode)
            {
                var sh = new SKRect(srBg.Left + 1f, srBg.Top + 1f, srBg.Right - 1f, srBg.Top + 21f);
                VfdDisplayControl.DrawVfdStripHeader(canvas, sh, "SPECTRUM RTA", VfdDisplayControl.VfdCyan,
                    [new("55HZ-10KHZ", true, VfdDisplayControl.VfdAmber, Boxed: false)], fill, stroke);
            }
        }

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
                int rmsLit = (int)Math.Round(Math.Clamp(_f.MasterRms * 2.15f, 0f, 1f) * segs);
                int peakIdx = (int)Math.Round(Math.Clamp(_f.MasterPeak, 0f, 1f) * (segs - 1));
                int amberStart = (int)(segs * 0.65);
                int redStart = (int)(segs * 0.84);
                var vuOff = t_vuOffPath ??= new SKPath();
                var vuNorm = t_vuNormPath ??= new SKPath();
                var vuAmber = t_vuAmberPath ??= new SKPath();
                var vuRed = t_vuRedPath ??= new SKPath();
                vuOff.Rewind();
                vuNorm.Rewind();
                vuAmber.Rewind();
                vuRed.Rewind();

                SKColor normCol = _f.VfdMode ? new SKColor(70, 250, 224, 255) : new SKColor(58, 214, 152, 255);
                SKColor amberCol = _f.VfdMode ? new SKColor(255, 170, 59, 255) : new SKColor(245, 184, 76, 255);
                SKColor redCol = _f.VfdMode ? new SKColor(255, 77, 97, 255) : new SKColor(255, 86, 86, 255);
                bool hasPeak = false;
                SKRect peakRect = default;
                SKColor peakCol = default;

                for (int i = 0; i < segs; i++)
                {
                    float sx = x0 + i * (segW + segGap);
                    bool isPeak = _f.MasterPeak > 0.04f && i == peakIdx;
                    bool isLit = i < rmsLit || isPeak;
                    var segR = new SKRect(sx, y0, sx + segW, y0 + segH);
                    SKPath dst = !isLit ? vuOff : (i >= redStart ? vuRed : (i >= amberStart ? vuAmber : vuNorm));
                    if (_f.VfdMode)
                        dst.AddRect(segR);
                    else
                        dst.AddRoundRect(segR, 1.8f, 1.8f);
                    if (isPeak)
                    {
                        hasPeak = true;
                        peakRect = segR;
                        peakCol = i >= redStart ? redCol : (i >= amberStart ? amberCol : normCol);
                    }
                }

                if (!vuOff.IsEmpty)
                {
                    fill.Color = _f.VfdMode ? new SKColor(72, 108, 102, 84) : new SKColor(28, 36, 50, 255);
                    canvas.DrawPath(vuOff, fill);
                }

                if (_f.EnhancedGlow)
                {
                    byte glowAlpha = _f.VfdMode ? (byte)115 : (byte)110;
                    fill.MaskFilter = LedBlur;
                    if (!vuNorm.IsEmpty) { fill.Color = normCol.WithAlpha(glowAlpha); canvas.DrawPath(vuNorm, fill); }
                    if (!vuAmber.IsEmpty) { fill.Color = amberCol.WithAlpha(glowAlpha); canvas.DrawPath(vuAmber, fill); }
                    if (!vuRed.IsEmpty) { fill.Color = redCol.WithAlpha(glowAlpha); canvas.DrawPath(vuRed, fill); }
                    fill.MaskFilter = null;
                }
                if (hasPeak)
                {
                    fill.MaskFilter = LedBlur;
                    fill.Color = peakCol.WithAlpha(200);
                    if (_f.VfdMode)
                        canvas.DrawRect(peakRect, fill);
                    else
                        canvas.DrawRoundRect(peakRect, 2f, 2f, fill);
                    fill.MaskFilter = null;
                }

                if (!vuNorm.IsEmpty) { fill.Color = normCol; canvas.DrawPath(vuNorm, fill); }
                if (!vuAmber.IsEmpty) { fill.Color = amberCol; canvas.DrawPath(vuAmber, fill); }
                if (!vuRed.IsEmpty) { fill.Color = redCol; canvas.DrawPath(vuRed, fill); }
                if (_f.VfdMode)
                {
                    var vuMesh = t_vuMeshPath ??= new SKPath();
                    vuMesh.Rewind();
                    for (float gx = x0; gx < x0 + totalW; gx += 6f)
                        vuMesh.AddRect(new SKRect(gx, y0, gx + 1f, y0 + segH));
                    if (!vuMesh.IsEmpty)
                    {
                        fill.Color = new SKColor(18, 36, 46, 44);
                        canvas.DrawPath(vuMesh, fill);
                    }
                    stroke.StrokeWidth = 0.7f;
                    stroke.Color = new SKColor(170, 95, 55, 42);
                    canvas.DrawLine(x0, y0 + segH * 0.5f, x0 + totalW, y0 + segH * 0.5f, stroke);
                }
            }
        }

        // Piano roll (standard CRT or Graphic-VFD 3-phosphor matrix in VfdMode)
        if (_f.RollNotes is { } notes)
        {
            var rr = Sk(_f.RollRect);
            canvas.Save();
            canvas.ClipRect(rr);
            if (_f.StageMode && _f.VfdMode)
            {
                float bodyLeft = rr.Left + 3f;
                float bodyRight = rr.Right - 3f;
                float bodyTop = rr.Top + 22f;
                float bodyBottom = rr.Bottom - 3f;
                float bodyW = Math.Max(12f, bodyRight - bodyLeft);
                float bodyH = Math.Max(10f, bodyBottom - bodyTop);

                // Cached discrete 4x3 offline pixel matrix + 3 tungsten heater wires
                if (VfdDisplayControl.GetPianoRollMeshImage((int)MathF.Ceiling(bodyW), (int)MathF.Ceiling(bodyH)) is { } meshImg)
                    canvas.DrawImage(meshImg, bodyLeft, bodyTop);

                const float cellW = 4f, cellH = 3f;
                int maxCols = Math.Max(1, (int)(bodyW / cellW));
                int maxRows = Math.Max(1, (int)(bodyH / cellH));
                int totalCells = maxCols * maxRows;

                // Physical pixel ownership table: 1 phosphor dot per (col, row) with sub-cell alpha balance
                // for smooth pitch-bend motion across the discrete 4x3 VFD phosphor matrix (zero-alloc).
                var grid = t_rollGrid;
                var alphaGrid = t_rollAlpha;
                if (grid is null || grid.Length < totalCells)
                {
                    int cap = Math.Max(totalCells, 4096);
                    grid = t_rollGrid = new byte[cap];
                    alphaGrid = t_rollAlpha = new byte[cap];
                }
                else if (alphaGrid is null || alphaGrid.Length < totalCells)
                {
                    alphaGrid = t_rollAlpha = new byte[grid.Length];
                }
                Array.Clear(grid, 0, totalCells);
                Array.Clear(alphaGrid, 0, totalCells);

                static void WriteVfdDot(byte[] g, byte[] a, int cols, int rows, int col, int row, byte val, byte intensity)
                {
                    if ((uint)col >= (uint)cols || (uint)row >= (uint)rows || intensity == 0)
                        return;
                    int idx = row * cols + col;
                    byte cur = g[idx];
                    bool incomingPlaying = (val & 4) != 0;
                    bool curPlaying = (cur & 4) != 0;
                    if (cur == 0 || (incomingPlaying && !curPlaying) || (incomingPlaying == curPlaying && intensity > a[idx]))
                    {
                        g[idx] = val;
                        a[idx] = intensity;
                    }
                }

                static float SamplePitchY(RollPitchPoint[] pts, float x)
                {
                    if (x <= pts[0].X) return pts[0].Y;
                    for (int i = 1; i < pts.Length; i++)
                    {
                        if (x <= pts[i].X)
                        {
                            float dx = pts[i].X - pts[i - 1].X;
                            float t = dx > 1e-4f ? (x - pts[i - 1].X) / dx : 0f;
                            return pts[i - 1].Y + t * (pts[i].Y - pts[i - 1].Y);
                        }
                    }
                    return pts[^1].Y;
                }

                foreach (var n in notes)
                {
                    if (n.X1 <= bodyLeft || n.X0 >= bodyRight) continue;
                    int g0 = (int)MathF.Round((n.X0 - bodyLeft) / cellW);
                    int g1 = Math.Max(g0 + 1, (int)MathF.Round((n.X1 - bodyLeft) / cellW));
                    if (g1 <= 0 || g0 >= maxCols) continue;
                    int c0 = Math.Clamp(g0, 0, maxCols - 1);
                    int c1 = Math.Clamp(g1 - 1, c0, maxCols - 1);
                    byte ci = (byte)(n.ChipIndex % 3);
                    byte val = (byte)((ci + 1) | (n.Playing ? 4 : 0));
                    byte baseInt = n.Playing ? (byte)255 : (byte)150;

                    if (n.PitchPts is { Length: >= 2 } pts)
                    {
                        int prevRow = -1;
                        for (int col = c0; col <= c1; col++)
                        {
                            float xCenter = bodyLeft + (col + 0.5f) * cellW;
                            float yPt = SamplePitchY(pts, xCenter);
                            float rowF = Math.Clamp((yPt - bodyTop) / cellH, 0f, Math.Max(0f, maxRows - 1.001f));
                            int r0 = (int)MathF.Floor(rowF);
                            float frac = rowF - r0;

                            // Sub-cell phosphor balance between adjacent vertical cells preserves the discrete matrix
                            // while making pitch glides look fluid across 3 px rows.
                            byte a0 = (byte)MathF.Round(baseInt * (1f - frac));
                            byte a1 = (byte)MathF.Round(baseInt * frac);
                            WriteVfdDot(grid, alphaGrid, maxCols, maxRows, col, r0, val, a0);
                            if (frac > 0.08f && r0 + 1 < maxRows)
                                WriteVfdDot(grid, alphaGrid, maxCols, maxRows, col, r0 + 1, val, a1);

                            // Vertical phosphor trail when a fast bend jumps >= 2 rows in one 4 px column.
                            if (prevRow >= 0 && Math.Abs(r0 - prevRow) >= 2)
                            {
                                byte trailInt = (byte)(n.Playing ? 120 : 75);
                                int loR = Math.Min(r0, prevRow) + 1;
                                int hiR = Math.Max(r0, prevRow) - 1;
                                for (int tr = loR; tr <= hiR; tr++)
                                    WriteVfdDot(grid, alphaGrid, maxCols, maxRows, col, tr, val, trailInt);
                            }
                            prevRow = r0;
                        }
                    }
                    else
                    {
                        int r = Math.Clamp((int)MathF.Floor((n.Y - bodyTop) / cellH), 0, maxRows - 1);
                        for (int col = c0; col <= c1; col++)
                            WriteVfdDot(grid, alphaGrid, maxCols, maxRows, col, r, val, baseInt);
                    }
                }

                var dimPaths = t_dimPaths ??= [new(), new(), new()];
                var midPaths = t_midPaths ??= [new(), new(), new()];
                var litPaths = t_litPaths ??= [new(), new(), new()];
                for (int i = 0; i < 3; i++) { dimPaths[i].Rewind(); midPaths[i].Rewind(); litPaths[i].Rewind(); }

                for (int r = 0; r < maxRows; r++)
                {
                    int rowBase = r * maxCols;
                    float py0 = bodyTop + 1f + r * cellH;
                    for (int col = 0; col < maxCols; col++)
                    {
                        int idx = rowBase + col;
                        byte val = grid[idx];
                        if (val == 0) continue;
                        int ci = (val & 3) - 1;
                        bool playing = (val & 4) != 0;
                        byte inten = alphaGrid[idx];
                        float px0 = bodyLeft + 1f + col * cellW;
                        var dotRect = new SKRect(px0, py0, px0 + 3f, py0 + 2f);
                        if (playing && inten >= 160)
                            litPaths[ci].AddRect(dotRect);
                        else if (inten >= 95)
                            midPaths[ci].AddRect(dotRect);
                        else
                            dimPaths[ci].AddRect(dotRect);
                    }
                }

                SKColor[] vfdCols = [new(70, 250, 224, 255), new(255, 170, 59, 255), new(120, 255, 156, 255)];
                fill.IsAntialias = false;
                for (int ci = 0; ci < 3; ci++)
                {
                    if (!dimPaths[ci].IsEmpty)
                    {
                        fill.Color = vfdCols[ci].WithAlpha(64);
                        canvas.DrawPath(dimPaths[ci], fill);
                    }
                    if (!midPaths[ci].IsEmpty)
                    {
                        fill.Color = vfdCols[ci].WithAlpha(132);
                        canvas.DrawPath(midPaths[ci], fill);
                    }
                    if (!litPaths[ci].IsEmpty)
                    {
                        fill.MaskFilter = LedBlur;
                        fill.Color = vfdCols[ci].WithAlpha(175);
                        canvas.DrawPath(litPaths[ci], fill);
                        fill.MaskFilter = null;
                        fill.Color = vfdCols[ci];
                        canvas.DrawPath(litPaths[ci], fill);
                    }
                }
                fill.IsAntialias = true;

                // Quantized VFD playhead column
                int pCol = Math.Clamp((int)Math.Round((_f.PlayheadX - bodyLeft) / cellW), 0, maxCols - 1);
                float pX = bodyLeft + 1f + pCol * cellW;
                fill.Color = new SKColor(255, 170, 59, 220);
                canvas.DrawRect(new SKRect(pX, bodyTop, pX + 2.5f, bodyBottom), fill);
            }
            else
            {
                var rollGlows = t_rollGlowPaths ??= new Dictionary<uint, SKPath>(16);
                if (rollGlows.Count > 32)
                {
                    foreach (var gp in rollGlows.Values) gp.Dispose();
                    rollGlows.Clear();
                }
                else
                {
                    foreach (var gp in rollGlows.Values) gp.Rewind();
                }
                bool hasPlaying = false;
                foreach (var n in notes)
                {
                    if (n.PitchPts is { Length: >= 2 } pts)
                    {
                        var nr = new SKRect(n.X0, n.Y - 1.5f, Math.Max(n.X0 + 2.5f, n.X1), n.Y + 1.5f);
                        fill.Color = Sk(n.Color, n.Playing ? 0.22 : 0.14);
                        canvas.DrawRoundRect(nr, 1f, 1f, fill);

                        var pbPath = t_pbPath ??= new SKPath();
                        pbPath.Rewind();
                        pbPath.MoveTo(pts[0].X, pts[0].Y);
                        for (int pi = 1; pi < pts.Length; pi++)
                            pbPath.LineTo(pts[pi].X, pts[pi].Y);

                        var prevCap = stroke.StrokeCap;
                        var prevJoin = stroke.StrokeJoin;
                        float prevWidth = stroke.StrokeWidth;
                        stroke.StrokeCap = SKStrokeCap.Round;
                        stroke.StrokeJoin = SKStrokeJoin.Round;
                        stroke.StrokeWidth = n.Playing ? 3.8f : 3.2f;
                        if (n.Playing)
                        {
                            stroke.MaskFilter = LedBlur;
                            stroke.Color = Sk(n.Color, 0.6);
                            canvas.DrawPath(pbPath, stroke);
                            stroke.MaskFilter = null;
                        }
                        stroke.Color = Sk(n.Color, n.Playing ? 1.0 : 0.72);
                        canvas.DrawPath(pbPath, stroke);
                        stroke.StrokeCap = prevCap;
                        stroke.StrokeJoin = prevJoin;
                        stroke.StrokeWidth = prevWidth;
                        continue;
                    }
                    var nr2 = new SKRect(n.X0, n.Y - 2f, Math.Max(n.X0 + 2.5f, n.X1), n.Y + 2f);
                    if (!n.Playing)
                    {
                        fill.Color = Sk(n.Color, 0.6);
                        canvas.DrawRoundRect(nr2, 1.5f, 1.5f, fill);
                    }
                    else
                    {
                        uint key = ((uint)n.Color.A << 24) | ((uint)n.Color.R << 16) | ((uint)n.Color.G << 8) | n.Color.B;
                        if (!rollGlows.TryGetValue(key, out var gp))
                        {
                            gp = new SKPath();
                            rollGlows[key] = gp;
                        }
                        gp.AddRoundRect(nr2, 1.5f, 1.5f);
                        hasPlaying = true;
                    }
                }
                if (hasPlaying)
                {
                    fill.MaskFilter = LedBlur;
                    foreach (var kvp in rollGlows)
                    {
                        if (kvp.Value.IsEmpty) continue;
                        byte a = (byte)(kvp.Key >> 24);
                        byte r = (byte)(kvp.Key >> 16);
                        byte g = (byte)(kvp.Key >> 8);
                        byte b = (byte)kvp.Key;
                        fill.Color = new SKColor(r, g, b, (byte)Math.Clamp(a * 0.6, 0, 255));
                        canvas.DrawPath(kvp.Value, fill);
                    }
                    fill.MaskFilter = null;
                    foreach (var kvp in rollGlows)
                    {
                        if (kvp.Value.IsEmpty) continue;
                        byte a = (byte)(kvp.Key >> 24);
                        byte r = (byte)(kvp.Key >> 16);
                        byte g = (byte)(kvp.Key >> 8);
                        byte b = (byte)kvp.Key;
                        fill.Color = new SKColor(r, g, b, a);
                        canvas.DrawPath(kvp.Value, fill);
                    }
                }
                stroke.StrokeWidth = 1.2f;
                stroke.Color = Sk(_f.Accent);
                float px = (float)Math.Round(_f.PlayheadX) + 0.5f;
                canvas.DrawLine(px, rr.Top + 15, px, rr.Bottom - 2, stroke);
            }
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
            bool vfdSpec = _f.StageMode && _f.VfdMode;
            int vfdCols = plotW >= 240f ? 32 : 16;
            float vfdColGap = vfdCols >= 32 ? 1.8f : 2.5f;
            float vfdColW = Math.Max(3f, (plotW - vfdColGap * (vfdCols - 1)) / vfdCols);
            for (int g = 1; g < 4; g++)
            {
                float gy = (float)Math.Round(top + plotH * g / 4f) + 0.5f;
                canvas.DrawLine(left, gy, right, gy, stroke);
            }
            for (int g = 1; g < 5; g++)
            {
                float gx = vfdSpec
                    ? (float)Math.Round(left + (int)Math.Round(vfdCols * g / 5f) * (vfdColW + vfdColGap) - vfdColGap * 0.5f) + 0.5f
                    : (float)Math.Round(left + plotW * g / 5f) + 0.5f;
                canvas.DrawLine(gx, top, gx, bottom, stroke);
            }
            stroke.Color = Sk(_f.Frame);
            canvas.DrawLine(left, (float)Math.Round(bottom) + 0.5f, right, (float)Math.Round(bottom) + 0.5f, stroke);

            // Subtle CRT scanlines in Stage mode (or Segmented VFD Equalizer in VfdMode!)
            if (vfdSpec)
            {
                int cols = vfdCols;
                float colGap = vfdColGap;
                float colW = vfdColW;
                int rows = Math.Clamp((int)(plotH / 5.0f), 6, 16);
                float segGap = 1.6f;
                float segH = Math.Max(2.0f, (plotH - segGap * (rows - 1)) / rows);

                int pw = (int)MathF.Ceiling(plotW), ph = (int)MathF.Ceiling(plotH);
                DrawSpecGridImage(canvas, left, top, cols, rows, pw, ph, colW, colGap, segH, segGap);

                var cyanPath = t_specCyanPath ??= new SKPath();
                var amberPath = t_specAmberPath ??= new SKPath();
                var redPath = t_specRedPath ??= new SKPath();
                cyanPath.Rewind();
                amberPath.Rewind();
                redPath.Rewind();

                int amberRow = (int)(rows * 0.56);
                int redRow = (int)(rows * 0.80);

                for (int ci = 0; ci < cols; ci++)
                {
                    int b0 = ci * n / cols;
                    int b1 = Math.Max(b0 + 1, (ci + 1) * n / cols);
                    float mag = 0f;
                    for (int bi = b0; bi < b1 && bi < n; bi++)
                        if (bins[bi] > mag) mag = bins[bi];
                    mag = Math.Clamp(mag, 0f, 1f);
                    int litRows = (int)Math.Round(mag * rows);

                    int peakRow = -1;
                    if (_f.SpecPeaks is { Length: > 0 } pkArr)
                    {
                        float pk = 0f;
                        for (int bi = b0; bi < b1 && bi < pkArr.Length; bi++)
                            if (pkArr[bi] > pk) pk = pkArr[bi];
                        if (pk > 0.04f)
                            peakRow = Math.Clamp((int)Math.Round(pk * (rows - 1)), 0, rows - 1);
                    }

                    float cx = left + ci * (colW + colGap);
                    int maxRi = Math.Max(litRows - 1, peakRow);
                    for (int ri = 0; ri <= maxRi; ri++)
                    {
                        if (ri >= litRows && ri != peakRow) continue;
                        float ry = bottom - (ri + 1) * segH - ri * segGap;
                        var segRect = new SKRect(cx, ry, cx + colW, ry + segH);
                        if (ri >= redRow)
                            redPath.AddRect(segRect);
                        else if (ri >= amberRow)
                            amberPath.AddRect(segRect);
                        else
                            cyanPath.AddRect(segRect);
                    }
                }

                static void DrawBand(SKCanvas c, SKPath p, SKPaint f, SKColor col)
                {
                    if (p.IsEmpty) return;
                    f.MaskFilter = VfdSpecBlur;
                    f.Color = col.WithAlpha(185);
                    c.DrawPath(p, f);
                    f.MaskFilter = null;
                    f.Color = col;
                    c.DrawPath(p, f);
                }

                fill.IsAntialias = false;
                DrawBand(canvas, cyanPath, fill, new SKColor(70, 250, 224, 255));
                DrawBand(canvas, amberPath, fill, new SKColor(255, 170, 59, 255));
                DrawBand(canvas, redPath, fill, new SKColor(255, 77, 97, 255));
                fill.IsAntialias = true;
            }
            else
            {
                if (_f.StageMode && _f.EnhancedGlow && plotH >= 40)
                {
                    fill.IsAntialias = false;
                    fill.Color = SKColors.White;
                    fill.Shader = SpecScanlineShader;
                    canvas.DrawRect(new SKRect(left, top, right, bottom), fill);
                    fill.Shader = null;
                    fill.IsAntialias = true;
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
            var curvePath = t_curvePath ??= new SKPath();
            var areaPath = t_areaPath ??= new SKPath();
            curvePath.Rewind();
            areaPath.Rewind();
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

            // Cached neon gradient shaders keyed by plot bounds (recreated only on resize)
            if (t_specFillShader is null || t_specStrokeShader is null || t_specShaderBounds != (left, top, right, bottom))
            {
                t_specFillShader?.Dispose();
                t_specStrokeShader?.Dispose();
                t_specFillShader = SKShader.CreateLinearGradient(
                    new SKPoint(left, top),
                    new SKPoint(left, bottom),
                    [new SKColor(61, 214, 198, 120), new SKColor(143, 140, 255, 58), new SKColor(255, 122, 144, 10)],
                    [0f, 0.55f, 1f],
                    SKShaderTileMode.Clamp);
                t_specStrokeShader = SKShader.CreateLinearGradient(
                    new SKPoint(left, top),
                    new SKPoint(right, top),
                    [new SKColor(61, 214, 198, 255), new SKColor(255, 178, 91, 255), new SKColor(255, 122, 144, 255)],
                    [0f, 0.52f, 1f],
                    SKShaderTileMode.Clamp);
                t_specShaderBounds = (left, top, right, bottom);
            }

            // Translucent neon gradient fill under the spectrum curve
            fill.Color = SKColors.White;
            fill.Shader = t_specFillShader;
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
            glow.Shader = t_specStrokeShader;
            glow.StrokeWidth = _f.StageMode ? 5.5f : 3.5f;
            glow.Color = new SKColor(255, 255, 255, _f.EnhancedGlow ? (byte)175 : (byte)120);
            canvas.DrawPath(curvePath, glow);
            glow.Shader = null;

            stroke.Shader = t_specStrokeShader;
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
            }

            canvas.Restore();
        }

        if (_f.StageMode && _f.ModBridges is { Length: > 0 } bridges)
            DrawModBridges(canvas, bridges, _f.VfdMode, stroke, glow, fill);

        canvas.Restore();
    }

    private static void DrawModBridges(
        SKCanvas canvas,
        ModBridge[] bridges,
        bool vfdMode,
        SKPaint stroke,
        SKPaint glow,
        SKPaint fill)
    {
        var path = t_bridgePath ??= new SKPath();

        void DrawTrace(bool isRm, bool active, bool muted, ModBridge m)
        {
            byte activeAlpha = muted ? (byte)110 : (byte)220;
            SKColor col = active
                ? (isRm ? new SKColor(255, 174, 62, activeAlpha) : new SKColor(70, 246, 218, activeAlpha))
                : (isRm ? new SKColor(68, 56, 40, 78) : new SKColor(42, 74, 88, 78));

            path.Rewind();
            float tipX, tipY, dirY;
            float padX, padY;

            if (m.ToFrame.Top > m.FromFrame.Bottom)
            {
                // Downward V1->V2 / V2->V3 parallel etched bus lines in the 8px vertical gap:
                // SYN runs on the upper lane (midY = y0 + 2.5) to [SYN]; RM runs on the lower lane (midY = y0 + 5.5) to [RNG]
                float xSrc = vfdMode
                    ? (!float.IsNaN(m.FromModX)
                        ? m.FromModX + (isRm ? 3.5f : -3.5f)
                        : (float)Math.Clamp(m.FromFrame.Right - (isRm ? 44.0 : 51.0), m.FromFrame.Left + 24.0, m.FromFrame.Right - 14.0))
                    : (float)Math.Clamp(m.FromFrame.Left + (isRm ? 32.0 : 22.0), m.FromFrame.Left + 12.0, m.FromFrame.Right - 12.0);
                float xDst = vfdMode
                    ? (!float.IsNaN(isRm ? m.ToRngX : m.ToSynX)
                        ? (isRm ? m.ToRngX : m.ToSynX)
                        : (float)Math.Clamp(m.ToFrame.Right - (isRm ? 74.0 : 99.0), m.ToFrame.Left + 24.0, m.ToFrame.Right - 14.0))
                    : xSrc;
                float y0 = (float)m.FromFrame.Bottom - 0.5f;
                float y1 = (float)m.ToFrame.Top + 0.5f;
                float midY = y0 + (isRm ? 5.5f : 2.5f);

                path.MoveTo(xSrc, y0);
                path.LineTo(xSrc, midY);
                path.LineTo(xDst, midY);
                path.LineTo(xDst, y1);
                padX = xSrc; padY = y0;
                tipX = xDst; tipY = y1;
                dirY = 1f;
            }
            else
            {
                // Non-crossing V3->V1 dual return buses along the right column margin:
                // RM runs inner rail (edgeX + 4.0) at y = Top + 15.0; SYN runs outer rail (edgeX + 8.0) at y = Top + 10.5
                float edgeX = (float)Math.Max(m.FromFrame.Right, m.ToFrame.Right);
                float railX = edgeX + (isRm ? 4.0f : 8.0f);
                float yOff = isRm ? 15.0f : 10.5f;
                float y0 = (float)m.FromFrame.Top + yOff;
                float y1 = (float)m.ToFrame.Top + yOff;

                path.MoveTo((float)m.FromFrame.Right - 0.5f, y0);
                path.LineTo(railX, y0);
                path.LineTo(railX, y1);
                path.LineTo((float)m.ToFrame.Right + 0.5f, y1);
                padX = (float)m.FromFrame.Right - 0.5f; padY = y0;
                tipX = (float)m.ToFrame.Right + 0.5f; tipY = y1;
                dirY = 0f;
            }

            if (active)
            {
                glow.StrokeWidth = 3.0f;
                glow.Color = col.WithAlpha((byte)(activeAlpha * 0.35f));
                canvas.DrawPath(path, glow);
            }

            stroke.StrokeWidth = active ? 1.4f : 0.95f;
            stroke.StrokeCap = SKStrokeCap.Round;
            stroke.StrokeJoin = SKStrokeJoin.Round;
            stroke.Color = col;
            canvas.DrawPath(path, stroke);
            stroke.StrokeCap = SKStrokeCap.Butt;
            stroke.StrokeJoin = SKStrokeJoin.Miter;

            fill.Color = col;
            canvas.DrawCircle(padX, padY, active ? 2.0f : 1.4f, fill);
            float ah = active ? 3.2f : 2.3f;
            path.Rewind();
            if (dirY > 0.5f)
            {
                path.MoveTo(tipX, tipY + 0.5f);
                path.LineTo(tipX - ah, tipY - ah);
                path.LineTo(tipX + ah, tipY - ah);
            }
            else
            {
                path.MoveTo(tipX - 0.5f, tipY);
                path.LineTo(tipX + ah, tipY - ah);
                path.LineTo(tipX + ah, tipY + ah);
            }
            path.Close();
            canvas.DrawPath(path, fill);
        }

        // Render inactive pre-etched traces first, then active glowing traces on top
        foreach (var m in bridges)
        {
            if ((m.ModFlags & 0x02) == 0) DrawTrace(isRm: false, active: false, m.SourceMuted, m);
            if ((m.ModFlags & 0x04) == 0) DrawTrace(isRm: true, active: false, m.SourceMuted, m);
        }
        foreach (var m in bridges)
        {
            if ((m.ModFlags & 0x02) != 0) DrawTrace(isRm: false, active: true, m.SourceMuted, m);
            if ((m.ModFlags & 0x04) != 0) DrawTrace(isRm: true, active: true, m.SourceMuted, m);
        }
    }

    internal static Color Lerp(Color a, Color b, double t) => Color.FromArgb(
        (byte)(a.A + (b.A - a.A) * t), (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    // --------------------------------------------------------------------------- Fallback path
    [ThreadStatic] private static Dictionary<uint, ImmutableSolidColorBrush>? t_fbBrushes;
    [ThreadStatic] private static Dictionary<(uint Argb, double Thickness, PenLineCap Cap), ImmutablePen>? t_fbPens;

    private static ImmutableSolidColorBrush FallbackBrush(Color c)
    {
        var map = t_fbBrushes ??= new Dictionary<uint, ImmutableSolidColorBrush>();
        uint key = ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
        if (!map.TryGetValue(key, out var brush))
        {
            if (map.Count > 512) map.Clear();
            brush = new ImmutableSolidColorBrush(c);
            map[key] = brush;
        }
        return brush;
    }

    private static ImmutablePen FallbackPen(Color c, double thickness, PenLineCap cap = PenLineCap.Flat)
    {
        var map = t_fbPens ??= new Dictionary<(uint, double, PenLineCap), ImmutablePen>();
        uint argb = ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
        var key = (argb, thickness, cap);
        if (!map.TryGetValue(key, out var pen))
        {
            if (map.Count > 256) map.Clear();
            pen = new ImmutablePen(FallbackBrush(c), thickness, lineCap: cap);
            map[key] = pen;
        }
        return pen;
    }

    private void RenderFallback(ImmediateDrawingContext ctx)
    {
        ctx.DrawRectangle(FallbackBrush(_f.Background), null, _f.Bounds, 6, 6);
        var cellBg = FallbackBrush(_f.CellBackground);
        var framePen = FallbackPen(_f.Frame, 1);
        var gridPen = FallbackPen(_f.Grid, 1);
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
                var glowPen = FallbackPen(WidgetBase.WithAlpha(c.Color, 0.25 * dim), 4, PenLineCap.Round);
                var pen = FallbackPen(WidgetBase.WithAlpha(c.Color, dim), 1.4, PenLineCap.Round);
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
                ctx.DrawLine(FallbackPen(WidgetBase.WithAlpha(c.Color, 0.28 * dim), 1.2), new Point(b.X + 2, cy), new Point(b.Right - 2, cy));
            }
            if (c.LedPos != default)
            {
                var ledCol = c.Led > 0.01f && !c.Muted ? WidgetBase.WithAlpha(c.Color, 0.35 + 0.65 * c.Led) : _f.Frame;
                ctx.DrawEllipse(FallbackBrush(ledCol), null, c.LedPos, 2.6, 2.6);
            }
        }
        if (_f.RollNotes is not null) ctx.DrawRectangle(cellBg, null, _f.RollRect, 4, 4);
        if (_f.Bins is not null) ctx.DrawRectangle(cellBg, null, _f.SpecRect, 4, 4);
        if (_f.RollNotes is { } notes)
        {
            using (ctx.PushClip(_f.RollRect))
            {
                foreach (var n in notes)
                {
                    if (n.PitchPts is { Length: >= 2 } pts)
                    {
                        var pen = FallbackPen(WidgetBase.WithAlpha(n.Color, n.Playing ? 1 : 0.7), 2.0, PenLineCap.Round);
                        ctx.DrawRectangle(FallbackBrush(WidgetBase.WithAlpha(n.Color, 0.16)), null,
                            new Rect(n.X0, n.Y - 1.5, Math.Max(2.5, n.X1 - n.X0), 3), 1, 1);
                        for (int pi = 1; pi < pts.Length; pi++)
                            ctx.DrawLine(pen, new Point(pts[pi - 1].X, pts[pi - 1].Y), new Point(pts[pi].X, pts[pi].Y));
                    }
                    else
                    {
                        ctx.DrawRectangle(FallbackBrush(WidgetBase.WithAlpha(n.Color, n.Playing ? 1 : 0.6)), null,
                            new Rect(n.X0, n.Y - 2, Math.Max(2.5, n.X1 - n.X0), 4), 1.5, 1.5);
                    }
                }
                ctx.DrawLine(FallbackPen(_f.Accent, 1.2),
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
                ctx.DrawRectangle(FallbackBrush(WidgetBase.WithAlpha(col, 0.9)), null, new Rect(x, bottom - bh, barW, bh), 1.5, 1.5);
            }
        }
    }

    private static void DrawExpandedVfdHeaders(SKCanvas canvas, StageChipTelemetry[] chips, SKPaint fill, SKPaint stroke)
    {
        var fontTitle = t_expFontTitle ??= new SKFont(SharedVfdTypeface, 11.0f);
        var fontVal = t_expFontVal ??= new SKFont(SharedVfdTypeface, 9.8f);
        var fontMicro = t_expFontMicro ??= new SKFont(SharedVfdTypeface, 8.0f);
        var textPaint = t_expTextPaint ??= new SKPaint { IsAntialias = true };
        var glowPaint = t_expGlowPaint ??= new SKPaint { IsAntialias = true, MaskFilter = LedBlur };

        var vfdCyan = new SKColor(54, 245, 202, 255);
        var vfdAmber = new SKColor(255, 176, 59, 255);
        var vfdRed = new SKColor(255, 84, 104, 255);
        var vfdDim = new SKColor(22, 46, 58, 255);
        var vfdLabel = new SKColor(92, 162, 178, 210);

        void DrawVfdText(string s, float x, float y, SKFont font, SKColor col, bool bloom = true)
        {
            if (bloom)
            {
                glowPaint.Color = col.WithAlpha(115);
                canvas.DrawText(s, x, y, SKTextAlign.Left, font, glowPaint);
            }
            textPaint.Color = col;
            canvas.DrawText(s, x, y, SKTextAlign.Left, font, textPaint);
        }

        foreach (var ch in chips)
        {
            var hr = Sk(ch.Rect);
            // Smoked VFD glass casing + metallic bezel
            fill.Color = new SKColor(3, 7, 11, 255);
            canvas.DrawRoundRect(hr, 6, 6, fill);

            canvas.Save();
            using var expClipRRect = new SKRoundRect(hr, 6, 6);
            canvas.ClipRoundRect(expClipRRect);
            // Dot-matrix anode mesh (batched into 1 path)
            var expDots = t_expDotPath ??= new SKPath();
            expDots.Rewind();
            for (float dy = hr.Top + 3f; dy < hr.Bottom - 2f; dy += 3f)
                for (float dx = hr.Left + 3f; dx < hr.Right - 2f; dx += 3f)
                    expDots.AddRect(new SKRect(dx, dy, dx + 1.1f, dy + 1.1f));
            if (!expDots.IsEmpty)
            {
                fill.Color = new SKColor(11, 24, 34, 150);
                canvas.DrawPath(expDots, fill);
            }

            // 3 fine warm heater filament wires across the VFD tube
            stroke.StrokeWidth = 0.7f;
            stroke.Color = new SKColor(80, 42, 26, 70);
            for (int w = 1; w <= 3; w++)
            {
                float wy = hr.Top + hr.Height * (w / 4f);
                canvas.DrawLine(hr.Left + 4f, wy, hr.Right - 4f, wy, stroke);
            }

            // Glass top sheen
            fill.Color = new SKColor(255, 255, 255, 14);
            canvas.DrawRect(new SKRect(hr.Left, hr.Top, hr.Right, hr.Top + hr.Height * 0.28f), fill);
            canvas.Restore();

            stroke.StrokeWidth = 1.2f;
            stroke.Color = new SKColor(34, 58, 72, 255);
            canvas.DrawRoundRect(new SKRect(hr.Left + 0.6f, hr.Top + 0.6f, hr.Right - 0.6f, hr.Bottom - 0.6f), 6, 6, stroke);

            // Top Row: Chip Title + 3 Live Voice VFD Pills
            float row1Y = hr.Top + 18f;
            DrawVfdText(ch.ChipTitle, hr.Left + 10f, row1Y, fontTitle, vfdCyan);

            float vx = hr.Right - 10f;
            for (int vi = 2; vi >= 0; vi--)
            {
                bool on = (ch.ActiveVoiceMask & (1 << vi)) != 0;
                string note = vi < ch.VoiceNotes.Length && !string.IsNullOrWhiteSpace(ch.VoiceNotes[vi])
                    ? ch.VoiceNotes[vi]
                    : "---";
                string pill = $"V{vi + 1}:{note}";
                float pw = 52f;
                var pr = new SKRect(vx - pw, hr.Top + 6.5f, vx, hr.Top + 23f);
                fill.Color = on ? new SKColor(12, 38, 42, 230) : new SKColor(8, 16, 22, 210);
                canvas.DrawRoundRect(pr, 3f, 3f, fill);
                stroke.StrokeWidth = 0.8f;
                stroke.Color = on ? vfdCyan.WithAlpha(160) : vfdDim;
                canvas.DrawRoundRect(pr, 3f, 3f, stroke);
                DrawVfdText(pill, pr.Left + 5f, row1Y, fontVal, on ? vfdCyan : vfdDim, bloom: on);
                vx -= pw + 5f;
            }

            // Divider line inside VFD
            stroke.StrokeWidth = 0.8f;
            stroke.Color = new SKColor(18, 40, 50, 200);
            canvas.DrawLine(hr.Left + 8f, hr.Top + 31f, hr.Right - 8f, hr.Top + 31f, stroke);

            // Bottom Row: FLT badge + 14-seg CUT bar + 4-seg RES + VOL + Live BUS VU
            float row2LabelY = hr.Top + 44f;
            float row2ValY = hr.Top + 62f;
            float bx = hr.Left + 10f;

            // FLT status
            var fltCol = ch.FilterConflict ? vfdRed : (ch.FilterActive ? vfdAmber : vfdDim);
            DrawVfdText("FILTER", bx, row2LabelY, fontMicro, vfdLabel, bloom: false);
            DrawVfdText(ch.FilterConflict ? "CONFLICT" : ch.FilterMode, bx, row2ValY, fontVal, fltCol, bloom: ch.FilterActive || ch.FilterConflict);
            bx += Math.Max(82f, hr.Width * 0.24f);

            // Cutoff 14-segment VFD bargraph
            if (hr.Width >= 260)
            {
                DrawVfdText($"CUTOFF ${ch.Cutoff:X2}", bx, row2LabelY, fontMicro, vfdLabel, bloom: false);
                const int cutSegs = 14;
                float segW = Math.Clamp((hr.Width - bx + hr.Left) * 0.025f, 4.5f, 7.5f);
                float segGap = 2f;
                int litSegs = ch.FilterActive && ch.Cutoff > 0
                    ? Math.Clamp((int)Math.Ceiling((ch.Cutoff / 255f) * cutSegs), 1, cutSegs)
                    : 0;
                var cutCol = ch.FilterConflict ? vfdRed : vfdCyan;
                for (int si = 0; si < cutSegs; si++)
                {
                    bool lit = si < litSegs;
                    float sx = bx + si * (segW + segGap);
                    var sr = new SKRect(sx, row2ValY - 10f, sx + segW, row2ValY + 1f);
                    if (lit)
                    {
                        glowPaint.Color = cutCol.WithAlpha(120);
                        canvas.DrawRoundRect(sr, 1.5f, 1.5f, glowPaint);
                    }
                    fill.Color = lit ? cutCol : vfdDim;
                    canvas.DrawRoundRect(sr, 1.2f, 1.2f, fill);
                }
                bx += cutSegs * (segW + segGap) + 14f;
            }

            // Resonance 4-seg VFD + VOL
            if (hr.Width >= 340)
            {
                DrawVfdText($"RES {ch.Resonance:X1}", bx, row2LabelY, fontMicro, vfdLabel, bloom: false);
                float resNorm = ch.Resonance / 15f;
                for (int ri = 0; ri < 4; ri++)
                {
                    bool lit = ch.FilterActive && resNorm >= (ri + 0.5f) / 4f;
                    var rCol = ri == 3 ? vfdRed : vfdAmber;
                    var sr = new SKRect(bx + ri * 8.5f, row2ValY - 10f, bx + ri * 8.5f + 6f, row2ValY + 1f);
                    if (lit)
                    {
                        glowPaint.Color = rCol.WithAlpha(130);
                        canvas.DrawRoundRect(sr, 1.5f, 1.5f, glowPaint);
                    }
                    fill.Color = lit ? rCol : vfdDim;
                    canvas.DrawRoundRect(sr, 1.2f, 1.2f, fill);
                }
                bx += 48f;
            }

            // Right side: Live Chip Bus VFD level meter + VOL
            float rightX = hr.Right - 10f;
            DrawVfdText(ch.VolumeLabel, rightX - 38f, row2ValY, fontVal, vfdAmber, bloom: false);
            DrawVfdText("MASTER", rightX - 38f, row2LabelY, fontMicro, vfdLabel, bloom: false);

            float meterRight = rightX - 48f;
            if (meterRight > bx + 44f)
            {
                const int busSegs = 10;
                float mSegW = 5.0f, mGap = 2.0f;
                float mStart = meterRight - (busSegs * mSegW + (busSegs - 1) * mGap);
                DrawVfdText("BUS OUT", mStart, row2LabelY, fontMicro, vfdLabel, bloom: false);
                int litBus = (int)Math.Round(Math.Clamp(ch.ChipBusLevel * 1.65f, 0f, 1f) * busSegs);
                for (int bi = 0; bi < busSegs; bi++)
                {
                    bool lit = bi < litBus;
                    var bCol = bi >= 8 ? vfdRed : (bi >= 6 ? vfdAmber : vfdCyan);
                    float sx = mStart + bi * (mSegW + mGap);
                    var sr = new SKRect(sx, row2ValY - 10f, sx + mSegW, row2ValY + 1f);
                    if (lit)
                    {
                        glowPaint.Color = bCol.WithAlpha(120);
                        canvas.DrawRoundRect(sr, 1.5f, 1.5f, glowPaint);
                    }
                    fill.Color = lit ? bCol : vfdDim;
                    canvas.DrawRoundRect(sr, 1.2f, 1.2f, fill);
                }
            }
        }
    }

    private static bool DrawStdHeaderBgImage(SKCanvas canvas, float x, float y, int w, int h)
    {
        if (w <= 8 || h <= 8) return false;
        var key = (w, h);
        lock (SpecGridCacheLock)
        {
            if (!StdHeaderBgCache.TryGetValue(key, out var cached))
            {
                if (StdHeaderBgCache.Count >= 16)
                    StdHeaderBgCache.Clear();

                using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
                if (surface is null) return false;
                var c = surface.Canvas;
                c.Clear(SKColors.Transparent);

                var localRect = new SKRect(0, 0, w, h);
                using var bgFill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = new SKColor(6, 10, 15, 255) };
                c.DrawRoundRect(localRect, 5, 5, bgFill);

                c.Save();
                using var clipRRect = new SKRoundRect(localRect, 5, 5);
                c.ClipRoundRect(clipRRect);

                using var dotPath = new SKPath();
                for (float dy = 3f; dy < h - 2f; dy += 3f)
                    for (float dx = 3f; dx < w - 2f; dx += 3f)
                        dotPath.AddRect(new SKRect(dx, dy, dx + 1f, dy + 1f));
                if (!dotPath.IsEmpty)
                {
                    bgFill.Color = new SKColor(14, 24, 34, 120);
                    c.DrawPath(dotPath, bgFill);
                }

                // Subtle top glass reflection
                bgFill.Color = new SKColor(255, 255, 255, 12);
                c.DrawRect(new SKRect(0, 0, w, h * 0.38f), bgFill);
                c.Restore();

                using var bgStroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1f, Color = new SKColor(34, 52, 70, 255) };
                c.DrawRoundRect(new SKRect(0.5f, 0.5f, w - 0.5f, h - 0.5f), 5, 5, bgStroke);

                cached = surface.Snapshot();
                StdHeaderBgCache[key] = cached;
            }
            canvas.DrawImage(cached, x, y);
            return true;
        }
    }

    private static void DrawSpecGridImage(
        SKCanvas canvas, float x, float y,
        int cols, int rows, int w, int h,
        float colW, float colGap, float segH, float segGap)
    {
        if (w <= 4 || h <= 4) return;
        var key = (cols, rows, w, h);
        lock (SpecGridCacheLock)
        {
            if (!SpecGridCache.TryGetValue(key, out var cached))
            {
                if (SpecGridCache.Count >= 16)
                    SpecGridCache.Clear();

                using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
                if (surface is null) return;
                var c = surface.Canvas;
                c.Clear(SKColors.Transparent);

                using var offPaint = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Fill, Color = new SKColor(65, 92, 88, 50) };
                using var offPath = new SKPath();
                for (int ci = 0; ci < cols; ci++)
                {
                    float cx = ci * (colW + colGap);
                    for (int ri = 0; ri < rows; ri++)
                    {
                        float ry = h - (ri + 1) * segH - ri * segGap;
                        offPath.AddRect(new SKRect(cx, ry, cx + colW, ry + segH));
                    }
                }
                if (!offPath.IsEmpty)
                    c.DrawPath(offPath, offPaint);

                using var meshPaint = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Fill, Color = new SKColor(18, 36, 46, 36) };
                for (float gx = 0; gx < w; gx += 6f)
                    c.DrawRect(new SKRect(gx, 0, gx + 1f, h), meshPaint);

                cached = surface.Snapshot();
                SpecGridCache[key] = cached;
            }
            canvas.DrawImage(cached, x, y);
        }
    }
}
