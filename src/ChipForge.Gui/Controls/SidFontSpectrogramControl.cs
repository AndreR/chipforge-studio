using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using ChipForge.Core.SidFont;
using SkiaSharp;

namespace ChipForge.Gui.Controls;

/// <summary>
/// Renders visual diagnostics for a <c>.sidfont</c> cell:
/// (1) SF2 Reference ERB Spectrogram from <c>visuals.bin</c>,
/// (2) Live SID ERB Spectrogram,
/// (3) <c>RdBu_r</c> Difference Spectrogram (SID − SF2),
/// (4) 64-point RMS Envelope Overlay (SF2 cyan vs. SID amber),
/// and in <see cref="ExpandedMode"/>:
/// (5) 24-Band Time-Averaged ERB Spectral Profile (SF2 vs. Live SID) + Hz/dB/time axes &amp; colorbars.
/// </summary>
public sealed class SidFontSpectrogramControl : WidgetBase
{
    public static readonly StyledProperty<bool> ExpandedModeProperty =
        AvaloniaProperty.Register<SidFontSpectrogramControl, bool>(nameof(ExpandedMode), false);

    public bool ExpandedMode
    {
        get => GetValue(ExpandedModeProperty);
        set => SetValue(ExpandedModeProperty, value);
    }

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
        AffectsRender<SidFontSpectrogramControl>(ExpandedModeProperty);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
        Loc.Instance.PropertyChanged += OnLocaleChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLocaleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or "Item[]" or nameof(Loc.CurrentLanguage) or nameof(Loc.CurrentCulture))
            InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) =>
        ExpandedMode ? new(900, 440) : new(460, 270);

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w < 120 || h < 100) return;

        bool expanded = ExpandedMode;
        const double pad = 8, gap = 8;
        double hdrH = expanded ? 22 : 18;
        double topH = Math.Max(75, (h - pad * 2 - gap) * (expanded ? 0.56 : 0.62));
        double botH = Math.Max(52, h - pad * 2 - gap - topH);
        double colW = Math.Max(40, (w - pad * 2 - gap * 2) / 3.0);

        var rRef = new Rect(pad, pad, colW, topH);
        var rSid = new Rect(pad + colW + gap, pad, colW, topH);
        var rDiff = new Rect(pad + (colW + gap) * 2, pad, Math.Max(40, w - pad - (pad + (colW + gap) * 2)), topH);

        Rect rEnv, rBands = default;
        if (expanded && w >= 560)
        {
            double envW = (w - pad * 2 - gap) * 0.54;
            rEnv = new Rect(pad, pad + topH + gap, envW, botH);
            rBands = new Rect(pad + envW + gap, pad + topH + gap, Math.Max(80, w - pad - (pad + envW + gap)), botH);
        }
        else
        {
            rEnv = new Rect(pad, pad + topH + gap, w - pad * 2, botH);
        }

        context.Custom(new SidFontVisualDrawOp(new Rect(0, 0, w, h), rRef, rSid, rDiff, rEnv, rBands, hdrH, expanded, _refVisual, _sidVisual));

        var label = LabelFg;
        var cyan = new ImmutableSolidColorBrush(Color.Parse("#3DD6C6"));
        var amber = new ImmutableSolidColorBrush(Color.Parse("#FFB257"));
        double fs = expanded ? 10.5 : 9.5;
        var culture = Loc.Instance.CurrentCulture;

        context.DrawText(GetText("SF2 REF (ERB)", cyan, fs, mono: true, bold: true), new Point(rRef.X + 7, rRef.Y + 4));
        context.DrawText(GetText("LIVE SID (ERB)", amber, fs, mono: true, bold: true), new Point(rSid.X + 7, rSid.Y + 4));
        string diffHeader = expanded ? "DIFF (SID − SF2 · RdBu_r)" : "DIFF (SID − SF2)";
        double diffHeaderUsedRight = rDiff.X + 7;
        if (_refVisual is not null && _sidVisual is not null)
        {
            var metrics = SidFontVisuals.ComputeSpectrogramMetrics(_refVisual, _sidVisual);
            int corrPct = (int)Math.Round(metrics.SpecCorr2D * 100f);
            string deltaDb = metrics.SpecDeltaDb.ToString("F1", culture);
            string prefix = expanded
                ? $"DIFF (SID − SF2) · Δ{deltaDb} dB · "
                : $"DIFF · Δ{deltaDb} dB · ";
            var prefixFt = GetText(prefix, label, fs, mono: true, bold: true);
            context.DrawText(prefixFt, new Point(rDiff.X + 7, rDiff.Y + 4));
            var corrBrush = corrPct >= 90
                ? new ImmutableSolidColorBrush(Color.Parse("#10B981"))
                : corrPct >= 80
                    ? new ImmutableSolidColorBrush(Color.Parse("#F59E0B"))
                    : new ImmutableSolidColorBrush(Color.Parse("#F2555A"));
            var corrFt = GetText($"r {corrPct.ToString(culture)} %", corrBrush, fs, mono: true, bold: true);
            double corrX = rDiff.X + 7 + prefixFt.WidthIncludingTrailingWhitespace;
            context.DrawText(corrFt, new Point(corrX, rDiff.Y + 4));
            diffHeaderUsedRight = corrX + corrFt.Width;
        }
        else
        {
            var diffFt = GetText(diffHeader, label, fs, mono: true, bold: true);
            context.DrawText(diffFt, new Point(rDiff.X + 7, rDiff.Y + 4));
            diffHeaderUsedRight = rDiff.X + 7 + diffFt.Width;
        }
        context.DrawText(GetText("RMS ENVELOPE", label, fs, mono: true, bold: true), new Point(rEnv.X + 7, rEnv.Y + 4));
        context.DrawText(GetText("━ SF2 Ref", cyan, 9.0, mono: true), new Point(rEnv.Right - 134, rEnv.Y + 4));
        context.DrawText(GetText("━ Live SID", amber, 9.0, mono: true), new Point(rEnv.Right - 66, rEnv.Y + 4));

        if (rBands.Width > 80)
        {
            context.DrawText(GetText("24-BAND ERB SPECTRUM (AVG)", label, fs, mono: true, bold: true), new Point(rBands.X + 7, rBands.Y + 4));
            context.DrawText(GetText("■ SF2", cyan, 9.0, mono: true), new Point(rBands.Right - 94, rBands.Y + 4));
            context.DrawText(GetText("■ SID", amber, 9.0, mono: true), new Point(rBands.Right - 48, rBands.Y + 4));

            string[] bandFreqs = ["30Hz", "290Hz", "1.1k", "3.8k", "10.8k"];
            double bLeft = rBands.X + 8, bW = rBands.Width - 16;
            for (int i = 0; i < bandFreqs.Length; i++)
            {
                double fx = bLeft + bW * (i / (double)(bandFreqs.Length - 1));
                var ft = GetText(bandFreqs[i], label, 8.5, mono: true);
                double drawX = i == 0 ? bLeft : (i == bandFreqs.Length - 1 ? bLeft + bW - ft.Width : fx - ft.Width * 0.5);
                context.DrawText(ft, new Point(drawX, rBands.Bottom - 13));
            }
        }

        if (expanded)
        {
            // Frequency axis labels on the left of each spectrogram
            string[] freqTicks = ["10.8k", "3.8k", "1.1k", "290Hz", "30Hz"];
            Rect[] specPanels = [rRef, rSid, rDiff];
            foreach (var sp in specPanels)
            {
                double plotTop = sp.Y + hdrH + 2;
                double plotH = Math.Max(20, sp.Height - hdrH - 18);
                for (int i = 0; i < freqTicks.Length; i++)
                {
                    double y = plotTop + plotH * (i / (double)(freqTicks.Length - 1)) - 5;
                    context.DrawText(GetText(freqTicks[i], label, 8.5, mono: true), new Point(sp.X + 5, y));
                }
            }
            // Scale hints in header right
            context.DrawText(GetText("-60..0 dB", label, 8.5, mono: true), new Point(rRef.Right - 56, rRef.Y + 5));
            context.DrawText(GetText("-60..0 dB", label, 8.5, mono: true), new Point(rSid.Right - 56, rSid.Y + 5));
            var diffScaleFt = GetText(Loc.Instance["SpecDiffColorScale"], label, 8.5, mono: true);
            double diffScaleX = rDiff.Right - diffScaleFt.Width - 7;
            if (diffScaleX >= diffHeaderUsedRight + 8)
                context.DrawText(diffScaleFt, new Point(diffScaleX, rDiff.Y + 5));
        }

        if (_refVisual is null)
        {
            var noRefFt = GetText(Loc.Instance["SpecNoRefVisual"], label, 9.5, mono: true);
            context.DrawText(noRefFt, new Point(rRef.X + Math.Max(8, (rRef.Width - noRefFt.Width) * 0.5), rRef.Y + topH * 0.48));
        }
        if (_sidVisual is null)
        {
            var noSidFt = GetText(Loc.Instance["SpecNoSidRender"], label, 9.5, mono: true);
            context.DrawText(noSidFt, new Point(rSid.X + Math.Max(8, (rSid.Width - noSidFt.Width) * 0.5), rSid.Y + topH * 0.48));
        }
    }

    private sealed class SidFontVisualDrawOp : ICustomDrawOperation
    {
        private readonly Rect _bounds, _rRef, _rSid, _rDiff, _rEnv, _rBands;
        private readonly double _hdrH;
        private readonly bool _expanded;
        private readonly SidFontVisualRecord? _refVis, _sidVis;

        public SidFontVisualDrawOp(
            Rect bounds, Rect rRef, Rect rSid, Rect rDiff, Rect rEnv, Rect rBands, double hdrH, bool expanded,
            SidFontVisualRecord? refVis, SidFontVisualRecord? sidVis)
        {
            _bounds = bounds; _rRef = rRef; _rSid = rSid; _rDiff = rDiff; _rEnv = rEnv; _rBands = rBands;
            _hdrH = hdrH; _expanded = expanded; _refVis = refVis; _sidVis = sidVis;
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

            fill.Color = new SKColor(10, 13, 19, 255);
            canvas.DrawRoundRect(Sk(_bounds), 6, 6, fill);

            DrawPanelFrame(canvas, fill, stroke, _rRef);
            DrawPanelFrame(canvas, fill, stroke, _rSid);
            DrawPanelFrame(canvas, fill, stroke, _rDiff);
            DrawPanelFrame(canvas, fill, stroke, _rEnv);
            if (_rBands.Width > 80)
                DrawPanelFrame(canvas, fill, stroke, _rBands);

            if (_refVis is not null)
                DrawErbHeatmap(canvas, fill, stroke, SpecBody(_rRef), _refVis.RefErbThumb, _expanded);
            if (_sidVis is not null)
                DrawErbHeatmap(canvas, fill, stroke, SpecBody(_rSid), _sidVis.RefErbThumb, _expanded);
            if (_refVis is not null && _sidVis is not null)
                DrawRdBuDiffHeatmap(canvas, fill, stroke, SpecBody(_rDiff), _refVis.RefErbThumb, _sidVis.RefErbThumb, _expanded);

            DrawRmsOverlay(canvas, fill, stroke, EnvBody(_rEnv), _refVis?.RefRmsCurve, _sidVis?.RefRmsCurve);

            if (_rBands.Width > 80)
                DrawBandProfile(canvas, fill, stroke, BandBody(_rBands), _refVis?.RefErbThumb, _sidVis?.RefErbThumb);
        }

        private Rect SpecBody(Rect panel)
        {
            double leftPad = _expanded ? 38 : 2;
            double botPad = _expanded ? 14 : 2;
            return new(panel.X + leftPad, panel.Y + _hdrH, Math.Max(8, panel.Width - leftPad - 4), Math.Max(8, panel.Height - _hdrH - botPad));
        }

        private Rect EnvBody(Rect panel) =>
            new(panel.X + 4, panel.Y + _hdrH, Math.Max(8, panel.Width - 8), Math.Max(8, panel.Height - _hdrH - 4));

        private Rect BandBody(Rect panel) =>
            new(panel.X + 8, panel.Y + _hdrH + 2, Math.Max(8, panel.Width - 16), Math.Max(8, panel.Height - _hdrH - 18));

        private static void DrawPanelFrame(SKCanvas canvas, SKPaint fill, SKPaint stroke, Rect r)
        {
            var sr = Sk(r);
            fill.Color = new SKColor(14, 18, 27, 255);
            canvas.DrawRoundRect(sr, 5, 5, fill);
            stroke.StrokeWidth = 1f;
            stroke.Color = new SKColor(38, 48, 66, 255);
            canvas.DrawRoundRect(new SKRect(sr.Left + 0.5f, sr.Top + 0.5f, sr.Right - 0.5f, sr.Bottom - 0.5f), 5, 5, stroke);
        }

        private static readonly SKSamplingOptions BilinearSampling = new(SKFilterMode.Linear, SKMipmapMode.None);

        private static void DrawErbHeatmap(SKCanvas canvas, SKPaint fill, SKPaint stroke, Rect body, byte[] erb, bool drawGrid)
        {
            int frames = SidFontVisualRecord.ErbTimeFrames;
            int bands = SidFontVisualRecord.ErbBands;
            if (erb.Length < frames * bands || frames <= 0 || bands <= 0) return;

            using var bmp = new SKBitmap(frames, bands, SKColorType.Bgra8888, SKAlphaType.Opaque);
            var pixels = bmp.Pixels;
            for (int t = 0; t < frames; t++)
            {
                int rowBase = t * bands;
                for (int b = 0; b < bands; b++)
                {
                    int yRow = (bands - 1) - b; // Low frequency (b=0) at bottom, high frequency at top
                    pixels[yRow * frames + t] = MagmaColor(erb[rowBase + b] / 255f);
                }
            }
            bmp.Pixels = pixels;

            using var img = SKImage.FromBitmap(bmp);
            canvas.DrawImage(img, Sk(body), BilinearSampling);

            if (drawGrid)
                DrawSubtleGrid(canvas, stroke, body, 4, 4);
        }

        private static void DrawRdBuDiffHeatmap(SKCanvas canvas, SKPaint fill, SKPaint stroke, Rect body, byte[] refErb, byte[] sidErb, bool drawGrid)
        {
            int frames = SidFontVisualRecord.ErbTimeFrames;
            int bands = SidFontVisualRecord.ErbBands;
            if (refErb.Length < frames * bands || sidErb.Length < frames * bands || frames <= 0 || bands <= 0) return;

            using var bmp = new SKBitmap(frames, bands, SKColorType.Bgra8888, SKAlphaType.Opaque);
            var pixels = bmp.Pixels;
            for (int t = 0; t < frames; t++)
            {
                int rowBase = t * bands;
                for (int b = 0; b < bands; b++)
                {
                    float diff = (sidErb[rowBase + b] - refErb[rowBase + b]) / 128f;
                    int yRow = (bands - 1) - b;
                    pixels[yRow * frames + t] = RdBuColor(Math.Clamp(diff, -1f, 1f));
                }
            }
            bmp.Pixels = pixels;

            using var img = SKImage.FromBitmap(bmp);
            canvas.DrawImage(img, Sk(body), BilinearSampling);

            if (drawGrid)
                DrawSubtleGrid(canvas, stroke, body, 4, 4);
        }

        private static void DrawBandProfile(SKCanvas canvas, SKPaint fill, SKPaint stroke, Rect body, byte[]? refErb, byte[]? sidErb)
        {
            DrawSubtleGrid(canvas, stroke, body, 4, 4);
            int frames = SidFontVisualRecord.ErbTimeFrames;
            int bands = SidFontVisualRecord.ErbBands;
            if (frames <= 0 || bands <= 0) return;

            const int displayGroups = 24;
            int count = Math.Min(displayGroups, bands);
            float slotW = (float)body.Width / count;
            float barW = Math.Max(2f, slotW * 0.40f);
            float bottom = (float)body.Bottom;
            float h = (float)body.Height;

            for (int g = 0; g < count; g++)
            {
                int b0 = g * bands / count;
                int b1 = Math.Max(b0 + 1, (g + 1) * bands / count);
                int bSpan = b1 - b0;
                float xCenter = (float)body.X + (g + 0.5f) * slotW;

                if (refErb is not null && refErb.Length >= frames * bands)
                {
                    float sum = 0;
                    for (int t = 0; t < frames; t++)
                    {
                        int rowBase = t * bands;
                        for (int b = b0; b < b1; b++) sum += refErb[rowBase + b];
                    }
                    float avg = (sum / (frames * bSpan)) / 255f;
                    float bh = avg * h;
                    fill.Color = new SKColor(61, 214, 198, 200);
                    canvas.DrawRoundRect(new SKRect(xCenter - barW - 0.5f, bottom - bh, xCenter - 0.5f, bottom), 1.5f, 1.5f, fill);
                }
                if (sidErb is not null && sidErb.Length >= frames * bands)
                {
                    float sum = 0;
                    for (int t = 0; t < frames; t++)
                    {
                        int rowBase = t * bands;
                        for (int b = b0; b < b1; b++) sum += sidErb[rowBase + b];
                    }
                    float avg = (sum / (frames * bSpan)) / 255f;
                    float bh = avg * h;
                    fill.Color = new SKColor(255, 178, 87, 215);
                    canvas.DrawRoundRect(new SKRect(xCenter + 0.5f, bottom - bh, xCenter + barW + 0.5f, bottom), 1.5f, 1.5f, fill);
                }
            }
        }

        private static void DrawSubtleGrid(SKCanvas canvas, SKPaint stroke, Rect body, int hDivs, int vDivs)
        {
            stroke.StrokeWidth = 1f;
            stroke.Color = new SKColor(255, 255, 255, 22);
            for (int g = 1; g < hDivs; g++)
            {
                float gy = (float)(body.Y + body.Height * g / hDivs);
                canvas.DrawLine((float)body.X, gy, (float)body.Right, gy, stroke);
            }
            for (int g = 1; g < vDivs; g++)
            {
                float gx = (float)(body.X + body.Width * g / vDivs);
                canvas.DrawLine(gx, (float)body.Y, gx, (float)body.Bottom, stroke);
            }
        }

        private static void DrawRmsOverlay(SKCanvas canvas, SKPaint fill, SKPaint stroke, Rect body, byte[]? refRms, byte[]? sidRms)
        {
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
            stroke.StrokeWidth = 1.9f;
            stroke.Color = lineCol;
            canvas.DrawPath(path, stroke);
        }

        private static SKColor MagmaColor(float v)
        {
            v = Math.Clamp(v, 0f, 1f);
            if (v < 0.25f) return LerpSk(new SKColor(12, 15, 24), new SKColor(58, 26, 108), v / 0.25f);
            if (v < 0.55f) return LerpSk(new SKColor(58, 26, 108), new SKColor(186, 54, 108), (v - 0.25f) / 0.30f);
            if (v < 0.82f) return LerpSk(new SKColor(186, 54, 108), new SKColor(248, 156, 58), (v - 0.55f) / 0.27f);
            return LerpSk(new SKColor(248, 156, 58), new SKColor(254, 244, 188), (v - 0.82f) / 0.18f);
        }

        private static SKColor RdBuColor(float d)
        {
            var neutral = new SKColor(24, 30, 42);
            if (d < 0f) return LerpSk(neutral, new SKColor(48, 148, 242), Math.Min(1f, -d));
            return LerpSk(neutral, new SKColor(242, 74, 82), Math.Min(1f, d));
        }

        private static SKColor LerpSk(SKColor a, SKColor b, float t) => new(
            (byte)(a.Red + (b.Red - a.Red) * t),
            (byte)(a.Green + (b.Green - a.Green) * t),
            (byte)(a.Blue + (b.Blue - a.Blue) * t),
            255);
    }
}
