using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using ChipForge.Core;

namespace ChipForge.Gui.Controls;

/// <summary>Snapshot of a single lane (Lead, Original MIDI Track, or Generated Accompaniment Role) in the Playlist.</summary>
public sealed record PlaylistLaneInfo(
    int LaneIndex,
    string Title,
    string RoleBadge,
    IBrush ColorBrush,
    Color AccentColor,
    bool IsLead,
    int? SourceTrackIndex,
    int VoiceHint);

/// <summary>Computed display state for one (Lane, Strophe, Bar) cell in the Playlist.</summary>
public readonly record struct PlaylistCellState(
    bool IsActive,
    bool HasOverride,
    string? OverrideTag);

/// <summary>Selection range in the Playlist (single bar or multi-bar span inside one strophe).</summary>
public readonly record struct PlaylistSelection(
    int LaneIndex,
    int StropheIndex,
    int StartBar,
    int EndBar);

/// <summary>
/// FL-Studio-inspired DAW Playlist / Bar-Timeline control:
/// - Top ruler with strophe bands, bar numbers, click-to-seek, and right-drag loop range.
/// - Left track headers with color bars and role badges.
/// - Bar grid with mini note contours, override badges, left-drag paint/select, right-drag mute, Shift-select range, and double-click to focus Piano Roll.
/// </summary>
public sealed class TimelinePlaylistControl : WidgetBase
{
    public const double TrackHeaderWidth = 178.0;
    public const double StropheBandHeight = 20.0;
    public const double BarRulerHeight = 22.0;
    public const double HeaderHeight = StropheBandHeight + BarRulerHeight;
    public const double RowHeight = 36.0;

    private static readonly IImmutableSolidColorBrush BgDark = new ImmutableSolidColorBrush(Color.Parse("#0F131A"));
    private static readonly IImmutableSolidColorBrush BgHeader = new ImmutableSolidColorBrush(Color.Parse("#161B24"));
    private static readonly IImmutableSolidColorBrush BgHeaderSel = new ImmutableSolidColorBrush(Color.Parse("#1F2634"));
    private static readonly IImmutableSolidColorBrush BgCellEven = new ImmutableSolidColorBrush(Color.Parse("#121720"));
    private static readonly IImmutableSolidColorBrush BgCellOdd = new ImmutableSolidColorBrush(Color.Parse("#151B26"));
    private static readonly IImmutableSolidColorBrush BgCellMuted = new ImmutableSolidColorBrush(Color.Parse("#0D1016"));
    private static readonly IImmutableSolidColorBrush GridLine = new ImmutableSolidColorBrush(Color.Parse("#232A37"));
    private static readonly IImmutableSolidColorBrush StropheLine = new ImmutableSolidColorBrush(Color.Parse("#4B5568"));
    private static readonly IImmutableSolidColorBrush LoopFill = new ImmutableSolidColorBrush(Color.FromArgb(44, 0xFF, 0x9F, 0x2E));
    private static readonly IImmutableSolidColorBrush LoopBorder = new ImmutableSolidColorBrush(Color.Parse("#FF9F2E"));
    private static readonly IImmutableSolidColorBrush SelectFill = new ImmutableSolidColorBrush(Color.FromArgb(40, 0xFF, 0x9F, 0x2E));
    private static readonly IImmutableSolidColorBrush BadgeBg = new ImmutableSolidColorBrush(Color.FromArgb(200, 0x16, 0x1B, 0x24));
    private static readonly IImmutableSolidColorBrush PlayheadBrush = new ImmutableSolidColorBrush(Color.Parse("#FF9F2E"));
    private static readonly IImmutableSolidColorBrush CanvasTextFg = new ImmutableSolidColorBrush(Color.Parse("#E6E9EF"));
    private static readonly IImmutableSolidColorBrush CanvasLabelFg = new ImmutableSolidColorBrush(Color.Parse("#9AA6BA"));

    // Studio Light palette
    private static readonly IImmutableSolidColorBrush LtBgDark = new ImmutableSolidColorBrush(Color.Parse("#F5F7FA"));
    private static readonly IImmutableSolidColorBrush LtBgHeader = new ImmutableSolidColorBrush(Color.Parse("#EAEEF4"));
    private static readonly IImmutableSolidColorBrush LtBgHeaderSel = new ImmutableSolidColorBrush(Color.Parse("#DCE4F0"));
    private static readonly IImmutableSolidColorBrush LtBgCellEven = new ImmutableSolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IImmutableSolidColorBrush LtBgCellOdd = new ImmutableSolidColorBrush(Color.Parse("#F7F9FC"));
    private static readonly IImmutableSolidColorBrush LtBgCellMuted = new ImmutableSolidColorBrush(Color.Parse("#ECEFF4"));
    private static readonly IImmutableSolidColorBrush LtGridLine = new ImmutableSolidColorBrush(Color.Parse("#D8DFE9"));
    private static readonly IImmutableSolidColorBrush LtStropheLine = new ImmutableSolidColorBrush(Color.Parse("#94A3B8"));
    private static readonly IImmutableSolidColorBrush LtBadgeBg = new ImmutableSolidColorBrush(Color.FromArgb(230, 0xFF, 0xFF, 0xFF));
    private static readonly IImmutableSolidColorBrush LtLoopBorder = new ImmutableSolidColorBrush(Color.Parse("#D97706"));
    private static readonly IImmutableSolidColorBrush LtTextFg = new ImmutableSolidColorBrush(Color.Parse("#181C23"));
    private static readonly IImmutableSolidColorBrush LtLabelFg = new ImmutableSolidColorBrush(Color.Parse("#475062"));

    private IReadOnlyList<PlaylistLaneInfo> _lanes = [];
    private Func<int, int, int, PlaylistCellState>? _cellStateProvider;
    private IReadOnlyList<PreviewNoteEvent> _notes = [];
    private int _stropheCount = 1;
    private int _barsPerStrophe = 8;
    private double _barDurationSec = 2.0;
    private double _totalSec = 16.0;
    private double _barWidth = 48.0;
    private double _scrollX;
    private double _scrollY;
    private double _positionSec;
    private double _loopStartSec;
    private double _loopEndSec;
    private PlaylistSelection? _selection;

    // Pointer interaction state
    private enum DragMode { None, PaintActive, EraseMute, SelectRange, RulerLoop }
    private DragMode _dragMode = DragMode.None;
    private int _dragAnchorLane = -1;
    private int _dragAnchorStrophe = -1;
    private int _dragAnchorBar = -1;
    private int _dragRulerAnchorGlobalBar = -1;
    private (int Lane, int Strophe, int Bar) _lastPaintedCell = (-1, -1, -1);

    public event Action<PlaylistSelection>? SelectionChanged;
    public event Action<int, int, int, bool>? CellMutePainted; // lane, strophe, bar1Based, muted
    public event Action<PlaylistSelection>? CellDoubleClicked;
    public event Action<double>? SeekRequested;
    public event Action<double, double>? LoopRangeRequested;
    public event Action? LoopClearRequested;

    public double BarWidth
    {
        get => _barWidth;
        set
        {
            double clamped = Math.Clamp(value, 16.0, 420.0);
            if (Math.Abs(_barWidth - clamped) < 0.05) return;
            _barWidth = clamped;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    public void SetScrollOffset(double x, double y)
    {
        if (Math.Abs(_scrollX - x) < 0.5 && Math.Abs(_scrollY - y) < 0.5) return;
        _scrollX = Math.Max(0, x);
        _scrollY = Math.Max(0, y);
        InvalidateVisual();
    }

    public int StropheCount => _stropheCount;
    public int BarsPerStrophe => _barsPerStrophe;
    public int TotalBars => Math.Max(1, _stropheCount * _barsPerStrophe);

    public TimelinePlaylistControl()
    {
        ClipToBounds = true;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Loc.Instance.PropertyChanged += OnLocaleChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLocaleChanged(object? sender, PropertyChangedEventArgs e) => InvalidateVisual();

    public void SetData(
        IReadOnlyList<PlaylistLaneInfo> lanes,
        int stropheCount,
        int barsPerStrophe,
        double barDurationSec,
        double totalSec,
        IReadOnlyList<PreviewNoteEvent> notes,
        Func<int, int, int, PlaylistCellState> cellStateProvider)
    {
        _lanes = lanes;
        _stropheCount = Math.Max(1, stropheCount);
        _barsPerStrophe = Math.Max(1, barsPerStrophe);
        _barDurationSec = Math.Max(0.2, barDurationSec);
        _totalSec = Math.Max(_barDurationSec, totalSec);
        _notes = notes;
        _cellStateProvider = cellStateProvider;
        InvalidateMeasure();
        InvalidateVisual();
    }

    public void SetSelection(PlaylistSelection? selection)
    {
        if (_selection == selection) return;
        _selection = selection;
        InvalidateVisual();
    }

    public void UpdatePlayback(double positionSec, double loopStartSec, double loopEndSec)
    {
        bool changed = Math.Abs(_positionSec - positionSec) > 0.005
            || Math.Abs(_loopStartSec - loopStartSec) > 0.005
            || Math.Abs(_loopEndSec - loopEndSec) > 0.005;
        if (!changed) return;
        _positionSec = positionSec;
        _loopStartSec = loopStartSec;
        _loopEndSec = loopEndSec;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = TrackHeaderWidth + TotalBars * _barWidth + 16;
        double h = HeaderHeight + Math.Max(1, _lanes.Count) * RowHeight + 8;
        return new Size(Math.Max(w, double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width), h);
    }

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        double width = Bounds.Width;
        double height = Bounds.Height;
        if (width <= 0 || height <= 0) return;

        bool isLight = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light;
        var bgDark = isLight ? LtBgDark : BgDark;
        var bgHeader = isLight ? LtBgHeader : BgHeader;
        var bgHeaderSel = isLight ? LtBgHeaderSel : BgHeaderSel;
        var bgCellEven = isLight ? LtBgCellEven : BgCellEven;
        var bgCellOdd = isLight ? LtBgCellOdd : BgCellOdd;
        var bgCellMuted = isLight ? LtBgCellMuted : BgCellMuted;
        var gridLine = isLight ? LtGridLine : GridLine;
        var stropheLine = isLight ? LtStropheLine : StropheLine;
        var badgeBg = isLight ? LtBadgeBg : BadgeBg;
        var loopBorder = isLight ? LtLoopBorder : LoopBorder;
        var textFg = isLight ? LtTextFg : CanvasTextFg;
        var labelFg = isLight ? LtLabelFg : CanvasLabelFg;

        ctx.FillRectangle(bgDark, new Rect(0, 0, width, height));

        int totalBars = TotalBars;
        double gridWidth = totalBars * _barWidth;
        double sxPin = _scrollX;
        double syPin = _scrollY;

        // 1. Vertical bar grid lines & Bar Cells (scrolled content first)
        for (int s = 0; s < _stropheCount; s++)
        {
            for (int b = 0; b < _barsPerStrophe; b++)
            {
                int globalBar = s * _barsPerStrophe + b;
                double bx = TrackHeaderWidth + globalBar * _barWidth;
                if (bx > width) break;
                bool isStropheBoundary = b == 0 && s > 0;
                ctx.DrawLine(
                    Pen(isStropheBoundary ? stropheLine : gridLine, isStropheBoundary ? 1.5 : 1.0),
                    new Point(bx, HeaderHeight),
                    new Point(bx, height));
            }
        }

        for (int li = 0; li < _lanes.Count; li++)
        {
            var lane = _lanes[li];
            double ry = HeaderHeight + li * RowHeight;
            if (ry > height) break;

            ctx.DrawLine(Pen(gridLine, 1), new Point(TrackHeaderWidth, ry + RowHeight), new Point(width, ry + RowHeight));

            byte r = isLight ? (byte)(lane.AccentColor.R * 0.72) : lane.AccentColor.R;
            byte g = isLight ? (byte)(lane.AccentColor.G * 0.72) : lane.AccentColor.G;
            byte bl = isLight ? (byte)(lane.AccentColor.B * 0.72) : lane.AccentColor.B;
            var clipFill = new ImmutableSolidColorBrush(Color.FromArgb(isLight ? (byte)54 : (byte)62, r, g, bl));
            var clipBorder = new ImmutableSolidColorBrush(Color.FromArgb(isLight ? (byte)175 : (byte)145, r, g, bl));
            var contourBrush = new ImmutableSolidColorBrush(Color.FromArgb(isLight ? (byte)220 : (byte)190, r, g, bl));
            var laneBarBrush = isLight ? new ImmutableSolidColorBrush(Color.FromRgb(r, g, bl)) : lane.ColorBrush;

            for (int s = 0; s < _stropheCount; s++)
            {
                for (int b = 0; b < _barsPerStrophe; b++)
                {
                    int globalBar = s * _barsPerStrophe + b;
                    double bx = TrackHeaderWidth + globalBar * _barWidth;
                    if (bx + _barWidth < sxPin + TrackHeaderWidth) continue;
                    if (bx > width) break;

                    var cellRect = new Rect(bx + 1, ry + 1, _barWidth - 2, RowHeight - 2);
                    var state = _cellStateProvider?.Invoke(li, s, b + 1) ?? new PlaylistCellState(true, false, null);

                    ctx.FillRectangle(state.IsActive ? (b % 2 == 0 ? bgCellEven : bgCellOdd) : bgCellMuted, cellRect);

                    if (state.IsActive)
                    {
                        var clipRect = new Rect(bx + 2, ry + 3, Math.Max(4, _barWidth - 4), RowHeight - 6);
                        ctx.FillRectangle(clipFill, clipRect, 3);
                        ctx.DrawRectangle(Pen(clipBorder, 1), clipRect, 3);
                        ctx.FillRectangle(laneBarBrush, new Rect(clipRect.X, clipRect.Y, clipRect.Width, 2.5));
                        DrawMiniNoteContour(ctx, clipRect, globalBar, lane.VoiceHint, contourBrush);
                    }

                    if (state.HasOverride)
                    {
                        ctx.FillRectangle(loopBorder, new Rect(bx + _barWidth - 8, ry + 5, 4, 4), 2);
                        if (!string.IsNullOrEmpty(state.OverrideTag) && _barWidth >= 42)
                        {
                            var tagFt = GetText(state.OverrideTag, loopBorder, 8.5, mono: true, bold: true);
                            var tagRect = new Rect(bx + 4, ry + RowHeight - tagFt.Height - 5, Math.Min(tagFt.Width + 6, _barWidth - 8), tagFt.Height + 2);
                            ctx.FillRectangle(badgeBg, tagRect, 2);
                            ctx.DrawText(tagFt, new Point(tagRect.X + 3, tagRect.Y + 1));
                        }
                    }

                    if (_selection is { } selCell
                        && selCell.LaneIndex == li
                        && selCell.StropheIndex == s
                        && (b + 1) >= selCell.StartBar
                        && (b + 1) <= selCell.EndBar)
                    {
                        ctx.FillRectangle(SelectFill, cellRect, 2);
                        ctx.DrawRectangle(Pen(loopBorder, 1.5), cellRect, 2);
                    }
                }
            }
        }

        // 2. Sticky Top Header (Strophe bands + Bar ruler, pinned at syPin)
        ctx.FillRectangle(bgHeader, new Rect(0, syPin, width, HeaderHeight));
        for (int s = 0; s < _stropheCount; s++)
        {
            double sx = TrackHeaderWidth + s * _barsPerStrophe * _barWidth;
            double sw = _barsPerStrophe * _barWidth;
            var sBg = s % 2 == 0
                ? new ImmutableSolidColorBrush(Color.FromArgb(isLight ? (byte)36 : (byte)40, 0x3B, 0x82, 0xF6))
                : new ImmutableSolidColorBrush(Color.FromArgb(isLight ? (byte)32 : (byte)30, 0xFF, 0x9F, 0x2E));
            ctx.FillRectangle(sBg, new Rect(sx, syPin, sw, StropheBandHeight));
            var sLabel = GetText(Loc.Format("StropheTitleFmt", s + 1), textFg, 10, mono: false, bold: true);
            ctx.DrawText(sLabel, new Point(sx + 6, syPin + (StropheBandHeight - sLabel.Height) * 0.5));

            for (int b = 0; b < _barsPerStrophe; b++)
            {
                int globalBar = s * _barsPerStrophe + b;
                double bx = TrackHeaderWidth + globalBar * _barWidth;
                if (bx > width) break;

                bool showLabel = _barWidth >= 30 || b % 2 == 0 || b == 0;
                if (showLabel)
                {
                    var bTxt = GetText($"{b + 1}", b == 0 ? textFg : labelFg, 9.5, mono: true, bold: b == 0);
                    ctx.DrawText(bTxt, new Point(bx + 4, syPin + StropheBandHeight + (BarRulerHeight - bTxt.Height) * 0.5));
                }

                bool isStropheBoundary = b == 0 && s > 0;
                ctx.DrawLine(
                    Pen(isStropheBoundary ? stropheLine : gridLine, isStropheBoundary ? 1.5 : 1.0),
                    new Point(bx, syPin + (isStropheBoundary ? 0 : StropheBandHeight)),
                    new Point(bx, syPin + HeaderHeight));
            }
        }

        // Loop highlight on sticky ruler
        if (_loopEndSec > _loopStartSec + 0.05 && _totalSec > 0)
        {
            double lx0 = TrackHeaderWidth + (_loopStartSec / _totalSec) * gridWidth;
            double lx1 = TrackHeaderWidth + (_loopEndSec / _totalSec) * gridWidth;
            ctx.FillRectangle(LoopFill, new Rect(lx0, syPin + StropheBandHeight, Math.Max(2, lx1 - lx0), BarRulerHeight));
            ctx.DrawLine(Pen(loopBorder, 2), new Point(lx0, syPin + StropheBandHeight + 1), new Point(lx1, syPin + StropheBandHeight + 1));
        }

        // Playhead (drawn over grid & ruler, under left sticky header)
        if (_totalSec > 0 && _positionSec >= 0)
        {
            double px = TrackHeaderWidth + Math.Clamp(_positionSec / _totalSec, 0.0, 1.0) * gridWidth;
            if (px >= sxPin + TrackHeaderWidth)
            {
                ctx.DrawLine(Pen(PlayheadBrush, 1.8), new Point(px, syPin + StropheBandHeight), new Point(px, height));
                var tri = new StreamGeometry();
                using (var gc = tri.Open())
                {
                    gc.BeginFigure(new Point(px - 5, syPin + StropheBandHeight), true);
                    gc.LineTo(new Point(px + 5, syPin + StropheBandHeight));
                    gc.LineTo(new Point(px, syPin + StropheBandHeight + 7));
                    gc.EndFigure(true);
                }
                ctx.DrawGeometry(PlayheadBrush, null, tri);
            }
        }

        // 3. Sticky Left Track Header Column (pinned at sxPin)
        ctx.FillRectangle(bgHeader, new Rect(sxPin, HeaderHeight, TrackHeaderWidth, Math.Max(0, height - HeaderHeight)));
        for (int li = 0; li < _lanes.Count; li++)
        {
            var lane = _lanes[li];
            double ry = HeaderHeight + li * RowHeight;
            if (ry > height) break;
            bool isSelectedLane = _selection is { } sel && sel.LaneIndex == li;
            var hdrBg = isSelectedLane ? bgHeaderSel : bgHeader;
            ctx.FillRectangle(hdrBg, new Rect(sxPin, ry, TrackHeaderWidth, RowHeight));
            ctx.FillRectangle(lane.ColorBrush, new Rect(sxPin, ry + 3, 4, RowHeight - 6));

            var titleFt = GetText(lane.Title, textFg, 11, mono: false, bold: lane.IsLead || isSelectedLane);
            ctx.DrawText(titleFt, new Point(sxPin + 11, ry + 4));
            var badgeFt = GetText(lane.RoleBadge, labelFg, 9, mono: true);
            ctx.DrawText(badgeFt, new Point(sxPin + 11, ry + 19));
            ctx.DrawLine(Pen(gridLine, 1), new Point(sxPin, ry + RowHeight), new Point(sxPin + TrackHeaderWidth, ry + RowHeight));
        }

        // Sticky top-left corner box
        ctx.FillRectangle(bgHeader, new Rect(sxPin, syPin, TrackHeaderWidth, HeaderHeight));
        var cornerTxt = GetText(Loc.Instance["TimelineTracksBarsHeader"], labelFg, 9.5, mono: true, bold: true);
        ctx.DrawText(cornerTxt, new Point(sxPin + 10, syPin + (HeaderHeight - cornerTxt.Height) * 0.5));
        ctx.DrawLine(Pen(gridLine, 1), new Point(sxPin, syPin + HeaderHeight), new Point(width, syPin + HeaderHeight));
        ctx.DrawLine(Pen(stropheLine, 1), new Point(sxPin + TrackHeaderWidth, syPin), new Point(sxPin + TrackHeaderWidth, height));
    }

    private void DrawMiniNoteContour(DrawingContext ctx, Rect clipRect, int globalBar, int voiceHint, IBrush brush)
    {
        if (_notes.Count == 0 || _barDurationSec <= 0) return;
        double t0 = globalBar * _barDurationSec;
        double t1 = t0 + _barDurationSec;
        double innerY = clipRect.Y + 5;
        double innerH = Math.Max(4, clipRect.Height - 8);

        for (int i = 0; i < _notes.Count; i++)
        {
            var n = _notes[i];
            if (n.EndSec <= t0 || n.StartSec >= t1) continue;
            if (voiceHint >= 0 && n.VoiceIdx != voiceHint) continue;

            double nx0 = clipRect.X + Math.Clamp((n.StartSec - t0) / _barDurationSec, 0.0, 1.0) * clipRect.Width;
            double nx1 = clipRect.X + Math.Clamp((n.EndSec - t0) / _barDurationSec, 0.0, 1.0) * clipRect.Width;
            double pitchNorm = Math.Clamp((n.Pitch - 24) / 76.0, 0.0, 1.0);
            double ny = innerY + (1.0 - pitchNorm) * (innerH - 2.5);
            ctx.FillRectangle(brush, new Rect(nx0, ny, Math.Max(2, nx1 - nx0), 2.2));
        }
    }

    private (int Lane, int Strophe, int Bar1, int GlobalBar) HitTest(Point pt)
    {
        int globalBar = pt.X >= TrackHeaderWidth
            ? Math.Clamp((int)((pt.X - TrackHeaderWidth) / _barWidth), 0, TotalBars - 1)
            : -1;
        int strophe = globalBar >= 0 ? Math.Clamp(globalBar / _barsPerStrophe, 0, _stropheCount - 1) : -1;
        int bar1 = globalBar >= 0 ? (globalBar % _barsPerStrophe) + 1 : -1;
        int lane = pt.Y >= HeaderHeight
            ? (int)((pt.Y - HeaderHeight) / RowHeight)
            : -1;
        if (lane < 0 || lane >= _lanes.Count) lane = -1;
        return (lane, strophe, bar1, globalBar);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var pt = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;
        var hit = HitTest(pt);

        // Ruler interaction: Left-click = Seek, Right-drag = Loop range
        if (pt.Y < _scrollY + HeaderHeight && pt.X >= _scrollX + TrackHeaderWidth && hit.GlobalBar >= 0)
        {
            if (props.IsRightButtonPressed)
            {
                _dragMode = DragMode.RulerLoop;
                _dragRulerAnchorGlobalBar = hit.GlobalBar;
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }
            if (props.IsLeftButtonPressed)
            {
                double sec = Math.Clamp((pt.X - TrackHeaderWidth) / (TotalBars * _barWidth) * _totalSec, 0, _totalSec);
                SeekRequested?.Invoke(sec);
                e.Handled = true;
                return;
            }
        }

        // Left track header click -> select whole strophe bar range of that lane
        if (pt.X < _scrollX + TrackHeaderWidth && hit.Lane >= 0 && props.IsLeftButtonPressed)
        {
            int s = _selection?.StropheIndex ?? 0;
            var sel = new PlaylistSelection(hit.Lane, Math.Clamp(s, 0, _stropheCount - 1), 1, _barsPerStrophe);
            _selection = sel;
            SelectionChanged?.Invoke(sel);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        // Bar cell interaction
        if (hit.Lane >= 0 && hit.Strophe >= 0 && hit.Bar1 >= 1)
        {
            if (e.ClickCount >= 2 && props.IsLeftButtonPressed)
            {
                var sel = new PlaylistSelection(hit.Lane, hit.Strophe, hit.Bar1, hit.Bar1);
                _selection = sel;
                SelectionChanged?.Invoke(sel);
                CellDoubleClicked?.Invoke(sel);
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            if (props.IsRightButtonPressed)
            {
                // FL Studio style: right-click/drag erases (mutes) bars
                _dragMode = DragMode.EraseMute;
                _lastPaintedCell = (hit.Lane, hit.Strophe, hit.Bar1);
                CellMutePainted?.Invoke(hit.Lane, hit.Strophe, hit.Bar1, true);
                var sel = new PlaylistSelection(hit.Lane, hit.Strophe, hit.Bar1, hit.Bar1);
                _selection = sel;
                SelectionChanged?.Invoke(sel);
                e.Pointer.Capture(this);
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            if (props.IsLeftButtonPressed)
            {
                bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
                if (shift && _selection is { } prev && prev.LaneIndex == hit.Lane && prev.StropheIndex == hit.Strophe)
                {
                    int b0 = Math.Min(prev.StartBar, hit.Bar1);
                    int b1 = Math.Max(prev.EndBar, hit.Bar1);
                    var sel = new PlaylistSelection(hit.Lane, hit.Strophe, b0, b1);
                    _selection = sel;
                    SelectionChanged?.Invoke(sel);
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }

                var curState = _cellStateProvider?.Invoke(hit.Lane, hit.Strophe, hit.Bar1) ?? new PlaylistCellState(true, false, null);
                _dragAnchorLane = hit.Lane;
                _dragAnchorStrophe = hit.Strophe;
                _dragAnchorBar = hit.Bar1;

                if (!curState.IsActive)
                {
                    // FL Studio style: left-click/drag on muted bar paints it active!
                    _dragMode = DragMode.PaintActive;
                    _lastPaintedCell = (hit.Lane, hit.Strophe, hit.Bar1);
                    CellMutePainted?.Invoke(hit.Lane, hit.Strophe, hit.Bar1, false);
                }
                else
                {
                    // Left-drag on active bar selects a bar range for the Clip Inspector
                    _dragMode = DragMode.SelectRange;
                }

                var selNew = new PlaylistSelection(hit.Lane, hit.Strophe, hit.Bar1, hit.Bar1);
                _selection = selNew;
                SelectionChanged?.Invoke(selNew);
                e.Pointer.Capture(this);
                InvalidateVisual();
                e.Handled = true;
            }
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragMode == DragMode.None) return;

        var pt = e.GetPosition(this);
        var hit = HitTest(pt);

        if (_dragMode == DragMode.RulerLoop && hit.GlobalBar >= 0 && _dragRulerAnchorGlobalBar >= 0)
        {
            int g0 = Math.Min(_dragRulerAnchorGlobalBar, hit.GlobalBar);
            int g1 = Math.Max(_dragRulerAnchorGlobalBar, hit.GlobalBar) + 1;
            LoopRangeRequested?.Invoke(g0 * _barDurationSec, g1 * _barDurationSec);
            e.Handled = true;
            return;
        }

        if (hit.Lane < 0 || hit.Strophe < 0 || hit.Bar1 < 1) return;

        if (_dragMode is DragMode.PaintActive or DragMode.EraseMute)
        {
            var key = (hit.Lane, hit.Strophe, hit.Bar1);
            if (key != _lastPaintedCell)
            {
                _lastPaintedCell = key;
                CellMutePainted?.Invoke(hit.Lane, hit.Strophe, hit.Bar1, _dragMode == DragMode.EraseMute);
                InvalidateVisual();
            }
            e.Handled = true;
        }
        else if (_dragMode == DragMode.SelectRange && hit.Strophe == _dragAnchorStrophe && _dragAnchorLane >= 0)
        {
            int b0 = Math.Min(_dragAnchorBar, hit.Bar1);
            int b1 = Math.Max(_dragAnchorBar, hit.Bar1);
            var sel = new PlaylistSelection(_dragAnchorLane, _dragAnchorStrophe, b0, b1);
            if (_selection != sel)
            {
                _selection = sel;
                SelectionChanged?.Invoke(sel);
                InvalidateVisual();
            }
            e.Handled = true;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragMode == DragMode.RulerLoop)
        {
            var hit = HitTest(e.GetPosition(this));
            if (hit.GlobalBar == _dragRulerAnchorGlobalBar && _loopEndSec > _loopStartSec)
                LoopClearRequested?.Invoke();
        }
        if (_dragMode != DragMode.None)
        {
            _dragMode = DragMode.None;
            _lastPaintedCell = (-1, -1, -1);
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }
}
