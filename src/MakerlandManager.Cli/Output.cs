using System.Text.Json;
using MakerlandManager.Core;
using YamlDotNet.Serialization;

namespace MakerlandManager.Cli;

internal sealed record Column<T>(string Header, Func<T, object?> Value);

internal static class Output
{
    /// <summary>
    /// Writes <paramref name="value"/> as JSON, YAML, a table or TSV; JSON when no format is given and output is redirected.
    /// A <paramref name="query"/> is applied first, and its result decides the table's columns.
    /// </summary>
    /// <returns>The exit code: 0, or that of a query that isn't valid.</returns>
    public static int Write<T>(string? format, string? query, object value, IReadOnlyList<T> rows, params Column<T>[] columns)
    {
        format ??= Console.IsOutputRedirected ? "json" : "table";
        if (query is not { Length: > 0 })
        {
            Write(format, value, rows, columns);
            return 0;
        }

        JsonElement found;
        try
        {
            found = JsonDocument.Parse(new DevLab.JmesPath.JmesPath().Transform(JsonSerializer.Serialize(value, JsonFormat.Options), query)).RootElement;
        }
        catch (Exception e)
        {
            return Fail.With(ExitCode.Usage, $"The query isn't valid JMESPath: {e.Message}");
        }

        var items = found.ValueKind == JsonValueKind.Array ? found.EnumerateArray().ToList() : [found];
        var names = items.Where(i => i.ValueKind == JsonValueKind.Object).SelectMany(i => i.EnumerateObject().Select(p => p.Name)).Distinct().ToList();
        Write(format, found, items, names.Count == 0
            ? [new Column<JsonElement>("Result", Cell)]
            : names.Select(n => new Column<JsonElement>(n, i => i.ValueKind == JsonValueKind.Object && i.TryGetProperty(n, out var v) ? Cell(v) : null)).ToArray());
        return 0;
    }

    private static object? Cell(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.ToString();

    private static void Write<T>(string format, object value, IReadOnlyList<T> rows, params Column<T>[] columns)
    {
        switch (format)
        {
            case "json":
                Console.WriteLine(JsonSerializer.Serialize(value, JsonFormat.Options));
                break;
            case "yaml":
                using (var document = JsonDocument.Parse(JsonSerializer.Serialize(value, JsonFormat.Options)))
                {
                    Console.Write(new SerializerBuilder().Build().Serialize(Plain(document.RootElement)));
                }

                break;
            case "tsv":
                foreach (var row in rows)
                {
                    Console.WriteLine(string.Join('\t', columns.Select(c => Text(c.Value(row)))));
                }

                break;
            default:
                var cells = rows.Select(r => columns.Select(c => Text(c.Value(r))).ToArray()).ToList();
                var widths = columns.Select((c, i) => cells.Select(r => r[i].Length).Append(c.Header.Length).Max()).ToArray();
                Console.WriteLine(string.Join("  ", columns.Select((c, i) => c.Header.PadRight(widths[i]))).TrimEnd());
                Console.WriteLine(string.Join("  ", widths.Select(w => new string('-', w))));
                foreach (var row in cells)
                {
                    Console.WriteLine(string.Join("  ", row.Select((v, i) => v.PadRight(widths[i]))).TrimEnd());
                }

                break;
        }
    }

    private static string Text(object? value) => value switch
    {
        null => "",
        bool b => b ? "yes" : "no",
        _ => value.ToString() ?? "",
    };

    private static object? Plain(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().ToDictionary(p => p.Name, p => Plain(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().Select(Plain).ToList(),
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetInt64(out var n) ? n : element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };
}
