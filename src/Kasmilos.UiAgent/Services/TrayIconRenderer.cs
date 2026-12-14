using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using MediaColor = System.Windows.Media.Color;
using MediaColors = System.Windows.Media.Colors;

namespace Kasmilos.UiAgent.Services;

/// <summary>Визуальное состояние иконки трея. Порядок не важен: приоритет задает ResolveState.</summary>
public enum TrayIconState
{
    CoreStopped,
    BlockedOrExhausted,
    InGameNormal,
    InGameCritical,
    IdleCritical,
    IdleNormal
}

/// <summary>
/// Процедурная иконка трея. Вне игры это крупный силуэт логотипа без кольца; в игре рисуются
/// кольцо остатка дневного лимита и пульсирующая центральная точка.
/// Цвета читаются только из темы (<c>DarkTheme.xaml</c>); код не хранит собственной палитры.
/// </summary>
public sealed class TrayIconRenderer : IDisposable
{
    public const int RatioSteps = 36;
    public const double CriticalThresholdSeconds = 15 * 60;

    private const int SmCxSmIcon = 49;
    private const int MaskSize = 128;
    private const int DefaultIconSize = 32;
    private const int MinIconSize = 16;
    private const int MaxIconSize = 32;

    private const double PulseCycleNormalSeconds = 2.4;
    private const double PulseCycleCriticalSeconds = 1.1;
    private const double PulseMinDiameterRatio = 0.34;
    private const double PulseMaxDiameterRatio = 0.45;

    private readonly Color _off;
    private readonly Color _amber;
    private readonly Color _amberDark;
    private readonly Color _crimson;
    private readonly Color _burgundy;
    private readonly Bitmap? _logoMask;
    private bool _disposed;

    public TrayIconRenderer()
    {
        _off = ThemeColor("TrayIconOffColor", MediaColors.Gray);
        _amber = ThemeColor("TrayIconAmberColor", MediaColors.Goldenrod);
        _amberDark = ThemeColor("TrayIconAmberDarkColor", MediaColors.DarkGoldenrod);
        _crimson = ThemeColor("TrayIconCrimsonColor", MediaColors.Crimson);
        _burgundy = ThemeColor("TrayIconBurgundyColor", MediaColors.Maroon);

        _logoMask = LoadLogoMask();
        IconSize = ResolveIconSize();
    }

    /// <summary>Размер малой иконки трея в пикселях (16..32).</summary>
    public int IconSize { get; }

    public static TrayIconState ResolveState(
        bool coreConnected,
        bool isBlocked,
        bool gameRunning,
        double remainingSeconds)
    {
        if (!coreConnected)
        {
            return TrayIconState.CoreStopped;
        }

        if (isBlocked || remainingSeconds <= 0)
        {
            return TrayIconState.BlockedOrExhausted;
        }

        var critical = remainingSeconds < CriticalThresholdSeconds;

        if (gameRunning)
        {
            return critical ? TrayIconState.InGameCritical : TrayIconState.InGameNormal;
        }

        return critical ? TrayIconState.IdleCritical : TrayIconState.IdleNormal;
    }

    public static bool IsAnimated(TrayIconState state) =>
        state is TrayIconState.InGameNormal or TrayIconState.InGameCritical;

    public static TimeSpan AnimationFrameInterval(TrayIconState state) =>
        state == TrayIconState.InGameCritical
            ? TimeSpan.FromMilliseconds(1000d / 6d)
            : TimeSpan.FromMilliseconds(1000d / 5d);

    public static double PulseCycleSeconds(TrayIconState state) =>
        state == TrayIconState.InGameCritical ? PulseCycleCriticalSeconds : PulseCycleNormalSeconds;

    public static double QuantizeRatio(double ratio) =>
        Math.Round(Math.Clamp(ratio, 0d, 1d) * RatioSteps, MidpointRounding.AwayFromZero) / RatioSteps;

    /// <summary>Рисует иконку для состояния. <paramref name="pulsePhase"/> — фаза пульсации в долях цикла [0,1).</summary>
    public Icon CreateIcon(TrayIconState state, double ratio, double pulsePhase)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        ratio = Math.Clamp(ratio, 0d, 1d);

        var size = Math.Max(MinIconSize, IconSize);
        using var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);

        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.Clear(Color.Transparent);

            if (IsAnimated(state))
            {
                var (trackColor, arcColor, centerColor) = PaletteFor(state);
                var thickness = Math.Max(2f, size * 0.135f);
                var margin = thickness / 2f + 1f;
                var ring = new RectangleF(margin, margin, size - 2f * margin, size - 2f * margin);

                using (var trackPen = new Pen(trackColor, thickness))
                {
                    g.DrawEllipse(trackPen, ring);
                }

                if (ratio > 0d)
                {
                    using var arcPen = new Pen(arcColor, thickness)
                    {
                        StartCap = LineCap.Round,
                        EndCap = LineCap.Round
                    };
                    g.DrawArc(arcPen, Rectangle.Round(ring), -90f, 360f * (float)ratio);
                }

                DrawPulseDot(g, size, centerColor, pulsePhase);
            }
            else
            {
                // Вне игры кольцо не рисуется: только крупный силуэт логотипа по центру.
                var padding = Math.Max(1f, size * 0.03f);
                DrawLogo(g, size, size - 2f * padding, LogoColorFor(state));
            }
        }

        var iconHandle = bitmap.GetHicon();
        try
        {
            using var temporary = Icon.FromHandle(iconHandle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(iconHandle);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _logoMask?.Dispose();
    }

    private Color LogoColorFor(TrayIconState state) => state switch
    {
        TrayIconState.CoreStopped => _off,
        TrayIconState.BlockedOrExhausted => _crimson,
        TrayIconState.IdleCritical => _crimson,
        _ => _amber
    };

    private (Color Track, Color Arc, Color Center) PaletteFor(TrayIconState state) => state switch
    {
        TrayIconState.InGameCritical => (_burgundy, _crimson, _crimson),
        _ => (_amberDark, _amber, _amber)
    };

    private void DrawPulseDot(Graphics g, int size, Color color, double pulsePhase)
    {
        var wave = (Math.Sin(2d * Math.PI * (pulsePhase % 1d)) + 1d) / 2d;
        var diameterRatio = PulseMinDiameterRatio + (PulseMaxDiameterRatio - PulseMinDiameterRatio) * wave;
        var diameter = (float)(size * diameterRatio);
        var offset = (size - diameter) / 2f;

        using var brush = new SolidBrush(color);
        g.FillEllipse(brush, offset, offset, diameter, diameter);
    }

    private void DrawLogo(Graphics g, int size, float logoSize, Color color)
    {
        if (logoSize <= 2f)
        {
            return;
        }

        var offset = (size - logoSize) / 2f;

        if (_logoMask is null)
        {
            // Без маски рисуем нейтральную точку: иконка остается читаемой на панели задач.
            using var brush = new SolidBrush(color);
            g.FillEllipse(brush, offset, offset, logoSize, logoSize);
            return;
        }

        var colorMatrix = new ColorMatrix(
        [
            [color.R / 255f, 0f, 0f, 0f, 0f],
            [0f, color.G / 255f, 0f, 0f, 0f],
            [0f, 0f, color.B / 255f, 0f, 0f],
            [0f, 0f, 0f, 1f, 0f],
            [0f, 0f, 0f, 0f, 1f]
        ]);

        using var attributes = new ImageAttributes();
        attributes.SetColorMatrix(colorMatrix);
        attributes.SetWrapMode(WrapMode.TileFlipXY);

        g.DrawImage(
            _logoMask,
            Rectangle.Round(new RectangleF(offset, offset, logoSize, logoSize)),
            0,
            0,
            _logoMask.Width,
            _logoMask.Height,
            GraphicsUnit.Pixel,
            attributes);
    }

    private static int ResolveIconSize()
    {
        var size = GetSystemMetrics(SmCxSmIcon);
        if (size <= 0)
        {
            size = DefaultIconSize;
        }

        return Math.Clamp(size, MinIconSize, MaxIconSize);
    }

    private static Color ThemeColor(string key, MediaColor fallback)
    {
        var color = ThemeResources.GetColor(key, fallback);
        return Color.FromArgb(color.A, color.R, color.G, color.B);
    }

    /// <summary>
    /// Одноразовая загрузка силуэта: <c>Assets/tray-logo.png</c>, иначе <c>Assets/app.png</c>.
    /// Возвращает белый битмап, альфа-канал которого и есть маска знака; цвет задается при отрисовке.
    /// </summary>
    private static Bitmap? LoadLogoMask()
    {
        string[] candidates =
        [
            "pack://application:,,,/Assets/tray-logo.png",
            "pack://application:,,,/Assets/app.png"
        ];

        foreach (var candidate in candidates)
        {
            try
            {
                var resource = System.Windows.Application.GetResourceStream(new Uri(candidate));
                if (resource?.Stream is null)
                {
                    continue;
                }

                using (resource.Stream)
                using (var loaded = new Bitmap(resource.Stream))
                {
                    var mask = BuildMask(loaded);
                    if (mask is not null)
                    {
                        return mask;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
            {
                // Файла нет или формат нечитаем: пробуем следующий источник.
            }
        }

        return null;
    }

    private static Bitmap? BuildMask(Bitmap source)
    {
        var width = source.Width;
        var height = source.Height;
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        using var normalized = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(normalized))
        {
            g.DrawImage(source, 0, 0, width, height);
        }

        var data = normalized.LockBits(
            new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);

        byte[] pixels;
        int stride;
        try
        {
            stride = data.Stride;
            pixels = new byte[stride * height];
            Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
        }
        finally
        {
            normalized.UnlockBits(data);
        }

        byte AlphaAt(int x, int y) => pixels[(y * stride) + (x * 4) + 3];

        float LuminanceAt(int x, int y)
        {
            var index = (y * stride) + (x * 4);
            return (0.299f * pixels[index + 2]) + (0.587f * pixels[index + 1]) + (0.114f * pixels[index]);
        }

        var transparentBackground =
            AlphaAt(0, 0) < 32 && AlphaAt(width - 1, 0) < 32 &&
            AlphaAt(0, height - 1) < 32 && AlphaAt(width - 1, height - 1) < 32;

        Func<int, int, float> weight;
        if (transparentBackground)
        {
            weight = (x, y) => AlphaAt(x, y) / 255f;
        }
        else
        {
            // Непрозрачная подложка: отделяем светлый силуэт знака от темного фона по яркости.
            var maxLuminance = 0f;
            for (var y = 0; y < height; y += 2)
            {
                for (var x = 0; x < width; x += 2)
                {
                    var luminance = LuminanceAt(x, y);
                    if (luminance > maxLuminance)
                    {
                        maxLuminance = luminance;
                    }
                }
            }

            var threshold = Math.Max(80f, maxLuminance * 0.55f);
            weight = (x, y) => LuminanceAt(x, y) >= threshold ? 1f : 0f;
        }

        var minX = width;
        var minY = height;
        var maxX = -1;
        var maxY = -1;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (weight(x, y) <= 0.02f)
                {
                    continue;
                }

                if (x < minX)
                {
                    minX = x;
                }

                if (x > maxX)
                {
                    maxX = x;
                }

                if (y < minY)
                {
                    minY = y;
                }

                if (y > maxY)
                {
                    maxY = y;
                }
            }
        }

        if (maxX < minX || maxY < minY)
        {
            return null;
        }

        var boxWidth = maxX - minX + 1;
        var boxHeight = maxY - minY + 1;

        float Sample(float sourceX, float sourceY)
        {
            var x0 = Math.Clamp((int)MathF.Floor(sourceX), minX, maxX);
            var y0 = Math.Clamp((int)MathF.Floor(sourceY), minY, maxY);
            var x1 = Math.Min(x0 + 1, maxX);
            var y1 = Math.Min(y0 + 1, maxY);
            var tx = sourceX - x0;
            var ty = sourceY - y0;

            var top = weight(x0, y0) * (1f - tx) + weight(x1, y0) * tx;
            var bottom = weight(x0, y1) * (1f - tx) + weight(x1, y1) * tx;
            return top * (1f - ty) + bottom * ty;
        }

        var mask = new Bitmap(MaskSize, MaskSize, PixelFormat.Format32bppArgb);
        var maskData = mask.LockBits(
            new Rectangle(0, 0, MaskSize, MaskSize), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);

        try
        {
            var maskStride = maskData.Stride;
            var maskPixels = new byte[maskStride * MaskSize];

            for (var y = 0; y < MaskSize; y++)
            {
                var sourceY = minY + (((y + 0.5f) * boxHeight / MaskSize) - 0.5f);
                for (var x = 0; x < MaskSize; x++)
                {
                    var sourceX = minX + (((x + 0.5f) * boxWidth / MaskSize) - 0.5f);
                    var alpha = (byte)Math.Clamp((int)MathF.Round(Sample(sourceX, sourceY) * 255f), 0, 255);

                    var index = (y * maskStride) + (x * 4);
                    maskPixels[index] = 255;
                    maskPixels[index + 1] = 255;
                    maskPixels[index + 2] = 255;
                    maskPixels[index + 3] = alpha;
                }
            }

            Marshal.Copy(maskPixels, 0, maskData.Scan0, maskPixels.Length);
        }
        finally
        {
            mask.UnlockBits(maskData);
        }

        return mask;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}
