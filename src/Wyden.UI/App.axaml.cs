using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Wyden.Core.Interfaces;
using Wyden.Infrastructure.DependencyInjection;
using Wyden.UI.Localization;
using Wyden.UI.Services;
using Wyden.UI.Themes;
using Wyden.UI.ViewModels;
using Wyden.UI.Views;

namespace Wyden.UI;

public partial class App : Application
{
    public IServiceProvider? Services { get; private set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var services = new ServiceCollection();
        ConfigureServices(services);
        Services = services.BuildServiceProvider();

        var pathService = Services.GetRequiredService<IPathService>();
        LauncherDiagnostics.SetLogsDirectory(pathService.LogsDirectory);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var settingsStore = Services.GetRequiredService<ISettingsStore>();
            var mainViewModel = Services.GetRequiredService<MainWindowViewModel>();
            var mainWindow = new MainWindow
            {
                DataContext = mainViewModel
            };
            mainWindow.AttachSettingsStore(settingsStore);

            desktop.MainWindow = mainWindow;

            if (Program.InstanceGuard is { } guard)
            {
                guard.ActivationRequested += (_, _) =>
                    Dispatcher.UIThread.Post(() => mainWindow.RestoreFromExternalActivation());
                guard.StartListening();
            }

            desktop.ShutdownRequested += (_, _) =>
            {
                if (Services is IDisposable disposable)
                    disposable.Dispose();
            };

            _ = InitializeAndRestoreAsync(mainViewModel, mainWindow, settingsStore);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static async Task InitializeAndRestoreAsync(
        MainWindowViewModel mainViewModel,
        MainWindow mainWindow,
        ISettingsStore settingsStore)
    {
        try
        {
            await mainViewModel.InitializeAsync();
            Dispatcher.UIThread.Post(() => mainWindow.RestoreSavedGeometry(settingsStore.Current));
        }
        catch (Exception ex)
        {
            LauncherDiagnostics.LogError("App.InitializeAndRestoreAsync", ex);
        }
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddWydenInfrastructure();

        // UI & presentation services (modular DI ready for future extensions)
        services.AddSingleton<IThemeManager, ThemeManager>();
        services.AddSingleton<ILocalizationService, LocalizationService>();
        services.AddSingleton<IPlatformDialogService, AvaloniaPlatformDialogService>();
        services.AddSingleton<MainWindowViewModel>();
    }
}
