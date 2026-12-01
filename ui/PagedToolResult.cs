using System.Text;
using System.Text.Json;

namespace TiaAssist;

internal static class PagedToolResult
{
    public static async Task<JsonElement> ReadComplete(JsonElement result, Func<string, int, Task<JsonElement>> nextPage)
    {
        JsonElement meta = Mcp.Value(result, "meta");
        if (Mcp.Value(meta, "truncated").ValueKind != JsonValueKind.True)
            return result;
        string exportId = Mcp.String(Mcp.Value(meta, "exportId"));
        int total = Number(meta, "totalLength");
        if (exportId.Length == 0 || total is < 1 or > 10000000)
            throw new InvalidOperationException("The MCP result returned an invalid or oversized export handle.");

        var combined = new StringBuilder();
        int offset = 0;
        while (true)
        {
            meta = Mcp.Value(result, "meta");
            string chunk = Mcp.String(Mcp.Value(result, "message"));
            if (Mcp.String(Mcp.Value(meta, "exportId")) != exportId || Number(meta, "offset") != offset ||
                Number(meta, "totalLength") != total || chunk.Length != Number(meta, "returned") ||
                chunk.Length == 0 || chunk.Length > total - offset)
                throw new InvalidOperationException("The paged MCP result returned inconsistent offsets or lengths.");
            combined.Append(chunk);
            offset += chunk.Length;
            if (Mcp.Value(meta, "eof").ValueKind == JsonValueKind.True)
            {
                if (offset != total) throw new InvalidOperationException("The MCP export ended before all pages were read.");
                break;
            }
            if (offset >= total || Number(meta, "nextOffset") != offset)
                throw new InvalidOperationException("The paged MCP result did not advance to the next expected offset.");
            result = await nextPage(exportId, offset);
        }
        try
        {
            using var document = JsonDocument.Parse(combined.ToString());
            return document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("The complete MCP export could not be parsed.", exception);
        }
    }

    private static int Number(JsonElement element, string property) =>
        Mcp.Value(element, property) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out int value) ? value : -1;
}
