using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Pia.Custom;

internal sealed class PlcProDiagWorkbook
{
    private static readonly XNamespace Spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly Regex Operand = new("^(?<prefix>\\s*)(?:(?<quoted>\"[^\"]+\")|(?<symbol>[\\p{L}\\p{Nd}_]+))(?<suffix>(?:\\.|\\[).*)?$",
        RegexOptions.CultureInvariant);
    private static readonly string[] SupervisionOperands =
        { "Supervised tag", "Condition 1", "Condition 2", "Condition 3", "Tag 1 (SD_4)", "Tag 2 (SD_5)", "Tag 3 (SD_6)" };
    private readonly Sheet supervisions;
    private readonly Sheet settings;
    private readonly XDocument? sharedStrings;
    private readonly List<string> strings;

    internal int SupervisionCount => supervisions.Rows.Length - 1;

    internal PlcProDiagWorkbook(ZipArchive archive)
    {
        XNamespace documentRelationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        XNamespace packageRelationships = "http://schemas.openxmlformats.org/package/2006/relationships";
        var workbook = ReadEntry(archive, "xl/workbook.xml");
        var relationships = ReadEntry(archive, "xl/_rels/workbook.xml.rels");
        sharedStrings = archive.GetEntry("xl/sharedStrings.xml") == null ? null : ReadEntry(archive, "xl/sharedStrings.xml");
        strings = sharedStrings?.Descendants(Spreadsheet + "si").Select(TextValue).ToList() ?? new List<string>();

        Sheet Read(string name)
        {
            var sheet = workbook.Descendants(Spreadsheet + "sheet").SingleOrDefault(item => (string?)item.Attribute("name") == name);
            string? id = (string?)sheet?.Attribute(documentRelationships + "id");
            if (string.IsNullOrEmpty(id)) throw new FormatException("A required ProDiag worksheet is missing.");
            var relationship = relationships.Descendants(packageRelationships + "Relationship")
                .SingleOrDefault(item => (string?)item.Attribute("Id") == id);
            string? target = (string?)relationship?.Attribute("Target");
            if (target == null || (string?)relationship?.Attribute("TargetMode") == "External" ||
                target.Split('/').Any(segment => segment == "..") || target.Contains("\\") ||
                !target.StartsWith("worksheets/", StringComparison.Ordinal) && !target.StartsWith("/xl/worksheets/", StringComparison.Ordinal))
                throw new FormatException("A ProDiag worksheet has an unsupported relationship.");
            string path = target.StartsWith("/", StringComparison.Ordinal) ? target.Substring(1) : "xl/" + target;
            var sheetDocument = ReadEntry(archive, path);
            var rows = sheetDocument.Descendants(Spreadsheet + "row")
                .Where(row => Cells(row).Any(cell => GetValue(cell).Length != 0)).ToArray();
            return new Sheet(path, sheetDocument, rows);
        }

        supervisions = Read("ProDiag Supervisions");
        settings = Read("ProDiag Settings");
        if (supervisions.Rows.Length == 0 || settings.Rows.Length == 0)
            throw new FormatException("The ProDiag workbook has no headers.");
    }

    internal string[] Map(string source, string target, IReadOnlyDictionary<string, string> symbols, out string[] sourceReferences)
    {
        var references = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var originalNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var columns = Header(supervisions.Rows[0]);
        string supervisionOwner = RequireColumn(columns, "ProDiag FB Name");
        string id = RequireColumn(columns, "ID");
        string namespaceColumn = RequireColumn(columns, "ProDiag FB Namespace");
        string unit = RequireColumn(columns, "BelongsToUnit");
        var monitoredColumns = SupervisionOperands.Select(name => RequireColumn(columns, name)).ToArray();
        foreach (var row in supervisions.Rows.Skip(1))
        {
            if (ValueAt(row, namespaceColumn) != "" || ValueAt(row, unit) != "")
                throw new FormatException("The workbook contains ProDiag data outside the PLC root.");
            RequireOwner(row, supervisionOwner, source, target);
            CellAt(row, id)?.Remove();
            for (int index = 0; index < monitoredColumns.Length; index++)
            {
                var cell = CellAt(row, monitoredColumns[index]);
                string oldValue = cell == null ? "" : GetValue(cell);
                if (oldValue.Length == 0)
                {
                    if (index == 0) throw new FormatException("A ProDiag supervision has no monitored operand.");
                    continue;
                }
                string newValue = MapOperand(oldValue, symbols, originalNames, references, index == 0);
                if (newValue != oldValue) SetValue(cell!, newValue);
            }
        }

        Dictionary<string, string>? settingColumns = null;
        bool sawProperties = false;
        foreach (var row in settings.Rows)
        {
            var header = Header(row);
            if (header.ContainsKey("ProDiag FB"))
            {
                if (!header.ContainsKey("Version") && !header.ContainsKey("Category"))
                    throw new FormatException("The ProDiag settings table is not supported.");
                settingColumns = header;
                continue;
            }
            if (settingColumns == null) throw new FormatException("The ProDiag settings have no headers.");
            RequireOwner(row, RequireColumn(settingColumns, "ProDiag FB"), source, target);
            if (settingColumns.ContainsKey("Version")) sawProperties = true;
            foreach (string label in new[] { "Global enabler", "Category enabler", "Acknowledge tag" })
            {
                if (!settingColumns.TryGetValue(label, out string column)) continue;
                var cell = CellAt(row, column);
                if (cell == null) continue;
                string oldValue = GetValue(cell);
                string newValue = oldValue.Length == 0 ? oldValue : MapOperand(oldValue, symbols, originalNames, references, false);
                if (newValue != oldValue) SetValue(cell, newValue);
            }
        }
        if (!sawProperties) throw new FormatException("The workbook has no ProDiag block settings.");
        sourceReferences = originalNames.ToArray();
        return references.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string MapOperand(string value, IReadOnlyDictionary<string, string> symbols,
        HashSet<string> originalNames, HashSet<string> references, bool requireMapping)
    {
        var match = Operand.Match(value);
        if (!match.Success)
            throw new FormatException("A ProDiag operand uses unsupported addressing or syntax.");
        bool quoted = match.Groups["quoted"].Success;
        string name = quoted ? match.Groups["quoted"].Value.Trim('"') : match.Groups["symbol"].Value;
        originalNames.Add(name);
        if (!symbols.TryGetValue(name, out string target))
        {
            if (requireMapping)
                throw new FormatException("A monitored ProDiag operand must be copied or explicitly rebound: " + name + ".");
            target = name;
        }
        references.Add(target);
        return match.Groups["prefix"].Value + (quoted ? "\"" + target + "\"" : target) + match.Groups["suffix"].Value;
    }

    internal string Snapshot(bool includeSupervisionIds)
    {
        string idColumn = RequireColumn(Header(supervisions.Rows[0]), "ID");
        string Serialize(XElement row, string? ignore)
        {
            var cells = Cells(row).Select(cell => (column: Column(cell), value: GetValue(cell)))
                .Where(cell => cell.column != ignore && cell.value.Length != 0);
            var data = new StringBuilder();
            foreach (var cell in cells.OrderBy(cell => cell.column, StringComparer.Ordinal))
            {
                string escaped = cell.value.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n");
                data.Append(cell.column).Append(':').Append(escaped.Length).Append(':').Append(escaped);
            }
            return data.ToString();
        }
        var supervisionRows = supervisions.Rows.Skip(1)
            .Select(row => Serialize(row, includeSupervisionIds ? null : idColumn)).OrderBy(row => row, StringComparer.Ordinal).ToArray();
        return Serialize(supervisions.Rows[0], null) + "\n" + string.Join("\n", supervisionRows) +
            "\n--settings--\n" + string.Join("\n", settings.Rows.Select(row => Serialize(row, null)));
    }

    internal static string? Difference(string expected, string actual)
    {
        if (expected == actual) return null;
        string[] separator = { "\n--settings--\n" };
        var expectedSheets = expected.Split(separator, StringSplitOptions.None);
        var actualSheets = actual.Split(separator, StringSplitOptions.None);
        int sheet = expectedSheets[0] == actualSheets[0] ? 1 : 0;
        string worksheet = sheet == 0 ? "ProDiag supervisions" : "ProDiag settings";
        var expectedRows = expectedSheets[sheet].Split('\n');
        var actualRows = actualSheets[sheet].Split('\n');
        if (expectedRows.Length != actualRows.Length)
            return worksheet + " row count differs: expected " + expectedRows.Length + ", read " + actualRows.Length + ".";

        int firstDifference = 0;
        if (expectedRows[0] == actualRows[0])
        {
            var remaining = actualRows.Skip(1).GroupBy(row => row, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
            for (int index = 1; index < expectedRows.Length; index++)
            {
                if (!remaining.TryGetValue(expectedRows[index], out int count) || count == 0)
                {
                    firstDifference = index;
                    break;
                }
                remaining[expectedRows[index]] = count - 1;
            }
            if (firstDifference == 0)
                firstDifference = Enumerable.Range(1, expectedRows.Length - 1).First(index => expectedRows[index] != actualRows[index]);
        }
        var expectedCells = DecodeRow(expectedRows[firstDifference]);
        var actualCells = sheet == 0 && expectedCells.TryGetValue("D", out string operand)
            ? actualRows.Select(DecodeRow).Where(row => row.TryGetValue("D", out string key) && key == operand)
                .OrderByDescending(row => row.Count(cell => expectedCells.TryGetValue(cell.Key, out string value) && value == cell.Value))
                .FirstOrDefault() ?? DecodeRow(actualRows[firstDifference])
            : DecodeRow(actualRows[firstDifference]);
        string Detail(string value)
        {
            if (value == "") return "empty";
            if (bool.TryParse(value, out _) || decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                Regex.IsMatch(value, @"^V[0-9]+(?:\.[0-9]+)*\z", RegexOptions.CultureInvariant))
                return value;
            return "text (" + value.Length + " characters)";
        }
        var fields = expectedCells.Keys.Concat(actualCells.Keys).Distinct(StringComparer.Ordinal)
            .Where(column => Cell(expectedCells, column) != Cell(actualCells, column)).Take(6);
        return worksheet + " differs at exported row " + (firstDifference + 1) + ": " + string.Join(", ",
            fields.Select(column => column + " expected " + Detail(Cell(expectedCells, column)) +
                ", read " + Detail(Cell(actualCells, column)))) + ".";
    }

    private static string Cell(Dictionary<string, string> row, string column) =>
        row.TryGetValue(column, out string value) ? value : "";

    private static Dictionary<string, string> DecodeRow(string row)
    {
        var cells = new Dictionary<string, string>(StringComparer.Ordinal);
        int index = 0;
        while (index < row.Length)
        {
            int columnEnd = row.IndexOf(':', index);
            int lengthEnd = row.IndexOf(':', columnEnd + 1);
            int length = int.Parse(row.Substring(columnEnd + 1, lengthEnd - columnEnd - 1), CultureInfo.InvariantCulture);
            cells.Add(row.Substring(index, columnEnd - index), row.Substring(lengthEnd + 1, length));
            index = lengthEnd + 1 + length;
        }
        return cells;
    }

    internal void SaveChanges(ZipArchive archive)
    {
        void Save(string path, XDocument document)
        {
            archive.GetEntry(path)!.Delete();
            using var content = archive.CreateEntry(path, CompressionLevel.Optimal).Open();
            document.Save(content);
        }
        Save(supervisions.Path, supervisions.Document);
        Save(settings.Path, settings.Document);
        if (sharedStrings != null)
        {
            sharedStrings.Root?.Attribute("uniqueCount")?.Remove();
            sharedStrings.Root?.Attribute("count")?.Remove();
            Save("xl/sharedStrings.xml", sharedStrings);
        }
    }

    private void RequireOwner(XElement row, string column, string source, string target)
    {
        var cell = CellAt(row, column);
        string name = cell == null ? "" : GetValue(cell);
        if (!string.Equals(name.Trim('"'), source, StringComparison.OrdinalIgnoreCase))
            throw new FormatException("The workbook contains a row for another ProDiag block.");
        SetValue(cell!, name.StartsWith("\"", StringComparison.Ordinal) ? "\"" + target + "\"" : target);
    }

    private Dictionary<string, string> Header(XElement row)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cell in Cells(row))
        {
            string value = GetValue(cell);
            if (value.Length != 0 && !fields.ContainsKey(value))
                fields.Add(value, Column(cell));
        }
        return fields;
    }

    private string ValueAt(XElement row, string column) => CellAt(row, column) is XElement cell ? GetValue(cell) : "";
    private static string RequireColumn(Dictionary<string, string> header, string label) =>
        header.TryGetValue(label, out string column) ? column : throw new FormatException("A required ProDiag column was not found: " + label + ".");
    private static IEnumerable<XElement> Cells(XElement row) => row.Elements(Spreadsheet + "c");
    private static string Column(XElement cell) => new(((string?)cell.Attribute("r") ?? "").TakeWhile(char.IsLetter).ToArray());
    private static XElement? CellAt(XElement row, string column) => Cells(row).SingleOrDefault(cell => Column(cell) == column);
    private static string TextValue(XElement item) => string.Concat(item.Descendants(Spreadsheet + "t").Select(text => text.Value));

    private string GetValue(XElement cell)
    {
        string? value = (string?)cell.Element(Spreadsheet + "v");
        if ((string?)cell.Attribute("t") != "s") return value ?? TextValue(cell);
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int index) || index < 0 || index >= strings.Count)
            throw new FormatException("A ProDiag workbook string index is invalid.");
        return strings[index];
    }

    private void SetValue(XElement cell, string value)
    {
        if (cell.Element(Spreadsheet + "f") != null)
            throw new FormatException("A ProDiag input cell contains a formula.");
        cell.RemoveNodes();
        if (sharedStrings?.Root is XElement stringTable)
        {
            int index = strings.IndexOf(value);
            if (index < 0)
            {
                index = strings.Count;
                strings.Add(value);
                stringTable.Add(new XElement(Spreadsheet + "si", new XElement(Spreadsheet + "t",
                    new XAttribute(XNamespace.Xml + "space", "preserve"), value)));
            }
            cell.SetAttributeValue("t", "s");
            cell.Add(new XElement(Spreadsheet + "v", index));
        }
        else
        {
            cell.SetAttributeValue("t", "inlineStr");
            cell.Add(new XElement(Spreadsheet + "is", new XElement(Spreadsheet + "t",
                new XAttribute(XNamespace.Xml + "space", "preserve"), value)));
        }
    }

    private static XDocument ReadEntry(ZipArchive archive, string path)
    {
        var entry = archive.GetEntry(path) ?? throw new FormatException("The ProDiag workbook is missing a required XML entry.");
        if (entry.Length > 8 * 1024 * 1024) throw new FormatException("A ProDiag worksheet exceeds the inspection limit.");
        using var content = entry.Open();
        using var reader = XmlReader.Create(content, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 8 * 1024 * 1024
        });
        return XDocument.Load(reader);
    }

    private sealed class Sheet(string path, XDocument document, XElement[] rows)
    {
        internal string Path { get; } = path;
        internal XDocument Document { get; } = document;
        internal XElement[] Rows { get; } = rows;
    }
}
