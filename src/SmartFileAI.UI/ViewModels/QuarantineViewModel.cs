using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;
using SmartFileAI.UI.Services;

namespace SmartFileAI.UI.ViewModels;

public enum QuarantineStatusFilter
{
    All,
    Quarantined,
    Attention,
    Terminal
}

public sealed record QuarantineStatusFilterOption(QuarantineStatusFilter Filter, string DisplayName);

public sealed class QuarantineRowViewModel
{
    public QuarantineRowViewModel(QuarantineItem item) { Item = item ?? throw new ArgumentNullException(nameof(item)); }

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

    public bool IsPurgeBlockedByStatus => Item.Status != QuarantineStatus.Quarantined;
    public bool IsPurgeBlockedByProvenance => Item.Status == QuarantineStatus.Quarantined
        && Item.IdentityProvenance != QuarantineIdentityProvenance.CapturedAtQuarantine;

    public string PurgeDisabledReason => CanPurge
        ? string.Empty
        : Item.Status != QuarantineStatus.Quarantined
            ? $"条目状态不允许：当前状态为“{StatusText}”，仅“已隔离”状态的条目允许永久删除。"
            : Item.IdentityProvenance == QuarantineIdentityProvenance.LegacyContentBound
                ? "历史记录的身份来源不足：该记录的对象标识系按内容补绑生成，缺少隔离时采集的原始对象标识；可还原，但不可永久删除。"
                : "历史记录的身份来源不足：该记录缺少隔离时采集的原始对象标识证明（旧版或升级前记录）；可还原，但不可永久删除。";

    public string PurgeButtonToolTip => CanPurge
        ? "仅对隔离时已采集原始对象标识的“已隔离”条目开放；需再次核验对象句柄并显式勾选确认，不可逆。"
        : PurgeDisabledReason;

    public string RestoreDisabledReason => CanRestore
        ? string.Empty
        : Item.Status switch
        {
            QuarantineStatus.Restored => "该历史条目已还原到原路径，不需要再次还原。",
            QuarantineStatus.Purged => "该历史条目已永久删除，不能还原。",
            _ => $"当前条目状态为“{StatusText}”，暂不可直接还原；请先点击“核查磁盘”核对最新磁盘状态。"
        };

    public string RestoreButtonToolTip => CanRestore
        ? "核验隔离文件的对象标识与内容哈希后放回原路径；如遇同名冲突，两份文件均会保留。"
        : RestoreDisabledReason;

    // ---- R5 presentation-only helpers (do not change restore rules or status values) ----
    public QuarantineStatus Status => Item.Status;
    public bool HasMessage => !string.IsNullOrWhiteSpace(Message);
    public string MessageDisplay => HasMessage ? Message : "无额外说明。";
    public string ActionSummary => Item.Status switch
    {
        QuarantineStatus.Quarantined => CanPurge ? "可还原" : "仅可还原",
        QuarantineStatus.Conflict => "移开冲突后重试",
        QuarantineStatus.NeedsReview => "核查后可重试",
        QuarantineStatus.PendingRestore => "可继续还原",
        QuarantineStatus.PendingQuarantine => "请核查磁盘",
        QuarantineStatus.Restored => "已还原",
        QuarantineStatus.Failed => "当前不可还原",
        QuarantineStatus.PendingPurge => "请核查磁盘",
        QuarantineStatus.Purged => "已永久删除",
        _ => CanRestore ? "可还原" : "请核查磁盘"
    };
    public string NextStepText => Item.Status switch
    {
        QuarantineStatus.Quarantined => CanPurge
            ? "可点击“还原选中”放回原路径；如确认不再需要，可在下方二次确认后“永久删除隔离文件”（不可逆）。"
            : Item.IdentityProvenance == QuarantineIdentityProvenance.LegacyContentBound
                ? "可点击“还原选中”放回原路径；该历史记录的对象标识系按内容补绑（身份来源不足），仅允许还原，不支持不可逆永久删除。"
                : "可点击“还原选中”放回原路径；该历史记录缺少隔离时采集的原始对象标识证明（身份来源不足），仅允许还原，不支持不可逆永久删除。",
        QuarantineStatus.Conflict => "原路径存在冲突（两份文件均已保留）。请先移开或重命名原路径处的同名文件/检查父目录，再点击“还原选中”重试（或点击“核查磁盘”同步状态）。",
        QuarantineStatus.NeedsReview => "系统检测到文件状态或身份异常。请先核查原路径与隔离位置，确认无误后再点击“还原选中”或“核查磁盘”。",
        QuarantineStatus.PendingRestore => "上次还原未完成。请点击“核查磁盘”重新核对磁盘状态，或再次点击“还原选中”重试。",
        QuarantineStatus.PendingQuarantine => "上次隔离未完成；当前不可直接还原。请点击“核查磁盘”重新核对磁盘状态。",
        QuarantineStatus.PendingPurge => "上次永久删除未完成；请点击“核查磁盘”重新核对磁盘状态。",
        QuarantineStatus.Purged => "该隔离文件已永久删除。",
        QuarantineStatus.Restored => "文件已回到原路径，无需操作。",
        QuarantineStatus.Failed => "该条目当前不可还原。请查看上方说明并点击“核查磁盘”核对最新状态。",
        _ => "请查看状态说明并点击“核查磁盘”核对。"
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

    [ObservableProperty]
    private ObservableCollection<QuarantineRowViewModel> _items = new();

    private IReadOnlyList<QuarantineRowViewModel> _filteredItems = Array.Empty<QuarantineRowViewModel>();
    public IReadOnlyList<QuarantineRowViewModel> FilteredItems
    {
        get => _filteredItems;
        private set
        {
            if (SetProperty(ref _filteredItems, value)) OnPropertyChanged(nameof(FilteredCount));
        }
    }
    private bool _showHistory;
    private QuarantineStatusFilter _selectedStatusFilter = QuarantineStatusFilter.All;
    public bool ShowHistory
    {
        get => _showHistory;
        set
        {
            if (IsBusy || !SetProperty(ref _showHistory, value)) return;
            ApplyStatusFilter();
            if (HasLoadedOnce) _ = LoadAsync();
        }
    }
    public QuarantineStatusFilter SelectedStatusFilter
    {
        get => _selectedStatusFilter;
        set
        {
            if (IsBusy || !SetProperty(ref _selectedStatusFilter, value)) return;
            ApplyStatusFilter();
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRestoreSelected), nameof(CanPurgeSelected))]
    private QuarantineRowViewModel? _selectedItem;

    [ObservableProperty]
    private string _statusMessage = "隔离区不释放磁盘空间；文件仍在本卷。";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRestoreSelected), nameof(CanPurgeSelected), nameof(CanInteract))]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isReconciling;

    // ---- R5 presentation-only summary counts ----
    [ObservableProperty] private bool _hasLoadedOnce;
    [ObservableProperty] private int _restorableCount;
    [ObservableProperty] private int _conflictCount;
    [ObservableProperty] private int _needsAttentionCount;

    public IReadOnlyList<QuarantineStatusFilterOption> StatusFilterOptions { get; } = new[]
    {
        new QuarantineStatusFilterOption(QuarantineStatusFilter.All, "全部"),
        new QuarantineStatusFilterOption(QuarantineStatusFilter.Quarantined, "已隔离"),
        new QuarantineStatusFilterOption(QuarantineStatusFilter.Attention, "冲突与待核查"),
        new QuarantineStatusFilterOption(QuarantineStatusFilter.Terminal, "历史终态")
    };

    public int FilteredCount => FilteredItems.Count;
    public bool CanInteract => !IsBusy;
    public bool CanRestoreSelected => !IsBusy && SelectedItem is { CanRestore: true };
    public bool CanPurgeSelected => !IsBusy && SelectedItem is { CanPurge: true };

    public QuarantineViewModel(IQuarantineService service, IPurgeConfirmation? confirmation = null)
        : this(service, confirmation is not null ? confirmation.ConfirmPurge : (_ => false))
    {
    }

    internal QuarantineViewModel(IQuarantineService service, Func<QuarantineRowViewModel, bool> confirmPurge)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _confirmPurge = confirmPurge ?? throw new ArgumentNullException(nameof(confirmPurge));
    }

    /// <summary>
    /// Plain database list load (used on first window open and ordinary "刷新列表"):
    /// reads recorded items and summary counts from SQLite without scanning or hashing files on disk.
    /// </summary>
    [RelayCommand]
    public async Task LoadAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            await ReloadRecordedItemsCoreAsync();
            StatusMessage = $"隔离区：{Items.Count} 个条目（展示已记录状态；当前可见 {FilteredCount} 条；如需重新核查磁盘文件请点击“核查磁盘”）；不释放磁盘空间。";
        }
        catch (Exception ex) { StatusMessage = $"隔离区加载失败：{ex.Message}"; }
        finally { IsBusy = false; }
    }

    /// <summary>
    /// Explicit disk reconciliation ("核查磁盘"): verifies source and quarantine paths on disk
    /// (including object identity and SHA-256 checks) to detect external changes or recover pending states.
    /// </summary>
    [RelayCommand]
    public async Task ReconcileAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        IsReconciling = true;
        try
        {
            await _service.ReconcileAsync();
            await ReloadRecordedItemsCoreAsync();
            StatusMessage = $"已完成磁盘核查：{Items.Count} 个条目；不释放磁盘空间。";
        }
        catch (Exception ex) { StatusMessage = $"磁盘核查失败：{ex.Message}"; }
        finally
        {
            IsReconciling = false;
            IsBusy = false;
        }
    }

    private async Task ReloadRecordedItemsCoreAsync()
    {
        string? previousSelectedId = SelectedItem?.Id;
        var items = await _service.GetItemsAsync(includeRestored: ShowHistory);
        var rows = new ObservableCollection<QuarantineRowViewModel>(
            items.Select(i => new QuarantineRowViewModel(i)));
        Items = rows;
        ApplyStatusFilter();
        HasLoadedOnce = true;
        RestorableCount = rows.Count(r => r.CanRestore);
        ConflictCount = rows.Count(r => r.Status == QuarantineStatus.Conflict);
        NeedsAttentionCount = rows.Count(r => r.Status is QuarantineStatus.Conflict
            or QuarantineStatus.NeedsReview or QuarantineStatus.Failed
            or QuarantineStatus.PendingQuarantine or QuarantineStatus.PendingRestore or QuarantineStatus.PendingPurge);

        SelectedItem = previousSelectedId is not null
            ? FilteredItems.FirstOrDefault(r => string.Equals(r.Id, previousSelectedId, StringComparison.Ordinal))
            : null;
    }

    private void ApplyStatusFilter()
    {
        IEnumerable<QuarantineRowViewModel> rows = Items;
        if (!ShowHistory) rows = rows.Where(row => row.Status is not QuarantineStatus.Restored and not QuarantineStatus.Purged);
        rows = SelectedStatusFilter switch
        {
            QuarantineStatusFilter.Quarantined => rows.Where(row => row.Status == QuarantineStatus.Quarantined),
            QuarantineStatusFilter.Attention => rows.Where(row => row.Status is QuarantineStatus.Conflict
                or QuarantineStatus.NeedsReview or QuarantineStatus.Failed or QuarantineStatus.PendingQuarantine
                or QuarantineStatus.PendingRestore or QuarantineStatus.PendingPurge),
            QuarantineStatusFilter.Terminal => rows.Where(row => row.Status is QuarantineStatus.Restored or QuarantineStatus.Purged),
            _ => rows
        };
        FilteredItems = rows.ToArray();
        if (SelectedItem is { } selected && !FilteredItems.Any(row => string.Equals(row.Id, selected.Id, StringComparison.Ordinal)))
            SelectedItem = null;
    }

    [RelayCommand]
    public async Task RestoreSelectedAsync()
    {
        if (SelectedItem is null) { StatusMessage = "请先选择一个隔离条目。"; return; }
        if (!SelectedItem.CanRestore) { StatusMessage = $"未执行还原：{SelectedItem.RestoreDisabledReason}"; return; }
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
            await ReloadRecordedItemsCoreAsync();
            StatusMessage = message;
        }
        catch (Exception ex) { StatusMessage = $"还原失败：{ex.Message}"; }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public async Task PurgeSelectedAsync()
    {
        if (SelectedItem is null) { StatusMessage = "请先选择一个隔离条目。"; return; }
        if (!SelectedItem.CanPurge)
        {
            StatusMessage = $"未执行永久删除：{SelectedItem.PurgeDisabledReason}";
            return;
        }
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
            await ReloadRecordedItemsCoreAsync();
            StatusMessage = message;
        }
        catch (Exception ex) { StatusMessage = $"永久删除失败：{ex.Message}"; }
        finally { IsBusy = false; }
    }
}