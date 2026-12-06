namespace SmartFileAI.Core.Models;

/// <summary>
/// Per-file outcome inside a batch quarantine operation (R6.3).
/// </summary>
public sealed record BatchQuarantineItemResult(
    string FullPath,
    string FileName,
    QuarantineOutcome Outcome);

/// <summary>
/// Aggregate outcome of a batch quarantine run (R6.3).
/// </summary>
public sealed class BatchQuarantineReport
{
    public IReadOnlyList<BatchQuarantineItemResult> Results { get; }
    public bool WasCancelled { get; }
    public int TotalRequested { get; }
    public int SucceededCount => Results.Count(r => r.Outcome.IsSuccess);
    public int FailedCount => Results.Count(r => !r.Outcome.IsSuccess);

    public BatchQuarantineReport(IReadOnlyList<BatchQuarantineItemResult> results, int totalRequested, bool wasCancelled)
    {
        Results = results;
        TotalRequested = totalRequested;
        WasCancelled = wasCancelled;
    }
}
