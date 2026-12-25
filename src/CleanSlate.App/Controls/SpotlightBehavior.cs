using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace CleanSlate.App.Controls;

/// <summary>
/// Moves a soft specular highlight inside a control's PART_Spotlight layer.
/// Intended only for primary calls-to-action and hero cards.
/// </summary>
public static class SpotlightBehavior
{
    private static readonly ConditionalWeakTable<FrameworkElement, SpotlightState> States = new();

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(SpotlightBehavior),
        new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
        {
            return;
        }

        if (e.NewValue is true)
        {
            if (States.TryGetValue(element, out _))
            {
                return;
            }

            var state = new SpotlightState(element);
            States.Add(element, state);
            state.Attach();
        }
        else if (States.TryGetValue(element, out var state))
        {
            state.Detach();
            States.Remove(element);
        }
    }

    private sealed class SpotlightState
    {
        private readonly FrameworkElement _element;
        private Border? _spotlight;
        private RadialGradientBrush? _brush;
        private long _lastMoveTick;

        public SpotlightState(FrameworkElement element)
        {
            _element = element;
        }

        public void Attach()
        {
            _element.MouseMove += OnMouseMove;
            _element.MouseLeave += OnMouseLeave;
        }

        public void Detach()
        {
            _element.MouseMove -= OnMouseMove;
            _element.MouseLeave -= OnMouseLeave;
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (!SystemParameters.ClientAreaAnimation || _element.ActualWidth <= 0 || _element.ActualHeight <= 0)
            {
                return;
            }

            var now = Environment.TickCount64;
            if (now - _lastMoveTick < 16)
            {
                return;
            }

            _lastMoveTick = now;

            if (_element is not Control control || !EnsureSpotlight(control))
            {
                return;
            }

            var position = e.GetPosition(_element);
            var x = Math.Clamp(position.X / _element.ActualWidth, 0.0, 1.0);
            var y = Math.Clamp(position.Y / _element.ActualHeight, 0.0, 1.0);
            _brush!.Center = new Point(x, y);
            _brush.GradientOrigin = new Point(x, y);
            Fade(1.0, 140);
        }

        private void OnMouseLeave(object sender, MouseEventArgs e)
        {
            if (_spotlight is not null)
            {
                Fade(0.0, 180);
            }
        }

        private bool EnsureSpotlight(Control control)
        {
            if (_spotlight is not null)
            {
                return true;
            }

            control.ApplyTemplate();
            _spotlight = control.Template?.FindName("PART_Spotlight", control) as Border;
            if (_spotlight is null)
            {
                return false;
            }

            _brush = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.RelativeToBoundingBox,
                Center = new Point(0.5, 0.5),
                GradientOrigin = new Point(0.5, 0.5),
                RadiusX = 0.55,
                RadiusY = 0.95,
            };
            _brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF), 0.0));
            _brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.0));
            _spotlight.Background = _brush;
            return true;
        }

        private void Fade(double opacity, double milliseconds)
        {
            if (_spotlight is null)
            {
                return;
            }

            var animation = new DoubleAnimation(opacity, TimeSpan.FromMilliseconds(milliseconds))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            _spotlight.BeginAnimation(UIElement.OpacityProperty, animation);
        }
    }
}