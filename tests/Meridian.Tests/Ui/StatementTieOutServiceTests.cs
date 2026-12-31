using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Reconciliation;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

/// <summary>
/// An account checked against its accepted month-end statement. A match needs a separate record that agrees;
/// a recorded difference stays open until the same date is checked again and agrees.
/// </summary>
public sealed class StatementTieOutServiceTests
{
    private static readonly DateOnly MonthEnd = new(2026, 11, 30);
    private const string Sync = "brokerage-sync:synthetic:disjoint-components-v2";

    [Fact]
    public async Task AgreeingCashAndQuantities_Match_AndAPriceDifferenceIsOnlyANote()
    {
        var account = await Account.CreateAsync();
        await account.SyncAsync(100m, 510m, ("ABC B", 10m), ("XYZ", -2m));
        await account.StatementAsync(100m, ("ABC.B", 10m, 560m), ("XYZ", -2m, -60m));

        var review = (await account.Service.ReviewAsync(account.Id, null))!;

        review.Status.Should().Be(StatementTieOutStatus.Matches);
        review.StatementDate.Should().Be(MonthEnd, "the latest accepted statement is the default");
        review.StatementDates.Should().Equal(new StatementTieOutDateDto(MonthEnd, HasSeparateBalance: true));
        review.Rows.Select(row => (row.Name, row.Recorded, row.Stated, row.Result)).Should().Equal(
            ("Cash", 100m, 100m, StatementTieOutRowResult.Matches),
            ("ABC.B", 10m, 10m, StatementTieOutRowResult.Matches),
            ("XYZ", -2m, -2m, StatementTieOutRowResult.Matches));
        review.Notes.Should().Contain(note => note.Contains("510.00 USD") && note.Contains("500.00 USD"));
        review.LastRecorded.Should().BeNull();
        (await account.Accounts.GetReconciliationRunsAsync(account.Id)).Should().BeEmpty("a review records nothing");

        var recorded = (await account.Service.RecordAsync(account.Id, MonthEnd, "owner"))!;
        recorded.LastRecorded!.Status.Should().Be(StatementTieOutStatus.Matches);
        recorded.LastRecorded.RecordedBy.Should().Be("owner");
        (await account.Accounts.GetReconciliationRunsAsync(account.Id)).Should().ContainSingle().Which.Status.Should().Be("Matched");
    }

    [Fact]
    public async Task OptionsAndBonds_AreTheSamePosition_HoweverEachSideWritesThem()
    {
        var account = await Account.CreateAsync();
        await account.SyncAsync(100m, 1_000m, ("XYZ270115C00150000", -2m), ("US0378331005", 1_000m));
        await account.StatementAsync(100m, ("XYZ   270115C00150000", -2m, -400m), ("037833100", 1_000m, 1_400m));

        var review = (await account.Service.ReviewAsync(account.Id, null))!;

        review.Status.Should().Be(StatementTieOutStatus.Matches);
        review.Rows.Should().HaveCount(3).And.OnlyContain(row => row.Result == StatementTieOutRowResult.Matches);
    }

    [Fact]
    public async Task RecordedDifferences_StayOpenUntilTheSameDateAgrees()
    {
        var account = await Account.CreateAsync();
        await account.SyncAsync(100m, 500m, ("ABC", 10m), ("OLD", 1m));
        await account.StatementAsync(90m, ("ABC", 12m, 500m), ("NEW", 3m, 20m));

        var review = (await account.Service.RecordAsync(account.Id, MonthEnd, "owner"))!;

        review.Status.Should().Be(StatementTieOutStatus.Differences);
        review.Rows.Select(row => (row.Name, row.Difference)).Should().Equal(("Cash", 10m), ("ABC", -2m), ("NEW", -3m), ("OLD", 1m));
        (await account.OpenAsync()).Should().BeEquivalentTo("Statement:Cash", "Statement:Position:ABC", "Statement:Position:NEW", "Statement:Position:OLD");
        (await account.Accounts.GetOpenCashBreaksAsync(account.Id)).Should().ContainSingle().Which.BalanceVariance.Should().Be(10m);
        (await account.Accounts.GetOpenPositionBreaksAsync(account.Id)).Should().HaveCount(3);

        // A corrected sync drops OLD and a corrected statement drops NEW; both must settle at zero.
        await account.SyncAsync(90m, 500m, ("ABC", 12m));
        await account.StatementAsync(90m, ("ABC", 12m, 500m));
        (await account.Service.ReviewAsync(account.Id, MonthEnd))!.LastRecorded!.Status.Should().Be(StatementTieOutStatus.CheckAgain);

        (await account.Service.RecordAsync(account.Id, MonthEnd, "owner"))!.Status.Should().Be(StatementTieOutStatus.Matches);
        (await account.OpenAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task MissingStatement_AndStatementAlone_AreNeitherMatchesNorBreaks()
    {
        var account = await Account.CreateAsync();
        (await account.Service.ReviewAsync(account.Id, null))!.StatementDate.Should().BeNull();
        await account.SyncAsync(100m, 0m);

        var missing = (await account.Service.RecordAsync(account.Id, MonthEnd, "owner"))!;
        missing.Status.Should().Be(StatementTieOutStatus.StatementMissing);
        missing.LastRecorded!.Status.Should().Be(StatementTieOutStatus.StatementMissing);
        missing.Rows.Should().BeEmpty();

        var imported = await Account.CreateAsync();
        await imported.StatementAsync(100m, ("ABC", 1m, 10m));
        var alone = (await imported.Service.RecordAsync(imported.Id, MonthEnd, "owner"))!;
        alone.Status.Should().Be(StatementTieOutStatus.NothingToCompare);
        alone.StatementDates.Should().ContainSingle().Which.HasSeparateBalance.Should().BeFalse();

        (await account.OpenAsync()).Concat(await imported.OpenAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(500, StatementTieOutStatus.Matches)]
    [InlineData(480, StatementTieOutStatus.Differences)]
    public async Task WithoutRetainedPositions_TheValueIsComparedInstead(int recorded, StatementTieOutStatus expected)
    {
        var account = await Account.CreateAsync();
        await account.BalanceAsync(100m, recorded, "custodian", "manual");
        await account.StatementAsync(100m, ("ABC", 10m, 500m));

        var review = (await account.Service.ReviewAsync(account.Id, MonthEnd))!;

        review.Status.Should().Be(expected);
        review.Rows.Should().HaveCount(2).And.Contain(row => row.Id == StatementTieOut.SecuritiesValue);
    }

    [Fact]
    public async Task UncertifiedPositionList_DoesNotTurnAnAbsentPositionIntoABreak()
    {
        var account = await Account.CreateAsync(complete: false);
        await account.SyncAsync(100m, 500m, ("ABC", 10m));
        await account.StatementAsync(100m, ("ABC", 10m, 480m), ("NEW", 1m, 20m));

        var review = (await account.Service.RecordAsync(account.Id, MonthEnd, "owner"))!;

        review.Status.Should().Be(StatementTieOutStatus.Incomplete);
        review.LastRecorded!.Status.Should().Be(StatementTieOutStatus.Incomplete);
        review.Rows.Single(row => row.Name == "NEW").Recorded.Should().BeNull();
        (await account.OpenAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task AnotherCurrency_OrAFutureDate_IsNotCompared()
    {
        var account = await Account.CreateAsync();
        await account.BalanceAsync(100m, 0m, Sync, "EXT", "EUR");
        await account.StatementAsync(100m, ("ABC", 1m, 10m));

        (await account.Service.ReviewAsync(account.Id, MonthEnd))!.Status.Should().Be(StatementTieOutStatus.Incomplete);
        await FluentActions.Awaiting(() => account.Service.RecordAsync(account.Id, DateOnly.MaxValue, "owner"))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await account.Service.ReviewAsync(Guid.NewGuid(), MonthEnd)).Should().BeNull();
    }

    [Fact]
    public async Task AcceptedReadOnlyBalance_IsCheckedAgainstTheStatement_WithItsPositions()
    {
        var account = await Account.CreateAsync();
        await account.StatementAsync(100m, ("ABC", 10m, 500m));
        await account.BalanceAsync(1m, 1m, "manual", "typed");
        // Accepted last, so it is the current balance; the statement for the date is still found.
        await account.ObserveAsync(100m, 500m, ("ABC", 9m));

        var review = (await account.Service.ReviewAsync(account.Id, null))!;

        review.Status.Should().Be(StatementTieOutStatus.Differences);
        review.Rows.Select(row => (row.Name, row.Difference)).Should().Equal(("Cash", 0m), ("ABC", -1m));
    }

    private sealed class Account
    {
        private readonly bool _complete;
        private RecordedPositions? _synced;
        private int _revision;
        private Guid? _batch;

        private Account(bool complete)
        {
            _complete = complete;
            Service = new StatementTieOutService(Accounts, (_, _, _) => Task.FromResult(_synced));
        }

        public Guid Id { get; } = Guid.NewGuid();
        public InMemoryFundAccountService Accounts { get; } = new();
        public StatementTieOutService Service { get; }

        public static async Task<Account> CreateAsync(bool complete = true)
        {
            var account = new Account(complete);
            await account.Accounts.CreateAccountAsync(new(account.Id, AccountTypeDto.Brokerage, "ACC", "Synthetic account", "USD",
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "test"));
            return account;
        }

        public Task BalanceAsync(decimal cash, decimal securities, string source, string reference, string currency = "USD")
            => Accounts.RecordBalanceSnapshotAsync(new(Id, MonthEnd, currency, cash, source, SecuritiesMarketValue: securities, ExternalReference: reference));

        public Task SyncAsync(decimal cash, decimal securities, params (string Symbol, decimal Quantity)[] positions)
        {
            _synced = new([.. positions.Select(row => new RecordedPosition(row.Symbol, row.Quantity))], _complete,
                new DateTimeOffset(MonthEnd, new TimeOnly(21, 30), TimeSpan.Zero));
            return BalanceAsync(cash, securities, Sync, "EXT");
        }

        public async Task ObserveAsync(decimal cash, decimal securities, params (string Symbol, decimal Quantity)[] positions)
        {
            _synced = new([.. positions.Select(row => new RecordedPosition(row.Symbol, row.Quantity))], _complete,
                new DateTimeOffset(MonthEnd, new TimeOnly(21, 30), TimeSpan.Zero));
            await BalanceAsync(cash, securities, ObservedBalanceSource.For("synthetic"), new string('a', 64));
        }

        public async Task StatementAsync(decimal cash, params (string Symbol, decimal Quantity, decimal Value)[] lines)
        {
            var (batch, import) = (Guid.NewGuid(), $"import-{++_revision}");
            await Accounts.IngestCustodianStatementAsync(new(batch, Id, MonthEnd, "Synthetic", "test", null,
                [.. lines.Select(line => new CustodianPositionLineDto(Guid.NewGuid(), batch, Id, MonthEnd, line.Symbol, "Symbol",
                    line.Quantity, line.Value, "USD", null, null, line.Quantity < 0m))],
                "test", Authority: new(_revision, StatementBalanceSource.EvidenceFor(import), new string('a', 64), SupersedesBatchId: _batch)));
            _batch = batch;
            await BalanceAsync(cash, lines.Sum(line => line.Value), StatementBalanceSource.For("csv-mapped"), import);
        }

        public async Task<string[]> OpenAsync()
            => [.. (await Accounts.GetReconciliationResultsForAccountsAsync([Id], openOnly: true)).Select(result => result.CheckLabel)];
    }
}
