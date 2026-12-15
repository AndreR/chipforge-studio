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

namespace ChipForge.Gui.Controls;

public enum ForgeTileVisualState
{
    Queued = 0,
    Running = 1,
    Done = 2,
    Improved = 3,
    TierImproved = 7,
    Worsened = 8,
    Aliased = 4,
    Skipped = 5,
    Failed = 6,
}

public sealed class ForgeClusterTile
{
    public int Index { get; init; }
    public string EntryId { get; init; } = "";
    public string EntryName { get; init; } = "";
    public int? GmNumber { get; init; }
    public bool IsDrum { get; init; }
    public string Category { get; init; } = "";
    public string CellKey { get; init; } = "";
    public ForgeTileVisualState State { get; set; }
    public float? PreviousLoss { get; set; }
    public float? BestLoss { get; set; }
    public float? DeviationMaxDelta { get; set; }
    public float? DeviationAliasDelta { get; set; }
    public float? DeviationOutlierDelta { get; set; }
    public string? AliasReason { get; set; }
    public int TotalRestarts { get; set; }
    public int ActiveWorkerId { get; set; } = -1;
    public bool IsFilterMatched { get; set; } = true;
    public bool IsFilterPreviewHighlighted { get; set; }
    public bool CompletedUnchangedInRun { get; set; }
}

/// <summary>
/// Win95/98 Defrag-inspired SkiaSharp cluster-map rendering hundreds/thousands of SidFont cell jobs
/// as crisp color-coded tiles with live pulsing active workers, hover tooltips, and click-to-inspect.
/// </summary>
public sealed class ForgeClusterMapControl : Control
{
    private sealed class RefCountedImage(SKImage image)
    {
        private int _refs = 1;
        public SKImage Image { get; } = image;

        public bool TryAddRef()
        {
            int cur = System.Threading.Volatile.Read(ref _refs);
            while (cur > 0)
            {
                if (System.Threading.Interlocked.CompareExchange(ref _refs, cur + 1, cur) == cur)
                    return true;
                cur = System.Threading.Volatile.Read(ref _refs);
            }
            return false;
        }

        public void Release()
        {
            if (System.Threading.Interlocked.Decrement(ref _refs) == 0)
                Image.Dispose();
        }
    }

    private IReadOnlyList<ForgeClusterTile> _tiles = [];
    private readonly List<SKPoint> _positions = [];
    private SKPoint[] _positionsArray = [];
    private readonly List<(int Start, int Count, bool IsDrum, float MinX, float MinY, float MaxX, float MaxY)> _hitBlocks = [];
    private int[] _runningIndices = [];
    private RefCountedImage? _cachedBaseImage;
    private float _cachedImageW = -1f;
    private float _cachedImageH = -1f;
    private float _cachedImageScale = -1f;
    private bool _cachedImageLight;
    private string _cachedImageEmptyText = "";
    private bool _baseDirty = true;
    private float _cachedWidth = -1f;
    private float _cachedViewportH = -1f;
    private bool _layoutDirty = true;
    private int _hoveredIndex = -1;
    private double _pulsePhase;
    private float _tilePitch = 10f;
    private float _tileSize = 8f;
    private float _contentHeight = 80f;
    private float _padX = 8f;
    private float _padY = 8f;

    public event Action<ForgeClusterTile>? TileClicked;

    public ForgeClusterMapControl()
    {
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Hand);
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
        DisposeCachedBase();
    }

    private void OnLocaleChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        _hoveredIndex = -1;
        RefreshVisual();
    }

    private void DisposeCachedBase()
    {
        _cachedBaseImage?.Release();
        _cachedBaseImage = null;
        _baseDirty = true;
    }

    public void SetTiles(IReadOnlyList<ForgeClusterTile> tiles)
    {
        _tiles = tiles;
        _hoveredIndex = -1;
        _layoutDirty = true;
        _baseDirty = true;
        InvalidateMeasure();
        InvalidateVisual();
    }

    public void TickPulse(double dtSec)
    {
        _pulsePhase = (_pulsePhase + dtSec * 3.2) % (Math.PI * 2.0);
        if (_runningIndices.Length > 0)
            InvalidateVisual();
    }

    public void RefreshVisual()
    {
        _baseDirty = true;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = double.IsInfinity(availableSize.Width) || availableSize.Width < 120 ? 640 : availableSize.Width;
        double vh = ResolveViewportHeight(availableSize.Height);
        ComputeLayout((float)w, (float)vh);
        double h = Math.Max(vh, _contentHeight);
        return new Size(w, h);
    }

    private double ResolveViewportHeight(double availableHeight)
    {
        if (Parent is ScrollViewer sv && sv.Viewport.Height > 80)
            return sv.Viewport.Height;
        if (!double.IsInfinity(availableHeight) && availableHeight > 80)
            return availableHeight;
        return Bounds.Height > 80 ? Bounds.Height : 280;
    }

    private void ComputeLayout(float width, float viewportHeight)
    {
        if (!_layoutDirty && MathF.Abs(width - _cachedWidth) < 0.5f && MathF.Abs(viewportHeight - _cachedViewportH) < 0.5f)
            return;
        _cachedWidth = width;
        _cachedViewportH = viewportHeight;
        _layoutDirty = false;
        _baseDirty = true;
        int n = _tiles.Count;
        _padX = 8f;
        _padY = 8f;
        _positions.Clear();
        _hitBlocks.Clear();
        float usableW = MathF.Max(40f, width - _padX * 2f);
        float usableH = MathF.Max(80f, viewportHeight - _padY * 2f);

        if (n <= 0)
        {
            _tilePitch = 15f;
            _tileSize = 12.5f;
            _contentHeight = _padY * 2f + 15f;
            _positionsArray = [];
            return;
        }

        // Build contiguous cluster blocks: 1 mini-cluster per melodic instrument, 1 unified block for drums
        var blocks = new List<(int Start, int Count, bool IsDrum)>(64);
        int idx = 0;
        while (idx < n)
        {
            bool isDrum = _tiles[idx].IsDrum;
            string entryId = _tiles[idx].EntryId;
            int end = idx + 1;
            if (isDrum)
            {
                while (end < n && _tiles[end].IsDrum)
                    end++;
            }
            else
            {
                while (end < n && !_tiles[end].IsDrum && string.Equals(_tiles[end].EntryId, entryId, StringComparison.Ordinal))
                    end++;
            }
            blocks.Add((idx, end - idx, isDrum));
            idx = end;
        }

        static (int Cols, int Rows) ResolveBlockGrid(int count, bool isDrum, int maxCols)
        {
            if (isDrum)
            {
                int c = Math.Max(1, maxCols);
                return (c, (count + c - 1) / c);
            }
            int cols = count switch
            {
                <= 3 => count,
                4 => 2,
                <= 6 => 3,
                <= 9 => 3,
                <= 12 => 4,
                <= 18 => 6,
                <= 72 => 9,
                _ => (int)Math.Ceiling(Math.Sqrt(count)),
            };
            cols = Math.Clamp(cols, 1, Math.Max(1, maxCols));
            int rows = (count + cols - 1) / cols;
            return (cols, rows);
        }

        float LayoutForPitch(float pitch, bool recordPositions)
        {
            float gapX = MathF.Round(Math.Clamp(pitch * 0.65f, 5f, 11f));
            float gapY = MathF.Round(Math.Clamp(pitch * 0.65f, 6f, 12f));
            int maxCols = Math.Max(1, (int)(usableW / pitch));

            float curX = _padX;
            float curY = _padY;
            float bandH = 0f;

            foreach (var b in blocks)
            {
                var (bCols, bRows) = ResolveBlockGrid(b.Count, b.IsDrum, maxCols);
                float bW = bCols * pitch;
                float bH = bRows * pitch;

                if (curX > _padX && (curX + bW > _padX + usableW + 0.5f || b.IsDrum))
                {
                    curX = _padX;
                    curY += bandH + gapY;
                    bandH = 0f;
                }

                if (recordPositions)
                {
                    float blockMinX = curX;
                    float blockMinY = curY;
                    float blockMaxX = curX + bW;
                    float blockMaxY = curY + bH;
                    _hitBlocks.Add((b.Start, b.Count, b.IsDrum, blockMinX, blockMinY, blockMaxX, blockMaxY));

                    if (!b.IsDrum && b.Count == 54 && bCols == 9 && bRows == 6)
                    {
                        var occupied = new bool[54];
                        var parsedSlots = new int[b.Count];
                        for (int k = 0; k < b.Count; k++)
                        {
                            parsedSlots[k] = -1;
                            var ck = _tiles[b.Start + k].CellKey;
                            if (ChipForge.Core.SidFont.SidFontCellKey.TryParse(ck, out string r, out string d, out string v, out string a))
                            {
                                int ri = r switch { "low" => 0, "mid" => 1, _ => 2 };
                                int di = d switch { "short" => 0, "long" => 1, _ => 2 };
                                int vi = v switch { "hard" => 0, "mid" => 1, _ => 2 };
                                int ai = a == "legato" ? 1 : 0;
                                int bc = ri * 3 + di;
                                int br = vi * 2 + ai;
                                int slot = br * bCols + bc;
                                if ((uint)slot < 54 && !occupied[slot])
                                {
                                    occupied[slot] = true;
                                    parsedSlots[k] = slot;
                                }
                            }
                        }
                        int nextFree = 0;
                        for (int k = 0; k < b.Count; k++)
                        {
                            int slot = parsedSlots[k];
                            if (slot < 0)
                            {
                                while (nextFree < 54 && occupied[nextFree])
                                    nextFree++;
                                slot = nextFree < 54 ? nextFree++ : (k % 54);
                                if ((uint)slot < 54)
                                    occupied[slot] = true;
                            }
                            int bc = slot % bCols;
                            int br = slot / bCols;
                            _positions.Add(new SKPoint(curX + bc * pitch, curY + br * pitch));
                        }
                    }
                    else
                    {
                        for (int k = 0; k < b.Count; k++)
                        {
                            int bc = k % bCols;
                            int br = k / bCols;
                            _positions.Add(new SKPoint(curX + bc * pitch, curY + br * pitch));
                        }
                    }
                }

                curX += bW + gapX;
                bandH = MathF.Max(bandH, bH);
            }

            return curY + bandH + _padY;
        }

        float ideal = MathF.Sqrt((usableW * usableH) / (n * 1.18f));
        float chosenPitch = Math.Clamp(MathF.Floor(ideal * 2f) * 0.5f, 7.5f, 18f);
        while (chosenPitch > 7.5f)
        {
            if (LayoutForPitch(chosenPitch, recordPositions: false) <= viewportHeight + 1f)
                break;
            chosenPitch = MathF.Max(7.5f, chosenPitch - 0.5f);
        }

        _tilePitch = chosenPitch;
        _tileSize = MathF.Max(4f, _tilePitch - (_tilePitch >= 12f ? 2.5f : 2f));
        _contentHeight = LayoutForPitch(_tilePitch, recordPositions: true);
        _positionsArray = _positions.ToArray();
    }

    private int HitTestIndex(Point p)
    {
        float x = (float)p.X;
        float y = (float)p.Y;
        float hitPad = MathF.Max(1f, (_tilePitch - _tileSize) * 0.5f);
        for (int bi = 0; bi < _hitBlocks.Count; bi++)
        {
            var b = _hitBlocks[bi];
            if (x < b.MinX - hitPad || x > b.MaxX + hitPad || y < b.MinY - hitPad || y > b.MaxY + hitPad)
                continue;
            int end = Math.Min(b.Start + b.Count, Math.Min(_positions.Count, _tiles.Count));
            for (int i = b.Start; i < end; i++)
            {
                var pos = _positions[i];
                if (x >= pos.X - hitPad && x <= pos.X + _tileSize + hitPad
                    && y >= pos.Y - hitPad && y <= pos.Y + _tileSize + hitPad)
                {
                    return i;
                }
            }
        }
        return -1;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        int idx = HitTestIndex(e.GetPosition(this));
        if (idx == _hoveredIndex) return;
        _hoveredIndex = idx;
        if (idx >= 0 && idx < _tiles.Count)
        {
            var t = _tiles[idx];
            string stateTxt = t.State switch
            {
                ForgeTileVisualState.Running => Loc.Format("ForgeTileRunningWorkerFmt", t.ActiveWorkerId + 1),
                ForgeTileVisualState.Done => Loc.Instance["ForgeTileDone"],
                ForgeTileVisualState.Improved => Loc.Instance["ForgeTileImproved"],
                ForgeTileVisualState.TierImproved => Loc.Instance["ForgeTileTierImproved"],
                ForgeTileVisualState.Worsened => Loc.Instance["ForgeTileWorsened"],
                ForgeTileVisualState.Aliased => Loc.Format("ForgeTileAliasedFmt", t.AliasReason ?? Loc.Instance["ForgeTileVerified"]),
                ForgeTileVisualState.Skipped => string.Equals(t.AliasReason, ChipForge.Core.SidFont.SidFontCellAlias.SilentProbeReason, StringComparison.OrdinalIgnoreCase)
                    ? Loc.Instance["ForgeTileSilentProbe"]
                    : Loc.Instance["ForgeTileSkipped"],
                ForgeTileVisualState.Failed => Loc.Instance["ForgeTileFailed"],
                _ => Loc.Instance["ForgeTileQueued"],
            };
            var culture = Loc.Instance.CurrentCulture;
            string lossTxt = t.State is ForgeTileVisualState.Improved or ForgeTileVisualState.Worsened && t.PreviousLoss is { } prev && t.BestLoss is { } cur
                ? string.Create(culture, $" · {prev:F3} → {cur:F3} ({cur - prev:+0.000;-0.000;0.000})")
                : t.BestLoss is { } l ? string.Create(culture, $" · Loss {l:F3}") : "";
            string rTxt = t.TotalRestarts > 0 ? $" · {t.TotalRestarts}R" : "";
            string filterTxt = !t.IsFilterMatched
                ? "\n" + Loc.Instance["ForgeTileNotInFilter"]
                : t.IsFilterPreviewHighlighted ? "\n" + Loc.Instance["ForgeTileInFilter"] : "";
            ToolTip.SetTip(this, $"{t.EntryName} ({t.EntryId})\n{t.CellKey}\n{stateTxt}{lossTxt}{rTxt}{filterTxt}");
        }
        else
        {
            ToolTip.SetTip(this, null);
        }
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoveredIndex != -1)
        {
            _hoveredIndex = -1;
            ToolTip.SetTip(this, null);
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        int idx = HitTestIndex(e.GetPosition(this));
        if (idx >= 0 && idx < _tiles.Count)
            TileClicked?.Invoke(_tiles[idx]);
    }

    private void EnsureBaseLayer(float w, float h, float scale, bool isLight, string emptyText)
    {
        if (!_baseDirty && _cachedBaseImage is not null
            && MathF.Abs(w - _cachedImageW) < 0.5f
            && MathF.Abs(h - _cachedImageH) < 0.5f
            && MathF.Abs(scale - _cachedImageScale) < 0.01f
            && isLight == _cachedImageLight
            && string.Equals(emptyText, _cachedImageEmptyText, StringComparison.Ordinal))
        {
            return;
        }

        _cachedBaseImage?.Release();
        _cachedBaseImage = null;
        _baseDirty = false;
        _cachedImageW = w;
        _cachedImageH = h;
        _cachedImageScale = scale;
        _cachedImageLight = isLight;
        _cachedImageEmptyText = emptyText;

        var runningList = new List<int>(24);
        int count = Math.Min(_tiles.Count, _positionsArray.Length);
        for (int i = 0; i < count; i++)
        {
            if (_tiles[i].State == ForgeTileVisualState.Running)
                runningList.Add(i);
        }
        _runningIndices = runningList.Count > 0 ? runningList.ToArray() : [];

        int pxW = Math.Max(1, (int)MathF.Ceiling(w * scale));
        int pxH = Math.Max(1, (int)MathF.Ceiling(h * scale));
        if (pxW > 8192 || pxH > 8192)
            return;

        var info = new SKImageInfo(pxW, pxH, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        if (surface is null)
            return;

        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(scale, scale);
        ClusterDrawOp.DrawBaseLayer(canvas, w, h, _tiles, _positionsArray, _tileSize, isLight, emptyText);
        _cachedBaseImage = new RefCountedImage(surface.Snapshot());
    }

    private int[] ResolveHoveredSiblings()
    {
        if (_hoveredIndex < 0 || _hoveredIndex >= _tiles.Count)
            return [];
        string hoveredId = _tiles[_hoveredIndex].EntryId;
        foreach (var b in _hitBlocks)
        {
            if (_hoveredIndex >= b.Start && _hoveredIndex < b.Start + b.Count && !b.IsDrum)
            {
                int end = Math.Min(b.Start + b.Count, Math.Min(_tiles.Count, _positionsArray.Length));
                var list = new List<int>(end - b.Start);
                for (int i = b.Start; i < end; i++)
                {
                    if (i != _hoveredIndex && string.Equals(_tiles[i].EntryId, hoveredId, StringComparison.Ordinal))
                        list.Add(i);
                }
                return list.ToArray();
            }
        }
        return [];
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 4 || bounds.Height <= 4) return;
        ComputeLayout((float)bounds.Width, (float)ResolveViewportHeight(bounds.Height));
        bool isLight = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light;
        float scale = (float)(TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0);
        if (scale <= 0f || !float.IsFinite(scale)) scale = 1f;
        string emptyText = Loc.Instance["ForgeClusterMapEmpty"];
        EnsureBaseLayer((float)bounds.Width, (float)bounds.Height, scale, isLight, emptyText);
        int[] siblingIndices = ResolveHoveredSiblings();
        var retainedBase = _cachedBaseImage is { } holder && holder.TryAddRef() ? holder : null;
        context.Custom(new ClusterDrawOp(
            bounds, _tiles, _positionsArray, _tileSize, _hoveredIndex, siblingIndices,
            _runningIndices, retainedBase, (float)_pulsePhase, isLight, emptyText));
    }

    private sealed class ClusterDrawOp(
        Rect bounds,
        IReadOnlyList<ForgeClusterTile> tiles,
        SKPoint[] positions,
        float size,
        int hoveredIdx,
        int[] siblingIndices,
        int[] runningIndices,
        RefCountedImage? baseImage,
        float pulsePhase,
        bool isLight,
        string emptyText) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public void Dispose() => baseImage?.Release();
        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p) => bounds.Contains(p);

        private static readonly SKPaint s_bgPaintLight = new() { Color = new SKColor(0xF3, 0xF5, 0xF9), Style = SKPaintStyle.Fill };
        private static readonly SKPaint s_bgPaintDark = new() { Color = new SKColor(0x0B, 0x0E, 0x14), Style = SKPaintStyle.Fill };
        private static readonly SKPaint s_activeStroke = new() { Color = SKColors.White, Style = SKPaintStyle.Stroke, StrokeWidth = 1.4f };
        private static readonly SKPaint s_filterMatchStroke = new() { Color = new SKColor(0xC0, 0x84, 0xFC, 0xCC), Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f };
        private static readonly SKPaint s_hoverStroke = new() { Color = new SKColor(0xFF, 0x9F, 0x2E), Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f };
        private static readonly SKPaint s_siblingHoverStroke = new() { Color = new SKColor(0xFF, 0x9F, 0x2E, 0x88), Style = SKPaintStyle.Stroke, StrokeWidth = 1.1f };
        private static readonly SKPaint s_symbolFillLight = new() { Color = SKColors.White, Style = SKPaintStyle.Fill, IsAntialias = true };
        private static readonly SKPaint s_symbolOutlineDark = new() { Color = new SKColor(0x0B, 0x0E, 0x14, 0xC8), Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f, IsAntialias = true };
        private static readonly SKPaint s_symbolFillDark = new() { Color = new SKColor(0x0B, 0x0E, 0x14), Style = SKPaintStyle.Fill, IsAntialias = true };
        private static readonly SKPaint s_symbolOutlineLight = new() { Color = new SKColor(0xFF, 0xFF, 0xFF, 0x90), Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f, IsAntialias = true };
        private static readonly SKPaint s_failStroke = new() { Color = SKColors.White, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, IsAntialias = true };
        private static readonly SKPaint s_aliasFillLight = new() { Color = new SKColor(0x25, 0x7C, 0xE6), Style = SKPaintStyle.Fill, IsAntialias = false };
        private static readonly SKPaint s_aliasFillDark = new() { Color = new SKColor(0x38, 0xBD, 0xF8), Style = SKPaintStyle.Fill, IsAntialias = false };

        [ThreadStatic] private static SKPaint? t_tilePaint;
        [ThreadStatic] private static SKPaint? t_improvedStroke;
        [ThreadStatic] private static SKPaint? t_chkOutlineLight;
        [ThreadStatic] private static SKPaint? t_chkOutlineDark;
        [ThreadStatic] private static SKPaint? t_chkFillDark;
        [ThreadStatic] private static SKPaint? t_chkFillLight;
        [ThreadStatic] private static SKPath? t_reusablePath;

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null) return;
            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;

            float w = (float)bounds.Width;
            float h = (float)bounds.Height;

            if (baseImage is not null)
            {
                canvas.DrawImage(baseImage.Image, new SKRect(0, 0, w, h));
            }
            else
            {
                DrawBaseLayer(canvas, w, h, tiles, positions, size, isLight, emptyText);
            }

            if (runningIndices.Length > 0)
            {
                byte pulseAlpha = (byte)(185 + 70 * (0.5 + 0.5 * Math.Sin(pulsePhase)));
                var tilePaint = t_tilePaint ??= new SKPaint { Style = SKPaintStyle.Fill };
                for (int ri = 0; ri < runningIndices.Length; ri++)
                {
                    int idx = runningIndices[ri];
                    if ((uint)idx >= (uint)tiles.Count || (uint)idx >= (uint)positions.Length) continue;
                    var t = tiles[idx];
                    float x = positions[idx].X;
                    float y = positions[idx].Y;
                    var fillColor = ResolveTileColor(t, isLight, pulseAlpha);
                    if (!t.IsFilterMatched)
                        fillColor = fillColor.WithAlpha((byte)Math.Max(24, fillColor.Alpha * 0.18f));
                    tilePaint.Color = fillColor;
                    var rect = new SKRect(x, y, x + size, y + size);
                    if (size <= 13f)
                        canvas.DrawRect(rect, tilePaint);
                    else
                        canvas.DrawRoundRect(rect, 1.5f, 1.5f, tilePaint);
                    canvas.DrawRoundRect(rect, 1.5f, 1.5f, s_activeStroke);
                }
            }

            for (int si = 0; si < siblingIndices.Length; si++)
            {
                int idx = siblingIndices[si];
                if ((uint)idx >= (uint)positions.Length) continue;
                var rect = new SKRect(positions[idx].X, positions[idx].Y, positions[idx].X + size, positions[idx].Y + size);
                canvas.DrawRoundRect(rect, 1.5f, 1.5f, s_siblingHoverStroke);
            }

            if ((uint)hoveredIdx < (uint)positions.Length)
            {
                var rect = new SKRect(positions[hoveredIdx].X, positions[hoveredIdx].Y, positions[hoveredIdx].X + size, positions[hoveredIdx].Y + size);
                canvas.DrawRoundRect(rect, 1.5f, 1.5f, s_hoverStroke);
            }
        }

        public static void DrawBaseLayer(
            SKCanvas canvas,
            float w,
            float h,
            IReadOnlyList<ForgeClusterTile> tiles,
            SKPoint[] positions,
            float size,
            bool isLight,
            string emptyText)
        {
            var bgPaint = isLight ? s_bgPaintLight : s_bgPaintDark;
            canvas.DrawRoundRect(new SKRoundRect(new SKRect(0, 0, w, h), 6, 6), bgPaint);

            var tilePaint = t_tilePaint ??= new SKPaint { Style = SKPaintStyle.Fill };
            var filterMatchStroke = s_filterMatchStroke;
            var improvedStroke = t_improvedStroke ??= new SKPaint { Style = SKPaintStyle.Stroke };
            var symbolFillLight = s_symbolFillLight;
            var symbolOutlineDark = s_symbolOutlineDark;
            var symbolFillDark = s_symbolFillDark;
            var symbolOutlineLight = s_symbolOutlineLight;
            var failStroke = s_failStroke;
            var aliasFill = isLight ? s_aliasFillLight : s_aliasFillDark;
            var chkOutlineLight = t_chkOutlineLight ??= new SKPaint { Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, Color = new SKColor(0xFF, 0xFF, 0xFF, 0xCC), IsAntialias = true };
            var chkOutlineDark = t_chkOutlineDark ??= new SKPaint { Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, Color = new SKColor(0x0B, 0x0E, 0x14, 0xE0), IsAntialias = true };
            var chkFillDark = t_chkFillDark ??= new SKPaint { Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, Color = new SKColor(0x0B, 0x0E, 0x14), IsAntialias = true };
            var chkFillLight = t_chkFillLight ??= new SKPaint { Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, Color = SKColors.White, IsAntialias = true };
            chkOutlineLight.StrokeWidth = MathF.Max(2.2f, size * 0.19f);
            chkOutlineDark.StrokeWidth = MathF.Max(2.2f, size * 0.19f);
            chkFillDark.StrokeWidth = MathF.Max(1.3f, size * 0.11f);
            chkFillLight.StrokeWidth = MathF.Max(1.3f, size * 0.11f);
            var reusablePath = t_reusablePath ??= new SKPath();

            for (int i = 0; i < tiles.Count && i < positions.Length; i++)
            {
                var t = tiles[i];
                if (t.State == ForgeTileVisualState.Running)
                    continue;
                float x = positions[i].X;
                float y = positions[i].Y;
                if (y > h) continue;

                var fillColor = ResolveTileColor(t, isLight, 255);
                if (!t.IsFilterMatched)
                    fillColor = fillColor.WithAlpha((byte)Math.Max(24, fillColor.Alpha * 0.18f));
                tilePaint.Color = fillColor;
                var rect = new SKRect(x, y, x + size, y + size);
                if (size <= 13f)
                    canvas.DrawRect(rect, tilePaint);
                else
                    canvas.DrawRoundRect(rect, 1.5f, 1.5f, tilePaint);

                if (t.State is ForgeTileVisualState.Improved or ForgeTileVisualState.TierImproved or ForgeTileVisualState.Worsened)
                {
                    float lum = (0.299f * fillColor.Red + 0.587f * fillColor.Green + 0.114f * fillColor.Blue) / 255f;
                    bool brightBg = lum > 0.58f;
                    float cx = x + size * 0.5f;
                    float cy = y + size * 0.5f;
                    float rTri = MathF.Max(2.6f, size * 0.32f);
                    reusablePath.Reset();
                    if (t.State == ForgeTileVisualState.Worsened)
                    {
                        reusablePath.MoveTo(cx, cy + rTri * 0.92f);
                        reusablePath.LineTo(cx + rTri, cy - rTri * 0.85f);
                        reusablePath.LineTo(cx - rTri, cy - rTri * 0.85f);
                    }
                    else
                    {
                        reusablePath.MoveTo(cx, cy - rTri * 0.92f);
                        reusablePath.LineTo(cx + rTri, cy + rTri * 0.85f);
                        reusablePath.LineTo(cx - rTri, cy + rTri * 0.85f);
                    }
                    reusablePath.Close();
                    if (t.State == ForgeTileVisualState.TierImproved)
                    {
                        canvas.DrawPath(reusablePath, brightBg ? symbolOutlineDark : symbolOutlineLight);
                    }
                    else
                    {
                        canvas.DrawPath(reusablePath, brightBg ? symbolOutlineLight : symbolOutlineDark);
                        canvas.DrawPath(reusablePath, brightBg ? symbolFillDark : symbolFillLight);
                    }

                    if (t.State is ForgeTileVisualState.Improved or ForgeTileVisualState.TierImproved)
                    {
                        float relGain = (t.PreviousLoss is { } prev && prev > 0.001f && t.BestLoss is { } best && prev > best)
                            ? Math.Clamp((prev - best) / prev, 0f, 1f)
                            : 0.15f;
                        float normGain = Math.Clamp(relGain / 0.25f, 0f, 1f);
                        byte alpha = (byte)(0x68 + (int)(normGain * (0xF5 - 0x68)));
                        improvedStroke.StrokeWidth = 1.0f + normGain * 0.8f;
                        improvedStroke.Color = t.State == ForgeTileVisualState.TierImproved
                            ? new SKColor(0x38, 0xBD, 0xF8, alpha)
                            : new SKColor(0xFF, 0xFF, 0xFF, alpha);
                        canvas.DrawRoundRect(rect, 1.5f, 1.5f, improvedStroke);
                    }
                }
                else if (t.State == ForgeTileVisualState.Failed)
                {
                    float m = MathF.Max(2.0f, size * 0.24f);
                    canvas.DrawLine(x + m, y + m, x + size - m, y + size - m, failStroke);
                    canvas.DrawLine(x + size - m, y + m, x + m, y + size - m, failStroke);
                }
                else if (t.CompletedUnchangedInRun)
                {
                    float lum = (0.299f * fillColor.Red + 0.587f * fillColor.Green + 0.114f * fillColor.Blue) / 255f;
                    bool brightBg = lum > 0.58f;
                    reusablePath.Reset();
                    reusablePath.MoveTo(x + size * 0.24f, y + size * 0.52f);
                    reusablePath.LineTo(x + size * 0.43f, y + size * 0.72f);
                    reusablePath.LineTo(x + size * 0.77f, y + size * 0.30f);
                    canvas.DrawPath(reusablePath, brightBg ? chkOutlineLight : chkOutlineDark);
                    canvas.DrawPath(reusablePath, brightBg ? chkFillDark : chkFillLight);
                }

                if (t.State == ForgeTileVisualState.Aliased || (t.State == ForgeTileVisualState.Queued && t.AliasReason is { Length: > 0 }))
                {
                    float corner = MathF.Max(2f, MathF.Round(size * 0.34f));
                    canvas.DrawRect(x + size - corner, y, corner, corner, aliasFill);
                }

                if (t.IsFilterMatched && t.IsFilterPreviewHighlighted)
                    canvas.DrawRoundRect(rect, 1.5f, 1.5f, filterMatchStroke);
            }

            if (tiles.Count == 0)
            {
                using var font = new SKFont(SKTypeface.FromFamilyName("Inter", SKFontStyle.Normal), 12f);
                using var txtPaint = new SKPaint
                {
                    Color = isLight ? new SKColor(0x64, 0x70, 0x84) : new SKColor(0x6F, 0x7C, 0x94),
                    IsAntialias = true,
                };
                canvas.DrawText(emptyText, w * 0.5f, h * 0.5f + 4f, SKTextAlign.Center, font, txtPaint);
            }
        }

        private static SKColor ResolveTileColor(ForgeClusterTile t, bool isLight, byte pulseAlpha)
        {
            return t.State switch
            {
                ForgeTileVisualState.Queued => t.BestLoss is { }
                    ? ResolveLossColor(t.BestLoss, t.IsDrum, isLight).WithAlpha(t.AliasReason is { Length: > 0 } ? (byte)0x55 : (byte)0x90)
                    : (isLight ? new SKColor(0xDC, 0xE2, 0xEC) : new SKColor(0x1E, 0x25, 0x33)),
                ForgeTileVisualState.Running => isLight ? new SKColor(0x93, 0x33, 0xEA, pulseAlpha) : new SKColor(0xC0, 0x84, 0xFC, pulseAlpha),
                ForgeTileVisualState.Aliased => ResolveLossColor(t.BestLoss, t.IsDrum, isLight).WithAlpha(0x7A),
                ForgeTileVisualState.Skipped => isLight ? new SKColor(0xB8, 0xC4, 0xD4) : new SKColor(0x34, 0x3F, 0x54),
                ForgeTileVisualState.Failed => new SKColor(0xEF, 0x44, 0x44),
                ForgeTileVisualState.Done or ForgeTileVisualState.Improved or ForgeTileVisualState.TierImproved or ForgeTileVisualState.Worsened => ResolveLossColor(t.BestLoss, t.IsDrum, isLight),
                _ => new SKColor(0x25, 0x2C, 0x3B),
            };
        }

        private static SKColor ResolveLossColor(float? loss, bool isDrum, bool isLight)
        {
            if (loss is not { } l)
                return isLight ? new SKColor(0x05, 0x96, 0x69) : new SKColor(0x10, 0xB9, 0x81);
            // 4-tier quality scale matching SidFontLossScale: Sehr nah (deep green) · Gut (lime) · Kompromiss (yellow) · Schwach (red)
            var (veryCloseMax, goodMax, compromiseMax) = ChipForge.Core.SidFont.SidFontLossScale.GetThresholds(isDrum);
            if (l <= veryCloseMax) return isLight ? new SKColor(0x05, 0x96, 0x69) : new SKColor(0x10, 0xB9, 0x81);
            if (l <= goodMax) return isLight ? new SKColor(0x65, 0xA3, 0x0D) : new SKColor(0x84, 0xCC, 0x16);
            if (l <= compromiseMax) return isLight ? new SKColor(0xCA, 0x8A, 0x04) : new SKColor(0xFA, 0xCC, 0x15);
            return isLight ? new SKColor(0xDC, 0x26, 0x26) : new SKColor(0xF2, 0x55, 0x5A);
        }
    }
}
