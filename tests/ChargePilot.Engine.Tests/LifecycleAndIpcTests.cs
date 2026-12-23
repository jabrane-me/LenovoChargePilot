using System.Collections.Concurrent;
using ChargePilot.Client;
using ChargePilot.Core;
using ChargePilot.Engine;

namespace ChargePilot.Engine.Tests;

public sealed class LifecycleAndIpcTests
{
    [Fact]
    public void SingleInstanceGuardAllowsOnlyOneOwner()
    {
        string name = $"Local\\ChargePilot.Test.{Guid.NewGuid():N}";
        Assert.True(SingleInstanceGuard.TryAcquire(name, out SingleInstanceGuard? first));
        using (first)
        {
            Assert.False(SingleInstanceGuard.TryAcquire(name, out SingleInstanceGuard? second));
            Assert.Null(second);
        }

        Assert.True(SingleInstanceGuard.TryAcquire(name, out SingleInstanceGuard? afterRelease));
        afterRelease!.Dispose();
    }

    [Fact]
    public async Task SingleInstanceGuardCanBeDisposedAfterAnAsyncContinuation()
    {
        string name = $"Local\\ChargePilot.Test.{Guid.NewGuid():N}";
        Assert.True(SingleInstanceGuard.TryAcquire(name, out SingleInstanceGuard? first));

        await Task.Yield();
        first!.Dispose();

        Assert.True(SingleInstanceGuard.TryAcquire(name, out SingleInstanceGuard? afterAwait));
        afterAwait!.Dispose();
    }

    [Fact]
    public void HeartbeatEvaluatorDistinguishesCurrentAndStaleRuntime()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        GuardianRuntimeState current = GuardianRuntimeState.CreateNew(now, "agent") with
        {
            HeartbeatTimestampUtc = now - TimeSpan.FromSeconds(2),
        };

        Assert.True(AgentHeartbeatEvaluator.Evaluate(current, now, TimeSpan.FromSeconds(5)).IsAlive);
        Assert.False(AgentHeartbeatEvaluator.Evaluate(current, now, TimeSpan.FromSeconds(1)).IsAlive);
    }

    [Fact]
    public async Task StartupRegistrationUsesBoundedTaskSchedulerCommands()
    {
        var runner = new FakeProcessRunner();
        var registration = new TaskSchedulerStartupRegistration(
            "C:\\Users\\test\\ChargePilot.Engine.exe",
            processRunner: runner);

        StartupOperationResult result = await registration.SetEnabledAsync(true, TimeSpan.FromSeconds(7));

        Assert.True(result.Succeeded);
        Assert.Contains(runner.Arguments, argument => argument == "/Create");
        Assert.Contains(runner.Arguments, argument => argument == "/XML");
        Assert.Contains(runner.Arguments, argument => argument == "/F");
    }

    [Fact]
    public async Task NamedPipeIpcReturnsStatusAndPersistsGuardianCommand()
    {
        string root = Path.Combine(Path.GetTempPath(), "ChargePilot", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var backend = new IpcFakeBackend(ChargingMode.Conservation);
        var telemetry = new IpcFakeTelemetry(55);
        var runtimeStore = new IpcMemoryRuntimeStore();
        var settingsStore = new JsonSettingsStore(Path.Combine(root, "settings.json"));
        GuardianSettings settings = GuardianSettings.Defaults with
        {
            GuardianEnabled = false,
            StartupInitializationDelayMilliseconds = 1,
            ActivePollIntervalMilliseconds = 1,
            IdleAcPollIntervalMilliseconds = 1,
            OnBatteryPollIntervalMilliseconds = 1,
            NearTargetPollIntervalMilliseconds = 1,
            ModeSettleDelayMilliseconds = 1,
            ModeVerificationTimeoutMilliseconds = 100,
            ModeWriteTimeoutMilliseconds = 100,
            ConservationRestoreRetryDelayMilliseconds = 1,
        };
        var engine = new GuardianEngine(settings, backend, telemetry, runtimeStore, new IpcClock());
        await engine.InitializeAsync();
        var lifecycle = new AgentLifecycle();
        lifecycle.MarkReady();
        string pipeName = $"ChargePilot.Test.{Guid.NewGuid():N}";
        using var server = new TestServerLifetime(new AgentIpcServer(
            engine,
            backend,
            new UnconfiguredStartupRegistration(),
            settingsStore,
            lifecycle,
            new TestLogger(),
            new AgentIpcOptions(pipeName, 8 * 1024),
            new WorldPipeFactory()));
        await server.StartAsync();

        try
        {
            var client = new ChargePilotAgentClient(pipeName);
            AgentResponse status = await client.SendAsync(new AgentRequest("status", "status-1"), TimeSpan.FromSeconds(5));
            Assert.True(status.Success);
            Assert.Equal("status-1", status.RequestId);
            Assert.Equal(GuardianState.GuardianOffObserving, status.Status!.GuardianState);
            Assert.False(status.Status.GuardianEnabled);
            Assert.Equal(1, status.Status.SettingsRevision);
        Assert.NotNull(status.Status.BackendCapabilities);
        Assert.True(status.Status.BackendCapabilities!.CanRead);
        Assert.True(status.Status.BackendCapabilities.CanSetConservation);
        Assert.Null(status.Status.RuntimeJournalWarning);
            Assert.False(status.Status.TargetHoldActive);
            Assert.Null(status.Status.HoldReason);
            Assert.False(status.Status.Settings!.PreventSleepWhileBoostCharging);
            Assert.False(status.Status.SleepInhibitionActive);
            Assert.Null(status.Status.SleepInhibitionError);

            AgentResponse changed = await client.SendAsync(
                new AgentRequest("set-guardian", "guardian-1", GuardianEnabled: true),
                TimeSpan.FromSeconds(5));
            Assert.True(changed.Success);
            Assert.True(changed.Status!.GuardianEnabled);
            Assert.Equal(0, backend.WriteCount);

            (GuardianSettings persisted, _) = await settingsStore.LoadAsync();
            Assert.True(persisted.GuardianEnabled);

            AgentResponse oversized = await client.SendAsync(
                new AgentRequest(new string('x', 9 * 1024), "oversized-1"),
                TimeSpan.FromSeconds(5));
            Assert.False(oversized.Success);
            Assert.Contains("maximum message size", oversized.Error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await server.StopAsync();
            await engine.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class TestServerLifetime : IDisposable
    {
        private readonly AgentIpcServer server;
        private readonly CancellationTokenSource cancellation = new();
        private Task? running;

        public TestServerLifetime(AgentIpcServer server) => this.server = server;

        public Task StartAsync()
        {
            running = server.StartAsync(cancellation.Token);
            return Task.CompletedTask;
        }

        public async Task StopAsync()
        {
            cancellation.Cancel();
            await server.StopAsync(CancellationToken.None);
            if (running is not null)
            {
                await running;
            }
        }

        public void Dispose() => cancellation.Dispose();
    }

    private sealed class TestLogger : Microsoft.Extensions.Logging.ILogger<AgentIpcServer>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => false;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
    }

    private sealed class FakeProcessRunner : IStartupProcessRunner
    {
        public ConcurrentBag<string> Arguments { get; } = [];

        public Task<ProcessRunResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            foreach (string argument in arguments)
            {
                Arguments.Add(argument);
            }

            return Task.FromResult(new ProcessRunResult(0, "task exists", string.Empty, false));
        }
    }

    private sealed class IpcFakeBackend : IChargingModeController
    {
        public IpcFakeBackend(ChargingMode mode) => CurrentMode = mode;
        public string Backend => "ipc-fake-backend";
        public ChargingMode CurrentMode { get; private set; }
        public int WriteCount { get; private set; }
        public bool IsAvailable() => true;
        public ValueTask<ChargingCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(new ChargingCapabilities(true, true, true, true, Backend));
        public ValueTask<ModeReadResult> ReadAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(new ModeReadResult(true, true, CurrentMode, (int)CurrentMode, Backend, null, TimeSpan.Zero, DateTimeOffset.UtcNow));
        public ValueTask<ModeSetResult> SetAsync(ChargingMode mode, ModeWriteOptions options, CancellationToken cancellationToken = default)
        {
            WriteCount++;
            ChargingMode before = CurrentMode;
            CurrentMode = mode;
            return ValueTask.FromResult(new ModeSetResult(mode, (int)mode, true, true, true, before, (int)before, mode, (int)mode, 1, Backend, null, TimeSpan.Zero, DateTimeOffset.UtcNow));
        }
        public async ValueTask<ModeVerificationResult> VerifyAsync(ChargingMode expectedMode, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            ModeReadResult read = await ReadAsync(cancellationToken);
            return new ModeVerificationResult(expectedMode, read.Mode == expectedMode, read.Mode, read.RawMode, Backend, null, TimeSpan.Zero, DateTimeOffset.UtcNow);
        }
    }

    private sealed class IpcFakeTelemetry : IBatteryTelemetrySource
    {
        public IpcFakeTelemetry(int percentage) => Percentage = percentage;
        public int Percentage { get; }
        public ValueTask<BatteryTelemetry> ReadAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(new BatteryTelemetry(Percentage, AcPowerState.Connected, BatteryChargingState.Charging, DateTimeOffset.UtcNow, "ipc-fake"));
    }

    private sealed class IpcMemoryRuntimeStore : IGuardianRuntimeStore
    {
        public GuardianRuntimeState? State { get; private set; }
        public ValueTask<GuardianRuntimeState?> LoadAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(State);
        public ValueTask SaveAsync(GuardianRuntimeState state, CancellationToken cancellationToken = default) { State = state; return ValueTask.CompletedTask; }
    }

    private sealed class IpcClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
