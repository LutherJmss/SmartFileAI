using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;

namespace SmartFileAI.Core.Models;

public sealed record QuarantineOutcome(QuarantineStatus Status, string Message, QuarantineItem? Item = null)
{
    public bool IsSuccess => Status is QuarantineStatus.Quarantined or QuarantineStatus.Restored or QuarantineStatus.Purged;
}

public sealed record QuarantineReconcileReport(int Examined, int Quarantined, int Restored, int Pending, int Conflict, int NeedsReview, int Failed);
