using SmartFileAI.Core.Models;

namespace SmartFileAI.UI.Services;

/// <summary>
/// UI confirmation and secondary-window navigation abstraction for <see cref="ViewModels.MainViewModel"/>.
/// Kept free of WPF types so MainViewModel can be unit-tested deterministically on net8.0.
/// </summary>
public interface IMainUiInteraction
{
    bool ConfirmDriveRootScan(string targetPath);
    bool ConfirmQuarantine(string fullPath);
    bool ConfirmQuarantine(string fullPath, FileObjectIdentity expectedIdentity) => ConfirmQuarantine(fullPath);
    void ShowCleanupExplorer(string scopePath);
    void ShowQuarantineWindow();
    void ShowAuditLogWindow() { }
}
