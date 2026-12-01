using System.Net;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using TiaAssist;

if (args.Contains("--desktop-dialog"))
{
    await DesktopDialogTest.Run();
    return;
}

string repository = AppContext.BaseDirectory;
while (!Directory.Exists(Path.Combine(repository, "PIA-Custom")))
    repository = Directory.GetParent(repository)?.FullName ?? throw new Exception("Repository not found.");
string sandbox = Path.Combine(Path.GetTempPath(), "tia-assist-tests-" + Guid.NewGuid().ToString("N"));
string profile = Path.Combine(sandbox, "profile");
string destination = Path.Combine(sandbox, "destination");
Directory.CreateDirectory(destination);
try
{
    var data = new LocalData(profile);
    var settings = new Settings(Model: "mock-model", ApiMode: "chat-completions");
    data.SaveSettings(settings, "fixture-token", false);
    Check(data.HasToken(settings), "The saved token must be available to the matching endpoint.");
    Check(!data.HasToken(settings with { ApiUrl = "https://example.test/v1" }), "A token must stay bound to the configured endpoint.");
    Check(!File.ReadAllText(Path.Combine(profile, "settings.json")).Contains("fixture-token"), "The settings file must not contain the token.");
    Check(!Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(profile, "token.bin"))).Contains("fixture-token"),
        "The credential file must not contain a clear-text token.");
    Check(LocalData.Endpoint(settings).AbsolutePath == "/v1/chat/completions", "The model endpoint must use Chat Completions.");

    string path = Path.Combine(sandbox, "Fixture.ap21");
    File.WriteAllText(path, "");
    var project = new Project(Guid.NewGuid(), LocalData.ValidateProject(path));
    var chat = new Chat(Guid.NewGuid(), project.Id, "Neuer Chat", DateTimeOffset.UtcNow);
    data.Change(state => { state.Projects.Add(project); state.Chats.Add(chat); return true; });
    using var mcp = new Mcp(repository);
    using var provider = new FakeProvider();
    using var http = new HttpClient(provider);
    var assistant = new Assistant(data, mcp, repository, http);
    Check(assistant.Capabilities().Any(entry => entry.Tools.Contains("CompilePlcSoftware")), "Capability descriptions must retain tool references.");
    Check((await assistant.ListModels(default)).SequenceEqual(["fixture-a", "fixture-z"]),
        "Model IDs must come from the configured API in a sorted, deduplicated list.");
    Check(ExcelExportIntent.IsRequested("Exportiere diese Übersicht als Excel-Datei.", []) &&
        ExcelExportIntent.IsRequested("Please create an Excel workbook from the table.", []) &&
        !ExcelExportIntent.IsRequested("Wie kann ich eine Tabelle als Excel exportieren?", []) &&
        !ExcelExportIntent.IsRequested("Bitte keine Excel-Datei erstellen.", []) &&
        !ExcelExportIntent.IsRequested("Zeige alle in Excel gepflegten IAS-Daten.", []),
        "The workbook tool must be available only for explicit export requests.");
    var pendingExport = new Turn(Guid.NewGuid(), "Exportiere die Übersicht als Excel-Datei.", "Which columns?", []);
    Check(ExcelExportIntent.IsRequested("Ja, bitte.", [pendingExport]) &&
          !ExcelExportIntent.IsRequested("Ja, bitte.", [pendingExport with { Steps = [new("ExportExcel", "", "", 0)] }]),
        "A direct confirmation may complete a pending export once.");
    var pendingCsv = pendingExport with { Question = "Exportiere die Übersicht.", Answer = "Excel oder CSV?" };
    Check(ExcelExportIntent.IsCsvRequested("Exportiere diese Excel-Tabelle als .csv.", []) &&
        !ExcelExportIntent.IsRequested("Exportiere diese Excel-Tabelle als .csv.", []) &&
        !ExcelExportIntent.IsCsvRequested("Wie kann ich als CSV exportieren?", []) &&
        !ExcelExportIntent.IsCsvRequested("Bitte keine CSV-Datei erstellen.", []) &&
        ExcelExportIntent.IsCsvRequested("CSV, bitte.", [pendingCsv]) &&
        !ExcelExportIntent.IsCsvRequested("CSV, bitte.", [pendingCsv with { Steps = [new("ExportCsv", "", "", 0)] }]),
        "Expose CSV for an explicit export or a pending format selection exactly once.");
    await CheckLibraryPaging();
    await CheckStationUsageFallback();
    CheckCrossReferenceProjection();
    provider.RejectKey = true;
    await CheckRejectedKey(async () => { await assistant.ListModels(default); });
    await CheckRejectedKey(() => assistant.Test(default));
    provider.RejectKey = false;
    await assistant.Test(default);
    var events = new List<string>();
    var first = await assistant.Reply(project, chat, "Explain the test fixture.", update =>
    {
        events.Add(JsonSerializer.Serialize(update));
        return Task.CompletedTask;
    }, default);
    Check(first.Answer == "fixture answer", "The assistant must return the model response.");
    Check(events.Any(update => update.Contains("delta") && update.Contains("fixture answer")), "The model stream must reach the chat.");
    Check(first.Steps.Count == 2 && first.Steps[0].Name == "Rules", "The selected knowledge and model exchange must be logged.");
    Check(first.KnowledgeDocuments is { Length: 0 } && first.Steps[^1].Request.Contains("Knowledge catalog") &&
        !first.Steps[^1].Request.Contains("Repository development rules") && !first.Steps[^1].Request.Contains("## Prüffall"),
        "A general request must send the catalog without the full Markdown files.");
    Check(first.Steps[^1].Usage == new ModelUsage(201, 96), "Read Chat Completions usage from the final usage-only stream chunk.");
    Check(!JsonSerializer.Serialize(first).Contains("fixture-token"), "The execution trace must mask the token.");
    for (int pass = 0; pass < 2; pass++)
    {
        data.Change(state =>
        {
            for (int i = 0; i < 10; i++)
                state.Turns[chat.Id].Add(new(Guid.NewGuid(), new string('x', 10000), "Earlier answer", []));
            return true;
        });
        var compacted = await assistant.Reply(project, chat, "Continue with the fixture.", _ => Task.CompletedTask, default);
        Check(compacted.Compacted, "Long conversations must support repeated compaction.");
    }
    data.MoveTo(destination);
    var restarted = new LocalData(profile);
    Check(restarted.Folder == destination && restarted.ReadSettings() == settings && restarted.HasToken(settings),
        "A restart must restore the moved settings and user token.");
    Check(restarted.Read(state => state.Turns[chat.Id].Count == 23 && state.Summaries[chat.Id].Through > 10),
        "Migration must retain the complete chat and its resumable summary.");
    Check(restarted.ReadLanguage() == "de" && restarted.SaveLanguage("en") == "en",
        "The default language must be German and permit switching to English.");
    restarted.SaveSettings(settings, null, false);
    var localized = new LocalData(profile);
    Check(localized.ReadLanguage() == "en" && localized.HasToken(settings) && localized.ReadSettings().Model == settings.Model,
        "Saving LLM settings must preserve the selected language across a restart.");

    var currentModel = settings with { Model = "gpt-6.2-sol", ApiMode = "auto" };
    Check(ResponsesProtocol.UseResponses(currentModel) &&
          !ResponsesProtocol.UseResponses(currentModel with { ApiUrl = "http://127.0.0.1:8000/v1" }) &&
          ResponsesProtocol.UseResponses(currentModel with { ApiUrl = "http://127.0.0.1:8000/v1", ApiMode = "responses" }),
        "Automatic mode must use Responses for OpenAI and preserve Chat Completions for compatible providers.");
    var schema = JsonSerializer.SerializeToElement(ResponsesProtocol.Build(currentModel,
        [new { role = "system", content = "Rules" }], [new
        {
            type = "function",
            function = new { name = "GetProjectStructure", description = "Read the workspace.", parameters = new { type = "object" } }
        }], stream: true));
    Check(schema.GetProperty("tools")[0].GetProperty("name").GetString() == "GetProjectStructure" &&
        !schema.GetProperty("tools")[0].GetProperty("strict").GetBoolean() &&
        schema.GetProperty("input")[0].GetProperty("role").GetString() == "developer",
        "The Responses API must receive a flat function schema and ordered developer instructions.");
    localized.SaveSettings(currentModel, null, false);
    Check(localized.HasToken(currentModel), "Switching API modes must preserve the saved token.");
    var responsesAssistant = new Assistant(localized, mcp, repository, http);
    await responsesAssistant.Test(default);
    var responsesChat = new Chat(Guid.NewGuid(), project.Id, Chat.NewTitle, DateTimeOffset.UtcNow);
    localized.Change(state => { state.Chats.Add(responsesChat); return true; });
    var activities = new List<string>();
    var streamed = await responsesAssistant.Reply(project, responsesChat, "Show the project structure.", update =>
    {
        var item = JsonSerializer.SerializeToElement(update);
        if (item.GetProperty("type").GetString() == "status") activities.Add(item.GetProperty("text").GetString()!);
        return Task.CompletedTask;
    }, default);
    Check(streamed.Answer == "fixture response after tool output" && provider.ResponsesCalls == 3 &&
        streamed.Steps.Any(step => step.Name == "GetProjectStructure" && step.Failed),
        "A streamed Responses tool call must pass through the existing MCP authorization and return its result by call ID.");
    Check(activities.SequenceEqual(["thinking", "GetProjectStructure", "thinking"]),
        "Report the tool's activity only until the model starts processing the tool result.");

    var tracking = new ToolRunProgress();
    for (int index = 0; index < 17; index++)
        Check(tracking.Observe("GetProjectStructure", JsonSerializer.Serialize(new { folder = "Station " + index }),
            """{"status":"report"}""", failed: false), "New station results must keep advancing beyond eight rounds.");
    Check(tracking.Observe("GetProjectStructure", """{"folder":"Station 18","maxDepth":2}""",
        """{"meta":{"timestamp":"2026-12-01T10:00:00Z"},"status":"report"}""", failed: false),
        "A new tool result must count as progress.");
    Check(!tracking.Observe("GetProjectStructure", """{"maxDepth":2,"folder":"Station 18"}""",
        """{"meta":{"timestamp":"2026-12-01T10:00:01Z"},"status":"report"}""", failed: false),
        "An identical result must not count as progress solely because the parameters were reordered or the timestamp changed.");
    Check(tracking.Observe("CheckLibraryUsage", """{"folder":"First"}""", """{"status":"libraryNotOpen"}""", failed: false) &&
        !tracking.Observe("CheckLibraryUsage", """{"folder":"Second"}""", """{"status":"libraryNotOpen"}""", failed: false),
        "Different guesses must not count as new progress when the same prerequisite is missing.");
    Check(tracking.Observe("GetPlcCallPaths", """{"maxDepth":2}""", """{"complete":false,"chains":[{"depth":2}]}""", failed: true) &&
        !tracking.Observe("GetPlcCallPaths", """{"maxDepth":3}""", """{"complete":false,"chains":[{"depth":2}],"issues":["new limit"]}""", failed: true) &&
        tracking.Observe("GetPlcCallPaths", """{"maxDepth":4}""", """{"complete":false,"chains":[{"depth":3}]}""", failed: true) &&
        !tracking.Observe("GetPlcCallPaths", "{}", """{"complete":false,"chains":[]}""", failed: true),
        "Usable partial chains advance the run, but repeated evidence and empty failures must not.");

    provider.RepeatUnavailableTool = true;
    var stalled = await responsesAssistant.Reply(project, responsesChat, "Test repeat detection.", _ => Task.CompletedTask, default);
    Check(stalled.Answer == "fixture stopped safely" && stalled.Steps.Count(step => step.Name == "GetProjectStructure") == 3 &&
        stalled.Steps.Any(step => step.Name == "Assistant progress" && step.Response.Contains("no new usable results")),
        "Automatic mode must summarize what is blocked when repeated requests fail to advance.");
    localized.SaveSettings(currentModel with { ToolRoundLimit = 2 }, null, false);
    var roundLimited = await responsesAssistant.Reply(project, responsesChat, "Test the configured limit.", _ => Task.CompletedTask, default);
    Check(roundLimited.Answer == "fixture stopped safely" && roundLimited.Steps.Count(step => step.Name == "GetProjectStructure") == 2 &&
        roundLimited.Steps.Any(step => step.Name == "Assistant progress" && step.Response.Contains("limit of 2")),
        "A positive limit must stop tool calls at the configured number and still return a final answer.");
    provider.RepeatUnavailableTool = false;
    provider.ForceWorkingCompaction = true;
    localized.SaveSettings(currentModel, null, false);
    var compactRun = await responsesAssistant.Reply(project, responsesChat, "Test active compaction.", _ => Task.CompletedTask, default);
    Check(compactRun.Answer == "fixture continued after compaction" && compactRun.Compacted &&
        compactRun.Steps.Any(step => step.Name == "Working context summary" && !step.Failed),
        "An in-progress turn must compact its accumulated evidence and continue when its context fills.");
    provider.ForceWorkingCompaction = false;

    var knowledge = new ChatKnowledge(repository, 40000);
    Check(knowledge.LoadFromTool("""{"documents":["../AGENTS"]}""").Status == "unknownDocument" &&
        knowledge.LoadFromTool("""{"documents":["one","two","three","four","five"]}""").Status == "invalidArguments" &&
        knowledge.Loaded.Count == 0, "Knowledge lookup must accept only a bounded list of catalog IDs.");
    Check(new ChatKnowledge(repository, 1000).Load([ChatKnowledge.LibraryUsage]).Status == "contextLimit",
        "Knowledge exceeding the context allowance must be reported explicitly.");
    Check(knowledge.Load(["PlcChangePreview"]).Documents.Single().Text.StartsWith("## 3. Vorschauen") &&
        knowledge.Load(["PlcChangePreview"]).Status == "alreadyLoaded", "Load the applicable preview rules only once.");
    var knowledgeChat = new Chat(Guid.NewGuid(), project.Id, Chat.NewTitle, DateTimeOffset.UtcNow);
    localized.Change(state => { state.Chats.Add(knowledgeChat); return true; });
    var usage = await responsesAssistant.Reply(project, knowledgeChat, "Sind überall Subcycle Bausteine aufgerufen?",
        _ => Task.CompletedTask, default);
    string[] usageDocuments = ["CheckLibraryUsage", "PiaIndustrialAppSuiteLibrary", "TiaPortalProjectConventions"];
    Check(usage.KnowledgeDocuments?.SequenceEqual(usageDocuments) == true &&
        usage.Steps[^1].Request.Contains("Selected knowledge for this task") &&
        !usage.Steps[^1].Request.Contains("Erstelle genau ein Excel-Blatt"), "An IAS usage question needs its workflow, IAS rules, and station glossary.");
    var followUp = await responsesAssistant.Reply(project, knowledgeChat, "Ja, genau.", _ => Task.CompletedTask, default);
    Check(followUp.KnowledgeDocuments?.SequenceEqual(usageDocuments) == true,
        "A confirmation in the same chat must keep the previous document selection.");
    var newTopic = await responsesAssistant.Reply(project, knowledgeChat, "Explain a VLAN.", _ => Task.CompletedTask, default);
    Check(newTopic.KnowledgeDocuments is { Length: 0 }, "A new topic must start with a fresh document selection.");
    var callPaths = await responsesAssistant.Reply(project, knowledgeChat,
        "Über welche Bausteine erreicht OB1 die Funktion FC_CheckPart?", _ => Task.CompletedTask, default);
    Check(callPaths.KnowledgeDocuments?.SequenceEqual([ChatKnowledge.TraceCallPaths]) == true &&
        callPaths.Steps[^1].Request.Contains("PIA-Custom/capabilities/TracePlcCallPaths.md"),
        "A generic call path request must receive the standalone guidance.");
    Check(ChatKnowledge.SelectInitial("Über welche Bausteine wird der Subcycle-FB aus OB1 aufgerufen?", false, null, false)
            .SequenceEqual([ChatKnowledge.LibraryUsage, ChatKnowledge.TraceCallPaths]) &&
        ChatKnowledge.SelectInitial("Wo wird der Subcycle-FB aus der Bibliothek aufgerufen?", false, null, false)
            .SequenceEqual([ChatKnowledge.LibraryUsage]) &&
        ChatKnowledge.SelectInitial("Welche IAS-Aufrufe gibt es?", false, null, false).SequenceEqual([ChatKnowledge.LibraryUsage]) &&
        ChatKnowledge.SelectInitial("Füge einen IAS-Aufruf ein.", false, null, false).Count() == 0,
        "IAS read requests always receive library usage guidance, with additional path guidance only for an explicit path question.");
    provider.RequestGraphKnowledge = true;
    var graph = await responsesAssistant.Reply(project, knowledgeChat, "Erkläre die Schrittkette.", _ => Task.CompletedTask, default);
    provider.RequestGraphKnowledge = false;
    Check(graph.Answer == "fixture GRAPH knowledge read" && graph.KnowledgeDocuments?.SequenceEqual(["WorkWithPlcGraph"]) == true &&
        graph.Steps.Any(step => step.Name == ChatKnowledge.LoadTool && !step.Failed) &&
        graph.Steps[^1].Usage == new ModelUsage(1100, 192),
        "The model must be able to request one catalog document mid-turn and report Responses usage.");
    if (args.Contains("--excel-integration"))
    {
        provider.ForceWorkingCompaction = false;
        string title = "TiaAssistExcelTest-" + Guid.NewGuid().ToString("N");
        provider.ExportTitle = title;
        var export = await responsesAssistant.Reply(project, responsesChat, "Exportiere diese Übersicht als Excel-Datei.", _ => Task.CompletedTask, default);
        var step = export.Steps.Single(item => item.Name == "ExportExcel");
        Check(!step.Failed, "The registered Excel tool must create a workbook without an active TIA connection.");
        using var output = JsonDocument.Parse(step.Response);
        string workbookPath = Path.GetFullPath(output.RootElement.GetProperty("path").GetString()!);
        string exportFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PIA-MCP", "Exports");
        Check(Path.GetDirectoryName(workbookPath) == exportFolder && Path.GetFileName(workbookPath).StartsWith(title, StringComparison.Ordinal) &&
            Path.GetExtension(workbookPath) == ".xlsx", "The integration test must create only its fixture file in the documented directory.");
        try
        {
            using var file = File.OpenRead(workbookPath);
            using var workbook = new ZipArchive(file, ZipArchiveMode.Read);
            Check(workbook.GetEntry("xl/worksheets/sheet1.xml") != null && export.Answer.Contains("fixture workbook created"),
                "The saved Excel workbook and the model's confirmation must both be present.");
        }
        finally { File.Delete(workbookPath); }
        Console.WriteLine("Passed: real PIA MCP workbook creation and chat confirmation without Openness.");
    }
    if (args.Contains("--csv-integration"))
    {
        provider.ForceWorkingCompaction = false;
        string title = "TiaAssistCsvTest-" + Guid.NewGuid().ToString("N");
        provider.ExportTitle = title;
        provider.ExportTool = "ExportCsv";
        var export = await responsesAssistant.Reply(project, responsesChat, "Exportiere diese Übersicht als CSV-Datei.", _ => Task.CompletedTask, default);
        var step = export.Steps.SingleOrDefault(item => item.Name == "ExportCsv")
            ?? throw new InvalidOperationException("CSV export was not invoked. " + export.Answer);
        Check(!step.Failed, "The registered CSV tool must create a file without an active TIA connection.");
        using var output = JsonDocument.Parse(step.Response);
        string csvPath = Path.GetFullPath(output.RootElement.GetProperty("path").GetString()!);
        string exportFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PIA-MCP", "Exports");
        Check(Path.GetDirectoryName(csvPath) == exportFolder && Path.GetFileName(csvPath).StartsWith(title, StringComparison.Ordinal) &&
            Path.GetExtension(csvPath) == ".csv", "The integration test must create its CSV fixture in the documented directory.");
        try
        {
            Check(File.ReadAllLines(csvPath).SequenceEqual(["Station,Status", "Fixture,OK"]) &&
                  export.Answer.Contains("fixture CSV created"), "The CSV must contain only the requested table.");
        }
        finally { File.Delete(csvPath); }
        Console.WriteLine("Passed: real PIA MCP CSV creation and chat confirmation without Openness.");
    }
    Console.WriteLine("Passed: targeted knowledge loading, token usage, tool continuation, working context compaction, MCP paging, authentication, and local persistence.");
}
finally
{
    string normalized = Path.GetFullPath(sandbox);
    string parent = Path.GetFullPath(Path.GetTempPath());
    if (normalized.StartsWith(parent, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(normalized).StartsWith("tia-assist-tests-"))
        Directory.Delete(normalized, recursive: true);
}

static void Check(bool success, string message)
{
    if (!success) throw new InvalidOperationException(message);
}

static async Task CheckStationUsageFallback()
{
    const string family = "Project/PIA IndustrialAppSuite MQTT";
    const string confirmedStation = "03 - Zone 1/10 - M0100 - Fixture";
    const string openStation = "03 - Zone 1/20 - M0200 - Fixture";
    const string stationCaller = confirmedStation + "/Station_Ias";
    const string wrapper = "Shared/FB_CylinderWrapper";
    const string subcycle = family + "/Features/Subcycle/FB_MqttEvaluateSubCycle";
    var fetched = new List<string>();
    const string prompt = "mache eine auflistung welche stationen welche IAS Bausteine bereits implementiert haben";
    Check(ChatKnowledge.SelectInitial(prompt, false, null, false).SequenceEqual([ChatKnowledge.LibraryUsage]) &&
        !IasStationUsage.IsRequest("Welche IAS Bausteine aus der globalen Bibliothek sind verwendet?"),
        "The station question must load library usage guidance while an explicit identity request keeps its original scope.");
    var selected = IasStationUsage.EmptyFolder(JsonSerializer.Serialize(new
    {
        status = "report", scope = "project", complete = true, entries = 0, folder = "Types/" + family
    }));
    Check(selected == "Types/" + family, "The fallback needs a confirmed, empty IAS project library folder.");
    var output = await IasStationUsage.Read(selected!, true, (name, args) =>
    {
        var request = JsonSerializer.SerializeToElement(args);
        fetched.Add(name);
        if (name == "GetProjectStructure")
        {
            var folders = Mcp.Value(request, "folder").ValueKind == JsonValueKind.Undefined
                ? new[] { new { path = family + "/Features", blocks = Array.Empty<string>() },
                    new { path = confirmedStation, blocks = Array.Empty<string>() }, new { path = openStation, blocks = Array.Empty<string>() } }
                : new[] { new { path = family + "/Features/Subcycle", blocks = new[] { "FB_MqttEvaluateSubCycle", "FC_MqttBuildSubcycle" } } };
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                status = "report", project = "Fixture", programs = new[] { new { softwarePath = "PLC", folders } }
            }));
        }
        Check(name == "GetPlcCallPaths" && Text(request, "blockPath") == subcycle && Text(request, "direction") == "callers" &&
              Mcp.Value(request, "stopFolders").GetArrayLength() == 2, "Read the exact Subcycle seed with both station folders.");
        return Task.FromResult(JsonSerializer.SerializeToElement(new
        {
            status = "report", complete = false, chains = new[] { new { links = new[]
            {
                new { callerPath = stationCaller, calleePath = wrapper, locations = new[] { "NW9" } },
                new { callerPath = wrapper, calleePath = subcycle, locations = new[] { "Program code" } }
            } } }
        }));
    }, default);
    Check(fetched.SequenceEqual(["GetProjectStructure", "GetProjectStructure", "GetPlcCallPaths"]) &&
        output != null && output.Contains("| Station | MachineState | Process | Subcycle") && output.Contains("Aufrufender FB") &&
        output.Contains("🟢 NW9 · `FB_CylinderWrapper` → `FB_MqttEvaluateSubCycle`") &&
        output.Contains("M0200 - Fixture | ⚪") && output.Contains("Referenzbibliothek") && output.Contains("`Station_Ias`"),
        "The report must include the verified indirect path, unknown stations, caller column, and separate missing identity evidence.");

    static string Text(JsonElement element, string property) => Mcp.String(Mcp.Value(element, property));
}

static async Task CheckLibraryPaging()
{
    var report = new
    {
        status = "report", entries = 53, complete = true,
        results = Enumerable.Range(1, 53).Select(number => new
        {
            entry = "IAS_" + number, projectInstanceFound = true,
            instances = new[]
            {
                new
                {
                    plc = "PLC_1", projectObject = "Block_" + number,
                    references = Enumerable.Range(1, 25).Select(network =>
                        new { caller = "FB_Station", callerPath = "PLC_1/Station", access = "Call", location = "Network " + network })
                }
            }
        })
    };
    string raw = JsonSerializer.Serialize(report);
    JsonElement Page(int offset)
    {
        int length = Math.Min(19000, raw.Length - offset);
        int nextOffset = offset + length;
        return JsonSerializer.SerializeToElement(new
        {
            message = raw.Substring(offset, length),
            meta = new { truncated = true, exportId = "fixture", offset, returned = length, totalLength = raw.Length, nextOffset, eof = nextOffset == raw.Length }
        });
    }

    int pages = 0;
    JsonElement complete = await PagedToolResult.ReadComplete(Page(0), (id, offset) =>
    {
        Check(id == "fixture" && offset == 19000 * (pages + 1), "Exports must follow the advertised offsets in order.");
        pages++;
        return Task.FromResult(Page(offset));
    });
    string compact = LibraryUsageResult.ForModel(complete, raw);
    using var document = JsonDocument.Parse(compact);
    var result = document.RootElement;
    Check(pages > 1 && compact.Length < raw.Length && complete.GetRawText() == raw &&
        result.GetProperty("results").GetArrayLength() == 53 &&
        result.GetProperty("callerPaths")[0].GetString() == "PLC_1/Station" &&
        result.GetProperty("results")[52].GetProperty("instances")[0].GetProperty("references")[0][5].GetInt32() == 25,
        "Library export paging must preserve every entry and summarize duplicate occurrences without JSON truncation.");
}

static void CheckCrossReferenceProjection()
{
    var report = new
    {
        complete = false, truncation = "An unread branch remains.", unreadBranches = new[] { "Station_18" },
        items = Enumerable.Range(1, 200).Select(index => new
        {
            sourceName = "FB_Process", sourcePath = "PLC_1/Library/Process", sourceHierarchy = "FB_Process",
            referenceName = "FB_Station", referencePath = "PLC_1/Zone_2/Station", referenceLocation = "Network " + index,
            referenceType = "UsedBy", access = "Call"
        })
    };
    var element = JsonSerializer.SerializeToElement(report);
    string raw = element.GetRawText();
    string compact = CrossReferenceResult.ForModel(element, raw);
    using var document = JsonDocument.Parse(compact);
    var result = document.RootElement;
    Check(CrossReferenceResult.IsIncomplete(element) && !result.GetProperty("complete").GetBoolean() &&
        compact.Length < raw.Length && result.GetProperty("rows").GetArrayLength() == 200 &&
        result.GetProperty("paths")[1].GetString() == "PLC_1/Zone_2/Station" &&
        result.GetProperty("rows")[199][6].GetString() == "Network 200" &&
        result.GetProperty("unreadBranches")[0].GetString() == "Station_18",
        "Cross-reference context must retain every row, exact locations, and incomplete coverage.");
}

static async Task CheckRejectedKey(Func<Task> request)
{
    try { await request(); }
    catch (LlmAuthenticationException error) when (error.Code == "invalid_api_key")
    {
        Check(error.Message.Contains("Replace it") && !error.Message.Contains("fixture-...-token"),
            "The authentication error must explain recovery without exposing provider-supplied key fragments.");
        return;
    }
    throw new InvalidOperationException("The rejected key must produce a specific authentication error.");
}

internal sealed class FakeProvider : HttpMessageHandler
{
    public bool RejectKey { get; set; }
    public int ResponsesCalls { get; private set; }
    public bool RepeatUnavailableTool { get; set; }
    public bool ForceWorkingCompaction { get; set; }
    public bool RequestGraphKnowledge { get; set; }
    public string? ExportTitle { get; set; }
    public string ExportTool { get; set; } = "ExportExcel";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Headers.Authorization?.Parameter != "fixture-token") throw new InvalidOperationException("The model token was not sent.");
        if (RejectKey)
            return new(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{"error":{"code":"invalid_api_key","message":"Incorrect key: fixture-...-token"}}""",
                    Encoding.UTF8, "application/json")
            };
        if (request.Method == HttpMethod.Get)
        {
            if (request.RequestUri?.AbsolutePath != "/v1/models")
                throw new InvalidOperationException("The model catalog request used the wrong endpoint.");
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"fixture-z"},{"id":"fixture-a"},{"id":"fixture-z"}]}""",
                    Encoding.UTF8, "application/json")
            };
        }
        string payload = await request.Content!.ReadAsStringAsync(cancellationToken);
        if (request.RequestUri?.AbsolutePath == "/v1/responses") return Respond(payload);
        var answer = payload.Contains("Summarize the conversation") ? "Stable conversation summary." : "fixture answer";
        if (payload.Contains("\"stream\":true"))
        {
            const string events = """
                data: {"choices":[{"delta":{"content":"fixture "},"finish_reason":null}]}

                data: {"choices":[{"delta":{"content":"answer"},"finish_reason":"stop"}],"fixture":"fixture-token"}

                data: {"choices":[],"usage":{"prompt_tokens":201,"prompt_tokens_details":{"cached_tokens":96}}}

                data: [DONE]
                """;
            return new(HttpStatusCode.OK) { Content = new StringContent(events, Encoding.UTF8, "text/event-stream") };
        }
        string reply = JsonSerializer.Serialize(new
        {
            fixture = "fixture-token",
            choices = new[] { new { message = new { role = "assistant", content = answer } } }
        });
        return new(HttpStatusCode.OK) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
    }

    private HttpResponseMessage Respond(string payload)
    {
        ResponsesCalls++;
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.GetProperty("model").GetString() != "gpt-6.2-sol" ||
            root.GetProperty("reasoning").GetProperty("effort").GetString() != "medium" ||
            root.GetProperty("store").GetBoolean())
            throw new InvalidOperationException("The selected model must use medium reasoning and stateless Responses requests.");
        if (!root.TryGetProperty("stream", out _))
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"OK"}]}]}""",
                    Encoding.UTF8, "application/json")
            };

        if (ExportTitle != null)
        {
            var input = root.GetProperty("input").EnumerateArray().ToArray();
            if (input.Length != 0 && Mcp.String(Mcp.Value(input[^1], "type")) == "function_call_output")
            {
                string result = Mcp.String(Mcp.Value(input[^1], "output"));
                using var toolResult = JsonDocument.Parse(result);
                if (Mcp.String(Mcp.Value(toolResult.RootElement, "status")) == "exported")
                    return Completed(new { type = "message", content = new[] { new { type = "output_text",
                        text = ExportTool == "ExportCsv" ? "fixture CSV created" : "fixture workbook created" } } });
                return Completed(new { type = "message", content = new[] { new { type = "output_text", text = result } } });
            }
            var tools = root.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("name").GetString())
                .Where(name => name is not ("LoadChatKnowledge" or "WaitForProjectConnection"));
            if (!tools.SequenceEqual([ExportTool]))
                throw new InvalidOperationException("The disconnected chat must offer only the explicitly requested export tool.");
            if (input.Count(item => Mcp.String(Mcp.Value(item, "content")).Contains("PIA-Custom/capabilities/ExportExcel.md")) != 1 ||
                input.Any(item => Mcp.String(Mcp.Value(item, "content")).Contains("PIA-Custom/capabilities/CheckLibraryUsage.md")))
                throw new InvalidOperationException("An export should load its guidance without unrelated project analysis documents.");
            return Completed(new
            {
                type = "function_call", call_id = "call_table_export", name = ExportTool,
                arguments = JsonSerializer.Serialize(new { title = ExportTitle, columns = new[] { "Station", "Status" }, rows = new[] { new[] { "Fixture", "OK" } } })
            });
        }
        if (RepeatUnavailableTool)
        {
            if (payload.Contains("Explain what is blocking progress"))
                return Completed(new { type = "message", content = new[] { new { type = "output_text", text = "fixture stopped safely" } } });
            return Completed(new { type = "function_call", call_id = "call_repeat_" + ResponsesCalls, name = "GetProjectStructure", arguments = "{}" });
        }
        if (ForceWorkingCompaction)
        {
            if (payload.Contains("Working notes for this request"))
                return Completed(new { type = "message", content = new[] { new { type = "output_text", text = "fixture continued after compaction" } } });
            return Completed(new
            {
                type = "function_call", call_id = "call_large", name = "GetProjectStructure",
                arguments = JsonSerializer.Serialize(new { folder = new string('x', 52000) })
            });
        }
        if (RequestGraphKnowledge)
        {
            var input = root.GetProperty("input").EnumerateArray().ToArray();
            if (Mcp.String(Mcp.Value(input[^1], "type")) == "function_call_output")
            {
                using var output = JsonDocument.Parse(input[^1].GetProperty("output").GetString()!);
                var loaded = output.RootElement.GetProperty("documents").EnumerateArray().Single();
                if (loaded.GetProperty("Id").GetString() != "WorkWithPlcGraph" ||
                    !loaded.GetProperty("Text").GetString()!.Contains("Initialschritte"))
                    throw new InvalidOperationException("The selected GRAPH instructions must reach the model in the tool result.");
                const string usageEvent = """
                    data: {"type":"response.completed","response":{"status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"fixture GRAPH knowledge read"}]}],"usage":{"input_tokens":1100,"input_tokens_details":{"cached_tokens":192}}}}

                    """;
                return new(HttpStatusCode.OK) { Content = new StringContent(usageEvent, Encoding.UTF8, "text/event-stream") };
            }
            if (!root.GetProperty("tools").EnumerateArray().Any(tool => tool.GetProperty("name").GetString() == ChatKnowledge.LoadTool))
                throw new InvalidOperationException("Expected the application knowledge lookup function.");
            return Completed(new { type = "function_call", call_id = "call_knowledge", name = ChatKnowledge.LoadTool,
                arguments = """{"documents":["WorkWithPlcGraph"]}""" });
        }

        string events = ResponsesCalls == 2 ? """
            data: {"type":"response.completed","response":{"status":"completed","output":[{"type":"reasoning","encrypted_content":"fixture-encrypted"},{"type":"function_call","call_id":"call_fixture","name":"GetProjectStructure","arguments":"{}"}]}}

            """ : """
            data: {"type":"response.output_text.delta","delta":"fixture response after tool output"}

            data: {"type":"response.completed","response":{"status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"fixture response after tool output"}]}]}}

            """;
        if (ResponsesCalls == 3)
        {
            var input = root.GetProperty("input").EnumerateArray().ToArray();
            if (input[^3].GetProperty("encrypted_content").GetString() != "fixture-encrypted" ||
                input[^2].GetProperty("call_id").GetString() != "call_fixture" ||
                input[^1].GetProperty("type").GetString() != "function_call_output" ||
                input[^1].GetProperty("call_id").GetString() != "call_fixture")
                throw new InvalidOperationException("Responses continuation must replay reasoning, the call, and the matching result in order.");
        }
        return new(HttpStatusCode.OK) { Content = new StringContent(events, Encoding.UTF8, "text/event-stream") };
    }

    private static HttpResponseMessage Completed(object output)
    {
        string payload = JsonSerializer.Serialize(new
        {
            type = "response.completed",
            response = new { status = "completed", output = new[] { output } }
        });
        return new(HttpStatusCode.OK)
        {
            Content = new StringContent("data: " + payload + "\n\n", Encoding.UTF8, "text/event-stream")
        };
    }
}
