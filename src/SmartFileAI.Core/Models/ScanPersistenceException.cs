namespace SmartFileAI.Core.Models;

/// <summary>Signals that scan results could not be fully persisted to the local index.</summary>
public sealed class ScanPersistenceException : IOException
{
    public Exception? ScanFailure { get; }
    public long PersistedFilesCount { get; }
    public long PersistedDirectoriesCount { get; }
    public long PersistedSizeBytes { get; }
    public long ReadErrorCount { get; }
    public IReadOnlyList<ScanReadErrorDetail> ReadErrorDetails { get; }
    public long OmittedReadErrorDetailCount { get; }
    public long DistinctReadErrorPathCount { get; }

    public ScanPersistenceException(Exception persistenceFailure, Exception? scanFailure,
        long persistedFilesCount, long persistedDirectoriesCount, long persistedSizeBytes, long readErrorCount,
        IReadOnlyList<ScanReadErrorDetail>? readErrorDetails = null, long omittedReadErrorDetailCount = 0,
        long distinctReadErrorPathCount = -1)
        : base("扫描结果未能完整写入本地索引。已成功提交的批次仍保留在索引中，请检查数据库空间/状态后重试。",
            persistenceFailure)
    {
        ScanFailure = scanFailure;
        PersistedFilesCount = persistedFilesCount;
        PersistedDirectoriesCount = persistedDirectoriesCount;
        PersistedSizeBytes = persistedSizeBytes;
        ReadErrorCount = readErrorCount;
        ReadErrorDetails = Array.AsReadOnly((readErrorDetails ?? Array.Empty<ScanReadErrorDetail>()).ToArray());
        OmittedReadErrorDetailCount = omittedReadErrorDetailCount;
        DistinctReadErrorPathCount = distinctReadErrorPathCount >= 0
            ? distinctReadErrorPathCount
            : ReadErrorDetails.Count == readErrorCount
                ? ReadErrorDetails.Select(detail => detail.Path).Distinct(StringComparer.OrdinalIgnoreCase).LongCount()
                : readErrorCount <= 1 ? readErrorCount : -1;
    }
}
