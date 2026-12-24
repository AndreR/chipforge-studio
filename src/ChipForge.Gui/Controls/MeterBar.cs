using System;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace ChipForge.Gui.Controls;

/// <summary>
/// Horizontal meter bar: [Text] [bar] [ValueText]. Bar color switches Ok → Warn → Error at the
/// <see cref="Warning"/>/<see cref="Critical"/> fractions (or reversed when <see cref="HigherIsBetter"/>).
/// </summary>
public partial class MeterBar : WidgetBase
{
    private static readonly IImmutableSolidColorBrush FallbackOk = new ImmutableSolidColorBrush(Color.Parse("#3DD68C"));
    private static readonly IImmutableSolidColorBrush FallbackWarn = new ImmutableSolidColorBrush(Color.Parse("#F5B841"));
    private static readonly IImmutableSolidColorBrush FallbackError = new ImmutableSolidColorBrush(Color.Parse("#F2555A"));
    private static readonly IImmutableSolidColorBrush FallbackBg = new ImmutableSolidColorBrush(Color.Parse("#0B0D11"));

    /// <summary>Current value.</summary>
    [GeneratedStyledProperty(DefaultValue = 0.0)]
    public partial double Value { get; set; }

    /// <summary>Full-scale value.</summary>
    [GeneratedStyledProperty(DefaultValue = 1.0)]
    public partial double Maximum { get; set; }

    /// <summary>Warning threshold as fraction 0..1.</summary>
    [GeneratedStyledProperty(DefaultValue = 0.75)]
    public partial double Warning { get; set; }

    /// <summary>Critical threshold as fraction 0..1.</summary>
    [GeneratedStyledProperty(DefaultValue = 0.9)]
    public partial double Critical { get; set; }

    /// <summary>
    /// False (default, e.g. RAM budget): frac ≥ Critical → Error, ≥ Warning → Warn.
    /// True (e.g. retention): frac &lt; Critical → Error, &lt; Warning → Warn (use e.g. Warning=0.9, Critical=0.6).
    /// </summary>
    [GeneratedStyledProperty]
    public partial bool HigherIsBetter { get; set; }

    /// <summary>Left label text.</summary>
    [GeneratedStyledProperty]
    public partial string? Text { get; set; }

    /// <summary>Right value text.</summary>
    [GeneratedStyledProperty]
    public partial string? ValueText { get; set; }

    /// <summary>Fixed label column width (0 = auto) – set equal on stacked meters to align bars.</summary>
    [GeneratedStyledProperty(DefaultValue = 0.0)]
    public partial double LabelWidth { get; set; }

    /// <summary>Fixed value column width (0 = auto).</summary>
    [GeneratedStyledProperty(DefaultValue = 0.0)]
    public partial double ValueWidth { get; set; }

    /// <summary>Bar thickness.</summary>
    [GeneratedStyledProperty(DefaultValue = 6.0)]
    public partial double BarHeight { get; set; }

    /// <summary>OK color.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? OkBrush { get; set; }

    /// <summary>Warning color.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? WarnBrush { get; set; }

    /// <summary>Error color.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? ErrorBrush { get; set; }

    /// <summary>Bar background.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? Background { get; set; }

    /// <summary>Draw thin threshold ticks on the bar.</summary>
    [GeneratedStyledProperty(DefaultValue = false)]
    public partial bool ShowThresholds { get; set; }

    static MeterBar()
    {
        AffectsRender<MeterBar>(ValueProperty, MaximumProperty, WarningProperty, CriticalProperty, HigherIsBetterProperty,
            TextProperty, ValueTextProperty, LabelWidthProperty, ValueWidthProperty, BarHeightProperty, OkBrushProperty,
            WarnBrushProperty, ErrorBrushProperty, BackgroundProperty, ShowThresholdsProperty);
        AffectsMeasure<MeterBar>(TextProperty, ValueTextProperty, LabelWidthProperty, ValueWidthProperty, BarHeightProperty);
    }

    /// <summary>Current fill fraction 0..1.</summary>
    public double Fraction => Maximum > 0 ? Math.Clamp(Value / Maximum, 0, 1) : 0;

    /// <summary>Brush chosen for the current fraction.</summary>
    public IBrush CurrentBrush
    {
        get
        {
            double f = Fraction;
            bool err = HigherIsBetter ? f < Critical : f >= Critical;
            bool warn = HigherIsBetter ? f < Warning : f >= Warning;
            return err ? ErrorBrush ?? FallbackError : warn ? WarnBrush ?? FallbackWarn : OkBrush ?? FallbackOk;
        }
    }

    private double LabelW => LabelWidth > 0 ? LabelWidth : string.IsNullOrEmpty(Text) ? 0 : GetText(Text!, LabelFg, FontSize, mono: false).Width + 8;
    private double ValueW => ValueWidth > 0 ? ValueWidth : string.IsNullOrEmpty(ValueText) ? 0 : GetText(ValueText!, TextFg, FontSize).Width + 8;

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        bool hasText = !string.IsNullOrEmpty(Text) || !string.IsNullOrEmpty(ValueText);
        return new Size(LabelW + 80 + ValueW, Math.Max(BarHeight + 2, hasText ? Math.Ceiling(FontSize * 1.35) : 0));
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w < 4 || h < 2) return;
        double lw = LabelW, vw = ValueW;
        if (!string.IsNullOrEmpty(Text))
        {
            var ft = GetText(Text!, LabelFg, FontSize, mono: false);
            context.DrawText(ft, new Point(0, (h - ft.Height) / 2));
        }
        if (!string.IsNullOrEmpty(ValueText))
        {
            var ft = GetText(ValueText!, TextFg, FontSize);
            context.DrawText(ft, new Point(w - ft.Width, (h - ft.Height) / 2));
        }
        double bw = Math.Max(2, w - lw - vw);
        double bh = Math.Min(BarHeight, h);
        var bar = new Rect(lw, (h - bh) / 2, bw, bh);
        double rad = bh / 2;
        context.DrawRectangle(Background ?? FallbackBg, Pen(Track, 1), new RoundedRect(bar.Deflate(0.5), rad));
        double fw = bw * Fraction;
        if (fw > 0.5)
            context.DrawRectangle(CurrentBrush, null, new RoundedRect(new Rect(bar.X, bar.Y, Math.Max(bh, fw), bh), rad));
        if (ShowThresholds)
        {
            var tp = Pen(LabelFg, 1);
            foreach (var t in new[] { Warning, Critical })
            {
                double x = Math.Round(bar.X + bw * Math.Clamp(t, 0, 1)) + 0.5;
                context.DrawLine(tp, new Point(x, bar.Y - 1), new Point(x, bar.Bottom + 1));
            }
        }
    }
}
