using System.Net;
using System.Net.Sockets;

namespace MakerlandManager.Core.Inventory;

internal static class GuestAddress
{
    /// <summary>The first IPv4 address of those a VM reports that isn't one it gave itself for want of DHCP.</summary>
    public static string? Pick(IEnumerable<string> addresses) =>
        addresses.Select(a => IPAddress.TryParse(a, out var ip) ? ip : null)
            .FirstOrDefault(ip => ip is { AddressFamily: AddressFamily.InterNetwork } && !ip.ToString().StartsWith("169.254.", StringComparison.Ordinal))
            ?.ToString();
}
