using ChargePilot.Core;

namespace ChargePilot.Engine;

public sealed record SettingsMigrationResult(
    GuardianSettings Settings,
    bool WasMigrated,
    string? Detail);

public static class SettingsSchemaMigration
{
    public static SettingsMigrationResult Migrate(int schemaVersion, GuardianSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (schemaVersion > GuardianSettings.CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"Settings schema {schemaVersion} is newer than supported schema " +
                $"{GuardianSettings.CurrentSchemaVersion}.");
        }

        if (schemaVersion <= 0)
        {
            return new(
                settings,
                WasMigrated: true,
                "Migrated an unversioned ChargePilot settings file to schema 2; automatic idle-sleep prevention during Guardian boosts defaults to disabled.");
        }

        if (schemaVersion == 1)
        {
            return new(
                settings,
                WasMigrated: true,
                "Migrated ChargePilot settings from schema 1 to schema 2; automatic idle-sleep prevention during Guardian boosts defaults to disabled.");
        }

        return new(settings, WasMigrated: false, Detail: null);
    }
}
