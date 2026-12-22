using System;
using System.Collections.Generic;
using System.ComponentModel;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using ChipForge.Core;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Controls;

/// <summary>
/// Full-featured FL-Studio-inspired Piano Roll control with left piano keyboard (C2..C7),
/// bar/strophe ruler synced to the Playlist, Ghost Notes for non-focused voices, and live playhead.
/// </summary>
public sealed class PianoRollControl : WidgetBase
{
    public const double LeftGutterWidth = TimelinePlaylistControl.TrackHeaderWidth; // 178px exact alignment with Playlist!
    public const double KeyColWidth = 54.0;
    public const double KeyStartX = LeftGutterWidth - KeyColWidth;
    public const double RulerHeight = 24.0;

    public int MinPitch { get; private set; } = 36; // dynamic, defaults to C2
    public int MaxPitch { get; private set; } = 96; // dynamic, defaults to C7
    public int PitchCount => Math.Max(1, MaxPitch - MinPitch + 1);

    private static readonly IImmutableSolidColorBrush BgDark = new ImmutableSolidColorBrush(Color.Parse("#0E1218"));
    private static readonly IImmutableSolidColorBrush RowWhiteKey = new ImmutableSolidColorBrush(Color.Parse("#141923"));
    private static readonly IImmutableSolidColorBrush RowBlackKey = new ImmutableSolidColorBrush(Color.Parse("#10141C"));
    private static readonly IImmutableSolidColorBrush KeyWhite = new ImmutableSolidColorBrush(Color.Parse("#232A36"));
    private static readonly IImmutableSolidColorBrush KeyBlack = new ImmutableSolidColorBrush(Color.Parse("#0E1218"));
    private static readonly IImmutableSolidColorBrush GridWeak = new ImmutableSolidColorBrush(Color.Parse("#1C222E"));
    private static readonly IImmutableSolidColorBrush GridOctave = new ImmutableSolidColorBrush(Color.Parse("#2D3648"));
    private static readonly IImmutableSolidColorBrush GridStrophe = new ImmutableSolidColorBrush(Color.Parse("#4B5568"));
    private static readonly IImmutableSolidColorBrush LoopFill = new ImmutableSolidColorBrush(Color.FromArgb(44, 0xFF, 0x9F, 0x2E));
    private static readonly IImmutableSolidColorBrush PlayheadBrush = new ImmutableSolidColorBrush(Color.Parse("#FF9F2E"));
    private static readonly IImmutableSolidColorBrush NoteTextDark = new ImmutableSolidColorBrush(Color.Parse("#0B0E14"));
    private static readonly IImmutableSolidColorBrush RulerBg = new ImmutableSolidColorBrush(Color.Parse("#161B24"));
    private static readonly IImmutableSolidColorBrush LegendBg = new ImmutableSolidColorBrush(Color.Parse("#131720"));
    private static readonly IImmutableSolidColorBrush CanvasTextFg = new ImmutableSolidColorBrush(Color.Parse("#E6E9EF"));
    private static readonly IImmutableSolidColorBrush CanvasLabelFg = new ImmutableSolidColorBrush(Color.Parse("#9AA6BA"));

    // Studio Light palette
    private static readonly IImmutableSolidColorBrush LtBgDark = new ImmutableSolidColorBrush(Color.Parse("#F5F7FA"));
    private static readonly IImmutableSolidColorBrush LtRowWhiteKey = new ImmutableSolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IImmutableSolidColorBrush LtRowBlackKey = new ImmutableSolidColorBrush(Color.Parse("#F0F3F8"));
    private static readonly IImmutableSolidColorBrush LtKeyWhite = new ImmutableSolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IImmutableSolidColorBrush LtKeyBlack = new ImmutableSolidColorBrush(Color.Parse("#2E3543"));
    private static readonly IImmutableSolidColorBrush LtGridWeak = new ImmutableSolidColorBrush(Color.Parse("#E4E9F1"));
    private static readonly IImmutableSolidColorBrush LtGridOctave = new ImmutableSolidColorBrush(Color.Parse("#C5CEDC"));
    private static readonly IImmutableSolidColorBrush LtGridStrophe = new ImmutableSolidColorBrush(Color.Parse("#94A3B8"));
    private static readonly IImmutableSolidColorBrush LtRulerBg = new ImmutableSolidColorBrush(Color.Parse("#EAEEF4"));
    private static readonly IImmutableSolidColorBrush LtLegendBg = new ImmutableSolidColorBrush(Color.Parse("#F3F5F9"));
    private static readonly IImmutableSolidColorBrush LtTextFg = new ImmutableSolidColorBrush(Color.Parse("#181C23"));
    private static readonly IImmutableSolidColorBrush LtLabelFg = new ImmutableSolidColorBrush(Color.Parse("#475062"));
    private static readonly IImmutableSolidColorBrush LtNoteText = new ImmutableSolidColorBrush(Color.Parse("#FFFFFF"));

    private static readonly IImmutableSolidColorBrush[] VoiceGhostBrushes = CreateVoiceBrushes(48);
    private static readonly IImmutableSolidColorBrush[] VoiceNormalBrushes = CreateVoiceBrushes(215);
    private static readonly IImmutableSolidColorBrush[] VoiceSoundingBrushes = CreateVoiceBrushes(255);
    private static readonly IImmutableSolidColorBrush[] VoiceLegendHiddenBrushes = CreateVoiceBrushes(28);
    private static readonly IImmutableSolidColorBrush[] VoiceLegendDimBrushes = CreateVoiceBrushes(75);
    private static readonly IImmutableSolidColorBrush[] VoiceLegendActiveBrushes = CreateVoiceBrushes(230);
    private static readonly IImmutableSolidColorBrush[] VoiceLegendFocusBgBrushes = CreateVoiceBrushes(40);
    private static readonly IImmutableSolidColorBrush[] LtVoiceGhostBrushes = CreateVoiceBrushes(64, darken: true);
    private static readonly IImmutableSolidColorBrush[] LtVoiceNormalBrushes = CreateVoiceBrushes(230, darken: true);
    private static readonly IImmutableSolidColorBrush[] LtVoiceSoundingBrushes = CreateVoiceBrushes(255, darken: true);
    private static readonly IImmutableSolidColorBrush[] LtVoiceLegendActiveBrushes = CreateVoiceBrushes(240, darken: true);

    private static readonly string[] NoteNames = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
    private static readonly string[] MidiNoteLabels = CreateMidiNoteLabels();
    private static readonly string[] OctaveLabels = ["C-1", "C0", "C1", "C2", "C3", "C4", "C5", "C6", "C7", "C8", "C9"];
    private static readonly string[] LegendVoiceLabels = CreateLegendLabels(hidden: false);
    private static readonly string[] LegendVoiceHiddenLabels = CreateLegendLabels(hidden: true);
    private static readonly string[] FocusVoiceTags = ["PIANO ROLL · V1", "PIANO ROLL · V2", "PIANO ROLL · V3", "PIANO ROLL · V4", "PIANO ROLL · V5", "PIANO ROLL · V6", "PIANO ROLL · V7", "PIANO ROLL · V8", "PIANO ROLL · V9"];

    private static IImmutableSolidColorBrush[] CreateVoiceBrushes(byte alpha, bool darken = false)
    {
        var arr = new IImmutableSolidColorBrush[9];
        for (int i = 0; i < arr.Length; i++)
        {
            var c = Catalog.TraceColor(i);
            byte r = darken ? (byte)(c.R * 0.72) : c.R;
            byte g = darken ? (byte)(c.G * 0.72) : c.G;
            byte b = darken ? (byte)(c.B * 0.72) : c.B;
            arr[i] = new ImmutableSolidColorBrush(Color.FromArgb(alpha, r, g, b));
        }
        return arr;
    }

    private static string[] CreateMidiNoteLabels()
    {
        var arr = new string[128];
        for (int p = 0; p < 128; p++)
            arr[p] = $"{NoteNames[p % 12]}{(p / 12) - 1}";
        return arr;
    }

    private static string[] CreateLegendLabels(bool hidden)
    {
        var arr = new string[9];
        for (int v = 0; v < 9; v++)
            arr[v] = hidden ? $"SID {(v / 3) + 1} · V{(v % 3) + 1} ×" : $"SID {(v / 3) + 1} · V{(v % 3) + 1}";
        return arr;
    }

    private static int VoiceColorIdx(int voiceIdx) => ((voiceIdx % 9) + 9) % 9;

    private IReadOnlyList<PreviewNoteEvent> _notes = [];
    private int _stropheCount = 1;
    private int _barsPerStrophe = 8;
    private double _barDurationSec = 2.0;
    private double _totalSec = 16.0;
    private double _barWidth = 48.0;
    private double _noteHeight = 11.0;
    private double _scrollX;
    private double _scrollY;
    private int _focusedVoice = -1; // -1 = all voices full brightness
    private bool _showGhostNotes = true;
    private readonly HashSet<int> _hiddenVoices = [];
    private double _positionSec;
    private double _loopStartSec;
    private double _loopEndSec;

    private bool _draggingLoop;
    private int _loopAnchorBar = -1;

    private enum NoteEditDrag { None, MovePitch, ResizeEnd }
    private NoteEditDrag _noteDrag = NoteEditDrag.None;
    private PreviewNoteEvent? _dragNote;
    private int _dragTargetPitch;
    private double _dragTargetEndSec;

    public bool IsEditMode { get; set; }

    public event Action<double>? SeekRequested;
    public event Action<double, double>? LoopRangeRequested;
    public event Action? LoopClearRequested;
    public event Action<int>? VoiceFocusClicked; // -1 = all, 0..8 = V1..V9
    public event Action<int, double, int>? NoteDrawRequested; // voiceIdx, timeSec, midiPitch
    public event Action<int, double, int>? NoteDeleteRequested; // voiceIdx, timeSec, midiPitch
    public event Action<int, double, double>? NoteResizeRequested; // voiceIdx, startSec, newEndSec
    public event Action<int, double, int, int>? NoteMovePitchRequested; // voiceIdx, startSec, oldPitch, newPitch

    public double BarWidth
    {
        get => _barWidth;
        set
        {
            double clamped = Math.Clamp(value, 16.0, 420.0);
            if (Math.Abs(_barWidth - clamped) < 0.05) return;
            _barWidth = clamped;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    public double NoteHeight
    {
        get => _noteHeight;
        set
        {
            double clamped = Math.Clamp(value, 6.0, 34.0);
            if (Math.Abs(_noteHeight - clamped) < 0.05) return;
            _noteHeight = clamped;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    public void SetScrollOffset(double x, double y)
    {
        if (Math.Abs(_scrollX - x) < 0.5 && Math.Abs(_scrollY - y) < 0.5) return;
        _scrollX = Math.Max(0, x);
        _scrollY = Math.Max(0, y);
        InvalidateVisual();
    }

    public int FocusedVoice
    {
        get => _focusedVoice;
        set { if (_focusedVoice == value) return; _focusedVoice = value; InvalidateVisual(); }
    }

    public bool ShowGhostNotes
    {
        get => _showGhostNotes;
        set { if (_showGhostNotes == value) return; _showGhostNotes = value; InvalidateVisual(); }
    }

    public int TotalBars => Math.Max(1, _stropheCount * _barsPerStrophe);

    public PianoRollControl()
    {
        ClipToBounds = true;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Loc.Instance.PropertyChanged += OnLocaleChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLocaleChanged(object? sender, PropertyChangedEventArgs e) => InvalidateVisual();

    public void SetData(
        IReadOnlyList<PreviewNoteEvent> notes,
        int stropheCount,
        int barsPerStrophe,
        double barDurationSec,
        double totalSec)
    {
        _notes = notes;
        _stropheCount = Math.Max(1, stropheCount);
        _barsPerStrophe = Math.Max(1, barsPerStrophe);
        _barDurationSec = Math.Max(0.2, barDurationSec);
        _totalSec = Math.Max(_barDurationSec, totalSec);

        if (notes.Count > 0)
        {
            int lo = 127;
            int hi = 0;
            for (int i = 0; i < notes.Count; i++)
            {
                int p = notes[i].Pitch;
                if (p < lo) lo = p;
                if (p > hi) hi = p;
            }
            int minP = Math.Clamp(lo - 4, 12, 96);
            int maxP = Math.Clamp(hi + 4, 36, 114);
            if (maxP - minP < 24)
            {
                int mid = (minP + maxP) / 2;
                minP = Math.Clamp(mid - 12, 12, 90);
                maxP = Math.Clamp(minP + 24, 36, 114);
            }
            MinPitch = minP;
            MaxPitch = maxP;
        }
        else
        {
            MinPitch = 36;
            MaxPitch = 96;
        }

        InvalidateMeasure();
        InvalidateVisual();
    }

    public void UpdatePlayback(double positionSec, double loopStartSec, double loopEndSec)
    {
        bool changed = Math.Abs(_positionSec - positionSec) > 0.005
            || Math.Abs(_loopStartSec - loopStartSec) > 0.005
            || Math.Abs(_loopEndSec - loopEndSec) > 0.005;
        if (!changed) return;
        _positionSec = positionSec;
        _loopStartSec = loopStartSec;
        _loopEndSec = loopEndSec;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = LeftGutterWidth + TotalBars * _barWidth + 16;
        double h = RulerHeight + PitchCount * _noteHeight;
        return new Size(Math.Max(w, double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width), h);
    }

    private static bool IsBlackKey(int pitch) => (pitch % 12) is 1 or 3 or 6 or 8 or 10;

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        double width = Bounds.Width;
        double height = Bounds.Height;
        if (width <= 0 || height <= 0) return;

        bool isLight = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light;
        var bgDark = isLight ? LtBgDark : BgDark;
        var rowWhiteKey = isLight ? LtRowWhiteKey : RowWhiteKey;
        var rowBlackKey = isLight ? LtRowBlackKey : RowBlackKey;
        var keyWhite = isLight ? LtKeyWhite : KeyWhite;
        var keyBlack = isLight ? LtKeyBlack : KeyBlack;
        var gridWeak = isLight ? LtGridWeak : GridWeak;
        var gridOctave = isLight ? LtGridOctave : GridOctave;
        var gridStrophe = isLight ? LtGridStrophe : GridStrophe;
        var rulerBg = isLight ? LtRulerBg : RulerBg;
        var legendBg = isLight ? LtLegendBg : LegendBg;
        var textFg = isLight ? LtTextFg : CanvasTextFg;
        var labelFg = isLight ? LtLabelFg : CanvasLabelFg;
        var noteTextBrush = isLight ? LtNoteText : NoteTextDark;
        var ghostBrushes = isLight ? LtVoiceGhostBrushes : VoiceGhostBrushes;
        var normalBrushes = isLight ? LtVoiceNormalBrushes : VoiceNormalBrushes;
        var soundingBrushes = isLight ? LtVoiceSoundingBrushes : VoiceSoundingBrushes;
        var legendActiveBrushes = isLight ? LtVoiceLegendActiveBrushes : VoiceLegendActiveBrushes;

        ctx.FillRectangle(bgDark, new Rect(0, 0, width, height));

        int totalBars = TotalBars;
        double gridW = totalBars * _barWidth;
        double sxPin = _scrollX;
        double syPin = _scrollY;
        double gridVisW = Math.Max(0, width - LeftGutterWidth);

        // 1. Horizontal pitch lanes (scrolled grid background)
        for (int p = MaxPitch; p >= MinPitch; p--)
        {
            int idx = MaxPitch - p;
            double y = RulerHeight + idx * _noteHeight;
            if (y > height) break;
            bool black = IsBlackKey(p);
            if (gridVisW > 0)
                ctx.FillRectangle(black ? rowBlackKey : rowWhiteKey, new Rect(LeftGutterWidth, y, gridVisW, _noteHeight));
            if (p % 12 == 0)
                ctx.DrawLine(Pen(gridOctave, 1), new Point(LeftGutterWidth, y + _noteHeight), new Point(width, y + _noteHeight));
            else
                ctx.DrawLine(Pen(gridWeak, 0.5), new Point(LeftGutterWidth, y + _noteHeight), new Point(width, y + _noteHeight));
        }

        // 2. Vertical bar grid lines
        for (int g = 0; g < totalBars; g++)
        {
            double bx = LeftGutterWidth + g * _barWidth;
            if (bx + _barWidth < sxPin + LeftGutterWidth) continue;
            if (bx > width) break;
            int s = g / _barsPerStrophe;
            int b = g % _barsPerStrophe;
            bool isStropheStart = b == 0 && s > 0;

            ctx.DrawLine(
                Pen(isStropheStart ? gridStrophe : gridWeak, isStropheStart ? 1.5 : 1.0),
                new Point(bx, RulerHeight),
                new Point(bx, height));

            if (_barWidth >= 56)
            {
                int divs = _barWidth >= 140 ? 8 : 4;
                double sub = _barWidth / divs;
                for (int q = 1; q < divs; q++)
                    ctx.DrawLine(Pen(gridWeak, 0.5), new Point(bx + q * sub, RulerHeight), new Point(bx + q * sub, height));
            }
        }

        // 3. Notes (2 passes: Ghost Notes first, Focused Notes on top!)
        if (_notes.Count > 0 && _totalSec > 0)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                bool drawingFocusedPass = pass == 1;
                for (int i = 0; i < _notes.Count; i++)
                {
                    var n = _notes[i];
                    if (n.Pitch < MinPitch || n.Pitch > MaxPitch) continue;
                    if (_hiddenVoices.Contains(n.VoiceIdx)) continue;

                    bool isFocused = _focusedVoice < 0 || n.VoiceIdx == _focusedVoice;
                    if (isFocused != drawingFocusedPass) continue;
                    if (!isFocused && !_showGhostNotes) continue;

                    double nx0 = LeftGutterWidth + (n.StartSec / _totalSec) * gridW;
                    double nx1 = LeftGutterWidth + (n.EndSec / _totalSec) * gridW;
                    if (nx1 < sxPin + LeftGutterWidth || nx0 > width) continue;

                    double nw = Math.Max(3.0, nx1 - nx0 - 0.8);
                    double ny = RulerHeight + (MaxPitch - n.Pitch) * _noteHeight + 1.0;
                    double nh = Math.Max(3.0, _noteHeight - 2.0);
                    var rect = new Rect(nx0, ny, nw, nh);

                    int vci = VoiceColorIdx(n.VoiceIdx);
                    bool isSoundingNow = _positionSec >= n.StartSec && _positionSec <= n.EndSec;

                    if (n.PitchCurve is { Length: >= 2 } curve)
                    {
                        var baseBrush = !isFocused ? ghostBrushes[vci] : (isSoundingNow ? soundingBrushes[vci] : normalBrushes[vci]);
                        double ribbonThick = Math.Clamp(nh * 0.65, 2.4, 9.0);
                        // Ghost anchor bar at nominal MIDI note-on pitch so the musical grid remains readable.
                        if (isFocused)
                        {
                            var anchorBrush = new ImmutableSolidColorBrush(Color.FromArgb(56,
                                ((ISolidColorBrush)baseBrush).Color.R,
                                ((ISolidColorBrush)baseBrush).Color.G,
                                ((ISolidColorBrush)baseBrush).Color.B));
                            ctx.FillRectangle(anchorBrush, rect, 2);
                        }

                        var geo = new StreamGeometry();
                        using (var gc = geo.Open())
                        {
                            for (int pi = 0; pi < curve.Length; pi++)
                            {
                                double pxPt = LeftGutterWidth + ((n.StartSec + curve[pi].OffsetSec) / _totalSec) * gridW;
                                double pyPt = RulerHeight + (MaxPitch - curve[pi].PitchFloat + 0.5) * _noteHeight;
                                if (pi == 0)
                                    gc.BeginFigure(new Point(pxPt, pyPt), isFilled: false);
                                else
                                    gc.LineTo(new Point(pxPt, pyPt));
                            }
                            gc.EndFigure(isClosed: false);
                        }

                        if (isFocused && isSoundingNow)
                            ctx.DrawGeometry(null, new ImmutablePen(textFg, ribbonThick + 1.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geo);
                        ctx.DrawGeometry(null, new ImmutablePen(baseBrush, ribbonThick, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geo);

                        if (isFocused && nw >= 26 && _noteHeight >= 10)
                        {
                            string nName = MidiNoteLabels[Math.Clamp(n.Pitch, 0, 127)];
                            var nft = GetText(nName, noteTextBrush, Math.Min(9, _noteHeight - 2), mono: true, bold: true);
                            if (nft.Width + 4 <= nw)
                                ctx.DrawText(nft, new Point(rect.X + 3, rect.Y + (rect.Height - nft.Height) * 0.5));
                        }
                    }
                    else if (!isFocused)
                    {
                        ctx.FillRectangle(ghostBrushes[vci], rect, 2);
                    }
                    else
                    {
                        ctx.FillRectangle(isSoundingNow ? soundingBrushes[vci] : normalBrushes[vci], rect, 2);
                        if (isSoundingNow)
                            ctx.DrawRectangle(Pen(textFg, 1.2), rect, 2);

                        if (nw >= 26 && _noteHeight >= 10)
                        {
                            string nName = MidiNoteLabels[Math.Clamp(n.Pitch, 0, 127)];
                            var nft = GetText(nName, noteTextBrush, Math.Min(9, _noteHeight - 2), mono: true, bold: true);
                            if (nft.Width + 4 <= nw)
                                ctx.DrawText(nft, new Point(rect.X + 3, rect.Y + (rect.Height - nft.Height) * 0.5));
                        }
                    }
                }
            }
        }

        // 4. Sticky Top Bar Ruler (pinned at syPin)
        ctx.FillRectangle(rulerBg, new Rect(0, syPin, width, RulerHeight));
        for (int g = 0; g < totalBars; g++)
        {
            double bx = LeftGutterWidth + g * _barWidth;
            if (bx + _barWidth < sxPin + LeftGutterWidth) continue;
            if (bx > width) break;
            int s = g / _barsPerStrophe;
            int b = g % _barsPerStrophe;
            bool isStropheStart = b == 0 && s > 0;
            ctx.DrawLine(Pen(isStropheStart ? gridStrophe : gridWeak, isStropheStart ? 1.5 : 1.0), new Point(bx, syPin), new Point(bx, syPin + RulerHeight));
            if (b == 0 || _barWidth >= 30 || b % 2 == 0)
            {
                string txt = b == 0 ? $"S{s + 1}·{b + 1}" : $"{b + 1}";
                var ft = GetText(txt, b == 0 ? textFg : labelFg, 9.5, mono: true, bold: b == 0);
                ctx.DrawText(ft, new Point(bx + 4, syPin + (RulerHeight - ft.Height) * 0.5));
            }
        }

        if (_loopEndSec > _loopStartSec + 0.05 && _totalSec > 0)
        {
            double lx0 = LeftGutterWidth + (_loopStartSec / _totalSec) * gridW;
            double lx1 = LeftGutterWidth + (_loopEndSec / _totalSec) * gridW;
            ctx.FillRectangle(LoopFill, new Rect(lx0, syPin, Math.Max(2, lx1 - lx0), RulerHeight));
            ctx.DrawLine(Pen(PlayheadBrush, 2), new Point(lx0, syPin + 1), new Point(lx1, syPin + 1));
        }

        // Playhead
        if (_totalSec > 0 && _positionSec >= 0)
        {
            double px = LeftGutterWidth + Math.Clamp(_positionSec / _totalSec, 0.0, 1.0) * gridW;
            if (px >= sxPin + LeftGutterWidth)
                ctx.DrawLine(Pen(PlayheadBrush, 1.8), new Point(px, syPin), new Point(px, height));
        }

        // 5. Sticky Left Gutter (SID-STIMMEN Legend + Piano Keyboard, pinned horizontally at sxPin)
        double gutterBodyH = Math.Max(0, height - RulerHeight);
        ctx.FillRectangle(legendBg, new Rect(sxPin, RulerHeight, Math.Max(0, KeyStartX), gutterBodyH));
        ctx.FillRectangle(isLight ? gridOctave : bgDark, new Rect(sxPin + KeyStartX, RulerHeight, KeyColWidth, gutterBodyH));

        double keyH = Math.Max(0.5, _noteHeight - 0.5);
        for (int p = MaxPitch; p >= MinPitch; p--)
        {
            int idx = MaxPitch - p;
            double y = RulerHeight + idx * _noteHeight;
            if (y > height) break;
            bool black = IsBlackKey(p);
            ctx.FillRectangle(black ? keyBlack : keyWhite, new Rect(sxPin + KeyStartX + 1, y, Math.Max(0, KeyColWidth - 2), keyH));
            if (p % 12 == 0)
            {
                int octIdx = Math.Clamp(p / 12, 0, OctaveLabels.Length - 1);
                var lbl = GetText(OctaveLabels[octIdx], textFg, Math.Min(9.5, _noteHeight - 1), mono: true, bold: true);
                ctx.DrawText(lbl, new Point(sxPin + LeftGutterWidth - lbl.Width - 6, y + (_noteHeight - lbl.Height) * 0.5));
                ctx.DrawLine(Pen(gridOctave, 1), new Point(sxPin + KeyStartX, y + _noteHeight), new Point(sxPin + LeftGutterWidth, y + _noteHeight));
            }
        }

        // Clickable SID-VOICES legend pinned at (sxPin, syPin + RulerHeight)
        double legY = syPin + RulerHeight + 10;
        var legHdr = GetText(Loc.Instance["PianoRollVoicesHdr"], labelFg, 9, mono: true, bold: true);
        ctx.DrawText(legHdr, new Point(sxPin + 10, legY));
        var legSub = GetText(Loc.Instance["PianoRollVoicesSub"], labelFg, 8, mono: true);
        ctx.DrawText(legSub, new Point(sxPin + 10, legY + 12));
        legY += 26;
        for (int v = 0; v < 9 && legY + 14 < height; v++)
        {
            bool hidden = _hiddenVoices.Contains(v);
            bool activeV = !hidden && (_focusedVoice < 0 || _focusedVoice == v);
            var dotBrush = hidden
                ? VoiceLegendHiddenBrushes[v]
                : (activeV ? legendActiveBrushes[v] : VoiceLegendDimBrushes[v]);
            if (_focusedVoice == v)
                ctx.FillRectangle(VoiceLegendFocusBgBrushes[v], new Rect(sxPin + 6, legY - 1, Math.Max(0, KeyStartX - 12), 16), 3);
            ctx.FillRectangle(dotBrush, new Rect(sxPin + 10, legY + 3, 8, 8), 2);
            string label = hidden ? LegendVoiceHiddenLabels[v] : LegendVoiceLabels[v];
            var vTxt = GetText(label, hidden ? gridStrophe : (activeV ? textFg : labelFg), 9.5, mono: true, bold: _focusedVoice == v);
            ctx.DrawText(vTxt, new Point(sxPin + 24, legY));
            legY += 17;
        }

        // Sticky top-left corner box
        ctx.FillRectangle(rulerBg, new Rect(sxPin, syPin, LeftGutterWidth, RulerHeight));
        string focusTag = _focusedVoice >= 0 && _focusedVoice < FocusVoiceTags.Length
            ? FocusVoiceTags[_focusedVoice]
            : (_focusedVoice >= 0 ? $"PIANO ROLL · V{_focusedVoice + 1}" : Loc.Instance["PianoRollAllVoicesTag"]);
        var prLbl = GetText(focusTag, labelFg, 9.5, mono: true, bold: true);
        ctx.DrawText(prLbl, new Point(sxPin + 10, syPin + (RulerHeight - prLbl.Height) * 0.5));
        ctx.DrawLine(Pen(gridOctave, 1), new Point(sxPin + KeyStartX, syPin + RulerHeight), new Point(sxPin + KeyStartX, height));
        ctx.DrawLine(Pen(gridStrophe, 1), new Point(sxPin + LeftGutterWidth, syPin), new Point(sxPin + LeftGutterWidth, height));
        ctx.DrawLine(Pen(gridOctave, 1), new Point(sxPin, syPin + RulerHeight), new Point(width, syPin + RulerHeight));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var pt = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;

        // Clickable SID-STIMMEN legend in sticky left gutter: Left = Focus, Right = Hide/Unhide
        if (pt.X >= _scrollX && pt.X < _scrollX + KeyStartX)
        {
            double legStart = _scrollY + RulerHeight + 36;
            int vIdx = (int)((pt.Y - legStart) / 17.0);
            if (vIdx >= 0 && vIdx < 9)
            {
                if (props.IsRightButtonPressed)
                {
                    if (!_hiddenVoices.Add(vIdx))
                        _hiddenVoices.Remove(vIdx);
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }
                if (props.IsLeftButtonPressed)
                {
                    int next = _focusedVoice == vIdx ? -1 : vIdx;
                    VoiceFocusClicked?.Invoke(next);
                    e.Handled = true;
                    return;
                }
            }
            return;
        }

        if (pt.X < _scrollX + LeftGutterWidth || _totalSec <= 0) return;

        int gBar = Math.Clamp((int)((pt.X - LeftGutterWidth) / _barWidth), 0, TotalBars - 1);
        if (pt.Y < _scrollY + RulerHeight && props.IsRightButtonPressed)
        {
            _draggingLoop = true;
            _loopAnchorBar = gBar;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        // Bidirectional Piano-Roll Editing when Edit mode is enabled
        if (IsEditMode && pt.Y >= _scrollY + RulerHeight)
        {
            double sec = Math.Clamp((pt.X - LeftGutterWidth) / (TotalBars * _barWidth) * _totalSec, 0, _totalSec);
            int pitch = Math.Clamp(MaxPitch - (int)((pt.Y - RulerHeight) / _noteHeight), MinPitch, MaxPitch);

            if (props.IsRightButtonPressed)
            {
                // Find clicked note near (sec, pitch)
                PreviewNoteEvent? hit = null;
                foreach (var n in _notes)
                {
                    if (_hiddenVoices.Contains(n.VoiceIdx)) continue;
                    if (_focusedVoice >= 0 && n.VoiceIdx != _focusedVoice) continue;
                    if (n.Pitch == pitch && sec >= n.StartSec - 0.08 && sec <= n.EndSec + 0.08)
                    {
                        hit = n;
                        break;
                    }
                }
                if (hit is not null)
                    NoteDeleteRequested?.Invoke(hit.VoiceIdx, hit.StartSec, hit.Pitch);
                else
                    NoteDeleteRequested?.Invoke(_focusedVoice >= 0 ? _focusedVoice : 0, sec, pitch);
                e.Handled = true;
                return;
            }

            if (props.IsLeftButtonPressed)
            {
                // Check if clicking an existing note to resize (right edge) or drag pitch (body)
                PreviewNoteEvent? hit = null;
                foreach (var n in _notes)
                {
                    if (_hiddenVoices.Contains(n.VoiceIdx)) continue;
                    if (_focusedVoice >= 0 && n.VoiceIdx != _focusedVoice) continue;
                    if (n.Pitch == pitch && sec >= n.StartSec - 0.04 && sec <= n.EndSec + 0.06)
                    {
                        hit = n;
                        break;
                    }
                }
                if (hit is not null)
                {
                    double xEnd = LeftGutterWidth + (hit.EndSec / _totalSec) * (TotalBars * _barWidth);
                    _dragNote = hit;
                    _dragTargetPitch = hit.Pitch;
                    _dragTargetEndSec = hit.EndSec;
                    _noteDrag = (xEnd - pt.X) <= 9.0 ? NoteEditDrag.ResizeEnd : NoteEditDrag.MovePitch;
                    e.Pointer.Capture(this);
                    e.Handled = true;
                    return;
                }

                int targetVoice = _focusedVoice >= 0 ? _focusedVoice : 0;
                NoteDrawRequested?.Invoke(targetVoice, sec, pitch);
                e.Handled = true;
                return;
            }
        }

        if (props.IsLeftButtonPressed)
        {
            double sec = Math.Clamp((pt.X - LeftGutterWidth) / (TotalBars * _barWidth) * _totalSec, 0, _totalSec);
            SeekRequested?.Invoke(sec);
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pt = e.GetPosition(this);
        if (_noteDrag != NoteEditDrag.None && _dragNote is not null && _totalSec > 0)
        {
            if (_noteDrag == NoteEditDrag.MovePitch)
                _dragTargetPitch = Math.Clamp(MaxPitch - (int)((pt.Y - RulerHeight) / _noteHeight), MinPitch, MaxPitch);
            else if (_noteDrag == NoteEditDrag.ResizeEnd)
                _dragTargetEndSec = Math.Clamp((pt.X - LeftGutterWidth) / (TotalBars * _barWidth) * _totalSec, _dragNote.StartSec + 0.05, _totalSec);
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (!_draggingLoop || _loopAnchorBar < 0) return;
        int gBar = Math.Clamp((int)((pt.X - LeftGutterWidth) / _barWidth), 0, TotalBars - 1);
        int g0 = Math.Min(_loopAnchorBar, gBar);
        int g1 = Math.Max(_loopAnchorBar, gBar) + 1;
        LoopRangeRequested?.Invoke(g0 * _barDurationSec, g1 * _barDurationSec);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_noteDrag != NoteEditDrag.None && _dragNote is not null)
        {
            var note = _dragNote;
            var mode = _noteDrag;
            _noteDrag = NoteEditDrag.None;
            _dragNote = null;
            e.Pointer.Capture(null);

            if (mode == NoteEditDrag.MovePitch && _dragTargetPitch != note.Pitch)
                NoteMovePitchRequested?.Invoke(note.VoiceIdx, note.StartSec, note.Pitch, _dragTargetPitch);
            else if (mode == NoteEditDrag.ResizeEnd && Math.Abs(_dragTargetEndSec - note.EndSec) > 0.03)
                NoteResizeRequested?.Invoke(note.VoiceIdx, note.StartSec, _dragTargetEndSec);

            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (_draggingLoop)
        {
            var pt = e.GetPosition(this);
            int gBar = Math.Clamp((int)((pt.X - LeftGutterWidth) / _barWidth), 0, TotalBars - 1);
            if (gBar == _loopAnchorBar && _loopEndSec > _loopStartSec)
                LoopClearRequested?.Invoke();
            _draggingLoop = false;
            _loopAnchorBar = -1;
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }
}
