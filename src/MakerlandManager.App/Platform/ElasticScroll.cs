using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace MakerlandManager.App.Platform;

/// <summary>
/// The macOS elastic edge for a vertical <see cref="ScrollViewer"/>: scrolling past the top or bottom moves the content
/// with growing resistance, and it springs back once the fingers lift or the momentum runs out. Avalonia's
/// <see cref="ScrollContentPresenter"/> stops dead at the edges. Only on macOS.
/// </summary>
public static class ElasticScroll
{
    // A pull of d moves the content (1 - 1 / (d * Gain / reach + 1)) * reach, reach being a share of the viewport.
    private const double Gain = 0.5;
    private const double Reach = 0.4;
    private const double PixelsPerDelta = 50;

    // WebKit's rubber band: a release eases back as e^(-t * Stiffness / Period), and momentum that hits the edge
    // bounces out v * Amplitude * t * e^(-t * Stiffness / Period).
    private const double Stiffness = 20;
    private const double Amplitude = 0.31;
    private const double Period = 1.6;

    // Mouse wheels send no gesture end, so a pull with no event for this long is treated as let go.
    private static readonly TimeSpan LetGoAfter = TimeSpan.FromMilliseconds(180);

    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<ScrollViewer, bool>("IsEnabled", typeof(ElasticScroll));

    private static readonly AttachedProperty<Edge?> EdgeProperty =
        AvaloniaProperty.RegisterAttached<ScrollViewer, Edge?>("Edge", typeof(ElasticScroll));

    static ElasticScroll()
    {
        IsEnabledProperty.Changed.AddClassHandler<ScrollViewer>((viewer, e) =>
        {
            if (e.NewValue is true && OperatingSystem.IsMacOS() && viewer.GetValue(EdgeProperty) is null)
            {
                viewer.SetValue(EdgeProperty, new Edge(viewer));
            }
        });
    }

    public static bool GetIsEnabled(ScrollViewer viewer) => viewer.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(ScrollViewer viewer, bool value) => viewer.SetValue(IsEnabledProperty, value);

    private sealed class Edge
    {
        private readonly ScrollViewer viewer;
        private readonly TranslateTransform shift = new();
        private Control? content;
        private double pull;
        private bool held;
        private bool animating;
        private TimeSpan? lastFrame;
        private long lastEvent;

        private bool swallowMomentum;
        private double bounceVelocity;
        private TimeSpan? bounceStart;
        private ulong lastWheelTime;
        private double lastWheelDelta;

        public Edge(ScrollViewer viewer)
        {
            this.viewer = viewer;
            viewer.AddHandler(InputElement.PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);
            viewer.AddHandler(InputElement.PointerTouchPadWheelGestureEndedEvent, OnGestureEnded, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
            viewer.TemplateApplied += (_, e) => Attach(e.NameScope.Find<ScrollContentPresenter>("PART_ContentPresenter"));
        }

        private void Attach(ScrollContentPresenter? presenter)
        {
            if (presenter is null)
            {
                return;
            }

            presenter.PropertyChanged += (_, e) =>
            {
                if (e.Property == ContentPresenter.ChildProperty)
                {
                    Show(e.NewValue as Control);
                }
            };
            Show(presenter.Child);
        }

        private void Show(Control? child)
        {
            if (content is not null && content.RenderTransform == shift)
            {
                content.RenderTransform = null;
            }

            content = child;
            if (content is not null)
            {
                content.RenderTransform = shift;
            }

            Apply();
        }

        private void OnWheel(object? sender, PointerWheelEventArgs e)
        {
            if (e.Source is not Visual source || Owner(source) != viewer)
            {
                return;
            }

            var dy = e.Delta.Y * PixelsPerDelta;
            var sinceLast = e.Timestamp - lastWheelTime;
            var previous = lastWheelDelta;
            lastWheelTime = e.Timestamp;
            lastWheelDelta = dy;
            if (dy == 0)
            {
                return;
            }

            if (!e.IsInertial)
            {
                swallowMomentum = false;
                bounceVelocity = 0;
                bounceStart = null;
            }
            else if (swallowMomentum)
            {
                e.Handled = true;
                return;
            }

            var top = viewer.Offset.Y <= 0;
            var bottom = viewer.Offset.Y >= Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);
            var outward = (dy > 0 && top) || (dy < 0 && bottom);

            if (e.IsInertial)
            {
                // Momentum never stretches: after a pull it is dropped, and at an edge it bounces once.
                if (pull == 0 && !outward)
                {
                    return;
                }

                swallowMomentum = true;
                e.Handled = true;
                if (pull == 0)
                {
                    var seconds = Math.Clamp(sinceLast, 8, 50) / 1000.0;
                    bounceVelocity = (Math.Sign(previous) == Math.Sign(dy) ? previous : dy) / seconds;
                    bounceStart = null;
                    held = false;
                    Animate(bounce: true);
                }

                return;
            }

            if (pull != 0)
            {
                // Scrolling back takes up the pull first.
                var next = pull + dy;
                pull = Math.Sign(next) == Math.Sign(pull) ? next : 0;
            }
            else if (outward)
            {
                pull = dy;
            }
            else
            {
                return;
            }

            held = true;
            lastEvent = Environment.TickCount64;
            e.Handled = true;
            Apply();
            Animate(bounce: false);
        }

        private void OnGestureEnded(object? sender, PointerTouchPadWheelGestureEndedEventArgs e)
        {
            held = false;
        }

        /// <summary>The scroll viewer a wheel over <paramref name="source"/> should stretch: the innermost that scrolls, else the innermost.</summary>
        private static ScrollViewer? Owner(Visual source)
        {
            ScrollViewer? innermost = null;
            foreach (var viewer in source.GetSelfAndVisualAncestors().OfType<ScrollViewer>())
            {
                if (!GetIsEnabled(viewer))
                {
                    continue;
                }

                innermost ??= viewer;
                if (viewer.Extent.Height > viewer.Viewport.Height)
                {
                    return viewer;
                }
            }

            return innermost;
        }

        private void Animate(bool bounce)
        {
            if (bounce)
            {
                pull = 0;
            }
            else if (pull == 0)
            {
                return;
            }

            if (animating || TopLevel.GetTopLevel(viewer) is not { } top)
            {
                return;
            }

            animating = true;
            lastFrame = null;
            top.RequestAnimationFrame(Frame);
        }

        private void Frame(TimeSpan now)
        {
            var elapsed = lastFrame is { } last ? now - last : TimeSpan.Zero;
            lastFrame = now;
            var decay = Stiffness / Period;
            bool done;

            if (bounceVelocity != 0)
            {
                bounceStart ??= now;
                var t = (now - bounceStart.Value).TotalSeconds;
                var limit = Math.Max(1, viewer.Viewport.Height) * Reach;
                var offset = Math.Clamp(bounceVelocity * Amplitude * t * Math.Exp(-t * decay), -limit, limit);
                shift.Y = offset;
                done = t > 1 / decay && Math.Abs(offset) < 0.5;
                if (done)
                {
                    bounceVelocity = 0;
                    shift.Y = 0;
                }
            }
            else
            {
                if (held && Environment.TickCount64 - lastEvent > LetGoAfter.TotalMilliseconds)
                {
                    held = false;
                }

                if (!held)
                {
                    var reach = Math.Max(1, viewer.Viewport.Height) * Reach;
                    var shown = Math.Abs(shift.Y) * Math.Exp(-elapsed.TotalSeconds * decay);
                    pull = shown < 0.5 ? 0 : Math.Sign(pull) * reach / Gain * (1 / (1 - shown / reach) - 1);
                    Apply();
                }

                done = pull == 0;
            }

            if (done || TopLevel.GetTopLevel(viewer) is not { } top)
            {
                animating = false;
                return;
            }

            top.RequestAnimationFrame(Frame);
        }

        private void Apply()
        {
            var reach = Math.Max(1, viewer.Viewport.Height) * Reach;
            var distance = Math.Abs(pull);
            shift.Y = Math.Sign(pull) * (1 - 1 / (distance * Gain / reach + 1)) * reach;
        }
    }
}
