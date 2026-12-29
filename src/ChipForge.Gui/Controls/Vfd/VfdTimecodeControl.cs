using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;
using static ChipForge.Gui.Controls.VfdDisplayControl;
using static ChipForge.Gui.Controls.VfdPrimitives;

namespace ChipForge.Gui.Controls;
public sealed class VfdTimecodeControl : Control
{
    public static readonly StyledProperty<string> TimeTextProperty =
        AvaloniaProperty.Register<VfdTimecodeControl, string>(nameof(TimeText), "00:00.00");

    public static readonly StyledProperty<string> DurationTextProperty =
        AvaloniaProperty.Register<VfdTimecodeControl, string>(nameof(DurationText), "00:00.00");

    static VfdTimecodeControl()
    {
        ClipToBoundsProperty.OverrideDefaultValue<VfdTimecodeControl>(true);
        AffectsRender<VfdTimecodeControl>(TimeTextProperty, DurationTextProperty);
    }

    public string TimeText
    {
        get => GetValue(TimeTextProperty);
        set => SetValue(TimeTextProperty, value);
    }

    public string DurationText
    {
        get => GetValue(DurationTextProperty);
        set => SetValue(DurationTextProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(184, 22);

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width < 40 || Bounds.Height < 12) return;
        context.Custom(new TimecodeOp(new Rect(0, 0, Bounds.Width, Bounds.Height), TimeText ?? "00:00.00", DurationText ?? "00:00.00"));
    }

    private sealed class TimecodeOp(Rect bounds, string time, string dur) : ICustomDrawOperation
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
            RenderSkia(lease.SkCanvas);
        }

        internal void RenderSkia(SKCanvas canvas)
        {

            float w = (float)bounds.Width, h = (float)bounds.Height;
            var (fill, wire, _, _, _, _) = GetThreadResources();
            fill.Color = new SKColor(4, 9, 12, 255);
            canvas.DrawRoundRect(new SKRect(0, 0, w, h), 3, 3, fill);

            var offCol = new SKColor(65, 98, 92, 72);
            var cyan = new SKColor(70, 250, 224, 255);
            var amber = new SKColor(255, 170, 59, 210);

            float chH = Math.Clamp(h - 8f, 9f, 13f);
            float chW = chH * 0.56f;
            float gap = 2.6f;
            float x0 = 6f;
            float y0 = (h - chH) * 0.5f;

            Draw14SegDirect(canvas, time, x0, y0, chW, chH, gap, cyan, offCol);
            float slashX = x0 + time.Length * (chW + gap) + 2f;
            Draw14SegDirect(canvas, "/", slashX, y0, chW * 0.8f, chH, 1f, amber, offCol);
            float durX = slashX + chW + 3f;
            Draw14SegDirect(canvas, dur, durX, y0, chW * 0.90f, chH, gap * 0.85f, amber, offCol);

            wire.StrokeWidth = 0.65f;
            wire.Color = new SKColor(170, 95, 55, 42);
            canvas.DrawLine(2f, h * 0.5f, w - 2f, h * 0.5f, wire);
        }
    }
}