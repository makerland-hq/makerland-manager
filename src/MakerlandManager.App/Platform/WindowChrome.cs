using Avalonia;
using Avalonia.Controls;

namespace MakerlandManager.App.Platform;

/// <summary>
/// Where a window's own content may go around the system's title bar controls: the traffic lights at the top left on
/// macOS, the caption buttons at the top right elsewhere. Windows opt in with attached properties, and these follow the
/// window into and out of full screen, where those controls are hidden.
/// </summary>
public static class WindowChrome
{
    private static readonly bool Mac = OperatingSystem.IsMacOS();

    /// <summary>The title bar's height, with the unified toolbar on macOS.</summary>
    public static double TitleBarHeight { get; } = Mac ? 52 : 44;

    public static GridLength TitleBarRow { get; } = new(TitleBarHeight);

    /// <summary>Gives a macOS window the unified toolbar's taller title bar. Set on the window.</summary>
    public static readonly AttachedProperty<bool> UnifiedToolbarProperty =
        AvaloniaProperty.RegisterAttached<Window, bool>("UnifiedToolbar", typeof(WindowChrome));

    /// <summary>
    /// Pads a row that shares the title bar's height with the system controls, leaving room for them at either end.
    /// </summary>
    public static readonly AttachedProperty<bool> TitleRowProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("TitleRow", typeof(WindowChrome));

    /// <summary>Pads content that starts under the system controls: below the traffic lights, clear of caption buttons.</summary>
    public static readonly AttachedProperty<bool> BelowTitleBarProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("BelowTitleBar", typeof(WindowChrome));

    static WindowChrome()
    {
        UnifiedToolbarProperty.Changed.AddClassHandler<Window>((window, e) =>
        {
            if (e.NewValue is true)
            {
                MacTitleBar.Attach(window);
            }
        });
        TitleRowProperty.Changed.AddClassHandler<Control>((control, e) => Follow(control, TitleRowPadding));
        BelowTitleBarProperty.Changed.AddClassHandler<Control>((control, e) => Follow(control, BelowTitleBarPadding));
    }

    public static bool GetUnifiedToolbar(Window window) => window.GetValue(UnifiedToolbarProperty);

    public static void SetUnifiedToolbar(Window window, bool value) => window.SetValue(UnifiedToolbarProperty, value);

    public static bool GetTitleRow(Control control) => control.GetValue(TitleRowProperty);

    public static void SetTitleRow(Control control, bool value) => control.SetValue(TitleRowProperty, value);

    public static bool GetBelowTitleBar(Control control) => control.GetValue(BelowTitleBarProperty);

    public static void SetBelowTitleBar(Control control, bool value) => control.SetValue(BelowTitleBarProperty, value);

    private static Thickness TitleRowPadding(bool fullScreen) =>
        Mac ? new Thickness(fullScreen ? 16 : 84, 0, 16, 0) : new Thickness(12, 0, fullScreen ? 16 : 150, 0);

    private static Thickness BelowTitleBarPadding(bool fullScreen) =>
        Mac ? new Thickness(0, fullScreen ? 22 : 34, 0, 0) : new Thickness(0, 22, fullScreen ? 0 : 150, 0);

    private static readonly AttachedProperty<bool> FollowingProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("Following", typeof(WindowChrome));

    /// <summary>
    /// Keeps the control's padding (a decorator's, so the space stays a drag area) or margin in step with its window's
    /// full screen state while <see cref="TitleRowProperty"/> or <see cref="BelowTitleBarProperty"/> is set.
    /// </summary>
    private static void Follow(Control control, Func<bool, Thickness> padding)
    {
        Update(control, padding);
        if (control.GetValue(FollowingProperty))
        {
            return;
        }

        control.SetValue(FollowingProperty, true);
        Window? window = null;
        void OnStateChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == Window.WindowStateProperty)
            {
                Update(control, padding);
            }
        }

        control.AttachedToVisualTree += (_, _) =>
        {
            window = TopLevel.GetTopLevel(control) as Window;
            if (window is not null)
            {
                window.PropertyChanged += OnStateChanged;
            }

            Update(control, padding);
        };
        control.DetachedFromVisualTree += (_, _) =>
        {
            if (window is not null)
            {
                window.PropertyChanged -= OnStateChanged;
            }

            window = null;
        };
        if (TopLevel.GetTopLevel(control) is Window attached)
        {
            window = attached;
            window.PropertyChanged += OnStateChanged;
        }
    }

    private static void Update(Control control, Func<bool, Thickness> padding)
    {
        var on = GetTitleRow(control) || GetBelowTitleBar(control);
        var thickness = on ? padding((TopLevel.GetTopLevel(control) as Window)?.WindowState == WindowState.FullScreen) : default;
        if (control is Decorator decorator)
        {
            decorator.Padding = thickness;
        }
        else
        {
            control.Margin = thickness;
        }
    }
}
