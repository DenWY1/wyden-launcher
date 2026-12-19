using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Loaders;

public sealed class ModLoaderService : IModLoaderService
{
    private readonly Dictionary<ModLoaderType, IModLoaderInstaller> _installers;

    public ModLoaderService(IEnumerable<IModLoaderInstaller> installers)
    {
        _installers = installers.ToDictionary(i => i.LoaderType);
    }

    public Task<IReadOnlySet<string>?> GetSupportedMinecraftVersionsAsync(
        ModLoaderType loaderType,
        CancellationToken ct = default)
    {
        if (loaderType == ModLoaderType.Vanilla || !_installers.TryGetValue(loaderType, out var installer))
            return Task.FromResult<IReadOnlySet<string>?>(null);

        return installer.GetSupportedMinecraftVersionsAsync(ct);
    }

    public async Task<IReadOnlyList<ModLoaderVersionInfo>> GetAvailableVersionsAsync(
        ModLoaderType loaderType,
        string minecraftVersion,
        bool includeUnstable = true,
        CancellationToken ct = default)
    {
        if (loaderType == ModLoaderType.Vanilla || !_installers.TryGetValue(loaderType, out var installer))
            return [];

        var all = await installer.GetAvailableVersionsAsync(minecraftVersion, ct).ConfigureAwait(false);
        if (includeUnstable || all.Count == 0)
            return all;

        var stableOnly = all.Where(v => v.IsStable).ToList();
        return stableOnly.Count > 0 ? stableOnly : all;
    }

    public Task<ModLoaderInstallResult> EnsureInstalledAsync(
        Instance instance,
        string minecraftClientJarPath,
        string javaExecutablePath,
        IProgress<ModLoaderInstallProgress>? progress = null,
        Action<string>? logCallback = null,
        CancellationToken ct = default)
    {
        if (instance.LoaderType == ModLoaderType.Vanilla)
            throw new InvalidOperationException("Vanilla не требует отдельного установщика загрузчика.");

        if (!_installers.TryGetValue(instance.LoaderType, out var installer))
            throw new NotSupportedException($"Загрузчик {instance.LoaderType} не зарегистрирован.");

        return installer.InstallAsync(
            instance,
            instance.LoaderVersion,
            minecraftClientJarPath,
            javaExecutablePath,
            progress,
            logCallback,
            ct);
    }
}
