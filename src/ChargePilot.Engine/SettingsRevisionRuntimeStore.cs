using ChargePilot.Core;

namespace ChargePilot.Engine;

/// <summary>
/// Keeps the settings-file revision visible in the runtime journal, including
/// the first Agent run before a runtime-state file exists.
/// </summary>
public sealed class SettingsRevisionRuntimeStore : IGuardianRuntimeStore, IGuardianRuntimeStoreDiagnostics
{
    private readonly IGuardianRuntimeStore inner;
    private readonly int settingsRevision;

    public string? LastLoadWarning =>
        inner is IGuardianRuntimeStoreDiagnostics diagnostics
            ? diagnostics.LastLoadWarning
            : null;

    public SettingsRevisionRuntimeStore(IGuardianRuntimeStore inner, int settingsRevision)
    {
        ArgumentNullException.ThrowIfNull(inner);
        this.inner = inner;
        this.settingsRevision = Math.Max(1, settingsRevision);
    }

    public async ValueTask<GuardianRuntimeState?> LoadAsync(CancellationToken cancellationToken = default)
    {
        GuardianRuntimeState? state = await inner.LoadAsync(cancellationToken);
        if (state is null)
        {
            return GuardianRuntimeState.CreateNew(DateTimeOffset.UtcNow, "pre-engine-session") with
            {
                SettingsRevision = settingsRevision,
            };
        }

        return state with
        {
            SettingsRevision = Math.Max(settingsRevision, state.SettingsRevision),
        };
    }

    public ValueTask SaveAsync(GuardianRuntimeState state, CancellationToken cancellationToken = default) =>
        inner.SaveAsync(
            state with { SettingsRevision = Math.Max(settingsRevision, state.SettingsRevision) },
            cancellationToken);
}


