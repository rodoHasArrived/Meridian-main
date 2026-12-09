using Meridian.Contracts.Integrity;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging;

namespace Meridian.Storage.Maintenance;

/// <summary>
/// Dependency-aware retention enforcement: assess, retain intent, revalidate each file, delete,
/// retain outcome.
/// </summary>
public sealed partial class ScheduledArchiveMaintenanceService
{
    private readonly MarketDataDispositionAssessor? _dispositionAssessor;
    private readonly MarketDataDispositionReceiptLog? _dispositionReceipts;

    /// <summary>
    /// True when retention enforcement consults preservation holds and retained dependents before
    /// deleting, revalidates each file, and retains receipts. False means the age-only legacy sweep.
    /// </summary>
    public bool IsRetentionDispositionGuarded => _dispositionAssessor is not null;

    /// <summary>Per-file "Preserved" lines kept in an execution log; a per-decision summary follows.</summary>
    private const int MaxPreservedLogLines = 200;

    /// <summary>
    /// Creates the service with a disposition assessor, so retention enforcement preserves held and
    /// depended-on market data and retains a receipt for every disposal. Without one (the other
    /// constructor) retention keeps its age-only behaviour.
    /// </summary>
    public ScheduledArchiveMaintenanceService(
        ILogger<ScheduledArchiveMaintenanceService> logger,
        ArchiveMaintenanceScheduleManager scheduleManager,
        IFileMaintenanceService fileMaintenanceService,
        ITierMigrationService tierMigrationService,
        StorageOptions storageOptions,
        MarketDataDispositionAssessor? dispositionAssessor)
        : this(logger, scheduleManager, fileMaintenanceService, tierMigrationService, storageOptions)
    {
        _dispositionAssessor = dispositionAssessor;
        _dispositionReceipts = dispositionAssessor is null ? null : new MarketDataDispositionReceiptLog(storageOptions.RootPath);
    }

    private async Task<MaintenanceResult> RunGuardedRetentionEnforcementAsync(
        IReadOnlyList<FileInfo> expiredFiles,
        int retentionDays,
        MaintenanceTaskOptions options,
        MaintenanceExecution execution,
        CancellationToken ct)
    {
        var assessor = _dispositionAssessor!;
        var receipts = _dispositionReceipts!;
        var policy = ResolveRetentionPolicyBasis(options, retentionDays);
        if (!policy.IsHostAttested)
            execution.LogMessages.Add($"Retention period: {policy.Explanation}");

        var root = Path.GetFullPath(_storageOptions.RootPath);
        var candidates = expiredFiles
            .Where(file => !MarketDataDispositionAssessor.IsUnderSystemDirectory(root, file.FullName))
            .Where(file => !(options.SkipCriticalData && file.FullName.Contains("critical", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var basis = await assessor.CaptureBasisAsync(ct).ConfigureAwait(false);
        var assessed = candidates.Select(file => (File: file, Item: assessor.Assess(file, basis))).ToList();
        // Sizes are captured now: a deleted FileInfo can no longer report its length.
        var bytesScanned = assessed.Sum(static entry => entry.Item.SizeBytes);
        var preserved = assessed.Where(static entry => entry.Item.Decision != MarketDataDispositionDecision.Eligible).ToList();
        var eligible = assessed.Where(static entry => entry.Item.Decision == MarketDataDispositionDecision.Eligible).ToList();

        foreach (var (_, item) in preserved.Take(MaxPreservedLogLines))
        {
            var references = item.BlockingReferences.Count > 0 ? $" [{string.Join(", ", item.BlockingReferences)}]" : string.Empty;
            execution.LogMessages.Add($"Preserved {item.RelativePath}: {item.Decision}{references}. {item.Explanation}");
        }

        if (preserved.Count > 0)
        {
            var byDecision = preserved
                .GroupBy(static entry => entry.Item.Decision)
                .OrderBy(static group => group.Key)
                .Select(static group => $"{group.Key}={group.Count()}");
            execution.LogMessages.Add($"Preserved {preserved.Count} expired file(s): {string.Join(", ", byDecision)}" +
                (preserved.Count > MaxPreservedLogLines ? $" (first {MaxPreservedLogLines} listed)." : "."));
        }

        if (options.DryRun)
        {
            foreach (var (file, _) in eligible)
                execution.LogMessages.Add($"[DRY RUN] Would delete: {file.FullName}");

            var wouldRecover = eligible.Sum(static entry => entry.Item.SizeBytes);
            return new MaintenanceResult
            {
                Success = true,
                Summary = $"Retention enforcement (dry run): would delete {eligible.Count} files older than {retentionDays} days ({wouldRecover / 1024.0 / 1024.0:F2} MB); preserved {preserved.Count}",
                TotalFiles = candidates.Count,
                FilesProcessed = eligible.Count,
                FilesSkipped = preserved.Count,
                FilesFailed = 0,
                TotalBytesScanned = bytesScanned,
                BytesSaved = wouldRecover,
                IssuesFound = 0,
                IssuesResolved = 0
            };
        }

        if (eligible.Count == 0)
        {
            return new MaintenanceResult
            {
                Success = true,
                Summary = $"Retention enforcement: deleted 0 files older than {retentionDays} days; preserved {preserved.Count}",
                TotalFiles = candidates.Count,
                FilesSkipped = preserved.Count
            };
        }

        // Hash every file before anything is deleted, and retain that intent first: a disposal
        // without retained evidence of what was disposed of must not happen.
        var planned = new List<(FileInfo File, MarketDataDispositionItem Item, string Sha256)>(eligible.Count);
        var unhashable = new List<MarketDataDisposedFile>();
        foreach (var (file, item) in eligible)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                var sha = await Sha256Digest.ComputeAsync(stream, ct).ConfigureAwait(false);
                planned.Add((file, item, sha));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unhashable.Add(new MarketDataDisposedFile(item.RelativePath, item.SizeBytes, null, "Skipped", $"Content could not be hashed: {ex.Message}"));
            }
        }

        var receiptId = Guid.NewGuid().ToString("N");
        try
        {
            await receipts.AppendAsync(new MarketDataDispositionReceipt(
                MarketDataDispositionReceiptLog.SchemaVersion,
                receiptId,
                execution.ExecutionId,
                MarketDataDispositionReceiptLog.IntentPhase,
                DateTimeOffset.UtcNow,
                policy,
                basis.Fingerprint,
                basis.HoldRevision,
                basis.Coverage,
                preserved.Count,
                planned.Select(static entry => new MarketDataDisposedFile(entry.Item.RelativePath, entry.Item.SizeBytes, entry.Sha256, "Planned", null)).ToArray(),
                "Files listed here are about to be deleted; each is revalidated immediately before deletion."), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Retention enforcement deleted nothing: the disposition intent receipt could not be retained");
            execution.LogMessages.Add($"No files deleted: the disposition intent receipt could not be retained ({ex.Message}).");
            return new MaintenanceResult
            {
                Success = false,
                Summary = "Retention enforcement deleted nothing: the disposition intent receipt could not be retained",
                TotalFiles = candidates.Count,
                FilesSkipped = candidates.Count
            };
        }

        var outcomes = new List<MarketDataDisposedFile>(unhashable);
        var deleted = 0;
        var skipped = unhashable.Count;
        var failed = 0;
        long bytesRecovered = 0;
        var interrupted = false;
        try
        {
            foreach (var (file, item, sha) in planned)
            {
                ct.ThrowIfCancellationRequested();

                // Time-of-check/time-of-use: a hold or dependent may have appeared since the
                // assessment, or the file may have been rewritten. Re-read both before deleting.
                var current = await assessor.RevalidateAsync(file, ct).ConfigureAwait(false);
                if (current.Decision != MarketDataDispositionDecision.Eligible)
                {
                    skipped++;
                    outcomes.Add(new MarketDataDisposedFile(item.RelativePath, item.SizeBytes, sha, "Skipped", $"No longer eligible: {current.Decision}. {current.Explanation}"));
                    execution.LogMessages.Add($"Preserved {item.RelativePath}: became {current.Decision} after assessment.");
                    continue;
                }

                if (!string.Equals(current.FileFingerprint, item.FileFingerprint, StringComparison.Ordinal))
                {
                    skipped++;
                    outcomes.Add(new MarketDataDisposedFile(item.RelativePath, item.SizeBytes, sha, "Skipped", "The file changed after it was assessed."));
                    execution.LogMessages.Add($"Preserved {item.RelativePath}: changed after assessment.");
                    continue;
                }

                try
                {
                    file.Delete();
                    deleted++;
                    bytesRecovered += item.SizeBytes;
                    outcomes.Add(new MarketDataDisposedFile(item.RelativePath, item.SizeBytes, sha, "Deleted", null));
                    execution.LogMessages.Add($"Deleted expired: {file.FullName}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++;
                    outcomes.Add(new MarketDataDisposedFile(item.RelativePath, item.SizeBytes, sha, "Failed", ex.Message));
                    execution.LogMessages.Add($"Failed to delete {file.FullName}: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            interrupted = true;
            var attempted = outcomes.Select(static outcome => outcome.RelativePath).ToHashSet(StringComparer.Ordinal);
            outcomes.AddRange(planned
                .Where(entry => !attempted.Contains(entry.Item.RelativePath))
                .Select(static entry => new MarketDataDisposedFile(entry.Item.RelativePath, entry.Item.SizeBytes, entry.Sha256, "NotAttempted", "The run was cancelled before this file was reached.")));
            throw;
        }
        finally
        {
            try
            {
                await receipts.AppendAsync(new MarketDataDispositionReceipt(
                    MarketDataDispositionReceiptLog.SchemaVersion,
                    receiptId,
                    execution.ExecutionId,
                    MarketDataDispositionReceiptLog.OutcomePhase,
                    DateTimeOffset.UtcNow,
                    policy,
                    basis.Fingerprint,
                    basis.HoldRevision,
                    basis.Coverage,
                    preserved.Count,
                    outcomes,
                    interrupted
                        ? "The run was cancelled; files marked NotAttempted were left in place."
                        : "Deleted files cannot be recovered from Meridian; only an independent backup can restore them."), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(ex, "The disposition outcome receipt {ReceiptId} could not be retained; the intent receipt remains", receiptId);
                execution.LogMessages.Add($"The disposition outcome receipt could not be retained ({ex.Message}); the intent receipt remains.");
            }
        }

        return new MaintenanceResult
        {
            Success = failed == 0,
            Summary = $"Retention enforcement: deleted {deleted} files older than {retentionDays} days, recovered {bytesRecovered / 1024.0 / 1024.0:F2} MB; preserved {preserved.Count + skipped}",
            TotalFiles = candidates.Count,
            FilesProcessed = deleted,
            FilesSkipped = preserved.Count + skipped,
            FilesFailed = failed,
            TotalBytesScanned = bytesScanned,
            BytesSaved = bytesRecovered,
            IssuesFound = failed,
            IssuesResolved = 0
        };
    }

    private MarketDataRetentionPolicyBasis ResolveRetentionPolicyBasis(MaintenanceTaskOptions options, int retentionDays)
    {
        if (options.OverrideRetentionDays.HasValue)
        {
            return new MarketDataRetentionPolicyBasis(retentionDays, MarketDataRetentionPolicyAuthority.MaintenanceScheduleOverride,
                $"{retentionDays} days from the maintenance schedule's retention override.");
        }

        if (_storageOptions.RetentionDays.HasValue)
        {
            return new MarketDataRetentionPolicyBasis(retentionDays, MarketDataRetentionPolicyAuthority.HostConfiguration,
                $"{retentionDays} days from the host's configured storage retention.");
        }

        return new MarketDataRetentionPolicyBasis(retentionDays, MarketDataRetentionPolicyAuthority.ImplicitDefault,
            $"{retentionDays} days is the maintenance sweep's built-in fallback; no retention period is configured on the host.");
    }
}
