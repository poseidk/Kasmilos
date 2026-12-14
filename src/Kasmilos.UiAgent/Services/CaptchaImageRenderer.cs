using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using FlowDirection = System.Windows.FlowDirection;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace Kasmilos.UiAgent.Services;

/// <summary>
/// Рисует текст капчи в <see cref="BitmapSource"/>. Текст существует только в виде пикселей:
/// его нельзя выделить, скопировать или прочитать через UI Automation.
/// </summary>
internal static class CaptchaImageRenderer
{
    private const double FontSize = 14.5;
    private const double LineHeight = 22;
    private const double Padding = 16;
    private const double CornerRadius = 10;

    public static BitmapSource Render(string text, double width, double height, double pixelsPerDip)
    {
        var background = new SolidColorBrush(ThemeResources.GetColor(
            "CaptchaBackgroundColor", Color.FromRgb(0x10, 0x15, 0x1E)));
        var frame = new Pen(
            new SolidColorBrush(ThemeResources.GetColor("CaptchaBorderColor", Color.FromRgb(0x2C, 0x36, 0x48))),
            1);
        var textBrush = new SolidColorBrush(ThemeResources.GetColor(
            "CaptchaTextColor", Color.FromRgb(0xE8, 0xED, 0xF5)));
        background.Freeze();
        frame.Freeze();
        textBrush.Freeze();

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var card = new Rect(0.5, 0.5, Math.Max(1, width - 1), Math.Max(1, height - 1));
            dc.DrawRoundedRectangle(background, frame, card, CornerRadius, CornerRadius);

            dc.PushClip(new RectangleGeometry(card, CornerRadius, CornerRadius));
            DrawGrid(dc, width, height);
            dc.Pop();

            DrawText(dc, text, width, height, textBrush, pixelsPerDip);
        }

        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(width * pixelsPerDip),
            (int)Math.Ceiling(height * pixelsPerDip),
            96 * pixelsPerDip,
            96 * pixelsPerDip,
            PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();

        return bitmap;
    }

    /// <summary>Тонкая диагональная сетка: мешает распознаванию, но не перекрывает буквы.</summary>
    private static void DrawGrid(DrawingContext dc, double width, double height)
    {
        var gridPen = new Pen(
            new SolidColorBrush(ThemeResources.GetColor("CaptchaGridColor", Color.FromArgb(0x12, 0x9F, 0xB4, 0xD0))),
            0.6);
        gridPen.Freeze();

        const double spacing = 26;
        for (var x = -height; x < width + height; x += spacing)
        {
            dc.DrawLine(gridPen, new Point(x, 0), new Point(x + height, height));
        }
    }

    private static void DrawText(
        DrawingContext dc, string text, double width, double height, Brush brush, double pixelsPerDip)
    {
        var typeface = new Typeface(
            ResolveFontFamily(), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        var lines = WrapLines(text, typeface, brush, Math.Max(40, width - (2 * Padding)), pixelsPerDip);
        if (lines.Count == 0)
        {
            return;
        }

        var blockHeight = lines.Count * LineHeight;
        var y = Math.Max(Padding, (height - blockHeight) / 2);

        foreach (var line in lines)
        {
            var formatted = new FormattedText(
                line,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                FontSize,
                brush,
                pixelsPerDip);

            dc.DrawText(formatted, new Point(Padding, y));
            y += LineHeight;
        }
    }

    private static List<string> WrapLines(
        string text, Typeface typeface, Brush brush, double maxWidth, double pixelsPerDip)
    {
        var lines = new List<string>();
        var current = new StringBuilder();

        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = current.Length == 0 ? word : current + " " + word;

            if (Measurement(candidate, typeface, brush, pixelsPerDip) > maxWidth && current.Length > 0)
            {
                lines.Add(current.ToString());
                current.Clear();
                current.Append(word);
                continue;
            }

            current.Clear();
            current.Append(candidate);
        }

        if (current.Length > 0)
        {
            lines.Add(current.ToString());
        }

        return lines;
    }

    private static FontFamily ResolveFontFamily() =>
        System.Windows.Application.Current?.TryFindResource("FontFamilyMono") as FontFamily
        ?? System.Windows.SystemFonts.MessageFontFamily;

    private static double Measurement(string text, Typeface typeface, Brush brush, double pixelsPerDip) =>
        new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            FontSize,
            brush,
            pixelsPerDip).WidthIncludingTrailingWhitespace;
}
