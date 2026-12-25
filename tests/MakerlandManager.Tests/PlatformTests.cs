using MakerlandManager.Core.Inventory;
using MakerlandManager.Core.Hosts;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using MakerlandManager.App;
using MakerlandManager.App.Platform;
using MakerlandManager.App.Services;
using MakerlandManager.App.ViewModels;
using MakerlandManager.Core.Ssh;
using MakerlandManager.Tests.Fixtures;

namespace MakerlandManager.Tests;

public sealed class PlatformTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("mm-test-").FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    [Fact]
    public async Task ASecondLaunchCallsTheFirst()
    {
        var name = $"mm-{Guid.NewGuid():N}"[..20];
        var called = new SemaphoreSlim(0);
        using (var first = SingleInstance.Claim(name))
        {
            Assert.NotNull(first);
            first.LaunchedAgain += (_, _) => called.Release();
            for (var i = 0; i < 3; i++)
            {
                Assert.Null(await Task.Run(() => SingleInstance.Claim(name), TestContext.Current.CancellationToken));
                Assert.True(await called.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            }
        }

        using var next = SingleInstance.Claim(name);
        Assert.NotNull(next);
    }

    [Fact]
    public void TheLogKeepsLinesWholeAndSetsALargeFileAside()
    {
        var path = Path.Combine(folder, "app.log");
        File.WriteAllBytes(path, new byte[3 << 20]);
        using (var log = new FileLog(folder))
        {
            log.TraceEvent(null, "app", TraceEventType.Error, 0, "It broke.");
        }

        Assert.True(File.Exists(Path.Combine(folder, "app.previous.log")));
        Assert.Matches(@"^\d{4}-\d\d-\d\d .*Error: 0 : It broke\.\s*$", File.ReadAllText(path));
    }

    [Fact]
    public void ADamagedWindowFileIsIgnored()
    {
        var path = Path.Combine(folder, "window.json");
        File.WriteAllText(path, "{");
        Assert.Null(new WindowMemory(path).Load());
        var place = new WindowPlace(1, 2, 1000, 700, true);
        new WindowMemory(path).Save(place);
        Assert.Equal(place, new WindowMemory(path).Load());
    }

    [Fact]
    public async Task TheMainWindowOpensAtItsLastSizeAndAnotherLaunchOpensAnother() => await Headless.Session.Dispatch(async () =>
    {
        var sample = new SampleInventory();
        var memory = new WindowMemory();
        memory.Save(new WindowPlace(100, 100, 1100, 700, false));
        var windows = new AppWindows(new AppServices(sample, sample, new SimulatedDeployer(sample), new SimulatedVms(sample), new NoImports(), windowMemory: memory));
        var main = windows.OpenMain();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal((1100, 700), (main.ClientSize.Width, main.ClientSize.Height));
        main.Width = 1200;
        Dispatcher.UIThread.RunJobs();
        windows.OpenForLaunch();
        Assert.Equal(2, windows.Open.Count);
        windows.Open[1].Close();
        main.Close();
        Assert.Equal(1200, memory.Load()!.Width);

        main = windows.OpenMain();
        main.WindowState = WindowState.Minimized;
        windows.OpenForLaunch();
        Assert.Equal(WindowState.Minimized, main.WindowState);
        Assert.Equal(new PixelPoint(100, 100), windows.Open[1].Position);
        await Task.Yield();
        return true;
    }, CancellationToken.None);

    private sealed class CountingSignIn : ISignIn
    {
        public int Runs;
        public string Command => "sign-in";

        public Task<SignInResult> RunAsync(CancellationToken cancellationToken = default)
        {
            Runs++;
            return Task.FromResult(new SignInResult(true));
        }
    }

    private sealed class CountingInventory(IInventorySource lab) : IInventorySource
    {
        public int Reads;

        public HostRef Find(string host) => lab.Find(host);

        public InventorySnapshot? GetKnown() => lab.GetKnown();

        public async Task<InventorySnapshot> GetAsync(IProgress<InventoryProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Reads);
            await Task.Delay(100, cancellationToken);
            return await lab.GetAsync(progress, cancellationToken);
        }
    }

    [Theory]
    [InlineData(SshAgentState.NoAgent, 0)]
    [InlineData(SshAgentState.NoKeys, 1)]
    public async Task LaunchSignsInOnlyWhenAnAgentCanHoldTheCertificateAndReadsOnce(SshAgentState state, int runs)
    {
        var sample = new SampleInventory();
        var signIn = new CountingSignIn();
        var inventory = new CountingInventory(sample);
        await using var services = new AppServices(inventory, sample, new SimulatedDeployer(sample), new SimulatedVms(sample), new NoImports(),
            ssh: new SshAccess(signIn, _ => Task.FromResult(new SshAgentStatus(state, 0, []))));
        await services.StartAsync();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal((runs, 1), (signIn.Runs, inventory.Reads));
    }
}
