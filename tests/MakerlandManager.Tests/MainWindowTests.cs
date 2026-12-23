using Avalonia.VisualTree;
using Avalonia.Controls;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Styling;
using MakerlandManager.App;
using MakerlandManager.App.ViewModels;
using MakerlandManager.App.Views;
using MakerlandManager.Tests.Fixtures;

namespace MakerlandManager.Tests;

public sealed class HeadlessApp
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App.App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>One Avalonia app per process, shared by every test that needs the UI thread.</summary>
public static class Headless
{
    public static HeadlessUnitTestSession Session { get; } = HeadlessUnitTestSession.StartNew(typeof(HeadlessApp));
}

public class MainWindowTests
{
    private static HeadlessUnitTestSession Session => Headless.Session;

    /// <summary>
    /// Renders the window with the sample inventory. Set MM_SNAPSHOT_DIR to keep the frames, for comparing with the
    /// design.
    /// </summary>
    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    public async Task RendersTheInventory(string theme) => await Session.Dispatch(async () =>
    {
        Application.Current!.RequestedThemeVariant = theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        var model = SampleLab.Main();
        await model.RefreshAsync();
        model.Selected = model.Vms.Single(v => v.Name == "k8s-w-03");

        var window = new MainWindow { DataContext = model, Width = 1440, Height = 900 };
        window.Show();
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        var rows = window.GetVisualDescendants().OfType<App.Controls.VmColumns>().ToList();
        Assert.True(rows.Count > 5);
        var lefts = rows.Select(r => string.Join(',', r.Children.OrderBy(Grid.GetColumn).Select(c => Grid.GetColumn(c) + ":" + (int)(c.TranslatePoint(default, r)!.Value.X - c.Margin.Left)))).Distinct();
        Assert.Single(lefts);
        Assert.All(rows.SelectMany(r => r.Children), c => Assert.True(c.Bounds.Right <= ((Control)c.Parent!).Bounds.Width + 1));
        Assert.Equal(9, model.Vms.Count);

        if (Environment.GetEnvironmentVariable("MM_SNAPSHOT_DIR") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            frame!.Save(Path.Combine(dir, $"inventory-{theme.ToLowerInvariant()}.png"));
        }

        window.Close();
        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task TheSidebarScopesTheTable() => await Session.Dispatch(async () =>
    {
        var model = SampleLab.Main();
        await model.RefreshAsync();
        Assert.Equal(("All clusters", "9 VMs on all clusters"), (model.ScopeName, model.Summary));
        Assert.DoesNotContain(model.Clusters.SelectMany(c => c.Nodes.Prepend<NavItem>(c)), i => i.IsSelected);
        Assert.True(model.HasStandaloneHosts);

        var hv02 = model.Clusters.Single().Nodes.Single(n => n.Name == "hv02");
        model.SelectScopeCommand.Execute(hv02);
        Assert.Equal(("hv02", "5 VMs on hv02", "Running 3"), (model.ScopeName, model.Summary, model.RunningLabel));
        Assert.All(model.Vms, v => Assert.Equal("hv02", v.Vm.Host));
        Assert.True(hv02.IsSelected);
        Assert.False(model.Clusters.Single().IsSelected);

        await model.RefreshAsync();
        Assert.True(model.Clusters.Single().Nodes.Single(n => n.Name == "hv02").IsSelected);

        if (Environment.GetEnvironmentVariable("MM_SNAPSHOT_DIR") is { Length: > 0 } dir)
        {
            var window = new MainWindow { DataContext = model, Width = 1440, Height = 900 };
            window.Show();
            window.CaptureRenderedFrame()!.Save(Path.Combine(dir, "scope-host.png"));
            window.Close();
        }

        model.SortCommand.Execute("IPv4");
        model.SortCommand.Execute("IPv4");
        if (Environment.GetEnvironmentVariable("MM_SNAPSHOT_DIR") is { Length: > 0 } sortDir)
        {
            var window = new MainWindow { DataContext = model, Width = 1440, Height = 900 };
            window.Show();
            window.CaptureRenderedFrame()!.Save(Path.Combine(sortDir, "sort-ipv4.png"));
            window.Close();
        }

        model.SortCommand.Execute("Name");
        model.SelectScopeCommand.Execute(null);
        Assert.Equal(9, model.Vms.Count);
        Assert.DoesNotContain(model.Clusters.SelectMany(c => c.Nodes.Prepend<NavItem>(c)), i => i.IsSelected);
        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task FiltersNarrowTheTable() => await Session.Dispatch(async () =>
    {
        var model = SampleLab.Main();
        await model.RefreshAsync();

        model.ShowAttention = true;
        Assert.Equal(["build-agent-02", "k8s-w-03"], model.Vms.Select(v => v.Name));

        model.ShowAll = true;
        model.Search = "10.20.0.5";
        Assert.Equal(["k8s-w-01", "k8s-w-02", "k8s-w-03"], model.Vms.Select(v => v.Name));
        return true;
    }, CancellationToken.None);
}
