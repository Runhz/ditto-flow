using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DittoFlow.Services;

/// <summary>
/// GPU-composited 120Hz+ coupled spring physics and inertia animation engine for DittoFlow.
/// Drives composited properties (<see cref="UIElement.OpacityProperty"/>, <see cref="Transform"/>,
/// and <see cref="RectangleGeometry"/> clip geometry) via a single shared <see cref="CompositionTarget.Rendering"/>
/// sub-stepped delta-time scheduler that automatically unhooks when idle (0% idle CPU).
/// Tracks per-target generation tokens and closing states via <see cref="ConditionalWeakTable{TKey, TValue}"/>
/// so mid-flight interruptions reverse seamlessly from live position and velocity without snapping.
/// </summary>
public static class MotionEngine
{
    private const int TargetFrameRate = 120;
    private const double MaxSubStep = 1.0 / 120.0;
    private const double MaxDeltaTime = 0.05;
    private const double PositionSettleTolerance = 0.001;
    private const double VelocitySettleTolerance = 0.01;
    private const double ExternalMutationTolerance = 1e-4;

    private static readonly ConditionalWeakTable<UIElement, StrongBox<int>> ElementGenerations = new();
    private static readonly ConditionalWeakTable<UIElement, StrongBox<bool>> ClosingStates = new();
    private static readonly ConditionalWeakTable<Animatable, StrongBox<int>> TransformGenerations = new();
    private static readonly ConditionalWeakTable<FrameworkElement, CapsuleSpringState> CapsuleStates = new();

    private static readonly Dictionary<(DependencyObject Target, DependencyProperty Property), ChannelAnimation> ActiveChannels = new();
    private static readonly List<ChannelAnimation> ChannelScratch = new();
    private static readonly List<CapsuleSpringState> ActiveCapsules = new();
    private static readonly List<CapsuleSpringState> CapsuleScratch = new();

    private static readonly BackEase SpinBackEase = CreateFrozenBackOut(0.32);

    private static bool _isRenderingHooked;
    private static long _lastTickTimestamp;

    private enum ChannelMode
    {
        Spring,
        Exponential,
        TimedEaseOut
    }

    private sealed class ChannelAnimation
    {
        public required DependencyObject Target;
        public required DependencyProperty Property;
        public required ChannelMode Mode;
        public double Value;
        public double Velocity;
        public double StartValue;
        public double TargetValue;
        public double LastWrittenValue;
        public double Stiffness;
        public double Damping;
        public double Speed;
        public double Elapsed;
        public double Duration;
        public bool IsSettled;
        public Action? OnSettled;
        public Action? OnSuperseded;
    }

    private sealed class CapsuleSpringState
    {
        public double Left;
        public double VLeft;
        public double Right;
        public double VRight;
        public double ScaleY = 1.0;
        public double VScaleY;
        public double TargetLeft;
        public double TargetRight;
        public double TargetWidth;
        public double TrackHeight;
        public double LeadStiffness;
        public double LeadDamping;
        public double TrailStiffness;
        public double TrailDamping;
        public bool Initialized;
        public bool Active;
        public RectangleGeometry? Geometry;
    }

    /// <summary>
    /// Pops a container into view with 4 coupled 120Hz+ jelly spring channels:
    /// snappy opacity fade, vertical spring translation, and phase-shifted asymmetric ScaleX/ScaleY squash-and-stretch.
    /// Smoothly reverses from current animated position and velocity when interrupting an active close.
    /// </summary>
    public static void JellyPopIn(
        UIElement container,
        TranslateTransform? translate,
        ScaleTransform? scale,
        double fromY = 34,
        double fromScaleX = 0.84,
        double fromScaleY = 0.76,
        double stiffness = 390,
        double damping = 18.5,
        double initialScaleYVelocity = 1.9,
        Action? onCompleted = null)
    {
        if (!EnsureUiThread(container, () => JellyPopIn(
                container,
                translate,
                scale,
                fromY,
                fromScaleX,
                fromScaleY,
                stiffness,
                damping,
                initialScaleYVelocity,
                onCompleted)))
        {
            return;
        }

        var tokenBox = ElementGenerations.GetOrCreateValue(container);
        int token = ++tokenBox.Value;

        var closingBox = ClosingStates.GetOrCreateValue(container);
        bool hasLiveOpacityClose = ActiveChannels.TryGetValue((container, UIElement.OpacityProperty), out var activeOpacity)
            && Math.Abs(container.Opacity - activeOpacity.LastWrittenValue) <= ExternalMutationTolerance;
        bool reversingOut = closingBox.Value && hasLiveOpacityClose && container.Opacity > 0.02;
        closingBox.Value = false;

        bool canTranslate = translate is not null && !translate.IsFrozen;
        bool canScale = scale is not null && !scale.IsFrozen;

        if (canTranslate)
        {
            var transTokenBox = TransformGenerations.GetOrCreateValue(translate!);
            transTokenBox.Value++;
        }

        if (canScale)
        {
            var scaleTokenBox = TransformGenerations.GetOrCreateValue(scale!);
            scaleTokenBox.Value++;
        }

        double safeStiffness = Math.Max(1.0, stiffness);
        double safeDamping = Math.Max(0.5, damping);

        int pending = 1 + (canTranslate ? 1 : 0) + (canScale ? 2 : 0);
        bool IsCurrent() => tokenBox.Value == token;
        void HandlePartDone()
        {
            if (!IsCurrent()) return;
            if (--pending == 0)
            {
                onCompleted?.Invoke();
            }
        }

        if (canTranslate)
        {
            StartSpringChannel(
                translate!,
                translate!,
                TranslateTransform.YProperty,
                useCurrentState: reversingOut,
                fallbackStart: fromY,
                fallbackVelocity: 0.0,
                targetValue: 0.0,
                stiffness: safeStiffness,
                damping: safeDamping,
                onSettled: HandlePartDone,
                onSuperseded: HandlePartDone);
        }

        if (canScale)
        {
            StartSpringChannel(
                scale!,
                scale!,
                ScaleTransform.ScaleXProperty,
                useCurrentState: reversingOut,
                fallbackStart: fromScaleX,
                fallbackVelocity: 0.0,
                targetValue: 1.0,
                stiffness: safeStiffness * 1.08,
                damping: safeDamping * 0.94,
                onSettled: HandlePartDone,
                onSuperseded: HandlePartDone);

            StartSpringChannel(
                scale!,
                scale!,
                ScaleTransform.ScaleYProperty,
                useCurrentState: reversingOut,
                fallbackStart: fromScaleY,
                fallbackVelocity: initialScaleYVelocity,
                targetValue: 1.0,
                stiffness: safeStiffness * 0.94,
                damping: safeDamping * 0.90,
                onSettled: HandlePartDone,
                onSuperseded: HandlePartDone);
        }

        StartExponentialChannel(
            container,
            container,
            UIElement.OpacityProperty,
            useCurrentState: reversingOut,
            fallbackStart: 0.0,
            targetValue: 1.0,
            speed: 40.0,
            onSettled: HandlePartDone,
            onSuperseded: HandlePartDone);
    }

    /// <summary>
    /// Springs a container into view using composited Opacity, TranslateY, and asymmetric jelly ScaleX/ScaleY.
    /// Delegates directly to <see cref="JellyPopIn"/> with stiffness and damping derived from duration and bounce amplitude.
    /// </summary>
    public static void SpringPopIn(
        UIElement container,
        TranslateTransform? translate,
        ScaleTransform? scale,
        double fromY = 28,
        double fromScale = 0.86,
        int durationMs = 360,
        double backAmplitude = 0.36,
        Action? onCompleted = null)
    {
        if (!EnsureUiThread(container, () => SpringPopIn(
                container,
                translate,
                scale,
                fromY,
                fromScale,
                durationMs,
                backAmplitude,
                onCompleted)))
        {
            return;
        }

        if (durationMs <= 0)
        {
            SnapPopInImmediate(container, translate, scale, onCompleted);
            return;
        }

        double fromScaleX = Math.Clamp(fromScale + 0.02, 0.70, 0.96);
        double fromScaleY = Math.Clamp(fromScale - 0.08, 0.65, 0.92);

        double clampedDuration = Math.Clamp(durationMs, 100.0, 900.0);
        double timeScale = 360.0 / clampedDuration;
        double stiffness = 390.0 * timeScale * timeScale;
        double clampedAmp = Math.Clamp(backAmplitude, 0.0, 0.8);
        double zeta = Math.Clamp(0.468 + (0.36 - clampedAmp) * 0.72, 0.28, 1.05);
        double damping = 2.0 * zeta * Math.Sqrt(stiffness);
        double initialScaleYVelocity = clampedAmp > 0.01
            ? 1.9 * Math.Clamp(clampedAmp / 0.36, 0.4, 1.4)
            : 0.0;

        JellyPopIn(
            container,
            translate,
            scale,
            fromY: fromY,
            fromScaleX: fromScaleX,
            fromScaleY: fromScaleY,
            stiffness: stiffness,
            damping: damping,
            initialScaleYVelocity: initialScaleYVelocity,
            onCompleted: onCompleted);
    }

    /// <summary>
    /// Retracts a container out of view at 120fps from its current animated state with crisp squash-out and fade.
    /// </summary>
    public static void SpringPopOut(
        UIElement container,
        TranslateTransform? translate,
        ScaleTransform? scale,
        double toY = 18,
        double toScale = 0.88,
        int durationMs = 150,
        Action? onCompleted = null)
    {
        if (!EnsureUiThread(container, () => SpringPopOut(
                container,
                translate,
                scale,
                toY,
                toScale,
                durationMs,
                onCompleted)))
        {
            return;
        }

        double toScaleX = Math.Max(0.05, toScale + 0.03);
        double toScaleY = Math.Max(0.05, toScale - 0.04);
        StartRetract(container, translate, scale, toY, toScaleX, toScaleY, durationMs, onCompleted);
    }

    /// <summary>
    /// Animates a liquid jelly pill capsule using a dual-edge spring solver keyed per host element.
    /// The leading edge snaps ahead while the trailing edge lags and catches up with volume-preserving vertical squash.
    /// </summary>
    public static void JellyCapsuleSlide(
        FrameworkElement host,
        RectangleGeometry capsuleGeometry,
        double targetLeft,
        double targetWidth,
        double trackHeight,
        bool animate,
        double leadStiffness = 460,
        double leadDamping = 21,
        double trailStiffness = 225,
        double trailDamping = 19)
    {
        if (capsuleGeometry is null || capsuleGeometry.IsFrozen || trackHeight <= 0 || double.IsNaN(targetLeft) || double.IsNaN(targetWidth))
        {
            return;
        }

        if (!EnsureUiThread(host, () => JellyCapsuleSlide(
                host,
                capsuleGeometry,
                targetLeft,
                targetWidth,
                trackHeight,
                animate,
                leadStiffness,
                leadDamping,
                trailStiffness,
                trailDamping)))
        {
            return;
        }

        double clampedTargetWidth = Math.Max(trackHeight * 0.5, targetWidth);
        double targetRight = targetLeft + clampedTargetWidth;
        var state = CapsuleStates.GetOrCreateValue(host);
        state.Geometry = capsuleGeometry;
        state.TrackHeight = trackHeight;
        state.TargetLeft = targetLeft;
        state.TargetRight = targetRight;
        state.TargetWidth = clampedTargetWidth;
        state.LeadStiffness = Math.Max(1.0, leadStiffness);
        state.LeadDamping = Math.Max(0.5, leadDamping);
        state.TrailStiffness = Math.Max(1.0, trailStiffness);
        state.TrailDamping = Math.Max(0.5, trailDamping);

        ClearLegacyGeometryClocks(capsuleGeometry);

        if (!animate || !state.Initialized)
        {
            state.Left = targetLeft;
            state.Right = targetRight;
            state.ScaleY = 1.0;
            state.VLeft = 0.0;
            state.VRight = 0.0;
            state.VScaleY = 0.0;
            state.Initialized = true;

            if (state.Active)
            {
                state.Active = false;
                ActiveCapsules.Remove(state);
                UnhookRenderingIfIdle();
            }

            capsuleGeometry.Rect = new Rect(state.Left, 0.0, Math.Max(trackHeight, targetWidth), trackHeight);
            double radius = trackHeight * 0.5;
            capsuleGeometry.RadiusX = radius;
            capsuleGeometry.RadiusY = radius;
            return;
        }

        if (!state.Active)
        {
            state.Active = true;
            ActiveCapsules.Add(state);
            EnsureRenderingHooked();
        }
    }

    /// <summary>
    /// Applies a real 120Hz underdamped squash-and-stretch impulse to a <see cref="ScaleTransform"/>.
    /// </summary>
    public static void JellyBounce(
        ScaleTransform scale,
        double squashX = 1.16,
        double squashY = 0.84,
        double stiffness = 520,
        double damping = 16)
    {
        if (!EnsureUiThread(scale, () => JellyBounce(scale, squashX, squashY, stiffness, damping)))
        {
            return;
        }

        if (scale.IsFrozen) return;

        var tokenBox = TransformGenerations.GetOrCreateValue(scale);
        tokenBox.Value++;

        double safeStiffness = Math.Max(1.0, stiffness);
        double safeDamping = Math.Max(0.5, damping);

        double existingVX = PeekActiveVelocity(scale, ScaleTransform.ScaleXProperty);
        double existingVY = PeekActiveVelocity(scale, ScaleTransform.ScaleYProperty);

        double initialVX = (1.0 - squashX) * 2.2 + existingVX * 0.2;
        double initialVY = (1.0 - squashY) * 3.2 + existingVY * 0.2;

        StartSpringChannel(
            scale,
            scale,
            ScaleTransform.ScaleXProperty,
            useCurrentState: false,
            fallbackStart: squashX,
            fallbackVelocity: initialVX,
            targetValue: 1.0,
            stiffness: safeStiffness,
            damping: safeDamping,
            onSettled: null,
            onSuperseded: null);

        StartSpringChannel(
            scale,
            scale,
            ScaleTransform.ScaleYProperty,
            useCurrentState: false,
            fallbackStart: squashY,
            fallbackVelocity: initialVY,
            targetValue: 1.0,
            stiffness: safeStiffness,
            damping: safeDamping,
            onSettled: null,
            onSuperseded: null);
    }

    /// <summary>
    /// Applies a crisp 120Hz squash-and-stretch micro-pop impulse via <see cref="JellyBounce"/>.
    /// </summary>
    public static void MicroPop(ScaleTransform scale, double peakScale = 1.16, int durationMs = 260)
    {
        if (!EnsureUiThread(scale, () => MicroPop(scale, peakScale, durationMs)))
        {
            return;
        }

        if (scale.IsFrozen) return;

        if (durationMs <= 0)
        {
            TransformGenerations.GetOrCreateValue(scale).Value++;
            CancelChannel(scale, scale, ScaleTransform.ScaleXProperty);
            CancelChannel(scale, scale, ScaleTransform.ScaleYProperty);
            scale.ScaleX = 1.0;
            scale.ScaleY = 1.0;
            return;
        }

        double squashY = Math.Clamp(2.0 - peakScale * 0.92, 0.78, 0.96);
        double timeScale = Math.Abs(durationMs - 260) < 1 ? 1.0 : Math.Clamp(260.0 / durationMs, 0.7, 1.45);
        JellyBounce(scale, peakScale, squashY, stiffness: 520.0 * timeScale * timeScale, damping: 16.0 * timeScale);
    }

    /// <summary>
    /// Reveals an element with a 120Hz jelly pop-in.
    /// </summary>
    public static void SpringReveal(
        UIElement element,
        TranslateTransform? translate,
        ScaleTransform? scale = null,
        double fromY = 12,
        int durationMs = 260)
    {
        if (!EnsureUiThread(element, () => SpringReveal(element, translate, scale, fromY, durationMs)))
        {
            return;
        }

        if (durationMs <= 0)
        {
            SnapPopInImmediate(element, translate, scale, null);
            return;
        }

        double timeScale = Math.Abs(durationMs - 260) < 1 ? 1.0 : Math.Clamp(260.0 / durationMs, 0.7, 1.5);
        JellyPopIn(
            element,
            translate,
            scale,
            fromY: fromY,
            fromScaleX: 0.90,
            fromScaleY: 0.84,
            stiffness: 460.0 * timeScale * timeScale,
            damping: 20.0 * timeScale,
            initialScaleYVelocity: 1.4 * timeScale);
    }

    /// <summary>
    /// Collapses an element smoothly from its current state at 120fps.
    /// </summary>
    public static void SpringCollapse(
        UIElement element,
        TranslateTransform? translate,
        ScaleTransform? scale = null,
        double toY = 8,
        int durationMs = 135,
        Action? onCompleted = null)
    {
        if (!EnsureUiThread(element, () => SpringCollapse(element, translate, scale, toY, durationMs, onCompleted)))
        {
            return;
        }

        StartRetract(element, translate, scale, toY, toScaleX: 0.95, toScaleY: 0.95, durationMs, onCompleted);
    }

    /// <summary>
    /// Slides tab or page content horizontally into place via a 120Hz spring while fading Opacity to 1.
    /// </summary>
    public static void SpringSlideContent(
        UIElement element,
        TranslateTransform translate,
        double fromX,
        int durationMs = 250)
    {
        if (!EnsureUiThread(element, () => SpringSlideContent(element, translate, fromX, durationMs)))
        {
            return;
        }

        var tokenBox = ElementGenerations.GetOrCreateValue(element);
        tokenBox.Value++;
        ClosingStates.GetOrCreateValue(element).Value = false;

        bool canTranslate = translate is not null && !translate.IsFrozen;
        if (canTranslate)
        {
            TransformGenerations.GetOrCreateValue(translate!).Value++;
        }

        if (durationMs <= 0)
        {
            CancelChannel(element, element, UIElement.OpacityProperty);
            element.Opacity = 1.0;
            if (canTranslate)
            {
                CancelChannel(translate!, translate!, TranslateTransform.XProperty);
                translate!.X = 0.0;
            }
            return;
        }

        double timeScale = Math.Abs(durationMs - 250) < 1 ? 1.0 : Math.Clamp(250.0 / durationMs, 0.7, 1.5);
        double opacitySpeed = 35.0 * timeScale;

        if (canTranslate)
        {
            StartSpringChannel(
                translate!,
                translate!,
                TranslateTransform.XProperty,
                useCurrentState: false,
                fallbackStart: fromX,
                fallbackVelocity: 0.0,
                targetValue: 0.0,
                stiffness: 420.0 * timeScale * timeScale,
                damping: 24.0 * timeScale,
                onSettled: null,
                onSuperseded: null);
        }

        StartExponentialChannel(
            element,
            element,
            UIElement.OpacityProperty,
            useCurrentState: false,
            fallbackStart: 0.0,
            targetValue: 1.0,
            speed: opacitySpeed,
            onSettled: null,
            onSuperseded: null);
    }

    /// <summary>
    /// Slides and resizes a pill indicator strictly via GPU-composited TranslateTransform.X and
    /// ScaleTransform.ScaleX (never animating FrameworkElement.Width).
    /// Expects ScaleTransform before TranslateTransform in the indicator's TransformGroup with left-anchored RenderTransformOrigin.
    /// </summary>
    public static void SpringSlideIndicator(
        FrameworkElement indicator,
        TranslateTransform translate,
        ScaleTransform scale,
        double targetX,
        double targetWidth,
        double baseWidth = 100.0,
        int durationMs = 280)
    {
        if (indicator is null || translate is null || scale is null) return;
        if (!EnsureUiThread(indicator, () => SpringSlideIndicator(
                indicator,
                translate,
                scale,
                targetX,
                targetWidth,
                baseWidth,
                durationMs)))
        {
            return;
        }

        if (baseWidth <= 0) baseWidth = 100.0;
        if (double.IsNaN(indicator.Width) || Math.Abs(indicator.Width - baseWidth) > 0.01)
        {
            indicator.Width = baseWidth;
        }

        if (indicator.RenderTransformOrigin.X != 0)
        {
            indicator.RenderTransformOrigin = new System.Windows.Point(0, 0.5);
        }

        ElementGenerations.GetOrCreateValue(indicator).Value++;
        ClosingStates.GetOrCreateValue(indicator).Value = false;

        double targetScaleX = Math.Max(0.0, targetWidth / baseWidth);

        if (durationMs <= 0)
        {
            if (!translate.IsFrozen)
            {
                TransformGenerations.GetOrCreateValue(translate).Value++;
                CancelChannel(translate, translate, TranslateTransform.XProperty);
                translate.X = targetX;
            }
            if (!scale.IsFrozen)
            {
                TransformGenerations.GetOrCreateValue(scale).Value++;
                CancelChannel(scale, scale, ScaleTransform.ScaleXProperty);
                scale.ScaleX = targetScaleX;
            }
            return;
        }

        double timeScale = Math.Abs(durationMs - 280) < 1 ? 1.0 : Math.Clamp(280.0 / durationMs, 0.7, 1.5);
        double stiffness = 440.0 * timeScale * timeScale;
        double damping = 23.0 * timeScale;

        if (!translate.IsFrozen)
        {
            TransformGenerations.GetOrCreateValue(translate).Value++;
            StartSpringChannel(
                translate,
                translate,
                TranslateTransform.XProperty,
                useCurrentState: true,
                fallbackStart: targetX,
                fallbackVelocity: 0.0,
                targetValue: targetX,
                stiffness: stiffness,
                damping: damping,
                onSettled: null,
                onSuperseded: null);
        }

        if (!scale.IsFrozen)
        {
            TransformGenerations.GetOrCreateValue(scale).Value++;
            StartSpringChannel(
                scale,
                scale,
                ScaleTransform.ScaleXProperty,
                useCurrentState: true,
                fallbackStart: targetScaleX,
                fallbackVelocity: 0.0,
                targetValue: targetScaleX,
                stiffness: stiffness,
                damping: damping,
                onSettled: null,
                onSuperseded: null);
        }
    }

    /// <summary>
    /// Performs a single smooth rotation impulse on a RotateTransform.
    /// </summary>
    public static void SpinOnce(RotateTransform rotate, double angle = 360, int durationMs = 520)
    {
        if (!EnsureUiThread(rotate, () => SpinOnce(rotate, angle, durationMs)))
        {
            return;
        }

        if (rotate.IsFrozen) return;

        var tokenBox = TransformGenerations.GetOrCreateValue(rotate);
        int token = ++tokenBox.Value;
        double settledAngle = Math.Abs(angle % 360.0) < 0.001 ? 0.0 : angle;

        if (durationMs <= 0)
        {
            rotate.BeginAnimation(RotateTransform.AngleProperty, null);
            rotate.Angle = settledAngle;
            return;
        }

        var anim = new DoubleAnimation
        {
            From = 0.0,
            To = angle,
            Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
            EasingFunction = SpinBackEase,
            FillBehavior = FillBehavior.HoldEnd
        };
        Timeline.SetDesiredFrameRate(anim, TargetFrameRate);

        var completedOnce = false;
        anim.Completed += (_, _) =>
        {
            if (completedOnce) return;
            completedOnce = true;
            if (tokenBox.Value != token) return;
            rotate.BeginAnimation(RotateTransform.AngleProperty, null);
            rotate.Angle = settledAngle;
        };

        rotate.BeginAnimation(RotateTransform.AngleProperty, anim);
    }

    /// <summary>
    /// Applies a top-anchored 120Hz jelly pop-in to ContextMenu or Popup root elements.
    /// </summary>
    public static void FadeAndScaleMenu(FrameworkElement menuRoot)
    {
        if (!EnsureUiThread(menuRoot, () => FadeAndScaleMenu(menuRoot)))
        {
            return;
        }

        menuRoot.RenderTransformOrigin = new System.Windows.Point(0.5, 0.0);

        ScaleTransform? scale = null;
        TranslateTransform? translate = null;
        if (menuRoot.RenderTransform is TransformGroup existingGroup && !existingGroup.IsFrozen)
        {
            foreach (var child in existingGroup.Children)
            {
                if (child is ScaleTransform s && !s.IsFrozen && scale is null) scale = s;
                else if (child is TranslateTransform t && !t.IsFrozen && translate is null) translate = t;
            }
        }

        if (scale is null || translate is null)
        {
            scale = new ScaleTransform(1.0, 1.0);
            translate = new TranslateTransform(0.0, 0.0);
            menuRoot.RenderTransform = new TransformGroup
            {
                Children = { scale, translate }
            };
        }

        ClosingStates.GetOrCreateValue(menuRoot).Value = false;

        JellyPopIn(
            menuRoot,
            translate,
            scale,
            fromY: -8,
            fromScaleX: 0.88,
            fromScaleY: 0.78,
            stiffness: 480,
            damping: 20,
            initialScaleYVelocity: 1.6);
    }

    /// <summary>
    /// Computes a frame-rate independent exponential smoothing step.
    /// </summary>
    public static double ComputeDampedStep(double current, double target, double dtSeconds, double speed = 12.0)
    {
        double clampedDt = Math.Clamp(dtSeconds, 0.001, 0.05);
        return current + (target - current) * (1.0 - Math.Exp(-speed * clampedDt));
    }

    private static void StartRetract(
        UIElement container,
        TranslateTransform? translate,
        ScaleTransform? scale,
        double toY,
        double toScaleX,
        double toScaleY,
        int durationMs,
        Action? onCompleted)
    {
        var tokenBox = ElementGenerations.GetOrCreateValue(container);
        int token = ++tokenBox.Value;

        var closingBox = ClosingStates.GetOrCreateValue(container);
        closingBox.Value = true;

        bool canTranslate = translate is not null && !translate.IsFrozen;
        bool canScale = scale is not null && !scale.IsFrozen;

        if (canTranslate)
        {
            TransformGenerations.GetOrCreateValue(translate!).Value++;
        }

        if (canScale)
        {
            TransformGenerations.GetOrCreateValue(scale!).Value++;
        }

        if (durationMs <= 0)
        {
            CancelChannel(container, container, UIElement.OpacityProperty);
            container.Opacity = 0.0;

            if (canTranslate)
            {
                CancelChannel(translate!, translate!, TranslateTransform.YProperty);
                translate!.Y = toY;
            }

            if (canScale)
            {
                CancelChannel(scale!, scale!, ScaleTransform.ScaleXProperty);
                CancelChannel(scale!, scale!, ScaleTransform.ScaleYProperty);
                scale!.ScaleX = toScaleX;
                scale!.ScaleY = toScaleY;
            }

            closingBox.Value = false;
            onCompleted?.Invoke();
            return;
        }

        int pending = 1 + (canTranslate ? 1 : 0) + (canScale ? 2 : 0);
        double durationSeconds = durationMs / 1000.0;

        bool IsCurrent() => tokenBox.Value == token;
        void HandlePartSettled()
        {
            if (!IsCurrent()) return;
            if (--pending == 0)
            {
                closingBox.Value = false;
                onCompleted?.Invoke();
            }
        }

        void HandlePartSuperseded()
        {
            if (!IsCurrent()) return;
            if (--pending == 0)
            {
                closingBox.Value = false;
                onCompleted?.Invoke();
            }
        }

        if (canTranslate)
        {
            StartTimedEaseOutChannel(
                translate!,
                translate!,
                TranslateTransform.YProperty,
                targetValue: toY,
                durationSeconds: durationSeconds,
                onSettled: HandlePartSettled,
                onSuperseded: HandlePartSuperseded);
        }

        if (canScale)
        {
            StartTimedEaseOutChannel(
                scale!,
                scale!,
                ScaleTransform.ScaleXProperty,
                targetValue: toScaleX,
                durationSeconds: durationSeconds,
                onSettled: HandlePartSettled,
                onSuperseded: HandlePartSuperseded);

            StartTimedEaseOutChannel(
                scale!,
                scale!,
                ScaleTransform.ScaleYProperty,
                targetValue: toScaleY,
                durationSeconds: durationSeconds,
                onSettled: HandlePartSettled,
                onSuperseded: HandlePartSuperseded);
        }

        StartTimedEaseOutChannel(
            container,
            container,
            UIElement.OpacityProperty,
            targetValue: 0.0,
            durationSeconds: durationSeconds,
            onSettled: HandlePartSettled,
            onSuperseded: HandlePartSuperseded);
    }

    private static void SnapPopInImmediate(
        UIElement container,
        TranslateTransform? translate,
        ScaleTransform? scale,
        Action? onCompleted)
    {
        var tokenBox = ElementGenerations.GetOrCreateValue(container);
        tokenBox.Value++;
        ClosingStates.GetOrCreateValue(container).Value = false;

        CancelChannel(container, container, UIElement.OpacityProperty);
        container.Opacity = 1.0;

        if (translate is not null && !translate.IsFrozen)
        {
            TransformGenerations.GetOrCreateValue(translate).Value++;
            CancelChannel(translate, translate, TranslateTransform.YProperty);
            translate.Y = 0.0;
        }

        if (scale is not null && !scale.IsFrozen)
        {
            TransformGenerations.GetOrCreateValue(scale).Value++;
            CancelChannel(scale, scale, ScaleTransform.ScaleXProperty);
            CancelChannel(scale, scale, ScaleTransform.ScaleYProperty);
            scale.ScaleX = 1.0;
            scale.ScaleY = 1.0;
        }

        onCompleted?.Invoke();
    }

    private static void StartSpringChannel(
        IAnimatable animatable,
        DependencyObject target,
        DependencyProperty property,
        bool useCurrentState,
        double fallbackStart,
        double fallbackVelocity,
        double targetValue,
        double stiffness,
        double damping,
        Action? onSettled,
        Action? onSuperseded)
    {
        if (target is Freezable { IsFrozen: true })
        {
            onSettled?.Invoke();
            return;
        }

        var (currentValue, currentVelocity, existing) = DetachAndReadState(animatable, target, property);
        double startValue = useCurrentState ? currentValue : fallbackStart;
        double startVelocity = useCurrentState ? currentVelocity : fallbackVelocity;

        if (Math.Abs(startValue - targetValue) < PositionSettleTolerance && Math.Abs(startVelocity) < VelocitySettleTolerance)
        {
            if (existing is not null)
            {
                ActiveChannels.Remove((target, property));
                UnhookRenderingIfIdle();
                existing.OnSuperseded?.Invoke();
            }
            WritePropertyValue(target, property, targetValue);
            onSettled?.Invoke();
            return;
        }

        double written = WritePropertyValue(target, property, startValue);
        var channel = new ChannelAnimation
        {
            Target = target,
            Property = property,
            Mode = ChannelMode.Spring,
            Value = written,
            Velocity = startVelocity,
            StartValue = written,
            TargetValue = targetValue,
            LastWrittenValue = written,
            Stiffness = stiffness,
            Damping = damping,
            OnSettled = onSettled,
            OnSuperseded = onSuperseded
        };

        RegisterChannel(channel, existing);
    }

    private static void StartExponentialChannel(
        IAnimatable animatable,
        DependencyObject target,
        DependencyProperty property,
        bool useCurrentState,
        double fallbackStart,
        double targetValue,
        double speed,
        Action? onSettled,
        Action? onSuperseded)
    {
        if (target is Freezable { IsFrozen: true })
        {
            onSettled?.Invoke();
            return;
        }

        var (currentValue, _, existing) = DetachAndReadState(animatable, target, property);
        double startValue = useCurrentState ? currentValue : fallbackStart;

        if (Math.Abs(startValue - targetValue) < PositionSettleTolerance)
        {
            if (existing is not null)
            {
                ActiveChannels.Remove((target, property));
                UnhookRenderingIfIdle();
                existing.OnSuperseded?.Invoke();
            }
            WritePropertyValue(target, property, targetValue);
            onSettled?.Invoke();
            return;
        }

        double written = WritePropertyValue(target, property, startValue);
        var channel = new ChannelAnimation
        {
            Target = target,
            Property = property,
            Mode = ChannelMode.Exponential,
            Value = written,
            Velocity = 0.0,
            StartValue = written,
            TargetValue = targetValue,
            LastWrittenValue = written,
            Speed = speed,
            OnSettled = onSettled,
            OnSuperseded = onSuperseded
        };

        RegisterChannel(channel, existing);
    }

    private static void StartTimedEaseOutChannel(
        IAnimatable animatable,
        DependencyObject target,
        DependencyProperty property,
        double targetValue,
        double durationSeconds,
        Action? onSettled,
        Action? onSuperseded)
    {
        if (target is Freezable { IsFrozen: true })
        {
            onSettled?.Invoke();
            return;
        }

        var (currentValue, _, existing) = DetachAndReadState(animatable, target, property);
        if (Math.Abs(currentValue - targetValue) < PositionSettleTolerance || durationSeconds <= 0.0)
        {
            if (existing is not null)
            {
                ActiveChannels.Remove((target, property));
                UnhookRenderingIfIdle();
                existing.OnSuperseded?.Invoke();
            }
            WritePropertyValue(target, property, targetValue);
            onSettled?.Invoke();
            return;
        }

        double written = WritePropertyValue(target, property, currentValue);
        var channel = new ChannelAnimation
        {
            Target = target,
            Property = property,
            Mode = ChannelMode.TimedEaseOut,
            Value = written,
            Velocity = 0.0,
            StartValue = written,
            TargetValue = targetValue,
            LastWrittenValue = written,
            Elapsed = 0.0,
            Duration = durationSeconds,
            OnSettled = onSettled,
            OnSuperseded = onSuperseded
        };

        RegisterChannel(channel, existing);
    }

    private static (double CurrentValue, double CurrentVelocity, ChannelAnimation? Existing) DetachAndReadState(
        IAnimatable animatable,
        DependencyObject target,
        DependencyProperty property)
    {
        double currentDpValue = (double)target.GetValue(property);
        ChannelAnimation? existing = ActiveChannels.TryGetValue((target, property), out var found) ? found : null;
        bool existingMatchesDp = existing is not null && Math.Abs(currentDpValue - existing.LastWrittenValue) <= ExternalMutationTolerance;
        double velocity = existingMatchesDp ? existing!.Velocity : 0.0;

        animatable.BeginAnimation(property, null);
        return (currentDpValue, velocity, existing);
    }

    private static double PeekActiveVelocity(DependencyObject target, DependencyProperty property)
    {
        if (!ActiveChannels.TryGetValue((target, property), out var existing))
        {
            return 0.0;
        }

        double currentDpValue = (double)target.GetValue(property);
        return Math.Abs(currentDpValue - existing.LastWrittenValue) <= ExternalMutationTolerance
            ? existing.Velocity
            : 0.0;
    }

    private static void RegisterChannel(ChannelAnimation channel, ChannelAnimation? superseded)
    {
        var key = (channel.Target, channel.Property);
        ActiveChannels[key] = channel;
        superseded?.OnSuperseded?.Invoke();
        EnsureRenderingHooked();
    }

    private static void CancelChannel(IAnimatable animatable, DependencyObject target, DependencyProperty property)
    {
        animatable.BeginAnimation(property, null);
        var key = (target, property);
        if (ActiveChannels.Remove(key, out var existing))
        {
            existing.OnSuperseded?.Invoke();
            UnhookRenderingIfIdle();
        }
    }

    private static double WritePropertyValue(DependencyObject target, DependencyProperty property, double value)
    {
        double clamped = value;
        if (ReferenceEquals(property, UIElement.OpacityProperty))
        {
            clamped = Math.Clamp(value, 0.0, 1.0);
        }
        else if (ReferenceEquals(property, ScaleTransform.ScaleXProperty) || ReferenceEquals(property, ScaleTransform.ScaleYProperty))
        {
            clamped = Math.Max(0.01, value);
        }

        target.SetValue(property, clamped);
        return clamped;
    }

    private static void ClearLegacyGeometryClocks(RectangleGeometry geometry)
    {
        geometry.BeginAnimation(RectangleGeometry.RectProperty, null);
        geometry.BeginAnimation(RectangleGeometry.RadiusXProperty, null);
        geometry.BeginAnimation(RectangleGeometry.RadiusYProperty, null);
    }

    private static void EnsureRenderingHooked()
    {
        if (_isRenderingHooked) return;
        _isRenderingHooked = true;
        _lastTickTimestamp = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnRendering;
    }

    private static void UnhookRenderingIfIdle()
    {
        if (_isRenderingHooked && ActiveChannels.Count == 0 && ActiveCapsules.Count == 0)
        {
            _isRenderingHooked = false;
            CompositionTarget.Rendering -= OnRendering;
        }
    }

    private static void OnRendering(object? sender, EventArgs e)
    {
        if (ActiveChannels.Count == 0 && ActiveCapsules.Count == 0)
        {
            UnhookRenderingIfIdle();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dt = (double)(now - _lastTickTimestamp) / Stopwatch.Frequency;
        _lastTickTimestamp = now;
        if (dt <= 0.0) return;
        if (dt > MaxDeltaTime) dt = MaxDeltaTime;

        ChannelScratch.Clear();
        CapsuleScratch.Clear();

        try
        {
            foreach (var channel in ActiveChannels.Values)
            {
                ChannelScratch.Add(channel);
            }

            for (int i = 0; i < ActiveCapsules.Count; i++)
            {
                CapsuleScratch.Add(ActiveCapsules[i]);
            }

            StepChannels(dt);
            StepCapsules(dt);
        }
        finally
        {
            ChannelScratch.Clear();
            CapsuleScratch.Clear();
            UnhookRenderingIfIdle();
        }
    }

    private static void StepChannels(double dt)
    {
        for (int i = 0; i < ChannelScratch.Count; i++)
        {
            var ch = ChannelScratch[i];
            var key = (ch.Target, ch.Property);

            if (!ActiveChannels.TryGetValue(key, out var active) || !ReferenceEquals(active, ch))
            {
                continue;
            }

            if (ch.Target is Freezable { IsFrozen: true })
            {
                ActiveChannels.Remove(key);
                continue;
            }

            double actualValue = (double)ch.Target.GetValue(ch.Property);
            if (Math.Abs(actualValue - ch.LastWrittenValue) > ExternalMutationTolerance)
            {
                // External code mutated this property directly (e.g. layout snap / immediate reset).
                ActiveChannels.Remove(key);
                continue;
            }

            switch (ch.Mode)
            {
                case ChannelMode.Spring:
                {
                    double remaining = dt;
                    while (remaining > 1e-7)
                    {
                        double step = remaining > MaxSubStep ? MaxSubStep : remaining;
                        double force = ch.Stiffness * (ch.TargetValue - ch.Value) - ch.Damping * ch.Velocity;
                        ch.Velocity += force * step;
                        ch.Value += ch.Velocity * step;
                        remaining -= step;
                    }

                    if (Math.Abs(ch.Value - ch.TargetValue) < PositionSettleTolerance
                        && Math.Abs(ch.Velocity) < VelocitySettleTolerance)
                    {
                        ch.Value = ch.TargetValue;
                        ch.Velocity = 0.0;
                        ch.IsSettled = true;
                    }
                    break;
                }

                case ChannelMode.Exponential:
                {
                    double remaining = dt;
                    while (remaining > 1e-7)
                    {
                        double step = remaining > MaxSubStep ? MaxSubStep : remaining;
                        double prev = ch.Value;
                        ch.Value = ch.Value + (ch.TargetValue - ch.Value) * (1.0 - Math.Exp(-ch.Speed * step));
                        ch.Velocity = (ch.Value - prev) / step;
                        remaining -= step;
                    }

                    if (Math.Abs(ch.Value - ch.TargetValue) < PositionSettleTolerance
                        && Math.Abs(ch.Velocity) < VelocitySettleTolerance)
                    {
                        ch.Value = ch.TargetValue;
                        ch.Velocity = 0.0;
                        ch.IsSettled = true;
                    }
                    break;
                }

                case ChannelMode.TimedEaseOut:
                {
                    double prev = ch.Value;
                    ch.Elapsed += dt;
                    double progress = ch.Duration > 0.0 ? Math.Clamp(ch.Elapsed / ch.Duration, 0.0, 1.0) : 1.0;
                    double inv = 1.0 - progress;
                    double eased = 1.0 - inv * inv * inv;
                    ch.Value = ch.StartValue + (ch.TargetValue - ch.StartValue) * eased;
                    ch.Velocity = dt > 1e-6 ? (ch.Value - prev) / dt : 0.0;

                    if (progress >= 1.0)
                    {
                        ch.Value = ch.TargetValue;
                        ch.Velocity = 0.0;
                        ch.IsSettled = true;
                    }
                    break;
                }
            }

            double written = WritePropertyValue(ch.Target, ch.Property, ch.Value);
            ch.LastWrittenValue = written;

            if (ch.IsSettled)
            {
                ActiveChannels.Remove(key);
                ch.OnSettled?.Invoke();
            }
        }
    }

    private static void StepCapsules(double dt)
    {
        for (int i = 0; i < CapsuleScratch.Count; i++)
        {
            var cap = CapsuleScratch[i];
            if (!cap.Active) continue;

            var geometry = cap.Geometry;
            if (geometry is null || geometry.IsFrozen || cap.TrackHeight <= 0)
            {
                cap.Active = false;
                ActiveCapsules.Remove(cap);
                continue;
            }

            double remaining = dt;
            while (remaining > 1e-7)
            {
                double step = remaining > MaxSubStep ? MaxSubStep : remaining;
                double currentCenter = (cap.Left + cap.Right) * 0.5;
                double targetCenter = (cap.TargetLeft + cap.TargetRight) * 0.5;
                double deltaCenter = targetCenter - currentCenter;

                double leftK;
                double leftC;
                double rightK;
                double rightC;
                if (deltaCenter > 0.05)
                {
                    rightK = cap.LeadStiffness;
                    rightC = cap.LeadDamping;
                    leftK = cap.TrailStiffness;
                    leftC = cap.TrailDamping;
                }
                else if (deltaCenter < -0.05)
                {
                    leftK = cap.LeadStiffness;
                    leftC = cap.LeadDamping;
                    rightK = cap.TrailStiffness;
                    rightC = cap.TrailDamping;
                }
                else
                {
                    leftK = rightK = cap.LeadStiffness;
                    leftC = rightC = cap.LeadDamping;
                }

                double forceLeft = leftK * (cap.TargetLeft - cap.Left) - leftC * cap.VLeft;
                cap.VLeft += forceLeft * step;
                cap.Left += cap.VLeft * step;

                double forceRight = rightK * (cap.TargetRight - cap.Right) - rightC * cap.VRight;
                cap.VRight += forceRight * step;
                cap.Right += cap.VRight * step;

                double stepWidth = Math.Max(cap.TrackHeight * 0.5, cap.Right - cap.Left);
                double stretch = (stepWidth - cap.TargetWidth) / Math.Max(32.0, cap.TargetWidth);
                double targetScaleY = Math.Clamp(1.0 - stretch * 0.25, 0.80, 1.15);

                double forceScaleY = 380.0 * (targetScaleY - cap.ScaleY) - 17.0 * cap.VScaleY;
                cap.VScaleY += forceScaleY * step;
                cap.ScaleY += cap.VScaleY * step;

                remaining -= step;
            }

            bool leftSettled = Math.Abs(cap.Left - cap.TargetLeft) < PositionSettleTolerance
                && Math.Abs(cap.VLeft) < VelocitySettleTolerance;
            bool rightSettled = Math.Abs(cap.Right - cap.TargetRight) < PositionSettleTolerance
                && Math.Abs(cap.VRight) < VelocitySettleTolerance;
            bool scaleSettled = Math.Abs(cap.ScaleY - 1.0) < PositionSettleTolerance
                && Math.Abs(cap.VScaleY) < VelocitySettleTolerance;

            if (leftSettled && rightSettled && scaleSettled)
            {
                cap.Left = cap.TargetLeft;
                cap.Right = cap.TargetRight;
                cap.ScaleY = 1.0;
                cap.VLeft = 0.0;
                cap.VRight = 0.0;
                cap.VScaleY = 0.0;
                cap.Active = false;
                ActiveCapsules.Remove(cap);

                geometry.Rect = new Rect(cap.Left, 0.0, Math.Max(cap.TrackHeight, cap.TargetWidth), cap.TrackHeight);
                double settledRadius = cap.TrackHeight * 0.5;
                geometry.RadiusX = settledRadius;
                geometry.RadiusY = settledRadius;
            }
            else
            {
                double currentWidth = Math.Max(cap.TrackHeight * 0.5, cap.Right - cap.Left);
                double drawnH = Math.Max(1.0, cap.TrackHeight * cap.ScaleY);
                double top = (cap.TrackHeight - drawnH) * 0.5;
                geometry.Rect = new Rect(cap.Left, top, Math.Max(drawnH, currentWidth), drawnH);
                double radius = drawnH * 0.5;
                geometry.RadiusX = radius;
                geometry.RadiusY = radius;
            }
        }
    }

    private static bool EnsureUiThread(DispatcherObject? target, Action action)
    {
        if (target is null) return false;
        var dispatcher = target.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return false;
        }

        if (dispatcher.CheckAccess())
        {
            return true;
        }

        dispatcher.BeginInvoke(action);
        return false;
    }

    private static BackEase CreateFrozenBackOut(double amplitude)
    {
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = amplitude };
        ease.Freeze();
        return ease;
    }
}
