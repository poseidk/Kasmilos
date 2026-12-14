using System.Globalization;
using System.Reflection;
using System.Windows;
using Kasmilos.Shared;

namespace Kasmilos.UiAgent.Services;

/// <summary>Язык из выпадающего списка: код и человекочитаемая подпись.</summary>
public sealed record LanguageOption(string Code, string Label);

/// <summary>
/// Менеджер локализации UiAgent. Словари - нативные WPF ResourceDictionary из Localization/*.xaml.
/// Базовый язык - ru.xaml; поверх него накладываются только непустые значения выбранного языка,
/// поэтому en.xaml и zh.xaml остаются чистыми шаблонами с пустыми строками.
/// </summary>
public sealed class LocalizationManager
{
    public const string BaseLanguage = LanguageConstants.Russian;

    /// <summary>Все поддерживаемые загрузчиком языки; zh заложен, но скрыт из UI-меню.</summary>
    private static readonly string[] SupportedLanguages =
    [
        LanguageConstants.Russian,
        LanguageConstants.English,
        LanguageConstants.Chinese
    ];

    private readonly string _componentName;
    private string _currentLanguage = BaseLanguage;
    private bool _currentLanguageHasTranslations = true;
    private ResourceDictionary? _appliedDictionary;

    public static LocalizationManager Current { get; } = new();

    private LocalizationManager()
    {
        var name = Assembly.GetExecutingAssembly().GetName().Name;
        _componentName = string.IsNullOrWhiteSpace(name) ? "Kasmilos.UiAgent" : name;
    }

    /// <summary>Событие смены языка: C#-код (трей, статусы, подписи шкалы) перерисовывает себя без перезапуска окна.</summary>
    public event EventHandler? LanguageChanged;

    /// <summary>Текущий выбранный язык.</summary>
    public string CurrentLanguage => _currentLanguage;

    /// <summary>
    /// Язык, реально используемый форматтерами. Пока у en/zh нет переводов, склонения и единицы
    /// времени остаются русскими и совпадают с текстами фолбэка.
    /// </summary>
    public string EffectiveLanguage =>
        _currentLanguageHasTranslations ? _currentLanguage : BaseLanguage;

    /// <summary>Языки, показываемые в выпадающем списке. zh скрыт, но готов к добавлению.</summary>
    public IReadOnlyList<LanguageOption> VisibleLanguages { get; } =
    [
        new(LanguageConstants.English, "English"),
        new(LanguageConstants.Russian, "Русский")
    ];

    /// <summary>Автовыбор языка по языку ОС: ru для русской локали, иначе en.</summary>
    public static string DetectSystemLanguage() =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals(LanguageConstants.Russian, StringComparison.OrdinalIgnoreCase)
            ? LanguageConstants.Russian
            : LanguageConstants.English;

    /// <summary>Строка из активного словаря. Неизвестный ключ возвращается как есть.</summary>
    public string GetText(string key) =>
        System.Windows.Application.Current?.TryFindResource(key) is string value ? value : key;

    /// <summary>
    /// Строка-шаблон из активного словаря с подстановкой аргументов. Битый шаблон
    /// (лишние или несовпадающие плейсхолдеры в переводе) не должен ронять UI: отдается сырой текст.
    /// </summary>
    public string GetText(string key, params object?[] args)
    {
        if (System.Windows.Application.Current?.TryFindResource(key) is not string template)
        {
            return key;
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

    /// <summary>Подключает словарь без смены языка: используется при старте до создания окон.</summary>
    public void Initialize() => ApplyDictionary();

    /// <summary>Применяет язык: подменяет словарь в Application.Resources и поднимает LanguageChanged.</summary>
    public void ApplyLanguage(string? language)
    {
        var normalized = Normalize(language);
        if (string.Equals(normalized, _currentLanguage, StringComparison.Ordinal))
        {
            return;
        }

        _currentLanguage = normalized;
        ApplyDictionary();
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyDictionary()
    {
        var app = System.Windows.Application.Current;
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

    private ResourceDictionary BuildDictionary(string language)
    {
        var baseDictionary = new ResourceDictionary { Source = DictionaryUri(BaseLanguage) };

        if (string.Equals(language, BaseLanguage, StringComparison.Ordinal))
        {
            _currentLanguageHasTranslations = true;
            return baseDictionary;
        }

        var hasTranslations = false;
        var overlay = new ResourceDictionary { Source = DictionaryUri(language) };

        foreach (var key in overlay.Keys.Cast<object?>().Where(key => key is not null).ToList())
        {
            if (overlay[key!] is string value && !string.IsNullOrEmpty(value))
            {
                hasTranslations = true;
                baseDictionary[key!] = value;
            }
        }

        _currentLanguageHasTranslations = hasTranslations;
        return baseDictionary;
    }

    private Uri DictionaryUri(string language) =>
        new($"pack://application:,,,/{_componentName};component/Localization/{language}.xaml", UriKind.Absolute);

    private static string Normalize(string? language)
    {
        var code = language?.Trim().ToLowerInvariant();
        return SupportedLanguages.Contains(code!) ? code! : DetectSystemLanguage();
    }
}
