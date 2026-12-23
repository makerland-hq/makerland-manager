using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Settings;

namespace MakerlandManager.Cli;

internal static class SignIn
{
    /// <summary>Why no host can be reached, and the sign-in command from the settings, if there is one.</summary>
    public static string? Explain(SignInRequiredException? e, ClientSettings? settings = null)
    {
        if (e is null)
        {
            return null;
        }

        settings ??= TryLoad();
        return settings?.SignInCommand is { Length: > 0 } command ? $"{e.Message} To sign in, run: {command}" : e.Message;
    }

    private static ClientSettings? TryLoad()
    {
        try
        {
            return ClientSettings.Load();
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }
}
