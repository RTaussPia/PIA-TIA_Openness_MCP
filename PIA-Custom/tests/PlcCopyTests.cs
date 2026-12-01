using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;
using Pia.Custom;

internal static class PlcCopyTests
{
    internal static void Run()
    {
        var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Source"] = "Target",
            ["Source_IDB"] = "Target_IDB",
            ["Source_Data"] = "Target_Data",
            ["UDT_Source"] = "UDT_Target"
        };
        var fb = XDocument.Parse("""
            <Document><SW.Blocks.FB ID="0"><AttributeList>
              <Name>Source</Name><Number>30</Number><AutoNumber>false</AutoNumber>
              <Interface><Sections><Section Name="Static">
                <Member Name="Source_Data" Datatype="Array[0..3] of &quot;UDT_Source&quot;" />
              </Section></Sections></Interface>
            </AttributeList><ObjectList><SW.Blocks.CompileUnit ID="1">
              <Access Scope="GlobalVariable"><Symbol><Component Name="Source_Data"/><Component Name="Source"/></Symbol></Access>
              <Access Scope="LocalVariable"><Symbol><Component Name="Source_Data"/></Symbol></Access>
              <Access Scope="GlobalVariable"><Symbol><Component Name="Shared"/></Symbol></Access>
              <CallInfo Name="Source"><Instance Scope="GlobalVariable"><Component Name="Source_IDB"/></Instance></CallInfo>
              <Text>Source_Data</Text>
            </SW.Blocks.CompileUnit></ObjectList></SW.Blocks.FB></Document>
            """);
        var duplicate = PlcCopyDocument.Item(PlcCopyDocument.Prepare(fb, "Target", mappings, Array.Empty<string>(), null, out var sourceReferences));
        var references = PlcCopyDocument.References(duplicate);
        Require(references.SequenceEqual(new[] { "Shared", "Target", "Target_Data", "Target_IDB", "UDT_Target" }),
            "Copy global references, the callee, its instance DB, and array element types.");
        Require(sourceReferences.Contains("Shared") && sourceReferences.Contains("UDT_Source"), "Report original symbols before applying the mapping.");
        Require(duplicate.Descendants("Member").Single().Attribute("Name")?.Value == "Source_Data" &&
            duplicate.Descendants("Component").Count(item => item.Attribute("Name")?.Value == "Source_Data") == 1 &&
            duplicate.Descendants("Component").Any(item => item.Attribute("Name")?.Value == "Source") &&
            duplicate.Descendants("Text").Single().Value == "Source_Data",
            "Preserve local symbols, member names, and text.");
        Require(!duplicate.Descendants("Number").Any() && fb.Descendants("Number").Any(),
            "Allow TIA to assign the copied block's number and preserve the source.");
        var constant = XElement.Parse("""
            <SW.Blocks.FB><AttributeList><Interface><Sections><Section Name="Constant">
              <Member Name="cStationName" Datatype="WString"><StartValue>WSTRING#'M0800_PRS'</StartValue></Member>
              <Member Name="CylinderName" Datatype="WString"><StartValue>WSTRING#'M0800_PRS'</StartValue></Member>
            </Section></Sections></Interface></AttributeList></SW.Blocks.FB>
            """);
        Require(PlcCopyDocument.RenameStationConstant(constant, "M0800_PRS", "M0810_PRS") &&
            constant.Descendants("StartValue").Select(value => value.Value)
                .SequenceEqual(new[] { "WSTRING#'M0810_PRS'", "WSTRING#'M0800_PRS'" }),
            "Change only the conventionally named station identity constant.");

        var idb = XDocument.Parse("""
            <Document><SW.Blocks.InstanceDB><AttributeList><Name>Source_IDB</Name>
            <InstanceOfName>Source</InstanceOfName><InstanceOfType>FB</InstanceOfType>
            <AssignedProDiagFB>Source</AssignedProDiagFB>
            </AttributeList></SW.Blocks.InstanceDB></Document>
            """);
        var copiedIdb = PlcCopyDocument.Prepare(idb, "Target_IDB", mappings, Array.Empty<string>(), null, out _);
        Require(copiedIdb.Descendants("InstanceOfName").Single().Value == "Target", "Rebind the copied IDB to its copied FB.");
        Require(copiedIdb.Descendants("AssignedProDiagFB").Single().Value == "Target", "Remap the diagnostic assignment in the copied instance.");
        var udt = XDocument.Parse("""
            <Document><SW.Types.PlcStruct><AttributeList><Name>UDT_Source</Name>
              <Interface><Sections><Section Name="None">
                <Member Name="Device" Datatype="Struct"><Member Name="State" Datatype="Bool"/></Member>
              </Section></Sections></Interface>
            </AttributeList></SW.Types.PlcStruct></Document>
            """);
        var copiedType = PlcCopyDocument.Prepare(udt, "UDT_Target", mappings, Array.Empty<string>(), null, out _);
        Require(copiedType.Descendants("Name").Single().Value == "UDT_Target" &&
            copiedType.Descendants("Member").Select(m => (string?)m.Attribute("Name")).SequenceEqual(new[] { "Device", "State" }),
            "Copy the named PLC data type with its full nested structure.");

        var caller = XDocument.Parse("""
            <Document><SW.Blocks.OB ID="0"><ObjectList><SW.Blocks.CompileUnit ID="1">
            <AttributeList><ProgrammingLanguage>FBD</ProgrammingLanguage><NetworkSource><FlgNet>
              <Parts><Call UId="32"><CallInfo Name="Source" BlockType="FB">
                <Instance Scope="GlobalVariable"><Component Name="Source_IDB"/></Instance>
              </CallInfo></Call></Parts>
              <Wires><Wire UId="33"><OpenCon UId="34"/><NameCon UId="32" Name="en"/></Wire></Wires>
            </FlgNet></NetworkSource></AttributeList>
            <ObjectList><MultilingualText ID="2" CompositionName="Title"><ObjectList /></MultilingualText></ObjectList>
            </SW.Blocks.CompileUnit></ObjectList></SW.Blocks.OB></Document>
            """);
        var updatedCaller = PlcCopyDocument.AppendCall(caller, 1, "Call target station", new[] { "en-US" }, mappings);
        Require(updatedCaller.Descendants("CallInfo").Select(call => (string?)call.Attribute("Name"))
            .SequenceEqual(new[] { "Source", "Target" }) && updatedCaller.Descendants("Component")
            .Select(component => (string?)component.Attribute("Name")).SequenceEqual(new[] { "Source_IDB", "Target_IDB" }),
            "Append the copied FB and instance call after the existing networks.");
        Require(updatedCaller.Descendants("Text").Single().Value == "Call target station" &&
            updatedCaller.Descendants().Attributes("ID").GroupBy(id => id.Value).All(group => group.Count() == 1),
            "Write the approved title and assign unique document object IDs.");
        caller.Descendants("Parts").Single().Add(new XElement("Part", new XAttribute("Name", "Coil")));
        RequireThrows(() => PlcCopyDocument.AppendCall(caller, 1, "Call target station", new[] { "en-US" }, mappings));

        var db = XDocument.Parse("""
            <Document><SW.Blocks.GlobalDB><AttributeList><Name>Source_Data</Name>
            <Interface><Sections><Section Name="Static"><Member Name="Station" Datatype="Struct">
              <Member Name="Cylinder" Datatype="Struct"><Member Name="Enabled" Datatype="Bool"><StartValue>true</StartValue></Member></Member>
              <Member Name="Unselected" Datatype="Bool" />
            </Member><Member Name="Typed" Datatype="&quot;UDT_Source&quot;" /></Section></Sections></Interface>
            </AttributeList></SW.Blocks.GlobalDB></Document>
            """);
        var members = PlcCopyDocument.Prepare(db, "Target_Data", mappings, new[] { "Station.Cylinder" }, null, out _);
        Require(members.Descendants("Member").Select(m => (string?)m.Attribute("Name"))
            .SequenceEqual(new[] { "Station", "Cylinder", "Enabled" }) && members.Descendants("StartValue").Single().Value == "true",
            "Keep selected member paths, their enclosing structures and start values.");
        RequireThrows(() => PlcCopyDocument.Prepare(db, "Target_Data", mappings, new[] { "Typed.Child" }, null, out _));
        RequireThrows(() => PlcCopyDocument.Prepare(db, "Target_Data", mappings, new[] { "Missing" }, null, out _));
        var readBack = new XElement(duplicate);
        readBack.Element("AttributeList")!.Add(new XElement("Number", 123));
        readBack.SetAttributeValue("ID", 50);
        Require(PlcCopyDocument.Matches(duplicate, readBack), "Ignore assigned block numbers and export object IDs.");
        readBack.Descendants("Text").Single().Value = "Changed";
        Require(!PlcCopyDocument.Matches(duplicate, readBack), "Reject unexpected content changes on readback.");

        var commentedDb = PlcCopyDocument.Item(db);
        var firstMember = commentedDb.Descendants("Member").First();
        firstMember.AddFirst(new XElement("Comment", new XElement("MultiLanguageText", new XAttribute("Lang", "de-DE"), " Movement ")));
        var trimmedDb = new XElement(commentedDb);
        var trimmedComment = trimmedDb.Descendants("MultiLanguageText").Single();
        trimmedComment.Value = "Movement";
        Require(PlcCopyDocument.Matches(commentedDb, trimmedDb), "Accept TIA trimming outer interface comment spaces.");
        trimmedComment.Value = "Different movement";
        Require(!PlcCopyDocument.Matches(commentedDb, trimmedDb), "Reject changed interface comment content.");

        var diagnosticIdb = XElement.Parse("""
            <SW.Blocks.InstanceDB><AttributeList><DBAccessibleFromOPCUA>false</DBAccessibleFromOPCUA>
              <Interface><Sections><Section Name="Static">
                <Member Name="Source_Data.Alarm_O_1" Datatype="SV_State_V2" />
                <Member Name="Source_IDB.Interlock_Merr_1" Datatype="SV_State_V2" />
              </Section></Sections></Interface></AttributeList></SW.Blocks.InstanceDB>
            """);
        PlcCopyDocument.RemapProDiagStateMembers(diagnosticIdb, mappings);
        var rebuiltIdb = new XElement(diagnosticIdb);
        rebuiltIdb.Descendants("DBAccessibleFromOPCUA").Remove();
        var rebuiltStates = rebuiltIdb.Descendants("Section").Single();
        rebuiltStates.ReplaceNodes(rebuiltStates.Elements().Reverse().ToArray());
        Require(rebuiltStates.Elements().First().Attribute("Name")?.Value == "Target_IDB.Interlock_Merr_1" &&
            PlcCopyDocument.Difference(diagnosticIdb, rebuiltIdb, verifiedProDiagInstance: true) == null &&
            !PlcCopyDocument.Matches(diagnosticIdb, rebuiltIdb), "Compare regenerated ProDiag state fields by mapped name only when access was verified.");
        rebuiltStates.Elements().First().SetAttributeValue("Datatype", "Bool");
        Require(PlcCopyDocument.Difference(diagnosticIdb, rebuiltIdb, verifiedProDiagInstance: true) != null,
            "Reject a changed ProDiag state field type.");

        var sourceSupervisions = XDocument.Parse("""
            <Document><SW.Blocks.InstanceDB><AttributeList><Name>Source_IDB</Name><Supervisions><InstSupervisions>
              <InstSupervision><SupervisionId>100</SupervisionId><InstancePath>"Source_IDB".Module</InstancePath>
                <StateStructName>Source_IDB.Module.Alarm1</StateStructName><SupervisedOperand>#Alarm1</SupervisedOperand></InstSupervision>
              <InstSupervision><SupervisionId>101</SupervisionId><InstancePath>"Source_IDB".Module</InstancePath>
                <StateStructName>Source_IDB.Module.Alarm2</StateStructName><SupervisedOperand>#Alarm2</SupervisedOperand></InstSupervision>
            </InstSupervisions></Supervisions></AttributeList></SW.Blocks.InstanceDB></Document>
            """);
        var remappedSupervisions = PlcCopyDocument.Item(PlcCopyDocument.Prepare(sourceSupervisions, "Target_IDB", mappings, Array.Empty<string>(), null, out _));
        Require(remappedSupervisions.Descendants("InstancePath").All(path => path.Value == "\"Target_IDB\".Module") &&
            remappedSupervisions.Descendants("StateStructName").All(name => name.Value.StartsWith("Target_IDB.Module.", StringComparison.Ordinal)),
            "Rebind instance supervision metadata to the copied instance DB.");
        var actualSupervisions = new XElement(remappedSupervisions);
        var supervisionList = actualSupervisions.Descendants("InstSupervisions").Single();
        supervisionList.ReplaceNodes(supervisionList.Elements().Reverse().ToArray());
        int nextId = 1;
        foreach (var id in supervisionList.Descendants("SupervisionId")) id.SetValue(nextId++);
        Require(PlcCopyDocument.Matches(remappedSupervisions, actualSupervisions), "Allow reordered local supervisions with freshly allocated alarm IDs.");
        supervisionList.Descendants("SupervisedOperand").First().Value = "#Unexpected";
        Require(!PlcCopyDocument.Matches(remappedSupervisions, actualSupervisions), "Reject a changed local supervision operand.");

        var graph = XDocument.Parse("""
            <Document><SW.Blocks.FB><AttributeList><Name>Source</Name></AttributeList>
              <ObjectList><SW.Blocks.CompileUnit><AttributeList><NetworkSource><Graph>
                <Sequence><Steps><Step Number="1" Init="true"/></Steps></Sequence>
                <Sequence><Steps><Step Number="10" Init="true"/></Steps><Connections><Connection>
                  <NodeFrom><StepRef Number="10"/></NodeFrom><NodeTo><EndConnection/></NodeTo><LinkType>Direct</LinkType>
                </Connection></Connections></Sequence>
              </Graph></NetworkSource></AttributeList></SW.Blocks.CompileUnit></ObjectList>
            </SW.Blocks.FB></Document>
            """);
        var selectedGraph = PlcCopyDocument.Prepare(graph, "Target", mappings, Array.Empty<string>(), 2, out _);
        Require(selectedGraph.Descendants("Sequence").Count() == 1 &&
            selectedGraph.Descendants("Step").Single().Attribute("Number")?.Value == "10",
            "Copy only the selected self-contained GRAPH sequence.");
        graph.Descendants("EndConnection").Single().ReplaceWith(new XElement("StepRef", new XAttribute("Number", 1)));
        RequireThrows(() => PlcCopyDocument.Prepare(graph, "Target", mappings, Array.Empty<string>(), 2, out _));
        fb.Descendants("SW.Blocks.CompileUnit").Single().Add(new XElement("Token", new XAttribute("Text", "\"Source_Data\"")));
        RequireThrows(() => PlcCopyDocument.Prepare(fb, "Target", mappings, Array.Empty<string>(), null, out _));
        ProDiagCopy();
    }

    private static void ProDiagCopy()
    {
        XNamespace spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XNamespace packageRelations = "http://schemas.openxmlformats.org/package/2006/relationships";
        XNamespace documentRelations = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        using var data = new MemoryStream();
        XElement Row(int row, params string[] values) => new(spreadsheet + "row", new XAttribute("r", row),
            values.Select((value, index) => new XElement(spreadsheet + "c", new XAttribute("r", (char)('A' + index) + row.ToString()),
                new XAttribute("t", "inlineStr"), new XElement(spreadsheet + "is", new XElement(spreadsheet + "t", value)))));
        XDocument Worksheet(params XElement[] rows) => new(new XElement(spreadsheet + "worksheet", new XElement(spreadsheet + "sheetData", rows)));
        using (var archive = new ZipArchive(data, ZipArchiveMode.Create, true))
        {
            void Write(string path, XDocument xml)
            {
                using var entry = archive.CreateEntry(path).Open();
                xml.Save(entry);
            }
            Write("xl/workbook.xml", new XDocument(new XElement(spreadsheet + "workbook",
                new XElement(spreadsheet + "sheets",
                    new XElement(spreadsheet + "sheet", new XAttribute("name", "ProDiag Supervisions"), new XAttribute(documentRelations + "id", "r1")),
                    new XElement(spreadsheet + "sheet", new XAttribute("name", "ProDiag Settings"), new XAttribute(documentRelations + "id", "r2"))))));
            Write("xl/_rels/workbook.xml.rels", new XDocument(new XElement(packageRelations + "Relationships",
                new XElement(packageRelations + "Relationship", new XAttribute("Id", "r1"), new XAttribute("Target", "worksheets/sheet1.xml")),
                new XElement(packageRelations + "Relationship", new XAttribute("Id", "r2"), new XAttribute("Target", "worksheets/sheet2.xml")))));
            Write("xl/worksheets/sheet1.xml", Worksheet(
                Row(1, "ProDiag FB Namespace", "ProDiag FB Name", "ID", "Supervised tag", "BelongsToUnit",
                    "Condition 1", "Condition 2", "Condition 3", "Tag 1 (SD_4)", "Tag 2 (SD_5)", "Tag 3 (SD_6)", "Event text"),
                Row(2, "", "Source", "740", "\"Source_Status\".Station.Warning", "", "", "Shared.Ready", "", "", "", "", "Source_Status")));
            Write("xl/worksheets/sheet2.xml", Worksheet(
                Row(1, "ProDiag FB", "Version", "Initial value acquisition", "Use central time stamp", "Global enabler"),
                Row(2, "\"Source\"", "V2.0", "False", "True", "\"Source_Status\".Enable"),
                Row(3, "ProDiag FB", "Category", "Category enabler", "Acknowledge tag", "Display class"),
                Row(4, "\"Source\"", "1", "", "\"GlobalFlags\".Reset", "2")));
        }
        using (var archive = new ZipArchive(data, ZipArchiveMode.Read, true))
        {
            var workbook = new PlcProDiagWorkbook(archive);
            RequireThrows(() => workbook.Map("Source", "Target", new Dictionary<string, string>(), out _));
        }
        string expected;
        using (var archive = new ZipArchive(data, ZipArchiveMode.Update, true))
        {
            var workbook = new PlcProDiagWorkbook(archive);
            Require(workbook.Snapshot(true).Contains("740"), "Include source monitoring IDs in the source snapshot.");
            var references = workbook.Map("Source", "Target", new Dictionary<string, string> { ["Source_Status"] = "Target_Status" }, out var sourceReferences);
            Require(workbook.SupervisionCount == 1 && references.SequenceEqual(new[] { "GlobalFlags", "Shared", "Target_Status" }),
                "Report the copied and shared operands of the monitoring and settings.");
            Require(sourceReferences.Contains("Source_Status") && !sourceReferences.Contains("Target_Status"),
                "Validate explicit bindings against the source operands.");
            expected = workbook.Snapshot(false);
            Require(!expected.Contains("740") && expected.Contains("\"Target_Status\".Station.Warning") &&
                expected.Contains("\"Target_Status\".Enable") && expected.Contains("Source_Status"),
                "Assign new monitoring IDs and rewrite symbols while preserving human-readable texts.");
            workbook.SaveChanges(archive);
        }
        using (var archive = new ZipArchive(data, ZipArchiveMode.Read, true))
        {
            Require(new PlcProDiagWorkbook(archive).Snapshot(false) == expected, "Read back prepared worksheet values consistently.");
        }
        Require(PlcProDiagWorkbook.Difference(expected, expected) == null &&
            PlcProDiagWorkbook.Difference(expected, expected.Replace("D:4:True", "D:5:False"))?
                .Contains("ProDiag settings") == true,
            "Locate an unexpected change in a ProDiag settings field.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void RequireThrows(Action action)
    {
        try { action(); }
        catch (FormatException) { return; }
        throw new InvalidOperationException("An unsupported selection must be rejected.");
    }
}
