namespace SmartFileAI.Core.Models.Enums;

public enum QuarantineStatus
{
    PendingQuarantine,
    Quarantined,
    PendingRestore,
    Restored,
    Conflict,
    NeedsReview,
    Failed,
    PendingPurge,
    Purged
}
