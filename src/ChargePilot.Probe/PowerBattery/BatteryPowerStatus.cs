using System.Runtime.InteropServices;

namespace ChargePilot.Probe.PowerBattery;

internal sealed record BatteryPowerStatus(int? Percentage, string AcState);

internal static class BatteryPowerStatusReader
{
    public static BatteryPowerStatus Read()
    {
        if (!GetSystemPowerStatus(out SystemPowerStatus status))
        {
            return new BatteryPowerStatus(null, "Unavailable");
        }

        int? percentage = status.BatteryLifePercent == byte.MaxValue
            ? null
            : status.BatteryLifePercent;

        string acState = status.AcLineStatus switch
        {
            0 => "Offline",
            1 => "Online",
            _ => "Unknown",
        };

        return new BatteryPowerStatus(percentage, acState);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus systemPowerStatus);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }
}
