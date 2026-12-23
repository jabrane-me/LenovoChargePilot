using System.IO.Pipes;

namespace ChargePilot.Engine;

internal interface IAgentIpcPipeFactory
{
    int MaxConcurrentClients { get; }

    NamedPipeServerStream Create(string pipeName);
}

internal sealed class CurrentUserAgentIpcPipeFactory : IAgentIpcPipeFactory
{
    public const int DefaultMaxConcurrentClients = 8;

    public int MaxConcurrentClients => DefaultMaxConcurrentClients;

    public NamedPipeServerStream Create(string pipeName)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("ChargePilot Agent IPC requires Windows named pipes.");
        }

        return new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            MaxConcurrentClients,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            inBufferSize: 4096,
            outBufferSize: 4096);
    }
}
