using SmartFileAI.FileOperations.Native;

namespace SmartFileAI.FileOperations.Recycle;

public sealed class ShellRecycleExecutor : IRecycleExecutor
{
    public RecycleExecutionResult Recycle(string fullPath) => WindowsRecycleBinExecutor.Recycle(fullPath);
}
