using System;
using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace ChipForge.Gui;

/// <summary>Shared value converters for XAML bindings.</summary>
public static class Conv
{
    /// <summary>
    /// Two-way "index equals parameter" converter for segmented RadioButtons:
    /// <c>IsChecked="{Binding Session.NumSidsIndex, Converter={x:Static l:Conv.IndexEq}, ConverterParameter=1}"</c>.
    /// </summary>
    public static readonly IValueConverter IndexEq = new IndexEqualsConverter();

    /// <summary>Inverts a boolean (two-way).</summary>
    public static readonly IValueConverter Not = new FuncValueConverter<bool, bool>(b => !b, b => !b);

    /// <summary>True if the integer is greater than zero.</summary>
    public static readonly IValueConverter Positive = new FuncValueConverter<int, bool>(v => v > 0);

    /// <summary>Formats a 0..1 brightness as signed fixed-point text.</summary>
    public static readonly IValueConverter Signed2 =
        new FuncValueConverter<double, string>(v => v.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture));

    /// <summary>Formats a dynamics scale (0.5..1.25) as percent.</summary>
    public static readonly IValueConverter Percent =
        new FuncValueConverter<double, string>(v => $"{Math.Round(v * 100):0} %");

    /// <summary>Formats a GT2 pulse width register value (0..4095) as percent.</summary>
    public static readonly IValueConverter PulsePercent =
        new FuncValueConverter<double, string>(v => $"{Math.Round(v * 100.0 / 4095.0):0} %");

    /// <summary>Two-way int ↔ double converter for integer-backed knobs (e.g. ADSR 0..15).</summary>
    public static readonly IValueConverter IntDouble =
        new FuncValueConverter<int, double>(i => i, d => (int)Math.Round(d));

    /// <summary>Colour of a note-retention percentage (0..100), muted when absent.</summary>
    public static readonly IValueConverter RetentionBrush = new FuncValueConverter<double?, IBrush>(v => v switch
    {
        null => new SolidColorBrush(Color.Parse("#8B929E")),
        >= 90 => new SolidColorBrush(Color.Parse("#3DD68C")),
        >= 60 => new SolidColorBrush(Color.Parse("#F5B841")),
        _ => new SolidColorBrush(Color.Parse("#F2555A")),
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
