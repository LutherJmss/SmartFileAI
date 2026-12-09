using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;
using SmartFileAI.Database;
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
        Assert.Equal(1, vm.ScannedFileCount);
        Assert.Contains("部分完成", vm.StatusMessage);
        Assert.Contains("1 项读取错误", vm.StatusMessage);
        Assert.Contains("可点击“开始扫描”重试", vm.StatusMessage);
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

    private static MainViewModel CreateViewModel(IFileScanner scanner, IFileRepository repository, string target)
        => new(scanner, repository, new NullQuarantineService(), autoLoadDrives: false)
        {
            SelectedNode = new DirectoryNodeViewModel(Path.GetFileName(target), target, false)
        };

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
        public Task<QuarantineOutcome> QuarantineAsync(string fullPath, CancellationToken cancellationToken = default)
            => Task.FromResult(new QuarantineOutcome(QuarantineStatus.Failed, "unused"));
        public Task<QuarantineOutcome> RestoreAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult(new QuarantineOutcome(QuarantineStatus.Failed, "unused"));
        public Task<IReadOnlyList<QuarantineItem>> GetItemsAsync(bool includeRestored = false, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<QuarantineItem>>(Array.Empty<QuarantineItem>());
        public Task<QuarantineReconcileReport> ReconcileAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new QuarantineReconcileReport(0, 0, 0, 0, 0, 0, 0));
    }
}
