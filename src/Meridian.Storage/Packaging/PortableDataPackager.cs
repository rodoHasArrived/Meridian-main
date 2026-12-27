using System.IO.Compression;
using System.Security.Cryptography;
using Meridian.Contracts.Integrity;
using System.Text;
using System.Text.Json;
using Meridian.Core.Logging;
using Meridian.Core.Serialization;
using Meridian.Infrastructure.Contracts;
using Meridian.Storage.Archival;
using Serilog;

namespace Meridian.Storage.Packaging;

/// <summary>
/// Service for creating and importing portable data packages.
/// Packages include all data, metadata, quality reports, and scripts needed
/// for data portability and sharing.
/// Split into partial classes: Creation, Validation, Scripts.
/// </summary>
[ImplementsAdr("ADR-002", "Portable packaging for tiered storage export")]
public sealed partial class PortableDataPackager
{
    private readonly ILogger _log = LoggingSetup.ForContext<PortableDataPackager>();
    private readonly string _dataRoot;
    private readonly CompressionProfileManager? _compressionManager;
    private readonly IPortableLedgerValidator? _ledgerValidator;

    private const string ManifestFileName = "manifest.json";
    private const string DataDirectory = "data";
    private const string MetadataDirectory = "metadata";
    private const string ScriptsDirectory = "scripts";
    private const string QualityReportFileName = "quality_report.json";
    private const string DataDictionaryFileName = "data_dictionary.md";
    private const string ReadmeFileName = "README.md";

    /// <summary>
    /// Event raised to report packaging progress.
    /// </summary>
    public event EventHandler<PackageProgress>? ProgressChanged;

    public PortableDataPackager(string dataRoot, CompressionProfileManager? compressionManager = null)
        : this(dataRoot, compressionManager, ledgerValidator: null)
    {
    }

    /// <summary>Configures an accounting-owned validator without introducing accounting model
    /// dependencies into the storage transport. The original constructor remains market-data only.</summary>
    public PortableDataPackager(string dataRoot, CompressionProfileManager? compressionManager,
        IPortableLedgerValidator? ledgerValidator)
    {
        _dataRoot = dataRoot;
        _compressionManager = compressionManager;
        _ledgerValidator = ledgerValidator;
    }

    /// <summary>
    /// Create a portable data package.
    /// </summary>
    public async Task<PackageResult> CreatePackageAsync(
        PackageOptions options,
        CancellationToken ct = default)
    {
        var result = new PackageResult { StartedAt = DateTime.UtcNow };
        var warnings = new List<string>();

        try
        {
            _log.Information("Starting package creation: {PackageName}", options.Name);
            ReportProgress(result.JobId, PackageStage.Initializing, 0, 0, 0, 0);

            // Only Zip is actually implemented. The former TarGz writer emitted a bespoke gzip
            // text stream (not tar) that irreversibly corrupted binary content, and SevenZip
            // silently produced an empty file. Fail before anything is written.
            if (options.Format != PackageFormat.Zip)
            {
                return PackageResult.CreateFailure(
                    $"Package format '{options.Format}' is not implemented; use PackageFormat.Zip.");
            }

            var ledgerPayload = options.Ledger;
            if (ledgerPayload is not null)
                await ValidateLedgerPayloadAsync(ledgerPayload, ct);

            // Ensure output directory exists
            Directory.CreateDirectory(options.OutputDirectory);

            // Scan for source files
            ReportProgress(result.JobId, PackageStage.Scanning, 0, 0, 0, 0);
            var sourceFiles = await ScanSourceFilesAsync(options, ct);

            if (sourceFiles.Count == 0 && ledgerPayload is null)
            {
                return PackageResult.CreateFailure("No data files found matching the specified criteria");
            }

            _log.Information("Found {FileCount} files to package", sourceFiles.Count);

            // Build manifest
            ReportProgress(result.JobId, PackageStage.GeneratingManifest, 0, sourceFiles.Count, 0, 0);
            var manifest = await BuildManifestAsync(sourceFiles, options, ct);
            // Snapshot once; concurrent subsequent postings cannot change the packaged generation.
            var ledgerContent = ledgerPayload?.Json;
            if (ledgerContent is not null)
            {
                manifest.LedgerSnapshotPath = "metadata/ledger.json";
                manifest.LedgerSnapshotSha256 = Sha256Digest.ComputeUtf8(ledgerContent);
                manifest.LedgerBalanceChecksumSha256 = ledgerPayload!.BalanceChecksumSha256;
            }

            // Determine output file name
            var packageFileName = GetPackageFileName(options);
            var packagePath = Path.Combine(options.OutputDirectory, packageFileName);

            // Create the package
            ReportProgress(result.JobId, PackageStage.Writing, 0, sourceFiles.Count, 0, manifest.UncompressedSizeBytes);

            await CreatePackageFileAsync(packagePath, sourceFiles, manifest, options, ledgerContent, ct);

            // Compute package checksum
            ReportProgress(result.JobId, PackageStage.ComputingChecksums, sourceFiles.Count, sourceFiles.Count, 0, 0);
            var packageChecksum = await ComputeFileChecksumAsync(packagePath, ct);
            var packageInfo = new FileInfo(packagePath);

            // Hash and size describe the final file on disk, so they are recorded on the
            // returned manifest/result only. A zip cannot embed its own checksum: rewriting the
            // manifest entry afterwards would change the bytes the checksum was computed over.
            manifest.PackageChecksum = packageChecksum;
            manifest.PackageSizeBytes = packageInfo.Length;

            // Build result
            result = PackageResult.CreateSuccess(packagePath, manifest);
            result.FilesIncluded = sourceFiles.Count;
            result.TotalEvents = manifest.TotalEvents;
            result.Symbols = manifest.Symbols;
            result.EventTypes = manifest.EventTypes;
            result.DateRange = manifest.DateRange;
            result.PackageSizeBytes = packageInfo.Length;
            result.UncompressedSizeBytes = manifest.UncompressedSizeBytes;
            result.PackageChecksum = packageChecksum;
            result.Warnings = warnings.ToArray();

            ReportProgress(result.JobId, PackageStage.Complete, sourceFiles.Count, sourceFiles.Count,
                manifest.PackageSizeBytes, manifest.UncompressedSizeBytes);

            _log.Information(
                "Package created successfully: {PackagePath} ({SizeBytes:N0} bytes, {CompressionRatio:F2}x compression)",
                packagePath, packageInfo.Length, result.CompressionRatio);

            return result;
        }
        catch (OperationCanceledException)
        {
            _log.Warning("Package creation cancelled");
            return PackageResult.CreateFailure("Operation cancelled");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Package creation failed");
            ReportProgress(result.JobId, PackageStage.Failed, 0, 0, 0, 0);
            return PackageResult.CreateFailure(ex.Message);
        }
    }

    /// <summary>
    /// Import/extract a portable data package.
    /// </summary>
    public async Task<ImportResult> ImportPackageAsync(
        string packagePath,
        string destinationDirectory,
        bool validateChecksums = true,
        bool mergeWithExisting = false,
        CancellationToken ct = default)
    {
        var result = new ImportResult
        {
            StartedAt = DateTime.UtcNow,
            SourcePath = packagePath,
            DestinationPath = destinationDirectory
        };

        var warnings = new List<string>();
        var validationErrors = new List<ValidationError>();

        try
        {
            _log.Information("Starting package import: {PackagePath}", packagePath);
            ReportProgress(result.JobId, PackageStage.Initializing, 0, 0, 0, 0);

            if (!File.Exists(packagePath))
            {
                return ImportResult.CreateFailure(packagePath, $"Package file not found: {packagePath}");
            }

            // Determine package format
            var format = DetectPackageFormat(packagePath);
            if (format != PackageFormat.Zip)
            {
                // Non-Zip packages were never correctly written (see CreatePackageAsync); the old
                // import path silently extracted zero files and still reported success.
                return ImportResult.CreateFailure(
                    packagePath,
                    $"Package format '{format}' is not supported for import; only Zip packages can be imported.");
            }

            // Extract and read manifest first
            ReportProgress(result.JobId, PackageStage.Scanning, 0, 0, 0, 0);
            var manifest = await ReadManifestFromPackageAsync(packagePath, format, ct);

            if (manifest == null)
            {
                return ImportResult.CreateFailure(packagePath, "Package does not contain a valid manifest");
            }

            result.PackageId = manifest.PackageId;
            result.Manifest = manifest;

            // A package written under a format this build does not understand is refused before
            // its ledger or data entries are read, so no historical value is reinterpreted under
            // semantics it was not written with.
            var compatibility = PackageFormatCompatibility.Assess(manifest);
            if (!compatibility.IsSupported)
            {
                var refused = ImportResult.CreateFailure(packagePath, compatibility.Reason!);
                refused.PackageId = manifest.PackageId;
                refused.Manifest = manifest;
                refused.ValidationErrors =
                [
                    new ValidationError
                    {
                        FilePath = ManifestFileName,
                        ErrorType = "UnsupportedPackageVersion",
                        ExpectedValue = $"format {PackageFormatCompatibility.SupportedFormatMajorVersion}.x, reader {PackageFormatCompatibility.ReaderVersion}",
                        ActualValue = $"format {manifest.PackageVersion ?? "(none)"}, requires {manifest.MinRequiredVersion ?? "(none)"}",
                        Message = compatibility.Reason!
                    }
                ];
                return refused;
            }

            // Accounting evidence must validate before any archive entry reaches its destination,
            // even when the caller elects to skip market-data file checksum checks.
            await ValidatePortableLedgerAsync(packagePath, manifest, ct);

            // A package missing a file its manifest declares is incomplete. Import used to extract
            // what was there and report success, so a truncated package passed silently
            // (data-pipeline-013). Refuse it before anything reaches the destination.
            var missingFiles = await VerifyFilesInPackageAsync(packagePath, manifest, format, ct);
            if (missingFiles.Count > 0)
            {
                var failure = ImportResult.CreateFailure(
                    packagePath,
                    $"Package is incomplete: {missingFiles.Count} file(s) declared in the manifest are missing.");
                failure.PackageId = manifest.PackageId;
                failure.Manifest = manifest;
                failure.ValidationErrors = missingFiles
                    .Select(path => new ValidationError
                    {
                        FilePath = path,
                        ErrorType = "MissingFile",
                        Message = "File is declared in the manifest but absent from the package"
                    })
                    .ToArray();
                return failure;
            }

            if (validateChecksums)
            {
                var unverified = manifest.Files.Count(file => string.IsNullOrEmpty(file.ChecksumSha256));
                if (unverified > 0)
                {
                    warnings.Add($"{unverified} manifest file(s) declare no checksum and were imported unverified");
                }
            }

            // Create destination directory
            Directory.CreateDirectory(destinationDirectory);

            // Extract files
            ReportProgress(result.JobId, PackageStage.Processing, 0, manifest.TotalFiles, 0, manifest.UncompressedSizeBytes);

            var extractionResult = await ExtractPackageAsync(
                packagePath, destinationDirectory, manifest, format, validateChecksums, mergeWithExisting, ct);

            result.FilesExtracted = extractionResult.FilesExtracted;
            result.BytesExtracted = extractionResult.BytesExtracted;
            result.FilesValidated = extractionResult.FilesValidated;
            result.ValidationFailures = extractionResult.ValidationFailures;
            validationErrors.AddRange(extractionResult.ValidationErrors);

            if (extractionResult.ValidationFailures > 0 && validateChecksums)
            {
                warnings.Add($"{extractionResult.ValidationFailures} files failed checksum validation");
            }

            result.Symbols = manifest.Symbols;
            result.EventTypes = manifest.EventTypes;
            result.DateRange = manifest.DateRange;
            result.Warnings = warnings.ToArray();
            result.ValidationErrors = validationErrors.ToArray();
            result.Success = extractionResult.ValidationFailures == 0 || !validateChecksums;
            result.CompletedAt = DateTime.UtcNow;

            if (!result.Success)
            {
                result.Error = "Some files failed checksum validation";
            }

            ReportProgress(result.JobId, PackageStage.Complete,
                result.FilesExtracted, manifest.TotalFiles, result.BytesExtracted, manifest.UncompressedSizeBytes);

            _log.Information(
                "Package imported: {FilesExtracted} files, {BytesExtracted:N0} bytes, {ValidationFailures} validation failures",
                result.FilesExtracted, result.BytesExtracted, result.ValidationFailures);

            return result;
        }
        catch (OperationCanceledException)
        {
            _log.Warning("Package import cancelled");
            return ImportResult.CreateFailure(packagePath, "Operation cancelled");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Package import failed");
            ReportProgress(result.JobId, PackageStage.Failed, 0, 0, 0, 0);
            return ImportResult.CreateFailure(packagePath, ex.Message);
        }
    }

    /// <summary>
    /// Validate a package without extracting.
    /// </summary>
    public async Task<PackageValidationResult> ValidatePackageAsync(
        string packagePath,
        CancellationToken ct = default)
    {
        try
        {
            _log.Information("Validating package: {PackagePath}", packagePath);

            if (!File.Exists(packagePath))
            {
                return new PackageValidationResult
                {
                    IsValid = false,
                    Error = $"Package file not found: {packagePath}"
                };
            }

            var format = DetectPackageFormat(packagePath);
            if (format != PackageFormat.Zip)
            {
                // Legacy pseudo-TarGz artifacts must not validate clean: the old verification
                // only implemented Zip and reported every other format as having no missing files.
                return new PackageValidationResult
                {
                    IsValid = false,
                    Error = $"Package format '{format}' is not supported; only Zip packages can be validated."
                };
            }

            var manifest = await ReadManifestFromPackageAsync(packagePath, format, ct);

            if (manifest == null)
            {
                return new PackageValidationResult
                {
                    IsValid = false,
                    Error = "Package does not contain a valid manifest"
                };
            }

            var issues = new List<string>();
            var warnings = new List<string>();

            // Validate manifest version
            if (string.IsNullOrEmpty(manifest.PackageVersion))
            {
                issues.Add("Missing package version in manifest");
            }

            var compatibility = PackageFormatCompatibility.Assess(manifest);
            if (!compatibility.IsSupported)
            {
                // Reading further would interpret the content under semantics this build may not
                // share; report the incompatibility alone instead of guessing at the rest.
                if (compatibility.Status != PackageCompatibilityStatus.MalformedVersion ||
                    !string.IsNullOrEmpty(manifest.PackageVersion))
                {
                    issues.Add(compatibility.Reason!);
                }

                return new PackageValidationResult
                {
                    IsValid = false,
                    Manifest = manifest,
                    Compatibility = compatibility.Status,
                    Issues = issues.ToArray(),
                    MissingFiles = Array.Empty<string>()
                };
            }

            // Validate required fields
            if (string.IsNullOrEmpty(manifest.PackageId))
            {
                issues.Add("Missing package ID in manifest");
            }

            if ((manifest.Files == null || manifest.Files.Length == 0) && manifest.LedgerSnapshotPath is null)
            {
                issues.Add("No files listed in manifest");
            }

            // Verify every declared file's bytes, not only that an entry with its name exists.
            var content = await VerifyDeclaredContentAsync(packagePath, manifest, ct);
            await ValidatePortableLedgerAsync(packagePath, manifest, ct);
            if (content.MissingFiles.Count > 0)
            {
                issues.Add($"{content.MissingFiles.Count} files listed in manifest are missing from package");
            }

            var corrupt = content.Errors.Count(e => e.ErrorType is "ChecksumMismatch" or "SizeMismatch");
            if (corrupt > 0)
            {
                issues.Add($"{corrupt} file(s) do not match the size or checksum recorded in the manifest");
            }

            var malformed = content.Errors.Count(e => e.ErrorType == "MalformedChecksum");
            if (malformed > 0)
            {
                issues.Add($"{malformed} file(s) declare a checksum that is not a SHA-256 digest");
            }

            if (content.UndeclaredEntries.Count > 0)
            {
                issues.Add($"{content.UndeclaredEntries.Count} entr(ies) are not declared in the manifest; import would refuse the package");
            }

            if (content.UnsafeEntries.Count > 0)
            {
                issues.Add($"{content.UnsafeEntries.Count} entr(ies) use absolute or escaping paths; import would refuse the package");
            }

            if (content.DuplicateEntries.Count > 0)
            {
                issues.Add($"{content.DuplicateEntries.Count} entr(ies) appear more than once in the archive");
            }

            if (content.UnverifiedFiles.Count > 0)
            {
                warnings.Add(
                    $"{content.UnverifiedFiles.Count} file(s) declare no checksum; their presence was confirmed but their content could not be verified");
            }

            return new PackageValidationResult
            {
                IsValid = issues.Count == 0,
                Manifest = manifest,
                Compatibility = compatibility.Status,
                Issues = issues.ToArray(),
                Warnings = warnings.ToArray(),
                MissingFiles = content.MissingFiles.ToArray(),
                VerifiedFiles = content.VerifiedFiles.ToArray(),
                UnverifiedFiles = content.UnverifiedFiles.ToArray(),
                UndeclaredEntries = content.UndeclaredEntries.Concat(content.UnsafeEntries).Concat(content.DuplicateEntries).ToArray(),
                ContentErrors = content.Errors.ToArray()
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A cancelled validation has not found the package invalid.
            throw;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Package validation failed");
            return new PackageValidationResult
            {
                IsValid = false,
                Error = ex.Message
            };
        }
    }

    /// <summary>
    /// List contents of a package without extracting.
    /// </summary>
    public async Task<PackageContents> ListPackageContentsAsync(
        string packagePath,
        CancellationToken ct = default)
    {
        var format = DetectPackageFormat(packagePath);
        var manifest = await ReadManifestFromPackageAsync(packagePath, format, ct);

        if (manifest == null)
        {
            throw new InvalidOperationException("Package does not contain a valid manifest");
        }

        return new PackageContents
        {
            PackageId = manifest.PackageId,
            Name = manifest.Name,
            Description = manifest.Description,
            CreatedAt = manifest.CreatedAt,
            TotalFiles = manifest.TotalFiles,
            TotalEvents = manifest.TotalEvents,
            // The embedded manifest cannot record the size of the file that contains it.
            PackageSizeBytes = new FileInfo(packagePath).Length,
            UncompressedSizeBytes = manifest.UncompressedSizeBytes,
            Symbols = manifest.Symbols,
            EventTypes = manifest.EventTypes,
            DateRange = manifest.DateRange,
            Files = manifest.Files,
            Quality = manifest.Quality
        };
    }

    private void ReportProgress(string jobId, PackageStage stage, int filesProcessed, int totalFiles,
        long bytesProcessed, long totalBytes)
    {
        ProgressChanged?.Invoke(this, new PackageProgress
        {
            JobId = jobId,
            Stage = stage,
            FilesProcessed = filesProcessed,
            TotalFiles = totalFiles,
            BytesProcessed = bytesProcessed,
            TotalBytes = totalBytes
        });
    }

    private sealed class SourceFileInfo
    {
        public string FullPath { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string? Symbol { get; set; }
        public string? EventType { get; set; }
        public DateTime? Date { get; set; }
        public string? Source { get; set; }
        public string? Format { get; set; }
        public bool IsCompressed { get; set; }
        public string? CompressionType { get; set; }
        public long SizeBytes { get; set; }
    }

    private sealed class ExtractionResult
    {
        public int FilesExtracted { get; set; }
        public long BytesExtracted { get; set; }
        public int FilesValidated { get; set; }
        public int ValidationFailures { get; set; }
        public List<ValidationError> ValidationErrors { get; set; } = new();
    }
}

/// <summary>
/// Result of package validation.
/// </summary>
public sealed class PackageValidationResult
{
    public bool IsValid { get; set; }
    public PackageManifest? Manifest { get; set; }
    public string[]? Issues { get; set; }
    public string[]? MissingFiles { get; set; }
    public string? Error { get; set; }

    /// <summary>
    /// Whether this build can interpret the package's format. Content is not inspected when the
    /// format is unsupported. <see langword="null"/> when no manifest could be read.
    /// </summary>
    public PackageCompatibilityStatus? Compatibility { get; set; }

    /// <summary>Conditions that do not make the package invalid but limit what was verified.</summary>
    public string[] Warnings { get; set; } = Array.Empty<string>();

    /// <summary>Declared data files whose bytes matched the manifest's size and SHA-256 digest.</summary>
    public string[] VerifiedFiles { get; set; } = Array.Empty<string>();

    /// <summary>Declared data files that are present but have no manifest digest to verify against.</summary>
    public string[] UnverifiedFiles { get; set; } = Array.Empty<string>();

    /// <summary>Archive entries import would refuse: undeclared, path-escaping or repeated.</summary>
    public string[] UndeclaredEntries { get; set; } = Array.Empty<string>();

    /// <summary>Per-file size, checksum and malformed-digest failures.</summary>
    public ValidationError[] ContentErrors { get; set; } = Array.Empty<ValidationError>();

    /// <summary>
    /// <see langword="true"/> only when the package is valid and every declared data file was
    /// verified against a manifest digest. A valid package with unverified files is intact as far
    /// as can be checked, but its content is not attested.
    /// </summary>
    public bool ContentVerified => IsValid && UnverifiedFiles.Length == 0;
}

/// <summary>
/// Summary of package contents.
/// </summary>
public sealed class PackageContents
{
    public string PackageId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public DateTime CreatedAt { get; set; }
    public int TotalFiles { get; set; }
    public long TotalEvents { get; set; }
    public long PackageSizeBytes { get; set; }
    public long UncompressedSizeBytes { get; set; }
    public string[] Symbols { get; set; } = Array.Empty<string>();
    public string[] EventTypes { get; set; } = Array.Empty<string>();
    public PackageDateRange? DateRange { get; set; }
    public PackageFileEntry[] Files { get; set; } = Array.Empty<PackageFileEntry>();
    public PackageQualityMetrics? Quality { get; set; }
}
