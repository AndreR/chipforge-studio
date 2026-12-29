using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;

namespace ChipForge.Gui.Controls;

/// <summary>
/// Compact "◂ value ▸" integer stepper. Arrow click (with auto-repeat), mouse wheel,
/// arrow keys and double-click on the value to reset to <see cref="DefaultValue"/>.
/// </summary>
public partial class ValueStepper : WidgetBase
{
    private static readonly IImmutableSolidColorBrush FallbackBg = new ImmutableSolidColorBrush(Color.Parse("#0B0D11"));
    private static readonly IImmutableSolidColorBrush FallbackBorder = new ImmutableSolidColorBrush(Color.Parse("#343B47"));
    private static readonly IImmutableSolidColorBrush FallbackHover = new ImmutableSolidColorBrush(Color.Parse("#232833"));

    /// <summary>Current value (two-way). Coerced to [Minimum, Maximum].</summary>
    [GeneratedStyledProperty(DefaultBindingMode = BindingMode.TwoWay, CoerceMethodName = nameof(CoerceValueCore))]
    public partial int Value { get; set; }

    /// <summary>Lower bound.</summary>
    [GeneratedStyledProperty(DefaultValue = 0)]
    public partial int Minimum { get; set; }

    /// <summary>Upper bound.</summary>
    [GeneratedStyledProperty(DefaultValue = 10)]
    public partial int Maximum { get; set; }

    /// <summary>Value restored on double-click.</summary>
    [GeneratedStyledProperty(DefaultValue = 0)]
    public partial int DefaultValue { get; set; }

    /// <summary>.NET format string for the value (used when <see cref="Formatter"/> is null).</summary>
    [GeneratedStyledProperty]
    public partial string? ValueFormat { get; set; }

    /// <summary>Background fill.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? Background { get; set; }

    /// <summary>Outline.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? BorderBrush { get; set; }

    /// <summary>Hover fill for the arrow buttons.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? HoverBrush { get; set; }

    /// <summary>Corner radius.</summary>
    [GeneratedStyledProperty(DefaultValue = 4.0)]
    public partial double CornerRadius { get; set; }

    /// <summary>Custom formatter (takes precedence over <see cref="ValueFormat"/>).</summary>
    public Func<int, string>? Formatter
    {
        get => _formatter;
        set { _formatter = value; InvalidateMeasure(); InvalidateVisual(); }
    }

    /// <summary>Raised after a user change (arrow, wheel, key, reset).</summary>
    public event EventHandler<int>? ValueCommitted;

    /// <summary>Formatter for octave shift: "−2 Oct", "±0 Oct", "+1 Oct".</summary>
    public static readonly Func<int, string> OctaveFormatter =
        v => v == 0 ? "±0 Oct" : v < 0 ? $"\u2212{-v} Oct" : $"+{v} Oct";

    /// <summary>Formatter for multispeed: 0 → "0.5×", n → "n×".</summary>
    public static readonly Func<int, string> MultispeedFormatter =
        v => v == 0 ? "0.5×" : $"{v}×";

    private Func<int, string>? _formatter;
    private int _hoverZone; // -1 left, 0 none/center, 1 right
    private int _pressZone;
    private DispatcherTimer? _repeat;

    private const double ArrowW = 18;

    static ValueStepper()
    {
        FocusableProperty.OverrideDefaultValue<ValueStepper>(true);
        FontSizeProperty.OverrideDefaultValue<ValueStepper>(11.5);
        AffectsRender<ValueStepper>(ValueProperty, MinimumProperty, MaximumProperty, ValueFormatProperty, BackgroundProperty,
            BorderBrushProperty, HoverBrushProperty, CornerRadiusProperty, IsFocusedProperty, IsEnabledProperty);
        AffectsMeasure<ValueStepper>(MinimumProperty, MaximumProperty, ValueFormatProperty);
    }

    private static int CoerceValueCore(AvaloniaObject o, int v)
    {
        var s = (ValueStepper)o;
        return Math.Clamp(v, s.Minimum, Math.Max(s.Minimum, s.Maximum));
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MinimumProperty || change.Property == MaximumProperty)
            CoerceValue(ValueProperty);
    }

    /// <summary>Formats a value for display.</summary>
    public string FormatValue(int v) =>
        _formatter?.Invoke(v) ?? (string.IsNullOrEmpty(ValueFormat) ? v.ToString(CultureInfo.InvariantCulture) : v.ToString(ValueFormat, CultureInfo.InvariantCulture));

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        double w = 0;
        foreach (int v in new[] { Minimum, Maximum, DefaultValue })
            w = Math.Max(w, GetText(FormatValue(v), TextFg, FontSize).Width);
        return new Size(ArrowW * 2 + w + 12, 24);
    }

    private int ZoneAt(Point p) => p.X < ArrowW ? -1 : p.X > Bounds.Width - ArrowW ? 1 : 0;

    private void Change(int delta)
    {
        int old = Value;
        SetCurrentValue(ValueProperty, Value + delta);
        if (Value != old) ValueCommitted?.Invoke(this, Value);
    }

    /// <inheritdoc />
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        int z = ZoneAt(e.GetPosition(this));
        if (z != _hoverZone) { _hoverZone = z; InvalidateVisual(); }
    }

    /// <inheritdoc />
    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hoverZone = 0;
        InvalidateVisual();
    }

    /// <inheritdoc />
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || !IsEnabled) return;
        Focus(NavigationMethod.Pointer);
        e.Handled = true;
        int z = ZoneAt(e.GetPosition(this));
        if (z == 0)
        {
            if (e.ClickCount == 2 && Value != DefaultValue)
            {
                SetCurrentValue(ValueProperty, DefaultValue);
                ValueCommitted?.Invoke(this, Value);
            }
            return;
        }
        _pressZone = z;
        Change(z);
        var repeat = _repeat ??= CreateRepeatTimer();
        repeat.Stop();
        repeat.Interval = TimeSpan.FromMilliseconds(420);
        repeat.Start();
        InvalidateVisual();
    }

    private DispatcherTimer CreateRepeatTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        timer.Tick += OnRepeatTick;
        return timer;
    }

    private void OnRepeatTick(object? sender, EventArgs e)
    {
        if (_repeat is null || _pressZone == 0 || !IsEnabled)
        {
            _repeat?.Stop();
            return;
        }
        _repeat.Interval = TimeSpan.FromMilliseconds(90);
        Change(_pressZone);
    }

    /// <inheritdoc />
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        StopRepeat();
    }

    /// <inheritdoc />
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        StopRepeat();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopRepeat();
        base.OnDetachedFromVisualTree(e);
    }

    private void StopRepeat()
    {
        _repeat?.Stop();
        if (_pressZone != 0) { _pressZone = 0; InvalidateVisual(); }
    }

    /// <inheritdoc />
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (!IsEnabled) return;
        double d = e.Delta.Y != 0 ? e.Delta.Y : e.Delta.X;
        if (d == 0) return;
        Change(Math.Sign(d));
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!IsEnabled) return;
        switch (e.Key)
        {
            case Key.Up or Key.Right: Change(1); e.Handled = true; break;
            case Key.Down or Key.Left: Change(-1); e.Handled = true; break;
            case Key.Home: Change(Minimum - Value); e.Handled = true; break;
            case Key.End: Change(Maximum - Value); e.Handled = true; break;
        }
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        var s = Bounds.Size;
        if (s.Width < ArrowW * 2 || s.Height < 8) return;
        double cr = CornerRadius;
        var border = IsFocused && PseudoClasses.Contains(":focus-visible") ? Accent : BorderBrush ?? FallbackBorder;
        var outer = new Rect(s).Deflate(0.5);
        context.DrawRectangle(Background ?? FallbackBg, Pen(border, 1), new RoundedRect(outer, cr));

        var hover = HoverBrush ?? FallbackHover;
        if (_hoverZone == -1 || _pressZone == -1)
            context.DrawRectangle(hover, null, new RoundedRect(new Rect(1, 1, ArrowW - 1, s.Height - 2), new CornerRadius(cr - 0.5, 0, 0, cr - 0.5)));
        if (_hoverZone == 1 || _pressZone == 1)
            context.DrawRectangle(hover, null, new RoundedRect(new Rect(s.Width - ArrowW, 1, ArrowW - 1, s.Height - 2), new CornerRadius(0, cr - 0.5, cr - 0.5, 0)));

        bool canDec = Value > Minimum && IsEnabled, canInc = Value < Maximum && IsEnabled;
        DrawArrow(context, new Point(ArrowW / 2, s.Height / 2), -1, canDec ? (_pressZone == -1 ? Accent : TextFg) : Track);
        DrawArrow(context, new Point(s.Width - ArrowW / 2, s.Height / 2), 1, canInc ? (_pressZone == 1 ? Accent : TextFg) : Track);

        var ft = GetText(FormatValue(Value), IsEnabled ? TextFg : LabelFg, FontSize);
        context.DrawText(ft, new Point((s.Width - ft.Width) / 2, (s.Height - ft.Height) / 2));
    }

    private static readonly StreamGeometry LeftTri = StreamGeometry.Parse("M 2.5,-4 L -2.5,0 L 2.5,4 Z");
    private static readonly StreamGeometry RightTri = StreamGeometry.Parse("M -2.5,-4 L 2.5,0 L -2.5,4 Z");

    private static void DrawArrow(DrawingContext ctx, Point c, int dir, IBrush brush)
    {
        using (ctx.PushTransform(Matrix.CreateTranslation(c.X, c.Y)))
            ctx.DrawGeometry(brush, null, dir < 0 ? LeftTri : RightTri);
    }
}
