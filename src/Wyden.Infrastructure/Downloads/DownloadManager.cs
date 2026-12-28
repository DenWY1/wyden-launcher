using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Downloads;

public sealed class DownloadManager : IDownloadManager
{
    private const int MaxRetries = 3;
    private const int MaxTrackedTasks = 200;
    private const long MultiPartThresholdBytes = 4 * 1024 * 1024; // 4 MiB
    private const int ReadStallTimeoutSeconds = 30;

    private sealed record VerifiedFileRecord(long Size, long LastWriteUtcTicks, string? Sha1, string? Sha256);

    private readonly IHttpClientFactoryService _httpFactory;
    private readonly ISettingsStore _settingsStore;
    private readonly IPathService? _pathService;
    private readonly object _tasksLock = new();
    private readonly List<DownloadTaskItem> _recentTasks = [];

    private readonly ConcurrentDictionary<string, VerifiedFileRecord> _verifiedCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _pathLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _cacheIoLock = new(1, 1);
    private volatile bool _cacheLoaded;
    private int _cacheDirty;

    public DownloadManager(
        IHttpClientFactoryService httpFactory,
        ISettingsStore settingsStore,
        IPathService? pathService = null)
    {
        _httpFactory = httpFactory;
        _settingsStore = settingsStore;
        _pathService = pathService;
    }

    public event EventHandler<DownloadBatchProgress>? BatchProgressChanged;
    public event EventHandler<DownloadTaskItem>? TaskUpdated;

    public IReadOnlyList<DownloadTaskItem> GetRecentTasks()
    {
        lock (_tasksLock)
            return _recentTasks.ToList();
    }

    public void ClearCompleted()
    {
        lock (_tasksLock)
            _recentTasks.RemoveAll(t => t.Status is DownloadTaskStatus.Completed or DownloadTaskStatus.Failed or DownloadTaskStatus.Cancelled);
    }

    public async Task DownloadFileAsync(DownloadTaskItem task, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        TrackTask(task);
        EnsureVerifiedCacheLoaded();

        var verifyHashes = _settingsStore.Current.VerifyDownloadHashes;
        if (await IsExistingFileValidAsync(task, verifyHashes, ct).ConfigureAwait(false))
        {
            var info = new FileInfo(task.DestinationPath);
            task.TotalBytes = info.Length;
            task.DownloadedBytes = info.Length;
            task.Status = DownloadTaskStatus.Completed;
            progress?.Report(100.0);
            TaskUpdated?.Invoke(this, task);
            FlushVerifiedCacheInBackgroundIfDirty();
            return;
        }

        using var client = CreateDownloadClient();
        await DownloadSingleWithRetriesAsync(client, task, verifyHashes, progress, null, enableMultiPart: true, ct).ConfigureAwait(false);
        FlushVerifiedCacheInBackgroundIfDirty();
    }

    public async Task DownloadBatchAsync(
        string batchTitle,
        IReadOnlyList<DownloadTaskItem> tasks,
        IProgress<DownloadBatchProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (tasks.Count == 0)
            return;

        EnsureVerifiedCacheLoaded();

        var verifyHashes = _settingsStore.Current.VerifyDownloadHashes;
        var baseConcurrency = Math.Clamp(_settingsStore.Current.MaxConcurrentDownloads, 2, 16);
        var maxConcurrency = tasks.Count >= 100
            ? Math.Clamp(Math.Max(baseConcurrency, 20), 8, 24)
            : tasks.Count >= 12
                ? Math.Clamp(Math.Max(baseConcurrency, 14), 6, 20)
                : baseConcurrency;

        var totalFiles = tasks.Count;
        var completedFiles = 0;
        var checkedFiles = 0;
        long totalBytes = tasks.Sum(t => Math.Max(0, t.TotalBytes));
        long downloadedBytes = 0;

        var lastReportTicks = 0L;
        void ReportBatch(string? currentTitle, bool force = false)
        {
            var now = Environment.TickCount64;
            if (!force && now - Volatile.Read(ref lastReportTicks) < 80)
                return;

            Interlocked.Exchange(ref lastReportTicks, now);
            var snap = new DownloadBatchProgress(
                batchTitle,
                Volatile.Read(ref completedFiles),
                totalFiles,
                Interlocked.Read(ref downloadedBytes),
                Interlocked.Read(ref totalBytes),
                currentTitle);
            progress?.Report(snap);
            BatchProgressChanged?.Invoke(this, snap);
        }

        // Parallel pre-check using persistent (size + mtime + hash) cache so 4,000+ assets verify in ~30ms
        var pendingBag = new ConcurrentBag<DownloadTaskItem>();
        var verifyParallelism = Math.Clamp(Environment.ProcessorCount * 2, 4, 16);
        var shouldReportCheckProgress = totalFiles >= 100;

        await Parallel.ForEachAsync(
            tasks,
            new ParallelOptions { MaxDegreeOfParallelism = verifyParallelism, CancellationToken = ct },
            async (t, token) =>
            {
                if (await IsExistingFileValidAsync(t, verifyHashes, token).ConfigureAwait(false))
                {
                    var len = t.TotalBytes > 0 ? t.TotalBytes : SafeFileLength(t.DestinationPath);
                    t.TotalBytes = len;
                    t.DownloadedBytes = len;
                    t.Status = DownloadTaskStatus.Completed;
                    Interlocked.Increment(ref completedFiles);
                    Interlocked.Add(ref downloadedBytes, len);
                }
                else
                {
                    t.Status = DownloadTaskStatus.Queued;
                    pendingBag.Add(t);
                }

                if (shouldReportCheckProgress)
                {
                    var doneChecks = Interlocked.Increment(ref checkedFiles);
                    if ((doneChecks & 0x3F) == 0)
                        ReportBatch(null);
                }
            }).ConfigureAwait(false);

        var pending = pendingBag.ToList();
        if (pending.Count == 0)
        {
            var done = new DownloadBatchProgress(batchTitle, totalFiles, totalFiles, totalBytes, totalBytes, null);
            progress?.Report(done);
            BatchProgressChanged?.Invoke(this, done);
            FlushVerifiedCacheInBackgroundIfDirty();
            return;
        }

        // Deduplicate pending tasks by normalized destination path so parallel workers never collide on the same target file
        var seenDest = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        pending = pending.Where(p => seenDest.Add(Path.GetFullPath(p.DestinationPath))).ToList();

        // Track up to 40 representative pending items in UI queue to keep list crisp
        foreach (var item in pending.Take(40))
            TrackTask(item);

        ReportBatch(pending[0].Title, force: true);

        var errors = new ConcurrentBag<string>();
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxConcurrency,
            CancellationToken = ct
        };

        using var sharedClient = CreateDownloadClient();

        await Parallel.ForEachAsync(pending, parallelOptions, async (item, token) =>
        {
            try
            {
                var prevReportedBytes = 0L;
                await DownloadSingleWithRetriesAsync(
                    sharedClient,
                    item,
                    verifyHashes,
                    null,
                    bytesNow =>
                    {
                        var delta = bytesNow - prevReportedBytes;
                        if (delta > 0)
                        {
                            prevReportedBytes = bytesNow;
                            Interlocked.Add(ref downloadedBytes, delta);
                            ReportBatch(item.Title);
                        }
                    },
                    enableMultiPart: false,
                    token).ConfigureAwait(false);

                if (item.TotalBytes > prevReportedBytes)
                    Interlocked.Add(ref downloadedBytes, item.TotalBytes - prevReportedBytes);

                Interlocked.Increment(ref completedFiles);
                ReportBatch(item.Title);
            }
            catch (OperationCanceledException)
            {
                item.Status = DownloadTaskStatus.Cancelled;
                TaskUpdated?.Invoke(this, item);
                throw;
            }
            catch (Exception ex)
            {
                item.Status = DownloadTaskStatus.Failed;
                item.ErrorMessage = ex.Message;
                TaskUpdated?.Invoke(this, item);
                errors.Add($"{item.Title}: {ex.Message}");
            }
        }).ConfigureAwait(false);

        ReportBatch(null, force: true);
        FlushVerifiedCacheInBackgroundIfDirty();

        if (!errors.IsEmpty)
        {
            var sample = string.Join("; ", errors.Take(3));
            throw new IOException($"Не удалось скачать {errors.Count} файл(ов): {sample}");
        }
    }

    private HttpClient CreateDownloadClient()
    {
        var client = _httpFactory.CreateClient("downloads");
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.Accept.Clear();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        return client;
    }

    private async Task DownloadSingleWithRetriesAsync(
        HttpClient client,
        DownloadTaskItem task,
        bool verifyHashes,
        IProgress<double>? fileProgress,
        Action<long>? onBytesUpdated,
        bool enableMultiPart,
        CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(task.DestinationPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var partPath = $"{task.DestinationPath}.{Guid.NewGuid():N}.part";
        Exception? lastException = null;

        var needSha256 = verifyHashes && !string.IsNullOrWhiteSpace(task.ExpectedSha256);
        var needSha1 = verifyHashes && !needSha256 && !string.IsNullOrWhiteSpace(task.ExpectedSha1);

        // Fast path for large single files (Java runtimes, server cores, modpacks): parallel HTTP Range segments
        if (enableMultiPart && (task.TotalBytes <= 0 || task.TotalBytes >= MultiPartThresholdBytes))
        {
            try
            {
                if (await TryDownloadMultiPartAsync(client, task, partPath, needSha256, needSha1, fileProgress, onBytesUpdated, ct).ConfigureAwait(false))
                    return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                TryDeleteFile(partPath);
                task.Status = DownloadTaskStatus.Cancelled;
                TaskUpdated?.Invoke(this, task);
                throw;
            }
            catch
            {
                // Fall back to standard single-stream download with retries
                TryDeleteFile(partPath);
            }
        }

        for (var attempt = 1; attempt <= MaxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                task.Status = DownloadTaskStatus.Running;
                task.ErrorMessage = null;
                task.DownloadedBytes = 0;
                TaskUpdated?.Invoke(this, task);

                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headerCts.CancelAfter(TimeSpan.FromSeconds(ReadStallTimeoutSeconds));

                using var response = await client.GetAsync(task.Url, HttpCompletionOption.ResponseHeadersRead, headerCts.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                var contentLength = response.Content.Headers.ContentLength;
                if (contentLength.HasValue && contentLength.Value > 0)
                    task.TotalBytes = contentLength.Value;

                using var sha256Hasher = needSha256 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
                using var sha1Hasher = needSha1 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1) : null;

                await using (var remote = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var local = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true))
                {
                    var buffer = new byte[131072];
                    long copied = 0;
                    var lastNotify = 0L;

                    while (true)
                    {
                        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        readCts.CancelAfter(TimeSpan.FromSeconds(ReadStallTimeoutSeconds));

                        int read;
                        try
                        {
                            read = await remote.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            throw new TimeoutException($"Соединение зависло при загрузке ({ReadStallTimeoutSeconds} с без данных).");
                        }

                        if (read == 0)
                            break;

                        sha256Hasher?.AppendData(buffer, 0, read);
                        sha1Hasher?.AppendData(buffer, 0, read);
                        await local.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        copied += read;
                        task.DownloadedBytes = copied;

                        var now = Environment.TickCount64;
                        if (now - lastNotify >= 60)
                        {
                            lastNotify = now;
                            onBytesUpdated?.Invoke(copied);
                            if (task.TotalBytes > 0)
                                fileProgress?.Report(Math.Clamp((double)copied / task.TotalBytes * 100.0, 0.0, 100.0));
                            TaskUpdated?.Invoke(this, task);
                        }
                    }

                    if (contentLength.HasValue && contentLength.Value > 0 && copied != contentLength.Value)
                        throw new IOException($"Загрузка оборвалась раньше конца файла ({copied} из {contentLength.Value} байт).");

                    if (copied == 0 && (!contentLength.HasValue || contentLength.Value > 0))
                        throw new IOException("Сервер вернул пустой ответ (0 байт).");

                    task.DownloadedBytes = copied;
                    if (task.TotalBytes <= 0)
                        task.TotalBytes = copied;
                    onBytesUpdated?.Invoke(copied);
                }

                string? verifiedSha1 = null;
                string? verifiedSha256 = null;

                if (sha256Hasher is not null)
                {
                    var actual = Convert.ToHexString(sha256Hasher.GetHashAndReset()).ToLowerInvariant();
                    var expected = task.ExpectedSha256!.Trim();
                    if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Несовпадение SHA-256 (ожидалось {expected[..Math.Min(8, expected.Length)]}..., получено {actual[..8]}...).");
                    verifiedSha256 = actual;
                }
                else if (sha1Hasher is not null)
                {
                    var actual = Convert.ToHexString(sha1Hasher.GetHashAndReset()).ToLowerInvariant();
                    var expected = task.ExpectedSha1!.Trim();
                    if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Несовпадение SHA-1 (ожидалось {expected[..Math.Min(8, expected.Length)]}..., получено {actual[..8]}...).");
                    verifiedSha1 = actual;
                }

                var destKey = Path.GetFullPath(task.DestinationPath);
                var pathGate = _pathLocks.GetOrAdd(destKey, _ => new SemaphoreSlim(1, 1));
                await pathGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    File.Move(partPath, task.DestinationPath, overwrite: true);
                }
                finally
                {
                    pathGate.Release();
                }
                if (verifiedSha1 is not null || verifiedSha256 is not null)
                    RecordVerifiedFile(task.DestinationPath, verifiedSha1, verifiedSha256);

                task.Status = DownloadTaskStatus.Completed;
                fileProgress?.Report(100.0);
                TaskUpdated?.Invoke(this, task);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                TryDeleteFile(partPath);
                task.Status = DownloadTaskStatus.Cancelled;
                TaskUpdated?.Invoke(this, task);
                throw;
            }
            catch (Exception ex)
            {
                TryDeleteFile(partPath);
                lastException = ex;
                if (attempt < MaxRetries)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt * attempt), ct).ConfigureAwait(false);
                }
            }
        }

        task.Status = DownloadTaskStatus.Failed;
        task.ErrorMessage = lastException?.Message ?? "Ошибка загрузки";
        TaskUpdated?.Invoke(this, task);
        throw new IOException($"Ошибка загрузки «{task.Title}» после {MaxRetries} попыток: {task.ErrorMessage}", lastException);
    }

    private async Task<bool> TryDownloadMultiPartAsync(
        HttpClient client,
        DownloadTaskItem task,
        string partPath,
        bool needSha256,
        bool needSha1,
        IProgress<double>? fileProgress,
        Action<long>? onBytesUpdated,
        CancellationToken ct)
    {
        // Probe Range support with a 1-byte GET (works even on CDNs that omit Accept-Ranges on HEAD)
        string resolvedUrl;
        long totalBytes;

        using (var probeReq = new HttpRequestMessage(HttpMethod.Get, task.Url))
        {
            probeReq.Headers.Range = new RangeHeaderValue(0, 0);
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(15));

            using var probeResp = await client.SendAsync(probeReq, HttpCompletionOption.ResponseHeadersRead, probeCts.Token).ConfigureAwait(false);
            if (probeResp.StatusCode != HttpStatusCode.PartialContent)
                return false;

            var rangeLen = probeResp.Content.Headers.ContentRange?.Length;
            if (!rangeLen.HasValue || rangeLen.Value < MultiPartThresholdBytes)
                return false;

            totalBytes = rangeLen.Value;
            resolvedUrl = probeResp.RequestMessage?.RequestUri?.ToString() ?? task.Url;
            // Drain the single probe byte so SocketsHttpHandler can reuse the warm TLS connection
            _ = await probeResp.Content.ReadAsByteArrayAsync(probeCts.Token).ConfigureAwait(false);
        }

        task.Status = DownloadTaskStatus.Running;
        task.ErrorMessage = null;
        task.TotalBytes = totalBytes;
        task.DownloadedBytes = 0;
        TaskUpdated?.Invoke(this, task);

        var segmentCount = totalBytes >= 24 * 1024 * 1024 ? 6 : 4;
        var segmentSize = (totalBytes + segmentCount - 1) / segmentCount;
        long totalCopied = 0;
        long lastNotify = 0;

        using (var fileHandle = File.OpenHandle(
            partPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            FileOptions.Asynchronous,
            preallocationSize: totalBytes))
        {
            RandomAccess.SetLength(fileHandle, totalBytes);

            var segmentTasks = new Task[segmentCount];
            for (var i = 0; i < segmentCount; i++)
            {
                var start = i * segmentSize;
                var end = Math.Min(totalBytes - 1, start + segmentSize - 1);
                if (start > end)
                {
                    segmentTasks[i] = Task.CompletedTask;
                    continue;
                }

                segmentTasks[i] = DownloadSegmentAsync(
                    client,
                    resolvedUrl,
                    fileHandle,
                    start,
                    end,
                    delta =>
                    {
                        var nowCopied = Interlocked.Add(ref totalCopied, delta);
                        task.DownloadedBytes = nowCopied;

                        var now = Environment.TickCount64;
                        var prev = Volatile.Read(ref lastNotify);
                        if (now - prev >= 60 && Interlocked.CompareExchange(ref lastNotify, now, prev) == prev)
                        {
                            onBytesUpdated?.Invoke(nowCopied);
                            fileProgress?.Report(Math.Clamp((double)nowCopied / totalBytes * 100.0, 0.0, 100.0));
                            TaskUpdated?.Invoke(this, task);
                        }
                    },
                    ct);
            }

            await Task.WhenAll(segmentTasks).ConfigureAwait(false);
        }

        task.DownloadedBytes = totalBytes;
        onBytesUpdated?.Invoke(totalBytes);

        string? verifiedSha1 = null;
        string? verifiedSha256 = null;

        if (needSha256)
        {
            var actual = await ComputeHashHexAsync(partPath, useSha256: true, ct).ConfigureAwait(false);
            var expected = task.ExpectedSha256!.Trim();
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Несовпадение SHA-256 (ожидалось {expected[..Math.Min(8, expected.Length)]}..., получено {actual[..8]}...).");
            verifiedSha256 = actual;
        }
        else if (needSha1)
        {
            var actual = await ComputeHashHexAsync(partPath, useSha256: false, ct).ConfigureAwait(false);
            var expected = task.ExpectedSha1!.Trim();
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Несовпадение SHA-1 (ожидалось {expected[..Math.Min(8, expected.Length)]}..., получено {actual[..8]}...).");
            verifiedSha1 = actual;
        }

        File.Move(partPath, task.DestinationPath, overwrite: true);
        if (verifiedSha1 is not null || verifiedSha256 is not null)
            RecordVerifiedFile(task.DestinationPath, verifiedSha1, verifiedSha256);

        task.Status = DownloadTaskStatus.Completed;
        fileProgress?.Report(100.0);
        TaskUpdated?.Invoke(this, task);
        return true;
    }

    private static async Task DownloadSegmentAsync(
        HttpClient client,
        string url,
        Microsoft.Win32.SafeHandles.SafeFileHandle fileHandle,
        long start,
        long end,
        Action<int> onBytesRead,
        CancellationToken ct)
    {
        var offset = start;
        var buffer = new byte[131072];

        for (var attempt = 1; attempt <= MaxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Range = new RangeHeaderValue(offset, end);

                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headerCts.CancelAfter(TimeSpan.FromSeconds(ReadStallTimeoutSeconds));

                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token).ConfigureAwait(false);
                if (resp.StatusCode != HttpStatusCode.PartialContent)
                    throw new IOException($"Ожидался HTTP 206 Partial Content для сегмента, получено HTTP {(int)resp.StatusCode}.");

                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                while (offset <= end)
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readCts.CancelAfter(TimeSpan.FromSeconds(ReadStallTimeoutSeconds));

                    int read;
                    try
                    {
                        var remaining = (int)Math.Min(buffer.Length, end - offset + 1);
                        read = await stream.ReadAsync(buffer.AsMemory(0, remaining), readCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new TimeoutException($"Таймаут чтения сегмента ({ReadStallTimeoutSeconds} с).");
                    }

                    if (read == 0)
                        break;

                    await RandomAccess.WriteAsync(fileHandle, buffer.AsMemory(0, read), offset, ct).ConfigureAwait(false);
                    offset += read;
                    onBytesRead(read);
                }

                if (offset > end)
                    return;

                throw new IOException($"Неполный сегмент: получено {offset - start} из {end - start + 1} байт.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch when (attempt < MaxRetries)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(400 * attempt * attempt), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> IsExistingFileValidAsync(DownloadTaskItem task, bool verifyHashes, CancellationToken ct)
    {
        var info = new FileInfo(task.DestinationPath);
        if (!info.Exists || info.Length == 0)
            return false;

        if (task.TotalBytes > 0 && info.Length != task.TotalBytes)
            return false;

        if (!verifyHashes)
            return true;

        var expectedSha256 = string.IsNullOrWhiteSpace(task.ExpectedSha256) ? null : task.ExpectedSha256.Trim();
        var expectedSha1 = string.IsNullOrWhiteSpace(task.ExpectedSha1) ? null : task.ExpectedSha1.Trim();
        if (expectedSha256 is null && expectedSha1 is null)
            return true;

        var fullPath = Path.GetFullPath(task.DestinationPath);
        var mtimeTicks = info.LastWriteTimeUtc.Ticks;

        if (_verifiedCache.TryGetValue(fullPath, out var cached) &&
            cached.Size == info.Length &&
            cached.LastWriteUtcTicks == mtimeTicks)
        {
            if (expectedSha256 is not null && string.Equals(cached.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                return true;
            if (expectedSha256 is null && expectedSha1 is not null && string.Equals(cached.Sha1, expectedSha1, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        if (expectedSha256 is not null)
        {
            var actual = await ComputeHashHexAsync(fullPath, useSha256: true, ct).ConfigureAwait(false);
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                return false;

            UpsertVerifiedRecord(fullPath, info.Length, mtimeTicks, sha1: null, sha256: actual);
            return true;
        }

        if (expectedSha1 is not null)
        {
            var actual = await ComputeHashHexAsync(fullPath, useSha256: false, ct).ConfigureAwait(false);
            if (!string.Equals(actual, expectedSha1, StringComparison.OrdinalIgnoreCase))
                return false;

            UpsertVerifiedRecord(fullPath, info.Length, mtimeTicks, sha1: actual, sha256: null);
            return true;
        }

        return true;
    }

    private void RecordVerifiedFile(string filePath, string? sha1, string? sha256)
    {
        try
        {
            var fullPath = Path.GetFullPath(filePath);
            var info = new FileInfo(fullPath);
            if (info.Exists && info.Length > 0)
                UpsertVerifiedRecord(fullPath, info.Length, info.LastWriteTimeUtc.Ticks, sha1, sha256);
        }
        catch
        {
            // Cache update is best-effort
        }
    }

    private void UpsertVerifiedRecord(string fullPath, long size, long mtimeTicks, string? sha1, string? sha256)
    {
        _verifiedCache.AddOrUpdate(
            fullPath,
            _ => new VerifiedFileRecord(size, mtimeTicks, sha1, sha256),
            (_, existing) => existing.Size == size && existing.LastWriteUtcTicks == mtimeTicks
                ? new VerifiedFileRecord(size, mtimeTicks, sha1 ?? existing.Sha1, sha256 ?? existing.Sha256)
                : new VerifiedFileRecord(size, mtimeTicks, sha1, sha256));
        Interlocked.Exchange(ref _cacheDirty, 1);
    }

    private string? GetVerifiedCachePath() =>
        _pathService is null ? null : Path.Combine(_pathService.CacheDirectory, "verified-hashes.json");

    private void EnsureVerifiedCacheLoaded()
    {
        if (_cacheLoaded)
            return;

        _cacheIoLock.Wait();
        try
        {
            if (_cacheLoaded)
                return;

            var path = GetVerifiedCachePath();
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                try
                {
                    var json = File.ReadAllText(path);
                    var dict = JsonSerializer.Deserialize<Dictionary<string, VerifiedFileRecord>>(json);
                    if (dict is not null)
                    {
                        foreach (var kv in dict)
                            _verifiedCache[kv.Key] = kv.Value;
                    }
                }
                catch
                {
                    // Corrupted cache will regenerate on next verification
                }
            }

            _cacheLoaded = true;
        }
        finally
        {
            _cacheIoLock.Release();
        }
    }

    private void FlushVerifiedCacheInBackgroundIfDirty()
    {
        if (Interlocked.Exchange(ref _cacheDirty, 0) == 0)
            return;

        var path = GetVerifiedCachePath();
        if (string.IsNullOrWhiteSpace(path))
            return;

        _ = Task.Run(async () =>
        {
            await _cacheIoLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);

                var snapshot = new Dictionary<string, VerifiedFileRecord>(_verifiedCache, StringComparer.OrdinalIgnoreCase);
                var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
                try
                {
                    var json = JsonSerializer.Serialize(snapshot);
                    await File.WriteAllTextAsync(tmp, json).ConfigureAwait(false);
                    File.Move(tmp, path, overwrite: true);
                }
                finally
                {
                    TryDeleteFile(tmp);
                }
            }
            catch
            {
                // Non-critical cache flush failure
            }
            finally
            {
                _cacheIoLock.Release();
            }
        });
    }

    private static long SafeFileLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    private static async Task<string> ComputeHashHexAsync(string path, bool useSha256, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = useSha256
            ? await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)
            : await SHA1.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private void TrackTask(DownloadTaskItem task)
    {
        lock (_tasksLock)
        {
            _recentTasks.Insert(0, task);
            if (_recentTasks.Count > MaxTrackedTasks)
                _recentTasks.RemoveRange(MaxTrackedTasks, _recentTasks.Count - MaxTrackedTasks);
        }

        TaskUpdated?.Invoke(this, task);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore cleanup errors
        }
    }
}
