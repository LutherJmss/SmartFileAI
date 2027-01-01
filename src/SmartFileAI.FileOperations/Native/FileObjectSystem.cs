using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SmartFileAI.Core.Models;

namespace SmartFileAI.FileOperations.Native;

/// <summary>A policy violation found while validating an open handle. The file is untouched.</summary>
internal sealed class MoveRejectedException : Exception
{
    public MoveRejectedException(string reason) : base(reason) { }
}

/// <summary>
/// A failed kernel call. Status is either a Win32 error code (file opens, identity queries) or an
/// NTSTATUS (rename). Sharing violations and name collisions are recognised for both encodings.
/// </summary>
internal sealed class FileObjectException : IOException
{
    public FileObjectException(string message, int status, Exception? inner = null) : base(message, inner) => Status = status;

    public int Status { get; }

    private const int StatusSharingViolation = unchecked((int)0xC0000043);
    private const int StatusDeletePending = unchecked((int)0xC0000056);
    private const int StatusObjectNameCollision = unchecked((int)0xC0000035);
    private const int StatusNotSameDevice = unchecked((int)0xC00000D4);

    public bool IsSharingViolation => Status is 32 or 33 or StatusSharingViolation;
    public bool IsNameCollision => Status is 183 or 80 or StatusObjectNameCollision;
    public bool IsNotSameDevice => Status is 17 or StatusNotSameDevice;
    public bool IsDeletePending => Status is 5 or StatusDeletePending;
    public bool IsNotFound => Status is 2 or 3;
    /// <summary>ERROR_INVALID_PARAMETER / ERROR_NOT_SUPPORTED / ERROR_INVALID_FUNCTION: the file system has no 128-bit file id.</summary>
    public bool IsIdentityUnsupported => Status is 87 or 50 or 1;

    public static bool IsSharingConflict(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is FileObjectException fileObject && fileObject.IsSharingViolation) return true;
            if (current is Win32Exception win32 && win32.NativeErrorCode is 32 or 33) return true;
        }
        return false;
    }

    public static bool IsCollision(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is FileObjectException { IsNameCollision: true }) return true;
        return false;
    }

    /// <summary>Printable code for logs and the UI: a Win32 error for opens and identity queries, the NTSTATUS for renames.</summary>
    public string CodeText => Status >= 0 ? $"Win32={Status}" : $"NTSTATUS=0x{Status:X8}";
}

internal readonly record struct FileObjectAttributes(bool IsDirectory, bool IsReparsePoint);

/// <summary>Kernel-level file object operations used by the quarantine move.</summary>
internal interface IFileObjectSystem
{
    /// <summary>
    /// Opens a regular file for a rename. The handle carries DELETE access and shares reading only:
    /// while it is held no other process can open the object for writing or deletion, so the object
    /// cannot be modified, removed or replaced between validation and rename. A final reparse point
    /// is opened itself instead of being followed.
    /// </summary>
    SafeFileHandle OpenFileForRename(string path);

    /// <summary>
    /// Opens a directory without following a final reparse point. The handle shares read and write
    /// but not delete, so the directory cannot be renamed or deleted while held, and it can serve
    /// as the root of a relative rename.
    /// </summary>
    SafeFileHandle OpenDirectory(string path);

    /// <summary>Opens whatever is at the path for inspection, sharing everything; null when nothing is there.</summary>
    SafeFileHandle? TryOpenForInspection(string path);

    FileObjectIdentity GetIdentity(SafeFileHandle handle);
    FileObjectAttributes GetAttributes(SafeFileHandle handle);

    /// <summary>Normalized path the kernel reports for the object behind the handle.</summary>
    string GetFinalPath(SafeFileHandle handle);

    string ComputeSha256(SafeFileHandle handle, out long size);

    /// <summary>
    /// Renames the object held by <paramref name="file"/> to <paramref name="leafName"/> inside the
    /// directory held by <paramref name="targetDirectory"/>. Same volume only, never replaces an
    /// existing name, and never falls back to a path string, a copy or a Shell call.
    /// </summary>
    void RenameInto(SafeFileHandle file, SafeFileHandle targetDirectory, string leafName);

    /// <summary>
    /// Marks the already-opened and verified file object for deletion on handle close via
    /// NtSetInformationFile(FileDispositionInformation). Never resolves a path string.
    /// </summary>
    void DeleteByHandle(SafeFileHandle file);
}

internal sealed class WindowsFileObjectSystem : IFileObjectSystem
{
    public static WindowsFileObjectSystem Instance { get; } = new();

    private const uint DELETE = 0x00010000, GENERIC_READ = 0x80000000, FILE_READ_ATTRIBUTES = 0x80, SYNCHRONIZE = 0x00100000;
    // FILE_LIST_DIRECTORY and FILE_READ_DATA share the bit, so one mask reads file data and lists directories.
    private const uint FILE_LIST_DIRECTORY = 0x0001, FILE_TRAVERSE = 0x0020;
    private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, FILE_SHARE_DELETE = 4;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000, FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_FLAG_SEQUENTIAL_SCAN = 0x08000000;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x10, FILE_ATTRIBUTE_REPARSE_POINT = 0x400;
    private const int FileIdInfoClass = 18, FileRenameInformationClass = 10, FileDispositionInformationClass = 13;
    private const int ErrorFileNotFound = 2, ErrorPathNotFound = 3;
    private const int RenameInfoHeaderSize = 20;   // x64: Flags@0, RootDirectory@8, FileNameLength@16, FileName@20
    private const int RenameInfoMinimumSize = 24;  // sizeof(FILE_RENAME_INFO) on x64

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_ID_128
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] Identifier;
    }

    // winbase.h layout, identical on x86 and x64: 24 bytes.
    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_ID_INFO
    {
        public ulong VolumeSerialNumber;
        public FILE_ID_128 FileId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint LowDateTime, HighDateTime;
    }

    // winbase.h layout, natural packing: 52 bytes on every architecture.
    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_STATUS_BLOCK
    {
        public IntPtr Status;
        public UIntPtr Information;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr securityAttributes, uint disposition, uint flags, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out FILE_ID_INFO info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out BY_HANDLE_FILE_INFORMATION info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationFile(SafeFileHandle handle, out IO_STATUS_BLOCK ioStatusBlock, IntPtr buffer, uint length, int informationClass);

    public SafeFileHandle OpenFileForRename(string path)
        => Open(path, GENERIC_READ | DELETE | FILE_READ_ATTRIBUTES | SYNCHRONIZE, FILE_SHARE_READ,
            FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_SEQUENTIAL_SCAN);

    public SafeFileHandle OpenFileForIdentity(string path)
        => Open(path, FILE_READ_ATTRIBUTES | SYNCHRONIZE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_SEQUENTIAL_SCAN);

    public SafeFileHandle OpenDirectory(string path)
        => Open(path, FILE_LIST_DIRECTORY | FILE_TRAVERSE | FILE_READ_ATTRIBUTES | SYNCHRONIZE,
            FILE_SHARE_READ | FILE_SHARE_WRITE, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT);

    public SafeFileHandle? TryOpenForInspection(string path)
    {
        IntPtr raw = CreateFileW(path, FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES | SYNCHRONIZE,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero, OPEN_EXISTING,
            FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_SEQUENTIAL_SCAN, IntPtr.Zero);
        if (raw != IntPtr.Zero && raw != new IntPtr(-1)) return new SafeFileHandle(raw, true);
        int error = Marshal.GetLastWin32Error();
        return error is ErrorFileNotFound or ErrorPathNotFound ? null : throw Failed("打开", path, error);
    }

    public FileObjectIdentity GetIdentity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, FileIdInfoClass, out FILE_ID_INFO info, (uint)Marshal.SizeOf<FILE_ID_INFO>()))
            throw Failed("读取对象标识", string.Empty, Marshal.GetLastWin32Error());
        return new FileObjectIdentity(info.VolumeSerialNumber, Convert.ToHexString(info.FileId.Identifier));
    }

    public FileObjectAttributes GetAttributes(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out BY_HANDLE_FILE_INFORMATION info))
            throw Failed("读取文件属性", string.Empty, Marshal.GetLastWin32Error());
        return new FileObjectAttributes(
            (info.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0,
            (info.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0);
    }

    public string GetFinalPath(SafeFileHandle handle)
    {
        var builder = new StringBuilder(1024);
        uint length = GetFinalPathNameByHandleW(handle, builder, (uint)builder.Capacity, 0);
        if (length == 0) throw Failed("解析最终路径", string.Empty, Marshal.GetLastWin32Error());
        if (length > builder.Capacity)
        {
            builder = new StringBuilder((int)length + 1);
            length = GetFinalPathNameByHandleW(handle, builder, (uint)builder.Capacity, 0);
            if (length == 0) throw Failed("解析最终路径", string.Empty, Marshal.GetLastWin32Error());
        }
        string path = builder.ToString();
        // FILE_NAME_NORMALIZED | VOLUME_NAME_DOS yields \\?\E:\dir\name for drive-letter volumes.
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    public string ComputeSha256(SafeFileHandle handle, out long size)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            long length = RandomAccess.GetLength(handle);
            long offset = 0;
            while (offset < length)
            {
                int read = RandomAccess.Read(handle, buffer, offset);
                if (read <= 0) break;
                hash.AppendData(buffer, 0, read);
                offset += read;
            }
            size = length;
            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    public void RenameInto(SafeFileHandle file, SafeFileHandle targetDirectory, string leafName)
    {
        if (string.IsNullOrEmpty(leafName) || leafName.IndexOfAny(new[] { '\\', '/' }) >= 0)
            throw new ArgumentException("Rename target must be a bare leaf name.", nameof(leafName));

        // The name is stored in FileNameLength bytes and terminated, so the buffer is never read past its end.
        byte[] name = Encoding.Unicode.GetBytes(leafName + "\0");
        int size = Math.Max(RenameInfoMinimumSize, RenameInfoHeaderSize + name.Length);
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.Copy(new byte[size], 0, buffer, size);
            Marshal.WriteInt32(buffer, 0, 0);                                               // ReplaceIfExists = FALSE
            Marshal.WriteIntPtr(buffer, 8, targetDirectory.DangerousGetHandle());            // RootDirectory
            Marshal.WriteInt32(buffer, 16, name.Length - 2);                                // FileNameLength
            Marshal.Copy(name, 0, buffer + RenameInfoHeaderSize, name.Length);

            int status = NtSetInformationFile(file, out IO_STATUS_BLOCK _, buffer, (uint)size, FileRenameInformationClass);
            if (status < 0)
                throw new FileObjectException($"按句柄重命名失败（NTSTATUS=0x{status:X8}）。", status);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void DeleteByHandle(SafeFileHandle file)
    {
        IntPtr buffer = Marshal.AllocHGlobal(1);
        try
        {
            Marshal.WriteByte(buffer, 0, 1); // FILE_DISPOSITION_INFORMATION.DeleteFile = TRUE
            int status = NtSetInformationFile(file, out IO_STATUS_BLOCK _, buffer, 1, FileDispositionInformationClass);
            if (status < 0)
                throw new FileObjectException($"按句柄标记删除失败（NTSTATUS=0x{status:X8}）。", status);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static SafeFileHandle Open(string path, uint access, uint share, uint flags)
    {
        IntPtr raw = CreateFileW(path, access, share, IntPtr.Zero, OPEN_EXISTING, flags, IntPtr.Zero);
        int error = Marshal.GetLastWin32Error();
        if (raw == IntPtr.Zero || raw == new IntPtr(-1))
            throw Failed("打开", path, error);
        return new SafeFileHandle(raw, true);
    }

    private static FileObjectException Failed(string action, string path, int error)
        => new(string.IsNullOrEmpty(path) ? $"{action}失败（Win32={error}）。" : $"{action} '{path}' 失败（Win32={error}）。", error);
}
