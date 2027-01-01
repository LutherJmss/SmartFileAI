using System.ComponentModel;
using System.Windows;
using SmartFileAI.UI.ViewModels;

namespace SmartFileAI.UI.Views;

public partial class AuditLogWindow : Window
{
    private readonly AuditLogViewModel _viewModel;

    public AuditLogWindow(AuditLogViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
    }

    private void Window_Closing(object? sender, CancelEventArgs e) => _viewModel?.Close();
}
