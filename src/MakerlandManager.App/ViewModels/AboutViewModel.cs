using System.Reflection;
using System.Runtime.InteropServices;

namespace MakerlandManager.App.ViewModels;

/// <summary>What the About window says about this build and the computer it runs on.</summary>
public sealed class AboutViewModel
{
    public const string Repository = "https://github.com/makerland-hq/makerland-manager";

    public string Version => AppVersion.Number;

    public string Build => AppVersion.Commit;

    public bool HasBuild => Build.Length > 0;

    public string Runtime => RuntimeInformation.FrameworkDescription;

    public string System { get; } =
        $"{(OperatingSystem.IsMacOS() ? $"macOS {Environment.OSVersion.Version.ToString(2)}" : RuntimeInformation.OSDescription)} ({RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()})";

    public string Copyright { get; } =
        typeof(AboutViewModel).Assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright ?? "";
}
