using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using ModelContextProtocol.Server;
using Siemens.Engineering;
using Siemens.Engineering.Library;
using Siemens.Engineering.Library.MasterCopies;
using Siemens.Engineering.Library.Types;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.Types;
using Core = TiaMcpServer.ModelContextProtocol.McpServer;

namespace Pia.Custom;

public static class ProjectLibraryBlockTool
{
    private const int MaximumSourceChoices = 24;

    private sealed class Source(string scope, string name, ILibrary library)
    {
        internal string Scope { get; } = scope;
        internal string Name { get; } = name;
        internal ILibrary Library { get; } = library;
    }

    private sealed class Dependency(Guid typeId, Guid versionId, string name, string version, string[] instances, string entry)
    {
        public Guid TypeId { get; } = typeId;
        public Guid VersionId { get; } = versionId;
        public string Name { get; } = name;
        public string Version { get; } = version;
        public string[] Instances { get; } = instances;
        public string Entry { get; } = entry;
    }

    private sealed class Selection(PlcSoftware plc, IEngineeringObject target, Source source, LibrarySelection.Entry entry,
        LibraryTypeVersion? version, string name, Type? contentType, string projectLibraryEntry, Dependency[] dependencies)
    {
        internal PlcSoftware Plc { get; } = plc;
        internal IEngineeringObject Target { get; } = target;
        internal Source Library { get; } = source;
        internal LibrarySelection.Entry Entry { get; } = entry;
        internal LibraryTypeVersion? Version { get; } = version;
        internal string Name { get; } = name;
        internal Type? ContentType { get; } = contentType;
        internal string ProjectLibraryEntry { get; } = projectLibraryEntry;
        internal Dependency[] Dependencies { get; } = dependencies;
        internal Guid? TypeId { get; } = version?.TypeObject.Guid;
        internal Guid? VersionId { get; } = version?.Guid;
        internal DateTime SourceTimestamp { get; } = version?.ModifiedDate ?? entry.Copy!.CreationDate;
    }

    private sealed class Plan(ProjectBase project, string softwarePath, string targetFolder, Selection selection)
    {
        internal Guid Id { get; } = Guid.NewGuid();
        internal ProjectBase Project { get; } = project;
        internal string SoftwarePath { get; } = softwarePath;
        internal string TargetFolder { get; } = targetFolder;
        internal Selection Selection { get; } = selection;
    }

    private static Plan? pendingPlan;

    [McpServerTool(Name = "PlanProjectLibraryBlock"), Description("Preview one released PLC FB, FC, UDT, or DB master copy from the project or an open global library. Lists matching sources and checks dependencies and conflicts.")]
    public static object PlanProjectLibraryBlock(
        [Description("Exact PLC software name from GetProjectStructure, up to 512 characters.")] string softwarePath,
        [Description("Exact library entry path starting with Types/ or MasterCopies/.")] string entry,
        [Description("Exact version GUID for Types; use an empty string for MasterCopies.")] string versionId,
        [Description("Existing target folder relative to the PLC program-block or data-type root. Empty selects the root.")] string targetFolder,
        [Description("auto, project, or global. Default auto reports matching sources for selection.")] string scope = "auto",
        [Description("Name or alias of an open global library. Omit when selecting the project library.")] string library = "")
    {
        if (string.IsNullOrWhiteSpace(softwarePath) || softwarePath.Length > 512 || softwarePath.Any(char.IsControl))
            return new { status = "invalidSoftwarePath" };
        if (!IsRelativePath(entry) || !entry.StartsWith("Types/", StringComparison.Ordinal) && !entry.StartsWith("MasterCopies/", StringComparison.Ordinal))
            return new { status = "invalidEntry" };
        bool masterCopy = entry.StartsWith("MasterCopies/", StringComparison.Ordinal);
        Guid? id = null;
        if (!masterCopy)
        {
            if (!Guid.TryParseExact(versionId, "D", out Guid parsed) || parsed == Guid.Empty)
                return new { status = "invalidVersionId" };
            id = parsed;
        }
        else if (versionId != "") return new { status = "invalidVersionId" };
        if (targetFolder != "" && !IsRelativePath(targetFolder))
            return new { status = "invalidTargetFolder" };
        scope = (scope ?? "").Trim().ToLowerInvariant();
        if (scope is not ("auto" or "project" or "global")) return new { status = "invalidScope" };
        library = (library ?? "").Trim();
        if (library.Length > 512 || library.Any(char.IsControl) || scope == "project" && library.Length != 0)
            return new { status = "invalidLibrary" };

        return ProjectSession.WithSavedProject(false, project =>
        {
            var sources = Sources(project, scope != "project");
            var indexes = UsageRules.SelectLibrarySources(sources.Select(source => (source.Scope, source.Name)), scope, library);
            if (indexes.Length == 0) return new { status = "libraryNotOpen", candidates = sources.Where(source => source.Scope == "global").Select(source => source.Name).ToArray() };
            var exact = indexes.Select(index => (Source: sources[index], Entry: LibrarySelection.FindExactEntry(sources[index].Library, entry))).ToArray();
            var matches = exact.Where(candidate => candidate.Entry != null).Select(candidate => (candidate.Source, Entry: candidate.Entry!)).ToList();
            if (matches.Count == 0) return new { status = "entryNotFound", entry };
            if (scope == "auto" && library.Length == 0)
            {
                foreach (var candidate in exact.Where(candidate => candidate.Entry == null))
                {
                    // Report alternative paths when the same entry is filed differently in another library.
                    matches.AddRange(LibrarySelection.FindNamedEntries(candidate.Source.Library, entry)
                        .Take(Math.Max(0, MaximumSourceChoices + 1 - matches.Count)).Select(found => (candidate.Source, found)));
                    if (matches.Count > MaximumSourceChoices) break;
                }
            }
            if (matches.Count > 1)
                return new { status = "selectLibrary", entry, truncated = matches.Count > MaximumSourceChoices,
                    candidates = matches.Take(MaximumSourceChoices).Select(candidate => new
                {
                    scope = candidate.Source.Scope, library = candidate.Source.Name, entry = candidate.Entry.Path,
                    versions = candidate.Entry.Type?.Versions.Where(version => version.State == LibraryTypeVersionState.Committed)
                        .Select(version => new { version = version.VersionNumber.ToString(), versionId = version.Guid }).ToArray()
                }).ToArray() };

            var match = matches[0];
            var resolved = Resolve(project, softwarePath, match.Source, match.Entry, id, targetFolder);
            if (resolved is not Selection selected) return resolved;
            var missing = selected.Dependencies.Where(dependency => dependency.Instances.Length == 0).ToArray();
            if (missing.Length != 0)
                return new { status = "dependencyRequired", scope = match.Source.Scope, library = match.Source.Name,
                    dependencies = selected.Dependencies };

            var plan = new Plan(project, softwarePath, targetFolder, selected);
            Volatile.Write(ref pendingPlan, plan);
            return new { status = "preview", planId = plan.Id, project = project.Name, softwarePath, entry,
                scope = match.Source.Scope, library = match.Source.Name, projectLibraryEntry = selected.ProjectLibraryEntry,
                typeId = selected.TypeId, versionId = id, version = selected.Version?.VersionNumber.ToString(),
                blockPath = JoinPath(targetFolder, selected.Name), objectKind = Kind(selected),
                dependencies = selected.Dependencies, dependencyInspection = masterCopy ? "notExposedByMasterCopy" : "verified" };
        });
    }

    [McpServerTool(Name = "ApplyProjectLibraryBlock"), Description("Apply the approved library import in the saved offline project. Stages global content in the project library and verifies the PLC object. Does not compile or save.")]
    public static object ApplyProjectLibraryBlock(
        [Description("Plan ID returned by PlanProjectLibraryBlock in this server session.")] string planId,
        [Description("Set true only after explicit approval of the preview.")] bool approved)
    {
        if (!approved) return new { status = "approvalRequired" };
        var plan = Volatile.Read(ref pendingPlan);
        if (plan == null || !Guid.TryParseExact(planId, "D", out var id) || id != plan.Id)
            return new { status = "planNotFound" };
        if (!ReferenceEquals(Interlocked.CompareExchange(ref pendingPlan, null, plan), plan))
            return new { status = "planNotFound" };

        return ProjectSession.WithOpenProject(project =>
        {
            if (!project.Equals(plan.Project)) return new { status = "projectChanged" };
            if (!(project.Parent is TiaPortal portal) || !(project is ITransactionSupport transactionProject))
                return new { status = "transactionUnavailable" };
            using var access = portal.ExclusiveAccess("Add approved PLC library object");
            var saved = ProjectSession.CheckSaved(project, false);
            if (saved != null) return saved;
            var previous = plan.Selection;
            string softwarePath = plan.SoftwarePath;
            if (previous.Plc.Name != softwarePath) return new { status = "stalePlan" };
            if (Core.Portal.GetOnlineState(softwarePath).State != "Offline")
                return new { status = "offlineRequired", softwarePath };

            var source = Sources(project, previous.Library.Scope == "global").SingleOrDefault(candidate =>
                candidate.Scope == previous.Library.Scope && candidate.Name == previous.Library.Name &&
                Equals(candidate.Library, previous.Library.Library));
            var entry = source == null ? null : LibrarySelection.FindExactEntry(source.Library, previous.Entry.Path);
            if (source == null || entry == null) return new { status = "stalePlan" };
            var resolved = Resolve(project, softwarePath, source, entry, previous.VersionId, plan.TargetFolder);
            if (resolved is not Selection selected) return resolved;
            if (!SameSelection(previous, selected)) return new { status = "stalePlan" };

            string blockPath = JoinPath(plan.TargetFolder, selected.Name);
            bool committing = false;
            bool? consistent = null;
            try
            {
                using var transaction = access.Transaction(transactionProject, "Add approved PLC library object");
                if (selected.Entry.Copy != null)
                {
                    var copy = StageMasterCopy(project, selected);
                    var group = (PlcBlockGroup)selected.Target;
                    var created = group.Blocks.CreateFrom(copy, MasterCopyMode.ThrowIfExists);
                    var readBack = group.Blocks.Find(selected.Name);
                    if (readBack is not DataBlock || !selected.ContentType!.IsInstanceOfType(readBack) || !readBack.Equals(created))
                        return new { status = "verificationFailed", blockPath, reason = "The created DB does not match the master copy content and path." };
                    consistent = readBack.IsConsistent;
                }
                else
                {
                    // For a global type, CreateFrom synchronizes the selected version into the project library before instantiation.
                    IEngineeringObject? created;
                    IEngineeringObject? readBack;
                    if (selected.Version is PlcTypeLibraryTypeVersion type)
                    {
                        var group = (PlcTypeGroup)selected.Target;
                        created = group.Types.CreateFrom(type, UpdatePathsMode.ThrowIfPathsConflict);
                        readBack = group.Types.Find(selected.Name);
                    }
                    else
                    {
                        var group = (PlcBlockGroup)selected.Target;
                        created = group.Blocks.CreateFrom((CodeBlockLibraryTypeVersion)selected.Version!, UpdatePathsMode.ThrowIfPathsConflict);
                        readBack = group.Blocks.Find(selected.Name);
                    }
                    var localType = project.ProjectLibrary.FindType(selected.TypeId!.Value);
                    var localVersion = localType?.Versions.FirstOrDefault(version => version.Guid == selected.VersionId);
                    var actual = (readBack as IEngineeringServiceProvider)?.GetService<LibraryTypeInstanceInfo>()?.LibraryTypeVersion;
                    if (readBack == null || !readBack.Equals(created) || localVersion == null || !Equals(actual, localVersion) ||
                        LibraryPath(localType!, project.ProjectLibrary) != selected.ProjectLibraryEntry ||
                        readBack is not (FC or FB or PlcType))
                        return new { status = "verificationFailed", blockPath, reason = "The created object does not link to the selected type and version in the project library." };
                    if (!SameDependencies(selected.Dependencies, ReadDependencies(project.ProjectLibrary, selected.Plc, selected.Version!, source.Library)))
                        return new { status = "verificationFailed", blockPath, reason = "An installed library dependency changed during the import." };
                }
                committing = true;
                transaction.CommitOnDispose();
            }
            catch (Exception ex)
            {
                return new { status = committing ? "commitUnverified" : "applyFailed", blockPath, reason = ex.GetType().Name };
            }
            return new { status = "applied", project = project.Name, softwarePath, blockPath,
                scope = source.Scope, library = source.Name, projectLibraryEntry = selected.ProjectLibraryEntry,
                typeId = selected.TypeId, versionId = selected.VersionId, version = selected.Version?.VersionNumber.ToString(),
                objectKind = Kind(selected), consistent, verified = true, compiled = false, saved = false };
        });
    }

    private static Source[] Sources(ProjectBase project, bool includeGlobal)
    {
        var sources = new List<Source> { new("project", project.Name, project.ProjectLibrary) };
        if (includeGlobal && project.Parent is TiaPortal portal)
            sources.AddRange(portal.GlobalLibraries.Select(library => new Source("global", library.Name, library)));
        return sources.ToArray();
    }

    private static object Resolve(ProjectBase project, string softwarePath, Source source, LibrarySelection.Entry entry, Guid? id, string targetFolder)
    {
        var controllers = new List<PlcSoftware>();
        var issues = new List<string>();
        LibraryUsage.FindControllers(project, controllers, issues);
        if (issues.Count != 0) return new { status = "incomplete", issues };
        var controllersByName = controllers.Where(plc => plc.Name == softwarePath).Take(2).ToArray();
        if (controllersByName.Length != 1)
            return new { status = controllersByName.Length == 0 ? "plcNotFound" : "ambiguousPlc", softwarePath };
        var target = controllersByName[0];
        var projectLibrary = project.ProjectLibrary;

        string name;
        Type? contentType = null;
        LibraryTypeVersion? version = null;
        string projectEntry = entry.Path;
        if (entry.Copy != null)
        {
            var content = entry.Copy.ContentDescriptions.Take(2).ToArray();
            if (content.Length != 1 || content[0].ContentType == null ||
                !typeof(DataBlock).IsAssignableFrom(content[0].ContentType) || string.IsNullOrWhiteSpace(content[0].ContentName))
                return new { status = "unsupportedMasterCopy", entry = entry.Path,
                    reason = "A master copy must describe exactly one PLC data block." };
            name = content[0].ContentName;
            contentType = content[0].ContentType;
            if (source.Scope == "global" && LibrarySelection.FindExactEntry(projectLibrary, projectEntry) != null)
                return new { status = "projectLibraryCopyConflict", projectLibraryEntry = projectEntry };
        }
        else
        {
            var type = entry.Type!;
            version = type.Versions.FirstOrDefault(candidate => candidate.Guid == id);
            if (version == null) return new { status = "versionNotFound", entry = entry.Path, versionId = id };
            if (version is not (CodeBlockLibraryTypeVersion or PlcTypeLibraryTypeVersion) || type.Guid == Guid.Empty)
                return new { status = "unsupportedType", entry = entry.Path };
            if (version.State != LibraryTypeVersionState.Committed)
                return new { status = "releasedVersionRequired", entry = entry.Path, versionId = id };
            name = type.Name;
            var localType = projectLibrary.FindType(type.Guid);
            if (localType != null)
            {
                projectEntry = LibraryPath(localType, projectLibrary);
                foreach (var localVersion in localType.Versions.OrderBy(candidate => candidate.Guid == id))
                {
                    var instances = InstancePaths(localVersion, target);
                    if (instances.Length != 0)
                        return new { status = localVersion.Guid == id ? "alreadyPresent" : "versionConflict",
                            typeId = type.Guid, versionId = localVersion.Guid, instances };
                }
            }
            var pathPeer = LibrarySelection.FindExactEntry(projectLibrary, projectEntry)?.Type;
            if (pathPeer != null && pathPeer.Guid != type.Guid)
                return new { status = "projectLibraryTypeConflict", projectLibraryEntry = projectEntry, typeId = pathPeer.Guid };
        }

        bool dataType = version is PlcTypeLibraryTypeVersion;
        IEngineeringObject? group = dataType
            ? FindGroup<PlcTypeGroup>(target.TypeGroup, targetFolder, (folder, segment) =>
                folder.Groups.Find(segment) is PlcTypeUserGroup child && child.Name == segment ? child : null)
            : FindGroup<PlcBlockGroup>(target.BlockGroup, targetFolder, (folder, segment) =>
                folder.Groups.Find(segment) is PlcBlockUserGroup child && child.Name == segment ? child : null);
        if (group == null) return new { status = "targetFolderNotFound", targetFolder };
        var conflicts = (dataType ? FindNamedTypes(target.TypeGroup, name) : FindNamedBlocks(target.BlockGroup, name))
            .Select(item => LibraryUsage.ObjectPath(item, target)).ToArray();
        if (conflicts.Length != 0) return new { status = "nameConflict", name, instances = conflicts };

        var dependencies = version == null ? Array.Empty<Dependency>() : ReadDependencies(projectLibrary, target, version, source.Library);
        return new Selection(target, group, source, entry, version, name, contentType, projectEntry, dependencies);
    }

    private static MasterCopy StageMasterCopy(ProjectBase project, Selection selected)
    {
        var source = selected.Entry.Copy!;
        if (selected.Library.Scope == "project") return source;
        var segments = selected.ProjectLibraryEntry.Split('/');
        MasterCopyFolder folder = project.ProjectLibrary.MasterCopyFolder;
        foreach (string segment in segments.Skip(1).Take(segments.Length - 2))
        {
            var next = folder.Folders.Find(segment) ?? folder.Folders.Create(segment);
            if (next.Name != segment) throw new InvalidOperationException("The selected staging folder is ambiguous.");
            folder = next;
        }
        if (folder.MasterCopies.Find(source.Name) != null) throw new InvalidOperationException("The project library staging name is occupied.");
        var staged = folder.MasterCopies.CreateFrom(source);
        var readBack = folder.MasterCopies.Find(source.Name);
        if (readBack == null || !readBack.Equals(staged) || readBack.Name != source.Name)
            throw new InvalidOperationException("The master copy did not stage at the expected project library path.");
        var content = readBack.ContentDescriptions.Take(2).ToArray();
        if (content.Length != 1 || content[0].ContentName != selected.Name || content[0].ContentType != selected.ContentType)
            throw new InvalidOperationException("The staged master copy content differs from the preview.");
        return readBack;
    }

    private static bool IsRelativePath(string? path) => path != null && path.Length <= 2048 &&
        !path.Any(char.IsControl) && !path.Contains("\\") && path.Split('/').Length <= 32 &&
        path.Split('/').All(segment => !string.IsNullOrWhiteSpace(segment) && segment is not ("." or ".."));

    private static string JoinPath(string parent, string leaf) => parent == "" ? leaf : parent + "/" + leaf;
    private static string LibraryPath(LibraryType type, ILibrary library) => "Types/" + LibraryUsage.ObjectPath(type, library.TypeFolder);
    private static string Kind(Selection selected) => selected.ContentType != null ? "dataBlock" :
        selected.Version is PlcTypeLibraryTypeVersion ? "dataType" : "codeBlock";

    private static Group? FindGroup<Group>(Group root, string path, Func<Group, string, Group?> find) where Group : class
    {
        Group? group = root;
        foreach (string segment in path.Split('/').Where(segment => segment.Length != 0))
            group = group == null ? null : find(group, segment);
        return group;
    }

    private static IEnumerable<IEngineeringObject> FindNamedBlocks(PlcBlockGroup folder, string name)
    {
        var match = folder.Blocks.Find(name);
        if (match != null) yield return match;
        foreach (var child in folder.Groups)
            foreach (var block in FindNamedBlocks(child, name))
                yield return block;
    }

    private static IEnumerable<IEngineeringObject> FindNamedTypes(PlcTypeGroup folder, string name)
    {
        var match = folder.Types.Find(name);
        if (match != null) yield return match;
        foreach (var child in folder.Groups)
            foreach (var type in FindNamedTypes(child, name))
                yield return type;
    }

    private static string[] InstancePaths(LibraryTypeVersion version, PlcSoftware plc) =>
        version.FindInstances(plc).Select(info => LibraryUsage.ObjectPath(info.LibraryTypeInstance, plc))
            .OrderBy(path => path, StringComparer.Ordinal).ToArray();

    private static Dependency[] ReadDependencies(ProjectLibrary project, PlcSoftware plc, LibraryTypeVersion version, ILibrary source)
    {
        var result = new List<Dependency>();
        var visited = new HashSet<Guid> { version.Guid };

        void Visit(LibraryTypeVersion parent)
        {
            foreach (var dependency in parent.Dependencies)
            {
                if (!visited.Add(dependency.Guid)) continue;
                var type = dependency.TypeObject;
                var installed = project.FindType(type.Guid)?.Versions.FirstOrDefault(candidate => candidate.Guid == dependency.Guid);
                var paths = installed == null ? Array.Empty<string>() : InstancePaths(installed, plc);
                result.Add(new Dependency(type.Guid, dependency.Guid, type.Name, dependency.VersionNumber.ToString(), paths, LibraryPath(type, source)));
                Visit(dependency);
            }
        }

        Visit(version);
        return result.OrderBy(dependency => dependency.TypeId).ThenBy(dependency => dependency.VersionId).ToArray();
    }

    private static bool SameSelection(Selection expected, Selection actual) => Equals(expected.Plc, actual.Plc) &&
        Equals(expected.Target, actual.Target) && expected.Name == actual.Name && expected.SourceTimestamp == actual.SourceTimestamp &&
        expected.TypeId == actual.TypeId && expected.VersionId == actual.VersionId && expected.ContentType == actual.ContentType &&
        Equals(expected.Entry.Copy, actual.Entry.Copy) && expected.ProjectLibraryEntry == actual.ProjectLibraryEntry &&
        SameDependencies(expected.Dependencies, actual.Dependencies);

    private static bool SameDependencies(Dependency[] expected, Dependency[] actual) =>
        expected.Length == actual.Length && expected.Zip(actual, (left, right) =>
            left.TypeId == right.TypeId && left.VersionId == right.VersionId && left.Entry == right.Entry &&
            left.Instances.SequenceEqual(right.Instances)).All(same => same);
}
