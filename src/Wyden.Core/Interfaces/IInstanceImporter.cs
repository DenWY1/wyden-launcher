using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public sealed record DetectedExternalInstance(string SourceLauncher, string Name, string RootPath, string? MinecraftVersion, ModLoaderType LoaderType);

public interface IInstanceImporter
{
    Task<IReadOnlyList<DetectedExternalInstance>> DetectInstalledLaunchersAsync(CancellationToken ct = default);
    Task<Instance> ImportAsync(DetectedExternalInstance source, IProgress<double>? progress = null, CancellationToken ct = default);
    Task<Instance> ImportArchiveAsync(string archivePath, IProgress<double>? progress = null, CancellationToken ct = default);
}
