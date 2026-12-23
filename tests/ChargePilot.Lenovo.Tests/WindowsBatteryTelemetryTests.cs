using System.Runtime.InteropServices;
using ChargePilot.Core;
using ChargePilot.Telemetry;

namespace ChargePilot.Lenovo.Tests;

public sealed class WindowsBatteryTelemetryTests
{
    [Fact]
    public void NativeBatteryStructsMatchWindowsX64AbiSizes()
    {
        Assert.Equal(32, Marshal.SizeOf<SystemBatteryState>());
        Assert.Equal(12, Marshal.SizeOf<WindowsBatteryNativeReader.BatteryQueryInformation>());
        Assert.Equal(36, Marshal.SizeOf<WindowsBatteryNativeReader.BatteryInformation>());
        Assert.Equal(20, Marshal.SizeOf<WindowsBatteryNativeReader.BatteryWaitStatus>());
        Assert.Equal(16, Marshal.SizeOf<WindowsBatteryNativeReader.BatteryStatus>());
    }

    [Fact]
    public async Task NoBatteryFlagMarksBatteryAbsentAndInvalidForAutomation()
    {
        var native = new FakeBatteryNativeReader
        {
            PowerStatus = new SystemPowerStatus
            {
                AcLineStatus = 1,
                BatteryFlag = 0x80,
                BatteryLifePercent = 255,
                BatteryLifeTime = uint.MaxValue,
            },
        };
        var source = new WindowsBatteryTelemetrySource(native);

        BatteryTelemetry reading = await source.ReadAsync();

        Assert.Equal(false, reading.BatteryPresent);
        Assert.Null(reading.Percentage);
        Assert.Equal(AcPowerState.Connected, reading.AcState);
        Assert.Equal(BatteryChargingState.Unknown, reading.ChargingState);
        Assert.False(reading.IsValidForAutomation);
        Assert.Contains("No system battery", reading.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OutOfRangeBatteryPercentIsRejectedAsUnknown()
    {
        var native = new FakeBatteryNativeReader
        {
            PowerStatus = new SystemPowerStatus
            {
                AcLineStatus = 1,
                BatteryFlag = 0x08,
                BatteryLifePercent = 105,
                BatteryLifeTime = uint.MaxValue,
            },
        };
        var source = new WindowsBatteryTelemetrySource(native);

        BatteryTelemetry reading = await source.ReadAsync();

        Assert.Null(reading.Percentage);
        Assert.False(reading.IsValidForAutomation);
        Assert.Contains("out-of-range", reading.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EnrichesTelemetryWithReadOnlyKernelAndIoctlMetricsAndCachesStaticMetadata()
    {
        var native = new FakeBatteryNativeReader
        {
            PowerStatus = new SystemPowerStatus
            {
                AcLineStatus = 1,
                BatteryFlag = 0x08,
                BatteryLifePercent = 64,
                BatteryLifeTime = uint.MaxValue,
            },
            HasBatteryState = true,
            BatteryState = new SystemBatteryState
            {
                AcOnLine = 1,
                BatteryPresent = 1,
                Charging = 1,
                MaxCapacity = 54_000,
                RemainingCapacity = 34_560,
                Rate = 48_000,
                EstimatedTime = uint.MaxValue,
            },
            StaticMetadata = new BatteryStaticMetadata(
                DesignCapacityMilliwattHours: 60_000,
                FullChargeCapacityMilliwattHours: 54_000,
                CycleCount: 142),
            DynamicStatus = new BatteryDynamicIoctlStatus(
                VoltageMillivolts: 12_450,
                TemperatureCelsius: 31.2,
                RateMilliwatts: 48_000,
                RemainingCapacityMilliwattHours: 34_560),
        };
        var source = new WindowsBatteryTelemetrySource(native);

        BatteryTelemetry first = await source.ReadAsync();
        BatteryTelemetry second = await source.ReadAsync();

        Assert.True(first.BatteryPresent);
        Assert.Equal(64, first.Percentage);
        Assert.Equal(48_000, first.ChargeRateMilliwatts);
        Assert.Equal(34_560, first.RemainingCapacityMilliwattHours);
        Assert.Equal(54_000, first.FullChargeCapacityMilliwattHours);
        Assert.Equal(60_000, first.DesignCapacityMilliwattHours);
        Assert.Equal(90.0, first.BatteryHealthPercentage);
        Assert.Equal(142, first.CycleCount);
        Assert.Equal(12_450, first.VoltageMillivolts);
        Assert.Equal(31.2, first.TemperatureCelsius);
        Assert.Equal(1, native.StaticReadCount);
        Assert.Equal(1, native.DynamicReadCount);
        Assert.Equal(first.BatteryHealthPercentage, second.BatteryHealthPercentage);

        int? etaSeconds = BatteryTelemetry.EstimateTimeToTargetSeconds(
            first.Percentage,
            targetPercentage: 85,
            first.ChargeRateMilliwatts,
            first.RemainingCapacityMilliwattHours,
            first.FullChargeCapacityMilliwattHours);
        Assert.NotNull(etaSeconds);
        Assert.True(etaSeconds > 0);
    }

    [Fact]
    public async Task ExtendedIoctlFailuresDegradeGracefullyWithoutBreakingCoreTelemetry()
    {
        var native = new FakeBatteryNativeReader
        {
            PowerStatus = new SystemPowerStatus
            {
                AcLineStatus = 0,
                BatteryFlag = 0x01,
                BatteryLifePercent = 72,
                BatteryLifeTime = 9_600,
            },
            ThrowOnExtendedCalls = true,
        };
        var source = new WindowsBatteryTelemetrySource(native);

        BatteryTelemetry reading = await source.ReadAsync();

        Assert.True(reading.IsValidForAutomation);
        Assert.Equal(72, reading.Percentage);
        Assert.Equal(AcPowerState.Disconnected, reading.AcState);
        Assert.Equal(9_600, reading.EstimatedTimeRemainingSeconds);
        Assert.Null(reading.BatteryHealthPercentage);
        Assert.Null(reading.VoltageMillivolts);
        Assert.Null(reading.TemperatureCelsius);
    }

    [Theory]
    [InlineData(3031u, 30.0)]
    [InlineData(2732u, 0.1)]
    [InlineData(0u, null)]
    [InlineData(9999u, null)]
    public void TemperatureConversionValidatesPhysicalBounds(uint tenthsKelvin, double? expectedCelsius)
    {
        Assert.Equal(expectedCelsius, WindowsBatteryTelemetrySource.ConvertTenthsKelvinToCelsius(tenthsKelvin));
    }

    private sealed class FakeBatteryNativeReader : IWindowsBatteryNativeReader
    {
        public bool IsSupported { get; set; } = true;
        public SystemPowerStatus PowerStatus { get; set; }
        public bool HasBatteryState { get; set; }
        public SystemBatteryState BatteryState { get; set; }
        public BatteryStaticMetadata? StaticMetadata { get; set; }
        public BatteryDynamicIoctlStatus? DynamicStatus { get; set; }
        public bool ThrowOnExtendedCalls { get; set; }
        public int StaticReadCount { get; private set; }
        public int DynamicReadCount { get; private set; }

        public bool TryGetSystemPowerStatus(out SystemPowerStatus status, out int errorCode)
        {
            status = PowerStatus;
            errorCode = 0;
            return true;
        }

        public bool TryGetSystemBatteryState(out SystemBatteryState state)
        {
            if (ThrowOnExtendedCalls)
            {
                throw new InvalidOperationException("simulated kernel call failure");
            }

            state = BatteryState;
            return HasBatteryState;
        }

        public BatteryStaticMetadata? TryReadBatteryStaticMetadata()
        {
            StaticReadCount++;
            if (ThrowOnExtendedCalls)
            {
                throw new InvalidOperationException("simulated IOCTL failure");
            }

            return StaticMetadata;
        }

        public BatteryDynamicIoctlStatus? TryReadBatteryDynamicStatus()
        {
            DynamicReadCount++;
            if (ThrowOnExtendedCalls)
            {
                throw new InvalidOperationException("simulated IOCTL failure");
            }

            return DynamicStatus;
        }
    }
}
