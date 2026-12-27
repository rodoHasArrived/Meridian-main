using FluentAssertions;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meridian.Tests.Execution;

public sealed class BrokerAccountingReconciliationTests
{
    [Fact]
    public async Task FullBrokerSnapshot_ReportsCashBasisMissingAndUnknownActivity()
    {
        var portfolio = new PaperTradingPortfolio([new("synthetic", "Synthetic", AccountKind.Brokerage, 1_000m)]);
        portfolio.ApplyFill("synthetic", new ExecutionReport
        {
            OrderId = "fill-1",
            Symbol = "XYZ",
            Side = OrderSide.Buy,
            ReportType = ExecutionReportType.Fill,
            FilledQuantity = 0.5m,
            FillPrice = 10m,
            OrderStatus = Meridian.Execution.Sdk.OrderStatus.Filled,
            Timestamp = DateTimeOffset.UtcNow
        });
        var registry = new PortfolioRegistry();
        registry.Register("run", portfolio);
        var provider = new SyntheticBroker();
        var service = new PositionReconciliationService([("synthetic", provider)], registry,
            Microsoft.Extensions.Options.Options.Create(new PositionSyncOptions()), NullLogger<PositionReconciliationService>.Instance);

        var report = (await service.ReconcileAsync()).Single();

        // This guards against truncating a half-share position to zero.
        report.MatchedSymbols.Should().Contain("XYZ");
        report.DivergentSymbols.Should().BeEmpty();
        report.AccountingBreaks.Should().Contain(b => b.Reference == "Cash" && b.LocalAmount == 995m && b.BrokerAmount == 990m);
        report.AccountingBreaks.Should().Contain(b => b.Reference == "CostBasis:XYZ" && b.Category == BrokerAccountingBreakCategory.AmountMismatch);
        report.AccountingBreaks.Should().Contain(b => b.Reference == "Position:UNKNOWN" && b.Category == BrokerAccountingBreakCategory.MissingEntry);
        report.AccountingBreaks.Should().Contain(b => b.Reference == "activity-unknown" && b.Category == BrokerAccountingBreakCategory.UnknownActivity);
        report.IsClean.Should().BeFalse();
    }

    [Fact]
    public async Task CallerCancellation_PropagatesWithoutTryingAnotherProvider()
    {
        var portfolio = new PaperTradingPortfolio([new("synthetic", "Synthetic", AccountKind.Brokerage, 1_000m)]);
        var registry = new PortfolioRegistry();
        registry.Register("run", portfolio);
        var provider = new SyntheticBroker();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var service = new PositionReconciliationService([("synthetic", provider)], registry,
            Microsoft.Extensions.Options.Options.Create(new PositionSyncOptions()), NullLogger<PositionReconciliationService>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ReconcileAsync(cancellation.Token));
    }

    [Fact]
    public async Task BrokerWithoutMarginFigure_IsNotComparedAsAZeroLoan()
    {
        // The local book carries no loan; the broker (like IB with positive base cash) does not show a debit.
        // Before, the missing figure defaulted to 0 and silently "agreed"; it must be reported as not compared.
        var report = await ReconcileCashOnlyAsync(brokerMarginBalance: null, accountSnapshotMarginLoan: null);

        report.AccountingBreaks.Should().NotContain(b => b.Reference == "MarginLoan");
        report.CoverageIssues.Should().Contain(issue => issue.Contains("Margin loan was not compared", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BrokerReportedMarginLoan_BreaksAgainstALocalBookWithNoLoan()
    {
        var fromBalance = await ReconcileCashOnlyAsync(brokerMarginBalance: 250m, accountSnapshotMarginLoan: null);
        fromBalance.AccountingBreaks.Should().ContainSingle(b => b.Reference == "MarginLoan")
            .Which.Should().Match<BrokerAccountingBreak>(b => b.LocalAmount == 0m && b.BrokerAmount == 250m);

        // The rich account snapshot is the broker's own loan figure and takes precedence over the balance debit.
        var fromAccount = await ReconcileCashOnlyAsync(brokerMarginBalance: 250m, accountSnapshotMarginLoan: 400m);
        fromAccount.AccountingBreaks.Should().ContainSingle(b => b.Reference == "MarginLoan")
            .Which.BrokerAmount.Should().Be(400m);

        var agreed = await ReconcileCashOnlyAsync(brokerMarginBalance: 0m, accountSnapshotMarginLoan: null);
        agreed.AccountingBreaks.Should().BeEmpty();
        agreed.CoverageIssues.Should().NotContain(issue => issue.Contains("Margin loan", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ActivityFromSeparateSource_IsMatchedByProvider()
    {
        var registry = new PortfolioRegistry();
        registry.Register("run", new PaperTradingPortfolio([new("cash-only", "Cash", AccountKind.Brokerage, 1_000m)]));
        var service = new PositionReconciliationService(
            [("cash-only", new CashOnlyBroker(0m, null))], registry,
            Microsoft.Extensions.Options.Options.Create(new PositionSyncOptions()), NullLogger<PositionReconciliationService>.Instance,
            [new SyntheticBroker(), new SeparateActivity("cash-only")]);

        var report = (await service.ReconcileAsync()).Single();

        report.AccountingBreaks.Should().ContainSingle(b => b.Reference == "separate-unknown",
            "activity for the provider comes from its own registered activity source, not another provider's");
    }

    [Theory]
    [InlineData(BrokerageBalanceGaps.Cash)]
    [InlineData(BrokerageBalanceGaps.Currency)]
    public async Task MissingBrokerCashOrDenomination_BlocksComparisonInsteadOfDeclaringALoss(BrokerageBalanceGaps gaps)
    {
        var report = await ReconcileCashOnlyAsync(0m, null, gaps);

        report.CoverageIssues.Should().Contain(issue => issue.Contains("Cash was not compared", StringComparison.Ordinal));
        report.AccountingBreaks.Should().NotContain(item => item.Reference == "Cash");
        report.IsClean.Should().BeFalse();
    }

    [Fact]
    public async Task HostedReconciliation_RetainsEachAccountsBreakAcrossRestart()
    {
        var root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"reconciliation-{Guid.NewGuid():N}");
        try
        {
            // The broker reports 0.5 XYZ: a quantity break for the first account, an unknown position for the second.
            var portfolio = new PaperTradingPortfolio([
                new("held", "Held", AccountKind.Brokerage, 1_000m), new("flat", "Flat", AccountKind.Brokerage, 1_000m)]);
            portfolio.ApplyFill("held", new ExecutionReport
            {
                OrderId = "fill-1",
                Symbol = "XYZ",
                Side = OrderSide.Buy,
                ReportType = ExecutionReportType.Fill,
                FilledQuantity = 1m,
                FillPrice = 10m,
                OrderStatus = Meridian.Execution.Sdk.OrderStatus.Filled,
                Timestamp = DateTimeOffset.UtcNow
            });
            var registry = new PortfolioRegistry();
            registry.Register("run", portfolio);
            var options = Microsoft.Extensions.Options.Options.Create(new PositionSyncOptions());
            var service = new PositionReconciliationService([("synthetic", new SyntheticBroker())], registry, options,
                NullLogger<PositionReconciliationService>.Instance);
            using (var hosted = new PortfolioAccountingReconciliationHostedService(service, options,
                NullLogger<PortfolioAccountingReconciliationHostedService>.Instance, new JsonlReconciliationReportStore(root)))
            {
                await hosted.StartAsync(CancellationToken.None);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                while ((await new JsonlReconciliationReportStore(root).ReadAsync("flat", 1, timeout.Token)).Reports.Count == 0)
                    await Task.Delay(20, timeout.Token);
                await hosted.StopAsync(CancellationToken.None);
            }

            var restarted = new JsonlReconciliationReportStore(root);
            var held = (await restarted.ReadAsync("HELD", 10)).Reports.Should().ContainSingle().Subject;
            var flat = (await restarted.ReadAsync("flat", 10)).Reports.Should().ContainSingle().Subject;

            held.AccountId.Should().Be("held");
            held.PortfolioRunId.Should().Be("run");
            held.IsClean.Should().BeFalse();
            held.AccountingBreaks.Should().ContainSingle(b => b.Reference == "Quantity:XYZ" && b.LocalAmount == 1m && b.BrokerAmount == 0.5m);
            flat.AccountingBreaks.Should().Contain(b => b.Reference == "Position:XYZ")
                .And.NotContain(b => b.Reference == "Quantity:XYZ");
            service.GetLastReconciliationReport("held")!.ReconciledAt.Should().Be(held.ReconciledAt);
            service.GetLastReconciliationReport("flat")!.ReconciledAt.Should().Be(flat.ReconciledAt);
            (await restarted.ReadAsync("unknown", 10)).Reports.Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RetainedReports_AreReadNewestFirstAcrossDaysAndCountUnreadableLines()
    {
        var root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"reconciliation-{Guid.NewGuid():N}");
        try
        {
            var store = new JsonlReconciliationReportStore(root);
            var first = new DateTimeOffset(2026, 1, 5, 23, 59, 0, TimeSpan.Zero);
            for (var index = 0; index < 3; index++)
                await store.AppendAsync(new ReconciliationReport("../escape", "synthetic", [], [], [], [], first.AddMinutes(index)));
            var newest = Directory.GetFiles(root, "2026-01-06.jsonl", SearchOption.AllDirectories).Should().ContainSingle().Subject;
            await File.AppendAllTextAsync(newest, "{ truncated" + Environment.NewLine);

            var history = await store.ReadAsync("../escape", 2);

            history.Reports.Select(report => report.ReconciledAt).Should().Equal(first.AddMinutes(2), first.AddMinutes(1));
            history.HasMore.Should().BeTrue();
            history.UnreadableReportCount.Should().Be(1);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<ReconciliationReport> ReconcileCashOnlyAsync(decimal? brokerMarginBalance,
        decimal? accountSnapshotMarginLoan, BrokerageBalanceGaps gaps = BrokerageBalanceGaps.None)
    {
        var registry = new PortfolioRegistry();
        registry.Register("run", new PaperTradingPortfolio([new("cash-only", "Cash", AccountKind.Brokerage, 1_000m)]));
        var service = new PositionReconciliationService(
            [("cash-only", new CashOnlyBroker(brokerMarginBalance, accountSnapshotMarginLoan, gaps))], registry,
            Microsoft.Extensions.Options.Options.Create(new PositionSyncOptions()), NullLogger<PositionReconciliationService>.Instance);
        return (await service.ReconcileAsync()).Single();
    }

    private sealed class CashOnlyBroker(decimal? marginBalance, decimal? accountMarginLoan,
        BrokerageBalanceGaps gaps = BrokerageBalanceGaps.None) : IBrokeragePortfolioSync
    {
        public string ProviderId => "cash-only";
        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
        {
            var asOf = DateTimeOffset.UtcNow;
            return Task.FromResult(new BrokeragePortfolioSnapshotDto(
                new("cash-only", externalAccountId, "Cash", "active", "USD", asOf),
                new(gaps == BrokerageBalanceGaps.None ? 1_000m : 0m, 1_000m, 1_000m, "USD", marginBalance) { Gaps = gaps },
                [], asOf,
                AccountSnapshot: accountMarginLoan is null ? null : new BrokerageAccountSnapshotDto(
                    "cash-only", externalAccountId, asOf, "USD", "ACTIVE", BrokerageMarginRegime.RegulationT,
                    1_000m, 1_000m, 1_000m, MarginLoan: accountMarginLoan),
                IsComplete: true));
        }
    }

    private sealed class SeparateActivity(string providerId) : IBrokerageActivitySync
    {
        public string ProviderId => providerId;
        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(string externalAccountId, DateTimeOffset? since = null, CancellationToken ct = default)
            => Task.FromResult(new BrokerageActivitySnapshotDto(providerId, externalAccountId, DateTimeOffset.UtcNow,
                [], [], [], Activities: [new("separate-unknown", "VENDOR_NEW", BrokerageActivityCategory.Other,
                    BrokerageActivitySubtype.Other, DateTimeOffset.UtcNow, "USD", -1m)]));
    }

    private sealed class SyntheticBroker : IBrokeragePortfolioSync, IBrokerageActivitySync
    {
        public string ProviderId => "synthetic";
        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new BrokeragePortfolioSnapshotDto(
                new("synthetic", externalAccountId, "Synthetic", "active", "USD", DateTimeOffset.UtcNow),
                new(990m, 1_000m, 990m, "USD"),
                [new("XYZ", 0.5m, 12m, 12m, 6m, 0m, "us_equity"),
                 new("UNKNOWN", 1m, 5m, 5m, 5m, 0m, "us_equity")],
                DateTimeOffset.UtcNow, IsComplete: true));
        }
        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(string externalAccountId, DateTimeOffset? since = null, CancellationToken ct = default)
            => Task.FromResult(new BrokerageActivitySnapshotDto("synthetic", externalAccountId, DateTimeOffset.UtcNow,
                [], [], [], Activities: [new("activity-unknown", "VENDOR_NEW", BrokerageActivityCategory.Other,
                    BrokerageActivitySubtype.Other, DateTimeOffset.UtcNow, "USD", -5m)]));
    }
}
