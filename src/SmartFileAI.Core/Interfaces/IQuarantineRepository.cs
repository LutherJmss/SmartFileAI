using SmartFileAI.Core.Models.Entities;

namespace SmartFileAI.Core.Interfaces;

public interface IQuarantineRepository
{
    Task AddAsync(QuarantineItem item, CancellationToken cancellationToken = default);
    Task UpdateAsync(QuarantineItem item, CancellationToken cancellationToken = default);
    Task<QuarantineItem?> GetAsync(string id, CancellationToken cancellationToken = default);
    Task<QuarantineItem?> FindActiveBySourceAsync(string sourcePath, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<QuarantineItem>> GetItemsAsync(bool includeRestored = false, CancellationToken cancellationToken = default);
}
