using ChargePilot.Client;

namespace ChargePilot.Engine;

/// <summary>
/// Holds a named Windows mutex for the lifetime of a process.
///
/// Windows mutex ownership is thread-affine. The Agent and supervisor both
/// await while the guard is held, so the mutex is owned and released by a
/// dedicated background thread rather than by whichever async continuation
/// happens to dispose the guard.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private static readonly TimeSpan DisposeJoinTimeout = TimeSpan.FromSeconds(2);

    private readonly Mutex mutex;
    private readonly ManualResetEventSlim acquiredSignal = new(false);
    private readonly ManualResetEventSlim releaseSignal = new(false);
    private readonly Thread ownerThread;
    private readonly bool acquired;
    private int disposed;

    private SingleInstanceGuard(Mutex mutex, string name)
    {
        this.mutex = mutex;
        ownerThread = new Thread(() => OwnMutexUntilReleased(name))
        {
            IsBackground = true,
            Name = $"ChargePilot mutex owner ({name})",
        };
        ownerThread.Start();
        acquiredSignal.Wait();
        acquired = mutexIsOwned;
    }

    private bool mutexIsOwned;

    public static bool TryAcquireCurrentUser(out SingleInstanceGuard? guard) =>
        TryAcquire(PipeNameProvider.CurrentUserMutexName, out guard);

    public static bool TryAcquire(string name, out SingleInstanceGuard? guard)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Mutex mutex;
        try
        {
            mutex = new Mutex(initiallyOwned: false, name, out _);
        }
        catch (UnauthorizedAccessException)
        {
            // Another process (for example, elevated in the same session) owns
            // the mutex with a restrictive ACL.
            guard = null;
            return false;
        }

        var candidate = new SingleInstanceGuard(mutex, name);
        if (!candidate.acquired)
        {
            candidate.Dispose();
            guard = null;
            return false;
        }

        guard = candidate;
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        releaseSignal.Set();
        if (Thread.CurrentThread.ManagedThreadId != ownerThread.ManagedThreadId)
        {
            _ = ownerThread.Join(DisposeJoinTimeout);
        }

        mutex.Dispose();
        releaseSignal.Dispose();
        acquiredSignal.Dispose();
    }

    private void OwnMutexUntilReleased(string name)
    {
        try
        {
            try
            {
                mutexIsOwned = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                // The previous process exited without releasing the named
                // mutex. Windows grants ownership to this waiter.
                mutexIsOwned = true;
            }

            acquiredSignal.Set();
            if (!mutexIsOwned)
            {
                return;
            }

            releaseSignal.Wait();
            mutex.ReleaseMutex();
        }
        catch (Exception exception) when (exception is ObjectDisposedException or ApplicationException)
        {
            // Disposal can race with a failed acquisition. The process-scoped
            // handle is closed by the caller after this owner thread exits.
        }
        finally
        {
            if (!acquiredSignal.IsSet)
            {
                acquiredSignal.Set();
            }
        }
    }
}
