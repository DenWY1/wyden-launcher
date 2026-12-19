using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public interface IJavaManager
{
    Task<IReadOnlyList<JavaRuntime>> GetAvailableRuntimesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<JavaRuntime>> ScanSystemJavaAsync(CancellationToken ct = default);
    Task<JavaRuntime> EnsureJavaMajorVersionAsync(int majorVersion, IProgress<double>? progress = null, CancellationToken ct = default);
}
