using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace ChipForge.Gui.Controls;

/// <summary>Labeled 14-segment starburst VFD readout field (e.g. V1 note, CUT hex, RES).</summary>
public readonly record struct VfdSegmentField(
    string Label,
    string Text,
    Color OnColor,
    int CharCount = 0,
    string? FixedPrefix = null);

/// <summary>Fixed etched annunciator segment on a VFD anode plate.</summary>
public readonly record struct VfdAnnunciator(
    string Label,
    bool Active,
    Color OnColor,
    bool Boxed = true,
    double Width = 0);

/// <summary>Multi-segment VFD bargraph meter with peak-hold and printed scale ticks.</summary>
public readonly record struct VfdBargraph(
    string Label,
    string ScaleText,
    int Segments,
    int LitSegments,
    int PeakSegment,
    Color LowColor,
    Color MidColor,
    Color HighColor,
    int MidStart,
    int HighStart,
    double WidthWeight = 1.0);

/// <summary>
/// Hardware-accurate simulated Vacuum Fluorescent Display (VFD) control.
/// Exposes a driver-style interface (<see cref="Annunciators"/>, <see cref="DotMatrixText"/>,
/// <see cref="Bargraphs"/>) with no domain-specific audio logic. Renders smoked glass,
/// visible unlit phosphor masks, 5×7 dot-matrix characters, anode grid mesh, and heater filaments.
/// </summary>
public sealed partial class VfdDisplayControl : Control
{
    public static readonly Color VfdCyan = Color.Parse("#46FAE0");
    public static readonly Color VfdAmber = Color.Parse("#FFAA3B");
    public static readonly Color VfdRed = Color.Parse("#FF4D61");

    public static readonly StyledProperty<IReadOnlyList<VfdAnnunciator>?> AnnunciatorsProperty =
        AvaloniaProperty.Register<VfdDisplayControl, IReadOnlyList<VfdAnnunciator>?>(nameof(Annunciators));

    public static readonly StyledProperty<string> DotMatrixTextProperty =
        AvaloniaProperty.Register<VfdDisplayControl, string>(nameof(DotMatrixText), "");

    public static readonly StyledProperty<Color> DotMatrixColorProperty =
        AvaloniaProperty.Register<VfdDisplayControl, Color>(nameof(DotMatrixColor), VfdCyan);

    public static readonly StyledProperty<IReadOnlyList<VfdBargraph>?> BargraphsProperty =
        AvaloniaProperty.Register<VfdDisplayControl, IReadOnlyList<VfdBargraph>?>(nameof(Bargraphs));

    public static readonly StyledProperty<IReadOnlyList<VfdSegmentField>?> SegmentFieldsProperty =
        AvaloniaProperty.Register<VfdDisplayControl, IReadOnlyList<VfdSegmentField>?>(nameof(SegmentFields));

    public static readonly StyledProperty<bool> BrightAmbientProperty =
        AvaloniaProperty.Register<VfdDisplayControl, bool>(nameof(BrightAmbient));

    static VfdDisplayControl()
    {
        ClipToBoundsProperty.OverrideDefaultValue<VfdDisplayControl>(true);
        AffectsRender<VfdDisplayControl>(
            AnnunciatorsProperty,
            SegmentFieldsProperty,
            DotMatrixTextProperty,
            DotMatrixColorProperty,
            BargraphsProperty,
            BrightAmbientProperty);
    }

    public IReadOnlyList<VfdSegmentField>? SegmentFields
    {
        get => GetValue(SegmentFieldsProperty);
        set => SetValue(SegmentFieldsProperty, value);
    }

    public IReadOnlyList<VfdAnnunciator>? Annunciators
    {
        get => GetValue(AnnunciatorsProperty);
        set => SetValue(AnnunciatorsProperty, value);
    }

    public string DotMatrixText
    {
        get => GetValue(DotMatrixTextProperty);
        set => SetValue(DotMatrixTextProperty, value);
    }

    public Color DotMatrixColor
    {
        get => GetValue(DotMatrixColorProperty);
        set => SetValue(DotMatrixColorProperty, value);
    }

    public IReadOnlyList<VfdBargraph>? Bargraphs
    {
        get => GetValue(BargraphsProperty);
        set => SetValue(BargraphsProperty, value);
    }

    public bool BrightAmbient
    {
        get => GetValue(BrightAmbientProperty);
        set => SetValue(BrightAmbientProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(320, 102);

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w < 40 || h < 40) return;

        context.Custom(new VfdDrawOp(
            new Rect(0, 0, w, h),
            Annunciators ?? [],
            SegmentFields ?? [],
            DotMatrixText ?? "",
            DotMatrixColor,
            Bargraphs ?? [],
            BrightAmbient));
    }

    private static readonly Dictionary<char, ushort> Seg14Map = new()
    {
        [' '] = 0x0000,
        ['-'] = 0x00C0, // G1+G2
        ['_'] = 0x0008, // D
        ['+'] = 0x12C0, // G1+G2+J+M
        ['/'] = 0x0C00, // K+L
        ['#'] = 0x12FA, // B+C+E+F+G1+G2+J+M (compact hash)
        ['$'] = 0x12ED, // S + J+M
        ['0'] = 0x0C3F,
        ['1'] = 0x0406,
        ['2'] = 0x00DB,
        ['3'] = 0x008F,
        ['4'] = 0x00E6,
        ['5'] = 0x2069,
        ['6'] = 0x00FD,
        ['7'] = 0x0007,
        ['8'] = 0x00FF,
        ['9'] = 0x00EF,
        ['A'] = 0x00F7,
        ['B'] = 0x128F,
        ['C'] = 0x0039,
        ['D'] = 0x120F,
        ['E'] = 0x00F9,
        ['F'] = 0x0071,
        ['G'] = 0x00BD,
        ['H'] = 0x00F6,
        ['I'] = 0x1209,
        ['J'] = 0x001E,
        ['K'] = 0x2470,
        ['L'] = 0x0038,
        ['M'] = 0x0536,
        ['N'] = 0x2136,
        ['O'] = 0x003F,
        ['P'] = 0x00F3,
        ['Q'] = 0x203F,
        ['R'] = 0x20F3,
        ['S'] = 0x00ED,
        ['T'] = 0x1201,
        ['U'] = 0x003E,
        ['V'] = 0x0C30,
        ['W'] = 0x2836,
        ['X'] = 0x2D00,
        ['Y'] = 0x1500,
        ['Z'] = 0x0C09,
    };

    private static void DrawBatched14Seg(
        SKCanvas canvas,
        string text,
        int charCount,
        float startX,
        float topY,
        float charW,
        float charH,
        float gap,
        SKColor onCol,
        SKColor offCol)
    {
        var (_, stroke, _, glowStroke, offPath, onPath) = GetThreadResources();
        offPath.Rewind();
        onPath.Rewind();

        string up = (text ?? "").ToUpperInvariant();
        int n = Math.Max(charCount, up.Length);
        float slant = charW * 0.08f; // slight classic VFD italic lean

        static void AddSeg(SKPath p, float x0, float y0, float x1, float y1)
        {
            p.MoveTo(x0, y0);
            p.LineTo(x1, y1);
        }

        for (int i = 0; i < n; i++)
        {
            char ch = i < up.Length ? up[i] : ' ';
            float lx = startX + i * (charW + gap);
            float rx = lx + charW;
            float mx = (lx + rx) * 0.5f;
            float ty = topY;
            float my = topY + charH * 0.5f;
            float by = topY + charH;

            if (ch == ':' || ch == '.')
            {
                float dotR = Math.Clamp(charH * 0.085f, 0.9f, 1.5f);
                if (ch == ':')
                {
                    onPath.AddOval(new SKRect(mx - dotR, ty + charH * 0.28f - dotR, mx + dotR, ty + charH * 0.28f + dotR));
                    onPath.AddOval(new SKRect(mx - dotR, ty + charH * 0.72f - dotR, mx + dotR, ty + charH * 0.72f + dotR));
                }
                else
                {
                    onPath.AddOval(new SKRect(mx - dotR, by - dotR, mx + dotR, by + dotR));
                }
                continue;
            }

            if (!Seg14Map.TryGetValue(ch, out ushort mask))
                mask = 0;

            // Top/mid/bottom slanted X coords
            float tlx = lx + slant, trx = rx + slant, tmx = mx + slant;
            float mlx = lx + slant * 0.5f, mrx = rx + slant * 0.5f, mmx = mx + slant * 0.5f;
            float blx = lx, brx = rx, bmx = mx;

            for (int bit = 0; bit < 14; bit++)
            {
                SKPath dst = ((mask >> bit) & 1) != 0 ? onPath : offPath;
                switch (bit)
                {
                    case 0: AddSeg(dst, tlx + 1f, ty, trx - 1f, ty); break;             // A
                    case 1: AddSeg(dst, trx, ty + 1f, mrx, my - 1f); break;             // B
                    case 2: AddSeg(dst, mrx, my + 1f, brx, by - 1f); break;             // C
                    case 3: AddSeg(dst, blx + 1f, by, brx - 1f, by); break;             // D
                    case 4: AddSeg(dst, mlx, my + 1f, blx, by - 1f); break;             // E
                    case 5: AddSeg(dst, tlx, ty + 1f, mlx, my - 1f); break;             // F
                    case 6: AddSeg(dst, mlx + 1f, my, mmx - 0.8f, my); break;           // G1
                    case 7: AddSeg(dst, mmx + 0.8f, my, mrx - 1f, my); break;           // G2
                    case 8: AddSeg(dst, tlx + 1.2f, ty + 1.2f, mmx - 0.8f, my - 1f); break; // H
                    case 9: AddSeg(dst, tmx, ty + 1f, mmx, my - 1f); break;             // J
                    case 10: AddSeg(dst, trx - 1.2f, ty + 1.2f, mmx + 0.8f, my - 1f); break; // K
                    case 11: AddSeg(dst, mmx - 0.8f, my + 1f, blx + 1.2f, by - 1.2f); break; // L
                    case 12: AddSeg(dst, mmx, my + 1f, bmx, by - 1f); break;            // M
                    case 13: AddSeg(dst, mmx + 0.8f, my + 1f, brx - 1.2f, by - 1.2f); break; // N
                }
            }
        }

        float sw = Math.Clamp(charH * 0.11f, 1.1f, 1.8f);
        if (!offPath.IsEmpty)
        {
            stroke.StrokeWidth = sw * 0.85f;
            stroke.StrokeCap = SKStrokeCap.Round;
            stroke.Color = offCol;
            canvas.DrawPath(offPath, stroke);
        }
        if (!onPath.IsEmpty)
        {
            glowStroke.StrokeWidth = sw * 1.45f;
            glowStroke.StrokeCap = SKStrokeCap.Round;
            glowStroke.Color = onCol.WithAlpha(135);
            canvas.DrawPath(onPath, glowStroke);

            stroke.StrokeWidth = sw;
            stroke.StrokeCap = SKStrokeCap.Round;
            stroke.Color = onCol;
            canvas.DrawPath(onPath, stroke);
        }
    }

    private static readonly SKTypeface SharedTypeface = SKTypeface.FromFamilyName("Consolas", SKFontStyle.Bold);
    private static readonly SKMaskFilter SharedBloom = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 2.2f);
    private static readonly Dictionary<(int W, int H), SKImage> OverlayCache = [];
    private static readonly Dictionary<(int W, int H), SKImage> PianoRollMeshCache = [];
    private static readonly System.Threading.Lock OverlayCacheLock = new();

    [ThreadStatic] private static SKPaint? t_fill;
    [ThreadStatic] private static SKPaint? t_stroke;
    [ThreadStatic] private static SKPaint? t_glow;
    [ThreadStatic] private static SKPaint? t_glowStroke;
    [ThreadStatic] private static SKPath? t_offPath;
    [ThreadStatic] private static SKPath? t_onPath;
    [ThreadStatic] private static SKFont? t_annFont;
    [ThreadStatic] private static SKFont? t_scaleFont;

    private static (SKPaint Fill, SKPaint Stroke, SKPaint Glow, SKPaint GlowStroke, SKPath OffPath, SKPath OnPath) GetThreadResources()
    {
        t_fill ??= new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        t_stroke ??= new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke };
        t_glow ??= new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, MaskFilter = SharedBloom };
        t_glowStroke ??= new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 0.9f, MaskFilter = SharedBloom };
        t_offPath ??= new SKPath();
        t_onPath ??= new SKPath();
        return (t_fill, t_stroke, t_glow, t_glowStroke, t_offPath, t_onPath);
    }

    private static void DrawBatchedDotMatrix(
        SKCanvas canvas,
        string txt,
        float startX,
        float dotY,
        float pitch,
        float dotSize,
        float charGap,
        int drawCols,
        SKColor onCol,
        SKColor offCol)
    {
        var (fill, _, glow, _, offPath, onPath) = GetThreadResources();
        offPath.Rewind();
        onPath.Rewind();
        float charW = 5 * pitch + charGap;

        for (int ci = 0; ci < drawCols; ci++)
        {
            char ch = ci < txt.Length ? txt[ci] : ' ';
            if (!VfdDrawOp.Font5x7Map.TryGetValue(ch, out var cols))
                cols = VfdDrawOp.Font5x7Map[' '];
            float cx = startX + ci * charW;
            for (int c = 0; c < 5; c++)
            {
                byte bits = cols[c];
                float dx = cx + c * pitch;
                for (int r = 0; r < 7; r++)
                {
                    float dy = dotY + r * pitch;
                    if (((bits >> r) & 1) != 0)
                        onPath.AddRect(new SKRect(dx, dy, dx + dotSize, dy + dotSize));
                    else
                        offPath.AddRect(new SKRect(dx, dy, dx + dotSize, dy + dotSize));
                }
            }
        }

        if (!offPath.IsEmpty)
        {
            fill.Color = offCol;
            canvas.DrawPath(offPath, fill);
        }
        if (!onPath.IsEmpty)
        {
            glow.Color = onCol.WithAlpha(155);
            canvas.DrawPath(onPath, glow);
            fill.Color = onCol;
            canvas.DrawPath(onPath, fill);
        }
    }

    private static SKImage? GetTubeOverlayImage(int w, int h)
    {
        if (w <= 16 || h <= 16) return null;
        lock (OverlayCacheLock)
        {
            if (OverlayCache.TryGetValue((w, h), out var cached))
                return cached;
            if (OverlayCache.Count >= 12)
            {
                foreach (var img in OverlayCache.Values) img.Dispose();
                OverlayCache.Clear();
            }

            var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info);
            if (surface is null) return null;
            var c = surface.Canvas;
            c.Clear(SKColors.Transparent);

            using var p = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Fill, Color = new SKColor(18, 36, 46, 52) };
            for (float gx = 6; gx < w - 6; gx += 4f)
                c.DrawRect(gx, 6, 1f, h - 12, p);
            for (float gy = 6; gy < h - 6; gy += 4f)
                c.DrawRect(6, gy, w - 12, 1f, p);

            using var wire = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 0.75f, Color = new SKColor(170, 95, 55, 48) };
            for (int f = 1; f <= 3; f++)
            {
                float wy = h * (f / 4f);
                c.DrawLine(6, wy, w - 6, wy, wire);
            }

            using var glassGrad = SKShader.CreateLinearGradient(
                new SKPoint(0, 5),
                new SKPoint(0, 34),
                [new SKColor(255, 255, 255, 20), new SKColor(255, 255, 255, 0)],
                SKShaderTileMode.Clamp);
            p.Shader = glassGrad;
            c.DrawRect(new SKRect(5, 5, w - 5, 34), p);

            var snapshot = surface.Snapshot();
            OverlayCache[(w, h)] = snapshot;
            return snapshot;
        }
    }

    internal static SKImage? GetPianoRollMeshImage(int w, int h)
    {
        if (w <= 16 || h <= 16) return null;
        lock (OverlayCacheLock)
        {
            if (PianoRollMeshCache.TryGetValue((w, h), out var cached))
                return cached;
            if (PianoRollMeshCache.Count >= 12)
            {
                foreach (var img in PianoRollMeshCache.Values) img.Dispose();
                PianoRollMeshCache.Clear();
            }

            var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info);
            if (surface is null) return null;
            var c = surface.Canvas;
            c.Clear(SKColors.Transparent);

            using var dotPaint = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Fill, Color = new SKColor(65, 98, 92, 58) };
            using var dotPath = new SKPath();
            for (float y = 1f; y < h - 2f; y += 3f)
                for (float x = 1f; x < w - 3f; x += 4f)
                    dotPath.AddRect(new SKRect(x, y, x + 3f, y + 2f));
            if (!dotPath.IsEmpty)
                c.DrawPath(dotPath, dotPaint);

            using var wire = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 0.7f, Color = new SKColor(170, 95, 55, 44) };
            for (int f = 1; f <= 3; f++)
            {
                float wy = h * (f / 4f);
                c.DrawLine(0, wy, w, wy, wire);
            }

            var snapshot = surface.Snapshot();
            PianoRollMeshCache[(w, h)] = snapshot;
            return snapshot;
        }
    }

    /// <summary>
    /// Draws a compact 1-line simulated VFD header strip (smoked glass, 5×7 dot-matrix text on left,
    /// etched annunciators on right, anode mesh, and heater filament) for integrated scope/analyzer headers.
    /// </summary>
    internal static void DrawVfdStripHeader(
        SKCanvas canvas,
        SKRect rect,
        string dotText,
        Color dotColor,
        IReadOnlyList<VfdAnnunciator>? annunciators,
        SKPaint fill,
        SKPaint stroke,
        float rightReservedWidth = 0f,
        string? segPrefixLabel = null,
        string? segText = null,
        Color? segColor = null,
        string? seg2PrefixLabel = null,
        string? seg2Text = null,
        Color? seg2Color = null,
        float topCornerRadius = 6f)
    {
        if (rect.Width < 24f || rect.Height < 12f) return;

        var (_, _, glow, glowStroke, offPath, _) = GetThreadResources();
        t_annFont ??= new SKFont(SharedTypeface, 8.2f);
        var annFont = t_annFont;
        annFont.Size = Math.Clamp(rect.Height * 0.36f, 7.2f, 9.0f);

        canvas.Save();
        if (topCornerRadius > 0.5f)
        {
            using var clipRr = new SKRoundRect();
            clipRr.SetRectRadii(rect, [
                new SKPoint(topCornerRadius, topCornerRadius),
                new SKPoint(topCornerRadius, topCornerRadius),
                SKPoint.Empty,
                SKPoint.Empty
            ]);
            canvas.ClipRoundRect(clipRr, SKClipOperation.Intersect, true);
        }

        fill.Color = new SKColor(4, 9, 12, 255);
        canvas.DrawRect(rect, fill);
        stroke.StrokeWidth = 0.8f;
        stroke.Color = new SKColor(22, 36, 46, 255);
        canvas.DrawLine(rect.Left, rect.Bottom, rect.Right, rect.Bottom, stroke);

        var offPhosphor = new SKColor(72, 108, 102, 84);
        float padX = 6f;
        float availW = Math.Max(16f, rect.Width - padX * 2f - rightReservedWidth);

        // Right-aligned fixed etched annunciators
        float annUsedW = 0f;
        if (annunciators is { Count: > 0 } && availW > 80f)
        {
            float ax = rect.Right - padX - rightReservedWidth;
            float ah = Math.Min(rect.Height - 5f, 13f);
            float ay = rect.MidY - ah * 0.5f;
            for (int i = annunciators.Count - 1; i >= 0; i--)
            {
                var a = annunciators[i];
                float aw = a.Width > 0 ? (float)a.Width : (annFont.MeasureText(a.Label) + (a.Boxed ? 7f : 3f));
                if (annUsedW + aw + 3f > availW * 0.52f) break;
                var ar = new SKRect(ax - aw, ay, ax, ay + ah);
                var col = a.Active
                    ? new SKColor(a.OnColor.R, a.OnColor.G, a.OnColor.B, a.OnColor.A)
                    : offPhosphor;
                if (a.Boxed)
                {
                    if (a.Active)
                    {
                        glowStroke.Color = col.WithAlpha(125);
                        canvas.DrawRect(ar, glowStroke);
                    }
                    stroke.StrokeWidth = 0.8f;
                    stroke.Color = col;
                    canvas.DrawRect(ar, stroke);
                }
                float tw = annFont.MeasureText(a.Label);
                float tx = ar.MidX - tw * 0.5f;
                float ty = ar.MidY + annFont.Size * 0.36f;
                if (a.Active)
                {
                    glow.Color = col.WithAlpha(135);
                    canvas.DrawText(a.Label, tx, ty, SKTextAlign.Left, annFont, glow);
                }
                fill.Color = col;
                canvas.DrawText(a.Label, tx, ty, SKTextAlign.Left, annFont, fill);
                ax -= aw + 3f;
                annUsedW += aw + 3f;
            }
        }

        // Optional left-side boxed badge (e.g. "V1") + 14-segment NOTE + optional 14-segment INS ID
        float leftCursor = rect.Left + padX;
        if (!string.IsNullOrEmpty(segPrefixLabel) && availW > 70f)
        {
            float bw = annFont.MeasureText(segPrefixLabel) + 8f;
            float bh = Math.Min(rect.Height - 5f, 13f);
            var br = new SKRect(leftCursor, rect.MidY - bh * 0.5f, leftCursor + bw, rect.MidY + bh * 0.5f);
            bool badgeOn = !string.IsNullOrEmpty(segText) && segText != "---";
            var bCol = badgeOn ? new SKColor(VfdCyan.R, VfdCyan.G, VfdCyan.B, 255) : offPhosphor;
            stroke.StrokeWidth = 0.8f;
            stroke.Color = bCol;
            canvas.DrawRect(br, stroke);
            float tw = annFont.MeasureText(segPrefixLabel);
            fill.Color = bCol;
            canvas.DrawText(segPrefixLabel, br.MidX - tw * 0.5f, br.MidY + annFont.Size * 0.36f, SKTextAlign.Left, annFont, fill);
            leftCursor += bw + 6f;
        }
        if (!string.IsNullOrEmpty(segText) && availW > 120f)
        {
            float segH = Math.Clamp(rect.Height - 7f, 9f, 13f);
            float segW = segH * 0.58f;
            float segGap = 3.2f;
            var sc = segColor ?? VfdCyan;
            var scSk = new SKColor(sc.R, sc.G, sc.B, sc.A);
            DrawBatched14Seg(canvas, segText, 3, leftCursor, rect.MidY - segH * 0.5f, segW, segH, segGap, scSk, offPhosphor);
            leftCursor += 3 * (segW + segGap) + 7f;
        }
        if (!string.IsNullOrEmpty(seg2Text) && availW > 180f)
        {
            if (!string.IsNullOrEmpty(seg2PrefixLabel))
            {
                fill.Color = new SKColor(92, 142, 154, 210);
                canvas.DrawText(seg2PrefixLabel, leftCursor, rect.MidY + annFont.Size * 0.35f, SKTextAlign.Left, annFont, fill);
                leftCursor += annFont.MeasureText(seg2PrefixLabel) + 3.5f;
            }
            float segH = Math.Clamp(rect.Height - 7f, 9f, 13f);
            float segW = segH * 0.58f;
            float segGap = 3.0f;
            var sc2 = seg2Color ?? VfdAmber;
            var sc2Sk = new SKColor(sc2.R, sc2.G, sc2.B, sc2.A);
            DrawBatched14Seg(canvas, seg2Text, 2, leftCursor, rect.MidY - segH * 0.5f, segW, segH, segGap, sc2Sk, offPhosphor);
            leftCursor += 2 * (segW + segGap) + 7f;
        }

        // Full-width 5x7 dot-matrix zone (pads remaining cells with unlit dots for true VFD shimmer!)
        string txt = dotText ?? "";
        float textAvailW = Math.Max(12f, rect.Right - padX - rightReservedWidth - (annUsedW > 0 ? annUsedW + 6f : 0f) - leftCursor);
        if (textAvailW > 10f)
        {
            float pitch = Math.Clamp((rect.Height - 6f) / 7f, 1.3f, 1.95f);
            float dotSize = Math.Max(1.0f, pitch * 0.76f);
            float charGap = Math.Max(1.3f, pitch * 0.95f);
            float charW = 5 * pitch + charGap;
            int maxChars = Math.Max(1, (int)(textAvailW / charW));
            float dotY = rect.MidY - (7 * pitch) * 0.5f;
            var onCol = new SKColor(dotColor.R, dotColor.G, dotColor.B, dotColor.A);
            DrawBatchedDotMatrix(canvas, txt, leftCursor, dotY, pitch, dotSize, charGap, maxChars, onCol, offPhosphor);
        }

        // Batched subtle anode mesh + single warm heater wire
        offPath.Rewind();
        for (float gx = rect.Left + 2f; gx < rect.Right - 2f; gx += 6f)
            offPath.AddRect(new SKRect(gx, rect.Top + 1f, gx + 1f, rect.Bottom - 1f));
        if (!offPath.IsEmpty)
        {
            fill.Color = new SKColor(18, 36, 46, 40);
            canvas.DrawPath(offPath, fill);
        }
        stroke.StrokeWidth = 0.7f;
        stroke.Color = new SKColor(170, 95, 55, 42);
        canvas.DrawLine(rect.Left + 2f, rect.MidY, rect.Right - 2f, rect.MidY, stroke);
        canvas.Restore();
    }

    private sealed class VfdDrawOp(
        Rect bounds,
        IReadOnlyList<VfdAnnunciator> annunciators,
        IReadOnlyList<VfdSegmentField> segmentFields,
        string dotText,
        Color dotColor,
        IReadOnlyList<VfdBargraph> bargraphs,
        bool brightAmbient) : ICustomDrawOperation
    {
        private static readonly SKMaskFilter Bloom = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 2.8f);

        private static readonly Dictionary<char, byte[]> Font5x7 = new()
        {
            [' '] = [0x00, 0x00, 0x00, 0x00, 0x00],
            ['-'] = [0x08, 0x08, 0x08, 0x08, 0x08],
            [':'] = [0x00, 0x14, 0x00, 0x00, 0x00],
            ['.'] = [0x00, 0x40, 0x00, 0x00, 0x00],
            ['$'] = [0x24, 0x2A, 0x7F, 0x2A, 0x12],
            ['#'] = [0x14, 0x7F, 0x14, 0x7F, 0x14],
            ['/'] = [0x20, 0x10, 0x08, 0x04, 0x02],
            ['+'] = [0x08, 0x08, 0x3E, 0x08, 0x08],
            ['0'] = [0x3E, 0x51, 0x49, 0x45, 0x3E],
            ['1'] = [0x00, 0x42, 0x7F, 0x40, 0x00],
            ['2'] = [0x42, 0x61, 0x51, 0x49, 0x46],
            ['3'] = [0x21, 0x41, 0x45, 0x4B, 0x31],
            ['4'] = [0x18, 0x14, 0x12, 0x7F, 0x10],
            ['5'] = [0x27, 0x45, 0x45, 0x45, 0x39],
            ['6'] = [0x3C, 0x4A, 0x49, 0x49, 0x30],
            ['7'] = [0x01, 0x71, 0x09, 0x05, 0x03],
            ['8'] = [0x36, 0x49, 0x49, 0x49, 0x36],
            ['9'] = [0x06, 0x49, 0x49, 0x29, 0x1E],
            ['A'] = [0x7E, 0x11, 0x11, 0x11, 0x7E],
            ['B'] = [0x7F, 0x49, 0x49, 0x49, 0x36],
            ['C'] = [0x3E, 0x41, 0x41, 0x41, 0x22],
            ['D'] = [0x7F, 0x41, 0x41, 0x22, 0x1C],
            ['E'] = [0x7F, 0x49, 0x49, 0x49, 0x41],
            ['F'] = [0x7F, 0x09, 0x09, 0x09, 0x01],
            ['G'] = [0x3E, 0x41, 0x49, 0x49, 0x7A],
            ['H'] = [0x7F, 0x08, 0x08, 0x08, 0x7F],
            ['I'] = [0x00, 0x41, 0x7F, 0x41, 0x00],
            ['J'] = [0x20, 0x40, 0x41, 0x3F, 0x01],
            ['K'] = [0x7F, 0x08, 0x14, 0x22, 0x41],
            ['L'] = [0x7F, 0x40, 0x40, 0x40, 0x40],
            ['M'] = [0x7F, 0x02, 0x0C, 0x02, 0x7F],
            ['N'] = [0x7F, 0x04, 0x08, 0x10, 0x7F],
            ['O'] = [0x3E, 0x41, 0x41, 0x41, 0x3E],
            ['P'] = [0x7F, 0x09, 0x09, 0x09, 0x06],
            ['Q'] = [0x3E, 0x41, 0x51, 0x21, 0x5E],
            ['R'] = [0x7F, 0x09, 0x19, 0x29, 0x46],
            ['S'] = [0x46, 0x49, 0x49, 0x49, 0x31],
            ['T'] = [0x01, 0x01, 0x7F, 0x01, 0x01],
            ['U'] = [0x3F, 0x40, 0x40, 0x40, 0x3F],
            ['V'] = [0x1F, 0x20, 0x40, 0x20, 0x1F],
            ['W'] = [0x3F, 0x40, 0x38, 0x40, 0x3F],
            ['X'] = [0x63, 0x14, 0x08, 0x14, 0x63],
            ['Y'] = [0x07, 0x08, 0x70, 0x08, 0x07],
            ['('] = [0x00, 0x1C, 0x22, 0x41, 0x00],
            [')'] = [0x00, 0x41, 0x22, 0x1C, 0x00],
            ['['] = [0x00, 0x7F, 0x41, 0x41, 0x00],
            [']'] = [0x00, 0x41, 0x41, 0x7F, 0x00],
            ['_'] = [0x40, 0x40, 0x40, 0x40, 0x40],
            ['&'] = [0x36, 0x49, 0x55, 0x22, 0x50],
            ['='] = [0x14, 0x14, 0x14, 0x14, 0x14],
            ['!'] = [0x00, 0x00, 0x5F, 0x00, 0x00],
            ['?'] = [0x02, 0x01, 0x51, 0x09, 0x06],
            [','] = [0x00, 0x50, 0x30, 0x00, 0x00],
            [';'] = [0x00, 0x56, 0x36, 0x00, 0x00],
            ['\''] = [0x00, 0x05, 0x03, 0x00, 0x00],
            ['"'] = [0x00, 0x07, 0x00, 0x07, 0x00],
            ['~'] = [0x08, 0x04, 0x08, 0x10, 0x08],
            ['%'] = [0x23, 0x13, 0x08, 0x64, 0x62],
            ['°'] = [0x00, 0x06, 0x09, 0x06, 0x00],
            ['·'] = [0x00, 0x00, 0x08, 0x00, 0x00],
            ['a'] = [0x20, 0x54, 0x54, 0x54, 0x78],
            ['b'] = [0x7F, 0x48, 0x44, 0x44, 0x38],
            ['c'] = [0x38, 0x44, 0x44, 0x44, 0x20],
            ['d'] = [0x38, 0x44, 0x44, 0x48, 0x7F],
            ['e'] = [0x38, 0x54, 0x54, 0x54, 0x18],
            ['f'] = [0x08, 0x7E, 0x09, 0x01, 0x02],
            ['g'] = [0x1C, 0x52, 0x52, 0x52, 0x3E],
            ['h'] = [0x7F, 0x08, 0x04, 0x04, 0x78],
            ['i'] = [0x00, 0x44, 0x7D, 0x40, 0x00],
            ['j'] = [0x20, 0x40, 0x44, 0x3D, 0x00],
            ['k'] = [0x7F, 0x10, 0x28, 0x44, 0x00],
            ['l'] = [0x00, 0x41, 0x7F, 0x40, 0x00],
            ['m'] = [0x7C, 0x04, 0x18, 0x04, 0x78],
            ['n'] = [0x7C, 0x08, 0x04, 0x04, 0x78],
            ['o'] = [0x38, 0x44, 0x44, 0x44, 0x38],
            ['p'] = [0x7C, 0x14, 0x14, 0x14, 0x08],
            ['q'] = [0x08, 0x14, 0x14, 0x18, 0x7C],
            ['r'] = [0x7C, 0x08, 0x04, 0x04, 0x08],
            ['s'] = [0x48, 0x54, 0x54, 0x54, 0x20],
            ['t'] = [0x04, 0x3F, 0x44, 0x40, 0x20],
            ['u'] = [0x3C, 0x40, 0x40, 0x20, 0x7C],
            ['v'] = [0x1C, 0x20, 0x40, 0x20, 0x1C],
            ['w'] = [0x3C, 0x40, 0x30, 0x40, 0x3C],
            ['x'] = [0x44, 0x28, 0x10, 0x28, 0x44],
            ['y'] = [0x0C, 0x50, 0x50, 0x50, 0x3C],
            ['z'] = [0x44, 0x64, 0x54, 0x4C, 0x44],
            ['Ä'] = [0x7C, 0x13, 0x12, 0x13, 0x7C],
            ['Ö'] = [0x3C, 0x43, 0x42, 0x43, 0x3C],
            ['Ü'] = [0x3E, 0x41, 0x40, 0x41, 0x3E],
            ['ä'] = [0x20, 0x55, 0x54, 0x55, 0x78],
            ['ö'] = [0x38, 0x45, 0x44, 0x45, 0x38],
            ['ü'] = [0x3C, 0x41, 0x40, 0x21, 0x7C],
            ['ß'] = [0x7E, 0x01, 0x49, 0x55, 0x22],
            ['ẞ'] = [0x7E, 0x09, 0x49, 0x55, 0x22],
            ['é'] = [0x38, 0x54, 0x56, 0x55, 0x18],
            ['è'] = [0x38, 0x55, 0x56, 0x54, 0x18],
            ['ê'] = [0x38, 0x56, 0x55, 0x56, 0x18],
            ['á'] = [0x20, 0x54, 0x56, 0x55, 0x78],
            ['à'] = [0x20, 0x55, 0x56, 0x54, 0x78],
            ['â'] = [0x20, 0x56, 0x55, 0x56, 0x78],
            ['ó'] = [0x38, 0x44, 0x46, 0x45, 0x38],
            ['ò'] = [0x38, 0x45, 0x46, 0x44, 0x38],
            ['ú'] = [0x3C, 0x40, 0x42, 0x21, 0x7C],
            ['ù'] = [0x3C, 0x41, 0x42, 0x20, 0x7C],
            ['Z'] = [0x61, 0x51, 0x49, 0x45, 0x43],
        };

        internal static readonly Dictionary<char, byte[]> Font5x7Map = Font5x7;

        public Rect Bounds => bounds;
        public bool HitTest(Point p) => bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        private static SKColor Sk(Color c, double alpha = 1.0) =>
            new(c.R, c.G, c.B, (byte)Math.Clamp(c.A * alpha, 0, 255));

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null) return;
            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;

            float w = (float)bounds.Width, h = (float)bounds.Height;
            var outer = new SKRect(0, 0, w, h);

            var (fill, stroke, glow, glowStroke, _, _) = GetThreadResources();
            t_annFont ??= new SKFont(SharedTypeface, 8.8f);
            t_scaleFont ??= new SKFont(SharedTypeface, 7.6f);
            var annFont = t_annFont;
            annFont.Size = 8.8f;
            var scaleFont = t_scaleFont;

            // 1. Smoked VFD glass & outer metallic housing
            fill.Color = new SKColor(4, 9, 12, 255);
            canvas.DrawRoundRect(outer, 5, 5, fill);
            stroke.StrokeWidth = 1.5f;
            stroke.Color = new SKColor(37, 50, 61, 255);
            canvas.DrawRoundRect(new SKRect(0.75f, 0.75f, w - 0.75f, h - 0.75f), 5, 5, stroke);

            // Inner vacuum glass seal
            stroke.StrokeWidth = 1f;
            stroke.Color = new SKColor(20, 32, 41, 255);
            canvas.DrawRect(new SKRect(5, 5, w - 5, h - 5), stroke);

            SKColor offPhosphor = brightAmbient
                ? new SKColor(98, 134, 126, 105)
                : new SKColor(72, 108, 102, 84);
            var scaleColor = new SKColor(92, 142, 154, 220);

            float padX = 10f;
            float innerW = Math.Max(40f, w - padX * 2f);

            // 2. Top fixed-etched Annunciators strip
            float ay = 9f, ah = 14f;
            if (annunciators.Count > 0)
            {
                // Measure total nominal width to compress spacing cleanly on narrower windows
                float totalNominal = 0f;
                foreach (var a in annunciators)
                {
                    float aw = a.Width > 0 ? (float)a.Width : (annFont.MeasureText(a.Label) + (a.Boxed ? 10f : 4f));
                    totalNominal += aw + 3.5f;
                }
                float scaleX = totalNominal > innerW ? innerW / totalNominal : 1.0f;
                float ax = padX;
                foreach (var a in annunciators)
                {
                    float aw = (a.Width > 0 ? (float)a.Width : (annFont.MeasureText(a.Label) + (a.Boxed ? 10f : 4f))) * scaleX;
                    var ar = new SKRect(ax, ay, ax + aw, ay + ah);
                    SKColor col = a.Active ? Sk(a.OnColor) : offPhosphor;

                    if (a.Boxed)
                    {
                        if (a.Active)
                        {
                            glowStroke.Color = Sk(a.OnColor, 0.55);
                            canvas.DrawRect(ar, glowStroke);
                        }
                        stroke.StrokeWidth = 0.9f;
                        stroke.Color = col;
                        canvas.DrawRect(ar, stroke);
                    }

                    float tw = annFont.MeasureText(a.Label);
                    float tx = ar.MidX - tw * 0.5f;
                    float ty = ar.MidY + 3.2f;
                    if (a.Active)
                    {
                        glow.Color = Sk(a.OnColor, 0.60);
                        canvas.DrawText(a.Label, tx, ty, SKTextAlign.Left, annFont, glow);
                    }
                    fill.Color = col;
                    canvas.DrawText(a.Label, tx, ty, SKTextAlign.Left, annFont, fill);
                    ax += aw + 3.5f * scaleX;
                }
            }

            // 3. Labeled 14-Segment Starburst Zones (e.g. V1/V2/V3 notes, CUT, RES) + optional 5x7 Matrix
            float row2Y = 27f;
            float fx = padX;
            if (segmentFields.Count > 0)
            {
                float cellH = 14.5f;
                float cellW = 8.4f;
                float cellGap = 3.5f;
                float fieldGap = 10f;
                float totalNom = 0f;
                foreach (var sf in segmentFields)
                {
                    int cc = Math.Max(sf.CharCount, sf.Text.Length);
                    float prefW = !string.IsNullOrEmpty(sf.FixedPrefix) ? 8f : 0f;
                    totalNom += cc * (cellW + cellGap) + prefW + 14f + fieldGap;
                }
                float fScale = totalNom > innerW ? innerW / totalNom : 1f;
                foreach (var sf in segmentFields)
                {
                    int cc = Math.Max(sf.CharCount, sf.Text.Length);
                    float prefW = !string.IsNullOrEmpty(sf.FixedPrefix) ? 8f * fScale : 0f;
                    float fw = Math.Max(22f, cc * (cellW * fScale + cellGap * fScale)) + prefW;
                    fill.Color = scaleColor;
                    canvas.DrawText(sf.Label, fx, row2Y + 7f, SKTextAlign.Left, scaleFont, fill);
                    if (!string.IsNullOrEmpty(sf.FixedPrefix))
                    {
                        fill.Color = Sk(sf.OnColor, 0.85);
                        canvas.DrawText(sf.FixedPrefix, fx, row2Y + 21f, SKTextAlign.Left, annFont, fill);
                    }
                    DrawBatched14Seg(canvas, sf.Text, cc, fx + prefW, row2Y + 10.5f, cellW * fScale, cellH, cellGap * fScale, Sk(sf.OnColor), offPhosphor);
                    fx += fw + fieldGap * fScale;
                }
            }
            string txt = dotText ?? "";
            float matrixW = padX + innerW - fx;
            if (matrixW > 36f && (segmentFields.Count == 0 || txt.Length > 0))
            {
                float dotY = 31f;
                float pitch = 2.2f;
                float dotSize = 1.7f;
                float charGap = 2.4f;
                float charW = 5 * pitch + charGap;
                int maxCols = Math.Max(1, (int)(matrixW / charW));
                DrawBatchedDotMatrix(canvas, txt, fx, dotY, pitch, dotSize, charGap, maxCols, Sk(dotColor), offPhosphor);
            }

            // 4. Bottom Bargraphs Row (with unlit etched segments + printed scale ticks)
            if (bargraphs.Count > 0)
            {
                float barLabelY = 60f;
                float barY = 64f;
                float barH = 10.5f;
                float scaleY = 84f;
                float gap = 12f;
                double totalW = 0;
                foreach (var b in bargraphs) totalW += Math.Max(0.3, b.WidthWeight);
                float avail = innerW - gap * (bargraphs.Count - 1);
                float bx = padX;

                foreach (var b in bargraphs)
                {
                    float bw = Math.Max(36f, avail * (float)(Math.Max(0.3, b.WidthWeight) / totalW));
                    fill.Color = scaleColor;
                    canvas.DrawText(b.Label, bx, barLabelY, SKTextAlign.Left, scaleFont, fill);

                    int segs = Math.Max(1, b.Segments);
                    float segGap = segs >= 16 ? 2.0f : 2.5f;
                    float segW = Math.Max(2.5f, (bw - segGap * (segs - 1)) / segs);
                    for (int si = 0; si < segs; si++)
                    {
                        bool isPeak = b.PeakSegment >= 0 && si == b.PeakSegment;
                        bool lit = si < b.LitSegments || isPeak;
                        float sx = bx + si * (segW + segGap);
                        var sr = new SKRect(sx, barY, sx + segW, barY + barH);
                        Color segC = si >= b.HighStart ? b.HighColor : (si >= b.MidStart ? b.MidColor : b.LowColor);
                        if (lit)
                        {
                            glow.Color = Sk(segC, isPeak ? 0.78 : 0.55);
                            canvas.DrawRect(sr, glow);
                            fill.Color = Sk(segC);
                            canvas.DrawRect(sr, fill);
                        }
                        else
                        {
                            fill.Color = offPhosphor;
                            canvas.DrawRect(sr, fill);
                        }
                    }

                    if (!string.IsNullOrEmpty(b.ScaleText))
                    {
                        fill.Color = scaleColor;
                        canvas.DrawText(b.ScaleText, bx, scaleY, SKTextAlign.Left, scaleFont, fill);
                    }
                    bx += bw + gap;
                }
            }

            // 5. Cached Hardware Anode Grid Mesh + Heater Filaments + Glass Reflection
            if (GetTubeOverlayImage((int)MathF.Ceiling(w), (int)MathF.Ceiling(h)) is { } overlayImg)
                canvas.DrawImage(overlayImg, 0, 0);
        }
    }

    internal static void Draw14SegDirect(
        SKCanvas canvas,
        string text,
        float startX,
        float topY,
        float charW,
        float charH,
        float gap,
        SKColor onCol,
        SKColor offCol) =>
        DrawBatched14Seg(canvas, text, text.Length, startX, topY, charW, charH, gap, onCol, offCol);
}

/// <summary>Compact 14-segment VFD timecode readout (e.g. 00:08.05 / 02:37.48) for the TransportBar.</summary>
public sealed class VfdTimecodeControl : Control
{
    public static readonly StyledProperty<string> TimeTextProperty =
        AvaloniaProperty.Register<VfdTimecodeControl, string>(nameof(TimeText), "00:00.00");

    public static readonly StyledProperty<string> DurationTextProperty =
        AvaloniaProperty.Register<VfdTimecodeControl, string>(nameof(DurationText), "00:00.00");

    static VfdTimecodeControl()
    {
        ClipToBoundsProperty.OverrideDefaultValue<VfdTimecodeControl>(true);
        AffectsRender<VfdTimecodeControl>(TimeTextProperty, DurationTextProperty);
    }

    public string TimeText
    {
        get => GetValue(TimeTextProperty);
        set => SetValue(TimeTextProperty, value);
    }

    public string DurationText
    {
        get => GetValue(DurationTextProperty);
        set => SetValue(DurationTextProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(184, 22);

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width < 40 || Bounds.Height < 12) return;
        context.Custom(new TimecodeOp(new Rect(0, 0, Bounds.Width, Bounds.Height), TimeText ?? "00:00.00", DurationText ?? "00:00.00"));
    }

    private sealed class TimecodeOp(Rect bounds, string time, string dur) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null) return;
            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;

            float w = (float)bounds.Width, h = (float)bounds.Height;
            using var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = new SKColor(4, 9, 12, 255) };
            canvas.DrawRoundRect(new SKRect(0, 0, w, h), 3, 3, fill);

            var offCol = new SKColor(65, 98, 92, 72);
            var cyan = new SKColor(70, 250, 224, 255);
            var amber = new SKColor(255, 170, 59, 210);

            float chH = Math.Clamp(h - 8f, 9f, 13f);
            float chW = chH * 0.56f;
            float gap = 2.6f;
            float x0 = 6f;
            float y0 = (h - chH) * 0.5f;

            VfdDisplayControl.Draw14SegDirect(canvas, time, x0, y0, chW, chH, gap, cyan, offCol);
            float slashX = x0 + time.Length * (chW + gap) + 2f;
            VfdDisplayControl.Draw14SegDirect(canvas, "/", slashX, y0, chW * 0.8f, chH, 1f, amber, offCol);
            float durX = slashX + chW + 3f;
            VfdDisplayControl.Draw14SegDirect(canvas, dur, durX, y0, chW * 0.90f, chH, gap * 0.85f, amber, offCol);

            using var wire = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 0.65f, Color = new SKColor(170, 95, 55, 42) };
            canvas.DrawLine(2f, h * 0.5f, w - 2f, h * 0.5f, wire);
        }
    }
}
