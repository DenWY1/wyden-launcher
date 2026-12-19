namespace Wyden.UI.Services;

/// <summary>
/// Ensures only one Wyden Launcher instance runs per Windows user session.
/// Launching a second copy signals the existing window to restore/activate and exits immediately.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private const string MutexName = @"Local\WydenLauncher_SingleInstance_v1";
    private const string ActivateEventName = @"Local\WydenLauncher_ActivateEvent_v1";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activateEvent;
    private readonly ManualResetEventSlim _shutdownEvent = new(false);
    private Thread? _listenerThread;
    private bool _disposed;

    public bool IsPrimaryInstance { get; }

    public event EventHandler? ActivationRequested;

    private SingleInstanceGuard(Mutex mutex, EventWaitHandle activateEvent, bool isPrimary)
    {
        _mutex = mutex;
        _activateEvent = activateEvent;
        IsPrimaryInstance = isPrimary;
    }

    public static SingleInstanceGuard Acquire()
    {
        var mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        var activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);

        if (!createdNew)
        {
            try { activateEvent.Set(); } catch { /* ignore */ }
            return new SingleInstanceGuard(mutex, activateEvent, isPrimary: false);
        }

        return new SingleInstanceGuard(mutex, activateEvent, isPrimary: true);
    }

    public void StartListening()
    {
        if (!IsPrimaryInstance || _listenerThread is not null)
            return;

        _listenerThread = new Thread(ListenLoop)
        {
            IsBackground = true,
            Name = "Wyden-SingleInstanceListener"
        };
        _listenerThread.Start();
    }

    private void ListenLoop()
    {
        var handles = new WaitHandle[] { _activateEvent, _shutdownEvent.WaitHandle };
        while (true)
        {
            try
            {
                var idx = WaitHandle.WaitAny(handles);
                if (idx == 0)
                    ActivationRequested?.Invoke(this, EventArgs.Empty);
                else
                    break;
            }
            catch
            {
                break;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _shutdownEvent.Set();
        try { _listenerThread?.Join(500); } catch { /* ignore */ }
        _shutdownEvent.Dispose();
        _activateEvent.Dispose();

        if (IsPrimaryInstance)
        {
            try { _mutex.ReleaseMutex(); } catch { /* ignore */ }
        }
        _mutex.Dispose();
    }
}
