using MakerlandManager.Core.Deployment;
using MakerlandManager.Core.Hosts;

namespace MakerlandManager.Tests;

public class ValidationTests
{
    private static readonly VmSecrets Secrets = new() { AdminPassword = "x" };

    private static IEnumerable<string> Fields(VmSpec spec) => Validation.Check(spec, Secrets).Select(p => p.Field);

    [Fact]
    public void ACompleteSpecPasses() => Assert.Empty(Validation.Check(FirstBootTests.Linux(), Secrets));

    [Fact]
    public void AGatewayOutsideTheSubnetIsCaught()
    {
        var spec = FirstBootTests.Linux();
        spec.Gateway = "10.21.0.1";
        Assert.Equal([nameof(VmSpec.Gateway)], Fields(spec));
    }

    [Theory]
    [InlineData("10.20.0.0")]
    [InlineData("10.20.0.255")]
    [InlineData("10.1")]
    public void TheAddressMustBeAHostAddress(string address)
    {
        var spec = FirstBootTests.Linux();
        spec.Address = address;
        Assert.Contains(nameof(VmSpec.Address), Fields(spec));
    }

    [Fact]
    public void AWindowsHostnameFitsNetBios()
    {
        var spec = FirstBootTests.Linux();
        spec.Os = GuestOs.Windows;
        spec.Name = "a-very-long-windows-name";
        Assert.Contains(nameof(VmSpec.Hostname), Fields(spec));
    }

    [Fact]
    public void AnIdentityOverTheBudgetIsCaught()
    {
        var spec = FirstBootTests.Linux();
        spec.SecurityTags = string.Join(' ', Enumerable.Range(0, 16).Select(i => $"tag-{i}-{new string('x', 20)}"));
        Assert.Equal([nameof(VmSpec.Identity)], Fields(spec));
    }

    [Theory]
    [InlineData("-oProxyCommand=x.example")]
    [InlineData("hv01.lab.example -v")]
    public void AHostSshWouldReadAsAnOptionIsCaught(string host)
    {
        var spec = FirstBootTests.Linux();
        spec.Target = VmTarget.OnHost(host);
        Assert.Contains(nameof(VmSpec.Target), Fields(spec));
    }

    [Theory]
    [InlineData("hv01")]
    [InlineData("hv_01.lab.example")]
    [InlineData("10.20.0.5")]
    [InlineData("fe80::1%en0")]
    public void HostNamesAndAddressesAreAccepted(string host) => Assert.True(HostRef.IsValidAddress(host));

    [Fact]
    public async Task NoSessionOpensToAnOption()
    {
        var failure = await Assert.ThrowsAsync<HostCommandException>(() => new SshHostSessions(() => "me").OpenAsync("-oProxyCommand=x", TestContext.Current.CancellationToken));
        Assert.Contains("isn't a host name", failure.Message);
    }

    [Fact]
    public void ACapitalTagIsCaught()
    {
        var spec = FirstBootTests.Linux();
        spec.SecurityTags = "Web";
        Assert.Equal([nameof(VmSpec.SecurityTags)], Fields(spec));
    }

    [Fact]
    public void AMulticastMacIsRefused()
    {
        Assert.Null(MacAddress.Normalize("01-00-5E-00-00-01"));
        Assert.Equal("024F1A9C33E7", MacAddress.Normalize("02:4f:1a:9c:33:e7"));
        Assert.StartsWith("02", MacAddress.NewLocal(new HashSet<string>()));
    }

    [Fact]
    public void ASpecSurvivesYaml()
    {
        var spec = FirstBootTests.Linux();
        var yaml = SpecFile.Write(spec);
        Assert.Contains("switch: vSwitch-Trunk", yaml);
        Assert.Contains("static-ipv4: true", yaml);
        Assert.Equal(yaml, SpecFile.Write(SpecFile.Read(yaml)));
    }
}
