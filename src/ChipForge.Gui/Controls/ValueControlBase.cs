using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;

namespace ChipForge.Gui.Controls;

/// <summary>
/// Base class for continuous value widgets (<see cref="Knob"/>, <see cref="Fader"/>).
/// Implements the shared interaction model: relative drag (Shift = fine), mouse wheel,
/// double-click reset, keyboard stepping and a <see cref="ValueCommitted"/> event.
/// </summary>
public abstract partial class ValueControlBase : WidgetBase
{
    /// <summary>Current value (two-way by default). Coerced into [Minimum, Maximum] and snapped to <see cref="Step"/>.</summary>
    [GeneratedStyledProperty(DefaultBindingMode = BindingMode.TwoWay, CoerceMethodName = nameof(CoerceValueCore))]
    public partial double Value { get; set; }

    /// <summary>Lower bound.</summary>
    [GeneratedStyledProperty(DefaultValue = 0.0)]
    public partial double Minimum { get; set; }

    /// <summary>Upper bound.</summary>
    [GeneratedStyledProperty(DefaultValue = 1.0)]
    public partial double Maximum { get; set; }

    /// <summary>Value restored on double-click.</summary>
    [GeneratedStyledProperty(DefaultValue = 0.0)]
    public partial double DefaultValue { get; set; }

    /// <summary>Snap increment (0 = continuous; e.g. 1 for 0–15 SID nibbles).</summary>
    [GeneratedStyledProperty(DefaultValue = 0.0)]
    public partial double Step { get; set; }

    /// <summary>When true the value arc/fill is drawn from the centre of the range.</summary>
    [GeneratedStyledProperty]
    public partial bool IsBipolar { get; set; }

    /// <summary>Caption text.</summary>
    [GeneratedStyledProperty]
    public partial string? Label { get; set; }

    /// <summary>.NET numeric format string for the readout (e.g. "0", "+0.00;-0.00;0.00", "0'%'").</summary>
    [GeneratedStyledProperty]
    public partial string? ValueFormat { get; set; }

    /// <summary>Show the formatted value readout.</summary>
    [GeneratedStyledProperty(DefaultValue = true)]
    public partial bool ShowValue { get; set; }

    /// <summary>Pixels of drag travel for the full range (default 200).</summary>
    [GeneratedStyledProperty(DefaultValue = 200.0)]
    public partial double DragPixels { get; set; }

    /// <summary>Custom formatter; takes precedence over <see cref="ValueFormat"/>.</summary>
    public Func<double, string>? ValueFormatter
    {
        get => _formatter;
        set { _formatter = value; InvalidateVisual(); }
    }

    /// <summary>Raised after a user gesture finished (drag end, wheel, key, reset). Argument = new value.</summary>
    public event EventHandler<double>? ValueCommitted;

    /// <summary>True while the user drags the control.</summary>
    public bool IsDragging => _dragging;

    private Func<double, string>? _formatter;
    private bool _dragging;
    private double _dragRaw;
    private Point _lastPt;

    static ValueControlBase()
    {
        FocusableProperty.OverrideDefaultValue<ValueControlBase>(true);
        AffectsRender<ValueControlBase>(ValueProperty, MinimumProperty, MaximumProperty, IsBipolarProperty,
            LabelProperty, ValueFormatProperty, ShowValueProperty, IsPointerOverProperty, IsFocusedProperty, IsEnabledProperty);
        AffectsMeasure<ValueControlBase>(LabelProperty, ShowValueProperty);
    }

    private static double CoerceValueCore(AvaloniaObject o, double v) => ((ValueControlBase)o).Normalize(v);

    /// <summary>Clamps to range and snaps to <see cref="Step"/>.</summary>
    protected double Normalize(double v)
    {
        double min = Minimum, max = Math.Max(Minimum, Maximum);
        if (double.IsNaN(v)) v = min;
        if (Step > 0)
            v = min + Math.Round((v - min) / Step) * Step;
        return Math.Clamp(v, min, max);
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MinimumProperty || change.Property == MaximumProperty || change.Property == StepProperty)
            CoerceValue(ValueProperty);
    }

    /// <summary>Value normalised to 0..1.</summary>
    protected double Fraction
    {
        get
        {
            double range = Maximum - Minimum;
            return range <= 0 ? 0 : Math.Clamp((Value - Minimum) / range, 0, 1);
        }
    }

    /// <summary>Formats a value using <see cref="ValueFormatter"/> / <see cref="ValueFormat"/>.</summary>
    public string FormatValue(double v)
    {
        if (_formatter is not null) return _formatter(v);
        if (!string.IsNullOrEmpty(ValueFormat)) return v.ToString(ValueFormat, CultureInfo.InvariantCulture);
        return Step >= 1 || (Maximum - Minimum) >= 100
            ? v.ToString("0", CultureInfo.InvariantCulture)
            : v.ToString("0.00", CultureInfo.InvariantCulture);
    }

    private double SmallStep => Step > 0 ? Step : (Maximum - Minimum) / 100.0;

    /// <summary>Raises <see cref="ValueCommitted"/>.</summary>
    protected void Commit() => ValueCommitted?.Invoke(this, Value);

    /// <summary>Whether a press at <paramref name="p"/> may start an interaction (default: anywhere).</summary>
    protected virtual bool CanStartDrag(Point p) => true;

    /// <summary>Optional absolute value for a press position (e.g. fader track click). Null = relative drag only.</summary>
    protected virtual double? ValueAtPoint(Point p) => null;

    /// <summary>Signed drag distance in pixels between two points (positive = increase). Default: vertical.</summary>
    protected virtual double DragDistance(Point from, Point to) => from.Y - to.Y;

    /// <inheritdoc />
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var pt = e.GetCurrentPoint(this);
        if (!pt.Properties.IsLeftButtonPressed || !IsEnabled || !CanStartDrag(pt.Position))
            return;
        Focus(NavigationMethod.Pointer);
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            _dragging = false;
            PseudoClasses.Set(":pressed", false);
            SetCurrentValue(ValueProperty, DefaultValue);
            Commit();
            return;
        }
        if (ValueAtPoint(pt.Position) is double abs)
            SetCurrentValue(ValueProperty, abs);
        _dragging = true;
        _dragRaw = Value;
        _lastPt = pt.Position;
        e.Pointer.Capture(this);
        PseudoClasses.Set(":pressed", true);
        InvalidateVisual();
    }

    /// <inheritdoc />
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging) return;
        var p = e.GetPosition(this);
        double px = DragDistance(_lastPt, p);
        _lastPt = p;
        double factor = (e.KeyModifiers & KeyModifiers.Shift) != 0 ? 0.1 : 1.0;
        double range = Maximum - Minimum;
        _dragRaw = Math.Clamp(_dragRaw + px / Math.Max(1, DragPixels) * range * factor, Minimum, Maximum);
        SetCurrentValue(ValueProperty, _dragRaw);
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging) return;
        EndDrag(e.Pointer);
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_dragging) EndDrag(null);
    }

    private void EndDrag(IPointer? pointer)
    {
        _dragging = false;
        pointer?.Capture(null);
        PseudoClasses.Set(":pressed", false);
        InvalidateVisual();
        Commit();
    }

    /// <inheritdoc />
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (!IsEnabled) return;
        double d = e.Delta.Y != 0 ? e.Delta.Y : e.Delta.X;
        if (d == 0) return;
        double step = SmallStep;
        if (Step <= 0 && (e.KeyModifiers & KeyModifiers.Shift) != 0) step *= 0.1;
        SetCurrentValue(ValueProperty, Value + Math.Sign(d) * step);
        Commit();
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!IsEnabled) return;
        double step = SmallStep;
        if (Step <= 0 && (e.KeyModifiers & KeyModifiers.Shift) != 0) step *= 0.1;
        double big = Step > 0 ? Math.Max(Step, Math.Round((Maximum - Minimum) / 10 / Step) * Step) : (Maximum - Minimum) / 10;
        double? nv = e.Key switch
        {
            Key.Up or Key.Right => Value + step,
            Key.Down or Key.Left => Value - step,
            Key.PageUp => Value + big,
            Key.PageDown => Value - big,
            Key.Home => Minimum,
            Key.End => Maximum,
            _ => null
        };
        if (nv is double v)
        {
            SetCurrentValue(ValueProperty, v);
            Commit();
            e.Handled = true;
        }
    }
}
