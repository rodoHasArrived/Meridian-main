using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Plaid;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class PlaidWorkstationServiceTests
{
    private static readonly DateTimeOffset BalanceReadAt = new(2026, 5, 31, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SyncBalances_UsesTheInstitutionsTimeAndKeepsTheReadTimeApart()
    {
        var updatedAt = new DateTimeOffset(2026, 5, 29, 22, 30, 0, TimeSpan.FromHours(-4));

        var (account, snapshot) = await SyncBalanceAsync(updatedAt);

        snapshot.AsOfDate.Should().Be(new DateOnly(2026, 5, 30), "the snapshot date is the institution's time in UTC");
        snapshot.ProviderBalanceAt.Should().Be(updatedAt);
        snapshot.FetchedAt.Should().Be(BalanceReadAt);
        var onReadDate = BankBalanceEvidence.Build(account, snapshot, [], new DateOnly(2026, 5, 31));
        onReadDate.ObservationStatus.Should().Be("Stale", "reading an old balance today does not make it current");
        onReadDate.Observation!.ProviderBalanceAt.Should().Be(updatedAt);
        BankBalanceEvidence.Build(account, snapshot, [], new DateOnly(2026, 5, 30)).ObservationStatus.Should().Be("Current");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyncBalances_WithoutABelievableInstitutionTime_LeavesTheAgeUnknown(bool futureTime)
    {
        var (account, snapshot) = await SyncBalanceAsync(futureTime ? BalanceReadAt.AddHours(1) : null);

        snapshot.AsOfDate.Should().Be(new DateOnly(2026, 5, 31));
        snapshot.ProviderBalanceAt.Should().BeNull();
        snapshot.FetchedAt.Should().Be(BalanceReadAt);
        BankBalanceEvidence.Build(account, snapshot, [], snapshot.AsOfDate).ObservationStatus.Should().Be("Age unknown");
        BankBalanceEvidence.Build(account, snapshot, [], snapshot.AsOfDate.AddDays(1)).ObservationStatus.Should().Be("Stale");
        // A balance somebody typed in is dated by them, not by a read.
        BankBalanceEvidence.Build(account, snapshot with { Source = "Manual" }, [], snapshot.AsOfDate).ObservationStatus.Should().Be("Current");
    }

    private static async Task<(AccountSummaryDto Account, AccountBalanceSnapshotDto Snapshot)> SyncBalanceAsync(DateTimeOffset? institutionTime)
    {
        var fixture = await PlaidFixture.CreateAsync();
        var accountId = await LinkBankAccountAsync(fixture);
        fixture.Client.NextBalances =
        [
            new PlaidBalanceDto("plaid-account-1", 1200m, 1250.25m, "USD", BalanceReadAt, true)
            {
                AccountType = "depository",
                ProviderUpdatedAt = institutionTime
            }
        ];
        await fixture.Service.SyncItemAsync(new PlaidSyncRequest("item-1", SyncTransactions: false, SyncInvestments: false, SyncIdentity: false));
        var snapshot = (await fixture.FundAccounts.GetBalanceHistoryAsync(accountId)).Should().ContainSingle().Which;
        return ((await fixture.FundAccounts.GetAccountAsync(accountId))!, snapshot);
    }
}
