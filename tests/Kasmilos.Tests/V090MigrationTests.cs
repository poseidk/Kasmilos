using System.Text.Json;
using Kasmilos.Shared;
using Kasmilos.UiAgent.Services;

namespace Kasmilos.Tests;

public class V090MigrationTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General);

    [Fact]
    public void OldStateWithoutV100Fields_KeepsDataAndDefaultsToSoft()
    {
        const string json = """
        {
          "DailyLimitMinutes": 90,
          "PendingLimitMinutes": 120,
          "BlockedPeriods": [
            {
              "Id": "7f8a1e4c-5c3e-4f0d-9d1f-2c5d8b6a3e11",
              "StartUtc": "2026-12-15T18:00:00+00:00",
              "EndUtc": "2026-12-15T20:00:00+00:00",
              "Label": "Evening",
              "Kind": 0
            }
          ],
          "RecurringRules": [
            {
              "Id": "rule-1",
              "DaysMask": 31,
              "StartMinuteOfDay": 1320,
              "EndMinuteOfDay": 420,
              "Enabled": true
            }
          ],
          "CurrentGameDay": "2026-12-15",
          "PlayedSecondsToday": 1800,
          "TodayGameUsageSeconds": {
            "GameA": 1200,
            "GameB": 600
          },
          "GraceRemainingSeconds": 60,
          "LastVerifiedUtc": "2026-12-15T17:30:00+00:00"
        }
        """;

        var state = JsonSerializer.Deserialize<LimiterState>(json, JsonOptions);

        Assert.NotNull(state);
        Assert.Equal(90, state!.DailyLimitMinutes);
        Assert.Equal(1800, state.PlayedSecondsToday);
        Assert.Equal(new DateOnly(2026, 12, 15), state.CurrentGameDay);
        Assert.Single(state.BlockedPeriods);
        Assert.Equal(BlockKind.Tomorrow, state.BlockedPeriods[0].Kind);
        Assert.Single(state.RecurringRules);
        Assert.Equal(31, state.RecurringRules[0].DaysMask);
        Assert.Equal(1320, state.RecurringRules[0].StartMinuteOfDay);
        Assert.Equal(420, state.RecurringRules[0].EndMinuteOfDay);
        Assert.Equal(1200, state.TodayGameUsageSeconds["GameA"]);
        Assert.Equal(600, state.TodayGameUsageSeconds["GameB"]);
        Assert.Equal(ProtectionMode.Soft, state.ProtectionMode);
        Assert.Equal(LimiterConstants.ResetHourLocal, state.ResetHourLocal);
        Assert.Equal(LimiterConstants.DefaultSoftUnlockDelayHours, state.SoftUnlockDelayHours);
        Assert.Equal(LimiterConstants.DefaultGracePeriodMinutes, state.GracePeriodMinutes);
    }

    [Fact]
    public void OldStateWithoutBlockGraceField_DefaultsBlockGraceToZero()
    {
        const string json = """
        {
          "DailyLimitMinutes": 120,
          "PlayedSecondsToday": 3600,
          "GraceRemainingSeconds": 60,
          "CurrentGameDay": "2026-12-15"
        }
        """;

        var state = JsonSerializer.Deserialize<LimiterState>(json, JsonOptions);

        Assert.NotNull(state);
        Assert.Equal(0, state!.BlockGraceRemainingSeconds);
    }

    [Fact]
    public void OldUiSettingsWithoutRevision_ReadsRevisionZero()
    {
        const string json = """
        {
          "PrimaryDeviceId": "{0.0.0.00000000}.{device}",
          "PrimaryVolumePercent": 40,
          "PrimaryAlertMode": 1,
          "SecondaryDeviceId": null,
          "SecondaryAlertMode": 1,
          "Language": "en",
          "OnboardingCompleted": true
        }
        """;

        var settings = JsonSerializer.Deserialize<UiSettings>(json, JsonOptions);

        Assert.NotNull(settings);
        Assert.Equal(0, settings!.CompletedOnboardingRevision);
        Assert.Equal("{0.0.0.00000000}.{device}", settings.PrimaryDeviceId);
        Assert.Equal(40, settings.PrimaryVolumePercent);
        Assert.Equal("en", settings.Language);
        Assert.True(settings.CompletedOnboardingRevision < UiSettingsStore.CurrentOnboardingRevision);
        Assert.Equal(1, UiSettingsStore.CurrentOnboardingRevision);
    }

    [Theory]
    [InlineData(-50, 60)]
    [InlineData(0, 60)]
    [InlineData(100000, 180)]
    public void NormalizePolicy_ClampsOutOfRangeDailyLimitMinutes(int rawMinutes, int expectedMinutes)
    {
        var state = new LimiterState { DailyLimitMinutes = rawMinutes };

        state.NormalizePolicy();

        Assert.Equal(expectedMinutes, state.DailyLimitMinutes);
    }

    [Fact]
    public void NormalizePolicy_InvalidProtectionModeDefaultsToSoft()
    {
        var state = new LimiterState { ProtectionMode = (ProtectionMode)999 };

        state.NormalizePolicy();

        Assert.Equal(ProtectionMode.Soft, state.ProtectionMode);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"DailyLimitMinutes\": 90,")]
    [InlineData("not json at all")]
    public void CorruptedOrTruncatedJson_ThrowsJsonException(string badJson)
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<LimiterState>(badJson, JsonOptions));
    }
}
