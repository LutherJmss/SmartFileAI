namespace SmartFileAI.Core.Models;

/// <summary>
/// Summary of the most recent completed scan covering a given scope path (R6.2).
/// </summary>
public sealed record ScanSnapshotInfo(
    string ScannedRoot,
    DateTime CompletedAtUtc,
    long FileCount,
    long TotalSizeBytes)
{
    public static readonly TimeSpan StaleThreshold = TimeSpan.FromHours(24);

    public static (string Text, bool IsStale) FormatFreshness(ScanSnapshotInfo? snapshot, DateTime? nowUtc = null)
    {
        if (snapshot is null)
            return ("上次完整扫描：该范围尚未完成过完整扫描", true);

        DateTime utcNow = nowUtc ?? DateTime.UtcNow;
        TimeSpan age = utcNow - snapshot.CompletedAtUtc;
        if (age < TimeSpan.Zero) age = TimeSpan.Zero;

        string localStamp = snapshot.CompletedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        if (age >= StaleThreshold)
            return ($"上次完整扫描 {localStamp}（已超过 24 小时，建议重新扫描）", true);

        string relative = age.TotalMinutes < 1
            ? "刚刚"
            : age.TotalHours < 1
                ? $"{(int)age.TotalMinutes} 分钟前"
                : $"{(int)age.TotalHours} 小时前";
        return ($"上次完整扫描 {localStamp}（{relative}）", false);
    }
}
