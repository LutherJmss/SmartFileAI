using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Entities;

namespace SmartFileAI.Core.Interfaces;

public interface IQuarantineService
{
    Task<FileObjectIdentity> GetCurrentIdentityAsync(string fullPath, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Current file-object identity inspection is unavailable.");

    Task<QuarantineOutcome> QuarantineAsync(string fullPath, CancellationToken cancellationToken = default);
    Task<QuarantineOutcome> QuarantineAsync(string fullPath, FileObjectIdentity expectedIdentity,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Identity-bound quarantine is unavailable.");
    Task<QuarantineOutcome> RestoreAsync(string id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<QuarantineItem>> GetItemsAsync(bool includeRestored = false, CancellationToken cancellationToken = default);
    Task<QuarantineReconcileReport> ReconcileAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Permanently deletes a verified quarantined object by held kernel handle (R6.4).
    /// Only allowed for records in <see cref="Models.Enums.QuarantineStatus.Quarantined"/>.
    /// </summary>
    Task<QuarantineOutcome> PurgeAsync(string id, CancellationToken cancellationToken = default)
        => Task.FromResult(new QuarantineOutcome(Models.Enums.QuarantineStatus.Failed, "当前服务未启用隔离区彻底释放。"));
}
