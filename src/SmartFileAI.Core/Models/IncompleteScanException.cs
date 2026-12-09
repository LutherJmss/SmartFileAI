namespace SmartFileAI.Core.Models;

/// <summary>Signals that traversal continued past recoverable read errors but did not complete.</summary>
public sealed class IncompleteScanException : IOException
{
    public long ReadErrorCount { get; }
    public long ScannedItemsCount { get; }
    public long ScannedFilesCount { get; }
    public long ScannedDirectoriesCount { get; }
    public long TotalScannedSizeBytes { get; }

    public IncompleteScanException(string message, Exception? innerException, long readErrorCount,
        long scannedItemsCount, long scannedFilesCount, long scannedDirectoriesCount, long totalScannedSizeBytes)
        : base(message, innerException)
    {
        ReadErrorCount = readErrorCount;
        ScannedItemsCount = scannedItemsCount;
        ScannedFilesCount = scannedFilesCount;
        ScannedDirectoriesCount = scannedDirectoriesCount;
        TotalScannedSizeBytes = totalScannedSizeBytes;
    }
}
