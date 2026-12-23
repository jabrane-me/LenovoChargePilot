using ChargePilot.Engine;

namespace ChargePilot.Engine.Tests;

public sealed class WindowsSystemSleepControllerTests
{
    [Fact]
    public async Task UnsupportedPlatformDoesNotRequestSleep()
    {
        var native = new FakeWindowsSuspendNativeApi { IsSupported = false };
        var controller = new WindowsSystemSleepController(native);

        Assert.False(await controller.RequestSleepAsync());
        Assert.Empty(native.Calls);
    }

    [Fact]
    public async Task RequestUsesNormalNonCriticalSleepArguments()
    {
        var native = new FakeWindowsSuspendNativeApi();
        var controller = new WindowsSystemSleepController(native);

        Assert.True(await controller.RequestSleepAsync());
        Assert.Equal([(false, false, false)], native.Calls);
    }

    private sealed class FakeWindowsSuspendNativeApi : IWindowsSuspendNativeApi
    {
        public bool IsSupported { get; set; } = true;

        public List<(bool Hibernate, bool ForceCritical, bool DisableWakeEvent)> Calls { get; } = [];

        public bool SetSuspendState(
            bool hibernate,
            bool forceCritical,
            bool disableWakeEvent,
            out int errorCode)
        {
            Calls.Add((hibernate, forceCritical, disableWakeEvent));
            errorCode = 0;
            return true;
        }
    }
}
