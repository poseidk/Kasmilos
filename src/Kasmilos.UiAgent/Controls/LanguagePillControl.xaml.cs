using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using UserControl = System.Windows.Controls.UserControl;
using Button = System.Windows.Controls.Button;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace Kasmilos.Controls;

/// <summary>Аргументы выбора языка: код выбранного языка.</summary>
public sealed class LanguagePillSelectionEventArgs(string code) : EventArgs
{
    public string Code { get; } = code;
}

/// <summary>
/// Горизонтальный выдвижной переключатель языка: текущий язык закреплен у правого края,
/// альтернативные раскрываются влево. Файл общий для Kasmilos.UiAgent и Kasmilos.Setup:
/// контрол не знает о локализации, язык и список кодов задает вызывающее окно.
/// </summary>
public partial class LanguagePillControl : UserControl
{
    private const double ItemWidth = 40;
    private const int BackgroundFadeInMs = 120;
    private const int ExpandDelayMs = 110;
    private const int ExpandDurationMs = 200;
    private const int CollapseDurationMs = 170;
    private const int BackgroundFadeOutDelayMs = 150;
    private const int BackgroundFadeOutMs = 120;
    private const int SelectionFadeMs = 110;
    private const double ExpandSlideOffset = 10;
    private const double SelectionSlideOffset = 8;

    private Window? _window;
    private bool _isExpanded;

    public LanguagePillControl()
    {
        InitializeComponent();
        Loaded += (_, _) => RebuildOptions();
        Unloaded += (_, _) => DetachWindow();
    }

    /// <summary>Коды языков, доступных для выбора. Порядок не важен: выбранный показывается справа.</summary>
    public static readonly DependencyProperty LanguageCodesProperty = DependencyProperty.Register(
        nameof(LanguageCodes),
        typeof(IReadOnlyList<string>),
        typeof(LanguagePillControl),
        new PropertyMetadata(null, OnOptionsChanged));

    /// <summary>Код текущего языка: он определяет правую подпись и список доступных слева.</summary>
    public static readonly DependencyProperty CurrentLanguageProperty = DependencyProperty.Register(
        nameof(CurrentLanguage),
        typeof(string),
        typeof(LanguagePillControl),
        new PropertyMetadata(string.Empty, OnOptionsChanged));

    public IReadOnlyList<string>? LanguageCodes
    {
        get => (IReadOnlyList<string>?)GetValue(LanguageCodesProperty);
        set => SetValue(LanguageCodesProperty, value);
    }

    public string CurrentLanguage
    {
        get => (string)GetValue(CurrentLanguageProperty);
        set => SetValue(CurrentLanguageProperty, value);
    }

    public bool IsExpanded => _isExpanded;

    /// <summary>Пользователь выбрал другой язык; окно применяет локализацию и обновляет CurrentLanguage.</summary>
    public event EventHandler<LanguagePillSelectionEventArgs>? LanguageSelected;

    public void Toggle()
    {
        if (_isExpanded)
        {
            Collapse();
        }
        else
        {
            Expand();
        }
    }

    /// <summary>Раскрытие: сначала проявляется фон, сразу за ним капсула раскатывается влево.</summary>
    public void Expand()
    {
        if (_isExpanded)
        {
            return;
        }

        var width = GetExpandedWidth();
        if (width <= 0)
        {
            return;
        }

        _isExpanded = true;
        AttachWindow();

        var fromOpacity = PillBackground.Opacity;
        PillBackground.BeginAnimation(OpacityProperty, null);
        PillBackground.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(fromOpacity, 1, TimeSpan.FromMilliseconds(BackgroundFadeInMs))
            {
                FillBehavior = FillBehavior.HoldEnd,
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });

        AlternativesClip.BeginAnimation(WidthProperty, null);
        AlternativesClip.Width = 0;
        AlternativesClip.BeginAnimation(
            WidthProperty,
            new DoubleAnimation(0, width, TimeSpan.FromMilliseconds(ExpandDurationMs))
            {
                BeginTime = TimeSpan.FromMilliseconds(ExpandDelayMs),
                FillBehavior = FillBehavior.HoldEnd,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });

        AlternativesSlide.BeginAnimation(TranslateTransform.XProperty, null);
        AlternativesSlide.X = ExpandSlideOffset;
        AlternativesSlide.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation(ExpandSlideOffset, 0, TimeSpan.FromMilliseconds(ExpandDurationMs))
            {
                BeginTime = TimeSpan.FromMilliseconds(ExpandDelayMs),
                FillBehavior = FillBehavior.HoldEnd,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }

    /// <summary>
    /// Сворачивание: альтернативы закатываются вправо, затем гаснет фон.
    /// При animate = false состояние сбрасывается без анимации (закрытие оверлея, смена языка).
    /// </summary>
    public void Collapse(bool animate = true)
    {
        if (!_isExpanded)
        {
            return;
        }

        _isExpanded = false;
        DetachWindow();

        var width = GetCurrentClipWidth();
        var opacity = PillBackground.Opacity;
        var slide = AlternativesSlide.X;

        AlternativesClip.BeginAnimation(WidthProperty, null);
        AlternativesSlide.BeginAnimation(TranslateTransform.XProperty, null);
        PillBackground.BeginAnimation(OpacityProperty, null);

        if (!animate || width <= 0.5)
        {
            AlternativesClip.Width = 0;
            AlternativesSlide.X = ExpandSlideOffset;
            PillBackground.Opacity = 0;
            return;
        }

        AlternativesClip.Width = width;
        PillBackground.Opacity = opacity;

        var collapse = new DoubleAnimation(width, 0, TimeSpan.FromMilliseconds(CollapseDurationMs))
        {
            FillBehavior = FillBehavior.HoldEnd,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        collapse.Completed += (_, _) =>
        {
            AlternativesClip.BeginAnimation(WidthProperty, null);
            AlternativesClip.Width = 0;
            if (!_isExpanded)
            {
                AlternativesSlide.BeginAnimation(TranslateTransform.XProperty, null);
                AlternativesSlide.X = ExpandSlideOffset;
            }
        };
        AlternativesClip.BeginAnimation(WidthProperty, collapse);

        AlternativesSlide.X = slide;
        AlternativesSlide.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation(slide, ExpandSlideOffset, TimeSpan.FromMilliseconds(CollapseDurationMs))
            {
                FillBehavior = FillBehavior.HoldEnd,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            });

        var fade = new DoubleAnimation(opacity, 0, TimeSpan.FromMilliseconds(BackgroundFadeOutMs))
        {
            BeginTime = TimeSpan.FromMilliseconds(BackgroundFadeOutDelayMs),
            FillBehavior = FillBehavior.HoldEnd,
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        fade.Completed += (_, _) =>
        {
            if (_isExpanded)
            {
                return;
            }

            PillBackground.BeginAnimation(OpacityProperty, null);
            PillBackground.Opacity = 0;
        };
        PillBackground.BeginAnimation(OpacityProperty, fade);
    }

    private static void OnOptionsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((LanguagePillControl)d).RebuildOptions();

    private void RebuildOptions()
    {
        var current = (CurrentLanguage ?? string.Empty).Trim();
        CurrentButton.Content = current.Length == 0 ? string.Empty : current.ToUpperInvariant();

        AlternativesPanel.Children.Clear();
        foreach (var code in LanguageCodes ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(code) ||
                string.Equals(code.Trim(), current, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var button = new Button
            {
                Content = code.Trim().ToUpperInvariant(),
                Tag = code.Trim(),
                Style = (Style)FindResource("LanguagePillOptionStyle")
            };
            button.Click += Alternative_Click;
            AlternativesPanel.Children.Add(button);
        }

        if (_isExpanded)
        {
            AlternativesClip.BeginAnimation(WidthProperty, null);
            AlternativesClip.Width = GetExpandedWidth();
            return;
        }

        // Сброс незавершенных анимаций при быстрой смене списка языков.
        AlternativesClip.BeginAnimation(WidthProperty, null);
        AlternativesClip.Width = 0;
        AlternativesSlide.BeginAnimation(TranslateTransform.XProperty, null);
        AlternativesSlide.X = ExpandSlideOffset;
    }

    private double GetExpandedWidth() => AlternativesPanel.Children.Count * ItemWidth;

    /// <summary>Текущая ширина клипа: анимированное значение, а при его отсутствии - раскладка.</summary>
    private double GetCurrentClipWidth()
    {
        if (!double.IsNaN(AlternativesClip.Width) && AlternativesClip.Width > 0)
        {
            return AlternativesClip.Width;
        }

        return AlternativesClip.ActualWidth;
    }

    private void CurrentButton_Click(object sender, RoutedEventArgs e) => Toggle();

    private void Alternative_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not string code)
        {
            return;
        }

        if (!_isExpanded)
        {
            Collapse(animate: false);
            return;
        }

        if (string.Equals(code, CurrentLanguage, StringComparison.OrdinalIgnoreCase))
        {
            Collapse();
            return;
        }

        // Короткий сдвиг выбранного языка на место активного, затем смена языка и сворачивание.
        AlternativesPanel.BeginAnimation(OpacityProperty, null);
        AlternativesPanel.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(SelectionFadeMs))
            {
                FillBehavior = FillBehavior.HoldEnd,
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
            });

        var fromSlide = AlternativesSlide.X;
        AlternativesSlide.BeginAnimation(TranslateTransform.XProperty, null);
        AlternativesSlide.X = fromSlide;

        var selection = new DoubleAnimation(
            fromSlide,
            SelectionSlideOffset,
            TimeSpan.FromMilliseconds(SelectionFadeMs))
        {
            FillBehavior = FillBehavior.HoldEnd,
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        selection.Completed += (_, _) =>
        {
            AlternativesSlide.BeginAnimation(TranslateTransform.XProperty, null);
            AlternativesSlide.X = ExpandSlideOffset;
            AlternativesPanel.BeginAnimation(OpacityProperty, null);
            AlternativesPanel.Opacity = 1;

            LanguageSelected?.Invoke(this, new LanguagePillSelectionEventArgs(code));
            Collapse();
        };
        AlternativesSlide.BeginAnimation(TranslateTransform.XProperty, selection);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        // Пустые участки капсулы не должны запускать перетаскивание окна в шапке.
        e.Handled = true;
        base.OnMouseLeftButtonDown(e);
    }

    private void AttachWindow()
    {
        var window = Window.GetWindow(this);
        if (ReferenceEquals(window, _window))
        {
            return;
        }

        DetachWindow();
        _window = window;
        if (_window is null)
        {
            return;
        }

        _window.PreviewMouseDown += Window_PreviewMouseDown;
        _window.PreviewKeyDown += Window_PreviewKeyDown;
    }

    private void DetachWindow()
    {
        if (_window is null)
        {
            return;
        }

        _window.PreviewMouseDown -= Window_PreviewMouseDown;
        _window.PreviewKeyDown -= Window_PreviewKeyDown;
        _window = null;
    }

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isExpanded)
        {
            return;
        }

        var point = e.GetPosition(this);
        if (point.X < 0 || point.Y < 0 || point.X > ActualWidth || point.Y > ActualHeight)
        {
            // Первый клик вне капсулы только сворачивает ее и не запускает действие под ним.
            Collapse();
            e.Handled = true;
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_isExpanded || e.Key != Key.Escape)
        {
            return;
        }

        Collapse();
        e.Handled = true;
    }
}
