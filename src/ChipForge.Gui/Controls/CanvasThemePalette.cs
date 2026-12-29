using System;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Controls;

/// <summary>
/// Shared Dark/Light canvas palette for timeline, piano-roll, automation-lane,
/// tracker-grid, and stage-bar custom controls.
/// </summary>
internal sealed class CanvasThemePalette
{
    public static readonly CanvasThemePalette Dark = new(
        isLight: false,
        bg: "#0E1218",
        trackerBg: "#0B0E14",
        surfaceBg: "#131720",
        gutterBg: "#10141D",
        headerBg: "#161B24",
        headerSelectedBg: "#1F2634",
        rowEven: "#141923",
        rowOdd: "#10141C",
        rowBeat: "#111723",
        rowBar: "#161D2C",
        rowMuted: "#0D1016",
        trackBg: "#1E2533",
        gridWeak: "#1C222E",
        gridGuide: "#161D29",
        gridStrong: "#2D3648",
        gridStrophe: "#4B5568",
        accentColor: "#FF9F2E",
        cyanColor: "#38BDF8",
        violetColor: "#A78BFA",
        emeraldColor: "#10B981",
        textPrimaryColor: "#E6E9EF",
        textSecondaryColor: "#9AA6BA",
        textOnAccentColor: "#0B0E14",
        badgeBg: Color.FromArgb(200, 0x16, 0x1B, 0x24));

    public static readonly CanvasThemePalette Light = new(
        isLight: true,
        bg: "#F5F7FA",
        trackerBg: "#FFFFFF",
        surfaceBg: "#F3F5F9",
        gutterBg: "#F3F5F9",
        headerBg: "#EAEEF4",
        headerSelectedBg: "#DCE4F0",
        rowEven: "#FFFFFF",
        rowOdd: "#F0F3F8",
        rowBeat: "#F7F9FC",
        rowBar: "#EDF1F7",
        rowMuted: "#ECEFF4",
        trackBg: "#DCE2EC",
        gridWeak: "#E4E9F1",
        gridGuide: "#E8EDF4",
        gridStrong: "#C5CEDC",
        gridStrophe: "#94A3B8",
        accentColor: "#D97706",
        cyanColor: "#0284C7",
        violetColor: "#7C3AED",
        emeraldColor: "#059669",
        textPrimaryColor: "#181C23",
        textSecondaryColor: "#475062",
        textOnAccentColor: "#FFFFFF",
        badgeBg: Color.FromArgb(230, 0xFF, 0xFF, 0xFF));

    public static readonly IImmutableSolidColorBrush[] VoiceLegendHiddenBrushes = CreateVoiceBrushes(28, darken: false);
    public static readonly IImmutableSolidColorBrush[] VoiceLegendDimBrushes = CreateVoiceBrushes(75, darken: false);
    public static readonly IImmutableSolidColorBrush[] VoiceLegendFocusBgBrushes = CreateVoiceBrushes(40, darken: false);
    public static readonly IImmutableSolidColorBrush[] VoiceHeaderAlphaBrushes = CreateVoiceBrushes(180, darken: false);

    public bool IsLight { get; }
    public IImmutableSolidColorBrush Bg { get; }
    public IImmutableSolidColorBrush TrackerBg { get; }
    public IImmutableSolidColorBrush SurfaceBg { get; }
    public IImmutableSolidColorBrush GutterBg { get; }
    public IImmutableSolidColorBrush HeaderBg { get; }
    public IImmutableSolidColorBrush HeaderSelectedBg { get; }
    public IImmutableSolidColorBrush RowEven { get; }
    public IImmutableSolidColorBrush RowOdd { get; }
    public IImmutableSolidColorBrush RowBeat { get; }
    public IImmutableSolidColorBrush RowBar { get; }
    public IImmutableSolidColorBrush RowMuted { get; }
    public IImmutableSolidColorBrush TrackBg { get; }
    public IImmutableSolidColorBrush GridWeak { get; }
    public IImmutableSolidColorBrush GridGuide { get; }
    public IImmutableSolidColorBrush GridStrong { get; }
    public IImmutableSolidColorBrush GridStrophe { get; }
    public Color AccentColor { get; }
    public IImmutableSolidColorBrush Accent { get; }
    public IImmutableSolidColorBrush AccentSoft { get; }
    public IImmutableSolidColorBrush SelectFill { get; }
    public Color CyanColor { get; }
    public IImmutableSolidColorBrush Cyan { get; }
    public IImmutableSolidColorBrush Violet { get; }
    public IImmutableSolidColorBrush Emerald { get; }
    public Color TextPrimaryColor { get; }
    public IImmutableSolidColorBrush TextPrimary { get; }
    public Color TextSecondaryColor { get; }
    public IImmutableSolidColorBrush TextSecondary { get; }
    public IImmutableSolidColorBrush TextOnAccent { get; }
    public IImmutableSolidColorBrush BadgeBg { get; }

    public IImmutableSolidColorBrush[] VoiceGhostBrushes { get; }
    public IImmutableSolidColorBrush[] VoiceNormalBrushes { get; }
    public IImmutableSolidColorBrush[] VoiceSoundingBrushes { get; }
    public IImmutableSolidColorBrush[] VoiceLegendActiveBrushes { get; }

    private CanvasThemePalette(
        bool isLight,
        string bg,
        string trackerBg,
        string surfaceBg,
        string gutterBg,
        string headerBg,
        string headerSelectedBg,
        string rowEven,
        string rowOdd,
        string rowBeat,
        string rowBar,
        string rowMuted,
        string trackBg,
        string gridWeak,
        string gridGuide,
        string gridStrong,
        string gridStrophe,
        string accentColor,
        string cyanColor,
        string violetColor,
        string emeraldColor,
        string textPrimaryColor,
        string textSecondaryColor,
        string textOnAccentColor,
        Color badgeBg)
    {
        IsLight = isLight;
        Bg = Brush(bg);
        TrackerBg = Brush(trackerBg);
        SurfaceBg = Brush(surfaceBg);
        GutterBg = Brush(gutterBg);
        HeaderBg = Brush(headerBg);
        HeaderSelectedBg = Brush(headerSelectedBg);
        RowEven = Brush(rowEven);
        RowOdd = Brush(rowOdd);
        RowBeat = Brush(rowBeat);
        RowBar = Brush(rowBar);
        RowMuted = Brush(rowMuted);
        TrackBg = Brush(trackBg);
        GridWeak = Brush(gridWeak);
        GridGuide = Brush(gridGuide);
        GridStrong = Brush(gridStrong);
        GridStrophe = Brush(gridStrophe);
        AccentColor = Color.Parse(accentColor);
        Accent = new ImmutableSolidColorBrush(AccentColor);
        AccentSoft = new ImmutableSolidColorBrush(Color.FromArgb(44, AccentColor.R, AccentColor.G, AccentColor.B));
        SelectFill = new ImmutableSolidColorBrush(Color.FromArgb(40, AccentColor.R, AccentColor.G, AccentColor.B));
        CyanColor = Color.Parse(cyanColor);
        Cyan = new ImmutableSolidColorBrush(CyanColor);
        Violet = Brush(violetColor);
        Emerald = Brush(emeraldColor);
        TextPrimaryColor = Color.Parse(textPrimaryColor);
        TextPrimary = new ImmutableSolidColorBrush(TextPrimaryColor);
        TextSecondaryColor = Color.Parse(textSecondaryColor);
        TextSecondary = new ImmutableSolidColorBrush(TextSecondaryColor);
        TextOnAccent = Brush(textOnAccentColor);
        BadgeBg = new ImmutableSolidColorBrush(badgeBg);

        VoiceGhostBrushes = CreateVoiceBrushes(isLight ? (byte)64 : (byte)48, darken: isLight);
        VoiceNormalBrushes = CreateVoiceBrushes(isLight ? (byte)230 : (byte)215, darken: isLight);
        VoiceSoundingBrushes = CreateVoiceBrushes(255, darken: isLight);
        VoiceLegendActiveBrushes = CreateVoiceBrushes(isLight ? (byte)240 : (byte)230, darken: isLight);
    }

    public static CanvasThemePalette For(ThemeVariant? variant) =>
        variant == ThemeVariant.Light ? Light : Dark;

    public Color ShadeTrace(Color c) => IsLight
        ? Color.FromRgb((byte)(c.R * 0.72), (byte)(c.G * 0.72), (byte)(c.B * 0.72))
        : c;

    private static IImmutableSolidColorBrush Brush(string hex) =>
        new ImmutableSolidColorBrush(Color.Parse(hex));

    private static IImmutableSolidColorBrush[] CreateVoiceBrushes(byte alpha, bool darken)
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
}
