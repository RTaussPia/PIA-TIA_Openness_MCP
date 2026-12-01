using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ModelContextProtocol.Server;
using Siemens.Engineering;
using Siemens.Engineering.Compiler;
using Siemens.Engineering.Library.Types;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.Types;
using Core = TiaMcpServer.ModelContextProtocol.McpServer;
using static Pia.Custom.PlcInterfaceReader;

namespace Pia.Custom;

public sealed class PlcCopyObject
{
    [Description("Object kind: block or type.")] public string Kind { get; set; } = "";
    [Description("Exact program-block or PLC data-type path, relative to its respective root.")] public string SourcePath { get; set; } = "";
    [Description("New symbol name.")] public string TargetName { get; set; } = "";
    [Description("Existing target folder within the corresponding object tree. Empty means the root.")] public string TargetFolder { get; set; } = "";
    [Description("Create this target folder under an existing parent. Supported for PLC data types.")] public bool CreateTargetFolder { get; set; }
}

public sealed class PlcCopyBinding
{
    [Description("External PLC block or data-type symbol referenced by the source.")] public string Source { get; set; } = "";
    [Description("Existing PLC symbol of the same kind to use in the copy.")] public string Target { get; set; } = "";
}

public sealed class PlcCopyCall
{
    [Description("Exact path of the existing FBD caller.")] public string CallerPath { get; set; } = "";
    [Description("One-based network containing the original standalone call.")] public int SourceNetwork { get; set; }
    [Description("Title for the copied call network in the project's editing language.")] public string NetworkTitle { get; set; } = "";
}

public static class PlcCopyTool
{
    private const int MaximumObjects = 64;
    private static readonly Regex SymbolName = new(@"^[\p{L}\p{Nd}_]{1,125}\z", RegexOptions.CultureInvariant);
    private static CopyPlan? pendingPlan;

    [McpServerTool(Name = "PlanPlcCopy"), Description("Preview copying PLC objects in a saved V21 project. Select a station folder, block, or PLC data type. Reports new names, internal and external references, and unsupported objects.")]
    public static object PlanPlcCopy(
        [Description("Exact PLC software name for both source and destination.")] string softwarePath,
        [Description("Source kind: station, block, or type. GRAPH and DB objects use block.")] string kind,
        [Description("Exact source path relative to the program-block or PLC data-type root.")] string sourcePath,
        [Description("Existing destination folder relative to the same root. Empty selects the root.")] string targetFolder,
        [Description("New object name or station symbol prefix.")] string targetName,
        [Description("Exact source station symbol prefix. Required with kind=station.")] string sourcePrefix = "",
        [Description("New station folder name under targetFolder. Defaults to targetName.")] string stationFolder = "",
        [Description("Explicit additional blocks, instance DBs or data types to copy.")] PlcCopyObject[]? additionalObjects = null,
        [Description("Optional local member paths for a copied global DB. Paths are dot-separated.")] string[]? selectedMembers = null,
        [Description("Optional one-based index of an independent GRAPH sequence to copy into a new GRAPH block.")] int? sequence = null,
        [Description("Optional explicit rebinding of external PLC block or PLC data-type symbols. Unlisted external references retain their symbols.")] PlcCopyBinding[]? externalBindings = null,
        [Description("Optional standalone FBD call to append after copying its FB and instance DB.")] PlcCopyCall? call = null)
    {
        additionalObjects ??= Array.Empty<PlcCopyObject>();
        selectedMembers ??= Array.Empty<string>();
        externalBindings ??= Array.Empty<PlcCopyBinding>();
        if (!ValidText(softwarePath, 512)) return new { status = "invalidSoftwarePath" };
        if (kind is not ("station" or "block" or "type")) return new { status = "invalidKind" };
        if (!ValidPath(sourcePath) || (targetFolder != "" && !ValidPath(targetFolder)) || !ValidSymbol(targetName))
            return new { status = "invalidTarget" };
        if (kind == "station" ? !ValidSymbol(sourcePrefix) || (stationFolder != "" && !ValidSegment(stationFolder))
            : sourcePrefix != "" || stationFolder != "")
            return new { status = "invalidStationMapping" };
        if (additionalObjects.Length >= MaximumObjects || additionalObjects.Any(item =>
            item == null || item.Kind is not ("block" or "type") || !ValidPath(item.SourcePath) ||
            !ValidSymbol(item.TargetName) || (item.TargetFolder != "" && !ValidPath(item.TargetFolder)) ||
            (item.CreateTargetFolder && (item.Kind != "type" || item.TargetFolder == ""))))
            return new { status = "invalidAdditionalObjects", maximum = MaximumObjects - 1 };
        if (selectedMembers.Length > MaximumObjects || selectedMembers.Any(path =>
            !ValidText(path, 512) || path.Split('.').Length > 16 || path.Split('.').Any(segment => !ValidSegment(segment))) ||
            sequence <= 0 || ((selectedMembers.Length != 0 || sequence.HasValue) && kind != "block") ||
            (selectedMembers.Length != 0 && sequence.HasValue))
            return new { status = "invalidSelection" };
        if (externalBindings.Length > MaximumObjects || externalBindings.Any(binding =>
            binding == null || !ValidSymbol(binding.Source) || !ValidSymbol(binding.Target)) ||
            externalBindings.Select(binding => binding.Source).Distinct(StringComparer.OrdinalIgnoreCase).Count() != externalBindings.Length)
            return new { status = "invalidExternalBindings", maximum = MaximumObjects };
        if (call != null && (!ValidPath(call.CallerPath) || call.SourceNetwork < 1 || !ValidText(call.NetworkTitle, 250)))
            return new { status = "invalidCall" };

        var request = new CopyRequest(softwarePath, kind, sourcePath, targetFolder, targetName, sourcePrefix,
            stationFolder == "" ? targetName : stationFolder, additionalObjects, selectedMembers, sequence, externalBindings, call);
        return ProjectSession.WithSavedProject(false, project =>
        {
            var result = Prepare(project, request);
            if (!(result is CopyPlan plan)) return result;
            pendingPlan = plan;
            return new { status = "preview", planId = plan.Id, project = project.Name, softwarePath, kind,
                sourcePath, targetPath = kind == "station" ? PathIn(targetFolder, request.StationFolder) : PathIn(targetFolder, targetName),
                selectedMembers, sequence, externalBindings, newFolders = plan.NewFolders, newTypeFolders = plan.NewTypeFolders,
                call = plan.Call?.Preview,
                objects = plan.Items.Select(item => new { item.Source.Path, item.Source.Kind, targetPath = item.TargetPath,
                    targetName = item.Source.TargetName, objectType = PlcCopyDocument.Item(item.Original).Name.LocalName,
                    instanceOf = InstanceOwner(item.Prepared), assignedProDiag = AssignedProDiag(item.Prepared),
                    stationName = item.StationNameChanged ? targetName : null,
                    internalReferences = item.Internal, externalReferences = item.External }).ToArray(),
                proDiag = plan.Diagnostics.Select(item => new { item.Source.Path,
                    targetPath = PathIn(item.Source.TargetFolder, item.Source.TargetName),
                    item.Plan.SupervisionCount, references = item.Plan.References }).ToArray() };
        });
    }

    [McpServerTool(Name = "ApplyPlcCopy"), Description("Create and verify the exact approved PLC copy in the saved offline project. Compiles new blocks if necessary for readback. Does not run a full PLC compilation or save.")]
    public static object ApplyPlcCopy(
        [Description("ID returned by PlanPlcCopy in this server session.")] string planId,
        [Description("Set true only after explicit approval of the copy, including external references.")] bool approved)
    {
        if (!approved) return new { status = "approvalRequired" };
        var plan = pendingPlan;
        if (plan == null || !Guid.TryParseExact(planId, "D", out var id) || id != plan.Id)
            return new { status = "planNotFound" };

        return ProjectSession.WithOpenProject(project =>
        {
            if (!project.Equals(plan.Project)) return new { status = "projectChanged" };
            if (!(project.Parent is TiaPortal portal) || !(project is ITransactionSupport transactionProject))
                return new { status = "transactionUnavailable" };
            using var access = portal.ExclusiveAccess("Create approved PLC object copies");
            var saved = ProjectSession.CheckSaved(project, false);
            if (saved != null) return saved;
            if (Core.Portal.GetOnlineState(plan.Request.SoftwarePath).State != "Offline")
                return new { status = "offlineRequired" };
            var current = Prepare(project, plan.Request);
            if (!(current is CopyPlan ready)) return current;
            if (!MatchesPlan(plan, ready)) return new { status = "stalePlan" };

            string? currentPath = null;
            string operation = "createFolders";
            bool committing = false;
            bool copiesCommitted = false;
            var copied = new List<IEngineeringObject>();
            var diagnosticBlocks = new List<FB>();
            try
            {
                using var workspace = new PlcSourceWorkspace();
                using (var transaction = access.Transaction(transactionProject, "Copy approved PLC objects"))
                {
                    foreach (var folder in ready.NewFolders)
                    {
                        currentPath = folder;
                        var parent = FindBlockGroup(ready.Plc.BlockGroup, ParentPath(folder));
                        if (parent == null || parent.Groups.Find(Leaf(folder)) != null)
                            throw new FormatException("The target folder no longer matches the preview.");
                        parent.Groups.Create(Leaf(folder));
                    }
                    foreach (var folder in ready.NewTypeFolders)
                    {
                        currentPath = folder;
                        var parent = FindTypeGroup(ready.Plc.TypeGroup, ParentPath(folder));
                        if (parent == null || parent.Groups.Find(Leaf(folder)) != null)
                            throw new FormatException("The target data type folder no longer matches the preview.");
                        parent.Groups.Create(Leaf(folder));
                    }
                    operation = "createProDiag";
                    foreach (var item in ready.Diagnostics)
                    {
                        currentPath = PathIn(item.Source.TargetFolder, item.Source.TargetName);
                        var group = FindBlockGroup(ready.Plc.BlockGroup, item.Source.TargetFolder) ??
                            throw new FormatException("The destination ProDiag folder is unavailable.");
                        var target = group.Blocks.CreateFB(item.Source.TargetName, true, 1, ProgrammingLanguage.ProDiag);
                        if (target.Name != item.Source.TargetName || !target.Equals(group.Blocks.Find(item.Source.TargetName)))
                            throw new FormatException("TIA Portal did not create the proposed ProDiag block.");
                        diagnosticBlocks.Add(target);
                    }
                    for (int index = 0; index < ready.Items.Length; index++)
                    {
                        var item = ready.Items[index];
                        currentPath = item.TargetPath;
                        string? owner = InstanceOwner(item.Prepared);
                        var diagnostic = owner == null ? null : diagnosticBlocks.SingleOrDefault(block => block.Name == owner);
                        IEngineeringObject imported;
                        if (diagnostic != null)
                        {
                            operation = "createProDiagInstance";
                            var group = FindBlockGroup(ready.Plc.BlockGroup, item.Source.TargetFolder) ??
                                throw new FormatException("The destination ProDiag instance folder is unavailable.");
                            var createdInstance = group.Blocks.CreateInstanceDB(item.Source.TargetName, true, 1, diagnostic.Name);
                            if (createdInstance.Name != item.Source.TargetName || createdInstance.InstanceOfName != diagnostic.Name ||
                                !createdInstance.Equals(group.Blocks.Find(item.Source.TargetName)))
                                throw new FormatException("TIA Portal did not create the proposed ProDiag instance DB.");
                            bool accessible = ProDiagOpcUaAccess((InstanceDB)item.Source.Object);
                            if (ProDiagOpcUaAccess(createdInstance) != accessible)
                                createdInstance.SetAttribute("DBAccessibleFromOPCUA", accessible);
                            imported = createdInstance;
                        }
                        else
                        {
                            operation = "importObject";
                            var file = new FileInfo(Path.Combine(workspace.Directory.FullName, "copy-" + index + ".xml"));
                            item.Prepared.Save(file.FullName);
                            imported = Import(ready.Plc, item.Source, file);
                        }
                        if (imported is InstanceDB instance)
                        {
                            operation = "assignSupervision";
                            string? assignment = AssignedProDiag(item.Prepared);
                            if (!string.IsNullOrEmpty(assignment) && !string.Equals(instance.GetAttribute("AssignedProDiagFB") as string,
                                assignment, StringComparison.Ordinal))
                                instance.SetAttribute("AssignedProDiagFB", assignment);
                        }
                        copied.Add(imported);
                    }
                    for (int index = 0; index < ready.Diagnostics.Length; index++)
                    {
                        operation = "importProDiagWorkbooks";
                        var item = ready.Diagnostics[index];
                        currentPath = PathIn(item.Source.TargetFolder, item.Source.TargetName);
                        item.Plan.Apply(diagnosticBlocks[index], workspace, index);
                    }
                    operation = "commitCopies";
                    committing = true;
                    transaction.CommitOnDispose();
                }
                committing = false;
                copiesCommitted = true;
                pendingPlan = null;

                // TIA Portal forbids compilation inside a transaction.
                for (int index = 0; index < ready.Items.Length; index++)
                {
                    operation = "compileCopyForReadback";
                    currentPath = ready.Items[index].TargetPath;
                    if (!IsConsistent(copied[index]))
                    {
                        var compilation = ((IEngineeringServiceProvider)copied[index]).GetService<ICompilable>()?.Compile();
                        if (compilation?.ErrorCount != 0 || !IsConsistent(copied[index]))
                            throw new FormatException("The copied object could not be compiled for readback verification.");
                    }
                }
                var readbackIssues = new List<string>();
                string? firstReadbackIssuePath = null;
                var graphControls = new List<(CopyItem Item, XElement Actual)>();
                for (int index = 0; index < ready.Items.Length; index++)
                {
                    operation = "verifyObject";
                    var item = ready.Items[index];
                    currentPath = item.TargetPath;
                    if (item.IsProDiagInstance && ProDiagOpcUaAccess((InstanceDB)copied[index]) != ProDiagOpcUaAccess((InstanceDB)item.Source.Object))
                        throw new FormatException("The copied ProDiag instance DB has different OPC UA accessibility.");
                    var readBack = Export(copied[index]);
                    var expected = PlcCopyDocument.Item(item.Prepared);
                    var actual = PlcCopyDocument.Item(readBack);
                    string? difference = PlcCopyDocument.Difference(expected, actual, item.IsProDiagInstance);
                    if (difference != null && copied[index] is FB graph && graph.ProgrammingLanguage == ProgrammingLanguage.GRAPH &&
                        PlcCopyDocument.Difference(expected, actual, controlAdditions: PlcGraphImportComparison.FindCommentAdditions(expected, actual)) == null)
                    {
                        graphControls.Add((item, actual));
                    }
                    else if (difference != null)
                    {
                        firstReadbackIssuePath ??= item.TargetPath;
                        readbackIssues.Add(item.Source.TargetName + ": " + difference);
                    }
                    if (copied[index] is InstanceDB instance && instance.InstanceOfName != InstanceOwner(item.Prepared))
                        throw new FormatException("The instance DB is linked to an unexpected object.");
                }
                if (readbackIssues.Count != 0)
                {
                    currentPath = firstReadbackIssuePath;
                    throw new FormatException(string.Join(" ", readbackIssues.Take(4)));
                }
                if (graphControls.Count != 0)
                {
                    operation = "verifyGraphCommentTranslations";
                    currentPath = graphControls[0].Item.TargetPath;
                    object? failure = TemporaryPlcBlocks.Verify(ready.Plc, access, transactionProject, temporary =>
                    {
                        foreach (var control in graphControls)
                            VerifyGraphCommentTranslations(control.Item, control.Actual, temporary, workspace);
                        return null;
                    });
                    if (failure != null)
                        throw new FormatException("The unchanged GRAPH control import could not verify the comment translations: " + failure);
                }
                for (int index = 0; index < ready.Diagnostics.Length; index++)
                {
                    operation = "verifyProDiagWorkbooks";
                    var item = ready.Diagnostics[index];
                    currentPath = PathIn(item.Source.TargetFolder, item.Source.TargetName);
                    item.Plan.Verify(diagnosticBlocks[index]);
                }
                if (ready.Call != null)
                {
                    operation = "appendCall";
                    currentPath = ready.Call.Path;
                    using var callTransaction = access.Transaction(transactionProject, "Insert approved copy call");
                    ImportCall(ready, ready.Call, workspace);
                    operation = "commitCall";
                    committing = true;
                    callTransaction.CommitOnDispose();
                }
            }
            catch (Exception ex)
            {
                bool? rollbackVerified = copiesCommitted && !committing
                    ? TryRemoveCopies(ready, access, transactionProject, copied, diagnosticBlocks) : null;
                return new { status = committing ? "commitUnverified" : rollbackVerified == false ? "rollbackUnverified" : "applyFailed",
                    targetPath = currentPath, operation, rollbackVerified,
                    reason = ex is FormatException ? ex.Message : "TIA Portal rejected the copy (" + ex.GetType().Name + ")." };
            }
            return new { status = "applied", project = project.Name, softwarePath = plan.Request.SoftwarePath,
                objects = ready.Items.Select(item => item.TargetPath).Concat(ready.Diagnostics
                    .Select(item => PathIn(item.Source.TargetFolder, item.Source.TargetName))).ToArray(), call = ready.Call?.Preview,
                verified = true, compiled = false, saved = false };
        });
    }

    private static bool IsConsistent(IEngineeringObject item) => item switch
    {
        PlcBlock block => block.IsConsistent,
        PlcType type => type.IsConsistent,
        _ => false
    };

    private static void VerifyGraphCommentTranslations(CopyItem item, XElement actual, TemporaryPlcBlocks temporary, PlcSourceWorkspace workspace)
    {
        string name = "PiaTempGraph_" + Guid.NewGuid().ToString("N");
        var control = PlcCopyDocument.Prepare(item.Original, name, new Dictionary<string, string>(), Array.Empty<string>(), null, out _);
        var file = new FileInfo(Path.Combine(workspace.Directory.FullName, name + ".xml"));
        control.Save(file.FullName);
        var block = temporary.Import(file, name);
        if (block.GetService<ICompilable>()?.Compile().ErrorCount != 0 || !block.IsConsistent)
            throw new FormatException("The unchanged GRAPH control block did not compile.");
        var expectedControl = PlcCopyDocument.Item(control);
        var actualControl = PlcCopyDocument.Item(Export(block));
        var additions = PlcGraphImportComparison.FindCommentAdditions(expectedControl, actualControl);
        string? difference = PlcCopyDocument.Difference(expectedControl, actualControl, controlAdditions: additions) ??
            PlcCopyDocument.Difference(PlcCopyDocument.Item(item.Prepared), actual, controlAdditions: additions);
        if (difference != null) throw new FormatException(difference);
    }

    private static bool ProDiagOpcUaAccess(InstanceDB block) => block.GetAttribute("DBAccessibleFromOPCUA") is bool enabled
        ? enabled : throw new FormatException("The ProDiag instance DB OPC UA accessibility could not be read.");

    private static bool TryRemoveCopies(CopyPlan plan, ExclusiveAccess access, ITransactionSupport project,
        List<IEngineeringObject> copied, List<FB> diagnostics)
    {
        try
        {
            using (var transaction = access.Transaction(project, "Remove unverified PLC copies"))
            {
                if (plan.Call != null)
                {
                    var caller = FindBlockGroup(plan.Plc.BlockGroup, ParentPath(plan.Call.Path))?.Blocks.Find(Leaf(plan.Call.Path));
                    if (caller == null || caller.Number != plan.Call.Number ||
                        !PlcCopyDocument.Matches(PlcCopyDocument.CallerItem(plan.Call.Original), PlcCopyDocument.CallerItem(Export(caller))))
                        return false;
                }
                for (int index = copied.Count - 1; index >= 0; index--)
                {
                    if (copied[index] is PlcBlock block) block.Delete();
                    else ((PlcType)copied[index]).Delete();
                }
                foreach (var diagnostic in diagnostics) diagnostic.Delete();
                foreach (string path in Enumerable.Reverse(plan.NewFolders))
                {
                    if (FindBlockGroup(plan.Plc.BlockGroup, path) is not PlcBlockUserGroup group ||
                        group.Blocks.Count != 0 || group.Groups.Count != 0) return false;
                    group.Delete();
                }
                foreach (string path in Enumerable.Reverse(plan.NewTypeFolders))
                {
                    if (FindTypeGroup(plan.Plc.TypeGroup, path) is not PlcTypeUserGroup group ||
                        group.Types.Count != 0 || group.Groups.Count != 0) return false;
                    group.Delete();
                }
                transaction.CommitOnDispose();
            }
            return Prepare(plan.Project, plan.Request) is CopyPlan restored && MatchesPlan(plan, restored);
        }
        catch (Exception ex) when (ex is EngineeringException || ex is FormatException || ex is IOException || ex is XmlException)
        {
            return false;
        }
    }

    private static object Prepare(ProjectBase project, CopyRequest request)
    {
        var controllers = new List<PlcSoftware>();
        var issues = new List<string>();
        LibraryUsage.FindControllers(project, controllers, issues);
        if (issues.Count != 0) return new { status = "incomplete", issues };
        var matches = controllers.Where(plc => plc.Name == request.SoftwarePath).Take(2).ToArray();
        if (matches.Length != 1) return new { status = matches.Length == 0 ? "plcNotFound" : "ambiguousPlc" };
        var plc = matches[0];
        var sources = new List<Source>();
        var folders = new List<string>();
        var typeFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var blockers = new List<object>();
        if (request.Kind == "station")
        {
            var sourceGroup = FindBlockGroup(plc.BlockGroup, request.SourcePath);
            var targetParent = FindBlockGroup(plc.BlockGroup, request.TargetFolder);
            if (sourceGroup == null || targetParent == null)
                return new { status = "folderNotFound", sourceFound = sourceGroup != null, targetFound = targetParent != null };
            if (targetParent.Groups.Find(request.StationFolder) != null)
                return new { status = "targetFolderConflict", targetPath = PathIn(request.TargetFolder, request.StationFolder) };
            if (request.TargetFolder.Equals(request.SourcePath, StringComparison.OrdinalIgnoreCase) ||
                request.TargetFolder.StartsWith(request.SourcePath + "/", StringComparison.OrdinalIgnoreCase))
                return new { status = "targetInsideSource" };
            if (!ReadStation(sourceGroup, request.SourcePath, PathIn(request.TargetFolder, request.StationFolder),
                request, sources, folders, blockers))
                return new { status = "copyLimitExceeded", maximum = MaximumObjects };
        }
        else
        {
            AddSource(plc, request.Kind, request.SourcePath, request.TargetFolder, request.TargetName,
                request.SelectedMembers, request.Sequence, sources, blockers);
        }
        foreach (var additional in request.Additional)
            if (additional.CreateTargetFolder && FindTypeGroup(plc.TypeGroup, additional.TargetFolder) == null &&
                FindTypeGroup(plc.TypeGroup, ParentPath(additional.TargetFolder)) != null)
                typeFolders.Add(additional.TargetFolder);
        foreach (var additional in request.Additional)
        {
            AddSource(plc, additional.Kind, additional.SourcePath, additional.TargetFolder, additional.TargetName,
                Array.Empty<string>(), null, sources, blockers, typeFolders.Contains(additional.TargetFolder));
        }
        if (sources.Count > MaximumObjects || folders.Count > MaximumObjects)
            return new { status = "copyLimitExceeded", maximum = MaximumObjects };
        if (sources.Count == 0 && blockers.Count == 0) return new { status = "emptySource" };

        var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var existingNames = new HashSet<string>(ReadBlockNames(plc.BlockGroup), StringComparer.OrdinalIgnoreCase);
        existingNames.UnionWith(ReadTypeNames(plc.TypeGroup));
        var expectedExternalBindings = new HashSet<string>(request.ExternalBindings.Select(binding => binding.Source),
            StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            string from = Leaf(source.Path);
            if (mappings.ContainsKey(from))
                blockers.Add(new { path = source.Path, reason = "The same source symbol is selected more than once." });
            else
                mappings.Add(from, source.TargetName);
            if (!targets.Add(source.TargetName) || existingNames.Contains(source.TargetName))
                blockers.Add(new { path = source.Path, reason = "The target symbol already exists or is selected twice.", targetName = source.TargetName });
        }
        foreach (var binding in request.ExternalBindings)
        {
            if (mappings.ContainsKey(binding.Source))
                blockers.Add(new { symbol = binding.Source, reason = "The external binding conflicts with a copied symbol." });
            else if (!SameSymbolKind(plc, binding.Source, binding.Target))
                blockers.Add(new { symbol = binding.Source, target = binding.Target, reason = "Both external symbols must resolve to existing objects of the same kind on this PLC." });
            else
                mappings.Add(binding.Source, binding.Target);
        }
        var prepared = new List<CopyItem>();
        var diagnostics = new List<DiagnosticItem>();
        foreach (var source in sources)
        {
            try
            {
                if (source.Object is IEngineeringServiceProvider services && services.GetService<LibraryTypeInstanceInfo>() != null)
                    throw new FormatException("The object is linked to a library version. Use the library instantiation workflow.");
                if (source.Object is PlcBlock block)
                {
                    if (block is FB diagnostic && block.ProgrammingLanguage == ProgrammingLanguage.ProDiag)
                    {
                        var definition = PlcCopyProDiag.Prepare(diagnostic, source.TargetName, mappings);
                        expectedExternalBindings.ExceptWith(definition.SourceReferences);
                        diagnostics.Add(new DiagnosticItem(source, definition));
                        continue;
                    }
                    if (!block.IsConsistent || block.IsKnowHowProtected)
                        throw new FormatException("The block must be consistent and readable.");
                }
                var original = Export(source.Object);
                var changed = PlcCopyDocument.Prepare(original, source.TargetName, mappings, source.SelectedMembers,
                    source.Sequence, out var usedMappings);
                expectedExternalBindings.ExceptWith(usedMappings);
                var preparedItem = PlcCopyDocument.Item(changed);
                string? instanceOwner = InstanceOwner(changed);
                bool isProDiagInstance = instanceOwner != null && sources.Any(candidate => candidate.TargetName == instanceOwner &&
                    candidate.Object is FB owner && owner.ProgrammingLanguage == ProgrammingLanguage.ProDiag);
                if (isProDiagInstance) PlcCopyDocument.RemapProDiagStateMembers(preparedItem, mappings);
                bool stationNameChanged = request.Kind == "station" && PlcCopyDocument.RenameStationConstant(preparedItem,
                    request.SourcePrefix, request.TargetName);
                string[] references = PlcCopyDocument.References(preparedItem);
                prepared.Add(new CopyItem(source, original, changed, references.Where(targets.Contains).ToArray(),
                    references.Where(reference => !targets.Contains(reference)).ToArray(), stationNameChanged, isProDiagInstance));
            }
            catch (Exception ex) when (ex is FormatException || ex is EngineeringException || ex is XmlException ||
                ex is InvalidDataException || ex is IOException)
            {
                blockers.Add(new { path = source.Path, reason = ex is FormatException ? ex.Message :
                    "A verified SIMATIC ML export could not be read (" + ex.GetType().Name + ")." });
            }
        }
        foreach (string unused in expectedExternalBindings)
            blockers.Add(new { symbol = unused, reason = "The external binding did not match a symbol in the copy." });
        if (blockers.Count != 0)
            return new { status = "copyBlocked", sourcePath = request.SourcePath, blockers, readableObjects = prepared.Count + diagnostics.Count,
                sourceObjects = sources.Select(source => source.Path).ToArray(),
                proDiagAssignmentSites = prepared.SelectMany(item => PlcCopyDocument.Item(item.Original).Descendants()
                    .Where(element => element.Name.LocalName == "AssignedProDiagFB")
                    .Select(element => new { sourcePath = item.Source.Path, assignedBlock = element.Value })).Distinct().ToArray() };
        var ordered = new List<CopyItem>();
        var ready = new HashSet<string>(diagnostics.Select(item => item.Source.TargetName), StringComparer.OrdinalIgnoreCase);
        while (ordered.Count < prepared.Count)
        {
            var available = prepared.Where(item => !ready.Contains(item.Source.TargetName) && item.Internal.All(ready.Contains)).ToArray();
            if (available.Length == 0)
                return new { status = "dependencyCycle", objects = prepared.Where(item => !ready.Contains(item.Source.TargetName))
                    .Select(item => new { item.Source.Path, item.Internal }).ToArray() };
            foreach (var item in available)
            {
                ready.Add(item.Source.TargetName);
                ordered.Add(item);
            }
        }
        CallerChange? call = null;
        if (request.Call != null)
        {
            var selection = request.Call;
            try
            {
                var caller = FindBlockGroup(plc.BlockGroup, ParentPath(selection.CallerPath))?.Blocks.Find(Leaf(selection.CallerPath));
                if (caller == null || caller.ProgrammingLanguage != ProgrammingLanguage.FBD ||
                    sources.Any(source => source.Object.Equals(caller)) || !caller.IsConsistent ||
                    (caller as IEngineeringServiceProvider)?.GetService<LibraryTypeInstanceInfo>() != null)
                    throw new FormatException("The caller must be a consistent, existing FBD block outside the copy.");
                var original = Export(caller);
                string culture = project.LanguageSettings.EditingLanguage.Culture.Name;
                var copiedSymbols = mappings.Where(mapping => targets.Contains(mapping.Value))
                    .ToDictionary(mapping => mapping.Key, mapping => mapping.Value, StringComparer.OrdinalIgnoreCase);
                var updated = PlcCopyDocument.AppendCall(original, selection.SourceNetwork, selection.NetworkTitle,
                    new[] { culture }, copiedSymbols);
                call = new CallerChange(caller, selection.CallerPath, original, updated, new
                {
                    callerPath = selection.CallerPath, sourceNetwork = selection.SourceNetwork,
                    targetNetwork = Children(Child(PlcCopyDocument.CallerItem(updated), "ObjectList"), "SW.Blocks.CompileUnit").Count(),
                    title = selection.NetworkTitle, culture
                });
            }
            catch (Exception ex) when (ex is FormatException || ex is EngineeringException || ex is XmlException)
            {
                return new { status = "callBlocked", path = selection.CallerPath,
                    reason = ex is FormatException ? ex.Message : "TIA Portal could not prepare the call (" + ex.GetType().Name + ")." };
            }
        }
        return new CopyPlan(project, plc, request, folders.ToArray(), typeFolders.OrderBy(path => path, StringComparer.Ordinal).ToArray(),
            ordered.ToArray(), call, diagnostics.ToArray());
    }

    private static bool ReadStation(PlcBlockGroup group, string sourcePath, string targetPath, CopyRequest request,
        List<Source> sources, List<string> folders, List<object> blockers)
    {
        if (folders.Count >= MaximumObjects) return false;
        folders.Add(targetPath);
        foreach (var block in group.Blocks)
        {
            if (sources.Count + blockers.Count >= MaximumObjects) return false;
            string name = block.Name;
            if (!name.Equals(request.SourcePrefix, StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith(request.SourcePrefix + "_", StringComparison.OrdinalIgnoreCase))
            {
                blockers.Add(new { path = PathIn(sourcePath, name), reason = "The station block has no matching source prefix." });
                continue;
            }
            string targetName = request.TargetName + name.Substring(request.SourcePrefix.Length);
            if (!ValidSymbol(targetName))
            {
                blockers.Add(new { path = PathIn(sourcePath, name), reason = "The generated target name is invalid." });
                continue;
            }
            sources.Add(new Source("block", PathIn(sourcePath, name), targetPath, targetName, block, Array.Empty<string>(), null));
        }
        foreach (var child in group.Groups)
            if (!ReadStation(child, PathIn(sourcePath, child.Name), PathIn(targetPath, child.Name), request, sources, folders, blockers))
                return false;
        return true;
    }

    private static void AddSource(PlcSoftware plc, string kind, string path, string targetFolder, string name,
        string[] members, int? sequence, List<Source> sources, List<object> blockers, bool plannedTypeFolder = false)
    {
        IEngineeringObject? source;
        bool targetFound;
        if (kind == "type")
        {
            source = FindTypeGroup(plc.TypeGroup, ParentPath(path))?.Types.Find(Leaf(path));
            targetFound = plannedTypeFolder || FindTypeGroup(plc.TypeGroup, targetFolder) != null;
        }
        else
        {
            source = FindBlockGroup(plc.BlockGroup, ParentPath(path))?.Blocks.Find(Leaf(path));
            targetFound = FindBlockGroup(plc.BlockGroup, targetFolder) != null;
        }
        if (source == null || !targetFound)
            blockers.Add(new { path, sourceFound = source != null, targetFound, targetFolder });
        else
            sources.Add(new Source(kind, path, targetFolder, name, source, members, sequence));
    }

    private static IEngineeringObject Import(PlcSoftware plc, Source source, FileInfo file)
    {
        if (source.Kind == "type")
        {
            var group = FindTypeGroup(plc.TypeGroup, source.TargetFolder) ?? throw new FormatException("The destination type folder is unavailable.");
            var imported = group.Types.Import(file, ImportOptions.None);
            var type = group.Types.Find(source.TargetName);
            if (type == null || imported.Count != 1 || !type.Equals(imported[0]))
                throw new FormatException("The type import did not create the expected object.");
            return type;
        }
        var target = FindBlockGroup(plc.BlockGroup, source.TargetFolder) ?? throw new FormatException("The destination block folder is unavailable.");
        var blocks = target.Blocks.Import(file, ImportOptions.None);
        var block = target.Blocks.Find(source.TargetName);
        if (block == null || blocks.Count != 1 || !block.Equals(blocks[0]))
            throw new FormatException("The block import did not create the expected object.");
        return block;
    }

    private static XDocument Export(IEngineeringObject item)
    {
        using var workspace = new PlcSourceWorkspace();
        var file = new FileInfo(Path.Combine(workspace.Directory.FullName, "object.xml"));
        if (item is PlcBlock block) block.Export(file, ExportOptions.None, DocumentInfoOptions.None);
        else if (item is PlcType type) type.Export(file, ExportOptions.None, DocumentInfoOptions.None);
        else throw new FormatException("The PLC object cannot be exported.");
        using var reader = XmlReader.Create(file.FullName, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 8 * 1024 * 1024
        });
        return XDocument.Load(reader);
    }

    private static void ImportCall(CopyPlan plan, CallerChange call, PlcSourceWorkspace workspace)
    {
        var group = FindBlockGroup(plan.Plc.BlockGroup, ParentPath(call.Path)) ??
            throw new FormatException("The caller folder is unavailable.");
        var file = new FileInfo(Path.Combine(workspace.Directory.FullName, "caller.xml"));
        call.Updated.Save(file.FullName);
        var imported = group.Blocks.Import(file, ImportOptions.Override);
        var readBack = group.Blocks.Find(Leaf(call.Path));
        if (readBack == null || imported.Count != 1 || !readBack.Equals(imported[0]) || readBack.Number != call.Number ||
            !PlcCopyDocument.Matches(PlcCopyDocument.CallerItem(call.Updated), PlcCopyDocument.CallerItem(Export(readBack))))
            throw new FormatException("The caller or its new network differs from the preview.");
    }

    private static bool MatchesPlan(CopyPlan expected, CopyPlan actual) =>
        expected.NewFolders.SequenceEqual(actual.NewFolders) && expected.Items.Length == actual.Items.Length &&
        expected.NewTypeFolders.SequenceEqual(actual.NewTypeFolders) &&
        expected.Diagnostics.Length == actual.Diagnostics.Length &&
        expected.Diagnostics.Zip(actual.Diagnostics, (left, right) =>
            left.Source.Object.Equals(right.Source.Object) && left.Source.TargetName == right.Source.TargetName &&
            left.Source.TargetFolder == right.Source.TargetFolder && left.Plan.Matches(right.Plan)).All(equal => equal) &&
        (expected.Call == null ? actual.Call == null : actual.Call != null && expected.Call.Path == actual.Call.Path &&
            XNode.DeepEquals(expected.Call.Original, actual.Call.Original) && XNode.DeepEquals(expected.Call.Updated, actual.Call.Updated)) &&
        expected.Items.Zip(actual.Items, (left, right) => left.Source.Object.Equals(right.Source.Object) &&
            left.TargetPath == right.TargetPath && XNode.DeepEquals(left.Original, right.Original) &&
            XNode.DeepEquals(left.Prepared, right.Prepared)).All(equal => equal);

    private static PlcBlockGroup? FindBlockGroup(PlcBlockGroup root, string path)
    {
        PlcBlockGroup? group = root;
        foreach (string segment in path.Split('/').Where(segment => segment.Length != 0))
            group = group?.Groups.Find(segment);
        return group;
    }

    private static PlcTypeGroup? FindTypeGroup(PlcTypeGroup root, string path)
    {
        PlcTypeGroup? group = root;
        foreach (string segment in path.Split('/').Where(segment => segment.Length != 0))
            group = group?.Groups.Find(segment);
        return group;
    }

    private static IEnumerable<string> ReadBlockNames(PlcBlockGroup group)
    {
        foreach (var block in group.Blocks) yield return block.Name;
        foreach (var child in group.Groups)
            foreach (var name in ReadBlockNames(child))
                yield return name;
    }

    private static IEnumerable<string> ReadTypeNames(PlcTypeGroup group)
    {
        foreach (var type in group.Types) yield return type.Name;
        foreach (var child in group.Groups)
            foreach (var name in ReadTypeNames(child))
                yield return name;
    }

    private static bool AnyType(PlcTypeGroup group, string name) =>
        group.Types.Find(name) != null || group.Groups.Any(child => AnyType(child, name));

    private static bool SameSymbolKind(PlcSoftware plc, string source, string target)
    {
        IEnumerable<PlcBlock> FindBlocks(PlcBlockGroup group, string name)
        {
            var match = group.Blocks.Find(name);
            if (match != null) yield return match;
            foreach (var child in group.Groups)
                foreach (var block in FindBlocks(child, name))
                    yield return block;
        }
        var sources = FindBlocks(plc.BlockGroup, source).Take(2).ToArray();
        var targets = FindBlocks(plc.BlockGroup, target).Take(2).ToArray();
        if (sources.Length != 0 || targets.Length != 0)
            return sources.Length == 1 && targets.Length == 1 && sources[0].GetType() == targets[0].GetType() &&
                sources[0].Namespace == targets[0].Namespace && string.IsNullOrEmpty(sources[0].Namespace);
        return AnyType(plc.TypeGroup, source) && AnyType(plc.TypeGroup, target);
    }

    private static string? InstanceOwner(XDocument document) => Child(Child(PlcCopyDocument.Item(document), "AttributeList"), "InstanceOfName")?.Value;
    private static string? AssignedProDiag(XDocument document) => Child(Child(PlcCopyDocument.Item(document), "AttributeList"), "AssignedProDiagFB")?.Value;
    private static bool ValidText(string? value, int max) => !string.IsNullOrWhiteSpace(value) && value!.Length <= max && !value.Any(char.IsControl);
    private static bool ValidSymbol(string? value) => value != null && SymbolName.IsMatch(value);
    private static bool ValidSegment(string segment) => ValidText(segment, 255) && segment is not ("." or "..") && !segment.Contains("/") && !segment.Contains("\\");
    private static bool ValidPath(string? path)
    {
        if (!ValidText(path, 2048)) return false;
        string[] parts = path!.Split('/');
        return parts.Length <= 32 && parts.All(ValidSegment);
    }
    private static string PathIn(string parent, string name) => parent == "" ? name : parent + "/" + name;
    private static string Leaf(string path) => path.Substring(path.LastIndexOf('/') + 1);
    private static string ParentPath(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash >= 0 ? path.Substring(0, slash) : "";
    }

    private sealed class CopyRequest(string softwarePath, string kind, string sourcePath, string targetFolder,
        string targetName, string sourcePrefix, string stationFolder, PlcCopyObject[] additional, string[] selectedMembers, int? sequence,
        PlcCopyBinding[] externalBindings, PlcCopyCall? call)
    {
        internal string SoftwarePath { get; } = softwarePath;
        internal string Kind { get; } = kind;
        internal string SourcePath { get; } = sourcePath;
        internal string TargetFolder { get; } = targetFolder;
        internal string TargetName { get; } = targetName;
        internal string SourcePrefix { get; } = sourcePrefix;
        internal string StationFolder { get; } = stationFolder;
        internal PlcCopyObject[] Additional { get; } = additional;
        internal string[] SelectedMembers { get; } = selectedMembers;
        internal int? Sequence { get; } = sequence;
        internal PlcCopyBinding[] ExternalBindings { get; } = externalBindings;
        internal PlcCopyCall? Call { get; } = call;
    }

    private sealed class Source(string kind, string path, string targetFolder, string name, IEngineeringObject source,
        string[] selectedMembers, int? sequence)
    {
        internal string Kind { get; } = kind;
        internal string Path { get; } = path;
        internal string TargetFolder { get; } = targetFolder;
        internal string TargetName { get; } = name;
        internal IEngineeringObject Object { get; } = source;
        internal string[] SelectedMembers { get; } = selectedMembers;
        internal int? Sequence { get; } = sequence;
    }

    private sealed class CopyItem(Source source, XDocument original, XDocument prepared, string[] inside, string[] outside,
        bool stationNameChanged, bool isProDiagInstance)
    {
        internal Source Source { get; } = source;
        internal string TargetPath => PathIn(Source.TargetFolder, Source.TargetName);
        internal XDocument Original { get; } = original;
        internal XDocument Prepared { get; } = prepared;
        internal string[] Internal { get; } = inside;
        internal string[] External { get; } = outside;
        internal bool StationNameChanged { get; } = stationNameChanged;
        internal bool IsProDiagInstance { get; } = isProDiagInstance;
    }

    private sealed class CallerChange(PlcBlock block, string path, XDocument original, XDocument updated, object preview)
    {
        internal string Path { get; } = path;
        internal int Number { get; } = block.Number;
        internal XDocument Original { get; } = original;
        internal XDocument Updated { get; } = updated;
        internal object Preview { get; } = preview;
    }

    private sealed class DiagnosticItem(Source source, PlcCopyProDiag plan)
    {
        internal Source Source { get; } = source;
        internal PlcCopyProDiag Plan { get; } = plan;
    }

    private sealed class CopyPlan(ProjectBase project, PlcSoftware plc, CopyRequest request, string[] folders, string[] typeFolders,
        CopyItem[] items, CallerChange? call, DiagnosticItem[] diagnostics)
    {
        internal Guid Id { get; } = Guid.NewGuid();
        internal ProjectBase Project { get; } = project;
        internal PlcSoftware Plc { get; } = plc;
        internal CopyRequest Request { get; } = request;
        internal string[] NewFolders { get; } = folders;
        internal string[] NewTypeFolders { get; } = typeFolders;
        internal CopyItem[] Items { get; } = items;
        internal CallerChange? Call { get; } = call;
        internal DiagnosticItem[] Diagnostics { get; } = diagnostics;
    }

}
