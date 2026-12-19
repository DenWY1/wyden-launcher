using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public interface ICrashAnalyzer
{
    Task<CrashReport> AnalyzeAsync(string instanceId, int exitCode, string recentLogOutput, CancellationToken ct = default);
}
