using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using ChipForge.Core;

namespace ChipForge.Gui;

/// <summary>
/// Real-time SID2Video-inspired visualizer combining a phosphor-glow oscilloscope,
/// smooth FFT spectrum, scrolling piano-roll, and live per-voice note/waveform HUD.
/// </summary>
public sealed class SidVisualizerControl : Control
{
    private static readonly Color[] VoiceColors =
    [
        Color.Parse("#38BDF8"), // V1 Cyan
        Color.Parse("#FBBF24"), // V2 Amber
        Color.Parse("#E879F9"), // V3 Magenta
        Color.Parse("#34D399"), // V4 Emerald
        Color.Parse("#A78BFA"), // V5 Violet
        Color.Parse("#FB7185"), // V6 Rose
        Color.Parse("#60A5FA"), // V7 Blue
        Color.Parse("#F97316"), // V8 Orange
        Color.Parse("#2DD4BF"), // V9 Teal
    ];

    private static readonly string[] NoteNames =
    [
        "C-", "C#", "D-", "D#", "E-", "F-", "F#", "G-", "G#", "A-", "A#", "B-"
    ];

    private readonly float[] _scope = new float[128];
    private readonly float[] _bins = new float[32];
    private readonly float[] _smoothBins = new float[32];
    private double _currentSec;
    private int _voiceCount = 3;
    private IReadOnlyList<PreviewNoteEvent> _timeline = [];

    public void UpdateFrame(double currentSec, int voiceCount, IReadOnlyList<PreviewNoteEvent> timeline)
    {
        _currentSec = currentSec;
        _voiceCount = Math.Clamp(voiceCount, 1, 9);
        _timeline = timeline;
        PreviewAudioService.GetScopeAndSpectrum(_scope, _bins);
        for (int i = 0; i < _bins.Length; i++)
        {
            _smoothBins[i] = _smoothBins[i] * 0.55f + _bins[i] * 0.45f;
        }
        InvalidateVisual();
    }

    public void UpdateFrameAt(ulong framePos, double currentSec, int voiceCount, IReadOnlyList<PreviewNoteEvent> timeline)
    {
        _currentSec = currentSec;
        _voiceCount = Math.Clamp(voiceCount, 1, 9);
        _timeline = timeline;
        PreviewAudioService.GetScopeAndSpectrumAt(framePos, _scope, _bins);
        for (int i = 0; i < _bins.Length; i++)
        {
            _smoothBins[i] = _smoothBins[i] * 0.55f + _bins[i] * 0.45f;
        }
    }

    public override void Render(DrawingContext context)
    {
        var bounds = Bounds;
        double w = bounds.Width;
        double h = bounds.Height;
        if (w < 40 || h < 40)
            return;

        // Background CRT canvas
        var bgRect = new RoundedRect(new Rect(0, 0, w, h), 8);
        context.DrawRectangle(Brush.Parse("#090C12"), new Pen(Brush.Parse("#1E293B"), 1), bgRect);

        double hudH = 26;
        double specH = Math.Max(30, h * 0.24);
        double midY = hudH + 4;
        double midH = Math.Max(36, h - hudH - specH - 10);

        DrawVoiceHud(context, w, hudH);
        DrawOscilloscope(context, new Rect(8, midY, Math.Max(40, w * 0.43 - 12), midH));
        DrawPianoRoll(context, new Rect(w * 0.43 + 4, midY, Math.Max(40, w * 0.57 - 12), midH));
        DrawSpectrum(context, new Rect(8, h - specH - 4, w - 16, specH));
    }

    private void DrawVoiceHud(DrawingContext ctx, double w, double hudH)
    {
        int n = _voiceCount;
        double pad = 8;
        double cellW = Math.Max(60, (w - pad * 2) / n);
        var activeByVoice = new PreviewNoteEvent?[n];
        for (int i = 0; i < _timeline.Count; i++)
        {
            var ev = _timeline[i];
            if (ev.StartSec <= _currentSec && _currentSec <= ev.EndSec && ev.VoiceIdx >= 0 && ev.VoiceIdx < n)
            {
                activeByVoice[ev.VoiceIdx] = ev;
            }
        }

        for (int v = 0; v < n; v++)
        {
            var col = VoiceColors[v % VoiceColors.Length];
            var ev = activeByVoice[v];
            string label = ev is not null
                ? $"V{v + 1}: {FormatMidiNote(ev.Pitch)} [{FormatWave(ev.WaveMask)}]"
                : $"V{v + 1}: ---";

            var rect = new RoundedRect(new Rect(pad + v * cellW + 2, 4, Math.Max(20, cellW - 4), hudH - 4), 5);
            var bgColor = ev is not null ? Color.FromArgb(50, col.R, col.G, col.B) : Color.FromArgb(20, 148, 163, 184);
            var borderColor = ev is not null ? col : Color.FromArgb(60, 71, 85, 105);
            ctx.DrawRectangle(new SolidColorBrush(bgColor), new Pen(new SolidColorBrush(borderColor), 1), rect);

            var ft = new FormattedText(
                label,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface("Cascadia Mono, Consolas, Menlo, monospace", FontStyle.Normal, FontWeight.SemiBold),
                10.5,
                new SolidColorBrush(ev is not null ? Colors.White : Color.Parse("#64748B")));
            ctx.DrawText(ft, new Point(rect.Rect.X + 6, rect.Rect.Y + 4));
        }
    }

    private void DrawOscilloscope(DrawingContext ctx, Rect r)
    {
        ctx.DrawRectangle(Brush.Parse("#0D121B"), new Pen(Brush.Parse("#1E293B"), 1), new RoundedRect(r, 6));
        double cy = r.Y + r.Height * 0.5;
        ctx.DrawLine(new Pen(Brush.Parse("#1E293B"), 1), new Point(r.X + 2, cy), new Point(r.Right - 2, cy));

        var geo = new StreamGeometry();
        using (var gc = geo.Open())
        {
            for (int i = 0; i < _scope.Length; i++)
            {
                double x = r.X + 4 + (i / (double)(_scope.Length - 1)) * (r.Width - 8);
                double y = cy - _scope[i] * (r.Height * 0.42);
                if (i == 0) gc.BeginFigure(new Point(x, y), false);
                else gc.LineTo(new Point(x, y));
            }
        }

        // Phosphor bloom + crisp core trace
        ctx.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(65, 56, 189, 248)), 5.0), geo);
        ctx.DrawGeometry(null, new Pen(Brush.Parse("#7DD3FC"), 1.6), geo);
    }

    private void DrawPianoRoll(DrawingContext ctx, Rect r)
    {
        ctx.DrawRectangle(Brush.Parse("#0D121B"), new Pen(Brush.Parse("#1E293B"), 1), new RoundedRect(r, 6));
        using var clip = ctx.PushClip(r);

        double windowSec = 4.0;
        double tMin = _currentSec - windowSec * 0.35;
        double tMax = _currentSec + windowSec * 0.65;
        double playheadX = r.X + r.Width * 0.35;

        for (int i = 0; i < _timeline.Count; i++)
        {
            var ev = _timeline[i];
            if (ev.EndSec < tMin || ev.StartSec > tMax)
                continue;

            double x0 = r.X + ((ev.StartSec - tMin) / windowSec) * r.Width;
            double x1 = r.X + ((ev.EndSec - tMin) / windowSec) * r.Width;
            double barW = Math.Max(3.0, x1 - x0);
            double normPitch = Math.Clamp((ev.Pitch - 24) / 72.0, 0.0, 1.0);
            double y = r.Bottom - 6 - normPitch * (r.Height - 12);

            var col = VoiceColors[Math.Abs(ev.VoiceIdx) % VoiceColors.Length];
            bool isPlaying = ev.StartSec <= _currentSec && _currentSec <= ev.EndSec;
            byte alpha = isPlaying ? (byte)255 : (byte)155;
            var barBrush = new SolidColorBrush(Color.FromArgb(alpha, col.R, col.G, col.B));
            ctx.DrawRectangle(barBrush, null, new RoundedRect(new Rect(x0, y - 2.5, barW, 5), 2));
        }

        ctx.DrawLine(new Pen(Brush.Parse("#F8FAFC"), 1.5), new Point(playheadX, r.Y + 2), new Point(playheadX, r.Bottom - 2));
    }

    private void DrawSpectrum(DrawingContext ctx, Rect r)
    {
        ctx.DrawRectangle(Brush.Parse("#0D121B"), new Pen(Brush.Parse("#1E293B"), 1), new RoundedRect(r, 6));
        int n = _smoothBins.Length;
        double gap = 2.0;
        double barW = Math.Max(2.0, (r.Width - 8 - gap * (n - 1)) / n);

        for (int i = 0; i < n; i++)
        {
            double mag = Math.Clamp(_smoothBins[i], 0.0, 1.0);
            double bh = Math.Max(2.0, mag * (r.Height - 6));
            double x = r.X + 4 + i * (barW + gap);
            double y = r.Bottom - 3 - bh;
            double frac = i / (double)Math.Max(1, n - 1);
            byte rCol = (byte)(56 + frac * 176);
            byte gCol = (byte)(189 - frac * 68);
            byte bCol = (byte)(248 - frac * 15);
            var brush = new SolidColorBrush(Color.FromArgb(220, rCol, gCol, bCol));
            ctx.DrawRectangle(brush, null, new RoundedRect(new Rect(x, y, barW, bh), 2));
        }
    }

    private static string FormatMidiNote(int pitch)
    {
        int p = Math.Clamp(pitch, 0, 127);
        return $"{NoteNames[p % 12]}{(p / 12) - 1}";
    }

    private static string FormatWave(byte wave) => (wave & 0xF0) switch
    {
        0x80 => "NOI",
        0x40 => "PUL",
        0x20 => "SAW",
        0x10 => "TRI",
        0x30 => "T+S",
        0x50 => "T+P",
        0x60 => "S+P",
        _ => "SID"
    };
}
