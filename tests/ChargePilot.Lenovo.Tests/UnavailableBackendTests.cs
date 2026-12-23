using ChargePilot.Core;
using ChargePilot.Lenovo;

namespace ChargePilot.Lenovo.Tests;

public sealed class UnavailableBackendTests
{
    [Fact]
    public async Task UnavailableBackendCannotReadOrWrite()
    {
        var backend = new UnavailableChargingModeController("test backend unavailable");

        ChargingCapabilities capabilities = await backend.GetCapabilitiesAsync();
        ModeReadResult read = await backend.ReadAsync();
        ModeSetResult set = await backend.SetAsync(
            ChargingMode.Normal,
            ModeWriteOptions.ConservativeDefaults);

        Assert.False(capabilities.CanRead);
        Assert.False(read.Available);
        Assert.False(set.WriteAttempted);
        Assert.False(set.ReadBackVerified);
        Assert.Contains("unavailable", set.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(ChargingMode.Normal, 0)]
    [InlineData(ChargingMode.Conservation, 1)]
    [InlineData(ChargingMode.Rapid, 2)]
    public void CoreModeValuesRemainAlignedWithNativeAbi(ChargingMode mode, int raw)
    {
        Assert.Equal(raw, (int)mode);
    }
}
