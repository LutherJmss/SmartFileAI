namespace SmartFileAI.Core.Models.Enums;

public enum FileOperationType
{
    RecycleDelete,   // 移入回收站
    PermanentDelete, // 永久物理删除
    Quarantine,      // 移入隔离区
    Restore          // 从隔离区还原
}
