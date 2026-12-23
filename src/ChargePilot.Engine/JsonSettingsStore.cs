using System.Text.Json;
using System.Text.Json.Serialization;
using ChargePilot.Core;

namespace ChargePilot.Engine;

public sealed record SettingsFile(
    int SchemaVersion,
    int SettingsRevision,
    GuardianSettings Settings);

public sealed class JsonSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();
    private readonly string path;
    private string? lastLoadMigration;
    private string? lastLoadWarning;

    public JsonSettingsStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        this.path = Path.GetFullPath(path);
    }

    public string? LastLoadMigration => Volatile.Read(ref lastLoadMigration);

    public string? LastLoadWarning => Volatile.Read(ref lastLoadWarning);

    public async ValueTask<(GuardianSettings Settings, int Revision)> LoadAsync(
        CancellationToken cancellationToken = default)
    {
        Volatile.Write(ref lastLoadMigration, null);
        Volatile.Write(ref lastLoadWarning, null);

        SettingsFile? file;
        try
        {
            file = await AtomicJsonFile.ReadAsync<SettingsFile>(path, JsonOptions, cancellationToken);
        }
        catch (JsonException exception)
        {
            return QuarantineCorruptSettings(exception.Message);
        }

        if (file is null)
        {
            return (GuardianSettings.Defaults, 1);
        }

        GuardianSettings settings;
        try
        {
            settings = file.Settings ?? await LoadLegacyDirectSettingsAsync(cancellationToken);
        }
        catch (JsonException exception)
        {
            return QuarantineCorruptSettings(exception.Message);
        }

        SettingsMigrationResult migration = SettingsSchemaMigration.Migrate(file.SchemaVersion, settings);
        settings = migration.Settings;
        Volatile.Write(ref lastLoadMigration, migration.Detail);
        SettingsValidationResult validation = settings.Validate();
        if (!validation.IsValid)
        {
            throw new InvalidGuardianSettingsException(validation);
        }

        return (settings, Math.Max(1, file.SettingsRevision));
    }

    public ValueTask SaveAsync(
        GuardianSettings settings,
        int revision,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        SettingsValidationResult validation = settings.Validate();
        if (!validation.IsValid)
        {
            throw new InvalidGuardianSettingsException(validation);
        }

        var file = new SettingsFile(
            GuardianSettings.CurrentSchemaVersion,
            Math.Max(1, revision),
            settings);
        return new(AtomicJsonFile.WriteAsync(path, file, JsonOptions, cancellationToken));
    }

    private async ValueTask<GuardianSettings> LoadLegacyDirectSettingsAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return GuardianSettings.Defaults;
        }

        await using FileStream stream = new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 16 * 1024,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(stream);
        string raw = await reader.ReadToEndAsync(cancellationToken);
        using JsonDocument document = JsonDocument.Parse(raw);
        if (document.RootElement.TryGetProperty("settings", out _))
        {
            return GuardianSettings.Defaults;
        }

        return JsonSerializer.Deserialize<GuardianSettings>(raw, JsonOptions)
            ?? GuardianSettings.Defaults;
    }

    private (GuardianSettings Settings, int Revision) QuarantineCorruptSettings(string reason)
    {
        string? quarantinePath = TryQuarantineCorruptFile();
        string warning = quarantinePath is null
            ? $"Settings JSON was invalid and could not be quarantined; safe defaults (Guardian off) were loaded: {reason}"
            : $"Settings JSON was invalid; the original file was quarantined at '{quarantinePath}' and safe defaults (Guardian off) were loaded.";
        Volatile.Write(ref lastLoadWarning, warning);
        return (GuardianSettings.Defaults, 1);
    }

    private string? TryQuarantineCorruptFile()
    {
        string quarantinePath =
            $"{path}.corrupt-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.json";
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                File.Move(path, quarantinePath);
                return quarantinePath;
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == 3)
                {
                    return null;
                }

                Thread.Sleep(25 * (1 << attempt));
            }
        }

        return null;
    }

    private static JsonSerializerOptions CreateJsonOptions() => new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
}
