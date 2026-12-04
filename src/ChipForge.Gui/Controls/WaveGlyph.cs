using System;
using Avalonia;
using Avalonia.Media;

namespace ChipForge.Gui.Controls;

/// <summary>
/// Tiny glyph for wavetable rows. Draws TRI/SAW/PUL/NOI shapes (overlaid for combined waves) from the
/// upper nibble of <see cref="Wave"/>; gate bit (0x01) off → dashed stroke. 0x01..0x0F = hold/delay (⏸),
/// 0x00 = no change (dashed line), 0xFF = loop/jump (↩), 0xF0..0xFE = dashed line.
/// </summary>
public partial class WaveGlyph : WidgetBase
{
    /// <summary>Wavetable byte.</summary>
    [GeneratedStyledProperty]
    public partial byte Wave { get; set; }

    static WaveGlyph()
    {
        AffectsRender<WaveGlyph>(WaveProperty);
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize) => new(18, 12);

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w < 4 || h < 4) return;
        byte wave = Wave;
        var r = new Rect(1.5, 1.5, w - 3, h - 3);
        double cy = r.Y + r.Height / 2;

        if (wave is >= 0x01 and <= 0x0F)
        {
            // hold symbol: two bars
            double bw = Math.Max(1.5, r.Width * 0.14), bh = r.Height * 0.8, gap = bw * 1.3;
            double x0 = r.X + r.Width / 2 - gap / 2 - bw;
            var b = LabelFg;
            context.FillRectangle(b, new Rect(x0, cy - bh / 2, bw, bh), 0.5f);
            context.FillRectangle(b, new Rect(x0 + bw + gap, cy - bh / 2, bw, bh), 0.5f);
            return;
        }
        if (wave == 0xFF)
        {
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(r.Right - 1, r.Y + 1), false);
                c.LineTo(new Point(r.Right - 1, cy + 1));
                c.LineTo(new Point(r.X + 3, cy + 1));
                c.EndFigure(false);
                c.BeginFigure(new Point(r.X + 5.5, cy - 2), false);
                c.LineTo(new Point(r.X + 2.5, cy + 1));
                c.LineTo(new Point(r.X + 5.5, cy + 4));
                c.EndFigure(false);
            }
            context.DrawGeometry(null, Pen(LabelFg, 1.2, PenLineCap.Round), g);
            return;
        }
        int bits = (wave >> 4) & 0x0F;
        if (wave == 0x00 || wave >= 0xF0 || bits == 0)
        {
            context.DrawLine(Pen(LabelFg, 1.2, dashed: true), new Point(r.X, cy), new Point(r.Right, cy));
            return;
        }

        bool gate = (wave & 0x01) != 0;
        var pen = Pen(gate ? Accent : LabelFg, 1.2, PenLineCap.Round, dashed: !gate);
        double top = r.Y, bot = r.Bottom, mid = r.X + r.Width / 2;
        var geo = new StreamGeometry();
        using (var c = geo.Open())
        {
            if ((bits & 0x1) != 0) // triangle
            {
                c.BeginFigure(new Point(r.X, bot), false);
                c.LineTo(new Point(r.X + r.Width * 0.25, top));
                c.LineTo(new Point(mid, bot));
                c.LineTo(new Point(r.X + r.Width * 0.75, top));
                c.LineTo(new Point(r.Right, bot));
                c.EndFigure(false);
            }
            if ((bits & 0x2) != 0) // saw
            {
                c.BeginFigure(new Point(r.X, bot), false);
                c.LineTo(new Point(mid, top));
                c.LineTo(new Point(mid, bot));
                c.LineTo(new Point(r.Right, top));
                c.LineTo(new Point(r.Right, bot));
                c.EndFigure(false);
            }
            if ((bits & 0x4) != 0) // pulse
            {
                c.BeginFigure(new Point(r.X, bot), false);
                c.LineTo(new Point(r.X, top));
                c.LineTo(new Point(r.X + r.Width * 0.25, top));
                c.LineTo(new Point(r.X + r.Width * 0.25, bot));
                c.LineTo(new Point(mid, bot));
                c.LineTo(new Point(mid, top));
                c.LineTo(new Point(r.X + r.Width * 0.75, top));
                c.LineTo(new Point(r.X + r.Width * 0.75, bot));
                c.LineTo(new Point(r.Right, bot));
                c.EndFigure(false);
            }
            if ((bits & 0x8) != 0) // noise
            {
                double[] ys = [0.5, 0.1, 0.8, 0.3, 0.95, 0.2, 0.65, 0.05, 0.75, 0.4, 0.9];
                c.BeginFigure(new Point(r.X, top + ys[0] * r.Height), false);
                for (int i = 1; i < ys.Length; i++)
                    c.LineTo(new Point(r.X + r.Width * i / (ys.Length - 1), top + ys[i] * r.Height));
                c.EndFigure(false);
            }
        }
        context.DrawGeometry(null, pen, geo);
    }
}
