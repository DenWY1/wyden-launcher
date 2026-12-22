using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

/// <summary>
/// Создаёт лёгкие снапшоты состояния сборки (список модов через общий SHA-512 пул, версия MC/загрузчика и опционально конфиги)
/// и откатывает сборку к любому сохранённому снапшоту в один клик.
/// </summary>
public interface IInstanceSnapshotService
{
    Task<IReadOnlyList<InstanceSnapshot>> ListSnapshotsAsync(Instance instance, CancellationToken ct = default);

    Task<InstanceSnapshot> CreateSnapshotAsync(
        Instance instance,
        string name,
        string? note = null,
        bool isAuto = false,
        bool includeConfigs = false,
        CancellationToken ct = default);

    Task<InstanceSnapshotDiff> ComputeDiffAsync(
        Instance instance,
        InstanceSnapshot snapshot,
        CancellationToken ct = default);

    Task<SnapshotRestoreResult> RestoreSnapshotAsync(
        Instance instance,
        string snapshotId,
        CancellationToken ct = default);

    Task DeleteSnapshotAsync(
        Instance instance,
        string snapshotId,
        CancellationToken ct = default);
}

/// <summary>
/// Пошаговый бинарный поиск конфликтного/крашащего мода (Mod Bisect) с автоматическим защитным снапшотом
/// и удержанием базовых библиотек включёнными.
/// </summary>
public interface IModBisectService
{
    Task<ModBisectSession?> GetActiveSessionAsync(Instance instance, CancellationToken ct = default);

    Task<ModBisectSession> StartAsync(
        Instance instance,
        IReadOnlyList<string>? extraPinnedFiles = null,
        CancellationToken ct = default);

    Task<ModBisectSession> ReportStepResultAsync(
        Instance instance,
        bool issueReproduced,
        CancellationToken ct = default);

    Task<ModBisectFinishResult> FinishAndRestoreAsync(
        Instance instance,
        ModBisectFinishAction action,
        CancellationToken ct = default);
}
