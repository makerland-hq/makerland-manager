using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using MakerlandManager.App.ViewModels;

namespace MakerlandManager.App.Views;

public partial class MainWindow : Window, IDialogs
{
    private readonly AppWindows? windows;

    /// <summary>For the designer.</summary>
    public MainWindow()
    {
        InitializeComponent();
        Controls.VmColumns.SetWidths(VmTable, new Controls.ColumnWidths(7));
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainViewModel model)
            {
                model.Dialogs = this;
            }
        };
    }

    public MainWindow(AppWindows windows)
        : this() => this.windows = windows;

    public void FocusSearch()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    public Task<bool> ConfirmAsync(string heading, string detail, string action, bool danger = false) =>
        Prompt.AskAsync(this, action, heading, detail, "Cancel", false, [new(action, true, danger ? PromptStyle.Danger : PromptStyle.Primary)]);

    public async Task<bool?> ConfirmDeleteAsync(string vm, string host)
    {
        var disks = new CheckBox { Content = "Also delete its disks and folder" };
        var delete = await Prompt.AskAsync(
            this, "Delete VM", $"Delete {vm}?",
            $"The VM will be removed from {host} and its cluster. This can't be undone. Its disks are kept unless you select the option below. Disks stored outside the VM's own folder are always kept.",
            "Cancel", false, [new("Delete", true, PromptStyle.Danger)], disks);
        return delete ? disks.IsChecked == true : null;
    }

    public Task<bool?> AskOutcomeAsync(string vm) => Prompt.AskAsync<bool?>(
        this, "Finish provisioning", $"How did provisioning {vm} go?",
        "Use this when the VM couldn't report the result itself. Passwords and other secrets will be removed from the VM's notes. If setup is still running, it will no longer be able to read them.",
        "Cancel", null, [new("Failed", false), new("Complete", true)]);

    public Task CopyAsync(string text) => Clipboard?.SetTextAsync(text) ?? Task.CompletedTask;

    private void OnNewVmButton(object? sender, RoutedEventArgs e) => windows?.OpenNewVm(this);

    private void OnSettings(object? sender, RoutedEventArgs e) => windows?.OpenSettings(this);

    private void OnJob(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is JobViewModel { Deployment: { } deployment })
        {
            windows?.ShowDeployment(deployment, this);
        }
    }
}
