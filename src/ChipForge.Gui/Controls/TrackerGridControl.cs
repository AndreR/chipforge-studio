using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using ChipForge.Core;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Controls;

/// <summary>
/// Modern 3/6/9-channel SID Tracker Grid with Compact &amp; Wide (human-readable) modes,
/// Chip filter (All / SID 1..3), Full-Song / Single-Pattern / Song-Flow views,
/// sticky headers &amp; gutter, live playhead highlight, click-to-seek, mute/solo and Synth jump.
/// </summary>
public sealed class TrackerGridControl : Control
{
    public const double HeaderHeight = 46.0;
    public const double GutterWidth = 74.0;
    public const double CompactColWidth = 124.0;
    public const double WideColWidth = 212.0;
    public const double RowHeight = 20.0;

    private static readonly Typeface MonoFont = new("JetBrains Mono, Cascadia Mono, Consolas, monospace");
    private static readonly Typeface MonoBoldFont = new(MonoFont.FontFamily, FontStyle.Normal, FontWeight.SemiBold);
    private static readonly Typeface UiFont = new("Inter, Segoe UI, sans-serif");
    private static readonly Typeface UiBoldFont = new(UiFont.FontFamily, FontStyle.Normal, FontWeight.SemiBold);

    private bool IsLight => ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light;

    private static readonly IBrush DkBgBrush = new ImmutableSolidColorBrush(Color.Parse("#0B0E14"));
    private static readonly IBrush DkHeaderBgBrush = new ImmutableSolidColorBrush(Color.Parse("#131822"));
    private static readonly IBrush DkGutterBgBrush = new ImmutableSolidColorBrush(Color.Parse("#10141D"));
    private static readonly IBrush DkBeatRowBrush = new ImmutableSolidColorBrush(Color.Parse("#111723"));
    private static readonly IBrush DkBarRowBrush = new ImmutableSolidColorBrush(Color.Parse("#161D2C"));
    private static readonly IBrush DkPlayRowBrush = new ImmutableSolidColorBrush(Color.FromArgb(52, 240, 180, 90));
    private static readonly IBrush DkSelectedCellBrush = new ImmutableSolidColorBrush(Color.FromArgb(62, 90, 165, 255));
    private static readonly IBrush DkBlockSelBrush = new ImmutableSolidColorBrush(Color.FromArgb(46, 56, 189, 248));
    private static readonly IBrush DkEditCellBrush = new ImmutableSolidColorBrush(Color.FromArgb(46, 240, 180, 90));
    private static readonly IBrush DkEditSubColBrush = new ImmutableSolidColorBrush(Color.FromArgb(95, 240, 180, 90));
    private static readonly IBrush DkHoveredPatBlockBrush = new ImmutableSolidColorBrush(Color.FromArgb(24, 240, 180, 90));
    private static readonly IBrush DkMutedColBrush = new ImmutableSolidColorBrush(Color.FromArgb(120, 8, 10, 15));
    private static readonly IBrush DkAmberBrush = new ImmutableSolidColorBrush(Color.Parse("#F0B45A"));
    private static readonly IBrush DkPatBadgeBgBrush = new ImmutableSolidColorBrush(Color.FromArgb(185, 22, 29, 44));
    private static readonly IBrush DkOutOfScaleBrush = new ImmutableSolidColorBrush(Color.FromArgb(200, 248, 113, 113));
    private static readonly IBrush DkMutedDotBrush = new ImmutableSolidColorBrush(Color.Parse("#444D5E"));
    private static readonly IBrush DkConflictBadgeBgBrush = new ImmutableSolidColorBrush(Color.FromArgb(42, 248, 113, 113));
    private static readonly IPen DkConflictBadgeBorderPen = new Pen(new ImmutableSolidColorBrush(Color.FromArgb(150, 248, 113, 113)), 1);
    private static readonly IBrush DkWarnTriangleBrush = new ImmutableSolidColorBrush(Color.Parse("#F59E0B"));
    private static readonly IPen DkWarnExclPen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#131822")), 1.3);

    private static readonly IBrush LtBgBrush = new ImmutableSolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IBrush LtHeaderBgBrush = new ImmutableSolidColorBrush(Color.Parse("#EAEEF4"));
    private static readonly IBrush LtGutterBgBrush = new ImmutableSolidColorBrush(Color.Parse("#F3F5F9"));
    private static readonly IBrush LtBeatRowBrush = new ImmutableSolidColorBrush(Color.Parse("#F7F9FC"));
    private static readonly IBrush LtBarRowBrush = new ImmutableSolidColorBrush(Color.Parse("#EDF1F7"));
    private static readonly IBrush LtPlayRowBrush = new ImmutableSolidColorBrush(Color.FromArgb(46, 217, 119, 6));
    private static readonly IBrush LtSelectedCellBrush = new ImmutableSolidColorBrush(Color.FromArgb(42, 31, 122, 224));
    private static readonly IBrush LtBlockSelBrush = new ImmutableSolidColorBrush(Color.FromArgb(38, 14, 165, 233));
    private static readonly IBrush LtEditCellBrush = new ImmutableSolidColorBrush(Color.FromArgb(44, 217, 119, 6));
    private static readonly IBrush LtEditSubColBrush = new ImmutableSolidColorBrush(Color.FromArgb(88, 217, 119, 6));
    private static readonly IBrush LtHoveredPatBlockBrush = new ImmutableSolidColorBrush(Color.FromArgb(30, 217, 119, 6));
    private static readonly IBrush LtMutedColBrush = new ImmutableSolidColorBrush(Color.FromArgb(130, 236, 240, 246));
    private static readonly IBrush LtAmberBrush = new ImmutableSolidColorBrush(Color.Parse("#C97406"));
    private static readonly IBrush LtPatBadgeBgBrush = new ImmutableSolidColorBrush(Color.FromArgb(220, 232, 237, 245));
    private static readonly IBrush LtOutOfScaleBrush = new ImmutableSolidColorBrush(Color.FromArgb(215, 220, 38, 38));
    private static readonly IBrush LtMutedDotBrush = new ImmutableSolidColorBrush(Color.Parse("#B0BAC9"));
    private static readonly IBrush LtConflictBadgeBgBrush = new ImmutableSolidColorBrush(Color.FromArgb(30, 220, 38, 38));
    private static readonly IPen LtConflictBadgeBorderPen = new Pen(new ImmutableSolidColorBrush(Color.FromArgb(150, 220, 38, 38)), 1);
    private static readonly IBrush LtWarnTriangleBrush = new ImmutableSolidColorBrush(Color.Parse("#D97706"));
    private static readonly IPen LtWarnExclPen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#FFFFFF")), 1.3);

    private IBrush BgBrush => IsLight ? LtBgBrush : DkBgBrush;
    private IBrush HeaderBgBrush => IsLight ? LtHeaderBgBrush : DkHeaderBgBrush;
    private IBrush GutterBgBrush => IsLight ? LtGutterBgBrush : DkGutterBgBrush;
    private IBrush BeatRowBrush => IsLight ? LtBeatRowBrush : DkBeatRowBrush;
    private IBrush BarRowBrush => IsLight ? LtBarRowBrush : DkBarRowBrush;
    private IBrush PlayRowBrush => IsLight ? LtPlayRowBrush : DkPlayRowBrush;
    private IBrush SelectedCellBrush => IsLight ? LtSelectedCellBrush : DkSelectedCellBrush;
    private IBrush BlockSelBrush => IsLight ? LtBlockSelBrush : DkBlockSelBrush;
    private IBrush EditCellBrush => IsLight ? LtEditCellBrush : DkEditCellBrush;
    private IBrush EditSubColBrush => IsLight ? LtEditSubColBrush : DkEditSubColBrush;
    private IBrush HoveredPatBlockBrush => IsLight ? LtHoveredPatBlockBrush : DkHoveredPatBlockBrush;
    private IBrush MutedColBrush => IsLight ? LtMutedColBrush : DkMutedColBrush;
    private IBrush AmberBrush => IsLight ? LtAmberBrush : DkAmberBrush;
    private IBrush PatBadgeBgBrush => IsLight ? LtPatBadgeBgBrush : DkPatBadgeBgBrush;
    private IBrush OutOfScaleBrush => IsLight ? LtOutOfScaleBrush : DkOutOfScaleBrush;
    private IBrush MutedDotBrush => IsLight ? LtMutedDotBrush : DkMutedDotBrush;
    private IBrush ConflictBadgeBgBrush => IsLight ? LtConflictBadgeBgBrush : DkConflictBadgeBgBrush;
    private IPen ConflictBadgeBorderPen => IsLight ? LtConflictBadgeBorderPen : DkConflictBadgeBorderPen;
    private IBrush WarnTriangleBrush => IsLight ? LtWarnTriangleBrush : DkWarnTriangleBrush;
    private IPen WarnExclPen => IsLight ? LtWarnExclPen : DkWarnExclPen;
    private static readonly StreamGeometry WarningTriangleGeo = BuildWarningTriangle();
    private static readonly IBrush[] ChipAccentBrushes = CreateVoiceAlphaBrushes(180);

    private Color BookmarkColor => IsLight ? Color.Parse("#0284C7") : Color.Parse("#38BDF8");
    private Color ChordColor => IsLight ? Color.Parse("#7C3AED") : Color.Parse("#C084FC");
    private Color PatTagColor => IsLight ? Color.Parse("#475569") : Color.Parse("#8FA4C7");
    private Color NoteRestColor => IsLight ? Color.Parse("#CBD5E1") : Color.Parse("#2A3346");
    private Color NoteKeyOffColor => IsLight ? Color.Parse("#DC2626") : Color.Parse("#E57373");
    private Color NoteKeyOnColor => IsLight ? Color.Parse("#15803D") : Color.Parse("#4ADE80");
    private Color NoteDefaultColor => IsLight ? Color.Parse("#181C23") : Color.Parse("#E6EDF7");
    private Color EmptyCellColor => IsLight ? Color.Parse("#CBD5E1") : Color.Parse("#263042");
    private Color FxSpecialColor => IsLight ? Color.Parse("#C26D06") : Color.Parse("#F0B45A");
    private Color FxNormalColor => IsLight ? Color.Parse("#1D6FD8") : Color.Parse("#6CB6FF");
    private Color GutterBarColor => IsLight ? Color.Parse("#1E293B") : Color.Parse("#C4D2E8");
    private Color GutterDimColor => IsLight ? Color.Parse("#8A96A8") : Color.Parse("#5F6D85");
    private Color GutterBarTagColor => IsLight ? Color.Parse("#475569") : Color.Parse("#7F93B3");
    private Color ChipLabelColor => IsLight ? Color.Parse("#334155") : Color.Parse("#B9C7DC");
    private Color FilterOffColor => IsLight ? Color.Parse("#94A3B8") : Color.Parse("#4B5870");
    private Color ConflictRedColor => IsLight ? Color.Parse("#DC2626") : Color.Parse("#F87171");
    private Color HeaderPatColor => IsLight ? Color.Parse("#475569") : Color.Parse("#8EA2C2");
    private Color HeaderSubColColor => IsLight ? Color.Parse("#7B8798") : Color.Parse("#4A566B");

    private static readonly IPen DkRowLinePen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#141B27")), 1);
    private static readonly IPen DkBarLinePen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#273248")), 1);
    private static readonly IPen DkColLinePen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#1B2230")), 1);
    private static readonly IPen DkChipSepPen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#323F58")), 1.2);
    private static readonly IPen DkStropheLinePen = new Pen(new ImmutableSolidColorBrush(Color.FromArgb(165, 240, 180, 90)), 1.4);
    private static readonly IPen DkBookmarkLinePen = new Pen(new ImmutableSolidColorBrush(Color.FromArgb(200, 56, 189, 248)), 1.6);
    private static readonly IBrush DkBookmarkTagBgBrush = new ImmutableSolidColorBrush(Color.FromArgb(215, 16, 42, 66));
    private static readonly IBrush DkChordPillBgBrush = new ImmutableSolidColorBrush(Color.Parse("#2A1F3D"));
    private static readonly IPen DkChordPillBorderPen = new Pen(new ImmutableSolidColorBrush(Color.FromArgb(140, 192, 132, 252)), 1);
    private static readonly IPen DkPlayBorderPen = new Pen(new ImmutableSolidColorBrush(Color.FromArgb(160, 240, 180, 90)), 1);
    private static readonly IPen DkSelBorderPen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#5AA5FF")), 1.2);
    private static readonly IPen DkEditBorderPen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#F0B45A")), 1.4);
    private static readonly IPen DkPatStartPen = new Pen(new ImmutableSolidColorBrush(Color.FromArgb(120, 140, 175, 230)), 1);

    private static readonly IPen LtRowLinePen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#EEF2F7")), 1);
    private static readonly IPen LtBarLinePen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#CBD5E1")), 1);
    private static readonly IPen LtColLinePen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#E2E8F0")), 1);
    private static readonly IPen LtChipSepPen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#B8C4D4")), 1.2);
    private static readonly IPen LtStropheLinePen = new Pen(new ImmutableSolidColorBrush(Color.FromArgb(180, 217, 119, 6)), 1.4);
    private static readonly IPen LtBookmarkLinePen = new Pen(new ImmutableSolidColorBrush(Color.FromArgb(210, 2, 132, 199)), 1.6);
    private static readonly IBrush LtBookmarkTagBgBrush = new ImmutableSolidColorBrush(Color.FromArgb(225, 224, 242, 254));
    private static readonly IBrush LtChordPillBgBrush = new ImmutableSolidColorBrush(Color.Parse("#F3E8FF"));
    private static readonly IPen LtChordPillBorderPen = new Pen(new ImmutableSolidColorBrush(Color.FromArgb(160, 124, 58, 237)), 1);
    private static readonly IPen LtPlayBorderPen = new Pen(new ImmutableSolidColorBrush(Color.FromArgb(180, 217, 119, 6)), 1);
    private static readonly IPen LtSelBorderPen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#1F7AE0")), 1.2);
    private static readonly IPen LtEditBorderPen = new Pen(new ImmutableSolidColorBrush(Color.Parse("#D97706")), 1.4);
    private static readonly IPen LtPatStartPen = new Pen(new ImmutableSolidColorBrush(Color.FromArgb(150, 100, 116, 139)), 1);

    private IPen RowLinePen => IsLight ? LtRowLinePen : DkRowLinePen;
    private IPen BarLinePen => IsLight ? LtBarLinePen : DkBarLinePen;
    private IPen ColLinePen => IsLight ? LtColLinePen : DkColLinePen;
    private IPen ChipSepPen => IsLight ? LtChipSepPen : DkChipSepPen;
    private IPen StropheLinePen => IsLight ? LtStropheLinePen : DkStropheLinePen;
    private IPen BookmarkLinePen => IsLight ? LtBookmarkLinePen : DkBookmarkLinePen;
    private IBrush BookmarkTagBgBrush => IsLight ? LtBookmarkTagBgBrush : DkBookmarkTagBgBrush;
    private IBrush ChordPillBgBrush => IsLight ? LtChordPillBgBrush : DkChordPillBgBrush;
    private IPen ChordPillBorderPen => IsLight ? LtChordPillBorderPen : DkChordPillBorderPen;
    private IPen PlayBorderPen => IsLight ? LtPlayBorderPen : DkPlayBorderPen;
    private IPen SelBorderPen => IsLight ? LtSelBorderPen : DkSelBorderPen;
    private IPen EditBorderPen => IsLight ? LtEditBorderPen : DkEditBorderPen;
    private IPen PatStartPen => IsLight ? LtPatStartPen : DkPatStartPen;

    private readonly Dictionary<(string Text, uint Color, bool Bold, int SizeKey), FormattedText> _textCache = [];
    private readonly Dictionary<uint, IBrush> _colorBrushCache = [];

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

    private static int VoiceColorIdx(int ch) => ((ch % 9) + 9) % 9;

    public PreviewTrackerSnapshot? Snapshot { get; private set; }
    public TrackerViewMode ViewMode { get; set; } = TrackerViewMode.Patterns;
    public int SinglePatternScope { get; set; } = 1; // 0 = 1V, 1 = SID (3V), 2 = All
    public bool IsWideMode { get; set; }
    public int ChipFilter { get; set; } // 0 = All, 1..3 = SID 1..3
    public bool HexRowNumbers { get; set; } = true;
    private bool _isEditMode;
    public bool IsEditMode
    {
        get => _isEditMode;
        set
        {
            if (_isEditMode == value) return;
            _isEditMode = value;
            if (_isEditMode)
                ReleaseAllHeldJamKeys();
        }
    }
    public int EditOctave { get; set; } = 4;
    public TrackerSubColumn SelectedSubColumn { get; set; } = TrackerSubColumn.Note;
    /// <summary>12-bit pitch class mask (bit 0 = C .. bit 11 = B) for scale highlighting; 0 = disabled.</summary>
    public int ScalePitchMask { get; set; }
    private readonly int[] _chipFilterConflicts = new int[3];
    private readonly HashSet<int> _sharedPatternIds = [];
    private readonly Dictionary<int, int> _patternChannelCounts = [];
    private string? _lastTip;
    public int PlayheadRow { get; set; }
    public int SelectedRow { get; set; }
    public int SelectedChannel { get; set; }
    public int SelectionAnchorRow { get; set; } = -1;
    public int SelectionAnchorChannel { get; set; } = -1;
    public TrackerSelectionColumns SelectionColumnMask { get; set; } = TrackerSelectionColumns.All;
    public int HoveredPatternId { get; set; } = -1;
    public int SinglePatternStartRow { get; set; }
    public int SinglePatternLength { get; set; } = 16;
    public Func<int, bool>? IsVoiceMutedProvider { get; set; }
    public Func<int, int, bool>? HasCellOverrideProvider { get; set; }
    public Func<int, string?>? BookmarkLabelProvider { get; set; }
    public Func<int, string?>? BarChordProvider { get; set; }

    private bool _isDraggingSelection;
    private readonly Dictionary<PhysicalKey, int> _heldJamKeys = [];

    public double ViewportOffsetX { get; set; }
    public double ViewportOffsetY { get; set; }
    public double ViewportWidth { get; set; }
    public double ViewportHeight { get; set; } = 600;

    public double ActiveColWidth
    {
        get
        {
            if (IsWideMode) return WideColWidth;
            if (Snapshot is { } snap && ViewportWidth > GutterWidth + 200)
            {
                int visVoices = Math.Max(1, GetVisibleChannelRange(snap).VisVoices);
                double fit = (ViewportWidth - GutterWidth - 18) / visVoices;
                return Math.Clamp(fit, CompactColWidth, 210.0);
            }
            return CompactColWidth;
        }
    }

    public event Action<int, int, TrackerSubColumn, bool, bool>? CellClicked;
    public event Action<int, int>? CellContextMenuRequested;
    public event Action<int>? RowSeekRequested;
    public event Action<int>? InstrumentJumpRequested;
    public event Action<int>? VoiceMuteToggled;
    public event Action<int>? VoiceSoloToggled;
    public event Action? EditModeToggleRequested;
    public event Action<int>? JamNoteOnRequested;
    public event Action<int>? JamNoteOffRequested;
    public event Action<byte>? NoteInputRequested;
    public event Action<byte>? HexNibbleInputRequested;
    public event Action<byte>? FxCommandInputRequested;
    public event Action? ExpandPatternRequested;
    public event Action? ShrinkPatternRequested;
    public event Action? ClearSubColumnRequested;
    public event Action? UndoRequested;
    public event Action? RedoRequested;
    public event Action? ResetCellRequested;
    public event Action<int>? OctaveStepRequested;
    public event Action? CopyRequested;
    public event Action? CutRequested;
    public event Action? PasteRequested;
    public event Action? MixPasteRequested;
    public event Action? FloodRequested;
    public event Action? SelectAllRequested;
    public event Action<int>? TransposeRequested;
    public event Action? InterpolateFxRequested;
    public event Action? InsertRowRequested;
    public event Action? InsertRowAllVoicesRequested;
    public event Action? DeleteRowRequested;
    public event Action? DeleteRowAllVoicesRequested;
    public event Action? PlayFromCursorRequested;
    public event Action? LoopFocusedPatternRequested;
    public event Action? ClearSelectionRequested;
    public event Action? RowAuditionRequested;
    public event Action? CommandPaletteRequested;
    public event Action? FindReplaceRequested;
    public event Action? ShortcutsHelpRequested;

    public TrackerGridControl()
    {
        Focusable = true;
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    private static StreamGeometry BuildWarningTriangle()
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        ctx.BeginFigure(new Point(5.0, 0.5), isFilled: true);
        ctx.LineTo(new Point(9.5, 9.0));
        ctx.LineTo(new Point(0.5, 9.0));
        ctx.EndFigure(isClosed: true);
        return g;
    }

    public void SetSnapshot(PreviewTrackerSnapshot? snapshot)
    {
        Snapshot = snapshot;
        for (int c = 0; c < 3; c++)
            _chipFilterConflicts[c] = snapshot is not null && c < snapshot.NumSids ? snapshot.CountChipFilterConflicts(c) : 0;
        _sharedPatternIds.Clear();
        _patternChannelCounts.Clear();
        if (snapshot is not null)
        {
            var patChans = new Dictionary<int, HashSet<int>>();
            for (int ch = 0; ch < snapshot.ChannelOrders.Count; ch++)
            {
                foreach (var ord in snapshot.ChannelOrders[ch])
                {
                    if (!patChans.TryGetValue(ord.PatternId, out var set))
                    {
                        set = [];
                        patChans[ord.PatternId] = set;
                    }
                    set.Add(ch);
                }
            }
            foreach (var (pid, set) in patChans)
            {
                _patternChannelCounts[pid] = set.Count;
                if (set.Count > 1)
                    _sharedPatternIds.Add(pid);
            }
        }
        InvalidateMeasure();
        InvalidateVisual();
    }

    private (int StartRow, int RowCount) GetDisplayRowRange(PreviewTrackerSnapshot snap)
    {
        if (ViewMode == TrackerViewMode.SinglePattern)
        {
            int start = Math.Clamp(SinglePatternStartRow, 0, Math.Max(0, snap.TotalRows - 1));
            int len = Math.Clamp(SinglePatternLength, 1, Math.Max(1, snap.TotalRows - start));
            return (start, len);
        }
        return (0, snap.TotalRows);
    }

    private (int FirstCh, int VisVoices) GetVisibleChannelRange(PreviewTrackerSnapshot snap)
    {
        if (snap.TotalVoices <= 0)
            return (0, 0);

        if (ViewMode == TrackerViewMode.SinglePattern)
        {
            int selCh = Math.Clamp(SelectedChannel, 0, snap.TotalVoices - 1);
            if (SinglePatternScope == 0)
                return (selCh, 1);
            if (SinglePatternScope == 1)
            {
                int baseCh = (selCh / 3) * 3;
                return (baseCh, Math.Clamp(snap.TotalVoices - baseCh, 1, 3));
            }
        }
        if (ChipFilter >= 1 && ChipFilter <= snap.NumSids)
        {
            int baseCh = (ChipFilter - 1) * 3;
            return (baseCh, Math.Clamp(snap.TotalVoices - baseCh, 0, 3));
        }
        return (0, snap.TotalVoices);
    }

    public double GetYForRow(int songRow)
    {
        if (Snapshot is not { } snap) return HeaderHeight;
        var (startRow, _) = GetDisplayRowRange(snap);
        int localRow = Math.Max(0, songRow - startRow);
        return HeaderHeight + localRow * RowHeight;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        int visVoices = Snapshot is { } snap ? Math.Max(1, GetVisibleChannelRange(snap).VisVoices) : 3;
        int rowCount = Snapshot is { } s ? GetDisplayRowRange(s).RowCount : 32;
        double w = GutterWidth + visVoices * ActiveColWidth + 16;
        double padBottom = ViewMode == TrackerViewMode.SinglePattern ? 48 : 240;
        double h = HeaderHeight + Math.Max(16, rowCount) * RowHeight + padBottom;
        return new Size(w, h);
    }

    public override void Render(DrawingContext ctx)
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        var bounds = new Rect(Bounds.Size);
        ctx.FillRectangle(BgBrush, bounds);

        if (Snapshot is not { } snap || snap.TotalRows <= 0 || snap.TotalVoices <= 0 || snap.ChannelRows.Length == 0)
            return;

        var (startRow, rowCount) = GetDisplayRowRange(snap);
        var (firstCh, visVoices) = GetVisibleChannelRange(snap);
        if (visVoices <= 0 || rowCount <= 0)
            return;

        double colW = ActiveColWidth;
        double totalW = GutterWidth + visVoices * colW;
        double contentBottom = HeaderHeight + rowCount * RowHeight;

        double visTop = Math.Max(0, ViewportOffsetY);
        double visH = Math.Max(200, ViewportHeight > 0 ? ViewportHeight : bounds.Height);
        int firstLocal = Math.Max(0, (int)((visTop - HeaderHeight) / RowHeight) - 1);
        int lastLocal = Math.Min(rowCount - 1, (int)((visTop + visH - HeaderHeight) / RowHeight) + 2);

        int barRows = Math.Max(1, snap.BarRows);
        int beatRows = Math.Max(1, snap.BeatRows);
        bool showPatternBounds = ViewMode == TrackerViewMode.Patterns;
        bool isSingle = ViewMode == TrackerViewMode.SinglePattern;

        // 1. Row backgrounds & horizontal grid lines
        for (int lr = firstLocal; lr <= lastLocal; lr++)
        {
            int r = startRow + lr;
            double y = HeaderHeight + lr * RowHeight;
            bool isBar = (r % barRows) == 0;
            bool isBeat = !isBar && (r % beatRows) == 0;

            if (isBar)
                ctx.FillRectangle(BarRowBrush, new Rect(GutterWidth, y, visVoices * colW, RowHeight));
            else if (isBeat)
                ctx.FillRectangle(BeatRowBrush, new Rect(GutterWidth, y, visVoices * colW, RowHeight));

            if (r == PlayheadRow)
            {
                ctx.FillRectangle(PlayRowBrush, new Rect(GutterWidth, y, visVoices * colW, RowHeight));
                ctx.DrawLine(PlayBorderPen, new Point(GutterWidth, y), new Point(totalW, y));
                ctx.DrawLine(PlayBorderPen, new Point(GutterWidth, y + RowHeight), new Point(totalW, y + RowHeight));
            }
            else if (isBar)
            {
                ctx.DrawLine(BarLinePen, new Point(GutterWidth, y), new Point(totalW, y));
            }
            else
            {
                ctx.DrawLine(RowLinePen, new Point(GutterWidth, y + RowHeight), new Point(totalW, y + RowHeight));
            }

            if (!isSingle && r > 0 && snap.StropheCount > 1 && snap.StropheStrideRows > 0 && (r % snap.StropheStrideRows) == 0)
                ctx.DrawLine(StropheLinePen, new Point(GutterWidth, y), new Point(totalW, y));

            double chordX = GutterWidth + 4;
            string? bmLabel = BookmarkLabelProvider?.Invoke(r);
            if (!string.IsNullOrEmpty(bmLabel))
            {
                ctx.DrawLine(BookmarkLinePen, new Point(GutterWidth, y), new Point(totalW, y));
                var bmFt = GetCachedText($"▸ {bmLabel.ToUpperInvariant()}", BookmarkColor, true, 8.5, mono: false);
                var bmRect = new Rect(GutterWidth + 4, y + 1, bmFt.Width + 10, 13);
                ctx.DrawRectangle(BookmarkTagBgBrush, null, bmRect, 3, 3);
                ctx.DrawText(bmFt, new Point(bmRect.X + 5, bmRect.Y + 0.5));
                chordX = bmRect.Right + 4;
            }

            if (isBar)
            {
                int bar = snap.BarForRow(r);
                string? chord = BarChordProvider?.Invoke(bar);
                if (!string.IsNullOrWhiteSpace(chord))
                {
                    var chFt = GetCachedText(chord, ChordColor, true, 9.0, mono: false);
                    var chRect = new Rect(chordX, y + 2, chFt.Width + 10, 14);
                    ctx.DrawRectangle(ChordPillBgBrush, ChordPillBorderPen, chRect, 7, 7);
                    ctx.DrawText(chFt, new Point(chRect.X + 5, chRect.Y + 0.5));
                }
            }
        }

        // 2. Voice columns & cells
        for (int vcIdx = 0; vcIdx < visVoices; vcIdx++)
        {
            int ch = firstCh + vcIdx;
            if (ch < 0 || ch >= snap.ChannelRows.Length) continue;
            double colX = GutterWidth + vcIdx * colW;
            var colRows = snap.ChannelRows[ch];
            var voiceColor = Catalog.TraceColor(ch);
            bool isMuted = IsVoiceMutedProvider?.Invoke(ch) ?? false;

            for (int lr = firstLocal; lr <= lastLocal; lr++)
            {
                int r = startRow + lr;
                if (r < 0 || r >= colRows.Length) continue;
                double y = HeaderHeight + lr * RowHeight;

                if (showPatternBounds || ViewMode == TrackerViewMode.SongFlow)
                {
                    var ord = snap.FindOrderEntryAtRow(ch, r);
                    if (ord is not null)
                    {
                        if (HoveredPatternId >= 0 && ord.PatternId == HoveredPatternId)
                            ctx.FillRectangle(HoveredPatBlockBrush, new Rect(colX + 1, y, colW - 2, RowHeight));

                        if (ord.StartRow == r)
                        {
                            if (showPatternBounds)
                            {
                                ctx.DrawLine(PatStartPen, new Point(colX + 2, y + 0.5), new Point(colX + colW - 2, y + 0.5));
                                string pTag = ord.Transpose != 0
                                    ? $"{ord.PatternId:X2}{Gt2Formatter.FormatTranspose(ord.Transpose)}"
                                    : $"P{ord.PatternId:X2}";
                                var tagFt = GetCachedText(pTag, PatTagColor, bold: true, size: 8.5, mono: true);
                                double tagW = Math.Min(28, tagFt.Width + 4);
                                var tagRect = new Rect(colX + colW - tagW - 3, y + (RowHeight - 12) * 0.5, tagW, 12);
                                ctx.DrawRectangle(PatBadgeBgBrush, null, tagRect, 2, 2);
                                ctx.DrawText(tagFt, new Point(tagRect.X + 2, tagRect.Y + 0.5));
                            }
                            else
                            {
                                bool isLoop = ch < snap.ChannelLoopOrderIndices.Count
                                    && ord.OrderIndex == snap.ChannelLoopOrderIndices[ch];
                                ctx.DrawLine(isLoop ? BookmarkLinePen : PatStartPen,
                                    new Point(colX + 1, y + 0.5), new Point(colX + colW - 1, y + 0.5));
                                ctx.FillRectangle(ChipAccentBrushes[VoiceColorIdx(ch)], new Rect(colX + 1, y + 1, 2.5, 11));

                                string repStr = ord.RepeatCount > 1 ? $" · ×{ord.RepeatCount}" : "";
                                string trStr = ord.Transpose != 0 ? $" · T{Gt2Formatter.FormatTranspose(ord.Transpose)}" : "";
                                string loopStr = isLoop ? " · ↺" : "";
                                string fullFlow = $"Ord #{ord.OrderIndex:X2} · Pat {ord.PatternId:X2} · Len {ord.PatternLength}{repStr}{trStr}{loopStr}";

                                var cellRow = colRows[r];
                                bool cellEmpty = cellRow.Note == Gt2Constants.NoteRest && cellRow.Inst == 0 && cellRow.Cmd == 0 && cellRow.Data == 0;
                                double minTextX = cellEmpty ? colX + 6 : colX + (IsWideMode ? 174 : 92);
                                double availW = Math.Max(26, (colX + colW - 3) - minTextX);

                                var flowFt = GetCachedText(fullFlow, isLoop ? BookmarkColor : PatTagColor, bold: true, size: 8.0, mono: true);
                                if (flowFt.Width + 8 > availW)
                                {
                                    string shortFlow = $"#{ord.OrderIndex:X2}·P{ord.PatternId:X2}·L{ord.PatternLength}{repStr.Replace(" · ", "")}{trStr.Replace(" · ", "")}{loopStr.Replace(" · ", "")}";
                                    flowFt = GetCachedText(shortFlow, isLoop ? BookmarkColor : PatTagColor, bold: true, size: 7.5, mono: true);
                                }
                                double badgeW = Math.Min(availW, flowFt.Width + 8);
                                double badgeX = Math.Max(minTextX, colX + colW - badgeW - 3);
                                var flowRect = new Rect(badgeX, y + 2, badgeW, 12);
                                ctx.DrawRectangle(PatBadgeBgBrush, null, flowRect, 2.5, 2.5);
                                using (ctx.PushClip(flowRect))
                                    ctx.DrawText(flowFt, new Point(flowRect.X + 4, flowRect.Y + 1.0));
                            }
                        }
                    }
                }

                if (HasCellOverrideProvider?.Invoke(ch, r) == true)
                    ctx.FillRectangle(AmberBrush, new Rect(colX + 2, y + 3, 3, RowHeight - 6));

                // Multi-cell / sub-column block selection highlight
                if (SelectionAnchorRow >= 0 && SelectionAnchorChannel >= 0)
                {
                    int bMinR = Math.Min(SelectionAnchorRow, SelectedRow);
                    int bMaxR = Math.Max(SelectionAnchorRow, SelectedRow);
                    int bMinC = Math.Min(SelectionAnchorChannel, SelectedChannel);
                    int bMaxC = Math.Max(SelectionAnchorChannel, SelectedChannel);
                    if (r >= bMinR && r <= bMaxR && ch >= bMinC && ch <= bMaxC
                        && (bMinR != bMaxR || bMinC != bMaxC || SelectionColumnMask != TrackerSelectionColumns.All))
                    {
                        if (bMinC == bMaxC && SelectionColumnMask != TrackerSelectionColumns.All)
                            ctx.FillRectangle(BlockSelBrush, GetBlockColumnRect(colX, y, colW, SelectionColumnMask));
                        else
                            ctx.FillRectangle(BlockSelBrush, new Rect(colX + 1, y, colW - 2, RowHeight));
                    }
                }

                if (r == SelectedRow && ch == SelectedChannel)
                {
                    var selRect = new Rect(colX + 1, y + 0.5, colW - 2, RowHeight - 1);
                    ctx.DrawRectangle(IsEditMode ? EditCellBrush : SelectedCellBrush, IsEditMode ? EditBorderPen : SelBorderPen, selRect, 3, 3);

                    if (IsEditMode)
                    {
                        var subRect = GetSubColumnRect(colX, y, SelectedSubColumn);
                        ctx.DrawRectangle(EditSubColBrush, null, subRect, 2, 2);
                    }
                }

                var row = colRows[r];
                double textY = y + (RowHeight - 13.5) * 0.5;

                // Note
                string noteTxt = Gt2Formatter.FormatNote(row.Note);
                Color noteCol = row.Note == Gt2Constants.NoteRest
                    ? NoteRestColor
                    : (row.Note == Gt2Constants.NoteKeyOff
                        ? NoteKeyOffColor
                        : (row.Note == Gt2Constants.NoteKeyOn ? NoteKeyOnColor : NoteDefaultColor));
                bool noteBold = row.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax;
                ctx.DrawText(GetCachedText(noteTxt, noteCol, noteBold, 11.5, mono: true), new Point(colX + 8, textY));

                // Out-of-scale subtle coral underline when Scale Assistant is active
                if (ScalePitchMask != 0 && noteBold)
                {
                    int pc = (row.Note - Gt2Constants.NoteMin) % 12;
                    if ((ScalePitchMask & (1 << pc)) == 0)
                        ctx.FillRectangle(OutOfScaleBrush, new Rect(colX + 8, y + RowHeight - 3, 22, 1.5));
                }

                // Inst (compact hex vs. wide human-readable short name)
                Color instCol = row.Inst > 0
                    ? (IsLight
                        ? Color.FromRgb((byte)(voiceColor.R * 0.62), (byte)(voiceColor.G * 0.62), (byte)(voiceColor.B * 0.62))
                        : Color.FromArgb(235, voiceColor.R, voiceColor.G, voiceColor.B))
                    : EmptyCellColor;
                if (IsWideMode)
                {
                    string instTxt = row.Inst > 0
                        ? Gt2Formatter.FormatInstShort(snap.FindInstrument(row.Inst), row.Inst)
                        : "··";
                    ctx.DrawText(GetCachedText(instTxt, instCol, row.Inst > 0, 10.5, mono: false), new Point(colX + 42, textY + 0.5));

                    bool hasFx = row.Cmd != 0 || row.Data != 0;
                    bool isSpecialFx = row.Cmd is Gt2Constants.CmdSetFilterPtr or Gt2Constants.CmdStopFilter
                        or Gt2Constants.CmdSetTempo or Gt2Constants.CmdFunkTempo or Gt2Constants.CmdSetMasterVol
                        or Gt2Constants.CmdNoteDelay or Gt2Constants.CmdNoteCut;
                    string fxTxt = Gt2Formatter.FormatCmdShort(row.Cmd, row.Data);
                    Color fxCol = !hasFx ? EmptyCellColor : (isSpecialFx ? FxSpecialColor : FxNormalColor);
                    ctx.DrawText(GetCachedText(fxTxt, fxCol, hasFx, 10.5, mono: true), new Point(colX + 114, textY + 0.5));
                }
                else
                {
                    string instTxt = Gt2Formatter.FormatInst(row.Inst);
                    ctx.DrawText(GetCachedText(instTxt, instCol, row.Inst > 0, 11.5, mono: true), new Point(colX + 40, textY));

                    bool hasFx = row.Cmd != 0 || row.Data != 0;
                    bool isSpecialFx = row.Cmd is Gt2Constants.CmdSetFilterPtr or Gt2Constants.CmdStopFilter
                        or Gt2Constants.CmdSetTempo or Gt2Constants.CmdFunkTempo or Gt2Constants.CmdSetMasterVol
                        or Gt2Constants.CmdNoteDelay or Gt2Constants.CmdNoteCut;
                    string fxTxt = Gt2Formatter.FormatCmd(row.Cmd, row.Data);
                    Color fxCol = !hasFx ? EmptyCellColor : (isSpecialFx ? FxSpecialColor : FxNormalColor);
                    ctx.DrawText(GetCachedText(fxTxt, fxCol, hasFx, 11.5, mono: true), new Point(colX + 64, textY));
                }
            }

            if (isMuted && lastLocal >= firstLocal)
                ctx.FillRectangle(MutedColBrush, new Rect(colX, HeaderHeight + firstLocal * RowHeight, colW, (lastLocal - firstLocal + 1) * RowHeight));

            bool isChipBoundary = vcIdx > 0 && (ch % 3) == 0;
            ctx.DrawLine(isChipBoundary ? ChipSepPen : ColLinePen, new Point(colX, HeaderHeight), new Point(colX, contentBottom));
        }

        ctx.DrawLine(ColLinePen, new Point(totalW, HeaderHeight), new Point(totalW, contentBottom));

        // 3. Sticky Left Gutter
        double gx = Math.Max(0, ViewportOffsetX);
        if (lastLocal >= firstLocal)
            ctx.FillRectangle(GutterBgBrush, new Rect(gx, HeaderHeight + firstLocal * RowHeight, GutterWidth, (lastLocal - firstLocal + 1) * RowHeight + 4));
        ctx.DrawLine(ChipSepPen, new Point(gx + GutterWidth, HeaderHeight), new Point(gx + GutterWidth, contentBottom));

        for (int lr = firstLocal; lr <= lastLocal; lr++)
        {
            int r = startRow + lr;
            double y = HeaderHeight + lr * RowHeight;
            bool isBar = (r % barRows) == 0;
            bool isPlay = r == PlayheadRow;

            if (isPlay)
            {
                ctx.FillRectangle(PlayRowBrush, new Rect(gx, y, GutterWidth, RowHeight));
                ctx.FillRectangle(AmberBrush, new Rect(gx, y, 3, RowHeight));
            }

            int numVal = isSingle ? lr : r;
            string rowNum = HexRowNumbers
                ? (isSingle ? $"{numVal:X2}" : $"{numVal:X3}")
                : (isSingle ? $"{numVal:D2}" : $"{numVal:D4}");
            Color numCol = isPlay ? FxSpecialColor : (isBar ? GutterBarColor : GutterDimColor);
            var numFt = GetCachedText(rowNum, numCol, isBar || isPlay, 10.5, mono: true);
            ctx.DrawText(numFt, new Point(gx + 8, y + (RowHeight - numFt.Height) * 0.5));

            if (isBar || (isSingle && lr == 0))
            {
                int bar = snap.BarForRow(r);
                string bLbl = $"T{bar}";
                var bFt = GetCachedText(bLbl, isPlay ? FxSpecialColor : GutterBarTagColor, true, 9.5, mono: true);
                ctx.DrawText(bFt, new Point(gx + GutterWidth - bFt.Width - 6, y + (RowHeight - bFt.Height) * 0.5));
            }
        }

        // 4. Sticky Top Header
        double hy = Math.Max(0, ViewportOffsetY);
        double hdrWidth = Math.Max(totalW, gx + bounds.Width);
        ctx.FillRectangle(HeaderBgBrush, new Rect(0, hy, hdrWidth, HeaderHeight));
        ctx.DrawLine(ChipSepPen, new Point(0, hy + HeaderHeight), new Point(hdrWidth, hy + HeaderHeight));

        int chipCount = Math.Max(1, (visVoices + 2) / 3);
        int firstChip = firstCh / 3;
        int clampedFilterRow = Math.Clamp(PlayheadRow > 0 ? PlayheadRow : SelectedRow, 0, snap.TotalRows - 1);
        for (int ci = 0; ci < chipCount; ci++)
        {
            int chip = firstChip + ci;
            int colsInChip = visVoices == 1 ? 1 : Math.Min(3, visVoices - ci * 3);
            if (colsInChip <= 0) break;
            double cx = GutterWidth + ci * 3 * colW;
            double cw = colsInChip * colW;
            var model = chip >= 0 && chip < snap.ChipModels.Count ? snap.ChipModels[chip] : SidChipModel.Mos8580;
            string modelStr = model == SidChipModel.Mos6581 ? "MOS 6581" : "MOS 8580";
            ctx.FillRectangle(ChipAccentBrushes[VoiceColorIdx(chip * 3)], new Rect(cx + 1, hy, Math.Max(0, cw - 2), 2));

            string chipLabel = visVoices == 1 ? $"SID {chip + 1} · {modelStr[4..]}" : $"SID {chip + 1} · {modelStr}";
            var chipFt = GetCachedText(chipLabel, ChipLabelColor, true, 10, mono: false);
            ctx.DrawText(chipFt, new Point(cx + 10, hy + 4));

            // Live SID hardware filter state badge + conflict warning
            if (visVoices > 1)
            {
                var filt = snap.GetChipFilterStateAt(chip, clampedFilterRow);
                string fLbl = filt.FilterPtr > 0
                    ? $"{filt.Mode} ${filt.Cutoff:X2} R{filt.Resonance:X1}"
                    : "FLT OFF";
                Color fCol = filt.HasConflict
                    ? ConflictRedColor
                    : (filt.FilterPtr > 0 ? FxSpecialColor : FilterOffColor);
                var fFt = GetCachedText(fLbl, fCol, filt.FilterPtr > 0, 9.0, mono: true);
                double rightX = cx + cw - fFt.Width - 8;
                ctx.DrawText(fFt, new Point(rightX, hy + 5));

                int confCount = chip >= 0 && chip < _chipFilterConflicts.Length ? _chipFilterConflicts[chip] : 0;
                if (confCount > 0)
                {
                    var cFt = GetCachedText($"{confCount}", ConflictRedColor, true, 9.0, mono: true);
                    double pillW = 10 + 4 + cFt.Width + 10;
                    double pillX = rightX - pillW - 6;
                    if (pillX > cx + chipFt.Width + 14)
                    {
                        var pillRect = new Rect(pillX, hy + 3.5, pillW, 14);
                        ctx.DrawRectangle(ConflictBadgeBgBrush, ConflictBadgeBorderPen, pillRect, 3, 3);
                        using (ctx.PushTransform(Matrix.CreateTranslation(pillX + 5, hy + 5.5)))
                        {
                            ctx.DrawGeometry(WarnTriangleBrush, null, WarningTriangleGeo);
                            ctx.DrawLine(WarnExclPen, new Point(5.0, 3.0), new Point(5.0, 6.2));
                            ctx.DrawLine(WarnExclPen, new Point(5.0, 7.2), new Point(5.0, 8.2));
                        }
                        ctx.DrawText(cFt, new Point(pillX + 18, hy + 5));
                    }
                }
            }

            if (ci > 0)
                ctx.DrawLine(ChipSepPen, new Point(cx, hy), new Point(cx, hy + HeaderHeight));
        }

        int clampedOrderRefRow = Math.Clamp(isSingle ? startRow : (PlayheadRow > 0 ? PlayheadRow : SelectedRow), 0, snap.TotalRows - 1);
        for (int vcIdx = 0; vcIdx < visVoices; vcIdx++)
        {
            int ch = firstCh + vcIdx;
            if (ch < 0 || ch >= snap.TotalVoices) continue;
            double colX = GutterWidth + vcIdx * colW;
            bool isMuted = IsVoiceMutedProvider?.Invoke(ch) ?? false;

            ctx.FillRectangle(isMuted ? MutedDotBrush : Catalog.TraceBrush(ch), new Rect(colX + 8, hy + 26, 7, 7));
            var vFt = GetCachedText($"V{ch + 1}", isMuted ? GutterDimColor : NoteDefaultColor, true, 11, mono: true);
            ctx.DrawText(vFt, new Point(colX + 19, hy + 23));

            var ord = snap.FindOrderEntryAtRow(ch, clampedOrderRefRow);
            if (ord is not null)
            {
                var pFt = GetCachedText($"P{ord.PatternId:X2}", HeaderPatColor, false, 9.5, mono: true);
                ctx.DrawText(pFt, new Point(colX + 46, hy + 24.5));
                if (_sharedPatternIds.Contains(ord.PatternId))
                {
                    var shFt = GetCachedText("SH", FxSpecialColor, true, 7.5, mono: true);
                    double shX = colX + 46 + pFt.Width + 4;
                    if (shX + shFt.Width + 4 < colX + colW - 38)
                    {
                        var shRect = new Rect(shX, hy + 25.5, shFt.Width + 4, 11);
                        ctx.DrawRectangle(PatBadgeBgBrush, null, shRect, 2, 2);
                        ctx.DrawText(shFt, new Point(shX + 2, hy + 26));
                    }
                }
            }

            if (isMuted)
            {
                var mFt = GetCachedText("MUTE", NoteKeyOffColor, true, 8.5, mono: true);
                ctx.DrawText(mFt, new Point(colX + colW - mFt.Width - 6, hy + 25));
            }
            else if (IsWideMode)
            {
                var subFt = GetCachedText(Loc.Instance["TrackerGridSubColsWide"], HeaderSubColColor, false, 8.5, mono: true);
                ctx.DrawText(subFt, new Point(colX + colW - subFt.Width - 10, hy + 25.5));
            }
            else
            {
                var subFt = GetCachedText("IN FX", HeaderSubColColor, false, 8.5, mono: true);
                ctx.DrawText(subFt, new Point(colX + colW - subFt.Width - 10, hy + 25.5));
            }

            if (vcIdx > 0 && (ch % 3) != 0)
                ctx.DrawLine(ColLinePen, new Point(colX, hy + 20), new Point(colX, hy + HeaderHeight));
        }

        // Top-left sticky corner
        ctx.FillRectangle(HeaderBgBrush, new Rect(gx, hy, GutterWidth, HeaderHeight));
        ctx.DrawLine(ChipSepPen, new Point(gx + GutterWidth, hy), new Point(gx + GutterWidth, hy + HeaderHeight));
        ctx.DrawLine(ChipSepPen, new Point(gx, hy + HeaderHeight), new Point(gx + GutterWidth, hy + HeaderHeight));
        var cornerFt = GetCachedText(HexRowNumbers ? "HEX" : "ROW", GutterBarTagColor, true, 9.5, mono: true);
        ctx.DrawText(cornerFt, new Point(gx + 8, hy + 25));
        var barHdrFt = GetCachedText(Loc.Instance["TrackerGridBarHdr"], GutterDimColor, true, 8.5, mono: true);
        ctx.DrawText(barHdrFt, new Point(gx + GutterWidth - barHdrFt.Width - 6, hy + 26));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        if (Snapshot is not { } snap || snap.TotalRows <= 0) return;

        var pos = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;
        double hy = Math.Max(0, ViewportOffsetY);
        double gx = Math.Max(0, ViewportOffsetX);
        var (startRow, rowCount) = GetDisplayRowRange(snap);
        var (firstCh, visVoices) = GetVisibleChannelRange(snap);
        double colW = ActiveColWidth;

        // 1. Header click -> Mute / Solo voice
        if (pos.Y >= hy && pos.Y < hy + HeaderHeight && pos.X >= GutterWidth)
        {
            int vcIdx = (int)((pos.X - GutterWidth) / colW);
            if (vcIdx >= 0 && vcIdx < visVoices)
            {
                int ch = firstCh + vcIdx;
                if (props.IsRightButtonPressed)
                    VoiceSoloToggled?.Invoke(ch);
                else
                    VoiceMuteToggled?.Invoke(ch);
                e.Handled = true;
            }
            return;
        }

        if (pos.Y < hy + HeaderHeight)
            return;

        int localRow = Math.Clamp((int)((pos.Y - HeaderHeight) / RowHeight), 0, Math.Max(0, rowCount - 1));
        int songRow = Math.Clamp(startRow + localRow, 0, snap.TotalRows - 1);

        // 2. Left gutter click -> seek playhead to this row
        if (pos.X >= gx && pos.X < gx + GutterWidth)
        {
            RowSeekRequested?.Invoke(songRow);
            e.Handled = true;
            return;
        }

        // 3. Grid cell click
        if (pos.X >= GutterWidth)
        {
            int vcIdx = (int)((pos.X - GutterWidth) / colW);
            if (vcIdx < 0 || vcIdx >= visVoices) return;
            int ch = firstCh + vcIdx;

            double inColX = (pos.X - GutterWidth) - vcIdx * colW;
            var hitSubCol = HitTestSubColumn(inColX);
            bool isInstSubCol = hitSubCol is TrackerSubColumn.InstHi or TrackerSubColumn.InstLo;
            bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
            bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

            if (props.IsRightButtonPressed)
            {
                CellClicked?.Invoke(songRow, ch, hitSubCol, false, false);
                CellContextMenuRequested?.Invoke(songRow, ch);
                e.Handled = true;
                return;
            }

            if ((ctrl || e.ClickCount >= 2) && isInstSubCol)
            {
                int instId = ResolveInstAt(snap, ch, songRow);
                if (instId > 0)
                {
                    InstrumentJumpRequested?.Invoke(instId);
                    e.Handled = true;
                    return;
                }
            }

            bool doubleClickSeek = e.ClickCount >= 2 && !isInstSubCol && !IsEditMode;
            CellClicked?.Invoke(songRow, ch, hitSubCol, doubleClickSeek, shift);
            if (!doubleClickSeek)
            {
                _isDraggingSelection = true;
                e.Pointer.Capture(this);
            }
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (Snapshot is not { } snap || snap.TotalRows <= 0) return;
        var pos = e.GetPosition(this);
        if (!_isDraggingSelection)
        {
            UpdateHeaderTooltip(pos, snap);
            return;
        }
        var (startRow, rowCount) = GetDisplayRowRange(snap);
        var (firstCh, visVoices) = GetVisibleChannelRange(snap);
        double colW = ActiveColWidth;

        int localRow = Math.Clamp((int)((pos.Y - HeaderHeight) / RowHeight), 0, Math.Max(0, rowCount - 1));
        int songRow = Math.Clamp(startRow + localRow, 0, snap.TotalRows - 1);
        int vcIdx = Math.Clamp((int)((pos.X - GutterWidth) / colW), 0, Math.Max(0, visVoices - 1));
        int ch = firstCh + vcIdx;
        double inColX = (pos.X - GutterWidth) - vcIdx * colW;
        var dragSub = HitTestSubColumn(inColX);

        if (songRow != SelectedRow || ch != SelectedChannel || dragSub != SelectedSubColumn)
            CellClicked?.Invoke(songRow, ch, dragSub, false, true);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_lastTip is not null)
        {
            _lastTip = null;
            ToolTip.SetTip(this, null);
        }
    }

    private void UpdateHeaderTooltip(Point pos, PreviewTrackerSnapshot snap)
    {
        double hy = Math.Max(0, ViewportOffsetY);
        string? tip = null;
        if (pos.Y >= hy && pos.Y < hy + HeaderHeight && pos.X >= GutterWidth)
        {
            var (firstCh, visVoices) = GetVisibleChannelRange(snap);
            int vcIdx = (int)((pos.X - GutterWidth) / ActiveColWidth);
            if (vcIdx >= 0 && vcIdx < visVoices)
            {
                int ch = firstCh + vcIdx;
                int chip = ch / 3;
                int confCount = chip >= 0 && chip < _chipFilterConflicts.Length ? _chipFilterConflicts[chip] : 0;
                var parts = new List<string>(2);
                if (confCount > 0)
                    parts.Add(Loc.Format("TrackerFilterConflictTip", confCount));

                if (pos.Y >= hy + 20)
                {
                    var (startRow, _) = GetDisplayRowRange(snap);
                    bool isSingle = ViewMode == TrackerViewMode.SinglePattern;
                    int refRow = Math.Clamp(isSingle ? startRow : (PlayheadRow > 0 ? PlayheadRow : SelectedRow), 0, snap.TotalRows - 1);
                    var ord = snap.FindOrderEntryAtRow(ch, refRow);
                    if (ord is not null && _patternChannelCounts.TryGetValue(ord.PatternId, out int sharedCount) && sharedCount > 1)
                        parts.Add(Loc.Format("TrackerSharedPatternTip", $"P{ord.PatternId:X2}", sharedCount));
                }

                if (parts.Count > 0)
                    tip = string.Join("\n", parts);
            }
        }

        if (!string.Equals(tip, _lastTip, StringComparison.Ordinal))
        {
            _lastTip = tip;
            ToolTip.SetTip(this, tip);
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_isDraggingSelection)
        {
            _isDraggingSelection = false;
            e.Pointer.Capture(null);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        if (e.Key == Key.F1 && shift)
        {
            ShortcutsHelpRequested?.Invoke();
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.K)
        {
            CommandPaletteRequested?.Invoke();
            e.Handled = true;
            return;
        }

        if (Snapshot is not { } snap || snap.TotalRows <= 0) return;

        if (e.Key == Key.F6 && !ctrl && !alt)
        {
            PlayFromCursorRequested?.Invoke();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            ClearSelectionRequested?.Invoke();
            e.Handled = true;
            return;
        }

        if (ctrl)
        {
            if (e.Key == Key.A) { SelectAllRequested?.Invoke(); e.Handled = true; return; }
            if (e.Key == Key.Z) { UndoRequested?.Invoke(); e.Handled = true; return; }
            if (e.Key == Key.Y) { RedoRequested?.Invoke(); e.Handled = true; return; }
            if (e.Key == Key.R) { ResetCellRequested?.Invoke(); e.Handled = true; return; }
            if (e.Key == Key.C) { CopyRequested?.Invoke(); e.Handled = true; return; }
            if (e.Key == Key.X) { CutRequested?.Invoke(); e.Handled = true; return; }
            if (e.Key == Key.V && shift) { MixPasteRequested?.Invoke(); e.Handled = true; return; }
            if (e.Key == Key.V) { PasteRequested?.Invoke(); e.Handled = true; return; }
            if (e.Key == Key.E && shift && !alt) { ExpandPatternRequested?.Invoke(); e.Handled = true; return; }
            if (e.Key == Key.D && shift && !alt) { ShrinkPatternRequested?.Invoke(); e.Handled = true; return; }
            if (e.Key == Key.F) { FloodRequested?.Invoke(); e.Handled = true; return; }
            if (e.Key == Key.I) { InterpolateFxRequested?.Invoke(); e.Handled = true; return; }
            if (e.Key == Key.L && !alt && !shift) { LoopFocusedPatternRequested?.Invoke(); e.Handled = true; return; }
            if (e.Key == Key.H) { FindReplaceRequested?.Invoke(); e.Handled = true; return; }
            if (IsEditMode && e.Key == Key.Insert) { InsertRowAllVoicesRequested?.Invoke(); e.Handled = true; return; }
            if (IsEditMode && shift && e.Key == Key.Back) { DeleteRowAllVoicesRequested?.Invoke(); e.Handled = true; return; }
            return;
        }

        if (alt)
        {
            if (e.Key == Key.Space) { RowAuditionRequested?.Invoke(); e.Handled = true; return; }
            if (e.Key == Key.Up) { TransposeRequested?.Invoke(shift ? 12 : 1); e.Handled = true; return; }
            if (e.Key == Key.Down) { TransposeRequested?.Invoke(shift ? -12 : -1); e.Handled = true; return; }
            return;
        }

        if (e.Key == Key.Space)
        {
            EditModeToggleRequested?.Invoke();
            e.Handled = true;
            return;
        }

        var (startRow, rowCount) = GetDisplayRowRange(snap);
        var (firstCh, visVoices) = GetVisibleChannelRange(snap);
        int minRow = startRow;
        int maxRow = startRow + rowCount - 1;
        int minCh = firstCh;
        int maxCh = firstCh + visVoices - 1;

        int row = Math.Clamp(SelectedRow, minRow, maxRow);
        int ch = Math.Clamp(SelectedChannel, minCh, maxCh);
        var sub = SelectedSubColumn;

        // Navigation keys (Shift extends block selection)
        bool navHandled = true;
        switch (e.Key)
        {
            case Key.Up: row = Math.Max(minRow, row - 1); break;
            case Key.Down: row = Math.Min(maxRow, row + 1); break;
            case Key.PageUp: row = Math.Max(minRow, row - snap.BarRows); break;
            case Key.PageDown: row = Math.Min(maxRow, row + snap.BarRows); break;
            case Key.Home: row = minRow; break;
            case Key.End: row = maxRow; break;
            case Key.Tab:
                if (shift)
                    ch = ch > minCh ? ch - 1 : maxCh;
                else
                    ch = ch < maxCh ? ch + 1 : minCh;
                sub = TrackerSubColumn.Note;
                shift = false; // Tab switches voice without extending block
                break;
            case Key.Left:
                if (IsEditMode)
                {
                    if ((int)sub > 0) sub = (TrackerSubColumn)((int)sub - 1);
                    else if (ch > minCh) { ch--; sub = TrackerSubColumn.FxDataLo; }
                }
                else
                {
                    ch = Math.Max(minCh, ch - 1);
                }
                break;
            case Key.Right:
                if (IsEditMode)
                {
                    if ((int)sub < (int)TrackerSubColumn.FxDataLo) sub = (TrackerSubColumn)((int)sub + 1);
                    else if (ch < maxCh) { ch++; sub = TrackerSubColumn.Note; }
                }
                else
                {
                    ch = Math.Min(maxCh, ch + 1);
                }
                break;
            case Key.Enter:
                int instId = ResolveInstAt(snap, ch, row);
                if (instId > 0) InstrumentJumpRequested?.Invoke(instId);
                e.Handled = true;
                return;
            default:
                navHandled = false;
                break;
        }

        if (navHandled)
        {
            if (row != SelectedRow || ch != SelectedChannel || sub != SelectedSubColumn)
                CellClicked?.Invoke(row, ch, sub, false, shift);
            e.Handled = true;
            return;
        }

        if (!shift && (e.Key is Key.OemComma or Key.Subtract || e.PhysicalKey == PhysicalKey.Comma))
        {
            OctaveStepRequested?.Invoke(-1);
            e.Handled = true;
            return;
        }
        if (!shift && (e.Key is Key.OemPeriod or Key.Add || e.PhysicalKey == PhysicalKey.Period))
        {
            OctaveStepRequested?.Invoke(+1);
            e.Handled = true;
            return;
        }

        if (!IsEditMode)
        {
            if (e.KeyModifiers == KeyModifiers.None && TryMapPianoKey(e.PhysicalKey, out int jamSemiOffset))
            {
                if (_heldJamKeys.ContainsKey(e.PhysicalKey))
                {
                    e.Handled = true;
                    return;
                }
                int midiPitch = Math.Clamp((EditOctave + 1) * 12 + jamSemiOffset, 24, 96);
                _heldJamKeys[e.PhysicalKey] = midiPitch;
                JamNoteOnRequested?.Invoke(midiPitch);
                e.Handled = true;
            }
            return;
        }

        // Edit-mode keys
        if (e.Key == Key.Insert)
        {
            InsertRowRequested?.Invoke();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Back && shift)
        {
            DeleteRowRequested?.Invoke();
            e.Handled = true;
            return;
        }
        if (e.Key is Key.Delete or Key.Back)
        {
            ClearSubColumnRequested?.Invoke();
            e.Handled = true;
            return;
        }

        if (SelectedSubColumn == TrackerSubColumn.Note)
        {
            if (e.PhysicalKey == PhysicalKey.Digit1 || e.Key == Key.OemMinus)
            {
                NoteInputRequested?.Invoke(Gt2Constants.NoteKeyOff);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.OemPlus || (shift && (e.Key == Key.D0 || e.PhysicalKey == PhysicalKey.Digit0)) || e.KeySymbol == "=")
            {
                NoteInputRequested?.Invoke(Gt2Constants.NoteKeyOn);
                e.Handled = true;
                return;
            }
            if (TryMapPianoKey(e.PhysicalKey, out int semiOffset))
            {
                int noteIdx = Math.Clamp(EditOctave * 12 + semiOffset, 0, Gt2Constants.MaxFreqTableIndex);
                byte gt2Note = (byte)Math.Clamp(Gt2Constants.NoteMin + noteIdx, Gt2Constants.NoteMin, Gt2Constants.NoteMax);
                NoteInputRequested?.Invoke(gt2Note);
                e.Handled = true;
            }
        }
        else if (SelectedSubColumn == TrackerSubColumn.FxCmd && e.Key is Key.G or Key.S && !shift && !alt && !ctrl)
        {
            FxCommandInputRequested?.Invoke(e.Key == Key.G ? Gt2Constants.CmdNoteDelay : Gt2Constants.CmdNoteCut);
            e.Handled = true;
        }
        else if (TryMapHexKey(e.Key, out byte nibble))
        {
            HexNibbleInputRequested?.Invoke(nibble);
            e.Handled = true;
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (_heldJamKeys.Remove(e.PhysicalKey, out int midiPitch))
        {
            JamNoteOffRequested?.Invoke(midiPitch);
            e.Handled = true;
        }
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        ReleaseAllHeldJamKeys();
    }

    public void ReleaseAllHeldJamKeys()
    {
        if (_heldJamKeys.Count == 0)
            return;
        foreach (int midiPitch in _heldJamKeys.Values)
            JamNoteOffRequested?.Invoke(midiPitch);
        _heldJamKeys.Clear();
    }

    private Rect GetBlockColumnRect(double colX, double y, double colW, TrackerSelectionColumns mask)
    {
        if (mask == TrackerSelectionColumns.All)
            return new Rect(colX + 1, y, colW - 2, RowHeight);

        double startX = colX + colW;
        double endX = colX;
        if (mask.HasFlag(TrackerSelectionColumns.Note))
        {
            startX = Math.Min(startX, colX + 5);
            endX = Math.Max(endX, colX + 35);
        }
        if (mask.HasFlag(TrackerSelectionColumns.Inst))
        {
            startX = Math.Min(startX, IsWideMode ? colX + 39 : colX + 38);
            endX = Math.Max(endX, IsWideMode ? colX + 108 : colX + 58);
        }
        if (mask.HasFlag(TrackerSelectionColumns.Fx))
        {
            startX = Math.Min(startX, IsWideMode ? colX + 111 : colX + 62);
            endX = Math.Max(endX, IsWideMode ? colX + 180 : colX + 90);
        }
        if (endX <= startX)
            return new Rect(colX + 1, y, colW - 2, RowHeight);
        return new Rect(startX, y, endX - startX, RowHeight);
    }

    internal Rect GetSubColumnRect(double colX, double y, TrackerSubColumn sub)
    {
        if (IsWideMode)
        {
            return sub switch
            {
                TrackerSubColumn.Note => new Rect(colX + 6, y + 2, 28, RowHeight - 4),
                TrackerSubColumn.InstHi => new Rect(colX + 40, y + 2, 33, RowHeight - 4),
                TrackerSubColumn.InstLo => new Rect(colX + 73, y + 2, 33, RowHeight - 4),
                TrackerSubColumn.FxCmd => new Rect(colX + 112, y + 2, 22, RowHeight - 4),
                TrackerSubColumn.FxDataHi => new Rect(colX + 134, y + 2, 22, RowHeight - 4),
                _ => new Rect(colX + 156, y + 2, 22, RowHeight - 4),
            };
        }

        return sub switch
        {
            TrackerSubColumn.Note => new Rect(colX + 6, y + 2, 28, RowHeight - 4),
            TrackerSubColumn.InstHi => new Rect(colX + 39, y + 2, 9, RowHeight - 4),
            TrackerSubColumn.InstLo => new Rect(colX + 48, y + 2, 9, RowHeight - 4),
            TrackerSubColumn.FxCmd => new Rect(colX + 63, y + 2, 9, RowHeight - 4),
            TrackerSubColumn.FxDataHi => new Rect(colX + 71, y + 2, 9, RowHeight - 4),
            _ => new Rect(colX + 79, y + 2, 9, RowHeight - 4),
        };
    }

    internal TrackerSubColumn HitTestSubColumn(double inColX)
    {
        if (IsWideMode)
        {
            if (inColX < 38) return TrackerSubColumn.Note;
            if (inColX < 73) return TrackerSubColumn.InstHi;
            if (inColX < 110) return TrackerSubColumn.InstLo;
            if (inColX < 134) return TrackerSubColumn.FxCmd;
            if (inColX < 156) return TrackerSubColumn.FxDataHi;
            return TrackerSubColumn.FxDataLo;
        }

        if (inColX < 36) return TrackerSubColumn.Note;
        if (inColX < 48) return TrackerSubColumn.InstHi;
        if (inColX < 62) return TrackerSubColumn.InstLo;
        if (inColX < 71) return TrackerSubColumn.FxCmd;
        if (inColX < 79) return TrackerSubColumn.FxDataHi;
        return TrackerSubColumn.FxDataLo;
    }

    private static bool TryMapPianoKey(PhysicalKey key, out int semiOffset)
    {
        semiOffset = key switch
        {
            // Lower octave (C..B)
            PhysicalKey.Z => 0,
            PhysicalKey.S => 1,
            PhysicalKey.X => 2,
            PhysicalKey.D => 3,
            PhysicalKey.C => 4,
            PhysicalKey.V => 5,
            PhysicalKey.G => 6,
            PhysicalKey.B => 7,
            PhysicalKey.H => 8,
            PhysicalKey.N => 9,
            PhysicalKey.J => 10,
            PhysicalKey.M => 11,
            // Upper octave (C+1..E+2)
            PhysicalKey.Q => 12,
            PhysicalKey.Digit2 => 13,
            PhysicalKey.W => 14,
            PhysicalKey.Digit3 => 15,
            PhysicalKey.E => 16,
            PhysicalKey.R => 17,
            PhysicalKey.Digit5 => 18,
            PhysicalKey.T => 19,
            PhysicalKey.Digit6 => 20,
            PhysicalKey.Y => 21,
            PhysicalKey.Digit7 => 22,
            PhysicalKey.U => 23,
            PhysicalKey.I => 24,
            PhysicalKey.Digit9 => 25,
            PhysicalKey.O => 26,
            PhysicalKey.Digit0 => 27,
            PhysicalKey.P => 28,
            _ => -1,
        };
        return semiOffset >= 0;
    }

    private static bool TryMapHexKey(Key key, out byte nibble)
    {
        nibble = key switch
        {
            Key.D0 or Key.NumPad0 => 0x0,
            Key.D1 or Key.NumPad1 => 0x1,
            Key.D2 or Key.NumPad2 => 0x2,
            Key.D3 or Key.NumPad3 => 0x3,
            Key.D4 or Key.NumPad4 => 0x4,
            Key.D5 or Key.NumPad5 => 0x5,
            Key.D6 or Key.NumPad6 => 0x6,
            Key.D7 or Key.NumPad7 => 0x7,
            Key.D8 or Key.NumPad8 => 0x8,
            Key.D9 or Key.NumPad9 => 0x9,
            Key.A => 0xA,
            Key.B => 0xB,
            Key.C => 0xC,
            Key.D => 0xD,
            Key.E => 0xE,
            Key.F => 0xF,
            _ => 0xFF,
        };
        return nibble <= 0x0F;
    }

    private static int ResolveInstAt(PreviewTrackerSnapshot snap, int ch, int row)
    {
        if (ch < 0 || ch >= snap.ChannelRows.Length) return 0;
        var col = snap.ChannelRows[ch];
        if (col.Length == 0) return 0;
        for (int r = Math.Clamp(row, 0, col.Length - 1); r >= 0; r--)
            if (col[r].Inst > 0) return col[r].Inst;
        return 0;
    }

    private FormattedText GetCachedText(string text, Color color, bool bold, double size, bool mono)
    {
        uint colKey = color.ToUInt32();
        int sizeKey = (int)Math.Round(size * 10) + (mono ? 0 : 10000);
        var key = (text, colKey, bold, sizeKey);
        if (_textCache.TryGetValue(key, out var cached))
            return cached;

        if (_textCache.Count > 3072)
            _textCache.Clear();

        if (!_colorBrushCache.TryGetValue(colKey, out var brush))
        {
            if (_colorBrushCache.Count > 128)
                _colorBrushCache.Clear();
            brush = new ImmutableSolidColorBrush(color);
            _colorBrushCache[colKey] = brush;
        }

        var tf = mono ? (bold ? MonoBoldFont : MonoFont) : (bold ? UiBoldFont : UiFont);
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, size, brush);
        _textCache[key] = ft;
        return ft;
    }
}
