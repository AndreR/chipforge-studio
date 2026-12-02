using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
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
    private static readonly Typeface MonoBoldFont = new(MonoFont.FontFamily, FontStyle.Normal, FontWeight.SemiBold);
    private static readonly Typeface UiFont = new("Inter, Segoe UI, sans-serif");
    private static readonly Typeface UiBoldFont = new(UiFont.FontFamily, FontStyle.Normal, FontWeight.SemiBold);

    private static readonly IBrush BgBrush = new ImmutableSolidColorBrush(Color.Parse("#0F131B"));
    private static readonly IBrush HeaderBgBrush = new ImmutableSolidColorBrush(Color.Parse("#141924"));
    private static readonly IBrush RowAltBrush = new ImmutableSolidColorBrush(Color.Parse("#121722"));
    private static readonly IBrush PlayRowBrush = new ImmutableSolidColorBrush(Color.FromArgb(44, 240, 180, 90));
    private static readonly IBrush SelectedRowBrush = new ImmutableSolidColorBrush(Color.FromArgb(40, 90, 165, 255));
    private static readonly IBrush HoverPatBrush = new ImmutableSolidColorBrush(Color.FromArgb(88, 240, 180, 90));
    private static readonly IBrush MutedTextBrush = new ImmutableSolidColorBrush(Color.Parse("#6F7C94"));
    private static readonly IBrush BrightTextBrush = new ImmutableSolidColorBrush(Color.Parse("#E6EDF7"));
    private static readonly IBrush AmberBrush = new ImmutableSolidColorBrush(Color.Parse("#F0B45A"));
    private static readonly IBrush TransposeBadgeBrush = new ImmutableSolidColorBrush(Color.Parse("#A78BFA"));
    private static readonly IPen GridLinePen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#1D2433")), 1);
    private static readonly IPen ChipSepPen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#2D374D")), 1);
    private static readonly IPen StropheSepPen = new Pen(new ImmutableSolidColorBrush(Color.FromArgb(140, 240, 180, 90)), 1);
    private static readonly IPen HoverBorderPen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#F0B45A")), 1.2);

    private static readonly IBrush[] VoiceChipBgBrushes = CreateVoiceAlphaBrushes(30);
    private static readonly IBrush[] VoiceTextBrushes = CreateVoiceAlphaBrushes(230);
    private static readonly string[] Hex2Labels = CreateHex2Labels();
    private static readonly string[] VoiceLabels = ["V1", "V2", "V3", "V4", "V5", "V6", "V7", "V8", "V9"];
    private static readonly string[] SidLabels = ["SID 1", "SID 2", "SID 3"];

    private readonly Dictionary<(string Text, IBrush Brush, bool Bold, int SizeKey, bool Mono), FormattedText> _textCache = [];
    private readonly List<int> _positionRows = [];

    private static IBrush[] CreateVoiceAlphaBrushes(byte alpha)
    {
        var arr = new IBrush[9];
        for (int i = 0; i < arr.Length; i++)
        {
            var c = Catalog.TraceColor(i);
            arr[i] = new ImmutableSolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        }
        return arr;
    }

    private static string[] CreateHex2Labels()
    {
        var arr = new string[256];
        for (int i = 0; i < arr.Length; i++)
            arr[i] = $"{i:X2}";
        return arr;
    }

    private static int VoiceColorIdx(int ch) => ((ch % 9) + 9) % 9;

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
        int voices = Math.Max(1, Snapshot?.TotalVoices ?? 3);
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
        if (Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        var bounds = new Rect(Bounds.Size);
        ctx.FillRectangle(BgBrush, bounds);

        if (Snapshot is not { } snap || snap.TotalRows <= 0 || snap.TotalVoices <= 0 || _positionRows.Count == 0)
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
            var barFt = GetCachedText(barLbl, 9.5, mono: true, i == playIdx ? AmberBrush : MutedTextBrush);
            ctx.DrawText(barFt, new Point(bar == prevBar ? 14 : 5, y + (RowHeight - barFt.Height) * 0.5));

            // Pattern cells for each voice
            for (int ch = 0; ch < voices; ch++)
            {
                double x = BarGutterWidth + ch * CellWidth;
                var entry = snap.FindOrderEntryAtRow(ch, rowStart);
                if (entry is null) continue;

                bool isStartOfEntry = entry.StartRow == rowStart;
                bool isHoveredPat = HoveredPatternId >= 0 && entry.PatternId == HoveredPatternId;
                int vci = VoiceColorIdx(ch);

                var chipRect = new Rect(x + 2, y + 2, CellWidth - 4, RowHeight - 4);
                if (isHoveredPat)
                {
                    ctx.DrawRectangle(HoverPatBrush, HoverBorderPen, chipRect, 3, 3);
                }
                else if (isStartOfEntry)
                {
                    ctx.DrawRectangle(VoiceChipBgBrushes[vci], null, chipRect, 3, 3);
                }

                string txt = (uint)entry.PatternId < (uint)Hex2Labels.Length ? Hex2Labels[entry.PatternId] : $"{entry.PatternId:X2}";
                IBrush txtBrush = isHoveredPat
                    ? BrightTextBrush
                    : (isStartOfEntry
                        ? VoiceTextBrushes[vci]
                        : MutedTextBrush);
                var ft = GetCachedText(txt, 9.5, mono: true, txtBrush, isStartOfEntry);
                ctx.DrawText(ft, new Point(x + (CellWidth - ft.Width) * 0.5, y + (RowHeight - ft.Height) * 0.5));

                // Tiny repeat / transpose dot indicators on start cell
                if (isStartOfEntry && (entry.RepeatCount > 1 || entry.Transpose != 0))
                {
                    IBrush badgeBrush = entry.Transpose != 0 ? TransposeBadgeBrush : AmberBrush;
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

        var titleFt = GetCachedText("ORDER", 9.5, mono: false, MutedTextBrush, bold: true);
        ctx.DrawText(titleFt, new Point(5, hy + 20));

        for (int chip = 0; chip < snap.NumSids; chip++)
        {
            double cx = BarGutterWidth + chip * 3 * CellWidth;
            double cw = 3 * CellWidth;
            string sidLbl = chip < SidLabels.Length ? SidLabels[chip] : $"SID {chip + 1}";
            var chipFt = GetCachedText(sidLbl, 9, mono: false, MutedTextBrush, bold: true);
            ctx.DrawText(chipFt, new Point(cx + (cw - chipFt.Width) * 0.5, hy + 3));
            if (chip > 0)
                ctx.DrawLine(ChipSepPen, new Point(cx, hy), new Point(cx, hy + HeaderHeight));
        }

        for (int ch = 0; ch < voices; ch++)
        {
            double x = BarGutterWidth + ch * CellWidth;
            string vLbl = ch < VoiceLabels.Length ? VoiceLabels[ch] : $"V{ch + 1}";
            var vFt = GetCachedText(vLbl, 10, mono: true, Catalog.TraceBrush(ch), bold: true);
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
        if (Snapshot is not { } snap || snap.TotalVoices <= 0 || _positionRows.Count == 0) return false;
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

    private FormattedText GetCachedText(string text, double size, bool mono, IBrush brush, bool bold = false)
    {
        int sizeKey = (int)Math.Round(size * 10);
        var key = (text, brush, bold, sizeKey, mono);
        if (_textCache.TryGetValue(key, out var cached))
            return cached;

        if (_textCache.Count > 2048)
            _textCache.Clear();

        var tf = mono ? (bold ? MonoBoldFont : MonoFont) : (bold ? UiBoldFont : UiFont);
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, size, brush);
        _textCache[key] = ft;
        return ft;
    }
}
