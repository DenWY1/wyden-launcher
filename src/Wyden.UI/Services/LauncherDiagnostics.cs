using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace Wyden.UI.Services;

/// <summary>
/// Thread-safe rotating file logger and global crash handler for the Wyden Launcher process.
/// Writes diagnostic records to logs/launcher.log so beta testers can attach logs to bug reports.
/// </summary>
public static class LauncherDiagnostics
{
    private const long MaxLogBytes = 1024 * 1024; // 1 MB rotation threshold
    private static readonly Lock FileLock = new();
    private static string _logsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Wyden",
        "logs");
    private static bool _handlersInstalled;

    public static string LogFilePath => Path.Combine(_logsDirectory, "launcher.log");

    public static string CurrentVersion
    {
        get
        {
            var infoVer = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(infoVer))
            {
                var plusIdx = infoVer.IndexOf('+');
                return plusIdx > 0 ? infoVer[..plusIdx] : infoVer;
            }

            return "0.1.2-beta";
        }
    }

    public static void SetLogsDirectory(string logsDirectory)
    {
        if (string.IsNullOrWhiteSpace(logsDirectory))
            return;

        lock (FileLock)
        {
            _logsDirectory = logsDirectory;
        }
    }

    public static void InstallGlobalHandlers()
    {
        if (_handlersInstalled)
            return;
        _handlersInstalled = true;

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                LogError("AppDomain.UnhandledException", ex);
                if (args.IsTerminating)
                    ShowFatalCrashDialog(ex);
            }
            else
            {
                WriteLine("FATAL", $"AppDomain.UnhandledException: {args.ExceptionObject}");
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogError("TaskScheduler.UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        LogInfo($"=== Wyden Launcher {CurrentVersion} starting (.NET {Environment.Version}, {RuntimeInformation.OSDescription}) ===");
    }

    public static void LogInfo(string message) => WriteLine("INFO", message);
    public static void LogWarning(string message) => WriteLine("WARN", message);

    public static void LogError(string context, Exception ex)
    {
        var sb = new StringBuilder();
        sb.Append(context).Append(": ").AppendLine(ex.Message);
        sb.AppendLine(ex.ToString());
        WriteLine("ERROR", sb.ToString().TrimEnd());
    }

    public static void ShowFatalCrashDialog(Exception ex)
    {
        try
        {
            var message =
                $"Wyden Launcher {CurrentVersion} encountered an unexpected error and needs to close.\n\n" +
                $"Error: {ex.Message}\n\n" +
                $"Log file saved to:\n{LogFilePath}\n\n" +
                "Please attach launcher.log when reporting this issue.";

            _ = MessageBoxW(IntPtr.Zero, message, "Wyden Launcher — Error", 0x00000010); // MB_ICONERROR
        }
        catch
        {
            // Never throw from fatal error dialog
        }
    }

    private static void WriteLine(string level, string message)
    {
        try
        {
            lock (FileLock)
            {
                Directory.CreateDirectory(_logsDirectory);
                var logPath = Path.Combine(_logsDirectory, "launcher.log");

                if (File.Exists(logPath) && new FileInfo(logPath).Length > MaxLogBytes)
                {
                    var prevPath = Path.Combine(_logsDirectory, "launcher.prev.log");
                    try
                    {
                        File.Move(logPath, prevPath, overwrite: true);
                    }
                    catch
                    {
                        File.WriteAllText(logPath, string.Empty, Encoding.UTF8);
                    }
                }

                var stamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
                File.AppendAllText(logPath, $"[{stamp}] [{level}] {message}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must never crash the launcher
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
