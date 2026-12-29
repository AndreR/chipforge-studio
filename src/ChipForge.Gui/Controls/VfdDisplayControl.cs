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
using static ChipForge.Gui.Controls.VfdPrimitives;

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

    internal sealed class VfdDrawOp(
        Rect bounds,
        IReadOnlyList<VfdAnnunciator> annunciators,
        IReadOnlyList<VfdSegmentField> segmentFields,
        string dotText,
        Color dotColor,
        IReadOnlyList<VfdBargraph> bargraphs,
        bool brightAmbient) : ICustomDrawOperation
    {
        internal static readonly Dictionary<char, byte[]> Font5x7Map = Font5x7;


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
            var outer = new SKRect(0, 0, w, h);

            var (fill, stroke, glow, glowStroke, _, _) = GetThreadResources();
            var annFont = GetSharedAnnFont(8.8f);
            var scaleFont = GetSharedScaleFont(7.6f);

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

    internal static SKImage? GetPianoRollMeshImage(int w, int h) => VfdPrimitives.GetPianoRollMeshImage(w, h);

    internal static (float ModX, float SynX, float RngX) GetHeaderBridgeAnchors(
        float left,
        float top,
        float right,
        float bottom,
        IReadOnlyList<VfdAnnunciator>? annunciators,
        float rightReservedWidth = 0f) =>
        VfdPrimitives.GetHeaderBridgeAnchors(left, top, right, bottom, annunciators, rightReservedWidth);

    internal static (float ModX, float SynX, float RngX) GetHeaderBridgeAnchors(
        SKRect rect,
        IReadOnlyList<VfdAnnunciator>? annunciators,
        float rightReservedWidth = 0f) =>
        VfdPrimitives.GetHeaderBridgeAnchors(rect, annunciators, rightReservedWidth);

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
        Color? seg3Color = null) =>
        VfdPrimitives.DrawVfdStripHeader(
            canvas, rect, dotText, dotColor, annunciators, fill, stroke,
            rightReservedWidth, segPrefixLabel, segText, segColor,
            seg2PrefixLabel, seg2Text, seg2Color, topCornerRadius,
            busMeterLevel, dotRightText, dotRightColor,
            seg3PrefixLabel, seg3Text, seg3Color);

    internal const int MetadataTubeCols = VfdTelemetryBarControl.MetadataTubeCols;

    internal static int ComputeCycleTubeCols(float width) =>
        VfdTelemetryBarControl.ComputeCycleTubeCols(width);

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
        out int headerMode) =>
        VfdTelemetryBarControl.ComputeTelemetryLayout(
            width, syncText, clockText, polyText, peakText,
            hasBudget, ramText, rasterText,
            songTitle, songAuthor, songCopyright,
            out availCenterW, out headerMode);

    internal static int ComputeMarqueeOffset(int textLength, int tubeCols, double elapsedSec) =>
        VfdTelemetryBarControl.ComputeMarqueeOffset(textLength, tubeCols, elapsedSec);

    internal static string SliceMarqueeText(string text, int tubeCols, double elapsedSec) =>
        VfdTelemetryBarControl.SliceMarqueeText(text, tubeCols, elapsedSec);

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
        double scrollTimeSec) =>
        VfdTelemetryBarControl.DrawTelemetryBar(
            canvas, rect, syncText, beatState, clockText, polyText, polyActive,
            peakText, peakNorm, isClip, fps, tempoText, tempoSpeedModified,
            hasBudget, ramText, ramStatus, rasterText, rasterStatus,
            reportTempoRect, songTitle, songAuthor, songCopyright, cycleIndex, scrollTimeSec);
}