using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Security;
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
    private readonly IFileIdentityProvider? _identityProvider;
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
    [NotifyPropertyChangedFor(nameof(ScopeHint), nameof(ScanReadErrorSummaryText))]
    private long _scanReadErrorCount;
    public bool HasScanReadErrors => ScanReadErrorCount > 0;
    partial void OnScanReadErrorCountChanged(long value) => OnPropertyChanged(nameof(HasScanReadErrors));
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScanReadErrorSummaryText))]
    private long _scanReadErrorPathCount;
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
    [ObservableProperty] private bool _isScanReadErrorDetailsExpanded;
    [ObservableProperty] private IReadOnlyList<ScanReadErrorDetail> _scanReadErrorDetails = Array.Empty<ScanReadErrorDetail>();
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOmittedScanReadErrorDetails), nameof(OmittedScanReadErrorDetailText))]
    private long _omittedScanReadErrorDetailCount;
    public bool HasOmittedScanReadErrorDetails => OmittedScanReadErrorDetailCount > 0;
    public string OmittedScanReadErrorDetailText => $"另有 {OmittedScanReadErrorDetailCount:N0} 条失败详情未保留";
    public string ScanReadErrorSummaryText => FormatReadErrorSummary(ScanReadErrorCount, ScanReadErrorPathCount);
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
                return "扫描进行中：只读取文件信息并写入本地索引。切换左侧选择不会改变本次范围。";
            if (!IsUsableDirectoryNode(SelectedNode))
                return RootDrives.Count > 0
                    ? "尚未选择目录。请先在左侧目录树中选择要扫描的目录后再点击“开始扫描”。"
                    : "未发现可用的磁盘或目录。";
            if (SelectedNode!.IsDrive)
                return "已选择整个驱动器根目录，开始扫描前将再次确认。建议优先展开并选择具体子目录。";
            if (ScanState is not ScanState.Idle && !string.IsNullOrWhiteSpace(LastScanTarget)
                && string.Equals(LastScanTarget, SelectedNode!.FullPath, StringComparison.OrdinalIgnoreCase))
                return "范围已确认；可再次扫描以更新结果。";
            return "确认范围无误后点击“开始扫描”。扫描只读取文件信息并写入本地索引，不修改文件。";
        }
    }

    public MainViewModel(IFileScanner scanner, IFileRepository repository, IQuarantineService quarantineService,
        IMainUiInteraction? uiInteraction = null, bool autoLoadDrives = true,
        IFileIdentityProvider? identityProvider = null)
    {
        _scanner = scanner;
        _repository = repository;
        _quarantineService = quarantineService;
        _identityProvider = identityProvider;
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
            var indexedFiles = (await _repository.GetFilesByDirectoryAsync(directoryPath, sortMode))
                .Where(f => !QuarantinePaths.IsQuarantinePath(f.FullPath))
                .ToList();
            var dbFiles = await FilterIndexedItemsStillCurrentAsync(indexedFiles);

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

    private async Task<List<FileItem>> FilterIndexedItemsStillCurrentAsync(IReadOnlyList<FileItem> items)
    {
        var current = new List<FileItem>(items.Count);
        foreach (var item in items)
        {
            if (await IsIndexedItemStillCurrentAsync(item))
                current.Add(item);
        }
        return current;
    }

    private async Task<FileObjectIdentity> GetCurrentIdentityAsync(string path)
    {
        if (_identityProvider is not null)
            return await Task.Run(() => _identityProvider.GetCurrentIdentity(path));
        return await _quarantineService.GetCurrentIdentityAsync(path);
    }

    private async Task<bool> IsIndexedItemStillCurrentAsync(FileItem item)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(item.FullPath);
            bool isDirectory = (attributes & FileAttributes.Directory) != 0;
            if (isDirectory != item.IsDirectory || (attributes & FileAttributes.ReparsePoint) != 0)
                return false;
            if (isDirectory) return Directory.Exists(item.FullPath);

            var info = new FileInfo(item.FullPath);
            info.Refresh();
            if (!info.Exists || info.Length != item.Size
                || Math.Abs((info.LastWriteTimeUtc - item.ModifiedTime.ToUniversalTime()).TotalSeconds) >= 2)
                return false;

            FileObjectIdentity? indexedIdentity = FileObjectIdentity.FromPersisted(item.VolumeSerial, item.FileId);
            if (indexedIdentity is null || !indexedIdentity.Value.IsValid)
                return false;

            try
            {
                FileObjectIdentity currentIdentity = await GetCurrentIdentityAsync(item.FullPath);
                return currentIdentity.IsValid && indexedIdentity.Value.IsSameObject(currentIdentity);
            }
            catch
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException
            or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return false;
        }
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
            var results = (await _repository.SearchFilesAsync(keyword, null, 500, scopePath, sortMode))
                .Where(f => !QuarantinePaths.IsQuarantinePath(f.FullPath))
                .ToList();
            var currentResults = await FilterIndexedItemsStillCurrentAsync(results);
            if (!IsSearchResultStillCurrent(version, keyword, scopePath, sortMode))
                return;

            SelectedFile = null;
            CurrentFiles.Clear();
            foreach (var file in currentResults)
                CurrentFiles.Add(file);

            string scopeText = scopePath is null ? "全局索引" : scopePath;
            string hiddenNote = results.Count > currentResults.Count
                ? $"；已隐藏 {results.Count - currentResults.Count:N0} 条已失效或缺少对象身份的旧索引记录，重新扫描后可检索"
                : string.Empty;
            StatusMessage = $"搜索完成: {CurrentFiles.Count:N0} 个结果（范围: {scopeText}）{hiddenNote}";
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
        ScanReadErrorPathCount = 0;
        ScanReadErrorDetails = Array.Empty<ScanReadErrorDetail>();
        OmittedScanReadErrorDetailCount = 0;
        IsScanReadErrorDetailsExpanded = false;
        ScannedItemCount = 0;
        IsScanning = true;
        ScanState = ScanState.Scanning;
        ScannedFileCount = ScannedDirCount = ScannedTotalBytes = 0;
        IndexedFileCount = IndexedTotalBytes = 0;
        ScanMetricsLabel = "本次扫描统计";
        StatusMessage = "正在扫描…";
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
                StatusMessage = "扫描完成。";
                if (IsUsableDirectoryNode(SelectedNode))
                {
                    long freshnessVersion = Interlocked.Increment(ref _freshnessVersion);
                    if (string.IsNullOrWhiteSpace(SearchKeyword))
                        await LoadFilesForDirectoryAsync(SelectedNode!.FullPath);
                    else
                        await SearchAsync();
                    await RefreshIndexFreshnessAsync(SelectedNode!.FullPath, freshnessVersion);
                }
                StatusMessage = "扫描完成。";
            }
            else if (execution.Error is ScanPersistenceException persistenceError)
            {
                await FinishScanHistoryAsync(scanHistoryId, isCompleted: false,
                    persistenceError.PersistedFilesCount, persistenceError.PersistedSizeBytes);
                ScanState = ScanState.Failed;
                ScanReadErrorCount = persistenceError.ReadErrorCount;
                ScanReadErrorPathCount = ResolveReadErrorPathCount(persistenceError.ReadErrorCount,
                    persistenceError.DistinctReadErrorPathCount, persistenceError.ReadErrorDetails);
                ScanReadErrorDetails = persistenceError.ReadErrorDetails;
                OmittedScanReadErrorDetailCount = persistenceError.OmittedReadErrorDetailCount;
                string readErrorNote = FormatReadErrorSummary(persistenceError.ReadErrorCount, ScanReadErrorPathCount);
                StatusMessage = $"索引写入失败；已写入 {persistenceError.PersistedFilesCount:N0} 个文件。{(string.IsNullOrEmpty(readErrorNote) ? string.Empty : readErrorNote + "。")}{persistenceError.Message} 可重新扫描。";
            }
            else if (execution.Error is IncompleteScanException incomplete)
            {
                await FinishScanHistoryAsync(scanHistoryId, isCompleted: false, execution.PersistedFilesCount, execution.PersistedSizeBytes);
                if (incomplete.ScannedItemsCount > 0)
                {
                    ScanState = ScanState.PartiallyCompleted;
                    ScanReadErrorCount = incomplete.ReadErrorCount;
                    ScanReadErrorPathCount = ResolveReadErrorPathCount(incomplete.ReadErrorCount,
                        incomplete.DistinctReadErrorPathCount, incomplete.ReadErrorDetails);
                    StatusMessage = $"部分完成：{FormatReadErrorSummary(incomplete.ReadErrorCount, ScanReadErrorPathCount)}。可查看详情或重试。";
                    ScanReadErrorDetails = incomplete.ReadErrorDetails;
                    OmittedScanReadErrorDetailCount = incomplete.OmittedReadErrorDetailCount;
                }
                else
                {
                    ScanState = ScanState.Failed;
                    ScanReadErrorCount = incomplete.ReadErrorCount;
                    ScanReadErrorPathCount = ResolveReadErrorPathCount(incomplete.ReadErrorCount,
                        incomplete.DistinctReadErrorPathCount, incomplete.ReadErrorDetails);
                    ScanReadErrorDetails = incomplete.ReadErrorDetails;
                    OmittedScanReadErrorDetailCount = incomplete.OmittedReadErrorDetailCount;
                    StatusMessage = $"扫描失败：没有可用结果，{FormatReadErrorSummary(incomplete.ReadErrorCount, ScanReadErrorPathCount)}。可查看详情后重试。";
                }
            }
            else if (execution.Error is OperationCanceledException)
            {
                await FinishScanHistoryAsync(scanHistoryId, isCompleted: false, execution.PersistedFilesCount, execution.PersistedSizeBytes);
                ScanState = ScanState.Cancelled;
                if (execution.Error is ScanCancelledException cancelled)
                {
                    ScanReadErrorCount = cancelled.ReadErrorCount;
                    ScanReadErrorPathCount = ResolveReadErrorPathCount(cancelled.ReadErrorCount,
                        cancelled.DistinctReadErrorPathCount, cancelled.ReadErrorDetails);
                    ScanReadErrorDetails = cancelled.ReadErrorDetails;
                    OmittedScanReadErrorDetailCount = cancelled.OmittedReadErrorDetailCount;
                }
                StatusMessage = ScanReadErrorCount > 0
                    ? $"扫描已取消；统计为取消前数据。{FormatReadErrorSummary(ScanReadErrorCount, ScanReadErrorPathCount)}，可查看详情后重试。"
                    : "扫描已取消；统计为取消前数据。列表可能含旧索引结果。可再次扫描重试。";
            }
            else
            {
                await FinishScanHistoryAsync(scanHistoryId, isCompleted: false, execution.PersistedFilesCount, execution.PersistedSizeBytes);
                ScanState = ScanState.Failed;
                string readErrorSummary = FormatReadErrorSummary(ScanReadErrorCount, ScanReadErrorPathCount);
                StatusMessage = $"扫描失败：{execution.Error.Message}{(string.IsNullOrEmpty(readErrorSummary) ? string.Empty : "；" + readErrorSummary)}";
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
                            capture.LatestReport.ReadErrorCount, capture.LatestReport.ReadErrorDetails,
                            capture.LatestReport.OmittedReadErrorDetailCount,
                            capture.LatestReport.DistinctReadErrorPathCount);
                        break;
                    }
                    catch (Exception persistenceError)
                    {
                        var scanFailure = capture.LatestReport.ReadErrorCount > 0
                            ? new IncompleteScanException("扫描读取存在跳过项。", null,
                                capture.LatestReport.ReadErrorCount, yieldedItems, yieldedFiles,
                                capture.LatestReport.ScannedDirectoriesCount, yieldedBytes,
                                capture.LatestReport.ReadErrorDetails, capture.LatestReport.OmittedReadErrorDetailCount,
                                capture.LatestReport.DistinctReadErrorPathCount)
                            : null;
                        buffer.Clear(); // The repository owns transaction rollback; don't retry a failed batch implicitly.
                        throw new ScanPersistenceException(persistenceError, scanFailure,
                            persistedFiles, persistedDirectories, persistedBytes,
                            capture.LatestReport.ReadErrorCount, capture.LatestReport.ReadErrorDetails,
                            capture.LatestReport.OmittedReadErrorDetailCount,
                            capture.LatestReport.DistinctReadErrorPathCount);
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
                    var readErrorDetails = scanError switch
                    {
                        IncompleteScanException incomplete => incomplete.ReadErrorDetails,
                        ScanCancelledException cancelled => cancelled.ReadErrorDetails,
                        _ => capture.LatestReport.ReadErrorDetails ?? Array.Empty<ScanReadErrorDetail>()
                    };
                    long omittedDetails = scanError switch
                    {
                        IncompleteScanException incomplete => incomplete.OmittedReadErrorDetailCount,
                        ScanCancelledException cancelled => cancelled.OmittedReadErrorDetailCount,
                        _ => capture.LatestReport.OmittedReadErrorDetailCount
                    };
                    long distinctReadErrorPathCount = scanError switch
                    {
                        IncompleteScanException incomplete => incomplete.DistinctReadErrorPathCount,
                        ScanCancelledException cancelled => cancelled.DistinctReadErrorPathCount,
                        _ => capture.LatestReport.DistinctReadErrorPathCount
                    };
                    scanError = new ScanPersistenceException(persistenceError, scanError,
                        persistedFiles, persistedDirectories, persistedBytes, readErrorCount,
                        readErrorDetails, omittedDetails, distinctReadErrorPathCount);
                }

        }

        var finalReport = scanError switch
        {
            IncompleteScanException incomplete => new ScanProgressReport(targetPath, incomplete.ScannedFilesCount,
                incomplete.ScannedDirectoriesCount, incomplete.TotalScannedSizeBytes, incomplete.Message,
                incomplete.ReadErrorCount, incomplete.ScannedItemsCount,
                ReadErrorDetails: incomplete.ReadErrorDetails, OmittedReadErrorDetailCount: incomplete.OmittedReadErrorDetailCount,
                DistinctReadErrorPathCount: incomplete.DistinctReadErrorPathCount),
            ScanCancelledException cancelled => new ScanProgressReport(targetPath, cancelled.ScannedFilesCount,
                cancelled.ScannedDirectoriesCount, cancelled.TotalScannedSizeBytes, null,
                cancelled.ReadErrorCount, cancelled.ScannedItemsCount,
                persistedFiles, persistedDirectories, persistedBytes,
                cancelled.ReadErrorDetails, cancelled.OmittedReadErrorDetailCount, cancelled.DistinctReadErrorPathCount),
            ScanPersistenceException persistenceFailure => new ScanProgressReport(targetPath, yieldedFiles,
                capture.LatestReport.ScannedDirectoriesCount, yieldedBytes,
                persistenceFailure.Message, persistenceFailure.ReadErrorCount, yieldedItems,
                persistedFiles, persistedDirectories, persistedBytes,
                persistenceFailure.ReadErrorDetails, persistenceFailure.OmittedReadErrorDetailCount,
                persistenceFailure.DistinctReadErrorPathCount),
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

    private static long ResolveReadErrorPathCount(long eventCount, long distinctPathCount,
        IReadOnlyList<ScanReadErrorDetail> details)
    {
        if (distinctPathCount >= 0) return distinctPathCount;
        if (details.Count == eventCount)
            return details.Select(detail => detail.Path).Distinct(StringComparer.OrdinalIgnoreCase).LongCount();
        return eventCount <= 1 ? eventCount : -1;
    }

    private static string FormatReadErrorSummary(long eventCount, long distinctPathCount)
        => eventCount <= 0
            ? string.Empty
            : distinctPathCount >= 0
                ? $"读取失败事件 {eventCount:N0} 次，涉及 {distinctPathCount:N0} 个不同路径"
                : $"读取失败事件 {eventCount:N0} 次（不同路径数不可用）";

    private void ApplyScanReport(ScanProgressReport report)
    {
        ScannedFileCount = report.ScannedFilesCount;
        ScannedDirCount = report.ScannedDirectoriesCount;
        ScannedTotalBytes = report.TotalScannedSizeBytes;
        ScannedItemCount = report.ScannedItemsCount;
        ScanReadErrorCount = report.ReadErrorCount;
        if (report.ReadErrorDetails is { Count: > 0 })
            ScanReadErrorDetails = report.ReadErrorDetails;
        OmittedScanReadErrorDetailCount = report.OmittedReadErrorDetailCount;
        ScanReadErrorPathCount = ResolveReadErrorPathCount(report.ReadErrorCount,
            report.DistinctReadErrorPathCount, report.ReadErrorDetails ?? Array.Empty<ScanReadErrorDetail>());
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
    public void ToggleScanReadErrorDetails() => IsScanReadErrorDetailsExpanded = !IsScanReadErrorDetailsExpanded;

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
        FileObjectIdentity? indexedIdentity = FileObjectIdentity.FromPersisted(target.VolumeSerial, target.FileId);
        if (indexedIdentity is null || !indexedIdentity.Value.IsValid)
        {
            StatusMessage = "所选文件缺少有效的扫描时对象标识；可能是旧索引或实时目录快照。请重新扫描后再隔离。";
            return;
        }
        FileObjectIdentity expectedIdentity = indexedIdentity.Value;

        try
        {
            FileObjectIdentity currentIdentity = await GetCurrentIdentityAsync(target.FullPath);
            if (!currentIdentity.IsValid || !expectedIdentity.IsSameObject(currentIdentity))
            {
                StatusMessage = "当前文件对象与扫描索引记录不一致，可能已被替换；未隔离。请重新扫描并复核。";
                return;
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"无法验证当前文件对象：{ex.Message}；为避免隔离过期索引指向的新文件，已拒绝操作。";
            return;
        }
        if (_uiInteraction is not null && !_uiInteraction.ConfirmQuarantine(target.FullPath, expectedIdentity))
            return;

        try
        {
            FileObjectIdentity confirmedIdentity = await GetCurrentIdentityAsync(target.FullPath);
            if (!confirmedIdentity.IsSameObject(expectedIdentity))
            {
                StatusMessage = "确认期间文件对象已变化；未隔离。请刷新并重新确认。";
                return;
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"确认后无法验证文件对象：{ex.Message}；未隔离。";
            return;
        }

        // Re-check view identity after confirmation dialog returns.
        if (!IsViewVersionCurrent(viewVersion) || !ReferenceEquals(SelectedFile, target) || !CurrentFiles.Contains(target))
            return;

        try
        {
            var outcome = await _quarantineService.QuarantineAsync(target.FullPath, expectedIdentity);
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

    [RelayCommand]
    public void OpenAuditLog()
    {
        try
        {
            _uiInteraction?.ShowAuditLogWindow();
        }
        catch (Exception ex) { StatusMessage = $"操作日志窗口打开失败：{ex.Message}"; }
    }
}
