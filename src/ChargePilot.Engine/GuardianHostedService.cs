using ChargePilot.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ChargePilot.Engine;

public sealed class GuardianHostedService : BackgroundService
{
    private readonly GuardianEngine engine;
    private readonly AgentLifecycle lifecycle;
    private readonly PowerStatusChangeMonitor powerStatusChangeMonitor;
    private readonly ILogger<GuardianHostedService> logger;
    private readonly Func<TimeSpan, CancellationToken, Task> delayAsync;

    public GuardianHostedService(
        GuardianEngine engine,
        AgentLifecycle lifecycle,
        PowerStatusChangeMonitor powerStatusChangeMonitor,
        ILogger<GuardianHostedService> logger)
        : this(engine, lifecycle, powerStatusChangeMonitor, logger, Task.Delay)
    {
    }

    internal GuardianHostedService(
        GuardianEngine engine,
        AgentLifecycle lifecycle,
        PowerStatusChangeMonitor powerStatusChangeMonitor,
        ILogger<GuardianHostedService> logger,
        Func<TimeSpan, CancellationToken, Task> delayAsync)
    {
        this.engine = engine;
        this.lifecycle = lifecycle;
        this.powerStatusChangeMonitor = powerStatusChangeMonitor;
        this.logger = logger;
        this.delayAsync = delayAsync ?? throw new ArgumentNullException(nameof(delayAsync));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            GuardianTickResult result = await engine.InitializeAsync(stoppingToken);
            lifecycle.MarkReady();
            LogResult(result);

            while (!stoppingToken.IsCancellationRequested)
            {
                TimeSpan nextPoll = GetNextPollInterval();
                using var iterationCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                Task scheduledPoll = delayAsync(nextPoll, iterationCts.Token);
                Task powerStatusChange = powerStatusChangeMonitor.WaitAsync(iterationCts.Token).AsTask();
                Task completed = await Task.WhenAny(scheduledPoll, powerStatusChange);

                // Cancel the losing waiter immediately so WaitToReadAsync never
                // leaks zombie waiters or steals future power-change signals.
                iterationCts.Cancel();
                Task losing = completed == scheduledPoll ? powerStatusChange : scheduledPoll;
                try
                {
                    await losing;
                }
                catch (OperationCanceledException)
                {
                    // Expected cancellation of the losing task.
                }

                if (stoppingToken.IsCancellationRequested)
                {
                    break;
                }

                // Observe any exception on the winning task.
                await completed;

                string reason = completed == powerStatusChange
                    ? "power status changed"
                    : "scheduled poll";
                result = await engine.TickAsync(reason, stoppingToken);
                LogResult(result);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown cancels the poll loop before the bounded shutdown
            // restoration in StopAsync runs.
        }
        catch (Exception exception)
        {
            lifecycle.MarkFailed(exception);
            throw;
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // Stop the poll loop first. Otherwise a scheduled tick can overlap the
        // shutdown Conservation request and issue a new protection-reducing
        // decision after restoration has completed.
        await base.StopAsync(cancellationToken);
        if (engine.IsInitialized)
        {
            using var shutdownTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            shutdownTimeout.CancelAfter(TimeSpan.FromMilliseconds(
                engine.Settings.ShutdownRestoreTimeoutMilliseconds));
            await engine.ShutdownAsync(shutdownTimeout.Token);
        }
    }

    internal TimeSpan GetNextPollInterval() => engine.RecommendedPollInterval();

    private void LogResult(GuardianTickResult result)
    {
        logger.LogInformation(
            "Guardian state {State}: {Summary}; transitions={TransitionCount}, modeOperations={ModeOperationCount}",
            result.RuntimeState.State,
            result.Summary,
            result.Transitions.Count,
            result.ModeOperations.Count);
    }
}
