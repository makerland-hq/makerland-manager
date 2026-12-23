using MakerlandManager.App.ViewModels;
using MakerlandManager.Core.Deployment;
using MakerlandManager.Core.Inventory;

namespace MakerlandManager.Tests.Fixtures;

/// <summary>Walks the deploy steps against the sample inventory.</summary>
public sealed class SimulatedDeployer(SampleInventory inventory, TimeProvider? time = null) : IDeployer
{
    private readonly TimeProvider time = time ?? TimeProvider.System;

    /// <summary>Multiplies every simulated delay; zero runs the steps at once.</summary>
    public double Pace { get; init; } = 1;

    public Task<string> CheckAsync(DeployRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult($"{request.Host} reachable");

    public async Task<DeployResult> DeployAsync(DeployRequest request, IProgress<StepUpdate> progress, CancellationToken cancellationToken = default)
    {
        var spec = request.Spec;
        var mac = spec.MacAddress is { Length: > 0 } wanted ? MacAddress.Normalize(wanted)! : MacAddress.NewLocal(new HashSet<string>());
        var notes = FirstBoot.Notes(spec, request.Secrets, mac, request.InitScript);
        var clustered = spec.Target.IsCluster;
        var id = Guid.NewGuid();

        async Task Run(DeployStep step, double seconds, string detail)
        {
            progress.Report(new StepUpdate(step, StepState.Running, ""));
            await Task.Delay(TimeSpan.FromSeconds(seconds * Pace), time, cancellationToken);
            progress.Report(new StepUpdate(step, StepState.Done, detail, TimeSpan.FromSeconds(seconds)));
        }

        await Run(DeployStep.CheckTarget, 1.2, $"{(clustered ? spec.Target.Name : request.Host.Name)} reachable · notes {notes.Length:N0} / 32,768 · MAC {MacAddress.Dashed(mac)} unused");
        await Run(DeployStep.PrepareDisk, 1, $"Copy {spec.Image} → {DeployPlan.OsDiskPath(spec)}");
        await Run(DeployStep.ConfigureHardware, 1.5, DeployPlan.HardwareSummary(spec));
        await Run(DeployStep.WriteNotes, 0.6, spec.StaticIPv4 ? "identity, meta-data, network-data, user-data (sensitive)" : "identity, meta-data, user-data (sensitive)");
        if (clustered)
        {
            await Run(DeployStep.AddToCluster, 1.4, $"Clustered role {spec.Name} on {spec.Target}");
        }

        await Run(DeployStep.StartVm, 1, $"Started on {request.Host}");
        inventory.Add(Summary(spec, id, request.Host.Name, clustered, Provisioning.Pending));

        progress.Report(new StepUpdate(DeployStep.WaitForProvisioning, StepState.Running, "provisioning: pending · Running"));
        await Task.Delay(TimeSpan.FromSeconds(6 * Pace), time, cancellationToken);
        progress.Report(new StepUpdate(DeployStep.WaitForProvisioning, StepState.Done, "Guest read meta-data, network-data, user-data", TimeSpan.FromSeconds(6)));
        progress.Report(new StepUpdate(DeployStep.ProvisioningFinished, StepState.Done, "Guest reported complete · user-data cleared", TimeSpan.FromSeconds(1)));
        inventory.Add(Summary(spec, id, request.Host.Name, clustered, Provisioning.Complete));
        return new DeployResult(spec.Name, id, request.Host.Name, mac, Provisioning.Complete, clustered ? spec.Target.Name : null);
    }

    private static VmSummary Summary(VmSpec spec, Guid id, string host, bool clustered, Provisioning provisioning) =>
        new(spec.Name, id, VmState.Running, host, clustered ? spec.Target.Name : null, spec.ProcessorCount, (long)spec.MemoryGb << 30,
            spec.StaticIPv4 ? spec.Address : null,
            spec.Identity ? new VmIdentitySummary(spec.Tenant, spec.AssignedId, spec.Tags) : null,
            provisioning,
            Disk: "dynamic",
            Network: spec.VlanId is { } vlan ? $"{spec.VirtualSwitch} · VLAN {vlan}" : spec.VirtualSwitch,
            Generation: spec.SecureBoot ? "2, Secure Boot" : "2");
}
