using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Meridian.Core.Logging;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;
using Parquet;
using Parquet.Data;
using Parquet.Schema;
using Serilog;

namespace Meridian.Storage.Export;

/// <summary>
/// Service for exporting collected market data in analysis-ready formats.
/// Split into partial classes: Formats (CSV/Parquet/JSONL/Lean/SQL/XLSX), IO (documentation/loaders/utilities).
/// </summary>
public sealed partial class AnalysisExportService
{
    private static readonly string[] JsonlSourcePatterns =
    [
        "*.jsonl",
        "*.jsonl.gz",
        "*.jsonl.gzip",
        "*.jsonl.zst",
        "*.jsonl.lz4",
        "*.jsonl.br"
    ];

    private readonly ILogger _log = LoggingSetup.ForContext<AnalysisExportService>();
    private readonly string _dataRoot;
    private readonly Dictionary<string, ExportProfile> _profiles;
    private readonly JsonlStoragePolicy _storagePolicy;
    private readonly ExportValidator _validator;
    private readonly IExportEntitlementCatalog? _entitlements;

    public AnalysisExportService(string dataRoot)
        : this(new StorageOptions { RootPath = dataRoot })
    {
    }

    public AnalysisExportService(StorageOptions storageOptions)
        : this(storageOptions, entitlements: null)
    {
    }

    /// <param name="storageOptions">Storage layout of the retained data.</param>
    /// <param name="entitlements">
    /// Operator usage-rights declarations checked when a request names an intended use. Without a
    /// catalog every source is undeclared, so only internal uses can be established.
    /// </param>
    public AnalysisExportService(StorageOptions storageOptions, IExportEntitlementCatalog? entitlements)
    {
        ArgumentNullException.ThrowIfNull(storageOptions);
        _entitlements = entitlements;

        _dataRoot = storageOptions.RootPath;
        _profiles = ExportProfile.GetBuiltInProfiles()
            .ToDictionary(p => p.Id, p => p);
        _storagePolicy = new JsonlStoragePolicy(storageOptions);
        _validator = new ExportValidator(storageOptions);
    }

    /// <summary>
    /// Get all available export profiles.
    /// </summary>
    public IReadOnlyList<ExportProfile> GetProfiles() => _profiles.Values.ToList();

    /// <summary>
    /// Get a specific profile by ID.
    /// </summary>
    public ExportProfile? GetProfile(string profileId) =>
        _profiles.TryGetValue(profileId, out var profile) ? profile : null;

    /// <summary>
    /// Register a custom export profile.
    /// </summary>
    public void RegisterProfile(ExportProfile profile)
    {
        _profiles[profile.Id] = profile;
        _log.Information("Registered export profile: {ProfileId} ({Name})", profile.Id, profile.Name);
    }

    /// <summary>
    /// Preview an export without writing any files.
    /// Returns record counts, file sizes, date ranges, and sample records.
    /// </summary>
    public async Task<ExportPreviewResult> PreviewAsync(ExportRequest request, int sampleSize = 5, CancellationToken ct = default)
    {
        var profile = request.CustomProfile ?? GetProfile(request.ProfileId);
        if (profile is null)
            return new ExportPreviewResult { Error = $"Unknown profile: {request.ProfileId}" };

        try
        {
            var sourceFiles = FindSourceFiles(request, profile.Format == ExportFormat.Parquet);
            // Adjacent amendment files must be included in the rights and
            // size checks. Their rows are not requested trade observations.
            bool Dependency(SourceFile file) => profile.Format == ExportFormat.Lean &&
                string.Equals(file.EventType, "TradeAmendment", StringComparison.OrdinalIgnoreCase) &&
                request.EventTypes is { Length: > 0 } &&
                !request.EventTypes.Contains("TradeAmendment", StringComparer.OrdinalIgnoreCase);

            var symbols = sourceFiles
                .Where(f => f.Symbol != null && !Dependency(f))
                .Select(f => f.Symbol!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s)
                .ToArray();

            var eventTypes = sourceFiles
                .Where(f => f.EventType != null && !Dependency(f))
                .Select(f => f.EventType!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(t => t)
                .ToArray();

            long totalRecords = 0;
            long totalSourceBytes = 0;
            var sampleRecords = new List<Dictionary<string, object?>>();
            var dates = new HashSet<DateTime>();
            bool IncludeTrade(JsonElement row)
            {
                if (!InObservationWindow(row, request, true, out var day))
                    return false;
                dates.Add(day);
                return true;
            }

            foreach (var file in sourceFiles)
            {
                var fileInfo = new FileInfo(file.Path);
                totalSourceBytes += fileInfo.Length;
                if (Dependency(file))
                    continue;

                var byExecution = profile.Format == ExportFormat.Lean &&
                    string.Equals(file.EventType, "Trade", StringComparison.OrdinalIgnoreCase);
                if (!byExecution && file.Date is { } partition)
                    dates.Add(partition);
                await foreach (var record in ReadJsonlRecordsAsync(file.Path, ct, profile.Format, byExecution ? IncludeTrade : null))
                {
                    totalRecords++;
                    if (sampleRecords.Count < sampleSize)
                    {
                        if (profile.Format == ExportFormat.Parquet)
                        {
                            ValidateMembership(record, file.Symbol, CanonicalEvent(file.EventType));
                            foreach (var key in record.Keys)
                                if (record[key] is ExactNumber number)
                                    record[key] = number.ToInvariantString();
                        }
                        sampleRecords.Add(record);
                    }
                }
            }

            // Estimate output size based on format compression ratios
            var estimatedOutputBytes = profile.Format switch
            {
                ExportFormat.Parquet => (long)(totalSourceBytes * 0.3),
                ExportFormat.Csv => (long)(totalSourceBytes * 0.8),
                ExportFormat.Arrow => (long)(totalSourceBytes * 0.4),
                ExportFormat.Xlsx => (long)(totalSourceBytes * 0.5),
                _ => totalSourceBytes
            };

            return new ExportPreviewResult
            {
                ProfileId = profile.Id,
                ProfileName = profile.Name,
                Format = profile.Format.ToString().ToLowerInvariant(),
                SourceFileCount = sourceFiles.Count,
                TotalRecords = totalRecords,
                TotalSourceBytes = totalSourceBytes,
                EstimatedOutputBytes = estimatedOutputBytes,
                Symbols = symbols,
                EventTypes = eventTypes,
                DateRange = dates.Count > 0
                    ? new ExportDateRange
                    {
                        Start = dates.Min(),
                        End = dates.Max(),
                        TradingDays = CountTradingDays(dates.Min(), dates.Max())
                    }
                    : null,
                SampleRecords = sampleRecords.ToArray(),
                UsageRights = await AssessUsageRightsAsync(request, sourceFiles, ct).ConfigureAwait(false)
            };
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Export preview failed for profile {ProfileId}", request.ProfileId);
            return new ExportPreviewResult { Error = ex.Message };
        }
    }

    /// <summary>
    /// Generate a standalone loader script without performing a full export.
    /// </summary>
    public async Task<string> GenerateStandaloneLoaderAsync(
        string outputDir,
        string targetTool,
        string[]? symbols = null,
        CancellationToken ct = default)
    {
        var profile = ResolveProfileForTargetTool(targetTool);
        if (profile is null)
            return string.Empty;

        Directory.CreateDirectory(outputDir);
        if (string.Equals(profile.TargetTool, "PostgreSQL", StringComparison.OrdinalIgnoreCase))
        {
            // A standalone script describes the exported v2 schema. There may be
            // zero or many source partitions, none of which is a COPY input.
            await Archival.AtomicFileWriter.WriteAsync(Path.Combine(outputDir, "create_tables.sql"), ObservationDdl, ct);
            await GenerateDataDictionaryAsync(outputDir, ["Trade", "BboQuote"], profile, ct);
            return await GenerateLoaderScriptAsync(outputDir, profile, [new ExportedFile { RelativePath = "observations.csv" }], ct);
        }

        // Build mock file list from what's in storage
        var sourceFiles = FindSourceFiles(new ExportRequest
        {
            Symbols = symbols,
            StartDate = DateTime.MinValue,
            EndDate = DateTime.MaxValue
        });

        var exportedFiles = sourceFiles.Select(f => new ExportedFile
        {
            Path = f.Path,
            RelativePath = Path.GetFileName(f.Path),
            Symbol = f.Symbol,
            EventType = f.EventType,
            Format = profile.Format switch
            {
                ExportFormat.Parquet => "parquet",
                ExportFormat.Csv => "csv",
                ExportFormat.Arrow => "arrow",
                _ => "csv"
            }
        }).ToList();

        var scriptPath = await GenerateLoaderScriptAsync(outputDir, profile, exportedFiles, ct);
        await GenerateDataDictionaryAsync(outputDir, ["Trade", "BboQuote"], profile, ct);

        return scriptPath;
    }

    private static ExportProfile? ResolveProfileForTargetTool(string targetTool) =>
        targetTool.ToLowerInvariant() switch
        {
            "python" or "pandas" => ExportProfile.PythonPandas,
            "r" or "rstats" => ExportProfile.RStats,
            "pyarrow" or "arrow" => ExportProfile.ArrowFeather,
            "postgresql" or "postgres" => ExportProfile.PostgreSql,
            "runmat" or "matlab" => ExportProfile.RunMat,
            _ => null
        };

    /// <summary>
    /// Export data according to the request.
    /// </summary>
    public async Task<ExportResult> ExportAsync(ExportRequest request, CancellationToken ct = default)
    {
        var profile = request.CustomProfile ?? GetProfile(request.ProfileId);
        if (profile is null)
            return ExportResult.CreateFailure(request.ProfileId, $"Unknown profile: {request.ProfileId}");

        var result = ExportResult.CreateSuccess(profile.Id, request.OutputDirectory);
        OutputArtifactSnapshot? outputSnapshot = null;
        var exportSucceeded = false;
        DirectoryInfo? inputSnapshot = null;

        try
        {
            outputSnapshot = OutputArtifactSnapshot.Capture(request.OutputDirectory);

            _log.Information("Starting export with profile {ProfileId} to {OutputDir}",
                profile.Id, request.OutputDirectory);

            // Pre-export validation
            if (request.ValidateBeforeExport)
            {
                var validation = await _validator.ValidateAsync(request, ct);
                if (!validation.IsValid)
                {
                    var errorMessages = string.Join("; ", validation.Errors.Select(e => e.Message));
                    _log.Warning("Pre-export validation failed: {Errors}", errorMessages);
                    return ExportResult.CreateFailure(profile.Id, $"Validation failed: {errorMessages}");
                }

                // Append any warnings to the result
                var warningMessages = validation.Warnings.Select(w => $"[Validation] {w.Message}").ToArray();
                if (warningMessages.Length > 0)
                    result.Warnings = [.. result.Warnings, .. warningMessages];
            }

            // Find source files to export
            var sourceFiles = FindSourceFiles(request, profile.Format == ExportFormat.Parquet);

            // The collector may replace a partition between assessment and export. Both steps
            // must read the same bytes. Keep original paths for output names and lineage only.
            if (request.IntendedUse is not null && sourceFiles.Count > 0)
            {
                inputSnapshot = Directory.CreateTempSubdirectory("meridian-export-");
                await SnapshotInputsAsync(sourceFiles, inputSnapshot, ct).ConfigureAwait(false);
            }

            // A refused export leaves no output.
            result.UsageRights = await AssessUsageRightsAsync(request, sourceFiles, ct).ConfigureAwait(false);
            if (result.UsageRights is { IsPermitted: false } refused)
            {
                _log.Warning(
                    "Export refused for intended use {IntendedUse}: {Summary}",
                    refused.IntendedUse, refused.Summary);
                result.Success = false;
                result.Error = $"{refused.Summary} {refused.Remediation}";
                result.CompletedAt = DateTime.UtcNow;
                return result;
            }

            // Ensure output directory exists
            Directory.CreateDirectory(request.OutputDirectory);
            if (sourceFiles.Count is 0)
            {
                result.Warnings = [.. result.Warnings, "No source data found for the specified criteria"];
                result.Success = false;
                result.Error = "No source data found for the specified export criteria.";
                result.CompletedAt = DateTime.UtcNow;
                return result;
            }

            _log.Information("Found {FileCount} source files to export", sourceFiles.Count);

            // Export based on format
            var exportedFiles = new List<ExportedFile>();

            switch (profile.Format)
            {
                case ExportFormat.Csv:
                    exportedFiles = await ExportToCsvAsync(sourceFiles, request, profile, outputSnapshot, ct);
                    break;
                case ExportFormat.Parquet:
                    exportedFiles = await ExportToParquetAsync(
                        sourceFiles,
                        request,
                        profile,
                        outputSnapshot,
                        ct);
                    break;
                case ExportFormat.Jsonl:
                    exportedFiles = await ExportToJsonlAsync(sourceFiles, request, profile, ct);
                    break;
                case ExportFormat.Lean:
                    exportedFiles = await ExportToLeanAsync(sourceFiles, request, profile, outputSnapshot, ct);
                    break;
                case ExportFormat.Sql:
                    exportedFiles = await ExportToSqlAsync(sourceFiles, request, profile, outputSnapshot, ct);
                    break;
                case ExportFormat.Xlsx:
                    exportedFiles = await ExportToXlsxAsync(
                        sourceFiles,
                        request,
                        profile,
                        outputSnapshot,
                        ct);
                    break;
                case ExportFormat.Arrow:
                    exportedFiles = await ExportToArrowAsync(
                        sourceFiles,
                        request,
                        profile,
                        outputSnapshot,
                        ct);
                    break;
                default:
                    throw new NotSupportedException($"Format {profile.Format} is not supported");
            }

            if (exportedFiles.Count == 0 || exportedFiles.Sum(static file => file.RecordCount) == 0)
            {
                result.Success = false;
                result.Error = "No exportable records were found in the selected source data.";
                result.Warnings = [.. result.Warnings, result.Error];
                result.CompletedAt = DateTime.UtcNow;
                return result;
            }

            var formatEvidenceError = ValidateArtifactFormatEvidence(profile.Format, exportedFiles);
            if (formatEvidenceError is not null)
                throw new InvalidOperationException(formatEvidenceError);

            result.Files = exportedFiles.ToArray();
            result.FilesGenerated = exportedFiles.Count;
            result.TotalRecords = exportedFiles.Sum(f => f.RecordCount);
            result.TotalBytes = exportedFiles.Sum(f => f.SizeBytes);
            result.Symbols = exportedFiles
                .SelectMany(f => f.GetSymbols())
                .Distinct()
                .ToArray();

            result.DateRange = new ExportDateRange
            {
                Start = request.StartDate,
                End = request.EndDate,
                TradingDays = CountTradingDays(request.StartDate, request.EndDate)
            };

            // Generate supporting files
            if (profile.IncludeDataDictionary)
            {
                var dictPath = await GenerateDataDictionaryAsync(
                    request.OutputDirectory, request.EventTypes, profile, ct);
                result.DataDictionaryPath = dictPath;
            }

            if (profile.IncludeLoaderScript && (profile.Format != ExportFormat.Parquet || request.IncludeManifest))
            {
                var scriptPath = await GenerateLoaderScriptAsync(
                    request.OutputDirectory, profile, exportedFiles, ct);
                result.LoaderScriptPath = scriptPath;
            }

            // Generate lineage manifest with provenance information
            if (request.IncludeManifest)
            {
                var lineagePath = await GenerateLineageManifestAsync(
                    request.OutputDirectory, request, profile, sourceFiles, exportedFiles, result.UsageRights, ct);
                result.LineageManifestPath = lineagePath;
            }

            result.CompletedAt = DateTime.UtcNow;
            result.Success = true;
            exportSucceeded = true;

            _log.Information("Export completed: {FileCount} files, {RecordCount:N0} records, {Bytes:N0} bytes",
                result.FilesGenerated, result.TotalRecords, result.TotalBytes);

            return result;
        }
        catch (OperationCanceledException)
        {
            _log.Information("Export cancelled for profile {ProfileId}", profile.Id);
            throw;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Export failed for profile {ProfileId}", profile.Id);
            result.Success = false;
            result.Error = ex.Message;
            result.CompletedAt = DateTime.UtcNow;
            ResetArtifactEvidence(result);
            return result;
        }
        finally
        {
            if (inputSnapshot is not null)
            {
                try
                {
                    inputSnapshot.Delete(recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log.Warning(ex, "Could not remove temporary export inputs at {Path}", inputSnapshot.FullName);
                }
            }

            if (!exportSucceeded)
                CleanupNewExportArtifacts(outputSnapshot);
            else
                outputSnapshot?.DiscardBackups();
        }
    }

    private List<SourceFile> FindSourceFiles(ExportRequest request, bool requireEvent = false)
    {
        if (!Directory.Exists(_dataRoot))
            return new List<SourceFile>();

        // A trade-only Lean export is a restated projection. Include adjacent
        // receipt partitions and amendment dependencies in the same frozen
        // inputs and usage-rights check. Filter each trade by execution day.
        var includeAmendments = (request.CustomProfile ?? GetProfile(request.ProfileId))?.Format == ExportFormat.Lean &&
            (request.EventTypes is not { Length: > 0 } || request.EventTypes.Contains("Trade", StringComparer.OrdinalIgnoreCase));
        bool Amendment(SourceFile f) => includeAmendments && string.Equals(f.EventType, "TradeAmendment", StringComparison.OrdinalIgnoreCase);

        return JsonlSourcePatterns
            .SelectMany(pattern => Directory.GetFiles(_dataRoot, pattern, SearchOption.AllDirectories))
            .Distinct(GetPathComparer())
            .Select(ParseSourceFile)
            .Where(f => f is not null)
            .Select(f => f!)
            .Where(f => request.Symbols is not { Length: > 0 } ||
                        request.Symbols.Contains(f.Symbol, StringComparer.OrdinalIgnoreCase))
            .Where(f => _validator.OverlapsPartition(request, f.Date, Amendment(f) ||
                includeAmendments && string.Equals(f.EventType, "Trade", StringComparison.OrdinalIgnoreCase) ? 1 : 0))
            .Where(f => Amendment(f) || request.EventTypes is not { Length: > 0 } ||
                        request.EventTypes.Contains(requireEvent ? CanonicalEvent(f.EventType) : f.EventType,
                            StringComparer.OrdinalIgnoreCase))
            .OrderBy(f => f.Symbol)
            .ThenBy(f => f.Date)
            .ToList();
    }

    private SourceFile? ParseSourceFile(string path)
    {
        var metadata = _storagePolicy.TryParsePath(path);
        if (metadata is not null)
        {
            return new SourceFile
            {
                Path = path,
                Symbol = metadata.Symbol,
                EventType = metadata.EventType,
                Date = metadata.Date?.UtcDateTime,
                PathSource = ExportUsageRightsEvaluator.IsUnattributed(metadata.Source) ? null : metadata.Source,
                IsCompressed = CompressedJsonlStream.IsCompressed(path)
            };
        }

        return ParseLegacyFileName(path);
    }

    private static SourceFile? ParseLegacyFileName(string path)
    {
        var fileName = Path.GetFileName(path);
        var parts = fileName.Split('.');

        if (parts.Length < 2)
            return null;

        // Handle patterns like: AAPL.Trade.jsonl, SPY.BboQuote.2026-01-03.jsonl.gz
        var result = new SourceFile
        {
            Path = path,
            IsCompressed = CompressedJsonlStream.IsCompressed(path)
        };

        // Try to extract symbol and event type
        result.Symbol = parts[0];

        if (parts.Length >= 3)
        {
            result.EventType = parts[1];

            // Check if there's a date component
            if (parts.Length >= 4 && DateTime.TryParse(parts[2], out var date))
            {
                result.Date = date;
            }
        }

        return result;
    }

    private static int CountTradingDays(DateTime start, DateTime end)
    {
        var count = 0;
        for (var date = start.Date; date <= end.Date; date = date.AddDays(1))
        {
            if (date.DayOfWeek is not DayOfWeek.Saturday and not DayOfWeek.Sunday)
                count++;
        }
        return count;
    }

    /// <summary>
    /// Groups source files by symbol if requested, otherwise returns a single group.
    /// </summary>
    private static IEnumerable<IGrouping<string?, SourceFile>> GroupBySymbolIfRequired(
        List<SourceFile> files, bool splitBySymbol) =>
        splitBySymbol
            ? files.GroupBy(f => f.Symbol)
            : files.GroupBy(_ => (string?)"combined");

    private class SourceFile
    {
        public string Path { get; set; } = string.Empty;
        public string? SnapshotPath { get; set; }
        public string ReadPath => SnapshotPath ?? Path;
        public string? Symbol { get; set; }
        public string? EventType { get; set; }
        public DateTime? Date { get; set; }
        public bool IsCompressed { get; set; }

        /// <summary>Provider identity encoded in the storage path, when the naming convention carries one.</summary>
        public string? PathSource { get; set; }
    }
}
