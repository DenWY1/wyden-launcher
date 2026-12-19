using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Downloads;

/// <summary>
/// Многопоточный менеджер загрузок с проверкой SHA-1 / SHA-256, атомарной записью (.part) и автоматическими ретраями.
/// Все сетевые запросы проходят через единый IHttpClientFactoryService (с поддержкой прокси).
/// </summary>
public sealed class DownloadManager : IDownloadManager
{
    private const int MaxRetries = 3;
    private const int MaxTrackedTasks = 200;

    private readonly IHttpClientFactoryService _httpFactory;
    private readonly ISettingsStore _settingsStore;
    private readonly object _tasksLock = new();
    private readonly List<DownloadTaskItem> _recentTasks = [];

    public DownloadManager(
        IHttpClientFactoryService httpFactory,
        ISettingsStore settingsStore)
    {
        _httpFactory = httpFactory;
        _settingsStore = settingsStore;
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

        var verifyHashes = _settingsStore.Current.VerifyDownloadHashes;
        if (await IsExistingFileValidAsync(task, verifyHashes, ct).ConfigureAwait(false))
        {
            var info = new FileInfo(task.DestinationPath);
            task.TotalBytes = info.Length;
            task.DownloadedBytes = info.Length;
            task.Status = DownloadTaskStatus.Completed;
            progress?.Report(100.0);
            TaskUpdated?.Invoke(this, task);
            return;
        }

        await DownloadSingleWithRetriesAsync(task, verifyHashes, progress, null, ct).ConfigureAwait(false);
    }

    public async Task DownloadBatchAsync(
        string batchTitle,
        IReadOnlyList<DownloadTaskItem> tasks,
        IProgress<DownloadBatchProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (tasks.Count == 0)
            return;

        var verifyHashes = _settingsStore.Current.VerifyDownloadHashes;
        var baseConcurrency = Math.Clamp(_settingsStore.Current.MaxConcurrentDownloads, 2, 16);
        var maxConcurrency = tasks.Count >= 100
            ? Math.Clamp(Math.Max(baseConcurrency, 12), 4, 24)
            : baseConcurrency;

        // Quick pre-check: separate already-valid files from files actually needing download
        var pending = new List<DownloadTaskItem>();
        var totalFiles = tasks.Count;
        var completedFiles = 0;
        long totalBytes = tasks.Sum(t => Math.Max(0, t.TotalBytes));
        long downloadedBytes = 0;

        foreach (var t in tasks)
        {
            if (await IsExistingFileValidAsync(t, verifyHashes, ct).ConfigureAwait(false))
            {
                var len = new FileInfo(t.DestinationPath).Length;
                t.TotalBytes = t.TotalBytes > 0 ? t.TotalBytes : len;
                t.DownloadedBytes = t.TotalBytes;
                t.Status = DownloadTaskStatus.Completed;
                completedFiles++;
                downloadedBytes += t.TotalBytes;
            }
            else
            {
                t.Status = DownloadTaskStatus.Queued;
                pending.Add(t);
            }
        }

        if (pending.Count == 0)
        {
            var done = new DownloadBatchProgress(batchTitle, totalFiles, totalFiles, totalBytes, totalBytes, null);
            progress?.Report(done);
            BatchProgressChanged?.Invoke(this, done);
            return;
        }

        // Track up to 40 representative pending items in UI queue to keep list crisp
        foreach (var item in pending.Take(40))
            TrackTask(item);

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

        ReportBatch(pending[0].Title, force: true);

        var errors = new ConcurrentBag<string>();
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxConcurrency,
            CancellationToken = ct
        };

        await Parallel.ForEachAsync(pending, parallelOptions, async (item, token) =>
        {
            try
            {
                var prevReportedBytes = 0L;
                await DownloadSingleWithRetriesAsync(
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
                    token).ConfigureAwait(false);

                // Ensure totalBytes/downloadedBytes stay balanced if server didn't report upfront size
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

        if (!errors.IsEmpty)
        {
            var sample = string.Join("; ", errors.Take(3));
            throw new IOException($"Не удалось скачать {errors.Count} файл(ов): {sample}");
        }
    }

    private async Task DownloadSingleWithRetriesAsync(
        DownloadTaskItem task,
        bool verifyHashes,
        IProgress<double>? fileProgress,
        Action<long>? onBytesUpdated,
        CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(task.DestinationPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var partPath = $"{task.DestinationPath}.{Guid.NewGuid():N}.part";
        Exception? lastException = null;

        for (var attempt = 1; attempt <= MaxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                task.Status = DownloadTaskStatus.Running;
                task.ErrorMessage = null;
                task.DownloadedBytes = 0;
                TaskUpdated?.Invoke(this, task);

                using var client = _httpFactory.CreateClient("downloads");
                client.DefaultRequestHeaders.Accept.Clear();
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
                using var response = await client.GetAsync(task.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                var contentLength = response.Content.Headers.ContentLength;
                if (contentLength.HasValue && contentLength.Value > 0)
                    task.TotalBytes = contentLength.Value;

                await using (var remote = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var local = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buffer = new byte[81920];
                    long copied = 0;
                    var lastNotify = 0L;

                    while (true)
                    {
                        var read = await remote.ReadAsync(buffer, ct).ConfigureAwait(false);
                        if (read == 0)
                            break;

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

                    task.DownloadedBytes = copied;
                    if (task.TotalBytes <= 0)
                        task.TotalBytes = copied;
                    onBytesUpdated?.Invoke(copied);
                }

                if (verifyHashes)
                {
                    await VerifyFileHashOrThrowAsync(partPath, task.ExpectedSha1, task.ExpectedSha256, ct).ConfigureAwait(false);
                }

                File.Move(partPath, task.DestinationPath, overwrite: true);
                task.Status = DownloadTaskStatus.Completed;
                fileProgress?.Report(100.0);
                TaskUpdated?.Invoke(this, task);
                return;
            }
            catch (OperationCanceledException)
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

    private static async Task<bool> IsExistingFileValidAsync(DownloadTaskItem task, bool verifyHashes, CancellationToken ct)
    {
        if (!File.Exists(task.DestinationPath))
            return false;

        var info = new FileInfo(task.DestinationPath);
        if (info.Length == 0)
            return false;

        if (task.TotalBytes > 0 && info.Length != task.TotalBytes)
            return false;

        if (!verifyHashes)
            return true;

        if (!string.IsNullOrWhiteSpace(task.ExpectedSha256))
        {
            var actual = await ComputeHashHexAsync(task.DestinationPath, useSha256: true, ct).ConfigureAwait(false);
            return string.Equals(actual, task.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(task.ExpectedSha1))
        {
            var actual = await ComputeHashHexAsync(task.DestinationPath, useSha256: false, ct).ConfigureAwait(false);
            return string.Equals(actual, task.ExpectedSha1.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    private static async Task VerifyFileHashOrThrowAsync(string path, string? sha1, string? sha256, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(sha256))
        {
            var actual = await ComputeHashHexAsync(path, useSha256: true, ct).ConfigureAwait(false);
            if (!string.Equals(actual, sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Несовпадение SHA-256 (ожидалось {sha256[..8]}..., получено {actual[..8]}...).");
        }
        else if (!string.IsNullOrWhiteSpace(sha1))
        {
            var actual = await ComputeHashHexAsync(path, useSha256: false, ct).ConfigureAwait(false);
            if (!string.Equals(actual, sha1.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Несовпадение SHA-1 (ожидалось {sha1[..8]}..., получено {actual[..8]}...).");
        }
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
