using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public sealed record AiModRecommendationItem(
    string RequestedName,
    string Reason,
    ModSearchHit VerifiedMod);

public sealed record AiModRecommendationResult(
    string Summary,
    IReadOnlyList<AiModRecommendationItem> VerifiedMods,
    IReadOnlyList<string> UnmatchedSuggestions);

public interface IAiAssistantClient
{
    bool IsEnabled { get; }
    Task<string> AnalyzeCrashAsync(CrashReport report, CancellationToken ct = default);
    Task<string> RecommendModsAsync(string userPrompt, string minecraftVersion, ModLoaderType loaderType, CancellationToken ct = default);
    Task<AiModRecommendationResult> RecommendVerifiedModsAsync(
        string userPrompt,
        string minecraftVersion,
        ModLoaderType loaderType,
        CancellationToken ct = default);
}
