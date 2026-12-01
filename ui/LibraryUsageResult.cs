using System.Text.Encodings.Web;
using System.Text.Json;

namespace TiaAssist;

internal static class LibraryUsageResult
{
    private static readonly JsonSerializerOptions CompactJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string ForModel(JsonElement report, string raw)
    {
        if (raw.Length <= 12000 || Mcp.String(Mcp.Value(report, "status")) != "report" ||
            Mcp.Value(report, "results") is not { ValueKind: JsonValueKind.Array } results)
            return raw;

        var callerPaths = new List<string>();
        var pathIndexes = new Dictionary<string, int>(StringComparer.Ordinal);
        int PathIndex(string path)
        {
            if (pathIndexes.TryGetValue(path, out int index)) return index;
            pathIndexes.Add(path, callerPaths.Count);
            callerPaths.Add(path);
            return callerPaths.Count - 1;
        }

        var compact = new
        {
            status = "report",
            project = Field(report, "project"),
            scope = Field(report, "scope"),
            library = Field(report, "library"),
            entries = Field(report, "entries"),
            complete = Field(report, "complete"),
            requiresDecision = Field(report, "requiresDecision"),
            issues = Field(report, "issues"),
            callerPaths,
            referenceColumns = new[] { "status", "caller", "callerPathIndex", "relation", "access", "locationCount", "exampleLocation" },
            detail = "All entries, instances and distinct caller groups are included. callerPathIndex is a zero-based index into callerPaths. Each group shows its count and one location; query an individual entry for all exact locations when needed.",
            results = results.EnumerateArray().Select(entry => new
            {
                entry = Field(entry, "entry"),
                matchBasis = Field(entry, "matchBasis"),
                matchedVersions = Field(entry, "matchedVersions"),
                identityConflicts = Field(entry, "identityConflicts"),
                requiresDecision = Field(entry, "requiresDecision"),
                complete = Field(entry, "complete"),
                projectInstanceFound = Field(entry, "projectInstanceFound"),
                issues = Field(entry, "issues"),
                instances = Items(entry, "instances").Select(instance => new
                {
                    plc = Field(instance, "plc"),
                    projectObject = Field(instance, "projectObject"),
                    version = Field(instance, "version"),
                    references = Items(instance, "references").GroupBy(reference => (
                        Status: Text(reference, "status"), Caller: Text(reference, "caller"),
                        Path: Text(reference, "callerPath"), Relation: Text(reference, "relation"),
                        Access: Text(reference, "access")))
                        .Select(group => new object[]
                        {
                            group.Key.Status, group.Key.Caller, PathIndex(group.Key.Path), group.Key.Relation, group.Key.Access,
                            group.Count(), group.Select(reference => Text(reference, "location"))
                                .FirstOrDefault(location => location.Length > 0) ?? ""
                        }).ToArray()
                }).ToArray()
            }).ToArray()
        };
        return JsonSerializer.Serialize(compact, CompactJson);
    }

    private static string Text(JsonElement element, string property) => Mcp.String(Mcp.Value(element, property));
    private static JsonElement? Field(JsonElement element, string property) =>
        Mcp.Value(element, property) is { ValueKind: not JsonValueKind.Undefined } value ? value : null;
    private static IEnumerable<JsonElement> Items(JsonElement element, string property) =>
        Mcp.Value(element, property) is { ValueKind: JsonValueKind.Array } items ? items.EnumerateArray() : [];
}
