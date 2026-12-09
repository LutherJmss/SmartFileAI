using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;
using SmartFileAI.Core.Quarantine;
using SmartFileAI.UI.Services;

namespace SmartFileAI.UI.ViewModels;

public sealed record SortOption(FileSortMode Mode, string DisplayName);

/// <summary>Presentation-only phase of the most recent scan (R5). It does not gate any command.</summary>
public enum ScanState { Idle, Scanning, Completed, PartiallyCompleted, Cancelled, Failed }

public partial class MainViewModel : ObservableObject
{
    private readonly IFileScanner _scanner;
    private readonly IFileRepository _repository;
    private readonly IQuarantineService _quarantineService;
    private readonly IMainUiInteraction? _uiInteraction;
    private CancellationTokenSource? _scanCts;
    private long _viewVersion;
    private long _freshnessVersion;

    /// <summary>Most recently launched asynchronous view load/search task (for deterministic testing).</summary>
    internal Task LastViewOperationTask { get; private set; } = Task.CompletedTask;
    internal Task LastFreshnessOperationTask { get; private set; } = Task.CompletedTask;

    [ObservableProperty] private ObservableCollection<DirectoryNodeViewModel> _rootDrives = new();
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScopeDisplayPath), nameof(HasScopePath), nameof(ScopeHint))]
    [NotifyCanExecuteChangedFor(nameof(StartScanCommand))]
    private DirectoryNodeViewModel? _selectedNode;
    [ObservableProperty] private ObservableCollection<FileItem> _currentFiles = new();
    [ObservableProperty] private FileItem? _selectedFile;
    [ObservableProperty] private bool _isViewLoading;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScopeDisplayPath), nameof(HasScopePath), nameof(ScopeHint))]
    [NotifyCanExecuteChangedFor(nameof(StartScanCommand))]
    private bool _isScanning;

    // ---- R5/R6 presentation state (scan scope bar & index freshness) ----
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScopeDisplayPath), nameof(HasScopePath), nameof(ScopeHint))]
    private ScanState _scanState = ScanState.Idle;
    /// <summary>Absolute path captured when the latest scan started (the path actually being scanned).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScopeDisplayPath), nameof(HasScopePath), nameof(ScopeHint))]
    private string? _lastScanTarget;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScopeHint))]
    private long _scanReadErrorCount;
    [ObservableProperty] private long _scannedItemCount;
    [ObservableProperty] private string _scanMetricsLabel = "本次扫描 · 尚无结果";
    [ObservableProperty] private string _indexFreshnessText = "索引新鲜度：尚未选择范围";
    [ObservableProperty] private ScanIndexFreshnessState _indexFreshnessState = ScanIndexFreshnessState.Unknown;
    public string FileListSourceHint => string.IsNullOrWhiteSpace(SearchKeyword)
        ? "目录视图显示已索引项目；若无索引记录则回退直接读取目录，旧索引记录可能保留。"
        : "搜索结果来自本地索引；索引可能包含此前扫描时保留的记录。";
    /// <summary>Freshness state and timestamp for the latest complete scan covering the selected scope.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScopeHint))]
    private string _statusMessage = "就绪";
    [ObservableProperty] private long _scannedFileCount;
    [ObservableProperty] private long _scannedDirCount;
    [ObservableProperty] private long _scannedTotalBytes;
    [ObservableProperty] private long _indexedFileCount;
    [ObservableProperty] private long _indexedTotalBytes;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FileListSourceHint))]
    private string _searchKeyword = string.Empty;
    [ObservableProperty] private FileSortMode _selectedSortMode = FileSortMode.NameAscending;

    public IReadOnlyList<SortOption> SortOptions { get; } = new[]
    {
        new SortOption(FileSortMode.NameAscending, "名称"),
        new SortOption(FileSortMode.ModifiedNewest, "修改时间：最新优先"),
        new SortOption(FileSortMode.ModifiedOldest, "修改时间：最旧优先")
    };

    public ObservableCollection<DirectoryNodeViewModel> Drives => RootDrives;

    /// <summary>
    /// Absolute path shown in the scope bar: while scanning, the captured scan target (changing the tree
    /// selection does not change a running scan); otherwise the currently selected directory.
    /// </summary>
    public string ScopeDisplayPath => IsScanning && !string.IsNullOrWhiteSpace(LastScanTarget)
        ? LastScanTarget!
        : IsUsableDirectoryNode(SelectedNode) ? SelectedNode!.FullPath : string.Empty;

    public bool HasScopePath => !string.IsNullOrEmpty(ScopeDisplayPath);
    public bool CanStartScan => !IsScanning && IsUsableDirectoryNode(SelectedNode);

    /// <summary>One-line guidance under the scope path; mirrors the real StartScanAsync behaviour.</summary>
    public string ScopeHint
    {
        get
        {
            if (IsScanning)
                return "扫描进行中：只读取文件信息并写入本地索引。切换左侧选中的目录不会改变本次扫描范围。";
            if (!IsUsableDirectoryNode(SelectedNode))
                return RootDrives.Count > 0
                    ? "尚未选择目录。请先在左侧目录树中选择要扫描的目录后再点击“开始扫描”。"
                    : "未发现可用的磁盘或目录。";
            if (SelectedNode!.IsDrive)
                return "已选择整个驱动器根目录，开始扫描前将再次确认。建议优先展开并选择具体子目录。";
            if (ScanState is not ScanState.Idle && !string.IsNullOrWhiteSpace(LastScanTarget)
                && string.Equals(LastScanTarget, SelectedNode!.FullPath, StringComparison.OrdinalIgnoreCase))
                return $"该范围最近一次扫描：{ScanStateText}。可再次扫描以更新索引。";
            return "确认范围无误后点击“开始扫描”。扫描只读取文件信息并写入本地索引，不修改文件。";
        }
    }

    private string ScanStateText => ScanState switch
    {
        ScanState.Scanning => "扫描中",
        ScanState.Completed => "扫描完成",
        ScanState.PartiallyCompleted => "部分完成",
        ScanState.Cancelled => "已取消",
        ScanState.Failed => "扫描失败",
        _ => "就绪"
    };

    public MainViewModel(IFileScanner scanner, IFileRepository repository, IQuarantineService quarantineService,
        IMainUiInteraction? uiInteraction = null, bool autoLoadDrives = true)
    {
        _scanner = scanner;
        _repository = repository;
        _quarantineService = quarantineService;
        _uiInteraction = uiInteraction;
        if (autoLoadDrives) LoadDrives();
    }

    public void LoadDrives()
    {
        RootDrives.Clear();
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady))
        {
            string label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "本地磁盘" : drive.VolumeLabel;
            RootDrives.Add(new DirectoryNodeViewModel($"{label} ({drive.Name.TrimEnd('\\')})", drive.RootDirectory.FullName, true));
        }
    }

    private long BeginNewViewRequest(bool clearCurrentList)
    {
        long version = Interlocked.Increment(ref _viewVersion);
        // Clear selection immediately so an obsolete file from the previous view can never be targeted for quarantine.
        SelectedFile = null;
        if (clearCurrentList) CurrentFiles.Clear();
        return version;
    }

    private bool IsViewVersionCurrent(long version) => version == Volatile.Read(ref _viewVersion);

    private string? CurrentSelectedDirectoryPath()
        => IsUsableDirectoryNode(SelectedNode) ? SelectedNode!.FullPath : null;

    private static bool PathsEqualOrBothNull(string? left, string? right)
        => left is null && right is null
           || (left is not null && right is not null && string.Equals(left, right, StringComparison.OrdinalIgnoreCase));

    partial void OnSelectedNodeChanged(DirectoryNodeViewModel? value)
    {
        long freshnessVersion = Interlocked.Increment(ref _freshnessVersion);
        long viewVersion = BeginNewViewRequest(clearCurrentList: true);

        if (!IsUsableDirectoryNode(value))
        {
            IndexFreshnessText = "索引新鲜度：尚未选择范围";
            IndexFreshnessState = ScanIndexFreshnessState.Unknown;
            IsViewLoading = false;
            if (string.IsNullOrWhiteSpace(SearchKeyword))
            {
                StatusMessage = "就绪";
                LastViewOperationTask = Task.CompletedTask;
            }
            else
            {
                LastViewOperationTask = SearchCoreAsync(viewVersion);
            }
            return;
        }

        IndexFreshnessText = "正在检查上次完整扫描…";
        IndexFreshnessState = ScanIndexFreshnessState.Checking;
        LastFreshnessOperationTask = RefreshIndexFreshnessAsync(value!.FullPath, freshnessVersion);

        if (string.IsNullOrWhiteSpace(SearchKeyword))
            LastViewOperationTask = LoadFilesForDirectoryCoreAsync(value!.FullPath, viewVersion, requireSelectedNodeMatch: true);
        else
            LastViewOperationTask = SearchCoreAsync(viewVersion);
    }

    private async Task RefreshIndexFreshnessAsync(string scopePath, long freshnessVersion)
    {
        try
        {
            var snapshot = await _repository.GetLatestCompletedScanAsync(scopePath);
            if (freshnessVersion != Volatile.Read(ref _freshnessVersion)
                || !string.Equals(SelectedNode?.FullPath, scopePath, StringComparison.OrdinalIgnoreCase))
                return;
            var (freshnessText, isStale) = ScanSnapshotInfo.FormatFreshness(snapshot);
            IndexFreshnessText = freshnessText;
            IndexFreshnessState = snapshot is null
                ? ScanIndexFreshnessState.Stale
                : isStale ? ScanIndexFreshnessState.Stale : ScanIndexFreshnessState.Fresh;
        }
        catch
        {
            if (freshnessVersion == Volatile.Read(ref _freshnessVersion)
                && string.Equals(SelectedNode?.FullPath, scopePath, StringComparison.OrdinalIgnoreCase))
            {
                IndexFreshnessText = "上次完整扫描：更新时间暂不可用";
                IndexFreshnessState = ScanIndexFreshnessState.Unavailable;
            }
        }
    }

    partial void OnSelectedSortModeChanged(FileSortMode value)
    {
        if (!string.IsNullOrWhiteSpace(SearchKeyword))
        {
            long version = BeginNewViewRequest(clearCurrentList: false);
            LastViewOperationTask = SearchCoreAsync(version);
        }
        else if (IsUsableDirectoryNode(SelectedNode))
        {
            long version = BeginNewViewRequest(clearCurrentList: false);
            LastViewOperationTask = LoadFilesForDirectoryCoreAsync(SelectedNode!.FullPath, version, requireSelectedNodeMatch: true);
        }
        else
        {
            BeginNewViewRequest(clearCurrentList: false);
            IsViewLoading = false;
        }
    }

    private static bool IsUsableDirectoryNode(DirectoryNodeViewModel? node)
        => node is not null
           && !string.IsNullOrWhiteSpace(node.FullPath)
           && !string.Equals(node.Name, "Loading...", StringComparison.Ordinal);

    private static bool IsDriveRootPath(DirectoryNodeViewModel node, string path)
    {
        if (node.IsDrive) return true;
        try
        {
            string full = Path.GetFullPath(path);
            string? root = Path.GetPathRoot(full);
            return !string.IsNullOrEmpty(root) && string.Equals(full.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    [RelayCommand]
    public Task LoadFilesForDirectoryAsync(string directoryPath)
    {
        long version = BeginNewViewRequest(clearCurrentList: true);
        var task = LoadFilesForDirectoryCoreAsync(directoryPath, version, requireSelectedNodeMatch: false);
        LastViewOperationTask = task;
        return task;
    }

    private async Task LoadFilesForDirectoryCoreAsync(string directoryPath, long version, bool requireSelectedNodeMatch)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            if (IsViewVersionCurrent(version))
            {
                IsViewLoading = false;
                StatusMessage = "目录加载失败: 路径为空";
            }
            return;
        }

        if (QuarantinePaths.IsQuarantinePath(directoryPath))
        {
            if (IsViewVersionCurrent(version))
            {
                SelectedFile = null;
                CurrentFiles.Clear();
                IsViewLoading = false;
                StatusMessage = "隔离区已从扫描/文件列表排除。";
            }
            return;
        }

        IsViewLoading = true;
        var sortMode = SelectedSortMode;

        try
        {
            var dbFiles = (await _repository.GetFilesByDirectoryAsync(directoryPath, sortMode))
                .Where(f => !QuarantinePaths.IsQuarantinePath(f.FullPath)).ToList();

            if (!IsDirectoryResultStillCurrent(version, directoryPath, sortMode, requireSelectedNodeMatch))
                return;

            List<FileItem> items = dbFiles;
            if (items.Count == 0 && Directory.Exists(directoryPath))
            {
                var snapshot = await Task.Run(() => EnumerateDirectorySnapshot(directoryPath));
                if (!IsDirectoryResultStillCurrent(version, directoryPath, sortMode, requireSelectedNodeMatch))
                    return;
                items = ApplyLocalSorting(snapshot, sortMode).ToList();
            }

            if (!IsDirectoryResultStillCurrent(version, directoryPath, sortMode, requireSelectedNodeMatch))
                return;

            SelectedFile = null;
            CurrentFiles.Clear();
            foreach (var item in items) CurrentFiles.Add(item);
            StatusMessage = $"已加载 {CurrentFiles.Count:N0} 个项目";
        }
        catch (Exception ex)
        {
            // An obsolete request failing must never overwrite a newer directory's status or list.
            if (IsDirectoryResultStillCurrent(version, directoryPath, sortMode, requireSelectedNodeMatch))
                StatusMessage = $"目录加载失败: {ex.Message}";
        }
        finally
        {
            if (IsViewVersionCurrent(version))
                IsViewLoading = false;
        }
    }

    private bool IsDirectoryResultStillCurrent(long version, string directoryPath, FileSortMode sortMode, bool requireSelectedNodeMatch)
    {
        if (!IsViewVersionCurrent(version)) return false;
        if (sortMode != SelectedSortMode) return false;
        if (!string.IsNullOrWhiteSpace(SearchKeyword)) return false;
        if (requireSelectedNodeMatch && !PathsEqualOrBothNull(CurrentSelectedDirectoryPath(), directoryPath)) return false;
        return true;
    }

    private static List<FileItem> EnumerateDirectorySnapshot(string directoryPath)
    {
        var result = new List<FileItem>();
        try
        {
            foreach (var entry in new DirectoryInfo(directoryPath).EnumerateFileSystemInfos())
            {
                try
                {
                    if (QuarantinePaths.IsQuarantinePath(entry.FullName)) continue;
                    bool isDir = (entry.Attributes & FileAttributes.Directory) != 0;
                    result.Add(new FileItem
                    {
                        Name = entry.Name,
                        FullPath = entry.FullName,
                        ParentPath = directoryPath,
                        IsDirectory = isDir,
                        Size = isDir ? 0 : ((FileInfo)entry).Length,
                        Extension = isDir ? string.Empty : entry.Extension.ToLowerInvariant(),
                        CreatedTime = entry.CreationTime,
                        ModifiedTime = entry.LastWriteTime,
                        Attributes = entry.Attributes
                    });
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or FileNotFoundException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or DirectoryNotFoundException)
        {
        }
        return result.OrderByDescending(x => x.IsDirectory).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IOrderedEnumerable<FileItem> ApplyLocalSorting(IEnumerable<FileItem> items, FileSortMode sortMode)
        => sortMode switch
        {
            FileSortMode.ModifiedNewest => items.OrderByDescending(f => f.IsDirectory)
                .ThenByDescending(f => f.ModifiedTime).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase),
            FileSortMode.ModifiedOldest => items.OrderByDescending(f => f.IsDirectory)
                .ThenBy(f => f.ModifiedTime).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase),
            _ => items.OrderByDescending(f => f.IsDirectory).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
        };

    [RelayCommand]
    public Task SearchAsync()
    {
        long version = BeginNewViewRequest(clearCurrentList: true);
        var task = SearchCoreAsync(version);
        LastViewOperationTask = task;
        return task;
    }

    private async Task SearchCoreAsync(long version)
    {
        string keyword = SearchKeyword.Trim();
        if (string.IsNullOrEmpty(keyword))
        {
            if (IsUsableDirectoryNode(SelectedNode))
            {
                await LoadFilesForDirectoryCoreAsync(SelectedNode!.FullPath, version, requireSelectedNodeMatch: true);
            }
            else if (IsViewVersionCurrent(version))
            {
                SelectedFile = null;
                CurrentFiles.Clear();
                IsViewLoading = false;
                StatusMessage = "就绪";
            }
            return;
        }

        string? scopePath = CurrentSelectedDirectoryPath();
        var sortMode = SelectedSortMode;
        IsViewLoading = true;

        try
        {
            var results = await _repository.SearchFilesAsync(keyword, null, 500, scopePath, sortMode);
            if (!IsSearchResultStillCurrent(version, keyword, scopePath, sortMode))
                return;

            SelectedFile = null;
            CurrentFiles.Clear();
            foreach (var file in results.Where(f => !QuarantinePaths.IsQuarantinePath(f.FullPath)))
                CurrentFiles.Add(file);

            string scopeText = scopePath is null ? "全局索引" : scopePath;
            StatusMessage = $"搜索完成: {CurrentFiles.Count:N0} 个结果（范围: {scopeText}）";
        }
        catch (Exception ex)
        {
            if (IsSearchResultStillCurrent(version, keyword, scopePath, sortMode))
                StatusMessage = $"搜索失败: {ex.Message}";
        }
        finally
        {
            if (IsViewVersionCurrent(version))
                IsViewLoading = false;
        }
    }

    private bool IsSearchResultStillCurrent(long version, string keyword, string? scopePath, FileSortMode sortMode)
    {
        if (!IsViewVersionCurrent(version)) return false;
        if (sortMode != SelectedSortMode) return false;
        if (!string.Equals(SearchKeyword.Trim(), keyword, StringComparison.Ordinal)) return false;
        if (!PathsEqualOrBothNull(CurrentSelectedDirectoryPath(), scopePath)) return false;
        return true;
    }

    [RelayCommand(CanExecute = nameof(CanStartScan))]
    public async Task StartScanAsync()
    {
        if (IsScanning) return;
        if (!IsUsableDirectoryNode(SelectedNode))
        {
            StatusMessage = "请先在左侧目录树中选择要扫描的目录。";
            return;
        }
        string targetPath = SelectedNode!.FullPath;

        if (IsDriveRootPath(SelectedNode, targetPath))
        {
            if (_uiInteraction is not null && !_uiInteraction.ConfirmDriveRootScan(targetPath))
                return;
        }

        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();
        var token = _scanCts.Token;
        LastScanTarget = targetPath;
        ScanReadErrorCount = 0;
        ScannedItemCount = 0;
        IsScanning = true;
        ScanState = ScanState.Scanning;
        ScannedFileCount = ScannedDirCount = ScannedTotalBytes = 0;
        IndexedFileCount = IndexedTotalBytes = 0;
        ScanMetricsLabel = $"本次扫描发现 · DIRS 为实际遍历目录（含根目录） · {targetPath}";
        StatusMessage = $"正在扫描: {targetPath}";
        int? scanHistoryId = null;
        int progressOpen = 1;
        var progress = new ScanProgressReporter(report =>
        {
            if (Volatile.Read(ref progressOpen) == 1) ApplyScanReport(report);
        }, SynchronizationContext.Current);
        ScanExecutionResult? execution = null;
        string? terminalStatus = null;

        try
        {
            scanHistoryId = await _repository.RecordScanStartAsync(targetPath);
            execution = await Task.Run(() => ScanAndPersistAsync(targetPath, progress, token), CancellationToken.None);
            Interlocked.Exchange(ref progressOpen, 0);
            var report = execution.Report;
            ApplyScanReport(report);
            IndexedFileCount = execution.PersistedFilesCount;
            IndexedTotalBytes = execution.PersistedSizeBytes;

            if (execution.Error is null)
            {
                await FinishScanHistoryAsync(scanHistoryId, isCompleted: true, execution.PersistedFilesCount, execution.PersistedSizeBytes);
                ScanState = ScanState.Completed;
                StatusMessage = $"扫描完成：已扫描 {report.ScannedFilesCount:N0} 个文件";
                if (IsUsableDirectoryNode(SelectedNode))
                {
                    long freshnessVersion = Interlocked.Increment(ref _freshnessVersion);
                    if (string.IsNullOrWhiteSpace(SearchKeyword))
                        await LoadFilesForDirectoryAsync(SelectedNode!.FullPath);
                    else
                        await SearchAsync();
                    await RefreshIndexFreshnessAsync(SelectedNode!.FullPath, freshnessVersion);
                }
                StatusMessage = $"扫描完成：已扫描 {report.ScannedFilesCount:N0} 个文件";
            }
            else if (execution.Error is ScanPersistenceException persistenceError)
            {
                await FinishScanHistoryAsync(scanHistoryId, isCompleted: false,
                    persistenceError.PersistedFilesCount, persistenceError.PersistedSizeBytes);
                ScanState = ScanState.Failed;
                string readErrorNote = persistenceError.ReadErrorCount > 0
                    ? $"扫描阶段另有 {persistenceError.ReadErrorCount:N0} 项读取错误。"
                    : string.Empty;
                StatusMessage = $"索引写入失败；已写入 {persistenceError.PersistedFilesCount:N0} 个文件。{readErrorNote}{persistenceError.Message} 可重新扫描。";
            }
            else if (execution.Error is IncompleteScanException incomplete)
            {
                await FinishScanHistoryAsync(scanHistoryId, isCompleted: false, execution.PersistedFilesCount, execution.PersistedSizeBytes);
                if (incomplete.ScannedItemsCount > 0)
                {
                    ScanState = ScanState.PartiallyCompleted;
                    StatusMessage = $"部分完成：已扫描可访问内容，遇到 {incomplete.ReadErrorCount:N0} 项读取错误。可点击“开始扫描”重试。";
                }
                else
                {
                    ScanState = ScanState.Failed;
                    StatusMessage = $"扫描失败：没有可用结果，遇到 {incomplete.ReadErrorCount:N0} 项读取错误。请确认范围可访问后重试。";
                }
            }
            else if (execution.Error is OperationCanceledException)
            {
                await FinishScanHistoryAsync(scanHistoryId, isCompleted: false, execution.PersistedFilesCount, execution.PersistedSizeBytes);
                ScanState = ScanState.Cancelled;
                StatusMessage = "扫描已取消；计数仅代表取消前已扫描内容，列表可能含部分本次结果。可再次扫描重试。";
            }
            else
            {
                await FinishScanHistoryAsync(scanHistoryId, isCompleted: false, execution.PersistedFilesCount, execution.PersistedSizeBytes);
                ScanState = ScanState.Failed;
                StatusMessage = $"扫描失败：{execution.Error.Message}";
            }
            terminalStatus = StatusMessage;
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref progressOpen, 0);
            terminalStatus = $"扫描失败：{ex.Message}";
            ScanState = ScanState.Failed;
            StatusMessage = terminalStatus;
            await TryFinishScanHistoryAsync(scanHistoryId, IndexedFileCount, IndexedTotalBytes);
        }
        finally
        {
            Interlocked.Exchange(ref progressOpen, 0);
            if (IsUsableDirectoryNode(SelectedNode))
            {
                long freshnessVersion = Interlocked.Increment(ref _freshnessVersion);
                if (string.IsNullOrWhiteSpace(SearchKeyword))
                    await LoadFilesForDirectoryAsync(SelectedNode!.FullPath);
                else
                    await SearchAsync();
                await RefreshIndexFreshnessAsync(SelectedNode!.FullPath, freshnessVersion);
            }
            StatusMessage = terminalStatus ?? StatusMessage;
            IsScanning = false;
            _scanCts?.Dispose();
            _scanCts = null;
        }
    }

    private async Task<ScanExecutionResult> ScanAndPersistAsync(string targetPath, IProgress<ScanProgressReport> uiProgress,
        CancellationToken cancellationToken)
    {
        var capture = new ScanProgressCapture(uiProgress);
        var buffer = new List<FileItem>(1000);
        Exception? scanError = null;
        bool discardTailBuffer = false;
        long yieldedItems = 0;
        long yieldedFiles = 0;
        long yieldedBytes = 0;
        long persistedFiles = 0;
        long persistedDirectories = 0;
        long persistedBytes = 0;
        try
        {
            await foreach (var item in _scanner.ScanDirectoryAsync(targetPath, capture, cancellationToken))
            {
                yieldedItems++;
                if (!item.IsDirectory)
                {
                    yieldedFiles++;
                    yieldedBytes += item.Size;
                }
                buffer.Add(item);
                if (buffer.Count >= 1000)
                {
                    try
                    {
                        var written = await _repository.BulkInsertOrUpdateScanBatchAsync(buffer, cancellationToken);
                        persistedFiles += written.FileCount;
                        persistedDirectories += written.DirectoryCount;
                        persistedBytes += written.TotalSizeBytes;
                        capture.SetPersistedCounts(persistedFiles, persistedDirectories, persistedBytes);
                        buffer.Clear();
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        discardTailBuffer = true;
                        buffer.Clear(); // The atomic transaction was cancelled before commit and rolled back.
                        scanError = new ScanCancelledException(cancellationToken, yieldedItems, yieldedFiles,
                            capture.LatestReport.ScannedDirectoriesCount, yieldedBytes,
                            capture.LatestReport.ReadErrorCount);
                        break;
                    }
                    catch (Exception persistenceError)
                    {
                        var scanFailure = capture.LatestReport.ReadErrorCount > 0
                            ? new IncompleteScanException("扫描读取存在跳过项。", null,
                                capture.LatestReport.ReadErrorCount, yieldedItems, yieldedFiles,
                                capture.LatestReport.ScannedDirectoriesCount, yieldedBytes)
                            : null;
                        buffer.Clear(); // The repository owns transaction rollback; don't retry a failed batch implicitly.
                        throw new ScanPersistenceException(persistenceError, scanFailure,
                            persistedFiles, persistedDirectories, persistedBytes,
                            capture.LatestReport.ReadErrorCount);
                    }
                }
            }
        }
        catch (ScanPersistenceException ex)
        {
            scanError = ex;
        }
        catch (Exception ex)
        {
            scanError = ex;
        }

        if (discardTailBuffer)
            buffer.Clear();

        if (buffer.Count > 0)
        {
                try
                {
                    var written = await _repository.BulkInsertOrUpdateScanBatchAsync(buffer, CancellationToken.None);
                    persistedFiles += written.FileCount;
                    persistedDirectories += written.DirectoryCount;
                    persistedBytes += written.TotalSizeBytes;
                    capture.SetPersistedCounts(persistedFiles, persistedDirectories, persistedBytes);
                    buffer.Clear();
                }
                catch (Exception persistenceError)
                {
                    buffer.Clear();
                    long readErrorCount = scanError switch
                    {
                        IncompleteScanException incomplete => incomplete.ReadErrorCount,
                        ScanCancelledException cancelled => cancelled.ReadErrorCount,
                        _ => capture.LatestReport.ReadErrorCount
                    };
                    scanError = new ScanPersistenceException(persistenceError, scanError,
                        persistedFiles, persistedDirectories, persistedBytes, readErrorCount);
                }

        }

        var finalReport = scanError switch
        {
            IncompleteScanException incomplete => new ScanProgressReport(targetPath, incomplete.ScannedFilesCount,
                incomplete.ScannedDirectoriesCount, incomplete.TotalScannedSizeBytes, incomplete.Message,
                incomplete.ReadErrorCount, incomplete.ScannedItemsCount),
            ScanCancelledException cancelled => new ScanProgressReport(targetPath, cancelled.ScannedFilesCount,
                cancelled.ScannedDirectoriesCount, cancelled.TotalScannedSizeBytes, null,
                cancelled.ReadErrorCount, cancelled.ScannedItemsCount,
                persistedFiles, persistedDirectories, persistedBytes),
            ScanPersistenceException persistenceFailure => new ScanProgressReport(targetPath, yieldedFiles,
                capture.LatestReport.ScannedDirectoriesCount, yieldedBytes,
                persistenceFailure.Message, persistenceFailure.ReadErrorCount, yieldedItems,
                persistedFiles, persistedDirectories, persistedBytes),
            _ => capture.LatestReport with
            {
                ScannedFilesCount = yieldedFiles,
                ScannedDirectoriesCount = capture.LatestReport.ScannedDirectoriesCount,
                TotalScannedSizeBytes = yieldedBytes,
                ScannedItemsCount = yieldedItems
            }
        };
        finalReport = finalReport with
        {
            IndexedFilesCount = persistedFiles,
            IndexedDirectoriesCount = persistedDirectories,
            IndexedSizeBytes = persistedBytes
        };
        return new ScanExecutionResult(finalReport, scanError, persistedFiles, persistedDirectories, persistedBytes);
    }

    private async Task FinishScanHistoryAsync(int? scanHistoryId, bool isCompleted, long fileCount, long totalSize)
    {
        if (!scanHistoryId.HasValue) return;
        if (isCompleted)
            await _repository.CompleteScanAsync(scanHistoryId.Value, fileCount, totalSize);
        else
            await _repository.FinishIncompleteScanAsync(scanHistoryId.Value, fileCount, totalSize);
    }

    private async Task TryFinishScanHistoryAsync(int? scanHistoryId, long fileCount, long totalSize)
    {
        try { await FinishScanHistoryAsync(scanHistoryId, isCompleted: false, fileCount, totalSize); }
        catch { }
    }

    private void ApplyScanReport(ScanProgressReport report)
    {
        ScannedFileCount = report.ScannedFilesCount;
        ScannedDirCount = report.ScannedDirectoriesCount;
        ScannedTotalBytes = report.TotalScannedSizeBytes;
        ScannedItemCount = report.ScannedItemsCount;
        ScanReadErrorCount = report.ReadErrorCount;
        IndexedFileCount = report.IndexedFilesCount;
        IndexedTotalBytes = report.IndexedSizeBytes;
    }

    private sealed record ScanExecutionResult(ScanProgressReport Report, Exception? Error,
        long PersistedFilesCount, long PersistedDirectoriesCount, long PersistedSizeBytes);

    private sealed class ScanProgressCapture(IProgress<ScanProgressReport> target) : IProgress<ScanProgressReport>, IScanProgressObserver
    {
        private static readonly TimeSpan UiReportInterval = TimeSpan.FromMilliseconds(150);
        private DateTime _lastUiReport = DateTime.MinValue;

        public ScanProgressReport LatestReport { get; private set; } = new(string.Empty, 0, 0, 0);

        public void Observe(ScanProgressReport report)
            => LatestReport = report with
            {
                IndexedFilesCount = LatestReport.IndexedFilesCount,
                IndexedDirectoriesCount = LatestReport.IndexedDirectoriesCount,
                IndexedSizeBytes = LatestReport.IndexedSizeBytes
            };

        public void SetPersistedCounts(long files, long directories, long bytes)
        {
            LatestReport = LatestReport with
            {
                IndexedFilesCount = files,
                IndexedDirectoriesCount = directories,
                IndexedSizeBytes = bytes
            };
            target.Report(LatestReport);
        }

        public void Report(ScanProgressReport value)
        {
            Observe(value);
            DateTime now = DateTime.UtcNow;
            if (value.WarningMessage is not null || now - _lastUiReport >= UiReportInterval)
            {
                _lastUiReport = now;
                target.Report(LatestReport);
            }
        }
    }

    private sealed class ScanProgressReporter(Action<ScanProgressReport> callback, SynchronizationContext? context)
        : IProgress<ScanProgressReport>
    {
        public void Report(ScanProgressReport value)
        {
            if (context is null || ReferenceEquals(SynchronizationContext.Current, context))
                callback(value);
            else
                context.Post(static state =>
                {
                    var (action, report) = ((Action<ScanProgressReport>, ScanProgressReport))state!;
                    action(report);
                }, (callback, value));
        }
    }

    [RelayCommand]
    public void CancelScan() => _scanCts?.Cancel();

    [RelayCommand]
    public void OpenCleanupExplorer()
    {
        if (!IsUsableDirectoryNode(SelectedNode))
        {
            StatusMessage = "请先选择一个目录或驱动器。";
            return;
        }
        try
        {
            _uiInteraction?.ShowCleanupExplorer(SelectedNode!.FullPath);
        }
        catch (Exception ex) { StatusMessage = $"安全清理窗口打开失败：{ex.Message}"; }
    }

    [RelayCommand]
    public async Task QuarantineSelectedFileAsync()
    {
        // Guard against acting on an obsolete selection while switching directories or searching.
        if (IsViewLoading || SelectedFile is null || !CurrentFiles.Contains(SelectedFile)) return;
        if (SelectedFile.IsDirectory)
        {
            StatusMessage = "本轮只支持普通文件，不支持目录。";
            return;
        }

        long viewVersion = Volatile.Read(ref _viewVersion);
        var target = SelectedFile;
        if (_uiInteraction is not null && !_uiInteraction.ConfirmQuarantine(target.FullPath))
            return;

        // Re-check view identity after confirmation dialog returns.
        if (!IsViewVersionCurrent(viewVersion) || !ReferenceEquals(SelectedFile, target) || !CurrentFiles.Contains(target))
            return;

        try
        {
            var outcome = await _quarantineService.QuarantineAsync(target.FullPath);
            if (!IsViewVersionCurrent(viewVersion)) return;
            if (outcome.IsSuccess)
            {
                if (CurrentFiles.Contains(target)) CurrentFiles.Remove(target);
                if (ReferenceEquals(SelectedFile, target)) SelectedFile = null;
                StatusMessage = $"已移入隔离区：{target.Name}（文件仍在原盘，隔离释放 0 字节）";
            }
            else
            {
                StatusMessage = $"未移入隔离区：{outcome.Message}";
            }
        }
        catch (Exception ex)
        {
            if (IsViewVersionCurrent(viewVersion))
                StatusMessage = $"隔离失败：{ex.Message}";
        }
    }

    [RelayCommand]
    public void OpenQuarantine()
    {
        try
        {
            _uiInteraction?.ShowQuarantineWindow();
        }
        catch (Exception ex) { StatusMessage = $"隔离区窗口打开失败：{ex.Message}"; }
    }
}
