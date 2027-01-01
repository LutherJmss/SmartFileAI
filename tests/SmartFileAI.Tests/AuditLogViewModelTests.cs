using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;
using SmartFileAI.UI.ViewModels;
using Xunit;

namespace SmartFileAI.Tests;

public sealed class AuditLogViewModelTests
{
    [Fact]
    public async Task LegacyRepositoryDefaults_AuditQueriesReturnEmptyWithoutAddingRequiredMembers()
    {
        IFileRepository repository = new LegacyRepositoryStub();

        Assert.Empty(await repository.GetRecentOperationLogsAsync());
        Assert.Empty(await repository.GetRecentScanHistoriesAsync());
    }

    [Fact]
    public async Task OperationFiltersKeywordAndSelectionDetails_AreReadOnlyAndClearHiddenSelection()
    {
        var repository = new FakeAuditRepository
        {
            OperationRows = new[]
            {
                Log(1, FileOperationType.RecycleDelete, OperationResultType.Success, Path.Combine(Path.GetTempPath(), "legacy.txt"), "legacy recycle"),
                Log(2, FileOperationType.Quarantine, OperationResultType.QuarantinePending, Path.Combine(Path.GetTempPath(), "pending.tmp"), "waiting for reconcile"),
                Log(3, FileOperationType.Restore, OperationResultType.QuarantineConflict, Path.Combine(Path.GetTempPath(), "restore.tmp"), "destination conflict"),
                Log(4, FileOperationType.PermanentDelete, OperationResultType.PermissionDenied, Path.Combine(Path.GetTempPath(), "protected.sys"), "permission denied")
            }
        };
        var vm = new AuditLogViewModel(repository);
        await vm.RefreshAsync();

        Assert.Equal(4, vm.OperationLogCount);
        Assert.Equal(4, vm.FilteredOperationLogCount);
        Assert.Equal("移入回收站（历史）", vm.OperationLogs[0].OperationText);
        Assert.Equal("进行中／待核查", vm.OperationLogs[1].ResultText);
        vm.SelectedOperationLog = vm.OperationLogs.Single(row => row.Id == 2);
        Assert.EndsWith("pending.tmp", vm.SelectedLogPath, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("waiting", vm.SelectedLogDescription);
        vm.SelectedResultFilter = AuditResultFilter.InProgress;
        Assert.Single(vm.FilteredOperationLogs);
        Assert.Same(vm.SelectedOperationLog, vm.FilteredOperationLogs[0]);

        vm.Keyword = "restore";
        Assert.Empty(vm.FilteredOperationLogs);
        Assert.Null(vm.SelectedOperationLog);
        Assert.False(vm.HasSelectedOperationLog);
        Assert.Equal(4, vm.OperationLogCount);

        vm.SelectedResultFilter = AuditResultFilter.ConflictOrReview;
        Assert.Single(vm.FilteredOperationLogs);
        Assert.Equal("从隔离区还原", vm.FilteredOperationLogs[0].OperationText);
        vm.SelectedOperationFilter = AuditOperationFilter.RecycleDelete;
        Assert.Empty(vm.FilteredOperationLogs);

        vm.SelectedOperationFilter = AuditOperationFilter.All;
        vm.SelectedResultFilter = AuditResultFilter.FailedOrDenied;
        vm.Keyword = "permission";
        Assert.Single(vm.FilteredOperationLogs);
        Assert.Equal(4, vm.FilteredOperationLogs[0].Id);
    }

    [Fact]
    public async Task CompletedOnlyRefreshesScanHistoryAndBusyGateRejectsSecondRefresh()
    {
        var repository = new FakeAuditRepository
        {
            ScanRows = new[]
            {
                new ScanHistory { Id = 1, Drive = Path.GetTempPath(), StartTime = DateTime.UtcNow.AddMinutes(-1), IsCompleted = true },
                new ScanHistory { Id = 2, Drive = Path.GetTempPath(), StartTime = DateTime.UtcNow, IsCompleted = false }
            }
        };
        var firstLogs = new TaskCompletionSource<IReadOnlyList<OperationLog>>(TaskCreationOptions.RunContinuationsAsynchronously);
        repository.NextOperationLogs = firstLogs;
        var vm = new AuditLogViewModel(repository);
        Task firstRefresh = vm.RefreshAsync();
        await repository.OperationQueryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.IsBusy);
        Assert.False(vm.RefreshCommand.CanExecute(null));
        var busyFilter = vm.SelectedResultFilter;
        vm.SelectedResultFilter = AuditResultFilter.InProgress;
        Assert.Equal(busyFilter, vm.SelectedResultFilter);
        vm.CompletedOnly = true;
        Assert.False(vm.CompletedOnly);
        await vm.RefreshAsync();
        Assert.Equal(1, repository.OperationCalls);

        firstLogs.SetResult(new[] { Log(1, FileOperationType.RecycleDelete, OperationResultType.Success, "legacy", null) });
        await firstRefresh;
        Assert.False(vm.IsBusy);
        Assert.Equal(1, vm.OperationLogCount);
        Assert.Equal(new[] { false }, repository.CompletedOnlyCalls);

        vm.CompletedOnly = true;
        await repository.CompletedOnlyTrueCall.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { false, true }, repository.CompletedOnlyCalls);
        Assert.Equal(1, repository.OperationCalls); // toggling CompletedOnly reloads only ScanHistories
        Assert.True(vm.HasScanHistories);
    }

    [Fact]
    public async Task Close_InvalidatesLateReadResultsAndStopsRefreshCommand()
    {
        var repository = new FakeAuditRepository();
        var pending = new TaskCompletionSource<IReadOnlyList<OperationLog>>(TaskCreationOptions.RunContinuationsAsynchronously);
        repository.NextOperationLogs = pending;
        var vm = new AuditLogViewModel(repository);
        Task refresh = vm.RefreshAsync();
        await repository.OperationQueryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.Close();
        Assert.False(vm.CanRefresh);
        Assert.False(vm.RefreshCommand.CanExecute(null));

        pending.SetResult(new[] { Log(9, FileOperationType.PermanentDelete, OperationResultType.Success, "late", "late result") });
        await refresh.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(vm.OperationLogs);
        Assert.False(vm.HasLoaded);
    }

    [Fact]
    public async Task EveryOperationResultHasAnExplicitDisplayLabelAndStableCategory()
    {
        foreach (var result in Enum.GetValues<OperationResultType>())
        {
            var row = new OperationLogRowViewModel(Log(10 + (int)result, FileOperationType.Quarantine,
                result, "audit-entry", "result detail"));
            Assert.False(string.IsNullOrWhiteSpace(row.ResultText));
            Assert.DoesNotContain("未知结果", row.ResultText);
        }

        var rows = Enum.GetValues<OperationResultType>().Select(result => new OperationLogRowViewModel(
            Log(20 + (int)result, FileOperationType.Quarantine, result, "audit-entry", "result detail"))).ToArray();
        var vm = new AuditLogViewModel(new FakeAuditRepository { OperationRows = rows.Select(row => row.Item).ToArray() });
        await vm.RefreshAsync();

        vm.SelectedResultFilter = AuditResultFilter.FailedOrDenied;
        Assert.Equal(new[]
        {
            OperationResultType.PermissionDenied, OperationResultType.FileLocked, OperationResultType.NotFound,
            OperationResultType.Failed, OperationResultType.RecycleUnsupported, OperationResultType.RecycleOutcomeUnknown
        }.OrderBy(value => (int)value), vm.FilteredOperationLogs.Select(row => row.Result).OrderBy(value => (int)value));
        vm.SelectedResultFilter = AuditResultFilter.ConflictOrReview;
        Assert.Equal(new[]
        {
            OperationResultType.SuccessWithWarning, OperationResultType.QuarantineConflict,
            OperationResultType.QuarantineNeedsReview
        }.OrderBy(value => (int)value), vm.FilteredOperationLogs.Select(row => row.Result).OrderBy(value => (int)value));
        vm.SelectedResultFilter = AuditResultFilter.InProgress;
        Assert.Equal(new[] { OperationResultType.QuarantinePending }, vm.FilteredOperationLogs.Select(row => row.Result));
    }

    [Fact]
    public void RowPresentations_KeepLegacyOperationsAndIncompleteScanVisible()
    {
        var log = new OperationLogRowViewModel(Log(1, FileOperationType.RecycleDelete,
            OperationResultType.RecycleOutcomeUnknown, "legacy-path", "unknown recycle result"));
        Assert.Equal("移入回收站（历史）", log.OperationText);
        Assert.Equal("回收站结果未知", log.ResultText);

        var scan = new ScanHistoryRowViewModel(new ScanHistory
        {
            Id = 1,
            Drive = "scope",
            StartTime = DateTime.UtcNow,
            EndTime = null,
            FileCount = 12,
            TotalSizeBytes = 2048,
            IsCompleted = false
        });
        Assert.Equal("未完成／中断", scan.StatusText);
        Assert.Equal("尚未结束", scan.EndTimeText);
        Assert.Equal(12, scan.FileCount);
        Assert.Equal("2 KB", scan.TotalSizeText);
    }

    private static OperationLog Log(int id, FileOperationType operation, OperationResultType result,
        string path, string? message) => new()
    {
        Id = id,
        Time = new DateTime(2026, 12, 31, 10, 0, id, DateTimeKind.Utc),
        Operation = operation,
        Result = result,
        Path = path,
        ErrorMessage = message
    };

    private sealed class LegacyRepositoryStub : IFileRepository
    {
        public Task BulkInsertOrUpdateAsync(IEnumerable<FileItem> items, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task<IEnumerable<FileItem>> SearchFilesAsync(string keyword, string? extension = null, int limit = 500)
            => Task.FromResult<IEnumerable<FileItem>>(Array.Empty<FileItem>());
        public Task<IEnumerable<FileItem>> GetFilesByDirectoryAsync(string directoryPath)
            => Task.FromResult<IEnumerable<FileItem>>(Array.Empty<FileItem>());
        public Task DeleteFileRecordAsync(string fullPath) => Task.CompletedTask;
        public Task LogOperationAsync(OperationLog log) => Task.CompletedTask;
        public Task<int> RecordScanStartAsync(string drive) => Task.FromResult(0);
        public Task CompleteScanAsync(int scanId, long fileCount, long totalSize) => Task.CompletedTask;
    }

    private sealed class FakeAuditRepository : IFileRepository
    {
        public IReadOnlyList<OperationLog> OperationRows { get; set; } = Array.Empty<OperationLog>();
        public IReadOnlyList<ScanHistory> ScanRows { get; set; } = Array.Empty<ScanHistory>();
        public TaskCompletionSource OperationQueryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CompletedOnlyTrueCall { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<IReadOnlyList<OperationLog>>? NextOperationLogs { get; set; }
        public List<bool> CompletedOnlyCalls { get; } = new();
        public int OperationCalls { get; private set; }

        public Task BulkInsertOrUpdateAsync(IEnumerable<FileItem> items, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Audit viewer must stay read-only.");
        public Task<IEnumerable<FileItem>> SearchFilesAsync(string keyword, string? extension = null, int limit = 500)
            => throw new NotSupportedException("Audit viewer must stay read-only.");
        public Task<IEnumerable<FileItem>> GetFilesByDirectoryAsync(string directoryPath)
            => throw new NotSupportedException("Audit viewer must stay read-only.");
        public Task DeleteFileRecordAsync(string fullPath)
            => throw new NotSupportedException("Audit viewer must stay read-only.");
        public Task LogOperationAsync(OperationLog log)
            => throw new NotSupportedException("Audit viewer must stay read-only.");
        public Task<int> RecordScanStartAsync(string drive)
            => throw new NotSupportedException("Audit viewer must stay read-only.");
        public Task CompleteScanAsync(int scanId, long fileCount, long totalSize)
            => throw new NotSupportedException("Audit viewer must stay read-only.");

        public async Task<IReadOnlyList<OperationLog>> GetRecentOperationLogsAsync(int limit = 200,
            FileOperationType? operationFilter = null, OperationResultType? resultFilter = null,
            string? pathKeyword = null, CancellationToken cancellationToken = default)
        {
            OperationCalls++;
            OperationQueryStarted.TrySetResult();
            if (NextOperationLogs is { } pending)
                return await pending.Task.ConfigureAwait(false);
            return OperationRows;
        }

        public Task<IReadOnlyList<ScanHistory>> GetRecentScanHistoriesAsync(int limit = 100,
            bool completedOnly = false, CancellationToken cancellationToken = default)
        {
            CompletedOnlyCalls.Add(completedOnly);
            if (completedOnly) CompletedOnlyTrueCall.TrySetResult();
            return Task.FromResult(ScanRows);
        }
    }
}
