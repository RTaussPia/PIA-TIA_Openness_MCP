using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using Siemens.Engineering;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.Supervision;

namespace Pia.Custom;

internal sealed class PlcCopyProDiag
{
    private readonly string originalSnapshot;
    private readonly string expectedSnapshot;
    private readonly byte[] workbook;

    internal int SupervisionCount { get; }
    internal string[] References { get; }
    internal string[] SourceReferences { get; }

    private PlcCopyProDiag(string originalSnapshot, string expectedSnapshot, byte[] workbook,
        int supervisionCount, string[] references, string[] sourceReferences)
    {
        this.originalSnapshot = originalSnapshot;
        this.expectedSnapshot = expectedSnapshot;
        this.workbook = workbook;
        SupervisionCount = supervisionCount;
        References = references;
        SourceReferences = sourceReferences;
    }

    internal static PlcCopyProDiag Prepare(FB source, string targetName, IReadOnlyDictionary<string, string> mappings)
    {
        if (!source.IsConsistent || !string.IsNullOrEmpty(source.Namespace))
            throw new FormatException("The ProDiag source must be consistent and in the PLC root namespace.");
        byte[] exported = Export(source);
        using var data = new MemoryStream();
        data.Write(exported, 0, exported.Length);
        string original;
        string expected;
        string[] references;
        string[] sourceReferences;
        int count;
        using (var archive = new ZipArchive(data, ZipArchiveMode.Update, true))
        {
            var sheet = new PlcProDiagWorkbook(archive);
            original = sheet.Snapshot(true);
            references = sheet.Map(source.Name, targetName, mappings, out sourceReferences);
            expected = sheet.Snapshot(false);
            count = sheet.SupervisionCount;
            sheet.SaveChanges(archive);
        }
        return new PlcCopyProDiag(original, expected, data.ToArray(), count, references, sourceReferences);
    }

    internal bool Matches(PlcCopyProDiag other) =>
        originalSnapshot == other.originalSnapshot && expectedSnapshot == other.expectedSnapshot;

    internal void Apply(FB target, PlcSourceWorkspace workspace, int index)
    {
        var file = new FileInfo(Path.Combine(workspace.Directory.FullName, "prodiag-" + index + ".xlsx"));
        File.WriteAllBytes(file.FullName, workbook);
        var provider = RequireProvider(target);
        if (SupervisionCount != 0 &&
            provider.ImportSupervisionsFromXlsx(file, ImportOptions.None).State != SupervisionXlsxResultState.Success)
            throw new FormatException("TIA Portal rejected the copied ProDiag supervisions.");
        // Replace the default settings of the newly created ProDiag block after its supervisions exist.
        if (provider.ImportSupervisionSettingsFromXlsx(file, ImportOptions.Override).State != SupervisionXlsxResultState.Success)
            throw new FormatException("TIA Portal rejected the copied ProDiag settings.");
    }

    internal void Verify(FB target)
    {
        using var data = new MemoryStream(Export(target));
        using var archive = new ZipArchive(data, ZipArchiveMode.Read);
        var readBack = new PlcProDiagWorkbook(archive);
        string? difference = PlcProDiagWorkbook.Difference(expectedSnapshot, readBack.Snapshot(false));
        if (difference != null) throw new FormatException(difference);
    }

    private static byte[] Export(FB block)
    {
        using var workspace = new PlcSourceWorkspace();
        var file = new FileInfo(Path.Combine(workspace.Directory.FullName, "supervisions.xlsx"));
        var result = RequireProvider(block).ExportSupervisionsToXlsx(file);
        file.Refresh();
        if (result.State != SupervisionXlsxResultState.Success || !file.Exists || file.Length > 8 * 1024 * 1024)
            throw new FormatException("TIA Portal did not provide a readable ProDiag workbook.");
        return File.ReadAllBytes(file.FullName);
    }

    private static SupervisionProvider RequireProvider(FB block) => block.GetService<SupervisionProvider>() ??
        throw new FormatException("The ProDiag supervision provider is unavailable.");
}
