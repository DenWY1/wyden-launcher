namespace Wyden.Core.Models;

public enum DownloadTaskStatus
{
    Queued = 0,
    Running = 1,
    Completed = 2,
    Failed = 3,
    Cancelled = 4
}

public sealed class DownloadTaskItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;
    public string? ExpectedSha1 { get; set; }
    public string? ExpectedSha256 { get; set; }
    public long TotalBytes { get; set; }
    public long DownloadedBytes { get; set; }
    public DownloadTaskStatus Status { get; set; } = DownloadTaskStatus.Queued;
    public string? ErrorMessage { get; set; }
}
