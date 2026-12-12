using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;
using SmartFileAI.Core.Quarantine;
using SmartFileAI.FileOperations.Native;
using SmartFileAI.FileOperations.Safety;
using Microsoft.Win32.SafeHandles;

namespace SmartFileAI.FileOperations.Quarantine;

public sealed class QuarantineFaultException : Exception
{
    public string Point { get; }
    public QuarantineFaultException(string point) : base($"Injected quarantine fault: {point}") => Point = point;
}

public sealed class QuarantineService : IQuarantineService
{
    // Persistence boundaries: after an intent row is committed, and after the move but before the status commit.
    public const string FaultAfterQuarantineIntent = "quarantine:after-intent";
    public const string FaultAfterQuarantineMove = "quarantine:after-move";
    public const string FaultAfterRestoreIntent = "restore:after-intent";
    public const string FaultAfterRestoreMove = "restore:after-move";

    // Observation points for tests: the object is open and locked, the rename has not been issued yet.
    public const string ProbeQuarantineSourceLocked = "quarantine:source-locked";
    public const string ProbeQuarantineBeforeRename = "quarantine:before-rename";
    public const string ProbeRestoreSourceLocked = "restore:source-locked";
    public const string ProbeRestoreBeforeRename = "restore:before-rename";

    private const string LegacyBindingNote = "旧记录已按内容校验并补记对象标识。";

    private readonly IQuarantineRepository _quarantine;
    private readonly IFileRepository? _index;
    private readonly IQuarantineDirectoryProvider _directories;
    private readonly IFileObjectSystem _fileSystem;
    private readonly Action<string> _faultHook;
    private readonly Action<string> _probeHook;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// faultHook and probeHook exist for tests and for the separate fault-injection host. Production
    /// passes neither and both are no-ops: no environment variable or registration can select them.
    /// </summary>
    public QuarantineService(
        IQuarantineRepository quarantine,
        IFileRepository? index = null,
        IQuarantineDirectoryProvider? directories = null,
        Action<string>? faultHook = null,
        Action<string>? probeHook = null)
        : this(quarantine, index, directories, faultHook, probeHook, null)
    {
    }

    // Tests substitute the kernel layer to simulate volumes and file systems this machine does not have.
    internal QuarantineService(
        IQuarantineRepository quarantine,
        IFileRepository? index,
        IQuarantineDirectoryProvider? directories,
        Action<string>? faultHook,
        Action<string>? probeHook,
        IFileObjectSystem? fileSystem)
    {
        _quarantine = quarantine ?? throw new ArgumentNullException(nameof(quarantine));
        _index = index;
        _directories = directories ?? new VolumeQuarantineDirectoryProvider();
        _faultHook = faultHook ?? NoOp;
        _probeHook = probeHook ?? NoOp;
        _fileSystem = fileSystem ?? WindowsFileObjectSystem.Instance;
    }

    private static void NoOp(string point) { }

    public Task<FileObjectIdentity> GetCurrentIdentityAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        cancellationToken.ThrowIfCancellationRequested();
        using var move = VerifiedFileMove.Open(_fileSystem, Path.GetFullPath(fullPath), requireIdentity: true);
        cancellationToken.ThrowIfCancellationRequested();
        var identity = move.Identity is { IsValid: true } value
            ? value
            : throw new MoveRejectedException("无法取得有效文件对象标识。");
        return Task.FromResult(identity);
    }

    public Task<QuarantineOutcome> QuarantineAsync(string fullPath, CancellationToken cancellationToken = default)
        => QuarantineAsyncCore(fullPath, expectedIdentity: null, cancellationToken);

    public Task<QuarantineOutcome> QuarantineAsync(string fullPath, FileObjectIdentity expectedIdentity,
        CancellationToken cancellationToken = default)
        => QuarantineAsyncCore(fullPath, expectedIdentity, cancellationToken);

    private async Task<QuarantineOutcome> QuarantineAsyncCore(string fullPath, FileObjectIdentity? expectedIdentity,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try { return await QuarantineCoreAsync(fullPath, expectedIdentity, cancellationToken); }
        finally { _gate.Release(); }
    }

    public async Task<QuarantineOutcome> RestoreAsync(string id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try { return await RestoreCoreAsync(id, cancellationToken); }
        finally { _gate.Release(); }
    }

    public async Task<QuarantineOutcome> PurgeAsync(string id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try { return await PurgeCoreAsync(id, cancellationToken); }
        finally { _gate.Release(); }
    }

    public Task<IReadOnlyList<QuarantineItem>> GetItemsAsync(bool includeRestored = false, CancellationToken cancellationToken = default)
        => _quarantine.GetItemsAsync(includeRestored, cancellationToken);

    private async Task<QuarantineOutcome> QuarantineCoreAsync(string fullPath, FileObjectIdentity? expectedIdentity, CancellationToken ct)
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

        // Open the object once. From here to the status commit the same handle carries validation,
        // hashing, the rename and the check after it; no path is resolved a second time.
        VerifiedFileMove move;
        try { move = VerifiedFileMove.Open(_fileSystem, source, requireIdentity: true); }
        catch (MoveRejectedException ex) { return new QuarantineOutcome(QuarantineStatus.Failed, $"{ex.Message}未移入隔离区，文件保留在原位。"); }
        catch (Exception ex) { return new QuarantineOutcome(QuarantineStatus.Failed, OpenFailure(ex)); }

        using (move)
        {
            if (expectedIdentity is { } expected && (!expected.IsValid
                || move.Identity is not { IsValid: true } actualIdentity
                || !actualIdentity.IsSameObject(expected)))
                return new QuarantineOutcome(QuarantineStatus.Failed,
                    "确认后文件对象已变化，未移入隔离区；请重新分析并确认。", null);

            _probeHook(ProbeQuarantineSourceLocked);

            try { move.ReadContent(); }
            catch (Exception ex)
            {
                return new QuarantineOutcome(QuarantineStatus.Failed, FileObjectException.IsSharingConflict(ex)
                    ? "读取文件内容时发生共享冲突；未移入隔离区，文件保留在原位。"
                    : $"无法读取文件内容：{Describe(ex)}未移入隔离区，文件保留在原位。");
            }

            // The object is verified and its identity is known; only now is anything created on the volume.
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

            string id = Guid.NewGuid().ToString("N");
            string destinationDirectory = Path.Combine(quarantineRoot, id);
            string destination = Path.Combine(destinationDirectory, Path.GetFileName(source));

            try { Directory.CreateDirectory(destinationDirectory); }
            catch (Exception ex) { return new QuarantineOutcome(QuarantineStatus.Failed, $"无法建立隔离子目录：{ex.Message}；未移入隔离区。"); }

            try { move.SetTarget(destinationDirectory, destination); }
            catch (MoveRejectedException ex) { return new QuarantineOutcome(QuarantineStatus.Failed, $"{ex.Message}未移入隔离区，文件保留在原位。"); }
            catch (Exception ex) { return new QuarantineOutcome(QuarantineStatus.Failed, $"无法验证隔离目标目录：{Describe(ex)}未移入隔离区。"); }

            var item = new QuarantineItem
            {
                Id = id,
                SourcePath = source,
                QuarantinePath = destination,
                VolumeRoot = volumeRoot,
                FileName = Path.GetFileName(source),
                Size = move.Size,
                Sha256 = move.Sha256,
                VolumeSerial = move.Identity?.VolumeSerialHex,
                FileId = move.Identity?.FileIdHex,
                IdentityProvenance = move.Identity is { IsValid: true }
                    ? QuarantineIdentityProvenance.CapturedAtQuarantine
                    : QuarantineIdentityProvenance.Unknown,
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
            _probeHook(ProbeQuarantineBeforeRename);

            try { move.Rename(); }
            catch (Exception ex) when (ex is not QuarantineFaultException)
            {
                if (!MovedAnyway(move, destination))
                {
                    item.Status = QuarantineStatus.Failed;
                    item.Message = $"移动失败，文件仍在原路径：{Describe(ex)}";
                    item.UpdatedAtUtc = DateTime.UtcNow;
                    await _quarantine.UpdateAsync(item, ct);
                    await LogAsync(source, FileOperationType.Quarantine, OperationResultType.Failed, item.Message);
                    return new QuarantineOutcome(QuarantineStatus.Failed, item.Message, item);
                }
            }

            _faultHook(FaultAfterQuarantineMove);

            bool confirmed;
            try { confirmed = move.TargetHoldsMovedObject(); }
            catch (Exception ex)
            {
                item.Status = QuarantineStatus.NeedsReview;
                item.Message = $"文件已移动但无法复核身份：{Describe(ex)}";
                item.UpdatedAtUtc = DateTime.UtcNow;
                await _quarantine.UpdateAsync(item, ct);
                return new QuarantineOutcome(QuarantineStatus.NeedsReview, item.Message, item);
            }

            if (!confirmed)
            {
                item.Status = QuarantineStatus.NeedsReview;
                item.Message = $"文件已离开原路径，但隔离位置未确认是同一对象（内核报告位置：{move.FinalPath}）；待核查，未覆盖任何文件。";
                item.UpdatedAtUtc = DateTime.UtcNow;
                await _quarantine.UpdateAsync(item, ct);
                await LogAsync(source, FileOperationType.Quarantine, OperationResultType.QuarantineNeedsReview, item.Message);
                return new QuarantineOutcome(QuarantineStatus.NeedsReview, item.Message, item);
            }

            item.Status = QuarantineStatus.Quarantined;
            item.Message = File.Exists(source)
                ? "已移入隔离区；原路径已被其他对象占用。文件仍在原盘，未释放磁盘空间。"
                : "已移入隔离区；文件仍在原盘，未释放磁盘空间。";
            item.UpdatedAtUtc = DateTime.UtcNow;
            await _quarantine.UpdateAsync(item, ct);
            await RemoveIndexAsync(source);
            await LogAsync(source, FileOperationType.Quarantine, OperationResultType.Success,
                $"已隔离到 {destination}；未释放磁盘空间。");
            return new QuarantineOutcome(QuarantineStatus.Quarantined, item.Message, item);
        }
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

        // Open the quarantined object once and keep the handle through verification, the rename and the check after it.
        VerifiedFileMove move;
        try { move = VerifiedFileMove.Open(_fileSystem, item.QuarantinePath, requireIdentity: false); }
        catch (FileObjectException ex) when (ex.IsNotFound)
        {
            return await ReviewAsync(item, "隔离位置不存在该文件，待核查；未执行覆盖或清除。", ct);
        }
        catch (MoveRejectedException ex) { return await ReviewAsync(item, $"{ex.Message}未执行还原。", ct); }
        catch (Exception ex)
        {
            return await ReviewAsync(item, FileObjectException.IsSharingConflict(ex)
                ? "隔离文件正被其他进程占用（共享冲突）；未执行还原，可稍后重试。"
                : $"无法打开隔离文件：{Describe(ex)}未执行还原。", ct);
        }

        using (move)
        {
            FileObjectIdentity? recorded = FileObjectIdentity.FromPersisted(item.VolumeSerial, item.FileId);

            // Object identity comes first when the record has one: a different object under the same name is not restored.
            if (recorded is { } expected && (!move.Identity.HasValue || !move.Identity.Value.IsSameObject(expected)))
                return await ReviewAsync(item, "隔离位置的对象标识与记录不一致（同名文件不是原隔离对象），待核查；未执行还原。", ct);

            _probeHook(ProbeRestoreSourceLocked);

            try { move.ReadContent(); }
            catch (Exception ex) { return await ReviewAsync(item, $"无法读取隔离文件内容：{Describe(ex)}未执行还原。", ct); }

            if (!move.ContentMatches(item.Size, item.Sha256))
                return await ReviewAsync(item, "隔离文件内容与记录不一致，待核查；未执行还原。", ct);

            // A record that predates object identity is now verified by content: bind the kernel identity to it.
            bool legacyBinding = !recorded.HasValue && move.Identity.HasValue;
            if (legacyBinding)
            {
                item.VolumeSerial = move.Identity!.Value.VolumeSerialHex;
                item.FileId = move.Identity!.Value.FileIdHex;
                item.IdentityProvenance = QuarantineIdentityProvenance.LegacyContentBound;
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

            try { move.SetTarget(parent, item.SourcePath); }
            catch (MoveRejectedException ex)
            {
                return await ConflictAsync(item, $"{ex.Message}隔离文件保留，未执行还原。", ct);
            }
            catch (Exception ex)
            {
                return FileObjectException.IsSharingConflict(ex)
                    ? await ConflictAsync(item, "原路径父目录正被其他进程独占（共享冲突）；隔离文件保留，可稍后重试还原。", ct)
                    : await ReviewAsync(item, $"无法验证原路径父目录：{Describe(ex)}未执行还原。", ct);
            }

            item.Status = QuarantineStatus.PendingRestore;
            item.Message = legacyBinding ? $"还原意图已持久化；文件尚未移动。{LegacyBindingNote}" : "还原意图已持久化；文件尚未移动。";
            item.UpdatedAtUtc = DateTime.UtcNow;
            await _quarantine.UpdateAsync(item, ct);
            await LogAsync(item.SourcePath, FileOperationType.Restore, OperationResultType.QuarantinePending, item.Message);

            _faultHook(FaultAfterRestoreIntent);
            _probeHook(ProbeRestoreBeforeRename);

            try { move.Rename(); }
            catch (Exception ex) when (ex is not QuarantineFaultException)
            {
                if (!MovedAnyway(move, item.SourcePath))
                {
                    if (FileObjectException.IsCollision(ex))
                        return await ConflictAsync(item, "原路径在还原期间出现同名文件；两份文件均保留，未覆盖。移开后可重试还原。", ct);
                    return await ReviewAsync(item, $"还原移动失败，隔离文件仍在：{Describe(ex)}", ct);
                }
            }

            _faultHook(FaultAfterRestoreMove);

            bool confirmed;
            try { confirmed = move.TargetHoldsMovedObject(); }
            catch (Exception ex) { return await ReviewAsync(item, $"文件已移回但无法复核身份：{Describe(ex)}", ct); }

            if (!confirmed)
            {
                return await ReviewAsync(item,
                    $"原路径未确认是同一对象（内核报告位置：{move.FinalPath}）；待核查，未覆盖任何文件。", ct);
            }

            item.Status = QuarantineStatus.Restored;
            item.Message = "已还原到原路径。";
            item.UpdatedAtUtc = DateTime.UtcNow;
            await _quarantine.UpdateAsync(item, ct);
            await UpsertIndexAsync(item.SourcePath);
            await LogAsync(item.SourcePath, FileOperationType.Restore, OperationResultType.Success, "已从隔离区还原。");
            return new QuarantineOutcome(QuarantineStatus.Restored, item.Message, item);
        }
    }

    private async Task<QuarantineOutcome> PurgeCoreAsync(string id, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id))
            return new QuarantineOutcome(QuarantineStatus.Failed, "隔离记录 ID 为空。");

        var item = await _quarantine.GetAsync(id, ct);
        if (item is null)
            return new QuarantineOutcome(QuarantineStatus.Failed, "隔离记录不存在。");

        if (item.Status == QuarantineStatus.Purged)
            return new QuarantineOutcome(QuarantineStatus.Purged, "该隔离文件已永久删除。", item);

        // Hard boundary (R6.4): only verified Quarantined records may be permanently purged.
        if (item.Status != QuarantineStatus.Quarantined)
            return new QuarantineOutcome(QuarantineStatus.Failed,
                "仅“已隔离”状态的条目允许永久删除；当前状态不可执行永久删除（文件未被删除）。", item);

        if (!QuarantinePaths.IsQuarantinePath(item.QuarantinePath))
            return await ReviewAsync(item, "记录的隔离路径不在应用隔离目录内，已拒绝删除并转入待核查。", ct, FileOperationType.PermanentDelete);

        // Hard provenance boundary: only identities captured directly at quarantine time grant
        // permanent-deletion eligibility. Legacy content-bound or pre-upgrade unknown rows stay restorable only.
        if (item.IdentityProvenance != QuarantineIdentityProvenance.CapturedAtQuarantine)
        {
            string reason = item.IdentityProvenance == QuarantineIdentityProvenance.LegacyContentBound
                ? "该隔离记录的对象标识系旧记录按内容补绑获得，而非隔离时采集的原始对象标识，不允许执行永久删除；文件未被删除，仍可按既有流程还原。"
                : "该隔离记录缺少隔离时采集的原始对象标识来源证明（旧记录或升级前历史记录），不允许执行永久删除；文件未被删除，仍可按既有流程还原。";
            return new QuarantineOutcome(QuarantineStatus.Failed, reason, item);
        }

        // Hard identity boundary: permanent deletion requires a valid, complete persisted kernel identity
        // already recorded in the database. Never backfill identity from the current file during purge.
        FileObjectIdentity? recorded = FileObjectIdentity.FromPersisted(item.VolumeSerial, item.FileId);
        if (recorded is not { } expected || !expected.IsValid)
        {
            return new QuarantineOutcome(QuarantineStatus.Failed,
                "该隔离记录缺少完整且有效的持久化对象标识（卷号或文件 ID 缺失、不完整或无效），已拒绝永久删除；文件未被删除，旧记录仍可按既有流程还原。",
                item);
        }

        VerifiedFileMove move;
        try { move = VerifiedFileMove.Open(_fileSystem, item.QuarantinePath, requireIdentity: true); }
        catch (FileObjectException ex) when (ex.IsNotFound)
        {
            return await ReviewAsync(item, "隔离位置不存在该文件，待核查；未标记为已永久删除。", ct, FileOperationType.PermanentDelete);
        }
        catch (FileObjectException ex) when (ex.IsIdentityUnsupported)
        {
            return new QuarantineOutcome(QuarantineStatus.Failed,
                $"无法读取隔离文件的内核对象标识（{ex.CodeText}），已拒绝永久删除；文件未被删除。", item);
        }
        catch (MoveRejectedException ex)
        {
            return await ReviewAsync(item, $"{ex.Message}已拒绝永久删除。", ct, FileOperationType.PermanentDelete);
        }
        catch (Exception ex)
        {
            if (FileObjectException.IsSharingConflict(ex))
                return new QuarantineOutcome(QuarantineStatus.Failed, "隔离文件正被其他进程占用（共享冲突）；未执行删除，可稍后重试。", item);
            return await ReviewAsync(item, $"无法打开隔离文件或读取对象标识：{Describe(ex)}未执行删除。", ct, FileOperationType.PermanentDelete);
        }

        try
        {
            using (move)
            {
                if (!move.Identity.HasValue || !move.Identity.Value.IsValid)
                {
                    return new QuarantineOutcome(QuarantineStatus.Failed,
                        "无法获取有效的隔离文件对象标识，已拒绝永久删除；文件未被删除。", item);
                }

                if (!move.Identity.Value.IsSameObject(expected))
                    return await ReviewAsync(item, "隔离位置的对象标识与记录不一致（同名文件不是原隔离对象），已拒绝永久删除。", ct, FileOperationType.PermanentDelete);

                try { move.ReadContent(); }
                catch (Exception ex)
                {
                    return await ReviewAsync(item, $"无法读取隔离文件内容：{Describe(ex)}未执行永久删除。", ct, FileOperationType.PermanentDelete);
                }

                if (!move.ContentMatches(item.Size, item.Sha256))
                    return await ReviewAsync(item, "隔离文件内容与记录不一致，已拒绝永久删除并转入待核查。", ct, FileOperationType.PermanentDelete);

                item.Status = QuarantineStatus.PendingPurge;
                item.Message = "永久删除意图已持久化；文件尚未删除。";
                item.UpdatedAtUtc = DateTime.UtcNow;
                await _quarantine.UpdateAsync(item, ct);
                await LogAsync(item.SourcePath, FileOperationType.PermanentDelete, OperationResultType.QuarantinePending, item.Message);

                try
                {
                    move.DeleteObject();
                }
                catch (Exception ex)
                {
                    item.Status = QuarantineStatus.Quarantined;
                    item.Message = $"按句柄标记删除失败，文件仍在隔离区：{Describe(ex)}";
                    item.UpdatedAtUtc = DateTime.UtcNow;
                    await _quarantine.UpdateAsync(item, ct);
                    return new QuarantineOutcome(QuarantineStatus.Failed, item.Message, item);
                }
            }
        }
        catch (Exception ex)
        {
            return await ReviewAsync(item, $"永久删除过程异常，请核查：{Describe(ex)}", ct, FileOperationType.PermanentDelete);
        }

        PurgeTargetInspection postDelete = InspectPurgeTarget(item.QuarantinePath, expected, item, verifyContentIfSameObject: false);
        switch (postDelete.Kind)
        {
            case PurgeTargetKind.ConfirmedAbsent:
                break;
            case PurgeTargetKind.OriginalObjectPresent:
                return await ReviewAsync(item,
                    "句柄关闭后原隔离文件对象仍然存在（可能被其他只读句柄占用），未标记为已永久删除，待核查。",
                    ct, FileOperationType.PermanentDelete);
            case PurgeTargetKind.OccupiedByOtherObject:
                return await ReviewAsync(item,
                    $"句柄关闭后隔离位置已被其他对象占位（{postDelete.Detail}），未标记为已永久删除，待核查。",
                    ct, FileOperationType.PermanentDelete);
            default:
                return await ReviewAsync(item,
                    $"句柄关闭后无法确认隔离文件是否已删除（{postDelete.Detail}），未标记为已永久删除，待核查。",
                    ct, FileOperationType.PermanentDelete);
        }

        TryDeleteEmptyQuarantineItemFolder(item.QuarantinePath);

        item.Status = QuarantineStatus.Purged;
        item.Message = $"已永久删除隔离文件；文件大小 {item.Size:N0} 字节。";
        item.UpdatedAtUtc = DateTime.UtcNow;
        await _quarantine.UpdateAsync(item, ct);
        // Do NOT delete item.SourcePath from the file index here: the purged object lived at item.QuarantinePath
        // (excluded from indexing), and a new unrelated file B may now exist and be indexed at item.SourcePath.
        await LogAsync(item.SourcePath, FileOperationType.PermanentDelete, OperationResultType.Success, item.Message);
        return new QuarantineOutcome(QuarantineStatus.Purged, item.Message, item);
    }

    private static void TryDeleteEmptyQuarantineItemFolder(string quarantineFilePath)
    {
        try
        {
            string? parent = Path.GetDirectoryName(quarantineFilePath);
            if (!string.IsNullOrEmpty(parent)
                && QuarantinePaths.IsQuarantinePath(parent)
                && Directory.Exists(parent)
                && !Directory.EnumerateFileSystemEntries(parent).Any())
            {
                Directory.Delete(parent, recursive: false);
            }
        }
        catch { /* best-effort empty folder cleanup only */ }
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
                FileObjectIdentity? recorded = FileObjectIdentity.FromPersisted(item.VolumeSerial, item.FileId);

                if (item.Status == QuarantineStatus.PendingPurge)
                {
                    var purgeBefore = item.Status;
                    string purgeMessage = item.Message ?? string.Empty;
                    FileObjectIdentity? purgeExpected = item.IdentityProvenance == QuarantineIdentityProvenance.CapturedAtQuarantine ? recorded : null;
                    PurgeTargetInspection purgeInspection = InspectPurgeTarget(item.QuarantinePath, purgeExpected, item, verifyContentIfSameObject: true);
                    switch (purgeInspection.Kind)
                    {
                        case PurgeTargetKind.ConfirmedAbsent:
                            item.Status = QuarantineStatus.Purged;
                            purgeMessage = $"启动恢复：隔离位置已明确不存在原文件，补记为已永久删除；文件大小 {item.Size:N0} 字节。";
                            // Do NOT touch item.SourcePath in the file index: a new file B may now reside there.
                            break;
                        case PurgeTargetKind.OriginalObjectPresent:
                            item.Status = QuarantineStatus.Quarantined;
                            purgeMessage = "启动恢复：永久删除意图存在但原隔离对象仍在，已恢复为已隔离（未补做删除）。";
                            break;
                        case PurgeTargetKind.OccupiedByOtherObject:
                            item.Status = QuarantineStatus.NeedsReview;
                            purgeMessage = $"启动恢复：永久删除状态异常，隔离路径已被其他对象占位（{purgeInspection.Detail}），待核查；未标记为已永久删除，未补做删除。";
                            break;
                        default:
                            item.Status = QuarantineStatus.NeedsReview;
                            purgeMessage = $"启动恢复：无法检查隔离路径以确认删除结果（{purgeInspection.Detail}），待核查；未标记为已永久删除，未补做删除。";
                            break;
                    }

                    bool purgeChanged = purgeBefore != item.Status || !string.Equals(purgeMessage, item.Message, StringComparison.Ordinal);
                    if (purgeChanged)
                    {
                        item.Message = purgeMessage;
                        item.UpdatedAtUtc = DateTime.UtcNow;
                        await _quarantine.UpdateAsync(item, cancellationToken);
                        await LogAsync(item.SourcePath, FileOperationType.PermanentDelete,
                            item.Status switch
                            {
                                QuarantineStatus.Purged => OperationResultType.Success,
                                QuarantineStatus.NeedsReview => OperationResultType.QuarantineNeedsReview,
                                _ => OperationResultType.QuarantinePending
                            }, "启动恢复：" + purgeMessage);
                    }

                    switch (item.Status)
                    {
                        case QuarantineStatus.Quarantined: quarantined++; break;
                        case QuarantineStatus.Purged: break;
                        case QuarantineStatus.NeedsReview: needsReview++; break;
                        default: pending++; break;
                    }
                    continue;
                }

                EndState source = InspectEnd(item.SourcePath, recorded, item);
                EndState quarantinedEnd = InspectEnd(item.QuarantinePath, recorded, item);
                bool sourceExists = source.ExistsAsFile, quarantineExists = quarantinedEnd.ExistsAsFile;
                bool sourceMatches = source.Matches, quarantineMatches = quarantinedEnd.Matches;

                var before = item.Status;
                string message = item.Message ?? string.Empty;

                // A record that predates object identity is bound as soon as one end is verified by content.
                bool bound = false;
                if (!recorded.HasValue)
                {
                    FileObjectIdentity? learned = source.Matches ? source.Identity : quarantinedEnd.Matches ? quarantinedEnd.Identity : null;
                    if (learned.HasValue)
                    {
                        item.VolumeSerial = learned.Value.VolumeSerialHex;
                        item.FileId = learned.Value.FileIdHex;
                        item.IdentityProvenance = QuarantineIdentityProvenance.LegacyContentBound;
                        bound = true;
                        if (!message.Contains(LegacyBindingNote, StringComparison.Ordinal)) message += LegacyBindingNote;
                    }
                }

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

                bool stateChanged = before != item.Status || !string.Equals(message, item.Message, StringComparison.Ordinal);
                if (stateChanged || bound)
                {
                    item.Message = message;
                    item.UpdatedAtUtc = DateTime.UtcNow;
                    await _quarantine.UpdateAsync(item, cancellationToken);
                    if (stateChanged)
                    {
                        await LogAsync(item.SourcePath, FileOperationType.Quarantine,
                            item.Status switch
                            {
                                QuarantineStatus.Quarantined => OperationResultType.Success,
                                QuarantineStatus.Restored => OperationResultType.Success,
                                QuarantineStatus.Purged => OperationResultType.Success,
                                QuarantineStatus.Conflict => OperationResultType.QuarantineConflict,
                                QuarantineStatus.NeedsReview => OperationResultType.QuarantineNeedsReview,
                                _ => OperationResultType.QuarantinePending
                            }, "启动恢复：" + message);
                    }
                }

                switch (item.Status)
                {
                    case QuarantineStatus.Quarantined: quarantined++; break;
                    case QuarantineStatus.Restored: restored++; break;
                    case QuarantineStatus.Purged: break;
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

    private readonly record struct EndState(bool ExistsAsFile, bool Matches, FileObjectIdentity? Identity);

    /// <summary>
    /// Looks at one end of a record through an inspection handle. A directory or reparse point counts
    /// as absent, as File.Exists did before; anything that exists but cannot be verified never matches.
    /// With a recorded object identity the kernel file id must agree before the content is hashed.
    /// </summary>
    private EndState InspectEnd(string path, FileObjectIdentity? recorded, QuarantineItem item)
    {
        SafeFileHandle? handle;
        try { handle = _fileSystem.TryOpenForInspection(path); }
        catch (Exception) { return new EndState(true, false, null); }
        if (handle is null) return new EndState(false, false, null);

        using (handle)
        {
            try
            {
                FileObjectAttributes attributes = _fileSystem.GetAttributes(handle);
                if (attributes.IsDirectory || attributes.IsReparsePoint) return new EndState(false, false, null);

                FileObjectIdentity? identity = null;
                try { identity = _fileSystem.GetIdentity(handle); }
                catch (FileObjectException) { }

                if (recorded.HasValue && (!identity.HasValue || !identity.Value.IsSameObject(recorded.Value)))
                    return new EndState(true, false, null);

                string hash = _fileSystem.ComputeSha256(handle, out long size);
                bool matches = size == item.Size && string.Equals(hash, item.Sha256, StringComparison.OrdinalIgnoreCase);
                return new EndState(true, matches, matches ? identity : null);
            }
            catch (Exception)
            {
                // Unreadable content means the state is not safe to advance.
                return new EndState(true, false, null);
            }
        }
    }

    private enum PurgeTargetKind
    {
        ConfirmedAbsent,
        OriginalObjectPresent,
        OccupiedByOtherObject,
        Unverifiable
    }

    private readonly record struct PurgeTargetInspection(PurgeTargetKind Kind, string Detail);

    /// <summary>
    /// Inspects a quarantine path specifically to verify post-delete or PendingPurge status.
    /// Distinguishes confirmed absence, original object still present, another object occupying the path
    /// (including directories and reparse points), and unverifiable inspection failures (access denied,
    /// sharing conflicts, unreadable attributes/identity). Never treats errors, directories, or reparse
    /// points as proof of deletion.
    /// </summary>
    private PurgeTargetInspection InspectPurgeTarget(string path, FileObjectIdentity? recorded, QuarantineItem item, bool verifyContentIfSameObject)
    {
        SafeFileHandle? handle;
        try
        {
            handle = _fileSystem.TryOpenForInspection(path);
        }
        catch (FileObjectException ex) when (ex.IsSharingViolation)
        {
            return new PurgeTargetInspection(PurgeTargetKind.Unverifiable, $"无法检查隔离路径（共享冲突，{ex.CodeText}）");
        }
        catch (FileObjectException ex) when (ex.Status == 5 || ex.IsDeletePending)
        {
            return new PurgeTargetInspection(PurgeTargetKind.Unverifiable, $"无法检查隔离路径（访问被拒绝或句柄仍待释放，{ex.CodeText}）");
        }
        catch (UnauthorizedAccessException ex)
        {
            return new PurgeTargetInspection(PurgeTargetKind.Unverifiable, $"无法检查隔离路径（访问被拒绝：{ex.Message}）");
        }
        catch (Exception ex)
        {
            return new PurgeTargetInspection(PurgeTargetKind.Unverifiable, $"无法检查隔离路径（{Describe(ex)}）");
        }

        if (handle is null)
        {
            if (recorded is null || !recorded.Value.IsValid)
            {
                return new PurgeTargetInspection(PurgeTargetKind.Unverifiable,
                    "记录缺少完整且有效的持久化对象标识，无法核验永久删除状态");
            }
            return new PurgeTargetInspection(PurgeTargetKind.ConfirmedAbsent, "隔离位置已明确不存在该对象");
        }

        using (handle)
        {
            FileObjectAttributes attributes;
            try { attributes = _fileSystem.GetAttributes(handle); }
            catch (Exception ex)
            {
                return new PurgeTargetInspection(PurgeTargetKind.Unverifiable, $"无法读取隔离路径属性（{Describe(ex)}）");
            }

            if (attributes.IsReparsePoint)
                return new PurgeTargetInspection(PurgeTargetKind.OccupiedByOtherObject, "隔离路径当前为重解析点或链接（非原隔离文件）");

            if (attributes.IsDirectory)
                return new PurgeTargetInspection(PurgeTargetKind.OccupiedByOtherObject, "隔离路径当前为目录（非原隔离文件）");

            if (recorded is not { } expected || !expected.IsValid)
            {
                return new PurgeTargetInspection(PurgeTargetKind.Unverifiable,
                    "记录缺少完整且有效的持久化对象标识，无法核验隔离路径对象身份");
            }

            FileObjectIdentity actual;
            try { actual = _fileSystem.GetIdentity(handle); }
            catch (Exception ex)
            {
                return new PurgeTargetInspection(PurgeTargetKind.Unverifiable, $"无法读取隔离路径对象标识（{Describe(ex)}）");
            }

            if (!actual.IsValid)
                return new PurgeTargetInspection(PurgeTargetKind.Unverifiable, "读取到的隔离路径对象标识无效，无法确认删除结果");

            if (!actual.IsSameObject(expected))
                return new PurgeTargetInspection(PurgeTargetKind.OccupiedByOtherObject, "隔离路径已被其他文件对象占位（对象标识与原隔离记录不一致）");

            try
            {
                string finalPath = _fileSystem.GetFinalPath(handle);
                if (!VerifiedFileMove.PathsEqual(finalPath, path))
                    return new PurgeTargetInspection(PurgeTargetKind.OccupiedByOtherObject, $"隔离路径实际解析为“{finalPath}”（可能存在重解析点或链接）");
            }
            catch (Exception ex)
            {
                return new PurgeTargetInspection(PurgeTargetKind.Unverifiable, $"无法核验隔离路径最终解析位置（{Describe(ex)}）");
            }

            if (verifyContentIfSameObject)
            {
                try
                {
                    string hash = _fileSystem.ComputeSha256(handle, out long size);
                    if (size != item.Size || !string.Equals(hash, item.Sha256, StringComparison.OrdinalIgnoreCase))
                        return new PurgeTargetInspection(PurgeTargetKind.Unverifiable, "原隔离对象仍在但内容与记录不一致");
                }
                catch (Exception ex)
                {
                    string reason = FileObjectException.IsSharingConflict(ex)
                        ? $"共享冲突，{Describe(ex)}"
                        : Describe(ex);
                    return new PurgeTargetInspection(PurgeTargetKind.Unverifiable, $"无法读取原隔离对象内容（{reason}）");
                }
            }

            return new PurgeTargetInspection(PurgeTargetKind.OriginalObjectPresent, "原隔离文件对象仍然存在");
        }
    }

    // Asks the kernel where the object is after a failed rename call; a failed call normally leaves it in place.
    private static bool MovedAnyway(VerifiedFileMove move, string expectedPath)
    {
        try { move.RefreshFinalPath(); }
        catch (Exception) { return false; }
        return VerifiedFileMove.PathsEqual(move.FinalPath, expectedPath);
    }

    private static string OpenFailure(Exception ex)
    {
        if (ex is FileObjectException failure)
        {
            if (failure.IsNotFound) return "文件不存在。";
            if (failure.IsSharingViolation) return "文件正被其他进程占用（共享冲突）；未移入隔离区，文件保留在原位。";
            if (failure.IsIdentityUnsupported)
                return "该卷的文件系统不提供稳定的对象标识，无法保证重启后的身份核对；未移入隔离区，文件保留在原位。";
            return $"无法以重命名所需的访问权打开文件（{failure.CodeText}）；未移入隔离区，文件保留在原位。";
        }
        return $"无法打开文件：{ex.Message}；未移入隔离区，文件保留在原位。";
    }

    private static string Describe(Exception ex)
        => ex is FileObjectException failure ? $"{failure.Message}（{failure.CodeText}）" : $"{ex.Message}；";

    private async Task<QuarantineOutcome> ReviewAsync(QuarantineItem item, string message, CancellationToken ct, FileOperationType operation = FileOperationType.Restore)
    {
        item.Status = QuarantineStatus.NeedsReview;
        item.Message = message;
        item.UpdatedAtUtc = DateTime.UtcNow;
        await _quarantine.UpdateAsync(item, ct);
        await LogAsync(item.SourcePath, operation, OperationResultType.QuarantineNeedsReview, item.Message);
        return new QuarantineOutcome(QuarantineStatus.NeedsReview, item.Message, item);
    }

    private async Task<QuarantineOutcome> ConflictAsync(QuarantineItem item, string message, CancellationToken ct)
    {
        item.Status = QuarantineStatus.Conflict;
        item.Message = message;
        item.UpdatedAtUtc = DateTime.UtcNow;
        await _quarantine.UpdateAsync(item, ct);
        await LogAsync(item.SourcePath, FileOperationType.Restore, OperationResultType.QuarantineConflict, item.Message);
        return new QuarantineOutcome(QuarantineStatus.Conflict, item.Message, item);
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
}
