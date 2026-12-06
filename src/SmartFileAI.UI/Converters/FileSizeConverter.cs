using System.Globalization;
using System.Windows.Data;

namespace SmartFileAI.UI.Converters;

public sealed class FileSizeConverter : IValueConverter
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB" };

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // R5: besides long (file sizes / scan totals) also accept the decimal used by
        // CleanupCandidatesViewModel.SelectedEstimatedBytes and other integral sizes.
        decimal bytes;
        switch (value)
        {
            case long l: bytes = l; break;
            case int i: bytes = i; break;
            case decimal d: bytes = d; break;
            default: return "-";
        }
        if (bytes < 0) return "-";
        if (bytes == 0) return "0 B";
        int unit = 0;
        decimal size = bytes;
        while (size >= 1024 && unit < Units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return $"{size:0.##} {Units[unit]}";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
