using SmartFileAI.FileOperations.Native;

namespace SmartFileAI.FileOperations.Recycle;

/// <summary>
/// Executes a recycle request. Implementations must reject unsupported targets before any
/// side-effecting Shell call and must only return Success with per-item proof.
/// </summary>
public interface IRecycleExecutor
{
    RecycleExecutionResult Recycle(string fullPath);
}
