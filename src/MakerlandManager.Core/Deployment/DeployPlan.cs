using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Inventory;

namespace MakerlandManager.Core.Deployment;

public enum DeployStep
{
    CheckTarget,
    PrepareDisk,
    ConfigureHardware,
    WriteNotes,
    AddToCluster,
    StartVm,
    WaitForProvisioning,
    ProvisioningFinished,
}

public enum StepState
{
    Pending,
    Running,
    Done,
    Failed,
}

public sealed record StepUpdate(DeployStep Step, StepState State, string Detail, TimeSpan? Took = null);

/// <param name="Host">The host the VM is made on. For a cluster, any node the VM may run on: the cluster places it at the first start.</param>
public sealed record DeployRequest(VmSpec Spec, VmSecrets Secrets, HostRef Host, byte[]? InitScript);

public sealed record DeployResult(string VmName, Guid VmId, string Host, string Mac, Provisioning Provisioning, string? Cluster = null, string? IPv4 = null);

public interface IDeployer
{
    /// <summary>
    /// Makes the VM, reporting each step through <paramref name="progress"/>, and waits for the guest to report that
    /// provisioning finished. A failed step stops the deployment and leaves what was made so far in place.
    /// </summary>
    /// <exception cref="DeployException">
    /// Always, for any failure, a canceled deployment included; it says what was left in place.
    /// </exception>
    Task<DeployResult> DeployAsync(DeployRequest request, IProgress<StepUpdate> progress, CancellationToken cancellationToken = default);

    /// <summary>Runs the first step alone, which changes nothing, and returns what it found.</summary>
    /// <exception cref="DeployException">The target isn't fit for the VM, or couldn't be checked.</exception>
    Task<string> CheckAsync(DeployRequest request, CancellationToken cancellationToken = default);
}

public sealed class DeployException(DeployStep step, string message, Exception? inner = null) : Exception(message, inner)
{
    public DeployStep Step { get; } = step;

    /// <summary>What the deployment had made when it stopped, left in place.</summary>
    public DeployLeftovers? Leftovers { get; init; }

    /// <summary>The deployment was canceled rather than failing.</summary>
    public bool Canceled { get; init; }
}

/// <summary>What a stopped deployment left on <see cref="Host"/>: its folder (with the disk in it), VM and cluster role.</summary>
public sealed record DeployLeftovers(string Host, string? Folder, Guid? VmId, string? ClusterRole)
{
    public bool Any => Folder is not null || VmId is not null || ClusterRole is not null;

    public override string ToString() => !Any ? "Nothing was made." : "Left in place on " + Host + ": " + string.Join(", ", new[]
    {
        ClusterRole is { } r ? $"clustered role {r}" : null,
        VmId is { } id ? $"VM {id}" : null,
        Folder is { } f ? $"folder {f}" : null,
    }.OfType<string>()) + ".";
}

public static class DeployPlan
{
    public static IReadOnlyList<DeployStep> Steps(VmSpec spec) =>
        Enum.GetValues<DeployStep>().Where(s => s switch
        {
            DeployStep.WriteNotes => NeedsProof(spec),
            DeployStep.AddToCluster => spec.Target.IsCluster,
            DeployStep.WaitForProvisioning or DeployStep.ProvisioningFinished => spec.Provision,
            _ => true,
        }).ToList();

    /// <summary>Whether the VM's host must run Proof's refresher, to serve what the notes hold.</summary>
    public static bool NeedsProof(VmSpec spec) => spec.Provision || spec.Identity;

    /// <summary>
    /// Whether <paramref name="version"/>, as the refresher's file gives it, reads the notes this app writes: 0.4 or
    /// later. A version that can't be read passes.
    /// </summary>
    public static bool RefresherIsNewEnough(string version) =>
        !Version.TryParse(string.Join('.', version.Split('-', '+')[0].Split('.').Take(2)), out var parsed) || parsed >= new Version(0, 4);

    public static string Title(DeployStep step) => step switch
    {
        DeployStep.CheckTarget => "Check target",
        DeployStep.PrepareDisk => "Prepare disk",
        DeployStep.ConfigureHardware => "Configure hardware",
        DeployStep.WriteNotes => "Write VM notes",
        DeployStep.AddToCluster => "Add to cluster",
        DeployStep.StartVm => "Start VM",
        DeployStep.WaitForProvisioning => "Wait for provisioning",
        _ => "Finish provisioning",
    };

    public static string ImagePath(VmSpec spec) => $@"{spec.Library.TrimEnd('\\')}\{spec.Image}";

    public static string OsDiskPath(VmSpec spec) => $@"{VmFolder(spec)}\osdisk.vhdx";

    public static string VmFolder(VmSpec spec) => $@"{spec.VmHome.TrimEnd('\\')}\{spec.Name}";

    public static string HardwareSummary(VmSpec spec) =>
        string.Join(" · ", new[]
        {
            "Generation 2",
            $"{spec.ProcessorCount} cores",
            $"{spec.MemoryGb} GB",
            spec.SecureBoot ? "Secure Boot" : "no Secure Boot",
            spec.VlanId is { } vlan ? $"{spec.VirtualSwitch}, VLAN {vlan}" : spec.VirtualSwitch,
        });
}
