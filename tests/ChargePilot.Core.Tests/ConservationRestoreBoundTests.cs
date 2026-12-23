using ChargePilot.Core;

namespace ChargePilot.Core.Tests;

public sealed class ConservationRestoreBoundTests
{
    [Fact]
    public async Task ConservationRestorationUsesOnlyTheConfiguredRetryBound()
    {
        var backend = new RetryingBackend(ChargingMode.Normal, conservationFailures: 2);
        GuardianSettings settings = GuardianTestData.Settings() with
        {
            ConservationRestoreRetryCount = 2,
        };
        var engine = new GuardianEngine(
            settings,
            backend,
            new FakeBatteryTelemetrySource(GuardianTestData.Ac(55)),
            new FakeRuntimeStore(),
            new TestClock());

        GuardianTickResult result = await engine.InitializeAsync();

        Assert.Equal(3, backend.RequestedModes.Count);
        Assert.All(backend.RequestedModes, mode => Assert.Equal(ChargingMode.Conservation, mode));
        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
        Assert.Equal(GuardianState.ProtectedBelowBoostStart, result.RuntimeState.State);
    }

    private sealed class RetryingBackend : IChargingModeController
    {
        private ChargingMode currentMode;
        private int conservationFailures;

        public RetryingBackend(ChargingMode initialMode, int conservationFailures)
        {
            currentMode = initialMode;
            this.conservationFailures = conservationFailures;
        }

        public string Backend => "retrying-conservation-backend";

        public List<ChargingMode> RequestedModes { get; } = [];

        public ChargingMode CurrentMode => currentMode;

        public bool IsAvailable() => true;

        public ValueTask<ChargingCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ChargingCapabilities(true, true, true, true, Backend));

        public ValueTask<ModeReadResult> ReadAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ModeReadResult(
                true,
                true,
                currentMode,
                (int)currentMode,
                Backend,
                null,
                TimeSpan.Zero,
                DateTimeOffset.UtcNow));

        public ValueTask<ModeSetResult> SetAsync(
            ChargingMode mode,
            ModeWriteOptions options,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequestedModes.Add(mode);
            ChargingMode before = currentMode;
            bool failed = mode == ChargingMode.Conservation && conservationFailures-- > 0;
            if (!failed)
            {
                currentMode = mode;
            }

            return ValueTask.FromResult(new ModeSetResult(
                mode,
                (int)mode,
                WriteAttempted: true,
                WriteAccepted: !failed,
                ReadBackVerified: !failed && currentMode == mode,
                BeforeMode: before,
                BeforeRawMode: (int)before,
                ReadBackMode: currentMode,
                ReadBackRawMode: (int)currentMode,
                NativeReturnCode: failed ? 0 : 1,
                Backend,
                failed ? "simulated Conservation failure" : null,
                TimeSpan.Zero,
                DateTimeOffset.UtcNow));
        }

        public async ValueTask<ModeVerificationResult> VerifyAsync(
            ChargingMode expectedMode,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            ModeReadResult read = await ReadAsync(cancellationToken);
            bool verified = read.Verified && read.Mode == expectedMode;
            return new ModeVerificationResult(
                expectedMode,
                verified,
                read.Mode,
                read.RawMode,
                Backend,
                verified ? null : "simulated verification mismatch",
                TimeSpan.Zero,
                DateTimeOffset.UtcNow);
        }
    }
}
