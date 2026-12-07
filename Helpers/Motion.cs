using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AmberolWpf.Helpers
{
    /// <summary>
    /// Central motion system defining standard durations, frozen easings, and reusable animation helpers.
    /// Respects SystemParameters.ClientAreaAnimation.
    /// </summary>
    public static class Motion
    {
        public static readonly CubicEase EaseOut;
        public static readonly CubicEase EaseIn;
        public static readonly CubicEase EaseInOut;

        static Motion()
        {
            EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
            EaseOut.Freeze();

            EaseIn = new CubicEase { EasingMode = EasingMode.EaseIn };
            EaseIn.Freeze();

            EaseInOut = new CubicEase { EasingMode = EasingMode.EaseInOut };
            EaseInOut.Freeze();
        }

        public static bool IsReducedMotion => !SystemParameters.ClientAreaAnimation;

        public static TimeSpan Duration(double milliseconds) =>
            IsReducedMotion ? TimeSpan.Zero : TimeSpan.FromMilliseconds(milliseconds);

        public static TimeSpan EnterDuration => Duration(300);
        public static TimeSpan ExitDuration => Duration(220);
        public static TimeSpan QuickDuration => Duration(120);
        public static TimeSpan PopupEnterDuration => Duration(140);
        public static TimeSpan PopupExitDuration => Duration(100);
        public static TimeSpan DialogEnterDuration => Duration(200);
        public static TimeSpan DialogExitDuration => Duration(150);
        public static TimeSpan ColorDuration => Duration(500);
        public static TimeSpan ScrollDuration => Duration(200);

        public static void AnimateOpacity(UIElement target, double to, TimeSpan duration, IEasingFunction? easing = null, Action? onCompleted = null)
        {
            if (duration == TimeSpan.Zero)
            {
                target.BeginAnimation(UIElement.OpacityProperty, null);
                target.Opacity = to;
                onCompleted?.Invoke();
                return;
            }

            var anim = new DoubleAnimation(to, duration) { EasingFunction = easing ?? EaseOut };
            if (onCompleted != null)
            {
                anim.Completed += (s, e) => onCompleted();
            }
            target.BeginAnimation(UIElement.OpacityProperty, anim);
        }

        public static void AnimateColor(SolidColorBrush target, Color to, TimeSpan duration)
        {
            if (target.IsFrozen) return;
            if (duration == TimeSpan.Zero)
            {
                target.BeginAnimation(SolidColorBrush.ColorProperty, null);
                target.Color = to;
                return;
            }

            var anim = new ColorAnimation(to, duration) { EasingFunction = EaseInOut };
            target.BeginAnimation(SolidColorBrush.ColorProperty, anim);
        }

        public static void AnimateColor(GradientStop target, Color to, TimeSpan duration)
        {
            if (target.IsFrozen) return;
            if (duration == TimeSpan.Zero)
            {
                target.BeginAnimation(GradientStop.ColorProperty, null);
                target.Color = to;
                return;
            }

            var anim = new ColorAnimation(to, duration) { EasingFunction = EaseInOut };
            target.BeginAnimation(GradientStop.ColorProperty, anim);
        }

        // ==================== ATTACHED: POPUP OPEN ANIMATION ====================
        public static readonly DependencyProperty PopupMotionProperty =
            DependencyProperty.RegisterAttached("PopupMotion", typeof(bool), typeof(Motion),
                new PropertyMetadata(false, OnPopupMotionChanged));

        public static bool GetPopupMotion(DependencyObject obj) => (bool)obj.GetValue(PopupMotionProperty);
        public static void SetPopupMotion(DependencyObject obj, bool value) => obj.SetValue(PopupMotionProperty, value);

        private static void OnPopupMotionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if ((bool)e.NewValue)
            {
                if (d is Popup popup)
                {
                    popup.Opened += (s, ev) => PlayPopupEnter(popup.Child);
                }
                else if (d is ContextMenu menu)
                {
                    menu.Opened += (s, ev) => PlayPopupEnter(menu);
                }
                else if (d is ToolTip tip)
                {
                    tip.Opened += (s, ev) => PlayPopupEnter(tip);
                }
            }
        }

        private static void PlayPopupEnter(UIElement? element)
        {
            if (element == null) return;
            var dur = PopupEnterDuration;
            if (dur == TimeSpan.Zero)
            {
                element.Opacity = 1.0;
                return;
            }

            if (element.RenderTransform is not ScaleTransform scale)
            {
                scale = new ScaleTransform(1.0, 1.0);
                element.RenderTransformOrigin = new Point(0.5, 0.25);
                element.RenderTransform = scale;
            }

            element.Opacity = 0.0;
            scale.ScaleX = 0.96;
            scale.ScaleY = 0.96;

            element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = EaseOut });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1.0, dur) { EasingFunction = EaseOut });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1.0, dur) { EasingFunction = EaseOut });
        }

        // ==================== ATTACHED: SMOOTH WHEEL SCROLLING ====================
        public static readonly DependencyProperty SmoothScrollProperty =
            DependencyProperty.RegisterAttached("SmoothScroll", typeof(bool), typeof(Motion),
                new PropertyMetadata(false, OnSmoothScrollChanged));

        public static bool GetSmoothScroll(DependencyObject obj) => (bool)obj.GetValue(SmoothScrollProperty);
        public static void SetSmoothScroll(DependencyObject obj, bool value) => obj.SetValue(SmoothScrollProperty, value);

        private static readonly ConditionalWeakTable<ScrollViewer, SmoothScrollState> ScrollStates = new();

        private sealed class SmoothScrollState
        {
            public double TargetOffset;
            public bool Initialized;
        }

        private static void OnSmoothScrollChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is UIElement element && (bool)e.NewValue)
            {
                element.PreviewMouseWheel += Element_PreviewMouseWheel;
            }
            else if (d is UIElement el)
            {
                el.PreviewMouseWheel -= Element_PreviewMouseWheel;
            }
        }

        private static void Element_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (sender is not DependencyObject dep) return;
            var sv = dep as ScrollViewer ?? FindVisualChild<ScrollViewer>(dep);
            if (sv == null || sv.ScrollableHeight <= 0) return;

            var dur = ScrollDuration;
            if (dur == TimeSpan.Zero) return; // Let default instant scroll run

            var state = ScrollStates.GetOrCreateValue(sv);
            if (!state.Initialized || Math.Abs(sv.VerticalOffset - state.TargetOffset) > 120)
            {
                state.TargetOffset = sv.VerticalOffset;
                state.Initialized = true;
            }

            double delta = -e.Delta * 0.65;
            state.TargetOffset = Math.Clamp(state.TargetOffset + delta, 0.0, sv.ScrollableHeight);

            var anim = new DoubleAnimation(sv.VerticalOffset, state.TargetOffset, dur)
            {
                EasingFunction = EaseOut
            };
            sv.BeginAnimation(ScrollViewerBehavior.VerticalOffsetProperty, anim);
            e.Handled = true;
        }

        private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T match) return match;
                var nested = FindVisualChild<T>(child);
                if (nested != null) return nested;
            }
            return null;
        }
    }
}
