using System;
using System.Collections.Generic;
using System.ComponentModel;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;

namespace ChipForge.Gui.Controls;

/// <summary>
/// Premium piano keyboard for auditioning instruments. API-compatible with the old
/// <c>PianoKeyboardControl</c> (BaseMidi, RangeLabel, HighlightMidi, ClearHighlight, NoteTriggered/NoteReleased)
/// plus auto-fitting octave count, PC key hints and multiple held keys.
/// </summary>
public partial class PianoKeyboard : WidgetBase
{
    private static readonly bool[] IsBlackSemitone = [false, true, false, true, false, false, true, false, true, false, true, false];
    private static readonly int[] WhiteSemitones = [0, 2, 4, 5, 7, 9, 11];

    /// <summary>PC key hint labels (QWERTZ: German/Hungarian) for semitones 0..24 relative to <see cref="BaseMidi"/>.</summary>
    public static readonly string[] KeyHintsQwertz =
        ["Y", "S", "X", "D", "C", "V", "G", "B", "H", "N", "J", "M",
         "Q", "2", "W", "3", "E", "R", "5", "T", "6", "Z", "7", "U", "I"];

    /// <summary>PC key hint labels (QWERTY: English/International) for semitones 0..24 relative to <see cref="BaseMidi"/>.</summary>
    public static readonly string[] KeyHintsQwerty =
        ["Z", "S", "X", "D", "C", "V", "G", "B", "H", "N", "J", "M",
         "Q", "2", "W", "3", "E", "R", "5", "T", "6", "Y", "7", "U", "I"];

    public static bool UsesQwertzLayout(string? lang) =>
        !string.IsNullOrWhiteSpace(lang)
        && lang.Trim().ToLowerInvariant() is "de" or "hu";

    public static string[] KeyHintsForLanguage(string? lang) =>
        UsesQwertzLayout(lang) ? KeyHintsQwertz : KeyHintsQwerty;

    /// <summary>Active PC key hint labels matching the current UI language.</summary>
    public static string[] KeyHints => KeyHintsForLanguage(Loc.Instance.CurrentLanguage);

    private static readonly IBrush FallbackWhite = new ImmutableLinearGradientBrush(
        [new ImmutableGradientStop(0, Color.Parse("#F6F7F9")), new ImmutableGradientStop(1, Color.Parse("#D9DDE3"))],
        startPoint: new RelativePoint(0, 0, RelativeUnit.Relative), endPoint: new RelativePoint(0, 1, RelativeUnit.Relative));
    private static readonly IBrush FallbackBlack = new ImmutableLinearGradientBrush(
        [new ImmutableGradientStop(0, Color.Parse("#2B3039")), new ImmutableGradientStop(0.85, Color.Parse("#0E1014")), new ImmutableGradientStop(1, Color.Parse("#1A1E25"))],
        startPoint: new RelativePoint(0, 0, RelativeUnit.Relative), endPoint: new RelativePoint(0, 1, RelativeUnit.Relative));
    private static readonly IImmutableSolidColorBrush FallbackKeyBorder = new ImmutableSolidColorBrush(Color.Parse("#0B0D11"));
    private static readonly IImmutableSolidColorBrush FallbackHint = new ImmutableSolidColorBrush(Color.Parse("#8A93A3"));
    private static readonly IImmutableSolidColorBrush FallbackCLabel = new ImmutableSolidColorBrush(Color.Parse("#5A6272"));
    private static readonly IImmutableSolidColorBrush WhiteHover = new ImmutableSolidColorBrush(Color.FromArgb(40, 255, 159, 46));
    private static readonly IImmutableSolidColorBrush BlackHover = new ImmutableSolidColorBrush(Color.FromArgb(60, 255, 255, 255));
    private static readonly IImmutableSolidColorBrush BlackTopHighlight = new ImmutableSolidColorBrush(Color.FromArgb(55, 255, 255, 255));
    private static readonly IImmutableSolidColorBrush OnAccent = new ImmutableSolidColorBrush(Color.Parse("#14100A"));

    /// <summary>Fixed number of octaves (1..4); 0 = auto-fit to width (2..4, min white key ≈ 22px).</summary>
    [GeneratedStyledProperty(DefaultValue = 0)]
    public partial int VisibleOctaves { get; set; }

    /// <summary>Draw PC keyboard hints on the first two octaves.</summary>
    [GeneratedStyledProperty(DefaultValue = true)]
    public partial bool ShowKeyHints { get; set; }

    /// <summary>White key fill (default subtle vertical gradient).</summary>
    [GeneratedStyledProperty]
    public partial IBrush? WhiteKeyBrush { get; set; }

    /// <summary>Black key fill (default deep gradient).</summary>
    [GeneratedStyledProperty]
    public partial IBrush? BlackKeyBrush { get; set; }

    /// <summary>Key separator / outline brush.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? KeyBorderBrush { get; set; }

    /// <summary>PC key hint text brush.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? HintBrush { get; set; }

    /// <summary>Text brush on an active (accent) key.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? ActiveTextBrush { get; set; }

    /// <summary>Minimum white key width used by auto-fit.</summary>
    [GeneratedStyledProperty(DefaultValue = 22.0)]
    public partial double MinWhiteKeyWidth { get; set; }

    /// <summary>Raised on key press (MIDI note).</summary>
    public event Action<int>? NoteTriggered;

    /// <summary>Raised on key release (MIDI note).</summary>
    public event Action<int>? NoteReleased;

    /// <summary>Raised when the effective octave count changes (e.g. after resize in auto mode); RangeLabel changes with it.</summary>
    public event EventHandler? OctavesChanged;

    private int _baseMidi = 48;
    private int? _activeMidi;
    private int? _hoverMidi;
    private int? _pressedMidi;
    private readonly HashSet<int> _held = new();
    private DispatcherTimer? _flashTimer;
    private int _octaves = 2;

    static PianoKeyboard()
    {
        LabelBrushProperty.OverrideDefaultValue<PianoKeyboard>(FallbackCLabel);
        FontSizeProperty.OverrideDefaultValue<PianoKeyboard>(9.5);
        AffectsRender<PianoKeyboard>(VisibleOctavesProperty, ShowKeyHintsProperty, WhiteKeyBrushProperty, BlackKeyBrushProperty,
            KeyBorderBrushProperty, HintBrushProperty, ActiveTextBrushProperty, MinWhiteKeyWidthProperty);
        CursorProperty.OverrideDefaultValue<PianoKeyboard>(new Cursor(StandardCursorType.Hand));
        ClipToBoundsProperty.OverrideDefaultValue<PianoKeyboard>(true);
    }

    /// <summary>Lowest visible note (clamped 24..84).</summary>
    public int BaseMidi
    {
        get => _baseMidi;
        set
        {
            int clamped = Math.Clamp(value, 24, 84);
            if (_baseMidi != clamped)
            {
                _baseMidi = clamped;
                InvalidateVisual();
            }
        }
    }

    /// <summary>Effective number of octaves currently shown.</summary>
    public int Octaves => _octaves;

    /// <summary>"C3–C5" style label of the visible range.</summary>
    public string RangeLabel => $"{FormatNote(_baseMidi)}–{FormatNote(Math.Min(127, _baseMidi + _octaves * 12))}";

    /// <summary>Highlights a key (single "active" key). With autoClear it flashes for ~260 ms.</summary>
    public void HighlightMidi(int midi, bool autoClear = true)
    {
        _activeMidi = midi;
        InvalidateVisual();
        _flashTimer?.Stop();
        if (autoClear)
        {
            _flashTimer ??= CreateFlashTimer();
            _flashTimer.Start();
        }
    }

    private DispatcherTimer CreateFlashTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        timer.Tick += OnFlashTimerTick;
        return timer;
    }

    private void OnFlashTimerTick(object? sender, EventArgs e)
    {
        _flashTimer?.Stop();
        _activeMidi = null;
        InvalidateVisual();
    }

    /// <summary>Clears the active highlight (if <paramref name="midi"/> is null or matches).</summary>
    public void ClearHighlight(int? midi = null)
    {
        if (midi is null || _activeMidi == midi)
        {
            _flashTimer?.Stop();
            _activeMidi = null;
            InvalidateVisual();
        }
    }

    /// <summary>Marks a key as held (e.g. PC keyboard) – multiple keys can be held simultaneously.</summary>
    public void SetHeld(int midi, bool held)
    {
        if (held ? _held.Add(midi) : _held.Remove(midi))
            InvalidateVisual();
    }

    /// <summary>Releases all held-key highlights and any active pointer press.</summary>
    public void ClearHeld()
    {
        bool anyHeld = _held.Count > 0;
        _held.Clear();
        bool anyHighlight = _activeMidi is not null;
        ClearHighlight();
        bool anyPressed = _pressedMidi is not null;
        ReleasePressed();
        if (anyHeld && !anyHighlight && !anyPressed)
            InvalidateVisual();
    }

    private bool IsActive(int midi) => _activeMidi == midi || _held.Contains(midi);

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize) =>
        new(Math.Max(1, VisibleOctaves > 0 ? VisibleOctaves : 2) * 7 * MinWhiteKeyWidth + MinWhiteKeyWidth, 72);

    private void UpdateOctaves()
    {
        int o = VisibleOctaves > 0
            ? Math.Clamp(VisibleOctaves, 1, 4)
            : Math.Clamp((int)Math.Floor((Bounds.Width / Math.Max(8, MinWhiteKeyWidth) - 1) / 7), 2, 4);
        if (o != _octaves)
        {
            _octaves = o;
            OctavesChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Loc.Instance.PropertyChanged += OnLocaleChanged;
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _flashTimer?.Stop();
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLocaleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Loc.CurrentLanguage) or "Item[]")
            Dispatcher.UIThread.Post(InvalidateVisual);
    }

    /// <inheritdoc />
    protected override void OnSizeChanged(Avalonia.Controls.SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateOctaves();
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == VisibleOctavesProperty || change.Property == MinWhiteKeyWidthProperty)
            UpdateOctaves();
    }

    private int TotalSemis => _octaves * 12;
    private int TotalWhite => _octaves * 7 + 1;

    /// <inheritdoc />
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

    /// <inheritdoc />
    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoverMidi is not null)
        {
            _hoverMidi = null;
            InvalidateVisual();
        }
    }

    /// <inheritdoc />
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

    /// <inheritdoc />
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        ReleasePressed();
    }

    /// <inheritdoc />
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        ReleasePressed();
    }

    private void ReleasePressed()
    {
        if (_pressedMidi is int midi)
        {
            ClearHighlight();
            _pressedMidi = null;
            NoteReleased?.Invoke(midi);
        }
    }

    private (double whiteW, double blackW, double blackH) Metrics()
    {
        double whiteW = Bounds.Width / TotalWhite;
        return (whiteW, whiteW * 0.58, Bounds.Height * 0.62);
    }

    private int? HitTestMidi(Point pt)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w <= 4 || h <= 4 || pt.X < 0 || pt.Y < 0 || pt.X > w || pt.Y > h)
            return null;
        var (whiteW, blackW, blackH) = Metrics();
        if (pt.Y <= blackH)
        {
            int whiteIdx = 0;
            for (int i = 0; i <= TotalSemis; i++)
            {
                if (IsBlackSemitone[i % 12])
                {
                    double bx = whiteIdx * whiteW - blackW * 0.5;
                    if (pt.X >= bx && pt.X <= bx + blackW)
                        return Valid(_baseMidi + i);
                }
                else whiteIdx++;
            }
        }
        int wIndex = Math.Clamp((int)(pt.X / whiteW), 0, TotalWhite - 1);
        return Valid(_baseMidi + wIndex / 7 * 12 + WhiteSemitones[wIndex % 7]);
    }

    private static int? Valid(int midi) => midi is >= 0 and <= 127 ? midi : null;

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w <= 4 || h <= 4) return;
        var (whiteW, blackW, blackH) = Metrics();
        var border = KeyBorderBrush ?? FallbackKeyBorder;
        var borderPen = Pen(border, 1);
        var accent = Accent;
        var onAccent = ActiveTextBrush ?? OnAccent;
        var hint = HintBrush ?? FallbackHint;
        double rad = Math.Min(4, whiteW * 0.18);
        bool hints = ShowKeyHints && whiteW >= 14;

        // background (gaps between keys)
        context.FillRectangle(border, new Rect(0, 0, w, h));

        // White keys
        int whiteIdx = 0;
        for (int i = 0; i <= TotalSemis; i++)
        {
            int semi = i % 12;
            if (IsBlackSemitone[semi]) continue;
            int midi = _baseMidi + i;
            bool active = IsActive(midi);
            var rect = new Rect(whiteIdx * whiteW + 0.5, 0, whiteW - 1, h - 0.5);
            var rr = new RoundedRect(rect, new CornerRadius(0, 0, rad, rad));
            context.DrawRectangle(active ? accent : WhiteKeyBrush ?? FallbackWhite, null, rr);
            if (!active && _hoverMidi == midi)
                context.DrawRectangle(WhiteHover, null, rr);

            double textBottom = h - 3;
            if (semi == 0)
            {
                var ft = GetText(FormatNote(midi), active ? onAccent : LabelFg, FontSize * 0.9, mono: false, bold: true);
                if (ft.Width < whiteW)
                    context.DrawText(ft, new Point(rect.X + (rect.Width - ft.Width) / 2, textBottom - ft.Height));
                textBottom -= ft.Height + 2;
            }
            if (hints && i < KeyHints.Length)
            {
                var ft = GetText(KeyHints[i], active ? onAccent : hint, FontSize * 0.9, mono: true);
                double hintY = Math.Max(blackH + 2, textBottom - ft.Height - 1);
                if (semi == 0 && hintY + ft.Height > textBottom)
                    hintY = Math.Max(blackH + 1, textBottom - ft.Height);
                context.DrawText(ft, new Point(rect.X + (rect.Width - ft.Width) / 2, hintY));
            }
            whiteIdx++;
        }

        // Black keys
        whiteIdx = 0;
        for (int i = 0; i <= TotalSemis; i++)
        {
            if (!IsBlackSemitone[i % 12]) { whiteIdx++; continue; }
            int midi = _baseMidi + i;
            if (midi > 127) continue;
            bool active = IsActive(midi);
            double bx = whiteIdx * whiteW - blackW * 0.5;
            var rect = new Rect(bx, -1, blackW, blackH + 1);
            var rr = new RoundedRect(rect, new CornerRadius(0, 0, 2.5, 2.5));
            context.DrawRectangle(active ? accent : BlackKeyBrush ?? FallbackBlack, borderPen, rr);
            if (!active)
            {
                if (_hoverMidi == midi) context.DrawRectangle(BlackHover, null, rr);
                // subtle top/edge highlight
                context.DrawLine(Pen(BlackTopHighlight, 1), new Point(bx + 2, blackH - 4), new Point(bx + blackW - 2, blackH - 4));
                context.DrawLine(Pen(BlackTopHighlight, 1), new Point(bx + 1.5, 1), new Point(bx + 1.5, blackH - 5));
            }
            if (hints && i < KeyHints.Length)
            {
                var ft = GetText(KeyHints[i], active ? onAccent : hint, FontSize * 0.9, mono: true);
                if (ft.Width < blackW + 2)
                    context.DrawText(ft, new Point(bx + (blackW - ft.Width) / 2, blackH - ft.Height - 6));
            }
        }

        // key-bed shadow at the top edge
        context.FillRectangle(TopShadow, new Rect(0, 0, w, Math.Min(6, h * 0.08)));
    }

    private static readonly IBrush TopShadow = new ImmutableLinearGradientBrush(
        [new ImmutableGradientStop(0, Color.FromArgb(110, 0, 0, 0)), new ImmutableGradientStop(1, Color.FromArgb(0, 0, 0, 0))],
        startPoint: new RelativePoint(0, 0, RelativeUnit.Relative), endPoint: new RelativePoint(0, 1, RelativeUnit.Relative));
}
