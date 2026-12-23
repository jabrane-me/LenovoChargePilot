using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using ChargePilot.Client;
using ChargePilot.Core;
using Microsoft.Win32.SafeHandles;

namespace ChargePilot.Engine;

/// <summary>
/// Owns the bounded restart policy used by the per-user logon task. The
/// supervisor never loads the Lenovo backend and never makes a mode decision;
/// it only starts the real Agent, assigns it to a kill-on-close Job Object,
/// waits for its exit code, and applies the persisted restart budget.
/// </summary>
public static class AgentSupervisor
{
    public static Task<int> RunAsync(
        string? configuredRoot = null,
        CancellationToken cancellationToken = default)
        => RunAsync(
            configuredRoot,
            cancellationToken,
            new SystemAgentProcessRunner());

    internal static async Task<int> RunAsync(
        string? configuredRoot,
        CancellationToken cancellationToken,
        IAgentProcessRunner processRunner,
        Func<CancellationToken, Task<AgentResponse?>>? existingAgentProbe = null,
        string? supervisorMutexName = null)
    {
        ArgumentNullException.ThrowIfNull(processRunner);

        if (!SingleInstanceGuard.TryAcquire(
                supervisorMutexName ?? PipeNameProvider.CurrentUserSupervisorMutexName,
                out SingleInstanceGuard? supervisorGuard))
        {
            Console.Error.WriteLine("ChargePilot.Agent supervisor is already running for the current user.");
            Console.Error.Flush();
            return 2;
        }

        using (supervisorGuard)
        {
            string root = ChargePilotPaths.GetRoot(configuredRoot);
            AgentShutdownRequest.Configure(root);
            AgentShutdownRequest.Clear(root);

            var settingsStore = new JsonSettingsStore(ChargePilotPaths.GetSettingsPath(root));
            GuardianSettings settings;
            try
            {
                (settings, _) = await settingsStore.LoadAsync(cancellationToken);
            }
            catch (Exception exception) when (IsSettingsLoadFailure(exception))
            {
                Console.Error.WriteLine($"ChargePilot.Agent supervisor could not load settings: {exception.Message}");
                Console.Error.Flush();
                return 1;
            }

            try
            {
                Func<CancellationToken, Task<AgentResponse?>> probe =
                    existingAgentProbe ?? TryPingExistingAgentAsync;
                AgentResponse? existingAgent = await probe(cancellationToken);
                if (existingAgent?.Success == true)
                {
                    return 0;
                }

                int restartCount = 0;
                while (!cancellationToken.IsCancellationRequested)
                {
                    AgentProcessRunResult run = await processRunner.RunAsync(root, cancellationToken);
                    if (AgentShutdownRequest.Consume(root))
                    {
                        return 0;
                    }

                    if (cancellationToken.IsCancellationRequested)
                    {
                        return 0;
                    }

                    // Reload settings before applying restart policy so user updates
                    // made while the Agent ran for days take effect without restarting
                    // the supervisor. Fall back to the last valid settings on error.
                    settings = await TryReloadSettingsAsync(settingsStore, settings, cancellationToken);

                    // A healthy Agent can legitimately run for days. Do not
                    // spend the whole bounded restart budget on separate
                    // incidents that happen after a stable runtime period.
                    if (run.Uptime >= StableRunThreshold(settings))
                    {
                        restartCount = 0;
                    }

                    // A second supervisor can race the first one during logon
                    // or repair. Treat the child collision as success when an
                    // Agent is now answering, instead of burning restart
                    // attempts and leaving Task Scheduler marked failed.
                    if (run.ExitCode == 2 && (await probe(cancellationToken))?.Success == true)
                    {
                        return 0;
                    }

                    if (restartCount >= settings.AgentMaximumRestartAttempts)
                    {
                        Console.Error.WriteLine(
                            $"ChargePilot.Agent {DescribeUnexpectedExit(run.ExitCode)}; the bounded restart budget " +
                            $"of {settings.AgentMaximumRestartAttempts} attempt(s) is exhausted.");
                        Console.Error.Flush();
                        return NormalizeUnexpectedExitCode(run.ExitCode);
                    }

                    restartCount++;
                    Console.Error.WriteLine(
                        $"ChargePilot.Agent {DescribeUnexpectedExit(run.ExitCode)}; restarting in " +
                        $"{settings.AgentRestartDelaySeconds} second(s), attempt {restartCount} of " +
                        $"{settings.AgentMaximumRestartAttempts}.");
                    Console.Error.Flush();
                    await Task.Delay(
                        TimeSpan.FromSeconds(settings.AgentRestartDelaySeconds),
                        cancellationToken);
                }

                return 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return 0;
            }
        }
    }

    internal static TimeSpan StableRunThreshold(GuardianSettings settings) =>
        TimeSpan.FromSeconds(Math.Max(1L, (long)settings.EngineHeartbeatSeconds * 2));

    internal static int NormalizeUnexpectedExitCode(int exitCode) => exitCode == 0 ? 1 : exitCode;

    private static async Task<GuardianSettings> TryReloadSettingsAsync(
        JsonSettingsStore settingsStore,
        GuardianSettings fallback,
        CancellationToken cancellationToken)
    {
        try
        {
            (GuardianSettings reloaded, _) = await settingsStore.LoadAsync(cancellationToken);
            return reloaded;
        }
        catch (Exception exception) when (IsSettingsLoadFailure(exception))
        {
            return fallback;
        }
    }

    private static bool IsSettingsLoadFailure(Exception exception) => exception is
        JsonException
        or InvalidDataException
        or InvalidGuardianSettingsException
        or IOException
        or UnauthorizedAccessException;

    private static string DescribeUnexpectedExit(int exitCode) => exitCode == 0
        ? "stopped cleanly without an intentional shutdown request"
        : $"exited with code {exitCode}";

    private static async Task<AgentResponse?> TryPingExistingAgentAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await new ChargePilotAgentClient().PingAsync(
                TimeSpan.FromSeconds(2),
                cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException or InvalidDataException)
        {
            return null;
        }
    }
}

internal sealed record AgentProcessRunResult(int ExitCode, TimeSpan Uptime);

internal interface IAgentProcessRunner
{
    Task<AgentProcessRunResult> RunAsync(string root, CancellationToken cancellationToken);
}

internal sealed class SystemAgentProcessRunner : IAgentProcessRunner
{
    private readonly IClock clock;

    public SystemAgentProcessRunner(IClock? clock = null)
    {
        this.clock = clock ?? new SystemClock();
    }

    public async Task<AgentProcessRunResult> RunAsync(string root, CancellationToken cancellationToken)
    {
        string executablePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("The Agent supervisor has no process path.");
        long startedTimestamp = clock.GetTimestamp();

        using SafeProcessJobObject? jobObject = OperatingSystem.IsWindows()
            ? SafeProcessJobObject.TryCreateKillOnClose()
            : null;

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(executablePath) ?? Environment.CurrentDirectory,
            },
        };
        process.StartInfo.ArgumentList.Add("--agent");
        process.StartInfo.ArgumentList.Add("--data-root");
        process.StartInfo.ArgumentList.Add(root);
        if (!process.Start())
        {
            throw new InvalidOperationException("The Agent supervisor could not start ChargePilot.Agent.");
        }

        if (OperatingSystem.IsWindows() && jobObject is not null)
        {
            jobObject.TryAssignProcess(process);
        }

        try
        {
            await process.WaitForExitAsync(cancellationToken);
            return new(process.ExitCode, clock.GetElapsedTime(startedTimestamp));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await TerminateChildGracefullyAsync(process);
            throw;
        }
    }

    private static async Task TerminateChildGracefullyAsync(Process process)
    {
        try
        {
            if (process.HasExited)
            {
                return;
            }

            try
            {
                _ = await new ChargePilotAgentClient().ShutdownAsync(
                    TimeSpan.FromSeconds(2),
                    CancellationToken.None);
            }
            catch
            {
                // Fall back to direct termination below if IPC is unavailable.
            }

            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                await process.WaitForExitAsync(grace.Token);
                return;
            }
            catch (OperationCanceledException)
            {
                // Proceed to kill below.
            }

            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Child exited concurrently.
        }
    }
}

/// <summary>
/// Anonymous Windows Job Object configured with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
/// so if the supervisor crashes or is terminated externally, Windows automatically
/// tears down the child Agent instead of leaving an orphan process.
/// </summary>
internal sealed class SafeProcessJobObject : SafeHandleZeroOrMinusOneIsInvalid
{
    private const int JobObjectExtendedLimitInformationClass = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;

    private SafeProcessJobObject(IntPtr handle)
        : base(ownsHandle: true)
    {
        SetHandle(handle);
    }

    [SupportedOSPlatform("windows")]
    public static SafeProcessJobObject? TryCreateKillOnClose()
    {
        IntPtr jobHandle = NativeMethods.CreateJobObjectW(IntPtr.Zero, null);
        if (jobHandle == IntPtr.Zero || jobHandle == new IntPtr(-1))
        {
            return null;
        }

        var job = new SafeProcessJobObject(jobHandle);
        var info = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = JobObjectLimitKillOnJobClose,
            },
        };

        int size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
        IntPtr infoPointer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, infoPointer, fDeleteOld: false);
            if (!NativeMethods.SetInformationJobObject(
                jobHandle,
                JobObjectExtendedLimitInformationClass,
                infoPointer,
                (uint)size))
            {
                job.Dispose();
                return null;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(infoPointer);
        }

        return job;
    }

    [SupportedOSPlatform("windows")]
    public void TryAssignProcess(Process process)
    {
        if (IsInvalid || IsClosed)
        {
            return;
        }

        try
        {
            _ = NativeMethods.AssignProcessToJobObject(handle, process.Handle);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            // Process exited early or host environment restricts nested jobs.
        }
    }

    protected override bool ReleaseHandle() => NativeMethods.CloseHandle(handle);

    [StructLayout(LayoutKind.Sequential)]
    internal struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        internal static extern IntPtr CreateJobObjectW(IntPtr jobAttributes, string? name);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetInformationJobObject(
            IntPtr jobHandle,
            int infoClass,
            IntPtr info,
            uint infoLength);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool AssignProcessToJobObject(IntPtr jobHandle, IntPtr processHandle);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseHandle(IntPtr handle);
    }
}
