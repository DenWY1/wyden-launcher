using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public interface IInstanceRepository
{
    Task<IReadOnlyList<Instance>> GetAllInstancesAsync(CancellationToken ct = default);
    Task<Instance?> GetInstanceByIdAsync(string id, CancellationToken ct = default);
    Task UpsertInstanceAsync(Instance instance, CancellationToken ct = default);
    Task UpdateSortOrdersAsync(IReadOnlyList<(string Id, int SortOrder)> orders, CancellationToken ct = default);
    Task DeleteInstanceAsync(string id, CancellationToken ct = default);

    Task<IReadOnlyList<InstanceGroup>> GetAllGroupsAsync(CancellationToken ct = default);
    Task UpsertGroupAsync(InstanceGroup group, CancellationToken ct = default);
    Task DeleteGroupAsync(string id, CancellationToken ct = default);
}
