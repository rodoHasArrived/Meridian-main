using System.Text.Json;
using Meridian.Contracts.DirectLending;
using Meridian.Storage.DirectLending;

namespace Meridian.Application.DirectLending;

public sealed partial class DirectLendingServicerStatementService
{
    private static DirectLendingCommandException Conflict(string message) =>
        new(new DirectLendingCommandError(DirectLendingErrorCode.Conflict, message));

    private static string SubmissionDigest(ServicerStatementImportRequestDto request) =>
        ComputeHash(JsonSerializer.Serialize(request with { ImportOperationId = null }, JsonOptions));

    private static ServicerStatementImportResultDto Refused(ServicerStatementPreviewDto preview, string status = "Rejected")
    {
        var rows = preview.Rows.Select(r => r.Status == ServicerStatementRowStatus.ReadyToApply
            ? r with { Status = ServicerStatementRowStatus.Rejected } : r).ToArray();
        return new(Guid.Empty, status, string.Empty, Recount(preview with { Status = "ReviewRequired" }, rows, preview.Issues));
    }

    public async Task<ServicerStatementImportResultDto> ImportAsync(ServicerStatementImportRequestDto request,
        DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var operation = request.ImportOperationId ?? Guid.NewGuid();
            var digest = SubmissionDigest(request);
            for (int retry = 0; retry < 4; retry++)
            {
                var state = await _store.LoadAsync(ct).ConfigureAwait(false);
                if (state.IsLegacy)
                    throw Conflict("Migrate and reconcile the legacy history before importing.");
                var plan = await PlanAsync(request, state, ct).ConfigureAwait(false);
                var preview = plan.Preview;
                if (preview.Issues.Any(i => i.IssueCode == "servicer-statement.scope-forbidden"))
                    return Refused(preview, "Forbidden");
                if (!plan.Valid || operation == Guid.Empty ||
                    preview.Rows.Any(r => r.Identity?.Disposition == "InvalidPredecessor"))
                    return Refused(preview);
                var scope = plan.Source == null ? null : ServicerRemittanceScope.From(plan.Source);
                var prior = state.Batches.SingleOrDefault(b => b.ImportOperationId == operation && b.Scope == scope);
                if (prior != null)
                {
                    if (prior.SubmissionHash != digest || !CanRead(prior) ||
                        request.Kind == ServicerStatementKind.Remittance && plan.Source?.StableEventIds != true)
                        return Refused(preview, "Conflict");
                    return Accepted(Present(state, prior));
                }

                if (preview.Issues.Any(IsHardIssue))
                {
                    var result = await RetainProposalsAsync(state, plan, request, scope, ct).ConfigureAwait(false);
                    if (result != null)
                        return result;
                    continue;
                }

                var accepted = await AdmitAsync(state, plan, request, operation, digest, metadata, null, ct).ConfigureAwait(false);
                if (accepted != null)
                    return accepted;
            }
            throw Conflict("Statement history changed. Preview this delivery again.");
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    private static ServicerStatementImportResultDto Accepted(ServicerStatementPreviewDto batch) =>
        new(batch.BatchId!.Value, "Imported", batch.EvidenceRoute!, batch);

    private async Task<ServicerStatementImportResultDto?> RetainProposalsAsync(ServicerStatementState state, Intake plan,
        ServicerStatementImportRequestDto request, ServicerRemittanceScope? scope, CancellationToken ct)
    {
        if (scope == null)
            return Refused(plan.Preview, plan.Preview.Rows.Any(r => r.Identity?.Disposition == "IdentityReview") ? "ReviewRequired" : "Rejected");
        var reviews = state.Reviews.ToList();
        var aliases = state.Aliases.ToList();
        var rows = plan.Preview.Rows.ToArray();
        Guid? first = null;
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            if (row.Identity is not { } identity || identity.Disposition is "New" or "Repeat" or "SupersededReplay" or "InFileRepeat" ||
                identity.Disposition == "InFileConflict" && identity.OwnerId == null)
                continue;
            var submission = request with
            {
                Rows = [plan.Input[i]],
                RawPayload = null,
                SourceBindingId = scope.BindingId,
                SourceAccountId = scope.SourceAccountId,
                ImportOperationId = null
            };
            var digest = SubmissionDigest(submission);
            var match = reviews.FirstOrDefault(c => c.Scope == scope && c.Review.Decision == null &&
                c.Review.Proposed.Identity?.OwnerId == identity.OwnerId &&
                c.Review.Proposed.Identity?.EventKey == identity.EventKey &&
                (c.Digest == digest || identity.OwnerId != null && c.Review.Proposed.CorrectsSourceEventId == row.CorrectsSourceEventId &&
                    Differences(c.Review.Proposed, row).Length == 0));
            var reviewId = match?.Review.ReviewId ?? Guid.NewGuid();
            first ??= reviewId;
            rows[i] = row with { Identity = identity with { ReviewId = reviewId } };
            if (match != null)
                continue;
            var prior = identity.OwnerId is Guid owner ? state.History(owner).First() : null;
            if (identity.OwnerId is Guid known && identity.EventKey is string key && row.SourceEventId != null &&
                plan.Source!.StableEventIds && aliases.All(a => a.Key != key))
                aliases.Add(new(key, row.SourceEventId, known, scope));
            var review = new ServicerRemittanceReviewDto(reviewId, state.Version + 1, identity.Disposition, rows[i], prior);
            reviews.Add(new(scope, review, submission, digest, DateTimeOffset.UtcNow));
        }

        if (first == null)
            return Refused(plan.Preview);
        var version = state.Version;
        if (reviews.Count != state.Reviews.Count)
        {
            var next = state with { Reviews = reviews, Aliases = aliases };
            if (!await _store.TryCommitAsync(version, next, ct: ct).ConfigureAwait(false))
                return null;
            version++;
        }

        // An otherwise valid row in a refused delivery has no application right.
        var shown = rows.Select(r => r with
        {
            Status = r.Status == ServicerStatementRowStatus.ReadyToApply ? ServicerStatementRowStatus.Rejected : r.Status,
            Identity = r.Identity is { } id ? id with { ExpectedVersion = version } : null
        }).ToArray();
        return new(Guid.Empty, "ReviewRequired", string.Empty, plan.Preview with
        {
            Rows = shown,
            ReadyToApplyRowCount = 0,
            MappedRowCount = shown.Count(r => r.Status == ServicerStatementRowStatus.Mapped)
        }, first, version);
    }

    private sealed record ReviewedAdmission(RemittanceCase Case, Guid Owner, long Revision, string SourceId,
        ServicerRemittanceReviewRequestDto Decision, string Actor);

    private async Task<ServicerStatementImportResultDto?> AdmitAsync(ServicerStatementState state, Intake plan,
        ServicerStatementImportRequestDto request, Guid operation, string digest, DirectLendingCommandMetadataDto? metadata,
        ReviewedAdmission? approval, CancellationToken ct)
    {
        var scope = plan.Source == null ? null : ServicerRemittanceScope.From(plan.Source);
        var isPayment = request.Kind == ServicerStatementKind.Remittance;
        if (isPayment && scope == null)
            return Refused(plan.Preview, "ReviewRequired");
        var batchId = Guid.NewGuid();
        var observed = DateTimeOffset.UtcNow;
        var original = ToServicerReportBatchRequest(request, plan.Preview);
        // A reviewer authorizes the retained submission and cannot confer or revoke its provider provenance.
        if (isPayment && (approval == null ? plan.Source?.StableEventIds != true || plan.Preview.Rows.Any(r => r.Identity?.EventKey == null)
            : approval.Case.Review.Proposed.Identity?.EventKey == null))
            original = original with { TransactionLines = original.TransactionLines!.Select(t => t with { ServicerTransactionId = null }).ToArray() };
        var facilities = plan.Facilities.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        RemittanceReport? report = null;
        if (isPayment && _store.IsPostgres)
        {
            var batch = new ServicerReportBatchDto(batchId, original.ServicerName, original.ReportType, original.SourceFormat,
                original.ReportAsOfDate, observed, original.FileName, original.FileHash, plan.Preview.Rows.Count, "Validated", metadata?.SourceSystem, original.Notes);
            var lines = original.TransactionLines!.Select((t, i) =>
            {
                var lineId = Guid.NewGuid();
                var rowId = plan.Preview.Rows[i].RowId;
                facilities[rowId] = facilities[rowId] with { TransactionLineId = lineId };
                return new ServicerTransactionReportLineDto(lineId, batchId, t.LoanId, t.ServicerTransactionId, t.TransactionType,
                    t.EffectiveDate, t.TransactionDate, t.SettlementDate, t.GrossAmount, t.PrincipalAmount, t.InterestAmount,
                    t.FeeAmount, t.PenaltyAmount, t.Currency, t.ExternalRef, t.RawPayloadJson);
            }).ToArray();
            report = new(batch, lines);
        }
        else
        {
            if (isPayment)
            {
                // A lone file writer has a separate report boundary. Quarantine an interrupted
                // operation until its exact reserved report is located. No other payment can slip by.
                var pending = state.Reservations.SingleOrDefault(r => r.Scope == scope);
                if (pending == null)
                {
                    var reservation = new RemittanceReservation(operation, batchId, digest, scope!, observed);
                    if (!await _store.TryCommitAsync(state.Version, state with
                    { Reservations = [.. state.Reservations, reservation] }, ct: ct).ConfigureAwait(false))
                        return null;
                    state = await _store.LoadAsync(CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    if (pending.Digest != digest || request.ImportOperationId is Guid explicitId && explicitId != pending.OperationId)
                        throw Conflict("A pending statement report requires reconciliation.");
                    batchId = pending.BatchId;
                    operation = pending.OperationId;
                    var recovered = await _directLendingService.GetServicerReportBatchAsync(batchId, ct).ConfigureAwait(false);
                    if (recovered == null || recovered.FileHash != original.FileHash || recovered.RowCount != plan.Preview.Rows.Count ||
                        recovered.ServicerName != request.ServicerName || recovered.ReportAsOfDate != request.StatementDate)
                        throw Conflict("The reserved report outcome is unknown. Verify the original operation before proceeding.");
                }
                if (pending == null)
                {
                    var stored = await _directLendingService.CreateServicerReportBatchAsync(
                        original with { ReservedBatchId = batchId }, metadata, ct).ConfigureAwait(false);
                    if (stored.ServicerReportBatchId != batchId)
                        throw Conflict("The report did not confirm the reserved identity.");
                }
                var retained = await _directLendingService.GetServicerTransactionLinesAsync(batchId, CancellationToken.None).ConfigureAwait(false);
                if (retained.Count != original.TransactionLines!.Count)
                    throw Conflict("Unconfirmed report lines. Reconcile the reservation.");
                for (int i = 0; i < retained.Count; i++)
                {
                    var input = original.TransactionLines[i];
                    var line = retained[i];
                    if (line.ServicerTransactionLineId == Guid.Empty || line != new ServicerTransactionReportLineDto(
                        line.ServicerTransactionLineId, batchId, input.LoanId, input.ServicerTransactionId,
                        input.TransactionType, input.EffectiveDate, input.TransactionDate, input.SettlementDate,
                        input.GrossAmount, input.PrincipalAmount, input.InterestAmount, input.FeeAmount, input.PenaltyAmount,
                        input.Currency, input.ExternalRef, input.RawPayloadJson))
                        throw Conflict("The reserved report does not match the observed transaction.");
                    var rowId = plan.Preview.Rows[i].RowId;
                    facilities[rowId] = facilities[rowId] with { TransactionLineId = line.ServicerTransactionLineId };
                }
            }
            else
            {
                // Position-only servicing retains its existing report workflow.
                var batch = await _directLendingService.CreateServicerReportBatchAsync(original, metadata, ct).ConfigureAwait(false);
                batchId = batch.ServicerReportBatchId;
            }
        }

        var path = $"/api/loans/servicer-statements/{batchId:D}";
        var aliases = state.Aliases.ToList();
        var numbers = state.LoanNumbers.ToList();
        var rows = new List<ServicerStatementRowDto>();
        foreach (var input in plan.Preview.Rows)
        {
            var row = input with { EvidenceRoute = $"{path}/rows#row-{Uri.EscapeDataString(input.RowId)}" };
            if (isPayment)
            {
                var owner = approval?.Owner ?? Guid.NewGuid();
                var sourceId = approval?.SourceId ?? row.SourceEventId!;
                var key = scope!.Key(sourceId);
                if (!aliases.Any(a => a.Key == key && a.OwnerId == owner))
                    aliases.Add(new(key, sourceId, owner, scope));
                row = row with
                {
                    Identity = row.Identity! with
                    {
                        EventKey = key,
                        OwnerId = owner,
                        Revision = approval?.Revision ?? 1,
                        Disposition = approval == null ? "New" : "Accepted",
                        ExpectedVersion = state.Version + 1,
                        ReviewId = approval?.Case.Review.ReviewId,
                        NextAction = "Apply the accepted receipt."
                    }
                };
            }
            rows.Add(row);
            if (!string.IsNullOrWhiteSpace(row.ServicerLoanNumber) &&
                !numbers.Any(n => n.Scope == scope && (scope != null ||
                    string.Equals(n.ServicerName, request.ServicerName.Trim(), StringComparison.OrdinalIgnoreCase)) &&
                    string.Equals(n.ServicerLoanNumber, row.ServicerLoanNumber.Trim(), StringComparison.OrdinalIgnoreCase)))
                numbers.Add(new(request.ServicerName.Trim(), row.ServicerLoanNumber.Trim(), row.LoanId!.Value, batchId, row.RowId, observed)
                { Scope = scope, Generation = MappingGeneration(state, scope, row.ServicerLoanNumber) });
        }

        var imported = plan.Preview with { BatchId = batchId, Status = "Imported", Rows = rows.ToArray(), EvidenceRoute = path };
        var record = new ServicerStatementBatchRecord(imported, [])
        {
            Scope = scope,
            ImportOperationId = operation,
            SubmissionHash = digest,
            Facilities = facilities,
            SubmittedText = request.RawPayload ?? JsonSerializer.Serialize(request.Rows, JsonOptions)
        };
        var next = state with
        {
            Batches = [.. state.Batches, record],
            LoanNumbers = numbers,
            Aliases = aliases,
            Reservations = state.Reservations.Where(r => r.BatchId != batchId).ToArray()
        };
        if (approval != null)
            next = Decide(next, approval.Case, approval.Decision, approval.Actor, batchId);
        if (!await _store.TryCommitAsync(state.Version, next, report, CancellationToken.None).ConfigureAwait(false))
        {
            if (!isPayment || !_store.IsPostgres)
                throw Conflict("Report was created but the history changed. Reconcile the reservation.");
            return null;
        }
        return Accepted(Present(next with { Version = state.Version + 1 }, record));
    }
}
