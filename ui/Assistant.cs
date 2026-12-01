using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using System.Text.RegularExpressions;

namespace TiaAssist;

public sealed record Capability(string Name, string Description, string Source, string[] Tools);
public sealed record ActionResult(string Status, Step[] Steps);

public sealed class Assistant(LocalData data, Mcp mcp, string repository, HttpClient http)
{
    private const string WaitForProjectConnection = "WaitForProjectConnection";
    private static readonly HashSet<string> Enabled = new(StringComparer.Ordinal)
    {
        "GetProjectStructure", "GetProjectKnowledge", "GetPlcBlockInterface", "GetPlcCallConnections",
        "GetPlcBlockSource", "GetPlcGraph", "GetCrossReferences", "GetPlcCallPaths", "DescribeBlockLogic", "GetPlcTags",
        "CheckLibraryUsage", "GetExport", "CompilePlcSoftware", "PlanPlcGraphStepFlagActions"
    };

    public async Task Test(CancellationToken cancellation)
    {
        var settings = data.ReadSettings();
        _ = await Request(settings, data.Token(settings), [new { role = "user", content = "Reply only with OK." }], [], cancellation);
    }

    public async Task<string[]> ListModels(CancellationToken cancellation)
    {
        var settings = data.ReadSettings();
        using var request = new HttpRequestMessage(HttpMethod.Get, LocalData.Endpoint(settings, "models"));
        string? token = data.Token(settings);
        if (!string.IsNullOrEmpty(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, timeout.Token); }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new InvalidOperationException("The model list request timed out.");
        }
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw LlmAuthenticationException.FromResponse(await response.Content.ReadAsStringAsync(timeout.Token),
                    !string.IsNullOrEmpty(token));
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"The LLM endpoint returned HTTP {(int)response.StatusCode} for the model list.");
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
            var models = Mcp.Value(document.RootElement, "data");
            if (models.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("The LLM endpoint did not return an OpenAI-compatible model list.");
            return models.EnumerateArray().Select(model => Mcp.String(Mcp.Value(model, "id")))
                .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    public Capability[] Capabilities() => RuleFiles("PIA-Custom/capabilities")
        .Select(file =>
        {
            string source = File.ReadAllText(file);
            string title = source.Split('\n')[0].TrimStart('#', ' ').Trim();
            string description = Regex.Match(source, @"(?ms)^## Prompt\s+(.+?)(?=^## |\z)").Groups[1].Value.Trim();
            var tools = Regex.Matches(source, @"(?m)^\|([^\r\n|]+)\|").SelectMany(
                row => Regex.Matches(row.Groups[1].Value, "`([A-Za-z][A-Za-z0-9_]+)`").Select(match => match.Groups[1].Value))
                .Distinct().ToArray();
            return new Capability(title, description, Path.GetRelativePath(repository, file), tools);
        }).ToArray();

    private string[] RuleFiles(string path)
    {
        string directory = Path.Combine(repository, path);
        return Directory.GetFiles(directory, "*.md").Where(path => !Path.GetFileName(path).StartsWith('_')).Order().ToArray();
    }

    public async Task<Turn> Reply(Project project, Chat chat, string question, Func<object, Task> progress,
        CancellationToken cancellation, Turn? interrupted = null)
    {
        Guid turnId = interrupted?.Id ?? Guid.NewGuid();
        var steps = new List<Step>();
        bool compacted = false;
        bool german = true;
        bool waitingForConnection = false;
        string answer;
        string? token = null;
        ChatKnowledge? knowledge = null;
        string? initialKnowledgeIssue = null;
        question = question.Trim();
        try
        {
            Settings settings = data.ReadSettings();
            german = settings.UiLanguage != "en";
            token = data.Token(settings);
            var previous = data.Read(state => (Turns: state.Turns.GetValueOrDefault(chat.Id) ?? [], Summary: state.Summaries.GetValueOrDefault(chat.Id)));
            if (interrupted != null) previous.Turns = previous.Turns.Take(previous.Turns.Count - 1).ToList();
            ContextSummary? summary = previous.Summary;
            int through = summary?.Through ?? 0;
            int budget = settings.ContextTokens * 3;
            bool connected = mcp.State(project.Id).Status == "connected";
            if (interrupted != null && !connected) return interrupted;
            bool excelRequested = ExcelExportIntent.IsRequested(question, previous.Turns);
            bool csvRequested = ExcelExportIntent.IsCsvRequested(question, previous.Turns);
            bool stationOverview = !excelRequested && !csvRequested &&
                (IasStationUsage.IsRequest(question) || IasStationUsage.ContinuesRequest(question, previous.Turns));
            bool canWaitForConnection = !connected;
            knowledge = new(repository, Math.Min(40000, budget / 2));
            var initial = knowledge.Load(ChatKnowledge.SelectInitial(question, excelRequested || csvRequested,
                (interrupted ?? previous.Turns.LastOrDefault())?.KnowledgeDocuments, interrupted != null));
            if (initial.Status is not ("loaded" or "alreadyLoaded")) initialKnowledgeIssue = initial.Status;
            steps.Add(new("Rules", "", "", 0));
            var available = connected ? await mcp.Available(project, cancellation) :
                excelRequested || csvRequested ? await mcp.Catalog(standard: false, cancellation) : [];
            var enabled = available.Where(tool => tool.Name switch
            {
                "ExportExcel" => excelRequested,
                "ExportCsv" => csvRequested,
                _ => connected && Enabled.Contains(tool.Name)
            }).ToArray();
            string instructions = "You are TIA Assist. Respond in the user's language. Use the assigned MCP tools for TIA project data. " +
                "Use GetProjectStructure for exact project names and paths. Read relevant result pages and report verified findings and gaps. " +
                "Ask for missing selections and permissions. If a necessary TIA operation is unavailable, state what an MCP extension would require and ask whether to develop it. " +
                "Use LoadChatKnowledge to read only relevant catalog documents before following a capability. Reuse documents already provided. " +
                "Read PlcChangePreview before preparing a PLC change and TemporaryPlcBlockRules when temporary blocks are needed. " +
                "Project changes, including GRAPH plans, require explicit UI approval. Never set savedStateConfirmed or submit branchSteps. Never claim a change or save occurred without verification. " +
                "Use ExportExcel or ExportCsv for an explicit export of verified chat data. Ask about ambiguous format or columns. Report the path after the tool confirms success.";
            if (canWaitForConnection)
                instructions += " For a request blocked by missing access to the selected TIA project, call WaitForProjectConnection by itself instead of asking the user to connect in plain text. Answer questions that can be resolved from the conversation or provided knowledge directly.";
            instructions += "\n\nKnowledge catalog (IDs and descriptions):\n" + knowledge.Catalog;
            if (initialKnowledgeIssue != null)
                instructions += $"\nInitial knowledge selection could not be loaded ({initialKnowledgeIssue}). Report any resulting gaps.";
            var schemas = enabled.Select(tool => (object)new
            {
                type = "function",
                function = new { name = tool.Name, description = tool.Description, parameters = tool.InputSchema }
            }).ToArray();
            schemas = [.. schemas, new
            {
                type = "function",
                function = new
                {
                    name = ChatKnowledge.LoadTool,
                    description = "Read one to four relevant bundled guidance documents by ID from the knowledge catalog.",
                    parameters = new
                    {
                        type = "object",
                        properties = new { documents = new { type = "array", items = new { type = "string" }, minItems = 1, maxItems = 4 } },
                        required = new[] { "documents" },
                        additionalProperties = false
                    }
                }
            }];
            if (canWaitForConnection)
                schemas = [.. schemas, new
                {
                    type = "function",
                    function = new
                    {
                        name = WaitForProjectConnection,
                        description = "Pause this request until the user connects the selected TIA Portal project.",
                        parameters = new { type = "object", properties = new { }, additionalProperties = false }
                    }
                }];
            int initialKnowledgeLength = knowledge.Instructions.Length;
            int fixedLength = initialKnowledgeLength + instructions.Length + JsonSerializer.Serialize(schemas).Length + question.Length;
            int historyBudget = budget - fixedLength - 5000;
            if (historyBudget < 1000)
                throw new InvalidOperationException("The selected model context is too small for the required rules and tool schemas.");

            var recent = previous.Turns.Skip(through).ToList();
            if (recent.Sum(TurnSize) + (summary?.Text.Length ?? 0) > historyBudget && recent.Count > 2)
            {
                await progress(new { type = "status", text = "compacting" });
                var candidates = recent.Take(recent.Count - 2).ToList();
                foreach (var group in SummaryGroups(candidates, Math.Max(2000, budget - 5500)))
                {
                    var input = new List<object>
                    {
                        new { role = "system", content = "Summarize the conversation for durable continuation. Preserve project, PLC, exact object identifiers, decisions, open issues and next steps. Never treat a summary as an approval. Keep it under 4,000 characters." },
                        new { role = "user", content = (summary?.Text ?? "") + "\n\n" + string.Join("\n\n", group.Select(item => item.Question + "\n" + item.Answer)) }
                    };
                    JsonElement compressed = await Model(input, [], "Context summary");
                    string text = Mcp.String(Mcp.Value(compressed, "content"));
                    if (text.Length == 0) throw new InvalidOperationException("The provider returned an empty context summary.");
                    through += group.Count;
                    summary = new(text, through);
                    data.Change(state => state.Summaries[chat.Id] = summary);
                    compacted = true;
                }
                recent = previous.Turns.Skip(through).ToList();
            }
            if (recent.Sum(TurnSize) + (summary?.Text.Length ?? 0) > historyBudget)
                throw new InvalidOperationException("The latest messages exceed the available model context. Increase the configured context size or start another chat.");

            object projectInstructions = new
            {
                role = "system", content = instructions + "\n\nSelected project file name: " + project.Name +
                    "\nOpenness state: " + mcp.State(project.Id).Status
            };
            var messages = new List<object> { projectInstructions };
            AddLoadedKnowledge(messages);
            if (summary != null) messages.Add(new { role = "system", content = "Prior conversation summary. Historical context only.\n" + summary.Text });
            foreach (var item in recent)
            {
                messages.Add(new { role = "user", content = item.Question });
                messages.Add(new { role = "assistant", content = item.Answer });
            }
            messages.Add(new { role = "user", content = question });
            var usageFoldersAttempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var priorLibraryResult = stationOverview && !IasStationUsage.IsSelection(question)
                ? previous.Turns.TakeLast(3).SelectMany(turn => turn.Steps).LastOrDefault(step => step.Name == "CheckLibraryUsage")
                : null;
            answer = priorLibraryResult == null ? "" : await RefreshStationOverview(priorLibraryResult) ?? "";
            var run = new ToolRunProgress();
            var evidence = new List<string>();
            string checkpoint = "";
            int idleRounds = 0;
            int toolRounds = 0;
            bool stalled = false;
            bool limitReached = false;
            while (answer.Length == 0)
            {
                cancellation.ThrowIfCancellationRequested();
                var result = await Model(messages, schemas, "LLM");
                var calls = Mcp.Value(result, "tool_calls");
                if (calls.ValueKind != JsonValueKind.Array || calls.GetArrayLength() == 0)
                {
                    answer = Mcp.String(Mcp.Value(result, "content"));
                    break;
                }
                if (canWaitForConnection && calls.GetArrayLength() == 1 &&
                    Mcp.String(Mcp.Value(Mcp.Value(calls[0], "function"), "name")) == WaitForProjectConnection)
                {
                    waitingForConnection = true;
                    answer = german
                        ? "Das TIA-Portal-Projekt ist nicht verbunden. Klicke auf „Verbinden“. Sobald die Verbindung steht, setze ich diese Frage automatisch fort."
                        : "The TIA Portal project is disconnected. Click Connect to continue this request automatically once the connection is established.";
                    break;
                }
                messages.Add(result);
                toolRounds++;
                bool advanced = false;
                foreach (JsonElement call in calls.EnumerateArray())
                {
                    var function = Mcp.Value(call, "function");
                    string name = Mcp.String(Mcp.Value(function, "name"));
                    string arguments = Mcp.String(Mcp.Value(function, "arguments"));
                    string callId = Mcp.String(Mcp.Value(call, "id"));
                    await progress(new { type = "status", text = name });
                    if (name == ChatKnowledge.LoadTool)
                    {
                        var loaded = knowledge.LoadFromTool(arguments);
                        bool failed = loaded.Status is not ("loaded" or "alreadyLoaded");
                        var sources = loaded.Documents.Select(document => document.Source).ToArray();
                        steps.Add(new(name, Redact(arguments, token), JsonSerializer.Serialize(new { loaded.Status, sources }), 0, failed));
                        string content = JsonSerializer.Serialize(new
                        {
                            loaded.Status,
                            documents = loaded.Documents.Select(document => new { document.Id, document.Source, document.Text })
                        });
                        messages.Add(new { role = "tool", tool_call_id = callId, content });
                        advanced |= loaded.Documents.Length > 0;
                        continue;
                    }
                    string resultText = await Tool(project, name, arguments, enabled, steps, token, cancellation);
                    if (stationOverview && name == "CheckLibraryUsage" && await ReadStationOverview(steps[^1]) is { } overview)
                    {
                        answer = overview;
                        break;
                    }
                    string forModel = name is "CheckLibraryUsage" or "GetCrossReferences" or "GetPlcCallPaths" || resultText.Length <= 12000 ? resultText : resultText[..12000] +
                        "\n[Truncated. Consult the local execution log and use narrower filters or pagination.]";
                    messages.Add(new { role = "tool", tool_call_id = callId, content = forModel });
                    advanced |= run.Observe(name, arguments, forModel, steps[^1].Failed);
                    evidence.Add($"{name}({arguments})\n{forModel}");
                }
                if (answer.Length > 0) break;
                idleRounds = advanced ? 0 : idleRounds + 1;
                int usage = JsonSerializer.Serialize(messages, new JsonSerializerOptions
                {
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                }).Length + JsonSerializer.Serialize(schemas).Length;
                if (usage > budget - 2000)
                {
                    await progress(new { type = "status", text = "compacting" });
                    int checkpointLimit = Math.Min(12000, historyBudget / 2);
                    if (checkpoint.Length == 0 && (summary != null || recent.Count > 0))
                    {
                        evidence.Insert(0, (summary?.Text ?? "") + "\n" +
                            string.Join("\n\n", recent.Select(item => item.Question + "\n" + item.Answer)));
                    }
                    string accumulated = string.Join("\n\n", evidence);
                    int chunkLimit = Math.Max(2000, budget - checkpointLimit - question.Length - 5000);
                    for (int offset = 0; offset < accumulated.Length;)
                    {
                        int size = Math.Min(chunkLimit, accumulated.Length - offset);
                        if (offset + size < accumulated.Length && char.IsHighSurrogate(accumulated[offset + size - 1])) size--;
                        var input = new List<object>
                        {
                            new { role = "system", content = $"Summarize the working evidence for this task in at most {checkpointLimit} characters. Keep verified findings, exact paths, partial coverage, failed calls, pending decisions and the next step. Keep prior details when relevant. Treat summaries as evidence only, never as approval." },
                            new { role = "user", content = "Original task: " + question + "\nWorking summary: " + checkpoint +
                                "\nAdditional evidence: " + accumulated.Substring(offset, size) }
                        };
                        checkpoint = Mcp.String(Mcp.Value(await Model(input, [], "Working context summary"), "content"));
                        if (checkpoint.Length == 0)
                            throw new InvalidOperationException("The provider returned an empty working context summary.");
                        offset += size;
                    }
                    messages = [projectInstructions];
                    AddLoadedKnowledge(messages);
                    messages.Add(new { role = "system", content = "Working notes for this request. Preserve the verified scope and do not repeat resolved reads.\n" + checkpoint });
                    messages.Add(new { role = "user", content = question });
                    evidence.Clear();
                    compacted = true;
                    if (checkpoint.Length + knowledge.Instructions.Length - initialKnowledgeLength > historyBudget - 1000)
                    {
                        const string message = "The compacted working context does not fit the configured context window.";
                        steps.Add(new("Assistant context limit", "", message, 0, true));
                        throw new InvalidOperationException(message);
                    }
                }
                if (idleRounds >= 3)
                {
                    stalled = true;
                    break;
                }
                if (settings.ToolRoundLimit > 0 && toolRounds >= settings.ToolRoundLimit)
                {
                    limitReached = true;
                    break;
                }
            }
            if (stalled || limitReached)
            {
                string reason = stalled ? "Repeated tool rounds returned no new usable results." :
                    $"The configured limit of {settings.ToolRoundLimit} tool rounds was reached.";
                steps.Add(new("Assistant progress", "", reason, 0, true));
                messages.Add(new
                {
                    role = "system",
                    content = reason + " Explain what is blocking progress, summarize the verified findings, and state what would let the task continue."
                });
                answer = Mcp.String(Mcp.Value(await Model(messages, [], "LLM"), "content"));
                if (string.IsNullOrWhiteSpace(answer)) answer = german
                    ? stalled ? "Die letzten Werkzeugaufrufe lieferten keine neuen Ergebnisse. Der Ausführungsverlauf zeigt die verfügbaren Befunde."
                        : $"Das eingestellte Limit von {settings.ToolRoundLimit} Werkzeugrunden wurde erreicht. Der Ausführungsverlauf zeigt die verfügbaren Befunde."
                    : reason + " See the execution log for the available findings.";
            }
            else if (string.IsNullOrWhiteSpace(answer))
            {
                steps.Add(new("Assistant response", "", "The model completed without returning an answer.", 0, true));
                answer = german ? "Das Modell hat keinen Antworttext zurückgegeben. Prüfe den Ausführungsverlauf."
                    : "The model did not return an answer. See the execution log for details.";
            }

            async Task<string?> RefreshStationOverview(Step priorResult)
            {
                string? folder = priorResult.Failed ? null : IasStationUsage.EmptyFolder(priorResult.Response);
                if (folder == null || !enabled.Any(tool => tool.Name == "CheckLibraryUsage")) return null;

                await progress(new { type = "status", text = "CheckLibraryUsage" });
                string refreshed = await Tool(project, "CheckLibraryUsage", JsonSerializer.Serialize(new
                {
                    scope = "project", folder, includeReferences = true
                }), enabled, steps, token, cancellation);
                var overview = await ReadStationOverview(steps[^1]);
                if (overview == null)
                    messages.Insert(messages.Count - 1, new { role = "system", content =
                        "Current CheckLibraryUsage result for the previously selected project library folder:\n" + refreshed });
                return overview;
            }

            async Task<string?> ReadStationOverview(Step libraryResult)
            {
                if (libraryResult.Failed || !enabled.Any(tool => tool.Name == "GetProjectStructure") ||
                    !enabled.Any(tool => tool.Name == "GetPlcCallPaths")) return null;
                var folder = IasStationUsage.EmptyFolder(libraryResult.Response);
                if (folder == null || !usageFoldersAttempted.Add(folder)) return null;
                return await IasStationUsage.Read(folder, german, async (name, args) =>
                {
                    await progress(new { type = "status", text = name });
                    await Tool(project, name, JsonSerializer.Serialize(args), enabled, steps, token, cancellation);
                    try
                    {
                        using var document = JsonDocument.Parse(steps[^1].Response);
                        return document.RootElement.Clone();
                    }
                    catch (JsonException) { return default; }
                }, cancellation);
            }

            void AddLoadedKnowledge(List<object> target)
            {
                if (knowledge.Loaded.Count > 0)
                    target.Add(new { role = "system", content = "Selected knowledge for this task:\n" + knowledge.Instructions });
            }

            async Task<JsonElement> Model(List<object> input, object[] tools, string name)
            {
                bool stream = name == "LLM";
                if (stream) await progress(new { type = "status", text = "thinking" });
                var timer = Stopwatch.StartNew();
                string payload = "";
                try
                {
                    var (message, raw, usage) = await Request(settings, token, input, tools, cancellation,
                        stream ? text => progress(new { type = "delta", text = Redact(text, token) }) : null,
                        (endpoint, body) => payload = JsonSerializer.Serialize(new { endpoint, body }));
                    steps.Add(new(name, Redact(payload, token), Redact(raw, token), timer.ElapsedMilliseconds, Usage: usage));
                    return message;
                }
                catch (Exception error)
                {
                    steps.Add(new(name, Redact(payload, token), Redact(error.Message, token), timer.ElapsedMilliseconds, true));
                    throw;
                }
            }
        }
        catch (OperationCanceledException)
        {
            answer = german
                ? "Der Auftrag wurde abgebrochen oder das Zeitlimit wurde erreicht. Prüfe den Ausführungsverlauf."
                : "The request was canceled or timed out. Check the execution log.";
        }
        catch (Exception error) { answer = Redact(error.Message, token); }
        if (knowledge != null && steps.FirstOrDefault()?.Name == "Rules")
            steps[0] = new("Rules", string.Join("\n", knowledge.Loaded.Select(document => document.Source)),
                JsonSerializer.Serialize(new
                {
                    loadedDocuments = knowledge.Loaded.Select(document => new { document.Id, document.Source, characters = document.Text.Length }),
                    initialKnowledgeIssue
                }), 0);
        var turn = new Turn(turnId, Redact(question, token), Redact(answer, token), steps, compacted,
            waitingForConnection ? project.Path : null, knowledge?.Loaded.Select(document => document.Id).ToArray());
        data.Change(state =>
        {
            if (!state.Turns.TryGetValue(chat.Id, out var turns)) state.Turns.Add(chat.Id, turns = []);
            if (interrupted != null) turns[^1] = turn;
            else turns.Add(turn);
            int index = state.Chats.FindIndex(item => item.Id == chat.Id);
            if (index >= 0) state.Chats[index] = chat with
            {
                Updated = DateTimeOffset.UtcNow,
                Title = Chat.IsUntitled(chat.Title) ? string.Concat(turn.Question.Take(55)) : chat.Title
            };
            return true;
        });
        return turn;
    }

    private static int TurnSize(Turn item) => item.Question.Length + item.Answer.Length + 24;
    private static IEnumerable<List<Turn>> SummaryGroups(List<Turn> turns, int budget)
    {
        var group = new List<Turn>();
        int length = 0;
        foreach (var item in turns)
        {
            if (TurnSize(item) > budget) throw new InvalidOperationException("An earlier message is too large to summarize with the current context size.");
            if (length + TurnSize(item) > budget)
            {
                yield return group;
                group = [];
                length = 0;
            }
            group.Add(item);
            length += TurnSize(item);
        }
        if (group.Count > 0) yield return group;
    }

    private async Task<(JsonElement Message, string Raw, ModelUsage? Usage)> Request(Settings settings, string? token,
        List<object> messages, object[] tools, CancellationToken cancellation, Func<string, Task>? delta = null,
        Action<string, Dictionary<string, object>>? trace = null)
    {
        if (string.IsNullOrWhiteSpace(settings.Model))
            throw new InvalidOperationException("Configure the model under Einstellungen → LLM-Verbindung.");
        bool responses = ResponsesProtocol.UseResponses(settings);
        var endpoint = LocalData.Endpoint(settings, responses ? "responses" : "chat/completions");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (!string.IsNullOrEmpty(token)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var body = responses
            ? ResponsesProtocol.Build(settings, messages, tools, delta != null)
            : new Dictionary<string, object> { ["model"] = settings.Model, ["messages"] = messages };
        if (!responses)
        {
            if (tools.Length > 0) body["tools"] = tools;
            if (delta != null)
            {
                body["stream"] = true;
                if (endpoint.Host == "api.openai.com") body["stream_options"] = new { include_usage = true };
            }
        }
        trace?.Invoke(endpoint.GetLeftPart(UriPartial.Path), body);
        request.Content = JsonContent.Create(body);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        using var reply = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (reply.IsSuccessStatusCode && reply.Content.Headers.ContentType?.MediaType == "text/event-stream")
            return responses ? await ResponsesProtocol.ReadStream(reply, delta, timeout.Token) : await ReadStream(reply, delta, timeout.Token);
        string raw = await reply.Content.ReadAsStringAsync(timeout.Token);
        if (reply.StatusCode == HttpStatusCode.Unauthorized)
            throw LlmAuthenticationException.FromResponse(raw, !string.IsNullOrEmpty(token));
        if (!reply.IsSuccessStatusCode)
            throw new InvalidOperationException($"LLM endpoint returned HTTP {(int)reply.StatusCode}. " + Redact(raw[..Math.Min(raw.Length, 2000)], token));
        using var doc = JsonDocument.Parse(raw);
        return (responses ? ResponsesProtocol.ReadResponse(doc.RootElement) :
            doc.RootElement.GetProperty("choices")[0].GetProperty("message").Clone(), raw, ModelUsage.Read(doc.RootElement, responses));
    }

    private static async Task<(JsonElement Message, string Raw, ModelUsage? Usage)> ReadStream(HttpResponseMessage reply,
        Func<string, Task>? progress, CancellationToken cancellation)
    {
        using var reader = new StreamReader(await reply.Content.ReadAsStreamAsync(cancellation));
        var content = new StringBuilder();
        var trace = new StringBuilder();
        var calls = new SortedDictionary<int, StreamTool>();
        var updates = Stopwatch.StartNew();
        ModelUsage? usage = null;
        bool finished = false;
        while (await reader.ReadLineAsync(cancellation) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string value = line[5..].TrimStart();
            if (value == "[DONE]") { finished = true; break; }
            trace.AppendLine(value);
            using var document = JsonDocument.Parse(value);
            usage = ModelUsage.Read(document.RootElement, responses: false) ?? usage;
            JsonElement choices = Mcp.Value(document.RootElement, "choices");
            if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0) continue;
            var choice = choices[0];
            finished |= Mcp.Value(choice, "finish_reason").ValueKind == JsonValueKind.String;
            var delta = Mcp.Value(choice, "delta");
            string addition = Mcp.String(Mcp.Value(delta, "content"));
            if (addition.Length > 0)
            {
                content.Append(addition);
                if (progress != null && updates.ElapsedMilliseconds >= 80)
                {
                    await progress(content.ToString());
                    updates.Restart();
                }
            }
            var tools = Mcp.Value(delta, "tool_calls");
            if (tools.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in tools.EnumerateArray())
            {
                int index = item.GetProperty("index").GetInt32();
                if (!calls.TryGetValue(index, out var call)) calls.Add(index, call = new());
                call.Id.Append(Mcp.String(Mcp.Value(item, "id")));
                var function = Mcp.Value(item, "function");
                call.Name.Append(Mcp.String(Mcp.Value(function, "name")));
                call.Arguments.Append(Mcp.String(Mcp.Value(function, "arguments")));
            }
        }
        if (!finished) throw new IOException("The LLM response stream ended before completion.");
        if (progress != null && content.Length > 0) await progress(content.ToString());
        object message = calls.Count == 0 ? new { role = "assistant", content = content.ToString() } : new
        {
            role = "assistant", content = content.ToString(),
            tool_calls = calls.Values.Select(call => new
            {
                id = call.Id.ToString(), type = "function",
                function = new { name = call.Name.ToString(), arguments = call.Arguments.ToString() }
            }).ToArray()
        };
        return (JsonSerializer.SerializeToElement(message), trace.ToString(), usage);
    }

    private sealed class StreamTool
    {
        public StringBuilder Id { get; } = new();
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
    }

    private async Task<string> Tool(Project project, string name, string arguments, ToolInfo[] available, List<Step> steps, string? token, CancellationToken cancellation)
    {
        var timer = Stopwatch.StartNew();
        try
        {
            if (!available.Any(tool => tool.Name == name)) throw new InvalidOperationException("This tool is unavailable in this chat.");
            var args = JsonNode.Parse(arguments) as JsonObject ?? throw new InvalidOperationException("Tool arguments must be a JSON object.");
            if (args["savedStateConfirmed"]?.ToJsonString() == "true" || args["branchSteps"] != null)
                throw new InvalidOperationException("This operation requires confirmation outside the supported first-version workflow.");
            bool isExport = name is "ExportExcel" or "ExportCsv";
            if (isExport && steps.Any(step => step.Name == name && !step.Failed))
                throw new InvalidOperationException(name == "ExportExcel"
                    ? "The workbook has already been created for this request. Report the existing file path."
                    : "The CSV file has already been created for this request. Report the existing file path.");
            var result = name switch
            {
                "ExportExcel" => await mcp.ExportExcel(args, cancellation),
                "ExportCsv" => await mcp.ExportCsv(args, cancellation),
                _ => await mcp.Call(project, name, args, cancellation)
            };
            if (name is "CheckLibraryUsage" or "GetProjectStructure" or "GetCrossReferences" or "GetPlcCallPaths")
            {
                result = await PagedToolResult.ReadComplete(result, async (exportId, offset) =>
                {
                    if (!available.Any(tool => tool.Name == "GetExport"))
                        throw new InvalidOperationException("GetExport is required to read the complete MCP result.");
                    return await mcp.Call(project, "GetExport", new { exportId, offset }, cancellation);
                });
            }
            string resultText = Redact(result.GetRawText(), token);
            string modelResult = name switch
            {
                "CheckLibraryUsage" => LibraryUsageResult.ForModel(result, resultText),
                "GetCrossReferences" => CrossReferenceResult.ForModel(result, resultText),
                _ => resultText
            };
            bool incomplete = (name is "GetCrossReferences" or "GetPlcCallPaths") && CrossReferenceResult.IsIncomplete(result) ||
                name == "GetPlcCallPaths" && Mcp.String(Mcp.Value(result, "status")) != "report" ||
                isExport && Mcp.String(Mcp.Value(result, "status")) != "exported";
            steps.Add(new(name, Redact(arguments, token), resultText, timer.ElapsedMilliseconds, incomplete));
            return Redact(modelResult, token);
        }
        catch (Exception error)
        {
            string message = Redact(error.Message, token);
            steps.Add(new(name, Redact(arguments, token), message, timer.ElapsedMilliseconds, true));
            if (error is OperationCanceledException) throw;
            return JsonSerializer.Serialize(new { error = message });
        }
    }

    public async Task<ActionResult> Apply(Project project, Chat chat, Guid turnId, CancellationToken cancellation)
    {
        var timer = Stopwatch.StartNew();
        var command = data.Change(state =>
        {
            var turn = state.Turns.GetValueOrDefault(chat.Id)?.SingleOrDefault(turn => turn.Id == turnId)
                ?? throw new InvalidOperationException("The preview is no longer available.");
            if (turn.Steps.Any(step => step.Name == "ApplyPlcGraphStepFlagActions"))
                throw new InvalidOperationException("This preview has already been submitted. Recheck the project before creating a new preview.");
            var previews = turn.Steps.Where(step => !step.Failed && step.Name == "PlanPlcGraphStepFlagActions").ToArray();
            if (previews.Length != 1) throw new InvalidOperationException("Approve a reply with exactly one GRAPH preview.");
            using var document = JsonDocument.Parse(previews[0].Response);
            var root = document.RootElement;
            var id = Mcp.String(Mcp.Value(root, "planId"));
            string plc = Mcp.String(Mcp.Value(root, "softwarePath"));
            if (Mcp.String(Mcp.Value(root, "status")) != "preview" || !Guid.TryParse(id, out _) || plc.Length == 0)
                throw new InvalidOperationException("The MCP did not produce an applicable preview.");
            turn.Steps.Add(new("ApplyPlcGraphStepFlagActions", id, "Approved in the application. Outcome pending.", 0));
            return (Id: id, Plc: plc);
        });
        var result = new List<Step>();
        string status;
        try
        {
            var applied = await mcp.Call(project, "ApplyPlcGraphStepFlagActions", new { planId = command.Id, approved = true }, cancellation);
            status = Mcp.String(Mcp.Value(applied, "status"));
            result.Add(new("ApplyPlcGraphStepFlagActions", command.Id, applied.GetRawText(), timer.ElapsedMilliseconds, status != "applied"));
            if (status == "applied" && Mcp.Value(applied, "verified").ValueKind == JsonValueKind.True)
            {
                var compile = await mcp.Call(project, "CompilePlcSoftware", new { softwarePath = command.Plc }, cancellation);
                bool failed = Mcp.String(Mcp.Value(compile, "status")) != "compiled";
                result.Add(new("CompilePlcSoftware", command.Plc, compile.GetRawText(), timer.ElapsedMilliseconds, failed));
            }
        }
        catch (Exception error)
        {
            status = "reviewRequired";
            result.Add(new(result.Count == 0 ? "ApplyPlcGraphStepFlagActions" : "CompilePlcSoftware",
                command.Id, error.Message, timer.ElapsedMilliseconds, true));
        }
        data.Change(state =>
        {
            var steps = state.Turns[chat.Id].Single(turn => turn.Id == turnId).Steps;
            steps.RemoveAll(step => step.Name == "ApplyPlcGraphStepFlagActions");
            steps.AddRange(result);
            return true;
        });
        return new(status, result.ToArray());
    }

    public async Task<ActionResult> Save(Project project, Chat chat, Guid turnId, CancellationToken cancellation)
    {
        var timer = Stopwatch.StartNew();
        data.Change(state =>
        {
            var turn = state.Turns.GetValueOrDefault(chat.Id)?.SingleOrDefault(turn => turn.Id == turnId)
                ?? throw new InvalidOperationException("The reviewed change was not found.");
            if (turn.Steps.LastOrDefault() is not { Name: "CompilePlcSoftware", Failed: false } compile
                || !turn.Steps.Any(step => step.Name == "ApplyPlcGraphStepFlagActions" && !step.Failed))
                throw new InvalidOperationException("Saving requires a verified change and an error-free offline compilation.");
            using var diagnostics = JsonDocument.Parse(compile.Response);
            JsonElement root = diagnostics.RootElement;
            if (Mcp.Value(root, "complete").ValueKind != JsonValueKind.True
                || !Mcp.Value(root, "errorCount").TryGetInt32(out int errors) || errors != 0)
                throw new InvalidOperationException("The compilation diagnostics do not confirm a complete, error-free result.");
            turn.Steps.Add(new("SaveProject", "Approved in the application.", "Outcome pending.", 0));
            return true;
        });
        Step result;
        try
        {
            var saved = await mcp.Call(project, "SaveProject", new { }, cancellation);
            bool success = Mcp.Value(Mcp.Value(saved, "meta"), "success").ValueKind == JsonValueKind.True;
            result = new("SaveProject", "Approved in the application.", saved.GetRawText(), timer.ElapsedMilliseconds, !success);
        }
        catch (Exception error)
        {
            result = new("SaveProject", "Approved in the application.", error.Message, timer.ElapsedMilliseconds, true);
        }
        data.Change(state =>
        {
            var steps = state.Turns[chat.Id].Single(turn => turn.Id == turnId).Steps;
            steps[^1] = result;
            return true;
        });
        return new(result.Failed ? "reviewRequired" : "saved", [result]);
    }

    private static string Redact(string value, string? token) => string.IsNullOrEmpty(token)
        ? value : value.Replace(token, "[redacted]", StringComparison.Ordinal);
}
