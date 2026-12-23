using System.IO.Pipes;
using System.Runtime.Versioning;
using ChargePilot.Engine;

namespace ChargePilot.Engine.Tests;

internal sealed class WorldPipeFactory : IAgentIpcPipeFactory
{
    public WorldPipeFactory(int maxConcurrentClients = CurrentUserAgentIpcPipeFactory.DefaultMaxConcurrentClients)
    {
        MaxConcurrentClients = Math.Max(1, maxConcurrentClients);
    }

    public int MaxConcurrentClients { get; }

    [SupportedOSPlatform("windows")]
    public NamedPipeServerStream Create(string pipeName)
    {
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
