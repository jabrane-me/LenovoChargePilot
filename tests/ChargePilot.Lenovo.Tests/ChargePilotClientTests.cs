using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChargePilot.Client;
using ChargePilot.Core;

namespace ChargePilot.Lenovo.Tests;

public sealed class ChargePilotClientTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    [Fact]
    public void PipeNameProviderReturnsStableScopedNames()
    {
        Assert.StartsWith("ChargePilot.Agent.v1.", PipeNameProvider.CurrentUserPipeName, StringComparison.Ordinal);
        Assert.StartsWith("Local\\ChargePilot.Agent.v1.", PipeNameProvider.CurrentUserMutexName, StringComparison.Ordinal);
        Assert.StartsWith("Local\\ChargePilot.Agent.Supervisor.v1.", PipeNameProvider.CurrentUserSupervisorMutexName, StringComparison.Ordinal);
        Assert.StartsWith("ChargePilot.Agent.", PipeNameProvider.CurrentUserTaskName, StringComparison.Ordinal);
        Assert.StartsWith("ChargePilot.Tray.", PipeNameProvider.CurrentUserTrayTaskName, StringComparison.Ordinal);
        Assert.Equal(PipeNameProvider.CurrentUserPipeName, PipeNameProvider.CurrentUserPipeName);
    }

    [Fact]
    public async Task ClientSendsNewCommandsAndEnforcesMaxResponseSize()
    {
        string pipeName = $"ChargePilot.ClientTest.{Guid.NewGuid():N}";
        var receivedCommands = new List<string>();

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task serverTask = Task.Run(async () =>
        {
            for (int count = 0; count < 4; count++)
            {
                await using var server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(serverCts.Token);

                using var reader = new StreamReader(server, Encoding.UTF8, false, 4096, leaveOpen: true);
                string? line = await reader.ReadLineAsync(serverCts.Token);
                AgentRequest? request = JsonSerializer.Deserialize<AgentRequest>(line!, JsonOptions);
                receivedCommands.Add(request!.Command);

                AgentResponse response = count == 3
                    ? new AgentResponse(true, new string('x', 2048), request.RequestId, null)
                    : new AgentResponse(true, null, request.RequestId, null);
                byte[] responseBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(response, JsonOptions) + "\n");
                await server.WriteAsync(responseBytes, serverCts.Token);
                await server.FlushAsync(serverCts.Token);
            }
        }, serverCts.Token);

        var client = new ChargePilotAgentClient(pipeName, maximumResponseBytes: 1024);

        Assert.True((await client.PingAsync(TimeSpan.FromSeconds(5))).Success);
        Assert.True((await client.ClearFaultAsync(TimeSpan.FromSeconds(5))).Success);
        Assert.True((await client.RefreshStartupHealthAsync(TimeSpan.FromSeconds(5))).Success);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.ExitApplicationAsync(TimeSpan.FromSeconds(5)));

        await serverTask;
        Assert.Equal(
            [AgentIpcCommands.Ping, AgentIpcCommands.ClearFault, AgentIpcCommands.RefreshStartupHealth, AgentIpcCommands.ExitApplication],
            receivedCommands);
    }
}
