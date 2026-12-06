using System.Diagnostics;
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

public sealed class PurgeSafetyRegressionTests : IDisposable
{
    private static readonly IFileObjectSystem Native = WindowsFileObjectSystem.Instance;

    private readonly string _root;
    private readonly string _dbPath;
    private readonly FileRepository _files;
    private readonly QuarantineRepository _quarantine;
    private readonly List<string> _junctionsToRemove = new();

    public PurgeSafetyRegressionTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "SmartFileAI_PurgeFix_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(Path.GetTempPath(), "SmartFileAI_PurgeFixDb_" + Guid.NewGuid().ToString("N") + ".db");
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
        foreach (string junction in _junctionsToRemove)
        {
            try { if (Directory.Exists(junction)) Directory.Delete(junction, recursive: false); } catch { }
        }
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
        foreach (var p in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }

    // ==================== 1. Pre-Purge Identity Validation ====================

    [Theory]
    [InlineData(null, null)]
    [InlineData("0123456789ABCDEF", null)]
    [InlineData(null, "0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("", "0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789ABCDEF", "")]
    [InlineData("1234", "0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789ABCDEF", "0123456789ABCDEF")]
    [InlineData("0123456789ABCDEF", "GGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGG")]
    [InlineData("GGGGGGGGGGGGGGGG", "0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0000000000000000", "0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789ABCDEF", "00000000000000000000000000000000")]
    public void FromPersisted_RejectsMissingIncompleteNonHexAndZeroIdentities(string? volumeSerial, string? fileId)
    {
        Assert.Null(FileObjectIdentity.FromPersisted(volumeSerial, fileId));
    }

    [Fact]
    public async Task Purge_LegacyRecordWithoutIdentity_SameContentReplacement_RefusesBeforePendingPurgeAndNeverDeletes()
    {
        byte[] content = Encoding.UTF8.GetBytes("same-content-legacy-" + Guid.NewGuid().ToString("N"));
        string src = CreateBytes("legacy-purge.bin", content);
        var qOut = await NewService().QuarantineAsync(src);
        Assert.Equal(QuarantineStatus.Quarantined, qOut.Status);
        var item = qOut.Item!;

        // Simulate legacy pre-identity record (VolumeSerial = NULL, FileId = NULL)
        SetIdentityInDb(item.Id, null, null);

        // Replace quarantined file with a different object containing identical bytes
        File.Delete(item.QuarantinePath);
        File.WriteAllBytes(item.QuarantinePath, content);
        FileObjectIdentity replacementId = IdentityOf(item.QuarantinePath);
        Assert.Equal(item.Sha256, HashLower(item.QuarantinePath));

        var spy = new SpyFileObjectSystem(Native);
        var pOut = await NewService(spy).PurgeAsync(item.Id);

        Assert.Equal(QuarantineStatus.Failed, pOut.Status);
        Assert.False(pOut.IsSuccess);
        Assert.Equal(0, spy.DeleteByHandleCalls);
        Assert.True(File.Exists(item.QuarantinePath));
        Assert.Equal(content, File.ReadAllBytes(item.QuarantinePath));
        Assert.Equal(replacementId, IdentityOf(item.QuarantinePath));

        var stored = (await _quarantine.GetAsync(item.Id))!;
        Assert.Equal(QuarantineStatus.Quarantined, stored.Status);
        Assert.Null(stored.VolumeSerial);
        Assert.Null(stored.FileId);

        var permLogs = await GetOperationLogsAsync(FileOperationType.PermanentDelete);
        Assert.Empty(permLogs);
    }

    [Theory]
    [InlineData("0123456789ABCDEF", null)]
    [InlineData(null, "0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("1234", "0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789ABCDEF", "ZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZ")]
    [InlineData("0000000000000000", "0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789ABCDEF", "00000000000000000000000000000000")]
    public async Task Purge_IncompleteOrInvalidPersistedIdentity_RefusesBeforePendingPurgeAndNeverDeletes(string? badVolume, string? badFileId)
    {
        string src = CreateFile("bad-id-purge.txt", "payload-" + Guid.NewGuid().ToString("N"));
        var item = (await NewService().QuarantineAsync(src)).Item!;
        SetIdentityInDb(item.Id, badVolume, badFileId);

        var spy = new SpyFileObjectSystem(Native);
        var pOut = await NewService(spy).PurgeAsync(item.Id);

        Assert.Equal(QuarantineStatus.Failed, pOut.Status);
        Assert.False(pOut.IsSuccess);
        Assert.Equal(0, spy.DeleteByHandleCalls);
        Assert.True(File.Exists(item.QuarantinePath));

        var stored = (await _quarantine.GetAsync(item.Id))!;
        Assert.Equal(QuarantineStatus.Quarantined, stored.Status);
        Assert.Equal(badVolume, stored.VolumeSerial);
        Assert.Equal(badFileId, stored.FileId);

        var permLogs = await GetOperationLogsAsync(FileOperationType.PermanentDelete);
        Assert.Empty(permLogs);
    }

    [Fact]
    public async Task Purge_KernelIdentityUnreadable_RefusesBeforePendingPurgeAndNeverDeletes()
    {
        string src = CreateFile("unreadable-id.txt", "keep-me");
        var item = (await NewService().QuarantineAsync(src)).Item!;

        var spy = new SpyFileObjectSystem(Native)
        {
            OnGetIdentity = _ => throw new FileObjectException("simulated: no file id", 87)
        };
        var pOut = await NewService(spy).PurgeAsync(item.Id);

        Assert.Equal(QuarantineStatus.Failed, pOut.Status);
        Assert.False(pOut.IsSuccess);
        Assert.Contains("对象标识", pOut.Message);
        Assert.Equal(0, spy.DeleteByHandleCalls);
        Assert.True(File.Exists(item.QuarantinePath));

        var stored = (await _quarantine.GetAsync(item.Id))!;
        Assert.Equal(QuarantineStatus.Quarantined, stored.Status);
        Assert.Empty(await GetOperationLogsAsync(FileOperationType.PermanentDelete));
    }

    [Fact]
    public async Task LegacyRecordWithoutIdentity_PurgeRefused_ExistingRestoreFlowStillSucceeds()
    {
        string content = "legacy-still-restorable-" + Guid.NewGuid().ToString("N");
        string src = CreateFile("legacy-restore-ok.txt", content);
        string expectedHash = HashLower(src);
        var item = (await NewService().QuarantineAsync(src)).Item!;
        SetIdentityInDb(item.Id, null, null);

        // Purge must fail without binding or deleting
        var spy = new SpyFileObjectSystem(Native);
        var pOut = await NewService(spy).PurgeAsync(item.Id);
        Assert.Equal(QuarantineStatus.Failed, pOut.Status);
        Assert.Equal(0, spy.DeleteByHandleCalls);
        Assert.True(File.Exists(item.QuarantinePath));

        // Existing legacy restore flow must continue to work
        var rOut = await NewService().RestoreAsync(item.Id);
        Assert.Equal(QuarantineStatus.Restored, rOut.Status);
        Assert.True(File.Exists(src));
        Assert.Equal(expectedHash, HashLower(src));
    }

    // ==================== 2. Post-Delete & PendingPurge Status Determination ====================

    [Fact]
    public async Task PendingPurgeReconcile_PathReplacedWithDirectory_DoesNotRecordPurgedOrSuccessAudit()
    {
        string src = CreateFile("pending-dir.txt", "original-before-dir");
        var item = (await NewService().QuarantineAsync(src)).Item!;
        await ClearOperationLogsAsync();

        File.Delete(item.QuarantinePath);
        Directory.CreateDirectory(item.QuarantinePath);
        SetStatusInDb(item.Id, QuarantineStatus.PendingPurge);

        var spy = new SpyFileObjectSystem(Native);
        await NewService(spy).ReconcileAsync();

        var after = (await _quarantine.GetAsync(item.Id))!;
        Assert.Equal(QuarantineStatus.NeedsReview, after.Status);
        Assert.NotEqual(QuarantineStatus.Purged, after.Status);
        Assert.Contains("目录", after.Message);
        Assert.True(Directory.Exists(item.QuarantinePath));
        Assert.Equal(0, spy.DeleteByHandleCalls);

        var successLogs = await GetSuccessLogsAsync();
        Assert.Empty(successLogs);
    }

    [Fact]
    public async Task PendingPurgeReconcile_PathReplacedWithDirectoryJunction_DoesNotRecordPurgedOrSuccessAudit()
    {
        string src = CreateFile("pending-junction.txt", "original-before-junction");
        var item = (await NewService().QuarantineAsync(src)).Item!;
        await ClearOperationLogsAsync();

        File.Delete(item.QuarantinePath);
        string targetDir = Path.Combine(_root, "junction-target");
        Directory.CreateDirectory(targetDir);
        CreateDirectoryJunction(item.QuarantinePath, targetDir);
        _junctionsToRemove.Add(item.QuarantinePath);
        SetStatusInDb(item.Id, QuarantineStatus.PendingPurge);

        var spy = new SpyFileObjectSystem(Native);
        await NewService(spy).ReconcileAsync();

        var after = (await _quarantine.GetAsync(item.Id))!;
        Assert.Equal(QuarantineStatus.NeedsReview, after.Status);
        Assert.NotEqual(QuarantineStatus.Purged, after.Status);
        Assert.Contains("重解析点", after.Message);
        Assert.Equal(0, spy.DeleteByHandleCalls);

        var successLogs = await GetSuccessLogsAsync();
        Assert.Empty(successLogs);
    }

    [Fact]
    public async Task PendingPurgeReconcile_PathIsFileReparsePoint_DoesNotRecordPurgedOrSuccessAudit()
    {
        string src = CreateFile("pending-file-reparse.txt", "original-before-reparse");
        var item = (await NewService().QuarantineAsync(src)).Item!;
        await ClearOperationLogsAsync();
        SetStatusInDb(item.Id, QuarantineStatus.PendingPurge);

        var spy = new SpyFileObjectSystem(Native)
        {
            OnGetAttributes = _ => new FileObjectAttributes(IsDirectory: false, IsReparsePoint: true)
        };
        await NewService(spy).ReconcileAsync();

        var after = (await _quarantine.GetAsync(item.Id))!;
        Assert.Equal(QuarantineStatus.NeedsReview, after.Status);
        Assert.NotEqual(QuarantineStatus.Purged, after.Status);
        Assert.Contains("重解析点", after.Message);
        Assert.Equal(0, spy.DeleteByHandleCalls);
        Assert.Empty(await GetSuccessLogsAsync());
    }

    [Theory]
    [InlineData(5, "访问被拒绝")]
    [InlineData(32, "共享冲突")]
    public async Task PendingPurgeReconcile_InspectionDeniedOrSharingConflict_DoesNotRecordPurgedOrSuccessAudit(int win32Error, string expectedKeyword)
    {
        string src = CreateFile($"pending-err-{win32Error}.txt", "original-locked");
        var item = (await NewService().QuarantineAsync(src)).Item!;
        await ClearOperationLogsAsync();
        SetStatusInDb(item.Id, QuarantineStatus.PendingPurge);

        var spy = new SpyFileObjectSystem(Native)
        {
            OnTryOpenForInspection = path =>
            {
                if (VerifiedFileMove.PathsEqual(path, item.QuarantinePath))
                    throw new FileObjectException($"simulated error {win32Error}", win32Error);
                return Native.TryOpenForInspection(path);
            }
        };
        await NewService(spy).ReconcileAsync();

        var after = (await _quarantine.GetAsync(item.Id))!;
        Assert.Equal(QuarantineStatus.NeedsReview, after.Status);
        Assert.NotEqual(QuarantineStatus.Purged, after.Status);
        Assert.Contains("无法检查", after.Message);
        Assert.Contains(expectedKeyword, after.Message);
        Assert.Equal(0, spy.DeleteByHandleCalls);
        Assert.Empty(await GetSuccessLogsAsync());
    }

    [Fact]
    public async Task PendingPurgeReconcile_PathOccupiedByDifferentRegularFile_DistinguishesOtherObjectAndDoesNotDelete()
    {
        byte[] content = Encoding.UTF8.GetBytes("impostor-pending-" + Guid.NewGuid().ToString("N"));
        string src = CreateBytes("pending-other-file.bin", content);
        var item = (await NewService().QuarantineAsync(src)).Item!;
        await ClearOperationLogsAsync();

        File.Delete(item.QuarantinePath);
        File.WriteAllBytes(item.QuarantinePath, content); // same bytes, different FileId
        SetStatusInDb(item.Id, QuarantineStatus.PendingPurge);

        var spy = new SpyFileObjectSystem(Native);
        await NewService(spy).ReconcileAsync();

        var after = (await _quarantine.GetAsync(item.Id))!;
        Assert.Equal(QuarantineStatus.NeedsReview, after.Status);
        Assert.Contains("其他", after.Message);
        Assert.True(File.Exists(item.QuarantinePath));
        Assert.Equal(0, spy.DeleteByHandleCalls);
        Assert.Empty(await GetSuccessLogsAsync());
    }

    [Theory]
    [InlineData("directory", "目录")]
    [InlineData("reparse", "重解析点")]
    [InlineData("access_denied", "访问被拒绝")]
    [InlineData("sharing_conflict", "共享冲突")]
    [InlineData("different_file", "其他")]
    [InlineData("original_still_present", "原隔离文件对象仍然存在")]
    public async Task NormalPurge_PostDeleteAbnormalState_DoesNotRecordPurgedOrSuccessAudit(string scenario, string expectedKeyword)
    {
        string src = CreateFile($"post-delete-{scenario}.txt", "purge-post-check-" + scenario);
        var item = (await NewService().QuarantineAsync(src)).Item!;
        await ClearOperationLogsAsync();

        string? decoyPath = null;
        if (scenario == "different_file")
            decoyPath = CreateFile($"decoy-{scenario}.txt", "other-object");

        bool deletedCalled = false;
        var spy = new SpyFileObjectSystem(Native)
        {
            OnDeleteByHandle = handle =>
            {
                deletedCalled = true;
                if (scenario == "original_still_present")
                    return; // simulate handle closed while object still remains present
                Native.DeleteByHandle(handle);
            },
            OnTryOpenForInspection = path =>
            {
                if (!deletedCalled || !VerifiedFileMove.PathsEqual(path, item.QuarantinePath))
                    return Native.TryOpenForInspection(path);

                return scenario switch
                {
                    "access_denied" => throw new FileObjectException("simulated access denied", 5),
                    "sharing_conflict" => throw new FileObjectException("simulated sharing violation", 32),
                    "directory" => Native.OpenDirectory(_root),
                    "reparse" => Native.OpenDirectory(_root),
                    "different_file" => Native.TryOpenForInspection(decoyPath!),
                    "original_still_present" => Native.TryOpenForInspection(path),
                    _ => Native.TryOpenForInspection(path)
                };
            },
            OnGetAttributes = handle =>
            {
                if (deletedCalled && scenario == "reparse")
                    return new FileObjectAttributes(IsDirectory: false, IsReparsePoint: true);
                return Native.GetAttributes(handle);
            }
        };

        var pOut = await NewService(spy).PurgeAsync(item.Id);

        Assert.Equal(QuarantineStatus.NeedsReview, pOut.Status);
        Assert.False(pOut.IsSuccess);
        Assert.Contains(expectedKeyword, pOut.Message);

        var stored = (await _quarantine.GetAsync(item.Id))!;
        Assert.Equal(QuarantineStatus.NeedsReview, stored.Status);
        Assert.NotEqual(QuarantineStatus.Purged, stored.Status);

        var successLogs = await GetSuccessLogsAsync();
        Assert.Empty(successLogs);
    }

    // ==================== Helpers ====================

    private QuarantineService NewService(IFileObjectSystem? fs = null)
        => new(_quarantine, _files, new TestDirectoryProvider(_root), faultHook: null, probeHook: null, fileSystem: fs);

    private string CreateFile(string name, string content) => CreateBytes(name, Encoding.UTF8.GetBytes(content));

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

    private void SetIdentityInDb(string id, string? volumeSerial, string? fileId)
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE QuarantineItems SET VolumeSerial = $v, FileId = $f WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$v", (object?)volumeSerial ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$f", (object?)fileId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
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

    private async Task ClearOperationLogsAsync()
    {
        await using var ctx = new SmartFileAIDbContext(_dbPath);
        await ctx.Database.ExecuteSqlRawAsync("DELETE FROM OperationLogs;");
    }

    private async Task<List<OperationLog>> GetOperationLogsAsync(FileOperationType op)
    {
        await using var ctx = new SmartFileAIDbContext(_dbPath);
        return await ctx.OperationLogs.AsNoTracking().Where(l => l.Operation == op).ToListAsync();
    }

    private async Task<List<OperationLog>> GetSuccessLogsAsync()
    {
        await using var ctx = new SmartFileAIDbContext(_dbPath);
        return await ctx.OperationLogs.AsNoTracking().Where(l => l.Result == OperationResultType.Success).ToListAsync();
    }

    private static void CreateDirectoryJunction(string junctionPath, string targetDir)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{targetDir}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"mklink /J failed ({proc.ExitCode}): {stdout} {stderr}");
    }

    private sealed class TestDirectoryProvider(string root) : IQuarantineDirectoryProvider
    {
        public string GetQuarantineRoot(string volumeRoot) => Path.Combine(root, ".smartfileai-quarantine");
    }

    private sealed class SpyFileObjectSystem(IFileObjectSystem inner) : IFileObjectSystem
    {
        public int DeleteByHandleCalls { get; private set; }
        public Func<SafeFileHandle, FileObjectIdentity>? OnGetIdentity { get; init; }
        public Func<SafeFileHandle, FileObjectAttributes>? OnGetAttributes { get; init; }
        public Func<string, SafeFileHandle?>? OnTryOpenForInspection { get; init; }
        public Action<SafeFileHandle>? OnDeleteByHandle { get; init; }

        public SafeFileHandle OpenFileForRename(string path) => inner.OpenFileForRename(path);
        public SafeFileHandle OpenDirectory(string path) => inner.OpenDirectory(path);
        public SafeFileHandle? TryOpenForInspection(string path)
            => OnTryOpenForInspection is not null ? OnTryOpenForInspection(path) : inner.TryOpenForInspection(path);
        public FileObjectIdentity GetIdentity(SafeFileHandle handle)
            => OnGetIdentity is not null ? OnGetIdentity(handle) : inner.GetIdentity(handle);
        public FileObjectAttributes GetAttributes(SafeFileHandle handle)
            => OnGetAttributes is not null ? OnGetAttributes(handle) : inner.GetAttributes(handle);
        public string GetFinalPath(SafeFileHandle handle) => inner.GetFinalPath(handle);
        public string ComputeSha256(SafeFileHandle handle, out long size) => inner.ComputeSha256(handle, out size);
        public void RenameInto(SafeFileHandle file, SafeFileHandle targetDirectory, string leafName)
            => inner.RenameInto(file, targetDirectory, leafName);
        public void DeleteByHandle(SafeFileHandle file)
        {
            DeleteByHandleCalls++;
            if (OnDeleteByHandle is not null) OnDeleteByHandle(file);
            else inner.DeleteByHandle(file);
        }
    }
}
