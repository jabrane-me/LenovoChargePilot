using System.Text.Json;
using System.Text.Json.Serialization;
using ChargePilot.Client;
using ChargePilot.Core;

namespace ChargePilot.Engine;

public enum AgentCliCommand
{
    Status,
    Ping,
    Shutdown,
}

public static class AgentCli
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    public static bool IsHostStartupArguments(IReadOnlyList<string> args) =>
        TryGetDataRoot(args, out _)
        && (args.Count == 0
            || string.Equals(args[0].Trim(), "--agent", StringComparison.OrdinalIgnoreCase));

    public static bool IsSupervisorStartupArguments(IReadOnlyList<string> args) =>
        TryGetDataRoot(args, out _)
        && args.Count > 0
        && string.Equals(args[0].Trim(), "--supervise", StringComparison.OrdinalIgnoreCase);

    public static bool TryGetDataRoot(IReadOnlyList<string> args, out string? dataRoot)
    {
        dataRoot = null;
        if (args.Count == 0)
        {
            return true;
        }

        bool isStartupCommand = string.Equals(args[0].Trim(), "--agent", StringComparison.OrdinalIgnoreCase)
            || string.Equals(args[0].Trim(), "--supervise", StringComparison.OrdinalIgnoreCase);
        if (!isStartupCommand)
        {
            return false;
        }

        if (args.Count == 1)
        {
            return true;
        }

        if (args.Count != 3
            || !string.Equals(args[1].Trim(), "--data-root", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(args[2]))
        {
            return false;
        }

        dataRoot = args[2];
        return true;
    }

    public static bool TryParse(IReadOnlyList<string> args, out AgentCliCommand command)
    {
        command = default;
        if (args.Count != 1)
        {
            return false;
        }

        string argument = args[0].Trim().ToLowerInvariant();
        command = argument switch
        {
            "--status" or "status" => AgentCliCommand.Status,
            "--ping" or "ping" => AgentCliCommand.Ping,
            "--shutdown" or "shutdown" => AgentCliCommand.Shutdown,
            _ => default,
        };
        return argument is "--status" or "status" or "--ping" or "ping" or "--shutdown" or "shutdown";
    }

    public static async Task<int> RunAsync(
        AgentCliCommand command,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        try
        {
            AgentResponse response = await new ChargePilotAgentClient().SendAsync(
                new AgentRequest(
                    command switch
                    {
                        AgentCliCommand.Status => AgentIpcCommands.Status,
                        AgentCliCommand.Ping => AgentIpcCommands.Ping,
                        AgentCliCommand.Shutdown => AgentIpcCommands.Shutdown,
                        _ => throw new ArgumentOutOfRangeException(nameof(command)),
                    },
                    "cli-1"),
                timeout,
                cancellationToken);
            Console.Out.WriteLine(JsonSerializer.Serialize(response, JsonOptions));
            Console.Out.Flush();
            return response.Success ? 0 : 1;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("ChargePilot.Agent did not respond before the IPC timeout.");
            Console.Error.Flush();
            return 1;
        }
        catch (IOException exception)
        {
            Console.Error.WriteLine($"ChargePilot.Agent IPC failed: {exception.Message}");
            Console.Error.Flush();
            return 1;
        }
        catch (UnauthorizedAccessException exception)
        {
            Console.Error.WriteLine($"ChargePilot.Agent IPC access was denied: {exception.Message}");
            Console.Error.Flush();
            return 1;
        }
    }
}
