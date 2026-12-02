using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Midi2Sid.Core;
using Midi2Sid.Gui.ViewModels;

namespace Midi2Sid.Gui.Controls;

/// <summary>
/// Modern pattern/orderlist matrix control inspired by Furnace &amp; GoatTracker Ultra.
/// Rows are synchronized song positions (grouped by strophe/bar), columns are SID voices (V1..V9).
/// Hovering a pattern highlights all occurrences of that pattern across the song.
/// </summary>
public sealed class TrackerOrderMatrixControl : Control
{
    public const double HeaderHeight = 38.0;
    public const double BarGutterWidth = 36.0;
    public const double CellWidth = 28.0;
    public const double RowHeight = 21.0;

    private static readonly Typeface MonoFont = new("JetBrains Mono, Cascadia Mono, Consolas, monospace");
    private static readonly Typeface UiFont = new("Inter, Segoe UI, sans-serif");

    private static readonly IBrush BgBrush = new SolidColorBrush(Color.Parse("#0F131B"));
    private static readonly IBrush HeaderBgBrush = new SolidColorBrush(Color.Parse("#141924"));
    private static readonly IBrush RowAltBrush = new SolidColorBrush(Color.Parse("#121722"));
    private static readonly IBrush PlayRowBrush = new SolidColorBrush(Color.FromArgb(44, 240, 180, 90));
    private static readonly IBrush SelectedRowBrush = new SolidColorBrush(Color.FromArgb(40, 90, 165, 255));
    private static readonly IBrush HoverPatBrush = new SolidColorBrush(Color.FromArgb(88, 240, 180, 90));
    private static readonly IBrush MutedTextBrush = new SolidColorBrush(Color.Parse("#6F7C94"));
    private static readonly IBrush BrightTextBrush = new SolidColorBrush(Color.Parse("#E6EDF7"));
    private static readonly IBrush AmberBrush = new SolidColorBrush(Color.Parse("#F0B45A"));
    private static readonly IPen GridLinePen = new Pen(new SolidColorBrush(Color.Parse("#1D2433")), 1);
    private static readonly IPen ChipSepPen = new Pen(new SolidColorBrush(Color.Parse("#2D374D")), 1);
    private static readonly IPen StropheSepPen = new Pen(new SolidColorBrush(Color.FromArgb(140, 240, 180, 90)), 1);
    private static readonly IPen HoverBorderPen = new Pen(new SolidColorBrush(Color.Parse("#F0B45A")), 1.2);

    private readonly List<int> _positionRows = [];

    public PreviewTrackerSnapshot? Snapshot { get; private set; }
    public int PlayheadRow { get; set; }
    public int SelectedRow { get; set; }
    public int HoveredPatternId { get; set; } = -1;
    public double ViewportOffsetY { get; set; }

    public event Action<int, TrackerOrderEntry>? OrderCellClicked;
    public event Action<int, TrackerOrderEntry>? OrderCellDoubleClicked;
    public event Action<int>? PatternHovered;

    public void SetSnapshot(PreviewTrackerSnapshot? snapshot)
    {
        Snapshot = snapshot;
        _positionRows.Clear();
        if (snapshot is not null && snapshot.TotalRows > 0)
        {
            var starts = new SortedSet<int> { 0 };
            for (int ch = 0; ch < snapshot.ChannelOrders.Count; ch++)
            {
                foreach (var e in snapshot.ChannelOrders[ch])
                    if (e.StartRow < snapshot.TotalRows)
                        starts.Add(e.StartRow);
            }
            _positionRows.AddRange(starts);
        }
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        int voices = Snapshot?.TotalVoices ?? 3;
        double w = BarGutterWidth + voices * CellWidth + 6;
        double h = HeaderHeight + Math.Max(1, _positionRows.Count) * RowHeight + 12;
        return new Size(w, h);
    }

    public double GetYForRow(int songRow)
    {
        if (_positionRows.Count == 0) return 0;
        int idx = FindPosIndex(songRow);
        return HeaderHeight + idx * RowHeight;
    }

    private int FindPosIndex(int songRow)
    {
        int lo = 0, hi = _positionRows.Count - 1, best = 0;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (_positionRows[mid] <= songRow) { best = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return best;
    }

    public override void Render(DrawingContext ctx)
    {
        var bounds = new Rect(Bounds.Size);
        ctx.FillRectangle(BgBrush, bounds);

        if (Snapshot is not { } snap || _positionRows.Count == 0)
            return;

        int voices = snap.TotalVoices;
        double totalW = BarGutterWidth + voices * CellWidth;

        // Visible row range
        double visTop = Math.Max(0, ViewportOffsetY);
        int firstIdx = Math.Max(0, (int)((visTop - HeaderHeight) / RowHeight) - 1);
        int lastIdx = Math.Min(_positionRows.Count - 1, firstIdx + 64);

        int playIdx = FindPosIndex(PlayheadRow);
        int selIdx = FindPosIndex(SelectedRow);

        for (int i = firstIdx; i <= lastIdx; i++)
        {
            int rowStart = _positionRows[i];
            double y = HeaderHeight + i * RowHeight;
            var rowRect = new Rect(0, y, totalW, RowHeight);

            if ((i & 1) == 1)
                ctx.FillRectangle(RowAltBrush, rowRect);
            if (i == selIdx)
                ctx.FillRectangle(SelectedRowBrush, rowRect);
            if (i == playIdx)
            {
                ctx.FillRectangle(PlayRowBrush, rowRect);
                ctx.FillRectangle(AmberBrush, new Rect(0, y, 2.5, RowHeight));
            }

            // Strophe boundary separator
            if (i > 0 && snap.StropheCount > 1 && snap.StropheStrideRows > 0)
            {
                int prevStrophe = snap.StropheForRow(_positionRows[i - 1]);
                int curStrophe = snap.StropheForRow(rowStart);
                if (curStrophe != prevStrophe)
                    ctx.DrawLine(StropheSepPen, new Point(0, y), new Point(totalW, y));
            }

            // Bar label in left gutter (dim dot if same bar as previous order row)
            int bar = snap.BarForRow(rowStart);
            int prevBar = i > 0 ? snap.BarForRow(_positionRows[i - 1]) : -1;
            string barLbl = bar == prevBar ? "·" : $"T{bar}";
            var barFt = MakeText(barLbl, 9.5, MonoFont, i == playIdx ? AmberBrush : MutedTextBrush);
            ctx.DrawText(barFt, new Point(bar == prevBar ? 14 : 5, y + (RowHeight - barFt.Height) * 0.5));

            // Pattern cells for each voice
            for (int ch = 0; ch < voices; ch++)
            {
                double x = BarGutterWidth + ch * CellWidth;
                var entry = snap.FindOrderEntryAtRow(ch, rowStart);
                if (entry is null) continue;

                bool isStartOfEntry = entry.StartRow == rowStart;
                bool isHoveredPat = HoveredPatternId >= 0 && entry.PatternId == HoveredPatternId;
                var voiceColor = Catalog.TraceColor(ch);

                var chipRect = new Rect(x + 2, y + 2, CellWidth - 4, RowHeight - 4);
                if (isHoveredPat)
                {
                    ctx.DrawRectangle(HoverPatBrush, HoverBorderPen, chipRect, 3, 3);
                }
                else if (isStartOfEntry)
                {
                    var chipBg = new SolidColorBrush(Color.FromArgb(30, voiceColor.R, voiceColor.G, voiceColor.B));
                    ctx.DrawRectangle(chipBg, null, chipRect, 3, 3);
                }

                string txt = $"{entry.PatternId:X2}";
                IBrush txtBrush = isHoveredPat
                    ? BrightTextBrush
                    : (isStartOfEntry
                        ? new SolidColorBrush(Color.FromArgb(230, voiceColor.R, voiceColor.G, voiceColor.B))
                        : MutedTextBrush);
                var ft = MakeText(txt, 9.5, MonoFont, txtBrush, isStartOfEntry ? FontWeight.SemiBold : FontWeight.Normal);
                ctx.DrawText(ft, new Point(x + (CellWidth - ft.Width) * 0.5, y + (RowHeight - ft.Height) * 0.5));

                // Tiny repeat / transpose dot indicators on start cell
                if (isStartOfEntry && (entry.RepeatCount > 1 || entry.Transpose != 0))
                {
                    IBrush badgeBrush = entry.Transpose != 0
                        ? new SolidColorBrush(Color.Parse("#A78BFA"))
                        : AmberBrush;
                    ctx.FillRectangle(badgeBrush, new Rect(x + CellWidth - 6, y + 3, 3, 3));
                }
            }

            ctx.DrawLine(GridLinePen, new Point(0, y + RowHeight), new Point(totalW, y + RowHeight));
        }

        // Chip separator lines
        for (int ch = 3; ch < voices; ch += 3)
        {
            double x = BarGutterWidth + ch * CellWidth;
            ctx.DrawLine(ChipSepPen, new Point(x, HeaderHeight), new Point(x, HeaderHeight + _positionRows.Count * RowHeight));
        }

        // Sticky Header
        double hy = Math.Max(0, ViewportOffsetY);
        ctx.FillRectangle(HeaderBgBrush, new Rect(0, hy, totalW, HeaderHeight));
        ctx.DrawLine(ChipSepPen, new Point(0, hy + HeaderHeight), new Point(totalW, hy + HeaderHeight));

        var titleFt = MakeText("ORDER", 9.5, UiFont, MutedTextBrush, FontWeight.SemiBold);
        ctx.DrawText(titleFt, new Point(5, hy + 20));

        for (int chip = 0; chip < snap.NumSids; chip++)
        {
            double cx = BarGutterWidth + chip * 3 * CellWidth;
            double cw = 3 * CellWidth;
            var chipFt = MakeText($"SID {chip + 1}", 9, UiFont, MutedTextBrush, FontWeight.SemiBold);
            ctx.DrawText(chipFt, new Point(cx + (cw - chipFt.Width) * 0.5, hy + 3));
            if (chip > 0)
                ctx.DrawLine(ChipSepPen, new Point(cx, hy), new Point(cx, hy + HeaderHeight));
        }

        for (int ch = 0; ch < voices; ch++)
        {
            double x = BarGutterWidth + ch * CellWidth;
            var vc = Catalog.TraceColor(ch);
            var vFt = MakeText($"V{ch + 1}", 10, MonoFont, new SolidColorBrush(vc), FontWeight.SemiBold);
            ctx.DrawText(vFt, new Point(x + (CellWidth - vFt.Width) * 0.5, hy + 19));
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (Snapshot is not { } snap || _positionRows.Count == 0) return;
        var pos = e.GetPosition(this);
        if (TryHitTest(pos, out int ch, out var entry))
        {
            if (HoveredPatternId != entry.PatternId)
            {
                HoveredPatternId = entry.PatternId;
                PatternHovered?.Invoke(entry.PatternId);
                InvalidateVisual();
            }
            string rep = entry.RepeatCount > 1 ? $" · ×{entry.RepeatCount}" : "";
            string tr = entry.Transpose != 0 ? $" · {Gt2Formatter.FormatTranspose(entry.Transpose)} st" : "";
            ToolTip.SetTip(this, $"SID {(ch / 3) + 1} V{(ch % 3) + 1} · Pattern {entry.PatternId:X2} (Takt {snap.BarForRow(entry.StartRow)}, {entry.PatternLength} Rows{rep}{tr})");
        }
        else if (HoveredPatternId != -1)
        {
            HoveredPatternId = -1;
            PatternHovered?.Invoke(-1);
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (HoveredPatternId != -1)
        {
            HoveredPatternId = -1;
            PatternHovered?.Invoke(-1);
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Snapshot is null || _positionRows.Count == 0) return;
        var pos = e.GetPosition(this);
        if (TryHitTest(pos, out int ch, out var entry))
        {
            if (e.ClickCount >= 2)
                OrderCellDoubleClicked?.Invoke(ch, entry);
            else
                OrderCellClicked?.Invoke(ch, entry);
            e.Handled = true;
        }
    }

    private bool TryHitTest(Point pos, out int ch, out TrackerOrderEntry entry)
    {
        ch = 0;
        entry = null!;
        if (Snapshot is not { } snap) return false;
        double headerBottom = Math.Max(0, ViewportOffsetY) + HeaderHeight;
        if (pos.Y < headerBottom || pos.X < BarGutterWidth) return false;

        int idx = (int)((pos.Y - HeaderHeight) / RowHeight);
        if (idx < 0 || idx >= _positionRows.Count) return false;
        int col = (int)((pos.X - BarGutterWidth) / CellWidth);
        if (col < 0 || col >= snap.TotalVoices) return false;

        var found = snap.FindOrderEntryAtRow(col, _positionRows[idx]);
        if (found is null) return false;
        ch = col;
        entry = found;
        return true;
    }

    private static FormattedText MakeText(string text, double size, Typeface font, IBrush brush, FontWeight weight = FontWeight.Normal)
    {
        var tf = weight == FontWeight.Normal ? font : new Typeface(font.FontFamily, FontStyle.Normal, weight);
        return new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, size, brush);
    }
}
