using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;
using SkiaSharp;
using static ChipForge.Gui.Controls.VfdDisplayControl;

namespace ChipForge.Gui.Controls;

/// <summary>Shared Skia VFD rendering primitives, font glyphs, and thread-local caches.</summary>
internal static class VfdPrimitives
{
    internal static SKColor Sk(Color c, double alpha = 1.0) =>
        new(c.R, c.G, c.B, (byte)Math.Clamp(c.A * alpha, 0, 255));

    internal static SKFont GetSharedAnnFont(float size)
    {
        var f = t_annFont ??= new SKFont(SharedTypeface, size);
        f.Size = size;
        return f;
    }

    internal static SKFont GetSharedScaleFont(float size)
    {
        var f = t_scaleFont ??= new SKFont(SharedTypeface, size);
        f.Size = size;
        return f;
    }

    internal static (SKPath Off, SKPath Cyan, SKPath Amber) GetRegBoxPaths()
    {
        var off = t_regOffBoxPath ??= new SKPath();
        var cyan = t_regCyanBoxPath ??= new SKPath();
        var amber = t_regAmberBoxPath ??= new SKPath();
        off.Rewind();
        cyan.Rewind();
        amber.Rewind();
        return (off, cyan, amber);
    }

    internal static SKRoundRect GetRegsClipRRect() => t_regsClipRRect ??= new SKRoundRect();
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

    internal static void DrawBatched14Seg(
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

    internal static readonly SKTypeface SharedTypeface = SKTypeface.FromFamilyName("Consolas", SKFontStyle.Bold);
    internal static readonly SKMaskFilter SharedBloom = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 2.8f);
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

    internal static (SKPath Off, SKPath Cyan, SKPath Amber, SKPath Red) GetBarBatchPaths()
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

    internal static void FlushBarBatch(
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

    internal static string[] GetCachedScaleTicks(string scaleText)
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

    internal static float MeasureCachedAnnWidth(SKFont font, string label)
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

    internal static void DrawAnnLabel(SKCanvas canvas, string label, float x, float baselineY, SKFont font, SKPaint textPaint, SKPaint arrowStroke, SKColor col)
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

    internal static void DrawBatchedDotMatrix(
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

    internal static SKImage? GetTubeOverlayImage(int w, int h)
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

        internal static readonly Dictionary<char, byte[]> Font5x7 = new()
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
}