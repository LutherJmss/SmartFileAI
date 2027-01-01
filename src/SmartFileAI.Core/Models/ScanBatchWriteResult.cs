namespace SmartFileAI.Core.Models;

public sealed record ScanBatchWriteResult(long FileCount, long DirectoryCount, long TotalSizeBytes);
