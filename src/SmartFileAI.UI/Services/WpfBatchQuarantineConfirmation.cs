using System.Windows;
using SmartFileAI.UI.ViewModels;
using SmartFileAI.UI.Views;

namespace SmartFileAI.UI.Services;

public sealed class WpfBatchQuarantineConfirmation : IBatchQuarantineConfirmation
{
    public bool ConfirmBatchQuarantine(IReadOnlyList<CleanupCandidateRowViewModel> candidates, decimal estimatedBytes)
    {
        var dialog = new BatchQuarantineConfirmDialog(candidates, estimatedBytes);
        var activeOwner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
            ?? Application.Current?.MainWindow;
        if (activeOwner is not null && activeOwner.IsVisible)
            dialog.Owner = activeOwner;
        return dialog.ShowDialog() == true;
    }
}
