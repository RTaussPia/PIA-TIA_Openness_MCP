using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TiaAssist;

internal sealed class ToolRunProgress
{
    private readonly HashSet<(string Name, string Arguments, string Fingerprint)> results = [];

    public bool Observe(string name, string arguments, string output, bool failed)
    {
        string stable;
        bool needsInput;
        if (failed)
        {
            if (name is not ("GetPlcCallPaths" or "GetCrossReferences") || !TryReadPartialEvidence(name, output, out stable)) return false;
            needsInput = true;
        }
        else stable = StableOutput(output, out needsInput);
        string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stable)));
        return results.Add((name, needsInput ? "" : CanonicalArguments(arguments), fingerprint));
    }

    private static bool TryReadPartialEvidence(string name, string output, out string stable)
    {
        stable = "";
        try
        {
            using var document = JsonDocument.Parse(output);
            var value = document.RootElement;
            var rows = Mcp.Value(value, name == "GetPlcCallPaths" ? "chains" : "rows");
            if (rows.ValueKind != JsonValueKind.Array && name == "GetCrossReferences")
                rows = Mcp.Value(value, "items");
            bool incomplete = Mcp.Value(value, "complete").ValueKind == JsonValueKind.False ||
                Mcp.Value(Mcp.Value(value, "meta"), "complete").ValueKind == JsonValueKind.False;
            if (!incomplete ||
                rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() == 0) return false;
            var paths = Mcp.Value(value, "paths");
            stable = rows.GetRawText() + (paths.ValueKind == JsonValueKind.Array ? paths.GetRawText() : "");
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static string CanonicalArguments(string value)
    {
        try { return Sort(JsonNode.Parse(value))?.ToJsonString() ?? "null"; }
        catch (JsonException) { return value; }

        static JsonNode? Sort(JsonNode? node) => node switch
        {
            JsonObject properties => new JsonObject(properties.OrderBy(item => item.Key, StringComparer.Ordinal)
                .Select(item => new KeyValuePair<string, JsonNode?>(item.Key, Sort(item.Value)))),
            JsonArray items => new JsonArray(items.Select(Sort).ToArray()),
            _ => node?.DeepClone()
        };
    }

    private static string StableOutput(string value, out bool needsInput)
    {
        needsInput = false;
        try
        {
            if (JsonNode.Parse(value) is not JsonObject report) return value;
            needsInput = report["status"] is JsonValue state && state.TryGetValue<string>(out string? status) &&
                status is "selectProject" or "selectFolder" or "folderNotFound" or "libraryNotOpen" or
                    "saveApprovalRequired" or "confirmSavedState" or "requiresDecision";
            return report["meta"] is JsonObject meta && meta.Remove("timestamp") ? report.ToJsonString() : value;
        }
        catch (JsonException) { return value; }
    }
}
