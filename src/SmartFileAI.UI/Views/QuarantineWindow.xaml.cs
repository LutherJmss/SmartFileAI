using System.Windows;
using SmartFileAI.UI.ViewModels;

namespace SmartFileAI.UI.Views;

public partial class QuarantineWindow : Window
{
    private readonly QuarantineViewModel _viewModel;

    public QuarantineWindow(QuarantineViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
