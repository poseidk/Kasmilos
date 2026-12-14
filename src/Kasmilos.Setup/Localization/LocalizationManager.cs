using System.Globalization;
using System.Windows;
using Kasmilos.Shared;

namespace Kasmilos.Setup.Localization;

/// <summary>Язык из выпадающего списка: код и подпись пункта меню (ключ словаря).</summary>
public sealed record LanguageOption(string Code, string LabelKey);

/// <summary>
/// Менеджер локализации установщика. Словари - нативные WPF ResourceDictionary из Localization/*.xaml.
/// Базовый язык - ru.xaml: поверх него накладываются только непустые значения выбранного языка,
/// поэтому en.xaml и zh.xaml остаются чистыми шаблонами и не могут обнулить ни одну строку.
/// </summary>
public sealed class LocalizationManager
{
    public const string BaseLanguage = LanguageConstants.Russian;

    /// <summary>Все поддерживаемые загрузчиком языки; zh заложен, но скрыт из меню установщика.</summary>
    private static readonly string[] SupportedLanguages =
    [
        LanguageConstants.Russian,
        LanguageConstants.English,
        LanguageConstants.Chinese
    ];

    /// <summary>Языки, показываемые в выпадающем списке. zh скрыт, но готов к добавлению.</summary>
    public static readonly LanguageOption[] MenuLanguages =
    [
        new(LanguageConstants.English, "LanguageMenuEnglish"),
        new(LanguageConstants.Russian, "LanguageMenuRussian")
    ];

    private static readonly string ComponentName =
        typeof(LocalizationManager).Assembly.GetName().Name ?? "Kasmilos.Setup";

    private string _currentLanguage = BaseLanguage;
    private ResourceDictionary? _appliedDictionary;

    public static LocalizationManager Current { get; } = new();

    private LocalizationManager()
    {
    }

    /// <summary>Событие смены языка: C#-код перерисовывает динамические тексты без перезапуска окна.</summary>
    public event EventHandler? LanguageChanged;

    /// <summary>Текущий выбранный язык.</summary>
    public string CurrentLanguage => _currentLanguage;

    /// <summary>Код языка для записи в реестр: только ru или en, zh сохраняется как en.</summary>
    public string PersistedLanguage =>
        string.Equals(_currentLanguage, LanguageConstants.Russian, StringComparison.Ordinal)
            ? LanguageConstants.Russian
            : LanguageConstants.English;

    /// <summary>Автовыбор языка по языку ОС: ru для русской локали, иначе en.</summary>
    public static string DetectSystemLanguage() =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals(
            LanguageConstants.Russian,
            StringComparison.OrdinalIgnoreCase)
            ? LanguageConstants.Russian
            : LanguageConstants.English;

    /// <summary>Подключает словарь без события: вызывается на старте до создания окон.</summary>
    /// <param name="language">Принудительный язык из --lang; null или неизвестный код означает автовыбор.</param>
    public void Initialize(string? language = null)
    {
        _currentLanguage = Normalize(language) ?? DetectSystemLanguage();
        ApplyDictionary();
    }

    /// <summary>Применяет язык на лету: подменяет словарь в Application.Resources и поднимает LanguageChanged.</summary>
    public void ApplyLanguage(string? language)
    {
        var normalized = Normalize(language);
        if (normalized is null || string.Equals(normalized, _currentLanguage, StringComparison.Ordinal))
        {
            return;
        }

        _currentLanguage = normalized;
        ApplyDictionary();
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Строка из активного словаря. Неизвестный ключ возвращается как есть.</summary>
    public string GetText(string key) =>
        Application.Current?.TryFindResource(key) is string value ? value : key;

    /// <summary>Строка-шаблон с подстановкой аргументов; при ошибке формата возвращается шаблон.</summary>
    public string GetText(string key, params object?[] args)
    {
        var template = GetText(key);
        if (args.Length == 0)
        {
            return template;
        }

        try
        {
            return string.Format(CultureInfo.CurrentCulture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    private void ApplyDictionary()
    {
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        var merged = app.Resources.MergedDictionaries;
        if (_appliedDictionary is not null)
        {
            merged.Remove(_appliedDictionary);
        }

        _appliedDictionary = BuildDictionary(_currentLanguage);
        merged.Add(_appliedDictionary);
    }

    private static ResourceDictionary BuildDictionary(string language)
    {
        var baseDictionary = new ResourceDictionary { Source = DictionaryUri(BaseLanguage) };

        if (string.Equals(language, BaseLanguage, StringComparison.Ordinal))
        {
            return baseDictionary;
        }

        var overlay = new ResourceDictionary { Source = DictionaryUri(language) };
        foreach (var key in overlay.Keys.Cast<object?>().Where(key => key is not null).ToList())
        {
            if (overlay[key!] is string value && !string.IsNullOrEmpty(value))
            {
                baseDictionary[key!] = value;
            }
        }

        return baseDictionary;
    }

    private static Uri DictionaryUri(string language) =>
        new($"pack://application:,,,/{ComponentName};component/Localization/{language}.xaml", UriKind.Absolute);

    private static string? Normalize(string? language)
    {
        var code = language?.Trim().Trim('"').ToLowerInvariant();
        return SupportedLanguages.Contains(code) ? code : null;
    }
}
