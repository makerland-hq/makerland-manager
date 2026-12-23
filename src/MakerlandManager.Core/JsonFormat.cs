using System.Text.Json;
using System.Text.Json.Serialization;

namespace MakerlandManager.Core;

public static class JsonFormat
{
    /// <summary>How the app and <c>mm</c> both write JSON for people and scripts.</summary>
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
}
