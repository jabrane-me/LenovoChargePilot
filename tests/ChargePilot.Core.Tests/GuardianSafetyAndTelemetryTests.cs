using ChargePilot.Core;

namespace ChargePilot.Core.Tests;

public sealed class GuardianSafetyAndTelemetryTests
{
    [Fact]
    public async Task LiveUserSettingsProfileWithZeroBoostStartAndZeroStopLeadRunsCleanly()
    {
        GuardianSettings liveSettings = GuardianTestData.Settings(enabled: true, rapid: true, preventSleep: true) with
        {
            StartWithWindows = false,
            TargetPercentage = 85,
            BoostStartPercentage = 0,
            StopLeadPercentage = 0,
            RechargeHysteresisPercentage = 5,
            HighTargetAcknowledged = false,
            DangerThresholdPercentage = 90,
        };

        SettingsValidationResult validation = liveSettings.Validate();
        Assert.True(validation.IsValid);

        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(40));
        var inhibitor = new FakeSystemSleepInhibitor();
        await using var engine = new GuardianEngine(
            liveSettings,
            backend,
            telemetry,
            new FakeRuntimeStore(),
            new TestClock(),
            sleepInhibitor: inhibitor);

        GuardianTickResult boosting = await engine.InitializeAsync();
        Assert.Equal(GuardianState.BoostingRapid, boosting.RuntimeState.State);
        Assert.Equal(ChargingMode.Rapid, backend.CurrentMode);
        Assert.True(inhibitor.IsActive);

        telemetry.Current = GuardianTestData.Ac(85);
        GuardianTickResult held = await engine.TickAsync("reached 85%");
        Assert.Equal(GuardianState.HoldingAtTarget, held.RuntimeState.State);
        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
        Assert.True(held.RuntimeState.TargetHoldActive);
        Assert.Equal(80, held.RuntimeState.ResumeBelowPercentage);
        Assert.False(inhibitor.IsActive);
    }

    [Fact]
    public async Task MonotonicHeartbeatPersistenceIgnoresBackwardWallClockStep()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(55));
        var store = new FakeRuntimeStore();
        var clock = new TestClock();
        await using var engine = new GuardianEngine(
            GuardianTestData.Settings(),
            backend,
            telemetry,
            store,
            clock);

        await engine.InitializeAsync();
        int writesAfterInit = store.SaveCount;

        // Simulate NTP stepping system wall clock backward by 10 minutes while monotonic time advances 30s.
        clock.StepWallClockOnly(TimeSpan.FromMinutes(-10));
        clock.Advance(TimeSpan.FromSeconds(engine.Settings.EngineHeartbeatSeconds));

        await engine.TickAsync("heartbeat after backward NTP jump");
        Assert.True(store.SaveCount > writesAfterInit);
    }

    [Fact]
    public void HeartbeatEvaluatorToleratesSmallNegativeNtpSkewButRejectsLargeFutureSkew()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        GuardianRuntimeState slightSkew = GuardianRuntimeState.CreateNew(now, "agent") with
        {
            HeartbeatTimestampUtc = now + TimeSpan.FromSeconds(3),
        };
        GuardianRuntimeState hugeFutureSkew = GuardianRuntimeState.CreateNew(now, "agent") with
        {
            HeartbeatTimestampUtc = now + TimeSpan.FromSeconds(60),
        };

        Assert.True(AgentHeartbeatEvaluator.Evaluate(slightSkew, now, TimeSpan.FromSeconds(30)).IsAlive);
        Assert.False(AgentHeartbeatEvaluator.Evaluate(hugeFutureSkew, now, TimeSpan.FromSeconds(30)).IsAlive);
    }

    [Fact]
    public async Task PrepareSuspendRestoresConservationDuringActiveBoostAndReleasesInhibition()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(65));
        var inhibitor = new FakeSystemSleepInhibitor();
        await using var engine = new GuardianEngine(
            GuardianTestData.Settings(rapid: true, preventSleep: true),
            backend,
            telemetry,
            new FakeRuntimeStore(),
            new TestClock(),
            sleepInhibitor: inhibitor);

        await engine.InitializeAsync();
        Assert.Equal(ChargingMode.Rapid, backend.CurrentMode);
        Assert.True(inhibitor.IsActive);

        SuspendPreparationResult suspend = await engine.PrepareSuspendAsync();

        Assert.True(suspend.ActionRequired);
        Assert.True(suspend.ConservationVerified);
        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
        Assert.False(suspend.RuntimeState.ProtectionReduced);
        Assert.NotEqual(GuardianState.SecuringAtTarget, suspend.RuntimeState.State);
        Assert.False(inhibitor.IsActive);
    }

    [Fact]
    public async Task PrepareSuspendNeverWritesWhenGuardianIsOff()
    {
        var backend = new FakeChargingModeController(ChargingMode.Rapid);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(65));
        await using var engine = new GuardianEngine(
            GuardianTestData.Settings(enabled: false),
            backend,
            telemetry,
            new FakeRuntimeStore(),
            new TestClock());

        await engine.InitializeAsync();
        int writes = backend.WriteCount;

        SuspendPreparationResult suspend = await engine.PrepareSuspendAsync();

        Assert.False(suspend.ActionRequired);
        Assert.Equal(writes, backend.WriteCount);
        Assert.Equal(ChargingMode.Rapid, backend.CurrentMode);
    }

    [Fact]
    public async Task SleepInhibitionFailureDoesNotOscillateAcrossSubsequentTicksAndRecoversWhenDisabled()
    {
        var inhibitor = new FakeSystemSleepInhibitor { FailActivation = true };
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(65));
        var store = new FakeRuntimeStore();
        var sink = new RecordingEventSink();
        var clock = new TestClock();
        await using var engine = new GuardianEngine(
            GuardianTestData.Settings(preventSleep: true),
            backend,
            telemetry,
            store,
            clock,
            sink,
            sleepInhibitor: inhibitor);

        GuardianTickResult first = await engine.InitializeAsync();
        Assert.Equal(GuardianState.SleepInhibitionFailed, first.RuntimeState.State);
        Assert.True(engine.CanClearFault);
        Assert.DoesNotContain(sink.Transitions, t => t.NewState == GuardianState.PreparingStandardBoost);

        int savesAfterFirst = store.SaveCount;
        int transitionsAfterFirst = sink.Transitions.Count;

        GuardianTickResult second = await engine.TickAsync("poll 2");
        GuardianTickResult third = await engine.TickAsync("poll 3");

        Assert.Equal(GuardianState.SleepInhibitionFailed, second.RuntimeState.State);
        Assert.Equal(GuardianState.SleepInhibitionFailed, third.RuntimeState.State);
        Assert.Equal(savesAfterFirst, store.SaveCount);
        Assert.Equal(transitionsAfterFirst, sink.Transitions.Count);
        Assert.Equal(0, backend.WriteCount);

        // Disabling PreventSleepWhileBoostCharging recovers immediately without oscillation.
        GuardianTickResult recovered = await engine.ApplySettingsAsync(
            engine.Settings with { PreventSleepWhileBoostCharging = false });
        Assert.Equal(GuardianState.BoostingStandard, recovered.RuntimeState.State);
        Assert.Equal(ChargingMode.Normal, backend.CurrentMode);
        Assert.False(engine.CanClearFault);
    }

    [Fact]
    public async Task ClearFaultRecoversFromModeVerificationFailedWithoutTogglingGuardian()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation)
        {
            ForceReadBackMismatch = true,
        };
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(65));
        await using var engine = new GuardianEngine(
            GuardianTestData.Settings(),
            backend,
            telemetry,
            new FakeRuntimeStore(),
            new TestClock());

        GuardianTickResult faulted = await engine.InitializeAsync();
        Assert.Equal(GuardianState.ModeVerificationFailed, faulted.RuntimeState.State);
        Assert.True(engine.CanClearFault);

        backend.ForceReadBackMismatch = false;
        GuardianTickResult recovered = await engine.ClearFaultAsync();

        Assert.Equal(GuardianState.BoostingStandard, recovered.RuntimeState.State);
        Assert.Equal(ChargingMode.Normal, backend.CurrentMode);
        Assert.False(engine.CanClearFault);
    }

    [Fact]
    public async Task RecommendedPollIntervalUsesLastTelemetryAndOnlyAcceleratesWhileBoostingNearTarget()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(65));
        GuardianSettings settings = GuardianSettings.Defaults with
        {
            GuardianEnabled = true,
            StartupInitializationDelayMilliseconds = 1,
            ModeSettleDelayMilliseconds = 1,
            ModeVerificationTimeoutMilliseconds = 100,
            ModeWriteTimeoutMilliseconds = 100,
            ActivePollIntervalMilliseconds = 15_000,
            IdleAcPollIntervalMilliseconds = 30_000,
            OnBatteryPollIntervalMilliseconds = 60_000,
            NearTargetPollIntervalMilliseconds = 5_000,
            DangerMarginPercentage = 5,
            TargetPercentage = 80,
            StopLeadPercentage = 1,
        };
        await using var engine = new GuardianEngine(
            settings,
            backend,
            telemetry,
            new FakeRuntimeStore(),
            new TestClock());

        // Actively boosting at 65% (< 79 - 5 = 74) -> ActivePoll (15s) even when telemetry argument is null.
        await engine.InitializeAsync();
        Assert.Equal(TimeSpan.FromSeconds(15), engine.RecommendedPollInterval());

        // Actively boosting at 75% (>= 74) -> NearTargetPoll (5s) even when telemetry argument is null!
        telemetry.Current = GuardianTestData.Ac(75);
        await engine.TickAsync("approaching target");
        Assert.Equal(TimeSpan.FromSeconds(5), engine.RecommendedPollInterval());

        // Holding at 79% in Conservation -> IdleAcPoll (30s), NOT NearTargetPoll (5s)!
        telemetry.Current = GuardianTestData.Ac(79);
        await engine.TickAsync("target secured");
        Assert.Equal(GuardianState.HoldingAtTarget, engine.RuntimeState.State);
        Assert.Equal(TimeSpan.FromSeconds(30), engine.RecommendedPollInterval());

        // On battery -> OnBatteryPoll (60s).
        telemetry.Current = GuardianTestData.Ac(78) with
        {
            AcState = AcPowerState.Disconnected,
            ChargingState = BatteryChargingState.NotCharging,
        };
        await engine.TickAsync("unplugged");
        Assert.Equal(TimeSpan.FromSeconds(60), engine.RecommendedPollInterval());
    }

    [Fact]
    public async Task SafeSleepReleasesGateBeforeBlockingSleepCallAndExpiresAfterTtl()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(65));
        var clock = new TestClock();
        var blockingController = new BlockingSleepController();
        await using var engine = new GuardianEngine(
            GuardianTestData.Settings(),
            backend,
            telemetry,
            new FakeRuntimeStore(),
            clock,
            sleepController: blockingController);

        await engine.InitializeAsync();
        SafeSleepPreparationResult prepared = await engine.PrepareSafeSleepAsync();
        Assert.True(prepared.Prepared);
        Assert.NotEqual(GuardianState.SecuringAtTarget, prepared.RuntimeState.State);

        // Start RequestPreparedSleepAsync which blocks inside OS SetSuspendState.
        Task<bool> sleepTask = engine.RequestPreparedSleepAsync();
        await blockingController.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Engine gate MUST already be released so a concurrent TickAsync completes immediately!
        GuardianTickResult concurrentTick = await engine.TickAsync("concurrent tick while sleeping")
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotNull(concurrentTick);

        blockingController.Release.SetResult(true);
        Assert.True(await sleepTask);

        // Verify TTL auto-recovery if RequestPreparedSleepAsync is never called.
        telemetry.Current = GuardianTestData.Ac(65);
        await engine.TickAsync("boost again");
        SafeSleepPreparationResult secondPrepared = await engine.PrepareSafeSleepAsync();
        Assert.True(secondPrepared.Prepared);

        clock.Advance(TimeSpan.FromSeconds(31));
        GuardianTickResult afterTtl = await engine.TickAsync("after safe sleep TTL");
        Assert.False(engine.SafeSleepPrepared);
        Assert.Equal(GuardianState.BoostingStandard, afterTtl.RuntimeState.State);
    }

    [Fact]
    public async Task PrepareExitReturnsFalseOnTimeoutAndBlocksSubsequentSettingsAndSafeSleep()
    {
        var slowBackend = new SlowCancelableConservationBackend();
        GuardianSettings settings = GuardianTestData.Settings() with
        {
            ShutdownRestoreTimeoutMilliseconds = 40,
            ModeSettleDelayMilliseconds = 1,
            ModeVerificationTimeoutMilliseconds = 10,
            ModeWriteTimeoutMilliseconds = 100,
        };
        await using var slowEngine = new GuardianEngine(
            settings,
            slowBackend,
            new FakeBatteryTelemetrySource(GuardianTestData.Ac(65)),
            new FakeRuntimeStore(),
            new TestClock());

        await slowEngine.InitializeAsync();
        slowBackend.BlockConservationWrites = true;
        bool prepared = await slowEngine.PrepareExitAsync();
        Assert.False(prepared);

        // Now verify post-exit guards on ApplySettingsAsync / PrepareSafeSleepAsync / ClearFaultAsync.
        var okBackend = new FakeChargingModeController(ChargingMode.Conservation);
        await using var okEngine = new GuardianEngine(
            GuardianTestData.Settings(),
            okBackend,
            new FakeBatteryTelemetrySource(GuardianTestData.Ac(65)),
            new FakeRuntimeStore(),
            new TestClock());
        await okEngine.InitializeAsync();
        Assert.True(await okEngine.PrepareExitAsync());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            okEngine.ApplySettingsAsync(okEngine.Settings with { TargetPercentage = 85 }));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            okEngine.PrepareSafeSleepAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            okEngine.ClearFaultAsync());
    }

    [Fact]
    public async Task SetBoostEmitsTransitionEventAndPopulatesRecentActivity()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(65));
        var sink = new RecordingEventSink();
        await using var engine = new GuardianEngine(
            GuardianTestData.Settings(rapid: true),
            backend,
            telemetry,
            new FakeRuntimeStore(),
            new TestClock(),
            sink);

        GuardianTickResult result = await engine.InitializeAsync();

        Assert.Contains(result.Transitions, t => t.PreviousState == GuardianState.PreparingRapidBoost
            && t.NewState == GuardianState.BoostingRapid);
        Assert.Contains(sink.Transitions, t => t.NewState == GuardianState.BoostingRapid);
        Assert.NotEmpty(engine.RecentActivity);
        Assert.Contains(engine.RecentActivity, entry => entry.Kind == "transition" && entry.State == GuardianState.BoostingRapid);
    }

    [Fact]
    public async Task ChargePlateauDetectionAndHighChargeDangerAndEtaToTargetWorkEndToEnd()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var clock = new TestClock();
        GuardianSettings settings = GuardianTestData.Settings() with
        {
            TargetPercentage = 92,
            DangerThresholdPercentage = 90,
            ChargePlateauWarningMinutes = 15,
            HighTargetAcknowledged = false,
        };
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(70) with
        {
            ChargeRateMilliwatts = 30_000,
            RemainingCapacityMilliwattHours = 42_000,
            FullChargeCapacityMilliwattHours = 60_000,
        });
        await using var engine = new GuardianEngine(
            settings,
            backend,
            telemetry,
            new FakeRuntimeStore(),
            clock);

        await engine.InitializeAsync();
        Assert.False(engine.ChargePlateauDetected);
        Assert.NotNull(engine.LastTelemetry?.EstimatedTimeToTargetSeconds);
        Assert.True(engine.LastTelemetry!.EstimatedTimeToTargetSeconds > 0);

        // Stall at 70% for 15 minutes during active boost.
        clock.Advance(TimeSpan.FromMinutes(15));
        await engine.TickAsync("stalled boost");
        Assert.True(engine.ChargePlateauDetected);
        Assert.Contains("70%", engine.ChargePlateauDetail, StringComparison.Ordinal);

        // Battery climbs to 90% (>= DangerThresholdPercentage) while protection reduced.
        telemetry.Current = GuardianTestData.Ac(90);
        await engine.TickAsync("high charge");
        Assert.False(engine.ChargePlateauDetected);
        Assert.True(engine.HighChargeDangerActive);
    }

    [Fact]
    public async Task TelemetryUnknownGracePeriodDebouncesTransientBlipWhileAlreadyInConservation()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var clock = new TestClock();
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(50));
        GuardianSettings settings = GuardianTestData.Settings() with
        {
            TelemetryUnknownGracePeriodMilliseconds = 15_000,
        };
        await using var engine = new GuardianEngine(
            settings,
            backend,
            telemetry,
            new FakeRuntimeStore(),
            clock);

        GuardianTickResult initial = await engine.InitializeAsync();
        Assert.Equal(GuardianState.ProtectedBelowBoostStart, initial.RuntimeState.State);

        // Brief telemetry dropout while already safely in Conservation.
        telemetry.Current = BatteryTelemetry.Unknown(clock.UtcNow, "fake", "blip");
        clock.Advance(TimeSpan.FromSeconds(5));
        GuardianTickResult withinGrace = await engine.TickAsync("transient unknown");
        Assert.Equal(GuardianState.ProtectedBelowBoostStart, withinGrace.RuntimeState.State);

        // Once grace period expires, transition to TelemetryUnknown.
        clock.Advance(TimeSpan.FromSeconds(16));
        GuardianTickResult afterGrace = await engine.TickAsync("persistent unknown");
        Assert.Equal(GuardianState.TelemetryUnknown, afterGrace.RuntimeState.State);
    }

    [Fact]
    public async Task ChangingHysteresisWhileHoldingUpdatesEffectiveResumeThreshold()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(79));
        await using var engine = new GuardianEngine(
            GuardianTestData.Settings(),
            backend,
            telemetry,
            new FakeRuntimeStore(),
            new TestClock());

        GuardianTickResult held = await engine.InitializeAsync();
        Assert.Equal(75, held.RuntimeState.ResumeBelowPercentage);

        // Change hysteresis from 5% to 2% (new ResumeTrigger = 78%) while battery is at 77%.
        telemetry.Current = GuardianTestData.Ac(77);
        GuardianTickResult updated = await engine.ApplySettingsAsync(
            engine.Settings with { RechargeHysteresisPercentage = 2 });

        Assert.False(updated.RuntimeState.TargetHoldActive);
        Assert.Equal(GuardianState.BoostingStandard, updated.RuntimeState.State);
    }

    private sealed class BlockingSleepController : ISystemSleepController
    {
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Backend => "blocking-sleep-controller";

        public async ValueTask<bool> RequestSleepAsync(CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult(true);
            return await Release.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class SlowCancelableConservationBackend : IChargingModeController
    {
        private ChargingMode currentMode = ChargingMode.Conservation;

        public bool BlockConservationWrites { get; set; }
        public string Backend => "slow-backend";
        public bool IsAvailable() => true;
        public ValueTask<ChargingCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ChargingCapabilities(true, true, true, true, Backend));
        public ValueTask<ModeReadResult> ReadAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ModeReadResult(true, true, currentMode, (int)currentMode, Backend, null, TimeSpan.Zero, DateTimeOffset.UtcNow));

        public async ValueTask<ModeSetResult> SetAsync(ChargingMode mode, ModeWriteOptions options, CancellationToken cancellationToken = default)
        {
            if (mode == ChargingMode.Conservation && BlockConservationWrites)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }

            ChargingMode before = currentMode;
            currentMode = mode;
            return new ModeSetResult(mode, (int)mode, true, true, true, before, (int)before, mode, (int)mode, 1, Backend, null, TimeSpan.Zero, DateTimeOffset.UtcNow);
        }

        public ValueTask<ModeVerificationResult> VerifyAsync(ChargingMode expectedMode, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ModeVerificationResult(expectedMode, false, null, null, Backend, "timeout", TimeSpan.Zero, DateTimeOffset.UtcNow));
    }
}
