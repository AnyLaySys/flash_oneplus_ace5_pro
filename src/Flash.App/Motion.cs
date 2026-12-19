using Flash.Core;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Numerics;
using Windows.UI.ViewManagement;
using static Microsoft.UI.Xaml.Hosting.ElementCompositionPreview;

namespace Flash.App;

public sealed partial class MainWindow
{
    readonly UISettings preferences = new();
    CompositionAnimationGroup? reveal;

    void StartMotion()
    {
        ConfigureMotion();
        preferences.AnimationsEnabledChanged += MotionChanged;
        Closed += (_, _) => preferences.AnimationsEnabledChanged -= MotionChanged;
        if (reveal == null) return;
        int delay = 0;
        foreach (var card in new UIElement[] { DeviceCard, ImageCard, DiskCard, LogCard, Footer })
        {
            if (card.Visibility != Visibility.Visible) continue;
            Play(card, Entrance(12, 240, delay));
            delay += 32;
        }
    }

    void MotionChanged(UISettings sender, object args) =>
        DispatcherQueue.TryEnqueue(() => { if (!closed) ConfigureMotion(); });

    CompositionAnimationGroup Entrance(float distance, int duration, int delay = 0)
    {
        var compositor = GetElementVisual(Root).Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new(.16f, 1), new(.3f, 1));
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Target = "Opacity";
        fade.InsertKeyFrame(0, delay == 0 ? .4f : 0);
        fade.InsertKeyFrame(1, 1, ease);
        var move = compositor.CreateVector3KeyFrameAnimation();
        move.Target = "Translation";
        move.InsertKeyFrame(0, new(0, distance, 0));
        move.InsertKeyFrame(1, Vector3.Zero, ease);
        move.Duration = fade.Duration = TimeSpan.FromMilliseconds(duration);
        move.DelayTime = fade.DelayTime = TimeSpan.FromMilliseconds(delay);
        move.DelayBehavior = fade.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        var group = compositor.CreateAnimationGroup();
        group.Add(fade);
        group.Add(move);
        return group;
    }

    void ConfigureMotion()
    {
        var compositor = GetElementVisual(Root).Compositor;
        reveal = preferences.AnimationsEnabled ? Entrance(5, 175) : null;
        ShowActivity();
        foreach (var panel in new UIElement[] { BootFields, AndroidRecoveryPanel, AndroidBootStatus,
            AndroidOptionsPanel, RepartitionOptions, PlanPanel, ImageCard, ApplyButton, EmptyLog, InstallProgressPanel })
        {
            SetIsTranslationEnabled(panel, true);
            SetImplicitShowAnimation(panel, reveal);
        }
        ImplicitAnimationCollection? layout = null;
        if (reveal != null)
        {
            var slide = compositor.CreateVector3KeyFrameAnimation();
            slide.Target = "Offset";
            slide.InsertExpressionKeyFrame(1, "this.FinalValue", compositor.CreateCubicBezierEasingFunction(new(.2f, .8f), new(.2f, 1)));
            slide.Duration = TimeSpan.FromMilliseconds(210);
            layout = compositor.CreateImplicitAnimationCollection();
            layout["Offset"] = slide;
        }
        foreach (var card in new UIElement[] { DiskCard, WarningCard, PlanPanel, LogCard, LogSurface })
            GetElementVisual(card).ImplicitAnimations = layout;
    }

    static void Play(UIElement element, CompositionAnimationGroup animation)
    {
        SetIsTranslationEnabled(element, true);
        GetElementVisual(element).StartAnimationGroup(animation);
    }

    void Reveal(UIElement element)
    {
        if (reveal != null && !closed) Play(element, reveal);
    }

    void SetStep(FontIcon icon, string glyph)
    {
        if (icon.Glyph == glyph) return;
        icon.Glyph = glyph;
        Reveal(icon);
    }

    void ShowActivity()
    {
        Activity.IsActive = busy && reveal != null && InstallProgressPanel.Visibility == Visibility.Collapsed;
        StatusIcon.Visibility = Show(!Activity.IsActive);
        SetStep(StatusIcon, session.Stage is Stage.Complete or Stage.Removed ? "\uE73E" : "\uE946");
    }

    void SpinRefresh()
    {
        if (reveal == null) return;
        var visual = GetElementVisual(RefreshIcon);
        visual.CenterPoint = new(visual.Size / 2, 0);
        var spin = visual.Compositor.CreateScalarKeyFrameAnimation();
        spin.InsertKeyFrame(0, 0);
        spin.InsertKeyFrame(1, 360);
        spin.Duration = TimeSpan.FromMilliseconds(480);
        visual.StartAnimation("RotationAngleInDegrees", spin);
    }
}
