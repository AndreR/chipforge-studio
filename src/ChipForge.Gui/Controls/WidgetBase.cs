using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace ChipForge.Gui.Controls;

/// <summary>
/// Common base for all custom-drawn ChipForge widgets: shared themeable brushes, readout font,
/// cached text layout and pen helpers. All brush properties default to dark-theme fallbacks
/// and are meant to be overridden from <c>Theme/Widgets.axaml</c> via DynamicResource.
/// </summary>
public abstract partial class WidgetBase : Control
{
    /// <summary>Default monospace font chain used for readouts.</summary>
    public static readonly FontFamily DefaultMonoFont = new("Cascadia Mono, JetBrains Mono, Consolas, Menlo, monospace");

    internal static readonly IImmutableSolidColorBrush FallbackAccent = new ImmutableSolidColorBrush(Color.Parse("#FF9F2E"));
    internal static readonly IImmutableSolidColorBrush FallbackTrack = new ImmutableSolidColorBrush(Color.Parse("#343B47"));
    internal static readonly IImmutableSolidColorBrush FallbackText = new ImmutableSolidColorBrush(Color.Parse("#E6E9EF"));
    internal static readonly IImmutableSolidColorBrush FallbackLabel = new ImmutableSolidColorBrush(Color.Parse("#A3ABB9"));

    /// <summary>Primary/accent brush (value arcs, fills, active state).</summary>
    [GeneratedStyledProperty]
    public partial IBrush? AccentBrush { get; set; }

    /// <summary>Track / groove / inactive brush.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? TrackBrush { get; set; }

    /// <summary>Brush for value readouts.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? TextBrush { get; set; }

    /// <summary>Brush for captions / labels.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? LabelBrush { get; set; }

    /// <summary>Font used for value readouts (defaults to <see cref="DefaultMonoFont"/>). Captions use the inherited UI font.</summary>
    [GeneratedStyledProperty]
    public partial FontFamily? FontFamily { get; set; }

    /// <summary>Font size for readouts and captions.</summary>
    [GeneratedStyledProperty(DefaultValue = 10.5)]
    public partial double FontSize { get; set; }

    static WidgetBase()
    {
        AffectsRender<WidgetBase>(AccentBrushProperty, TrackBrushProperty, TextBrushProperty, LabelBrushProperty,
            FontFamilyProperty, FontSizeProperty);
        AffectsMeasure<WidgetBase>(FontSizeProperty, FontFamilyProperty);
    }

    protected WidgetBase()
    {
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    // ----------------------------------------------------------------- resolved brushes
    internal CanvasThemePalette Palette => CanvasThemePalette.For(ActualThemeVariant);
    internal IBrush Accent => AccentBrush ?? FallbackAccent;
    internal IBrush Track => TrackBrush ?? FallbackTrack;
    internal IBrush TextFg => TextBrush ?? FallbackText;
    internal IBrush LabelFg => LabelBrush ?? FallbackLabel;

    // ----------------------------------------------------------------- text cache
    private readonly Dictionary<TextKey, FormattedText> _textCache = new();
    private Typeface? _monoTf, _monoTfBold, _uiTf, _uiTfBold;

    private readonly record struct TextKey(string Text, IBrush Brush, double Size, bool Mono, bool Bold);

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FontFamilyProperty || change.Property == TextElement.FontFamilyProperty)
        {
            _monoTf = _monoTfBold = _uiTf = _uiTfBold = null;
            _textCache.Clear();
        }
    }

    /// <summary>Returns a cached <see cref="FormattedText"/> for the given string and style.</summary>
    protected FormattedText GetText(string text, IBrush brush, double size, bool mono = true, bool bold = false)
    {
        var key = new TextKey(text, brush, size, mono, bold);
        if (_textCache.TryGetValue(key, out var ft))
            return ft;
        if (_textCache.Count > 192)
            _textCache.Clear();
        ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, GetTypeface(mono, bold), size, brush);
        _textCache[key] = ft;
        return ft;
    }

    private Typeface GetTypeface(bool mono, bool bold)
    {
        if (mono)
        {
            var ff = FontFamily ?? DefaultMonoFont;
            return bold
                ? (_monoTfBold ??= new Typeface(ff, FontStyle.Normal, FontWeight.SemiBold))
                : (_monoTf ??= new Typeface(ff, FontStyle.Normal, FontWeight.Normal));
        }
        var ui = GetValue(TextElement.FontFamilyProperty);
        return bold
            ? (_uiTfBold ??= new Typeface(ui, FontStyle.Normal, FontWeight.SemiBold))
            : (_uiTf ??= new Typeface(ui, FontStyle.Normal, FontWeight.Medium));
    }

    // ----------------------------------------------------------------- pen cache
    private readonly Dictionary<PenKey, IPen> _penCache = new();

    private readonly record struct PenKey(IBrush Brush, double Thickness, PenLineCap Cap, bool Dashed);

    /// <summary>Returns a cached pen (keyed by brush instance, thickness, cap and dash).</summary>
    protected IPen Pen(IBrush brush, double thickness, PenLineCap cap = PenLineCap.Flat, bool dashed = false)
    {
        var key = new PenKey(brush, thickness, cap, dashed);
        if (_penCache.TryGetValue(key, out var pen))
            return pen;
        if (_penCache.Count > 64)
            _penCache.Clear();
        pen = new Pen(brush, thickness, dashed ? new DashStyle([2, 2], 0) : null, cap, PenLineJoin.Round);
        _penCache[key] = pen;
        return pen;
    }

    // ----------------------------------------------------------------- color helpers
    /// <summary>Extracts a representative color from a brush (solid brushes only; otherwise fallback).</summary>
    internal static Color ColorOf(IBrush? brush, Color fallback) =>
        brush is ISolidColorBrush s ? s.Color : fallback;

    /// <summary>Returns <paramref name="c"/> with alpha multiplied by <paramref name="a"/> (0..1).</summary>
    internal static Color WithAlpha(Color c, double a) =>
        Color.FromArgb((byte)Math.Clamp(c.A * a, 0, 255), c.R, c.G, c.B);

    // ----------------------------------------------------------------- music helpers
    internal static readonly string[] SharpNames = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
    internal static readonly string[] TrackerNames = ["C-", "C#", "D-", "D#", "E-", "F-", "F#", "G-", "G#", "A-", "A#", "B-"];

    /// <summary>MIDI note → "C3" style name (MIDI 60 = C4).</summary>
    public static string FormatNote(int midi)
    {
        int p = Math.Clamp(midi, 0, 127);
        return $"{SharpNames[p % 12]}{(p / 12) - 1}";
    }

    /// <summary>MIDI note → tracker style "C-4".</summary>
    public static string FormatTrackerNote(int midi)
    {
        int p = Math.Clamp(midi, 0, 127);
        return $"{TrackerNames[p % 12]}{(p / 12) - 1}";
    }

    /// <summary>Wave byte → short label (same mapping as SidVisualizerControl).</summary>
    public static string FormatWave(byte wave) => (wave & 0xF0) switch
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
