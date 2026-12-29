using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using ChipForge.Core;
using ChipForge.Gui.Controls;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui;

/// <summary>
/// Real-time SID2Video-inspired visualizer combining a phosphor-glow oscilloscope,
/// smooth FFT spectrum, scrolling piano-roll, and live per-voice note/waveform HUD.
/// </summary>
public sealed class SidVisualizerControl : WidgetBase
{
    private static readonly IImmutableSolidColorBrush CanvasBgBrush = new ImmutableSolidColorBrush(Color.Parse("#090C12"));
    private static readonly IImmutableSolidColorBrush PanelBgBrush = new ImmutableSolidColorBrush(Color.Parse("#0D121B"));
    private static readonly IImmutableSolidColorBrush PanelBorderBrush = new ImmutableSolidColorBrush(Color.Parse("#1E293B"));
    private static readonly IPen PanelBorderPen = new ImmutablePen(PanelBorderBrush, 1);

    private static readonly IImmutableSolidColorBrush HudInactiveBgBrush = new ImmutableSolidColorBrush(Color.FromArgb(20, 148, 163, 184));
    private static readonly IPen HudInactiveBorderPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(60, 71, 85, 105)), 1);
    private static readonly IImmutableSolidColorBrush HudInactiveTextBrush = new ImmutableSolidColorBrush(Color.Parse("#64748B"));

    private static readonly IPen ScopeBloomPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(65, 56, 189, 248)), 5.0);
    private static readonly IPen ScopeCorePen = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#7DD3FC")), 1.6);
    private static readonly IPen PlayheadPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#F8FAFC")), 1.5);

    private static readonly IImmutableSolidColorBrush[] VoiceHudBgBrushes = BuildVoiceBrushes(50);
    private static readonly IPen[] VoiceHudBorderPens = BuildVoiceBorderPens();
    private static readonly IImmutableSolidColorBrush[] VoiceNotePlayingBrushes = BuildVoiceBrushes(255);
    private static readonly IImmutableSolidColorBrush[] VoiceNoteIdleBrushes = BuildVoiceBrushes(155);
    private static readonly IImmutableSolidColorBrush[] SpectrumBarBrushes = BuildSpectrumBrushes(32);
    private static readonly string[] IdleVoiceLabels =
    [
        "V1: ---", "V2: ---", "V3: ---",
        "V4: ---", "V5: ---", "V6: ---",
        "V7: ---", "V8: ---", "V9: ---",
    ];

    private static IImmutableSolidColorBrush[] BuildVoiceBrushes(byte alpha)
    {
        var colors = Catalog.TraceColors;
        var arr = new IImmutableSolidColorBrush[colors.Length];
        for (int i = 0; i < colors.Length; i++)
        {
            var c = colors[i];
            arr[i] = new ImmutableSolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        }
        return arr;
    }

    private static IPen[] BuildVoiceBorderPens()
    {
        var colors = Catalog.TraceColors;
        var arr = new IPen[colors.Length];
        for (int i = 0; i < colors.Length; i++)
            arr[i] = new ImmutablePen(new ImmutableSolidColorBrush(colors[i]), 1);
        return arr;
    }

    private static IImmutableSolidColorBrush[] BuildSpectrumBrushes(int count)
    {
        var arr = new IImmutableSolidColorBrush[count];
        for (int i = 0; i < count; i++)
        {
            double frac = i / (double)Math.Max(1, count - 1);
            byte rCol = (byte)(56 + frac * 176);
            byte gCol = (byte)(189 - frac * 68);
            byte bCol = (byte)(248 - frac * 15);
            arr[i] = new ImmutableSolidColorBrush(Color.FromArgb(220, rCol, gCol, bCol));
        }
        return arr;
    }

    private readonly float[] _scope = new float[128];
    private readonly float[] _bins = new float[32];
    private readonly float[] _smoothBins = new float[32];
    private readonly PreviewNoteEvent?[] _activeByVoice = new PreviewNoteEvent?[9];
    private readonly (int Pitch, byte WaveMask, string? Label)[] _voiceLabelCache = InitVoiceLabelCache();
    private double _currentSec;
    private int _voiceCount = 3;
    private IReadOnlyList<PreviewNoteEvent> _timeline = [];

    private static (int Pitch, byte WaveMask, string? Label)[] InitVoiceLabelCache()
    {
        var arr = new (int, byte, string?)[9];
        Array.Fill(arr, (-1, (byte)0, (string?)null));
        return arr;
    }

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
        context.DrawRectangle(CanvasBgBrush, PanelBorderPen, bgRect);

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
        Array.Clear(_activeByVoice, 0, n);
        for (int i = 0; i < _timeline.Count; i++)
        {
            var ev = _timeline[i];
            if (ev.StartSec <= _currentSec && _currentSec <= ev.EndSec && ev.VoiceIdx >= 0 && ev.VoiceIdx < n)
            {
                _activeByVoice[ev.VoiceIdx] = ev;
            }
        }

        for (int v = 0; v < n; v++)
        {
            int colorIdx = v % VoiceHudBgBrushes.Length;
            var ev = _activeByVoice[v];
            string label;
            if (ev is not null)
            {
                ref var cached = ref _voiceLabelCache[v];
                if (cached.Label is null || cached.Pitch != ev.Pitch || cached.WaveMask != ev.WaveMask)
                {
                    cached = (ev.Pitch, ev.WaveMask, $"V{v + 1}: {FormatTrackerNote(ev.Pitch)} [{FormatWave(ev.WaveMask)}]");
                }
                label = cached.Label!;
            }
            else
            {
                label = IdleVoiceLabels[v];
            }

            var rect = new RoundedRect(new Rect(pad + v * cellW + 2, 4, Math.Max(20, cellW - 4), hudH - 4), 5);
            var bgBrush = ev is not null ? VoiceHudBgBrushes[colorIdx] : HudInactiveBgBrush;
            var borderPen = ev is not null ? VoiceHudBorderPens[colorIdx] : HudInactiveBorderPen;
            ctx.DrawRectangle(bgBrush, borderPen, rect);

            var ft = GetText(label, ev is not null ? Brushes.White : HudInactiveTextBrush, 10.5, mono: true, bold: true);
            ctx.DrawText(ft, new Point(rect.Rect.X + 6, rect.Rect.Y + 4));
        }
    }

    private void DrawOscilloscope(DrawingContext ctx, Rect r)
    {
        ctx.DrawRectangle(PanelBgBrush, PanelBorderPen, new RoundedRect(r, 6));
        double cy = r.Y + r.Height * 0.5;
        ctx.DrawLine(PanelBorderPen, new Point(r.X + 2, cy), new Point(r.Right - 2, cy));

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
        ctx.DrawGeometry(null, ScopeBloomPen, geo);
        ctx.DrawGeometry(null, ScopeCorePen, geo);
    }

    private void DrawPianoRoll(DrawingContext ctx, Rect r)
    {
        ctx.DrawRectangle(PanelBgBrush, PanelBorderPen, new RoundedRect(r, 6));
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

            int colorIdx = Math.Abs(ev.VoiceIdx) % VoiceNotePlayingBrushes.Length;
            bool isPlaying = ev.StartSec <= _currentSec && _currentSec <= ev.EndSec;
            var barBrush = isPlaying ? VoiceNotePlayingBrushes[colorIdx] : VoiceNoteIdleBrushes[colorIdx];
            ctx.DrawRectangle(barBrush, null, new RoundedRect(new Rect(x0, y - 2.5, barW, 5), 2));
        }

        ctx.DrawLine(PlayheadPen, new Point(playheadX, r.Y + 2), new Point(playheadX, r.Bottom - 2));
    }

    private void DrawSpectrum(DrawingContext ctx, Rect r)
    {
        ctx.DrawRectangle(PanelBgBrush, PanelBorderPen, new RoundedRect(r, 6));
        int n = _smoothBins.Length;
        double gap = 2.0;
        double barW = Math.Max(2.0, (r.Width - 8 - gap * (n - 1)) / n);

        for (int i = 0; i < n; i++)
        {
            double mag = Math.Clamp(_smoothBins[i], 0.0, 1.0);
            double bh = Math.Max(2.0, mag * (r.Height - 6));
            double x = r.X + 4 + i * (barW + gap);
            double y = r.Bottom - 3 - bh;
            ctx.DrawRectangle(SpectrumBarBrushes[i], null, new RoundedRect(new Rect(x, y, barW, bh), 2));
        }
    }
}
