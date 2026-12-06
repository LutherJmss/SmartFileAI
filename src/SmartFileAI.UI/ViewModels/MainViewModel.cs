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
public enum ScanState { Idle, Scanning, Completed, Cancelled, Failed }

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
    /// <summary>True once the latest scan reported any skipped/unreadable item.</summary>
    [ObservableProperty] private bool _scanHadWarnings;
    /// <summary>R6.2: human-readable freshness of the latest completed scan covering the selected scope.</summary>
    [ObservableProperty] private string _indexFreshnessText = string.Empty;
    /// <summary>R6.2: true when the selected scope has never completed a scan or its index is older than 24h.</summary>
    [ObservableProperty] private bool _isIndexStale;
    [ObservableProperty] private string _statusMessage = "就绪";
    [ObservableProperty] private long _scannedFileCount;
    [ObservableProperty] private long _scannedDirCount;
    [ObservableProperty] private long _scannedTotalBytes;
    [ObservableProperty] private string _searchKeyword = string.Empty;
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
        ScanState.Cancelled => "已取消",
        ScanState.Failed => "未完成",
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
            IndexFreshnessText = string.Empty;
            IsIndexStale = false;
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

        _ = RefreshIndexFreshnessAsync(value!.FullPath, freshnessVersion);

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
            (IndexFreshnessText, IsIndexStale) = ScanSnapshotInfo.FormatFreshness(snapshot);
        }
        catch
        {
            if (freshnessVersion == Volatile.Read(ref _freshnessVersion)
                && string.Equals(SelectedNode?.FullPath, scopePath, StringComparison.OrdinalIgnoreCase))
            {
                IndexFreshnessText = "无法读取索引更新时间";
                IsIndexStale = true;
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
        ScanHadWarnings = false;
        IsScanning = true;
        ScanState = ScanState.Scanning;
        ScannedFileCount = ScannedDirCount = ScannedTotalBytes = 0;
        StatusMessage = $"正在扫描: {targetPath}";
        int? scanHistoryId = null;

        var progress = new Progress<ScanProgressReport>(report =>
        {
            ScannedFileCount = report.ScannedFilesCount;
            ScannedDirCount = report.ScannedDirectoriesCount;
            ScannedTotalBytes = report.TotalScannedSizeBytes;
            if (report.WarningMessage is not null) ScanHadWarnings = true;
            StatusMessage = report.WarningMessage is null ? $"扫描中: {report.CurrentDirectory}" : $"跳过: {report.WarningMessage}";
        });

        try
        {
            scanHistoryId = await _repository.RecordScanStartAsync(targetPath);
            await Task.Run(async () =>
            {
                var buffer = new List<FileItem>(1000);
                await foreach (var item in _scanner.ScanDirectoryAsync(targetPath, progress, token))
                {
                    buffer.Add(item);
                    if (buffer.Count >= 1000)
                    {
                        await _repository.BulkInsertOrUpdateAsync(buffer, token);
                        buffer.Clear();
                    }
                }
                if (buffer.Count > 0) await _repository.BulkInsertOrUpdateAsync(buffer, token);
            }, token);

            if (scanHistoryId.HasValue)
                await _repository.CompleteScanAsync(scanHistoryId.Value, ScannedFileCount, ScannedTotalBytes);

            ScanState = ScanState.Completed;
            StatusMessage = $"扫描完成: 索引 {ScannedFileCount:N0} 个文件";
            if (IsUsableDirectoryNode(SelectedNode))
            {
                long freshnessVersion = Interlocked.Increment(ref _freshnessVersion);
                if (string.IsNullOrWhiteSpace(SearchKeyword))
                    await LoadFilesForDirectoryAsync(SelectedNode!.FullPath);
                else
                    await SearchAsync();
                await RefreshIndexFreshnessAsync(SelectedNode!.FullPath, freshnessVersion);
            }
        }
        catch (OperationCanceledException)
        {
            ScanState = ScanState.Cancelled;
            StatusMessage = "扫描已取消";
        }
        catch (Exception ex)
        {
            ScanState = ScanState.Failed;
            StatusMessage = $"扫描失败: {ex.Message}";
        }
        finally
        {
            IsScanning = false;
            _scanCts?.Dispose();
            _scanCts = null;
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
