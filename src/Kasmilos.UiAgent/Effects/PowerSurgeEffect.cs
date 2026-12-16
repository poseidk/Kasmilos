using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace Kasmilos.UiAgent.Effects;

/// <summary>
/// Pixel shader «Power Surge» (ps_3_0): волна-раскрытие от скруглённого прямоугольника
/// кнопки «Запустить» с преломлением, хроматической аберрацией и радиальным размытием.
/// </summary>
public sealed class PowerSurgeEffect : ShaderEffect
{
    private static readonly PixelShader Shader = new()
    {
        UriSource = new Uri(
            "pack://application:,,,/Kasmilos.UiAgent;component/Shaders/PowerSurgeEffect.ps",
            UriKind.Absolute)
    };

    public static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty(
        nameof(Input),
        typeof(PowerSurgeEffect),
        0);

    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress),
        typeof(double),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(0d, PixelShaderConstantCallback(0)));

    public static readonly DependencyProperty CenterXProperty = DependencyProperty.Register(
        nameof(CenterX),
        typeof(double),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(0d, PixelShaderConstantCallback(1)));

    public static readonly DependencyProperty CenterYProperty = DependencyProperty.Register(
        nameof(CenterY),
        typeof(double),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(0d, PixelShaderConstantCallback(2)));

    public static readonly DependencyProperty HalfWidthProperty = DependencyProperty.Register(
        nameof(HalfWidth),
        typeof(double),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(0d, PixelShaderConstantCallback(3)));

    public static readonly DependencyProperty HalfHeightProperty = DependencyProperty.Register(
        nameof(HalfHeight),
        typeof(double),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(0d, PixelShaderConstantCallback(4)));

    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(
        nameof(CornerRadius),
        typeof(double),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(0d, PixelShaderConstantCallback(5)));

    public static readonly DependencyProperty MaxDistanceProperty = DependencyProperty.Register(
        nameof(MaxDistance),
        typeof(double),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(1d, PixelShaderConstantCallback(6)));

    public static readonly DependencyProperty ViewWidthProperty = DependencyProperty.Register(
        nameof(ViewWidth),
        typeof(double),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(1d, PixelShaderConstantCallback(7)));

    public static readonly DependencyProperty ViewHeightProperty = DependencyProperty.Register(
        nameof(ViewHeight),
        typeof(double),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(1d, PixelShaderConstantCallback(8)));

    public static readonly DependencyProperty RingWidthProperty = DependencyProperty.Register(
        nameof(RingWidth),
        typeof(double),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(24d, PixelShaderConstantCallback(9)));

    public static readonly DependencyProperty RefractStrengthProperty = DependencyProperty.Register(
        nameof(RefractStrength),
        typeof(double),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(4d, PixelShaderConstantCallback(10)));

    public static readonly DependencyProperty ChromaStrengthProperty = DependencyProperty.Register(
        nameof(ChromaStrength),
        typeof(double),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(3d, PixelShaderConstantCallback(11)));

    public static readonly DependencyProperty BlurStrengthProperty = DependencyProperty.Register(
        nameof(BlurStrength),
        typeof(double),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(9d, PixelShaderConstantCallback(12)));

    public static readonly DependencyProperty Card0MinProperty = DependencyProperty.Register(
        nameof(Card0Min),
        typeof(Point),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(new Point(0d, 0d), PixelShaderConstantCallback(13)));

    public static readonly DependencyProperty Card0SizeProperty = DependencyProperty.Register(
        nameof(Card0Size),
        typeof(Size),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(new Size(0d, 0d), PixelShaderConstantCallback(14)));

    public static readonly DependencyProperty Card1MinProperty = DependencyProperty.Register(
        nameof(Card1Min),
        typeof(Point),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(new Point(0d, 0d), PixelShaderConstantCallback(15)));

    public static readonly DependencyProperty Card1SizeProperty = DependencyProperty.Register(
        nameof(Card1Size),
        typeof(Size),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(new Size(0d, 0d), PixelShaderConstantCallback(16)));

    public static readonly DependencyProperty Card2MinProperty = DependencyProperty.Register(
        nameof(Card2Min),
        typeof(Point),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(new Point(0d, 0d), PixelShaderConstantCallback(17)));

    public static readonly DependencyProperty Card2SizeProperty = DependencyProperty.Register(
        nameof(Card2Size),
        typeof(Size),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(new Size(0d, 0d), PixelShaderConstantCallback(18)));

    public static readonly DependencyProperty Card3MinProperty = DependencyProperty.Register(
        nameof(Card3Min),
        typeof(Point),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(new Point(0d, 0d), PixelShaderConstantCallback(19)));

    public static readonly DependencyProperty Card3SizeProperty = DependencyProperty.Register(
        nameof(Card3Size),
        typeof(Size),
        typeof(PowerSurgeEffect),
        new UIPropertyMetadata(new Size(0d, 0d), PixelShaderConstantCallback(20)));

    public PowerSurgeEffect()
    {
        PixelShader = Shader;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(ProgressProperty);
        UpdateShaderValue(CenterXProperty);
        UpdateShaderValue(CenterYProperty);
        UpdateShaderValue(HalfWidthProperty);
        UpdateShaderValue(HalfHeightProperty);
        UpdateShaderValue(CornerRadiusProperty);
        UpdateShaderValue(MaxDistanceProperty);
        UpdateShaderValue(ViewWidthProperty);
        UpdateShaderValue(ViewHeightProperty);
        UpdateShaderValue(RingWidthProperty);
        UpdateShaderValue(RefractStrengthProperty);
        UpdateShaderValue(ChromaStrengthProperty);
        UpdateShaderValue(BlurStrengthProperty);
        UpdateShaderValue(Card0MinProperty);
        UpdateShaderValue(Card0SizeProperty);
        UpdateShaderValue(Card1MinProperty);
        UpdateShaderValue(Card1SizeProperty);
        UpdateShaderValue(Card2MinProperty);
        UpdateShaderValue(Card2SizeProperty);
        UpdateShaderValue(Card3MinProperty);
        UpdateShaderValue(Card3SizeProperty);
    }

    public System.Windows.Media.Brush Input
    {
        get => (System.Windows.Media.Brush)GetValue(InputProperty);
        set => SetValue(InputProperty, value);
    }

    public double Progress
    {
        get => (double)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    public double CenterX
    {
        get => (double)GetValue(CenterXProperty);
        set => SetValue(CenterXProperty, value);
    }

    public double CenterY
    {
        get => (double)GetValue(CenterYProperty);
        set => SetValue(CenterYProperty, value);
    }

    public double HalfWidth
    {
        get => (double)GetValue(HalfWidthProperty);
        set => SetValue(HalfWidthProperty, value);
    }

    public double HalfHeight
    {
        get => (double)GetValue(HalfHeightProperty);
        set => SetValue(HalfHeightProperty, value);
    }

    public double CornerRadius
    {
        get => (double)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public double MaxDistance
    {
        get => (double)GetValue(MaxDistanceProperty);
        set => SetValue(MaxDistanceProperty, value);
    }

    public double ViewWidth
    {
        get => (double)GetValue(ViewWidthProperty);
        set => SetValue(ViewWidthProperty, value);
    }

    public double ViewHeight
    {
        get => (double)GetValue(ViewHeightProperty);
        set => SetValue(ViewHeightProperty, value);
    }

    public double RingWidth
    {
        get => (double)GetValue(RingWidthProperty);
        set => SetValue(RingWidthProperty, value);
    }

    public double RefractStrength
    {
        get => (double)GetValue(RefractStrengthProperty);
        set => SetValue(RefractStrengthProperty, value);
    }

    public double ChromaStrength
    {
        get => (double)GetValue(ChromaStrengthProperty);
        set => SetValue(ChromaStrengthProperty, value);
    }

    public double BlurStrength
    {
        get => (double)GetValue(BlurStrengthProperty);
        set => SetValue(BlurStrengthProperty, value);
    }

    public Point Card0Min
    {
        get => (Point)GetValue(Card0MinProperty);
        set => SetValue(Card0MinProperty, value);
    }

    public Size Card0Size
    {
        get => (Size)GetValue(Card0SizeProperty);
        set => SetValue(Card0SizeProperty, value);
    }

    public Point Card1Min
    {
        get => (Point)GetValue(Card1MinProperty);
        set => SetValue(Card1MinProperty, value);
    }

    public Size Card1Size
    {
        get => (Size)GetValue(Card1SizeProperty);
        set => SetValue(Card1SizeProperty, value);
    }

    public Point Card2Min
    {
        get => (Point)GetValue(Card2MinProperty);
        set => SetValue(Card2MinProperty, value);
    }

    public Size Card2Size
    {
        get => (Size)GetValue(Card2SizeProperty);
        set => SetValue(Card2SizeProperty, value);
    }

    public Point Card3Min
    {
        get => (Point)GetValue(Card3MinProperty);
        set => SetValue(Card3MinProperty, value);
    }

    public Size Card3Size
    {
        get => (Size)GetValue(Card3SizeProperty);
        set => SetValue(Card3SizeProperty, value);
    }
}
