using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;

namespace SmartFileAI.UI.ViewModels;

public enum AuditOperationFilter
{
    All,
    Quarantine,
    Restore,
    PermanentDelete,
    RecycleDelete
}

public enum AuditResultFilter
{
    All,
    Success,
    FailedOrDenied,
    ConflictOrReview,
    InProgress
}

public sealed record AuditOperationFilterOption(AuditOperationFilter Filter, string DisplayName);
public sealed record AuditResultFilterOption(AuditResultFilter Filter, string DisplayName);

public sealed class OperationLogRowViewModel
{
    public OperationLogRowViewModel(OperationLog item) => Item = item ?? throw new ArgumentNullException(nameof(item));

    public OperationLog Item { get; }
    public int Id => Item.Id;
    public string Path => Item.Path;
    public string ErrorMessage => Item.ErrorMessage ?? string.Empty;
    public FileOperationType Operation => Item.Operation;
    public OperationResultType Result => Item.Result;
    public string TimeText => AsUtc(Item.Time).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string OperationText => Operation switch
    {
        FileOperationType.Quarantine => "移入隔离区",
        FileOperationType.Restore => "从隔离区还原",
        FileOperationType.PermanentDelete => "永久删除",
        FileOperationType.RecycleDelete => "移入回收站（历史）",
        _ => $"未知操作（{(int)Operation}）"
    };
    public string ResultText => Result switch
    {
        OperationResultType.Success => "成功",
        OperationResultType.PermissionDenied => "拒绝：权限不足",
        OperationResultType.FileLocked => "失败：文件占用",
        OperationResultType.NotFound => "失败：目标不存在",
        OperationResultType.Failed => "失败",
        OperationResultType.SuccessWithWarning => "成功但需注意",
        OperationResultType.RecycleUnsupported => "回收站操作不支持",
        OperationResultType.RecycleOutcomeUnknown => "回收站结果未知",
        OperationResultType.QuarantinePending => "进行中／待核查",
        OperationResultType.QuarantineConflict => "路径冲突",
        OperationResultType.QuarantineNeedsReview => "需要核查",
        _ => $"未知结果（{(int)Result}）"
    };
    public string Description => string.IsNullOrWhiteSpace(Item.ErrorMessage) ? "无额外说明。" : Item.ErrorMessage;

    private static DateTime AsUtc(DateTime value)
        => value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}

public sealed class ScanHistoryRowViewModel
{
    public ScanHistoryRowViewModel(ScanHistory item) => Item = item ?? throw new ArgumentNullException(nameof(item));

    public ScanHistory Item { get; }
    public int Id => Item.Id;
    public string Scope => Item.Drive;
    public bool IsCompleted => Item.IsCompleted;
    public string StatusText => IsCompleted ? "完整完成" : "未完成／中断";
    public string StartTimeText => AsUtc(Item.StartTime).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string EndTimeText => Item.EndTime is { } time
        ? AsUtc(time).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
        : "尚未结束";
    public long FileCount => Item.FileCount;
    public long TotalSizeBytes => Item.TotalSizeBytes;
    public string TotalSizeText => FormatSize(Item.TotalSizeBytes);

    private static DateTime AsUtc(DateTime value)
        => value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = Math.Max(0, bytes);
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{bytes:N0} B" : $"{value:0.##} {units[unit]}";
    }
}

/// <summary>Read-only operation audit and scan history presentation; it exposes no mutation commands.</summary>
public partial class AuditLogViewModel : ObservableObject
{
    private readonly IFileRepository _repository;
    private CancellationTokenSource? _loadCts;
    private long _loadVersion;
    private bool _isClosed;
    private bool _hasLoaded;
    private bool _completedOnly;
    private AuditOperationFilter _selectedOperationFilter;
    private AuditResultFilter _selectedResultFilter;
    private string _keyword = string.Empty;

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusMessage = "审计与扫描历史为只读记录。";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OperationLogCount), nameof(HasOperationLogs))]
    private IReadOnlyList<OperationLogRowViewModel> _operationLogs = Array.Empty<OperationLogRowViewModel>();
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScanHistoryCount), nameof(HasScanHistories))]
    private IReadOnlyList<ScanHistoryRowViewModel> _scanHistories = Array.Empty<ScanHistoryRowViewModel>();
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilteredOperationLogCount), nameof(HasVisibleOperationLogs))]
    private IReadOnlyList<OperationLogRowViewModel> _filteredOperationLogs = Array.Empty<OperationLogRowViewModel>();
    [ObservableProperty] private OperationLogRowViewModel? _selectedOperationLog;

    public IReadOnlyList<AuditOperationFilterOption> OperationFilterOptions { get; } = new[]
    {
        new AuditOperationFilterOption(AuditOperationFilter.All, "全部操作"),
        new AuditOperationFilterOption(AuditOperationFilter.Quarantine, "移入隔离区"),
        new AuditOperationFilterOption(AuditOperationFilter.Restore, "从隔离区还原"),
        new AuditOperationFilterOption(AuditOperationFilter.PermanentDelete, "永久删除"),
        new AuditOperationFilterOption(AuditOperationFilter.RecycleDelete, "移入回收站（历史）")
    };

    public IReadOnlyList<AuditResultFilterOption> ResultFilterOptions { get; } = new[]
    {
        new AuditResultFilterOption(AuditResultFilter.All, "全部结果"),
        new AuditResultFilterOption(AuditResultFilter.Success, "成功"),
        new AuditResultFilterOption(AuditResultFilter.FailedOrDenied, "失败与拒绝"),
        new AuditResultFilterOption(AuditResultFilter.ConflictOrReview, "冲突与待核查"),
        new AuditResultFilterOption(AuditResultFilter.InProgress, "进行中记录")
    };

    public AuditOperationFilter SelectedOperationFilter
    {
        get => _selectedOperationFilter;
        set
        {
            if (IsBusy || _isClosed)
            {
                OnPropertyChanged(nameof(SelectedOperationFilter));
                return;
            }
            if (!SetProperty(ref _selectedOperationFilter, value)) return;
            ApplyOperationFilters();
        }
    }

    public AuditResultFilter SelectedResultFilter
    {
        get => _selectedResultFilter;
        set
        {
            if (IsBusy || _isClosed)
            {
                OnPropertyChanged(nameof(SelectedResultFilter));
                return;
            }
            if (!SetProperty(ref _selectedResultFilter, value)) return;
            ApplyOperationFilters();
        }
    }

    public string Keyword
    {
        get => _keyword;
        set
        {
            if (IsBusy || _isClosed)
            {
                OnPropertyChanged(nameof(Keyword));
                return;
            }
            if (!SetProperty(ref _keyword, value ?? string.Empty)) return;
            ApplyOperationFilters();
        }
    }

    public bool CompletedOnly
    {
        get => _completedOnly;
        set
        {
            if (IsBusy || _isClosed)
            {
                OnPropertyChanged(nameof(CompletedOnly));
                return;
            }
            if (!SetProperty(ref _completedOnly, value)) return;
            if (_hasLoaded) _ = RefreshScanHistoriesAsync();
        }
    }

    public bool HasLoaded => _hasLoaded;
    public bool HasOperationLogs => OperationLogs.Count > 0;
    public bool HasVisibleOperationLogs => FilteredOperationLogs.Count > 0;
    public bool HasScanHistories => ScanHistories.Count > 0;
    public int OperationLogCount => OperationLogs.Count;
    public int FilteredOperationLogCount => FilteredOperationLogs.Count;
    public int ScanHistoryCount => ScanHistories.Count;
    public bool HasSelectedOperationLog => SelectedOperationLog is not null;
    public string SelectedLogTime => SelectedOperationLog?.TimeText ?? string.Empty;
    public string SelectedLogOperation => SelectedOperationLog?.OperationText ?? string.Empty;
    public string SelectedLogResult => SelectedOperationLog?.ResultText ?? string.Empty;
    public string SelectedLogPath => SelectedOperationLog?.Path ?? string.Empty;
    public string SelectedLogDescription => SelectedOperationLog?.Description ?? string.Empty;
    public bool CanRefresh => !_isClosed && !IsBusy;

    public AuditLogViewModel(IFileRepository repository)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRefresh));
        RefreshCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedOperationLogChanged(OperationLogRowViewModel? value)
    {
        OnPropertyChanged(nameof(HasSelectedOperationLog));
        OnPropertyChanged(nameof(SelectedLogTime));
        OnPropertyChanged(nameof(SelectedLogOperation));
        OnPropertyChanged(nameof(SelectedLogResult));
        OnPropertyChanged(nameof(SelectedLogPath));
        OnPropertyChanged(nameof(SelectedLogDescription));
    }

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    public async Task RefreshAsync()
    {
        if (_isClosed || IsBusy) return;
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        long version = Interlocked.Increment(ref _loadVersion);
        IsBusy = true;
        StatusMessage = "正在读取本地审计与扫描历史…";
        try
        {
            var logsTask = _repository.GetRecentOperationLogsAsync(cancellationToken: cts.Token);
            var scansTask = _repository.GetRecentScanHistoriesAsync(completedOnly: CompletedOnly, cancellationToken: cts.Token);
            await Task.WhenAll(logsTask, scansTask);
            if (!IsCurrent(version, cts)) return;

            OperationLogs = logsTask.Result.Select(item => new OperationLogRowViewModel(item)).ToArray();
            ScanHistories = scansTask.Result.Select(item => new ScanHistoryRowViewModel(item)).ToArray();
            _hasLoaded = true;
            OnPropertyChanged(nameof(HasLoaded));
            ApplyOperationFilters();
            StatusMessage = $"只读记录已加载：操作日志 {OperationLogCount:N0} 条，扫描历史 {ScanHistoryCount:N0} 条。";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (IsCurrent(version, cts)) StatusMessage = $"只读记录加载失败：{ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                _loadCts = null;
                if (!_isClosed && version == Interlocked.Read(ref _loadVersion)) IsBusy = false;
            }
            cts.Dispose();
        }
    }

    private async Task RefreshScanHistoriesAsync()
    {
        if (_isClosed || IsBusy) return;
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        long version = Interlocked.Increment(ref _loadVersion);
        IsBusy = true;
        try
        {
            var scans = await _repository.GetRecentScanHistoriesAsync(
                completedOnly: CompletedOnly, cancellationToken: cts.Token);
            if (!IsCurrent(version, cts)) return;
            ScanHistories = scans.Select(item => new ScanHistoryRowViewModel(item)).ToArray();
            StatusMessage = $"只读扫描历史已加载：{ScanHistoryCount:N0} 条记录。";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (IsCurrent(version, cts)) StatusMessage = $"扫描历史加载失败：{ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                _loadCts = null;
                if (!_isClosed && version == Interlocked.Read(ref _loadVersion)) IsBusy = false;
            }
            cts.Dispose();
        }
    }

    public void Close()
    {
        if (_isClosed) return;
        _isClosed = true;
        Interlocked.Increment(ref _loadVersion);
        try { _loadCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        IsBusy = false;
        OnPropertyChanged(nameof(CanRefresh));
        RefreshCommand.NotifyCanExecuteChanged();
    }

    private bool IsCurrent(long version, CancellationTokenSource cts)
        => !_isClosed && !cts.IsCancellationRequested && version == Interlocked.Read(ref _loadVersion);

    private void ApplyOperationFilters()
    {
        IEnumerable<OperationLogRowViewModel> rows = OperationLogs;
        rows = SelectedOperationFilter switch
        {
            AuditOperationFilter.Quarantine => rows.Where(row => row.Operation == FileOperationType.Quarantine),
            AuditOperationFilter.Restore => rows.Where(row => row.Operation == FileOperationType.Restore),
            AuditOperationFilter.PermanentDelete => rows.Where(row => row.Operation == FileOperationType.PermanentDelete),
            AuditOperationFilter.RecycleDelete => rows.Where(row => row.Operation == FileOperationType.RecycleDelete),
            _ => rows
        };
        rows = SelectedResultFilter switch
        {
            AuditResultFilter.Success => rows.Where(row => row.Result == OperationResultType.Success),
            AuditResultFilter.FailedOrDenied => rows.Where(row => row.Result is OperationResultType.PermissionDenied
                or OperationResultType.FileLocked or OperationResultType.NotFound or OperationResultType.Failed
                or OperationResultType.RecycleUnsupported or OperationResultType.RecycleOutcomeUnknown),
            AuditResultFilter.ConflictOrReview => rows.Where(row => row.Result is OperationResultType.QuarantineConflict
                or OperationResultType.QuarantineNeedsReview or OperationResultType.SuccessWithWarning),
            AuditResultFilter.InProgress => rows.Where(row => row.Result == OperationResultType.QuarantinePending),
            _ => rows
        };
        string keyword = Keyword.Trim();
        if (keyword.Length > 0)
            rows = rows.Where(row => row.Path.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || row.ErrorMessage.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        FilteredOperationLogs = rows.ToArray();
        if (SelectedOperationLog is { } selected && !FilteredOperationLogs.Contains(selected))
            SelectedOperationLog = null;
    }
}
