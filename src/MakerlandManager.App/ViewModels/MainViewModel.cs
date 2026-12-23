using System.Collections.ObjectModel;
using Avalonia.Threading;
using MakerlandManager.App.Services;
using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Inventory;
using MakerlandManager.Core.Ssh;

namespace MakerlandManager.App.ViewModels;

public enum VmFilter
{
    All,
    Running,
    Off,
    NeedsAttention,
}

/// <summary>What the table shows: every VM, or those of one cluster or one host.</summary>
public sealed record VmScope(string? Cluster = null, string? Host = null)
{
    public static readonly VmScope All = new();

    public bool Contains(VmSummary vm) =>
        (Cluster is null || string.Equals(vm.Cluster, Cluster, StringComparison.OrdinalIgnoreCase))
        && (Host is null || string.Equals(vm.Host, Host, StringComparison.OrdinalIgnoreCase));
}

public abstract class NavItem(VmScope scope) : ViewModelBase
{
    private bool isSelected;

    public VmScope Scope { get; } = scope;

    public bool IsSelected
    {
        get => isSelected;
        set => Set(ref isSelected, value);
    }
}

/// <param name="pending">Not read yet: the app has just opened and this host hasn't answered.</param>
public sealed class NavHost(string name, bool online, int vmCount, bool pending = false, string? error = null)
    : NavItem(new VmScope(Host: name))
{
    public string Name => name;
    public bool Online => online;
    public int VmCount => vmCount;
    public bool Pending => pending;
    public string? Error => error;
    public string Count => Pending ? "" : Online ? VmCount.ToString() : "offline";
    public bool IsUp => Online && !Pending;
    public bool IsDown => !Online && !Pending;
}

public sealed class NavCluster(string name, int vmCount, IReadOnlyList<NavHost> nodes) : NavItem(new VmScope(Cluster: name))
{
    public string Name => name;
    public int VmCount => vmCount;
    public string Count => nodes.Count > 0 && nodes.All(n => n.Pending) ? "" : vmCount.ToString();
    public IReadOnlyList<NavHost> Nodes => nodes;
}


/// <summary>One window's view of the app's services. It holds only view state; dispose it when its window closes.</summary>
public sealed class MainViewModel : ViewModelBase, IDisposable
{
    private readonly AppServices services;
    private readonly Action<Action> post;
    private readonly TimeProvider time;
    private InventorySnapshot? snapshot;
    private VmFilter filter;
    private VmScope scope = VmScope.All;
    private VmSort sort = new();
    private VmRowViewModel? selected;
    private string search = "";

    /// <param name="post">Runs an action on the UI thread; the dispatcher's by default.</param>
    public MainViewModel(AppServices services, Action<Action>? post = null)
    {
        this.services = services;
        this.post = post ?? (a => Dispatcher.UIThread.Post(a));
        time = services.Time;
        RefreshCommand = Command(_ =>
        {
            CommandError = null;
            return RefreshAsync();
        });
        CloseDetailsCommand = Command(() => Selected = null);
        ClearFinishedCommand = Command(services.Jobs.ClearFinished);
        SignInCommand = Command(_ => services.Ssh.SignInAsync(), _ => !services.Ssh.IsSigningIn);
        services.Ssh.Changed += OnSshChanged;
        services.Vms.Changed += OnVmActionsChanged;
        StartVmCommand = VmCommand(vm => vm.State != VmState.Running, services.Vms.StartAsync);
        ShutDownVmCommand = VmCommand(vm => vm.State == VmState.Running, vm =>
            ConfirmThenAsync($"Shut down {vm.Name}?", "The operating system will be asked to shut down normally.", "Shut down", () => services.Vms.ShutDownAsync(vm)));
        RestartVmCommand = VmCommand(vm => vm.State == VmState.Running, vm =>
            ConfirmThenAsync($"Restart {vm.Name}?", "The operating system will be asked to restart normally.", "Restart", () => services.Vms.RestartAsync(vm)));
        TurnOffVmCommand = VmCommand(vm => vm.State != VmState.Off, vm =>
            ConfirmThenAsync($"Turn off {vm.Name}?", "The VM will lose power immediately, without shutting down first. Unsaved data may be lost.", "Turn off", () => services.Vms.TurnOffAsync(vm), danger: true));
        DeleteVmCommand = VmCommand(vm => vm.State == VmState.Off, async vm =>
        {
            if (Dialogs is not null && await Dialogs.ConfirmDeleteAsync(vm.Name, vm.Host) is { } disks)
            {
                _ = services.Vms.DeleteAsync(vm, disks);
            }
        });
        FinishVmCommand = VmCommand(vm => vm.Provisioning == Provisioning.Pending, async vm =>
        {
            if (Dialogs is not null && await Dialogs.AskOutcomeAsync(vm.Name) is { } succeeded)
            {
                _ = services.Vms.FinishProvisioningAsync(vm, succeeded);
            }
        });
        CopyIpCommand = Command(_ => Dialogs?.CopyAsync(Selected!.Vm.IPv4!) ?? Task.CompletedTask, _ => Selected?.HasIPv4 == true);
        CopyMmCommand = Command(_ => Dialogs?.CopyAsync(Selected!.Command) ?? Task.CompletedTask, _ => HasSelection);
        ToggleJobsCommand = Command(() => ShowJobs = !ShowJobs);
        jobCount = services.Jobs.Items.Count;
        SortCommand = Command(column => { Sort = Sort.By(column is VmColumn c ? c : Enum.Parse<VmColumn>((string)column!)); return Task.CompletedTask; });
        Headers.Show(sort);
        SelectScopeCommand = Command(item => { Scope = (item as NavItem)?.Scope ?? VmScope.All; return Task.CompletedTask; });
        services.Inventory.Changed += OnInventoryChanged;
        services.Inventory.ProgressChanged += OnProgressChanged;
        services.Jobs.Changed += OnJobsChanged;
        Apply();
    }

    public ObservableCollection<NavCluster> Clusters { get; } = [];
    public ObservableCollection<NavHost> StandaloneHosts { get; } = [];
    public ObservableCollection<ImageLibrary> Libraries { get; } = [];
    public ObservableCollection<VmRowViewModel> Vms { get; } = [];
    public ObservableCollection<JobViewModel> Jobs => services.Jobs.Items;

    /// <summary>The window the model is in, once it has one.</summary>
    public IDialogs? Dialogs { get; set; }

    // These act on the VM selected.
    public RelayCommand StartVmCommand { get; }
    public RelayCommand ShutDownVmCommand { get; }
    public RelayCommand RestartVmCommand { get; }
    public RelayCommand TurnOffVmCommand { get; }
    public RelayCommand DeleteVmCommand { get; }
    public RelayCommand FinishVmCommand { get; }
    public RelayCommand CopyIpCommand { get; }
    public RelayCommand CopyMmCommand { get; }

    public RelayCommand ToggleJobsCommand { get; }

    private bool showJobs = true;
    private int jobCount;

    public bool ShowJobs
    {
        get => showJobs;
        set => Set(ref showJobs, value);
    }

    private RelayCommand VmCommand(Func<VmSummary, bool> can, Func<VmSummary, Task> run) => Command(
        _ => Selected is { } row ? run(row.Vm) : Task.CompletedTask,
        _ => Selected is { } row && !services.Vms.IsBusy(row.Vm) && can(row.Vm));

    private async Task ConfirmThenAsync(string heading, string detail, string action, Func<Task> run, bool danger = false)
    {
        if (Dialogs is not null && await Dialogs.ConfirmAsync(heading, detail, action, danger))
        {
            // The job says how it goes; the command is done once it's begun.
            _ = run();
        }
    }

    private void OnVmActionsChanged(object? sender, EventArgs e) => RaiseVmCommands();

    private void RaiseVmCommands()
    {
        foreach (var command in (RelayCommand[])[StartVmCommand, ShutDownVmCommand, RestartVmCommand, TurnOffVmCommand, DeleteVmCommand, FinishVmCommand, CopyIpCommand, CopyMmCommand])
        {
            command.RaiseCanExecuteChanged();
        }
    }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand CloseDetailsCommand { get; }
    public RelayCommand ClearFinishedCommand { get; }

    /// <summary>Shows the scope of the sidebar item it's given, or everything (home, with nothing selected) for null.</summary>
    public RelayCommand SelectScopeCommand { get; }

    /// <summary>Sorts the table by the column it's given, by name or <see cref="VmColumn"/>.</summary>
    public RelayCommand SortCommand { get; }

    public ColumnHeaders Headers { get; } = new();

    public VmSort Sort
    {
        get => sort;
        set
        {
            if (Set(ref sort, value))
            {
                Headers.Show(value);
                ApplyFilter();
            }
        }
    }

    public bool HasStandaloneHosts => StandaloneHosts.Count > 0;

    public VmScope Scope
    {
        get => scope;
        set
        {
            if (Set(ref scope, value))
            {
                MarkScope();
                ApplyFilter();
                RaiseCounts();
            }
        }
    }

    public string ScopeName => Scope.Host ?? Scope.Cluster ?? "All clusters";

    public string WindowTitle => $"{ScopeName} – Makerland Manager";

    /// <summary>A refresh is running.</summary>
    public bool IsRefreshing => services.Inventory.Progress is not null;

    private bool NoHosts => snapshot is { Clusters.Count: 0, StandaloneHosts.Count: 0 };

    /// <summary>The table gives way to a panel until the first read finishes, and while there are no hosts.</summary>
    public bool ShowPanel => snapshot is null || NoHosts;

    public bool ShowTable => !ShowPanel;

    public string LoadingTitle =>
        Ssh.IsSigningIn ? "Signing in"
        : IsRefreshing ? "Refreshing hosts"
        : services.Inventory.Error is SignInRequiredException ? "Sign in to reach the hosts"
        : services.Inventory.Error is not null ? "Couldn't read the hosts"
        : NoHosts ? "No hosts yet"
        : "";

    public string LoadingDetail => Ssh.IsSigningIn ? "Complete the sign-in in your browser." : services.Inventory.Progress switch
    {
        { Total: 0 } => "Connecting…",
        { } p => $"{p.Done} of {p.Total} hosts answered",
        null => services.Inventory.Error?.Message ?? services.Notice ?? "",
    };

    public string AsOf => string.Join(" · ", new[]
    {
        snapshot is null ? IsRefreshing || services.Inventory.Error is not null ? null : "not loaded yet" : $"updated {Format.Age(snapshot.AsOf, time.GetUtcNow())}",
    }.OfType<string>());

    private IReadOnlyList<HostSummary> DownHosts =>
        snapshot is null ? [] : snapshot.Clusters.SelectMany(c => c.Nodes).Concat(snapshot.StandaloneHosts).Where(h => !h.Online).ToList();

    /// <summary>
    /// What went wrong with the last refresh while the table still shows an older one, or which hosts didn't answer.
    /// Before the first read succeeds the loading panel says it instead.
    /// </summary>
    public string? Problem =>
        CommandError is { } message ? $"Something went wrong: {message}"
        : snapshot is null || IsRefreshing ? null
        : services.Inventory.Error is { } e ? $"Refresh failed. {e.Message} This list was last updated {Format.Age(snapshot.AsOf, time.GetUtcNow())}."
        : DownHosts is { Count: > 0 } down ? $"{(down.Count == 1 ? "1 host" : $"{down.Count} hosts")} didn't answer: {string.Join(", ", down.Select(h => h.Name))}. {(down.Count == 1 ? "Its" : "Their")} VMs aren't shown."
        : null;

    public bool HasProblem => Problem is not null;

    public bool HasAsOf => AsOf.Length > 0;

    /// <summary>The whole refresh failed, rather than some hosts.</summary>
    public bool ProblemIsError => CommandError is not null || services.Inventory.Error is not null;

    protected override void OnCommandErrorChanged() => RaiseLoading();

    public string? ProblemDetail => services.Inventory.Error is null && DownHosts is { Count: > 0 } down
        ? string.Join("\n", down.Select(h => $"{h.Name}: {h.Error}"))
        : null;
    public string Summary => $"{(AllVms.Count() is 1 ? "1 VM" : $"{AllVms.Count()} VMs")} on {(Scope == VmScope.All ? "all clusters" : ScopeName)}";

    public string AllLabel => $"All {AllVms.Count()}";
    public string RunningLabel => $"Running {AllVms.Count(v => v.State == VmState.Running)}";
    public string OffLabel => $"Off {AllVms.Count(v => v.State == VmState.Off)}";
    public string AttentionLabel => $"Needs attention {AllVms.Count(v => v.NeedsAttention)}";

    public int RunningJobs => services.Jobs.Running;
    public string JobsSummary => RunningJobs == 0 ? "none running" : $"{RunningJobs} running";

    private SshAccess Ssh => services.Ssh;

    private SshCertificate? Certificate =>
        Ssh.Status is { } status ? status.Best(time.GetUtcNow()) ?? status.Certificates.MaxBy(c => c.ValidTo) : null;

    public string AgentText => Ssh.IsSigningIn ? "Signing in…" : Ssh.Status switch
    {
        null => "Checking agent…",
        { State: SshAgentState.CertificateValid } s => $"Cert valid {Format.Duration(s.Best(time.GetUtcNow())!.ValidTo - time.GetUtcNow())}",
        { State: SshAgentState.CertificateExpired } => "Cert expired",
        { State: SshAgentState.KeysOnly } s => $"{s.KeyCount} keys, no cert",
        { State: SshAgentState.NoKeys } => "Not signed in",
        _ => "No SSH agent",
    };

    public bool AgentOk => Ssh.Status?.State is SshAgentState.CertificateValid or SshAgentState.KeysOnly;

    public string AgentSummary => Ssh.Status?.State switch
    {
        SshAgentState.CertificateValid => "Signed in",
        SshAgentState.CertificateExpired => "Certificate expired",
        SshAgentState.KeysOnly => "Keys without a certificate",
        SshAgentState.NoKeys => "Not signed in",
        SshAgentState.NoAgent => "No SSH agent is running",
        _ => "Checking the SSH agent…",
    };

    public bool HasCertificate => Certificate is not null;

    public string CertificateExpires => Certificate is { } c
        ? c.ValidTo > time.GetUtcNow()
            ? $"{c.ValidTo.ToLocalTime():MMM d, HH:mm} · in {Format.Duration(c.ValidTo - time.GetUtcNow())}"
            : $"{c.ValidTo.ToLocalTime():MMM d, HH:mm} · {Format.Age(c.ValidTo, time.GetUtcNow())}"
        : "—";

    public string CertificateIssued => Certificate is { } c ? $"{c.ValidFrom.ToLocalTime():MMM d, HH:mm} · {Format.Age(c.ValidFrom, time.GetUtcNow())}" : "—";

    public string CertificatePrincipals => Certificate is { Principals.Count: > 0 } c ? string.Join(", ", c.Principals) : "—";

    public string CertificateKeyId => Certificate?.KeyId ?? "—";

    public string CertificateIssuer => Certificate?.SigningCa ?? "—";

    public bool CanSignIn => Ssh.CanSignIn;

    public bool CannotSignIn => !Ssh.CanSignIn;

    public string SignInCommandText => Ssh.SignInCommand ?? "";

    public bool IsSigningIn => Ssh.IsSigningIn;

    public string SignInLabel => Ssh.IsSigningIn ? "Waiting for the browser…" : HasCertificate ? "Sign in again" : "Sign in";

    public string? SignInError => Ssh.IsSigningIn ? null : Ssh.SignInError;

    public bool HasSignInError => SignInError is not null;

    /// <summary>The last refresh failed for want of a sign-in the app can run.</summary>
    public bool OfferSignIn => services.Inventory.Error is SignInRequiredException && Ssh.CanSignIn && !IsRefreshing;

    public RelayCommand SignInCommand { get; }

    public VmFilter Filter
    {
        get => filter;
        set
        {
            if (Set(ref filter, value))
            {
                ApplyFilter();
                foreach (var property in (string[])[nameof(ShowAll), nameof(ShowRunning), nameof(ShowOff), nameof(ShowAttention)])
                {
                    OnPropertyChanged(property);
                }
            }
        }
    }

    public bool ShowAll { get => Filter == VmFilter.All; set { if (value) Filter = VmFilter.All; } }
    public bool ShowRunning { get => Filter == VmFilter.Running; set { if (value) Filter = VmFilter.Running; } }
    public bool ShowOff { get => Filter == VmFilter.Off; set { if (value) Filter = VmFilter.Off; } }
    public bool ShowAttention { get => Filter == VmFilter.NeedsAttention; set { if (value) Filter = VmFilter.NeedsAttention; } }

    public string Search
    {
        get => search;
        set
        {
            if (Set(ref search, value))
            {
                ApplyFilter();
            }
        }
    }

    public VmRowViewModel? Selected
    {
        get => selected;
        set
        {
            if (Set(ref selected, value))
            {
                OnPropertyChanged(nameof(HasSelection));
                RaiseVmCommands();
            }
        }
    }

    public bool HasSelection => Selected is not null;

    private IEnumerable<VmSummary> AllVms => (snapshot?.Vms ?? []).Where(Scope.Contains);

    /// <summary>Refreshes the app's inventory, which every window then shows.</summary>
    public Task RefreshAsync() => RefreshAsync(ct => services.Inventory.RefreshAsync(ct));

    private async Task RefreshAsync(Func<CancellationToken, Task> read)
    {
        try
        {
            await read(CancellationToken.None);
        }
        catch (Exception)
        {
            // Shown through AsOf.
        }

        Apply();
    }

    public void Dispose()
    {
        services.Inventory.Changed -= OnInventoryChanged;
        services.Inventory.ProgressChanged -= OnProgressChanged;
        services.Ssh.Changed -= OnSshChanged;
        services.Jobs.Changed -= OnJobsChanged;
        services.Vms.Changed -= OnVmActionsChanged;
    }

    private void OnInventoryChanged(object? sender, EventArgs e) => post(Apply);


    private void OnProgressChanged(object? sender, EventArgs e) => post(ShowProgress);

    private void OnSshChanged(object? sender, EventArgs e) => post(() =>
    {
        foreach (var property in (string[])[nameof(AgentText), nameof(AgentOk), nameof(AgentSummary), nameof(HasCertificate), nameof(CertificateExpires),
            nameof(CertificateIssued), nameof(CertificatePrincipals), nameof(CertificateKeyId), nameof(CertificateIssuer), nameof(CanSignIn),
            nameof(CannotSignIn), nameof(SignInCommandText), nameof(IsSigningIn), nameof(SignInLabel), nameof(SignInError), nameof(HasSignInError)])
        {
            OnPropertyChanged(property);
        }

        SignInCommand.RaiseCanExecuteChanged();
        RaiseLoading();
    });

    private void ShowProgress()
    {
        if (snapshot is null)
        {
            ShowHosts(services.Inventory.Known, services.Inventory.Progress?.Hosts ?? []);
        }

        RaiseLoading();
    }

    private void RaiseLoading()
    {
        foreach (var property in (string[])[nameof(IsRefreshing), nameof(HasAsOf), nameof(ShowPanel), nameof(ShowTable), nameof(Problem), nameof(HasProblem), nameof(OfferSignIn), nameof(ProblemIsError), nameof(ProblemDetail), nameof(LoadingTitle), nameof(LoadingDetail), nameof(AsOf)])
        {
            OnPropertyChanged(property);
        }
    }

    /// <summary>
    /// The sidebar before the first read finishes: the hosts known locally, each replaced by what it said as it
    /// answers, and moved under its cluster if it turns out to be in one.
    /// </summary>
    private void ShowHosts(InventorySnapshot? known, IReadOnlyList<HostSummary> answered)
    {
        var hosts = new Dictionary<string, (string? Cluster, NavHost Host)>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in (known?.Clusters.SelectMany(c => c.Nodes) ?? []).Concat(known?.StandaloneHosts ?? []))
        {
            hosts[host.Name] = (host.Cluster, new NavHost(host.Name, false, 0, pending: true));
        }

        foreach (var host in answered)
        {
            var cluster = host.Cluster ?? (hosts.TryGetValue(host.Name, out var was) ? was.Cluster : null);
            hosts[host.Name] = (cluster, new NavHost(host.Name, host.Online, host.VmCount, error: host.Error));
        }

        Replace(Clusters, hosts.Values
            .Where(h => h.Cluster is not null)
            .GroupBy(h => h.Cluster!, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new NavCluster(g.Key, g.Sum(h => h.Host.VmCount), g.Select(h => h.Host).OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase).ToList())));
        Replace(StandaloneHosts, hosts.Values.Where(h => h.Cluster is null).Select(h => h.Host).OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase));
        MarkScope();
    }

    private IEnumerable<NavItem> NavItems =>
        Clusters.SelectMany(c => c.Nodes.Prepend<NavItem>(c)).Concat(StandaloneHosts);

    private void MarkScope()
    {
        foreach (var item in NavItems)
        {
            item.IsSelected = item.Scope == Scope;
        }

        OnPropertyChanged(nameof(HasStandaloneHosts));
    }

    private void RaiseCounts()
    {
        foreach (var property in (string[])[nameof(ScopeName), nameof(WindowTitle), nameof(Summary), nameof(AllLabel), nameof(RunningLabel), nameof(OffLabel), nameof(AttentionLabel)])
        {
            OnPropertyChanged(property);
        }
    }

    private static void Replace<T>(ObservableCollection<T> collection, IEnumerable<T> items)
    {
        collection.Clear();
        foreach (var item in items)
        {
            collection.Add(item);
        }
    }

    private void OnJobsChanged(object? sender, EventArgs e)
    {
        if (services.Jobs.Items.Count > jobCount)
        {
            ShowJobs = true;
        }

        jobCount = services.Jobs.Items.Count;
        OnPropertyChanged(nameof(RunningJobs));
        OnPropertyChanged(nameof(JobsSummary));
    }

    private void Apply()
    {
        if (ReferenceEquals(snapshot, services.Inventory.Current) || services.Inventory.Current is not { } latest)
        {
            ShowProgress();
            return;
        }

        var id = Selected?.Vm.Id;
        snapshot = latest;

        Replace(Clusters, snapshot.Clusters.Select(c => new NavCluster(c.Name, c.VmCount, c.Nodes.Select(n => new NavHost(n.Name, n.Online, n.VmCount, error: n.Error)).ToList())));
        Replace(StandaloneHosts, snapshot.StandaloneHosts.Select(h => new NavHost(h.Name, h.Online, h.VmCount, error: h.Error)));
        Replace(Libraries, snapshot.Libraries);

        if (!NavItems.Any(i => i.Scope == Scope))
        {
            scope = VmScope.All;
            OnPropertyChanged(nameof(Scope));
        }

        MarkScope();
        ApplyFilter();
        Selected = Vms.FirstOrDefault(v => v.Vm.Id == id);
        RaiseCounts();
        RaiseLoading();
    }

    public async Task ShowVmAsync(string name)
    {
        Filter = VmFilter.All;
        Search = "";
        Scope = VmScope.All;
        await RefreshAsync(services.Inventory.RefreshAgainAsync);
        Selected = Vms.FirstOrDefault(v => v.Name == name);
    }

    /// <summary>Recomputes the "as of" labels; reads nothing.</summary>
    public void Tick() => RaiseLoading();

    private void ApplyFilter()
    {
        var id = Selected?.Vm.Id;
        Vms.Clear();
        foreach (var vm in AllVms.Where(Matches).Order(Sort))
        {
            Vms.Add(new VmRowViewModel(vm));
        }

        Selected = Vms.FirstOrDefault(v => v.Vm.Id == id);
    }

    private bool Matches(VmSummary vm) =>
        (Filter switch
        {
            VmFilter.Running => vm.State == VmState.Running,
            VmFilter.Off => vm.State == VmState.Off,
            VmFilter.NeedsAttention => vm.NeedsAttention,
            _ => true,
        })
        && (Search.Length == 0
            || vm.Name.Contains(Search, StringComparison.OrdinalIgnoreCase)
            || vm.Host.Contains(Search, StringComparison.OrdinalIgnoreCase)
            || (vm.IPv4?.Contains(Search, StringComparison.Ordinal) ?? false));
}
