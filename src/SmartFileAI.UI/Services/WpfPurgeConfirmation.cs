using System.Linq;
using System.Windows;
using SmartFileAI.UI.ViewModels;
using SmartFileAI.UI.Views;

namespace SmartFileAI.UI.Services;

public sealed class WpfPurgeConfirmation : IPurgeConfirmation
{
    public bool ConfirmPurge(QuarantineRowViewModel row)
    {
        var dialog = new PurgeConfirmDialog(row);
        var owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
            ?? Application.Current?.MainWindow;
        if (owner is not null && owner.IsVisible)
            dialog.Owner = owner;
        return dialog.ShowDialog() == true;
    }
}