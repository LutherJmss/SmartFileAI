using SmartFileAI.Core.Models;

namespace SmartFileAI.Core.Interfaces;

/// <summary>Receives exact internal scan snapshots without requiring a UI progress notification.</summary>
public interface IScanProgressObserver
{
    void Observe(ScanProgressReport report);
}
