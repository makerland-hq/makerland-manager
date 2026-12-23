using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using MakerlandManager.Core.Hosts;
using Proof.Notes;

namespace MakerlandManager.Core.Deployment;

/// <summary>The New VM form's tabs, which the problems are grouped by.</summary>
public enum SpecSection
{
    Basics,
    Hardware,
    Networking,
    Identity,
    Provisioning,
}

public sealed record SpecProblem(SpecSection Section, string Field, string Message);

public static partial class Validation
{
    /// <summary>Tenant, assigned ID and tags, 3 more for each tag, so the host token fits one Data Exchange value.</summary>
    public const int IdentityBudget = 340;

    public const int MaxProcessors = 240;
    public const int MaxMemoryGb = 2048;

    public static IReadOnlyList<SpecProblem> Check(VmSpec spec, VmSecrets? secrets = null)
    {
        var problems = new List<SpecProblem>();
        void Add(SpecSection section, string field, string message) => problems.Add(new SpecProblem(section, field, message));

        if (string.IsNullOrWhiteSpace(spec.Name))
        {
            Add(SpecSection.Basics, nameof(spec.Name), "VM name is required.");
        }
        else if (spec.Name.Length > 100 || spec.Name.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0)
        {
            Add(SpecSection.Basics, nameof(spec.Name), "VM name must be up to 100 characters, without \\ / : * ? \" < > |.");
        }

        if (spec.Provision && spec.GuestHostname.Length > 0)
        {
            var max = spec.Os == GuestOs.Windows ? 15 : 63;
            if (spec.GuestHostname.Length > max || !HostnamePattern().IsMatch(spec.GuestHostname))
            {
                Add(SpecSection.Basics, nameof(spec.Hostname), $"Guest hostname must be 1 to {max} letters, digits or hyphens, not starting or ending with a hyphen.");
            }
        }

        if (spec.Provision && spec.Os == GuestOs.Linux && spec.GuestDomain is { } domain && domain != spec.SearchDomain?.Trim() && !DomainPattern().IsMatch(domain))
        {
            Add(SpecSection.Basics, nameof(spec.Hostname), $"{domain} isn't a DNS domain.");
        }

        CheckTarget(spec.Target, Add);

        if (string.IsNullOrWhiteSpace(spec.VmHome))
        {
            Add(SpecSection.Basics, nameof(spec.VmHome), "VM home is required.");
        }

        if (string.IsNullOrWhiteSpace(spec.Library))
        {
            Add(SpecSection.Basics, nameof(spec.Library), "Library is required.");
        }

        if (string.IsNullOrWhiteSpace(spec.Image))
        {
            Add(SpecSection.Basics, nameof(spec.Image), "Choose an image.");
        }

        if (spec.ProcessorCount is < 1 or > MaxProcessors)
        {
            Add(SpecSection.Hardware, nameof(spec.ProcessorCount), $"CPU cores must be 1 to {MaxProcessors}.");
        }

        if (spec.MemoryGb is < 1 or > MaxMemoryGb)
        {
            Add(SpecSection.Hardware, nameof(spec.MemoryGb), $"Memory must be 1 to {MaxMemoryGb} GB.");
        }

        if (spec.SecureBoot && !SecureBootTemplates.All.Contains(spec.SecureBootTemplate))
        {
            Add(SpecSection.Hardware, nameof(spec.SecureBootTemplate), "Choose a Secure Boot template.");
        }

        CheckNetwork(spec, Add);
        CheckIdentity(spec, Add);
        CheckProvisioning(spec, secrets, Add);
        return problems;
    }

    public static IPAddress? ParseIPv4(string? text) =>
        text is not null && IPv4Pattern().IsMatch(text.Trim()) && IPAddress.TryParse(text.Trim(), out var address)
            && address.AddressFamily == AddressFamily.InterNetwork
            ? address
            : null;

    /// <summary>The identity the spec gives the VM, as the refresher will read it, or null with the reason.</summary>
    public static VmIdentity? Identity(VmSpec spec, out string? problem)
    {
        problem = null;
        if (!spec.Identity)
        {
            return null;
        }

        if (!VmIdentity.TryCreate(spec.Tenant.Trim().ToLowerInvariant(), spec.AssignedId.Trim().ToLowerInvariant(), spec.Tags, out var identity, out problem))
        {
            return null;
        }

        if (IdentitySize(spec) > IdentityBudget)
        {
            problem = $"The identity is {IdentitySize(spec)} characters, over the limit of {IdentityBudget}. Shorten the assigned ID or remove some tags.";
            return null;
        }

        return identity;
    }

    public static int IdentitySize(VmSpec spec) =>
        spec.Tenant.Trim().Length + spec.AssignedId.Trim().Length + spec.Tags.Sum(t => t.Length + 3);

    private static void CheckTarget(VmTarget target, Action<SpecSection, string, string> add)
    {
        if (target.IsCluster == target.IsHost)
        {
            add(SpecSection.Basics, nameof(VmSpec.Target), target.IsCluster ? "The target must be a cluster or a host, not both." : "The target must be a cluster or a host.");
        }
        else if (target is { IsHost: true, Affinity: not null })
        {
            add(SpecSection.Basics, nameof(VmTarget.Affinity), "Only a VM on a cluster can have affinity.");
        }

        if (target.IsHost && !HostRef.IsValidAddress(target.Name))
        {
            add(SpecSection.Basics, nameof(VmSpec.Target), $"\"{target.Name}\" isn't a host name or an IP address.");
        }

        if (target.AllowedHosts.Concat(target.PreferredHosts).Any(string.IsNullOrWhiteSpace))
        {
            add(SpecSection.Basics, nameof(VmTarget.Affinity), "The affinity has a blank host name.");
        }
        else if (target.PreferredHosts.FirstOrDefault(n => !target.Allows(HostRef.At(n))) is { } ruledOut)
        {
            add(SpecSection.Basics, nameof(VmTarget.Affinity), $"{ruledOut} is a preferred host but isn't an allowed one.");
        }
    }

    private static void CheckNetwork(VmSpec spec, Action<SpecSection, string, string> add)
    {
        if (string.IsNullOrWhiteSpace(spec.VirtualSwitch))
        {
            add(SpecSection.Networking, nameof(spec.VirtualSwitch), "Virtual switch is required.");
        }

        if (spec.VlanId is < 1 or > 4094)
        {
            add(SpecSection.Networking, nameof(spec.VlanId), "VLAN ID must be 1 to 4094.");
        }

        if (spec.MacAddress is { Length: > 0 } mac && MacAddress.Normalize(mac) is null)
        {
            add(SpecSection.Networking, nameof(spec.MacAddress), "MAC address must be 12 hex digits, such as 02-4F-1A-9C-33-E7, and unicast.");
        }

        if (!spec.StaticIPv4)
        {
            return;
        }

        if (!spec.Provision)
        {
            add(SpecSection.Networking, nameof(spec.StaticIPv4), "A static address needs first-boot setup. Turn it on under Provisioning, or use DHCP.");
        }

        var address = ParseIPv4(spec.Address);
        var prefixOk = spec.PrefixLength is >= 1 and <= 30;
        if (address is null)
        {
            add(SpecSection.Networking, nameof(spec.Address), "Address must be an IPv4 address.");
        }

        if (!prefixOk)
        {
            add(SpecSection.Networking, nameof(spec.PrefixLength), "Prefix length must be 1 to 30.");
        }

        if (address is not null && prefixOk && !IsHostAddress(address, spec.PrefixLength))
        {
            add(SpecSection.Networking, nameof(spec.Address), $"{address} is the network or broadcast address of a /{spec.PrefixLength}.");
        }

        var gateway = ParseIPv4(spec.Gateway);
        if (gateway is null)
        {
            add(SpecSection.Networking, nameof(spec.Gateway), "Gateway must be an IPv4 address.");
        }
        else if (address is not null && prefixOk && !SameSubnet(address, gateway, spec.PrefixLength))
        {
            add(SpecSection.Networking, nameof(spec.Gateway), $"Gateway isn't in {Network(address, spec.PrefixLength)}/{spec.PrefixLength}.");
        }
        else if (address is not null && gateway.Equals(address))
        {
            add(SpecSection.Networking, nameof(spec.Gateway), "Gateway can't be the VM's own address.");
        }

        if (ParseIPv4(spec.Dns) is null)
        {
            add(SpecSection.Networking, nameof(spec.Dns), "DNS server must be an IPv4 address.");
        }

        if (!string.IsNullOrWhiteSpace(spec.AlternateDns) && ParseIPv4(spec.AlternateDns) is null)
        {
            add(SpecSection.Networking, nameof(spec.AlternateDns), "Alternate DNS must be an IPv4 address.");
        }

        if (!string.IsNullOrWhiteSpace(spec.SearchDomain) && !DomainPattern().IsMatch(spec.SearchDomain.Trim()))
        {
            add(SpecSection.Networking, nameof(spec.SearchDomain), "Search domain must be a DNS name.");
        }
    }

    private static void CheckIdentity(VmSpec spec, Action<SpecSection, string, string> add)
    {
        if (!spec.Identity)
        {
            return;
        }

        // Proof names one problem for all three, so each is checked beside values that pass.
        var found = 0;
        void Check(string field, string label, string tenant, string assignedId, IReadOnlyList<string> tags)
        {
            if (!VmIdentity.TryCreate(tenant.Trim().ToLowerInvariant(), assignedId.Trim().ToLowerInvariant(), tags, out _, out var problem))
            {
                found++;
                problem = TagIndex().Replace(problem!, m => int.Parse(m.Groups[1].Value) is var i && i < tags.Count ? $"The tag \"{tags[i]}\"" : "A tag")
                    .Replace("assigned-id", "Assigned ID").Replace("security-tags", "Security tags");
                add(SpecSection.Identity, field, label.Length > 0 ? $"{label} is required." : $"{char.ToUpperInvariant(problem[0])}{problem[1..]}");
            }
        }

        Check(nameof(spec.Tenant), string.IsNullOrWhiteSpace(spec.Tenant) ? "Tenant" : "", spec.Tenant, "x", []);
        Check(nameof(spec.AssignedId), string.IsNullOrWhiteSpace(spec.AssignedId) ? "Assigned ID" : "", "x", spec.AssignedId, []);
        Check(nameof(spec.SecurityTags), "", "x", "x", spec.Tags);
        if (found == 0 && Identity(spec, out var whole) is null)
        {
            add(SpecSection.Identity, nameof(spec.Identity), whole!);
        }
    }

    private static void CheckProvisioning(VmSpec spec, VmSecrets? secrets, Action<SpecSection, string, string> add)
    {
        if (!spec.Provision)
        {
            return;
        }

        if (spec.Os == GuestOs.Linux && !LinuxUserPattern().IsMatch(spec.AdminUser))
        {
            add(SpecSection.Provisioning, nameof(spec.AdminUser), "Username must be 1 to 32 lowercase letters, digits, _ or -, starting with a letter or _.");
        }

        if (secrets is not null && secrets.AdminPassword.Length == 0)
        {
            add(SpecSection.Provisioning, nameof(secrets.AdminPassword), "Password is required.");
        }

        if (spec.SshPublicKey is { Length: > 0 } key && !SshKeyPattern().IsMatch(key.Trim()))
        {
            add(SpecSection.Provisioning, nameof(spec.SshPublicKey), "SSH public key must be one line, such as ssh-ed25519 AAAA… comment.");
        }

        if (spec.InitScript is { Length: > 0 } script)
        {
            var extension = Path.GetExtension(script).ToLowerInvariant();
            if (spec.Os == GuestOs.Windows && extension is not (".ps1" or ".cmd" or ".bat"))
            {
                add(SpecSection.Provisioning, nameof(spec.InitScript), "A Windows init script must be .ps1, .cmd or .bat.");
            }
        }

        if (spec.Os == GuestOs.Windows && spec.DomainJoin)
        {
            if (!DomainPattern().IsMatch(spec.Domain.Trim()))
            {
                add(SpecSection.Provisioning, nameof(spec.Domain), "Domain FQDN must be a DNS name.");
            }

            if (string.IsNullOrWhiteSpace(spec.DomainUser))
            {
                add(SpecSection.Provisioning, nameof(spec.DomainUser), "Join user is required.");
            }

            if (secrets is not null && secrets.DomainPassword.Length == 0)
            {
                add(SpecSection.Provisioning, nameof(secrets.DomainPassword), "Join password is required.");
            }
        }
    }

    private static uint ToUInt(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
    }

    private static uint Mask(int prefix) => prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);

    public static string Netmask(int prefix)
    {
        var mask = Mask(prefix);
        return $"{mask >> 24}.{(mask >> 16) & 255}.{(mask >> 8) & 255}.{mask & 255}";
    }

    private static string Network(IPAddress address, int prefix)
    {
        var network = ToUInt(address) & Mask(prefix);
        return $"{network >> 24}.{(network >> 16) & 255}.{(network >> 8) & 255}.{network & 255}";
    }

    private static bool SameSubnet(IPAddress a, IPAddress b, int prefix) => (ToUInt(a) & Mask(prefix)) == (ToUInt(b) & Mask(prefix));

    private static bool IsHostAddress(IPAddress address, int prefix)
    {
        var host = ToUInt(address) & ~Mask(prefix);
        return host != 0 && host != ~Mask(prefix);
    }

    [GeneratedRegex(@"security-tags\[(\d+)\]")]
    private static partial Regex TagIndex();

    // [IPAddress]::TryParse alone also takes forms such as "10.1".
    [GeneratedRegex(@"^\d{1,3}(\.\d{1,3}){3}\z")]
    private static partial Regex IPv4Pattern();

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?\z")]
    private static partial Regex HostnamePattern();

    [GeneratedRegex(@"^(?=.{1,253}\z)([A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*\z")]
    private static partial Regex DomainPattern();

    [GeneratedRegex(@"^[a-z_][a-z0-9_-]{0,31}\z")]
    private static partial Regex LinuxUserPattern();

    [GeneratedRegex(@"^(ssh-(ed25519|rsa|dss)|ecdsa-sha2-nistp(256|384|521)|sk-(ssh-ed25519|ecdsa-sha2-nistp256)@openssh\.com) [A-Za-z0-9+/=]+( [^\r\n]*)?\z")]
    private static partial Regex SshKeyPattern();
}
