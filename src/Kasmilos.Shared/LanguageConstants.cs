namespace Kasmilos.Shared;

/// <summary>
/// Shared localization constants: language codes and the registry key
/// through which Kasmilos.Setup passes the install-time language to Kasmilos.UiAgent.
/// </summary>
public static class LanguageConstants
{
    public const string Russian = "ru";
    public const string English = "en";
    public const string Chinese = "zh";

    /// <summary>HKLM key where Setup stores the language selected at install time.</summary>
    public const string RegistryKeyPath = @"SOFTWARE\Kasmilos";

    /// <summary>REG_SZ value under <see cref="RegistryKeyPath"/> holding the language code.</summary>
    public const string RegistryValueName = "Language";
}
