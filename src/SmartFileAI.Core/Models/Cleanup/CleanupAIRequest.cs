using SmartFileAI.Core.Models.Enums;

namespace SmartFileAI.Core.Models.Cleanup;

/// <summary>
/// Immutable metadata snapshot for explanation only; holds no FileItem or candidate reference.
/// Names, paths, reasons and evidence can contain personal information. This phase sends nothing
/// over the network; a future remote provider requires an explicit privacy/redaction design.
/// No file content, stream, operation service or deletion capability is supplied.
/// </summary>
public sealed class CleanupAIRequest
{
    public string FileName { get; }
    public string FullPath { get; }
    public string Extension { get; }
    public bool IsDirectory { get; }
    public long SizeBytes { get; }
    // Preserve the index timestamp and its Kind; do not invent a UTC conversion for an unspecified value.
    public DateTime ModifiedTime { get; }
    public JunkCategory Category { get; }
    public JunkRiskLevel ExistingRiskLevel { get; }
    public CleanupRecommendation ExistingRecommendation { get; }
    public string RuleReason { get; }
    public IReadOnlyList<string> Evidence { get; }

    public CleanupAIRequest(CleanupCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var item = candidate.Item;
        // Even malformed/missing paths may represent Protected candidates; never probe or normalize here.
        FileName = item.Name ?? string.Empty;
        FullPath = item.FullPath ?? string.Empty;
        Extension = item.Extension ?? string.Empty;
        IsDirectory = item.IsDirectory;
        SizeBytes = item.Size;
        ModifiedTime = item.ModifiedTime;
        Category = candidate.Category;
        ExistingRiskLevel = candidate.RiskLevel;
        ExistingRecommendation = candidate.RecommendedAction;
        RuleReason = candidate.Reason;
        Evidence = Array.AsReadOnly(candidate.Evidence.ToArray());
    }
}
