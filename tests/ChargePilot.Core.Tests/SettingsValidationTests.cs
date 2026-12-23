using ChargePilot.Core;

namespace ChargePilot.Core.Tests;

public sealed class SettingsValidationTests
{
    [Fact]
    public void DefaultsAreValidAndDeriveIndependentThresholds()
    {
        GuardianSettings settings = GuardianSettings.Defaults;

        SettingsValidationResult result = settings.Validate();

        Assert.True(result.IsValid);
        ChargeThresholds thresholds = settings.GetThresholds();
        Assert.Equal(80, thresholds.TargetPercentage);
        Assert.Equal(79, thresholds.SecureTrigger);
        Assert.Equal(75, thresholds.ResumeTrigger);
        Assert.False(settings.PreventSleepWhileBoostCharging);
    }

    [Fact]
    public void InvalidOrderingIsRejectedWithoutMutation()
    {
        GuardianSettings settings = GuardianTestData.Settings() with
        {
            TargetPercentage = 80,
            BoostStartPercentage = 79,
            StopLeadPercentage = 2,
            RechargeHysteresisPercentage = 2,
        };

        SettingsValidationResult validation = settings.Validate();

        Assert.False(validation.IsValid);
        Assert.Contains(validation.Errors, issue => issue.Code == "boost-start.order");
        Assert.Contains(validation.Errors, issue => issue.Code == "hysteresis.order");
        Assert.Equal(79, settings.BoostStartPercentage);
    }

    [Fact]
    public void CriticalTargetRequiresExplicitAcknowledgement()
    {
        GuardianSettings settings = GuardianTestData.Settings() with
        {
            TargetPercentage = 95,
            HighTargetAcknowledged = false,
        };

        SettingsValidationResult validation = settings.Validate();

        Assert.False(validation.IsValid);
        Assert.Contains(validation.Errors, issue => issue.Code == "target.acknowledgement-required");
        Assert.Contains(validation.Warnings, issue => issue.Code == "target.critical");
    }
}
