using SmartFileAI.Core.Models.Enums;

namespace SmartFileAI.Core.Models;

/// <summary>
/// Detailed result for a delete/recycle attempt. The message is safe to surface in the UI
/// and is also written to the operation audit log.
/// </summary>
public sealed record FileOperationOutcome(OperationResultType Result, string? Message = null);
