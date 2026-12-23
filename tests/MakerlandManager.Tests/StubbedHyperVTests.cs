using System.Management.Automation;
using System.Management.Automation.Runspaces;
using MakerlandManager.Core.Deployment;
using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Vms;

namespace MakerlandManager.Tests;

/// <summary>Runs the scripts that delete VMs for real, in local PowerShell, against stand-ins for the Hyper-V and cluster cmdlets.</summary>
public class StubbedHyperVTests
{
    private const string Id = "11111111-1111-1111-1111-111111111111";
    private const string Folder = @"C:\ClusterStorage\Volume1\VMs\web01";

    private static readonly VmRef Vm = new(Guid.Parse(Id), "web01", HostRef.At("hv01.lab.example"));

    private const string Stubs = """
        $global:log = [System.Collections.Generic.List[string]]::new()
        $global:off = [pscustomobject]@{ Id = '11111111-1111-1111-1111-111111111111'; Name = 'web01'; State = 'Off'; IsClustered = $true; Path = 'C:\ClusterStorage\Volume1\VMs\web01'
            Disks = @('C:\ClusterStorage\Volume1\VMs\web01\osdisk.vhdx', 'C:\ClusterStorage\Volume1\csivolumes\pv.vhdx') }
        $global:others = @()
        $global:parents = @{}
        $global:nodes = @('hv01', 'hv02')
        $global:down = @()
        $global:locked = @()
        $global:hidden = 0
        function global:Get-VM { [CmdletBinding()] param($Id, $Name)
            $all = @($global:off) + $global:others
            if (-not $Id) { return $all }
            if ($global:hidden -gt 0 -and $global:log -contains 'remove role') { $global:hidden--; return }
            $all | Where-Object Id -eq $Id }
        function global:Get-VMHardDiskDrive { param($VM, $VMSnapshot) $(if ($VM) { $VM } else { $VMSnapshot }).Disks | Where-Object { $_ } | ForEach-Object { [pscustomobject]@{ Path = $_ } } }
        function global:Get-VMSnapshot { param($VM) $VM.Checkpoints }
        function global:Get-VHD { param($Path) [pscustomobject]@{ ParentPath = $global:parents[$Path] } }
        function global:Get-Service { [CmdletBinding()] param($Name) [pscustomobject]@{ Status = 'Running' } }
        function global:Get-ClusterNode { $global:nodes | ForEach-Object { [pscustomobject]@{ Name = $_; State = $(if ($global:down -contains $_) { 'Down' } else { 'Up' }) } } }
        function global:Get-ClusterResource { [pscustomobject]@{ ResourceType = 'Virtual Machine'; OwnerGroup = [pscustomobject]@{ Name = 'web01' } } }
        function global:Get-ClusterParameter { param([Parameter(ValueFromPipeline)]$InputObject, $Name) process { [pscustomobject]@{ Value = '11111111-1111-1111-1111-111111111111' } } }
        function global:Stop-ClusterGroup { param($Name) $global:log.Add('stop role') }
        function global:Remove-ClusterGroup { [CmdletBinding()] param($Name, [switch]$RemoveResources, [switch]$Force) $global:log.Add('remove role') }
        function global:Remove-VM { param($VM, [switch]$Force) $global:log.Add("remove vm $($VM.Name)") }
        function global:Test-Path { param($LiteralPath) $true }
        function global:Get-ChildItem { param($LiteralPath, [switch]$Recurse, [switch]$File, [switch]$Force) }
        function global:Start-Sleep { param($Seconds) }
        function global:Split-Path { param([switch]$Leaf, [Parameter(Position = 0)]$Path) $Path.Split('\')[-1] }
        function global:Remove-Item { param($LiteralPath, [switch]$Recurse, [switch]$Force)
            if ($global:locked -contains $LiteralPath) { throw 'It is in use.' }
            $global:log.Add("remove $LiteralPath") }
        """;

    private sealed class LocalHosts : IHostSessions, IDisposable
    {
        private readonly Dictionary<string, Runspace> hosts = [];

        public Runspace this[string host]
        {
            get
            {
                if (!hosts.TryGetValue(host, out var runspace))
                {
                    hosts[host] = runspace = RunspaceFactory.CreateRunspace();
                    runspace.Open();
                    Run(host, Stubs);
                    if (host != "hv01.lab.example")
                    {
                        Run(host, "$global:off = $null");
                    }
                }

                return runspace;
            }
        }

        /// <summary>Called as each script starts, before it runs.</summary>
        public Action<string>? OnInvoke { get; set; }

        public IReadOnlyList<PSObject> Run(string host, string script)
        {
            using var shell = PowerShell.Create(this[host]);
            var output = shell.AddScript(script).Invoke();
            Assert.Empty(shell.Streams.Error);
            return output;
        }

        public string[] Log => Run("hv01.lab.example", "$global:log").Select(l => l.ToString()).ToArray();

        public Task<IHostSession> OpenAsync(string host, CancellationToken cancellationToken = default) => Task.FromResult<IHostSession>(new Session(this, host));

        public void Dispose()
        {
            foreach (var runspace in hosts.Values)
            {
                runspace.Dispose();
            }
        }

        private sealed class Session(LocalHosts hosts, string host) : IHostSession
        {
            public string Host => host;

            public async Task<IReadOnlyList<PSObject>> InvokeAsync(string script, IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken cancellationToken = default)
            {
                using var shell = PowerShell.Create(hosts[host]);
                hosts.OnInvoke?.Invoke(script);
                cancellationToken.ThrowIfCancellationRequested();
                shell.AddScript(script, useLocalScope: true).AddParameters(parameters!.ToDictionary());
                try
                {
                    return (await shell.InvokeAsync()).ToList();
                }
                catch (RuntimeException e)
                {
                    throw new HostCommandException(host, e.Message, e);
                }
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static CancellationToken None => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ADeleteTakesTheRoleTheVmAndOnlyItsOwnDisks()
    {
        using var hosts = new LocalHosts();
        hosts.Run("hv01.lab.example", "$global:hidden = 2");
        var result = await new HyperVVmControl(hosts).DeleteAsync(Vm, true, None);
        Assert.Equal(["stop role", "remove role", "remove vm web01", $@"remove {Folder}\osdisk.vhdx", $"remove {Folder}"], hosts.Log);
        Assert.Equal([$@"{Folder}\osdisk.vhdx"], result.Deleted);
        Assert.Equal([@"C:\ClusterStorage\Volume1\csivolumes\pv.vhdx"], result.Kept);
        Assert.Empty(result.Failed);
    }

    [Fact]
    public async Task DisksAreKeptUnlessAskedFor()
    {
        using var hosts = new LocalHosts();
        var result = await new HyperVVmControl(hosts).DeleteAsync(Vm, false, None);
        Assert.Equal(["stop role", "remove role", "remove vm web01"], hosts.Log);
        Assert.Equal(2, result.Kept.Count);
    }

    [Theory]
    [InlineData("""$global:others = @([pscustomobject]@{ Id = '2'; Disks = @('c:\clusterstorage\volume1\vms\WEB01\osdisk.vhdx') })""")]
    [InlineData("""
        $global:others = @([pscustomobject]@{ Id = '2'; Disks = @('C:\x\child.avhdx') })
        $global:parents = @{ 'C:\x\child.avhdx' = 'C:\x\middle.vhdx'; 'C:\x\middle.vhdx' = 'C:\ClusterStorage\Volume1\VMs\web01\osdisk.vhdx' }
        """)]
    [InlineData("""$global:others = @([pscustomobject]@{ Id = '2'; Disks = @(); Checkpoints = @([pscustomobject]@{ Disks = @('C:\ClusterStorage\Volume1\VMs\web01\osdisk.vhdx') }) })""")]
    public async Task ADiskAnotherNodesVmNeedsStopsTheDeleteBeforeAnythingChanges(string onPeer)
    {
        using var hosts = new LocalHosts();
        hosts.Run("hv02.lab.example", onPeer);
        var e = await Assert.ThrowsAsync<HostCommandException>(() => new HyperVVmControl(hosts).DeleteAsync(Vm, true, None));
        Assert.Contains("Another VM uses", e.Message);
        Assert.Empty(hosts.Log);
    }

    [Fact]
    public async Task ANodeThatIsDownStopsADeleteOfDisks()
    {
        using var hosts = new LocalHosts();
        hosts.Run("hv01.lab.example", "$global:down = @('hv02')");
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => new HyperVVmControl(hosts).DeleteAsync(Vm, true, None));
        Assert.StartsWith("hv02 didn't answer, so other VMs", e.Message);
        Assert.Empty(hosts.Log);
    }

    [Fact]
    public async Task ADiskThatWontDeleteIsReported()
    {
        using var hosts = new LocalHosts();
        hosts.Run("hv01.lab.example", $@"$global:locked = @('{Folder}\osdisk.vhdx')");
        var result = await new HyperVVmControl(hosts).DeleteAsync(Vm, true, None);
        Assert.Empty(result.Deleted);
        Assert.Equal([$@"{Folder}\osdisk.vhdx: It is in use."], result.Failed);
        Assert.DoesNotContain($"remove {Folder}", hosts.Log);
    }

    [Fact]
    public async Task ADeleteCanceledOnceBegunStillFinishes()
    {
        using var hosts = new LocalHosts();
        using var cancel = new CancellationTokenSource();
        hosts.OnInvoke = script =>
        {
            if (script.Contains("Remove-VM"))
            {
                cancel.Cancel();
            }
        };
        await new HyperVVmControl(hosts).DeleteAsync(Vm, true, cancel.Token);
        Assert.Contains($"remove {Folder}", hosts.Log);
    }

    [Theory]
    [InlineData(null, true, null, "cluster service isn't running")]
    [InlineData("lab-cl01", false, null, "isn't on a cluster shared volume")]
    [InlineData("lab-cl01", true, "hv09", "no host named hv09")]
    public async Task AHostThatCantClusterTheVmIsRefusedFirst(string? cluster, bool shared, string? node, string why)
    {
        var hosts = new HyperVDeployerTests.FakeHosts
        {
            Answer = (_, _, _) => [HyperVDeployerTests.Object(("Cluster", cluster), ("Shared", shared), ("Nodes", Array.Empty<string>()), ("Members", new[] { "hv01" }), ("Macs", Array.Empty<string>()), ("Refresher", "0.4.2"))],
        };
        var spec = FirstBootTests.Linux();
        spec.Target = VmTarget.OnCluster("lab-cl01", node is null ? null : NodeAffinity.Of([], [node]));
        var e = await Assert.ThrowsAsync<DeployException>(() => new HyperVDeployer(hosts)
            .DeployAsync(new DeployRequest(spec, new VmSecrets { AdminPassword = "x" }, HostRef.At("hv01"), null), new Progress<StepUpdate>(), None));
        Assert.Contains(why, e.Message);
        Assert.Single(hosts.Calls);
        Assert.False(e.Leftovers!.Any);
    }
}

public class SpecEdgeTests
{
    /// <summary>Runs the real script against stand-ins, since the fakes above only look at its text.</summary>
    [Theory]
    [InlineData("hv01,hv02", "hv02", "possible Virtual Machine Configuration web01=hv01,hv02|possible Virtual Machine web01=hv01,hv02|preferred web01=hv02|online")]
    [InlineData("", "", "online")]
    public async Task TheRoleGetsItsAffinityBeforeAnythingStarts(string required, string preferred, string expected)
    {
        string? script = null;
        var hosts = new HyperVDeployerTests.FakeHosts
        {
            Answer = (_, s, _) =>
            {
                script = s.Contains("Add-ClusterGroup") ? s : script;
                return s.Contains("Get-ClusterNode") ? [HyperVDeployerTests.Object(("Cluster", "lab-cl01"), ("Shared", true), ("Nodes", new[] { "hv01" }), ("Members", new[] { "hv01" }), ("Macs", Array.Empty<string>()), ("Refresher", "0.4.2"))]
                    : s.Contains("New-VM") ? [new PSObject(Guid.NewGuid().ToString())]
                    : s.Contains("Start-ClusterGroup") ? [new PSObject("HV01")]
                    : [];
            },
        };
        var spec = FirstBootTests.Linux();
        spec.Provision = false;
        await new HyperVDeployer(hosts).DeployAsync(new DeployRequest(spec, new VmSecrets(), HostRef.At("hv01"), null), new Progress<StepUpdate>(), TestContext.Current.CancellationToken);

        using var shell = PowerShell.Create();
        shell.AddScript("""
            $global:log = [System.Collections.Generic.List[string]]::new()
            function global:Get-VM { param($Id) [pscustomobject]@{ Path = 'C:\ClusterStorage\Volume1\VMs\web01' } }
            function global:Get-ClusterSharedVolume { [pscustomobject]@{ Id = 'csv'; SharedVolumeInfo = [pscustomobject]@{ FriendlyVolumeName = 'C:\ClusterStorage\Volume1' } } }
            function global:Add-ClusterGroup { param($Name, $GroupType) }
            function global:Remove-ClusterGroup { [CmdletBinding()] param($Name, [switch]$RemoveResources, [switch]$Force) $global:log.Add('removed') }
            function global:Add-ClusterResource { param($Name, $Group, $ResourceType) [pscustomobject]@{ Name = $Name } }
            function global:Set-ClusterParameter { param([Parameter(ValueFromPipeline)]$InputObject, $Multiple, $Name, $Value) process { } }
            function global:Add-ClusterResourceDependency { param($Resource, $Provider) }
            function global:Start-ClusterResource { param($Name) $global:log.Add('online') }
            function global:Set-ClusterOwnerNode { param([Parameter(ValueFromPipeline)]$InputObject, $Group, [System.Collections.Specialized.StringCollection]$Owners)
                process { $global:log.Add($(if ($Group) { "preferred $Group" } else { "possible $($InputObject.Name)" }) + '=' + ($Owners -join ',')) } }
            """, useLocalScope: false).Invoke();
        shell.Commands.Clear();
        static string[] Names(string list) => list.Split(',', StringSplitOptions.RemoveEmptyEntries);
        shell.AddScript(script!).AddParameters(new Dictionary<string, object> { ["Name"] = "web01", ["Id"] = "1", ["Allowed"] = Names(required), ["Preferred"] = Names(preferred) }).Invoke();
        shell.Commands.Clear();
        Assert.Equal(expected, string.Join("|", shell.AddScript("$global:log").Invoke().Select(l => l.ToString())));
    }

    [Fact]
    public async Task AVmForAHostIsNotClusteredEvenOnANode()
    {
        var hosts = new HyperVDeployerTests.FakeHosts
        {
            Answer = (_, script, _) =>
                script.Contains("Get-ClusterNode") ? [HyperVDeployerTests.Object(("Cluster", "lab-cl01"), ("Shared", false), ("Nodes", new[] { "hv01" }), ("Macs", Array.Empty<string>()), ("Refresher", "0.4.2"))]
                : script.Contains("New-VM") ? [new PSObject(Guid.NewGuid().ToString())]
                : script.Contains("Start-VM") ? [new PSObject("HV01")]
                : [],
        };
        var spec = FirstBootTests.Linux();
        (spec.Target, spec.Provision) = (VmTarget.OnHost("hv01"), false);
        var result = await new HyperVDeployer(hosts).DeployAsync(
            new DeployRequest(spec, new VmSecrets(), HostRef.At("hv01.lab.example"), null), new Progress<StepUpdate>(), TestContext.Current.CancellationToken);
        Assert.Null(result.Cluster);
        Assert.DoesNotContain(hosts.Calls, c => c.Script.Contains("Add-ClusterGroup"));
    }

    [Fact]
    public void ATargetIsAClusterOrAHost()
    {
        var spec = SpecFile.Read("target:\n  cluster: lab-cl01\n  affinity:\n    allowed-hosts: [hv01, hv02]\n    preferred-hosts: [hv02]\n");
        Assert.Equal(("lab-cl01", true), (spec.Target.Name, spec.Target.IsCluster));
        Assert.Equal("lab-cl01; only on hv01, hv02; prefers hv02", SpecFile.Read(SpecFile.Write(spec)).Target.ToString());
        Assert.DoesNotContain(Validation.Check(spec), p => p.Section == SpecSection.Basics && p.Field is "Target" or "Affinity");

        static string Problem(VmTarget target) => Validation.Check(new VmSpec { Target = target }).First(p => p.Field is "Target" or "Affinity").Message;
        Assert.Contains("not both", Problem(new() { Cluster = "a", Host = "b" }));
        Assert.Contains("must be", Problem(VmTarget.None));
        Assert.Contains("Only a VM on a cluster", Problem(VmTarget.OnHost("a") with { Affinity = NodeAffinity.Of(["a"], []) }));
        Assert.Contains("hv03 is a preferred host but", Problem(VmTarget.OnCluster("a", NodeAffinity.Of(["hv01"], ["hv03"]))));
    }

    [Theory]
    [InlineData("target: lab-cl01\nclustered: true\n", "cluster: lab-cl01")]
    [InlineData("target:\n  host: hv01\nclustered: false\n", "clustered")]
    public void AnOldSpecSaysWhatIsWrong(string yaml, string says) =>
        Assert.Contains(says, Assert.ThrowsAny<YamlDotNet.Core.YamlException>(() => SpecFile.Read(yaml)).Message);

    [Fact]
    public void TheWindowsScriptIsAscii() =>
        Assert.True(System.Text.Ascii.IsValid(FirstBoot.WindowsUserData(new VmSpec { Os = GuestOs.Windows, Name = "w" }, new VmSecrets { AdminPassword = "x" }, null)));

    [Fact]
    public void ALeftoverSearchDomainDoesNotNameADhcpGuest()
    {
        var spec = FirstBootTests.Linux();
        spec.StaticIPv4 = false;
        Assert.Null(spec.GuestDomain);
    }

    [Fact]
    public void AnEmptyNameIsNotNull() => Assert.Equal(("", ""), (SpecFile.Read("name:").Name, SpecFile.Read("name:").GuestHostname));

    [Fact]
    public void AnAllDigitHostnameStaysText()
    {
        var spec = FirstBootTests.Linux();
        spec.Name = "0123";
        Assert.Contains("\nhostname: '0123'\n", FirstBoot.LinuxUserData(spec, new VmSecrets { AdminPassword = "x" }, null));
    }

    [Fact]
    public void AnEmptyTimeZoneIsThisMachines()
    {
        var spec = new VmSpec { Os = GuestOs.Windows, Name = "w", TimeZone = "" };
        var zone = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(FirstBoot.LocalWindowsTimeZone()));
        Assert.Contains(zone, FirstBoot.WindowsUserData(spec, new VmSecrets { AdminPassword = "x" }, null));
    }
}
