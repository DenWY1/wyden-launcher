using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public sealed record ProxyTestResult(bool Success, int? LatencyMs, string Message);

public interface IHttpClientFactoryService
{
    HttpClient CreateClient(string? clientName = null);
    void ApplyProxySettings(ProxySettings settings);
    Task<ProxyTestResult> TestConnectivityAsync(ProxySettings settings, CancellationToken ct = default);
}
