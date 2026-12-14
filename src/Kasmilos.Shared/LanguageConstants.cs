namespace Kasmilos.Shared;

/// <summary>
/// Общие константы локализации. Строковые коды языков и путь к ключу реестра,
/// через который Kasmilos.Setup передает выбранный при установке язык в Kasmilos.UiAgent.
/// </summary>
public static class LanguageConstants
{
    public const string Russian = "ru";
    public const string English = "en";
    public const string Chinese = "zh";

    /// <summary>Ключ реестра HKLM, в котором Setup сохраняет выбранный при установке язык.</summary>
    public const string RegistryKeyPath = @"SOFTWARE\Kasmilos";

    /// <summary>Параметр REG_SZ внутри <see cref="RegistryKeyPath"/> с кодом языка.</summary>
    public const string RegistryValueName = "Language";
}
