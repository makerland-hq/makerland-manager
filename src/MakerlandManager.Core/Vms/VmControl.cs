using System.Management.Automation;
using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Inventory;

namespace MakerlandManager.Core.Vms;

/// <summary>Which VM, and the host it was last seen on.</summary>
public sealed record VmRef(Guid Id, string Name, HostRef Host);

/// <param name="Kept">Disks that were attached but left alone: every one, or those outside the VM's own folder.</param>
/// <param name="Failed">What couldn't be deleted once the VM was gone, and why; it has to be removed by hand.</param>
public sealed record DeleteResult(IReadOnlyList<string> Deleted, IReadOnlyList<string> Kept, IReadOnlyList<string> Failed);

/// <summary>
/// Changes one existing VM. Each call opens a session of its own, runs its script once, and closes it. A delete or a
/// finish that has begun changing the host runs to its end even if it's canceled; the others stop where they are.
/// </summary>
public interface IVmControl
{
    /// <summary>Starts the VM, through its cluster if it's clustered.</summary>
    Task StartAsync(VmRef vm, CancellationToken cancellationToken = default);

    /// <summary>Asks the guest to shut down and waits until it has.</summary>
    Task ShutDownAsync(VmRef vm, CancellationToken cancellationToken = default);

    /// <summary>Turns the VM off as if its power was cut.</summary>
    Task TurnOffAsync(VmRef vm, CancellationToken cancellationToken = default);

    /// <summary>Asks the guest to restart.</summary>
    Task RestartAsync(VmRef vm, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a VM that is off, and its clustered role. <paramref name="deleteDisks"/> also deletes its disks and its
    /// folder, but never a disk outside that folder, which another VM or a storage driver may own.
    /// </summary>
    Task<DeleteResult> DeleteAsync(VmRef vm, bool deleteDisks, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that provisioning finished, for a guest that couldn't report it, which clears the sensitive values
    /// from the VM's notes.
    /// </summary>
    Task FinishProvisioningAsync(VmRef vm, bool succeeded, CancellationToken cancellationToken = default);
}

public sealed class HyperVVmControl(IHostSessions sessions) : IVmControl
{
    public Task StartAsync(VmRef vm, CancellationToken cancellationToken = default) => RunAsync(vm, Scripts.Start, [], cancellationToken);

    public Task ShutDownAsync(VmRef vm, CancellationToken cancellationToken = default) => RunAsync(vm, Scripts.ShutDown, [], cancellationToken);

    public Task TurnOffAsync(VmRef vm, CancellationToken cancellationToken = default) => RunAsync(vm, Scripts.TurnOff, [], cancellationToken);

    public Task RestartAsync(VmRef vm, CancellationToken cancellationToken = default) => RunAsync(vm, Scripts.Restart, [], cancellationToken);

    public async Task<DeleteResult> DeleteAsync(VmRef vm, bool deleteDisks, CancellationToken cancellationToken = default)
    {
        var others = deleteDisks ? await OthersDisksAsync(vm, cancellationToken) : [];
        var result = (await RunAsync(vm, Scripts.Delete, new() { ["DeleteDisks"] = deleteDisks, ["Others"] = others }, cancellationToken, toTheEnd: true)).Single();
        return new DeleteResult(Strings(result, "Deleted"), Strings(result, "Kept"), Strings(result, "Failed"));
    }

    public Task FinishProvisioningAsync(VmRef vm, bool succeeded, CancellationToken cancellationToken = default) =>
        RunAsync(vm, Scripts.Finish, new() { ["Result"] = succeeded ? "complete" : "failed" }, cancellationToken, toTheEnd: true);

    /// <summary>
    /// Every disk the other VMs use, on the VM's host and on each node of its cluster, with the parents of differencing
    /// disks. A node can't ask its peers over an SSH certificate login, so each is asked directly.
    /// </summary>
    private async Task<string[]> OthersDisksAsync(VmRef vm, CancellationToken cancellationToken)
    {
        await sessions.CheckSignInAsync(cancellationToken);
        var disks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var asked = new HashSet<HostRef>();
        var hosts = new Queue<HostRef>([vm.Host]);
        while (hosts.TryDequeue(out var host))
        {
            if (!asked.Add(host))
            {
                continue;
            }

            await using var session = await sessions.OpenAsync(host.Address, cancellationToken);
            var found = (await session.InvokeClusterAsync(Scripts.DisksInUse, new Dictionary<string, object?> { ["Id"] = vm.Id.ToString() }, cancellationToken)).Single();
            disks.UnionWith(Strings(found, "Disks"));
            if (Strings(found, "Down") is { Count: > 0 } down)
            {
                throw new InvalidOperationException(
                    $"{string.Join(", ", down)} didn't answer, so other VMs couldn't be checked for use of these disks. Try again later, or delete the VM without its disks.");
            }

            foreach (var node in Strings(found, "Nodes"))
            {
                hosts.Enqueue(vm.Host.Peer(node));
            }
        }

        return [.. disks];
    }

    /// <param name="toTheEnd">Not to stop the script halfway: it changes the host in more than one step.</param>
    private async Task<IReadOnlyList<PSObject>> RunAsync(
        VmRef vm, string script, Dictionary<string, object?> parameters, CancellationToken cancellationToken, bool toTheEnd = false)
    {
        await sessions.CheckSignInAsync(cancellationToken);
        await using var session = await sessions.OpenAsync(vm.Host.Address, cancellationToken);
        parameters["Id"] = vm.Id.ToString();
        parameters["Name"] = vm.Name;
        cancellationToken.ThrowIfCancellationRequested();
        return await session.InvokeClusterAsync(Scripts.Common(script, parameters.Keys), parameters, toTheEnd ? CancellationToken.None : cancellationToken);
    }

    private static IReadOnlyList<string> Strings(PSObject result, string property) => HostValues.Strings(result.Properties[property]?.Value).ToList();

    private static class Scripts
    {
        /// <summary>Finds <c>$vm</c> and, if it's clustered, <c>$group</c>, by ID: names can repeat and change.</summary>
        public static string Common(string script, IEnumerable<string> parameters) => $$"""
            param({{string.Join(", ", parameters.Select(p => "$" + p))}})
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            $vm = Get-VM -Id $Id -ErrorAction SilentlyContinue
            if (-not $vm) { throw "$Name isn't on $env:COMPUTERNAME any more. Refresh to see where it is." }
            if ($vm.Name -ne $Name) { throw "The VM is named $($vm.Name) now, not $Name. Refresh, then try again." }
            $group = $null
            if ($vm.IsClustered) {
                $group = Get-ClusterResource | Where-Object { $_.ResourceType -eq 'Virtual Machine' -and ($_ | Get-ClusterParameter -Name VmID).Value -eq $Id } | ForEach-Object OwnerGroup
                if (@($group).Count -ne 1) { throw "Couldn't find the clustered role of $Name." }
            }

            """ + script;

        public const string Start = """
            if ($vm.State -eq 'Paused') { Resume-VM -VM $vm }
            elseif ($group) { Start-ClusterGroup -Name $group.Name -ChooseBestNode | Out-Null }
            else { Start-VM -VM $vm }
            """;

        // Stop-ClusterGroup would save a clustered VM's state rather than shut it down.
        public const string ShutDown = """
            if ($vm.State -ne 'Running') { throw "$Name isn't running." }
            Stop-VM -VM $vm -Force
            """;

        public const string TurnOff = """
            if ($vm.State -ne 'Off') { Stop-VM -VM $vm -TurnOff -Force }
            """;

        // Without -Type, Restart-VM resets the VM instead of asking the guest.
        public const string Restart = """
            if ($vm.State -ne 'Running') { throw "$Name isn't running." }
            Restart-VM -VM $vm -Type Reboot -Force
            """;

        public const string DisksInUse = """
            param([string]$Id)
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            $used = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            $vms = @(Get-VM | Where-Object Id -ne $Id)
            $drives = @(foreach ($vm in $vms) {
                Get-VMHardDiskDrive -VM $vm
                foreach ($checkpoint in Get-VMSnapshot -VM $vm) { Get-VMHardDiskDrive -VMSnapshot $checkpoint }
            })
            foreach ($path in $drives | ForEach-Object { [string]$_.Path } | Where-Object { $_ }) {
                while ($path -and $used.Add($path) -and $path -match '\.a?vhdx?$' -and (Test-Path -LiteralPath $path)) {
                    $path = [string](Get-VHD -Path $path).ParentPath
                }
            }
            $nodes = @(if ((Get-Service ClusSvc -ErrorAction SilentlyContinue).Status -eq 'Running') { Get-ClusterNode })
            [pscustomobject]@{
                Disks = @($used)
                Nodes = @($nodes | Where-Object { $_.State -ne 'Down' } | ForEach-Object { [string]$_.Name })
                Down = @($nodes | Where-Object { $_.State -eq 'Down' } | ForEach-Object { [string]$_.Name })
            }
            """;

        public const string Delete = """
            if ($vm.State -ne 'Off') { throw "$Name is $("$($vm.State)".ToLower()). Shut it down or turn it off first." }
            $attached = @(Get-VMHardDiskDrive -VM $vm | ForEach-Object { [string]$_.Path } | Where-Object { $_ })
            $folder = [string]$vm.Path
            $own = @()
            if ($DeleteDisks) {
                if (Get-VMSnapshot -VM $vm) { throw "$Name has checkpoints. Delete them first, so its disks are merged." }
                if ((Split-Path -Leaf $folder) -ne $Name) { throw "$Name is in $folder, which isn't a folder of its own, so its disks can't be deleted safely. Delete the VM without its disks." }
                $own = @($attached | Where-Object { $_.StartsWith($folder.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) })
                $shared = @($own | Where-Object { $Others -contains $_ })
                if ($shared) { throw "Another VM uses $($shared -join ', ')." }
            }
            if ($group) {
                Stop-ClusterGroup -Name $group.Name | Out-Null
                Remove-ClusterGroup -Name $group.Name -RemoveResources -Force
                $vm = $null
                for ($try = 0; -not $vm -and $try -lt 15; $try++) {
                    if ($try) { Start-Sleep -Seconds 1 }
                    $vm = Get-VM -Id $Id -ErrorAction SilentlyContinue
                }
                if (-not $vm) { throw "The clustered role of $Name was removed, but $env:COMPUTERNAME no longer lists the VM. Its files are still in $folder." }
            }
            Remove-VM -VM $vm -Force
            $failed = @()
            $deleted = @(foreach ($disk in $own) {
                try { Remove-Item -LiteralPath $disk -Force; $disk } catch { $failed += "${disk}: $($_.Exception.Message)" }
            })
            if ($DeleteDisks -and -not $failed) {
                try {
                    if ((Test-Path -LiteralPath $folder) -and -not (Get-ChildItem -LiteralPath $folder -Recurse -File -Force)) {
                        Remove-Item -LiteralPath $folder -Recurse -Force
                    }
                } catch { $failed += "${folder}: $($_.Exception.Message)" }
            }
            [pscustomobject]@{ Deleted = $deleted; Kept = @($attached | Where-Object { $own -notcontains $_ }); Failed = $failed }
            """;

        public const string Finish = """
            $refresher = "$env:ProgramFiles\Proof\proof-refresher.exe"
            if (-not (Test-Path -LiteralPath $refresher)) { throw "$env:COMPUTERNAME has no Proof refresher." }
            $ErrorActionPreference = 'Continue'
            $said = & $refresher metadata finish --vm $Id --result $Result 2>&1 | ForEach-Object { "$_" }
            if ($LASTEXITCODE -ne 0) { throw ($said -join ' ') }
            """;
    }
}
