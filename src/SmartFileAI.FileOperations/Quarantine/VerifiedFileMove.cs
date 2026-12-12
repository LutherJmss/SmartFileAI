using Microsoft.Win32.SafeHandles;
using SmartFileAI.Core.Models;
using SmartFileAI.FileOperations.Native;

namespace SmartFileAI.FileOperations.Quarantine;

/// <summary>
/// One verified file-object move, shared by the quarantine and the restore direction.
/// The source object is opened once and the same handle carries validation, content hashing,
/// the rename and the post-move check, so no path is ever resolved twice. The target is addressed
/// relative to a held directory handle whose real path and volume are checked first.
/// </summary>
internal sealed class VerifiedFileMove : IDisposable
{
    private readonly IFileObjectSystem _fileSystem;
    private readonly SafeFileHandle _file;
    private SafeFileHandle? _targetDirectory;

    private VerifiedFileMove(IFileObjectSystem fileSystem, SafeFileHandle file, string sourcePath, FileObjectIdentity? identity, string finalPath)
    {
        _fileSystem = fileSystem;
        _file = file;
        SourcePath = sourcePath;
        Identity = identity;
        FinalPath = finalPath;
    }

    /// <summary>Normalized path the object was opened from.</summary>
    public string SourcePath { get; }

    /// <summary>Path the kernel reports for the object. It follows the object through a rename.</summary>
    public string FinalPath { get; private set; }

    /// <summary>
    /// Kernel identity of the object. Null only for a record that predates object identity
    /// (<see cref="Open"/> with requireIdentity false) on a volume whose file system has no file ids.
    /// </summary>
    public FileObjectIdentity? Identity { get; }

    public long Size { get; private set; }
    public string Sha256 { get; private set; } = string.Empty;
    public bool ContentRead { get; private set; }
    public FileObjectIdentity GetIdentity() => Identity ?? throw new MoveRejectedException("无法取得有效文件对象标识。");

    /// <summary>Path the object is expected to occupy after the rename.</summary>
    public string ExpectedFinalPath { get; private set; } = string.Empty;

    /// <summary>
    /// Opens the object at <paramref name="path"/> and validates the handle itself: a regular file,
    /// not a reparse point, and the kernel confirms that the name really resolves to this object.
    /// Throws <see cref="MoveRejectedException"/> when a check fails, <see cref="FileObjectException"/>
    /// for a failed kernel call (sharing violation, access denied, not found, no file id on this file system).
    /// </summary>
    public static VerifiedFileMove Open(IFileObjectSystem fileSystem, string path, bool requireIdentity)
    {
        SafeFileHandle handle = fileSystem.OpenFileForRename(path);
        try
        {
            FileObjectAttributes attributes = fileSystem.GetAttributes(handle);
            if (attributes.IsDirectory) throw new MoveRejectedException("目标是目录，不是普通文件。");
            if (attributes.IsReparsePoint) throw new MoveRejectedException("目标是重解析点或链接。");

            string finalPath = fileSystem.GetFinalPath(handle);
            if (!PathsEqual(finalPath, path))
                throw new MoveRejectedException($"路径实际解析为“{finalPath}”，与输入不一致（可能含重解析点或别名）。");

            FileObjectIdentity? identity;
            try { identity = fileSystem.GetIdentity(handle); }
            catch (FileObjectException ex) when (ex.IsIdentityUnsupported && !requireIdentity)
            {
                // A record that predates object identity keeps its content-only verification.
                identity = null;
            }

            return new VerifiedFileMove(fileSystem, handle, path, identity, finalPath);
        }
        catch { handle.Dispose(); throw; }
    }

    /// <summary>Reads the whole object through the held handle. No other writer can be open at this time.</summary>
    public void ReadContent()
    {
        Sha256 = _fileSystem.ComputeSha256(_file, out long size);
        Size = size;
        ContentRead = true;
    }

    public bool ContentMatches(long size, string sha256)
        => ContentRead && Size == size && string.Equals(Sha256, sha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Opens the directory that will receive the object and validates it: a real directory on this
    /// handle, not a reparse point, at the path the caller built, and on the object's volume.
    /// The handle stays open without delete sharing, so the directory cannot be renamed, deleted or
    /// replaced before the rename lands.
    /// </summary>
    public void SetTarget(string directoryPath, string expectedFinalPath)
    {
        SafeFileHandle directory = _fileSystem.OpenDirectory(directoryPath);
        try
        {
            FileObjectAttributes attributes = _fileSystem.GetAttributes(directory);
            if (!attributes.IsDirectory) throw new MoveRejectedException("目标父位置不是目录。");
            if (attributes.IsReparsePoint) throw new MoveRejectedException("目标父目录是重解析点或链接。");

            string actual = _fileSystem.GetFinalPath(directory);
            if (!PathsEqual(actual, directoryPath))
                throw new MoveRejectedException($"目标父目录实际解析为“{actual}”，与预期不一致。");

            FileObjectIdentity? directoryIdentity = null;
            try { directoryIdentity = _fileSystem.GetIdentity(directory); }
            catch (FileObjectException ex) when (ex.IsIdentityUnsupported && Identity is null) { }

            if (Identity is { } objectIdentity && directoryIdentity is { } targetIdentity
                && !objectIdentity.IsSameVolume(targetIdentity))
                throw new MoveRejectedException("目标目录不在源文件所在卷。");

            ExpectedFinalPath = expectedFinalPath;
            _targetDirectory = directory;
        }
        catch { directory.Dispose(); throw; }
    }

    /// <summary>Renames the held object into the held target directory. Never replaces an existing name.</summary>
    public void Rename()
    {
        if (_targetDirectory is null) throw new InvalidOperationException("The target directory is not set.");
        _fileSystem.RenameInto(_file, _targetDirectory, Path.GetFileName(ExpectedFinalPath));
        FinalPath = _fileSystem.GetFinalPath(_file);
    }

    /// <summary>
    /// Marks the already-verified object behind this handle for deletion on handle close (R6.4).
    /// Must only be called after identity and content verification have succeeded.
    /// </summary>
    public void DeleteObject()
    {
        _fileSystem.DeleteByHandle(_file);
    }

    /// <summary>Asks the kernel where the object is now; used after a failed rename call.</summary>
    public void RefreshFinalPath() => FinalPath = _fileSystem.GetFinalPath(_file);

    /// <summary>
    /// After the rename: the expected path must open as the very object that was moved. With a kernel
    /// file id the identity is compared directly; without one the content read through the held
    /// handle is compared with the content at the target path.
    /// </summary>
    public bool TargetHoldsMovedObject()
    {
        if (!PathsEqual(FinalPath, ExpectedFinalPath)) return false;
        SafeFileHandle? reopened = _fileSystem.TryOpenForInspection(ExpectedFinalPath);
        if (reopened is null) return false;
        using (reopened)
        {
            FileObjectAttributes attributes = _fileSystem.GetAttributes(reopened);
            if (attributes.IsDirectory || attributes.IsReparsePoint) return false;

            if (Identity is { } moved)
            {
                FileObjectIdentity? there;
                try { there = _fileSystem.GetIdentity(reopened); }
                catch (FileObjectException) { return false; }
                return there is { } actual && moved.IsSameObject(actual);
            }

            if (!ContentRead) ReadContent();
            string hash = _fileSystem.ComputeSha256(reopened, out long size);
            return size == Size && string.Equals(hash, Sha256, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static bool PathsEqual(string left, string right)
        => string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string path) => path.TrimEnd('\\', '/').Replace('/', '\\');

    public void Dispose()
    {
        _targetDirectory?.Dispose();
        _file.Dispose();
    }
}
