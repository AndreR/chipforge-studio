using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace ChipForge.Gui.Controls;

/// <summary>
/// Slim studio fader with thin groove, accent fill, rectangular thumb cap and optional readout.
/// Clicking the groove jumps to the position, then drags relatively; Shift = fine; wheel; double-click reset.
/// Horizontal layout: [Label] [groove] [value]. Vertical layout: label on top, value at the bottom.
/// </summary>
public partial class Fader : ValueControlBase
{
    private static readonly IImmutableSolidColorBrush FallbackGroove = new ImmutableSolidColorBrush(Color.Parse("#0B0D11"));
    private static readonly IImmutableSolidColorBrush FallbackThumb = new ImmutableSolidColorBrush(Color.Parse("#C9CED8"));
    private static readonly IImmutableSolidColorBrush FallbackThumbBorder = new ImmutableSolidColorBrush(Color.Parse("#0B0D11"));
    private static readonly IImmutableSolidColorBrush FallbackFocus = new ImmutableSolidColorBrush(Color.Parse("#80FF9F2E"));

    /// <summary>Orientation (default Horizontal).</summary>
    [GeneratedStyledProperty(DefaultValue = Orientation.Horizontal)]
    public partial Orientation Orientation { get; set; }

    /// <summary>Groove (unfilled) brush. <see cref="WidgetBase.TrackBrush"/> is used for the groove outline.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? GrooveBrush { get; set; }

    /// <summary>Thumb cap fill.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? ThumbBrush { get; set; }

    /// <summary>Thumb cap outline.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? ThumbBorderBrush { get; set; }

    /// <summary>Focus ring brush.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? FocusBrush { get; set; }

    /// <summary>Groove thickness in px.</summary>
    [GeneratedStyledProperty(DefaultValue = 4.0)]
    public partial double GrooveThickness { get; set; }

    /// <summary>Width reserved for the value readout (horizontal), 0 = auto (measured from Min/Max text).</summary>
    [GeneratedStyledProperty(DefaultValue = 0.0)]
    public partial double ValueWidth { get; set; }

    /// <summary>Width reserved for the label (horizontal), 0 = auto.</summary>
    [GeneratedStyledProperty(DefaultValue = 0.0)]
    public partial double LabelWidth { get; set; }

    private const double ThumbLong = 18, ThumbShort = 10;

    static Fader()
    {
        AffectsRender<Fader>(GrooveBrushProperty, ThumbBrushProperty, ThumbBorderBrushProperty, FocusBrushProperty, GrooveThicknessProperty);
        AffectsMeasure<Fader>(OrientationProperty, ValueWidthProperty, LabelWidthProperty);
        AffectsArrange<Fader>(OrientationProperty, ValueWidthProperty, LabelWidthProperty);
    }

    private bool Horizontal => Orientation == Orientation.Horizontal;
    private double LineH => Math.Ceiling(FontSize * 1.3);

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == OrientationProperty)
            Cursor = new Cursor(Horizontal ? StandardCursorType.SizeWestEast : StandardCursorType.SizeNorthSouth);
    }

    /// <inheritdoc />
    protected override void OnInitialized()
    {
        base.OnInitialized();
        Cursor = new Cursor(Horizontal ? StandardCursorType.SizeWestEast : StandardCursorType.SizeNorthSouth);
    }

    private double LabelW => string.IsNullOrEmpty(Label) ? 0 : LabelWidth > 0 ? LabelWidth : GetText(Label!, LabelFg, FontSize, false).Width + 8;

    private double ValueW
    {
        get
        {
            if (!ShowValue) return 0;
            if (ValueWidth > 0) return ValueWidth;
            double a = GetText(FormatValue(Minimum), TextFg, FontSize).Width;
            double b = GetText(FormatValue(Maximum), TextFg, FontSize).Width;
            return Math.Max(a, b) + 8;
        }
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize) =>
        Horizontal
            ? new Size(LabelW + 100 + ValueW, Math.Max(ThumbLong + 2, LineH))
            : new Size(Math.Max(28, ThumbLong + 6), 100 + (ShowValue ? LineH : 0) + (string.IsNullOrEmpty(Label) ? 0 : LineH));

    /// <summary>Track line: start point (Minimum), end point (Maximum).</summary>
    private (Point a, Point b) TrackLine()
    {
        var s = Bounds.Size;
        if (Horizontal)
        {
            double x0 = LabelW + ThumbShort / 2, x1 = s.Width - ValueW - ThumbShort / 2;
            return (new Point(x0, s.Height / 2), new Point(Math.Max(x0 + 1, x1), s.Height / 2));
        }
        double top = (string.IsNullOrEmpty(Label) ? 0 : LineH) + ThumbShort / 2;
        double bot = s.Height - (ShowValue ? LineH : 0) - ThumbShort / 2;
        return (new Point(s.Width / 2, Math.Max(top + 1, bot)), new Point(s.Width / 2, top));
    }

    private Point PosOf(double frac)
    {
        var (a, b) = TrackLine();
        return new Point(a.X + (b.X - a.X) * frac, a.Y + (b.Y - a.Y) * frac);
    }

    private Rect ThumbRect(double frac)
    {
        var p = PosOf(frac);
        return Horizontal
            ? new Rect(p.X - ThumbShort / 2, p.Y - ThumbLong / 2, ThumbShort, ThumbLong)
            : new Rect(p.X - ThumbLong / 2, p.Y - ThumbShort / 2, ThumbLong, ThumbShort);
    }

    /// <inheritdoc />
    protected override double DragDistance(Point from, Point to)
    {
        var (a, b) = TrackLine();
        double len = Math.Max(1, Horizontal ? b.X - a.X : a.Y - b.Y);
        double px = Horizontal ? to.X - from.X : from.Y - to.Y;
        return px / len * Math.Max(1, DragPixels); // 1:1 tracking with the thumb
    }

    /// <inheritdoc />
    protected override bool CanStartDrag(Point p)
    {
        var (a, b) = TrackLine();
        var r = new Rect(new Point(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y)), new Point(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)))
            .Inflate(ThumbLong / 2 + 2);
        return r.Contains(p);
    }

    /// <inheritdoc />
    protected override double? ValueAtPoint(Point p)
    {
        if (ThumbRect(Fraction).Inflate(2).Contains(p)) return null;
        var (a, b) = TrackLine();
        double frac = Horizontal ? (p.X - a.X) / Math.Max(1, b.X - a.X) : (a.Y - p.Y) / Math.Max(1, a.Y - b.Y);
        return Minimum + Math.Clamp(frac, 0, 1) * (Maximum - Minimum);
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        var s = Bounds.Size;
        if (s.Width < 8 || s.Height < 8) return;
        var (a, b) = TrackLine();
        double gt = GrooveThickness;
        double f = Fraction;

        // Groove
        var groove = Horizontal
            ? new Rect(a.X - gt / 2, a.Y - gt / 2, b.X - a.X + gt, gt)
            : new Rect(a.X - gt / 2, b.Y - gt / 2, gt, a.Y - b.Y + gt);
        context.DrawRectangle(GrooveBrush ?? FallbackGroove, Pen(Track, 1), new RoundedRect(groove, gt / 2));

        // Fill
        double f0 = IsBipolar ? 0.5 : 0;
        var p0 = PosOf(Math.Min(f0, f));
        var p1 = PosOf(Math.Max(f0, f));
        var fill = Horizontal
            ? new Rect(p0.X, a.Y - gt / 2, p1.X - p0.X, gt)
            : new Rect(a.X - gt / 2, p1.Y, gt, p0.Y - p1.Y);
        if (fill.Width > 0.1 && fill.Height > 0.1)
            context.DrawRectangle(Accent, null, new RoundedRect(fill, gt / 2));
        if (IsBipolar)
        {
            var c = PosOf(0.5);
            if (Horizontal) context.DrawLine(Pen(Track, 1), new Point(c.X, a.Y - gt - 2), new Point(c.X, a.Y + gt + 2));
            else context.DrawLine(Pen(Track, 1), new Point(a.X - gt - 2, c.Y), new Point(a.X + gt + 2, c.Y));
        }

        // Thumb
        var tr = ThumbRect(f);
        bool hot = IsPointerOver || IsDragging;
        if (IsFocused && PseudoClasses.Contains(":focus-visible"))
            context.DrawRectangle(null, Pen(FocusBrush ?? FallbackFocus, 1), new RoundedRect(tr.Inflate(2.5), 3.5));
        context.DrawRectangle(ThumbBrush ?? FallbackThumb, Pen(hot ? Accent : ThumbBorderBrush ?? FallbackThumbBorder, 1), new RoundedRect(tr, 2));
        var cpen = Pen(IsDragging ? Accent : ThumbBorderBrush ?? FallbackThumbBorder, 1.2);
        if (Horizontal) context.DrawLine(cpen, new Point(tr.Center.X, tr.Top + 4), new Point(tr.Center.X, tr.Bottom - 4));
        else context.DrawLine(cpen, new Point(tr.Left + 4, tr.Center.Y), new Point(tr.Right - 4, tr.Center.Y));

        // Text
        if (!string.IsNullOrEmpty(Label))
        {
            var ft = GetText(Label!, LabelFg, FontSize, mono: false);
            if (Horizontal) context.DrawText(ft, new Point(0, (s.Height - ft.Height) / 2));
            else context.DrawText(ft, new Point((s.Width - ft.Width) / 2, 0));
        }
        if (ShowValue)
        {
            var ft = GetText(FormatValue(Value), IsDragging ? Accent : TextFg, FontSize, mono: true, bold: IsDragging);
            if (Horizontal) context.DrawText(ft, new Point(s.Width - ft.Width, (s.Height - ft.Height) / 2));
            else context.DrawText(ft, new Point((s.Width - ft.Width) / 2, s.Height - LineH));
        }
    }
}
