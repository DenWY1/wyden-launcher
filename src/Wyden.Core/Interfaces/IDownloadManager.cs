using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public sealed record DownloadBatchProgress(
    string BatchTitle,
    int CompletedFiles,
    int TotalFiles,
    long DownloadedBytes,
    long TotalBytes,
    string? CurrentItemTitle)
{
    public double Percentage =>
        TotalBytes > 0
            ? Math.Clamp((double)DownloadedBytes / TotalBytes * 100.0, 0.0, 100.0)
            : TotalFiles > 0
                ? Math.Clamp((double)CompletedFiles / TotalFiles * 100.0, 0.0, 100.0)
                : 0.0;
}

public interface IDownloadManager
{
    event EventHandler<DownloadBatchProgress>? BatchProgressChanged;
    event EventHandler<DownloadTaskItem>? TaskUpdated;

    IReadOnlyList<DownloadTaskItem> GetRecentTasks();
    void ClearCompleted();

    Task DownloadFileAsync(DownloadTaskItem task, IProgress<double>? progress = null, CancellationToken ct = default);
    Task DownloadBatchAsync(string batchTitle, IReadOnlyList<DownloadTaskItem> tasks, IProgress<DownloadBatchProgress>? progress = null, CancellationToken ct = default);
}
