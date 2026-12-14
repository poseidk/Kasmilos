using System.Security.Cryptography;
using System.Text;
using Kasmilos.Shared;

namespace Kasmilos.Core.Services;

/// <summary>
/// Выданная задача капчи. <see cref="ExpiresAtUtc"/> нужен только для отображения в UiAgent,
/// само истечение проверяется по монотонному <see cref="Environment.TickCount64"/>.
/// </summary>
public sealed record EmergencyChallenge(Guid ChallengeId, string Text, int MinTypingSeconds, DateTimeOffset ExpiresAtUtc);

public readonly record struct EmergencyValidationResult(bool Success, string Message, bool Invalidate);

/// <summary>
/// Экстренная разблокировка: выдает длинную английскую фразу и принимает ее только
/// при точном посимвольном совпадении и не раньше минимального времени ввода.
/// </summary>
public sealed class EmergencyChallengeService
{
    public const int MinTypingSeconds = 25;
    public const int MinTextLength = 350;
    public const int MaxTextLength = 420;

    private const int MinSentenceLength = 45;
    private const int MaxSentenceLength = 58;
    private const int SentenceAttempts = 24;

    private static readonly TimeSpan ChallengeTtl = TimeSpan.FromMinutes(15);
    private static readonly char[] AllowedPunctuation = ['.', ',', '!', '?', ':', '-', '\''];

    private readonly object _gate = new();
    private ActiveChallenge? _active;

    /// <summary>Создает новую задачу; предыдущая активная задача перестает действовать.</summary>
    public EmergencyChallenge Issue()
    {
        var text = ComposeText();
        var issuedAtTick = Environment.TickCount64;
        var challenge = new EmergencyChallenge(
            Guid.NewGuid(),
            text,
            MinTypingSeconds,
            DateTimeOffset.UtcNow.Add(ChallengeTtl));

        lock (_gate)
        {
            _active = new ActiveChallenge(
                challenge.ChallengeId,
                text,
                issuedAtTick,
                issuedAtTick + (long)ChallengeTtl.TotalMilliseconds);
        }

        return challenge;
    }

    /// <summary>
    /// Проверяет ответ и потребляет задачу. Несовпавший текст сбрасывает задачу,
    /// слишком быстрый ввод — нет: пользователь может подтвердить тот же текст повторно.
    /// </summary>
    public EmergencyValidationResult ValidateAndConsume(Guid challengeId, string? answer)
    {
        lock (_gate)
        {
            var active = _active;
            if (active is null || active.ChallengeId != challengeId)
            {
                return new EmergencyValidationResult(false, EmergencyChallengeMessages.ChallengeUnknown, false);
            }

            var nowTick = Environment.TickCount64;
            if (nowTick > active.ExpiresAtTick64)
            {
                _active = null;
                return new EmergencyValidationResult(false, EmergencyChallengeMessages.ChallengeExpired, false);
            }

            if (nowTick - active.IssuedAtTick64 < MinTypingSeconds * 1000L)
            {
                return new EmergencyValidationResult(false, EmergencyChallengeMessages.TooFast, false);
            }

            if (!string.Equals(active.ExpectedText, answer ?? string.Empty, StringComparison.Ordinal))
            {
                _active = null;
                return new EmergencyValidationResult(false, EmergencyChallengeMessages.TextMismatch, true);
            }

            _active = null;
            return new EmergencyValidationResult(true, EmergencyChallengeMessages.Accepted, false);
        }
    }

    private static string ComposeText()
    {
        // Повторная попытка нужна только на случай, если санитайзер укоротил текст на границе диапазона.
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var text = Sanitize(ComposeDraft());
            if (text.Length is >= MinTextLength and <= MaxTextLength)
            {
                return text;
            }
        }

        // Страховка: добираем длину повтором нейтрального предложения с обрезкой по границе слова.
        var builder = new StringBuilder();
        while (builder.Length < MinTextLength + 20)
        {
            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append(FallbackSentence);
        }

        var fallback = builder.ToString();
        return fallback.Length > MaxTextLength ? TrimToLength(fallback, MaxTextLength) : fallback;
    }

    /// <summary>6-7 единиц текста (предложения и фразы); последняя единица добирает общую длину.</summary>
    private static string ComposeDraft()
    {
        var unitCount = RandomNumberGenerator.GetInt32(6, 8);
        var units = new List<string>(unitCount);

        for (var i = 0; i < unitCount - 1; i++)
        {
            units.Add(BuildSentence());
        }

        var lengthSoFar = Measure(units);
        units.Add(BuildTail(
            Math.Max(20, MinTextLength + 2 - lengthSoFar),
            Math.Max(24, MaxTextLength - lengthSoFar)));

        return string.Join(' ', units);
    }

    private static int Measure(List<string> units) =>
        units.Count == 0 ? 0 : units.Sum(unit => unit.Length) + units.Count - 1;

    /// <summary>
    /// Финальная единица: предложение, при необходимости удлиненное придаточными оборотами.
    /// Остается одним предложением, поэтому общее число единиц не растет.
    /// </summary>
    private static string BuildTail(int minLength, int maxLength)
    {
        var sentence = BuildSentence();
        var text = sentence.EndsWith('?')
            // Вопросительный хвост превращаем в утверждение, чтобы к нему можно было добавить оборот.
            ? sentence[..^1] + "."
            : sentence.TrimEnd('.');

        var guard = 0;

        while (text.Length < minLength && guard++ < 6)
        {
            var room = maxLength - text.Length - 2;
            if (room < 12)
            {
                break;
            }

            var clause = TrimToLength(Pick(TailClauses), room).TrimEnd('.');
            if (clause.Length < 10)
            {
                break;
            }

            text = text.TrimEnd('.') + Pick(Connectors) + char.ToLowerInvariant(clause[0]) + clause[1..] + ".";
        }

        return text.Length > maxLength ? TrimToLength(text, maxLength) : text;
    }

    private static string BuildSentence()
    {
        for (var attempt = 0; attempt < SentenceAttempts; attempt++)
        {
            var writer = new StringBuilder();
            switch (RandomNumberGenerator.GetInt32(0, 8))
            {
                case 0:
                    writer.Append("We ").Append(Concat(
                        RandomNumberGenerator.GetInt32(0, 2) == 0 ? "collect" : "examine",
                        "the",
                        Adjective(),
                        Noun(),
                        Place(),
                        "."));
                    break;

                case 1:
                    writer.Append(Starter()).Append(", ").Append(Concat(
                        Adverb(),
                        "the",
                        Adjective(),
                        Noun(),
                        VerbPast(),
                        Plural(),
                        "."));
                    break;

                case 2:
                    writer.Append("Please ").Append(Concat(
                        RandomNumberGenerator.GetInt32(0, 2) == 0 ? "sort" : "wrap",
                        "the",
                        Adjective(),
                        Plural(),
                        Time(),
                        "."));
                    break;

                case 3:
                    writer.Append(Concat(
                        "The",
                        Adjective(),
                        Noun(),
                        "was",
                        Adjective(),
                        "so the",
                        Plural(),
                        VerbPast(),
                        "."));
                    break;

                case 4:
                    writer.Append("Don't ").Append(Concat(
                        RandomNumberGenerator.GetInt32(0, 2) == 0 ? "open" : "borrow",
                        "the",
                        Adjective(),
                        Noun(),
                        "until",
                        TimePlain(),
                        "."));
                    break;

                case 5:
                    writer.Append("If ").Append(Concat(
                        Number(),
                        Plural(),
                        "arrive,",
                        "the",
                        Noun(),
                        "stays",
                        Adjective(),
                        "."));
                    break;

                case 6:
                    writer.Append(Concat(
                        "Note",
                        "this:",
                        "the",
                        Adjective(),
                        Noun(),
                        VerbPast(),
                        Number(),
                        Plural(),
                        "."));
                    break;

                default:
                    writer.Append("Who ").Append(Concat(
                        VerbPast(),
                        "the",
                        Adjective(),
                        Noun(),
                        Place(),
                        "?"));
                    break;
            }

            var sentence = writer.ToString();
            if (sentence.Length >= MinSentenceLength && sentence.Length <= MaxSentenceLength)
            {
                return sentence;
            }
        }

        return TrimToLength(
            "The quiet harbor kept three brass compasses under the old stone bridge.", MaxSentenceLength);
    }

    /// <summary>Обрезает по границе слова, убирает висячие служебные слова и закрывает точкой.</summary>
    private static string TrimToLength(string text, int maxLength)
    {
        var limit = maxLength - 1;
        if (text.Length <= limit)
        {
            return text;
        }

        var cut = text.LastIndexOf(' ', Math.Min(limit, text.Length - 1));
        if (cut <= 0)
        {
            return string.Empty;
        }

        var words = text[..cut].Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 0 && TrailingStopWords.Contains(words[^1], StringComparer.OrdinalIgnoreCase))
        {
            words.RemoveAt(words.Count - 1);
        }

        if (words.Count == 0)
        {
            return string.Empty;
        }

        return string.Join(' ', words).TrimEnd(',', ':', '-') + ".";
    }

    /// <summary>Оставляет только разрешенный печатный ASCII и схлопывает пробелы.</summary>
    private static string Sanitize(string text)
    {
        var builder = new StringBuilder(text.Length);

        foreach (var c in text)
        {
            var isAllowed = c is >= 'A' and <= 'Z'
                or >= 'a' and <= 'z'
                or >= '0' and <= '9'
                || AllowedPunctuation.Contains(c);

            if (isAllowed)
            {
                builder.Append(c);
            }
            else if (c == ' ')
            {
                builder.Append(' ');
            }
        }

        var cleaned = builder.ToString();

        // Схлопываем повторные пробелы и убираем пробел перед знаком препинания.
        while (cleaned.Contains("  ", StringComparison.Ordinal))
        {
            cleaned = cleaned.Replace("  ", " ", StringComparison.Ordinal);
        }

        foreach (var mark in AllowedPunctuation)
        {
            cleaned = cleaned.Replace($" {mark}", mark.ToString(), StringComparison.Ordinal);
        }

        return cleaned.Trim();
    }

    private static string Concat(params string[] words) => string.Join(' ', words);

    private static string Pick(string[] pool) => pool[RandomNumberGenerator.GetInt32(0, pool.Length)];

    private static string Adjective() => Pick(Adjectives);

    private static string Noun() => Pick(Nouns);

    private static string Plural() => Pick(Plurals);

    private static string VerbBase() => Pick(VerbsBase);

    private static string VerbPast() => Pick(VerbsPast);

    private static string Adverb() => Pick(Adverbs);

    private static string Time() => Pick(Times);

    /// <summary>Формы времени без предлога — для шаблонов вида "until {time}".</summary>
    private static string TimePlain() => Pick(TimesPlain);

    private static string Place() => Pick(Places);

    private static string Starter() => Pick(Starters);

    /// <summary>Случайное число 2-4 цифры, без ведущих нулей.</summary>
    private static string Number() => RandomNumberGenerator.GetInt32(0, 3) switch
    {
        0 => RandomNumberGenerator.GetInt32(10, 100).ToString(),
        1 => RandomNumberGenerator.GetInt32(100, 1000).ToString(),
        _ => RandomNumberGenerator.GetInt32(1000, 10000).ToString()
    };

    private static readonly string[] Adjectives =
    [
        "amber", "brisk", "clever", "curious", "distant", "eager", "faint", "gentle", "hollow",
        "idle", "jolly", "keen", "lucky", "mellow", "noble", "narrow", "quiet", "rapid", "silent",
        "tidy", "uneven", "vivid", "witty", "young", "zealous", "broken", "polished", "frozen",
        "tangled", "spacious", "sturdy", "ancient", "modern", "patient", "reckless", "sunlit"
    ];

    private static readonly string[] Nouns =
    [
        "lantern", "harbor", "meadow", "compass", "thimble", "orchard", "signal", "kettle",
        "marble", "canyon", "corridor", "engine", "feather", "garden", "island", "journal",
        "keyboard", "ladder", "mirror", "parcel", "quarry", "ribbon", "saddle", "telescope",
        "umbrella", "village", "window", "yacht", "battery", "cabinet", "detour", "ember",
        "fortress", "gravity", "hazard", "insight", "junction", "kilogram", "lighthouse"
    ];

    private static readonly string[] Plurals =
    [
        "lanterns", "harbors", "meadows", "compasses", "thimbles", "orchards", "signals",
        "kettles", "marbles", "canyons", "corridors", "engines", "feathers", "gardens",
        "islands", "journals", "ladders", "mirrors", "parcels", "ribbons", "saddles",
        "telescopes", "umbrellas", "villages", "windows", "yachts", "batteries", "cabinets",
        "detours", "embers", "fortresses", "hazards", "insights", "junctions"
    ];

    private static readonly string[] VerbsBase =
    [
        "collect", "deliver", "examine", "follow", "gather", "hide", "ignore", "join", "keep",
        "lower", "measure", "notice", "open", "paint", "question", "repair", "sort", "trace",
        "unfold", "verify", "weigh", "wrap", "carry", "compare", "describe", "arrange",
        "borrow", "count", "draw", "exchange"
    ];

    private static readonly string[] VerbsPast =
    [
        "collected", "delivered", "examined", "followed", "gathered", "hid", "ignored", "joined",
        "kept", "lowered", "measured", "noticed", "opened", "painted", "questioned", "repaired",
        "sorted", "traced", "unfolded", "verified", "weighed", "wrapped", "carried", "compared",
        "described", "arranged", "borrowed", "counted", "drew", "exchanged"
    ];

    private static readonly string[] Adverbs =
    [
        "quietly", "slowly", "briefly", "carefully", "honestly", "patiently", "suddenly",
        "softly", "warmly", "rarely", "eagerly", "calmly", "steadily", "gently", "politely"
    ];

    private static readonly string[] Times =
    [
        "at dawn", "after lunch", "before sunrise", "on Monday", "at 7 o'clock", "at noon",
        "after the storm", "near midnight", "on a rainy day", "at dusk", "late tonight"
    ];

    private static readonly string[] TimesPlain =
    [
        "dawn", "noon", "midnight", "sunset", "sunrise", "Monday", "the morning",
        "the evening", "the storm ends", "the bell rings"
    ];

    /// <summary>Служебные слова, которые нельзя оставлять в конце обрезанной фразы.</summary>
    private static readonly string[] TrailingStopWords =
    [
        "the", "a", "an", "and", "but", "while", "then", "of", "to", "in", "on", "at",
        "near", "with", "past", "small", "that", "this", "its", "didn't", "don't"
    ];

    private static readonly string[] Places =
    [
        "near the old gate", "beside the river", "under the wooden bridge", "across the square",
        "behind the silent mill", "inside the empty hall", "along the narrow lane",
        "at the harbor wall", "past the frozen fountain", "beyond the stone arch"
    ];

    private static readonly string[] Starters =
    [
        "Meanwhile", "Later", "Besides", "However", "Sometimes", "Everyone", "Someone", "Tonight"
    ];

    /// <summary>Придаточные обороты для добивки финальной единицы до нужной длины.</summary>
    private static readonly string[] TailClauses =
    [
        "nobody counted the small lanterns again",
        "two buckets stayed by the wall",
        "the kettle did not complain",
        "a narrow ladder leaned against the mill",
        "four parcels waited under the old bridge",
        "the engine hummed politely in the corridor",
        "the silver compass spun very slowly",
        "the harbor lights blinked at dusk",
        "three quiet boats drifted past the arch",
        "the notebook lay open on the bench",
        "the orchard gate creaked at noon",
        "the old mirror reflected the frozen garden"
    ];

    private static readonly string[] Connectors =
    [
        ", and ", ", while ", ", but ", ", because ", ", so "
    ];

    private const string FallbackSentence =
        "The quiet harbor kept three polished compasses under the old stone bridge while the lanterns waited.";

    private sealed record ActiveChallenge(Guid ChallengeId, string ExpectedText, long IssuedAtTick64, long ExpiresAtTick64);
}
