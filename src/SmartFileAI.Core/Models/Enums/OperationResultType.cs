namespace SmartFileAI.Core.Models.Enums;

public enum OperationResultType
{
    Success,
    PermissionDenied,
    FileLocked,
    NotFound,
    Failed,
    SuccessWithWarning,
    RecycleUnsupported,
    RecycleOutcomeUnknown,
    QuarantinePending,
    QuarantineConflict,
    QuarantineNeedsReview
}
