namespace MakerlandManager.App.ViewModels;

/// <summary>What a view model asks of the window it's in.</summary>
public interface IDialogs
{
    Task<bool> ConfirmAsync(string heading, string detail, string action, bool danger = false);

    /// <summary>Whether to delete the VM's disks too; null to delete nothing.</summary>
    Task<bool?> ConfirmDeleteAsync(string vm, string host);

    /// <summary>Whether provisioning succeeded; null to leave it be.</summary>
    Task<bool?> AskOutcomeAsync(string vm);

    Task CopyAsync(string text);
}
