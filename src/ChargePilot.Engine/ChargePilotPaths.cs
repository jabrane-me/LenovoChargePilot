namespace ChargePilot.Engine;

public static class ChargePilotPaths
{
    public static string GetRoot(string? configuredRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredRoot))
        {
            string resolved = Path.GetFullPath(configuredRoot).TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
            string pathRoot = Path.GetPathRoot(resolved)?.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar)
                ?? string.Empty;
            if (!string.Equals(Path.GetFileName(resolved), "ChargePilot", StringComparison.OrdinalIgnoreCase)
                || string.Equals(resolved, pathRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    "The Agent data root must be a dedicated ChargePilot directory.",
                    nameof(configuredRoot));
            }

            return resolved;
        }

        string localApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localApplicationData))
        {
            throw new InvalidOperationException("Windows LocalApplicationData is unavailable.");
        }

        return Path.Combine(localApplicationData, "ChargePilot");
    }

    public static string GetSettingsPath(string root) => Path.Combine(root, "settings.json");

    public static string GetRuntimeStatePath(string root) => Path.Combine(root, "runtime-state.json");

    public static string GetLogDirectory(string root) => Path.Combine(root, "logs");

    public static string GetShutdownRequestPath(string root) => Path.Combine(root, "agent-stop-requested.marker");
}
