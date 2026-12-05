using SmartFileAI.Core.Models.Cleanup;

namespace SmartFileAI.Core.Interfaces;

/// <summary>
/// Explains supplied metadata only. AI can advise; AI cannot authorize deletion.
/// An explanation must never change rule candidates, selection or filesystem state.
/// </summary>
public interface IAICleanupAnalyzer
{
    Task<CleanupAIResult> AnalyzeAsync(CleanupAIRequest request, CancellationToken cancellationToken = default);
}
