using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

namespace Midi2Sid.Gui;

/// <summary>
/// Interactive 2-octave (+1 top C) piano keyboard control for auditioning SID instruments.
/// </summary>
public sealed class PianoKeyboardControl : Control
{
    private static readonly bool[] IsBlackSemitone =
        [false, true, false, true, false, false, true, false, true, false, true, false];

    private static readonly int[] WhiteSemitones = [0, 2, 4, 5, 7, 9, 11];

    private int _baseMidi = 48; // C3..C5 (25 keys)
    private int? _activeMidi;
    private int? _hoverMidi;
    private int? _pressedMidi;
    private DispatcherTimer? _flashTimer;

    public event Action<int>? NoteTriggered;
    public event Action<int>? NoteReleased;

    public int BaseMidi
    {
        get => _baseMidi;
        set
        {
            int clamped = Math.Clamp(value, 24, 72);
            if (_baseMidi != clamped)
            {
                _baseMidi = clamped;
                InvalidateVisual();
            }
        }
    }

    public string RangeLabel => $"{FormatNote(_baseMidi)}–{FormatNote(_baseMidi + 24)}";

    public PianoKeyboardControl()
    {
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    public void HighlightMidi(int midi, bool autoClear = true)
    {
        _activeMidi = midi;
        InvalidateVisual();
        _flashTimer?.Stop();
        if (autoClear)
        {
            _flashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
            _flashTimer.Tick += (_, _) =>
            {
                _flashTimer?.Stop();
                _activeMidi = null;
                InvalidateVisual();
            };
            _flashTimer.Start();
        }
    }

    public void ClearHighlight(int? midi = null)
    {
        if (midi is null || _activeMidi == midi)
        {
            _flashTimer?.Stop();
            _activeMidi = null;
            InvalidateVisual();
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        int? hit = HitTestMidi(e.GetPosition(this));
        if (hit != _hoverMidi)
        {
            _hoverMidi = hit;
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoverMidi is not null)
        {
            _hoverMidi = null;
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        if (HitTestMidi(e.GetPosition(this)) is int midi)
        {
            _pressedMidi = midi;
            HighlightMidi(midi, autoClear: false);
            NoteTriggered?.Invoke(midi);
            e.Handled = true;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        ClearHighlight();
        if (_pressedMidi is int midi)
        {
            _pressedMidi = null;
            NoteReleased?.Invoke(midi);
        }
    }

    private int? HitTestMidi(Point pt)
    {
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 4 || h <= 4 || pt.X < 0 || pt.Y < 0 || pt.X > w || pt.Y > h)
            return null;

        const int totalWhite = 15; // 2 octaves (14) + top C (1)
        double whiteW = w / totalWhite;
        double blackW = whiteW * 0.60;
        double blackH = h * 0.62;

        // Check black keys first (they sit on top of white keys)
        if (pt.Y <= blackH)
        {
            int whiteIdx = 0;
            for (int i = 0; i <= 24; i++)
            {
                int semi = i % 12;
                if (IsBlackSemitone[semi])
                {
                    double bx = whiteIdx * whiteW - blackW * 0.5;
                    if (pt.X >= bx && pt.X <= bx + blackW)
                        return _baseMidi + i;
                }
                else
                {
                    whiteIdx++;
                }
            }
        }

        int wIndex = Math.Clamp((int)(pt.X / whiteW), 0, totalWhite - 1);
        int oct = wIndex / 7;
        int deg = wIndex % 7;
        return _baseMidi + oct * 12 + WhiteSemitones[deg];
    }

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 4 || h <= 4)
            return;

        const int totalWhite = 15;
        double whiteW = w / totalWhite;
        double blackW = whiteW * 0.60;
        double blackH = h * 0.62;

        var whiteBrush = new SolidColorBrush(Color.Parse("#EAECEF"));
        var whiteHoverBrush = new SolidColorBrush(Color.Parse("#D0E2FF"));
        var activeBrush = new SolidColorBrush(Color.Parse("#3B82F6"));
        var borderPen = new Pen(new SolidColorBrush(Color.Parse("#1F2937")), 1);

        var blackBrush = new SolidColorBrush(Color.Parse("#181C24"));
        var blackHoverBrush = new SolidColorBrush(Color.Parse("#2D3748"));
        var blackActiveBrush = new SolidColorBrush(Color.Parse("#60A5FA"));
        var labelBrush = new SolidColorBrush(Color.Parse("#4B5563"));
        var activeLabelBrush = Brushes.White;

        var typeface = new Typeface("Inter, Segoe UI, sans-serif");

        // 1. Draw white keys
        int whiteIdx = 0;
        for (int i = 0; i <= 24; i++)
        {
            int semi = i % 12;
            if (IsBlackSemitone[semi])
                continue;

            int midi = _baseMidi + i;
            bool isActive = _activeMidi == midi;
            bool isHover = !isActive && _hoverMidi == midi;
            var rect = new Rect(whiteIdx * whiteW, 0, whiteW, h);
            var fill = isActive ? activeBrush : isHover ? whiteHoverBrush : whiteBrush;
            context.DrawRectangle(fill, borderPen, rect, 2, 2);

            if (semi == 0) // Label C notes
            {
                var ft = new FormattedText(
                    FormatNote(midi),
                    System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    9.5,
                    isActive ? activeLabelBrush : labelBrush);
                context.DrawText(ft, new Point(rect.X + Math.Max(2, (whiteW - ft.Width) * 0.5), h - ft.Height - 3));
            }
            whiteIdx++;
        }

        // 2. Draw black keys
        whiteIdx = 0;
        for (int i = 0; i <= 24; i++)
        {
            int semi = i % 12;
            if (!IsBlackSemitone[semi])
            {
                whiteIdx++;
                continue;
            }

            int midi = _baseMidi + i;
            bool isActive = _activeMidi == midi;
            bool isHover = !isActive && _hoverMidi == midi;
            double bx = whiteIdx * whiteW - blackW * 0.5;
            var rect = new Rect(bx, 0, blackW, blackH);
            var fill = isActive ? blackActiveBrush : isHover ? blackHoverBrush : blackBrush;
            context.DrawRectangle(fill, borderPen, rect, 2, 2);
        }
    }

    private static string FormatNote(int midi)
    {
        string[] names = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
        int oct = (midi / 12) - 1;
        return $"{names[midi % 12]}{oct}";
    }
}
