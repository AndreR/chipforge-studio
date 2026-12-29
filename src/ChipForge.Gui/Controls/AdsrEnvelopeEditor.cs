using System;
using Avalonia;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace ChipForge.Gui.Controls;

/// <summary>
/// Interactive SID ADSR envelope editor. Drag nodes: Attack peak (horizontal), Decay end (horizontal),
/// Sustain plateau (vertical), Release end (horizontal). Mouse wheel over a node changes it by one.
/// Instrument-display style: dark background in both themes.
/// </summary>
public partial class AdsrEnvelopeEditor : WidgetBase
{
    /// <summary>SID attack times in ms per nibble value.</summary>
    public static readonly double[] AttackMs = [2, 8, 16, 24, 38, 56, 68, 80, 100, 250, 500, 800, 1000, 3000, 5000, 8000];

    /// <summary>SID decay/release times in ms per nibble value.</summary>
    public static readonly double[] DecayReleaseMs = [6, 24, 48, 72, 114, 168, 204, 240, 300, 750, 1500, 2400, 3000, 9000, 15000, 24000];

    private static readonly IImmutableSolidColorBrush FallbackBg = new ImmutableSolidColorBrush(Color.Parse("#0A0C10"));
    private static readonly IImmutableSolidColorBrush FallbackGrid = new ImmutableSolidColorBrush(Color.Parse("#1A1F28"));
    private static readonly IImmutableSolidColorBrush FallbackBorder = new ImmutableSolidColorBrush(Color.Parse("#262D38"));

    /// <summary>Attack 0–15 (two-way).</summary>
    [GeneratedStyledProperty(DefaultValue = 1, DefaultBindingMode = BindingMode.TwoWay, CoerceMethodName = nameof(CoerceNibble))]
    public partial int Attack { get; set; }

    /// <summary>Decay 0–15 (two-way).</summary>
    [GeneratedStyledProperty(DefaultValue = 9, DefaultBindingMode = BindingMode.TwoWay, CoerceMethodName = nameof(CoerceNibble))]
    public partial int Decay { get; set; }

    /// <summary>Sustain 0–15 (two-way).</summary>
    [GeneratedStyledProperty(DefaultValue = 10, DefaultBindingMode = BindingMode.TwoWay, CoerceMethodName = nameof(CoerceNibble))]
    public partial int Sustain { get; set; }

    /// <summary>Release 0–15 (two-way).</summary>
    [GeneratedStyledProperty(DefaultValue = 6, DefaultBindingMode = BindingMode.TwoWay, CoerceMethodName = nameof(CoerceNibble))]
    public partial int Release { get; set; }

    /// <summary>Display background (default ScopeBg #0A0C10).</summary>
    [GeneratedStyledProperty]
    public partial IBrush? Background { get; set; }

    /// <summary>Grid line brush.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? GridBrush { get; set; }

    /// <summary>Frame outline brush.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? BorderBrush { get; set; }

    /// <summary>When false the editor is display-only.</summary>
    [GeneratedStyledProperty(DefaultValue = true)]
    public partial bool IsEditable { get; set; }

    /// <summary>Show the bottom caption line "A 1·8ms  D 9·300ms  S 10·67%  R 6·204ms".</summary>
    [GeneratedStyledProperty(DefaultValue = true)]
    public partial bool ShowCaption { get; set; }

    /// <summary>Raised continuously while the user drags/wheels a node (after the property changed).</summary>
    public event EventHandler? EnvelopeChanged;

    /// <summary>Raised once when a drag ends or after a wheel step.</summary>
    public event EventHandler? EnvelopeCommitted;

    /// <summary>Packed AD byte (attack high nibble, decay low nibble).</summary>
    public byte AdByte => (byte)((Attack << 4) | Decay);

    /// <summary>Packed SR byte (sustain high nibble, release low nibble).</summary>
    public byte SrByte => (byte)((Sustain << 4) | Release);

    private enum Node { None, Attack, DecaySustain, SustainLine, GateRelease }
    private static readonly Node[] CornerNodes = [Node.Attack, Node.DecaySustain, Node.GateRelease];

    private Node _hover = Node.None, _drag = Node.None;
    private Point _dragStartPos;
    private int _dragStartA, _dragStartD, _dragStartS, _dragStartR;

    // layout cache (computed per render / hit test)
    private double _x0, _gw, _padTop, _gh, _baseY, _xA, _xD, _xS, _xR, _ySus;

    // render caches (invalidated only when relevant visual inputs change)
    private Color _cachedAccentColor, _cachedLabelColor;
    private bool _cachedDimmed;
    private IImmutableSolidColorBrush? _cachedGateBrush, _cachedHoverHaloBrush;
    private IPen? _cachedGlowPen;
    private IBrush? _cachedFillBrush;
    private StreamGeometry? _cachedLineGeo, _cachedFillGeo;
    private int _geoA = -1, _geoD = -1, _geoS = -1, _geoR = -1;
    private double _geoW = -1, _geoH = -1;
    private bool _geoShowCaption;
    private int _capA = -1, _capD = -1, _capS = -1, _capR = -1;
    private string _capTxtA = "", _capTxtD = "", _capTxtS = "", _capTxtR = "";

    static AdsrEnvelopeEditor()
    {
        FocusableProperty.OverrideDefaultValue<AdsrEnvelopeEditor>(true);
        AffectsRender<AdsrEnvelopeEditor>(AttackProperty, DecayProperty, SustainProperty, ReleaseProperty,
            BackgroundProperty, GridBrushProperty, BorderBrushProperty, ShowCaptionProperty, IsEnabledProperty);
    }

    private static int CoerceNibble(AvaloniaObject o, int v) => Math.Clamp(v, 0, 15);

    /// <summary>Sets all four values from packed SID AD/SR register bytes.</summary>
    public void SetAdsr(byte ad, byte sr)
    {
        SetCurrentValue(AttackProperty, (ad >> 4) & 0x0F);
        SetCurrentValue(DecayProperty, ad & 0x0F);
        SetCurrentValue(SustainProperty, (sr >> 4) & 0x0F);
        SetCurrentValue(ReleaseProperty, sr & 0x0F);
    }

    /// <summary>Formats milliseconds as "8ms" / "1.5s".</summary>
    public static string FmtMs(double ms) =>
        ms >= 1000 ? $"{ms / 1000.0:0.#}s".Replace(',', '.') : $"{ms:0}ms";

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize) => new(220, 110);

    private void Layout()
    {
        double w = Bounds.Width, h = Bounds.Height;
        double padX = 12;
        _padTop = 12;
        double padBot = ShowCaption ? Math.Ceiling(FontSize * 1.3) + 10 : 10;
        _x0 = padX;
        _gw = Math.Max(20, w - padX * 2);
        _gh = Math.Max(10, h - _padTop - padBot);
        _baseY = _padTop + _gh;

        // Proportional layout across full width (Vital/Serum style, no dead space on the right)
        double aW = 0.06 + 0.24 * (Attack / 15.0);
        double dW = 0.08 + 0.26 * (Decay / 15.0);
        const double sW = 0.24;
        double rW = 0.08 + 0.26 * (Release / 15.0);
        double sum = aW + dW + sW + rW;

        _xA = _x0 + (aW / sum) * _gw;
        _xD = _xA + (dW / sum) * _gw;
        _xS = _xD + (sW / sum) * _gw;
        _xR = _x0 + _gw;
        _ySus = _baseY - Sustain / 15.0 * _gh;
    }

    private Point NodePos(Node n) => n switch
    {
        Node.Attack => new Point(_xA, _padTop),
        Node.DecaySustain => new Point(_xD, _ySus),
        Node.SustainLine => new Point((_xD + _xS) / 2, _ySus),
        Node.GateRelease => new Point(_xS, _ySus),
        _ => default
    };

    private Node HitNode(Point p)
    {
        Layout();
        Node best = Node.None;
        double bestD = 11 * 11;
        foreach (var n in CornerNodes)
        {
            var d = p - NodePos(n);
            double dd = d.X * d.X + d.Y * d.Y;
            if (dd < bestD) { bestD = dd; best = n; }
        }
        if (best == Node.None && p.X > _xD + 6 && p.X < _xS - 6 && Math.Abs(p.Y - _ySus) < 7)
            best = Node.SustainLine;
        return best;
    }

    private static Cursor CursorFor(Node n) => n switch
    {
        Node.Attack => SizeWe,
        Node.DecaySustain or Node.GateRelease => SizeAll,
        Node.SustainLine => SizeNs,
        _ => Cursor.Default
    };

    private static readonly Cursor SizeNs = new(StandardCursorType.SizeNorthSouth);
    private static readonly Cursor SizeWe = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor SizeAll = new(StandardCursorType.SizeAll);

    /// <inheritdoc />
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        if (_drag != Node.None)
        {
            Layout();
            double dx = p.X - _dragStartPos.X;
            double dy = _dragStartPos.Y - p.Y; // up = positive
            double pxPerStepX = Math.Max(4.0, (_gw * 0.25) / 15.0);
            double pxPerStepY = Math.Max(3.0, _gh / 15.0);
            bool changed = false;

            switch (_drag)
            {
                case Node.Attack:
                    changed |= SetProp(AttackProperty, _dragStartA + (int)Math.Round(dx / pxPerStepX));
                    break;
                case Node.DecaySustain:
                    changed |= SetProp(DecayProperty, _dragStartD + (int)Math.Round(dx / pxPerStepX));
                    changed |= SetProp(SustainProperty, _dragStartS + (int)Math.Round(dy / pxPerStepY));
                    break;
                case Node.SustainLine:
                    changed |= SetProp(SustainProperty, _dragStartS + (int)Math.Round(dy / pxPerStepY));
                    break;
                case Node.GateRelease:
                    // Dragging Gate-Off left expands Release; dragging right shortens Release
                    changed |= SetProp(ReleaseProperty, _dragStartR + (int)Math.Round(-dx / pxPerStepX));
                    changed |= SetProp(SustainProperty, _dragStartS + (int)Math.Round(dy / pxPerStepY));
                    break;
            }
            if (changed) EnvelopeChanged?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
            return;
        }
        if (!IsEditable || !IsEnabled) return;
        var hit = HitNode(p);
        if (hit != _hover)
        {
            _hover = hit;
            Cursor = CursorFor(hit);
            InvalidateVisual();
        }
    }

    private bool SetProp(StyledProperty<int> prop, int v)
    {
        int old = GetValue(prop);
        SetCurrentValue(prop, Math.Clamp(v, 0, 15));
        return GetValue(prop) != old;
    }

    /// <inheritdoc />
    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_drag == Node.None && _hover != Node.None)
        {
            _hover = Node.None;
            InvalidateVisual();
        }
    }

    /// <inheritdoc />
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsEditable || !IsEnabled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var pos = e.GetPosition(this);
        var hit = HitNode(pos);
        if (hit == Node.None) return;
        Focus(NavigationMethod.Pointer);
        _drag = _hover = hit;
        _dragStartPos = pos;
        _dragStartA = Attack;
        _dragStartD = Decay;
        _dragStartS = Sustain;
        _dragStartR = Release;
        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    /// <inheritdoc />
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag == Node.None) return;
        EndDrag();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndDrag();
    }

    private void EndDrag()
    {
        if (_drag == Node.None) return;
        _drag = Node.None;
        InvalidateVisual();
        EnvelopeCommitted?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc />
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (!IsEditable || !IsEnabled) return;
        var hit = HitNode(e.GetPosition(this));
        if (hit == Node.None) return;
        int step = Math.Sign(e.Delta.Y);
        bool changed = hit switch
        {
            Node.Attack => SetProp(AttackProperty, Attack + step),
            Node.DecaySustain => SetProp(DecayProperty, Decay + step),
            Node.SustainLine => SetProp(SustainProperty, Sustain + step),
            Node.GateRelease => SetProp(ReleaseProperty, Release + step),
            _ => false
        };
        if (changed)
        {
            EnvelopeChanged?.Invoke(this, EventArgs.Empty);
            EnvelopeCommitted?.Invoke(this, EventArgs.Empty);
        }
        e.Handled = true;
    }

    private string HoverTooltip(Node n) => n switch
    {
        Node.Attack => $"A {Attack} · {FmtMs(AttackMs[Attack])}",
        Node.DecaySustain => $"D {Decay} ({FmtMs(DecayReleaseMs[Decay])}) · S {Sustain} ({Sustain * 100 / 15}%)",
        Node.SustainLine => $"S {Sustain} · {Sustain * 100 / 15}%",
        Node.GateRelease => $"R {Release} ({FmtMs(DecayReleaseMs[Release])}) · S {Sustain} ({Sustain * 100 / 15}%)",
        _ => ""
    };

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w < 40 || h < 30) return;
        Layout();

        context.DrawRectangle(Background ?? FallbackBg, Pen(BorderBrush ?? FallbackBorder, 1), new RoundedRect(new Rect(0.5, 0.5, w - 1, h - 1), 6));

        var gridPen = Pen(GridBrush ?? FallbackGrid, 1);
        for (int g = 0; g <= 4; g++)
        {
            double gy = Math.Round(_padTop + _gh * g / 4.0) + 0.5;
            context.DrawLine(gridPen, new Point(_x0, gy), new Point(_x0 + _gw, gy));
        }
        double xA = Math.Round(_xA) + 0.5;
        double xD = Math.Round(_xD) + 0.5;
        context.DrawLine(gridPen, new Point(xA, _padTop), new Point(xA, _baseY));
        context.DrawLine(gridPen, new Point(xD, _padTop), new Point(xD, _baseY));

        // Subtle dashed Gate-Off vertical line at release start
        var labelColor = ColorOf(LabelFg, Colors.Gray);
        if (_cachedGateBrush is null || _cachedLabelColor != labelColor)
        {
            _cachedLabelColor = labelColor;
            _cachedGateBrush = new ImmutableSolidColorBrush(WithAlpha(labelColor, 0.45));
        }
        context.DrawLine(Pen(_cachedGateBrush, 1, dashed: true),
            new Point(Math.Round(_xS) + 0.5, _padTop), new Point(Math.Round(_xS) + 0.5, _baseY));

        var accent = Accent;
        var accentColor = ColorOf(accent, Color.Parse("#FF9F2E"));
        var dimmed = !IsEnabled;

        // Curve (attack linear, decay/release exponential-ish)
        if (_cachedLineGeo is null || _cachedFillGeo is null ||
            _geoA != Attack || _geoD != Decay || _geoS != Sustain || _geoR != Release ||
            _geoW != w || _geoH != h || _geoShowCaption != ShowCaption)
        {
            _geoA = Attack; _geoD = Decay; _geoS = Sustain; _geoR = Release;
            _geoW = w; _geoH = h; _geoShowCaption = ShowCaption;
            var line = new StreamGeometry();
            var fill = new StreamGeometry();
            BuildCurve(line, closed: false);
            BuildCurve(fill, closed: true);
            _cachedLineGeo = line;
            _cachedFillGeo = fill;
        }

        if (_cachedGlowPen is null || _cachedHoverHaloBrush is null || _cachedAccentColor != accentColor)
        {
            _cachedGlowPen = new ImmutablePen(new ImmutableSolidColorBrush(WithAlpha(accentColor, 0.22)), 6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            _cachedHoverHaloBrush = new ImmutableSolidColorBrush(WithAlpha(accentColor, 0.25));
        }
        if (_cachedFillBrush is null || _cachedAccentColor != accentColor || _cachedDimmed != dimmed)
        {
            _cachedAccentColor = accentColor;
            _cachedDimmed = dimmed;
            _cachedFillBrush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(WithAlpha(accentColor, dimmed ? 0.15 : 0.35), 0), new GradientStop(WithAlpha(accentColor, 0.02), 1) }
            };
        }

        context.DrawGeometry(_cachedFillBrush, null, _cachedFillGeo);
        if (!dimmed)
            context.DrawGeometry(null, _cachedGlowPen, _cachedLineGeo);
        context.DrawGeometry(null, Pen(dimmed ? LabelFg : accent, 2, PenLineCap.Round), _cachedLineGeo);

        // 3 corner nodes directly on the envelope vertices (Attack peak, Decay/Sustain, Gate-Off/Release)
        var nodeFill = Background ?? FallbackBg;
        var active = _drag != Node.None ? _drag : _hover;
        foreach (var n in CornerNodes)
        {
            var p = NodePos(n);
            bool hot = n == active || (active == Node.SustainLine && n is Node.DecaySustain or Node.GateRelease);
            double r = hot ? 5.5 : 4;
            if (hot)
                context.DrawEllipse(_cachedHoverHaloBrush, null, p, 9, 9);
            context.DrawEllipse(hot ? accent : nodeFill, Pen(dimmed ? LabelFg : accent, 1.6), p, r, r);
        }

        // Hover/drag tooltip label near node
        if (active != Node.None)
        {
            var ft = GetText(HoverTooltip(active), TextFg, FontSize, mono: true, bold: true);
            var p = NodePos(active);
            double tx = Math.Clamp(p.X - ft.Width / 2, 4, w - ft.Width - 4);
            double ty = p.Y - ft.Height - 10;
            if (ty < 2) ty = p.Y + 10;
            var bg = new Rect(tx - 4, ty - 1, ft.Width + 8, ft.Height + 2);
            context.DrawRectangle(Background ?? FallbackBg, Pen(accent, 1), new RoundedRect(bg, 3));
            context.DrawText(ft, new Point(tx, ty));
        }

        if (ShowCaption)
        {
            if (_capA != Attack) { _capA = Attack; _capTxtA = $"A {Attack} · {FmtMs(AttackMs[Attack])}"; }
            if (_capD != Decay) { _capD = Decay; _capTxtD = $"D {Decay} · {FmtMs(DecayReleaseMs[Decay])}"; }
            if (_capS != Sustain) { _capS = Sustain; _capTxtS = $"S {Sustain} · {Sustain * 100 / 15}%"; }
            if (_capR != Release) { _capR = Release; _capTxtR = $"R {Release} · {FmtMs(DecayReleaseMs[Release])}"; }

            double y = _baseY + 5;
            double x = _x0;
            if (DrawCaptionItem(context, _capTxtA, active == Node.Attack, accent, w, ref x, y)
                && DrawCaptionItem(context, _capTxtD, active == Node.DecaySustain, accent, w, ref x, y)
                && DrawCaptionItem(context, _capTxtS, active is Node.DecaySustain or Node.SustainLine or Node.GateRelease, accent, w, ref x, y))
            {
                DrawCaptionItem(context, _capTxtR, active == Node.GateRelease, accent, w, ref x, y);
            }
        }
    }

    private bool DrawCaptionItem(DrawingContext context, string txt, bool hot, IBrush accent, double w, ref double x, double y)
    {
        var ft = GetText(txt, hot ? accent : LabelFg, FontSize * 0.95, mono: true, bold: hot);
        if (x + ft.Width > w - 4) return false;
        context.DrawText(ft, new Point(x, y));
        x += ft.Width + 12;
        return true;
    }

    private void BuildCurve(StreamGeometry g, bool closed)
    {
        using var c = g.Open();
        c.BeginFigure(new Point(_x0, _baseY), closed);
        c.LineTo(new Point(_xA, _padTop));
        double dx = _xD - _xA;
        c.CubicBezierTo(new Point(_xA + dx * 0.2, _padTop + (_ySus - _padTop) * 0.8), new Point(_xA + dx * 0.45, _ySus), new Point(_xD, _ySus));
        c.LineTo(new Point(_xS, _ySus));
        double rx = _xR - _xS;
        c.CubicBezierTo(new Point(_xS + rx * 0.2, _ySus + (_baseY - _ySus) * 0.8), new Point(_xS + rx * 0.45, _baseY), new Point(_xR, _baseY));
        if (closed) c.LineTo(new Point(_x0, _baseY));
        c.EndFigure(closed);
    }
}
