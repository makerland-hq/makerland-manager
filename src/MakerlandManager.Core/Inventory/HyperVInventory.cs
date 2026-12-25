using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using MakerlandManager.Core.Deployment;
using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Settings;
using Proof.Notes;

namespace MakerlandManager.Core.Inventory;

/// <summary>
/// Reads the hosts in the settings, and the other nodes of their clusters, in parallel: one call per host for each
/// view. Every read goes to the hosts.
/// </summary>
public sealed partial class HyperVInventory(HostPool pool, Func<ClientSettings> current, TimeProvider? time = null) : IInventorySource, IPlacementSource
{
    public HyperVInventory(HostPool pool, ClientSettings settings, TimeProvider? time = null)
        : this(pool, () => settings, time)
    {
    }

    private ClientSettings Settings => current();

    private readonly TimeProvider time = time ?? TimeProvider.System;

    /// <summary>
    /// Where the clusters and hosts of the last read are kept, so <see cref="GetKnown"/> can group the hosts before
    /// any is read. Null keeps nothing.
    /// </summary>
    public string? TopologyPath { get; init; }

    /// <summary>The address each host was reached at, by its short name.</summary>
    private readonly ConcurrentDictionary<string, string> addresses = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long one host gets to answer before it is shown as offline.</summary>
    public TimeSpan HostTimeout { get; init; } = TimeSpan.FromSeconds(45);

    public InventorySnapshot? GetKnown()
    {
        var topology = ReadTopology();
        var clustered = topology.Clusters.SelectMany(c => c.Nodes).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var standalone = topology.Hosts
            .Concat(Settings.Hosts.Select(ShortName))
            .Where(h => !clustered.Contains(h))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(h => new HostSummary(h, null, false, 0))
            .ToList();
        var clusters = topology.Clusters
            .Select(c => new ClusterSummary(c.Name, c.Nodes.Select(n => new HostSummary(n, c.Name, false, 0)).ToList()))
            .ToList();
        return clusters.Count + standalone.Count == 0 ? null : new InventorySnapshot(clusters, standalone, Settings.Libraries, [], default);
    }

    public async Task<InventorySnapshot> GetAsync(IProgress<InventoryProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var reads = await ReadAllAsync<InventoryFacts>("Get-MmInventory", f => f.Host, progress, r => r.Facts?.Vms.Length ?? 0, cancellationToken);
        var vms = reads.Values
            .Where(r => r.Facts is not null)
            .SelectMany(r => r.Facts!.Vms.Select(vm => Summarize(vm, r.Name, r.Facts.Host)))
            .OrderBy(vm => vm.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var (clusters, standalone) = Arrange(reads, r => r.Facts?.Host, r => r.Facts?.Vms.Length ?? 0);
        WriteTopology(clusters, standalone);
        return new InventorySnapshot(clusters, standalone, Settings.Libraries, vms, time.GetUtcNow());
    }

    public async Task<IReadOnlyList<PlacementTarget>> GetTargetsAsync(CancellationToken cancellationToken = default)
    {
        var reads = await ReadAllAsync<HostFacts>("Get-MmHost", f => f, null, _ => 0, cancellationToken);
        var (clusters, standalone) = Arrange(reads, r => r.Facts, _ => 0);
        return
        [
            .. clusters.Select(c => new PlacementTarget(c.Name, true, c.Nodes.Where(n => n.Online).Select(n => Find(n.Name)).ToList())),
            .. clusters.SelectMany(c => c.Nodes).Concat(standalone).Where(h => h.Online).Select(h => new PlacementTarget(h.Name, false, [Find(h.Name)])),
        ];
    }

    public async Task<PlacementOptions> GetOptionsAsync(PlacementTarget target, CancellationToken cancellationToken = default)
    {
        var facts = (await Task.WhenAll(target.Nodes.Select(async node =>
            (Node: node, Facts: await TryReadAsync<HostFacts>(node.Address, "Get-MmHost", cancellationToken)))))
            .Where(n => n.Facts.Facts is not null)
            .Select(n => (n.Node, Facts: n.Facts.Facts!))
            .ToList();

        var csvs = facts.SelectMany(f => f.Facts.Cluster?.Csvs ?? []).Distinct(StringComparer.OrdinalIgnoreCase);
        var homes = target.IsCluster
            ? csvs.ToList()
            : csvs.Concat(facts.Select(f => f.Facts.VmHome).OfType<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var fileSystems = facts
            .SelectMany(f => f.Facts.FileSystems ?? [])
            .ToLookup(v => v.Key, v => v.Value, StringComparer.OrdinalIgnoreCase);

        // A clustered VM can move to any node, so it can use only the switches every node has.
        var switches = facts.Count == 0 ? [] : facts
            .Select(f => (IEnumerable<string>)f.Facts.Switches)
            .Aggregate((all, next) => all.Intersect(next, StringComparer.OrdinalIgnoreCase))
            .ToList();

        var names = facts.SelectMany(f => new[] { f.Node.Name, f.Facts.Cluster?.Name }).Append(target.Name).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new PlacementOptions(
            target,
            homes.Select(h => new VmHome(h, fileSystems[h].FirstOrDefault())).ToList(),
            switches,
            Settings.Libraries.Where(l => names.Contains(l.ReadableFrom) || names.Contains(ShortName(l.ReadableFrom))).ToList(),
            facts.Select(f => new HostMemory(f.Node, f.Facts.FreeMemory, f.Facts.TotalMemory)).ToList(),
            facts.ToDictionary(f => f.Node.Name, f => f.Facts.Refresher, StringComparer.OrdinalIgnoreCase),
            time.GetUtcNow());
    }

    public async Task<IReadOnlyList<ImageInfo>> GetImagesAsync(ImageLibrary library, CancellationToken cancellationToken = default)
    {
        await pool.CheckSignInAsync(cancellationToken);
        var host = await FindReaderAsync(library, cancellationToken);
        var listing = await ReadAsync<ImageListing>(host.Address, "Get-MmImages", new Dictionary<string, object?> { ["Path"] = library.Path }, cancellationToken);
        return listing.Images
            .Select(i =>
            {
                var build = ReadBuild(i.Build, i.BuildPath);
                return new ImageInfo(i.Name, GuessOs(build?.Os) ?? GuessOs(i.Name), i.Size, i.Modified, build);
            })
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(i => i.Modified)
            .ToList();
    }

    private sealed record HostRead<T>(string Name, string Address, T? Facts, string? Error) where T : class;

    /// <summary>
    /// Reads every configured host, then any node of their clusters that wasn't configured, under the domain of the
    /// host that named it. <paramref name="progress"/> hears of each host as it answers or fails.
    /// </summary>
    private async Task<Dictionary<string, HostRead<T>>> ReadAllAsync<T>(
        string function,
        Func<T, HostFacts> host,
        IProgress<InventoryProgress>? progress,
        Func<HostRead<T>, int> vmCount,
        CancellationToken cancellationToken)
        where T : class
    {
        await pool.CheckSignInAsync(cancellationToken);
        var reads = new Dictionary<string, HostRead<T>>(StringComparer.OrdinalIgnoreCase);
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = Settings.Hosts.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var done = new List<HostSummary>();
        progress?.Report(new InventoryProgress(0, pending.Count, []));
        while (pending.Count > 0)
        {
            tried.UnionWith(pending);
            await Task.WhenAll(pending.Select(async address =>
            {
                var read = await TryReadAsync<T>(address, function, cancellationToken);
                var name = read.Facts is { } facts ? host(facts).Name.ToLowerInvariant() : ShortName(read.Address);
                read = read with { Name = name };
                lock (reads)
                {
                    reads[name] = read;
                    addresses[name] = read.Address;
                    done.Add(new HostSummary(name, read.Facts is { } f ? host(f).Cluster?.Name.ToLowerInvariant() : null, read.Facts is not null, vmCount(read), read.Error));
                    progress?.Report(new InventoryProgress(done.Count, tried.Count, done.ToList()));
                }
            }));

            pending = reads.Values
                .Where(r => r.Facts is not null)
                .SelectMany(r => (host(r.Facts!).Cluster?.Nodes ?? []).Select(n => (Node: n.Name.ToLowerInvariant(), From: r.Address)))
                .Where(n => !reads.ContainsKey(n.Node))
                .Select(n => HostRef.At(n.From).Peer(n.Node).Address)
                .Where(a => !tried.Contains(a))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return reads;
    }

    private async Task<HostRead<T>> TryReadAsync<T>(string address, string function, CancellationToken cancellationToken) where T : class
    {
        try
        {
            var facts = await ReadAsync<T>(address, function, null, cancellationToken);
            return new HostRead<T>(ShortName(address), address, facts, null);
        }
        catch (HostCommandException e)
        {
            return new HostRead<T>(ShortName(address), address, null, e.InnerException?.Message ?? e.Message);
        }
    }

    /// <exception cref="HostCommandException">The host failed, or didn't answer within <see cref="HostTimeout"/>.</exception>
    private async Task<T> ReadAsync<T>(string address, string function, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken) where T : class
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(HostTimeout);
        try
        {
            return await pool.ReadAsync(address, s => HostBundle.InvokeAsync<T>(s, function, parameters, timeout.Token), timeout.Token)
                .WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            pool.Abandon(address);
            var why = $"No answer in {HostTimeout.TotalSeconds:0} s.";
            throw new HostCommandException(address, why, new TimeoutException(why));
        }
    }

    /// <summary>Clusters by name with every node their members name, and the hosts in no cluster.</summary>
    private static (IReadOnlyList<ClusterSummary>, IReadOnlyList<HostSummary>) Arrange<T>(
        Dictionary<string, HostRead<T>> reads, Func<HostRead<T>, HostFacts?> host, Func<HostRead<T>, int> vmCount)
        where T : class
    {
        HostSummary Summary(string name, string? cluster) => reads.TryGetValue(name, out var read)
            ? new HostSummary(name, cluster, read.Facts is not null, vmCount(read), read.Error)
            : new HostSummary(name, cluster, false, 0, "Not reached.");

        var clusters = reads.Values
            .Select(host)
            .Where(f => f?.Cluster is not null)
            .GroupBy(f => f!.Cluster!.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ClusterSummary(
                g.Key.ToLowerInvariant(),
                g.SelectMany(f => f!.Cluster!.Nodes.Select(n => n.Name.ToLowerInvariant()))
                    .Distinct()
                    .Order(StringComparer.OrdinalIgnoreCase)
                    .Select(n => Summary(n, g.Key.ToLowerInvariant()))
                    .ToList()))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var clustered = clusters.SelectMany(c => c.Nodes).Select(n => n.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var standalone = reads.Keys
            .Where(n => !clustered.Contains(n))
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(n => Summary(n, null))
            .ToList();
        return (clusters, standalone);
    }

    private static VmSummary Summarize(VmFacts vm, string host, HostFacts facts)
    {
        var provisioning = Provisioning.None;
        VmIdentitySummary? identity = null;
        IReadOnlyList<string>? sensitive = null, served = null;
        try
        {
            if (VmMetadataBlock.Find(vm.Notes) is { } block)
            {
                var given = block.Serve(defaultHostname: null);
                var identityOnly = block.Identity is not null && block.SensitiveCount == 0
                    && given is { UserData: null, NetworkData: null } && !given.MetaData.EnumerateObject().Any();
                provisioning = block.Provisioning switch
                {
                    ProvisioningStatus.Complete => Provisioning.Complete,
                    ProvisioningStatus.Failed => Provisioning.Failed,
                    _ when identityOnly => Provisioning.IdentityOnly,
                    _ => Provisioning.Pending,
                };
                identity = block.Identity is { } i ? new VmIdentitySummary(i.Tenant, i.AssignedId, i.SecurityTags) : null;
                sensitive = block.SensitiveCount > 0 ? [block.SensitiveCount == 1 ? "1 value" : $"{block.SensitiveCount} values"] : null;
                var serve = block.Serve(vm.Name.ToLowerInvariant());
                var names = new List<string> { "meta-data" };
                if (serve.NetworkData is not null)
                {
                    names.Add("network-data");
                }

                if (serve.UserData is not null)
                {
                    names.Add("user-data");
                }

                served = names;
            }
        }
        catch (VmMetadataException)
        {
            // The refresher refuses such a block, so the VM is served nothing from it.
            provisioning = Provisioning.Failed;
        }

        var clustered = facts.Cluster?.Vms.Contains(vm.Id, StringComparer.OrdinalIgnoreCase) ?? false;
        return new VmSummary(
            vm.Name,
            Guid.TryParse(vm.Id, out var id) ? id : Guid.Empty,
            State(vm.State),
            host,
            clustered ? facts.Cluster!.Name.ToLowerInvariant() : null,
            vm.Cpus,
            vm.MemoryMb << 20,
            GuestAddress.Pick(vm.Ips),
            identity,
            provisioning,
            SensitiveUncleared: sensitive,
            Served: served,
            RefresherVersion: facts.Refresher,
            Disk: vm.Disks.Length switch
            {
                0 => null,
                1 => vm.Disks[0],
                var n => $"{vm.Disks[0]} (+{n - 1} more)",
            },
            Network: vm.Switch is null ? null : vm.Vlan is { } vlan ? $"{vm.Switch} · VLAN {vlan}" : vm.Switch,
            Generation: vm.Generation is not { } generation ? null : vm.SecureBoot ? $"{generation}, Secure Boot" : $"{generation}");
    }

    /// <summary>Msvm_ComputerSystem.EnabledState.</summary>
    private static VmState State(int enabledState) => enabledState switch
    {
        2 => VmState.Running,
        3 => VmState.Off,
        6 or 32769 => VmState.Saved,
        9 or 32768 => VmState.Paused,
        _ => VmState.Other,
    };

    public async Task<HostRef> FindReaderAsync(ImageLibrary library, CancellationToken cancellationToken)
    {
        if (addresses.IsEmpty)
        {
            await ReadAllAsync<HostFacts>("Get-MmHost", f => f, null, _ => 0, cancellationToken);
        }

        if (addresses.TryGetValue(ShortName(library.ReadableFrom), out var address))
        {
            return new HostRef(ShortName(address), address);
        }

        // A cluster: any node that answers.
        foreach (var (_, candidate) in addresses.OrderBy(a => a.Key, StringComparer.OrdinalIgnoreCase))
        {
            var facts = await TryReadAsync<HostFacts>(candidate, "Get-MmHost", cancellationToken);
            if (string.Equals(facts.Facts?.Cluster?.Name, ShortName(library.ReadableFrom), StringComparison.OrdinalIgnoreCase))
            {
                return HostRef.At(candidate);
            }
        }

        throw new HostCommandException(library.ReadableFrom, $"No reachable host can read library {library.Name}.");
    }

    private sealed record Topology(IReadOnlyList<TopologyCluster> Clusters, IReadOnlyList<string> Hosts);

    private sealed record TopologyCluster(string Name, IReadOnlyList<string> Nodes);

    private Topology ReadTopology()
    {
        try
        {
            if (TopologyPath is not null && File.Exists(TopologyPath))
            {
                return JsonSerializer.Deserialize<Topology>(File.ReadAllText(TopologyPath), HostBundle.Json) ?? new([], []);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return new([], []);
    }

    /// <summary>Keeps names only, never anything read from a VM.</summary>
    private void WriteTopology(IReadOnlyList<ClusterSummary> clusters, IReadOnlyList<HostSummary> standalone)
    {
        if (TopologyPath is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(TopologyPath)!);
            var temp = TopologyPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(
                new Topology(clusters.Select(c => new TopologyCluster(c.Name, c.Nodes.Select(n => n.Name).ToList())).ToList(), standalone.Select(h => h.Name).ToList()),
                HostBundle.Json));
            File.Move(temp, TopologyPath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>A host by name, at the address it was last reached at.</summary>
    public HostRef Find(string name) => addresses.TryGetValue(name, out var address) ? new HostRef(HostRef.ShortName(name), address) : HostRef.At(name);

    private static string ShortName(string address) => HostRef.ShortName(address);

    private static ImageBuild? ReadBuild(string? json, string path)
    {
        if (json is null)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            string? Text(params string[] names) => names
                .Select(n => root.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null)
                .FirstOrDefault(v => v is not null);

            return new ImageBuild(
                Text("proofVersion", "proof_version"),
                Text("os") ?? "Unknown",
                Text("agent"),
                DateTimeOffset.TryParse(Text("built", "buildTime", "build_time"), out var built) ? built : default,
                path);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static GuestOs? GuessOs(string? text) =>
        text is null ? null
        : WindowsName().IsMatch(text) ? GuestOs.Windows
        : LinuxName().IsMatch(text) ? GuestOs.Linux
        : null;

    [GeneratedRegex(@"windows|^win|ws20\d\d|server-?20\d\d", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsName();

    [GeneratedRegex(@"linux|ubuntu|debian|rhel|rocky|alma|fedora|centos|suse", RegexOptions.IgnoreCase)]
    private static partial Regex LinuxName();
}

internal sealed record InventoryFacts(HostFacts Host, VmFacts[] Vms);

internal sealed record HostFacts(string Name, long FreeMemory, long TotalMemory, string? VmHome, string? Refresher, string[] Switches, ClusterFacts? Cluster, Dictionary<string, string>? FileSystems = null);

internal sealed record ClusterFacts(string Name, NodeFacts[] Nodes, string[] Vms, string[] Csvs);

internal sealed record NodeFacts(string Name, int State);

internal sealed record VmFacts(
    string Id,
    string Name,
    int State,
    int? Generation,
    bool SecureBoot,
    int Cpus,
    long MemoryMb,
    string[] Disks,
    string? Switch,
    int? Vlan,
    string[] Ips,
    string Notes);

internal sealed record ImageListing(ImageFacts[] Images);

internal sealed record ImageFacts(string Name, long Size, DateTimeOffset Modified, string? Build, string BuildPath);
