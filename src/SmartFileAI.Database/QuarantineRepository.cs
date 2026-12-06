using Microsoft.EntityFrameworkCore;
using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;

namespace SmartFileAI.Database;

public sealed class QuarantineRepository : IQuarantineRepository, IDisposable
{
    private readonly string _dbPath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public QuarantineRepository(string dbPath)
        => _dbPath = string.IsNullOrWhiteSpace(dbPath) ? "smartfile.db" : dbPath;

    private SmartFileAIDbContext CreateContext() => new(_dbPath);

    public async Task AddAsync(QuarantineItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var context = CreateContext();
            context.QuarantineItems.Add(item);
            await context.SaveChangesAsync(cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task UpdateAsync(QuarantineItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        item.UpdatedAtUtc = DateTime.UtcNow;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var context = CreateContext();
            context.QuarantineItems.Update(item);
            await context.SaveChangesAsync(cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task<QuarantineItem?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var context = CreateContext();
        return await context.QuarantineItems.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
    }

    public async Task<QuarantineItem?> FindActiveBySourceAsync(string sourcePath, CancellationToken cancellationToken = default)
    {
        await using var context = CreateContext();
        return await context.QuarantineItems.AsNoTracking()
            .Where(x => x.SourcePath == sourcePath
                        && x.Status != QuarantineStatus.Restored
                        && x.Status != QuarantineStatus.Purged)
            .OrderByDescending(x => x.CreatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<QuarantineItem>> GetItemsAsync(bool includeRestored = false, CancellationToken cancellationToken = default)
    {
        await using var context = CreateContext();
        IQueryable<QuarantineItem> query = context.QuarantineItems.AsNoTracking();
        if (!includeRestored)
            query = query.Where(x => x.Status != QuarantineStatus.Restored && x.Status != QuarantineStatus.Purged);
        return await query.OrderByDescending(x => x.CreatedAtUtc).ToListAsync(cancellationToken);
    }

    public void Dispose() => _gate.Dispose();
}
