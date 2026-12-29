using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;

namespace ChipForge.Gui;

/// <summary>Shared theme resource lookup helpers for ViewModels and dialogs.</summary>
internal static class ThemeHelper
{
    public static bool IsLightTheme =>
        Application.Current?.ActualThemeVariant == ThemeVariant.Light;

    public static IBrush ResolveBrush(string key, string fallbackHex, IResourceHost? host = null, ThemeVariant? theme = null)
    {
        if (host is not null && host.TryFindResource(key, theme ?? Application.Current?.ActualThemeVariant, out var hostRes) && hostRes is IBrush hb)
            return hb;
        if (Application.Current is { } app && app.TryFindResource(key, theme ?? app.ActualThemeVariant, out var appRes) && appRes is IBrush ab)
            return ab;
        return new ImmutableSolidColorBrush(Color.Parse(fallbackHex));
    }
}
