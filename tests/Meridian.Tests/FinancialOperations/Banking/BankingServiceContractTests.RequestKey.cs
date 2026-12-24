using Meridian.Contracts.Banking;
using Meridian.FinancialOperations.Banking;

namespace Meridian.Tests.FinancialOperations.Banking;

public sealed partial class BankingServiceContractTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RequestKey_MatchesServiceContract(bool postgresService)
        => AssertRequestKeyAsync(postgresService
            ? new PostgresBankingService(new TestBankingStore())
            : new InMemoryBankingService());

    internal static async Task AssertRequestKeyAsync(IBankingService service)
    {
        var entity = Guid.NewGuid();
        var request = new InitiatePaymentRequest(125.12345m, new DateOnly(2026, 2, 1), "invoice-1", "note", "USD",
            RequestKey: "request-1")
        { BoundInitiatedBy = "maker" };
        var created = await service.InitiatePaymentAsync(entity, request);
        Assert.Equal("request-1", created.RequestKey);

        // A client that timed out sends the same request again.
        Assert.Equal(created.PendingPaymentId, (await service.InitiatePaymentAsync(entity, request)).PendingPaymentId);
        Assert.Equal(created.PendingPaymentId,
            (await service.InitiatePaymentAsync(entity, request with { RequestKey = " request-1 " })).PendingPaymentId);
        Assert.Single(await service.GetPendingPaymentsAsync(entity));

        // The key never stands for another payment.
        InitiatePaymentRequest[] changed =
        [
            request with { Amount = 126m },
            request with { EffectiveDate = new DateOnly(2026, 2, 2) },
            request with { ExternalRef = "invoice-2" },
            request with { Notes = null },
            request with { Currency = "EUR" },
            request with { BoundInitiatedBy = "someone-else" }
        ];
        foreach (var other in changed)
            await Assert.ThrowsAsync<BankingConflictException>(() => service.InitiatePaymentAsync(entity, other));
        Assert.Single(await service.GetPendingPaymentsAsync(entity));

        // A repeat after the decision returns the decided payment and does not reopen it.
        await service.ApprovePaymentAsync(created.PendingPaymentId, new ApprovePaymentRequest("ok", "checker"));
        var late = await service.InitiatePaymentAsync(entity, request);
        Assert.Equal(created.PendingPaymentId, late.PendingPaymentId);
        Assert.Equal(PaymentApprovalStatus.Approved, late.Status);
        Assert.Empty(await service.GetPendingPaymentsAsync(entity));

        // Another key, another entity and no key each create a payment.
        await service.InitiatePaymentAsync(entity, request with { RequestKey = "request-2" });
        await service.InitiatePaymentAsync(entity, request with { RequestKey = null });
        await service.InitiatePaymentAsync(entity, request with { RequestKey = null });
        Assert.Equal(3, (await service.GetPendingPaymentsAsync(entity)).Count);
        var elsewhere = await service.InitiatePaymentAsync(Guid.NewGuid(), request);
        Assert.NotEqual(created.PendingPaymentId, elsewhere.PendingPaymentId);

        await Assert.ThrowsAsync<BankingException>(() => service.InitiatePaymentAsync(entity, request with { RequestKey = "  " }));
        await Assert.ThrowsAsync<BankingException>(() =>
            service.InitiatePaymentAsync(entity, request with { RequestKey = new string('k', 201) }));
    }
}
