using System.Windows;
using SmartFileAI.UI.Converters;
using SmartFileAI.UI.ViewModels;

namespace SmartFileAI.UI.Views;

public partial class BatchQuarantineConfirmDialog : Window
{
    public BatchQuarantineConfirmDialog(IReadOnlyList<CleanupCandidateRowViewModel> candidates, decimal estimatedBytes)
    {
        InitializeComponent();
        var converter = new FileSizeConverter();
        string sizeText = converter.Convert(estimatedBytes, typeof(string), string.Empty, System.Globalization.CultureInfo.CurrentCulture)?.ToString() ?? "-";
        SummaryText.Text = $"共 {candidates.Count:N0} 个“安全建议”普通文件（估算大小 {sizeText}）。";
        FileList.ItemsSource = candidates;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
