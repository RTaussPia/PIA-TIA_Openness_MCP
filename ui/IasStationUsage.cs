using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TiaAssist;

internal static class IasStationUsage
{
    private static readonly string[] Features = ["MachineState", "Process", "Subcycle", "Sensor", "Measurement", "Logging", "Alarming"];
    private const RegexOptions MatchOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Suite = new(@"\b(?:ias|piaias|industrial\s*app\s*suite|appsuite|piaoptimum)\b", MatchOptions);
    private static readonly Regex Inventory = new(@"\b(?:station(?:en|s)?|funktionen|features|bausteine|blocks|aufrufe|calls)\b", MatchOptions);
    private static readonly Regex ReadIntent = new(@"\b(?:welche|which|list|auflist\w*|übersicht|overview|nachweis\w*)\b", MatchOptions);
    private static readonly Regex ScopedOrWrite = new(@"\b(?:zone\s*\d|nur|only|global\w*|projektbibliothek|version\w*|speicher\w*|änder\w*|füge|einfügen|export\w*|delete|remove|add|write|aufrufkette\w*|aufrufpfad\w*|call paths?|call chains?)\b", MatchOptions);
    private static readonly Regex SpecificFeature = new(@"\b(?:subcycle\w*|machinestate\w*|maschine[n]?zust\w*|prozess\w*|process|sensor\w*|measurement|logging|alarming|runtime|(?:fb|fc)_mqtt\w*)\b", MatchOptions);
    private static readonly Regex Selection = new(@"^\s*(?:variante|option)\s+\d+\b", MatchOptions);
    private static readonly Regex Continuation = new(@"^\s*(?:ja(?:\s*,?\s*(?:bitte|genau))?|yes(?:\s*,?\s*please)?|weiter|continue|die aufrufe)\s*[.!?]*$", MatchOptions);
    private static readonly Regex StationName = new(@"^(?:(?:\d+\s*[-–]\s*)?)(?:ST|[MHA])\s*\d{2,}(?:_[A-Z0-9]+)*(?=\s|[-–]|$)", MatchOptions);
    private static readonly Regex Ordinal = new(@"^\d+\s*[-–]\s*");
    private static readonly Regex Network = new(@"\bNW\s*\d+\b", MatchOptions);
    private const int MaxSubjects = 32;

    internal static bool IsRequest(string question) => Suite.IsMatch(question) && Inventory.IsMatch(question) &&
        ReadIntent.IsMatch(question) && !ScopedOrWrite.IsMatch(question) && !SpecificFeature.IsMatch(question);

    internal static bool IsSelection(string question) => Selection.IsMatch(question);

    internal static bool ContinuesRequest(string question, IReadOnlyList<Turn> previous) =>
        (IsSelection(question) || Continuation.IsMatch(question)) && previous.TakeLast(3).Any(turn => IsRequest(turn.Question));

    internal static string? EmptyFolder(string response)
    {
        try
        {
            using var document = JsonDocument.Parse(response);
            var report = document.RootElement;
            if (Text(report, "status") != "report" || Text(report, "scope") != "project" ||
                Mcp.Value(report, "complete").ValueKind != JsonValueKind.True ||
                Mcp.Value(report, "entries") is not { ValueKind: JsonValueKind.Number } entries || entries.GetInt32() != 0) return null;
            string path = Text(report, "folder");
            int slash = path.IndexOf('/');
            return slash < 0 || !Suite.IsMatch(Name(path)) ? null : path;
        }
        catch (JsonException) { return null; }
    }

    internal static async Task<string?> Read(string emptyFolder, bool german, Func<string, object, Task<JsonElement>> call,
        CancellationToken cancellation)
    {
        string selectedFamily = emptyFolder[(emptyFolder.IndexOf('/') + 1)..];
        var tree = await call("GetProjectStructure", new { maxDepth = 4, includeBlocks = false });
        if (Text(tree, "status") != "report") return null;
        var stations = new List<Station>();
        var subjects = new List<Subject>();
        var scannedFamilies = new List<(string Plc, string Path)>();
        bool selectedFamilyFound = false;
        foreach (var plc in Rows(tree, "programs"))
        {
            string softwarePath = Text(plc, "softwarePath");
            if (softwarePath.Length == 0) continue;
            var paths = Rows(plc, "folders").Select(folder => Text(folder, "path")).Where(path => path.Length > 0).ToArray();
            var stationPaths = paths.Where(path => StationName.IsMatch(Name(path))).ToArray();
            stations.AddRange(stationPaths.Where(path => !stationPaths.Any(child => Under(child, path))).Select(path => new Station(softwarePath, path)));
            var families = paths.Where(path => path.EndsWith("/Features", Comparison) &&
                Name(Parent(path)).Equals(Name(selectedFamily), Comparison)).Select(Parent).Distinct(PathComparer);
            foreach (string family in families)
            {
                cancellation.ThrowIfCancellationRequested();
                var blocks = await call("GetProjectStructure", new { softwarePath, folder = family, maxDepth = 3, includeBlocks = true });
                if (Text(blocks, "status") != "report") continue;
                scannedFamilies.Add((softwarePath, family));
                if (family.Equals(selectedFamily, Comparison)) selectedFamilyFound = true;
                foreach (var folder in Rows(blocks, "programs").SelectMany(program => Rows(program, "folders")))
                foreach (string name in Rows(folder, "blocks").Select(Mcp.String))
                {
                    string path = Text(folder, "path");
                    string? feature = Classify(family, path, name);
                    if (feature != null) subjects.Add(new Subject(softwarePath, path + "/" + name, feature));
                }
            }
        }
        if (!selectedFamilyFound || stations.Count == 0 || subjects.Count == 0) return null;

        var hits = new HashSet<Hit>();
        var outside = new HashSet<Hit>();
        var uniqueSubjects = subjects.Distinct().OrderBy(subject => subject.Feature == "Subcycle" ? 0 : 1).ToArray();
        int checkedSubjects = 0;
        foreach (var subject in uniqueSubjects.Take(MaxSubjects))
        {
            cancellation.ThrowIfCancellationRequested();
            var onPlc = stations.Where(station => station.Plc.Equals(subject.Plc, Comparison)).ToArray();
            var chains = await call("GetPlcCallPaths", new
            {
                softwarePath = subject.Plc, blockPath = subject.Path, direction = "callers", maxDepth = 3,
                stopFolders = onPlc.Select(station => station.Path).Take(64).ToArray()
            });
            if (Text(chains, "status") != "report") continue;
            checkedSubjects++;
            foreach (var chain in Rows(chains, "chains"))
            {
                var links = Rows(chain, "links").ToArray();
                if (links.Length == 0 || !Text(links[^1], "calleePath").Equals(subject.Path, Comparison)) continue;
                string caller = Text(links[0], "callerPath");
                var station = onPlc.FirstOrDefault(candidate => Under(caller, candidate.Path));
                var evidence = Links(links);
                if (evidence.Length == 0) continue;
                if (station != null) hits.Add(new(station, subject.Feature, caller, evidence));
                else if (caller.Length > 0 && !caller.StartsWith("+++", StringComparison.Ordinal))
                    outside.Add(new(new(subject.Plc, Parent(caller)), subject.Feature, caller, evidence));
            }
        }
        if (checkedSubjects == 0) return null;
        return Render(german, Text(tree, "project"), emptyFolder, stations, scannedFamilies, hits, outside, checkedSubjects, uniqueSubjects.Length);
    }

    private static string? Classify(string family, string folder, string block)
    {
        if (block.Equals("FB_MqttRuntime", Comparison)) return "Runtime";
        string prefix = family + "/Features/";
        if (!folder.StartsWith(prefix, Comparison)) return null;
        string feature = folder[prefix.Length..].Split('/')[0];
        return feature switch
        {
            "MachineState" when block.StartsWith("FB_MqttBuildMachineState", Comparison) || block.StartsWith("FC_MqttSendMachineState", Comparison) => feature,
            "Process" when block.StartsWith("FB_MqttEvaluateProcess", Comparison) => feature,
            "Subcycle" when block.StartsWith("FB_MqttEvaluateSubCycle", Comparison) => feature,
            "Alarming" when block.StartsWith("FB_MqttProDiag", Comparison) => feature,
            "Logging" when block.StartsWith("FC_MqttSendLog", Comparison) => feature,
            "Measurement" when block.StartsWith("FC_MqttSendMeasurement", Comparison) => feature,
            "Sensor" when block.StartsWith("FC_MqttSendSensor", Comparison) => feature,
            _ => null
        };
    }

    private static string Links(JsonElement[] links)
    {
        var names = links.Select(link => Text(link, "calleePath")).ToArray();
        if (names.Any(string.IsNullOrEmpty) || links.Skip(1).Where((link, index) => !Text(link, "callerPath").Equals(names[index], Comparison)).Any())
            return "";
        var networks = Rows(links[0], "locations").SelectMany(location => Network.Matches(Mcp.String(location)).Select(match => match.Value))
            .Distinct().ToArray();
        return (networks.Length == 0 ? "" : string.Join(", ", networks) + " · ") + string.Join(" → ", names.Select(path => Code(Name(path))));
    }

    private static string Render(bool german, string project, string folder, List<Station> stations, List<(string Plc, string Path)> scannedFamilies, HashSet<Hit> hits,
        HashSet<Hit> outside, int checkedSubjects, int subjects)
    {
        var text = new StringBuilder();
        text.AppendLine(german ? $"## IAS-Aufrufe je Station in {Code(project)}" : $"## IAS calls by station in {Code(project)}").AppendLine();
        text.AppendLine(german
            ? $"Belege aus dem SPS-Code. Die Bibliotheksprüfung für {Code(folder)} lieferte null Einträge. Für einen Typ- und Versionsnachweis benötige ich die Referenzbibliothek."
            : $"Evidence from the PLC code. The library lookup for {Code(folder)} yielded zero entries. A reference library is needed to verify type and version identity.").AppendLine();
        text.AppendLine(german
            ? $"🟢 Aufruf belegt · ⚪ Im geprüften Umfang offen. Für {checkedSubjects} von {subjects} ermittelten Einstiegspunkten liegt ein MCP-Bericht vor."
            : $"🟢 Call confirmed · ⚪ Open in the inspected scope. The MCP returned a report for {checkedSubjects} of {subjects} identified entry points.").AppendLine();
        var byStation = hits.ToLookup(hit => hit.Station);
        foreach (var area in stations.Distinct().OrderBy(station => station.Plc, PathComparer).ThenBy(station => station.Path, PathComparer)
            .GroupBy(station => (station.Plc, Parent(station.Path))))
        {
            string group = string.Join(" → ", area.Key.Item2.Split('/').Select(segment => Cell(Ordinal.Replace(segment, ""))).Where(segment => segment.Length > 0));
            text.AppendLine($"### {Code(area.Key.Plc)}{(group.Length == 0 ? "" : " · " + group)}").AppendLine();
            text.AppendLine("| Station | " + string.Join(" | ", Features) + (german ? " | Aufrufender FB |" : " | Calling block |"));
            text.AppendLine("|" + string.Concat(Enumerable.Repeat(" --- |", Features.Length + 2)));
            foreach (var station in area)
            {
                var stationHits = byStation[station].OrderBy(hit => hit.Caller, PathComparer).ThenBy(hit => hit.Evidence, StringComparer.Ordinal).ToArray();
                string[] cells = Features.Select(feature =>
                {
                    var evidence = stationHits.Where(hit => hit.Feature == feature).Select(hit => hit.Evidence).Distinct().ToArray();
                    return evidence.Length == 0 ? "⚪" : "🟢 " + string.Join(" • ", evidence);
                }).ToArray();
                string callers = string.Join(", ", stationHits.Select(hit => Code(Name(hit.Caller))).Distinct());
                text.AppendLine("| " + Cell(Ordinal.Replace(Name(station.Path), "")) + " | " + string.Join(" | ", cells) + " | " + callers + " |");
            }
            text.AppendLine();
        }
        if (outside.Count > 0)
        {
            text.AppendLine(german ? "### Belegte Aufrufe außerhalb der erkannten Stationsordner" : "### Confirmed calls outside the identified station folders").AppendLine();
            foreach (var hit in outside.OrderBy(hit => hit.Caller, PathComparer).ThenBy(hit => hit.Evidence, StringComparer.Ordinal).Take(24))
                text.AppendLine($"- {Code(hit.Station.Plc)} · {Code(hit.Caller)} → {hit.Evidence}");
            if (outside.Count > 24) text.AppendLine(german ? "- Weitere Fundstellen stehen im Ausführungsverlauf." : "- See the execution log for further call sites.");
        }
        text.AppendLine().AppendLine(german ? "**Geprüfte IAS-Ordner im SPS-Programm**" : "**Inspected IAS folders in the PLC program**");
        foreach (var family in scannedFamilies.Distinct()) text.AppendLine($"- {Code(family.Plc)} · {Code(family.Path)}");
        return text.ToString().TrimEnd();
    }

    private const StringComparison Comparison = StringComparison.OrdinalIgnoreCase;
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];
    private static string Parent(string path)
    {
        int index = path.LastIndexOf('/');
        return index >= 0 ? path[..index] : "";
    }
    private static bool Under(string path, string folder) => path.StartsWith(folder + "/", Comparison);
    private static string Cell(string text) => text.Replace("|", "\\|").Replace('\r', ' ').Replace('\n', ' ');
    private static string Code(string value) => "`" + Cell(value).Replace('`', '\u02cb') + "`";
    private static string Text(JsonElement element, string property) => Mcp.String(Mcp.Value(element, property));
    private static IEnumerable<JsonElement> Rows(JsonElement element, string property) =>
        Mcp.Value(element, property) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    private sealed record Station(string Plc, string Path);
    private sealed record Subject(string Plc, string Path, string Feature);
    private sealed record Hit(Station Station, string Feature, string Caller, string Evidence);
}
