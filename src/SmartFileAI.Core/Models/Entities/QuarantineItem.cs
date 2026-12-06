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
    /// <summary>Volume serial number of the quarantined object, 16 hex characters. Null for 1R4 records.</summary>
    public string? VolumeSerial { get; set; }
    /// <summary>Kernel file identifier of the quarantined object, 32 hex characters. Null for 1R4 records.</summary>
    public string? FileId { get; set; }
    /// <summary>Persisted provenance of VolumeSerial/FileId. Defaults to Unknown for legacy and pre-upgrade rows.</summary>
    public QuarantineIdentityProvenance IdentityProvenance { get; set; } = QuarantineIdentityProvenance.Unknown;
    public QuarantineStatus Status { get; set; } = QuarantineStatus.PendingQuarantine;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public string? Message { get; set; }
}
