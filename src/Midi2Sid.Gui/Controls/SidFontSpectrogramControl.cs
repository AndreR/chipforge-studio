using System;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Midi2Sid.Core.SidFont;
using SkiaSharp;

namespace Midi2Sid.Gui.Controls;

/// <summary>
/// Renders a 4-panel visual diagnostic comparison for a <c>.sidfont</c> cell:
/// (1) SF2 Reference ERB Spectrogram from <c>visuals.bin</c>,
/// (2) Live SID ERB Spectrogram,
/// (3) <c>RdBu_r</c> Difference Spectrogram (SID − SF2),
/// (4) 64-point RMS Envelope Overlay (SF2 cyan vs. SID amber).
/// </summary>
public sealed class SidFontSpectrogramControl : WidgetBase
{
    private SidFontVisualRecord? _refVisual;
    private SidFontVisualRecord? _sidVisual;

    public SidFontVisualRecord? RefVisual
    {
        get => _refVisual;
        set { _refVisual = value; InvalidateVisual(); }
    }

    public SidFontVisualRecord? SidVisual
    {
        get => _sidVisual;
        set { _sidVisual = value; InvalidateVisual(); }
    }

    static SidFontSpectrogramControl()
    {
        ClipToBoundsProperty.OverrideDefaultValue<SidFontSpectrogramControl>(true);
    }

    protected override Size MeasureOverride(Size availableSize) => new(520, 260);

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w < 120 || h < 100) return;

        const double pad = 8, gap = 8, hdrH = 18;
        double topH = Math.Max(70, (h - pad * 2 - gap) * 0.62);
        double botH = Math.Max(48, h - pad * 2 - gap - topH);
        double colW = Math.Max(40, (w - pad * 2 - gap * 2) / 3.0);

        var rRef = new Rect(pad, pad, colW, topH);
        var rSid = new Rect(pad + colW + gap, pad, colW, topH);
        var rDiff = new Rect(pad + (colW + gap) * 2, pad, Math.Max(40, w - pad - (pad + (colW + gap) * 2)), topH);
        var rEnv = new Rect(pad, pad + topH + gap, w - pad * 2, botH);

        context.Custom(new SidFontVisualDrawOp(new Rect(0, 0, w, h), rRef, rSid, rDiff, rEnv, hdrH, _refVisual, _sidVisual));

        var label = LabelFg;
        var cyan = new ImmutableSolidColorBrush(Color.Parse("#3DD6C6"));
        var amber = new ImmutableSolidColorBrush(Color.Parse("#FFB257"));
        context.DrawText(GetText("SF2 REF (ERB)", cyan, 9.5, mono: true, bold: true), new Point(rRef.X + 6, rRef.Y + 3));
        context.DrawText(GetText("LIVE SID (ERB)", amber, 9.5, mono: true, bold: true), new Point(rSid.X + 6, rSid.Y + 3));
        context.DrawText(GetText("DIFF (SID − SF2 · RdBu_r)", label, 9.5, mono: true, bold: true), new Point(rDiff.X + 6, rDiff.Y + 3));
        context.DrawText(GetText("RMS ENVELOPE", label, 9.5, mono: true, bold: true), new Point(rEnv.X + 6, rEnv.Y + 3));
        context.DrawText(GetText("━ SF2 Ref", cyan, 9.0, mono: true), new Point(rEnv.Right - 134, rEnv.Y + 3));
        context.DrawText(GetText("━ Live SID", amber, 9.0, mono: true), new Point(rEnv.Right - 66, rEnv.Y + 3));

        if (_refVisual is null)
            context.DrawText(GetText("Keine visuals.bin", label, 9.5, mono: true), new Point(rRef.X + 10, rRef.Y + topH * 0.48));
        if (_sidVisual is null)
            context.DrawText(GetText("Kein SID-Render", label, 9.5, mono: true), new Point(rSid.X + 10, rSid.Y + topH * 0.48));
    }

    private sealed class SidFontVisualDrawOp : ICustomDrawOperation
    {
        private readonly Rect _bounds, _rRef, _rSid, _rDiff, _rEnv;
        private readonly double _hdrH;
        private readonly SidFontVisualRecord? _refVis, _sidVis;

        public SidFontVisualDrawOp(
            Rect bounds, Rect rRef, Rect rSid, Rect rDiff, Rect rEnv, double hdrH,
            SidFontVisualRecord? refVis, SidFontVisualRecord? sidVis)
        {
            _bounds = bounds; _rRef = rRef; _rSid = rSid; _rDiff = rDiff; _rEnv = rEnv;
            _hdrH = hdrH; _refVis = refVis; _sidVis = sidVis;
        }

        public Rect Bounds => _bounds;
        public bool HitTest(Point p) => _bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            var lease = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (lease is null) return;
            using var l = lease.Lease();
            RenderSkia(l.SkCanvas);
        }

        [ThreadStatic] private static SKPaint? t_fill, t_stroke;

        private static SKRect Sk(Rect r) => new((float)r.X, (float)r.Y, (float)r.Right, (float)r.Bottom);

        private void RenderSkia(SKCanvas canvas)
        {
            var fill = t_fill ??= new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
            var stroke = t_stroke ??= new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };

            // Outer backdrop
            fill.Color = new SKColor(10, 13, 19, 255);
            canvas.DrawRoundRect(Sk(_bounds), 6, 6, fill);

            DrawPanelFrame(canvas, fill, stroke, _rRef);
            DrawPanelFrame(canvas, fill, stroke, _rSid);
            DrawPanelFrame(canvas, fill, stroke, _rDiff);
            DrawPanelFrame(canvas, fill, stroke, _rEnv);

            if (_refVis is not null)
                DrawErbHeatmap(canvas, fill, Body(_rRef), _refVis.RefErbThumb);
            if (_sidVis is not null)
                DrawErbHeatmap(canvas, fill, Body(_rSid), _sidVis.RefErbThumb);
            if (_refVis is not null && _sidVis is not null)
                DrawRdBuDiffHeatmap(canvas, fill, Body(_rDiff), _refVis.RefErbThumb, _sidVis.RefErbThumb);

            DrawRmsOverlay(canvas, fill, stroke, Body(_rEnv), _refVis?.RefRmsCurve, _sidVis?.RefRmsCurve);
        }

        private Rect Body(Rect panel) => new(panel.X + 2, panel.Y + _hdrH, Math.Max(4, panel.Width - 4), Math.Max(4, panel.Height - _hdrH - 2));

        private static void DrawPanelFrame(SKCanvas canvas, SKPaint fill, SKPaint stroke, Rect r)
        {
            var sr = Sk(r);
            fill.Color = new SKColor(14, 18, 27, 255);
            canvas.DrawRoundRect(sr, 5, 5, fill);
            stroke.StrokeWidth = 1f;
            stroke.Color = new SKColor(38, 48, 66, 255);
            canvas.DrawRoundRect(new SKRect(sr.Left + 0.5f, sr.Top + 0.5f, sr.Right - 0.5f, sr.Bottom - 0.5f), 5, 5, stroke);
        }

        private static void DrawErbHeatmap(SKCanvas canvas, SKPaint fill, Rect body, byte[] erb)
        {
            const int frames = SidFontVisualRecord.ErbTimeFrames; // 32
            const int bands = SidFontVisualRecord.ErbBands;       // 24
            if (erb.Length < frames * bands) return;

            float cw = (float)body.Width / frames;
            float ch = (float)body.Height / bands;
            fill.IsAntialias = false;

            for (int t = 0; t < frames; t++)
            {
                float x = (float)body.X + t * cw;
                int rowBase = t * bands;
                for (int b = 0; b < bands; b++)
                {
                    byte v = erb[rowBase + b];
                    // Low frequency (b=0) at bottom, high frequency (b=23) at top
                    float y = (float)body.Bottom - (b + 1) * ch;
                    fill.Color = MagmaColor(v / 255f);
                    canvas.DrawRect(new SKRect(x, y, x + cw + 0.5f, y + ch + 0.5f), fill);
                }
            }
            fill.IsAntialias = true;
        }

        private static void DrawRdBuDiffHeatmap(SKCanvas canvas, SKPaint fill, Rect body, byte[] refErb, byte[] sidErb)
        {
            const int frames = SidFontVisualRecord.ErbTimeFrames;
            const int bands = SidFontVisualRecord.ErbBands;
            if (refErb.Length < frames * bands || sidErb.Length < frames * bands) return;

            float cw = (float)body.Width / frames;
            float ch = (float)body.Height / bands;
            fill.IsAntialias = false;

            for (int t = 0; t < frames; t++)
            {
                float x = (float)body.X + t * cw;
                int rowBase = t * bands;
                for (int b = 0; b < bands; b++)
                {
                    // diff in [-1, +1]: negative = SID quieter (Blue), positive = SID louder (Red)
                    float diff = (sidErb[rowBase + b] - refErb[rowBase + b]) / 128f;
                    float y = (float)body.Bottom - (b + 1) * ch;
                    fill.Color = RdBuColor(Math.Clamp(diff, -1f, 1f));
                    canvas.DrawRect(new SKRect(x, y, x + cw + 0.5f, y + ch + 0.5f), fill);
                }
            }
            fill.IsAntialias = true;
        }

        private static void DrawRmsOverlay(SKCanvas canvas, SKPaint fill, SKPaint stroke, Rect body, byte[]? refRms, byte[]? sidRms)
        {
            // Subtle grid
            stroke.StrokeWidth = 1f;
            stroke.Color = new SKColor(28, 36, 52, 255);
            for (int g = 1; g < 4; g++)
            {
                float gy = (float)(body.Y + body.Height * g / 4.0);
                canvas.DrawLine((float)body.X, gy, (float)body.Right, gy, stroke);
            }
            for (int g = 1; g < 8; g++)
            {
                float gx = (float)(body.X + body.Width * g / 8.0);
                canvas.DrawLine(gx, (float)body.Y, gx, (float)body.Bottom, stroke);
            }

            if (refRms is { Length: > 1 })
                DrawCurve(canvas, fill, stroke, body, refRms, new SKColor(61, 214, 198, 255), new SKColor(61, 214, 198, 42));
            if (sidRms is { Length: > 1 })
                DrawCurve(canvas, fill, stroke, body, sidRms, new SKColor(255, 178, 87, 255), new SKColor(255, 178, 87, 36));
        }

        private static void DrawCurve(SKCanvas canvas, SKPaint fill, SKPaint stroke, Rect body, byte[] curve, SKColor lineCol, SKColor fillCol)
        {
            using var path = new SKPath();
            using var area = new SKPath();
            int n = curve.Length;
            float left = (float)body.X + 2f;
            float w = Math.Max(4f, (float)body.Width - 4f);
            float bottom = (float)body.Bottom - 2f;
            float h = Math.Max(4f, (float)body.Height - 4f);

            for (int i = 0; i < n; i++)
            {
                float x = left + i / (float)(n - 1) * w;
                float y = bottom - (curve[i] / 255f) * h;
                if (i == 0)
                {
                    path.MoveTo(x, y);
                    area.MoveTo(x, bottom);
                    area.LineTo(x, y);
                }
                else
                {
                    path.LineTo(x, y);
                    area.LineTo(x, y);
                }
            }
            area.LineTo(left + w, bottom);
            area.Close();

            fill.Color = fillCol;
            canvas.DrawPath(area, fill);
            stroke.StrokeWidth = 1.8f;
            stroke.Color = lineCol;
            canvas.DrawPath(path, stroke);
        }

        /// <summary>Dark-studio Magma/Plasma colormap for 0..1 ERB energy.</summary>
        private static SKColor MagmaColor(float v)
        {
            v = Math.Clamp(v, 0f, 1f);
            if (v < 0.25f)
            {
                float t = v / 0.25f;
                return LerpSk(new SKColor(12, 15, 24), new SKColor(58, 26, 108), t);
            }
            if (v < 0.55f)
            {
                float t = (v - 0.25f) / 0.30f;
                return LerpSk(new SKColor(58, 26, 108), new SKColor(186, 54, 108), t);
            }
            if (v < 0.82f)
            {
                float t = (v - 0.55f) / 0.27f;
                return LerpSk(new SKColor(186, 54, 108), new SKColor(248, 156, 58), t);
            }
            {
                float t = (v - 0.82f) / 0.18f;
                return LerpSk(new SKColor(248, 156, 58), new SKColor(254, 244, 188), t);
            }
        }

        /// <summary>Diverging RdBu_r colormap: -1 = Blue (SID quieter), 0 = Dark Neutral (match), +1 = Red (SID louder).</summary>
        private static SKColor RdBuColor(float d)
        {
            var neutral = new SKColor(24, 30, 42);
            if (d < 0f)
                return LerpSk(neutral, new SKColor(48, 148, 242), Math.Min(1f, -d));
            return LerpSk(neutral, new SKColor(242, 74, 82), Math.Min(1f, d));
        }

        private static SKColor LerpSk(SKColor a, SKColor b, float t) => new(
            (byte)(a.Red + (b.Red - a.Red) * t),
            (byte)(a.Green + (b.Green - a.Green) * t),
            (byte)(a.Blue + (b.Blue - a.Blue) * t),
            255);
    }
}
