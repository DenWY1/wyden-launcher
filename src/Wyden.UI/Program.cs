using System.Text.Json;
using Avalonia;
using Wyden.UI.Services;

namespace Wyden.UI;

internal static class Program
{
    internal static SingleInstanceGuard? InstanceGuard { get; private set; }
    internal static bool IsSoftwareRenderActive { get; private set; }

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

    public static AppBuilder BuildAvaloniaApp()
    {
        var useSoftware = ReadLowMemorySoftwareRenderSetting();
        IsSoftwareRenderActive = useSoftware;

        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new SkiaOptions
            {
                MaxGpuResourceSizeBytes = 16 * 1024 * 1024
            })
            .LogToTrace();

        if (useSoftware)
        {
            builder = builder.With(new Win32PlatformOptions
            {
                RenderingMode = [Win32RenderingMode.Software],
                CompositionMode = [Win32CompositionMode.RedirectionSurface]
            });
        }

        return builder;
    }

    private static bool ReadLowMemorySoftwareRenderSetting()
    {
        try
        {
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var rootDir = Path.Combine(roaming, "Wyden");

            var bootstrapPath = Path.Combine(rootDir, "bootstrap.json");
            if (File.Exists(bootstrapPath))
            {
                using var bDoc = JsonDocument.Parse(File.ReadAllText(bootstrapPath));
                if (bDoc.RootElement.TryGetProperty("rootDirectory", out var rdProp) &&
                    rdProp.GetString() is { Length: > 0 } customRoot &&
                    Directory.Exists(customRoot))
                {
                    rootDir = customRoot;
                }
            }

            var settingsPath = Path.Combine(rootDir, "settings.json");
            if (!File.Exists(settingsPath))
                return false;

            using var sDoc = JsonDocument.Parse(File.ReadAllText(settingsPath));
            if (sDoc.RootElement.TryGetProperty("lowMemorySoftwareRender", out var prop) &&
                prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return prop.GetBoolean();
            }
        }
        catch
        {
            // Fall back to default GPU rendering on any read/parse issue
        }

        return false;
    }
}
