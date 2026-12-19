namespace Wyden.Core.Models;

public enum JavaSource
{
    ManagedAdoptium = 0,
    SystemDetected = 1,
    UserSelected = 2
}

public sealed class JavaRuntime
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public int MajorVersion { get; set; }
    public string FullVersion { get; set; } = string.Empty;
    public string Vendor { get; set; } = "Eclipse Adoptium";
    public string ExecutablePath { get; set; } = string.Empty;
    public JavaSource Source { get; set; } = JavaSource.ManagedAdoptium;
    public bool Is64Bit { get; set; } = true;
}
