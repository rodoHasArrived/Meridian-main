using FluentAssertions;
using Meridian.Contracts.Banking;
using Meridian.FinancialOperations.Banking;

namespace Meridian.Tests.FinancialOperations.Banking;

public sealed partial class BankingServiceContractTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CompanyListing_MatchesServiceContract(bool postgresService)
        => AssertCompanyScopeAsync(postgresService
            ? new PostgresBankingService(new TestBankingStore())
            : new InMemoryBankingService());

    /// <summary>A company lists its own pending payments, whole and oldest first, and nobody else's.</summary>
    internal static async Task AssertCompanyScopeAsync(IBankingService service)
    {
        async Task<PendingPaymentDto> Start(string? tenant, string? company)
        {
            var payment = await service.InitiatePaymentAsync(Guid.NewGuid(),
                new InitiatePaymentRequest(125m, new DateOnly(2026, 2, 1), "source", null, "USD")
                {
                    BoundTenantId = tenant,
                    BoundCompanyId = company,
                    BoundInitiatedBy = "maker"
                });
            await Task.Delay(2); // Distinct start times, so the order is decided by them.
            return payment;
        }

        async Task<Guid[]> Listed(string tenant, string company)
            => (await service.GetPendingPaymentsForCompanyAsync(tenant, company)).Payments.Select(payment => payment.PendingPaymentId).ToArray();

        var first = await Start("tenant-a", "company-a");
        var second = await Start(" Tenant-A ", "COMPANY-A");
        var approved = await Start("tenant-a", "company-a");
        var rejected = await Start("tenant-a", "company-a");
        var sibling = await Start("tenant-a", "company-b");
        var other = await Start("tenant-b", "company-a");
        await service.ApprovePaymentAsync(approved.PendingPaymentId, new ApprovePaymentRequest("reviewed", "checker"));
        await service.RejectPaymentAsync(rejected.PendingPaymentId, new RejectPaymentRequest("refused", "checker"));

        (await Listed("tenant-a", "company-a")).Should().Equal(first.PendingPaymentId, second.PendingPaymentId);
        (await Listed(" TENANT-A ", "Company-A ")).Should().Equal(first.PendingPaymentId, second.PendingPaymentId);
        (await Listed("tenant-a", "company-b")).Should().Equal(sibling.PendingPaymentId);
        (await Listed("tenant-b", "company-a")).Should().Equal(other.PendingPaymentId);
        (await Listed("tenant-b", "company-b")).Should().BeEmpty();
        (await service.GetPendingPaymentsForCompanyAsync("tenant-a", "company-a")).HasUnattributed.Should().BeFalse();

        var unowned = await Start(null, null);
        var afterUnowned = await service.GetPendingPaymentsForCompanyAsync("tenant-a", "company-a");
        afterUnowned.HasUnattributed.Should().BeTrue();
        afterUnowned.Payments.Should().NotContain(payment => payment.PendingPaymentId == unowned.PendingPaymentId);
        await service.RejectPaymentAsync(unowned.PendingPaymentId, new RejectPaymentRequest("refused", "checker"));
        (await service.GetPendingPaymentsForCompanyAsync("tenant-a", "company-a")).HasUnattributed.Should().BeFalse("a decided payment is not waiting");

        foreach (var (tenant, company) in new[] { ("", "company-a"), ("tenant-a", " "), ("all", "company-a"), ("tenant-a", "ALL") })
        {
            var read = () => service.GetPendingPaymentsForCompanyAsync(tenant, company);
            await read.Should().ThrowAsync<ArgumentException>("an unscoped read must never return every company's payments");
        }
    }
}
