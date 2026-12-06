using System.Windows;
using SmartFileAI.UI.ViewModels;

namespace SmartFileAI.UI.Views;

public partial class PurgeConfirmDialog : Window
{
    public PurgeConfirmDialog(QuarantineRowViewModel row)
    {
        InitializeComponent();
        FileNameText.Text = row.FileName;
        SizeTextBlock.Text = row.SizeText;
        SourcePathBox.Text = row.SourcePath;
        QuarantinePathBox.Text = row.QuarantinePath;
    }

    private void ConfirmCheckBox_Changed(object sender, RoutedEventArgs e)
        => PurgeButton.IsEnabled = ConfirmCheckBox.IsChecked == true;

    private void Purge_Click(object sender, RoutedEventArgs e)
    {
        if (ConfirmCheckBox.IsChecked != true) return;
        DialogResult = true;
        Close();
    }
}
