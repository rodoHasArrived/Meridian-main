using Meridian.Contracts.Banking;
using Meridian.Contracts.Workstation;
using static Meridian.FinancialOperations.Banking.PaymentCommandRules;

namespace Meridian.FinancialOperations.Banking;

/// <summary>
/// In-memory implementation of <see cref="IBankingService"/>.
/// Holds pending payments and bank transactions in process memory; suitable for
/// testing and non-persistent deployments.
/// </summary>
public sealed class InMemoryBankingService : IBankingService
{
    private readonly object _gate = new object();
    private readonly Dictionary<Guid, PendingPaymentDto> _pendingPayments = new();
    private readonly Dictionary<Guid, List<BankTransactionDto>> _bankTransactions = new();
    private readonly Dictionary<(Guid PendingPaymentId, string EvidenceId), BankTransactionDto> _paymentEvidence = new();
    private readonly IBookOfRecordGuard? _bookOfRecord;

    /// <param name="bookOfRecord">Shadow-mode guard consulted before approving a ledger-book-bound intent.</param>
    public InMemoryBankingService(IBookOfRecordGuard? bookOfRecord = null)
    {
        _bookOfRecord = bookOfRecord;
    }

    // -----------------------------------------------------------------------
    // Payment initiation & approval workflow
    // -----------------------------------------------------------------------

    public Task<PendingPaymentDto> InitiatePaymentAsync(
        Guid entityId,
        InitiatePaymentRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        var pending = CreatePending(entityId, request);

        lock (_gate)
        {
            if (pending.RequestKey is not null && _pendingPayments.Values.FirstOrDefault(payment =>
                    payment.EntityId == entityId && payment.RequestKey == pending.RequestKey) is { } retained)
            {
                return Task.FromResult(ResolveRequest(retained, pending));
            }

            _pendingPayments[pending.PendingPaymentId] = pending;
        }

        return Task.FromResult(pending);
    }

    public async Task<PendingPaymentDto?> ApprovePaymentAsync(
        Guid pendingPaymentId,
        ApprovePaymentRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureHumanOrigin(request.ActionOrigin, "approve payment requests");
        ct.ThrowIfCancellationRequested();
        var notes = PaymentApproverSeparation.NormalizeApprovalNotes(request.ReviewNotes);

        PendingPaymentDto? candidate;
        lock (_gate)
        {
            _pendingPayments.TryGetValue(pendingPaymentId, out candidate);
        }

        if (candidate is null)
            return null;
        if (candidate.Status == PaymentApprovalStatus.Pending)
        {
            PaymentApproverSeparation.EnsureIndependent(candidate, request.ReviewedBy);
            EnsurePayable(candidate, candidate.Currency);
            await PaymentBookOfRecordBinding.EnsureBookOfRecordAsync(_bookOfRecord, candidate, ct).ConfigureAwait(false);
        }

        lock (_gate)
        {
            if (!_pendingPayments.TryGetValue(pendingPaymentId, out var pending))
            {
                return null;
            }

            EnsurePendingForReview(pending);

            PaymentApproverSeparation.EnsureIndependent(pending, request.ReviewedBy);
            _ = PaymentBankEvidenceFactory.NormalizeRequiredCurrency(
                pending.Currency,
                "Payment intent");

            var approved = pending with
            {
                Status = PaymentApprovalStatus.Approved,
                ReviewedBy = request.ReviewedBy,
                ReviewNotes = notes,
                ReviewedAt = DateTimeOffset.UtcNow
            };
            _pendingPayments[pendingPaymentId] = approved;

            return approved;
        }
    }

    public Task<PendingPaymentDto?> RemediatePaymentCurrencyAsync(
        Guid pendingPaymentId,
        RemediatePaymentCurrencyRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureHumanOrigin(request.ActionOrigin, "remediate payment currency");
        ct.ThrowIfCancellationRequested();
        var currency = PaymentBankEvidenceFactory.NormalizeRequiredCurrency(
            request.Currency,
            "Payment remediation");
        var actor = NormalizeRemediationActor(request.RemediatedBy);
        var reason = NormalizeRemediationReason(request.Reason);

        lock (_gate)
        {
            if (!_pendingPayments.TryGetValue(pendingPaymentId, out var pending))
                return Task.FromResult<PendingPaymentDto?>(null);
            EnsurePendingForCurrencyRemediation(pending);
            EnsurePayable(pending, currency);

            var remediated = pending with
            {
                Currency = currency,
                CurrencyRemediatedBy = actor,
                CurrencyRemediationReason = reason,
                CurrencyRemediatedAt = DateTimeOffset.UtcNow,
            };
            _pendingPayments[pendingPaymentId] = remediated;
            return Task.FromResult<PendingPaymentDto?>(remediated);
        }
    }

    public Task<PendingPaymentDto?> RejectPaymentAsync(
        Guid pendingPaymentId,
        RejectPaymentRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureHumanOrigin(request.ActionOrigin, "reject payments");
        ct.ThrowIfCancellationRequested();
        var reason = NormalizeRejectionReason(request.Reason);

        lock (_gate)
        {
            if (!_pendingPayments.TryGetValue(pendingPaymentId, out var pending))
            {
                return Task.FromResult<PendingPaymentDto?>(null);
            }

            EnsurePendingForReview(pending);

            var rejected = pending with
            {
                Status = PaymentApprovalStatus.Rejected,
                ReviewedBy = request.ReviewedBy,
                ReviewNotes = reason,
                ReviewedAt = DateTimeOffset.UtcNow
            };
            _pendingPayments[pendingPaymentId] = rejected;
            return Task.FromResult<PendingPaymentDto?>(rejected);
        }
    }

    public Task<PendingPaymentDto?> GetPaymentAsync(Guid pendingPaymentId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _pendingPayments.TryGetValue(pendingPaymentId, out var pending);
            return Task.FromResult(pending);
        }
    }

    public Task<BankTransactionDto?> RecordPaymentBankEvidenceAsync(
        Guid pendingPaymentId,
        RecordPaymentBankEvidenceRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureHumanOrigin(request.ActionOrigin, "record bank evidence");
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_pendingPayments.TryGetValue(pendingPaymentId, out var pending))
            {
                return Task.FromResult<BankTransactionDto?>(null);
            }

            PaymentCommandRules.EnsureApprovedForEvidence(pending);

            var transaction = PaymentBankEvidenceFactory.Create(pending, request);
            var evidenceKey = (pendingPaymentId, transaction.EvidenceId!);
            if (_paymentEvidence.TryGetValue(evidenceKey, out var retained))
            {
                if (string.Equals(
                        retained.CanonicalInputHash,
                        transaction.CanonicalInputHash,
                        StringComparison.Ordinal))
                {
                    return Task.FromResult<BankTransactionDto?>(retained);
                }

                throw new BankingConflictException(
                    $"EvidenceId '{transaction.EvidenceId}' is already retained for payment '{pendingPaymentId}' with different input.");
            }

            ct.ThrowIfCancellationRequested();
            GetOrCreateList(pending.EntityId).Add(transaction);
            _paymentEvidence.Add(evidenceKey, transaction);
            return Task.FromResult<BankTransactionDto?>(transaction);
        }
    }

    public Task<IReadOnlyList<PendingPaymentDto>> GetPendingPaymentsAsync(
        Guid? entityId = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult(SelectPending(_pendingPayments.Values, entityId));
        }
    }

    public Task<CompanyPendingPayments> GetPendingPaymentsForCompanyAsync(
        string tenantId,
        string companyId,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult(PaymentCompanyScope.SelectForCompany(_pendingPayments.Values, tenantId, companyId));
        }
    }

    // -----------------------------------------------------------------------
    // Bank transaction records
    // -----------------------------------------------------------------------

    public Task<IReadOnlyList<BankTransactionDto>> GetBankTransactionsAsync(
        Guid? entityId = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            IEnumerable<BankTransactionDto> query = entityId.HasValue
                ? (GetOrCreateList(entityId.Value) as IEnumerable<BankTransactionDto>)
                : _bankTransactions.Values.SelectMany(static l => l);

            IReadOnlyList<BankTransactionDto> result = query
                .OrderByDescending(static t => t.EffectiveDate)
                .ToArray();
            return Task.FromResult(result);
        }
    }

    // -----------------------------------------------------------------------
    // Bank transaction seeding
    // -----------------------------------------------------------------------

    private static readonly string[] SeedTransactionTypes =
        ["InterestPayment", "PrincipalPayment", "FeePayment", "MixedPayment", "Drawdown"];

    public Task<BankTransactionSeedResultDto> SeedBankTransactionsAsync(
        BankTransactionSeedRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.CountPerEntity <= 0)
        {
            throw new BankingException("CountPerEntity must be positive.");
        }

        var rng = new Random(42); // deterministic seed for reproducibility
        var seeded = 0;
        var processedIds = new List<Guid>();

        var fromDate = request.FromDate ?? DateOnly.FromDateTime(DateTime.UtcNow.AddMonths(-6));
        var toDate = request.ToDate ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var totalDays = Math.Max(1, toDate.DayNumber - fromDate.DayNumber);

        // When no entity IDs are provided, use already-known entities from the bank transactions store
        IReadOnlyList<Guid> targetIds;
        lock (_gate)
        {
            targetIds = request.EntityIds is { Count: > 0 }
                ? request.EntityIds
                : _bankTransactions.Keys.ToArray();
        }

        lock (_gate)
        {
            foreach (var entityId in targetIds)
            {
                var list = GetOrCreateList(entityId);

                for (var i = 0; i < request.CountPerEntity; i++)
                {
                    var txDate = fromDate.AddDays(rng.Next(totalDays));
                    var txType = SeedTransactionTypes[rng.Next(SeedTransactionTypes.Length)];
                    var amount = decimal.Round(
                        (decimal)(rng.NextDouble() * 4900d) + 100m,
                        2, MidpointRounding.AwayFromZero);

                    list.Add(new BankTransactionDto(
                        BankTransactionId: Guid.NewGuid(),
                        EntityId: entityId,
                        TransactionType: txType,
                        EffectiveDate: txDate,
                        TransactionDate: txDate,
                        SettlementDate: txDate.AddDays(2),
                        Amount: amount,
                        Currency: "USD",
                        ExternalRef: $"SEED-{i + 1:D4}-{entityId.ToString("N")[..8]}",
                        RecordedAt: DateTimeOffset.UtcNow,
                        IsVoided: false));
                    seeded++;
                }

                processedIds.Add(entityId);
            }
        }

        return Task.FromResult(new BankTransactionSeedResultDto(
            EntitiesProcessed: processedIds.Count,
            TransactionsSeeded: seeded,
            ProcessedEntityIds: processedIds));
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private List<BankTransactionDto> GetOrCreateList(Guid entityId)
    {
        if (!_bankTransactions.TryGetValue(entityId, out var list))
        {
            list = new List<BankTransactionDto>();
            _bankTransactions[entityId] = list;
        }

        return list;
    }

}
