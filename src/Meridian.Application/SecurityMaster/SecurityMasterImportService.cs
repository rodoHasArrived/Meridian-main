using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

/// <summary>Optional create capability for writers that can report post-commit conflict outcomes.</summary>
public interface ISecurityMasterImportWriter
{
    Task<SecurityMasterCreateResult> CreateWithConflictsAsync(CreateSecurityRequest request, CancellationToken ct);
}

public sealed record SecurityMasterCreateResult(SecurityDetailDto Security, IReadOnlyList<Guid>? ConflictIds);

/// <summary>
/// Defines the import result for bulk Security Master imports.
/// </summary>
public sealed record SecurityMasterImportResult(
    int Imported,
    int Skipped,
    int Failed,
    int? ConflictsDetected,
    IReadOnlyList<string> Errors)
{
    /// <summary>A refusal of the entire input file, before any row can be processed.</summary>
    public string? FileError { get; init; }

    /// <summary>True when both conflict refreshes succeeded, false on refresh failure, null when unconfigured. Independent of row attribution.</summary>
    public bool? ConflictComparisonAvailable { get; init; }
    public IReadOnlyList<SecurityMasterImportRowReceipt> Rows { get; init; } = [];
    public int UnconfirmedWrites => Rows.Count(row => row.Outcome == SecurityMasterImportOutcome.Unconfirmed);

    /// <summary>Rows an existing security owns with different terms. They are part of <see cref="Skipped"/>.</summary>
    public int AmendmentsRequired => Rows.Count(row => row.Outcome == SecurityMasterImportOutcome.AmendmentRequired);

    /// <summary>
    /// Rows staged as governed creation drafts. No security exists for them until each draft is approved
    /// by a second person and published, so they are counted apart from <see cref="Imported"/>.
    /// </summary>
    public int DraftsStaged => Rows.Count(row => row.Outcome == SecurityMasterImportOutcome.DraftStaged);

    /// <summary>Rows whose creation draft an earlier run left open. They are part of <see cref="Skipped"/>.</summary>
    public int DraftsPending => Rows.Count(row => row.Outcome == SecurityMasterImportOutcome.DraftPending);

    /// <summary>Rows a reviewer already rejected and the file still states unchanged. They are part of <see cref="Skipped"/>.</summary>
    public int DraftsRejected => Rows.Count(row => row.Outcome == SecurityMasterImportOutcome.DraftRejected);

    /// <summary>
    /// New securities refused because independent approval is required and this host cannot stage drafts.
    /// They are part of <see cref="Failed"/>.
    /// </summary>
    public int CreationsRefused => Rows.Count(row => row.Outcome == SecurityMasterImportOutcome.ApprovalRequired);

    public bool HasFailures => FileError is not null || Failed > 0;

    internal static SecurityMasterImportResult RefusedFile(string error, IReadOnlyList<string>? diagnostics = null)
        => new(0, 0, 0, 0, diagnostics ?? [error]) { FileError = error };
}

/// <summary>Propagates cancellation with this call's receipt, even if another import has since interrupted.</summary>
public sealed class SecurityMasterImportInterruptedException(SecurityMasterInterruptedImport receipt, OperationCanceledException cause)
    : OperationCanceledException("Security Master import was interrupted. Check the row outcomes before retrying.", cause, cause.CancellationToken)
{
    public SecurityMasterInterruptedImport Receipt { get; } = receipt;
}

/// <summary>
/// Progress update for ongoing Security Master imports.
/// </summary>
public sealed record SecurityMasterImportProgress(
    int Total,
    int Processed,
    int Imported,
    int Failed);

/// <summary>
/// Service for importing securities from CSV or JSON files.
/// Coordinates CSV parsing and calls ISecurityMasterService for each security.
/// </summary>
public interface ISecurityMasterImportService
{
    /// <summary>
    /// Imports securities from a file.
    /// </summary>
    /// <param name="fileContent">
    /// The raw file content (CSV or JSON). Attribution, source-record lineage, source identity,
    /// reason, effective time, and identifier validity/normalization fields in the file are not
    /// authoritative and are replaced by the import workflow.
    /// </param>
    /// <param name="fileExtension">File extension (csv or json)</param>
    /// <param name="actor">
    /// The operator or workload on whose authority the import runs, recorded as the author of every
    /// security it creates. Callers resolve this from their authenticated session — an import file
    /// carries no identity of its own, so no default is offered here.
    /// </param>
    /// <param name="progress">Optional progress reporter</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Import result with statistics and errors</returns>
    Task<SecurityMasterImportResult> ImportAsync(
        string fileContent,
        string fileExtension,
        string actor,
        IProgress<SecurityMasterImportProgress>? progress = null,
        CancellationToken ct = default);
}

/// <summary>
/// Implementation of bulk security import service. With a planner composed, each row is classified by
/// the rules the import plan reports, immediately before it could be written: only a Create row is
/// created. A mastered row is reported against its owner and never amended or duplicated. Under the
/// Institutional governance profile a Create row is staged for approval through
/// <see cref="ISecurityMasterCreationGate"/> instead.
/// </summary>
public sealed class SecurityMasterImportService : ISecurityMasterImportService, ISecurityMasterIngestStatusService
{
    private readonly ISecurityMasterService _securityMasterService;
    private readonly SecurityMasterCsvParser _csvParser;
    private readonly ISecurityMasterConflictService? _conflictService;
    private readonly SecurityMasterImportPlanner? _planner;
    private readonly ISecurityMasterCreationGate _creationGate;
    private readonly ILogger<SecurityMasterImportService> _logger;
    private readonly object _statusGate = new();
    private readonly Dictionary<Guid, SecurityMasterActiveImportStatus> _activeImports = [];
    private SecurityMasterInterruptedImport? _lastInterrupted;
    private SecurityMasterCompletedImportStatus? _lastCompleted;

    private const int ProgressReportInterval = 10;
    private const int DelayBetweenRequestsMs = 50;
    private const string ImportSourceSystem = "SecurityMasterImport";
    private const string ImportReason = "Bulk import through Security Master import workflow";

    public SecurityMasterImportService(
        ISecurityMasterService securityMasterService,
        SecurityMasterCsvParser csvParser,
        ILogger<SecurityMasterImportService> logger,
        ISecurityMasterConflictService? conflictService = null,
        SecurityMasterImportPlanner? planner = null,
        ISecurityMasterCreationGate? creationGate = null)
    {
        _creationGate = creationGate ?? SecurityMasterCreationGate.Direct;
        _planner = planner;
        _securityMasterService = securityMasterService;
        _csvParser = csvParser;
        _conflictService = conflictService;
        _logger = logger;
    }

    public SecurityMasterIngestStatusSnapshot GetSnapshot()
    {
        lock (_statusGate)
        {
            return new SecurityMasterIngestStatusSnapshot(_activeImports.Values.MaxBy(item => item.StartedAtUtc), _lastCompleted)
            { LastInterrupted = _lastInterrupted };
        }
    }

    public async Task<SecurityMasterImportResult> ImportAsync(
        string fileContent,
        string fileExtension,
        string actor,
        IProgress<SecurityMasterImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ct.ThrowIfCancellationRequested();

        var startedAtUtc = DateTimeOffset.UtcNow;
        var normalizedFileExtension = NormalizeFileExtension(fileExtension);

        IReadOnlyList<SecurityMasterImportSourceRow> rows;
        try
        {
            rows = SecurityMasterImportFileReader.ReadRows(
                _csvParser, fileContent, normalizedFileExtension, actor, startedAtUtc, ct);
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            ct.ThrowIfCancellationRequested();
            _logger.LogWarning(ex, "Failed to read Security Master import file");
            return RecordCompleted(null, normalizedFileExtension, startedAtUtc,
                SecurityMasterImportResult.RefusedFile(ex.Message, (ex as SecurityMasterPackageRefusal)?.Errors));
        }

        // Preserve the pre-write gate. A failed baseline can be retried without
        // resubmitting any successful writes. Post-write refresh is handled separately.
        if (_conflictService is not null)
        {
            try
            {
                await _conflictService.GetOpenConflictsAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                ct.ThrowIfCancellationRequested();
                _logger.LogWarning(ex, "Conflict baseline unavailable before Security Master import");
                return RecordCompleted(null, normalizedFileExtension, startedAtUtc,
                    SecurityMasterImportResult.RefusedFile("Conflict checks are unavailable. No rows were submitted. Retry after refreshing conflicts.")
                    with
                    { ConflictComparisonAvailable = false });
            }
        }

        int imported = 0;
        int skipped = 0;
        int failed = 0;
        var errors = new List<string>();
        var total = rows.Count;
        var sourceUnit = normalizedFileExtension.Equals(".csv", StringComparison.OrdinalIgnoreCase) ? "CSV line" : "JSON item";
        var receipts = new List<SecurityMasterImportRowReceipt>(total);
        SecurityMasterImportRowReceipt? inFlight = null;
        var planning = _planner?.BeginFile(sourceUnit == "CSV line", startedAtUtc);
        var creation = _creationGate.BeginRun();
        var proposal = new SecurityMasterCreationProposal(actor.Trim(), ImportReason,
            creation.RequiresApproval ? $"import file sha256:{Sha256Digest.ComputeUtf8(fileContent)}" : null);
        var importId = BeginImport(normalizedFileExtension, total, startedAtUtc);

        try
        {
            for (var index = 0; index < total; index++)
            {
                ct.ThrowIfCancellationRequested();
                var row = rows[index];

                var submitted = false;
                if (row.Request is { } planned && planning is not null
                    && await DecideWithoutWritingAsync(planning, index, row.SourceRowNumber, planned, ct).ConfigureAwait(false) is { } decided)
                {
                    receipts.Add(decided);
                    if (decided.Outcome is SecurityMasterImportOutcome.AlreadyMastered
                        or SecurityMasterImportOutcome.AmendmentRequired or SecurityMasterImportOutcome.DuplicateRow)
                    {
                        skipped++;
                    }
                    else
                    {
                        failed++;
                        errors.Add($"{sourceUnit} {row.SourceRowNumber}, security {planned.Identifiers.FirstOrDefault()?.Value ?? "?"}: {decided.Message}");
                    }
                }
                else if (row.Request is { } request)
                {
                    submitted = true;
                    try
                    {
                        inFlight = new(row.SourceRowNumber, SecurityMasterImportOutcome.Unconfirmed, request.SecurityId);
                        var receipt = creation.RequiresApproval
                            ? StagingReceipt(row.SourceRowNumber, request.SecurityId,
                                await creation.StageAsync(request, proposal, ct).ConfigureAwait(false))
                            : await CreateRowAsync(row.SourceRowNumber, request, ct).ConfigureAwait(false);
                        receipts.Add(receipt);
                        inFlight = null;
                        switch (receipt.Outcome)
                        {
                            case SecurityMasterImportOutcome.Created:
                                imported++;
                                _logger.LogDebug("Imported security {Ticker}", request.Identifiers.FirstOrDefault()?.Value ?? "?");
                                break;
                            case SecurityMasterImportOutcome.DraftStaged:
                                break;
                            case SecurityMasterImportOutcome.DraftPending:
                            case SecurityMasterImportOutcome.DraftRejected:
                                skipped++;
                                break;
                            case SecurityMasterImportOutcome.ApprovalRequired:
                                failed++;
                                break;
                            default:
                                failed++;
                                errors.Add($"{sourceUnit} {row.SourceRowNumber}, security {request.Identifiers.FirstOrDefault()?.Value ?? "?"}: {receipt.Message}");
                                break;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (GovernedCreationRequiredException refusal)
                    {
                        // No gate is composed, or the profile became Institutional during the file.
                        receipts.Add(new(row.SourceRowNumber, SecurityMasterImportOutcome.ApprovalRequired) { Message = refusal.Message });
                        inFlight = null;
                        failed++;
                    }
                    catch (Exception ex) when (SecurityMasterIngestFailureClassifier.IsAlreadyMastered(ex))
                    {
                        receipts.Add(new(row.SourceRowNumber, SecurityMasterImportOutcome.AlreadyMastered, request.SecurityId));
                        inFlight = null;
                        skipped++;
                        _logger.LogDebug("Skipped security already mastered: {Message}", ex.Message);
                    }
                    catch (Exception ex)
                    {
                        receipts.Add(new(row.SourceRowNumber, ex is SecurityMasterWriteRefusedException
                            ? SecurityMasterImportOutcome.Refused : SecurityMasterImportOutcome.Unconfirmed, request.SecurityId));
                        inFlight = null;
                        failed++;
                        var reason = ex is SecurityMasterWriteRefusedException ? ex.Message
                            : creation.RequiresApproval
                                ? "Draft outcome unconfirmed. Check the review inbox before retrying."
                                : "Write outcome unconfirmed. Check the security and its history before retrying.";
                        errors.Add($"{sourceUnit} {row.SourceRowNumber}, security {request.Identifiers.FirstOrDefault()?.Value ?? "?"}: {reason}");
                        _logger.LogError(ex, "Failed to import security at {SourceUnit} {SourceRowNumber}", sourceUnit, row.SourceRowNumber);
                    }
                }
                else
                {
                    receipts.Add(new(row.SourceRowNumber, SecurityMasterImportOutcome.InvalidRow));
                    failed++;
                    errors.Add(row.Error!);
                }

                UpdateActiveImport(
                    importId,
                    normalizedFileExtension,
                    total,
                    processed: index + 1,
                    imported,
                    skipped,
                    failed,
                    DateTimeOffset.UtcNow);

                // Delay between requests to avoid overwhelming the service
                if (submitted && index < total - 1)
                    await Task.Delay(DelayBetweenRequestsMs, ct).ConfigureAwait(false);

                // Report progress every N rows
                if ((index + 1) % ProgressReportInterval == 0 || index == total - 1)
                {
                    progress?.Report(new SecurityMasterImportProgress(total, index + 1, imported, failed));
                }
            }

            // Queue refreshes can include unrelated writes and resolutions. Only confirmed
            // create receipts can attribute an opening to this import.
            var accepted = receipts.Where(row => row.Outcome == SecurityMasterImportOutcome.Created);
            int? conflictsDetected = accepted.Any(row => row.ConflictIds is null)
                ? null
                : accepted.SelectMany(row => row.ConflictIds!).Distinct().Count();
            bool? compared = null;
            if (_conflictService is not null)
            {
                try
                {
                    await _conflictService.GetOpenConflictsAsync(ct).ConfigureAwait(false);
                    compared = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    compared = false;
                    _logger.LogWarning(ex, "Security Master import {ImportId} completed but conflict refresh failed. Refresh conflicts without repeating confirmed writes.", importId);
                }
            }

            // One line for the whole file: every refused row has the same reason and the same way forward.
            var refused = receipts.Where(static row => row.Outcome == SecurityMasterImportOutcome.ApprovalRequired).ToArray();
            if (refused.Length > 0)
                errors.Add(SecurityMasterCreationGate.RefusalSummary(refused.Length));

            _logger.LogInformation(
                "Imported {Imported} securities and staged {Staged} creation drafts from {Format} ({Failed} failed, {Skipped} skipped, attributed conflicts {Conflicts})",
                imported,
                receipts.Count(static row => row.Outcome == SecurityMasterImportOutcome.DraftStaged),
                normalizedFileExtension,
                failed,
                skipped,
                conflictsDetected?.ToString() ?? "unknown");

            var result = new SecurityMasterImportResult(imported, skipped, failed, conflictsDetected, errors)
            {
                ConflictComparisonAvailable = compared,
                Rows = receipts.AsReadOnly()
            };
            ct.ThrowIfCancellationRequested();
            return RecordCompleted(importId, normalizedFileExtension, startedAtUtc, result);
        }
        catch (Exception ex)
        {
            // A cancelled write can cross the commit boundary before its caller receives confirmation.
            if (inFlight is not null)
                receipts.Add(inFlight);
            var interrupted = new SecurityMasterInterruptedImport(importId, Sha256Digest.ComputeUtf8(fileContent),
                DateTimeOffset.UtcNow, total, imported, skipped, failed,
                receipts.Count < total ? rows[receipts.Count].SourceRowNumber : null, receipts.AsReadOnly());
            lock (_statusGate)
            {
                _activeImports.Remove(importId);
                _lastInterrupted = interrupted;
            }

            if (ex is OperationCanceledException cancelled)
                throw new SecurityMasterImportInterruptedException(interrupted, cancelled);
            throw;
        }
    }

    /// <summary>
    /// The receipt of a row the plan would not create, or null when the row is to be created. A failed
    /// lookup is reported on the row as unwritten; it does not end the file.
    /// </summary>
    private async Task<SecurityMasterImportRowReceipt?> DecideWithoutWritingAsync(
        SecurityMasterImportPlanner.Session planning, int index, int sourceRowNumber, CreateSecurityRequest request, CancellationToken ct)
    {
        SecurityMasterImportPlanRow plan;
        try
        {
            plan = await planning.ClassifyAsync(index, sourceRowNumber, request, stageDraft: null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Failed to check source row {SourceRowNumber} against the mastered securities", sourceRowNumber);
            return new(sourceRowNumber, SecurityMasterImportOutcome.Refused, request.SecurityId)
            { Message = "The row could not be checked against the mastered securities, so it was not submitted. Retry the import." };
        }

        return plan.Disposition switch
        {
            SecurityMasterImportRowDisposition.Create => null,
            SecurityMasterImportRowDisposition.Unchanged =>
                new(sourceRowNumber, SecurityMasterImportOutcome.AlreadyMastered, plan.MatchedSecurityId),
            SecurityMasterImportRowDisposition.AmendProposal =>
                new(sourceRowNumber, SecurityMasterImportOutcome.AmendmentRequired, plan.MatchedSecurityId)
                { Message = plan.Message, ChangedFields = plan.ChangedFields },
            SecurityMasterImportRowDisposition.Duplicate =>
                new(sourceRowNumber, SecurityMasterImportOutcome.DuplicateRow) { Message = plan.Message },
            SecurityMasterImportRowDisposition.Ambiguous =>
                new(sourceRowNumber, SecurityMasterImportOutcome.Ambiguous) { Message = plan.Message, CandidateSecurityIds = plan.CandidateSecurityIds },
            SecurityMasterImportRowDisposition.Invalid =>
                new(sourceRowNumber, SecurityMasterImportOutcome.InvalidRow) { Message = plan.Message },
            _ => new(sourceRowNumber, SecurityMasterImportOutcome.Refused, request.SecurityId) { Message = plan.Message }
        };
    }

    private async Task<SecurityMasterImportRowReceipt> CreateRowAsync(
        int sourceRowNumber, CreateSecurityRequest request, CancellationToken ct)
    {
        SecurityDetailDto created;
        IReadOnlyList<Guid>? conflictIds = null;
        if (_securityMasterService is ISecurityMasterImportWriter writer)
        {
            var outcome = await writer.CreateWithConflictsAsync(request, ct).ConfigureAwait(false);
            created = outcome.Security;
            conflictIds = outcome.ConflictIds;
        }
        else
        {
            created = await _securityMasterService.CreateAsync(request, ct).ConfigureAwait(false);
        }

        if (created is null || created.SecurityId == Guid.Empty || created.SecurityId != request.SecurityId || created.Version <= 0)
            throw new InvalidOperationException("The create response did not confirm the requested security and a valid stream version.");
        return new(sourceRowNumber, SecurityMasterImportOutcome.Created, created.SecurityId, created.Version) { ConflictIds = conflictIds };
    }

    private static SecurityMasterImportRowReceipt StagingReceipt(
        int sourceRowNumber, Guid requestedId, SecurityMasterCreationResult staged)
        => staged.Outcome switch
        {
            SecurityMasterCreationOutcome.DraftStaged => new(sourceRowNumber, SecurityMasterImportOutcome.DraftStaged, staged.SecurityId)
            { PendingRevisionId = staged.RevisionId, Message = staged.Message },
            SecurityMasterCreationOutcome.DraftPending => new(sourceRowNumber, SecurityMasterImportOutcome.DraftPending, staged.SecurityId)
            {
                PendingRevisionId = staged.RevisionId,
                Message = staged.Message,
                ChangedFields = staged.ChangedFields.Count > 0 ? staged.ChangedFields : null
            },
            SecurityMasterCreationOutcome.DraftRejected => new(sourceRowNumber, SecurityMasterImportOutcome.DraftRejected) { Message = staged.Message },
            SecurityMasterCreationOutcome.ApprovalRequired => new(sourceRowNumber, SecurityMasterImportOutcome.ApprovalRequired) { Message = staged.Message },
            _ => new(sourceRowNumber, SecurityMasterImportOutcome.Refused, requestedId) { Message = staged.Message }
        };

    internal static string NormalizeFileExtension(string fileExtension)
    {
        var extension = fileExtension?.Trim().TrimStart('.').ToLowerInvariant();
        return string.IsNullOrEmpty(extension) ? string.Empty : $".{extension}";
    }

    internal static CreateSecurityRequest StampImportAuthority(
        CreateSecurityRequest request,
        string actor,
        DateTimeOffset ingestedAtUtc)
        => request with
        {
            // A JSON row may omit the id; the create, its receipt and a retry must all name one security.
            SecurityId = request.SecurityId == Guid.Empty ? Guid.NewGuid() : request.SecurityId,
            Identifiers = request.Identifiers
                .Select(identifier => identifier with
                {
                    ValidFrom = ingestedAtUtc,
                    ValidTo = null,
                    Provider = null,
                    NormalizedValue = null,
                    NormalizedProvider = null
                })
                .ToArray(),
            EffectiveFrom = ingestedAtUtc,
            SourceSystem = ImportSourceSystem,
            UpdatedBy = actor,
            SourceRecordId = null,
            Reason = ImportReason
        };

    private Guid BeginImport(string fileExtension, int total, DateTimeOffset startedAtUtc)
    {
        var importId = Guid.NewGuid();
        var activeImport = new SecurityMasterActiveImportStatus(
            FileExtension: fileExtension,
            Total: total,
            Processed: 0,
            Imported: 0,
            Skipped: 0,
            Failed: 0,
            StartedAtUtc: startedAtUtc,
            UpdatedAtUtc: startedAtUtc);

        lock (_statusGate)
        {
            _activeImports[importId] = activeImport;
        }

        return importId;
    }

    private void UpdateActiveImport(
        Guid importId,
        string fileExtension,
        int total,
        int processed,
        int imported,
        int skipped,
        int failed,
        DateTimeOffset updatedAtUtc)
    {
        lock (_statusGate)
        {
            if (!_activeImports.TryGetValue(importId, out var active))
                return;
            _activeImports[importId] = new SecurityMasterActiveImportStatus(
                FileExtension: fileExtension,
                Total: total,
                Processed: processed,
                Imported: imported,
                Skipped: skipped,
                Failed: failed,
                StartedAtUtc: active.StartedAtUtc,
                UpdatedAtUtc: updatedAtUtc);
        }
    }

    private SecurityMasterImportResult RecordCompleted(
        Guid? importId,
        string fileExtension,
        DateTimeOffset startedAtUtc,
        SecurityMasterImportResult result)
    {
        var completedImport = SecurityMasterCompletedImportStatus.FromResult(fileExtension, startedAtUtc, result);

        lock (_statusGate)
        {
            if (importId is { } id)
                _activeImports.Remove(id);

            _lastCompleted = completedImport;
        }

        return result;
    }
}
