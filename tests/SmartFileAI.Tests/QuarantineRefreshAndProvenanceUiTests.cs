using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;
using SmartFileAI.Core.Quarantine;
using SmartFileAI.Database;
using SmartFileAI.FileOperations.Native;
using SmartFileAI.FileOperations.Quarantine;
using SmartFileAI.UI.Services;
using SmartFileAI.UI.ViewModels;
using Xunit;

namespace SmartFileAI.Tests;

public sealed class QuarantineRefreshAndProvenanceUiTests : IDisposable
{
    private static readonly IFileObjectSystem Native = WindowsFileObjectSystem.Instance;

    private readonly string _root;
    private readonly string _dbPath;
    private readonly FileRepository _files;
    private readonly QuarantineRepository _quarantine;

    public QuarantineRefreshAndProvenanceUiTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "SmartFileAI_QRefresh_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(Path.GetTempPath(), "SmartFileAI_QRefreshDb_" + Guid.NewGuid().ToString("N") + ".db");
        using var context = new SmartFileAIDbContext(_dbPath);
        context.InitializeDatabaseAsync().GetAwaiter().GetResult();
        _files = new FileRepository(_dbPath);
        _quarantine = new QuarantineRepository(_dbPath);
    }

    public void Dispose()
    {
        _files.Dispose();
        _quarantine.Dispose();
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
        foreach (var p in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }

    // ==================== 1. List Refresh vs Disk Reconcile Optimization ====================

    [Fact]
    public async Task OrdinaryLoad_ManualRefresh_Restore_AndPurge_DoNotReconcileOrRehashUnrelatedFiles()
    {
        var metrics = new Metrics();
        var fs = new CountingFileSystem(Native, metrics);
        var innerService = new QuarantineService(_quarantine, _files, new TestQuarantineDir(_root), null, null, fs);
        var service = new CountingQuarantineService(innerService, metrics);

        // Prepare 1 large file (4 MiB) + 3 small files (8 KiB each)
        var rng = new Random(12345);
        byte[] largeBytes = new byte[4 * 1024 * 1024];
        rng.NextBytes(largeBytes);
        string largePath = CreateBytes("large_video.bin", largeBytes);

        byte[] smallBytes1 = new byte[8 * 1024];
        byte[] smallBytes2 = new byte[8 * 1024];
        byte[] smallBytes3 = new byte[8 * 1024];
        rng.NextBytes(smallBytes1);
        rng.NextBytes(smallBytes2);
        rng.NextBytes(smallBytes3);
        string small1 = CreateBytes("small_restore.tmp", smallBytes1);
        string small2 = CreateBytes("small_purge.tmp", smallBytes2);
        string small3 = CreateBytes("small_stay.tmp", smallBytes3);

        await innerService.QuarantineAsync(largePath);
        await innerService.QuarantineAsync(small1);
        await innerService.QuarantineAsync(small2);
        await innerService.QuarantineAsync(small3);

        var confirm = new RecordingPurgeConfirmation(result: true);
        var vm = new QuarantineViewModel(service, confirm);

        // Path A: First open window (LoadAsync) -> 0 ReconcileAsync, 0 hashed bytes
        metrics.Reset();
        await vm.LoadAsync();
        Assert.Equal(4, vm.Items.Count);
        Assert.Equal(4, vm.RestorableCount);
        Assert.Equal(0, metrics.ReconcileCalls);
        Assert.Equal(1, metrics.GetItemsCalls);
        Assert.Equal(0, metrics.HashCalls);
        Assert.Equal(0, metrics.HashedBytes);
        Assert.Contains("已记录状态", vm.StatusMessage);

        // Path B: Ordinary manual refresh (LoadCommand) -> 0 ReconcileAsync, 0 hashed bytes
        metrics.Reset();
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.Equal(4, vm.Items.Count);
        Assert.Equal(0, metrics.ReconcileCalls);
        Assert.Equal(1, metrics.GetItemsCalls);
        Assert.Equal(0, metrics.HashCalls);
        Assert.Equal(0, metrics.HashedBytes);

        // Path C: Restore small_restore.tmp -> hashes ONLY small_restore.tmp (8 KiB), 0 ReconcileAsync, 0 bytes of large file
        vm.SelectedItem = vm.Items.Single(r => r.FileName == "small_restore.tmp");
        metrics.Reset();
        await vm.RestoreSelectedCommand.ExecuteAsync(null);

        Assert.Equal(0, metrics.ReconcileCalls);
        Assert.Equal(1, metrics.GetItemsCalls);
        Assert.Equal(1, metrics.HashCalls);
        Assert.Equal(smallBytes1.Length, metrics.HashedBytes);
        Assert.Equal(3, vm.Items.Count);
        Assert.True(File.Exists(small1));
        Assert.Equal(smallBytes1, File.ReadAllBytes(small1));

        // Path D: Purge small_purge.tmp -> hashes ONLY small_purge.tmp (8 KiB), 0 ReconcileAsync, 0 bytes of large file
        var purgeRow = vm.Items.Single(r => r.FileName == "small_purge.tmp");
        vm.SelectedItem = purgeRow;
        metrics.Reset();
        await vm.PurgeSelectedCommand.ExecuteAsync(null);

        Assert.Equal(1, confirm.Calls);
        Assert.Equal(0, metrics.ReconcileCalls);
        Assert.Equal(1, metrics.GetItemsCalls);
        Assert.Equal(1, metrics.HashCalls);
        Assert.Equal(smallBytes2.Length, metrics.HashedBytes);
        Assert.Equal(2, vm.Items.Count);
        Assert.False(File.Exists(purgeRow.QuarantinePath));
        Assert.Equal(new[] { "large_video.bin", "small_stay.tmp" }, vm.Items.Select(i => i.FileName).OrderBy(n => n));
    }

    [Fact]
    public async Task HistoryToggleAndStatusFilters_ReadDatabaseOnlyAndKeepTerminalRowsDisabled()
    {
        var service = new ScriptedQuarantineService();
        var vm = new QuarantineViewModel(service, new RecordingPurgeConfirmation(false));

        Assert.False(vm.ShowHistory);
        await vm.LoadAsync();
        Assert.Equal(new[] { false }, service.IncludeHistoryCalls);
        Assert.Equal(0, service.ReconcileCalls);
        Assert.DoesNotContain(vm.FilteredItems, row => row.Status is QuarantineStatus.Restored or QuarantineStatus.Purged);

        vm.ShowHistory = true;
        await WaitUntilAsync(() => service.IncludeHistoryCalls.Count == 2);
        Assert.Equal(new[] { false, true }, service.IncludeHistoryCalls);
        Assert.Equal(0, service.ReconcileCalls);
        Assert.Contains(vm.Items, row => row.Status == QuarantineStatus.Restored);
        Assert.Contains(vm.Items, row => row.Status == QuarantineStatus.Purged);

        vm.SelectedItem = vm.Items.Single(row => row.Id == "active");
        vm.SelectedStatusFilter = QuarantineStatusFilter.Terminal;
        Assert.Null(vm.SelectedItem); // filtering out the selected row removes hidden action context
        Assert.Equal(2, vm.FilteredCount);
        Assert.All(vm.FilteredItems, row =>
        {
            Assert.False(row.CanRestore);
            Assert.False(row.CanPurge);
            Assert.Contains(row.Status == QuarantineStatus.Restored ? "已还原" : "永久删除", row.RestoreDisabledReason);
        });
        Assert.Contains(vm.FilteredItems, row => row.Status == QuarantineStatus.Restored && !row.CanRestore);

        vm.SelectedStatusFilter = QuarantineStatusFilter.Attention;
        Assert.Single(vm.FilteredItems);
        Assert.Equal(QuarantineStatus.NeedsReview, vm.FilteredItems[0].Status);
        vm.SelectedStatusFilter = QuarantineStatusFilter.Quarantined;
        Assert.Single(vm.FilteredItems);
        Assert.Equal("active", vm.FilteredItems[0].Id);
        Assert.Equal(0, service.ReconcileCalls);

        vm.IsBusy = true;
        vm.ShowHistory = false;
        vm.SelectedStatusFilter = QuarantineStatusFilter.All;
        Assert.True(vm.ShowHistory); // busy history and filter controls reject changes
        Assert.Equal(QuarantineStatusFilter.Quarantined, vm.SelectedStatusFilter);
        vm.IsBusy = false;

        await vm.LoadCommand.ExecuteAsync(null);
        Assert.Equal(3, service.IncludeHistoryCalls.Count);
        Assert.Equal(0, service.ReconcileCalls);
        await vm.ReconcileCommand.ExecuteAsync(null);
        Assert.Equal(1, service.ReconcileCalls);
    }

    [Fact]
    public async Task ExplicitDiskReconcile_DiscoversExternalChanges_WhileOrdinaryLoadShowsRecordedState()
    {
        var metrics = new Metrics();
        var fs = new CountingFileSystem(Native, metrics);
        var innerService = new QuarantineService(_quarantine, _files, new TestQuarantineDir(_root), null, null, fs);
        var service = new CountingQuarantineService(innerService, metrics);

        string conflictFile = CreateBytes("conflict_item.txt", Encoding.UTF8.GetBytes("conflict-original"));
        string missingFile = CreateBytes("externally_removed.txt", Encoding.UTF8.GetBytes("will-disappear"));

        var qConflict = (await innerService.QuarantineAsync(conflictFile)).Item!;
        var qMissing = (await innerService.QuarantineAsync(missingFile)).Item!;

        // Trigger Conflict on qConflict
        File.WriteAllText(conflictFile, "blocker");
        Assert.Equal(QuarantineStatus.Conflict, (await innerService.RestoreAsync(qConflict.Id)).Status);

        // Now externally resolve the conflict AND externally delete qMissing's quarantined file
        File.Delete(conflictFile);
        File.Delete(qMissing.QuarantinePath);

        var vm = new QuarantineViewModel(service, new RecordingPurgeConfirmation(false));

        // Ordinary LoadAsync reads recorded DB state only (does NOT touch disk or detect external changes yet)
        metrics.Reset();
        await vm.LoadAsync();
        Assert.Equal(0, metrics.ReconcileCalls);
        Assert.Equal(0, metrics.HashedBytes);
        Assert.Equal(QuarantineStatus.Conflict, vm.Items.Single(i => i.Id == qConflict.Id).Status);
        Assert.Equal(QuarantineStatus.Quarantined, vm.Items.Single(i => i.Id == qMissing.Id).Status);
        Assert.Equal(1, vm.ConflictCount);

        // Explicit ReconcileCommand ("核查磁盘") inspects disk and updates both items accurately
        metrics.Reset();
        await vm.ReconcileCommand.ExecuteAsync(null);
        Assert.Equal(1, metrics.ReconcileCalls);
        Assert.True(metrics.HashedBytes > 0);
        Assert.Equal(QuarantineStatus.Quarantined, vm.Items.Single(i => i.Id == qConflict.Id).Status);
        Assert.Equal(QuarantineStatus.NeedsReview, vm.Items.Single(i => i.Id == qMissing.Id).Status);
        Assert.Equal(0, vm.ConflictCount);
        Assert.Equal(1, vm.NeedsAttentionCount);
        Assert.Contains("已完成磁盘核查", vm.StatusMessage);
    }

    [Fact]
    public async Task StartupReconcile_StillRecoversInterruptedPendingQuarantineRestoreAndPurge()
    {
        var service = new QuarantineService(_quarantine, _files, new TestQuarantineDir(_root));

        // 1. PendingQuarantine where move already landed in quarantine -> recovers to Quarantined
        string srcQ = CreateBytes("pending_q.txt", Encoding.UTF8.GetBytes("pending-quarantine-payload"));
        var itemQ = (await service.QuarantineAsync(srcQ)).Item!;
        SetStatusInDb(itemQ.Id, QuarantineStatus.PendingQuarantine);

        // 2. PendingRestore where move already landed back at SourcePath -> recovers to Restored
        string srcR = CreateBytes("pending_r.txt", Encoding.UTF8.GetBytes("pending-restore-payload"));
        var itemR = (await service.QuarantineAsync(srcR)).Item!;
        File.Move(itemR.QuarantinePath, srcR);
        SetStatusInDb(itemR.Id, QuarantineStatus.PendingRestore);

        // 3. PendingPurge where quarantined file was already unlinked -> recovers to Purged
        string srcP = CreateBytes("pending_p.txt", Encoding.UTF8.GetBytes("pending-purge-payload"));
        var itemP = (await service.QuarantineAsync(srcP)).Item!;
        File.Delete(itemP.QuarantinePath);
        SetStatusInDb(itemP.Id, QuarantineStatus.PendingPurge);

        // Simulate app startup recovery + subsequent plain window open
        await new QuarantineService(_quarantine, _files, new TestQuarantineDir(_root)).ReconcileAsync();

        Assert.Equal(QuarantineStatus.Quarantined, (await _quarantine.GetAsync(itemQ.Id))!.Status);
        Assert.Equal(QuarantineStatus.Restored, (await _quarantine.GetAsync(itemR.Id))!.Status);
        Assert.Equal(QuarantineStatus.Purged, (await _quarantine.GetAsync(itemP.Id))!.Status);

        var vm = new QuarantineViewModel(service, new RecordingPurgeConfirmation(false));
        await vm.LoadAsync();
        var remaining = Assert.Single(vm.Items);
        Assert.Equal(itemQ.Id, remaining.Id);
        Assert.Equal(QuarantineStatus.Quarantined, remaining.Status);
    }

    // ==================== 2. QuarantineViewModel Provenance vs Status Gating & Confirmation ====================

    [Theory]
    [InlineData(QuarantineIdentityProvenance.Unknown)]
    [InlineData(QuarantineIdentityProvenance.LegacyContentBound)]
    public async Task HistoricalQuarantinedRecord_CanRestore_CannotPurge_ShowsProvenanceReason_AndRestoresCleanly(
        QuarantineIdentityProvenance provenance)
    {
        byte[] content = Encoding.UTF8.GetBytes($"historical-{provenance}-payload");
        string src = CreateBytes($"historical_{provenance}.txt", content);
        string expectedSha = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

        var metrics = new Metrics();
        var fs = new CountingFileSystem(Native, metrics);
        var innerService = new QuarantineService(_quarantine, _files, new TestQuarantineDir(_root), null, null, fs);
        var service = new CountingQuarantineService(innerService, metrics);

        var item = (await innerService.QuarantineAsync(src)).Item!;
        SetProvenanceInDb(item.Id, provenance);

        var confirm = new RecordingPurgeConfirmation(result: true);
        var vm = new QuarantineViewModel(service, confirm);
        await vm.LoadAsync();

        var row = Assert.Single(vm.Items);
        vm.SelectedItem = row;

        // Restorable, but NOT purgeable due to provenance (NOT due to status!)
        Assert.Equal(QuarantineStatus.Quarantined, row.Status);
        Assert.True(row.CanRestore);
        Assert.True(vm.CanRestoreSelected);
        Assert.False(row.CanPurge);
        Assert.False(vm.CanPurgeSelected);
        Assert.False(row.IsPurgeBlockedByStatus);
        Assert.True(row.IsPurgeBlockedByProvenance);
        Assert.Contains("历史记录的身份来源不足", row.PurgeDisabledReason);
        Assert.DoesNotContain("条目状态不允许", row.PurgeDisabledReason);
        Assert.Equal(row.PurgeDisabledReason, row.PurgeButtonToolTip);

        // Invoking PurgeSelectedCommand rejects with provenance message, never calls confirmation or service
        await vm.PurgeSelectedCommand.ExecuteAsync(null);
        Assert.Contains("历史记录的身份来源不足", vm.StatusMessage);
        Assert.DoesNotContain("条目状态不允许", vm.StatusMessage);
        Assert.Equal(0, confirm.Calls);
        Assert.Equal(0, metrics.PurgeCalls);
        Assert.Equal(0, fs.DeleteByHandleCalls);
        Assert.True(File.Exists(row.QuarantinePath));

        // Invoking RestoreSelectedCommand succeeds cleanly
        await vm.RestoreSelectedCommand.ExecuteAsync(null);
        Assert.Empty(vm.Items);
        Assert.True(File.Exists(src));
        Assert.Equal(expectedSha, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(src))).ToLowerInvariant());
    }

    [Theory]
    [InlineData(QuarantineStatus.Conflict, "冲突")]
    [InlineData(QuarantineStatus.NeedsReview, "待核查")]
    [InlineData(QuarantineStatus.PendingRestore, "还原未完成")]
    [InlineData(QuarantineStatus.Failed, "失败")]
    public async Task NonQuarantinedStatusRecord_RejectsPurgeWithStatusReason_DistinguishedFromProvenance(
        QuarantineStatus status, string expectedStatusLabel)
    {
        var metrics = new Metrics();
        var fs = new CountingFileSystem(Native, metrics);
        var innerService = new QuarantineService(_quarantine, _files, new TestQuarantineDir(_root), null, null, fs);
        var service = new CountingQuarantineService(innerService, metrics);

        string src = CreateBytes($"status_{status}.txt", Encoding.UTF8.GetBytes("status-test"));
        var item = (await innerService.QuarantineAsync(src)).Item!;
        SetStatusInDb(item.Id, status);

        var confirm = new RecordingPurgeConfirmation(result: true);
        var vm = new QuarantineViewModel(service, confirm);
        await vm.LoadAsync();

        var row = Assert.Single(vm.Items);
        vm.SelectedItem = row;

        Assert.False(row.CanPurge);
        Assert.False(vm.CanPurgeSelected);
        Assert.True(row.IsPurgeBlockedByStatus);
        Assert.False(row.IsPurgeBlockedByProvenance);
        Assert.Contains("条目状态不允许", row.PurgeDisabledReason);
        Assert.Contains(expectedStatusLabel, row.PurgeDisabledReason);
        Assert.DoesNotContain("历史记录的身份来源不足", row.PurgeDisabledReason);

        await vm.PurgeSelectedCommand.ExecuteAsync(null);
        Assert.Contains("条目状态不允许", vm.StatusMessage);
        Assert.DoesNotContain("历史记录的身份来源不足", vm.StatusMessage);
        Assert.Equal(0, confirm.Calls);
        Assert.Equal(0, metrics.PurgeCalls);
        Assert.Equal(0, fs.DeleteByHandleCalls);
    }

    [Fact]
    public async Task NewQuarantinedRecord_EntersConfirmation_CancelSkipsServicePurge_ConfirmExecutesPurge()
    {
        var metrics = new Metrics();
        var fs = new CountingFileSystem(Native, metrics);
        var innerService = new QuarantineService(_quarantine, _files, new TestQuarantineDir(_root), null, null, fs);
        var service = new CountingQuarantineService(innerService, metrics);

        string src = CreateBytes("new_confirm_cancel.txt", Encoding.UTF8.GetBytes("confirm-flow-payload"));
        var item = (await innerService.QuarantineAsync(src)).Item!;

        var confirm = new RecordingPurgeConfirmation(result: false);
        var vm = new QuarantineViewModel(service, confirm);
        await vm.LoadAsync();

        var row = Assert.Single(vm.Items);
        vm.SelectedItem = row;

        Assert.True(row.CanPurge);
        Assert.True(vm.CanPurgeSelected);
        Assert.Equal(string.Empty, row.PurgeDisabledReason);

        // 1. User cancels confirmation -> enters confirmation, does NOT call PurgeAsync or DeleteByHandle
        await vm.PurgeSelectedCommand.ExecuteAsync(null);
        Assert.Equal(1, confirm.Calls);
        Assert.Same(row, confirm.LastRow);
        Assert.Equal(0, metrics.PurgeCalls);
        Assert.Equal(0, fs.DeleteByHandleCalls);
        Assert.True(File.Exists(item.QuarantinePath));
        Assert.Single(vm.Items);

        // 2. User confirms -> calls PurgeAsync once and removes item from list
        confirm.NextResult = true;
        await vm.PurgeSelectedCommand.ExecuteAsync(null);
        Assert.Equal(2, confirm.Calls);
        Assert.Equal(1, metrics.PurgeCalls);
        Assert.Equal(1, fs.DeleteByHandleCalls);
        Assert.False(File.Exists(item.QuarantinePath));
        Assert.Empty(vm.Items);
    }

    // ==================== Helpers ====================

    private string CreateBytes(string name, byte[] bytes)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private void SetStatusInDb(string id, QuarantineStatus status)
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE QuarantineItems SET Status = $s WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$s", (int)status);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    private void SetProvenanceInDb(string id, QuarantineIdentityProvenance provenance)
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE QuarantineItems SET IdentityProvenance = $p WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$p", (int)provenance);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(predicate(), "Timed out waiting for the asynchronous history load.");
    }

    private sealed class ScriptedQuarantineService : IQuarantineService
    {
        private readonly IReadOnlyList<QuarantineItem> _active = new[]
        {
            new QuarantineItem { Id = "active", FileName = "active.tmp", SourcePath = "active", QuarantinePath = "q-active", Size = 1, Sha256 = "a", VolumeRoot = "C:\\", Status = QuarantineStatus.Quarantined, IdentityProvenance = QuarantineIdentityProvenance.CapturedAtQuarantine },
            new QuarantineItem { Id = "attention", FileName = "attention.tmp", SourcePath = "attention", QuarantinePath = "q-attention", Size = 2, Sha256 = "b", VolumeRoot = "C:\\", Status = QuarantineStatus.NeedsReview, IdentityProvenance = QuarantineIdentityProvenance.CapturedAtQuarantine }
        };
        private readonly IReadOnlyList<QuarantineItem> _history = new[]
        {
            new QuarantineItem { Id = "restored", FileName = "restored.tmp", SourcePath = "restored", QuarantinePath = "q-restored", Size = 3, Sha256 = "c", VolumeRoot = "C:\\", Status = QuarantineStatus.Restored, IdentityProvenance = QuarantineIdentityProvenance.CapturedAtQuarantine },
            new QuarantineItem { Id = "purged", FileName = "purged.tmp", SourcePath = "purged", QuarantinePath = "q-purged", Size = 4, Sha256 = "d", VolumeRoot = "C:\\", Status = QuarantineStatus.Purged, IdentityProvenance = QuarantineIdentityProvenance.CapturedAtQuarantine }
        };
        public List<bool> IncludeHistoryCalls { get; } = new();
        public int ReconcileCalls { get; private set; }
        public Task<FileObjectIdentity> GetCurrentIdentityAsync(string fullPath, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<QuarantineOutcome> QuarantineAsync(string fullPath, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<QuarantineOutcome> QuarantineAsync(string fullPath, FileObjectIdentity expectedIdentity, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<QuarantineOutcome> RestoreAsync(string id, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<QuarantineOutcome> PurgeAsync(string id, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<QuarantineItem>> GetItemsAsync(bool includeRestored = false, CancellationToken cancellationToken = default)
        {
            IncludeHistoryCalls.Add(includeRestored);
            return Task.FromResult(includeRestored ? _active.Concat(_history).ToArray() as IReadOnlyList<QuarantineItem> : _active);
        }
        public Task<QuarantineReconcileReport> ReconcileAsync(CancellationToken cancellationToken = default)
        {
            ReconcileCalls++;
            return Task.FromResult(new QuarantineReconcileReport(0, 0, 0, 0, 0, 0, 0));
        }
    }

    private sealed class TestQuarantineDir(string root) : IQuarantineDirectoryProvider
    {
        public string GetQuarantineRoot(string volumeRoot) => Path.Combine(root, ".smartfileai-quarantine");
    }

    private sealed class RecordingPurgeConfirmation(bool result) : IPurgeConfirmation
    {
        public bool NextResult { get; set; } = result;
        public int Calls { get; private set; }
        public QuarantineRowViewModel? LastRow { get; private set; }
        public bool ConfirmPurge(QuarantineRowViewModel row)
        {
            Calls++;
            LastRow = row;
            return NextResult;
        }
    }

    private sealed class Metrics
    {
        public int ReconcileCalls;
        public int GetItemsCalls;
        public int PurgeCalls;
        public int HashCalls;
        public long HashedBytes;

        public void Reset()
        {
            ReconcileCalls = 0;
            GetItemsCalls = 0;
            PurgeCalls = 0;
            HashCalls = 0;
            HashedBytes = 0;
        }
    }

    private sealed class CountingFileSystem(IFileObjectSystem inner, Metrics m) : IFileObjectSystem
    {
        public int DeleteByHandleCalls { get; private set; }
        public SafeFileHandle OpenFileForRename(string path) => inner.OpenFileForRename(path);
        public SafeFileHandle OpenDirectory(string path) => inner.OpenDirectory(path);
        public SafeFileHandle? TryOpenForInspection(string path) => inner.TryOpenForInspection(path);
        public FileObjectIdentity GetIdentity(SafeFileHandle handle) => inner.GetIdentity(handle);
        public FileObjectAttributes GetAttributes(SafeFileHandle handle) => inner.GetAttributes(handle);
        public string GetFinalPath(SafeFileHandle handle) => inner.GetFinalPath(handle);
        public string ComputeSha256(SafeFileHandle handle, out long size)
        {
            string sha = inner.ComputeSha256(handle, out size);
            Interlocked.Increment(ref m.HashCalls);
            Interlocked.Add(ref m.HashedBytes, size);
            return sha;
        }
        public void RenameInto(SafeFileHandle file, SafeFileHandle targetDirectory, string leafName) => inner.RenameInto(file, targetDirectory, leafName);
        public void DeleteByHandle(SafeFileHandle file)
        {
            DeleteByHandleCalls++;
            inner.DeleteByHandle(file);
        }
    }

    private sealed class CountingQuarantineService(IQuarantineService inner, Metrics m) : IQuarantineService
    {
        public Task<FileObjectIdentity> GetCurrentIdentityAsync(string fullPath, CancellationToken cancellationToken = default)
            => inner.GetCurrentIdentityAsync(fullPath, cancellationToken);
        public Task<QuarantineOutcome> QuarantineAsync(string fullPath, FileObjectIdentity expectedIdentity,
            CancellationToken cancellationToken = default)
            => inner.QuarantineAsync(fullPath, expectedIdentity, cancellationToken);
        public Task<QuarantineOutcome> QuarantineAsync(string fullPath, CancellationToken cancellationToken = default)
            => inner.QuarantineAsync(fullPath, cancellationToken);

        public Task<QuarantineOutcome> RestoreAsync(string id, CancellationToken cancellationToken = default)
            => inner.RestoreAsync(id, cancellationToken);

        public Task<QuarantineOutcome> PurgeAsync(string id, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref m.PurgeCalls);
            return inner.PurgeAsync(id, cancellationToken);
        }

        public Task<IReadOnlyList<QuarantineItem>> GetItemsAsync(bool includeRestored = false, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref m.GetItemsCalls);
            return inner.GetItemsAsync(includeRestored, cancellationToken);
        }

        public Task<QuarantineReconcileReport> ReconcileAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref m.ReconcileCalls);
            return inner.ReconcileAsync(cancellationToken);
        }
    }
}