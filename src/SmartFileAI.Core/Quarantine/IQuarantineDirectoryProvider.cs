namespace SmartFileAI.Core.Quarantine;

public interface IQuarantineDirectoryProvider
{
    /// <summary>
    /// Returns the app-specific quarantine root for a drive-letter volume root (for example E:\).
    /// The implementation must stay on that volume; callers re-validate the actual volume.
    /// </summary>
    string GetQuarantineRoot(string volumeRoot);
}

public sealed class VolumeQuarantineDirectoryProvider : IQuarantineDirectoryProvider
{
    public string GetQuarantineRoot(string volumeRoot)
        => Path.Combine(volumeRoot, QuarantinePaths.DirectoryName);
}
