using Avalonia.Headless;
using Avalonia.VisualTree;
using MakerlandManager.App.Services;
using MakerlandManager.App.ViewModels;
using MakerlandManager.Core.Inventory;
using MakerlandManager.Core.Ssh;
using MakerlandManager.Tests.Fixtures;

namespace MakerlandManager.Tests;

public class SignInCommandTests
{
    [Fact]
    public void SplitsOnSpacesAndKeepsQuotedWordsWhole() =>
        Assert.Equal(["step", "ssh", "login", "me@example.com", "--set", "a b", ""],
            SignInCommand.Split("  step ssh login me@example.com --set \"a b\" ''"));

    [Fact]
    public async Task ReportsWhatAFailedCommandLastSaid()
    {
        var result = await new SignInCommand("sh -c 'echo working; echo \"no provisioner named sso\" >&2; exit 3'").RunAsync(TestContext.Current.CancellationToken);
        Assert.Equal(new SignInResult(false, "no provisioner named sso"), result);
    }

    [Fact]
    public async Task SucceedsWhenTheCommandDoes() =>
        Assert.True((await new SignInCommand("true").RunAsync(TestContext.Current.CancellationToken)).Succeeded);

    [Fact]
    public async Task StopsACommandThatNeverFinishes()
    {
        var result = await new SignInCommand("sleep 30") { Timeout = TimeSpan.FromMilliseconds(200) }.RunAsync(TestContext.Current.CancellationToken);
        Assert.False(result.Succeeded);
        Assert.StartsWith("Sign-in didn't finish", result.Error);
    }
}

public class SshAccessTests
{
    private static readonly SshAgentStatus SignedOut = new(SshAgentState.NoKeys, 0, []);

    private static readonly SshAgentStatus SignedIn = new(SshAgentState.CertificateValid, 1,
        [new SshCertificate("me@example.com", ["me"], DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(7), "ECDSA SHA256:def")]);

    /// <summary>Puts a certificate in a pretend agent when the test lets it finish.</summary>
    private sealed class FakeSignIn : ISignIn
    {
        public SshAgentStatus Agent { get; set; } = SignedOut;
        public int Runs;
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Command => "sign-me-in";

        public async Task<SignInResult> RunAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Runs);
            await Finish.Task;
            Agent = SignedIn;
            return new SignInResult(true);
        }
    }

    [Fact]
    public async Task SignInsAskedForTogetherShareOneRun()
    {
        var signIn = new FakeSignIn();
        var ssh = new SshAccess(signIn, _ => Task.FromResult(signIn.Agent));
        var signedIn = 0;
        ssh.SignedIn += (_, _) => Interlocked.Increment(ref signedIn);

        var first = ssh.SignInAsync();
        var second = ssh.SignInAsync();
        Assert.True(ssh.IsSigningIn);
        signIn.Finish.SetResult();

        Assert.True((await first).Succeeded);
        Assert.Same(await first, await second);
        Assert.Equal((1, 1, false, false), (signIn.Runs, signedIn, ssh.IsSigningIn, ssh.NeedsSignIn));
    }

    [Fact]
    public async Task TheAppSignsInAtLaunchWhenTheAgentHasNoCertificateThenReads() => await Headless.Session.Dispatch(async () =>
    {
        var signIn = new FakeSignIn();
        signIn.Finish.SetResult();
        var sample = new SampleInventory();
        var services = new AppServices(sample, sample, new SimulatedDeployer(sample), new SimulatedVms(sample), new NoImports(),
            ssh: new SshAccess(signIn, _ => Task.FromResult(signIn.Agent)));
        var model = new MainViewModel(services);

        await services.StartAsync();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Assert.Equal(1, signIn.Runs);
        Assert.NotNull(services.Inventory.Current);
        Assert.Equal(("Signed in", "me", "ECDSA SHA256:def", true), (model.AgentSummary, model.CertificatePrincipals, model.CertificateIssuer, model.AgentOk));
        Assert.StartsWith("Cert valid 6 h", model.AgentText);
        Assert.Equal("Sign in again", model.SignInLabel);

        if (Environment.GetEnvironmentVariable("MM_SNAPSHOT_DIR") is { Length: > 0 } dir)
        {
            var window = new App.Views.MainWindow { DataContext = model, Width = 1440, Height = 900 };
            window.Show();
            var chip = window.GetVisualDescendants().OfType<Avalonia.Controls.Button>().Single(b => b.Flyout is not null);
            chip.Flyout!.ShowAt(chip);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Directory.CreateDirectory(dir);
            window.CaptureRenderedFrame()!.Save(Path.Combine(dir, "ssh-status.png"));
            window.Close();
        }

        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task TheAppDoesNotSignInWhenTheAgentIsFine()
    {
        var signIn = new FakeSignIn { Agent = SignedIn };
        var sample = new SampleInventory();
        var services = new AppServices(sample, sample, new SimulatedDeployer(sample), new SimulatedVms(sample), new NoImports(), ssh: new SshAccess(signIn, _ => Task.FromResult(signIn.Agent)));
        await services.StartAsync();
        Assert.Equal(0, signIn.Runs);
    }

    [Fact]
    public async Task ChecksAskedForTogetherReadTheAgentOnce()
    {
        var reads = 0;
        var release = new TaskCompletionSource();
        var ssh = new SshAccess((ISignIn?)null, async _ =>
        {
            Interlocked.Increment(ref reads);
            await release.Task;
            return new SshAgentStatus(SshAgentState.KeysOnly, 1, []);
        });

        var checks = Enumerable.Range(0, 5).Select(_ => ssh.CheckAsync()).ToList();
        release.SetResult();
        await Task.WhenAll(checks);

        Assert.Equal(1, reads);
        await ssh.CheckAsync();
        Assert.Equal(2, reads);
    }
}
