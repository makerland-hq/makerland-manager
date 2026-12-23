using System.Collections.ObjectModel;
using MakerlandManager.App.Services;
using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Inventory;
using MakerlandManager.Core.Settings;

namespace MakerlandManager.App.ViewModels;

public sealed class LibraryRow : ViewModelBase
{
    private string name = "";
    private string path = "";
    private string readableFrom = "";

    public string Name { get => name; set => Set(ref name, value); }
    public string Path { get => path; set => Set(ref path, value); }
    public string ReadableFrom { get => readableFrom; set => Set(ref readableFrom, value); }

    public bool IsEmpty => string.IsNullOrWhiteSpace(Name + Path + ReadableFrom);
}

public sealed class SettingsViewModel : ViewModelBase
{
    private readonly AppServices services;
    private string sshUser;
    private string signInCommand;
    private string hosts;
    private Choice theme;

    public SettingsViewModel(AppServices services)
    {
        this.services = services;
        var current = services.Settings.Current;
        sshUser = current.SshUser ?? "";
        signInCommand = current.SignInCommand ?? "";
        hosts = string.Join(Environment.NewLine, current.Hosts);
        theme = Themes.FirstOrDefault(t => t.Value == current.Theme?.ToLowerInvariant()) ?? Themes[0];
        foreach (var library in current.Libraries)
        {
            Libraries.Add(new LibraryRow { Name = library.Name, Path = library.Path, ReadableFrom = library.ReadableFrom });
        }

        AddLibraryCommand = Command(() => Libraries.Add(new LibraryRow()));
        RemoveLibraryCommand = Command(row =>
        {
            Libraries.Remove((LibraryRow)row!);
            return Task.CompletedTask;
        });
        SaveCommand = Command(_ => SaveAsync());
    }

    /// <summary>Raised once the settings are saved.</summary>
    public event EventHandler? Saved;

    public static IReadOnlyList<Choice> Themes { get; } = [new("dark", "Dark"), new("light", "Light"), new("system", "Match the system")];

    public string Path => services.Settings.Path;

    /// <summary>Why the file couldn't be read, if it couldn't: saving replaces it.</summary>
    public string? Unreadable => services.SettingsError is { } error ? $"{error} Saving these settings will replace that file." : null;

    public bool IsUnreadable => Unreadable is not null;

    public string SshUser { get => sshUser; set => Set(ref sshUser, value); }

    public string UserPlaceholder => Environment.UserName;

    public string SignInCommand { get => signInCommand; set => Set(ref signInCommand, value); }

    /// <summary>One to a line.</summary>
    public string Hosts { get => hosts; set => Set(ref hosts, value); }

    public Choice Theme { get => theme; set => Set(ref theme, value); }

    public ObservableCollection<LibraryRow> Libraries { get; } = [];

    public RelayCommand AddLibraryCommand { get; }
    public RelayCommand RemoveLibraryCommand { get; }
    public RelayCommand SaveCommand { get; }

    /// <exception cref="InvalidDataException">A library is missing something, or two share a name.</exception>
    private ClientSettings Read()
    {
        var libraries = Libraries.Where(l => !l.IsEmpty)
            .Select(l => new ImageLibrary(l.Name.Trim(), l.Path.Trim(), l.ReadableFrom.Trim()))
            .ToList();
        if (libraries.FirstOrDefault(l => l.Name.Length == 0 || l.Path.Length == 0 || l.ReadableFrom.Length == 0) is { } incomplete)
        {
            throw new InvalidDataException($"The library {(incomplete.Name.Length > 0 ? incomplete.Name : incomplete.Path)} needs a name, a path, and the host or cluster that can read it.");
        }

        if (libraries.GroupBy(l => l.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } repeated)
        {
            throw new InvalidDataException($"Two libraries are named {repeated.Key}.");
        }

        var names = Hosts.Split(['\n', '\r', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.FirstOrDefault(n => !HostRef.IsValidAddress(n)) is { } invalid)
        {
            throw new InvalidDataException($"\"{invalid}\" isn't a host name or an IP address.");
        }

        return services.Settings.Current with
        {
            SshUser = Optional(SshUser),
            SignInCommand = Optional(SignInCommand),
            Theme = Theme.Value,
            Hosts = names,
            Libraries = libraries,
        };
    }

    private Task SaveAsync()
    {
        CommandError = null;
        var applying = services.ApplySettingsAsync(Read());
        if (applying.IsFaulted)
        {
            return applying;
        }

        // The hosts are read again behind the main windows, which show how that goes.
        Saved?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    private static string? Optional(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
