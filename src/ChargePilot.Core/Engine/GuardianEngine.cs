namespace ChargePilot.Core;

/// <summary>
/// Explicit, persistence-aware Guardian state machine. Hardware access is
/// injected through IChargingModeController; no policy lives in the backend.
/// </summary>
public sealed class GuardianEngine : IAsyncDisposable
{
    private const int MaximumRecentActivityEntries = 25;
    private static readonly TimeSpan SafeSleepPreparationTtl = TimeSpan.FromSeconds(30);

    private readonly IChargingModeController modeController;
    private readonly IBatteryTelemetrySource telemetrySource;
    private readonly IGuardianRuntimeStore runtimeStore;
    private readonly IClock clock;
    private readonly IGuardianEventSink eventSink;
    private readonly ISystemSleepInhibitor sleepInhibitor;
    private readonly ISystemSleepController sleepController;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly string processSessionIdentifier;
    private readonly List<GuardianTransition> transitions = [];
    private readonly List<ModeOperationRecord> modeOperations = [];
    private readonly Queue<GuardianActivityEntry> recentActivity = new();

    private GuardianSettings settings;
    private GuardianRuntimeState runtimeState;
    private GuardianRuntimeState? lastPersistedRuntimeState;
    private long lastPersistedTimestamp;
    private bool hasPersistedTimestamp;
    private BatteryTelemetry? lastTelemetry;
    private string? sleepInhibitionError;
    private GuardianEngineSnapshot publishedSnapshot;

    private bool initialized;
    private bool startupBaselinePending;
    private bool shutdownStarted;
    private bool exitPrepared;
    private bool safeSleepPrepared;
    private long safeSleepPreparedTimestamp;
    private bool disposed;

    private bool hasObservedValidTelemetry;
    private bool telemetryUnknownGraceActive;
    private long telemetryUnknownStartTimestamp;

    private int? plateauBaselinePercentage;
    private long plateauBaselineTimestamp;
    private bool chargePlateauDetected;
    private string? chargePlateauDetail;
    private bool highChargeDangerActive;

    public GuardianEngine(
        GuardianSettings settings,
        IChargingModeController modeController,
        IBatteryTelemetrySource telemetrySource,
        IGuardianRuntimeStore runtimeStore,
        IClock? clock = null,
        IGuardianEventSink? eventSink = null,
        string? processSessionIdentifier = null,
        ISystemSleepInhibitor? sleepInhibitor = null,
        ISystemSleepController? sleepController = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(modeController);
        ArgumentNullException.ThrowIfNull(telemetrySource);
        ArgumentNullException.ThrowIfNull(runtimeStore);
        SettingsValidationResult validation = settings.Validate();
        if (!validation.IsValid)
        {
            throw new InvalidGuardianSettingsException(validation);
        }

        this.settings = settings;
        this.modeController = modeController;
        this.telemetrySource = telemetrySource;
        this.runtimeStore = runtimeStore;
        this.clock = clock ?? new SystemClock();
        this.eventSink = eventSink ?? new NullGuardianEventSink();
        this.sleepInhibitor = sleepInhibitor ?? new UnavailableSystemSleepInhibitor(
            "No system sleep inhibitor was configured for this Guardian host.");
        this.sleepController = sleepController ?? new UnavailableSystemSleepController();
        this.processSessionIdentifier = processSessionIdentifier ?? Guid.NewGuid().ToString("N");
        ChargeThresholds thresholds = settings.GetThresholds();
        runtimeState = GuardianRuntimeState.CreateNew(this.clock.UtcNow, this.processSessionIdentifier) with
        {
            GuardianEnabled = settings.GuardianEnabled,
            ActiveTargetPercentage = settings.TargetPercentage,
            SecureTrigger = thresholds.SecureTrigger,
            ResumeTrigger = thresholds.ResumeTrigger,
        };
        publishedSnapshot = BuildSnapshot();
    }

    public GuardianSettings Settings => GetSnapshot().Settings;

    public GuardianRuntimeState RuntimeState => GetSnapshot().RuntimeState;

    public BatteryTelemetry? LastTelemetry => GetSnapshot().LastTelemetry;

    public bool IsInitialized => Volatile.Read(ref initialized);

    public bool SleepInhibitionActive => sleepInhibitor.IsActive;

    public string? SleepInhibitionError => GetSnapshot().SleepInhibitionError;

    public bool SafeSleepPrepared => Volatile.Read(ref safeSleepPrepared);

    public bool ChargePlateauDetected => GetSnapshot().ChargePlateauDetected;

    public string? ChargePlateauDetail => GetSnapshot().ChargePlateauDetail;

    public bool HighChargeDangerActive => GetSnapshot().HighChargeDangerActive;

    public bool CanClearFault => GetSnapshot().CanClearFault;

    public IReadOnlyList<GuardianActivityEntry> RecentActivity => GetSnapshot().RecentActivity;

    public string? RuntimeJournalWarning =>
        (runtimeStore as IGuardianRuntimeStoreDiagnostics)?.LastLoadWarning;

    public GuardianEngineSnapshot GetSnapshot() => Volatile.Read(ref publishedSnapshot);

    public TimeSpan RecommendedPollInterval(BatteryTelemetry? telemetry = null)
    {
        GuardianEngineSnapshot snapshot = GetSnapshot();
        GuardianRuntimeState state = snapshot.RuntimeState;
        GuardianSettings activeSettings = snapshot.Settings;

        AcPowerState effectiveAc = telemetry?.AcState ?? state.LastAcState;
        int? effectivePercentage = telemetry?.HasValidPercentage == true
            ? telemetry.Percentage
            : state.LastBatteryPercentage is >= 0 and <= 100
                ? state.LastBatteryPercentage
                : null;

        if (state.State == GuardianState.OnBatteryGuardianOn
            || effectiveAc == AcPowerState.Disconnected)
        {
            return TimeSpan.FromMilliseconds(activeSettings.OnBatteryPollIntervalMilliseconds);
        }

        bool isActivelySupervisingBoost = state.State is GuardianState.BoostingStandard
            or GuardianState.BoostingRapid
            or GuardianState.PreparingStandardBoost
            or GuardianState.PreparingRapidBoost
            or GuardianState.SecuringAtTarget;

        if (isActivelySupervisingBoost)
        {
            if (effectivePercentage is int percentage
                && state.SecureTrigger is int secureTrigger
                && percentage >= secureTrigger - activeSettings.DangerMarginPercentage)
            {
                return TimeSpan.FromMilliseconds(activeSettings.NearTargetPollIntervalMilliseconds);
            }

            return TimeSpan.FromMilliseconds(activeSettings.ActivePollIntervalMilliseconds);
        }

        if (state.State is GuardianState.GuardianOffObserving
            or GuardianState.HoldingAtTarget
            or GuardianState.ProtectedBelowBoostStart)
        {
            return TimeSpan.FromMilliseconds(activeSettings.IdleAcPollIntervalMilliseconds);
        }

        return TimeSpan.FromMilliseconds(activeSettings.ActivePollIntervalMilliseconds);
    }

    public async Task<GuardianTickResult> InitializeAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            if (initialized)
            {
                return Result("Guardian engine was already initialized.");
            }

            GuardianRuntimeState? persisted = await runtimeStore.LoadAsync(cancellationToken);
            if (persisted is not null)
            {
                ChargeThresholds thresholds = settings.GetThresholds();
                runtimeState = persisted with
                {
                    SchemaVersion = GuardianRuntimeState.CurrentSchemaVersion,
                    GuardianEnabled = settings.GuardianEnabled,
                    EngineProcessSessionIdentifier = processSessionIdentifier,
                    SettingsRevision = Math.Max(1, persisted.SettingsRevision),
                    ActiveTargetPercentage = settings.TargetPercentage,
                    SecureTrigger = thresholds.SecureTrigger,
                    ResumeTrigger = thresholds.ResumeTrigger,
                    UpdatedTimestampUtc = clock.UtcNow,
                    HeartbeatTimestampUtc = clock.UtcNow,
                };
            }

            Volatile.Write(ref initialized, true);
            startupBaselinePending = settings.GuardianEnabled;
            transitions.Clear();
            modeOperations.Clear();
            if (settings.GuardianEnabled)
            {
                await MoveToAsync(
                    GuardianState.Starting,
                    "Guardian startup safety baseline is pending.",
                    null,
                    null,
                    null,
                    cancellationToken);
                await clock.DelayAsync(
                    TimeSpan.FromMilliseconds(settings.StartupInitializationDelayMilliseconds),
                    cancellationToken);
            }

            await ReconcileSleepInhibitionAsync(cancellationToken);

            GuardianTickResult result = await TickCoreAsync("engine startup", cancellationToken);
            return await FinalizeTickResultAsync(result, cancellationToken);
        }
        finally
        {
            PublishSnapshot();
            gate.Release();
        }
    }

    public async Task<GuardianTickResult> TickAsync(
        string reason = "scheduled poll",
        CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            EnsureInitialized();
            ThrowIfShutdownStarted();
            if (exitPrepared)
            {
                return Result("Conservation verified; waiting for application exit.");
            }

            GuardianTickResult result = await TickCoreAsync(reason, cancellationToken);
            return await FinalizeTickResultAsync(result, cancellationToken);
        }
        finally
        {
            PublishSnapshot();
            gate.Release();
        }
    }

    public async Task<GuardianTickResult> ApplySettingsAsync(
        GuardianSettings updatedSettings,
        string reason = "settings changed",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updatedSettings);
        SettingsValidationResult validation = updatedSettings.Validate();
        if (!validation.IsValid)
        {
            throw new InvalidGuardianSettingsException(validation);
        }

        await gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            EnsureInitialized();
            ThrowIfShutdownStarted();
            ThrowIfExitPrepared();

            bool enabling = !settings.GuardianEnabled && updatedSettings.GuardianEnabled;
            bool targetWasRaised = updatedSettings.TargetPercentage > settings.TargetPercentage;
            bool clearingSleepInhibitionFault = runtimeState.State == GuardianState.SleepInhibitionFailed
                && !updatedSettings.PreventSleepWhileBoostCharging;
            settings = updatedSettings;
            ChargeThresholds thresholds = settings.GetThresholds();
            runtimeState = runtimeState with
            {
                SettingsRevision = runtimeState.SettingsRevision + 1,
                GuardianEnabled = settings.GuardianEnabled,
                ActiveTargetPercentage = settings.TargetPercentage,
                SecureTrigger = thresholds.SecureTrigger,
                ResumeTrigger = thresholds.ResumeTrigger,
                UpdatedTimestampUtc = clock.UtcNow,
            };
            if (enabling)
            {
                startupBaselinePending = true;
            }

            if (clearingSleepInhibitionFault)
            {
                sleepInhibitionError = null;
                await MoveToAsync(
                    GuardianState.Starting,
                    "Automatic idle-sleep prevention was disabled; clearing sleep-inhibition fault.",
                    lastTelemetry,
                    runtimeState.LastVerifiedLenovoMode,
                    null,
                    cancellationToken);
            }

            if (targetWasRaised && runtimeState.TargetHoldActive)
            {
                runtimeState = runtimeState.ClearTargetHold() with
                {
                    HoldReason = "Target raised by explicit user request; the previous target hold was cleared.",
                    UpdatedTimestampUtc = clock.UtcNow,
                };
                await SaveRuntimeAsync(cancellationToken);
            }
            else if (runtimeState.TargetHoldActive)
            {
                // Keep the active hold synchronized with updated hysteresis / lower target settings.
                runtimeState = runtimeState with
                {
                    ResumeBelowPercentage = thresholds.ResumeTrigger,
                    UpdatedTimestampUtc = clock.UtcNow,
                };
                await SaveRuntimeAsync(cancellationToken);
            }

            if (!settings.GuardianEnabled || !settings.PreventSleepWhileBoostCharging)
            {
                await ReconcileSleepInhibitionAsync(cancellationToken);
            }

            GuardianTickResult result = await TickCoreAsync(reason, cancellationToken);
            return await FinalizeTickResultAsync(result, cancellationToken);
        }
        finally
        {
            PublishSnapshot();
            gate.Release();
        }
    }

    public Task<GuardianTickResult> SetGuardianEnabledAsync(
        bool enabled,
        CancellationToken cancellationToken = default) =>
        ApplySettingsAsync(
            settings with { GuardianEnabled = enabled },
            enabled ? "Guardian enabled by user" : "Guardian disabled by user",
            cancellationToken);

    /// <summary>
    /// Clears a recoverable Guardian fault latch (ModeVerificationFailed,
    /// ProtectionRestoreFailed, or SleepInhibitionFailed) and runs a fresh
    /// verification tick without requiring Guardian to be toggled off and on.
    /// </summary>
    public async Task<GuardianTickResult> ClearFaultAsync(
        CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            EnsureInitialized();
            ThrowIfShutdownStarted();
            ThrowIfExitPrepared();

            transitions.Clear();
            modeOperations.Clear();
            if (IsRecoverableFaultState(runtimeState.State))
            {
                sleepInhibitionError = null;
                telemetryUnknownGraceActive = false;
                startupBaselinePending = settings.GuardianEnabled;
                await MoveToAsync(
                    GuardianState.Starting,
                    "User requested Guardian fault recovery.",
                    lastTelemetry,
                    runtimeState.LastVerifiedLenovoMode,
                    null,
                    cancellationToken);
            }

            GuardianTickResult result = await TickCoreAsync("user fault recovery", cancellationToken);
            return await FinalizeTickResultAsync(result, cancellationToken);
        }
        finally
        {
            PublishSnapshot();
            gate.Release();
        }
    }

    /// <summary>
    /// Restores and directly verifies Conservation for the one user-invoked
    /// Sleep safely action. The actual OS sleep request is deliberately split
    /// into <see cref="RequestPreparedSleepAsync"/> so the IPC response can be
    /// flushed before Windows suspends the Agent.
    /// </summary>
    public async Task<SafeSleepPreparationResult> PrepareSafeSleepAsync(
        CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            EnsureInitialized();
            ThrowIfShutdownStarted();
            ThrowIfExitPrepared();

            transitions.Clear();
            modeOperations.Clear();
            ModeReadResult modeRead = await modeController.ReadAsync(cancellationToken);
            BatteryTelemetry telemetry = EnrichTelemetry(await telemetrySource.ReadAsync(cancellationToken));
            lastTelemetry = telemetry;
            runtimeState = RecordObservation(runtimeState, telemetry, modeRead).Touch(clock.UtcNow);

            bool eligible = settings.GuardianEnabled
                && modeController.IsAvailable()
                && telemetry.AcState == AcPowerState.Connected
                && telemetry.HasValidPercentage
                && telemetry.Percentage >= settings.BoostStartPercentage
                && telemetry.Percentage < settings.TargetPercentage
                && runtimeState.ProtectionReduced
                && (runtimeState.RequestedBoostMode is ChargingMode.Normal or ChargingMode.Rapid
                    || modeRead.Mode is ChargingMode.Normal or ChargingMode.Rapid);
            if (!eligible)
            {
                Volatile.Write(ref safeSleepPrepared, false);
                await ReconcileSleepInhibitionAsync(cancellationToken);
                await SaveRuntimeAsync(cancellationToken);
                return new(
                    Eligible: false,
                    ConservationVerified: modeRead.Verified && modeRead.Mode == ChargingMode.Conservation,
                    Prepared: false,
                    Summary: "Sleep safely is available only during an active boost between boost start and the target while AC is connected.",
                    RuntimeState: runtimeState);
            }

            bool restored = await EnsureConservationAsync(
                "user requested Sleep safely",
                telemetry,
                modeRead.Mode,
                settings.ModeWriteTimeoutMilliseconds,
                cancellationToken,
                observedModeVerified: modeRead.Verified);
            if (!restored)
            {
                Volatile.Write(ref safeSleepPrepared, false);
                await ReconcileSleepInhibitionAsync(cancellationToken, forceRelease: true);
                return new(
                    Eligible: true,
                    ConservationVerified: false,
                    Prepared: false,
                    Summary: "Sleep safely was not started because Conservation could not be directly verified.",
                    RuntimeState: runtimeState);
            }

            ResetChargePlateau();
            ChargeThresholds thresholds = settings.GetThresholds();
            GuardianState settledState = telemetry.Percentage >= thresholds.SecureTrigger
                ? GuardianState.HoldingAtTarget
                : GuardianState.ProtectedBelowBoostStart;
            await MoveToAsync(
                settledState,
                "Conservation directly verified for Sleep safely.",
                telemetry,
                ChargingMode.Conservation,
                null,
                cancellationToken);

            Volatile.Write(ref safeSleepPrepared, true);
            safeSleepPreparedTimestamp = clock.GetTimestamp();
            await ReconcileSleepInhibitionAsync(cancellationToken, forceRelease: true);
            UpdateHighChargeDanger(telemetry, ChargingMode.Conservation);
            await SaveRuntimeAsync(cancellationToken);
            return new(
                Eligible: true,
                ConservationVerified: true,
                Prepared: true,
                Summary: "Conservation is directly verified. The Agent is ready to request normal Windows sleep.",
                RuntimeState: runtimeState);
        }
        finally
        {
            PublishSnapshot();
            gate.Release();
        }
    }

    /// <summary>
    /// Clears a prepared safe-sleep latch if the caller could not flush the IPC
    /// response or decided to abort before requesting OS sleep.
    /// </summary>
    public async Task CancelPreparedSleepAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (disposed || !initialized)
            {
                return;
            }

            if (Volatile.Read(ref safeSleepPrepared))
            {
                Volatile.Write(ref safeSleepPrepared, false);
                AddActivity(new GuardianActivityEntry(
                    clock.UtcNow,
                    "warning",
                    "Sleep safely preparation was cancelled before OS sleep started.",
                    runtimeState.State,
                    runtimeState.LastVerifiedLenovoMode,
                    null,
                    runtimeState.LastBatteryPercentage,
                    Succeeded: false));
            }
        }
        finally
        {
            PublishSnapshot();
            gate.Release();
        }
    }

    /// <summary>
    /// Performs the prepared OS sleep request after the IPC success response
    /// has been written. Releases the engine gate before invoking the blocking
    /// Windows sleep call so ticks and IPC are never held across suspend.
    /// </summary>
    public async Task<bool> RequestPreparedSleepAsync(
        CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            EnsureInitialized();
            if (!Volatile.Read(ref safeSleepPrepared) || shutdownStarted || exitPrepared)
            {
                return false;
            }

            Volatile.Write(ref safeSleepPrepared, false);
            PublishSnapshot();
        }
        finally
        {
            gate.Release();
        }

        return await sleepController.RequestSleepAsync(cancellationToken);
    }

    /// <summary>
    /// Fast bounded Conservation protection invoked when Windows signals an
    /// imminent OS suspend (e.g., lid close or Start -> Sleep). Never writes
    /// when Guardian is disabled; protects the battery from charging to 100%
    /// while asleep when Guardian has reduced protection.
    /// </summary>
    public async Task<SuspendPreparationResult> PrepareSuspendAsync(
        CancellationToken cancellationToken = default)
    {
        int budgetMs = Math.Min(
            Math.Max(settings.ModeSettleDelayMilliseconds + 750, 1_800),
            settings.ShutdownRestoreTimeoutMilliseconds);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(budgetMs));

        try
        {
            await gate.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            GuardianEngineSnapshot snapshot = GetSnapshot();
            return new(
                ActionRequired: snapshot.RuntimeState.ProtectionReduced,
                ConservationVerified: !snapshot.RuntimeState.ProtectionReduced
                    && snapshot.RuntimeState.LastVerifiedLenovoMode == ChargingMode.Conservation,
                Summary: "OS suspend protection timed out waiting for the Guardian lock.",
                RuntimeState: snapshot.RuntimeState);
        }

        try
        {
            if (disposed || !initialized || shutdownStarted || exitPrepared)
            {
                return new(
                    ActionRequired: false,
                    ConservationVerified: runtimeState.LastVerifiedLenovoMode == ChargingMode.Conservation,
                    Summary: "Guardian is not active; no suspend action was required.",
                    RuntimeState: runtimeState);
            }

            transitions.Clear();
            modeOperations.Clear();
            BatteryTelemetry telemetry = EnrichTelemetry(await telemetrySource.ReadAsync(timeout.Token));
            ModeReadResult modeRead = await modeController.ReadAsync(timeout.Token);
            lastTelemetry = telemetry;
            runtimeState = RecordObservation(runtimeState, telemetry, modeRead).Touch(clock.UtcNow);

            if (!settings.GuardianEnabled)
            {
                await ReconcileSleepInhibitionAsync(CancellationToken.None, forceRelease: true);
                return new(
                    ActionRequired: false,
                    ConservationVerified: modeRead.Verified && modeRead.Mode == ChargingMode.Conservation,
                    Summary: "Guardian is off; no Lenovo mode write was performed on OS suspend.",
                    RuntimeState: runtimeState);
            }

            bool conservationAlreadyVerified = modeRead.Verified
                && modeRead.Mode == ChargingMode.Conservation
                && !runtimeState.ProtectionReduced;
            if (conservationAlreadyVerified)
            {
                await ReconcileSleepInhibitionAsync(CancellationToken.None, forceRelease: true);
                return new(
                    ActionRequired: false,
                    ConservationVerified: true,
                    Summary: "Conservation is already directly verified; OS suspend is safe.",
                    RuntimeState: runtimeState);
            }

            if (!modeController.IsAvailable())
            {
                await ReconcileSleepInhibitionAsync(CancellationToken.None, forceRelease: true);
                AddActivity(new GuardianActivityEntry(
                    clock.UtcNow,
                    "warning",
                    "OS suspend occurred while backend was unavailable; Conservation could not be verified.",
                    runtimeState.State,
                    modeRead.Mode,
                    ChargingMode.Conservation,
                    telemetry.Percentage,
                    Succeeded: false));
                await SaveRuntimeAsync(CancellationToken.None);
                return new(
                    ActionRequired: true,
                    ConservationVerified: false,
                    Summary: "OS suspend could not verify Conservation because the backend is unavailable.",
                    RuntimeState: runtimeState);
            }

            bool restored;
            try
            {
                restored = await EnsureConservationAsync(
                    "OS suspend protection",
                    telemetry,
                    modeRead.Mode,
                    budgetMs,
                    timeout.Token,
                    observedModeVerified: modeRead.Verified,
                    enforceTotalBudget: true,
                    maxRetryCountOverride: 1);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                restored = false;
            }

            await ReconcileSleepInhibitionAsync(CancellationToken.None, forceRelease: true);
            if (restored)
            {
                ResetChargePlateau();
                ChargeThresholds thresholds = settings.GetThresholds();
                GuardianState settledState;
                if (telemetry.AcState == AcPowerState.Disconnected)
                {
                    settledState = GuardianState.OnBatteryGuardianOn;
                }
                else if (telemetry.HasValidPercentage && telemetry.Percentage >= thresholds.SecureTrigger)
                {
                    runtimeState = runtimeState.CompleteTargetHold(
                        settings.TargetPercentage,
                        thresholds.ResumeTrigger,
                        telemetry.Percentage.Value,
                        clock.UtcNow,
                        "Conservation verified on OS suspend at or above secure trigger.");
                    settledState = GuardianState.HoldingAtTarget;
                }
                else
                {
                    settledState = GuardianState.ProtectedBelowBoostStart;
                }

                await MoveToAsync(
                    settledState,
                    "Conservation directly verified before OS suspend.",
                    telemetry,
                    ChargingMode.Conservation,
                    null,
                    CancellationToken.None);
                UpdateHighChargeDanger(telemetry, ChargingMode.Conservation);
                await SaveRuntimeAsync(CancellationToken.None);
                return new(
                    ActionRequired: true,
                    ConservationVerified: true,
                    Summary: "Conservation was restored and directly verified before OS suspend.",
                    RuntimeState: runtimeState);
            }

            AddActivity(new GuardianActivityEntry(
                clock.UtcNow,
                "warning",
                "OS suspend Conservation restoration did not complete within the suspend budget.",
                runtimeState.State,
                modeRead.Mode,
                ChargingMode.Conservation,
                telemetry.Percentage,
                Succeeded: false));
            await SaveRuntimeAsync(CancellationToken.None);
            return new(
                ActionRequired: true,
                ConservationVerified: false,
                Summary: "OS suspend could not directly verify Conservation within the suspend budget.",
                RuntimeState: runtimeState);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await ReconcileSleepInhibitionAsync(CancellationToken.None, forceRelease: true);
            await SaveRuntimeAsync(CancellationToken.None);
            return new(
                ActionRequired: true,
                ConservationVerified: false,
                Summary: "OS suspend protection timed out before Conservation was verified.",
                RuntimeState: runtimeState);
        }
        finally
        {
            PublishSnapshot();
            gate.Release();
        }
    }

    // Explicit user exit authorizes Conservation even when automatic Guardian
    // control is paused. This does not enable Guardian or change its settings.
    public async Task<bool> PrepareExitAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(settings.ShutdownRestoreTimeoutMilliseconds));
        try
        {
            await gate.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            ThrowIfDisposed();
            EnsureInitialized();
            ThrowIfShutdownStarted();
            transitions.Clear();
            modeOperations.Clear();

            BatteryTelemetry telemetry = EnrichTelemetry(await telemetrySource.ReadAsync(timeout.Token));
            ModeReadResult mode = await modeController.ReadAsync(timeout.Token);
            lastTelemetry = telemetry;
            runtimeState = RecordObservation(runtimeState, telemetry, mode).Touch(clock.UtcNow);
            if (!(mode.Verified && mode.Mode == ChargingMode.Conservation))
            {
                ChargingCapabilities capabilities = await modeController.GetCapabilitiesAsync(timeout.Token);
                if (!capabilities.CanRead || !capabilities.CanSetConservation)
                {
                    return false;
                }
            }

            if (!await EnsureConservationAsync(
                "user requested Exit ChargePilot",
                telemetry,
                mode.Mode,
                settings.ShutdownRestoreTimeoutMilliseconds,
                timeout.Token,
                observedModeVerified: mode.Verified,
                enforceTotalBudget: true))
            {
                return false;
            }

            exitPrepared = true;
            Volatile.Write(ref safeSleepPrepared, false);
            ResetChargePlateau();
            UpdateHighChargeDanger(telemetry, ChargingMode.Conservation);
            await ReconcileSleepInhibitionAsync(CancellationToken.None, forceRelease: true);
            await SaveRuntimeAsync(CancellationToken.None);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            PublishSnapshot();
            gate.Release();
        }
    }

    public async Task<GuardianTickResult> ShutdownAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            try
            {
                ThrowIfDisposed();
                EnsureInitialized();
                if (shutdownStarted)
                {
                    return Result("Guardian shutdown was already started.");
                }

                shutdownStarted = true;
                Volatile.Write(ref safeSleepPrepared, false);
                ResetChargePlateau();
                transitions.Clear();
                modeOperations.Clear();

                using var shutdownTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                shutdownTimeout.CancelAfter(TimeSpan.FromMilliseconds(settings.ShutdownRestoreTimeoutMilliseconds));

                BatteryTelemetry telemetry;
                ModeReadResult mode;
                try
                {
                    telemetry = EnrichTelemetry(await telemetrySource.ReadAsync(shutdownTimeout.Token));
                    mode = await modeController.ReadAsync(shutdownTimeout.Token);
                }
                catch (OperationCanceledException)
                {
                    telemetry = lastTelemetry ?? BatteryTelemetry.Unknown(clock.UtcNow, "shutdown");
                    mode = new ModeReadResult(
                        modeController.IsAvailable(),
                        false,
                        runtimeState.LastVerifiedLenovoMode,
                        runtimeState.LastVerifiedRawMode,
                        modeController.Backend,
                        "Shutdown telemetry/mode read timed out.",
                        TimeSpan.Zero,
                        clock.UtcNow);
                }

                lastTelemetry = telemetry;
                runtimeState = RecordObservation(runtimeState, telemetry, mode).Touch(clock.UtcNow);
                await MoveToAsync(
                    GuardianState.ShuttingDown,
                    "The Agent is stopping.",
                    telemetry,
                    mode.Mode,
                    null,
                    CancellationToken.None);

                if (settings.GuardianEnabled
                    && runtimeState.ProtectionReduced
                    && modeController.IsAvailable())
                {
                    bool restored;
                    try
                    {
                        restored = await EnsureConservationAsync(
                            "bounded shutdown restoration",
                            telemetry,
                            mode.Mode,
                            settings.ShutdownRestoreTimeoutMilliseconds,
                            shutdownTimeout.Token,
                            observedModeVerified: mode.Verified,
                            enforceTotalBudget: true);
                    }
                    catch (OperationCanceledException)
                    {
                        restored = false;
                    }

                    if (restored)
                    {
                        await MoveToAsync(
                            GuardianState.ShuttingDown,
                            "Shutdown Conservation restoration was directly verified.",
                            telemetry,
                            ChargingMode.Conservation,
                            null,
                            CancellationToken.None);
                    }
                }

                UpdateHighChargeDanger(telemetry, runtimeState.LastVerifiedLenovoMode);
                await SaveRuntimeAsync(CancellationToken.None);
                return Result("Agent shutdown sequence completed.");
            }
            finally
            {
                await ReconcileSleepInhibitionAsync(
                    CancellationToken.None,
                    forceRelease: true);
                PublishSnapshot();
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            Volatile.Write(ref safeSleepPrepared, false);
        }
        finally
        {
            gate.Release();
        }

        await sleepInhibitor.DisposeAsync();
    }

    private async Task<GuardianTickResult> TickCoreAsync(string reason, CancellationToken cancellationToken)
    {
        transitions.Clear();
        modeOperations.Clear();
        ModeReadResult modeRead = await modeController.ReadAsync(cancellationToken);
        BatteryTelemetry telemetry = EnrichTelemetry(await telemetrySource.ReadAsync(cancellationToken));
        lastTelemetry = telemetry;
        runtimeState = RecordObservation(runtimeState, telemetry, modeRead).Touch(clock.UtcNow);
        ChargingCapabilities capabilities = await modeController.GetCapabilitiesAsync(cancellationToken);

        if (telemetry.IsValidForAutomation)
        {
            hasObservedValidTelemetry = true;
            telemetryUnknownGraceActive = false;
        }

        if (Volatile.Read(ref safeSleepPrepared))
        {
            if (clock.GetElapsedTime(safeSleepPreparedTimestamp) >= SafeSleepPreparationTtl)
            {
                Volatile.Write(ref safeSleepPrepared, false);
                AddActivity(new GuardianActivityEntry(
                    clock.UtcNow,
                    "warning",
                    "Sleep safely preparation expired without an OS sleep call; resuming automatic supervision.",
                    runtimeState.State,
                    modeRead.Mode,
                    null,
                    telemetry.Percentage,
                    Succeeded: false));
            }
            else
            {
                await ReconcileSleepInhibitionAsync(cancellationToken, forceRelease: true);
                await SaveRuntimeAsync(cancellationToken);
                return Result("Sleep safely is prepared; automatic boost decisions remain paused until the sleep request completes.");
            }
        }

        if (!settings.GuardianEnabled)
        {
            ResetChargePlateau();
            return await HandleGuardianOffAsync(modeRead, telemetry, cancellationToken);
        }

        if (modeRead.Verified && modeRead.Mode is ChargingMode.Normal or ChargingMode.Rapid)
        {
            if (!runtimeState.ProtectionReduced || runtimeState.RequestedBoostMode != modeRead.Mode)
            {
                runtimeState = runtimeState with
                {
                    ProtectionReduced = true,
                    RequestedBoostMode = modeRead.Mode,
                    LastVerifiedLenovoMode = modeRead.Mode,
                    LastVerifiedRawMode = modeRead.RawMode ?? (int)modeRead.Mode.Value,
                    UpdatedTimestampUtc = clock.UtcNow,
                };
                await SaveRuntimeAsync(cancellationToken);
            }

            if (!startupBaselinePending)
            {
                await ReconcileSleepInhibitionAsync(cancellationToken);
            }
        }

        if (!modeController.IsAvailable())
        {
            ResetChargePlateau();
            await MoveToAsync(
                GuardianState.BackendUnavailable,
                modeRead.Error ?? "The Lenovo charging-mode backend is unavailable.",
                telemetry,
                modeRead.Mode,
                null,
                cancellationToken);
            await SaveRuntimeAsync(cancellationToken);
            return Result("Guardian cannot control charging because the backend is unavailable.");
        }

        if (!capabilities.CanRead || !capabilities.CanSetConservation)
        {
            ResetChargePlateau();
            return await HandleUnavailableCapabilitiesAsync(
                capabilities,
                modeRead,
                telemetry,
                cancellationToken);
        }

        if (startupBaselinePending)
        {
            startupBaselinePending = false;
            bool baselineReadVerified = modeRead.Verified && modeRead.Mode is not null;
            if (!baselineReadVerified)
            {
                bool restored = await EnsureConservationAsync(
                    "startup safe baseline with unknown mode read",
                    telemetry,
                    modeRead.Mode,
                    settings.ModeWriteTimeoutMilliseconds,
                    cancellationToken,
                    observedModeVerified: baselineReadVerified);
                await MoveToAsync(
                    restored ? GuardianState.ModeVerificationFailed : GuardianState.ProtectionRestoreFailed,
                    restored
                        ? "Startup restored Conservation, but the native mode read was not independently verified; no boost will start."
                        : "Startup could not verify Conservation after an unknown native mode read.",
                    telemetry,
                    modeRead.Mode,
                    null,
                    cancellationToken);
                return Result("Startup is paused because the initial native mode read was not verified.");
            }

            if (modeRead.Mode != ChargingMode.Conservation || runtimeState.ProtectionReduced)
            {
                bool restored = await EnsureConservationAsync(
                    "startup safe baseline",
                    telemetry,
                    modeRead.Mode,
                    settings.ModeWriteTimeoutMilliseconds,
                    cancellationToken);
                if (!restored)
                {
                    return Result("Startup could not verify Conservation.");
                }

                modeRead = modeRead with
                {
                    Verified = true,
                    Mode = ChargingMode.Conservation,
                    RawMode = (int)ChargingMode.Conservation,
                    Error = null,
                };
            }
            else
            {
                runtimeState = runtimeState with
                {
                    ProtectionReduced = false,
                    LastVerifiedLenovoMode = ChargingMode.Conservation,
                    LastVerifiedRawMode = (int)ChargingMode.Conservation,
                    RequestedBoostMode = null,
                };
                await SaveRuntimeAsync(cancellationToken);
            }
        }

        if (modeRead.Verified
            && modeRead.Mode == ChargingMode.Conservation
            && (runtimeState.ProtectionReduced || runtimeState.RequestedBoostMode is not null))
        {
            runtimeState = runtimeState with
            {
                ProtectionReduced = false,
                RequestedBoostMode = null,
                LastVerifiedLenovoMode = ChargingMode.Conservation,
                LastVerifiedRawMode = modeRead.RawMode ?? (int)ChargingMode.Conservation,
                LastSuccessfulConservationRestorationUtc = clock.UtcNow,
                UpdatedTimestampUtc = clock.UtcNow,
            };
            await SaveRuntimeAsync(cancellationToken);
        }

        if (runtimeState.State is GuardianState.ModeVerificationFailed or GuardianState.ProtectionRestoreFailed)
        {
            ResetChargePlateau();
            await SaveRuntimeAsync(cancellationToken);
            return Result("Guardian is faulted and will not issue another automatic mode write until recovery.");
        }

        if (runtimeState.State == GuardianState.SleepInhibitionFailed)
        {
            ResetChargePlateau();
            if (telemetry.AcState == AcPowerState.Disconnected || !settings.PreventSleepWhileBoostCharging)
            {
                sleepInhibitionError = null;
            }
            else
            {
                if (modeRead.Verified && modeRead.Mode != ChargingMode.Conservation)
                {
                    await EnsureConservationAsync(
                        "sleep inhibition fault requires Conservation",
                        telemetry,
                        modeRead.Mode,
                        settings.ModeWriteTimeoutMilliseconds,
                        cancellationToken);
                }

                await SaveRuntimeAsync(cancellationToken);
                return Result("Automatic idle-sleep prevention failed; boost remains paused until settings change or fault recovery.");
            }
        }

        if (!modeRead.Verified || modeRead.Mode is null)
        {
            ResetChargePlateau();
            bool restored = await EnsureConservationAsync(
                "mode read-back was unknown",
                telemetry,
                null,
                settings.ModeWriteTimeoutMilliseconds,
                cancellationToken);
            await MoveToAsync(
                restored ? GuardianState.ModeVerificationFailed : GuardianState.ProtectionRestoreFailed,
                restored
                    ? "Conservation was restored, but the native mode read fault remains visible."
                    : "The mode read was unknown and Conservation could not be verified.",
                telemetry,
                null,
                null,
                cancellationToken);
            return Result("The native mode read was not verified; Guardian failed toward Conservation.");
        }

        if (!telemetry.IsValidForAutomation)
        {
            ResetChargePlateau();
            bool safeToDebounce = hasObservedValidTelemetry
                && !runtimeState.ProtectionReduced
                && modeRead.Verified
                && modeRead.Mode == ChargingMode.Conservation
                && settings.TelemetryUnknownGracePeriodMilliseconds > 0;
            if (safeToDebounce)
            {
                if (!telemetryUnknownGraceActive)
                {
                    telemetryUnknownGraceActive = true;
                    telemetryUnknownStartTimestamp = clock.GetTimestamp();
                }

                if (clock.GetElapsedTime(telemetryUnknownStartTimestamp)
                    < TimeSpan.FromMilliseconds(settings.TelemetryUnknownGracePeriodMilliseconds))
                {
                    await SaveRuntimeAsync(cancellationToken);
                    return Result("Transient unknown telemetry ignored within grace period while Conservation is verified.");
                }
            }

            bool restored = await EnsureConservationAsync(
                "battery or AC telemetry is unknown",
                telemetry,
                modeRead.Mode,
                settings.ModeWriteTimeoutMilliseconds,
                cancellationToken);
            await MoveToAsync(
                restored ? GuardianState.TelemetryUnknown : GuardianState.ProtectionRestoreFailed,
                restored
                    ? "Automation is paused until battery percentage and AC state are known."
                    : "Telemetry is unknown and Conservation could not be verified.",
                telemetry,
                modeRead.Mode,
                null,
                cancellationToken);
            return Result("Automation is paused because telemetry is unknown.");
        }

        int percentage = telemetry.Percentage!.Value;
        ChargeThresholds thresholds = settings.GetThresholds();
        if (runtimeState.TargetHoldActive)
        {
            int resumeTrigger = runtimeState.ResumeBelowPercentage ?? thresholds.ResumeTrigger;
            if (telemetry.AcState == AcPowerState.Connected && percentage <= resumeTrigger)
            {
                runtimeState = runtimeState.ClearTargetHold() with { UpdatedTimestampUtc = clock.UtcNow };
                AddActivity(new GuardianActivityEntry(
                    clock.UtcNow,
                    "transition",
                    $"Battery reached the configured recharge threshold of {resumeTrigger}%; target hold cleared.",
                    runtimeState.State,
                    modeRead.Mode,
                    null,
                    percentage,
                    Succeeded: true));
                await SaveRuntimeAsync(cancellationToken);
            }
            else if (telemetry.AcState == AcPowerState.Disconnected)
            {
                // Preserve the hold while on battery; the AC branch below restores
                // Conservation if needed and records OnBatteryGuardianOn.
            }
            else
            {
                ResetChargePlateau();
                if (modeRead.Mode != ChargingMode.Conservation
                    && !await EnsureConservationAsync(
                        "target hold is active",
                        telemetry,
                        modeRead.Mode,
                        settings.ModeWriteTimeoutMilliseconds,
                        cancellationToken))
                {
                    return Result("Target hold is active but Conservation restoration failed.");
                }

                await MoveToAsync(
                    GuardianState.HoldingAtTarget,
                    $"Target hold remains active until battery is at or below {resumeTrigger}%.",
                    telemetry,
                    ChargingMode.Conservation,
                    null,
                    cancellationToken);
                return Result("Target hold is active; boost remains blocked.");
            }
        }

        if (telemetry.AcState == AcPowerState.Disconnected)
        {
            ResetChargePlateau();
            if (modeRead.Mode != ChargingMode.Conservation
                && !await EnsureConservationAsync(
                    "AC disconnected",
                    telemetry,
                    modeRead.Mode,
                    settings.ModeWriteTimeoutMilliseconds,
                    cancellationToken))
            {
                return Result("AC is disconnected but Conservation restoration failed.");
            }

            await MoveToAsync(
                GuardianState.OnBatteryGuardianOn,
                "AC is disconnected; Guardian is observing on battery.",
                telemetry,
                ChargingMode.Conservation,
                null,
                cancellationToken);
            return Result("On battery; no boost is eligible.");
        }

        if (percentage >= thresholds.SecureTrigger)
        {
            ResetChargePlateau();
            if (!await EnsureConservationAsync(
                    "secure trigger reached",
                    telemetry,
                    modeRead.Mode,
                    settings.ModeWriteTimeoutMilliseconds,
                    cancellationToken))
            {
                return Result("Secure trigger reached but Conservation restoration failed.");
            }

            runtimeState = runtimeState.CompleteTargetHold(
                settings.TargetPercentage,
                thresholds.ResumeTrigger,
                percentage,
                clock.UtcNow,
                "Secure trigger reached and Conservation was directly verified.") with
            {
                ActiveTargetPercentage = settings.TargetPercentage,
                SecureTrigger = thresholds.SecureTrigger,
                ResumeTrigger = thresholds.ResumeTrigger,
                ProtectionReduced = false,
                RequestedBoostMode = null,
                UpdatedTimestampUtc = clock.UtcNow,
            };
            await SaveRuntimeAsync(cancellationToken);
            await MoveToAsync(
                GuardianState.HoldingAtTarget,
                "Secure trigger reached; target hold established.",
                telemetry,
                ChargingMode.Conservation,
                null,
                cancellationToken);
            return Result("Conservation verified and target hold established.");
        }

        if (percentage < settings.BoostStartPercentage)
        {
            ResetChargePlateau();
            if (!await EnsureConservationAsync(
                    "battery is below BoostStartPercentage",
                    telemetry,
                    modeRead.Mode,
                    settings.ModeWriteTimeoutMilliseconds,
                    cancellationToken))
            {
                return Result("Battery is below boost start but Conservation restoration failed.");
            }

            await MoveToAsync(
                GuardianState.ProtectedBelowBoostStart,
                $"Battery is below the configured boost start of {settings.BoostStartPercentage}%.",
                telemetry,
                ChargingMode.Conservation,
                null,
                cancellationToken);
            return Result("Protected below boost start.");
        }

        ChargingMode desiredBoostMode = settings.RapidBoostEnabled ? ChargingMode.Rapid : ChargingMode.Normal;
        if (modeRead.Mode == desiredBoostMode)
        {
            runtimeState = runtimeState with
            {
                ProtectionReduced = true,
                RequestedBoostMode = desiredBoostMode,
                LastVerifiedLenovoMode = desiredBoostMode,
                LastVerifiedRawMode = (int)desiredBoostMode,
                UpdatedTimestampUtc = clock.UtcNow,
            };
            await SaveRuntimeAsync(cancellationToken);
            SleepInhibitionResult inhibition = await ReconcileSleepInhibitionAsync(cancellationToken);
            if (settings.PreventSleepWhileBoostCharging && !inhibition.Succeeded)
            {
                ResetChargePlateau();
                bool restored = await EnsureConservationAsync(
                    "automatic idle-sleep prevention could not be activated for the verified boost mode",
                    telemetry,
                    modeRead.Mode,
                    settings.ModeWriteTimeoutMilliseconds,
                    cancellationToken);
                await MoveToAsync(
                    restored ? GuardianState.SleepInhibitionFailed : GuardianState.ProtectionRestoreFailed,
                    restored
                        ? "ChargePilot could not prevent automatic idle sleep, so Conservation was restored."
                        : "ChargePilot could not prevent automatic idle sleep and Conservation restoration failed.",
                    telemetry,
                    restored ? ChargingMode.Conservation : modeRead.Mode,
                    desiredBoostMode,
                    cancellationToken);
                return Result("The verified boost was stopped because automatic idle-sleep prevention was unavailable.");
            }

            await MoveToAsync(
                desiredBoostMode == ChargingMode.Rapid ? GuardianState.BoostingRapid : GuardianState.BoostingStandard,
                "The configured boost mode is already directly verified.",
                telemetry,
                desiredBoostMode,
                desiredBoostMode,
                cancellationToken);
            UpdateChargePlateau(telemetry, desiredBoostMode);
            await SaveRuntimeAsync(cancellationToken);
            return Result($"{desiredBoostMode.DisplayName()} boost is active and directly verified.");
        }

        bool canSetDesiredMode = desiredBoostMode == ChargingMode.Rapid
            ? capabilities.CanSetRapid
            : capabilities.CanSetNormal;
        if (!canSetDesiredMode)
        {
            ResetChargePlateau();
            bool restored = await EnsureConservationAsync(
                $"configured {desiredBoostMode.DisplayName()} capability is unavailable",
                telemetry,
                modeRead.Mode,
                settings.ModeWriteTimeoutMilliseconds,
                cancellationToken);
            await MoveToAsync(
                restored ? GuardianState.BackendUnavailable : GuardianState.ProtectionRestoreFailed,
                restored
                    ? $"The backend cannot select {desiredBoostMode.DisplayName()}; Conservation remains directly verified."
                    : $"The backend cannot select {desiredBoostMode.DisplayName()} and Conservation restoration failed.",
                telemetry,
                ChargingMode.Conservation,
                desiredBoostMode,
                cancellationToken);
            return Result(
                restored
                    ? $"The configured {desiredBoostMode.DisplayName()} boost is unavailable; Guardian remains faulted toward Conservation."
                    : $"The configured {desiredBoostMode.DisplayName()} boost is unavailable and Conservation restoration failed.");
        }

        bool boostStarted = await SetBoostAsync(desiredBoostMode, telemetry, modeRead.Mode, cancellationToken);
        if (boostStarted)
        {
            UpdateChargePlateau(telemetry, desiredBoostMode);
        }
        else
        {
            ResetChargePlateau();
        }

        return Result(boostStarted
            ? $"{desiredBoostMode.DisplayName()} boost started and was directly verified."
            : $"{desiredBoostMode.DisplayName()} boost failed direct verification; no retry was attempted.");
    }

    private async Task<GuardianTickResult> HandleUnavailableCapabilitiesAsync(
        ChargingCapabilities capabilities,
        ModeReadResult modeRead,
        BatteryTelemetry telemetry,
        CancellationToken cancellationToken)
    {
        bool trustedModeRead = capabilities.CanRead
            && modeRead.Verified
            && modeRead.Mode is not null;
        if (!capabilities.CanSetConservation)
        {
            GuardianState failureState = trustedModeRead
                && modeRead.Mode == ChargingMode.Conservation
                ? GuardianState.BackendUnavailable
                : GuardianState.ProtectionRestoreFailed;
            await MoveToAsync(
                failureState,
                capabilities.Detail
                    ?? "The backend cannot guarantee Conservation control.",
                telemetry,
                trustedModeRead ? modeRead.Mode : null,
                ChargingMode.Conservation,
                cancellationToken);
            await SaveRuntimeAsync(cancellationToken);
            return Result(
                "Guardian is paused because the backend does not expose Conservation control.");
        }

        bool restored = await EnsureConservationAsync(
            "backend capability is incomplete",
            telemetry,
            trustedModeRead ? modeRead.Mode : null,
            settings.ModeWriteTimeoutMilliseconds,
            cancellationToken);
        GuardianState restoredState = restored
            ? trustedModeRead
                ? GuardianState.BackendUnavailable
                : GuardianState.ModeVerificationFailed
            : GuardianState.ProtectionRestoreFailed;
        await MoveToAsync(
            restoredState,
            restored
                ? capabilities.Detail
                    ?? "Conservation was restored, but backend capabilities are incomplete."
                : "Backend capabilities are incomplete and Conservation restoration failed.",
            telemetry,
            ChargingMode.Conservation,
            null,
            cancellationToken);
        return Result(
            restored
                ? "Guardian is paused after a directly verified Conservation fallback."
                : "Guardian could not verify Conservation after the backend capability check failed.");
    }

    private async Task<GuardianTickResult> HandleGuardianOffAsync(
        ModeReadResult modeRead,
        BatteryTelemetry telemetry,
        CancellationToken cancellationToken)
    {
        bool boostMode = modeRead.Mode is ChargingMode.Normal or ChargingMode.Rapid;
        await MoveToAsync(
            GuardianState.GuardianOffObserving,
            boostMode
                ? "Guardian off - automatic charge protection is paused; the current Lenovo mode remains active."
                : "Guardian off - observation only; no Lenovo mode write is permitted.",
            telemetry,
            modeRead.Mode,
            null,
            cancellationToken);
        runtimeState = runtimeState with
        {
            GuardianEnabled = false,
            LastVerifiedLenovoMode = modeRead.Verified ? modeRead.Mode : runtimeState.LastVerifiedLenovoMode,
            LastVerifiedRawMode = modeRead.Verified ? modeRead.RawMode : runtimeState.LastVerifiedRawMode,
            UpdatedTimestampUtc = clock.UtcNow,
        };
        await SaveRuntimeAsync(cancellationToken);
        return Result(boostMode
            ? "Automatic charge protection is paused. The current Lenovo mode remains active and ChargePilot will not stop charging at the configured target."
            : "Guardian off - automatic control paused.");
    }

    private async Task<bool> SetBoostAsync(
        ChargingMode desiredMode,
        BatteryTelemetry telemetry,
        ChargingMode? observedMode,
        CancellationToken cancellationToken)
    {
        // Acquire optional sleep inhibition BEFORE mutating ProtectionReduced or
        // persisting Preparing*Boost to disk, avoiding unnecessary journal churn
        // when sleep inhibition cannot be activated.
        if (settings.PreventSleepWhileBoostCharging)
        {
            SleepInhibitionResult inhibition = await ReconcileSleepInhibitionAsync(
                cancellationToken,
                boostPending: true);
            if (!inhibition.Succeeded)
            {
                bool restored = await EnsureConservationAsync(
                    "automatic idle-sleep prevention could not be activated",
                    telemetry,
                    observedMode,
                    settings.ModeWriteTimeoutMilliseconds,
                    cancellationToken);
                await MoveToAsync(
                    restored ? GuardianState.SleepInhibitionFailed : GuardianState.ProtectionRestoreFailed,
                    restored
                        ? "ChargePilot could not prevent automatic idle sleep, so the boost was not started and Conservation remains verified."
                        : "ChargePilot could not prevent automatic idle sleep and Conservation restoration failed.",
                    telemetry,
                    restored ? ChargingMode.Conservation : observedMode,
                    desiredMode,
                    cancellationToken);
                return false;
            }
        }

        await MoveToAsync(
            desiredMode == ChargingMode.Rapid ? GuardianState.PreparingRapidBoost : GuardianState.PreparingStandardBoost,
            $"Preparing one protection-reducing request for {desiredMode.DisplayName()}.",
            telemetry,
            observedMode,
            desiredMode,
            cancellationToken);
        runtimeState = runtimeState with
        {
            ProtectionReduced = true,
            RequestedBoostMode = desiredMode,
            UpdatedTimestampUtc = clock.UtcNow,
        };
        await SaveRuntimeAsync(cancellationToken);

        ModeSetResult result = await modeController.SetAsync(
            desiredMode,
            CreateWriteOptions(settings.ModeWriteTimeoutMilliseconds),
            cancellationToken);
        await RecordModeOperationAsync("protection-reducing boost request", result, telemetry, cancellationToken);
        if (!result.ReadBackVerified || result.ReadBackMode != desiredMode)
        {
            await MoveToAsync(
                GuardianState.ModeVerificationFailed,
                result.Error ?? "The protection-reducing mode did not match direct read-back; no retry was attempted.",
                telemetry,
                result.ReadBackMode,
                desiredMode,
                cancellationToken);
            await SaveRuntimeAsync(cancellationToken);
            return false;
        }

        runtimeState = runtimeState with
        {
            LastVerifiedLenovoMode = desiredMode,
            LastVerifiedRawMode = result.ReadBackRawMode ?? (int)desiredMode,
            UpdatedTimestampUtc = clock.UtcNow,
        };
        await MoveToAsync(
            desiredMode == ChargingMode.Rapid ? GuardianState.BoostingRapid : GuardianState.BoostingStandard,
            $"{desiredMode.DisplayName()} boost started and was directly verified.",
            telemetry,
            desiredMode,
            desiredMode,
            cancellationToken);
        await SaveRuntimeAsync(cancellationToken);
        return true;
    }

    private async Task<bool> EnsureConservationAsync(
        string reason,
        BatteryTelemetry telemetry,
        ChargingMode? observedMode,
        int operationTimeoutMilliseconds,
        CancellationToken cancellationToken,
        bool observedModeVerified = true,
        bool enforceTotalBudget = false,
        int? maxRetryCountOverride = null)
    {
        if (observedModeVerified && observedMode == ChargingMode.Conservation)
        {
            DateTimeOffset? lastSuccessfulRestoration =
                runtimeState.LastSuccessfulConservationRestorationUtc;
            if (runtimeState.ProtectionReduced
                || runtimeState.RequestedBoostMode is not null
                || lastSuccessfulRestoration is null)
            {
                lastSuccessfulRestoration = clock.UtcNow;
            }

            runtimeState = runtimeState with
            {
                ProtectionReduced = false,
                RequestedBoostMode = null,
                LastVerifiedLenovoMode = ChargingMode.Conservation,
                LastVerifiedRawMode = (int)ChargingMode.Conservation,
                LastSuccessfulConservationRestorationUtc = lastSuccessfulRestoration,
                UpdatedTimestampUtc = clock.UtcNow,
            };
            await SaveRuntimeAsync(cancellationToken);
            return true;
        }

        int retryCount = maxRetryCountOverride.HasValue
            ? Math.Min(settings.ConservationRestoreRetryCount, Math.Max(0, maxRetryCountOverride.Value))
            : settings.ConservationRestoreRetryCount;
        long startTimestamp = clock.GetTimestamp();
        TimeSpan totalBudget = TimeSpan.FromMilliseconds(Math.Max(1, operationTimeoutMilliseconds));
        int attemptsExecuted = 0;

        for (int attempt = 0; attempt <= retryCount; attempt++)
        {
            if (attempt > 0)
            {
                TimeSpan delay = TimeSpan.FromMilliseconds(settings.ConservationRestoreRetryDelayMilliseconds);
                if (enforceTotalBudget)
                {
                    TimeSpan remainingBeforeDelay = totalBudget - clock.GetElapsedTime(startTimestamp);
                    if (remainingBeforeDelay <= TimeSpan.Zero)
                    {
                        break;
                    }

                    if (delay >= remainingBeforeDelay)
                    {
                        break;
                    }
                }

                await clock.DelayAsync(delay, cancellationToken);
            }

            int attemptTimeoutMs = operationTimeoutMilliseconds;
            if (enforceTotalBudget)
            {
                TimeSpan remaining = totalBudget - clock.GetElapsedTime(startTimestamp);
                if (remaining <= TimeSpan.Zero)
                {
                    break;
                }

                attemptTimeoutMs = Math.Max(1, (int)Math.Ceiling(remaining.TotalMilliseconds));
            }

            attemptsExecuted++;
            await MoveToAsync(
                GuardianState.SecuringAtTarget,
                attempt == 0 ? reason : $"Retry {attempt} of {retryCount} for bounded Conservation restoration.",
                telemetry,
                observedMode,
                ChargingMode.Conservation,
                cancellationToken);
            ModeSetResult result = await modeController.SetAsync(
                ChargingMode.Conservation,
                CreateWriteOptions(attemptTimeoutMs),
                cancellationToken);
            await RecordModeOperationAsync(reason, result, telemetry, cancellationToken);
            if (result.ReadBackVerified && result.ReadBackMode == ChargingMode.Conservation)
            {
                runtimeState = runtimeState with
                {
                    ProtectionReduced = false,
                    RequestedBoostMode = null,
                    LastVerifiedLenovoMode = ChargingMode.Conservation,
                    LastVerifiedRawMode = result.ReadBackRawMode ?? (int)ChargingMode.Conservation,
                    LastSuccessfulConservationRestorationUtc = clock.UtcNow,
                    UpdatedTimestampUtc = clock.UtcNow,
                };
                await SaveRuntimeAsync(cancellationToken);
                return true;
            }

            observedMode = result.ReadBackMode;
        }

        await MoveToAsync(
            GuardianState.ProtectionRestoreFailed,
            $"Conservation restoration failed after {attemptsExecuted} bounded attempt(s).",
            telemetry,
            observedMode,
            ChargingMode.Conservation,
            cancellationToken);
        await SaveRuntimeAsync(cancellationToken);
        return false;
    }

    private ModeWriteOptions CreateWriteOptions(int operationTimeoutMilliseconds)
    {
        int settleMs = Math.Min(settings.ModeSettleDelayMilliseconds, Math.Max(1, operationTimeoutMilliseconds));
        int verifyMs = Math.Min(settings.ModeVerificationTimeoutMilliseconds, Math.Max(settleMs, operationTimeoutMilliseconds));
        return new(
            TimeSpan.FromMilliseconds(settleMs),
            TimeSpan.FromMilliseconds(verifyMs),
            TimeSpan.FromMilliseconds(Math.Max(1, operationTimeoutMilliseconds)));
    }

    private async Task MoveToAsync(
        GuardianState newState,
        string reason,
        BatteryTelemetry? telemetry,
        ChargingMode? observedMode,
        ChargingMode? requestedMode,
        CancellationToken cancellationToken)
    {
        GuardianState previousState = runtimeState.State;
        runtimeState = runtimeState with
        {
            State = newState,
            GuardianEnabled = settings.GuardianEnabled,
            UpdatedTimestampUtc = clock.UtcNow,
        };
        if (previousState == newState)
        {
            return;
        }

        DateTimeOffset now = clock.UtcNow;
        GuardianTransition transition = new(
            previousState,
            newState,
            reason,
            telemetry?.Percentage,
            telemetry?.AcState ?? runtimeState.LastAcState,
            telemetry?.ChargingState ?? runtimeState.LastChargingState,
            observedMode,
            requestedMode,
            runtimeState.SettingsRevision,
            runtimeState.CurrentSessionIdentifier,
            now);
        transitions.Add(transition);
        AddActivity(new GuardianActivityEntry(
            now,
            "transition",
            reason,
            newState,
            observedMode,
            requestedMode,
            telemetry?.Percentage,
            Succeeded: !IsFaultState(newState)));
        await eventSink.OnTransitionAsync(transition, cancellationToken);
        await SaveRuntimeAsync(cancellationToken);
    }

    private async Task RecordModeOperationAsync(
        string reason,
        ModeSetResult result,
        BatteryTelemetry telemetry,
        CancellationToken cancellationToken)
    {
        ModeOperationRecord operation = new(
            reason,
            result.Backend,
            result.RequestedMode,
            result.RequestedRawMode,
            result.BeforeMode,
            result.BeforeRawMode,
            result.ReadBackMode,
            result.ReadBackRawMode,
            result.WriteAttempted,
            result.WriteAccepted,
            result.ReadBackVerified,
            result.NativeReturnCode,
            telemetry.Percentage,
            telemetry.AcState,
            telemetry.ChargingState,
            result.Elapsed,
            result.CompletedAtUtc,
            result.Error);
        modeOperations.Add(operation);
        AddActivity(new GuardianActivityEntry(
            result.CompletedAtUtc,
            "mode_op",
            result.ReadBackVerified
                ? $"{result.RequestedMode.DisplayName()} verified ({reason})."
                : $"{result.RequestedMode.DisplayName()} failed verification ({result.Error ?? reason}).",
            runtimeState.State,
            result.ReadBackMode,
            result.RequestedMode,
            telemetry.Percentage,
            Succeeded: result.ReadBackVerified));
        await eventSink.OnModeOperationAsync(operation, cancellationToken);
    }

    private async Task SaveRuntimeAsync(CancellationToken cancellationToken)
    {
        GuardianRuntimeState next = runtimeState.Touch(clock.UtcNow);
        if (lastPersistedRuntimeState is not null
            && !ShouldPersistRuntime(next, lastPersistedRuntimeState))
        {
            runtimeState = next;
            return;
        }

        await runtimeStore.SaveAsync(next, cancellationToken);
        runtimeState = next;
        lastPersistedRuntimeState = next;
        lastPersistedTimestamp = clock.GetTimestamp();
        hasPersistedTimestamp = true;
    }

    private async ValueTask<SleepInhibitionResult> ReconcileSleepInhibitionAsync(
        CancellationToken cancellationToken,
        bool forceRelease = false,
        bool boostPending = false)
    {
        bool shouldBeActive = !forceRelease
            && settings.PreventSleepWhileBoostCharging
            && settings.GuardianEnabled
            && (runtimeState.ProtectionReduced || boostPending)
            && runtimeState.LastAcState != AcPowerState.Disconnected;
        SleepInhibitionResult result = await sleepInhibitor.SetActiveAsync(
            shouldBeActive,
            "ChargePilot is supervising a temporary Lenovo charging-mode boost.",
            cancellationToken);
        if (!result.Succeeded)
        {
            sleepInhibitionError = result.Error ?? sleepInhibitor.LastError;
        }
        else if (shouldBeActive
            || forceRelease
            || !settings.GuardianEnabled
            || !settings.PreventSleepWhileBoostCharging
            || runtimeState.State != GuardianState.SleepInhibitionFailed)
        {
            sleepInhibitionError = null;
        }

        return result;
    }

    private async Task<GuardianTickResult> FinalizeTickResultAsync(
        GuardianTickResult result,
        CancellationToken cancellationToken)
    {
        await ReconcileSleepInhibitionAsync(cancellationToken);
        UpdateHighChargeDanger(lastTelemetry, runtimeState.LastVerifiedLenovoMode);
        return result with { RuntimeState = runtimeState };
    }

    private bool ShouldPersistRuntime(
        GuardianRuntimeState current,
        GuardianRuntimeState persisted)
    {
        GuardianRuntimeState currentWithoutTimestamps = current with
        {
            HeartbeatTimestampUtc = default,
            UpdatedTimestampUtc = default,
        };
        GuardianRuntimeState persistedWithoutTimestamps = persisted with
        {
            HeartbeatTimestampUtc = default,
            UpdatedTimestampUtc = default,
        };
        if (currentWithoutTimestamps != persistedWithoutTimestamps)
        {
            return true;
        }

        TimeSpan heartbeatInterval = TimeSpan.FromSeconds(settings.EngineHeartbeatSeconds);
        if (!hasPersistedTimestamp)
        {
            return true;
        }

        return clock.GetElapsedTime(lastPersistedTimestamp) >= heartbeatInterval;
    }

    private BatteryTelemetry EnrichTelemetry(BatteryTelemetry telemetry)
    {
        if (telemetry.AcState != AcPowerState.Connected || !telemetry.HasValidPercentage)
        {
            return telemetry;
        }

        int? etaToTarget = BatteryTelemetry.EstimateTimeToTargetSeconds(
            telemetry.Percentage,
            settings.TargetPercentage,
            telemetry.ChargeRateMilliwatts,
            telemetry.RemainingCapacityMilliwattHours,
            telemetry.FullChargeCapacityMilliwattHours);
        return etaToTarget is not null
            ? telemetry with { EstimatedTimeToTargetSeconds = etaToTarget }
            : telemetry;
    }

    private void UpdateChargePlateau(BatteryTelemetry telemetry, ChargingMode activeBoostMode)
    {
        if (!settings.GuardianEnabled
            || telemetry.AcState != AcPowerState.Connected
            || !telemetry.HasValidPercentage)
        {
            ResetChargePlateau();
            return;
        }

        int percentage = telemetry.Percentage!.Value;
        if (plateauBaselinePercentage is null || percentage > plateauBaselinePercentage.Value)
        {
            plateauBaselinePercentage = percentage;
            plateauBaselineTimestamp = clock.GetTimestamp();
            chargePlateauDetected = false;
            chargePlateauDetail = null;
            return;
        }

        if (settings.ChargePlateauWarningMinutes <= 0)
        {
            chargePlateauDetected = false;
            chargePlateauDetail = null;
            return;
        }

        TimeSpan stalled = clock.GetElapsedTime(plateauBaselineTimestamp);
        if (stalled >= TimeSpan.FromMinutes(settings.ChargePlateauWarningMinutes))
        {
            bool newlyDetected = !chargePlateauDetected;
            chargePlateauDetected = true;
            chargePlateauDetail =
                $"Battery has remained at {percentage}% for {(int)stalled.TotalMinutes} minute(s) during {activeBoostMode.DisplayName()} boost.";
            if (newlyDetected)
            {
                AddActivity(new GuardianActivityEntry(
                    clock.UtcNow,
                    "warning",
                    chargePlateauDetail,
                    runtimeState.State,
                    activeBoostMode,
                    activeBoostMode,
                    percentage,
                    Succeeded: false));
            }
        }
    }

    private void ResetChargePlateau()
    {
        plateauBaselinePercentage = null;
        plateauBaselineTimestamp = 0;
        chargePlateauDetected = false;
        chargePlateauDetail = null;
    }

    private void UpdateHighChargeDanger(BatteryTelemetry? telemetry, ChargingMode? observedMode)
    {
        bool reduced = runtimeState.ProtectionReduced
            || observedMode is ChargingMode.Normal or ChargingMode.Rapid;
        highChargeDangerActive = reduced
            && telemetry?.HasValidPercentage == true
            && telemetry.Percentage >= settings.DangerThresholdPercentage;
    }

    private void AddActivity(GuardianActivityEntry entry)
    {
        recentActivity.Enqueue(entry);
        while (recentActivity.Count > MaximumRecentActivityEntries)
        {
            recentActivity.Dequeue();
        }
    }

    private void PublishSnapshot() => Volatile.Write(ref publishedSnapshot, BuildSnapshot());

    private GuardianEngineSnapshot BuildSnapshot() => new(
        RuntimeState: runtimeState,
        Settings: settings,
        LastTelemetry: lastTelemetry,
        SleepInhibitionActive: sleepInhibitor.IsActive,
        SleepInhibitionError: sleepInhibitionError ?? sleepInhibitor.LastError,
        ChargePlateauDetected: chargePlateauDetected,
        ChargePlateauDetail: chargePlateauDetail,
        HighChargeDangerActive: highChargeDangerActive,
        CanClearFault: IsRecoverableFaultState(runtimeState.State),
        RecentActivity: recentActivity.ToArray());

    private static bool IsRecoverableFaultState(GuardianState state) =>
        state is GuardianState.ModeVerificationFailed
            or GuardianState.ProtectionRestoreFailed
            or GuardianState.SleepInhibitionFailed;

    private static bool IsFaultState(GuardianState state) =>
        state is GuardianState.ModeVerificationFailed
            or GuardianState.ProtectionRestoreFailed
            or GuardianState.SleepInhibitionFailed
            or GuardianState.BackendUnavailable
            or GuardianState.TelemetryUnknown;

    private static GuardianRuntimeState RecordObservation(
        GuardianRuntimeState current,
        BatteryTelemetry telemetry,
        ModeReadResult mode) => current with
        {
            LastBatteryPercentage = telemetry.Percentage,
            LastAcState = telemetry.AcState,
            LastChargingState = telemetry.ChargingState,
            LastVerifiedLenovoMode = mode.Verified ? mode.Mode : current.LastVerifiedLenovoMode,
            LastVerifiedRawMode = mode.Verified ? mode.RawMode : current.LastVerifiedRawMode,
        };

    private GuardianTickResult Result(string summary) => new(
        runtimeState,
        transitions.ToArray(),
        modeOperations.ToArray(),
        summary);

    private void EnsureInitialized()
    {
        if (!Volatile.Read(ref initialized))
        {
            throw new InvalidOperationException("InitializeAsync must be called before using the Guardian engine.");
        }
    }

    private void ThrowIfShutdownStarted()
    {
        if (shutdownStarted)
        {
            throw new InvalidOperationException(
                "Guardian shutdown has started; no further policy changes are allowed.");
        }
    }

    private void ThrowIfExitPrepared()
    {
        if (exitPrepared)
        {
            throw new InvalidOperationException(
                "Application exit has already been prepared; no further policy changes are allowed.");
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);
}
