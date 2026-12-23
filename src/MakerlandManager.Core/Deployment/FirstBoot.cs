using System.Text;
using System.Text.Json;
using Proof.Notes;

namespace MakerlandManager.Core.Deployment;

/// <summary>
/// The Proof block a new VM's notes get: its identity, and the meta-data, network-data and user-data the guest
/// configures itself from on first boot. user-data is one sensitive value, so the refresher clears all of it, hash and
/// script included, once the guest reports; a Windows admin_pass is marked the same way.
/// </summary>
public static class FirstBoot
{
    /// <summary>proof-metadata, inside the guest.</summary>
    public const string ProofEndpoint = "http://127.0.0.1:8169";

    public const int WindowsScriptTimeoutMinutes = 30;

    /// <summary>
    /// The notes for a VM made from <paramref name="spec"/>. <paramref name="mac"/> is the adapter's, in Hyper-V's
    /// form; a placeholder stands in until it's picked at create. <paramref name="initScript"/> is the init script's
    /// content, if the spec names one.
    /// </summary>
    /// <returns>The notes; empty for a VM with neither first-boot setup nor an identity.</returns>
    /// <exception cref="VmMetadataException">The block wouldn't fit in a VM's notes.</exception>
    public static string Notes(VmSpec spec, VmSecrets secrets, string? mac, byte[]? initScript, string? passwordSalt = null) =>
        Build(spec, secrets, mac, initScript, passwordSalt, redact: false);

    /// <summary>
    /// The same notes with each sensitive value replaced by its size, safe to show, copy or log. Built from the values
    /// themselves, so no secret can reach the text however Proof writes the block.
    /// </summary>
    public static string RedactedNotes(VmSpec spec, VmSecrets secrets, string? mac, byte[]? initScript, string? passwordSalt = null) =>
        Build(spec, secrets, mac, initScript, passwordSalt, redact: true);

    private static string Build(VmSpec spec, VmSecrets secrets, string? mac, byte[]? initScript, string? passwordSalt, bool redact)
    {
        BlockValue Sensitive(string value) => redact
            ? new BlockValue($"<sensitive: {Size(value.Length)}, cleared when provisioning finishes>")
            : new BlockValue(value, Sensitive: true);

        var builder = new VmMetadataBlockBuilder { Identity = Validation.Identity(spec, out _) };
        if (!spec.Provision)
        {
            return builder.Identity is null ? "" : builder.ApplyTo("");
        }

        builder.MetaData.Add(new("hostname", spec.GuestHostname));
        if (spec.Os == GuestOs.Windows)
        {
            builder.MetaData.Add(new("admin_pass", Sensitive(secrets.AdminPassword)));
        }

        if (spec.StaticIPv4)
        {
            builder.NetworkData = NetworkData(spec, mac);
        }

        var userData = spec.Os == GuestOs.Linux
            ? LinuxUserData(spec, secrets, initScript, passwordSalt)
            : WindowsUserData(spec, secrets, initScript);
        builder.UserData = Sensitive(userData);
        return builder.ApplyTo("");
    }

    /// <summary>OpenStack's network_data.json for a static address on the VM's one adapter.</summary>
    public static string NetworkData(VmSpec spec, string? mac)
    {
        // The link's id is the adapter's name in the guest: Cloudbase-Init renames the Windows adapter to it, and
        // cloud-init keeps the kernel's name for the MAC it matches.
        var link = spec.Os == GuestOs.Windows ? "Ethernet" : "eth0";
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            json.WriteStartArray("links");
            json.WriteStartObject();
            json.WriteString("id", link);
            json.WriteString("type", "phy");
            json.WriteString("ethernet_mac_address", mac is null ? "<at create>" : MacAddress.Colon(mac));
            json.WriteEndObject();
            json.WriteEndArray();

            json.WriteStartArray("networks");
            json.WriteStartObject();
            json.WriteString("id", "net0");
            json.WriteString("link", link);
            json.WriteString("type", "ipv4");
            json.WriteString("ip_address", spec.Address.Trim());
            json.WriteString("netmask", Validation.Netmask(spec.PrefixLength));
            json.WriteStartArray("routes");
            json.WriteStartObject();
            json.WriteString("network", "0.0.0.0");
            json.WriteString("netmask", "0.0.0.0");
            json.WriteString("gateway", spec.Gateway.Trim());
            json.WriteEndObject();
            json.WriteEndArray();
            if (!string.IsNullOrWhiteSpace(spec.SearchDomain))
            {
                json.WriteStartArray("dns_search");
                json.WriteStringValue(spec.SearchDomain.Trim());
                json.WriteEndArray();
            }

            json.WriteEndObject();
            json.WriteEndArray();

            json.WriteStartArray("services");
            foreach (var dns in new[] { spec.Dns, spec.AlternateDns }.Where(d => !string.IsNullOrWhiteSpace(d)))
            {
                json.WriteStartObject();
                json.WriteString("type", "dns");
                json.WriteString("address", dns!.Trim());
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray()).ReplaceLineEndings("\n");
    }

    public static string LinuxUserData(VmSpec spec, VmSecrets secrets, byte[]? initScript, string? passwordSalt = null)
    {
        var ssh = spec.SshPublicKey is { Length: > 0 } key
            ? $"    ssh_authorized_keys:\n      - {Quote(key.Trim())}"
            : "";

        var writeFiles = "";
        var run = new StringBuilder();
        if (initScript is { Length: > 0 })
        {
            writeFiles = $"write_files:\n  - path: /opt/specialize/userscript\n    permissions: '0755'\n    encoding: b64\n    content: {Convert.ToBase64String(UnixText(initScript))}";
            run.AppendLine("    if /bin/bash /opt/specialize/userscript; then r=complete; else r=failed; fi");
        }
        else
        {
            run.AppendLine("    r=complete");
        }

        run.Append($"    curl -fsS -m 30 --retry 10 --retry-delay 3 --retry-connrefused -X POST \"{ProofEndpoint}/proof/v1/provisioning/$r\" || true");

        return Fill(Templates.Read(Templates.LinuxUserData), new Dictionary<string, string>
        {
            ["HOSTNAME"] = spec.GuestHostname,
            ["FQDN"] = spec.GuestDomain is { } domain ? $"fqdn: {Quote($"{spec.GuestHostname}.{domain}")}" : "",
            ["ADMINUSER"] = spec.AdminUser,
            ["PASSWD"] = Sha512Crypt.Hash(secrets.AdminPassword, passwordSalt),
            ["SSH_AUTHORIZED_KEYS"] = ssh,
            ["WRITE_FILES"] = writeFiles,
            ["RUNCMD"] = "runcmd:\n  - |\n" + run,
        });
    }

    public static string WindowsUserData(VmSpec spec, VmSecrets secrets, byte[]? initScript)
    {
        var join = spec.DomainJoin;
        var extension = spec.InitScript is { Length: > 0 } path ? Path.GetExtension(path).ToLowerInvariant() : "";
        // cmd reads a byte order mark as part of the first command; PowerShell needs it to read UTF-8.
        var script = initScript is not null && extension is ".cmd" or ".bat" ? WithoutMark(initScript) : initScript;
        return Fill(Templates.Read(Templates.WindowsProvision), new Dictionary<string, string>
        {
            ["TIMEZONE_B64"] = Base64(string.IsNullOrWhiteSpace(spec.TimeZone) ? LocalWindowsTimeZone() : spec.TimeZone.Trim()),
            ["DOMAIN_B64"] = join ? Base64(spec.Domain.Trim()) : "",
            ["DOMAIN_USER_B64"] = join ? Base64(spec.DomainUser.Trim()) : "",
            ["DOMAIN_PASSWORD_B64"] = join ? Base64(secrets.DomainPassword) : "",
            ["DOMAIN_OU_B64"] = join ? Base64(spec.DomainOu?.Trim()) : "",
            ["USER_SCRIPT_B64"] = script is { Length: > 0 } ? Convert.ToBase64String(script) : "",
            ["USER_SCRIPT_EXTENSION"] = extension,
            ["USER_SCRIPT_TIMEOUT_MINUTES"] = WindowsScriptTimeoutMinutes.ToString(),
            ["ENDPOINT"] = ProofEndpoint,
        });
    }

    /// <summary>This machine's time zone by Windows ID, which <c>tzutil</c> takes; macOS and Linux use IANA IDs.</summary>
    public static string LocalWindowsTimeZone()
    {
        var local = TimeZoneInfo.Local;
        return local.HasIanaId && TimeZoneInfo.TryConvertIanaIdToWindowsId(local.Id, out var windows) ? windows : local.Id;
    }

    /// <summary>A script as bash needs it, however the editor that saved it ended lines: LF, with no byte order mark.</summary>
    private static byte[] UnixText(byte[] script)
    {
        var text = WithoutMark(script);
        var unix = new List<byte>(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\r' || i + 1 == text.Length || text[i + 1] != '\n')
            {
                unix.Add(text[i]);
            }
        }

        return [.. unix];
    }

    private static byte[] WithoutMark(byte[] text) =>
        text.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? text[Encoding.UTF8.Preamble.Length..] : text;

    private static string Size(int characters) =>
        characters >= 1024 ? $"{characters / 1024.0:0.#} KB" : $"{characters} characters";

    private static string Fill(string template, IReadOnlyDictionary<string, string> values)
    {
        var text = values.Aggregate(template, (t, v) => t.Replace($"%%{v.Key}%%", v.Value, StringComparison.Ordinal));
        // Drop the lines an empty value left blank, keeping lines that were empty to begin with.
        var lines = text.ReplaceLineEndings("\n").Split('\n').Where(l => l.Length == 0 || !string.IsNullOrWhiteSpace(l));
        return string.Join('\n', lines).TrimEnd('\n') + "\n";
    }

    private static string Base64(string? text) => string.IsNullOrEmpty(text) ? "" : Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    private static string Quote(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";
}
