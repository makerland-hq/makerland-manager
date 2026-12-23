using System.Collections;
using System.Management.Automation;

namespace MakerlandManager.Core.Hosts;

internal static class HostValues
{
    /// <summary>The strings in a value a host returned, which remoting may have wrapped or flattened to one.</summary>
    public static IEnumerable<string> Strings(object? value) => value switch
    {
        null => [],
        PSObject { BaseObject: var inner } => Strings(inner),
        string s => [s],
        IEnumerable items => items.Cast<object?>().SelectMany(Strings),
        _ => [value.ToString()!],
    };
}
