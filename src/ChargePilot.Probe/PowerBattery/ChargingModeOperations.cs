using System.Diagnostics;
using ChargePilot.Lenovo.PowerBattery;

namespace ChargePilot.Probe.PowerBattery;

internal sealed record DirectModeStatus(int RawMode, PowerBatteryChargeMode Mode);

internal sealed record DirectModeWriteResult(
    PowerBatteryChargeMode RequestedMode,
    int RequestedRawMode,
    DirectModeStatus Before,
    NativeSetterResult NativeSetter,
    DirectModeStatus After,
    TimeSpan Elapsed)
{
    public bool ReadBackVerified => After.Mode == RequestedMode;
}

internal sealed class ChargingModeOperations
{
    private readonly IChargingModeController controller;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;

    public ChargingModeOperations(
        IChargingModeController controller,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        this.controller = controller;
        this.delay = delay ?? Task.Delay;
    }

    public DirectModeStatus Read()
    {
        int rawMode = controller.GetRawMode();
        if (!PowerBatteryChargeModes.TryFromRaw(rawMode, out PowerBatteryChargeMode mode))
        {
            throw new InvalidOperationException($"PowerBattery.dll returned an unknown charging mode: {rawMode}.");
        }

        return new DirectModeStatus(rawMode, mode);
    }

    public async Task<DirectModeWriteResult> SetAsync(
        PowerBatteryChargeMode requestedMode,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        DirectModeStatus before = Read();
        NativeSetterResult nativeSetter = controller.SetRawMode((int)requestedMode);
        await delay(TimeSpan.FromMilliseconds(750), cancellationToken);
        DirectModeStatus after = Read();
        stopwatch.Stop();

        return new DirectModeWriteResult(
            requestedMode,
            (int)requestedMode,
            before,
            nativeSetter,
            after,
            stopwatch.Elapsed);
    }
}
