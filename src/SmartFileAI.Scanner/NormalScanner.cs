using System.IO;
using System.Runtime.CompilerServices;
using System.Security;
using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Quarantine;

[assembly: InternalsVisibleTo("SmartFileAI.Tests")]

namespace SmartFileAI.Scanner;

public sealed class NormalScanner : IFileScanner
{
    private const int ProgressReportIntervalMs = 150;
    private readonly Func<DirectoryInfo, IEnumerable<DirectoryInfo>> _enumerateDirectories;
    private readonly Func<DirectoryInfo, IEnumerable<FileInfo>> _enumerateFiles;
    private readonly Func<FileSystemInfo, FileAttributes> _readAttributes;
    private readonly Func<FileInfo, FileObjectIdentity?> _readIdentity;

    public NormalScanner(IScanIdentityReader? identityReader = null) : this(directory => directory.EnumerateDirectories(),
        directory => directory.EnumerateFiles(), entry => entry.Attributes,
        identityReader is null ? _ => null : file => identityReader.TryReadIdentity(file)) { }

    // Narrow IO seam for deterministic failure tests; the public scanner API and production IO stay unchanged.
    internal NormalScanner(Func<DirectoryInfo, IEnumerable<DirectoryInfo>> enumerateDirectories,
        Func<DirectoryInfo, IEnumerable<FileInfo>> enumerateFiles,
        Func<FileSystemInfo, FileAttributes> readAttributes)
        : this(enumerateDirectories, enumerateFiles, readAttributes, _ => null) { }

    internal NormalScanner(Func<DirectoryInfo, IEnumerable<DirectoryInfo>> enumerateDirectories,
        Func<DirectoryInfo, IEnumerable<FileInfo>> enumerateFiles,
        Func<FileSystemInfo, FileAttributes> readAttributes,
        Func<FileInfo, FileObjectIdentity?> readIdentity)
    {
        ArgumentNullException.ThrowIfNull(enumerateDirectories);
        ArgumentNullException.ThrowIfNull(enumerateFiles);
        ArgumentNullException.ThrowIfNull(readAttributes);
        ArgumentNullException.ThrowIfNull(readIdentity);
        _enumerateDirectories = enumerateDirectories;
        _enumerateFiles = enumerateFiles;
        _readAttributes = readAttributes;
        _readIdentity = readIdentity;
    }

    public async IAsyncEnumerable<FileItem> ScanDirectoryAsync(
        string rootPath,
        IProgress<ScanProgressReport>? progress = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(rootPath))
            throw new ArgumentException("Scan root path cannot be empty.", nameof(rootPath));

        string normalizedRoot = NormalizeDirectoryPath(rootPath);

        if (QuarantinePaths.IsQuarantinePath(normalizedRoot))
            yield break;

        if (!Directory.Exists(normalizedRoot))
            throw new DirectoryNotFoundException(normalizedRoot);

        var stack = new Stack<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        stack.Push(normalizedRoot);

        long scannedItems = 0;
        long scannedFiles = 0;
        long scannedDirs = 0;
        long totalSize = 0;
        const int ReadErrorDetailLimit = 100;
        long warningCount = 0;
        long omittedReadErrorDetailCount = 0;
        var readErrorPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var readErrorDetails = new List<ScanReadErrorDetail>(ReadErrorDetailLimit);
        Exception? firstFailure = null;
        string lastScannedDirectory = normalizedRoot;
        DateTime lastReport = DateTime.UtcNow;
        ScanProgressReport? lastReported = null;

        ScanProgressReport CreateProgressReport(string path)
            => new(path, scannedFiles, scannedDirs, totalSize,
                warningCount == 0 ? null : $"扫描不完整：遇到 {warningCount} 次可恢复读取失败事件，涉及 {readErrorPaths.Count} 个不同路径。", warningCount, scannedItems,
                ReadErrorDetails: readErrorDetails.ToArray(), OmittedReadErrorDetailCount: omittedReadErrorDetailCount,
                DistinctReadErrorPathCount: readErrorPaths.Count);

        void ObserveCurrentProgress(string path)
        {
            if (progress is IScanProgressObserver observer)
                observer.Observe(CreateProgressReport(path));
        }

        void ReportCurrentProgress(string path, bool force = false)
        {
            DateTime now = DateTime.UtcNow;
            var report = CreateProgressReport(path);
            if (!force && (now - lastReport).TotalMilliseconds < ProgressReportIntervalMs) return;
            if (lastReported is not null
                && report.ScannedFilesCount == lastReported.ScannedFilesCount
                && report.ScannedDirectoriesCount == lastReported.ScannedDirectoriesCount
                && report.TotalScannedSizeBytes == lastReported.TotalScannedSizeBytes
                && report.ReadErrorCount == lastReported.ReadErrorCount
                && report.DistinctReadErrorPathCount == lastReported.DistinctReadErrorPathCount
                && report.ScannedItemsCount == lastReported.ScannedItemsCount)
                return;
            lastReport = now;
            lastReported = report;
            progress?.Report(report);
        }

        void Warn(string path, Exception failure)
        {
            string normalizedPath;
            try { normalizedPath = NormalizeDirectoryPath(path); }
            catch { normalizedPath = path; }
            warningCount++;
            readErrorPaths.Add(normalizedPath);
            firstFailure ??= failure;
            lastScannedDirectory = path;
            if (readErrorDetails.Count < ReadErrorDetailLimit)
                readErrorDetails.Add(new ScanReadErrorDetail(normalizedPath, GetFailureCategory(failure), failure.Message,
                    GetSuggestedAction(failure)));
            else
                omittedReadErrorDetailCount++;
            var report = CreateProgressReport(path) with
            {
                WarningMessage = $"{failure.GetType().Name}: {failure.Message}（扫描不完整）"
            };
            lastReport = DateTime.UtcNow;
            lastReported = report;
            progress?.Report(report);
        }

        void ReportTerminalProgress() => ReportCurrentProgress(lastScannedDirectory, force: true);

        void CheckCancellation()
        {
            if (!cancellationToken.IsCancellationRequested) return;
            bool latestReportHasCurrentCounters = lastReported is not null
                && lastReported.ScannedFilesCount == scannedFiles
                && lastReported.ScannedDirectoriesCount == scannedDirs
                && lastReported.TotalScannedSizeBytes == totalSize
                && lastReported.ReadErrorCount == warningCount
                && lastReported.DistinctReadErrorPathCount == readErrorPaths.Count
                && lastReported.ScannedItemsCount == scannedItems;
            if (!latestReportHasCurrentCounters) ReportTerminalProgress();
            throw new ScanCancelledException(cancellationToken, scannedItems, scannedFiles, scannedDirs, totalSize, warningCount,
                readErrorDetails, omittedReadErrorDetailCount, readErrorPaths.Count);
        }

        while (stack.Count > 0)
        {
            CheckCancellation();

            string currentDir = stack.Pop();
            lastScannedDirectory = currentDir;
            DirectoryInfo dirInfo;

            try
            {
                dirInfo = new DirectoryInfo(currentDir);
                if (!visited.Add(NormalizeDirectoryPath(dirInfo.FullName)))
                    continue;

                scannedDirs++;
                ObserveCurrentProgress(currentDir);
            }
            catch (Exception ex) when (IsRecoverableScanFailure(ex))
            {
                Warn(currentDir, ex);
                continue;
            }
            catch
            {
                ReportTerminalProgress();
                throw;
            }

            foreach (var subDir in EnumerateSafely(() => _enumerateDirectories(dirInfo),
                ex => Warn(currentDir, ex), ReportTerminalProgress, () => CheckCancellation(), cancellationToken))
            {
                CheckCancellation();
                if (QuarantinePaths.IsQuarantineDirectoryName(subDir.Name)) continue;
                FileAttributes attributes;
                FileItem item;
                try
                {
                    attributes = _readAttributes(subDir);
                    item = new FileItem
                    {
                        Name = subDir.Name,
                        FullPath = NormalizePath(subDir.FullName),
                        ParentPath = NormalizeDirectoryPath(currentDir),
                        IsDirectory = true,
                        Size = 0,
                        Extension = string.Empty,
                        CreatedTime = subDir.CreationTime,
                        ModifiedTime = subDir.LastWriteTime,
                        Attributes = attributes
                    };
                }
                catch (Exception ex) when (IsRecoverableScanFailure(ex))
                {
                    Warn(subDir.FullName, ex);
                    continue; // Unknown attributes cannot authorize traversal of this branch.
                }
                catch
                {
                    ReportTerminalProgress();
                    throw;
                }

                CheckCancellation();
                scannedItems++;
                yield return item;

                if ((attributes & FileAttributes.ReparsePoint) == 0)
                    stack.Push(item.FullPath);
            }

            foreach (var fileInfo in EnumerateSafely(() => _enumerateFiles(dirInfo),
                ex => Warn(currentDir, ex), ReportTerminalProgress, () => CheckCancellation(), cancellationToken))
            {
                CheckCancellation();
                FileItem item;

                try
                {
                    long size = fileInfo.Length;
                    FileObjectIdentity? identity = ReadIdentityBestEffort(fileInfo);

                    item = new FileItem
                    {
                        Name = fileInfo.Name,
                        FullPath = NormalizePath(fileInfo.FullName),
                        ParentPath = NormalizeDirectoryPath(currentDir),
                        IsDirectory = false,
                        Size = size,
                        Extension = fileInfo.Extension.ToLowerInvariant(),
                        CreatedTime = fileInfo.CreationTime,
                        ModifiedTime = fileInfo.LastWriteTime,
                        Attributes = _readAttributes(fileInfo),
                        VolumeSerial = identity?.VolumeSerialHex,
                        FileId = identity?.FileIdHex
                    };

                    scannedFiles++;
                    totalSize += size;
                }
                catch (Exception ex) when (IsRecoverableScanFailure(ex))
                {
                    Warn(fileInfo.FullName, ex);
                    continue;
                }
                catch
                {
                    ReportTerminalProgress();
                    throw;
                }

                CheckCancellation();
                scannedItems++;
                yield return item;
            }

            if ((DateTime.UtcNow - lastReport).TotalMilliseconds > ProgressReportIntervalMs)
            {
                ReportCurrentProgress(currentDir, force: true);
                await Task.Yield();
            }
        }

        CheckCancellation();
        if (warningCount > 0)
        {
            string summary = $"扫描不完整：遇到 {warningCount} 次可恢复读取失败事件，涉及 {readErrorPaths.Count} 个不同路径；可访问内容已尽力扫描，请查看详情后重试。";
            ReportWarning(progress, normalizedRoot, scannedFiles, scannedDirs, totalSize, summary, warningCount, scannedItems,
                readErrorDetails, omittedReadErrorDetailCount, readErrorPaths.Count);
            if (cancellationToken.IsCancellationRequested)
                throw new ScanCancelledException(cancellationToken, scannedItems, scannedFiles, scannedDirs, totalSize, warningCount,
                readErrorDetails, omittedReadErrorDetailCount, readErrorPaths.Count);
            throw new IncompleteScanException(summary, firstFailure, warningCount, scannedItems,
                scannedFiles, scannedDirs, totalSize, readErrorDetails, omittedReadErrorDetailCount, readErrorPaths.Count);
        }
        ReportCurrentProgress(normalizedRoot, force: true);
    }

    private static string GetFailureCategory(Exception failure)
        => failure switch
        {
            UnauthorizedAccessException or SecurityException => "AccessDenied",
            FileNotFoundException or DirectoryNotFoundException => "NotFound",
            IOException io when IsSharingConflict(io) => "SharingConflict",
            PathTooLongException or ArgumentException or NotSupportedException => "InvalidPath",
            IOException => "IoFailure",
            _ => failure.GetType().Name
        };

    private static string GetSuggestedAction(Exception failure)
        => failure switch
        {
            UnauthorizedAccessException or SecurityException => "确认当前账户是否有读取权限；不会自动提升权限或修改 ACL。",
            FileNotFoundException or DirectoryNotFoundException => "检查文件或目录是否已移动或删除。",
            IOException io when IsSharingConflict(io) => "关闭占用该目标的程序后重试。",
            PathTooLongException or ArgumentException or NotSupportedException => "核对路径格式与文件系统路径限制。",
            _ => "检查目标状态后重试扫描。"
        };

    private static bool IsSharingConflict(IOException failure)
    {
        for (Exception? current = failure; current is not null; current = current.InnerException)
            if (current is System.ComponentModel.Win32Exception win32 && win32.NativeErrorCode is 32 or 33)
                return true;
        return false;
    }

    private static bool IsRecoverableScanFailure(Exception failure)
        => failure is UnauthorizedAccessException or IOException or SecurityException;

    /// <summary>
    /// Object identity is evidence for later safety checks, not a precondition for indexing: a file whose id
    /// cannot be read is still indexed, without identity, and does not count as a read-failure event.
    /// </summary>
    private FileObjectIdentity? ReadIdentityBestEffort(FileInfo fileInfo)
    {
        try { return _readIdentity(fileInfo); }
        catch (Exception ex) when (IsRecoverableScanFailure(ex)) { return null; }
    }

    private static IEnumerable<T> EnumerateSafely<T>(Func<IEnumerable<T>> enumerate,
        Action<Exception> reportFailure, Action reportTerminal, Action checkCancellation, CancellationToken cancellationToken)
    {
        IEnumerator<T>? iterator = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            iterator = enumerate().GetEnumerator();
        }
        catch (Exception ex) when (IsRecoverableScanFailure(ex))
        {
            reportFailure(ex);
        }
        catch
        {
            reportTerminal();
            throw;
        }
        if (iterator is null) yield break;

        // Yield is legal in try/finally; only iterator operations are inside the filtered try/catch.
        try
        {
            while (true)
            {
                checkCancellation();
                T item;
                bool hasItem;
                try
                {
                    hasItem = iterator.MoveNext();
                    item = hasItem ? iterator.Current : default!;
                }
                catch (Exception ex) when (IsRecoverableScanFailure(ex))
                {
                    reportFailure(ex);
                    break; // An invalid iterator cannot safely be resumed; other branches can continue.
                }
                catch
                {
                    reportTerminal();
                    throw;
                }
                if (!hasItem) break;

                yield return item;
            }
        }
        finally
        {
            try { iterator.Dispose(); }
            catch (Exception ex) when (IsRecoverableScanFailure(ex)) { reportFailure(ex); }
            catch { reportTerminal(); throw; }
        }
    }

    private static void ReportWarning(IProgress<ScanProgressReport>? progress, string path, long files, long dirs, long bytes,
        string warning, long errorCount, long itemCount, IReadOnlyList<ScanReadErrorDetail> details,
        long omittedDetailCount, long distinctPathCount)
        => progress?.Report(new ScanProgressReport(path, files, dirs, bytes, warning, errorCount, itemCount,
            ReadErrorDetails: details.ToArray(), OmittedReadErrorDetailCount: omittedDetailCount,
            DistinctReadErrorPathCount: distinctPathCount));

    private static string NormalizePath(string path) => Path.GetFullPath(path);

    internal static string NormalizeDirectoryPath(string path)
    {
        string full = Path.GetFullPath(path);
        while (Path.EndsInDirectorySeparator(full))
        {
            string trimmed = Path.TrimEndingDirectorySeparator(full);
            if (trimmed == full) break; // The framework recognizes the root and refuses to trim it.
            full = trimmed;
        }
        return full;
    }
}
