using System.Text;
using System.Text.Json;
using MakerlandManager.Core.Deployment;
using Proof.Notes;

namespace MakerlandManager.Tests;

public class FirstBootTests
{
    public static VmSpec Linux() => new()
    {
        Name = "k8s-w-05",
        Os = GuestOs.Linux,
        Target = VmTarget.OnCluster("lab-cl01"),
        VmHome = @"C:\ClusterStorage\Volume1\VMs",
        Library = @"C:\ClusterStorage\Volume1\Images",
        Image = "ubuntu-24.04-2612.vhdx",
        ProcessorCount = 8,
        MemoryGb = 16,
        VirtualSwitch = "vSwitch-Trunk",
        VlanId = 20,
        StaticIPv4 = true,
        Address = "10.20.0.55",
        PrefixLength = 24,
        Gateway = "10.20.0.1",
        Dns = "10.20.0.10",
        SearchDomain = "lab.example",
        Identity = true,
        Tenant = "acme",
        AssignedId = "k8s-w-05",
        SecurityTags = "web, backup",
        AdminUser = "alex",
        SshPublicKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIExample alex@laptop",
    };

    private static readonly VmSecrets Secrets = new() { AdminPassword = "correct horse", DomainPassword = "battery staple" };

    [Fact]
    public void HashesLikeOpenSsl() =>
        Assert.Equal(
            "$6$saltstring$svn8UoSVapNtMuq1ukKS4tPQd8iKwSMHWjl/O817G3uBnIFNjnQJuesI68u4OTLiBFdcbYEdFCoEOfaS35inz1",
            Sha512Crypt.Hash("Hello world!", "saltstring"));

    [Fact]
    public void LinuxNotesReadBackAsTheRefresherServesThem()
    {
        var notes = FirstBoot.Notes(Linux(), Secrets, "024F1A9C33E7", Encoding.UTF8.GetBytes("echo hi\n"), passwordSalt: "abcdefgh");

        var block = VmMetadataBlock.Find(notes)!;
        Assert.Equal(ProvisioningStatus.Pending, block.Provisioning);
        Assert.Equal("acme", block.Identity!.Tenant);
        Assert.Equal(["web", "backup"], block.Identity.SecurityTags);
        Assert.Equal(1, block.SensitiveCount);

        var served = block.Serve("k8s-w-05");
        Assert.Equal("k8s-w-05", served.MetaData.GetProperty("hostname").GetString());

        var network = JsonDocument.Parse(served.NetworkData!).RootElement;
        Assert.Equal("02:4f:1a:9c:33:e7", network.GetProperty("links")[0].GetProperty("ethernet_mac_address").GetString());
        Assert.Equal("255.255.255.0", network.GetProperty("networks")[0].GetProperty("netmask").GetString());

        var userData = served.UserData!;
        Assert.StartsWith("#cloud-config\n", userData);
        Assert.Contains($"passwd: '{Sha512Crypt.Hash("correct horse", "abcdefgh")}'", userData);
        Assert.Contains("- 'ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIExample alex@laptop'", userData);
        Assert.Contains("fqdn: 'k8s-w-05.lab.example'", userData);
        Assert.Contains($"content: {Convert.ToBase64String(Encoding.UTF8.GetBytes("echo hi\n"))}", userData);
        Assert.Contains("http://127.0.0.1:8169/proof/v1/provisioning/$r", userData);
        Assert.DoesNotContain("%%", userData);
    }

    [Fact]
    public void WindowsNotesCarryTheAdminPasswordAsSensitive()
    {
        var spec = Linux();
        spec.Name = "win-app-01";
        spec.Os = GuestOs.Windows;
        spec.DomainJoin = true;
        spec.Domain = "lab.example";
        spec.DomainUser = @"LAB\svc-join";
        spec.TimeZone = "US Mountain Standard Time";

        var block = VmMetadataBlock.Find(FirstBoot.Notes(spec, Secrets, "024F1A9C33E7", null))!;
        Assert.Equal(2, block.SensitiveCount);

        var served = block.Serve("win-app-01");
        Assert.Equal("correct horse", served.MetaData.GetProperty("admin_pass").GetString());
        Assert.StartsWith("#ps1", served.UserData);
        Assert.Contains($"$domainPassword = '{Convert.ToBase64String(Encoding.UTF8.GetBytes("battery staple"))}'", served.UserData);
        Assert.Contains($"$timeZone = '{Convert.ToBase64String(Encoding.UTF8.GetBytes("US Mountain Standard Time"))}'", served.UserData);
        Assert.Contains("\"id\": \"Ethernet\"", served.NetworkData);
    }

    [Fact]
    public void RedactingLeavesNoSecret()
    {
        var spec = Linux();
        spec.Os = GuestOs.Windows;
        spec.Name = "win-app-01";
        var redacted = FirstBoot.RedactedNotes(spec, Secrets, null, null);

        Assert.DoesNotContain("correct horse", redacted);
        Assert.DoesNotContain("$6$", redacted);
        Assert.Contains("admin_pass: '<sensitive: 13 characters", redacted);
        Assert.Contains("user-data: '<sensitive: ", redacted);
        Assert.Contains("#proof-metadata-end", redacted);
    }

    [Fact]
    public void DhcpLeavesOutNetworkData()
    {
        var spec = Linux();
        spec.StaticIPv4 = false;
        Assert.Null(VmMetadataBlock.Find(FirstBoot.Notes(spec, Secrets, null, null))!.Serve(null).NetworkData);
    }

    [Fact]
    public void ATooBigInitScriptIsRefused() =>
        Assert.Throws<VmMetadataException>(() => FirstBoot.Notes(Linux(), Secrets, null, new byte[30_000]));
}
