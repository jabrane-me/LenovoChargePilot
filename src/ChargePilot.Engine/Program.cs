using ChargePilot.Client;
using ChargePilot.Core;
using ChargePilot.Engine;
using ChargePilot.Lenovo;
using ChargePilot.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

try
{
    if (AgentCli.TryParse(args, out AgentCliCommand cliCommand))
    {
        ConsoleAttachment.TryAttachToParent();
        return await AgentCli.RunAsync(cliCommand, TimeSpan.FromSeconds(5));
    }

    if (AgentCli.IsSupervisorStartupArguments(args))
    {
        AgentCli.TryGetDataRoot(args, out string? dataRoot);
        return await AgentSupervisor.RunAsync(dataRoot);
    }

    if (!AgentCli.IsHostStartupArguments(args))
    {
        ConsoleAttachment.TryAttachToParent();
        Console.Error.WriteLine("Unknown Agent arguments. Use --status, --ping, --shutdown, --supervise, or --agent.");
        Console.Error.Flush();
        return 2;
    }

    if (!SingleInstanceGuard.TryAcquireCurrentUser(out SingleInstanceGuard? instanceGuard))
    {
        Console.Error.WriteLine("ChargePilot.Agent is already running for the current user.");
        Console.Error.Flush();
        return 2;
    }

    using (instanceGuard)
    {
        AgentCli.TryGetDataRoot(args, out string? dataRoot);
        return await RunAgentAsync(args, dataRoot);
    }
}
catch (Exception exception)
{
    ConsoleAttachment.TryAttachToParent();
    Console.Error.WriteLine($"ChargePilot.Agent failed to start or run: {exception}");
    Console.Error.Flush();
    return 1;
}

static async Task<int> RunAgentAsync(string[] args, string? configuredRoot)
{
    string root = ChargePilotPaths.GetRoot(configuredRoot);
    AgentShutdownRequest.Configure(root);
    var settingsStore = new JsonSettingsStore(ChargePilotPaths.GetSettingsPath(root));
    (GuardianSettings settings, int settingsRevision) = await settingsStore.LoadAsync();
    if (settingsStore.LastLoadMigration is not null)
    {
        await settingsStore.SaveAsync(settings, settingsRevision);
    }

    IChargingModeController backend = CreateBackend();
    var eventSink = new FileGuardianEventSink(ChargePilotPaths.GetLogDirectory(root));
    IBatteryTelemetrySource telemetrySource = new WindowsBatteryTelemetrySource();
    IGuardianRuntimeStore runtimeStore = new SettingsRevisionRuntimeStore(
        new JsonGuardianRuntimeStore(ChargePilotPaths.GetRuntimeStatePath(root)),
        settingsRevision);
    ISystemSleepInhibitor sleepInhibitor = CreateSystemSleepInhibitor();
    ISystemSleepController sleepController = CreateSystemSleepController();
    var engine = new GuardianEngine(
        settings,
        backend,
        telemetrySource,
        runtimeStore,
        eventSink: eventSink,
        processSessionIdentifier: $"agent-{Environment.ProcessId}-{settingsRevision}",
        sleepInhibitor: sleepInhibitor,
        sleepController: sleepController);

    HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);
    builder.Services.Configure<HostOptions>(options =>
    {
        options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost;
    });
    builder.Services.AddSingleton(settingsStore);
    builder.Services.AddSingleton(engine);
    builder.Services.AddSingleton(telemetrySource);
    builder.Services.AddSingleton(sleepInhibitor);
    builder.Services.AddSingleton(_ => new PowerStatusChangeMonitor(
        telemetrySource,
        () => TimeSpan.FromMilliseconds(engine.Settings.PowerStatusPollIntervalMilliseconds),
        onSystemSuspending: ct => engine.PrepareSuspendAsync(ct)));
    builder.Services.AddSingleton<AgentLifecycle>();
    builder.Services.AddSingleton<IChargingModeController>(backend);
    builder.Services.AddSingleton<IStartupRegistration>(_ => new CachedStartupRegistration(
        CreateStartupRegistration(root)));
    builder.Services.AddSingleton(new AgentIpcOptions(PipeNameProvider.CurrentUserPipeName));
    builder.Services.AddHostedService<GuardianHostedService>();
    builder.Services.AddHostedService<AgentIpcServer>();

    IHost host = builder.Build();
    try
    {
        await host.RunAsync();
        return 0;
    }
    finally
    {
        if (host is IAsyncDisposable asyncHost)
        {
            await asyncHost.DisposeAsync();
        }
        else
        {
            host.Dispose();
        }

        await engine.DisposeAsync();
        await eventSink.DisposeAsync();
        if (backend is IDisposable disposableBackend)
        {
            disposableBackend.Dispose();
        }
    }
}

static IChargingModeController CreateBackend()
{
    if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
    {
        return new UnavailableChargingModeController(
            "ChargePilot Lenovo control requires a Windows x64 process.");
    }

    // Resilient wrapper retries PowerBattery.dll discovery on a bounded cadence
    // if Lenovo Vantage is mid-update at startup instead of staying permanently unavailable.
    return new ResilientPowerBatteryBackend();
}

static ISystemSleepInhibitor CreateSystemSleepInhibitor() =>
    OperatingSystem.IsWindows()
        ? new WindowsSystemSleepInhibitor()
        : new UnavailableSystemSleepInhibitor(
            "Automatic idle-sleep prevention requires Windows.");

static ISystemSleepController CreateSystemSleepController() =>
    OperatingSystem.IsWindows()
        ? new WindowsSystemSleepController()
        : new UnavailableSystemSleepController(
            "Normal Windows sleep is available only on Windows.");

static IStartupRegistration CreateStartupRegistration(string dataRoot)
{
    string enginePath = Environment.ProcessPath ?? "ChargePilot.Engine.exe";
    var agentRegistration = new TaskSchedulerStartupRegistration(
        enginePath,
        PipeNameProvider.CurrentUserTaskName,
        dataRoot: dataRoot,
        taskKind: StartupTaskKind.AgentSupervisor);

    string? installDirectory = Path.GetDirectoryName(enginePath);
    string trayPath = string.IsNullOrWhiteSpace(installDirectory)
        ? "ChargePilot.App.exe"
        : Path.Combine(installDirectory, "ChargePilot.App.exe");
    if (!File.Exists(trayPath))
    {
        // Development/test hosts do not necessarily have a published WPF
        // sibling. The Agent startup contract remains fully usable there.
        return agentRegistration;
    }

    var trayRegistration = new TaskSchedulerStartupRegistration(
        trayPath,
        PipeNameProvider.CurrentUserTrayTaskName,
        taskKind: StartupTaskKind.TrayClient);
    return new CompositeStartupRegistration(agentRegistration, trayRegistration);
}
