using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChargePilot.Client;
using ChargePilot.Core;
using ChargePilot.Engine;
using ChargePilot.Telemetry;
using Microsoft.Extensions.Logging;

namespace ChargePilot.Engine.Tests;

public sealed class EngineResilienceAndIpcTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    [Fact]
    public void NativeAbiStructsMatchWindowsX64Layouts()
    {
        Assert.Equal(76, Marshal.SizeOf<SystemPowerCapabilities>());
        Assert.Equal(20, Marshal.OffsetOf<SystemPowerCapabilities>(nameof(SystemPowerCapabilities.AoAc)).ToInt32());
        Assert.Equal(3, WindowsPowerRequestNativeApi.PowerRequestExecutionRequired);

        if (nint.Size == 8)
        {
            Assert.Equal(144, Marshal.SizeOf<SafeProcessJobObject.JobObjectExtendedLimitInformation>());
        }
    }

    [Fact]
    public async Task CachedStartupRegistrationPreventsSchtasksSpawnStormAndInvalidatesOnDemand()
    {
        var clock = new EngineTestClock();
        var inner = new CountingStartupRegistration();
        var cached = new CachedStartupRegistration(inner, clock, TimeSpan.FromMinutes(5));

        for (int i = 0; i < 10; i++)
        {
            StartupHealth h = await cached.GetHealthAsync(expectedEnabled: true);
            Assert.True(h.IsHealthy);
        }

        Assert.Equal(1, inner.HealthCalls);

        // Cache invalidation forces immediate refresh.
        cached.InvalidateCache();
        _ = await cached.GetHealthAsync(expectedEnabled: true);
        Assert.Equal(2, inner.HealthCalls);

        // After 5-minute TTL expires, next call refreshes cleanly.
        clock.Advance(TimeSpan.FromMinutes(5));
        _ = await cached.GetHealthAsync(expectedEnabled: true);
        Assert.Equal(3, inner.HealthCalls);
    }

    [Theory]
    [InlineData(0, "PT0S")]
    [InlineData(250, "PT1S")]
    [InlineData(999, "PT1S")]
    [InlineData(1_500, "PT2S")]
    [InlineData(7_000, "PT7S")]
    [InlineData(60_000, "PT1M")]
    public void TaskDurationNeverEmitsInvalidEmptyPt(int milliseconds, string expectedIso)
    {
        string actual = TaskSchedulerStartupRegistration.ToTaskDuration(TimeSpan.FromMilliseconds(milliseconds));
        Assert.Equal(expectedIso, actual);
    }

    [Fact]
    public async Task XmlStartupQueryValidatesFieldsAcrossLocalesAndRejectsMismatch()
    {
        const string validXml = """
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>ChargePilot per-user battery guardian supervisor; restart budget 3 attempt(s)</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger><Enabled>true</Enabled><Delay>PT2S</Delay></LogonTrigger>
              </Triggers>
              <Actions Context="Author">
                <Exec>
                  <Command>C:\Users\test\ChargePilot.Engine.exe</Command>
                  <Arguments>--supervise</Arguments>
                  <WorkingDirectory>C:\Users\test</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;

        const string wrongCommandXml = """
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers><TimeTrigger /></Triggers>
              <Actions Context="Author">
                <Exec>
                  <Command>C:\Other\Wrong.exe</Command>
                  <Arguments></Arguments>
                  <WorkingDirectory>N/A</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;

        var validRunner = new QueueRunner(new ProcessRunResult(0, validXml, string.Empty, false));
        var reg = new TaskSchedulerStartupRegistration(
            @"C:\Users\test\ChargePilot.Engine.exe",
            taskName: "ChargePilot.XmlTest",
            processRunner: validRunner);
        StartupHealth validHealth = await reg.GetHealthAsync(expectedEnabled: true);
        Assert.True(validHealth.IsHealthy);
        Assert.Equal(StartupRegistrationState.Enabled, validHealth.State);

        var badRunner = new QueueRunner(new ProcessRunResult(0, wrongCommandXml, string.Empty, false));
        var badReg = new TaskSchedulerStartupRegistration(
            @"C:\Users\test\ChargePilot.Engine.exe",
            taskName: "ChargePilot.XmlTest",
            processRunner: badRunner);
        StartupHealth badHealth = await badReg.GetHealthAsync(expectedEnabled: true);
        Assert.False(badHealth.IsHealthy);
        Assert.Equal(StartupRegistrationState.Unhealthy, badHealth.State);
        Assert.Contains("does not point to this Agent supervisor", badHealth.Detail, StringComparison.Ordinal);
        Assert.Contains("not a logon task", badHealth.Detail, StringComparison.Ordinal);

        // Localized French missing-task error when StartWithWindows=false is treated cleanly as Disabled.
        var frenchMissingRunner = new QueueRunner(new ProcessRunResult(
            1,
            string.Empty,
            "ERREUR : Le système ne trouve pas le fichier spécifié.",
            false));
        var frenchReg = new TaskSchedulerStartupRegistration(
            @"C:\Users\test\ChargePilot.Engine.exe",
            taskName: "ChargePilot.XmlTest",
            processRunner: frenchMissingRunner);
        StartupHealth frenchHealth = await frenchReg.GetHealthAsync(expectedEnabled: false);
        Assert.True(frenchHealth.IsHealthy);
        Assert.Equal(StartupRegistrationState.Disabled, frenchHealth.State);
    }

    [Fact]
    public async Task CompositeStartupRegistrationRollsBackAgentTaskWhenTrayTaskFails()
    {
        var agent = new ToggleableStartupRegistration { FailSet = false };
        var tray = new ToggleableStartupRegistration { FailSet = true };
        var composite = new CompositeStartupRegistration(agent, tray);

        StartupOperationResult result = await composite.SetEnabledAsync(true, StartupRegistrationOptions.Defaults);

        Assert.False(result.Succeeded);
        Assert.Equal([true, false], agent.SetHistory);
    }

    [Fact]
    public async Task IpcServerHandlesConcurrentClientsStalledClientPipelinedRequestsAndNewCommands()
    {
        string root = CreateTempDirectory();
        try
        {
            var backend = new SimpleFakeBackend(ChargingMode.Conservation) { ForceMismatch = true };
            var telemetry = new MutableBatteryTelemetrySource(
                new BatteryTelemetry(65, AcPowerState.Connected, BatteryChargingState.Charging, DateTimeOffset.UtcNow, "test")
                {
                    ChargeRateMilliwatts = 35_000,
                    BatteryHealthPercentage = 94.5,
                    CycleCount = 88,
                });
            var settingsStore = new JsonSettingsStore(Path.Combine(root, "settings.json"));
            GuardianSettings settings = FastSettings(enabled: true);
            await settingsStore.SaveAsync(settings, 1);

            var engine = new GuardianEngine(
                settings,
                backend,
                telemetry,
                new MemoryRuntimeStore(),
                new EngineTestClock());
            await engine.InitializeAsync();
            Assert.Equal(GuardianState.ModeVerificationFailed, engine.RuntimeState.State);

            var countingStartup = new CountingStartupRegistration();
            var cachedStartup = new CachedStartupRegistration(countingStartup, new EngineTestClock(), TimeSpan.FromMinutes(5));
            var lifecycle = new AgentLifecycle();
            lifecycle.MarkReady();

            string pipeName = $"ChargePilot.ConcurrentTest.{Guid.NewGuid():N}";
            var server = new AgentIpcServer(
                engine,
                backend,
                cachedStartup,
                settingsStore,
                lifecycle,
                new NullLogger<AgentIpcServer>(),
                new AgentIpcOptions(
                    pipeName,
                    MaximumMessageBytes: 16 * 1024,
                    ClientReadTimeout: TimeSpan.FromMilliseconds(350),
                    ClientIdleTimeout: TimeSpan.FromMilliseconds(500)),
                new WorldPipeFactory(maxConcurrentClients: 4),
                hostApplicationLifetime: null,
                modernStandbyDetector: () => true);

            using var hostCts = new CancellationTokenSource();
            await server.StartAsync(hostCts.Token);
            try
            {
                // 1. Open a STALLED client that writes half a line without '\n' and sits idle.
                await using var stalledPipe = new NamedPipeClientStream(
                    ".",
                    pipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await stalledPipe.ConnectAsync(5_000);
                byte[] partial = Encoding.UTF8.GetBytes("{\"command\":\"ping\"");
                await stalledPipe.WriteAsync(partial);
                await stalledPipe.FlushAsync();

                // 2. While stalled client is connected, 3 concurrent healthy clients MUST succeed immediately!
                var client = new ChargePilotAgentClient(pipeName);
                AgentResponse[] concurrentResponses = await Task.WhenAll(
                    client.GetStatusAsync(TimeSpan.FromSeconds(5)),
                    client.PingAsync(TimeSpan.FromSeconds(5)),
                    client.GetStatusAsync(TimeSpan.FromSeconds(5)));

                Assert.All(concurrentResponses, r => Assert.True(r.Success));
                Assert.True(concurrentResponses[0].Status!.ModernStandbyDetected);
                Assert.True(concurrentResponses[0].Status!.CanClearFault);
                Assert.Equal(94.5, concurrentResponses[0].Status!.Telemetry?.BatteryHealthPercentage);
                Assert.Equal(1, countingStartup.HealthCalls); // Cached!

                // 3. RefreshStartupHealth invalidates the cache and triggers a fresh check.
                AgentResponse refreshed = await client.RefreshStartupHealthAsync(TimeSpan.FromSeconds(5));
                Assert.True(refreshed.Success);
                Assert.Equal(2, countingStartup.HealthCalls);

                // 4. ClearFault recovers ModeVerificationFailed via IPC.
                backend.ForceMismatch = false;
                AgentResponse cleared = await client.ClearFaultAsync(TimeSpan.FromSeconds(5));
                Assert.True(cleared.Success);
                Assert.Equal(GuardianState.BoostingStandard, cleared.Status!.GuardianState);
                Assert.False(cleared.Status.CanClearFault);

                // 5. Pipelined two newline-delimited requests sent in ONE write MUST both receive responses!
                await using var pipelinedPipe = new NamedPipeClientStream(
                    ".",
                    pipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipelinedPipe.ConnectAsync(5_000);
                string twoLines =
                    JsonSerializer.Serialize(new AgentRequest(AgentIpcCommands.Ping, "pipe-1"), JsonOptions) + "\n" +
                    JsonSerializer.Serialize(new AgentRequest(AgentIpcCommands.Status, "pipe-2"), JsonOptions) + "\n";
                await pipelinedPipe.WriteAsync(Encoding.UTF8.GetBytes(twoLines));
                await pipelinedPipe.FlushAsync();

                using var pipeReader = new StreamReader(pipelinedPipe, Encoding.UTF8, false, 4096, leaveOpen: true);
                using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                string? line1 = await pipeReader.ReadLineAsync(readCts.Token);
                string? line2 = await pipeReader.ReadLineAsync(readCts.Token);
                Assert.NotNull(line1);
                Assert.NotNull(line2);
                Assert.Equal("pipe-1", JsonSerializer.Deserialize<AgentResponse>(line1!, JsonOptions)!.RequestId);
                Assert.Equal("pipe-2", JsonSerializer.Deserialize<AgentResponse>(line2!, JsonOptions)!.RequestId);
            }
            finally
            {
                hostCts.Cancel();
                await server.StopAsync(CancellationToken.None);
                await engine.DisposeAsync();
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GuardianHostedServiceCancelsLosingWaitersHonorsIntervalsAndHandlesOsSuspend()
    {
        var backend = new SimpleFakeBackend(ChargingMode.Conservation);
        var telemetry = new MutableBatteryTelemetrySource(
            new BatteryTelemetry(76, AcPowerState.Connected, BatteryChargingState.Charging, DateTimeOffset.UtcNow, "test"));
        GuardianSettings settings = FastSettings(enabled: true) with
        {
            ActivePollIntervalMilliseconds = 15_000,
            IdleAcPollIntervalMilliseconds = 30_000,
            OnBatteryPollIntervalMilliseconds = 60_000,
            NearTargetPollIntervalMilliseconds = 5_000,
            EngineHeartbeatSeconds = 30,
            TargetPercentage = 80,
            StopLeadPercentage = 1,
            DangerMarginPercentage = 5,
        };
        var clock = new EngineTestClock();
        await using var engine = new GuardianEngine(settings, backend, telemetry, new MemoryRuntimeStore(), clock);
        var fakeNotifier = new FakeSuspendResumeNotifier();
        await using var monitor = new PowerStatusChangeMonitor(
            telemetry,
            () => TimeSpan.FromHours(1), // prevent background poll noise
            onSystemSuspending: ct => engine.PrepareSuspendAsync(ct),
            clock: clock,
            suspendResumeNotifier: fakeNotifier);

        var observedDelays = new List<TimeSpan>();
        int pollCount = 0;
        var secondPollStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeWakeObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var service = new GuardianHostedService(
            engine,
            new AgentLifecycle(),
            monitor,
            new NullLogger<GuardianHostedService>(),
            delayAsync: async (interval, ct) =>
            {
                observedDelays.Add(interval);
                int current = Interlocked.Increment(ref pollCount);
                if (current <= 2)
                {
                    // Let first two scheduled polls win immediately so WaitAsync gets cancelled twice cleanly.
                    await Task.Yield();
                    return;
                }

                if (current == 3)
                {
                    secondPollStarted.TrySetResult(true);
                }

                if (current == 4)
                {
                    resumeWakeObserved.TrySetResult(true);
                }

                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            });

        using var stopCts = new CancellationTokenSource();
        await service.StartAsync(stopCts.Token);
        try
        {
            await secondPollStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Boosting at 76% (>= 79 - 5 = 74) MUST request 5s NearTargetPollInterval!
            Assert.Contains(TimeSpan.FromSeconds(5), observedDelays);
            Assert.Equal(ChargingMode.Normal, backend.CurrentMode);

            // Simulate Windows PBT_APMSUSPEND (lid close): Conservation MUST be restored immediately!
            fakeNotifier.TriggerSuspend();
            Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
            Assert.False(engine.RuntimeState.ProtectionReduced);

            // Simulate Windows PBT_APMRESUMEAUTOMATIC: MUST wake the hosted service immediately
            // (proving zombie waiters from polls 1 & 2 did NOT steal the signal)!
            telemetry.Set(new BatteryTelemetry(76, AcPowerState.Disconnected, BatteryChargingState.NotCharging, DateTimeOffset.UtcNow, "test"));
            fakeNotifier.TriggerResume();
            await resumeWakeObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // On battery MUST honor full 60s OnBatteryPollInterval (NOT clamped to 30s heartbeat)!
            Assert.Equal(TimeSpan.FromSeconds(60), service.GetNextPollInterval());
        }
        finally
        {
            stopCts.Cancel();
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AtomicJsonFileRetriesLockedFileAndJsonSettingsStoreQuarantinesCorruptJson()
    {
        string root = CreateTempDirectory();
        try
        {
            // 1. Corrupt settings.json is quarantined and safe defaults (GuardianEnabled=false) are returned.
            string settingsPath = Path.Combine(root, "settings.json");
            await File.WriteAllTextAsync(settingsPath, "{ broken settings json !!!");

            var store = new JsonSettingsStore(settingsPath);
            (GuardianSettings loaded, int revision) = await store.LoadAsync();

            Assert.False(loaded.GuardianEnabled);
            Assert.Equal(1, revision);
            Assert.NotNull(store.LastLoadWarning);
            Assert.False(File.Exists(settingsPath));
            Assert.Single(Directory.GetFiles(root, "settings.json.corrupt-*.json"));

            // 2. AtomicJsonFile succeeds when a transient FileShare.None lock releases after 60ms.
            string lockedPath = Path.Combine(root, "contended.json");
            await File.WriteAllTextAsync(lockedPath, "{}");

            var lockStream = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            _ = Task.Run(async () =>
            {
                await Task.Delay(60);
                lockStream.Dispose();
            });

            await AtomicJsonFile.WriteAsync(
                lockedPath,
                new { ok = true },
                JsonOptions,
                retryDelaysMs: [25, 50, 100, 200],
                CancellationToken.None);

            string written = await File.ReadAllTextAsync(lockedPath);
            Assert.Contains("\"ok\":true", written, StringComparison.Ordinal);

            // 3. FileGuardianEventSink isolates locked-file failures without crashing and writes UTF-8 without BOM + string enums.
            string logDir = Path.Combine(root, "logs");
            await using var sink = new FileGuardianEventSink(logDir);
            var transition = new GuardianTransition(
                GuardianState.Starting,
                GuardianState.BoostingRapid,
                "test transition",
                65,
                AcPowerState.Connected,
                BatteryChargingState.Charging,
                ChargingMode.Rapid,
                ChargingMode.Rapid,
                1,
                "sess-1",
                DateTimeOffset.UtcNow);
            await sink.OnTransitionAsync(transition);

            byte[] logBytes = await File.ReadAllBytesAsync(Path.Combine(logDir, "engine.jsonl"));
            Assert.False(logBytes.Length >= 3 && logBytes[0] == 0xEF && logBytes[1] == 0xBB && logBytes[2] == 0xBF);
            string logText = Encoding.UTF8.GetString(logBytes);
            Assert.Contains("\"newState\":\"BoostingRapid\"", logText, StringComparison.Ordinal);

            // Holding an exclusive lock on engine.jsonl MUST NOT throw out of OnTransitionAsync!
            using (new FileStream(Path.Combine(logDir, "engine.jsonl"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                await sink.OnTransitionAsync(transition);
                Assert.NotNull(sink.LastWriteWarning);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AgentSupervisorSurvivesCorruptSettingsAndRespectsLockedShutdownMarker()
    {
        string parent = Path.Combine(Path.GetTempPath(), $"ChargePilot.SupTest.{Guid.NewGuid():N}");
        string root = Path.Combine(parent, "ChargePilot");
        Directory.CreateDirectory(root);
        try
        {
            // Corrupt settings.json is safely quarantined by JsonSettingsStore instead of crashing supervisor with JsonException!
            await File.WriteAllTextAsync(ChargePilotPaths.GetSettingsPath(root), "{ corrupt json");

            string markerPath = ChargePilotPaths.GetShutdownRequestPath(root);
            FileStream? markerLock = null;
            var runner = new CallbackProcessRunner(() =>
            {
                AgentShutdownRequest.Mark(root);
                // Lock the marker exclusively (simulating AV scanning the marker right after Mark())
                markerLock = new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                return new AgentProcessRunResult(0, TimeSpan.FromSeconds(5));
            });

            int exitCode;
            try
            {
                exitCode = await AgentSupervisor.RunAsync(
                    root,
                    CancellationToken.None,
                    runner,
                    _ => Task.FromResult<AgentResponse?>(null),
                    $"Local\\ChargePilot.Test.Sup.{Guid.NewGuid():N}");
            }
            finally
            {
                markerLock?.Dispose();
            }

            // Supervisor MUST NOT respawn after intentional exit even when AV temporarily locked marker deletion!
            Assert.Equal(0, exitCode);
            Assert.Equal(1, runner.Calls);
        }
        finally
        {
            if (Directory.Exists(parent))
            {
                Directory.Delete(parent, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SafeSleepExecutesOffIpcLoopAndNeverBlocksSubsequentIpcClients()
    {
        string root = CreateTempDirectory();
        try
        {
            var backend = new SimpleFakeBackend(ChargingMode.Conservation);
            var telemetry = new MutableBatteryTelemetrySource(
                new BatteryTelemetry(65, AcPowerState.Connected, BatteryChargingState.Charging, DateTimeOffset.UtcNow, "test"));
            var blockingSleep = new BlockingEngineSleepController();
            var settingsStore = new JsonSettingsStore(Path.Combine(root, "settings.json"));
            GuardianSettings settings = FastSettings(enabled: true);
            await settingsStore.SaveAsync(settings, 1);

            var engine = new GuardianEngine(
                settings,
                backend,
                telemetry,
                new MemoryRuntimeStore(),
                new EngineTestClock(),
                sleepController: blockingSleep);
            await engine.InitializeAsync();
            Assert.Equal(ChargingMode.Normal, backend.CurrentMode);

            var lifecycle = new AgentLifecycle();
            lifecycle.MarkReady();
            string pipeName = $"ChargePilot.SafeSleepTest.{Guid.NewGuid():N}";
            var server = new AgentIpcServer(
                engine,
                backend,
                new UnconfiguredStartupRegistration(),
                settingsStore,
                lifecycle,
                new NullLogger<AgentIpcServer>(),
                new AgentIpcOptions(pipeName),
                new WorldPipeFactory(maxConcurrentClients: 4));

            using var hostCts = new CancellationTokenSource();
            await server.StartAsync(hostCts.Token);
            try
            {
                var client = new ChargePilotAgentClient(pipeName);
                AgentResponse sleepResp = await client.RequestSafeSleepAsync(TimeSpan.FromSeconds(5));
                Assert.True(sleepResp.Success);
                Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);

                // Wait until off-loop RequestPreparedSleepAsync enters blocking SetSuspendState.
                await blockingSleep.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // While SetSuspendState is blocked, IPC MUST still serve other clients immediately!
                AgentResponse pingWhileSleeping = await client.PingAsync(TimeSpan.FromSeconds(5));
                Assert.True(pingWhileSleeping.Success);

                blockingSleep.Release.TrySetResult(true);
            }
            finally
            {
                blockingSleep.Release.TrySetResult(true);
                hostCts.Cancel();
                await server.StopAsync(CancellationToken.None);
                await engine.DisposeAsync();
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WindowsSystemSleepInhibitorPairsExecutionRequiredOnModernStandby()
    {
        var native = new ModernStandbyNativeApi();
        await using var inhibitor = new WindowsSystemSleepInhibitor(native);

        Assert.True(inhibitor.ModernStandbyDetected);
        Assert.Contains("Modern Standby", inhibitor.Backend, StringComparison.Ordinal);

        SleepInhibitionResult acquired = await inhibitor.SetActiveAsync(true, "boost");
        Assert.True(acquired.Succeeded);
        Assert.Equal(["create:boost", "set-system:77", "set-exec:77"], native.Calls);

        SleepInhibitionResult released = await inhibitor.SetActiveAsync(false, "done");
        Assert.True(released.Succeeded);
        Assert.Equal(
            ["create:boost", "set-system:77", "set-exec:77", "clear-exec:77", "clear-system:77", "close:77"],
            native.Calls);
    }

    private static GuardianSettings FastSettings(bool enabled) => GuardianSettings.Defaults with
    {
        GuardianEnabled = enabled,
        StartupInitializationDelayMilliseconds = 1,
        ModeSettleDelayMilliseconds = 1,
        ModeVerificationTimeoutMilliseconds = 100,
        ModeWriteTimeoutMilliseconds = 100,
        ConservationRestoreRetryDelayMilliseconds = 1,
        ActivePollIntervalMilliseconds = 10,
        IdleAcPollIntervalMilliseconds = 10,
        OnBatteryPollIntervalMilliseconds = 10,
        NearTargetPollIntervalMilliseconds = 10,
    };

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "ChargePilot", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class EngineTestClock : IClock
    {
        private long ticks;
        public DateTimeOffset UtcNow { get; private set; } = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);
        public long GetTimestamp() => ticks;
        public TimeSpan GetElapsedTime(long startingTimestamp) => TimeSpan.FromTicks(Math.Max(0L, ticks - startingTimestamp));
        public void Advance(TimeSpan delta)
        {
            UtcNow += delta;
            if (delta > TimeSpan.Zero)
            {
                ticks += delta.Ticks;
            }
        }

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default) =>
            Task.Delay(delay, cancellationToken);
    }

    private sealed class CountingStartupRegistration : IStartupRegistration
    {
        public int HealthCalls { get; private set; }

        public ValueTask<StartupHealth> GetHealthAsync(bool expectedEnabled, CancellationToken cancellationToken = default)
        {
            HealthCalls++;
            return ValueTask.FromResult(new StartupHealth(
                expectedEnabled ? StartupRegistrationState.Enabled : StartupRegistrationState.Disabled,
                true,
                "ok",
                DateTimeOffset.UtcNow));
        }

        public ValueTask<StartupOperationResult> SetEnabledAsync(
            bool enabled,
            StartupRegistrationOptions options,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new StartupOperationResult(
                true,
                new StartupHealth(enabled ? StartupRegistrationState.Enabled : StartupRegistrationState.Disabled, true, "ok", DateTimeOffset.UtcNow),
                null));
    }

    private sealed class ToggleableStartupRegistration : IStartupRegistration
    {
        public bool FailSet { get; set; }
        public List<bool> SetHistory { get; } = [];

        public ValueTask<StartupHealth> GetHealthAsync(bool expectedEnabled, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new StartupHealth(
                expectedEnabled ? StartupRegistrationState.Enabled : StartupRegistrationState.Disabled,
                !FailSet,
                FailSet ? "simulated failure" : "ok",
                DateTimeOffset.UtcNow));

        public ValueTask<StartupOperationResult> SetEnabledAsync(
            bool enabled,
            StartupRegistrationOptions options,
            CancellationToken cancellationToken = default)
        {
            SetHistory.Add(enabled);
            if (FailSet)
            {
                return ValueTask.FromResult(new StartupOperationResult(
                    false,
                    new StartupHealth(StartupRegistrationState.Unhealthy, false, "tray task failed", DateTimeOffset.UtcNow),
                    "tray task failed"));
            }

            return ValueTask.FromResult(new StartupOperationResult(
                true,
                new StartupHealth(enabled ? StartupRegistrationState.Enabled : StartupRegistrationState.Disabled, true, "ok", DateTimeOffset.UtcNow),
                null));
        }
    }

    private sealed class QueueRunner(params ProcessRunResult[] items) : IStartupProcessRunner
    {
        private readonly Queue<ProcessRunResult> queue = new(items);
        public Task<ProcessRunResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            Task.FromResult(queue.Dequeue());
    }

    private sealed class SimpleFakeBackend : IChargingModeController
    {
        public SimpleFakeBackend(ChargingMode initial) => CurrentMode = initial;
        public string Backend => "simple-fake";
        public ChargingMode CurrentMode { get; private set; }
        public bool ForceMismatch { get; set; }
        public bool IsAvailable() => true;
        public ValueTask<ChargingCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ChargingCapabilities(true, true, true, true, Backend));
        public ValueTask<ModeReadResult> ReadAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ModeReadResult(true, true, CurrentMode, (int)CurrentMode, Backend, null, TimeSpan.Zero, DateTimeOffset.UtcNow));
        public ValueTask<ModeSetResult> SetAsync(ChargingMode mode, ModeWriteOptions options, CancellationToken cancellationToken = default)
        {
            ChargingMode before = CurrentMode;
            if (!ForceMismatch)
            {
                CurrentMode = mode;
            }

            return ValueTask.FromResult(new ModeSetResult(
                mode, (int)mode, true, true, !ForceMismatch && CurrentMode == mode,
                before, (int)before, CurrentMode, (int)CurrentMode, (int)mode, Backend,
                ForceMismatch ? "forced mismatch" : null, TimeSpan.Zero, DateTimeOffset.UtcNow));
        }
        public async ValueTask<ModeVerificationResult> VerifyAsync(ChargingMode expectedMode, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            ModeReadResult r = await ReadAsync(cancellationToken);
            return new ModeVerificationResult(expectedMode, r.Mode == expectedMode, r.Mode, r.RawMode, Backend, null, TimeSpan.Zero, DateTimeOffset.UtcNow);
        }
    }

    private sealed class MemoryRuntimeStore : IGuardianRuntimeStore
    {
        private GuardianRuntimeState? current;
        public ValueTask<GuardianRuntimeState?> LoadAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(current);
        public ValueTask SaveAsync(GuardianRuntimeState state, CancellationToken cancellationToken = default) { current = state; return ValueTask.CompletedTask; }
    }

    private sealed class NullLogger<T> : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
    }

    private sealed class FakeSuspendResumeNotifier : ISuspendResumeNotifier
    {
        private Action? onSuspending;
        private Action? onResumed;

        public IDisposable Register(Action onSuspending, Action onResumed)
        {
            this.onSuspending = onSuspending;
            this.onResumed = onResumed;
            return new ActionDisposable(() => { this.onSuspending = null; this.onResumed = null; });
        }

        public void TriggerSuspend() => onSuspending?.Invoke();
        public void TriggerResume() => onResumed?.Invoke();

        private sealed class ActionDisposable(Action action) : IDisposable
        {
            public void Dispose() => action();
        }
    }

    private sealed class CallbackProcessRunner(Func<AgentProcessRunResult> callback) : IAgentProcessRunner
    {
        public int Calls { get; private set; }
        public Task<AgentProcessRunResult> RunAsync(string root, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(callback());
        }
    }

    private sealed class BlockingEngineSleepController : ISystemSleepController
    {
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Backend => "blocking-engine-sleep";

        public async ValueTask<bool> RequestSleepAsync(CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult(true);
            return await Release.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class ModernStandbyNativeApi : IWindowsPowerRequestNativeApi
    {
        public bool IsSupported => true;
        public bool IsModernStandbySupported() => true;
        public List<string> Calls { get; } = [];

        public nint PowerCreateRequest(string reason, out int errorCode) { Calls.Add($"create:{reason}"); errorCode = 0; return new(77); }
        public bool PowerSetSystemRequired(nint handle, out int errorCode) { Calls.Add($"set-system:{handle}"); errorCode = 0; return true; }
        public bool PowerClearSystemRequired(nint handle, out int errorCode) { Calls.Add($"clear-system:{handle}"); errorCode = 0; return true; }
        public bool PowerSetExecutionRequired(nint handle, out int errorCode) { Calls.Add($"set-exec:{handle}"); errorCode = 0; return true; }
        public bool PowerClearExecutionRequired(nint handle, out int errorCode) { Calls.Add($"clear-exec:{handle}"); errorCode = 0; return true; }
        public bool CloseHandle(nint handle, out int errorCode) { Calls.Add($"close:{handle}"); errorCode = 0; return true; }
    }
}
