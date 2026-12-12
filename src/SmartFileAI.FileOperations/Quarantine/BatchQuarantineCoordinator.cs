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

    public Task<BatchQuarantineReport> QuarantineBatchAsync(
        IEnumerable<string> fullPaths,
        IProgress<(int Completed, int Total, string CurrentPath)>? progress = null,
        CancellationToken cancellationToken = default)
        => QuarantineCoreAsync(fullPaths.Select(path => (path, (FileObjectIdentity?)null)), progress, cancellationToken);

    public Task<BatchQuarantineReport> QuarantineBatchAsync(
        IEnumerable<(string FullPath, FileObjectIdentity ExpectedIdentity)> targets,
        IProgress<(int Completed, int Total, string CurrentPath)>? progress = null,
        CancellationToken cancellationToken = default)
        => QuarantineCoreAsync(targets.Select(target => (target.FullPath, (FileObjectIdentity?)target.ExpectedIdentity)),
            progress, cancellationToken);

    private async Task<BatchQuarantineReport> QuarantineCoreAsync(
        IEnumerable<(string FullPath, FileObjectIdentity? ExpectedIdentity)> targets,
        IProgress<(int Completed, int Total, string CurrentPath)>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(targets);

        var uniqueTargets = new List<(string FullPath, FileObjectIdentity? ExpectedIdentity)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
        {
            if (string.IsNullOrWhiteSpace(target.FullPath)) continue;
            string trimmed = target.FullPath.Trim();
            if (seen.Add(trimmed)) uniqueTargets.Add((trimmed, target.ExpectedIdentity));
        }

        var results = new List<BatchQuarantineItemResult>(uniqueTargets.Count);
        bool cancelled = false;
        int total = uniqueTargets.Count;

        for (int i = 0; i < total; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            var target = uniqueTargets[i];
            string path = target.FullPath;
            string fileName = Path.GetFileName(path);
            if (string.IsNullOrEmpty(fileName)) fileName = path;

            progress?.Report((i, total, path));

            try
            {
                var outcome = target.ExpectedIdentity is { } expected
                    ? await _quarantineService.QuarantineAsync(path, expected, cancellationToken).ConfigureAwait(false)
                    : await _quarantineService.QuarantineAsync(path, cancellationToken).ConfigureAwait(false);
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
