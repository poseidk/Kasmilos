using System.Globalization;
using Kasmilos.Shared;

namespace Kasmilos.UiAgent.Services;

/// <summary>
/// Форматтеры времени и склонений. Единственное место вне ru.xaml, где допустимы русские
/// слова («час», «минута», «секунда»): склонения зависят от текущего языка интерфейса,
/// поэтому при заполнении en.xaml / zh.xaml они переключатся на нейтральный формат сами.
/// </summary>
public static class LocalizedFormatting
{
    /// <summary>Остаток в минутах, округленный вверх: «1 ч 05 мин» или «45 мин».</summary>
    public static string Remaining(double seconds)
    {
        var totalMinutes = (int)Math.Ceiling(Math.Max(0, seconds) / 60.0);
        return totalMinutes >= 60
            ? $"{totalMinutes / 60} {HoursShort()} {totalMinutes % 60:00} {MinutesShort()}"
            : $"{totalMinutes} {MinutesShort()}";
    }

    /// <summary>Обратный отсчет грейса блокировки в формате mm:ss (например, «4:59»).</summary>
    public static string MinutesSeconds(double remainingSeconds)
    {
        var safeSeconds = double.IsFinite(remainingSeconds)
            ? (int)Math.Ceiling(Math.Clamp(remainingSeconds, 0, LimiterConstants.BlockGraceSeconds))
            : 0;
        return $"{safeSeconds / 60}:{safeSeconds % 60:00}";
    }

    /// <summary>Точный остаток для hover-слоя топливной шкалы: «2 ч 30 мин».</summary>
    public static string HoursMinutes(int totalMinutes)
    {
        var safe = Math.Max(0, totalMinutes);
        return IsRussian()
            ? $"{safe / 60} ч {safe % 60:00} мин"
            : $"{safe / 60}h {safe % 60:00}m";
    }

    /// <summary>«Уже 1 час 14 минут» / «Уже 21 минуту»: винительный падеж, живой сеанс игры.</summary>
    public static string ActiveSession(int seconds)
    {
        var totalMinutes = Math.Max(0, seconds) / 60;
        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;

        if (!IsRussian())
        {
            var minuteUnit = minutes == 1 ? "minute" : "minutes";
            return hours == 0
                ? $"Already {minutes} {minuteUnit}"
                : minutes == 0
                    ? $"Already {hours} {(hours == 1 ? "hour" : "hours")}"
                    : $"Already {hours} {(hours == 1 ? "hour" : "hours")} {minutes} {minuteUnit}";
        }

        if (hours == 0)
        {
            return $"Уже {minutes} {MinutesAccusative(minutes)}";
        }

        return minutes == 0
            ? $"Уже {hours} {HoursNominative(hours)}"
            : $"Уже {hours} {HoursNominative(hours)} {minutes} {MinutesAccusative(minutes)}";
    }

    /// <summary>Обратный отсчет: «1 ч 05 мин», «5 мин 30 сек» или «40 сек».</summary>
    public static string Countdown(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero)
        {
            return IsRussian() ? "0 сек" : "0 sec";
        }

        if (remaining.TotalHours >= 1)
        {
            return IsRussian()
                ? $"{(int)remaining.TotalHours} ч {remaining.Minutes:00} мин"
                : $"{(int)remaining.TotalHours}h {remaining.Minutes:00}m";
        }

        if (remaining.TotalMinutes >= 1)
        {
            return IsRussian()
                ? $"{remaining.Minutes} мин {remaining.Seconds:00} сек"
                : $"{remaining.Minutes}m {remaining.Seconds:00}s";
        }

        return IsRussian() ? $"{remaining.Seconds} сек" : $"{remaining.Seconds}s";
    }

    /// <summary>Длительность блокировки: «1 дн 02 ч», «3 ч 15 мин» или «45 мин».</summary>
    public static string Duration(TimeSpan duration)
    {
        if (duration.TotalDays >= 1)
        {
            return IsRussian()
                ? $"{(int)duration.TotalDays} дн {duration.Hours:00} ч"
                : $"{(int)duration.TotalDays}d {duration.Hours:00}h";
        }

        if (duration.TotalHours >= 1)
        {
            return IsRussian()
                ? $"{(int)duration.TotalHours} ч {duration.Minutes:00} мин"
                : $"{(int)duration.TotalHours}h {duration.Minutes:00}m";
        }

        return IsRussian() ? $"{Math.Max(0, duration.Minutes)} мин" : $"{Math.Max(0, duration.Minutes)}m";
    }

    // ---- Компактные форматы карточек блокировок ----

    /// <summary>Компактный интервал: «45 мин», «3 ч 15 мин», «1 д 22 ч».</summary>
    public static string Relative(TimeSpan remaining)
    {
        var safe = remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;

        if (safe.TotalDays >= 1)
        {
            var days = (int)safe.TotalDays;
            var hours = safe.Hours;

            if (hours == 0)
            {
                return IsRussian() ? $"{days} д" : $"{days}d";
            }

            return IsRussian() ? $"{days} д {hours} ч" : $"{days}d {hours}h";
        }

        if (safe.TotalHours >= 1)
        {
            var hours = (int)safe.TotalHours;
            var minutes = safe.Minutes;

            if (minutes == 0)
            {
                return IsRussian() ? $"{hours} ч" : $"{hours}h";
            }

            return IsRussian() ? $"{hours} ч {minutes} мин" : $"{hours}h {minutes}m";
        }

        var totalMinutes = Math.Max(0, safe.Minutes);
        return IsRussian() ? $"{totalMinutes} мин" : $"{totalMinutes}m";
    }

    /// <summary>Длительность пресета быстрой блокировки: «30 м», «1 ч», «1 ч 30 м».</summary>
    public static string CompactDuration(int totalMinutes)
    {
        var safe = Math.Max(0, totalMinutes);
        var hours = safe / 60;
        var minutes = safe % 60;

        if (hours == 0)
        {
            return IsRussian() ? $"{minutes} м" : $"{minutes}m";
        }

        if (minutes == 0)
        {
            return IsRussian() ? $"{hours} ч" : $"{hours}h";
        }

        return IsRussian() ? $"{hours} ч {minutes} м" : $"{hours}h {minutes}m";
    }

    /// <summary>Компактный диапазон с днём недели: «Пн, 14 дек · 07:00 -> Вт 07:00».</summary>
    public static string CompactRange(DateTimeOffset startLocal, DateTimeOffset endLocal)
    {
        var now = DateTime.Now;
        var startText = $"{DayMonth(startLocal.DateTime, now)} · {startLocal:HH:mm}";

        if (endLocal.Date == startLocal.Date)
        {
            return $"{startText} -> {endLocal:HH:mm}";
        }

        var sameMonth = endLocal.Year == startLocal.Year && endLocal.Month == startLocal.Month;
        var endText = sameMonth
            ? $"{WeekdayShort(endLocal.DayOfWeek)} {endLocal:HH:mm}"
            : $"{DayMonth(endLocal.DateTime, now)} {endLocal:HH:mm}";

        return $"{startText} -> {endText}";
    }

    /// <summary>Дни недели по битовой маске: «Пн-Чт», «Пт, Вс», «Пн-Вс».</summary>
    public static string DaysMask(int daysMask)
    {
        var tokens = new List<string>();
        var day = 0;

        while (day < 7)
        {
            if ((daysMask & (1 << day)) == 0)
            {
                day++;
                continue;
            }

            var last = day;
            while (last + 1 < 7 && (daysMask & (1 << (last + 1))) != 0)
            {
                last++;
            }

            if (last - day + 1 >= 3)
            {
                tokens.Add($"{WeekdayShort(DayFromIndex(day))}-{WeekdayShort(DayFromIndex(last))}");
            }
            else
            {
                for (var index = day; index <= last; index++)
                {
                    tokens.Add(WeekdayShort(DayFromIndex(index)));
                }
            }

            day = last + 1;
        }

        return string.Join(", ", tokens);
    }

    /// <summary>Интервал правила в локальном времени: «22:00 -> 07:00».</summary>
    public static string MinuteInterval(int startMinuteOfDay, int endMinuteOfDay) =>
        $"{Clock(startMinuteOfDay)} -> {Clock(endMinuteOfDay)}";

    /// <summary>Минуты от полуночи в виде «22:00».</summary>
    public static string Clock(int minuteOfDay)
    {
        var safe = Math.Clamp(minuteOfDay, 0, 24 * 60);
        return $"{safe / 60:00}:{safe % 60:00}";
    }

    /// <summary>«Сегодня», «Завтра» или короткое имя дня недели для будущей/прошедшей даты.</summary>
    public static string DayWord(DateTime targetLocal, DateTime nowLocal)
    {
        var delta = (targetLocal.Date - nowLocal.Date).Days;

        return delta switch
        {
            0 => IsRussian() ? "Сегодня" : "Today",
            1 => IsRussian() ? "Завтра" : "Tomorrow",
            -1 => IsRussian() ? "Вчера" : "Yesterday",
            _ => WeekdayShort(targetLocal.DayOfWeek)
        };
    }

    /// <summary>Время по игре в сводке: «&lt; 1м», «45м», «1ч 05м».</summary>
    public static string Playtime(int seconds)
    {
        if (seconds < 60)
        {
            return IsRussian() ? "< 1м" : "< 1m";
        }

        var totalMinutes = seconds / 60;

        if (totalMinutes < 60)
        {
            return IsRussian() ? $"{totalMinutes}м" : $"{totalMinutes}m";
        }

        return IsRussian()
            ? $"{totalMinutes / 60}ч {totalMinutes % 60:00}м"
            : $"{totalMinutes / 60}h {totalMinutes % 60:00}m";
    }

    /// <summary>Минуты лимита: «120 мин».</summary>
    public static string Minutes(int minutes) => minutes < 0
        ? "-"
        : IsRussian() ? $"{minutes} мин" : $"{minutes} min";

    /// <summary>Подпись деления линейки топливной шкалы: «0ч», «45м», «1ч», «1.5ч».</summary>
    public static string RulerLabel(double minutes)
    {
        if (minutes < 0.5)
        {
            return IsRussian() ? "0ч" : "0h";
        }

        if (minutes < 59.5)
        {
            return IsRussian() ? $"{Math.Round(minutes):0}м" : $"{Math.Round(minutes):0}m";
        }

        var hours = minutes / 60.0;
        var suffix = IsRussian() ? "ч" : "h";
        return Math.Abs(hours - Math.Round(hours)) < 0.05
            ? $"{Math.Round(hours):0}{suffix}"
            : hours.ToString("0.#", CultureInfo.InvariantCulture) + suffix;
    }

    private static bool IsRussian() =>
        string.Equals(LocalizationManager.Current.EffectiveLanguage, LanguageConstants.Russian, StringComparison.Ordinal);

    private static string DayMonth(DateTime value, DateTime now)
    {
        var text = $"{WeekdayShort(value.DayOfWeek)}, {value.Day} {MonthShort(value.Month)}";
        return value.Year == now.Year ? text : $"{text} {value.Year}";
    }

    /// <summary>Дата и время дедлайна: «13 дек, 22:00» или «Dec 13, 22:00».</summary>
    public static string DayMonthTime(DateTime value)
    {
        var text = $"{value.Day} {MonthShort(value.Month)}, {value:HH:mm}";

        if (IsRussian())
        {
            return text;
        }

        return $"{MonthShort(value.Month)} {value.Day}, {value:HH:mm}";
    }

    private static DayOfWeek DayFromIndex(int index) => (DayOfWeek)((index + 1) % 7);

    private static string WeekdayShort(DayOfWeek day)
    {
        var index = ((int)day + 6) % 7;

        if (IsRussian())
        {
            return index switch
            {
                0 => "Пн",
                1 => "Вт",
                2 => "Ср",
                3 => "Чт",
                4 => "Пт",
                5 => "Сб",
                _ => "Вс"
            };
        }

        return index switch
        {
            0 => "Mon",
            1 => "Tue",
            2 => "Wed",
            3 => "Thu",
            4 => "Fri",
            5 => "Sat",
            _ => "Sun"
        };
    }

    private static string MonthShort(int month)
    {
        if (IsRussian())
        {
            return month switch
            {
                1 => "янв",
                2 => "фев",
                3 => "мар",
                4 => "апр",
                5 => "май",
                6 => "июн",
                7 => "июл",
                8 => "авг",
                9 => "сен",
                10 => "окт",
                11 => "ноя",
                _ => "дек"
            };
        }

        return month switch
        {
            1 => "Jan",
            2 => "Feb",
            3 => "Mar",
            4 => "Apr",
            5 => "May",
            6 => "Jun",
            7 => "Jul",
            8 => "Aug",
            9 => "Sep",
            10 => "Oct",
            11 => "Nov",
            _ => "Dec"
        };
    }

    private static string HoursShort() => IsRussian() ? "ч" : "h";

    private static string MinutesShort() => IsRussian() ? "мин" : "min";

    private static string HoursNominative(int hours) => (hours % 100) switch
    {
        >= 11 and <= 14 => "часов",
        _ => (hours % 10) switch
        {
            1 => "час",
            2 or 3 or 4 => "часа",
            _ => "часов"
        }
    };

    private static string MinutesAccusative(int minutes) => (minutes % 100) switch
    {
        >= 11 and <= 14 => "минут",
        _ => (minutes % 10) switch
        {
            1 => "минуту",
            2 or 3 or 4 => "минуты",
            _ => "минут"
        }
    };
}
