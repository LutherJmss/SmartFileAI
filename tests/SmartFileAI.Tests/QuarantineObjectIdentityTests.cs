using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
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

/// <summary>
/// 1R4.1: the quarantine move is done through the verified, still-held object handle in both
/// directions, the target is a held directory on the same volume, and the kernel object identity is
/// persisted. All fixtures are created here under the temp directory.
/// </summary>
public sealed class QuarantineObjectIdentityTests : IDisposable
{
    private static readonly IFileObjectSystem Native = WindowsFileObjectSystem.Instance;

    private readonly string _root;
    private readonly string _dbPath;
    private readonly FileRepository _files;
    private readonly QuarantineRepository _quarantine;

    public QuarantineObjectIdentityTests()
    {
        string fixtureRoot = Path.GetTempPath();
        _root = Path.Combine(fixtureRoot, "SmartFileAI_QId_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(fixtureRoot, "SmartFileAI_QIdDb_" + Guid.NewGuid().ToString("N") + ".db");
        using var context = new SmartFileAIDbContext(_dbPath);
        context.InitializeDatabaseAsync().GetAwaiter().GetResult();
        _files = new FileRepository(_dbPath);
        _quarantine = new QuarantineRepository(_dbPath);
    }

    public void Dispose()
    {
        _files.Dispose();
        _quarantine.Dispose();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
        foreach (var p in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }

    private string CreateFile(string name, string content) => CreateBytes(name, Encoding.UTF8.GetBytes(content));

    private string CreateBytes(string name, byte[] content)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static FileObjectIdentity IdentityOf(string path)
    {
        using SafeFileHandle handle = Native.OpenFileForRename(path);
        return Native.GetIdentity(handle);
    }

    // Runs an action and returns 0, or the Win32 error code carried by the exception (32 = sharing violation).
    private static int Attempt(Action action)
    {
        try { action(); return 0; }
        catch (Exception ex) { return ex.HResult & 0xFFFF; }
    }

    private QuarantineService NewService(
        Action<string>? faultHook = null,
        Action<string>? probeHook = null,
        IQuarantineDirectoryProvider? directories = null,
        IFileObjectSystem? fileSystem = null)
        => new(_quarantine, _files, directories ?? new TestDirectoryProvider(_root), faultHook, probeHook, fileSystem);

    private void ClearIdentity(string id) => ExecuteSql($"UPDATE QuarantineItems SET VolumeSerial = NULL, FileId = NULL WHERE Id = '{id}';");

    private void ExecuteSql(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private List<string> ColumnNames()
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_table_info('QuarantineItems');";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    private sealed class TestDirectoryProvider : IQuarantineDirectoryProvider
    {
        private readonly string _root;
        public TestDirectoryProvider(string root) => _root = root;
        public string GetQuarantineRoot(string volumeRoot) => Path.Combine(_root, ".q");
    }

    private class DecoratingFileSystem : IFileObjectSystem
    {
        private readonly IFileObjectSystem _inner;
        protected DecoratingFileSystem(IFileObjectSystem inner) => _inner = inner;

        public virtual SafeFileHandle OpenFileForRename(string path) => _inner.OpenFileForRename(path);
        public virtual SafeFileHandle OpenDirectory(string path) => _inner.OpenDirectory(path);
        public virtual SafeFileHandle? TryOpenForInspection(string path) => _inner.TryOpenForInspection(path);
        public virtual FileObjectIdentity GetIdentity(SafeFileHandle handle) => _inner.GetIdentity(handle);
        public virtual FileObjectAttributes GetAttributes(SafeFileHandle handle) => _inner.GetAttributes(handle);
        public virtual string GetFinalPath(SafeFileHandle handle) => _inner.GetFinalPath(handle);
        public virtual string ComputeSha256(SafeFileHandle handle, out long size) => _inner.ComputeSha256(handle, out size);
        public virtual void RenameInto(SafeFileHandle file, SafeFileHandle targetDirectory, string leafName)
            => _inner.RenameInto(file, targetDirectory, leafName);
        public virtual void DeleteByHandle(SafeFileHandle file) => _inner.DeleteByHandle(file);
    }

    /// <summary>A volume whose file system answers ERROR_INVALID_PARAMETER to the file id query, as exFAT does.</summary>
    private sealed class NoIdentityFileSystem : DecoratingFileSystem
    {
        private readonly HashSet<SafeFileHandle> _fileHandles = new();
        public NoIdentityFileSystem() : base(Native) { }
        public override SafeFileHandle OpenFileForRename(string path)
        {
            SafeFileHandle handle = base.OpenFileForRename(path);
            _fileHandles.Add(handle);
            return handle;
        }
        public override FileObjectIdentity GetIdentity(SafeFileHandle handle)
            => _fileHandles.Contains(handle) ? throw new FileObjectException("simulated: no file id on this file system", 87) : base.GetIdentity(handle);
    }

    /// <summary>Reports the target directory as sitting on a different volume.</summary>
    private sealed class OtherVolumeDirectoryFileSystem : DecoratingFileSystem
    {
        private readonly HashSet<SafeFileHandle> _directoryHandles = new();
        public OtherVolumeDirectoryFileSystem() : base(Native) { }
        public override SafeFileHandle OpenDirectory(string path)
        {
            SafeFileHandle handle = base.OpenDirectory(path);
            _directoryHandles.Add(handle);
            return handle;
        }
        public override FileObjectIdentity GetIdentity(SafeFileHandle handle)
        {
            FileObjectIdentity identity = base.GetIdentity(handle);
            return _directoryHandles.Contains(handle) ? identity with { VolumeSerialNumber = identity.VolumeSerialNumber ^ 0xFFFF0000 } : identity;
        }
    }

    /// <summary>The kernel resolves the opened name to a different path, as it does behind a junction.</summary>
    private sealed class RelocatedPathFileSystem : DecoratingFileSystem
    {
        public RelocatedPathFileSystem() : base(Native) { }
        public override string GetFinalPath(SafeFileHandle handle) => base.GetFinalPath(handle) + ".elsewhere";
    }

    /// <summary>Another process claims the target name between the directory check and the rename.</summary>
    private sealed class OccupiedTargetFileSystem : DecoratingFileSystem
    {
        private string? _lastDirectory;
        public OccupiedTargetFileSystem() : base(Native) { }
        public override SafeFileHandle OpenDirectory(string path)
        {
            _lastDirectory = path;
            return base.OpenDirectory(path);
        }
        public override void RenameInto(SafeFileHandle file, SafeFileHandle targetDirectory, string leafName)
        {
            File.WriteAllText(Path.Combine(_lastDirectory!, leafName), "racer");
            base.RenameInto(file, targetDirectory, leafName);
        }
    }

    // ---------------------------------------------------------------- quarantine direction

    [Fact]
    public async Task Quarantine_SameContentDifferentObject_CannotReplaceHeldObject()
    {
        byte[] content = Encoding.UTF8.GetBytes("same-content-" + Guid.NewGuid().ToString("N"));
        string file = CreateBytes("held.bin", content);
        string decoy = CreateBytes("decoy.bin", content);
        FileObjectIdentity held = IdentityOf(file);
        Assert.NotEqual(held.FileIdHex, IdentityOf(decoy).FileIdHex);
        var attempts = new List<int>();

        var outcome = await NewService(probeHook: point =>
        {
            if (point != QuarantineService.ProbeQuarantineBeforeRename) return;
            attempts.Add(Attempt(() => File.Delete(file)));
            attempts.Add(Attempt(() => File.Move(file, Path.Combine(_root, "moved-away.bin"))));
            attempts.Add(Attempt(() => File.Move(decoy, file, overwrite: true)));
        }).QuarantineAsync(file);

        Assert.Equal(new[] { 32, 32, 5 }, attempts);
        Assert.Equal(QuarantineStatus.Quarantined, outcome.Status);
        Assert.False(File.Exists(file));
        Assert.True(File.Exists(decoy));
        Assert.Equal(content, File.ReadAllBytes(decoy));
        Assert.Equal(held, IdentityOf(outcome.Item!.QuarantinePath));
        Assert.Equal(held.VolumeSerialHex, outcome.Item.VolumeSerial);
        Assert.Equal(held.FileIdHex, outcome.Item.FileId);
        Assert.Equal(content, File.ReadAllBytes(outcome.Item.QuarantinePath));
    }

    [Fact]
    public async Task Quarantine_ObjectSwappedBeforeOpen_MovesTheVerifiedObject()
    {
        byte[] content = Encoding.UTF8.GetBytes("swap-" + Guid.NewGuid().ToString("N"));
        string file = CreateBytes("slot.bin", content);
        FileObjectIdentity first = IdentityOf(file);
        string decoy = CreateBytes("replacement.bin", content);
        File.Move(decoy, file, overwrite: true);   // same bytes, a different object now owns the path
        FileObjectIdentity second = IdentityOf(file);
        Assert.NotEqual(first.FileIdHex, second.FileIdHex);

        var outcome = await NewService().QuarantineAsync(file);

        Assert.Equal(QuarantineStatus.Quarantined, outcome.Status);
        Assert.Equal(second.FileIdHex, outcome.Item!.FileId);
        Assert.Equal(second, IdentityOf(outcome.Item.QuarantinePath));
    }

    [Fact]
    public async Task Quarantine_RejectsObjectReplacedSinceCandidateAnalysis()
    {
        string path = CreateFile("stale-candidate.tmp", "candidate A");
        FileObjectIdentity analyzed = IdentityOf(path);
        string replacement = CreateFile("replacement.tmp", "different B");
        File.Move(replacement, path, overwrite: true);
        FileObjectIdentity current = IdentityOf(path);
        Assert.False(analyzed.IsSameObject(current));

        var outcome = await NewService().QuarantineAsync(path, analyzed);

        Assert.Equal(QuarantineStatus.Failed, outcome.Status);
        Assert.Contains("对象已变化", outcome.Message);
        Assert.Equal("different B", await File.ReadAllTextAsync(path));
        Assert.Empty(await _quarantine.GetItemsAsync());
        Assert.Empty(await _files.GetFilesByDirectoryAsync(_root));
    }

    [Fact]
    public async Task Quarantine_RejectsSameSizeAndSameContentReplacementWithDifferentFileId()
    {
        byte[] content = Encoding.UTF8.GetBytes("same-content-replacement-" + Guid.NewGuid().ToString("N"));
        string path = CreateBytes("same-content-candidate.bin", content);
        FileObjectIdentity analyzed = IdentityOf(path);
        string replacement = CreateBytes("same-content-replacement.bin", content);
        File.Move(replacement, path, overwrite: true);
        FileObjectIdentity current = IdentityOf(path);

        Assert.Equal(new FileInfo(path).Length, content.Length);
        Assert.Equal(content, File.ReadAllBytes(path));
        Assert.False(analyzed.IsSameObject(current));
        Assert.NotEqual(analyzed.FileIdHex, current.FileIdHex);

        var outcome = await NewService().QuarantineAsync(path, analyzed);

        Assert.Equal(QuarantineStatus.Failed, outcome.Status);
        Assert.Contains("对象已变化", outcome.Message);
        Assert.True(File.Exists(path));
        Assert.Equal(content, File.ReadAllBytes(path));
        Assert.Empty(await _quarantine.GetItemsAsync());
    }

    [Fact]
    public async Task Quarantine_ConcurrentWriteDuringValidation_IsBlockedAndContentUnchanged()
    {
        byte[] content = Encoding.UTF8.GetBytes("write-" + Guid.NewGuid().ToString("N") + new string('x', 300000));
        string file = CreateBytes("written.bin", content);
        string before = Hash(file);
        var writers = new List<int>();
        var readers = new List<int>();

        var outcome = await NewService(probeHook: point =>
        {
            if (point != QuarantineService.ProbeQuarantineSourceLocked && point != QuarantineService.ProbeQuarantineBeforeRename) return;
            writers.Add(Attempt(() => File.WriteAllBytes(file, new byte[] { 1 })));
            writers.Add(Attempt(() => File.AppendAllText(file, "x")));
            writers.Add(Attempt(() => File.Open(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose()));
            readers.Add(Attempt(() => File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete).Dispose()));
        }).QuarantineAsync(file);

        Assert.Equal(new[] { 32, 32, 32, 32, 32, 32 }, writers);
        Assert.Equal(new[] { 0, 0 }, readers);
        Assert.Equal(QuarantineStatus.Quarantined, outcome.Status);
        Assert.Equal(before, Hash(outcome.Item!.QuarantinePath));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task Quarantine_SharingConflict_ExplicitStatus_NoRow_FileKept()
    {
        string file = CreateFile("busy.txt", "busy");
        string before = Hash(file);
        using var writer = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

        var outcome = await NewService().QuarantineAsync(file);

        Assert.Equal(QuarantineStatus.Failed, outcome.Status);
        Assert.Contains("共享冲突", outcome.Message);
        Assert.True(File.Exists(file));
        using (var check = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            Assert.Equal(before, Convert.ToHexString(SHA256.HashData(check)));
        Assert.Empty(await _quarantine.GetItemsAsync());
    }

    [Fact]
    public async Task Quarantine_ReaderSharingDelete_DoesNotBlock()
    {
        string file = CreateFile("read.txt", "read");
        using var reader = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        var outcome = await NewService().QuarantineAsync(file);

        Assert.Equal(QuarantineStatus.Quarantined, outcome.Status);
        Assert.False(File.Exists(file));
        Assert.True(File.Exists(outcome.Item!.QuarantinePath));
    }

    [Fact]
    public async Task Quarantine_PersistsVolumeAndObjectIdentity_RestartVerificationUsesIt()
    {
        string file = CreateFile("identity.txt", "identity");
        FileObjectIdentity before = IdentityOf(file);

        var outcome = await NewService().QuarantineAsync(file);
        var stored = await _quarantine.GetAsync(outcome.Item!.Id);

        Assert.Equal(before.VolumeSerialHex, stored!.VolumeSerial);
        Assert.Equal(before.FileIdHex, stored.FileId);
        Assert.Equal(before, IdentityOf(stored.QuarantinePath));

        await NewService().ReconcileAsync();
        var afterRestart = await _quarantine.GetAsync(stored.Id);
        Assert.Equal(QuarantineStatus.Quarantined, afterRestart!.Status);
        Assert.Equal(before.FileIdHex, afterRestart.FileId);
    }

    [Fact]
    public async Task Quarantine_TargetNameTakenBeforeRename_NothingOverwritten()
    {
        string file = CreateFile("occupied.txt", "occupied");

        var outcome = await NewService(fileSystem: new OccupiedTargetFileSystem()).QuarantineAsync(file);

        Assert.Equal(QuarantineStatus.Failed, outcome.Status);
        Assert.Contains("移动失败", outcome.Message);
        Assert.True(File.Exists(file));
        Assert.Equal("racer", File.ReadAllText(Path.Combine(Path.GetDirectoryName(outcome.Item!.QuarantinePath)!, Path.GetFileName(file))));
        var row = Assert.Single(await _quarantine.GetItemsAsync());
        Assert.Equal(QuarantineStatus.Failed, row.Status);
    }

    [Fact]
    public async Task UnsupportedFileSystem_NoStableObjectId_RejectsBeforeIntent()
    {
        string file = CreateFile("no-file-id.txt", "content");
        string before = Hash(file);

        var outcome = await NewService(fileSystem: new NoIdentityFileSystem()).QuarantineAsync(file);

        Assert.Equal(QuarantineStatus.Failed, outcome.Status);
        Assert.Contains("对象标识", outcome.Message);
        Assert.True(File.Exists(file));
        Assert.Equal(before, Hash(file));
        Assert.Empty(await _quarantine.GetItemsAsync());
        Assert.False(Directory.Exists(Path.Combine(_root, ".q")));   // nothing was created on the volume
    }

    [Fact]
    public async Task TargetDirectoryOnAnotherVolume_RejectedBeforeIntent()
    {
        string file = CreateFile("cross.txt", "cross");

        var outcome = await NewService(fileSystem: new OtherVolumeDirectoryFileSystem()).QuarantineAsync(file);

        Assert.Equal(QuarantineStatus.Failed, outcome.Status);
        Assert.Contains("不在源文件所在卷", outcome.Message);
        Assert.True(File.Exists(file));
        Assert.Empty(await _quarantine.GetItemsAsync());
    }

    [Fact]
    public async Task PathResolvesElsewhere_RejectedBeforeAnythingMoves()
    {
        string file = CreateFile("junction-like.txt", "junction");

        var outcome = await NewService(fileSystem: new RelocatedPathFileSystem()).QuarantineAsync(file);

        Assert.Equal(QuarantineStatus.Failed, outcome.Status);
        Assert.Contains("不一致", outcome.Message);
        Assert.True(File.Exists(file));
        Assert.Empty(await _quarantine.GetItemsAsync());
    }

    [Fact]
    public async Task DefaultHook_IsNoOp_LegacyFaultVariableHasNoEffect()
    {
        // 1R4 honoured this variable with Environment.Exit(81); the production service must not read it.
        Environment.SetEnvironmentVariable("SMARTFILEAI_QUARANTINE_FAULT", QuarantineService.FaultAfterQuarantineMove);
        try
        {
            string file = CreateFile("env.txt", "env");

            var quarantined = await NewService().QuarantineAsync(file);
            var restored = await NewService().RestoreAsync(quarantined.Item!.Id);

            Assert.Equal(QuarantineStatus.Quarantined, quarantined.Status);
            Assert.Equal(QuarantineStatus.Restored, restored.Status);
        }
        finally { Environment.SetEnvironmentVariable("SMARTFILEAI_QUARANTINE_FAULT", null); }
    }

    // ---------------------------------------------------------------- restore direction

    [Fact]
    public async Task Restore_HeldQuarantineObject_CannotBeReplacedOrWritten()
    {
        byte[] content = Encoding.UTF8.GetBytes("restore-" + Guid.NewGuid().ToString("N"));
        string file = CreateBytes("restore.bin", content);
        var item = (await NewService().QuarantineAsync(file)).Item!;
        string decoy = CreateBytes("quarantine-decoy.bin", content);
        var attempts = new List<int>();

        var outcome = await NewService(probeHook: point =>
        {
            if (point != QuarantineService.ProbeRestoreBeforeRename) return;
            attempts.Add(Attempt(() => File.Delete(item.QuarantinePath)));
            attempts.Add(Attempt(() => File.WriteAllBytes(item.QuarantinePath, new byte[] { 9 })));
            attempts.Add(Attempt(() => File.Move(decoy, item.QuarantinePath, overwrite: true)));
        }).RestoreAsync(item.Id);

        Assert.Equal(new[] { 32, 32, 5 }, attempts);
        Assert.Equal(QuarantineStatus.Restored, outcome.Status);
        Assert.Equal(content, File.ReadAllBytes(file));
        Assert.Equal(item.FileId, IdentityOf(file).FileIdHex);
        Assert.False(File.Exists(item.QuarantinePath));
        Assert.Equal(content, File.ReadAllBytes(decoy));
    }

    [Fact]
    public async Task Restore_SameContentDifferentObjectInQuarantine_DetectedByIdentity_NotRestored()
    {
        byte[] content = Encoding.UTF8.GetBytes("impostor-" + Guid.NewGuid().ToString("N"));
        string file = CreateBytes("impostor.bin", content);
        var item = (await NewService().QuarantineAsync(file)).Item!;
        File.Delete(item.QuarantinePath);
        File.WriteAllBytes(item.QuarantinePath, content);   // same bytes, a different object
        Assert.Equal(item.Sha256, Hash(item.QuarantinePath).ToLowerInvariant());
        Assert.NotEqual(item.FileId, IdentityOf(item.QuarantinePath).FileIdHex);

        var outcome = await NewService().RestoreAsync(item.Id);

        Assert.Equal(QuarantineStatus.NeedsReview, outcome.Status);
        Assert.Contains("对象标识", outcome.Message);
        Assert.True(File.Exists(item.QuarantinePath));
        Assert.Equal(content, File.ReadAllBytes(item.QuarantinePath));
        Assert.False(File.Exists(file));

        await NewService().ReconcileAsync();
        Assert.Equal(QuarantineStatus.NeedsReview, (await _quarantine.GetAsync(item.Id))!.Status);
    }

    [Fact]
    public async Task Restore_TargetAppearsDuringValidation_NothingOverwritten()
    {
        string file = CreateFile("racer.txt", "original");
        string originalHash = Hash(file);
        var item = (await NewService().QuarantineAsync(file)).Item!;

        var outcome = await NewService(probeHook: point =>
        {
            if (point == QuarantineService.ProbeRestoreBeforeRename) File.WriteAllText(file, "racer");
        }).RestoreAsync(item.Id);

        Assert.Equal(QuarantineStatus.Conflict, outcome.Status);
        Assert.Equal("racer", File.ReadAllText(file));
        Assert.Equal(originalHash, Hash(item.QuarantinePath));

        File.Delete(file);
        Assert.Equal(QuarantineStatus.Restored, (await NewService().RestoreAsync(item.Id)).Status);
        Assert.Equal("original", File.ReadAllText(file));
    }

    // ---------------------------------------------------------------- records that predate object identity

    [Fact]
    public async Task LegacyRecordWithoutIdentity_BindsAfterContentVerification_AndRestores()
    {
        string file = CreateFile("legacy.txt", "legacy");
        string hash = Hash(file);
        FileObjectIdentity original = IdentityOf(file);
        var item = (await NewService().QuarantineAsync(file)).Item!;
        ClearIdentity(item.Id);
        Assert.Null((await _quarantine.GetAsync(item.Id))!.FileId);

        await NewService().ReconcileAsync();
        var bound = await _quarantine.GetAsync(item.Id);

        Assert.Equal(QuarantineStatus.Quarantined, bound!.Status);
        Assert.Equal(original.VolumeSerialHex, bound.VolumeSerial);
        Assert.Equal(original.FileIdHex, bound.FileId);

        Assert.Equal(QuarantineStatus.Restored, (await NewService().RestoreAsync(item.Id)).Status);
        Assert.Equal(hash, Hash(file));
        Assert.Equal(original.FileIdHex, IdentityOf(file).FileIdHex);
    }

    [Fact]
    public async Task LegacyRecordWithoutIdentity_DirectRestore_BindsIdentityBeforeMoving()
    {
        string file = CreateFile("legacy-direct.txt", "legacy-direct");
        string hash = Hash(file);
        FileObjectIdentity original = IdentityOf(file);
        var item = (await NewService().QuarantineAsync(file)).Item!;
        ClearIdentity(item.Id);

        var outcome = await NewService().RestoreAsync(item.Id);

        Assert.Equal(QuarantineStatus.Restored, outcome.Status);
        Assert.Equal(hash, Hash(file));
        var stored = await _quarantine.GetAsync(item.Id);
        Assert.Equal(original.VolumeSerialHex, stored!.VolumeSerial);
        Assert.Equal(original.FileIdHex, stored.FileId);
    }

    [Fact]
    public async Task LegacyRecordWithoutIdentity_ContentMismatch_StaysForReview()
    {
        string file = CreateFile("legacy-bad.txt", "legacy-bad");
        var item = (await NewService().QuarantineAsync(file)).Item!;
        ClearIdentity(item.Id);
        File.WriteAllText(item.QuarantinePath, "tampered");

        await NewService().ReconcileAsync();
        Assert.Equal(QuarantineStatus.NeedsReview, (await _quarantine.GetAsync(item.Id))!.Status);

        var outcome = await NewService().RestoreAsync(item.Id);

        Assert.Equal(QuarantineStatus.NeedsReview, outcome.Status);
        Assert.True(File.Exists(item.QuarantinePath));
        Assert.Equal("tampered", File.ReadAllText(item.QuarantinePath));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task R4ShapedDatabase_UpgradedInPlace_LegacyQuarantineRowStillRestores()
    {
        string file = CreateFile("old-db.txt", "old-db");
        string hash = Hash(file);
        var item = (await NewService().QuarantineAsync(file)).Item!;
        string originalFileId = item.FileId!;
        string originalVolume = item.VolumeSerial!;
        _files.Dispose();
        _quarantine.Dispose();

        // Give the table its 1R4 shape: no identity columns, the row otherwise complete.
        ExecuteSql("ALTER TABLE QuarantineItems DROP COLUMN FileId;");
        ExecuteSql("ALTER TABLE QuarantineItems DROP COLUMN VolumeSerial;");
        Assert.DoesNotContain("FileId", ColumnNames());

        await using (var context = new SmartFileAIDbContext(_dbPath))
        {
            await context.InitializeDatabaseAsync();
            await context.InitializeDatabaseAsync();
            await context.InitializeDatabaseAsync();
        }
        Assert.Contains("VolumeSerial", ColumnNames());
        Assert.Contains("FileId", ColumnNames());

        using var files = new FileRepository(_dbPath);
        using var quarantine = new QuarantineRepository(_dbPath);
        Assert.Null((await quarantine.GetAsync(item.Id))!.FileId);
        var service = new QuarantineService(quarantine, files, new TestDirectoryProvider(_root));

        await service.ReconcileAsync();
        var bound = await quarantine.GetAsync(item.Id);
        Assert.Equal(QuarantineStatus.Quarantined, bound!.Status);
        Assert.Equal(originalFileId, bound.FileId);
        Assert.Equal(originalVolume, bound.VolumeSerial);

        Assert.Equal(QuarantineStatus.Restored, (await service.RestoreAsync(item.Id)).Status);
        Assert.Equal(hash, Hash(file));
    }
}
