using System.Text.Json;

namespace TiaAssist;

internal sealed class LlmAuthenticationException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;

    public static LlmAuthenticationException FromResponse(string body, bool tokenConfigured)
    {
        string code = "";
        try
        {
            using var document = JsonDocument.Parse(body);
            code = Mcp.String(Mcp.Value(Mcp.Value(document.RootElement, "error"), "code"));
        }
        catch (JsonException) { }

        return code switch
        {
            "invalid_api_key" => new("invalid_api_key", "The API provider rejected the API key. Replace it in Einstellungen → LLM-Verbindung and save."),
            "ip_not_authorized" => new("ip_not_authorized", "This IP address is not authorized by the configured API project or organization."),
            "missing_api_key" => MissingKey(),
            _ when !tokenConfigured => MissingKey(),
            _ => new("authentication_failed", "The API provider rejected the credentials (HTTP 401). Check the API key and project permissions.")
        };
    }

    private static LlmAuthenticationException MissingKey() =>
        new("missing_api_key", "No API key was accepted. Enter your API key in Einstellungen → LLM-Verbindung and save.");
}
