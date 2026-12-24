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

    [Fact]
    public async Task SyncBalances_NewerReadDatedBeforeAStoredBalance_IsStillTheLatest()
    {
        var fixture = await PlaidFixture.CreateAsync();
        var accountId = await LinkBankAccountAsync(fixture);
        var firstRead = new DateTimeOffset(2026, 5, 24, 12, 0, 0, TimeSpan.Zero);
        var bankTime = new DateTimeOffset(2026, 5, 23, 21, 0, 0, TimeSpan.Zero);
        await SyncAsync(100m, firstRead, institutionTime: null);
        await SyncAsync(80m, firstRead.AddDays(1), bankTime);
        // Reading the same bank update again must not move it forward in time.
        await SyncAsync(80m, firstRead.AddDays(3), bankTime);

        var latest = await fixture.FundAccounts.GetLatestBalanceSnapshotAsync(accountId);
        (latest!.CashBalance, latest.AsOfDate, latest.ProviderBalanceAt, latest.FetchedAt)
            .Should().Be((80m, new DateOnly(2026, 5, 24), bankTime, firstRead.AddDays(3)));
        var history = await fixture.FundAccounts.GetBalanceHistoryAsync(accountId);
        history.Select(snapshot => (snapshot.CashBalance, snapshot.AsOfDate)).Should().Equal(
            (80m, new DateOnly(2026, 5, 24)), (80m, new DateOnly(2026, 5, 24)), (100m, new DateOnly(2026, 5, 24)));

        // The review still shows and ages the balance by the bank's own date.
        var account = await fixture.FundAccounts.GetAccountAsync(accountId);
        var review = BankBalanceEvidence.Build(account!, latest, [], new DateOnly(2026, 5, 24));
        (review.ObservationStatus, review.Observation!.Date, review.Observation.ProviderBalanceAt)
            .Should().Be(("Stale", new DateOnly(2026, 5, 23), bankTime));

        // Once the bank's date moves past the stored one, it is used as it is.
        await SyncAsync(70m, firstRead.AddDays(4), firstRead.AddDays(2));
        latest = await fixture.FundAccounts.GetLatestBalanceSnapshotAsync(accountId);
        (latest!.CashBalance, latest.AsOfDate).Should().Be((70m, new DateOnly(2026, 5, 26)));

        async Task SyncAsync(decimal current, DateTimeOffset readAt, DateTimeOffset? institutionTime)
        {
            fixture.Client.NextBalances =
            [
                new PlaidBalanceDto("plaid-account-1", null, current, "USD", readAt, true)
                {
                    AccountType = "depository",
                    ProviderUpdatedAt = institutionTime
                }
            ];
            await fixture.Service.SyncItemAsync(new PlaidSyncRequest("item-1", SyncTransactions: false, SyncInvestments: false, SyncIdentity: false));
        }
    }

    [Fact]
    public async Task SyncBalances_StoredBalanceDatedAfterTheRead_DoesNotMoveTheReadIntoTheFuture()
    {
        var fixture = await PlaidFixture.CreateAsync();
        var accountId = await LinkBankAccountAsync(fixture);
        await fixture.FundAccounts.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
            accountId, new DateOnly(2026, 6, 30), "USD", 500m, "Manual", "operator"));
        fixture.Client.NextBalances =
        [
            new PlaidBalanceDto("plaid-account-1", null, 80m, "USD", BalanceReadAt, true)
            {
                AccountType = "depository",
                ProviderUpdatedAt = BalanceReadAt.AddDays(-1)
            }
        ];

        await fixture.Service.SyncItemAsync(new PlaidSyncRequest("item-1", SyncTransactions: false, SyncInvestments: false, SyncIdentity: false));

        (await fixture.FundAccounts.GetBalanceHistoryAsync(accountId)).Single(snapshot => snapshot.CashBalance == 80m)
            .AsOfDate.Should().Be(new DateOnly(2026, 5, 30));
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
