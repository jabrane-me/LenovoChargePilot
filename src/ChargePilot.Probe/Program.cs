using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChargePilot.Lenovo.PowerBattery;
using ChargePilot.Probe.PowerBattery;

namespace ChargePilot.Probe;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Fail("ChargePilot.Probe is Windows-only.");
        }

        if (!Environment.Is64BitProcess)
        {
            return Fail("ChargePilot.Probe must run as x64 to use PowerBattery.dll.");
        }

        string command = args.Length == 0 ? "help" : args[0].ToLowerInvariant();
        try
        {
            return command switch
            {
                "help" or "--help" or "-h" => PrintHelp(),
                "inspect" => Inspect(),
                "status" => Status(),
                "set" => await SetAsync(args.Skip(1).ToArray()),
                _ => Fail($"Unknown command: {command}. Run ChargePilot.Probe.exe help."),
            };
        }
        catch (Exception exception)
        {
            return Fail(exception.Message);
        }
    }

    private static int PrintHelp()
    {
        Console.WriteLine("ChargePilot.Probe — Lenovo PowerBattery diagnostic tool");
        Console.WriteLine();
        Console.WriteLine("Read-only commands:");
        Console.WriteLine("  ChargePilot.Probe.exe inspect");
        Console.WriteLine("  ChargePilot.Probe.exe status");
        Console.WriteLine();
        Console.WriteLine("Live commands (not run automatically):");
        Console.WriteLine("  ChargePilot.Probe.exe set conservation --confirm-live-write --i-am-present --test-threshold 78");
        Console.WriteLine("  ChargePilot.Probe.exe set normal --confirm-live-write --i-am-present --confirm-protection-reducing-write --test-threshold 78");
        Console.WriteLine("  ChargePilot.Probe.exe set rapid --confirm-live-write --i-am-present --confirm-protection-reducing-write --test-threshold 78");
        Console.WriteLine();
        Console.WriteLine("PowerBattery native values: Normal=0, Conservation=1, Rapid=2.");
        return 0;
    }

    private static int Inspect()
    {
        PowerBatteryInspection result = PowerBatteryInstallation.LocateSingleInstalledInspection();
        PrintJson(result);
        return result.IsCompatible ? 0 : 2;
    }

    private static int Status()
    {
        PowerBatteryInspection inspection = PowerBatteryInstallation.LocateSingleInstalledInspection();
        using var controller = PowerBatteryChargingModeController.Open(inspection);
        var stopwatch = Stopwatch.StartNew();
        DirectModeStatus result = new ChargingModeOperations(controller).Read();
        stopwatch.Stop();
        PrintJson(new
        {
            Backend = "Lenovo PowerBattery.dll / CChargingMode",
            DllPath = inspection.AbsolutePath,
            result.RawMode,
            Mode = result.Mode.DisplayName(),
            ElapsedMilliseconds = stopwatch.ElapsedMilliseconds,
        });
        return 0;
    }

    private static async Task<int> SetAsync(string[] args)
    {
        if (args.Length == 0 || !TryParseRequestedMode(args[0], out PowerBatteryChargeMode requestedMode))
        {
            return Fail("Expected one mode: conservation, normal, or rapid.");
        }

        if (!args.Contains("--confirm-live-write", StringComparer.OrdinalIgnoreCase))
        {
            return Fail("A live write requires --confirm-live-write.");
        }

        if (!args.Contains("--i-am-present", StringComparer.OrdinalIgnoreCase))
        {
            return Fail("A live write requires --i-am-present to confirm physical presence.");
        }

        BatteryPowerStatus battery = BatteryPowerStatusReader.Read();
        int? threshold = ParseThreshold(args);
        LiveWriteSafetyDecision safety = LiveWriteSafetyGate.Evaluate(
            requestedMode,
            battery,
            threshold,
            args.Contains("--confirm-protection-reducing-write", StringComparer.OrdinalIgnoreCase));
        if (!safety.IsAllowed)
        {
            return Fail(safety.Failure!);
        }

        PowerBatteryInspection inspection = PowerBatteryInstallation.LocateSingleInstalledInspection();
        string path = inspection.AbsolutePath;
        using var controller = PowerBatteryChargingModeController.Open(inspection);
        var operations = new ChargingModeOperations(controller);
        DirectModeStatus before = operations.Read();

        if (requestedMode is PowerBatteryChargeMode.Normal or PowerBatteryChargeMode.Rapid
            && before.Mode != PowerBatteryChargeMode.Conservation)
        {
            return Fail("Protection-reducing writes require a direct pre-write read of Conservation mode.");
        }

        PrintJson(new
        {
            Stage = "PreWrite",
            Backend = "Lenovo PowerBattery.dll / CChargingMode",
            DllPath = path,
            RequestedMode = requestedMode.DisplayName(),
            RequestedNativeInteger = (int)requestedMode,
            CurrentMode = before.Mode.DisplayName(),
            CurrentNativeInteger = before.RawMode,
            BatteryPercentage = battery.Percentage,
            AcState = battery.AcState,
            TestThreshold = threshold,
        });

        DirectModeWriteResult result = await operations.SetAsync(requestedMode);
        PrintJson(new
        {
            Stage = "PostWriteReadBack",
            Backend = "Lenovo PowerBattery.dll / CChargingMode",
            DllPath = path,
            result.RequestedMode,
            result.RequestedRawMode,
            result.Before,
            result.NativeSetter,
            result.After,
            result.ReadBackVerified,
            ElapsedMilliseconds = result.Elapsed.TotalMilliseconds,
        });
        return result.ReadBackVerified ? 0 : 2;
    }

    private static int? ParseThreshold(string[] args)
    {
        int index = Array.FindIndex(args, static value => value.Equals("--test-threshold", StringComparison.OrdinalIgnoreCase));
        if (index < 0 || index + 1 >= args.Length || !int.TryParse(args[index + 1], out int threshold))
        {
            return null;
        }

        return threshold is >= 1 and <= 99 ? threshold : null;
    }

    private static bool TryParseRequestedMode(string value, out PowerBatteryChargeMode mode)
    {
        mode = value.ToLowerInvariant() switch
        {
            "conservation" => PowerBatteryChargeMode.Conservation,
            "normal" => PowerBatteryChargeMode.Normal,
            "rapid" => PowerBatteryChargeMode.Rapid,
            _ => default,
        };

        return value.Equals("conservation", StringComparison.OrdinalIgnoreCase)
            || value.Equals("normal", StringComparison.OrdinalIgnoreCase)
            || value.Equals("rapid", StringComparison.OrdinalIgnoreCase);
    }

    private static void PrintJson<T>(T value)
    {
        Console.WriteLine(JsonSerializer.Serialize(value, JsonOptions));
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }
}
