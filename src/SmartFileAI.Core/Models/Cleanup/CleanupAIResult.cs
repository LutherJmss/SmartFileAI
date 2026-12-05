using SmartFileAI.Core.Models.Enums;

namespace SmartFileAI.Core.Models.Cleanup;

/// <summary>
/// Supplemental explanation, not an action or authorization. Classification is copied from the
/// deterministic request and cannot be upgraded by an advisor. Consumers must keep using the
/// original rule candidate and the existing safety policy for selection and any future execution.
/// </summary>
public sealed class CleanupAIResult
{
    public JunkRiskLevel AIRiskLevel { get; }
    public CleanupRecommendation AIRecommendation { get; }
    public AIConfidenceLevel Confidence { get; }
    public string Explanation { get; }
    public IReadOnlyList<string> WarningMessages { get; }

    public CleanupAIResult(CleanupAIRequest request, AIConfidenceLevel confidence, string explanation,
        IEnumerable<string>? warningMessages = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(confidence)) throw new ArgumentOutOfRangeException(nameof(confidence));
        ArgumentException.ThrowIfNullOrWhiteSpace(explanation);
        var warnings = warningMessages?.ToArray() ?? Array.Empty<string>();
        if (warnings.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Warnings must not contain empty entries.", nameof(warningMessages));

        AIRiskLevel = request.ExistingRiskLevel;
        AIRecommendation = request.ExistingRecommendation;
        Confidence = confidence;
        Explanation = explanation;
        WarningMessages = Array.AsReadOnly(warnings);
    }
}
