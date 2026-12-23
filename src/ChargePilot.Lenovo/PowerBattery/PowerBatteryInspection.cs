using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ChargePilot.Lenovo.PowerBattery;

internal sealed record NearbyDll(string Name, string? Version);

internal sealed record PowerBatteryInspection(
    string AbsolutePath,
    string? FileVersion,
    string Architecture,
    string Sha256,
    string Signer,
    string SignatureStatus,
    IReadOnlyDictionary<string, bool> RequiredExports,
    IReadOnlyList<string> ImportedModules,
    IReadOnlyList<NearbyDll> NearbyDlls,
    Version? NumericVersion = null)
{
    public bool IsCompatible
    {
        get
        {
            if (Architecture != "x64"
                || SignatureStatus != "Valid"
                || !PowerBatteryInspector.IsTrustedLenovoSigner(Signer))
            {
                return false;
            }

            bool hasCtor = RequiredExports.TryGetValue(PowerBatteryExports.Constructor, out bool ctor) && ctor;
            bool hasDtor = RequiredExports.TryGetValue(PowerBatteryExports.Destructor, out bool dtor) && dtor;
            bool hasGetter = RequiredExports.TryGetValue(PowerBatteryExports.GetChargingMode, out bool getter) && getter;
            bool hasPrimarySetter = RequiredExports.TryGetValue(PowerBatteryExports.SetChargingMode, out bool primary) && primary;
            bool hasFallbackSetter = RequiredExports.TryGetValue(PowerBatteryExports.SetChargingModeFallback, out bool fallback) && fallback;

            return hasCtor && hasDtor && hasGetter && (hasPrimarySetter || hasFallbackSetter);
        }
    }
}

internal static class PowerBatteryExports
{
    public const string Constructor = "??0CChargingMode@PowerBattery@@QEAA@XZ";
    public const string Destructor = "??1CChargingMode@PowerBattery@@QEAA@XZ";
    public const string GetChargingMode = "?GetChargingMode@CChargingMode@PowerBattery@@QEBAHXZ";
    public const string SetChargingMode = "?SetChargingMode@CChargingMode@PowerBattery@@QEBAHH@Z";
    public const string SetChargingModeFallback = "?SetChargingMode@CChargingMode@PowerBattery@@QEBAHH_N@Z";

    public static readonly string[] InspectionExports =
    [
        Constructor,
        Destructor,
        GetChargingMode,
        SetChargingMode,
        SetChargingModeFallback,
    ];
}

internal static class PowerBatteryInspector
{
    public static PowerBatteryInspection Inspect(string path)
    {
        string absolutePath = Path.GetFullPath(path);
        byte[] fileBytes = File.ReadAllBytes(absolutePath);
        PortableExecutableImage image = PortableExecutableImageReader.Read(fileBytes);
        FileVersionInfo versionInfo = FileVersionInfo.GetVersionInfo(absolutePath);
        Version? numericVersion = ToNumericVersion(versionInfo);
        var exports = PowerBatteryExports.InspectionExports.ToDictionary(
            static name => name,
            name => image.Exports.Contains(name),
            StringComparer.Ordinal);

        return new PowerBatteryInspection(
            absolutePath,
            versionInfo.FileVersion,
            image.Architecture,
            Convert.ToHexString(SHA256.HashData(fileBytes)),
            ReadSigner(absolutePath),
            AuthenticodeVerifier.Verify(absolutePath),
            exports,
            image.Imports,
            ReadNearbyDlls(absolutePath),
            numericVersion);
    }

    internal static bool IsTrustedLenovoSigner(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            return false;
        }

        foreach ((string key, string value) in ParseDistinguishedName(subject))
        {
            if (string.Equals(key, "O", StringComparison.OrdinalIgnoreCase)
                && StartsWithLenovoToken(value))
            {
                return true;
            }
        }

        return false;
    }

    internal static Version? ToNumericVersion(FileVersionInfo versionInfo)
    {
        if (versionInfo.FileMajorPart == 0
            && versionInfo.FileMinorPart == 0
            && versionInfo.FileBuildPart == 0
            && versionInfo.FilePrivatePart == 0)
        {
            return null;
        }

        return new Version(
            versionInfo.FileMajorPart,
            versionInfo.FileMinorPart,
            versionInfo.FileBuildPart,
            versionInfo.FilePrivatePart);
    }

    private static bool StartsWithLenovoToken(string value)
    {
        string trimmed = value.Trim();
        if (!trimmed.StartsWith("Lenovo", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (trimmed.Length == "Lenovo".Length)
        {
            return true;
        }

        char next = trimmed["Lenovo".Length];
        return !char.IsLetterOrDigit(next);
    }

    private static IEnumerable<(string Key, string Value)> ParseDistinguishedName(string subject)
    {
        bool inQuotes = false;
        int segmentStart = 0;
        for (int index = 0; index <= subject.Length; index++)
        {
            if (index < subject.Length && subject[index] == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (index < subject.Length && (subject[index] != ',' || inQuotes))
            {
                continue;
            }

            string segment = subject[segmentStart..index].Trim();
            segmentStart = index + 1;
            int equalsIndex = segment.IndexOf('=');
            if (equalsIndex <= 0 || equalsIndex >= segment.Length - 1)
            {
                continue;
            }

            string key = segment[..equalsIndex].Trim();
            string value = segment[(equalsIndex + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                value = value[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal);
            }

            yield return (key, value);
        }
    }

    private static string ReadSigner(string path)
    {
        try
        {
            using X509Certificate rawCertificate = X509Certificate.CreateFromSignedFile(path);
            using var certificate = new X509Certificate2(rawCertificate);
            return certificate.Subject;
        }
        catch (CryptographicException)
        {
            return "Unavailable";
        }
    }

    private static IReadOnlyList<NearbyDll> ReadNearbyDlls(string path)
    {
        string directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("PowerBattery.dll has no parent directory.");

        return Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly)
            .Where(candidate => !string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase))
            .Select(candidate => new NearbyDll(
                Path.GetFileName(candidate),
                TryReadFileVersion(candidate)))
            .OrderBy(static item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string? TryReadFileVersion(string path)
    {
        try
        {
            return FileVersionInfo.GetVersionInfo(path).FileVersion;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

internal static class AuthenticodeVerifier
{
    private const uint WtdUiNone = 2;
    private const uint WtdRevokeNone = 0;
    private const uint WtdRevokeWholeChain = 1;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionIgnore = 0;
    private const uint WtdCacheOnlyUrlRetrieval = 0x00001000;
    private const int CertERevocationFailure = unchecked((int)0x800B010E);

    private static readonly Guid Action = new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");

    public static string Verify(string path)
    {
        // First verify the chain against the local revocation cache so known
        // revoked certificates are rejected without stalling offline laptops.
        int status = VerifyCore(path, WtdRevokeWholeChain, WtdCacheOnlyUrlRetrieval);
        if (status == CertERevocationFailure)
        {
            // When offline with no cached CRL/OCSP, fall back to offline chain
            // signature verification (CERT_E_REVOKED 0x800B010C is never bypassed).
            status = VerifyCore(path, WtdRevokeNone, providerFlags: 0);
        }

        return status == 0 ? "Valid" : $"Invalid (0x{unchecked((uint)status):X8})";
    }

    private static int VerifyCore(string path, uint revocationChecks, uint providerFlags)
    {
        IntPtr filePathPointer = IntPtr.Zero;
        IntPtr fileInfoPointer = IntPtr.Zero;
        IntPtr trustDataPointer = IntPtr.Zero;
        try
        {
            filePathPointer = Marshal.StringToHGlobalUni(path);
            var fileInfo = new WinTrustFileInfo(filePathPointer);
            fileInfoPointer = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
            Marshal.StructureToPtr(fileInfo, fileInfoPointer, fDeleteOld: false);

            var trustData = new WinTrustData(fileInfoPointer, revocationChecks, providerFlags);
            trustDataPointer = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustData>());
            Marshal.StructureToPtr(trustData, trustDataPointer, fDeleteOld: false);

            Guid action = Action;
            return WinVerifyTrust(IntPtr.Zero, ref action, trustDataPointer);
        }
        finally
        {
            if (trustDataPointer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(trustDataPointer);
            }

            if (fileInfoPointer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(fileInfoPointer);
            }

            if (filePathPointer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(filePathPointer);
            }
        }
    }

    [DllImport("wintrust.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid actionId, IntPtr trustData);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustFileInfo
    {
        public WinTrustFileInfo(IntPtr filePathPointer)
        {
            StructureSize = (uint)Marshal.SizeOf<WinTrustFileInfo>();
            FilePath = filePathPointer;
            FileHandle = IntPtr.Zero;
            KnownSubject = IntPtr.Zero;
        }

        public uint StructureSize;
        public IntPtr FilePath;
        public IntPtr FileHandle;
        public IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public WinTrustData(IntPtr fileInfo, uint revocationChecks, uint providerFlags)
        {
            StructureSize = (uint)Marshal.SizeOf<WinTrustData>();
            PolicyCallbackData = IntPtr.Zero;
            SipClientData = IntPtr.Zero;
            UiChoice = WtdUiNone;
            RevocationChecks = revocationChecks;
            UnionChoice = WtdChoiceFile;
            FileInfo = fileInfo;
            StateAction = WtdStateActionIgnore;
            StateData = IntPtr.Zero;
            UrlReference = IntPtr.Zero;
            ProviderFlags = providerFlags;
            UiContext = 0;
            SignatureSettings = IntPtr.Zero;
        }

        public uint StructureSize;
        public IntPtr PolicyCallbackData;
        public IntPtr SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public IntPtr FileInfo;
        public uint StateAction;
        public IntPtr StateData;
        public IntPtr UrlReference;
        public uint ProviderFlags;
        public uint UiContext;
        public IntPtr SignatureSettings;
    }
}
