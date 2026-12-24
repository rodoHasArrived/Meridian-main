using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Reporting;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Application.Services;

public sealed partial class FundOperationsWorkspaceReadServiceTests
{
    [Fact]
    public async Task GetWorkspaceAsync_UsdAndEurBankAccounts_ReportsEachCurrencyAndNeverAddsThem()
    {
        var fundProfileId = $"fund-{Guid.NewGuid():N}";
        var (service, accounts) = CreateTreasuryCashService();
        var usd = await CreateTreasuryAccountAsync(accounts, fundProfileId, "BANK-USD", "USD");
        var eur = await CreateTreasuryAccountAsync(accounts, fundProfileId, "BANK-EUR", "EUR");
        var unobserved = await CreateTreasuryAccountAsync(accounts, fundProfileId, "BANK-GBP", "GBP");
        await accounts.RecordBalanceSnapshotAsync(new(usd.AccountId, new DateOnly(2026, 12, 1), "USD", 100m, "bank"));
        await accounts.RecordBalanceSnapshotAsync(new(eur.AccountId, new DateOnly(2026, 12, 3), "EUR", 50m, "bank",
            PendingSettlement: 12m));

        var workspace = await service.GetWorkspaceAsync(new FundOperationsWorkspaceQuery(fundProfileId, Currency: "USD"));

        var cash = workspace.CashFinancing;
        cash.Currency.Should().Be("USD");
        cash.TotalCash.Should().Be(100m, "the EUR 50 balance is not USD");
        cash.PendingSettlement.Should().Be(0m, "the EUR 12 pending settlement is not USD");
        workspace.Workspace.TotalCash.Should().Be(100m);

        cash.CashPositions.Should().NotBeNull();
        cash.CashPositions!.Select(static position => position.Currency).Should().Equal("USD", "EUR", "GBP");
        var eurPosition = cash.CashPositions!.Single(static position => position.Currency == "EUR");
        eurPosition.ReportedCash.Should().Be(50m);
        eurPosition.ReportedPendingSettlement.Should().Be(12m);
        eurPosition.LatestObservationDate.Should().Be(new DateOnly(2026, 12, 3));
        var gbpPosition = cash.CashPositions!.Single(static position => position.Currency == "GBP");
        gbpPosition.ReportedCash.Should().BeNull("the GBP account has never reported a balance");
        gbpPosition.AccountsWithoutObservation.Should().Be(1);

        cash.Highlights.Should().Contain(
            "Cash reported in other currencies (50.00 EUR with 12.00 EUR pending settlement) is shown separately and is not converted into USD.");
        cash.Highlights.Should().Contain(
            "1 account(s) have no balance observation; their cash is unknown and is not counted as zero.");

        var unobservedRow = workspace.Accounts.Single(account => account.AccountId == unobserved.AccountId);
        unobservedRow.LastSnapshotDate.Should().BeNull();
        unobservedRow.BalanceCurrency.Should().BeNull();
        workspace.Accounts.Single(account => account.AccountId == eur.AccountId)
            .ReportedPendingSettlement.Should().Be(12m);

        var fundCut = workspace.Reporting.PortfolioCuts!.Single(static cut => cut.CutId == "fund:consolidated");
        fundCut.Currency.Should().Be("USD");
        fundCut.TotalCash.Should().Be(100m);
        fundCut.PendingSettlement.Should().Be(0m);
        fundCut.CashPositions.Should().BeEquivalentTo(cash.CashPositions);
        fundCut.CashBasisNote.Should().Contain("50.00 EUR").And.Contain("not counted as zero");

        var liveView = workspace.Reporting.LivePortfolioViews!.Single(static view => view.ViewId == "live:fund:consolidated");
        liveView.LiquiditySummary.Should()
            .StartWith("100.00 USD cash is available with no USD pending settlement in this reporting cut.",
                "the EUR 12 pending settlement means the cut as a whole is not clear of settlement")
            .And.Contain("50.00 EUR with 12.00 EUR pending settlement");
    }

    [Fact]
    public async Task GetWorkspaceAsync_MixedCurrencyAccountsAndRuns_TotalsOneCurrencyAndNamesTheRest()
    {
        var fundProfileId = $"fund-{Guid.NewGuid():N}";
        var runs = new StrategyRunStore();
        var (service, accounts) = CreateTreasuryCashService(runs);
        var usd = await CreateTreasuryAccountAsync(accounts, fundProfileId, "CUST-USD", "USD");
        var eur = await CreateTreasuryAccountAsync(accounts, fundProfileId, "CUST-EUR", "EUR");
        await CreateTreasuryAccountAsync(accounts, fundProfileId, "CUST-NEW", "USD");
        var date = new DateOnly(2026, 4, 11);
        await accounts.RecordBalanceSnapshotAsync(new(usd.AccountId, date, "USD", 100m, "bank", SecuritiesMarketValue: 400m));
        await accounts.RecordBalanceSnapshotAsync(new(eur.AccountId, date, "EUR", 50m, "bank", SecuritiesMarketValue: 70m));
        // Each run has 750 cash, 400 long and 1,150 equity in its own ledger currency.
        await runs.RecordRunAsync(BuildRun("run-usd", "usd-1", "Dollar", fundProfileId, "Fund", realizedPnl: 10m));
        await runs.RecordRunAsync(InLedgerCurrency(
            BuildRun("run-eur", "eur-1", "Euro", fundProfileId, "Fund", realizedPnl: 1_000m), "EUR"));
        var asOf = new DateTimeOffset(2026, 4, 11, 16, 0, 0, TimeSpan.Zero);

        var workspace = await service.GetWorkspaceAsync(new FundOperationsWorkspaceQuery(fundProfileId, AsOf: asOf, Currency: "USD"));

        workspace.CashFinancing.TotalEquity.Should().Be(1_150m);
        workspace.CashFinancing.RealizedPnl.Should().Be(10m);
        workspace.CashFinancing.Highlights.Should().Contain(
            "Run equity in other currencies (1,150.00 EUR from 1 source(s)) is not converted and is left out of the USD totals.");

        // The account's 100 + 400 = 500 and the run's own 1,150 are given side by side. Adding them
        // counted the same money twice whenever a run trades an account that is also listed.
        var company = workspace.Reporting.CrossFundConsolidations!.Single(row => row.ConsolidationId == "cross-fund:company");
        company.ShadowNav.Should().Be(500m);
        company.TotalCash.Should().Be(100m);
        company.NetExposure.Should().Be(400m);
        company.StrategyRuns.Should().Be(new CrossFundStrategyRunTotalsDto(1, 750m, 400m, 400m, 400m, 0m, 10m, 1_150m));
        company.TotalPnl.Should().Be(10m);
        // The EUR account's 50 + 70 = 120 and the EUR run's 1,150 are kept apart in their own currency too.
        company.ReadinessSummary.Should().Contain("Account shadow NAV in other currencies (120.00 EUR from 1 source(s))")
            .And.Contain("Run equity in other currencies (1,150.00 EUR from 1 source(s))")
            .And.Contain("1 account(s) have no balance observation");

        var tag = workspace.Reporting.PortfolioCuts!.Single(cut => cut.Kind == PortfolioReportingCutKindDto.UserTag);
        tag.ShadowNav.Should().Be(500m, "the tag's cash was already USD only, so its NAV must be too");
        tag.NetExposure.Should().Be(400m);
        tag.ShadowNavNote.Should().Contain("120.00 EUR");
        workspace.Reporting.PortfolioCuts!.Where(cut => cut.Kind == PortfolioReportingCutKindDto.Strategy)
            .Should().ContainSingle().Which.Label.Should().Be("Dollar");
        workspace.Reporting.PnlSlices!.Should().OnlyContain(slice => slice.TotalPnl == 10m);

        var euros = await service.GetWorkspaceAsync(new FundOperationsWorkspaceQuery(fundProfileId, AsOf: asOf, Currency: "EUR"));
        // The dollar run declares no ledger currency, so it keeps counting in whatever is requested.
        var euroCompany = euros.Reporting.CrossFundConsolidations!.Single(row => row.ConsolidationId == "cross-fund:company");
        euroCompany.ShadowNav.Should().Be(120m);
        euroCompany.StrategyRuns!.ShadowNav.Should().Be(1_150m + 1_150m);
    }

    [Fact]
    public async Task CrossFundExport_AFundWithStrategyRunsOnly_ExportsTheirMoneyAndIsNotAReadyZero()
    {
        var fundProfileId = $"fund-{Guid.NewGuid():N}";
        var runs = new StrategyRunStore();
        var (service, accounts) = CreateTreasuryCashService(runs);
        var bank = await CreateTreasuryAccountAsync(accounts, $"fund-{Guid.NewGuid():N}", "BANK", "USD");
        await accounts.RecordBalanceSnapshotAsync(new(bank.AccountId, new DateOnly(2026, 4, 11), "USD", 100m, "bank"));
        // The run has 750 cash, 400 long and 1,150 equity.
        await runs.RecordRunAsync(BuildRun("run-only", "only", "Only", fundProfileId, "Runs Fund", realizedPnl: 10m));
        var asOf = new DateTimeOffset(2026, 4, 11, 16, 0, 0, TimeSpan.Zero);

        var export = await service.GetStructuredReportingExportAsync(new(fundProfileId, "cross-fund-consolidation", asOf, "USD"));

        var runRow = export.Rows.Single(row => row["scope"] == "Fund" && row["label"] == "Runs Fund");
        runRow["isReady"].Should().Be("false", "the account figures are unknown, so their zeros are not ready");
        runRow["readinessSummary"].Should().Contain("the account figures are unavailable, not zero");
        runRow["strategyRunCash"].Should().Be("750");
        runRow["strategyRunNetExposure"].Should().Be("400");
        runRow["strategyRunTotalPnl"].Should().Be("10");
        runRow["strategyRunShadowNav"].Should().Be("1150");
        var bankRow = export.Rows.Single(row => row["scope"] == "Fund" && row["label"] != "Runs Fund");
        bankRow["isReady"].Should().Be("true");
        bankRow["totalCash"].Should().Be("100");
        bankRow["strategyRunCash"].Should().BeEmpty("a row without runs has no run cash, not zero");
        export.Columns.Select(static column => column.Name).Should().Equal(export.Rows[0].Keys);
        export.Export.IsReady.Should().BeTrue();
        export.Export.FieldCount.Should().Be(export.Columns.Count);
        ReportPackRunReadService.BuildReportWriterCrossFundRow((await service.GetWorkspaceAsync(new(fundProfileId, asOf, "USD")))
                .Reporting.CrossFundConsolidations!.Single(static row => row.Label == "Runs Fund"))["strategyRunCash"]
            .Should().Be("750");
    }

    private static StrategyRunEntry InLedgerCurrency(StrategyRunEntry run, string currency)
        => run with
        {
            Metrics = run.Metrics! with
            {
                Snapshots = run.Metrics.Snapshots.Select(snapshot => snapshot with { FunctionalCurrency = currency }).ToArray()
            }
        };

    [Fact]
    public async Task GetWorkspaceAsync_SameAccountsReportedInEur_TotalsTheEurBalanceAndItsPendingSettlement()
    {
        var fundProfileId = $"fund-{Guid.NewGuid():N}";
        var (service, accounts) = CreateTreasuryCashService();
        var usd = await CreateTreasuryAccountAsync(accounts, fundProfileId, "BANK-USD", "USD");
        var eur = await CreateTreasuryAccountAsync(accounts, fundProfileId, "BANK-EUR", "EUR");
        await accounts.RecordBalanceSnapshotAsync(new(usd.AccountId, new DateOnly(2026, 12, 1), "USD", 100m, "bank"));
        await accounts.RecordBalanceSnapshotAsync(new(eur.AccountId, new DateOnly(2026, 12, 1), "EUR", 50m, "bank",
            PendingSettlement: 12m));

        var workspace = await service.GetWorkspaceAsync(new FundOperationsWorkspaceQuery(fundProfileId, Currency: "EUR"));

        workspace.CashFinancing.TotalCash.Should().Be(50m);
        workspace.CashFinancing.PendingSettlement.Should().Be(12m);
        workspace.CashFinancing.CashPositions!.Sum(static position => position.ReportedCash ?? 0m)
            .Should().Be(150m, "positions partition the reported balances; this sum is only a completeness check");
    }

    [Fact]
    public async Task GetWorkspaceAsync_SingleCurrencyFullyObserved_AddsNoCashBasisCaveat()
    {
        var fundProfileId = $"fund-{Guid.NewGuid():N}";
        var (service, accounts) = CreateTreasuryCashService();
        var bank = await CreateTreasuryAccountAsync(accounts, fundProfileId, "BANK-USD", "USD");
        await accounts.RecordBalanceSnapshotAsync(new(bank.AccountId, new DateOnly(2026, 12, 1), "USD", 100m, "bank",
            PendingSettlement: 0m));

        var workspace = await service.GetWorkspaceAsync(new FundOperationsWorkspaceQuery(fundProfileId));

        workspace.CashFinancing.TotalCash.Should().Be(100m);
        workspace.CashFinancing.Highlights.Should().HaveCount(3, "only the account, run and financing lines apply");
        var fundCut = workspace.Reporting.PortfolioCuts!.Single(static cut => cut.CutId == "fund:consolidated");
        fundCut.CashBasisNote.Should().BeNull();
        workspace.Reporting.LivePortfolioViews!.Single(static view => view.ViewId == "live:fund:consolidated")
            .LiquiditySummary.Should().Be("100.00 USD cash is available with no pending settlement in this reporting cut.");
    }

    [Theory]
    [InlineData(0, null, null)]
    [InlineData(0, 0, 0)]
    [InlineData(-40, -35, -35)]
    [InlineData(0, 125, 125)]
    [InlineData(-10, 125, 125)]
    [InlineData(10, 125, 125)]
    public async Task GetWorkspaceAsync_AccountHeadlineIsIndependentOfRunEquity(
        int runEquity, int? observedCash, int? expected)
    {
        var fundProfileId = $"fund-{Guid.NewGuid():N}";
        var runs = new StrategyRunStore();
        var (service, accounts) = CreateTreasuryCashService(runs);
        var account = await CreateTreasuryAccountAsync(accounts, fundProfileId, "CASH", "USD");
        var date = new DateOnly(2026, 12, 1);
        if (observedCash is int cash)
        {
            await accounts.RecordBalanceSnapshotAsync(new(account.AccountId, date, "USD", cash, "bank"));
        }

        // Both research runs retain the exact same financial-account identity.
        var sharedAccountId = account.AccountId.ToString();
        foreach (var runId in new[] { "research-1", "research-2" })
        {
            var run = BuildRun(runId, "research", "Research", fundProfileId, "Fund") with { RunType = RunType.Backtest };
            var metrics = run.Metrics!;
            var snapshot = metrics.Snapshots.Single();
            var runAccount = snapshot.Accounts.Values.Single() with
            {
                AccountId = sharedAccountId,
                Cash = runEquity,
                Equity = runEquity,
                LongMarketValue = 0m,
                Positions = new Dictionary<string, Position>()
            };
            await runs.RecordRunAsync(run with
            {
                Metrics = metrics with
                {
                    Snapshots = [snapshot with
                    {
                        Cash = runEquity,
                        LongMarketValue = 0m,
                        TotalEquity = runEquity,
                        Positions = runAccount.Positions,
                        Accounts = new Dictionary<string, FinancialAccountSnapshot>
                        {
                            [sharedAccountId] = runAccount
                        }
                    }]
                }
            });
        }

        var asOf = new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);
        var workspace = await service.GetWorkspaceAsync(new FundOperationsWorkspaceQuery(fundProfileId, AsOf: asOf, Currency: "USD"));
        workspace.RecordedRunCount.Should().Be(2);
        workspace.CashFinancing.TotalEquity.Should().Be(2m * runEquity);
        workspace.Workspace.TotalEquity.Should().BeNull("cash plus securities does not establish comprehensive equity");
        var headline = workspace.Workspace.AccountHeadline!;
        headline.InterpretationVersion.Should().Be(1);
        headline.Source.Should().Be("AccountBalanceSnapshot");
        headline.FundProfileId.Should().Be(fundProfileId);
        headline.ScopeKind.Should().Be(FundLedgerScope.Consolidated);
        headline.AsOf.Should().Be(asOf);
        headline.Amount.Should().Be((decimal?)expected);
        if (expected is null)
        {
            headline.UnavailableReason.Should().NotBeNullOrWhiteSpace();
            headline.Observations.Should().BeEmpty();
        }
        else
        {
            headline.UnavailableReason.Should().BeNull();
            headline.Observations.Should().ContainSingle().Which.AccountId.Should().Be(account.AccountId);
        }
    }

    [Fact]
    public async Task GetWorkspaceAsync_AccountHeadlinePreservesObservationCurrencyAndCutoff()
    {
        var fundProfileId = $"fund-{Guid.NewGuid():N}";
        var (service, accounts) = CreateTreasuryCashService();
        var usd = await CreateTreasuryAccountAsync(accounts, fundProfileId, "USD-CASH", "USD");
        var eur = await CreateTreasuryAccountAsync(accounts, fundProfileId, "EUR-CASH", "EUR");
        var date = new DateOnly(2026, 12, 1);
        var retained = await accounts.RecordBalanceSnapshotAsync(new(usd.AccountId, date, "USD", 100m, "bank"));
        await accounts.RecordBalanceSnapshotAsync(new(eur.AccountId, date, "EUR", 50m, "bank", PendingSettlement: 12m));
        await accounts.RecordBalanceSnapshotAsync(new(usd.AccountId, date.AddDays(2), "USD", 200m, "bank"));
        var query = new FundOperationsWorkspaceQuery(fundProfileId, AsOf: new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero), Currency: "USD");

        var dollars = (await service.GetWorkspaceAsync(query)).Workspace.AccountHeadline!;
        dollars.Amount.Should().Be(100m);
        dollars.Currency.Should().Be("USD");
        var observation = dollars.Observations.Should().ContainSingle().Which;
        observation.SnapshotId.Should().Be(retained.SnapshotId);
        observation.AsOfDate.Should().Be(date);

        var euros = (await service.GetWorkspaceAsync(query with { Currency = "EUR" })).Workspace.AccountHeadline!;
        euros.Amount.Should().Be(50m);
        euros.Currency.Should().Be("EUR");

        var selected = (await service.GetWorkspaceAsync(query with { SelectedLedgerIds = ["unknown"] })).Workspace.AccountHeadline!;
        selected.Amount.Should().BeNull();
        selected.Source.Should().Be("Unestablished");
        selected.UnavailableReason.Should().NotBeNullOrWhiteSpace();

        var entity = (await service.GetWorkspaceAsync(query with { ScopeKind = FundLedgerScope.Entity, ScopeId = "entity" })).Workspace.AccountHeadline!;
        entity.Amount.Should().BeNull();
        entity.ScopeId.Should().Be("entity");
    }

    private static (FundOperationsWorkspaceReadService Service, InMemoryFundAccountService Accounts) CreateTreasuryCashService(
        StrategyRunStore? runs = null)
    {
        var accounts = new InMemoryFundAccountService();
        var securityMaster = new NullSecurityMasterQueryService();
        var service = new FundOperationsWorkspaceReadService(accounts, runs ?? new StrategyRunStore(),
            new PortfolioReadService(), new NavAttributionService(securityMaster), new ReportGenerationService(securityMaster));
        return (service, accounts);
    }

    private static Task<AccountSummaryDto> CreateTreasuryAccountAsync(
        InMemoryFundAccountService accounts,
        string fundProfileId,
        string code,
        string currency)
        => accounts.CreateAccountAsync(new(Guid.NewGuid(), AccountTypeDto.Bank, code, $"{currency} operating", currency,
            DateTimeOffset.UtcNow, "ops", FundId: TranslateFundProfileId(fundProfileId), LedgerReference: "LEDGER"));
}
