using SmartFileAI.Core.Models;

namespace SmartFileAI.Core.Interfaces;

/// <summary>Captures the current file-object identity during normal indexing; null when unavailable.</summary>
public interface IScanIdentityReader
{
    FileObjectIdentity? TryReadIdentity(FileInfo file);
}
