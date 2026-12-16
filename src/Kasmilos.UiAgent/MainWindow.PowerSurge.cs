using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Kasmilos.UiAgent.Effects;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace Kasmilos.UiAgent;

/// <summary>
/// Двухфазный запуск защиты: Фаза 1 — перестройка layout в обесточенном графитовом виде,
/// Фаза 2 — Power Surge: оптическая волна и синхронные слои (2.5D-панели, перелив
/// янтарного/зелёного, мерцание текстов, 24 сегмента шкалы) в едином 60 FPS движке.
/// </summary>
public partial class MainWindow
{
    private const int PowerSurgeWaveDurationMs = 580;
    private const int PowerSurgeTotalDurationMs = 1100;
    private const double PowerSurgeRingWidthPx = 24d;
    private const double PowerSurgeRefractStrengthPx = 4d;
    private const double PowerSurgeChromaStrengthPx = 3d;
    private const double PowerSurgeBlurStrengthPx = 9d;
    private const double PowerSurgeCardDensityDelayPx = 14d;
    private const double PowerSurgeCardCrestWidthMs = 145d;

    private bool _protectionStartPending;
    private bool _protectionStartupRunning;
    private bool _poweredOffVisual;
    private bool? _guardIconsPoweredOff;

    private Stopwatch? _powerSurgeClock;
    private TaskCompletionSource<bool>? _powerSurgeCompletion;
    private bool _powerSurgeLoopActive;
    private PowerSurgeRun? _powerSurgeRun;

    internal bool IsProtectionStartupRunning => _protectionStartupRunning;

    private sealed class PowerSurgeCardState
    {
        public required Border Backdrop { get; init; }
        public required Border Glow { get; init; }
        public required SolidColorBrush BackdropBorderBrush { get; init; }
        public required SolidColorBrush GlowBrush { get; init; }
        public Color BaseBorderColor { get; init; }
        public Rect Bounds { get; init; }
        public Point Center { get; init; }
        public double PassTimeMs { get; init; }
    }

    private sealed class PowerSurgeTextState
    {
        public required TextBlock Element { get; init; }
        public double BaseOpacity { get; init; }
        public double Seed { get; init; }
        public double HitTimeMs { get; init; }
        public bool Primary { get; init; }
    }

    private sealed class PowerSurgeRun
    {
        public PowerSurgeEffect? Effect { get; set; }
        public bool UseFallback { get; set; }
        public bool WaveFinished { get; set; }
        public Color Amber { get; init; }
        public Color Green { get; init; }
        public double MaxDistance { get; init; }
        public double SourceCenterX { get; init; }
        public double SourceCenterY { get; init; }
        public double SourceHalfWidth { get; init; }
        public double SourceHalfHeight { get; init; }
        public double SourceCornerRadius { get; init; }
        public double ViewWidth { get; init; }
        public double ViewHeight { get; init; }
        public List<PowerSurgeCardState> Cards { get; } = [];
        public List<PowerSurgeTextState> Texts { get; } = [];
        public double[] SegmentHitTimes { get; set; } = [];
        public SolidColorBrush? GuardBorderBrush { get; set; }
        public Color GuardBaseBorderColor { get; set; }
        public SolidColorBrush? GuardIndicatorBrush { get; set; }
        public SolidColorBrush? GuardIconBrush { get; set; }
        public SolidColorBrush? BrandBrush { get; set; }
        public Color BrandCalmColor { get; set; }
    }

    private async Task RunProtectionStartupSequenceAsync()
    {
        if (_protectionStartupRunning)
        {
            return;
        }

        if (!IsProtectionActive())
        {
            _protectionStartPending = false;
            FuelGauge.EndPowerSurge();
            return;
        }

        _protectionStartupRunning = true;
        _protectionStartPending = true;

        try
        {
            _poweredOffVisual = true;
            PowerOffVeil.Visibility = Visibility.Visible;
            FuelGauge.BeginPowerSurge();

            await RunLayoutPhaseAsync();

            // Сразу после завершения Фазы 1, без паузы, стартует Power Surge.
            await PlayPowerSurgeAsync();
        }
        finally
        {
            EndPowerSurgeVisuals();
            _protectionStartupRunning = false;
            _protectionStartPending = false;
            UpdateProtectionIndicators();
        }
    }

    private Task RunLayoutPhaseAsync()
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        AnimateProtectionTransition(active: true, immediate: false, () => completion.TrySetResult(true));
        return completion.Task;
    }

    private async Task PlayPowerSurgeAsync()
    {
        var snapshot = CaptureRootSnapshot();
        var viewWidth = Math.Max(1d, RootGrid.ActualWidth);
        var viewHeight = Math.Max(1d, RootGrid.ActualHeight);
        var sourceRect = GetProtectionPanelBoundsForSurge();
        var cardRects = GetPowerSurgeCardBounds();

        // Подложка становится активной янтарной: волна откроет её внутри своего фронта.
        _poweredOffVisual = false;
        PowerOffVeil.Visibility = Visibility.Collapsed;
        UpdateGuardShieldVisuals(IsProtectionActive());
        UpdateInstantBlockState(immediate: true);

        PowerSurgeSnapshotImage.BeginAnimation(OpacityProperty, null);
        PowerSurgeSnapshotImage.Effect = null;
        PowerSurgeSnapshotImage.Opacity = 1;
        PowerSurgeSnapshotImage.Source = snapshot;

        PowerSurgeOverlay.Visibility = Visibility.Visible;

        // На время оптической волны интерактивность окна полностью отключена;
        // после окончания волны она вернётся, пока хвост мерцания доигрывает поверх UI.
        RootGrid.IsHitTestVisible = false;

        var run = PreparePowerSurgeRun(sourceRect, cardRects, viewWidth, viewHeight);
        _powerSurgeRun = run;

        var effect = TryCreatePowerSurgeEffect(run, BuildNormalizedCardRects(cardRects, viewWidth, viewHeight));
        if (effect is not null)
        {
            effect.Input = new ImageBrush(snapshot) { Stretch = Stretch.Fill };
            run.Effect = effect;
            PowerSurgeSnapshotImage.Effect = effect;
        }
        else
        {
            // Tier < 2 или шейдер недоступен: безопасное раскрытие затуханием без ShaderEffect.
            run.UseFallback = true;
        }

        ApplyPowerSurgeFrame(run, 0d);

        _powerSurgeClock = Stopwatch.StartNew();
        _powerSurgeCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        if (!_powerSurgeLoopActive)
        {
            CompositionTarget.Rendering += OnPowerSurgeRendering;
            _powerSurgeLoopActive = true;
        }

        await _powerSurgeCompletion.Task;
    }

    private void OnPowerSurgeRendering(object? sender, EventArgs e)
    {
        if (_powerSurgeRun is not { } run || _powerSurgeClock is null)
        {
            return;
        }

        var elapsed = _powerSurgeClock.Elapsed.TotalMilliseconds;

        if (!run.WaveFinished && elapsed >= PowerSurgeWaveDurationMs)
        {
            CompletePowerSurgeWave(run);
        }

        var clamped = Math.Clamp(elapsed, 0d, PowerSurgeTotalDurationMs);
        ApplyPowerSurgeFrame(run, clamped);

        if (elapsed >= PowerSurgeTotalDurationMs)
        {
            CompletePowerSurgeRun(run);
        }
    }

    private void CompletePowerSurgeWave(PowerSurgeRun run)
    {
        if (run.WaveFinished)
        {
            return;
        }

        run.WaveFinished = true;

        if (PowerSurgeSnapshotImage is not null)
        {
            PowerSurgeSnapshotImage.BeginAnimation(OpacityProperty, null);
            if (PowerSurgeSnapshotImage.Effect is PowerSurgeEffect effect)
            {
                effect.BeginAnimation(PowerSurgeEffect.ProgressProperty, null);
            }

            PowerSurgeSnapshotImage.Effect = null;
            PowerSurgeSnapshotImage.Source = null;
            PowerSurgeSnapshotImage.Opacity = 1;
        }

        if (PowerSurgeOverlay is not null)
        {
            PowerSurgeOverlay.Visibility = Visibility.Collapsed;
        }

        if (RootGrid is not null)
        {
            RootGrid.IsHitTestVisible = true;
        }
    }

    private void CompletePowerSurgeRun(PowerSurgeRun run)
    {
        if (!run.WaveFinished)
        {
            CompletePowerSurgeWave(run);
        }

        if (RootGrid is not null)
        {
            RootGrid.IsHitTestVisible = true;
        }

        if (_powerSurgeLoopActive)
        {
            CompositionTarget.Rendering -= OnPowerSurgeRendering;
            _powerSurgeLoopActive = false;
        }

        _powerSurgeClock?.Stop();
        _powerSurgeClock = null;

        var completion = _powerSurgeCompletion;
        _powerSurgeCompletion = null;
        completion?.TrySetResult(true);
    }

    private void StopPowerSurgeLoop()
    {
        if (_powerSurgeLoopActive)
        {
            CompositionTarget.Rendering -= OnPowerSurgeRendering;
            _powerSurgeLoopActive = false;
        }

        _powerSurgeClock?.Stop();
        _powerSurgeClock = null;

        var completion = _powerSurgeCompletion;
        _powerSurgeCompletion = null;
        completion?.TrySetResult(true);
    }

    private PowerSurgeRun PreparePowerSurgeRun(
        Rect sourceRect, Rect[] cardRects, double viewWidth, double viewHeight)
    {
        var amber = ThemeBrushColor("AccentPrimaryBrush");
        var green = ThemeBrushColor("StatusOkBrush");
        var borderSubtle = ThemeBrushColor("BorderSubtleBrush");

        var cornerRadiusValue = (CornerRadius)FindResource("CornerRadiusCard");
        var sourceCenterX = sourceRect.Left + (sourceRect.Width / 2d);
        var sourceCenterY = sourceRect.Top + (sourceRect.Height / 2d);
        var sourceHalfWidth = Math.Max(0.5d, sourceRect.Width / 2d);
        var sourceHalfHeight = Math.Max(0.5d, sourceRect.Height / 2d);
        var sourceCornerRadius = Math.Min(
            cornerRadiusValue.TopLeft,
            Math.Min(sourceHalfWidth, sourceHalfHeight));

        Point[] corners =
        [
            new(0d, 0d),
            new(viewWidth, 0d),
            new(0d, viewHeight),
            new(viewWidth, viewHeight)
        ];

        var rawMaxDistance = 0d;
        foreach (var corner in corners)
        {
            var distance = RoundedBoxDistance(
                corner.X - sourceCenterX,
                corner.Y - sourceCenterY,
                sourceHalfWidth,
                sourceHalfHeight,
                sourceCornerRadius);
            rawMaxDistance = Math.Max(rawMaxDistance, distance);
        }

        var maxDistance = Math.Max(1d, rawMaxDistance + PowerSurgeCardDensityDelayPx);

        var run = new PowerSurgeRun
        {
            Amber = amber,
            Green = green,
            MaxDistance = maxDistance,
            SourceCenterX = sourceCenterX,
            SourceCenterY = sourceCenterY,
            SourceHalfWidth = sourceHalfWidth,
            SourceHalfHeight = sourceHalfHeight,
            SourceCornerRadius = sourceCornerRadius,
            ViewWidth = viewWidth,
            ViewHeight = viewHeight
        };

        (FrameworkElement? Host, Border? Backdrop, Border? Glow)[] cardDefs =
        [
            (StatusPanelCard, StatusPanelBackdrop, StatusPanelGlow),
            (LimitPanelCard, LimitPanelBackdrop, LimitPanelGlow),
            (QuickBlockPanelCard, QuickBlockPanelBackdrop, QuickBlockPanelGlow),
            (SchedulePanelCard, SchedulePanelBackdrop, SchedulePanelGlow)
        ];

        for (var i = 0; i < cardDefs.Length; i++)
        {
            var def = cardDefs[i];
            if (def.Backdrop is null || def.Glow is null)
            {
                continue;
            }

            var bounds = i < cardRects.Length ? cardRects[i] : default;
            if (bounds.Width <= 0d || bounds.Height <= 0d)
            {
                continue;
            }

            var backdropBrush = new SolidColorBrush(borderSubtle);
            var glowBrush = new SolidColorBrush(amber);

            def.Backdrop.BorderBrush = backdropBrush;
            def.Glow.BorderBrush = glowBrush;
            def.Glow.Opacity = 0;

            var center = new Point(bounds.Left + (bounds.Width / 2d), bounds.Top + (bounds.Height / 2d));
            var distance = RoundedBoxDistance(
                center.X - sourceCenterX,
                center.Y - sourceCenterY,
                sourceHalfWidth,
                sourceHalfHeight,
                sourceCornerRadius);
            distance = AddCardDensityToDistance(distance, center, cardRects);

            run.Cards.Add(new PowerSurgeCardState
            {
                Backdrop = def.Backdrop,
                Glow = def.Glow,
                BackdropBorderBrush = backdropBrush,
                GlowBrush = glowBrush,
                BaseBorderColor = borderSubtle,
                Bounds = bounds,
                Center = center,
                PassTimeMs = WaveHitTimeMs(distance, maxDistance)
            });
        }

        SetupGuardSurgeVisuals(run, green);
        SetupBrandSurgeVisuals(run, green);
        CollectPowerSurgeTexts(run, cardRects);

        var segmentCenters = FuelGauge.GetSegmentCentersRelativeTo(RootGrid);
        var segmentHitTimes = new double[segmentCenters.Length];
        for (var i = 0; i < segmentCenters.Length; i++)
        {
            var center = segmentCenters[i];
            var distance = RoundedBoxDistance(
                center.X - sourceCenterX,
                center.Y - sourceCenterY,
                sourceHalfWidth,
                sourceHalfHeight,
                sourceCornerRadius);
            distance = AddCardDensityToDistance(distance, center, cardRects);
            segmentHitTimes[i] = WaveHitTimeMs(distance, maxDistance);
        }

        run.SegmentHitTimes = segmentHitTimes;
        return run;
    }

    private void SetupGuardSurgeVisuals(PowerSurgeRun run, Color green)
    {
        if (GuardShieldPanel is null)
        {
            return;
        }

        run.GuardBaseBorderColor = _borderDefaultBrush is SolidColorBrush borderBrush
            ? borderBrush.Color
            : ThemeBrushColor("BorderDefaultBrush");
        run.GuardBorderBrush = new SolidColorBrush(run.GuardBaseBorderColor);
        GuardShieldPanel.BorderBrush = run.GuardBorderBrush;

        run.GuardIndicatorBrush = new SolidColorBrush(green);
        GuardCoreDot.Fill = run.GuardIndicatorBrush;
        GuardNtpDot.Fill = run.GuardIndicatorBrush;
        GuardCoreValue.Foreground = run.GuardIndicatorBrush;
        GuardNtpValue.Foreground = run.GuardIndicatorBrush;
        GuardShieldTitle.Foreground = run.GuardIndicatorBrush;

        run.GuardIconBrush = new SolidColorBrush(green);
        foreach (var path in GuardActiveIcon.Children.OfType<System.Windows.Shapes.Path>())
        {
            path.Stroke = run.GuardIconBrush;
        }
    }

    private void SetupBrandSurgeVisuals(PowerSurgeRun run, Color green)
    {
        run.BrandCalmColor = _textMutedBrush is SolidColorBrush mutedBrush
            ? mutedBrush.Color
            : ThemeBrushColor("TextMutedBrush");
        run.BrandBrush = new SolidColorBrush(run.BrandCalmColor);

        GuardBrandText.Foreground = run.BrandBrush;
        GuardBrandText.Opacity = 0.55d;
        GuardBrandGlow.Opacity = 0d;
    }

    private void CollectPowerSurgeTexts(PowerSurgeRun run, Rect[] cardRects)
    {
        var primary = new HashSet<TextBlock>();
        void AddPrimary(TextBlock? text)
        {
            if (text is not null)
            {
                primary.Add(text);
            }
        }

        AddPrimary(LimitValueText);
        AddPrimary(CurrentLimitText);
        AddPrimary(StatusTitleText);
        AddPrimary(LimitTitleText);
        AddPrimary(QuickBlockTitleText);
        AddPrimary(ScheduleTitleText);
        AddPrimary(GuardShieldTitle);
        AddPrimary(GuardCoreValue);
        AddPrimary(GuardNtpValue);
        AddPrimary(ActiveGamesText);
        AddPrimary(FuelGauge.RemainingDigitsText);

        var seen = new HashSet<TextBlock>();
        var candidates = new List<TextBlock>();
        FrameworkElement?[] roots =
        [
            StatusPanelCard,
            LimitPanelCard,
            QuickBlockPanelCard,
            SchedulePanelCard,
            GuardShieldPanel
        ];

        foreach (var root in roots)
        {
            if (root is not null)
            {
                CollectTextBlocks(root, seen, candidates);
            }
        }

        var index = 0;
        foreach (var textBlock in candidates)
        {
            if (ReferenceEquals(textBlock, GuardBrandText) || ReferenceEquals(textBlock, GuardBrandGlow))
            {
                continue;
            }

            if (!textBlock.IsVisible || textBlock.ActualWidth <= 0d || textBlock.ActualHeight <= 0d)
            {
                continue;
            }

            var center = textBlock.TranslatePoint(
                new Point(textBlock.ActualWidth / 2d, textBlock.ActualHeight / 2d),
                RootGrid);

            var distance = RoundedBoxDistance(
                center.X - run.SourceCenterX,
                center.Y - run.SourceCenterY,
                run.SourceHalfWidth,
                run.SourceHalfHeight,
                run.SourceCornerRadius);
            distance = AddCardDensityToDistance(distance, center, cardRects);

            run.Texts.Add(new PowerSurgeTextState
            {
                Element = textBlock,
                BaseOpacity = textBlock.Opacity,
                Seed = index + 1d,
                HitTimeMs = WaveHitTimeMs(distance, run.MaxDistance),
                Primary = primary.Contains(textBlock)
            });
            index++;
        }
    }

    private static void CollectTextBlocks(DependencyObject root, HashSet<TextBlock> seen, List<TextBlock> output)
    {
        if (root is TextBlock textBlock)
        {
            if (seen.Add(textBlock))
            {
                output.Add(textBlock);
            }

            return;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            CollectTextBlocks(VisualTreeHelper.GetChild(root, i), seen, output);
        }
    }

    private static double AddCardDensityToDistance(double distance, Point point, Rect[] cardRects)
    {
        foreach (var rect in cardRects)
        {
            if (rect.Width > 0d && rect.Height > 0d && rect.Contains(point))
            {
                return distance + PowerSurgeCardDensityDelayPx;
            }
        }

        return distance;
    }

    private static double WaveHitTimeMs(double effectiveDistance, double maxDistance)
    {
        var progress = Math.Clamp(effectiveDistance / Math.Max(1d, maxDistance), 0d, 1d);
        // Обратная функция CubicEase Out: p = 1 - (1 - x)^3.
        var x = 1d - Math.Pow(1d - progress, 1d / 3d);
        return x * PowerSurgeWaveDurationMs;
    }

    private void ApplyPowerSurgeFrame(PowerSurgeRun run, double elapsedMs)
    {
        var clamped = Math.Clamp(elapsedMs, 0d, PowerSurgeTotalDurationMs);
        var waveT = Math.Clamp(clamped / PowerSurgeWaveDurationMs, 0d, 1d);
        var progress = 1d - Math.Pow(1d - waveT, 3d);

        if (run.Effect is not null)
        {
            run.Effect.Progress = progress;
        }
        else if (run.UseFallback && !run.WaveFinished)
        {
            PowerSurgeSnapshotImage.Opacity = Math.Clamp(1d - progress, 0d, 1d);
        }

        var tailFade = 1d - Smooth01((clamped - (PowerSurgeTotalDurationMs - 260d)) / 260d);
        ApplyCardSurgeFrame(run, clamped, tailFade);
        ApplyGuardSurgeFrame(run, clamped, tailFade);
        ApplyBrandSurgeFrame(run, clamped, tailFade);
        ApplyTextFlickerFrame(run, clamped);
        FuelGauge.ApplyPowerSurgeFrame(clamped, PowerSurgeTotalDurationMs, run.SegmentHitTimes);
    }

    private static void ApplyCardSurgeFrame(PowerSurgeRun run, double elapsedMs, double tailFade)
    {
        foreach (var card in run.Cards)
        {
            var centerOffset = elapsedMs - card.PassTimeMs;
            var crest = Math.Exp(-(centerOffset * centerOffset) / (PowerSurgeCardCrestWidthMs * PowerSurgeCardCrestWidthMs));

            // Тонкая рамка (1 px) плавно переливается зелёным с деликатным свечением;
            // панели не масштабируются и не смещаются.
            var strength = Math.Clamp(crest * 0.9d * tailFade, 0d, 1d);
            card.BackdropBorderBrush.Color = LerpColor(card.BaseBorderColor, run.Green, strength);
            card.GlowBrush.Color = run.Green;
            card.Glow.Opacity = Math.Clamp(crest * 0.42d * tailFade, 0d, 0.42d);
        }
    }

    private void ApplyGuardSurgeFrame(PowerSurgeRun run, double elapsedMs, double tailFade)
    {
        var pulse = GuardPulseEnvelope(elapsedMs, tailFade);
        var shimmerMix = 0.5d + (0.5d * Math.Sin((elapsedMs * 0.022d) + 0.9d));
        var shimmer = LerpColor(run.Amber, run.Green, shimmerMix);

        if (run.GuardBorderBrush is not null)
        {
            run.GuardBorderBrush.Color = LerpColor(run.GuardBaseBorderColor, run.Green, pulse * 0.9d);
        }

        if (run.GuardIndicatorBrush is not null)
        {
            run.GuardIndicatorBrush.Color = LerpColor(run.Green, shimmer, pulse * 0.85d);
        }

        if (run.GuardIconBrush is not null)
        {
            run.GuardIconBrush.Color = LerpColor(run.Green, shimmer, pulse * 0.85d);
        }

        if (_instantBlockBackground is not null && _instantBlockBorder is not null)
        {
            var quickBlockColor = LerpColor(run.Amber, shimmer, pulse * 0.8d);
            _instantBlockBackground.Color = quickBlockColor;
            _instantBlockBorder.Color = quickBlockColor;
        }
    }

    private void ApplyBrandSurgeFrame(PowerSurgeRun run, double elapsedMs, double tailFade)
    {
        var pulse = BrandPulseEnvelope(elapsedMs, tailFade);

        if (run.BrandBrush is not null)
        {
            run.BrandBrush.Color = LerpColor(run.BrandCalmColor, run.Green, Math.Clamp(pulse * 0.9d, 0d, 1d));
        }

        GuardBrandText.Opacity = 0.55d + (0.45d * pulse);
        GuardBrandGlow.Opacity = Math.Clamp(pulse * 0.9d, 0d, 0.9d);
    }

    private static void ApplyTextFlickerFrame(PowerSurgeRun run, double elapsedMs)
    {
        var tailFade = 1d - Smooth01(
            (elapsedMs - (PowerSurgeTotalDurationMs - 260d)) / 260d);

        foreach (var state in run.Texts)
        {
            if (elapsedMs <= state.HitTimeMs)
            {
                state.Element.Opacity = state.BaseOpacity;
                continue;
            }

            var local = elapsedMs - state.HitTimeMs;
            var seed = (int)state.Seed;

            double attackMs;
            double keyIntervalMs;
            double minLevel;
            double maxLevel;

            if (state.Primary)
            {
                // Мягкие плавные колебания: каждая просадка и возврат занимают ~190 мс.
                attackMs = 140d;
                keyIntervalMs = 95d;
                minLevel = 0.62d;
                maxLevel = 1.0d;
            }
            else
            {
                // Дополнительный слой: ещё более плавное и едва заметное колебание.
                attackMs = 180d;
                keyIntervalMs = 125d;
                minLevel = 0.82d;
                maxLevel = 1.0d;
            }

            var noise = SmoothNoise01(seed, local, keyIntervalMs);
            var level = minLevel + ((maxLevel - minLevel) * noise);
            var attack = Smooth01(Math.Clamp(local / attackMs, 0d, 1d));
            var factor = 1d - (attack * tailFade * (1d - level));

            var opacity = state.BaseOpacity * Math.Clamp(factor, 0d, 1d);
            state.Element.Opacity = Math.Clamp(opacity, 0d, 1d);
        }
    }

    /// <summary>Плавный шум: SmoothStep-интерполяция между ключевыми точками с мягкими краями.</summary>
    private static double SmoothNoise01(int seed, double localMs, double keyIntervalMs)
    {
        var position = (localMs / Math.Max(1d, keyIntervalMs)) + (seed * 0.61803398875d);
        var index = (int)Math.Floor(position);
        var t = position - index;

        var a = Hash01((seed * 131) + (index * 97), 23);
        var b = Hash01((seed * 131) + ((index + 1) * 97), 23);
        return a + ((b - a) * Smooth01(t));
    }

    private static double BrandPulseEnvelope(double elapsedMs, double tailFade)
    {
        if (elapsedMs <= 0d)
        {
            return 0d;
        }

        const double riseMs = 260d;
        var rise = Smooth01(Math.Clamp(elapsedMs / riseMs, 0d, 1d));
        var fallSpan = Math.Max(1d, PowerSurgeTotalDurationMs - riseMs);
        var fall = 1d - Smooth01(Math.Clamp((elapsedMs - riseMs) / fallSpan, 0d, 1d));
        return Math.Clamp(rise * fall * tailFade, 0d, 1d);
    }

    private static double GuardPulseEnvelope(double elapsedMs, double tailFade)
    {
        if (elapsedMs <= 0d)
        {
            return 0d;
        }

        const double attackMs = 160d;
        const double decayMs = 480d;
        var envelope = elapsedMs < attackMs
            ? Smooth01(elapsedMs / attackMs)
            : Math.Exp(-(elapsedMs - attackMs) / decayMs);
        return Math.Clamp(envelope * tailFade, 0d, 1d);
    }

    private static double Smooth01(double value)
    {
        var t = Math.Clamp(value, 0d, 1d);
        return t * t * (3d - (2d * t));
    }

    private static double Hash01(int seed, int salt)
    {
        unchecked
        {
            var x = (uint)((seed * 374761393) + (salt * 668265263));
            x = (x ^ (x >> 13)) * 1274126177u;
            x ^= x >> 16;
            return (x & 0xFFFFFFu) / 16777215d;
        }
    }

    private static Color LerpColor(Color from, Color to, double amount)
    {
        var t = Math.Clamp(amount, 0d, 1d);
        return Color.FromRgb(
            (byte)Math.Round(from.R + ((to.R - from.R) * t)),
            (byte)Math.Round(from.G + ((to.G - from.G) * t)),
            (byte)Math.Round(from.B + ((to.B - from.B) * t)));
    }

    private PowerSurgeEffect? TryCreatePowerSurgeEffect(PowerSurgeRun run, Rect[] normalizedCards)
    {
        if ((RenderCapability.Tier >> 16) < 2)
        {
            return null;
        }

        try
        {
            var effect = new PowerSurgeEffect
            {
                Progress = 0d,
                CenterX = run.SourceCenterX,
                CenterY = run.SourceCenterY,
                HalfWidth = run.SourceHalfWidth,
                HalfHeight = run.SourceHalfHeight,
                CornerRadius = run.SourceCornerRadius,
                MaxDistance = run.MaxDistance,
                ViewWidth = run.ViewWidth,
                ViewHeight = run.ViewHeight,
                RingWidth = PowerSurgeRingWidthPx,
                RefractStrength = PowerSurgeRefractStrengthPx,
                ChromaStrength = PowerSurgeChromaStrengthPx,
                BlurStrength = PowerSurgeBlurStrengthPx
            };

            if (normalizedCards.Length > 0)
            {
                effect.Card0Min = new Point(normalizedCards[0].Left, normalizedCards[0].Top);
                effect.Card0Size = new Size(normalizedCards[0].Width, normalizedCards[0].Height);
            }

            if (normalizedCards.Length > 1)
            {
                effect.Card1Min = new Point(normalizedCards[1].Left, normalizedCards[1].Top);
                effect.Card1Size = new Size(normalizedCards[1].Width, normalizedCards[1].Height);
            }

            if (normalizedCards.Length > 2)
            {
                effect.Card2Min = new Point(normalizedCards[2].Left, normalizedCards[2].Top);
                effect.Card2Size = new Size(normalizedCards[2].Width, normalizedCards[2].Height);
            }

            if (normalizedCards.Length > 3)
            {
                effect.Card3Min = new Point(normalizedCards[3].Left, normalizedCards[3].Top);
                effect.Card3Size = new Size(normalizedCards[3].Width, normalizedCards[3].Height);
            }

            return effect;
        }
        catch (Exception)
        {
            // Шейдер не загрузился: остаемся на fallback-раскрытии.
            return null;
        }
    }

    private static Rect[] BuildNormalizedCardRects(Rect[] cardRects, double viewWidth, double viewHeight)
    {
        var result = new Rect[cardRects.Length];
        for (var i = 0; i < cardRects.Length; i++)
        {
            var rect = cardRects[i];
            if (rect.Width <= 0d || rect.Height <= 0d)
            {
                result[i] = new Rect(0d, 0d, 0d, 0d);
                continue;
            }

            var left = Math.Clamp(rect.Left / viewWidth, 0d, 1d);
            var top = Math.Clamp(rect.Top / viewHeight, 0d, 1d);
            var right = Math.Clamp(rect.Right / viewWidth, 0d, 1d);
            var bottom = Math.Clamp(rect.Bottom / viewHeight, 0d, 1d);
            result[i] = new Rect(left, top, Math.Max(0d, right - left), Math.Max(0d, bottom - top));
        }

        return result;
    }

    private static double RoundedBoxDistance(
        double x, double y, double halfWidth, double halfHeight, double radius)
    {
        var qx = Math.Abs(x) - halfWidth + radius;
        var qy = Math.Abs(y) - halfHeight + radius;
        var outsideX = Math.Max(qx, 0d);
        var outsideY = Math.Max(qy, 0d);

        return Math.Min(Math.Max(qx, qy), 0d)
            + Math.Sqrt((outsideX * outsideX) + (outsideY * outsideY))
            - radius;
    }

    /// <summary>Внешние границы панели защиты в её позиции после Фазы 1.</summary>
    private Rect GetProtectionPanelBoundsForSurge()
    {
        var fallbackWidth = Math.Max(1d, RootGrid.ActualWidth);
        var fallbackHeight = Math.Max(1d, RootGrid.ActualHeight);

        if (GuardShieldPanel is null || GuardShieldPanel.ActualWidth <= 0d || GuardShieldPanel.ActualHeight <= 0d)
        {
            return new Rect(fallbackWidth / 2d, fallbackHeight / 2d, 1d, 1d);
        }

        var origin = GuardShieldPanel.TranslatePoint(new Point(0d, 0d), RootGrid);
        return new Rect(origin.X, origin.Y, GuardShieldPanel.ActualWidth, GuardShieldPanel.ActualHeight);
    }

    private Rect[] GetPowerSurgeCardBounds()
    {
        return
        [
            GetElementBoundsInRoot(StatusPanelCard),
            GetElementBoundsInRoot(LimitPanelCard),
            GetElementBoundsInRoot(QuickBlockPanelCard),
            GetElementBoundsInRoot(SchedulePanelCard)
        ];
    }

    private Rect GetElementBoundsInRoot(FrameworkElement? element)
    {
        if (element is null || element.ActualWidth <= 0d || element.ActualHeight <= 0d)
        {
            return new Rect(0d, 0d, 0d, 0d);
        }

        var origin = element.TranslatePoint(new Point(0d, 0d), RootGrid);
        return new Rect(origin.X, origin.Y, element.ActualWidth, element.ActualHeight);
    }

    private RenderTargetBitmap CaptureRootSnapshot()
    {
        RootGrid.UpdateLayout();

        var dpi = VisualTreeHelper.GetDpi(RootGrid);
        var width = Math.Max(1d, RootGrid.ActualWidth);
        var height = Math.Max(1d, RootGrid.ActualHeight);
        var pixelWidth = Math.Max(1, (int)Math.Round(width * dpi.DpiScaleX));
        var pixelHeight = Math.Max(1, (int)Math.Round(height * dpi.DpiScaleY));

        var bitmap = new RenderTargetBitmap(
            pixelWidth,
            pixelHeight,
            96d * dpi.DpiScaleX,
            96d * dpi.DpiScaleY,
            PixelFormats.Pbgra32);

        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(
                new VisualBrush(RootGrid) { Stretch = Stretch.Fill },
                null,
                new Rect(0d, 0d, width, height));
        }

        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private void EndPowerSurgeVisuals()
    {
        StopPowerSurgeLoop();
        var run = _powerSurgeRun;
        _powerSurgeRun = null;

        if (PowerSurgeSnapshotImage is not null)
        {
            PowerSurgeSnapshotImage.BeginAnimation(OpacityProperty, null);

            if (PowerSurgeSnapshotImage.Effect is PowerSurgeEffect effect)
            {
                effect.BeginAnimation(PowerSurgeEffect.ProgressProperty, null);
            }

            PowerSurgeSnapshotImage.Effect = null;
            PowerSurgeSnapshotImage.Source = null;
            PowerSurgeSnapshotImage.Opacity = 1;
        }

        if (PowerSurgeOverlay is not null)
        {
            PowerSurgeOverlay.Visibility = Visibility.Collapsed;
        }

        if (PowerOffVeil is not null)
        {
            PowerOffVeil.Visibility = Visibility.Collapsed;
        }

        if (RootGrid is not null)
        {
            RootGrid.IsHitTestVisible = true;
        }

        if (run is not null)
        {
            foreach (var text in run.Texts)
            {
                text.Element.BeginAnimation(OpacityProperty, null);
                text.Element.Opacity = text.BaseOpacity;
            }
        }

        ResetSurgeCardVisuals();

        if (GuardBrandText is not null)
        {
            GuardBrandText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            GuardBrandText.Opacity = 0.55d;
        }

        if (GuardBrandGlow is not null)
        {
            GuardBrandGlow.Opacity = 0d;
        }

        _poweredOffVisual = false;
        _guardIconsPoweredOff = null;
        UpdateGuardShieldVisuals(IsProtectionActive());

        _instantBlockAccentApplied = null;
        UpdateInstantBlockState(immediate: true);

        FuelGauge.EndPowerSurge();
    }

    private void ResetSurgeCardVisuals()
    {
        ResetCardSurgeVisual(StatusPanelBackdrop, StatusPanelGlow);
        ResetCardSurgeVisual(LimitPanelBackdrop, LimitPanelGlow);
        ResetCardSurgeVisual(QuickBlockPanelBackdrop, QuickBlockPanelGlow);
        ResetCardSurgeVisual(SchedulePanelBackdrop, SchedulePanelGlow);
    }

    private static void ResetCardSurgeVisual(Border? backdrop, Border? glow)
    {
        backdrop?.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

        if (glow is not null)
        {
            glow.SetResourceReference(Border.BorderBrushProperty, "AccentPrimaryBrush");
            glow.Opacity = 0d;
        }
    }
}
