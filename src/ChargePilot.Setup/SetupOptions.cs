namespace ChargePilot.Setup;

internal sealed record SetupOptions(
    bool Silent,
    bool NoLaunch,
    bool NoStartup,
    bool EnableStartup,
    bool AllowDowngrade,
    string? InstallRoot,
    string? DataRoot);

internal sealed record SetupParseResult(
    SetupOptions Options,
    bool ShowHelp,
    string? Error)
{
    public bool IsValid => Error is null;
}

internal static class SetupOptionsParser
{
    public const string UsageText =
        """
        ChargePilot Setup — Per-User Installer Bootstrapper

        Usage:
          ChargePilot-Setup.exe [options]

        Options:
          --silent, /S             Run unattended without dialogs (preserves existing startup preference)
          --no-launch              Install without launching ChargePilot afterward
          --no-startup             Disable Windows startup registration
          --enable-startup         Enable Windows startup registration
          --install-root <path>    Install into a custom ChargePilot directory
          --data-root <path>       Store user data in a custom ChargePilot directory
          --allow-downgrade        Permit installing an older version over a newer install
          --help, -?, /?           Show this help message
        """;

    public static SetupParseResult Parse(IReadOnlyList<string> args)
    {
        bool silent = false;
        bool noLaunch = false;
        bool noStartup = false;
        bool enableStartup = false;
        bool allowDowngrade = false;
        bool showHelp = false;
        string? installRoot = null;
        string? dataRoot = null;

        for (int i = 0; i < args.Count; i++)
        {
            string raw = args[i].Trim();
            if (raw.Length == 0)
            {
                continue;
            }

            if (TryMatchValueOption(args, ref i, raw, "--install-root", out string? parsedInstallRoot, out string? installError))
            {
                if (installError is not null)
                {
                    return Invalid(installError);
                }

                installRoot = parsedInstallRoot;
                continue;
            }

            if (TryMatchValueOption(args, ref i, raw, "--data-root", out string? parsedDataRoot, out string? dataError))
            {
                if (dataError is not null)
                {
                    return Invalid(dataError);
                }

                dataRoot = parsedDataRoot;
                continue;
            }

            switch (raw.ToLowerInvariant())
            {
                case "--silent":
                case "/s":
                case "-s":
                    silent = true;
                    break;
                case "--no-launch":
                    noLaunch = true;
                    break;
                case "--no-startup":
                    noStartup = true;
                    break;
                case "--enable-startup":
                    enableStartup = true;
                    break;
                case "--allow-downgrade":
                    allowDowngrade = true;
                    break;
                case "--help":
                case "-h":
                case "-?":
                case "/?":
                    showHelp = true;
                    break;
                default:
                    return Invalid($"Unknown setup option: '{raw}'. Use --help for supported options.");
            }
        }

        if (noStartup && enableStartup)
        {
            return Invalid("--no-startup and --enable-startup cannot be combined.");
        }

        return new SetupParseResult(
            new SetupOptions(
                Silent: silent,
                NoLaunch: noLaunch,
                NoStartup: noStartup,
                EnableStartup: enableStartup,
                AllowDowngrade: allowDowngrade,
                InstallRoot: installRoot,
                DataRoot: dataRoot),
            ShowHelp: showHelp,
            Error: null);
    }

    private static bool TryMatchValueOption(
        IReadOnlyList<string> args,
        ref int index,
        string raw,
        string optionName,
        out string? value,
        out string? error)
    {
        value = null;
        error = null;

        if (raw.Equals(optionName, StringComparison.OrdinalIgnoreCase))
        {
            if (index + 1 >= args.Count || string.IsNullOrWhiteSpace(args[index + 1]))
            {
                error = $"Option '{optionName}' requires a directory path.";
                return true;
            }

            index++;
            value = args[index].Trim();
            return true;
        }

        string prefix = optionName + "=";
        if (raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            string candidate = raw[prefix.Length..].Trim();
            if (string.IsNullOrWhiteSpace(candidate))
            {
                error = $"Option '{optionName}' requires a directory path.";
                return true;
            }

            value = candidate;
            return true;
        }

        return false;
    }

    private static SetupParseResult Invalid(string error) =>
        new(
            new SetupOptions(false, false, false, false, false, null, null),
            ShowHelp: false,
            Error: error);
}
