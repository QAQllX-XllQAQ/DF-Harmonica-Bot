using System.Globalization;
using Avalonia.Data.Converters;

namespace DFHarmonicaBot.Converters;

public sealed class IntToDecimalConverter : IValueConverter
{
    public static readonly IntToDecimalConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is int i ? (decimal)i : 0m;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is decimal d ? (int)Math.Round(d) : 0;
}

public sealed class DoubleToDecimalConverter : IValueConverter
{
    public static readonly DoubleToDecimalConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is double d && double.IsFinite(d) ? (decimal)d : 0m;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is decimal d ? (double)d : 0.0;
}
