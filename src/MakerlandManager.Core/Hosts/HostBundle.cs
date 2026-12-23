using System.Text.Json;

namespace MakerlandManager.Core.Hosts;

/// <summary>The helper functions in HostBundle.ps1, sent with every call so that each call stands alone.</summary>
public static class HostBundle
{
    private static readonly string Text = ReadText();

    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web);

    /// <summary>Calls <paramref name="function"/> on the host and reads the JSON it returns.</summary>
    /// <exception cref="HostCommandException">The call failed, or returned something other than the JSON expected.</exception>
    public static async Task<T> InvokeAsync<T>(
        IHostSession session,
        string function,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        var output = await session.InvokeAsync(Script(function, parameters?.Keys.ToList() ?? []), parameters, cancellationToken);
        var json = output.Count == 1 ? output[0].BaseObject as string : null;
        try
        {
            return JsonSerializer.Deserialize<T>(json ?? throw new JsonException("no output"), Json)
                ?? throw new JsonException("null");
        }
        catch (JsonException e)
        {
            throw new HostCommandException(session.Host, $"{function} returned something other than the JSON expected.", e);
        }
    }

    public static string Script(string function, IReadOnlyList<string> parameters) => string.Join('\n',
        $"param({string.Join(", ", parameters.Select(n => "$" + n))})",
        Text,
        $"{function} {string.Join(' ', parameters.Select(n => $"-{n} ${n}"))}");

    private static string ReadText()
    {
        using var stream = typeof(HostBundle).Assembly.GetManifestResourceStream("MakerlandManager.Core.Hosts.HostBundle.ps1")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
