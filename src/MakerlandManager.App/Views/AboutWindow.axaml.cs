using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using MakerlandManager.App.ViewModels;

namespace MakerlandManager.App.Views;

public partial class AboutWindow : Window
{
    public AboutWindow() => InitializeComponent();

    /// <summary>The installed licenses folder, which is in the bundle's Resources on macOS. A development build has none.</summary>
    private static string? Licenses =>
        new[] { "licenses", Path.Combine("..", "Resources", "licenses") }
            .Select(f => Path.GetFullPath(f, AppContext.BaseDirectory))
            .FirstOrDefault(Directory.Exists);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    private async void OnGitHub(object? sender, RoutedEventArgs e) => await Launcher.LaunchUriAsync(new Uri(AboutViewModel.Repository));

    private async void OnLicense(object? sender, RoutedEventArgs e)
    {
        if (Licenses is not { } folder || !await Launcher.LaunchFileInfoAsync(new FileInfo(Path.Combine(folder, "LICENSE.txt"))))
        {
            await Launcher.LaunchUriAsync(new Uri($"{AboutViewModel.Repository}/blob/main/LICENSE"));
        }
    }

    private async void OnThirdParty(object? sender, RoutedEventArgs e)
    {
        if (Licenses is not { } folder || !await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(folder)))
        {
            await Launcher.LaunchUriAsync(new Uri($"{AboutViewModel.Repository}/tree/main/licenses"));
        }
    }
}
