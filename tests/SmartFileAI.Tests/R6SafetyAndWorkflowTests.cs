using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Cleanup;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;
using SmartFileAI.Core.Quarantine;
using SmartFileAI.Database;
using SmartFileAI.FileOperations.Quarantine;
using SmartFileAI.UI.Services;
using SmartFileAI.UI.ViewModels;
using Xunit;

namespace SmartFileAI.Tests;

public sealed class R6SafetyAndWorkflowTests : IDisposable
{
    private readonly string _root;
    private readonly string _dbPath;

    public R6SafetyAndWorkflowTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"smartfileai-r6-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "r6-test.db");
        using var ctx = new SmartFileAIDbContext(_dbPath);
        ctx.InitializeDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch { }
    }

    // ==================== R6.2 Index Freshness ====================

    [Fact]
    public async Task R62_GetLatestCompletedScan_MatchesExactAndAncestor_IgnoresIncompleteAndSiblingPrefix()
    {
        using var repo = new FileRepository(_dbPath);

        string parentDir = Path.Combine(_root, "docs");
        string childDir = Path.Combine(parentDir, "sub");
        string siblingPrefixDir = Path.Combine(_root, "docs_extra");

        int incompleteId = await repo.RecordScanStartAsync(childDir);
        Assert.True(incompleteId > 0);
        Assert.Null(await repo.GetLatestCompletedScanAsync(childDir));

        int parentScanId = await repo.RecordScanStartAsync(parentDir);
        await repo.CompleteScanAsync(parentScanId, 42, 1024);

        var exact = await repo.GetLatestCompletedScanAsync(parentDir);
        Assert.NotNull(exact);
        Assert.Equal(42, exact!.FileCount);

        var coveredChild = await repo.GetLatestCompletedScanAsync(childDir);
        Assert.NotNull(coveredChild);
        Assert.Equal(42, coveredChild!.FileCount);

        // Must NOT treat "docs" as covering "docs_extra"
        var sibling = await repo.GetLatestCompletedScanAsync(siblingPrefixDir);
        Assert.Null(sibling);
    }

    [Fact]
    public void R62_FormatFreshness_DistinguishesNeverScannedFreshAndStale()
    {
        DateTime now = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);

        var (neverText, neverStale) = ScanSnapshotInfo.FormatFreshness(null, now);
        Assert.True(neverStale);
        Assert.Contains("尚未完成", neverText);

        var freshSnap = new ScanSnapshotInfo(@"E:\Demo", now.AddMinutes(-15), 10, 100);
        var (freshText, freshStale) = ScanSnapshotInfo.FormatFreshness(freshSnap, now);
        Assert.False(freshStale);
        Assert.Contains("上次完整扫描", freshText);
        Assert.Contains("15 分钟前", freshText);

        var staleSnap = new ScanSnapshotInfo(@"E:\Demo", now.AddHours(-30), 10, 100);
        var (staleText, isStale) = ScanSnapshotInfo.FormatFreshness(staleSnap, now);
        Assert.True(isStale);
        Assert.Contains("超过 24 小时", staleText);
    }

    // ==================== R6.3 Batch Quarantine ====================

    [Fact]
    public async Task R63_BatchQuarantineCoordinator_HandlesPartialFailureAndDeduplication()
    {
        using var fileRepo = new FileRepository(_dbPath);
        using var qRepo = new QuarantineRepository(_dbPath);
        var qDir = new TestQuarantineDirectoryProvider(Path.Combine(_root, ".smartfileai-quarantine"));
        var service = new QuarantineService(qRepo, fileRepo, qDir);
        var coordinator = new BatchQuarantineCoordinator(service);

        string f1 = Path.Combine(_root, "ok1.tmp");
        string f2 = Path.Combine(_root, "missing.tmp");
        string f3 = Path.Combine(_root, "ok2.tmp");
        await File.WriteAllTextAsync(f1, "payload-1");
        await File.WriteAllTextAsync(f3, "payload-2");

        var report = await coordinator.QuarantineBatchAsync(new[] { f1, f1, f2, f3 });

        Assert.False(report.WasCancelled);
        Assert.Equal(3, report.TotalRequested);
        Assert.Equal(2, report.SucceededCount);
        Assert.Equal(1, report.FailedCount);
        Assert.False(File.Exists(f1));
        Assert.False(File.Exists(f3));

        var items = await service.GetItemsAsync(includeRestored: false);
        Assert.Equal(2, items.Count);
    }

    [Fact]
    public async Task R63_CleanupViewModel_BatchQuarantine_RespectsConfirmationAndRemovesSucceededRows()
    {
        using var fileRepo = new FileRepository(_dbPath);
        using var qRepo = new QuarantineRepository(_dbPath);
        var qDir = new TestQuarantineDirectoryProvider(Path.Combine(_root, ".smartfileai-quarantine"));
        var service = new QuarantineService(qRepo, fileRepo, qDir);
        var coordinator = new BatchQuarantineCoordinator(service);

        string safeFile = Path.Combine(_root, "old.tmp");
        await File.WriteAllTextAsync(safeFile, "temp-bytes");
        var scanIdentity = new WindowsFileIdentityProvider().GetCurrentIdentity(safeFile);

        var item = new FileItem
        {
            Id = 1,
            Name = "old.tmp",
            FullPath = safeFile,
            ParentPath = _root,
            Size = 10,
            Extension = ".tmp",
            ModifiedTime = DateTime.Now.AddDays(-30),
            VolumeSerial = scanIdentity.VolumeSerialHex,
            FileId = scanIdentity.FileIdHex
        };
        var candidate = new CleanupCandidate(
            item, JunkCategory.TemporaryFile, JunkRiskLevel.Safe,
            CleanupRecommendation.Recommended, "临时文件", new[] { "扩展名 .tmp" }, 10, false, true,
            new AnalyzedObjectIdentity(scanIdentity.VolumeSerialNumber, scanIdentity.FileIdHex));

        var reader = new StubIndexReader(new[] { item });
        var analyzer = new StubAnalyzer(candidate);
        var ui = new ImmediateUiScheduler();

        // First: user cancels confirmation -> file stays untouched
        var denyConfirm = new StubConfirmation(false);
        var vmDeny = new CleanupCandidatesViewModel(reader, analyzer, ui, 100, fileRepo, coordinator, denyConfirm);
        vmDeny.InitializeScope(_root);
        await vmDeny.StartAnalysisAsync();
        Assert.Equal(1, vmDeny.SelectedCount);
        Assert.True(vmDeny.CanQuarantineSelected);
        await vmDeny.QuarantineSelectedAsync();
        Assert.True(File.Exists(safeFile));
        Assert.Single(vmDeny.Candidates);

        // Second: user confirms -> file moves to quarantine and row is removed
        var allowConfirm = new StubConfirmation(true);
        var vmAllow = new CleanupCandidatesViewModel(reader, analyzer, ui, 100, fileRepo, coordinator, allowConfirm);
        vmAllow.InitializeScope(_root);
        await vmAllow.StartAnalysisAsync();
        await vmAllow.QuarantineSelectedAsync();
        Assert.False(File.Exists(safeFile));
        Assert.Empty(vmAllow.Candidates);
        Assert.Equal(0, vmAllow.SelectedCount);
        Assert.Contains("释放 0 字节", vmAllow.StatusMessage);
    }

    [Fact]
    public async Task R63_CleanupViewModel_BatchQuarantineRejectsSameContentReplacementWithDifferentFileId()
    {
        using var fileRepo = new FileRepository(_dbPath);
        using var qRepo = new QuarantineRepository(_dbPath);
        var qDir = new TestQuarantineDirectoryProvider(Path.Combine(_root, ".smartfileai-quarantine"));
        var service = new QuarantineService(qRepo, fileRepo, qDir);
        var coordinator = new BatchQuarantineCoordinator(service);
        string path = Path.Combine(_root, "same-content-vm.tmp");
        byte[] contents = System.Text.Encoding.UTF8.GetBytes("same-content-vm-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(path, contents);
        var analyzedIdentity = new WindowsFileIdentityProvider().GetCurrentIdentity(path);
        var item = new FileItem
        {
            Id = 7,
            Name = Path.GetFileName(path),
            FullPath = path,
            ParentPath = _root,
            Size = contents.Length,
            Extension = ".tmp",
            ModifiedTime = DateTime.UtcNow.AddDays(-30),
            VolumeSerial = analyzedIdentity.VolumeSerialHex,
            FileId = analyzedIdentity.FileIdHex
        };
        var candidate = new CleanupCandidate(item, JunkCategory.TemporaryFile, JunkRiskLevel.Safe,
            CleanupRecommendation.Recommended, "临时文件", new[] { "合成旧文件" }, contents.Length, false, true,
            new AnalyzedObjectIdentity(analyzedIdentity.VolumeSerialNumber, analyzedIdentity.FileIdHex));
        var vm = new CleanupCandidatesViewModel(new StubIndexReader(new[] { item }), new StubAnalyzer(candidate),
            new ImmediateUiScheduler(), 100, fileRepo, coordinator, new StubConfirmation(true));
        vm.InitializeScope(_root);
        await vm.StartAnalysisAsync();
        Assert.Equal(1, vm.SelectedCount);

        string replacement = Path.Combine(_root, "same-content-vm-replacement.tmp");
        await File.WriteAllBytesAsync(replacement, contents);
        File.Move(replacement, path, overwrite: true);
        var replacementIdentity = new WindowsFileIdentityProvider().GetCurrentIdentity(path);
        Assert.Equal(contents.Length, new FileInfo(path).Length);
        Assert.False(analyzedIdentity.IsSameObject(replacementIdentity));
        Assert.NotEqual(analyzedIdentity.FileIdHex, replacementIdentity.FileIdHex);

        await vm.QuarantineSelectedAsync();

        Assert.Contains("对象已变化", vm.StatusMessage);
        Assert.True(File.Exists(path));
        Assert.Equal(contents, await File.ReadAllBytesAsync(path));
        Assert.Empty(await service.GetItemsAsync());
    }

    [Fact]
    public async Task R63_BatchQuarantine_RejectsSamePathSameContentReplacementWithDifferentFileId()
    {
        using var fileRepo = new FileRepository(_dbPath);
        using var qRepo = new QuarantineRepository(_dbPath);
        var qDir = new TestQuarantineDirectoryProvider(Path.Combine(_root, ".smartfileai-quarantine"));
        var service = new QuarantineService(qRepo, fileRepo, qDir);
        var coordinator = new BatchQuarantineCoordinator(service);
        string path = Path.Combine(_root, "same-content-batch.tmp");
        byte[] contents = System.Text.Encoding.UTF8.GetBytes("same-content-batch-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(path, contents);
        var analyzedIdentity = new WindowsFileIdentityProvider().GetCurrentIdentity(path);
        string replacement = Path.Combine(_root, "replacement.tmp");
        await File.WriteAllBytesAsync(replacement, contents);
        File.Move(replacement, path, overwrite: true);
        var replacementIdentity = new WindowsFileIdentityProvider().GetCurrentIdentity(path);

        Assert.Equal(contents.Length, new FileInfo(path).Length);
        Assert.Equal(contents, await File.ReadAllBytesAsync(path));
        Assert.False(analyzedIdentity.IsSameObject(replacementIdentity));
        Assert.NotEqual(analyzedIdentity.FileIdHex, replacementIdentity.FileIdHex);

        var report = await coordinator.QuarantineBatchAsync(new[] { (path, analyzedIdentity) });

        Assert.Equal(1, report.TotalRequested);
        Assert.Equal(0, report.SucceededCount);
        Assert.Equal(1, report.FailedCount);
        Assert.Contains("对象已变化", Assert.Single(report.Results).Outcome.Message);
        Assert.True(File.Exists(path));
        Assert.Equal(contents, await File.ReadAllBytesAsync(path));
        Assert.Empty(await service.GetItemsAsync());
    }

    // ==================== R6.4 Controlled Purge (Red-Line Tests) ====================

    [Fact]
    public async Task R64_PurgeAsync_DeletesVerifiedQuarantinedFileAndRetainsAuditRecord()
    {
        using var fileRepo = new FileRepository(_dbPath);
        using var qRepo = new QuarantineRepository(_dbPath);
        var qDir = new TestQuarantineDirectoryProvider(Path.Combine(_root, ".smartfileai-quarantine"));
        var service = new QuarantineService(qRepo, fileRepo, qDir);

        string src = Path.Combine(_root, "purge-me.txt");
        await File.WriteAllTextAsync(src, "exact-content-to-purge");

        var qOut = await service.QuarantineAsync(src);
        Assert.Equal(QuarantineStatus.Quarantined, qOut.Status);
        string id = qOut.Item!.Id;
        string qPath = qOut.Item.QuarantinePath;
        Assert.True(File.Exists(qPath));

        var pOut = await service.PurgeAsync(id);
        Assert.Equal(QuarantineStatus.Purged, pOut.Status);
        Assert.True(pOut.IsSuccess);
        Assert.False(File.Exists(qPath));

        // Active list excludes Purged; audit list (includeRestored: true) preserves it
        Assert.Empty(await service.GetItemsAsync(includeRestored: false));
        var all = await service.GetItemsAsync(includeRestored: true);
        Assert.Single(all);
        Assert.Equal(QuarantineStatus.Purged, all[0].Status);
    }

    [Fact]
    public async Task R64_RedLine_PurgeRefusesConflictItemAndLeavesFileUntouched()
    {
        using var fileRepo = new FileRepository(_dbPath);
        using var qRepo = new QuarantineRepository(_dbPath);
        var qDir = new TestQuarantineDirectoryProvider(Path.Combine(_root, ".smartfileai-quarantine"));
        var service = new QuarantineService(qRepo, fileRepo, qDir);

        string src = Path.Combine(_root, "conflict-file.txt");
        await File.WriteAllTextAsync(src, "original");
        var qOut = await service.QuarantineAsync(src);
        string id = qOut.Item!.Id;
        string qPath = qOut.Item.QuarantinePath;

        // Create conflicting file at original path and trigger Conflict status via RestoreAsync
        await File.WriteAllTextAsync(src, "conflicting-new-file");
        var rOut = await service.RestoreAsync(id);
        Assert.Equal(QuarantineStatus.Conflict, rOut.Status);

        // Red-line: PurgeAsync MUST refuse Conflict items
        var pOut = await service.PurgeAsync(id);
        Assert.Equal(QuarantineStatus.Failed, pOut.Status);
        Assert.True(File.Exists(qPath));
        Assert.True(File.Exists(src));
    }

    [Fact]
    public async Task R64_RedLine_PurgeRefusesTamperedQuarantineFileAndMarksNeedsReview()
    {
        using var fileRepo = new FileRepository(_dbPath);
        using var qRepo = new QuarantineRepository(_dbPath);
        var qDir = new TestQuarantineDirectoryProvider(Path.Combine(_root, ".smartfileai-quarantine"));
        var service = new QuarantineService(qRepo, fileRepo, qDir);

        string src = Path.Combine(_root, "tampered.txt");
        await File.WriteAllTextAsync(src, "original-bytes");
        var qOut = await service.QuarantineAsync(src);
        string id = qOut.Item!.Id;
        string qPath = qOut.Item.QuarantinePath;

        // Tamper with the quarantined file on disk (different content)
        await File.WriteAllTextAsync(qPath, "tampered-by-someone-else");

        var pOut = await service.PurgeAsync(id);
        Assert.Equal(QuarantineStatus.NeedsReview, pOut.Status);
        Assert.True(File.Exists(qPath));
    }

    [Fact]
    public async Task R64_RedLine_ReconcileRecoversPendingPurgeSafely()
    {
        using var fileRepo = new FileRepository(_dbPath);
        using var qRepo = new QuarantineRepository(_dbPath);
        var qDir = new TestQuarantineDirectoryProvider(Path.Combine(_root, ".smartfileai-quarantine"));
        var service = new QuarantineService(qRepo, fileRepo, qDir);

        // Case A: PendingPurge where file still exists and matches -> recovers to Quarantined
        string srcA = Path.Combine(_root, "pending-a.txt");
        await File.WriteAllTextAsync(srcA, "still-here");
        var qA = await service.QuarantineAsync(srcA);
        var recA = (await qRepo.GetAsync(qA.Item!.Id))!;
        recA.Status = QuarantineStatus.PendingPurge;
        await qRepo.UpdateAsync(recA);

        // Case B: PendingPurge where file is already gone -> completes as Purged
        string srcB = Path.Combine(_root, "pending-b.txt");
        await File.WriteAllTextAsync(srcB, "already-gone");
        var qB = await service.QuarantineAsync(srcB);
        var recB = (await qRepo.GetAsync(qB.Item!.Id))!;
        File.Delete(recB.QuarantinePath);
        recB.Status = QuarantineStatus.PendingPurge;
        await qRepo.UpdateAsync(recB);

        await service.ReconcileAsync();

        var afterA = (await qRepo.GetAsync(recA.Id))!;
        var afterB = (await qRepo.GetAsync(recB.Id))!;
        Assert.Equal(QuarantineStatus.Quarantined, afterA.Status);
        Assert.True(File.Exists(afterA.QuarantinePath));
        Assert.Equal(QuarantineStatus.Purged, afterB.Status);
    }

    // ==================== Helpers ====================

    private sealed class TestQuarantineDirectoryProvider : IQuarantineDirectoryProvider
    {
        private readonly string _dir;
        public TestQuarantineDirectoryProvider(string dir) => _dir = dir;
        public string GetQuarantineRoot(string volumeRoot) => _dir;
    }

    private sealed class StubIndexReader : ICleanupIndexReader
    {
        private readonly IReadOnlyList<FileItem> _items;
        public StubIndexReader(IReadOnlyList<FileItem> items) => _items = items;
        public Task<IReadOnlyList<FileItem>> GetIndexPageAsync(string scopePath, long afterId, int pageSize, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FileItem>>(_items.Where(i => i.Id > afterId).Take(pageSize).ToList());
    }

    private sealed class StubAnalyzer : ICleanupAnalyzer
    {
        private readonly CleanupCandidate _candidate;
        public StubAnalyzer(CleanupCandidate candidate) => _candidate = candidate;
        public CleanupCandidate? Analyze(FileItem item, DateTime referenceTimeUtc) => _candidate;
    }

    private sealed class ImmediateUiScheduler : ICleanupUiScheduler
    {
        public Task InvokeAsync(Action action, CancellationToken cancellationToken = default)
        {
            action();
            return Task.CompletedTask;
        }
    }

    private sealed class StubConfirmation : IBatchQuarantineConfirmation
    {
        private readonly bool _result;
        public StubConfirmation(bool result) => _result = result;
        public bool ConfirmBatchQuarantine(IReadOnlyList<CleanupCandidateRowViewModel> candidates, decimal estimatedBytes) => _result;
    }
}
