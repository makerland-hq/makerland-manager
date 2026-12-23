using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace MakerlandManager.Tests;

public class ElasticScrollTests
{
    [Fact]
    public async Task PullingPastTheTopStretchesWithResistanceAndScrollingBackTakesItUp() => await Headless.Session.Dispatch(() =>
    {
        if (!OperatingSystem.IsMacOS())
        {
            return true;
        }

        var content = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
        for (var i = 0; i < 50; i++)
        {
            content.Children.Add(new Border { Height = 30 });
        }

        var window = new Window { Width = 300, Height = 300, Content = new ScrollViewer { Content = content } };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        window.MouseWheel(new Point(150, 150), new Vector(0, 2));
        var first = ((TranslateTransform)content.RenderTransform!).Y;
        window.MouseWheel(new Point(150, 150), new Vector(0, 2));
        var second = ((TranslateTransform)content.RenderTransform!).Y;

        Assert.InRange(first, 1, 100);
        Assert.InRange(second - first, 0.1, first);

        window.MouseWheel(new Point(150, 150), new Vector(0, -10));
        Assert.Equal(0, ((TranslateTransform)content.RenderTransform!).Y);
        Assert.Equal(0, ((ScrollViewer)window.Content!).Offset.Y);
        window.Close();
        return true;
    }, CancellationToken.None);
}
