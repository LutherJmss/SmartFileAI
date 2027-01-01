namespace SmartFileAI.Core.Models;

public record ScanProgressReport(
    string CurrentDirectory,
    long ScannedFilesCount,
    long ScannedDirectoriesCount,
    long TotalScannedSizeBytes,
    string? WarningMessage = null,
    long ReadErrorCount = 0,
    long ScannedItemsCount = 0,
    long IndexedFilesCount = 0,
    long IndexedDirectoriesCount = 0,
    long IndexedSizeBytes = 0,
    IReadOnlyList<ScanReadErrorDetail>? ReadErrorDetails = null,
    long OmittedReadErrorDetailCount = 0,
    long DistinctReadErrorPathCount = -1
);
