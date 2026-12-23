namespace MakerlandManager.Core.Settings;

/// <summary>The settings in use, which can be replaced while the app runs.</summary>
public sealed class SettingsStore(ClientSettings initial, string? path = null)
{
    private volatile ClientSettings current = initial;

    /// <summary>Raised after <see cref="Current"/> is replaced, on the caller's thread.</summary>
    public event EventHandler? Changed;

    public ClientSettings Current => current;

    public string Path { get; } = path ?? ClientSettings.DefaultPath;

    /// <summary>Writes <paramref name="settings"/> to the file, then puts them in use.</summary>
    /// <exception cref="IOException">The file couldn't be written; the settings in use stay.</exception>
    public void Save(ClientSettings settings)
    {
        settings.Write(Path);
        current = settings;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
