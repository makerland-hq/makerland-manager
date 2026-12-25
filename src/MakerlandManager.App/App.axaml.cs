using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using MakerlandManager.App.Services;
using MakerlandManager.Core.Settings;

namespace MakerlandManager.App;

public partial class App : Application
{
    private readonly Platform.SingleInstance? instance;
    private AppServices? services;
    private AppWindows? windows;
    private bool telling;
    private bool quitting;
    private Task? quit;

    /// <summary>For the designer.</summary>
    public App()
    {
    }

    /// <param name="instance">Tells when the app is launched again, for this process to come forward.</param>
    public App(Platform.SingleInstance? instance) => this.instance = instance;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);

        // Set before the platform builds its menus, or macOS gets Avalonia's default "About Avalonia".
        if (OperatingSystem.IsMacOS())
        {
            var about = new NativeMenuItem($"About {Name}");
            about.Click += (_, _) => windows?.OpenAbout();
            NativeMenu.SetMenu(this, [about, new NativeMenuItemSeparator()]);
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            services = AppServices.FromSettings();
            var windows = this.windows = new AppWindows(services);
            RequestedThemeVariant = ThemeOf(services.Settings.Current);
            services.Settings.Changed += (_, _) => RequestedThemeVariant = ThemeOf(services.Settings.Current);

            // Every quit goes through ShutdownRequested, so running deployments are asked about and stopped, and the
            // host sessions closed, before the process ends. Elsewhere closing the last window asks to quit.
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            desktop.ShutdownRequested += (_, e) =>
            {
                if (!quitting)
                {
                    e.Cancel = true;
                    if (quit is not { IsCompleted: false })
                    {
                        quit = QuitAsync(desktop, services, windows);
                    }
                }
            };
            windows.LastClosed += (_, _) =>
            {
                if (!OperatingSystem.IsMacOS())
                {
                    desktop.TryShutdown();
                }
            };

            if (OperatingSystem.IsMacOS())
            {
                // A Mac app stays open with no windows until it's quit, and the Dock icon brings a window back.
                var appMenu = NativeMenu.GetMenu(this)!;
                foreach (var item in windows.AppMenuItems())
                {
                    appMenu.Items.Add(item);
                }
                if (this.TryGetFeature<IActivatableLifetime>() is { } activatable)
                {
                    activatable.Activated += (_, e) =>
                    {
                        if (e.Kind == ActivationKind.Reopen && windows.Open.Count == 0)
                        {
                            windows.OpenMain();
                        }
                    };
                }
            }

            instance?.LaunchedAgain += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (!quitting)
                {
                    windows.OpenForLaunch();
                }
            });
            Dispatcher.UIThread.UnhandledException += OnUnhandledException;
            desktop.MainWindow = windows.OpenMain();
            _ = services.StartAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Logs the error and keeps going: ending the app would stop every deployment with it.</summary>
    private async void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        System.Diagnostics.Trace.TraceError($"Unhandled: {e.Exception}");
        e.Handled = true;
        if (telling || quitting)
        {
            return;
        }

        telling = true;
        try
        {
            await Views.Prompt.TellAsync(null, "Manager", "Something went wrong.", $"{e.Exception.Message}\n\nFor details, choose Help › Open Logs Folder.");
        }
        catch (Exception failure)
        {
            System.Diagnostics.Trace.TraceError($"Couldn't show the error: {failure}");
        }
        finally
        {
            telling = false;
        }
    }

    private static ThemeVariant ThemeOf(ClientSettings settings) => settings.Theme?.ToLowerInvariant() switch
    {
        "light" => ThemeVariant.Light,
        "system" => ThemeVariant.Default,
        _ => ThemeVariant.Dark,
    };

    private async Task QuitAsync(IClassicDesktopStyleApplicationLifetime desktop, AppServices services, AppWindows windows)
    {
        if (services.RunningJobs is var running and > 0 && !await Views.Prompt.AskToQuitAsync(running))
        {
            // Off macOS an app with no windows can't be reached, so the deployments get one to be watched from.
            if (windows.Open.Count == 0 && !OperatingSystem.IsMacOS())
            {
                windows.OpenMain();
            }

            return;
        }

        quitting = true;
        try
        {
            await services.DisposeAsync();
        }
        finally
        {
            desktop.Shutdown();
        }
    }
}
