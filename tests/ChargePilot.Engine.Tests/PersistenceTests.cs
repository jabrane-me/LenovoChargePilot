using ChargePilot.Core;
using ChargePilot.Engine;
using System.Text.Json;

namespace ChargePilot.Engine.Tests;

public sealed class PersistenceTests
{
    [Fact]
    public async Task RuntimeStateIsWrittenAtomicallyAndRoundTripsSafetyFields()
    {
        string root = CreateTempDirectory();
        try
        {
            string path = Path.Combine(root, "runtime-state.json");
            var store = new JsonGuardianRuntimeStore(path);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            GuardianRuntimeState state = GuardianRuntimeState.CreateNew(now, "agent-test") with
            {
                GuardianEnabled = true,
                ProtectionReduced = true,
                RequestedBoostMode = ChargingMode.Rapid,
                LastVerifiedLenovoMode = ChargingMode.Rapid,
                LastVerifiedRawMode = 2,
                TargetHoldActive = true,
                LastCompletedTarget = 80,
                ResumeBelowPercentage = 75,
                CompletedAtPercentage = 79,
                CompletedAtUtc = now,
                HoldReason = "simulation",
            };

            await store.SaveAsync(state);
            GuardianRuntimeState? loaded = await store.LoadAsync();

            Assert.NotNull(loaded);
            Assert.Equal(GuardianRuntimeState.CurrentSchemaVersion, loaded!.SchemaVersion);
            Assert.True(loaded.ProtectionReduced);
            Assert.Equal(ChargingMode.Rapid, loaded.RequestedBoostMode);
            Assert.True(loaded.TargetHoldActive);
            Assert.Equal(75, loaded.ResumeBelowPercentage);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SettingsStorePreservesRevisionAndRejectsInvalidSettings()
    {
        string root = CreateTempDirectory();
        try
        {
            var store = new JsonSettingsStore(Path.Combine(root, "settings.json"));
            GuardianSettings settings = GuardianSettings.Defaults with
            {
                GuardianEnabled = false,
                TargetPercentage = 90,
                PreventSleepWhileBoostCharging = false,
            };

            await store.SaveAsync(settings, revision: 4);
            (GuardianSettings loaded, int revision) = await store.LoadAsync();

            Assert.Equal(4, revision);
            Assert.Equal(90, loaded.TargetPercentage);
            Assert.False(loaded.PreventSleepWhileBoostCharging);
            await Assert.ThrowsAsync<InvalidGuardianSettingsException>(async () =>
                await store.SaveAsync(settings with { BoostStartPercentage = 90 }, revision: 5));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LegacyDirectSettingsAreMigratedWithoutChangingPolicyValues()
    {
        string root = CreateTempDirectory();
        try
        {
            string path = Path.Combine(root, "settings.json");
            GuardianSettings legacySettings = GuardianSettings.Defaults with
            {
                GuardianEnabled = true,
                TargetPercentage = 72,
                AgentRestartDelaySeconds = 5,
            };
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(legacySettings, options));

            var store = new JsonSettingsStore(path);
            (GuardianSettings loaded, int revision) = await store.LoadAsync();

            Assert.True(loaded.GuardianEnabled);
            Assert.Equal(72, loaded.TargetPercentage);
            Assert.Equal(5, loaded.AgentRestartDelaySeconds);
            Assert.Equal(1, revision);
            Assert.Contains("Migrated", store.LastLoadMigration, StringComparison.Ordinal);

            await store.SaveAsync(loaded, revision);
            string persisted = await File.ReadAllTextAsync(path);
            Assert.Contains("\"schemaVersion\": 2", persisted, StringComparison.Ordinal);
            Assert.Contains("\"targetPercentage\": 72", persisted, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SchemaOneSettingsDefaultSleepPreventionOffAndAreMarkedForMigration()
    {
        string root = CreateTempDirectory();
        try
        {
            string path = Path.Combine(root, "settings.json");
            await File.WriteAllTextAsync(path, """
                {
                  "schemaVersion": 1,
                  "settingsRevision": 7,
                  "settings": {
                    "guardianEnabled": false,
                    "startWithWindows": true,
                    "targetPercentage": 80,
                    "boostStartPercentage": 60,
                    "stopLeadPercentage": 1,
                    "rechargeHysteresisPercentage": 5
                  }
                }
                """);

            var store = new JsonSettingsStore(path);
            (GuardianSettings loaded, int revision) = await store.LoadAsync();

            Assert.False(loaded.PreventSleepWhileBoostCharging);
            Assert.Equal(7, revision);
            Assert.Contains("schema 1 to schema 2", store.LastLoadMigration, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "ChargePilot", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
