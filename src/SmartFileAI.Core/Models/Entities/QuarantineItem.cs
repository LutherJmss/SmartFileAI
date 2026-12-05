using SmartFileAI.Core.Models.Enums;

namespace SmartFileAI.Core.Models.Entities;

public class QuarantineItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string SourcePath { get; set; } = string.Empty;
    public string QuarantinePath { get; set; } = string.Empty;
    public string VolumeRoot { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public long Size { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public QuarantineStatus Status { get; set; } = QuarantineStatus.PendingQuarantine;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public string? Message { get; set; }
}
