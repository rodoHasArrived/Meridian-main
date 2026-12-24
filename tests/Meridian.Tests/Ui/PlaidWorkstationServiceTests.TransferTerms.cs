using FluentAssertions;
using Meridian.Contracts.Banking;
using Meridian.Contracts.Plaid;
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
