using FluentAssertions;
using Meridian.Application.FundStructure;
using Meridian.Application.Integrations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Contracts;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

/// <summary>
/// A household total is only as good as the list of accounts behind it. These scenarios pin that every
/// account is listed once with its inclusion state, and that nothing drops out or counts twice silently.
/// </summary>
public sealed partial class FamilyOfficeAccountCoverageTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 12, 28);

    [Fact]
    public async Task EveryAccount_IsListedOnceWithItsState()
    {
        var household = await Household.CreateAsync();
        var current = await household.AddAsync("Current", 100m, 400m);
        var boundary = await household.AddAsync("Boundary", 10m, 0m, Today.AddDays(-2));
        var stale = await household.AddAsync("Stale", 20m, 0m, Today.AddDays(-3));
        var cashOnly = await household.AddAsync("Cash only", 5m, null, Today.AddDays(-3));
        var euro = await household.AddAsync("Euro", 50m, 0m, currency: "EUR");
        var missing = await household.AddAsync("Missing");
        var comparison = await household.AddAsync("Comparison");
        var unassigned = await household.AddAsync("Unassigned", 1_000m, 0m, linked: false);

        var overview = await household.ReadAsync(Brokerage(comparison, compared: true));

        var coverage = overview.AccountCoverage!;
        coverage.Should().HaveCount(8);
        State(coverage, current).Should().Be((FamilyAccountCoverageStates.Included, true, false));
        State(coverage, boundary).Should().Be((FamilyAccountCoverageStates.Included, true, false));
        State(coverage, stale).Should().Be((FamilyAccountCoverageStates.Stale, true, true));
        State(coverage, cashOnly).Should().Be((FamilyAccountCoverageStates.CashOnly, true, true));
        State(coverage, euro).Should().Be((FamilyAccountCoverageStates.OtherCurrency, false, false));
        State(coverage, missing).Should().Be((FamilyAccountCoverageStates.Missing, false, false));
        State(coverage, comparison).Should().Be((FamilyAccountCoverageStates.ComparisonOnly, false, false));
        State(coverage, unassigned).Should().Be((FamilyAccountCoverageStates.Unassigned, false, false));

        coverage.Select(row => row.AccountId).Should().OnlyHaveUniqueItems();

        // 100 + 400 + 10 + 20 + 5: old balances stay in the total, flagged.
        overview.BalanceSheet.NetWorth.Should().Be(535m);
        var missingRow = Row(coverage, missing);
        missingRow.AsOfDate.Should().BeNull("today's date would claim a balance nobody recorded");
        missingRow.SourceSystem.Should().BeNull();
        missingRow.NextAction.Should().NotBeNullOrWhiteSpace();
        Row(coverage, current).Reason.Should().BeNull();
        overview.Readiness.Blockers.Should().Contain(text => text.StartsWith("1 account(s) are not linked to any client"));
    }

    [Fact]
    public async Task PossibleDuplicateLinks_LeaveTheTotalUntilResolved()
    {
        var household = await Household.CreateAsync();
        var kept = await household.AddAsync("Kept", 100m, 300m);
        var first = await household.AddAsync("First", 50m, 950m);
        var second = await household.AddAsync("Second", 50m, 950m);

        var overview = await household.ReadAsync(Brokerage(first, duplicate: true), Brokerage(second, duplicate: true));

        overview.BalanceSheet.NetWorth.Should().Be(400m, "one holding seen through two links must not become 2,000");
        overview.BalanceSheet.EvidenceCompleteness.Should().Be("Partial");
        overview.AccountCoverage!.Where(row => row.State == FamilyAccountCoverageStates.DuplicateLink)
            .Select(row => row.AccountId).Should().BeEquivalentTo(first.ToString("D"), second.ToString("D"));
        overview.AccountCoverage!.Count(row => row.IsInTotal).Should().Be(1);
        overview.PublicAssets.Single(asset => asset.AccountId == kept.ToString("D")).PercentOfNetWorth.Should().Be(75m);
        overview.PublicAssets.Single(asset => asset.AccountId == first.ToString("D")).PercentOfNetWorth
            .Should().BeNull("a value outside the total has no share of it");
        overview.Readiness.Blockers.Should().Contain(text => text.StartsWith("2 account(s) may be linked to the same"));

        // Correcting the link restores the account without any new balance.
        (await household.ReadAsync(Brokerage(first), Brokerage(second))).BalanceSheet.NetWorth.Should().Be(2_400m);
    }

    [Fact]
    public async Task UnreadableBrokerageLinks_KeepTheTotalButSayDuplicatesWereNotChecked()
    {
        var household = await Household.CreateAsync();
        await household.AddAsync("Current", 100m, 0m);

        var overview = await household.ReadAsync((_, _) => throw new InvalidDataException("bad link"));

        overview.BalanceSheet.NetWorth.Should().Be(100m);
        overview.BalanceSheet.EvidenceCompleteness.Should().Be("Partial");
        overview.Readiness.Blockers.Should().Contain(text => text.Contains("duplicate accounts were not checked"));
    }

    [Fact]
    public async Task BrokerageRead_IsLimitedToHouseholdAccounts()
    {
        var household = await Household.CreateAsync();
        var linked = await household.AddAsync("Linked", 100m, 0m);
        await household.AddAsync("Unassigned", 100m, 0m, linked: false);
        IReadOnlySet<Guid>? asked = null;

        await household.ReadAsync((ids, _) =>
        {
            asked = ids;
            return Task.FromResult(Synced([]));
        });

        asked.Should().BeEquivalentTo([linked]);
    }

    [Fact]
    public async Task IndividualInvestor_HasAHouseholdView_AndAnotherClientsAccountsAreNotDisclosed()
    {
        var household = await Household.CreateAsync(ClientSegmentKind.IndividualInvestor);
        var own = await household.AddAsync("Own", 100m, 0m);
        (await household.ReadAsync()).AccountCoverage!.Should().ContainSingle().Which.AccountId.Should().Be(own.ToString("D"));

        // A sole family office remains the default beside an individual client.
        var office = await household.AddClientAsync("Office", ClientSegmentKind.FamilyOffice);
        var defaulted = await household.ReadAsync();
        defaulted.FamilyOfficeId.Should().Be(office.ToString("D"));
        defaulted.AvailableClients.Should().HaveCount(2);
        defaulted.AccountCoverage.Should().BeEmpty("the account belongs to the other client, so it is neither missing nor unassigned here");
        defaulted.Readiness.Blockers.Should().NotContain(text => text.Contains("not linked to any client"));
    }

    [Fact]
    public async Task PaperAccounts_AreListedButNeverCounted()
    {
        var household = await Household.CreateAsync();
        var real = await household.AddAsync("Real", 100m, 300m);
        var paper = await household.AddAsync("Paper", 90_000m, 10_000m, asOf: Today.AddDays(-30));
        await household.AddAsync("Paper without a balance");

        var overview = await household.ReadAsync(Brokerage(real) with { Environment = "live" }, Brokerage(paper) with { Environment = " Paper " });

        overview.BalanceSheet.NetWorth.Should().Be(400m);
        overview.BalanceSheet.AsOfDate.Should().Be(Today);
        State(overview.AccountCoverage!, paper).Should().Be((FamilyAccountCoverageStates.Paper, false, false));
        Row(overview.AccountCoverage!, paper).NextAction.Should().BeNull();
        overview.Readiness.Blockers.Should().NotContain(text => text.Contains("stale"));
    }

    [Theory]
    [InlineData("statement:ib-flex-statement", 35, false)]
    [InlineData("statement:ib-flex-statement", 36, true)]
    [InlineData("brokerage-sync:synthetic", 2, false)]
    [InlineData("brokerage-sync:synthetic", 3, true)]
    public async Task StatementBalances_StayCurrentForTheirMonth(string source, int age, bool stale)
    {
        var household = await Household.CreateAsync();
        var id = await household.AddAsync("Account", 100m, 300m, asOf: Today.AddDays(-age), source: source);

        var overview = await household.ReadAsync();

        Row(overview.AccountCoverage!, id).IsStale.Should().Be(stale);
        overview.BalanceSheet.NetWorth.Should().Be(400m, "a stale balance is flagged, not dropped");
    }

    [Fact]
    public async Task SyncedPositions_ReplaceTheSingleLine_AndAddUpToTheAccount()
    {
        var household = await Household.CreateAsync();
        var id = await household.AddAsync("Synced", 100m, 300m);
        var synced = Brokerage(id) with { ExternalAccountId = "statement-Synced", Cash = 100m, Equity = 400m };

        var assets = (await household.ReadAsync(synced, Position(id, "ABC", 10m, 350m, 50m), Position(id, "XYZ", -1m, -50m))).PublicAssets;

        assets.Select(row => (row.Symbol, row.Quantity, row.MarketValue, row.CostBasis, row.PercentOfNetWorth, row.AssetClass)).Should().Equal(
            ("ABC", 10m, 350m, 300m, 87.5m, "Equity"),
            ("XYZ", -1m, -50m, null, -12.5m, "Equity"));
        assets.Select(static row => row.AssetId).Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData(299.98, "USD", false)] // a cent for each of the two positions is rounding
    [InlineData(290d, "USD", true)]
    [InlineData(310d, "USD", true)]
    [InlineData(300d, "EUR", true)]
    [InlineData(null, "USD", true)]
    public async Task PositionsThatDoNotAddUp_LeaveTheDifferenceOnItsOwnLine(double? value, string currency, bool differs)
    {
        var household = await Household.CreateAsync();
        var id = await household.AddAsync("Synced", 100m, 300m);
        var synced = Brokerage(id) with { ExternalAccountId = "statement-Synced", Cash = 100m, Equity = 400m };

        // The same symbol twice, as two lots, must stay two lines.
        var overview = await household.ReadAsync(synced, Position(id, "ABC", 10m, (decimal?)value, currency: currency), Position(id, "ABC", 0m, 0m));

        var difference = overview.PublicAssets.Where(row => row.AssetClass == FamilyOfficeReadService.UnmatchedValueClass).ToArray();
        difference.Should().HaveCount(differs ? 1 : 0);
        if (differs)
        {
            overview.PublicAssets.Where(row => row.Currency == "USD").Sum(row => row.MarketValue ?? 0m).Should().Be(300m);
            difference[0].EvidenceCompleteness.Should().Be("Partial");
        }

        overview.PublicAssets.Count(row => row.Symbol == "ABC").Should().Be(2);
        overview.PublicAssets.Select(static row => row.AssetId).Should().OnlyHaveUniqueItems();
        overview.Readiness.Blockers.Any(text => text.Contains("do not add up")).Should().Be(differs);
        overview.BalanceSheet.NetWorth.Should().Be(400m, "position detail never changes the total");
    }

    [Theory]
    [InlineData("other-account", 400, false)]
    [InlineData("statement-Synced", 401, false)]
    [InlineData("statement-Synced", 400, true)]
    public async Task PositionsOfAnotherBalance_AreNotUsed(string external, int equity, bool compared)
    {
        var household = await Household.CreateAsync();
        var id = await household.AddAsync("Synced", 100m, 300m);
        var synced = Brokerage(id, compared: compared) with { ExternalAccountId = external, Cash = 100m, Equity = equity };

        var asset = (await household.ReadAsync(synced, Position(id, "ABC", 10m, 300m))).PublicAssets.Should().ContainSingle().Subject;

        asset.Should().BeEquivalentTo(new { AssetClass = "MarketableSecurities", MarketValue = 300m });
    }

    [Fact]
    public async Task PaperPositions_AreListedWithoutAShareOrAWarning()
    {
        var household = await Household.CreateAsync();
        await household.AddAsync("Real", 100m, 0m);
        var paper = await household.AddAsync("Paper", 100m, 300m);
        var synced = Brokerage(paper) with { ExternalAccountId = "statement-Paper", Environment = "paper", Cash = 100m, Equity = 400m };

        var overview = await household.ReadAsync(synced, Position(paper, "ABC", 10m, 250m));

        overview.PublicAssets.Should().HaveCount(2).And.OnlyContain(row => row.PercentOfNetWorth == null);
        overview.Readiness.Blockers.Should().NotContain(text => text.Contains("do not add up"));
        overview.BalanceSheet.NetWorth.Should().Be(100m);
    }

    [Fact]
    public async Task AcceptedStatementPositions_AreListedOnlyWithTheirOwnBalance()
    {
        var household = await Household.CreateAsync();
        var id = await household.AddAsync("Imported");
        var source = StatementBalanceSource.For("csv-mapped");
        await household.IngestAsync(id, "import-1", ("ABC", 10m, 250m), ("XYZ", -2m, -60m));
        await household.RecordAsync(id, 100m, 190m, source, "import-1");

        var overview = await household.ReadAsync();
        var assets = overview.PublicAssets;
        assets.Select(row => (row.Symbol, row.Quantity, row.MarketValue, row.SourceSystem)).Should().Equal(
            ("ABC", 10m, 250m, source), ("XYZ", -2m, -60m, source));
        assets.Should().OnlyContain(row => row.CostBasis == null && row.EvidenceCompleteness == overview.Accounts[0].EvidenceCompleteness);

        // A later balance from another import must not borrow these lines.
        await household.RecordAsync(id, 100m, 500m, source, "import-2");
        (await household.ReadAsync()).PublicAssets.Should().ContainSingle().Which.AssetClass.Should().Be("MarketableSecurities");
    }

    [Fact]
    public async Task AccruedInterest_IsInNetWorth_AndListedBesideTheValue()
    {
        var household = await Household.CreateAsync();
        var id = await household.AddAsync("Bonds");
        var source = StatementBalanceSource.For("csv-mapped");
        await household.IngestAsync(id, "import-1", accrued: 12.5m, ("037833100", 1_000m, 990m));
        await household.RecordAsync(id, 100m, 990m, source, "import-1", accrued: 12.5m);

        var overview = await household.ReadAsync();

        overview.BalanceSheet.NetWorth.Should().Be(1_102.5m);
        var line = overview.PublicAssets.Should().ContainSingle("the interest is not an unexplained difference").Which;
        (line.MarketValue, line.AccruedInterest).Should().Be((990m, 12.5m));
    }

    [Fact]
    public async Task ReconciliationStatus_RestsOnTheDeclaredStatementDate()
    {
        var household = await Household.CreateAsync();
        var id = await household.AddAsync("Checked", 100m, 0m);
        Row((await household.ReadAsync()).AccountCoverage!, id).StatementCheckStatus.Should().BeNull();

        async Task<FamilyAccountCoverageDto> CheckAsync(DateOnly date, decimal? recorded, decimal? stated)
        {
            await household.CheckAsync(id, date, recorded, stated);
            return Row((await household.ReadAsync()).AccountCoverage!, id);
        }

        var november = new DateOnly(2026, 11, 30);
        var matched = await CheckAsync(november, 100m, 100m);
        (matched.StatementCheckDate, matched.StatementCheckStatus, matched.ReconciliationStatus)
            .Should().Be((november, "Matches", "Reconciled"));

        // The run a sync makes compares nothing with a statement, so it must not hide the check.
        await household.ReconcileAsync(id, Today);
        Row((await household.ReadAsync()).AccountCoverage!, id).ReconciliationStatus.Should().Be("Reconciled");

        (await CheckAsync(Today, null, 100m)).ReconciliationStatus.Should().Be("NotReconciled");
        var october = new DateOnly(2026, 10, 31);
        (await CheckAsync(october, 100m, 90m)).ReconciliationStatus.Should().Be("OpenBreaks");
        (await CheckAsync(november, 100m, 100m)).ReconciliationStatus.Should().Be("OpenBreaks", "October still differs");
        (await CheckAsync(october, 90m, 90m)).ReconciliationStatus.Should().Be("Reconciled");
    }

    private static BrokerageHouseholdPositionDto Position(
        Guid id, string symbol, decimal quantity, decimal? value, decimal? gain = null, string currency = "USD")
        => new(id, "alpaca", "EXT", BrokerageAccountKindDto.Unknown, symbol, quantity, null, null, value, gain, "us_equity", null,
            Currency: currency,
            MarketValueAmount: WorkstationFinancialValueDto.FromDecimal(value, "MarketValue", currency),
            UnrealizedPnlValue: WorkstationFinancialValueDto.FromDecimal(gain, "UnrealizedPnl", currency));

    private static (string, bool, bool) State(IReadOnlyList<FamilyAccountCoverageDto> rows, Guid id)
        => (Row(rows, id).State, Row(rows, id).IsInTotal, Row(rows, id).IsStale);

    private static FamilyAccountCoverageDto Row(IReadOnlyList<FamilyAccountCoverageDto> rows, Guid id)
        => rows.Single(row => row.AccountId == id.ToString("D"));

    private static BrokerageHouseholdPortfolioDto Synced(
        IReadOnlyList<BrokerageHouseholdAccountDto> accounts, IReadOnlyList<BrokerageHouseholdPositionDto>? positions = null)
        => new("all", Now, [], accounts, positions ?? [], []);

    private static BrokerageHouseholdAccountDto Brokerage(Guid id, bool duplicate = false, bool compared = false)
        => new(id, "synthetic", "EXT", "Synthetic", BrokerageAccountKindDto.Unknown, WorkstationBrokerageSyncHealth.Healthy,
            0m, 0m, 0m, "USD", Now, 0, 0, [])
        { HasDuplicateLink = duplicate, ComparisonAsOf = compared ? Now : null };

    internal sealed class Household(InMemoryFundStructureService structure, InMemoryFundAccountService accounts, Guid business, Guid portfolio)
    {
        public static async Task<Household> CreateAsync(ClientSegmentKind segment = ClientSegmentKind.FamilyOffice)
        {
            var accounts = new InMemoryFundAccountService();
            var structure = new InMemoryFundStructureService(accounts);
            var (organization, business, client, portfolio) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var start = Now.AddYears(-1);
            await structure.CreateOrganizationAsync(new(organization, "ORG", "Office", "USD", start, "test"));
            await structure.CreateBusinessAsync(new(business, organization, BusinessKindDto.Hybrid, "BUS", "Office", "USD", start, "test"));
            await structure.CreateClientAsync(new(client, business, "CLI", "Household", "USD", start, "test", ClientSegmentKind: segment));
            await structure.CreateInvestmentPortfolioAsync(new(portfolio, business, "PORT", "Portfolio", "USD", start, "test", ClientId: client));
            return new Household(structure, accounts, business, portfolio);
        }

        public Task RecordAsync(Guid id, decimal cash, decimal securities, string source, string reference, decimal? accrued = null)
            => accounts.RecordBalanceSnapshotAsync(new(id, Today, "USD", cash, source, SecuritiesMarketValue: securities, AccruedInterest: accrued, ExternalReference: reference));

        public Task CheckAsync(Guid id, DateOnly date, decimal? recorded, decimal? stated)
            => accounts.RecordStatementTieOutAsync(new(id, date, "test", [new(StatementTieOut.Cash, "Cash", recorded, stated, "Synthetic")]));

        public Task ReconcileAsync(Guid id, DateOnly date) => accounts.ReconcileAccountAsync(new(id, date, "sync"));

        public Task IngestAsync(Guid id, string import, params (string Symbol, decimal Quantity, decimal Value)[] lines)
            => IngestAsync(id, import, null, lines);

        public Task IngestAsync(Guid id, string import, decimal? accrued, params (string Symbol, decimal Quantity, decimal Value)[] lines)
        {
            var batch = Guid.NewGuid();
            return accounts.IngestCustodianStatementAsync(new(batch, id, Today, "Synthetic", "test", null,
                [.. lines.Select(line => new CustodianPositionLineDto(Guid.NewGuid(), batch, id, Today, line.Symbol, "Symbol",
                    line.Quantity, line.Value, "USD", null, null, line.Quantity < 0m, AccruedInterest: accrued))],
                "test", Authority: new(1, StatementBalanceSource.EvidenceFor(import), new string('a', 64))));
        }

        public async Task<Guid> AddClientAsync(string name, ClientSegmentKind segment)
        {
            var id = Guid.NewGuid();
            await structure.CreateClientAsync(new(id, business, name, name, "USD", Now.AddYears(-1), "test", ClientSegmentKind: segment));
            return id;
        }

        public async Task<Guid> AddAsync(string name, decimal? cash = null, decimal? securities = null, DateOnly? asOf = null,
            string currency = "USD", bool linked = true, string source = "custodian",
            AccountTypeDto type = AccountTypeDto.Custody)
        {
            var id = Guid.NewGuid();
            await accounts.CreateAccountAsync(new(id, type, id.ToString("N")[..8], name, currency,
                Now.AddYears(-1), "test", PortfolioId: linked ? portfolio.ToString("D") : null));
            if (cash is { } amount)
                await accounts.RecordBalanceSnapshotAsync(new(id, asOf ?? Today, currency, amount, source,
                    SecuritiesMarketValue: securities, ExternalReference: $"statement-{name}"));
            return id;
        }

        public Task<FamilyOfficeOverviewDto> ReadAsync(params BrokerageHouseholdAccountDto[] brokerage)
            => ReadAsync((_, _) => Task.FromResult(Synced(brokerage)));

        public Task<FamilyOfficeOverviewDto> ReadAsync(BrokerageHouseholdAccountDto account, params BrokerageHouseholdPositionDto[] positions)
            => ReadAsync((_, _) => Task.FromResult(Synced([account], positions)));

        public Task<FamilyOfficeOverviewDto> ReadAsync(HouseholdBrokerageAccountReader reader)
            => new FamilyOfficeReadService(structure, accounts, timeProvider: new FixedTime(), brokerageAccounts: reader).GetOverviewAsync();

        public Task<FamilyOfficeOverviewDto> ReadObservedAsync(RecordedPositionReader positions, params BrokerageHouseholdAccountDto[] brokerage)
            => new FamilyOfficeReadService(structure, accounts, timeProvider: new FixedTime(),
                brokerageAccounts: (_, _) => Task.FromResult(Synced(brokerage)), observedPositions: positions).GetOverviewAsync();

        internal IFundAccountService Accounts => accounts;

        internal FamilyOfficeReadService ReturnsService(IAccountReturnHistorySource? history)
            => new(structure, accounts, timeProvider: new FixedTime(), returnHistory: history);

        public Task<FamilyReturnsDto?> ReturnsAsync(IAccountReturnHistorySource? history, Func<Guid, bool>? canRead = null)
            => ReturnsService(history).GetReturnsAsync(id => Task.FromResult(canRead?.Invoke(id) ?? true));
    }

    [Fact]
    public async Task AcceptedReadOnlyBalance_CountsWithItsOwnPositions_AndGoesStaleLikeASync()
    {
        var household = await Household.CreateAsync();
        var fresh = await household.AddAsync("Fresh", 40m, 60m, source: ObservedBalanceSource.For("synthetic"));
        var old = await household.AddAsync("Old", 5m, 0m, Today.AddDays(-3), source: ObservedBalanceSource.For("synthetic"));

        // A later, unaccepted read of the same account is on file and must not supply the detail.
        var overview = await household.ReadObservedAsync(
            (id, _, _) => Task.FromResult<RecordedPositions?>(id == fresh
                ? new([new("ABC", 2m) { Currency = "USD", MarketValue = 50m }, new("XYZ", 1m) { Currency = "USD" }], true, Now) : null),
            Brokerage(fresh, compared: true), Brokerage(old, compared: true));

        overview.BalanceSheet.NetWorth.Should().Be(105m);
        var coverage = overview.AccountCoverage!;
        State(coverage, fresh).Should().Be((FamilyAccountCoverageStates.Included, true, false));
        State(coverage, old).Should().Be((FamilyAccountCoverageStates.Stale, true, true));
        Row(coverage, old).NextAction.Should().Contain("accept the new read-only balance");
        var held = overview.PublicAssets.Where(asset => asset.AccountId == fresh.ToString("D")).ToArray();
        held.Select(asset => asset.MarketValue).Should().BeEquivalentTo(new decimal?[] { 50m, null, 10m });
    }

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
