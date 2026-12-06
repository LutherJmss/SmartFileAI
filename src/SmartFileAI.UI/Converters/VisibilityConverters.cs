using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace SmartFileAI.UI.Converters;

/// <summary>
/// 呈现层转换器（R5）：null → Collapsed，非 null → Visible。ConverterParameter="Invert" 时反转。
/// </summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool visible = value is not null && (value is not string s || s.Length > 0);
        if (IsInvert(parameter)) visible = !visible;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();

    internal static bool IsInvert(object? parameter)
        => string.Equals(parameter as string, "Invert", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 呈现层转换器（R5）：bool 取反后转为 Visibility（true → Collapsed）。
/// </summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
