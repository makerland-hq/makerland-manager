using System.Reflection;

namespace MakerlandManager.Core;

/// <summary>The first-boot scripts a deployment writes into a VM's notes.</summary>
public static class Templates
{
    public const string LinuxUserData = "linux-user-data.yaml";
    public const string WindowsProvision = "windows-provision.ps1";

    public static string Read(string name)
    {
        using var stream = typeof(Templates).Assembly.GetManifestResourceStream($"MakerlandManager.Core.Templates.{name}")
            ?? throw new ArgumentException($"No template named {name}.", nameof(name));
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
