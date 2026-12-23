using System.Net;
using System.Text.RegularExpressions;

namespace MakerlandManager.Core.Hosts;

/// <summary>
/// A host by the short name Windows and the cluster know it by, and the address it's reached at. SSH certificates
/// name hosts by FQDN, so a session always opens to <see cref="Address"/>, never to <see cref="Name"/>.
/// </summary>
public sealed partial record HostRef(string Name, string Address)
{
    /// <summary>The host reached at <paramref name="address"/>, an FQDN or an IP address.</summary>
    public static HostRef At(string address) => new(ShortName(address), address);

    /// <summary>
    /// Another host this one named, such as a node of its cluster, reached under this host's domain.
    /// </summary>
    public HostRef Peer(string name) =>
        Is(name) ? this : new HostRef(ShortName(name), name.Contains('.') ? name : ShortName(name) + Domain(Address));

    /// <summary>Whether <paramref name="name"/>, short or full, names this host.</summary>
    public bool Is(string name) => string.Equals(ShortName(name), Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether SSH can take <paramref name="address"/> as a host; it would read one starting with a dash as an option.</summary>
    public static bool IsValidAddress(string address) => AddressPattern().IsMatch(address);

    [GeneratedRegex(@"\A[\w:][\w.:%-]*\z")]
    private static partial Regex AddressPattern();

    public override string ToString() => Name;

    public static string ShortName(string address) =>
        (IPAddress.TryParse(address, out _) ? address : address.Split('.')[0]).ToLowerInvariant();

    /// <summary>".example.com" for host.example.com; empty for a short name or an IP address.</summary>
    public static string Domain(string address) =>
        !IPAddress.TryParse(address, out _) && address.IndexOf('.') is var dot and > 0 ? address[dot..] : "";
}
