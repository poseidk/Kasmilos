using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Kasmilos.UiAgent.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Cursors = System.Windows.Input.Cursors;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using UserControl = System.Windows.Controls.UserControl;

namespace Kasmilos.UiAgent.Controls;

/// <summary>Снимок эпизода для оверлея обучения: ключи текста, точка/эпизод и состояние кнопок.</summary>
public sealed record OnboardingStepView(
    string TitleKey,
    string BodyKey,
    int DotIndex,
    int EpisodeIndex,
    int EpisodeCount,
    bool IsFirst,
    bool IsLast,
    OnboardingCardPlacement Placement,
    double? MaxCardWidth = null,
    Rect? PlacementBounds = null,
    Rect? ContainerBounds = null,
    bool MatchSpotlightHeight = false,
    bool MatchSpotlightWidth = false);

/// <summary>
/// Spotlight-оверлей пошагового обучения: затемнение с вырезом-подсветкой, компактная карточка
/// с вертикальными точками и секторным ореолом, двухфазные переходы и перехват быстрых кликов.
/// </summary>
public partial class OnboardingOverlay : UserControl
{
    private const double VeilTargetOpacity = 0.68;
    private const double SpotlightPadding = 8;
    private const double CardMargin = 16;
    private const double CardGap = 18d;
    private const double ReferenceInset = 6d;
    private const int IntroVeilMs = 240;
    private const int IntroCardDelayMs = 70;
    private const int IntroCardMs = 240;
    private const int TransitionSpotlightMs = 220;
    private const int TransitionCardDelayMs = 60;
    private const int TransitionCardMs = 320;
    private const int TransitionDotMs = 360;
    private const int FastThresholdMs = 450;
    private const int FastSpotlightMs = 110;
    private const int FastCardDelayMs = 20;
    private const int FastCardMs = 180;
    private const int FastDotMs = 140;
    private const int IntroDotMs = 420;
    private const double MaxCardWidth = 400;
    private const double MinCardWidth = 300;
    private const string OneOffScheduleTitleKey = "OnboardingStep23Title";
    private const double CompactTitleLineHeight = 18d;
    private const double CompactBodyLineHeight = 15d;

    public event EventHandler? BackRequested;

    public event EventHandler? NextRequested;

    public event EventHandler? SkipRequested;

    public event EventHandler? Closed;

    private readonly Grid[] _dotHalos;
    private readonly Path[] _dotSectors;
    private readonly Ellipse[] _dotDots;
    private readonly AnimatableDouble[] _dotAngles;

    private Brush _dotLitBrush = Brushes.White;
    private Brush _dotDimBrush = Brushes.Gray;
    private bool _dotVisualsInitialized;
    private readonly double _defaultCardMinHeight;
    private readonly double _defaultTitleLineHeight;
    private readonly double _defaultBodyLineHeight;
    private readonly Grid? _cardTextColumn;
    private readonly StackPanel? _cardButtonsPanel;
    private double? _scheduleBaselineHeight;

    private bool _open;
    private bool _closing;
    private bool _hasDragZone;
    private Rect _dragZone;
    private DateTime _lastTransitionAt = DateTime.MinValue;
    private int _closeVersion;
    private int _entryVersion;
    private int _cursorAnimationVersion;

    public OnboardingOverlay()
    {
        InitializeComponent();
        _defaultCardMinHeight = Card.MinHeight;
        _defaultTitleLineHeight = double.IsNaN(TitleText.LineHeight) ? 20d : TitleText.LineHeight;
        _defaultBodyLineHeight = double.IsNaN(BodyText.LineHeight) ? 18d : BodyText.LineHeight;

        if (Card.Child is Grid cardGrid)
        {
            _cardTextColumn = cardGrid.Children
                .OfType<Grid>()
                .FirstOrDefault(child => Grid.GetColumn(child) == 1);
            _cardButtonsPanel = _cardTextColumn?.Children
                .OfType<StackPanel>()
                .FirstOrDefault(child => Grid.GetRow(child) == 2);
        }

        _dotHalos = [DotHalo0, DotHalo1, DotHalo2, DotHalo3, DotHalo4];
        _dotSectors = [DotSector0, DotSector1, DotSector2, DotSector3, DotSector4];
        _dotDots = [Dot0, Dot1, Dot2, Dot3, Dot4];
        _dotAngles = [new AnimatableDouble(), new AnimatableDouble(), new AnimatableDouble(), new AnimatableDouble(), new AnimatableDouble()];

        for (var i = 0; i < _dotAngles.Length; i++)
        {
            var index = i;
            _dotAngles[i].ValueChanged = angle => UpdateSectorGeometry(index, angle);
        }
    }

    public bool IsActive => _open;

    public void SetDragZone(Rect dragZone)
    {
        _dragZone = dragZone;
        _hasDragZone = !dragZone.IsEmpty;
    }

    /// <summary>Показывает оверлей: пауза уже выдержана хостом, здесь плавное появление вуали и карточки.</summary>
    public void Begin(OnboardingStepView view, Rect targetRect)
    {
        _closeVersion++;
        _entryVersion++;
        _closing = false;
        _open = true;
        _lastTransitionAt = DateTime.MinValue;
        if (view.Placement != OnboardingCardPlacement.ScheduleTopRight)
        {
            _scheduleBaselineHeight = null;
        }

        HideVirtualCursor(animate: false);

        Visibility = Visibility.Visible;
        UpdateLayout();
        VeilFullGeometry.Rect = new Rect(0, 0, Math.Max(0, ActualWidth), Math.Max(0, ActualHeight));

        var normalized = NormalizeTarget(targetRect);

        ResetCardForEntry();
        ApplyStepContent(view, animateText: false, fast: false, delayMs: 0);
        SetStepButtons(view);

        EnsureDotVisuals();
        ResetDotsInstant();
        ApplyDots(view.DotIndex, view.EpisodeIndex, view.EpisodeCount, IntroDotMs, new CubicEase { EasingMode = EasingMode.EaseOut }, IntroCardDelayMs);

        var safeZone = ComputeSafeZone(normalized, view.Placement, view.PlacementBounds);
        var limitBounds = GetLimitBounds(view.ContainerBounds);
        var cardSize = MeasureCardForStep(view, normalized, safeZone, limitBounds);
        var cardPosition = ComputeCardPosition(
            normalized, cardSize, view.Placement, view.PlacementBounds, safeZone, limitBounds, view.MatchSpotlightWidth);
        SetCardPosition(cardPosition);
        Card.Opacity = 0;
        CardShift.Y = 14;

        var radius = RadiusFor(normalized);
        var startRect = InflateAndClamp(normalized, 14);
        SetSpotlightGeometry(startRect, radius);
        SetGlowRect(startRect);
        SpotlightGlow.Opacity = 0;
        VeilPath.Opacity = 0;
        SetGlowCornerRadius(radius);

        UpdateLayout();

        var entering = _entryVersion;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var veilAnim = new DoubleAnimation(0, VeilTargetOpacity, TimeSpan.FromMilliseconds(IntroVeilMs))
        {
            EasingFunction = ease
        };
        VeilPath.BeginAnimation(OpacityProperty, veilAnim);

        var glowFade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(IntroVeilMs))
        {
            EasingFunction = ease
        };
        SpotlightGlow.BeginAnimation(OpacityProperty, glowFade);

        var rectAnim = new RectAnimation(startRect, normalized, TimeSpan.FromMilliseconds(IntroVeilMs))
        {
            EasingFunction = ease
        };
        SpotlightGeometry.BeginAnimation(RectangleGeometry.RectProperty, rectAnim);

        var targetLeft = normalized.X;
        var targetTop = normalized.Y;
        var targetWidth = normalized.Width;
        var targetHeight = normalized.Height;
        var glowLeft = new DoubleAnimation(startRect.X, targetLeft, TimeSpan.FromMilliseconds(IntroVeilMs)) { EasingFunction = ease };
        var glowTop = new DoubleAnimation(startRect.Y, targetTop, TimeSpan.FromMilliseconds(IntroVeilMs)) { EasingFunction = ease };
        var glowWidth = new DoubleAnimation(startRect.Width, targetWidth, TimeSpan.FromMilliseconds(IntroVeilMs)) { EasingFunction = ease };
        var glowHeight = new DoubleAnimation(startRect.Height, targetHeight, TimeSpan.FromMilliseconds(IntroVeilMs)) { EasingFunction = ease };
        SpotlightGlow.BeginAnimation(Canvas.LeftProperty, glowLeft);
        SpotlightGlow.BeginAnimation(Canvas.TopProperty, glowTop);
        SpotlightGlow.BeginAnimation(WidthProperty, glowWidth);
        SpotlightGlow.BeginAnimation(HeightProperty, glowHeight);

        var cardFade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(IntroCardMs))
        {
            BeginTime = TimeSpan.FromMilliseconds(IntroCardDelayMs),
            EasingFunction = ease
        };
        cardFade.Completed += (_, _) =>
        {
            if (!_open || _closing || entering != _entryVersion)
            {
                return;
            }

            Card.Opacity = 1;
        };
        Card.BeginAnimation(OpacityProperty, cardFade);

        var cardSlide = new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(IntroCardMs))
        {
            BeginTime = TimeSpan.FromMilliseconds(IntroCardDelayMs),
            EasingFunction = ease
        };
        CardShift.BeginAnimation(TranslateTransform.YProperty, cardSlide);
    }

    /// <summary>Переход на другой шаг из текущих координат, с ускорением при быстром прокликивании.</summary>
    public void GoToStep(OnboardingStepView view, Rect targetRect)
    {
        if (!_open || _closing)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var fast = _lastTransitionAt != DateTime.MinValue
            && (now - _lastTransitionAt).TotalMilliseconds < FastThresholdMs;
        _lastTransitionAt = now;

        var normalized = NormalizeTarget(targetRect);

        var spotlightMs = fast ? FastSpotlightMs : TransitionSpotlightMs;
        var cardDelayMs = fast ? FastCardDelayMs : TransitionCardDelayMs;
        var cardMs = fast ? FastCardMs : TransitionCardMs;
        var dotMs = fast ? FastDotMs : TransitionDotMs;

        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        AnimateSpotlightTo(normalized, spotlightMs, easeOut);
        ApplyDots(view.DotIndex, view.EpisodeIndex, view.EpisodeCount, dotMs, easeOut, 0);

        ApplyStepContent(view, animateText: true, fast: fast, delayMs: cardDelayMs);
        SetStepButtons(view);
        EnsureCardVisible(cardMs, cardDelayMs, easeOut);

        var safeZone = ComputeSafeZone(normalized, view.Placement, view.PlacementBounds);
        var limitBounds = GetLimitBounds(view.ContainerBounds);
        var cardSize = MeasureCardForStep(view, normalized, safeZone, limitBounds);
        var newPosition = ComputeCardPosition(
            normalized, cardSize, view.Placement, view.PlacementBounds, safeZone, limitBounds, view.MatchSpotlightWidth);
        IEasingFunction cardEase = fast
            ? easeOut
            : new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.2 };
        AnimateCardPosition(newPosition, cardMs, cardDelayMs, cardEase);
    }

    /// <summary>Двигает только spotlight-вырез (для бесшовного перехода между экранами).</summary>
    public void MoveSpotlightTo(Rect targetRect, int durationMs)
    {
        if (!_open || _closing)
        {
            return;
        }

        var normalized = NormalizeTarget(targetRect);
        AnimateSpotlightTo(normalized, durationMs, new CubicEase { EasingMode = EasingMode.EaseOut });
    }

    /// <summary>Плавно скрывает/показывает карточку без смены эпизода.</summary>
    public void AnimateCardOpacity(double targetOpacity, int durationMs)
    {
        if (!_open || _closing)
        {
            return;
        }

        AnimateElementOpacity(Card, targetOpacity, durationMs);
    }

    /// <summary>
    /// Режим обзора для живых демо: вуаль/свечение убираются, карточка становится полупрозрачной,
    /// затем всё плавно возвращается обратно.
    /// </summary>
    public void SetDemoPresentation(bool clear, int durationMs)
    {
        if (!_open || _closing)
        {
            return;
        }

        AnimateElementOpacity(VeilPath, clear ? 0d : VeilTargetOpacity, durationMs);
        AnimateElementOpacity(SpotlightGlow, clear ? 0d : 1d, durationMs);
        AnimateElementOpacity(Card, clear ? 0.37d : 1d, durationMs);
    }

    // ---- Виртуальный курсор ----

    public void ShowVirtualCursor(Point center, bool animate)
    {
        ++_cursorAnimationVersion;
        VirtualCursor.Visibility = Visibility.Visible;
        VirtualCursorScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        VirtualCursorScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        VirtualCursorScale.ScaleX = 1;
        VirtualCursorScale.ScaleY = 1;
        VirtualCursor.BeginAnimation(Canvas.LeftProperty, null);
        VirtualCursor.BeginAnimation(Canvas.TopProperty, null);
        VirtualCursor.BeginAnimation(OpacityProperty, null);
        Canvas.SetLeft(VirtualCursor, center.X - VirtualCursor.Width / 2d);
        Canvas.SetTop(VirtualCursor, center.Y - VirtualCursor.Height / 2d);

        if (!animate)
        {
            VirtualCursor.Opacity = 0.88;
            return;
        }

        VirtualCursor.Opacity = 0;
        var fade = new DoubleAnimation(0, 0.88, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        VirtualCursor.BeginAnimation(OpacityProperty, fade);
    }

    public void MoveVirtualCursor(Point center, int durationMs, IEasingFunction? ease, Action? completed = null)
    {
        if (!_open || _closing)
        {
            return;
        }

        var version = ++_cursorAnimationVersion;
        var targetLeft = center.X - VirtualCursor.Width / 2d;
        var targetTop = center.Y - VirtualCursor.Height / 2d;
        var currentLeft = Canvas.GetLeft(VirtualCursor);
        var currentTop = Canvas.GetTop(VirtualCursor);
        if (double.IsNaN(currentLeft))
        {
            currentLeft = targetLeft;
        }

        if (double.IsNaN(currentTop))
        {
            currentTop = targetTop;
        }

        VirtualCursor.BeginAnimation(Canvas.LeftProperty, null);
        VirtualCursor.BeginAnimation(Canvas.TopProperty, null);
        Canvas.SetLeft(VirtualCursor, currentLeft);
        Canvas.SetTop(VirtualCursor, currentTop);
        VirtualCursor.Visibility = Visibility.Visible;
        VirtualCursor.BeginAnimation(OpacityProperty, null);
        VirtualCursor.Opacity = 0.88;

        if (durationMs <= 0)
        {
            Canvas.SetLeft(VirtualCursor, targetLeft);
            Canvas.SetTop(VirtualCursor, targetTop);
            completed?.Invoke();
            return;
        }

        var easing = ease ?? new CubicEase { EasingMode = EasingMode.EaseOut };
        var leftAnim = new DoubleAnimation(currentLeft, targetLeft, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = easing
        };
        leftAnim.Completed += (_, _) =>
        {
            if (version != _cursorAnimationVersion)
            {
                return;
            }

            VirtualCursor.BeginAnimation(Canvas.LeftProperty, null);
            Canvas.SetLeft(VirtualCursor, targetLeft);
            completed?.Invoke();
        };

        var topAnim = new DoubleAnimation(currentTop, targetTop, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = easing
        };
        topAnim.Completed += (_, _) =>
        {
            if (version != _cursorAnimationVersion)
            {
                return;
            }

            VirtualCursor.BeginAnimation(Canvas.TopProperty, null);
            Canvas.SetTop(VirtualCursor, targetTop);
        };

        VirtualCursor.BeginAnimation(Canvas.LeftProperty, leftAnim);
        VirtualCursor.BeginAnimation(Canvas.TopProperty, topAnim);
    }

    public void PulseVirtualCursor()
    {
        var scale = new DoubleAnimationUsingKeyFrames();
        scale.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        scale.KeyFrames.Add(new EasingDoubleKeyFrame(0.62, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(70))));
        scale.KeyFrames.Add(new EasingDoubleKeyFrame(1.12, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(150))));
        scale.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(230))));
        var scaleY = new DoubleAnimationUsingKeyFrames();
        scaleY.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        scaleY.KeyFrames.Add(new EasingDoubleKeyFrame(0.62, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(70))));
        scaleY.KeyFrames.Add(new EasingDoubleKeyFrame(1.12, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(150))));
        scaleY.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(230))));
        VirtualCursorScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        VirtualCursorScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY);

        var flash = new DoubleAnimationUsingKeyFrames();
        flash.KeyFrames.Add(new EasingDoubleKeyFrame(0.88, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        flash.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(70))));
        flash.KeyFrames.Add(new EasingDoubleKeyFrame(0.88, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(200))));
        VirtualCursor.BeginAnimation(OpacityProperty, flash);
    }

    public void HideVirtualCursor(bool animate)
    {
        var version = ++_cursorAnimationVersion;
        if (!animate)
        {
            VirtualCursor.BeginAnimation(OpacityProperty, null);
            VirtualCursor.BeginAnimation(Canvas.LeftProperty, null);
            VirtualCursor.BeginAnimation(Canvas.TopProperty, null);
            VirtualCursor.Opacity = 0;
            VirtualCursor.Visibility = Visibility.Collapsed;
            return;
        }

        var current = VirtualCursor.Opacity;
        VirtualCursor.BeginAnimation(OpacityProperty, null);
        VirtualCursor.Opacity = current;
        var fade = new DoubleAnimation(current, 0, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        fade.Completed += (_, _) =>
        {
            if (version != _cursorAnimationVersion)
            {
                return;
            }

            VirtualCursor.BeginAnimation(OpacityProperty, null);
            VirtualCursor.Opacity = 0;
            VirtualCursor.Visibility = Visibility.Collapsed;
        };
        VirtualCursor.BeginAnimation(OpacityProperty, fade);
    }

    private void EnsureCardVisible(int durationMs, int delayMs, IEasingFunction ease)
    {
        var current = Card.Opacity;
        if (current >= 0.999)
        {
            return;
        }

        Card.BeginAnimation(OpacityProperty, null);
        Card.Opacity = current;
        Card.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(current, 1d, TimeSpan.FromMilliseconds(durationMs))
            {
                BeginTime = TimeSpan.FromMilliseconds(delayMs),
                EasingFunction = ease
            });
    }

    private static void AnimateElementOpacity(UIElement element, double target, int durationMs)
    {
        if (element is not FrameworkElement frameworkElement)
        {
            return;
        }

        var current = frameworkElement.Opacity;
        frameworkElement.BeginAnimation(OpacityProperty, null);
        frameworkElement.Opacity = current;

        if (durationMs <= 0)
        {
            frameworkElement.Opacity = target;
            return;
        }

        var fade = new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fade.Completed += (_, _) =>
        {
            frameworkElement.BeginAnimation(OpacityProperty, null);
            frameworkElement.Opacity = target;
        };
        frameworkElement.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>Плавное закрытие: сначала уходит карточка, затем гаснет вуаль.</summary>
    public async void Close()
    {
        if (!_open || _closing)
        {
            return;
        }

        _closing = true;
        var version = ++_closeVersion;
        HideVirtualCursor(animate: false);
        SkipShakeTransform.BeginAnimation(TranslateTransform.XProperty, null);
        SkipShakeTransform.X = 0;

        var cardFade = new DoubleAnimation(Card.Opacity, 0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        Card.BeginAnimation(OpacityProperty, cardFade);

        var slide = new DoubleAnimation(CardShift.Y, 8, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        CardShift.BeginAnimation(TranslateTransform.YProperty, slide);

        await Task.Delay(150);

        if (version != _closeVersion)
        {
            return;
        }

        var veilFade = new DoubleAnimation(VeilPath.Opacity, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        VeilPath.BeginAnimation(OpacityProperty, veilFade);

        var glowFade = new DoubleAnimation(SpotlightGlow.Opacity, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        glowFade.Completed += (_, _) =>
        {
            if (version != _closeVersion)
            {
                return;
            }

            Visibility = Visibility.Collapsed;
            _open = false;
            _closing = false;
            Closed?.Invoke(this, EventArgs.Empty);
        };
        SpotlightGlow.BeginAnimation(OpacityProperty, glowFade);
    }

    // ---- Текст, кнопки и кросс-фейд ----

    private void ApplyStepContent(OnboardingStepView view, bool animateText, bool fast, int delayMs)
    {
        if (!animateText)
        {
            CrossfadeCanvas.Children.Clear();
            TitleText.BeginAnimation(OpacityProperty, null);
            BodyText.BeginAnimation(OpacityProperty, null);
            TitleText.Opacity = 1;
            BodyText.Opacity = 1;
            TitleText.SetResourceReference(TextBlock.TextProperty, view.TitleKey);
            BodyText.SetResourceReference(TextBlock.TextProperty, view.BodyKey);
            return;
        }

        var fadeMs = fast ? 110 : 150;
        var beginTime = TimeSpan.FromMilliseconds(delayMs);
        var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(fadeMs))
        {
            BeginTime = beginTime,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var fadeInBody = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(fadeMs))
        {
            BeginTime = beginTime,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        CrossfadeCanvas.Children.Clear();
        AddOutgoingClone(TitleText, CrossfadeCanvas, fast ? 80 : 110, delayMs);
        AddOutgoingClone(BodyText, CrossfadeCanvas, fast ? 80 : 110, delayMs);

        TitleText.BeginAnimation(OpacityProperty, null);
        BodyText.BeginAnimation(OpacityProperty, null);
        TitleText.Opacity = 0;
        BodyText.Opacity = 0;
        TitleText.SetResourceReference(TextBlock.TextProperty, view.TitleKey);
        BodyText.SetResourceReference(TextBlock.TextProperty, view.BodyKey);
        TitleText.BeginAnimation(OpacityProperty, fadeIn);
        BodyText.BeginAnimation(OpacityProperty, fadeInBody);
    }

    private void AddOutgoingClone(TextBlock source, Canvas host, int durationMs, int delayMs)
    {
        if (string.IsNullOrEmpty(source.Text) || source.ActualWidth <= 0 || source.ActualHeight <= 0)
        {
            return;
        }

        var origin = source.TranslatePoint(new Point(0, 0), host);
        var clone = new TextBlock
        {
            Text = source.Text,
            FontFamily = source.FontFamily,
            FontSize = source.FontSize,
            FontWeight = source.FontWeight,
            FontStyle = source.FontStyle,
            Foreground = source.Foreground,
            LineHeight = source.LineHeight,
            TextWrapping = source.TextWrapping,
            TextAlignment = source.TextAlignment,
            Width = source.ActualWidth,
            IsHitTestVisible = false
        };

        Canvas.SetLeft(clone, origin.X);
        Canvas.SetTop(clone, origin.Y);
        host.Children.Add(clone);

        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(durationMs))
        {
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (_, _) => host.Children.Remove(clone);
        clone.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void SetStepButtons(OnboardingStepView view)
    {
        NextButton.SetResourceReference(ContentProperty, view.IsLast ? "OnboardingFinish" : "OnboardingNext");
        BackButton.IsEnabled = !view.IsFirst;
    }

    private void ResetCardForEntry()
    {
        CrossfadeCanvas.Children.Clear();
        Card.BeginAnimation(OpacityProperty, null);
        CardShift.BeginAnimation(TranslateTransform.YProperty, null);
        Card.BeginAnimation(Canvas.LeftProperty, null);
        Card.BeginAnimation(Canvas.TopProperty, null);
        CardShift.Y = 0;
        Card.Opacity = 0;
    }

    private Rect? GetLimitBounds(Rect? containerBounds)
    {
        if (containerBounds is not { Width: > 0, Height: > 0 } container)
        {
            return null;
        }

        return new Rect(
            container.X + ReferenceInset,
            container.Y + ReferenceInset,
            Math.Max(0, container.Width - ReferenceInset * 2),
            Math.Max(0, container.Height - ReferenceInset * 2));
    }

    private Size MeasureCardForStep(
        OnboardingStepView view,
        Rect spotlight,
        Rect? safeZone,
        Rect? limitBounds)
    {
        var maxWidth = safeZone is { } zoneForMeasure ? zoneForMeasure.Width : view.MaxCardWidth;
        double? exactWidth = null;
        double? exactHeight = null;
        double? minHeightOverride = null;
        var compact = view.Placement == OnboardingCardPlacement.ScheduleTopRight;
        var oneOffSchedule = compact && view.TitleKey == OneOffScheduleTitleKey;
        ApplyCardDensity(compact, tight: false);

        if (view.Placement == OnboardingCardPlacement.StatusBottomLeft)
        {
            var statusCardWidth = view.MaxCardWidth ?? MaxCardWidth;
            maxWidth = statusCardWidth;
            exactWidth = safeZone is { Width: > 0 } statusZone
                ? Math.Min(statusCardWidth, statusZone.Width)
                : statusCardWidth;
        }
        else if (compact)
        {
            minHeightOverride = 0;
        }

        if (view.MatchSpotlightWidth && spotlight.Width > 0)
        {
            exactWidth = spotlight.Width;
        }

        if (view.MatchSpotlightHeight && spotlight.Height > 0)
        {
            exactHeight = spotlight.Height;
        }

        // На шагах ограничений карточка держится сбоку от подсветки: ширина ограничена
        // чистым зазором до границы модального окна с выбранной стороны.
        if (view.Placement == OnboardingCardPlacement.Auto
            && view.MatchSpotlightHeight
            && limitBounds is { } limit)
        {
            var leftGap = spotlight.Left - limit.Left - CardGap;
            var rightGap = limit.Right - spotlight.Right - CardGap;
            var preferLeftSide = spotlight.Left + spotlight.Width / 2d
                >= limit.Left + limit.Width / 2d;
            var preferredGap = preferLeftSide ? leftGap : rightGap;
            maxWidth = Math.Min(maxWidth ?? MaxCardWidth, Math.Max(MinCardWidth, preferredGap));
        }

        var measured = MeasureCard(
            maxWidth,
            exactWidth,
            exactHeight,
            minHeightOverride,
            view.Placement == OnboardingCardPlacement.StatusBottomLeft);

        if (oneOffSchedule)
        {
            var baseline = _scheduleBaselineHeight;
            if (baseline is > 0)
            {
                if (measured.Height > baseline.Value + 0.5)
                {
                    ApplyCardDensity(compact: true, tight: true);
                    measured = MeasureCard(maxWidth, exactWidth, exactHeight, minHeightOverride, false);
                }

                measured = MeasureCard(
                    maxWidth, exactWidth, exactHeight ?? baseline.Value, minHeightOverride, false);
            }
        }
        else if (compact)
        {
            _scheduleBaselineHeight = measured.Height;
        }

        return measured;
    }

    private void ApplyCardDensity(bool compact, bool tight)
    {
        var dotMargin = tight ? 2d : compact ? 4d : 16d;
        DotsGrid.Margin = new Thickness(0, dotMargin, 0, dotMargin);
        foreach (var dotRow in DotsGrid.Children.OfType<FrameworkElement>())
        {
            dotRow.Height = tight ? 20 : compact ? 22 : 24;
        }

        if (_cardTextColumn is not null)
        {
            var verticalMargin = tight ? 4d : compact ? 8d : 16d;
            _cardTextColumn.Margin = new Thickness(
                0, verticalMargin, 18, tight ? 4d : compact ? 8d : 14d);
        }

        BodyHost.Margin = new Thickness(0, tight ? 2d : compact ? 4d : 6d, 0, 0);
        if (_cardButtonsPanel is not null)
        {
            _cardButtonsPanel.Margin = new Thickness(0, tight ? 6d : compact ? 10d : 14d, 0, 0);
        }

        TitleText.LineHeight = tight ? CompactTitleLineHeight : _defaultTitleLineHeight;
        BodyText.LineHeight = tight ? CompactBodyLineHeight : _defaultBodyLineHeight;
    }

    private Size MeasureCard(
        double? maxWidthOverride = null,
        double? exactWidth = null,
        double? exactHeight = null,
        double? minHeightOverride = null,
        bool useLayoutPass = false)
    {
        var requestedMax = Math.Min(exactWidth ?? maxWidthOverride ?? MaxCardWidth, 2000d);
        var effectiveMaxWidth = Math.Max(MinCardWidth, requestedMax);
        Card.MinWidth = MinCardWidth;
        Card.MinHeight = minHeightOverride ?? _defaultCardMinHeight;
        Card.MaxWidth = effectiveMaxWidth;

        if (useLayoutPass)
        {
            Card.Width = exactWidth ?? double.NaN;
            Card.Height = exactHeight ?? double.NaN;
            Card.InvalidateMeasure();
            Card.UpdateLayout();

            var layoutWidth = exactWidth ?? Card.DesiredSize.Width;
            if (double.IsNaN(layoutWidth) || layoutWidth <= 0)
            {
                layoutWidth = effectiveMaxWidth;
            }

            layoutWidth = exactWidth ?? Math.Clamp(layoutWidth, MinCardWidth, effectiveMaxWidth);
            if (!exactWidth.HasValue)
            {
                Card.Width = layoutWidth;
                Card.InvalidateMeasure();
                Card.UpdateLayout();
            }

            var layoutHeight = exactHeight
                ?? (Card.ActualHeight > 0 ? Card.ActualHeight : Card.DesiredSize.Height);
            if (double.IsNaN(layoutHeight) || layoutHeight <= 0)
            {
                layoutHeight = 180;
            }

            return new Size(layoutWidth, layoutHeight);
        }

        Card.Width = double.NaN;
        Card.Height = double.NaN;
        Card.Measure(new Size(effectiveMaxWidth, double.PositiveInfinity));

        var width = Card.DesiredSize.Width;
        if (double.IsNaN(width) || width <= 0)
        {
            width = effectiveMaxWidth;
        }

        width = exactWidth ?? Math.Clamp(width, MinCardWidth, effectiveMaxWidth);
        Card.Width = width;
        if (exactHeight.HasValue)
        {
            Card.Height = exactHeight.Value;
        }

        Card.Measure(new Size(width, double.PositiveInfinity));

        var height = exactHeight ?? Card.DesiredSize.Height;
        if (double.IsNaN(height) || height <= 0)
        {
            height = 180;
        }

        return new Size(width, height);
    }

    // ---- Позиционирование карточки ----

    private Rect? ComputeSafeZone(Rect spotlight, OnboardingCardPlacement placement, Rect? placementBounds)
    {
        var viewWidth = ActualWidth > 0 ? ActualWidth : 870;
        var viewHeight = ActualHeight > 0 ? ActualHeight : 530;

        switch (placement)
        {
            case OnboardingCardPlacement.StatusBottomLeft:
            {
                var left = ReferenceInset;
                var top = spotlight.Bottom + ReferenceInset;
                var right = spotlight.Right - ReferenceInset;
                var bottom = viewHeight - ReferenceInset;
                if (right <= left || bottom <= top)
                {
                    return null;
                }

                return new Rect(left, top, right - left, bottom - top);
            }

            case OnboardingCardPlacement.ScheduleTopRight:
            {
                // Эпизоды 2.2 и 2.3 используют общую рамку: верх/право — края MainWindow,
                // лево/низ — границы переключателя вкладок, переданные в PlacementBounds.
                return ComputeScheduleSafeZone(spotlight, placementBounds, viewWidth);
            }

            default:
                return null;
        }
    }

    private Rect? ComputeScheduleSafeZone(Rect spotlight, Rect? placementBounds, double viewWidth)
    {
        var leftBound = placementBounds is { Width: > 0 } bounds
            ? bounds.Left
            : spotlight.Right;
        var bottomBound = placementBounds is { Height: > 0 } boundsBottom
            ? boundsBottom.Bottom
            : spotlight.Top;
        var left = leftBound + ReferenceInset;
        var top = ReferenceInset;
        var right = viewWidth - ReferenceInset;
        var bottom = bottomBound - ReferenceInset;
        if (right <= left || bottom <= top)
        {
            return null;
        }

        return new Rect(left, top, right - left, bottom - top);
    }

    private Point ComputeCardPosition(
        Rect target,
        Size card,
        OnboardingCardPlacement placement,
        Rect? placementBounds,
        Rect? safeZone,
        Rect? limitBounds,
        bool matchSpotlightWidth)
    {
        var viewWidth = ActualWidth > 0 ? ActualWidth : 870;
        var viewHeight = ActualHeight > 0 ? ActualHeight : 530;
        var minX = limitBounds?.Left ?? CardMargin;
        var minY = limitBounds?.Top ?? CardMargin;
        var maxX = limitBounds is { } limit
            ? Math.Max(limit.Left, limit.Right - card.Width)
            : Math.Max(CardMargin, viewWidth - card.Width - CardMargin);
        var maxY = limitBounds is { } limitY
            ? Math.Max(limitY.Top, limitY.Bottom - card.Height)
            : Math.Max(CardMargin, viewHeight - card.Height - CardMargin);

        double ClampX(double x) => Math.Clamp(x, minX, maxX);
        double ClampY(double y) => Math.Clamp(y, minY, maxY);

        if (placement == OnboardingCardPlacement.UpperZone)
        {
            var upperX = ClampX((viewWidth - card.Width) / 2d);
            var upperY = ClampY(18d);
            return new Point(upperX, upperY);
        }

        if (placement is OnboardingCardPlacement.ScheduleTopRight or OnboardingCardPlacement.StatusBottomLeft)
        {
            if (safeZone is { } zone)
            {
                var centeredX = zone.Width >= card.Width
                    ? zone.Left + (zone.Width - card.Width) / 2d
                    : zone.Left;
                var centeredY = zone.Height >= card.Height
                    ? zone.Top + (zone.Height - card.Height) / 2d
                    : zone.Top;
                return new Point(Math.Max(0d, centeredX), Math.Max(0d, centeredY));
            }

            return placement == OnboardingCardPlacement.ScheduleTopRight
                ? new Point(
                    Math.Max(ReferenceInset, viewWidth - ReferenceInset - card.Width),
                    ReferenceInset)
                : new Point(
                    ReferenceInset,
                    Math.Max(ReferenceInset, viewHeight - ReferenceInset - card.Height));
        }

        if (matchSpotlightWidth)
        {
            var alignedX = Math.Clamp(
                target.Left,
                ReferenceInset,
                Math.Max(ReferenceInset, viewWidth - card.Width - ReferenceInset));
            var aboveY = target.Top - card.Height - CardGap;
            if (aboveY >= minY)
            {
                return new Point(alignedX, aboveY);
            }

            var belowY = target.Bottom + CardGap;
            if (belowY + card.Height <= viewHeight - ReferenceInset)
            {
                return new Point(alignedX, belowY);
            }

            return new Point(alignedX, ClampY(aboveY));
        }

        var candidates = new[]
        {
            new Point(target.Left + (target.Width - card.Width) / 2d, target.Bottom + CardGap),
            new Point(target.Left + (target.Width - card.Width) / 2d, target.Top - card.Height - CardGap),
            new Point(target.Right + CardGap, target.Top),
            new Point(target.Left - card.Width - CardGap, target.Top),
            new Point(viewWidth - card.Width - CardGap, 52d),
            new Point(viewWidth - card.Width - CardGap, viewHeight - card.Height - CardGap),
            new Point(CardGap, 52d),
            new Point(CardGap, viewHeight - card.Height - CardGap),
            new Point((viewWidth - card.Width) / 2d, (viewHeight - card.Height) / 2d)
        };

        var avoidance = InflateAndClamp(target, SpotlightPadding);
        var best = new Point(ClampX(candidates[0].X), ClampY(candidates[0].Y));
        var bestOverlap = double.MaxValue;

        foreach (var candidate in candidates)
        {
            var point = new Point(ClampX(candidate.X), ClampY(candidate.Y));
            var cardRect = new Rect(point.X, point.Y, card.Width, card.Height);
            var overlap = Rect.Intersect(cardRect, avoidance);
            var area = overlap.IsEmpty ? 0d : overlap.Width * overlap.Height;
            if (area <= 0.01)
            {
                return point;
            }

            if (area < bestOverlap)
            {
                bestOverlap = area;
                best = point;
            }
        }

        return best;
    }

    private void SetCardPosition(Point position)
    {
        Card.BeginAnimation(Canvas.LeftProperty, null);
        Card.BeginAnimation(Canvas.TopProperty, null);
        Canvas.SetLeft(Card, position.X);
        Canvas.SetTop(Card, position.Y);
    }

    private void AnimateCardPosition(Point target, int durationMs, int delayMs, IEasingFunction ease)
    {
        var currentLeft = Canvas.GetLeft(Card);
        var currentTop = Canvas.GetTop(Card);
        if (double.IsNaN(currentLeft))
        {
            currentLeft = target.X;
        }

        if (double.IsNaN(currentTop))
        {
            currentTop = target.Y;
        }

        Card.BeginAnimation(Canvas.LeftProperty, null);
        Card.BeginAnimation(Canvas.TopProperty, null);
        Canvas.SetLeft(Card, currentLeft);
        Canvas.SetTop(Card, currentTop);

        if (durationMs <= 0)
        {
            Canvas.SetLeft(Card, target.X);
            Canvas.SetTop(Card, target.Y);
            return;
        }

        var leftAnim = new DoubleAnimation(currentLeft, target.X, TimeSpan.FromMilliseconds(durationMs))
        {
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
            EasingFunction = ease
        };
        leftAnim.Completed += (_, _) =>
        {
            if (!_open || _closing)
            {
                return;
            }

            Card.BeginAnimation(Canvas.LeftProperty, null);
            Canvas.SetLeft(Card, target.X);
        };

        var topAnim = new DoubleAnimation(currentTop, target.Y, TimeSpan.FromMilliseconds(durationMs))
        {
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
            EasingFunction = ease
        };
        topAnim.Completed += (_, _) =>
        {
            if (!_open || _closing)
            {
                return;
            }

            Card.BeginAnimation(Canvas.TopProperty, null);
            Canvas.SetTop(Card, target.Y);
        };

        Card.BeginAnimation(Canvas.LeftProperty, leftAnim);
        Card.BeginAnimation(Canvas.TopProperty, topAnim);
    }

    // ---- Spotlight: вуаль, вырез и свечение ----

    private Rect NormalizeTarget(Rect target)
    {
        var viewWidth = ActualWidth > 0 ? ActualWidth : 870;
        var viewHeight = ActualHeight > 0 ? ActualHeight : 530;
        var inflated = new Rect(
            target.X - SpotlightPadding,
            target.Y - SpotlightPadding,
            Math.Max(1, target.Width + SpotlightPadding * 2),
            Math.Max(1, target.Height + SpotlightPadding * 2));

        var clamped = Rect.Intersect(inflated, new Rect(0, 0, viewWidth, viewHeight));
        if (clamped.IsEmpty || clamped.Width <= 0 || clamped.Height <= 0)
        {
            return new Rect(0, 0, Math.Min(120, viewWidth), Math.Min(80, viewHeight));
        }

        return clamped;
    }

    private Rect InflateAndClamp(Rect rect, double amount)
    {
        var viewWidth = ActualWidth > 0 ? ActualWidth : 870;
        var viewHeight = ActualHeight > 0 ? ActualHeight : 530;
        var inflated = new Rect(
            rect.X - amount,
            rect.Y - amount,
            rect.Width + amount * 2,
            rect.Height + amount * 2);
        var clamped = Rect.Intersect(inflated, new Rect(0, 0, viewWidth, viewHeight));
        return clamped.IsEmpty ? rect : clamped;
    }

    private static double RadiusFor(Rect rect) =>
        Math.Max(4d, Math.Min(10d, Math.Min(rect.Width, rect.Height) / 2d));

    private void SetSpotlightGeometry(Rect rect, double radius)
    {
        SpotlightGeometry.BeginAnimation(RectangleGeometry.RectProperty, null);
        SpotlightGeometry.BeginAnimation(RectangleGeometry.RadiusXProperty, null);
        SpotlightGeometry.BeginAnimation(RectangleGeometry.RadiusYProperty, null);
        SpotlightGeometry.Rect = rect;
        SpotlightGeometry.RadiusX = radius;
        SpotlightGeometry.RadiusY = radius;
    }

    private void SetGlowRect(Rect rect)
    {
        SpotlightGlow.BeginAnimation(Canvas.LeftProperty, null);
        SpotlightGlow.BeginAnimation(Canvas.TopProperty, null);
        SpotlightGlow.BeginAnimation(WidthProperty, null);
        SpotlightGlow.BeginAnimation(HeightProperty, null);
        Canvas.SetLeft(SpotlightGlow, rect.X);
        Canvas.SetTop(SpotlightGlow, rect.Y);
        SpotlightGlow.Width = rect.Width;
        SpotlightGlow.Height = rect.Height;
    }

    private void SetGlowCornerRadius(double radius) =>
        SpotlightGlow.CornerRadius = new CornerRadius(radius);

    private void AnimateSpotlightTo(Rect target, int durationMs, IEasingFunction ease)
    {
        var currentRect = SpotlightGeometry.Rect;
        if (currentRect.IsEmpty)
        {
            currentRect = target;
        }

        var currentRadius = SpotlightGeometry.RadiusX;
        var targetRadius = RadiusFor(target);

        SpotlightGeometry.BeginAnimation(RectangleGeometry.RectProperty, null);
        SpotlightGeometry.Rect = currentRect;
        SpotlightGeometry.BeginAnimation(RectangleGeometry.RadiusXProperty, null);
        SpotlightGeometry.RadiusX = currentRadius;
        SpotlightGeometry.BeginAnimation(RectangleGeometry.RadiusYProperty, null);
        SpotlightGeometry.RadiusY = currentRadius;

        SpotlightGeometry.BeginAnimation(
            RectangleGeometry.RectProperty,
            new RectAnimation(currentRect, target, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = ease });
        SpotlightGeometry.BeginAnimation(
            RectangleGeometry.RadiusXProperty,
            new DoubleAnimation(currentRadius, targetRadius, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = ease });
        SpotlightGeometry.BeginAnimation(
            RectangleGeometry.RadiusYProperty,
            new DoubleAnimation(currentRadius, targetRadius, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = ease });

        var currentLeft = Canvas.GetLeft(SpotlightGlow);
        var currentTop = Canvas.GetTop(SpotlightGlow);
        var currentWidth = SpotlightGlow.Width;
        var currentHeight = SpotlightGlow.Height;
        if (double.IsNaN(currentLeft) || double.IsNaN(currentTop)
            || double.IsNaN(currentWidth) || double.IsNaN(currentHeight)
            || currentWidth <= 0 || currentHeight <= 0)
        {
            currentLeft = currentRect.X;
            currentTop = currentRect.Y;
            currentWidth = currentRect.Width;
            currentHeight = currentRect.Height;
        }

        SpotlightGlow.BeginAnimation(Canvas.LeftProperty, null);
        SpotlightGlow.BeginAnimation(Canvas.TopProperty, null);
        SpotlightGlow.BeginAnimation(WidthProperty, null);
        SpotlightGlow.BeginAnimation(HeightProperty, null);
        Canvas.SetLeft(SpotlightGlow, currentLeft);
        Canvas.SetTop(SpotlightGlow, currentTop);
        SpotlightGlow.Width = currentWidth;
        SpotlightGlow.Height = currentHeight;
        SetGlowCornerRadius(targetRadius);

        SpotlightGlow.BeginAnimation(
            Canvas.LeftProperty,
            new DoubleAnimation(currentLeft, target.X, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = ease });
        SpotlightGlow.BeginAnimation(
            Canvas.TopProperty,
            new DoubleAnimation(currentTop, target.Y, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = ease });
        SpotlightGlow.BeginAnimation(
            WidthProperty,
            new DoubleAnimation(currentWidth, target.Width, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = ease });
        SpotlightGlow.BeginAnimation(
            HeightProperty,
            new DoubleAnimation(currentHeight, target.Height, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = ease });
    }

    private void OverlayRoot_SizeChanged(object sender, SizeChangedEventArgs e) =>
        VeilFullGeometry.Rect = new Rect(0, 0, Math.Max(0, ActualWidth), Math.Max(0, ActualHeight));

    // ---- Вертикальные точки прогресса и секторный ореол ----

    private void EnsureDotVisuals()
    {
        if (_dotVisualsInitialized)
        {
            return;
        }

        _dotVisualsInitialized = true;
        _dotLitBrush = TryFindResource("TextPrimaryBrush") as Brush ?? Brushes.White;
        _dotDimBrush = TryFindResource("ControlDisabledTextBrush") as Brush ?? Brushes.Gray;

        for (var i = 0; i < _dotDots.Length; i++)
        {
            _dotDots[i].Fill = _dotDimBrush;
            _dotHalos[i].Opacity = 0;
            UpdateSectorGeometry(i, 0d);
        }
    }

    private void ResetDotsInstant()
    {
        for (var i = 0; i < _dotHalos.Length; i++)
        {
            _dotHalos[i].BeginAnimation(OpacityProperty, null);
            _dotHalos[i].Opacity = 0;
            _dotAngles[i].BeginAnimation(AnimatableDouble.ValueProperty, null);
            _dotAngles[i].Value = 0d;
            UpdateSectorGeometry(i, 0d);
            _dotDots[i].Fill = _dotDimBrush;
        }
    }

    private void ApplyDots(int activeDot, int episodeIndex, int episodeCount, int durationMs, IEasingFunction ease, int delayMs)
    {
        EnsureDotVisuals();

        activeDot = Math.Clamp(activeDot, 0, _dotHalos.Length - 1);
        episodeCount = Math.Max(1, episodeCount);
        episodeIndex = Math.Clamp(episodeIndex, 1, episodeCount);
        var activeAngle = 360d * episodeIndex / episodeCount;
        var beginTime = TimeSpan.FromMilliseconds(delayMs);

        for (var i = 0; i < _dotHalos.Length; i++)
        {
            var current = i == activeDot;
            var passed = i < activeDot;
            _dotDots[i].Fill = current || passed ? _dotLitBrush : _dotDimBrush;

            var halo = _dotHalos[i];
            var targetOpacity = current ? 1d : 0d;
            var fromOpacity = halo.Opacity;
            halo.BeginAnimation(OpacityProperty, null);
            halo.Opacity = fromOpacity;
            if (Math.Abs(fromOpacity - targetOpacity) > 0.001)
            {
                halo.BeginAnimation(
                    OpacityProperty,
                    new DoubleAnimation(fromOpacity, targetOpacity, TimeSpan.FromMilliseconds(durationMs))
                    {
                        BeginTime = beginTime,
                        EasingFunction = ease
                    });
            }
            else
            {
                halo.Opacity = targetOpacity;
            }

            var targetAngle = current ? activeAngle : passed ? 360d : 0d;
            var state = _dotAngles[i];
            var fromAngle = state.Value;
            state.BeginAnimation(AnimatableDouble.ValueProperty, null);
            state.Value = fromAngle;
            if (Math.Abs(fromAngle - targetAngle) > 0.01)
            {
                state.BeginAnimation(
                    AnimatableDouble.ValueProperty,
                    new DoubleAnimation(fromAngle, targetAngle, TimeSpan.FromMilliseconds(durationMs))
                    {
                        BeginTime = beginTime,
                        EasingFunction = ease
                    });
            }
            else
            {
                state.Value = targetAngle;
            }
        }
    }

    private void UpdateSectorGeometry(int index, double angleDeg)
    {
        if (index < 0 || index >= _dotSectors.Length)
        {
            return;
        }

        _dotSectors[index].Data = BuildSectorGeometry(angleDeg);
    }

    private static Geometry BuildSectorGeometry(double angleDeg)
    {
        const double center = 10d;
        const double radius = 9.5d;

        if (angleDeg <= 0.01)
        {
            return Geometry.Empty;
        }

        if (angleDeg >= 359.99)
        {
            return new EllipseGeometry(new Point(center, center), radius, radius);
        }

        var top = new Point(center, center - radius);
        var radians = (angleDeg - 90d) * Math.PI / 180d;
        var end = new Point(
            center + radius * Math.Cos(radians),
            center + radius * Math.Sin(radians));

        var figure = new PathFigure
        {
            StartPoint = new Point(center, center),
            IsClosed = true,
            IsFilled = true
        };
        figure.Segments.Add(new LineSegment(top, false));
        figure.Segments.Add(new ArcSegment(end, new Size(radius, radius), 0d, angleDeg > 180d, SweepDirection.Clockwise, true));
        figure.Segments.Add(new LineSegment(new Point(center, center), true));

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private sealed class AnimatableDouble : Animatable
    {
        public static readonly DependencyProperty ValueProperty =
            DependencyProperty.Register(
                nameof(Value),
                typeof(double),
                typeof(AnimatableDouble),
                new PropertyMetadata(0d, OnValueChanged));

        public Action<double>? ValueChanged { get; set; }

        public double Value
        {
            get => (double)GetValue(ValueProperty);
            set => SetValue(ValueProperty, value);
        }

        protected override Freezable CreateInstanceCore() => new AnimatableDouble();

        private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
            ((AnimatableDouble)d).ValueChanged?.Invoke((double)e.NewValue);
    }

    // ---- Взаимодействие: перетаскивание, блокировка кликов, подрагивание Skip ----

    private void ClickShield_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_open || _closing)
        {
            e.Handled = true;
            return;
        }

        if (_hasDragZone && _dragZone.Contains(e.GetPosition(this)))
        {
            e.Handled = true;
            Window.GetWindow(this)?.DragMove();
            return;
        }

        ShakeSkip();
        e.Handled = true;
    }

    private void ClickShield_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_open || _closing)
        {
            return;
        }

        Cursor = _hasDragZone && _dragZone.Contains(e.GetPosition(this))
            ? Cursors.SizeAll
            : Cursors.Arrow;
    }

    private void ShakeSkip()
    {
        var animation = new DoubleAnimationUsingKeyFrames();
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(0))));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(-5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(55))));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120))));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(-3, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(185))));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(3, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(245))));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(310))));
        SkipShakeTransform.BeginAnimation(TranslateTransform.XProperty, animation);
    }

    private void OverlayRoot_PreviewMouseWheel(object sender, MouseWheelEventArgs e) => e.Handled = true;

    private void NextButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_open || _closing)
        {
            return;
        }

        NextRequested?.Invoke(this, EventArgs.Empty);
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_open || _closing)
        {
            return;
        }

        BackRequested?.Invoke(this, EventArgs.Empty);
    }

    private void SkipButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_open || _closing)
        {
            return;
        }

        SkipRequested?.Invoke(this, EventArgs.Empty);
    }
}
