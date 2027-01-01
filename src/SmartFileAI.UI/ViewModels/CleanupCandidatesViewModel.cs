using System.IO;
using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Cleanup;
using SmartFileAI.Core.Models.Enums;
using SmartFileAI.UI.Services;

namespace SmartFileAI.UI.ViewModels;

public enum CleanupRiskFilter
{
    All,
    Safe,
    Review,
    Protected
}

public sealed record CleanupRiskFilterOption(CleanupRiskFilter Filter, string DisplayName);

public partial class CleanupCandidatesViewModel : ObservableObject
{
    public const int DefaultCandidateLimit = 5000;
    private const int PageSize = 256;
    private const int UiBatchSize = 64;
    private readonly ICleanupIndexReader _reader;
    private readonly ICleanupAnalyzer _analyzer;
    private readonly ICleanupUiScheduler _ui;
    private readonly IFileRepository? _repository;
    private readonly IBatchQuarantineCoordinator? _batchQuarantine;
    private readonly IBatchQuarantineConfirmation? _batchConfirmation;
    private readonly IAICleanupAnalyzer? _aiAnalyzer;
    private readonly int _candidateLimit;
    private readonly CleanupCandidateCollection _rows = new();
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _quarantineCts;
    private CancellationTokenSource? _explanationCts;
    private long _runId;
    private long _explanationVersion;
    private volatile bool _closed;

    private string _scopePath = string.Empty;
    public string ScopePath
    {
        get => _scopePath;
        private set { if (SetProperty(ref _scopePath, value)) StartAnalysisCommand.NotifyCanExecuteChanged(); }
    }
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isQuarantining;
    [ObservableProperty] private bool _isPartial;
    [ObservableProperty] private bool _hasCompletedRun;
    [ObservableProperty] private string _indexFreshnessText = string.Empty;
    [ObservableProperty] private bool _isIndexStale;
    [ObservableProperty] private string _statusMessage = "请选择目录或驱动器。";
    [ObservableProperty] private long _analyzedCount;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCandidatesButNoFilterMatches))]
    private int _candidateCount;
    [ObservableProperty] private int _safeCount;
    [ObservableProperty] private int _reviewCount;
    [ObservableProperty] private int _protectedCount;
    [ObservableProperty] private int _selectedCount;
    // Up to 5000 long byte sizes can exceed long.MaxValue. Decimal keeps the total exact.
    [ObservableProperty] private decimal _selectedEstimatedBytes;
    [ObservableProperty] private CleanupCandidateRowViewModel? _selectedCandidate;
    private CleanupRiskFilter _selectedRiskFilter = CleanupRiskFilter.All;
    private string _candidateFilterText = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExplainSelected))]
    private bool _isLoadingExplanation;
    [ObservableProperty] private AIConfidenceLevel? _explanationConfidence;
    [ObservableProperty] private string _explanationText = string.Empty;
    [ObservableProperty] private IReadOnlyList<string> _explanationWarnings = Array.Empty<string>();
    [ObservableProperty] private string _explanationStatus = "选择候选后可请求本地只读解释。";
    public ReadOnlyObservableCollection<CleanupCandidateRowViewModel> Candidates { get; }
    public IReadOnlyList<CleanupCandidateRowViewModel> FilteredCandidates { get; private set; } = Array.Empty<CleanupCandidateRowViewModel>();
    public int FilteredCount => FilteredCandidates.Count;
    public bool HasCandidatesButNoFilterMatches => CandidateCount > 0 && FilteredCount == 0;
    public bool CanStartAnalysis => !_closed && !IsRunning && !IsQuarantining && !string.IsNullOrWhiteSpace(ScopePath);
    public bool CanCancelAnalysis => !_closed && (IsRunning || IsQuarantining);
    public bool CanQuarantineSelected => !_closed && !IsRunning && !IsQuarantining && SelectedCount > 0 && _batchQuarantine is not null;
    public bool CanChangeFilters => !_closed && !IsRunning && !IsQuarantining;
    public bool CanChangeSelection => !_closed && !IsRunning && !IsQuarantining;
    public bool CanSelectSafe => !_closed && !IsRunning && !IsQuarantining
        && FilteredCandidates.Any(row => row.IsEligibleForSelection && !row.IsSelected);
    public bool CanClearSelection => !_closed && !IsRunning && !IsQuarantining
        && _rows.Any(row => row.IsEligibleForSelection && row.IsSelected);
    public bool CanExplainSelected => !_closed && !IsRunning && !IsQuarantining && !IsLoadingExplanation
        && _aiAnalyzer is not null && SelectedCandidate is not null;

    public CleanupRiskFilter SelectedRiskFilter
    {
        get => _selectedRiskFilter;
        set
        {
            if (!CanChangeFilters || !SetProperty(ref _selectedRiskFilter, value)) return;
            RefreshCandidateFilter();
        }
    }

    public string CandidateFilterText
    {
        get => _candidateFilterText;
        set
        {
            if (!CanChangeFilters || !SetProperty(ref _candidateFilterText, value ?? string.Empty)) return;
            RefreshCandidateFilter();
        }
    }

    public IReadOnlyList<CleanupRiskFilterOption> RiskFilterOptions { get; } = new[]
    {
        new CleanupRiskFilterOption(CleanupRiskFilter.All, "全部"),
        new CleanupRiskFilterOption(CleanupRiskFilter.Safe, "安全建议"),
        new CleanupRiskFilterOption(CleanupRiskFilter.Review, "需要复核"),
        new CleanupRiskFilterOption(CleanupRiskFilter.Protected, "受保护")
    };

    public CleanupCandidatesViewModel(ICleanupIndexReader reader, ICleanupAnalyzer analyzer,
        ICleanupUiScheduler ui, int candidateLimit = DefaultCandidateLimit,
        IFileRepository? repository = null,
        IBatchQuarantineCoordinator? batchQuarantine = null,
        IBatchQuarantineConfirmation? batchConfirmation = null,
        IAICleanupAnalyzer? aiAnalyzer = null)
    {
        if (candidateLimit is < 1 or > DefaultCandidateLimit) throw new ArgumentOutOfRangeException(nameof(candidateLimit));
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(analyzer);
        ArgumentNullException.ThrowIfNull(ui);
        _reader = reader; _analyzer = analyzer; _ui = ui; _candidateLimit = candidateLimit;
        _repository = repository; _batchQuarantine = batchQuarantine; _batchConfirmation = batchConfirmation;
        _aiAnalyzer = aiAnalyzer;
        Candidates = new ReadOnlyObservableCollection<CleanupCandidateRowViewModel>(_rows);
        _rows.CollectionChanged += (_, _) => RefreshCandidateFilter();
    }

    public void InitializeScope(string scope)
    {
        if (_closed) throw new ObjectDisposedException(nameof(CleanupCandidatesViewModel));
        if (IsRunning) throw new InvalidOperationException("分析期间不能更改范围。");
        ScopePath = CleanupScopePath.Normalize(scope);
        StatusMessage = $"分析范围：{ScopePath}";
        _ = RefreshIndexFreshnessAsync(ScopePath);
    }

    private async Task RefreshIndexFreshnessAsync(string scope)
    {
        if (_repository is null || _closed) return;
        try
        {
            var snapshot = await _repository.GetLatestCompletedScanAsync(scope).ConfigureAwait(false);
            var (text, stale) = ScanSnapshotInfo.FormatFreshness(snapshot);
            if (_closed) return;
            await _ui.InvokeAsync(() =>
            {
                if (!_closed && string.Equals(ScopePath, scope, StringComparison.OrdinalIgnoreCase))
                {
                    IndexFreshnessText = text;
                    IsIndexStale = stale;
                }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch { /* Non-fatal presentation hint */ }
    }
    partial void OnIsRunningChanged(bool value)
    {
        StartAnalysisCommand.NotifyCanExecuteChanged();
        CancelAnalysisCommand.NotifyCanExecuteChanged();
        QuarantineSelectedCommand.NotifyCanExecuteChanged();
        SelectSafeVisibleCommand.NotifyCanExecuteChanged();
        ClearSelectionCommand.NotifyCanExecuteChanged();
        ExplainSelectedCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanChangeFilters));
        OnPropertyChanged(nameof(CanChangeSelection));
        if (value) CancelExplanation();
    }

    partial void OnIsQuarantiningChanged(bool value)
    {
        StartAnalysisCommand.NotifyCanExecuteChanged();
        CancelAnalysisCommand.NotifyCanExecuteChanged();
        QuarantineSelectedCommand.NotifyCanExecuteChanged();
        SelectSafeVisibleCommand.NotifyCanExecuteChanged();
        ClearSelectionCommand.NotifyCanExecuteChanged();
        ExplainSelectedCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanChangeFilters));
        OnPropertyChanged(nameof(CanChangeSelection));
        if (value) CancelExplanation();
    }


    partial void OnSelectedCountChanged(int value)
    {
        QuarantineSelectedCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedCandidateChanged(CleanupCandidateRowViewModel? value)
    {
        CancelExplanation();
        ClearExplanation(value is null ? "选择候选后可请求本地只读解释。" : "选择候选后点击“生成只读解释”。");
        ExplainSelectedCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsLoadingExplanationChanged(bool value) => ExplainSelectedCommand.NotifyCanExecuteChanged();

    [RelayCommand(CanExecute = nameof(CanStartAnalysis))]
    public async Task StartAnalysisAsync()
    {
        if (!CanStartAnalysis) return;
        var cts = new CancellationTokenSource();
        _cts = cts;
        long run = Interlocked.Increment(ref _runId);
        string scope = ScopePath; // immutable for this run, even if the main selection changes
        DateTime referenceTime = DateTime.UtcNow;
        try
        {
            IsRunning = true;
            CancelExplanation();
            ClearExplanation("分析重置了候选；请选择候选后请求新的只读解释。");
            ResetRows();
            StatusMessage = "正在分析索引；不会删除文件。";
            bool capped = await Task.Run(() => RunAsync(scope, referenceTime, run, cts.Token), cts.Token).ConfigureAwait(false);
            cts.Token.ThrowIfCancellationRequested();
            await PublishAsync(run, () =>
            {
                IsPartial = capped;
                HasCompletedRun = true;
                StatusMessage = capped ? $"已达到 {_candidateLimit:N0} 个候选显示上限；仅为部分结果，未完成全范围分析。"
                    : "索引分析完成；未执行任何删除。";
            }, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            await PublishTerminalAsync(run, "分析已取消；当前显示的是部分结果。").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await PublishTerminalAsync(run, $"分析失败；当前结果不完整：{ex.Message}").ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await PublishAsync(run, () => IsRunning = false, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Cleanup UI finalization: {ex.Message}"); }
            if (ReferenceEquals(_cts, cts)) _cts = null;
            cts.Dispose();
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancelAnalysis))]
    public void CancelAnalysis()
    {
        try { _cts?.Cancel(); }
        catch (ObjectDisposedException) { /* run already finalized */ }
        try { _quarantineCts?.Cancel(); }
        catch (ObjectDisposedException) { /* quarantine already finalized */ }
        CancelExplanation();
    }

    [RelayCommand(CanExecute = nameof(CanSelectSafe))]
    public void SelectSafeVisible()
    {
        if (!CanSelectSafe) return;
        foreach (var row in FilteredCandidates)
            if (row.IsEligibleForSelection) row.IsSelected = true;
        SelectSafeVisibleCommand.NotifyCanExecuteChanged();
        ClearSelectionCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanClearSelection))]
    public void ClearSelection()
    {
        if (!CanClearSelection) return;
        foreach (var row in _rows)
            if (row.IsEligibleForSelection) row.IsSelected = false;
        SelectSafeVisibleCommand.NotifyCanExecuteChanged();
        ClearSelectionCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanExplainSelected))]
    public async Task ExplainSelectedAsync()
    {
        if (!CanExplainSelected || _aiAnalyzer is null || SelectedCandidate is not { } candidate) return;
        CancelExplanation();
        var cts = new CancellationTokenSource();
        _explanationCts = cts;
        long version = Interlocked.Increment(ref _explanationVersion);
        long run = Interlocked.Read(ref _runId);
        ClearExplanation("正在生成本地只读解释…");
        IsLoadingExplanation = true;
        try
        {
            var result = await _aiAnalyzer.AnalyzeAsync(new CleanupAIRequest(candidate.Candidate), cts.Token)
                .ConfigureAwait(false);
            await _ui.InvokeAsync(() =>
            {
                if (!IsCurrentExplanation(version, run, candidate)) return;
                ExplanationConfidence = result.Confidence;
                ExplanationText = result.Explanation;
                var warnings = result.WarningMessages.ToList();
                bool explainsLocalOnly = warnings.Any(warning =>
                    warning.Contains("本地", StringComparison.OrdinalIgnoreCase)
                    || (warning.Contains("未调用", StringComparison.OrdinalIgnoreCase)
                        && warning.Contains("AI", StringComparison.OrdinalIgnoreCase)));
                bool deniesDeletionAuthority = warnings.Any(warning =>
                    warning.Contains("不授予删除权限", StringComparison.OrdinalIgnoreCase));
                if (!explainsLocalOnly)
                    warnings.Add("当前为本地模拟解释，未调用外部 AI 模型或网络服务。");
                if (!deniesDeletionAuthority)
                    warnings.Add("解释不授予删除权限。");
                ExplanationWarnings = warnings;
                ExplanationStatus = "补充解释仅基于元数据；不改变原清理规则、勾选或文件状态。";
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            await _ui.InvokeAsync(() =>
            {
                if (IsCurrentExplanation(version, run, candidate))
                    ExplanationStatus = $"只读解释不可用：{ex.Message}";
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            if (ReferenceEquals(_explanationCts, cts))
            {
                _explanationCts = null;
                if (!_closed && version == Interlocked.Read(ref _explanationVersion))
                    await _ui.InvokeAsync(() =>
                    {
                        if (version == Interlocked.Read(ref _explanationVersion)) IsLoadingExplanation = false;
                    }, CancellationToken.None).ConfigureAwait(false);
            }
            cts.Dispose();
        }
    }

    [RelayCommand(CanExecute = nameof(CanQuarantineSelected))]
    public async Task QuarantineSelectedAsync()
    {
        if (!CanQuarantineSelected || _batchQuarantine is null) return;

        var targets = _rows
            .Where(r => r.IsSelected && r.IsEligibleForSelection && !r.Candidate.Item.IsDirectory)
            .ToList();
        if (targets.Any(row => row.AnalyzedObjectIdentity is null or { IsValid: false }))
        {
            StatusMessage = "部分候选缺少分析时文件对象标识；为防止路径被替换，已拒绝隔离。请重新分析并复核。";
            return;
        }
        if (targets.Count == 0)
        {
            StatusMessage = "没有可移入隔离区的普通文件（目录暂不支持隔离）。";
            return;
        }

        decimal estimatedBytes = targets.Sum(r => (decimal)r.Candidate.ReclaimableBytes);
        if (_batchConfirmation is not null && !_batchConfirmation.ConfirmBatchQuarantine(targets, estimatedBytes))
            return;

        var qCts = new CancellationTokenSource();
        _quarantineCts = qCts;
        IsQuarantining = true;
        StatusMessage = $"正在批量移入隔离区（0/{targets.Count:N0}）；文件仍在原盘，隔离释放 0 字节…";

        try
        {
            var progress = new Progress<(int Completed, int Total, string CurrentPath)>(p =>
            {
                if (!_closed)
                    StatusMessage = $"正在移入隔离区（{p.Completed:N0}/{p.Total:N0}）：{Path.GetFileName(p.CurrentPath)}";
            });

            var report = await Task.Run(
                () => _batchQuarantine.QuarantineBatchAsync(
                    targets.Select(t => (t.FullPath, t.AnalyzedObjectIdentity!.Value)), progress, qCts.Token),
                CancellationToken.None).ConfigureAwait(false);

            var succeededPaths = new HashSet<string>(
                report.Results.Where(r => r.Outcome.IsSuccess).Select(r => r.FullPath),
                StringComparer.OrdinalIgnoreCase);

            await _ui.InvokeAsync(() =>
            {
                if (_closed) return;
                foreach (var row in targets)
                {
                    if (!succeededPaths.Contains(row.FullPath)) continue;
                    row.PropertyChanged -= RowSelectionChanged;
                    if (ReferenceEquals(SelectedCandidate, row)) SelectedCandidate = null;
                    _rows.Remove(row);
                    switch (row.Candidate.RiskLevel)
                    {
                        case JunkRiskLevel.Safe: SafeCount--; break;
                        case JunkRiskLevel.Review: ReviewCount--; break;
                        case JunkRiskLevel.Protected: ProtectedCount--; break;
                    }
                }
                CandidateCount = _rows.Count;
                OnPropertyChanged(nameof(FilteredCount));
                UpdateSelectionTotals();
                SelectSafeVisibleCommand.NotifyCanExecuteChanged();
                ClearSelectionCommand.NotifyCanExecuteChanged();

                if (report.WasCancelled)
                {
                    StatusMessage = $"批量隔离已取消：已移入隔离区 {report.SucceededCount:N0} 项，未处理或失败 {report.TotalRequested - report.SucceededCount:N0} 项（文件仍在原盘，隔离释放 0 字节）。";
                }
                else if (report.FailedCount == 0)
                {
                    StatusMessage = $"批量隔离完成：已移入隔离区 {report.SucceededCount:N0} 项（文件仍在原盘，隔离释放 0 字节；可在“隔离区”还原）。";
                }
                else
                {
                    var firstFailure = report.Results.First(r => !r.Outcome.IsSuccess);
                    StatusMessage = $"批量隔离结束：成功 {report.SucceededCount:N0} 项，未移入 {report.FailedCount:N0} 项（首个原因：{firstFailure.Outcome.Message}）。";
                }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                await _ui.InvokeAsync(() => StatusMessage = $"批量隔离失败：{ex.Message}", CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            if (!_closed)
            {
                await _ui.InvokeAsync(() => IsQuarantining = false, CancellationToken.None).ConfigureAwait(false);
            }
            if (ReferenceEquals(_quarantineCts, qCts)) _quarantineCts = null;
            qCts.Dispose();
        }
    }

    private async Task<bool> RunAsync(string scope, DateTime referenceTime, long run, CancellationToken token)
    {
        long cursor = 0;
        int displayed = 0, analyzedDelta = 0;
        var batch = new List<CleanupCandidateRowViewModel>(UiBatchSize);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var page = await _reader.GetIndexPageAsync(scope, cursor, PageSize, token).ConfigureAwait(false);
                if (page.Count > PageSize) throw new InvalidDataException("索引分页超出约定大小。");
                if (page.Count == 0) return false;
                foreach (var item in page)
                {
                    token.ThrowIfCancellationRequested();
                    if (item.Id <= cursor) throw new InvalidDataException("索引分页没有严格递增的 Id。");
                    cursor = item.Id;
                    var candidate = _analyzer.Analyze(item, referenceTime);
                    analyzedDelta++;
                    if (candidate is not null)
                    {
                        batch.Add(new CleanupCandidateRowViewModel(candidate));
                        displayed++;
                    }
                    if (analyzedDelta >= UiBatchSize || displayed >= _candidateLimit)
                    {
                        await FlushAsync(batch, analyzedDelta, run, token).ConfigureAwait(false);
                        batch.Clear(); analyzedDelta = 0;
                    }
                    if (displayed >= _candidateLimit) return true; // conservative partial status even at exact end
                }
                await FlushAsync(batch, analyzedDelta, run, token).ConfigureAwait(false);
                batch.Clear(); analyzedDelta = 0;
            }
        }
        finally
        {
            await FlushAsync(batch, analyzedDelta, run, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private Task FlushAsync(List<CleanupCandidateRowViewModel> batch, int analyzed, long run, CancellationToken token)
    {
        if (analyzed == 0) return Task.CompletedTask;
        var rows = batch.ToArray(); // worker can reuse its buffer only after this awaited publication
        return PublishAsync(run, () =>
        {
            foreach (var row in rows)
            {
                row.PropertyChanged += RowSelectionChanged;
                switch (row.Candidate.RiskLevel)
                {
                    case JunkRiskLevel.Safe: SafeCount++; break;
                    case JunkRiskLevel.Review: ReviewCount++; break;
                    case JunkRiskLevel.Protected: ProtectedCount++; break;
                }
            }
            _rows.AddBatch(rows);
            AnalyzedCount += analyzed;
            CandidateCount = _rows.Count;
            UpdateSelectionTotals();
        }, token);
    }
    private Task PublishAsync(long run, Action action, CancellationToken token)
    {
        if (_closed) return Task.CompletedTask;
        return _ui.InvokeAsync(() => { if (!_closed && run == Interlocked.Read(ref _runId)) action(); }, token);
    }
    private async Task PublishTerminalAsync(long run, string status)
    {
        try { await PublishAsync(run, () => { IsPartial = true; HasCompletedRun = true; StatusMessage = status; }, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Cleanup UI status: {ex.Message}"); }
    }
    private void ResetRows()
    {
        foreach (var row in _rows) row.PropertyChanged -= RowSelectionChanged;
        SelectedCandidate = null;
        _rows.Clear();
        AnalyzedCount = 0; CandidateCount = SafeCount = ReviewCount = ProtectedCount = 0;
        SelectedCount = 0; SelectedEstimatedBytes = 0; IsPartial = false; HasCompletedRun = false;
    }
    private bool IsVisible(CleanupCandidateRowViewModel row)
    {
        bool riskMatches = SelectedRiskFilter switch
        {
            CleanupRiskFilter.Safe => row.Candidate.RiskLevel == JunkRiskLevel.Safe,
            CleanupRiskFilter.Review => row.Candidate.RiskLevel == JunkRiskLevel.Review,
            CleanupRiskFilter.Protected => row.Candidate.RiskLevel == JunkRiskLevel.Protected,
            _ => true
        };
        if (!riskMatches) return false;
        string keyword = CandidateFilterText.Trim();
        if (keyword.Length == 0) return true;
        return row.FileName?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true
            || row.FullPath?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true
            || row.Reason?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true;
    }

    private void RefreshCandidateFilter()
    {
        FilteredCandidates = _rows.Where(IsVisible).ToArray();
        OnPropertyChanged(nameof(FilteredCandidates));
        OnPropertyChanged(nameof(FilteredCount));
        OnPropertyChanged(nameof(HasCandidatesButNoFilterMatches));
        if (SelectedCandidate is { } selected && !FilteredCandidates.Contains(selected))
            SelectedCandidate = null;
        SelectSafeVisibleCommand.NotifyCanExecuteChanged();
        ClearSelectionCommand.NotifyCanExecuteChanged();
    }

    private bool IsCurrentExplanation(long version, long run, CleanupCandidateRowViewModel candidate)
        => !_closed && !IsRunning && !IsQuarantining
           && version == Interlocked.Read(ref _explanationVersion)
           && run == Interlocked.Read(ref _runId)
           && ReferenceEquals(SelectedCandidate, candidate);

    private void CancelExplanation()
    {
        Interlocked.Increment(ref _explanationVersion);
        var cts = _explanationCts;
        if (cts is null) return;
        ClearExplanation("只读解释已取消；可再次请求。");
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void ClearExplanation(string status)
    {
        IsLoadingExplanation = false;
        ExplanationConfidence = null;
        ExplanationText = string.Empty;
        ExplanationWarnings = Array.Empty<string>();
        ExplanationStatus = status;
    }

    private void RowSelectionChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(CleanupCandidateRowViewModel.IsSelected)) return;
        UpdateSelectionTotals();
        SelectSafeVisibleCommand.NotifyCanExecuteChanged();
        ClearSelectionCommand.NotifyCanExecuteChanged();
    }
    private void UpdateSelectionTotals()
    {
        int count = 0; decimal bytes = 0;
        foreach (var row in _rows)
            if (row.IsSelected && row.IsEligibleForSelection) { count++; bytes += row.Candidate.ReclaimableBytes; }
        SelectedCount = count; SelectedEstimatedBytes = bytes;
    }
    public void OnWindowClosing()
    {
        _closed = true;
        Interlocked.Increment(ref _runId);
        CancelExplanation();
        CancelAnalysis();
        ResetRows();
        IsRunning = false;
    }
}
