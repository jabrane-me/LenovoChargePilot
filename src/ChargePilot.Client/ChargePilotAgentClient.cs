using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChargePilot.Core;

namespace ChargePilot.Client;

/// <summary>
/// The desktop client transport. It knows only the bounded Agent IPC contract;
/// it has no reference to the native backend or Guardian policy.
/// </summary>
public sealed class ChargePilotAgentClient
{
    public const int DefaultMaximumResponseBytes = 256 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string pipeName;
    private readonly int maximumResponseBytes;

    public ChargePilotAgentClient(
        string? pipeName = null,
        int maximumResponseBytes = DefaultMaximumResponseBytes)
    {
        if (maximumResponseBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumResponseBytes));
        }

        this.pipeName = string.IsNullOrWhiteSpace(pipeName)
            ? PipeNameProvider.CurrentUserPipeName
            : pipeName;
        this.maximumResponseBytes = maximumResponseBytes;
    }

    public string PipeName => pipeName;

    public Task<AgentResponse> PingAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        SendAsync(new AgentRequest(AgentIpcCommands.Ping, RequestId()), timeout, cancellationToken);

    public Task<AgentResponse> GetStatusAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        SendAsync(new AgentRequest(AgentIpcCommands.Status, RequestId()), timeout, cancellationToken);

    public Task<AgentResponse> SetGuardianAsync(
        bool enabled,
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        SendAsync(
            new AgentRequest(AgentIpcCommands.SetGuardian, RequestId(), GuardianEnabled: enabled),
            timeout,
            cancellationToken);

    public Task<AgentResponse> ApplySettingsAsync(
        GuardianSettings settings,
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        SendAsync(
            new AgentRequest(AgentIpcCommands.ApplySettings, RequestId(), Settings: settings),
            timeout,
            cancellationToken);

    public Task<AgentResponse> SetStartupAsync(
        bool enabled,
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        SendAsync(
            new AgentRequest(AgentIpcCommands.SetStartup, RequestId(), StartWithWindows: enabled),
            timeout,
            cancellationToken);

    public Task<AgentResponse> SleepSafelyAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        RequestSafeSleepAsync(timeout, cancellationToken);

    public Task<AgentResponse> RequestSafeSleepAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        SendAsync(new AgentRequest(AgentIpcCommands.SleepSafely, RequestId()), timeout, cancellationToken);

    public Task<AgentResponse> ShutdownAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        SendAsync(new AgentRequest(AgentIpcCommands.Shutdown, RequestId()), timeout, cancellationToken);

    public Task<AgentResponse> ExitApplicationAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        SendAsync(new AgentRequest(AgentIpcCommands.ExitApplication, RequestId()), timeout, cancellationToken);

    public Task<AgentResponse> ClearFaultAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        SendAsync(new AgentRequest(AgentIpcCommands.ClearFault, RequestId()), timeout, cancellationToken);

    public Task<AgentResponse> RefreshStartupHealthAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        SendAsync(new AgentRequest(AgentIpcCommands.RefreshStartupHealth, RequestId()), timeout, cancellationToken);

    public async Task<AgentResponse> SendAsync(
        AgentRequest request,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        PipeOptions pipeOptions = PipeOptions.Asynchronous;
        if (OperatingSystem.IsWindows())
        {
            pipeOptions |= PipeOptions.CurrentUserOnly;
        }

        await using var pipe = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            pipeOptions);
        await pipe.ConnectAsync(timeoutSource.Token).ConfigureAwait(false);

        string payload = JsonSerializer.Serialize(request, JsonOptions) + "\n";
        byte[] payloadBytes = Utf8NoBom.GetBytes(payload);
        await pipe.WriteAsync(payloadBytes.AsMemory(), timeoutSource.Token).ConfigureAwait(false);
        await pipe.FlushAsync(timeoutSource.Token).ConfigureAwait(false);

        string? responseLine = await ReadBoundedLineAsync(pipe, timeoutSource.Token).ConfigureAwait(false);
        if (responseLine is null)
        {
            throw new IOException("The Agent closed the IPC connection without a response.");
        }

        return JsonSerializer.Deserialize<AgentResponse>(responseLine, JsonOptions)
            ?? throw new InvalidDataException("The Agent returned an empty IPC response.");
    }

    private async Task<string?> ReadBoundedLineAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        using var memory = new MemoryStream(capacity: 4096);
        byte[] buffer = new byte[4096];
        bool sawAnyByte = false;

        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                if (!sawAnyByte)
                {
                    return null;
                }

                return DecodeLine(memory);
            }

            sawAnyByte = true;
            int newlineIndex = Array.IndexOf(buffer, (byte)'\n', 0, read);
            int bytesToAppend = newlineIndex >= 0 ? newlineIndex : read;
            if (memory.Length + bytesToAppend > maximumResponseBytes)
            {
                throw new InvalidDataException(
                    $"The Agent IPC response exceeded the maximum size of {maximumResponseBytes} bytes.");
            }

            if (bytesToAppend > 0)
            {
                memory.Write(buffer, 0, bytesToAppend);
            }

            if (newlineIndex >= 0)
            {
                return DecodeLine(memory);
            }
        }
    }

    private static string DecodeLine(MemoryStream memory)
    {
        ReadOnlySpan<byte> span = memory.GetBuffer().AsSpan(0, (int)memory.Length);
        if (span.Length > 0 && span[^1] == (byte)'\r')
        {
            span = span[..^1];
        }

        return Utf8NoBom.GetString(span);
    }

    private static string RequestId() => $"ui-{Guid.NewGuid():N}";
}

public static class PipeNameProvider
{
    private static readonly Lazy<string> CachedUserToken = new(ResolveUserToken);

    public static string CurrentUserPipeName =>
        $"ChargePilot.Agent.v1.{CachedUserToken.Value}";

    public static string CurrentUserMutexName =>
        $"Local\\ChargePilot.Agent.v1.{CachedUserToken.Value}";

    public static string CurrentUserSupervisorMutexName =>
        $"Local\\ChargePilot.Agent.Supervisor.v1.{CachedUserToken.Value}";

    public static string CurrentUserTaskName =>
        $"ChargePilot.Agent.{CachedUserToken.Value}";

    public static string CurrentUserTrayTaskName =>
        $"ChargePilot.Tray.{CachedUserToken.Value}";

    private static string ResolveUserToken()
    {
        string identity = Environment.UserName;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using WindowsIdentity current = WindowsIdentity.GetCurrent();
                identity = current.User?.Value ?? identity;
            }
            catch (InvalidOperationException)
            {
                // Username fallback still scopes the pipe to the current user.
            }
            catch (PlatformNotSupportedException)
            {
                // Username fallback supports non-Windows client tests.
            }
        }

        string token = new(identity.Where(char.IsLetterOrDigit).ToArray());
        return string.IsNullOrWhiteSpace(token) ? "current-user" : token;
    }
}
