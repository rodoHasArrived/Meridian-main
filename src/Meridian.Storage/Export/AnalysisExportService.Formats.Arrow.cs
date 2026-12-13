using System.Globalization;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;

namespace Meridian.Storage.Export;

/// <summary>
/// Apache Arrow IPC (Feather v2) format export and type handling.
/// </summary>
public sealed partial class AnalysisExportService
{
    private async Task<List<ExportedFile>> ExportToArrowAsync(
        List<SourceFile> sourceFiles,
        ExportRequest request,
        ExportProfile profile,
        OutputArtifactSnapshot? outputSnapshot,
        CancellationToken ct)
    {
        var exportedFiles = new List<ExportedFile>();

        foreach (var group in GroupBySymbolIfRequired(sourceFiles, profile.SplitBySymbol))
        {
            var symbol = group.Key ?? "combined";
            var outputPath = Path.Combine(
                request.OutputDirectory,
                $"{symbol}_{DateTime.UtcNow:yyyyMMdd}.arrow");
            EnsureExportArtifactMayBeWritten(outputPath, request.OverwriteExisting);
            var stagedPath = CreateExportArtifactStagingPath(outputPath);

            try
            {
                // Collect all records to determine schema and build columnar data
                var records = new List<Dictionary<string, object?>>();

                foreach (var sourceFile in group)
                {
                    await foreach (var record in ReadJsonlRecordsAsync(sourceFile.ReadPath, ct, preserveExactNumbers: true))
                    {
                        records.Add(record);
                    }
                }

                if (records.Count > 0)
                {
                    await WriteArrowFileAsync(
                        stagedPath,
                        records,
                        profile.TimestampSettings,
                        ct);
                }
                else
                {
                    await WriteEmptyArrowFileAsync(stagedPath, ct);
                }

                var sizeBytes = new FileInfo(stagedPath).Length;
                var checksum = await ComputeChecksumAsync(stagedPath, ct);
                ct.ThrowIfCancellationRequested();
                CommitStagedExportArtifact(
                    stagedPath,
                    outputPath,
                    request.OverwriteExisting,
                    outputSnapshot);

                exportedFiles.Add(new ExportedFile
                {
                    Path = outputPath,
                    RelativePath = Path.GetFileName(outputPath),
                    Symbol = symbol,
                    Format = "arrow",
                    SizeBytes = sizeBytes,
                    RecordCount = records.Count,
                    ChecksumSha256 = checksum
                });
            }
            finally
            {
                DeleteStagedExportArtifact(stagedPath);
            }
        }

        return exportedFiles;
    }

    /// <summary>
    /// Writes records to an Apache Arrow IPC (Feather v2) file.
    /// Uses columnar layout for zero-copy reads in PyArrow, R arrow, Julia, and Spark.
    /// </summary>
    private async Task WriteArrowFileAsync(
        string path,
        List<Dictionary<string, object?>> records,
        TimestampSettings timestampSettings,
        CancellationToken ct,
        bool preserveTextTypes = false)
    {
        if (records.Count == 0)
            return;

        using var batch = BuildArrowRecordBatch(records, timestampSettings, preserveTextTypes, ct);
        var schema = batch.Schema;

        await using var stream = File.Create(path);
        using var writer = new ArrowFileWriter(stream, schema);
        await writer.WriteRecordBatchAsync(batch, ct);
        await writer.WriteEndAsync(ct);

        _log.Debug("Wrote {RecordCount} records to Arrow file: {Path}", records.Count, path);
    }

    /// <summary>
    /// Creates an empty Arrow IPC file with a minimal schema.
    /// </summary>
    private static async Task WriteEmptyArrowFileAsync(string path, CancellationToken ct)
    {
        var schema = CreateArrowSchema([new Field("_empty", StringType.Default, nullable: true)]);

        await using var stream = File.Create(path);
        using var writer = new ArrowFileWriter(stream, schema);
        using var batch = new RecordBatch(schema, new IArrowArray[] { new StringArray.Builder().Build() }, 0);
        await writer.WriteRecordBatchAsync(batch, ct);
        await writer.WriteEndAsync(ct);
    }

    private static TimestampType CreateTimestampType(TimestampSettings settings)
    {
        var unit = settings.Format switch
        {
            TimestampFormat.UnixSeconds => TimeUnit.Second,
            TimestampFormat.UnixMilliseconds => TimeUnit.Millisecond,
            TimestampFormat.UnixNanoseconds when settings.IncludeNanoseconds => TimeUnit.Nanosecond,
            TimestampFormat.UnixNanoseconds => TimeUnit.Microsecond,
            _ => TimeUnit.Microsecond
        };

        var timezone = string.IsNullOrWhiteSpace(settings.Timezone)
            ? "UTC"
            : settings.Timezone;
        return new TimestampType(unit, timezone);
    }

    private static bool LooksLikeTimestampColumn(string columnName) =>
        columnName.Contains("timestamp", StringComparison.OrdinalIgnoreCase) ||
        columnName.EndsWith("DateTime", StringComparison.OrdinalIgnoreCase) ||
        columnName.EndsWith("Time", StringComparison.OrdinalIgnoreCase) ||
        columnName.EndsWith("At", StringComparison.OrdinalIgnoreCase);

    private static DateTimeOffset? ConvertToArrowTimestamp(object? value) =>
        value switch
        {
            DateTimeOffset timestamp => timestamp.ToUniversalTime(),
            DateTime timestamp when timestamp.Kind == DateTimeKind.Utc =>
                new DateTimeOffset(timestamp),
            DateTime timestamp when timestamp.Kind == DateTimeKind.Local =>
                new DateTimeOffset(timestamp.ToUniversalTime()),
            DateTime timestamp =>
                new DateTimeOffset(DateTime.SpecifyKind(timestamp, DateTimeKind.Utc)),
            string text when DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var timestamp) => timestamp.ToUniversalTime(),
            _ => null
        };
}
