using System.Windows;
using System.Windows.Media;
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace Kasmilos.UiAgent.Services;

/// <summary>
/// Доступ к токенам темы из кода. Цвета, метрики и шрифты существуют только в ResourceDictionary,
/// поэтому код читает их по семантическим ключам и не держит собственной палитры.
/// </summary>
internal static class ThemeResources
{
    public static Brush GetBrush(string key) =>
        Application.Current?.TryFindResource(key) as Brush ?? throw Missing(key);

    public static Brush GetBrush(string key, Brush fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? fallback;

    public static Color GetColor(string key) =>
        Application.Current?.TryFindResource(key) is Color color ? color : throw Missing(key);

    public static Color GetColor(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) is Color color ? color : fallback;

    public static double GetFontSize(string key) =>
        Application.Current?.TryFindResource(key) is double size ? size : throw Missing(key);

    public static Thickness GetThickness(string key) =>
        Application.Current?.TryFindResource(key) is Thickness thickness ? thickness : throw Missing(key);

    private static InvalidOperationException Missing(string key) =>
        new($"Ресурс темы '{key}' не найден.");
}
