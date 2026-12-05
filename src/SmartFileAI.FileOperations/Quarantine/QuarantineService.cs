using System.Security.Cryptography;
using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;
using SmartFileAI.Core.Quarantine;
using SmartFileAI.FileOperations.Native;
using SmartFileAI.FileOperations.Safety;

namespace SmartFileAI.FileOperations.Quarantine;

public sealed class QuarantineFaultException : Exception
{
    public string Point { get; }
    public QuarantineFaultException(string point) : base($"Injected quarantine fault: {point}") => Point = point;
}

public sealed class QuarantineService : IQuarantineService
{
    public const string FaultAfterQuarantineIntent = "quarantine:after-intent";
    public const string FaultAfterQuarantineMove = "quarantine:after-move";
    public const string FaultAfterRestoreIntent = "restore:after-intent";
    public const string FaultAfterRestoreMove = "restore:after-move";

    private readonly IQuarantineRepository _quarantine;
    private readonly IFileRepository? _index;
    private readonly IQuarantineDirectoryProvider _directories;
    private readonly Action<string> _faultHook;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public QuarantineService(
        IQuarantineRepository quarantine,
        IFileRepository? index = null,
        IQuarantineDirectoryProvider? directories = null,
        Action<string>? faultHook = null)
    {
        _quarantine = quarantine ?? throw new ArgumentNullException(nameof(quarantine));
        _index = index;
        _directories = directories ?? new VolumeQuarantineDirectoryProvider();
        _faultHook = faultHook ?? DefaultFaultHook;
    }

    private static void DefaultFaultHook(string point)
    {
        string? requested = Environment.GetEnvironmentVariable("SMARTFILEAI_QUARANTINE_FAULT");
        if (string.Equals(requested, point, StringComparison.OrdinalIgnoreCase))
        {
            // Real-machine fault injection: terminate abruptly at the persistence boundary.
            Environment.Exit(81);
        }
    }

    public async Task<QuarantineOutcome> QuarantineAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try { return await QuarantineCoreAsync(fullPath, cancellationToken); }
        finally { _gate.Release(); }
    }

    public async Task<QuarantineOutcome> RestoreAsync(string id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try { return await RestoreCoreAsync(id, cancellationToken); }
        finally { _gate.Release(); }
    }

    public Task<IReadOnlyList<QuarantineItem>> GetItemsAsync(bool includeRestored = false, CancellationToken cancellationToken = default)
        => _quarantine.GetItemsAsync(includeRestored, cancellationToken);

    private async Task<QuarantineOutcome> QuarantineCoreAsync(string fullPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return new QuarantineOutcome(QuarantineStatus.Failed, "路径为空。");

        string source;
        try { source = Path.GetFullPath(fullPath); }
        catch (Exception ex) { return new QuarantineOutcome(QuarantineStatus.Failed, $"无法规范化路径：{ex.Message}"); }

        if (QuarantinePaths.IsQuarantinePath(source))
            return new QuarantineOutcome(QuarantineStatus.Failed, "不能隔离隔离区中的文件。");

        // Check for an existing intent before touching the file. A duplicate request that races
        // with the first move must see the existing row, not "file not found".
        var existing = await _quarantine.FindActiveBySourceAsync(source, ct);
        if (existing is not null)
            return new QuarantineOutcome(existing.Status, "已存在隔离记录；重复请求未产生第二次移动。", existing);

        var safety = DeletionSafetyPolicy.Evaluate(source);
        if (!safety.IsPermitted)
            return new QuarantineOutcome(QuarantineStatus.Failed, $"安全策略拒绝：{safety.Details}");

        if (!File.Exists(source))
            return new QuarantineOutcome(QuarantineStatus.Failed,
                Directory.Exists(source) ? "本轮只支持普通文件，不支持目录。" : "文件不存在。");

        var volume = RecycleTargetPreflight.AssessVolumeOnly(source);
        if (!volume.IsSupported)
            return new QuarantineOutcome(QuarantineStatus.Failed, volume.Reason);

        string volumeRoot = Path.GetPathRoot(source)!;

        string quarantineRoot;
        try
        {
            quarantineRoot = _directories.GetQuarantineRoot(volumeRoot);
            if (!string.Equals(Path.GetPathRoot(quarantineRoot), volumeRoot, StringComparison.OrdinalIgnoreCase))
                return new QuarantineOutcome(QuarantineStatus.Failed, "隔离目录不在源文件所在卷，已拒绝。");

            var quarantineSafety = DeletionSafetyPolicy.Evaluate(quarantineRoot);
            if (!quarantineSafety.IsPermitted)
                return new QuarantineOutcome(QuarantineStatus.Failed, $"隔离目录不安全：{quarantineSafety.Details}");

            if (File.Exists(quarantineRoot))
                return new QuarantineOutcome(QuarantineStatus.Failed, "隔离目录位置被同名文件占用。");

            Directory.CreateDirectory(quarantineRoot);
            var attributes = File.GetAttributes(quarantineRoot);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return new QuarantineOutcome(QuarantineStatus.Failed, "隔离目录是重解析点，已拒绝。");

            string probe = Path.Combine(quarantineRoot, ".write-probe-" + Guid.NewGuid().ToString("N"));
            await File.WriteAllTextAsync(probe, "probe", ct);
            File.Delete(probe);
        }
        catch (Exception ex)
        {
            return new QuarantineOutcome(QuarantineStatus.Failed, $"无法安全建立隔离目录：{ex.Message}");
        }

        Identity identity;
        try { identity = ComputeIdentity(source); }
        catch (Exception ex) { return new QuarantineOutcome(QuarantineStatus.Failed, $"无法读取文件身份：{ex.Message}"); }

        string id = Guid.NewGuid().ToString("N");
        string destinationDirectory = Path.Combine(quarantineRoot, id);
        string destination = Path.Combine(destinationDirectory, Path.GetFileName(source));

        var item = new QuarantineItem
        {
            Id = id,
            SourcePath = source,
            QuarantinePath = destination,
            VolumeRoot = volumeRoot,
            FileName = Path.GetFileName(source),
            Size = identity.Size,
            Sha256 = identity.Sha256,
            Status = QuarantineStatus.PendingQuarantine,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
            Message = "隔离意图已持久化；文件尚未移动。"
        };

        try
        {
            await _quarantine.AddAsync(item, ct);
            await LogAsync(source, FileOperationType.Quarantine, OperationResultType.QuarantinePending, item.Message);
        }
        catch (Exception ex)
        {
            return new QuarantineOutcome(QuarantineStatus.Failed, $"无法持久化隔离意图：{ex.Message}");
        }

        _faultHook(FaultAfterQuarantineIntent);

        try
        {
            Directory.CreateDirectory(destinationDirectory);
            MoveWithHeldIdentity(source, destination, identity.Sha256);
        }
        catch (Exception ex) when (ex is not QuarantineFaultException)
        {
            item.Status = QuarantineStatus.Failed;
            item.Message = $"移动失败，文件仍在原路径：{ex.Message}";
            item.UpdatedAtUtc = DateTime.UtcNow;
            await _quarantine.UpdateAsync(item, ct);
            await LogAsync(source, FileOperationType.Quarantine, OperationResultType.Failed, item.Message);
            return new QuarantineOutcome(QuarantineStatus.Failed, item.Message, item);
        }

        _faultHook(FaultAfterQuarantineMove);

        Identity moved;
        try { moved = ComputeIdentity(destination); }
        catch (Exception ex)
        {
            item.Status = QuarantineStatus.NeedsReview;
            item.Message = $"文件已移动但无法复核身份：{ex.Message}";
            await _quarantine.UpdateAsync(item, ct);
            return new QuarantineOutcome(QuarantineStatus.NeedsReview, item.Message, item);
        }

        if (!moved.Matches(identity))
        {
            item.Status = QuarantineStatus.NeedsReview;
            item.Message = "隔离文件身份与源文件不一致，待核查；未覆盖任何文件。";
            item.UpdatedAtUtc = DateTime.UtcNow;
            await _quarantine.UpdateAsync(item, ct);
            await LogAsync(source, FileOperationType.Quarantine, OperationResultType.QuarantineNeedsReview, item.Message);
            return new QuarantineOutcome(QuarantineStatus.NeedsReview, item.Message, item);
        }

        item.Status = QuarantineStatus.Quarantined;
        item.Message = "已移入隔离区；文件仍在原盘，未释放磁盘空间。";
        item.UpdatedAtUtc = DateTime.UtcNow;
        await _quarantine.UpdateAsync(item, ct);
        await RemoveIndexAsync(source);
        await LogAsync(source, FileOperationType.Quarantine, OperationResultType.Success,
            $"已隔离到 {destination}；未释放磁盘空间。");
        return new QuarantineOutcome(QuarantineStatus.Quarantined, item.Message, item);
    }

    private async Task<QuarantineOutcome> RestoreCoreAsync(string id, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id))
            return new QuarantineOutcome(QuarantineStatus.Failed, "隔离记录 ID 为空。");

        var item = await _quarantine.GetAsync(id, ct);
        if (item is null)
            return new QuarantineOutcome(QuarantineStatus.Failed, "隔离记录不存在。");

        if (item.Status == QuarantineStatus.Restored)
            return new QuarantineOutcome(QuarantineStatus.Restored, "该文件已还原。", item);

        if (!File.Exists(item.QuarantinePath))
        {
            item.Status = QuarantineStatus.NeedsReview;
            item.Message = "隔离位置不存在该文件，待核查；未执行覆盖或清除。";
            item.UpdatedAtUtc = DateTime.UtcNow;
            await _quarantine.UpdateAsync(item, ct);
            await LogAsync(item.SourcePath, FileOperationType.Restore, OperationResultType.QuarantineNeedsReview, item.Message);
            return new QuarantineOutcome(QuarantineStatus.NeedsReview, item.Message, item);
        }

        Identity quarantineIdentity;
        try { quarantineIdentity = ComputeIdentity(item.QuarantinePath); }
        catch (Exception ex)
        {
            item.Status = QuarantineStatus.NeedsReview;
            item.Message = $"无法读取隔离文件身份：{ex.Message}";
            await _quarantine.UpdateAsync(item, ct);
            return new QuarantineOutcome(QuarantineStatus.NeedsReview, item.Message, item);
        }

        if (!quarantineIdentity.MatchesStored(item))
        {
            item.Status = QuarantineStatus.NeedsReview;
            item.Message = "隔离文件身份与记录不一致，待核查；未执行还原。";
            item.UpdatedAtUtc = DateTime.UtcNow;
            await _quarantine.UpdateAsync(item, ct);
            await LogAsync(item.SourcePath, FileOperationType.Restore, OperationResultType.QuarantineNeedsReview, item.Message);
            return new QuarantineOutcome(QuarantineStatus.NeedsReview, item.Message, item);
        }

        if (File.Exists(item.SourcePath) || Directory.Exists(item.SourcePath))
        {
            item.Status = QuarantineStatus.Conflict;
            item.Message = "原路径已有同名文件；隔离文件与原文件均保留，未覆盖。移开冲突文件后可重试还原。";
            item.UpdatedAtUtc = DateTime.UtcNow;
            await _quarantine.UpdateAsync(item, ct);
            await LogAsync(item.SourcePath, FileOperationType.Restore, OperationResultType.QuarantineConflict, item.Message);
            return new QuarantineOutcome(QuarantineStatus.Conflict, item.Message, item);
        }

        string? parent = Path.GetDirectoryName(item.SourcePath);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
        {
            item.Status = QuarantineStatus.Conflict;
            item.Message = "原路径父目录不存在；隔离文件保留，未覆盖或重建目录。";
            item.UpdatedAtUtc = DateTime.UtcNow;
            await _quarantine.UpdateAsync(item, ct);
            return new QuarantineOutcome(QuarantineStatus.Conflict, item.Message, item);
        }

        item.Status = QuarantineStatus.PendingRestore;
        item.Message = "还原意图已持久化；文件尚未移动。";
        item.UpdatedAtUtc = DateTime.UtcNow;
        await _quarantine.UpdateAsync(item, ct);
        await LogAsync(item.SourcePath, FileOperationType.Restore, OperationResultType.QuarantinePending, item.Message);

        _faultHook(FaultAfterRestoreIntent);

        try
        {
            MoveWithHeldIdentity(item.QuarantinePath, item.SourcePath, item.Sha256);
        }
        catch (Exception ex) when (ex is not QuarantineFaultException)
        {
            item.Status = QuarantineStatus.NeedsReview;
            item.Message = $"还原移动失败，隔离文件仍在：{ex.Message}";
            item.UpdatedAtUtc = DateTime.UtcNow;
            await _quarantine.UpdateAsync(item, ct);
            await LogAsync(item.SourcePath, FileOperationType.Restore, OperationResultType.QuarantineNeedsReview, item.Message);
            return new QuarantineOutcome(QuarantineStatus.NeedsReview, item.Message, item);
        }

        _faultHook(FaultAfterRestoreMove);

        Identity restored;
        try { restored = ComputeIdentity(item.SourcePath); }
        catch (Exception ex)
        {
            item.Status = QuarantineStatus.NeedsReview;
            item.Message = $"文件已移回但无法复核身份：{ex.Message}";
            await _quarantine.UpdateAsync(item, ct);
            return new QuarantineOutcome(QuarantineStatus.NeedsReview, item.Message, item);
        }

        if (!restored.MatchesStored(item))
        {
            item.Status = QuarantineStatus.NeedsReview;
            item.Message = "还原后的文件身份不一致，待核查；未覆盖任何文件。";
            item.UpdatedAtUtc = DateTime.UtcNow;
            await _quarantine.UpdateAsync(item, ct);
            await LogAsync(item.SourcePath, FileOperationType.Restore, OperationResultType.QuarantineNeedsReview, item.Message);
            return new QuarantineOutcome(QuarantineStatus.NeedsReview, item.Message, item);
        }

        item.Status = QuarantineStatus.Restored;
        item.Message = "已还原到原路径。";
        item.UpdatedAtUtc = DateTime.UtcNow;
        await _quarantine.UpdateAsync(item, ct);
        await UpsertIndexAsync(item.SourcePath);
        await LogAsync(item.SourcePath, FileOperationType.Restore, OperationResultType.Success, "已从隔离区还原。");
        return new QuarantineOutcome(QuarantineStatus.Restored, item.Message, item);
    }

    public async Task<QuarantineReconcileReport> ReconcileAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var items = await _quarantine.GetItemsAsync(includeRestored: false, cancellationToken);
            int quarantined = 0, restored = 0, pending = 0, conflict = 0, needsReview = 0, failed = 0;

            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool sourceExists = File.Exists(item.SourcePath);
                bool quarantineExists = File.Exists(item.QuarantinePath);
                bool sourceMatches = false, quarantineMatches = false;

                try
                {
                    if (sourceExists) sourceMatches = ComputeIdentity(item.SourcePath).MatchesStored(item);
                    if (quarantineExists) quarantineMatches = ComputeIdentity(item.QuarantinePath).MatchesStored(item);
                }
                catch
                {
                    // Unreadable identity means the state is not safe to advance.
                }

                var before = item.Status;
                string message = item.Message ?? string.Empty;

                switch (item.Status)
                {
                    case QuarantineStatus.PendingQuarantine:
                        if (!sourceExists && quarantineExists && quarantineMatches)
                        {
                            item.Status = QuarantineStatus.Quarantined;
                            message = "启动恢复：文件已移动，补记为已隔离。";
                            await RemoveIndexAsync(item.SourcePath);
                        }
                        else if (sourceExists && !quarantineExists)
                        {
                            message = "启动恢复：隔离意图存在但文件仍在原路径；未执行第二次移动。";
                        }
                        else
                        {
                            item.Status = sourceExists && quarantineExists ? QuarantineStatus.Conflict : QuarantineStatus.NeedsReview;
                            message = "启动恢复：两端状态不明确，待核查；未覆盖或清除。";
                        }
                        break;

                    case QuarantineStatus.Quarantined:
                        if (!sourceExists && quarantineExists && quarantineMatches)
                        {
                            await RemoveIndexAsync(item.SourcePath);
                        }
                        else if (sourceExists && !quarantineExists)
                        {
                            item.Status = QuarantineStatus.NeedsReview;
                            message = "启动恢复：隔离文件不存在但原路径出现文件，待核查。";
                        }
                        else
                        {
                            item.Status = sourceExists && quarantineExists ? QuarantineStatus.Conflict : QuarantineStatus.NeedsReview;
                            message = "启动恢复：隔离状态不明确，待核查；未覆盖或清除。";
                        }
                        break;

                    case QuarantineStatus.PendingRestore:
                        if (sourceExists && !quarantineExists && sourceMatches)
                        {
                            item.Status = QuarantineStatus.Restored;
                            message = "启动恢复：文件已移回原路径，补记为已还原。";
                            await UpsertIndexAsync(item.SourcePath);
                        }
                        else if (!sourceExists && quarantineExists && quarantineMatches)
                        {
                            message = "启动恢复：还原意图存在但文件仍在隔离区；未执行第二次移动。";
                        }
                        else
                        {
                            item.Status = sourceExists && quarantineExists ? QuarantineStatus.Conflict : QuarantineStatus.NeedsReview;
                            message = "启动恢复：还原状态不明确，待核查；未覆盖或清除。";
                        }
                        break;

                    case QuarantineStatus.Conflict:
                    case QuarantineStatus.NeedsReview:
                    case QuarantineStatus.Failed:
                        if (!sourceExists && quarantineExists && quarantineMatches)
                        {
                            item.Status = QuarantineStatus.Quarantined;
                            message = "启动恢复：冲突已解除，文件仍在隔离区，可重试还原。";
                            await RemoveIndexAsync(item.SourcePath);
                        }
                        else if (sourceExists && !quarantineExists && sourceMatches)
                        {
                            item.Status = QuarantineStatus.Restored;
                            message = "启动恢复：文件已回到原路径，补记为已还原。";
                            await UpsertIndexAsync(item.SourcePath);
                        }
                        break;
                }

                if (before != item.Status || !string.Equals(message, item.Message, StringComparison.Ordinal))
                {
                    item.Message = message;
                    item.UpdatedAtUtc = DateTime.UtcNow;
                    await _quarantine.UpdateAsync(item, cancellationToken);
                    await LogAsync(item.SourcePath, FileOperationType.Quarantine,
                        item.Status switch
                        {
                            QuarantineStatus.Quarantined => OperationResultType.Success,
                            QuarantineStatus.Restored => OperationResultType.Success,
                            QuarantineStatus.Conflict => OperationResultType.QuarantineConflict,
                            QuarantineStatus.NeedsReview => OperationResultType.QuarantineNeedsReview,
                            _ => OperationResultType.QuarantinePending
                        }, "启动恢复：" + message);
                }

                switch (item.Status)
                {
                    case QuarantineStatus.Quarantined: quarantined++; break;
                    case QuarantineStatus.Restored: restored++; break;
                    case QuarantineStatus.Conflict: conflict++; break;
                    case QuarantineStatus.NeedsReview: needsReview++; break;
                    case QuarantineStatus.Failed: failed++; break;
                    default: pending++; break;
                }
            }

            return new QuarantineReconcileReport(items.Count, quarantined, restored, pending, conflict, needsReview, failed);
        }
        finally { _gate.Release(); }
    }

    private static Identity ComputeIdentity(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        long size = stream.Length;
        string sha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        return new Identity(size, sha);
    }

    private static void MoveWithHeldIdentity(string source, string destination, string expectedSha256)
    {
        // Hold the source object open while renaming. Windows allows the rename when the handle
        // shares delete access; the handle keeps the checked object alive until the move returns.
        using var hold = new FileStream(source, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        hold.Position = 0;
        string actual = Convert.ToHexString(SHA256.HashData(hold)).ToLowerInvariant();
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Source identity changed before move.");
        File.Move(source, destination, overwrite: false);
    }

    private async Task RemoveIndexAsync(string path)
    {
        if (_index is null) return;
        try { await _index.DeleteFileRecordAsync(path); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Index remove failed: {ex.Message}"); }
    }

    private async Task UpsertIndexAsync(string path)
    {
        if (_index is null || !File.Exists(path)) return;
        try
        {
            var info = new FileInfo(path);
            await _index.BulkInsertOrUpdateAsync(new[]
            {
                new FileItem
                {
                    Name = info.Name,
                    FullPath = path,
                    ParentPath = info.DirectoryName ?? string.Empty,
                    IsDirectory = false,
                    Size = info.Length,
                    Extension = info.Extension.ToLowerInvariant(),
                    CreatedTime = info.CreationTime,
                    ModifiedTime = info.LastWriteTime,
                    Attributes = info.Attributes
                }
            });
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Index upsert failed: {ex.Message}"); }
    }

    private async Task LogAsync(string path, FileOperationType operation, OperationResultType result, string message)
    {
        if (_index is null) return;
        try
        {
            await _index.LogOperationAsync(new OperationLog
            {
                Path = path,
                Operation = operation,
                Result = result,
                ErrorMessage = message,
                Time = DateTime.UtcNow
            });
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Audit log failed: {ex.Message}"); }
    }

    private readonly record struct Identity(long Size, string Sha256)
    {
        public bool Matches(Identity other) => Size == other.Size &&
            string.Equals(Sha256, other.Sha256, StringComparison.OrdinalIgnoreCase);

        public bool MatchesStored(QuarantineItem item) => Size == item.Size &&
            string.Equals(Sha256, item.Sha256, StringComparison.OrdinalIgnoreCase);
    }
}