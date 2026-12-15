using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using ChipForge.Core;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Controls;

/// <summary>
/// Modern pattern/orderlist matrix control inspired by Furnace &amp; GoatTracker Ultra.
/// Rows are synchronized song positions (grouped by strophe/bar), columns are SID voices (V1..V9).
/// Hovering a pattern highlights all occurrences of that pattern across the song.
/// </summary>
public sealed class TrackerOrderMatrixControl : Control
{
    public const double HeaderHeight = 38.0;
    public const double BarGutterWidth = 44.0;
    public const double CellWidth = 30.0;
    public const double RowHeight = 21.0;

    private static readonly StreamGeometry PlayTriangleGeo = BuildPlayTriangle();

    private static StreamGeometry BuildPlayTriangle()
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        ctx.BeginFigure(new Point(0.0, 0.0), isFilled: true);
        ctx.LineTo(new Point(6.0, 4.0));
        ctx.LineTo(new Point(0.0, 8.0));
        ctx.EndFigure(isClosed: true);
        return g;
    }

    private static readonly Typeface MonoFont = new("JetBrains Mono, Cascadia Mono, Consolas, monospace");
    private static readonly Typeface MonoBoldFont = new(MonoFont.FontFamily, FontStyle.Normal, FontWeight.SemiBold);
    private static readonly Typeface UiFont = new("Inter, Segoe UI, sans-serif");
    private static readonly Typeface UiBoldFont = new(UiFont.FontFamily, FontStyle.Normal, FontWeight.SemiBold);

    private bool IsLight => ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light;

    private static readonly IBrush DkBgBrush = new ImmutableSolidColorBrush(Color.Parse("#0F131B"));
    private static readonly IBrush DkHeaderBgBrush = new ImmutableSolidColorBrush(Color.Parse("#141924"));
    private static readonly IBrush DkRowAltBrush = new ImmutableSolidColorBrush(Color.Parse("#121722"));
    private static readonly IBrush DkPlayRowBrush = new ImmutableSolidColorBrush(Color.FromArgb(44, 240, 180, 90));
    private static readonly IBrush DkSelectedRowBrush = new ImmutableSolidColorBrush(Color.FromArgb(40, 90, 165, 255));
    private static readonly IBrush DkHoverPatBrush = new ImmutableSolidColorBrush(Color.FromArgb(88, 240, 180, 90));
    private static readonly IBrush DkMutedTextBrush = new ImmutableSolidColorBrush(Color.Parse("#6F7C94"));
    private static readonly IBrush DkBrightTextBrush = new ImmutableSolidColorBrush(Color.Parse("#E6EDF7"));
    private static readonly IBrush DkAmberBrush = new ImmutableSolidColorBrush(Color.Parse("#F0B45A"));
    private static readonly IBrush DkTransposeBadgeBrush = new ImmutableSolidColorBrush(Color.Parse("#A78BFA"));
    private static readonly IBrush DkLoopMarkerBrush = new ImmutableSolidColorBrush(Color.Parse("#22D3EE"));
    private static readonly IPen DkGridLinePen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#1D2433")), 1);
    private static readonly IPen DkChipSepPen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#2D374D")), 1);
    private static readonly IPen DkStropheSepPen = new Pen(new ImmutableSolidColorBrush(Color.FromArgb(140, 240, 180, 90)), 1);
    private static readonly IPen DkHoverBorderPen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#F0B45A")), 1.2);
    private static readonly IPen DkFocusBorderPen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#38BDF8")), 1.6);

    private static readonly IBrush LtBgBrush = new ImmutableSolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IBrush LtHeaderBgBrush = new ImmutableSolidColorBrush(Color.Parse("#EAEEF4"));
    private static readonly IBrush LtRowAltBrush = new ImmutableSolidColorBrush(Color.Parse("#F6F8FB"));
    private static readonly IBrush LtPlayRowBrush = new ImmutableSolidColorBrush(Color.FromArgb(52, 217, 119, 6));
    private static readonly IBrush LtSelectedRowBrush = new ImmutableSolidColorBrush(Color.FromArgb(40, 31, 122, 224));
    private static readonly IBrush LtHoverPatBrush = new ImmutableSolidColorBrush(Color.FromArgb(64, 217, 119, 6));
    private static readonly IBrush LtMutedTextBrush = new ImmutableSolidColorBrush(Color.Parse("#647084"));
    private static readonly IBrush LtBrightTextBrush = new ImmutableSolidColorBrush(Color.Parse("#181C23"));
    private static readonly IBrush LtAmberBrush = new ImmutableSolidColorBrush(Color.Parse("#C97406"));
    private static readonly IBrush LtTransposeBadgeBrush = new ImmutableSolidColorBrush(Color.Parse("#7C3AED"));
    private static readonly IBrush LtLoopMarkerBrush = new ImmutableSolidColorBrush(Color.Parse("#0891B2"));
    private static readonly IPen LtGridLinePen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#E4E9F1")), 1);
    private static readonly IPen LtChipSepPen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#C5CEDC")), 1);
    private static readonly IPen LtStropheSepPen = new Pen(new ImmutableSolidColorBrush(Color.FromArgb(165, 217, 119, 6)), 1);
    private static readonly IPen LtHoverBorderPen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#D97706")), 1.2);
    private static readonly IPen LtFocusBorderPen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#0284C7")), 1.6);

    private IBrush BgBrush => IsLight ? LtBgBrush : DkBgBrush;
    private IBrush HeaderBgBrush => IsLight ? LtHeaderBgBrush : DkHeaderBgBrush;
    private IBrush RowAltBrush => IsLight ? LtRowAltBrush : DkRowAltBrush;
    private IBrush PlayRowBrush => IsLight ? LtPlayRowBrush : DkPlayRowBrush;
    private IBrush SelectedRowBrush => IsLight ? LtSelectedRowBrush : DkSelectedRowBrush;
    private IBrush HoverPatBrush => IsLight ? LtHoverPatBrush : DkHoverPatBrush;
    private IBrush MutedTextBrush => IsLight ? LtMutedTextBrush : DkMutedTextBrush;
    private IBrush BrightTextBrush => IsLight ? LtBrightTextBrush : DkBrightTextBrush;
    private IBrush AmberBrush => IsLight ? LtAmberBrush : DkAmberBrush;
    private IBrush TransposeBadgeBrush => IsLight ? LtTransposeBadgeBrush : DkTransposeBadgeBrush;
    private IBrush LoopMarkerBrush => IsLight ? LtLoopMarkerBrush : DkLoopMarkerBrush;
    private IPen GridLinePen => IsLight ? LtGridLinePen : DkGridLinePen;
    private IPen ChipSepPen => IsLight ? LtChipSepPen : DkChipSepPen;
    private IPen StropheSepPen => IsLight ? LtStropheSepPen : DkStropheSepPen;
    private IPen HoverBorderPen => IsLight ? LtHoverBorderPen : DkHoverBorderPen;
    private IPen FocusBorderPen => IsLight ? LtFocusBorderPen : DkFocusBorderPen;

    private static readonly IBrush[] DkVoiceChipBgBrushes = CreateVoiceAlphaBrushes(30);
    private static readonly IBrush[] DkVoiceTextBrushes = CreateVoiceAlphaBrushes(230);
    private static readonly IBrush[] LtVoiceChipBgBrushes = CreateVoiceAlphaBrushes(42, darken: true);
    private static readonly IBrush[] LtVoiceTextBrushes = CreateVoiceAlphaBrushes(255, darken: true);
    private IBrush[] VoiceChipBgBrushes => IsLight ? LtVoiceChipBgBrushes : DkVoiceChipBgBrushes;
    private IBrush[] VoiceTextBrushes => IsLight ? LtVoiceTextBrushes : DkVoiceTextBrushes;
    private static readonly string[] Hex2Labels = CreateHex2Labels();
    private static readonly string[] VoiceLabels = ["V1", "V2", "V3", "V4", "V5", "V6", "V7", "V8", "V9"];
    private static readonly string[] SidLabels = ["SID 1", "SID 2", "SID 3"];

    private readonly Dictionary<(string Text, IBrush Brush, bool Bold, int SizeKey, bool Mono), FormattedText> _textCache = [];
    private readonly List<int> _positionRows = [];
    private int? _pendingHexNibble;

    public TrackerOrderMatrixControl()
    {
        Focusable = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    private static IBrush[] CreateVoiceAlphaBrushes(byte alpha, bool darken = false)
    {
        var arr = new IBrush[9];
        for (int i = 0; i < arr.Length; i++)
        {
            var c = Catalog.TraceColor(i);
            byte r = darken ? (byte)(c.R * 0.65) : c.R;
            byte g = darken ? (byte)(c.G * 0.65) : c.G;
            byte b = darken ? (byte)(c.B * 0.65) : c.B;
            arr[i] = new ImmutableSolidColorBrush(Color.FromArgb(alpha, r, g, b));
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
    public double ViewportHeight { get; set; }
    public int FocusedOrderChannel { get; set; }
    public int FocusedOrderSlotIndex { get; set; }

    public event Action<int, TrackerOrderEntry>? OrderCellClicked;
    public event Action<int, TrackerOrderEntry>? OrderCellDoubleClicked;
    public event Action<int>? PatternHovered;
    public event Action<int, int, int>? OrderPatternAssignedRequested;
    public event Action<int, int>? OrderSlotInsertRequested;
    public event Action<int, int>? OrderSlotDeleteRequested;
    public event Action<int, int>? OrderMakeUniqueRequested;
    public event Action<int, int>? OrderLoopToggleRequested;
    public event Action<int, int, int>? OrderTransposeDeltaRequested;
    public event Action<int, int, int>? OrderRepeatDeltaRequested;
    public event Action<int, int, OrderContextAction>? OrderContextActionRequested;
    public event Action<string>? StatusNoticeRequested;

    private void NotifyStatus(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        StatusNoticeRequested?.Invoke(message);
        if (DataContext is MainViewModel mvm)
            mvm.Session.NotifyStatus(message);
    }

    public (int FirstIndex, int LastIndex) GetVisibleRowRange()
    {
        if (_positionRows.Count == 0)
            return (0, -1);
        double visTop = Math.Max(0, ViewportOffsetY);
        double svHeight = (Parent as ScrollViewer)?.Viewport.Height ?? 0;
        double visH = ViewportHeight > 0
            ? ViewportHeight
            : (svHeight > 0 ? svHeight : Bounds.Height);
        visH = Math.Max(RowHeight, visH);
        int firstIdx = Math.Max(0, (int)((visTop - HeaderHeight) / RowHeight) - 1);
        int lastIdx = Math.Min(_positionRows.Count - 1, (int)((visTop + visH - HeaderHeight) / RowHeight) + 2);
        return (firstIdx, lastIdx);
    }

    public void SetFocusedSlot(int ch, int slotIdx)
    {
        FocusedOrderChannel = Math.Max(0, ch);
        FocusedOrderSlotIndex = Math.Max(0, slotIdx);
        _pendingHexNibble = null;
        InvalidateVisual();
    }

    public void SetSnapshot(PreviewTrackerSnapshot? snapshot)
    {
        Snapshot = snapshot;
        _positionRows.Clear();
        _pendingHexNibble = null;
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
            FocusedOrderChannel = Math.Clamp(FocusedOrderChannel, 0, Math.Max(0, snapshot.TotalVoices - 1));
            int maxSlot = FocusedOrderChannel < snapshot.ChannelOrders.Count
                ? Math.Max(0, snapshot.ChannelOrders[FocusedOrderChannel].Count - 1)
                : 0;
            FocusedOrderSlotIndex = Math.Clamp(FocusedOrderSlotIndex, 0, maxSlot);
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
        var (firstIdx, lastIdx) = GetVisibleRowRange();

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
                using (ctx.PushTransform(Matrix.CreateTranslation(4.5, y + (RowHeight - 8.0) * 0.5)))
                    ctx.DrawGeometry(AmberBrush, null, PlayTriangleGeo);
            }

            // Strophe boundary separator
            if (i > 0 && snap.StropheCount > 1 && snap.StropheStrideRows > 0)
            {
                int prevStrophe = snap.StropheForRow(_positionRows[i - 1]);
                int curStrophe = snap.StropheForRow(rowStart);
                if (curStrophe != prevStrophe)
                    ctx.DrawLine(StropheSepPen, new Point(0, y), new Point(totalW, y));
            }

            // Bar label in left gutter (12px reserved left of text for play triangle)
            int bar = snap.BarForRow(rowStart);
            int prevBar = i > 0 ? snap.BarForRow(_positionRows[i - 1]) : -1;
            string barLbl = bar == prevBar ? "·" : $"T{bar}";
            var barFt = GetCachedText(barLbl, 9.5, mono: true, i == playIdx ? AmberBrush : MutedTextBrush);
            ctx.DrawText(barFt, new Point(bar == prevBar ? 19 : 13, y + (RowHeight - barFt.Height) * 0.5));

            // Pattern cells for each voice
            for (int ch = 0; ch < voices; ch++)
            {
                double x = BarGutterWidth + ch * CellWidth;
                var entry = snap.FindOrderEntryAtRow(ch, rowStart);
                if (entry is null) continue;

                bool isStartOfEntry = entry.StartRow == rowStart;
                bool isHoveredPat = HoveredPatternId >= 0 && entry.PatternId == HoveredPatternId;
                bool isFocusedCell = isStartOfEntry && ch == FocusedOrderChannel && entry.OrderIndex == FocusedOrderSlotIndex;
                bool isLoopSlot = isStartOfEntry
                    && ch < snap.ChannelLoopOrderIndices.Count
                    && entry.OrderIndex == snap.ChannelLoopOrderIndices[ch];
                int vci = VoiceColorIdx(ch);

                var chipRect = new Rect(x + 2, y + 2, CellWidth - 4, RowHeight - 4);
                if (isHoveredPat)
                {
                    ctx.DrawRectangle(HoverPatBrush, isFocusedCell ? FocusBorderPen : HoverBorderPen, chipRect, 3, 3);
                }
                else if (isStartOfEntry)
                {
                    ctx.DrawRectangle(VoiceChipBgBrushes[vci], isFocusedCell ? FocusBorderPen : null, chipRect, 3, 3);
                }

                if (isLoopSlot)
                {
                    ctx.FillRectangle(LoopMarkerBrush, new Rect(x + 2, y + 3, 2.5, RowHeight - 6));
                    var loopFt = GetCachedText("↺", 7.5, mono: false, LoopMarkerBrush, bold: true);
                    ctx.DrawText(loopFt, new Point(x + 3.5, y + 1.0));
                }

                string txt = isFocusedCell && _pendingHexNibble is { } nib
                    ? $"{nib:X1}_"
                    : ((uint)entry.PatternId < (uint)Hex2Labels.Length ? Hex2Labels[entry.PatternId] : $"{entry.PatternId:X2}");
                IBrush txtBrush = isHoveredPat || (isFocusedCell && _pendingHexNibble.HasValue)
                    ? BrightTextBrush
                    : (isStartOfEntry
                        ? VoiceTextBrushes[vci]
                        : MutedTextBrush);
                var ft = GetCachedText(txt, 9.5, mono: true, txtBrush, isStartOfEntry);
                double textX = isLoopSlot
                    ? x + 10.5 + (CellWidth - 10.5 - ft.Width) * 0.5
                    : x + (CellWidth - ft.Width) * 0.5;
                ctx.DrawText(ft, new Point(textX, y + (RowHeight - ft.Height) * 0.5));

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

        var titleFt = GetCachedText("ORDER", 9.0, mono: false, MutedTextBrush, bold: true);
        ctx.DrawText(titleFt, new Point(8, hy + 20));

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
            var vFt = GetCachedText(vLbl, 10, mono: true, IsLight ? VoiceTextBrushes[VoiceColorIdx(ch)] : Catalog.TraceBrush(ch), bold: true);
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
            string loopTag = ch < snap.ChannelLoopOrderIndices.Count && entry.OrderIndex == snap.ChannelLoopOrderIndices[ch]
                ? " · ↺ Loop"
                : "";
            int sharedChannels = snap.FindPatternOccurrences(entry.PatternId)
                .Select(o => o.Channel)
                .Distinct()
                .Count();
            string sharedHint = sharedChannels > 1
                ? $"\n{Loc.Format("TrackerSharedPatternTip", $"P{entry.PatternId:X2}", sharedChannels)}"
                : "";
            ToolTip.SetTip(this, Loc.Format(
                "TrackerOrderCellTip",
                (ch / 3) + 1,
                (ch % 3) + 1,
                $"{entry.OrderIndex:X2}",
                $"{entry.PatternId:X2}",
                snap.BarForRow(entry.StartRow),
                entry.PatternLength,
                rep,
                tr,
                loopTag,
                sharedHint));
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
        Focus();
        if (Snapshot is null || _positionRows.Count == 0) return;
        var pos = e.GetPosition(this);
        if (TryHitTest(pos, out int ch, out var entry))
        {
            FocusedOrderChannel = ch;
            FocusedOrderSlotIndex = entry.OrderIndex;
            _pendingHexNibble = null;
            InvalidateVisual();

            if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
            {
                OrderCellClicked?.Invoke(ch, entry);
                ShowOrderContextMenu(ch, entry.OrderIndex);
                e.Handled = true;
                return;
            }

            if (e.ClickCount >= 2)
                OrderCellDoubleClicked?.Invoke(ch, entry);
            else
                OrderCellClicked?.Invoke(ch, entry);
            e.Handled = true;
        }
    }

    private void ShowOrderContextMenu(int ch, int slotIdx)
    {
        MenuItem MakeItem(string text, OrderContextAction action)
        {
            var mi = new MenuItem { Header = text };
            mi.Click += (_, _) =>
            {
                if (action is OrderContextAction.NewEmpty or OrderContextAction.MakeUnique
                    && Snapshot is { } snap && snap.Patterns.Count >= Gt2Constants.MaxPatterns)
                {
                    NotifyStatus(Loc.Format("TrackerOrdPatternLimitNew", Gt2Constants.MaxPatterns));
                    return;
                }
                OrderContextActionRequested?.Invoke(ch, slotIdx, action);
            };
            return mi;
        }

        var menu = new ContextMenu
        {
            Items =
            {
                MakeItem(Loc.Instance["TrackerOrdMenuNewEmpty"], OrderContextAction.NewEmpty),
                MakeItem(Loc.Instance["TrackerOrdMenuMakeUnique"], OrderContextAction.MakeUnique),
                MakeItem(Loc.Instance["TrackerOrdMenuInsert"], OrderContextAction.InsertSlot),
                MakeItem(Loc.Instance["TrackerOrdMenuDuplicate"], OrderContextAction.DuplicateSlot),
                MakeItem(Loc.Instance["TrackerOrdMenuDelete"], OrderContextAction.DeleteSlot),
                new Separator(),
                MakeItem(Loc.Instance["TrackerOrdMenuRepInc"], OrderContextAction.RepeatIncrement),
                MakeItem(Loc.Instance["TrackerOrdMenuRepDec"], OrderContextAction.RepeatDecrement),
                MakeItem(Loc.Instance["TrackerOrdMenuTrInc"], OrderContextAction.TransposeIncrement),
                MakeItem(Loc.Instance["TrackerOrdMenuTrDec"], OrderContextAction.TransposeDecrement),
                MakeItem(Loc.Instance["TrackerOrdMenuTrReset"], OrderContextAction.TransposeReset),
                new Separator(),
                MakeItem(Loc.Instance["TrackerOrdMenuSetLoop"], OrderContextAction.SetLoop),
            }
        };
        menu.Open(this);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || Snapshot is not { } snap || snap.TotalVoices <= 0) return;

        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

        int ch = Math.Clamp(FocusedOrderChannel, 0, snap.TotalVoices - 1);
        var chOrd = ch < snap.ChannelOrders.Count ? snap.ChannelOrders[ch] : [];
        if (chOrd.Count == 0) return;
        int slotIdx = Math.Clamp(FocusedOrderSlotIndex, 0, chOrd.Count - 1);

        if (e.Key == Key.Escape)
        {
            if (_pendingHexNibble.HasValue)
            {
                _pendingHexNibble = null;
                InvalidateVisual();
                e.Handled = true;
            }
            return;
        }

        if (ctrl && !shift && !alt && e.Key == Key.D)
        {
            _pendingHexNibble = null;
            if (snap.Patterns.Count >= Gt2Constants.MaxPatterns)
                NotifyStatus(Loc.Format("TrackerOrdPatternLimitUnique", Gt2Constants.MaxPatterns));
            else
                OrderMakeUniqueRequested?.Invoke(ch, slotIdx);
            e.Handled = true;
            return;
        }

        if (ctrl && !shift && !alt && e.Key == Key.L)
        {
            _pendingHexNibble = null;
            OrderLoopToggleRequested?.Invoke(ch, slotIdx);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Insert && !ctrl && !alt)
        {
            _pendingHexNibble = null;
            OrderSlotInsertRequested?.Invoke(ch, slotIdx);
            e.Handled = true;
            return;
        }

        if ((e.Key == Key.Delete || e.Key == Key.Back) && !ctrl && !alt)
        {
            _pendingHexNibble = null;
            OrderSlotDeleteRequested?.Invoke(ch, slotIdx);
            e.Handled = true;
            return;
        }

        if ((e.Key == Key.OemOpenBrackets && !ctrl && !alt) || (shift && !ctrl && !alt && e.Key == Key.Down))
        {
            _pendingHexNibble = null;
            OrderTransposeDeltaRequested?.Invoke(ch, slotIdx, -1);
            e.Handled = true;
            return;
        }

        if ((e.Key == Key.OemCloseBrackets && !ctrl && !alt) || (shift && !ctrl && !alt && e.Key == Key.Up))
        {
            _pendingHexNibble = null;
            OrderTransposeDeltaRequested?.Invoke(ch, slotIdx, +1);
            e.Handled = true;
            return;
        }

        if (((e.Key == Key.Add || e.Key == Key.OemPlus) && !ctrl && !alt) || (ctrl && shift && !alt && e.Key == Key.Up))
        {
            _pendingHexNibble = null;
            OrderRepeatDeltaRequested?.Invoke(ch, slotIdx, +1);
            e.Handled = true;
            return;
        }

        if (((e.Key == Key.Subtract || e.Key == Key.OemMinus) && !ctrl && !alt) || (ctrl && shift && !alt && e.Key == Key.Down))
        {
            _pendingHexNibble = null;
            OrderRepeatDeltaRequested?.Invoke(ch, slotIdx, -1);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers == KeyModifiers.None)
        {
            int? hexNibble = e.Key switch
            {
                >= Key.D0 and <= Key.D9 => e.Key - Key.D0,
                >= Key.NumPad0 and <= Key.NumPad9 => e.Key - Key.NumPad0,
                >= Key.A and <= Key.F => 10 + (e.Key - Key.A),
                _ => null,
            };
            if (hexNibble is { } nib)
            {
                if (_pendingHexNibble is null)
                {
                    _pendingHexNibble = nib;
                    InvalidateVisual();
                }
                else
                {
                    int pid = (_pendingHexNibble.Value << 4) | nib;
                    _pendingHexNibble = null;
                    if (pid >= Gt2Constants.MaxPatterns)
                    {
                        NotifyStatus(Loc.Format("TrackerOrdInvalidPatternId", pid, Gt2Constants.MaxPatterns));
                    }
                    else if (pid > snap.Patterns.Count)
                    {
                        NotifyStatus(Loc.Format("TrackerOrdPatternMissing", pid, snap.Patterns.Count, Gt2Constants.MaxPatterns));
                    }
                    else
                    {
                        OrderPatternAssignedRequested?.Invoke(ch, slotIdx, pid);
                    }
                    InvalidateVisual();
                }
                e.Handled = true;
                return;
            }

            switch (e.Key)
            {
                case Key.Up:
                    if (slotIdx > 0)
                    {
                        FocusedOrderChannel = ch;
                        FocusedOrderSlotIndex = slotIdx - 1;
                        _pendingHexNibble = null;
                        OrderCellClicked?.Invoke(ch, chOrd[FocusedOrderSlotIndex]);
                        InvalidateVisual();
                    }
                    e.Handled = true;
                    return;
                case Key.Down:
                    if (slotIdx + 1 < chOrd.Count)
                    {
                        FocusedOrderChannel = ch;
                        FocusedOrderSlotIndex = slotIdx + 1;
                        _pendingHexNibble = null;
                        OrderCellClicked?.Invoke(ch, chOrd[FocusedOrderSlotIndex]);
                        InvalidateVisual();
                    }
                    e.Handled = true;
                    return;
                case Key.Left:
                    if (ch > 0)
                    {
                        int nextCh = ch - 1;
                        var nextEntry = snap.FindOrderEntryAtRow(nextCh, chOrd[slotIdx].StartRow);
                        FocusedOrderChannel = nextCh;
                        FocusedOrderSlotIndex = nextEntry?.OrderIndex ?? 0;
                        _pendingHexNibble = null;
                        if (nextEntry is not null)
                            OrderCellClicked?.Invoke(nextCh, nextEntry);
                        InvalidateVisual();
                    }
                    e.Handled = true;
                    return;
                case Key.Right:
                    if (ch + 1 < snap.TotalVoices)
                    {
                        int nextCh = ch + 1;
                        var nextEntry = snap.FindOrderEntryAtRow(nextCh, chOrd[slotIdx].StartRow);
                        FocusedOrderChannel = nextCh;
                        FocusedOrderSlotIndex = nextEntry?.OrderIndex ?? 0;
                        _pendingHexNibble = null;
                        if (nextEntry is not null)
                            OrderCellClicked?.Invoke(nextCh, nextEntry);
                        InvalidateVisual();
                    }
                    e.Handled = true;
                    return;
            }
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
