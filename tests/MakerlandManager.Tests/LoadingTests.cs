using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MakerlandManager.App.Services;
using MakerlandManager.App.ViewModels;
using MakerlandManager.Core.Deployment;
using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Inventory;
using MakerlandManager.Tests.Fixtures;

namespace MakerlandManager.Tests;

public class LoadingTests
{
    private static HeadlessUnitTestSession Session => Headless.Session;

    /// <summary>Knows two hosts locally and answers only when the test says.</summary>
    private sealed class SteppedSource : IInventorySource
    {
        public TaskCompletionSource<IProgress<InventoryProgress>> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<InventorySnapshot> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HostRef Find(string host) => HostRef.At(host);

        public InventorySnapshot? GetKnown() =>
            new([], [new HostSummary("hv01", null, false, 0), new HostSummary("hv02", null, false, 0)], [], [], default);

        public Task<InventorySnapshot> GetAsync(IProgress<InventoryProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Started.SetResult(progress!);
            return Result.Task;
        }
    }

    [Fact]
    public async Task ShowsTheKnownHostsAtOnceAndEachAsItAnswers() => await Session.Dispatch(async () =>
    {
        var source = new SteppedSource();
        var sample = new SampleInventory();
        var model = new MainViewModel(new AppServices(source, sample, new SimulatedDeployer(sample), new SimulatedVms(sample), new NoImports()));

        Assert.True(model.ShowPanel);
        Assert.Equal(["hv01", "hv02"], model.StandaloneHosts.Select(h => h.Name));
        Assert.All(model.StandaloneHosts, h => Assert.True(h.Pending));

        var refresh = model.RefreshAsync();
        var progress = await source.Started.Task;
        progress.Report(new InventoryProgress(1, 2, [new HostSummary("hv01", "lab-cl01", true, 3)]));
        Dispatcher.UIThread.RunJobs();

        Assert.True(model.IsRefreshing);
        Assert.Equal(("Refreshing hosts", "1 of 2 hosts answered"), (model.LoadingTitle, model.LoadingDetail));
        var node = Assert.Single(Assert.Single(model.Clusters).Nodes);
        Assert.Equal(("hv01", true, "3"), (node.Name, node.IsUp, node.Count));
        Assert.True(Assert.Single(model.StandaloneHosts).Pending);

        if (Environment.GetEnvironmentVariable("MM_SNAPSHOT_DIR") is { Length: > 0 } dir)
        {
            var window = new App.Views.MainWindow { DataContext = model, Width = 1440, Height = 900 };
            window.Show();
            Directory.CreateDirectory(dir);
            window.CaptureRenderedFrame()!.Save(Path.Combine(dir, "loading.png"));
            window.Close();
        }

        var vm = new VmSummary("web01", Guid.NewGuid(), VmState.Running, "hv01", "lab-cl01", 2, 2L << 30, null, null, Provisioning.None);
        source.Result.SetResult(new InventorySnapshot(
            [new ClusterSummary("lab-cl01", [new HostSummary("hv01", "lab-cl01", true, 1)])],
            [new HostSummary("hv02", null, false, 0, "Connection refused")],
            [], [vm], DateTimeOffset.UtcNow));
        await refresh;
        Dispatcher.UIThread.RunJobs();

        Assert.True(model.ShowTable);
        Assert.False(model.IsRefreshing);
        Assert.Equal(["web01"], model.Vms.Select(v => v.Name));
        var offline = Assert.Single(model.StandaloneHosts);
        Assert.Equal((true, "offline", "Connection refused"), (offline.IsDown, offline.Count, offline.Error));
        Assert.Equal("1 host didn't answer: hv02. Its VMs aren't shown.", model.Problem);
        Assert.Equal((false, "hv02: Connection refused"), (model.ProblemIsError, model.ProblemDetail));
        return true;
    }, CancellationToken.None);

    /// <summary>Answers once, then says the user has signed out.</summary>
    private sealed class SignedOutSource : IInventorySource
    {
        public int Reads;

        public HostRef Find(string host) => HostRef.At(host);

        public InventorySnapshot? GetKnown() => null;

        public Task<InventorySnapshot> GetAsync(IProgress<InventoryProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref Reads) == 1
                ? Task.FromResult(new InventorySnapshot([], [new HostSummary("hv01", null, true, 0)], [], [], DateTimeOffset.UtcNow))
                : Task.FromException<InventorySnapshot>(new SignInRequiredException("Run step ssh login, then refresh."));
    }

    [Fact]
    public async Task AFailedRefreshSaysSoOverTheOldTable() => await Session.Dispatch(async () =>
    {
        var sample = new SampleInventory();
        var model = new MainViewModel(new AppServices(new SignedOutSource(), sample, new SimulatedDeployer(sample), new SimulatedVms(sample), new NoImports()));
        await model.RefreshAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.False(model.HasProblem);

        await model.RefreshAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.True(model.ShowTable);
        Assert.True(model.ProblemIsError);
        Assert.Equal("Refresh failed. Run step ssh login, then refresh. This list was last updated just now.", model.Problem);
        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task WithNoHostsItSaysWhereToNameThem() => await Session.Dispatch(async () =>
    {
        var empty = new SteppedSource();
        var sample = new SampleInventory();
        var model = new MainViewModel(new AppServices(empty, sample, new SimulatedDeployer(sample), new SimulatedVms(sample), new NoImports(), notice: "Name your Hyper-V hosts in settings.json."));
        var refresh = model.RefreshAsync();
        await empty.Started.Task;
        empty.Result.SetResult(new InventorySnapshot([], [], [], [], DateTimeOffset.UtcNow));
        await refresh;
        Dispatcher.UIThread.RunJobs();

        Assert.True(model.ShowPanel);
        Assert.Equal(("No hosts yet", "Name your Hyper-V hosts in settings.json."), (model.LoadingTitle, model.LoadingDetail));
        return true;
    }, CancellationToken.None);

    /// <summary>The sample lab, which reads a target or a library only when the test says.</summary>
    private sealed class SteppedPlacement(IPlacementSource lab) : IPlacementSource
    {
        public TaskCompletionSource Options { get; set; } = new();
        public TaskCompletionSource Images { get; set; } = new();

        public Task<IReadOnlyList<PlacementTarget>> GetTargetsAsync(CancellationToken cancellationToken = default) => lab.GetTargetsAsync(cancellationToken);

        public async Task<PlacementOptions> GetOptionsAsync(PlacementTarget target, CancellationToken cancellationToken = default)
        {
            await Options.Task;
            return await lab.GetOptionsAsync(target, cancellationToken);
        }

        public Task<HostRef> FindReaderAsync(ImageLibrary library, CancellationToken cancellationToken = default) => lab.FindReaderAsync(library, cancellationToken);

        public async Task<IReadOnlyList<ImageInfo>> GetImagesAsync(ImageLibrary library, CancellationToken cancellationToken = default)
        {
            await Images.Task;
            return await lab.GetImagesAsync(library, cancellationToken);
        }
    }

    [Fact]
    public async Task TheFormShowsWhatItIsReadingWithoutMoving() => await Session.Dispatch(async () =>
    {
        var sample = new SampleInventory();
        var placement = new SteppedPlacement(sample);
        var form = new NewVmViewModel(new AppServices(sample, placement, new SimulatedDeployer(sample), new SimulatedVms(sample), new NoImports()));
        var window = new App.Views.NewVmWindow { DataContext = form, Width = 1000, Height = 1080 };
        window.Show();
        await form.LoadAsync();
        await AppActionTests.Until(() => form.Target is not null);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var clusters = window.GetVisualDescendants().OfType<ComboBox>().First();
        var before = clusters.TranslatePoint(default, window);
        Assert.Equal((true, true), (form.IsLoading, form.IsLoadingImages));
        Save("new-vm-loading.png");

        placement.Options.SetResult();
        await AppActionTests.Until(() => form.Library is not null);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Assert.Equal((false, true), (form.IsLoading, form.IsLoadingImages));
        Assert.Equal(before, clusters.TranslatePoint(default, window));

        (window.MinHeight, window.Height) = (0, 420);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var scroller = window.GetVisualDescendants().OfType<ScrollViewer>().Single(v => v.Name == "Scroller");
        placement.Images.SetResult();
        await AppActionTests.Until(() => form.Image is not null);
        Assert.False(form.IsLoadingImages);
        Settle();
        Assert.True(scroller.Extent.Height > scroller.Viewport.Height);
        Assert.Equal(0, scroller.Offset.Y);

        // The keyboard still scrolls to the row it reaches.
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(l => ReferenceEquals(l.ItemsSource, form.Images));
        list.GetRealizedContainers().Last().Focus(Avalonia.Input.NavigationMethod.Directional);
        Settle();
        Assert.True(scroller.Offset.Y > 0);

        // A refresh keeps the choice, and leaving the target ends its reads.
        var image = form.Image!.FileName;
        placement.Images = new();
        form.RefreshImagesCommand.Execute(null);
        Assert.True(form.IsLoadingImages);
        placement.Images.SetResult();
        await AppActionTests.Until(() => !form.IsLoadingImages);
        Assert.Equal(image, form.Image?.FileName);
        placement.Options = new();
        form.TargetIsHost = true;
        Assert.True(form.IsLoading);
        form.Target = null;
        Assert.Equal((false, false), (form.IsLoading, form.IsLoadingImages));
        window.Close();
        return true;

        void Settle()
        {
            for (var i = 0; i < 3; i++)
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
        }

        void Save(string name)
        {
            if (Environment.GetEnvironmentVariable("MM_SNAPSHOT_DIR") is { Length: > 0 } dir)
            {
                Directory.CreateDirectory(dir);
                window.CaptureRenderedFrame()!.Save(Path.Combine(dir, name));
            }
        }
    }, CancellationToken.None);

    [Fact]
    public async Task TheIndicatorsMoveOnlyWhileOn() => await Session.Dispatch(async () =>
    {
        var bar = new App.Controls.ActivityBar { Classes = { "on" } };
        var spinner = new Avalonia.Controls.Shapes.Arc { Classes = { "spinner", "on" } };
        var window = new Window { Content = new StackPanel { Children = { bar, spinner } }, Width = 400, Height = 100 };
        window.Show();
        var phases = new HashSet<double>();
        var angles = new HashSet<Matrix>();
        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(30);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            phases.Add(bar.Phase);
            angles.Add(spinner.RenderTransform?.Value ?? default);
        }

        Assert.True(phases.Count > 3 && angles.Count > 3, $"{phases.Count} phases, {angles.Count} angles");
        Assert.All(phases, p => Assert.InRange(p, 0, 1));
        if (Environment.GetEnvironmentVariable("MM_SNAPSHOT_DIR") is { Length: > 0 } dir)
        {
            window.CaptureRenderedFrame()!.Save(Path.Combine(dir, "indicators.png"));
        }

        bar.Classes.Remove("on");
        spinner.Classes.Remove("on");
        Assert.Equal((false, false), (bar.IsVisible, spinner.IsVisible));
        window.Close();
        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task HostMemoryRefreshesInPlace() => await Session.Dispatch(async () =>
    {
        var sample = new SampleInventory();
        var placement = new SteppedPlacement(sample);
        placement.Images.SetResult();
        var form = new NewVmViewModel(new AppServices(sample, placement, new SimulatedDeployer(sample), new SimulatedVms(sample), new NoImports()));
        var window = new App.Views.NewVmWindow { DataContext = form, Width = 1000, Height = 880 };
        window.Show();
        await form.LoadAsync();
        form.OnHardware = true;
        Settle();

        // The hosts are listed before their memory is known, so nothing moves when it arrives.
        Assert.Equal(["hv01", "hv02"], form.HostMemory.Select(r => r.Name));
        Assert.All(form.HostMemory, r => Assert.True(r.IsWaiting));
        var firmware = window.GetVisualDescendants().OfType<App.Controls.FormSection>().Single(s => s.Header as string == "Firmware");
        var before = firmware.TranslatePoint(default, window);
        Save("memory-loading.png");
        placement.Options.SetResult();
        await AppActionTests.Until(() => form.Image is not null);
        Settle();
        Assert.Equal(before, firmware.TranslatePoint(default, window));
        Assert.Equal(["9 of 64 GB free", "12 of 64 GB free"], form.HostMemory.Select(r => r.Free));
        Assert.Equal("2 min ago", form.MemoryAge);

        form.Spec.VirtualSwitch = "vSwitch-Storage";
        form.Spec.MemoryGb = 16;
        Assert.Equal(("No host has 16 GB free", "No host has 16 GB of memory free, so the VM may not start."), (form.MemoryShort, form.MemoryWarning));
        var rows = form.HostMemory.ToList();
        placement.Options = new();
        form.RefreshMemoryCommand.Execute(null);
        Assert.Equal((true, false, "9 of 64 GB free"), (form.IsReadingMemory, form.IsLoading, form.HostMemory[0].Free));
        Settle();
        Save("memory-refreshing.png");
        placement.Options.SetResult();
        await AppActionTests.Until(() => !form.IsReadingMemory);
        Assert.Equal(rows, form.HostMemory);
        Assert.Equal("vSwitch-Storage", form.Spec.VirtualSwitch);

        placement.Options = new();
        form.RefreshMemoryCommand.Execute(null);
        placement.Options.SetException(new IOException("no route"));
        await AppActionTests.Until(() => !form.IsReadingMemory);
        Assert.Equal(("Couldn't refresh: no route", "9 of 64 GB free"), (form.MemoryReadError, form.HostMemory[0].Free));

        form.CustomizeScheduling = true;
        form.AllowedHosts[0].IsChecked = false;
        Assert.Equal(["hv02"], form.HostMemory.Select(r => r.Name));

        form.OnIdentity = true;
        form.Spec.AssignedId = "web01";
        form.Spec.SecurityTags = "Web";
        Assert.Null(form.TenantError);
        form.OnReview = true;
        Assert.Equal(("Tenant is required.", null, null), (form.TenantError, form.AssignedIdError, form.IdentityError));
        Assert.StartsWith("The tag \"Web\" must be", form.SecurityTagsError);
        foreach (var page in Enum.GetValues<WizardPage>().Where(p => p < WizardPage.Deploy))
        {
            form.EditCommand.Execute(page);
            Settle();
            Save($"page-{page}.png");
        }

        window.Close();
        return true;

        void Settle()
        {
            for (var i = 0; i < 3; i++)
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
        }

        void Save(string name)
        {
            if (Environment.GetEnvironmentVariable("MM_SNAPSHOT_DIR") is { Length: > 0 } dir)
            {
                Directory.CreateDirectory(dir);
                window.CaptureRenderedFrame()!.Save(Path.Combine(dir, name));
            }
        }
    }, CancellationToken.None);

    /// <summary>Two clusters whose libraries hold images of the same names, in another order.</summary>
    private sealed class TwoClusters(IPlacementSource lab) : IPlacementSource
    {
        private static readonly PlacementTarget[] Clusters = [new("cl-a", true, [HostRef.At("a1")]), new("cl-b", true, [HostRef.At("b1")])];

        public Task<IReadOnlyList<PlacementTarget>> GetTargetsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<PlacementTarget>>(Clusters);

        public Task<PlacementOptions> GetOptionsAsync(PlacementTarget target, CancellationToken cancellationToken = default) => Task.FromResult(new PlacementOptions(
            target, [new("C:\\VMs", "NTFS")], ["switch"], [new ImageLibrary(target.Name, "C:\\" + target.Name, target.Name)],
            [new HostMemory(target.Nodes[0], 8L << 30, 16L << 30)], new Dictionary<string, string?>(), DateTimeOffset.UtcNow));

        public Task<HostRef> FindReaderAsync(ImageLibrary library, CancellationToken cancellationToken = default) => lab.FindReaderAsync(library, cancellationToken);

        public Task<IReadOnlyList<ImageInfo>> GetImagesAsync(ImageLibrary library, CancellationToken cancellationToken = default)
        {
            ImageInfo[] images = [new("linux.vhdx", GuestOs.Linux, 1, default, null), new("windows.vhdx", GuestOs.Windows, 1, default, null)];
            return Task.FromResult<IReadOnlyList<ImageInfo>>(images);
        }
    }

    [Fact]
    public async Task AnotherClusterKeepsTheImage() => await Session.Dispatch(async () =>
    {
        var sample = new SampleInventory();
        var form = new NewVmViewModel(new AppServices(sample, new TwoClusters(sample), new SimulatedDeployer(sample), new SimulatedVms(sample), new NoImports()));
        await form.LoadAsync();
        await AppActionTests.Until(() => form.Images.Count == 2);
        form.Image = form.Images[1];
        form.Target = form.Targets[1];
        await AppActionTests.Until(() => form.Images.Count == 2 && form.Image is not null);
        Assert.Equal(("windows.vhdx", GuestOs.Windows), (form.Spec.Image, form.Spec.Os));
        return true;
    }, CancellationToken.None);
}
