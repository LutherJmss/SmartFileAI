using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Win32.SafeHandles;
using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;
using SmartFileAI.Core.Quarantine;
using SmartFileAI.Database;
using SmartFileAI.FileOperations.Native;
using SmartFileAI.FileOperations.Quarantine;
using Xunit;

namespace SmartFileAI.Tests;

public sealed class LegacyReconcilePurgeRegressionTests : IDisposable
{
    private static readonly IFileObjectSystem Native = WindowsFileObjectSystem.Instance;

    private readonly string _root;
    private readonly string _dbPath;
    private readonly FileRepository _files;
    private readonly QuarantineRepository _quarantine;

    public LegacyReconcilePurgeRegressionTests()
    {
        string fixtureRoot = Path.GetTempPath();
        _root = Path.Combine(fixtureRoot, "SmartFileAI_LegacyPurge_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(fixtureRoot, "SmartFileAI_LegacyPurgeDb_" + Guid.NewGuid().ToString("N") + ".db");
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

    [Fact]
    public async Task LegacyRecord_AfterStartupReconcile_SameContentReplacementB_CannotBePurged_AcrossRestarts_AndStillRestores()
    {
        byte[] content = Encoding.UTF8.GetBytes("legacy-reconcile-purge-content-" + Guid.NewGuid().ToString("N"));
        string sourcePath = CreateBytes("legacy-item.bin", content);
        var qOut = await NewService().QuarantineAsync(sourcePath);
        Assert.Equal(QuarantineStatus.Quarantined, qOut.Status);
        var item = qOut.Item!;
        FileObjectIdentity originalAId = FileObjectIdentity.FromPersisted(item.VolumeSerial, item.FileId)!.Value;

        // 1. Prepare legacy Quarantined record with no original identity, empty SourcePath,
        //    and replacement file B at QuarantinePath (identical size & SHA-256, different FileId).
        ExecuteSql("UPDATE QuarantineItems SET VolumeSerial = NULL, FileId = NULL WHERE Id = $id;", ("$id", item.Id));
        File.Delete(item.QuarantinePath);
        File.WriteAllBytes(item.QuarantinePath, content);
        Assert.False(File.Exists(sourcePath));

        FileObjectIdentity fileBId = IdentityOf(item.QuarantinePath);
        string fileBHash = HashLower(item.QuarantinePath);
        Assert.NotEqual(originalAId.FileIdHex, fileBId.FileIdHex);
        Assert.Equal(item.Sha256, fileBHash);
        await ClearOperationLogsAsync();

        // 2. Startup #1: ReconcileAsync runs as during app startup, then reload record from DB.
        await NewService().ReconcileAsync();
        var reloaded1 = (await _quarantine.GetAsync(item.Id))!;
        Assert.Equal(QuarantineStatus.Quarantined, reloaded1.Status);
        Assert.Equal(fileBId.VolumeSerialHex, reloaded1.VolumeSerial);
        Assert.Equal(fileBId.FileIdHex, reloaded1.FileId);

        // 3. Call PurgeAsync via normal service entry -> MUST NOT delete replacement file B!
        var spy1 = new SpyFileObjectSystem(Native);
        var purge1 = await NewService(spy1).PurgeAsync(reloaded1.Id);

        Assert.Equal(QuarantineStatus.Failed, purge1.Status);
        Assert.False(purge1.IsSuccess);
        Assert.Equal(0, spy1.DeleteByHandleCalls);
        Assert.True(File.Exists(item.QuarantinePath));
        Assert.Equal(fileBId, IdentityOf(item.QuarantinePath));
        Assert.Equal(fileBHash, HashLower(item.QuarantinePath));
        Assert.Empty(await GetPermanentDeleteSuccessLogsAsync());

        // 4. Startup #2 (second restart) AND mutate Message to standard UI copy to ensure UI text is NOT relied on.
        ExecuteSql("UPDATE QuarantineItems SET Message = $m WHERE Id = $id;",
            ("$m", "已移入隔离区；文件仍在原盘，未释放磁盘空间。"),
            ("$id", item.Id));
        await NewService().ReconcileAsync();
        var reloaded2 = (await _quarantine.GetAsync(item.Id))!;
        Assert.Equal(QuarantineStatus.Quarantined, reloaded2.Status);

        var spy2 = new SpyFileObjectSystem(Native);
        var purge2 = await NewService(spy2).PurgeAsync(reloaded2.Id);

        Assert.Equal(QuarantineStatus.Failed, purge2.Status);
        Assert.False(purge2.IsSuccess);
        Assert.Equal(0, spy2.DeleteByHandleCalls);
        Assert.True(File.Exists(item.QuarantinePath));
        Assert.Equal(fileBId, IdentityOf(item.QuarantinePath));
        Assert.Equal(fileBHash, HashLower(item.QuarantinePath));
        Assert.Empty(await GetPermanentDeleteSuccessLogsAsync());

        // 5. Legacy restore compatibility MUST still work.
        var restoreOut = await NewService().RestoreAsync(item.Id);
        Assert.Equal(QuarantineStatus.Restored, restoreOut.Status);
        Assert.True(File.Exists(sourcePath));
        Assert.Equal(fileBId, IdentityOf(sourcePath));
        Assert.Equal(fileBHash, HashLower(sourcePath));
    }

    [Fact]
    public async Task LegacyRecord_RestoreConflictThenReconcile_StillCannotBePurged()
    {
        byte[] content = Encoding.UTF8.GetBytes("legacy-conflict-reconcile-" + Guid.NewGuid().ToString("N"));
        string sourcePath = CreateBytes("legacy-conflict.bin", content);
        var item = (await NewService().QuarantineAsync(sourcePath)).Item!;

        ExecuteSql("UPDATE QuarantineItems SET VolumeSerial = NULL, FileId = NULL WHERE Id = $id;", ("$id", item.Id));
        File.Delete(item.QuarantinePath);
        File.WriteAllBytes(item.QuarantinePath, content);
        FileObjectIdentity fileBId = IdentityOf(item.QuarantinePath);
        string fileBHash = HashLower(item.QuarantinePath);

        // Trigger Conflict during RestoreAsync (which binds legacy identity in DB), then remove blocker and Reconcile.
        File.WriteAllText(sourcePath, "blocker");
        var conflictOut = await NewService().RestoreAsync(item.Id);
        Assert.Equal(QuarantineStatus.Conflict, conflictOut.Status);

        File.Delete(sourcePath);
        await ClearOperationLogsAsync();
        await NewService().ReconcileAsync();

        var afterReconcile = (await _quarantine.GetAsync(item.Id))!;
        Assert.Equal(QuarantineStatus.Quarantined, afterReconcile.Status);

        var spy = new SpyFileObjectSystem(Native);
        var purgeOut = await NewService(spy).PurgeAsync(afterReconcile.Id);

        Assert.Equal(QuarantineStatus.Failed, purgeOut.Status);
        Assert.False(purgeOut.IsSuccess);
        Assert.Equal(0, spy.DeleteByHandleCalls);
        Assert.True(File.Exists(item.QuarantinePath));
        Assert.Equal(fileBId, IdentityOf(item.QuarantinePath));
        Assert.Equal(fileBHash, HashLower(item.QuarantinePath));
        Assert.Empty(await GetPermanentDeleteSuccessLogsAsync());
    }

    [Fact]
    public async Task NewQuarantinedRecord_AcrossRestarts_NormalPurgeStillSucceeds()
    {
        string sourcePath = CreateBytes("new-record-purge.bin", Encoding.UTF8.GetBytes("new-record-content"));
        var qOut = await NewService().QuarantineAsync(sourcePath);
        Assert.Equal(QuarantineStatus.Quarantined, qOut.Status);
        var item = qOut.Item!;

        // Simulate two app restarts before permanent deletion
        await NewService().ReconcileAsync();
        await NewService().ReconcileAsync();
        await ClearOperationLogsAsync();

        var spy = new SpyFileObjectSystem(Native);
        var pOut = await NewService(spy).PurgeAsync(item.Id);

        Assert.Equal(QuarantineStatus.Purged, pOut.Status);
        Assert.True(pOut.IsSuccess);
        Assert.Equal(1, spy.DeleteByHandleCalls);
        Assert.False(File.Exists(item.QuarantinePath));
        Assert.Single(await GetPermanentDeleteSuccessLogsAsync());
    }

    [Fact]
    public async Task PreUpgradeHistoricalBackfilledRecord_UpgradedInPlace_CannotBePurged_ButStillRestores()
    {
        byte[] content = Encoding.UTF8.GetBytes("pre-upgrade-backfilled-" + Guid.NewGuid().ToString("N"));
        string sourcePath = CreateBytes("historical-backfilled.bin", content);
        var item = (await NewService().QuarantineAsync(sourcePath)).Item!;

        // Simulate a pre-upgrade R4.1 database where a legacy row was ALREADY backfilled with B's identity
        // and its Message was overwritten (no LegacyBindingNote), and the IdentityProvenance column did not exist yet.
        File.Delete(item.QuarantinePath);
        File.WriteAllBytes(item.QuarantinePath, content);
        FileObjectIdentity fileBId = IdentityOf(item.QuarantinePath);
        string fileBHash = HashLower(item.QuarantinePath);

        ExecuteSql("UPDATE QuarantineItems SET VolumeSerial = $v, FileId = $f, Message = $m WHERE Id = $id;",
            ("$v", fileBId.VolumeSerialHex),
            ("$f", fileBId.FileIdHex),
            ("$m", "已移入隔离区；文件仍在原盘，未释放磁盘空间。"),
            ("$id", item.Id));
        _files.Dispose();
        _quarantine.Dispose();
        SqliteConnection.ClearAllPools();
        ExecuteSql("ALTER TABLE QuarantineItems DROP COLUMN IdentityProvenance;");

        // In-place upgrade adds IdentityProvenance with DEFAULT 0 (Unknown -> fail-closed for purge)
        await using (var ctx = new SmartFileAIDbContext(_dbPath))
        {
            await ctx.InitializeDatabaseAsync();
            await ctx.InitializeDatabaseAsync();
        }

        using var files2 = new FileRepository(_dbPath);
        using var q2 = new QuarantineRepository(_dbPath);
        await ClearOperationLogsAsync();

        var upgraded = (await q2.GetAsync(item.Id))!;
        Assert.Equal(QuarantineIdentityProvenance.Unknown, upgraded.IdentityProvenance);

        // Two restarts must keep provenance Unknown and refuse permanent deletion
        var svc = new QuarantineService(q2, files2, new TestDirectoryProvider(_root));
        await svc.ReconcileAsync();
        await svc.ReconcileAsync();

        var spy = new SpyFileObjectSystem(Native);
        var purgeOut = await new QuarantineService(q2, files2, new TestDirectoryProvider(_root), null, null, spy).PurgeAsync(item.Id);

        Assert.Equal(QuarantineStatus.Failed, purgeOut.Status);
        Assert.False(purgeOut.IsSuccess);
        Assert.Equal(0, spy.DeleteByHandleCalls);
        Assert.True(File.Exists(item.QuarantinePath));
        Assert.Equal(fileBId, IdentityOf(item.QuarantinePath));
        Assert.Equal(fileBHash, HashLower(item.QuarantinePath));
        Assert.Empty(await GetPermanentDeleteSuccessLogsAsync());

        // Restore must still succeed
        var restoreOut = await svc.RestoreAsync(item.Id);
        Assert.Equal(QuarantineStatus.Restored, restoreOut.Status);
        Assert.Equal(fileBId, IdentityOf(sourcePath));
        Assert.Equal(fileBHash, HashLower(sourcePath));
    }

    [Fact]
    public async Task PendingPurge_WithLegacyContentBoundProvenance_ReconcileMarksNeedsReviewNeverPurged()
    {
        byte[] content = Encoding.UTF8.GetBytes("pending-purge-legacy-" + Guid.NewGuid().ToString("N"));
        string sourcePath = CreateBytes("pending-legacy.bin", content);
        var item = (await NewService().QuarantineAsync(sourcePath)).Item!;

        ExecuteSql("UPDATE QuarantineItems SET IdentityProvenance = $p, Status = $s WHERE Id = $id;",
            ("$p", (int)QuarantineIdentityProvenance.LegacyContentBound),
            ("$s", (int)QuarantineStatus.PendingPurge),
            ("$id", item.Id));
        File.Delete(item.QuarantinePath);
        await ClearOperationLogsAsync();

        await NewService().ReconcileAsync();

        var after = (await _quarantine.GetAsync(item.Id))!;
        Assert.Equal(QuarantineStatus.NeedsReview, after.Status);
        Assert.NotEqual(QuarantineStatus.Purged, after.Status);
        Assert.Empty(await GetPermanentDeleteSuccessLogsAsync());
    }
    // ==================== Helpers ====================

    private QuarantineService NewService(IFileObjectSystem? fs = null)
        => new(_quarantine, _files, new TestDirectoryProvider(_root), faultHook: null, probeHook: null, fileSystem: fs);

    private string CreateBytes(string name, byte[] content)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private static string HashLower(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static FileObjectIdentity IdentityOf(string path)
    {
        using SafeFileHandle handle = Native.OpenFileForRename(path);
        return Native.GetIdentity(handle);
    }

    private void ExecuteSql(string sql, params (string Name, object? Value)[] parameters)
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private async Task ClearOperationLogsAsync()
    {
        await using var ctx = new SmartFileAIDbContext(_dbPath);
        await ctx.Database.ExecuteSqlRawAsync("DELETE FROM OperationLogs;");
    }

    private async Task<List<OperationLog>> GetPermanentDeleteSuccessLogsAsync()
    {
        await using var ctx = new SmartFileAIDbContext(_dbPath);
        return await ctx.OperationLogs.AsNoTracking()
            .Where(l => l.Operation == FileOperationType.PermanentDelete && l.Result == OperationResultType.Success)
            .ToListAsync();
    }

    private sealed class TestDirectoryProvider(string root) : IQuarantineDirectoryProvider
    {
        public string GetQuarantineRoot(string volumeRoot) => Path.Combine(root, ".smartfileai-quarantine");
    }

    private sealed class SpyFileObjectSystem(IFileObjectSystem inner) : IFileObjectSystem
    {
        public int DeleteByHandleCalls { get; private set; }
        public SafeFileHandle OpenFileForRename(string path) => inner.OpenFileForRename(path);
        public SafeFileHandle OpenDirectory(string path) => inner.OpenDirectory(path);
        public SafeFileHandle? TryOpenForInspection(string path) => inner.TryOpenForInspection(path);
        public FileObjectIdentity GetIdentity(SafeFileHandle handle) => inner.GetIdentity(handle);
        public FileObjectAttributes GetAttributes(SafeFileHandle handle) => inner.GetAttributes(handle);
        public string GetFinalPath(SafeFileHandle handle) => inner.GetFinalPath(handle);
        public string ComputeSha256(SafeFileHandle handle, out long size) => inner.ComputeSha256(handle, out size);
        public void RenameInto(SafeFileHandle file, SafeFileHandle targetDirectory, string leafName)
            => inner.RenameInto(file, targetDirectory, leafName);
        public void DeleteByHandle(SafeFileHandle file)
        {
            DeleteByHandleCalls++;
            inner.DeleteByHandle(file);
        }
    }
}
