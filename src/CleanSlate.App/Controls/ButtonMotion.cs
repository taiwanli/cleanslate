using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace CleanSlate.App.Controls;

/// <summary>
/// Adds pointer-origin ripple and press feedback to templated buttons.
/// All animated properties are opacity and render transforms only.
/// </summary>
public static class ButtonMotion
{
    private static readonly ConditionalWeakTable<ButtonBase, MotionState> States = new();

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(ButtonMotion),
        new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ButtonBase button)
        {
            return;
        }

        if (e.NewValue is true)
        {
            if (States.TryGetValue(button, out _))
            {
                return;
            }

            var state = new MotionState(button);
            States.Add(button, state);
            state.Attach();
        }
        else if (States.TryGetValue(button, out var state))
        {
            state.Detach();
            States.Remove(button);
        }
    }

    private sealed class MotionState
    {
        private readonly ButtonBase _button;
        private ScaleTransform? _scale;
        private bool _pressed;

        public MotionState(ButtonBase button)
        {
            _button = button;
        }

        public void Attach()
        {
            _button.PreviewMouseLeftButtonDown += OnMouseDown;
            _button.PreviewMouseLeftButtonUp += OnMouseUp;
            _button.LostMouseCapture += OnLostMouseCapture;
            _button.PreviewKeyDown += OnKeyDown;
            _button.PreviewKeyUp += OnKeyUp;
            _button.IsEnabledChanged += OnIsEnabledChanged;
        }

        public void Detach()
        {
            _button.PreviewMouseLeftButtonDown -= OnMouseDown;
            _button.PreviewMouseLeftButtonUp -= OnMouseUp;
            _button.LostMouseCapture -= OnLostMouseCapture;
            _button.PreviewKeyDown -= OnKeyDown;
            _button.PreviewKeyUp -= OnKeyUp;
            _button.IsEnabledChanged -= OnIsEnabledChanged;
        }

        private void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (!_button.IsEnabled || e.ChangedButton != MouseButton.Left)
            {
                return;
            }

            StartPress();
            if (_button.Template?.FindName("PART_RippleCanvas", _button) is Canvas canvas)
            {
                ShowRipple(e.GetPosition(canvas));
            }
        }

        private void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            Release();
        }

        private void OnLostMouseCapture(object sender, MouseEventArgs e)
        {
            Release();
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.IsRepeat || !_button.IsEnabled)
            {
                return;
            }

            if (e.Key == Key.Space)
            {
                StartPress();
                ShowRipple(null);
            }
            else if (e.Key == Key.Enter)
            {
                StartPress();
            }
        }

        private void OnKeyUp(object sender, KeyEventArgs e)
        {
            if (e.Key is Key.Space or Key.Enter)
            {
                Release();
            }
        }

        private void OnIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is false)
            {
                _pressed = false;
                if (_scale is not null)
                {
                    _scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    _scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    _scale.ScaleX = 1.0;
                    _scale.ScaleY = 1.0;
                }
            }
        }

        private void StartPress()
        {
            if (!SystemParameters.ClientAreaAnimation || _pressed)
            {
                return;
            }

            var scale = EnsureScale();
            if (scale is null)
            {
                return;
            }

            _pressed = true;
            AnimateScale(scale, 0.98, 90);
        }

        private void Release()
        {
            if (!_pressed)
            {
                return;
            }

            _pressed = false;
            if (!SystemParameters.ClientAreaAnimation || _scale is null)
            {
                if (_scale is not null)
                {
                    _scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    _scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    _scale.ScaleX = 1.0;
                    _scale.ScaleY = 1.0;
                }

                return;
            }

            AnimateScale(_scale, 1.0, 140);
        }

        private ScaleTransform? EnsureScale()
        {
            if (_scale is not null)
            {
                return _scale;
            }

            if (_button.RenderTransform is ScaleTransform existing && !existing.IsFrozen)
            {
                _scale = existing;
                return _scale;
            }

            if (_button.RenderTransform is null || _button.RenderTransform.Value.IsIdentity)
            {
                _button.RenderTransformOrigin = new Point(0.5, 0.5);
                _scale = new ScaleTransform(1.0, 1.0);
                _button.RenderTransform = _scale;
                return _scale;
            }

            return null;
        }

        private void AnimateScale(ScaleTransform scale, double target, double milliseconds)
        {
            var duration = TimeSpan.FromMilliseconds(milliseconds);
            var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
            scale.BeginAnimation(
                ScaleTransform.ScaleXProperty,
                new DoubleAnimation(target, duration) { EasingFunction = easing });
            scale.BeginAnimation(
                ScaleTransform.ScaleYProperty,
                new DoubleAnimation(target, duration) { EasingFunction = easing });
        }

        private void ShowRipple(Point? origin)
        {
            if (!SystemParameters.ClientAreaAnimation
                || _button.Template?.FindName("PART_RippleCanvas", _button) is not Canvas canvas
                || _button.Template.FindName("PART_Ripple", _button) is not Ellipse ellipse
                || canvas.ActualWidth <= 0
                || canvas.ActualHeight <= 0)
            {
                return;
            }

            var point = origin ?? new Point(canvas.ActualWidth / 2.0, canvas.ActualHeight / 2.0);
            var maxDistance = Math.Max(
                Math.Max(Distance(point, 0, 0), Distance(point, canvas.ActualWidth, 0)),
                Math.Max(Distance(point, 0, canvas.ActualHeight), Distance(point, canvas.ActualWidth, canvas.ActualHeight)));
            var diameter = Math.Max(36.0, maxDistance * 2.1);

            ellipse.Width = diameter;
            ellipse.Height = diameter;
            Canvas.SetLeft(ellipse, point.X - (diameter / 2.0));
            Canvas.SetTop(ellipse, point.Y - (diameter / 2.0));

            var scale = new ScaleTransform(0.15, 0.15);
            ellipse.RenderTransform = scale;
            ellipse.BeginAnimation(UIElement.OpacityProperty, null);
            ellipse.Opacity = 0.30;

            var duration = TimeSpan.FromMilliseconds(320);
            var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
            scale.BeginAnimation(
                ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.15, 1.0, duration) { EasingFunction = easeOut });
            scale.BeginAnimation(
                ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.15, 1.0, duration) { EasingFunction = easeOut });
            ellipse.BeginAnimation(
                UIElement.OpacityProperty,
                new DoubleAnimation(0.30, 0.0, duration)
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                });
        }

        private static double Distance(Point point, double x, double y)
        {
            var dx = point.X - x;
            var dy = point.Y - y;
            return Math.Sqrt((dx * dx) + (dy * dy));
        }
    }
}