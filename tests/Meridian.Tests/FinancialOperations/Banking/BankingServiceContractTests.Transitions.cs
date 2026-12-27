using Meridian.Contracts.Banking;
using Meridian.FinancialOperations.Banking;

namespace Meridian.Tests.FinancialOperations.Banking;

/// <summary>
/// Payment transitions and interleavings shared by the local and PostgreSQL services (issue #2612).
/// The failure mode under guard: racing reviewers both succeed, or cash evidence attaches to a
/// payment nobody approved, on one backend only.
/// </summary>
public sealed partial class BankingServiceContractTests
{
    [Fact]
    public Task CompetingReviews_RetainOneTerminalDecision()
        => AssertCompetingReviewsAsync(new InMemoryBankingService());

    [Fact]
    public Task EvidenceRacingApproval_NeverAttachesToAnUnapprovedPayment()
        => AssertEvidenceRacingApprovalAsync(new InMemoryBankingService());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task UnknownPaymentsAndEvidenceKinds_MatchServiceContract(bool postgresService)
        => AssertUnknownPaymentsAndEvidenceKindsAsync(postgresService
            ? new PostgresBankingService(new TestBankingStore())
            : new InMemoryBankingService());

    internal static async Task AssertCompetingReviewsAsync(IBankingService service)
    {
        var entityId = Guid.NewGuid();
        var pending = await InitiateAsync(service, entityId);

        var outcomes = await RaceAsync(Enumerable.Range(0, 6).Select(index => (Func<Task<PendingPaymentDto?>>)(() => index % 2 == 0
            ? service.ApprovePaymentAsync(pending.PendingPaymentId, new ApprovePaymentRequest($"approve-{index}", $"checker-{index}"))
            : service.RejectPaymentAsync(pending.PendingPaymentId, new RejectPaymentRequest($"reject-{index}", $"checker-{index}")))));

        var winner = Assert.Single(outcomes, static outcome => outcome.Error is null).Result!;
        Assert.All(outcomes.Where(static outcome => outcome.Error is not null),
            static outcome => Assert.IsType<BankingConflictException>(outcome.Error));
        var retained = (await service.GetPaymentAsync(pending.PendingPaymentId))!;
        Assert.Equal(winner.Status, retained.Status);
        Assert.Equal(winner.ReviewedBy, retained.ReviewedBy);
        Assert.Equal(winner.ReviewNotes, retained.ReviewNotes);
        Assert.Empty(await service.GetPendingPaymentsAsync(entityId));
    }

    internal static async Task AssertEvidenceRacingApprovalAsync(IBankingService service)
    {
        var entityId = Guid.NewGuid();
        var pending = await InitiateAsync(service, entityId);
        var evidence = new RecordPaymentBankEvidenceRequest("BankConfirmation", Currency: "USD", EvidenceId: "bank-1");

        var outcomes = await RaceAsync<object?>(
        [
            async () => await service.ApprovePaymentAsync(pending.PendingPaymentId, new ApprovePaymentRequest("ok", "checker")),
            async () => await service.RecordPaymentBankEvidenceAsync(pending.PendingPaymentId, evidence)
        ]);

        // The approval always lands. The evidence is recorded only if it saw that approval.
        Assert.Null(outcomes[0].Error);
        var transactions = await service.GetBankTransactionsAsync(entityId);
        if (outcomes[1].Error is null)
        {
            Assert.Single(transactions);
        }
        else
        {
            Assert.Contains("must be approved", Assert.IsAssignableFrom<BankingException>(outcomes[1].Error).Message);
            Assert.Empty(transactions);
            Assert.NotNull(await service.RecordPaymentBankEvidenceAsync(pending.PendingPaymentId, evidence));
        }
    }

    internal static async Task AssertUnknownPaymentsAndEvidenceKindsAsync(IBankingService service)
    {
        var unknown = Guid.NewGuid();
        Assert.Null(await service.GetPaymentAsync(unknown));
        Assert.Null(await service.ApprovePaymentAsync(unknown, new ApprovePaymentRequest("ok", "checker")));
        Assert.Null(await service.RejectPaymentAsync(unknown, new RejectPaymentRequest("no", "checker")));
        Assert.Null(await service.RemediatePaymentCurrencyAsync(unknown, new RemediatePaymentCurrencyRequest("USD", "fix", "checker")));
        Assert.Null(await service.RecordPaymentBankEvidenceAsync(unknown,
            new RecordPaymentBankEvidenceRequest("BankConfirmation", EvidenceId: "bank-1")));

        var entityId = Guid.NewGuid();
        var pending = await InitiateAsync(service, entityId);
        await Assert.ThrowsAsync<BankingException>(() => service.RejectPaymentAsync(
            pending.PendingPaymentId, new RejectPaymentRequest("  ", "checker")));
        await service.ApprovePaymentAsync(pending.PendingPaymentId, new ApprovePaymentRequest("ok", "checker"));

        // A confirmation and a later return are separate bank events; the return never rewrites it.
        foreach (var (kind, evidenceId) in new[] { ("confirmation", "bank-1"), ("return", "bank-2"), ("reversal", "bank-3") })
        {
            await service.RecordPaymentBankEvidenceAsync(pending.PendingPaymentId,
                new RecordPaymentBankEvidenceRequest(kind, Currency: "USD", EvidenceId: evidenceId));
        }

        var transactions = await service.GetBankTransactionsAsync(entityId);
        Assert.Equal(["bank-1", "bank-2", "bank-3"], transactions.Select(static item => item.EvidenceId).Order());
        Assert.Equal(["bank-1"], transactions.Where(static item => !item.IsVoided).Select(static item => item.EvidenceId));
        Assert.Equal(PaymentApprovalStatus.Approved, (await service.GetPaymentAsync(pending.PendingPaymentId))!.Status);
    }

    private static Task<PendingPaymentDto> InitiateAsync(IBankingService service, Guid entityId)
        => service.InitiatePaymentAsync(entityId,
            new InitiatePaymentRequest(125m, new DateOnly(2026, 2, 1), "source", null, "USD") { BoundInitiatedBy = "maker" });

    // Only a banking refusal is an outcome; any other exception fails the test.
    private static async Task<(T? Result, Exception? Error)[]> RaceAsync<T>(IEnumerable<Func<Task<T>>> commands)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = commands.Select(command => Task.Run(async () =>
        {
            await start.Task;
            try
            {
                return (Result: (T?)await command(), Error: (Exception?)null);
            }
            catch (Exception error) when (error is BankingException or BankingConflictException)
            {
                return (Result: default(T), Error: error);
            }
        })).ToArray();
        start.SetResult();
        return await Task.WhenAll(attempts).WaitAsync(TimeSpan.FromSeconds(30));
    }
}
