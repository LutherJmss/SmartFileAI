using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Entities;

namespace SmartFileAI.Core.Interfaces;

public interface IQuarantineService
{
    Task<QuarantineOutcome> QuarantineAsync(string fullPath, CancellationToken cancellationToken = default);
    Task<QuarantineOutcome> RestoreAsync(string id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<QuarantineItem>> GetItemsAsync(bool includeRestored = false, CancellationToken cancellationToken = default);
    Task<QuarantineReconcileReport> ReconcileAsync(CancellationToken cancellationToken = default);
}
