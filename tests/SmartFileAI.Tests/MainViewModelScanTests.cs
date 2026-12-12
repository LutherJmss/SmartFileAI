using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;
using SmartFileAI.Database;
using SmartFileAI.FileOperations.Quarantine;
using SmartFileAI.Scanner;
using SmartFileAI.UI.ViewModels;
using Xunit;

namespace SmartFileAI.Tests;

public sealed class MainViewModelScanTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"smartfileai-scan-vm-{Guid.NewGuid():N}");
    private readonly string _dbPath;

    public MainViewModelScanTests()
    {
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "scan.db");
        using var context = new SmartFileAIDbContext(_dbPath);
        context.InitializeDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task DirectoryView_FiltersDeletedAndReplacedStaleIndexRows()
    {
        string target = MakeDirectory("stale-index-view");
        string deleted = Path.Combine(target, "deleted.tmp");
        string replaced = Path.Combine(target, "replaced.tmp");
        await File.WriteAllTextAsync(deleted, "A");
        await File.WriteAllTextAsync(replaced, "AAAAA");
        DateTime originalModifiedUtc = DateTime.UtcNow.AddDays(-2);
        File.SetLastWriteTimeUtc(replaced, originalModifiedUtc);
        using var repository = new FileRepository(_dbPath);
        var scanner = new NormalScanner(new WindowsFileIdentityProvider());
        var seedVm = CreateViewModel(scanner, repository, target);
        await seedVm.LastViewOperationTask;
        await seedVm.StartScanAsync();
        var quarantine = new NullQuarantineService();
        var vm = new MainViewModel(scanner, repository, quarantine, autoLoadDrives: false,
            identityProvider: new WindowsFileIdentityProvider())
        {
            SelectedNode = new DirectoryNodeViewModel(Path.GetFileName(target), target, false)
        };
        await vm.LastViewOperationTask;
        Assert.Equal(2, vm.CurrentFiles.Count); // A valid persisted identity for the same live object remains visible.

        File.Delete(deleted);
        File.Delete(replaced);
        await File.WriteAllTextAsync(replaced, "BBBBB");
        File.SetLastWriteTimeUtc(replaced, originalModifiedUtc);
        await vm.LoadFilesForDirectoryAsync(target);

        Assert.DoesNotContain(vm.CurrentFiles, item => item.FullPath == deleted);
        var liveReplacement = Assert.Single(vm.CurrentFiles);
        Assert.Equal(replaced, liveReplacement.FullPath);
        Assert.Null(FileObjectIdentity.FromPersisted(liveReplacement.VolumeSerial, liveReplacement.FileId));
        Assert.Contains("旧索引记录可能保留", vm.FileListSourceHint);
        Assert.Equal("已加载 1 个项目", vm.StatusMessage);

        vm.SelectedFile = liveReplacement;
        await vm.QuarantineSelectedFileAsync();
        Assert.Contains("缺少有效的扫描时对象标识", vm.StatusMessage);
        Assert.Empty(quarantine.QuarantinedPaths);

        vm.SearchKeyword = "replaced";
        await vm.SearchAsync();
        Assert.Empty(vm.CurrentFiles); // Search uses the same persisted-vs-live object identity check.
    }

    [Fact]
    public async Task FreshnessState_UsesUnknownCheckingFreshStaleAndUnavailableWithoutGreenUnknown()
    {
        string target = MakeDirectory("freshness-states");
        var repository = new ControllableFreshnessRepository();
        var vm = new MainViewModel(new EmptyScanner(), repository, new NullQuarantineService(), autoLoadDrives: false);

        Assert.Equal(ScanIndexFreshnessState.Unknown, vm.IndexFreshnessState);
        Assert.Equal("索引新鲜度：尚未选择范围", vm.IndexFreshnessText);

        repository.NextFreshness = new TaskCompletionSource<ScanSnapshotInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.SelectedNode = new DirectoryNodeViewModel("freshness-states", target, false);
        Assert.Equal(ScanIndexFreshnessState.Checking, vm.IndexFreshnessState);
        repository.NextFreshness.SetResult(new ScanSnapshotInfo(target, DateTime.UtcNow, 1, 1));
        await repository.LastFreshnessTask!;
        await vm.LastFreshnessOperationTask;
        Assert.Equal(ScanIndexFreshnessState.Fresh, vm.IndexFreshnessState);

        repository.NextFreshness = new TaskCompletionSource<ScanSnapshotInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.SelectedNode = new DirectoryNodeViewModel("never-scanned", Path.Combine(target, "never-scanned"), false);
        repository.NextFreshness.SetResult(null);
        await repository.LastFreshnessTask!;
        await vm.LastFreshnessOperationTask;
        Assert.Equal(ScanIndexFreshnessState.Stale, vm.IndexFreshnessState);
        Assert.Contains("尚未完成过完整扫描", vm.IndexFreshnessText);

        repository.NextFreshness = new TaskCompletionSource<ScanSnapshotInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.SelectedNode = new DirectoryNodeViewModel("child", Path.Combine(target, "child"), false);
        repository.NextFreshness.SetResult(new ScanSnapshotInfo(target, DateTime.UtcNow.AddDays(-2), 1, 1));
        await repository.LastFreshnessTask!;
        await vm.LastFreshnessOperationTask;
        Assert.Equal(ScanIndexFreshnessState.Stale, vm.IndexFreshnessState);

        repository.ThrowOnFreshness = true;
        vm.SelectedNode = new DirectoryNodeViewModel("other", Path.Combine(target, "other"), false);
        await Assert.ThrowsAsync<IOException>(() => repository.LastFreshnessTask!);
        await vm.LastFreshnessOperationTask;
        Assert.Equal(ScanIndexFreshnessState.Unavailable, vm.IndexFreshnessState);

        vm.SelectedNode = null;
        Assert.Equal(ScanIndexFreshnessState.Unknown, vm.IndexFreshnessState);
        Assert.Equal("索引新鲜度：尚未选择范围", vm.IndexFreshnessText);
    }

    [Fact]
    public async Task PartialScan_PersistsReadableItemsAndKeepsHistoryIncomplete()
    {
        string target = MakeDirectory("partial");
        string filePath = Path.Combine(target, "readable.txt");
        await File.WriteAllTextAsync(filePath, "readable");
        using var repository = new FileRepository(_dbPath);
        var scanner = ScannerWithDeniedDirectoryEnumeration(target);
        var vm = CreateViewModel(scanner, repository, target);
        await vm.LastViewOperationTask;

        await vm.StartScanAsync();

        Assert.Equal(ScanState.PartiallyCompleted, vm.ScanState);
        Assert.Equal(1, vm.ScanReadErrorCount);
        Assert.Equal("AccessDenied", Assert.Single(vm.ScanReadErrorDetails).Category);
        Assert.Equal(0, vm.OmittedScanReadErrorDetailCount);
        Assert.Equal(1, vm.ScannedFileCount);
        Assert.Equal(1, vm.IndexedFileCount);
        Assert.Equal(new FileInfo(filePath).Length, vm.ScannedTotalBytes);
        Assert.Equal(new FileInfo(filePath).Length, vm.IndexedTotalBytes);
        Assert.Contains("部分完成", vm.StatusMessage);
        Assert.Contains("1 次可恢复读取失败事件", vm.StatusMessage);
        Assert.True(vm.HasScanReadErrors);
        Assert.Single(vm.ScanReadErrorDetails);
        Assert.Contains("可查看详情或重试", vm.StatusMessage);
        Assert.Contains("已索引项目", vm.FileListSourceHint);
        Assert.Contains(filePath, (await repository.GetFilesByDirectoryAsync(target)).Select(item => item.FullPath));

        await using var context = new SmartFileAIDbContext(_dbPath);
        var history = Assert.Single(context.ScanHistories.AsEnumerable());
        Assert.False(history.IsCompleted);
        Assert.NotNull(history.EndTime);
        Assert.Equal(1, history.FileCount);
        Assert.Equal(new FileInfo(filePath).Length, history.TotalSizeBytes);
        Assert.Null(await repository.GetLatestCompletedScanAsync(target));
    }

    [Fact]
    public async Task PartialScan_TailWriteFailureIsReportedAsIndexWriteFailure()
    {
        string target = MakeDirectory("write-failure");
        var files = Enumerable.Range(0, 1001).Select(index => new FileItem
        {
            Name = $"readable-{index:D4}.txt",
            FullPath = Path.Combine(target, $"readable-{index:D4}.txt"),
            ParentPath = target,
            IsDirectory = false,
            Size = 12,
            Extension = ".txt",
            CreatedTime = DateTime.UtcNow,
            ModifiedTime = DateTime.UtcNow
        }).ToList();
        using var backing = new FileRepository(_dbPath);
        var repository = new FailTailWriteRepository(backing, successfulBatchesBeforeFailure: 1);
        var vm = CreateViewModel(new YieldManyThenIncompleteScanner(files), repository, target);
        await vm.LastViewOperationTask;

        await vm.StartScanAsync();

        Assert.Equal(ScanState.Failed, vm.ScanState);
        Assert.Contains("索引写入失败", vm.StatusMessage);
        Assert.Contains("已写入 1,000 个文件", vm.StatusMessage);
        Assert.Contains("另有 1 次可恢复读取失败事件", vm.StatusMessage);
        Assert.Equal(1001, vm.ScannedFileCount);
        Assert.Equal(1000, vm.IndexedFileCount);
        Assert.Equal(1001 * 12, vm.ScannedTotalBytes);
        Assert.Equal(1000 * 12, vm.IndexedTotalBytes);
        Assert.DoesNotContain("部分完成", vm.StatusMessage);
        Assert.Equal(1000, (await backing.GetFilesByDirectoryAsync(target)).Count());

        await using var context = new SmartFileAIDbContext(_dbPath);
        var history = Assert.Single(context.ScanHistories.AsEnumerable());
        Assert.False(history.IsCompleted);
        Assert.NotNull(history.EndTime);
        Assert.Equal(1000, history.FileCount);
        Assert.Equal(12000, history.TotalSizeBytes);
    }

    [Fact]
    public async Task FullBatchWriteFailure_PreservesPriorScannerReadWarnings()
    {
        string target = MakeDirectory("batch-write-failure");
        var files = CreateSyntheticFiles(target, 2000);
        using var backing = new FileRepository(_dbPath);
        var repository = new FailTailWriteRepository(backing, successfulBatchesBeforeFailure: 1);
        var vm = CreateViewModel(new WarningBeforeItemsScanner(files, readErrorCount: 2), repository, target);
        await vm.LastViewOperationTask;

        await vm.StartScanAsync();

        Assert.Equal(ScanState.Failed, vm.ScanState);
        Assert.Equal(2, vm.ScanReadErrorCount);
        Assert.Contains("另有 2 次可恢复读取失败事件", vm.StatusMessage);
        Assert.Equal(2, vm.ScanReadErrorDetails.Count);
        Assert.Equal(0, vm.OmittedScanReadErrorDetailCount);
        Assert.Equal(2000, vm.ScannedFileCount);
        Assert.Equal(1000, vm.IndexedFileCount);
        Assert.Equal("本次扫描统计", vm.ScanMetricsLabel);
        Assert.DoesNotContain(target, vm.ScanMetricsLabel);
        Assert.Equal(1000, (await backing.GetFilesByDirectoryAsync(target)).Count());
        Assert.Equal(1000, vm.IndexedFileCount);
        Assert.Equal(2000 * 12, vm.ScannedTotalBytes);
        Assert.Equal(1000 * 12, vm.IndexedTotalBytes);
        var indexedFile = (await backing.GetFilesByDirectoryAsync(target)).First(item => item.Name == "item-00000.txt");
        Assert.Null(indexedFile.FileId); // Synthetic scanner inputs do not claim a live file identity.
        Assert.Null(indexedFile.VolumeSerial);
        await using var context = new SmartFileAIDbContext(_dbPath);
        var history = Assert.Single(context.ScanHistories.AsEnumerable());
        Assert.False(history.IsCompleted);
        Assert.Equal(1000, history.FileCount);
        Assert.Equal(1000 * 12, history.TotalSizeBytes);
    }

    [Fact]
    public async Task CancellationDuringNthAtomicWriteBatch_RecordsOnlyCommittedBatches()
    {
        string target = MakeDirectory("cancel-during-batch");
        var files = CreateSyntheticFiles(target, 2001);
        using var backing = new FileRepository(_dbPath);
        var repository = new CancelSecondBatchRepository(backing);
        var vm = CreateViewModel(new YieldManyScanner(files), repository, target);
        await vm.LastViewOperationTask;

        Task scan = vm.StartScanAsync();
        await repository.SecondBatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.CancelScan();
        await scan.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ScanState.Cancelled, vm.ScanState);
        Assert.Contains("已取消", vm.StatusMessage);
        Assert.Equal(1000, vm.IndexedFileCount);
        Assert.Equal(1000 * 12, vm.IndexedTotalBytes);
        Assert.Equal(1000, (await backing.GetFilesByDirectoryAsync(target)).Count());
        await using var context = new SmartFileAIDbContext(_dbPath);
        var history = Assert.Single(context.ScanHistories.AsEnumerable());
        Assert.False(history.IsCompleted);
        Assert.Equal(1000, history.FileCount);
        Assert.Equal(1000 * 12, history.TotalSizeBytes);
    }

    [Fact]
    public async Task FullScanAndLegitimateEmptyDirectory_AreCompletedIndependently()
    {
        string populated = MakeDirectory("populated");
        string empty = MakeDirectory("empty");
        await File.WriteAllTextAsync(Path.Combine(populated, "one.txt"), "payload");
        using var repository = new FileRepository(_dbPath);

        var populatedVm = CreateViewModel(new NormalScanner(), repository, populated);
        await populatedVm.LastViewOperationTask;
        await populatedVm.StartScanAsync();
        Assert.Equal(ScanState.Completed, populatedVm.ScanState);
        Assert.Equal(1, populatedVm.ScannedFileCount);
        Assert.Equal(1, populatedVm.IndexedFileCount);
        Assert.Equal(populatedVm.ScannedTotalBytes, populatedVm.IndexedTotalBytes);

        var emptyVm = CreateViewModel(new NormalScanner(), repository, empty);
        await emptyVm.LastViewOperationTask;
        await emptyVm.StartScanAsync();
        Assert.Equal(ScanState.Completed, emptyVm.ScanState);
        Assert.Equal(0, emptyVm.ScannedFileCount);
        Assert.Contains("扫描完成", emptyVm.StatusMessage);

        await using var context = new SmartFileAIDbContext(_dbPath);
        Assert.Equal(2, context.ScanHistories.Count());
        Assert.All(context.ScanHistories, history => Assert.True(history.IsCompleted));
    }

    [Fact]
    public async Task RealScannerPersistsCapturedFileObjectIdentity()
    {
        string target = MakeDirectory("identity-scan");
        string filePath = Path.Combine(target, "identity.txt");
        await File.WriteAllTextAsync(filePath, "synthetic identity fixture");
        using var repository = new FileRepository(_dbPath);
        var vm = CreateViewModel(new NormalScanner(new WindowsFileIdentityProvider()), repository, target);
        await vm.LastViewOperationTask;

        await vm.StartScanAsync();

        var item = Assert.Single(await repository.GetFilesByDirectoryAsync(target));
        Assert.True(FileObjectIdentity.FromPersisted(item.VolumeSerial, item.FileId).HasValue);
    }

    [Fact]
    public async Task ReparseDirectoryEntries_DoNotInflateTraversedDirectoryCount()
    {
        string target = MakeDirectory("reparse-count");
        string regular = Path.Combine(target, "regular");
        string reparse = Path.Combine(target, "reparse");
        Directory.CreateDirectory(regular);
        Directory.CreateDirectory(reparse);
        var items = new[]
        {
            DirectoryItem(target, "regular", FileAttributes.Directory),
            DirectoryItem(target, "reparse", FileAttributes.Directory | FileAttributes.ReparsePoint)
        };
        using var repository = new FileRepository(_dbPath);
        var scanner = new NormalScanner(
            dir => dir.FullName == target
                ? new[] { new DirectoryInfo(regular), new DirectoryInfo(reparse) }
                : dir.EnumerateDirectories(),
            dir => dir.EnumerateFiles(),
            entry => entry.FullName == reparse
                ? entry.Attributes | FileAttributes.ReparsePoint
                : entry.Attributes);
        var vm = CreateViewModel(scanner, repository, target);
        await vm.LastViewOperationTask;

        await vm.StartScanAsync();

        Assert.Equal(ScanState.Completed, vm.ScanState);
        Assert.Equal(2, vm.ScannedDirCount); // Root plus the one traversed regular child.
        Assert.Equal(2, (await repository.GetFilesByDirectoryAsync(target)).Count(item => item.IsDirectory));
    }

    [Fact]
    public async Task FirstRunPartialScan_HasExplicitNoPriorCompleteTimestamp()
    {
        string target = MakeDirectory("first-partial");
        await File.WriteAllTextAsync(Path.Combine(target, "readable.txt"), "ok");
        using var repository = new FileRepository(_dbPath);
        var vm = CreateViewModel(ScannerWithDeniedDirectoryEnumeration(target), repository, target);
        await vm.LastViewOperationTask;

        await vm.StartScanAsync();

        Assert.Equal(ScanState.PartiallyCompleted, vm.ScanState);
        Assert.StartsWith("上次完整扫描：", vm.IndexFreshnessText);
        Assert.Contains("尚未完成过完整扫描", vm.IndexFreshnessText);
    }

    [Fact]
    public async Task NoReadableResultsAndFatalFailure_AreFailedNotPartial()
    {
        string unreadable = MakeDirectory("unreadable");
        string fatal = MakeDirectory("fatal");
        using var repository = new FileRepository(_dbPath);

        var deniedVm = CreateViewModel(new NormalScanner(
            _ => throw new UnauthorizedAccessException("synthetic root denial"),
            _ => throw new UnauthorizedAccessException("synthetic root denial"),
            entry => entry.Attributes), repository, unreadable);
        await deniedVm.LastViewOperationTask;
        await deniedVm.StartScanAsync();
        Assert.Equal(ScanState.Failed, deniedVm.ScanState);
        Assert.Contains("没有可用结果", deniedVm.StatusMessage);
        Assert.True(deniedVm.ScanReadErrorCount >= 1);
        Assert.True(deniedVm.HasScanReadErrors);
        Assert.NotEmpty(deniedVm.ScanReadErrorDetails);

        var fatalVm = CreateViewModel(new NormalScanner(
            _ => throw new InvalidOperationException("synthetic fatal failure"),
            dir => dir.EnumerateFiles(),
            entry => entry.Attributes), repository, fatal);
        await fatalVm.LastViewOperationTask;
        await fatalVm.StartScanAsync();
        Assert.Equal(ScanState.Failed, fatalVm.ScanState);
        Assert.Contains("synthetic fatal failure", fatalVm.StatusMessage);

        await using var context = new SmartFileAIDbContext(_dbPath);
        Assert.All(context.ScanHistories, history => Assert.False(history.IsCompleted));
        Assert.All(context.ScanHistories, history => Assert.NotNull(history.EndTime));
    }

    [Fact]
    public async Task Cancellation_RemainsCancelledAndStoresOnlyIncompleteHistory()
    {
        string target = MakeDirectory("cancelled");
        var scanner = new BlockingScanner();
        using var repository = new FileRepository(_dbPath);
        var vm = CreateViewModel(scanner, repository, target);
        await vm.LastViewOperationTask;

        Task scan = vm.StartScanAsync();
        await scanner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.CancelScan();
        await scan;

        Assert.Equal(ScanState.Cancelled, vm.ScanState);
        Assert.Contains("已取消", vm.StatusMessage);
        await using var context = new SmartFileAIDbContext(_dbPath);
        var history = Assert.Single(context.ScanHistories.AsEnumerable());
        Assert.False(history.IsCompleted);
        Assert.NotNull(history.EndTime);
    }

    [Fact]
    public async Task PartialScanAfterFullScan_KeepsTimestampAndCountersFromLatestFullRun()
    {
        string target = MakeDirectory("history");
        string fullFile = Path.Combine(target, "full.txt");
        await File.WriteAllTextAsync(fullFile, "complete");
        using var repository = new FileRepository(_dbPath);
        var scanner = new SequencedScanner(new NormalScanner(), ScannerWithDeniedDirectoryEnumeration(target));
        var vm = CreateViewModel(scanner, repository, target);
        await vm.LastViewOperationTask;

        await vm.StartScanAsync();
        Assert.Equal(ScanState.Completed, vm.ScanState);
        var firstSnapshot = await repository.GetLatestCompletedScanAsync(target);
        Assert.NotNull(firstSnapshot);
        Assert.Equal(1, firstSnapshot.FileCount);

        await vm.StartScanAsync();
        Assert.Equal(ScanState.PartiallyCompleted, vm.ScanState);
        Assert.Contains("上次完整扫描", vm.IndexFreshnessText);
        var latestCompleted = await repository.GetLatestCompletedScanAsync(target);
        Assert.Equal(firstSnapshot.CompletedAtUtc, latestCompleted!.CompletedAtUtc);
        Assert.Equal(firstSnapshot.FileCount, latestCompleted.FileCount);

        await using var context = new SmartFileAIDbContext(_dbPath);
        Assert.Equal(2, context.ScanHistories.Count());
        Assert.Single(context.ScanHistories.Where(history => history.IsCompleted));
        Assert.Single(context.ScanHistories.Where(history => !history.IsCompleted && history.EndTime != null));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch { }
    }

    private string MakeDirectory(string name)
    {
        string path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static NormalScanner ScannerWithDeniedDirectoryEnumeration(string target)
        => new(dir => string.Equals(dir.FullName, target, StringComparison.OrdinalIgnoreCase)
                ? throw new UnauthorizedAccessException("synthetic denied subdirectory enumeration")
                : dir.EnumerateDirectories(),
            dir => dir.EnumerateFiles(),
            entry => entry.Attributes);

    private static List<FileItem> CreateSyntheticFiles(string target, int count)
        => Enumerable.Range(0, count).Select(index => new FileItem
        {
            Name = $"item-{index:D5}.txt",
            FullPath = Path.Combine(target, $"item-{index:D5}.txt"),
            ParentPath = target,
            IsDirectory = false,
            Size = 12,
            Extension = ".txt",
            CreatedTime = DateTime.UtcNow,
            ModifiedTime = DateTime.UtcNow
        }).ToList();

    private static FileItem DirectoryItem(string parent, string name, FileAttributes attributes) => new()
    {
        Name = name,
        FullPath = Path.Combine(parent, name),
        ParentPath = parent,
        IsDirectory = true,
        Attributes = attributes,
        CreatedTime = DateTime.UtcNow,
        ModifiedTime = DateTime.UtcNow
    };

    private static MainViewModel CreateViewModel(IFileScanner scanner, IFileRepository repository, string target)
        => new(scanner, repository, new NullQuarantineService(), autoLoadDrives: false)
        {
            SelectedNode = new DirectoryNodeViewModel(Path.GetFileName(target), target, false)
        };

    private sealed class YieldManyScanner(IReadOnlyList<FileItem> items) : IFileScanner
    {
        public async IAsyncEnumerable<FileItem> ScanDirectoryAsync(string rootPath,
            IProgress<ScanProgressReport>? progress = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            progress?.Report(new ScanProgressReport(rootPath, 0, 1, 0));
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return item;
            }
            await Task.CompletedTask;
        }
    }

    private sealed class WarningBeforeItemsScanner(IReadOnlyList<FileItem> items, long readErrorCount) : IFileScanner
    {
        public async IAsyncEnumerable<FileItem> ScanDirectoryAsync(string rootPath,
            IProgress<ScanProgressReport>? progress = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var details = Enumerable.Range(0, checked((int)readErrorCount))
                .Select(index => new ScanReadErrorDetail(Path.Combine(rootPath, $"denied-{index}.tmp"),
                    "AccessDenied", "synthetic access denied", "无需提升权限；检查读取权限。"))
                .ToArray();
            progress?.Report(new ScanProgressReport(rootPath, 0, 1, 0,
                $"扫描不完整：已遇到 {readErrorCount} 次可恢复读取失败事件。", readErrorCount, 0,
                ReadErrorDetails: details));
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return item;
            }
            await Task.Yield();
            throw new IncompleteScanException($"扫描不完整：遇到 {readErrorCount} 次可恢复读取失败事件。",
                new UnauthorizedAccessException("synthetic unreadable branch"), readErrorCount,
                items.Count, items.Count, 1, items.Sum(item => item.Size), details);
        }
    }

    private sealed class CancelSecondBatchRepository(IFileRepository inner) : IFileRepository
    {
        private int _batchCount;
        public TaskCompletionSource SecondBatchStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task BulkInsertOrUpdateAsync(IEnumerable<FileItem> items, CancellationToken cancellationToken = default)
            => inner.BulkInsertOrUpdateAsync(items, cancellationToken);
        public async Task<ScanBatchWriteResult> BulkInsertOrUpdateScanBatchAsync(IReadOnlyList<FileItem> items,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _batchCount) == 2)
            {
                SecondBatchStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            return await inner.BulkInsertOrUpdateScanBatchAsync(items, cancellationToken);
        }
        public Task<IEnumerable<FileItem>> SearchFilesAsync(string keyword, string? extension = null, int limit = 500)
            => inner.SearchFilesAsync(keyword, extension, limit);
        public Task<IEnumerable<FileItem>> GetFilesByDirectoryAsync(string directoryPath)
            => inner.GetFilesByDirectoryAsync(directoryPath);
        public Task DeleteFileRecordAsync(string fullPath) => inner.DeleteFileRecordAsync(fullPath);
        public Task LogOperationAsync(OperationLog log) => inner.LogOperationAsync(log);
        public Task<int> RecordScanStartAsync(string drive) => inner.RecordScanStartAsync(drive);
        public Task CompleteScanAsync(int scanId, long fileCount, long totalSize)
            => inner.CompleteScanAsync(scanId, fileCount, totalSize);
        public Task FinishIncompleteScanAsync(int scanId, long fileCount, long totalSize)
            => inner.FinishIncompleteScanAsync(scanId, fileCount, totalSize);
        public Task<ScanSnapshotInfo?> GetLatestCompletedScanAsync(string scopePath,
            CancellationToken cancellationToken = default)
            => inner.GetLatestCompletedScanAsync(scopePath, cancellationToken);
    }

    private sealed class YieldManyThenIncompleteScanner(IReadOnlyList<FileItem> items) : IFileScanner
    {
        public async IAsyncEnumerable<FileItem> ScanDirectoryAsync(string rootPath,
            IProgress<ScanProgressReport>? progress = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return item;
            }
            await Task.Yield();
            throw new IncompleteScanException("扫描不完整：遇到 1 项读取错误。",
                new UnauthorizedAccessException("synthetic unreadable branch"), 1, items.Count, items.Count, 1, items.Sum(item => item.Size));
        }
    }

    private sealed class FailTailWriteRepository(IFileRepository inner, int successfulBatchesBeforeFailure) : IFileRepository
    {
        private int _successfulBatches;

        public async Task BulkInsertOrUpdateAsync(IEnumerable<FileItem> items, CancellationToken cancellationToken = default)
        {
            if (_successfulBatches++ >= successfulBatchesBeforeFailure)
                throw new IOException("synthetic SQLite write failure");
            await inner.BulkInsertOrUpdateAsync(items, cancellationToken);
        }
        public async Task<ScanBatchWriteResult> BulkInsertOrUpdateScanBatchAsync(IReadOnlyList<FileItem> items,
            CancellationToken cancellationToken = default)
        {
            if (_successfulBatches++ >= successfulBatchesBeforeFailure)
                throw new IOException("synthetic SQLite write failure");
            return await inner.BulkInsertOrUpdateScanBatchAsync(items, cancellationToken);
        }
        public Task<IEnumerable<FileItem>> SearchFilesAsync(string keyword, string? extension = null, int limit = 500)
            => inner.SearchFilesAsync(keyword, extension, limit);
        public Task<IEnumerable<FileItem>> GetFilesByDirectoryAsync(string directoryPath)
            => inner.GetFilesByDirectoryAsync(directoryPath);
        public Task DeleteFileRecordAsync(string fullPath) => inner.DeleteFileRecordAsync(fullPath);
        public Task LogOperationAsync(OperationLog log) => inner.LogOperationAsync(log);
        public Task<int> RecordScanStartAsync(string drive) => inner.RecordScanStartAsync(drive);
        public Task CompleteScanAsync(int scanId, long fileCount, long totalSize)
            => inner.CompleteScanAsync(scanId, fileCount, totalSize);
        public Task FinishIncompleteScanAsync(int scanId, long fileCount, long totalSize)
            => inner.FinishIncompleteScanAsync(scanId, fileCount, totalSize);
        public Task<ScanSnapshotInfo?> GetLatestCompletedScanAsync(string scopePath,
            CancellationToken cancellationToken = default)
            => inner.GetLatestCompletedScanAsync(scopePath, cancellationToken);
    }

    private sealed class EmptyScanner : IFileScanner
    {
        public async IAsyncEnumerable<FileItem> ScanDirectoryAsync(string rootPath,
            IProgress<ScanProgressReport>? progress = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class ControllableFreshnessRepository : IFileRepository
    {
        public TaskCompletionSource<ScanSnapshotInfo?> NextFreshness { get; set; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? LastFreshnessTask { get; private set; }
        public bool ThrowOnFreshness { get; set; }

        public Task<ScanSnapshotInfo?> GetLatestCompletedScanAsync(string scopePath, CancellationToken cancellationToken = default)
        {
            if (ThrowOnFreshness)
            {
                var failedTask = Task.FromException<ScanSnapshotInfo?>(new IOException("synthetic history read failure"));
                LastFreshnessTask = failedTask;
                return failedTask;
            }
            var task = NextFreshness.Task;
            LastFreshnessTask = task;
            return task;
        }

        public Task BulkInsertOrUpdateAsync(IEnumerable<FileItem> items, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task<IEnumerable<FileItem>> SearchFilesAsync(string keyword, string? extension = null, int limit = 500)
            => Task.FromResult<IEnumerable<FileItem>>(Array.Empty<FileItem>());
        public Task<IEnumerable<FileItem>> GetFilesByDirectoryAsync(string directoryPath)
            => Task.FromResult<IEnumerable<FileItem>>(Array.Empty<FileItem>());
        public Task DeleteFileRecordAsync(string fullPath) => Task.CompletedTask;
        public Task LogOperationAsync(OperationLog log) => Task.CompletedTask;
        public Task<int> RecordScanStartAsync(string drive) => Task.FromResult(1);
        public Task CompleteScanAsync(int scanId, long fileCount, long totalSize) => Task.CompletedTask;
    }

    private sealed class SequencedScanner(params IFileScanner[] scanners) : IFileScanner
    {
        private int _index;

        public IAsyncEnumerable<FileItem> ScanDirectoryAsync(string rootPath, IProgress<ScanProgressReport>? progress = null,
            CancellationToken cancellationToken = default)
            => scanners[Math.Min(Interlocked.Increment(ref _index) - 1, scanners.Length - 1)]
                .ScanDirectoryAsync(rootPath, progress, cancellationToken);
    }

    private sealed class BlockingScanner : IFileScanner
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<FileItem> ScanDirectoryAsync(string rootPath, IProgress<ScanProgressReport>? progress = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }
    }

    private sealed class NullQuarantineService : IQuarantineService
    {
        public List<string> QuarantinedPaths { get; } = new();
        public Task<FileObjectIdentity> GetCurrentIdentityAsync(string fullPath, CancellationToken cancellationToken = default)
            => Task.FromResult(new FileObjectIdentity(1, new string('A', 32)));
        public Task<QuarantineOutcome> QuarantineAsync(string fullPath, FileObjectIdentity expectedIdentity,
            CancellationToken cancellationToken = default)
        {
            QuarantinedPaths.Add(fullPath);
            return Task.FromResult(new QuarantineOutcome(QuarantineStatus.Failed, "unused"));
        }
        public Task<QuarantineOutcome> QuarantineAsync(string fullPath, CancellationToken cancellationToken = default)
        {
            QuarantinedPaths.Add(fullPath);
            return Task.FromResult(new QuarantineOutcome(QuarantineStatus.Failed, "unused"));
        }
        public Task<QuarantineOutcome> RestoreAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult(new QuarantineOutcome(QuarantineStatus.Failed, "unused"));
        public Task<IReadOnlyList<QuarantineItem>> GetItemsAsync(bool includeRestored = false, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<QuarantineItem>>(Array.Empty<QuarantineItem>());
        public Task<QuarantineReconcileReport> ReconcileAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new QuarantineReconcileReport(0, 0, 0, 0, 0, 0, 0));
    }
}
