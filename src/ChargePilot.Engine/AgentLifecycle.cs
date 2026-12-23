namespace ChargePilot.Engine;

public sealed class AgentLifecycle
{
    private readonly TaskCompletionSource<bool> ready = new(
        TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsReady => ready.Task.IsCompletedSuccessfully;

    public void MarkReady() => ready.TrySetResult(true);

    public void MarkFailed(Exception exception) => ready.TrySetException(exception);

    public Task WaitUntilReadyAsync(CancellationToken cancellationToken = default) =>
        ready.Task.WaitAsync(cancellationToken);
}
