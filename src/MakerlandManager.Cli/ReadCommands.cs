using System.CommandLine;
using MakerlandManager.Core.Inventory;

namespace MakerlandManager.Cli;

/// <summary>The commands that read hosts. Each opens its sessions, reads, and closes them.</summary>
internal static class ReadCommands
{
    private const double Gb = 1 << 30;

    public static Command HostList(Option<string> output, Option<string> query) =>
        Read("list", "List the hosts: those in the settings and the other nodes of their clusters.", output, query, [],
            async (session, _, writer, cancellationToken) =>
            {
                var snapshot = await session.ReadAsync(cancellationToken);
                var hosts = snapshot.Clusters.SelectMany(c => c.Nodes).Concat(snapshot.StandaloneHosts).ToList();
                return writer.Write(hosts, hosts,
                    new Column<HostSummary>("Name", h => h.Name),
                    new Column<HostSummary>("Cluster", h => h.Cluster),
                    new Column<HostSummary>("Online", h => h.Online),
                    new Column<HostSummary>("VMs", h => h.VmCount),
                    new Column<HostSummary>("Error", h => h.Error));
            });

    public static Command ClusterList(Option<string> output, Option<string> query) =>
        Read("list", "List the clusters the hosts belong to.", output, query, [],
            async (session, _, writer, cancellationToken) =>
            {
                var clusters = (await session.ReadAsync(cancellationToken)).Clusters;
                return writer.Write(clusters, clusters,
                    new Column<ClusterSummary>("Name", c => c.Name),
                    new Column<ClusterSummary>("Nodes", c => string.Join(", ", c.Nodes.Select(n => n.Online ? n.Name : $"{n.Name} (offline)"))),
                    new Column<ClusterSummary>("VMs", c => c.VmCount));
            });

    public static Command VmList(Option<string> output, Option<string> query)
    {
        var cluster = new Option<string>("--cluster") { Description = "Only the VMs on this cluster's nodes." };
        return Read("list", "List VMs.", output, query, [cluster],
            async (session, result, writer, cancellationToken) =>
            {
                var snapshot = await session.ReadAsync(cancellationToken);
                var vms = snapshot.Vms.ToList();
                if (result.GetValue(cluster) is { Length: > 0 } name)
                {
                    if (snapshot.Clusters.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) is not { } found)
                    {
                        return Fail.With(ExitCode.NotFound, $"No cluster named {name}. Clusters: {string.Join(", ", snapshot.Clusters.Select(c => c.Name))}.");
                    }

                    var nodes = found.Nodes.Select(n => n.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    vms = vms.Where(v => nodes.Contains(v.Host)).ToList();
                }

                return writer.Write(vms, vms,
                    new Column<VmSummary>("Name", v => v.Name),
                    new Column<VmSummary>("State", v => v.State),
                    new Column<VmSummary>("Host", v => v.Host),
                    new Column<VmSummary>("vCPU", v => v.ProcessorCount),
                    new Column<VmSummary>("Memory", v => $"{v.MemoryBytes / Gb:0.#} GB"),
                    new Column<VmSummary>("IPv4", v => v.IPv4),
                    new Column<VmSummary>("Tenant", v => v.Identity?.Tenant),
                    new Column<VmSummary>("Provisioning", v => v.Provisioning switch
                    {
                        Provisioning.None => null,
                        Provisioning.IdentityOnly => "ID Only",
                        var p => p,
                    }));
            });
    }

    public static Command VmShow(Option<string> output, Option<string> query)
    {
        var name = new Option<string>("--name") { Description = "The VM's name.", Required = true };
        return Read("show", "Describe a VM.", output, query, [name],
            async (session, result, writer, cancellationToken) =>
            {
                if (await session.FindVmAsync(result.GetValue(name)!, cancellationToken) is not { } vm)
                {
                    return ExitCode.NotFound;
                }

                var fields = new (string, object?)[]
                {
                    ("Name", vm.Name), ("Id", vm.Id), ("State", vm.State), ("Host", vm.Host), ("Cluster", vm.Cluster),
                    ("Compute", $"{vm.ProcessorCount} vCPU · {vm.MemoryBytes / Gb:0.#} GB"), ("IPv4", vm.IPv4),
                    ("Disk", vm.Disk), ("Network", vm.Network), ("Generation", vm.Generation),
                    ("Provisioning", vm.Provisioning), ("Tenant", vm.Identity?.Tenant), ("Assigned ID", vm.Identity?.AssignedId),
                    ("Security tags", vm.Identity is null ? null : string.Join(", ", vm.Identity.SecurityTags)),
                    ("Served", vm.Served is null ? null : string.Join(", ", vm.Served)),
                    ("Not yet cleared", vm.SensitiveUncleared is null ? null : string.Join(", ", vm.SensitiveUncleared)),
                    ("Refresher", vm.RefresherVersion),
                };
                return writer.Write(vm, fields, new Column<(string, object?)>("Field", f => f.Item1), new Column<(string, object?)>("Value", f => f.Item2));
            });
    }

    public static Command ImageList(Option<string> output, Option<string> query)
    {
        var library = new Option<string>("--library") { Description = "Only this library's images." };
        return Read("list", "List images.", output, query, [library],
            async (session, result, writer, cancellationToken) =>
            {
                var libraries = session.Settings.Libraries
                    .Where(l => result.GetValue(library) is not { Length: > 0 } wanted || string.Equals(l.Name, wanted, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (libraries.Count == 0)
                {
                    return Fail.With(ExitCode.NotFound, session.Settings.Libraries.Count == 0 ? "The settings name no image libraries." : $"No library named {result.GetValue(library)}.");
                }

                var images = new List<(ImageLibrary Library, ImageInfo Image)>();
                foreach (var l in libraries)
                {
                    images.AddRange((await session.Inventory.GetImagesAsync(l, cancellationToken)).Select(i => (l, i)));
                }

                return writer.Write(images.Select(i => new { library = i.Library.Name, image = i.Image }).ToList(), images,
                    new Column<(ImageLibrary Library, ImageInfo Image)>("Library", i => i.Library.Name),
                    new Column<(ImageLibrary Library, ImageInfo Image)>("Name", i => i.Image.Name),
                    new Column<(ImageLibrary Library, ImageInfo Image)>("Version", i => i.Image.Version),
                    new Column<(ImageLibrary Library, ImageInfo Image)>("OS", i => i.Image.Os),
                    new Column<(ImageLibrary Library, ImageInfo Image)>("Size", i => $"{i.Image.SizeBytes / Gb:0.#} GB"),
                    new Column<(ImageLibrary Library, ImageInfo Image)>("Modified", i => i.Image.Modified.ToLocalTime().ToString("yyyy-MM-dd HH:mm")),
                    new Column<(ImageLibrary Library, ImageInfo Image)>("Path", i => i.Image.FileName));
            });
    }

    private static Command Read(
        string name,
        string description,
        Option<string> output,
        Option<string> query,
        Option[] options,
        Func<Session, ParseResult, Writer, CancellationToken, Task<int>> run) =>
        Session.Command(name, description, [.. options], (session, result, cancellationToken) =>
            run(session, result, new Writer(result.GetValue(output), result.GetValue(query)), cancellationToken));

    private sealed record Writer(string? Format, string? Query)
    {
        public int Write<T>(object value, IReadOnlyList<T> rows, params Column<T>[] columns) => Output.Write(Format, Query, value, rows, columns);
    }
}
