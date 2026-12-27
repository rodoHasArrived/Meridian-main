using FluentAssertions;
using Meridian.Contracts.Banking;
using Meridian.Contracts.Workstation;
using Meridian.FSharp.Ledger;
using Meridian.Strategies.Services;
using Meridian.Tests.Extensibility;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Strategies;

public sealed class ReconciliationProjectionServiceTests
{
    [Fact]
    public void BuildChecks_NullInputs_Throws()
    {
        var service = new ReconciliationProjectionService();
        var act = () => service.BuildChecks(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void BuildChecks_BothPresent_ProducesCashBalanceAndEquityChecks()
    {
        var inputs = BuildInputs(
            BuildPortfolioSummary(cash: 40_000m, totalEquity: 110_000m),
            BuildLedgerSummary(cashBalance: 40_000m, assetBalance: 120_000m, liabilityBalance: 10_000m));

        var service = new ReconciliationProjectionService();
        var checks = service.BuildChecks(inputs);

        checks.Should().Contain(c => c.CheckId == "cash-balance");
        checks.Should().Contain(c => c.CheckId == "net-equity");
    }

    [Fact]
    public void BuildChecks_LedgerHasPositionNotInPortfolio_ProducesLedgerExtraCoverageCheck()
    {
        var inputs = BuildInputs(
            BuildPortfolioSummary(cash: 50_000m, totalEquity: 100_000m),
            BuildLedgerSummaryWithPositions(
                longs: ["GOOG"], shorts: [],
                cashBalance: 50_000m, assetBalance: 100_000m, liabilityBalance: 0m));

        var service = new ReconciliationProjectionService();
        var checks = service.BuildChecks(inputs);

        checks.Should().Contain(c => c.CheckId == "ledger-long-GOOG");
    }

    [Fact]
    public void BuildChecks_InternalCashAndLedger_ProducesBankNetCheck()
    {
        var inputs = BuildInputs(
            portfolio: null,
            ledger: BuildLedgerSummary(cashBalance: 50_000m, assetBalance: 50_000m, liabilityBalance: 0m),
            internalCash: [BuildCashMovement(50_000m)]);

        var service = new ReconciliationProjectionService();
        var checks = service.BuildChecks(inputs);

        checks.Should().ContainSingle(c => c.CheckId == "bank-net-vs-ledger-cash");
    }

    [Fact]
    public void BuildChecks_ExternalStatementRows_ProducesExternalStatementComparison()
    {
        var inputs = BuildInputs(
            portfolio: null,
            ledger: null,
            internalCash: [BuildCashMovement(90m)],
            externalRows: [new ReconciliationExternalStatementInput("row-1", 100m, DateTimeOffset.UtcNow, "custodian")]);

        var service = new ReconciliationProjectionService();
        var checks = service.BuildChecks(inputs);

        checks.Should().ContainSingle(c => c.CheckId == "external-statement-vs-internal-cash");
    }

    [Theory]
    [InlineData("cash-balance", ReconciliationCheckScope.PortfolioLedger, true, true)]
    [InlineData("net-equity", ReconciliationCheckScope.PortfolioLedger, false, true)]
    [InlineData("bank-net-vs-ledger-cash", ReconciliationCheckScope.Bank, true, true)]
    [InlineData("bank-ledger-coverage-missing", ReconciliationCheckScope.Bank, false, false)]
    [InlineData("bank-coverage-missing", ReconciliationCheckScope.Bank, false, false)]
    [InlineData("external-statement-vs-internal-cash", ReconciliationCheckScope.ExternalStatement, true, false)]
    [InlineData("BANK-retained-v0", ReconciliationCheckScope.Bank, false, false)]
    [InlineData("ledger-short-XYZ", ReconciliationCheckScope.PortfolioLedger, false, false)]
    public void RetainedChecks_PreserveSourceAndCategoryRules(string id, ReconciliationCheckScope scope,
        bool cash, bool usesBalance)
    {
        var policy = ReconciliationCheckMetadata.ForRetainedId(id);
        policy.Scope.Should().Be(scope);
        policy.CashClassification.Should().Be(cash);
        policy.RequiresBalancePopulation.Should().Be(usesBalance);
        policy.CountsAsBankBreak.Should().Be(scope == ReconciliationCheckScope.Bank);
    }

    [Fact]
    public void SyntheticBankContributor_PreservesRequiredChecksAndScope()
        => ReconciliationContributorContract.Verify(new SyntheticBankCheck(),
            BuildInputs(BuildPortfolioSummary(40_000m, 110_000m), BuildLedgerSummary(40_000m, 120_000m, 10_000m),
                [BuildCashMovement(45_000m)], [new("statement", 43_000m, DateTimeOffset.UnixEpoch, "source")]),
            "sweep-difference", ReconciliationCheckScope.Bank);

    [Fact]
    public void ContributorOrder_IsStableAndPreservesTheKernelInputs()
    {
        var inputs = BuildInputs(
            BuildPortfolioSummary(40_000m, 110_000m),
            BuildLedgerSummary(40_000m, 120_000m, 10_000m),
            [BuildCashMovement(45_000m)], [new("statement", 43_000m, DateTimeOffset.UnixEpoch, "source")]);
        var original = new ReconciliationProjectionService().BuildChecks(inputs);
        var reversed = new ReconciliationProjectionService(ReconciliationProjectionService.BuiltIns.Reverse().ToArray());
        reversed.BuildChecks(inputs).Should().BeEquivalentTo(original, options => options.WithStrictOrdering());
        original.Select(check => check.CheckId).Should().ContainInOrder(
            "cash-balance", "net-equity", "bank-net-vs-ledger-cash", "external-statement-vs-internal-cash");
        var services = new ServiceCollection();
        services.AddStrategyReconciliationChecks().AddStrategyReconciliationChecks();
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ReconciliationProjectionService>().BuildChecks(inputs).Should()
            .BeEquivalentTo(original, options => options.WithStrictOrdering());
    }

    [Fact]
    public void IncompleteOrConflictingPlans_CannotProduceACleanRun()
    {
        foreach (var required in ReconciliationProjectionService.BuiltIns)
        {
            var partial = ReconciliationProjectionService.BuiltIns.Except([required]).ToArray();
            Action compose = () => _ = new ReconciliationProjectionService(partial);
            compose.Should().Throw<InvalidOperationException>().WithMessage($"*{required.ContributorId}*");
        }

        var duplicated = new ReconciliationProjectionService(
            [.. ReconciliationProjectionService.BuiltIns, new SyntheticBankCheck("cash-balance")]);
        var inputs = BuildInputs(BuildPortfolioSummary(100m, 100m), BuildLedgerSummary(100m, 100m, 0m));
        Action project = () => duplicated.Project(inputs);
        var error = project.Should().Throw<InvalidOperationException>().Which.Message;
        error.Should().Contain("amounts").And.Contain("fixture-source").And.Contain("cash-balance");
    }

    [Theory]
    [InlineData("cash-balance")]
    [InlineData("Position-quantity:ABC")]
    [InlineData("ledger-short-XYZ")]
    [InlineData("bank-net-vs-ledger-cash")]
    [InlineData("external-statement-vs-internal-cash")]
    public void AbsentConditionalChecks_AreStillOwnedByTheirDeclaredContributors(string id)
    {
        var service = new ReconciliationProjectionService(
            [.. ReconciliationProjectionService.BuiltIns, new SyntheticBankCheck(id)]);
        Action project = () => service.Project(BuildInputs(null, null));

        project.Should().Throw<InvalidOperationException>().WithMessage($"*{id}*fixture-source*");
    }

    [Theory]
    [InlineData(false, 0, 0)]
    [InlineData(true, 0, 0)]
    [InlineData(true, 10, 1)]
    public void MissingInternalCash_CannotMatchAnEmptySum(bool voided, int net, int tolerance)
    {
        var inputs = BuildInputs(null, null,
            internalCash: voided ? [BuildCashMovement(10m, isVoided: true)] : [],
            externalRows: [new("a", 10m, null, "file"), new("b", net - 10m, null, "file")]) with
        { AmountTolerance = tolerance };
        var checks = new ReconciliationProjectionService().BuildChecks(inputs);
        var external = checks.Single(check => check.CheckId == "external-statement-vs-internal-cash");

        external.HasActualAsOf.Should().BeFalse();
        external.ActualPresent.Should().BeFalse();
        LedgerInterop.ReconcilePortfolioLedgerChecks(tolerance, 60, [external]).Single().IsMatch.Should().BeFalse();
    }

    private static ReconciliationNormalizedInputs BuildInputs(
        PortfolioSummary? portfolio,
        LedgerSummary? ledger,
        IReadOnlyList<ReconciliationCashMovementInput>? internalCash = null,
        IReadOnlyList<ReconciliationExternalStatementInput>? externalRows = null)
    {
        var detail = BuildDetail(portfolio, ledger);
        var portfolioAdapter = new StrategyPortfolioReconciliationSourceAdapter();
        var ledgerAdapter = new StrategyLedgerReconciliationSourceAdapter();

        return new ReconciliationNormalizedInputs(
            Portfolio: portfolioAdapter.Adapt(detail),
            Ledger: ledgerAdapter.Adapt(detail),
            InternalCashMovements: internalCash ?? [],
            ExternalStatementRows: externalRows ?? []);
    }

    private static ReconciliationCashMovementInput BuildCashMovement(decimal amount, bool isVoided = false)
        => new(
            MovementId: Guid.NewGuid().ToString("N"),
            Amount: amount,
            AsOf: DateTimeOffset.UtcNow,
            IsVoided: isVoided,
            Source: "bank",
            BankTransaction: new BankTransactionDto(
                Guid.NewGuid(), Guid.NewGuid(), "Wire",
                DateOnly.FromDateTime(DateTime.UtcNow),
                DateOnly.FromDateTime(DateTime.UtcNow),
                DateOnly.FromDateTime(DateTime.UtcNow),
                amount, "USD", null, DateTimeOffset.UtcNow, isVoided));

    private static StrategyRunDetail BuildDetail(PortfolioSummary? portfolio, LedgerSummary? ledger)
    {
        var summary = new StrategyRunSummary(
            RunId: "run-1",
            StrategyId: "strategy-1",
            StrategyName: "Test",
            Mode: StrategyRunMode.Backtest,
            Engine: StrategyRunEngine.MeridianNative,
            Status: StrategyRunStatus.Completed,
            StartedAt: DateTimeOffset.UtcNow.AddHours(-2),
            CompletedAt: DateTimeOffset.UtcNow,
            DatasetReference: null,
            FeedReference: null,
            PortfolioId: null,
            LedgerReference: null,
            NetPnl: 10_000m,
            TotalReturn: 0.1m,
            FinalEquity: 110_000m,
            FillCount: 2,
            LastUpdatedAt: DateTimeOffset.UtcNow);

        return new StrategyRunDetail(summary, new Dictionary<string, string>(), portfolio, ledger);
    }

    private static PortfolioSummary BuildPortfolioSummary(decimal cash, decimal totalEquity)
        => new(
            PortfolioId: "run-1-portfolio",
            RunId: "run-1",
            AsOf: DateTimeOffset.UtcNow,
            Cash: cash,
            LongMarketValue: totalEquity - cash,
            ShortMarketValue: 0m,
            GrossExposure: totalEquity - cash,
            NetExposure: totalEquity - cash,
            TotalEquity: totalEquity,
            RealizedPnl: 0m,
            UnrealizedPnl: 0m,
            Commissions: 0m,
            Financing: 0m,
            Positions: []);

    private static LedgerSummary BuildLedgerSummary(decimal cashBalance, decimal assetBalance, decimal liabilityBalance)
        => BuildLedgerSummaryWithPositions([], [], cashBalance, assetBalance, liabilityBalance);

    private static LedgerSummary BuildLedgerSummaryWithPositions(
        IReadOnlyList<string> longs,
        IReadOnlyList<string> shorts,
        decimal cashBalance,
        decimal assetBalance,
        decimal liabilityBalance)
    {
        var trialBalance = new List<LedgerTrialBalanceLine>
        {
            new("Cash", "Asset", null, null, cashBalance, 2)
        };

        foreach (var sym in longs)
            trialBalance.Add(new LedgerTrialBalanceLine("Securities", "Asset", sym, null, 10_000m, 1));

        foreach (var sym in shorts)
            trialBalance.Add(new LedgerTrialBalanceLine("Short Securities Payable", "Liability", sym, null, -10_000m, 1));

        return new LedgerSummary(
            LedgerReference: "run-1-ledger",
            RunId: "run-1",
            AsOf: DateTimeOffset.UtcNow,
            JournalEntryCount: 2,
            LedgerEntryCount: trialBalance.Count,
            AssetBalance: assetBalance,
            LiabilityBalance: liabilityBalance,
            EquityBalance: assetBalance - liabilityBalance,
            RevenueBalance: 0m,
            ExpenseBalance: 0m,
            TrialBalance: trialBalance,
            Journal: []);
    }
}
