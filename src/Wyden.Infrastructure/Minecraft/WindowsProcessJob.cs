using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Wyden.Infrastructure.Minecraft;

/// <summary>
/// Легковесная обёртка над Win32 Job Object для отслеживания дочерних процессов, порождённых модами Minecraft
/// (например, фоновых скриптов вроде LyricsPlus gsmtc_bridge.ps1).
/// Не ставит KILL_ON_JOB_CLOSE, поэтому закрытие лаунчера не завершает активную игру,
/// но при завершении самой игры TerminateRemainingChildrenAndDispose() чисто убирает осиротевшие дочерние процессы.
/// </summary>
internal sealed class WindowsProcessJob : IDisposable
{
    private IntPtr _jobHandle;

    private WindowsProcessJob(IntPtr jobHandle)
    {
        _jobHandle = jobHandle;
    }

    public static WindowsProcessJob? TryAttach(Process process)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
            return null;

        try
        {
            if (!AssignProcessToJobObject(job, process.Handle))
            {
                CloseHandle(job);
                return null;
            }

            return new WindowsProcessJob(job);
        }
        catch
        {
            CloseHandle(job);
            return null;
        }
    }

    public void TerminateRemainingChildrenAndDispose()
    {
        var handle = Interlocked.Exchange(ref _jobHandle, IntPtr.Zero);
        if (handle == IntPtr.Zero)
            return;

        try
        {
            TerminateJobObject(handle, 0);
        }
        catch
        {
            // Best-effort cleanup of orphaned child processes
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _jobHandle, IntPtr.Zero);
        if (handle != IntPtr.Zero)
            CloseHandle(handle);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(IntPtr hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
