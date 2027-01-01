using SmartFileAI.Core.Models;

namespace SmartFileAI.Core.Interfaces;

/// <summary>
/// Coordinates sequential, cancellable batch quarantine using <see cref="IQuarantineService"/> (R6.3).
/// Each item still goes through the full single-handle verified move and never frees disk space.
/// </summary>
public interface IBatchQuarantineCoordinator
{
    Task<BatchQuarantineReport> QuarantineBatchAsync(
        IEnumerable<string> fullPaths,
        IProgress<(int Completed, int Total, string CurrentPath)>? progress = null,
        CancellationToken cancellationToken = default);

    Task<BatchQuarantineReport> QuarantineBatchAsync(
        IEnumerable<(string FullPath, FileObjectIdentity ExpectedIdentity)> targets,
        IProgress<(int Completed, int Total, string CurrentPath)>? progress = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This coordinator does not support identity-bound quarantine.");
}
