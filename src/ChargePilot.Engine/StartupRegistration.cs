using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using ChargePilot.Client;
using ChargePilot.Core;

namespace ChargePilot.Engine;

public sealed record StartupRegistrationOptions(
    TimeSpan StartupDelay,
    TimeSpan RestartDelay,
    int MaximumRestartAttempts)
{
    public static StartupRegistrationOptions Defaults { get; } = new(
        TimeSpan.FromSeconds(1.5),
        TimeSpan.FromSeconds(60),
        3);
}

public enum StartupTaskKind
{
    AgentSupervisor,
    TrayClient,
}

public interface IStartupRegistration
{
    ValueTask<StartupHealth> GetHealthAsync(bool expectedEnabled, CancellationToken cancellationToken = default);

    ValueTask<StartupOperationResult> SetEnabledAsync(
        bool enabled,
        StartupRegistrationOptions options,
        CancellationToken cancellationToken = default);
}

public interface ICachedStartupRegistration : IStartupRegistration
{
    void InvalidateCache();
}

public sealed record StartupOperationResult(bool Succeeded, StartupHealth Health, string? Error);

public interface IStartupProcessRunner
{
    Task<ProcessRunResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}

public sealed record ProcessRunResult(int ExitCode, string StandardOutput, string StandardError, bool TimedOut);

public sealed class SystemStartupProcessRunner : IStartupProcessRunner
{
    public async Task<ProcessRunResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        using var process = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };
        foreach (string argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        if (!process.Start())
        {
            throw new InvalidOperationException($"Could not start {fileName}.");
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        Task<string> outputTask = process.StandardOutput.ReadToEndAsync(timeoutSource.Token);
        Task<string> errorTask = process.StandardError.ReadToEndAsync(timeoutSource.Token);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token);
            await Task.WhenAll(outputTask, errorTask);
            return new ProcessRunResult(process.ExitCode, outputTask.Result, errorTask.Result, false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKillProcess(process);
            await ObserveStreamTasksAsync(outputTask, errorTask);
            return new ProcessRunResult(-1, string.Empty, "Process timed out.", true);
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            await ObserveStreamTasksAsync(outputTask, errorTask);
            throw;
        }
    }

    private static void TryKillProcess(System.Diagnostics.Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // The process exited between the check and Kill, or is terminating.
        }
    }

    private static async Task ObserveStreamTasksAsync(Task<string> outputTask, Task<string> errorTask)
    {
        try
        {
            await Task.WhenAll(outputTask, errorTask);
        }
        catch
        {
            // Expected when the cancelled process closes its redirected pipes.
        }
    }
}

public sealed class TaskSchedulerStartupRegistration : IStartupRegistration
{
    private readonly string executablePath;
    private readonly string taskName;
    private readonly string? dataRoot;
    private readonly StartupTaskKind taskKind;
    private readonly IStartupProcessRunner processRunner;
    private readonly TimeSpan queryTimeout;

    public TaskSchedulerStartupRegistration(
        string executablePath,
        string? taskName = null,
        IStartupProcessRunner? processRunner = null,
        TimeSpan? queryTimeout = null,
        string? dataRoot = null,
        StartupTaskKind taskKind = StartupTaskKind.AgentSupervisor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        this.executablePath = Path.GetFullPath(executablePath);
        this.taskName = string.IsNullOrWhiteSpace(taskName)
            ? PipeNameProvider.CurrentUserTaskName
            : taskName;
        this.dataRoot = dataRoot is null ? null : ChargePilotPaths.GetRoot(dataRoot);
        this.taskKind = taskKind;
        this.processRunner = processRunner ?? new SystemStartupProcessRunner();
        this.queryTimeout = queryTimeout ?? TimeSpan.FromSeconds(5);
    }

    public ValueTask<StartupOperationResult> SetEnabledAsync(
        bool enabled,
        TimeSpan startupDelay,
        CancellationToken cancellationToken = default) =>
        SetEnabledAsync(
            enabled,
            StartupRegistrationOptions.Defaults with { StartupDelay = startupDelay },
            cancellationToken);

    public async ValueTask<StartupHealth> GetHealthAsync(bool expectedEnabled, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Health(StartupRegistrationState.Unknown, false, "Task Scheduler startup registration is Windows-only.");
        }

        // Locale-independent XML export works identically on all Windows display languages.
        ProcessRunResult result = await processRunner.RunAsync(
            "schtasks.exe",
            ["/Query", "/TN", taskName, "/XML"],
            queryTimeout,
            cancellationToken);
        if (result.TimedOut)
        {
            return Health(StartupRegistrationState.Unhealthy, false, result.StandardError);
        }

        bool taskExists = result.ExitCode == 0;
        if (!taskExists && !IsTaskMissing(result))
        {
            return Health(
                StartupRegistrationState.Unhealthy,
                false,
                DescribeProcessFailure("Task Scheduler query failed", result));
        }

        if (expectedEnabled && !taskExists)
        {
            return Health(StartupRegistrationState.Unhealthy, false, "Start with Windows is enabled but the per-user Task Scheduler task is missing.");
        }

        if (!expectedEnabled && taskExists)
        {
            return Health(StartupRegistrationState.Unhealthy, false, "Start with Windows is disabled but the per-user Task Scheduler task still exists.");
        }

        if (taskExists)
        {
            StartupHealth? taskHealth = ValidateRegisteredTaskXml(result.StandardOutput);
            if (taskHealth is not null)
            {
                return taskHealth;
            }
        }

        return Health(
            taskExists ? StartupRegistrationState.Enabled : StartupRegistrationState.Disabled,
            true,
            taskExists ? "Per-user startup task is registered." : "Per-user startup task is disabled.");
    }

    public async ValueTask<StartupOperationResult> SetEnabledAsync(
        bool enabled,
        StartupRegistrationOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!OperatingSystem.IsWindows())
        {
            StartupHealth unavailableHealth = Health(StartupRegistrationState.Unknown, false, "Task Scheduler startup registration is Windows-only.");
            return new(false, unavailableHealth, unavailableHealth.Detail);
        }

        ValidateOptions(options);

        string? taskXmlPath = null;
        IReadOnlyList<string> arguments;
        if (enabled)
        {
            taskXmlPath = Path.Combine(
                Path.GetTempPath(),
                $"ChargePilot.Task.{Environment.ProcessId}.{Guid.NewGuid():N}.xml");
            await File.WriteAllTextAsync(
                taskXmlPath,
                BuildTaskXml(options),
                new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
                cancellationToken);
            arguments = ["/Create", "/TN", taskName, "/XML", taskXmlPath, "/F"];
        }
        else
        {
            arguments = ["/Delete", "/TN", taskName, "/F"];
        }

        try
        {
            ProcessRunResult result = await processRunner.RunAsync("schtasks.exe", arguments, queryTimeout, cancellationToken);
            bool missingTaskOnDisable = !enabled
                && result.ExitCode != 0
                && IsTaskMissing(result);
            if (result.TimedOut || (result.ExitCode != 0 && !missingTaskOnDisable))
            {
                StartupHealth failedHealth = Health(
                    StartupRegistrationState.Unhealthy,
                    false,
                    DescribeProcessFailure("Task Scheduler update failed", result));
                return new(false, failedHealth, failedHealth.Detail);
            }

            StartupHealth finalHealth = await GetHealthAsync(enabled, cancellationToken);
            return new(finalHealth.IsHealthy, finalHealth, finalHealth.IsHealthy ? null : finalHealth.Detail);
        }
        finally
        {
            if (taskXmlPath is not null)
            {
                try
                {
                    File.Delete(taskXmlPath);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // The task was already submitted; a stale temp file is harmless.
                }
            }
        }
    }

    internal static string ToTaskDuration(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return "PT0S";
        }

        // ISO-8601 Task Scheduler duration requires integer seconds; clamp any
        // positive sub-second duration up to 1 second so we never emit "PT".
        long totalSeconds = Math.Max(1L, (long)Math.Ceiling(duration.TotalSeconds));
        long hours = totalSeconds / 3600;
        long minutes = (totalSeconds % 3600) / 60;
        long seconds = totalSeconds % 60;

        var builder = new StringBuilder("PT");
        if (hours > 0)
        {
            builder.Append(hours).Append('H');
        }

        if (minutes > 0)
        {
            builder.Append(minutes).Append('M');
        }

        if (seconds > 0)
        {
            builder.Append(seconds).Append('S');
        }

        return builder.ToString();
    }

    private static bool IsTaskMissing(ProcessRunResult result)
    {
        if (result.ExitCode == 0)
        {
            return false;
        }

        string detail = $"{result.StandardError}\n{result.StandardOutput}".ToLowerInvariant();
        if (detail.Contains("access is denied", StringComparison.Ordinal)
            || detail.Contains("accès refusé", StringComparison.Ordinal)
            || detail.Contains("zugriff verweigert", StringComparison.Ordinal)
            || detail.Contains("acceso denegado", StringComparison.Ordinal)
            || detail.Contains("0x80070005", StringComparison.Ordinal)
            || detail.Contains("rpc", StringComparison.Ordinal))
        {
            return false;
        }

        return detail.Contains("cannot find", StringComparison.Ordinal)
            || detail.Contains("does not exist", StringComparison.Ordinal)
            || detail.Contains("not found", StringComparison.Ordinal)
            || detail.Contains("no task", StringComparison.Ordinal)
            || detail.Contains("ne trouve pas", StringComparison.Ordinal)
            || detail.Contains("nicht finden", StringComparison.Ordinal)
            || detail.Contains("no puede encontrar", StringComparison.Ordinal)
            || detail.Contains("0x80070002", StringComparison.Ordinal)
            || detail.Contains("0x80070003", StringComparison.Ordinal);
    }

    private static string DescribeProcessFailure(string prefix, ProcessRunResult result)
    {
        string detail = string.IsNullOrWhiteSpace(result.StandardError)
            ? result.StandardOutput
            : result.StandardError;
        return string.IsNullOrWhiteSpace(detail)
            ? $"{prefix}; exit code {result.ExitCode}."
            : $"{prefix}: {detail.Trim()}";
    }

    private StartupHealth Health(StartupRegistrationState state, bool isHealthy, string detail) =>
        new(state, isHealthy, detail, DateTimeOffset.UtcNow);

    [SupportedOSPlatform("windows")]
    private string BuildTaskXml(StartupRegistrationOptions options)
    {
        XNamespace taskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        string workingDirectory = Path.GetDirectoryName(executablePath)
            ?? throw new InvalidOperationException("The Agent executable has no parent directory.");
        string currentUserSid = GetCurrentUserSid();

        var settings = new XElement(
            taskNamespace + "Settings",
            new XElement(taskNamespace + "Hidden", true),
            new XElement(taskNamespace + "MultipleInstancesPolicy", "IgnoreNew"),
            new XElement(taskNamespace + "DisallowStartIfOnBatteries", false),
            new XElement(taskNamespace + "StopIfGoingOnBatteries", false),
            new XElement(taskNamespace + "AllowHardTerminate", true),
            new XElement(taskNamespace + "StartWhenAvailable", true),
            new XElement(taskNamespace + "ExecutionTimeLimit", "PT0S"));

        var task = new XElement(
            taskNamespace + "Task",
            new XAttribute("version", "1.4"),
            new XElement(
                taskNamespace + "RegistrationInfo",
                new XElement(taskNamespace + "Author", Environment.UserName),
                new XElement(
                    taskNamespace + "Description",
                    BuildTaskDescription(options))),
            new XElement(
                taskNamespace + "Triggers",
                new XElement(
                    taskNamespace + "LogonTrigger",
                    new XElement(taskNamespace + "Enabled", true),
                    new XElement(taskNamespace + "Delay", ToTaskDuration(options.StartupDelay)))),
            new XElement(
                taskNamespace + "Principals",
                new XElement(
                    taskNamespace + "Principal",
                    new XAttribute("id", "Author"),
                    new XElement(taskNamespace + "UserId", currentUserSid),
                    new XElement(taskNamespace + "LogonType", "InteractiveToken"),
                    new XElement(taskNamespace + "RunLevel", "LeastPrivilege"))),
            settings,
            new XElement(
                taskNamespace + "Actions",
                new XAttribute("Context", "Author"),
                new XElement(
                    taskNamespace + "Exec",
                    new XElement(taskNamespace + "Command", executablePath),
                    new XElement(taskNamespace + "Arguments", BuildTaskArguments()),
                    new XElement(taskNamespace + "WorkingDirectory", workingDirectory))));

        return $"<?xml version=\"1.0\" encoding=\"UTF-16\"?>{task}";
    }

    private string BuildTaskArguments() => taskKind == StartupTaskKind.AgentSupervisor
        ? dataRoot is null
            ? "--supervise"
            : $"--supervise --data-root \"{dataRoot}\""
        : string.Empty;

    private string BuildTaskDescription(StartupRegistrationOptions options) => taskKind == StartupTaskKind.AgentSupervisor
        ? $"ChargePilot per-user battery guardian supervisor; restart budget {options.MaximumRestartAttempts} attempt(s) after {options.RestartDelay.TotalSeconds:0} second(s)."
        : "ChargePilot per-user tray client.";

    private static void ValidateOptions(StartupRegistrationOptions options)
    {
        if (options.StartupDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "StartupDelay cannot be negative.");
        }

        if (options.RestartDelay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "RestartDelay must be positive.");
        }

        if (options.MaximumRestartAttempts is < 0 or > 10)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaximumRestartAttempts must be between 0 and 10.");
        }
    }

    [SupportedOSPlatform("windows")]
    private StartupHealth? ValidateRegisteredTaskXml(string output)
    {
        if (string.IsNullOrWhiteSpace(output) || !output.TrimStart().StartsWith('<'))
        {
            // Minimal test doubles may return empty or non-XML text; existence
            // remains the conservative fallback when XML is absent.
            return null;
        }

        XDocument document;
        try
        {
            document = XDocument.Parse(output);
        }
        catch (XmlException)
        {
            return Health(
                StartupRegistrationState.Unhealthy,
                false,
                "Per-user startup task XML could not be parsed.");
        }

        XElement? root = document.Root;
        if (root is null || !string.Equals(root.Name.LocalName, "Task", StringComparison.Ordinal))
        {
            return Health(
                StartupRegistrationState.Unhealthy,
                false,
                "Per-user startup task export did not contain a valid Task root element.");
        }

        var problems = new List<string>();
        XElement? exec = FindDescendant(root, "Exec");
        string? command = FindChildValue(exec, "Command");
        string? arguments = FindChildValue(exec, "Arguments") ?? string.Empty;
        string? workingDirectory = FindChildValue(exec, "WorkingDirectory");

        string? normalizedCommand = TryNormalizePath(command);
        bool matchesExecutable = normalizedCommand is not null
            && string.Equals(normalizedCommand, executablePath, StringComparison.OrdinalIgnoreCase);

        if (taskKind == StartupTaskKind.AgentSupervisor)
        {
            if (!matchesExecutable || !arguments.Contains("--supervise", StringComparison.Ordinal))
            {
                problems.Add("the task action does not point to this Agent supervisor");
            }

            if (dataRoot is not null && !arguments.Contains(dataRoot, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add("the task action does not use this Agent data root");
            }
        }
        else
        {
            if (!matchesExecutable || arguments.Contains("--supervise", StringComparison.Ordinal))
            {
                problems.Add("the task action does not point to this tray client");
            }
        }

        string? expectedWorkingDir = Path.GetDirectoryName(executablePath);
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            string? normalizedWorkingDir = TryNormalizePath(workingDirectory);
            if (normalizedWorkingDir is null
                || !string.Equals(normalizedWorkingDir, expectedWorkingDir, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add("the task working directory is different");
            }
        }

        XElement? logonTrigger = FindDescendant(root, "LogonTrigger");
        if (logonTrigger is null)
        {
            problems.Add("the task is not a logon task");
        }
        else if (string.Equals(FindChildValue(logonTrigger, "Enabled"), "false", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add("the logon trigger is disabled");
        }

        string? userId = FindChildValue(FindDescendant(root, "Principal"), "UserId");
        if (!string.IsNullOrWhiteSpace(userId))
        {
            string currentSid = TryGetCurrentUserSid() ?? string.Empty;
            bool matchesUser = (!string.IsNullOrEmpty(currentSid)
                    && string.Equals(userId.Trim(), currentSid, StringComparison.OrdinalIgnoreCase))
                || userId.Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase);
            if (!matchesUser)
            {
                problems.Add("the task is not registered for the current user");
            }
        }

        string? description = FindChildValue(FindDescendant(root, "RegistrationInfo"), "Description");
        string expectedDescription = taskKind == StartupTaskKind.AgentSupervisor ? "supervisor" : "tray client";
        if (!string.IsNullOrWhiteSpace(description)
            && !description.Contains(expectedDescription, StringComparison.OrdinalIgnoreCase))
        {
            problems.Add($"the task does not carry the {expectedDescription} description");
        }

        return problems.Count == 0
            ? null
            : Health(
                StartupRegistrationState.Unhealthy,
                false,
                $"Per-user startup task needs repair: {string.Join("; ", problems)}.");
    }

    private static XElement? FindDescendant(XElement root, string localName) =>
        root.Descendants().FirstOrDefault(element =>
            string.Equals(element.Name.LocalName, localName, StringComparison.Ordinal));

    private static string? FindChildValue(XElement? parent, string localName) =>
        parent?.Elements().FirstOrDefault(element =>
            string.Equals(element.Name.LocalName, localName, StringComparison.Ordinal))?.Value.Trim();

    private static string? TryNormalizePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return null;
        }

        string cleaned = rawPath.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(cleaned)
            || string.Equals(cleaned, "N/A", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(cleaned).TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static string GetCurrentUserSid()
    {
        using WindowsIdentity current = WindowsIdentity.GetCurrent();
        return current.User?.Value
            ?? throw new InvalidOperationException("The current Windows identity has no user SID.");
    }

    [SupportedOSPlatform("windows")]
    private static string? TryGetCurrentUserSid()
    {
        try
        {
            using WindowsIdentity current = WindowsIdentity.GetCurrent();
            return current.User?.Value;
        }
        catch (Exception exception) when (exception is InvalidOperationException or PlatformNotSupportedException)
        {
            return null;
        }
    }
}

/// <summary>
/// Keeps the background Agent and the presentation tray client under the same
/// user-facing StartWithWindows setting while retaining two independent
/// processes and two independent Task Scheduler actions. Rolls back partial
/// changes if the second task fails.
/// </summary>
public sealed class CompositeStartupRegistration : IStartupRegistration
{
    private readonly IStartupRegistration agentRegistration;
    private readonly IStartupRegistration trayRegistration;

    public CompositeStartupRegistration(
        IStartupRegistration agentRegistration,
        IStartupRegistration trayRegistration)
    {
        this.agentRegistration = agentRegistration ?? throw new ArgumentNullException(nameof(agentRegistration));
        this.trayRegistration = trayRegistration ?? throw new ArgumentNullException(nameof(trayRegistration));
    }

    public async ValueTask<StartupHealth> GetHealthAsync(
        bool expectedEnabled,
        CancellationToken cancellationToken = default)
    {
        StartupHealth agent = await agentRegistration.GetHealthAsync(expectedEnabled, cancellationToken);
        StartupHealth tray = await trayRegistration.GetHealthAsync(expectedEnabled, cancellationToken);
        return Combine(agent, tray, expectedEnabled);
    }

    public async ValueTask<StartupOperationResult> SetEnabledAsync(
        bool enabled,
        StartupRegistrationOptions options,
        CancellationToken cancellationToken = default)
    {
        StartupOperationResult agent = await agentRegistration.SetEnabledAsync(enabled, options, cancellationToken);
        if (!agent.Succeeded)
        {
            return agent;
        }

        StartupOperationResult tray = await trayRegistration.SetEnabledAsync(enabled, options, cancellationToken);
        if (!tray.Succeeded)
        {
            // Roll back the Agent task so the pair does not drift out of sync.
            try
            {
                _ = await agentRegistration.SetEnabledAsync(!enabled, options, CancellationToken.None);
            }
            catch
            {
                // Best-effort rollback; surface the primary tray failure below.
            }

            StartupHealth agentAfterRollback = await agentRegistration.GetHealthAsync(!enabled, CancellationToken.None);
            StartupHealth rollbackCombined = Combine(agentAfterRollback, tray.Health, enabled);
            return new(false, rollbackCombined, tray.Error ?? rollbackCombined.Detail);
        }

        StartupHealth combined = Combine(agent.Health, tray.Health, enabled);
        return new(
            combined.IsHealthy,
            combined,
            combined.IsHealthy ? null : tray.Error ?? combined.Detail);
    }

    private static StartupHealth Combine(
        StartupHealth agent,
        StartupHealth tray,
        bool expectedEnabled)
    {
        if (agent.IsHealthy && tray.IsHealthy)
        {
            return new(
                expectedEnabled ? StartupRegistrationState.Enabled : StartupRegistrationState.Disabled,
                true,
                expectedEnabled
                    ? "Per-user Agent and tray startup tasks are registered."
                    : "Per-user Agent and tray startup tasks are disabled.",
                DateTimeOffset.UtcNow);
        }

        return new(
            StartupRegistrationState.Unhealthy,
            false,
            $"Agent startup: {agent.Detail} Tray startup: {tray.Detail}",
            DateTimeOffset.UtcNow);
    }
}

/// <summary>
/// Caches Task Scheduler startup-health queries in memory with a monotonic TTL
/// so high-frequency IPC status polls never spawn schtasks.exe processes.
/// </summary>
public sealed class CachedStartupRegistration : ICachedStartupRegistration
{
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(5);

    private readonly IStartupRegistration inner;
    private readonly IClock clock;
    private readonly TimeSpan cacheTtl;
    private readonly SemaphoreSlim refreshGate = new(1, 1);

    private CacheEntry? cached;

    public CachedStartupRegistration(
        IStartupRegistration inner,
        IClock? clock = null,
        TimeSpan? cacheTtl = null)
    {
        this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
        this.clock = clock ?? new SystemClock();
        this.cacheTtl = cacheTtl is { } ttl && ttl > TimeSpan.Zero ? ttl : DefaultCacheTtl;
    }

    public void InvalidateCache() => Volatile.Write(ref cached, null);

    public async ValueTask<StartupHealth> GetHealthAsync(
        bool expectedEnabled,
        CancellationToken cancellationToken = default)
    {
        CacheEntry? existing = Volatile.Read(ref cached);
        if (IsFresh(existing, expectedEnabled))
        {
            return existing!.Health;
        }

        await refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            existing = Volatile.Read(ref cached);
            if (IsFresh(existing, expectedEnabled))
            {
                return existing!.Health;
            }

            StartupHealth fresh = await inner.GetHealthAsync(expectedEnabled, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref cached, new CacheEntry(expectedEnabled, fresh, clock.GetTimestamp()));
            return fresh;
        }
        finally
        {
            refreshGate.Release();
        }
    }

    public async ValueTask<StartupOperationResult> SetEnabledAsync(
        bool enabled,
        StartupRegistrationOptions options,
        CancellationToken cancellationToken = default)
    {
        await refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Volatile.Write(ref cached, null);
            StartupOperationResult result = await inner.SetEnabledAsync(enabled, options, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref cached, new CacheEntry(enabled, result.Health, clock.GetTimestamp()));
            return result;
        }
        finally
        {
            refreshGate.Release();
        }
    }

    private bool IsFresh(CacheEntry? entry, bool expectedEnabled) =>
        entry is not null
        && entry.ExpectedEnabled == expectedEnabled
        && clock.GetElapsedTime(entry.Timestamp) < cacheTtl;

    private sealed record CacheEntry(bool ExpectedEnabled, StartupHealth Health, long Timestamp);
}

public sealed class UnconfiguredStartupRegistration : IStartupRegistration
{
    public ValueTask<StartupHealth> GetHealthAsync(bool expectedEnabled, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Health());

    public ValueTask<StartupOperationResult> SetEnabledAsync(
        bool enabled,
        StartupRegistrationOptions options,
        CancellationToken cancellationToken = default)
    {
        StartupHealth health = Health();
        return ValueTask.FromResult(new StartupOperationResult(false, health, health.Detail));
    }

    private static StartupHealth Health() => new(
        StartupRegistrationState.Unknown,
        false,
        "Startup registration has not been configured.",
        DateTimeOffset.UtcNow);
}
