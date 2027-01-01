using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;

namespace SmartFileAI.Core.Interfaces;

public interface IFileRepository
{
    Task BulkInsertOrUpdateAsync(IEnumerable<FileItem> items, CancellationToken cancellationToken = default);
    Task<ScanBatchWriteResult> BulkInsertOrUpdateScanBatchAsync(IReadOnlyList<FileItem> items,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This repository does not expose atomic scan-batch outcomes.");
    Task<IEnumerable<FileItem>> SearchFilesAsync(string keyword, string? extension = null, int limit = 500);

    // Backward-compatible scoped-search overload. Existing test doubles and callers that only
    // implement/use the original three-parameter API continue to work.
    Task<IEnumerable<FileItem>> SearchFilesAsync(string keyword, string? extension, int limit, string? scopePath)
        => SearchFilesAsync(keyword, extension, limit);

    // Compatibility adapters preserve existing implementations and test doubles.
    // Repositories supporting persistent sorting override these explicit overloads.
    Task<IEnumerable<FileItem>> SearchFilesAsync(string keyword, string? extension, int limit, string? scopePath, FileSortMode sortMode)
        => SearchFilesAsync(keyword, extension, limit, scopePath);

    Task<IEnumerable<FileItem>> GetFilesByDirectoryAsync(string directoryPath);
    Task<IEnumerable<FileItem>> GetFilesByDirectoryAsync(string directoryPath, FileSortMode sortMode)
        => GetFilesByDirectoryAsync(directoryPath);
    Task DeleteFileRecordAsync(string fullPath);
    Task LogOperationAsync(OperationLog log);
    Task<int> RecordScanStartAsync(string drive);
    Task CompleteScanAsync(int scanId, long fileCount, long totalSize);
    Task FinishIncompleteScanAsync(int scanId, long fileCount, long totalSize)
        => Task.CompletedTask;

    /// <summary>
    /// Returns the most recent completed scan covering <paramref name="scopePath"/> (exact or ancestor), or null if none.
    /// Default implementation preserves backward compatibility with existing test doubles.
    /// </summary>
    Task<ScanSnapshotInfo?> GetLatestCompletedScanAsync(string scopePath, CancellationToken cancellationToken = default)
        => Task.FromResult<ScanSnapshotInfo?>(null);

    /// <summary>Returns recent operation audit records without mutating the database.</summary>
    Task<IReadOnlyList<OperationLog>> GetRecentOperationLogsAsync(int limit = 200,
        FileOperationType? operationFilter = null, OperationResultType? resultFilter = null,
        string? pathKeyword = null, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<OperationLog>>(Array.Empty<OperationLog>());

    /// <summary>Returns recent scan history rows without mutating the database.</summary>
    Task<IReadOnlyList<ScanHistory>> GetRecentScanHistoriesAsync(int limit = 100,
        bool completedOnly = false, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ScanHistory>>(Array.Empty<ScanHistory>());
}
