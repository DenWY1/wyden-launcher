using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Wyden.Core.Interfaces;

namespace Wyden.Infrastructure.Storage;

public sealed class AssetPoolService : IAssetPoolService
{
    private readonly IPathService _pathService;
    private readonly IHttpClientFactoryService _httpFactory;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _poolLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PooledAssetInfo> _poolInfoCache = new(StringComparer.OrdinalIgnoreCase);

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

        // Reuse cached file from pool if SHA-512 matches.
        if (!string.IsNullOrWhiteSpace(expectedSha512) && expectedSha512.Length == 128)
        {
            var normalized512 = expectedSha512.ToLowerInvariant();
            var existingPoolPath = GetPoolPath(normalized512);
            if (File.Exists(existingPoolPath))
            {
                if (_poolInfoCache.TryGetValue(normalized512, out var cachedInfo))
                {
                    progress?.Report(100);
                    return cachedInfo;
                }

                var hashes = await Task.Run(() => HashingHelper.ComputeAllFileHashes(existingPoolPath), ct).ConfigureAwait(false);
                if (string.Equals(hashes.Sha512, normalized512, StringComparison.OrdinalIgnoreCase))
                {
                    var info = new PooledAssetInfo(existingPoolPath, hashes.Sha512, hashes.Sha1, hashes.Murmur2, hashes.SizeBytes);
                    _poolInfoCache[normalized512] = info;
                    progress?.Report(100);
                    return info;
                }
            }
        }

        // Download to temp file with atomic promotion into pool/<sha512[.2]>/<sha512>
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
            var pooledInfo = new PooledAssetInfo(poolPath, hashes.Sha512, hashes.Sha1, hashes.Murmur2, hashes.SizeBytes);
            _poolInfoCache[hashes.Sha512.ToLowerInvariant()] = pooledInfo;
            return pooledInfo;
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

    public string? TryGetPoolFilePath(string sha512)
    {
        if (string.IsNullOrWhiteSpace(sha512) || sha512.Length != 128)
            return null;

        for (var i = 0; i < sha512.Length; i++)
        {
            if (!Uri.IsHexDigit(sha512[i]))
                return null;
        }

        var poolPath = GetPoolPath(sha512.ToLowerInvariant());
        return File.Exists(poolPath) ? poolPath : null;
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
                client.Timeout = Timeout.InfiniteTimeSpan;
                client.DefaultRequestHeaders.Accept.Clear();
                if (extraHeaders is not null && extraHeaders.ContainsKey("User-Agent"))
                    client.DefaultRequestHeaders.UserAgent.Clear();

                // Accelerate throttled CDNs (such as cdn.modrinth.com) via parallel HTTP Range chunks when supported
                if (attempt == 1 && await TryDownloadChunkedAsync(client, sanitizedUrl, destinationTempPath, extraHeaders, progress, ct).ConfigureAwait(false))
                {
                    progress?.Report(100);
                    return;
                }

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
                    await using var fileStream = new FileStream(destinationTempPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072, true);

                    var buffer = new byte[131072];
                    long received = 0;
                    int read;
                    while (true)
                    {
                        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        readCts.CancelAfter(TimeSpan.FromSeconds(30));
                        try
                        {
                            read = await netStream.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            throw new TimeoutException("Соединение зависло при загрузке файла (30 с без данных).");
                        }

                        if (read <= 0)
                            break;

                        await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        received += read;
                        if (total > 0)
                            progress?.Report(Math.Clamp(received * 100.0 / total, 0, 100));
                    }

                    if (total > 0 && received != total)
                        throw new IOException($"Неполная загрузка файла ({received} из {total} байт).");

                    if (received == 0 && total != 0)
                        throw new IOException("Сервер вернул пустой файл (0 байт).");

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

    private static bool IsCurseForgeApiKeyHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        return uri.Host.EndsWith("curseforge.com", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.EndsWith("forgecdn.net", StringComparison.OrdinalIgnoreCase);
    }

    private static Task<HttpResponseMessage> SendDownloadRequestAsync(
        HttpClient client,
        string url,
        IReadOnlyDictionary<string, string>? extraHeaders,
        bool includeApiKey,
        CancellationToken ct)
    {
        var req = BuildRequest(HttpMethod.Get, url, extraHeaders, includeApiKey && IsCurseForgeApiKeyHost(url));
        return SendAndDisposeRequestAsync(client, req, ct);
    }

    private static async Task<bool> TryDownloadChunkedAsync(
        HttpClient client,
        string url,
        string destinationTempPath,
        IReadOnlyDictionary<string, string>? extraHeaders,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        // Multi-stream HTTP Range download is most effective for >= 384 KB files on CDNs that throttle per-stream speed
        const long minChunkedSize = 384 * 1024;

        long totalLength;
        string resolvedUrl = url;
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(15));
            using var headReq = BuildRequest(HttpMethod.Head, url, extraHeaders, includeApiKey: IsCurseForgeApiKeyHost(url));
            using var headResp = await client.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, probeCts.Token).ConfigureAwait(false);
            if (!headResp.IsSuccessStatusCode)
                return false;

            var acceptsBytes = headResp.Headers.AcceptRanges.Any(r => string.Equals(r, "bytes", StringComparison.OrdinalIgnoreCase));
            var contentLength = headResp.Content.Headers.ContentLength;
            if (!acceptsBytes || !contentLength.HasValue || contentLength.Value < minChunkedSize)
                return false;

            totalLength = contentLength.Value;
            resolvedUrl = headResp.RequestMessage?.RequestUri?.ToString() ?? url;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }

        var chunkCount = totalLength >= 8 * 1024 * 1024 ? 6 : 4;

        try
        {
            var chunkSize = (totalLength + chunkCount - 1) / chunkCount;
            var ranges = new List<(long Start, long End)>(chunkCount);
            for (var i = 0; i < chunkCount; i++)
            {
                var start = i * chunkSize;
                if (start >= totalLength)
                    break;
                var end = Math.Min(totalLength - 1, start + chunkSize - 1);
                ranges.Add((start, end));
            }

            if (ranges.Count < 2)
                return false;

            long totalReceived = 0;
            using var handle = File.OpenHandle(destinationTempPath, FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.Asynchronous, preallocationSize: totalLength);

            var tasks = ranges.Select(async range =>
            {
                using var req = BuildRequest(HttpMethod.Get, resolvedUrl, extraHeaders, includeApiKey: IsCurseForgeApiKeyHost(resolvedUrl));
                req.Headers.Range = new RangeHeaderValue(range.Start, range.End);
                using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                hdrCts.CancelAfter(TimeSpan.FromSeconds(30));
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hdrCts.Token).ConfigureAwait(false);
                if (resp.StatusCode != HttpStatusCode.PartialContent)
                    throw new IOException($"Server returned HTTP {(int)resp.StatusCode} instead of 206 Partial Content.");

                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var buffer = new byte[131072];
                var writeOffset = range.Start;
                var expectedBytes = range.End - range.Start + 1;
                long written = 0;

                int read;
                while (true)
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readCts.CancelAfter(TimeSpan.FromSeconds(30));
                    try
                    {
                        read = await stream.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new TimeoutException("Таймаут чтения сегмента файла (30 с).");
                    }

                    if (read <= 0)
                        break;

                    await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), writeOffset, ct).ConfigureAwait(false);
                    writeOffset += read;
                    written += read;
                    var nowTotal = Interlocked.Add(ref totalReceived, read);
                    progress?.Report(Math.Clamp(nowTotal * 100.0 / totalLength, 0, 100));
                }

                if (written != expectedBytes)
                    throw new IOException($"Incomplete range chunk: expected {expectedBytes} bytes, got {written}.");
            }).ToArray();

            await Task.WhenAll(tasks).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            try { if (File.Exists(destinationTempPath)) File.Delete(destinationTempPath); } catch { /* ignore */ }
            return false;
        }
    }

    private static HttpRequestMessage BuildRequest(
        HttpMethod method,
        string url,
        IReadOnlyDictionary<string, string>? extraHeaders,
        bool includeApiKey)
    {
        var req = new HttpRequestMessage(method, url);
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

        return req;
    }

    private static async Task<HttpResponseMessage> SendAndDisposeRequestAsync(
        HttpClient client,
        HttpRequestMessage req,
        CancellationToken ct)
    {
        using (req)
            return await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    private static readonly object ForbiddenLogLock = new();

    private async Task LogDownloadForbiddenAsync(
        string url,
        HttpResponseMessage resp,
        IReadOnlyDictionary<string, string>? extraHeaders,
        CancellationToken ct)
    {
        try
        {
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            string? keyVal = null;
            var keyLen = extraHeaders is not null && extraHeaders.TryGetValue("x-api-key", out keyVal) ? keyVal.Length : 0;
            if (!string.IsNullOrEmpty(keyVal) && !string.IsNullOrEmpty(body))
                body = body.Replace(keyVal, "***REDACTED***", StringComparison.Ordinal);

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
            var logPath = Path.Combine(_pathService.LogsDirectory, "curseforge-http.log");
            lock (ForbiddenLogLock)
            {
                if (File.Exists(logPath) && new FileInfo(logPath).Length > 256 * 1024)
                    File.WriteAllText(logPath, entry, Encoding.UTF8);
                else
                    File.AppendAllText(logPath, entry, Encoding.UTF8);
            }
        }
        catch
        {
            // Ignore logging failures
        }
    }

    private string GetPoolPath(string sha512Lower) =>
        Path.Combine(_pathService.AssetPoolDirectory, sha512Lower[..2], sha512Lower);
}
