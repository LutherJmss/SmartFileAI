namespace SmartFileAI.Core.Models;

/// <summary>Carries the final scan counters when traversal is cancelled.</summary>
public sealed class ScanCancelledException : OperationCanceledException
{
    public long ScannedItemsCount { get; }
    public long ScannedFilesCount { get; }
    public long ScannedDirectoriesCount { get; }
    public long TotalScannedSizeBytes { get; }
    public long ReadErrorCount { get; }
    public IReadOnlyList<ScanReadErrorDetail> ReadErrorDetails { get; }
    public long OmittedReadErrorDetailCount { get; }
    public long DistinctReadErrorPathCount { get; }

    public ScanCancelledException(CancellationToken cancellationToken, long scannedItemsCount, long scannedFilesCount,
        long scannedDirectoriesCount, long totalScannedSizeBytes, long readErrorCount,
        IReadOnlyList<ScanReadErrorDetail>? readErrorDetails = null, long omittedReadErrorDetailCount = 0,
        long distinctReadErrorPathCount = -1)
        : base("The scan was cancelled.", cancellationToken)
    {
        ScannedItemsCount = scannedItemsCount;
        ScannedFilesCount = scannedFilesCount;
        ScannedDirectoriesCount = scannedDirectoriesCount;
        TotalScannedSizeBytes = totalScannedSizeBytes;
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
