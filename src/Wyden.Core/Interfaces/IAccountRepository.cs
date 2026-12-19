using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public interface IAccountRepository
{
    Task<IReadOnlyList<Account>> GetAllAsync(CancellationToken ct = default);
    Task<Account?> GetActiveAsync(CancellationToken ct = default);
    Task UpsertAsync(Account account, CancellationToken ct = default);
    Task SetActiveAsync(string accountId, CancellationToken ct = default);
    Task DeleteAsync(string accountId, CancellationToken ct = default);
}
