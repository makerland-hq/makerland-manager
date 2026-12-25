using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Avalonia.Headless;
using MakerlandManager.App.ViewModels;
using MakerlandManager.App.Views;
using MakerlandManager.Tests.Fixtures;
using MakerlandManager.Core.Deployment;
using MakerlandManager.Core.Inventory;

namespace MakerlandManager.Tests;

public class NewVmTests
{
    private static HeadlessUnitTestSession Session => Headless.Session;

    private static async Task<(MainViewModel Main, NewVmViewModel Form)> Filled()
    {
        var windows = new App.AppWindows(SampleLab.Services(pace: 0));
        var mainWindow = windows.OpenMain();
        var main = (MainViewModel)mainWindow.DataContext!;
        await main.RefreshAsync();
        var form = (NewVmViewModel)windows.OpenNewVm(mainWindow).DataContext!;
        await form.LoadAsync();
        await AppActionTests.Until(() => form.Image is not null);

        form.Spec.Name = "k8s-w-05";
        form.Spec.StaticIPv4 = true;
        form.Spec.Address = "10.20.0.55";
        form.Spec.Gateway = "10.20.0.1";
        form.Spec.Dns = "10.20.0.10";
        form.Spec.SearchDomain = "lab.example";
        form.Spec.VlanId = 20;
        form.Spec.ProcessorCount = 8;
        form.Spec.MemoryGb = 16;
        form.Spec.Tenant = "acme";
        form.Spec.SecurityTags = "web backup";
        form.Spec.AdminUser = "alex";
        form.AdminPassword = form.ConfirmPassword = "correct horse";
        return (main, form);
    }

    [Fact]
    public async Task AClearedNumberIsAProblemOnItsFieldNotAnException() => await Headless.Session.Dispatch(async () =>
    {
        var (_, form) = await Filled();
        var window = new NewVmWindow { DataContext = form, Width = 1000, Height = 880 };
        window.Show();
        form.ReviewCommand.Execute(null);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Empty(form.Problems);

        (string Text, Func<string?> Error, Func<int?> Value)[] fields =
        [
            ("20", () => form.VlanError, () => form.Spec.VlanId),
            ("8", () => form.ProcessorError, () => form.Spec.ProcessorCount),
            ("16", () => form.MemoryError, () => form.Spec.MemoryGb),
            ("24", () => form.AddressError, () => form.Spec.PrefixLength),
        ];
        foreach (var (text, error, value) in fields)
        {
            var box = window.GetLogicalDescendants().OfType<Avalonia.Controls.TextBox>().Single(b => b.Text == text);
            foreach (var bad in new[] { "", "4x", "99999999999" })
            {
                box.Text = bad;
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.Equal((bad, 0), (box.Text, value()));
                Assert.False(Avalonia.Controls.DataValidationErrors.GetHasErrors(box));
                Assert.Contains("must be 1 to", error());
                Assert.True(form.UseVlan);
            }

            box.Text = text;
            Assert.Equal(int.Parse(text, System.Globalization.CultureInfo.InvariantCulture), value());
            Assert.Null(error());
        }

        // A number set by the form still reaches the box.
        var vlan = window.GetLogicalDescendants().OfType<Avalonia.Controls.TextBox>().Single(b => b.Text == "20");
        vlan.Text = "";
        form.UseVlan = false;
        form.UseVlan = true;
        Assert.Equal(("1", 1), (vlan.Text, form.Spec.VlanId));
        window.Close();
        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task AFilledFormDeploysAndShowsUpInTheInventory() => await Session.Dispatch(async () =>
    {
        var (main, form) = await Filled();
        Assert.Equal("k8s-w-05", form.Spec.AssignedId);
        Assert.Equal("ubuntu-24.04-2612.vhdx", form.Spec.Image);
        Assert.Equal(@"C:\ClusterStorage\Volume1\Images", form.Spec.Library);

        form.ReviewCommand.Execute(null);
        Assert.Empty(form.Problems);
        Assert.Contains("mm vm create --spec - <<'EOF'", form.MmCommandLine(powerShell: false));
        Assert.DoesNotContain("correct horse", form.MmCommand + form.NotesPreview);

        form.CreateCommand.Execute(null);
        for (var i = 0; i < 100 && !form.DeployComplete; i++)
        {
            await Task.Delay(20);
        }

        Assert.True(form.DeployComplete, form.DeployError);
        Assert.True(form.Steps.All(s => s.State == StepState.Done), string.Join(", ", form.Steps.Select(s => $"{s.Step}={s.State}")));
        Assert.Contains(DeployStep.AddToCluster, form.Steps.Select(s => s.Step));

        var job = main.Jobs[0];
        Assert.Equal("Create k8s-w-05", job.Title);
        Assert.True(job.Finished);
        Assert.Same(form.Deployment, job.Deployment);

        await main.ShowVmAsync("k8s-w-05");
        Assert.Equal(Provisioning.Complete, main.Selected!.Vm.Provisioning);
        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task ADeploymentOutlivesItsWindow() => await Session.Dispatch(async () =>
    {
        var services = SampleLab.Services(pace: 0.05);
        var windows = new App.AppWindows(services);
        var main = windows.OpenMain();
        var window = windows.OpenNewVm(main);
        var form = (NewVmViewModel)window.DataContext!;
        await form.LoadAsync();
        await AppActionTests.Until(() => form.Image is not null);
        form.Spec.Name = "k8s-w-06";
        form.Spec.Tenant = "acme";
        form.AdminPassword = form.ConfirmPassword = "correct horse";
        form.ReviewCommand.Execute(null);
        form.CreateCommand.Execute(null);
        var deployment = Assert.Single(services.Deployments.Running);

        window.Close();
        Assert.True(deployment.IsRunning);

        var again = (NewVmViewModel)windows.ShowDeployment(deployment).DataContext!;
        Assert.Same(deployment, again.Deployment);
        Assert.True(again.IsDeploy);
        Assert.Same(windows.ShowDeployment(deployment), windows.Open.OfType<NewVmWindow>().Single());

        await services.Deployments.StopAllAsync(TimeSpan.FromSeconds(5));
        Assert.True(deployment.Canceled);
        Assert.Empty(services.Deployments.Running);
        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task ChangingTheTargetDropsWhatWasReadForTheLastOne() => await Session.Dispatch(async () =>
    {
        var (_, form) = await Filled();
        var before = form.Spec.VmHome;
        Assert.NotEmpty(before);

        form.TargetIsHost = true;
        form.Target = form.Targets.Single(t => t.Name == "hv-edge");
        Assert.False(form.CreateCommand.CanExecute(null));

        await AppActionTests.Until(() => form.Image is not null);
        Assert.Equal(@"D:\VMs", form.Spec.VmHome);
        Assert.Equal("vSwitch-External", form.Spec.VirtualSwitch);
        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task ProblemsWaitForReview() => await Session.Dispatch(async () =>
    {
        var (_, form) = await Filled();
        form.Spec.Gateway = "10.99.0.1";
        Assert.Null(form.GatewayError);

        form.ReviewCommand.Execute(null);
        Assert.NotNull(form.GatewayError);
        Assert.False(form.CreateCommand.CanExecute(null));
        return true;
    }, CancellationToken.None);

    /// <summary>Set MM_SNAPSHOT_DIR to keep a frame of every page, for comparing with the design.</summary>
    [Fact]
    public async Task RendersEveryPage() => await Session.Dispatch(async () =>
    {
        var (_, form) = await Filled();
        var window = new NewVmWindow { DataContext = form, Width = 1000, Height = 1140 };
        window.Show();
        var dir = Environment.GetEnvironmentVariable("MM_SNAPSHOT_DIR");

        void Snap(string name)
        {
            var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            if (dir is { Length: > 0 })
            {
                Directory.CreateDirectory(dir);
                frame!.Save(Path.Combine(dir, $"newvm-{name}.png"));
            }
        }

        foreach (var page in new[] { WizardPage.Basics, WizardPage.Hardware, WizardPage.Networking, WizardPage.Identity, WizardPage.Provisioning, WizardPage.Review })
        {
            form.EditCommand.Execute(page);
            Snap(page.ToString().ToLowerInvariant());
        }

        form.CreateCommand.Execute(null);
        for (var i = 0; i < 100 && !form.DeployComplete; i++)
        {
            await Task.Delay(20);
        }

        Snap("deployed");
        window.Close();
        return true;
    }, CancellationToken.None);
}

public class WindowTests
{
    [Fact]
    public async Task WindowsShareTheServicesAndNewVmWindowsStandAlone() => await Headless.Session.Dispatch(async () =>
    {
        var services = SampleLab.Services(pace: 0);
        var windows = new App.AppWindows(services);
        var first = windows.OpenMain();
        await services.Inventory.RefreshAsync();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        var second = windows.OpenMain(first);
        var a = windows.OpenNewVm(first);
        var b = windows.OpenNewVm(second);

        Assert.Equal(4, windows.Open.Count);
        Assert.Null(a.Owner);
        Assert.Null(b.Owner);
        Assert.NotSame(a.DataContext, b.DataContext);
        Assert.Equal(((MainViewModel)first.DataContext!).Vms.Count, ((MainViewModel)second.DataContext!).Vms.Count);

        first.Close();
        Assert.Equal(3, windows.Open.Count);
        Assert.True(a.IsVisible);
        return true;
    }, CancellationToken.None);
}

public class TargetChoiceTests
{
    [Fact]
    public async Task TheTargetListShowsOnlyTheKindChosen() => await Headless.Session.Dispatch(async () =>
    {
        var services = SampleLab.Services(pace: 0);
        var form = new NewVmViewModel(services);
        await form.LoadAsync();

        Assert.True(form.TargetIsCluster);
        Assert.All(form.Targets, t => Assert.True(t.IsCluster));
        Assert.True(form.IsClusterTarget);

        await AppActionTests.Until(() => form.Image is not null);
        Assert.False(form.CustomizeScheduling);
        form.CustomizeScheduling = true;
        Assert.Equal(("2 Selected", "0 Selected"), (form.AllowedSummary, form.PreferredSummary));
        form.PreferredHosts[1].IsChecked = true;
        form.PreferredHosts[0].IsChecked = true;
        Assert.Equal(["hv02", "hv01"], form.Spec.Target.PreferredHosts);
        Assert.Empty(form.Spec.Target.AllowedHosts);

        // A host that's no longer allowed is no longer preferred, and the last one allowed stays.
        form.AllowedHosts[0].IsChecked = false;
        Assert.Equal("lab-cl01; only on hv02; prefers hv02", form.Spec.Target.ToString());
        Assert.Equal((false, false), (form.PreferredHosts[0].IsEnabled, form.AllowedHosts[1].IsEnabled));

        form.CustomizeScheduling = false;
        Assert.Null(form.Spec.Target.Affinity);
        form.CustomizeScheduling = true;
        Assert.Equal("lab-cl01; only on hv02; prefers hv02", form.Spec.Target.ToString());

        form.TargetIsHost = true;
        Assert.Null(form.Spec.Target.Affinity);
        Assert.NotEmpty(form.Targets);
        Assert.All(form.Targets, t => Assert.False(t.IsCluster));
        Assert.Equal(("Host", form.Targets[0].Name), (form.TargetHeader, form.Spec.Target.Host));

        if (Environment.GetEnvironmentVariable("MM_SNAPSHOT_DIR") is { Length: > 0 } dir)
        {
            form.TargetIsCluster = true;
            await AppActionTests.Until(() => form.Image is not null);
            form.CustomizeScheduling = true;
            form.PreferredHosts[1].IsChecked = true;
            form.PreferredHosts[0].IsChecked = true;
            var window = new NewVmWindow { DataContext = form, Width = 1000, Height = 880 };
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Directory.CreateDirectory(dir);
            window.CaptureRenderedFrame()!.Save(Path.Combine(dir, "new-vm-target.png"));
            var preferred = window.GetVisualDescendants().OfType<Avalonia.Controls.Button>().Last(b => b.Classes.Contains("select"));
            preferred.Flyout!.ShowAt(preferred);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.CaptureRenderedFrame()!.Save(Path.Combine(dir, "new-vm-target-open.png"));
            Avalonia.Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.CaptureRenderedFrame()!.Save(Path.Combine(dir, "new-vm-target-light.png"));
            Avalonia.Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
            window.Close();
        }

        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task TheVmHomeIsTypedOrPicked() => await Headless.Session.Dispatch(async () =>
    {
        var form = new NewVmViewModel(SampleLab.Services(pace: 0));
        var window = new NewVmWindow { DataContext = form, Width = 1000, Height = 880 };
        window.Show();
        await form.LoadAsync();
        await AppActionTests.Until(() => form.Image is not null);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var home = window.GetVisualDescendants().OfType<Avalonia.Controls.ComboBox>().Single(c => c.IsEditable);
        Assert.Equal((form.VmHomes[0].Path, form.VmHomes[0].Path), (home.Text, form.Spec.VmHome));

        // The same volume can be picked again after the path is changed.
        home.Text = form.VmHomes[0].Path + @"\Web";
        Assert.Equal(form.VmHomes[0].Path + @"\Web", form.Spec.VmHome);
        home.SelectedItem = form.VmHomes[0];
        Assert.Equal(form.VmHomes[0].Path, form.Spec.VmHome);
        home.Text = @"C:\Cluste";
        home.SelectedItem = form.VmHomes[0];
        Assert.Equal(form.VmHomes[0].Path, form.Spec.VmHome);

        // Another target brings its own.
        form.TargetIsHost = true;
        form.Target = form.Targets.Single(t => t.Name == "hv-edge");
        await AppActionTests.Until(() => form.Image is not null);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal((@"D:\VMs", @"D:\VMs"), (home.Text, form.Spec.VmHome));
        form.TargetIsCluster = true;
        await AppActionTests.Until(() => form.Image is not null);

        if (Environment.GetEnvironmentVariable("MM_SNAPSHOT_DIR") is { Length: > 0 } dir)
        {
            window.UpdateLayout();
            Avalonia.Controls.ControlExtensions.BringIntoView(home);
            window.CaptureRenderedFrame();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Directory.CreateDirectory(dir);
            window.CaptureRenderedFrame()!.Save(Path.Combine(dir, "new-vm-home-closed.png"));
            home.IsDropDownOpen = true;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Directory.CreateDirectory(dir);
            window.CaptureRenderedFrame()!.Save(Path.Combine(dir, "new-vm-home.png"));
        }

        window.Close();
        return true;
    }, CancellationToken.None);
}
