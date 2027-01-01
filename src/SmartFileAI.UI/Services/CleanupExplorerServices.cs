using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmartFileAI.Core.Interfaces;
using SmartFileAI.Database;
using SmartFileAI.FileOperations.Cleanup;
using SmartFileAI.FileOperations.Quarantine;
using SmartFileAI.FileOperations.Cleanup.AI;
using SmartFileAI.UI.ViewModels;

namespace SmartFileAI.UI.Services;

public static class CleanupExplorerServices
{
    public static IServiceCollection AddCleanupExplorer(this IServiceCollection services, string dbPath,
        ICleanupUiScheduler scheduler)
    {
        services.AddSingleton<ICleanupIndexReader>(new SqliteCleanupIndexReader(dbPath));
        services.TryAddSingleton<WindowsFileIdentityProvider>();
        services.TryAddSingleton<IFileIdentityProvider>(sp => sp.GetRequiredService<WindowsFileIdentityProvider>());
        services.TryAddSingleton<IScanIdentityReader>(sp => sp.GetRequiredService<WindowsFileIdentityProvider>());
        services.AddSingleton(scheduler);
        services.AddTransient<ICleanupAnalyzer>(sp => new RuleBasedCleanupAnalyzer(
            sp.GetRequiredService<IFileOperationService>(),
            sp.GetRequiredService<WindowsFileIdentityProvider>().GetCurrentIdentity));
        services.AddTransient<IAICleanupAnalyzer, MockAICleanupAnalyzer>();
        // Non-disposable transient VMs are owned by each window, not retained in the root container's disposal list.
        services.AddTransient(sp => new CleanupCandidatesViewModel(
            sp.GetRequiredService<ICleanupIndexReader>(),
            sp.GetRequiredService<ICleanupAnalyzer>(),
            sp.GetRequiredService<ICleanupUiScheduler>(),
            CleanupCandidatesViewModel.DefaultCandidateLimit,
            sp.GetService<IFileRepository>(),
            sp.GetService<IBatchQuarantineCoordinator>(),
            sp.GetService<IBatchQuarantineConfirmation>(),
            sp.GetService<IAICleanupAnalyzer>()));
        return services;
    }
}
