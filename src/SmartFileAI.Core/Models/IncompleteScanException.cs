namespace SmartFileAI.Core.Models;

/// <summary>Signals that traversal continued past recoverable read errors but did not complete.</summary>
public sealed class IncompleteScanException : IOException
{
    public long ReadErrorCount { get; }
    public long ScannedItemsCount { get; }
    public long ScannedFilesCount { get; }
    public long ScannedDirectoriesCount { get; }
    public long TotalScannedSizeBytes { get; }
    public IReadOnlyList<ScanReadErrorDetail> ReadErrorDetails { get; }
    public long OmittedReadErrorDetailCount { get; }
    public long DistinctReadErrorPathCount { get; }

    public IncompleteScanException(string message, Exception? innerException, long readErrorCount,
        long scannedItemsCount, long scannedFilesCount, long scannedDirectoriesCount, long totalScannedSizeBytes,
        IReadOnlyList<ScanReadErrorDetail>? readErrorDetails = null, long omittedReadErrorDetailCount = 0,
        long distinctReadErrorPathCount = -1)
        : base(message, innerException)
    {
        ReadErrorCount = readErrorCount;
        ScannedItemsCount = scannedItemsCount;
        ScannedFilesCount = scannedFilesCount;
        ScannedDirectoriesCount = scannedDirectoriesCount;
        TotalScannedSizeBytes = totalScannedSizeBytes;
        ReadErrorDetails = Array.AsReadOnly((readErrorDetails ?? Array.Empty<ScanReadErrorDetail>()).ToArray());
        OmittedReadErrorDetailCount = omittedReadErrorDetailCount;
        DistinctReadErrorPathCount = distinctReadErrorPathCount >= 0
            ? distinctReadErrorPathCount
            : ReadErrorDetails.Count == readErrorCount
                ? ReadErrorDetails.Select(detail => detail.Path).Distinct(StringComparer.OrdinalIgnoreCase).LongCount()
                : readErrorCount <= 1 ? readErrorCount : -1;
    }
}
