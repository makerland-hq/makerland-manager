namespace MakerlandManager.App.ViewModels;

/// <summary>A cluster's host in one of the placement lists.</summary>
public sealed class HostChoice(string name, bool isChecked, bool isEnabled, Action<HostChoice> changed) : ViewModelBase
{
    private bool isChecked = isChecked;
    private bool isEnabled = isEnabled;

    public string Name => name;

    public bool IsChecked
    {
        get => isChecked;
        set
        {
            if (Set(ref isChecked, value))
            {
                changed(this);
            }
        }
    }

    public bool IsEnabled { get => isEnabled; set => Set(ref isEnabled, value); }
}
