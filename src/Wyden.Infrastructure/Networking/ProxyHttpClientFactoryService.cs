using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Networking;

public sealed class ProxyHttpClientFactoryService : IHttpClientFactoryService, IDisposable
{
    public const string DefaultUserAgent = "WyDenLauncher/0.2.0 (https://wydenmc.net)";

    private readonly ISecretProtector _secretProtector;
    private readonly Lock _sync = new();
    private SocketsHttpHandler _handler;
    private ProxySettings _currentSettings = new();
    private bool _disposed;

    public ProxyHttpClientFactoryService(ISecretProtector secretProtector)
    {
        _secretProtector = secretProtector;
        _handler = BuildHandler(_currentSettings);
    }

    public HttpClient CreateClient(string? clientName = null)
    {
        SocketsHttpHandler handler;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            handler = _handler;
        }

        var client = new HttpClient(handler, disposeHandler: false)
        {
            Timeout = TimeSpan.FromSeconds(45)
        };

        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        return client;
    }

    public void ApplyProxySettings(ProxySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        SocketsHttpHandler? previousHandler;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _currentSettings = new ProxySettings
            {
                Mode = settings.Mode,
                Host = settings.Host,
                Port = settings.Port,
                Username = settings.Username,
                EncryptedPasswordBase64 = settings.EncryptedPasswordBase64
            };
            previousHandler = _handler;
            _handler = BuildHandler(_currentSettings);
        }

        previousHandler?.Dispose();
    }

    public async Task<ProxyTestResult> TestConnectivityAsync(ProxySettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        try
        {
            using var handler = BuildHandler(settings);
            using var client = new HttpClient(handler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(10)
            };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", DefaultUserAgent);

            var sw = Stopwatch.StartNew();
            using var request = new HttpRequestMessage(HttpMethod.Head, "https://launchermeta.mojang.com/mc/game/version_manifest_v2.json");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            sw.Stop();

            if (response.IsSuccessStatusCode)
            {
                return new ProxyTestResult(
                    true,
                    (int)sw.ElapsedMilliseconds,
                    $"Соединение установлено ({(int)sw.ElapsedMilliseconds} мс, HTTP {(int)response.StatusCode})");
            }

            return new ProxyTestResult(
                false,
                (int)sw.ElapsedMilliseconds,
                $"Сервер ответил кодом HTTP {(int)response.StatusCode}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProxyTestResult(false, null, "Превышено время ожидания ответа (10 с).");
        }
        catch (Exception ex)
        {
            return new ProxyTestResult(false, null, $"Ошибка подключения: {ex.Message}");
        }
    }

    private SocketsHttpHandler BuildHandler(ProxySettings settings)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            MaxConnectionsPerServer = 32,
            EnableMultipleHttp2Connections = true
        };

        switch (settings.Mode)
        {
            case ProxyMode.Direct:
                handler.UseProxy = false;
                break;

            case ProxyMode.System:
                handler.UseProxy = true;
                handler.Proxy = WebRequest.DefaultWebProxy;
                break;

            case ProxyMode.Http:
            case ProxyMode.Socks5:
                if (string.IsNullOrWhiteSpace(settings.Host) || settings.Port is <= 0 or > 65535)
                {
                    throw new InvalidOperationException("Укажите корректный хост и порт прокси (1–65535).");
                }

                var scheme = settings.Mode == ProxyMode.Socks5 ? "socks5" : "http";
                var proxyUri = new Uri($"{scheme}://{settings.Host.Trim()}:{settings.Port}");
                var webProxy = new WebProxy(proxyUri);

                if (!string.IsNullOrWhiteSpace(settings.Username))
                {
                    var password = _secretProtector.Unprotect(settings.EncryptedPasswordBase64) ?? string.Empty;
                    webProxy.Credentials = new NetworkCredential(settings.Username.Trim(), password);
                }

                handler.UseProxy = true;
                handler.Proxy = webProxy;
                break;
        }

        return handler;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            _disposed = true;
            _handler.Dispose();
        }
    }
}
