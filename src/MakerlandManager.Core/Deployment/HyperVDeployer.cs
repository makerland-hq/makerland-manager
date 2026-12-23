using System.Diagnostics;
using System.Management.Automation;
using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Inventory;
using Proof.Notes;

namespace MakerlandManager.Core.Deployment;

/// <summary>
/// Makes a VM on a Hyper-V host over PowerShell remoting. Each deployment
/// opens sessions of its own and closes them when it ends; no step is ever run twice.
/// </summary>
public sealed class HyperVDeployer(IHostSessions sessions, TimeProvider? time = null) : IDeployer
{
    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly IHostSessions sessions = sessions;

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long the guest gets to report before the deployment gives up on it; the VM is left running.</summary>
    public TimeSpan ProvisioningTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>How long Hyper-V gets to learn a DHCP address once the guest has reported; without it, the result has none.</summary>
    public TimeSpan AddressTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public async Task<DeployResult> DeployAsync(DeployRequest request, IProgress<StepUpdate> progress, CancellationToken cancellationToken = default)
    {
        await using var run = new Run(this, request, progress, cancellationToken);
        return await run.DeployAsync();
    }

    public async Task<string> CheckAsync(DeployRequest request, CancellationToken cancellationToken = default)
    {
        await using var run = new Run(this, request, new Progress<StepUpdate>(), cancellationToken);
        return await run.Step(DeployStep.CheckTarget, async () =>
        {
            var check = await run.CheckTargetAsync();
            return (check.Detail, check.Detail);
        });
    }

    private sealed record TargetCheck(string? Cluster, IReadOnlyList<HostRef> Nodes, string Mac, string Notes, string Detail);

    /// <summary>One deployment: its sessions, the step it's on, and what it has made so far.</summary>
    private sealed class Run(HyperVDeployer deployer, DeployRequest request, IProgress<StepUpdate> progress, CancellationToken cancellationToken) : IAsyncDisposable
    {
        private readonly Dictionary<string, IHostSession> opened = new(StringComparer.OrdinalIgnoreCase);
        private readonly VmSpec spec = request.Spec;
        private string? folder;
        private Guid? vmId;
        private string? role;

        private DeployLeftovers Leftovers => new(request.Host.Name, folder, vmId, role);

        public async Task<DeployResult> DeployAsync()
        {
            var check = await Step(DeployStep.CheckTarget, async () =>
            {
                var found = await CheckTargetAsync();
                return (found, found.Detail);
            });

            var disk = DeployPlan.OsDiskPath(spec);
            await Step(DeployStep.PrepareDisk, async () =>
            {
                var path = DeployPlan.VmFolder(spec);
                await MakeAsync(request.Host, Scripts.ClaimFolder, new() { ["Folder"] = path });
                folder = path;
                progress.Report(new StepUpdate(DeployStep.PrepareDisk, StepState.Running, $"Copying {spec.Image} → {disk}"));
                await InvokeAsync(request.Host, Scripts.CopyImage, new() { ["Source"] = DeployPlan.ImagePath(spec), ["Destination"] = disk });
                return (0, $"Copy {spec.Image} → {disk}");
            });

            var id = await Step(DeployStep.ConfigureHardware, async () =>
            {
                var made = Guid.Parse((await MakeAsync(request.Host, Scripts.NewVm, new()
                {
                    ["Name"] = spec.Name,
                    ["VmHome"] = spec.VmHome,
                    ["MemoryBytes"] = (long)spec.MemoryGb << 30,
                    ["Switch"] = spec.VirtualSwitch,
                })).Single().BaseObject.ToString()!);
                vmId = made;
                cancellationToken.ThrowIfCancellationRequested();
                await InvokeAsync(request.Host, Scripts.ConfigureHardware, new()
                {
                    ["Id"] = made.ToString(),
                    ["Disk"] = disk,
                    ["ProcessorCount"] = spec.ProcessorCount,
                    ["MemoryBytes"] = (long)spec.MemoryGb << 30,
                    ["Mac"] = check.Mac,
                    ["VlanId"] = spec.VlanId ?? 0,
                    ["SecureBoot"] = spec.SecureBoot,
                    ["SecureBootTemplate"] = spec.SecureBootTemplate,
                });
                return (made, DeployPlan.HardwareSummary(spec));
            });

            if (DeployPlan.NeedsProof(spec))
            {
                await Step(DeployStep.WriteNotes, async () =>
                {
                    await InvokeAsync(request.Host, Scripts.WriteNotes, new() { ["Id"] = id.ToString(), ["Notes"] = check.Notes });
                    var written = new[]
                    {
                        spec.Identity ? "identity" : null,
                        spec.Provision ? "meta-data" : null,
                        spec.Provision && spec.StaticIPv4 ? "network-data" : null,
                        spec.Provision ? "user-data (sensitive)" : null,
                    }.OfType<string>();
                    return (0, string.Join(", ", written));
                });
            }

            var clustered = spec.Target.IsCluster;
            if (clustered)
            {
                await Step(DeployStep.AddToCluster, async () =>
                {
                    await MakeAsync(request.Host, Scripts.AddToCluster, cluster: true, parameters: new()
                    {
                        ["Name"] = spec.Name,
                        ["Id"] = vmId.ToString(),
                        ["Allowed"] = ShortNames(spec.Target.AllowedHosts),
                        ["Preferred"] = ShortNames(spec.Target.PreferredHosts),
                    });
                    role = spec.Name;
                    cancellationToken.ThrowIfCancellationRequested();
                    return (0, $"Clustered role {spec.Name} on {spec.Target}");
                });
            }

            var owner = await Step(DeployStep.StartVm, async () =>
            {
                var node = (await InvokeAsync(request.Host, clustered ? Scripts.StartClustered : Scripts.Start, cluster: clustered, parameters: new()
                {
                    ["Name"] = spec.Name,
                    ["Id"] = id.ToString(),
                })).Single().BaseObject.ToString()!;
                return (request.Host.Peer(node), $"Started on {HostRef.ShortName(node)}");
            });

            var (outcome, address) = spec.Provision ? await WaitForProvisioningAsync(id, clustered ? check.Nodes : [request.Host], owner)
                : (spec.Identity ? Provisioning.IdentityOnly : Provisioning.None, null);
            return new DeployResult(spec.Name, id, owner.Name, check.Mac, outcome, clustered ? check.Cluster : null, address);
        }

        private static string[] ShortNames(IReadOnlyList<string> nodes) => nodes.Select(HostRef.ShortName).ToArray();

        public async Task<TargetCheck> CheckTargetAsync()
        {
            await deployer.sessions.CheckSignInAsync(cancellationToken);
            var check = (await InvokeAsync(request.Host, Scripts.CheckTarget, cluster: true, parameters: new()
            {
                ["Name"] = spec.Name,
                ["Image"] = DeployPlan.ImagePath(spec),
                ["VmFolder"] = DeployPlan.VmFolder(spec),
                ["Switch"] = spec.VirtualSwitch,
            })).Single();

            if (DeployPlan.NeedsProof(spec))
            {
                if (check.Properties["Refresher"]?.Value?.ToString() is not { Length: > 0 } refresher)
                {
                    throw new InvalidOperationException($"First-boot setup and identity need Proof, which isn't installed on {request.Host.Name}. Install it, or turn both off.");
                }

                if (!DeployPlan.RefresherIsNewEnough(refresher))
                {
                    throw new InvalidOperationException($"First-boot setup and identity need Proof 0.4 or later, but {request.Host.Name} has {refresher}.");
                }
            }

            var cluster = check.Properties["Cluster"].Value as string;
            if (spec.Target.IsCluster)
            {
                if (cluster is null)
                {
                    throw new InvalidOperationException($"The cluster service isn't running on {request.Host.Name}, so the VM couldn't join {spec.Target.Name}.");
                }

                if (check.Properties["Shared"]?.Value is false)
                {
                    throw new InvalidOperationException($"{DeployPlan.VmFolder(spec)} isn't on a cluster shared volume. A VM on a cluster needs one, so choose another VM home.");
                }

                var members = HostValues.Strings(check.Properties["Members"]?.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (ShortNames([.. spec.Target.AllowedHosts, .. spec.Target.PreferredHosts]).Where(n => !members.Contains(n)).Distinct().ToList() is { Count: > 0 } strangers)
                {
                    throw new InvalidOperationException($"{cluster} has no host named {string.Join(" or ", strangers)}. Check the allowed and preferred hosts.");
                }
            }

            var nodes = HostValues.Strings(check.Properties["Nodes"].Value).Select(request.Host.Peer).ToList();
            var macs = HostValues.Strings(check.Properties["Macs"].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // A node can't reach its peers' Hyper-V over an SSH certificate login, so each is asked directly.
            foreach (var peer in nodes.Where(n => n != request.Host))
            {
                var found = (await InvokeAsync(peer, Scripts.CheckPeer, new() { ["Name"] = spec.Name })).Single();
                if (found.Properties["Exists"].Value is true)
                {
                    throw new InvalidOperationException($"A VM named {spec.Name} already exists on {peer.Name}.");
                }

                macs.UnionWith(HostValues.Strings(found.Properties["Macs"].Value));
            }

            string mac;
            if (spec.MacAddress is { Length: > 0 } wanted)
            {
                mac = MacAddress.Normalize(wanted) ?? throw new InvalidOperationException("The MAC address isn't valid.");
                if (macs.Contains(mac))
                {
                    throw new InvalidOperationException($"MAC {MacAddress.Dashed(mac)} is already in use.");
                }
            }
            else
            {
                mac = MacAddress.NewLocal(macs);
            }

            var notes = FirstBoot.Notes(spec, request.Secrets, mac, request.InitScript);
            return new TargetCheck(cluster, nodes.Count == 0 ? [request.Host] : nodes, mac, notes,
                $"{(spec.Target.IsCluster ? cluster : request.Host.Name)} is ready · MAC address {MacAddress.Dashed(mac)} is available");
        }

        /// <summary>
        /// Polls the VM's notes until the guest reports, wherever the VM runs: on <paramref name="owner"/> first, then
        /// any of <paramref name="nodes"/>, so a node that reboots or a session that drops costs a poll, not the wait.
        /// </summary>
        private async Task<(Provisioning Outcome, string? IPv4)> WaitForProvisioningAsync(Guid id, IReadOnlyList<HostRef> nodes, HostRef owner)
        {
            var started = deployer.time.GetTimestamp();
            TimeSpan Waited() => deployer.time.GetElapsedTime(started);
            progress.Report(new StepUpdate(DeployStep.WaitForProvisioning, StepState.Running, "Waiting for the VM"));
            progress.Report(new StepUpdate(DeployStep.ProvisioningFinished, StepState.Pending, ""));
            return await Step(DeployStep.WaitForProvisioning, async () =>
            {
                while (true)
                {
                    if (Waited() > deployer.ProvisioningTimeout)
                    {
                        throw new DeployException(DeployStep.WaitForProvisioning,
                            $"The VM hasn't reported a result after {(int)deployer.ProvisioningTimeout.TotalMinutes} minutes and is still running. When you know the result, choose Finish Provisioning in the app or run mm vm finish.");
                    }

                    await Task.Delay(deployer.PollInterval, deployer.time, cancellationToken);
                    PSObject state;
                    try
                    {
                        (owner, state) = await ReadNotesAsync(id, nodes, owner);
                    }
                    catch (HostCommandException e)
                    {
                        progress.Report(new StepUpdate(DeployStep.WaitForProvisioning, StepState.Running, $"Waiting for the VM · {e.Host} didn't answer, retrying", Waited()));
                        continue;
                    }

                    var block = VmMetadataBlock.Find(state.Properties["Notes"].Value as string);
                    switch (block?.Provisioning)
                    {
                        case ProvisioningStatus.Complete:
                            progress.Report(new StepUpdate(DeployStep.WaitForProvisioning, StepState.Done, "The VM reported a result", Waited()));
                            var address = await Step(DeployStep.ProvisioningFinished, async () =>
                            {
                                var found = spec.StaticIPv4 ? null : await WaitForAddressAsync(id, nodes, owner, state);
                                var detail = block.SensitiveCount == 0 ? "Setup is complete and its secrets were removed" : "Setup is complete";
                                return (found, found is null ? detail : $"{detail} · {found}");
                            });
                            return ((Provisioning.Complete, address), "");
                        case ProvisioningStatus.Failed:
                            progress.Report(new StepUpdate(DeployStep.WaitForProvisioning, StepState.Done, "The VM reported a result", Waited()));
                            throw new DeployException(DeployStep.ProvisioningFinished, "The VM reported that setup failed. Check the log on the VM: /var/log/cloud-init-output.log on Linux, or C:\\Windows\\Temp\\mm-provision.log on Windows.");
                        case null:
                            throw new DeployException(DeployStep.WaitForProvisioning, "The setup information in the VM's notes is missing or damaged.");
                    }

                    progress.Report(new StepUpdate(DeployStep.WaitForProvisioning, StepState.Running, $"Waiting for the VM · {state.Properties["State"].Value}", Waited()));
                }
            }, reportDone: false);
        }

        /// <summary>The address DHCP gave the VM, which Hyper-V may learn only after the guest has reported.</summary>
        private async Task<string?> WaitForAddressAsync(Guid id, IReadOnlyList<HostRef> nodes, HostRef owner, PSObject state)
        {
            var started = deployer.time.GetTimestamp();
            while (true)
            {
                if (GuestAddress.Pick((state.Properties["Ips"]?.Value as string ?? "").Split(',')) is { } address)
                {
                    return address;
                }

                if (deployer.time.GetElapsedTime(started) >= deployer.AddressTimeout)
                {
                    return null;
                }

                await Task.Delay(deployer.PollInterval, deployer.time, cancellationToken);
                try
                {
                    (owner, state) = await ReadNotesAsync(id, nodes, owner);
                }
                catch (HostCommandException)
                {
                    // The VM is made and set up, so a host that doesn't answer now costs only the address.
                }
            }
        }

        /// <summary>The VM's notes, state and addresses, read from the node it runs on, which may have changed.</summary>
        private async Task<(HostRef Owner, PSObject State)> ReadNotesAsync(Guid id, IReadOnlyList<HostRef> nodes, HostRef owner)
        {
            HostCommandException? last = null;
            foreach (var node in nodes.Prepend(owner).Distinct())
            {
                try
                {
                    var state = (await InvokeAsync(node, Scripts.ReadNotes, new() { ["Id"] = id.ToString() })).SingleOrDefault();
                    if (state is not null)
                    {
                        return (node, state);
                    }
                }
                catch (HostCommandException e)
                {
                    if (e.Disconnected)
                    {
                        await DropAsync(node);
                    }

                    last = e;
                }
            }

            throw last ?? new HostCommandException(owner.Name, $"No node of the cluster holds VM {id}.");
        }

        /// <summary>
        /// Runs one step, reporting it. Whatever goes wrong comes out as a <see cref="DeployException"/> for the step,
        /// carrying what the deployment has made so far.
        /// </summary>
        public async Task<T> Step<T>(DeployStep step, Func<Task<(T Result, string Detail)>> body, bool reportDone = true)
        {
            progress.Report(new StepUpdate(step, StepState.Running, ""));
            var started = Stopwatch.GetTimestamp();
            try
            {
                var (result, detail) = await body();
                if (reportDone)
                {
                    progress.Report(new StepUpdate(step, StepState.Done, detail, Stopwatch.GetElapsedTime(started)));
                }

                return result;
            }
            catch (DeployException e)
            {
                throw e.Leftovers is null ? new DeployException(e.Step, e.Message, e.InnerException) { Leftovers = Leftovers, Canceled = e.Canceled } : e;
            }
            catch (OperationCanceledException e) when (cancellationToken.IsCancellationRequested)
            {
                throw new DeployException(step, "Stopped.", e) { Leftovers = Leftovers, Canceled = true };
            }
            catch (Exception e)
            {
                throw new DeployException(step, e.Message, e) { Leftovers = Leftovers };
            }
        }

        private async Task<IReadOnlyList<PSObject>> InvokeAsync(HostRef host, string script, Dictionary<string, object?> parameters, bool cluster = false)
        {
            if (!opened.TryGetValue(host.Address, out var session))
            {
                session = await deployer.sessions.OpenAsync(host.Address, cancellationToken);
                opened[host.Address] = session;
            }

            return await (cluster ? session.InvokeClusterAsync(script, parameters, cancellationToken) : session.InvokeAsync(script, parameters, cancellationToken));
        }

        /// <summary>
        /// Runs a script that makes something, to the end even if the deployment is stopped meanwhile, so what it
        /// made is known and reported; the stop takes effect as soon as it returns.
        /// </summary>
        private async Task<IReadOnlyList<PSObject>> MakeAsync(HostRef host, string script, Dictionary<string, object?> parameters, bool cluster = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!opened.TryGetValue(host.Address, out var session))
            {
                session = await deployer.sessions.OpenAsync(host.Address, cancellationToken);
                opened[host.Address] = session;
            }

            return await (cluster ? session.InvokeClusterAsync(script, parameters, CancellationToken.None) : session.InvokeAsync(script, parameters, CancellationToken.None));
        }

        private async Task DropAsync(HostRef host)
        {
            if (opened.Remove(host.Address, out var session))
            {
                await session.DisposeAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var session in opened.Values)
            {
                await session.DisposeAsync();
            }

            opened.Clear();
        }
    }

    private static class Scripts
    {
        public const string CheckTarget = """
            param([string]$Name, [string]$Image, [string]$VmFolder, [string]$Switch)
            $ErrorActionPreference = 'Stop'
            if (Get-VM -Name $Name -ErrorAction SilentlyContinue) { throw "A VM named $Name already exists on $env:COMPUTERNAME." }
            $cluster = $null
            $nodes = @()
            $members = @()
            if ((Get-Service ClusSvc -ErrorAction SilentlyContinue).Status -eq 'Running') {
                $cluster = (Get-Cluster).Name
                if (Get-ClusterGroup -Name $Name -ErrorAction SilentlyContinue) { throw "Cluster $cluster already has a role named $Name." }
                $all = @(Get-ClusterNode)
                $members = @($all | ForEach-Object { [string]$_.Name })
                $nodes = @($all | Where-Object State -eq 'Up' | ForEach-Object { [string]$_.Name })
            }
            if (-not (Test-Path -LiteralPath $Image -PathType Leaf)) { throw "There's no image at $Image." }
            $volume = $(if ($VmFolder -match '^[A-Za-z]:') { Get-Volume -DriveLetter $VmFolder[0] -ErrorAction SilentlyContinue })
            $shared = $false
            foreach ($csv in $(if ($cluster) { Get-ClusterSharedVolume })) {
                $root = $csv.SharedVolumeInfo.FriendlyVolumeName
                if ($VmFolder.StartsWith("$root\", [StringComparison]::OrdinalIgnoreCase)) {
                    $shared = $true
                    $volume = Get-Volume -FilePath $root
                }
            }
            $size = (Get-Item -LiteralPath $Image).Length
            if ($volume -and $volume.SizeRemaining -lt $size + 10GB) { throw "$VmFolder is on a volume with $([math]::Round($volume.SizeRemaining / 1GB)) GB free, too little for this image." }
            if (Test-Path -LiteralPath $VmFolder) { throw "$VmFolder already exists." }
            if (-not (Get-VMSwitch -Name $Switch -ErrorAction SilentlyContinue)) { throw "$env:COMPUTERNAME has no virtual switch named $Switch." }
            $refresher = Get-Item "$env:ProgramFiles\Proof\proof-refresher.exe" -ErrorAction SilentlyContinue
            [pscustomobject]@{
                Refresher = $(if ($refresher) { if ($refresher.VersionInfo.ProductVersion) { $refresher.VersionInfo.ProductVersion } else { 'unknown' } })
                Cluster = $cluster
                Shared = $shared
                Nodes = $nodes
                Members = $members
                Macs = @(Get-VM | Get-VMNetworkAdapter | ForEach-Object { [string]$_.MacAddress })
            }
            """;

        public const string CheckPeer = """
            param([string]$Name)
            $ErrorActionPreference = 'Stop'
            [pscustomobject]@{
                Exists = [bool](Get-VM -Name $Name -ErrorAction SilentlyContinue)
                Macs = @(Get-VM | Get-VMNetworkAdapter | ForEach-Object { [string]$_.MacAddress })
            }
            """;

        // Without -Force, so making the folder claims the name: a second deployment of it stops here.
        public const string ClaimFolder = """
            param([string]$Folder)
            $ErrorActionPreference = 'Stop'
            New-Item -ItemType Directory -Path $Folder | Out-Null
            """;

        public const string CopyImage = """
            param([string]$Source, [string]$Destination)
            $ErrorActionPreference = 'Stop'
            Copy-Item -LiteralPath $Source -Destination $Destination
            """;

        public const string NewVm = """
            param([string]$Name, [string]$VmHome, [long]$MemoryBytes, [string]$Switch)
            $ErrorActionPreference = 'Stop'
            (New-VM -Name $Name -Generation 2 -MemoryStartupBytes $MemoryBytes -NoVHD -Path $VmHome -SwitchName $Switch).Id.ToString()
            """;

        // Static memory and a static MAC, both set before the first start: the MAC names the adapter in network-data.
        public const string ConfigureHardware = """
            param([string]$Id, [string]$Disk, [int]$ProcessorCount, [long]$MemoryBytes, [string]$Mac, [int]$VlanId,
                  [bool]$SecureBoot, [string]$SecureBootTemplate)
            $ErrorActionPreference = 'Stop'
            $vm = Get-VM -Id $Id
            Set-VMProcessor -VM $vm -Count $ProcessorCount
            Set-VMMemory -VM $vm -DynamicMemoryEnabled $false -StartupBytes $MemoryBytes
            Get-VMNetworkAdapter -VM $vm | Set-VMNetworkAdapter -StaticMacAddress $Mac
            if ($VlanId -gt 0) { Get-VMNetworkAdapter -VM $vm | Set-VMNetworkAdapterVlan -Access -VlanId $VlanId }
            $drive = Add-VMHardDiskDrive -VM $vm -Path $Disk -Passthru
            if ($SecureBoot) { Set-VMFirmware -VM $vm -EnableSecureBoot On -SecureBootTemplate $SecureBootTemplate }
            else { Set-VMFirmware -VM $vm -EnableSecureBoot Off }
            Set-VMFirmware -VM $vm -BootOrder $drive
            """;

        public const string WriteNotes = """
            param([string]$Id, [string]$Notes)
            $ErrorActionPreference = 'Stop'
            Get-VM -Id $Id | Set-VM -Notes $Notes
            """;

        // Add-ClusterVirtualMachineRole reaches the other nodes as the caller, which an SSH logon has no credentials
        // for, so the role is built from its resources through the cluster service instead, as that cmdlet builds it.
        public const string AddToCluster = """
            param([string]$Name, [string]$Id, [string[]]$Allowed, [string[]]$Preferred)
            $ErrorActionPreference = 'Stop'
            $vm = Get-VM -Id $Id
            $csv = @(Get-ClusterSharedVolume | Where-Object { $vm.Path.StartsWith($_.SharedVolumeInfo.FriendlyVolumeName + '\', [StringComparison]::OrdinalIgnoreCase) })
            if ($csv.Count -ne 1) { throw "$($vm.Path) isn't on a cluster shared volume." }
            Add-ClusterGroup -Name $Name -GroupType VirtualMachine | Out-Null
            try {
                $config = Add-ClusterResource -Name "Virtual Machine Configuration $Name" -Group $Name -ResourceType 'Virtual Machine Configuration'
                $config | Set-ClusterParameter -Multiple @{ VmID = $Id; VmStoreRootPath = $vm.Path; DependsOnSharedVolumes = [string[]]@($csv[0].Id) }
                $machine = Add-ClusterResource -Name "Virtual Machine $Name" -Group $Name -ResourceType 'Virtual Machine'
                $machine | Set-ClusterParameter -Name VmID -Value $Id
                Add-ClusterResourceDependency -Resource $machine.Name -Provider $config.Name | Out-Null
                if ($Allowed) { $config, $machine | Set-ClusterOwnerNode -Owners $Allowed }
                if ($Preferred) { Set-ClusterOwnerNode -Group $Name -Owners $Preferred }
                Start-ClusterResource -Name $config.Name | Out-Null
            } catch {
                Remove-ClusterGroup -Name $Name -RemoveResources -Force -ErrorAction SilentlyContinue
                throw
            }
            """;

        // Without -ChooseBestNode the VM starts on the node it was made on.
        public const string StartClustered = """
            param([string]$Name, [string]$Id)
            $ErrorActionPreference = 'Stop'
            Start-ClusterGroup -Name $Name -ChooseBestNode | Out-Null
            [string](Get-ClusterGroup -Name $Name).OwnerNode.Name
            """;

        public const string Start = """
            param([string]$Name, [string]$Id)
            $ErrorActionPreference = 'Stop'
            Get-VM -Id $Id | Start-VM
            $env:COMPUTERNAME
            """;

        public const string ReadNotes = """
            param([string]$Id)
            $ErrorActionPreference = 'Stop'
            $vm = Get-VM -Id $Id -ErrorAction SilentlyContinue
            if ($vm) { [pscustomobject]@{ Notes = $vm.Notes; State = [string]$vm.State; Ips = $vm.NetworkAdapters.IPAddresses -join ',' } }
            """;
    }
}
