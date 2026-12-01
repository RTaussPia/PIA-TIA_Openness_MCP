using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace TiaAssist;

internal static class ResponsesProtocol
{
    public static bool UseResponses(Settings settings) => settings.ApiMode == "responses" ||
        settings.ApiMode != "chat-completions" && LocalData.Endpoint(settings).Host == "api.openai.com";

    public static Dictionary<string, object> Build(Settings settings, List<object> messages, object[] tools, bool stream)
    {
        var body = new Dictionary<string, object>
        {
            ["model"] = settings.Model,
            ["input"] = messages.SelectMany(InputItems).ToArray(),
            ["store"] = false
        };
        if (stream) body["stream"] = true;
        if (tools.Length > 0)
        {
            body["tools"] = tools.Select(tool =>
            {
                var function = Mcp.Value(JsonSerializer.SerializeToElement(tool), "function");
                return new
                {
                    type = "function",
                    name = Mcp.String(Mcp.Value(function, "name")),
                    description = Mcp.String(Mcp.Value(function, "description")),
                    parameters = Mcp.Value(function, "parameters"),
                    strict = false
                };
            }).ToArray();
            body["parallel_tool_calls"] = false;
        }
        string effort = settings.ReasoningEffort;
        if (effort.Length == 0 && settings.Model.StartsWith("gpt-6.", StringComparison.OrdinalIgnoreCase))
            effort = "medium";
        if (effort.Length > 0) body["reasoning"] = new { effort };
        return body;
    }

    private static IEnumerable<object> InputItems(object message)
    {
        JsonElement element = message is JsonElement json ? json : JsonSerializer.SerializeToElement(message);
        JsonElement items = Mcp.Value(element, "response_items");
        if (items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray()) yield return item;
            yield break;
        }
        string role = Mcp.String(Mcp.Value(element, "role"));
        string content = Mcp.String(Mcp.Value(element, "content"));
        if (role == "tool")
        {
            yield return new { type = "function_call_output", call_id = Mcp.String(Mcp.Value(element, "tool_call_id")), output = content };
            yield break;
        }
        yield return new { role = role == "system" ? "developer" : role, content };
    }

    public static JsonElement ReadResponse(JsonElement response)
    {
        string status = Mcp.String(Mcp.Value(response, "status"));
        if (status.Length > 0 && status != "completed")
        {
            string reason = Mcp.String(Mcp.Value(Mcp.Value(response, "incomplete_details"), "reason"));
            string suffix = reason.Length > 0 ? $" ({reason})" : "";
            throw new InvalidOperationException($"The model response ended with status {status}{suffix}.");
        }
        JsonElement output = Mcp.Value(response, "output");
        if (output.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("The Responses API did not return an output array.");

        var text = new List<string>();
        var calls = new List<object>();
        foreach (var item in output.EnumerateArray())
        {
            string type = Mcp.String(Mcp.Value(item, "type"));
            if (type == "function_call")
            {
                string id = Mcp.String(Mcp.Value(item, "call_id"));
                string name = Mcp.String(Mcp.Value(item, "name"));
                if (id.Length == 0 || name.Length == 0)
                    throw new InvalidOperationException("The Responses API returned an incomplete tool call.");
                calls.Add(new { id, function = new { name, arguments = Mcp.String(Mcp.Value(item, "arguments")) } });
            }
            else if (type == "message" && Mcp.Value(item, "content") is { ValueKind: JsonValueKind.Array } parts)
            {
                foreach (var part in parts.EnumerateArray())
                {
                    string value = Mcp.String(Mcp.Value(part, "type")) switch
                    {
                        "output_text" => Mcp.String(Mcp.Value(part, "text")),
                        "refusal" => Mcp.String(Mcp.Value(part, "refusal")),
                        _ => ""
                    };
                    if (value.Length > 0) text.Add(value);
                }
            }
        }
        return JsonSerializer.SerializeToElement(new
        {
            role = "assistant",
            content = string.Join("\n", text),
            tool_calls = calls,
            response_items = output
        });
    }

    public static async Task<(JsonElement Message, string Raw, ModelUsage? Usage)> ReadStream(HttpResponseMessage reply,
        Func<string, Task>? progress, CancellationToken cancellation)
    {
        using var reader = new StreamReader(await reply.Content.ReadAsStreamAsync(cancellation));
        var text = new StringBuilder();
        var trace = new StringBuilder();
        var updates = Stopwatch.StartNew();
        while (await reader.ReadLineAsync(cancellation) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string value = line[5..].TrimStart();
            if (value == "[DONE]") break;
            trace.AppendLine(value);
            using var document = JsonDocument.Parse(value);
            var item = document.RootElement;
            string type = Mcp.String(Mcp.Value(item, "type"));
            if (type == "response.output_text.delta")
            {
                text.Append(Mcp.String(Mcp.Value(item, "delta")));
                if (progress != null && updates.ElapsedMilliseconds >= 80)
                {
                    await progress(text.ToString());
                    updates.Restart();
                }
            }
            else if (type is "response.completed" or "response.incomplete" or "response.failed")
            {
                var response = Mcp.Value(item, "response");
                var result = ReadResponse(response);
                if (progress != null && text.Length > 0) await progress(text.ToString());
                return (result, trace.ToString(), ModelUsage.Read(response, responses: true));
            }
            else if (type == "error")
            {
                throw new InvalidOperationException("The Responses API reported a streaming error.");
            }
        }
        throw new IOException("The Responses API stream ended before completion.");
    }
}
