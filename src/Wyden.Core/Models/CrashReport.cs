namespace Wyden.Core.Models;

public enum CrashSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
    Critical = 3
}

public sealed class CrashReport
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string InstanceId { get; set; } = string.Empty;
    public string InstanceName { get; set; } = string.Empty;
    public int ExitCode { get; set; }
    public string RuleId { get; set; } = "unknown";
    public string? CrashReportFilePath { get; set; }
    public string LogExcerpt { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Explanation { get; set; } = string.Empty;
    public string? TechnicalRootCause { get; set; }
    public List<string> SuspectedMods { get; set; } = [];
    public List<string> SuggestedActions { get; set; } = [];
    public CrashSeverity Severity { get; set; } = CrashSeverity.Error;
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;
}
