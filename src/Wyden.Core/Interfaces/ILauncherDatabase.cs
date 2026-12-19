namespace Wyden.Core.Interfaces;

public interface ILauncherDatabase
{
    string ConnectionString { get; }
    Task InitializeAsync(CancellationToken ct = default);
}
