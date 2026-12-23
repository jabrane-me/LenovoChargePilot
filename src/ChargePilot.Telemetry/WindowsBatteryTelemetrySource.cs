using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ChargePilot.Core;
using Microsoft.Win32.SafeHandles;

namespace ChargePilot.Telemetry;

/// <summary>
/// Read-only Windows battery/AC telemetry using GetSystemPowerStatus,
/// CallNtPowerInformation(SystemBatteryState), and strictly GENERIC_READ
/// IOCTL_BATTERY_QUERY_* calls. Never writes to hardware or modifies power plans.
/// </summary>
public sealed class WindowsBatteryTelemetrySource : IBatteryTelemetrySource
{
    private const byte BatteryFlagCharging = 0x08;
    private const byte BatteryFlagNoSystemBattery = 0x80;
    private const byte BatteryFlagUnknown = 255;
    private const byte BatteryPercentUnknown = 255;

    private static readonly TimeSpan StaticMetadataCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DynamicIoctlCacheTtl = TimeSpan.FromSeconds(5);

    private readonly IWindowsBatteryNativeReader nativeReader;
    private readonly IClock clock;
    private readonly object cacheLock = new();

    private BatteryStaticMetadata? cachedMetadata;
    private long metadataCachedTimestamp;
    private bool hasMetadataCache;

    private BatteryDynamicIoctlStatus? cachedDynamicIoctl;
    private long dynamicIoctlCachedTimestamp;
    private bool hasDynamicIoctlCache;

    public WindowsBatteryTelemetrySource()
        : this(WindowsBatteryNativeReader.Instance, new SystemClock())
    {
    }

    internal WindowsBatteryTelemetrySource(
        IWindowsBatteryNativeReader nativeReader,
        IClock? clock = null)
    {
        this.nativeReader = nativeReader ?? throw new ArgumentNullException(nameof(nativeReader));
        this.clock = clock ?? new SystemClock();
    }

    public ValueTask<BatteryTelemetry> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DateTimeOffset now = clock.UtcNow;
        if (!nativeReader.IsSupported)
        {
            return ValueTask.FromResult(BatteryTelemetry.Unknown(
                now,
                "Windows GetSystemPowerStatus",
                "Battery telemetry is available only on Windows."));
        }

        if (!nativeReader.TryGetSystemPowerStatus(out SystemPowerStatus status, out int error))
        {
            return ValueTask.FromResult(BatteryTelemetry.Unknown(
                now,
                "Windows GetSystemPowerStatus",
                $"GetSystemPowerStatus failed with Win32 error {error}."));
        }

        AcPowerState acState = status.AcLineStatus switch
        {
            0 => AcPowerState.Disconnected,
            1 => AcPowerState.Connected,
            _ => AcPowerState.Unknown,
        };

        bool batteryAbsent = status.BatteryFlag != BatteryFlagUnknown
            && (status.BatteryFlag & BatteryFlagNoSystemBattery) != 0;
        if (batteryAbsent)
        {
            InvalidateCaches();
            return ValueTask.FromResult(new BatteryTelemetry(
                Percentage: null,
                AcState: acState,
                ChargingState: BatteryChargingState.Unknown,
                ObservedAtUtc: now,
                Source: "Windows GetSystemPowerStatus",
                Error: "No system battery detected.")
            {
                BatteryPresent = false,
            });
        }

        bool? batteryPresent = status.BatteryFlag == BatteryFlagUnknown ? null : true;
        int? percentage;
        string? telemetryError = null;
        if (status.BatteryLifePercent == BatteryPercentUnknown)
        {
            percentage = null;
        }
        else if (status.BatteryLifePercent > 100)
        {
            percentage = null;
            telemetryError = $"Windows reported an out-of-range battery percentage: {status.BatteryLifePercent}.";
        }
        else
        {
            percentage = status.BatteryLifePercent;
        }

        BatteryChargingState chargingState = status.BatteryFlag switch
        {
            BatteryFlagUnknown => BatteryChargingState.Unknown,
            _ when (status.BatteryFlag & BatteryFlagCharging) != 0 => BatteryChargingState.Charging,
            _ => BatteryChargingState.NotCharging,
        };

        int? estimatedRemainingSeconds = status.BatteryLifeTime != uint.MaxValue
            && status.BatteryLifeTime > 0
            && status.BatteryLifeTime <= int.MaxValue
                ? (int)status.BatteryLifeTime
                : null;

        int? chargeRateMw = null;
        int? remainingMwh = null;
        int? fullChargeMwh = null;

        // Fast read-only kernel call (~50us): live charge/discharge rate & exact mWh.
        if (TryReadSystemBatteryStateSafe(out SystemBatteryState batteryState))
        {
            if (batteryState.BatteryPresent == 0)
            {
                InvalidateCaches();
                return ValueTask.FromResult(new BatteryTelemetry(
                    Percentage: null,
                    AcState: acState,
                    ChargingState: BatteryChargingState.Unknown,
                    ObservedAtUtc: now,
                    Source: "Windows GetSystemPowerStatus",
                    Error: "No system battery detected.")
                {
                    BatteryPresent = false,
                });
            }

            batteryPresent = true;

            if (batteryState.Rate != int.MinValue)
            {
                chargeRateMw = batteryState.Rate;
            }

            if (batteryState.RemainingCapacity != uint.MaxValue
                && batteryState.RemainingCapacity <= int.MaxValue)
            {
                remainingMwh = (int)batteryState.RemainingCapacity;
            }

            if (batteryState.MaxCapacity > 0
                && batteryState.MaxCapacity != uint.MaxValue
                && batteryState.MaxCapacity <= int.MaxValue)
            {
                fullChargeMwh = (int)batteryState.MaxCapacity;
            }

            if (estimatedRemainingSeconds is null
                && batteryState.EstimatedTime > 0
                && batteryState.EstimatedTime != uint.MaxValue
                && batteryState.EstimatedTime <= int.MaxValue)
            {
                estimatedRemainingSeconds = (int)batteryState.EstimatedTime;
            }
        }

        // Cached read-only IOCTL hardware metadata & voltage/temperature (graceful null fallback).
        BatteryStaticMetadata? metadata = GetOrRefreshStaticMetadata();
        BatteryDynamicIoctlStatus? dynamicIoctl = GetOrRefreshDynamicIoctl();

        int? designMwh = metadata?.DesignCapacityMilliwattHours;
        if (metadata?.FullChargeCapacityMilliwattHours is int ioctlFullMwh && ioctlFullMwh > 0)
        {
            fullChargeMwh = ioctlFullMwh;
        }

        if (chargeRateMw is null && dynamicIoctl?.RateMilliwatts is int ioctlRate)
        {
            chargeRateMw = ioctlRate;
        }

        if (remainingMwh is null && dynamicIoctl?.RemainingCapacityMilliwattHours is int ioctlRemaining)
        {
            remainingMwh = ioctlRemaining;
        }

        double? healthPercentage = ComputeBatteryHealthPercentage(fullChargeMwh, designMwh);

        return ValueTask.FromResult(new BatteryTelemetry(
            Percentage: percentage,
            AcState: acState,
            ChargingState: chargingState,
            ObservedAtUtc: now,
            Source: "Windows Battery Telemetry",
            Error: telemetryError)
        {
            BatteryPresent = batteryPresent,
            ChargeRateMilliwatts = chargeRateMw,
            RemainingCapacityMilliwattHours = remainingMwh,
            FullChargeCapacityMilliwattHours = fullChargeMwh,
            DesignCapacityMilliwattHours = designMwh,
            BatteryHealthPercentage = healthPercentage,
            CycleCount = metadata?.CycleCount,
            VoltageMillivolts = dynamicIoctl?.VoltageMillivolts,
            TemperatureCelsius = dynamicIoctl?.TemperatureCelsius,
            EstimatedTimeRemainingSeconds = estimatedRemainingSeconds,
        });
    }

    internal static double? ComputeBatteryHealthPercentage(int? fullChargeMwh, int? designMwh)
    {
        if (fullChargeMwh is not int full || full <= 0
            || designMwh is not int design || design <= 0)
        {
            return null;
        }

        double percentage = (full * 100.0) / design;
        if (double.IsNaN(percentage) || double.IsInfinity(percentage))
        {
            return null;
        }

        return Math.Round(Math.Clamp(percentage, 0.0, 120.0), 1, MidpointRounding.AwayFromZero);
    }

    internal static double? ConvertTenthsKelvinToCelsius(uint tenthsKelvin)
    {
        // Reasonable physical sensor range: -50.0 C (223.15 K) to +120.0 C (393.15 K).
        if (tenthsKelvin is < 2231 or > 3931)
        {
            return null;
        }

        return Math.Round((tenthsKelvin / 10.0) - 273.15, 1, MidpointRounding.AwayFromZero);
    }

    private bool TryReadSystemBatteryStateSafe(out SystemBatteryState state)
    {
        try
        {
            return nativeReader.TryGetSystemBatteryState(out state);
        }
        catch
        {
            state = default;
            return false;
        }
    }

    private BatteryStaticMetadata? GetOrRefreshStaticMetadata()
    {
        lock (cacheLock)
        {
            if (hasMetadataCache
                && clock.GetElapsedTime(metadataCachedTimestamp) < StaticMetadataCacheTtl)
            {
                return cachedMetadata;
            }
        }

        BatteryStaticMetadata? refreshed;
        try
        {
            refreshed = nativeReader.TryReadBatteryStaticMetadata();
        }
        catch
        {
            refreshed = null;
        }

        lock (cacheLock)
        {
            cachedMetadata = refreshed;
            metadataCachedTimestamp = clock.GetTimestamp();
            hasMetadataCache = true;
            return cachedMetadata;
        }
    }

    private BatteryDynamicIoctlStatus? GetOrRefreshDynamicIoctl()
    {
        lock (cacheLock)
        {
            if (hasDynamicIoctlCache
                && clock.GetElapsedTime(dynamicIoctlCachedTimestamp) < DynamicIoctlCacheTtl)
            {
                return cachedDynamicIoctl;
            }
        }

        BatteryDynamicIoctlStatus? refreshed;
        try
        {
            refreshed = nativeReader.TryReadBatteryDynamicStatus();
        }
        catch
        {
            refreshed = null;
        }

        lock (cacheLock)
        {
            cachedDynamicIoctl = refreshed;
            dynamicIoctlCachedTimestamp = clock.GetTimestamp();
            hasDynamicIoctlCache = true;
            return cachedDynamicIoctl;
        }
    }

    private void InvalidateCaches()
    {
        lock (cacheLock)
        {
            cachedMetadata = null;
            hasMetadataCache = false;
            cachedDynamicIoctl = null;
            hasDynamicIoctlCache = false;
        }
    }
}

internal sealed record BatteryStaticMetadata(
    int? DesignCapacityMilliwattHours,
    int? FullChargeCapacityMilliwattHours,
    int? CycleCount);

internal sealed record BatteryDynamicIoctlStatus(
    int? VoltageMillivolts,
    double? TemperatureCelsius,
    int? RateMilliwatts,
    int? RemainingCapacityMilliwattHours);

internal interface IWindowsBatteryNativeReader
{
    bool IsSupported { get; }

    bool TryGetSystemPowerStatus(out SystemPowerStatus status, out int errorCode);

    bool TryGetSystemBatteryState(out SystemBatteryState state);

    BatteryStaticMetadata? TryReadBatteryStaticMetadata();

    BatteryDynamicIoctlStatus? TryReadBatteryDynamicStatus();
}

[StructLayout(LayoutKind.Sequential)]
internal struct SystemPowerStatus
{
    public byte AcLineStatus;
    public byte BatteryFlag;
    public byte BatteryLifePercent;
    public byte Reserved;
    public uint BatteryLifeTime;
    public uint BatteryFullLifeTime;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SystemBatteryState
{
    public byte AcOnLine;
    public byte BatteryPresent;
    public byte Charging;
    public byte Discharging;
    public byte Spare0;
    public byte Spare1;
    public byte Spare2;
    public byte Tag;
    public uint MaxCapacity;
    public uint RemainingCapacity;
    public int Rate;
    public uint EstimatedTime;
    public uint DefaultAlert1;
    public uint DefaultAlert2;
}

internal sealed class WindowsBatteryNativeReader : IWindowsBatteryNativeReader
{
    private const int PowerInfoLevelSystemBatteryState = 5;
    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfDeviceInterface = 0x00000010;
    private const uint GenericRead = 0x80000000;
    private const uint FileShareReadWrite = 0x00000003;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x00000080;

    private const uint IoctlBatteryQueryTag = 0x00294040;
    private const uint IoctlBatteryQueryInformation = 0x00294044;
    private const uint IoctlBatteryQueryStatus = 0x0029404C;
    private const int BatteryInfoLevelInformation = 0;
    private const int BatteryInfoLevelTemperature = 2;
    private const uint BatteryCapacityRelative = 0x40000000;
    private const uint MaximumBatterySlotProbeCount = 4;

    // GUID_DEVICE_BATTERY: {72631E54-78A4-11D0-BCF7-00AA00B7B32A}
    private static readonly Guid GuidDeviceBattery = new("72631E54-78A4-11D0-BCF7-00AA00B7B32A");

    private WindowsBatteryNativeReader()
    {
    }

    public static WindowsBatteryNativeReader Instance { get; } = new();

    public bool IsSupported => OperatingSystem.IsWindows();

    [SupportedOSPlatform("windows")]
    public bool TryGetSystemPowerStatus(out SystemPowerStatus status, out int errorCode)
    {
        bool ok = NativeMethods.GetSystemPowerStatus(out status);
        errorCode = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    [SupportedOSPlatform("windows")]
    public bool TryGetSystemBatteryState(out SystemBatteryState state)
    {
        int ntStatus = NativeMethods.CallNtPowerInformation(
            PowerInfoLevelSystemBatteryState,
            IntPtr.Zero,
            0,
            out state,
            (uint)Marshal.SizeOf<SystemBatteryState>());
        return ntStatus == 0;
    }

    [SupportedOSPlatform("windows")]
    public BatteryStaticMetadata? TryReadBatteryStaticMetadata()
    {
        return QueryPrimaryBatteryDevice((handle, tag) =>
        {
            var query = new BatteryQueryInformation
            {
                BatteryTag = tag,
                InformationLevel = BatteryInfoLevelInformation,
                AtRate = 0,
            };
            if (!NativeMethods.DeviceIoControl(
                handle,
                IoctlBatteryQueryInformation,
                ref query,
                (uint)Marshal.SizeOf<BatteryQueryInformation>(),
                out BatteryInformation info,
                (uint)Marshal.SizeOf<BatteryInformation>(),
                out _,
                IntPtr.Zero))
            {
                return null;
            }

            bool isRelative = (info.Capabilities & BatteryCapacityRelative) != 0;
            int? designMwh = !isRelative && info.DesignedCapacity > 0 && info.DesignedCapacity <= int.MaxValue
                ? (int)info.DesignedCapacity
                : null;
            int? fullMwh = !isRelative && info.FullChargedCapacity > 0 && info.FullChargedCapacity <= int.MaxValue
                ? (int)info.FullChargedCapacity
                : null;
            int? cycleCount = info.CycleCount > 0 && info.CycleCount <= 100_000
                ? (int)info.CycleCount
                : null;

            return new BatteryStaticMetadata(designMwh, fullMwh, cycleCount);
        });
    }

    [SupportedOSPlatform("windows")]
    public BatteryDynamicIoctlStatus? TryReadBatteryDynamicStatus()
    {
        return QueryPrimaryBatteryDevice((handle, tag) =>
        {
            int? voltageMv = null;
            int? rateMw = null;
            int? remainingMwh = null;

            var waitStatus = new BatteryWaitStatus
            {
                BatteryTag = tag,
                Timeout = 0,
                PowerState = 0,
                LowCapacity = 0,
                HighCapacity = 0,
            };
            if (NativeMethods.DeviceIoControl(
                handle,
                IoctlBatteryQueryStatus,
                ref waitStatus,
                (uint)Marshal.SizeOf<BatteryWaitStatus>(),
                out BatteryStatus status,
                (uint)Marshal.SizeOf<BatteryStatus>(),
                out _,
                IntPtr.Zero))
            {
                if (status.Voltage > 0 && status.Voltage != uint.MaxValue && status.Voltage <= 100_000)
                {
                    voltageMv = (int)status.Voltage;
                }

                if (status.Rate != int.MinValue)
                {
                    rateMw = status.Rate;
                }

                if (status.Capacity != uint.MaxValue && status.Capacity <= int.MaxValue)
                {
                    remainingMwh = (int)status.Capacity;
                }
            }

            double? temperatureC = null;
            var tempQuery = new BatteryQueryInformation
            {
                BatteryTag = tag,
                InformationLevel = BatteryInfoLevelTemperature,
                AtRate = 0,
            };
            if (NativeMethods.DeviceIoControl(
                handle,
                IoctlBatteryQueryInformation,
                ref tempQuery,
                (uint)Marshal.SizeOf<BatteryQueryInformation>(),
                out uint tenthsKelvin,
                sizeof(uint),
                out _,
                IntPtr.Zero))
            {
                temperatureC = WindowsBatteryTelemetrySource.ConvertTenthsKelvinToCelsius(tenthsKelvin);
            }

            if (voltageMv is null && temperatureC is null && rateMw is null && remainingMwh is null)
            {
                return null;
            }

            return new BatteryDynamicIoctlStatus(voltageMv, temperatureC, rateMw, remainingMwh);
        });
    }

    [SupportedOSPlatform("windows")]
    private static T? QueryPrimaryBatteryDevice<T>(Func<SafeFileHandle, uint, T?> queryFunc)
        where T : class
    {
        Guid interfaceGuid = GuidDeviceBattery;
        IntPtr deviceInfoSet = NativeMethods.SetupDiGetClassDevsW(
            ref interfaceGuid,
            IntPtr.Zero,
            IntPtr.Zero,
            DigcfPresent | DigcfDeviceInterface);
        if (deviceInfoSet == IntPtr.Zero || deviceInfoSet == new IntPtr(-1))
        {
            return null;
        }

        try
        {
            for (uint memberIndex = 0; memberIndex < MaximumBatterySlotProbeCount; memberIndex++)
            {
                var interfaceData = new SpDeviceInterfaceData
                {
                    CbSize = (uint)Marshal.SizeOf<SpDeviceInterfaceData>(),
                };
                if (!NativeMethods.SetupDiEnumDeviceInterfaces(
                    deviceInfoSet,
                    IntPtr.Zero,
                    ref interfaceGuid,
                    memberIndex,
                    ref interfaceData))
                {
                    break;
                }

                string? devicePath = TryGetDevicePath(deviceInfoSet, ref interfaceData);
                if (string.IsNullOrWhiteSpace(devicePath))
                {
                    continue;
                }

                using SafeFileHandle batteryHandle = NativeMethods.CreateFileW(
                    devicePath,
                    GenericRead,
                    FileShareReadWrite,
                    IntPtr.Zero,
                    OpenExisting,
                    FileAttributeNormal,
                    IntPtr.Zero);
                if (batteryHandle.IsInvalid)
                {
                    continue;
                }

                uint waitTimeout = 0;
                if (!NativeMethods.DeviceIoControl(
                    batteryHandle,
                    IoctlBatteryQueryTag,
                    ref waitTimeout,
                    sizeof(uint),
                    out uint batteryTag,
                    sizeof(uint),
                    out _,
                    IntPtr.Zero)
                    || batteryTag == 0)
                {
                    continue;
                }

                T? result = queryFunc(batteryHandle, batteryTag);
                if (result is not null)
                {
                    return result;
                }
            }

            return null;
        }
        finally
        {
            _ = NativeMethods.SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? TryGetDevicePath(
        IntPtr deviceInfoSet,
        ref SpDeviceInterfaceData interfaceData)
    {
        _ = NativeMethods.SetupDiGetDeviceInterfaceDetailW(
            deviceInfoSet,
            ref interfaceData,
            IntPtr.Zero,
            0,
            out uint requiredSize,
            IntPtr.Zero);
        if (requiredSize <= 4 || requiredSize > 65_536)
        {
            return null;
        }

        IntPtr detailBuffer = Marshal.AllocHGlobal((int)requiredSize);
        try
        {
            int cbSize = IntPtr.Size == 8 ? 8 : 6;
            Marshal.WriteInt32(detailBuffer, cbSize);
            if (!NativeMethods.SetupDiGetDeviceInterfaceDetailW(
                deviceInfoSet,
                ref interfaceData,
                detailBuffer,
                requiredSize,
                out _,
                IntPtr.Zero))
            {
                return null;
            }

            return Marshal.PtrToStringUni(IntPtr.Add(detailBuffer, 4));
        }
        finally
        {
            Marshal.FreeHGlobal(detailBuffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public uint CbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public nint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BatteryQueryInformation
    {
        public uint BatteryTag;
        public int InformationLevel;
        public int AtRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BatteryInformation
    {
        public uint Capabilities;
        public byte Technology;
        public byte Reserved0;
        public byte Reserved1;
        public byte Reserved2;
        public uint Chemistry;
        public uint DesignedCapacity;
        public uint FullChargedCapacity;
        public uint DefaultAlert1;
        public uint DefaultAlert2;
        public uint CriticalBias;
        public uint CycleCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BatteryWaitStatus
    {
        public uint BatteryTag;
        public uint Timeout;
        public uint PowerState;
        public uint LowCapacity;
        public uint HighCapacity;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BatteryStatus
    {
        public uint PowerState;
        public uint Capacity;
        public uint Voltage;
        public int Rate;
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetSystemPowerStatus(out SystemPowerStatus systemPowerStatus);

        [DllImport("PowrProf.dll", ExactSpelling = true)]
        internal static extern int CallNtPowerInformation(
            int informationLevel,
            IntPtr inputBuffer,
            uint inputBufferLength,
            out SystemBatteryState outputBuffer,
            uint outputBufferLength);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        internal static extern IntPtr SetupDiGetClassDevsW(
            ref Guid classGuid,
            IntPtr enumerator,
            IntPtr hwndParent,
            uint flags);

        [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiEnumDeviceInterfaces(
            IntPtr deviceInfoSet,
            IntPtr deviceInfoData,
            ref Guid interfaceClassGuid,
            uint memberIndex,
            ref SpDeviceInterfaceData deviceInterfaceData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiGetDeviceInterfaceDetailW(
            IntPtr deviceInfoSet,
            ref SpDeviceInterfaceData deviceInterfaceData,
            IntPtr deviceInterfaceDetailData,
            uint deviceInterfaceDetailDataSize,
            out uint requiredSize,
            IntPtr deviceInfoData);

        [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        internal static extern SafeFileHandle CreateFileW(
            string fileName,
            uint desiredAccess,
            uint shareMode,
            IntPtr securityAttributes,
            uint creationDisposition,
            uint flagsAndAttributes,
            IntPtr templateFile);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeviceIoControl(
            SafeFileHandle deviceHandle,
            uint ioControlCode,
            ref uint inBuffer,
            uint inBufferSize,
            out uint outBuffer,
            uint outBufferSize,
            out uint bytesReturned,
            IntPtr overlapped);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeviceIoControl(
            SafeFileHandle deviceHandle,
            uint ioControlCode,
            ref BatteryQueryInformation inBuffer,
            uint inBufferSize,
            out BatteryInformation outBuffer,
            uint outBufferSize,
            out uint bytesReturned,
            IntPtr overlapped);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeviceIoControl(
            SafeFileHandle deviceHandle,
            uint ioControlCode,
            ref BatteryQueryInformation inBuffer,
            uint inBufferSize,
            out uint outBuffer,
            uint outBufferSize,
            out uint bytesReturned,
            IntPtr overlapped);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeviceIoControl(
            SafeFileHandle deviceHandle,
            uint ioControlCode,
            ref BatteryWaitStatus inBuffer,
            uint inBufferSize,
            out BatteryStatus outBuffer,
            uint outBufferSize,
            out uint bytesReturned,
            IntPtr overlapped);
    }
}
