using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public sealed record GameLaunchOptions(
    Instance Instance,
    Account Account,
    string? QuickPlayServerAddress = null,
    int? QuickPlayServerPort = null);

public enum GameLogLevel
{
    Info = 0,
    Warn = 1,
    Error = 2,
    Launcher = 3
}

public sealed record GameLogLine(
    DateTimeOffset Timestamp,
    string Stream,
    string Line,
    GameLogLevel Level = GameLogLevel.Info);

public sealed record GameLaunchProgress(
    string InstanceId,
    string Stage,
    double Percent,
    string? Detail = null,
    bool IsIndeterminate = false);

public sealed record GameExitedEventArgs(
    string InstanceId,
    int ExitCode,
    TimeSpan SessionDuration,
    bool WasKilledByUser = false,
    bool IsCrash = false);

public interface IGameLauncher
{
    event EventHandler<GameLogLine>? LogReceived;
    event EventHandler<GameLaunchProgress>? LaunchProgressChanged;
    event EventHandler<GameExitedEventArgs>? GameExited;

    bool IsRunning(string instanceId);
    IReadOnlyList<string> GetRunningInstanceIds();
    IReadOnlyList<GameLogLine> GetRecentLogs();
    void ClearLogs();

    Task LaunchAsync(GameLaunchOptions options, IProgress<string>? statusProgress = null, CancellationToken ct = default);
    Task KillAsync(string instanceId, CancellationToken ct = default);
}
