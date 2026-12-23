using System.Text.Json;
using MakerlandManager.Core.Inventory;

namespace MakerlandManager.Core.Settings;

/// <summary>
/// settings.json. <see cref="Hosts"/> are the Hyper-V hosts to connect to, by a name SSH accepts; the other nodes of
/// a cluster they belong to are found from the cluster and reached under the same domain.
/// </summary>
public sealed record ClientSettings
{
    public string? SshUser { get; init; }

    /// <summary><c>MM_SSH_USER</c>, or else <see cref="SshUser"/>; null for the user's own name.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? UserToSignInAs => Environment.GetEnvironmentVariable("MM_SSH_USER") is { Length: > 0 } user ? user : SshUser;

    /// <summary>
    /// What puts a certificate in the SSH agent, such as <c>step ssh login me@example.com --provisioner sso</c>. The app
    /// runs it when the agent holds no keys, or only an expired certificate, and from the SSH status. It runs without a terminal, so it mustn't prompt.
    /// </summary>
    public string? SignInCommand { get; init; }

    /// <summary>The app's appearance: dark, light or system. Dark when unset.</summary>
    public string? Theme { get; init; }

    public IReadOnlyList<string> Hosts { get; init; } = [];

    public IReadOnlyList<ImageLibrary> Libraries { get; init; } = [];

    /// <summary><c>MM_SETTINGS</c>, or settings.json in the user's application settings folder.</summary>
    public static string DefaultPath =>
        Environment.GetEnvironmentVariable("MM_SETTINGS") is { Length: > 0 } path ? path
        : OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Makerland Manager", "settings.json")
        : OperatingSystem.IsMacOS() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "Makerland Manager", "settings.json")
        : Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } config ? config : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"), "makerland-manager", "settings.json");

    /// <summary>Where the app keeps what it can rebuild: the user's cache folder.</summary>
    public static string CacheDirectory =>
        OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Makerland Manager", "Cache")
        : OperatingSystem.IsMacOS() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches", "Makerland Manager")
        : Path.Combine(Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } cache ? cache : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache"), "makerland-manager");

    /// <summary>The settings at <paramref name="path"/>, or null if there is no file.</summary>
    /// <exception cref="InvalidDataException">The file isn't valid settings.</exception>
    public static ClientSettings? Load(string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ClientSettings>(File.ReadAllText(path), Options) ?? throw new JsonException("null");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{path} isn't valid settings: {e.Message}", e);
        }
    }

    /// <summary>Replaces the file at <paramref name="path"/> whole, so a crash can't leave half of one.</summary>
    public void Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, WriteOptions) + "\n");
        File.Move(temp, path, overwrite: true);
    }

    private static readonly JsonSerializerOptions WriteOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
}
