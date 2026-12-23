using System.Diagnostics;
using System.Globalization;

namespace ChargePilot.Lenovo.PowerBattery;

internal sealed record PowerBatteryInstallationCandidate(
    string AbsolutePath,
    string? FileVersion,
    bool IsCompatible,
    string? Detail = null,
    Version? NumericVersion = null,
    PowerBatteryInspection? Inspection = null);

internal static class PowerBatteryInstallation
{
    public static string LocateSingleInstalledDll() =>
        LocateSingleInstalledInspection().AbsolutePath;

    internal static PowerBatteryInspection LocateSingleInstalledInspection()
    {
        string root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Lenovo",
            "Vantage",
            "Addins",
            "IdeaNotebookAddin");

        if (!Directory.Exists(root))
        {
            throw new FileNotFoundException("The Lenovo IdeaNotebookAddin directory was not found.", root);
        }

        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive,
        };

        string[] candidatePaths = Directory
            .EnumerateFiles(root, "PowerBattery.dll", enumerationOptions)
            .Select(Path.GetFullPath)
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        PowerBatteryInstallationCandidate[] candidates = candidatePaths
            .Select(InspectCandidate)
            .ToArray();

        PowerBatteryInstallationCandidate selected = SelectBestCandidateEntry(candidates);
        return selected.Inspection ?? PowerBatteryInspector.Inspect(selected.AbsolutePath);
    }

    internal static string SelectBestCandidate(
        IEnumerable<PowerBatteryInstallationCandidate> candidates) =>
        SelectBestCandidateEntry(candidates).AbsolutePath;

    internal static PowerBatteryInstallationCandidate SelectBestCandidateEntry(
        IEnumerable<PowerBatteryInstallationCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        PowerBatteryInstallationCandidate[] available = candidates
            .Where(static candidate => candidate is not null)
            .OrderBy(static candidate => candidate.AbsolutePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (available.Length == 0)
        {
            throw new FileNotFoundException(
                "No installed Lenovo PowerBattery.dll was found under IdeaNotebookAddin.");
        }

        PowerBatteryInstallationCandidate[] compatible = available
            .Where(static candidate => candidate.IsCompatible)
            .ToArray();

        if (compatible.Length == 0)
        {
            throw new InvalidOperationException(
                "No compatible Lenovo PowerBattery.dll candidate was found. "
                + $"Candidates: {DescribeCandidates(available)}");
        }

        if (compatible.Length == 1)
        {
            return compatible[0];
        }

        var versioned = compatible
            .Select(candidate =>
            {
                Version? parsed = candidate.NumericVersion ?? TryParseFileVersion(candidate.FileVersion);
                return (Candidate: candidate, HasVersion: parsed is not null, Version: parsed);
            })
            .Where(static item => item.HasVersion)
            .OrderByDescending(static item => item.Version)
            .ToArray();

        if (versioned.Length > 0)
        {
            Version highestVersion = versioned[0].Version!;
            var newest = versioned
                .Where(item => item.Version!.CompareTo(highestVersion) == 0)
                .ToArray();
            if (newest.Length == 1)
            {
                return newest[0].Candidate;
            }
        }

        throw new InvalidOperationException(
            "Ambiguous Lenovo PowerBattery.dll resolution: multiple compatible candidates "
            + "share the highest or no usable file version. "
            + $"Candidates: {DescribeCandidates(compatible)}");
    }

    internal static Version? TryParseFileVersion(string? fileVersion)
    {
        if (string.IsNullOrWhiteSpace(fileVersion))
        {
            return null;
        }

        string trimmed = fileVersion.Trim();
        if (Version.TryParse(trimmed, out Version? direct))
        {
            return NormalizeVersion(direct);
        }

        // Handle Windows resource versions formatted with commas ("1, 0, 13, 41")
        // or trailing build metadata ("1.0.13.41 (build 9)").
        var parts = new List<int>(4);
        int index = 0;
        while (index < trimmed.Length && parts.Count < 4)
        {
            while (index < trimmed.Length && (trimmed[index] is '.' or ',' or ' ' or '\t'))
            {
                index++;
            }

            int start = index;
            while (index < trimmed.Length && char.IsDigit(trimmed[index]))
            {
                index++;
            }

            if (index == start)
            {
                break;
            }

            if (!int.TryParse(trimmed[start..index], NumberStyles.None, CultureInfo.InvariantCulture, out int part))
            {
                break;
            }

            parts.Add(part);
        }

        return parts.Count switch
        {
            >= 4 => new Version(parts[0], parts[1], parts[2], parts[3]),
            3 => new Version(parts[0], parts[1], parts[2], 0),
            2 => new Version(parts[0], parts[1], 0, 0),
            _ => null,
        };
    }

    private static Version NormalizeVersion(Version version) => new(
        Math.Max(0, version.Major),
        Math.Max(0, version.Minor),
        Math.Max(0, version.Build),
        Math.Max(0, version.Revision));

    private static PowerBatteryInstallationCandidate InspectCandidate(string path)
    {
        try
        {
            PowerBatteryInspection inspection = PowerBatteryInspector.Inspect(path);
            return new PowerBatteryInstallationCandidate(
                path,
                inspection.FileVersion,
                inspection.IsCompatible,
                inspection.IsCompatible
                    ? null
                    : $"x64={inspection.Architecture}, signature={inspection.SignatureStatus}, signer={inspection.Signer}, required exports incomplete",
                inspection.NumericVersion,
                inspection);
        }
        catch (Exception exception) when (IsCandidateInspectionFailure(exception))
        {
            return new PowerBatteryInstallationCandidate(
                path,
                TryReadFileVersionSafe(path, out Version? numericVersion),
                IsCompatible: false,
                Detail: exception.Message,
                NumericVersion: numericVersion);
        }
    }

    private static string? TryReadFileVersionSafe(string path, out Version? numericVersion)
    {
        try
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
            numericVersion = PowerBatteryInspector.ToNumericVersion(info);
            return info.FileVersion;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            numericVersion = null;
            return null;
        }
    }

    private static bool IsCandidateInspectionFailure(Exception exception) => exception is
        IOException
        or UnauthorizedAccessException
        or InvalidDataException
        or BadImageFormatException
        or System.ComponentModel.Win32Exception
        or System.Security.Cryptography.CryptographicException;

    private static string DescribeCandidates(IEnumerable<PowerBatteryInstallationCandidate> candidates) =>
        string.Join(
            "; ",
            candidates.Select(static candidate =>
                $"{candidate.AbsolutePath} (version {candidate.FileVersion ?? "unknown"}; "
                + $"{candidate.Detail ?? (candidate.IsCompatible ? "compatible" : "incompatible")})"));
}
