using FluentAssertions;
using Meridian.Application.FundStructure;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

/// <summary>
/// Household totals are stated in one currency. These scenarios pin that balances in another
/// currency, holdings sold short, and values nobody reported never enter them as ordinary dollars.
/// </summary>
public sealed class FamilyOfficeCurrencyTotalsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Date = new(2026, 12, 2);

    [Fact]
    public async Task DollarAndEuroAccounts_StaySeparatelyIdentified()
    {
        var household = await Household.CreateAsync();
        var usd = await household.AddAccountAsync("USD");
        var eur = await household.AddAccountAsync("EUR");
        await household.Accounts.RecordBalanceSnapshotAsync(new(usd, Date, "USD", 100m, "custodian",
            SecuritiesMarketValue: 300m, ExternalReference: "usd-statement", UnrealizedPnl: 60m));
        await household.Accounts.RecordBalanceSnapshotAsync(new(eur, Date, "EUR", 50m, "custodian",
            SecuritiesMarketValue: 25m, AccruedInterest: 1m, ExternalReference: "eur-statement"));

        var overview = await household.ReadAsync();

        var sheet = overview.BalanceSheet;
        sheet.BaseCurrency.Should().Be("USD");
        sheet.CashAndEquivalents.Should().Be(100m, "EUR 50 is not USD 50");
        sheet.MarketableSecurities.Should().Be(300m);
        sheet.NetWorth.Should().Be(400m);
        sheet.EvidenceCompleteness.Should().Be("Partial");
        var euros = sheet.OtherCurrencyBalances.Should().ContainSingle().Subject;
        euros.Should().BeEquivalentTo(new { Currency = "EUR", AccountCount = 1, CashAndEquivalents = 50m, MarketableSecurities = 25m, AccruedIncome = 1m, Liabilities = 0m });
        overview.Readiness.Blockers.Should().Contain(text => text.Contains("Balances held in EUR are not converted"));

        var dollarAsset = overview.PublicAssets.Single(asset => asset.Currency == "USD");
        dollarAsset.PercentOfNetWorth.Should().Be(75m, "300 of 400");
        dollarAsset.UnrealizedGainLoss.Should().Be(60m);
        dollarAsset.CostBasis.Should().Be(240m, "300 of value less a reported gain of 60");
        var euroAsset = overview.PublicAssets.Single(asset => asset.Currency == "EUR");
        euroAsset.PercentOfNetWorth.Should().BeNull("a euro value is not a share of a dollar total");
        euroAsset.CostBasis.Should().BeNull("no source reported a cost or a gain");
        euroAsset.UnrealizedGainLoss.Should().BeNull();
    }

    [Fact]
    public async Task AccountsWithoutAReportedValue_AreNamedRatherThanCountedAsZero()
    {
        var household = await Household.CreateAsync();
        await household.AddAccountAsync("USD");
        var cashOnly = await household.AddAccountAsync("USD");
        await household.Accounts.RecordBalanceSnapshotAsync(new(cashOnly, Date, "USD", 100m, "custodian",
            ExternalReference: "statement"));

        var overview = await household.ReadAsync();

        overview.BalanceSheet.NetWorth.Should().Be(100m);
        overview.BalanceSheet.EvidenceCompleteness.Should().Be("Partial");
        overview.Readiness.Blockers.Should().Contain(text => text.StartsWith("1 account(s) have no retained balance"));
        overview.Readiness.Blockers.Should().Contain(text => text.StartsWith("1 account(s) reported cash without a securities value"));
        overview.Accounts.Single(row => row.AccountId == cashOnly.ToString("D")).EvidenceCompleteness.Should().Be("Partial");
    }

    [Fact]
    public async Task ShortAndFractionalRunPositions_KeepTheirSignAndSize()
    {
        // Long 0.5 at 1,000, now 1,200: cost 500, gain 100, value 600.
        // Short 100 at 50, now 60: proceeds 5,000, loss 1,000, value -6,000.
        // Cash 11,000 + 600 - 6,000 = 5,600 of equity.
        var household = await Household.CreateAsync();
        await household.AddAccountAsync("USD", runId: "run-short");
        await household.Runs.RecordRunAsync(Run("run-short", "USD", cash: 11_000m, longValue: 600m, shortValue: -6_000m,
            new Position("FRAC", 0, 1_000m, 100m, 0m) { ExactQuantity = 0.5m },
            new Position("SHRT", -100, 50m, -1_000m, 0m)));

        var overview = await household.ReadAsync();

        var fractional = overview.PublicAssets.Single(asset => asset.Symbol == "FRAC");
        fractional.Quantity.Should().Be(0.5m);
        fractional.MarketValue.Should().Be(600m);
        var shorted = overview.PublicAssets.Single(asset => asset.Symbol == "SHRT");
        shorted.CostBasis.Should().Be(-5_000m);
        shorted.MarketValue.Should().Be(-6_000m, "the short loses as the price rises");
        shorted.UnrealizedGainLoss.Should().Be(-1_000m);
        overview.Accounts.Single().TotalEquity.Should().Be(5_600m, "short-sale proceeds are not wealth");
        overview.BalanceSheet.TotalAssets.Should().Be(11_600m);
        overview.BalanceSheet.TotalLiabilities.Should().Be(6_000m, "the short is owed at its current value");
        overview.BalanceSheet.NetWorth.Should().Be(5_600m);
    }

    [Fact]
    public async Task OptionRunPosition_UsesTheRetainedLotMultiplier()
    {
        // Three contracts at 2.50 on 100 shares each cost 750, not 7.50.
        var lot = new OpenLot(Guid.NewGuid(), "OPT", 3, 2.50m, Now, Guid.NewGuid()) { UnitKind = Meridian.Contracts.SecurityMaster.SecurityLotUnitKind.Contracts, Multiplier = 100m, FunctionalCurrency = "USD" };
        var household = await Household.CreateAsync();
        await household.AddAccountAsync("USD", runId: "run-option");
        await household.Runs.RecordRunAsync(Run("run-option", "USD", cash: 0m, longValue: 900m, shortValue: 0m,
            new Position("OPT", 3, 2.50m, 150m, 0m, [lot])));

        var asset = (await household.ReadAsync()).PublicAssets.Single();

        asset.CostBasis.Should().Be(750m);
        asset.MarketValue.Should().Be(900m);
    }

    [Theory]
    [InlineData(RunType.Paper)]
    [InlineData(RunType.Backtest)]
    public async Task SimulatedRunMoney_IsNeverPartOfTheHousehold(RunType type)
    {
        var household = await Household.CreateAsync();
        var real = await household.AddAccountAsync("USD");
        await household.Accounts.RecordBalanceSnapshotAsync(new(real, Date, "USD", 100m, "custodian",
            SecuritiesMarketValue: 300m, ExternalReference: "statement"));
        var simulated = await household.AddAccountAsync("USD", runId: "run-simulated");
        await household.Runs.RecordRunAsync(Run(type, "run-simulated", "USD", cash: 50_000m, longValue: 600m, shortValue: 0m,
            new Position("SIM", 6, 90m, 60m, 0m)));

        var overview = await household.ReadAsync();

        overview.BalanceSheet.NetWorth.Should().Be(400m);
        overview.AccountCoverage!.Single(row => row.AccountId == simulated.ToString("D"))
            .Should().BeEquivalentTo(new { State = "Paper", IsInTotal = false });
        overview.PublicAssets.Single(asset => asset.Symbol == "SIM").PercentOfNetWorth.Should().BeNull();
        overview.PublicAssets.Single(asset => asset.Symbol != "SIM").PercentOfNetWorth.Should().Be(75m, "300 of 400");
    }

    private static StrategyRunEntry Run(string runId, string currency, decimal cash, decimal longValue, decimal shortValue,
        params Position[] positions)
        => Run(RunType.Live, runId, currency, cash, longValue, shortValue, positions);

    private static StrategyRunEntry Run(RunType type, string runId, string currency, decimal cash, decimal longValue,
        decimal shortValue, params Position[] positions)
    {
        var bySymbol = positions.ToDictionary(static position => position.Symbol, StringComparer.OrdinalIgnoreCase);
        var equity = cash + longValue + shortValue;
        var account = new FinancialAccountSnapshot("broker", "Broker", FinancialAccountKind.Brokerage, "Simulated", cash, 0m,
            longValue, shortValue, equity, bySymbol, new FinancialAccountRules())
        { FunctionalCurrency = currency };
        var snapshot = new PortfolioSnapshot(Now, Date, cash, 0m, longValue, shortValue, equity, 0m, bySymbol,
            new Dictionary<string, FinancialAccountSnapshot> { ["broker"] = account }, [])
        { FunctionalCurrency = currency };
        var metrics = new BacktestMetrics(1m, 1m, 0m, 0m, 0m, 0m, 0, 0, 0, 0m, 0m, 0, 0, 0, 0, 0, 0, 0m, 0m, 0m, 0,
            new Dictionary<string, SymbolAttribution>());
        var result = new BacktestResult(new BacktestRequest(Date.AddDays(-1), Date, [.. bySymbol.Keys], 1m, DataRoot: "./data"),
            bySymbol.Keys.ToHashSet(), [snapshot], [], [], metrics, new Meridian.Ledger.Ledger(), TimeSpan.Zero, 1);
        return StrategyRunEntry.Start("strategy", "Strategy", type) with
        {
            RunId = runId,
            StartedAt = Now.AddHours(-1),
            EndedAt = Now,
            Metrics = result
        };
    }

    private sealed class Household(InMemoryFundStructureService structure, InMemoryFundAccountService accounts, Guid portfolioId)
    {
        public InMemoryFundAccountService Accounts => accounts;

        public StrategyRunStore Runs { get; } = new();

        public static async Task<Household> CreateAsync()
        {
            var accounts = new InMemoryFundAccountService();
            var structure = new InMemoryFundStructureService(accounts);
            var (organization, business, client, portfolio) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var start = Now.AddYears(-1);
            await structure.CreateOrganizationAsync(new(organization, "ORG", "Family Office", "USD", start, "test"));
            await structure.CreateBusinessAsync(new(business, organization, BusinessKindDto.Hybrid, "SFO", "Advisers", "USD", start, "test"));
            await structure.CreateClientAsync(new(client, business, "FAM", "Family", "USD", start, "test",
                ClientSegmentKind: ClientSegmentKind.FamilyOffice));
            await structure.CreateInvestmentPortfolioAsync(new(portfolio, business, "PORT", "Portfolio", "USD", start, "test",
                ClientId: client));
            return new Household(structure, accounts, portfolio);
        }

        public async Task<Guid> AddAccountAsync(string currency, string? runId = null)
        {
            var id = Guid.NewGuid();
            await accounts.CreateAccountAsync(new(id, AccountTypeDto.Custody, id.ToString("N")[..8], $"{currency} custody", currency,
                Now.AddYears(-1), "test", PortfolioId: portfolioId.ToString("D"), RunId: runId));
            return id;
        }

        public Task<Meridian.Ui.Shared.Contracts.FamilyOfficeOverviewDto> ReadAsync()
            => new FamilyOfficeReadService(structure, accounts,
                new StrategyRunReadService(Runs, new PortfolioReadService(), new LedgerReadService()),
                new FixedTime()).GetOverviewAsync();
    }

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
