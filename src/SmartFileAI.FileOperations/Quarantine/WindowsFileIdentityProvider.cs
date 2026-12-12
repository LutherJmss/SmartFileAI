using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models;
using SmartFileAI.FileOperations.Native;

namespace SmartFileAI.FileOperations.Quarantine;

public sealed class WindowsFileIdentityProvider : IFileIdentityProvider, IScanIdentityReader
{
    public FileObjectIdentity GetCurrentIdentity(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);
        var fileSystem = WindowsFileObjectSystem.Instance;
        using var handle = fileSystem.OpenFileForIdentity(fullPath);
        var attributes = fileSystem.GetAttributes(handle);
        if (attributes.IsDirectory || attributes.IsReparsePoint
            || !VerifiedFileMove.PathsEqual(fileSystem.GetFinalPath(handle), fullPath))
            throw new InvalidDataException("目标不是输入路径上的普通文件对象。");
        var identity = fileSystem.GetIdentity(handle);
        return identity.IsValid ? identity : throw new InvalidDataException("无法取得有效文件对象标识。");
    }

    /// <summary>
    /// Returns null whenever no valid id can be read. The open requests attribute access only and shares
    /// everything, so files that are open elsewhere, or that the user can read but not delete, still get an identity.
    /// </summary>
    public FileObjectIdentity? TryReadIdentity(FileInfo file)
    {
        try { return GetCurrentIdentity(file.FullName); }
        catch (Exception ex) when (ex is FileObjectException or MoveRejectedException or InvalidDataException
            or UnauthorizedAccessException) { return null; }
    }
}
