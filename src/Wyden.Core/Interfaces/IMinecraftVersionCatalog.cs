namespace Wyden.Core.Interfaces;

public sealed record MinecraftVersionSummary(
    string Id,
    string Type,
    string Url,
    DateTimeOffset ReleaseTime,
    string Sha1);

public sealed record MinecraftVersionManifest(
    string LatestRelease,
    string LatestSnapshot,
    IReadOnlyList<MinecraftVersionSummary> Versions);

public interface IMinecraftVersionCatalog
{
    Task<MinecraftVersionManifest> GetManifestAsync(bool forceRefresh = false, CancellationToken ct = default);
    Task<string> EnsureVersionJsonAsync(string versionId, CancellationToken ct = default);
}
