namespace SmartFileAI.Core.Models;

/// <summary>Carries the final scan counters when traversal is cancelled.</summary>
public sealed class ScanCancelledException : OperationCanceledException
{
    public long ScannedItemsCount { get; }
    public long ScannedFilesCount { get; }
    public long ScannedDirectoriesCount { get; }
    public long TotalScannedSizeBytes { get; }
    public long ReadErrorCount { get; }

    public ScanCancelledException(CancellationToken cancellationToken, long scannedItemsCount, long scannedFilesCount,
        long scannedDirectoriesCount, long totalScannedSizeBytes, long readErrorCount)
        : base("The scan was cancelled.", cancellationToken)
    {
        ScannedItemsCount = scannedItemsCount;
        ScannedFilesCount = scannedFilesCount;
        ScannedDirectoriesCount = scannedDirectoriesCount;
        TotalScannedSizeBytes = totalScannedSizeBytes;
        ReadErrorCount = readErrorCount;
    }
}
