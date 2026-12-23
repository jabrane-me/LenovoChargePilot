using System.Text.Json;
using System.Text.Json.Serialization;
using ChargePilot.Core;

namespace ChargePilot.Engine;

public sealed class JsonGuardianRuntimeStore : IGuardianRuntimeStore, IGuardianRuntimeStoreDiagnostics
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();
    private readonly string path;
    private string? lastLoadWarning;

    public JsonGuardianRuntimeStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        this.path = Path.GetFullPath(path);
    }

    public string? LastLoadWarning => Volatile.Read(ref lastLoadWarning);

    public async ValueTask<GuardianRuntimeState?> LoadAsync(CancellationToken cancellationToken = default)
    {
        Volatile.Write(ref lastLoadWarning, null);
        GuardianRuntimeState? state;
        try
        {
            state = await AtomicJsonFile.ReadAsync<GuardianRuntimeState>(
                path,
                JsonOptions,
                cancellationToken);
        }
        catch (JsonException exception)
        {
            string? quarantinePath = TryQuarantineCorruptFile();
            Volatile.Write(
                ref lastLoadWarning,
                quarantinePath is null
                    ? $"Runtime state JSON was invalid and could not be quarantined: {exception.Message}"
                    : $"Runtime state JSON was invalid; the original journal was quarantined at '{quarantinePath}'.");
            return null;
        }

        if (state is null)
        {
            return null;
        }

        if (state.SchemaVersion > GuardianRuntimeState.CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"Runtime state schema {state.SchemaVersion} is newer than supported schema " +
                $"{GuardianRuntimeState.CurrentSchemaVersion}.");
        }

        // Schema 0 had no explicit version and used the same field names. The
        // migration is intentionally additive so safety state is not discarded.
        return state with
        {
            SchemaVersion = GuardianRuntimeState.CurrentSchemaVersion,
            EngineProcessSessionIdentifier = state.EngineProcessSessionIdentifier ?? string.Empty,
        };
    }

    public ValueTask SaveAsync(
        GuardianRuntimeState state,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        GuardianRuntimeState persisted = state with
        {
            SchemaVersion = GuardianRuntimeState.CurrentSchemaVersion,
        };
        return new(AtomicJsonFile.WriteAsync(path, persisted, JsonOptions, cancellationToken));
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
