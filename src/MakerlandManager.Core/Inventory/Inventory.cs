using MakerlandManager.Core.Hosts;
using System.Text.Json.Serialization;

namespace MakerlandManager.Core.Inventory;

public enum VmState
{
    Running,
    Off,
    Saved,
    Paused,
    Other,
}

/// <summary>
/// Where a VM's Proof provisioning stands: <see cref="None"/> when its notes hold no block, and
/// <see cref="IdentityOnly"/> when the block gives the VM an identity and nothing to provision.
/// </summary>
public enum Provisioning
{
    None,
    IdentityOnly,
    Pending,
    Complete,
    Failed,
}

public sealed record VmIdentitySummary(string Tenant, string AssignedId, IReadOnlyList<string> SecurityTags);

public sealed record VmSummary(
    string Name,
    Guid Id,
    VmState State,
    string Host,
    string? Cluster,
    int ProcessorCount,
    long MemoryBytes,
    [property: JsonPropertyName("ipv4")] string? IPv4,
    VmIdentitySummary? Identity,
    Provisioning Provisioning,
    IReadOnlyList<string>? SensitiveUncleared = null,
    IReadOnlyList<string>? Served = null,
    string? RefresherVersion = null,
    string? Disk = null,
    string? Network = null,
    string? Generation = null)
{
    public bool NeedsAttention => Provisioning is Provisioning.Pending or Provisioning.Failed;
}

public sealed record HostSummary(string Name, string? Cluster, bool Online, int VmCount, string? Error = null);

public sealed record ClusterSummary(string Name, IReadOnlyList<HostSummary> Nodes)
{
    public int VmCount => Nodes.Sum(n => n.VmCount);
}

public sealed record ImageLibrary(string Name, string Path, string ReadableFrom)
{
    /// <summary>Whether <paramref name="path"/>, as a spec gives it, is this library's folder.</summary>
    public bool IsAt(string? path) => string.Equals(Path.TrimEnd('\\'), path?.Trim().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}

public sealed record InventorySnapshot(
    IReadOnlyList<ClusterSummary> Clusters,
    IReadOnlyList<HostSummary> StandaloneHosts,
    IReadOnlyList<ImageLibrary> Libraries,
    IReadOnlyList<VmSummary> Vms,
    DateTimeOffset AsOf);

/// <summary>How far a read has got: the hosts that have answered or failed so far, of those known.</summary>
public sealed record InventoryProgress(int Done, int Total, IReadOnlyList<HostSummary> Hosts);

public interface IInventorySource
{
    /// <summary>
    /// The hosts and clusters known without reading any host, from settings and the last read, with no VMs; null
    /// if there are none. Every host in it is shown as not yet read.
    /// </summary>
    InventorySnapshot? GetKnown();

    Task<InventorySnapshot> GetAsync(IProgress<InventoryProgress>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>The host a read named, at the address it was reached at.</summary>
    HostRef Find(string host);
}
