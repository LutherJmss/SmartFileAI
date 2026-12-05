using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;
using SmartFileAI.Core.Quarantine;

namespace SmartFileAI.UI.ViewModels;

public sealed record SortOption(FileSortMode Mode, string DisplayName);

public partial class MainViewModel : ObservableObject
{
    private readonly IFileScanner _scanner;
    private readonly IFileRepository _repository;
    private readonly IQuarantineService _quarantineService;
    private CancellationTokenSource? _scanCts;

    [ObservableProperty] private ObservableCollection<DirectoryNodeViewModel> _rootDrives = new();
    [ObservableProperty] private DirectoryNodeViewModel? _selectedNode;
    [ObservableProperty] private ObservableCollection<FileItem> _currentFiles = new();
    [ObservableProperty] private FileItem? _selectedFile;
    [ObservableProperty] private bool _isScanning;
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

    public MainViewModel(IFileScanner scanner, IFileRepository repository, IQuarantineService quarantineService)
    {
        _scanner = scanner;
        _repository = repository;
        _quarantineService = quarantineService;
        LoadDrives();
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

    partial void OnSelectedNodeChanged(DirectoryNodeViewModel? value)
    {
        if (!IsUsableDirectoryNode(value)) return;

        if (string.IsNullOrWhiteSpace(SearchKeyword))
            _ = LoadFilesSafelyAsync(value!.FullPath);
        else
            _ = SearchAsync();
    }

    partial void OnSelectedSortModeChanged(FileSortMode value)
    {
        if (!string.IsNullOrWhiteSpace(SearchKeyword))
            _ = SearchAsync();
        else if (IsUsableDirectoryNode(SelectedNode))
            _ = LoadFilesSafelyAsync(SelectedNode!.FullPath);
    }

    private static bool IsUsableDirectoryNode(DirectoryNodeViewModel? node)
        => node is not null
           && !string.IsNullOrWhiteSpace(node.FullPath)
           && !string.Equals(node.Name, "Loading...", StringComparison.Ordinal);

    private async Task LoadFilesSafelyAsync(string path)
    {
        try { await LoadFilesForDirectoryAsync(path); }
        catch (Exception ex) { StatusMessage = $"目录加载失败: {ex.Message}"; }
    }

    [RelayCommand]
    public async Task LoadFilesForDirectoryAsync(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            StatusMessage = "目录加载失败: 路径为空";
            return;
        }

        if (QuarantinePaths.IsQuarantinePath(directoryPath))
        {
            CurrentFiles.Clear();
            StatusMessage = "隔离区已从扫描/文件列表排除。";
            return;
        }

        var sortMode = SelectedSortMode;
        var dbFiles = (await _repository.GetFilesByDirectoryAsync(directoryPath, sortMode))
            .Where(f => !QuarantinePaths.IsQuarantinePath(f.FullPath)).ToList();
        List<FileItem> items = dbFiles;
        if (items.Count == 0 && Directory.Exists(directoryPath))
        {
            items = ApplyLocalSorting(await Task.Run(() => EnumerateDirectorySnapshot(directoryPath)), sortMode).ToList();
        }

        if (sortMode != SelectedSortMode) return;
        CurrentFiles.Clear();
        foreach (var item in items) CurrentFiles.Add(item);
        StatusMessage = $"已加载 {CurrentFiles.Count:N0} 个项目";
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
    public async Task SearchAsync()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(SearchKeyword))
            {
                if (IsUsableDirectoryNode(SelectedNode))
                    await LoadFilesForDirectoryAsync(SelectedNode!.FullPath);
                else
                    CurrentFiles.Clear();
                return;
            }

            string? scopePath = IsUsableDirectoryNode(SelectedNode) ? SelectedNode!.FullPath : null;
            var sortMode = SelectedSortMode;
            var results = await _repository.SearchFilesAsync(SearchKeyword.Trim(), null, 500, scopePath, sortMode);
            if (sortMode != SelectedSortMode) return;

            CurrentFiles.Clear();
            foreach (var file in results.Where(f => !QuarantinePaths.IsQuarantinePath(f.FullPath))) CurrentFiles.Add(file);

            string scopeText = scopePath is null ? "全局索引" : scopePath;
            StatusMessage = $"搜索完成: {CurrentFiles.Count:N0} 个结果（范围: {scopeText}）";
        }
        catch (Exception ex)
        {
            StatusMessage = $"搜索失败: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task StartScanAsync()
    {
        if (IsScanning) return;
        if (SelectedNode is null && RootDrives.Count > 0) SelectedNode = RootDrives[0];
        string? targetPath = SelectedNode?.FullPath;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            StatusMessage = "没有可扫描的磁盘或目录";
            return;
        }

        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();
        var token = _scanCts.Token;
        IsScanning = true;
        ScannedFileCount = ScannedDirCount = ScannedTotalBytes = 0;
        StatusMessage = $"正在扫描: {targetPath}";
        int? scanHistoryId = null;

        var progress = new Progress<ScanProgressReport>(report =>
        {
            ScannedFileCount = report.ScannedFilesCount;
            ScannedDirCount = report.ScannedDirectoriesCount;
            ScannedTotalBytes = report.TotalScannedSizeBytes;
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

            StatusMessage = $"扫描完成: 索引 {ScannedFileCount:N0} 个文件";
            if (SelectedNode is not null) await LoadFilesForDirectoryAsync(SelectedNode.FullPath);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "扫描已取消";
        }
        catch (Exception ex)
        {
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
            if (Application.Current is App app) app.ShowCleanupExplorer(SelectedNode!.FullPath);
        }
        catch (Exception ex) { StatusMessage = $"安全清理窗口打开失败：{ex.Message}"; }
    }

    [RelayCommand]
    public async Task QuarantineSelectedFileAsync()
    {
        if (SelectedFile is null) return;
        if (SelectedFile.IsDirectory)
        {
            StatusMessage = "本轮只支持普通文件，不支持目录。";
            return;
        }

        var target = SelectedFile;
        string text = $"将以下文件移入隔离区？\n{target.FullPath}\n\n文件仍在原盘；隔离本身释放 0 字节。之后可在“隔离区”中还原。";
        if (MessageBox.Show(text, "确认移入隔离区", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        try
        {
            var outcome = await _quarantineService.QuarantineAsync(target.FullPath);
            if (outcome.IsSuccess)
            {
                CurrentFiles.Remove(target);
                SelectedFile = null;
                StatusMessage = $"已移入隔离区：{target.Name}（仍在原盘，未释放空间）";
            }
            else
            {
                StatusMessage = $"未移入隔离区：{outcome.Message}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"隔离失败：{ex.Message}";
        }
    }

    [RelayCommand]
    public void OpenQuarantine()
    {
        try
        {
            if (Application.Current is App app) app.ShowQuarantineWindow();
        }
        catch (Exception ex) { StatusMessage = $"隔离区窗口打开失败：{ex.Message}"; }
    }
}
