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
    public async Task SyncBalances_FilesByTheReadDateAndKeepsTheInstitutionsTimeBesideIt()
    {
        var updatedAt = new DateTimeOffset(2026, 5, 29, 22, 30, 0, TimeSpan.FromHours(-4));

        var (account, snapshot) = await SyncBalanceAsync(updatedAt);

        var readDate = new DateOnly(2026, 5, 31);
        snapshot.AsOfDate.Should().Be(readDate, "the bank's own time does not move the balance to another day");
        snapshot.ProviderBalanceAt.Should().Be(updatedAt);
        snapshot.FetchedAt.Should().Be(BalanceReadAt);
        var batchId = Guid.NewGuid();
        var statement = new BankStatementLineDto(Guid.NewGuid(), batchId, account.AccountId, readDate, readDate, 1m, "USD",
            "Deposit", "Synthetic", null, 1250m, LineSequence: 1, StatementAsOfDate: readDate);
        var review = BankBalanceEvidence.Build(account, snapshot with { Source = "PlaidCurrentDepositV1" }, [statement], readDate);
        review.ObservationStatus.Should().Be("Stale", "reading an old balance today does not make it current");
        (review.Observation!.Date, review.Observation.ProviderBalanceAt, review.Observation.FetchedAt)
            .Should().Be((readDate, updatedAt, BalanceReadAt));
        review.Difference.Should().Be(0.25m);
        review.ComparisonStatus.Should().Contain("the bank last updated it on 2026-05-30", "the bank's time is shown as a UTC date");
        BankBalanceEvidence.Build(account, snapshot with { ProviderBalanceAt = BalanceReadAt.AddHours(-1) }, [], readDate)
            .ObservationStatus.Should().Be("Current");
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
    public async Task SyncBalances_NewerReadDatedBeforeAStoredBalance_IsTheLatest()
    {
        var fixture = await PlaidFixture.CreateAsync();
        var accountId = await LinkBankAccountAsync(fixture);
        var firstRead = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        var bankTime = new DateTimeOffset(2026, 12, 23, 21, 0, 0, TimeSpan.Zero);

        await SyncReadAsync(fixture, 100m, firstRead, institutionTime: null);
        await SyncReadAsync(fixture, 80m, firstRead.AddDays(1), bankTime);

        var latest = await fixture.FundAccounts.GetLatestBalanceSnapshotAsync(accountId);
        (latest!.CashBalance, latest.AsOfDate, latest.ProviderBalanceAt, latest.FetchedAt)
            .Should().Be((80m, new DateOnly(2026, 12, 25), bankTime, firstRead.AddDays(1)));
        (await fixture.FundAccounts.GetBalanceHistoryAsync(accountId, toDate: new DateOnly(2026, 12, 24)))
            .Should().ContainSingle().Which.CashBalance.Should().Be(100m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyncBalances_SameAnswerReadAgainThatDay_AddsNoSecondBalance(bool bankGivesTime)
    {
        var fixture = await PlaidFixture.CreateAsync();
        var accountId = await LinkBankAccountAsync(fixture);
        DateTimeOffset? bankTime = bankGivesTime ? BalanceReadAt.AddDays(-2) : null;

        await SyncReadAsync(fixture, 100m, BalanceReadAt, bankTime);
        var repeat = await SyncReadAsync(fixture, 100m, BalanceReadAt.AddHours(1), bankTime);

        repeat.BalanceSnapshotsRecorded.Should().Be(1, "the balance is stored, so the repeated read is not a gap");
        (await fixture.FundAccounts.GetBalanceHistoryAsync(accountId)).Should().ContainSingle()
            .Which.FetchedAt.Should().Be(BalanceReadAt);

        // Another amount, another bank time, a return to the first amount, and another day are all new answers.
        await SyncReadAsync(fixture, 80m, BalanceReadAt.AddHours(2), bankTime);
        await SyncReadAsync(fixture, 80m, BalanceReadAt.AddHours(3), BalanceReadAt.AddHours(2));
        await SyncReadAsync(fixture, 100m, BalanceReadAt.AddHours(4), bankTime);
        await SyncReadAsync(fixture, 100m, BalanceReadAt.AddDays(1), bankTime);
        (await fixture.FundAccounts.GetBalanceHistoryAsync(accountId)).Select(snapshot => (snapshot.AsOfDate.Day, snapshot.CashBalance))
            .Should().Equal((1, 100m), (31, 100m), (31, 80m), (31, 80m), (31, 100m));
    }

    private static Task<PlaidSyncResult> SyncReadAsync(
        PlaidFixture fixture, decimal current, DateTimeOffset readAt, DateTimeOffset? institutionTime)
    {
        fixture.Client.NextBalances =
        [
            new PlaidBalanceDto("plaid-account-1", null, current, "USD", readAt, true)
            {
                AccountType = "depository",
                ProviderUpdatedAt = institutionTime
            }
        ];
        return fixture.Service.SyncItemAsync(new PlaidSyncRequest("item-1", SyncTransactions: false, SyncInvestments: false, SyncIdentity: false));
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
