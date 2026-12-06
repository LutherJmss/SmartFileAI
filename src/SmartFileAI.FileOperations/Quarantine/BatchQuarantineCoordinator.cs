using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Enums;

namespace SmartFileAI.FileOperations.Quarantine;

/// <summary>
/// Sequential batch quarantine coordinator (R6.3).
/// Always delegates each file to <see cref="IQuarantineService.QuarantineAsync"/> so every R4.1
/// safety, object-identity, and same-volume guard remains enforced.
/// </summary>
public sealed class BatchQuarantineCoordinator : IBatchQuarantineCoordinator
{
    private readonly IQuarantineService _quarantineService;

    public BatchQuarantineCoordinator(IQuarantineService quarantineService)
    {
        ArgumentNullException.ThrowIfNull(quarantineService);
        _quarantineService = quarantineService;
    }

    public async Task<BatchQuarantineReport> QuarantineBatchAsync(
        IEnumerable<string> fullPaths,
        IProgress<(int Completed, int Total, string CurrentPath)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fullPaths);

        var uniquePaths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in fullPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string trimmed = raw.Trim();
            if (seen.Add(trimmed)) uniquePaths.Add(trimmed);
        }

        var results = new List<BatchQuarantineItemResult>(uniquePaths.Count);
        bool cancelled = false;
        int total = uniquePaths.Count;

        for (int i = 0; i < total; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            string path = uniquePaths[i];
            string fileName = Path.GetFileName(path);
            if (string.IsNullOrEmpty(fileName)) fileName = path;

            progress?.Report((i, total, path));

            try
            {
                var outcome = await _quarantineService.QuarantineAsync(path, cancellationToken).ConfigureAwait(false);
                results.Add(new BatchQuarantineItemResult(path, fileName, outcome));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }
            catch (Exception ex)
            {
                results.Add(new BatchQuarantineItemResult(
                    path,
                    fileName,
                    new QuarantineOutcome(QuarantineStatus.Failed, $"隔离失败：{ex.Message}")));
            }

            progress?.Report((i + 1, total, path));
        }

        return new BatchQuarantineReport(results, total, cancelled);
    }
}
