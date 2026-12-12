using System.Text.Json;
using Meridian.Contracts.Export;
using Meridian.Storage.Replay;

namespace Meridian.Storage.Export;

public sealed partial class AnalysisExportService
{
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
            var (sources, hasUnattributed) = file.PathSource is { } pathSource
                ? ([pathSource], false)
                : await ReadRecordSourcesAsync(file.Path, ct).ConfigureAwait(false);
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
        CancellationToken ct)
    {
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasUnattributed = false;
        await using var stream = File.OpenRead(path);
        using var reader = new StreamReader(CompressedJsonlStream.Decompress(stream, path));
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            string? source = null;
            using (var doc = JsonDocument.Parse(line))
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in doc.RootElement.EnumerateObject())
                    {
                        if (property.NameEquals("source") || property.NameEquals("Source"))
                        {
                            source = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
                            break;
                        }
                    }
                }
            }

            if (ExportUsageRightsEvaluator.IsUnattributed(source))
                hasUnattributed = true;
            else
                sources.Add(source!.Trim());
        }

        return (sources, hasUnattributed);
    }
}
