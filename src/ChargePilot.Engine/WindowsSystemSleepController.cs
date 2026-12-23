using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ChargePilot.Core;

namespace ChargePilot.Engine;

/// <summary>
/// Requests the ordinary Windows sleep transition after the Agent has
/// restored and verified Conservation. It never forces a critical sleep or
/// changes hibernate, timeout, or power-plan settings.
/// </summary>
public sealed class WindowsSystemSleepController : ISystemSleepController
{
    private readonly IWindowsSuspendNativeApi nativeApi;

    public WindowsSystemSleepController()
        : this(WindowsSuspendNativeApi.Instance)
    {
    }

    internal WindowsSystemSleepController(IWindowsSuspendNativeApi nativeApi)
    {
        this.nativeApi = nativeApi ?? throw new ArgumentNullException(nameof(nativeApi));
    }

    public string Backend => "Windows SetSuspendState / sleep";

    public ValueTask<bool> RequestSleepAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!nativeApi.IsSupported)
        {
            return ValueTask.FromResult(false);
        }

        // hibernate=false, forceCritical=false, disableWakeEvent=false.
        bool requested = nativeApi.SetSuspendState(
            hibernate: false,
            forceCritical: false,
            disableWakeEvent: false,
            out _);
        return ValueTask.FromResult(requested);
    }
}

internal interface IWindowsSuspendNativeApi
{
    bool IsSupported { get; }

    bool SetSuspendState(
        bool hibernate,
        bool forceCritical,
        bool disableWakeEvent,
        out int errorCode);
}

internal sealed class WindowsSuspendNativeApi : IWindowsSuspendNativeApi
{
    private WindowsSuspendNativeApi()
    {
    }

    public static WindowsSuspendNativeApi Instance { get; } = new();

    public bool IsSupported => OperatingSystem.IsWindows();

    [SupportedOSPlatform("windows")]
    public bool SetSuspendState(
        bool hibernate,
        bool forceCritical,
        bool disableWakeEvent,
        out int errorCode)
    {
        bool succeeded = NativeMethods.SetSuspendState(
            hibernate,
            forceCritical,
            disableWakeEvent);
        errorCode = succeeded ? 0 : Marshal.GetLastWin32Error();
        return succeeded;
    }

    private static class NativeMethods
    {
        [DllImport("PowrProf.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetSuspendState(
            [MarshalAs(UnmanagedType.Bool)] bool hibernate,
            [MarshalAs(UnmanagedType.Bool)] bool forceCritical,
            [MarshalAs(UnmanagedType.Bool)] bool disableWakeEvent);
    }
}
