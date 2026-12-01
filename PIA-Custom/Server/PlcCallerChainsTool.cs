using System.ComponentModel;
using System.Threading;
using ModelContextProtocol.Server;

namespace Pia.Custom;

public static class PlcCallerChainsTool
{
    [McpServerTool(Name = "GetPlcCallerChains"), Description("Trace incoming PLC block calls through shared FBs and templates to station folders. Reports direct and indirect chains, instance declarations, and incomplete branches. Read-only. Use GetExport for paged results.")]
    public static object GetPlcCallerChains(
        [Description("Exact PLC software name from GetProjectStructure.")] string softwarePath,
        [Description("Exact program-block path relative to the program-block root.")] string blockPath,
        [Description("Maximum number of call links from the target. Range 1 to 6. Default 2.")] int maxDepth = 2,
        [Description("Optional exact program folder paths to stop at, such as confirmed station folders. At most 64.")]
        string[]? stopFolders = null, CancellationToken cancellationToken = default) =>
        PlcCallPathsTool.Read(softwarePath, blockPath, "callers", maxDepth, stopFolders, null, legacy: true, cancellationToken);
}
