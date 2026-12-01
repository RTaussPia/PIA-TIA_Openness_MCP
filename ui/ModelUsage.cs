using System.Text.Json;

namespace TiaAssist;

public sealed record ModelUsage(int InputTokens, int? CachedInputTokens)
{
    internal static ModelUsage? Read(JsonElement response, bool responses)
    {
        var usage = Mcp.Value(response, "usage");
        var input = Mcp.Value(usage, responses ? "input_tokens" : "prompt_tokens");
        if (input.ValueKind != JsonValueKind.Number || !input.TryGetInt32(out int inputTokens) || inputTokens < 0)
            return null;

        var details = Mcp.Value(usage, responses ? "input_tokens_details" : "prompt_tokens_details");
        var cached = Mcp.Value(details, "cached_tokens");
        int? cachedTokens = cached.ValueKind == JsonValueKind.Number && cached.TryGetInt32(out int value) &&
            value >= 0 && value <= inputTokens ? value : null;
        return new(inputTokens, cachedTokens);
    }
}
