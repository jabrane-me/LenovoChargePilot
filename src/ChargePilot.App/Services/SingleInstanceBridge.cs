using ChargePilot.Client;

namespace ChargePilot.App;

/// <summary>
/// Per-user single-instance guard for the WPF tray host with cross-process
/// activation signaling: a second manual launch activates the running popup,
/// while a second --startup launch exits quietly.
/// </summary>
public sealed class SingleInstanceBridge : IDisposable
{
    private readonly Mutex mutex;
    private readonly EventWaitHandle activationEvent;
    private readonly ManualResetEventSlim shutdownSignal = new(false);
    private Thread? listenerThread;
    private bool ownsMutex;
    private bool disposed;

    private SingleInstanceBridge(Mutex mutex, EventWaitHandle activationEvent)
    {
        this.mutex = mutex;
        this.activationEvent = activationEvent;
        ownsMutex = true;
    }

    public static string MutexName =>
        $"Local\\ChargePilot.Tray.v1.{ExtractUserToken()}";

    public static string ActivationEventName =>
        $"Local\\ChargePilot.Tray.Activate.v1.{ExtractUserToken()}";

    public static bool TryAcquire(
        out SingleInstanceBridge? bridge,
        bool signalExistingOnDuplicate = true,
        string? customScope = null)
    {
        bridge = null;
        string suffix = string.IsNullOrWhiteSpace(customScope) ? ExtractUserToken() : customScope;
        string mutexName = $"Local\\ChargePilot.Tray.v1.{suffix}";
        string eventName = $"Local\\ChargePilot.Tray.Activate.v1.{suffix}";

        try
        {
            var mutex = new Mutex(initiallyOwned: true, mutexName, out bool createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                if (signalExistingOnDuplicate)
                {
                    TrySignalExistingInstance(eventName);
                }

                return false;
            }

            var activationEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
            bridge = new SingleInstanceBridge(mutex, activationEvent);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
    }

    public void StartListening(Action onActivationRequested)
    {
        ArgumentNullException.ThrowIfNull(onActivationRequested);
        if (disposed || listenerThread is not null)
        {
            return;
        }

        listenerThread = new Thread(() =>
        {
            WaitHandle[] handles = { shutdownSignal.WaitHandle, activationEvent };
            while (!disposed)
            {
                try
                {
                    int signaled = WaitHandle.WaitAny(handles);
                    if (signaled == 0)
                    {
                        return;
                    }

                    if (signaled == 1 && !disposed)
                    {
                        onActivationRequested();
                    }
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch
                {
                    // Ignore transient activation errors and keep listening.
                }
            }
        })
        {
            Name = "ChargePilot.SingleInstanceListener",
            IsBackground = true,
        };
        listenerThread.Start();
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        try
        {
            shutdownSignal.Set();
            listenerThread?.Join(TimeSpan.FromMilliseconds(500));
        }
        catch
        {
            // Best-effort listener stop on exit.
        }

        if (ownsMutex)
        {
            ownsMutex = false;
            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Process is already exiting or mutex ownership was released.
            }
        }

        mutex.Dispose();
        activationEvent.Dispose();
        shutdownSignal.Dispose();
    }

    private static void TrySignalExistingInstance(string eventName)
    {
        try
        {
            using EventWaitHandle existing = EventWaitHandle.OpenExisting(eventName);
            existing.Set();
        }
        catch
        {
            // Existing instance may still be starting or exiting.
        }
    }

    private static string ExtractUserToken()
    {
        const string prefix = "ChargePilot.Agent.v1.";
        string pipeName = PipeNameProvider.CurrentUserPipeName;
        return pipeName.StartsWith(prefix, StringComparison.Ordinal)
            ? pipeName[prefix.Length..]
            : "current-user";
    }
}
