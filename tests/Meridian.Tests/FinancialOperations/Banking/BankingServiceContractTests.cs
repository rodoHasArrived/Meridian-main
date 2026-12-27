using Meridian.Contracts.Banking;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Banking;
using Meridian.Storage.Banking;

namespace Meridian.Tests.FinancialOperations.Banking;

public sealed partial class BankingServiceContractTests
{
    [Fact]
    public Task ConcurrentEvidenceIdentityConflict_RetainsOneCanonicalResult()
        => AssertConcurrentEvidenceIdentityConflictAsync(new InMemoryBankingService());

    internal static async Task AssertConcurrentEvidenceIdentityConflictAsync(IBankingService service)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var entityId = Guid.NewGuid();
        var pending = await service.InitiatePaymentAsync(entityId,
            new InitiatePaymentRequest(125m, new DateOnly(2026, 2, 1), "source", null, "USD"), cts.Token);
        await service.ApprovePaymentAsync(pending.PendingPaymentId, new ApprovePaymentRequest("approved", "checker"), cts.Token);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new[]
        {
            new RecordPaymentBankEvidenceRequest("BankConfirmation", ExternalRef: "bank-reference-a", EvidenceId: "bank-event"),
            new RecordPaymentBankEvidenceRequest("BankConfirmation", ExternalRef: "bank-reference-b", EvidenceId: "bank-event")
        };
        var writes = requests.Select(request => Task.Run(async () =>
        {
            await start.Task.WaitAsync(cts.Token);
            try
            {
                var transaction = await service.RecordPaymentBankEvidenceAsync(pending.PendingPaymentId, request, cts.Token);
                return (Request: request, Transaction: transaction, Error: (Exception?)null);
            }
            catch (BankingConflictException error)
            {
                return (Request: request, Transaction: (BankTransactionDto?)null, Error: (Exception?)error);
            }
        })).ToArray();
        start.SetResult();
        var outcomes = await Task.WhenAll(writes).WaitAsync(cts.Token);
        var winner = Assert.Single(outcomes, outcome => outcome.Transaction is not null);
        var loser = Assert.Single(outcomes, outcome => outcome.Error is BankingConflictException);
        var retained = Assert.Single(await service.GetBankTransactionsAsync(entityId, cts.Token));
        Assert.Equal(winner.Transaction!.BankTransactionId, retained.BankTransactionId);
        Assert.Equal(winner.Request.ExternalRef, retained.ExternalRef);
        var replay = await service.RecordPaymentBankEvidenceAsync(pending.PendingPaymentId, winner.Request, cts.Token);
        Assert.Equal(retained.BankTransactionId, replay!.BankTransactionId);
        await Assert.ThrowsAsync<BankingConflictException>(() =>
            service.RecordPaymentBankEvidenceAsync(pending.PendingPaymentId, loser.Request, cts.Token));
        Assert.Single(await service.GetBankTransactionsAsync(entityId, cts.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PaymentLifecycle_MatchesServiceContract(bool postgresService)
    {
        IBankingService service = postgresService
            ? new PostgresBankingService(new TestBankingStore())
            : new InMemoryBankingService();
        return AssertPaymentContractAsync(service);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PaymentAmounts_MatchServiceContract(bool postgresService)
        => AssertPaymentAmountsAsync(postgresService
            ? new PostgresBankingService(new TestBankingStore())
            : new InMemoryBankingService());

    internal static async Task AssertPaymentAmountsAsync(IBankingService service)
    {
        var entityId = Guid.NewGuid();
        var request = new InitiatePaymentRequest(1m, new DateOnly(2026, 2, 1), null, null, "USD");
        // An amount the currency cannot pay is refused, never rounded to one it can.
        foreach (var (amount, currency) in new[] { (100.005m, "USD"), (0.00004m, "EUR"), (100.5m, "JPY"), (1.0005m, "KWD") })
            await Assert.ThrowsAsync<BankingException>(() => service.InitiatePaymentAsync(entityId, request with { Amount = amount, Currency = currency }));
        Assert.Empty(await service.GetPendingPaymentsAsync(entityId));
        foreach (var (amount, currency) in new[] { (0.01m, "USD"), (100.50000m, "EUR"), (100m, "JPY"), (1.005m, "KWD") })
        {
            var exactEntity = Guid.NewGuid();
            await service.InitiatePaymentAsync(exactEntity, request with { Amount = amount, Currency = currency });
            Assert.Equal(amount, Assert.Single(await service.GetPendingPaymentsAsync(exactEntity)).Amount);
        }
    }

    internal static async Task AssertPaymentContractAsync(IBankingService service)
    {
        var entityId = Guid.NewGuid();
        var request = new InitiatePaymentRequest(125m, new DateOnly(2026, 2, 1), "source", null, " eur ")
        {
            BoundInitiatedBy = "maker"
        };
        await Assert.ThrowsAsync<BankingException>(() => service.InitiatePaymentAsync(Guid.Empty, request));
        await Assert.ThrowsAsync<BankingException>(() => service.InitiatePaymentAsync(entityId, request with { Amount = 0m }));
        await Assert.ThrowsAsync<BankingException>(() => service.InitiatePaymentAsync(entityId, request with { Currency = "ZZZ" }));

        var pending = await service.InitiatePaymentAsync(entityId, request);
        Assert.Equal(PaymentApprovalStatus.Pending, pending.Status);
        Assert.Equal("EUR", pending.Currency);
        Assert.Equal("maker", pending.InitiatedBy);
        await Assert.ThrowsAsync<BankingConflictException>(() => service.RemediatePaymentCurrencyAsync(
            pending.PendingPaymentId, new RemediatePaymentCurrencyRequest("USD", "correction", "checker")));
        await Assert.ThrowsAsync<BankingException>(() => service.RejectPaymentAsync(pending.PendingPaymentId,
            new RejectPaymentRequest("rejected", "checker", OperationsActionOriginDto.AssistantDraft)));
        await Assert.ThrowsAsync<BankingException>(() => service.ApprovePaymentAsync(pending.PendingPaymentId,
            new ApprovePaymentRequest("reviewed", "checker", OperationsActionOriginDto.AssistantDraft)));
        await Assert.ThrowsAsync<BankingSeparationException>(() => service.ApprovePaymentAsync(pending.PendingPaymentId,
            new ApprovePaymentRequest("reviewed", "maker")));
        await Assert.ThrowsAsync<BankingException>(() => service.RecordPaymentBankEvidenceAsync(pending.PendingPaymentId,
            new RecordPaymentBankEvidenceRequest("BankConfirmation", EvidenceId: "bank-1")));
        var notApproved = await Assert.ThrowsAsync<BankingException>(() =>
            service.RecordPaymentBankEvidenceAsync(pending.PendingPaymentId,
                new RecordPaymentBankEvidenceRequest("invalid", EvidenceId: "bank-2")));
        Assert.Contains("must be approved", notApproved.Message);
        Assert.Equal(PaymentApprovalStatus.Pending, (await service.GetPaymentAsync(pending.PendingPaymentId))!.Status);

        var approved = await service.ApprovePaymentAsync(pending.PendingPaymentId,
            new ApprovePaymentRequest("  reviewed  ", "checker"));
        Assert.Equal(PaymentApprovalStatus.Approved, approved!.Status);
        Assert.Equal("reviewed", approved.ReviewNotes);
        var remediatedAfterApproval = await Assert.ThrowsAsync<BankingConflictException>(() =>
            service.RemediatePaymentCurrencyAsync(pending.PendingPaymentId,
                new RemediatePaymentCurrencyRequest("USD", "correction", "checker")));
        Assert.Contains("after a review decision", remediatedAfterApproval.Message);
        await Assert.ThrowsAsync<BankingConflictException>(() => service.RejectPaymentAsync(pending.PendingPaymentId,
            new RejectPaymentRequest("too late", "checker")));
        Assert.Empty(await service.GetBankTransactionsAsync(entityId));
        await Assert.ThrowsAsync<BankingException>(() => service.RecordPaymentBankEvidenceAsync(pending.PendingPaymentId,
            new RecordPaymentBankEvidenceRequest("BankConfirmation", Currency: "USD", EvidenceId: "bank-1")));
        var evidenceRequest = new RecordPaymentBankEvidenceRequest("BankConfirmation", Currency: "EUR", EvidenceId: "bank-1");
        var evidence = await service.RecordPaymentBankEvidenceAsync(pending.PendingPaymentId, evidenceRequest);
        var replay = await service.RecordPaymentBankEvidenceAsync(pending.PendingPaymentId, evidenceRequest);
        Assert.Equal(evidence!.BankTransactionId, replay!.BankTransactionId);
        Assert.Equal(125m, evidence.Amount);
        Assert.Equal("EUR", evidence.Currency);
        Assert.Single(await service.GetBankTransactionsAsync(entityId));
        await Assert.ThrowsAsync<BankingConflictException>(() => service.RecordPaymentBankEvidenceAsync(
            pending.PendingPaymentId, evidenceRequest with { RecordedBy = "different operator" }));

        var otherEntity = Guid.NewGuid();
        var rejected = await service.InitiatePaymentAsync(entityId, request);
        var remaining = await service.InitiatePaymentAsync(entityId, request);
        var other = await service.InitiatePaymentAsync(otherEntity, request);
        var decision = await service.RejectPaymentAsync(rejected.PendingPaymentId,
            new RejectPaymentRequest("  rejected  ", "checker"));
        Assert.Equal(PaymentApprovalStatus.Rejected, decision!.Status);
        Assert.Equal("rejected", decision.ReviewNotes);
        await Assert.ThrowsAsync<BankingConflictException>(() => service.ApprovePaymentAsync(
            rejected.PendingPaymentId, new ApprovePaymentRequest("reviewed", "checker")));
        await Assert.ThrowsAsync<BankingException>(() => service.RecordPaymentBankEvidenceAsync(
            rejected.PendingPaymentId, evidenceRequest));
        Assert.Equal(remaining.PendingPaymentId,
            Assert.Single(await service.GetPendingPaymentsAsync(entityId)).PendingPaymentId);
        Assert.Equal(other.PendingPaymentId,
            Assert.Single(await service.GetPendingPaymentsAsync(otherEntity)).PendingPaymentId);
        Assert.Equal(2, (await service.GetPendingPaymentsAsync()).Count);
    }

    private sealed class TestBankingStore : IBankingStore
    {
        private readonly Dictionary<Guid, PendingPaymentDto> _payments = new();
        private readonly Dictionary<(Guid, string), BankTransactionDto> _evidence = new();

        public Task<PendingPaymentDto> UpsertPendingPaymentAsync(PendingPaymentDto payment, CancellationToken ct = default)
        {
            if (payment.RequestKey is not null && _payments.Values.FirstOrDefault(item =>
                    item.EntityId == payment.EntityId && item.RequestKey == payment.RequestKey) is { } retained)
                return Task.FromResult(retained);
            _payments.Add(payment.PendingPaymentId, payment);
            return Task.FromResult(payment);
        }

        public Task<PendingPaymentDto?> GetPendingPaymentAsync(Guid id, CancellationToken ct = default)
            => Task.FromResult(_payments.GetValueOrDefault(id));

        public Task<IReadOnlyList<PendingPaymentDto>> GetAllPendingPaymentsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PendingPaymentDto>>(_payments.Values.ToArray());

        public Task<CompanyPendingPayments> GetPendingPaymentsForCompanyAsync(string tenantId, string companyId, CancellationToken ct = default)
            => Task.FromResult(PaymentCompanyScope.SelectForCompany(_payments.Values, tenantId, companyId));

        public Task<PendingPaymentDto?> TryTransitionPendingPaymentAsync(
            Guid id, PaymentApprovalStatus status, string? reviewedBy, string? notes,
            DateTimeOffset reviewedAt, CancellationToken ct = default)
        {
            if (!_payments.TryGetValue(id, out var payment) || payment.Status != PaymentApprovalStatus.Pending)
                return Task.FromResult<PendingPaymentDto?>(null);
            var updated = payment with { Status = status, ReviewedBy = reviewedBy, ReviewNotes = notes, ReviewedAt = reviewedAt };
            _payments[id] = updated;
            return Task.FromResult<PendingPaymentDto?>(updated);
        }

        public Task<PaymentBankEvidenceWriteResult> RecordPaymentBankEvidenceAsync(
            BankTransactionDto transaction, CancellationToken ct = default)
        {
            var key = (transaction.PendingPaymentId!.Value, transaction.EvidenceId!);
            if (_evidence.TryGetValue(key, out var retained))
            {
                var status = retained.CanonicalInputHash == transaction.CanonicalInputHash
                    ? PaymentBankEvidenceWriteStatus.Replay
                    : PaymentBankEvidenceWriteStatus.IdempotencyConflict;
                return Task.FromResult(new PaymentBankEvidenceWriteResult(status, retained));
            }
            _evidence.Add(key, transaction);
            return Task.FromResult(new PaymentBankEvidenceWriteResult(PaymentBankEvidenceWriteStatus.Inserted, transaction));
        }

        public Task<IReadOnlyList<BankTransactionDto>> GetBankTransactionsAsync(Guid? entityId = null, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<BankTransactionDto>>(_evidence.Values.Where(t => entityId is null || t.EntityId == entityId).ToArray());

        public Task<PendingPaymentDto?> TryRemediatePendingPaymentCurrencyAsync(Guid id, string currency, string actor,
            string reason, DateTimeOffset at, CancellationToken ct = default)
        {
            if (!_payments.TryGetValue(id, out var payment) ||
                payment.Status != PaymentApprovalStatus.Pending || payment.Currency is not null)
                return Task.FromResult<PendingPaymentDto?>(null);
            var updated = payment with
            {
                Currency = currency,
                CurrencyRemediatedBy = actor,
                CurrencyRemediationReason = reason,
                CurrencyRemediatedAt = at
            };
            _payments[id] = updated;
            return Task.FromResult<PendingPaymentDto?>(updated);
        }
        public Task InsertBankTransactionAsync(BankTransactionDto transaction, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> IsEmptyAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }
}
