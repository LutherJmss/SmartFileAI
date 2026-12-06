using SmartFileAI.UI.ViewModels;

namespace SmartFileAI.UI.Services;

/// <summary>
/// Confirmation prompt for irreversible permanent deletion of a verified quarantined file (R6.4).
/// Kept free of WPF types so <see cref="QuarantineViewModel"/> remains testable on net8.0.
/// </summary>
public interface IPurgeConfirmation
{
    bool ConfirmPurge(QuarantineRowViewModel row);
}