using System.Text.Json;
using Meridian.Contracts.Export;
using Meridian.Storage.Replay;

namespace Meridian.Storage.Export;

public sealed partial class AnalysisExportService
{
    private static async Task SnapshotInputsAsync(List<SourceFile> files, DirectoryInfo directory, CancellationToken ct)
    {
        for (var i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var file = files[i];
            var path = Path.Combine(directory.FullName, $"{i}{Path.GetExtension(file.Path)}");
            await using var source = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await source.CopyToAsync(target, ct).ConfigureAwait(false);
            file.SnapshotPath = path;
        }
    }

    /// <summary>
    /// Judges the request's intended use against the usage rights declared for every provider whose
    /// records fall inside the export scope. Writes nothing and contacts no provider.
    /// </summary>
    /// <returns>The assessment, or null when the request names no intended use.</returns>
    /// <exception cref="ArgumentException">The intended use is not a known use.</exception>
    public async Task<ExportUsageRightsAssessment?> AssessUsageRightsAsync(ExportRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await AssessUsageRightsAsync(request, FindSourceFiles(request), ct).ConfigureAwait(false);
    }

    private async Task<ExportUsageRightsAssessment?> AssessUsageRightsAsync(
        ExportRequest request,
        List<SourceFile> sourceFiles,
        CancellationToken ct)
    {
        if (request.IntendedUse is null)
            return null;

        var use = ExportUsageRightsEvaluator.ParseUse(request.IntendedUse)
            ?? throw new ArgumentException(
                $"'{request.IntendedUse}' is not a use. Choose from research, backtest, display, redistribution, valuation.",
                nameof(request));

        var filesPerSource = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var unattributedFiles = 0;
        foreach (var file in sourceFiles)
        {
            var (sources, hasUnattributed) = await ReadRecordSourcesAsync(file.ReadPath, file.PathSource, ct).ConfigureAwait(false);
            foreach (var source in sources)
                filesPerSource[source] = filesPerSource.GetValueOrDefault(source) + 1;
            if (hasUnattributed)
                unattributedFiles++;
        }

        return ExportUsageRightsEvaluator.Evaluate(use, filesPerSource, unattributedFiles, _entitlements?.GetSnapshot());
    }

    /// <summary>
    /// Reads the provider identity of every record in a retained file. A file is scanned in full
    /// because one symbol file can hold records from several providers.
    /// </summary>
    private static async Task<(IReadOnlyCollection<string> Sources, bool HasUnattributed)> ReadRecordSourcesAsync(
        string path,
        string? pathSource,
        CancellationToken ct)
    {
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // A path can supply a missing identity but cannot override a different recorded provider.
        if (pathSource is not null)
            sources.Add(pathSource.Trim());
        var hasUnattributed = false;
        await using var stream = File.OpenRead(path);
        using var reader = new StreamReader(CompressedJsonlStream.Decompress(stream, path));
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var named = false;
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in doc.RootElement.EnumerateObject())
                {
                    if (!property.Name.Equals("source", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var source = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
                    if (ExportUsageRightsEvaluator.IsUnattributed(source))
                        continue;
                    sources.Add(source!.Trim());
                    named = true;
                }
            }

            if (!named && pathSource is null)
                hasUnattributed = true;
        }

        return (sources, hasUnattributed);
    }
}
