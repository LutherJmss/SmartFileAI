using System.IO;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SmartFileAI.Core.Interfaces;
using SmartFileAI.Database;
using SmartFileAI.FileOperations;
using SmartFileAI.FileOperations.Quarantine;
using SmartFileAI.Core.Quarantine;
using SmartFileAI.Scanner;
using SmartFileAI.UI.ViewModels;
using SmartFileAI.UI.Views;
using SmartFileAI.UI.Services;
using SmartFileAI.Core.Models.Cleanup;

namespace SmartFileAI.UI;

public partial class App : Application
{
    private readonly IHost _host;
    private readonly string _dbPath;

    public App()
    {
        // Test/acceptance isolation hook: when set, the process uses this database instead of
        // the per-user LocalApplicationData database. Normal interactive use is unchanged.
        string? overridePath = Environment.GetEnvironmentVariable("SMARTFILEAI_DB_PATH");
        _dbPath = string.IsNullOrWhiteSpace(overridePath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SmartFileAI", "smartfile.db")
            : Path.GetFullPath(overridePath);
        Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);

        _host = Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton<IFileRepository>(_ => new FileRepository(_dbPath));
                services.AddSingleton<IFileScanner, NormalScanner>();
                services.AddSingleton<IFileOperationService>(sp =>
                    new FileOperationService(sp.GetRequiredService<IFileRepository>(), allowDestructiveOperations: false));
                services.AddSingleton<IQuarantineRepository>(_ => new QuarantineRepository(_dbPath));
                services.AddSingleton<IQuarantineDirectoryProvider, VolumeQuarantineDirectoryProvider>();
                // No fault or probe hook is injected here: both default to no-ops. Real-process fault
                // injection lives in the separate tests/SmartFileAI.QuarantineFaultHost project.
                services.AddSingleton<IQuarantineService>(sp => new QuarantineService(
                    sp.GetRequiredService<IQuarantineRepository>(),
                    sp.GetRequiredService<IFileRepository>(),
                    sp.GetRequiredService<IQuarantineDirectoryProvider>()));
                services.AddCleanupExplorer(_dbPath, new WpfCleanupUiScheduler(Dispatcher));
                services.AddTransient<CleanupCandidatesWindow>();
                services.AddTransient<QuarantineViewModel>();
                services.AddTransient<QuarantineWindow>();
                services.AddSingleton<MainViewModel>();
                services.AddSingleton<MainWindow>();
            })
            .Build();
    }

    public void ShowQuarantineWindow()
    {
        var window = _host.Services.GetRequiredService<QuarantineWindow>();
        window.Owner = MainWindow;
        window.Show();
        _ = ((QuarantineViewModel)window.DataContext).LoadAsync();
    }

    public void ShowCleanupExplorer(string scope)
    {
        string normalized = CleanupScopePath.Normalize(scope);
        var window = _host.Services.GetRequiredService<CleanupCandidatesWindow>();
        ((CleanupCandidatesViewModel)window.DataContext).InitializeScope(normalized);
        window.Owner = MainWindow;
        window.Show();
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            await using (var context = new SmartFileAIDbContext(_dbPath))
                await context.InitializeDatabaseAsync();
            await _host.StartAsync();
            await _host.Services.GetRequiredService<IQuarantineService>().ReconcileAsync();
            _host.Services.GetRequiredService<MainWindow>().Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"SmartFile AI 启动失败：\n{ex.Message}", "启动错误", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        try { await _host.StopAsync(TimeSpan.FromSeconds(5)); }
        catch { }
        _host.Dispose();
        base.OnExit(e);
    }
}
