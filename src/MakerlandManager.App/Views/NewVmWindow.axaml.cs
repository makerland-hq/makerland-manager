using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MakerlandManager.App.ViewModels;

namespace MakerlandManager.App.Views;

public partial class NewVmWindow : Window
{
    private readonly DispatcherTimer timer;

    public NewVmWindow()
    {
        InitializeComponent();
        timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Model?.Tick());
        timer.Start();
        Closed += (_, _) => timer.Stop();
    }

    /// <summary>Raised with the VM's name when the user asks to see it in the inventory.</summary>
    public event Action<string>? GoToVm;

    private NewVmViewModel? Model => DataContext as NewVmViewModel;

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private void OnGoToVm(object? sender, RoutedEventArgs e)
    {
        if (Model is { } model)
        {
            GoToVm?.Invoke(model.DeployVm);
        }

        Close();
    }

    private async void OnCopyCommand(object? sender, RoutedEventArgs e)
    {
        if (Model is { } model && Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(model.MmCommand);
        }
    }

    private async void OnCopyOutput(object? sender, RoutedEventArgs e)
    {
        if (Model is { } model && Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(model.ResultJson);
        }
    }

    private async void OnOpenSpec(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } model)
        {
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open a VM spec",
            FileTypeFilter = [new FilePickerFileType("YAML") { Patterns = ["*.yaml", "*.yml"] }],
        });
        if (files.FirstOrDefault() is { } file)
        {
            await using var stream = await file.OpenReadAsync();
            using var reader = new StreamReader(stream);
            await model.OpenSpecAsync(await reader.ReadToEndAsync());
        }
    }

    private async void OnSaveSpec(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } model)
        {
            return;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save VM spec",
            SuggestedFileName = string.IsNullOrWhiteSpace(model.Spec.Name) ? "vm.yaml" : $"{model.Spec.Name}.yaml",
            FileTypeChoices = [new FilePickerFileType("YAML") { Patterns = ["*.yaml", "*.yml"] }],
        });
        if (file is null)
        {
            return;
        }

        await using var stream = await file.OpenWriteAsync();
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(model.SpecYaml);
    }

    private async void OnChooseKey(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } model)
        {
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose an SSH public key",
            FileTypeFilter = [new FilePickerFileType("SSH public key") { Patterns = ["*.pub"] }],
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh")),
        });
        if (files.FirstOrDefault() is { } file)
        {
            await using var stream = await file.OpenReadAsync();
            using var reader = new StreamReader(stream);
            model.UseKeyFile(await reader.ReadToEndAsync());
        }
    }

    private async void OnChooseScript(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } model)
        {
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Choose an init script" });
        if (files.FirstOrDefault() is { } file)
        {
            await using var stream = await file.OpenReadAsync();
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory);
            model.UseInitScript(file.TryGetLocalPath() ?? file.Name, memory.ToArray());
        }
    }
}
