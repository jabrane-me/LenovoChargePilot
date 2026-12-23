using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;
using ChargePilot.Core;

namespace ChargePilot.Engine;

/// <summary>
/// Wakes the Guardian loop when Windows power telemetry changes or the system
/// resumes from sleep, and intercepts OS suspend (PBT_APMSUSPEND) via
/// PowerRegisterSuspendResumeNotification so Conservation is restored before
/// lid-close / sleep leaves the EC charging unchecked.
/// </summary>
public sealed class PowerStatusChangeMonitor : IAsyncDisposable
{
    private static readonly TimeSpan SuspendCallbackTimeout = TimeSpan.FromMilliseconds(2_000);

    private readonly IBatteryTelemetrySource telemetrySource;
    private readonly Func<TimeSpan> intervalProvider;
    private readonly IClock clock;
    private readonly Func<CancellationToken, Task>? onSystemSuspending;
    private readonly IDisposable? suspendRegistration;
    private readonly Channel<bool> changes = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = false,
            SingleWriter = false,
        });
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task monitorTask;
    private bool disposed;

    public PowerStatusChangeMonitor(
        IBatteryTelemetrySource telemetrySource,
        Func<TimeSpan> intervalProvider,
        Func<CancellationToken, Task>? onSystemSuspending = null,
        IClock? clock = null)
        : this(
            telemetrySource,
            intervalProvider,
            onSystemSuspending,
            clock,
            OperatingSystem.IsWindows() ? WindowsSuspendResumeNotifier.Instance : null)
    {
    }

    internal PowerStatusChangeMonitor(
        IBatteryTelemetrySource telemetrySource,
        Func<TimeSpan> intervalProvider,
        Func<CancellationToken, Task>? onSystemSuspending,
        IClock? clock,
        ISuspendResumeNotifier? suspendResumeNotifier)
    {
        this.telemetrySource = telemetrySource ?? throw new ArgumentNullException(nameof(telemetrySource));
        this.intervalProvider = intervalProvider ?? throw new ArgumentNullException(nameof(intervalProvider));
        this.onSystemSuspending = onSystemSuspending;
        this.clock = clock ?? new SystemClock();

        if (suspendResumeNotifier is not null)
        {
            try
            {
                suspendRegistration = suspendResumeNotifier.Register(HandleSystemSuspending, HandleSystemResumed);
            }
            catch
            {
                // Keep the resilient telemetry monitor running even if native
                // OS notification registration fails in a restricted host.
                suspendRegistration = null;
            }
        }

        monitorTask = MonitorAsync(lifetime.Token);
    }

    public bool IsNativeSuspendHookRegistered => suspendRegistration is not null;

    public async ValueTask WaitAsync(CancellationToken cancellationToken = default)
    {
        while (await changes.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (changes.Reader.TryRead(out _))
            {
                return;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        try
        {
            suspendRegistration?.Dispose();
        }
        catch
        {
            // Best-effort unregister on shutdown.
        }

        lifetime.Cancel();
        changes.Writer.TryComplete();
        try
        {
            await monitorTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            // Expected during Agent shutdown.
        }
        finally
        {
            lifetime.Dispose();
        }
    }

    private void HandleSystemSuspending()
    {
        Func<CancellationToken, Task>? handler = onSystemSuspending;
        if (handler is null || lifetime.IsCancellationRequested)
        {
            return;
        }

        try
        {
            using var suspendCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            suspendCts.CancelAfter(SuspendCallbackTimeout);
            // Windows waits synchronously on the DEVICE_NOTIFY_CALLBACK thread
            // for up to ~2s before entering sleep.
            Task.Run(() => handler(suspendCts.Token), suspendCts.Token)
                .GetAwaiter()
                .GetResult();
        }
        catch
        {
            // Never propagate a managed exception across the Win32 callback boundary.
        }
    }

    private void HandleSystemResumed()
    {
        if (!lifetime.IsCancellationRequested)
        {
            changes.Writer.TryWrite(true);
        }
    }

    private async Task MonitorAsync(CancellationToken cancellationToken)
    {
        BatteryTelemetry? previous = null;
        long previousTimestamp = clock.GetTimestamp();

        while (!cancellationToken.IsCancellationRequested)
        {
            TimeSpan interval;
            try
            {
                interval = intervalProvider();
                if (interval <= TimeSpan.Zero)
                {
                    interval = TimeSpan.FromSeconds(1);
                }
            }
            catch
            {
                interval = TimeSpan.FromSeconds(1);
            }

            if (previous is not null)
            {
                await clock.DelayAsync(interval, cancellationToken).ConfigureAwait(false);
            }

            BatteryTelemetry current;
            try
            {
                current = await telemetrySource.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // Transient telemetry read failure must never kill the monitor loop.
                await clock.DelayAsync(interval, cancellationToken).ConfigureAwait(false);
                previousTimestamp = clock.GetTimestamp();
                continue;
            }

            TimeSpan elapsed = clock.GetElapsedTime(previousTimestamp);
            if (previous is not null)
            {
                bool schedulerGap = elapsed > interval + interval;
                if (schedulerGap || HasPowerStatusChanged(previous, current))
                {
                    // A long monotonic gap commonly means suspend/resume.
                    changes.Writer.TryWrite(true);
                }
            }

            previous = current;
            previousTimestamp = clock.GetTimestamp();
        }
    }

    private static bool HasPowerStatusChanged(
        BatteryTelemetry previous,
        BatteryTelemetry current) =>
        previous.Percentage != current.Percentage
        || previous.AcState != current.AcState
        || previous.ChargingState != current.ChargingState
        || previous.BatteryPresent != current.BatteryPresent;
}

internal interface ISuspendResumeNotifier
{
    IDisposable? Register(Action onSuspending, Action onResumed);
}

internal sealed class WindowsSuspendResumeNotifier : ISuspendResumeNotifier
{
    private const uint DeviceNotifyCallback = 2;
    private const uint PbtApmSuspend = 0x0004;
    private const uint PbtApmResumeSuspend = 0x0007;
    private const uint PbtApmResumeAutomatic = 0x0012;
    private const uint PbtApmPowerStatusChange = 0x000A;

    private WindowsSuspendResumeNotifier()
    {
    }

    public static WindowsSuspendResumeNotifier Instance { get; } = new();

    [SupportedOSPlatform("windows")]
    public IDisposable? Register(Action onSuspending, Action onResumed)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        DeviceNotifyCallbackRoutine callback = (_, type, _) =>
        {
            switch (type)
            {
                case PbtApmSuspend:
                    onSuspending();
                    break;
                case PbtApmResumeAutomatic:
                case PbtApmResumeSuspend:
                case PbtApmPowerStatusChange:
                    onResumed();
                    break;
            }

            return 0;
        };

        var parameters = new DeviceNotifySubscribeParameters
        {
            Callback = Marshal.GetFunctionPointerForDelegate(callback),
            Context = IntPtr.Zero,
        };

        uint result = NativeMethods.PowerRegisterSuspendResumeNotification(
            DeviceNotifyCallback,
            ref parameters,
            out IntPtr registrationHandle);
        if (result != 0 || registrationHandle == IntPtr.Zero)
        {
            return null;
        }

        return new RegistrationHandle(registrationHandle, callback);
    }

    private sealed class RegistrationHandle : IDisposable
    {
        // Keep the managed delegate rooted until AFTER PowerUnregisterSuspendResumeNotification.
        private readonly DeviceNotifyCallbackRoutine pinnedCallback;
        private IntPtr handle;

        public RegistrationHandle(IntPtr handle, DeviceNotifyCallbackRoutine callback)
        {
            this.handle = handle;
            pinnedCallback = callback;
        }

        [SupportedOSPlatform("windows")]
        public void Dispose()
        {
            IntPtr current = Interlocked.Exchange(ref handle, IntPtr.Zero);
            if (current != IntPtr.Zero)
            {
                _ = NativeMethods.PowerUnregisterSuspendResumeNotification(current);
                GC.KeepAlive(pinnedCallback);
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceNotifySubscribeParameters
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    private static class NativeMethods
    {
        [DllImport("PowrProf.dll", ExactSpelling = true)]
        internal static extern uint PowerRegisterSuspendResumeNotification(
            uint flags,
            ref DeviceNotifySubscribeParameters recipient,
            out IntPtr registrationHandle);

        [DllImport("PowrProf.dll", ExactSpelling = true)]
        internal static extern uint PowerUnregisterSuspendResumeNotification(
            IntPtr registrationHandle);
    }
}
