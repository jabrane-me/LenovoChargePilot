using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ChargePilot.Core;
using Microsoft.Win32.SafeHandles;

namespace ChargePilot.Engine;

/// <summary>
/// Uses a process-scoped Windows power request to suppress automatic idle
/// system sleep while the Guardian supervises a temporary charge boost.
/// Pairs PowerRequestExecutionRequired on Modern Standby (S0ix / AoAc) systems,
/// and never requests display or away-mode availability or modifies power plans.
/// </summary>
public sealed class WindowsSystemSleepInhibitor : ISystemSleepInhibitor
{
    private const string BackendName = "Windows Power Request / SystemRequired";
    private const string ModernStandbyBackendName = "Windows Power Request / SystemRequired + ExecutionRequired (Modern Standby)";
    private const string WindowsOnlyError = "Windows power requests are available only on Windows.";

    private readonly IWindowsPowerRequestNativeApi nativeApi;
    private readonly SemaphoreSlim operationGate = new(1, 1);
    private readonly bool modernStandbyDetected;
    private SafePowerRequestHandle? requestHandle;
    private bool executionRequestActive;
    private bool isActive;
    private bool disposed;
    private string? lastError;

    public WindowsSystemSleepInhibitor()
        : this(WindowsPowerRequestNativeApi.Instance)
    {
    }

    internal WindowsSystemSleepInhibitor(IWindowsPowerRequestNativeApi nativeApi)
    {
        this.nativeApi = nativeApi ?? throw new ArgumentNullException(nameof(nativeApi));
        modernStandbyDetected = nativeApi.IsSupported && nativeApi.IsModernStandbySupported();
    }

    public string Backend => modernStandbyDetected ? ModernStandbyBackendName : BackendName;

    public bool ModernStandbyDetected => modernStandbyDetected;

    public bool IsActive => Volatile.Read(ref isActive);

    public string? LastError => Volatile.Read(ref lastError);

    public async ValueTask<SleepInhibitionResult> SetActiveAsync(
        bool active,
        string reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (disposed)
            {
                return Failed(IsActive, "The Windows system sleep inhibitor has been disposed.");
            }

            if (!nativeApi.IsSupported)
            {
                if (!active)
                {
                    SetState(active: false, error: null);
                    return Succeeded(active: false);
                }

                return Failed(active: false, WindowsOnlyError);
            }

            return active ? Acquire(reason) : Release();
        }
        finally
        {
            operationGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            if (requestHandle is { IsInvalid: false, IsClosed: false })
            {
                string? clearError = ClearActiveRequests(requestHandle.DangerousGetHandle());
                string? closeError = CloseRequestHandle();
                SetState(
                    active: false,
                    error: CombineErrors(clearError, closeError));
            }
            else
            {
                requestHandle = null;
                executionRequestActive = false;
                SetState(active: false, error: null);
            }
        }
        finally
        {
            operationGate.Release();
        }
    }

    private SleepInhibitionResult Acquire(string reason)
    {
        if (IsActive)
        {
            SetState(active: true, error: null);
            return Succeeded(active: true);
        }

        nint rawHandle = nativeApi.PowerCreateRequest(reason, out int createErrorCode);
        if (!IsValidHandle(rawHandle))
        {
            return Failed(
                active: false,
                DescribeWin32Failure("PowerCreateRequest", createErrorCode));
        }

        if (!nativeApi.PowerSetSystemRequired(rawHandle, out int setErrorCode))
        {
            string setError = DescribeWin32Failure(
                "PowerSetRequest(SystemRequired)",
                setErrorCode);
            string? closeError = CloseRawHandle(rawHandle);
            return Failed(active: false, CombineErrors(setError, closeError)!);
        }

        // On Modern Standby (S0ix) laptops, pair PowerRequestExecutionRequired
        // so Windows keeps the Guardian process executing during S0 idle checks.
        bool executionAcquired = false;
        if (modernStandbyDetected)
        {
            executionAcquired = nativeApi.PowerSetExecutionRequired(rawHandle, out _);
        }

        requestHandle = new SafePowerRequestHandle(rawHandle, nativeApi, executionAcquired);
        executionRequestActive = executionAcquired;
        SetState(active: true, error: null);
        return Succeeded(active: true);
    }

    private SleepInhibitionResult Release()
    {
        if (!IsActive && (requestHandle is null || requestHandle.IsInvalid || requestHandle.IsClosed))
        {
            SetState(active: false, error: null);
            return Succeeded(active: false);
        }

        nint rawHandle = requestHandle is { IsInvalid: false, IsClosed: false }
            ? requestHandle.DangerousGetHandle()
            : nint.Zero;

        string? clearError = IsValidHandle(rawHandle) ? ClearActiveRequests(rawHandle) : null;
        string? closeError = CloseRequestHandle();
        string? error = CombineErrors(clearError, closeError);
        SetState(active: false, error: error);
        return error is null
            ? Succeeded(active: false)
            : Failed(active: false, error);
    }

    private string? ClearActiveRequests(nint handle)
    {
        string? error = null;
        if (executionRequestActive)
        {
            executionRequestActive = false;
            if (!nativeApi.PowerClearExecutionRequired(handle, out int execError))
            {
                error = DescribeWin32Failure("PowerClearRequest(ExecutionRequired)", execError);
            }
        }

        if (IsActive && !nativeApi.PowerClearSystemRequired(handle, out int systemError))
        {
            error = CombineErrors(error, DescribeWin32Failure("PowerClearRequest(SystemRequired)", systemError));
        }

        return error;
    }

    private string? CloseRequestHandle()
    {
        SafePowerRequestHandle? current = requestHandle;
        requestHandle = null;
        executionRequestActive = false;
        if (current is null)
        {
            return null;
        }

        current.MarkRequestsCleared();
        current.Dispose();
        return current.CloseError;
    }

    private string? CloseRawHandle(nint handle)
    {
        if (!IsValidHandle(handle)
            || nativeApi.CloseHandle(handle, out int closeErrorCode))
        {
            return null;
        }

        return DescribeWin32Failure("CloseHandle(power request)", closeErrorCode);
    }

    private SleepInhibitionResult Succeeded(bool active) =>
        new(true, active, Backend, Error: null);

    private SleepInhibitionResult Failed(bool active, string error)
    {
        SetState(active, error);
        return new(false, active, Backend, error);
    }

    private void SetState(bool active, string? error)
    {
        Volatile.Write(ref isActive, active);
        Volatile.Write(ref lastError, error);
    }

    private static bool IsValidHandle(nint handle) =>
        handle != nint.Zero && handle != new nint(-1);

    internal static string DescribeWin32Failure(string operation, int errorCode)
    {
        string detail = errorCode == 0
            ? "Windows did not provide an error code."
            : new Win32Exception(errorCode).Message;
        return $"{operation} failed with Windows error {errorCode}: {detail}";
    }

    private static string? CombineErrors(string? first, string? second) =>
        first is null
            ? second
            : second is null
                ? first
                : $"{first} {second}";
}

internal sealed class SafePowerRequestHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    private readonly IWindowsPowerRequestNativeApi nativeApi;
    private readonly bool hasExecutionRequest;
    private bool requestsCleared;

    public SafePowerRequestHandle(
        nint rawHandle,
        IWindowsPowerRequestNativeApi nativeApi,
        bool hasExecutionRequest)
        : base(ownsHandle: true)
    {
        this.nativeApi = nativeApi;
        this.hasExecutionRequest = hasExecutionRequest;
        SetHandle(rawHandle);
    }

    public string? CloseError { get; private set; }

    public void MarkRequestsCleared() => requestsCleared = true;

    protected override bool ReleaseHandle()
    {
        if (!requestsCleared)
        {
            // Finalizer safety net if DisposeAsync was never called.
            if (hasExecutionRequest)
            {
                _ = nativeApi.PowerClearExecutionRequired(handle, out _);
            }

            _ = nativeApi.PowerClearSystemRequired(handle, out _);
        }

        if (!nativeApi.CloseHandle(handle, out int closeErrorCode))
        {
            CloseError = WindowsSystemSleepInhibitor.DescribeWin32Failure(
                "CloseHandle(power request)",
                closeErrorCode);
            return false;
        }

        return true;
    }
}

internal interface IWindowsPowerRequestNativeApi
{
    bool IsSupported { get; }

    bool IsModernStandbySupported() => false;

    nint PowerCreateRequest(string reason, out int errorCode);

    bool PowerSetSystemRequired(nint powerRequestHandle, out int errorCode);

    bool PowerClearSystemRequired(nint powerRequestHandle, out int errorCode);

    bool PowerSetExecutionRequired(nint powerRequestHandle, out int errorCode)
    {
        errorCode = 0;
        return false;
    }

    bool PowerClearExecutionRequired(nint powerRequestHandle, out int errorCode)
    {
        errorCode = 0;
        return true;
    }

    bool CloseHandle(nint handle, out int errorCode);
}

internal sealed class WindowsPowerRequestNativeApi : IWindowsPowerRequestNativeApi
{
    private const uint PowerRequestContextVersion = 0;
    private const uint PowerRequestContextSimpleString = 0x1;
    private const int PowerInfoLevelSystemPowerCapabilities = 4;

    // POWER_REQUEST_TYPE.PowerRequestSystemRequired (1) and
    // PowerRequestExecutionRequired (3). DisplayRequired (0) and
    // AwayModeRequired (2) must never be used by this backend.
    internal const int PowerRequestSystemRequired = 1;
    internal const int PowerRequestExecutionRequired = 3;

    private WindowsPowerRequestNativeApi()
    {
    }

    public static WindowsPowerRequestNativeApi Instance { get; } = new();

    public bool IsSupported => OperatingSystem.IsWindows();

    [SupportedOSPlatform("windows")]
    public bool IsModernStandbySupported()
    {
        try
        {
            int status = NativeMethods.CallNtPowerInformation(
                PowerInfoLevelSystemPowerCapabilities,
                IntPtr.Zero,
                0,
                out SystemPowerCapabilities capabilities,
                (uint)Marshal.SizeOf<SystemPowerCapabilities>());
            return status == 0 && capabilities.AoAc != 0;
        }
        catch
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    public nint PowerCreateRequest(string reason, out int errorCode)
    {
        nint reasonPointer = Marshal.StringToHGlobalUni(reason);
        try
        {
            var context = new ReasonContext
            {
                Version = PowerRequestContextVersion,
                Flags = PowerRequestContextSimpleString,
                Reason = new ReasonContextUnion
                {
                    SimpleReasonString = reasonPointer,
                },
            };
            nint handle = NativeMethods.PowerCreateRequest(ref context);
            errorCode = IsInvalidHandle(handle) ? Marshal.GetLastWin32Error() : 0;
            return handle;
        }
        finally
        {
            Marshal.FreeHGlobal(reasonPointer);
        }
    }

    [SupportedOSPlatform("windows")]
    public bool PowerSetSystemRequired(nint powerRequestHandle, out int errorCode)
    {
        bool succeeded = NativeMethods.PowerSetRequest(
            powerRequestHandle,
            PowerRequestSystemRequired);
        errorCode = succeeded ? 0 : Marshal.GetLastWin32Error();
        return succeeded;
    }

    [SupportedOSPlatform("windows")]
    public bool PowerClearSystemRequired(nint powerRequestHandle, out int errorCode)
    {
        bool succeeded = NativeMethods.PowerClearRequest(
            powerRequestHandle,
            PowerRequestSystemRequired);
        errorCode = succeeded ? 0 : Marshal.GetLastWin32Error();
        return succeeded;
    }

    [SupportedOSPlatform("windows")]
    public bool PowerSetExecutionRequired(nint powerRequestHandle, out int errorCode)
    {
        bool succeeded = NativeMethods.PowerSetRequest(
            powerRequestHandle,
            PowerRequestExecutionRequired);
        errorCode = succeeded ? 0 : Marshal.GetLastWin32Error();
        return succeeded;
    }

    [SupportedOSPlatform("windows")]
    public bool PowerClearExecutionRequired(nint powerRequestHandle, out int errorCode)
    {
        bool succeeded = NativeMethods.PowerClearRequest(
            powerRequestHandle,
            PowerRequestExecutionRequired);
        errorCode = succeeded ? 0 : Marshal.GetLastWin32Error();
        return succeeded;
    }

    [SupportedOSPlatform("windows")]
    public bool CloseHandle(nint handle, out int errorCode)
    {
        bool succeeded = NativeMethods.CloseHandle(handle);
        errorCode = succeeded ? 0 : Marshal.GetLastWin32Error();
        return succeeded;
    }

    private static bool IsInvalidHandle(nint handle) =>
        handle == nint.Zero || handle == new nint(-1);

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        internal static extern nint PowerCreateRequest(ref ReasonContext context);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool PowerSetRequest(nint powerRequest, int requestType);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool PowerClearRequest(nint powerRequest, int requestType);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseHandle(nint handle);

        [DllImport("PowrProf.dll", ExactSpelling = true)]
        internal static extern int CallNtPowerInformation(
            int informationLevel,
            IntPtr inputBuffer,
            uint inputBufferLength,
            out SystemPowerCapabilities outputBuffer,
            uint outputBufferLength);
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct DetailedReasonContext
{
    public nint LocalizedReasonModule;
    public uint LocalizedReasonId;
    public uint ReasonStringCount;
    public nint ReasonStrings;
}

[StructLayout(LayoutKind.Explicit)]
internal struct ReasonContextUnion
{
    [FieldOffset(0)]
    public DetailedReasonContext Detailed;

    [FieldOffset(0)]
    public nint SimpleReasonString;
}

[StructLayout(LayoutKind.Sequential)]
internal struct ReasonContext
{
    public uint Version;
    public uint Flags;
    public ReasonContextUnion Reason;
}

[StructLayout(LayoutKind.Sequential)]
internal struct BatteryReportingScale
{
    public uint Granularity;
    public uint Capacity;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SystemPowerCapabilities
{
    public byte PowerButtonPresent;
    public byte SleepButtonPresent;
    public byte LidPresent;
    public byte SystemS1;
    public byte SystemS2;
    public byte SystemS3;
    public byte SystemS4;
    public byte SystemS5;
    public byte HiberFilePresent;
    public byte FullWake;
    public byte VideoDimPresent;
    public byte ApmPresent;
    public byte UpsPresent;
    public byte ThermalControl;
    public byte ProcessorThrottle;
    public byte ProcessorMinThrottle;
    public byte ProcessorMaxThrottle;
    public byte FastSystemS4;
    public byte Hiberboot;
    public byte WakeAlarmPresent;
    public byte AoAc;
    public byte DiskSpinDown;
    public byte HiberFileType;
    public byte AoAcConnectivitySupported;
    public byte Spare0;
    public byte Spare1;
    public byte Spare2;
    public byte Spare3;
    public byte Spare4;
    public byte Spare5;
    public byte SystemBatteriesPresent;
    public byte BatteriesAreShortTerm;
    public BatteryReportingScale BatteryScale0;
    public BatteryReportingScale BatteryScale1;
    public BatteryReportingScale BatteryScale2;
    public uint AcOnLineWake;
    public uint SoftLidWake;
    public uint RtcWake;
    public uint MinDeviceWakeState;
    public uint DefaultLowLatencyWake;
}
