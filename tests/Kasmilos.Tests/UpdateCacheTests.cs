using Kasmilos.Shared;
using Kasmilos.UiAgent.Services;

namespace Kasmilos.Tests;

public class UpdateCacheTests
{
    private static readonly DateTimeOffset CheckTime = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    private static UpdateCache SampleCache() => new()
    {
        LastUpdateCheckUtc = CheckTime,
        Version = "1.2.0",
        Severity = UpdateSeverities.Major,
        DownloadUrl = "https://example.com/KasmilosSetup.exe",
        Sha256 = new string('a', 64),
        InstallerSignature = "installer-signature",
        ManifestSignature = "manifest-signature",
        SummaryRu = "Новая версия",
        SummaryEn = "New version"
    };

    private static UpdateReleaseInfo SampleRelease(string version = "1.2.0") => new()
    {
        Version = version,
        Severity = UpdateSeverities.Major,
        DownloadUrl = "https://example.com/KasmilosSetup.exe",
        Sha256 = new string('b', 64),
        InstallerSignature = "installer-signature-v2",
        ManifestSignature = "manifest-signature-v2",
        Summary = new Dictionary<string, string>
        {
            [LanguageConstants.Russian] = "Описание v2",
            [LanguageConstants.English] = "Description v2"
        }
    };

    private static string CreateTempSettingsPath()
    {
        var directory = Path.Combine(Path.GetTempPath(), "KasmilosTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "ui-settings.json");
    }

    private static void DeleteTempSettings(string settingsPath)
    {
        var directory = Path.GetDirectoryName(settingsPath);
        if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void UpdateCache_RoundTripsThroughUiSettingsStore()
    {
        var path = CreateTempSettingsPath();
        try
        {
            var cache = SampleCache();
            var store = new UiSettingsStore(path);
            store.Update(settings => settings.UpdateCache = cache);

            var loaded = new UiSettingsStore(path).Current.UpdateCache;

            Assert.NotNull(loaded);
            Assert.Equal(cache.LastUpdateCheckUtc, loaded!.LastUpdateCheckUtc);
            Assert.Equal(cache.Version, loaded.Version);
            Assert.Equal(cache.Severity, loaded.Severity);
            Assert.Equal(cache.DownloadUrl, loaded.DownloadUrl);
            Assert.Equal(cache.Sha256, loaded.Sha256);
            Assert.Equal(cache.InstallerSignature, loaded.InstallerSignature);
            Assert.Equal(cache.ManifestSignature, loaded.ManifestSignature);
            Assert.Equal(cache.SummaryRu, loaded.SummaryRu);
            Assert.Equal(cache.SummaryEn, loaded.SummaryEn);

            var release = loaded.ToReleaseInfo();
            Assert.Equal(cache.Version, release.Version);
            Assert.Equal(cache.DownloadUrl, release.DownloadUrl);
            Assert.Equal(cache.Sha256, release.Sha256);
            Assert.Equal(cache.SummaryRu, release.Summary[LanguageConstants.Russian]);
            Assert.Equal(cache.SummaryEn, release.Summary[LanguageConstants.English]);
        }
        finally
        {
            DeleteTempSettings(path);
        }
    }

    [Fact]
    public void UiSettingsStore_OldFileWithoutUpdateCache_LoadsDefaultsAndNullCache()
    {
        var path = CreateTempSettingsPath();
        try
        {
            File.WriteAllText(path, """
            {
              "PrimaryDeviceId": "{0.0.0.00000000}.{device}",
              "PrimaryVolumePercent": 40,
              "PrimaryAlertMode": 1,
              "SecondaryDeviceId": null,
              "SecondaryAlertMode": 1,
              "Language": "en",
              "CompletedOnboardingRevision": 1
            }
            """);

            var settings = new UiSettingsStore(path).Current;

            Assert.Null(settings.UpdateCache);
            Assert.Equal("{0.0.0.00000000}.{device}", settings.PrimaryDeviceId);
            Assert.Equal(40, settings.PrimaryVolumePercent);
            Assert.Equal(LanguageConstants.English, settings.Language);
        }
        finally
        {
            DeleteTempSettings(path);
        }
    }

    [Fact]
    public void UiSettingsStore_CacheMissingNewManifestFields_LoadsWithEmptyDefaults()
    {
        var path = CreateTempSettingsPath();
        try
        {
            File.WriteAllText(path, """
            {
              "PrimaryDeviceId": "",
              "PrimaryVolumePercent": 60,
              "UpdateCache": {
                "Version": "1.2.0",
                "Severity": "major",
                "SummaryRu": "Новая версия",
                "SummaryEn": "New version"
              }
            }
            """);

            var cache = new UiSettingsStore(path).Current.UpdateCache;

            Assert.NotNull(cache);
            Assert.Equal("1.2.0", cache!.Version);
            Assert.Equal(UpdateSeverities.Major, cache.Severity);
            Assert.Equal("Новая версия", cache.SummaryRu);
            Assert.Equal("New version", cache.SummaryEn);
            Assert.Equal(string.Empty, cache.DownloadUrl);
            Assert.Equal(string.Empty, cache.Sha256);
            Assert.Equal(string.Empty, cache.InstallerSignature);
            Assert.Equal(string.Empty, cache.ManifestSignature);
            Assert.Null(cache.LastUpdateCheckUtc);
        }
        finally
        {
            DeleteTempSettings(path);
        }
    }

    [Theory]
    [InlineData("1.2.0", "1.2.0", true)]
    [InlineData("1.2.0", "1.3.0", true)]
    [InlineData("1.2.0", "1.1.9", false)]
    public void ClearStale_ClearsCacheWhenCurrentVersionInstallled(
        string cachedVersion,
        string currentVersion,
        bool expectedCleared)
    {
        var cache = SampleCache();
        cache.Version = cachedVersion;

        var result = UpdateCachePolicy.ClearStale(cache, currentVersion);

        if (expectedCleared)
        {
            Assert.Null(result);
        }
        else
        {
            Assert.Same(cache, result);
        }
    }

    [Fact]
    public void ApplyRelease_NewerVersionOverwritesCachedEntry()
    {
        var existing = SampleCache();
        var release = SampleRelease("1.3.0");

        var result = UpdateCachePolicy.ApplyRelease(existing, release, "1.0.0", CheckTime.AddDays(1));

        Assert.NotNull(result);
        Assert.Equal("1.3.0", result!.Version);
        Assert.Equal(release.DownloadUrl, result.DownloadUrl);
        Assert.Equal(release.Sha256, result.Sha256);
        Assert.Equal("Описание v2", result.SummaryRu);
        Assert.Equal("Description v2", result.SummaryEn);
        Assert.Equal(CheckTime.AddDays(1), result.LastUpdateCheckUtc);
    }

    [Fact]
    public void ApplyRelease_OlderReleaseDoesNotDowngradeCachedEntry()
    {
        var existing = SampleCache();
        var release = SampleRelease("1.1.0");

        var result = UpdateCachePolicy.ApplyRelease(existing, release, "1.0.0", CheckTime.AddDays(1));

        Assert.Same(existing, result);
    }

    [Fact]
    public void UpdateButton_ActiveOnlyWithinFiveMinutesAfterSuccessfulCheck()
    {
        var release = SampleRelease("1.2.0");

        Assert.False(UpdateCachePolicy.CanUpdate(
            release, "1.0.0", null, CheckTime, busy: false, gameBlocked: false));
        Assert.True(UpdateCachePolicy.CanUpdate(
            release, "1.0.0", CheckTime, CheckTime.AddMinutes(4).AddSeconds(59), busy: false, gameBlocked: false));
        Assert.False(UpdateCachePolicy.CanUpdate(
            release, "1.0.0", CheckTime, CheckTime.AddMinutes(5), busy: false, gameBlocked: false));
        Assert.False(UpdateCachePolicy.CanUpdate(
            release, "1.0.0", CheckTime, CheckTime.AddMinutes(5).AddSeconds(1), busy: false, gameBlocked: false));
        Assert.False(UpdateCachePolicy.CanUpdate(
            SampleRelease("1.0.0"), "1.0.0", CheckTime, CheckTime.AddMinutes(1), busy: false, gameBlocked: false));
        Assert.False(UpdateCachePolicy.CanUpdate(
            null, "1.0.0", CheckTime, CheckTime.AddMinutes(1), busy: false, gameBlocked: false));
        Assert.False(UpdateCachePolicy.CanUpdate(
            release, "1.0.0", CheckTime, CheckTime.AddMinutes(1), busy: true, gameBlocked: false));
        Assert.False(UpdateCachePolicy.CanUpdate(
            release, "1.0.0", CheckTime, CheckTime.AddMinutes(1), busy: false, gameBlocked: true));
    }

    [Fact]
    public void CheckButton_CooldownIsFiveMinutesAfterCheck()
    {
        Assert.True(UpdateCachePolicy.CanCheckForUpdates(null, CheckTime, busy: false));
        Assert.False(UpdateCachePolicy.CanCheckForUpdates(CheckTime, CheckTime.AddMinutes(4).AddSeconds(59), busy: false));
        Assert.True(UpdateCachePolicy.CanCheckForUpdates(CheckTime, CheckTime.AddMinutes(5), busy: false));
        Assert.True(UpdateCachePolicy.CanCheckForUpdates(CheckTime, CheckTime.AddMinutes(5).AddSeconds(1), busy: false));
        Assert.False(UpdateCachePolicy.CanCheckForUpdates(CheckTime, CheckTime.AddMinutes(6), busy: true));
    }
}
