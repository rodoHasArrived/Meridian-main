using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Risk;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// The headroom board has to agree with the rules it describes: same limits, same usage, the same
/// point at which a limit counts as broken, and no room shown where usage was never read.
/// </summary>
public sealed class RiskRuleRuntimeHeadroomTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-risk-headroom-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Board_PutsTheNearestLimitFirstAndReportsRoomInItsOwnUnit()
    {
        // $100k book, limits: gross $1m, 25% per symbol. AAPL uses 20 of 25 points; gross uses 5%.
        var service = await BuildAsync(
            Exposure(100_000m, gross: 50_000m, ("AAPL", 20_000m), ("MSFT", 5_000m)),
            new Portfolio(100_000m, 0m));

        var board = await service.GetHeadroomAsync(hideSymbols: false);

        var first = board.Limits[0];
        first.RuleName.Should().Be("SymbolConcentration");
        first.Subject.Should().Be("AAPL");
        first.UtilizationPercent.Should().Be(80m);
        first.RemainingValue.Should().Be(5m);
        first.RemainingMoney.Should().Be(5_000m, "5 points of a $100,000 book");
        first.IsAtLimit.Should().BeFalse();

        var gross = Single(board, "GrossExposure");
        gross.UsedValue.Should().Be(50_000m);
        gross.RemainingValue.Should().Be(950_000m);
        board.Currency.Should().Be("USD");
    }

    [Fact]
    public async Task Board_ReportsAnExceededLimitAsNegativeRoom()
    {
        var service = await BuildAsync(
            Exposure(100_000m, gross: 30_000m, ("AAPL", 30_000m)), new Portfolio(100_000m, 0m));

        var row = Single(await service.GetHeadroomAsync(false), "SymbolConcentration");

        row.IsAtLimit.Should().BeTrue();
        row.RemainingValue.Should().Be(-5m);
        row.RemainingMoney.Should().Be(-5_000m);
    }

    [Fact]
    public async Task Drawdown_ReportsTheFurtherLossThatTripsTheBreaker()
    {
        // Started at 100k, now 97k: a 3% fall against the default 5% limit. It trips at 95k.
        var service = await BuildAsync(Exposure(97_000m, 0m), new Portfolio(97_000m, -3_000m));

        var row = Single(await service.GetHeadroomAsync(false), "DrawdownCircuitBreaker");

        row.UsedValue.Should().Be(3m);
        row.RemainingValue.Should().Be(2m);
        row.RemainingMoney.Should().Be(2_000m);
        row.UtilizationPercent.Should().Be(60m);
    }

    [Fact]
    public async Task Drawdown_AtExactlyTheLimit_IsAtLimitBecauseTheRuleRefusesThere()
    {
        var service = await BuildAsync(Exposure(95_000m, 0m), new Portfolio(95_000m, -5_000m));

        var row = Single(await service.GetHeadroomAsync(false), "DrawdownCircuitBreaker");

        row.IsAtLimit.Should().BeTrue();
        service.EvaluateDrawdownGuardrail().IsApproved.Should().BeFalse("the board and the enforced rule agree");
    }

    [Fact]
    public async Task IncompleteOrMissingExposure_IsUnavailableAndNeverZeroUsage()
    {
        var incomplete = Exposure(100_000m, 10_000m, ("AAPL", 10_000m)) with { IsComplete = false };

        foreach (var exposure in new[] { incomplete, null })
        {
            var service = await BuildAsync(exposure, new Portfolio(100_000m, 0m));
            var board = await service.GetHeadroomAsync(false);
            foreach (var rule in new[] { "GrossExposure", "SymbolConcentration" })
            {
                var row = Single(board, rule);
                row.Status.Should().Be(RiskHeadroomTokens.Unavailable);
                row.LimitValue.Should().NotBeNull("the limit is known even when the usage is not");
                row.UsedValue.Should().BeNull();
                row.UtilizationPercent.Should().BeNull();
                row.Note.Should().NotBeNullOrWhiteSpace();
            }
        }
    }

    [Fact]
    public async Task LiveBrokerageNotYetRead_IsUnavailableRatherThanAnEmptyOrWipedOutBook()
    {
        var synchronization = new LiveBrokeragePortfolioSyncService(
            () => null, () => null,
            new BrokerageExecutionReconciliationService(NullLogger<BrokerageExecutionReconciliationService>.Instance));
        var service = await BuildAsync(
            PortfolioExposureSnapshot.Empty with { IsBrokerageSnapshot = true, IsComplete = false },
            new BrokeragePortfolioState(synchronization),
            controls => controls.SetDefaultPositionLimitAsync(1_000m, "tester", "test"));

        var board = await service.GetHeadroomAsync(false);

        foreach (var rule in new[] { "PositionLimit", "DrawdownCircuitBreaker", "GrossExposure" })
        {
            var row = Single(board, rule);
            row.Status.Should().Be(RiskHeadroomTokens.Unavailable, rule);
            row.UsedValue.Should().BeNull();
        }

        Single(board, "PositionLimit").Note.Should().Be("No brokerage snapshot has been read yet.");
    }

    [Fact]
    public async Task PositionLimits_UseTheSymbolLimitFirstAndTheUnroundedQuantity()
    {
        var service = await BuildAsync(
            Exposure(100_000m, 0m),
            new Portfolio(100_000m, 0m, ("AAPL", -90m), ("MSFT", 0.5m)),
            controls =>
                Task.WhenAll(
                    controls.SetDefaultPositionLimitAsync(100m, "tester", "test"),
                    controls.SetSymbolPositionLimitAsync("MSFT", 1m, "tester", "test")));

        var rows = (await service.GetHeadroomAsync(false)).Limits.Where(limit => limit.RuleName == "PositionLimit").ToArray();

        rows.Select(row => row.Subject).Should().Equal("AAPL", "MSFT");
        rows[0].UsedValue.Should().Be(90m, "the limit is on size, long or short");
        rows[1].LimitValue.Should().Be(1m);
        rows[1].UsedValue.Should().Be(0.5m, "half a share is held, not none");
    }

    [Fact]
    public async Task PositionLimits_ASymbolLimitAboveTheDefaultAddsNoRoomWhileTheRiskRuleAppliesTheDefault()
    {
        Task Limits(ExecutionOperatorControlService controls) => Task.WhenAll(
            controls.SetDefaultPositionLimitAsync(1_000m, "tester", "test"),
            controls.SetSymbolPositionLimitAsync("AAPL", 5_000m, "tester", "test"));
        var book = new Portfolio(100_000m, 0m, ("AAPL", 900m));

        var bothGates = Single(await (await BuildAsync(Exposure(100_000m, 0m), book, Limits, tracker: true)).GetHeadroomAsync(false), "PositionLimit");
        bothGates.RemainingValue.Should().Be(100m, "a 200-share order would be refused by the default limit");
        bothGates.Note.Should().Contain("default limit also applies");

        var controlsOnly = Single(await (await BuildAsync(Exposure(100_000m, 0m), book, Limits)).GetHeadroomAsync(false), "PositionLimit");
        controlsOnly.RemainingValue.Should().Be(4_100m);
    }

    [Fact]
    public async Task HiddenSymbols_KeepOnlyTheTightestReadingWithoutItsNameOrACount()
    {
        var service = await BuildAsync(
            Exposure(100_000m, 25_000m, ("AAPL", 20_000m), ("MSFT", 5_000m)), new Portfolio(100_000m, 0m));

        var board = await service.GetHeadroomAsync(hideSymbols: true);

        board.SymbolsHidden.Should().BeTrue();
        board.OmittedSymbolRows.Should().Be(0);
        board.Limits.Should().OnlyContain(limit => limit.Subject == null);
        Single(board, "SymbolConcentration").UsedValue.Should().Be(20m);
    }

    [Fact]
    public async Task ManySymbols_AreCappedAndTheRestCounted()
    {
        var symbols = Enumerable.Range(1, 14).Select(i => ($"SYM{i:00}", i * 1_000m)).ToArray();
        var service = await BuildAsync(Exposure(1_000_000m, 105_000m, symbols), new Portfolio(1_000_000m, 0m));

        var board = await service.GetHeadroomAsync(false);

        board.Limits.Where(limit => limit.RuleName == "SymbolConcentration").Should().HaveCount(10)
            .And.Subject.First().Subject.Should().Be("SYM14");
        board.OmittedSymbolRows.Should().Be(4);
    }

    [Fact]
    public async Task PerOrderLimits_AreShownWithoutUsageAndUnsetLimitsSaySo()
    {
        var armed = await (await BuildAsync(Exposure(100_000m, 0m), new Portfolio(100_000m, 0m))).GetHeadroomAsync(false);
        armed.Limits.Where(limit => limit.Status == RiskHeadroomTokens.PerOrder).Should().HaveCount(5)
            .And.OnlyContain(limit => limit.UsedValue == null && limit.LimitValue > 0m);

        var unset = await (await BuildAsync(Exposure(100_000m, 0m), new Portfolio(100_000m, 0m), armed: false)).GetHeadroomAsync(false);
        Single(unset, "GrossExposure").Status.Should().Be(RiskHeadroomTokens.NotConfigured);
        unset.Limits.Last().Status.Should().Be(RiskHeadroomTokens.NotConfigured, "unset limits sort after measured ones");
    }

    private static RiskHeadroomLimitDto Single(RiskHeadroomBoardDto board, string rule) =>
        board.Limits.Single(limit => limit.RuleName == rule);

    private static PortfolioExposureSnapshot Exposure(decimal value, decimal gross, params (string Symbol, decimal Gross)[] symbols) =>
        new(gross, gross, value,
            symbols.ToDictionary(s => s.Symbol, s => new SymbolExposure(s.Symbol, s.Gross, 1m, s.Gross), StringComparer.OrdinalIgnoreCase),
            DateTimeOffset.UtcNow)
        { Currency = "USD" };

    private async Task<RiskRuleRuntimeService> BuildAsync(
        PortfolioExposureSnapshot? exposure,
        IPortfolioState portfolio,
        Func<ExecutionOperatorControlService, Task>? configure = null,
        bool armed = true,
        bool tracker = false)
    {
        var controls = new ExecutionOperatorControlService(
            new ExecutionOperatorControlOptions(Path.Combine(_root, Guid.NewGuid().ToString("N"))),
            NullLogger<ExecutionOperatorControlService>.Instance);
        if (configure is not null)
        {
            await configure(controls);
        }

        var services = new ServiceCollection().AddSingleton(controls).AddSingleton(portfolio);
        if (tracker)
        {
            services.AddSingleton(Substitute.For<IPositionTracker>());
        }

        if (exposure is not null)
        {
            services.AddSingleton<IPortfolioExposureProvider>(new ExposureProvider(exposure));
        }

        return new RiskRuleRuntimeService(
            services.BuildServiceProvider(),
            NullLogger<RiskRuleRuntimeService>.Instance,
            new RiskRuleRuntimeOptions(
                Path.Combine(_root, Guid.NewGuid().ToString("N"), "risk-rules.json"),
                armed ? RiskRuleFirstRunDefaults.Conservative : null));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class ExposureProvider(PortfolioExposureSnapshot snapshot) : IPortfolioExposureProvider
    {
        public PortfolioExposureSnapshot GetSnapshot() => snapshot;
    }

    private sealed class Portfolio(decimal value, decimal pnl, params (string Symbol, decimal Quantity)[] positions) : IPortfolioState
    {
        public decimal Cash => value;
        public decimal PortfolioValue => value;
        public decimal UnrealisedPnl => pnl;
        public decimal RealisedPnl => 0m;
        public IReadOnlyDictionary<string, IPosition> Positions { get; } =
            positions.ToDictionary(p => p.Symbol, p => (IPosition)new Position(p.Symbol, p.Quantity), StringComparer.OrdinalIgnoreCase);
    }

    private sealed record Position(string Symbol, decimal ExactQuantity) : IPosition
    {
        public long Quantity => (long)ExactQuantity;
        public decimal AverageCostBasis => 1m;
        public decimal UnrealizedPnl => 0m;
        public decimal RealizedPnl => 0m;
    }
}
