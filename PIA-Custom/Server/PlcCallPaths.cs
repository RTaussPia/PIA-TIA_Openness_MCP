using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using TiaMcpServer.ModelContextProtocol;

namespace Pia.Custom;

internal static class PlcCallPaths
{
    internal enum Direction { Callers, Callees }

    private const int MaxCheckedBlocks = 64;
    private const int MaxResolvedPaths = 512;
    private const int MaxChains = 512;
    private const int MaxDeclarations = 512;
    private const int MaxLocations = 32;
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

    internal static Report Read(string softwarePath, string blockGroupName, string blockPath, Direction direction, int maxDepth,
        string[] stopFolders, string[] stopBlocks, Func<string, bool> exists, Func<string, Snapshot> readReferences,
        CancellationToken cancellation)
    {
        var report = new Report();
        bool findCallers = direction == Direction.Callers;
        string referenceDirection = findCallers ? "UsedBy" : "Uses";
        var terminalBlocks = new HashSet<string>(stopBlocks, PathComparer);
        var resolved = new Dictionary<string, bool>(PathComparer) { [blockPath] = true };
        var readers = new Dictionary<string, AdjacentBlock[]>(PathComparer);
        var ancestors = new HashSet<string>(PathComparer) { blockPath };
        var chain = new List<Link>();

        bool IsCall(CrossReferenceEntry row) => row.ReferenceType == referenceDirection && row.Access == "Call";

        bool IsDeclaration(CrossReferenceEntry row) => row.ReferenceType == (findCallers ? "TypeInstance" : "InstanceType") ||
            row.ReferenceType == referenceDirection && row.Access is "Multiinstance" or "Instance";

        bool Resolve(string path)
        {
            if (resolved.TryGetValue(path, out bool found)) return found;
            found = exists(path);
            resolved.Add(path, found);
            return found;
        }

        AdjacentBlock[] ReadAdjacentBlocks(string target)
        {
            if (readers.TryGetValue(target, out var cached)) return cached;
            if (readers.Count >= MaxCheckedBlocks)
            {
                report.AddIssue(target, "blockLimit");
                return Array.Empty<AdjacentBlock>();
            }
            var snapshot = readReferences(target);
            if (!snapshot.Complete) report.AddIssue(target, "crossReferencesIncomplete");
            int unclassified = snapshot.Rows.Count(row => string.IsNullOrEmpty(row.ReferenceType) ||
                row.ReferenceType == referenceDirection && string.IsNullOrEmpty(row.Access));
            if (unclassified > 0) report.AddIssue(target, "unclassifiedReference", unclassified);
            var adjacent = snapshot.Rows.Where(row => IsCall(row) || IsDeclaration(row)).GroupBy(row => (
                Path: ResolvePath(softwarePath, blockGroupName, row),
                Access: IsCall(row) ? "Call" : row.Access ?? row.ReferenceType ?? "Instance",
                Declaration: IsDeclaration(row)));
            var found = new List<AdjacentBlock>();
            foreach (var group in adjacent)
            {
                cancellation.ThrowIfCancellationRequested();
                var path = group.Key.Path;
                if (path != null && resolved.Count >= MaxResolvedPaths && !resolved.ContainsKey(path))
                {
                    report.AddIssue(target, "resolutionLimit", group.Count());
                    continue;
                }
                if (path == null || !Resolve(path))
                {
                    string reason = group.Key.Declaration ? "unresolvedInstance" : findCallers ? "unresolvedCaller" : "unresolvedCallee";
                    report.AddIssue(target, reason, group.Count());
                    continue;
                }
                var locations = group.Select(row => row.ReferenceLocation ?? "").Where(value => value.Length > 0)
                    .Distinct(StringComparer.Ordinal).Take(MaxLocations + 1).ToArray();
                if (locations.Length > MaxLocations)
                {
                    report.AddIssue(target, "locationLimit");
                    Array.Resize(ref locations, MaxLocations);
                }
                if (group.Key.Declaration)
                {
                    if (report.Declarations.Count >= MaxDeclarations) report.AddIssue(target, "declarationLimit");
                    else report.Declarations.Add(new(findCallers ? path : target, findCallers ? target : path, group.Key.Access, locations));
                    continue;
                }
                found.Add(new(path, locations, group.Count()));
            }
            var result = found.OrderBy(block => block.Path, PathComparer).ToArray();
            readers.Add(target, result);
            return result;
        }

        void Visit(string target)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var adjacent in ReadAdjacentBlocks(target))
            {
                if (report.Chains.Count >= MaxChains)
                {
                    report.AddIssue(target, "chainLimit");
                    return;
                }
                if (!ancestors.Add(adjacent.Path))
                {
                    report.AddIssue(adjacent.Path, "cycle");
                    continue;
                }
                chain.Add(new(findCallers ? adjacent.Path : target, findCallers ? target : adjacent.Path, adjacent.Locations, adjacent.Count));
                string? stopFolder = stopFolders.FirstOrDefault(folder => adjacent.Path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase));
                string? stopBlock = terminalBlocks.Contains(adjacent.Path) ? adjacent.Path : null;
                var links = findCallers ? chain.AsEnumerable().Reverse().ToArray() : chain.ToArray();
                report.Chains.Add(new(links, stopFolder, stopBlock));
                if (stopFolder == null && stopBlock == null)
                {
                    if (chain.Count < maxDepth) Visit(adjacent.Path);
                    else report.AddIssue(adjacent.Path, "depthLimit");
                }
                chain.RemoveAt(chain.Count - 1);
                ancestors.Remove(adjacent.Path);
            }
        }

        Visit(blockPath);
        report.CheckedBlockCount = readers.Count;
        return report;
    }

    private static string? ResolvePath(string softwarePath, string blockGroupName, CrossReferenceEntry row)
    {
        string? name = row.ReferenceName;
        if (string.IsNullOrWhiteSpace(name) || name == "." || name == ".." || name!.IndexOfAny(new[] { '/', '\\' }) >= 0)
            return null;
        var parts = (row.ReferencePath ?? "").Replace('\\', '/').Split('/');
        if (parts.Length < 2 || !PathComparer.Equals(parts[0], softwarePath) ||
            parts.Any(part => string.IsNullOrWhiteSpace(part) || part == "." || part == "..")) return null;
        bool IsProgramGroup(string part) => PathComparer.Equals(part, blockGroupName) ||
            PathComparer.Equals(part, "Program blocks") || PathComparer.Equals(part, "Programmbausteine");
        string prefix = "";
        int group = 1;
        if (parts.Length >= 4 && (PathComparer.Equals(parts[1], "Software units") || PathComparer.Equals(parts[1], "Software-Einheiten")))
        {
            prefix = "Software units/" + parts[2] + "/";
            group = 3;
        }
        if (!IsProgramGroup(parts[group])) return null;
        var folders = string.Join("/", parts.Skip(group + 1));
        return prefix + (folders.Length == 0 ? "" : folders + "/") + name;
    }

    internal sealed class Snapshot(CrossReferenceEntry[] rows, bool complete)
    {
        public CrossReferenceEntry[] Rows { get; } = rows;
        public bool Complete { get; } = complete;
    }

    private sealed class AdjacentBlock(string path, string[] locations, int count)
    {
        public string Path { get; } = path;
        public string[] Locations { get; } = locations;
        public int Count { get; } = count;
    }

    internal sealed class Link(string callerPath, string calleePath, string[] locations, int count)
    {
        public string CallerPath { get; } = callerPath;
        public string CalleePath { get; } = calleePath;
        public string[] Locations { get; } = locations;
        public int Count { get; } = count;
    }

    internal sealed class Chain(Link[] links, string? stopFolder, string? stopBlock)
    {
        public Link[] Links { get; } = links;
        public string? StopFolder { get; } = stopFolder;
        public string? StopBlock { get; } = stopBlock;
    }

    internal sealed class Declaration(string projectObjectPath, string calleePath, string access, string[] locations)
    {
        public string ProjectObjectPath { get; } = projectObjectPath;
        public string CalleePath { get; } = calleePath;
        public string Access { get; } = access;
        public string[] Locations { get; } = locations;
    }

    internal sealed class Report
    {
        private readonly Dictionary<(string Path, string Reason), int> issues = new();
        public bool Complete => issues.Keys.All(issue => issue.Reason == "cycle");
        public int CheckedBlockCount { get; set; }
        public List<Chain> Chains { get; } = new();
        public List<Declaration> Declarations { get; } = new();
        public IEnumerable<(string Path, string Reason, int Count)> Issues =>
            issues.Select(issue => (issue.Key.Path, issue.Key.Reason, issue.Value));

        internal void AddIssue(string path, string reason, int count = 1)
        {
            var key = (path, reason);
            issues.TryGetValue(key, out int previous);
            issues[key] = previous + count;
        }
    }
}
