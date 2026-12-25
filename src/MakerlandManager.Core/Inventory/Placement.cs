using MakerlandManager.Core.Deployment;
using MakerlandManager.Core.Hosts;

namespace MakerlandManager.Core.Inventory;

/// <param name="Nodes">The hosts a VM on the target can be made on: a cluster's nodes that are up, or the host itself.</param>
public sealed record PlacementTarget(string Name, bool IsCluster, IReadOnlyList<HostRef> Nodes)
{
    public string Display => IsCluster ? $"{Name} (cluster)" : Name;

    /// <summary>Whether this is the cluster or host a spec names.</summary>
    public bool Is(VmTarget? target) =>
        target is not null && target.Name.Length > 0 && target.IsCluster == IsCluster
        && string.Equals(HostRef.ShortName(Name), HostRef.ShortName(target.Name), StringComparison.OrdinalIgnoreCase);
}

/// <param name="FileSystem">NTFS or ReFS, or null when the host reported neither.</param>
public sealed record VmHome(string Path, string? FileSystem)
{
    public override string ToString() => Path;
}

public sealed record HostMemory(HostRef Host, long FreeBytes, long TotalBytes);

/// <summary>What the image's build recorded about it, from the JSON file beside it.</summary>
public sealed record ImageBuild(string? ProofVersion, string Os, string? Agent, DateTimeOffset Built, string MetadataPath);

/// <param name="FileName">The image's path under its library, which may be in folders such as Packer's <c>image\commit\</c>.</param>
public sealed partial record ImageInfo(string FileName, GuestOs? Os, long SizeBytes, DateTimeOffset Modified, ImageBuild? Build)
{
    /// <summary>The file's name without its extension.</summary>
    public string Name => Path.GetFileNameWithoutExtension(FileName.Split('\\', '/')[^1]);

    /// <summary>The commit of a Packer build, from the folder it's in.</summary>
    public string? Version => FileName.Split('\\', '/')[..^1].LastOrDefault(CommitFolder().IsMatch);

    [System.Text.RegularExpressions.GeneratedRegex("^[0-9a-f]{7,40}(-dirty)?$")]
    private static partial System.Text.RegularExpressions.Regex CommitFolder();
}

/// <summary>What a target offers a new VM, as of <see cref="AsOf"/>.</summary>
public sealed record PlacementOptions(
    PlacementTarget Target,
    IReadOnlyList<VmHome> VmHomes,
    IReadOnlyList<string> Switches,
    IReadOnlyList<ImageLibrary> Libraries,
    IReadOnlyList<HostMemory> FreeMemory,
    IReadOnlyDictionary<string, string?> RefresherVersions,
    DateTimeOffset AsOf)
{
    /// <summary>The memory free on each node the VM may run on.</summary>
    public IEnumerable<HostMemory> MemoryFor(VmTarget target) => FreeMemory.Where(m => target.Allows(m.Host));

    /// <summary>
    /// The host to make a VM on: the only one that can read <paramref name="library"/>, if it's one node's own, or else
    /// the one with the most free memory. Null, with why, when none will do.
    /// </summary>
    public HostRef? BuildHost(VmTarget target, ImageLibrary? library, out string? problem)
    {
        problem = null;
        if (library is not null && Target.Nodes.FirstOrDefault(n => n.Is(library.ReadableFrom)) is { } reader)
        {
            problem = target.Allows(reader) ? null : $"{library.Name} is only available on {reader}, which isn't an allowed host. Choose another library, or allow {reader}.";
            return problem is null ? reader : null;
        }

        if (MemoryFor(target).MaxBy(m => m.FreeBytes)?.Host is { } best)
        {
            return best;
        }

        problem = target.AllowedHosts.Count > 0 && FreeMemory.Count > 0
            ? $"None of the allowed hosts answered: {string.Join(", ", target.AllowedHosts)}."
            : $"No host in {Target.Name} answered.";
        return null;
    }
}

public interface IPlacementSource
{
    Task<IReadOnlyList<PlacementTarget>> GetTargetsAsync(CancellationToken cancellationToken = default);

    Task<PlacementOptions> GetOptionsAsync(PlacementTarget target, CancellationToken cancellationToken = default);

    /// <summary>A host that can read the library.</summary>
    Task<HostRef> FindReaderAsync(ImageLibrary library, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ImageInfo>> GetImagesAsync(ImageLibrary library, CancellationToken cancellationToken = default);
}
