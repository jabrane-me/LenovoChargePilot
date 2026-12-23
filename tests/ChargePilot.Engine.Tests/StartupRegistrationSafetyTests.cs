using System.Collections.Generic;
using ChargePilot.Core;
using ChargePilot.Engine;

namespace ChargePilot.Engine.Tests;

public sealed class StartupRegistrationSafetyTests
{
    [Fact]
    public async Task MissingTaskIsHealthyWhenStartupIsDisabled()
    {
        var runner = new QueueProcessRunner(
            new ProcessRunResult(
                ExitCode: 1,
                StandardOutput: string.Empty,
                StandardError: "ERROR: The system cannot find the file specified.",
                TimedOut: false));
        var registration = CreateRegistration(runner);

        StartupHealth health = await registration.GetHealthAsync(expectedEnabled: false);

        Assert.True(health.IsHealthy);
        Assert.Equal(StartupRegistrationState.Disabled, health.State);
    }

    [Fact]
    public async Task QueryAccessDeniedIsNotReportedAsHealthyDisabled()
    {
        var runner = new QueueProcessRunner(
            new ProcessRunResult(
                ExitCode: 1,
                StandardOutput: string.Empty,
                StandardError: "Access is denied.",
                TimedOut: false));
        var registration = CreateRegistration(runner);

        StartupHealth health = await registration.GetHealthAsync(expectedEnabled: false);

        Assert.False(health.IsHealthy);
        Assert.Equal(StartupRegistrationState.Unhealthy, health.State);
        Assert.Contains("Access is denied", health.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QueryUsesLocaleIndependentTaskSchedulerXmlArguments()
    {
        var runner = new QueueProcessRunner(
            new ProcessRunResult(
                ExitCode: 1,
                StandardOutput: string.Empty,
                StandardError: "The system cannot find the file specified.",
                TimedOut: false));
        var registration = CreateRegistration(runner);

        StartupHealth health = await registration.GetHealthAsync(expectedEnabled: false);

        Assert.True(health.IsHealthy);
        Assert.Equal(
            new[] { "/Query", "/TN", "ChargePilot.Test.Startup", "/XML" },
            runner.LastArguments);
    }

    [Fact]
    public async Task DisablingAnAlreadyMissingTaskIsIdempotent()
    {
        var runner = new QueueProcessRunner(
            new ProcessRunResult(1, string.Empty, "The system cannot find the file specified.", false),
            new ProcessRunResult(1, string.Empty, "The system cannot find the file specified.", false));
        var registration = CreateRegistration(runner);

        StartupOperationResult operation = await registration.SetEnabledAsync(
            enabled: false,
            startupDelay: TimeSpan.Zero);

        Assert.True(operation.Succeeded);
        Assert.True(operation.Health.IsHealthy);
        Assert.Equal(StartupRegistrationState.Disabled, operation.Health.State);
    }

    [Fact]
    public async Task GeneratedTaskLaunchesBoundedSupervisorWithConfiguredDelay()
    {
        var runner = new QueueProcessRunner(
            new ProcessRunResult(0, string.Empty, string.Empty, false),
            new ProcessRunResult(0, string.Empty, string.Empty, false));
        var registration = CreateRegistration(runner);

        StartupOperationResult operation = await registration.SetEnabledAsync(
            enabled: true,
            new StartupRegistrationOptions(
                TimeSpan.FromSeconds(7),
                TimeSpan.FromSeconds(5),
                MaximumRestartAttempts: 3));

        Assert.True(operation.Succeeded);
        Assert.Contains("<Arguments>--supervise</Arguments>", runner.LastXml, StringComparison.Ordinal);
        Assert.Contains("<Delay>PT7S</Delay>", runner.LastXml, StringComparison.Ordinal);
        Assert.Contains("restart budget 3 attempt(s) after 5 second(s)", runner.LastXml, StringComparison.Ordinal);
        Assert.DoesNotContain("<RestartOnFailure>", runner.LastXml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GeneratedTaskCarriesAnExplicitUserDataRootWhenConfigured()
    {
        var runner = new QueueProcessRunner(
            new ProcessRunResult(0, string.Empty, string.Empty, false),
            new ProcessRunResult(0, string.Empty, string.Empty, false));
        string dataRoot = "D:\\ChargePilot-QA\\ChargePilot";
        var registration = new TaskSchedulerStartupRegistration(
            "C:\\Users\\test\\ChargePilot.Engine.exe",
            taskName: "ChargePilot.Test.Startup",
            processRunner: runner,
            dataRoot: dataRoot);

        StartupOperationResult operation = await registration.SetEnabledAsync(
            enabled: true,
            StartupRegistrationOptions.Defaults);

        Assert.True(operation.Succeeded);
        Assert.Contains("--supervise --data-root", runner.LastXml, StringComparison.Ordinal);
        Assert.Contains(dataRoot, runner.LastXml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GeneratedTrayTaskHasNoConsoleArgumentsOrAgentSupervisorCommand()
    {
        var runner = new QueueProcessRunner(
            new ProcessRunResult(0, string.Empty, string.Empty, false),
            new ProcessRunResult(0, string.Empty, string.Empty, false));
        var registration = new TaskSchedulerStartupRegistration(
            "C:\\Users\\test\\ChargePilot.App.exe",
            taskName: "ChargePilot.Test.Tray",
            processRunner: runner,
            taskKind: StartupTaskKind.TrayClient);

        StartupOperationResult operation = await registration.SetEnabledAsync(
            enabled: true,
            StartupRegistrationOptions.Defaults);

        Assert.True(operation.Succeeded);
        Assert.Contains("ChargePilot per-user tray client", runner.LastXml, StringComparison.Ordinal);
        Assert.Contains("<Arguments", runner.LastXml, StringComparison.Ordinal);
        Assert.DoesNotContain("--supervise", runner.LastXml, StringComparison.Ordinal);
    }

    private static TaskSchedulerStartupRegistration CreateRegistration(QueueProcessRunner runner) =>
        new(
            "C:\\Users\\test\\ChargePilot.Engine.exe",
            taskName: "ChargePilot.Test.Startup",
            processRunner: runner);

    private sealed class QueueProcessRunner : IStartupProcessRunner
    {
        private readonly Queue<ProcessRunResult> results;
        public IReadOnlyList<string> LastArguments { get; private set; } = Array.Empty<string>();
        public string LastXml { get; private set; } = string.Empty;

        public QueueProcessRunner(params ProcessRunResult[] results)
        {
            this.results = new Queue<ProcessRunResult>(results);
        }

        public Task<ProcessRunResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastArguments = new List<string>(arguments);
            int xmlIndex = -1;
            for (int index = 0; index < arguments.Count; index++)
            {
                if (string.Equals(arguments[index], "/XML", StringComparison.Ordinal))
                {
                    xmlIndex = index;
                    break;
                }
            }
            if (xmlIndex >= 0 && xmlIndex + 1 < arguments.Count)
            {
                LastXml = File.ReadAllText(arguments[xmlIndex + 1]);
            }
            return Task.FromResult(results.Dequeue());
        }
    }
}
