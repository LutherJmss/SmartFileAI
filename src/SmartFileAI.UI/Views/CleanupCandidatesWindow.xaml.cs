using System.ComponentModel;
using System.Windows;
using SmartFileAI.UI.ViewModels;

namespace SmartFileAI.UI.Views;

public partial class CleanupCandidatesWindow : Window
{
    private readonly CleanupCandidatesViewModel _viewModel;
    public CleanupCandidatesWindow(CleanupCandidatesViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
    }
    private void Window_Closing(object? sender, CancelEventArgs args) => _viewModel?.OnWindowClosing();
}
