using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;

namespace ChargePilot.Setup;

internal static class Program
{
    private const string PayloadResourceName = "ChargePilot.Setup.Payload.zip";
    private const string SingleInstanceMutexName = @"Local\ChargePilot.Setup.v1";

    [STAThread]
    private static int Main(string[] args)
    {
        SetupParseResult parsed = SetupOptionsParser.Parse(args);
        if (!parsed.IsValid)
        {
            bool requestedSilent = args.Any(static a =>
                a.Equals("--silent", StringComparison.OrdinalIgnoreCase)
                || a.Equals("/s", StringComparison.OrdinalIgnoreCase)
                || a.Equals("-s", StringComparison.OrdinalIgnoreCase));
            ReportFailure(parsed.Error!, silent: requestedSilent, logPath: null);
            return 2;
        }

        SetupOptions options = parsed.Options;
        if (parsed.ShowHelp)
        {
            if (options.Silent)
            {
                Console.Out.WriteLine(SetupOptionsParser.UsageText);
            }
            else
            {
                NativeDialogs.ShowInfo("ChargePilot Setup", SetupOptionsParser.UsageText);
            }

            return 0;
        }

        using var setupMutex = new Mutex(initiallyOwned: true, name: SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            const string alreadyRunning = "ChargePilot Setup is already running. Wait for the current installation to finish.";
            if (options.Silent)
            {
                Console.Error.WriteLine(alreadyRunning);
            }
            else
            {
                NativeDialogs.ShowWarning("ChargePilot Setup", alreadyRunning);
            }

            return 3;
        }

        string version = GetSetupVersion();
        using Stream? payloadStream = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResourceName);
        if (payloadStream is null)
        {
            const string missingPayload =
                "This developer build of ChargePilot.Setup does not contain an embedded release payload.\n\n" +
                "Run scripts\\package-release.ps1 to build a distributable ChargePilot-Setup executable.";
            ReportFailure(missingPayload, options.Silent, logPath: null);
            return 1;
        }

        if (!options.Silent)
        {
            string targetNote = string.IsNullOrWhiteSpace(options.InstallRoot)
                ? "for the current Windows user"
                : $"to {options.InstallRoot}";
            DialogResultChoice confirmation = NativeDialogs.ConfirmYesNo(
                $"Install ChargePilot {version}",
                $"Install ChargePilot {version} (Intelligent Battery Guardian) {targetNote}?");
            if (confirmation != DialogResultChoice.Yes)
            {
                return 2;
            }
        }

        string extractionRoot = Path.Combine(Path.GetTempPath(), $"ChargePilot.Setup.{Guid.NewGuid():N}");
        NativeProgressWindow? progress = null;
        try
        {
            if (!options.Silent)
            {
                progress = NativeProgressWindow.TryStart(
                    $"Installing ChargePilot {version}",
                    "Extracting installation payload...");
            }

            Directory.CreateDirectory(extractionRoot);
            using (var archive = new ZipArchive(payloadStream, ZipArchiveMode.Read, leaveOpen: false))
            {
                archive.ExtractToDirectory(extractionRoot);
            }

            string installer = Path.Combine(extractionRoot, "installer", "Install-ChargePilot.ps1");
            string publishRoot = Path.Combine(extractionRoot, "publish");
            if (!File.Exists(installer) || !Directory.Exists(publishRoot))
            {
                throw new InvalidOperationException("The embedded setup payload is incomplete.");
            }

            progress?.UpdateStatus("Installing ChargePilot and updating shortcuts...");

            (int exitCode, string stdout, string stderr) = RunInstaller(installer, publishRoot, extractionRoot, options);
            if (exitCode != 0)
            {
                string logPath = WriteFailureLog(version, options, exitCode, stdout, stderr);
                string summary = ExtractPrimaryError(stderr, stdout, exitCode);
                progress?.Dispose();
                progress = null;
                ReportFailure(summary, options.Silent, logPath);
                return 1;
            }

            progress?.Dispose();
            progress = null;

            if (!options.Silent)
            {
                NativeDialogs.ShowInfo(
                    "ChargePilot installed",
                    $"ChargePilot {version} was installed for the current Windows user.");
            }

            return 0;
        }
        catch (Exception exception)
        {
            progress?.Dispose();
            progress = null;
            ReportFailure(exception.Message, options.Silent, logPath: null);
            return 1;
        }
        finally
        {
            progress?.Dispose();
            TryDeleteDirectory(extractionRoot);
        }
    }

    private static (int ExitCode, string Stdout, string Stderr) RunInstaller(
        string installerPath,
        string publishRoot,
        string workingDirectory,
        SetupOptions options)
    {
        string powershell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32",
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");

        var startInfo = new ProcessStartInfo
        {
            FileName = powershell,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(installerPath);
        startInfo.ArgumentList.Add("-SourceRoot");
        startInfo.ArgumentList.Add(publishRoot);
        startInfo.ArgumentList.Add("-SkipConfirmation");

        if (!string.IsNullOrWhiteSpace(options.InstallRoot))
        {
            startInfo.ArgumentList.Add("-InstallRoot");
            startInfo.ArgumentList.Add(options.InstallRoot);
        }

        if (!string.IsNullOrWhiteSpace(options.DataRoot))
        {
            startInfo.ArgumentList.Add("-UserDataRoot");
            startInfo.ArgumentList.Add(options.DataRoot);
        }

        if (options.NoLaunch)
        {
            startInfo.ArgumentList.Add("-NoLaunch");
        }

        if (options.NoStartup)
        {
            startInfo.ArgumentList.Add("-NoStartup");
        }

        if (options.EnableStartup)
        {
            startInfo.ArgumentList.Add("-EnableStartup");
        }

        if (options.AllowDowngrade)
        {
            startInfo.ArgumentList.Add("-AllowDowngrade");
        }

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Windows PowerShell could not be started.");

        // Drain stdout and stderr concurrently before WaitForExit to prevent pipe deadlocks.
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        Task.WaitAll(stdoutTask, stderrTask);

        return (process.ExitCode, stdoutTask.Result, stderrTask.Result);
    }

    private static string WriteFailureLog(
        string version,
        SetupOptions options,
        int exitCode,
        string stdout,
        string stderr)
    {
        string timestamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string logPath = Path.Combine(Path.GetTempPath(), $"ChargePilot-Setup-{timestamp}.log");
        var builder = new StringBuilder();
        builder.AppendLine($"ChargePilot Setup {version} failure log");
        builder.AppendLine($"TimestampUtc: {DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)}");
        builder.AppendLine($"ExitCode: {exitCode.ToString(CultureInfo.InvariantCulture)}");
        builder.AppendLine($"InstallRoot: {options.InstallRoot ?? "(default)"}");
        builder.AppendLine($"DataRoot: {options.DataRoot ?? "(default)"}");
        builder.AppendLine($"Options: Silent={options.Silent}, NoLaunch={options.NoLaunch}, NoStartup={options.NoStartup}, EnableStartup={options.EnableStartup}, AllowDowngrade={options.AllowDowngrade}");
        builder.AppendLine();
        builder.AppendLine("=== STDERR ===");
        builder.AppendLine(string.IsNullOrWhiteSpace(stderr) ? "(empty)" : stderr.TrimEnd());
        builder.AppendLine();
        builder.AppendLine("=== STDOUT ===");
        builder.AppendLine(string.IsNullOrWhiteSpace(stdout) ? "(empty)" : stdout.TrimEnd());

        try
        {
            File.WriteAllText(logPath, builder.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return logPath;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ExtractPrimaryError(string stderr, string stdout, int exitCode)
    {
        foreach (string source in new[] { stderr, stdout })
        {
            if (string.IsNullOrWhiteSpace(source))
            {
                continue;
            }

            foreach (string rawLine in source.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (line.Length == 0
                    || line.StartsWith("At ", StringComparison.Ordinal)
                    || line.StartsWith('+')
                    || line.StartsWith("CategoryInfo", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("FullyQualifiedErrorId", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return line.Length > 320 ? line[..320] + "..." : line;
            }
        }

        return $"ChargePilot installation failed with exit code {exitCode.ToString(CultureInfo.InvariantCulture)}.";
    }

    private static void ReportFailure(string message, bool silent, string? logPath)
    {
        string fullMessage = string.IsNullOrWhiteSpace(logPath)
            ? message
            : $"{message}\n\nDetails were saved to:\n{logPath}";

        if (silent)
        {
            Console.Error.WriteLine(fullMessage);
        }
        else
        {
            NativeDialogs.ShowError("ChargePilot setup failed", fullMessage);
        }
    }

    private static string GetSetupVersion()
    {
        Version? version = Assembly.GetExecutingAssembly().GetName().Version;
        if (version is null)
        {
            return "0.3.0";
        }

        return $"{version.Major.ToString(CultureInfo.InvariantCulture)}.{version.Minor.ToString(CultureInfo.InvariantCulture)}.{version.Build.ToString(CultureInfo.InvariantCulture)}";
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Setup owns no persistent state beyond this temporary extraction directory.
        }
    }
}
