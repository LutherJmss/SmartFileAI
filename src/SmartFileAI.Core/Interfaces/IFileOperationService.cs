using SmartFileAI.Core.Models;
using SmartFileAI.Core.Models.Enums;

namespace SmartFileAI.Core.Interfaces;

public interface IFileOperationService
{
    Task<OperationResultType> DeleteAsync(string fullPath, FileOperationType operationType);

    /// <summary>
    /// Same operation as <see cref="DeleteAsync"/> but carries a user-facing reason.
    /// The default implementation keeps older test doubles working.
    /// </summary>
    async Task<FileOperationOutcome> DeleteWithDetailsAsync(string fullPath, FileOperationType operationType)
        => new(await DeleteAsync(fullPath, operationType));

    bool IsFileLocked(string fullPath);
}
