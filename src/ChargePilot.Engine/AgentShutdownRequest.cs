using System.Globalization;

namespace ChargePilot.Engine;

internal static class AgentShutdownRequest
{
    private static readonly int[] DeleteRetryDelaysMs = [20, 40, 80, 160];
    private static string? configuredRoot;

    public static void Configure(string root)
    {
        configuredRoot = root;
    }

    public static void Clear(string? root = null)
    {
        string path = ResolvePath(root);
        _ = TryDeleteWithRetry(path);
    }

    public static void Mark(string? root = null)
    {
        string resolvedRoot = root ?? configuredRoot ?? ChargePilotPaths.GetRoot();
        Directory.CreateDirectory(resolvedRoot);
        File.WriteAllText(
            ChargePilotPaths.GetShutdownRequestPath(resolvedRoot),
            DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
    }

    public static bool Consume(string? root = null)
    {
        string path = ResolvePath(root);
        if (!File.Exists(path))
        {
            return false;
        }

        // The intentional shutdown marker exists. Retry deletion to tolerate
        // transient Windows Defender locks, and STILL treat the marker as
        // consumed even if deletion cannot complete so the supervisor never
        // respawns the Agent immediately after explicit user Exit.
        _ = TryDeleteWithRetry(path);
        return true;
    }

    private static string ResolvePath(string? root) =>
        ChargePilotPaths.GetShutdownRequestPath(root ?? configuredRoot ?? ChargePilotPaths.GetRoot());

    private static bool TryDeleteWithRetry(string path)
    {
        for (int attempt = 0; attempt <= DeleteRetryDelaysMs.Length; attempt++)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == DeleteRetryDelaysMs.Length)
                {
                    return false;
                }

                Thread.Sleep(DeleteRetryDelaysMs[attempt]);
            }
        }

        return false;
    }
}
