using Kasmilos.Shared;

namespace Kasmilos.UiAgent.Services;

/// <summary>Локальный кэш найденного обновления, переживающий перезапуск UiAgent.</summary>
public sealed class UpdateCache
{
    public DateTimeOffset? LastUpdateCheckUtc { get; set; }
    public string Version { get; set; } = string.Empty;
    public string Severity { get; set; } = UpdateSeverities.Optional;
    public string DownloadUrl { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public string InstallerSignature { get; set; } = string.Empty;
    public string ManifestSignature { get; set; } = string.Empty;
    public string SummaryRu { get; set; } = string.Empty;
    public string SummaryEn { get; set; } = string.Empty;

    public bool HasRelease => !string.IsNullOrWhiteSpace(Version);

    public UpdateCache Clone() => new()
    {
        LastUpdateCheckUtc = LastUpdateCheckUtc,
        Version = Version,
        Severity = Severity,
        DownloadUrl = DownloadUrl,
        Sha256 = Sha256,
        InstallerSignature = InstallerSignature,
        ManifestSignature = ManifestSignature,
        SummaryRu = SummaryRu,
        SummaryEn = SummaryEn
    };

    public UpdateReleaseInfo ToReleaseInfo()
    {
        var summary = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(SummaryRu))
        {
            summary[LanguageConstants.Russian] = SummaryRu;
        }

        if (!string.IsNullOrWhiteSpace(SummaryEn))
        {
            summary[LanguageConstants.English] = SummaryEn;
        }

        return new UpdateReleaseInfo
        {
            Version = Version,
            Severity = string.IsNullOrWhiteSpace(Severity) ? UpdateSeverities.Optional : Severity,
            Summary = summary,
            DownloadUrl = DownloadUrl,
            Sha256 = Sha256,
            InstallerSignature = InstallerSignature,
            ManifestSignature = ManifestSignature
        };
    }

    public static UpdateCache FromRelease(UpdateReleaseInfo release, DateTimeOffset? lastCheckUtc) => new()
    {
        LastUpdateCheckUtc = lastCheckUtc,
        Version = release.Version ?? string.Empty,
        Severity = string.IsNullOrWhiteSpace(release.Severity) ? UpdateSeverities.Optional : release.Severity,
        DownloadUrl = release.DownloadUrl ?? string.Empty,
        Sha256 = release.Sha256 ?? string.Empty,
        InstallerSignature = release.InstallerSignature ?? string.Empty,
        ManifestSignature = release.ManifestSignature ?? string.Empty,
        SummaryRu = ResolveSummary(release.Summary, LanguageConstants.Russian),
        SummaryEn = ResolveSummary(release.Summary, LanguageConstants.English)
    };

    private static string ResolveSummary(Dictionary<string, string>? summary, string language)
    {
        if (summary is null)
        {
            return string.Empty;
        }

        foreach (var pair in summary)
        {
            if (string.Equals(pair.Key, language, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value ?? string.Empty;
            }
        }

        return string.Empty;
    }
}

/// <summary>Правила активности кнопок вкладки обновлений и очистки локального кэша.</summary>
public static class UpdateCachePolicy
{
    /// <summary>Окно активности «Обновить» и кулдаун «Проверить обновления».</summary>
    public static readonly TimeSpan ActionWindow = TimeSpan.FromMinutes(5);

    public static bool IsNewer(string? candidateVersion, string? currentVersion)
    {
        if (!UpdateVersion.TryParse(candidateVersion, out var candidate)
            || !UpdateVersion.TryParse(currentVersion, out var current))
        {
            return false;
        }

        return candidate > current;
    }

    /// <summary>true, если кэшированное обновление уже установлено или его версия некорректна.</summary>
    public static bool IsInstalledOrStale(UpdateCache? cache, string? currentVersion)
    {
        if (cache is null || !cache.HasRelease)
        {
            return false;
        }

        if (!UpdateVersion.TryParse(cache.Version, out var cached))
        {
            return true;
        }

        if (!UpdateVersion.TryParse(currentVersion, out var current))
        {
            return false;
        }

        return cached <= current;
    }

    public static UpdateCache? ClearStale(UpdateCache? cache, string? currentVersion) =>
        IsInstalledOrStale(cache, currentVersion) ? null : cache;

    public static UpdateCache? ApplyRelease(
        UpdateCache? existing,
        UpdateReleaseInfo? release,
        string? currentVersion,
        DateTimeOffset? lastCheckUtc)
    {
        if (release is null || !IsNewer(release.Version, currentVersion))
        {
            return existing;
        }

        if (existing?.HasRelease == true && IsNewer(existing.Version, release.Version))
        {
            return existing;
        }

        return UpdateCache.FromRelease(release, lastCheckUtc ?? existing?.LastUpdateCheckUtc);
    }

    public static bool IsWithinActionWindow(DateTimeOffset? lastSuccessfulCheckUtc, DateTimeOffset nowUtc)
    {
        if (lastSuccessfulCheckUtc is null)
        {
            return false;
        }

        var elapsed = nowUtc - lastSuccessfulCheckUtc.Value;
        return elapsed >= TimeSpan.Zero && elapsed < ActionWindow;
    }

    public static bool IsCheckCooldownActive(DateTimeOffset? lastSuccessfulCheckUtc, DateTimeOffset nowUtc) =>
        IsWithinActionWindow(lastSuccessfulCheckUtc, nowUtc);

    public static bool CanUpdate(
        UpdateReleaseInfo? release,
        string? currentVersion,
        DateTimeOffset? lastSuccessfulCheckUtc,
        DateTimeOffset nowUtc,
        bool busy,
        bool gameBlocked)
    {
        if (busy || gameBlocked || release is null)
        {
            return false;
        }

        return IsWithinActionWindow(lastSuccessfulCheckUtc, nowUtc)
            && IsNewer(release.Version, currentVersion);
    }

    public static bool CanCheckForUpdates(
        DateTimeOffset? lastSuccessfulCheckUtc,
        DateTimeOffset nowUtc,
        bool busy) =>
        !busy && !IsCheckCooldownActive(lastSuccessfulCheckUtc, nowUtc);

    public static bool AreEqual(UpdateCache? left, UpdateCache? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        return left.LastUpdateCheckUtc == right.LastUpdateCheckUtc
            && string.Equals(left.Version, right.Version, StringComparison.Ordinal)
            && string.Equals(left.Severity, right.Severity, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.DownloadUrl, right.DownloadUrl, StringComparison.Ordinal)
            && string.Equals(left.Sha256, right.Sha256, StringComparison.Ordinal)
            && string.Equals(left.InstallerSignature, right.InstallerSignature, StringComparison.Ordinal)
            && string.Equals(left.ManifestSignature, right.ManifestSignature, StringComparison.Ordinal)
            && string.Equals(left.SummaryRu, right.SummaryRu, StringComparison.Ordinal)
            && string.Equals(left.SummaryEn, right.SummaryEn, StringComparison.Ordinal);
    }
}
