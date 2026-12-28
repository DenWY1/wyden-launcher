using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace Wyden.UI.Services;

public static class ProcessMemoryTrimmer
{
    private static readonly object DebounceLock = new();
    private static CancellationTokenSource? _debounceCts;
    private static long _burstStartTickUtc;
    private static long _lastTrimTickUtc;
    private static int _trimRunning;

    public static void ScheduleDebouncedTrim(
        int delayMs = 1200,
        bool compactLoh = true,
        bool trimWorkingSet = true,
        int minCooldownSeconds = 2,
        int maxDeferralMs = 2800)
    {
        CancellationToken token;
        var triggerImmediateBurstTrim = false;
        var now = Environment.TickCount64;

        lock (DebounceLock)
        {
            if (_burstStartTickUtc == 0)
                _burstStartTickUtc = now;
            else if (maxDeferralMs > 0 && now - _burstStartTickUtc >= maxDeferralMs)
            {
                _burstStartTickUtc = now;
                triggerImmediateBurstTrim = true;
            }

            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = new CancellationTokenSource();
            token = _debounceCts.Token;
        }

        if (triggerImmediateBurstTrim)
            RequestTrim(compactLoh: false, trimWorkingSet: trimWorkingSet, minCooldownSeconds: 2, blockingGc: false);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token);
                if (token.IsCancellationRequested)
                    return;

                lock (DebounceLock)
                {
                    _burstStartTickUtc = 0;
                }

                RequestTrim(compactLoh, trimWorkingSet, minCooldownSeconds, blockingGc: true);
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer navigation or interaction
            }
        });
    }

    public static void CancelScheduledTrim()
    {
        lock (DebounceLock)
        {
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;
            _burstStartTickUtc = 0;
        }
    }

    public static void RequestTrim(
        bool compactLoh = true,
        bool trimWorkingSet = true,
        int minCooldownSeconds = 8,
        bool blockingGc = true)
    {
        var now = Environment.TickCount64;
        var prev = Volatile.Read(ref _lastTrimTickUtc);
        if (prev > 0 && now - prev < minCooldownSeconds * 1000L)
            return;

        if (Interlocked.CompareExchange(ref _trimRunning, 1, 0) != 0)
            return;

        Volatile.Write(ref _lastTrimTickUtc, now);

        _ = Task.Run(() =>
        {
            try
            {
                if (blockingGc)
                {
                    if (compactLoh)
                        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;

                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: compactLoh);
                    GC.WaitForPendingFinalizers();
                    if (compactLoh)
                    {
                        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    }
                }
                else
                {
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false);
                }

                if (trimWorkingSet && OperatingSystem.IsWindows())
                {
                    using var proc = Process.GetCurrentProcess();
                    _ = SetProcessWorkingSetSizeEx(proc.Handle, (nint)(-1), (nint)(-1), 0);
                }
            }
            catch
            {
                // Best-effort memory trim; never throw
            }
            finally
            {
                Volatile.Write(ref _trimRunning, 0);
            }
        });
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSizeEx(nint hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize, uint flags);
}
