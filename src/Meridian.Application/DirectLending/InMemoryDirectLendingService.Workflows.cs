using System.Text.Json;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Integrity;

namespace Meridian.Application.DirectLending;

public sealed partial class InMemoryDirectLendingService
{
    private readonly Dictionary<Guid, List<CashTransactionDto>> _cashTransactions = new();
    private readonly Dictionary<Guid, List<PaymentAllocationDto>> _paymentAllocations = new();
    private readonly Dictionary<Guid, List<FeeBalanceDto>> _feeBalances = new();
    private readonly Dictionary<Guid, List<ProjectionRunDto>> _projectionRuns = new();
    private readonly Dictionary<Guid, List<ProjectedCashFlowDto>> _projectedCashFlows = new();
    private readonly Dictionary<Guid, List<JournalEntryDto>> _journals = new();
    private readonly Dictionary<Guid, List<ReconciliationRunDto>> _reconciliationRuns = new();
    private readonly Dictionary<Guid, List<ReconciliationResultDto>> _reconciliationResults = new();
    private readonly List<ReconciliationExceptionDto> _reconciliationExceptions = new();
    private readonly Dictionary<Guid, string> _reservedReports = new();
    private readonly Dictionary<Guid, ServicerReportBatchDto> _servicerBatches = new();
    private readonly Dictionary<Guid, List<ServicerPositionReportLineDto>> _servicerPositionLines = new();
    private readonly Dictionary<Guid, List<ServicerTransactionReportLineDto>> _servicerTransactionLines = new();
    private readonly List<RebuildCheckpointDto> _checkpoints = new();

    public Task<LoanServicingStateDto?> ApplyMixedPaymentAsync(Guid loanId, ApplyMixedPaymentRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Amount <= 0m)
        {
            throw new DirectLendingCommandException(new DirectLendingCommandError(DirectLendingErrorCode.Validation, "Payment amount must be positive."));
        }

        lock (_gate)
        {
            if (!_loans.TryGetValue(loanId, out var stored))
            {
                return Task.FromResult<LoanServicingStateDto?>(null);
            }

            ValidateRemittance(stored, metadata, "loan.mixed-payment-applied", request);
            if (IsCommittedLifecycleReplay(stored, loanId, metadata, "loan.mixed-payment-applied", request))
                return Task.FromResult<LoanServicingStateDto?>(ToServicingState(stored));
            var terms = stored.TermsVersions[^1].Terms;
            ThrowIfInvalid(DirectLendingAmountPrecision.Validate(request.Amount, terms.BaseCurrency, "Payment amount"));
            var resolution = DirectLendingServiceSupport.ResolveMixedPayment(ToServicingState(stored), terms, request.Amount, request.Breakdown, request.EffectiveDate);
            var breakdown = resolution.Breakdown;
            var principalReduction = breakdown.ToPrincipal + resolution.ExcessToPrincipal;
            ApplyPaymentToLots(stored.Servicing.DrawdownLots, principalReduction);
            var balances = stored.Servicing.Balances;
            stored.Servicing = stored.Servicing with
            {
                TotalDrawn = Math.Max(0m, stored.Servicing.TotalDrawn - principalReduction),
                AvailableToDraw = Meridian.FSharp.DirectLendingInterop.DirectLendingInterop.CalculateAvailableToDraw(stored.Servicing.CurrentCommitment, Math.Max(0m, stored.Servicing.TotalDrawn - principalReduction)),
                Balances = balances with
                {
                    PrincipalOutstanding = Math.Max(0m, balances.PrincipalOutstanding - principalReduction),
                    InterestAccruedUnpaid = Math.Max(0m, balances.InterestAccruedUnpaid - breakdown.ToInterest),
                    CommitmentFeeAccruedUnpaid = Math.Max(0m, balances.CommitmentFeeAccruedUnpaid - breakdown.ToCommitmentFee),
                    FeesAccruedUnpaid = Math.Max(0m, balances.FeesAccruedUnpaid - breakdown.ToFees),
                    PenaltyAccruedUnpaid = Math.Max(0m, balances.PenaltyAccruedUnpaid - breakdown.ToPenalty) + resolution.PrepaymentPenaltyCharged,
                    PrepaidInterest = balances.PrepaidInterest + resolution.ExcessToPrepaidInterest,
                    UnappliedCash = balances.UnappliedCash + resolution.UnappliedAmount
                },
                LastPaymentDate = request.EffectiveDate
            };
            AppendRevision(stored, "InternalEvent", request.EffectiveDate, $"Mixed payment applied for {request.Amount:0.00}.");
            AppendEvent(stored, "loan.mixed-payment-applied", request.EffectiveDate,
                new { loanId, request.Amount, request.EffectiveDate, request.Breakdown, request.ExternalRef, resolution }, metadata);

            var cashTxn = new CashTransactionDto(Guid.NewGuid(), loanId, "MixedPayment", request.EffectiveDate, request.EffectiveDate, request.EffectiveDate, request.Amount, terms.BaseCurrency, request.ExternalRef, stored.History[^1].EventId, DateTimeOffset.UtcNow, false);
            GetList(_cashTransactions, loanId).Add(cashTxn);
            var allocations = GetList(_paymentAllocations, loanId);
            var seq = allocations.Count + 1;
            AddAllocation(breakdown.ToInterest, "InterestAccrued");
            AddAllocation(breakdown.ToCommitmentFee, "CommitmentFeeAccrued");
            AddAllocation(breakdown.ToFees, "FeeBalance");
            AddAllocation(breakdown.ToPenalty, "PenaltyAccrued");
            AddAllocation(breakdown.ToPrincipal, "PrincipalOutstanding");
            // PRD-115: routed excess gets its own rows, so allocations always sum to the cash received.
            AddAllocation(resolution.ExcessToPrincipal, "PrincipalPrepayment");
            AddAllocation(resolution.ExcessToPrepaidInterest, "PrepaidInterest");
            AddAllocation(resolution.UnappliedAmount, "UnappliedCash");
            return Task.FromResult<LoanServicingStateDto?>(ToServicingState(stored));

            void AddAllocation(decimal amount, string targetType)
            {
                if (amount <= 0m)
                    return;
                allocations.Add(new PaymentAllocationDto(Guid.NewGuid(), loanId, cashTxn.CashTransactionId, seq++, targetType, Guid.NewGuid().ToString("D"), amount, "Waterfall", stored.History[^1].EventId, DateTimeOffset.UtcNow));
            }
        }
    }

    public Task<LoanServicingStateDto?> AssessFeeAsync(Guid loanId, AssessFeeRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Amount <= 0m)
        {
            throw new DirectLendingCommandException(new DirectLendingCommandError(DirectLendingErrorCode.Validation, "Fee amount must be positive."));
        }

        lock (_gate)
        {
            if (!_loans.TryGetValue(loanId, out var stored))
            {
                return Task.FromResult<LoanServicingStateDto?>(null);
            }

            ValidateRemittance(stored, metadata, "loan.fee-assessed", request);
            if (IsCommittedLifecycleReplay(stored, loanId, metadata, "loan.fee-assessed", request))
                return Task.FromResult<LoanServicingStateDto?>(ToServicingState(stored));
            ThrowIfInvalid(DirectLendingAmountPrecision.Validate(
                request.Amount, stored.TermsVersions[^1].Terms.BaseCurrency, "Fee amount"));
            stored.Servicing = stored.Servicing with
            {
                Balances = stored.Servicing.Balances with
                {
                    FeesAccruedUnpaid = stored.Servicing.Balances.FeesAccruedUnpaid + request.Amount
                }
            };
            AppendRevision(stored, "InternalEvent", request.EffectiveDate, $"Fee assessed for {request.Amount:0.00}.");
            AppendEvent(stored, "loan.fee-assessed", request.EffectiveDate, new
            {
                loanId,
                request.FeeType,
                request.Amount,
                request.EffectiveDate,
                request.Note,
                ServicingRevision = stored.Servicing.RevisionHistory[^1]
            }, metadata);
            GetList(_feeBalances, loanId).Add(new FeeBalanceDto(Guid.NewGuid(), loanId, request.FeeType, request.EffectiveDate, request.Amount, request.Amount, stored.History[^1].EventId, request.Note, DateTimeOffset.UtcNow));
            return Task.FromResult<LoanServicingStateDto?>(ToServicingState(stored));
        }
    }

    public Task<LoanServicingStateDto?> ApplyWriteOffAsync(Guid loanId, ApplyWriteOffRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Amount <= 0m)
        {
            throw new DirectLendingCommandException(new DirectLendingCommandError(DirectLendingErrorCode.Validation, "Write-off amount must be positive."));
        }

        lock (_gate)
        {
            if (!_loans.TryGetValue(loanId, out var stored))
            {
                return Task.FromResult<LoanServicingStateDto?>(null);
            }

            if (IsCommittedLifecycleReplay(stored, loanId, metadata, "loan.write-off-applied", request))
                return Task.FromResult<LoanServicingStateDto?>(ToServicingState(stored));
            ThrowIfInvalid(DirectLendingAmountPrecision.Validate(
                request.Amount, stored.TermsVersions[^1].Terms.BaseCurrency, "Write-off amount"));
            var amount = Math.Min(request.Amount, stored.Servicing.Balances.PrincipalOutstanding);
            ApplyPaymentToLots(stored.Servicing.DrawdownLots, amount);
            stored.Servicing = stored.Servicing with
            {
                TotalDrawn = Math.Max(0m, stored.Servicing.TotalDrawn - amount),
                AvailableToDraw = Meridian.FSharp.DirectLendingInterop.DirectLendingInterop.CalculateAvailableToDraw(stored.Servicing.CurrentCommitment, Math.Max(0m, stored.Servicing.TotalDrawn - amount)),
                Balances = stored.Servicing.Balances with
                {
                    PrincipalOutstanding = Math.Max(0m, stored.Servicing.Balances.PrincipalOutstanding - amount)
                }
            };
            AppendRevision(stored, "InternalEvent", request.EffectiveDate, request.Reason);
            AppendEvent(stored, "loan.write-off-applied", request.EffectiveDate, new
            {
                loanId,
                Amount = amount,
                RequestedAmount = request.Amount,
                AppliedAmount = amount,
                request.EffectiveDate,
                request.Reason,
                ServicingRevision = stored.Servicing.RevisionHistory[^1]
            }, metadata);
            return Task.FromResult<LoanServicingStateDto?>(ToServicingState(stored));
        }
    }

    public Task<LoanServicingStateDto?> ApplyUnappliedCashAsync(Guid loanId, ApplyUnappliedCashRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate)
        {
            if (!_loans.TryGetValue(loanId, out var stored))
            {
                return Task.FromResult<LoanServicingStateDto?>(null);
            }

            if (IsCommittedLifecycleReplay(stored, loanId, metadata, "loan.unapplied-cash-applied", request))
            {
                return Task.FromResult<LoanServicingStateDto?>(ToServicingState(stored));
            }
            EnsureActive(stored);

            ThrowIfInvalid(DirectLendingServiceSupport.ValidateUnappliedCashAmount(request.Amount, stored.Servicing.Balances.UnappliedCash, "apply"));

            var terms = stored.TermsVersions[^1].Terms;
            ThrowIfInvalid(DirectLendingAmountPrecision.Validate(request.Amount, terms.BaseCurrency, "Amount to apply"));
            var allocated = DirectLendingServiceSupport.AllocateToAmountsOwed(ToServicingState(stored), terms, request.Amount, request.Breakdown, request.EffectiveDate);
            var breakdown = allocated.Breakdown;
            var applied = breakdown.TotalAllocated;
            ApplyPaymentToLots(stored.Servicing.DrawdownLots, breakdown.ToPrincipal);
            var balances = stored.Servicing.Balances;
            stored.Servicing = stored.Servicing with
            {
                TotalDrawn = Math.Max(0m, stored.Servicing.TotalDrawn - breakdown.ToPrincipal),
                AvailableToDraw = Meridian.FSharp.DirectLendingInterop.DirectLendingInterop.CalculateAvailableToDraw(stored.Servicing.CurrentCommitment, Math.Max(0m, stored.Servicing.TotalDrawn - breakdown.ToPrincipal)),
                Balances = balances with
                {
                    PrincipalOutstanding = Math.Max(0m, balances.PrincipalOutstanding - breakdown.ToPrincipal),
                    InterestAccruedUnpaid = Math.Max(0m, balances.InterestAccruedUnpaid - breakdown.ToInterest),
                    CommitmentFeeAccruedUnpaid = Math.Max(0m, balances.CommitmentFeeAccruedUnpaid - breakdown.ToCommitmentFee),
                    FeesAccruedUnpaid = Math.Max(0m, balances.FeesAccruedUnpaid - breakdown.ToFees),
                    PenaltyAccruedUnpaid = Math.Max(0m, balances.PenaltyAccruedUnpaid - breakdown.ToPenalty),
                    UnappliedCash = balances.UnappliedCash - applied
                }
            };
            AppendRevision(stored, "InternalEvent", request.EffectiveDate, $"Unapplied cash applied for {applied:0.00}.");
            AppendEvent(stored, "loan.unapplied-cash-applied", request.EffectiveDate, new { loanId, request.Amount, AppliedAmount = applied, request.EffectiveDate, request.ExternalRef, RequestedBreakdown = request.Breakdown, Breakdown = breakdown, allocated.ResolutionBasis }, metadata);
            return Task.FromResult<LoanServicingStateDto?>(ToServicingState(stored));
        }
    }

    public Task<LoanServicingStateDto?> RefundUnappliedCashAsync(Guid loanId, RefundUnappliedCashRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate)
        {
            if (!_loans.TryGetValue(loanId, out var stored))
            {
                return Task.FromResult<LoanServicingStateDto?>(null);
            }

            if (IsCommittedLifecycleReplay(stored, loanId, metadata, "loan.unapplied-cash-refunded", request))
            {
                return Task.FromResult<LoanServicingStateDto?>(ToServicingState(stored));
            }
            EnsureActive(stored);

            ThrowIfInvalid(DirectLendingServiceSupport.ValidateUnappliedCashAmount(request.Amount, stored.Servicing.Balances.UnappliedCash, "refund"));
            ThrowIfInvalid(DirectLendingAmountPrecision.Validate(
                request.Amount, stored.TermsVersions[^1].Terms.BaseCurrency, "Amount to refund"));
            ThrowIfInvalid(string.IsNullOrWhiteSpace(request.ExternalRef) ? "A refund needs an external reference for the outgoing payment." : null);
            var duplicate = DirectLendingServiceSupport.FindDuplicateRefund(GetList(_cashTransactions, loanId), request.ExternalRef);
            if (duplicate is not null)
            {
                throw new DirectLendingCommandException(new DirectLendingCommandError(DirectLendingErrorCode.Conflict, duplicate));
            }

            stored.Servicing = stored.Servicing with
            {
                Balances = stored.Servicing.Balances with { UnappliedCash = stored.Servicing.Balances.UnappliedCash - request.Amount }
            };
            AppendRevision(stored, "InternalEvent", request.EffectiveDate, $"Unapplied cash refunded for {request.Amount:0.00}.");
            AppendEvent(stored, "loan.unapplied-cash-refunded", request.EffectiveDate, new { loanId, request.Amount, request.EffectiveDate, request.ExternalRef }, metadata);
            GetList(_cashTransactions, loanId).Add(new CashTransactionDto(
                Guid.NewGuid(), loanId, DirectLendingServiceSupport.UnappliedCashRefundTransactionType, request.EffectiveDate, request.EffectiveDate, request.EffectiveDate,
                request.Amount, stored.TermsVersions[^1].Terms.BaseCurrency, request.ExternalRef, stored.History[^1].EventId, DateTimeOffset.UtcNow, false));
            return Task.FromResult<LoanServicingStateDto?>(ToServicingState(stored));
        }
    }

    private static bool IsCommittedLifecycleReplay(
        StoredLoan stored, Guid loanId, DirectLendingCommandMetadataDto? metadata, string eventType, object request)
    {
        if (metadata?.CommandId is not Guid commandId || commandId == Guid.Empty)
            return false;

        var retained = stored.History.Where(entry => entry.CommandId == commandId).ToArray();
        if (retained.Length == 0)
            return false;
        if (metadata.Remittance is not null)
        {
            throw new DirectLendingCommandException(new DirectLendingCommandError(
                DirectLendingErrorCode.Conflict,
                "The retained command does not match this remittance authorization."));
        }
        if (retained.Any(entry => entry.EventType != eventType ||
            !DirectLendingServiceSupport.LifecycleRequestMatches(loanId, entry, request)))
        {
            throw new DirectLendingCommandException(new DirectLendingCommandError(
                DirectLendingErrorCode.Conflict,
                $"Direct lending command id {commandId} was already used for a different mutation on loan {loanId}."));
        }
        return true;
    }

    private static void ThrowIfInvalid(string? error)
    {
        if (error is not null)
        {
            throw new DirectLendingCommandException(new DirectLendingCommandError(DirectLendingErrorCode.Validation, error));
        }
    }

    public Task<LoanServicingStateDto?> ChargePrepaymentPenaltyAsync(Guid loanId, ChargePrepaymentPenaltyRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.OutstandingPrincipal <= 0m)
        {
            throw new DirectLendingCommandException(new DirectLendingCommandError(DirectLendingErrorCode.Validation, "Outstanding principal must be positive."));
        }

        lock (_gate)
        {
            if (!_loans.TryGetValue(loanId, out var stored))
            {
                return Task.FromResult<LoanServicingStateDto?>(null);
            }

            ValidateRemittance(stored, metadata, "loan.prepayment-penalty-charged", request);
            if (IsCommittedLifecycleReplay(stored, loanId, metadata, "loan.prepayment-penalty-charged", request))
                return Task.FromResult<LoanServicingStateDto?>(ToServicingState(stored));
            EnsureActive(stored);
            if (!stored.TermsVersions[^1].Terms.PrepaymentAllowed)
            {
                throw new DirectLendingCommandException(new DirectLendingCommandError(DirectLendingErrorCode.Validation, "Prepayment is not permitted under the current loan terms."));
            }

            var authoritativePrincipal = stored.Servicing.Balances.PrincipalOutstanding;
            if (request.OutstandingPrincipal != authoritativePrincipal)
            {
                throw new DirectLendingCommandException(new DirectLendingCommandError(
                    DirectLendingErrorCode.ConcurrencyConflict,
                    $"Prepayment penalty principal basis conflict for loan '{loanId}': supplied basis does not match the authoritative current principal balance."));
            }

            var penaltyTerms = stored.TermsVersions[^1].Terms;
            var penaltyRate = penaltyTerms.PrepaymentPenaltyRate ?? 0m;
            var penaltyAmount = penaltyRate > 0m
                ? Meridian.Contracts.Ledger.LedgerCurrencyRounding.RoundCurrency(authoritativePrincipal * penaltyRate, penaltyTerms.BaseCurrency.ToString())
                : 0m;

            stored.Servicing = stored.Servicing with
            {
                Balances = stored.Servicing.Balances with
                {
                    PenaltyAccruedUnpaid = stored.Servicing.Balances.PenaltyAccruedUnpaid + penaltyAmount
                }
            };
            AppendRevision(stored, "InternalEvent", request.EffectiveDate, $"Prepayment penalty charged for {penaltyAmount:0.00}.");
            AppendEvent(stored, "loan.prepayment-penalty-charged", request.EffectiveDate, new { loanId, OutstandingPrincipal = authoritativePrincipal, PenaltyAmount = penaltyAmount, request.EffectiveDate, request.ExternalRef }, metadata);
            return Task.FromResult<LoanServicingStateDto?>(ToServicingState(stored));
        }
    }

    public Task<IReadOnlyList<CashTransactionDto>> GetCashTransactionsAsync(Guid loanId, CancellationToken ct = default)
        => SnapshotAsync(_cashTransactions, loanId, ct);
    public Task<IReadOnlyList<PaymentAllocationDto>> GetPaymentAllocationsAsync(Guid loanId, CancellationToken ct = default)
        => SnapshotAsync(_paymentAllocations, loanId, ct);
    public Task<IReadOnlyList<FeeBalanceDto>> GetFeeBalancesAsync(Guid loanId, CancellationToken ct = default)
        => SnapshotAsync(_feeBalances, loanId, ct);

    public Task<ProjectionRunDto> RequestProjectionAsync(Guid loanId, DateOnly? projectionAsOf = null, CancellationToken ct = default, DirectLendingCommandMetadataDto? metadata = null)
    {
        lock (_gate)
        {
            return Task.FromResult(CreateProjectionLocked(loanId, projectionAsOf, metadata));
        }
    }

    // Requires _gate to be held by the caller.
    private ProjectionRunDto CreateProjectionLocked(Guid loanId, DateOnly? projectionAsOf, DirectLendingCommandMetadataDto? metadata = null)
    {
        System.Diagnostics.Debug.Assert(Monitor.IsEntered(_gate), "CreateProjectionLocked must be called while holding _gate.");
        if (!_loans.TryGetValue(loanId, out var stored))
        {
            throw new DirectLendingCommandException(new DirectLendingCommandError(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found."));
        }
        var runId = DirectLendingServiceSupport.CreateRunIdentity(loanId, "projection", metadata);
        var existing = GetList(_projectionRuns, loanId).FirstOrDefault(item => item.ProjectionRunId == runId);
        if (existing is not null)
        {
            if (projectionAsOf is { } requestedDate && requestedDate != existing.ProjectionAsOf)
                throw new DirectLendingCommandException(new DirectLendingCommandError(DirectLendingErrorCode.Conflict, "The command identity already belongs to a different projection date."));
            return existing;
        }
        var version = stored.TermsVersions[^1];
        var engine = ContractualLoanAdapter.EngineFor(version.Terms, "in-memory");
        var asOf = projectionAsOf ?? (engine == ContractualLoanAdapter.Engine
            ? DateOnly.FromDateTime(DateTime.UtcNow) : version.Terms.MaturityDate);
        var run = new ProjectionRunDto(runId, loanId, version.VersionNumber, stored.Servicing.ServicingRevision,
            asOf, null, stored.History.LastOrDefault()?.EventId, "manual.request",
            DirectLendingServiceSupport.ComputeTermsHash(version.Terms), engine, ProjectionRunStatus.Completed,
            GetList(_projectionRuns, loanId).LastOrDefault()?.ProjectionRunId, DateTimeOffset.UtcNow);
        IReadOnlyList<ProjectedCashFlowDto> flows;
        try
        {
            flows = engine == ContractualLoanAdapter.Engine
                ? ContractualLoanAdapter.Project(version.Terms, ToServicingState(stored), run)
                : BuildFlows(stored, run);
        }
        catch (ArgumentException ex) when (engine == ContractualLoanAdapter.Engine)
        {
            throw new DirectLendingCommandException(new DirectLendingCommandError(DirectLendingErrorCode.Validation, ex.Message));
        }
        GetList(_projectionRuns, loanId).Add(run);
        _projectedCashFlows[run.ProjectionRunId] = flows.ToList();
        return run;
    }

    public async Task<IReadOnlyList<ProjectionRunDto>> GetProjectionsAsync(Guid loanId, CancellationToken ct = default)
        => (await SnapshotAsync(_projectionRuns, loanId, ct).ConfigureAwait(false)).OrderByDescending(static x => x.GeneratedAt).ToArray();
    public Task<IReadOnlyList<ProjectedCashFlowDto>> GetProjectedCashFlowsAsync(Guid projectionRunId, CancellationToken ct = default)
        => SnapshotAsync(_projectedCashFlows, projectionRunId, ct);

    public Task<IReadOnlyList<JournalEntryDto>> GetJournalsAsync(Guid loanId, CancellationToken ct = default)
        => SnapshotAsync(_journals, loanId, ct);

    public Task<JournalEntryDto?> PostJournalAsync(Guid journalEntryId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            foreach (var bucket in _journals.Values)
            {
                var index = bucket.FindIndex(item => item.JournalEntryId == journalEntryId);
                if (index >= 0)
                {
                    // Posting is recorded once; a repeat returns the original posting time.
                    if (bucket[index].Status == JournalEntryStatus.Posted)
                        return Task.FromResult<JournalEntryDto?>(bucket[index]);
                    if (bucket[index].Status != JournalEntryStatus.Draft)
                        throw new DirectLendingCommandException(new DirectLendingCommandError(DirectLendingErrorCode.Conflict, $"Journal '{journalEntryId}' is {bucket[index].Status} and cannot be posted."));
                    bucket[index] = bucket[index] with { PostedAt = DateTimeOffset.UtcNow, Status = JournalEntryStatus.Posted };
                    return Task.FromResult<JournalEntryDto?>(bucket[index]);
                }
            }

            return Task.FromResult<JournalEntryDto?>(null);
        }
    }

    public Task<ReconciliationRunDto?> ReconcileAsync(Guid loanId, CancellationToken ct = default, DirectLendingCommandMetadataDto? metadata = null)
        => ReconcileAsync(loanId, new ReconcileLoanRequest(0m, 0), ct, metadata);

    public Task<ReconciliationRunDto?> ReconcileAsync(Guid loanId, ReconcileLoanRequest request, CancellationToken ct = default, DirectLendingCommandMetadataDto? metadata = null)
    {
        request = LoanCashReconciliation.Normalize(request);
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_loans.ContainsKey(loanId))
                throw new DirectLendingCommandException(new(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found."));
            var runId = DirectLendingServiceSupport.CreateRunIdentity(loanId, "reconciliation", metadata);
            var existing = GetList(_reconciliationRuns, loanId).FirstOrDefault(item => item.ReconciliationRunId == runId);
            if (existing is not null)
            {
                LoanCashReconciliation.EnsureReplay(existing, request);
                return Task.FromResult<ReconciliationRunDto?>(existing);
            }
            var projection = GetList(_projectionRuns, loanId).OrderByDescending(static item => item.GeneratedAt).FirstOrDefault()
                ?? CreateProjectionLocked(loanId, null);
            var observedAt = DateTimeOffset.UtcNow;
            var asOf = DateOnly.FromDateTime(observedAt.UtcDateTime);
            var flows = _projectedCashFlows.TryGetValue(projection.ProjectionRunId, out var projected) ? projected : [];
            var results = LoanCashReconciliation.Match(runId, loanId, asOf, observedAt, flows,
                GetList(_cashTransactions, loanId), GetList(_paymentAllocations, loanId), request,
                _loans[loanId].History, _loans[loanId].TermsVersions[^1].Terms.BaseCurrency).ToList();
            results.Add(new(Guid.NewGuid(), runId, loanId, null, null, "LedgerCoverageUnavailable", null, null, null,
                asOf, null, "CanonicalRole:population", null, ["The in-memory demonstration has no authoritative journal population."], observedAt)
            { MeasurementKind = "ledger-balance:population", AsOfDate = asOf });
            var run = new ReconciliationRunDto(runId, loanId, projection.ProjectionRunId, observedAt, observedAt, "Completed")
            {
                RequestHash = LoanCashReconciliation.RequestHash(request),
                AsOfDate = asOf,
                AmountTolerance = request.AmountTolerance,
                DateToleranceDays = request.DateToleranceDays
            };
            _reconciliationExceptions.AddRange(LoanCashReconciliation.Exceptions(results, observedAt));
            _reconciliationResults[runId] = results;
            GetList(_reconciliationRuns, loanId).Add(run);
            return Task.FromResult<ReconciliationRunDto?>(run);
        }
    }

    public Task<IReadOnlyList<ReconciliationRunDto>> GetReconciliationRunsAsync(Guid loanId, CancellationToken ct = default)
        => SnapshotAsync(_reconciliationRuns, loanId, ct);
    public Task<IReadOnlyList<ReconciliationResultDto>> GetReconciliationResultsAsync(Guid reconciliationRunId, CancellationToken ct = default)
        => SnapshotAsync(_reconciliationResults, reconciliationRunId, ct);
    public Task<IReadOnlyList<ReconciliationExceptionDto>> GetReconciliationExceptionsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<ReconciliationExceptionDto>>(_reconciliationExceptions.ToArray());
    }

    public Task<ReconciliationExceptionDto?> ResolveReconciliationExceptionAsync(Guid exceptionId, ResolveReconciliationExceptionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (DirectLendingServiceSupport.ValidateExceptionResolution(request) is { } invalid)
            throw new DirectLendingCommandException(invalid);
        lock (_gate)
        {
            var index = _reconciliationExceptions.FindIndex(item => item.ExceptionId == exceptionId);
            if (index < 0)
            {
                return Task.FromResult<ReconciliationExceptionDto?>(null);
            }

            if (_reconciliationExceptions[index] is { ResolvedAt: not null } retained)
            {
                ReconciliationExceptionResolution.EnsureSame(retained, request.ResolutionNote, request.AssignedTo);
                return Task.FromResult<ReconciliationExceptionDto?>(retained);
            }

            _reconciliationExceptions[index] = _reconciliationExceptions[index] with
            {
                Status = "Resolved",
                ResolutionNote = request.ResolutionNote,
                AssignedTo = request.AssignedTo,
                ResolvedAt = DateTimeOffset.UtcNow
            };
            return Task.FromResult<ReconciliationExceptionDto?>(_reconciliationExceptions[index]);
        }
    }

    public Task<ServicerReportBatchDto> CreateServicerReportBatchAsync(CreateServicerReportBatchRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var batchId = request.ReservedBatchId ?? Guid.NewGuid();
            if (batchId == Guid.Empty)
                throw new DirectLendingCommandException(new(DirectLendingErrorCode.Validation, "Invalid report identity."));

            if (request.ReservedBatchId.HasValue)
            {
                var digest = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(request));
                if (_servicerBatches.TryGetValue(batchId, out var existing))
                {
                    if (!_reservedReports.TryGetValue(batchId, out var previous) || digest != previous)
                        throw new DirectLendingCommandException(new(DirectLendingErrorCode.Conflict, "The reserved report identity already has different evidence."));
                    return Task.FromResult(existing);
                }
                _reservedReports[batchId] = digest;
            }

            var batch = new ServicerReportBatchDto(batchId, request.ServicerName, request.ReportType, request.SourceFormat, request.ReportAsOfDate, DateTimeOffset.UtcNow, request.FileName, request.FileHash, (request.PositionLines?.Count ?? 0) + (request.TransactionLines?.Count ?? 0), "Loaded", metadata?.SourceSystem, request.Notes);
            _servicerBatches[batchId] = batch;
            _servicerPositionLines[batchId] = (request.PositionLines ?? []).Select(line => new ServicerPositionReportLineDto(Guid.NewGuid(), batchId, line.LoanId, request.ReportAsOfDate, line.PrincipalOutstanding, line.InterestAccruedUnpaid, line.FeesAccruedUnpaid, line.PenaltyAccruedUnpaid, line.CommitmentAvailable, line.NextDueDate, line.NextDueAmount, line.DelinquencyStatus, line.RawPayloadJson)).ToList();
            _servicerTransactionLines[batchId] = (request.TransactionLines ?? []).Select(line => new ServicerTransactionReportLineDto(Guid.NewGuid(), batchId, line.LoanId, line.ServicerTransactionId, line.TransactionType, line.EffectiveDate, line.TransactionDate, line.SettlementDate, line.GrossAmount, line.PrincipalAmount, line.InterestAmount, line.FeeAmount, line.PenaltyAmount, line.Currency, line.ExternalRef, line.RawPayloadJson)).ToList();
            return Task.FromResult(batch);
        }
    }

    public Task<ServicerReportBatchDto?> GetServicerReportBatchAsync(Guid batchId, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult(_servicerBatches.GetValueOrDefault(batchId));
    }

    public Task<IReadOnlyList<ServicerPositionReportLineDto>> GetServicerPositionLinesAsync(Guid batchId, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<ServicerPositionReportLineDto>>(_servicerPositionLines.GetValueOrDefault(batchId)?.ToArray() ?? []);
    }

    public Task<IReadOnlyList<ServicerTransactionReportLineDto>> GetServicerTransactionLinesAsync(Guid batchId, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<ServicerTransactionReportLineDto>>(_servicerTransactionLines.GetValueOrDefault(batchId)?.ToArray() ?? []);
    }

    public Task<IReadOnlyList<RebuildCheckpointDto>> GetRebuildCheckpointsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<RebuildCheckpointDto>>(_checkpoints.ToArray());
    }

    public Task<IReadOnlyList<LoanAggregateSnapshotDto>> RebuildAllAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var rebuilt = new List<LoanAggregateSnapshotDto>(_loans.Count);
            var rebuilder = new DirectLendingEventRebuilder();
            foreach (var stored in _loans.Values)
            {
                ct.ThrowIfCancellationRequested();
                var snapshot = rebuilder.Rebuild(stored.LoanId, stored.History);
                if (snapshot is not null)
                    rebuilt.Add(new LoanAggregateSnapshotDto(snapshot.LoanId, snapshot.AggregateVersion, snapshot.Contract, snapshot.Servicing));
            }
            _checkpoints.Clear();
            _checkpoints.Add(new RebuildCheckpointDto("direct-lending.full-rebuild", _loans.Values.Sum(static x => x.AggregateVersion), null, DateTimeOffset.UtcNow, "Completed", $"Rebuilt {rebuilt.Count} loans."));
            return Task.FromResult<IReadOnlyList<LoanAggregateSnapshotDto>>(rebuilt);
        }
    }

    private Task<IReadOnlyList<T>> SnapshotAsync<T>(Dictionary<Guid, List<T>> source, Guid key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<T>>(source.TryGetValue(key, out var list) ? list.ToArray() : []);
    }

    private static List<T> GetList<T>(Dictionary<Guid, List<T>> source, Guid key)
    {
        if (!source.TryGetValue(key, out var list))
        {
            list = new List<T>();
            source[key] = list;
        }

        return list;
    }

    private static IReadOnlyList<ProjectedCashFlowDto> BuildFlows(StoredLoan stored, ProjectionRunDto run)
    {
        var flows = new List<ProjectedCashFlowDto>();
        var startDate = stored.ActivationDate ?? stored.EffectiveDate;
        var seq = 1;
        var annualRate = ResolveAnnualRate(stored.TermsVersions[^1].Terms, stored.Servicing.CurrentRateReset);
        foreach (var (currentDate, nextDate) in DirectLendingSchedulePeriods.LegacyCompounded(
            startDate, stored.TermsVersions[^1].Terms.MaturityDate, 1, run.ProjectionAsOf))
        {
            // Date-aware day count keyed on the period start: Act/Act uses the actual year
            // length of the accrual period's start date (366 in leap years).
            var amount = Meridian.FSharp.DirectLendingInterop.DirectLendingInterop.CalculateDailyAccrualAmountForDate(stored.Servicing.Balances.PrincipalOutstanding, annualRate, (int)stored.TermsVersions[^1].Terms.DayCountBasis, currentDate) * Math.Max(1, nextDate.DayNumber - currentDate.DayNumber);
            flows.Add(new ProjectedCashFlowDto(Guid.NewGuid(), run.ProjectionRunId, stored.LoanId, seq++, "Interest", nextDate, currentDate, nextDate, Meridian.Contracts.Ledger.LedgerCurrencyRounding.RoundCurrency(amount, stored.TermsVersions[^1].Terms.BaseCurrency.ToString()), stored.TermsVersions[^1].Terms.BaseCurrency, stored.Servicing.Balances.PrincipalOutstanding, annualRate, JsonSerializer.Serialize(new { type = "interest" }), DateTimeOffset.UtcNow));
        }

        if (stored.Servicing.Balances.PrincipalOutstanding > 0m)
        {
            flows.Add(new ProjectedCashFlowDto(Guid.NewGuid(), run.ProjectionRunId, stored.LoanId, seq, "Principal", stored.TermsVersions[^1].Terms.MaturityDate, null, null, stored.Servicing.Balances.PrincipalOutstanding, stored.TermsVersions[^1].Terms.BaseCurrency, stored.Servicing.Balances.PrincipalOutstanding, null, JsonSerializer.Serialize(new { type = "principal" }), DateTimeOffset.UtcNow));
        }

        return flows;
    }
}
