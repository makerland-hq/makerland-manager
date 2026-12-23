using System.Management.Automation;
using MakerlandManager.Core.Deployment;
using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Inventory;
using Proof.Notes;

namespace MakerlandManager.Tests;

public class HyperVDeployerTests
{
    internal sealed class FakeHosts : IHostSessions
    {
        public List<(string Host, string Script, IReadOnlyDictionary<string, object?> Parameters)> Calls { get; } = [];

        public Func<string, string, IReadOnlyDictionary<string, object?>, IReadOnlyList<PSObject>> Answer { get; set; } = (_, _, _) => [];

        public bool SignedIn { get; set; } = true;

        public List<string> Opened { get; } = [];

        public Task CheckSignInAsync(CancellationToken cancellationToken = default) =>
            SignedIn ? Task.CompletedTask : Task.FromException(new SignInRequiredException("Sign in, then try again."));

        public Task<IHostSession> OpenAsync(string host, CancellationToken cancellationToken = default)
        {
            Opened.Add(host);
            return Task.FromResult<IHostSession>(new Session(this, host));
        }

        private sealed class Session(FakeHosts hosts, string host) : IHostSession
        {
            public string Host => host;

            public Task<IReadOnlyList<PSObject>> InvokeAsync(string script, IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken cancellationToken = default)
            {
                parameters ??= new Dictionary<string, object?>();
                PowerShellSyntax.Check(script, parameters.Keys);
                hosts.Calls.Add((host, script, parameters));
                return Task.FromResult(hosts.Answer(host, script, parameters));
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    internal static PSObject Object(params (string Name, object? Value)[] properties)
    {
        var result = new PSObject();
        foreach (var (name, value) in properties)
        {
            result.Properties.Add(new PSNoteProperty(name, value));
        }

        return result;
    }

    /// <summary>A clock that moves ten minutes every time it's read.</summary>
    private sealed class RacingClock : TimeProvider
    {
        private long now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => now += TimeSpan.FromMinutes(10).Ticks;
    }

    private static readonly HostRef Hv01 = new("hv01", "hv01.lab.example");

    private static DeployRequest Request(VmTarget? target = null)
    {
        var spec = FirstBootTests.Linux();
        spec.Target = target ?? VmTarget.OnCluster("lab-cl01");
        return new(spec, new VmSecrets { AdminPassword = "x" }, Hv01, null);
    }

    /// <summary>A standalone host that answers every step, with the guest reporting <paramref name="status"/>.</summary>
    private static Func<string, string, IReadOnlyDictionary<string, object?>, IReadOnlyList<PSObject>> Standalone(Guid id, Func<string, string?> notes)
    {
        string? written = null;
        return (_, script, parameters) =>
        {
            if (script.Contains("Get-ClusterNode"))
            {
                return [Object(("Cluster", null), ("Nodes", Array.Empty<string>()), ("Macs", Array.Empty<string>()), ("Refresher", "0.4.2"))];
            }

            if (script.Contains("New-VM"))
            {
                return [new PSObject(id.ToString())];
            }

            if (script.Contains("Set-VM -Notes"))
            {
                written = (string)parameters["Notes"]!;
            }

            if (script.Contains("Start-VM"))
            {
                return [new PSObject("HV01")];
            }

            if (script.Contains("$vm.Notes"))
            {
                return [Object(("Notes", notes(written!)), ("State", "Running"))];
            }

            return [];
        };
    }

    private sealed class Updates : IProgress<StepUpdate>
    {
        public List<StepUpdate> All { get; } = [];

        public void Report(StepUpdate value) => All.Add(value);
    }

    [Fact]
    public async Task MakesAClusteredVmAndWaitsForTheGuest()
    {
        var id = Guid.NewGuid();
        var polls = 0;
        string? written = null;
        var hosts = new FakeHosts
        {
            Answer = (host, script, parameters) =>
            {
                if (script.Contains("Get-ClusterNode"))
                {
                    return [Object(("Cluster", "lab-cl01"), ("Nodes", new[] { "hv01", "hv02" }), ("Members", new[] { "HV01", "HV02", "HV03" }), ("Macs", new[] { "00155D010203" }), ("Refresher", "0.4.2"))];
                }

                if (script.Contains("Exists ="))
                {
                    return [Object(("Exists", false), ("Macs", new[] { "00155D040506" }))];
                }

                if (script.Contains("New-VM"))
                {
                    return [new PSObject(id.ToString())];
                }

                if (script.Contains("Set-VM -Notes"))
                {
                    written = (string)parameters["Notes"]!;
                }

                if (script.Contains("Start-ClusterGroup") || script.Contains("OwnerNode") && !script.Contains("Start"))
                {
                    return [new PSObject("HV02")];
                }

                if (script.Contains("$vm.Notes"))
                {
                    var notes = ++polls < 2 ? written! : VmMetadataBlock.Find(written)!.Finish(ProvisioningStatus.Complete, id.ToString(), DateTimeOffset.UtcNow);
                    return [Object(("Notes", notes), ("State", "Running"))];
                }

                return [];
            },
        };

        var updates = new Updates();
        var deployer = new HyperVDeployer(hosts) { PollInterval = TimeSpan.Zero };
        var result = await deployer.DeployAsync(
            Request(VmTarget.OnCluster("lab-cl01", NodeAffinity.Of(["hv01.lab.example", "hv03"], ["hv03"]))), updates);

        // The affinity is in place before the cluster chooses a node for the first start.
        var role = hosts.Calls.FindIndex(c => c.Script.Contains("Add-ClusterGroup"));
        Assert.Equal(["hv01", "hv03"], (string[])hosts.Calls[role].Parameters["Allowed"]!);
        Assert.Equal(["hv03"], (string[])hosts.Calls[role].Parameters["Preferred"]!);
        Assert.True(role < hosts.Calls.FindIndex(c => c.Script.Contains("Start-ClusterGroup") && c.Script.Contains("-ChooseBestNode")));

        Assert.Equal(Provisioning.Complete, result.Provisioning);
        Assert.Equal(id, result.VmId);
        Assert.DoesNotContain(result.Mac, new[] { "00155D010203", "00155D040506" });

        // The peer is checked over a session to it, by FQDN.
        Assert.Contains(hosts.Calls, c => c.Host == "hv02.lab.example" && c.Script.Contains("Exists ="));
        // Once the VM runs on hv02, its notes are read there.
        Assert.Contains(hosts.Calls, c => c.Host.Equals("hv02.lab.example", StringComparison.OrdinalIgnoreCase) && c.Script.Contains("$vm.Notes"));

        Assert.Contains(MacAddress.Colon(result.Mac), written);
        Assert.Equal(
            [DeployStep.CheckTarget, DeployStep.PrepareDisk, DeployStep.ConfigureHardware, DeployStep.WriteNotes, DeployStep.AddToCluster, DeployStep.StartVm, DeployStep.WaitForProvisioning, DeployStep.ProvisioningFinished],
            updates.All.Where(u => u.State == StepState.Done).Select(u => u.Step));

        Assert.Equal(16L << 30, hosts.Calls.Single(c => c.Script.Contains("New-VM")).Parameters["MemoryBytes"]);
        var hardware = hosts.Calls.Single(c => c.Script.Contains("Set-VMProcessor")).Parameters;
        Assert.Equal(id.ToString(), hardware["Id"]);
        Assert.Equal(20, hardware["VlanId"]);
        Assert.Equal(@"C:\ClusterStorage\Volume1\VMs\k8s-w-05\osdisk.vhdx", hardware["Disk"]);
        Assert.Equal(@"C:\ClusterStorage\Volume1\Images\ubuntu-24.04-2612.vhdx",
            hosts.Calls.Single(c => c.Script.Contains("Copy-Item")).Parameters["Source"]);
    }

    [Theory]
    [InlineData(3, "10.20.0.77")]
    [InlineData(int.MaxValue, null)]
    public async Task ADhcpAddressIsWaitedForButNotForever(int readsUntilKnown, string? expected)
    {
        string? written = null;
        var reads = 0;
        var hosts = new FakeHosts
        {
            Answer = (host, script, parameters) =>
            {
                if (script.Contains("Get-ClusterNode"))
                {
                    return [Object(("Cluster", null), ("Nodes", Array.Empty<string>()), ("Macs", Array.Empty<string>()), ("Refresher", "0.4.2"))];
                }

                if (script.Contains("Set-VM -Notes"))
                {
                    written = (string)parameters["Notes"]!;
                }

                if (script.Contains("$vm.Notes"))
                {
                    // The second read fails, which mustn't fail a deployment that's done.
                    return ++reads == 2 ? throw new HostCommandException(host, "busy")
                        : [Object(("Notes", VmMetadataBlock.Find(written)!.Finish(ProvisioningStatus.Complete, "x", DateTimeOffset.UtcNow)), ("State", "Running"),
                            ("Ips", reads > readsUntilKnown ? "fe80::1,169.254.3.4,10.20.0.77" : "fe80::1,169.254.3.4"))];
                }

                return script.Contains("New-VM") ? [new PSObject(Guid.NewGuid().ToString())] : script.Contains("Start-VM") ? [new PSObject("HV01")] : [];
            },
        };
        var request = Request(VmTarget.OnHost("hv01"));
        request.Spec.StaticIPv4 = false;

        var result = await new HyperVDeployer(hosts) { PollInterval = TimeSpan.FromMilliseconds(1), AddressTimeout = TimeSpan.FromSeconds(expected is null ? 0.1 : 20) }
            .DeployAsync(request, new Updates(), TestContext.Current.CancellationToken);

        Assert.Equal((Provisioning.Complete, expected), (result.Provisioning, DeploymentSummary.Of(result, request.Spec).IPv4));
    }

    [Fact]
    public async Task AFailingStepStopsTheDeployment()
    {
        var hosts = new FakeHosts
        {
            Answer = (host, script, _) => script.Contains("Get-ClusterNode")
                ? throw new HostCommandException(host, "A VM named k8s-w-05 already exists on HV01.")
                : [],
        };

        var deployer = new HyperVDeployer(hosts);
        var failure = await Assert.ThrowsAsync<DeployException>(() => deployer.DeployAsync(
            Request(), new Updates()));

        Assert.Equal(DeployStep.CheckTarget, failure.Step);
        Assert.Single(hosts.Calls);
    }

    [Fact]
    public async Task AGuestThatReportsFailureFailsTheLastStep()
    {
        string? written = null;
        var hosts = new FakeHosts
        {
            Answer = (_, script, parameters) =>
            {
                if (script.Contains("Get-ClusterNode"))
                {
                    return [Object(("Cluster", null), ("Nodes", Array.Empty<string>()), ("Macs", Array.Empty<string>()), ("Refresher", "0.4.2"))];
                }

                if (script.Contains("New-VM"))
                {
                    return [new PSObject(Guid.NewGuid().ToString())];
                }

                if (script.Contains("Set-VM -Notes"))
                {
                    written = (string)parameters["Notes"]!;
                }

                if (script.Contains("Start-VM"))
                {
                    return [new PSObject("HV01")];
                }

                if (script.Contains("$vm.Notes"))
                {
                    return [Object(("Notes", VmMetadataBlock.Find(written)!.Finish(ProvisioningStatus.Failed, "x", DateTimeOffset.UtcNow)), ("State", "Running"))];
                }

                return [];
            },
        };

        var updates = new Updates();
        var failure = await Assert.ThrowsAsync<DeployException>(() => new HyperVDeployer(hosts) { PollInterval = TimeSpan.Zero }.DeployAsync(
            Request(VmTarget.OnHost("hv01")), updates));

        Assert.Equal(DeployStep.ProvisioningFinished, failure.Step);
        Assert.DoesNotContain(updates.All, u => u.Step == DeployStep.AddToCluster);
    }

    [Fact]
    public async Task NothingIsRunUntilTheUserIsSignedIn()
    {
        var hosts = new FakeHosts { SignedIn = false };

        var failure = await Assert.ThrowsAsync<DeployException>(() => new HyperVDeployer(hosts).DeployAsync(Request(), new Updates()));

        Assert.Equal(DeployStep.CheckTarget, failure.Step);
        Assert.IsType<SignInRequiredException>(failure.InnerException);
        Assert.Empty(hosts.Opened);
    }

    [Fact]
    public async Task APeerThatAlreadyHasTheVmStopsTheCheck()
    {
        var hosts = new FakeHosts
        {
            Answer = (host, script, _) =>
                script.Contains("Get-ClusterNode") ? [Object(("Cluster", "lab-cl01"), ("Nodes", new[] { "hv01", "hv02" }), ("Members", new[] { "HV01", "HV02", "HV03" }), ("Macs", Array.Empty<string>()), ("Refresher", "0.4.2"))]
                : script.Contains("Exists =") ? [Object(("Exists", host.StartsWith("hv02")), ("Macs", Array.Empty<string>()))]
                : [],
        };

        var failure = await Assert.ThrowsAsync<DeployException>(() => new HyperVDeployer(hosts).DeployAsync(Request(), new Updates()));

        Assert.Equal(DeployStep.CheckTarget, failure.Step);
        Assert.Contains("hv02", failure.Message);
        Assert.DoesNotContain(hosts.Calls, c => c.Script.Contains("New-Item"));
    }

    [Fact]
    public async Task AFailureSaysWhatWasLeftBehind()
    {
        var id = Guid.NewGuid();
        var standalone = Standalone(id, notes => notes);
        var hosts = new FakeHosts
        {
            Answer = (host, script, parameters) => script.Contains("Set-VM -Notes")
                ? throw new HostCommandException(host, "The notes are too long.")
                : standalone(host, script, parameters),
        };

        var failure = await Assert.ThrowsAsync<DeployException>(() => new HyperVDeployer(hosts).DeployAsync(Request(VmTarget.OnHost("hv01")), new Updates()));

        Assert.Equal(DeployStep.WriteNotes, failure.Step);
        Assert.Equal(new DeployLeftovers("hv01", @"C:\ClusterStorage\Volume1\VMs\k8s-w-05", id, null), failure.Leftovers);
        Assert.False(failure.Canceled);
    }

    [Fact]
    public async Task TheFolderIsClaimedWithoutOverwriting()
    {
        var hosts = new FakeHosts { Answer = Standalone(Guid.NewGuid(), notes => notes) };
        await Assert.ThrowsAnyAsync<Exception>(() => new HyperVDeployer(hosts) { PollInterval = TimeSpan.Zero, ProvisioningTimeout = TimeSpan.Zero }
            .DeployAsync(Request(VmTarget.OnHost("hv01")), new Updates()));

        var claim = hosts.Calls.Single(c => c.Script.Contains("New-Item"));
        Assert.DoesNotContain("-Force", claim.Script);
        Assert.True(hosts.Calls.IndexOf(claim) < hosts.Calls.FindIndex(c => c.Script.Contains("Copy-Item")));
    }

    [Fact]
    public async Task ADroppedSessionIsOpenedAgainWhileWaiting()
    {
        var id = Guid.NewGuid();
        var reads = 0;
        var standalone = Standalone(id, notes => VmMetadataBlock.Find(notes)!.Finish(ProvisioningStatus.Complete, id.ToString(), DateTimeOffset.UtcNow));
        var hosts = new FakeHosts
        {
            Answer = (host, script, parameters) => script.Contains("$vm.Notes") && ++reads == 1
                ? throw new HostCommandException(host, "The session was closed.", disconnected: true)
                : standalone(host, script, parameters),
        };

        var result = await new HyperVDeployer(hosts) { PollInterval = TimeSpan.Zero }.DeployAsync(Request(VmTarget.OnHost("hv01")), new Updates());

        Assert.Equal(Provisioning.Complete, result.Provisioning);
        Assert.Equal(2, hosts.Opened.Count(h => h == Hv01.Address));
    }

    [Fact]
    public async Task AGuestThatNeverReportsTimesOut()
    {
        var hosts = new FakeHosts { Answer = Standalone(Guid.NewGuid(), notes => notes) };
        var deployer = new HyperVDeployer(hosts, new RacingClock()) { PollInterval = TimeSpan.Zero, ProvisioningTimeout = TimeSpan.FromMinutes(30) };

        var failure = await Assert.ThrowsAsync<DeployException>(() => deployer.DeployAsync(Request(VmTarget.OnHost("hv01")), new Updates()));

        Assert.Equal(DeployStep.WaitForProvisioning, failure.Step);
        Assert.Contains("30 minutes", failure.Message);
    }

    [Fact]
    public async Task StoppingSaysSoAndWhatWasLeft()
    {
        using var stop = new CancellationTokenSource();
        var standalone = Standalone(Guid.NewGuid(), notes => notes);
        var hosts = new FakeHosts
        {
            Answer = (host, script, parameters) =>
            {
                if (script.Contains("Copy-Item"))
                {
                    stop.Cancel();
                }

                return standalone(host, script, parameters);
            },
        };

        var failure = await Assert.ThrowsAsync<DeployException>(() => new HyperVDeployer(hosts).DeployAsync(Request(VmTarget.OnHost("hv01")), new Updates(), stop.Token));

        Assert.True(failure.Canceled);
        Assert.NotNull(failure.Leftovers?.Folder);
    }
}
