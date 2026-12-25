using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MakerlandManager.App.Services;
using MakerlandManager.App.ViewModels;
using MakerlandManager.App.Views;
using MakerlandManager.Core.Inventory;

namespace MakerlandManager.App;

/// <summary>
/// The app's windows: any number of main windows and New VM windows, all on the one set of services. It opens them,
/// cascades each from the window it came from, and keeps every window's menus, the Window menu's list included.
/// </summary>
public sealed class AppWindows(AppServices services)
{
    private static readonly string Mod = OperatingSystem.IsMacOS() ? "Cmd" : "Ctrl";

    private readonly List<Window> open = [];
    private readonly Dictionary<Window, NativeMenu> windowMenus = [];
    private MainWindow? lastMain;

    public IReadOnlyList<Window> Open => open;

    /// <summary>Raised when the last open window closes.</summary>
    public event EventHandler? LastClosed;

    public MainWindow OpenMain(Window? near = null)
    {
        var model = new MainViewModel(services);
        var window = new MainWindow(this) { DataContext = model };
        var tick = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Background, (_, _) => model.Tick());
        window.Closed += (_, _) =>
        {
            tick.Stop();
            model.Dispose();
        };
        tick.Start();
        NativeMenu.SetMenu(window, Menu(window, model));
        near ??= Active;
        if (near is null)
        {
            Restore(window);
        }

        window.Closing += (_, _) => Remember(window);
        Show(window, near);
        return window;
    }

    /// <summary>Puts the app's window in front, opening one if there is none.</summary>
    public void ComeForward()
    {
        var window = lastMain ?? open.LastOrDefault() ?? OpenMain();
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Activate();
    }

    /// <summary>Puts the window where the last one was, unless no screen shows its title bar there now.</summary>
    private void Restore(Window window)
    {
        if (services.WindowMemory.Load() is not { } place)
        {
            return;
        }

        (window.Width, window.Height) = (Math.Max(place.Width, window.MinWidth), Math.Max(place.Height, window.MinHeight));
        if (window.Screens.All.Any(s => s.WorkingArea.Contains(new PixelPoint(place.X + (int)(place.Width * s.Scaling / 2), place.Y + (int)(20 * s.Scaling)))))
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Position = new PixelPoint(place.X, place.Y);
        }

        if (place.Maximized)
        {
            window.WindowState = WindowState.Maximized;
        }
    }

    private void Remember(Window window)
    {
        if (window.WindowState == WindowState.Normal)
        {
            services.WindowMemory.Save(new WindowPlace(window.Position.X, window.Position.Y, window.ClientSize.Width, window.ClientSize.Height, false));
        }
        else if (window.WindowState == WindowState.Maximized && services.WindowMemory.Load() is { } before)
        {
            services.WindowMemory.Save(before with { Maximized = true });
        }
    }

    /// <param name="from">The main window it was opened from, which Go to VM returns to while it's open.</param>
    public NewVmWindow OpenNewVm(MainWindow? from = null)
    {
        var window = OpenForm(new NewVmViewModel(services), from);
        _ = ((NewVmViewModel)window.DataContext!).LoadAsync();
        return window;
    }

    /// <summary>The window showing <paramref name="deployment"/>, brought to the front, or a new one if none does.</summary>
    public NewVmWindow ShowDeployment(Deployment deployment, MainWindow? from = null)
    {
        if (open.OfType<NewVmWindow>().FirstOrDefault(w => (w.DataContext as NewVmViewModel)?.Deployment == deployment) is { } showing)
        {
            showing.Activate();
            return showing;
        }

        return OpenForm(NewVmViewModel.Showing(services, deployment), from);
    }

    private NewVmWindow OpenForm(NewVmViewModel model, MainWindow? from)
    {
        var window = new NewVmWindow { DataContext = model };
        window.GoToVm += name => ShowVm(from, name);
        window.Closed += (_, _) => model.Dispose();
        NativeMenu.SetMenu(window, Menu(window, null));
        Show(window, from ?? Active);
        return window;
    }

    /// <summary>The one Settings window, brought to the front if it's open.</summary>
    public SettingsWindow OpenSettings(Window? near = null)
    {
        if (open.OfType<SettingsWindow>().FirstOrDefault() is { } showing)
        {
            showing.Activate();
            return showing;
        }

        var model = new SettingsViewModel(services);
        var window = new SettingsWindow { DataContext = model };
        model.Saved += (_, _) => window.Close();
        NativeMenu.SetMenu(window, Menu(window, null));
        Show(window, near ?? Active);
        return window;
    }

    /// <summary>The one About window, brought to the front if it's open.</summary>
    public AboutWindow OpenAbout()
    {
        if (open.OfType<AboutWindow>().FirstOrDefault() is { } showing)
        {
            showing.Activate();
            return showing;
        }

        var window = new AboutWindow { DataContext = new AboutViewModel() };
        NativeMenu.SetMenu(window, Menu(window, null));
        Show(window, null);
        return window;
    }

    /// <summary>Asks for a VHDX and a library, then copies it there as a job.</summary>
    private async Task ImportImageAsync(Window window)
    {
        const string title = "Import image";
        var libraries = services.Settings.Current.Libraries;
        if (libraries.Count == 0)
        {
            await Prompt.TellAsync(window, title, "There are no image libraries.", "Add an image library in Settings first.");
            return;
        }

        var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose an image to import",
            FileTypeFilter = [new FilePickerFileType("Hyper-V disk") { Patterns = ["*.vhdx"] }],
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not { } file)
        {
            return;
        }

        var choice = new ComboBox
        {
            Classes = { "field" },
            ItemsSource = libraries,
            SelectedIndex = 0,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            ItemTemplate = new FuncDataTemplate<ImageLibrary>((library, _) => new TextBlock { Text = library is null ? "" : $"{library.Name} — {library.Path}" }),
        };
        if (!await Prompt.AskAsync(window, title, $"Import {Path.GetFileName(file)}", "Copy the image to this library:", "Cancel", false, [new("Import", true, PromptStyle.Primary)], choice)
            || choice.SelectedItem is not ImageLibrary to)
        {
            return;
        }

        _ = services.Imports.StartAsync(file, to);
    }

    /// <summary>Items for the application menu, which on macOS stays when no window is open.</summary>
    /// <remarks>Without shortcuts, which the File menu of the window in front already has.</remarks>
    public IReadOnlyList<NativeMenuItemBase> AppMenuItems() =>
    [
        Item("New Window", null, () => OpenMain()),
        Item("New VM…", null, () => OpenNewVm(lastMain)),
        new NativeMenuItemSeparator(),
        Item("Settings…", "Cmd+OemComma", () => OpenSettings()),
    ];

    private Window? Active => open.FirstOrDefault(w => w.IsActive) ?? open.LastOrDefault();

    private void ShowVm(MainWindow? from, string name)
    {
        var main = from is not null && open.Contains(from) ? from : lastMain ?? OpenMain();
        main.Activate();
        _ = ((MainViewModel)main.DataContext!).ShowVmAsync(name);
    }

    private void Show(Window window, Window? near)
    {
        if (near is not null)
        {
            var step = (int)(28 * near.RenderScaling);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Position = near.Position + new PixelPoint(step, step);
        }

        open.Add(window);
        window.Activated += (_, _) =>
        {
            if (window is MainWindow main)
            {
                lastMain = main;
            }

            RebuildWindowMenus();
        };
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == Window.TitleProperty)
            {
                RebuildWindowMenus();
            }
        };
        window.Closed += (_, _) =>
        {
            open.Remove(window);
            windowMenus.Remove(window);
            if (lastMain == window)
            {
                lastMain = open.OfType<MainWindow>().LastOrDefault();
            }

            RebuildWindowMenus();
            if (open.Count == 0)
            {
                LastClosed?.Invoke(this, EventArgs.Empty);
            }
        };
        window.Show();
        RebuildWindowMenus();
        BindShortcuts(window);
    }

    private NativeMenu Menu(Window window, MainViewModel? main)
    {
        var windowMenu = new NativeMenu();
        windowMenus[window] = windowMenu;
        var menu = new NativeMenu
        {
            new NativeMenuItem("File")
            {
                Menu =
                [
                    Item("New Window", $"{Mod}+Shift+N", () => OpenMain(window)),
                    Item("New VM…", $"{Mod}+N", () => OpenNewVm(window as MainWindow ?? lastMain)),
                    Item("Import Image…", $"{Mod}+Shift+I", () => _ = ImportImageAsync(window)),
                    new NativeMenuItemSeparator(),
                    .. OperatingSystem.IsMacOS() ? [] : new NativeMenuItemBase[] { Item("Settings…", $"{Mod}+OemComma", () => OpenSettings(window)), new NativeMenuItemSeparator() },
                    Item("Close Window", $"{Mod}+W", window.Close),
                ],
            },
        };
        if (main is not null)
        {
            menu.Add(new NativeMenuItem("View")
            {
                Menu =
                [
                    Item("Refresh", $"{Mod}+R", main.RefreshCommand),
                    Item("Find", $"{Mod}+K", ((MainWindow)window).FocusSearch),
                    Item("Show or Hide Jobs", $"{Mod}+J", main.ToggleJobsCommand),
                ],
            });
            menu.Add(new NativeMenuItem("VM")
            {
                Menu =
                [
                    Item("Start", $"{Mod}+Alt+S", main.StartVmCommand),
                    Item("Shut Down…", null, main.ShutDownVmCommand),
                    Item("Restart…", $"{Mod}+Alt+R", main.RestartVmCommand),
                    Item("Turn Off…", null, main.TurnOffVmCommand),
                    new NativeMenuItemSeparator(),
                    Item("Copy IP Address", $"{Mod}+Shift+C", main.CopyIpCommand),
                    Item("Copy mm Command", null, main.CopyMmCommand),
                    new NativeMenuItemSeparator(),
                    Item("Finish Provisioning…", null, main.FinishVmCommand),
                    Item("Delete…", null, main.DeleteVmCommand),
                ],
            });
        }

        menu.Add(new NativeMenuItem("Window") { Menu = windowMenu });
        menu.Add(new NativeMenuItem("Help")
        {
            Menu =
            [
                Item("Open Logs Folder", null, () => _ = OpenLogsAsync(window)),
                .. OperatingSystem.IsMacOS() ? [] : new NativeMenuItemBase[]
                {
                    new NativeMenuItemSeparator(),
                    Item("About Manager", null, () => OpenAbout()),
                },
            ],
        });
        return menu;
    }

    private static async Task OpenLogsAsync(Window window)
    {
        Directory.CreateDirectory(FileLog.DefaultDirectory);
        await window.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(FileLog.DefaultDirectory));
    }

    private void RebuildWindowMenus()
    {
        foreach (var (owner, menu) in windowMenus)
        {
            menu.Items.Clear();
            menu.Add(Item("Minimize", $"{Mod}+M", () => owner.WindowState = WindowState.Minimized));
            var zoom = Item("Zoom", null, () => owner.WindowState = owner.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
            zoom.IsEnabled = owner.CanMaximize;
            menu.Add(zoom);
            // macOS adds its own.
            if (owner.CanMaximize && !OperatingSystem.IsMacOS())
            {
                menu.Add(Item("Full Screen", "F11", () => owner.WindowState = owner.WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen));
            }

            menu.Add(new NativeMenuItemSeparator());
            foreach (var window in open)
            {
                var item = Item(window.Title ?? "Manager", null, window.Activate);
                item.ToggleType = MenuItemToggleType.CheckBox;
                item.IsChecked = window == owner;
                menu.Add(item);
            }

            menu.Add(new NativeMenuItemSeparator());
            menu.Add(Item("Bring All to Front", null, () =>
            {
                foreach (var window in open.Where(w => w != owner).Append(owner))
                {
                    window.Activate();
                }
            }));
        }
    }

    /// <summary>Makes the menu's shortcuts work where the menu is the window's own: only a native menu handles them itself.</summary>
    private static void BindShortcuts(Window window)
    {
        if (NativeMenu.GetIsNativeMenuExported(window) || NativeMenu.GetMenu(window) is not { } menu)
        {
            return;
        }

        foreach (var item in Items(menu).Where(i => i is { Gesture: not null, Command: not null }))
        {
            window.KeyBindings.Add(new KeyBinding { Gesture = item.Gesture!, Command = item.Command! });
        }

        if (window.DataContext is MainViewModel main)
        {
            window.KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.F5), Command = main.RefreshCommand });
        }

        static IEnumerable<NativeMenuItem> Items(NativeMenu menu) =>
            menu.Items.OfType<NativeMenuItem>().SelectMany(i => i.Menu is { } below ? Items(below).Prepend(i) : [i]);
    }

    private static NativeMenuItem Item(string header, string? gesture, Action action) =>
        Item(header, gesture, new RelayCommand(
            _ =>
            {
                action();
                return Task.CompletedTask;
            },
            e => System.Diagnostics.Trace.TraceError($"{header}: {e}")));

    private static NativeMenuItem Item(string header, string? gesture, System.Windows.Input.ICommand command) =>
        new(header) { Command = command, Gesture = gesture is null ? null : KeyGesture.Parse(gesture) };
}
