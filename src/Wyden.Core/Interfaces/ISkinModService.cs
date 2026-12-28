using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public enum SkinModRequirementKind
{
    None = 0,
    Ready = 1,
    MissingOnModded = 2,
    DisabledOnModded = 3,
    VanillaUnsupported = 4
}

public sealed record SkinModCheckResult(
    SkinModRequirementKind Kind,
    AccountType AccountType,
    bool HasOfflineCustomSkin,
    InstalledModEntry? DisabledModEntry = null,
    string? SuppressionKey = null);

public sealed record SkinModInstallResult(
    bool Succeeded,
    string? InstalledFileName = null,
    string? ErrorMessage = null);

public interface ISkinModService
{
    const string CustomSkinLoaderProjectId = "idMHQ4n2";

    Task<SkinModCheckResult> InspectBeforeLaunchAsync(
        Instance instance,
        Account account,
        CancellationToken ct = default);

    Task<SkinModInstallResult> InstallOrEnableCustomSkinLoaderAsync(
        Instance instance,
        Account account,
        InstalledModEntry? disabledModEntry = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default);

    Task PrepareSkinModConfigBeforeLaunchAsync(
        Instance instance,
        Account account,
        Action<string>? onLog = null,
        CancellationToken ct = default);

    bool IsPromptDismissed(string? suppressionKey);

    Task DismissPromptAsync(string suppressionKey, CancellationToken ct = default);
}
