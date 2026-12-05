namespace SmartFileAI.Core.Quarantine;

public static class QuarantinePaths
{
    public const string DirectoryName = ".smartfileai-quarantine";

    public static bool IsQuarantineDirectoryName(string? name)
        => string.Equals(name, DirectoryName, StringComparison.OrdinalIgnoreCase);

    public static bool IsQuarantinePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return path.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
            .Any(IsQuarantineDirectoryName);
    }
}
