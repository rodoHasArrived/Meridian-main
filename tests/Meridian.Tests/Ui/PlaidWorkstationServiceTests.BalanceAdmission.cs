using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Plaid;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class PlaidWorkstationServiceTests
{
    [Fact]
    public async Task SyncItem_CaseDistinctRetainedAccountIds_OnlyRecordsTheExactMatch()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var fixture = await PlaidFixture.CreateAsync();
        var asOf = new DateTimeOffset(2026, 5, 31, 12, 0, 0, TimeSpan.Zero);
        var firstAccount = await fixture.FundAccounts.CreateAccountAsync(new CreateAccountRequest(
            Guid.NewGuid(), AccountTypeDto.Bank, "BANK-A", "First bank account", "USD", asOf, "test",
            EntityId: fixture.EntityId));
        var secondAccount = await fixture.FundAccounts.CreateAccountAsync(new CreateAccountRequest(
            Guid.NewGuid(), AccountTypeDto.Bank, "BANK-B", "Second bank account", "USD", asOf, "test",
            EntityId: fixture.EntityId));
        firstAccount.AccountId.Should().NotBe(secondAccount.AccountId);

        await fixture.Service.ExchangePublicTokenAsync(new PlaidPublicTokenExchangeRequest(
            "public-sandbox-token", "ins_1", "Plaid Test Bank",
            [
                new PlaidAccountLinkRequest("bank-A", "First bank account", null, "1111", "depository", "checking",
                    MeridianAccountId: firstAccount.AccountId, EntityId: fixture.EntityId),
                new PlaidAccountLinkRequest("bank-a", "Second bank account", null, "2222", "depository", "checking",
                    MeridianAccountId: secondAccount.AccountId, EntityId: fixture.EntityId)
            ], "operator"), timeout.Token);
        var retained = await fixture.Repository.ListAccountsAsync("item-1", timeout.Token);
        retained.Select(account => account.PlaidAccountId).Should().BeEquivalentTo("bank-A", "bank-a");
        fixture.Client.NextBalances = [new PlaidBalanceDto("bank-A", 1200m, 1250.25m, "USD", asOf, true) { AccountType = "depository" }];
        var request = new PlaidSyncRequest("item-1", SyncTransactions: false, SyncInvestments: false,
            SyncIdentity: false, RequestedBy: "operator");

        var sync = await fixture.Service.SyncItemAsync(request, timeout.Token);
        sync.BalanceSnapshotsRecorded.Should().Be(1);
        sync.BalanceOutcomes.Should().BeEquivalentTo(new PlaidBalanceOutcomeDto[]
        {
            new(firstAccount.AccountId, PlaidBalanceOutcomeStatusDto.Recorded),
            new(secondAccount.AccountId, PlaidBalanceOutcomeStatusDto.NoObservation)
        });
        (await fixture.FundAccounts.GetBalanceHistoryAsync(firstAccount.AccountId, ct: timeout.Token)).Should().ContainSingle()
            .Which.CashBalance.Should().Be(1250.25m);
        (await fixture.FundAccounts.GetBalanceHistoryAsync(secondAccount.AccountId, ct: timeout.Token)).Should().BeEmpty();
    }
}
