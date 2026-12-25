using MakerlandManager.Core.Deployment;
using System.Collections.Concurrent;
using System.Management.Automation;
using System.Text.Json;
using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Inventory;
using MakerlandManager.Core.Settings;

namespace MakerlandManager.Tests;

public static class Fake
{
    /// <summary>Hosts that answer the bundle's functions from canned facts. A host with no facts can't be reached.</summary>
    public sealed class FakeHosts : IHostSessions
    {
        public Dictionary<string, object> Facts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, object[]> Vms { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentBag<string> Opened { get; } = [];
        public ConcurrentBag<string> Scripts { get; } = [];
        public ConcurrentBag<string> Closed { get; } = [];
        public bool SignedIn { get; set; } = true;

        public Task CheckSignInAsync(CancellationToken cancellationToken = default) =>
            SignedIn ? Task.CompletedTask : Task.FromException(new SignInRequiredException("Run step ssh login, then refresh."));

        public Task<IHostSession> OpenAsync(string host, CancellationToken cancellationToken = default)
        {
            Opened.Add(host);
            return Facts.ContainsKey(host)
                ? Task.FromResult<IHostSession>(new Session(this, host))
                : Task.FromException<IHostSession>(new HostCommandException(host, "Connection refused", disconnected: true));
        }

        private sealed class Session(FakeHosts hosts, string host) : IHostSession
        {
            public string Host => host;

            public Task<IReadOnlyList<PSObject>> InvokeAsync(string script, IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken cancellationToken = default)
            {
                hosts.Scripts.Add(script);
                var call = script.Split('\n')[^1];
                object result = call.StartsWith("Get-MmInventory", StringComparison.Ordinal)
                    ? new { host = hosts.Facts[host], vms = hosts.Vms.GetValueOrDefault(host, []) }
                    : hosts.Facts[host];
                return Task.FromResult<IReadOnlyList<PSObject>>([new PSObject(JsonSerializer.Serialize(result))]);
            }

            public ValueTask DisposeAsync()
            {
                hosts.Closed.Add(host);
                return ValueTask.CompletedTask;
            }
        }
    }

    public static object Host(string name, string? cluster = null, string[]? nodes = null, string[]? clusteredVms = null, string[]? switches = null, long free = 8L << 30) => new
    {
        bundle = 1,
        name = name.ToUpperInvariant(),
        freeMemory = free,
        totalMemory = 32L << 30,
        vmHome = @"C:\ProgramData\Microsoft\Windows\Hyper-V",
        refresher = "0.4.0-beta2",
        switches = switches ?? ["vSwitch-Trunk"],
        cluster = cluster is null ? null : new
        {
            name = cluster,
            nodes = (nodes ?? []).Select(n => new { name = n, state = 0 }).ToArray(),
            vms = clusteredVms ?? [],
            csvs = new[] { @"C:\ClusterStorage\Volume1" },
        },
        fileSystems = new Dictionary<string, string> { [@"C:\ClusterStorage\Volume1"] = "ReFS" },
    };

    public static object Vm(string id, string name, string notes = "", int state = 2) => new
    {
        id,
        name,
        state,
        generation = 2,
        secureBoot = true,
        cpus = 4,
        memoryMb = 8192,
        dynamic = false,
        disks = new[] { $@"C:\ClusterStorage\Volume1\{name}\osdisk.vhdx" },
        macs = new[] { "00155D000001" },
        @switch = "vSwitch-Trunk",
        vlan = 20,
        ips = new[] { "fe80::1", "169.254.1.1", "10.20.0.22" },
        notes,
    };

    public const string Id1 = "11111111-2222-3333-4444-555555555501";
    public const string Id2 = "11111111-2222-3333-4444-555555555502";

    public static (HyperVInventory Inventory, FakeHosts Hosts) Lab(string[]? configured = null, string? topologyPath = null)
    {
        var hosts = new FakeHosts();
        string[] nodes = ["hv01", "hv02", "hv03"];
        foreach (var node in nodes)
        {
            hosts.Facts[$"{node}.lab.example"] = Host(node, "lab-cl01", nodes, [Id1.ToLowerInvariant()]);
        }

        hosts.Facts.Remove("hv03.lab.example");
        hosts.Vms["hv01.lab.example"] =
        [
            Vm(Id1, "k8s-w-01", "Owner: me\r\n#proof-metadata-begin\r\nidentity: { tenant: acme, assigned-id: k8s-w-01, security-tags: [web] }\r\nprovisioning: complete\r\n#proof-metadata-end\r\n"),
        ];
        hosts.Vms["hv02.lab.example"] = [Vm(Id2, "files01", "#proof-metadata-begin\nnot: [valid\n#proof-metadata-end\n", state: 3)];
        var settings = new ClientSettings { Hosts = configured ?? ["hv01.lab.example"] };
        return (new HyperVInventory(new HostPool(hosts), settings) { TopologyPath = topologyPath }, hosts);
    }
}

public class HyperVInventoryTests
{
    private const string Id1 = Fake.Id1;
    private const string Id2 = Fake.Id2;

    private static (HyperVInventory Inventory, Fake.FakeHosts Hosts) Lab(params string[] configured) =>
        Fake.Lab(configured.Length > 0 ? configured : null);

    private static object Host(string name, string? cluster = null, string[]? nodes = null, string[]? clusteredVms = null, string[]? switches = null, long free = 8L << 30) =>
        Fake.Host(name, cluster, nodes, clusteredVms, switches, free);

    [Fact]
    public async Task FindsTheOtherNodesOfAClusterAndShowsWhichAreOffline()
    {
        var (inventory, hosts) = Lab();
        var snapshot = await inventory.GetAsync(cancellationToken: TestContext.Current.CancellationToken);

        var cluster = Assert.Single(snapshot.Clusters);
        Assert.Equal("lab-cl01", cluster.Name);
        Assert.Equal(["hv01", "hv02", "hv03"], cluster.Nodes.Select(n => n.Name));
        Assert.Equal([true, true, false], cluster.Nodes.Select(n => n.Online));
        Assert.Contains("Connection refused", cluster.Nodes[2].Error);
        Assert.Empty(snapshot.StandaloneHosts);
        Assert.Contains("hv03.lab.example", hosts.Opened);
    }

    [Fact]
    public async Task SummarizesEachVmFromItsHostAndItsNotes()
    {
        var (inventory, _) = Lab();
        var vms = (await inventory.GetAsync(cancellationToken: TestContext.Current.CancellationToken)).Vms;

        var k8s = vms.Single(v => v.Name == "k8s-w-01");
        Assert.Equal(("hv01", "lab-cl01", VmState.Running, 8L << 30, "10.20.0.22"), (k8s.Host, k8s.Cluster, k8s.State, k8s.MemoryBytes, k8s.IPv4));
        Assert.Equal(Provisioning.Complete, k8s.Provisioning);
        Assert.Equal(("acme", "k8s-w-01"), (k8s.Identity!.Tenant, k8s.Identity.AssignedId));
        Assert.Equal(["web"], k8s.Identity.SecurityTags);
        Assert.Equal("vSwitch-Trunk · VLAN 20", k8s.Network);
        Assert.Equal("2, Secure Boot", k8s.Generation);

        var files = vms.Single(v => v.Name == "files01");
        Assert.Null(files.Cluster);
        Assert.Equal(VmState.Off, files.State);
        Assert.Equal(Provisioning.Failed, files.Provisioning);
    }

    [Fact]
    public async Task EveryCallCarriesTheBundleAndStandsAlone()
    {
        var (inventory, hosts) = Lab();
        await inventory.GetAsync(cancellationToken: TestContext.Current.CancellationToken);
        await inventory.GetAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.All(hosts.Scripts, s =>
        {
            Assert.StartsWith("param()", s, StringComparison.Ordinal);
            Assert.Contains("function Get-MmInventory", s, StringComparison.Ordinal);
            Assert.DoesNotContain("$global:", s, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task PlacementOnAClusterOffersWhatEveryNodeShares()
    {
        var (inventory, hosts) = Lab("hv01.lab.example", "hv02.lab.example");
        hosts.Facts["hv02.lab.example"] = Host("hv02", "lab-cl01", ["hv01", "hv02", "hv03"], switches: ["vSwitch-Trunk", "Storage"], free: 20L << 30);

        var targets = await inventory.GetTargetsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["lab-cl01 (cluster)", "hv01", "hv02"], targets.Select(t => t.Display));

        var options = await inventory.GetOptionsAsync(targets[0], TestContext.Current.CancellationToken);
        Assert.Equal(["vSwitch-Trunk"], options.Switches);
        Assert.Equal([new VmHome(@"C:\ClusterStorage\Volume1", "ReFS")], options.VmHomes);
        Assert.Equal(new HostRef("hv02", "hv02.lab.example"), options.BuildHost(VmTarget.OnCluster("lab-cl01"), null, out _));
    }

    [Fact]
    public async Task ASessionThatDroppedIsReopenedOnce()
    {
        var sessions = new FlakySessions();
        await using var pool = new HostPool(sessions);

        Assert.Equal("ok", await pool.ReadAsync("hv01", async s => (string)(await s.InvokeAsync("x"))[0].BaseObject, TestContext.Current.CancellationToken));
        Assert.Equal(2, sessions.Opened);
    }

    [Fact]
    public async Task AReadCutOffBySigningOutIsNotRetried()
    {
        var sessions = new SignOutSessions();
        await using var pool = new HostPool(sessions);

        var read = pool.ReadAsync("hv01", async s => (await s.InvokeAsync("x")).Count, TestContext.Current.CancellationToken);
        sessions.SignedIn = false;
        await Assert.ThrowsAsync<SignInRequiredException>(() => pool.CheckSignInAsync(TestContext.Current.CancellationToken));

        await Assert.ThrowsAsync<SignInRequiredException>(() => read);
        Assert.Equal(1, sessions.Opened);
    }

    /// <summary>Sessions whose calls wait until the session is closed, then fail as disconnected.</summary>
    private sealed class SignOutSessions : IHostSessions
    {
        public int Opened;
        public bool SignedIn = true;

        public Task CheckSignInAsync(CancellationToken cancellationToken = default) =>
            SignedIn ? Task.CompletedTask : Task.FromException(new SignInRequiredException("Sign in, then try again."));

        public Task<IHostSession> OpenAsync(string host, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Opened);
            return Task.FromResult<IHostSession>(new Session(host));
        }

        private sealed class Session(string host) : IHostSession
        {
            private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public string Host => host;

            public async Task<IReadOnlyList<PSObject>> InvokeAsync(string script, IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken cancellationToken = default)
            {
                await closed.Task;
                throw new HostCommandException(host, "The session was closed.", disconnected: true);
            }

            public ValueTask DisposeAsync()
            {
                closed.TrySetResult();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class FlakySessions : IHostSessions
    {
        public int Opened;

        public Task<IHostSession> OpenAsync(string host, CancellationToken cancellationToken = default) =>
            Task.FromResult<IHostSession>(new Session(host, Interlocked.Increment(ref Opened) == 1));

        private sealed class Session(string host, bool dropped) : IHostSession
        {
            public string Host => host;

            public Task<IReadOnlyList<PSObject>> InvokeAsync(string script, IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken cancellationToken = default) =>
                dropped
                    ? Task.FromException<IReadOnlyList<PSObject>>(new HostCommandException(host, "The pipe is broken.", disconnected: true))
                    : Task.FromResult<IReadOnlyList<PSObject>>([new PSObject("ok")]);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}

public class HungSessionTests
{
    private sealed class Sessions : IHostSessions
    {
        public int Opened;

        public Task<IHostSession> OpenAsync(string host, CancellationToken cancellationToken = default) =>
            Task.FromResult<IHostSession>(new Hung(host, Interlocked.Increment(ref Opened)));

        private sealed class Hung(string host, int number) : IHostSession
        {
            public string Host => host;

            // The first never answers, whatever is canceled; nor does it close.
            public async Task<IReadOnlyList<PSObject>> InvokeAsync(string script, IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken cancellationToken = default)
            {
                if (number == 1)
                {
                    await Task.Delay(Timeout.Infinite, CancellationToken.None);
                }

                throw new HostCommandException(host, "second session");
            }

            public ValueTask DisposeAsync() => new(Task.Delay(Timeout.Infinite));
        }
    }

    [Fact]
    public async Task ASessionThatStopsAnsweringIsReplaced()
    {
        var sessions = new Sessions();
        var inventory = new HyperVInventory(new HostPool(sessions), () => new ClientSettings { Hosts = ["hv01"] }) { HostTimeout = TimeSpan.FromMilliseconds(50) };
        var first = await inventory.GetAsync(null, TestContext.Current.CancellationToken);
        Assert.StartsWith("No answer in", first.StandaloneHosts.Single().Error);
        await inventory.GetAsync(null, TestContext.Current.CancellationToken);
        Assert.Equal(2, sessions.Opened);
    }
}

public class InventoryStoreTests
{
    [Fact]
    public async Task ARefreshAfterAChangeReadsAgain()
    {
        var source = new GatedSource();
        var store = new InventoryStore(source);
        var before = store.RefreshAsync(TestContext.Current.CancellationToken);
        var after = store.RefreshAgainAsync(TestContext.Current.CancellationToken);
        source.Next.SetException(new InvalidOperationException("No."));
        await Assert.ThrowsAsync<InvalidOperationException>(() => before);
        await Assert.ThrowsAsync<InvalidOperationException>(() => after);
        Assert.Equal(2, source.Reads);
    }

    private sealed class GatedSource : IInventorySource
    {
        public int Reads;
        public TaskCompletionSource<InventorySnapshot> Next { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public InventorySnapshot? GetKnown() => null;

        public HostRef Find(string host) => HostRef.At(host);

        public Task<InventorySnapshot> GetAsync(IProgress<InventoryProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Reads);
            return Next.Task;
        }
    }

    private static InventorySnapshot Empty() => new([], [], [], [], DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task RefreshesAskedForTogetherShareOneRead()
    {
        var source = new GatedSource();
        var store = new InventoryStore(source);
        var changed = 0;
        store.Changed += (_, _) => Interlocked.Increment(ref changed);

        var first = store.RefreshAsync(TestContext.Current.CancellationToken);
        var second = store.RefreshAsync(TestContext.Current.CancellationToken);
        var snapshot = Empty();
        source.Next.SetResult(snapshot);

        Assert.Same(snapshot, await first);
        Assert.Same(snapshot, await second);
        Assert.Same(snapshot, store.Current);
        Assert.Equal((1, 1), (source.Reads, changed));
    }

    [Fact]
    public async Task AFailedRefreshKeepsTheLastSnapshot()
    {
        var source = new GatedSource();
        var store = new InventoryStore(source);
        var snapshot = Empty();
        source.Next.SetResult(snapshot);
        await store.RefreshAsync(TestContext.Current.CancellationToken);

        source.Next = new TaskCompletionSource<InventorySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Next.SetException(new HostCommandException("hv01", "down"));
        await Assert.ThrowsAsync<HostCommandException>(() => store.RefreshAsync(TestContext.Current.CancellationToken));

        Assert.Same(snapshot, store.Current);
        Assert.IsType<HostCommandException>(store.Error);
    }
}

public class HyperVInventoryProgressTests
{
    private static string Block(string yaml) => $"#proof-metadata-begin\n{yaml}\n#proof-metadata-end\n";

    [Theory]
    [InlineData("identity: { tenant: acme, assigned-id: dc01 }", Provisioning.IdentityOnly)]
    [InlineData("identity: { tenant: acme, assigned-id: dc01 }\nprovisioning: complete", Provisioning.Complete)]
    [InlineData("identity: { tenant: acme, assigned-id: dc01 }\nmeta-data: { hostname: dc01 }", Provisioning.Pending)]
    [InlineData("meta-data: { hostname: dc01 }", Provisioning.Pending)]
    public async Task AnIdentityWithNothingToProvisionIsIdentityOnly(string yaml, Provisioning expected)
    {
        var (inventory, hosts) = Fake.Lab();
        hosts.Vms["hv01.lab.example"] = [Fake.Vm("11111111-2222-3333-4444-555555555501", "dc01", Block(yaml))];

        var vm = Assert.Single((await inventory.GetAsync(cancellationToken: TestContext.Current.CancellationToken)).Vms, v => v.Name == "dc01");
        Assert.Equal(expected, vm.Provisioning);
    }

    [Fact]
    public async Task ReportsEachHostAsItAnswers()
    {
        var (inventory, _) = Fake.Lab();
        var reports = new List<InventoryProgress>();
        await inventory.GetAsync(new Sync<InventoryProgress>(reports.Add), TestContext.Current.CancellationToken);

        Assert.Equal((0, 1), (reports[0].Done, reports[0].Total));
        Assert.Equal((3, 3), (reports[^1].Done, reports[^1].Total));
        Assert.Equal(["hv01", "hv02", "hv03"], reports[^1].Hosts.Select(h => h.Name).Order());
        Assert.Equal([true, true, false], reports[^1].Hosts.OrderBy(h => h.Name).Select(h => h.Online));
    }

    [Fact]
    public async Task KnowsTheClustersOfTheLastReadBeforeReadingAgain()
    {
        var path = Path.Combine(Path.GetTempPath(), $"mm-topology-{Guid.NewGuid():N}.json");
        try
        {
            var (first, hosts) = Fake.Lab(topologyPath: path);
            var before = first.GetKnown()!;
            Assert.Equal(["hv01"], before.StandaloneHosts.Select(h => h.Name));

            await first.GetAsync(cancellationToken: TestContext.Current.CancellationToken);
            var (second, _) = Fake.Lab(topologyPath: path);
            var known = second.GetKnown()!;

            Assert.Equal(["hv01", "hv02", "hv03"], Assert.Single(known.Clusters).Nodes.Select(n => n.Name));
            Assert.Empty(known.StandaloneHosts);
            Assert.DoesNotContain("k8s-w-01", File.ReadAllText(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class Sync<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value)
        {
            lock (this)
            {
                report(value);
            }
        }
    }
}

public class SignInTests
{
    [Fact]
    public async Task SigningOutClosesTheOpenSessionsAndStopsTheRead()
    {
        var (inventory, hosts) = Fake.Lab();
        await inventory.GetAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(hosts.Closed);

        hosts.SignedIn = false;
        await Assert.ThrowsAsync<SignInRequiredException>(() => inventory.GetAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(["hv01.lab.example", "hv02.lab.example"], hosts.Closed.Order());

        hosts.SignedIn = true;
        var opened = hosts.Opened.Count;
        await inventory.GetAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(hosts.Opened.Count > opened);
    }

    [Fact]
    public void TheHostScriptAsksForEveryPropertyItReads()
    {
        using var stream = typeof(HostBundle).Assembly.GetManifestResourceStream("MakerlandManager.Core.Hosts.HostBundle.ps1")!;
        var script = new StreamReader(stream).ReadToEnd();
        var queries = System.Text.RegularExpressions.Regex.Matches(script, @"\$(\w+) = Get-CimInstance .*-Property ([\w, ]+)");
        Assert.NotEmpty(queries);
        foreach (System.Text.RegularExpressions.Match query in queries)
        {
            var asked = query.Groups[2].Value.Split(',', StringSplitOptions.TrimEntries);
            var read = System.Text.RegularExpressions.Regex.Matches(script, $@"\${query.Groups[1].Value}\.(\w+)").Select(m => m.Groups[1].Value);
            Assert.Empty(read.Except(asked, StringComparer.OrdinalIgnoreCase));
        }
    }
}
