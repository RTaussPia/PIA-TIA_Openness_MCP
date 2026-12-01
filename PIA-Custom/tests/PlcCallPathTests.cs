using System;
using System.Collections.Generic;
using System.Linq;
using Pia.Custom;
using TiaMcpServer.ModelContextProtocol;

internal static class PlcCallPathTests
{
    private const string Root = "Library/FB_Subcycle";
    private const string Wrapper = "Shared/FB_Wrapper";
    private const string SecondWrapper = "Templates/FB_Wrapper";
    private const string Station = "Area/ST100/Station_Ias";

    internal static void Run()
    {
        var fixture = new Dictionary<string, CrossReferenceEntry[]>
        {
            [Root] = new[]
            {
                Reference(Wrapper, "Program code"), Reference(Wrapper, "Program code"), Reference(SecondWrapper, "NW2"),
                Reference("Area/ST200/Direct_Ias", "NW3"), Reference("Area/ST300/Declared_Ias", "Static", "Multiinstance"),
                Reference("Shared/Outgoing", "NW1", direction: "Uses"), Reference("Shared/Unknown", "", plc: "OtherPLC"),
                new CrossReferenceEntry { ReferenceName = "[Object unavailable]", ReferenceType = "UsedBy", Access = "Call" }
            },
            [Wrapper] = new[]
            {
                Reference(Station, "NW9"), Reference(Station, "NW10"), Reference(Root, "Recursion")
            },
            [SecondWrapper] = new[] { Reference(Station, "NW7") }
        };

        var report = PlcCallPaths.Read("PLC", "Programmbausteine", Root, PlcCallPaths.Direction.Callers, 2,
            new[] { "Area/ST100", "Area/ST200", "Area/ST300" }, Array.Empty<string>(), _ => true,
            path => new(fixture[path], complete: path != SecondWrapper), default);
        Require(report.Chains.Count == 5 && report.CheckedBlockCount == 3, "Visit each wrapper once and stop at station folders.");
        var station = report.Chains.Where(chain => chain.StopFolder == "Area/ST100").ToArray();
        Require(station.Length == 2 && station.All(chain => chain.Links[0].CallerPath == Station &&
            chain.Links[1].CalleePath == Root), "Preserve both exact station-to-library chains through same-named wrappers.");
        var throughShared = station.Single(chain => chain.Links[0].CalleePath == Wrapper);
        Require(throughShared.Links[0].Locations.SequenceEqual(new[] { "NW9", "NW10" }) &&
            throughShared.Links[1].Locations.Single() == "Program code" && throughShared.Links[1].Count == 2,
            "Preserve distinct code locations and count repeated call references without duplicate chains.");
        Require(report.Chains.Single(chain => chain.StopFolder == "Area/ST200").Links.Length == 1,
            "Keep direct station calls.");
        Require(report.Declarations.Single().ProjectObjectPath == "Area/ST300/Declared_Ias" &&
            !report.Chains.Any(chain => chain.StopFolder == "Area/ST300"), "Do not turn declarations into calls.");
        Require(!report.Complete && report.Issues.Any(issue => issue.Reason == "cycle") &&
            report.Issues.Any(issue => issue.Reason == "unresolvedCaller" && issue.Count == 2) &&
            report.Issues.Any(issue => issue.Reason == "crossReferencesIncomplete" && issue.Path == SecondWrapper),
            "Keep confirmed chains while reporting lost targets, cross-PLC references, cycles, and partial lookups.");

        var shortReport = PlcCallPaths.Read("PLC", "Programmbausteine", Root, PlcCallPaths.Direction.Callers, 1,
            Array.Empty<string>(), Array.Empty<string>(),
            path => path != SecondWrapper, _ => new(fixture[Root], complete: true), default);
        Require(!shortReport.Complete && shortReport.CheckedBlockCount == 1 &&
            shortReport.Issues.Any(issue => issue.Reason == "depthLimit") &&
            !shortReport.Chains.Any(chain => chain.Links[0].CallerPath == SecondWrapper),
            "Depth limits and missing exact block identities cannot silently complete a scan.");

        CheckGenericPaths();
    }

    private static void CheckGenericPaths()
    {
        const string main = "Program/OB1";
        const string line = "Control/FB_Line";
        const string check = "Parts/FC_CheckPart";
        const string declared = "Parts/FB_DeclaredOnly";
        var fixture = new Dictionary<string, CrossReferenceEntry[]>
        {
            [main] = new[] { Reference(line, "NW2", direction: "Uses") },
            [line] = new[]
            {
                Reference(main, "NW2"), Reference(check, "NW4", direction: "Uses"),
                Reference(declared, "Static", "Multiinstance", "Uses"),
                new CrossReferenceEntry { ReferenceName = "Unresolved", ReferenceType = "Uses", Access = "Call" }
            },
            [check] = new[] { Reference(line, "NW4") },
            [declared] = Array.Empty<CrossReferenceEntry>()
        };

        PlcCallPaths.Report Read(string seed, PlcCallPaths.Direction direction, string endpoint) =>
            PlcCallPaths.Read("PLC", "Programmbausteine", seed, direction, 2, Array.Empty<string>(), new[] { endpoint },
                fixture.ContainsKey, path => new(fixture[path], complete: true), default);

        var forward = Read(main, PlcCallPaths.Direction.Callees, check);
        var reverse = Read(check, PlcCallPaths.Direction.Callers, main);
        var forwardPath = forward.Chains.Single(chain => chain.StopBlock == check);
        var reversePath = reverse.Chains.Single(chain => chain.StopBlock == main);
        Require(forwardPath.Links.Select(link => (link.CallerPath, link.CalleePath)).SequenceEqual(new[] { (main, line), (line, check) }) &&
            forwardPath.Links.Select(link => (link.CallerPath, link.CalleePath, link.Locations.Single())).SequenceEqual(
                reversePath.Links.Select(link => (link.CallerPath, link.CalleePath, link.Locations.Single()))),
            "Both directions must report the same ordered call links and locations.");
        Require(forward.Declarations.Single().ProjectObjectPath == line && forward.Declarations.Single().CalleePath == declared &&
            !forward.Chains.SelectMany(chain => chain.Links).Any(link => link.CalleePath == declared),
            "A forward declaration is reported separately from an executable call.");
        Require(!forward.Complete && forward.Issues.Any(issue => issue.Reason == "unresolvedCallee") && reverse.Complete,
            "An unresolved callee affects only the traversal in which it was observed.");
        var earlyStop = Read(main, PlcCallPaths.Direction.Callees, line);
        Require(earlyStop.Complete && earlyStop.CheckedBlockCount == 1 && earlyStop.Chains.Single().StopBlock == line,
            "An exact stop block must end its traversal branch without reading that block's cross-references.");
    }

    private static CrossReferenceEntry Reference(string path, string location, string access = "Call",
        string direction = "UsedBy", string plc = "PLC")
    {
        int slash = path.LastIndexOf('/');
        return new CrossReferenceEntry
        {
            ReferenceName = path.Substring(slash + 1), ReferencePath = plc + "\\Program blocks\\" + path.Substring(0, slash).Replace('/', '\\'),
            ReferenceLocation = location, ReferenceType = direction, Access = access
        };
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
