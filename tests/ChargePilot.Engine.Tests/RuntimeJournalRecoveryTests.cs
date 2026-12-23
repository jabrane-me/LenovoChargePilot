using ChargePilot.Core;
using ChargePilot.Engine;

namespace ChargePilot.Engine.Tests;

public sealed class RuntimeJournalRecoveryTests
{
    [Fact]
    public async Task InvalidRuntimeJsonIsQuarantinedSoTheAgentCanReestablishABaseline()
    {
        string root = Path.Combine(Path.GetTempPath(), "ChargePilot", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "runtime-state.json");
        await File.WriteAllTextAsync(path, "{ this is not valid JSON");

        try
        {
            var store = new JsonGuardianRuntimeStore(path);

            GuardianRuntimeState? state = await store.LoadAsync();

            Assert.Null(state);
            Assert.NotNull(store.LastLoadWarning);
            Assert.False(File.Exists(path));
            string[] quarantined = Directory.GetFiles(root, "runtime-state.json.corrupt-*.json");
            Assert.Single(quarantined);
            Assert.Contains("invalid", store.LastLoadWarning!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}


