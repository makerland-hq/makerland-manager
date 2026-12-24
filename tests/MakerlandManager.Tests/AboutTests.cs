using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using MakerlandManager.App;
using MakerlandManager.App.ViewModels;
using MakerlandManager.App.Views;
using MakerlandManager.Tests.Fixtures;

namespace MakerlandManager.Tests;

public class AboutTests
{
    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    public async Task SaysWhichBuildItIs(string theme) => await Headless.Session.Dispatch(() =>
    {
        Application.Current!.RequestedThemeVariant = theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        var model = new AboutViewModel();
        Assert.Equal(AppVersion.Number, model.Version);
        Assert.Contains("Charles Pickering", model.Copyright);

        var window = new AboutWindow { DataContext = model };
        window.Show();
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("MM_SNAPSHOT_DIR") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            frame.Save(Path.Combine(dir, $"about-{theme.ToLowerInvariant()}.png"));
        }

        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Assert.True(closed);
        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task OnlyOneOpens() => await Headless.Session.Dispatch(() =>
    {
        var windows = new AppWindows(SampleLab.Services(0));
        var about = windows.OpenAbout();
        Assert.Same(about, windows.OpenAbout());
        Assert.Single(windows.Open);
        about.Close();
        Assert.Empty(windows.Open);
        return true;
    }, CancellationToken.None);
}
