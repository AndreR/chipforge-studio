using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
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
        ['×'] = 0x2D00,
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
        SKColor offCol,
        bool useBlur = true,
        int startIndex = 0)
    {
        var (_, stroke, _, glowStroke, offPath, onPath) = GetThreadResources();
        offPath.Rewind();
        onPath.Rewind();

        string src = text ?? "";
        int availLen = Math.Max(0, src.Length - startIndex);
        int n = Math.Max(charCount, availLen);
        float slant = charW * 0.08f; // slight classic VFD italic lean

        static void AddSeg(SKPath p, float x0, float y0, float x1, float y1)
        {
            p.MoveTo(x0, y0);
            p.LineTo(x1, y1);
        }

        for (int i = 0; i < n; i++)
        {
            char ch = i < availLen ? char.ToUpperInvariant(src[startIndex + i]) : ' ';
            float lx = startX + i * (charW + gap);
            float rx = lx + charW;
            float mx = (lx + rx) * 0.5f;
            float ty = topY;
            float my = topY + charH * 0.5f;
            float by = topY + charH;

            if (ch == ':' || ch == '.' || ch == '%')
            {
                float dotR = Math.Clamp(charH * 0.085f, 0.9f, 1.5f);
                if (ch == ':')
                {
                    onPath.AddOval(new SKRect(mx - dotR, ty + charH * 0.28f - dotR, mx + dotR, ty + charH * 0.28f + dotR));
                    onPath.AddOval(new SKRect(mx - dotR, ty + charH * 0.72f - dotR, mx + dotR, ty + charH * 0.72f + dotR));
                }
                else if (ch == '.')
                {
                    onPath.AddOval(new SKRect(mx - dotR, by - dotR, mx + dotR, by + dotR));
                }
                else
                {
                    // '%' = diagonal slash (K+L) + upper-left & lower-right dots
                    float tlxPct = lx + slant, trxPct = rx + slant, mmxPct = mx + slant * 0.5f;
                    AddSeg(onPath, trxPct - 1.2f, ty + 1.2f, mmxPct + 0.8f, my - 1f);
                    AddSeg(onPath, mmxPct - 0.8f, my + 1f, lx + 1.2f, by - 1.2f);
                    onPath.AddOval(new SKRect(tlxPct + dotR, ty + dotR * 1.4f - dotR, tlxPct + dotR * 3f, ty + dotR * 1.4f + dotR));
                    onPath.AddOval(new SKRect(rx - dotR * 3f, by - dotR * 1.4f - dotR, rx - dotR, by - dotR * 1.4f + dotR));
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
            if (useBlur)
            {
                glowStroke.StrokeWidth = sw * 1.45f;
                glowStroke.StrokeCap = SKStrokeCap.Round;
                glowStroke.Color = onCol.WithAlpha(135);
                canvas.DrawPath(onPath, glowStroke);
            }
            else
            {
                stroke.StrokeWidth = sw * 2.4f;
                stroke.StrokeCap = SKStrokeCap.Round;
                stroke.Color = onCol.WithAlpha(65);
                canvas.DrawPath(onPath, stroke);
            }

            stroke.StrokeWidth = sw;
            stroke.StrokeCap = SKStrokeCap.Round;
            stroke.Color = onCol;
            canvas.DrawPath(onPath, stroke);
        }
    }

    private static readonly SKTypeface SharedTypeface = SKTypeface.FromFamilyName("Consolas", SKFontStyle.Bold);
    private static readonly SKMaskFilter SharedBloom = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 2.8f);
    private static readonly Dictionary<(int W, int H), SKImage> OverlayCache = [];
    private static readonly Dictionary<(int W, int H), SKImage> PianoRollMeshCache = [];
    private static readonly Dictionary<(int W, int H), SKImage> HeaderMeshCache = [];
    private static readonly Dictionary<(int Cols, int PitchQ, int DotQ, int GapQ, uint Col), SKImage> DotOffImageCache = [];
    private static readonly Dictionary<(string Label, int SizeQ, string Family), float> AnnWidthCache = [];
    private static readonly Dictionary<string, string> AnnArrowRestCache = [];
    private static readonly Dictionary<string, string[]> ScaleTickCache = [];
    private static readonly System.Threading.Lock OverlayCacheLock = new();

    [ThreadStatic] private static SKPaint? t_fill;
    [ThreadStatic] private static SKPaint? t_stroke;
    [ThreadStatic] private static SKPaint? t_glow;
    [ThreadStatic] private static SKPaint? t_glowStroke;
    [ThreadStatic] private static SKPath? t_offPath;
    [ThreadStatic] private static SKRoundRect? t_hdrClipRRect;
    [ThreadStatic] private static SKPath? t_onPath;
    [ThreadStatic] private static SKPath? t_annArrowPath;
    [ThreadStatic] private static SKPath? t_barOff;
    [ThreadStatic] private static SKPath? t_barCyan;
    [ThreadStatic] private static SKPath? t_barAmber;
    [ThreadStatic] private static SKPath? t_barRed;
    [ThreadStatic] private static SKPath? t_regOffBoxPath;
    [ThreadStatic] private static SKPath? t_regCyanBoxPath;
    [ThreadStatic] private static SKPath? t_regAmberBoxPath;
    [ThreadStatic] private static SKRoundRect? t_regsClipRRect;
    [ThreadStatic] private static SKFont? t_annFont;
    [ThreadStatic] private static SKFont? t_scaleFont;

    internal static (SKPaint Fill, SKPaint Stroke, SKPaint Glow, SKPaint GlowStroke, SKPath OffPath, SKPath OnPath) GetThreadResources()
    {
        t_fill ??= new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        t_stroke ??= new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke };
        t_glow ??= new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, MaskFilter = SharedBloom };
        t_glowStroke ??= new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 0.9f, MaskFilter = SharedBloom };
        t_offPath ??= new SKPath();
        t_onPath ??= new SKPath();
        return (t_fill, t_stroke, t_glow, t_glowStroke, t_offPath, t_onPath);
    }

    private static (SKPath Off, SKPath Cyan, SKPath Amber, SKPath Red) GetBarBatchPaths()
    {
        var off = t_barOff ??= new SKPath();
        var cyan = t_barCyan ??= new SKPath();
        var amber = t_barAmber ??= new SKPath();
        var red = t_barRed ??= new SKPath();
        off.Rewind();
        cyan.Rewind();
        amber.Rewind();
        red.Rewind();
        return (off, cyan, amber, red);
    }

    private static void FlushBarBatch(
        SKCanvas canvas,
        SKPaint fill,
        SKPaint glow,
        SKColor offColor,
        SKPath off,
        SKPath cyan,
        SKPath amber,
        SKPath red,
        SKColor cyanCol,
        SKColor amberCol,
        SKColor redCol,
        byte glowAlpha = 195,
        bool useBlur = true)
    {
        fill.IsAntialias = true;
        if (!off.IsEmpty)
        {
            fill.Color = offColor;
            canvas.DrawPath(off, fill);
        }
        static void DrawLit(SKCanvas c, SKPath p, SKPaint f, SKPaint g, SKColor col, byte a, bool blur)
        {
            if (p.IsEmpty) return;
            if (blur)
            {
                g.Color = col.WithAlpha(a);
                c.DrawPath(p, g);
            }
            else
            {
                g.MaskFilter = null;
                g.Style = SKPaintStyle.Stroke;
                g.StrokeWidth = 2.0f;
                g.Color = col.WithAlpha((byte)(a / 3));
                c.DrawPath(p, g);
                g.Style = SKPaintStyle.Fill;
                g.MaskFilter = SharedBloom;
            }
            f.Color = col;
            c.DrawPath(p, f);
        }
        DrawLit(canvas, cyan, fill, glow, cyanCol, glowAlpha, useBlur);
        DrawLit(canvas, amber, fill, glow, amberCol, glowAlpha, useBlur);
        DrawLit(canvas, red, fill, glow, redCol, glowAlpha, useBlur);
        fill.IsAntialias = true;
    }

    private static SKImage? GetCachedDotOffImage(int drawCols, float pitch, float dotSize, float charGap, SKColor offCol)
    {
        var key = (drawCols, (int)MathF.Round(pitch * 100f), (int)MathF.Round(dotSize * 100f), (int)MathF.Round(charGap * 100f), (uint)offCol);
        lock (OverlayCacheLock)
        {
            if (DotOffImageCache.TryGetValue(key, out var cached))
                return cached;
            if (DotOffImageCache.Count >= 64)
            {
                foreach (var img in DotOffImageCache.Values) img.Dispose();
                DotOffImageCache.Clear();
            }
            float charW = 5 * pitch + charGap;
            int w = Math.Max(4, (int)MathF.Ceiling(drawCols * charW));
            int h = Math.Max(4, (int)MathF.Ceiling(7 * pitch));
            using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
            if (surface is null) return null;
            var c = surface.Canvas;
            c.Clear(SKColors.Transparent);
            using var p = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = offCol };
            using var path = new SKPath();
            for (int ci = 0; ci < drawCols; ci++)
            {
                float cx = ci * charW;
                for (int col = 0; col < 5; col++)
                {
                    float dx = cx + col * pitch;
                    for (int r = 0; r < 7; r++)
                    {
                        float dy = r * pitch;
                        path.AddRect(new SKRect(dx, dy, dx + dotSize, dy + dotSize));
                    }
                }
            }
            c.DrawPath(path, p);
            var snapshot = surface.Snapshot();
            DotOffImageCache[key] = snapshot;
            return snapshot;
        }
    }

    private static string GetAnnArrowRest(string label)
    {
        lock (OverlayCacheLock)
        {
            if (AnnArrowRestCache.TryGetValue(label, out var rest))
                return rest;
            if (AnnArrowRestCache.Count >= 256) AnnArrowRestCache.Clear();
            rest = label[1..];
            AnnArrowRestCache[label] = rest;
            return rest;
        }
    }

    private static string[] GetCachedScaleTicks(string scaleText)
    {
        lock (OverlayCacheLock)
        {
            if (ScaleTickCache.TryGetValue(scaleText, out var ticks))
                return ticks;
            if (ScaleTickCache.Count >= 64) ScaleTickCache.Clear();
            ticks = scaleText.Split('|');
            ScaleTickCache[scaleText] = ticks;
            return ticks;
        }
    }

    private static float MeasureCachedAnnWidth(SKFont font, string label)
    {
        var key = (label, (int)MathF.Round(font.Size * 100f), font.Typeface?.FamilyName ?? "");
        lock (OverlayCacheLock)
        {
            if (AnnWidthCache.TryGetValue(key, out float w))
                return w;
            if (AnnWidthCache.Count >= 256) AnnWidthCache.Clear();
            w = label.Length > 0 && label[0] == '↳'
                ? font.Size * 0.85f + font.MeasureText(GetAnnArrowRest(label))
                : font.MeasureText(label);
            AnnWidthCache[key] = w;
            return w;
        }
    }

    private static void DrawSubArrowGlyph(SKCanvas canvas, float x, float baselineY, float fontSize, SKColor col, SKPaint stroke)
    {
        float h = fontSize * 0.72f;
        float top = baselineY - h;
        float stemX = x + fontSize * 0.16f;
        float midY = baselineY - h * 0.28f;
        float tipX = x + fontSize * 0.72f;
        float head = fontSize * 0.22f;

        var prevCap = stroke.StrokeCap;
        var prevJoin = stroke.StrokeJoin;
        float prevW = stroke.StrokeWidth;
        var prevCol = stroke.Color;

        stroke.StrokeCap = SKStrokeCap.Round;
        stroke.StrokeJoin = SKStrokeJoin.Round;
        stroke.StrokeWidth = Math.Max(1.0f, fontSize * 0.13f);
        stroke.Color = col;

        var p = t_annArrowPath ??= new SKPath();
        p.Rewind();
        p.MoveTo(stemX, top);
        p.LineTo(stemX, midY);
        p.LineTo(tipX, midY);
        p.MoveTo(tipX - head, midY - head);
        p.LineTo(tipX, midY);
        p.LineTo(tipX - head, midY + head);
        canvas.DrawPath(p, stroke);

        stroke.StrokeCap = prevCap;
        stroke.StrokeJoin = prevJoin;
        stroke.StrokeWidth = prevW;
        stroke.Color = prevCol;
    }

    private static void DrawAnnLabel(SKCanvas canvas, string label, float x, float baselineY, SKFont font, SKPaint textPaint, SKPaint arrowStroke, SKColor col)
    {
        textPaint.Color = col;
        if (label.Length > 0 && label[0] == '↳')
        {
            DrawSubArrowGlyph(canvas, x, baselineY, font.Size, col, arrowStroke);
            string rest = GetAnnArrowRest(label);
            if (rest.Length > 0)
                canvas.DrawText(rest, x + font.Size * 0.85f, baselineY, SKTextAlign.Left, font, textPaint);
            return;
        }
        canvas.DrawText(label, x, baselineY, SKTextAlign.Left, font, textPaint);
    }

    private static void AppendDotGlyphs(
        SKPath path,
        string text,
        int startIndex,
        int count,
        int colOffset,
        float baseX,
        float baseY,
        float cellW,
        float dotPitch,
        float size)
    {
        int end = Math.Min(text.Length, startIndex + count);
        for (int i = startIndex; i < end; i++)
        {
            char ch = text[i];
            if (ch == ' ') continue;
            if (!VfdDrawOp.Font5x7Map.TryGetValue(ch, out var cols))
                cols = VfdDrawOp.Font5x7Map[' '];
            float cx = baseX + (colOffset + (i - startIndex)) * cellW;
            for (int c = 0; c < 5; c++)
            {
                byte bits = cols[c];
                if (bits == 0) continue;
                float dx = cx + c * dotPitch;
                for (int r = 0; r < 7; r++)
                {
                    if (((bits >> r) & 1) != 0)
                    {
                        float dy = baseY + r * dotPitch;
                        path.AddRect(new SKRect(dx, dy, dx + size, dy + size));
                    }
                }
            }
        }
    }

    private static void FlushDotPath(SKCanvas c, SKPath path, SKPaint f, SKPaint st, SKPaint gl, SKColor col, float size, bool blur)
    {
        if (path.IsEmpty) return;
        if (blur)
        {
            gl.Color = col.WithAlpha(155);
            c.DrawPath(path, gl);
        }
        else
        {
            st.StrokeWidth = Math.Max(1.6f, size * 1.2f);
            st.StrokeCap = SKStrokeCap.Square;
            st.Color = col.WithAlpha(65);
            c.DrawPath(path, st);
        }
        f.Color = col;
        c.DrawPath(path, f);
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
        SKColor offCol,
        bool useBlur = true,
        string? rightText = null,
        SKColor? rightOnCol = null)
    {
        var (fill, stroke, glow, _, _, onPath) = GetThreadResources();
        onPath.Rewind();
        float charW = 5 * pitch + charGap;

        if (GetCachedDotOffImage(drawCols, pitch, dotSize, charGap, offCol) is { } offImg)
            canvas.DrawImage(offImg, startX, dotY);

        fill.IsAntialias = true;

        int rightStartCol = !string.IsNullOrEmpty(rightText) && drawCols >= rightText.Length + 8
            ? drawCols - rightText.Length
            : -1;
        int leftLimit = rightStartCol > 0
            ? Math.Min(txt.Length, rightStartCol - 1)
            : Math.Min(drawCols, txt.Length);

        AppendDotGlyphs(onPath, txt, 0, leftLimit, 0, startX, dotY, charW, pitch, dotSize);
        FlushDotPath(canvas, onPath, fill, stroke, glow, onCol, dotSize, useBlur);

        if (rightStartCol > 0 && rightText is not null)
        {
            onPath.Rewind();
            AppendDotGlyphs(onPath, rightText, 0, rightText.Length, rightStartCol, startX, dotY, charW, pitch, dotSize);
            FlushDotPath(canvas, onPath, fill, stroke, glow, rightOnCol ?? onCol, dotSize, useBlur);
        }
        fill.IsAntialias = true;
    }

    internal readonly record struct RegsPanelLayout(
        float StartX,
        float SegW,
        float SegH,
        float SegGap,
        float CellW,
        float ColGap,
        float RowH,
        float PadY,
        float LabelFontSize,
        float AnnFontSize,
        float AnnBoxH,
        float LabelGap,
        float KvGap,
        float FieldGap,
        float FlagGap,
        float Col0W,
        float VoiceW,
        float FltW,
        float WaveBoxW,
        float ModeBoxW,
        float RouteBoxW,
        bool CompactFlags);

    internal static int ComputeRegsPanelLayout(
        float width,
        int chipCount,
        out RegsPanelLayout layout)
    {
        int rows = Math.Clamp(chipCount, 1, 3);
        float padX = Math.Clamp(width * 0.012f, 10f, 18f);
        float minGap = Math.Clamp(width * 0.009f, 7f, 18f);
        float availW = Math.Max(120f, width - padX * 2f - minGap * 4f);
        float unitScale = Math.Clamp(availW / 860f, 0.72f, 1.85f);

        float segH = Math.Clamp(9.2f * unitScale, 7.8f, 15.5f);
        float labelFontSize = Math.Clamp(6.9f * unitScale, 6.4f, 9.8f);
        float annFontSize = Math.Clamp(6.8f * unitScale, 6.2f, 9.5f);

        var scaleFont = t_scaleFont ??= new SKFont(SharedTypeface, labelFontSize);
        var annFont = t_annFont ??= new SKFont(SharedTypeface, annFontSize);

        void MeasureColumns(
            float curSegH,
            float curLabelSize,
            float curAnnSize,
            bool compactFlags,
            out float segW,
            out float segGap,
            out float cellW,
            out float labelGap,
            out float kvGap,
            out float fieldGap,
            out float flagGap,
            out float waveBoxW,
            out float modeBoxW,
            out float routeBoxW,
            out float col0W,
            out float voiceW,
            out float fltW)
        {
            scaleFont.Size = curLabelSize;
            annFont.Size = curAnnSize;

            segW = curSegH * 0.56f;
            segGap = Math.Max(1.5f, curSegH * 0.21f);
            cellW = segW + segGap;
            float segSlant = segW * 0.08f;

            float scaleRatio = curLabelSize / 7.5f;
            labelGap = Math.Max(3.5f, 5.0f * scaleRatio);
            kvGap = Math.Max(1.8f, 2.5f * scaleRatio);
            fieldGap = Math.Max(3.5f, 5.5f * scaleRatio);
            flagGap = Math.Max(1.5f, 2.0f * scaleRatio);

            float boxPad = Math.Max(3.6f, 5.0f * scaleRatio);
            string waveSample = compactFlags ? "G" : "TRI";
            waveBoxW = MeasureCachedAnnWidth(annFont, waveSample) + boxPad;
            modeBoxW = MeasureCachedAnnWidth(annFont, "HP") + boxPad;
            routeBoxW = MeasureCachedAnnWidth(annFont, "E") + boxPad;

            float wChip = MeasureCachedAnnWidth(scaleFont, "S3");
            col0W = wChip + kvGap + 5f * cellW - segGap + segSlant;

            float wVoice = MeasureCachedAnnWidth(scaleFont, "V3");
            float wF = MeasureCachedAnnWidth(scaleFont, "F");
            float wPw = MeasureCachedAnnWidth(scaleFont, "PW");
            float wC = MeasureCachedAnnWidth(scaleFont, "C");
            float waveStripW = 5f * waveBoxW + 4f * flagGap;
            voiceW = wVoice + labelGap
                + wF + kvGap + 4f * cellW
                + fieldGap + wPw + kvGap + 3f * cellW
                + fieldGap + wC + kvGap + 2f * cellW
                + labelGap + waveStripW;

            float wFlt = MeasureCachedAnnWidth(scaleFont, "FLT");
            float wCut = MeasureCachedAnnWidth(scaleFont, "CUT");
            float wR = MeasureCachedAnnWidth(scaleFont, "R");
            float wV = MeasureCachedAnnWidth(scaleFont, "V");
            float modeStripW = 3f * modeBoxW + 2f * flagGap;
            float routeStripW = 4f * routeBoxW + 3f * flagGap;
            fltW = wFlt + labelGap
                + wCut + kvGap + 2f * cellW
                + fieldGap + wR + kvGap + 1f * cellW
                + labelGap + modeStripW
                + fieldGap + routeStripW
                + fieldGap + wV + kvGap + 1f * cellW - segGap + segSlant;
        }

        bool compact = width < 900f;
        MeasureColumns(
            segH, labelFontSize, annFontSize, compact,
            out float segW, out float segGap, out float cellW,
            out float labelGap, out float kvGap, out float fieldGap, out float flagGap,
            out float waveBoxW, out float modeBoxW, out float routeBoxW,
            out float col0W, out float voiceW, out float fltW);

        float totalColsW = col0W + 3f * voiceW + fltW;
        if (totalColsW > availW && !compact)
        {
            compact = true;
            MeasureColumns(
                segH, labelFontSize, annFontSize, compact,
                out segW, out segGap, out cellW,
                out labelGap, out kvGap, out fieldGap, out flagGap,
                out waveBoxW, out modeBoxW, out routeBoxW,
                out col0W, out voiceW, out fltW);
            totalColsW = col0W + 3f * voiceW + fltW;
        }

        if (totalColsW > availW && totalColsW > 1f)
        {
            float shrink = Math.Clamp(availW / totalColsW, 0.55f, 0.99f);
            segH = Math.Max(6.8f, segH * shrink);
            labelFontSize = Math.Max(5.6f, labelFontSize * shrink);
            annFontSize = Math.Max(5.4f, annFontSize * shrink);
            MeasureColumns(
                segH, labelFontSize, annFontSize, compact,
                out segW, out segGap, out cellW,
                out labelGap, out kvGap, out fieldGap, out flagGap,
                out waveBoxW, out modeBoxW, out routeBoxW,
                out col0W, out voiceW, out fltW);
            totalColsW = col0W + 3f * voiceW + fltW;
        }

        float colGap = Math.Clamp((width - padX * 2f - totalColsW) / 4f, minGap, 80f);
        float contentW = totalColsW + colGap * 4f;
        float startX = Math.Max(padX, (width - contentW) * 0.5f);

        float annBoxH = Math.Clamp(segH + 2.6f, 11.5f, 17.0f);
        float rowPadY = Math.Clamp(segH * 0.38f, 3.8f, 6.2f);
        float rowH = MathF.Ceiling(Math.Max(segH, annBoxH) + rowPadY * 2f);
        float padY = 4f;

        layout = new RegsPanelLayout(
            startX, segW, segH, segGap, cellW, colGap, rowH, padY,
            labelFontSize, annFontSize, annBoxH, labelGap, kvGap, fieldGap, flagGap,
            col0W, voiceW, fltW, waveBoxW, modeBoxW, routeBoxW, compact);

        return (int)MathF.Ceiling(padY * 2f + rows * rowH);
    }

    private static void DrawRegsSilkLabel(
        SKCanvas canvas,
        string text,
        float x,
        float baselineY,
        SKFont font,
        SKPaint fill,
        SKColor color)
    {
        fill.Color = color;
        canvas.DrawText(text, x, baselineY, SKTextAlign.Left, font, fill);
    }

    private static float DrawRegsFlagBox(
        SKCanvas canvas,
        string label,
        bool active,
        SKColor activeColor,
        SKColor offColor,
        float x,
        float boxTop,
        float boxW,
        float boxH,
        SKFont annFont,
        SKPaint fill,
        SKPath offBoxPath,
        SKPath cyanBoxPath,
        SKPath amberBoxPath,
        bool isAmber)
    {
        var r = new SKRect(x, boxTop, x + boxW, boxTop + boxH);
        if (!active)
        {
            offBoxPath.AddRect(r);
        }
        else if (isAmber)
        {
            amberBoxPath.AddRect(r);
        }
        else
        {
            cyanBoxPath.AddRect(r);
        }

        float tw = MeasureCachedAnnWidth(annFont, label);
        float tx = r.MidX - tw * 0.5f;
        float ty = r.MidY + annFont.Size * 0.35f;
        fill.Color = active ? activeColor : offColor;
        canvas.DrawText(label, tx, ty, SKTextAlign.Left, annFont, fill);
        return x + boxW;
    }

    private static void DrawRegsVoiceColumn(
        SKCanvas canvas,
        in VfdRegVoiceData v,
        float vx,
        float segY,
        float labelBaselineY,
        float boxTop,
        in RegsPanelLayout layout,
        SKFont scaleFont,
        SKFont annFont,
        SKPaint fill,
        SKColor labelPrimaryCol,
        SKColor labelSecondaryCol,
        SKColor offSegCol,
        SKColor annOffCol,
        SKColor mutedCol,
        SKColor whiteCol,
        SKColor cyan,
        SKColor amber,
        SKPath offBoxPath,
        SKPath cyanBoxPath,
        SKPath amberBoxPath)
    {
        float x = vx;
        DrawRegsSilkLabel(canvas, v.Prefix, x, labelBaselineY, scaleFont, fill, labelPrimaryCol);
        x += MeasureCachedAnnWidth(scaleFont, "V3") + layout.LabelGap;

        var hexCol = !v.Valid ? mutedCol : (v.GateOn || v.HasWave ? cyan : whiteCol);

        // F + 4-digit hex (14-segment VFD)
        DrawRegsSilkLabel(canvas, "F", x, labelBaselineY, scaleFont, fill, labelSecondaryCol);
        x += MeasureCachedAnnWidth(scaleFont, "F") + layout.KvGap;
        int freqStart = v.FreqHex.Length == 5 && v.FreqHex[0] == '$' ? 1 : 0;
        DrawBatched14Seg(canvas, v.FreqHex, 4, x, segY, layout.SegW, layout.SegH, layout.SegGap, hexCol, offSegCol, useBlur: false, startIndex: freqStart);
        x += 4f * layout.CellW + layout.FieldGap;

        // PW + 3-digit hex (14-segment VFD)
        DrawRegsSilkLabel(canvas, "PW", x, labelBaselineY, scaleFont, fill, labelSecondaryCol);
        x += MeasureCachedAnnWidth(scaleFont, "PW") + layout.KvGap;
        int pwStart = v.PwHex.Length == 4 && v.PwHex[0] == '$' ? 1 : 0;
        DrawBatched14Seg(canvas, v.PwHex, 3, x, segY, layout.SegW, layout.SegH, layout.SegGap, hexCol, offSegCol, useBlur: false, startIndex: pwStart);
        x += 3f * layout.CellW + layout.FieldGap;

        // C + 2-digit hex (14-segment VFD)
        DrawRegsSilkLabel(canvas, "C", x, labelBaselineY, scaleFont, fill, labelSecondaryCol);
        x += MeasureCachedAnnWidth(scaleFont, "C") + layout.KvGap;
        int ctrlStart = v.CtrlHex.Length == 3 && v.CtrlHex[0] == '$' ? 1 : 0;
        DrawBatched14Seg(canvas, v.CtrlHex, 2, x, segY, layout.SegW, layout.SegH, layout.SegGap, hexCol, offSegCol, useBlur: false, startIndex: ctrlStart);
        x += 2f * layout.CellW + layout.LabelGap;

        // Fixed-position waveform + gate/test VFD flag annunciators
        byte ctrl = v.Valid ? v.CtrlByte : (byte)0;
        bool triOn = (ctrl & 0x10) != 0;
        bool sawOn = (ctrl & 0x20) != 0;
        bool plsOn = (ctrl & 0x40) != 0;
        bool noiOn = (ctrl & 0x80) != 0;
        bool gateOrTestOn = (ctrl & 0x09) != 0;

        string lTri = layout.CompactFlags ? "T" : "TRI";
        string lSaw = layout.CompactFlags ? "S" : "SAW";
        string lPls = layout.CompactFlags ? "P" : "PLS";
        string lNoi = layout.CompactFlags ? "N" : "NOI";
        string lGat = layout.CompactFlags ? "G" : "GAT";

        x = DrawRegsFlagBox(canvas, lTri, triOn, cyan, annOffCol, x, boxTop, layout.WaveBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: false) + layout.FlagGap;
        x = DrawRegsFlagBox(canvas, lSaw, sawOn, cyan, annOffCol, x, boxTop, layout.WaveBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: false) + layout.FlagGap;
        x = DrawRegsFlagBox(canvas, lPls, plsOn, cyan, annOffCol, x, boxTop, layout.WaveBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: false) + layout.FlagGap;
        x = DrawRegsFlagBox(canvas, lNoi, noiOn, cyan, annOffCol, x, boxTop, layout.WaveBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: false) + layout.FlagGap;
        _ = DrawRegsFlagBox(canvas, lGat, gateOrTestOn, amber, annOffCol, x, boxTop, layout.WaveBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: true);
    }

    internal static void DrawRegsPanel(
        SKCanvas canvas,
        SKRect rect,
        int chipCount,
        in VfdRegChipData r0,
        in VfdRegChipData r1,
        in VfdRegChipData r2)
    {
        float w = rect.Width, h = rect.Height;
        if (w < 80f || h < 16f) return;

        int rows = Math.Clamp(chipCount, 1, 3);
        ComputeRegsPanelLayout(w, rows, out var layout);

        var (fill, stroke, _, _, _, _) = GetThreadResources();
        var offBoxPath = t_regOffBoxPath ??= new SKPath();
        var cyanBoxPath = t_regCyanBoxPath ??= new SKPath();
        var amberBoxPath = t_regAmberBoxPath ??= new SKPath();
        offBoxPath.Rewind();
        cyanBoxPath.Rewind();
        amberBoxPath.Rewind();

        var scaleFont = t_scaleFont ??= new SKFont(SharedTypeface, layout.LabelFontSize);
        scaleFont.Size = layout.LabelFontSize;
        var annFont = t_annFont ??= new SKFont(SharedTypeface, layout.AnnFontSize);
        annFont.Size = layout.AnnFontSize;

        canvas.Save();
        var clipRRect = t_regsClipRRect ??= new SKRoundRect();
        clipRRect.SetRect(rect, 5f, 5f);
        canvas.ClipRoundRect(clipRRect, antialias: true);

        fill.IsAntialias = true;
        fill.Color = new SKColor(4, 9, 12, 255);
        canvas.DrawRect(rect, fill);

        // Subtle smoked glass reflection across top edge matching SID1 tube
        fill.Color = new SKColor(255, 255, 255, 11);
        canvas.DrawRect(new SKRect(rect.Left, rect.Top, rect.Right, rect.Top + Math.Min(9f, h * 0.25f)), fill);

        float x0 = rect.Left + layout.StartX;
        float x1 = x0 + layout.Col0W + layout.ColGap;
        float x2 = x1 + layout.VoiceW + layout.ColGap;
        float x3 = x2 + layout.VoiceW + layout.ColGap;
        float x4 = x3 + layout.VoiceW + layout.ColGap;

        float halfGap = layout.ColGap * 0.5f;
        stroke.IsAntialias = false;
        stroke.StrokeCap = SKStrokeCap.Butt;
        stroke.StrokeWidth = 1f;
        stroke.Color = new SKColor(28, 52, 66, 175);
        canvas.DrawLine(x1 - halfGap, rect.Top + 3f, x1 - halfGap, rect.Bottom - 3f, stroke);
        canvas.DrawLine(x2 - halfGap, rect.Top + 3f, x2 - halfGap, rect.Bottom - 3f, stroke);
        canvas.DrawLine(x3 - halfGap, rect.Top + 3f, x3 - halfGap, rect.Bottom - 3f, stroke);
        canvas.DrawLine(x4 - halfGap, rect.Top + 3f, x4 - halfGap, rect.Bottom - 3f, stroke);
        stroke.IsAntialias = true;

        var offPhosphor = new SKColor(65, 98, 92, 74);
        var annOffCol = new SKColor(72, 108, 102, 84);
        var mutedCol = new SKColor(100, 152, 164, 210);
        var labelPrimaryCol = new SKColor(112, 168, 182, 235);
        var labelSecondaryCol = new SKColor(92, 142, 154, 220);
        var whiteCol = new SKColor(225, 246, 250, 245);
        var cyan = new SKColor(VfdCyan.R, VfdCyan.G, VfdCyan.B, 255);
        var amber = new SKColor(VfdAmber.R, VfdAmber.G, VfdAmber.B, 255);

        float totalRowsH = rows * layout.RowH;
        float yOrigin = rect.Top + Math.Max(layout.PadY, (h - totalRowsH) * 0.5f);

        for (int r = 0; r < rows; r++)
        {
            var row = r switch { 0 => r0, 1 => r1, _ => r2 };
            float rowTop = yOrigin + r * layout.RowH;
            float rowMidY = rowTop + layout.RowH * 0.5f;
            float segY = rowMidY - layout.SegH * 0.5f;
            float labelBaselineY = rowMidY + scaleFont.Size * 0.34f;
            float boxTop = rowMidY - layout.AnnBoxH * 0.5f;

            // Heater filament wire
            stroke.IsAntialias = true;
            stroke.StrokeCap = SKStrokeCap.Butt;
            stroke.StrokeWidth = 0.7f;
            stroke.Color = new SKColor(170, 95, 55, 38);
            canvas.DrawLine(rect.Left + 6f, rowMidY, rect.Right - 6f, rowMidY, stroke);
            if (r > 0)
            {
                stroke.IsAntialias = false;
                stroke.StrokeWidth = 1f;
                stroke.Color = new SKColor(20, 40, 52, 175);
                canvas.DrawLine(rect.Left + 8f, rowTop, rect.Right - 8f, rowTop, stroke);
                stroke.IsAntialias = true;
            }

            // Col 0: S1/S2/S3 silkscreen + $D400/$D420/$D440 14-segment VFD
            DrawRegsSilkLabel(canvas, row.ChipLabel, x0, labelBaselineY, scaleFont, fill, labelPrimaryCol);
            float addrX = x0 + MeasureCachedAnnWidth(scaleFont, "S3") + layout.KvGap;
            DrawBatched14Seg(canvas, row.Addr, 5, addrX, segY, layout.SegW, layout.SegH, layout.SegGap, cyan, offPhosphor, useBlur: false);

            // Cols 1..3: V1..V3
            DrawRegsVoiceColumn(
                canvas, row.V1, x1, segY, labelBaselineY, boxTop, layout,
                scaleFont, annFont, fill, labelPrimaryCol, labelSecondaryCol,
                offPhosphor, annOffCol, mutedCol, whiteCol, cyan, amber,
                offBoxPath, cyanBoxPath, amberBoxPath);
            DrawRegsVoiceColumn(
                canvas, row.V2, x2, segY, labelBaselineY, boxTop, layout,
                scaleFont, annFont, fill, labelPrimaryCol, labelSecondaryCol,
                offPhosphor, annOffCol, mutedCol, whiteCol, cyan, amber,
                offBoxPath, cyanBoxPath, amberBoxPath);
            DrawRegsVoiceColumn(
                canvas, row.V3, x3, segY, labelBaselineY, boxTop, layout,
                scaleFont, annFont, fill, labelPrimaryCol, labelSecondaryCol,
                offPhosphor, annOffCol, mutedCol, whiteCol, cyan, amber,
                offBoxPath, cyanBoxPath, amberBoxPath);

            // Col 4: FLT
            float fx = x4;
            DrawRegsSilkLabel(canvas, "FLT", fx, labelBaselineY, scaleFont, fill, labelPrimaryCol);
            fx += MeasureCachedAnnWidth(scaleFont, "FLT") + layout.LabelGap;

            SKColor fltHexCol = row.Valid ? cyan : mutedCol;

            DrawRegsSilkLabel(canvas, "CUT", fx, labelBaselineY, scaleFont, fill, labelSecondaryCol);
            fx += MeasureCachedAnnWidth(scaleFont, "CUT") + layout.KvGap;
            int cutStart = row.CutHex.Length == 3 && row.CutHex[0] == '$' ? 1 : 0;
            DrawBatched14Seg(canvas, row.CutHex, 2, fx, segY, layout.SegW, layout.SegH, layout.SegGap, fltHexCol, offPhosphor, useBlur: false, startIndex: cutStart);
            fx += 2f * layout.CellW + layout.FieldGap;

            DrawRegsSilkLabel(canvas, "R", fx, labelBaselineY, scaleFont, fill, labelSecondaryCol);
            fx += MeasureCachedAnnWidth(scaleFont, "R") + layout.KvGap;
            DrawBatched14Seg(canvas, row.ResHex, 1, fx, segY, layout.SegW, layout.SegH, layout.SegGap, fltHexCol, offPhosphor, useBlur: false);
            fx += 1f * layout.CellW + layout.LabelGap;

            byte modeVol = row.Valid ? row.ModeVolByte : (byte)0;
            byte resFilt = row.Valid ? row.ResFiltByte : (byte)0;
            bool lpOn = (modeVol & 0x10) != 0;
            bool bpOn = (modeVol & 0x20) != 0;
            bool hpOn = (modeVol & 0x40) != 0;
            bool r1On = (resFilt & 0x01) != 0;
            bool r2On = (resFilt & 0x02) != 0;
            bool r3On = (resFilt & 0x04) != 0;
            bool rEOn = (resFilt & 0x08) != 0;

            fx = DrawRegsFlagBox(canvas, "LP", lpOn, amber, annOffCol, fx, boxTop, layout.ModeBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: true) + layout.FlagGap;
            fx = DrawRegsFlagBox(canvas, "BP", bpOn, amber, annOffCol, fx, boxTop, layout.ModeBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: true) + layout.FlagGap;
            fx = DrawRegsFlagBox(canvas, "HP", hpOn, amber, annOffCol, fx, boxTop, layout.ModeBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: true) + layout.FieldGap;

            fx = DrawRegsFlagBox(canvas, "1", r1On, amber, annOffCol, fx, boxTop, layout.RouteBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: true) + layout.FlagGap;
            fx = DrawRegsFlagBox(canvas, "2", r2On, amber, annOffCol, fx, boxTop, layout.RouteBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: true) + layout.FlagGap;
            fx = DrawRegsFlagBox(canvas, "3", r3On, amber, annOffCol, fx, boxTop, layout.RouteBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: true) + layout.FlagGap;
            fx = DrawRegsFlagBox(canvas, "E", rEOn, amber, annOffCol, fx, boxTop, layout.RouteBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: true) + layout.FieldGap;

            DrawRegsSilkLabel(canvas, "V", fx, labelBaselineY, scaleFont, fill, labelSecondaryCol);
            fx += MeasureCachedAnnWidth(scaleFont, "V") + layout.KvGap;
            DrawBatched14Seg(canvas, row.VolHex, 1, fx, segY, layout.SegW, layout.SegH, layout.SegGap, fltHexCol, offPhosphor, useBlur: false);
        }

        // Flush batched annunciator boxes (unlit dim outline + glowing active boxes)
        stroke.StrokeCap = SKStrokeCap.Butt;
        if (!offBoxPath.IsEmpty)
        {
            stroke.StrokeWidth = 0.8f;
            stroke.Color = annOffCol;
            canvas.DrawPath(offBoxPath, stroke);
        }
        static void FlushRegBoxBatch(SKCanvas c, SKPath p, SKPaint st, SKColor col)
        {
            if (p.IsEmpty) return;
            st.StrokeWidth = 2.0f;
            st.Color = col.WithAlpha(52);
            c.DrawPath(p, st);
            st.StrokeWidth = 0.85f;
            st.Color = col;
            c.DrawPath(p, st);
        }
        FlushRegBoxBatch(canvas, cyanBoxPath, stroke, cyan);
        FlushRegBoxBatch(canvas, amberBoxPath, stroke, amber);

        canvas.Restore();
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

            var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque);
            using var surface = SKSurface.Create(info);
            if (surface is null) return null;
            var c = surface.Canvas;
            c.Clear(new SKColor(4, 9, 12, 255));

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

    private static SKImage? GetHeaderMeshImage(int w, int h)
    {
        if (w <= 16 || h <= 8) return null;
        lock (OverlayCacheLock)
        {
            if (HeaderMeshCache.TryGetValue((w, h), out var cached))
                return cached;
            if (HeaderMeshCache.Count >= 32)
            {
                foreach (var img in HeaderMeshCache.Values) img.Dispose();
                HeaderMeshCache.Clear();
            }

            var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque);
            using var surface = SKSurface.Create(info);
            if (surface is null) return null;
            var c = surface.Canvas;
            c.Clear(new SKColor(4, 9, 12, 255));

            using var meshPaint = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Fill, Color = new SKColor(18, 36, 46, 40) };
            for (float gx = 2f; gx < w - 2f; gx += 6f)
                c.DrawRect(gx, 1f, 1f, h - 2f, meshPaint);

            using var wire = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 0.7f, Color = new SKColor(170, 95, 55, 42) };
            c.DrawLine(2f, h * 0.5f, w - 2f, h * 0.5f, wire);

            using var bdr = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeWidth = 1f, Color = new SKColor(22, 36, 46, 255) };
            c.DrawLine(0f, h - 0.5f, w, h - 0.5f, bdr);

            var snapshot = surface.Snapshot();
            HeaderMeshCache[(w, h)] = snapshot;
            return snapshot;
        }
    }

    /// <summary>
    /// Draws a compact 1-line simulated VFD header strip (smoked glass, 5×7 dot-matrix text on left,
    /// etched annunciators on right, anode mesh, and heater filament) for integrated scope/analyzer headers.
    /// </summary>
    private static SKFont GetStripAnnFont(SKRect rect)
    {
        t_annFont ??= new SKFont(SharedTypeface, 8.2f);
        var annFont = t_annFont;
        annFont.Size = Math.Clamp(rect.Height * 0.36f, 7.2f, 9.0f);
        return annFont;
    }

    private static int LayoutStripAnnunciators(
        SKRect rect,
        IReadOnlyList<VfdAnnunciator>? annunciators,
        float rightReservedWidth,
        SKFont annFont,
        out float availW,
        Span<int> outIndices,
        Span<SKRect> outRects,
        Span<float> outTextWidths)
    {
        const float padX = 6f;
        availW = Math.Max(16f, rect.Width - padX * 2f - rightReservedWidth);
        if (annunciators is not { Count: > 0 } || availW <= 80f)
            return 0;

        float ax = rect.Right - padX - rightReservedWidth;
        float ah = Math.Min(rect.Height - 5f, 13f);
        float ay = rect.MidY - ah * 0.5f;
        float annUsedW = 0f;
        int placed = 0;

        for (int i = annunciators.Count - 1; i >= 0 && placed < outRects.Length; i--)
        {
            var a = annunciators[i];
            float tw = MeasureCachedAnnWidth(annFont, a.Label);
            float aw = a.Width > 0 ? (float)a.Width : (tw + (a.Boxed ? 7f : 3f));
            if (annUsedW + aw + 3f > availW * 0.55f) break;
            outIndices[placed] = i;
            outRects[placed] = new SKRect(ax - aw, ay, ax, ay + ah);
            outTextWidths[placed] = tw;
            placed++;
            ax -= aw + 3f;
            annUsedW += aw + 3f;
        }
        return placed;
    }

    /// <summary>Computes exact horizontal box centers for [MOD], [SYN], and [RNG] annunciators in a VFD strip header.</summary>
    internal static (float ModX, float SynX, float RngX) GetHeaderBridgeAnchors(
        float left,
        float top,
        float right,
        float bottom,
        IReadOnlyList<VfdAnnunciator>? annunciators,
        float rightReservedWidth = 0f) =>
        GetHeaderBridgeAnchors(new SKRect(left, top, right, bottom), annunciators, rightReservedWidth);

    /// <summary>Computes exact horizontal box centers for [MOD], [SYN], and [RNG] annunciators in a VFD strip header.</summary>
    internal static (float ModX, float SynX, float RngX) GetHeaderBridgeAnchors(
        SKRect rect,
        IReadOnlyList<VfdAnnunciator>? annunciators,
        float rightReservedWidth = 0f)
    {
        if (rect.Width < 24f || rect.Height < 12f || annunciators is not { Count: > 0 })
            return (float.NaN, float.NaN, float.NaN);

        var annFont = GetStripAnnFont(rect);
        int cap = Math.Min(annunciators.Count, 16);
        Span<int> indices = stackalloc int[cap];
        Span<SKRect> rects = stackalloc SKRect[cap];
        Span<float> textW = stackalloc float[cap];
        int count = LayoutStripAnnunciators(rect, annunciators, rightReservedWidth, annFont, out _, indices, rects, textW);

        float modX = float.NaN, synX = float.NaN, rngX = float.NaN;
        for (int j = 0; j < count; j++)
        {
            string lbl = annunciators[indices[j]].Label;
            float mid = rects[j].MidX;
            if (lbl == "MOD") modX = mid;
            else if (lbl == "SYN") synX = mid;
            else if (lbl == "RNG") rngX = mid;
        }
        return (modX, synX, rngX);
    }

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
        float topCornerRadius = 6f,
        float? busMeterLevel = null,
        string? dotRightText = null,
        Color? dotRightColor = null,
        string? seg3PrefixLabel = null,
        string? seg3Text = null,
        Color? seg3Color = null)
    {
        if (rect.Width < 24f || rect.Height < 12f) return;

        var (_, _, glow, glowStroke, offPath, _) = GetThreadResources();
        var annFont = GetStripAnnFont(rect);

        canvas.Save();
        if (topCornerRadius > 0.5f)
        {
            var rRect = t_hdrClipRRect ??= new SKRoundRect();
            rRect.SetRectRadii(rect, [
                new SKPoint(topCornerRadius, topCornerRadius),
                new SKPoint(topCornerRadius, topCornerRadius),
                default,
                default,
            ]);
            canvas.ClipRoundRect(rRect, antialias: true);
        }
        else
        {
            canvas.ClipRect(rect);
        }

        if (GetHeaderMeshImage((int)MathF.Ceiling(rect.Width), (int)MathF.Ceiling(rect.Height)) is { } hdrImg)
        {
            canvas.DrawImage(hdrImg, rect.Left, rect.Top);
        }
        else
        {
            fill.Color = new SKColor(4, 9, 12, 255);
            canvas.DrawRect(rect, fill);
            stroke.StrokeWidth = 0.8f;
            stroke.Color = new SKColor(22, 36, 46, 255);
            canvas.DrawLine(rect.Left, rect.Bottom, rect.Right, rect.Bottom, stroke);
        }

        var offPhosphor = new SKColor(72, 108, 102, 84);
        float padX = 6f;
        int annCap = annunciators is { Count: > 0 } ? Math.Min(annunciators.Count, 16) : 1;
        Span<int> annIdx = stackalloc int[annCap];
        Span<SKRect> annRects = stackalloc SKRect[annCap];
        Span<float> annTw = stackalloc float[annCap];
        int annCount = LayoutStripAnnunciators(rect, annunciators, rightReservedWidth, annFont, out float availW, annIdx, annRects, annTw);

        // Right-aligned fixed etched annunciators (batched box glow, no per-glyph blur)
        float annUsedW = 0f;
        if (annCount > 0 && annunciators is not null)
        {
            var (_, annGlowCyan, annGlowAmber, annGlowRed) = GetBarBatchPaths();
            for (int j = 0; j < annCount; j++)
            {
                var a = annunciators[annIdx[j]];
                var ar = annRects[j];
                float tw = annTw[j];
                var col = a.Active
                    ? new SKColor(a.OnColor.R, a.OnColor.G, a.OnColor.B, a.OnColor.A)
                    : offPhosphor;
                if (a.Boxed)
                {
                    if (a.Active)
                    {
                        if (a.OnColor == VfdRed) annGlowRed.AddRect(ar);
                        else if (a.OnColor == VfdAmber) annGlowAmber.AddRect(ar);
                        else annGlowCyan.AddRect(ar);
                    }
                    stroke.StrokeWidth = 0.8f;
                    stroke.Color = col;
                    canvas.DrawRect(ar, stroke);
                }
                float tx = ar.MidX - tw * 0.5f;
                float ty = ar.MidY + annFont.Size * 0.36f;
                DrawAnnLabel(canvas, a.Label, tx, ty, annFont, fill, stroke, col);
                annUsedW += ar.Width + 3f;
            }

            static void FlushAnnGlow(SKCanvas c, SKPath p, SKPaint st, Color col)
            {
                if (p.IsEmpty) return;
                st.StrokeWidth = 2.2f;
                st.Color = new SKColor(col.R, col.G, col.B, 52);
                c.DrawPath(p, st);
            }
            FlushAnnGlow(canvas, annGlowCyan, stroke, VfdCyan);
            FlushAnnGlow(canvas, annGlowAmber, stroke, VfdAmber);
            FlushAnnGlow(canvas, annGlowRed, stroke, VfdRed);
        }

        // Optional left-side boxed badge (e.g. "V1") + 14-segment NOTE + optional 14-segment INS ID
        float leftCursor = rect.Left + padX;
        if (!string.IsNullOrEmpty(segPrefixLabel) && availW > 70f)
        {
            float tw = MeasureCachedAnnWidth(annFont, segPrefixLabel);
            float bw = tw + 8f;
            float bh = Math.Min(rect.Height - 5f, 13f);
            var br = new SKRect(leftCursor, rect.MidY - bh * 0.5f, leftCursor + bw, rect.MidY + bh * 0.5f);
            bool badgeOn = !string.IsNullOrEmpty(segText) && segText != "---";
            var bCol = badgeOn ? new SKColor(VfdCyan.R, VfdCyan.G, VfdCyan.B, 255) : offPhosphor;
            stroke.StrokeWidth = 0.8f;
            stroke.Color = bCol;
            canvas.DrawRect(br, stroke);
            fill.Color = bCol;
            canvas.DrawText(segPrefixLabel, br.MidX - tw * 0.5f, br.MidY + annFont.Size * 0.36f, SKTextAlign.Left, annFont, fill);
            leftCursor += bw + 8f;
        }
        if (!string.IsNullOrEmpty(segText) && availW > 120f)
        {
            float segH = Math.Clamp(rect.Height - 7f, 9f, 13f);
            float segW = segH * 0.58f;
            float segGap = 3.2f;
            float slant = segH * 0.08f;
            var sc = segColor ?? VfdCyan;
            var scSk = new SKColor(sc.R, sc.G, sc.B, sc.A);
            DrawBatched14Seg(canvas, segText, 3, leftCursor, rect.MidY - segH * 0.5f, segW, segH, segGap, scSk, offPhosphor, useBlur: false);
            leftCursor += 3 * (segW + segGap) + slant + 10f;
        }
        if (!string.IsNullOrEmpty(seg2Text) && availW > 180f)
        {
            if (!string.IsNullOrEmpty(seg2PrefixLabel))
            {
                fill.Color = new SKColor(92, 142, 154, 210);
                canvas.DrawText(seg2PrefixLabel, leftCursor, rect.MidY + annFont.Size * 0.35f, SKTextAlign.Left, annFont, fill);
                leftCursor += MeasureCachedAnnWidth(annFont, seg2PrefixLabel) + 5f;
            }
            float segH = Math.Clamp(rect.Height - 7f, 9f, 13f);
            float segW = segH * 0.58f;
            float segGap = 3.0f;
            float slant2 = segH * 0.08f;
            var sc2 = seg2Color ?? VfdAmber;
            var sc2Sk = new SKColor(sc2.R, sc2.G, sc2.B, sc2.A);
            DrawBatched14Seg(canvas, seg2Text, 2, leftCursor, rect.MidY - segH * 0.5f, segW, segH, segGap, sc2Sk, offPhosphor, useBlur: false);
            leftCursor += 2 * (segW + segGap) + slant2 + 8f;
        }
        if (!string.IsNullOrEmpty(seg3Text) && availW > 225f)
        {
            if (!string.IsNullOrEmpty(seg3PrefixLabel))
            {
                fill.Color = new SKColor(92, 142, 154, 210);
                canvas.DrawText(seg3PrefixLabel, leftCursor, rect.MidY + annFont.Size * 0.35f, SKTextAlign.Left, annFont, fill);
                leftCursor += MeasureCachedAnnWidth(annFont, seg3PrefixLabel) + 5f;
            }
            float segH = Math.Clamp(rect.Height - 7f, 9f, 13f);
            float segW = segH * 0.58f;
            float segGap = 3.0f;
            float slant3 = segH * 0.08f;
            var sc3 = seg3Color ?? VfdCyan;
            var sc3Sk = new SKColor(sc3.R, sc3.G, sc3.B, sc3.A);
            DrawBatched14Seg(canvas, seg3Text, 2, leftCursor, rect.MidY - segH * 0.5f, segW, segH, segGap, sc3Sk, offPhosphor, useBlur: false);
            leftCursor += 2 * (segW + segGap) + slant3 + 8f;
        }

        // Full-width 5x7 dot-matrix zone (pads remaining cells with unlit dots for true VFD shimmer!)
        string txt = dotText ?? "";
        float textAvailW = Math.Max(12f, rect.Right - padX - rightReservedWidth - (annUsedW > 0 ? annUsedW + 6f : 0f) - leftCursor);
        if (textAvailW > 10f)
        {
            float pitch = MathF.Round(Math.Clamp((rect.Height - 6f) / 7f, 1.3f, 1.95f) * 2f) * 0.5f;
            float dotSize = Math.Max(1.0f, pitch - 0.45f);
            float charGap = MathF.Round(Math.Max(1.5f, pitch * 1.1f));
            float charW = 5 * pitch + charGap;
            int maxChars = Math.Max(1, (int)(textAvailW / charW));
            float dotY = rect.MidY - (7 * pitch) * 0.5f;
            var onCol = new SKColor(dotColor.R, dotColor.G, dotColor.B, dotColor.A);
            SKColor? onColRight = dotRightColor is { } rc ? new SKColor(rc.R, rc.G, rc.B, rc.A) : null;
            DrawBatchedDotMatrix(canvas, txt, leftCursor, dotY, pitch, dotSize, charGap, maxChars, onCol, offPhosphor, useBlur: false,
                rightText: dotRightText, rightOnCol: onColRight);
        }

        // Optional right-side 12-segment VFD Bus VU meter (batched by color, drawn BEFORE anode mesh & heater wire!)
        if (busMeterLevel is { } busLvl && rect.Width >= 200f)
        {
            const int bSegs = 12;
            float bSegW = 5.5f, bGap = 2.0f;
            float bTotalW = bSegs * bSegW + (bSegs - 1) * bGap;
            float bx0 = rect.Right - bTotalW - 7f;
            float by0 = rect.MidY - 4.5f;
            int litSegs = (int)Math.Round(Math.Clamp(busLvl * 1.75f, 0f, 1f) * bSegs);
            var (bOff, bCyan, bAmber, bRed) = GetBarBatchPaths();
            for (int si = 0; si < bSegs; si++)
            {
                var sr = new SKRect(bx0 + si * (bSegW + bGap), by0, bx0 + si * (bSegW + bGap) + bSegW, by0 + 9f);
                if (si >= litSegs) bOff.AddRect(sr);
                else if (si >= 10) bRed.AddRect(sr);
                else if (si >= 7) bAmber.AddRect(sr);
                else bCyan.AddRect(sr);
            }
            FlushBarBatch(canvas, fill, glow, offPhosphor, bOff, bCyan, bAmber, bRed,
                new SKColor(70, 250, 224, 255), new SKColor(255, 170, 59, 255), new SKColor(255, 77, 97, 255), 130, useBlur: false);
        }

        canvas.Restore();
    }

    internal sealed class VfdDrawOp(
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
            ['↳'] = [0x0F, 0x08, 0x2A, 0x1C, 0x08],
            ['→'] = [0x08, 0x08, 0x2A, 0x1C, 0x08],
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
            ['Ł'] = [0x48, 0x7F, 0x44, 0x40, 0x40],
            ['Ó'] = [0x3C, 0x42, 0x43, 0x41, 0x3C],
            ['Á'] = [0x7C, 0x12, 0x13, 0x11, 0x7C],
            ['Ő'] = [0x3C, 0x43, 0x43, 0x42, 0x3C],
            ['Ű'] = [0x3E, 0x41, 0x41, 0x40, 0x3E],
            ['Å'] = [0x7C, 0x12, 0x13, 0x12, 0x7C],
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
            RenderSkia(lease.SkCanvas);
        }

        internal void RenderSkia(SKCanvas canvas)
        {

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

            // 2. Top fixed-etched Annunciators strip (batched box glows per color)
            float ay = 9f, ah = 14f;
            if (annunciators.Count > 0)
            {
                // Measure total nominal width to compress spacing cleanly on narrower windows
                float totalNominal = 0f;
                foreach (var a in annunciators)
                {
                    float aw = a.Width > 0 ? (float)a.Width : (MeasureCachedAnnWidth(annFont, a.Label) + (a.Boxed ? 10f : 4f));
                    totalNominal += aw + 3.5f;
                }
                float scaleX = totalNominal > innerW ? innerW / totalNominal : 1.0f;
                float ax = padX;
                var (offBoxPath, annGlowCyan, annGlowAmber, annGlowRed) = GetBarBatchPaths();
                foreach (var a in annunciators)
                {
                    float tw = MeasureCachedAnnWidth(annFont, a.Label);
                    float aw = (a.Width > 0 ? (float)a.Width : (tw + (a.Boxed ? 10f : 4f))) * scaleX;
                    if (a.Boxed)
                    {
                        var ar = new SKRect(ax, ay, ax + aw, ay + ah);
                        if (!a.Active)
                        {
                            offBoxPath.AddRect(ar);
                        }
                        else if (a.OnColor == VfdRed)
                        {
                            annGlowRed.AddRect(ar);
                        }
                        else if (a.OnColor == VfdAmber)
                        {
                            annGlowAmber.AddRect(ar);
                        }
                        else if (a.OnColor == VfdCyan)
                        {
                            annGlowCyan.AddRect(ar);
                        }
                        else
                        {
                            glowStroke.StrokeWidth = 0.9f;
                            glowStroke.Color = Sk(a.OnColor, 0.55);
                            canvas.DrawRect(ar, glowStroke);
                            stroke.StrokeWidth = 0.9f;
                            stroke.Color = Sk(a.OnColor);
                            canvas.DrawRect(ar, stroke);
                        }
                    }
                    ax += aw + 3.5f * scaleX;
                }

                if (!offBoxPath.IsEmpty)
                {
                    stroke.StrokeWidth = 0.9f;
                    stroke.Color = offPhosphor;
                    canvas.DrawPath(offBoxPath, stroke);
                }
                static void FlushAnnBoxBatch(SKCanvas c, SKPath p, SKPaint glSt, SKPaint st, Color onColor)
                {
                    if (p.IsEmpty) return;
                    var sc = new SKColor(onColor.R, onColor.G, onColor.B, onColor.A);
                    glSt.StrokeWidth = 0.9f;
                    glSt.Color = sc.WithAlpha((byte)(sc.Alpha * 0.55));
                    c.DrawPath(p, glSt);
                    st.StrokeWidth = 0.9f;
                    st.Color = sc;
                    c.DrawPath(p, st);
                }
                FlushAnnBoxBatch(canvas, annGlowCyan, glowStroke, stroke, VfdCyan);
                FlushAnnBoxBatch(canvas, annGlowAmber, glowStroke, stroke, VfdAmber);
                FlushAnnBoxBatch(canvas, annGlowRed, glowStroke, stroke, VfdRed);

                ax = padX;
                foreach (var a in annunciators)
                {
                    float tw = MeasureCachedAnnWidth(annFont, a.Label);
                    float aw = (a.Width > 0 ? (float)a.Width : (tw + (a.Boxed ? 10f : 4f))) * scaleX;
                    var ar = new SKRect(ax, ay, ax + aw, ay + ah);
                    SKColor col = a.Active ? Sk(a.OnColor) : offPhosphor;
                    float tx = ar.MidX - tw * 0.5f;
                    float ty = ar.MidY + 3.2f;
                    if (a.Active)
                        DrawAnnLabel(canvas, a.Label, tx, ty, annFont, glow, glowStroke, col.WithAlpha(130));
                    DrawAnnLabel(canvas, a.Label, tx, ty, annFont, fill, stroke, col);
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
                    var (bOff, bLow, bMid, bHigh) = GetBarBatchPaths();
                    for (int si = 0; si < segs; si++)
                    {
                        bool isPeak = b.PeakSegment >= 0 && si == b.PeakSegment;
                        bool lit = si < b.LitSegments || isPeak;
                        float sx = bx + si * (segW + segGap);
                        var sr = new SKRect(sx, barY, sx + segW, barY + barH);
                        if (!lit) bOff.AddRect(sr);
                        else if (si >= b.HighStart) bHigh.AddRect(sr);
                        else if (si >= b.MidStart) bMid.AddRect(sr);
                        else bLow.AddRect(sr);
                    }
                    FlushBarBatch(canvas, fill, glow, offPhosphor, bOff, bLow, bMid, bHigh,
                        Sk(b.LowColor), Sk(b.MidColor), Sk(b.HighColor), 150);

                    if (!string.IsNullOrEmpty(b.ScaleText))
                    {
                        fill.Color = scaleColor;
                        if (b.ScaleText.Contains('|'))
                        {
                            string[] ticks = GetCachedScaleTicks(b.ScaleText);
                            float barDrawW = segs * segW + (segs - 1) * segGap;
                            for (int ti = 0; ti < ticks.Length; ti++)
                            {
                                string tk = ticks[ti];
                                float tw = MeasureCachedAnnWidth(scaleFont, tk);
                                float frac = ticks.Length > 1 ? ti / (float)(ticks.Length - 1) : 0f;
                                float tx = bx + frac * (barDrawW - tw);
                                canvas.DrawText(tk, tx, scaleY, SKTextAlign.Left, scaleFont, fill);
                            }
                        }
                        else
                        {
                            canvas.DrawText(b.ScaleText, bx, scaleY, SKTextAlign.Left, scaleFont, fill);
                        }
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

    internal static int ComputeTelemetryLayout(
        float width,
        string syncText,
        string clockText,
        string polyText,
        string peakText,
        bool hasBudget,
        string ramText,
        string rasterText,
        string songTitle,
        string songAuthor,
        string songCopyright,
        out float availCenterW,
        out int headerMode)
    {
        // HeaderMode: 0 = none, 1 = inline (row 1), 2 = row 2 all 3 side-by-side, 3 = row 2 cycling with 3 etched boxes
        availCenterW = 0f;
        headerMode = 0;

        bool hasTitle = !string.IsNullOrWhiteSpace(songTitle);
        bool hasAuthor = !string.IsNullOrWhiteSpace(songAuthor);
        bool hasCopy = !string.IsNullOrWhiteSpace(songCopyright);
        if (!hasTitle && !hasAuthor && !hasCopy)
            return 28;

        const float rh = 28f;
        t_annFont ??= new SKFont(SharedTypeface, 8.4f);
        var annFont = t_annFont;
        annFont.Size = Math.Clamp(rh * 0.31f, 7.6f, 8.8f);

        float chH = Math.Clamp(rh - 12f, 9.5f, 13f);
        float chW = chH * 0.54f;
        const float gap = 2.6f;

        float rightEdge = width - 12f;
        if (hasBudget && width > 560f)
        {
            int rChars = Math.Max(12, string.IsNullOrEmpty(rasterText) ? 3 : rasterText.Length);
            int mChars = Math.Max(10, string.IsNullOrEmpty(ramText) ? 3 : ramText.Length);
            float rSegW = rChars * (chW + gap);
            float mSegW = mChars * (chW + gap);
            float rLblW = MeasureCachedAnnWidth(annFont, "RASTER");
            float mLblW = MeasureCachedAnnWidth(annFont, "SONG-RAM");
            rightEdge -= rSegW + rLblW + 6f + 10f + 10f + mSegW + mLblW + 6f + 10f;
        }
        if (width > 460f)
        {
            float fpsSegW = 3 * (chW + gap);
            float fpsLblW = MeasureCachedAnnWidth(annFont, "FPS");
            float neededFpsW = (hasBudget && width > 560f ? 10f : 0f) + fpsLblW + 6f + fpsSegW;
            if (rightEdge - neededFpsW > 260f)
                rightEdge -= neededFpsW + 16f;
        }

        float curX = 12f;
        float syncBw = MeasureCachedAnnWidth(annFont, "SYNC") + 9f;
        int sChars = Math.Max(8, string.IsNullOrEmpty(syncText) ? 7 : syncText.Length);
        curX += syncBw + 7f + sChars * (chW + gap) + 10f;

        float tLblW = MeasureCachedAnnWidth(annFont, "TEMPO");
        float tSegW = 7 * (chW + gap);
        if (curX + 10f + tLblW + 6f + tSegW < rightEdge)
            curX += 10f + tLblW + 6f + tSegW + 10f;

        if (curX + 90f < rightEdge)
        {
            int cChars = Math.Max(14, string.IsNullOrEmpty(clockText) ? 6 : clockText.Length);
            float cLblW = MeasureCachedAnnWidth(annFont, "CLOCK");
            float cand = curX + 10f + cLblW + 6f;
            if (cand + cChars * (chW + gap) < rightEdge)
                curX = cand + cChars * (chW + gap) + 10f;
        }
        if (curX + 75f < rightEdge)
        {
            float polyBw = MeasureCachedAnnWidth(annFont, "POLY") + 9f;
            string pTxt = string.IsNullOrEmpty(polyText) ? "0/3" : polyText;
            float cand = curX + 10f + polyBw + 7f;
            if (cand + pTxt.Length * (chW + gap) < rightEdge)
                curX = cand + pTxt.Length * (chW + gap) + 10f;
        }
        if (curX + 95f < rightEdge)
        {
            float clipBw = MeasureCachedAnnWidth(annFont, "CLIP") + 9f;
            float pkLblW = MeasureCachedAnnWidth(annFont, "PEAK");
            string pkTxt = string.IsNullOrEmpty(peakText) ? "-INF DB" : peakText;
            int pkChars = Math.Max(7, pkTxt.Length);
            float pkW = pkChars * (chW + gap);
            float cand = curX + 10f + clipBw + 7f + pkLblW + 6f;
            if (cand + pkW < rightEdge)
            {
                curX = cand + pkW + 8f;
                float barW = 10 * 4.5f + 9 * 1.8f;
                if (curX + barW < rightEdge)
                    curX += barW;
            }
        }

        availCenterW = rightEdge - curX - 24f;

        float neededAllW = ComputeMetadataHeaderWidth(annFont, songTitle, songAuthor, songCopyright, out _);

        if (neededAllW <= availCenterW)
        {
            headerMode = 1;
            return 28;
        }

        float row2FullW = Math.Max(0f, width - 24f);
        headerMode = neededAllW <= row2FullW ? 2 : 3;
        return 52;
    }

    internal const int MetadataTubeCols = 32;
    private const float MetadataDotPitch = 1.30f;
    private const float MetadataDotSize = 1.05f;
    private const float MetadataDotGap = 1.3f;
    private const float MetadataDotCharW = 5 * MetadataDotPitch + MetadataDotGap;

    internal static int ComputeMarqueeOffset(int textLength, int tubeCols, double elapsedSec)
    {
        if (textLength <= tubeCols || tubeCols <= 0 || elapsedSec <= 0.0 || !double.IsFinite(elapsedSec))
            return 0;
        int overflow = textLength - tubeCols;
        const double startPauseSec = 1.6;
        const double endPauseSec = 1.4;
        const double stepSec = 0.22;
        double midTravelSec = Math.Max(0, overflow - 1) * stepSec;
        double cycleSec = startPauseSec + midTravelSec + endPauseSec + midTravelSec;
        double t = elapsedSec % cycleSec;
        if (t < startPauseSec)
            return 0;
        t -= startPauseSec;
        if (t < midTravelSec)
            return Math.Clamp(1 + (int)(t / stepSec), 1, overflow - 1);
        t -= midTravelSec;
        if (t < endPauseSec)
            return overflow;
        t -= endPauseSec;
        return Math.Clamp((overflow - 1) - (int)(t / stepSec), 1, overflow - 1);
    }

    internal static string SliceMarqueeText(string text, int tubeCols, double elapsedSec)
    {
        if (string.IsNullOrEmpty(text) || tubeCols <= 0)
            return "";
        if (text.Length <= tubeCols)
            return text;
        int offset = ComputeMarqueeOffset(text.Length, tubeCols, elapsedSec);
        return text.Substring(offset, tubeCols);
    }

    private static float ComputeMetadataHeaderWidth(
        SKFont annFont,
        string? songTitle,
        string? songAuthor,
        string? songCopyright,
        out int nonEmptyCount)
    {
        float totalW = 0f;
        int count = 0;
        void AddField(string lbl, string? val)
        {
            if (string.IsNullOrWhiteSpace(val)) return;
            if (count > 0) totalW += 20f;
            totalW += MeasureCachedAnnWidth(annFont, lbl) + 6f + MetadataTubeCols * MetadataDotCharW;
            count++;
        }
        AddField("TITLE", songTitle);
        AddField("AUTHOR", songAuthor);
        AddField("COPY", songCopyright);
        nonEmptyCount = count;
        return totalW;
    }

    internal static int ComputeCycleTubeCols(float width)
    {
        t_annFont ??= new SKFont(SharedTypeface, 8.4f);
        var annFont = t_annFont;
        annFont.Size = Math.Clamp(26f * 0.31f, 7.6f, 8.8f);
        return ComputeCycleTubeCols(annFont, width);
    }

    private static int ComputeCycleTubeCols(SKFont annFont, float width)
    {
        float boxesW = MeasureCachedAnnWidth(annFont, "TITLE") + 8f + 4f
            + MeasureCachedAnnWidth(annFont, "AUTH") + 8f + 4f
            + MeasureCachedAnnWidth(annFont, "COPY") + 8f;
        float maxDispW = Math.Max(48f, width - 24f - boxesW - 20f);
        return Math.Clamp((int)(maxDispW / MetadataDotCharW), 6, MetadataTubeCols);
    }

    internal static void DrawTelemetryBar(
        SKCanvas canvas,
        SKRect rect,
        string syncText,
        int beatState,
        string clockText,
        string polyText,
        bool polyActive,
        string peakText,
        float peakNorm,
        bool isClip,
        int fps,
        string tempoText,
        bool tempoSpeedModified,
        bool hasBudget,
        string ramText,
        int ramStatus,
        string rasterText,
        int rasterStatus,
        Action<SKRect>? reportTempoRect,
        string songTitle,
        string songAuthor,
        string songCopyright,
        int cycleIndex,
        double scrollTimeSec)
    {
        float w = rect.Width, h = rect.Height;
        if (w < 80f || h < 16f) return;

        ComputeTelemetryLayout(
            w, syncText, clockText, polyText, peakText, hasBudget, ramText, rasterText,
            songTitle, songAuthor, songCopyright, out _, out int headerMode);
        bool twoRows = headerMode >= 2 && h >= 44f;
        float row1H = twoRows ? Math.Min(26f, h * 0.5f) : h;
        var row1Rect = new SKRect(rect.Left, rect.Top, rect.Right, rect.Top + row1H);
        float rh = row1Rect.Height;

        var (fill, stroke, glow, glowStroke, _, _) = GetThreadResources();
        t_annFont ??= new SKFont(SharedTypeface, 8.4f);
        var annFont = t_annFont;
        annFont.Size = Math.Clamp(rh * 0.31f, 7.6f, 8.8f);

        fill.Color = new SKColor(4, 9, 12, 255);
        canvas.DrawRect(rect, fill);
        stroke.StrokeWidth = 1f;
        stroke.Color = new SKColor(28, 52, 66, 255);
        canvas.DrawLine(rect.Left, rect.Bottom - 0.5f, rect.Right, rect.Bottom - 0.5f, stroke);
        if (twoRows)
        {
            stroke.Color = new SKColor(20, 40, 52, 220);
            canvas.DrawLine(rect.Left + 8f, row1Rect.Bottom, rect.Right - 8f, row1Rect.Bottom, stroke);
        }

        var offPhosphor = new SKColor(65, 98, 92, 74);
        var cyan = new SKColor(VfdCyan.R, VfdCyan.G, VfdCyan.B, 255);
        var amber = new SKColor(VfdAmber.R, VfdAmber.G, VfdAmber.B, 255);
        var red = new SKColor(VfdRed.R, VfdRed.G, VfdRed.B, 255);
        var iceBlue = new SKColor(159, 181, 214, 240);
        var labelCol = new SKColor(96, 146, 158, 220);

        float chH = Math.Clamp(rh - 12f, 9.5f, 13f);
        float chW = chH * 0.54f;
        float gap = 2.6f;
        float segY = row1Rect.MidY - chH * 0.5f;
        float boxH = Math.Clamp(rh - 10f, 12f, 15f);
        float boxY = row1Rect.MidY - boxH * 0.5f;
        float labelY = row1Rect.MidY + annFont.Size * 0.35f;

        void DrawBoxAt(float x, float bw, float bY, float bH, float lY, string lbl, bool on, SKColor onCol)
        {
            var r = new SKRect(x, bY, x + bw, bY + bH);
            var col = on ? onCol : offPhosphor;
            if (on)
            {
                glowStroke.StrokeWidth = 0.9f;
                glowStroke.Color = col.WithAlpha(120);
                canvas.DrawRect(r, glowStroke);
            }
            stroke.StrokeWidth = 0.85f;
            stroke.Color = col;
            canvas.DrawRect(r, stroke);

            float tw = MeasureCachedAnnWidth(annFont, lbl);
            float tx = r.MidX - tw * 0.5f;
            if (on)
            {
                glow.Color = col.WithAlpha(130);
                canvas.DrawText(lbl, tx, lY, SKTextAlign.Left, annFont, glow);
            }
            fill.Color = col;
            canvas.DrawText(lbl, tx, lY, SKTextAlign.Left, annFont, fill);
        }

        void DrawBox(float x, float bw, string lbl, bool on, SKColor onCol) =>
            DrawBoxAt(x, bw, boxY, boxH, labelY, lbl, on, onCol);

        void DrawSep(float x)
        {
            stroke.StrokeWidth = 0.8f;
            stroke.Color = new SKColor(28, 52, 66, 180);
            canvas.DrawLine(x, row1Rect.Top + 5f, x, row1Rect.Bottom - 5f, stroke);
        }

        // Right-aligned Telemetry: FPS + optional C64 Hardware Budget (RAM + RASTER)
        float rightEdge = rect.Right - 12f;
        if (hasBudget && w > 560f)
        {
            SKColor StatusCol(int st) => st switch { 2 => red, 1 => amber, _ => cyan };

            const int rasterSlotChars = 12;
            string rRaw = string.IsNullOrEmpty(rasterText) ? "---" : rasterText;
            int rChars = Math.Max(rasterSlotChars, rRaw.Length);
            string rStr = rRaw.Length < rChars ? rRaw.PadLeft(rChars) : rRaw;
            float rSegW = rChars * (chW + gap);
            float rX = rightEdge - rSegW;
            DrawBatched14Seg(canvas, rStr, rChars, rX, segY, chW, chH, gap, StatusCol(rasterStatus), offPhosphor);

            float rLblW = MeasureCachedAnnWidth(annFont, "RASTER");
            float rLblX = rX - rLblW - 6f;
            fill.Color = labelCol;
            canvas.DrawText("RASTER", rLblX, labelY, SKTextAlign.Left, annFont, fill);

            float sepX = rLblX - 10f;
            DrawSep(sepX);

            const int ramSlotChars = 10;
            string mRaw = string.IsNullOrEmpty(ramText) ? "---" : ramText;
            int mChars = Math.Max(ramSlotChars, mRaw.Length);
            string mStr = mRaw.Length < mChars ? mRaw.PadLeft(mChars) : mRaw;
            float mSegW = mChars * (chW + gap);
            float mX = sepX - 10f - mSegW;
            DrawBatched14Seg(canvas, mStr, mChars, mX, segY, chW, chH, gap, StatusCol(ramStatus), offPhosphor);

            float mLblW = MeasureCachedAnnWidth(annFont, "SONG-RAM");
            float mLblX = mX - mLblW - 6f;
            fill.Color = labelCol;
            canvas.DrawText("SONG-RAM", mLblX, labelY, SKTextAlign.Left, annFont, fill);

            rightEdge = mLblX - 10f;
        }

        if (w > 460f)
        {
            const int fpsSlotChars = 3;
            string fpsTxt = fps > 0
                ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Math.Clamp(fps, 1, 999),3}")
                : " --";
            float fpsSegW = fpsSlotChars * (chW + gap);
            float fpsLblW = MeasureCachedAnnWidth(annFont, "FPS");
            float neededFpsW = (hasBudget && w > 560f ? 10f : 0f) + fpsLblW + 6f + fpsSegW;
            if (rightEdge - neededFpsW > rect.Left + 260f)
            {
                if (hasBudget && w > 560f)
                {
                    DrawSep(rightEdge);
                    rightEdge -= 10f;
                }
                float fpsX = rightEdge - fpsSegW;
                SKColor fpsCol = fps >= 50 || fps == 0 ? cyan : (fps >= 30 ? amber : red);
                DrawBatched14Seg(canvas, fpsTxt, fpsSlotChars, fpsX, segY, chW, chH, gap, fpsCol, offPhosphor);
                float fpsLblX = fpsX - fpsLblW - 6f;
                fill.Color = labelCol;
                canvas.DrawText("FPS", fpsLblX, labelY, SKTextAlign.Left, annFont, fill);
                rightEdge = fpsLblX - 16f;
            }
        }

        // Left-aligned musical & hardware readouts: SYNC, TEMPO, CLOCK, POLY, PEAK + VFD Bargraph
        float curX = rect.Left + 12f;

        // 1. SYNC (fixed min 8-char slot)
        const int syncSlotChars = 8;
        float syncBw = MeasureCachedAnnWidth(annFont, "SYNC") + 9f;
        SKColor syncCol = beatState == 2 ? amber : cyan;
        DrawBox(curX, syncBw, "SYNC", beatState > 0, syncCol);
        curX += syncBw + 7f;
        string sRaw = string.IsNullOrEmpty(syncText) ? "00:00.0" : syncText;
        int sChars = Math.Max(syncSlotChars, sRaw.Length);
        string sTxt = sRaw.Length < sChars ? sRaw.PadLeft(sChars) : sRaw;
        DrawBatched14Seg(canvas, sTxt, sChars, curX, segY, chW, chH, gap, cyan, offPhosphor);
        curX += sChars * (chW + gap) + 10f;

        // 2. Live Tempo (BPM / Raw Ticks), fixed 7-char 14-seg slot so width stays constant (<100 vs >=100)
        const int tempoSlotChars = 7;
        string tRaw = string.IsNullOrEmpty(tempoText) ? "--- BPM" : tempoText;
        string tTxt = tRaw.Length < tempoSlotChars ? tRaw.PadLeft(tempoSlotChars) : tRaw[..tempoSlotChars];
        float tLblW = MeasureCachedAnnWidth(annFont, "TEMPO");
        float tSegW = tempoSlotChars * (chW + gap);
        var tempoHitRect = SKRect.Empty;
        if (curX + 10f + tLblW + 6f + tSegW < rightEdge)
        {
            DrawSep(curX);
            curX += 10f;
            float hitLeft = curX - 4f;
            fill.Color = labelCol;
            canvas.DrawText("TEMPO", curX, labelY, SKTextAlign.Left, annFont, fill);
            curX += tLblW + 6f;
            SKColor tempoCol = tempoSpeedModified ? amber : cyan;
            DrawBatched14Seg(canvas, tTxt, tempoSlotChars, curX, segY, chW, chH, gap, tempoCol, offPhosphor);
            curX += tSegW;
            tempoHitRect = new SKRect(hitLeft, row1Rect.Top, curX + 4f, row1Rect.Bottom);
            curX += 10f;
        }
        reportTempoRect?.Invoke(tempoHitRect);

        if (curX + 90f < rightEdge)
        {
            // 3. CLOCK (fixed min 14-char slot so 1X vs 4X never shifts POLY/PEAK)
            const int clockSlotChars = 14;
            string cRaw = string.IsNullOrEmpty(clockText) ? "PAL 1X" : clockText;
            int cChars = Math.Max(clockSlotChars, cRaw.Length);
            string cTxt = cRaw.Length < cChars ? cRaw.PadRight(cChars) : cRaw;
            float cLblW = MeasureCachedAnnWidth(annFont, "CLOCK");
            float cCand = curX + 10f + cLblW + 6f;
            if (cCand + cChars * (chW + gap) < rightEdge)
            {
                DrawSep(curX);
                curX += 10f;
                fill.Color = labelCol;
                canvas.DrawText("CLOCK", curX, labelY, SKTextAlign.Left, annFont, fill);
                curX = cCand;
                DrawBatched14Seg(canvas, cTxt, cChars, curX, segY, chW, chH, gap, new SKColor(159, 181, 214, 240), offPhosphor);
                curX += cChars * (chW + gap) + 10f;
            }
        }

        if (curX + 75f < rightEdge)
        {
            // 4. POLY
            float polyBw = MeasureCachedAnnWidth(annFont, "POLY") + 9f;
            string pTxt = string.IsNullOrEmpty(polyText) ? "0/3" : polyText;
            float pCand = curX + 10f + polyBw + 7f;
            if (pCand + pTxt.Length * (chW + gap) < rightEdge)
            {
                DrawSep(curX);
                curX += 10f;
                DrawBox(curX, polyBw, "POLY", polyActive, cyan);
                curX = pCand;
                DrawBatched14Seg(canvas, pTxt, pTxt.Length, curX, segY, chW, chH, gap, cyan, offPhosphor);
                curX += pTxt.Length * (chW + gap) + 10f;
            }
        }

        if (curX + 95f < rightEdge)
        {
            // 5. CLIP + PEAK + compact 10-seg VFD Peak Bargraph
            float clipBw = MeasureCachedAnnWidth(annFont, "CLIP") + 9f;
            float pkLblW = MeasureCachedAnnWidth(annFont, "PEAK");
            string pkTxt = string.IsNullOrEmpty(peakText) ? "-INF DB" : peakText;
            const int pkSlotChars = 7;
            string pkPadded = pkTxt.Length < pkSlotChars ? pkTxt.PadLeft(pkSlotChars) : pkTxt;
            float pkW = pkPadded.Length * (chW + gap);
            float pkCand = curX + 10f + clipBw + 7f + pkLblW + 6f;
            if (pkCand + pkW < rightEdge)
            {
                DrawSep(curX);
                curX += 10f;
                DrawBox(curX, clipBw, "CLIP", isClip, red);
                curX += clipBw + 7f;
                fill.Color = labelCol;
                canvas.DrawText("PEAK", curX, labelY, SKTextAlign.Left, annFont, fill);
                curX = pkCand;
                DrawBatched14Seg(canvas, pkPadded, pkPadded.Length, curX, segY, chW, chH, gap, isClip ? red : amber, offPhosphor);
                curX += pkW + 8f;

                const int segs = 10;
                const float segW = 4.5f, segGap = 1.8f;
                float barW = segs * segW + (segs - 1) * segGap;
                if (curX + barW < rightEdge)
                {
                    float barH = Math.Clamp(rh - 14f, 6f, 9f);
                    float barY = row1Rect.MidY - barH * 0.5f;
                    int lit = (int)Math.Round(Math.Clamp(peakNorm, 0f, 1f) * segs);
                    var (bOff, bCyan, bAmber, bRed) = GetBarBatchPaths();
                    for (int si = 0; si < segs; si++)
                    {
                        var sr = new SKRect(curX + si * (segW + segGap), barY, curX + si * (segW + segGap) + segW, barY + barH);
                        if (si >= lit) bOff.AddRect(sr);
                        else if (si >= 8) bRed.AddRect(sr);
                        else if (si >= 6) bAmber.AddRect(sr);
                        else bCyan.AddRect(sr);
                    }
                    FlushBarBatch(canvas, fill, glow, offPhosphor, bOff, bCyan, bAmber, bRed, cyan, amber, red, 140);
                    curX += barW;
                }
            }
        }

        // Centered Song Header Displays (Title / Author / Copyright)
        if (headerMode > 0)
        {
            Span<(string Label, string BoxLbl, string Text, SKColor Col)> fields =
            [
                ("TITLE", "TITLE", songTitle?.Trim() ?? "", cyan),
                ("AUTHOR", "AUTH", songAuthor?.Trim() ?? "", amber),
                ("COPY", "COPY", songCopyright?.Trim() ?? "", iceBlue),
            ];
            const float dotPitch = MetadataDotPitch, dotSize = MetadataDotSize, dotGap = MetadataDotGap;
            const float dotCharW = MetadataDotCharW;
            const float dotH = 7 * dotPitch;

            bool drewMultiTube = false;
            if (headerMode is 1 or 2)
            {
                var targetRow = headerMode == 1 ? row1Rect : new SKRect(rect.Left, row1Rect.Bottom, rect.Right, rect.Bottom);
                float availW = headerMode == 1 ? (rightEdge - curX - 24f) : (w - 24f);
                float totalW = ComputeMetadataHeaderWidth(annFont, fields[0].Text, fields[1].Text, fields[2].Text, out int nonEmpty);

                if (nonEmpty > 0 && totalW <= availW)
                {
                    drewMultiTube = true;
                    float startZone = headerMode == 1 ? curX + 12f : rect.Left + 12f;
                    float hx = startZone + Math.Max(0f, (availW - totalW) * 0.5f);
                    float hLblY = targetRow.MidY + annFont.Size * 0.35f;
                    float hDotY = targetRow.MidY - dotH * 0.5f;
                    bool first = true;
                    for (int i = 0; i < 3; i++)
                    {
                        var (lbl, _, txt, col) = fields[i];
                        if (string.IsNullOrEmpty(txt)) continue;
                        if (!first)
                        {
                            hx += 10f;
                            stroke.StrokeWidth = 0.8f;
                            stroke.Color = new SKColor(28, 52, 66, 180);
                            canvas.DrawLine(hx, targetRow.Top + 5f, hx, targetRow.Bottom - 5f, stroke);
                            hx += 10f;
                        }
                        first = false;
                        fill.Color = labelCol;
                        canvas.DrawText(lbl, hx, hLblY, SKTextAlign.Left, annFont, fill);
                        hx += MeasureCachedAnnWidth(annFont, lbl) + 6f;
                        string shown = SliceMarqueeText(txt, MetadataTubeCols, scrollTimeSec);
                        DrawBatchedDotMatrix(canvas, shown, hx, hDotY, dotPitch, dotSize, dotGap, MetadataTubeCols, col, offPhosphor, useBlur: false);
                        hx += MetadataTubeCols * dotCharW;
                    }
                }
            }
            if (!drewMultiTube && twoRows)
            {
                var row2Rect = new SKRect(rect.Left, row1Rect.Bottom, rect.Right, rect.Bottom);
                int[] activeIndices = new int[3];
                int activeCount = 0;
                for (int i = 0; i < 3; i++)
                {
                    if (!string.IsNullOrEmpty(fields[i].Text))
                        activeIndices[activeCount++] = i;
                }
                if (activeCount > 0)
                {
                    int activeIdx = activeIndices[Math.Abs(cycleIndex) % activeCount];
                    float r2BoxH = Math.Clamp(row2Rect.Height - 10f, 12f, 15f);
                    float r2BoxY = row2Rect.MidY - r2BoxH * 0.5f;
                    float r2LblY = row2Rect.MidY + annFont.Size * 0.35f;
                    float r2DotY = row2Rect.MidY - dotH * 0.5f;

                    float boxesW = 0f;
                    for (int i = 0; i < 3; i++)
                        boxesW += MeasureCachedAnnWidth(annFont, fields[i].BoxLbl) + 8f + (i < 2 ? 4f : 0f);

                    int cols = ComputeCycleTubeCols(annFont, w);
                    string activeTxt = fields[activeIdx].Text;
                    float totalW = boxesW + 16f + cols * dotCharW;
                    float hx = rect.Left + Math.Max(12f, (w - totalW) * 0.5f);

                    for (int i = 0; i < 3; i++)
                    {
                        float bw = MeasureCachedAnnWidth(annFont, fields[i].BoxLbl) + 8f;
                        DrawBoxAt(hx, bw, r2BoxY, r2BoxH, r2LblY, fields[i].BoxLbl, i == activeIdx, fields[i].Col);
                        hx += bw + 4f;
                    }
                    hx += 4f;
                    stroke.StrokeWidth = 0.8f;
                    stroke.Color = new SKColor(28, 52, 66, 180);
                    canvas.DrawLine(hx, row2Rect.Top + 5f, hx, row2Rect.Bottom - 5f, stroke);
                    hx += 8f;

                    string shown = SliceMarqueeText(activeTxt, cols, scrollTimeSec);
                    DrawBatchedDotMatrix(canvas, shown, hx, r2DotY, dotPitch, dotSize, dotGap, cols, fields[activeIdx].Col, offPhosphor, useBlur: false);
                }
            }
        }

        // Subtle VFD heater filament wire across each tube row
        stroke.StrokeWidth = 0.6f;
        stroke.Color = new SKColor(170, 95, 55, 38);
        canvas.DrawLine(row1Rect.Left + 2f, row1Rect.MidY, row1Rect.Right - 2f, row1Rect.MidY, stroke);
        if (twoRows)
            canvas.DrawLine(rect.Left + 2f, row1Rect.Bottom + (rect.Bottom - row1Rect.Bottom) * 0.5f, rect.Right - 2f, row1Rect.Bottom + (rect.Bottom - row1Rect.Bottom) * 0.5f, stroke);
    }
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
            RenderSkia(lease.SkCanvas);
        }

        internal void RenderSkia(SKCanvas canvas)
        {

            float w = (float)bounds.Width, h = (float)bounds.Height;
            var (fill, wire, _, _, _, _) = VfdDisplayControl.GetThreadResources();
            fill.Color = new SKColor(4, 9, 12, 255);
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

            wire.StrokeWidth = 0.65f;
            wire.Color = new SKColor(170, 95, 55, 42);
            canvas.DrawLine(2f, h * 0.5f, w - 2f, h * 0.5f, wire);
        }
    }
}

/// <summary>Full-width single-row VFD telemetry tube for ScopeStageView when VFD mode is active.</summary>
public sealed class VfdTelemetryBarControl : Control
{
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private readonly object _hitLock = new();
    private readonly Action<SKRect> _reportTempoRect;
    private Rect _tempoHitRect;
    private bool _tempoHovered;

    public event Action? TempoClicked;
    public event Action<bool>? TempoHoverChanged;

    private string _syncText = "00:00.0";
    private int _beatState;
    private string _clockText = "PAL 1X";
    private string _polyText = "0/3";
    private bool _polyActive;
    private string _peakText = "-INF DB";
    private float _peakNorm;
    private bool _isClip;
    private int _fps;
    private string _tempoText = "--- BPM";
    private bool _tempoSpeedModified;
    private bool _hasBudget;
    private string _ramText = "";
    private int _ramStatus;
    private string _rasterText = "";
    private int _rasterStatus;
    private string _songTitle = "";
    private string _songAuthor = "";
    private string _songCopyright = "";
    private int _cycleIndex;
    private readonly System.Diagnostics.Stopwatch _marqueeClock = System.Diagnostics.Stopwatch.StartNew();
    private double _scrollTimeSec;
    private (int O0, int O1, int O2) _lastMarqueeOffsets;
    private Avalonia.Threading.DispatcherTimer? _cycleTimer;
    private bool _needsCycleTimer;
    private int _lastMeasuredHeight = 28;
    private int _lastHeaderMode;

    static VfdTelemetryBarControl()
    {
        ClipToBoundsProperty.OverrideDefaultValue<VfdTelemetryBarControl>(true);
    }

    public VfdTelemetryBarControl()
    {
        _reportTempoRect = r =>
        {
            lock (_hitLock)
                _tempoHitRect = r.IsEmpty ? default : new Rect(r.Left, r.Top, r.Width, r.Height);
        };
    }

    private bool IsPointOverTempo(Point p)
    {
        lock (_hitLock)
            return _tempoHitRect.Width > 0 && _tempoHitRect.Contains(p);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        bool over = IsPointOverTempo(e.GetPosition(this));
        if (over != _tempoHovered)
        {
            _tempoHovered = over;
            Cursor = over ? HandCursor : Cursor.Default;
            TempoHoverChanged?.Invoke(over);
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_tempoHovered)
        {
            _tempoHovered = false;
            Cursor = Cursor.Default;
            TempoHoverChanged?.Invoke(false);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && IsPointOverTempo(e.GetPosition(this)))
        {
            e.Handled = true;
            TempoClicked?.Invoke();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SyncCycleTimer(_needsCycleTimer);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        StopCycleTimer();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty)
            SyncCycleTimer(_needsCycleTimer);
    }

    private void SyncCycleTimer(bool active)
    {
        _needsCycleTimer = active;
        if (active && IsVisible && VisualRoot is not null)
        {
            if (_cycleTimer is null)
            {
                _cycleTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
                _cycleTimer.Tick += (_, _) =>
                {
                    if (!_needsCycleTimer || !IsVisible) return;
                    _cycleIndex = (_cycleIndex + 1) % 6;
                    _scrollTimeSec = _marqueeClock.Elapsed.TotalSeconds;
                    InvalidateVisual();
                };
            }
            if (!_cycleTimer.IsEnabled)
                _cycleTimer.Start();
        }
        else
        {
            StopCycleTimer();
        }
    }

    private void StopCycleTimer()
    {
        if (_cycleTimer is { IsEnabled: true })
            _cycleTimer.Stop();
    }

    public void UpdateTelemetry(
        string syncText,
        int beatState,
        string clockText,
        string polyText,
        bool polyActive,
        string peakText,
        float peakNorm,
        bool isClip,
        int fps,
        string tempoText,
        bool tempoSpeedModified,
        bool hasBudget,
        string ramText,
        int ramStatus,
        string rasterText,
        int rasterStatus,
        string songTitle,
        string songAuthor,
        string songCopyright,
        double? offlineTimeSec = null)
    {
        int newPeakLit = (int)Math.Round(Math.Clamp(peakNorm, 0f, 1f) * 10);
        int oldPeakLit = (int)Math.Round(Math.Clamp(_peakNorm, 0f, 1f) * 10);
        bool metaChanged = !string.Equals(_songTitle, songTitle, StringComparison.Ordinal)
            || !string.Equals(_songAuthor, songAuthor, StringComparison.Ordinal)
            || !string.Equals(_songCopyright, songCopyright, StringComparison.Ordinal);

        if (metaChanged)
            _marqueeClock.Restart();

        double scrollSec = offlineTimeSec ?? _marqueeClock.Elapsed.TotalSeconds;
        int effCols = VfdDisplayControl.MetadataTubeCols;
        if (_lastHeaderMode == 3)
        {
            float refWidth = Bounds.Width > 80 ? (float)Bounds.Width : 1200f;
            effCols = VfdDisplayControl.ComputeCycleTubeCols(refWidth);
        }
        var marqueeOffsets = (
            VfdDisplayControl.ComputeMarqueeOffset(songTitle.Trim().Length, effCols, scrollSec),
            VfdDisplayControl.ComputeMarqueeOffset(songAuthor.Trim().Length, effCols, scrollSec),
            VfdDisplayControl.ComputeMarqueeOffset(songCopyright.Trim().Length, effCols, scrollSec));
        bool marqueeChanged = marqueeOffsets != _lastMarqueeOffsets;

        if (!metaChanged
            && !marqueeChanged
            && _beatState == beatState
            && _polyActive == polyActive
            && _isClip == isClip
            && _fps == fps
            && _tempoSpeedModified == tempoSpeedModified
            && _hasBudget == hasBudget
            && _ramStatus == ramStatus
            && _rasterStatus == rasterStatus
            && oldPeakLit == newPeakLit
            && string.Equals(_syncText, syncText, StringComparison.Ordinal)
            && string.Equals(_clockText, clockText, StringComparison.Ordinal)
            && string.Equals(_polyText, polyText, StringComparison.Ordinal)
            && string.Equals(_peakText, peakText, StringComparison.Ordinal)
            && string.Equals(_tempoText, tempoText, StringComparison.Ordinal)
            && string.Equals(_ramText, ramText, StringComparison.Ordinal)
            && string.Equals(_rasterText, rasterText, StringComparison.Ordinal))
        {
            return;
        }

        _syncText = syncText;
        _beatState = beatState;
        _clockText = clockText;
        _polyText = polyText;
        _polyActive = polyActive;
        _peakText = peakText;
        _peakNorm = peakNorm;
        _isClip = isClip;
        _fps = fps;
        _tempoText = tempoText;
        _tempoSpeedModified = tempoSpeedModified;
        _hasBudget = hasBudget;
        _ramText = ramText;
        _ramStatus = ramStatus;
        _rasterText = rasterText;
        _rasterStatus = rasterStatus;
        _scrollTimeSec = scrollSec;
        _lastMarqueeOffsets = marqueeOffsets;
        if (metaChanged)
        {
            _songTitle = songTitle;
            _songAuthor = songAuthor;
            _songCopyright = songCopyright;
            _cycleIndex = 0;
        }

        float refW = Bounds.Width > 80 ? (float)Bounds.Width : 1200f;
        int nextH = VfdDisplayControl.ComputeTelemetryLayout(
            refW, _syncText, _clockText, _polyText, _peakText, _hasBudget, _ramText, _rasterText,
            _songTitle, _songAuthor, _songCopyright, out _, out int nextMode);
        if (nextH != _lastMeasuredHeight || nextMode != _lastHeaderMode)
            InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        float w = double.IsFinite(availableSize.Width) && availableSize.Width > 0 ? (float)availableSize.Width : 1200f;
        int h = VfdDisplayControl.ComputeTelemetryLayout(
            w, _syncText, _clockText, _polyText, _peakText, _hasBudget, _ramText, _rasterText,
            _songTitle, _songAuthor, _songCopyright, out _, out int headerMode);
        _lastMeasuredHeight = h;
        _lastHeaderMode = headerMode;
        SyncCycleTimer(headerMode == 3);
        return new Size(Math.Min(600, w), h);
    }

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width < 80 || Bounds.Height < 16) return;
        context.Custom(new DrawOp(
            new Rect(0, 0, Bounds.Width, Bounds.Height),
            _syncText, _beatState, _clockText, _polyText, _polyActive,
            _peakText, _peakNorm, _isClip, _fps, _tempoText, _tempoSpeedModified, _hasBudget,
            _ramText, _ramStatus, _rasterText, _rasterStatus, _reportTempoRect,
            _songTitle, _songAuthor, _songCopyright, _cycleIndex, _scrollTimeSec));
    }

    private sealed class DrawOp(
        Rect bounds,
        string syncText,
        int beatState,
        string clockText,
        string polyText,
        bool polyActive,
        string peakText,
        float peakNorm,
        bool isClip,
        int fps,
        string tempoText,
        bool tempoSpeedModified,
        bool hasBudget,
        string ramText,
        int ramStatus,
        string rasterText,
        int rasterStatus,
        Action<SKRect> reportTempoRect,
        string songTitle,
        string songAuthor,
        string songCopyright,
        int cycleIndex,
        double scrollTimeSec) : ICustomDrawOperation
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
            VfdDisplayControl.DrawTelemetryBar(
                lease.SkCanvas,
                new SKRect(0, 0, (float)bounds.Width, (float)bounds.Height),
                syncText, beatState, clockText, polyText, polyActive,
                peakText, peakNorm, isClip, fps, tempoText, tempoSpeedModified, hasBudget,
                ramText, ramStatus, rasterText, rasterStatus, reportTempoRect,
                songTitle, songAuthor, songCopyright, cycleIndex, scrollTimeSec);
        }
    }
}

/// <summary>Fixed-width formatted hardware register data for one SID voice inside the $D400 stage panel.</summary>
public readonly record struct VfdRegVoiceData(
    string Prefix,
    string FreqHex,
    string PwHex,
    string CtrlHex,
    string Wave7,
    bool Valid,
    bool GateOn,
    bool HasWave,
    byte CtrlByte = 0);

/// <summary>Fixed-width 5-column hardware register snapshot for one SID chip row (Chip/Addr | V1 | V2 | V3 | FLT).</summary>
public readonly record struct VfdRegChipData(
    string ChipLabel,
    string Addr,
    bool Valid,
    VfdRegVoiceData V1,
    VfdRegVoiceData V2,
    VfdRegVoiceData V3,
    string CutHex,
    string ResHex,
    string Routing7,
    string Mode5,
    string VolHex,
    bool HasRouting,
    bool HasMode,
    bool FilterActive,
    byte ResFiltByte = 0,
    byte ModeVolByte = 0);

/// <summary>14-segment VFD register telemetry tube ($D400–$D418) with 5 fixed columns for 1–3 SID chips.</summary>
public sealed class VfdRegsPanelControl : Control
{
    private readonly VfdRegChipData[] _rows = new VfdRegChipData[3];
    private int _chipCount = 1;
    private int _lastMeasuredHeight;

    static VfdRegsPanelControl()
    {
        ClipToBoundsProperty.OverrideDefaultValue<VfdRegsPanelControl>(true);
    }

    public static VfdRegChipData FormatChipData(int chipIndex, string? sid2Address, ReadOnlySpan<byte> regs, bool valid)
    {
        string chipLabel = chipIndex switch { 0 => "S1", 1 => "S2", _ => "S3" };
        string rawAddr = chipIndex switch
        {
            0 => "$D400",
            1 => VoiceScopeStrip.FormatSidAddress(sid2Address, "$D420"),
            _ => "$D440",
        };
        string addr = rawAddr.Length == 5 ? rawAddr : rawAddr.PadRight(5)[..5];

        if (!valid || regs.Length < 25)
        {
            return new VfdRegChipData(
                chipLabel,
                addr,
                Valid: false,
                FormatUnavailableVoice("V1"),
                FormatUnavailableVoice("V2"),
                FormatUnavailableVoice("V3"),
                CutHex: "$--",
                ResHex: "-",
                Routing7: "(-----)",
                Mode5: "--   ",
                VolHex: "-",
                HasRouting: false,
                HasMode: false,
                FilterActive: false);
        }

        byte cutHi = regs[22];
        byte resFilt = regs[23];
        byte res = (byte)((resFilt >> 4) & 0x0F);
        byte modeVol = regs[24];
        byte vol = (byte)(modeVol & 0x0F);
        bool hasRouting = (resFilt & 0x0F) != 0;
        bool hasMode = (modeVol & 0x70) != 0;

        return new VfdRegChipData(
            chipLabel,
            addr,
            Valid: true,
            FormatVoice(regs, 0, "V1"),
            FormatVoice(regs, 1, "V2"),
            FormatVoice(regs, 2, "V3"),
            CutHex: $"${cutHi:X2}",
            ResHex: $"{res:X1}",
            Routing7: FormatRouting7(resFilt),
            Mode5: FormatMode5(modeVol),
            VolHex: $"{vol:X1}",
            HasRouting: hasRouting,
            HasMode: hasMode,
            FilterActive: hasRouting && hasMode,
            ResFiltByte: resFilt,
            ModeVolByte: modeVol);
    }

    private static VfdRegVoiceData FormatUnavailableVoice(string prefix) =>
        new(prefix, "$----", "$---", "$--", "---    ", Valid: false, GateOn: false, HasWave: false);

    private static VfdRegVoiceData FormatVoice(ReadOnlySpan<byte> regs, int v, string prefix)
    {
        int o = v * 7;
        ushort freq = (ushort)(regs[o] | (regs[o + 1] << 8));
        ushort pw = (ushort)((regs[o + 2] | (regs[o + 3] << 8)) & 0x0FFF);
        byte ctrl = regs[o + 4];
        return new VfdRegVoiceData(
            prefix,
            $"${freq:X4}",
            $"${pw:X3}",
            $"${ctrl:X2}",
            FormatWave7(ctrl),
            Valid: true,
            GateOn: (ctrl & 0x01) != 0,
            HasWave: (ctrl & 0xF0) != 0,
            CtrlByte: ctrl);
    }

    private static string FormatWave7(byte ctrl) => ((ctrl >> 4) & 0x0F) switch
    {
        0x00 => (ctrl & 0x08) != 0 ? "TEST   " : ((ctrl & 0x01) != 0 ? "GATE   " : "---    "),
        0x01 => "TRI    ",
        0x02 => "SAW    ",
        0x03 => "TRI+SAW",
        0x04 => "PUL    ",
        0x05 => "TRI+PUL",
        0x06 => "SAW+PUL",
        0x07 => "T+S+P  ",
        0x08 => "NOI    ",
        0x09 => "TRI+NOI",
        0x0A => "SAW+NOI",
        0x0B => "T+S+N  ",
        0x0C => "PUL+NOI",
        0x0D => "T+P+N  ",
        0x0E => "S+P+N  ",
        _ => "T+S+P+N",
    };

    private static string FormatRouting7(byte resFilt) => (resFilt & 0x0F) switch
    {
        0x00 => "(OFF  )",
        0x01 => "(V1   )",
        0x02 => "(V2   )",
        0x03 => "(V1+V2)",
        0x04 => "(V3   )",
        0x05 => "(V1+V3)",
        0x06 => "(V2+V3)",
        0x07 => "(1+2+3)",
        0x08 => "(EXT  )",
        0x09 => "(V1+EX)",
        0x0A => "(V2+EX)",
        0x0B => "(1+2+E)",
        0x0C => "(V3+EX)",
        0x0D => "(1+3+E)",
        0x0E => "(2+3+E)",
        _ => "(123+E)",
    };

    private static string FormatMode5(byte modeVol) => ((modeVol >> 4) & 0x0F) switch
    {
        0x00 => "--   ",
        0x01 => "LP   ",
        0x02 => "BP   ",
        0x03 => "LP+BP",
        0x04 => "HP   ",
        0x05 => "LP+HP",
        0x06 => "BP+HP",
        0x07 => "L+B+H",
        0x08 => "3OFF ",
        0x09 => "LP+3O",
        0x0A => "BP+3O",
        0x0B => "LB+3O",
        0x0C => "HP+3O",
        0x0D => "LH+3O",
        0x0E => "BH+3O",
        _ => "LBH3O",
    };

    public void UpdateRegisters(int chipCount, ReadOnlySpan<VfdRegChipData> rows)
    {
        int nextCount = Math.Clamp(chipCount, 1, 3);
        bool countChanged = nextCount != _chipCount;
        bool changed = countChanged;
        for (int i = 0; i < nextCount; i++)
        {
            var next = i < rows.Length ? rows[i] : default;
            if (_rows[i] != next)
            {
                _rows[i] = next;
                changed = true;
            }
        }
        _chipCount = nextCount;
        if (!changed)
            return;

        float refW = Bounds.Width > 80 ? (float)Bounds.Width : 1200f;
        int nextH = VfdDisplayControl.ComputeRegsPanelLayout(refW, _chipCount, out _);
        if (countChanged || nextH != _lastMeasuredHeight)
            InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        float w = double.IsFinite(availableSize.Width) && availableSize.Width > 0 ? (float)availableSize.Width : 1200f;
        int h = VfdDisplayControl.ComputeRegsPanelLayout(w, _chipCount, out _);
        _lastMeasuredHeight = h;
        return new Size(Math.Min(600, w), h);
    }

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width < 80 || Bounds.Height < 16) return;
        context.Custom(new DrawOp(
            new Rect(0, 0, Bounds.Width, Bounds.Height),
            _chipCount, _rows[0], _rows[1], _rows[2]));
    }

    private sealed class DrawOp(
        Rect bounds,
        int chipCount,
        VfdRegChipData r0,
        VfdRegChipData r1,
        VfdRegChipData r2) : ICustomDrawOperation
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
            VfdDisplayControl.DrawRegsPanel(
                lease.SkCanvas,
                new SKRect(0, 0, (float)bounds.Width, (float)bounds.Height),
                chipCount, in r0, in r1, in r2);
        }
    }
}
