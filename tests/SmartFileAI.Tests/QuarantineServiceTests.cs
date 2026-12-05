using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;
using SmartFileAI.Core.Quarantine;
using SmartFileAI.Database;
using SmartFileAI.FileOperations;
using SmartFileAI.FileOperations.Cleanup;
using SmartFileAI.FileOperations.Quarantine;
using SmartFileAI.Scanner;
using Xunit;

namespace SmartFileAI.Tests;

public sealed class QuarantineServiceTests : IDisposable
{
    private readonly string _root;
    private readonly string _dbPath;
    private readonly FileRepository _files;
    private readonly QuarantineRepository _quarantine;

    public QuarantineServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "SmartFileAI_QTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(Path.GetTempPath(), "SmartFileAI_QDb_" + Guid.NewGuid().ToString("N") + ".db");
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

    private string CreateFile(string name = "payload.txt", string content = "smartfileai-r4-payload")
    {
        string path = Path.Combine(_root, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static string Hash(string path)
        => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private QuarantineService NewService(Action<string>? faultHook = null, IQuarantineDirectoryProvider? directories = null)
        => new(_quarantine, _files, directories ?? new TestDirectoryProvider(_root), faultHook);

    private sealed class TestDirectoryProvider : IQuarantineDirectoryProvider
    {
        private readonly Func<string, string> _factory;
        public TestDirectoryProvider(string root) : this(_ => Path.Combine(root, ".q")) { }
        public TestDirectoryProvider(Func<string, string> factory) => _factory = factory;
        public string GetQuarantineRoot(string volumeRoot) => _factory(volumeRoot);
    }

    [Fact]
    public async Task Quarantine_Restart_Restore_RoundTrip()
    {
        string file = CreateFile("roundtrip.txt", "roundtrip-content");
        string before = Hash(file);
        await _files.BulkInsertOrUpdateAsync(new[]
        {
            new FileItem
            {
                Name = "roundtrip.txt", FullPath = file, ParentPath = _root, Size = 17,
                Extension = ".txt", CreatedTime = DateTime.UtcNow, ModifiedTime = DateTime.UtcNow,
                Attributes = FileAttributes.Normal
            }
        });

        var outcome = await NewService().QuarantineAsync(file);
        Assert.Equal(QuarantineStatus.Quarantined, outcome.Status);
        Assert.False(File.Exists(file));
        Assert.True(File.Exists(outcome.Item!.QuarantinePath));
        Assert.Equal(before, Hash(outcome.Item!.QuarantinePath));
        Assert.Empty(await _files.GetFilesByDirectoryAsync(_root));

        // Simulate restart: new service + startup reconciliation.
        var restarted = NewService();
        await restarted.ReconcileAsync();
        var items = await restarted.GetItemsAsync();
        Assert.Single(items);
        Assert.Equal(QuarantineStatus.Quarantined, items[0].Status);

        var restored = await restarted.RestoreAsync(items[0].Id);
        Assert.Equal(QuarantineStatus.Restored, restored.Status);
        Assert.True(File.Exists(file));
        Assert.False(File.Exists(items[0].QuarantinePath));
        Assert.Equal(before, Hash(file));
        Assert.Single(await _files.GetFilesByDirectoryAsync(_root));
    }

    [Fact]
    public async Task Quarantine_AfterIntentFault_RestartKeepsFileInPlace()
    {
        string file = CreateFile("intent.txt");
        string before = Hash(file);
        var service = NewService(point => throw new QuarantineFaultException(point));

        await Assert.ThrowsAsync<QuarantineFaultException>(() => service.QuarantineAsync(file));

        Assert.True(File.Exists(file));
        Assert.Equal(before, Hash(file));
        var restarted = NewService();
        await restarted.ReconcileAsync();
        var items = await restarted.GetItemsAsync();
        Assert.Single(items);
        Assert.Equal(QuarantineStatus.PendingQuarantine, items[0].Status);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task Quarantine_AfterMoveFault_RestartRecognizesQuarantined()
    {
        string file = CreateFile("moved.txt", "moved-content");
        string before = Hash(file);
        var service = NewService(point =>
        {
            if (point == QuarantineService.FaultAfterQuarantineMove) throw new QuarantineFaultException(point);
        });

        await Assert.ThrowsAsync<QuarantineFaultException>(() => service.QuarantineAsync(file));

        Assert.False(File.Exists(file));
        var restarted = NewService();
        await restarted.ReconcileAsync();
        var items = await restarted.GetItemsAsync();
        Assert.Single(items);
        Assert.Equal(QuarantineStatus.Quarantined, items[0].Status);
        Assert.True(File.Exists(items[0].QuarantinePath));
        Assert.Equal(before, Hash(items[0].QuarantinePath));

        var restored = await restarted.RestoreAsync(items[0].Id);
        Assert.Equal(QuarantineStatus.Restored, restored.Status);
        Assert.Equal(before, Hash(file));
    }

    [Fact]
    public async Task Restore_AfterIntentFault_RestartKeepsQuarantine()
    {
        string file = CreateFile("restore-intent.txt", "restore-intent");
        string before = Hash(file);
        var item = (await NewService().QuarantineAsync(file)).Item!;

        var faulty = NewService(point =>
        {
            if (point == QuarantineService.FaultAfterRestoreIntent) throw new QuarantineFaultException(point);
        });
        await Assert.ThrowsAsync<QuarantineFaultException>(() => faulty.RestoreAsync(item.Id));

        Assert.False(File.Exists(file));
        Assert.True(File.Exists(item.QuarantinePath));
        var restarted = NewService();
        await restarted.ReconcileAsync();
        var items = await restarted.GetItemsAsync();
        Assert.Single(items);
        Assert.Equal(QuarantineStatus.PendingRestore, items[0].Status);
        Assert.True(File.Exists(item.QuarantinePath));

        var restored = await restarted.RestoreAsync(items[0].Id);
        Assert.Equal(QuarantineStatus.Restored, restored.Status);
        Assert.Equal(before, Hash(file));
    }

    [Fact]
    public async Task Restore_AfterMoveFault_RestartRecognizesRestored()
    {
        string file = CreateFile("restore-moved.txt", "restore-moved");
        string before = Hash(file);
        var item = (await NewService().QuarantineAsync(file)).Item!;

        var faulty = NewService(point =>
        {
            if (point == QuarantineService.FaultAfterRestoreMove) throw new QuarantineFaultException(point);
        });
        await Assert.ThrowsAsync<QuarantineFaultException>(() => faulty.RestoreAsync(item.Id));

        Assert.True(File.Exists(file));
        Assert.False(File.Exists(item.QuarantinePath));
        var restarted = NewService();
        await restarted.ReconcileAsync();
        var reconciled = await _quarantine.GetAsync(item.Id);
        Assert.NotNull(reconciled);
        Assert.Equal(QuarantineStatus.Restored, reconciled!.Status);
        Assert.Equal(before, Hash(file));
    }

    [Fact]
    public async Task Restore_Conflict_KeepsBothFiles_ThenRetrySucceeds()
    {
        string file = CreateFile("conflict.txt", "quarantined-content");
        string quarantinedHash = Hash(file);
        var item = (await NewService().QuarantineAsync(file)).Item!;

        File.WriteAllText(file, "different-conflict-content");
        string conflictHash = Hash(file);
        Assert.NotEqual(quarantinedHash, conflictHash);

        var conflict = await NewService().RestoreAsync(item.Id);
        Assert.Equal(QuarantineStatus.Conflict, conflict.Status);
        Assert.True(File.Exists(file));
        Assert.True(File.Exists(item.QuarantinePath));
        Assert.Equal(conflictHash, Hash(file));
        Assert.Equal(quarantinedHash, Hash(item.QuarantinePath));

        File.Delete(file);
        var retry = await NewService().RestoreAsync(item.Id);
        Assert.Equal(QuarantineStatus.Restored, retry.Status);
        Assert.Equal(quarantinedHash, Hash(file));
    }

    [Fact]
    public async Task ConcurrentQuarantine_MovesOnlyOnce()
    {
        string file = CreateFile("concurrent.txt");
        var service = NewService();

        var outcomes = await Task.WhenAll(
            service.QuarantineAsync(file),
            service.QuarantineAsync(file));

        Assert.False(File.Exists(file));
        var items = await _quarantine.GetItemsAsync();
        Assert.Single(items);
        Assert.Equal(QuarantineStatus.Quarantined, items[0].Status);
        Assert.True(File.Exists(items[0].QuarantinePath));
        Assert.Contains(outcomes, o => o.Message.Contains("重复请求", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LockedFile_QuarantineFailsAndKeepsFile()
    {
        string file = CreateFile("locked.txt");
        using var hold = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var outcome = await NewService().QuarantineAsync(file);

        Assert.Equal(QuarantineStatus.Failed, outcome.Status);
        Assert.True(File.Exists(file));
        Assert.Empty(await _quarantine.GetItemsAsync());
    }

    [Fact]
    public async Task UnwritableQuarantineDirectory_RejectsAndKeepsFile()
    {
        string file = CreateFile("unwritable.txt");
        string blocker = Path.Combine(_root, "blocked");
        File.WriteAllText(blocker, "not a directory");
        var provider = new TestDirectoryProvider(_ => Path.Combine(blocker, ".q"));

        var outcome = await NewService(directories: provider).QuarantineAsync(file);

        Assert.Equal(QuarantineStatus.Failed, outcome.Status);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task CrossVolumeQuarantineDirectory_RejectsAndKeepsFile()
    {
        string file = CreateFile("cross-volume.txt");
        var provider = new TestDirectoryProvider(_ => @"Z:\quarantine");

        var outcome = await NewService(directories: provider).QuarantineAsync(file);

        Assert.Equal(QuarantineStatus.Failed, outcome.Status);
        Assert.Contains("不在源文件所在卷", outcome.Message);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task ReparsePath_QuarantineRejectsAndKeepsFile()
    {
        string target = Path.Combine(_root, "reparse-target");
        Directory.CreateDirectory(target);
        string file = Path.Combine(target, "reparse.txt");
        File.WriteAllText(file, "reparse");
        string link = Path.Combine(_root, "reparse-link");
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using (var process = Process.Start(psi))
        {
            process!.WaitForExit(5000);
            Assert.Equal(0, process.ExitCode);
        }

        try
        {
            string viaLink = Path.Combine(link, "reparse.txt");
            var outcome = await NewService().QuarantineAsync(viaLink);
            Assert.Equal(QuarantineStatus.Failed, outcome.Status);
            Assert.Contains("ReparsePoint", outcome.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(viaLink));
        }
        finally
        {
            try { Directory.Delete(link); } catch { }
        }
    }

    [Fact]
    public async Task LegacyDeleteService_DirectCall_IsRejected()
    {
        string file = CreateFile("legacy.txt");
        var legacy = new FileOperationService();

        var outcome = await legacy.DeleteWithDetailsAsync(file, FileOperationType.PermanentDelete);

        Assert.Equal(OperationResultType.PermissionDenied, outcome.Result);
        Assert.Contains("旧删除入口已停用", outcome.Message);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task Scanner_ExcludesQuarantineDirectory()
    {
        string normal = CreateFile("normal.txt");
        string quarantineDir = Path.Combine(_root, QuarantinePaths.DirectoryName);
        Directory.CreateDirectory(quarantineDir);
        string hidden = Path.Combine(quarantineDir, "hidden.txt");
        File.WriteAllText(hidden, "hidden");

        var scanner = new NormalScanner();
        var found = new List<string>();
        await foreach (var item in scanner.ScanDirectoryAsync(_root))
            found.Add(item.FullPath);

        Assert.Contains(found, p => string.Equals(p, normal, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(found, p => p.Contains(QuarantinePaths.DirectoryName, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CleanupAnalyzer_ExcludesQuarantine()
    {
        var analyzer = new RuleBasedCleanupAnalyzer();
        var item = new FileItem
        {
            Name = "hidden.txt",
            FullPath = Path.Combine(_root, QuarantinePaths.DirectoryName, "hidden.txt"),
            ParentPath = Path.Combine(_root, QuarantinePaths.DirectoryName),
            IsDirectory = false,
            Size = 1,
            Extension = ".txt",
            CreatedTime = DateTime.UtcNow,
            ModifiedTime = DateTime.UtcNow,
            Attributes = FileAttributes.Normal
        };

        Assert.Null(analyzer.Analyze(item, DateTime.UtcNow));
    }

    [Fact]
    public async Task OldDatabase_IsUpgradedWithoutLosingHistory()
    {
        string oldDb = Path.Combine(Path.GetTempPath(), "SmartFileAI_OldDb_" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            await using (var connection = new SqliteConnection($"Data Source={oldDb}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = @"
CREATE TABLE Files (Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT, FullPath TEXT, ParentPath TEXT,
  IsDirectory INTEGER, Size INTEGER, Extension TEXT, CreatedTime TEXT, ModifiedTime TEXT, Attributes INTEGER);
CREATE TABLE ScanHistories (Id INTEGER PRIMARY KEY AUTOINCREMENT, Drive TEXT, StartTime TEXT, EndTime TEXT,
  FileCount INTEGER, TotalSizeBytes INTEGER, IsCompleted INTEGER);
CREATE TABLE OperationLogs (Id INTEGER PRIMARY KEY AUTOINCREMENT, Path TEXT, Operation INTEGER,
  Result INTEGER, ErrorMessage TEXT, Time TEXT);
INSERT INTO Files (Name,FullPath,ParentPath,IsDirectory,Size,Extension,CreatedTime,ModifiedTime,Attributes)
VALUES ('old.txt','C:\\old\\old.txt','C:\\old',0,1,'.txt','2026-01-01','2026-01-01',0);
INSERT INTO OperationLogs (Path,Operation,Result,ErrorMessage,Time)
VALUES ('C:\\old\\old.txt',0,0,NULL,'2026-01-01');
INSERT INTO ScanHistories (Drive,StartTime,EndTime,FileCount,TotalSizeBytes,IsCompleted)
VALUES ('C:\\', '2026-01-01', '2026-01-01', 1, 1, 1);";
                await command.ExecuteNonQueryAsync();
            }

            await using (var context = new SmartFileAIDbContext(oldDb))
                await context.InitializeDatabaseAsync();

            await using (var connection = new SqliteConnection($"Data Source={oldDb}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT (SELECT COUNT(*) FROM Files), (SELECT COUNT(*) FROM OperationLogs), (SELECT COUNT(*) FROM ScanHistories), (SELECT COUNT(*) FROM QuarantineItems);";
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(1, reader.GetInt32(0));
                Assert.Equal(1, reader.GetInt32(1));
                Assert.Equal(1, reader.GetInt32(2));
                Assert.Equal(0, reader.GetInt32(3));
            }
        }
        finally
        {
            foreach (var p in new[] { oldDb, oldDb + "-wal", oldDb + "-shm" })
            {
                try { if (File.Exists(p)) File.Delete(p); } catch { }
            }
        }
    }
}