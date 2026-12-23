using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Images;
using MakerlandManager.Core.Inventory;
using MakerlandManager.Core.Vms;

namespace MakerlandManager.Tests.Fixtures;

/// <summary>Changes VMs of the sample inventory at once, unless told to fail or wait.</summary>
public sealed class SimulatedVms(SampleInventory inventory) : IVmControl
{
    public List<string> Calls { get; } = [];

    public Exception? Fails { get; set; }

    public Task Gate { get; set; } = Task.CompletedTask;

    public Task StartAsync(VmRef vm, CancellationToken cancellationToken = default) => Change(vm, "start", v => v with { State = VmState.Running }, cancellationToken);

    public Task ShutDownAsync(VmRef vm, CancellationToken cancellationToken = default) => Change(vm, "shut down", v => v with { State = VmState.Off }, cancellationToken);

    public Task TurnOffAsync(VmRef vm, CancellationToken cancellationToken = default) => Change(vm, "turn off", v => v with { State = VmState.Off }, cancellationToken);

    public Task RestartAsync(VmRef vm, CancellationToken cancellationToken = default) => Change(vm, "restart", v => v, cancellationToken);

    public async Task<DeleteResult> DeleteAsync(VmRef vm, bool deleteDisks, CancellationToken cancellationToken = default)
    {
        await Change(vm, deleteDisks ? "delete with disks" : "delete", _ => null, cancellationToken);
        return deleteDisks ? new(["osdisk.vhdx"], [], []) : new([], ["osdisk.vhdx"], []);
    }

    public Task FinishProvisioningAsync(VmRef vm, bool succeeded, CancellationToken cancellationToken = default) =>
        Change(vm, "finish", v => v with { Provisioning = succeeded ? Provisioning.Complete : Provisioning.Failed }, cancellationToken);

    private async Task Change(VmRef vm, string what, Func<VmSummary, VmSummary?> change, CancellationToken cancellationToken)
    {
        Calls.Add($"{what} {vm.Name} on {vm.Host.Address}");
        await Gate.WaitAsync(cancellationToken);
        if (Fails is not null)
        {
            throw Fails;
        }

        inventory.Change(vm.Id, change);
    }
}

public sealed class NoImports : IImageImporter
{
    public Task ImportAsync(string file, ImageLibrary library, HostRef host, IProgress<ImportProgress>? progress = null, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
