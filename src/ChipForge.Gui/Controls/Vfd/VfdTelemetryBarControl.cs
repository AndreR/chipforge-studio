using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;
using static ChipForge.Gui.Controls.VfdDisplayControl;
using static ChipForge.Gui.Controls.VfdPrimitives;

namespace ChipForge.Gui.Controls;
/// <summary>Full-width single-row VFD telemetry tube for ScopeStageView when VFD mode is active.</summary>
public sealed class VfdTelemetryBarControl : Control
{
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private readonly object _hitLock = new();
    private readonly Action<SKRect> _reportTempoRect;
    private Rect _tempoHitRect;
    private bool _tempoHovered;

    public event Action? TempoClicked;
    public event Action<bool>? TempoHoverChanged;

    private string _syncText = "00:00.0";
    private int _beatState;
    private string _clockText = "PAL 1X";
    private string _polyText = "0/3";
    private bool _polyActive;
    private string _peakText = "-INF DB";
    private float _peakNorm;
    private bool _isClip;
    private int _fps;
    private string _tempoText = "--- BPM";
    private bool _tempoSpeedModified;
    private bool _hasBudget;
    private string _ramText = "";
    private int _ramStatus;
    private string _rasterText = "";
    private int _rasterStatus;
    private string _songTitle = "";
    private string _songAuthor = "";
    private string _songCopyright = "";
    private int _cycleIndex;
    private readonly System.Diagnostics.Stopwatch _marqueeClock = System.Diagnostics.Stopwatch.StartNew();
    private double _scrollTimeSec;
    private (int O0, int O1, int O2) _lastMarqueeOffsets;
    private Avalonia.Threading.DispatcherTimer? _cycleTimer;
    private bool _needsCycleTimer;
    private int _lastMeasuredHeight = 28;
    private int _lastHeaderMode;

    static VfdTelemetryBarControl()
    {
        ClipToBoundsProperty.OverrideDefaultValue<VfdTelemetryBarControl>(true);
    }

    public VfdTelemetryBarControl()
    {
        _reportTempoRect = r =>
        {
            lock (_hitLock)
                _tempoHitRect = r.IsEmpty ? default : new Rect(r.Left, r.Top, r.Width, r.Height);
        };
    }

    private bool IsPointOverTempo(Point p)
    {
        lock (_hitLock)
            return _tempoHitRect.Width > 0 && _tempoHitRect.Contains(p);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        bool over = IsPointOverTempo(e.GetPosition(this));
        if (over != _tempoHovered)
        {
            _tempoHovered = over;
            Cursor = over ? HandCursor : Cursor.Default;
            TempoHoverChanged?.Invoke(over);
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_tempoHovered)
        {
            _tempoHovered = false;
            Cursor = Cursor.Default;
            TempoHoverChanged?.Invoke(false);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && IsPointOverTempo(e.GetPosition(this)))
        {
            e.Handled = true;
            TempoClicked?.Invoke();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SyncCycleTimer(_needsCycleTimer);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        StopCycleTimer();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty)
            SyncCycleTimer(_needsCycleTimer);
    }

    private void SyncCycleTimer(bool active)
    {
        _needsCycleTimer = active;
        if (active && IsVisible && VisualRoot is not null)
        {
            if (_cycleTimer is null)
            {
                _cycleTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
                _cycleTimer.Tick += (_, _) =>
                {
                    if (!_needsCycleTimer || !IsVisible) return;
                    _cycleIndex = (_cycleIndex + 1) % 6;
                    _scrollTimeSec = _marqueeClock.Elapsed.TotalSeconds;
                    InvalidateVisual();
                };
            }
            if (!_cycleTimer.IsEnabled)
                _cycleTimer.Start();
        }
        else
        {
            StopCycleTimer();
        }
    }

    private void StopCycleTimer()
    {
        if (_cycleTimer is { IsEnabled: true })
            _cycleTimer.Stop();
    }

    public void UpdateTelemetry(
        string syncText,
        int beatState,
        string clockText,
        string polyText,
        bool polyActive,
        string peakText,
        float peakNorm,
        bool isClip,
        int fps,
        string tempoText,
        bool tempoSpeedModified,
        bool hasBudget,
        string ramText,
        int ramStatus,
        string rasterText,
        int rasterStatus,
        string songTitle,
        string songAuthor,
        string songCopyright,
        double? offlineTimeSec = null)
    {
        int newPeakLit = (int)Math.Round(Math.Clamp(peakNorm, 0f, 1f) * 10);
        int oldPeakLit = (int)Math.Round(Math.Clamp(_peakNorm, 0f, 1f) * 10);
        bool metaChanged = !string.Equals(_songTitle, songTitle, StringComparison.Ordinal)
            || !string.Equals(_songAuthor, songAuthor, StringComparison.Ordinal)
            || !string.Equals(_songCopyright, songCopyright, StringComparison.Ordinal);

        if (metaChanged)
            _marqueeClock.Restart();

        double scrollSec = offlineTimeSec ?? _marqueeClock.Elapsed.TotalSeconds;
        int effCols = MetadataTubeCols;
        if (_lastHeaderMode == 3)
        {
            float refWidth = Bounds.Width > 80 ? (float)Bounds.Width : 1200f;
            effCols = ComputeCycleTubeCols(refWidth);
        }
        var marqueeOffsets = (
            ComputeMarqueeOffset(songTitle.Trim().Length, effCols, scrollSec),
            ComputeMarqueeOffset(songAuthor.Trim().Length, effCols, scrollSec),
            ComputeMarqueeOffset(songCopyright.Trim().Length, effCols, scrollSec));
        bool marqueeChanged = marqueeOffsets != _lastMarqueeOffsets;

        if (!metaChanged
            && !marqueeChanged
            && _beatState == beatState
            && _polyActive == polyActive
            && _isClip == isClip
            && _fps == fps
            && _tempoSpeedModified == tempoSpeedModified
            && _hasBudget == hasBudget
            && _ramStatus == ramStatus
            && _rasterStatus == rasterStatus
            && oldPeakLit == newPeakLit
            && string.Equals(_syncText, syncText, StringComparison.Ordinal)
            && string.Equals(_clockText, clockText, StringComparison.Ordinal)
            && string.Equals(_polyText, polyText, StringComparison.Ordinal)
            && string.Equals(_peakText, peakText, StringComparison.Ordinal)
            && string.Equals(_tempoText, tempoText, StringComparison.Ordinal)
            && string.Equals(_ramText, ramText, StringComparison.Ordinal)
            && string.Equals(_rasterText, rasterText, StringComparison.Ordinal))
        {
            return;
        }

        _syncText = syncText;
        _beatState = beatState;
        _clockText = clockText;
        _polyText = polyText;
        _polyActive = polyActive;
        _peakText = peakText;
        _peakNorm = peakNorm;
        _isClip = isClip;
        _fps = fps;
        _tempoText = tempoText;
        _tempoSpeedModified = tempoSpeedModified;
        _hasBudget = hasBudget;
        _ramText = ramText;
        _ramStatus = ramStatus;
        _rasterText = rasterText;
        _rasterStatus = rasterStatus;
        _scrollTimeSec = scrollSec;
        _lastMarqueeOffsets = marqueeOffsets;
        if (metaChanged)
        {
            _songTitle = songTitle;
            _songAuthor = songAuthor;
            _songCopyright = songCopyright;
            _cycleIndex = 0;
        }

        float refW = Bounds.Width > 80 ? (float)Bounds.Width : 1200f;
        int nextH = VfdDisplayControl.ComputeTelemetryLayout(
            refW, _syncText, _clockText, _polyText, _peakText, _hasBudget, _ramText, _rasterText,
            _songTitle, _songAuthor, _songCopyright, out _, out int nextMode);
        if (nextH != _lastMeasuredHeight || nextMode != _lastHeaderMode)
            InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        float w = double.IsFinite(availableSize.Width) && availableSize.Width > 0 ? (float)availableSize.Width : 1200f;
        int h = VfdDisplayControl.ComputeTelemetryLayout(
            w, _syncText, _clockText, _polyText, _peakText, _hasBudget, _ramText, _rasterText,
            _songTitle, _songAuthor, _songCopyright, out _, out int headerMode);
        _lastMeasuredHeight = h;
        _lastHeaderMode = headerMode;
        SyncCycleTimer(headerMode == 3);
        return new Size(Math.Min(600, w), h);
    }

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width < 80 || Bounds.Height < 16) return;
        context.Custom(new DrawOp(
            new Rect(0, 0, Bounds.Width, Bounds.Height),
            _syncText, _beatState, _clockText, _polyText, _polyActive,
            _peakText, _peakNorm, _isClip, _fps, _tempoText, _tempoSpeedModified, _hasBudget,
            _ramText, _ramStatus, _rasterText, _rasterStatus, _reportTempoRect,
            _songTitle, _songAuthor, _songCopyright, _cycleIndex, _scrollTimeSec));
    }

    private sealed class DrawOp(
        Rect bounds,
        string syncText,
        int beatState,
        string clockText,
        string polyText,
        bool polyActive,
        string peakText,
        float peakNorm,
        bool isClip,
        int fps,
        string tempoText,
        bool tempoSpeedModified,
        bool hasBudget,
        string ramText,
        int ramStatus,
        string rasterText,
        int rasterStatus,
        Action<SKRect> reportTempoRect,
        string songTitle,
        string songAuthor,
        string songCopyright,
        int cycleIndex,
        double scrollTimeSec) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null) return;
            using var lease = leaseFeature.Lease();
            DrawTelemetryBar(
                lease.SkCanvas,
                new SKRect(0, 0, (float)bounds.Width, (float)bounds.Height),
                syncText, beatState, clockText, polyText, polyActive,
                peakText, peakNorm, isClip, fps, tempoText, tempoSpeedModified, hasBudget,
                ramText, ramStatus, rasterText, rasterStatus, reportTempoRect,
                songTitle, songAuthor, songCopyright, cycleIndex, scrollTimeSec);
        }
    }

    internal static int ComputeTelemetryLayout(
        float width,
        string syncText,
        string clockText,
        string polyText,
        string peakText,
        bool hasBudget,
        string ramText,
        string rasterText,
        string songTitle,
        string songAuthor,
        string songCopyright,
        out float availCenterW,
        out int headerMode)
    {
        // HeaderMode: 0 = none, 1 = inline (row 1), 2 = row 2 all 3 side-by-side, 3 = row 2 cycling with 3 etched boxes
        availCenterW = 0f;
        headerMode = 0;

        bool hasTitle = !string.IsNullOrWhiteSpace(songTitle);
        bool hasAuthor = !string.IsNullOrWhiteSpace(songAuthor);
        bool hasCopy = !string.IsNullOrWhiteSpace(songCopyright);
        if (!hasTitle && !hasAuthor && !hasCopy)
            return 28;

        const float rh = 28f;
        var annFont = GetSharedAnnFont(Math.Clamp(rh * 0.31f, 7.6f, 8.8f));

        float chH = Math.Clamp(rh - 12f, 9.5f, 13f);
        float chW = chH * 0.54f;
        const float gap = 2.6f;

        float rightEdge = width - 12f;
        if (hasBudget && width > 560f)
        {
            int rChars = Math.Max(12, string.IsNullOrEmpty(rasterText) ? 3 : rasterText.Length);
            int mChars = Math.Max(10, string.IsNullOrEmpty(ramText) ? 3 : ramText.Length);
            float rSegW = rChars * (chW + gap);
            float mSegW = mChars * (chW + gap);
            float rLblW = MeasureCachedAnnWidth(annFont, "RASTER");
            float mLblW = MeasureCachedAnnWidth(annFont, "SONG-RAM");
            rightEdge -= rSegW + rLblW + 6f + 10f + 10f + mSegW + mLblW + 6f + 10f;
        }
        if (width > 460f)
        {
            float fpsSegW = 3 * (chW + gap);
            float fpsLblW = MeasureCachedAnnWidth(annFont, "FPS");
            float neededFpsW = (hasBudget && width > 560f ? 10f : 0f) + fpsLblW + 6f + fpsSegW;
            if (rightEdge - neededFpsW > 260f)
                rightEdge -= neededFpsW + 16f;
        }

        float curX = 12f;
        float syncBw = MeasureCachedAnnWidth(annFont, "SYNC") + 9f;
        int sChars = Math.Max(8, string.IsNullOrEmpty(syncText) ? 7 : syncText.Length);
        curX += syncBw + 7f + sChars * (chW + gap) + 10f;

        float tLblW = MeasureCachedAnnWidth(annFont, "TEMPO");
        float tSegW = 7 * (chW + gap);
        if (curX + 10f + tLblW + 6f + tSegW < rightEdge)
            curX += 10f + tLblW + 6f + tSegW + 10f;

        if (curX + 90f < rightEdge)
        {
            int cChars = Math.Max(14, string.IsNullOrEmpty(clockText) ? 6 : clockText.Length);
            float cLblW = MeasureCachedAnnWidth(annFont, "CLOCK");
            float cand = curX + 10f + cLblW + 6f;
            if (cand + cChars * (chW + gap) < rightEdge)
                curX = cand + cChars * (chW + gap) + 10f;
        }
        if (curX + 75f < rightEdge)
        {
            float polyBw = MeasureCachedAnnWidth(annFont, "POLY") + 9f;
            string pTxt = string.IsNullOrEmpty(polyText) ? "0/3" : polyText;
            float cand = curX + 10f + polyBw + 7f;
            if (cand + pTxt.Length * (chW + gap) < rightEdge)
                curX = cand + pTxt.Length * (chW + gap) + 10f;
        }
        if (curX + 95f < rightEdge)
        {
            float clipBw = MeasureCachedAnnWidth(annFont, "CLIP") + 9f;
            float pkLblW = MeasureCachedAnnWidth(annFont, "PEAK");
            string pkTxt = string.IsNullOrEmpty(peakText) ? "-INF DB" : peakText;
            int pkChars = Math.Max(7, pkTxt.Length);
            float pkW = pkChars * (chW + gap);
            float cand = curX + 10f + clipBw + 7f + pkLblW + 6f;
            if (cand + pkW < rightEdge)
            {
                curX = cand + pkW + 8f;
                float barW = 10 * 4.5f + 9 * 1.8f;
                if (curX + barW < rightEdge)
                    curX += barW;
            }
        }

        availCenterW = rightEdge - curX - 24f;

        float neededAllW = ComputeMetadataHeaderWidth(annFont, songTitle, songAuthor, songCopyright, out _);

        if (neededAllW <= availCenterW)
        {
            headerMode = 1;
            return 28;
        }

        float row2FullW = Math.Max(0f, width - 24f);
        headerMode = neededAllW <= row2FullW ? 2 : 3;
        return 52;
    }

    internal const int MetadataTubeCols = 32;
    private const float MetadataDotPitch = 1.30f;
    private const float MetadataDotSize = 1.05f;
    private const float MetadataDotGap = 1.3f;
    private const float MetadataDotCharW = 5 * MetadataDotPitch + MetadataDotGap;

    internal static int ComputeMarqueeOffset(int textLength, int tubeCols, double elapsedSec)
    {
        if (textLength <= tubeCols || tubeCols <= 0 || elapsedSec <= 0.0 || !double.IsFinite(elapsedSec))
            return 0;
        int overflow = textLength - tubeCols;
        const double startPauseSec = 1.6;
        const double endPauseSec = 1.4;
        const double stepSec = 0.22;
        double midTravelSec = Math.Max(0, overflow - 1) * stepSec;
        double cycleSec = startPauseSec + midTravelSec + endPauseSec + midTravelSec;
        double t = elapsedSec % cycleSec;
        if (t < startPauseSec)
            return 0;
        t -= startPauseSec;
        if (t < midTravelSec)
            return Math.Clamp(1 + (int)(t / stepSec), 1, overflow - 1);
        t -= midTravelSec;
        if (t < endPauseSec)
            return overflow;
        t -= endPauseSec;
        return Math.Clamp((overflow - 1) - (int)(t / stepSec), 1, overflow - 1);
    }

    internal static string SliceMarqueeText(string text, int tubeCols, double elapsedSec)
    {
        if (string.IsNullOrEmpty(text) || tubeCols <= 0)
            return "";
        if (text.Length <= tubeCols)
            return text;
        int offset = ComputeMarqueeOffset(text.Length, tubeCols, elapsedSec);
        return text.Substring(offset, tubeCols);
    }

    private static float ComputeMetadataHeaderWidth(
        SKFont annFont,
        string? songTitle,
        string? songAuthor,
        string? songCopyright,
        out int nonEmptyCount)
    {
        float totalW = 0f;
        int count = 0;
        void AddField(string lbl, string? val)
        {
            if (string.IsNullOrWhiteSpace(val)) return;
            if (count > 0) totalW += 20f;
            totalW += MeasureCachedAnnWidth(annFont, lbl) + 6f + MetadataTubeCols * MetadataDotCharW;
            count++;
        }
        AddField("TITLE", songTitle);
        AddField("AUTHOR", songAuthor);
        AddField("COPY", songCopyright);
        nonEmptyCount = count;
        return totalW;
    }

    internal static int ComputeCycleTubeCols(float width)
    {
        var annFont = GetSharedAnnFont(Math.Clamp(26f * 0.31f, 7.6f, 8.8f));
        return ComputeCycleTubeCols(annFont, width);
    }

    private static int ComputeCycleTubeCols(SKFont annFont, float width)
    {
        float boxesW = MeasureCachedAnnWidth(annFont, "TITLE") + 8f + 4f
            + MeasureCachedAnnWidth(annFont, "AUTH") + 8f + 4f
            + MeasureCachedAnnWidth(annFont, "COPY") + 8f;
        float maxDispW = Math.Max(48f, width - 24f - boxesW - 20f);
        return Math.Clamp((int)(maxDispW / MetadataDotCharW), 6, MetadataTubeCols);
    }

    internal static void DrawTelemetryBar(
        SKCanvas canvas,
        SKRect rect,
        string syncText,
        int beatState,
        string clockText,
        string polyText,
        bool polyActive,
        string peakText,
        float peakNorm,
        bool isClip,
        int fps,
        string tempoText,
        bool tempoSpeedModified,
        bool hasBudget,
        string ramText,
        int ramStatus,
        string rasterText,
        int rasterStatus,
        Action<SKRect>? reportTempoRect,
        string songTitle,
        string songAuthor,
        string songCopyright,
        int cycleIndex,
        double scrollTimeSec)
    {
        float w = rect.Width, h = rect.Height;
        if (w < 80f || h < 16f) return;

        ComputeTelemetryLayout(
            w, syncText, clockText, polyText, peakText, hasBudget, ramText, rasterText,
            songTitle, songAuthor, songCopyright, out _, out int headerMode);
        bool twoRows = headerMode >= 2 && h >= 44f;
        float row1H = twoRows ? Math.Min(26f, h * 0.5f) : h;
        var row1Rect = new SKRect(rect.Left, rect.Top, rect.Right, rect.Top + row1H);
        float rh = row1Rect.Height;

        var (fill, stroke, glow, glowStroke, _, _) = GetThreadResources();
        var annFont = GetSharedAnnFont(Math.Clamp(rh * 0.31f, 7.6f, 8.8f));

        fill.Color = new SKColor(4, 9, 12, 255);
        canvas.DrawRect(rect, fill);
        stroke.StrokeWidth = 1f;
        stroke.Color = new SKColor(28, 52, 66, 255);
        canvas.DrawLine(rect.Left, rect.Bottom - 0.5f, rect.Right, rect.Bottom - 0.5f, stroke);
        if (twoRows)
        {
            stroke.Color = new SKColor(20, 40, 52, 220);
            canvas.DrawLine(rect.Left + 8f, row1Rect.Bottom, rect.Right - 8f, row1Rect.Bottom, stroke);
        }

        var offPhosphor = new SKColor(65, 98, 92, 74);
        var cyan = new SKColor(VfdCyan.R, VfdCyan.G, VfdCyan.B, 255);
        var amber = new SKColor(VfdAmber.R, VfdAmber.G, VfdAmber.B, 255);
        var red = new SKColor(VfdRed.R, VfdRed.G, VfdRed.B, 255);
        var iceBlue = new SKColor(159, 181, 214, 240);
        var labelCol = new SKColor(96, 146, 158, 220);

        float chH = Math.Clamp(rh - 12f, 9.5f, 13f);
        float chW = chH * 0.54f;
        float gap = 2.6f;
        float segY = row1Rect.MidY - chH * 0.5f;
        float boxH = Math.Clamp(rh - 10f, 12f, 15f);
        float boxY = row1Rect.MidY - boxH * 0.5f;
        float labelY = row1Rect.MidY + annFont.Size * 0.35f;

        void DrawBoxAt(float x, float bw, float bY, float bH, float lY, string lbl, bool on, SKColor onCol)
        {
            var r = new SKRect(x, bY, x + bw, bY + bH);
            var col = on ? onCol : offPhosphor;
            if (on)
            {
                glowStroke.StrokeWidth = 0.9f;
                glowStroke.Color = col.WithAlpha(120);
                canvas.DrawRect(r, glowStroke);
            }
            stroke.StrokeWidth = 0.85f;
            stroke.Color = col;
            canvas.DrawRect(r, stroke);

            float tw = MeasureCachedAnnWidth(annFont, lbl);
            float tx = r.MidX - tw * 0.5f;
            if (on)
            {
                glow.Color = col.WithAlpha(130);
                canvas.DrawText(lbl, tx, lY, SKTextAlign.Left, annFont, glow);
            }
            fill.Color = col;
            canvas.DrawText(lbl, tx, lY, SKTextAlign.Left, annFont, fill);
        }

        void DrawBox(float x, float bw, string lbl, bool on, SKColor onCol) =>
            DrawBoxAt(x, bw, boxY, boxH, labelY, lbl, on, onCol);

        void DrawSep(float x)
        {
            stroke.StrokeWidth = 0.8f;
            stroke.Color = new SKColor(28, 52, 66, 180);
            canvas.DrawLine(x, row1Rect.Top + 5f, x, row1Rect.Bottom - 5f, stroke);
        }

        // Right-aligned Telemetry: FPS + optional C64 Hardware Budget (RAM + RASTER)
        float rightEdge = rect.Right - 12f;
        if (hasBudget && w > 560f)
        {
            SKColor StatusCol(int st) => st switch { 2 => red, 1 => amber, _ => cyan };

            const int rasterSlotChars = 12;
            string rRaw = string.IsNullOrEmpty(rasterText) ? "---" : rasterText;
            int rChars = Math.Max(rasterSlotChars, rRaw.Length);
            string rStr = rRaw.Length < rChars ? rRaw.PadLeft(rChars) : rRaw;
            float rSegW = rChars * (chW + gap);
            float rX = rightEdge - rSegW;
            DrawBatched14Seg(canvas, rStr, rChars, rX, segY, chW, chH, gap, StatusCol(rasterStatus), offPhosphor);

            float rLblW = MeasureCachedAnnWidth(annFont, "RASTER");
            float rLblX = rX - rLblW - 6f;
            fill.Color = labelCol;
            canvas.DrawText("RASTER", rLblX, labelY, SKTextAlign.Left, annFont, fill);

            float sepX = rLblX - 10f;
            DrawSep(sepX);

            const int ramSlotChars = 10;
            string mRaw = string.IsNullOrEmpty(ramText) ? "---" : ramText;
            int mChars = Math.Max(ramSlotChars, mRaw.Length);
            string mStr = mRaw.Length < mChars ? mRaw.PadLeft(mChars) : mRaw;
            float mSegW = mChars * (chW + gap);
            float mX = sepX - 10f - mSegW;
            DrawBatched14Seg(canvas, mStr, mChars, mX, segY, chW, chH, gap, StatusCol(ramStatus), offPhosphor);

            float mLblW = MeasureCachedAnnWidth(annFont, "SONG-RAM");
            float mLblX = mX - mLblW - 6f;
            fill.Color = labelCol;
            canvas.DrawText("SONG-RAM", mLblX, labelY, SKTextAlign.Left, annFont, fill);

            rightEdge = mLblX - 10f;
        }

        if (w > 460f)
        {
            const int fpsSlotChars = 3;
            string fpsTxt = fps > 0
                ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Math.Clamp(fps, 1, 999),3}")
                : " --";
            float fpsSegW = fpsSlotChars * (chW + gap);
            float fpsLblW = MeasureCachedAnnWidth(annFont, "FPS");
            float neededFpsW = (hasBudget && w > 560f ? 10f : 0f) + fpsLblW + 6f + fpsSegW;
            if (rightEdge - neededFpsW > rect.Left + 260f)
            {
                if (hasBudget && w > 560f)
                {
                    DrawSep(rightEdge);
                    rightEdge -= 10f;
                }
                float fpsX = rightEdge - fpsSegW;
                SKColor fpsCol = fps >= 50 || fps == 0 ? cyan : (fps >= 30 ? amber : red);
                DrawBatched14Seg(canvas, fpsTxt, fpsSlotChars, fpsX, segY, chW, chH, gap, fpsCol, offPhosphor);
                float fpsLblX = fpsX - fpsLblW - 6f;
                fill.Color = labelCol;
                canvas.DrawText("FPS", fpsLblX, labelY, SKTextAlign.Left, annFont, fill);
                rightEdge = fpsLblX - 16f;
            }
        }

        // Left-aligned musical & hardware readouts: SYNC, TEMPO, CLOCK, POLY, PEAK + VFD Bargraph
        float curX = rect.Left + 12f;

        // 1. SYNC (fixed min 8-char slot)
        const int syncSlotChars = 8;
        float syncBw = MeasureCachedAnnWidth(annFont, "SYNC") + 9f;
        SKColor syncCol = beatState == 2 ? amber : cyan;
        DrawBox(curX, syncBw, "SYNC", beatState > 0, syncCol);
        curX += syncBw + 7f;
        string sRaw = string.IsNullOrEmpty(syncText) ? "00:00.0" : syncText;
        int sChars = Math.Max(syncSlotChars, sRaw.Length);
        string sTxt = sRaw.Length < sChars ? sRaw.PadLeft(sChars) : sRaw;
        DrawBatched14Seg(canvas, sTxt, sChars, curX, segY, chW, chH, gap, cyan, offPhosphor);
        curX += sChars * (chW + gap) + 10f;

        // 2. Live Tempo (BPM / Raw Ticks), fixed 7-char 14-seg slot so width stays constant (<100 vs >=100)
        const int tempoSlotChars = 7;
        string tRaw = string.IsNullOrEmpty(tempoText) ? "--- BPM" : tempoText;
        string tTxt = tRaw.Length < tempoSlotChars ? tRaw.PadLeft(tempoSlotChars) : tRaw[..tempoSlotChars];
        float tLblW = MeasureCachedAnnWidth(annFont, "TEMPO");
        float tSegW = tempoSlotChars * (chW + gap);
        var tempoHitRect = SKRect.Empty;
        if (curX + 10f + tLblW + 6f + tSegW < rightEdge)
        {
            DrawSep(curX);
            curX += 10f;
            float hitLeft = curX - 4f;
            fill.Color = labelCol;
            canvas.DrawText("TEMPO", curX, labelY, SKTextAlign.Left, annFont, fill);
            curX += tLblW + 6f;
            SKColor tempoCol = tempoSpeedModified ? amber : cyan;
            DrawBatched14Seg(canvas, tTxt, tempoSlotChars, curX, segY, chW, chH, gap, tempoCol, offPhosphor);
            curX += tSegW;
            tempoHitRect = new SKRect(hitLeft, row1Rect.Top, curX + 4f, row1Rect.Bottom);
            curX += 10f;
        }
        reportTempoRect?.Invoke(tempoHitRect);

        if (curX + 90f < rightEdge)
        {
            // 3. CLOCK (fixed min 14-char slot so 1X vs 4X never shifts POLY/PEAK)
            const int clockSlotChars = 14;
            string cRaw = string.IsNullOrEmpty(clockText) ? "PAL 1X" : clockText;
            int cChars = Math.Max(clockSlotChars, cRaw.Length);
            string cTxt = cRaw.Length < cChars ? cRaw.PadRight(cChars) : cRaw;
            float cLblW = MeasureCachedAnnWidth(annFont, "CLOCK");
            float cCand = curX + 10f + cLblW + 6f;
            if (cCand + cChars * (chW + gap) < rightEdge)
            {
                DrawSep(curX);
                curX += 10f;
                fill.Color = labelCol;
                canvas.DrawText("CLOCK", curX, labelY, SKTextAlign.Left, annFont, fill);
                curX = cCand;
                DrawBatched14Seg(canvas, cTxt, cChars, curX, segY, chW, chH, gap, new SKColor(159, 181, 214, 240), offPhosphor);
                curX += cChars * (chW + gap) + 10f;
            }
        }

        if (curX + 75f < rightEdge)
        {
            // 4. POLY
            float polyBw = MeasureCachedAnnWidth(annFont, "POLY") + 9f;
            string pTxt = string.IsNullOrEmpty(polyText) ? "0/3" : polyText;
            float pCand = curX + 10f + polyBw + 7f;
            if (pCand + pTxt.Length * (chW + gap) < rightEdge)
            {
                DrawSep(curX);
                curX += 10f;
                DrawBox(curX, polyBw, "POLY", polyActive, cyan);
                curX = pCand;
                DrawBatched14Seg(canvas, pTxt, pTxt.Length, curX, segY, chW, chH, gap, cyan, offPhosphor);
                curX += pTxt.Length * (chW + gap) + 10f;
            }
        }

        if (curX + 95f < rightEdge)
        {
            // 5. CLIP + PEAK + compact 10-seg VFD Peak Bargraph
            float clipBw = MeasureCachedAnnWidth(annFont, "CLIP") + 9f;
            float pkLblW = MeasureCachedAnnWidth(annFont, "PEAK");
            string pkTxt = string.IsNullOrEmpty(peakText) ? "-INF DB" : peakText;
            const int pkSlotChars = 7;
            string pkPadded = pkTxt.Length < pkSlotChars ? pkTxt.PadLeft(pkSlotChars) : pkTxt;
            float pkW = pkPadded.Length * (chW + gap);
            float pkCand = curX + 10f + clipBw + 7f + pkLblW + 6f;
            if (pkCand + pkW < rightEdge)
            {
                DrawSep(curX);
                curX += 10f;
                DrawBox(curX, clipBw, "CLIP", isClip, red);
                curX += clipBw + 7f;
                fill.Color = labelCol;
                canvas.DrawText("PEAK", curX, labelY, SKTextAlign.Left, annFont, fill);
                curX = pkCand;
                DrawBatched14Seg(canvas, pkPadded, pkPadded.Length, curX, segY, chW, chH, gap, isClip ? red : amber, offPhosphor);
                curX += pkW + 8f;

                const int segs = 10;
                const float segW = 4.5f, segGap = 1.8f;
                float barW = segs * segW + (segs - 1) * segGap;
                if (curX + barW < rightEdge)
                {
                    float barH = Math.Clamp(rh - 14f, 6f, 9f);
                    float barY = row1Rect.MidY - barH * 0.5f;
                    int lit = (int)Math.Round(Math.Clamp(peakNorm, 0f, 1f) * segs);
                    var (bOff, bCyan, bAmber, bRed) = GetBarBatchPaths();
                    for (int si = 0; si < segs; si++)
                    {
                        var sr = new SKRect(curX + si * (segW + segGap), barY, curX + si * (segW + segGap) + segW, barY + barH);
                        if (si >= lit) bOff.AddRect(sr);
                        else if (si >= 8) bRed.AddRect(sr);
                        else if (si >= 6) bAmber.AddRect(sr);
                        else bCyan.AddRect(sr);
                    }
                    FlushBarBatch(canvas, fill, glow, offPhosphor, bOff, bCyan, bAmber, bRed, cyan, amber, red, 140);
                    curX += barW;
                }
            }
        }

        // Centered Song Header Displays (Title / Author / Copyright)
        if (headerMode > 0)
        {
            Span<(string Label, string BoxLbl, string Text, SKColor Col)> fields =
            [
                ("TITLE", "TITLE", songTitle?.Trim() ?? "", cyan),
                ("AUTHOR", "AUTH", songAuthor?.Trim() ?? "", amber),
                ("COPY", "COPY", songCopyright?.Trim() ?? "", iceBlue),
            ];
            const float dotPitch = MetadataDotPitch, dotSize = MetadataDotSize, dotGap = MetadataDotGap;
            const float dotCharW = MetadataDotCharW;
            const float dotH = 7 * dotPitch;

            bool drewMultiTube = false;
            if (headerMode is 1 or 2)
            {
                var targetRow = headerMode == 1 ? row1Rect : new SKRect(rect.Left, row1Rect.Bottom, rect.Right, rect.Bottom);
                float availW = headerMode == 1 ? (rightEdge - curX - 24f) : (w - 24f);
                float totalW = ComputeMetadataHeaderWidth(annFont, fields[0].Text, fields[1].Text, fields[2].Text, out int nonEmpty);

                if (nonEmpty > 0 && totalW <= availW)
                {
                    drewMultiTube = true;
                    float startZone = headerMode == 1 ? curX + 12f : rect.Left + 12f;
                    float hx = startZone + Math.Max(0f, (availW - totalW) * 0.5f);
                    float hLblY = targetRow.MidY + annFont.Size * 0.35f;
                    float hDotY = targetRow.MidY - dotH * 0.5f;
                    bool first = true;
                    for (int i = 0; i < 3; i++)
                    {
                        var (lbl, _, txt, col) = fields[i];
                        if (string.IsNullOrEmpty(txt)) continue;
                        if (!first)
                        {
                            hx += 10f;
                            stroke.StrokeWidth = 0.8f;
                            stroke.Color = new SKColor(28, 52, 66, 180);
                            canvas.DrawLine(hx, targetRow.Top + 5f, hx, targetRow.Bottom - 5f, stroke);
                            hx += 10f;
                        }
                        first = false;
                        fill.Color = labelCol;
                        canvas.DrawText(lbl, hx, hLblY, SKTextAlign.Left, annFont, fill);
                        hx += MeasureCachedAnnWidth(annFont, lbl) + 6f;
                        string shown = SliceMarqueeText(txt, MetadataTubeCols, scrollTimeSec);
                        DrawBatchedDotMatrix(canvas, shown, hx, hDotY, dotPitch, dotSize, dotGap, MetadataTubeCols, col, offPhosphor, useBlur: false);
                        hx += MetadataTubeCols * dotCharW;
                    }
                }
            }
            if (!drewMultiTube && twoRows)
            {
                var row2Rect = new SKRect(rect.Left, row1Rect.Bottom, rect.Right, rect.Bottom);
                int[] activeIndices = new int[3];
                int activeCount = 0;
                for (int i = 0; i < 3; i++)
                {
                    if (!string.IsNullOrEmpty(fields[i].Text))
                        activeIndices[activeCount++] = i;
                }
                if (activeCount > 0)
                {
                    int activeIdx = activeIndices[Math.Abs(cycleIndex) % activeCount];
                    float r2BoxH = Math.Clamp(row2Rect.Height - 10f, 12f, 15f);
                    float r2BoxY = row2Rect.MidY - r2BoxH * 0.5f;
                    float r2LblY = row2Rect.MidY + annFont.Size * 0.35f;
                    float r2DotY = row2Rect.MidY - dotH * 0.5f;

                    float boxesW = 0f;
                    for (int i = 0; i < 3; i++)
                        boxesW += MeasureCachedAnnWidth(annFont, fields[i].BoxLbl) + 8f + (i < 2 ? 4f : 0f);

                    int cols = ComputeCycleTubeCols(annFont, w);
                    string activeTxt = fields[activeIdx].Text;
                    float totalW = boxesW + 16f + cols * dotCharW;
                    float hx = rect.Left + Math.Max(12f, (w - totalW) * 0.5f);

                    for (int i = 0; i < 3; i++)
                    {
                        float bw = MeasureCachedAnnWidth(annFont, fields[i].BoxLbl) + 8f;
                        DrawBoxAt(hx, bw, r2BoxY, r2BoxH, r2LblY, fields[i].BoxLbl, i == activeIdx, fields[i].Col);
                        hx += bw + 4f;
                    }
                    hx += 4f;
                    stroke.StrokeWidth = 0.8f;
                    stroke.Color = new SKColor(28, 52, 66, 180);
                    canvas.DrawLine(hx, row2Rect.Top + 5f, hx, row2Rect.Bottom - 5f, stroke);
                    hx += 8f;

                    string shown = SliceMarqueeText(activeTxt, cols, scrollTimeSec);
                    DrawBatchedDotMatrix(canvas, shown, hx, r2DotY, dotPitch, dotSize, dotGap, cols, fields[activeIdx].Col, offPhosphor, useBlur: false);
                }
            }
        }

        // Subtle VFD heater filament wire across each tube row
        stroke.StrokeWidth = 0.6f;
        stroke.Color = new SKColor(170, 95, 55, 38);
        canvas.DrawLine(row1Rect.Left + 2f, row1Rect.MidY, row1Rect.Right - 2f, row1Rect.MidY, stroke);
        if (twoRows)
            canvas.DrawLine(rect.Left + 2f, row1Rect.Bottom + (rect.Bottom - row1Rect.Bottom) * 0.5f, rect.Right - 2f, row1Rect.Bottom + (rect.Bottom - row1Rect.Bottom) * 0.5f, stroke);
    }
}

