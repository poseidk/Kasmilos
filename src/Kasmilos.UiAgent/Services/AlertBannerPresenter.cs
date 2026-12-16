using Kasmilos.Shared;

namespace Kasmilos.UiAgent.Services;

/// <summary>
/// Единая точка показа баннеров оповещений: реальные события CoreService и проверка из «Обслуживания»
/// дают одинаковые заголовки, тексты, стили и анимации - без каких-либо приставок о тесте.
/// </summary>
public static class AlertBannerPresenter
{
    /// <summary>Правдоподобные данные для проверки, когда живого снимка от CoreService нет.</summary>
    public const string PreviewGameName = "Foundation";

    public const double PreviewRemainingSeconds = 105 * 60;

    public static void Show(
        OverlayBannerWindow banner,
        AlertEvent alert,
        double gameStartedRemainingSeconds,
        bool driveFinalMinuteCountdown = true,
        StatusSnapshot? snapshot = null)
    {
        banner.ApplyPolicySnapshot(snapshot);

        switch (alert.Kind)
        {
            case AlertKinds.GameStarted:
                banner.ShowGameStarted(
                    string.IsNullOrWhiteSpace(alert.GameName) ? L("BannerDefaultGame") : alert.GameName,
                    gameStartedRemainingSeconds);
                break;

            case AlertKinds.Warn60:
                banner.ShowWarning(
                    AlertKinds.Warn60,
                    L("BannerWarn60Title"),
                    L("BannerWarn60Message"),
                    L("BannerWarnDecrease"));
                break;

            case AlertKinds.Warn15:
                banner.ShowWarning(
                    AlertKinds.Warn15,
                    L("BannerWarn15Title"),
                    L("BannerWarn15Message"),
                    L("BannerWarnDecrease"));
                break;

            case AlertKinds.Warn5:
            {
                var graceSeconds = ResolveGraceSeconds(alert, snapshot);
                banner.ShowWarning(
                    AlertKinds.Warn5,
                    L("BannerWarn5Title"),
                    L("BannerWarn5Message", (int)Math.Round(graceSeconds / 60d)),
                    L("BannerAfkHint"));
                break;
            }

            case AlertKinds.Warn1Min:
                banner.ShowFinalMinute(
                    ResolveGraceSeconds(alert, snapshot),
                    driveFinalMinuteCountdown);
                break;

            case AlertKinds.PeriodBlocked:
                banner.ShowWarning(
                    AlertKinds.PeriodBlocked,
                    BlockedTitle(alert.BlockEndsAtUtc),
                    L("BannerBlockedMessage"),
                    alert.BlockEndsAtUtc is { } blockEnd
                        ? L("BannerBlockedHint", blockEnd.ToLocalTime().ToString("dd.MM.yyyy HH:mm"))
                        : L("BannerBlockedHintNoDate"));
                break;

            case AlertKinds.LimitReached:
                banner.ShowLimitReached();
                break;

            default:
                banner.ShowWarning(alert.Kind, "Kasmilos", L("BannerEventUnknown", alert.Kind));
                break;
        }
    }

    /// <summary>Событие с реалистичными данными для кнопок проверки в окне «Обслуживание».</summary>
    public static AlertEvent CreatePreview(string kind, int resetHourLocal = LimiterConstants.ResetHourLocal)
    {
        var now = DateTimeOffset.UtcNow;

        return kind switch
        {
            AlertKinds.GameStarted => new AlertEvent(kind, 0, PreviewGameName, null, now),
            AlertKinds.Warn1Min => new AlertEvent(kind, LimiterConstants.GracePeriodSeconds, null, null, now),
            AlertKinds.PeriodBlocked => new AlertEvent(kind, 0, null, NextResetUtc(resetHourLocal), now),
            _ => new AlertEvent(kind, 0, null, null, now)
        };
    }

    private static double ResolveGraceSeconds(AlertEvent alert, StatusSnapshot? snapshot) =>
        alert.GraceRemainingSeconds > 0
            ? alert.GraceRemainingSeconds
            : snapshot is not null
                ? LimiterConstants.GetGracePeriodSeconds(snapshot.ProtectionMode, snapshot.GracePeriodMinutes)
                : LimiterConstants.GracePeriodSeconds;

    private static string BlockedTitle(DateTimeOffset? endsAtUtc)
    {
        if (endsAtUtc is not { } end)
        {
            return L("BannerBlockedTitle");
        }

        var local = end.ToLocalTime();
        var day = local.Date == DateTime.Today
            ? L("DayToday")
            : local.Date == DateTime.Today.AddDays(1)
                ? L("DayTomorrow")
                : local.ToString("dd.MM");

        return L("BannerBlockedUntil", day, local.ToString("HH:mm"));
    }

    private static string L(string key) => LocalizationManager.Current.GetText(key);

    private static string L(string key, params object?[] args) => LocalizationManager.Current.GetText(key, args);

    private static DateTimeOffset NextResetUtc(int resetHourLocal)
    {
        var now = DateTime.Now;
        var resetHour = Math.Clamp(
            resetHourLocal, LimiterConstants.MinResetHourLocal, LimiterConstants.MaxResetHourLocal);
        var resetLocal = new DateTime(
            now.Year, now.Month, now.Day, resetHour, 0, 0, DateTimeKind.Unspecified);

        if (resetLocal <= now)
        {
            resetLocal = resetLocal.AddDays(1);
        }

        return new DateTimeOffset(resetLocal, TimeZoneInfo.Local.GetUtcOffset(resetLocal)).ToUniversalTime();
    }
}
