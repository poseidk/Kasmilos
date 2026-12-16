using System.IO;
using System.Text.Json;
using Kasmilos.Shared;

namespace Kasmilos.UiAgent.Services;

/// <summary>Пользовательские настройки звука UiAgent.</summary>
public sealed class UiSettings
{
    /// <summary>ID основного устройства вывода; пусто до первого запуска, <see cref="UiSettingsStore.DisabledDeviceId"/> - явно выбрано «Нет».</summary>
    public string PrimaryDeviceId { get; set; } = string.Empty;

    /// <summary>Громкость основного устройства на время сигнала, 5..100 % с шагом 5.</summary>
    public int PrimaryVolumePercent { get; set; } = LimiterConstants.DefaultAlertVolumePercent;

    /// <summary>Оповещение основного устройства: только звук или без оповещений.</summary>
    public AudioAlertMode PrimaryAlertMode { get; set; } = AudioAlertMode.SoundOnly;

    /// <summary>Дополнительное устройство (наушники); null - не настроено, <see cref="UiSettingsStore.DisabledDeviceId"/> - явно выбрано «Нет».</summary>
    public string? SecondaryDeviceId { get; set; }

    /// <summary>Оповещение дополнительного устройства (независимо от основного).</summary>
    public AudioAlertMode SecondaryAlertMode { get; set; } = AudioAlertMode.SoundOnly;

    /// <summary>Код языка, выбранный пользователем вручную; null - выбор ещё не делался.</summary>
    public string? Language { get; set; }

    /// <summary>Ревизия обучения, которую пользователь уже прошел или пропустил.</summary>
    public int CompletedOnboardingRevision { get; set; }

    /// <summary>Локальный кэш последнего найденного обновления; null до первой проверки.</summary>
    public UpdateCache? UpdateCache { get; set; }

    public UiSettings Clone() => new()
    {
        PrimaryDeviceId = PrimaryDeviceId,
        PrimaryVolumePercent = PrimaryVolumePercent,
        PrimaryAlertMode = PrimaryAlertMode,
        SecondaryDeviceId = SecondaryDeviceId,
        SecondaryAlertMode = SecondaryAlertMode,
        Language = Language,
        CompletedOnboardingRevision = CompletedOnboardingRevision,
        UpdateCache = UpdateCache?.Clone()
    };
}

/// <summary>Хранит настройки звука в <c>%LocalAppData%\Kasmilos\ui-settings.json</c>.</summary>
public sealed class UiSettingsStore
{
    public const int MinVolumePercent = 5;
    public const int MaxVolumePercent = 100;
    public const int VolumeStepPercent = 5;

    /// <summary>Актуальная ревизия обучения для v1.0.0.</summary>
    public const int CurrentOnboardingRevision = 1;

    /// <summary>Маркер явного выбора «Нет» в списках аудиоустройств.</summary>
    public const string DisabledDeviceId = "__none__";

    public static bool IsDisabledDeviceId(string? deviceId) =>
        string.Equals(deviceId, DisabledDeviceId, StringComparison.OrdinalIgnoreCase);

    public static bool IsRealDeviceId(string? deviceId) =>
        !string.IsNullOrWhiteSpace(deviceId) && !IsDisabledDeviceId(deviceId);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General)
    {
        WriteIndented = true
    };

    private readonly object _gate = new();
    private UiSettings _current;

    public UiSettingsStore()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kasmilos",
            "ui-settings.json"))
    {
    }

    public UiSettingsStore(string settingsPath)
    {
        SettingsPath = settingsPath;
        _current = Load();
    }

    public string SettingsPath { get; }

    /// <summary>Снимок настроек: читатели не видят незавершенных изменений.</summary>
    public UiSettings Current
    {
        get
        {
            lock (_gate)
            {
                return _current.Clone();
            }
        }
    }

    public void Update(Action<UiSettings> mutate)
    {
        lock (_gate)
        {
            mutate(_current);
            Normalize(_current);
            Save(_current);
        }
    }

    public static int NormalizeVolume(int percent) =>
        Math.Clamp((int)Math.Round(percent / (double)VolumeStepPercent) * VolumeStepPercent, MinVolumePercent, MaxVolumePercent);

    /// <summary>Валидирует код языка; неизвестное значение трактуется как «пользователь ещё не выбирал».</summary>
    public static string? NormalizeLanguage(string? language) =>
        language?.Trim().ToLowerInvariant() switch
        {
            LanguageConstants.Russian => LanguageConstants.Russian,
            LanguageConstants.English => LanguageConstants.English,
            LanguageConstants.Chinese => LanguageConstants.Chinese,
            _ => null
        };

    private UiSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
            {
                return new UiSettings();
            }

            var json = File.ReadAllText(SettingsPath);
            var settings = JsonSerializer.Deserialize<UiSettings>(json, JsonOptions);
            if (settings is null)
            {
                return new UiSettings();
            }

            Normalize(settings);
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new UiSettings();
        }
    }

    private void Save(UiSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            var tempPath = SettingsPath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, SettingsPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Настройки звука не критичны: при ошибке записи действуют значения в памяти.
        }
    }

    private static void Normalize(UiSettings settings)
    {
        settings.PrimaryDeviceId ??= string.Empty;
        settings.PrimaryVolumePercent = NormalizeVolume(settings.PrimaryVolumePercent);
        settings.PrimaryAlertMode = NormalizeAlertMode(settings.PrimaryAlertMode);
        settings.SecondaryAlertMode = NormalizeAlertMode(settings.SecondaryAlertMode);
        settings.Language = NormalizeLanguage(settings.Language);
        settings.CompletedOnboardingRevision = Math.Max(0, settings.CompletedOnboardingRevision);

        if (settings.UpdateCache is { } updateCache)
        {
            updateCache.Version ??= string.Empty;
            updateCache.Severity = UpdateSeverities.IsValid(updateCache.Severity)
                ? updateCache.Severity
                : UpdateSeverities.Optional;
            updateCache.DownloadUrl ??= string.Empty;
            updateCache.Sha256 ??= string.Empty;
            updateCache.InstallerSignature ??= string.Empty;
            updateCache.ManifestSignature ??= string.Empty;
            updateCache.SummaryRu ??= string.Empty;
            updateCache.SummaryEn ??= string.Empty;
        }

        if (string.IsNullOrWhiteSpace(settings.SecondaryDeviceId)
            || (IsRealDeviceId(settings.PrimaryDeviceId)
                && IsRealDeviceId(settings.SecondaryDeviceId)
                && string.Equals(settings.SecondaryDeviceId, settings.PrimaryDeviceId, StringComparison.OrdinalIgnoreCase)))
        {
            settings.SecondaryDeviceId = null;
        }
    }

    /// <summary>Пока голос скрыт в UI, «Голос и звук» и неизвестное значение сводятся к «Звук».</summary>
    public static AudioAlertMode NormalizeAlertMode(AudioAlertMode mode) =>
        mode == AudioAlertMode.None ? AudioAlertMode.None : AudioAlertMode.SoundOnly;
}
