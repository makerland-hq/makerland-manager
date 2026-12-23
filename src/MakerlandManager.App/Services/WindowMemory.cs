using System.Text.Json;

namespace MakerlandManager.App.Services;

/// <param name="X">The window's left edge, in screen pixels.</param>
/// <param name="Width">Its size when it isn't maximized, in device-independent units.</param>
public sealed record WindowPlace(int X, int Y, double Width, double Height, bool Maximized);

/// <summary>Where the main window was, for the next launch to put it.</summary>
/// <param name="path">Null remembers nothing between runs.</param>
public sealed class WindowMemory(string? path = null)
{
    private WindowPlace? place;

    public WindowPlace? Load()
    {
        try
        {
            return place ??= path is not null && File.Exists(path) ? JsonSerializer.Deserialize<WindowPlace>(File.ReadAllText(path)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void Save(WindowPlace now)
    {
        place = now;
        if (path is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(now));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The window opens at its usual size next time.
        }
    }
}
