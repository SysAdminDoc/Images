using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Images.Services;

/// <summary>
/// V140-279: the one answer to "should this move?" for every animation in the viewer. Reduce
/// motion is the user's choice; until they make one it follows Windows' Animation effects switch.
/// With motion reduced an animation jumps to its end state, a pulse doesn't start, and menus
/// open without fading.
/// </summary>
public static class MotionPolicy
{
    private static bool? _pinned;

    // Read each time, so a change in Settings or in Windows applies to the next animation.
    public static bool ReduceMotion => _pinned ?? Resolve(SettingsService.Instance, SystemParameters.ClientAreaAnimation);

    /// <summary>The user's choice when there is one, otherwise the opposite of Windows' Animation effects.</summary>
    public static bool Resolve(SettingsService settings, bool windowsAnimates)
        => settings.GetBool(Keys.AccessibilityReduceMotion, !windowsAnimates);

    /// <summary>Tests pin the answer; null goes back to the setting.</summary>
    internal static void Pin(bool? reduceMotion)
    {
        _pinned = reduceMotion;
        NotifyChanged();
    }

    static MotionPolicy()
    {
        SystemParameters.StaticPropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation))
                NotifyChanged();
        };
    }

    /// <summary>How menus and drop-downs open: a fade, or at once with motion reduced.</summary>
    public static PopupAnimation PopupAnimation => ReduceMotion ? PopupAnimation.None : PopupAnimation.Fade;

    // WPF watches this event to refresh bindings to PopupAnimation.
    public static event EventHandler? PopupAnimationChanged;

    /// <summary>Call after the Reduce motion setting changes, so the next menu opened follows it.</summary>
    public static void NotifyChanged() => PopupAnimationChanged?.Invoke(null, EventArgs.Empty);

    /// <summary>
    /// Runs the animation, or with motion reduced, sets its end value at once. A pulse (one that
    /// reverses) ends where it began, so then it is only stopped.
    /// </summary>
    public static void Animate(IAnimatable target, DependencyProperty property, DoubleAnimation animation)
    {
        if (!ReduceMotion)
        {
            target.BeginAnimation(property, animation);
            return;
        }

        target.BeginAnimation(property, null);
        if (!animation.AutoReverse && animation.To is double end && target is DependencyObject owner)
            owner.SetValue(property, end);
    }

    private static readonly CubicEase EaseOut = FrozenEaseOut();

    private static CubicEase FrozenEaseOut()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private static Duration MotionDuration(FrameworkElement element, string key, double fallbackMilliseconds)
        => element.TryFindResource(key) is Duration duration ? duration : new Duration(TimeSpan.FromMilliseconds(fallbackMilliseconds));

    // Fades the element in from transparent each time it is shown. The value is how long it takes.
    public static readonly DependencyProperty FadeInOnShowProperty = DependencyProperty.RegisterAttached(
        "FadeInOnShow", typeof(Duration), typeof(MotionPolicy),
        new PropertyMetadata(Duration.Automatic, OnFadeInOnShowChanged));

    public static Duration GetFadeInOnShow(DependencyObject element) => (Duration)element.GetValue(FadeInOnShowProperty);

    public static void SetFadeInOnShow(DependencyObject element, Duration value) => element.SetValue(FadeInOnShowProperty, value);

    private static void OnFadeInOnShowChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element)
            return;

        element.IsVisibleChanged -= FadeInWhenShown;
        if (!((Duration)e.NewValue).HasTimeSpan)
            return;

        element.IsVisibleChanged += FadeInWhenShown;
        if (element.IsVisible)
            FadeIn(element);
    }

    private static void FadeInWhenShown(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is UIElement element && (bool)e.NewValue)
            FadeIn(element);
    }

    private static void FadeIn(UIElement element)
        => Animate(element, UIElement.OpacityProperty, new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = GetFadeInOnShow(element),
            EasingFunction = EaseOut,
        });

    // The loading dot: a slow opacity pulse while true, still at full opacity otherwise.
    public static readonly DependencyProperty PulseProperty = DependencyProperty.RegisterAttached(
        "Pulse", typeof(bool), typeof(MotionPolicy),
        new PropertyMetadata(false, OnPulseChanged));

    public static bool GetPulse(DependencyObject element) => (bool)element.GetValue(PulseProperty);

    public static void SetPulse(DependencyObject element, bool value) => element.SetValue(PulseProperty, value);

    private static void OnPulseChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element)
            return;

        if (!(bool)e.NewValue)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            return;
        }

        Animate(element, UIElement.OpacityProperty, new DoubleAnimation
        {
            From = 0.3,
            To = 1,
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            Duration = new Duration(TimeSpan.FromMilliseconds(600)),
        });
    }

    // A confirmation pop: the element's ScaleTransform grows by half and settles back, each time
    // this turns true.
    public static readonly DependencyProperty PopProperty = DependencyProperty.RegisterAttached(
        "Pop", typeof(bool), typeof(MotionPolicy),
        new PropertyMetadata(false, OnPopChanged));

    public static bool GetPop(DependencyObject element) => (bool)element.GetValue(PopProperty);

    public static void SetPop(DependencyObject element, bool value) => element.SetValue(PopProperty, value);

    private static void OnPopChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (!(bool)e.NewValue || d is not FrameworkElement { RenderTransform: ScaleTransform scale } element)
            return;

        // A transform written in a template is frozen so its copies can share it, and animating it
        // throws. The element gets its own copy first.
        if (scale.IsFrozen)
        {
            scale = scale.Clone();
            element.RenderTransform = scale;
        }

        var duration = MotionDuration(element, "Motion.Base", 180);
        foreach (var axis in new[] { ScaleTransform.ScaleXProperty, ScaleTransform.ScaleYProperty })
        {
            Animate(scale, axis, new DoubleAnimation
            {
                From = 1,
                To = 1.5,
                AutoReverse = true,
                Duration = duration,
                EasingFunction = EaseOut,
            });
        }
    }
}
