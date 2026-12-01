using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text.Json;
using TiaAssist;

string repository = FindRepository();
string ui = Path.Combine(repository, "ui");
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = ui,
    WebRootPath = Path.Combine(ui, "wwwroot")
});
var data = new LocalData(Environment.GetEnvironmentVariable("TIA_ASSIST_PROFILE"));
using var mcp = new Mcp(repository);
using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(3) };
var assistant = new Assistant(data, mcp, repository, http);
var chatLocks = new ConcurrentDictionary<Guid, SemaphoreSlim>();
int port = int.TryParse(Environment.GetEnvironmentVariable("TIA_ASSIST_PORT"), out int selectedPort) ? selectedPort : 5348;
builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, port));
var app = builder.Build();

app.Use(async (context, next) =>
{
    if (context.Request.Host.Host != "127.0.0.1")
    {
        context.Response.StatusCode = 403;
        return;
    }
    if (context.Request.Path.StartsWithSegments("/api") && !HttpMethods.IsGet(context.Request.Method) &&
        (context.Request.Headers["X-Tia-Assist"] != "1" ||
         (context.Request.Headers.TryGetValue("Origin", out var origin) && origin != $"http://127.0.0.1:{port}")))
    {
        context.Response.StatusCode = 403;
        return;
    }
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    try { await next(); }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
    catch (Exception error) when (!context.Response.HasStarted)
    {
        context.Response.Clear();
        context.Response.StatusCode = error is KeyNotFoundException ? 404 : 400;
        await context.Response.WriteAsJsonAsync(new
        {
            error = error is IOException or UnauthorizedAccessException
                ? "The local file or process could not be accessed. Check its availability and permissions."
                : error.Message,
            code = (error as LlmAuthenticationException)?.Code
        });
    }
});

app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/logo", () => Results.File(Path.Combine(ui, "res", "images", "PIA_Logo_1C.jpg"), "image/jpeg"));

app.MapGet("/api/workspace", () => data.Read(state => new
{
    projects = state.Projects.Select(project => new
    {
        project.Id, project.Name, project.Path,
        chats = state.Chats.Where(chat => chat.ProjectId == project.Id && chat.TrashedAt == null).OrderByDescending(chat => chat.Updated),
        trashedChats = state.Chats.Where(chat => chat.ProjectId == project.Id && chat.TrashedAt != null).OrderByDescending(chat => chat.TrashedAt),
        connection = mcp.State(project.Id)
    }).ToArray()
}));
app.MapPost("/api/projects/pick", async (PickProject request, CancellationToken cancellation) =>
{
    Project? existing = request.ProjectId is { } id ? FindProject(id) : null;
    string? selection = await WindowsIntegration.Pick(false, existing?.Path ?? "", data.ReadLanguage());
    if (selection == null) return Results.Ok(new { canceled = true });
    string path = LocalData.ValidateProject(selection);
    if (existing != null && !string.Equals(existing.Path, path, StringComparison.OrdinalIgnoreCase))
        await mcp.Disconnect(existing.Id, cancellation);
    return Results.Ok(data.Change(state =>
    {
        var duplicate = state.Projects.FirstOrDefault(project => string.Equals(project.Path, path, StringComparison.OrdinalIgnoreCase));
        if (existing == null && duplicate != null) return duplicate;
        if (duplicate != null && duplicate.Id != existing?.Id)
            throw new InvalidOperationException("The selected file is already registered as another project.");
        var project = new Project(existing?.Id ?? Guid.NewGuid(), path);
        if (existing == null) state.Projects.Add(project);
        else state.Projects[state.Projects.FindIndex(item => item.Id == existing.Id)] = project;
        return project;
    }));
});
app.MapGet("/api/projects/{id:guid}/connection", (Guid id) => mcp.State(FindProject(id).Id));
app.MapPost("/api/projects/{id:guid}/connect", (Guid id, CancellationToken token) => mcp.Connect(FindProject(id), token));
app.MapPost("/api/projects/{id:guid}/disconnect", async (Guid id, CancellationToken token) =>
{
    await mcp.Disconnect(FindProject(id).Id, token);
    return mcp.State(id);
});
app.MapPost("/api/projects/{id:guid}/chats", (Guid id) =>
{
    _ = FindProject(id);
    return data.Change(state =>
    {
        var chat = new Chat(Guid.NewGuid(), id, Chat.NewTitle, DateTimeOffset.UtcNow);
        state.Chats.Add(chat);
        return chat;
    });
});
app.MapPost("/api/chats/{id:guid}/trash", (Guid id) => SetChatTrash(id, true));
app.MapPost("/api/chats/{id:guid}/restore", (Guid id) => SetChatTrash(id, false));
app.MapGet("/api/chats/{id:guid}", (Guid id) =>
{
    Project project = FindProject(FindChat(id).ProjectId);
    return data.Read(state => (state.Turns.GetValueOrDefault(id) ?? []).Select(turn => new
    {
        turn.Id, turn.Question, turn.Answer, turn.Compacted,
        waitingForConnection = string.Equals(turn.WaitingForProjectPath, project.Path, StringComparison.OrdinalIgnoreCase),
        steps = turn.Steps.Select(step => new
        {
            step.Name, step.DurationMs, step.Failed,
            response = step.Name is "PlanPlcGraphStepFlagActions" or "CompilePlcSoftware" ? step.Response : ""
        }).ToArray()
    }).ToArray());
});
app.MapGet("/api/chats/{id:guid}/turns/{turnId:guid}/steps/{index:int}", (Guid id, Guid turnId, int index) =>
{
    _ = FindChat(id);
    var steps = data.Read(state => state.Turns.GetValueOrDefault(id)?.SingleOrDefault(turn => turn.Id == turnId)?.Steps);
    return steps != null && index >= 0 && index < steps.Count ? Results.Ok(steps[index]) : Results.NotFound();
});
app.MapPost("/api/chats/{id:guid}/send", async (Guid id, SendMessage request, HttpContext context) =>
{
    if (request.ResumeTurnId == null && (string.IsNullOrWhiteSpace(request.Question) || request.Question.Length > 24000))
        throw new InvalidOperationException("Enter a message between 1 and 24,000 characters.");
    var gate = chatLocks.GetOrAdd(id, _ => new(1, 1));
    if (!await gate.WaitAsync(0)) throw new InvalidOperationException("This chat already has a running operation.");
    try
    {
        Chat chat = FindChat(id);
        Project project = FindProject(chat.ProjectId);
        Turn? interrupted = null;
        if (request.ResumeTurnId is { } turnId)
        {
            interrupted = data.Read(state => state.Turns.GetValueOrDefault(id)?.LastOrDefault());
            if (interrupted == null || interrupted.Id != turnId ||
                !string.Equals(interrupted.WaitingForProjectPath, project.Path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("This request is no longer waiting for the selected project connection.");
            if (mcp.State(project.Id).Status != "connected")
                throw new InvalidOperationException("Connect the selected project before continuing the request.");
        }
        context.Response.ContentType = "application/x-ndjson; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        await Progress(new { type = "status", text = "working" });
        await assistant.Reply(project, chat, interrupted?.Question ?? request.Question!, Progress, context.RequestAborted, interrupted);
        await Progress(new { type = "done" });
    }
    finally { gate.Release(); }

    async Task Progress(object message)
    {
        if (context.RequestAborted.IsCancellationRequested) return;
        string line = JsonSerializer.Serialize(message, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        try
        {
            await context.Response.WriteAsync(line + "\n", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
    }
});
app.MapPost("/api/chats/{id:guid}/apply/{turnId:guid}", async (Guid id, Guid turnId, CancellationToken token) =>
{
    var gate = chatLocks.GetOrAdd(id, _ => new(1, 1));
    if (!await gate.WaitAsync(0)) throw new InvalidOperationException("This chat already has a running operation.");
    try
    {
        Chat chat = FindChat(id);
        return await assistant.Apply(FindProject(chat.ProjectId), chat, turnId, token);
    }
    finally { gate.Release(); }
});
app.MapPost("/api/chats/{id:guid}/save/{turnId:guid}", async (Guid id, Guid turnId, CancellationToken token) =>
{
    var gate = chatLocks.GetOrAdd(id, _ => new(1, 1));
    if (!await gate.WaitAsync(0)) throw new InvalidOperationException("This chat already has a running operation.");
    try
    {
        Chat chat = FindChat(id);
        return await assistant.Save(FindProject(chat.ProjectId), chat, turnId, token);
    }
    finally { gate.Release(); }
});

app.MapGet("/api/settings", () => SettingsView());
app.MapGet("/api/settings/language", () => new { language = data.ReadLanguage() });
app.MapPost("/api/settings/language", (SaveLanguage request) => new { language = data.SaveLanguage(request.Language) });
app.MapPost("/api/settings", (SaveSettings request) =>
{
    data.SaveSettings(request.Settings, request.Token, request.RemoveToken);
    return SettingsView();
});
app.MapPost("/api/settings/test", async (CancellationToken token) =>
{
    await assistant.Test(token);
    return Results.Ok();
});
app.MapPost("/api/settings/models", (CancellationToken token) => assistant.ListModels(token));
app.MapPost("/api/settings/model", (SaveModel request) => data.SaveModel(request.Model, request.ReasoningEffort));
app.MapGet("/api/settings/location", () => new { folder = data.Folder });
app.MapPost("/api/settings/storage/pick", async () =>
{
    var folder = await WindowsIntegration.Pick(true, data.Folder, data.ReadLanguage());
    if (folder != null) data.MoveTo(folder);
    return new { folder = data.Folder };
});
app.MapPost("/api/settings/storage/open", () =>
{
    Process.Start(new ProcessStartInfo(data.Folder) { UseShellExecute = true });
    return Results.Ok();
});
app.MapPost("/api/settings/file/open", () =>
{
    Process.Start(new ProcessStartInfo(Path.Combine(data.Folder, "settings.json")) { UseShellExecute = true });
    return Results.Ok();
});
app.MapGet("/api/capabilities", () => assistant.Capabilities());
app.MapGet("/api/tools/{group}", (string group, CancellationToken token) =>
    mcp.Catalog(group == "standard", token));
app.MapGet("/api/about", () =>
{
    var assembly = Assembly.GetExecutingAssembly();
    return new
    {
        name = "TIA Assist",
        version = assembly.GetName().Version?.ToString(3),
        build = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        buildDate = File.GetLastWriteTimeUtc(assembly.Location),
        runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
        platform = System.Runtime.InteropServices.RuntimeInformation.OSDescription
    };
});

if (args.Contains("--open-browser", StringComparer.OrdinalIgnoreCase))
    app.Lifetime.ApplicationStarted.Register(() =>
        Process.Start(new ProcessStartInfo($"http://127.0.0.1:{port}") { UseShellExecute = true }));
app.Run();

Project FindProject(Guid id) => data.Read(state => state.Projects.SingleOrDefault(project => project.Id == id))
    ?? throw new KeyNotFoundException("The project was not found.");
Chat FindChat(Guid id) => data.Read(state => state.Chats.SingleOrDefault(chat => chat.Id == id && chat.TrashedAt == null))
    ?? throw new KeyNotFoundException("The chat was not found.");
async Task<Chat> SetChatTrash(Guid id, bool trash)
{
    var gate = chatLocks.GetOrAdd(id, _ => new(1, 1));
    if (!await gate.WaitAsync(0)) throw new InvalidOperationException("This chat already has a running operation.");
    try
    {
        return data.Change(state =>
        {
            int index = state.Chats.FindIndex(chat => chat.Id == id);
            if (index < 0) throw new KeyNotFoundException("The chat was not found.");
            var chat = state.Chats[index];
            chat = chat with { TrashedAt = trash ? chat.TrashedAt ?? DateTimeOffset.UtcNow : null };
            state.Chats[index] = chat;
            return chat;
        });
    }
    finally { gate.Release(); }
}
object SettingsView()
{
    try
    {
        var settings = data.ReadSettings();
        return new { settings, tokenConfigured = data.HasToken(settings), error = "" };
    }
    catch (Exception error) { return new { settings = new Settings(), tokenConfigured = false, error = error.Message }; }
}

static string FindRepository()
{
    foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        for (var directory = new DirectoryInfo(start); directory != null; directory = directory.Parent)
            if (Directory.Exists(Path.Combine(directory.FullName, "PIA-Custom")) &&
                File.Exists(Path.Combine(directory.FullName, "ui", "TiaAssist.csproj")))
                return directory.FullName;
    throw new DirectoryNotFoundException("Start TIA Assist from its ui folder in the PIA MCP repository.");
}

internal sealed record PickProject(Guid? ProjectId);
internal sealed record SendMessage(string? Question, Guid? ResumeTurnId = null);
internal sealed record SaveSettings(Settings Settings, string? Token, bool RemoveToken);
internal sealed record SaveLanguage(string Language);
internal sealed record SaveModel(string Model, string ReasoningEffort);
