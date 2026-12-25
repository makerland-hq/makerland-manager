using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using MakerlandManager.App.Services;
using MakerlandManager.Core;
using MakerlandManager.Core.Deployment;
using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Inventory;
using Proof.Notes;

namespace MakerlandManager.App.ViewModels;

public enum WizardPage
{
    Basics,
    Hardware,
    Networking,
    Identity,
    Provisioning,
    Review,
    Deploy,
}

public sealed record ImageRow(ImageInfo Image)
{
    public string FileName => Image.FileName;
    public string Name => Image.Name;
    public string Version => Image.Version ?? "";
    public string Os => Image.Os?.ToString() ?? "—";
    public string Size => $"{Image.SizeBytes / (double)(1L << 30):0.0} GB";
    public string Modified => Image.Modified.ToString("MMM d", CultureInfo.InvariantCulture);
}

public sealed class HostMemoryRow(string name) : ViewModelBase
{
    private HostMemory? memory;
    private bool waiting;

    public string Name => name;
    public bool IsWaiting => waiting;
    public double UsedPercent => memory is { TotalBytes: > 0 } m ? 100.0 * (m.TotalBytes - m.FreeBytes) / m.TotalBytes : 0;
    public string Free => memory is { } m ? $"{m.FreeBytes >> 30} of {(m.TotalBytes + (1L << 29)) >> 30} GB free" : waiting ? "" : "No answer";

    public void Show(HostMemory? now, bool waiting)
    {
        (memory, this.waiting) = (now, waiting && now is null);
        OnPropertyChanged(string.Empty);
    }
}

public sealed record Choice(string Value, string Display)
{
    public override string ToString() => Display;
}

public sealed record ReviewItem(string Label, string Value, bool Mono = false);

public sealed record ReviewSection(string Title, WizardPage Page, IReadOnlyList<ReviewItem> Items);

public sealed class DeployStepViewModel(DeployStep step) : ViewModelBase
{
    private StepState state;
    private string detail = "";
    private string took = "";

    public DeployStep Step { get; } = step;
    public string Title => DeployPlan.Title(Step);
    public bool IsLast { get; init; }
    public bool HasLine => !IsLast;

    public StepState State
    {
        get => state;
        set
        {
            if (Set(ref state, value))
            {
                foreach (var name in (string[])[nameof(IsPending), nameof(IsRunning), nameof(IsDone), nameof(IsFailed)])
                {
                    OnPropertyChanged(name);
                }
            }
        }
    }

    public bool IsPending => State == StepState.Pending;
    public bool IsRunning => State == StepState.Running;
    public bool IsDone => State == StepState.Done;
    public bool IsFailed => State == StepState.Failed;

    public string Detail
    {
        get => detail;
        set => Set(ref detail, value);
    }

    public string Took
    {
        get => took;
        set => Set(ref took, value);
    }
}

/// <summary>Applies updates on the UI thread, at once when they're reported there, so none lands after the result.</summary>
public sealed class UiProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            handler(value);
        }
        else
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => handler(value));
        }
    }
}

/// <summary>
/// The New VM form, and the deployment it started, which belongs to the app: closing the form leaves it running.
/// </summary>
public sealed class NewVmViewModel : ViewModelBase, IDisposable
{
    private readonly AppServices services;
    private readonly IPlacementSource placement;
    private readonly TimeProvider time;
    private readonly CancellationTokenSource closed = new();
    private Deployment? deployment;
    private string? targetsError;
    private string? optionsError;
    private string? imagesError;
    private bool loadingOptions;
    private object? imagesRead;
    private string? lastImage;
    private IReadOnlyList<SpecProblem>? problems;
    private (string? Notes, string? Error)? notes;
    private WizardPage page;
    private PlacementTarget? target;
    private PlacementOptions? options;
    private ImageLibrary? library;
    private ImageRow? image;
    private Choice? sshKey;
    private Choice? timeZone;
    private string confirmPassword = "";
    private string confirmDomainPassword = "";
    private bool showAllProblems;
    private bool showFullNotes;
    private byte[]? initScript;

    public NewVmViewModel(AppServices services)
    {
        this.services = services;
        placement = services.Placement;
        time = services.Time;
        Spec.PropertyChanged += OnSpecChanged;
        NextCommand = Command(() => Go(Page + 1));
        PreviousCommand = Command(() => Go(Page - 1));
        ReviewCommand = Command(() => Go(WizardPage.Review));
        EditCommand = Command(p => { Go((WizardPage)p!); return Task.CompletedTask; });
        CreateCommand = Command(_ => CreateAsync(), _ => CanCreate);
        CreateAnotherCommand = Command(CreateAnother);
        RetryCommand = Command(_ => RetryAsync());
        TimeZones = [new Choice("", "This computer's time zone"), .. TimeZoneInfo.GetSystemTimeZones()
            .Select(z => new Choice(TimeZoneInfo.TryConvertIanaIdToWindowsId(z.Id, out var w) ? w : z.Id, z.DisplayName))
            .DistinctBy(c => c.Value)];
        timeZone = TimeZones[0];
        sshKey = NoKey;
        SshKeys.Add(NoKey);
        BackToFormCommand = Command(BackToForm);
        RefreshMemoryCommand = Command(_ => RefreshMemoryAsync());
        RefreshImagesCommand = Command(_ => Library is { } from ? LoadImagesAsync(from) : Task.CompletedTask);
        ClearInitScriptCommand = Command(() => UseInitScript(null, null));
        if (services.FormMemory.Load() is { } last)
        {
            Use(last);
        }
    }

    private static readonly Choice NoKey = new("", "No key");

    /// <summary>
    /// The placement to choose when the hosts offer it: the last deployment's, or a spec's. Everything else in the form
    /// takes its values at once, but these can be chosen only from what the hosts say.
    /// </summary>
    private VmSpec? wanted;

    /// <summary>Whether only what's wanted will do, as for a spec, rather than the last deployment's choices to start from.</summary>
    private bool exact;

    /// <summary>Fills the form from <paramref name="from"/>, all but the passwords and the init script.</summary>
    /// <param name="exactly">Its target is the one meant, so choose no other in its place.</param>
    private void Use(VmSpec from, bool exactly = false)
    {
        exact = exactly;
        lastImage = null;
        wanted = from.Clone();
        Spec.Os = from.Os;
        Spec.Name = from.Name;
        Spec.Hostname = from.Hostname;
        Spec.ProcessorCount = from.ProcessorCount;
        Spec.MemoryGb = from.MemoryGb;
        Spec.SecureBoot = from.SecureBoot;
        Spec.SecureBootTemplate = from.SecureBootTemplate;
        Spec.VlanId = from.VlanId;
        Spec.MacAddress = from.MacAddress;
        Spec.StaticIPv4 = from.StaticIPv4;
        Spec.Address = from.Address;
        Spec.PrefixLength = from.PrefixLength;
        Spec.Gateway = from.Gateway;
        Spec.Dns = from.Dns;
        Spec.AlternateDns = from.AlternateDns;
        Spec.SearchDomain = from.SearchDomain;
        Spec.Identity = from.Identity;
        Spec.Tenant = from.Tenant;
        Spec.AssignedId = from.AssignedId;
        Spec.SecurityTags = from.SecurityTags;
        Spec.Provision = from.Provision;
        Spec.AdminUser = from.AdminUser;
        Spec.DomainJoin = from.DomainJoin;
        Spec.Domain = from.Domain;
        Spec.DomainUser = from.DomainUser;
        Spec.DomainOu = from.DomainOu;
        if (from.SshPublicKey is { Length: > 0 } key)
        {
            UseKeyFile(key);
        }
        else
        {
            SshKey = NoKey;
        }

        if (from.TimeZone is { Length: > 0 } zone && TimeZones.All(z => z.Value != zone))
        {
            Spec.TimeZone = zone;
        }
        else
        {
            TimeZone = TimeZones.FirstOrDefault(z => z.Value == (from.TimeZone ?? ""));
        }

        UseInitScript(null, null);
        targetIsCluster = !from.Target.IsHost;
        OnPropertyChanged(nameof(TargetIsCluster));
        OnPropertyChanged(nameof(TargetIsHost));
        OnPropertyChanged(nameof(TargetHeader));
        if (allTargets.Count > 0)
        {
            ShowWanted();
        }
    }

    /// <summary>Fills the form from a saved vm.yaml, and its init script if it's where the spec says.</summary>
    public async Task OpenSpecAsync(string yaml)
    {
        CommandError = null;
        VmSpec from;
        try
        {
            from = SpecFile.Read(yaml);
        }
        catch (YamlDotNet.Core.YamlException e)
        {
            CommandError = $"That file isn't a VM spec: {e.Message}";
            return;
        }

        Use(from, exactly: true);

        if (from.InitScript is { Length: > 0 } script)
        {
            try
            {
                UseInitScript(script, await File.ReadAllBytesAsync(script, closed.Token));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                CommandError = $"The init script couldn't be read, so choose it again under Provisioning. {e.Message}";
            }
        }
    }

    /// <summary>A window on a deployment already running or finished, as the jobs list opens.</summary>
    public static NewVmViewModel Showing(AppServices services, Deployment deployment)
    {
        var model = new NewVmViewModel(services);
        model.Show(deployment);
        return model;
    }

    public VmSpec Spec { get; } = new() { AdminUser = Environment.UserName.ToLowerInvariant(), Identity = true };
    public VmSecrets Secrets { get; } = new();

    public Deployment? Deployment => deployment;

    public RelayCommand NextCommand { get; }
    public RelayCommand PreviousCommand { get; }
    public RelayCommand ReviewCommand { get; }
    public RelayCommand EditCommand { get; }
    public RelayCommand CreateCommand { get; }
    public RelayCommand CreateAnotherCommand { get; }
    public RelayCommand RetryCommand { get; }
    public RelayCommand BackToFormCommand { get; }
    public RelayCommand RefreshMemoryCommand { get; }
    public RelayCommand RefreshImagesCommand { get; }
    public RelayCommand ClearInitScriptCommand { get; }

    private IReadOnlyList<PlacementTarget> allTargets = [];
    private bool targetIsCluster = true;

    /// <summary>The targets of the kind chosen, clusters or hosts.</summary>
    public ObservableCollection<PlacementTarget> Targets { get; } = [];

    public bool TargetIsCluster
    {
        get => targetIsCluster;
        set
        {
            if (Set(ref targetIsCluster, value))
            {
                OnPropertyChanged(nameof(TargetIsHost));
                OnPropertyChanged(nameof(TargetHeader));
                ShowTargets();
            }
        }
    }

    public bool TargetIsHost { get => !TargetIsCluster; set => TargetIsCluster = !value; }

    public string TargetHeader => TargetIsCluster ? "Cluster" : "Host";

    private void ShowTargets()
    {
        Replace(Targets, allTargets.Where(t => t.IsCluster == TargetIsCluster));
        Target = Targets.FirstOrDefault(t => t.Is(wanted?.Target)) ?? Targets.FirstOrDefault();
    }

    /// <summary>Shows the wanted target's kind and chooses it.</summary>
    private void ShowWanted()
    {
        Target = null;
        var found = allTargets.FirstOrDefault(t => t.Is(wanted?.Target));
        var named = exact && wanted is { Target.Name.Length: > 0 };
        targetIsCluster = found?.IsCluster ?? (named ? wanted!.Target.IsCluster : targetIsCluster && allTargets.Any(t => t.IsCluster));
        OnPropertyChanged(nameof(TargetIsCluster));
        OnPropertyChanged(nameof(TargetIsHost));
        OnPropertyChanged(nameof(TargetHeader));
        if (found is not null || !named)
        {
            ShowTargets();
        }
        else
        {
            Replace(Targets, allTargets.Where(t => t.IsCluster == TargetIsCluster));
            CommandError = $"The {(targetIsCluster ? "cluster" : "host")} {wanted!.Target.Name} named in the file didn't answer. Choose another, or try again when it's available.";
        }

    }

    /// <summary>Whether this target's choices must be the wanted spec's or none, since it's the one the spec names.</summary>
    private bool Exactly(PlacementTarget? on) => exact && on?.Is(wanted?.Target) == true;

    /// <summary>What the host lacks that the spec names, so nothing else stands in for it unnoticed.</summary>
    private void Missing(string what, string? name) =>
        CommandError = $"The file names the {what} {name}, which {Target?.Name} doesn't have. Choose another.";

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public ObservableCollection<VmHome> VmHomes { get; } = [];

    public ObservableCollection<string> Switches { get; } = [];
    public ObservableCollection<ImageLibrary> Libraries { get; } = [];
    public ObservableCollection<ImageRow> Images { get; } = [];
    public ObservableCollection<Choice> SshKeys { get; } = [];
    public IReadOnlyList<Choice> TimeZones { get; }
    public IReadOnlyList<string> SecureBootTemplates { get; } = Core.Deployment.SecureBootTemplates.All;

    // Pages

    public WizardPage Page
    {
        get => page;
        private set
        {
            if (Set(ref page, value))
            {
                RaiseAll();
            }
        }
    }

    public bool IsWizard => Page != WizardPage.Deploy;
    public bool IsDeploy => Page == WizardPage.Deploy;
    public bool OnBasics { get => Page == WizardPage.Basics; set { if (value) Go(WizardPage.Basics); } }
    public bool OnHardware { get => Page == WizardPage.Hardware; set { if (value) Go(WizardPage.Hardware); } }
    public bool OnNetworking { get => Page == WizardPage.Networking; set { if (value) Go(WizardPage.Networking); } }
    public bool OnIdentity { get => Page == WizardPage.Identity; set { if (value) Go(WizardPage.Identity); } }
    public bool OnProvisioning { get => Page == WizardPage.Provisioning; set { if (value) Go(WizardPage.Provisioning); } }
    public bool OnReview { get => Page == WizardPage.Review; set { if (value) Go(WizardPage.Review); } }
    public bool HasPrevious => Page is > WizardPage.Basics and <= WizardPage.Review;
    public bool HasNext => Page < WizardPage.Review;
    public string NextLabel => Page < WizardPage.Review ? $"Next: {PageTitle(Page + 1)}" : "";
    public string Title => Page == WizardPage.Deploy ? DeployTitle : "New virtual machine";
    public string Breadcrumb => Page == WizardPage.Deploy ? $"{Scope} / Virtual machines / New" : $"{Scope} / Virtual machines";
    private string Scope => deployment?.Target ?? Target?.Name ?? "Makerland";

    public static string PageTitle(WizardPage page) => page == WizardPage.Review ? "Review + create" : page.ToString();

    private Task? loading;

    /// <summary>
    /// Reads the targets and the agent's keys; later calls wait for that read, unless it failed. A failure is shown
    /// on the form, never thrown.
    /// </summary>
    public Task LoadAsync() => loading ??= ReadChoicesAsync();

    private async Task ReadChoicesAsync()
    {
        TargetsError = null;
        LoadingTargets = true;
        try
        {
            var agent = await services.Ssh.CheckAsync();
            foreach (var key in (agent.PublicKeys ?? []).Where(k => SshKeys.All(c => c.Value != k)))
            {
                SshKeys.Add(new Choice(key, KeyDisplay(key) + " (agent)"));
            }

            allTargets = await placement.GetTargetsAsync(closed.Token);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            TargetsError = $"Couldn't read the hosts: {e.Message}";
            loading = null;
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            LoadingTargets = false;
        }

        ShowWanted();
    }

    private bool loadingTargets;

    private bool LoadingTargets
    {
        set
        {
            loadingTargets = value;
            OnPropertyChanged(nameof(IsLoading));
            OnPropertyChanged(nameof(IsLoadingImages));
        }
    }

    public bool IsLoading => loadingTargets || loadingOptions;

    /// <summary>The images are being read, or the target that says which library to read them from.</summary>
    public bool IsLoadingImages => IsLoading || imagesRead is not null;

    private async Task RetryAsync()
    {
        if (TargetsError is not null)
        {
            await LoadAsync();
        }
        else if (optionsError is not null && Target is { } target)
        {
            await LoadOptionsAsync(target);
        }
        else if (imagesError is not null && Library is { } from)
        {
            await LoadImagesAsync(from);
        }
    }

    /// <summary>Why the targets, the target's options or the library's images couldn't be read; null when they were.</summary>
    public string? TargetsError
    {
        get => targetsError;
        private set
        {
            if (Set(ref targetsError, value))
            {
                OnPropertyChanged(nameof(LoadError));
                OnPropertyChanged(nameof(HasLoadError));
            }
        }
    }

    public string? LoadError => targetsError ?? optionsError ?? imagesError;

    public bool HasLoadError => LoadError is not null;

    public string? ImagesError => imagesError;

    // Basics

    public PlacementTarget? Target
    {
        get => target;
        set
        {
            if (Set(ref target, value))
            {
                // Nothing read for the last target may stand for this one.
                options = null;
                optionsError = null;
                loadingOptions = false;
                imagesRead = null;
                Replace(VmHomes, []);
                Replace(Switches, []);
                Replace(Libraries, []);
                Replace(Images, []);
                library = null;
                image = null;
                Spec.VmHome = "";
                Spec.VirtualSwitch = "";
                Spec.Library = "";
                Spec.Image = "";
                Spec.Target = value is null ? VmTarget.None
                    : !value.IsCluster ? VmTarget.OnHost(value.Name)
                    : VmTarget.OnCluster(value.Name, Exactly(value) ? wanted!.Target.Affinity : null);
                ShowHosts();
                RaiseAll();
                if (value is not null)
                {
                    _ = LoadOptionsAsync(value);
                }
            }
        }
    }

    public bool IsClusterTarget => Target?.IsCluster == true;

    /// <summary>The cluster's hosts, all allowed until the user or a spec leaves some out. One that's down shows only if a spec names it.</summary>
    public ObservableCollection<HostChoice> AllowedHosts { get; } = [];

    public ObservableCollection<HostChoice> PreferredHosts { get; } = [];

    private bool customizeScheduling;
    private NodeAffinity? setAside;

    /// <summary>Off, the VM has no affinity; what was chosen comes back when it's turned on again.</summary>
    public bool CustomizeScheduling
    {
        get => customizeScheduling;
        set
        {
            if (Set(ref customizeScheduling, value))
            {
                (setAside, var affinity) = (Spec.Target.Affinity, value ? setAside : null);
                Spec.Target = Spec.Target with { Affinity = affinity };
                FillHosts();
                RaiseAll();
            }
        }
    }

    public string AllowedSummary => $"{AllowedHosts.Count(h => h.IsChecked)} Selected";
    public string PreferredSummary => $"{PreferredHosts.Count(h => h.IsChecked)} Selected";

    public string AllowedHint => Spec.Target.AllowedHosts.Count == 0 ? "The VM can run on any host." : "If none of these hosts are available, the VM stays off.";

    public string PreferredHint => Spec.Target.PreferredHosts switch
    {
        [] => "The cluster chooses the host.",
        [var one] => $"{one} is used whenever it's available.",
        var order => $"Tried in this order: {string.Join(", ", order)}.",
    };

    private void ShowHosts()
    {
        setAside = null;
        customizeScheduling = Spec.Target.Affinity is not null;
        FillHosts();
    }

    private void FillHosts()
    {
        var (allowed, preferred) = (Spec.Target.AllowedHosts, Spec.Target.PreferredHosts);
        var hosts = Target is not { IsCluster: true } cluster ? [] : cluster.Nodes.Select(n => n.Name)
            .Concat(allowed.Concat(preferred).Select(HostRef.ShortName))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(HostRef.At)
            .ToList();
        Replace(AllowedHosts, hosts.Select(h => new HostChoice(h.Name, Spec.Target.Allows(h), true, _ => ChooseAllowed())));
        Replace(PreferredHosts, hosts.Select(h => new HostChoice(h.Name, preferred.Any(h.Is), true, ChoosePreferred)));
        EnableHosts();
    }

    private void ChooseAllowed()
    {
        var allowed = AllowedHosts.Where(h => h.IsChecked).Select(h => h.Name).ToList();
        SetAffinity(allowed.Count == AllowedHosts.Count ? [] : allowed, Spec.Target.PreferredHosts);
        foreach (var host in PreferredHosts.Where(h => h.IsChecked && !Spec.Target.Allows(HostRef.At(h.Name))).ToList())
        {
            host.IsChecked = false;
        }
    }

    /// <summary>Preferred hosts stay in the order they were chosen, which is the order the cluster tries them in.</summary>
    private void ChoosePreferred(HostChoice host)
    {
        var preferred = Spec.Target.PreferredHosts.Where(n => !HostRef.At(n).Is(host.Name)).ToList();
        if (host.IsChecked)
        {
            preferred.Add(host.Name);
        }

        SetAffinity(Spec.Target.AllowedHosts, preferred);
    }

    private void SetAffinity(IReadOnlyList<string> allowed, IReadOnlyList<string> preferred)
    {
        Spec.Target = Spec.Target with { Affinity = NodeAffinity.Of(allowed, preferred) };
        EnableHosts();
        RaiseAll();
    }

    /// <summary>The last allowed host can't be cleared, and only an allowed host can be preferred.</summary>
    private void EnableHosts()
    {
        var last = AllowedHosts.Count(h => h.IsChecked) == 1;
        foreach (var host in AllowedHosts)
        {
            host.IsEnabled = !(last && host.IsChecked);
        }

        foreach (var host in PreferredHosts)
        {
            host.IsEnabled = Spec.Target.Allows(HostRef.At(host.Name));
        }
    }

    public string? AffinityError => Error(nameof(VmTarget.Affinity));

    public bool IsLinux { get => Spec.Os == GuestOs.Linux; set { if (value) Spec.Os = GuestOs.Linux; } }
    public bool IsWindows { get => Spec.Os == GuestOs.Windows; set { if (value) Spec.Os = GuestOs.Windows; } }

    public string FolderHint =>
        $"Hyper-V will create a folder {(string.IsNullOrWhiteSpace(Spec.VmHome) ? "[VM home]" : Spec.VmHome.TrimEnd('\\'))}\\{(string.IsNullOrWhiteSpace(Spec.Name) ? "[VM name]" : Spec.Name)}";

    public ImageLibrary? Library
    {
        get => library;
        set
        {
            if (Set(ref library, value) && value is not null)
            {
                Spec.Library = value.Path;
                Replace(Images, []);
                image = null;
                Spec.Image = "";
                RaiseAll();
                _ = LoadImagesAsync(value);
            }
        }
    }

    public ImageRow? Image
    {
        get => image;
        set
        {
            // The list clears its selection while it's refilled; the choice stands until another is made.
            if (value is not null && Set(ref image, value))
            {
                Spec.Image = lastImage = value.FileName;
                if (value.Image.Os is { } os)
                {
                    Spec.Os = os;
                }

                OnPropertyChanged(nameof(ImageReady));
                OnPropertyChanged(nameof(ImageUnknown));
                OnPropertyChanged(nameof(ImageTitle));
                OnPropertyChanged(nameof(ImageFacts));
                OnPropertyChanged(nameof(ImageMetadataPath));
            }
        }
    }

    // Hardware

    /// <summary>The memory of each host the VM may run on, listed before it's read so the numbers fill in without moving the page.</summary>
    public ObservableCollection<HostMemoryRow> HostMemory { get; } = [];

    public bool HasHostMemory => HostMemory.Count > 0;

    /// <summary>The hosts themselves aren't known yet.</summary>
    public bool IsFindingHosts => HostMemory.Count == 0 && IsLoading;

    public bool IsReadingMemory => IsLoading || refreshingMemory;

    public string MemoryAge => options is null ? (IsLoading ? "Loading…" : "") : Format.Age(options.AsOf, time.GetUtcNow());

    public string? MemoryReadError => memoryReadError;

    private bool refreshingMemory;
    private string? memoryReadError;

    private void ShowMemory()
    {
        var hosts = (Target?.Nodes ?? []).Where(n => !IsClusterTarget || Spec.Target.Allows(n)).ToList();
        if (!hosts.Select(h => h.Name).SequenceEqual(HostMemory.Select(r => r.Name)))
        {
            Replace(HostMemory, hosts.Select(h => new HostMemoryRow(h.Name)));
        }

        foreach (var row in HostMemory)
        {
            row.Show(options?.FreeMemory.FirstOrDefault(m => m.Host.Is(row.Name)), waiting: options is null && loadingOptions);
        }
    }

    private async Task RefreshMemoryAsync()
    {
        if (Target is not { } from || IsReadingMemory)
        {
            return;
        }

        SetRefreshingMemory(true, null);
        string? failure = null;
        try
        {
            var read = await placement.GetOptionsAsync(from, closed.Token);
            if (!ReferenceEquals(from, Target))
            {
                return;
            }

            if (read.FreeMemory.Count > 0)
            {
                options = read;
                ShowMemory();
                RaiseAll();
            }
            else
            {
                failure = $"No host in {from.Name} answered.";
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e)
        {
            failure = $"Couldn't refresh: {e.Message}";
        }
        finally
        {
            SetRefreshingMemory(false, ReferenceEquals(from, Target) ? failure : null);
        }
    }

    private void SetRefreshingMemory(bool refreshing, string? failure)
    {
        (refreshingMemory, memoryReadError) = (refreshing, failure);
        OnPropertyChanged(nameof(IsReadingMemory));
        OnPropertyChanged(nameof(MemoryReadError));
        OnPropertyChanged(nameof(MemoryAge));
    }

    public string? MemoryShort => MemoryWarning is null ? null : HostMemory.Count > 1 ? $"No host has {Spec.MemoryGb} GB free" : $"Less than {Spec.MemoryGb} GB free";

    /// <summary>Said when no host the VM may run on has as much memory free as it asks for.</summary>
    public string? MemoryWarning =>
        options?.MemoryFor(Spec.Target).MaxBy(m => m.FreeBytes) is { } best && (long)Spec.MemoryGb << 30 > best.FreeBytes
            ? $"{(HostMemory.Count > 1 ? $"No host has {Spec.MemoryGb} GB of memory free" : $"{best.Host.Name} doesn't have {Spec.MemoryGb} GB of memory free")}, so the VM may not start."
            : null;

    public bool HasMemoryWarning => MemoryWarning is not null;

    public string MemoryMb => $"= {Spec.MemoryGb * 1024:N0} MB";

    public string SecureBootHint => Spec.Os == GuestOs.Linux
        ? $"{Core.Deployment.SecureBootTemplates.Uefi} is recommended for Linux"
        : $"{Core.Deployment.SecureBootTemplates.Windows} is recommended for Windows";

    // Networking

    public string SwitchHint => options is null ? "" : IsClusterTarget ? $"Only switches available on every host in {options.Target.Name} are listed." : "";

    public bool IsDhcp { get => !Spec.StaticIPv4; set { if (value) Spec.StaticIPv4 = false; } }
    public bool IsStatic { get => Spec.StaticIPv4; set { if (value) Spec.StaticIPv4 = true; } }

    public bool UseVlan
    {
        get => Spec.VlanId is not null;
        set => Spec.VlanId = value ? Spec.VlanId ?? 1 : null;
    }

    public bool ManualMac
    {
        get => Spec.MacAddress is not null;
        set => Spec.MacAddress = value ? Spec.MacAddress ?? "" : null;
    }

    public string MacHint => ManualMac ? "" : "An unused address will be assigned automatically.";

    // Identity

    public string Subject => DeploymentSummary.SubjectPrefix(Spec);

    public string IdentitySize => $"{Validation.IdentitySize(Spec)} / {Validation.IdentityBudget}";

    public bool IdentityOverBudget => Validation.IdentitySize(Spec) > Validation.IdentityBudget;

    // Provisioning

    public bool ImageReady => Image?.Image.Build?.ProofVersion is not null;
    public bool ImageUnknown => Image is not null && !ImageReady;

    public string ImageTitle => Image is null ? "" : ImageReady ? "This image supports first-boot setup" : "First-boot support couldn't be confirmed for this image";

    public IReadOnlyList<ReviewItem> ImageFacts => Image?.Image.Build is { } b
        ?
        [
            new("Proof", b.ProofVersion ?? "—"),
            new("OS", $"{b.Os}, {Image.Os}"),
            new("Guest agent", b.Agent ?? "—"),
            new("Built", b.Built.ToString("MMM d, yyyy", CultureInfo.InvariantCulture)),
        ]
        : [new("Proof", "Unknown"), new("OS", Image?.Os ?? "—"), new("Built", "Unknown")];

    public string ImageMetadataPath => Image?.Image.Build?.MetadataPath ?? (Image is null ? "" : $"No build details were found for {Image.FileName}");

    public IReadOnlyList<ReviewItem> Refreshers =>
        options?.RefresherVersions.Select(r => new ReviewItem(r.Key, r.Value ?? "none")).ToList() ?? [];

    public string AdminPassword
    {
        get => Secrets.AdminPassword;
        set
        {
            Secrets.AdminPassword = value;
            RaiseValidation();
        }
    }

    public string ConfirmPassword
    {
        get => confirmPassword;
        set
        {
            if (Set(ref confirmPassword, value))
            {
                RaiseValidation();
            }
        }
    }

    public string DomainPassword
    {
        get => Secrets.DomainPassword;
        set
        {
            Secrets.DomainPassword = value;
            RaiseValidation();
        }
    }

    public string ConfirmDomainPassword
    {
        get => confirmDomainPassword;
        set
        {
            if (Set(ref confirmDomainPassword, value))
            {
                RaiseValidation();
            }
        }
    }

    public Choice? SshKey
    {
        get => sshKey;
        set
        {
            if (Set(ref sshKey, value))
            {
                Spec.SshPublicKey = value?.Value is { Length: > 0 } key ? key : null;
            }
        }
    }

    public Choice? TimeZone
    {
        get => timeZone;
        set
        {
            if (Set(ref timeZone, value))
            {
                Spec.TimeZone = string.IsNullOrEmpty(value?.Value) ? null : value.Value;
            }
        }
    }

    public string InitScriptName => Spec.InitScript is { Length: > 0 } path ? Path.GetFileName(path) : "";

    public string InitScriptHint => Spec.Os == GuestOs.Linux
        ? "The script runs with bash after the rest of setup is done."
        : $"The script runs after the domain join and has {FirstBoot.WindowsScriptTimeoutMinutes} minutes to finish.";

    public bool HasInitScript => initScript is not null;

    public void UseKeyFile(string text)
    {
        var key = text.Trim().Split('\n')[0].Trim();
        var choice = SshKeys.FirstOrDefault(c => c.Value == key);
        if (choice is null)
        {
            choice = new Choice(key, KeyDisplay(key));
            SshKeys.Add(choice);
        }

        SshKey = choice;
    }

    public void UseInitScript(string? path, byte[]? content)
    {
        Spec.InitScript = path;
        initScript = content;
        OnPropertyChanged(nameof(InitScriptName));
        OnPropertyChanged(nameof(HasInitScript));
        OnPropertyChanged(nameof(InitScriptHint));
        RaiseValidation();
    }

    // Review

    /// <summary>What stops the VM being created; worked out once per change to the form, not once per field that shows it.</summary>
    public IReadOnlyList<SpecProblem> Problems => problems ??= FindProblems();

    private IReadOnlyList<SpecProblem> FindProblems()
    {
        var problems = Validation.Check(Spec, Secrets).ToList();
        if (Spec.Provision && Secrets.AdminPassword != confirmPassword)
        {
            problems.Add(new SpecProblem(SpecSection.Provisioning, nameof(ConfirmPassword), "The passwords don't match."));
        }

        if (Spec.Provision && Spec.Os == GuestOs.Windows && Spec.DomainJoin && Secrets.DomainPassword != confirmDomainPassword)
        {
            problems.Add(new SpecProblem(SpecSection.Provisioning, nameof(ConfirmDomainPassword), "The join passwords don't match."));
        }

        if (NotesError is { } notesError)
        {
            problems.Add(new SpecProblem(SpecSection.Provisioning, nameof(Spec.InitScript), notesError));
        }

        if (options is not null && options.Target == Target && options.BuildHost(Spec.Target, Library, out var noHost) is null)
        {
            problems.Add(new SpecProblem(SpecSection.Basics, nameof(VmTarget.Affinity), noHost!));
        }

        return problems;
    }

    public bool ValidationPassed => Problems.Count == 0;
    public bool ValidationFailed => !ValidationPassed;
    public string ValidationText => ValidationPassed ? "Validation passed" : Problems.Count == 1 ? "1 problem to fix" : $"{Problems.Count} problems to fix";
    public string ValidationDetail => options is null ? "" : $"Host information updated {Format.Age(options.AsOf, time.GetUtcNow())}";
    /// <summary>The form passes, on Review, with the placement read for the target chosen now.</summary>
    public bool CanCreate => ValidationPassed && Page == WizardPage.Review && options?.Target == Target && DeployHostNow is not null;

    private HostRef? DeployHostNow => options?.BuildHost(Spec.Target, Library, out _);

    /// <summary>Errors show once the user has been to Review, so an empty form isn't covered in them.</summary>
    public bool ShowProblems
    {
        get => showAllProblems;
        private set => Set(ref showAllProblems, value);
    }

    public string? Error(string field) => ShowProblems ? Problems.FirstOrDefault(p => p.Field == field)?.Message : null;

    public string? NameError => Error(nameof(Spec.Name));
    public string? HomeError => Error(nameof(Spec.VmHome));
    public string? HostnameError => Error(nameof(Spec.Hostname));
    public string? ImageError => Error(nameof(Spec.Image));
    public string? ProcessorError => Error(nameof(Spec.ProcessorCount));
    public string? MemoryError => Error(nameof(Spec.MemoryGb));
    public string? SwitchError => Error(nameof(Spec.VirtualSwitch));
    public string? VlanError => Error(nameof(Spec.VlanId));
    public string? MacError => Error(nameof(Spec.MacAddress));
    public string? AddressError => Error(nameof(Spec.Address)) ?? Error(nameof(Spec.PrefixLength));
    public string? GatewayError => Error(nameof(Spec.Gateway));
    public string? DnsError => Error(nameof(Spec.Dns));
    public string? AlternateDnsError => Error(nameof(Spec.AlternateDns));
    public string? SearchDomainError => Error(nameof(Spec.SearchDomain));
    public string? TargetError => Error(nameof(Spec.Target));
    public string? LibraryError => Error(nameof(Spec.Library));
    public string? SecureBootError => Error(nameof(Spec.SecureBootTemplate));
    public string? StaticIPv4Error => Error(nameof(Spec.StaticIPv4));
    public string? TenantError => Error(nameof(Spec.Tenant));
    public string? AssignedIdError => Error(nameof(Spec.AssignedId));
    public string? SecurityTagsError => Error(nameof(Spec.SecurityTags));
    public string? IdentityError => Error(nameof(Spec.Identity));
    public string? AdminUserError => Error(nameof(Spec.AdminUser));
    public string? PasswordError => Error(nameof(VmSecrets.AdminPassword));
    public string? ConfirmPasswordError => Error(nameof(ConfirmPassword));
    public string? SshKeyError => Error(nameof(Spec.SshPublicKey));
    public string? InitScriptError => Error(nameof(Spec.InitScript));
    public string? DomainError => Error(nameof(Spec.Domain));
    public string? DomainUserError => Error(nameof(Spec.DomainUser));
    public string? DomainPasswordError => Error(nameof(VmSecrets.DomainPassword));
    public string? ConfirmDomainPasswordError => Error(nameof(ConfirmDomainPassword));

    public IReadOnlyList<ReviewSection> ReviewSections =>
    [
        new("Basics", WizardPage.Basics,
        [
            new("VM name", Spec.Name, Mono: true),
            new("OS type", Spec.Os.ToString()),
            new(IsClusterTarget ? "Cluster" : "Host", Spec.Target.Name),
            .. IsClusterTarget
                ? new[]
                {
                    new ReviewItem("Allowed hosts", Spec.Target.AllowedHosts.Count == 0 ? "Any" : string.Join(", ", Spec.Target.AllowedHosts)),
                    new ReviewItem("Preferred hosts", Spec.Target.PreferredHosts.Count == 0 ? "None" : string.Join(", then ", Spec.Target.PreferredHosts)),
                }
                : [],
            new("OS disk", string.IsNullOrEmpty(Spec.VmHome) ? "—" : DeployPlan.OsDiskPath(Spec), Mono: true),
            new("Image", Image is null ? "—" : $"{Image.FileName} from {Library?.Name}"),
        ]),
        new("Hardware", WizardPage.Hardware,
        [
            new("Compute", $"{Spec.ProcessorCount} cores, {Spec.MemoryGb} GB"),
            new("Firmware", Spec.SecureBoot ? $"Generation 2, Secure Boot ({Spec.SecureBootTemplate})" : "Generation 2, no Secure Boot"),
        ]),
        new("Networking", WizardPage.Networking,
        [
            new("Adapter", string.Join(", ", new[] { Spec.VirtualSwitch, Spec.VlanId is { } v ? $"VLAN {v}" : null, Spec.MacAddress is { Length: > 0 } m ? $"MAC {m}" : "automatic MAC address" }.Where(s => !string.IsNullOrEmpty(s)))),
            new("IPv4", Spec.StaticIPv4 ? $"{Spec.Address}/{Spec.PrefixLength} via {Spec.Gateway}" : "DHCP", Mono: Spec.StaticIPv4),
            .. Spec.StaticIPv4
                ? new[] { new ReviewItem("DNS", string.Join(", ", new[] { Spec.Dns, Spec.AlternateDns }.Where(d => !string.IsNullOrWhiteSpace(d))) + (Spec.SearchDomain is { Length: > 0 } sd ? $", search {sd}" : "")) }
                : [],
        ]),
        new("Identity", WizardPage.Identity, Spec.Identity
            ?
            [
                new("Subject", Subject.TrimEnd(':').Replace(":vmID", "", StringComparison.Ordinal), Mono: true),
                new("Security tags", Spec.Tags.Count == 0 ? "None" : string.Join(", ", Spec.Tags), Mono: Spec.Tags.Count > 0),
            ]
            : [new("Identity", "None")]),
        new("Provisioning", WizardPage.Provisioning, Spec.Provision
            ?
            [
                new("First boot", Spec.Os == GuestOs.Linux ? "cloud-init" : "Cloudbase-Init"),
                new("Admin", Spec.Os == GuestOs.Linux
                    ? $"{Spec.AdminUser}, password{(Spec.SshPublicKey is { Length: > 0 } ? $" and SSH key ({SshKey?.Display ?? "file"})" : "")}"
                    : "Administrator, password"),
                .. Spec.Os == GuestOs.Windows
                    ? new[] { new ReviewItem("Domain", Spec.DomainJoin ? $"Join {Spec.Domain} as {Spec.DomainUser}" : "Not joined") }
                    : [],
                new("Init script", InitScriptName.Length == 0 ? "None" : InitScriptName),
            ]
            : [new("First boot", "Not set up")]),
    ];

    public string NotesPreview => Notes.Notes is null ? "" : FirstBoot.RedactedNotes(Spec, PreviewSecrets, null, initScript, passwordSalt: "preview").TrimEnd('\n');

    public string NotesSize => Notes.Notes is { } built ? $"{built.Length:N0} / {VmMetadataBlockBuilder.MaxNotesLength:N0}" : "—";

    private string? NotesError => Notes.Error;

    /// <summary>The notes the form would write, built once per change to the form.</summary>
    private (string? Notes, string? Error) Notes => notes ??= BuildNotes();

    private VmSecrets PreviewSecrets => new()
    {
        AdminPassword = Secrets.AdminPassword.Length > 0 ? Secrets.AdminPassword : "preview",
        DomainPassword = Secrets.DomainPassword,
    };

    public bool ShowFullNotes
    {
        get => showFullNotes;
        set => Set(ref showFullNotes, value);
    }

    public string SpecYaml => SpecFile.Write(Spec);

    /// <summary>The same VM from <c>mm</c>: the spec inline, the passwords from the environment.</summary>
    public string MmCommand => MmCommandLine(OperatingSystem.IsWindows());

    /// <summary>The command for PowerShell, which has no heredoc, or for a Unix shell.</summary>
    public string MmCommandLine(bool powerShell)
    {
        var command = new StringBuilder();
        if (Spec.Provision)
        {
            command.Append(Spec.Os == GuestOs.Windows && Spec.DomainJoin
                ? "# Set MM_ADMIN_PASSWORD and MM_DOMAIN_PASSWORD first.\n"
                : "# Set MM_ADMIN_PASSWORD first.\n");
        }

        command.Append(powerShell
            ? $"@'\n{SpecYaml}'@ | mm vm create --spec -\n"
            : $"mm vm create --spec - <<'EOF'\n{SpecYaml}EOF\n");
        return command.ToString();
    }

    // Deploy

    public ObservableCollection<DeployStepViewModel> Steps => deployment?.Steps ?? noSteps;

    private static readonly ObservableCollection<DeployStepViewModel> noSteps = [];

    public string DeployTitle => deployment?.Title ?? "";
    public string DeployVm => deployment?.Spec.Name ?? "";
    public bool DeployLive => deployment?.IsRunning == true;
    public bool DeployComplete => deployment?.Succeeded == true;
    public bool DeployFailed => deployment?.Failed == true;
    public string? DeployError => deployment?.Error;
    public string? DeployLeftovers => deployment?.Leftovers;
    public bool HasDeployLeftovers => DeployLeftovers is not null;
    public string DeployHost => deployment is null ? "" : deployment.IsCluster ? $"{deployment.Host.Name} ({deployment.Target})" : deployment.Host.Name;
    public string StartedAt => deployment?.Started.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "";
    public string Elapsed => deployment?.Elapsed ?? "";
    public string StepCount => deployment?.StepCount ?? "";
    public RelayCommand? CancelCommand => deployment?.CancelCommand;

    public string ResultJson => deployment?.Result is not { } result ? ""
        : JsonSerializer.Serialize(DeploymentSummary.Of(result, deployment.Spec), JsonFormat.Options);

    /// <summary>Recomputes the elapsed time while a deployment runs; reads nothing from the hosts.</summary>
    public void Tick()
    {
        if (DeployLive)
        {
            deployment!.Tick();
        }
        else if (OnHardware)
        {
            OnPropertyChanged(nameof(MemoryAge));
        }
    }

    /// <summary>Stops the form's reads. A deployment it started keeps running: it's the app's.</summary>
    public void Dispose()
    {
        closed.Cancel();
        Show(null);
    }

    private Task CreateAsync()
    {
        if (!CanCreate || DeployHostNow is not { } host)
        {
            return Task.CompletedTask;
        }

        var spec = Spec.Clone();
        var secrets = new VmSecrets { AdminPassword = Secrets.AdminPassword, DomainPassword = Secrets.DomainPassword };
        services.FormMemory.Save(spec);
        Show(services.Deployments.Start(new DeployRequest(spec, secrets, host, initScript)));
        return Task.CompletedTask;
    }

    private void Show(Deployment? next)
    {
        if (deployment is not null)
        {
            deployment.PropertyChanged -= OnDeploymentChanged;
        }

        deployment = next;
        if (next is not null)
        {
            next.PropertyChanged += OnDeploymentChanged;
            page = WizardPage.Deploy;
        }

        RaiseAll();
    }

    private void OnDeploymentChanged(object? sender, PropertyChangedEventArgs e) =>
        OnPropertyChanged(e.PropertyName switch
        {
            nameof(Deployment.Elapsed) => nameof(Elapsed),
            nameof(Deployment.StepCount) => nameof(StepCount),
            _ => string.Empty,
        });

    /// <summary>Back to Review after a deployment that failed, with the form as it was; a reopened one needs its passwords again.</summary>
    private void BackToForm()
    {
        if (deployment is not { IsRunning: false } failed)
        {
            return;
        }

        if (Spec.Name != failed.Spec.Name)
        {
            Use(failed.Spec, exactly: true);
            UseInitScript(failed.Spec.InitScript, failed.InitScript);
        }

        Show(null);
        page = WizardPage.Basics;
        ShowProblems = true;
        RaiseAll();
        _ = LoadAsync();
    }

    private void CreateAnother()
    {
        if (deployment is { } made && Spec.Name != made.Spec.Name)
        {
            Use(made.Spec);
        }

        Spec.Name = "";
        Spec.Hostname = null;
        Spec.MacAddress = Spec.MacAddress is null ? null : "";
        if (Spec.StaticIPv4)
        {
            Spec.Address = "";
        }

        Spec.AssignedId = "";
        ShowProblems = false;
        Show(null);
        Page = WizardPage.Basics;
        _ = LoadAsync();
    }

    private void Go(WizardPage to)
    {
        CommandError = null;
        if (to is < WizardPage.Basics or > WizardPage.Review || Page == WizardPage.Deploy)
        {
            return;
        }

        if (to == WizardPage.Review)
        {
            ShowProblems = true;
        }

        Page = to;
        if (to == WizardPage.Review)
        {
            _ = CheckHostAsync();
        }
    }

    private string? hostCheck;
    private bool hostCheckFailed;
    private int hostChecks;

    /// <summary>What the host said about the VM the form describes; null when it hasn't been asked.</summary>
    public string? HostCheck => hostCheck;
    public bool HasHostCheck => hostCheck is not null && !hostCheckFailed;
    public bool HostCheckFailed => hostCheckFailed;

    /// <summary>Asks the host whether it could make the VM. A no is shown, and Create stays: it checks again itself.</summary>
    private async Task CheckHostAsync()
    {
        var check = ++hostChecks;
        if (!CanCreate || DeployHostNow is not { } host)
        {
            ShowHostCheck(null);
            return;
        }

        ShowHostCheck($"Checking {host.Name}…");
        var secrets = new VmSecrets { AdminPassword = Secrets.AdminPassword, DomainPassword = Secrets.DomainPassword };
        string said;
        var failed = false;
        try
        {
            said = await services.Deployer.CheckAsync(new DeployRequest(Spec.Clone(), secrets, host, initScript), closed.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e)
        {
            (said, failed) = (e.Message, true);
        }

        if (check == hostChecks)
        {
            ShowHostCheck(said, failed);
        }
    }

    private void ShowHostCheck(string? text, bool failed = false)
    {
        (hostCheck, hostCheckFailed) = (text, failed);
        OnPropertyChanged(nameof(HostCheck));
        OnPropertyChanged(nameof(HasHostCheck));
        OnPropertyChanged(nameof(HostCheckFailed));
    }

    private (string? Notes, string? Error) BuildNotes()
    {
        try
        {
            return (FirstBoot.Notes(Spec, PreviewSecrets, null, initScript, passwordSalt: "preview"), null);
        }
        catch (VmMetadataException e)
        {
            return (null, e.Message);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return (null, null);
        }
    }

    private async Task LoadOptionsAsync(PlacementTarget forTarget)
    {
        loadingOptions = true;
        optionsError = null;
        memoryReadError = null;
        ShowMemory();
        RaiseAll();
        PlacementOptions loaded;
        try
        {
            loaded = await placement.GetOptionsAsync(forTarget, closed.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e)
        {
            if (ReferenceEquals(forTarget, Target))
            {
                optionsError = $"Couldn't read {forTarget.Name}: {e.Message}";
                loadingOptions = false;
                ShowMemory();
                RaiseAll();
            }

            return;
        }

        if (!ReferenceEquals(forTarget, Target))
        {
            return;
        }

        loadingOptions = false;
        options = loaded;
        ShowMemory();
        Replace(VmHomes, loaded.VmHomes);
        Replace(Switches, loaded.Switches);
        Replace(Libraries, loaded.Libraries);
        Spec.VmHome = PreferredHome(forTarget, loaded);
        var chosenSwitch = loaded.Switches.FirstOrDefault(s => Same(s, wanted?.VirtualSwitch));
        var chosenLibrary = loaded.Libraries.FirstOrDefault(l => l.IsAt(wanted?.Library));
        if (Exactly(forTarget) && chosenSwitch is null && wanted!.VirtualSwitch.Length > 0)
        {
            Missing("virtual switch", wanted.VirtualSwitch);
        }
        else
        {
            Spec.VirtualSwitch = chosenSwitch ?? loaded.Switches.FirstOrDefault() ?? "";
        }

        if (Exactly(forTarget) && chosenLibrary is null && wanted!.Library.Length > 0)
        {
            Missing("image library in Settings at", wanted.Library);
        }
        else
        {
            Library = chosenLibrary ?? loaded.Libraries.FirstOrDefault();
        }

        if (loaded.FreeMemory.Count == 0)
        {
            optionsError = $"No host in {forTarget.Name} answered.";
        }
        else if (loaded.Libraries.Count == 0)
        {
            optionsError = $"None of the image libraries in Settings are available on {forTarget.Name}.";
        }

        RaiseAll();
    }

    /// <summary>The home wanted, if it's this target's, since it may be a folder the hosts don't list.</summary>
    private string PreferredHome(PlacementTarget forTarget, PlacementOptions loaded) =>
        wanted is { VmHome.Length: > 0 } && forTarget.Is(wanted.Target) ? wanted.VmHome : loaded.VmHomes.FirstOrDefault()?.Path ?? "";

    /// <summary>The image chosen or wanted, or a newer build of it: images are listed newest first under each name.</summary>
    private ImageRow? PreferredImage(string? chosen)
    {
        if ((chosen is { Length: > 0 } ? chosen : wanted?.Image) is not { Length: > 0 } file)
        {
            return Images.FirstOrDefault();
        }

        var name = new ImageInfo(file, null, 0, default, null).Name;
        return (chosen is { Length: > 0 } || wanted?.Name.Length > 0 ? Images.FirstOrDefault(i => Same(i.FileName, file)) : null)
            ?? Images.FirstOrDefault(i => Same(i.Name, name))
            ?? (lastImage is null ? null : Images.FirstOrDefault(i => i.Image.Os == Spec.Os))
            ?? Images.FirstOrDefault();
    }

    private async Task LoadImagesAsync(ImageLibrary from)
    {
        SetImagesError(null);
        var read = new object();
        SetImagesRead(read);
        IReadOnlyList<ImageInfo> images;
        try
        {
            images = await placement.GetImagesAsync(from, closed.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e)
        {
            if (ReferenceEquals(from, Library))
            {
                SetImagesError($"Couldn't read {from.Name}: {e.Message}");
            }

            return;
        }
        finally
        {
            if (ReferenceEquals(read, imagesRead))
            {
                SetImagesRead(null);
            }
        }

        if (!ReferenceEquals(from, Library))
        {
            return;
        }

        var chosen = Spec.Image;
        Replace(Images, images.Select(i => new ImageRow(i)));
        if (chosen.Length == 0 && Exactly(Target) && from.IsAt(wanted!.Library) && wanted.Image.Length > 0)
        {
            var os = Spec.Os;
            Image = Images.FirstOrDefault(i => Same(i.FileName, wanted.Image));
            Spec.Os = os;
            if (image is null)
            {
                Missing("image", wanted.Image);
            }
        }
        else
        {
            Image = PreferredImage(chosen.Length > 0 ? chosen : lastImage);
        }

        if (Images.Count == 0)
        {
            SetImagesError($"{from.Name} has no images.");
        }
    }

    private void SetImagesRead(object? read)
    {
        imagesRead = read;
        OnPropertyChanged(nameof(IsLoadingImages));
    }

    private void SetImagesError(string? error)
    {
        if (Set(ref imagesError, error, nameof(ImagesError)))
        {
            OnPropertyChanged(nameof(HasImagesError));
            OnPropertyChanged(nameof(LoadError));
            OnPropertyChanged(nameof(HasLoadError));
        }
    }

    public bool HasImagesError => imagesError is not null;

    private void OnSpecChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(VmSpec.Os):
                Spec.SecureBootTemplate = Spec.Os == GuestOs.Linux ? Core.Deployment.SecureBootTemplates.Uefi : Core.Deployment.SecureBootTemplates.Windows;
                OnPropertyChanged(nameof(IsLinux));
                OnPropertyChanged(nameof(IsWindows));
                OnPropertyChanged(nameof(SecureBootHint));
                OnPropertyChanged(nameof(InitScriptHint));
                break;
            case nameof(VmSpec.Name):
                if (Spec.AssignedId.Length == 0 || Spec.AssignedId == previousName)
                {
                    Spec.AssignedId = Spec.Name.ToLowerInvariant();
                }

                previousName = Spec.Name.ToLowerInvariant();
                break;
            case nameof(VmSpec.StaticIPv4):
                OnPropertyChanged(nameof(IsDhcp));
                OnPropertyChanged(nameof(IsStatic));
                break;
            case nameof(VmSpec.VlanId):
                OnPropertyChanged(nameof(UseVlan));
                break;
            case nameof(VmSpec.Target):
                ShowMemory();
                break;
            case nameof(VmSpec.MacAddress):
                OnPropertyChanged(nameof(ManualMac));
                OnPropertyChanged(nameof(MacHint));
                break;
        }

        OnPropertyChanged(nameof(FolderHint));
        OnPropertyChanged(nameof(MemoryShort));
        OnPropertyChanged(nameof(MemoryMb));
        OnPropertyChanged(nameof(Subject));
        OnPropertyChanged(nameof(IdentitySize));
        OnPropertyChanged(nameof(IdentityOverBudget));
        OnPropertyChanged(nameof(Title));
        RaiseValidation();
    }

    private string previousName = "";

    private void RaiseValidation()
    {
        problems = null;
        notes = null;
        foreach (var name in (string[])
        [
            nameof(Problems), nameof(ValidationPassed), nameof(ValidationFailed), nameof(ValidationText), nameof(NameError), nameof(HomeError),
            nameof(HostnameError), nameof(ImageError), nameof(ProcessorError), nameof(MemoryError), nameof(SwitchError),
            nameof(VlanError), nameof(MacError), nameof(AddressError), nameof(GatewayError), nameof(DnsError),
            nameof(AlternateDnsError), nameof(SearchDomainError), nameof(TargetError), nameof(LibraryError), nameof(SecureBootError), nameof(StaticIPv4Error),
            nameof(TenantError), nameof(AssignedIdError), nameof(SecurityTagsError), nameof(IdentityError), nameof(AdminUserError),
            nameof(ConfirmPasswordError), nameof(ConfirmDomainPasswordError),
            nameof(PasswordError), nameof(SshKeyError), nameof(InitScriptError), nameof(DomainError), nameof(DomainUserError),
            nameof(DomainPasswordError), nameof(CanCreate),
        ])
        {
            OnPropertyChanged(name);
        }

        if (Page == WizardPage.Review)
        {
            OnPropertyChanged(nameof(ReviewSections));
            OnPropertyChanged(nameof(NotesPreview));
            OnPropertyChanged(nameof(NotesSize));
        }

        CreateCommand.RaiseCanExecuteChanged();
    }

    private void RaiseAll()
    {
        problems = null;
        notes = null;
        OnPropertyChanged(string.Empty);
        CreateCommand.RaiseCanExecuteChanged();
    }

    private static void Replace<T>(ObservableCollection<T> collection, IEnumerable<T> items)
    {
        collection.Clear();
        foreach (var item in items)
        {
            collection.Add(item);
        }
    }

    private static string KeyDisplay(string key)
    {
        var parts = key.Split(' ', 3);
        var body = parts.Length > 1 && parts[1].Length > 4 ? "…" + parts[1][^4..] : "";
        return string.Join(' ', new[] { parts[0], body, parts.Length > 2 ? parts[2] : "" }.Where(p => p.Length > 0));
    }
}
