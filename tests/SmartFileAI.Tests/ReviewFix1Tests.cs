using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Cleanup;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;
using SmartFileAI.Core.Quarantine;
using SmartFileAI.Database;
using SmartFileAI.FileOperations.Quarantine;
using SmartFileAI.Scanner;
using SmartFileAI.UI.Services;
using SmartFileAI.UI.ViewModels;
using Xunit;

namespace SmartFileAI.Tests;

public sealed class ReviewFix1Tests : IDisposable
{
    private readonly string _root;
    private readonly string _dbPath;

    public ReviewFix1Tests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"smartfileai-fix1-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "fix1-test.db");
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

    // ==================== Issue 1: MainViewModel Stale Async Race Tests (Deterministic, Zero Delay) ====================

    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("exception")]
    public async Task LateQuarantineCompletionPreservesNewDirectory(string result)
    {
        string dirA = Path.Combine(_root, "DirA");
        string dirB = Path.Combine(_root, "DirB");
        var a = MakeFile(dirA, "a.txt", 1);
        var b = MakeFile(dirB, "b.txt", 2);
        var repo = new ControllableFileRepository();
        var loadA = repo.DeferDirectory(dirA, FileSortMode.NameAscending);
        var loadB = repo.DeferDirectory(dirB, FileSortMode.NameAscending);
        var pending = new TaskCompletionSource<QuarantineOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new RecordingQuarantineService { PendingResult = pending.Task };
        var vm = new MainViewModel(new NullScanner(), repo, service,
            new RecordingMainUiInteraction(confirmQuarantine: true), autoLoadDrives: false,
            identityProvider: new FixedIdentityProvider());

        vm.SelectedNode = new DirectoryNodeViewModel("A", dirA, false);
        loadA.SetResult(new[] { a });
        await vm.LastViewOperationTask;
        vm.SelectedFile = a;
        Task operation = vm.QuarantineSelectedFileCommand.ExecuteAsync(null);
        await service.QuarantineStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(a.FullPath, Assert.Single(service.QuarantinedPaths));

        vm.SelectedNode = new DirectoryNodeViewModel("B", dirB, false);
        loadB.SetResult(new[] { b });
        await vm.LastViewOperationTask;
        vm.SelectedFile = b;
        string statusB = vm.StatusMessage;
        if (result == "exception")
            pending.SetException(new IOException("fixture error"));
        else
            pending.SetResult(new QuarantineOutcome(
                result == "success" ? QuarantineStatus.Quarantined : QuarantineStatus.Failed, result));
        await operation;

        Assert.Equal(dirB, vm.ScopeDisplayPath);
        Assert.Equal(statusB, vm.StatusMessage);
        Assert.Same(b, vm.SelectedFile);
        Assert.Same(b, Assert.Single(vm.CurrentFiles));
    }

    [Fact]
    public void MainViewModel_OpenAuditLogCommand_ForwardsToUiInteraction()
    {
        var ui = new RecordingMainUiInteraction(confirmQuarantine: false);
        var vm = new MainViewModel(new NullScanner(), new ControllableFileRepository(),
            new RecordingQuarantineService(), ui, autoLoadDrives: false);

        Assert.True(vm.OpenAuditLogCommand.CanExecute(null));
        vm.OpenAuditLogCommand.Execute(null);

        Assert.Equal(1, ui.AuditWindowCalls);
    }

    [Fact]
    public async Task MainViewModel_RejectsObjectReplacementBetweenConfirmAndQuarantine()
    {
        string dir = Path.Combine(_root, "Replacement");
        Directory.CreateDirectory(dir);
        var original = MakeFile(dir, "A.tmp", 7);
        File.WriteAllText(original.FullPath, "AAAAAAA");
        DateTime originalModified = DateTime.UtcNow.AddDays(-10);
        File.SetLastWriteTimeUtc(original.FullPath, originalModified);
        original.ModifiedTime = originalModified;
        var repo = new ControllableFileRepository();
        var gate = repo.DeferDirectory(dir, FileSortMode.NameAscending);
        var quarantine = new RecordingQuarantineService();
        var ui = new ReplacingIdentityUiInteraction(original.FullPath, "replacement object B");
        var identityProvider = new SequenceIdentityProvider(
            new FileObjectIdentity(1, new string('A', 32)),
            new FileObjectIdentity(1, new string('A', 32)),
            new FileObjectIdentity(1, new string('B', 32)));
        var vm = new MainViewModel(new NullScanner(), repo, quarantine, ui, autoLoadDrives: false,
            identityProvider: identityProvider);
        vm.SelectedNode = new DirectoryNodeViewModel("Replacement", dir, false);
        gate.SetResult(new[] { original });
        await vm.LastViewOperationTask;
        vm.SelectedFile = Assert.Single(vm.CurrentFiles);

        await vm.QuarantineSelectedFileAsync();

        Assert.Empty(quarantine.QuarantinedPaths);
        Assert.Contains("文件对象已变化", vm.StatusMessage);
        Assert.True(File.Exists(original.FullPath));
        Assert.Equal("replacement object B", await File.ReadAllTextAsync(original.FullPath));
    }

    [Fact]
    public async Task Fix1_DirectorySwitch_BCompletesBeforeA_FinalStateAndQuarantineBelongToB()
    {
        string dirA = Path.Combine(_root, "DirA");
        string dirB = Path.Combine(_root, "DirB");
        var fileA = MakeFile(dirA, "from_A.txt", 100);
        var fileB1 = MakeFile(dirB, "from_B_1.txt", 200);
        var fileB2 = MakeFile(dirB, "from_B_2.txt", 300);

        var repo = new ControllableFileRepository();
        var tcsA = repo.DeferDirectory(dirA, FileSortMode.NameAscending);
        var tcsB = repo.DeferDirectory(dirB, FileSortMode.NameAscending);
        var quarantine = new RecordingQuarantineService();
        var ui = new RecordingMainUiInteraction(confirmQuarantine: true);

        var vm = new MainViewModel(new NullScanner(), repo, quarantine, ui, autoLoadDrives: false);

        // Select A first (same sort mode NameAscending)
        vm.SelectedNode = new DirectoryNodeViewModel("DirA", dirA, false);
        Task loadA = vm.LastViewOperationTask;

        // While A is in-flight, select B (same sort mode NameAscending)
        vm.SelectedNode = new DirectoryNodeViewModel("DirB", dirB, false);
        Task loadB = vm.LastViewOperationTask;

        // Guard during loading: no obsolete item can be quarantined
        Assert.Null(vm.SelectedFile);
        Assert.Empty(vm.CurrentFiles);
        await vm.QuarantineSelectedFileCommand.ExecuteAsync(null);
        Assert.Empty(quarantine.QuarantinedPaths);

        // Force B to complete FIRST
        tcsB.SetResult(new[] { fileB1, fileB2 });
        await loadB;

        Assert.Equal(dirB, vm.ScopeDisplayPath);
        Assert.Equal(2, vm.CurrentFiles.Count);
        Assert.Equal(new[] { fileB1.FullPath, fileB2.FullPath }, vm.CurrentFiles.Select(f => f.FullPath));
        Assert.Equal("已加载 2 个项目", vm.StatusMessage);

        // Now force stale A to complete SECOND
        tcsA.SetResult(new[] { fileA });
        await loadA;

        // Final path, list, count, status, and actionable target must ALL belong to B
        Assert.Equal(dirB, vm.ScopeDisplayPath);
        Assert.Equal(2, vm.CurrentFiles.Count);
        Assert.All(vm.CurrentFiles, f => Assert.StartsWith(dirB, f.FullPath, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("已加载 2 个项目", vm.StatusMessage);

        vm.SelectedFile = vm.CurrentFiles[0];
        await vm.QuarantineSelectedFileCommand.ExecuteAsync(null);
        Assert.Single(quarantine.QuarantinedPaths);
        Assert.Equal(fileB1.FullPath, quarantine.QuarantinedPaths[0]);
        Assert.StartsWith(fileB1.FullPath + "|", ui.LastQuarantineConfirmedPath);
    }

    [Fact]
    public async Task Fix1_DirectorySwitch_StaleAThrowsException_DoesNotOverwriteBSuccess()
    {
        string dirA = Path.Combine(_root, "DirA_Err");
        string dirB = Path.Combine(_root, "DirB_Ok");
        var fileB = MakeFile(dirB, "good_B.txt", 512);

        var repo = new ControllableFileRepository();
        var tcsA = repo.DeferDirectory(dirA, FileSortMode.NameAscending);
        var tcsB = repo.DeferDirectory(dirB, FileSortMode.NameAscending);

        var vm = new MainViewModel(new NullScanner(), repo, new RecordingQuarantineService(), new RecordingMainUiInteraction(true), autoLoadDrives: false);

        vm.SelectedNode = new DirectoryNodeViewModel("DirA_Err", dirA, false);
        Task loadA = vm.LastViewOperationTask;

        vm.SelectedNode = new DirectoryNodeViewModel("DirB_Ok", dirB, false);
        Task loadB = vm.LastViewOperationTask;

        tcsB.SetResult(new[] { fileB });
        await loadB;
        Assert.Equal("已加载 1 个项目", vm.StatusMessage);

        // Stale A fails with exception AFTER B already succeeded
        tcsA.SetException(new IOException("simulated stale failure"));
        await loadA;

        Assert.Equal(dirB, vm.ScopeDisplayPath);
        Assert.Single(vm.CurrentFiles);
        Assert.Equal(fileB.FullPath, vm.CurrentFiles[0].FullPath);
        Assert.Equal("已加载 1 个项目", vm.StatusMessage);
        Assert.False(vm.IsViewLoading);
    }

    [Fact]
    public async Task Fix1_SwitchAwayFromLoadedA_ClearsStaleSelectionAndBlocksMisQuarantine()
    {
        string dirA = Path.Combine(_root, "DirA_Loaded");
        string dirB = Path.Combine(_root, "DirB_Slow");
        var fileA = MakeFile(dirA, "old_A.txt", 128);
        var fileB = MakeFile(dirB, "new_B.txt", 256);

        var repo = new ControllableFileRepository();
        var tcsA = repo.DeferDirectory(dirA, FileSortMode.NameAscending);
        var tcsB = repo.DeferDirectory(dirB, FileSortMode.NameAscending);
        var quarantine = new RecordingQuarantineService();

        var vm = new MainViewModel(new NullScanner(), repo, quarantine, new RecordingMainUiInteraction(true), autoLoadDrives: false);

        vm.SelectedNode = new DirectoryNodeViewModel("DirA_Loaded", dirA, false);
        tcsA.SetResult(new[] { fileA });
        await vm.LastViewOperationTask;

        // User selects fileA in DirA
        vm.SelectedFile = vm.CurrentFiles[0];
        Assert.Same(fileA, vm.SelectedFile);

        // User switches to DirB while DirB is still loading
        vm.SelectedNode = new DirectoryNodeViewModel("DirB_Slow", dirB, false);
        Task loadB = vm.LastViewOperationTask;

        // Selection is cleared immediately and quarantine is blocked while loading
        Assert.Null(vm.SelectedFile);
        Assert.True(vm.IsViewLoading);
        await vm.QuarantineSelectedFileCommand.ExecuteAsync(null);
        Assert.Empty(quarantine.QuarantinedPaths);

        tcsB.SetResult(new[] { fileB });
        await loadB;
        Assert.False(vm.IsViewLoading);
        Assert.Single(vm.CurrentFiles);
        Assert.Equal(fileB.FullPath, vm.CurrentFiles[0].FullPath);
    }

    [Fact]
    public async Task Fix1_SearchCancelAndSortSwitch_StaleResponsesCannotOverwriteNewView()
    {
        string dirB = Path.Combine(_root, "DirB_Search");
        var fileOld = MakeFile(dirB, "a_old.txt", 10, DateTime.UtcNow.AddDays(-10));
        var fileNew = MakeFile(dirB, "z_new.txt", 20, DateTime.UtcNow);
        var searchHit = MakeFile(dirB, "stale_hit.txt", 30);

        var repo = new ControllableFileRepository();
        var initialDirTcs = repo.DeferDirectory(dirB, FileSortMode.NameAscending);
        var searchTcs = repo.DeferSearch("stale");
        var cancelReloadTcs = repo.DeferDirectory(dirB, FileSortMode.NameAscending);
        var sortNewTcs = repo.DeferDirectory(dirB, FileSortMode.ModifiedNewest);

        var vm = new MainViewModel(new NullScanner(), repo, new RecordingQuarantineService(), new RecordingMainUiInteraction(true), autoLoadDrives: false);

        vm.SelectedNode = new DirectoryNodeViewModel("DirB_Search", dirB, false);
        initialDirTcs.SetResult(new[] { fileOld, fileNew });
        await vm.LastViewOperationTask;

        // 1. Start search "stale", then cancel search by clearing SearchKeyword and invoking SearchAsync
        vm.SearchKeyword = "stale";
        Task searchTask = vm.SearchAsync();

        vm.SearchKeyword = string.Empty;
        Task cancelTask = vm.SearchAsync();
        cancelReloadTcs.SetResult(new[] { fileOld, fileNew });
        await cancelTask;

        // Stale search completes late -> must NOT overwrite directory view
        searchTcs.SetResult(new[] { searchHit });
        await searchTask;

        Assert.Equal(2, vm.CurrentFiles.Count);
        Assert.DoesNotContain(vm.CurrentFiles, f => f.Name == "stale_hit.txt");
        Assert.Equal("已加载 2 个项目", vm.StatusMessage);

        // 2. Switch sort to ModifiedNewest, then immediately switch back to NameAscending
        var backToNameTcs = repo.DeferDirectory(dirB, FileSortMode.NameAscending);
        vm.SelectedSortMode = FileSortMode.ModifiedNewest;
        Task sortNewTask = vm.LastViewOperationTask;

        vm.SelectedSortMode = FileSortMode.NameAscending;
        Task sortNameTask = vm.LastViewOperationTask;

        backToNameTcs.SetResult(new[] { fileOld, fileNew });
        await sortNameTask;

        // Stale ModifiedNewest completes late -> must NOT overwrite NameAscending order
        sortNewTcs.SetResult(new[] { fileNew, fileOld });
        await sortNewTask;

        Assert.Equal(new[] { "a_old.txt", "z_new.txt" }, vm.CurrentFiles.Select(f => f.Name));

        // 3. Clearing SelectedNode invalidates in-flight load
        string dirC = Path.Combine(_root, "DirC_Cleared");
        var tcsC = repo.DeferDirectory(dirC, FileSortMode.NameAscending);
        vm.SelectedNode = new DirectoryNodeViewModel("DirC_Cleared", dirC, false);
        Task loadC = vm.LastViewOperationTask;

        vm.SelectedNode = null;
        tcsC.SetResult(new[] { MakeFile(dirC, "ghost.txt", 1) });
        await loadC;

        Assert.Empty(vm.CurrentFiles);
        Assert.Null(vm.SelectedFile);
        Assert.Equal("就绪", vm.StatusMessage);
    }

    // ==================== Issue 2: Purge Must Preserve New File B's Index ====================

    [Fact]
    public async Task Fix2_NormalPurge_QuarantineA_CreateAndScanB_PurgeA_PreservesBFileHashIndexAndSearch()
    {
        using var fileRepo = new FileRepository(_dbPath);
        using var qRepo = new QuarantineRepository(_dbPath);
        var qDir = new TestQuarantineDirectoryProvider(Path.Combine(_root, ".smartfileai-quarantine"));
        var service = new QuarantineService(qRepo, fileRepo, qDir);
        var scanner = new NormalScanner();

        string workDir = Path.Combine(_root, "workspace_normal");
        Directory.CreateDirectory(workDir);
        string sharedPath = Path.Combine(workDir, "report.txt");

        // Step 1: Create A, scan into index, quarantine A
        await File.WriteAllTextAsync(sharedPath, "OLD-CONTENT-A-11111");
        await ScanIntoRepositoryAsync(scanner, fileRepo, workDir);
        var qOut = await service.QuarantineAsync(sharedPath);
        Assert.Equal(QuarantineStatus.Quarantined, qOut.Status);
        string aId = qOut.Item!.Id;
        string aQuarantinePath = qOut.Item.QuarantinePath;
        long aSize = qOut.Item.Size;

        // Step 2: Create brand-new file B at the exact same original path with different content & scan into index
        await File.WriteAllTextAsync(sharedPath, "NEW-CONTENT-B-22222-DIFFERENT-LENGTH");
        string expectedBHash = ComputeSha256(sharedPath);
        long expectedBSize = new FileInfo(sharedPath).Length;
        Assert.NotEqual(aSize, expectedBSize);

        await ScanIntoRepositoryAsync(scanner, fileRepo, workDir);
        var beforeDir = (await fileRepo.GetFilesByDirectoryAsync(workDir)).ToList();
        Assert.Contains(beforeDir, f => string.Equals(f.FullPath, sharedPath, StringComparison.OrdinalIgnoreCase) && f.Size == expectedBSize);

        // Step 3: Permanently delete quarantined A
        var pOut = await service.PurgeAsync(aId);
        Assert.Equal(QuarantineStatus.Purged, pOut.Status);
        Assert.False(File.Exists(aQuarantinePath));

        // Step 4: Verify B's physical file, SHA-256 hash, directory index entry, and search results are ALL preserved
        Assert.True(File.Exists(sharedPath));
        Assert.Equal(expectedBHash, ComputeSha256(sharedPath));

        var afterDir = (await fileRepo.GetFilesByDirectoryAsync(workDir)).ToList();
        var bEntry = Assert.Single(afterDir, f => string.Equals(f.FullPath, sharedPath, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(expectedBSize, bEntry.Size);

        var searchHits = (await fileRepo.SearchFilesAsync("report", null, 50, workDir, FileSortMode.NameAscending)).ToList();
        var bSearch = Assert.Single(searchHits, f => string.Equals(f.FullPath, sharedPath, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(expectedBSize, bSearch.Size);

        // Issue 3 check: completion message & audit log state file size, NOT actual freed disk space
        Assert.Contains("已永久删除隔离文件；文件大小", pOut.Message);
        Assert.DoesNotContain("实际释放", pOut.Message);
        await using var ctx = new SmartFileAIDbContext(_dbPath);
        var permLogs = await ctx.OperationLogs.AsNoTracking()
            .Where(l => l.Operation == FileOperationType.PermanentDelete && l.Result == OperationResultType.Success)
            .ToListAsync();
        Assert.Single(permLogs);
        Assert.Contains("已永久删除隔离文件；文件大小", permLogs[0].ErrorMessage);
        Assert.DoesNotContain("实际释放", permLogs[0].ErrorMessage);
    }

    [Fact]
    public async Task Fix2_PendingPurgeReconcile_ADisappeared_BAtSourceAndIndexed_PreservesBAndIsIdempotent()
    {
        using var fileRepo = new FileRepository(_dbPath);
        using var qRepo = new QuarantineRepository(_dbPath);
        var qDir = new TestQuarantineDirectoryProvider(Path.Combine(_root, ".smartfileai-quarantine"));
        var service = new QuarantineService(qRepo, fileRepo, qDir);
        var scanner = new NormalScanner();

        string workDir = Path.Combine(_root, "workspace_reconcile");
        Directory.CreateDirectory(workDir);
        string sharedPath = Path.Combine(workDir, "invoice.txt");

        // Step 1: Quarantine A, then simulate crash after delete: A's quarantined file is gone and DB row is PendingPurge
        await File.WriteAllTextAsync(sharedPath, "OLD-INVOICE-A");
        var qOut = await service.QuarantineAsync(sharedPath);
        Assert.Equal(QuarantineStatus.Quarantined, qOut.Status);
        var recordA = (await qRepo.GetAsync(qOut.Item!.Id))!;
        File.Delete(recordA.QuarantinePath);
        recordA.Status = QuarantineStatus.PendingPurge;
        recordA.Message = "永久删除意图已持久化；文件尚未删除。";
        await qRepo.UpdateAsync(recordA);

        // Step 2: Create new file B at original path and index B
        await File.WriteAllTextAsync(sharedPath, "NEW-INVOICE-B-REPLACEMENT-CONTENT");
        string expectedBHash = ComputeSha256(sharedPath);
        long expectedBSize = new FileInfo(sharedPath).Length;
        await ScanIntoRepositoryAsync(scanner, fileRepo, workDir);

        // Step 3: Startup reconcile #1
        var report1 = await service.ReconcileAsync();
        Assert.Equal(1, report1.Examined);

        var after1 = (await qRepo.GetAsync(recordA.Id))!;
        Assert.Equal(QuarantineStatus.Purged, after1.Status);
        Assert.Contains("文件大小", after1.Message);
        Assert.DoesNotContain("实际释放", after1.Message);

        Assert.True(File.Exists(sharedPath));
        Assert.Equal(expectedBHash, ComputeSha256(sharedPath));
        var hits1 = (await fileRepo.SearchFilesAsync("invoice", null, 50, workDir, FileSortMode.NameAscending)).ToList();
        var bHit1 = Assert.Single(hits1, f => string.Equals(f.FullPath, sharedPath, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(expectedBSize, bHit1.Size);

        // Step 4: Startup reconcile #2 -> idempotent, B still intact and searchable
        var report2 = await service.ReconcileAsync();
        Assert.Equal(0, report2.Examined);
        var after2 = (await qRepo.GetAsync(recordA.Id))!;
        Assert.Equal(QuarantineStatus.Purged, after2.Status);
        Assert.Equal(expectedBHash, ComputeSha256(sharedPath));
        var hits2 = (await fileRepo.SearchFilesAsync("invoice", null, 50, workDir, FileSortMode.NameAscending)).ToList();
        Assert.Single(hits2, f => string.Equals(f.FullPath, sharedPath, StringComparison.OrdinalIgnoreCase));
    }

    // ==================== Issue 4: Cleanup Window Action Boundary Copy ====================

    [Fact]
    public void Fix4_CleanupRowCopy_ClarifiesReadOnlyAnalysisAndPreviewQuarantineBoundary()
    {
        var item = MakeFile(_root, "old.tmp", 64);
        var candidate = new CleanupCandidate(
            item, JunkCategory.TemporaryFile, JunkRiskLevel.Safe,
            CleanupRecommendation.Recommended, "临时文件", new[] { "扩展名 .tmp" }, 64, false, true);
        var row = new CleanupCandidateRowViewModel(candidate);

        Assert.Contains("预览并隔离所选文件", row.SelectionHint);
        Assert.Contains("分析阶段只读", row.ReversibilityExplanation);
        Assert.DoesNotContain("本窗口不执行操作", row.ReversibilityExplanation);
    }

    // ==================== Helpers ====================

    private static async Task ScanIntoRepositoryAsync(NormalScanner scanner, FileRepository repo, string dir)
    {
        var items = new List<FileItem>();
        await foreach (var f in scanner.ScanDirectoryAsync(dir))
            items.Add(f);
        if (items.Count > 0)
            await repo.BulkInsertOrUpdateAsync(items);
    }

    private static string ComputeSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static FileItem MakeFile(string parentDir, string name, long size, DateTime? modifiedUtc = null)
    {
        Directory.CreateDirectory(parentDir);
        string path = Path.Combine(parentDir, name);
        File.WriteAllBytes(path, new byte[checked((int)size)]);
        DateTime modified = modifiedUtc ?? DateTime.UtcNow;
        File.SetLastWriteTimeUtc(path, modified);
        return new FileItem
        {
            Name = name,
            FullPath = path,
            ParentPath = parentDir,
            IsDirectory = false,
            Size = size,
            Extension = Path.GetExtension(name).ToLowerInvariant(),
            CreatedTime = modified,
            ModifiedTime = modified,
            VolumeSerial = "0000000000000001",
            FileId = new string('A', 32)
        };
    }

    private sealed class FixedIdentityProvider : IFileIdentityProvider
    {
        public FileObjectIdentity GetCurrentIdentity(string path) => new(1, new string('A', 32));
    }

    private sealed class SequenceIdentityProvider(params FileObjectIdentity[] identities) : IFileIdentityProvider
    {
        private int _index;
        public FileObjectIdentity GetCurrentIdentity(string path)
        {
            int index = Interlocked.Increment(ref _index) - 1;
            return identities[Math.Min(index, identities.Length - 1)];
        }
    }

    private sealed class TestQuarantineDirectoryProvider : IQuarantineDirectoryProvider
    {
        private readonly string _dir;
        public TestQuarantineDirectoryProvider(string dir) => _dir = dir;
        public string GetQuarantineRoot(string volumeRoot) => _dir;
    }

    private sealed class NullScanner : IFileScanner
    {
        public async IAsyncEnumerable<FileItem> ScanDirectoryAsync(string rootPath, IProgress<ScanProgressReport>? progress = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class RecordingQuarantineService : IQuarantineService
    {
        public Task<QuarantineOutcome>? PendingResult { get; init; }
        public Func<string, FileObjectIdentity>? CurrentIdentityFactory { get; init; }
        public TaskCompletionSource QuarantineStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> QuarantinedPaths { get; } = new();
        public Task<FileObjectIdentity> GetCurrentIdentityAsync(string fullPath, CancellationToken cancellationToken = default)
            => Task.FromResult(CurrentIdentityFactory?.Invoke(fullPath) ?? new FileObjectIdentity(1, new string('A', 32)));
        public Task<QuarantineOutcome> QuarantineAsync(string fullPath, FileObjectIdentity expectedIdentity, CancellationToken cancellationToken = default)
        {
            QuarantinedPaths.Add(fullPath);
            QuarantineStarted.TrySetResult();
            return PendingResult ?? Task.FromResult(new QuarantineOutcome(QuarantineStatus.Quarantined, "ok"));
        }
        public Task<QuarantineOutcome> QuarantineAsync(string fullPath, CancellationToken cancellationToken = default)
        {
            QuarantinedPaths.Add(fullPath);
            return PendingResult ?? Task.FromResult(new QuarantineOutcome(QuarantineStatus.Quarantined, "ok"));
        }
        public Task<QuarantineOutcome> RestoreAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult(new QuarantineOutcome(QuarantineStatus.Restored, "ok"));
        public Task<IReadOnlyList<QuarantineItem>> GetItemsAsync(bool includeRestored = false, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<QuarantineItem>>(Array.Empty<QuarantineItem>());
        public Task<QuarantineReconcileReport> ReconcileAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new QuarantineReconcileReport(0, 0, 0, 0, 0, 0, 0));
    }

    private sealed class ReplacingIdentityUiInteraction(string replacementPath, string replacementContent) : IMainUiInteraction
    {
        public string? LastQuarantineConfirmedPath { get; private set; }
        public bool ConfirmDriveRootScan(string targetPath) => false;
        public bool ConfirmQuarantine(string fullPath)
        {
            LastQuarantineConfirmedPath = fullPath;
            File.WriteAllText(replacementPath, replacementContent);
            return true;
        }
        public bool ConfirmQuarantine(string fullPath, FileObjectIdentity expectedIdentity)
        {
            LastQuarantineConfirmedPath = fullPath;
            File.WriteAllText(replacementPath, replacementContent);
            return true;
        }
        public void ShowCleanupExplorer(string scopePath) { }
        public void ShowQuarantineWindow() { }
    }

    private sealed class RecordingMainUiInteraction : IMainUiInteraction
    {
        private readonly bool _confirmQuarantine;
        public int AuditWindowCalls { get; private set; }
        public string? LastQuarantineConfirmedPath { get; private set; }
        public RecordingMainUiInteraction(bool confirmQuarantine) => _confirmQuarantine = confirmQuarantine;
        public bool ConfirmDriveRootScan(string targetPath) => false;
        public bool ConfirmQuarantine(string fullPath)
        {
            LastQuarantineConfirmedPath = fullPath;
            return _confirmQuarantine;
        }
        public bool ConfirmQuarantine(string fullPath, FileObjectIdentity expectedIdentity)
        {
            LastQuarantineConfirmedPath = $"{fullPath}|{expectedIdentity.FileIdHex}";
            return _confirmQuarantine;
        }
        public void ShowCleanupExplorer(string scopePath) { }
        public void ShowQuarantineWindow() { }
        public void ShowAuditLogWindow() => AuditWindowCalls++;
    }

    private sealed class ControllableFileRepository : IFileRepository
    {
        private readonly Dictionary<string, Queue<TaskCompletionSource<IEnumerable<FileItem>>>> _dirQueues = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Queue<TaskCompletionSource<IEnumerable<FileItem>>>> _searchQueues = new(StringComparer.OrdinalIgnoreCase);

        public TaskCompletionSource<IEnumerable<FileItem>> DeferDirectory(string dirPath, FileSortMode sortMode)
        {
            string key = $"{dirPath}|{(int)sortMode}";
            var tcs = new TaskCompletionSource<IEnumerable<FileItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_dirQueues.TryGetValue(key, out var q)) _dirQueues[key] = q = new();
            q.Enqueue(tcs);
            return tcs;
        }

        public TaskCompletionSource<IEnumerable<FileItem>> DeferSearch(string keyword)
        {
            var tcs = new TaskCompletionSource<IEnumerable<FileItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_searchQueues.TryGetValue(keyword, out var q)) _searchQueues[keyword] = q = new();
            q.Enqueue(tcs);
            return tcs;
        }

        public Task<IEnumerable<FileItem>> GetFilesByDirectoryAsync(string directoryPath)
            => GetFilesByDirectoryAsync(directoryPath, FileSortMode.NameAscending);

        public Task<IEnumerable<FileItem>> GetFilesByDirectoryAsync(string directoryPath, FileSortMode sortMode)
        {
            string key = $"{directoryPath}|{(int)sortMode}";
            if (_dirQueues.TryGetValue(key, out var q) && q.Count > 0)
                return q.Dequeue().Task;
            return Task.FromResult<IEnumerable<FileItem>>(Array.Empty<FileItem>());
        }

        public Task<IEnumerable<FileItem>> SearchFilesAsync(string keyword, string? extension = null, int limit = 500)
            => SearchFilesAsync(keyword, extension, limit, null, FileSortMode.NameAscending);

        public Task<IEnumerable<FileItem>> SearchFilesAsync(string keyword, string? extension, int limit, string? scopePath, FileSortMode sortMode)
        {
            if (_searchQueues.TryGetValue(keyword, out var q) && q.Count > 0)
                return q.Dequeue().Task;
            return Task.FromResult<IEnumerable<FileItem>>(Array.Empty<FileItem>());
        }

        public Task BulkInsertOrUpdateAsync(IEnumerable<FileItem> items, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteFileRecordAsync(string fullPath) => Task.CompletedTask;
        public Task LogOperationAsync(OperationLog log) => Task.CompletedTask;
        public Task<int> RecordScanStartAsync(string drive) => Task.FromResult(1);
        public Task CompleteScanAsync(int scanId, long fileCount, long totalSize) => Task.CompletedTask;
    }
}
