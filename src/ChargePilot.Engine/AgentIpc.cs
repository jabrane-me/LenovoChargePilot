using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChargePilot.Client;
using ChargePilot.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ChargePilot.Engine;

public sealed record AgentIpcOptions(
    string PipeName,
    int MaximumMessageBytes = 64 * 1024,
    TimeSpan? ClientReadTimeout = null,
    TimeSpan? ClientIdleTimeout = null)
{
    public static readonly TimeSpan DefaultClientReadTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultClientIdleTimeout = TimeSpan.FromSeconds(15);

    public static AgentIpcOptions ForCurrentUser { get; } = new(PipeNameProvider.CurrentUserPipeName);

    public TimeSpan EffectiveClientReadTimeout => ClientReadTimeout is { } t && t > TimeSpan.Zero
        ? t
        : DefaultClientReadTimeout;

    public TimeSpan EffectiveClientIdleTimeout => ClientIdleTimeout is { } t && t > TimeSpan.Zero
        ? t
        : DefaultClientIdleTimeout;
}

public sealed class AgentIpcServer : BackgroundService
{
    private static readonly TimeSpan IpcRetryDelay = TimeSpan.FromMilliseconds(250);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private readonly GuardianEngine engine;
    private readonly IChargingModeController backend;
    private readonly IStartupRegistration startupRegistration;
    private readonly JsonSettingsStore settingsStore;
    private readonly AgentLifecycle lifecycle;
    private readonly AgentIpcOptions options;
    private readonly IAgentIpcPipeFactory pipeFactory;
    private readonly IHostApplicationLifetime? hostApplicationLifetime;
    private readonly Func<bool> modernStandbyDetector;
    private readonly ILogger<AgentIpcServer> logger;
    private readonly SemaphoreSlim clientSlots;
    private readonly SemaphoreSlim settingsMutationGate = new(1, 1);
    private readonly ConcurrentDictionary<Task, byte> activeClients = new();

    public AgentIpcServer(
        GuardianEngine engine,
        IChargingModeController backend,
        IStartupRegistration startupRegistration,
        JsonSettingsStore settingsStore,
        AgentLifecycle lifecycle,
        ILogger<AgentIpcServer> logger,
        IHostApplicationLifetime hostApplicationLifetime,
        AgentIpcOptions? options = null,
        ISystemSleepInhibitor? sleepInhibitor = null)
        : this(
            engine,
            backend,
            startupRegistration,
            settingsStore,
            lifecycle,
            logger,
            options,
            new CurrentUserAgentIpcPipeFactory(),
            hostApplicationLifetime,
            () => sleepInhibitor is WindowsSystemSleepInhibitor windowsInhibitor && windowsInhibitor.ModernStandbyDetected)
    {
    }

    internal AgentIpcServer(
        GuardianEngine engine,
        IChargingModeController backend,
        IStartupRegistration startupRegistration,
        JsonSettingsStore settingsStore,
        AgentLifecycle lifecycle,
        ILogger<AgentIpcServer> logger,
        AgentIpcOptions? options,
        IAgentIpcPipeFactory pipeFactory)
        : this(
            engine,
            backend,
            startupRegistration,
            settingsStore,
            lifecycle,
            logger,
            options,
            pipeFactory,
            hostApplicationLifetime: null,
            modernStandbyDetector: null)
    {
    }

    internal AgentIpcServer(
        GuardianEngine engine,
        IChargingModeController backend,
        IStartupRegistration startupRegistration,
        JsonSettingsStore settingsStore,
        AgentLifecycle lifecycle,
        ILogger<AgentIpcServer> logger,
        AgentIpcOptions? options,
        IAgentIpcPipeFactory pipeFactory,
        IHostApplicationLifetime? hostApplicationLifetime,
        Func<bool>? modernStandbyDetector = null)
    {
        this.engine = engine;
        this.backend = backend;
        this.startupRegistration = startupRegistration;
        this.settingsStore = settingsStore;
        this.lifecycle = lifecycle;
        this.logger = logger;
        this.options = options ?? AgentIpcOptions.ForCurrentUser;
        this.pipeFactory = pipeFactory;
        this.hostApplicationLifetime = hostApplicationLifetime;
        this.modernStandbyDetector = modernStandbyDetector ?? (static () => false);
        if (this.options.MaximumMessageBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options));
        }

        int maxClients = Math.Max(1, pipeFactory.MaxConcurrentClients);
        clientSlots = new SemaphoreSlim(maxClients, maxClients);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await lifecycle.WaitUntilReadyAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await clientSlots.WaitAsync(stoppingToken);
                NamedPipeServerStream? pipe = null;
                bool handedOff = false;
                try
                {
                    pipe = pipeFactory.Create(options.PipeName);
                    await pipe.WaitForConnectionAsync(stoppingToken);

                    NamedPipeServerStream connectedPipe = pipe;
                    handedOff = true;
                    Task clientTask = Task.Run(
                        () => ServeClientSlotAsync(connectedPipe, stoppingToken),
                        CancellationToken.None);
                    activeClients[clientTask] = 0;
                    _ = clientTask.ContinueWith(
                        completed => activeClients.TryRemove(completed, out _),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (IOException exception)
                {
                    logger.LogWarning(exception, "Agent IPC client disconnected while accepting connection.");
                    await Task.Delay(IpcRetryDelay, stoppingToken);
                }
                catch (UnauthorizedAccessException exception)
                {
                    // A transient ACL or named-pipe handle failure must not take
                    // down the Agent. Retry at a bounded cadence; the Guardian
                    // safety loop remains independent of the presentation client.
                    logger.LogWarning(exception, "Agent IPC could not create or serve the current-user pipe.");
                    await Task.Delay(IpcRetryDelay, stoppingToken);
                }
                finally
                {
                    if (!handedOff)
                    {
                        if (pipe is not null)
                        {
                            await pipe.DisposeAsync();
                        }

                        clientSlots.Release();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal host stop.
        }
        finally
        {
            Task[] remaining = activeClients.Keys.ToArray();
            if (remaining.Length > 0)
            {
                try
                {
                    await Task.WhenAll(remaining).WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch
                {
                    // Best-effort client drain during shutdown.
                }
            }
        }
    }

    private async Task ServeClientSlotAsync(NamedPipeServerStream pipe, CancellationToken stoppingToken)
    {
        try
        {
            await using (pipe)
            {
                await ServeConnectedClientAsync(pipe, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected during Agent shutdown.
        }
        catch (TimeoutException exception)
        {
            logger.LogWarning(exception, "Agent IPC client timed out and was disconnected.");
        }
        catch (IOException exception)
        {
            logger.LogDebug(exception, "Agent IPC client disconnected.");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Unhandled error while serving an Agent IPC client.");
        }
        finally
        {
            clientSlots.Release();
        }
    }

    private async Task ServeConnectedClientAsync(NamedPipeServerStream pipe, CancellationToken stoppingToken)
    {
        var lineReader = new BufferedPipeLineReader(
            pipe,
            options.MaximumMessageBytes,
            options.EffectiveClientReadTimeout,
            options.EffectiveClientIdleTimeout);

        while (pipe.IsConnected && !stoppingToken.IsCancellationRequested)
        {
            BoundedLine line = await lineReader.ReadLineAsync(stoppingToken);
            if (line.Value is null)
            {
                return;
            }

            HandledRequest handled;
            try
            {
                handled = line.TooLong
                    ? new(Failure(null, "IPC request exceeded the maximum message size."), PostResponseAction.None)
                    : await HandleRequestAsync(line.Value, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Agent IPC request handling failed without stopping the Agent.");
                handled = new(Failure(null, "The Agent could not complete the IPC request."), PostResponseAction.None);
            }

            bool responseWritten = false;
            try
            {
                await WriteResponseAsync(pipe, handled.Response, stoppingToken);
                responseWritten = true;
            }
            finally
            {
                // Finish an accepted exit even if the tray disconnects while
                // the acknowledgment is being delivered.
                if (handled.PostAction == PostResponseAction.ExitApplication)
                {
                    hostApplicationLifetime?.StopApplication();
                }

                // Never leave SafeSleepPrepared latched if the IPC response
                // could not be delivered to the client.
                if (handled.PostAction == PostResponseAction.RequestPreparedSleep && !responseWritten)
                {
                    await engine.CancelPreparedSleepAsync(CancellationToken.None);
                }
            }

            switch (handled.PostAction)
            {
                case PostResponseAction.ExitApplication:
                    return;

                case PostResponseAction.RequestPreparedSleep:
                    // Run blocking OS SetSuspendState off the IPC loop so other
                    // clients and future ticks are never stalled across sleep.
                    _ = Task.Run(() => ExecutePreparedSleepAsync(stoppingToken), CancellationToken.None);
                    return;

                case PostResponseAction.Shutdown:
                    try
                    {
                        AgentShutdownRequest.Mark();
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning(exception, "Could not persist the intentional Agent shutdown marker.");
                    }

                    hostApplicationLifetime?.StopApplication();
                    return;
            }
        }
    }

    private async Task WriteResponseAsync(
        Stream pipe,
        AgentResponse response,
        CancellationToken stoppingToken)
    {
        string json = JsonSerializer.Serialize(response, JsonOptions) + "\n";
        byte[] bytes = Utf8NoBom.GetBytes(json);
        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        writeCts.CancelAfter(options.EffectiveClientReadTimeout);
        await pipe.WriteAsync(bytes.AsMemory(), writeCts.Token);
        await pipe.FlushAsync(writeCts.Token);
    }

    private async Task ExecutePreparedSleepAsync(CancellationToken stoppingToken)
    {
        try
        {
            bool requested = await engine.RequestPreparedSleepAsync(stoppingToken);
            if (!requested)
            {
                logger.LogWarning("Sleep safely was prepared, but Windows did not accept the normal sleep request.");
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or OperationCanceledException)
        {
            logger.LogWarning(exception, "Sleep safely could not request normal Windows sleep after the IPC response.");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Unexpected failure while requesting prepared Windows sleep.");
        }
    }

    private async Task<HandledRequest> HandleRequestAsync(string line, CancellationToken cancellationToken)
    {
        if (Utf8NoBom.GetByteCount(line) > options.MaximumMessageBytes)
        {
            return new(Failure(null, "IPC request exceeded the maximum message size."), PostResponseAction.None);
        }

        AgentRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<AgentRequest>(line, JsonOptions);
        }
        catch (JsonException exception)
        {
            return new(Failure(null, $"Invalid IPC JSON: {exception.Message}"), PostResponseAction.None);
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Command))
        {
            return new(Failure(request?.RequestId, "IPC command is required."), PostResponseAction.None);
        }

        try
        {
            return request.Command.Trim().ToLowerInvariant() switch
            {
                AgentIpcCommands.Ping
                    or AgentIpcCommands.Status
                    or AgentIpcCommands.GetStatus => new(await SuccessAsync(request.RequestId, cancellationToken), PostResponseAction.None),
                AgentIpcCommands.SetGuardian => new(await SetGuardianAsync(request, cancellationToken), PostResponseAction.None),
                AgentIpcCommands.ApplySettings => new(await ApplySettingsAsync(request, cancellationToken), PostResponseAction.None),
                AgentIpcCommands.SetStartup => new(await SetStartupAsync(request, cancellationToken), PostResponseAction.None),
                AgentIpcCommands.SleepSafely => await PrepareSafeSleepAsync(request, cancellationToken),
                AgentIpcCommands.ClearFault => new(await ClearFaultAsync(request, cancellationToken), PostResponseAction.None),
                AgentIpcCommands.RefreshStartupHealth => new(await RefreshStartupHealthAsync(request, cancellationToken), PostResponseAction.None),
                AgentIpcCommands.Shutdown => new(new AgentResponse(true, null, request.RequestId, null), PostResponseAction.Shutdown),
                AgentIpcCommands.ExitApplication => await ExitApplicationAsync(request, cancellationToken),
                _ => new(Failure(request.RequestId, $"Unknown IPC command: {request.Command}"), PostResponseAction.None),
            };
        }
        catch (InvalidGuardianSettingsException exception)
        {
            return new(Failure(request.RequestId, exception.Message), PostResponseAction.None);
        }
        catch (InvalidOperationException exception)
        {
            return new(Failure(request.RequestId, exception.Message), PostResponseAction.None);
        }
    }

    private async Task<AgentResponse> SetGuardianAsync(AgentRequest request, CancellationToken cancellationToken)
    {
        if (request.GuardianEnabled is not bool enabled)
        {
            return Failure(request.RequestId, "set-guardian requires guardianEnabled.");
        }

        await PersistAndApplySettingsAsync(
            current => current with { GuardianEnabled = enabled },
            enabled ? "Guardian enabled by user" : "Guardian disabled by user",
            cancellationToken);
        return await SuccessAsync(request.RequestId, cancellationToken);
    }

    private async Task<AgentResponse> ApplySettingsAsync(AgentRequest request, CancellationToken cancellationToken)
    {
        if (request.Settings is null)
        {
            return Failure(request.RequestId, "apply-settings requires settings.");
        }

        await PersistAndApplySettingsAsync(
            _ => request.Settings,
            "settings changed",
            cancellationToken);
        return await SuccessAsync(request.RequestId, cancellationToken);
    }

    private async Task<AgentResponse> SetStartupAsync(AgentRequest request, CancellationToken cancellationToken)
    {
        if (request.StartWithWindows is not bool enabled)
        {
            return Failure(request.RequestId, "set-startup requires startWithWindows.");
        }

        GuardianSettings current = engine.Settings;
        StartupOperationResult result = await startupRegistration.SetEnabledAsync(
            enabled,
            new StartupRegistrationOptions(
                TimeSpan.FromMilliseconds(current.StartupInitializationDelayMilliseconds),
                TimeSpan.FromSeconds(current.AgentRestartDelaySeconds),
                current.AgentMaximumRestartAttempts),
            cancellationToken);
        if (!result.Succeeded)
        {
            return Failure(request.RequestId, result.Error ?? result.Health.Detail);
        }

        await PersistAndApplySettingsAsync(
            latest => latest with { StartWithWindows = enabled },
            "startup setting changed",
            cancellationToken);
        return await SuccessAsync(request.RequestId, cancellationToken);
    }

    private async Task PersistAndApplySettingsAsync(
        Func<GuardianSettings, GuardianSettings> transform,
        string reason,
        CancellationToken cancellationToken)
    {
        await settingsMutationGate.WaitAsync(cancellationToken);
        try
        {
            GuardianEngineSnapshot before = engine.GetSnapshot();
            GuardianSettings updated = transform(before.Settings);
            SettingsValidationResult validation = updated.Validate();
            if (!validation.IsValid)
            {
                throw new InvalidGuardianSettingsException(validation);
            }

            int previousRevision = before.RuntimeState.SettingsRevision;
            int expectedRevision = previousRevision + 1;

            // Persist settings.json FIRST so a disk write failure never leaves
            // in-memory GuardianEngine settings diverged from persisted disk state.
            await settingsStore.SaveAsync(updated, expectedRevision, cancellationToken);
            try
            {
                GuardianTickResult applied = await engine.ApplySettingsAsync(updated, reason, cancellationToken);
                if (applied.RuntimeState.SettingsRevision != expectedRevision)
                {
                    await settingsStore.SaveAsync(
                        engine.Settings,
                        applied.RuntimeState.SettingsRevision,
                        cancellationToken);
                }
            }
            catch
            {
                try
                {
                    await settingsStore.SaveAsync(before.Settings, previousRevision, CancellationToken.None);
                }
                catch
                {
                    // Best-effort rollback; surface the primary engine rejection.
                }

                throw;
            }
        }
        finally
        {
            settingsMutationGate.Release();
        }
    }

    private async Task<HandledRequest> PrepareSafeSleepAsync(
        AgentRequest request,
        CancellationToken cancellationToken)
    {
        SafeSleepPreparationResult result = await engine.PrepareSafeSleepAsync(cancellationToken);
        if (!result.Prepared)
        {
            return new(Failure(request.RequestId, result.Summary), PostResponseAction.None);
        }

        AgentResponse response = await SuccessAsync(request.RequestId, cancellationToken);
        return new(response, PostResponseAction.RequestPreparedSleep);
    }

    private async Task<AgentResponse> ClearFaultAsync(
        AgentRequest request,
        CancellationToken cancellationToken)
    {
        _ = await engine.ClearFaultAsync(cancellationToken);
        return await SuccessAsync(request.RequestId, cancellationToken);
    }

    private async Task<AgentResponse> RefreshStartupHealthAsync(
        AgentRequest request,
        CancellationToken cancellationToken)
    {
        if (startupRegistration is ICachedStartupRegistration cached)
        {
            cached.InvalidateCache();
        }

        return await SuccessAsync(request.RequestId, cancellationToken);
    }

    private async Task<HandledRequest> ExitApplicationAsync(
        AgentRequest request,
        CancellationToken cancellationToken)
    {
        if (!await engine.PrepareExitAsync(cancellationToken))
        {
            return new(
                Failure(request.RequestId, "Conservation could not be verified. ChargePilot has not exited."),
                PostResponseAction.None);
        }

        AgentShutdownRequest.Mark();
        return new(
            new AgentResponse(true, null, request.RequestId, null),
            PostResponseAction.ExitApplication);
    }

    private async Task<AgentResponse> SuccessAsync(string? requestId, CancellationToken cancellationToken)
    {
        GuardianEngineSnapshot snapshot = engine.GetSnapshot();
        GuardianRuntimeState state = snapshot.RuntimeState;
        GuardianSettings activeSettings = snapshot.Settings;
        StartupHealth startupHealth = await startupRegistration.GetHealthAsync(
            activeSettings.StartWithWindows,
            cancellationToken);
        ChargingCapabilities capabilities = await backend.GetCapabilitiesAsync(cancellationToken);

        var status = new AgentStatusSnapshot(
            ProtocolVersion: "1",
            AgentProcessSessionIdentifier: state.EngineProcessSessionIdentifier,
            SettingsRevision: state.SettingsRevision,
            CurrentSessionIdentifier: state.CurrentSessionIdentifier,
            GuardianState: state.State,
            GuardianEnabled: activeSettings.GuardianEnabled,
            ProtectionReduced: state.ProtectionReduced,
            RequestedBoostMode: state.RequestedBoostMode,
            LastVerifiedMode: state.LastVerifiedLenovoMode,
            LastVerifiedRawMode: state.LastVerifiedRawMode,
            BatteryPercentage: state.LastBatteryPercentage,
            AcState: state.LastAcState,
            ChargingState: state.LastChargingState,
            TargetPercentage: state.ActiveTargetPercentage,
            SecureTrigger: state.SecureTrigger,
            ResumeTrigger: state.ResumeTrigger,
            TargetHoldActive: state.TargetHoldActive,
            LastCompletedTarget: state.LastCompletedTarget,
            ResumeBelowPercentage: state.ResumeBelowPercentage,
            CompletedAtPercentage: state.CompletedAtPercentage,
            CompletedAtUtc: state.CompletedAtUtc,
            HoldReason: state.HoldReason,
            LastSuccessfulConservationRestorationUtc: state.LastSuccessfulConservationRestorationUtc,
            HeartbeatTimestampUtc: state.HeartbeatTimestampUtc,
            UpdatedTimestampUtc: state.UpdatedTimestampUtc,
            BackendAvailable: backend.IsAvailable(),
            Backend: backend.Backend,
            StartupHealth: startupHealth,
            BackendCapabilities: capabilities,
            RuntimeJournalWarning: engine.RuntimeJournalWarning,
            Settings: activeSettings,
            SleepInhibitionActive: snapshot.SleepInhibitionActive,
            SleepInhibitionError: snapshot.SleepInhibitionError,
            Telemetry: snapshot.LastTelemetry,
            SettingsWarning: settingsStore.LastLoadWarning,
            ChargePlateauDetected: snapshot.ChargePlateauDetected,
            ChargePlateauDetail: snapshot.ChargePlateauDetail,
            HighChargeDangerActive: snapshot.HighChargeDangerActive,
            ModernStandbyDetected: modernStandbyDetector(),
            CanClearFault: snapshot.CanClearFault,
            RecentActivity: snapshot.RecentActivity);
        return new AgentResponse(true, null, requestId, status);
    }

    private static AgentResponse Failure(string? requestId, string error) => new(false, error, requestId, null);

    private static JsonSerializerOptions CreateJsonOptions() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private enum PostResponseAction
    {
        None,
        ExitApplication,
        RequestPreparedSleep,
        Shutdown,
    }

    private readonly record struct HandledRequest(AgentResponse Response, PostResponseAction PostAction);

    private readonly record struct BoundedLine(string? Value, bool TooLong);

    /// <summary>
    /// Connection-scoped buffered UTF-8 newline reader that preserves unconsumed
    /// pipelined bytes across sequential requests on the same pipe connection
    /// while enforcing both idle and per-request read timeouts.
    /// </summary>
    private sealed class BufferedPipeLineReader
    {
        private readonly Stream stream;
        private readonly int maximumMessageBytes;
        private readonly TimeSpan readTimeout;
        private readonly TimeSpan idleTimeout;
        private readonly byte[] buffer = new byte[4096];
        private int offset;
        private int count;

        public BufferedPipeLineReader(
            Stream stream,
            int maximumMessageBytes,
            TimeSpan readTimeout,
            TimeSpan idleTimeout)
        {
            this.stream = stream;
            this.maximumMessageBytes = maximumMessageBytes;
            this.readTimeout = readTimeout;
            this.idleTimeout = idleTimeout;
        }

        public async Task<BoundedLine> ReadLineAsync(CancellationToken stoppingToken)
        {
            using var lineBytes = new MemoryStream(capacity: 256);
            bool sawAnyByte = false;
            bool tooLong = false;
            long totalBytesSeen = 0;

            while (true)
            {
                if (count > 0)
                {
                    int newlineIndex = Array.IndexOf(buffer, (byte)'\n', offset, count);
                    int segmentLength = newlineIndex >= 0 ? newlineIndex - offset : count;
                    if (segmentLength > 0)
                    {
                        sawAnyByte = true;
                        totalBytesSeen += segmentLength;
                        if (totalBytesSeen > maximumMessageBytes)
                        {
                            tooLong = true;
                            lineBytes.SetLength(0);
                        }
                        else if (!tooLong)
                        {
                            lineBytes.Write(buffer, offset, segmentLength);
                        }
                    }

                    if (newlineIndex >= 0)
                    {
                        sawAnyByte = true;
                        int consumed = (newlineIndex - offset) + 1;
                        offset += consumed;
                        count -= consumed;
                        return new BoundedLine(DecodeLine(lineBytes), tooLong);
                    }

                    offset = 0;
                    count = 0;
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeoutCts.CancelAfter(sawAnyByte ? readTimeout : idleTimeout);

                int read;
                try
                {
                    read = await stream.ReadAsync(buffer.AsMemory(), timeoutCts.Token);
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    if (!sawAnyByte)
                    {
                        // Idle connection with no pending request: close cleanly.
                        return new BoundedLine(null, false);
                    }

                    throw new TimeoutException(
                        $"IPC client stalled mid-request for more than {readTimeout.TotalSeconds:0.#} second(s).");
                }

                if (read == 0)
                {
                    return sawAnyByte
                        ? new BoundedLine(DecodeLine(lineBytes), tooLong)
                        : new BoundedLine(null, false);
                }

                offset = 0;
                count = read;
            }
        }

        private static string DecodeLine(MemoryStream lineBytes)
        {
            ReadOnlySpan<byte> span = lineBytes.GetBuffer().AsSpan(0, (int)lineBytes.Length);
            if (span.Length > 0 && span[^1] == (byte)'\r')
            {
                span = span[..^1];
            }

            return Utf8NoBom.GetString(span);
        }
    }
}
