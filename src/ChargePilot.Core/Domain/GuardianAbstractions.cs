using System.Diagnostics;

namespace ChargePilot.Core;

public interface IBatteryTelemetrySource
{
    ValueTask<BatteryTelemetry> ReadAsync(CancellationToken cancellationToken = default);
}

public interface IGuardianRuntimeStore
{
    ValueTask<GuardianRuntimeState?> LoadAsync(CancellationToken cancellationToken = default);

    ValueTask SaveAsync(GuardianRuntimeState state, CancellationToken cancellationToken = default);
}

public interface IClock
{
    DateTimeOffset UtcNow { get; }

    Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default);

    long GetTimestamp() => UtcNow.UtcTicks;

    TimeSpan GetElapsedTime(long startingTimestamp)
    {
        long elapsedTicks = GetTimestamp() - startingTimestamp;
        return elapsedTicks <= 0 ? TimeSpan.Zero : TimeSpan.FromTicks(elapsedTicks);
    }
}

public interface IGuardianEventSink
{
    ValueTask OnTransitionAsync(
        GuardianTransition transition,
        CancellationToken cancellationToken = default);

    ValueTask OnModeOperationAsync(
        ModeOperationRecord operation,
        CancellationToken cancellationToken = default);
}

public sealed record SleepInhibitionResult(
    bool Succeeded,
    bool Active,
    string Backend,
    string? Error = null);

/// <summary>
/// Temporarily asks the operating system to suppress automatic idle sleep.
/// Implementations must not change persistent power-plan or sleep settings.
/// </summary>
public interface ISystemSleepInhibitor : IAsyncDisposable
{
    string Backend { get; }

    bool IsActive { get; }

    string? LastError { get; }

    ValueTask<SleepInhibitionResult> SetActiveAsync(
        bool active,
        string reason,
        CancellationToken cancellationToken = default);
}

public sealed class UnavailableSystemSleepInhibitor : ISystemSleepInhibitor
{
    private readonly string error;
    private string? lastError;

    public UnavailableSystemSleepInhibitor(string error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        this.error = error;
    }

    public string Backend => "unavailable-system-sleep-inhibitor";

    public bool IsActive => false;

    public string? LastError => lastError;

    public ValueTask<SleepInhibitionResult> SetActiveAsync(
        bool active,
        string reason,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lastError = active ? error : null;
        return ValueTask.FromResult(active
            ? new SleepInhibitionResult(false, false, Backend, error)
            : new SleepInhibitionResult(true, false, Backend));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed record SafeSleepPreparationResult(
    bool Eligible,
    bool ConservationVerified,
    bool Prepared,
    string Summary,
    GuardianRuntimeState RuntimeState);

public sealed record SuspendPreparationResult(
    bool ActionRequired,
    bool ConservationVerified,
    string Summary,
    GuardianRuntimeState RuntimeState);

/// <summary>
/// Requests the current user's normal Windows sleep transition. The Agent
/// invokes this only after the Guardian has directly verified Conservation.
/// Implementations must not force hibernation, shutdown, or a critical sleep.
/// </summary>
public interface ISystemSleepController
{
    string Backend { get; }

    ValueTask<bool> RequestSleepAsync(CancellationToken cancellationToken = default);
}

public sealed class UnavailableSystemSleepController : ISystemSleepController
{
    public UnavailableSystemSleepController(string backend = "unavailable-system-sleep-controller")
    {
        Backend = backend;
    }

    public string Backend { get; }

    public ValueTask<bool> RequestSleepAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(false);
    }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default) =>
        Task.Delay(delay, cancellationToken);

    public long GetTimestamp() => Stopwatch.GetTimestamp();

    public TimeSpan GetElapsedTime(long startingTimestamp) =>
        Stopwatch.GetElapsedTime(startingTimestamp);
}

public sealed class NullGuardianEventSink : IGuardianEventSink
{
    public ValueTask OnTransitionAsync(
        GuardianTransition transition,
        CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask OnModeOperationAsync(
        ModeOperationRecord operation,
        CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}
