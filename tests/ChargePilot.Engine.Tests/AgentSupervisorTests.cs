using ChargePilot.Core;
using ChargePilot.Engine;

namespace ChargePilot.Engine.Tests;

public sealed class AgentSupervisorTests
{
    [Fact]
    public void StableRunThresholdUsesTwoHeartbeatIntervals()
    {
        GuardianSettings settings = GuardianSettings.Defaults with
        {
            EngineHeartbeatSeconds = 7,
        };

        Assert.Equal(TimeSpan.FromSeconds(14), AgentSupervisor.StableRunThreshold(settings));
    }

    [Fact]
    public void UnexpectedCleanExitIsReportedAsFailure()
    {
        Assert.Equal(1, AgentSupervisor.NormalizeUnexpectedExitCode(0));
        Assert.Equal(17, AgentSupervisor.NormalizeUnexpectedExitCode(17));
    }

    [Fact]
    public async Task UnexpectedCleanExitUsesTheBoundedRestartBudget()
    {
        string root = CreateTestRoot();
        try
        {
            await SaveSettingsAsync(
                root,
                GuardianSettings.Defaults with
                {
                    EngineHeartbeatSeconds = 1,
                    AgentRestartDelaySeconds = 1,
                    AgentMaximumRestartAttempts = 1,
                });

            var runner = new FakeAgentProcessRunner(
                new AgentProcessRunResult(0, TimeSpan.Zero),
                new AgentProcessRunResult(0, TimeSpan.Zero));
            int exitCode = await AgentSupervisor.RunAsync(
                root,
                CancellationToken.None,
                runner,
                _ => Task.FromResult<AgentResponse?>(null),
                SupervisorMutexName());

            Assert.Equal(1, exitCode);
            Assert.Equal(2, runner.CallCount);
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }

    [Fact]
    public async Task StableAgentRuntimeResetsTheRestartBudgetForLaterIncidents()
    {
        string root = CreateTestRoot();
        try
        {
            await SaveSettingsAsync(
                root,
                GuardianSettings.Defaults with
                {
                    EngineHeartbeatSeconds = 1,
                    AgentRestartDelaySeconds = 1,
                    AgentMaximumRestartAttempts = 1,
                });

            var runner = new FakeAgentProcessRunner(
                new AgentProcessRunResult(17, TimeSpan.Zero),
                new AgentProcessRunResult(17, TimeSpan.FromSeconds(2)),
                new AgentProcessRunResult(0, TimeSpan.Zero));
            int exitCode = await AgentSupervisor.RunAsync(
                root,
                CancellationToken.None,
                runner,
                _ => Task.FromResult<AgentResponse?>(null),
                SupervisorMutexName());

            Assert.Equal(1, exitCode);
            Assert.Equal(3, runner.CallCount);
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }

    private static async Task SaveSettingsAsync(string root, GuardianSettings settings)
    {
        Directory.CreateDirectory(root);
        await new JsonSettingsStore(ChargePilotPaths.GetSettingsPath(root))
            .SaveAsync(settings, revision: 1);
    }

    private static string CreateTestRoot() => Path.Combine(
        Path.GetTempPath(),
        $"ChargePilot.SupervisorTests.{Guid.NewGuid():N}",
        "ChargePilot");

    private static string SupervisorMutexName() =>
        $"Local\\ChargePilot.Test.Supervisor.{Guid.NewGuid():N}";

    private static void DeleteTestRoot(string root)
    {
        string parent = Directory.GetParent(root)?.FullName ?? root;
        if (Directory.Exists(parent))
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    private sealed class FakeAgentProcessRunner(params AgentProcessRunResult[] runs) : IAgentProcessRunner
    {
        private readonly Queue<AgentProcessRunResult> remaining = new(runs);

        public int CallCount { get; private set; }

        public Task<AgentProcessRunResult> RunAsync(string root, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            return Task.FromResult(remaining.Dequeue());
        }
    }
}
