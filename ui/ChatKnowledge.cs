using System.Text.Json;
using System.Text.RegularExpressions;

namespace TiaAssist;

internal sealed class ChatKnowledge
{
    public const string LoadTool = "LoadChatKnowledge";
    public const string LibraryUsage = "CheckLibraryUsage";
    public const string TraceCallPaths = "TracePlcCallPaths";
    public const string TableExport = "ExportExcel";
    private const string IasLibrary = "PiaIndustrialAppSuiteLibrary";
    private const string ProjectConventions = "TiaPortalProjectConventions";
    private const string LibraryUsageGuidance = "For a library-usage report, use its confirmed scope and results before repeating the query. If it asks for a folder, a library, save approval, or a decision, ask the user instead of guessing. " +
        "When a selected library folder has zero entries, state that it provides no library identity evidence. Continue an already requested read-only station overview using confirmed PLC code and label it as such. Ask for the missing reference for an identity check. Ask before switching library folders. " +
        "For a station usage report, use the library report and station tree first, then call GetPlcCallPaths in the callers direction for each relevant PLC block. Pass the confirmed station paths in stopFolders. Use full paths to assign positive calls to stations, keep declarations separate, and identify the station caller and all intermediate blocks. Mark unverified station usage as open. Use GetPlcCallConnections (LAD/FBD) or DescribeBlockLogic (SCL) for a targeted inspection if needed.";

    private static readonly Dictionary<string, string> Descriptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AddLibraryBlock"] = "Transfer a versioned type or master copy from an IAS, project, or global library.",
        [LibraryUsage] = "Find used or missing IAS, Process, Subcycle, MachineState, or library blocks by station and caller.",
        ["CompilePlcSoftware"] = "Compile offline PLC software and report diagnostics.",
        ["CopyPlcStationsAndObjects"] = "Duplicate and rename PLC stations, FBs, DBs, UDTs, or sequencers.",
        ["CreateIasRuntimeDataBlocks"] = "Create shared IAS RuntimeData, RuntimeBuffer, and RuntimeSettings DBs.",
        ["CreateMqttRuntimeCall"] = "Wire FB_MqttRuntime, IAS Kommunikationsbaustein, or MQTT main connection.",
        ["CreateProcessCalls"] = "Add Process timing and part data for one or multiple parts.",
        ["CreateSensorDataCalls"] = "Send a sensor value (Sensorwert, Sensordaten) on an interval or value change.",
        ["CreateSubcycleCalls"] = "Record Subcycle or Subtakt timing for an operation, robot job, or movement.",
        [TableExport] = "Export a chat table to Excel or CSV.",
        [TraceCallPaths] = "Trace direct or indirect calls between arbitrary PLC blocks in either direction, optionally stopping at exact blocks or folders.",
        ["WorkWithPlcGraph"] = "Read GRAPH sequencers (Schrittketten) or preview direct step actions.",
        [IasLibrary] = "IAS library version, feature meanings, and when each station type needs a feature.",
        [ProjectConventions] = "PIA aliases, PLC folders, modules, control circuits, and stations.",
        ["TemporaryPlcBlockRules"] = "Rules for guarded temporary PLC blocks, offline verification, and cleanup.",
        ["PlcChangePreview"] = "TIA preview rules for names, language, comments, open inputs, and variable attributes."
    };

    private static readonly Regex UsageSubject = new(
        @"\b(?:ias|piaias|piaoptimum|optimum|subcycle\w*|process\w*|prozess\w*|machinestate\w*|maschinenzust\w*|bibliothek\w*|projektbibliothek\w*|librar(?:y|ies))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex UsageAction = new(
        @"\b(?:verwend\w*|verwendungsstell\w*|aufgerufen|fehlen|fehlt|used|usage|called|missing)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex IasSubject = new(
        @"\b(?:ias|piaias|industrial\s*app\s*suite|appsuite|optimum|piaoptimum|subcycle\w*|machinestate\w*|prozessbaustein\w*|(?:fb|fc)_mqtt\w*|fb_piaias\w*)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex CallInventoryIntent = new(
        @"\b(?:aufruf\w*|calls?|implementiert|implemented|eingebunden|integriert|vorhanden|present)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ChangeIntent = new(
        @"\b(?:füge|einfügen|hinzufügen|instanziiere|instanziieren|anlegen|erstelle|ergänze|sende|send|create|insert|add|remove|delete|modify|ersetze|lösche)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex CallPathIntent = new(
        @"\b(?:aufrufkette\w*|aufrufpfad\w*|call chains?|call paths?|who calls|what calls|wer ruft|welche bausteine ruft|über welche bausteine)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex CallerIntent = new(
        @"\b(?:wo wird .{1,160} aufgerufen|where is .{1,160} called)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FollowUp = new(
        @"^(?:(?:ja|yes)(?:\s*[,]?\s*(?:bitte|please|genau|mach das(?: bitte)?))?|genau|correct|weiter(?:machen)?|fortfahren|continue|go ahead|freigegeben|use that)[.!?]*$|^(?:und|and)\s+(?:bei|für|in|for|what about)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly string repository;
    private readonly int characterLimit;
    private readonly Dictionary<string, Entry> catalog = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Document> loaded = new(StringComparer.OrdinalIgnoreCase);

    public ChatKnowledge(string repository, int characterLimit)
    {
        this.repository = repository;
        this.characterLimit = characterLimit;
        foreach (string folder in new[] { "capabilities", "knowledge" })
        {
            string directory = Path.Combine(repository, "PIA-Custom", folder);
            foreach (string file in Directory.EnumerateFiles(directory, "*.md").Order(StringComparer.OrdinalIgnoreCase))
            {
                string id = Path.GetFileNameWithoutExtension(file);
                if (id.StartsWith('_') || IsRedirected(file)) continue;
                string description = Descriptions.GetValueOrDefault(id) ?? Regex.Replace(id, "(?<=[a-z])(?=[A-Z])", " ");
                catalog.Add(id, new(Path.GetRelativePath(repository, file).Replace('\\', '/'), description));
            }
        }
        catalog.Add("PlcChangePreview", new("PIA-Custom/AGENTS.md", Descriptions["PlcChangePreview"]));
    }

    public string Catalog => string.Join("\n", catalog.Select(item => $"{item.Key}: {item.Value.Description}"));
    public IReadOnlyCollection<Document> Loaded => loaded.Values;
    public string Instructions => string.Join("\n\n", loaded.Values.Select(document => $"{document.Source}\n{document.Text}"));

    public static IEnumerable<string> SelectInitial(string question, bool exportRequested, string[]? previous, bool resuming)
    {
        var ids = new List<string>();
        if (exportRequested) ids.Add(TableExport);
        bool asksForCallPath = CallPathIntent.IsMatch(question);
        bool asksForCaller = CallerIntent.IsMatch(question);
        bool asksForUsage = UsageAction.IsMatch(question);
        bool asksForChange = ChangeIntent.IsMatch(question);
        bool asksForIasUsage = !asksForChange && IasSubject.IsMatch(question) &&
            (asksForUsage || CallInventoryIntent.IsMatch(question) || asksForCallPath || asksForCaller);
        if (asksForIasUsage || IasStationUsage.IsRequest(question) || !asksForCallPath && !asksForChange && asksForUsage && UsageSubject.IsMatch(question))
            ids.Add(LibraryUsage);
        if (asksForCallPath || !ids.Contains(LibraryUsage) && asksForCaller) ids.Add(TraceCallPaths);
        if (previous != null && (resuming || ids.Count == 0 && FollowUp.IsMatch(question))) ids.AddRange(previous);
        return ids.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    public LoadResult LoadFromTool(string arguments)
    {
        try
        {
            using var input = JsonDocument.Parse(arguments);
            var ids = Mcp.Value(input.RootElement, "documents");
            if (ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() is < 1 or > 4 ||
                ids.EnumerateArray().Any(id => id.ValueKind != JsonValueKind.String))
                return new("invalidArguments", []);
            return Load(ids.EnumerateArray().Select(id => id.GetString()!));
        }
        catch (JsonException) { return new("invalidArguments", []); }
    }

    public LoadResult Load(IEnumerable<string> ids)
    {
        var requested = ids.ToList();
        if (requested.Contains(LibraryUsage, StringComparer.OrdinalIgnoreCase))
            requested.AddRange([IasLibrary, ProjectConventions]);
        if (requested.Any(id => !catalog.ContainsKey(id))) return new("unknownDocument", []);

        var additions = new List<Document>();
        int remaining = characterLimit - loaded.Values.Sum(document => document.Size);
        try
        {
            foreach (string id in requested.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (loaded.ContainsKey(id)) continue;
                var entry = catalog[id];
                string path = Path.Combine(repository, entry.Source);
                if (IsRedirected(path)) return new("documentUnavailable", []);
                if (new FileInfo(path).Length > remaining * 4L) return new("contextLimit", []);
                string text = File.ReadAllText(path);
                if (id.Equals(LibraryUsage, StringComparison.OrdinalIgnoreCase)) text += "\n\n" + LibraryUsageGuidance;
                if (id.Equals("PlcChangePreview", StringComparison.OrdinalIgnoreCase))
                {
                    int start = text.IndexOf("## 3. Vorschauen", StringComparison.Ordinal);
                    if (start < 0) return new("documentUnavailable", []);
                    text = text[start..];
                }
                var document = new Document(id, entry.Source, text);
                remaining -= document.Size;
                if (remaining < 0) return new("contextLimit", []);
                additions.Add(document);
            }
        }
        catch (IOException) { return new("documentUnavailable", []); }
        catch (UnauthorizedAccessException) { return new("documentUnavailable", []); }

        foreach (var document in additions) loaded.Add(document.Id, document);
        return new(additions.Count > 0 ? "loaded" : "alreadyLoaded", additions.ToArray());
    }

    private static bool IsRedirected(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private sealed record Entry(string Source, string Description);
    internal sealed record Document(string Id, string Source, string Text)
    {
        public int Size => Source.Length + Text.Length + 3;
    }
    internal sealed record LoadResult(string Status, Document[] Documents);
}
