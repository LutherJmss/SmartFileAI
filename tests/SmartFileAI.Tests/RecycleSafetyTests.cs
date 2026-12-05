using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;
using SmartFileAI.FileOperations;
using SmartFileAI.FileOperations.Native;
using SmartFileAI.FileOperations.Recycle;
using Xunit;

namespace SmartFileAI.Tests;

public sealed class RecycleSafetyTests : IDisposable
{
    private readonly string _root;

    public RecycleSafetyTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "SmartFileAI_R2_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private string CreateFile(string name = "payload.txt", string content = "smartfileai-r2-payload")
    {
        string path = Path.Combine(_root, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static string Hash(string path)
        => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public void SubstAssessment_RejectsBeforeSideEffects()
    {
        string file = CreateFile();
        string before = Hash(file);
        int sideEffects = 0;

        var result = WindowsRecycleBinExecutor.Recycle(
            file,
            _ => RecycleTargetAssessment.Rejected(RecycleTargetKind.SubstMapping, "subst alias detected"),
            path =>
            {
                sideEffects++;
                File.Delete(path);
                return new RecycleExecutionResult(OperationResultType.Success, null, 0);
            });

        Assert.Equal(OperationResultType.RecycleUnsupported, result.Result);
        Assert.Equal(0, sideEffects);
        Assert.True(File.Exists(file));
        Assert.Equal(before, Hash(file));
    }

    [Fact]
    public void InspectionFailure_RejectsBeforeSideEffects()
    {
        string file = CreateFile();
        string before = Hash(file);
        int sideEffects = 0;

        var result = WindowsRecycleBinExecutor.Recycle(
            file,
            _ => RecycleTargetAssessment.Rejected(RecycleTargetKind.InspectionFailed, "QueryDosDevice failed"),
            path =>
            {
                sideEffects++;
                File.Delete(path);
                return new RecycleExecutionResult(OperationResultType.Success, null, 0);
            });

        Assert.Equal(OperationResultType.RecycleUnsupported, result.Result);
        Assert.Equal(0, sideEffects);
        Assert.True(File.Exists(file));
        Assert.Equal(before, Hash(file));
    }

    [Fact]
    public void SupportedAssessment_InvokesExecutorOnce()
    {
        string file = CreateFile();
        int sideEffects = 0;

        var result = WindowsRecycleBinExecutor.Recycle(
            file,
            _ => RecycleTargetAssessment.Supported(@"E:\", @"\Device\HarddiskVolumeX"),
            path =>
            {
                sideEffects++;
                return new RecycleExecutionResult(OperationResultType.Success, null, 0);
            });

        Assert.Equal(OperationResultType.Success, result.Result);
        Assert.Equal(1, sideEffects);
    }

    [Fact]
    public void ShellAbort_DoesNotReportSuccess()
    {
        var result = WindowsRecycleBinExecutor.EvaluateCompletion(
            aborted: true, abortHr: 0, performHr: 0,
            preDeleteCalled: true, preDeleteSawRecycleFlag: true, preDeleteAborted: false,
            postDeleteCalled: false, postDeleteHr: 0, newlyCreatedPresent: false);

        Assert.NotEqual(OperationResultType.Success, result.Result);
        Assert.Equal(OperationResultType.Failed, result.Result);
    }

    [Fact]
    public void PerItemFailure_DoesNotReportSuccess()
    {
        var result = WindowsRecycleBinExecutor.EvaluateCompletion(
            aborted: false, abortHr: 0, performHr: 0,
            preDeleteCalled: true, preDeleteSawRecycleFlag: true, preDeleteAborted: false,
            postDeleteCalled: true, postDeleteHr: unchecked((int)0x80070005), newlyCreatedPresent: false);

        Assert.Equal(OperationResultType.Failed, result.Result);
    }

    [Fact]
    public void MissingPostDeleteCallback_ReturnsOutcomeUnknown()
    {
        var result = WindowsRecycleBinExecutor.EvaluateCompletion(
            aborted: false, abortHr: 0, performHr: 0,
            preDeleteCalled: true, preDeleteSawRecycleFlag: true, preDeleteAborted: false,
            postDeleteCalled: false, postDeleteHr: 0, newlyCreatedPresent: false);

        Assert.Equal(OperationResultType.RecycleOutcomeUnknown, result.Result);
    }

    [Fact]
    public void MissingNewlyCreatedItem_ReturnsOutcomeUnknown()
    {
        var result = WindowsRecycleBinExecutor.EvaluateCompletion(
            aborted: false, abortHr: 0, performHr: 0,
            preDeleteCalled: true, preDeleteSawRecycleFlag: true, preDeleteAborted: false,
            postDeleteCalled: true, postDeleteHr: 0, newlyCreatedPresent: false);

        Assert.Equal(OperationResultType.RecycleOutcomeUnknown, result.Result);
    }

    [Fact]
    public void VerifiedNewlyCreatedItem_ReturnsSuccess()
    {
        var result = WindowsRecycleBinExecutor.EvaluateCompletion(
            aborted: false, abortHr: 0, performHr: 0,
            preDeleteCalled: true, preDeleteSawRecycleFlag: true, preDeleteAborted: false,
            postDeleteCalled: true, postDeleteHr: 0, newlyCreatedPresent: true);

        Assert.Equal(OperationResultType.Success, result.Result);
    }

    [Fact]
    public void PreDeleteWithoutRecycleFlag_ReturnsUnsupported()
    {
        var result = WindowsRecycleBinExecutor.EvaluateCompletion(
            aborted: true, abortHr: 0, performHr: unchecked((int)0x80004004),
            preDeleteCalled: true, preDeleteSawRecycleFlag: false, preDeleteAborted: true,
            postDeleteCalled: false, postDeleteHr: 0, newlyCreatedPresent: false);

        Assert.Equal(OperationResultType.RecycleUnsupported, result.Result);
        Assert.Contains("删除前中止", result.ErrorMessage);
    }

    [Fact]
    public void PreDeleteWithRecycleFlag_AllowsSuccess()
    {
        var result = WindowsRecycleBinExecutor.EvaluateCompletion(
            aborted: false, abortHr: 0, performHr: 0,
            preDeleteCalled: true, preDeleteSawRecycleFlag: true, preDeleteAborted: false,
            postDeleteCalled: true, postDeleteHr: 0, newlyCreatedPresent: true);

        Assert.Equal(OperationResultType.Success, result.Result);
    }

    [Fact]
    public void MissingPreDeleteCallback_DoesNotReportSuccess()
    {
        var result = WindowsRecycleBinExecutor.EvaluateCompletion(
            aborted: false, abortHr: 0, performHr: 0,
            preDeleteCalled: false, preDeleteSawRecycleFlag: false, preDeleteAborted: false,
            postDeleteCalled: true, postDeleteHr: 0, newlyCreatedPresent: true);

        Assert.Equal(OperationResultType.RecycleOutcomeUnknown, result.Result);
    }

    [Fact]
    public void Sink_PreDeleteWithoutRecycleFlag_Aborts()
    {
        var sink = new RecycleProgressSink();
        int hr = sink.PreDeleteItem(0, IntPtr.Zero);

        Assert.Equal(unchecked((int)0x80004004), hr);
        Assert.True(sink.PreDeleteCalled);
        Assert.False(sink.PreDeleteSawRecycleFlag);
        Assert.True(sink.PreDeleteAborted);
    }

    [Fact]
    public void Sink_PreDeleteWithRecycleFlag_Allows()
    {
        var sink = new RecycleProgressSink();
        int hr = sink.PreDeleteItem(0x80, IntPtr.Zero);

        Assert.Equal(0, hr);
        Assert.True(sink.PreDeleteCalled);
        Assert.True(sink.PreDeleteSawRecycleFlag);
        Assert.False(sink.PreDeleteAborted);
    }

    [Fact]
    public void Sink_RecordsNewItemPresence()
    {
        var sink = new RecycleProgressSink();
        sink.PostDeleteItem(0, IntPtr.Zero, 0, new IntPtr(1));
        Assert.True(sink.PostDeleteCalled);
        Assert.True(sink.NewlyCreatedPresent);
        Assert.Equal(0, sink.PostDeleteHr);
    }

    [Fact]
    public async Task Service_RecycleUnsupported_KeepsFileAndIndex()
    {
        string file = CreateFile("keep.txt");
        string before = Hash(file);
        var repo = new SpyRepository();
        repo.Files.Add(new FileItem
        {
            Name = "keep.txt", FullPath = file, ParentPath = _root, Size = 1, Extension = ".txt",
            CreatedTime = DateTime.UtcNow, ModifiedTime = DateTime.UtcNow, Attributes = FileAttributes.Normal
        });
        var executor = new FakeRecycleExecutor
        {
            OnRecycle = _ => new RecycleExecutionResult(OperationResultType.RecycleUnsupported, "subst alias detected", 0)
        };
        var service = new FileOperationService(repo, executor, allowDestructiveOperations: true);

        var outcome = await service.DeleteWithDetailsAsync(file, FileOperationType.RecycleDelete);

        Assert.Equal(OperationResultType.RecycleUnsupported, outcome.Result);
        Assert.Contains("subst", outcome.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(file));
        Assert.Equal(before, Hash(file));
        Assert.Single(repo.Files.Where(f => f.FullPath == file));
        var log = Assert.Single(repo.Logs);
        Assert.Equal(OperationResultType.RecycleUnsupported, log.Result);
    }

    [Fact]
    public async Task Service_RecycleOutcomeUnknown_DoesNotReportSuccess()
    {
        string file = CreateFile("unknown.txt");
        var repo = new SpyRepository();
        repo.Files.Add(new FileItem
        {
            Name = "unknown.txt", FullPath = file, ParentPath = _root, Size = 1, Extension = ".txt",
            CreatedTime = DateTime.UtcNow, ModifiedTime = DateTime.UtcNow, Attributes = FileAttributes.Normal
        });
        var executor = new FakeRecycleExecutor
        {
            OnRecycle = path =>
            {
                File.Delete(path); // Shell may have deleted the item without placing it in the bin.
                return new RecycleExecutionResult(OperationResultType.RecycleOutcomeUnknown, "no recycled item returned", 0);
            }
        };
        var service = new FileOperationService(repo, executor, allowDestructiveOperations: true);

        var outcome = await service.DeleteWithDetailsAsync(file, FileOperationType.RecycleDelete);

        Assert.Equal(OperationResultType.RecycleOutcomeUnknown, outcome.Result);
        Assert.NotEqual(OperationResultType.Success, outcome.Result);
        var log = Assert.Single(repo.Logs);
        Assert.Equal(OperationResultType.RecycleOutcomeUnknown, log.Result);
    }

    [Fact]
    public async Task Service_RecycleDelete_UsesExecutorOnce()
    {
        string file = CreateFile("recycle.txt");
        var repo = new SpyRepository();
        var executor = new FakeRecycleExecutor
        {
            OnRecycle = path =>
            {
                File.Delete(path);
                return new RecycleExecutionResult(OperationResultType.Success, null, 0);
            }
        };
        var service = new FileOperationService(repo, executor, allowDestructiveOperations: true);

        var outcome = await service.DeleteWithDetailsAsync(file, FileOperationType.RecycleDelete);

        Assert.Equal(OperationResultType.Success, outcome.Result);
        Assert.Equal(1, executor.Calls);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task Service_PermanentDelete_DoesNotUseRecycleExecutor()
    {
        string file = CreateFile("permanent.txt");
        var executor = new FakeRecycleExecutor();
        var service = new FileOperationService(null, executor, allowDestructiveOperations: true);

        var outcome = await service.DeleteWithDetailsAsync(file, FileOperationType.PermanentDelete);

        Assert.Equal(OperationResultType.Success, outcome.Result);
        Assert.Equal(0, executor.Calls);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void RealTempFile_OnFixedVolume_IsSupportedByPreflight()
    {
        string file = CreateFile("preflight.txt");
        var assessment = RecycleTargetPreflight.Assess(file);
        Assert.True(assessment.IsSupported, assessment.Reason);
    }

    [Fact]
    public void FileExceedsCapacity_RejectsBeforeSideEffects()
    {
        string file = Path.Combine(_root, "big.bin");
        File.WriteAllBytes(file, new byte[2 * 1024 * 1024]);
        string before = Hash(file);

        var assessment = RecycleTargetPreflight.Assess(file,
            _ => RecycleBinPolicy.Known(nukeOnDelete: false, maxCapacityBytes: 1024 * 1024, reason: "test policy"));

        Assert.False(assessment.IsSupported);
        Assert.Equal(RecycleTargetKind.FileExceedsCapacity, assessment.Kind);
        Assert.Contains("超过该卷回收站容量", assessment.Reason);
        Assert.True(File.Exists(file));
        Assert.Equal(before, Hash(file));
    }

    [Fact]
    public void RecycleBinDisabled_RejectsBeforeSideEffects()
    {
        string file = CreateFile("disabled.txt");

        var assessment = RecycleTargetPreflight.Assess(file,
            _ => RecycleBinPolicy.Known(nukeOnDelete: true, maxCapacityBytes: 100L * 1024 * 1024, reason: "test policy"));

        Assert.False(assessment.IsSupported);
        Assert.Equal(RecycleTargetKind.RecycleBinDisabled, assessment.Kind);
        Assert.Contains("禁用", assessment.Reason);
    }

    [Fact]
    public void UnknownCapacityPolicy_RejectsBeforeSideEffects()
    {
        string file = CreateFile("unknown-policy.txt");

        var assessment = RecycleTargetPreflight.Assess(file,
            _ => RecycleBinPolicy.Unknown("MaxCapacity missing"));

        Assert.False(assessment.IsSupported);
        Assert.Equal(RecycleTargetKind.PolicyUnknown, assessment.Kind);
        Assert.Contains("无法确认", assessment.Reason);
    }

    [Fact]
    public void FileWithinCapacity_PassesFilePreflight()
    {
        string file = CreateFile("small.txt");

        var assessment = RecycleTargetPreflight.Assess(file,
            _ => RecycleBinPolicy.Known(nukeOnDelete: false, maxCapacityBytes: 10L * 1024 * 1024, reason: "test policy"));

        Assert.True(assessment.IsSupported, assessment.Reason);
    }

    [Fact]
    public void RealSubstMapping_IsRejectedByPreflight()
    {
        string? preferred = "RSTUVWXYZ".Select(c => c.ToString()).FirstOrDefault(letter =>
            !DriveInfo.GetDrives().Any(d => d.Name.StartsWith(letter + ":", StringComparison.OrdinalIgnoreCase)));
        Assert.False(string.IsNullOrEmpty(preferred), "No free drive letter is available for the subst regression test.");

        string drive = preferred! + ":";
        string probe = Path.Combine(_root, "subst-probe.txt");
        File.WriteAllText(probe, "subst-probe");
        bool mapped = false;
        try
        {
            var psi = new ProcessStartInfo("subst.exe", $"{drive} \"{_root}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            process!.WaitForExit(5000);
            mapped = process.ExitCode == 0 && Directory.Exists(drive + "\\");

            Assert.True(mapped, "subst.exe did not create the test mapping.");
            var assessment = RecycleTargetPreflight.Assess(Path.Combine(drive + "\\", "subst-probe.txt"));
            Assert.False(assessment.IsSupported);
            Assert.Equal(RecycleTargetKind.SubstMapping, assessment.Kind);
        }
        finally
        {
            if (mapped)
            {
                var undo = new ProcessStartInfo("subst.exe", $"{drive} /d")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var process = Process.Start(undo);
                process!.WaitForExit(5000);
            }
        }
    }

    private sealed class FakeRecycleExecutor : IRecycleExecutor
    {
        public int Calls { get; private set; }
        public Func<string, RecycleExecutionResult> OnRecycle { get; set; }
            = _ => new RecycleExecutionResult(OperationResultType.Failed, "not configured", 0);

        public RecycleExecutionResult Recycle(string fullPath)
        {
            Calls++;
            return OnRecycle(fullPath);
        }
    }

    private sealed class SpyRepository : IFileRepository
    {
        public List<FileItem> Files { get; } = new();
        public List<OperationLog> Logs { get; } = new();

        public Task BulkInsertOrUpdateAsync(IEnumerable<FileItem> items, CancellationToken cancellationToken = default)
        {
            Files.AddRange(items);
            return Task.CompletedTask;
        }

        public Task<IEnumerable<FileItem>> SearchFilesAsync(string keyword, string? extension = null, int limit = 500)
            => Task.FromResult<IEnumerable<FileItem>>(Array.Empty<FileItem>());

        public Task<IEnumerable<FileItem>> GetFilesByDirectoryAsync(string directoryPath)
            => Task.FromResult<IEnumerable<FileItem>>(Files.Where(f => f.ParentPath == directoryPath));

        public Task<int> RecordScanStartAsync(string drive) => Task.FromResult(1);

        public Task CompleteScanAsync(int historyId, long scannedFiles, long totalBytes) => Task.CompletedTask;

        public Task DeleteFileRecordAsync(string fullPath)
        {
            Files.RemoveAll(f => string.Equals(f.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));
            return Task.CompletedTask;
        }

        public Task LogOperationAsync(OperationLog log)
        {
            Logs.Add(log);
            return Task.CompletedTask;
        }
    }
}