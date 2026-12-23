using Avalonia.Controls;
using Avalonia.Interactivity;

namespace MakerlandManager.App.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow() => InitializeComponent();

    private void OnCancel(object? sender, RoutedEventArgs e) => Close();
}
