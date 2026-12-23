using System.ComponentModel;
using System.Runtime.CompilerServices;
using YamlDotNet.Serialization;

namespace MakerlandManager.Core.Deployment;

public enum GuestOs
{
    Linux,
    Windows,
}

/// <summary>
/// Everything a new VM is made from except its secrets, which are in <see cref="VmSecrets"/> so a spec can be saved and
/// shared. The app binds its New VM form to this, and <c>mm vm create --spec</c> reads it from YAML.
/// </summary>
public sealed class VmSpec : INotifyPropertyChanged
{
    private string name = "";
    private string? hostname;
    private GuestOs os;
    private VmTarget target = VmTarget.None;
    private string vmHome = "";
    private string library = "";
    private string image = "";
    private int processorCount = 2;
    private int memoryGb = 4;
    private bool secureBoot = true;
    private string secureBootTemplate = SecureBootTemplates.Uefi;
    private string virtualSwitch = "";
    private int? vlanId;
    private string? macAddress;
    private bool staticIPv4;
    private string address = "";
    private int prefixLength = 24;
    private string gateway = "";
    private string dns = "";
    private string? alternateDns;
    private string? searchDomain;
    private bool identity;
    private string tenant = "";
    private string assignedId = "";
    private string securityTags = "";
    private string adminUser = "";
    private string? sshPublicKey;
    private bool provision = true;
    private string? initScript;
    private string? timeZone;
    private bool domainJoin;
    private string domain = "";
    private string domainUser = "";
    private string? domainOu;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name { get => name; set => Set(ref name, value ?? ""); }

    /// <summary>The guest's hostname, for Linux with or without its domain; the VM's name when left empty.</summary>
    public string? Hostname { get => hostname; set => Set(ref hostname, value); }

    public GuestOs Os { get => os; set => Set(ref os, value); }

    public VmTarget Target { get => target; set => Set(ref target, value ?? VmTarget.None); }

    /// <summary>The folder on the host the VM's own folder is made in.</summary>
    public string VmHome { get => vmHome; set => Set(ref vmHome, value ?? ""); }

    /// <summary>The image library's folder, as the host reads it.</summary>
    public string Library { get => library; set => Set(ref library, value ?? ""); }

    /// <summary>The image's file name in <see cref="Library"/>.</summary>
    public string Image { get => image; set => Set(ref image, value ?? ""); }

    public int ProcessorCount { get => processorCount; set => Set(ref processorCount, value); }

    public int MemoryGb { get => memoryGb; set => Set(ref memoryGb, value); }

    public bool SecureBoot { get => secureBoot; set => Set(ref secureBoot, value); }

    public string SecureBootTemplate { get => secureBootTemplate; set => Set(ref secureBootTemplate, value ?? ""); }

    [YamlMember(Alias = "switch")]
    public string VirtualSwitch { get => virtualSwitch; set => Set(ref virtualSwitch, value ?? ""); }

    public int? VlanId { get => vlanId; set => Set(ref vlanId, value); }

    /// <summary>A MAC to give the adapter, or null to pick an unused one at create.</summary>
    public string? MacAddress { get => macAddress; set => Set(ref macAddress, value); }

    /// <summary>A static IPv4 address from the fields below, or DHCP.</summary>
    [YamlMember(Alias = "static-ipv4")]
    public bool StaticIPv4 { get => staticIPv4; set => Set(ref staticIPv4, value); }

    public string Address { get => address; set => Set(ref address, value ?? ""); }

    public int PrefixLength { get => prefixLength; set => Set(ref prefixLength, value); }

    public string Gateway { get => gateway; set => Set(ref gateway, value ?? ""); }

    public string Dns { get => dns; set => Set(ref dns, value ?? ""); }

    public string? AlternateDns { get => alternateDns; set => Set(ref alternateDns, value); }

    public string? SearchDomain { get => searchDomain; set => Set(ref searchDomain, value); }

    /// <summary>Whether the VM gets a Proof identity from the fields below.</summary>
    public bool Identity { get => identity; set => Set(ref identity, value); }

    public string Tenant { get => tenant; set => Set(ref tenant, value ?? ""); }

    public string AssignedId { get => assignedId; set => Set(ref assignedId, value ?? ""); }

    /// <summary>Separated by spaces or commas.</summary>
    public string SecurityTags { get => securityTags; set => Set(ref securityTags, value ?? ""); }

    /// <summary>
    /// Whether the guest sets itself up on first boot: its hostname, static address, admin account and init script.
    /// Without it the VM starts as its image left it.
    /// </summary>
    public bool Provision { get => provision; set => Set(ref provision, value); }

    /// <summary>The Linux admin account; Windows always uses Administrator.</summary>
    public string AdminUser { get => adminUser; set => Set(ref adminUser, value ?? ""); }

    public string? SshPublicKey { get => sshPublicKey; set => Set(ref sshPublicKey, value); }

    /// <summary>A script on this machine to run at the end of first boot.</summary>
    public string? InitScript { get => initScript; set => Set(ref initScript, value); }

    /// <summary>A Windows guest's time zone, by Windows ID; this machine's when empty.</summary>
    public string? TimeZone { get => timeZone; set => Set(ref timeZone, value); }

    public bool DomainJoin { get => domainJoin; set => Set(ref domainJoin, value); }

    public string Domain { get => domain; set => Set(ref domain, value ?? ""); }

    public string DomainUser { get => domainUser; set => Set(ref domainUser, value ?? ""); }

    public string? DomainOu { get => domainOu; set => Set(ref domainOu, value); }

    /// <summary>The guest's hostname, without a Linux guest's domain.</summary>
    [YamlIgnore]
    public string GuestHostname => Os == GuestOs.Linux ? FullHostname.Split('.', 2)[0] : FullHostname;

    /// <summary>A Linux guest's domain: the hostname's own, or else a static address's search domain.</summary>
    [YamlIgnore]
    public string? GuestDomain =>
        Os == GuestOs.Linux && FullHostname.Split('.', 2) is [_, var own] ? own
        : !StaticIPv4 || string.IsNullOrWhiteSpace(SearchDomain) ? null : SearchDomain.Trim();

    private string FullHostname => string.IsNullOrWhiteSpace(Hostname) ? Name.Trim() : Hostname.Trim();

    [YamlIgnore]
    public IReadOnlyList<string> Tags =>
        SecurityTags.Split([',', ' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>A copy, so a saved spec can be edited without changing the one it came from.</summary>
    public VmSpec Clone()
    {
        var copy = (VmSpec)MemberwiseClone();
        copy.PropertyChanged = null;
        return copy;
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }
}

/// <summary>Kept out of <see cref="VmSpec"/> so a spec never carries them; they go only into the VM's notes.</summary>
public sealed class VmSecrets
{
    public string AdminPassword { get; set; } = "";

    public string DomainPassword { get; set; } = "";
}

public static class SecureBootTemplates
{
    public const string Uefi = "MicrosoftUEFICertificateAuthority";
    public const string Windows = "MicrosoftWindows";

    public static IReadOnlyList<string> All { get; } = [Uefi, Windows];
}
