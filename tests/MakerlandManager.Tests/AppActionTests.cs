using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MakerlandManager.App;
using MakerlandManager.App.Platform;
using MakerlandManager.App.ViewModels;
using MakerlandManager.App.Views;
using MakerlandManager.Core.Deployment;
using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Inventory;
using MakerlandManager.Core.Settings;
using MakerlandManager.Tests.Fixtures;

namespace MakerlandManager.Tests;

public class AppActionTests
{
    private static HeadlessUnitTestSession Session => Headless.Session;

    private static void Snap(Avalonia.Controls.Window window, string name)
    {
        Dispatcher.UIThread.RunJobs();
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("MM_SNAPSHOT_DIR") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            frame!.Save(Path.Combine(dir, $"{name}.png"));
        }
    }

    internal static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++)
        {
            await Task.Delay(20);
        }

        Assert.True(done());
    }

    private sealed class Answers : IDialogs
    {
        public bool Confirm { get; set; } = true;
        public bool? Disks { get; set; } = false;
        public string? Copied { get; private set; }

        public Task<bool> ConfirmAsync(string heading, string detail, string action, bool danger = false) => Task.FromResult(Confirm);
        public Task<bool?> ConfirmDeleteAsync(string vm, string host) => Task.FromResult(Disks);
        public Task<bool?> AskOutcomeAsync(string vm) => Task.FromResult<bool?>(true);

        public Task CopyAsync(string text)
        {
            Copied = text;
            return Task.CompletedTask;
        }
    }

    private static async Task<(MainViewModel Model, SimulatedVms Vms, Answers Answers)> Main()
    {
        SimulatedVms? vms = null;
        var model = new MainViewModel(SampleLab.Services(0, s => vms = new SimulatedVms(s))) { };
        var answers = new Answers();
        model.Dialogs = answers;
        await model.RefreshAsync();
        return (model, vms!, answers);
    }

    [Fact]
    public async Task ThePowerButtonsFollowTheVmAndRunOneAtATime() => await Session.Dispatch(async () =>
    {
        var (model, vms, _) = await Main();
        model.Selected = model.Vms.Single(v => v.Name == "grafana-old");
        Assert.True(model.StartVmCommand.CanExecute(null));
        Assert.True(model.DeleteVmCommand.CanExecute(null));
        Assert.False(model.ShutDownVmCommand.CanExecute(null));

        var gate = new TaskCompletionSource();
        vms.Gate = gate.Task;
        model.StartVmCommand.Execute(null);
        Assert.False(model.StartVmCommand.CanExecute(null));
        Assert.False(model.DeleteVmCommand.CanExecute(null));
        Assert.True(model.Jobs[0].Running);
        gate.SetResult();

        await Until(() => model.Selected?.IsRunning == true && model.ShutDownVmCommand.CanExecute(null));
        Assert.Equal(["start grafana-old on hv02.lab.example"], vms.Calls);
        Assert.Equal("hv02 · started", model.Jobs[0].Detail);
        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task NothingHappensUnlessConfirmed() => await Session.Dispatch(async () =>
    {
        var (model, vms, answers) = await Main();
        (answers.Confirm, answers.Disks) = (false, null);
        model.Selected = model.Vms.Single(v => v.Name == "dc-01");
        model.ShutDownVmCommand.Execute(null);
        model.RestartVmCommand.Execute(null);
        model.TurnOffVmCommand.Execute(null);
        model.Selected = model.Vms.Single(v => v.Name == "grafana-old");
        model.DeleteVmCommand.Execute(null);
        Assert.Empty(vms.Calls);

        answers.Disks = false;
        model.DeleteVmCommand.Execute(null);
        await Until(() => model.Vms.All(v => v.Name != "grafana-old"));
        Assert.Equal(["delete grafana-old on hv02.lab.example"], vms.Calls);
        Assert.Contains("kept osdisk.vhdx", model.Jobs[0].Detail);
        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task AFailedChangeSaysWhyOnItsJob() => await Session.Dispatch(async () =>
    {
        var (model, vms, answers) = await Main();
        vms.Fails = new HostCommandException("hv01", "Access is denied.");
        model.Selected = model.Vms.Single(v => v.Name == "k8s-w-03");
        model.FinishVmCommand.Execute(null);
        await Until(() => model.Jobs[0].Finished);
        Assert.True(model.Jobs[0].Failed);
        Assert.Contains("Access is denied.", model.Jobs[0].Detail);

        model.CopyIpCommand.Execute(null);
        Assert.Equal("10.20.0.53", answers.Copied);
        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task MenuShortcutsWork() => await Session.Dispatch(async () =>
    {
        var windows = new AppWindows(SampleLab.Services(0));
        var main = windows.OpenMain();
        var model = (MainViewModel)main.DataContext!;
        await model.RefreshAsync();
        Dispatcher.UIThread.RunJobs();
        var modifier = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        main.KeyPress(Key.J, modifier, PhysicalKey.J, null);
        Assert.False(model.ShowJobs);
        Snap(main, "main-no-jobs");
        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task FullScreenIsInTheWindowMenuAndNotTheTitleBar() => await Session.Dispatch(() =>
    {
        var windows = new AppWindows(SampleLab.Services(0));
        var main = windows.OpenMain();
        var row = main.GetVisualDescendants().OfType<Grid>().Single(WindowChrome.GetTitleRow);
        const TitleBarDecorations Usual = TitleBarDecorations.MinimizeButton | TitleBarDecorations.MaximizeButton | TitleBarDecorations.CloseButton;
        Assert.Equal(Usual, WindowDrawnDecorations.GetTitleBarDecorations(main));
        if (!OperatingSystem.IsMacOS())
        {
            main.KeyPress(Key.F11, RawInputModifiers.None, PhysicalKey.F11, null);
            Assert.Equal(WindowState.FullScreen, main.WindowState);
            Assert.Equal(TitleBarDecorations.All, WindowDrawnDecorations.GetTitleBarDecorations(main));
            Assert.Equal(16, row.Margin.Right);
            main.KeyPress(Key.F11, RawInputModifiers.None, PhysicalKey.F11, null);
            Assert.Equal(WindowState.Normal, main.WindowState);
            Assert.Equal(Usual, WindowDrawnDecorations.GetTitleBarDecorations(main));
            Assert.Equal(150, row.Margin.Right);
        }

        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task SettingsAreSavedAndPutInUse() => await Session.Dispatch(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), $"mm-{Guid.NewGuid():N}.json");
        try
        {
            var sample = new SampleInventory();
            var store = new SettingsStore(new ClientSettings { Hosts = ["hv01"], Libraries = [new("images", @"C:\Images", "hv01")] }, path);
            var services = new App.Services.AppServices(sample, sample, new SimulatedDeployer(sample), new SimulatedVms(sample), new NoImports(), store);
            var window = new AppWindows(services).OpenSettings();
            Snap(window, "settings");
            var form = (SettingsViewModel)window.DataContext!;
            form.Hosts = "hv01\nhv02\nHV02\n";
            form.Libraries.Add(new LibraryRow { Name = "half" });
            form.SaveCommand.Execute(null);
            Assert.Contains("half", form.CommandError);
            Assert.False(File.Exists(path));

            form.RemoveLibraryCommand.Execute(form.Libraries[^1]);
            form.SaveCommand.Execute(null);
            Assert.False(window.IsVisible);
            Assert.Equal(["hv01", "hv02"], ClientSettings.Load(path)!.Hosts);
            Assert.Equal(["hv01", "hv02"], store.Current.Hosts);
            await Task.Yield();
            return true;
        }
        finally
        {
            File.Delete(path);
        }
    }, CancellationToken.None);

    private sealed class FailingDeployer : IDeployer
    {
        public Task<string> CheckAsync(DeployRequest request, CancellationToken cancellationToken = default) =>
            Task.FromException<string>(new InvalidOperationException("hv02 has no virtual switch named X."));

        public Task<DeployResult> DeployAsync(DeployRequest request, IProgress<StepUpdate> progress, CancellationToken cancellationToken = default) =>
            Task.FromException<DeployResult>(new DeployException(DeployStep.CheckTarget, "No."));
    }

    [Fact]
    public async Task AFailedDeploymentGoesBackToTheForm() => await Session.Dispatch(async () =>
    {
        var sample = new SampleInventory();
        var services = new App.Services.AppServices(sample, sample, new FailingDeployer(), new SimulatedVms(sample), new NoImports());
        var form = new NewVmViewModel(services);
        await form.LoadAsync();
        await Until(() => form.Image is not null);
        form.Spec.Name = "web01";
        form.Spec.Tenant = "acme";
        form.Spec.VmHome = @"C:\ClusterStorage\Volume2\VMs\Web";
        form.AdminPassword = form.ConfirmPassword = "x";
        form.ReviewCommand.Execute(null);
        await Until(() => form.HostCheckFailed);
        Assert.Contains("no virtual switch", form.HostCheck);

        form.CreateCommand.Execute(null);
        await Until(() => form.DeployFailed);
        var again = NewVmViewModel.Showing(services, form.Deployment!);
        form.BackToFormCommand.Execute(null);
        Assert.True(form.IsWizard);
        Assert.Equal(("web01", "x", @"C:\ClusterStorage\Volume2\VMs\Web"), (form.Spec.Name, form.AdminPassword, form.Spec.VmHome));

        again.BackToFormCommand.Execute(null);
        await Until(() => again.Image is not null);
        Assert.Equal(("web01", "lab-cl01", @"C:\ClusterStorage\Volume2\VMs\Web"), (again.Spec.Name, again.Spec.Target.Name, again.Spec.VmHome));

        // The next form starts from what this one used, less what's the VM's own.
        var next = new NewVmViewModel(services);
        await next.LoadAsync();
        await Until(() => next.Image is not null);
        Assert.Equal(("", "", "acme", @"C:\ClusterStorage\Volume2\VMs\Web"), (next.Spec.Name, next.Spec.AssignedId, next.Spec.Tenant, next.Spec.VmHome));
        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task ASpecOpensWithItsPlacement() => await Session.Dispatch(async () =>
    {
        var form = new NewVmViewModel(SampleLab.Services(0));
        await form.LoadAsync();
        var spec = FirstBootTests.Linux();
        (spec.Target, spec.VmHome, spec.Library, spec.Image, spec.VirtualSwitch) = (VmTarget.OnHost("hv-edge"), @"D:\VMs", @"D:\Images", "debian-13-2611.vhdx", "vSwitch-External");
        await form.OpenSpecAsync(SpecFile.Write(spec));
        await Until(() => form.Image is not null);
        Assert.Equal(SpecFile.Write(spec), SpecFile.Write(form.Spec));

        // What the target lacks is left for the user to choose, never swapped for something else.
        (spec.Library, spec.VirtualSwitch, spec.Image) = (@"D:\Images\", "vSwitch-Gone", "gone.vhdx");
        await form.OpenSpecAsync(SpecFile.Write(spec));
        await Until(() => form.CommandError?.Contains("gone.vhdx") == true);
        Assert.Equal((@"D:\Images", "", "", GuestOs.Linux), (form.Spec.Library, form.Spec.VirtualSwitch, form.Spec.Image, form.Spec.Os));

        // A node that's down is still shown, and the affinity survives opening and saving.
        const string Pinned = "target:\n  cluster: lab-cl01\n  affinity:\n    allowed-hosts:\n    - hv01\n    - hv09\n    preferred-hosts:\n    - hv09\n";
        await form.OpenSpecAsync("name: a\n" + Pinned);
        Assert.Equal(("hv01, hv09", "hv09"), (string.Join(", ", form.AllowedHosts.Where(n => n.IsChecked).Select(n => n.Name)), form.PreferredHosts.Single(n => n.IsChecked).Name));
        Assert.True(form.CustomizeScheduling);
        Assert.Contains(Pinned, form.SpecYaml);

        await form.OpenSpecAsync("name: a\ntarget:\n  host: hv-edge.lab.example\n");
        Assert.Equal(("hv-edge", false), (form.Target?.Name, form.TargetIsCluster));
        Assert.Empty(form.AllowedHosts);
        Assert.False(form.CustomizeScheduling);
        await form.OpenSpecAsync("name: a\ntarget:\n  cluster: gone-cl\n");
        Assert.Null(form.Target);
        Assert.Equal(("", true), (form.Spec.Target.Name, form.TargetIsCluster));
        Assert.Contains("gone-cl", form.CommandError);

        await form.OpenSpecAsync("nonsense: true");
        Assert.True(form.HasCommandError);
        Assert.Contains("@'\nname: a", form.MmCommandLine(powerShell: true));
        return true;
    }, CancellationToken.None);
}
