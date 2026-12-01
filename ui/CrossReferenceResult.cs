using System.Text.Encodings.Web;
using System.Text.Json;

namespace TiaAssist;

internal static class CrossReferenceResult
{
    private static readonly JsonSerializerOptions CompactJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly string[] Fields =
    [
        "sourceName", "sourcePath", "sourceHierarchy", "referenceName", "referencePath",
        "locationName", "referenceLocation", "referenceType", "access"
    ];

    public static bool IsIncomplete(JsonElement result) =>
        Mcp.Value(result, "complete").ValueKind == JsonValueKind.False ||
        Mcp.Value(Mcp.Value(result, "meta"), "complete").ValueKind == JsonValueKind.False;

    public static string ForModel(JsonElement result, string raw)
    {
        if (raw.Length <= 12000 || Mcp.Value(result, "items") is not { ValueKind: JsonValueKind.Array } items)
            return raw;

        var paths = new List<string>();
        var pathIndexes = new Dictionary<string, int>(StringComparer.Ordinal);
        object? FieldValue(JsonElement item, string field)
        {
            var value = Mcp.Value(item, field);
            if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
            if (field is not ("sourcePath" or "referencePath") || value.ValueKind != JsonValueKind.String)
                return value;
            string path = value.GetString()!;
            if (pathIndexes.TryGetValue(path, out int index)) return index;
            index = paths.Count;
            paths.Add(path);
            pathIndexes.Add(path, index);
            return index;
        }

        var rows = items.EnumerateArray().Select(item => Fields.Select(field => FieldValue(item, field)).ToArray()).ToArray();
        var unreadBranches = Mcp.Value(result, "unreadBranches");
        return JsonSerializer.Serialize(new
        {
            message = Mcp.String(Mcp.Value(result, "message")),
            complete = !IsIncomplete(result),
            truncation = Mcp.String(Mcp.Value(result, "truncation")),
            unreadBranches = unreadBranches.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : unreadBranches,
            columns = Fields,
            detail = "All returned rows are included. Numeric sourcePath and referencePath values are zero-based indexes into paths.",
            paths,
            rows
        }, CompactJson);
    }
}
