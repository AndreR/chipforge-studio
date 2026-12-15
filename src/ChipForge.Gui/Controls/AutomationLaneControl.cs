using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using ChipForge.Core;

namespace ChipForge.Gui.Controls;

/// <summary>
/// Compact visual automation curve lane (Dynamics SR 6xy / Filter Ptr Axx) rendered directly
/// underneath the Piano Roll with exact 178 px gutter and bar-width alignment.
/// </summary>
public sealed class AutomationLaneControl : WidgetBase
{
    public const double LeftGutterWidth = TimelinePlaylistControl.TrackHeaderWidth; // 178 px
    public const double LaneHeight = 76.0;

    private static readonly IImmutableSolidColorBrush BgDark = new ImmutableSolidColorBrush(Color.Parse("#0C1017"));
    private static readonly IImmutableSolidColorBrush GutterBg = new ImmutableSolidColorBrush(Color.Parse("#131720"));
    private static readonly IImmutableSolidColorBrush GridWeak = new ImmutableSolidColorBrush(Color.Parse("#1B222E"));
    private static readonly IImmutableSolidColorBrush GridGuide = new ImmutableSolidColorBrush(Color.Parse("#161D29"));
    private static readonly IImmutableSolidColorBrush GridOctave = new ImmutableSolidColorBrush(Color.Parse("#2D3648"));
    private static readonly IImmutableSolidColorBrush GridStrophe = new ImmutableSolidColorBrush(Color.Parse("#4B5568"));
    private static readonly IImmutableSolidColorBrush PlayheadBrush = new ImmutableSolidColorBrush(Color.Parse("#FF9F2E"));

    private static readonly Color AmberColor = Color.Parse("#FF9F2E");
    private static readonly Color CyanColor = Color.Parse("#38BDF8");
    private static readonly IImmutableSolidColorBrush AmberBrush = new ImmutableSolidColorBrush(AmberColor);
    private static readonly IImmutableSolidColorBrush CyanBrush = new ImmutableSolidColorBrush(CyanColor);
    private static readonly IBrush AmberFillBrush = CreateAreaFillBrush(AmberColor);
    private static readonly IBrush CyanFillBrush = CreateAreaFillBrush(CyanColor);

    private readonly List<(double TimeSec, double Value)> _points = [];
    private readonly List<Point> _cachedPts = [];
    private StreamGeometry? _cachedLineGeo;
    private StreamGeometry? _cachedFillGeo;
    private bool _geomDirty = true;
    private double _geomHeight;
    private double _geomBarWidth;
    private double _geomTotalSec;
    private int _geomTotalBars;

    private PreviewTrackerSnapshot? _snapshot;
    private int _focusedVoice = -1;
    private int _stropheCount = 1;
    private int _barsPerStrophe = 8;
    private double _barDurationSec = 2.0;
    private double _totalSec = 16.0;
    private double _barWidth = 48.0;
    private int _mode;
    private double _scrollX;
    private double _playheadSec;

    private bool _isDrawing;
    private double _lastEmitSec = -1.0;
    private double _lastEmitVal = -1.0;

    private static IBrush CreateAreaFillBrush(Color accentColor) => new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(WithAlpha(accentColor, 0.34), 0),
            new GradientStop(WithAlpha(accentColor, 0.03), 1)
        }
    };

    public event Action<double, double>? AutomationDrawn;

    public AutomationLaneControl()
    {
        ClipToBounds = true;
        Height = LaneHeight;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
        Loc.Instance.PropertyChanged += OnLocaleChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
    }

    private void OnLocaleChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        => InvalidateVisual();

    public int TotalBars => Math.Max(1, _stropheCount * _barsPerStrophe);

    public double BarWidth
    {
        get => _barWidth;
        set
        {
            double clamped = Math.Clamp(value, 16.0, 420.0);
            if (Math.Abs(_barWidth - clamped) < 0.05) return;
            _barWidth = clamped;
            _geomDirty = true;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    public int Mode
    {
        get => _mode;
        set
        {
            int clamped = value == 1 ? 1 : 0;
            if (_mode == clamped) return;
            _mode = clamped;
            RebuildPoints();
            InvalidateVisual();
        }
    }

    public double ScrollX
    {
        get => _scrollX;
        set
        {
            double clamped = Math.Max(0.0, value);
            if (Math.Abs(_scrollX - clamped) < 0.5) return;
            _scrollX = clamped;
            InvalidateVisual();
        }
    }

    public double PlayheadSec
    {
        get => _playheadSec;
        set
        {
            if (Math.Abs(_playheadSec - value) < 0.005) return;
            _playheadSec = value;
            InvalidateVisual();
        }
    }

    public void SetData(
        PreviewTrackerSnapshot? snapshot,
        int focusedVoice,
        int stropheCount,
        int barsPerStrophe,
        double barDurationSec,
        double totalSec)
    {
        _snapshot = snapshot;
        _focusedVoice = focusedVoice;
        _stropheCount = Math.Max(1, stropheCount);
        _barsPerStrophe = Math.Max(1, barsPerStrophe);
        _barDurationSec = Math.Max(0.2, barDurationSec);
        _totalSec = Math.Max(_barDurationSec, totalSec);

        RebuildPoints();
        InvalidateMeasure();
        InvalidateVisual();
    }

    private void RebuildPoints()
    {
        _points.Clear();
        _geomDirty = true;
        if (_snapshot is null || _snapshot.TotalRows <= 0 || _snapshot.TotalVoices <= 0 || _snapshot.ChannelRows.Length == 0)
            return;

        int ch = _focusedVoice >= 0 ? _focusedVoice : 0;
        if (ch < 0 || ch >= _snapshot.ChannelRows.Length)
            return;

        var rows = _snapshot.ChannelRows[ch];
        for (int r = 0; r < rows.Length; r++)
        {
            var cell = rows[r];
            if (_mode == 0)
            {
                if (cell.Cmd == Gt2Constants.CmdSetSr)
                {
                    int sustain = (cell.Data >> 4) & 0x0F;
                    _points.Add((_snapshot.TimeForRow(r), sustain / 15.0));
                }
            }
            else
            {
                if (cell.Cmd == Gt2Constants.CmdSetFilterPtr)
                {
                    double val = Math.Clamp(cell.Data / 16.0, 0.0, 1.0);
                    _points.Add((_snapshot.TimeForRow(r), val));
                }
                else if (cell.Cmd == Gt2Constants.CmdStopFilter && cell.Data == 0)
                {
                    _points.Add((_snapshot.TimeForRow(r), 0.0));
                }
            }
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = LeftGutterWidth + TotalBars * _barWidth + 16;
        double availW = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        return new Size(Math.Max(w, availW), LaneHeight);
    }

    private static double MapValueToY(double val, double height)
    {
        const double pad = 5.0;
        double span = Math.Max(1.0, height - pad * 2.0);
        return pad + (1.0 - Math.Clamp(val, 0.0, 1.0)) * span;
    }

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        double width = Bounds.Width;
        double height = Bounds.Height;
        if (width <= 0 || height <= 0) return;

        ctx.FillRectangle(BgDark, new Rect(0, 0, width, height));

        int totalBars = TotalBars;
        double gridW = totalBars * _barWidth;
        double sxPin = _scrollX;

        // Subtle horizontal value guides (25%, 50%, 75%)
        for (int q = 1; q <= 3; q++)
        {
            double gy = MapValueToY(q * 0.25, height);
            ctx.DrawLine(Pen(GridGuide, 1.0), new Point(LeftGutterWidth, gy), new Point(width, gy));
        }

        // Vertical bar lines aligned with BarWidth
        for (int g = 0; g < totalBars; g++)
        {
            double bx = LeftGutterWidth + g * _barWidth;
            if (bx + _barWidth < sxPin + LeftGutterWidth) continue;
            if (bx > width) break;
            int b = g % _barsPerStrophe;
            bool isStropheStart = b == 0 && g > 0;
            ctx.DrawLine(
                Pen(isStropheStart ? GridStrophe : GridWeak, isStropheStart ? 1.5 : 1.0),
                new Point(bx, 0),
                new Point(bx, height));
        }

        var accentBrush = _mode == 0 ? AmberBrush : CyanBrush;
        var fillBrush = _mode == 0 ? AmberFillBrush : CyanFillBrush;

        // Curve + filled area + value dots (geometry cached until data/zoom/height changes)
        if (_points.Count > 0 && _totalSec > 0)
        {
            if (_geomDirty
                || Math.Abs(_geomHeight - height) > 0.5
                || Math.Abs(_geomBarWidth - _barWidth) > 0.05
                || Math.Abs(_geomTotalSec - _totalSec) > 0.001
                || _geomTotalBars != totalBars)
            {
                RebuildCurveGeometry(height, gridW, totalBars);
            }

            if (_cachedPts.Count >= 2 && _cachedFillGeo is not null && _cachedLineGeo is not null)
            {
                ctx.DrawGeometry(fillBrush, null, _cachedFillGeo);
                ctx.DrawGeometry(null, Pen(accentBrush, 1.8, PenLineCap.Round), _cachedLineGeo);
            }

            var dotPen = Pen(BgDark, 1.0);
            for (int i = 0; i < _cachedPts.Count; i++)
            {
                var pt = _cachedPts[i];
                if (pt.X < sxPin + LeftGutterWidth - 6 || pt.X > width + 6) continue;
                ctx.DrawEllipse(accentBrush, dotPen, pt, 3.0, 3.0);
            }
        }
        else
        {
            var hintFt = GetText(Loc.Instance["AutomationEmptyHint"], GridStrophe, 9.5, mono: true);
            ctx.DrawText(hintFt, new Point(sxPin + LeftGutterWidth + 14, (height - hintFt.Height) * 0.5));
        }

        // Playhead
        if (_totalSec > 0 && _playheadSec >= 0)
        {
            double px = LeftGutterWidth + Math.Clamp(_playheadSec / _totalSec, 0.0, 1.0) * gridW;
            if (px >= sxPin + LeftGutterWidth)
                ctx.DrawLine(Pen(PlayheadBrush, 1.8), new Point(px, 0), new Point(px, height));
        }

        // Sticky Left Gutter (178 px pinned at sxPin)
        ctx.FillRectangle(GutterBg, new Rect(sxPin, 0, LeftGutterWidth, height));

        var hdrFt = GetText("AUTOMATION", LabelFg, 9, mono: true, bold: true);
        ctx.DrawText(hdrFt, new Point(sxPin + 10, 10));

        string modeLabel = _mode == 0 ? Loc.Instance["AutomationModeDynamics"] : Loc.Instance["AutomationModeFilter"];
        var modeFt = GetText(modeLabel, accentBrush, 10, mono: true, bold: true);
        ctx.DrawText(modeFt, new Point(sxPin + 10, 26));

        int chIdx = _focusedVoice >= 0 ? _focusedVoice : 0;
        string subLbl = Loc.Format("AutomationVoiceDrawFmt", chIdx + 1);
        var subFt = GetText(subLbl, LabelFg, 8.5, mono: true);
        ctx.DrawText(subFt, new Point(sxPin + 10, 46));

        var maxFt = GetText(_mode == 0 ? "F" : "15", GridStrophe, 8, mono: true);
        var minFt = GetText("0", GridStrophe, 8, mono: true);
        ctx.DrawText(maxFt, new Point(sxPin + LeftGutterWidth - maxFt.Width - 6, 4));
        ctx.DrawText(minFt, new Point(sxPin + LeftGutterWidth - minFt.Width - 6, height - minFt.Height - 4));

        // Gutter & top border lines
        ctx.DrawLine(Pen(GridOctave, 1), new Point(0, 0.5), new Point(width, 0.5));
        ctx.DrawLine(Pen(GridStrophe, 1), new Point(sxPin + LeftGutterWidth, 0), new Point(sxPin + LeftGutterWidth, height));
    }

    private void RebuildCurveGeometry(double height, double gridW, int totalBars)
    {
        _cachedPts.Clear();
        if (_cachedPts.Capacity < _points.Count)
            _cachedPts.Capacity = _points.Count;

        for (int i = 0; i < _points.Count; i++)
        {
            double x = LeftGutterWidth + Math.Clamp(_points[i].TimeSec / _totalSec, 0.0, 1.0) * gridW;
            double y = MapValueToY(_points[i].Value, height);
            _cachedPts.Add(new Point(x, y));
        }

        if (_cachedPts.Count >= 2)
        {
            var lineGeo = new StreamGeometry();
            using (var gc = lineGeo.Open())
            {
                gc.BeginFigure(_cachedPts[0], false);
                for (int i = 1; i < _cachedPts.Count; i++)
                {
                    var p0 = _cachedPts[i - 1];
                    var p1 = _cachedPts[i];
                    double midX = (p0.X + p1.X) * 0.5;
                    gc.CubicBezierTo(new Point(midX, p0.Y), new Point(midX, p1.Y), p1);
                }
                gc.EndFigure(false);
            }

            var fillGeo = new StreamGeometry();
            using (var gc = fillGeo.Open())
            {
                gc.BeginFigure(new Point(_cachedPts[0].X, height), true);
                gc.LineTo(_cachedPts[0]);
                for (int i = 1; i < _cachedPts.Count; i++)
                {
                    var p0 = _cachedPts[i - 1];
                    var p1 = _cachedPts[i];
                    double midX = (p0.X + p1.X) * 0.5;
                    gc.CubicBezierTo(new Point(midX, p0.Y), new Point(midX, p1.Y), p1);
                }
                gc.LineTo(new Point(_cachedPts[^1].X, height));
                gc.EndFigure(true);
            }

            _cachedLineGeo = lineGeo;
            _cachedFillGeo = fillGeo;
        }
        else
        {
            _cachedLineGeo = null;
            _cachedFillGeo = null;
        }

        _geomHeight = height;
        _geomBarWidth = _barWidth;
        _geomTotalSec = _totalSec;
        _geomTotalBars = totalBars;
        _geomDirty = false;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var pt = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;
        if (!props.IsLeftButtonPressed || pt.X < _scrollX + LeftGutterWidth || _totalSec <= 0)
            return;

        _isDrawing = true;
        _lastEmitSec = -1.0;
        _lastEmitVal = -1.0;
        e.Pointer.Capture(this);
        EmitPoint(pt);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_isDrawing || _totalSec <= 0)
            return;

        EmitPoint(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_isDrawing)
            return;

        _isDrawing = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void EmitPoint(Point pt)
    {
        double gridW = TotalBars * _barWidth;
        if (gridW <= 0 || _totalSec <= 0) return;

        double clampedX = Math.Max(_scrollX + LeftGutterWidth, pt.X);
        double timeSec = Math.Clamp((clampedX - LeftGutterWidth) / gridW * _totalSec, 0.0, _totalSec);
        double h = Bounds.Height > 0 ? Bounds.Height : LaneHeight;
        double normalized01 = Math.Clamp(1.0 - pt.Y / h, 0.0, 1.0);

        if (Math.Abs(timeSec - _lastEmitSec) < 0.002 && Math.Abs(normalized01 - _lastEmitVal) < 0.01)
            return;

        _lastEmitSec = timeSec;
        _lastEmitVal = normalized01;
        AutomationDrawn?.Invoke(timeSec, normalized01);
    }
}
