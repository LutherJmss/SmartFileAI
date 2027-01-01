using System.Windows;
using SmartFileAI.Core.Models;

namespace SmartFileAI.UI.Services;

public sealed class WpfMainUiInteraction : IMainUiInteraction
{
    public bool ConfirmDriveRootScan(string targetPath)
    {
        string prompt = $"确认扫描整个驱动器根目录？\n{targetPath}\n\n全盘扫描可能耗时较长并遍历大量系统目录。建议优先选择具体子目录。";
        return MessageBox.Show(prompt, "确认扫描驱动器根目录", MessageBoxButton.YesNo,
            MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    public bool ConfirmQuarantine(string fullPath)
        => ConfirmQuarantine(fullPath, expectedIdentity: null);

    public bool ConfirmQuarantine(string fullPath, FileObjectIdentity expectedIdentity)
        => ConfirmQuarantine(fullPath, (FileObjectIdentity?)expectedIdentity);

    private static bool ConfirmQuarantine(string fullPath, FileObjectIdentity? expectedIdentity)
    {
        string identity = expectedIdentity is { } id
            ? $"\n确认对象：卷 {id.VolumeSerialHex} · 文件 {id.FileIdHex}"
            : string.Empty;
        string text = $"将以下文件移入隔离区？\n{fullPath}{identity}\n\n确认后仍会重新验证文件对象身份。文件仍在原盘，隔离释放 0 字节。之后可在“隔离区”中还原。";
        return MessageBox.Show(text, "确认移入隔离区", MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    public void ShowCleanupExplorer(string scopePath)
    {
        if (Application.Current is App app) app.ShowCleanupExplorer(scopePath);
    }

    public void ShowQuarantineWindow()
    {
        if (Application.Current is App app) app.ShowQuarantineWindow();
    }

    public void ShowAuditLogWindow()
    {
        if (Application.Current is App app) app.ShowAuditLogWindow();
    }
}
