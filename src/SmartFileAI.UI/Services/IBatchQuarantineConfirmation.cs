using SmartFileAI.UI.ViewModels;

namespace SmartFileAI.UI.Services;

/// <summary>
/// Confirmation prompt for moving selected Safe+Recommended cleanup candidates to quarantine (R6.3).
/// Kept free of WPF types so <see cref="CleanupCandidatesViewModel"/> remains testable on net8.0.
/// </summary>
public interface IBatchQuarantineConfirmation
{
    bool ConfirmBatchQuarantine(IReadOnlyList<CleanupCandidateRowViewModel> candidates, decimal estimatedBytes);
}
