using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;

namespace SmartFileAI.Database;

public sealed class FileRepository : IFileRepository, IDisposable, IAsyncDisposable
{
    private const int BatchSize = 1000;
    private static readonly HashSet<string> CommonExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "pdf", "txt", "md", "csv", "json", "xml",
        "jpg", "jpeg", "png", "gif", "bmp", "webp", "svg", "heic",
        "mp3", "wav", "flac", "aac", "m4a",
        "mp4", "mkv", "avi", "mov", "wmv",
        "doc", "docx", "xls", "xlsx", "ppt", "pptx",
        "zip", "rar", "7z",
        "exe", "msi", "dll",
        "cs", "cpp", "h", "java", "py", "js", "ts", "html", "css", "xaml"
    };
    private readonly string _dbPath;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private bool _disposed;

    public FileRepository(string dbPath)
    {
        _dbPath = string.IsNullOrWhiteSpace(dbPath) ? "smartfile.db" : dbPath;
    }

    public FileRepository(SmartFileAIDbContext context) : this(context.DbPath) { }

    private SmartFileAIDbContext CreateContext() => new(_dbPath);

    public async Task BulkInsertOrUpdateAsync(IEnumerable<FileItem> items, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        ThrowIfDisposed();
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await using var context = CreateContext();
            var connection = (SqliteConnection)context.Database.GetDbConnection();
            await connection.OpenAsync(cancellationToken);
            var batch = new List<FileItem>(BatchSize);

            foreach (var source in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                batch.Add(NormalizeItem(source));
                if (batch.Count == BatchSize)
                {
                    await ExecuteBatchUpsertAsync(connection, batch, cancellationToken);
                    batch.Clear();
                }
            }

            if (batch.Count > 0)
                await ExecuteBatchUpsertAsync(connection, batch, cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<ScanBatchWriteResult> BulkInsertOrUpdateScanBatchAsync(IReadOnlyList<FileItem> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        ThrowIfDisposed();
        if (items.Count == 0) return new ScanBatchWriteResult(0, 0, 0);

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await using var context = CreateContext();
            var connection = (SqliteConnection)context.Database.GetDbConnection();
            await connection.OpenAsync(cancellationToken);
            var normalized = items.Select(NormalizeItem).ToArray();
            return await ExecuteBatchUpsertAsync(connection, normalized, cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static async Task<ScanBatchWriteResult> ExecuteBatchUpsertAsync(SqliteConnection connection, IReadOnlyList<FileItem> items, CancellationToken cancellationToken)
    {
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        const string sql = @"
INSERT INTO Files (Name, FullPath, ParentPath, IsDirectory, Size, Extension, CreatedTime, ModifiedTime, Attributes, VolumeSerial, FileId)
VALUES (@Name, @FullPath, @ParentPath, @IsDirectory, @Size, @Extension, @CreatedTime, @ModifiedTime, @Attributes, @VolumeSerial, @FileId)
ON CONFLICT(FullPath) DO UPDATE SET
    Name = excluded.Name,
    ParentPath = excluded.ParentPath,
    IsDirectory = excluded.IsDirectory,
    Size = excluded.Size,
    Extension = excluded.Extension,
    CreatedTime = excluded.CreatedTime,
    ModifiedTime = excluded.ModifiedTime,
    Attributes = excluded.Attributes,
    VolumeSerial = excluded.VolumeSerial,
    FileId = excluded.FileId;";

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        var pName = command.Parameters.Add("@Name", SqliteType.Text);
        var pFullPath = command.Parameters.Add("@FullPath", SqliteType.Text);
        var pParentPath = command.Parameters.Add("@ParentPath", SqliteType.Text);
        var pIsDirectory = command.Parameters.Add("@IsDirectory", SqliteType.Integer);
        var pSize = command.Parameters.Add("@Size", SqliteType.Integer);
        var pExtension = command.Parameters.Add("@Extension", SqliteType.Text);
        var pCreatedTime = command.Parameters.Add("@CreatedTime", SqliteType.Text);
        var pModifiedTime = command.Parameters.Add("@ModifiedTime", SqliteType.Text);
        var pAttributes = command.Parameters.Add("@Attributes", SqliteType.Integer);
        var pVolumeSerial = command.Parameters.Add("@VolumeSerial", SqliteType.Text);
        var pFileId = command.Parameters.Add("@FileId", SqliteType.Text);

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            pName.Value = item.Name;
            pFullPath.Value = item.FullPath;
            pParentPath.Value = item.ParentPath;
            pIsDirectory.Value = item.IsDirectory ? 1 : 0;
            pSize.Value = item.Size;
            pExtension.Value = item.Extension;
            pCreatedTime.Value = item.CreatedTime.ToString("o");
            pModifiedTime.Value = item.ModifiedTime.ToString("o");
            pAttributes.Value = (int)item.Attributes;
            pVolumeSerial.Value = (object?)item.VolumeSerial ?? DBNull.Value;
            pFileId.Value = (object?)item.FileId ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None);
        return new ScanBatchWriteResult(
            items.LongCount(item => !item.IsDirectory),
            items.LongCount(item => item.IsDirectory),
            items.Where(item => !item.IsDirectory).Sum(item => item.Size));
    }

    public Task<IEnumerable<FileItem>> SearchFilesAsync(string keyword, string? extension = null, int limit = 500)
        => SearchFilesAsync(keyword, extension, limit, scopePath: null);

    public Task<IEnumerable<FileItem>> SearchFilesAsync(string keyword, string? extension, int limit, string? scopePath)
        => SearchFilesAsync(keyword, extension, limit, scopePath, FileSortMode.NameAscending);

    public async Task<IEnumerable<FileItem>> SearchFilesAsync(string keyword, string? extension, int limit, string? scopePath, FileSortMode sortMode)
    {
        ThrowIfDisposed();
        await using var context = CreateContext();
        var query = context.Files.AsNoTracking().AsQueryable();
        limit = Math.Clamp(limit, 1, 5000);

        if (!string.IsNullOrWhiteSpace(scopePath))
        {
            string normalizedScope = NormalizeDirectoryPath(scopePath);
            string normalizedScopeLower = normalizedScope.ToLowerInvariant();
            string scopePrefix = normalizedScope.EndsWith(Path.DirectorySeparatorChar)
                || normalizedScope.EndsWith(Path.AltDirectorySeparatorChar)
                    ? normalizedScope
                    : normalizedScope + Path.DirectorySeparatorChar;
            string scopePrefixLower = scopePrefix.ToLowerInvariant();

            query = query.Where(f =>
                f.FullPath.ToLower() == normalizedScopeLower ||
                f.FullPath.ToLower().StartsWith(scopePrefixLower));
        }

        string trimmedKeyword = keyword?.Trim() ?? string.Empty;
        string? effectiveExtension = NormalizeExtension(extension);

        if (string.IsNullOrWhiteSpace(effectiveExtension)
            && TryParseExtensionQuery(trimmedKeyword, out string? parsedExtension))
        {
            effectiveExtension = parsedExtension;
            trimmedKeyword = string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(trimmedKeyword))
        {
            string pattern = $"%{EscapeLikePattern(trimmedKeyword)}%";
            query = query.Where(f => EF.Functions.Like(f.Name, pattern, "\\"));
        }

        if (!string.IsNullOrWhiteSpace(effectiveExtension))
        {
            string extLower = effectiveExtension.ToLowerInvariant();
            query = query.Where(f => f.Extension.ToLower() == extLower);
        }

        return await ApplySorting(query, sortMode)
            .Take(limit)
            .ToListAsync();
    }

    private static bool TryParseExtensionQuery(string keyword, out string? extension)
    {
        extension = null;
        if (string.IsNullOrWhiteSpace(keyword)) return false;

        string candidate = keyword.Trim();
        if (candidate.StartsWith("*.", StringComparison.Ordinal) && candidate.Length > 2)
        {
            string raw = candidate[2..];
            if (IsSimpleExtensionToken(raw))
            {
                extension = "." + raw.ToLowerInvariant();
                return true;
            }
            return false;
        }

        if (candidate.StartsWith(".", StringComparison.Ordinal) && candidate.Length > 1)
        {
            string raw = candidate[1..];
            if (IsSimpleExtensionToken(raw))
            {
                extension = "." + raw.ToLowerInvariant();
                return true;
            }
            return false;
        }

        if (!candidate.Contains('.') && !candidate.Contains('*') && CommonExtensions.Contains(candidate))
        {
            extension = "." + candidate.ToLowerInvariant();
            return true;
        }

        return false;
    }

    private static bool IsSimpleExtensionToken(string value)
        => !string.IsNullOrWhiteSpace(value)
           && !value.Contains('.')
           && !value.Contains('*')
           && !value.Contains(Path.DirectorySeparatorChar)
           && !value.Contains(Path.AltDirectorySeparatorChar)
           && value.All(ch => !char.IsWhiteSpace(ch));

    private static string? NormalizeExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return null;
        string normalized = extension.Trim().ToLowerInvariant();
        return normalized.StartsWith('.') ? normalized : "." + normalized;
    }

    public Task<IEnumerable<FileItem>> GetFilesByDirectoryAsync(string directoryPath)
        => GetFilesByDirectoryAsync(directoryPath, FileSortMode.NameAscending);

    public async Task<IEnumerable<FileItem>> GetFilesByDirectoryAsync(string directoryPath, FileSortMode sortMode)
    {
        ThrowIfDisposed();
        string normalized = NormalizeDirectoryPath(directoryPath);
        await using var context = CreateContext();
        var query = context.Files.AsNoTracking().Where(f => f.ParentPath == normalized);
        return await ApplySorting(query, sortMode).ToListAsync();
    }

    private static IOrderedQueryable<FileItem> ApplySorting(IQueryable<FileItem> query, FileSortMode sortMode)
        => sortMode switch
        {
            FileSortMode.ModifiedNewest => query.OrderByDescending(f => f.IsDirectory)
                .ThenByDescending(f => f.ModifiedTime).ThenBy(f => f.Name),
            FileSortMode.ModifiedOldest => query.OrderByDescending(f => f.IsDirectory)
                .ThenBy(f => f.ModifiedTime).ThenBy(f => f.Name),
            _ => query.OrderByDescending(f => f.IsDirectory).ThenBy(f => f.Name)
        };

    public async Task DeleteFileRecordAsync(string fullPath)
    {
        ThrowIfDisposed();
        string normalized = NormalizePath(fullPath);
        string prefix = normalized.EndsWith(Path.DirectorySeparatorChar) ? normalized : normalized + Path.DirectorySeparatorChar;

        await _writeGate.WaitAsync();
        try
        {
            await using var context = CreateContext();
            await context.Database.ExecuteSqlInterpolatedAsync($@"
DELETE FROM Files
WHERE FullPath = {normalized} COLLATE NOCASE
   OR substr(FullPath, 1, {prefix.Length}) = {prefix} COLLATE NOCASE;");
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task LogOperationAsync(OperationLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        ThrowIfDisposed();
        await _writeGate.WaitAsync();
        try
        {
            await using var context = CreateContext();
            await context.OperationLogs.AddAsync(log);
            await context.SaveChangesAsync();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<int> RecordScanStartAsync(string drive)
    {
        ThrowIfDisposed();
        await _writeGate.WaitAsync();
        try
        {
            await using var context = CreateContext();
            var scan = new ScanHistory
            {
                Drive = NormalizeDirectoryPath(drive),
                StartTime = DateTime.UtcNow,
                IsCompleted = false
            };
            await context.ScanHistories.AddAsync(scan);
            await context.SaveChangesAsync();
            return scan.Id;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task CompleteScanAsync(int scanId, long fileCount, long totalSize)
    {
        ThrowIfDisposed();
        await _writeGate.WaitAsync();
        try
        {
            await using var context = CreateContext();
            var history = await context.ScanHistories.FindAsync(scanId);
            if (history is null) return;
            history.EndTime = DateTime.UtcNow;
            history.FileCount = fileCount;
            history.TotalSizeBytes = totalSize;
            history.IsCompleted = true;
            await context.SaveChangesAsync();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task FinishIncompleteScanAsync(int scanId, long fileCount, long totalSize)
    {
        ThrowIfDisposed();
        await _writeGate.WaitAsync();
        try
        {
            await using var context = CreateContext();
            var history = await context.ScanHistories.FindAsync(scanId);
            if (history is null) return;
            history.EndTime = DateTime.UtcNow;
            history.FileCount = fileCount;
            history.TotalSizeBytes = totalSize;
            history.IsCompleted = false;
            await context.SaveChangesAsync();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<OperationLog>> GetRecentOperationLogsAsync(int limit = 200,
        FileOperationType? operationFilter = null, OperationResultType? resultFilter = null,
        string? pathKeyword = null, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        limit = Math.Clamp(limit, 1, 1000);
        await using var context = CreateContext();
        var query = context.OperationLogs.AsNoTracking().AsQueryable();

        if (operationFilter is { } operation)
            query = query.Where(log => log.Operation == operation);
        if (resultFilter is { } result)
            query = query.Where(log => log.Result == result);
        if (!string.IsNullOrWhiteSpace(pathKeyword))
        {
            string pattern = $"%{EscapeLikePattern(pathKeyword.Trim()).ToLowerInvariant()}%";
            query = query.Where(log => EF.Functions.Like(log.Path.ToLower(), pattern, "\\")
                || (log.ErrorMessage != null && EF.Functions.Like(log.ErrorMessage.ToLower(), pattern, "\\")));
        }

        return await query.OrderByDescending(log => log.Time).ThenByDescending(log => log.Id)
            .Take(limit).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ScanHistory>> GetRecentScanHistoriesAsync(int limit = 100,
        bool completedOnly = false, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        limit = Math.Clamp(limit, 1, 1000);
        await using var context = CreateContext();
        var query = context.ScanHistories.AsNoTracking().AsQueryable();
        if (completedOnly) query = query.Where(scan => scan.IsCompleted);
        return await query.OrderByDescending(scan => scan.StartTime).ThenByDescending(scan => scan.Id)
            .Take(limit).ToListAsync(cancellationToken);
    }

    public async Task<ScanSnapshotInfo?> GetLatestCompletedScanAsync(string scopePath, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(scopePath)) return null;

        string normalizedScope = NormalizeDirectoryPath(scopePath);
        await using var context = CreateContext();
        var completed = await context.ScanHistories
            .AsNoTracking()
            .Where(s => s.IsCompleted && s.EndTime != null)
            .OrderByDescending(s => s.EndTime)
            .ToListAsync(cancellationToken);

        foreach (var scan in completed)
        {
            string scanRoot = NormalizeDirectoryPath(scan.Drive);
            if (ScopeCoveredBy(normalizedScope, scanRoot))
            {
                DateTime completedUtc = DateTime.SpecifyKind(scan.EndTime!.Value, DateTimeKind.Utc);
                return new ScanSnapshotInfo(scanRoot, completedUtc, scan.FileCount, scan.TotalSizeBytes);
            }
        }
        return null;
    }

    private static bool ScopeCoveredBy(string scopePath, string scanRoot)
    {
        if (string.IsNullOrWhiteSpace(scanRoot)) return false;
        if (string.Equals(scopePath, scanRoot, StringComparison.OrdinalIgnoreCase)) return true;

        string prefix = scanRoot.EndsWith(Path.DirectorySeparatorChar)
            ? scanRoot
            : scanRoot + Path.DirectorySeparatorChar;
        return scopePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static FileItem NormalizeItem(FileItem item) => new()
    {
        Id = item.Id,
        Name = item.Name,
        FullPath = NormalizePath(item.FullPath),
        ParentPath = NormalizeDirectoryPath(item.ParentPath),
        IsDirectory = item.IsDirectory,
        Size = item.Size,
        Extension = item.Extension?.ToLowerInvariant() ?? string.Empty,
        CreatedTime = item.CreatedTime,
        ModifiedTime = item.ModifiedTime,
        Attributes = item.Attributes,
        VolumeSerial = item.VolumeSerial,
        FileId = item.FileId
    };

    private static string NormalizeDirectoryPath(string path)
    {
        string full = NormalizePath(path);
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            return root;
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Path cannot be empty.", nameof(path));
        return Path.GetFullPath(path);
    }

    private static string EscapeLikePattern(string value) => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(FileRepository));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _writeGate.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
