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

    public NormalScanner() : this(directory => directory.EnumerateDirectories(),
        directory => directory.EnumerateFiles(), entry => entry.Attributes) { }

    // Narrow IO seam for deterministic failure tests; the public scanner API and production IO stay unchanged.
    internal NormalScanner(Func<DirectoryInfo, IEnumerable<DirectoryInfo>> enumerateDirectories,
        Func<DirectoryInfo, IEnumerable<FileInfo>> enumerateFiles,
        Func<FileSystemInfo, FileAttributes> readAttributes)
    {
        ArgumentNullException.ThrowIfNull(enumerateDirectories);
        ArgumentNullException.ThrowIfNull(enumerateFiles);
        ArgumentNullException.ThrowIfNull(readAttributes);
        _enumerateDirectories = enumerateDirectories;
        _enumerateFiles = enumerateFiles;
        _readAttributes = readAttributes;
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
        long warningCount = 0;
        Exception? firstFailure = null;
        string lastScannedDirectory = normalizedRoot;
        DateTime lastReport = DateTime.UtcNow;
        ScanProgressReport? lastReported = null;

        ScanProgressReport CreateProgressReport(string path)
            => new(path, scannedFiles, scannedDirs, totalSize,
                warningCount == 0 ? null : $"扫描不完整：已遇到 {warningCount} 项读取错误。", warningCount, scannedItems);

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
                && report.ScannedItemsCount == lastReported.ScannedItemsCount)
                return;
            lastReport = now;
            lastReported = report;
            progress?.Report(report);
        }

        void Warn(string path, Exception failure)
        {
            warningCount++;
            firstFailure ??= failure;
            lastScannedDirectory = path;
            var report = new ScanProgressReport(path, scannedFiles, scannedDirs, totalSize,
                $"{failure.GetType().Name}: {failure.Message}（扫描不完整）", warningCount, scannedItems);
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
                && lastReported.ScannedItemsCount == scannedItems;
            if (!latestReportHasCurrentCounters) ReportTerminalProgress();
            throw new ScanCancelledException(cancellationToken, scannedItems, scannedFiles, scannedDirs, totalSize, warningCount);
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
                        Attributes = _readAttributes(fileInfo)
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
            string summary = $"扫描不完整：遇到 {warningCount} 项读取错误；可访问内容已尽力扫描，请检查跳过项后重试。";
            ReportWarning(progress, normalizedRoot, scannedFiles, scannedDirs, totalSize, summary, warningCount, scannedItems);
            if (cancellationToken.IsCancellationRequested)
                throw new ScanCancelledException(cancellationToken, scannedItems, scannedFiles, scannedDirs, totalSize, warningCount);
            throw new IncompleteScanException(summary, firstFailure, warningCount, scannedItems,
                scannedFiles, scannedDirs, totalSize);
        }
        ReportCurrentProgress(normalizedRoot, force: true);
    }

    private static bool IsRecoverableScanFailure(Exception failure)
        => failure is UnauthorizedAccessException or IOException or SecurityException;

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
        string warning, long errorCount, long itemCount)
        => progress?.Report(new ScanProgressReport(path, files, dirs, bytes, warning, errorCount, itemCount));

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
