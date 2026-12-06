using System.Windows;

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
    {
        string text = $"将以下文件移入隔离区？\n{fullPath}\n\n文件仍在原盘，隔离释放 0 字节。之后可在“隔离区”中还原。";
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
}
