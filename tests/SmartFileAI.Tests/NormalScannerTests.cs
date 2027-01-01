using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Scanner;
using SmartFileAI.FileOperations.Safety;
using System.Collections;
using System.Security;
using Xunit;

namespace SmartFileAI.Tests;

public sealed class NormalScannerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SmartFileAI_ScannerTests_" + Guid.NewGuid().ToString("N"));
    private readonly NormalScanner _scanner = new();

    public NormalScannerTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task ScanDirectoryAsync_ShouldEnumerateFilesAndDirectories()
    {
        string sub = Path.Combine(_root, "Sub");
        Directory.CreateDirectory(sub);
        await File.WriteAllTextAsync(Path.Combine(_root, "root.txt"), "root");
        await File.WriteAllTextAsync(Path.Combine(sub, "child.log"), "child");
        var result = new List<FileItem>();
        await foreach (var item in _scanner.ScanDirectoryAsync(_root)) result.Add(item);
        Assert.Contains(result, x => x.IsDirectory && x.Name == "Sub");
        Assert.Contains(result, x => !x.IsDirectory && x.Name == "root.txt");
        Assert.Contains(result, x => !x.IsDirectory && x.Name == "child.log");
    }

    [Fact]
    public async Task ScanDirectoryAsync_Cancel_ShouldThrowOperationCanceled()
    {
        for (int i = 0; i < 50; i++) await File.WriteAllTextAsync(Path.Combine(_root, $"{i}.txt"), "x");
        using var cts = new CancellationTokenSource();
        int count = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in _scanner.ScanDirectoryAsync(_root, cancellationToken: cts.Token))
            {
                if (++count == 5) cts.Cancel();
            }
        });
    }

    [Fact]
    public async Task ScanDirectoryAsync_ShouldReportFinalProgress()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "payload.bin"), new string('A', 1024));
        var reports = new List<ScanProgressReport>();
        var progress = new InlineProgress<ScanProgressReport>(reports.Add);
        await foreach (var _ in _scanner.ScanDirectoryAsync(_root, progress)) { }
        Assert.NotEmpty(reports);
        Assert.True(reports[^1].ScannedFilesCount >= 1);
        Assert.True(reports[^1].TotalScannedSizeBytes >= 1024);
    }

    [Theory]
    [InlineData(@"C:\", @"C:\")]
    [InlineData(@"D:\", @"D:\")]
    [InlineData("c:/", @"c:\")]
    [InlineData(@"C:\Data\Folder\", @"C:\Data\Folder")]
    [InlineData(@"C:\Data\Folder\\\", @"C:\Data\Folder")]
    [InlineData(@"C:\Data\Folder\..\", @"C:\Data")]
    public void WindowsDirectoryNormalization_PreservesRootAndDirectorySemantics(string input, string expected)
    {
        RequireWindows();
        string actual = NormalScanner.NormalizeDirectoryPath(input);
        Assert.Equal(expected, actual, ignoreCase: true);
        Assert.True(Path.IsPathFullyQualified(actual));
    }

    [Fact]
    public void NativeRootAndRepeatedTrailingSeparators_AreNormalizedWithoutLosingRoot()
    {
        string root = Path.GetPathRoot(_root)!;
        Assert.Equal(root, NormalScanner.NormalizeDirectoryPath(root));
        Assert.Equal(_root, NormalScanner.NormalizeDirectoryPath(_root + new string(Path.DirectorySeparatorChar, 3)));
        Assert.Equal(_root, NormalScanner.NormalizeDirectoryPath(Path.Combine(_root, "child", "..")));
    }

    [Fact]
    public void WindowsDriveRelativePath_UsesFrameworkResolutionRatherThanBecomingDriveRoot()
    {
        RequireWindows();
        Assert.False(Path.IsPathFullyQualified("C:"));
        Assert.True(Path.IsPathFullyQualified(@"C:\"));
        string frameworkResolved = Path.GetFullPath("C:");
        Assert.Equal(Path.TrimEndingDirectorySeparator(frameworkResolved), NormalScanner.NormalizeDirectoryPath("C:"), ignoreCase: true);
        Assert.Equal(@"C:\", NormalScanner.NormalizeDirectoryPath(@"C:\"));
        // No global current-directory mutation; the OS's per-drive resolution must be retained.
    }

    [Theory]
    [InlineData(@"C:\", DeletionRejectionReason.DriveRootDirectory)]
    [InlineData(@"\\server\share\", DeletionRejectionReason.UncPath)]
    [InlineData(@"\\?\C:\", DeletionRejectionReason.ExtendedDevicePath)]
    public void WindowsNormalizedPaths_DoNotBypassExistingDeletionProtection(string path, DeletionRejectionReason expected)
    {
        RequireWindows();
        string normalized = NormalScanner.NormalizeDirectoryPath(path);
        Assert.True(Path.IsPathFullyQualified(normalized));
        var policy = DeletionSafetyPolicy.Evaluate(normalized);
        Assert.False(policy.IsPermitted);
        Assert.Equal(expected, policy.Reason);
    }

    [Fact]
    public async Task WindowsRoot_IsPassedIntactToBoundedEnumerationProviders()
    {
        RequireWindows();
        string root = Path.GetPathRoot(Environment.SystemDirectory)!;
        var directoryInputs = new List<string>(); var fileInputs = new List<string>();
        var scanner = CreateScanner(dir => { directoryInputs.Add(dir.FullName); return Array.Empty<DirectoryInfo>(); },
            dir => { fileInputs.Add(dir.FullName); return Array.Empty<FileInfo>(); });
        var results = new List<FileItem>();
        await foreach (var item in scanner.ScanDirectoryAsync(root)) results.Add(item);
        Assert.Equal(root, Assert.Single(directoryInputs), ignoreCase: true);
        Assert.Equal(root, Assert.Single(fileInputs), ignoreCase: true);
        Assert.Empty(results); // Providers deliberately enumerate nothing; no real drive traversal.
    }

    [Fact]
    public async Task OrdinaryScopeWithTrailingSeparators_DoesNotScanSiblingDirectory()
    {
        string inside = Path.Combine(_root, "Docs"); string outside = Path.Combine(_root, "DocsBackup");
        Directory.CreateDirectory(inside); Directory.CreateDirectory(outside);
        string wanted = Path.Combine(inside, "inside.txt"); string excluded = Path.Combine(outside, "outside.txt");
        await File.WriteAllTextAsync(wanted, "inside"); await File.WriteAllTextAsync(excluded, "outside");
        var results = new List<FileItem>();
        await foreach (var item in _scanner.ScanDirectoryAsync(inside + new string(Path.DirectorySeparatorChar, 3))) results.Add(item);
        Assert.Equal(wanted, Assert.Single(results).FullPath);
        Assert.Equal(inside, results[0].ParentPath);
        Assert.DoesNotContain(results, item => item.FullPath == excluded);
        Assert.Equal("outside", await File.ReadAllTextAsync(excluded));
    }

    [Theory]
    [InlineData(true, "GetEnumerator")]
    [InlineData(true, "MoveNext")]
    [InlineData(true, "Current")]
    [InlineData(true, "Dispose")]
    [InlineData(false, "GetEnumerator")]
    [InlineData(false, "MoveNext")]
    [InlineData(false, "Current")]
    [InlineData(false, "Dispose")]
    public async Task IteratorFailures_AreReportedIncompleteWhileIndependentContentIsScanned(bool directoryStream, string stage)
    {
        string child = Path.Combine(_root, "child"); Directory.CreateDirectory(child);
        string rootFile = Path.Combine(_root, "root.txt"); string childFile = Path.Combine(child, "child.txt");
        await File.WriteAllTextAsync(rootFile, "root"); await File.WriteAllTextAsync(childFile, "child");
        var failure = new IOException("deterministic iterator " + stage);
        var directories = new FailingEnumerable<DirectoryInfo>(new DirectoryInfo(child), stage, failure);
        var files = new FailingEnumerable<FileInfo>(new FileInfo(rootFile), stage, failure);
        var scanner = CreateScanner(
            dir => directoryStream && dir.FullName == _root ? directories : dir.EnumerateDirectories(),
            dir => !directoryStream && dir.FullName == _root ? files : dir.EnumerateFiles());
        var reports = new List<ScanProgressReport>(); var results = new List<FileItem>();
        var error = await Assert.ThrowsAsync<IncompleteScanException>(() => CollectAsync(scanner, results, reports));
        Assert.Contains("扫描不完整", error.Message);
        Assert.Same(failure, error.InnerException);
        Assert.Equal(1, error.ReadErrorCount);
        Assert.Equal(results.Count, error.ScannedItemsCount);
        Assert.Equal(results.LongCount(item => !item.IsDirectory), error.ScannedFilesCount);
        Assert.Equal(results.LongCount(item => item.IsDirectory) + 1, error.ScannedDirectoriesCount);
        Assert.Contains(results, item => item.FullPath == (directoryStream ? rootFile : childFile));
        Assert.Equal(stage == "GetEnumerator" ? 0 : 1, directoryStream ? directories.DisposeCalls : files.DisposeCalls);
        Assert.Contains(reports, report => report.WarningMessage?.Contains(failure.Message, StringComparison.Ordinal) == true);
        Assert.Contains("扫描不完整", reports[^1].WarningMessage!);
        Assert.Equal(results.LongCount(item => !item.IsDirectory), reports[^1].ScannedFilesCount);
        Assert.Equal(results.Where(item => !item.IsDirectory).Sum(item => item.Size), reports[^1].TotalScannedSizeBytes);
        Assert.Equal("root", await File.ReadAllTextAsync(rootFile));
        Assert.Equal("child", await File.ReadAllTextAsync(childFile));
    }

    [Theory]
    [InlineData("AccessDenied")]
    [InlineData("DirectoryMissing")]
    [InlineData("IO")]
    [InlineData("Security")]
    [InlineData("LongPath")]
    public async Task RecoverableFailureKinds_PreservePartialResultsAndOriginalFailure(string kind)
    {
        string path = Path.Combine(_root, "first.txt"); await File.WriteAllTextAsync(path, "payload");
        Exception failure = kind switch
        {
            "AccessDenied" => new UnauthorizedAccessException("test access denied"),
            "DirectoryMissing" => new DirectoryNotFoundException("test directory disappeared"),
            "Security" => new SecurityException("test security rejection"),
            "LongPath" => new PathTooLongException("test path too long"),
            _ => new IOException("test IO error")
        };
        var stream = new FailingEnumerable<FileInfo>(new FileInfo(path), "MoveNext", failure);
        var scanner = CreateScanner(files: _ => stream);
        var reports = new List<ScanProgressReport>(); var results = new List<FileItem>();
        var error = await Assert.ThrowsAsync<IncompleteScanException>(() => CollectAsync(scanner, results, reports));
        Assert.Same(failure, error.InnerException);
        Assert.Equal(path, Assert.Single(results).FullPath);
        Assert.Contains(reports, report => report.WarningMessage?.Contains(failure.GetType().Name, StringComparison.Ordinal) == true);
        Assert.Contains("扫描不完整", reports[^1].WarningMessage!);
        Assert.Equal(1, stream.DisposeCalls);
    }

    [Fact]
    public async Task DirectoryEnumerationFactoryAccessDenied_StillScansReadableRootFiles()
    {
        string path = Path.Combine(_root, "readable.txt"); await File.WriteAllTextAsync(path, "payload");
        var scanner = CreateScanner(directories: _ => throw new UnauthorizedAccessException("test factory denied"));
        var reports = new List<ScanProgressReport>(); var results = new List<FileItem>();
        var error = await Assert.ThrowsAsync<IncompleteScanException>(() => CollectAsync(scanner, results, reports));
        Assert.IsType<UnauthorizedAccessException>(error.InnerException);
        Assert.Equal(path, Assert.Single(results).FullPath);
        Assert.Contains("扫描不完整", reports[^1].WarningMessage!);
    }

    [Fact]
    public async Task ActualUnreadableBranch_ReportsAccessFailureAndScansReadableSibling()
    {
        if (!OperatingSystem.IsWindows()) return;

        string denied = Path.Combine(_root, "denied");
        string readable = Path.Combine(_root, "readable");
        Directory.CreateDirectory(denied);
        Directory.CreateDirectory(readable);
        string deniedFile = Path.Combine(denied, "blocked.txt");
        string readableFile = Path.Combine(readable, "visible.txt");
        await File.WriteAllTextAsync(deniedFile, "blocked");
        await File.WriteAllTextAsync(readableFile, "visible");

        var security = new DirectoryInfo(denied).GetAccessControl();
        var currentUser = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var denyRule = new System.Security.AccessControl.FileSystemAccessRule(currentUser,
            System.Security.AccessControl.FileSystemRights.ReadAndExecute,
            System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
            System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Deny);
        security.AddAccessRule(denyRule);
        new DirectoryInfo(denied).SetAccessControl(security);
        try
        {
            try
            {
                _ = Directory.EnumerateFileSystemEntries(denied).ToArray();
                Assert.Fail("The process must receive an actual access-denied error before scanning.");
            }
            catch (UnauthorizedAccessException) { }

            var reports = new List<ScanProgressReport>();
            var results = new List<FileItem>();
            var error = await Assert.ThrowsAsync<IncompleteScanException>(() => CollectAsync(_scanner, results, reports));
            Assert.True(error.ReadErrorCount >= 1);
            Assert.Contains(results, item => item.FullPath == readableFile);
            Assert.DoesNotContain(results, item => item.FullPath == deniedFile);
        }
        finally
        {
            security.RemoveAccessRuleSpecific(denyRule);
            new DirectoryInfo(denied).SetAccessControl(security);
        }
    }

    [Fact]
    public async Task SingleSubdirectoryAttributeFailure_SkipsUnknownBranchAndContinuesOtherBranches()
    {
        string denied = Path.Combine(_root, "denied"); string good = Path.Combine(_root, "good");
        Directory.CreateDirectory(denied); Directory.CreateDirectory(good);
        string deniedFile = Path.Combine(denied, "keep.txt"); string goodFile = Path.Combine(good, "good.txt");
        await File.WriteAllTextAsync(deniedFile, "keep"); await File.WriteAllTextAsync(goodFile, "good");
        var traversed = new List<string>();
        var scanner = CreateScanner(directories: dir =>
        {
            traversed.Add(dir.FullName);
            return dir.FullName == _root ? new[] { new DirectoryInfo(denied), new DirectoryInfo(good) } : dir.EnumerateDirectories();
        }, attributes: entry => entry.FullName == denied ? throw new UnauthorizedAccessException("test attributes denied") : entry.Attributes);
        var reports = new List<ScanProgressReport>(); var results = new List<FileItem>();
        await Assert.ThrowsAsync<IncompleteScanException>(() => CollectAsync(scanner, results, reports));
        Assert.Contains(results, item => item.FullPath == goodFile);
        Assert.DoesNotContain(results, item => item.FullPath == denied || item.FullPath == deniedFile);
        Assert.DoesNotContain(denied, traversed);
        Assert.Contains(reports, report => report.CurrentDirectory == denied && report.WarningMessage != null);
        Assert.Contains("扫描不完整", reports[^1].WarningMessage!);
        Assert.Equal("keep", await File.ReadAllTextAsync(deniedFile));
    }

    [Fact]
    public async Task SingleFileAttributeFailure_DoesNotPreventLaterFilesOrInflateCounters()
    {
        string bad = Path.Combine(_root, "bad.txt"); string good = Path.Combine(_root, "good.txt");
        await File.WriteAllTextAsync(bad, "bad"); await File.WriteAllTextAsync(good, "good");
        var scanner = CreateScanner(files: _ => new[] { new FileInfo(bad), new FileInfo(good) },
            attributes: entry => entry.FullName == bad ? throw new IOException("test file attributes") : entry.Attributes);
        var reports = new List<ScanProgressReport>(); var results = new List<FileItem>();
        await Assert.ThrowsAsync<IncompleteScanException>(() => CollectAsync(scanner, results, reports));
        Assert.Equal(good, Assert.Single(results).FullPath);
        Assert.Equal(1, reports[^1].ScannedFilesCount); Assert.Equal(4, reports[^1].TotalScannedSizeBytes);
        Assert.Contains("扫描不完整", reports[^1].WarningMessage!);
    }

    [Fact]
    public async Task PreCanceledScan_DoesNotInvokeEnumerationProviders()
    {
        int calls = 0;
        var scanner = CreateScanner(directories: _ => { calls++; return Array.Empty<DirectoryInfo>(); });
        using var cts = new CancellationTokenSource(); cts.Cancel();
        var reports = new List<ScanProgressReport>(); var results = new List<FileItem>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CollectAsync(scanner, results, reports, cts.Token));
        Assert.Equal(0, calls); Assert.Empty(results); Assert.Empty(reports);
    }

    [Fact]
    public async Task IteratorOperationCanceledException_IsNeverConvertedIntoIncompleteIOException()
    {
        string path = Path.Combine(_root, "first.txt"); await File.WriteAllTextAsync(path, "first");
        using var cts = new CancellationTokenSource();
        var failure = new OperationCanceledException(cts.Token);
        var stream = new FailingEnumerable<FileInfo>(new FileInfo(path), "MoveNext", failure);
        var scanner = CreateScanner(files: _ => stream);
        var reports = new List<ScanProgressReport>(); var results = new List<FileItem>();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CollectAsync(scanner, results, reports, cts.Token));
        Assert.Equal(cts.Token, error.CancellationToken); Assert.Equal(path, Assert.Single(results).FullPath);
        Assert.Equal(1, stream.DisposeCalls);
        var report = Assert.Single(reports);
        Assert.Equal(1, report.ScannedFilesCount);
        Assert.Equal(1, report.ScannedItemsCount);
    }

    [Fact]
    public async Task CancellationAfterARecoverableWarning_TakesPriorityOverIncompleteFailure()
    {
        using var cts = new CancellationTokenSource(); int fileCalls = 0;
        var scanner = CreateScanner(directories: _ => throw new IOException("test warning before cancel"),
            files: _ => { fileCalls++; return Array.Empty<FileInfo>(); });
        var reports = new List<ScanProgressReport>();
        var progress = new InlineProgress<ScanProgressReport>(report => { reports.Add(report); cts.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in scanner.ScanDirectoryAsync(_root, progress, cts.Token)) { }
        });
        Assert.Equal(0, fileCalls);
        var report = Assert.Single(reports);
        Assert.Contains("扫描不完整", report.WarningMessage!);
        Assert.Equal(1, report.ReadErrorCount);
    }

    [Fact]
    public async Task CancellationFromFinalIncompleteReport_IsNotReplacedByIOException()
    {
        using var cts = new CancellationTokenSource();
        var scanner = CreateScanner(directories: _ => throw new IOException("test incomplete"));
        var reports = new List<ScanProgressReport>();
        var progress = new InlineProgress<ScanProgressReport>(report =>
        {
            reports.Add(report);
            if (report.WarningMessage?.StartsWith("扫描不完整：遇到", StringComparison.Ordinal) == true) cts.Cancel();
        });
        var cancelled = await Assert.ThrowsAsync<ScanCancelledException>(async () =>
        {
            await foreach (var _ in scanner.ScanDirectoryAsync(_root, progress, cts.Token)) { }
        });
        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(1, cancelled.ReadErrorCount);
        Assert.Single(cancelled.ReadErrorDetails);
        Assert.Equal(0, cancelled.OmittedReadErrorDetailCount);
        Assert.Contains("扫描不完整：遇到", reports[^1].WarningMessage!);
        Assert.Equal(1, reports[^1].ReadErrorCount);
        Assert.All(reports, report => Assert.NotNull(report.WarningMessage));
    }

    [Fact]
    public async Task UnexpectedProgrammingException_PropagatesRatherThanBeingSilentlyIgnored()
    {
        var failure = new InvalidOperationException("test unexpected failure");
        var scanner = CreateScanner(directories: _ => throw failure);
        var reports = new List<ScanProgressReport>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CollectAsync(scanner, new List<FileItem>(), reports));
        Assert.Same(failure, error);
        var report = Assert.Single(reports);
        Assert.Equal(0, report.ScannedFilesCount);
        Assert.Equal(1, report.ScannedDirectoriesCount);
    }

    [Fact]
    public async Task ConsumerStopsEarly_EnumeratorIsDisposedWithoutClaimingCompletion()
    {
        string path = Path.Combine(_root, "first.txt"); await File.WriteAllTextAsync(path, "first");
        var stream = new FailingEnumerable<FileInfo>(new FileInfo(path), "None", new IOException("unused"));
        var scanner = CreateScanner(files: _ => stream); var reports = new List<ScanProgressReport>();
        var iterator = scanner.ScanDirectoryAsync(_root, new InlineProgress<ScanProgressReport>(reports.Add)).GetAsyncEnumerator();
        try { Assert.True(await iterator.MoveNextAsync()); Assert.Equal(path, iterator.Current.FullPath); }
        finally { await iterator.DisposeAsync(); }
        Assert.Equal(1, stream.DisposeCalls); Assert.Empty(reports); Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task RecoverableFailures_CountFailureEventsAndKeepBoundedPathDetails()
    {
        string denied = Path.Combine(_root, "denied");
        Directory.CreateDirectory(denied);
        await File.WriteAllTextAsync(Path.Combine(denied, "blocked.txt"), "synthetic");
        int deniedPathCalls = 0;
        var scanner = CreateScanner(
            directories: dir => string.Equals(dir.FullName, _root, StringComparison.OrdinalIgnoreCase)
                ? dir.EnumerateDirectories()
                : string.Equals(dir.FullName, denied, StringComparison.OrdinalIgnoreCase)
                    ? throw new UnauthorizedAccessException("synthetic access denial") : dir.EnumerateDirectories(),
            files: dir =>
            {
                if (string.Equals(dir.FullName, denied, StringComparison.OrdinalIgnoreCase))
                {
                    deniedPathCalls++;
                    throw new UnauthorizedAccessException("synthetic access denial");
                }
                return dir.EnumerateFiles();
            });
        var reports = new List<ScanProgressReport>();
        var error = await Assert.ThrowsAsync<IncompleteScanException>(() =>
            CollectAsync(scanner, _root, new List<FileItem>(), reports));

        Assert.Equal(2, error.ReadErrorCount); // Directory enumeration and file enumeration are separate failure events.
        Assert.Equal(1, error.DistinctReadErrorPathCount);
        Assert.Equal(2, error.ReadErrorDetails.Count);
        Assert.Equal(2, error.ReadErrorDetails.Count(detail => string.Equals(detail.Path, denied, StringComparison.OrdinalIgnoreCase)));
        var terminalReport = reports[^1];
        Assert.Equal(error.ReadErrorCount, terminalReport.ReadErrorCount);
        Assert.Equal(error.DistinctReadErrorPathCount, terminalReport.DistinctReadErrorPathCount);
        Assert.Contains("1 个不同路径", terminalReport.WarningMessage);
        Assert.Equal(error.ReadErrorDetails.ToArray(), terminalReport.ReadErrorDetails!.ToArray());
        Assert.Equal(error.OmittedReadErrorDetailCount, terminalReport.OmittedReadErrorDetailCount);
        Assert.All(error.ReadErrorDetails, detail =>
        {
            Assert.Equal("AccessDenied", detail.Category);
            Assert.Contains("权限", detail.SuggestedAction);
        });
        Assert.Equal(0, error.OmittedReadErrorDetailCount);
        Assert.Contains("2 次可恢复读取失败事件", error.Message);
    }

    [Fact]
    public void NormalizeDirectoryPath_TrimsOnlyNonRootTrailingSeparators()
    {
        string denied = Path.Combine(_root, "denied");
        string withSeparator = denied + Path.DirectorySeparatorChar;

        string normalized = NormalScanner.NormalizeDirectoryPath(denied);
        string normalizedWithSeparator = NormalScanner.NormalizeDirectoryPath(withSeparator);

        Assert.Equal(normalized, normalizedWithSeparator);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(denied)), normalized);
        Assert.Equal(Path.GetPathRoot(_root), NormalScanner.NormalizeDirectoryPath(Path.GetPathRoot(_root)!));
    }

    [Fact]
    public async Task IncompleteScan_DetailsAreCappedAtOneHundred()
    {
        string root = Path.Combine(_root, "capped-details");
        Directory.CreateDirectory(root);
        for (int index = 0; index < 120; index++) Directory.CreateDirectory(Path.Combine(root, $"child-{index:D3}"));
        var scanner = CreateScanner(directories: dir =>
        {
            if (string.Equals(dir.FullName, root, StringComparison.OrdinalIgnoreCase))
                return dir.EnumerateDirectories();
            throw new UnauthorizedAccessException("synthetic child access denial");
        });
        var error = await Assert.ThrowsAsync<IncompleteScanException>(() => CollectAsync(scanner, root,
            new List<FileItem>(), new List<ScanProgressReport>()));

        Assert.Equal(120, error.ReadErrorCount);
        Assert.Equal(100, error.ReadErrorDetails.Count);
        Assert.Equal(20, error.OmittedReadErrorDetailCount);
    }

    [Fact]
    public async Task CompleteScan_HasExactCountersAndNoWarning()
    {
        string child = Path.Combine(_root, "child"); Directory.CreateDirectory(child);
        await File.WriteAllTextAsync(Path.Combine(_root, "a.txt"), "ab");
        await File.WriteAllTextAsync(Path.Combine(child, "b.txt"), "cde");
        var reports = new List<ScanProgressReport>(); var results = new List<FileItem>();
        await CollectAsync(_scanner, results, reports);
        Assert.Equal(3, results.Count); Assert.Equal(2, reports[^1].ScannedFilesCount);
        Assert.Equal(2, reports[^1].ScannedDirectoriesCount); Assert.Equal(5, reports[^1].TotalScannedSizeBytes);
        Assert.Equal(_root, reports[^1].CurrentDirectory); Assert.Null(reports[^1].WarningMessage);
    }

    [Fact]
    public async Task NewRunAfterIncompleteScan_DoesNotRetainOldFailureState()
    {
        string path = Path.Combine(_root, "file.txt"); await File.WriteAllTextAsync(path, "payload");
        bool fail = true;
        var scanner = CreateScanner(directories: dir =>
        {
            if (fail) { fail = false; throw new IOException("test first run only"); }
            return dir.EnumerateDirectories();
        });
        await Assert.ThrowsAsync<IncompleteScanException>(() => CollectAsync(scanner, new List<FileItem>(), new List<ScanProgressReport>()));
        var results = new List<FileItem>(); var reports = new List<ScanProgressReport>();
        await CollectAsync(scanner, results, reports);
        Assert.Equal(path, Assert.Single(results).FullPath);
        Assert.Null(reports[^1].WarningMessage); Assert.Equal(1, reports[^1].ScannedFilesCount);
    }

    [Fact]
    public async Task DuplicateDirectoryReferences_AreNotTraversedTwice()
    {
        string child = Path.Combine(_root, "child"); Directory.CreateDirectory(child);
        string path = Path.Combine(child, "once.txt"); await File.WriteAllTextAsync(path, "once");
        int childReads = 0;
        var scanner = CreateScanner(dir => dir.FullName == _root
                ? new[] { new DirectoryInfo(child), new DirectoryInfo(child) } : Array.Empty<DirectoryInfo>(),
            dir => { if (dir.FullName == child) childReads++; return dir.EnumerateFiles(); });
        var results = new List<FileItem>(); await CollectAsync(scanner, results, new List<ScanProgressReport>());
        Assert.Equal(1, childReads); Assert.Single(results.Where(item => item.FullPath == path));
    }

    [Fact]
    public async Task ReportedReparsePoint_IsIndexedButItsBranchIsNeverTraversed()
    {
        string child = Path.Combine(_root, "linkLike"); Directory.CreateDirectory(child);
        string excluded = Path.Combine(child, "excluded.txt"); await File.WriteAllTextAsync(excluded, "keep");
        string included = Path.Combine(_root, "included.txt"); await File.WriteAllTextAsync(included, "included");
        var traversed = new List<string>();
        var scanner = CreateScanner(dir => { traversed.Add(dir.FullName); return dir.EnumerateDirectories(); },
            attributes: entry => entry.FullName == child ? entry.Attributes | FileAttributes.ReparsePoint : entry.Attributes);
        var results = new List<FileItem>();
        var reports = new List<ScanProgressReport>();
        await CollectAsync(scanner, results, reports);
        Assert.Equal(1, reports[^1].ScannedDirectoriesCount); // Only the root is traversed; the reparse point is indexed, not followed.
        Assert.Contains(results, item => item.FullPath == child && (item.Attributes & FileAttributes.ReparsePoint) != 0);
        Assert.Contains(results, item => item.FullPath == included);
        Assert.DoesNotContain(results, item => item.FullPath == excluded); Assert.DoesNotContain(child, traversed);
        Assert.Equal("keep", await File.ReadAllTextAsync(excluded));
    }

    private Task CollectAsync(NormalScanner scanner, List<FileItem> results, List<ScanProgressReport> reports,
        CancellationToken token = default) => CollectCoreAsync(scanner, _root, results, new InlineProgress<ScanProgressReport>(reports.Add), token);

    private static Task CollectAsync(NormalScanner scanner, string root, List<FileItem> results, List<ScanProgressReport> reports)
        => CollectCoreAsync(scanner, root, results, new InlineProgress<ScanProgressReport>(reports.Add), CancellationToken.None);

    private static async Task CollectCoreAsync(NormalScanner scanner, string root, List<FileItem> results, IProgress<ScanProgressReport> progress,
        CancellationToken token)
    {
        await foreach (var item in scanner.ScanDirectoryAsync(root, progress, token)) results.Add(item);
    }

    private static NormalScanner CreateScanner(Func<DirectoryInfo, IEnumerable<DirectoryInfo>>? directories = null,
        Func<DirectoryInfo, IEnumerable<FileInfo>>? files = null, Func<FileSystemInfo, FileAttributes>? attributes = null)
        => new(directories ?? (dir => dir.EnumerateDirectories()), files ?? (dir => dir.EnumerateFiles()),
            attributes ?? (entry => entry.Attributes));

    private static void RequireWindows() => Assert.True(OperatingSystem.IsWindows(),
        "Windows path semantics require a real Windows test run; this test must not be skipped or reported green on Linux.");

    private sealed class FailingEnumerable<T>(T item, string stage, Exception failure) : IEnumerable<T>
    {
        public int DisposeCalls { get; private set; }
        public IEnumerator<T> GetEnumerator()
        {
            if (stage == "GetEnumerator") throw failure;
            return new Iterator(this, item, stage, failure);
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private sealed class Iterator(FailingEnumerable<T> owner, T item, string stage, Exception failure) : IEnumerator<T>
        {
            private bool _emitted;
            public T Current => stage == "Current" ? throw failure : item;
            object IEnumerator.Current => Current!;
            public bool MoveNext()
            {
                if (!_emitted) { _emitted = true; return true; }
                if (stage == "MoveNext") throw failure;
                return false;
            }
            public void Reset() => throw new NotSupportedException();
            public void Dispose() { owner.DisposeCalls++; if (stage == "Dispose") throw failure; }
        }
    }

    [Fact]
    public async Task IdentityReadFailure_KeepsFileAndIsNotAReadFailureEvent()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "open-elsewhere.log"), "payload");
        var reports = new List<ScanProgressReport>();
        var scanner = new NormalScanner(d => d.EnumerateDirectories(), d => d.EnumerateFiles(),
            info => info.Attributes, _ => throw new IOException("identity unavailable"));

        var items = new List<FileItem>();
        await foreach (var item in scanner.ScanDirectoryAsync(_root, new InlineProgress<ScanProgressReport>(reports.Add)))
            items.Add(item);

        FileItem scanned = Assert.Single(items, x => !x.IsDirectory);
        Assert.Equal(7, scanned.Size);
        Assert.Null(scanned.VolumeSerial);
        Assert.Null(scanned.FileId);
        Assert.Equal(0, reports[^1].ReadErrorCount);
        Assert.True(reports[^1].ReadErrorDetails is not { Count: > 0 });
    }

    private sealed class InlineProgress<T>(Action<T> callback) : IProgress<T> { public void Report(T value) => callback(value); }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }
}
