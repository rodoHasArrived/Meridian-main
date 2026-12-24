using System.Text.Json;
using Meridian.Contracts.Banking;
using Meridian.FinancialOperations.Banking;

namespace Meridian.Tests.FinancialOperations.Banking;

public sealed partial class BankingServiceContractTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TransferTerms_MatchServiceContract(bool postgresService)
        => AssertTransferTermsAsync(postgresService
            ? new PostgresBankingService(new TestBankingStore())
            : new InMemoryBankingService());

    /// <summary>
    /// Direction and external account are captured together, visible while the payment waits for
    /// approval, and unchanged by approval.
    /// </summary>
    internal static async Task AssertTransferTermsAsync(IBankingService service)
    {
        var entityId = Guid.NewGuid();
        var request = new InitiatePaymentRequest(125m, new DateOnly(2026, 2, 1), "source", null, "USD",
            Direction: PaymentDirection.Credit, ExternalBankAccountId: " account-1 ");
        await Assert.ThrowsAsync<BankingException>(() => service.InitiatePaymentAsync(entityId, request with { Direction = null }));
        await Assert.ThrowsAsync<BankingException>(() => service.InitiatePaymentAsync(entityId, request with { ExternalBankAccountId = " " }));
        await Assert.ThrowsAsync<BankingException>(() => service.InitiatePaymentAsync(entityId, request with { Direction = (PaymentDirection)9 }));
        await Assert.ThrowsAsync<BankingException>(() => service.InitiatePaymentAsync(entityId, request with { ExternalBankAccountId = new string('a', 201) }));
        await Assert.ThrowsAsync<BankingException>(() => service.InitiatePaymentAsync(entityId, request with { Amount = 100.005m }));

        var pending = await service.InitiatePaymentAsync(entityId, request);
        var listed = Assert.Single(await service.GetPendingPaymentsAsync(entityId));
        Assert.Equal((PaymentDirection.Credit, "account-1"), (listed.Direction!.Value, listed.ExternalBankAccountId));

        await service.ApprovePaymentAsync(pending.PendingPaymentId, new ApprovePaymentRequest("reviewed", "checker"));
        var approved = await service.GetPaymentAsync(pending.PendingPaymentId);
        Assert.Equal(PaymentApprovalStatus.Approved, approved!.Status);
        Assert.Equal((PaymentDirection.Credit, "account-1"), (approved.Direction!.Value, approved.ExternalBankAccountId));

        // Bank evidence identity covers the approved terms, and replaying it stays idempotent.
        var evidence = new RecordPaymentBankEvidenceRequest("BankConfirmation", EvidenceId: "bank-1");
        var first = await service.RecordPaymentBankEvidenceAsync(pending.PendingPaymentId, evidence);
        var replay = await service.RecordPaymentBankEvidenceAsync(pending.PendingPaymentId, evidence);
        Assert.Equal(first!.BankTransactionId, replay!.BankTransactionId);

        // An intent that states neither is still accepted, in any amount; it just cannot become a bank transfer.
        var unstated = await service.InitiatePaymentAsync(entityId, request with { Amount = 100.005m, Direction = null, ExternalBankAccountId = null });
        Assert.Null(unstated.Direction);
        Assert.Null(unstated.ExternalBankAccountId);
    }

    [Fact]
    public void PaymentDirection_IsWrittenAndReadAsItsName()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var request = JsonSerializer.Deserialize<InitiatePaymentRequest>(
            """{"amount":1,"effectiveDate":"2026-02-01","currency":"USD","direction":"Debit","externalBankAccountId":"account-1"}""", options);

        Assert.Equal(PaymentDirection.Debit, request!.Direction);
        Assert.Contains("\"direction\":\"Debit\"", JsonSerializer.Serialize(request, options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<InitiatePaymentRequest>("""{"direction":"sideways"}""", options));
    }
}
