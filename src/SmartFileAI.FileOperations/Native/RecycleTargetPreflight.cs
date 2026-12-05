using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace SmartFileAI.FileOperations.Native;

public enum RecycleTargetKind
{
    Supported,
    SubstMapping,
    NetworkRedirector,
    NonDriveRootVolume,
    UnsupportedDriveType,
    InspectionFailed,
    RecycleBinDisabled,
    FileExceedsCapacity,
    PolicyUnknown
}

/// <summary>
/// Result of the pre-flight checks. A target is only supported when the OS can identify a
/// drive-letter root backed by a local hard-disk volume with an available per-volume Recycle Bin.
/// </summary>
public sealed record RecycleTargetAssessment(
    bool IsSupported,
    RecycleTargetKind Kind,
    string Reason,
    string? VolumePath = null,
    string? DevicePath = null)
{
    public static RecycleTargetAssessment Supported(string volumePath, string devicePath)
        => new(true, RecycleTargetKind.Supported,
            "目标卷为本地固定卷，具备可用的按卷回收站。", volumePath, devicePath);

    public static RecycleTargetAssessment Rejected(RecycleTargetKind kind, string reason)
        => new(false, kind, reason);
}

/// <summary>
/// Per-volume Recycle Bin policy read from the Explorer BitBucket registry key. This is a
/// pre-deletion signal used to reject files that the bin is configured not to accept. It is
/// not a formal Shell guarantee; it complements, and does not replace, PreDeleteItem.
/// </summary>
public sealed record RecycleBinPolicy(bool IsKnown, bool NukeOnDelete, long MaxCapacityBytes, string Reason)
{
    public static RecycleBinPolicy Known(bool nukeOnDelete, long maxCapacityBytes, string reason)
        => new(true, nukeOnDelete, maxCapacityBytes, reason);

    public static RecycleBinPolicy Unknown(string reason)
        => new(false, false, 0, reason);
}

/// <summary>
/// Decides BEFORE any side-effecting Shell call whether "move to Recycle Bin" can be proven.
/// Aggregate recycle-bin statistics, an HRESULT alone, or the original path disappearing are
/// not proof that the item entered the Recycle Bin. This class therefore rejects aliases
/// (subst), non-drive roots (mount points), network redirectors, removable media and any target
/// whose volume cannot be inspected. On rejection the original file is untouched.
/// </summary>
public static class RecycleTargetPreflight
{
    private const uint DRIVE_UNKNOWN = 0;
    private const uint DRIVE_NO_ROOT_DIR = 1;
    private const uint DRIVE_REMOVABLE = 2;
    private const uint DRIVE_FIXED = 3;
    private const uint DRIVE_REMOTE = 4;
    private const uint DRIVE_CDROM = 5;
    private const uint DRIVE_RAMDISK = 6;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string lpDeviceName, StringBuilder lpTargetPath, int ucchBuffer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathName(string lpszFileName, StringBuilder lpszVolumePathName, int cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string lpszVolumeMountPoint, StringBuilder lpszVolumeName, int cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetDriveType(string lpRootPathName);

    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public uint cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHQueryRecycleBin(string pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    /// <summary>
    /// Volume-only subset used by the quarantine service. It deliberately does not inspect the
    /// Recycle Bin policy: quarantine is a same-volume rename, not a Recycle Bin delete.
    /// </summary>
    internal static RecycleTargetAssessment AssessVolumeOnly(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.InspectionFailed, "目标路径为空。");

        string normalized;
        try { normalized = Path.GetFullPath(fullPath); }
        catch (Exception ex)
        {
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.InspectionFailed,
                $"无法规范化目标路径：{ex.Message}");
        }

        string? root = Path.GetPathRoot(normalized);
        if (string.IsNullOrEmpty(root) || root.Length != 3 ||
            !char.IsAsciiLetter(root[0]) || root[1] != ':' ||
            (root[2] != Path.DirectorySeparatorChar && root[2] != Path.AltDirectorySeparatorChar))
        {
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.NonDriveRootVolume,
                $"目标不在盘符根卷上（root='{root}'），无法可靠确认卷身份。");
        }

        string driveRoot = root.Substring(0, 2) + "\\";
        uint driveType = GetDriveType(driveRoot);
        if (driveType == DRIVE_REMOTE)
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.NetworkRedirector, "目标位于网络重定向驱动器。");
        if (driveType == DRIVE_REMOVABLE)
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.UnsupportedDriveType, "目标位于可移动卷。");
        if (driveType != DRIVE_FIXED)
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.UnsupportedDriveType, $"目标卷类型为 {driveType}，不是本地固定卷。");

        var deviceBuffer = new StringBuilder(1024);
        uint deviceLength = QueryDosDevice(driveRoot.Substring(0, 2), deviceBuffer, deviceBuffer.Capacity);
        if (deviceLength == 0)
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.InspectionFailed,
                $"QueryDosDevice 失败（Win32={Marshal.GetLastWin32Error()}）。");

        string devicePath = deviceBuffer.ToString();
        if (devicePath.StartsWith(@"\??\", StringComparison.Ordinal) ||
            devicePath.StartsWith(@"\\??\", StringComparison.Ordinal))
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.SubstMapping, $"检测到 subst/别名映射（{devicePath}）。");

        if (devicePath.Contains("LanmanRedirector", StringComparison.OrdinalIgnoreCase) ||
            devicePath.Contains("WebDav", StringComparison.OrdinalIgnoreCase) ||
            devicePath.Contains(@"\Device\Mup", StringComparison.OrdinalIgnoreCase))
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.NetworkRedirector, $"目标卷是网络重定向器（{devicePath}）。");

        if (!devicePath.StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase))
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.UnsupportedDriveType, $"卷设备路径 '{devicePath}' 不是本地硬盘卷。");

        var volumeBuffer = new StringBuilder(1024);
        if (!GetVolumePathName(normalized, volumeBuffer, volumeBuffer.Capacity))
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.InspectionFailed,
                $"GetVolumePathName 失败（Win32={Marshal.GetLastWin32Error()}）。");

        string volumePath = volumeBuffer.ToString();
        if (!string.Equals(volumePath.TrimEnd('\\', '/'), driveRoot.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.NonDriveRootVolume,
                $"目标卷挂载点为 '{volumePath}'，不是盘符根卷 '{driveRoot}'。");

        return RecycleTargetAssessment.Supported(volumePath, devicePath);
    }

    public static RecycleTargetAssessment Assess(string fullPath)
        => Assess(fullPath, ReadRecycleBinPolicy);

    internal static RecycleTargetAssessment Assess(string fullPath, Func<string, RecycleBinPolicy> policyProvider)
    {
        ArgumentNullException.ThrowIfNull(policyProvider);

        if (string.IsNullOrWhiteSpace(fullPath))
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.InspectionFailed,
                "目标路径为空，无法确认回收站归属，未执行删除。");

        string normalized;
        try
        {
            normalized = Path.GetFullPath(fullPath);
        }
        catch (Exception ex)
        {
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.InspectionFailed,
                $"无法规范化目标路径：{ex.Message}，未执行删除。");
        }

        string? root = Path.GetPathRoot(normalized);
        if (string.IsNullOrEmpty(root) || root.Length != 3 ||
            !char.IsAsciiLetter(root[0]) || root[1] != ':' ||
            (root[2] != Path.DirectorySeparatorChar && root[2] != Path.AltDirectorySeparatorChar))
        {
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.NonDriveRootVolume,
                $"目标不在盘符根卷上（root='{root}'），无法可靠确认回收站归属，未执行删除。");
        }

        string driveRoot = root.Substring(0, 2) + "\\";

        uint driveType = GetDriveType(driveRoot);
        if (driveType == DRIVE_REMOTE)
        {
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.NetworkRedirector,
                "目标位于网络重定向驱动器，回收站行为不可靠，未执行删除。");
        }
        if (driveType == DRIVE_REMOVABLE)
        {
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.UnsupportedDriveType,
                "目标位于可移动卷，无法可靠确认按卷回收站，未执行删除。");
        }
        if (driveType != DRIVE_FIXED)
        {
            string typeText = driveType switch
            {
                DRIVE_UNKNOWN => "未知",
                DRIVE_NO_ROOT_DIR => "无根目录",
                DRIVE_CDROM => "光盘",
                DRIVE_RAMDISK => "内存盘",
                _ => driveType.ToString()
            };
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.UnsupportedDriveType,
                $"目标卷类型为“{typeText}”，不是受支持的本地固定卷，未执行删除。");
        }

        // subst creates a DOS device alias such as "\??\E:\some\dir". A normal volume maps to
        // "\Device\HarddiskVolumeN". Reject aliases before the Shell can act on the target path.
        var deviceBuffer = new StringBuilder(1024);
        uint deviceLength = QueryDosDevice(driveRoot.Substring(0, 2), deviceBuffer, deviceBuffer.Capacity);
        if (deviceLength == 0)
        {
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.InspectionFailed,
                $"QueryDosDevice 失败（Win32={Marshal.GetLastWin32Error()}），无法确认是否为 subst/别名，未执行删除。");
        }

        string devicePath = deviceBuffer.ToString();
        if (devicePath.StartsWith(@"\??\", StringComparison.Ordinal) ||
            devicePath.StartsWith(@"\\??\", StringComparison.Ordinal))
        {
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.SubstMapping,
                $"检测到 subst/别名映射（{devicePath}），拒绝在底层卷上执行有副作用的删除；原文件已保留。");
        }
        if (devicePath.Contains("LanmanRedirector", StringComparison.OrdinalIgnoreCase) ||
            devicePath.Contains("WebDav", StringComparison.OrdinalIgnoreCase) ||
            devicePath.Contains(@"\Device\Mup", StringComparison.OrdinalIgnoreCase))
        {
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.NetworkRedirector,
                $"目标卷设备路径为网络重定向器（{devicePath}），未执行删除。");
        }
        if (!devicePath.StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase))
        {
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.UnsupportedDriveType,
                $"卷设备路径 '{devicePath}' 不是本地硬盘卷，未执行删除。");
        }

        // A volume mounted into a folder (no drive letter) has an uncertain Recycle Bin owner.
        var volumeBuffer = new StringBuilder(1024);
        if (!GetVolumePathName(normalized, volumeBuffer, volumeBuffer.Capacity))
        {
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.InspectionFailed,
                $"GetVolumePathName 失败（Win32={Marshal.GetLastWin32Error()}），无法确认卷根，未执行删除。");
        }

        string volumePath = volumeBuffer.ToString();
        if (!string.Equals(volumePath.TrimEnd('\\', '/'), driveRoot.TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase))
        {
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.NonDriveRootVolume,
                $"目标卷挂载点为 '{volumePath}'，不是盘符根卷 '{driveRoot}'；无法可靠确认回收站归属，未执行删除。");
        }

        var info = new SHQUERYRBINFO { cbSize = (uint)Marshal.SizeOf<SHQUERYRBINFO>() };
        int queryHr = SHQueryRecycleBin(driveRoot, ref info);
        if (queryHr < 0)
        {
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.UnsupportedDriveType,
                $"该卷没有可用的回收站（SHQueryRecycleBin HRESULT=0x{queryHr:X8}），未执行删除。");
        }

        // File-level pre-deletion guard. The Shell's PreDeleteItem flag is not a formal guarantee:
        // a file can exceed the bin's configured capacity and still reach a permanent delete.
        // Reject before the Shell call when the volume policy or the item size cannot be proven.
        var policy = policyProvider(driveRoot);
        if (!policy.IsKnown)
        {
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.PolicyUnknown,
                $"无法确认该卷回收站策略/容量（{policy.Reason}），未执行删除；原文件已保留。");
        }

        if (policy.NukeOnDelete)
        {
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.RecycleBinDisabled,
                "该卷回收站已被禁用（NukeOnDelete=1），删除将不可恢复，未执行删除；原文件已保留。");
        }

        if (policy.MaxCapacityBytes <= 0)
        {
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.PolicyUnknown,
                "该卷回收站容量为 0 或无效，无法保证可回收，未执行删除；原文件已保留。");
        }

        long? itemSize = GetItemSize(normalized);
        if (itemSize is null)
        {
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.InspectionFailed,
                "无法在删除前可靠计算目标大小（可能包含不可访问项或重解析点），未执行删除；原文件已保留。");
        }

        if (itemSize.Value > policy.MaxCapacityBytes)
        {
            return RecycleTargetAssessment.Rejected(RecycleTargetKind.FileExceedsCapacity,
                $"目标大小 {itemSize.Value:N0} 字节超过该卷回收站容量 {policy.MaxCapacityBytes:N0} 字节，" +
                "Shell 可能永久删除，未执行删除；原文件已保留。");
        }

        return RecycleTargetAssessment.Supported(volumePath, devicePath);
    }

    internal static RecycleBinPolicy ReadRecycleBinPolicy(string driveRoot)
    {
        var volumeNameBuffer = new StringBuilder(1024);
        if (!GetVolumeNameForVolumeMountPoint(driveRoot, volumeNameBuffer, volumeNameBuffer.Capacity))
        {
            return RecycleBinPolicy.Unknown($"GetVolumeNameForVolumeMountPoint 失败（Win32={Marshal.GetLastWin32Error()}）");
        }

        string volumeName = volumeNameBuffer.ToString();
        int guidStart = volumeName.IndexOf("Volume{", StringComparison.OrdinalIgnoreCase);
        int guidEnd = guidStart < 0 ? -1 : volumeName.IndexOf('}', guidStart);
        if (guidStart < 0 || guidEnd < 0)
        {
            return RecycleBinPolicy.Unknown($"无法从卷名 '{volumeName}' 解析 GUID");
        }

        string guid = volumeName.Substring(guidStart + "Volume{".Length, guidEnd - guidStart - "Volume{".Length);
        string keyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\{" + guid + "}";

        using var key = Registry.CurrentUser.OpenSubKey(keyPath, writable: false);
        if (key is null)
        {
            return RecycleBinPolicy.Unknown("未找到该卷的 Explorer BitBucket 策略");
        }

        object? nukeValue = key.GetValue("NukeOnDelete");
        bool nukeOnDelete = false;
        if (nukeValue is not null)
        {
            try { nukeOnDelete = Convert.ToInt32(nukeValue) != 0; }
            catch { return RecycleBinPolicy.Unknown("NukeOnDelete 值无效"); }
        }

        object? capacityValue = key.GetValue("MaxCapacity");
        if (capacityValue is null)
        {
            return RecycleBinPolicy.Unknown("未找到 MaxCapacity，无法确认回收站容量");
        }

        int capacityMb;
        try { capacityMb = Convert.ToInt32(capacityValue); }
        catch { return RecycleBinPolicy.Unknown("MaxCapacity 值无效"); }

        if (capacityMb <= 0)
        {
            return RecycleBinPolicy.Unknown("MaxCapacity 为 0");
        }

        long capacityBytes;
        try { capacityBytes = checked((long)capacityMb * 1024L * 1024L); }
        catch { return RecycleBinPolicy.Unknown("MaxCapacity 字节数溢出"); }

        return RecycleBinPolicy.Known(nukeOnDelete, capacityBytes,
            $"NukeOnDelete={nukeOnDelete}, MaxCapacity={capacityMb}MB");
    }

    /// <summary>
    /// Computes the item size without following reparse points. Returns null if any entry is
    /// inaccessible or is a reparse point, because the pre-delete capacity claim would then be
    /// unreliable.
    /// </summary>
    private static long? GetItemSize(string normalizedPath)
    {
        try
        {
            if (File.Exists(normalizedPath))
            {
                return new FileInfo(normalizedPath).Length;
            }

            if (!Directory.Exists(normalizedPath))
            {
                return null;
            }

            long total = 0;
            var stack = new Stack<string>();
            stack.Push(normalizedPath);

            while (stack.Count > 0)
            {
                var directory = new DirectoryInfo(stack.Pop());
                foreach (var entry in directory.EnumerateFileSystemInfos())
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        return null;
                    }

                    if (entry is DirectoryInfo subDirectory)
                    {
                        stack.Push(subDirectory.FullName);
                    }
                    else if (entry is FileInfo file)
                    {
                        total = checked(total + file.Length);
                    }
                }
            }

            return total;
        }
        catch
        {
            return null;
        }
    }
}