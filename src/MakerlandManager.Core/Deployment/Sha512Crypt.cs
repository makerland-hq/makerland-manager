using System.Security.Cryptography;
using System.Text;

namespace MakerlandManager.Core.Deployment;

/// <summary>
/// SHA-512 crypt (<c>$6$</c>), the hash cloud-init's <c>passwd</c> takes, as <c>openssl passwd -6</c> makes it, so the
/// Linux admin password never reaches the guest in plain text.
/// </summary>
public static class Sha512Crypt
{
    private const int Rounds = 5000;
    private const string Alphabet = "./0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    private static readonly int[] Order =
    [
        0, 21, 42, 22, 43, 1, 44, 2, 23, 3, 24, 45, 25, 46, 4, 47, 5, 26, 6, 27, 48, 28, 49, 7, 50, 8, 29, 9, 30, 51,
        31, 52, 10, 53, 11, 32, 12, 33, 54, 34, 55, 13, 56, 14, 35, 15, 36, 57, 37, 58, 16, 59, 17, 38, 18, 39, 60,
        40, 61, 19, 62, 20, 41,
    ];

    public static string Hash(string password, string? salt = null)
    {
        salt ??= RandomNumberGenerator.GetString(Alphabet, 16);
        if (salt.Length is 0 or > 16 || salt.Any(c => !Alphabet.Contains(c)))
        {
            throw new ArgumentException("The salt must be 1 to 16 characters of ./0-9A-Za-z.", nameof(salt));
        }

        var p = Encoding.UTF8.GetBytes(password);
        var s = Encoding.ASCII.GetBytes(salt);

        var b = SHA512.HashData([.. p, .. s, .. p]);

        var a = new List<byte>(p.Length * 4);
        a.AddRange(p);
        a.AddRange(s);
        a.AddRange(Repeat(b, p.Length));
        for (var length = p.Length; length > 0; length >>= 1)
        {
            a.AddRange((length & 1) != 0 ? b : p);
        }

        var c = SHA512.HashData(a.ToArray());

        var dp = SHA512.HashData(Enumerable.Repeat(p, p.Length).SelectMany(x => x).ToArray());
        var pBytes = Repeat(dp, p.Length);

        var ds = SHA512.HashData(Enumerable.Repeat(s, 16 + c[0]).SelectMany(x => x).ToArray());
        var sBytes = Repeat(ds, s.Length);

        var round = new List<byte>(256);
        for (var i = 0; i < Rounds; i++)
        {
            round.Clear();
            round.AddRange((i & 1) != 0 ? pBytes : c);
            if (i % 3 != 0)
            {
                round.AddRange(sBytes);
            }

            if (i % 7 != 0)
            {
                round.AddRange(pBytes);
            }

            round.AddRange((i & 1) != 0 ? c : pBytes);
            c = SHA512.HashData(round.ToArray());
        }

        var result = new StringBuilder($"$6${salt}$");
        for (var i = 0; i < 63; i += 3)
        {
            Encode(result, (c[Order[i]] << 16) | (c[Order[i + 1]] << 8) | c[Order[i + 2]], 4);
        }

        Encode(result, c[63], 2);
        return result.ToString();
    }

    private static byte[] Repeat(byte[] block, int length)
    {
        var result = new byte[length];
        for (var i = 0; i < length; i++)
        {
            result[i] = block[i % block.Length];
        }

        return result;
    }

    private static void Encode(StringBuilder into, int value, int characters)
    {
        for (var i = 0; i < characters; i++)
        {
            into.Append(Alphabet[value & 0x3f]);
            value >>= 6;
        }
    }
}
