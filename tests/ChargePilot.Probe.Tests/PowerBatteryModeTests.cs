using System.Runtime.InteropServices;
using ChargePilot.Lenovo.PowerBattery;
using ChargePilot.Probe.PowerBattery;
using Xunit;

namespace ChargePilot.Probe.Tests;

public sealed class PowerBatteryModeTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    public void NativeMappingIsBackendSpecific(int rawMode, int expectedRawMode)
    {
        Assert.True(PowerBatteryChargeModes.TryFromRaw(rawMode, out PowerBatteryChargeMode actual));
        Assert.Equal(expectedRawMode, (int)actual);
    }

    [Fact]
    public void NativeObjectHasTheDocumentedSixteenByteLayout()
    {
        Assert.Equal(16, Marshal.SizeOf<CChargingMode>());
    }

    [Fact]
    public void UnknownNativeModeIsRejected()
    {
        Assert.False(PowerBatteryChargeModes.TryFromRaw(3, out _));
    }

    [Fact]
    public void ConservationSafetyGateAllowsKnownBatteryBelowThreshold()
    {
        LiveWriteSafetyDecision result = LiveWriteSafetyGate.Evaluate(
            PowerBatteryChargeMode.Conservation,
            new BatteryPowerStatus(42, "Online"),
            testThreshold: 60,
            confirmsProtectionReducingWrite: false);

        Assert.True(result.IsAllowed);
        Assert.Null(result.Failure);
    }

    [Fact]
    public void SafetyGateRejectsUnknownOrAtThresholdBattery()
    {
        LiveWriteSafetyDecision unknown = LiveWriteSafetyGate.Evaluate(
            PowerBatteryChargeMode.Conservation,
            new BatteryPowerStatus(null, "Unknown"),
            testThreshold: 60,
            confirmsProtectionReducingWrite: false);
        LiveWriteSafetyDecision atThreshold = LiveWriteSafetyGate.Evaluate(
            PowerBatteryChargeMode.Conservation,
            new BatteryPowerStatus(60, "Online"),
            testThreshold: 60,
            confirmsProtectionReducingWrite: false);

        Assert.False(unknown.IsAllowed);
        Assert.Contains("unknown", unknown.Failure, StringComparison.OrdinalIgnoreCase);
        Assert.False(atThreshold.IsAllowed);
        Assert.Contains("not strictly below", atThreshold.Failure, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProtectionReducingModeRequiresExplicitConfirmation()
    {
        LiveWriteSafetyDecision result = LiveWriteSafetyGate.Evaluate(
            PowerBatteryChargeMode.Rapid,
            new BatteryPowerStatus(42, "Online"),
            testThreshold: 60,
            confirmsProtectionReducingWrite: false);

        Assert.False(result.IsAllowed);
        Assert.Contains("confirm-protection-reducing-write", result.Failure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteUsesOneSetterAndVerifiesDirectReadBack()
    {
        var controller = new FakeController(PowerBatteryChargeMode.Normal);
        TimeSpan? observedDelay = null;
        var operations = new ChargingModeOperations(controller, (duration, _) =>
        {
            observedDelay = duration;
            return Task.CompletedTask;
        });

        DirectModeWriteResult result = await operations.SetAsync(PowerBatteryChargeMode.Conservation);

        Assert.Equal(1, controller.WriteCount);
        Assert.Equal(PowerBatteryChargeMode.Conservation, result.After.Mode);
        Assert.True(result.ReadBackVerified);
        Assert.NotNull(observedDelay);
        Assert.Equal(TimeSpan.FromMilliseconds(750), observedDelay.Value);
    }

    [Fact]
    public void ReadRejectsUnexpectedNativeValue()
    {
        var operations = new ChargingModeOperations(new FakeController(99));

        Assert.Throws<InvalidOperationException>(operations.Read);
    }

    private sealed class FakeController : IChargingModeController
    {
        private int rawMode;

        public FakeController(PowerBatteryChargeMode mode)
            : this((int)mode)
        {
        }

        public FakeController(int mode)
        {
            rawMode = mode;
        }

        public int WriteCount { get; private set; }

        public int GetRawMode() => rawMode;

        public NativeSetterResult SetRawMode(int mode)
        {
            WriteCount++;
            rawMode = mode;
            return new NativeSetterResult("fake", false, 0);
        }
    }
}
