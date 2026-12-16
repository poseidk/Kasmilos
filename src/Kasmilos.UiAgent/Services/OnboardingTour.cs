namespace Kasmilos.UiAgent.Services;

/// <summary>Экран приложения, который подсвечивается на эпизоде обучения.</summary>
public enum OnboardingScreen
{
    StatusPanel,
    ScheduleTile,
    ScheduleRecurring,
    ScheduleOneOff,
    NotificationsDevices,
    NotificationsAlerts,
    RestrictionsModes,
    RestrictionsTimers,
    RestrictionsUnlock,
    GuardStart
}

/// <summary>Зона размещения карточки обучения относительно окна.</summary>
public enum OnboardingCardPlacement
{
    Auto,
    UpperZone,
    ScheduleTopRight,
    StatusBottomLeft
}

/// <summary>Описание эпизода spotlight-тура: текст, целевой экран и прогресс точки шага.</summary>
public sealed record OnboardingStep(
    OnboardingScreen Screen,
    string TitleKey,
    string BodyKey,
    int DotIndex,
    int EpisodeIndex,
    int EpisodeCount,
    OnboardingCardPlacement Placement);

/// <summary>Фиксированный сценарий первого запуска: 10 эпизодов на 5 точках прогресса.</summary>
public static class OnboardingTour
{
    public static IReadOnlyList<OnboardingStep> Steps { get; } =
    [
        new(OnboardingScreen.StatusPanel, "OnboardingStep1Title", "OnboardingStep1Body", 0, 1, 1, OnboardingCardPlacement.StatusBottomLeft),
        new(OnboardingScreen.ScheduleTile, "OnboardingStep21Title", "OnboardingStep21Body", 1, 1, 3, OnboardingCardPlacement.Auto),
        new(OnboardingScreen.ScheduleRecurring, "OnboardingStep22Title", "OnboardingStep22Body", 1, 2, 3, OnboardingCardPlacement.ScheduleTopRight),
        new(OnboardingScreen.ScheduleOneOff, "OnboardingStep23Title", "OnboardingStep23Body", 1, 3, 3, OnboardingCardPlacement.ScheduleTopRight),
        new(OnboardingScreen.NotificationsDevices, "OnboardingStep31Title", "OnboardingStep31Body", 2, 1, 2, OnboardingCardPlacement.Auto),
        new(OnboardingScreen.NotificationsAlerts, "OnboardingStep32Title", "OnboardingStep32Body", 2, 2, 2, OnboardingCardPlacement.Auto),
        new(OnboardingScreen.RestrictionsModes, "OnboardingStep41Title", "OnboardingStep41Body", 3, 1, 3, OnboardingCardPlacement.Auto),
        new(OnboardingScreen.RestrictionsTimers, "OnboardingStep42Title", "OnboardingStep42Body", 3, 2, 3, OnboardingCardPlacement.Auto),
        new(OnboardingScreen.RestrictionsUnlock, "OnboardingStep43Title", "OnboardingStep43Body", 3, 3, 3, OnboardingCardPlacement.Auto),
        new(OnboardingScreen.GuardStart, "OnboardingStep5Title", "OnboardingStep5Body", 4, 1, 1, OnboardingCardPlacement.Auto)
    ];
}
