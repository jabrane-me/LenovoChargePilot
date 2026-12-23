using ChargePilot.Engine;

namespace ChargePilot.Engine.Tests;

public sealed class AgentCliTests
{
    [Theory]
    [InlineData("--status", AgentCliCommand.Status)]
    [InlineData("status", AgentCliCommand.Status)]
    [InlineData("--ping", AgentCliCommand.Ping)]
    [InlineData("ping", AgentCliCommand.Ping)]
    [InlineData("--shutdown", AgentCliCommand.Shutdown)]
    [InlineData("shutdown", AgentCliCommand.Shutdown)]
    public void ReadOnlyCommandsAreParsed(string argument, AgentCliCommand expected)
    {
        Assert.True(AgentCli.TryParse([argument], out AgentCliCommand command));
        Assert.Equal(expected, command);
    }

    [Fact]
    public void HostStartupRejectsUnknownArguments()
    {
        Assert.True(AgentCli.IsHostStartupArguments([]));
        Assert.True(AgentCli.IsHostStartupArguments(["--agent"]));
        Assert.True(AgentCli.IsSupervisorStartupArguments(["--supervise"]));
        Assert.False(AgentCli.IsSupervisorStartupArguments(["--agent"]));
        Assert.False(AgentCli.IsHostStartupArguments(["--set-guardian", "on"]));
        Assert.False(AgentCli.IsHostStartupArguments(["--unknown"]));
    }

    [Fact]
    public void StartupArgumentsCarryAnExplicitUserDataRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "ChargePilot", "agent-root");

        Assert.True(AgentCli.IsSupervisorStartupArguments(["--supervise", "--data-root", root]));
        Assert.True(AgentCli.IsHostStartupArguments(["--agent", "--data-root", root]));
        Assert.True(AgentCli.TryGetDataRoot(["--supervise", "--data-root", root], out string? parsedRoot));
        Assert.Equal(root, parsedRoot);
    }

    [Fact]
    public void StartupArgumentsRejectMalformedUserDataRootOptions()
    {
        Assert.False(AgentCli.IsSupervisorStartupArguments(["--supervise", "--data-root"]));
        Assert.False(AgentCli.IsHostStartupArguments(["--agent", "--unexpected", "root"]));
    }

    [Fact]
    public void ModeWritingArgumentsAreNotExposedByTheCli()
    {
        Assert.False(AgentCli.TryParse(["--set-guardian", "on"], out _));
        Assert.False(AgentCli.TryParse(["--apply-settings"], out _));
    }
}
