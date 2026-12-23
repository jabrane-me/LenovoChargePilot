using ChargePilot.Core;
using ChargePilot.Engine;

namespace ChargePilot.Engine.Tests;

public sealed class LogRetentionTests
{
    [Fact]
    public async Task EventLogRotatesWithinTheConfiguredRetentionCount()
    {
        string root = Path.Combine(Path.GetTempPath(), "ChargePilot", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var sink = new FileGuardianEventSink(root, maximumFileBytes: 256, retainedFileCount: 2);
        var transition = new GuardianTransition(
            GuardianState.GuardianOffObserving,
            GuardianState.GuardianOffObserving,
            new string('x', 300),
            60,
            AcPowerState.Connected,
            BatteryChargingState.Charging,
            ChargingMode.Conservation,
            null,
            1,
            "session",
            DateTimeOffset.UtcNow);

        bool disposed = false;
        try
        {
            await sink.OnTransitionAsync(transition);
            await sink.OnTransitionAsync(transition);
            await sink.OnTransitionAsync(transition);
            await sink.DisposeAsync();
            disposed = true;

            Assert.True(File.Exists(Path.Combine(root, "engine.jsonl")));
            Assert.True(File.Exists(Path.Combine(root, "engine.jsonl.1")));
            Assert.True(File.Exists(Path.Combine(root, "engine.jsonl.2")));
            Assert.False(File.Exists(Path.Combine(root, "engine.jsonl.3")));
        }
        finally
        {
            if (!disposed)
            {
                await sink.DisposeAsync();
            }

            Directory.Delete(root, recursive: true);
        }
    }
}


