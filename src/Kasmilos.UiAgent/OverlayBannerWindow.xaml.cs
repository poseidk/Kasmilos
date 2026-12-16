using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Kasmilos.Shared;
using Kasmilos.UiAgent.Services;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace Kasmilos.UiAgent;

/// <summary>
/// Прозрачный кликабельно-сквозной баннер. Обычные оповещения появляются в правом верхнем углу,
/// финальная минута - крупным планом в центре, откуда плавно переезжает в угол и досчитывает до нуля.
/// Никогда не активируется и не забирает фокус у игры.
/// </summary>
public partial class OverlayBannerWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private const double ShownOpacity = 1.0;
    private const double SlideOffset = 24;
    private const double NormalWidth = 460;
    private const double NormalHeight = 168;
    private const double CenterWidth = 640;
    private const double CenterHeight = 234;
    private const double CornerMargin = 20;
    private const int WarningPulseMs = 900;
    private const int DangerPulseMs = 550;

    private static readonly TimeSpan FadeDuration = TimeSpan.FromMilliseconds(280);
    private static readonly TimeSpan GameStartedHold = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan WarningHold = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LimitReachedHold = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CenterHold = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan MoveToCornerDuration = TimeSpan.FromMilliseconds(650);

    private static Color WarningBorderColor => ThemeResources.GetColor("OverlayBannerWarningBorderColor");
    private static Color WarningBorderPulseColor => ThemeResources.GetColor("OverlayBannerWarningBorderPulseColor");
    private static Color DangerBorderColor => ThemeResources.GetColor("OverlayBannerDangerBorderColor");
    private static Color DangerBorderPulseColor => ThemeResources.GetColor("OverlayBannerDangerBorderPulseColor");
    private static Brush StartAccentBrush => ThemeResources.GetBrush("OverlayBannerStartAccentBrush");
    private static Brush StartBorderBrush => ThemeResources.GetBrush("OverlayBannerStartBorderBrush");
    private static Brush WarningAccentBrush => ThemeResources.GetBrush("OverlayBannerWarningAccentBrush");
    private static Brush DangerAccentBrush => ThemeResources.GetBrush("OverlayBannerDangerAccentBrush");

    private readonly DispatcherTimer _holdTimer = new();
    private readonly DispatcherTimer _countdownTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _moveTimer = new();
    private readonly TranslateTransform _slideTransform = new();

    private SolidColorBrush? _pulsingBorder;
    private BannerMode _mode = BannerMode.None;
    private bool _hiding;
    private int _shownGeneration;
    private double _countdownSeconds;
    private int _resetHourLocal = LimiterConstants.ResetHourLocal;
    private int _limitIncreaseDelayHours = LimiterConstants.IncreaseDelayHours;

    public OverlayBannerWindow()
    {
        InitializeComponent();

        BannerRoot.RenderTransform = _slideTransform;
        _holdTimer.Tick += (_, _) =>
        {
            _holdTimer.Stop();
            BeginHide();
        };
        _countdownTimer.Tick += (_, _) => TickCountdown();
        _moveTimer.Tick += (_, _) => BeginMoveToCorner();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var handle = new WindowInteropHelper(this).Handle;
        var exStyle = GetWindowLong(handle, GWL_EXSTYLE);
        SetWindowLong(handle, GWL_EXSTYLE, exStyle | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);

        RepositionToTopRight();
    }

    /// <summary>Старт игры: спокойная рамка без мигания, держится 7 секунд.</summary>
    public void ShowGameStarted(string gameName, double remainingSeconds)
    {
        _mode = BannerMode.GameStarted;
        PrepareContent();

        TitleText.Text = L("BannerGameStarted", gameName);
        MessageText.Text = L("BannerRemaining", FormatRemaining(remainingSeconds));
        HintText.Text = L("BannerAfkHint");
        HintText.Visibility = Visibility.Visible;

        AccentBar.Background = StartAccentBrush;
        BannerRoot.BorderBrush = StartBorderBrush;

        ShowAnimated();
        RestartHold(GameStartedHold);
    }

    /// <summary>Предупреждение: пульсирующие прозрачность и рамка, держится 15 секунд.</summary>
    public void ShowWarning(string kind, string title, string message, string? hint = null)
    {
        _mode = BannerMode.Warning;
        PrepareContent();

        TitleText.Text = title;
        MessageText.Text = message;
        HintText.Text = hint ?? string.Empty;
        HintText.Visibility = string.IsNullOrWhiteSpace(hint) ? Visibility.Collapsed : Visibility.Visible;

        var isDanger = string.Equals(kind, AlertKinds.PeriodBlocked, StringComparison.Ordinal);
        AccentBar.Background = isDanger ? DangerAccentBrush : WarningAccentBrush;

        ShowAnimated();
        StartPulse(
            isDanger ? DangerBorderColor : WarningBorderColor,
            isDanger ? DangerBorderPulseColor : WarningBorderPulseColor,
            isDanger ? DangerPulseMs : WarningPulseMs);

        RestartHold(WarningHold);
    }

    /// <summary>
    /// Баннер 1 минуты: сначала крупным планом в центре экрана, через 2.5 секунды плавно
    /// уменьшается и переезжает в правый верхний угол, где продолжает отсчет до нуля.
    /// Собственного удержания нет: на нуле сразу уступает место баннеру 0 минут.
    /// </summary>
    /// <param name="graceSeconds">Сколько секунд осталось.</param>
    /// <param name="driveCountdown">
    /// true - отсчет тикает сам и подстраивается по снимкам CoreService;
    /// false - отсчет ведет вызывающая сторона через <see cref="UpdateFinalMinute"/>.
    /// </param>
    public void ShowFinalMinute(double graceSeconds, bool driveCountdown = true)
    {
        _mode = BannerMode.FinalMinute;
        PrepareContent();

        TitleText.Text = L(
            "BannerFinalMinuteTitle",
            Math.Max(1, (int)Math.Round(Math.Max(0, graceSeconds) / 60d)));
        TitleText.FontSize = ThemeResources.GetFontSize("FontSizeBannerTitleEmphasis");
        MessageText.Text = L("BannerFinalMinuteMessage");
        HintText.Text = L("BannerFinalMinuteHint");
        HintText.Visibility = Visibility.Visible;
        CountdownText.Visibility = Visibility.Visible;

        AccentBar.Background = DangerAccentBrush;
        BannerRoot.BorderThickness = ThemeResources.GetThickness("BorderThicknessBannerEmphasis");

        _countdownSeconds = Math.Max(0, graceSeconds);
        UpdateCountdown(_countdownSeconds);

        if (_countdownSeconds <= 0)
        {
            ShowLimitReached();
            return;
        }

        ShowCentered();
        StartPulse(DangerBorderColor, DangerBorderPulseColor, DangerPulseMs);

        if (driveCountdown)
        {
            _countdownTimer.Start();
        }
    }

    /// <summary>Лимит исчерпан: крупный текст, мигание ровно 15 секунд, затем плавное исчезновение.</summary>
    public void ShowLimitReached()
    {
        if (_mode == BannerMode.LimitReached && !_hiding)
        {
            return;
        }

        // Окно уже на экране: подменяем контент на месте, без повторного появления и выезда.
        var seamlessSwitch = IsVisible && !_hiding;

        _mode = BannerMode.LimitReached;
        PrepareContent();

        TitleText.Text = L("BannerLimitTitle");
        TitleText.FontSize = ThemeResources.GetFontSize("FontSizeBannerTitleLarge");
        UpdateLimitReachedMessage();

        AccentBar.Background = DangerAccentBrush;
        BannerRoot.BorderThickness = ThemeResources.GetThickness("BorderThicknessBannerEmphasis");

        if (!seamlessSwitch)
        {
            ShowAnimated();
        }

        StartPulse(DangerBorderColor, DangerBorderPulseColor, DangerPulseMs);
        RestartHold(LimitReachedHold);
    }

    /// <summary>
    /// Обновляет отсчет баннера 1 минуты (снимок CoreService или проверка из «Настроек»).
    /// На нуле фаза 1 минуты сразу завершается бесшовным переходом в баннер 0 минут.
    /// </summary>
    public void UpdateFinalMinute(double graceRemainingSeconds)
    {
        if (_hiding || _mode != BannerMode.FinalMinute)
        {
            return;
        }

        _countdownSeconds = Math.Max(0, graceRemainingSeconds);
        UpdateCountdown(_countdownSeconds);

        if (_countdownSeconds <= 0)
        {
            _countdownTimer.Stop();
            ShowLimitReached();
        }
    }

    /// <summary>
    /// Обновляет отсчет из свежего снимка. Снимки с нулевым грейсом не перезапускают баннер
    /// 1 минуты и не перебивают уже показанный баннер 0 минут.
    /// </summary>
    public void ApplySnapshot(StatusSnapshot snapshot)
    {
        ApplyPolicySnapshot(snapshot);
        UpdateFinalMinute(snapshot.GraceRemainingSeconds);
    }

    /// <summary>Актуальные параметры политики для текстов баннеров (час сброса и задержка повышения лимита).</summary>
    public void ApplyPolicySnapshot(StatusSnapshot? snapshot)
    {
        _resetHourLocal = snapshot?.ResetHourLocal ?? LimiterConstants.ResetHourLocal;
        _limitIncreaseDelayHours = snapshot?.LimitIncreaseDelayHours ?? LimiterConstants.IncreaseDelayHours;

        if (_mode == BannerMode.LimitReached && !_hiding)
        {
            UpdateLimitReachedMessage();
        }
    }

    private void UpdateLimitReachedMessage() =>
        MessageText.Text = L(
            "BannerLimitMessage",
            $"{_resetHourLocal:00}:00",
            _limitIncreaseDelayHours);

    /// <summary>Немедленно скрывает баннер (используется при завершении приложения).</summary>
    public void HideBanner()
    {
        _holdTimer.Stop();
        _countdownTimer.Stop();
        _moveTimer.Stop();
        StopPulse();
        ClearGeometryAnimations();

        BeginAnimation(OpacityProperty, null);
        Opacity = 0;
        _slideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        _slideTransform.X = 0;

        _hiding = false;
        _mode = BannerMode.None;

        if (IsVisible)
        {
            Hide();
        }
    }

    private void UpdateCountdown(double graceSeconds)
    {
        var seconds = (int)Math.Ceiling(Math.Max(0, graceSeconds));
        CountdownText.Text = L("BannerCountdown", seconds);
    }

    private void TickCountdown()
    {
        _countdownSeconds -= 1;
        UpdateCountdown(_countdownSeconds);

        if (_countdownSeconds <= 0)
        {
            _countdownTimer.Stop();
            ShowLimitReached();
        }
    }

    private void PrepareContent()
    {
        _holdTimer.Stop();
        _countdownTimer.Stop();
        _moveTimer.Stop();
        StopPulse();

        TitleText.FontSize = ThemeResources.GetFontSize("FontSizeBannerTitle");
        MessageText.Text = string.Empty;
        CountdownText.Visibility = Visibility.Collapsed;
        HintText.Text = string.Empty;
        HintText.Visibility = Visibility.Collapsed;
        BannerRoot.BorderThickness = ThemeResources.GetThickness("BorderThicknessBanner");
    }

    private void RestartHold(TimeSpan interval)
    {
        _holdTimer.Stop();
        _holdTimer.Interval = interval;
        _holdTimer.Start();
    }

    /// <summary>Плавное появление: прозрачность 0 → 1 и выезд справа на 24 px за 280 мс.</summary>
    private void ShowAnimated()
    {
        _holdTimer.Stop();
        _moveTimer.Stop();
        _hiding = false;
        _shownGeneration++;

        ClearGeometryAnimations();
        BeginAnimation(OpacityProperty, null);
        Opacity = 0;

        // Сначала окно создается (OnSourceInitialized ставит его в угол), затем ему задается
        // целевая геометрия - иначе стартовый OnSourceInitialized перебил бы позицию в центре.
        if (!IsVisible)
        {
            Show();
        }

        Width = NormalWidth;
        Height = NormalHeight;
        RepositionToTopRight();

        _slideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        _slideTransform.X = SlideOffset;

        BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, ShownOpacity, FadeDuration)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });

        _slideTransform.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation(SlideOffset, 0, FadeDuration)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }

    /// <summary>Финальная минута: окно увеличивается и встает по центру основного монитора.</summary>
    private void ShowCentered()
    {
        _holdTimer.Stop();
        _hiding = false;
        _shownGeneration++;

        ClearGeometryAnimations();
        BeginAnimation(OpacityProperty, null);
        Opacity = 0;

        // Окно создается до позиционирования: OnSourceInitialized ставит его в угол,
        // после чего центр переопределяет геометрию.
        if (!IsVisible)
        {
            Show();
        }

        Width = CenterWidth;
        Height = CenterHeight;

        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - CenterWidth) / 2;
        Top = workArea.Top + (workArea.Height - CenterHeight) / 2;

        BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, ShownOpacity, FadeDuration)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });

        _slideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        _slideTransform.X = 0;

        _moveTimer.Interval = CenterHold;
        _moveTimer.Start();
    }

    /// <summary>Плавный переезд из центра в правый верхний угол с уменьшением до обычного размера.</summary>
    private void BeginMoveToCorner()
    {
        _moveTimer.Stop();

        if (_hiding || _mode != BannerMode.FinalMinute || !IsVisible)
        {
            return;
        }

        var workArea = SystemParameters.WorkArea;
        var targetLeft = workArea.Right - NormalWidth - CornerMargin;
        var targetTop = workArea.Top + CornerMargin;

        var fromWidth = ActualWidth > 0 ? ActualWidth : CenterWidth;
        var fromHeight = ActualHeight > 0 ? ActualHeight : CenterHeight;
        var fromLeft = Left;
        var fromTop = Top;

        // Базовые значения сразу конечные: после анимации окно останется в углу.
        Width = NormalWidth;
        Height = NormalHeight;
        Left = targetLeft;
        Top = targetTop;

        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var duration = MoveToCornerDuration;

        var widthAnimation = new DoubleAnimation(fromWidth, NormalWidth, duration) { EasingFunction = ease };
        var heightAnimation = new DoubleAnimation(fromHeight, NormalHeight, duration) { EasingFunction = ease };
        var leftAnimation = new DoubleAnimation(fromLeft, targetLeft, duration) { EasingFunction = ease };
        var topAnimation = new DoubleAnimation(fromTop, targetTop, duration) { EasingFunction = ease };

        // Снимаем анимации после завершения, иначе следующий баннер унаследует старые значения.
        widthAnimation.Completed += (_, _) => SetCornerGeometry();

        BeginAnimation(WidthProperty, widthAnimation);
        BeginAnimation(HeightProperty, heightAnimation);
        BeginAnimation(LeftProperty, leftAnimation);
        BeginAnimation(TopProperty, topAnimation);
    }

    /// <summary>Фиксирует обычную геометрию в углу и снимает все анимации оконной геометрии.</summary>
    private void SetCornerGeometry()
    {
        ClearGeometryAnimations();

        Width = NormalWidth;
        Height = NormalHeight;

        var workArea = SystemParameters.WorkArea;
        Left = workArea.Right - NormalWidth - CornerMargin;
        Top = workArea.Top + CornerMargin;
    }

    private void ClearGeometryAnimations()
    {
        BeginAnimation(WidthProperty, null);
        BeginAnimation(HeightProperty, null);
        BeginAnimation(LeftProperty, null);
        BeginAnimation(TopProperty, null);
    }

    /// <summary>Плавное исчезновение за 280 мс, после которого окно скрывается.</summary>
    private void BeginHide()
    {
        if (_hiding || !IsVisible)
        {
            return;
        }

        _hiding = true;
        _holdTimer.Stop();
        _countdownTimer.Stop();
        _moveTimer.Stop();
        StopPulse();
        ClearGeometryAnimations();

        var fade = new DoubleAnimation(Opacity, 0, FadeDuration)
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };

        // Пока длится исчезновение, может прийти новый баннер: завершаем скрытие только для своего показа.
        var generation = _shownGeneration;
        fade.Completed += (_, _) =>
        {
            if (generation == _shownGeneration && _hiding)
            {
                CompleteHide();
            }
        };

        BeginAnimation(OpacityProperty, fade);

        _slideTransform.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation(0, SlideOffset, FadeDuration)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            });
    }

    private void CompleteHide()
    {
        BeginAnimation(OpacityProperty, null);
        Opacity = 0;

        _slideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        _slideTransform.X = 0;

        Hide();

        _hiding = false;
        _mode = BannerMode.None;
    }

    /// <summary>Пульсирующая прозрачность (0.82 ↔ 0.96) и плавная смена цвета рамки.</summary>
    private void StartPulse(Color borderFrom, Color borderTo, int periodMs)
    {
        BannerRoot.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(0.82, 0.96, TimeSpan.FromMilliseconds(periodMs))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            });

        // Кисти из ResourceDictionary могут быть заморожены: анимировать их нельзя,
        // поэтому для пульсации рамки создаем собственный изменяемый экземпляр.
        _pulsingBorder = new SolidColorBrush(borderFrom);
        BannerRoot.BorderBrush = _pulsingBorder;
        _pulsingBorder.BeginAnimation(
            SolidColorBrush.ColorProperty,
            new ColorAnimation(borderFrom, borderTo, TimeSpan.FromMilliseconds(periodMs))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            });
    }

    private void StopPulse()
    {
        BannerRoot.BeginAnimation(UIElement.OpacityProperty, null);
        BannerRoot.Opacity = 1;

        if (_pulsingBorder is not null)
        {
            _pulsingBorder.BeginAnimation(SolidColorBrush.ColorProperty, null);
            _pulsingBorder = null;
        }
    }

    private void RepositionToTopRight()
    {
        var workArea = SystemParameters.WorkArea;

        Left = workArea.Right - NormalWidth - CornerMargin;
        Top = workArea.Top + CornerMargin;
    }

    private static string FormatRemaining(double seconds) => LocalizedFormatting.Remaining(seconds);

    private static string L(string key) => LocalizationManager.Current.GetText(key);

    private static string L(string key, params object?[] args) => LocalizationManager.Current.GetText(key, args);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    private enum BannerMode
    {
        None,
        GameStarted,
        Warning,
        FinalMinute,
        LimitReached
    }
}
