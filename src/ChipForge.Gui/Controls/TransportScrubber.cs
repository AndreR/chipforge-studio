using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace ChipForge.Gui.Controls;

/// <summary>
/// Timeline scrubber with adaptive time ticks, section markers (S1, S2 …), loop region and playhead.
/// Click/drag seeks (raises <see cref="SeekRequested"/> on release), drag loop handles to change the loop,
/// Shift+drag defines a new loop, double-click inside the loop clears it.
/// </summary>
public partial class TransportScrubber : WidgetBase
{
    private static readonly IImmutableSolidColorBrush FallbackGroove = new ImmutableSolidColorBrush(Color.Parse("#0B0D11"));
    private static readonly IImmutableSolidColorBrush FallbackBuffered = new ImmutableSolidColorBrush(Color.Parse("#38DCE5F3"));
    private static readonly IImmutableSolidColorBrush FallbackPlayed = new ImmutableSolidColorBrush(Color.Parse("#59FF9F2E"));
    private static readonly IImmutableSolidColorBrush FallbackLoop = new ImmutableSolidColorBrush(Color.Parse("#2EFF9F2E"));
    private static readonly IImmutableSolidColorBrush FallbackPlayhead = new ImmutableSolidColorBrush(Color.Parse("#E6E9EF"));
    private static readonly IImmutableSolidColorBrush FallbackSection = new ImmutableSolidColorBrush(Color.Parse("#4DA3FF"));
    private static readonly IImmutableSolidColorBrush FallbackTick = new ImmutableSolidColorBrush(Color.Parse("#343B47"));

    /// <summary>Total duration in seconds.</summary>
    [GeneratedStyledProperty(DefaultValue = 0.0)]
    public partial double Duration { get; set; }

    /// <summary>Playback position in seconds (two-way). Visual updates from outside are ignored while scrubbing.</summary>
    [GeneratedStyledProperty(DefaultValue = 0.0, DefaultBindingMode = BindingMode.TwoWay)]
    public partial double Position { get; set; }

    /// <summary>Buffered / pre-rendered duration in seconds (YouTube-style progress bar).</summary>
    [GeneratedStyledProperty(DefaultValue = 0.0)]
    public partial double BufferedDuration { get; set; }

    /// <summary>Loop start in seconds (LoopStart = LoopEnd = 0 → no loop).</summary>
    [GeneratedStyledProperty(DefaultValue = 0.0)]
    public partial double LoopStart { get; set; }

    /// <summary>Loop end in seconds.</summary>
    [GeneratedStyledProperty(DefaultValue = 0.0)]
    public partial double LoopEnd { get; set; }

    /// <summary>Section start times in seconds (drawn as markers S1, S2 …).</summary>
    [GeneratedStyledProperty]
    public partial IReadOnlyList<double>? Sections { get; set; }

    /// <summary>Optional custom section labels (same order as <see cref="Sections"/>); default "S1", "S2" …</summary>
    [GeneratedStyledProperty]
    public partial IReadOnlyList<string>? SectionLabels { get; set; }

    /// <summary>Groove fill.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? GrooveBrush { get; set; }

    /// <summary>Buffered-portion tint.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? BufferedBrush { get; set; }

    /// <summary>Played-portion tint.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? PlayedBrush { get; set; }

    /// <summary>Loop region fill.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? LoopBrush { get; set; }

    /// <summary>Playhead line/cap.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? PlayheadBrush { get; set; }

    /// <summary>Section marker brush.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? SectionBrush { get; set; }

    /// <summary>Tick line brush.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? TickBrush { get; set; }

    /// <summary>Allow loop editing with the mouse.</summary>
    [GeneratedStyledProperty(DefaultValue = true)]
    public partial bool IsLoopEditable { get; set; }

    /// <summary>Defines the <see cref="IsScrubbing"/> property.</summary>
    public static readonly DirectProperty<TransportScrubber, bool> IsScrubbingProperty =
        AvaloniaProperty.RegisterDirect<TransportScrubber, bool>(nameof(IsScrubbing), o => o.IsScrubbing);

    private bool _isScrubbing;

    /// <summary>True while the user drags the playhead.</summary>
    public bool IsScrubbing
    {
        get => _isScrubbing;
        private set => SetAndRaise(IsScrubbingProperty, ref _isScrubbing, value);
    }

    /// <summary>Raised on release after click/drag seeking (seconds).</summary>
    public event Action<double>? SeekRequested;

    /// <summary>Raised when the loop region changes via mouse (start, end; 0/0 = cleared).</summary>
    public event Action<double, double>? LoopChanged;

    private enum DragMode { None, Seek, LoopA, LoopB, NewLoop }

    private DragMode _mode;
    private double _scrubPos, _dragA, _dragB, _anchor;

    private const double PadX = 6, TickH = 12, SecH = 11;

    static TransportScrubber()
    {
        FocusableProperty.OverrideDefaultValue<TransportScrubber>(true);
        FontSizeProperty.OverrideDefaultValue<TransportScrubber>(9.0);
        AffectsRender<TransportScrubber>(DurationProperty, PositionProperty, BufferedDurationProperty, LoopStartProperty, LoopEndProperty, SectionsProperty,
            SectionLabelsProperty, GrooveBrushProperty, BufferedBrushProperty, PlayedBrushProperty, LoopBrushProperty, PlayheadBrushProperty,
            SectionBrushProperty, TickBrushProperty, IsPointerOverProperty);
        CursorProperty.OverrideDefaultValue<TransportScrubber>(new Cursor(StandardCursorType.Hand));
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize) => new(300, 34);

    private double TrackW => Math.Max(1, Bounds.Width - PadX * 2);
    private double XOf(double sec) => PadX + (Duration > 0 ? Math.Clamp(sec / Duration, 0, 1) : 0) * TrackW;
    private double SecOf(double x) => Duration > 0 ? Math.Clamp((x - PadX) / TrackW, 0, 1) * Duration : 0;
    private bool HasLoop => LoopEnd > LoopStart && Duration > 0;
    private double ShownPos => _mode == DragMode.Seek ? _scrubPos : Position;

    private double GrooveY => TickH + (Bounds.Height - TickH - SecH) / 2;

    /// <inheritdoc />
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var pt = e.GetCurrentPoint(this);
        if (!pt.Properties.IsLeftButtonPressed || !IsEnabled || Duration <= 0) return;
        Focus(NavigationMethod.Pointer);
        double x = pt.Position.X;
        e.Handled = true;
        e.Pointer.Capture(this);

        if (IsLoopEditable && HasLoop)
        {
            if (e.ClickCount == 2 && x > XOf(LoopStart) && x < XOf(LoopEnd))
            {
                e.Pointer.Capture(null);
                LoopChanged?.Invoke(0, 0);
                return;
            }
            if (Math.Abs(x - XOf(LoopStart)) <= 5) { BeginLoopDrag(DragMode.LoopA); return; }
            if (Math.Abs(x - XOf(LoopEnd)) <= 5) { BeginLoopDrag(DragMode.LoopB); return; }
        }
        if (IsLoopEditable && (e.KeyModifiers & KeyModifiers.Shift) != 0)
        {
            _mode = DragMode.NewLoop;
            _anchor = _dragA = _dragB = SecOf(x);
            InvalidateVisual();
            return;
        }
        _mode = DragMode.Seek;
        _scrubPos = SecOf(x);
        IsScrubbing = true;
        InvalidateVisual();
    }

    private void BeginLoopDrag(DragMode m)
    {
        _mode = m;
        _dragA = LoopStart;
        _dragB = LoopEnd;
        InvalidateVisual();
    }

    /// <inheritdoc />
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        double x = e.GetPosition(this).X;
        double s = SecOf(x);
        switch (_mode)
        {
            case DragMode.Seek: _scrubPos = s; break;
            case DragMode.LoopA: _dragA = Math.Min(s, _dragB - 0.05); break;
            case DragMode.LoopB: _dragB = Math.Max(s, _dragA + 0.05); break;
            case DragMode.NewLoop: _dragA = Math.Min(_anchor, s); _dragB = Math.Max(_anchor, s); break;
            default:
                if (IsLoopEditable && HasLoop)
                {
                    bool near = Math.Abs(x - XOf(LoopStart)) <= 5 || Math.Abs(x - XOf(LoopEnd)) <= 5;
                    if (near) Cursor = SizeWe; else ClearValue(CursorProperty);
                }
                return;
        }
        e.Handled = true;
        InvalidateVisual();
    }

    private static readonly Cursor SizeWe = new(StandardCursorType.SizeWestEast);

    /// <inheritdoc />
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_mode == DragMode.None) return;
        e.Pointer.Capture(null);
        Finish();
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_mode != DragMode.None) Finish();
    }

    private void Finish()
    {
        var mode = _mode;
        _mode = DragMode.None;
        if (mode == DragMode.Seek)
        {
            IsScrubbing = false;
            SetCurrentValue(PositionProperty, _scrubPos);
            SeekRequested?.Invoke(_scrubPos);
        }
        else if (mode is DragMode.LoopA or DragMode.LoopB or DragMode.NewLoop)
        {
            if (_dragB - _dragA >= 0.05)
                LoopChanged?.Invoke(_dragA, _dragB);
        }
        InvalidateVisual();
    }

    /// <inheritdoc />
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Duration <= 0) return;
        double step = (e.KeyModifiers & KeyModifiers.Shift) != 0 ? 10 : 1;
        double? target = e.Key switch
        {
            Key.Left => Position - step,
            Key.Right => Position + step,
            Key.Home => 0,
            Key.End => Duration,
            _ => null
        };
        if (target is double t)
        {
            t = Math.Clamp(t, 0, Duration);
            SetCurrentValue(PositionProperty, t);
            SeekRequested?.Invoke(t);
            e.Handled = true;
        }
    }

    private static string FmtTime(double s)
    {
        int t = (int)Math.Round(s);
        return $"{t / 60}:{t % 60:00}";
    }

    private static readonly double[] TickSteps = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600];

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w < 20 || h < 12) return;
        double gy = GrooveY;
        const double gh = 6;
        var grooveRect = new Rect(PadX, gy - gh / 2, TrackW, gh);

        // Background hit area (transparent) so the whole control is hit-testable
        context.FillRectangle(Brushes.Transparent, new Rect(0, 0, w, h));

        // Ticks
        var tickBrush = TickBrush ?? FallbackTick;
        if (Duration > 0)
        {
            double pxPerSec = TrackW / Duration;
            double step = TickSteps[^1];
            foreach (var s in TickSteps)
                if (s * pxPerSec >= 48) { step = s; break; }
            var tickPen = Pen(tickBrush, 1);
            for (double t = 0; t <= Duration + 1e-6; t += step)
            {
                double x = Math.Round(XOf(t)) + 0.5;
                context.DrawLine(tickPen, new Point(x, TickH - 3), new Point(x, gy - gh / 2 - 1));
                var ft = GetText(FmtTime(t), LabelFg, FontSize);
                double tx = Math.Clamp(x - ft.Width / 2, 0, w - ft.Width);
                if (x + ft.Width / 2 <= w + 2) context.DrawText(ft, new Point(tx, -1));
            }
        }

        // Groove + buffered + played
        context.DrawRectangle(GrooveBrush ?? FallbackGroove, Pen(Track, 1), new RoundedRect(grooveRect, 3));
        if (Duration > 0 && BufferedDuration > 0)
        {
            double bx = XOf(BufferedDuration);
            if (bx > PadX + 0.5)
                context.DrawRectangle(BufferedBrush ?? FallbackBuffered, null, new RoundedRect(new Rect(PadX, gy - gh / 2, bx - PadX, gh), 3));
        }
        double px = XOf(ShownPos);
        if (px > PadX + 0.5)
            context.DrawRectangle(PlayedBrush ?? FallbackPlayed, null, new RoundedRect(new Rect(PadX, gy - gh / 2, px - PadX, gh), 3));

        // Loop region
        bool loopDrag = _mode is DragMode.LoopA or DragMode.LoopB or DragMode.NewLoop;
        double la = loopDrag ? _dragA : LoopStart, lb = loopDrag ? _dragB : LoopEnd;
        if (Duration > 0 && lb > la)
        {
            double xa = XOf(la), xb = XOf(lb);
            context.FillRectangle(LoopBrush ?? FallbackLoop, new Rect(xa, TickH - 2, xb - xa, h - TickH - SecH + 4));
            var lp = Pen(Accent, 1.5);
            foreach (var lx in new[] { xa, xb })
            {
                double xx = Math.Round(lx) + 0.5;
                context.DrawLine(lp, new Point(xx, TickH - 2), new Point(xx, h - SecH + 2));
            }
            context.DrawGeometry(Accent, null, Flag(xa, TickH - 2, +1));
            context.DrawGeometry(Accent, null, Flag(xb, TickH - 2, -1));
        }

        // Sections
        if (Sections is { Count: > 0 } secs && Duration > 0)
        {
            var sb = SectionBrush ?? FallbackSection;
            var sp = Pen(sb, 1);
            double lastLabelRight = double.NegativeInfinity;
            for (int i = 0; i < secs.Count; i++)
            {
                double x = Math.Round(XOf(secs[i])) + 0.5;
                context.DrawLine(sp, new Point(x, gy - gh / 2 - 2), new Point(x, h - 2));
                string lbl = SectionLabels is { } sl && i < sl.Count ? sl[i] : $"S{i + 1}";
                var ft = GetText(lbl, sb, FontSize, bold: true);
                if (x + 2 > lastLabelRight + 2 && x + 2 + ft.Width <= w)
                {
                    context.DrawText(ft, new Point(x + 2, h - SecH - 1));
                    lastLabelRight = x + 2 + ft.Width;
                }
            }
        }

        // Playhead
        if (Duration > 0)
        {
            var ph = PlayheadBrush ?? FallbackPlayhead;
            double x = Math.Round(px) + 0.5;
            context.DrawLine(Pen(ph, IsScrubbing ? 2 : 1.5), new Point(x, TickH - 1), new Point(x, h - SecH + 2));
            var cap = new StreamGeometry();
            using (var c = cap.Open())
            {
                c.BeginFigure(new Point(x - 4.5, gy - gh / 2 - 5), true);
                c.LineTo(new Point(x + 4.5, gy - gh / 2 - 5));
                c.LineTo(new Point(x, gy - gh / 2));
                c.EndFigure(true);
            }
            context.DrawGeometry(IsScrubbing ? Accent : ph, null, cap);
        }
    }

    private static StreamGeometry Flag(double x, double y, int dir)
    {
        var g = new StreamGeometry();
        using var c = g.Open();
        c.BeginFigure(new Point(x, y), true);
        c.LineTo(new Point(x + 6 * dir, y));
        c.LineTo(new Point(x, y + 6));
        c.EndFigure(true);
        return g;
    }
}
