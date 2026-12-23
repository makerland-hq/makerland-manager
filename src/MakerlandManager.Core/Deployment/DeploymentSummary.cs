namespace MakerlandManager.Core.Deployment;

/// <summary>A finished deployment as <c>mm vm create</c> prints it and the app shows it.</summary>
/// <param name="Subject">What Proof identifies the VM as, if it has an identity.</param>
public sealed record DeploymentSummary(
    string Name, Guid Id, string Host, string? Cluster, string? IPv4, string Mac, Inventory.Provisioning Provisioning, string? Subject)
{
    public static DeploymentSummary Of(DeployResult result, VmSpec spec) => new(
        result.VmName, result.VmId, result.Host, result.Cluster,
        spec.StaticIPv4 ? spec.Address.Trim() : result.IPv4,
        MacAddress.Dashed(result.Mac),
        result.Provisioning,
        spec.Identity ? SubjectPrefix(spec) + result.VmId : null);

    /// <summary>The subject up to the VM's ID, which isn't known until it's made.</summary>
    public static string SubjectPrefix(VmSpec spec) =>
        $"tenant:{spec.Tenant.Trim().ToLowerInvariant()}:assignedID:{spec.AssignedId.Trim().ToLowerInvariant()}:vmID:";
}
