using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Wpf.Ui.Controls;

namespace NetPulse.App.Services;

public static class FluentMotion
{
    private sealed class MotionTransformState(TransformGroup group, ScaleTransform scale, TranslateTransform translate)
    {
        public TransformGroup Group { get; } = group;
        public ScaleTransform Scale { get; } = scale;
        public TranslateTransform Translate { get; } = translate;
    }

    private sealed class ActiveTicketMap
    {
        public readonly Dictionary<DependencyProperty, long> Tickets = [];
    }

    private static readonly ConditionalWeakTable<FrameworkElement, MotionTransformState> TransformCache = new();
    private static readonly ConditionalWeakTable<DependencyObject, ActiveTicketMap> TicketCache = new();
    private static readonly ConditionalWeakTable<InfoBar, EventHandler> InfoBarHandlers = new();
    private static readonly ConditionalWeakTable<FrameworkElement, RoutedEventHandler> PendingNavLoadHandlers = new();

    private static readonly IEasingFunction QuarticOut = CreateQuarticOut();
    private static readonly IEasingFunction QuadraticOut = CreateQuadraticOut();

    private static bool _globalInitialized;
    private static long _sequence;

    public static bool IsEnabled { get; set; } = true;

    public static bool ShouldAnimate => IsEnabled && SystemParameters.ClientAreaAnimation;

    public static readonly DependencyProperty EnableHoverLiftProperty = DependencyProperty.RegisterAttached(
        "EnableHoverLift",
        typeof(bool),
        typeof(FluentMotion),
        new PropertyMetadata(false, OnEnableHoverLiftChanged));

    public static bool GetEnableHoverLift(FrameworkElement element) => (bool)element.GetValue(EnableHoverLiftProperty);
    public static void SetEnableHoverLift(FrameworkElement element, bool value) => element.SetValue(EnableHoverLiftProperty, value);

    public static readonly DependencyProperty EnableRowGlideProperty = DependencyProperty.RegisterAttached(
        "EnableRowGlide",
        typeof(bool),
        typeof(FluentMotion),
        new PropertyMetadata(false, OnEnableRowGlideChanged));

    public static bool GetEnableRowGlide(FrameworkElement element) => (bool)element.GetValue(EnableRowGlideProperty);
    public static void SetEnableRowGlide(FrameworkElement element, bool value) => element.SetValue(EnableRowGlideProperty, value);

    public static readonly DependencyProperty EnableBannerRevealProperty = DependencyProperty.RegisterAttached(
        "EnableBannerReveal",
        typeof(bool),
        typeof(FluentMotion),
        new PropertyMetadata(false, OnEnableBannerRevealChanged));

    public static bool GetEnableBannerReveal(InfoBar element) => (bool)element.GetValue(EnableBannerRevealProperty);
    public static void SetEnableBannerReveal(InfoBar element, bool value) => element.SetValue(EnableBannerRevealProperty, value);

    public static readonly DependencyProperty SmoothValueProperty = DependencyProperty.RegisterAttached(
        "SmoothValue",
        typeof(double),
        typeof(FluentMotion),
        new PropertyMetadata(0.0, OnSmoothValueChanged));

    public static double GetSmoothValue(RangeBase element) => (double)element.GetValue(SmoothValueProperty);
    public static void SetSmoothValue(RangeBase element, double value) => element.SetValue(SmoothValueProperty, value);

    public static void InitializeGlobalEffects()
    {
        if (_globalInitialized)
        {
            return;
        }
        _globalInitialized = true;

        EventManager.RegisterClassHandler(
            typeof(Wpf.Ui.Controls.Button),
            UIElement.MouseEnterEvent,
            new MouseEventHandler(OnButtonMouseEnter));

        EventManager.RegisterClassHandler(
            typeof(Wpf.Ui.Controls.Button),
            UIElement.MouseLeaveEvent,
            new MouseEventHandler(OnButtonMouseLeave));

        EventManager.RegisterClassHandler(
            typeof(Wpf.Ui.Controls.Button),
            UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler(OnButtonMouseDown));

        EventManager.RegisterClassHandler(
            typeof(Wpf.Ui.Controls.Button),
            UIElement.PreviewMouseLeftButtonUpEvent,
            new MouseButtonEventHandler(OnButtonMouseUp));

        EventManager.RegisterClassHandler(
            typeof(CardControl),
            UIElement.MouseEnterEvent,
            new MouseEventHandler(OnCardControlMouseEnter));

        EventManager.RegisterClassHandler(
            typeof(CardControl),
            UIElement.MouseLeaveEvent,
            new MouseEventHandler(OnCardControlMouseLeave));
    }

    public static void AttachWindowEntrance(Window window, FrameworkElement rootContent)
    {
        void OnLoaded(object sender, RoutedEventArgs e)
        {
            window.Loaded -= OnLoaded;
            PlaySubtleEntrance(rootContent, offsetY: 10, startScale: 0.988, durationMs: 320, amplitude: 0.22);
        }

        window.Loaded += OnLoaded;
    }

    public static void PlaySubtleRestorePulse(FrameworkElement rootContent)
    {
        PlaySubtleEntrance(rootContent, offsetY: 8, startScale: 0.99, durationMs: 260, amplitude: 0.24);
    }

    public static void AttachNavigationTransitions(NavigationView navigationView)
    {
        navigationView.Navigated += (_, args) =>
        {
            if (args.Page is not FrameworkElement page)
            {
                return;
            }

            if (PendingNavLoadHandlers.TryGetValue(page, out var priorHandler))
            {
                page.Loaded -= priorHandler;
                PendingNavLoadHandlers.Remove(page);
            }

            if (!ShouldAnimate)
            {
                ResetToRest(page);
                return;
            }

            if (page.IsLoaded)
            {
                StartPageEntrance(page);
            }
            else
            {
                page.Opacity = 0.0;
                RoutedEventHandler? onLoaded = null;
                onLoaded = (_, _) =>
                {
                    page.Loaded -= onLoaded;
                    PendingNavLoadHandlers.Remove(page);
                    StartPageEntrance(page);
                };
                PendingNavLoadHandlers.AddOrUpdate(page, onLoaded);
                page.Loaded += onLoaded;
            }
        };
    }

    private static void StartPageEntrance(FrameworkElement page)
    {
        if (!ShouldAnimate)
        {
            ResetToRest(page);
            return;
        }

        PlaySubtleEntrance(page, offsetY: 14, startScale: 0.992, durationMs: 300, amplitude: 0.22);

        DependencyObject? contentRoot = page switch
        {
            UserControl uc => uc.Content as DependencyObject,
            System.Windows.Controls.Page p => p.Content as DependencyObject,
            ContentControl cc => cc.Content as DependencyObject,
            _ => null
        };

        if (contentRoot is ScrollViewer sv)
        {
            contentRoot = sv.Content as DependencyObject;
        }

        if (contentRoot is not Panel panel)
        {
            return;
        }

        int delayMs = 0;
        int animatedCount = 0;
        var ease = CreateBackOut(0.24);

        foreach (var child in panel.Children)
        {
            if (child is FrameworkElement fe && fe.Visibility == Visibility.Visible)
            {
                var (_, childTranslate) = EnsureMotionTransforms(fe);
                childTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                childTranslate.Y = 10.0;
                AnimateProperty(
                    childTranslate,
                    TranslateTransform.YProperty,
                    10.0,
                    0.0,
                    300,
                    ease,
                    beginTimeMs: delayMs,
                    clearClockOnRest: true);

                delayMs += 32;
                if (++animatedCount >= 6)
                {
                    break;
                }
            }
        }
    }

    private static void PlaySubtleEntrance(
        FrameworkElement element,
        double offsetY,
        double startScale,
        int durationMs,
        double amplitude)
    {
        if (!ShouldAnimate)
        {
            ResetToRest(element);
            return;
        }

        var (scale, translate) = EnsureMotionTransforms(element);
        var ease = CreateBackOut(amplitude);

        AnimateProperty(element, UIElement.OpacityProperty, 0.0, 1.0, Math.Min(220, durationMs), QuarticOut, clearClockOnRest: true);
        AnimateProperty(translate, TranslateTransform.YProperty, offsetY, 0.0, durationMs, ease, clearClockOnRest: true);
        AnimateProperty(scale, ScaleTransform.ScaleXProperty, startScale, 1.0, durationMs, ease, clearClockOnRest: true);
        AnimateProperty(scale, ScaleTransform.ScaleYProperty, startScale, 1.0, durationMs, ease, clearClockOnRest: true);
    }

    private static void ResetToRest(FrameworkElement element)
    {
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = 1.0;

        if (TransformCache.TryGetValue(element, out var state))
        {
            state.Translate.BeginAnimation(TranslateTransform.XProperty, null);
            state.Translate.BeginAnimation(TranslateTransform.YProperty, null);
            state.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            state.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            state.Translate.X = 0.0;
            state.Translate.Y = 0.0;
            state.Scale.ScaleX = 1.0;
            state.Scale.ScaleY = 1.0;
        }
    }

    private static void OnButtonMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not Wpf.Ui.Controls.Button btn || !btn.IsEnabled || !ShouldAnimate)
        {
            return;
        }

        var (scale, _) = EnsureMotionTransforms(btn);
        var ease = CreateBackOut(0.26);
        AnimateProperty(scale, ScaleTransform.ScaleXProperty, null, 1.018, 180, ease, clearClockOnRest: false);
        AnimateProperty(scale, ScaleTransform.ScaleYProperty, null, 1.018, 180, ease, clearClockOnRest: false);
    }

    private static void OnButtonMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not Wpf.Ui.Controls.Button btn)
        {
            return;
        }

        if (!TransformCache.TryGetValue(btn, out var state))
        {
            return;
        }

        if (!ShouldAnimate)
        {
            ResetToRest(btn);
            return;
        }

        AnimateProperty(state.Scale, ScaleTransform.ScaleXProperty, null, 1.0, 200, QuarticOut, clearClockOnRest: true);
        AnimateProperty(state.Scale, ScaleTransform.ScaleYProperty, null, 1.0, 200, QuarticOut, clearClockOnRest: true);
    }

    private static void OnButtonMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Wpf.Ui.Controls.Button btn || !btn.IsEnabled || !ShouldAnimate)
        {
            return;
        }

        var (scale, _) = EnsureMotionTransforms(btn);
        AnimateProperty(scale, ScaleTransform.ScaleXProperty, null, 0.965, 85, QuadraticOut, clearClockOnRest: false);
        AnimateProperty(scale, ScaleTransform.ScaleYProperty, null, 0.965, 85, QuadraticOut, clearClockOnRest: false);
    }

    private static void OnButtonMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Wpf.Ui.Controls.Button btn || !btn.IsEnabled || !ShouldAnimate)
        {
            return;
        }

        var (scale, _) = EnsureMotionTransforms(btn);
        double target = btn.IsMouseOver ? 1.018 : 1.0;
        bool rest = !btn.IsMouseOver;
        var ease = CreateBackOut(0.36);
        AnimateProperty(scale, ScaleTransform.ScaleXProperty, null, target, 260, ease, clearClockOnRest: rest);
        AnimateProperty(scale, ScaleTransform.ScaleYProperty, null, target, 260, ease, clearClockOnRest: rest);
    }

    private static void OnCardControlMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not CardControl card || !ShouldAnimate)
        {
            return;
        }

        var (_, translate) = EnsureMotionTransforms(card);
        AnimateProperty(translate, TranslateTransform.YProperty, null, -1.5, 200, CreateBackOut(0.24), clearClockOnRest: false);
    }

    private static void OnCardControlMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not CardControl card || !TransformCache.TryGetValue(card, out var state))
        {
            return;
        }

        if (!ShouldAnimate)
        {
            ResetToRest(card);
            return;
        }

        AnimateProperty(state.Translate, TranslateTransform.YProperty, null, 0.0, 220, QuarticOut, clearClockOnRest: true);
    }

    private static void OnEnableHoverLiftChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe)
        {
            return;
        }

        fe.MouseEnter -= OnHoverLiftEnter;
        fe.MouseLeave -= OnHoverLiftLeave;
        fe.Unloaded -= OnMotionElementUnloaded;

        if ((bool)e.NewValue)
        {
            fe.MouseEnter += OnHoverLiftEnter;
            fe.MouseLeave += OnHoverLiftLeave;
            fe.Unloaded += OnMotionElementUnloaded;
        }
    }

    private static void OnHoverLiftEnter(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement fe || !ShouldAnimate)
        {
            return;
        }

        var (scale, translate) = EnsureMotionTransforms(fe);
        var ease = CreateBackOut(0.28);
        AnimateProperty(translate, TranslateTransform.YProperty, null, -2.5, 230, ease, clearClockOnRest: false);
        AnimateProperty(scale, ScaleTransform.ScaleXProperty, null, 1.008, 230, ease, clearClockOnRest: false);
        AnimateProperty(scale, ScaleTransform.ScaleYProperty, null, 1.008, 230, ease, clearClockOnRest: false);
    }

    private static void OnHoverLiftLeave(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement fe || !TransformCache.TryGetValue(fe, out var state))
        {
            return;
        }

        if (!ShouldAnimate)
        {
            ResetToRest(fe);
            return;
        }

        AnimateProperty(state.Translate, TranslateTransform.YProperty, null, 0.0, 240, QuarticOut, clearClockOnRest: true);
        AnimateProperty(state.Scale, ScaleTransform.ScaleXProperty, null, 1.0, 240, QuarticOut, clearClockOnRest: true);
        AnimateProperty(state.Scale, ScaleTransform.ScaleYProperty, null, 1.0, 240, QuarticOut, clearClockOnRest: true);
    }

    private static void OnEnableRowGlideChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe)
        {
            return;
        }

        fe.MouseEnter -= OnRowGlideEnter;
        fe.MouseLeave -= OnRowGlideLeave;
        fe.Unloaded -= OnMotionElementUnloaded;

        if ((bool)e.NewValue)
        {
            fe.MouseEnter += OnRowGlideEnter;
            fe.MouseLeave += OnRowGlideLeave;
            fe.Unloaded += OnMotionElementUnloaded;
        }
    }

    private static void OnRowGlideEnter(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement fe || !ShouldAnimate)
        {
            return;
        }

        var (_, translate) = EnsureMotionTransforms(fe);
        AnimateProperty(translate, TranslateTransform.XProperty, null, 2.5, 190, CreateBackOut(0.26), clearClockOnRest: false);
    }

    private static void OnRowGlideLeave(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement fe || !TransformCache.TryGetValue(fe, out var state))
        {
            return;
        }

        if (!ShouldAnimate)
        {
            ResetToRest(fe);
            return;
        }

        AnimateProperty(state.Translate, TranslateTransform.XProperty, null, 0.0, 200, QuarticOut, clearClockOnRest: true);
    }

    private static void OnMotionElementUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe)
        {
            ResetToRest(fe);
        }
    }

    private static void OnEnableBannerRevealChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not InfoBar infoBar)
        {
            return;
        }

        infoBar.Loaded -= OnInfoBarLoaded;
        infoBar.Unloaded -= OnInfoBarUnloaded;
        DetachInfoBarDescriptor(infoBar);

        if ((bool)e.NewValue)
        {
            infoBar.Loaded += OnInfoBarLoaded;
            infoBar.Unloaded += OnInfoBarUnloaded;
            if (infoBar.IsLoaded)
            {
                AttachInfoBarDescriptor(infoBar);
            }
        }
    }

    private static void OnInfoBarLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is InfoBar infoBar)
        {
            AttachInfoBarDescriptor(infoBar);
        }
    }

    private static void OnInfoBarUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is InfoBar infoBar)
        {
            DetachInfoBarDescriptor(infoBar);
            ResetToRest(infoBar);
        }
    }

    private static void AttachInfoBarDescriptor(InfoBar infoBar)
    {
        if (InfoBarHandlers.TryGetValue(infoBar, out _))
        {
            return;
        }

        var dpd = DependencyPropertyDescriptor.FromProperty(InfoBar.IsOpenProperty, typeof(InfoBar));
        if (dpd is null)
        {
            return;
        }

        EventHandler handler = (_, _) =>
        {
            if (infoBar.IsOpen && ShouldAnimate)
            {
                var (scale, translate) = EnsureMotionTransforms(infoBar);
                infoBar.RenderTransformOrigin = new Point(0.5, 0.0);
                var ease = CreateBackOut(0.30);
                AnimateProperty(infoBar, UIElement.OpacityProperty, 0.0, 1.0, 220, QuarticOut, clearClockOnRest: true);
                AnimateProperty(translate, TranslateTransform.YProperty, -10.0, 0.0, 300, ease, clearClockOnRest: true);
                AnimateProperty(scale, ScaleTransform.ScaleYProperty, 0.94, 1.0, 300, ease, clearClockOnRest: true);
            }
        };

        dpd.AddValueChanged(infoBar, handler);
        InfoBarHandlers.Add(infoBar, handler);
    }

    private static void DetachInfoBarDescriptor(InfoBar infoBar)
    {
        if (!InfoBarHandlers.TryGetValue(infoBar, out var handler))
        {
            return;
        }

        var dpd = DependencyPropertyDescriptor.FromProperty(InfoBar.IsOpenProperty, typeof(InfoBar));
        dpd?.RemoveValueChanged(infoBar, handler);
        InfoBarHandlers.Remove(infoBar);
    }

    private static void OnSmoothValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not RangeBase range)
        {
            return;
        }

        double target = Math.Clamp((double)e.NewValue, range.Minimum, range.Maximum);

        if (!ShouldAnimate || !range.IsLoaded)
        {
            range.BeginAnimation(RangeBase.ValueProperty, null);
            range.Value = target;
            return;
        }

        double from = range.Value;
        if (Math.Abs(target - from) < 0.05)
        {
            range.BeginAnimation(RangeBase.ValueProperty, null);
            range.Value = target;
            return;
        }

        AnimateProperty(range, RangeBase.ValueProperty, from, target, 340, CreateBackOut(0.14), clearClockOnRest: true);
    }

    private static (ScaleTransform Scale, TranslateTransform Translate) EnsureMotionTransforms(FrameworkElement element)
    {
        if (TransformCache.TryGetValue(element, out var cached) &&
            ReferenceEquals(element.RenderTransform, cached.Group))
        {
            return (cached.Scale, cached.Translate);
        }

        var scale = new ScaleTransform(1.0, 1.0);
        var translate = new TranslateTransform(0.0, 0.0);
        var group = new TransformGroup();

        var existing = element.RenderTransform;
        if (existing is not null && !ReferenceEquals(existing, Transform.Identity) && existing is not MatrixTransform { Matrix.IsIdentity: true })
        {
            group.Children.Add(existing);
        }

        group.Children.Add(scale);
        group.Children.Add(translate);

        element.RenderTransformOrigin = new Point(0.5, 0.5);
        element.RenderTransform = group;

        TransformCache.AddOrUpdate(element, new MotionTransformState(group, scale, translate));
        return (scale, translate);
    }

    private static void AnimateProperty(
        DependencyObject target,
        DependencyProperty property,
        double? fromValue,
        double toValue,
        int durationMs,
        IEasingFunction easing,
        int beginTimeMs = 0,
        bool clearClockOnRest = true)
    {
        if (target is not IAnimatable animatable)
        {
            return;
        }

        long ticket = Interlocked.Increment(ref _sequence);
        var ticketMap = TicketCache.GetOrCreateValue(target);
        ticketMap.Tickets[property] = ticket;

        var animation = new DoubleAnimation
        {
            To = toValue,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = easing
        };

        if (fromValue.HasValue)
        {
            animation.From = fromValue.Value;
        }

        if (beginTimeMs > 0)
        {
            animation.BeginTime = TimeSpan.FromMilliseconds(beginTimeMs);
        }

        if (clearClockOnRest)
        {
            animation.Completed += (_, _) =>
            {
                if (TicketCache.TryGetValue(target, out var map) &&
                    map.Tickets.TryGetValue(property, out var activeTicket) &&
                    activeTicket == ticket)
                {
                    target.SetValue(property, toValue);
                    animatable.BeginAnimation(property, null);
                }
            };
        }

        animatable.BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private static BackEase CreateBackOut(double amplitude)
    {
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = amplitude };
        ease.Freeze();
        return ease;
    }

    private static QuarticEase CreateQuarticOut()
    {
        var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private static QuadraticEase CreateQuadraticOut()
    {
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }
}
