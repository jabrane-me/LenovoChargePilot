using ChargePilot.Lenovo.PowerBattery;
using Xunit;

namespace ChargePilot.Probe.Tests;

public sealed class PowerBatteryInstallationTests
{
    [Fact]
    public void SelectsNewestCompatibleCandidateWhenLenovoKeepsOlderVersions()
    {
        const string older = @"C:\ProgramData\Lenovo\Vantage\Addins\IdeaNotebookAddin\1.0.13.41\PowerBattery.dll";
        const string newest = @"C:\ProgramData\Lenovo\Vantage\Addins\IdeaNotebookAddin\1.0.13.102\PowerBattery.dll";

        string selected = PowerBatteryInstallation.SelectBestCandidate(
        [
            new PowerBatteryInstallationCandidate(older, "1.0.13.41", IsCompatible: true),
            new PowerBatteryInstallationCandidate(newest, "1.0.13.102", IsCompatible: true),
        ]);

        Assert.Equal(newest, selected);
    }

    [Fact]
    public void IgnoresIncompatibleDuplicateWhenOneVerifiedCandidateExists()
    {
        const string compatible = @"C:\ProgramData\Lenovo\Vantage\Addins\IdeaNotebookAddin\1.0.13.102\PowerBattery.dll";
        const string incompatible = @"C:\ProgramData\Lenovo\Vantage\Addins\IdeaNotebookAddin\staging\PowerBattery.dll";

        string selected = PowerBatteryInstallation.SelectBestCandidate(
        [
            new PowerBatteryInstallationCandidate(incompatible, "9.9.9.9", IsCompatible: false, "not x64 or signed"),
            new PowerBatteryInstallationCandidate(compatible, "1.0.13.102", IsCompatible: true),
        ]);

        Assert.Equal(compatible, selected);
    }

    [Fact]
    public void KeepsFailClosedBehaviorForAHighestVersionTie()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            PowerBatteryInstallation.SelectBestCandidate(
            [
                new PowerBatteryInstallationCandidate(@"C:\one\PowerBattery.dll", "1.0.13.102", IsCompatible: true),
                new PowerBatteryInstallationCandidate(@"C:\two\PowerBattery.dll", "1.0.13.102", IsCompatible: true),
            ]));

        Assert.Contains("multiple compatible candidates", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportsWhenNoCandidatePassesCompatibilityChecks()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            PowerBatteryInstallation.SelectBestCandidate(
            [
                new PowerBatteryInstallationCandidate(
                    @"C:\one\PowerBattery.dll",
                    "1.0.13.102",
                    IsCompatible: false,
                    "signature=Invalid"),
            ]));

        Assert.Contains("No compatible Lenovo PowerBattery.dll", exception.Message, StringComparison.Ordinal);
        Assert.Contains("signature=Invalid", exception.Message, StringComparison.Ordinal);
    }
}
