using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MakerlandManager.Core.Ssh;

public enum SshAgentState
{
    NoAgent,
    NoKeys,
    KeysOnly,
    CertificateValid,
    CertificateExpired,
}

/// <param name="SigningCa">The CA key that signed it, as <c>ssh-keygen -L</c> names it: its type and fingerprint.</param>
public sealed record SshCertificate(string KeyId, IReadOnlyList<string> Principals, DateTimeOffset ValidFrom, DateTimeOffset ValidTo, string? SigningCa = null);

/// <param name="PublicKeys">The agent's plain public keys, as <c>ssh-add -L</c> prints them; certificates are left out.</param>
public sealed record SshAgentStatus(
    SshAgentState State,
    int KeyCount,
    IReadOnlyList<SshCertificate> Certificates,
    IReadOnlyList<string>? PublicKeys = null)
{
    /// <summary>The certificate that stays valid longest, if any is valid now.</summary>
    public SshCertificate? Best(DateTimeOffset now) =>
        Certificates.Where(c => c.ValidFrom <= now && now < c.ValidTo).MaxBy(c => c.ValidTo);
}

/// <summary>
/// Reads the SSH agent the system <c>ssh</c> uses, through <c>ssh-add</c> and <c>ssh-keygen</c>, so it works with
/// whichever agent is running and however its keys and certificates got there.
/// </summary>
public static partial class SshAgent
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>What the agent holds. One that doesn't answer in 10 seconds counts as not running.</summary>
    public static async Task<SshAgentStatus> GetStatusAsync(TimeProvider? time = null, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            return await ReadAsync(time, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new SshAgentStatus(SshAgentState.NoAgent, 0, []);
        }
    }

    private static async Task<SshAgentStatus> ReadAsync(TimeProvider? time, CancellationToken cancellationToken)
    {
        var now = (time ?? TimeProvider.System).GetUtcNow();
        var list = await RunAsync("ssh-add", ["-L"], null, cancellationToken);
        if (list is null || list.ExitCode == 2)
        {
            return new SshAgentStatus(SshAgentState.NoAgent, 0, []);
        }

        var keys = list.ExitCode == 0
            ? list.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
        if (keys.Length == 0)
        {
            return new SshAgentStatus(SshAgentState.NoKeys, 0, []);
        }

        var certificates = new List<SshCertificate>();
        foreach (var key in keys.Where(k => k.Split(' ')[0].Contains("-cert-v01@openssh.com", StringComparison.Ordinal)))
        {
            var described = await RunAsync("ssh-keygen", ["-L", "-f", "-"], key + "\n", cancellationToken);
            if (described is { ExitCode: 0 } && Parse(described.Output) is { } certificate)
            {
                certificates.Add(certificate);
            }
        }

        var plain = keys.Where(k => !k.Split(' ')[0].Contains("-cert-v01@openssh.com", StringComparison.Ordinal)).ToList();
        var status = new SshAgentStatus(SshAgentState.KeysOnly, keys.Length, certificates, plain);
        return certificates.Count == 0 ? status
            : status.Best(now) is not null ? status with { State = SshAgentState.CertificateValid }
            : status with { State = SshAgentState.CertificateExpired };
    }

    /// <summary>The certificate <c>ssh-keygen -L</c> describes, or null if the output is not one it recognises.</summary>
    public static SshCertificate? Parse(string description)
    {
        var keyId = KeyIdPattern().Match(description);
        var valid = ValidPattern().Match(description);
        if (!keyId.Success || !valid.Success)
        {
            return null;
        }

        var principals = new List<string>();
        var inPrincipals = false;
        foreach (var raw in description.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("Principals:", StringComparison.Ordinal))
            {
                inPrincipals = true;
                continue;
            }

            if (inPrincipals)
            {
                if (raw.StartsWith("                ", StringComparison.Ordinal) && line.Length > 0 && line != "(none)")
                {
                    principals.Add(line);
                }
                else if (!raw.StartsWith("                ", StringComparison.Ordinal))
                {
                    inPrincipals = false;
                }
            }
        }

        var ca = SigningCaPattern().Match(description);
        return new SshCertificate(keyId.Groups[1].Value, principals, Time(valid.Groups[1].Value), Time(valid.Groups[2].Value), ca.Success ? ca.Groups[1].Value : null);
    }

    // ssh-keygen prints validity in local time without a zone.
    private static DateTimeOffset Time(string value) =>
        new(DateTime.ParseExact(value, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal));

    private sealed record Result(int ExitCode, string Output);

    private static async Task<Result?> RunAsync(string file, string[] arguments, string? input, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(file)
        {
            RedirectStandardInput = input is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(start)!;
            if (input is not null)
            {
                await process.StandardInput.WriteAsync(input);
                process.StandardInput.Close();
            }

            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            _ = process.StandardError.ReadToEndAsync(cancellationToken);
            await using var stop = cancellationToken.Register(() =>
            {
                try
                {
                    process.Kill();
                }
                catch (InvalidOperationException)
                {
                    // It has just ended.
                }
            });
            await process.WaitForExitAsync(cancellationToken);
            return new Result(process.ExitCode, await output);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    [GeneratedRegex(@"Key ID: ""([^""]*)""")]
    private static partial Regex KeyIdPattern();

    [GeneratedRegex(@"Valid: from (\S+) to (\S+)")]
    private static partial Regex ValidPattern();

    [GeneratedRegex(@"Signing CA: (\S+ \S+)")]
    private static partial Regex SigningCaPattern();
}
