using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Kasmilos.Shared;
using Kasmilos.UiAgent.Services;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;
using UserControl = System.Windows.Controls.UserControl;

namespace Kasmilos.UiAgent.Controls;

/// <summary>
/// Топливная шкала: 24 сегмента, градуированная линейка и hover-состояние с точным остатком.
/// </summary>
public partial class FuelGaugeControl : UserControl
{
    private const int SegmentCount = 24;
    private const int RulerStepPercent = 5;
    private const int ActiveSegmentDurationMs = 12;
    private const int InactiveSegmentDurationMs = 8;
    private const int HoverLayerHideMs = 80;
    private const int HoverTextShowMs = 150;

    /// <summary>Строка «Осталось сегодня» и время проявляются ровно через 144 мс после старта скрытия сегментов.</summary>
    private const int HoverDetailDelayMs = 144;

    private const int BurnDurationMs = 1320;
    private const double SegmentGapPx = 3;

    private readonly Border[] _segments = new Border[SegmentCount];
    private readonly SolidColorBrush[] _segmentBrushes = new SolidColorBrush[SegmentCount];
    private readonly ScaleTransform[] _segmentScales = new ScaleTransform[SegmentCount];
    private readonly bool[] _segmentActive = new bool[SegmentCount];
    private readonly List<(Rectangle Tick, double Percent)> _ticks = [];
    private readonly List<TextBlock> _labels = [];

    private readonly Color _activeColor;
    private readonly Color _inactiveColor;
    private readonly Color _dimColor1;
    private readonly Color _dimColor2;
    private readonly Color _dimColor3;
    private readonly Brush _mutedBrush;
    private readonly Brush _minorTickBrush;
    private readonly Brush _majorTickBrush;

    private bool _segmentsBuilt;
    private bool _rulerBuilt;
    private bool _hasRendered;
    private bool _isHovered;
    private bool _suspendRefresh;
    private int _activeCount = -1;
    private double _segmentStartX;
    private double _segmentEndX;

    public FuelGaugeControl()
    {
        InitializeComponent();

        _activeColor = GetSolidColor("AccentPrimaryBrush");
        _inactiveColor = GetSolidColor("GaugeInactiveSegmentBrush");
        _dimColor1 = Scale(_activeColor, 0.55);
        _dimColor2 = Scale(_activeColor, 0.34);
        _dimColor3 = Scale(_activeColor, 0.2);

        _mutedBrush = ThemeResources.GetBrush("TextMutedBrush");
        _minorTickBrush = ThemeResources.GetBrush("BorderSubtleBrush");
        _majorTickBrush = ThemeResources.GetBrush("BorderStrongBrush");

        HoverSummaryText.Text = L("GaugeSummary", LimiterConstants.ResetHourLocal);

        LocalizationManager.Current.LanguageChanged += OnLocalizationChanged;
        Unloaded += (_, _) => LocalizationManager.Current.LanguageChanged -= OnLocalizationChanged;

        Loaded += (_, _) =>
        {
            BuildSegments();
            BuildRuler();
            RefreshSegments(animate: false);
            UpdateHoverContent();
        };
    }

    public static readonly DependencyProperty DailyLimitMinutesProperty = DependencyProperty.Register(
        nameof(DailyLimitMinutes),
        typeof(int),
        typeof(FuelGaugeControl),
        new PropertyMetadata(LimiterConstants.DefaultDailyLimitMinutes, OnGaugePropertyChanged));

    public static readonly DependencyProperty RemainingSecondsProperty = DependencyProperty.Register(
        nameof(RemainingSeconds),
        typeof(double),
        typeof(FuelGaugeControl),
        new PropertyMetadata(0d, OnGaugePropertyChanged));

    public static readonly DependencyProperty HasDataProperty = DependencyProperty.Register(
        nameof(HasData),
        typeof(bool),
        typeof(FuelGaugeControl),
        new PropertyMetadata(false, OnGaugePropertyChanged));

    public static readonly DependencyProperty IsBlockedProperty = DependencyProperty.Register(
        nameof(IsBlocked),
        typeof(bool),
        typeof(FuelGaugeControl),
        new PropertyMetadata(false, OnGaugePropertyChanged));

    public static readonly DependencyProperty GameDayProperty = DependencyProperty.Register(
        nameof(GameDay),
        typeof(string),
        typeof(FuelGaugeControl),
        new PropertyMetadata("-", OnGameDayChanged));

    public int DailyLimitMinutes
    {
        get => (int)GetValue(DailyLimitMinutesProperty);
        set => SetValue(DailyLimitMinutesProperty, value);
    }

    public double RemainingSeconds
    {
        get => (double)GetValue(RemainingSecondsProperty);
        set => SetValue(RemainingSecondsProperty, value);
    }

    public bool HasData
    {
        get => (bool)GetValue(HasDataProperty);
        set => SetValue(HasDataProperty, value);
    }

    public bool IsBlocked
    {
        get => (bool)GetValue(IsBlockedProperty);
        set => SetValue(IsBlockedProperty, value);
    }

    /// <summary>Дата игровых суток для правого верхнего угла hover-слоя.</summary>
    public string GameDay
    {
        get => (string)GetValue(GameDayProperty);
        set => SetValue(GameDayProperty, value);
    }

    /// <summary>Применяет снимок целиком: сегменты пересчитываются один раз, без промежуточных вспышек.</summary>
    public void ApplyStatus(
        int dailyLimitMinutes,
        double remainingSeconds,
        bool isBlocked,
        bool hasData,
        string gameDay)
    {
        _suspendRefresh = true;
        try
        {
            SetCurrentValue(DailyLimitMinutesProperty, dailyLimitMinutes);
            SetCurrentValue(RemainingSecondsProperty, remainingSeconds);
            SetCurrentValue(IsBlockedProperty, isBlocked);
            SetCurrentValue(HasDataProperty, hasData);
            SetCurrentValue(GameDayProperty, gameDay);
        }
        finally
        {
            _suspendRefresh = false;
        }

        RefreshSegments(animate: true);
        UpdateRulerLabels();
        UpdateHoverContent();
    }

    private static void OnGaugePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((FuelGaugeControl)d).RefreshFromProperties();

    private static void OnGameDayChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((FuelGaugeControl)d).UpdateHoverContent();

    private void RefreshFromProperties()
    {
        if (_suspendRefresh)
        {
            return;
        }

        RefreshSegments(animate: true);
        UpdateRulerLabels();
        UpdateHoverContent();
    }

    private void BuildSegments()
    {
        if (_segmentsBuilt)
        {
            return;
        }

        for (var i = 0; i < SegmentCount; i++)
        {
            var brush = new SolidColorBrush(_inactiveColor);
            var scale = new ScaleTransform(1, 1);
            var border = new Border
            {
                CornerRadius = new CornerRadius(2.5),
                Background = brush,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = scale,
                IsHitTestVisible = false
            };

            _segments[i] = border;
            _segmentBrushes[i] = brush;
            _segmentScales[i] = scale;
            SegmentsCanvas.Children.Add(border);
        }

        _segmentsBuilt = true;
        LayoutSegments();
    }

    /// <summary>Целые пиксельные координаты: 23 промежутка строго одинаковой ширины.</summary>
    private void LayoutSegments()
    {
        if (!_segmentsBuilt)
        {
            return;
        }

        var width = SegmentsCanvas.ActualWidth;
        var height = SegmentsCanvas.ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var segWidth = Math.Max(2, Math.Floor((width - ((SegmentCount - 1) * SegmentGapPx)) / SegmentCount));
        var totalWidth = (SegmentCount * segWidth) + ((SegmentCount - 1) * SegmentGapPx);
        _segmentStartX = Math.Floor((width - totalWidth) / 2.0);
        _segmentEndX = _segmentStartX + totalWidth;

        for (var i = 0; i < SegmentCount; i++)
        {
            var segment = _segments[i];
            Canvas.SetLeft(segment, _segmentStartX + (i * (segWidth + SegmentGapPx)));
            Canvas.SetTop(segment, 0);
            segment.Width = segWidth;
            segment.Height = height;
        }

        LayoutRuler();
    }

    private void SegmentsCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutSegments();

    private void BuildRuler()
    {
        if (_rulerBuilt)
        {
            return;
        }

        var labelFontSize = ThemeResources.GetFontSize("FontSizeCaptionSmall");

        for (var percent = 0; percent <= 100; percent += RulerStepPercent)
        {
            var isMajor = percent % 25 == 0;
            var tick = new Rectangle
            {
                Width = 1,
                Height = isMajor ? 7 : 3.5,
                Fill = isMajor ? _majorTickBrush : _minorTickBrush,
                VerticalAlignment = VerticalAlignment.Top
            };

            _ticks.Add((tick, percent));
            RulerCanvas.Children.Add(tick);

            if (!isMajor)
            {
                continue;
            }

            var label = new TextBlock
            {
                Width = 52,
                TextAlignment = TextAlignment.Center,
                FontSize = labelFontSize,
                Foreground = _mutedBrush
            };

            _labels.Add(label);
            RulerCanvas.Children.Add(label);
        }

        _rulerBuilt = true;
        LayoutRuler();
        UpdateRulerLabels();
    }

    private void LayoutRuler()
    {
        if (!_rulerBuilt)
        {
            return;
        }

        var width = RulerCanvas.ActualWidth;
        if (width <= 0)
        {
            return;
        }

        var left = _segmentsBuilt && _segmentEndX > _segmentStartX ? _segmentStartX : 0;
        var right = _segmentsBuilt && _segmentEndX > _segmentStartX ? _segmentEndX : width;
        var span = right - left;

        foreach (var (tick, percent) in _ticks)
        {
            var x = left + (span * percent / 100.0);
            Canvas.SetLeft(tick, x - (tick.Width / 2));
            Canvas.SetTop(tick, 0);
        }

        for (var i = 0; i < _labels.Count; i++)
        {
            var label = _labels[i];
            var x = left + (span * i / 4.0);

            if (i == 0)
            {
                label.TextAlignment = TextAlignment.Left;
                Canvas.SetLeft(label, left);
            }
            else if (i == _labels.Count - 1)
            {
                label.TextAlignment = TextAlignment.Right;
                Canvas.SetLeft(label, right - label.Width);
            }
            else
            {
                label.TextAlignment = TextAlignment.Center;
                Canvas.SetLeft(label, x - (label.Width / 2));
            }

            Canvas.SetTop(label, 9);
        }
    }

    private void UpdateRulerLabels()
    {
        if (!_rulerBuilt)
        {
            return;
        }

        var limit = Math.Max(0, DailyLimitMinutes);
        for (var i = 0; i < _labels.Count; i++)
        {
            _labels[i].Text = LocalizedFormatting.RulerLabel(limit * i / 4.0);
        }
    }

    private void RefreshSegments(bool animate)
    {
        if (!_segmentsBuilt)
        {
            return;
        }

        var active = ComputeActiveCount();
        var previous = _activeCount;
        var allowBurn = animate
            && _hasRendered
            && HasData
            && !IsBlocked
            && !_isHovered
            && previous > active
            && previous - active <= 4;

        for (var i = 0; i < SegmentCount; i++)
        {
            var isActive = i < active;
            if (_hasRendered && _segmentActive[i] == isActive)
            {
                continue;
            }

            var brush = _segmentBrushes[i];
            brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            brush.Color = isActive ? _activeColor : _inactiveColor;
            _segmentActive[i] = isActive;

            if (!isActive && allowBurn)
            {
                AnimateBurn(brush);
            }
        }

        _activeCount = active;
        _hasRendered = true;
    }

    private int ComputeActiveCount()
    {
        if (!HasData || IsBlocked || DailyLimitMinutes <= 0 || RemainingSeconds <= 0)
        {
            return 0;
        }

        var limitSeconds = DailyLimitMinutes * 60.0;
        var ratio = Math.Clamp(RemainingSeconds / limitSeconds, 0.0, 1.0);
        return (int)Math.Ceiling(ratio * SegmentCount);
    }

    private static Color GetSolidColor(string key) =>
        ThemeResources.GetBrush(key) is SolidColorBrush brush ? brush.Color : Colors.Transparent;

    private static Color Scale(Color color, double factor) => Color.FromRgb(
        (byte)(color.R * factor),
        (byte)(color.G * factor),
        (byte)(color.B * factor));

    /// <summary>Мягкое двойное мигание сгоревшего деления и переход в серый цвет неактивного.</summary>
    private void AnimateBurn(SolidColorBrush brush)
    {
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseInOut };
        var animation = new ColorAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(BurnDurationMs),
            FillBehavior = FillBehavior.Stop
        };

        animation.KeyFrames.Add(new EasingColorKeyFrame(_activeColor, KeyTime.FromTimeSpan(TimeSpan.Zero)) { EasingFunction = ease });
        animation.KeyFrames.Add(new EasingColorKeyFrame(_dimColor1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220))) { EasingFunction = ease });
        animation.KeyFrames.Add(new EasingColorKeyFrame(_activeColor, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(430))) { EasingFunction = ease });
        animation.KeyFrames.Add(new EasingColorKeyFrame(_dimColor2, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(650))) { EasingFunction = ease });
        animation.KeyFrames.Add(new EasingColorKeyFrame(_dimColor3, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(900))) { EasingFunction = ease });
        animation.KeyFrames.Add(new EasingColorKeyFrame(_inactiveColor, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(BurnDurationMs))) { EasingFunction = ease });

        brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
        brush.BeginAnimation(SolidColorBrush.ColorProperty, animation);
    }

    private void Control_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e) => SetHovered(true);

    private void Control_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e) => SetHovered(false);

    private void SetHovered(bool hovered)
    {
        if (_isHovered == hovered)
        {
            return;
        }

        _isHovered = hovered;

        if (hovered)
        {
            UpdateHoverContent();
            AnimateHoverText(show: true);
            AnimateSegmentsSequential(visible: false);
        }
        else
        {
            // Дата, заголовок и время гаснут одновременно и сразу перед обратным появлением сегментов.
            AnimateHoverText(show: false);
            AnimateSegmentsSequential(visible: true);
        }
    }

    /// <summary>Строгая цепочка без перекрытия: следующий сегмент стартует после полного затухания предыдущего.</summary>
    private void AnimateSegmentsSequential(bool visible)
    {
        if (!_segmentsBuilt)
        {
            return;
        }

        var beginMs = visible ? HoverLayerHideMs : 0;

        if (visible)
        {
            for (var i = 0; i < SegmentCount; i++)
            {
                var durationMs = GetSegmentDurationMs(i);
                AnimateSegmentVisibility(i, visible: true, beginMs, durationMs);
                beginMs += durationMs;
            }

            return;
        }

        for (var i = SegmentCount - 1; i >= 0; i--)
        {
            var durationMs = GetSegmentDurationMs(i);
            AnimateSegmentVisibility(i, visible: false, beginMs, durationMs);
            beginMs += durationMs;
        }
    }

    private int GetSegmentDurationMs(int index) =>
        _segmentActive[index] ? ActiveSegmentDurationMs : InactiveSegmentDurationMs;

    private void AnimateSegmentVisibility(int index, bool visible, int beginMs, int durationMs)
    {
        if (!_segmentsBuilt)
        {
            return;
        }

        var border = _segments[index];
        var scale = _segmentScales[index];
        var targetOpacity = visible ? 1 : 0;
        var targetScale = visible ? 1 : 0.85;

        // Стартуем с текущего значения и возвращаем базе то же значение:
        // прерванный каскад не застревает полупрозрачным и не прыгает в конце задержки.
        var currentOpacity = border.Opacity;
        var currentScale = scale.ScaleY;

        border.BeginAnimation(OpacityProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        border.Opacity = currentOpacity;
        scale.ScaleY = currentScale;

        var easing = new QuadraticEase { EasingMode = visible ? EasingMode.EaseOut : EasingMode.EaseIn };
        var duration = TimeSpan.FromMilliseconds(durationMs);
        var beginTime = TimeSpan.FromMilliseconds(beginMs);

        border.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation
            {
                From = currentOpacity,
                To = targetOpacity,
                Duration = duration,
                BeginTime = beginTime,
                FillBehavior = FillBehavior.HoldEnd,
                EasingFunction = easing
            });

        scale.BeginAnimation(
            ScaleTransform.ScaleYProperty,
            new DoubleAnimation
            {
                From = currentScale,
                To = targetScale,
                Duration = duration,
                BeginTime = beginTime,
                FillBehavior = FillBehavior.HoldEnd,
                EasingFunction = easing
            });
    }

    /// <summary>
    /// Дата проявляется сразу, строка «Осталось сегодня» и время - ровно через 144 мс.
    /// При уводе курсора все три строки гаснут одновременно.
    /// </summary>
    private void AnimateHoverText(bool show)
    {
        var durationMs = show ? HoverTextShowMs : HoverLayerHideMs;
        var detailBeginMs = show ? HoverDetailDelayMs : 0;

        AnimateTextOpacity(HoverDateText, show, beginMs: 0, durationMs);
        AnimateTextOpacity(HoverSummaryText, show, detailBeginMs, durationMs);
        AnimateTextOpacity(HoverRemainingText, show, detailBeginMs, durationMs);
    }

    private static void AnimateTextOpacity(TextBlock block, bool show, int beginMs, int durationMs)
    {
        // Стартуем с текущей (возможно анимированной) прозрачности, чтобы прерванный переход не прыгал.
        var current = block.Opacity;

        block.BeginAnimation(OpacityProperty, null);
        block.Opacity = current;
        block.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation
            {
                From = current,
                To = show ? 1 : 0,
                Duration = TimeSpan.FromMilliseconds(durationMs),
                BeginTime = TimeSpan.FromMilliseconds(beginMs),
                FillBehavior = FillBehavior.HoldEnd,
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
    }

    /// <summary>Смена языка: подпись «Осталось сегодня до {0}:00» и данные hover-слоя пересобираются.</summary>
    private void OnLocalizationChanged(object? sender, EventArgs e)
    {
        HoverSummaryText.Text = L("GaugeSummary", LimiterConstants.ResetHourLocal);
        UpdateHoverContent();
    }

    private void UpdateHoverContent()
    {
        HoverDateText.Text = string.IsNullOrWhiteSpace(GameDay) ? "-" : GameDay;

        if (!HasData)
        {
            HoverRemainingText.Text = L("GaugeNoData");
            return;
        }

        if (IsBlocked || RemainingSeconds <= 0.5)
        {
            HoverRemainingText.Text = LocalizedFormatting.HoursMinutes(0);
            return;
        }

        var totalMinutes = (int)Math.Ceiling(Math.Max(0, RemainingSeconds) / 60.0);
        HoverRemainingText.Text = LocalizedFormatting.HoursMinutes(totalMinutes);
    }

    private static string L(string key) => LocalizationManager.Current.GetText(key);

    private static string L(string key, params object?[] args) => LocalizationManager.Current.GetText(key, args);

    private void RulerCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutRuler();
}
