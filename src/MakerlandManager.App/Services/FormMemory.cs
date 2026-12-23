using MakerlandManager.Core.Deployment;

namespace MakerlandManager.App.Services;

/// <summary>
/// What the last deployment used, for the next New VM form to start from: everything but what is one VM's own, and no
/// secrets.
/// </summary>
/// <param name="path">Where it's kept between runs. Null keeps it for this run only.</param>
public sealed class FormMemory(string? path = null)
{
    private string? yaml;

    public VmSpec? Load()
    {
        try
        {
            yaml ??= path is not null && File.Exists(path) ? File.ReadAllText(path) : null;
            return yaml is null ? null : SpecFile.Read(yaml);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or YamlDotNet.Core.YamlException)
        {
            return null;
        }
    }

    public void Save(VmSpec spec)
    {
        var kept = spec.Clone();
        (kept.Name, kept.Hostname, kept.Address, kept.AssignedId) = ("", null, "", "");
        (kept.MacAddress, kept.InitScript) = (null, null);
        kept.Target = kept.Target with { Affinity = null };
        yaml = SpecFile.Write(kept);
        if (path is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, yaml);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The form starts from its defaults next time.
        }
    }
}
