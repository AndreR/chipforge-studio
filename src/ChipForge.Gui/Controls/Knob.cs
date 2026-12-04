using System;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace ChipForge.Gui.Controls;

/// <summary>
/// Arc knob (Vital/Bitwig style): 270° track arc, accent value arc (bipolar from 12 o'clock),
/// pointer line, value readout and caption. Vertical drag, Shift = fine, wheel, double-click reset.
/// </summary>
public partial class Knob : ValueControlBase
{
    private static readonly IImmutableSolidColorBrush FallbackDisk = new ImmutableSolidColorBrush(Color.Parse("#222731"));
    private static readonly IImmutableSolidColorBrush FallbackDiskBorder = new ImmutableSolidColorBrush(Color.Parse("#0B0D11"));
    private static readonly IImmutableSolidColorBrush FallbackPointer = new ImmutableSolidColorBrush(Color.Parse("#E6E9EF"));
    private static readonly IImmutableSolidColorBrush FallbackFocus = new ImmutableSolidColorBrush(Color.Parse("#80FF9F2E"));

    /// <summary>Knob disk (cap) fill.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? DiskBrush { get; set; }

    /// <summary>Knob disk outline.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? DiskBorderBrush { get; set; }

    /// <summary>Pointer line brush.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? PointerBrush { get; set; }

    /// <summary>Focus ring brush (drawn when :focus-visible).</summary>
    [GeneratedStyledProperty]
    public partial IBrush? FocusBrush { get; set; }

    /// <summary>Arc stroke thickness.</summary>
    [GeneratedStyledProperty(DefaultValue = 3.5)]
    public partial double ArcThickness { get; set; }

    private const double StartDeg = 135, SweepDeg = 270;

    private Size _geoSize;
    private Point _center;
    private double _radius;
    private StreamGeometry? _trackGeo;

    static Knob()
    {
        AffectsRender<Knob>(DiskBrushProperty, DiskBorderBrushProperty, PointerBrushProperty, FocusBrushProperty, ArcThicknessProperty);
        CursorProperty.OverrideDefaultValue<Knob>(new Cursor(StandardCursorType.SizeNorthSouth));
    }

    private double LineH => Math.Ceiling(FontSize * 1.3);

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        double extra = (ShowValue ? LineH : 0) + (string.IsNullOrEmpty(Label) ? 0 : LineH);
        return new Size(52, 42 + extra);
    }

    private void UpdateGeometry()
    {
        var size = Bounds.Size;
        double textH = (ShowValue ? LineH : 0) + (string.IsNullOrEmpty(Label) ? 0 : LineH);
        double knobArea = Math.Max(8, Math.Min(size.Width, size.Height - textH));
        _radius = knobArea / 2 - ArcThickness / 2 - 1;
        _center = new Point(size.Width / 2, knobArea / 2 + 1);
        if (_geoSize == size && _trackGeo is not null) return;
        _geoSize = size;
        _trackGeo = Arc(_center, _radius, StartDeg, SweepDeg);
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ArcThicknessProperty || change.Property == LabelProperty ||
            change.Property == ShowValueProperty || change.Property == FontSizeProperty)
            _trackGeo = null;
    }

    /// <inheritdoc />
    protected override bool CanStartDrag(Point p)
    {
        UpdateGeometry();
        var d = p - _center;
        return Math.Sqrt(d.X * d.X + d.Y * d.Y) <= _radius + ArcThickness + 3;
    }

    internal static StreamGeometry Arc(Point c, double r, double startDeg, double sweepDeg)
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        double a0 = startDeg * Math.PI / 180, a1 = (startDeg + sweepDeg) * Math.PI / 180;
        ctx.BeginFigure(new Point(c.X + r * Math.Cos(a0), c.Y + r * Math.Sin(a0)), false);
        ctx.ArcTo(new Point(c.X + r * Math.Cos(a1), c.Y + r * Math.Sin(a1)), new Size(r, r), 0,
            Math.Abs(sweepDeg) > 180, sweepDeg >= 0 ? SweepDirection.Clockwise : SweepDirection.CounterClockwise);
        ctx.EndFigure(false);
        return g;
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        if (Bounds.Width < 8 || Bounds.Height < 8) return;
        UpdateGeometry();
        double r = _radius;
        if (r < 3) return;
        double thick = ArcThickness;
        bool hot = IsPointerOver || IsDragging;

        // Focus ring
        if (IsFocused && PseudoClasses.Contains(":focus-visible"))
            context.DrawEllipse(null, Pen(FocusBrush ?? FallbackFocus, 1), _center, r + thick / 2 + 2, r + thick / 2 + 2);

        // Track
        context.DrawGeometry(null, Pen(Track, thick, PenLineCap.Round), _trackGeo!);

        // Value arc
        double f = Fraction;
        double valDeg = StartDeg + SweepDeg * f;
        double fromDeg = IsBipolar ? StartDeg + SweepDeg / 2 : StartDeg;
        double sweep = valDeg - fromDeg;
        if (Math.Abs(sweep) > 0.5)
            context.DrawGeometry(null, Pen(Accent, thick, PenLineCap.Round), Arc(_center, r, fromDeg, sweep));
        else if (IsBipolar)
            context.DrawEllipse(Accent, null, PointOn(r, valDeg), thick / 2, thick / 2);

        // Disk
        double diskR = Math.Max(2, r - thick - 2.5);
        context.DrawEllipse(DiskBrush ?? FallbackDisk, Pen(DiskBorderBrush ?? FallbackDiskBorder, 1), _center, diskR, diskR);
        if (hot)
            context.DrawEllipse(null, Pen(Accent, 1), _center, diskR - 0.5, diskR - 0.5);

        // Pointer
        context.DrawLine(Pen(PointerBrush ?? FallbackPointer, Math.Max(1.5, r * 0.11), PenLineCap.Round),
            PointOn(diskR * 0.25, valDeg), PointOn(diskR * 0.92, valDeg));

        // Readout + caption
        double y = _center.Y + r + thick / 2 + 1;
        if (ShowValue)
        {
            var ft = GetText(FormatValue(Value), IsDragging ? Accent : TextFg, FontSize, mono: true, bold: IsDragging);
            context.DrawText(ft, new Point((Bounds.Width - ft.Width) / 2, y));
            y += LineH;
        }
        if (!string.IsNullOrEmpty(Label))
        {
            var ft = GetText(Label!, LabelFg, FontSize * 0.95, mono: false);
            context.DrawText(ft, new Point((Bounds.Width - ft.Width) / 2, y));
        }
    }

    private Point PointOn(double r, double deg)
    {
        double a = deg * Math.PI / 180;
        return new Point(_center.X + r * Math.Cos(a), _center.Y + r * Math.Sin(a));
    }
}
