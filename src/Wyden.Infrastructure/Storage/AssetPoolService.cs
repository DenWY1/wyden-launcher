using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Wyden.Core.Interfaces;

namespace Wyden.Infrastructure.Storage;

/// <summary>
/// Общий пул контента (pool/&lt;sha512[..2]&gt;/&lt;sha512&gt;):
/// дедуплицирует скачанные моды, ресурспаки и шейдеры между всеми сборками.
/// </summary>
public sealed class AssetPoolService : IAssetPoolService
{
    private readonly IPathService _pathService;
    private readonly IHttpClientFactoryService _httpFactory;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _poolLocks = new(StringComparer.OrdinalIgnoreCase);

    public AssetPoolService(IPathService pathService, IHttpClientFactoryService httpFactory)
    {
        _pathService = pathService;
        _httpFactory = httpFactory;
    }

    public async Task<PooledAssetInfo> EnsureDownloadedToPoolAsync(
        string downloadUrl,
        string? expectedSha512,
        string? expectedSha1,
        string displayTitle,
        IReadOnlyDictionary<string, string>? extraHeaders = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(_pathService.AssetPoolDirectory);

        // Fast path: if SHA-512 is known and already cached in pool, verify and reuse immediately!
        if (!string.IsNullOrWhiteSpace(expectedSha512) && expectedSha512.Length == 128)
        {
            var normalized512 = expectedSha512.ToLowerInvariant();
            var existingPoolPath = GetPoolPath(normalized512);
            if (File.Exists(existingPoolPath))
            {
                var hashes = await Task.Run(() => HashingHelper.ComputeAllFileHashes(existingPoolPath), ct).ConfigureAwait(false);
                if (string.Equals(hashes.Sha512, normalized512, StringComparison.OrdinalIgnoreCase))
                {
                    progress?.Report(100);
                    return new PooledAssetInfo(existingPoolPath, hashes.Sha512, hashes.Sha1, hashes.Murmur2, hashes.SizeBytes);
                }
            }
        }

        // Download to temp file with atomic promotion into pool/<sha512[..2]>/<sha512>
        var tempDir = Path.Combine(_pathService.CacheDirectory, "pool-tmp");
        Directory.CreateDirectory(tempDir);
        var tempPath = Path.Combine(tempDir, $"{Guid.NewGuid():N}.part");

        try
        {
            await DownloadWithRetriesAsync(downloadUrl, tempPath, extraHeaders, progress, ct).ConfigureAwait(false);
            var hashes = await Task.Run(() => HashingHelper.ComputeAllFileHashes(tempPath), ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(expectedSha512) &&
                !string.Equals(hashes.Sha512, expectedSha512, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Не совпал SHA-512 для «{displayTitle}». Загрузка отклонена.");
            }

            if (!string.IsNullOrWhiteSpace(expectedSha1) &&
                !string.Equals(hashes.Sha1, expectedSha1, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Не совпал SHA-1 для «{displayTitle}». Загрузка отклонена.");
            }

            var poolPath = await PromoteTempToPoolAsync(tempPath, hashes.Sha512, ct).ConfigureAwait(false);
            return new PooledAssetInfo(poolPath, hashes.Sha512, hashes.Sha1, hashes.Murmur2, hashes.SizeBytes);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* ignore */ }
            }
        }
    }

    public async Task<PooledAssetInfo> ImportLocalFileToPoolAsync(string localFilePath, CancellationToken ct = default)
    {
        if (!File.Exists(localFilePath))
            throw new FileNotFoundException("Локальный файл не найден.", localFilePath);

        Directory.CreateDirectory(_pathService.AssetPoolDirectory);
        var hashes = await Task.Run(() => HashingHelper.ComputeAllFileHashes(localFilePath), ct).ConfigureAwait(false);
        var poolPath = GetPoolPath(hashes.Sha512);

        var gate = _poolLocks.GetOrAdd(hashes.Sha512, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(poolPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(poolPath)!);
                var tmp = poolPath + $".{Guid.NewGuid():N}.tmp";
                File.Copy(localFilePath, tmp, overwrite: true);
                File.Move(tmp, poolPath, overwrite: true);
            }
        }
        finally
        {
            gate.Release();
        }

        return new PooledAssetInfo(poolPath, hashes.Sha512, hashes.Sha1, hashes.Murmur2, hashes.SizeBytes);
    }

    private async Task<string> PromoteTempToPoolAsync(string tempPath, string sha512, CancellationToken ct)
    {
        var poolPath = GetPoolPath(sha512);
        var gate = _poolLocks.GetOrAdd(sha512, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(poolPath)!);
            if (!File.Exists(poolPath))
                File.Move(tempPath, poolPath, overwrite: true);
            else
                File.Delete(tempPath);
        }
        finally
        {
            gate.Release();
        }

        return poolPath;
    }

    private async Task DownloadWithRetriesAsync(
        string url,
        string destinationTempPath,
        IReadOnlyDictionary<string, string>? extraHeaders,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        var sanitizedUrl = url.Contains(' ', StringComparison.Ordinal)
            ? url.Replace(" ", "%20", StringComparison.Ordinal)
            : url;

        Exception? lastError = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                using var client = _httpFactory.CreateClient("WyDen-AssetPool");
                client.Timeout = TimeSpan.FromMinutes(4);
                client.DefaultRequestHeaders.Accept.Clear();
                if (extraHeaders is not null && extraHeaders.ContainsKey("User-Agent"))
                    client.DefaultRequestHeaders.UserAgent.Clear();

                using var resp = await SendDownloadRequestAsync(client, sanitizedUrl, extraHeaders, includeApiKey: true, ct).ConfigureAwait(false);
                HttpResponseMessage activeResp = resp;
                HttpResponseMessage? retryNoKeyResp = null;

                try
                {
                    // Some CurseForge CDN edge hosts reject extra x-api-key header on public file mirrors; retry once without x-api-key
                    if (activeResp.StatusCode == HttpStatusCode.Forbidden &&
                        extraHeaders is not null &&
                        extraHeaders.ContainsKey("x-api-key") &&
                        sanitizedUrl.Contains("forgecdn.net", StringComparison.OrdinalIgnoreCase))
                    {
                        retryNoKeyResp = await SendDownloadRequestAsync(client, sanitizedUrl, extraHeaders, includeApiKey: false, ct).ConfigureAwait(false);
                        activeResp = retryNoKeyResp;
                    }

                    if (activeResp.StatusCode == HttpStatusCode.Forbidden)
                    {
                        await LogDownloadForbiddenAsync(sanitizedUrl, activeResp, extraHeaders, ct).ConfigureAwait(false);
                        throw new HttpRequestException(
                            $"Сервер отклонил скачивание файла (HTTP 403 Forbidden).",
                            null,
                            HttpStatusCode.Forbidden);
                    }

                    activeResp.EnsureSuccessStatusCode();

                    var total = activeResp.Content.Headers.ContentLength ?? -1;
                    await using var netStream = await activeResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var fileStream = new FileStream(destinationTempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

                    var buffer = new byte[81920];
                    long received = 0;
                    int read;
                    while ((read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        received += read;
                        if (total > 0)
                            progress?.Report(Math.Clamp(received * 100.0 / total, 0, 100));
                    }

                    progress?.Report(100);
                    return;
                }
                finally
                {
                    retryNoKeyResp?.Dispose();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                if (attempt < 3)
                    await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), ct).ConfigureAwait(false);
            }
        }

        throw new IOException($"Не удалось скачать файл ({url}): {lastError?.Message}", lastError);
    }

    private static Task<HttpResponseMessage> SendDownloadRequestAsync(
        HttpClient client,
        string url,
        IReadOnlyDictionary<string, string>? extraHeaders,
        bool includeApiKey,
        CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Accept", "*/*");

        if (extraHeaders is not null)
        {
            foreach (var (k, v) in extraHeaders)
            {
                if (!includeApiKey && k.Equals("x-api-key", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (k.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                    req.Headers.Remove("User-Agent");

                req.Headers.TryAddWithoutValidation(k, v);
            }
        }

        return SendAndDisposeRequestAsync(client, req, ct);
    }

    private static async Task<HttpResponseMessage> SendAndDisposeRequestAsync(
        HttpClient client,
        HttpRequestMessage req,
        CancellationToken ct)
    {
        using (req)
            return await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    private async Task LogDownloadForbiddenAsync(
        string url,
        HttpResponseMessage resp,
        IReadOnlyDictionary<string, string>? extraHeaders,
        CancellationToken ct)
    {
        try
        {
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var keyLen = extraHeaders is not null && extraHeaders.TryGetValue("x-api-key", out var k) ? k.Length : 0;
            var sb = new StringBuilder();
            sb.Append('[').Append(DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'")).Append("] DOWNLOAD ");
            sb.Append(url).Append(" -> HTTP 403 | keyLen=").Append(keyLen).AppendLine();
            foreach (var h in resp.Headers)
                sb.Append("  Header ").Append(h.Key).Append(": ").AppendLine(string.Join(", ", h.Value));
            if (!string.IsNullOrWhiteSpace(body))
                sb.Append("  Body: ").AppendLine(body.Length > 400 ? body[..400] + "..." : body);

            var entry = sb.ToString();
            Debug.WriteLine(entry);
            Directory.CreateDirectory(_pathService.LogsDirectory);
            File.AppendAllText(Path.Combine(_pathService.LogsDirectory, "curseforge-http.log"), entry, Encoding.UTF8);
        }
        catch
        {
            // Ignore logging failures
        }
    }

    private string GetPoolPath(string sha512Lower) =>
        Path.Combine(_pathService.AssetPoolDirectory, sha512Lower[..2], sha512Lower);
}
