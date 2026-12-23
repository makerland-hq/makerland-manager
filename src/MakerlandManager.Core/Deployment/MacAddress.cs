using System.Globalization;
using System.Security.Cryptography;

namespace MakerlandManager.Core.Deployment;

public static class MacAddress
{
    /// <summary>12 uppercase hex digits, Hyper-V's form, or null if it isn't a unicast MAC.</summary>
    public static string? Normalize(string text)
    {
        var hex = new string(text.Where(c => c is not ('-' or ':' or '.' or ' ')).ToArray()).ToUpperInvariant();
        return hex.Length == 12 && hex.All(Uri.IsHexDigit) && hex != "000000000000"
            && (int.Parse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture) & 1) == 0
            ? hex
            : null;
    }

    /// <summary>A random locally administered unicast MAC, 02-xx-xx-xx-xx-xx, that isn't in <paramref name="inUse"/>.</summary>
    public static string NewLocal(IReadOnlySet<string> inUse)
    {
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var bytes = RandomNumberGenerator.GetBytes(6);
            bytes[0] = 0x02;
            var mac = Convert.ToHexString(bytes);
            if (!inUse.Contains(mac))
            {
                return mac;
            }
        }

        throw new InvalidOperationException("Could not pick an unused MAC address.");
    }

    /// <summary>02-4F-1A-9C-33-E7, as Hyper-V Manager shows it.</summary>
    public static string Dashed(string mac) => string.Join('-', Enumerable.Range(0, 6).Select(i => mac.Substring(i * 2, 2)));

    /// <summary>02:4f:1a:9c:33:e7, as network_data.json names it.</summary>
    public static string Colon(string mac) => string.Join(':', Enumerable.Range(0, 6).Select(i => mac.Substring(i * 2, 2))).ToLowerInvariant();
}
