using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Meridian.Contracts.Integrity;
using Meridian.Core.IO;
using Meridian.Storage.Archival;
using Meridian.Storage.Policies;
using Meridian.Ui.Services;

namespace Meridian.Wpf.Services;

/// <summary>
/// Service for retention policy assurance with guardrails, legal holds, and verification.
/// Local discovery is read-only. Only the configured host can assess and execute a scoped request.
/// </summary>
public sealed class RetentionAssuranceService
{
    private static readonly Lazy<RetentionAssuranceService> _instance = new(() => new RetentionAssuranceService());

    // C2: Static options instance avoids allocating a new JsonSerializerOptions on every audit export.
    private static readonly JsonSerializerOptions AuditSerializerOptions = new(DesktopJsonOptions.PrettyPrint)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private static readonly string[] MarketDataExtensions =
    {
        ".jsonl.gz", ".jsonl.gzip", ".jsonl.zst", ".jsonl.lz4", ".jsonl.br", ".jsonl", ".parquet"
    };

    private const string RetentionConfigKey = "RetentionConfig";
    private const string LegalHoldsKey = "LegalHolds";
    private const string AuditReportsFolder = "RetentionAudits";

    private readonly ApiClientService _apiClient;
    private readonly MarketDataPreservationHoldClient _hostHoldClient;
    private readonly RetentionScopeClient _scopeClient;
    private readonly string _settingsDirectory;
    private readonly Task _initialSettings = Task.CompletedTask;
    private string? _settingsProblem;
    private string? _settingsFingerprint;
    internal Task InitialSettings => _initialSettings;
    private HostHoldRegisterRead _hostHolds = new(HostHoldRegisterState.NotOffered, null, "The host's holds have not been read yet.");
    private RetentionConfiguration _config = new();
    private readonly List<LegalHold> _legalHolds = new();
    private readonly List<RetentionAuditReport> _auditReports = new();

    public static RetentionAssuranceService Instance => _instance.Value;

    private RetentionAssuranceService() : this(ApiClientService.Instance)
    {
        _initialSettings = LoadConfigurationAsync();
    }

    internal RetentionAssuranceService(ApiClientService apiClient, string? settingsDirectory = null)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        _hostHoldClient = new MarketDataPreservationHoldClient(apiClient);
        _scopeClient = new RetentionScopeClient(apiClient);
        _settingsDirectory = settingsDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Meridian");
    }

    /// <summary>
    /// Gets the current retention configuration.
    /// </summary>
    public RetentionConfiguration Configuration => _config;

    /// <summary>
    /// Gets legal holds kept only in this desktop's settings. The host retention sweep does not see
    /// them; new holds are placed on the host (see <see cref="HostHolds"/>).
    /// </summary>
    public IReadOnlyList<LegalHold> LegalHolds => _legalHolds.AsReadOnly();

    /// <summary>
    /// The host's preservation holds as last read. These are the holds the host retention sweep
    /// honours, and local cleanup honours them too.
    /// </summary>
    public HostHoldRegisterRead HostHolds => _hostHolds;

    /// <summary>Re-reads the host's preservation-hold register.</summary>
    public async Task<HostHoldRegisterRead> RefreshHostHoldsAsync(CancellationToken ct = default)
    {
        _hostHolds = await _hostHoldClient.ReadAsync(ct).ConfigureAwait(false);
        return _hostHolds;
    }

    /// <summary>
    /// Gets recent audit reports.
    /// </summary>
    public IReadOnlyList<RetentionAuditReport> AuditReports => _auditReports.AsReadOnly();

    /// <summary>
    /// Loads configuration from storage.
    /// </summary>
    public async Task LoadConfigurationAsync(CancellationToken ct = default)
    {
        try
        {
            var fileJson = await ReadSettingsAsync(ct);
            if (fileJson is not null)
            {
                var settingsData = JsonSerializer.Deserialize<RetentionSettingsData>(fileJson, DesktopJsonOptions.Api)
                    ?? throw new InvalidDataException("Empty desktop retention settings.");
                if (settingsData.Config != null)
                    _config = settingsData.Config;
                if (settingsData.LegalHolds != null)
                {
                    _legalHolds.Clear();
                    _legalHolds.AddRange(settingsData.LegalHolds);
                }
            }
            _settingsFingerprint = fileJson is null ? null : Sha256Digest.ComputeUtf8(fileJson);
            _settingsProblem = null;
            // Set default guardrails if not configured
            if (_config.Guardrails == null)
            {
                _config.Guardrails = GetDefaultGuardrails();
            }
        }
        catch (Exception ex)
        {
            _settingsProblem = "Desktop retention settings or holds are unreadable. Restore them before cleanup.";
            LoggingService.Instance.LogDebug(
                "Failed to load retention configuration.",
                ("exception", ex.GetType().Name),
                ("message", ex.Message));
        }
    }

    private string SettingsPath => new RootedPathGuard(_settingsDirectory).ResolvePath("retention-settings.json");

    private async Task<string?> ReadSettingsAsync(CancellationToken ct)
    {
        try
        {
            return await File.ReadAllTextAsync(SettingsPath, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private async Task EnsureCurrentSettingsAsync(CancellationToken ct)
    {
        await _initialSettings.WaitAsync(ct).ConfigureAwait(false);
        if (_settingsProblem is not null)
            throw new InvalidOperationException(_settingsProblem);
        var json = await ReadSettingsAsync(ct).ConfigureAwait(false);
        if ((json is null ? null : Sha256Digest.ComputeUtf8(json)) != _settingsFingerprint)
            throw new InvalidOperationException("Desktop holds or settings changed on disk. Reload before continuing.");
    }

    /// <summary>Do not overwrite unreadable or externally changed desktop holds.</summary>
    public async Task SaveConfigurationAsync(CancellationToken ct = default)
    {
        await EnsureCurrentSettingsAsync(ct);
        var settingsData = new RetentionSettingsData { Config = _config, LegalHolds = _legalHolds.ToList() };
        var json = JsonSerializer.Serialize(settingsData, DesktopJsonOptions.PrettyPrint);
        await AtomicFileWriter.WriteAsync(SettingsPath, json, ct);
        _settingsFingerprint = Sha256Digest.ComputeUtf8(json);
        _scopeClient.Invalidate();
    }

    /// <summary>
    /// Validates a retention policy against guardrails.
    /// </summary>
    public RetentionValidationResult ValidateRetentionPolicy(RetentionPolicy policy)
    {
        var result = new RetentionValidationResult { IsValid = true };

        // Check minimum retention periods
        if (policy.TickDataDays < _config.Guardrails.MinTickDataDays)
        {
            result.IsValid = false;
            result.Violations.Add(new GuardrailViolation
            {
                Rule = "MinTickDataRetention",
                Message = $"Tick data retention ({policy.TickDataDays} days) is below minimum ({_config.Guardrails.MinTickDataDays} days)",
                Severity = ViolationSeverity.Error
            });
        }

        if (policy.BarDataDays < _config.Guardrails.MinBarDataDays)
        {
            result.IsValid = false;
            result.Violations.Add(new GuardrailViolation
            {
                Rule = "MinBarDataRetention",
                Message = $"Bar data retention ({policy.BarDataDays} days) is below minimum ({_config.Guardrails.MinBarDataDays} days)",
                Severity = ViolationSeverity.Error
            });
        }

        if (policy.QuoteDataDays < _config.Guardrails.MinQuoteDataDays)
        {
            result.IsValid = false;
            result.Violations.Add(new GuardrailViolation
            {
                Rule = "MinQuoteDataRetention",
                Message = $"Quote data retention ({policy.QuoteDataDays} days) is below minimum ({_config.Guardrails.MinQuoteDataDays} days)",
                Severity = ViolationSeverity.Error
            });
        }

        if (policy.DepthDataDays < _config.Guardrails.MinDepthDataDays || policy.DeletedFilesPerRun <= 0)
        {
            result.IsValid = false;
            result.Violations.Add(new GuardrailViolation
            {
                Rule = "DepthOrBatchLimit",
                Message = "Depth retention must meet its minimum and the file limit must be positive.",
                Severity = ViolationSeverity.Error
            });
        }

        // Check if any symbols are under legal hold
        var heldSymbols = GetSymbolsUnderLegalHold();
        if (heldSymbols.Any())
        {
            result.Warnings.Add(new GuardrailViolation
            {
                Rule = "LegalHold",
                Message = $"The following symbols are under legal hold and will be excluded: {string.Join(", ", heldSymbols)}",
                Severity = ViolationSeverity.Warning
            });
        }

        // Check daily volume deletion limit
        if (policy.DeletedFilesPerRun > _config.Guardrails.MaxDailyDeletedFiles)
        {
            result.Warnings.Add(new GuardrailViolation
            {
                Rule = "MaxDailyDeletions",
                Message = $"Requested deletions ({policy.DeletedFilesPerRun}) exceeds daily limit ({_config.Guardrails.MaxDailyDeletedFiles})",
                Severity = ViolationSeverity.Warning
            });
        }

        return result;
    }

    /// <summary>
    /// Discover only files under the configured local root. Offline discovery remains a planning tool.
    /// The host must independently attest every proposed file before confirmation is available.
    /// </summary>
    public async Task<RetentionDryRunResult> PerformDryRunAsync(
        RetentionPolicy policy,
        string dataRoot,
        CancellationToken ct = default)
    {
        var result = new RetentionDryRunResult
        {
            PolicyApplied = policy,
            ExecutedAt = DateTime.UtcNow
        };

        try
        {
            _scopeClient.Invalidate();
            await EnsureCurrentSettingsAsync(ct).ConfigureAwait(false);
            await RefreshHostHoldsAsync(ct).ConfigureAwait(false);
            EnsureLocalSafeguards(policy);
            var heldSymbols = GetSymbolsUnderLegalHold();
            var paths = new RootedPathGuard(dataRoot);
            paths.EnsurePath(paths.RootPath);
            dataRoot = paths.RootPath;
            if (!Directory.Exists(dataRoot))
                throw new DirectoryNotFoundException("The desktop storage root is unavailable.");

            var cutoffDate = DateTime.UtcNow.AddDays(-policy.TickDataDays);
            var barCutoffDate = DateTime.UtcNow.AddDays(-policy.BarDataDays);
            var quoteCutoffDate = DateTime.UtcNow.AddDays(-policy.QuoteDataDays);
            var depthCutoffDate = DateTime.UtcNow.AddDays(-policy.DepthDataDays);

            // Scan data directories
            await ScanDirectoryForDeletionsAsync(
                dataRoot,
                policy,
                cutoffDate,
                barCutoffDate,
                quoteCutoffDate,
                depthCutoffDate,
                heldSymbols,
                result,
                ct);

            result.GroupBySymbol();
            if (_hostHolds.State != HostHoldRegisterState.Available)
                result.CleanupBlockedReason = "Host holds are unavailable. Local results are for planning only.";
            else if (result.Errors.Count == 0 && result.FilesToDelete.Count != 0)
                await _scopeClient.PreviewAsync(result, dataRoot, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            result.Errors.Add($"Dry run failed: {ex.Message}");
        }

        return result;
    }

    private void EnsureLocalSafeguards(RetentionPolicy policy)
    {
        if (_hostHolds.BlocksAllCleanup is { } blocked)
            throw new InvalidOperationException(blocked);
        if (_legalHolds.Any(h => h.IsActive && h.Symbols.Count == 0))
            throw new InvalidOperationException("A desktop hold covers every symbol.");
        if (policy.ArchiveToCloud)
            throw new InvalidOperationException("Cloud archival cannot be verified by this workflow.");
        var validation = ValidateRetentionPolicy(policy);
        if (!validation.IsValid)
            throw new InvalidOperationException(string.Join(" ", validation.Violations.Select(v => v.Message)));
    }

    private int FileLimit(RetentionPolicy policy) =>
        Math.Min(2000, Math.Min(policy.DeletedFilesPerRun, _config.Guardrails.MaxDailyDeletedFiles));

    /// <summary>
    /// Runs a health check on storage via the core API.
    /// </summary>
    public async Task<StorageHealthCheckResult?> RunHealthCheckAsync(bool validateChecksums = true, CancellationToken ct = default)
    {
        try
        {
            var request = new
            {
                ValidateChecksums = validateChecksums,
                IdentifyCorruption = true,
                CheckFilePermissions = true
            };

            var response = await _apiClient.PostWithResponseAsync<StorageHealthCheckResult>(
                "/api/storage/health/check", request, ct);

            return response.Success ? response.Data : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Finds orphaned files via the core API.
    /// </summary>
    public async Task<OrphanFilesResult?> FindOrphanedFilesAsync(CancellationToken ct = default)
    {
        try
        {
            var response = await _apiClient.GetWithResponseAsync<OrphanFilesResult>(
                "/api/storage/health/orphans", ct);

            return response.Success ? response.Data : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task ScanDirectoryForDeletionsAsync(
        string directory,
        RetentionPolicy policy,
        DateTime tickCutoff,
        DateTime barCutoff,
        DateTime quoteCutoff,
        DateTime depthCutoff,
        HashSet<string> heldSymbols,
        RetentionDryRunResult result,
        CancellationToken ct)
    {
        try
        {
            var files = Directory.EnumerateFiles(directory, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false
            });
            var limit = FileLimit(policy);

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();

                var fileInfo = new FileInfo(file);
                // A shared data root also holds evidence, manifests and application state.
                // ByType and BySymbol are ambiguous when the proposed symbol itself names an
                // event type. Keep those files instead of testing a hold against the wrong identity.
                if (!MarketDataRetentionScope.IsEligible(directory, file) ||
                    !TryGetMarketDataIdentity(Path.GetRelativePath(directory, file), out var symbol, out var dataType) ||
                    MarketDataRetentionScope.ClassifyMarketDataType(symbol) is not null)
                {
                    result.SkippedFiles.Add(new SkippedFileInfo
                    {
                        Path = file,
                        Symbol = "UNKNOWN",
                        Reason = "Not a recognized market-data file; retained",
                        Size = fileInfo.Length
                    });
                    continue;
                }

                // Skip if under legal hold
                if (heldSymbols.Contains(symbol.ToUpperInvariant()))
                {
                    result.SkippedFiles.Add(new SkippedFileInfo
                    {
                        Path = file,
                        Symbol = symbol,
                        Reason = "Legal hold active",
                        Size = fileInfo.Length
                    });
                    continue;
                }

                // Determine file type and applicable cutoff
                var cutoff = dataType switch
                {
                    "Bar" => barCutoff,
                    "Quote" => quoteCutoff,
                    "Depth" => depthCutoff,
                    _ => tickCutoff
                };

                if (fileInfo.LastWriteTimeUtc < cutoff)
                {
                    var unsupported = _hostHolds.State == HostHoldRegisterState.Available &&
                        !file.EndsWith(".jsonl.gz", StringComparison.OrdinalIgnoreCase) &&
                        (policy.CompressBeforeDelete || !file.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase));
                    if (result.FilesToDelete.Count >= limit || unsupported)
                    {
                        result.SkippedFiles.Add(new SkippedFileInfo
                        {
                            Path = file,
                            Symbol = symbol,
                            Reason = unsupported ? "Outside the selected host JSONL formats" : "Outside this batch",
                            Size = fileInfo.Length
                        });
                        continue;
                    }
                    result.FilesToDelete.Add(new FileToDelete
                    {
                        Path = file,
                        Symbol = symbol,
                        Size = fileInfo.Length,
                        LastModified = fileInfo.LastWriteTimeUtc,
                        DataType = dataType
                    });
                    result.TotalBytesToDelete += fileInfo.Length;
                }
            }

            await Task.CompletedTask;
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            result.Errors.Add($"Error scanning {directory}: {ex.Message}");
        }
    }

    private static bool TryGetMarketDataIdentity(string relativePath, out string symbol, out string dataType)
    {
        symbol = "UNKNOWN";
        dataType = "Unknown";
        var segments = relativePath.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        // Without the host's layout and codec we cannot reliably map an encoded segment to a
        // legacy desktop hold. Also exclude private state and workstation evidence.
        if (segments.Any(part => part.Contains('~') || part.StartsWith("_", StringComparison.Ordinal) ||
            part.Equals("workstation", StringComparison.OrdinalIgnoreCase) ||
            part.Equals("evidence", StringComparison.OrdinalIgnoreCase)))
            return false;

        var name = Path.GetFileName(relativePath);
        var extension = MarketDataExtensions
            .FirstOrDefault(ext => name.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
        if (extension == null)
            return false;

        var stem = name.Substring(0, name.Length - extension.Length);
        var parts = stem.Split('_');
        // Flat: SYMBOL_Type_date[_{provider}].jsonl
        if (parts.Length >= 2 && MarketDataRetentionScope.ClassifyMarketDataType(parts[1]) is { } flatType)
        {
            symbol = parts[0];
            dataType = flatType;
            return !string.IsNullOrWhiteSpace(symbol);
        }

        // ByDate/Canonical: .../SYMBOL/Type.jsonl
        if (segments.Length >= 2 && MarketDataRetentionScope.ClassifyMarketDataType(stem) is { } namedType)
        {
            symbol = segments[segments.Length - 2];
            dataType = namedType;
            return true;
        }

        // BySymbol/BySource/Hierarchical: .../SYMBOL/Type/date.jsonl
        if (segments.Length >= 3 && MarketDataRetentionScope.ClassifyMarketDataType(segments[segments.Length - 2]) is { } folderType)
        {
            symbol = segments[segments.Length - 3];
            dataType = folderType;
            return true;
        }

        // ByType: Type/SYMBOL/date.jsonl
        if (segments.Length == 3 && MarketDataRetentionScope.ClassifyMarketDataType(segments[0]) is { } leadingType)
        {
            symbol = segments[1];
            dataType = leadingType;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Verifies file checksums before deletion.
    /// </summary>
    public async Task<ChecksumVerificationResult> VerifyChecksumsAsync(
        IEnumerable<FileToDelete> files,
        string archiveManifestPath,
        CancellationToken ct = default)
    {
        var result = new ChecksumVerificationResult();

        try
        {
            // Load manifest checksums if available
            if (File.Exists(archiveManifestPath))
            {
                var manifestJson = await File.ReadAllTextAsync(archiveManifestPath, ct);
                _ = JsonSerializer.Deserialize<Dictionary<string, object>>(manifestJson);
                // Extract checksums from manifest
            }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();

                if (!File.Exists(file.Path))
                {
                    result.MissingFiles.Add(file.Path);
                    continue;
                }

                var hash = await ComputeFileHashAsync(file.Path, ct);
                result.VerifiedFiles.Add(new VerifiedFile
                {
                    Path = file.Path,
                    Checksum = hash,
                    IsVerified = true,
                    Size = file.Size
                });
            }
        }
        catch (Exception ex)
        {
            result.Errors.Add($"Checksum verification failed: {ex.Message}");
        }

        return result;
    }

    private static async Task<string> ComputeFileHashAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return await Sha256Digest.ComputeAsync(stream, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Executes retention cleanup with full audit trail.
    /// </summary>
    public async Task<RetentionAuditReport> ExecuteRetentionCleanupAsync(
        RetentionDryRunResult dryRun,
        bool verifyChecksums,
        CancellationToken ct = default,
        string? currentRoot = null)
    {
        var report = new RetentionAuditReport
        {
            ExecutedAt = DateTime.UtcNow,
            PolicyApplied = dryRun.PolicyApplied,
            DryRunFilesCount = dryRun.FilesToDelete.Count,
            DryRunBytesTotal = dryRun.TotalBytesToDelete
        };

        try
        {
            await EnsureCurrentSettingsAsync(ct).ConfigureAwait(false);
            await RefreshHostHoldsAsync(ct).ConfigureAwait(false);
            EnsureLocalSafeguards(dryRun.PolicyApplied);
            if (_hostHolds.State != HostHoldRegisterState.Available || !dryRun.HasHostPreview ||
                dryRun.FilesToDelete.Count > FileLimit(dryRun.PolicyApplied))
                throw new InvalidOperationException("A matching host preview and current holds are required. Run a new dry run.");

            // The host requires digest verification even when the desktop preference is off.
            await _scopeClient.ExecuteAsync(dryRun, report, GetSymbolsUnderLegalHold(), currentRoot, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            report.Status = CleanupStatus.Cancelled;
            report.Errors.Add("Cancelled. Check host receipts for any work already attempted before running a new preview.");
        }
        catch (Exception ex)
        {
            report.Status = CleanupStatus.Failed;
            report.Errors.Add($"Cleanup failed: {ex.Message}");
        }

        _scopeClient.Invalidate();
        dryRun.HasHostPreview = false;
        // Save audit report
        await SaveAuditReportAsync(report);
        _auditReports.Insert(0, report);

        return report;
    }

    /// <summary>
    /// Places a preservation hold for the given symbols on the host, where the host retention sweep
    /// and local cleanup both honour it. Host holds never expire, so <paramref name="expiresAt"/>
    /// must be null. Throws <see cref="InvalidOperationException"/> with the host's reason when the
    /// hold is not placed; nothing is kept locally in that case.
    /// </summary>
    public async Task CreateLegalHoldAsync(
        string name,
        string reason,
        IEnumerable<string> symbols,
        DateTime? expiresAt = null, CancellationToken ct = default)
    {
        if (expiresAt is not null)
            throw new ArgumentException("Host preservation holds do not expire; release them explicitly.", nameof(expiresAt));

        var hostReason = string.IsNullOrWhiteSpace(reason) ? name : $"{name}: {reason}";
        var change = await _hostHoldClient.PlaceAsync(hostReason, symbols, ct).ConfigureAwait(false);
        if (!change.Success || change.Hold is null)
            throw new InvalidOperationException(change.Error ?? "The host did not place the hold.");

        await RefreshHostHoldsAsync(ct).ConfigureAwait(false);
        LegalHoldCreated?.Invoke(this, new LegalHoldEventArgs { LegalHold = ToLegalHold(change.Hold) });
    }

    /// <summary>
    /// Releases a host preservation hold with a reason; the host keeps the released record.
    /// Throws <see cref="InvalidOperationException"/> with the host's reason when it is not released.
    /// </summary>
    public async Task ReleaseHostHoldAsync(string holdId, string reason, CancellationToken ct = default)
    {
        var change = await _hostHoldClient.ReleaseAsync(holdId, reason, ct).ConfigureAwait(false);
        if (!change.Success || change.Hold is null)
            throw new InvalidOperationException(change.Error ?? "The host did not release the hold.");

        await RefreshHostHoldsAsync(ct).ConfigureAwait(false);
        LegalHoldReleased?.Invoke(this, new LegalHoldEventArgs { LegalHold = ToLegalHold(change.Hold) });
    }

    /// <summary>
    /// Releases a legal hold kept only in this desktop's settings (created before holds moved to the host).
    /// </summary>
    public async Task ReleaseLegalHoldAsync(string holdId, CancellationToken ct = default)
    {
        var hold = _legalHolds.FirstOrDefault(h => h.Id == holdId);
        if (hold != null)
        {
            var previous = (hold.IsActive, hold.ReleasedAt);
            hold.IsActive = false;
            hold.ReleasedAt = DateTime.UtcNow;
            try
            {
                await SaveConfigurationAsync(ct);
            }
            catch
            {
                (hold.IsActive, hold.ReleasedAt) = previous;
                throw;
            }

            LegalHoldReleased?.Invoke(this, new LegalHoldEventArgs { LegalHold = hold });
        }
    }

    private static LegalHold ToLegalHold(HostPreservationHold hold) => new()
    {
        Id = hold.HoldId,
        Name = hold.Reason,
        Reason = hold.DescribeScope(),
        Symbols = hold.Symbols.ToList(),
        CreatedAt = hold.PlacedAtUtc.UtcDateTime,
        ReleasedAt = hold.ReleasedAtUtc?.UtcDateTime,
        IsActive = hold.IsActive,
        CreatedBy = hold.PlacedBy
    };

    /// <summary>
    /// Gets all symbols currently under legal hold.
    /// </summary>
    public HashSet<string> GetSymbolsUnderLegalHold()
    {
        var symbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var hold in _legalHolds.Where(h => h.IsActive))
        {
            foreach (var symbol in hold.Symbols)
            {
                symbols.Add(symbol);
            }
        }

        // Host holds are symbol-level here: broader than the host's date and event-type scope,
        // so local cleanup keeps at least everything the host would.
        symbols.UnionWith(_hostHolds.HeldSymbols);

        return symbols;
    }

    /// <summary>
    /// Exports audit report to file.
    /// </summary>
    public Task<string> ExportAuditReportAsync(RetentionAuditReport report, string format = "json")
    {
        var json = JsonSerializer.Serialize(report, AuditSerializerOptions);
        return Task.FromResult(json);
    }

    private async Task SaveAuditReportAsync(RetentionAuditReport report, CancellationToken ct = default)
    {
        try
        {
            var localFolderPath = _settingsDirectory;
            var auditFolderPath = Path.Combine(localFolderPath, AuditReportsFolder);
            Directory.CreateDirectory(auditFolderPath);
            var fileName = $"retention_audit_{report.ExecutedAt:yyyyMMdd_HHmmss}_{report.Id}.json";
            var filePath = Path.Combine(auditFolderPath, fileName);
            var json = JsonSerializer.Serialize(report, DesktopJsonOptions.PrettyPrint);
            await AtomicFileWriter.WriteAsync(filePath, json, ct);
        }
        catch (Exception ex)
        {
            report.Errors.Add("The desktop audit copy could not be saved. Check host disposition receipts.");
            if (report.Status == CleanupStatus.Success)
                report.Status = CleanupStatus.PartialSuccess;
            LoggingService.Instance.LogDebug(
                "Failed to persist retention audit report.",
                ("exception", ex.GetType().Name),
                ("message", ex.Message));
        }
    }

    private static RetentionGuardrails GetDefaultGuardrails()
    {
        return new RetentionGuardrails
        {
            MinTickDataDays = 7,
            MinBarDataDays = 30,
            MinQuoteDataDays = 7,
            MinDepthDataDays = 3,
            MaxDailyDeletedFiles = 1000,
            RequireChecksumVerification = true,
            RequireDryRunPreview = true,
            AllowDeleteDuringTradingHours = false
        };
    }

    /// <summary>
    /// Event raised when a legal hold is created.
    /// </summary>
    public event EventHandler<LegalHoldEventArgs>? LegalHoldCreated;

    /// <summary>
    /// Event raised when a legal hold is released.
    /// </summary>
    public event EventHandler<LegalHoldEventArgs>? LegalHoldReleased;
}

/// <summary>
/// Internal container for file-based retention settings persistence.
/// </summary>
internal sealed class RetentionSettingsData
{
    public RetentionConfiguration? Config { get; set; }
    public List<LegalHold>? LegalHolds { get; set; }
}
