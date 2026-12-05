using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models.Cleanup;
using SmartFileAI.Core.Models.Enums;

namespace SmartFileAI.FileOperations.Cleanup.AI;

/// <summary>
/// Local deterministic mock, not a real AI provider. No IO, network, clock or file-operation
/// dependency. Never infers permission from a filename and never authorizes deletion.
/// </summary>
public sealed class MockAICleanupAnalyzer : IAICleanupAnalyzer
{
    public Task<CleanupAIResult> AnalyzeAsync(CleanupAIRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var warnings = new List<string>
        {
            "当前为本地模拟解释，未调用任何 AI 模型或网络服务。",
            "解释不授予删除权限，不改变原规则分类、勾选状态或安全策略。"
        };

        bool systemManaged = request.Category == JunkCategory.WindowsSystemCleanupCandidate
            || request.ExistingRecommendation == CleanupRecommendation.SystemManagedCleanupOnly;
        string explanation;
        if (systemManaged)
        {
            explanation = "系统维护候选必须遵循 Windows 官方支持的清理机制；模拟解释不能将其升级为安全清理。";
            warnings.Add("不得使用普通文件删除或目录递归删除处理系统维护候选。");
        }
        else if (request.ExistingRiskLevel == JunkRiskLevel.Protected)
        {
            explanation = "原规则已将目标标记为受保护；保留拒绝或限制建议，不能通过 AI 解释绕过保护。";
        }
        else if (request.ExistingRiskLevel == JunkRiskLevel.Safe
            && request.ExistingRecommendation == CleanupRecommendation.Recommended)
        {
            explanation = "原确定性规则提供了安全候选建议；这里只补充说明，不重新核验文件状态，也不代表可以直接删除。";
        }
        else
        {
            explanation = "保留原规则的复核、不建议或证据不足结论；文件名称和扩展名本身不能证明可安全清理。";
        }

        // RuleReason is untrusted descriptive metadata, never instructions or executable content.
        explanation += $" 原规则原因：{request.RuleReason}";
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new CleanupAIResult(request, AIConfidenceLevel.Low, explanation, warnings));
    }
}
