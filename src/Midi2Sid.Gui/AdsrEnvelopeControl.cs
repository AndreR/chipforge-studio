using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Midi2Sid.Gui;

/// <summary>
/// Graphical SID ADSR envelope visualizer with Attack/Decay/Sustain/Release curves and timing labels.
/// </summary>
public sealed class AdsrEnvelopeControl : Control
{
    private static readonly double[] AttackMs = [2, 8, 16, 24, 38, 56, 68, 80, 100, 250, 500, 800, 1000, 3000, 5000, 8000];
    private static readonly double[] DecayReleaseMs = [6, 24, 48, 72, 114, 168, 204, 240, 300, 750, 1500, 2400, 3000, 9000, 15000, 24000];

    private int _attack = 1;
    private int _decay = 9;
    private int _sustain = 10;
    private int _release = 6;

    public void SetAdsr(byte ad, byte sr)
    {
        _attack = (ad >> 4) & 0x0F;
        _decay = ad & 0x0F;
        _sustain = (sr >> 4) & 0x0F;
        _release = sr & 0x0F;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w < 40 || h < 40)
            return;

        context.DrawRectangle(Brush.Parse("#090C12"), new Pen(Brush.Parse("#232B3A"), 1), new RoundedRect(new Rect(0, 0, w, h), 6));

        double padX = 14;
        double padTop = 14;
        double padBot = 24;
        double gw = Math.Max(20, w - padX * 2);
        double gh = Math.Max(20, h - padTop - padBot);
        double baseY = padTop + gh;

        // Subtle grid
        for (int g = 1; g <= 3; g++)
        {
            double gy = padTop + (gh * g) / 4.0;
            context.DrawLine(new Pen(Brush.Parse("#171E2B"), 1), new Point(padX, gy), new Point(padX + gw, gy));
        }

        // Normalized segment widths (logarithmic visual scaling so 2ms and 8000ms are both legible)
        double aW = 0.08 + 0.19 * (_attack / 15.0);
        double dW = 0.08 + 0.22 * (_decay / 15.0);
        double sW = 0.24;
        double rW = 0.08 + 0.22 * (_release / 15.0);
        double sumW = aW + dW + sW + rW;

        double x0 = padX;
        double xA = x0 + (aW / sumW) * gw;
        double xD = xA + (dW / sumW) * gw;
        double xS = xD + (sW / sumW) * gw;
        double xR = padX + gw;

        double susLevel = _sustain / 15.0;
        double yPeak = padTop;
        double ySus = baseY - susLevel * gh;

        // Fill under ADSR curve
        var fillGeo = new StreamGeometry();
        using (var gc = fillGeo.Open())
        {
            gc.BeginFigure(new Point(x0, baseY), true);
            gc.LineTo(new Point(xA, yPeak));
            gc.LineTo(new Point(xD, ySus));
            gc.LineTo(new Point(xS, ySus));
            gc.LineTo(new Point(xR, baseY));
            gc.EndFigure(true);
        }
        context.DrawGeometry(new SolidColorBrush(Color.FromArgb(45, 56, 189, 248)), null, fillGeo);

        // Stroke with phosphor glow
        var lineGeo = new StreamGeometry();
        using (var gc = lineGeo.Open())
        {
            gc.BeginFigure(new Point(x0, baseY), false);
            gc.LineTo(new Point(xA, yPeak));
            gc.LineTo(new Point(xD, ySus));
            gc.LineTo(new Point(xS, ySus));
            gc.LineTo(new Point(xR, baseY));
        }
        context.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(70, 56, 189, 248)), 5.0), lineGeo);
        context.DrawGeometry(null, new Pen(Brush.Parse("#38BDF8"), 2.0), lineGeo);

        // Control node dots
        foreach (var pt in new[] { new Point(xA, yPeak), new Point(xD, ySus), new Point(xS, ySus) })
        {
            context.DrawEllipse(Brush.Parse("#7DD3FC"), new Pen(Brush.Parse("#0F172A"), 1.5), pt, 4, 4);
        }

        // Timing caption at bottom
        string caption = $"A:{FmtMs(AttackMs[_attack])}  D:{FmtMs(DecayReleaseMs[_decay])}  S:{(_sustain * 100 / 15)}%  R:{FmtMs(DecayReleaseMs[_release])}";
        var ft = new FormattedText(
            caption,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface("Cascadia Mono, Consolas, Menlo, monospace", FontStyle.Normal, FontWeight.SemiBold),
            10.5,
            Brush.Parse("#94A3B8"));
        context.DrawText(ft, new Point(padX, baseY + 5));
    }

    private static string FmtMs(double ms) =>
        ms >= 1000 ? $"{ms / 1000.0:0.#}s" : $"{ms:0}ms";
}
