using System.IO;
using System.Text;
using System.Text.Json;

namespace ChargePilot.App;

public sealed class UiPreferencesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly int[] RetryDelaysMilliseconds = { 20, 40, 80, 160, 320 };

    private readonly object saveGate = new();
    private UiPreferences? pendingSave;
    private Task? activeSaveWorker;

    public UiPreferencesStore(string? customPath = null)
    {
        Path = string.IsNullOrWhiteSpace(customPath)
            ? System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ChargePilot",
                "ui-preferences.json")
            : System.IO.Path.GetFullPath(customPath);
    }

    public static UiPreferencesStore FromDataRoot(string? dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            return new UiPreferencesStore();
        }

        return new UiPreferencesStore(System.IO.Path.Combine(dataRoot, "ui-preferences.json"));
    }

    public string Path { get; }

    public string? LastLoadMigration { get; private set; }

    public UiPreferences Load()
    {
        LastLoadMigration = null;
        try
        {
            if (!File.Exists(Path))
            {
                return new UiPreferences();
            }

            string rawJson = ReadTextWithRetry(Path);
            using JsonDocument document = JsonDocument.Parse(rawJson);
            if (TryGetPropertyIgnoreCase(document.RootElement, "preferences", out JsonElement preferencesElement)
                && preferencesElement.ValueKind == JsonValueKind.Object)
            {
                UiPreferencesFile? file = JsonSerializer.Deserialize<UiPreferencesFile>(rawJson, JsonOptions);
                if (file is null || file.SchemaVersion > UiPreferencesFile.CurrentSchemaVersion)
                {
                    return new UiPreferences();
                }

                UiPreferences versionedPreferences = file.Preferences ?? new UiPreferences();
                if (NeedsLocalPreferenceMigration(preferencesElement)
                    || file.SchemaVersion < UiPreferencesFile.CurrentSchemaVersion)
                {
                    LastLoadMigration = "Migrated local UI preferences to schema 2.";
                    Save(versionedPreferences);
                }

                return versionedPreferences;
            }

            // Legacy flat preference record without envelope. Preserve it and
            // atomically upgrade the file to schema 2.
            UiPreferences legacyPreferences = JsonSerializer.Deserialize<UiPreferences>(rawJson, JsonOptions)
                ?? new UiPreferences();
            LastLoadMigration = "Migrated legacy UI preferences to schema 2.";
            Save(legacyPreferences);
            return legacyPreferences;
        }
        catch
        {
            return new UiPreferences();
        }
    }

    public void Save(UiPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        lock (saveGate)
        {
            pendingSave = preferences;
            if (activeSaveWorker is { IsCompleted: false })
            {
                return;
            }

            activeSaveWorker = Task.Run(ProcessPendingSaves);
        }
    }

    public void SaveImmediate(UiPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        Flush(TimeSpan.FromSeconds(2));
        SaveCore(preferences);
    }

    public void Flush(TimeSpan timeout)
    {
        Task? worker;
        lock (saveGate)
        {
            worker = activeSaveWorker;
        }

        if (worker is null)
        {
            return;
        }

        try
        {
            worker.Wait(timeout);
        }
        catch
        {
            // Cosmetic preference flush must never block application shutdown.
        }
    }

    private void ProcessPendingSaves()
    {
        while (true)
        {
            UiPreferences? next;
            lock (saveGate)
            {
                next = pendingSave;
                pendingSave = null;
                if (next is null)
                {
                    return;
                }
            }

            SaveCore(next);
        }
    }

    private void SaveCore(UiPreferences preferences)
    {
        string? temporaryPath = null;
        try
        {
            string? directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            UiPreferencesFile file = new(UiPreferencesFile.CurrentSchemaVersion, preferences);
            string serialized = JsonSerializer.Serialize(file, JsonOptions);

            for (int attempt = 0; attempt <= RetryDelaysMilliseconds.Length; attempt++)
            {
                temporaryPath = $"{Path}.tmp-{Guid.NewGuid():N}";
                try
                {
                    File.WriteAllText(temporaryPath, serialized, Utf8NoBom);
                    if (File.Exists(Path))
                    {
                        File.Replace(temporaryPath, Path, destinationBackupFileName: null, ignoreMetadataErrors: true);
                    }
                    else
                    {
                        File.Move(temporaryPath, Path, overwrite: true);
                    }

                    temporaryPath = null;
                    CleanupStaleTempFiles(directory, System.IO.Path.GetFileName(Path));
                    return;
                }
                catch (Exception exception) when (
                    (exception is IOException or UnauthorizedAccessException)
                    && attempt < RetryDelaysMilliseconds.Length)
                {
                    TryDeleteFile(temporaryPath);
                    temporaryPath = null;
                    Thread.Sleep(RetryDelaysMilliseconds[attempt]);
                }
            }
        }
        catch
        {
            // A cosmetic preference failure must never destabilize the Guardian UI.
        }
        finally
        {
            TryDeleteFile(temporaryPath);
        }
    }

    private static string ReadTextWithRetry(string path)
    {
        for (int attempt = 0; attempt <= RetryDelaysMilliseconds.Length; attempt++)
        {
            try
            {
                using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return reader.ReadToEnd();
            }
            catch (Exception exception) when (
                (exception is IOException or UnauthorizedAccessException)
                && attempt < RetryDelaysMilliseconds.Length)
            {
                Thread.Sleep(RetryDelaysMilliseconds[attempt]);
            }
        }

        return File.ReadAllText(path);
    }

    private static void CleanupStaleTempFiles(string? directory, string fileName)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return;
        }

        try
        {
            // Clean up any historical File.Replace RF*.TMP artifacts left behind by earlier runs.
            foreach (string stale in Directory.EnumerateFiles(directory, $"{fileName}~RF*.TMP"))
            {
                TryDeleteFile(stale);
            }
        }
        catch
        {
            // Best-effort cleanup only.
        }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup only.
        }
    }

    private static bool TryGetPropertyIgnoreCase(
        JsonElement element,
        string propertyName,
        out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static bool NeedsLocalPreferenceMigration(JsonElement preferences) =>
        !TryGetPropertyIgnoreCase(preferences, nameof(UiPreferences.SilentStartup), out _)
        || !TryGetPropertyIgnoreCase(preferences, nameof(UiPreferences.NotificationsEnabled), out _)
        || !TryGetPropertyIgnoreCase(preferences, nameof(UiPreferences.AppStartedNotification), out _);
}
