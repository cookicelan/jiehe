using Avalonia.Data.Converters;
using Avalonia.Media;
using System;
using System.Globalization;

namespace BRCDAQdemo.Avalonia.Converters;

public sealed class LampBrushConverter : IValueConverter
{
    public string OnBrush { get; set; } = "#28D17C";
    public string OffBrush { get; set; } = "#3A3D46";

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool isOn = value is bool b && b;
        return new SolidColorBrush(Color.Parse(isOn ? OnBrush : OffBrush));
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
