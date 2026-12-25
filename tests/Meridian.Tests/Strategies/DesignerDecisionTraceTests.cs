using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.RuleEvaluation;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Strategies.Live;
using Meridian.Strategies.Live.Designer;
using Meridian.Strategies.Services;
using Xunit;
using OrderSizingExplanation = Meridian.Execution.Sdk.OrderSizingExplanation;
using OrderSizingRounding = Meridian.Execution.Sdk.OrderSizingRounding;
using OrderSizingRules = Meridian.Execution.Sdk.OrderSizingRules;

namespace Meridian.Tests.Strategies;

/// <summary>
/// SF1: a Designer run records why it traded. One decision record per change of decision, each
/// naming the cells that passed or failed, the values they saw, the sizing, and the order it
/// caused.
/// </summary>
public sealed class DesignerDecisionTraceTests
{
    private const string DocumentId = "strategy-design-trace";

    [Fact]
    public void Threshold_crossing_run_records_exactly_one_decision_per_crossing()
    {
        // The live field catalog has no moving average, so the crossover is a price crossing a
        // fixed level. Four crossings: up, down, up, down. Bars between crossings re-evaluate the
        // gate without changing the answer and must not add records.
        var strategy = Activate(Document("PRICE > 100", FixedShares(10)));
        var ctx = new TraceContext("SPY", portfolioValue: 100_000m);
        strategy.Initialize(ctx);

        decimal[] closes = [95m, 98m, 101m, 103m, 99m, 97m, 102m, 104m, 96m];
        for (var day = 0; day < closes.Length; day++)
        {
            ctx.CurrentTime = new DateTimeOffset(2026, 1, 1, 21, 0, 0, TimeSpan.Zero).AddDays(day);
            strategy.OnBar(Bar("SPY", closes[day], day), ctx);
            ctx.FillWorkingOrders(strategy);
        }

        var traces = ((IStrategyDecisionTraceSource)strategy).DecisionTraces;
        traces.Select(static trace => trace.Decision.Score).Should().Equal(
            StrategyDecisionOutcome.Enter,
            StrategyDecisionOutcome.Exit,
            StrategyDecisionOutcome.Enter,
            StrategyDecisionOutcome.Exit);
        traces.Select(static trace => trace.Decision.Trace.EvaluatedAt.Day).Should().Equal(3, 5, 7, 9);
        traces.Select(static trace => trace.IntendedQuantity).Should().Equal(10L, -10L, 10L, -10L);
        traces.Select(static trace => trace.OrderId).Should().Equal(ctx.OrderIds.Cast<Guid?>(),
            "every decision submitted exactly one order and is linked to it");
        traces.Select(static trace => trace.SignalId).Should().OnlyHaveUniqueItems();
        traces.Should().OnlyContain(trace => trace.Input.SubjectId == "SPY" && trace.Input.Context == DocumentId);
    }

    [Fact]
    public void Entry_record_explains_the_gate_values_and_sizing()
    {
        var strategy = Activate(Document("PRICE > 100", PercentAum("0.02")));
        var ctx = new TraceContext("SPY", portfolioValue: 100_000m);
        strategy.Initialize(ctx);

        strategy.OnBar(Bar("SPY", 50m, 0), ctx);
        strategy.OnBar(Bar("SPY", 101.2m, 1), ctx);

        var entry = ((IStrategyDecisionTraceSource)strategy).DecisionTraces.Should().ContainSingle().Subject;
        entry.Decision.Score.Should().Be(StrategyDecisionOutcome.Enter);
        entry.ReferencePrice.Should().Be(101.2m);
        entry.IntendedQuantity.Should().Be(19L, "floor(2% of 100,000 / 101.2) = 19");

        var gate = entry.Decision.Reasons.Should().ContainSingle(reason => reason.RuleId == "price-gate").Subject;
        gate.ReasonCode.Should().Be("ENTRY_GATE_PASSED");
        gate.HumanExplanation.Should().Contain("`PRICE > 100`").And.Contain("passed").And.Contain("PRICE=101.2");
        gate.EvidenceRefs.Should().Equal("PRICE=101.2");

        var sizing = entry.Decision.Reasons.Should().ContainSingle(reason => reason.RuleId == "buy-equities").Subject;
        sizing.ReasonCode.Should().Be("SIZED");
        sizing.HumanExplanation.Should().Contain("2% of equity 100000 at 101.2").And.Contain("19 share(s) long");

        entry.Decision.Trace.SchemaVersion.Should().Be(DesignerDecisionRecorder.SchemaVersion);
        entry.Decision.Trace.CorrelationId.Should().Be(entry.SignalId.ToString("N"));
    }

    [Fact]
    public void Exit_record_names_the_failing_gate()
    {
        var strategy = Activate(Document("PRICE > 100", FixedShares(10)));
        var ctx = new TraceContext("SPY", portfolioValue: 100_000m);
        strategy.Initialize(ctx);

        strategy.OnBar(Bar("SPY", 101m, 0), ctx);
        ctx.FillWorkingOrders(strategy);
        strategy.OnBar(Bar("SPY", 99.5m, 1), ctx);

        var exit = ((IStrategyDecisionTraceSource)strategy).DecisionTraces[^1];
        exit.Decision.Score.Should().Be(StrategyDecisionOutcome.Exit);
        exit.Decision.Reasons.Should().ContainSingle(reason =>
            reason.ReasonCode == "ENTRY_GATE_FAILED" && reason.HumanExplanation.Contains("PRICE=99.5"));
        exit.OrderId.Should().Be(ctx.OrderIds[^1]);
    }

    [Fact]
    public void A_symbol_that_never_passes_its_gate_records_nothing()
    {
        var strategy = Activate(Document("PRICE > 100", FixedShares(10)));
        var ctx = new TraceContext("SPY", portfolioValue: 100_000m);
        strategy.Initialize(ctx);

        for (var day = 0; day < 20; day++)
        {
            strategy.OnBar(Bar("SPY", 90m + day * 0.1m, day), ctx);
        }

        ((IStrategyDecisionTraceSource)strategy).DecisionTraces.Should().BeEmpty(
            "the baseline is 'not a target', so a decision that never changes is never written");
    }

    [Fact]
    public void Entry_declined_by_projected_risk_guard_records_why_no_order_was_sent()
    {
        var document = Document("PRICE > 100", FixedShares(500)) is var baseDocument
            ? baseDocument with
            {
                Cells =
                [
                    .. baseDocument.Cells,
                    new StrategyDesignCell(
                        "weight-cap", "Weight cap", "governance", "risk", "PORTFOLIO_WEIGHT <= 0.10", ["PORTFOLIO_WEIGHT"])
                ]
            }
            : throw new InvalidOperationException();
        var strategy = Activate(document);
        var ctx = new TraceContext("SPY", portfolioValue: 100_000m);
        strategy.Initialize(ctx);

        strategy.OnBar(Bar("SPY", 101m, 0), ctx);

        ctx.OrderIds.Should().BeEmpty("500 x 101 is 50% of the portfolio, over the 10% guard");
        var entry = ((IStrategyDecisionTraceSource)strategy).DecisionTraces.Should().ContainSingle().Subject;
        entry.OrderId.Should().BeNull();
        entry.Decision.Reasons.Should().Contain(reason =>
            reason.ReasonCode == "RISK_GUARD_PROJECTED_BREACH" && reason.HumanExplanation.Contains("0.505"));
    }

    [Fact]
    public void PercentAum_entry_and_its_exit_record_how_they_were_sized()
    {
        var strategy = Activate(Document("PRICE > 100", PercentAum("0.02")));
        var ctx = new TraceContext("SPY", portfolioValue: 100_000m);
        strategy.Initialize(ctx);

        strategy.OnBar(Bar("SPY", 101.2m, 0), ctx);
        ctx.FillWorkingOrders(strategy);
        strategy.OnBar(Bar("SPY", 99m, 1), ctx);

        ctx.OrderIds.Should().HaveCount(2);
        var entry = ctx.Sizing[ctx.OrderIds[0]];
        entry.Rule.Should().Be(OrderSizingRules.PercentAum);
        entry.SizingValue.Should().Be(0.02m);
        entry.Equity.Should().Be(100_000m);
        entry.Cash.Should().BeNull("no Designer rule reads cash");
        entry.Price.Should().Be(101.2m);
        entry.PriceSource.Should().Be(DesignerDocumentStrategy.SizingPriceFromWindow);
        entry.RawQuantity.Should().Be(100_000m * 0.02m / 101.2m);
        entry.Rounding.Should().Be(OrderSizingRounding.Floor);
        entry.Quantity.Should().Be(19m, "floor(2% of 100,000 / 101.2) = 19, unchanged by the explanation");
        entry.CapsApplied.Should().BeEmpty();

        var exit = ctx.Sizing[ctx.OrderIds[1]];
        exit.Should().BeEquivalentTo(new OrderSizingExplanation(OrderSizingRules.ClosePosition, 19m, OrderSizingRounding.None, 19m));
    }

    [Theory]
    [InlineData("FixedShares", "10", 10L, OrderSizingRounding.None)]
    [InlineData("FixedNotional", "5000", 49L, OrderSizingRounding.Floor)]
    [InlineData("PercentAUM", "0.02", 19L, OrderSizingRounding.Floor)]
    public void Sizing_quantities_are_unchanged_whether_or_not_the_context_retains_the_explanation(
        string method, string value, long expected, string rounding)
    {
        var trade = new Dictionary<string, string>
        {
            ["instrument"] = "Equity",
            ["direction"] = "Buy",
            ["sizingMethod"] = method,
            ["sizingValue"] = value
        };
        foreach (var retains in new[] { true, false })
        {
            var strategy = Activate(Document("PRICE > 100", trade));
            var ctx = new TraceContext("SPY", portfolioValue: 100_000m) { RetainsSizing = retains };
            strategy.Initialize(ctx);

            strategy.OnBar(Bar("SPY", 101.2m, 0), ctx);

            ((IStrategyDecisionTraceSource)strategy).DecisionTraces.Should().ContainSingle()
                .Which.IntendedQuantity.Should().Be(expected);
            ctx.Placed.Should().ContainSingle().Which.Should().Be(expected);
            if (retains)
            {
                var sizing = ctx.Sizing.Should().ContainSingle().Subject.Value;
                sizing.Quantity.Should().Be(expected);
                sizing.Rounding.Should().Be(rounding);
                sizing.Equity.Should().Be(method == "PercentAUM" ? 100_000m : (decimal?)null);
            }
        }
    }

    [Fact]
    public void Held_back_entry_repeating_the_same_reason_leaves_the_record_unchanged()
    {
        var document = Document("PRICE > 100", FixedShares(500)) is var baseDocument
            ? baseDocument with
            {
                Cells =
                [
                    .. baseDocument.Cells,
                    new StrategyDesignCell(
                        "weight-cap", "Weight cap", "governance", "risk", "PORTFOLIO_WEIGHT <= 0.10", ["PORTFOLIO_WEIGHT"])
                ]
            }
            : throw new InvalidOperationException();
        var strategy = Activate(document);
        var traces = (IStrategyDecisionTraceSource)strategy;
        var ctx = new TraceContext("SPY", portfolioValue: 100_000m);
        strategy.Initialize(ctx);

        strategy.OnBar(Bar("SPY", 101m, 0), ctx);
        var first = traces.DecisionTraces.Should().ContainSingle().Subject;
        strategy.OnBar(Bar("SPY", 101m, 1), ctx);
        strategy.OnBar(Bar("SPY", 101m, 2), ctx);

        traces.DecisionTraces.Should().ContainSingle().Which.Should().BeSameAs(first,
            "an identical repeat of the block adds nothing, so no new version of the record is retained");
        first.Decision.Reasons.Count(reason => reason.ReasonCode == "RISK_GUARD_PROJECTED_BREACH").Should().Be(1);

        strategy.OnBar(Bar("SPY", 102m, 3), ctx);
        var reasons = traces.DecisionTraces.Single().Decision.Reasons;
        reasons.Count(reason => reason.ReasonCode == "RISK_GUARD_PROJECTED_BREACH").Should().Be(1,
            "the first occurrence of the block is kept as it was");
        reasons.Should().ContainSingle(reason => reason.ReasonCode == "RISK_GUARD_PROJECTED_BREACH_REPEATED")
            .Which.HumanExplanation.Should().Contain("Seen 2 time(s)").And.Contain("at 102",
                "a block with different figures is new information, kept as the latest figures");
    }

    [Fact]
    public void Held_back_entry_repeating_with_changing_figures_stays_bounded()
    {
        var document = Document("PRICE > 100", FixedShares(500)) is var baseDocument
            ? baseDocument with
            {
                Cells =
                [
                    .. baseDocument.Cells,
                    new StrategyDesignCell(
                        "weight-cap", "Weight cap", "governance", "risk", "PORTFOLIO_WEIGHT <= 0.10", ["PORTFOLIO_WEIGHT"])
                ]
            }
            : throw new InvalidOperationException();
        var strategy = Activate(document);
        var traces = (IStrategyDecisionTraceSource)strategy;
        var ctx = new TraceContext("SPY", portfolioValue: 100_000m);
        strategy.Initialize(ctx);

        // Every bar re-decides with a new price, so every guard breach has new figures: the case
        // that used to add one reason, and one whole new record version, per tick.
        var versions = new HashSet<StrategyDecisionRecord>(ReferenceEqualityComparer.Instance);
        const int Ticks = 1_000;
        for (var tick = 0; tick < Ticks; tick++)
        {
            strategy.OnBar(Bar("SPY", 101m + tick * 0.01m, tick), ctx);
            versions.Add(traces.DecisionTraces.Single());
        }

        ctx.OrderIds.Should().BeEmpty();
        versions.Count.Should().BeLessThanOrEqualTo(12,
            "the repeat summary is refreshed at doubling counts, so 1,000 repeats make about log2(1,000) versions");
        var held = traces.DecisionTraces.Single();
        held.Decision.Reasons.Count(static reason => reason.ReasonCode.StartsWith("RISK_GUARD_PROJECTED_BREACH", StringComparison.Ordinal))
            .Should().Be(2, "the first occurrence and one running summary");
        held.Decision.Reasons.Should().Contain(static reason => reason.HumanExplanation.Contains("Seen 512 time(s)"));

        // Superseding the record brings its summary to the exact count.
        strategy.OnBar(Bar("SPY", 90m, Ticks), ctx);
        traces.DecisionTraces.Should().HaveCount(2);
        traces.DecisionTraces[0].Decision.Reasons.Should().Contain(static reason =>
            reason.ReasonCode == "RISK_GUARD_PROJECTED_BREACH_REPEATED" && reason.HumanExplanation.Contains($"Seen 1000 time(s)"));
    }

    [Fact]
    public void Reasons_appended_to_one_record_are_capped_with_an_explicit_reason()
    {
        var service = new StrategyDesignService();
        var normalized = service.Normalize(Document("PRICE > 100", FixedShares(10)));
        DesignerStrategyPlan.TryCompile(normalized, service.Validate(normalized), out var plan, out var failure)
            .Should().BeTrue(failure);
        var recorder = new DesignerDecisionRecorder(plan!, logger: null);
        recorder.Record(DateTimeOffset.UnixEpoch, "SPY", StrategyDecisionOutcome.Enter,
            [new DecisionReason("price-gate", 1.0, "ENTRY_GATE_PASSED", "passed")], 10, 101m);

        for (var block = 0; block < DesignerDecisionRecorder.MaxAppendedReasons + 10; block++)
        {
            recorder.AppendReason("SPY", new DecisionReason($"block-{block}", 0.0, "BLOCKED", $"blocked by {block}"));
        }

        var reasons = recorder.Records.Single().Decision.Reasons;
        reasons.Should().HaveCount(1 + DesignerDecisionRecorder.MaxAppendedReasons + 1);
        reasons[^1].ReasonCode.Should().Be(DesignerDecisionRecorder.ReasonsCappedCode);
        reasons[^1].HumanExplanation.Should().Contain("not retained");
    }

    private static IBacktestStrategy Activate(StrategyDesignDocument document)
    {
        var service = new StrategyDesignService();
        var normalized = service.Normalize(document);
        DesignerStrategyPlan.TryCompile(normalized, service.Validate(normalized), out var plan, out var failure)
            .Should().BeTrue(failure);
        return new DesignerDocumentStrategy(plan!);
    }

    private static IReadOnlyDictionary<string, string> FixedShares(int shares) => new Dictionary<string, string>
    {
        ["instrument"] = "Equity",
        ["direction"] = "Buy",
        ["sizingMethod"] = "FixedShares",
        ["sizingValue"] = shares.ToString(System.Globalization.CultureInfo.InvariantCulture)
    };

    private static IReadOnlyDictionary<string, string> PercentAum(string fraction) => new Dictionary<string, string>
    {
        ["instrument"] = "Equity",
        ["direction"] = "Buy",
        ["sizingMethod"] = "PercentAUM",
        ["sizingValue"] = fraction
    };

    private static StrategyDesignDocument Document(string gateSource, IReadOnlyDictionary<string, string> trade) => new(
        DocumentId,
        "Trace design",
        "Designer document used by the SF1 decision-trace tests.",
        "1",
        "provider-bars/equities/daily",
        ["SPY"],
        [
            new StrategyDesignCell("price-gate", "Price gate", "visual", "universe", gateSource, ["PRICE"]),
            new StrategyDesignCell("buy-equities", "Buy equities", "trade", "trade", "execute buy order", [], trade),
            new StrategyDesignCell("risk-guard", "Risk guard", "governance", "control", "attach run trace", [])
        ],
        [],
        null,
        DateTimeOffset.UnixEpoch,
        DateTimeOffset.UnixEpoch);

    private static HistoricalBar Bar(string symbol, decimal close, int day) =>
        new(symbol, new DateOnly(2026, 1, 1).AddDays(day), close, close, close, close, 1_000L, "test", 0L, null);

    /// <summary>
    /// Context whose positions follow the fills the test applies, so the strategy's ownership
    /// check sees its own inventory.
    /// </summary>
    private sealed class TraceContext(string symbol, decimal portfolioValue) : IBacktestContext, IOrderSizingExplanationSink
    {
        public Dictionary<Guid, OrderSizingExplanation> Sizing { get; } = [];

        public bool RetainsSizing { get; init; } = true;

        void IOrderSizingExplanationSink.RecordSizingExplanation(Guid orderId, OrderSizingExplanation explanation)
        {
            if (RetainsSizing)
                Sizing[orderId] = explanation;
        }

        private readonly Dictionary<string, Position> _positions = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(Guid OrderId, string Symbol, long Quantity)> _working = [];

        public List<Guid> OrderIds { get; } = [];

        public IReadOnlySet<string> Universe { get; } = new HashSet<string>([symbol], StringComparer.OrdinalIgnoreCase);

        public DateTimeOffset CurrentTime { get; set; } = DateTimeOffset.UnixEpoch;

        public DateOnly CurrentDate => DateOnly.FromDateTime(CurrentTime.UtcDateTime);

        public decimal Cash => portfolioValue;

        public decimal PortfolioValue => portfolioValue;

        public IReadOnlyDictionary<string, Position> Positions => _positions;

        public IReadOnlyDictionary<string, FinancialAccountSnapshot> Accounts { get; } =
            new Dictionary<string, FinancialAccountSnapshot>();

        public IReadOnlyLedger Ledger => throw new NotSupportedException();

        public void FillWorkingOrders(IBacktestStrategy strategy)
        {
            foreach (var (orderId, orderSymbol, quantity) in _working.ToArray())
            {
                _positions.TryGetValue(orderSymbol, out var existing);
                var updated = (existing?.Quantity ?? 0L) + quantity;
                if (updated == 0L)
                {
                    _positions.Remove(orderSymbol);
                }
                else
                {
                    _positions[orderSymbol] = new Position(orderSymbol, updated, 100m, 0m, 0m);
                }

                strategy.OnOrderFill(
                    new FillEvent(Guid.NewGuid(), orderId, orderSymbol, quantity, 100m, 0m, CurrentTime),
                    this);
            }

            _working.Clear();
        }

        public decimal? GetLastPrice(string requested) => null;

        public List<long> Placed { get; } = [];

        public Guid PlaceMarketOrder(string orderSymbol, long quantity)
        {
            var orderId = Guid.NewGuid();
            OrderIds.Add(orderId);
            Placed.Add(quantity);
            _working.Add((orderId, orderSymbol, quantity));
            return orderId;
        }

        public Guid PlaceMarketOrder(string orderSymbol, long quantity, string accountId) =>
            PlaceMarketOrder(orderSymbol, quantity);

        public Guid PlaceOrder(OrderRequest request) => throw new NotSupportedException();

        public Guid PlaceBracketOrder(BracketOrderRequest request) => throw new NotSupportedException();

        public Guid PlaceLimitOrder(string s, long q, decimal l) => throw new NotSupportedException();

        public Guid PlaceLimitOrder(string s, long q, decimal l, string a) => throw new NotSupportedException();

        public Guid PlaceStopMarketOrder(string s, long q, decimal p) => throw new NotSupportedException();

        public Guid PlaceStopMarketOrder(string s, long q, decimal p, string a) => throw new NotSupportedException();

        public Guid PlaceStopLimitOrder(string s, long q, decimal p, decimal l) => throw new NotSupportedException();

        public Guid PlaceStopLimitOrder(string s, long q, decimal p, decimal l, string a) =>
            throw new NotSupportedException();

        public void CancelOrder(Guid orderId)
        {
        }

        public void CancelContingentOrders(Guid parentOrderId)
        {
        }

        public Task<OptionChainSnapshot?> GetOptionChainAsync(
            string underlyingSymbol,
            DateOnly expiration,
            int? strikeRange = null,
            CancellationToken ct = default) => Task.FromResult<OptionChainSnapshot?>(null);

        public Task<DateOnly?> GetNearestExpirationAsync(
            string underlyingSymbol,
            int minDte = 0,
            CancellationToken ct = default) => Task.FromResult<DateOnly?>(null);
    }
}
