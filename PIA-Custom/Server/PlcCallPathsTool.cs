using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using ModelContextProtocol.Server;
using TiaMcpServer.ModelContextProtocol;
using Core = TiaMcpServer.ModelContextProtocol.McpServer;

namespace Pia.Custom;

public static class PlcCallPathsTool
{
    [McpServerTool(Name = "GetPlcCallPaths"), Description("Trace direct and indirect PLC block calls in either direction. Reports links, call locations, instance declarations, and incomplete branches. Read-only. Use GetExport for paged results.")]
    public static object GetPlcCallPaths(
        [Description("Exact PLC software name from GetProjectStructure.")] string softwarePath,
        [Description("Exact program-block path relative to the program-block root.")] string blockPath,
        [Description("callers finds callers of the start block; callees follows calls from it. Default callers.")] string direction = "callers",
        [Description("Maximum number of call links from the start block. Range 1 to 6. Default 2.")] int maxDepth = 2,
        [Description("Optional exact program folder paths to stop at. At most 64.")] string[]? stopFolders = null,
        [Description("Optional exact program-block paths to stop at. At most 64.")] string[]? stopBlocks = null,
        CancellationToken cancellationToken = default)
    {
        direction = (direction ?? "").Trim().ToLowerInvariant();
        if (direction is not ("callers" or "callees")) return new { status = "invalidDirection" };
        return Read(softwarePath, blockPath, direction, maxDepth, stopFolders, stopBlocks, legacy: false, cancellationToken);
    }

    internal static object Read(string softwarePath, string blockPath, string direction, int maxDepth,
        string[]? stopFolders, string[]? stopBlocks, bool legacy, CancellationToken cancellationToken)
    {
        if (maxDepth < 1 || maxDepth > 6) return new { status = "invalidDepth", minimum = 1, maximum = 6 };
        softwarePath = (softwarePath ?? "").Trim();
        blockPath = (blockPath ?? "").Trim();
        var validation = PlcInspectionTools.ValidateBlockPaths(softwarePath, blockPath);
        if (validation != null) return validation;
        if (!ValidPath(blockPath)) return new { status = "invalidBlockPath" };
        var folders = stopFolders ?? Array.Empty<string>();
        if (folders.Length > 64 || folders.Any(folder => !ValidPath(folder))) return new { status = "invalidStopFolders" };
        folders = folders.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(folder => folder.Length).ToArray();
        var terminalBlocks = stopBlocks ?? Array.Empty<string>();
        if (terminalBlocks.Length > 64 || terminalBlocks.Any(path => !ValidPath(path))) return new { status = "invalidStopBlocks" };
        var mode = direction == "callers" ? PlcCallPaths.Direction.Callers : PlcCallPaths.Direction.Callees;

        return ProjectSession.WithOpenProject(project => PlcInspectionTools.WithOpenBlock(project, softwarePath, blockPath, (plc, block, path) =>
        {
            var report = PlcCallPaths.Read(plc.Name, plc.BlockGroup.Name, path, mode, maxDepth, folders, terminalBlocks, objectPath =>
            {
                try
                {
                    var related = Core.Portal.GetBlock(plc.Name, objectPath);
                    return related != null && PlcInspectionTools.ExactBlockPath(plc, related, objectPath);
                }
                catch (Exception exception) when (!PortalFailureClassifier.IsPortalProcessLost(exception)) { return false; }
            }, target =>
            {
                try
                {
                    var result = Core.GetCrossReferences(plc.Name, target, "Block", "ObjectsWithReferences");
                    return new PlcCallPaths.Snapshot(result.Items?.ToArray() ?? Array.Empty<CrossReferenceEntry>(), result.Complete && result.Items != null);
                }
                catch (Exception exception) when (!PortalFailureClassifier.IsPortalProcessLost(exception))
                {
                    return new PlcCallPaths.Snapshot(Array.Empty<CrossReferenceEntry>(), false);
                }
            }, cancellationToken);

            var chains = report.Chains.Select(chain =>
            {
                var links = chain.Links.Select(link => new
                {
                    callerPath = link.CallerPath, calleePath = link.CalleePath,
                    locations = link.Locations, count = link.Count
                }).ToArray();
                return legacy ? (object)new { depth = links.Length, stopFolder = chain.StopFolder, links } :
                    new { depth = links.Length, stopFolder = chain.StopFolder, stopBlock = chain.StopBlock, links };
            }).ToArray();
            var response = new Dictionary<string, object>
            {
                ["status"] = "report", ["project"] = project.Name, ["softwarePath"] = plc.Name,
                ["blockPath"] = path, ["maxDepth"] = maxDepth,
                ["complete"] = report.Complete, ["checkedBlockCount"] = report.CheckedBlockCount, ["chains"] = chains,
                ["instanceDeclarations"] = report.Declarations.Select(declaration => new
                {
                    projectObjectPath = declaration.ProjectObjectPath, calleePath = declaration.CalleePath,
                    access = declaration.Access, locations = declaration.Locations
                }).ToArray(),
                ["issues"] = report.Issues.Select(issue => new { blockPath = issue.Path, reason = issue.Reason, count = issue.Count }).ToArray()
            };
            if (!legacy) response.Add("direction", direction);
            return response;
        }));
    }

    private static bool ValidPath(string? path) => !string.IsNullOrWhiteSpace(path) && path!.Length <= 2048 &&
        path.IndexOf('\\') < 0 && !path.Split('/').Any(part => string.IsNullOrWhiteSpace(part) || part == "." || part == "..");
}
