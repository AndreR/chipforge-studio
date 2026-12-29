using System;
using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace ChipForge.Gui;

/// <summary>Shared value converters for XAML bindings.</summary>
public static class Conv
{
    private static readonly IImmutableSolidColorBrush RetentionMutedBrush = new ImmutableSolidColorBrush(Color.Parse("#8B929E"));
    private static readonly IImmutableSolidColorBrush RetentionOkBrush = new ImmutableSolidColorBrush(Color.Parse("#3DD68C"));
    private static readonly IImmutableSolidColorBrush RetentionWarnBrush = new ImmutableSolidColorBrush(Color.Parse("#F5B841"));
    private static readonly IImmutableSolidColorBrush RetentionLowBrush = new ImmutableSolidColorBrush(Color.Parse("#F2555A"));

    /// <summary>
    /// Two-way "index equals parameter" converter for segmented RadioButtons:
    /// <c>IsChecked="{Binding Session.NumSidsIndex, Converter={x:Static l:Conv.IndexEq}, ConverterParameter=1}"</c>.
    /// </summary>
    public static readonly IValueConverter IndexEq = new IndexEqualsConverter();

    /// <summary>True if the integer is greater than zero.</summary>
    public static readonly IValueConverter Positive = new FuncValueConverter<int, bool>(v => v > 0);

    /// <summary>Formats a dynamics scale (0.5..1.25) as percent using the active UI culture.</summary>
    public static readonly IValueConverter Percent =
        new FuncValueConverter<double, string>(v => string.Format(Loc.Instance.CurrentCulture, "{0:0} %", Math.Round(v * 100)));

    /// <summary>Two-way int ↔ double converter for integer-backed knobs (e.g. ADSR 0..15).</summary>
    public static readonly IValueConverter IntDouble =
        new FuncValueConverter<int, double>(i => i, d => (int)Math.Round(d));

    /// <summary>Colour of a note-retention percentage (0..100), muted when absent.</summary>
    public static readonly IValueConverter RetentionBrush = new FuncValueConverter<double?, IBrush>(v => v switch
    {
        null => RetentionMutedBrush,
        >= 90 => RetentionOkBrush,
        >= 60 => RetentionWarnBrush,
        _ => RetentionLowBrush,
    });

    private sealed class IndexEqualsConverter : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            if (value is null || parameter is null) return false;
            return System.Convert.ToInt32(value, CultureInfo.InvariantCulture) ==
                   System.Convert.ToInt32(parameter, CultureInfo.InvariantCulture);
        }

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            value is true && parameter is not null
                ? System.Convert.ToInt32(parameter, CultureInfo.InvariantCulture)
                : BindingOperations.DoNothing;
    }
}
