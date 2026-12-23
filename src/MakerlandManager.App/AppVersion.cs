using System.Reflection;

namespace MakerlandManager.App;

public static class AppVersion
{
    /// <summary>The version and the commit it was built from, such as <c>1.2.0+abc1234</c>.</summary>
    public static string Full { get; } =
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";

    public static string Number => Full.Split('+')[0];

    public static string Commit => Full.Contains('+') ? Full[(Full.IndexOf('+') + 1)..] : "";
}
