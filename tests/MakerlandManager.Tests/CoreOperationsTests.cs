using System.Management.Automation;
using System.Text;
using MakerlandManager.Core.Deployment;
using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Images;
using MakerlandManager.Core.Inventory;
using MakerlandManager.Core.Settings;
using MakerlandManager.Core.Vms;
using Proof.Notes;
using static MakerlandManager.Tests.HyperVDeployerTests;

namespace MakerlandManager.Tests;

public class ProvisioningToggleTests
{
    private static readonly VmSecrets Secrets = new() { AdminPassword = "x" };

    private static string UserData(VmSpec spec, byte[]? script = null) =>
        VmMetadataBlock.Find(FirstBoot.Notes(spec, Secrets, null, script, "abcdefgh"))!.Serve("x").UserData!;

    [Fact]
    public void AnInitScriptReachesBashWithUnixLineEndings()
    {
        var saved = Encoding.UTF8.Preamble.ToArray().Concat(Encoding.UTF8.GetBytes("#!/bin/bash\r\necho hi\r\n")).ToArray();
        Assert.Contains($"content: {Convert.ToBase64String(Encoding.UTF8.GetBytes("#!/bin/bash\necho hi\n"))}", UserData(FirstBootTests.Linux(), saved));
    }

    [Fact]
    public void ADottedHostnameGivesALinuxGuestItsDomain()
    {
        var spec = FirstBootTests.Linux();
        (spec.StaticIPv4, spec.SearchDomain, spec.Hostname) = (false, null, "web01.lab.example");
        Assert.Empty(Validation.Check(spec, Secrets));
        Assert.Equal("web01", spec.GuestHostname);
        Assert.Contains("fqdn: 'web01.lab.example'", UserData(spec));
    }

    [Fact]
    public void WithoutFirstBootOnlyAnIdentityIsWritten()
    {
        var spec = FirstBootTests.Linux();
        (spec.Provision, spec.StaticIPv4) = (false, false);
        Assert.Empty(Validation.Check(spec, new VmSecrets()));
        var block = VmMetadataBlock.Find(FirstBoot.Notes(spec, new VmSecrets(), null, null))!;
        Assert.Equal("acme", block.Identity!.Tenant);
        Assert.Equal(0, block.SensitiveCount);

        spec.Identity = false;
        Assert.Equal("", FirstBoot.Notes(spec, new VmSecrets(), null, null));
        Assert.DoesNotContain(DeployStep.WriteNotes, DeployPlan.Steps(spec));
        Assert.DoesNotContain(DeployStep.WaitForProvisioning, DeployPlan.Steps(spec));
    }

    [Fact]
    public void AStaticAddressNeedsFirstBoot()
    {
        var spec = FirstBootTests.Linux();
        spec.Provision = false;
        Assert.Contains(Validation.Check(spec, Secrets), p => p.Field == nameof(VmSpec.StaticIPv4));
    }

    [Theory]
    [InlineData("0.4.0-beta1+3324ec3", true)]
    [InlineData("0.3.9", false)]
    [InlineData("1.0.0", true)]
    [InlineData("unknown", true)]
    public void TheRefresherMustReadTheNotes(string version, bool enough) => Assert.Equal(enough, DeployPlan.RefresherIsNewEnough(version));

    [Theory]
    [InlineData(null)]
    [InlineData("0.3.1")]
    public async Task AHostWithoutAUsableRefresherIsRefusedBeforeAnythingIsMade(string? refresher)
    {
        var hosts = new FakeHosts
        {
            Answer = (_, _, _) => [Object(("Cluster", null), ("Nodes", Array.Empty<string>()), ("Macs", Array.Empty<string>()), ("Refresher", refresher))],
        };
        var request = new DeployRequest(FirstBootTests.Linux(), Secrets, HostRef.At("hv01.lab.example"), null);
        request.Spec.Target = VmTarget.OnHost("hv01");
        var failure = await Assert.ThrowsAsync<DeployException>(() => new HyperVDeployer(hosts).DeployAsync(request, new Progress<StepUpdate>(), TestContext.Current.CancellationToken));
        Assert.Contains("need Proof", failure.Message);
        Assert.Single(hosts.Calls);
    }

    [Fact]
    public async Task WithoutFirstBootOrIdentityNothingIsWrittenOrAwaited()
    {
        var spec = FirstBootTests.Linux();
        (spec.Provision, spec.StaticIPv4, spec.Identity, spec.Target) = (false, false, false, VmTarget.OnHost("hv01"));
        var hosts = new FakeHosts
        {
            Answer = (_, script, _) =>
                script.Contains("Get-ClusterNode") ? [Object(("Cluster", null), ("Nodes", Array.Empty<string>()), ("Macs", Array.Empty<string>()), ("Refresher", null))]
                : script.Contains("New-VM") ? [new PSObject(Guid.NewGuid().ToString())]
                : script.Contains("Start-VM") ? [new PSObject("HV01")]
                : [],
        };
        var result = await new HyperVDeployer(hosts).DeployAsync(
            new DeployRequest(spec, new VmSecrets(), HostRef.At("hv01.lab.example"), null), new Progress<StepUpdate>(), TestContext.Current.CancellationToken);
        Assert.Equal(Provisioning.None, result.Provisioning);
        Assert.DoesNotContain(hosts.Calls, c => c.Script.Contains("Set-VM -Notes"));
    }
}

public class VmControlTests
{
    private static readonly VmRef Vm = new(Guid.NewGuid(), "web01", HostRef.At("hv01.lab.example"));

    [Fact]
    public async Task ADeleteSaysWhatItKept()
    {
        var hosts = new FakeHosts { Answer = (_, _, _) => [Object(("Deleted", new[] { "a" }), ("Kept", "b"))] };
        var result = await new HyperVVmControl(hosts).DeleteAsync(Vm, true, TestContext.Current.CancellationToken);
        Assert.Equal((["a"], ["b"]), (result.Deleted.ToArray(), result.Kept.ToArray()), new PairComparer());
        var call = hosts.Calls[^1];
        Assert.Equal((Vm.Id.ToString(), "web01", true), (call.Parameters["Id"], call.Parameters["Name"], call.Parameters["DeleteDisks"]));
        Assert.Equal("hv01.lab.example", call.Host);
    }

    [Fact]
    public async Task EveryActionIsValidPowerShellThatTakesWhatItIsGiven()
    {
        var hosts = new FakeHosts { Answer = (_, _, _) => [Object(("Deleted", null), ("Kept", null))] };
        var control = new HyperVVmControl(hosts);
        var none = TestContext.Current.CancellationToken;
        await control.StartAsync(Vm, none);
        await control.ShutDownAsync(Vm, none);
        await control.TurnOffAsync(Vm, none);
        await control.RestartAsync(Vm, none);
        await control.DeleteAsync(Vm, false, none);
        await control.FinishProvisioningAsync(Vm, true, none);
        Assert.Equal(6, hosts.Calls.Count);
        Assert.All(hosts.Calls, c => PowerShellSyntax.Check(c.Script, c.Parameters.Keys));
    }

    [Fact]
    public async Task NothingRunsUntilSignedIn()
    {
        var hosts = new FakeHosts { SignedIn = false };
        await Assert.ThrowsAsync<SignInRequiredException>(() => new HyperVVmControl(hosts).StartAsync(Vm, TestContext.Current.CancellationToken));
        Assert.Empty(hosts.Opened);
    }

    private sealed class PairComparer : IEqualityComparer<(string[], string[])>
    {
        public bool Equals((string[], string[]) x, (string[], string[]) y) => x.Item1.SequenceEqual(y.Item1) && x.Item2.SequenceEqual(y.Item2);

        public int GetHashCode((string[], string[]) obj) => 0;
    }
}

public static class PowerShellSyntax
{
    public static void Check(string script, IEnumerable<string> parameters)
    {
        var ast = System.Management.Automation.Language.Parser.ParseInput(script, out _, out var errors);
        Assert.Empty(errors);
        Assert.Equal(parameters.Order(StringComparer.OrdinalIgnoreCase),
            (ast.ParamBlock?.Parameters.Select(p => p.Name.VariablePath.UserPath) ?? []).Order(StringComparer.OrdinalIgnoreCase));
    }
}

public sealed class ImageImporterTests : IDisposable
{
    private readonly string file = Path.Combine(Path.GetTempPath(), $"mm-{Guid.NewGuid():N}.vhdx");
    private static readonly ImageLibrary Library = new("images", @"C:\Images", "hv01");
    private static readonly HostRef Host = HostRef.At("hv01.lab.example");

    public ImageImporterTests() => File.WriteAllBytes(file, new byte[1000]);

    public void Dispose() => File.Delete(file);

    private sealed class Upload(Exception? fails = null) : IFileUpload
    {
        public string? Destination { get; private set; }

        public Task UploadAsync(string file, HostRef host, string destination, CancellationToken cancellationToken = default)
        {
            Destination = destination;
            return fails is null ? Task.CompletedTask : Task.FromException(fails);
        }
    }

    [Fact]
    public async Task AnImageIsNamedOnlyOnceItIsWhole()
    {
        var hosts = new FakeHosts();
        var upload = new Upload();
        await new ImageImporter(hosts, upload).ImportAsync(file, Library, Host, null, TestContext.Current.CancellationToken);
        Assert.EndsWith(".partial", upload.Destination);
        var last = hosts.Calls[^1];
        Assert.Contains("Move-Item", last.Script);
        Assert.Equal((upload.Destination, @"C:\Images\" + Path.GetFileName(file)), (last.Parameters["Partial"], last.Parameters["Destination"]));
        Assert.All(hosts.Calls, c => PowerShellSyntax.Check(c.Script, c.Parameters.Keys));
    }

    [Fact]
    public async Task AFailedImportRemovesOnlyItsOwnPartialFile()
    {
        var hosts = new FakeHosts();
        var upload = new Upload(new IOException("cut off"));
        await Assert.ThrowsAsync<IOException>(() => new ImageImporter(hosts, upload).ImportAsync(file, Library, Host, null, TestContext.Current.CancellationToken));
        Assert.Contains("Remove-Item", hosts.Calls[^1].Script);
        Assert.Equal(upload.Destination, hosts.Calls[^1].Parameters["Path"]);
        Assert.DoesNotContain(hosts.Calls, c => c.Script.Contains("Move-Item"));
    }

    [Fact]
    public void SftpGetsAWindowsPathItUnderstands()
    {
        Assert.Equal("put \"/tmp/my image.vhdx\" \"/C:/Images/a.vhdx\"\n", SftpUpload.Batch("/tmp/my image.vhdx", @"C:\Images\a.vhdx"));
        Assert.Equal(["-b", "-", "-o", "BatchMode=yes", "-o", @"User=lab\me", "hv01.lab.example"], SftpUpload.Arguments(@"lab\me", Host));
    }
}

public class SettingsStoreTests
{
    [Fact]
    public void SavedSettingsReadBackAndReplaceTheCurrentOnes()
    {
        var path = Path.Combine(Path.GetTempPath(), $"mm-{Guid.NewGuid():N}", "settings.json");
        try
        {
            var store = new SettingsStore(new ClientSettings(), path);
            var changed = 0;
            store.Changed += (_, _) => changed++;
            store.Save(new ClientSettings { SshUser = "me", Theme = "light", Hosts = ["hv01.lab.example"], Libraries = [new("images", @"C:\Images", "hv01")] });
            var read = ClientSettings.Load(path)!;
            Assert.Equal(("me", "light", 1), (read.SshUser, read.Theme, changed));
            Assert.Equal(store.Current.Hosts, read.Hosts);
            Assert.Equal(store.Current.Libraries, read.Libraries);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }
}
