using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Core.Logging;
using Meridian.Storage.Archival;
using Parquet;
using Meridian.Storage.Columnar;
using Meridian.Storage.Replay;
using Parquet.Schema;
using Serilog;

namespace Meridian.Storage.Services;

/// <summary>
/// Background service that detects completed trading days' JSONL files
/// and converts them to Parquet format for optimized analytics queries.
/// Only converts files from prior trading days (never the current day's live data).
/// </summary>
public sealed class ParquetConversionService
{
    private readonly ILogger _log = LoggingSetup.ForContext<ParquetConversionService>();
    private readonly StorageOptions _options;
    private readonly string _parquetOutputDir;

    private const int DefaultRowGroupSize = 10_000;

    /// <summary>
    /// Raise when a fix changes what a copy holds, so copies written before it are converted again.
    /// Version 2 stopped converting only one half of an archive stored both plain and compressed.
    /// </summary>
    internal const string ConverterVersion = "4";
    internal const string SourceDigestKey = "meridian.source.sha256";
    internal const string ConverterVersionKey = "meridian.converter.version";

    /// <summary>
    /// Test seam: invoked after each source line is read during schema discovery
    /// (<c>"discover"</c>), between passes (<c>"discovered"</c>) and after each row group is written (<c>"row-group"</c>), so tests can
    /// cancel at a deterministic point. Null in production.
    /// </summary>
    internal Action<string>? Checkpoint { get; set; }

    public ParquetConversionService(StorageOptions options)
    {
        _options = options;
        _parquetOutputDir = Path.Combine(options.RootPath, "_parquet");
    }

    /// <summary>
    /// Scan for JSONL files from completed trading days and convert them to Parquet.
    /// </summary>
    /// <param name="maxAgeDays">Only consider files from the last N days (default: 30).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Summary of conversion results.</returns>
    public async Task<ConversionSummary> ConvertCompletedDaysAsync(int maxAgeDays = 30, CancellationToken ct = default)
    {
        var summary = new ConversionSummary();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var cutoff = today.AddDays(-maxAgeDays);

        if (!Directory.Exists(_options.RootPath))
        {
            _log.Warning("Data root {RootPath} does not exist; skipping Parquet conversion", _options.RootPath);
            return summary;
        }

        Directory.CreateDirectory(_parquetOutputDir);

        // One archive can be on disk in two forms: compression publishes x.jsonl.gz and then deletes
        // x.jsonl, and a crash keeps both. They share one Parquet copy, so they are one conversion.
        var archives = Directory.EnumerateFiles(_options.RootPath, "*", SearchOption.AllDirectories)
            .Where(file => JsonlArchiveFiles.IsCanonicalArchivePath(file) && !IsExcluded(file))
            .GroupBy(GetParquetOutputPath, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .OrderBy(static group => group.Key, StringComparer.Ordinal)
            .Select(static group => (ParquetPath: group.Key, Files: group.Order(StringComparer.Ordinal).ToArray()))
            .ToList();

        foreach (var (parquetPath, files) in archives)
        {
            ct.ThrowIfCancellationRequested();

            // Ordinal order puts x.jsonl before x.jsonl.gz.
            var jsonlPath = files[^1];
            try
            {
                var fileDate = ExtractDateFromPath(jsonlPath);
                if (fileDate == null || fileDate >= today || fileDate < cutoff)
                    continue;

                // Unequal copies are refused even when a Parquet copy exists: it was made from one of them.
                if (files.Length > 1)
                    await RequireOneArchiveAsync(files, ct).ConfigureAwait(false);

                // An existing copy counts as converted only while it is at least as new as its
                // source. A late append to a completed day used to leave the Parquet copy stale
                // forever, because existence alone skipped it (data-pipeline-015).
                var sourceLength = new FileInfo(files.FirstOrDefault(File.Exists) ?? jsonlPath).Length;
                var refreshingStaleCopy = false;
                if (File.Exists(parquetPath))
                {
                    if (File.GetLastWriteTimeUtc(parquetPath) >= files.Max(File.GetLastWriteTimeUtc)
                        && await IsCurrentCopyAsync(parquetPath, jsonlPath, ct).ConfigureAwait(false))
                    {
                        summary.SkippedAlreadyConverted++;
                        continue;
                    }

                    refreshingStaleCopy = true;
                }

                var (convertedRecords, unparseableLines) = await ConvertJsonlFileToParquetAsync(jsonlPath, parquetPath, ct);
                if (unparseableLines > 0)
                {
                    summary.UnparseableLinesSkipped += unparseableLines;
                    _log.Warning("Skipped {UnparseableLines} unparseable lines converting {Source} to Parquet",
                        unparseableLines, jsonlPath);
                }

                if (convertedRecords == 0)
                {
                    summary.SkippedEmpty++;
                    continue;
                }

                if (refreshingStaleCopy)
                    summary.StaleCopiesRefreshed++;

                summary.FilesConverted++;
                summary.RecordsConverted += convertedRecords;
                summary.BytesSaved += sourceLength - new FileInfo(parquetPath).Length;

                _log.Information("Converted {Source} to Parquet ({RecordCount} records)",
                    Path.GetFileName(jsonlPath), convertedRecords);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                summary.Errors++;
                _log.Warning(ex, "Failed to convert {File} to Parquet", jsonlPath);
            }
        }

        _log.Information(
            "Parquet conversion complete: {Converted} files, {Records} records, {Skipped} skipped, {Errors} errors",
            summary.FilesConverted, summary.RecordsConverted, summary.SkippedAlreadyConverted, summary.Errors);

        return summary;
    }

    private DateOnly? ExtractDateFromPath(string path)
    {
        // Try to extract a date from the file path or name
        // Supports patterns: 2026-01-15, 2026/01/15, filename containing date
        var fileName = Path.GetFileNameWithoutExtension(path);
        if (fileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
            fileName = Path.GetFileNameWithoutExtension(fileName);

        // Only archive-relative segments carry session dates. A date in the configured
        // storage root or its parents must not replace the date retained by the archive.
        var segments = Path.GetRelativePath(_options.RootPath, path).Replace('\\', '/').Split('/');
        foreach (var segment in segments.Reverse())
        {
            if (DateOnly.TryParse(segment, out var date))
                return date;
        }

        // Try extracting date from filename (e.g., AAPL.Trade.2026-01-15)
        var parts = fileName.Split('.');
        foreach (var part in parts)
        {
            if (DateOnly.TryParse(part, out var date))
                return date;
        }

        // Fall back to file modification time
        var fileInfo = new FileInfo(path);
        if (fileInfo.Exists)
        {
            var modDate = DateOnly.FromDateTime(fileInfo.LastWriteTimeUtc);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            if (modDate < today)
                return modDate;
        }

        return null;
    }

    private string GetParquetOutputPath(string jsonlPath)
    {
        var relativePath = Path.GetRelativePath(_options.RootPath, jsonlPath);
        var suffix = relativePath.LastIndexOf(".jsonl", StringComparison.OrdinalIgnoreCase);
        return Path.Combine(_parquetOutputDir, relativePath[..suffix] + ".parquet");
    }

    // Only folders below the data root count. The root itself may sit under a folder such as
    // "my_archive", and a file name may contain any of these words.
    private bool IsExcluded(string path)
    {
        var folders = Path.GetRelativePath(_options.RootPath, path)
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[..^1];
        return folders.Any(static folder =>
            JsonlArchiveFiles.IsInternalDirectory(folder) ||
            folder.StartsWith("_wal", StringComparison.OrdinalIgnoreCase) ||
            folder.StartsWith("_archive", StringComparison.OrdinalIgnoreCase) ||
            folder.StartsWith("_parquet", StringComparison.OrdinalIgnoreCase));
    }

    /// <exception cref="IOException">The files do not hold the same records.</exception>
    private static async Task RequireOneArchiveAsync(string[] files, CancellationToken ct)
    {
        if (files.Length > 2 ||
            !files[0].EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) ||
            !files[1].EndsWith(".jsonl.gz", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(files[0], JsonlArchiveFiles.LogicalPath(files[1]),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new IOException($"More than one file claims the same Parquet copy: {string.Join(", ", files)}");

        // Use the actual gzip suffix casing when opening the pair on case-sensitive filesystems.
        await using var proven = await JsonlArchiveFiles.OpenReadAsync(files[1], ct).ConfigureAwait(false);
    }

    private static async Task<bool> IsCurrentCopyAsync(string parquetPath, string source, CancellationToken ct)
    {
        string? expected;
        try
        {
            await using var stream = File.OpenRead(parquetPath);
            await using var reader = await ParquetReader.CreateAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (!reader.CustomMetadata.TryGetValue(ConverterVersionKey, out var version) || version != ConverterVersion
                || !reader.CustomMetadata.TryGetValue(SourceDigestKey, out expected))
                return false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return false; // Unreadable: the source is still here, so write the copy again.
        }

        // Restores and in-place corrections can preserve both timestamp and byte count.
        // Hash decompressed bytes so equivalent archive encodings have the same identity.
        await using var capture = await JsonlCapture.OpenSharedAsync(source, ct).ConfigureAwait(false);
        var actual = await Sha256Digest.ComputeAsync(capture.Content, ct).ConfigureAwait(false);
        return Sha256Digest.FixedEquals(expected, actual);
    }

    private async Task<(long Records, long UnparseableLines)> ConvertJsonlFileToParquetAsync(
        string jsonlPath,
        string parquetPath,
        CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(parquetPath)!);

        var (schema, digest) = await DiscoverSchemaAsync(jsonlPath, ct).ConfigureAwait(false);
        Checkpoint?.Invoke("discovered");
        if (schema.Length == 0)
            return (0, 0);

        long convertedRecords = 0;
        long unparseableLines = 0;

        // Written to a temp file and renamed into place only when complete. The skip check
        // in ConvertAsync treats an existing output as converted, so a truncated file left
        // at the final path by a cancelled or failed run would permanently hide those rows.
        await AtomicFileWriter.WriteStreamAsync(parquetPath, async fileStream =>
        {
            await using var writer = await ParquetWriter.CreateAsync(new ParquetSchema(schema), fileStream, cancellationToken: ct).ConfigureAwait(false);
            writer.CustomMetadata = new Dictionary<string, string>
            {
                [ConverterVersionKey] = ConverterVersion,
                [SourceDigestKey] = digest
            };

            var batch = new List<Dictionary<string, JsonElement>>(DefaultRowGroupSize);

            // The form named here may be compressed or removed meanwhile; the capture reads whichever remains.
            await using var capture = await JsonlCapture.OpenSharedAsync(jsonlPath, ct).ConfigureAwait(false);
            using var hashed = new HashingReadStream(capture.Content);
            using var reader = new StreamReader(hashed, leaveOpen: true);
            while (!reader.EndOfStream)
            {
                // Throw rather than break: ending the loop quietly would commit a file that
                // looks complete but holds only part of the source.
                ct.ThrowIfCancellationRequested();

                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                if (!TryParseRecord(line, out var record))
                {
                    unparseableLines++;
                    continue;
                }

                batch.Add(record);
                if (batch.Count >= DefaultRowGroupSize)
                {
                    await WriteRowGroupAsync(writer, schema, batch, ct).ConfigureAwait(false);
                    convertedRecords += batch.Count;
                    batch.Clear();
                    Checkpoint?.Invoke("row-group");
                }
            }

            // Both passes must describe the same archive. Throw inside the atomic write so a
            // new column or a replacement source cannot silently invalidate the discovered schema.
            if (!Sha256Digest.FixedEquals(digest, Convert.ToHexStringLower(hashed.CurrentHash())))
                throw new IOException("JSONL changed during conversion. Retry with a stable archive.");

            if (batch.Count > 0)
            {
                await WriteRowGroupAsync(writer, schema, batch, ct).ConfigureAwait(false);
                convertedRecords += batch.Count;
            }
        }, ct).ConfigureAwait(false);

        return (convertedRecords, unparseableLines);
    }

    private async Task<(DataField[] Fields, string Digest)> DiscoverSchemaAsync(string path, CancellationToken ct)
    {
        var fieldTypes = new Dictionary<string, Type?>(StringComparer.Ordinal);

        // The form named here may be compressed or removed meanwhile; the capture reads whichever remains.
        await using var capture = await JsonlCapture.OpenSharedAsync(path, ct).ConfigureAwait(false);
        using var hashed = new HashingReadStream(capture.Content);
        using var reader = new StreamReader(hashed, leaveOpen: true);
        while (!reader.EndOfStream)
        {
            // A schema built from part of the file would drop columns, so cancel outright.
            ct.ThrowIfCancellationRequested();

            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            Checkpoint?.Invoke("discover");
            if (string.IsNullOrWhiteSpace(line) || !TryParseRecord(line, out var record))
                continue;

            foreach (var (name, value) in record)
            {
                // A null says nothing about the type; as text it would turn a number column into strings.
                if (value.ValueKind == JsonValueKind.Null)
                {
                    fieldTypes.TryAdd(name, null);
                    continue;
                }

                var inferredType = InferClrType(value);
                if (fieldTypes.TryGetValue(name, out var existingType) && existingType is not null)
                {
                    fieldTypes[name] = MergeClrTypes(existingType, inferredType);
                }
                else
                {
                    fieldTypes[name] = inferredType;
                }
            }
        }

        var fields = fieldTypes
            .OrderBy(kvp => kvp.Key, StringComparer.Ordinal)
            .Select(kvp => CreateDataField(kvp.Key, kvp.Value ?? typeof(string)))
            .ToArray();
        return (fields, Convert.ToHexStringLower(hashed.CurrentHash()));
    }

    private static bool TryParseRecord(string line, out Dictionary<string, JsonElement> record)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            record = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                record[prop.Name] = prop.Value.Clone();
            }

            return true;
        }
        catch
        {
            record = null!;
            return false;
        }
    }

    private static async Task WriteRowGroupAsync(
        ParquetWriter writer,
        IReadOnlyList<DataField> schema,
        IReadOnlyList<Dictionary<string, JsonElement>> records,
        CancellationToken ct)
    {
        if (schema.Count == 0 || records.Count == 0)
            return;

        using var groupWriter = writer.CreateRowGroup();
        foreach (var field in schema)
        {
            await groupWriter.WriteColumnAsync(BuildColumn(field, records), ct).ConfigureAwait(false);
        }
    }

    // Every column is nullable. A missing value written as zero, false or "" changes averages and minimums.
    private static ParquetDataColumn BuildColumn(DataField field, IReadOnlyList<Dictionary<string, JsonElement>> records)
    {
        if (field.ClrType == typeof(long))
            return new ParquetDataColumn(field, Values(static v => v.GetInt64()));
        if (field.ClrType == typeof(decimal))
            return new ParquetDataColumn(field, Values(static v => v.GetDecimal()));
        if (field.ClrType == typeof(double))
            return new ParquetDataColumn(field, Values(static v => v.GetDouble()));
        if (field.ClrType == typeof(bool))
            return new ParquetDataColumn(field, Values(static v => v.GetBoolean()));

        return new ParquetDataColumn(field, records.Select(record => Present(record) is { } value
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString()
            : null).ToArray());

        // Schema discovery read every record, so a present value always has the column's type.
        T?[] Values<T>(Func<JsonElement, T> read) where T : struct
            => records.Select(record => Present(record) is { } value ? read(value) : (T?)null).ToArray();

        JsonElement? Present(Dictionary<string, JsonElement> record)
            => record.TryGetValue(field.Name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;
    }

    private static Type InferClrType(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetInt64(out _) => typeof(long),
        JsonValueKind.Number => IsExactDecimal(value) ? typeof(decimal) : typeof(double),
        JsonValueKind.True or JsonValueKind.False => typeof(bool),
        _ => typeof(string)
    };

    /// <summary>
    /// Whether the number fits a DECIMAL(38,18) column without losing a digit. Reading it as a decimal
    /// is not proof: a number with more than 28 digits is rounded without an error.
    /// </summary>
    private static bool IsExactDecimal(JsonElement value)
    {
        const int exactDigits = 28;
        const int columnScale = 18;
        const decimal columnLimit = 1e20m;
        var mantissa = value.GetRawText().AsSpan();
        var exponent = mantissa.IndexOfAny('e', 'E');
        if (exponent >= 0)
            mantissa = mantissa[..exponent];
        var digits = 0;
        foreach (var character in mantissa)
        {
            if (char.IsAsciiDigit(character) && (digits > 0 || character != '0'))
                digits++;
        }

        return digits <= exactDigits
            && value.TryGetDecimal(out var number)
            && number.Scale <= columnScale
            && Math.Abs(number) < columnLimit;
    }

    private static Type MergeClrTypes(Type existing, Type incoming)
    {
        if (existing == incoming)
            return existing;
        if (!IsNumber(existing) || !IsNumber(incoming))
            return typeof(string);

        return existing == typeof(double) || incoming == typeof(double) ? typeof(double) : typeof(decimal);

        static bool IsNumber(Type type) => type == typeof(long) || type == typeof(decimal) || type == typeof(double);
    }

    private static DataField CreateDataField(string name, Type clrType)
    {
        if (clrType == typeof(long))
            return new DataField<long?>(name);
        if (clrType == typeof(decimal))
            return new DataField<decimal?>(name);
        if (clrType == typeof(double))
            return new DataField<double?>(name);
        if (clrType == typeof(bool))
            return new DataField<bool?>(name);

        return new DataField<string>(name);
    }
}

/// <summary>
/// Summary of a Parquet conversion batch run.
/// </summary>
public sealed class ConversionSummary
{
    public int FilesConverted { get; set; }
    public long RecordsConverted { get; set; }
    public long BytesSaved { get; set; }
    public int SkippedAlreadyConverted { get; set; }
    public int SkippedEmpty { get; set; }

    /// <summary>Existing Parquet copies rewritten because their source changed after conversion.</summary>
    public int StaleCopiesRefreshed { get; set; }

    /// <summary>Source lines that could not be parsed as JSON records and are absent from the Parquet copies.</summary>
    public long UnparseableLinesSkipped { get; set; }

    public int Errors { get; set; }
}
