using Meridian.Contracts.DirectLending;

namespace Meridian.Application.DirectLending;

public sealed partial class DirectLendingServicerStatementService
{
    public async Task<ServicerStatementApplyResultDto> ApplyAsync(Guid batchId, ServicerStatementApplyRequestDto request,
        DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.RowIds);
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var batch = await GetBatchAsync(batchId, ct).ConfigureAwait(false);
            if (batch == null)
                return new(batchId, request.RowIds.Count, 0, request.RowIds.Count, [],
                    [Issue("servicer-statement.batch-not-found", "Error", "Servicer statement batch was not found.")], "NotFound");

            var selected = batch.Rows.Where(r => request.RowIds.Count == 0
                ? r.Status == ServicerStatementRowStatus.ReadyToApply && r.Identity?.Disposition != "RetryRequired" && r.Issues?.Any(IsHardIssue) != true
                : request.RowIds.Contains(r.RowId, StringComparer.Ordinal))
                .OrderByDescending(r => Mode(r) == ServicerStatementApplyMode.ChargePenalty).ToArray();
            var issues = new List<ServicerStatementValidationIssueDto>();
            int applied = 0;
            foreach (var selectedRow in selected)
            {
                ct.ThrowIfCancellationRequested();
                var issue = await ApplyOneAsync(batchId, selectedRow.RowId, request.DefaultMode, metadata, ct).ConfigureAwait(false);
                if (issue == null)
                    applied++;
                else
                    issues.Add(issue);
            }
            var result = await GetBatchAsync(batchId, CancellationToken.None).ConfigureAwait(false);
            return new(batchId, selected.Length, applied, selected.Length - applied, result?.Rows ?? [], issues,
                result == null ? "NotFound" : issues.Any(IsHardIssue) ? "ReviewRequired" : result.Status);
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    private async Task<ServicerStatementValidationIssueDto?> ApplyOneAsync(Guid batchId, string rowId,
        ServicerStatementApplyMode? requested, DirectLendingCommandMetadataDto? metadata, CancellationToken ct)
    {
        ServicerStatementValidationIssueDto Blocked(string message) =>
            Issue("servicer-statement.apply-blocked", "Error", message, rowId);

        var state = await _store.LoadAsync(ct).ConfigureAwait(false);
        if (state.IsLegacy || state.Find(batchId) is not { } batch || !CanRead(batch))
            return Blocked("Revalidate the source and the statement history.");
        var row = Present(state, batch).Rows.Single(r => r.RowId == rowId);
        if (row.Status == ServicerStatementRowStatus.Applied)
            return Issue("servicer-statement.apply-already-applied", "Warning", "This receipt was already applied.", rowId);
        if (row.Issues?.FirstOrDefault(i => i.IssueCode == ApplyOutcomeUnknownCode) is { } unresolved)
            return unresolved;
        if (row.Status != ServicerStatementRowStatus.ReadyToApply || row.Issues?.Any(IsHardIssue) == true ||
            row.Identity?.OwnerId is not Guid owner || row.LoanId is not Guid loan || batch.Scope == null ||
            row.Kind != ServicerStatementKind.Remittance || state.IsHeld(owner) || state.HasOpenAttempt(owner) ||
            state.HasCommitted(owner) || state.History(owner).First().Identity!.Revision != row.Identity.Revision ||
            !batch.Facilities.TryGetValue(rowId, out var facility))
            return Blocked("Only a ready row on the current authorized revision may be applied.");

        var mode = Mode(row);
        if (!AmountsMatchOperation(row))
            return Blocked("The payment components do not match the gross receipt.");
        if (requested != null && requested != mode)
            return Blocked("The requested operation differs from the accepted receipt.");
        if (mode == ServicerStatementApplyMode.CreateCashOnly || !Enum.IsDefined(mode))
            return Issue("servicer-statement.apply-mode-unsupported", "Warning", "This operation is evidence only.", rowId);
        if (MappingGeneration(state, batch.Scope, row.ServicerLoanNumber) != facility.MappingGeneration ||
            !string.IsNullOrWhiteSpace(row.ServicerLoanNumber) && !state.LoanNumbers.Any(n =>
                n.Scope == batch.Scope && n.Generation == facility.MappingGeneration && n.LoanId == loan &&
                string.Equals(n.ServicerLoanNumber, row.ServicerLoanNumber.Trim(), StringComparison.OrdinalIgnoreCase)))
            return Blocked("The servicer number was removed or changed.");

        // One snapshot supplies both the contractual penalty basis and the optimistic aggregate version.
        var snapshot = _directLendingService is PostgresDirectLendingService postgres
            ? await postgres.StatementQueries.ReadStatementLoanAsync(loan, ct).ConfigureAwait(false)
            : await _directLendingService.RebuildStateFromHistoryAsync(loan, ct).ConfigureAwait(false);
        if (snapshot == null || snapshot.Contract.Status != LoanStatus.Active ||
            snapshot.Contract.CurrentTermsVersion != facility.TermsVersion ||
            snapshot.Contract.TermsVersions.SingleOrDefault(t => t.VersionNumber == facility.TermsVersion)?.TermsHash != facility.TermsHash ||
            snapshot.Contract.CurrentTerms.SecurityMasterReference?.SecurityId != row.SecurityId)
            return Blocked("The loan, security or terms revision changed. Obtain a fresh review.");

        var date = (row.EffectiveDate ?? row.StatementDate)!.Value;
        decimal? basis = mode == ServicerStatementApplyMode.ChargePenalty ? snapshot.Servicing.Balances.PrincipalOutstanding : null;
        if (basis is <= 0m)
            return Blocked("No outstanding principal supports the contractual charge.");
        var intent = RemittanceIdentity.IntentHash(owner, row.Identity.Revision, row.Identity.AttributionHash,
            row.Identity.ReportedHash, mode, snapshot.Contract.CurrentTerms.BaseCurrency, date, row, basis,
            snapshot.AggregateVersion, facility.TermsVersion, facility.TermsHash, facility.MappingGeneration, row.SecurityId);
        var commandId = batch.ApplyAttempts.FirstOrDefault(a => a.Claim?.IntentHash == intent)?.Claim?.CommandId ?? Guid.NewGuid();
        var (command, eventType) = PrepareCommand(row, mode, date, basis);
        var claim = new RemittanceFence(owner, row.Identity.Revision, Guid.NewGuid(), commandId, loan, intent,
            snapshot.AggregateVersion, facility.TermsVersion, facility.TermsHash, facility.MappingGeneration, eventType)
        { RequestHash = RemittanceFence.HashRequest(command), LedgerBookId = batch.Scope.LedgerBookId };
        var attempt = new ServicerStatementApplyAttempt(rowId, mode, DateTimeOffset.UtcNow)
        { Claim = claim, PenaltyBasis = basis, CallerCommandId = metadata?.CommandId };
        var next = state.Replace(batch with { ApplyAttempts = [.. batch.ApplyAttempts, attempt] });
        if (!await _store.TryCommitAsync(state.Version, next, ct: ct).ConfigureAwait(false))
            return Blocked("The statement changed before dispatch. Refresh the batch.");

        var child = new DirectLendingCommandMetadataDto(commandId, metadata?.CorrelationId ?? metadata?.CommandId ?? commandId,
            metadata?.CommandId ?? metadata?.CausationId, metadata?.SourceSystem ?? "servicer-statement", false)
        { Remittance = claim };
        string? failure = null;
        try
        {
            var response = await DispatchAsync(loan, command, child, ct).ConfigureAwait(false);
            if (response == null)
                failure = "The loan could not be serviced.";
        }
        catch (DirectLendingCommandException error)
        {
            failure = error.Message;
        }

        // Transport errors and cancellation deliberately leave the claim open. Once a definitive
        // response arrives, a caller disconnect must not interrupt durable completion.
        var completed = await CompleteAsync(batchId, claim, failure == null, failure).ConfigureAwait(false);
        if (!completed)
            return Issue(ApplyOutcomeUnknownCode, "Error", "Inspect the exact attempt and servicing evidence.", rowId);
        return failure == null ? null : Issue("servicer-statement.apply-command-failed", "Error", failure, rowId);
    }

    private static (object Command, string EventType) PrepareCommand(ServicerStatementRowDto row,
        ServicerStatementApplyMode mode, DateOnly date, decimal? basis) => mode switch
        {
            ServicerStatementApplyMode.ApplyPrincipalPayment =>
                (new ApplyPrincipalPaymentRequest((row.PrincipalAmount ?? row.GrossAmount)!.Value, date, row.ExternalRef),
                    "loan.principal-payment-applied"),
            ServicerStatementApplyMode.ApplyMixedPayment =>
                (new ApplyMixedPaymentRequest(row.GrossAmount!.Value, date, new(row.InterestAmount ?? 0m, 0m,
                    row.FeeAmount ?? 0m, row.PenaltyAmount ?? 0m, row.PrincipalAmount ?? 0m), row.ExternalRef),
                    "loan.mixed-payment-applied"),
            ServicerStatementApplyMode.AssessFee =>
                (new AssessFeeRequest("Servicer fee", (row.FeeAmount ?? row.GrossAmount)!.Value, date, row.ExternalRef),
                    "loan.fee-assessed"),
            ServicerStatementApplyMode.ChargePenalty =>
                (new ChargePrepaymentPenaltyRequest(basis!.Value, date, row.ExternalRef), "loan.prepayment-penalty-charged"),
            _ => throw Conflict("Unsupported servicing operation.")
        };

    private Task<LoanServicingStateDto?> DispatchAsync(Guid loan, object command, DirectLendingCommandMetadataDto child,
        CancellationToken ct) => command switch
        {
            ApplyPrincipalPaymentRequest principal => _directLendingService.ApplyPrincipalPaymentAsync(loan, principal, child, ct),
            ApplyMixedPaymentRequest mixed => _directLendingService.ApplyMixedPaymentAsync(loan, mixed, child, ct),
            AssessFeeRequest fee => _directLendingService.AssessFeeAsync(loan, fee, child, ct),
            ChargePrepaymentPenaltyRequest penalty => _directLendingService.ChargePrepaymentPenaltyAsync(loan, penalty, child, ct),
            _ => throw Conflict("Unsupported servicing operation.")
        };


    private async Task<Guid?> CommittedEventAsync(ServicerStatementState state, RemittanceFence claim)
    {
        if (_store.IsPostgres)
            return state.Receipts.SingleOrDefault(r => r.Fence == claim)?.EventId;
        var history = await _directLendingService.GetHistoryAsync(claim.LoanId, CancellationToken.None).ConfigureAwait(false);
        return history.SingleOrDefault(e => e.CommandId == claim.CommandId && e.EventType == claim.EventType)?.EventId;
    }

    private async Task<bool> CompleteAsync(Guid batchId, RemittanceFence claim, bool applied, string? failure)
    {
        for (var retry = 0; retry < 4; retry++)
        {
            var state = await _store.LoadAsync(CancellationToken.None).ConfigureAwait(false);
            var batch = state.Find(batchId)!;
            var attempt = batch.ApplyAttempts.Single(a => a.Claim == claim);
            if (attempt.Applied.HasValue)
                return attempt.Applied == applied;
            var committed = await CommittedEventAsync(state, claim).ConfigureAwait(false);
            if (applied != committed.HasValue)
                return false;
            var next = Finish(state, batch, attempt, attempt with
            {
                CompletedAtUtc = DateTimeOffset.UtcNow,
                Applied = applied,
                EventId = committed,
                FailureMessage = failure
            });
            if (await _store.TryCommitAsync(state.Version, next, ct: CancellationToken.None).ConfigureAwait(false))
                return true;
        }
        return false;
    }

    private static ServicerStatementState Finish(ServicerStatementState state, ServicerStatementBatchRecord batch,
        ServicerStatementApplyAttempt original, ServicerStatementApplyAttempt completed)
    {
        var updated = batch.Batch;
        if (completed.Applied == true)
        {
            var rows = updated.Rows.Select(row => row.RowId != original.RowId ? row : row with
            {
                Status = ServicerStatementRowStatus.Applied,
                Identity = row.Identity! with { NextAction = "Inspect the committed payment." }
            }).ToArray();
            updated = Recount(updated with { Status = "Applied" }, rows, updated.Issues);
        }
        return state.Replace(batch with
        {
            Batch = updated,
            ApplyAttempts = batch.ApplyAttempts.Select(a => a.Claim == original.Claim ? completed : a).ToArray()
        });
    }

    public async Task<ServicerStatementPreviewDto?> ResolveApplyOutcomeAsync(Guid batchId, string rowId,
        bool wasApplied, string resolvedBy, string note, CancellationToken ct = default, Guid? attemptId = null,
        long? expectedVersion = null, string? evidence = null)
    {
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await _store.LoadAsync(ct).ConfigureAwait(false);
            if (state.Find(batchId) is not { } batch || !CanRead(batch))
                return null;
            var attempt = batch.ApplyAttempts.SingleOrDefault(a => a.RowId == rowId && a.Applied == null);
            if (attempt == null)
                return null;
            if (attempt.Claim is not { } claim || claim.AttemptId != attemptId || state.Version != expectedVersion ||
                string.IsNullOrWhiteSpace(resolvedBy) || string.IsNullOrWhiteSpace(note) || string.IsNullOrWhiteSpace(evidence))
                throw Conflict("Supply the current attempt, version, operator and reconciliation evidence.");

            var committed = await CommittedEventAsync(state, claim).ConfigureAwait(false);
            if (committed.HasValue != wasApplied)
                throw Conflict("The resolution contradicts the retained servicing evidence.");
            var next = Finish(state, batch, attempt, attempt with
            {
                CompletedAtUtc = DateTimeOffset.UtcNow,
                Applied = wasApplied,
                EventId = committed,
                ResolvedBy = resolvedBy,
                ResolutionNote = note,
                ResolutionEvidence = evidence
            });
            // The same transaction invalidates the exact claim. A concurrent financial commit
            // changes the version, so an operator cannot mark an already committed payment absent.
            if (!await _store.TryCommitAsync(state.Version, next, ct: ct).ConfigureAwait(false))
                throw Conflict("The attempt changed during reconciliation. Inspect it again.");
            return Present(next with { Version = state.Version + 1 }, next.Find(batchId)!);
        }
        finally
        {
            _mutationGate.Release();
        }
    }
}
