using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public interface ISkinRepository
{
    Task<IReadOnlyList<SkinItem>> GetAllAsync(CancellationToken ct = default);
    Task UpsertAsync(SkinItem skin, CancellationToken ct = default);
    Task DeleteAsync(string skinId, CancellationToken ct = default);
}
