using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TiaAssist;

public sealed record Connection(string Status, string Detail = "", string DetailCode = "");
public sealed record ToolInfo(string Name, string Description, JsonElement InputSchema);

public sealed class Mcp(string repository) : IDisposable
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, Session> sessions = new();
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, Connection> states = new();
    private static readonly Regex ProjectLine = new(@"^PID=(\d+) (?:project|sessionProject)=(.+)$");

    public Connection State(Guid id)
    {
        if (!states.TryGetValue(id, out var state)) return new("disconnected");
        if (state.Status != "connected") return state;
        try
        {
            if (sessions.TryGetValue(id, out var session) && !session.Client.Process.HasExited && MatchesWindow(session.Pid, session.Path))
                return state;
        }
        catch (InvalidOperationException) { }
        return new("disconnected");
    }

    public async Task<Connection> Connect(Project project, CancellationToken cancellation)
    {
        await gate.WaitAsync(cancellation);
        try
        {
            if (State(project.Id).Status == "connected") return State(project.Id);
            Clear(project.Id);
            states[project.Id] = new("connecting");
            RpcProcess? client = null;
            try
            {
                if (!project.Path.EndsWith(".ap21", StringComparison.OrdinalIgnoreCase)
                    && !project.Path.EndsWith(".als21", StringComparison.OrdinalIgnoreCase))
                    return states[project.Id] = new("action", DetailCode: "portalVersionRequired");
                LocalData.ValidateProject(project.Path);
                client = await RpcProcess.Start(CustomExecutable(), [], cancellation);
                JsonElement listing = await AwaitOpenness(client.Call("ListPortalProcessProjects", new { }, cancellation));
                JsonElement items = Value(listing, "items");
                if (items.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException("The MCP did not return a list of open TIA Portal projects.");
                string name = Path.GetFileNameWithoutExtension(project.Path);
                var candidates = items.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => ProjectLine.Match(item.GetString()!))
                    .Where(match => match.Success && string.Equals(match.Groups[2].Value, name, StringComparison.OrdinalIgnoreCase))
                    .Select(match => int.Parse(match.Groups[1].Value)).Distinct().ToArray();
                if (candidates.Length != 1 || !MatchesWindow(candidates[0], project.Path))
                    return states[project.Id] = new("action", DetailCode: "openPortalProject");
                JsonElement attached = await AwaitOpenness(client.Call("AttachToOpenProject", new { projectName = name }, cancellation));
                if (Value(Value(attached, "meta"), "success").ValueKind != JsonValueKind.True)
                    throw new InvalidOperationException("The MCP did not confirm the project connection.");
                sessions[project.Id] = new Session(client, candidates[0], project.Path);
                client = null;
                return states[project.Id] = new("connected");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                string detail = error.Message;
                return states[project.Id] = new("action", detail + " Check the TIA Portal window, Openness authorization and MCP installation, then retry.");
            }
            catch (OperationCanceledException)
            {
                states[project.Id] = new("disconnected");
                throw;
            }
            finally { client?.Dispose(); }
        }
        finally { gate.Release(); }

        async Task<JsonElement> AwaitOpenness(Task<JsonElement> operation)
        {
            if (await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(3), cancellation)) != operation &&
                !cancellation.IsCancellationRequested)
                states[project.Id] = new("authorization");
            return await operation;
        }
    }

    public async Task Disconnect(Guid project, CancellationToken cancellation)
    {
        await gate.WaitAsync(cancellation);
        try { Clear(project); }
        finally { gate.Release(); }
    }

    private void Clear(Guid project)
    {
        if (sessions.TryRemove(project, out var session)) session.Client.Dispose();
        states[project] = new("disconnected");
    }

    public async Task<IReadOnlyList<ToolInfo>> Catalog(bool standard, CancellationToken cancellation)
    {
        string exe = standard ? Path.Combine(repository, "runtime", "v21", "TiaMcpServer.exe") : CustomExecutable();
        using var client = await RpcProcess.Start(exe, standard ? ["--tia-major-version", "21", "--profile", "full"] : [], cancellation);
        return await client.Tools(cancellation);
    }

    public Task<JsonElement> ExportExcel(object arguments, CancellationToken cancellation) =>
        ExportTable("ExportExcel", arguments, cancellation);

    public Task<JsonElement> ExportCsv(object arguments, CancellationToken cancellation) =>
        ExportTable("ExportCsv", arguments, cancellation);

    private async Task<JsonElement> ExportTable(string tool, object arguments, CancellationToken cancellation)
    {
        using var client = await RpcProcess.Start(CustomExecutable(), [], cancellation);
        return await client.Call(tool, arguments, cancellation);
    }

    public async Task<IReadOnlyList<ToolInfo>> Available(Project project, CancellationToken cancellation)
    {
        await gate.WaitAsync(cancellation);
        try { return await Require(project).Client.Tools(cancellation); }
        finally { gate.Release(); }
    }

    public async Task<JsonElement> Call(Project project, string name, object arguments, CancellationToken cancellation)
    {
        await gate.WaitAsync(cancellation);
        try
        {
            var session = Require(project);
            try { return await session.Client.Call(name, arguments, cancellation); }
            catch (OperationCanceledException) { Clear(project.Id); throw; }
        }
        finally { gate.Release(); }
    }

    private Session Require(Project project)
    {
        if (sessions.TryGetValue(project.Id, out var session) && !session.Client.Process.HasExited
            && string.Equals(session.Path, project.Path, StringComparison.OrdinalIgnoreCase)
            && MatchesWindow(session.Pid, project.Path))
            return session;
        Clear(project.Id);
        throw new InvalidOperationException("The selected project's Openness connection could not be verified. Reconnect in the chat header.");
    }

    private static bool MatchesWindow(int pid, string path)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            string title = process.MainWindowTitle.Trim();
            string withoutExtension = Path.ChangeExtension(path, null);
            return title.Length != 0 && (TitleEndsInPath(title, path) || TitleEndsInPath(title, withoutExtension));
        }
        catch (ArgumentException) { return false; }
    }

    private static bool TitleEndsInPath(string title, string path) =>
        string.Equals(title, path, StringComparison.OrdinalIgnoreCase)
        || title.EndsWith(" -  " + path, StringComparison.OrdinalIgnoreCase)
        || title.EndsWith(" - " + path, StringComparison.OrdinalIgnoreCase);

    private string CustomExecutable()
    {
        string[] candidates = ["Release", "Debug"];
        return candidates.Select(configuration => new FileInfo(Path.Combine(repository, "PIA-Custom", "Server", "bin", configuration, "net48", "PiaTiaMcpServer.exe")))
            .Where(file => file.Exists).OrderByDescending(file => file.LastWriteTimeUtc).Select(file => file.FullName).FirstOrDefault()
            ?? throw new InvalidOperationException("Build PIA-Custom/Server/PiaTiaMcpServer.csproj before connecting.");
    }

    internal static JsonElement Value(JsonElement value, string name)
    {
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject())
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        return default;
    }

    internal static string String(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    public void Dispose()
    {
        foreach (var session in sessions.Values) session.Client.Dispose();
    }

    private sealed record Session(RpcProcess Client, int Pid, string Path);
}

internal sealed class RpcProcess : IDisposable
{
    internal Process Process { get; }
    private long nextId;
    private IReadOnlyList<ToolInfo>? tools;

    private RpcProcess(Process process) => Process = process;

    public static async Task<RpcProcess> Start(string executable, string[] arguments, CancellationToken cancellation)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        var process = Process.Start(start) ?? throw new IOException("Unable to start the TIA MCP process.");
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        var client = new RpcProcess(process);
        try
        {
            await client.Request("initialize", new { protocolVersion = "2024-11-05", capabilities = new { }, clientInfo = new { name = "TIA Assist", version = "0.1.0" } }, cancellation);
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    public async Task<IReadOnlyList<ToolInfo>> Tools(CancellationToken cancellation)
    {
        if (tools != null) return tools;
        var found = new List<ToolInfo>();
        string cursor = "";
        var seen = new HashSet<string>();
        do
        {
            var result = await Request("tools/list", cursor.Length == 0 ? new { } : new { cursor }, cancellation);
            foreach (var tool in result.GetProperty("tools").EnumerateArray())
                found.Add(new(Mcp.String(tool.GetProperty("name")), Mcp.String(Mcp.Value(tool, "description")), tool.GetProperty("inputSchema")));
            cursor = Mcp.String(Mcp.Value(result, "nextCursor"));
            if (cursor.Length > 0 && !seen.Add(cursor)) throw new IOException("The MCP tool catalog repeated a page.");
        }
        while (cursor.Length > 0);
        return tools = found;
    }

    public async Task<JsonElement> Call(string name, object arguments, CancellationToken cancellation)
    {
        var result = await Request("tools/call", new { name, arguments }, cancellation);
        var content = Mcp.Value(result, "content");
        var text = content.ValueKind == JsonValueKind.Array
            ? string.Join("\n", content.EnumerateArray().Select(item => Mcp.String(Mcp.Value(item, "text")))) : "";
        if (Mcp.Value(result, "isError").ValueKind == JsonValueKind.True)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(text) ? "The MCP tool failed." : text);
        var structured = Mcp.Value(result, "structuredContent");
        if (structured.ValueKind != JsonValueKind.Undefined) return structured;
        if (text.Length == 0) return result;
        try { using var document = JsonDocument.Parse(text); return document.RootElement.Clone(); }
        catch (JsonException) { return JsonSerializer.SerializeToElement(text); }
    }

    private async Task<JsonElement> Request(string method, object parameters, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        long id = ++nextId;
        string message = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });
        await Process.StandardInput.WriteLineAsync(message.AsMemory(), timeout.Token);
        while (await Process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
        {
            if (line.Length == 0 || !line.StartsWith('{')) continue;
            using var parsed = JsonDocument.Parse(line);
            var root = parsed.RootElement;
            var responseId = Mcp.Value(root, "id");
            if (responseId.ValueKind != JsonValueKind.Number || responseId.GetInt64() != id) continue;
            var error = Mcp.Value(root, "error");
            if (error.ValueKind == JsonValueKind.Object)
                throw new InvalidOperationException(Mcp.String(Mcp.Value(error, "message")));
            return root.GetProperty("result").Clone();
        }
        throw new IOException("The TIA MCP process exited before responding.");
    }

    public void Dispose()
    {
        try { if (!Process.HasExited) Process.Kill(); }
        catch (InvalidOperationException) { }
        finally { Process.Dispose(); }
    }
}
