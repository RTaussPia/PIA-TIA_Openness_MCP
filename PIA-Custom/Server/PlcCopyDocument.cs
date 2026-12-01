using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static Pia.Custom.PlcInterfaceReader;

namespace Pia.Custom;

internal static class PlcCopyDocument
{
    private static readonly Regex QuotedName = new("\"(?<name>[^\"\\r\\n]+)\"", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> SupportedObjects = new(StringComparer.Ordinal)
        { "SW.Blocks.FB", "SW.Blocks.FC", "SW.Blocks.GlobalDB", "SW.Blocks.ArrayDB", "SW.Blocks.InstanceDB", "SW.Types.PlcStruct" };
    private static string? Attribute(XElement? item, string name) => (string?)item?.Attribute(name);

    internal static XElement Item(XDocument document)
    {
        var items = document.Root?.Elements().Where(element => element.Name.LocalName.StartsWith("SW.", StringComparison.Ordinal)).ToArray();
        if (items == null || items.Length != 1 || !SupportedObjects.Contains(items[0].Name.LocalName))
            throw new FormatException("The export does not contain one supported PLC object.");
        return items[0];
    }

    internal static XDocument Prepare(XDocument original, string targetName, IReadOnlyDictionary<string, string> mappings,
        string[] selectedMembers, int? sequence, out string[] references)
    {
        var copy = new XDocument(original);
        var item = Item(copy);
        var attributes = Child(item, "AttributeList") ?? throw new FormatException("The export has no attribute list.");
        var name = Child(attributes, "Name") ?? throw new FormatException("The export has no object name.");
        if (!string.IsNullOrEmpty(Child(attributes, "Namespace")?.Value))
            throw new FormatException("Copying namespaced objects is not supported.");
        if (selectedMembers.Length != 0)
        {
            if (item.Name.LocalName != "SW.Blocks.GlobalDB")
                throw new FormatException("Member selection requires a global data block with a local structure.");
            SelectMembers(item, selectedMembers);
        }
        if (sequence.HasValue) SelectSequence(item, sequence.Value);

        references = RewriteReferences(item, mappings);
        name.Value = targetName;
        if (item.Name.LocalName.StartsWith("SW.Blocks.", StringComparison.Ordinal))
        {
            Child(attributes, "Number")?.Remove();
            Child(attributes, "AutoNumber")?.Remove();
        }
        return copy;
    }

    internal static string[] References(XElement item) => RewriteReferences(item, null);

    internal static bool RenameStationConstant(XElement item, string oldPrefix, string newPrefix)
    {
        var constants = Children(InterfaceSections(item), "Section").Where(section => Attribute(section, "Name") == "Constant");
        bool changed = false;
        foreach (var member in constants.SelectMany(section => Children(section, "Member"))
            .Where(member => string.Equals(Attribute(member, "Name"), "cStationName", StringComparison.OrdinalIgnoreCase)))
        {
            var startValue = Child(member, "StartValue");
            if (startValue == null) continue;
            string previous = startValue.Value;
            int quote = previous.IndexOf('\'');
            if (quote < 0 || previous.Substring(quote) != "'" + oldPrefix + "'") continue;
            startValue.Value = previous.Substring(0, quote) + "'" + newPrefix + "'";
            changed = true;
        }
        return changed;
    }

    internal static XDocument AppendCall(XDocument original, int network, string title, string[] cultures,
        IReadOnlyDictionary<string, string> copiedSymbols)
    {
        var result = new XDocument(original);
        var item = CallerItem(result);
        var units = Child(item, "ObjectList") ?? throw new FormatException("The caller has no networks.");
        var networks = Children(units, "SW.Blocks.CompileUnit").ToArray();
        if (network < 1 || network > networks.Length)
            throw new FormatException("The source network was not found in the caller.");
        var clone = new XElement(networks[network - 1]);
        var attributes = Child(clone, "AttributeList");
        var diagram = Child(Child(attributes, "NetworkSource"), "FlgNet");
        var parts = Child(diagram, "Parts")?.Elements().ToArray() ?? Array.Empty<XElement>();
        var info = parts.Length == 1 && parts[0].Name.LocalName == "Call" ? Child(parts[0], "CallInfo") : null;
        var instance = Child(info, "Instance");
        var callee = Attribute(info, "Name");
        var instanceComponents = Children(instance, "Component").ToArray();
        var instanceName = instanceComponents.Length == 1 ? Attribute(instanceComponents[0], "Name") : null;
        if (Child(attributes, "ProgrammingLanguage")?.Value != "FBD" || Attribute(info, "BlockType") != "FB" ||
            Attribute(instance, "Scope") != "GlobalVariable" || callee == null || instanceName == null ||
            !copiedSymbols.ContainsKey(callee) || !copiedSymbols.ContainsKey(instanceName) || Children(info, "Parameter").Any())
            throw new FormatException("Copying a call requires a standalone FBD network for the copied FB and its copied global instance DB, with no wired parameters.");
        foreach (var wire in Children(Child(diagram, "Wires"), "Wire"))
        {
            var endpoints = wire.Elements().ToArray();
            var terminal = endpoints.Where(endpoint => endpoint.Name.LocalName == "NameCon" &&
                Attribute(endpoint, "UId") == Attribute(parts[0], "UId") &&
                (Attribute(endpoint, "Name") is "en" or "eno")).ToArray();
            if (endpoints.Length != 2 || terminal.Length != 1 ||
                !endpoints.Any(endpoint => endpoint.Name.LocalName is "OpenCon" or "Powerrail"))
                throw new FormatException("The source call network contains unsupported connections (" +
                    string.Join(", ", endpoints.Select(endpoint => endpoint.Name.LocalName)) + ").");
        }

        RewriteReferences(clone, copiedSymbols);
        var comments = Child(clone, "ObjectList") ?? throw new FormatException("The source network has no text resources.");
        comments.Elements().Where(text => Attribute(text, "CompositionName") is "Title" or "Comment").Remove();
        var textItems = cultures.Select(culture => new XElement("MultilingualTextItem",
            new XAttribute("ID", "0"), new XAttribute("CompositionName", "Items"), new XElement("AttributeList",
                new XElement("Culture", culture), new XElement("Text", title))));
        comments.Add(new XElement("MultilingualText", new XAttribute("ID", "0"), new XAttribute("CompositionName", "Title"),
            new XElement("ObjectList", textItems)));
        int maxId = item.DescendantsAndSelf().Attributes("ID").Select(id =>
            int.TryParse(id.Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int value) ? value : 0)
            .DefaultIfEmpty(0).Max();
        foreach (var id in clone.DescendantsAndSelf().Attributes("ID"))
            id.Value = checked(++maxId).ToString("X", CultureInfo.InvariantCulture);
        networks.Last().AddAfterSelf(clone);
        return result;
    }

    internal static XElement CallerItem(XDocument document) => document.Root?.Elements().SingleOrDefault(element =>
        element.Name.LocalName is "SW.Blocks.FB" or "SW.Blocks.FC" or "SW.Blocks.OB") ??
        throw new FormatException("The caller is not a supported code block.");

    private static string[] RewriteReferences(XElement item, IReadOnlyDictionary<string, string>? mappings)
    {
        var references = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string Map(string name)
        {
            references.Add(name);
            return mappings != null && mappings.TryGetValue(name, out string replacement) ? replacement : name;
        }
        string MapType(string value)
        {
            if (QuotedName.IsMatch(value))
                return QuotedName.Replace(value, match => "\"" + Map(match.Groups["name"].Value) + "\"");
            if (mappings?.ContainsKey(value) == true || value.StartsWith("UDT_", StringComparison.OrdinalIgnoreCase))
                return Map(value);
            return value;
        }

        foreach (var element in item.Descendants())
        {
            switch (element.Name.LocalName)
            {
                case "Access":
                case "Instance":
                    string? scope = Attribute(element, "Scope");
                    if (scope is "GlobalVariable" or "GlobalConstant")
                    {
                        var component = Children(Child(element, "Symbol") ?? element, "Component").FirstOrDefault()?.Attribute("Name");
                        if (component != null) component.Value = Map(component.Value);
                    }
                    if (scope is "AbsoluteVariable" or "PeripheralAccess")
                    {
                        string? address = Attribute(Child(element, "Address"), "Name") ?? Attribute(element, "Address");
                        if (!string.IsNullOrWhiteSpace(address)) references.Add(address!);
                    }
                    break;
                case "CallInfo":
                    var call = element.Attribute("Name");
                    if (call != null) call.Value = Map(call.Value);
                    break;
                case "Token":
                    string token = (Attribute(element, "Text") ?? "").Trim('"');
                    if (mappings?.ContainsKey(token) == true)
                        throw new FormatException("A symbol requiring rebinding is encoded as an unstructured code token.");
                    break;
                case "Member":
                    var type = element.Attribute("Datatype");
                    if (type != null) type.Value = MapType(type.Value);
                    break;
                case "InstanceOfName":
                    element.Value = Map(element.Value);
                    break;
                case "AssignedProDiagFB":
                    if (!element.HasElements && element.Value.Length != 0)
                        element.Value = Map(element.Value);
                    break;
                case "InstancePath":
                case "StateStructName":
                    if (mappings != null && item.Name.LocalName == "SW.Blocks.InstanceDB" && element.Parent?.Name.LocalName == "InstSupervision")
                        element.Value = MapOperandRoot(element.Value, symbol => mappings.TryGetValue(symbol, out string replacement) ? replacement : symbol);
                    break;
                case "TypeName":
                case "DataTypeName":
                case "ArrayElementType":
                    if (!element.HasElements) element.Value = MapType(element.Value);
                    break;
            }
        }
        return references.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void SelectMembers(XElement item, string[] paths)
    {
        var sections = InterfaceSections(item) ?? throw new FormatException("The data block has no interface.");
        var statics = Children(sections, "Section").SingleOrDefault(section => Attribute(section, "Name") == "Static") ??
            throw new FormatException("The data block does not declare a local static structure.");
        var segments = paths.Select(path => path.Split('.')).ToArray();
        foreach (var path in segments)
        {
            var parent = statics;
            for (int index = 0; index < path.Length; index++)
            {
                var member = Children(parent, "Member").SingleOrDefault(child => Attribute(child, "Name") == path[index]) ??
                    throw new FormatException("A selected member path was not found.");
                if (index < path.Length - 1 && Attribute(member, "Datatype") != "Struct")
                    throw new FormatException("A selected path crosses a type reference or array. Select the whole member.");
                parent = member;
            }
        }
        Prune(statics, segments);
    }

    private static void Prune(XElement parent, string[][] paths)
    {
        foreach (var member in Children(parent, "Member").ToArray())
        {
            var selected = paths.Where(path => path[0] == Attribute(member, "Name")).ToArray();
            if (selected.Length == 0) member.Remove();
            else if (selected.All(path => path.Length > 1)) Prune(member, selected.Select(path => path.Skip(1).ToArray()).ToArray());
        }
    }

    private static void SelectSequence(XElement item, int number)
    {
        var graph = PlcGraphReader.FindGraph(item) ?? throw new FormatException("The object has no readable GRAPH sequence.");
        var sequences = Children(graph, "Sequence").ToArray();
        if (number < 1 || number > sequences.Length) throw new FormatException("The requested GRAPH sequence was not found.");
        var selected = sequences[number - 1];
        var steps = PlcGraphReader.Elements(selected, "Steps", "Step");
        var transitions = PlcGraphReader.Elements(selected, "Transitions", "Transition");
        var branches = PlcGraphReader.Elements(selected, "Branches", "Branch");
        var nodes = new HashSet<(string, int?)>(steps.Select(step => ("step", PlcGraphReader.Number(step)))
            .Concat(transitions.Select(transition => ("transition", PlcGraphReader.Number(transition))))
            .Concat(branches.Select(branch => ("branch", PlcGraphReader.Number(branch)))));
        if (!steps.Any(step => PlcGraphReader.Enabled(step, "Init")) ||
            (sequences.Length > 1 && (Children(graph, "PreOperations").Elements().Any() || Children(graph, "PostOperations").Elements().Any())) ||
            PlcGraphReader.Elements(selected, "Connections", "Connection").Select(PlcGraphReader.Connection).Any(edge =>
                (edge.From.Kind != "end" && !nodes.Contains((edge.From.Kind, edge.From.Number))) ||
                (edge.To.Kind != "end" && !nodes.Contains((edge.To.Kind, edge.To.Number)))))
            throw new FormatException("The selected GRAPH sequence depends on elements outside the selection or has no initial step.");
        foreach (var other in sequences.Where(other => other != selected)) other.Remove();
    }

    internal static bool Matches(XElement expected, XElement actual) => Difference(expected, actual) == null;

    internal static void RemapProDiagStateMembers(XElement item, IReadOnlyDictionary<string, string> mappings)
    {
        foreach (var member in ProDiagStateMembers(item))
        {
            var name = member.Attribute("Name");
            if (name != null) name.Value = MapOperandRoot(name.Value, symbol =>
                mappings.TryGetValue(symbol, out string replacement) ? replacement : symbol);
        }
    }

    private static string MapOperandRoot(string operand, Func<string, string> map)
    {
        bool quoted = operand.StartsWith("\"", StringComparison.Ordinal);
        int end = quoted ? operand.IndexOf('"', 1) : operand.IndexOf('.');
        if (end < 1 || quoted && (operand.Length == end + 1 || operand[end + 1] != '.')) return operand;
        return quoted ? "\"" + map(operand.Substring(1, end - 1)) + operand.Substring(end)
            : map(operand.Substring(0, end)) + operand.Substring(end);
    }

    private static IEnumerable<XElement> ProDiagStateMembers(XElement item) =>
        Children(InterfaceSections(item), "Section").Where(section => Attribute(section, "Name") == "Static")
            .SelectMany(section => Children(section, "Member")).Where(member => Attribute(member, "Datatype") == "SV_State_V2");

    internal static string? Difference(XElement expected, XElement actual, bool verifiedProDiagInstance = false,
        IReadOnlyList<PlcGraphImportComparison.CommentAddition>? controlAdditions = null)
    {
        XElement Normalize(XElement item)
        {
            var comparable = PlcGraphFlagChange.ForComparison(item);
            var attributes = Child(comparable, "AttributeList");
            Child(attributes, "Number")?.Remove();
            Child(attributes, "AutoNumber")?.Remove();
            comparable.DescendantsAndSelf().Attributes("ID").Remove();
            if (comparable.Name.LocalName == "SW.Blocks.InstanceDB")
                NormalizeInstanceSupervisions(attributes);
            if (verifiedProDiagInstance)
            {
                Child(attributes, "DBAccessibleFromOPCUA")?.Remove();
                // TIA regenerates the supervision states in the new alarm ID order.
                var states = ProDiagStateMembers(comparable).ToArray();
                var section = states.FirstOrDefault()?.Parent;
                if (section != null)
                {
                    states.Remove();
                    section.Add(states.OrderBy(state => Attribute(state, "Name"), StringComparer.Ordinal));
                }
            }
            return comparable;
        }
        var left = Normalize(expected);
        var right = Normalize(actual);
        // TIA V21 removes outer spaces from interface comments during import.
        var actualComments = InterfaceCommentTexts(right).ToLookup(CommentLocation, StringComparer.Ordinal);
        foreach (var text in InterfaceCommentTexts(left))
        {
            string trimmed = text.Value.Trim(' ');
            if (trimmed == text.Value) continue;
            var matches = actualComments[CommentLocation(text)].Take(2).ToArray();
            if (matches.Length == 1 && matches[0].Value == trimmed) text.Value = trimmed;
        }
        return controlAdditions is { Count: > 0 } ? PlcGraphImportComparison.Difference(left, right, controlAdditions: controlAdditions)
            : PlcGraphFlagChange.DescribeDifference(left, right);
    }

    private static void NormalizeInstanceSupervisions(XElement? attributes)
    {
        var group = Child(Child(attributes, "Supervisions"), "InstSupervisions");
        if (group == null) return;
        var entries = group.Elements().ToArray();
        var ids = entries.Select(entry => Child(entry, "SupervisionId")?.Value).ToArray();
        var names = entries.Select(entry => Child(entry, "StateStructName")?.Value).ToArray();
        if (entries.Any(entry => entry.Name.LocalName != "InstSupervision") || names.Any(string.IsNullOrEmpty) ||
            names.Distinct(StringComparer.Ordinal).Count() != entries.Length || ids.Distinct(StringComparer.Ordinal).Count() != entries.Length ||
            ids.Any(id => !uint.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out uint number) || number == 0))
            return;
        // TIA allocates new alarm IDs and uses them to order the copied instance supervisions.
        foreach (var entry in entries) Child(entry, "SupervisionId")?.Remove();
        group.ReplaceNodes(entries.OrderBy(entry => Child(entry, "StateStructName")?.Value, StringComparer.Ordinal));
    }

    private static IEnumerable<XElement> InterfaceCommentTexts(XElement item) =>
        InterfaceSections(item)?.Descendants().Where(node => node.Name.LocalName == "MultiLanguageText" &&
            node.Parent?.Name.LocalName == "Comment" && !node.HasElements) ?? Enumerable.Empty<XElement>();

    private static string CommentLocation(XElement text) => string.Concat(text.AncestorsAndSelf().Reverse().Select(node =>
    {
        string label = Attribute(node, "Name") ?? Attribute(node, "Lang") ?? Attribute(node, "Path") ?? "";
        return node.Name.LocalName + ":" + label.Length + ":" + label + "/";
    }));
}
