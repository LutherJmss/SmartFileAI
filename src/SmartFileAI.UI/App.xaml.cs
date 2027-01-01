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

        DirectoryNodeViewModel.DispatchToUi = action => Dispatcher.InvokeAsync(action).Task;

        _host = Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton<IFileRepository>(_ => new FileRepository(_dbPath));
                services.AddSingleton<IFileScanner>(sp => new NormalScanner(sp.GetRequiredService<IScanIdentityReader>()));
                services.AddSingleton<IFileOperationService>(sp =>
                    new FileOperationService(sp.GetRequiredService<IFileRepository>(), allowDestructiveOperations: false));
                services.AddSingleton<IQuarantineRepository>(_ => new QuarantineRepository(_dbPath));
                services.AddSingleton<IQuarantineDirectoryProvider, VolumeQuarantineDirectoryProvider>();
                services.AddSingleton<WindowsFileIdentityProvider>();
                services.AddSingleton<IFileIdentityProvider>(sp => sp.GetRequiredService<WindowsFileIdentityProvider>());
                services.AddSingleton<IScanIdentityReader>(sp => sp.GetRequiredService<WindowsFileIdentityProvider>());
                // No fault or probe hook is injected here: both default to no-ops. Real-process fault
                // injection lives in the separate tests/SmartFileAI.QuarantineFaultHost project.
                services.AddSingleton<IQuarantineService>(sp => new QuarantineService(
                    sp.GetRequiredService<IQuarantineRepository>(),
                    sp.GetRequiredService<IFileRepository>(),
                    sp.GetRequiredService<IQuarantineDirectoryProvider>()));
                services.AddSingleton<IBatchQuarantineCoordinator, BatchQuarantineCoordinator>();
                services.AddSingleton<IBatchQuarantineConfirmation, WpfBatchQuarantineConfirmation>();
                services.AddSingleton<IPurgeConfirmation, WpfPurgeConfirmation>();
                services.AddSingleton<IMainUiInteraction, WpfMainUiInteraction>();
                services.AddCleanupExplorer(_dbPath, new WpfCleanupUiScheduler(Dispatcher));
                services.AddTransient<CleanupCandidatesWindow>();
                services.AddTransient<QuarantineViewModel>();
                services.AddTransient<QuarantineWindow>();
                services.AddTransient<AuditLogViewModel>();
                services.AddTransient<AuditLogWindow>();
                services.AddSingleton(sp => new MainViewModel(
                    sp.GetRequiredService<IFileScanner>(),
                    sp.GetRequiredService<IFileRepository>(),
                    sp.GetRequiredService<IQuarantineService>(),
                    sp.GetRequiredService<IMainUiInteraction>(),
                    identityProvider: sp.GetRequiredService<IFileIdentityProvider>()));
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

    public void ShowAuditLogWindow()
    {
        var window = _host.Services.GetRequiredService<AuditLogWindow>();
        window.Owner = MainWindow;
        window.Show();
        _ = ((AuditLogViewModel)window.DataContext).RefreshAsync();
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
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        bool skipSplash = string.Equals(Environment.GetEnvironmentVariable("SMARTFILEAI_NO_SPLASH"), "1", StringComparison.Ordinal);
        SplashWindow? splash = null;
        var startedAt = DateTime.UtcNow;

        if (!skipSplash)
        {
            splash = new SplashWindow();
            splash.Show();
        }

        try
        {
            splash?.UpdateStage("正在初始化本地索引数据库…", 30);
            await using (var context = new SmartFileAIDbContext(_dbPath))
                await context.InitializeDatabaseAsync();

            splash?.UpdateStage("正在启动服务宿主…", 65);
            await _host.StartAsync();

            splash?.UpdateStage("正在核对隔离区状态…", 90);
            await _host.Services.GetRequiredService<IQuarantineService>().ReconcileAsync();

            splash?.UpdateStage("准备就绪", 100);
            if (splash is not null)
            {
                // Keep intro animation smooth (~850ms minimum) without blocking real work.
                var elapsed = DateTime.UtcNow - startedAt;
                var minDisplay = TimeSpan.FromMilliseconds(850);
                if (elapsed < minDisplay)
                    await Task.Delay(minDisplay - elapsed);
            }

            var mainWindow = _host.Services.GetRequiredService<MainWindow>();
            MainWindow = mainWindow;
            ShutdownMode = ShutdownMode.OnMainWindowClose;

            if (splash is not null)
            {
                mainWindow.Opacity = 0;
                mainWindow.Show();
                var fadeIn = new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
                {
                    EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
                };
                mainWindow.BeginAnimation(UIElement.OpacityProperty, fadeIn);
                await splash.FadeOutAndCloseAsync();
            }
            else
            {
                mainWindow.Show();
            }
        }
        catch (Exception ex)
        {
            splash?.Close();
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
