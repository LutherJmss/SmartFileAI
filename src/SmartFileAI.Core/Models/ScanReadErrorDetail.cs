namespace SmartFileAI.Core.Models;

public sealed record ScanReadErrorDetail(string Path, string Category, string Message, string SuggestedAction);
