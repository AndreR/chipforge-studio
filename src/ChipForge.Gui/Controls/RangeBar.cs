using System;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace ChipForge.Gui.Controls;

/// <summary>Shows a MIDI pitch range (<see cref="Low"/>..<see cref="High"/>) on a 0–127 track with octave (C) markers.</summary>
public partial class RangeBar : WidgetBase
{
    private static readonly IImmutableSolidColorBrush FallbackBg = new ImmutableSolidColorBrush(Color.Parse("#0B0D11"));
    private static readonly IImmutableSolidColorBrush FallbackMarker = new ImmutableSolidColorBrush(Color.Parse("#343B47"));

    /// <summary>Lowest MIDI note (0–127).</summary>
    [GeneratedStyledProperty(DefaultValue = 0)]
    public partial int Low { get; set; }

    /// <summary>Highest MIDI note (0–127).</summary>
    [GeneratedStyledProperty(DefaultValue = 0)]
    public partial int High { get; set; }

    /// <summary>Fill of the range segment (default accent).</summary>
    [GeneratedStyledProperty]
    public partial IBrush? BarBrush { get; set; }

    /// <summary>Track background.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? Background { get; set; }

    /// <summary>Octave marker brush.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? MarkerBrush { get; set; }

    /// <summary>Optional highlighted reference window (e.g. comfortable SID range); -1 = none.</summary>
    [GeneratedStyledProperty(DefaultValue = -1)]
    public partial int ReferenceLow { get; set; }

    /// <summary>Upper bound of the reference window; -1 = none.</summary>
    [GeneratedStyledProperty(DefaultValue = -1)]
    public partial int ReferenceHigh { get; set; }

    static RangeBar()
    {
        AffectsRender<RangeBar>(LowProperty, HighProperty, BarBrushProperty, BackgroundProperty, MarkerBrushProperty,
            ReferenceLowProperty, ReferenceHighProperty);
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize) => new(120, 9);

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w < 4 || h < 2) return;
        double rad = Math.Min(h / 2, 3);
        var rect = new Rect(0, 0, w, h);
        context.DrawRectangle(Background ?? FallbackBg, Pen(Track, 1), new RoundedRect(rect.Deflate(0.5), rad));
        double X(int n) => 1 + Math.Clamp(n, 0, 128) / 128.0 * (w - 2);

        if (ReferenceLow >= 0 && ReferenceHigh > ReferenceLow)
            context.FillRectangle(LabelFg, new Rect(X(ReferenceLow), h - 2, X(ReferenceHigh + 1) - X(ReferenceLow), 1));

        var mp = Pen(MarkerBrush ?? FallbackMarker, 1);
        for (int c = 12; c < 128; c += 12)
        {
            double x = Math.Round(X(c)) + 0.5;
            context.DrawLine(mp, new Point(x, 1.5), new Point(x, h - 1.5));
        }

        int lo = Math.Clamp(Math.Min(Low, High), 0, 127), hi = Math.Clamp(Math.Max(Low, High), 0, 127);
        if (High >= Low && (Low > 0 || High > 0))
        {
            double x0 = X(lo), x1 = Math.Max(x0 + 2, X(hi + 1));
            context.DrawRectangle(BarBrush ?? Accent, null, new RoundedRect(new Rect(x0, 1, x1 - x0, h - 2), Math.Max(0, rad - 1)));
        }
    }
}
