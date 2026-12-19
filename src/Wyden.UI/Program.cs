using Avalonia;
using Wyden.UI.Services;

namespace Wyden.UI;

internal static class Program
{
    internal static SingleInstanceGuard? InstanceGuard { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        LauncherDiagnostics.InstallGlobalHandlers();

        using var guard = SingleInstanceGuard.Acquire();
        if (!guard.IsPrimaryInstance)
        {
            LauncherDiagnostics.LogInfo("Secondary launch detected — signaled existing window and exiting.");
            return;
        }

        InstanceGuard = guard;

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            LauncherDiagnostics.LogError("Fatal startup/runtime exception", ex);
            LauncherDiagnostics.ShowFatalCrashDialog(ex);
            Environment.ExitCode = 1;
        }
        finally
        {
            InstanceGuard = null;
            LauncherDiagnostics.LogInfo("Wyden Launcher exited cleanly.");
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
