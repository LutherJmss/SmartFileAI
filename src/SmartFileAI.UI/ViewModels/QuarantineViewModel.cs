using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;

namespace SmartFileAI.UI.ViewModels;

public sealed class QuarantineRowViewModel
{
    public QuarantineRowViewModel(QuarantineItem item) { Item = item; }

    public QuarantineItem Item { get; }
    public string Id => Item.Id;
    public string FileName => Item.FileName;
    public string SourcePath => Item.SourcePath;
    public string QuarantinePath => Item.QuarantinePath;
    public string SizeText => FormatSize(Item.Size);
    public string CreatedText => Item.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string StatusText => Item.Status switch
    {
        QuarantineStatus.PendingQuarantine => "隔离未完成",
        QuarantineStatus.Quarantined => "已隔离",
        QuarantineStatus.PendingRestore => "还原未完成",
        QuarantineStatus.Restored => "已还原",
        QuarantineStatus.Conflict => "冲突",
        QuarantineStatus.NeedsReview => "待核查",
        QuarantineStatus.Failed => "失败",
        QuarantineStatus.PendingPurge => "删除未完成",
        QuarantineStatus.Purged => "已永久删除",
        _ => Item.Status.ToString()
    };
    public string Message => Item.Message ?? string.Empty;
    public bool CanRestore => Item.Status is QuarantineStatus.Quarantined
        or QuarantineStatus.Conflict or QuarantineStatus.NeedsReview or QuarantineStatus.PendingRestore;
    /// <summary>R6.4: Only verified Quarantined records with quarantine-time captured identity may enter the irreversible purge flow.</summary>
    public bool CanPurge => Item.Status == QuarantineStatus.Quarantined
        && Item.IdentityProvenance == QuarantineIdentityProvenance.CapturedAtQuarantine;

    // ---- R5 presentation-only helpers (do not change restore rules or status values) ----
    public QuarantineStatus Status => Item.Status;
    public bool HasMessage => !string.IsNullOrWhiteSpace(Message);
    public string MessageDisplay => HasMessage ? Message : "无额外说明。";
    public string ActionSummary => Item.Status switch
    {
        QuarantineStatus.Quarantined => "可还原",
        QuarantineStatus.Conflict => "移开冲突后重试",
        QuarantineStatus.NeedsReview => "核查后可重试",
        QuarantineStatus.PendingRestore => "可继续还原",
        QuarantineStatus.PendingQuarantine => "请刷新核对",
        QuarantineStatus.Restored => "已还原",
        QuarantineStatus.Failed => "当前不可还原",
        QuarantineStatus.PendingPurge => "请刷新核对",
        QuarantineStatus.Purged => "已永久删除",
        _ => CanRestore ? "可还原" : "请核查"
    };
    public string NextStepText => Item.Status switch
    {
        QuarantineStatus.Quarantined => CanPurge
            ? "可点击“还原选中”放回原路径；如确认不再需要，可在下方二次确认后“永久删除隔离文件”（不可逆）。"
            : "可点击“还原选中”放回原路径；该记录缺少隔离时采集的原始对象标识证明，当前不支持永久删除。",
        QuarantineStatus.Conflict => "原路径存在冲突（两份文件均已保留）。请先移开或重命名原路径处的同名文件/检查父目录，再点击“还原选中”重试。",
        QuarantineStatus.NeedsReview => "系统检测到文件状态或身份异常。请先核查原路径与隔离位置，确认无误后再点击“还原选中”或“刷新”。",
        QuarantineStatus.PendingRestore => "上次还原未完成。请点击“刷新”核对磁盘状态，或再次点击“还原选中”重试。",
        QuarantineStatus.PendingQuarantine => "上次隔离未完成；当前不可直接还原。请点击“刷新”重新核对状态。",
        QuarantineStatus.PendingPurge => "上次永久删除未完成；请点击“刷新”重新核对磁盘状态。",
        QuarantineStatus.Purged => "该隔离文件已永久删除。",
        QuarantineStatus.Restored => "文件已回到原路径，无需操作。",
        QuarantineStatus.Failed => "该条目当前不可还原。请查看上方说明并点击“刷新”核对最新状态。",
        _ => "请查看状态说明并点击“刷新”核对。"
    };

    private static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{bytes} B" : $"{value:0.##} {units[unit]}";
    }
}

public partial class QuarantineViewModel : ObservableObject
{
    private readonly IQuarantineService _service;
    private readonly Func<QuarantineRowViewModel, bool> _confirmPurge;

    [ObservableProperty] private ObservableCollection<QuarantineRowViewModel> _items = new();
    [ObservableProperty] private QuarantineRowViewModel? _selectedItem;
    [ObservableProperty] private string _statusMessage = "隔离区不释放磁盘空间；文件仍在本卷。";
    [ObservableProperty] private bool _isBusy;

    // ---- R5 presentation-only summary counts ----
    [ObservableProperty] private bool _hasLoadedOnce;
    [ObservableProperty] private int _restorableCount;
    [ObservableProperty] private int _conflictCount;
    [ObservableProperty] private int _needsAttentionCount;

    public QuarantineViewModel(IQuarantineService service) : this(service, DefaultConfirmPurge) { }

    internal QuarantineViewModel(IQuarantineService service, Func<QuarantineRowViewModel, bool> confirmPurge)
    {
        _service = service;
        _confirmPurge = confirmPurge;
    }

    private static bool DefaultConfirmPurge(QuarantineRowViewModel row)
    {
        var dialog = new Views.PurgeConfirmDialog(row);
        var owner = System.Windows.Application.Current?.Windows.OfType<System.Windows.Window>().FirstOrDefault(w => w.IsActive)
            ?? System.Windows.Application.Current?.MainWindow;
        if (owner is not null && owner.IsVisible) dialog.Owner = owner;
        return dialog.ShowDialog() == true;
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            await RefreshItemsCoreAsync();
            StatusMessage = $"隔离区：{Items.Count} 个条目；不释放磁盘空间。";
        }
        catch (Exception ex) { StatusMessage = $"隔离区加载失败：{ex.Message}"; }
        finally { IsBusy = false; }
    }

    private async Task RefreshItemsCoreAsync()
    {
        string? previousSelectedId = SelectedItem?.Id;
        await _service.ReconcileAsync();
        var items = await _service.GetItemsAsync(includeRestored: false);
        var rows = new ObservableCollection<QuarantineRowViewModel>(
            System.Linq.Enumerable.Select(items, i => new QuarantineRowViewModel(i)));
        Items = rows;
        HasLoadedOnce = true;
        RestorableCount = System.Linq.Enumerable.Count(rows, r => r.CanRestore);
        ConflictCount = System.Linq.Enumerable.Count(rows, r => r.Status == QuarantineStatus.Conflict);
        NeedsAttentionCount = System.Linq.Enumerable.Count(rows, r => r.Status is QuarantineStatus.Conflict
            or QuarantineStatus.NeedsReview or QuarantineStatus.Failed or QuarantineStatus.PendingQuarantine or QuarantineStatus.PendingRestore);

        if (previousSelectedId is not null)
            SelectedItem = System.Linq.Enumerable.FirstOrDefault(rows, r => string.Equals(r.Id, previousSelectedId, StringComparison.Ordinal));
    }

    [RelayCommand]
    public async Task RestoreSelectedAsync()
    {
        if (SelectedItem is null) { StatusMessage = "请先选择一个隔离条目。"; return; }
        if (!SelectedItem.CanRestore) { StatusMessage = "该条目当前不可还原；请核查状态。"; return; }
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var outcome = await _service.RestoreAsync(SelectedItem.Id);
            string message = outcome.Status switch
            {
                QuarantineStatus.Restored => "还原完成；文件已回到原路径。",
                QuarantineStatus.Conflict => $"还原未执行：{outcome.Message}",
                QuarantineStatus.NeedsReview => $"还原结果待核查：{outcome.Message}",
                _ => $"还原未完成：{outcome.Message}"
            };
            await RefreshItemsCoreAsync();
            StatusMessage = message;
        }
        catch (Exception ex) { StatusMessage = $"还原失败：{ex.Message}"; }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public async Task PurgeSelectedAsync()
    {
        if (SelectedItem is null) { StatusMessage = "请先选择一个隔离条目。"; return; }
        if (!SelectedItem.CanPurge) { StatusMessage = "仅“已隔离”状态的条目允许永久删除；请先核查状态。"; return; }
        if (IsBusy) return;

        var target = SelectedItem;
        if (!_confirmPurge(target)) return;

        IsBusy = true;
        try
        {
            var outcome = await _service.PurgeAsync(target.Id);
            string message = outcome.Status switch
            {
                QuarantineStatus.Purged => $"已永久删除隔离文件；文件大小 {target.SizeText}（{target.FileName}）。",
                QuarantineStatus.NeedsReview => $"永久删除已拒绝并转入待核查：{outcome.Message}",
                _ => $"未执行永久删除：{outcome.Message}"
            };
            await RefreshItemsCoreAsync();
            StatusMessage = message;
        }
        catch (Exception ex) { StatusMessage = $"永久删除失败：{ex.Message}"; }
        finally { IsBusy = false; }
    }
}
