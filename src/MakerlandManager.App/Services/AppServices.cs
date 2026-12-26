using MakerlandManager.Core.Deployment;
using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Images;
using MakerlandManager.Core.Inventory;
using MakerlandManager.Core.Settings;
using MakerlandManager.Core.Ssh;
using MakerlandManager.Core.Vms;

namespace MakerlandManager.App.Services;

/// <summary>
/// What the whole app shares, whatever windows are open: the composition root. Built once at startup and disposed
/// when the app quits.
/// </summary>
public sealed class AppServices : IAsyncDisposable
{
    private static readonly TimeSpan AgentCheckInterval = TimeSpan.FromSeconds(30);

    private readonly IAsyncDisposable? owned;
    private readonly ITimer agentChecks;
    private string? notice;

    /// <param name="owned">Disposed with the services.</param>
    /// <param name="ssh">The SSH agent and sign-in; by default the real agent, with no sign-in command.</param>
    public AppServices(
        IInventorySource inventory,
        IPlacementSource placement,
        IDeployer deployer,
        IVmControl vms,
        IImageImporter images,
        SettingsStore? settings = null,
        string? notice = null,
        TimeProvider? time = null,
        IAsyncDisposable? owned = null,
        SshAccess? ssh = null,
        FormMemory? formMemory = null,
        WindowMemory? windowMemory = null)
    {
        Inventory = new InventoryStore(inventory);
        Placement = placement;
        Deployer = deployer;
        Settings = settings ?? new SettingsStore(new ClientSettings());
        FormMemory = formMemory ?? new FormMemory();
        WindowMemory = windowMemory ?? new WindowMemory();
        this.notice = notice;
        Time = time ?? TimeProvider.System;
        Ssh = ssh ?? new SshAccess((ISignIn?)null, ct => SshAgent.GetStatusAsync(Time, ct));
        this.owned = owned;
        Deployments = new Deployments(deployer, Jobs, Time);
        JobRunner = new JobRunner(Jobs, Time);
        Imports = new ImageImports(images, placement, JobRunner);
        Vms = new VmActions(vms, inventory, JobRunner);
        Jobs.Finished += (_, _) => _ = RefreshQuietlyAsync();
        Ssh.SignedIn += (_, _) => _ = RefreshQuietlyAsync();
        Inventory.Changed += (_, _) =>
        {
            if (Inventory.Error is SignInRequiredException)
            {
                _ = Ssh.CheckAsync();
            }
        };
        Settings.Changed += (_, _) => (this.notice, SettingsError) = (NoticeFor(Settings.Current), null);
        agentChecks = Time.CreateTimer(_ => _ = Ssh.CheckAsync(), null, AgentCheckInterval, AgentCheckInterval);
    }

    public InventoryStore Inventory { get; }
    public IPlacementSource Placement { get; }
    public IDeployer Deployer { get; }
    public JobList Jobs { get; } = new();
    public Deployments Deployments { get; }
    public JobRunner JobRunner { get; }
    public VmActions Vms { get; }
    public ImageImports Imports { get; }
    public SettingsStore Settings { get; }
    public FormMemory FormMemory { get; }
    public WindowMemory WindowMemory { get; }
    public TimeProvider Time { get; }
    public SshAccess Ssh { get; }

    /// <summary>What's wrong with the settings, if anything.</summary>
    public string? Notice => notice;

    /// <summary>Why the settings file couldn't be read at startup, until settings are saved over it.</summary>
    public string? SettingsError { get; private set; }

    /// <summary>What's running that quitting would stop.</summary>
    public int RunningJobs => Deployments.Running.Count + JobRunner.Count;

    private static string? NoticeFor(ClientSettings settings) =>
        settings.Hosts.Count == 0 ? "Name your Hyper-V hosts in Settings." : null;

    /// <summary>The hosts in settings.json.</summary>
    public static AppServices FromSettings()
    {
        ClientSettings settings;
        string? notice = null;
        try
        {
            settings = ClientSettings.Load() ?? new ClientSettings();
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            (settings, notice) = (new ClientSettings(), e.Message);
        }

        var store = new SettingsStore(settings);
        string? User() => store.Current.UserToSignInAs;
        var ssh = new SshAccess(
            () => store.Current.SignInCommand is { Length: > 0 } command ? new SignInCommand(command) : null,
            ct => SshAgent.GetStatusAsync(null, ct));
        var sessions = new SshHostSessions(User)
        {
            ReadAgent = ct => ssh.CheckAsync().WaitAsync(ct),
            // On Windows the app's console is hidden, so a prompt there would wait unseen until the connection times out.
            AllowPrompts = !OperatingSystem.IsWindows(),
        };
        var pool = new HostPool(sessions);
        var hosts = new HyperVInventory(pool, () => store.Current) { TopologyPath = Path.Combine(ClientSettings.CacheDirectory, "topology.json") };
        return new AppServices(
            hosts, hosts, new HyperVDeployer(sessions), new HyperVVmControl(sessions), new ImageImporter(sessions, new SftpUpload(User)),
            store, notice ?? NoticeFor(settings), null, pool, ssh,
            new FormMemory(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(store.Path))!, "new-vm.yaml")),
            new WindowMemory(Path.Combine(ClientSettings.CacheDirectory, "window.json")))
        {
            CloseSessions = pool.CloseAllAsync,
            SettingsError = notice,
        };
    }

    /// <summary>What the app does as it opens: signs in first if what the agent holds can't reach the hosts, then reads them.</summary>
    public async Task StartAsync()
    {
        await Ssh.CheckAsync();
        if (Ssh.Status?.State != SshAgentState.NoAgent && Ssh.NeedsSignIn && Ssh.CanSignIn)
        {
            await Ssh.SignInAsync();
        }

        // Joins the read that a sign-in starts.
        await QuietlyAsync(Inventory.RefreshAsync());
    }

    private Func<Task> CloseSessions { get; init; } = () => Task.CompletedTask;

    /// <summary>Puts new settings in use: saves them, closes the sessions opened with the old ones, and reads the hosts again.</summary>
    /// <exception cref="IOException">They couldn't be saved.</exception>
    public async Task ApplySettingsAsync(ClientSettings settings)
    {
        Settings.Save(settings);
        await CloseSessions();
        await Ssh.CheckAsync();
        await RefreshQuietlyAsync();
    }

    /// <summary>Stops the deployments and jobs still running, then closes every host session.</summary>
    public async ValueTask DisposeAsync()
    {
        await agentChecks.DisposeAsync();
        Ssh.Dispose();
        await Task.WhenAll(Deployments.StopAllAsync(TimeSpan.FromSeconds(15)), JobRunner.StopAllAsync(TimeSpan.FromSeconds(15)));
        if (owned is not null)
        {
            await owned.DisposeAsync();
        }
    }

    private Task RefreshQuietlyAsync() => QuietlyAsync(Inventory.RefreshAgainAsync());

    private static async Task QuietlyAsync(Task refresh)
    {
        try
        {
            await refresh;
        }
        catch (Exception)
        {
            // Inventory.Error has it, and every window shows it.
        }
    }
}
