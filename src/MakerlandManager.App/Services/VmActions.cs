using MakerlandManager.Core.Inventory;
using MakerlandManager.Core.Vms;

namespace MakerlandManager.App.Services;

/// <summary>Changes VMs, each change a job, and one at a time per VM whichever window asks. UI thread only.</summary>
public sealed class VmActions(IVmControl control, IInventorySource inventory, JobRunner jobs)
{
    private readonly HashSet<Guid> busy = [];

    /// <summary>Raised when a VM's change begins or ends.</summary>
    public event EventHandler? Changed;

    public bool IsBusy(VmSummary vm) => busy.Contains(vm.Id);

    public Task<bool> StartAsync(VmSummary vm) =>
        RunAsync(vm, $"Start {vm.Name}", "starting", "started", control.StartAsync);

    public Task<bool> ShutDownAsync(VmSummary vm) =>
        RunAsync(vm, $"Shut down {vm.Name}", "waiting for the guest to shut down", "shut down", control.ShutDownAsync);

    public Task<bool> TurnOffAsync(VmSummary vm) =>
        RunAsync(vm, $"Turn off {vm.Name}", "turning off", "turned off", control.TurnOffAsync);

    public Task<bool> RestartAsync(VmSummary vm) =>
        RunAsync(vm, $"Restart {vm.Name}", "restarting the guest", "restarted", control.RestartAsync);

    public Task<bool> FinishProvisioningAsync(VmSummary vm, bool succeeded) =>
        RunAsync(vm, $"Finish {vm.Name}", "removing secrets", $"provisioning recorded as {(succeeded ? "complete" : "failed")}",
            (target, ct) => control.FinishProvisioningAsync(target, succeeded, ct));

    public Task<bool> DeleteAsync(VmSummary vm, bool deleteDisks) =>
        RunAsync(vm, $"Delete {vm.Name}", "deleting", async (target, ct) =>
        {
            var result = await control.DeleteAsync(target, deleteDisks, ct);
            if (result.Failed.Count > 0)
            {
                throw new InvalidOperationException($"the VM was deleted, but these files must be removed by hand: {string.Join("; ", result.Failed)}");
            }

            return result.Kept.Count == 0 ? "deleted" : $"deleted · kept {string.Join(", ", result.Kept)}";
        });

    private Task<bool> RunAsync(VmSummary vm, string title, string doing, string done, Func<VmRef, CancellationToken, Task> change) =>
        RunAsync(vm, title, doing, async (target, ct) =>
        {
            await change(target, ct);
            return done;
        });

    private async Task<bool> RunAsync(VmSummary vm, string title, string doing, Func<VmRef, CancellationToken, Task<string>> change)
    {
        if (!busy.Add(vm.Id))
        {
            return false;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            var target = new VmRef(vm.Id, vm.Name, inventory.Find(vm.Host));
            return await jobs.Start(title, vm.Host, doing, (_, ct) => change(target, ct));
        }
        finally
        {
            busy.Remove(vm.Id);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
