using CommunityToolkit.Mvvm.ComponentModel;
using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Cleanup;
using SmartFileAI.Core.Models.Enums;

namespace SmartFileAI.UI.ViewModels;

public sealed class CleanupCandidateRowViewModel : ObservableObject
{
    private bool _isSelected;
    public CleanupCandidate Candidate { get; }
    public CleanupCandidateRowViewModel(CleanupCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        Candidate = candidate;
        _isSelected = IsEligibleForSelection && candidate.IsSelected;
        if (!IsEligibleForSelection) candidate.IsSelected = false;
    }
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (value && !IsEligibleForSelection) return;
            if (SetProperty(ref _isSelected, value)) Candidate.IsSelected = value;
        }
    }
    public bool IsEligibleForSelection => Candidate.RiskLevel == JunkRiskLevel.Safe
        && Candidate.RecommendedAction == CleanupRecommendation.Recommended
        && !Candidate.Item.IsDirectory;
    public string FullPath => Candidate.Item.FullPath;
    public FileObjectIdentity? AnalyzedObjectIdentity => Candidate.AnalyzedObjectIdentity?.ToFileObjectIdentity();
    public string AnalyzedObjectIdentityText => Candidate.AnalyzedObjectIdentity is { } identity
        ? $"Volume {identity.VolumeSerialNumber:X16} · File {identity.FileIdHex}"
        : "缺少当前文件对象标识（不可隔离）";
    public string FileName => Candidate.Item.Name;
    public string Extension => Candidate.Item.IsDirectory ? "文件夹" : Candidate.Item.Extension;
    public long Size => Candidate.Item.Size;
    public DateTime ModifiedTime => Candidate.Item.ModifiedTime;
    public string Reason => Candidate.Reason;
    public IReadOnlyList<string> Evidence => Candidate.Evidence;
    // R5 presentation: compact evidence / reversibility text for the list row (details keep the full text).
    public int EvidenceCount => Candidate.Evidence.Count;
    public string EvidenceSummary => Candidate.Evidence.Count switch
    {
        0 => "无",
        1 => Candidate.Evidence[0],
        _ => $"{Candidate.Evidence[0]}（共 {Candidate.Evidence.Count} 条）"
    };
    public string ReversibilityShort => Candidate.Reversible ? "可能可恢复" : "未确认";
    public string SelectionHint => IsEligibleForSelection
        ? "可勾选：用于估算统计，或经“预览并隔离所选文件…”确认后移入同卷隔离区（不执行永久删除）。"
        : "不可勾选：只有“安全建议 + 建议”的候选可以勾选。";
    public string ElevationExplanation => Candidate.RequiresElevation
        ? "可能需要管理员权限或 Windows 官方清理机制；权限提升不能绕过保护规则。" : "分析不需要主动提升权限。";
    public string ReversibilityExplanation => Candidate.Reversible
        ? "候选标记可能支持恢复；分析阶段只读，需经预览确认才会移入同卷隔离区，且本窗口不执行永久删除。" : "恢复能力尚未确认；本窗口不执行永久删除。";
    public string Category => Candidate.Category switch
    {
        JunkCategory.TemporaryFile => "临时文件", JunkCategory.OfficeTemporaryFile => "Office 临时文件",
        JunkCategory.CrashDump => "崩溃转储", JunkCategory.OldLog => "旧日志", JunkCategory.EmptyDirectory => "空目录",
        JunkCategory.WindowsSystemCleanupCandidate => "Windows 系统维护候选", _ => "未知"
    };
    public string RiskLevel => Candidate.RiskLevel switch
        { JunkRiskLevel.Safe => "安全建议", JunkRiskLevel.Review => "需要复核", _ => "受保护" };
    public string Recommendation => Candidate.RecommendedAction switch
    {
        CleanupRecommendation.Recommended => "建议", CleanupRecommendation.NeedsReview => "人工复核",
        CleanupRecommendation.InsufficientEvidence => "证据不足", CleanupRecommendation.SystemManagedCleanupOnly => "仅系统官方清理",
        _ => "不建议"
    };
}
