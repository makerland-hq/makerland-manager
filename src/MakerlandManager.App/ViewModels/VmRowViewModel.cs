using System.Text.RegularExpressions;
using MakerlandManager.Core.Inventory;

namespace MakerlandManager.App.ViewModels;

public sealed class VmRowViewModel(VmSummary vm)
{
    public VmSummary Vm { get; } = vm;

    public string Name => Vm.Name;
    public string State => Format.State(Vm.State);
    public bool IsRunning => Vm.State == VmState.Running;
    public string Host => Vm.Host;
    public string Size => $"{Vm.ProcessorCount} · {Format.Memory(Vm.MemoryBytes)}";
    public string IPv4 => Vm.IPv4 ?? "—";
    public bool HasIPv4 => Vm.IPv4 is not null;
    public string Tenant => Vm.Identity?.Tenant ?? "—";
    public bool HasIdentity => Vm.Identity is not null;

    public string ProvisioningText => Vm.Provisioning switch
    {
        Provisioning.IdentityOnly => "ID Only",
        Provisioning.Pending => "Pending",
        Provisioning.Complete => "Complete",
        Provisioning.Failed => "Failed",
        _ => "—",
    };

    public bool IsComplete => Vm.Provisioning == Provisioning.Complete;
    public bool IsPending => Vm.Provisioning == Provisioning.Pending;
    public bool IsFailed => Vm.Provisioning == Provisioning.Failed;
    public bool IsIdentityOnly => Vm.Provisioning == Provisioning.IdentityOnly;
    public bool HasProvisioning => Vm.Provisioning != Provisioning.None;

    public string Sensitive => Vm.SensitiveUncleared is { Count: > 0 } s ? $"{string.Join(", ", s)}, still in the VM's notes" : "None";
    public string Served => Vm.Served is { Count: > 0 } s ? string.Join(", ", s) : "—";
    public string AssignedId => Vm.Identity?.AssignedId ?? "—";
    public string Tags => Vm.Identity is { SecurityTags.Count: > 0 } i ? string.Join(", ", i.SecurityTags) : "—";
    public string Refresher => Vm.RefresherVersion is { } v ? $"{v} on {Vm.Host}" : "—";
    public string Compute => $"{Vm.ProcessorCount} vCPU · {Format.Memory(Vm.MemoryBytes)}";
    public string Disk => Vm.Disk ?? "—";
    public string Network => Vm.Network ?? "—";
    public string Generation => Vm.Generation ?? "—";
    public string Command => ShowCommand(OperatingSystem.IsWindows());

    /// <summary>The command for PowerShell, or for a Unix shell.</summary>
    public string ShowCommand(bool powerShell) => $"mm vm show --name {Quote(Vm.Name, powerShell)} -o json";

    private static string Quote(string name, bool powerShell)
    {
        if (name.Length > 0 && name[0] != '-' && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
        {
            return name;
        }

        // PowerShell ends a single-quoted string at a curly quote too.
        return powerShell
            ? $"'{Regex.Replace(name, "['\u2018\u2019\u201A\u201B]", "$0$0")}'"
            : $"'{name.Replace("'", "'\\''", StringComparison.Ordinal)}'";
    }
}
