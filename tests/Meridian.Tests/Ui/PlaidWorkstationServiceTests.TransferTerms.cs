using FluentAssertions;
using Meridian.Contracts.Banking;
using Meridian.Contracts.Plaid;
using Meridian.FinancialOperations.Banking;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class PlaidWorkstationServiceTests
{
    [Fact]
    public async Task CreateTransfer_LegacyApprovalWithoutDirectionOrAccount_IsRefusedWithRemediation()
    {
        var fixture = await LinkedTransferFixtureAsync();
        var paymentId = await ApprovedPaymentAsync(fixture, direction: null, accountId: null);

        var result = await fixture.Service.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId));

        result.Status.Should().Be(PlaidTransferStatusDto.Blocked);
        result.Message.Should().Contain("does not state a direction and an external bank account").And.Contain("Initiate a new payment");
        fixture.Client.AuthorizeCalls.Should().Be(0);
    }

    [Theory]
    [InlineData("debit", "plaid-account-1", "direction must match")]
    [InlineData("Credit", "plaid-account-1", "direction must match")]
    [InlineData("credit", "plaid-account-2", "external bank account named")]
    public async Task CreateTransfer_DifferentFromTheApproval_IsRefusedBeforeAuthorization(
        string direction, string accountId, string reason)
    {
        var fixture = await LinkedTransferFixtureAsync();
        var paymentId = await ApprovedPaymentAsync(fixture);

        var result = await fixture.Service.CreateSandboxTransferAsync(
            TransferRequest(fixture, paymentId) with { Direction = direction, PlaidAccountId = accountId });

        result.Status.Should().Be(PlaidTransferStatusDto.Blocked);
        result.Message.Should().Contain(reason);
        fixture.Client.AuthorizeCalls.Should().Be(0);
        fixture.Client.CreateCalls.Should().Be(0);
    }

    [Fact]
    public async Task CreateTransfer_RetainsTheApprovedDirectionAndAccount()
    {
        var fixture = await LinkedTransferFixtureAsync();
        var paymentId = await ApprovedPaymentAsync(fixture, PaymentDirection.Debit);

        var result = await fixture.Service.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId) with { Direction = "debit" });

        result.Status.Should().Be(PlaidTransferStatusDto.Created);
        (await fixture.Repository.GetTransfersForPaymentAsync(paymentId)).Should().HaveCount(2)
            .And.OnlyContain(record => record.Direction == "debit" && record.PlaidAccountId == "plaid-account-1");
    }

    [Fact]
    public async Task CreateTransfer_RetainedSubCentPayment_IsRefusedBeforeAuthorization()
    {
        var fixture = await LinkedTransferFixtureAsync();
        var paymentId = await ApprovedPaymentAsync(fixture);
        // Retained before initiation refused finer amounts; Plaid would be asked for 42.01.
        var service = ServiceWithPayment(fixture, (await fixture.Banking.GetPaymentAsync(paymentId))! with { Amount = 42.005m });

        var result = await service.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId) with { Amount = 42.005m });

        result.Status.Should().Be(PlaidTransferStatusDto.Blocked);
        result.Message.Should().Contain("more than two decimal places");
        fixture.Client.AuthorizeCalls.Should().Be(0);
    }

    [Fact]
    public async Task CreateTransfer_CompanyPaymentWithoutALedgerBook_IsRefusedBeforeAuthorization()
    {
        var fixture = await LinkedTransferFixtureAsync();
        var paymentId = await ApprovedPaymentAsync(fixture);
        var owned = (await fixture.Banking.GetPaymentAsync(paymentId))! with { TenantId = "tenant-a", CompanyId = "company-a" };
        var caller = new PlaidTransferCaller("tenant-a", "company-a");

        // Its approval never checked a shadow book, so it must not reach Plaid.
        var refused = await ServiceWithPayment(fixture, owned)
            .CreateSandboxTransferAsync(TransferRequest(fixture, paymentId), caller);

        refused.Status.Should().Be(PlaidTransferStatusDto.Blocked);
        refused.Message.Should().Contain("names no ledger book");
        fixture.Client.AuthorizeCalls.Should().Be(0);

        var sent = await ServiceWithPayment(fixture, owned with { LedgerBookId = Guid.NewGuid() })
            .CreateSandboxTransferAsync(TransferRequest(fixture, paymentId), caller);
        sent.Status.Should().Be(PlaidTransferStatusDto.Created);
    }

    /// <summary>A service that reads this payment, for retained payments initiation would not produce here.</summary>
    private static PlaidWorkstationService ServiceWithPayment(PlaidFixture fixture, PendingPaymentDto payment)
    {
        var banking = Substitute.For<IBankingService>();
        banking.GetPaymentAsync(payment.PendingPaymentId, Arg.Any<CancellationToken>()).Returns(payment);
        return new PlaidWorkstationService(
            fixture.Client,
            fixture.Repository,
            fixture.CredentialStore,
            PlaidOptions.Default with { EnableTransfers = true },
            NullLogger<PlaidWorkstationService>.Instance,
            fixture.FundAccounts,
            banking);
    }

    private static async Task<PlaidFixture> LinkedTransferFixtureAsync()
    {
        var fixture = await PlaidFixture.CreateAsync(enableTransfers: true);
        // A second account of the same entity, so only the approval tells the two apart.
        await fixture.Service.ExchangePublicTokenAsync(new PlaidPublicTokenExchangeRequest(
            "public-sandbox-token", "ins_1", "Plaid Test Bank",
            [
                new PlaidAccountLinkRequest("plaid-account-1", "Operating Cash", null, "6789", "depository", "checking", EntityId: fixture.EntityId),
                new PlaidAccountLinkRequest("plaid-account-2", "Reserve Cash", null, "4321", "depository", "savings", EntityId: fixture.EntityId)
            ],
            "operator"));
        await SyncIdentityAsync(fixture);
        return fixture;
    }
}
