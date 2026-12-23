using MakerlandManager.Core.Hosts;
using YamlDotNet.Serialization;

namespace MakerlandManager.Core.Deployment;

/// <summary>
/// Where a VM goes: a cluster, which runs it as a clustered role on whichever node it chooses, or a host, which runs it
/// alone even if the host is a cluster's node.
/// </summary>
public sealed record VmTarget
{
    public static readonly VmTarget None = new();

    public string? Cluster { get; init; }

    public string? Host { get; init; }

    /// <summary>For a cluster, the hosts the VM may or should run on; null for any.</summary>
    public NodeAffinity? Affinity { get; init; }

    public static VmTarget OnCluster(string name, NodeAffinity? affinity = null) => new() { Cluster = name, Affinity = affinity };

    public static VmTarget OnHost(string name) => new() { Host = name };

    [YamlIgnore]
    public bool IsCluster => !string.IsNullOrWhiteSpace(Cluster);

    [YamlIgnore]
    public bool IsHost => !string.IsNullOrWhiteSpace(Host);

    /// <summary>The cluster's or host's name; empty for neither.</summary>
    [YamlIgnore]
    public string Name => (IsCluster ? Cluster : Host)?.Trim() ?? "";

    /// <summary>The only hosts the VM may run on; empty for any.</summary>
    [YamlIgnore]
    public IReadOnlyList<string> AllowedHosts => Affinity?.AllowedHosts ?? [];

    /// <summary>The hosts to run the VM on when they're up, best first.</summary>
    [YamlIgnore]
    public IReadOnlyList<string> PreferredHosts => Affinity?.PreferredHosts ?? [];

    /// <summary>Whether the VM may run on <paramref name="node"/>.</summary>
    public bool Allows(HostRef node) => AllowedHosts.Count == 0 || AllowedHosts.Any(node.Is);

    public override string ToString() => string.Join("; ", new[]
    {
        Name,
        AllowedHosts.Count > 0 ? $"only on {string.Join(", ", AllowedHosts)}" : null,
        PreferredHosts.Count > 0 ? $"prefers {string.Join(", then ", PreferredHosts)}" : null,
    }.OfType<string>());
}

public sealed record NodeAffinity
{
    /// <summary>The only hosts the VM may run on, even when none of them is up; empty for any.</summary>
    public string[] AllowedHosts { get; init; } = [];

    /// <summary>The hosts to run the VM on when they're up, best first.</summary>
    public string[] PreferredHosts { get; init; } = [];

    /// <summary>Null when neither names a node.</summary>
    public static NodeAffinity? Of(IReadOnlyList<string> allowed, IReadOnlyList<string> preferred) =>
        allowed.Count + preferred.Count == 0 ? null : new NodeAffinity { AllowedHosts = [.. allowed], PreferredHosts = [.. preferred] };
}
