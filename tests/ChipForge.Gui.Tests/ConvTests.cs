using System;
using System.Globalization;
using Avalonia.Data;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Xunit;

namespace ChipForge.Gui.Tests;

public sealed class ConvTests
{
    [Fact]
    public void IndexEq_ConvertAndConvertBack_HandleMatchMismatchAndNulls()
    {
        var inv = CultureInfo.InvariantCulture;

        Assert.Equal(true, Conv.IndexEq.Convert(2, typeof(bool), "2", inv));
        Assert.Equal(true, Conv.IndexEq.Convert(0, typeof(bool), 0, inv));
        Assert.Equal(false, Conv.IndexEq.Convert(1, typeof(bool), "2", inv));
        Assert.Equal(false, Conv.IndexEq.Convert(null, typeof(bool), "0", inv));
        Assert.Equal(false, Conv.IndexEq.Convert(0, typeof(bool), null, inv));

        Assert.Equal(3, Conv.IndexEq.ConvertBack(true, typeof(int), "3", inv));
        Assert.Equal(BindingOperations.DoNothing, Conv.IndexEq.ConvertBack(false, typeof(int), "3", inv));
        Assert.Equal(BindingOperations.DoNothing, Conv.IndexEq.ConvertBack(true, typeof(int), null, inv));
        Assert.Equal(BindingOperations.DoNothing, Conv.IndexEq.ConvertBack(null, typeof(int), "1", inv));
    }

    [Fact]
    public void Not_ConvertAndConvertBack_InvertsBoolean()
    {
        var inv = CultureInfo.InvariantCulture;

        Assert.Equal(false, Conv.Not.Convert(true, typeof(bool), null, inv));
        Assert.Equal(true, Conv.Not.Convert(false, typeof(bool), null, inv));
        Assert.Equal(false, Conv.Not.ConvertBack(true, typeof(bool), null, inv));
        Assert.Equal(true, Conv.Not.ConvertBack(false, typeof(bool), null, inv));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(42, true)]
    [InlineData(0, false)]
    [InlineData(-5, false)]
    public void Positive_ReturnsExpectedBoolean(int input, bool expected)
    {
        Assert.Equal(expected, Conv.Positive.Convert(input, typeof(bool), null, CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData(0.0, "0.00")]
    [InlineData(0.25, "+0.25")]
    [InlineData(-0.5, "-0.50")]
    public void Signed2_FormatsFixedPointWithSign(double input, string expected)
    {
        Assert.Equal(expected, Conv.Signed2.Convert(input, typeof(string), null, CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData(0.5, "50 %")]
    [InlineData(1.0, "100 %")]
    [InlineData(1.25, "125 %")]
    public void Percent_FormatsScaledPercent(double input, string expected)
    {
        Assert.Equal(expected, Conv.Percent.Convert(input, typeof(string), null, CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData(0.0, "0 %")]
    [InlineData(2047.5, "50 %")]
    [InlineData(4095.0, "100 %")]
    public void PulsePercent_Formats12BitPulseRegisterAsPercent(double input, string expected)
    {
        Assert.Equal(expected, Conv.PulsePercent.Convert(input, typeof(string), null, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void IntDouble_ConvertsAndRoundsTwoWay()
    {
        var inv = CultureInfo.InvariantCulture;

        Assert.Equal(7.0, Conv.IntDouble.Convert(7, typeof(double), null, inv));
        Assert.Equal(7, Conv.IntDouble.ConvertBack(6.6, typeof(int), null, inv));
        Assert.Equal(6, Conv.IntDouble.ConvertBack(6.4, typeof(int), null, inv));
    }

    [AvaloniaTheory]
    [InlineData(null, "#8B929E")]
    [InlineData(90.0, "#3DD68C")]
    [InlineData(99.5, "#3DD68C")]
    [InlineData(60.0, "#F5B841")]
    [InlineData(89.9, "#F5B841")]
    [InlineData(59.9, "#F2555A")]
    [InlineData(0.0, "#F2555A")]
    public void RetentionBrush_MapsThresholdsToExpectedColors(double? retention, string expectedHex)
    {
        var brush = Assert.IsAssignableFrom<ISolidColorBrush>(
            Conv.RetentionBrush.Convert(retention, typeof(IBrush), null, CultureInfo.InvariantCulture));
        Assert.Equal(Color.Parse(expectedHex), brush.Color);
    }
}
