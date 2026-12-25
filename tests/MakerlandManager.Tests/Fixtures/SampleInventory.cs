using MakerlandManager.Core.Hosts;
using MakerlandManager.App.ViewModels;
using MakerlandManager.Core.Deployment;
using MakerlandManager.Core.Inventory;

namespace MakerlandManager.Tests.Fixtures;

/// <summary>The mock-up's data, for tests.</summary>
public sealed class SampleInventory(TimeProvider? time = null) : IInventorySource, IPlacementSource
{
    private const long Gb = 1L << 30;
    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly List<VmSummary> added = [];

    private static readonly ImageLibrary[] SampleLibraries =
    [
        new("csv-images", @"C:\ClusterStorage\Volume1\Images", "lab-cl01"),
        new("csv-images-old", @"C:\ClusterStorage\Volume2\Images", "lab-cl01"),
        new("local", @"D:\Images", "hv-edge"),
    ];

    private readonly Dictionary<Guid, VmSummary?> changed = [];

    /// <summary>What a simulated change made of a VM; null once deleted.</summary>
    public void Change(Guid id, Func<VmSummary, VmSummary?> change)
    {
        lock (added)
        {
            changed[id] = change(GetAsync().Result.Vms.Single(v => v.Id == id));
        }
    }

    /// <summary>A VM the simulated deployer made, so the inventory shows it after the next refresh.</summary>
    public void Add(VmSummary vm)
    {
        lock (added)
        {
            added.RemoveAll(v => v.Name == vm.Name);
            added.Add(vm);
        }
    }

    public Task<IReadOnlyList<PlacementTarget>> GetTargetsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<PlacementTarget>>(
        [
            new PlacementTarget("lab-cl01", true, [Node("hv01"), Node("hv02")]),
            new PlacementTarget("hv01", false, [Node("hv01")]),
            new PlacementTarget("hv02", false, [Node("hv02")]),
            new PlacementTarget("hv-edge", false, [Node("hv-edge")]),
        ]);

    private static HostRef Node(string name) => new(name, $"{name}.lab.example");

    public Task<PlacementOptions> GetOptionsAsync(PlacementTarget target, CancellationToken cancellationToken = default)
    {
        var edge = target.Name == "hv-edge";
        var memory = new Dictionary<string, long> { ["hv01"] = 9 * Gb, ["hv02"] = 12 * Gb, ["hv-edge"] = 20 * Gb };
        return Task.FromResult(new PlacementOptions(
            target,
            edge ? [new(@"D:\VMs", "NTFS")]
                : [new(@"C:\ClusterStorage\Volume1\VMs", "NTFS"), target.IsCluster ? new(@"C:\ClusterStorage\Volume2\VMs", "ReFS") : new(@"D:\VMs", null)],
            edge ? ["vSwitch-External"] : ["vSwitch-Trunk", "vSwitch-Storage"],
            SampleLibraries.Where(l => edge ? l.ReadableFrom == "hv-edge" : l.ReadableFrom == "lab-cl01").ToList(),
            target.Nodes.Select(n => new HostMemory(n, memory[n.Name], 64 * Gb)).ToList(),
            target.Nodes.ToDictionary(n => n.Name, n => (string?)"0.4.2"),
            time.GetUtcNow().AddMinutes(-2)));
    }

    public Task<IReadOnlyList<ImageInfo>> GetImagesAsync(ImageLibrary library, CancellationToken cancellationToken = default)
    {
        var year = time.GetUtcNow().Year;
        DateTimeOffset On(int month, int day) => new(year, month, day, 12, 0, 0, TimeSpan.Zero);
        ImageBuild Built(string file, string os, string agent, DateTimeOffset at) =>
            new("0.4.2", os, agent, at, $@"{library.Path}\{Path.ChangeExtension(file, ".json")}");
        return Task.FromResult<IReadOnlyList<ImageInfo>>(
        [
            new("ubuntu-24.04-2612.vhdx", GuestOs.Linux, (long)(6.1 * Gb), On(12, 8), Built("ubuntu-24.04-2612.vhdx", "Ubuntu 24.04", "cloud-init", On(12, 8))),
            new("debian-13-2611.vhdx", GuestOs.Linux, (long)(2.4 * Gb), On(11, 20), Built("debian-13-2611.vhdx", "Debian 13", "cloud-init", On(11, 20))),
            new("ws2025-core-2612.vhdx", GuestOs.Windows, (long)(9.4 * Gb), On(12, 9), null),
            new("ws2025-dc-2611.vhdx", GuestOs.Windows, (long)(14.2 * Gb), On(11, 18), Built("ws2025-dc-2611.vhdx", "Windows Server 2025", "Cloudbase-Init", On(11, 18))),
        ]);
    }

    public InventorySnapshot? GetKnown() => null;

    public HostRef Find(string host) => Node(host);

    public Task<HostRef> FindReaderAsync(ImageLibrary library, CancellationToken cancellationToken = default) =>
        Task.FromResult(Node(library.ReadableFrom == "hv-edge" ? "hv-edge" : "hv02"));

    public Task<InventorySnapshot> GetAsync(IProgress<InventoryProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        VmIdentitySummary Id(string name) => new("acme", $"{name}.lab.example", ["web", "backup"]);
        VmSummary Vm(string name, VmState state, string host, int cpu, int gb, string? ip, bool identity, Provisioning provisioning) =>
            new(name, new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(name))), state, host, "lab-cl01", cpu, gb * Gb, ip, identity ? Id(name) : null, provisioning,
                Served: provisioning == Provisioning.None ? null : ["meta-data", "network-data"],
                RefresherVersion: "0.4.2", Disk: "64 GB, dynamic",
                Network: "vSwitch-Trunk · VLAN 20", Generation: "2, Secure Boot");

        var vms = new List<VmSummary>
        {
            Vm("netbox-01", VmState.Running, "hv01", 2, 4, "10.20.0.31", true, Provisioning.Complete),
            Vm("k8s-cp-01", VmState.Running, "hv01", 4, 8, "10.20.0.41", true, Provisioning.Complete),
            Vm("k8s-w-01", VmState.Running, "hv02", 8, 16, "10.20.0.51", true, Provisioning.Complete),
            Vm("k8s-w-02", VmState.Running, "hv02", 8, 16, "10.20.0.52", true, Provisioning.Complete),
            Vm("k8s-w-03", VmState.Running, "hv01", 8, 16, "10.20.0.53", true, Provisioning.Pending) with
            {
                SensitiveUncleared = ["user-data"],
                Served = ["meta-data", "network-data", "user-data"],
            },
            Vm("win-jump-01", VmState.Running, "hv01", 4, 8, "10.20.0.61", false, Provisioning.None),
            Vm("dc-01", VmState.Running, "hv02", 2, 4, "10.20.0.2", true, Provisioning.IdentityOnly) with { Served = ["meta-data"] },
            Vm("grafana-old", VmState.Off, "hv02", 2, 4, null, false, Provisioning.Complete),
            Vm("build-agent-02", VmState.Off, "hv02", 4, 8, null, true, Provisioning.Failed),
        };

        lock (added)
        {
            vms.AddRange(added);
            vms = vms.Where(v => !changed.TryGetValue(v.Id, out var now) || now is not null).Select(v => changed.GetValueOrDefault(v.Id) ?? v).ToList();
        }

        return Task.FromResult(new InventorySnapshot(
            [new ClusterSummary("lab-cl01", [new HostSummary("hv01", "lab-cl01", true, 5), new HostSummary("hv02", "lab-cl01", true, 4)])],
            [new HostSummary("hv-edge", null, true, 2), new HostSummary("hv-test", null, false, 0)],
            SampleLibraries,
            vms,
            now.AddMinutes(-2)));
    }

    public static IEnumerable<JobViewModel> Jobs() =>
    [
        new JobViewModel { Title = "Create k8s-w-04", Steps = 6, Step = 4, Detail = "hv02 · writing notes · step 4 of 6", Trailer = "4 / 6" },
        new JobViewModel { Title = "Restart netbox-01", Finished = true, Step = 1, Detail = "hv01 · completed · netbox-01 re-fetched", Trailer = "1 min ago" },
    ];
}
