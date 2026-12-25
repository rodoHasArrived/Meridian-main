using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Live;
using Meridian.Strategies.Live.Designer;
using Meridian.Strategies.Services;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// A Designer document may author its own cost assumptions and risk limits. Absent, nothing about
/// the document's identity or behaviour changes; present, they change what it trades and so its
/// revision, version, and artifact id, and the limits bind on entries.
/// </summary>
public sealed class DesignerAuthoredInputsTests
{
    private static readonly StrategyRunReadScope Scope = new("golden-tenant", "golden-company");

    // Computed with the Meridian.Strategies build that predates authored inputs, for exactly the
    // document Golden() returns. A document without authored inputs must keep every one of them.
    // The realism inputs are fixed strings so the values do not depend on the realism descriptor's
    // own shape, which this change does not touch.
    private const string LegacyRevision = "308dab60c6f30ee26e0c82f34f1fdc1117adad5c7a27153e10b5a7a495f125e6";
    private const string LegacyVersion = "0918668eef6682245b6d9da50525859b4c43c9f5c070312756cc47e3af59f051";
    private const string LegacyDesignerArtifact = "sa1-bd6bbf85f03b2a123a826bc4708323ee7ff0e9defbe36425ce17c5baf42ae586";
    private const string LegacyScopedArtifact = "sa1-1b4c147199c6ccd24ee82d0ec6cb2521ed6e4df939d69e62a8eae49e4f1a37bf";
    private const string FixedRealismCanonical = "golden-realism";
    private static readonly string FixedRealismHash = new('a', 64);

    [Fact]
    public void Document_without_authored_inputs_keeps_every_legacy_identity()
    {
        var document = Golden();

        DesignerDocumentRevision.ComputeHash(document).Should().Be(LegacyRevision);
        DesignerStrategyVersion.Compute(document, FixedRealismHash).Should().Be(LegacyVersion);
        StrategyArtifact.FromDesigner(document).ComputeId().Should().Be(LegacyDesignerArtifact);
        ScopedWithFixedRealism(document).ComputeId().Should().Be(LegacyScopedArtifact);
    }

    [Fact]
    public void An_empty_risk_limit_set_normalizes_away_and_keeps_the_legacy_identity()
    {
        var normalized = DesignerAuthoredInputs.Normalize(Golden() with { RiskLimits = new StrategyDesignRiskLimits() });

        normalized.RiskLimits.Should().BeNull();
        DesignerDocumentRevision.ComputeHash(normalized).Should().Be(LegacyRevision);
        ScopedWithFixedRealism(normalized).ComputeId().Should().Be(LegacyScopedArtifact);
    }

    private static StrategyArtifact ScopedWithFixedRealismOf(StrategyDesignDocument document) =>
        StrategyArtifact.FromScopedDesigner(document, Scope, GoldenRequest().ToRealismDescriptor()) with
        {
            ExecutionRealism = FixedRealismCanonical,
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [DesignerStrategyVersion.VersionKey] = DesignerStrategyVersion.Compute(document, FixedRealismHash),
                [DesignerStrategyVersion.RealismKey] = FixedRealismHash
            }
        };

    /// <summary>The scoped factory's artifact, with the realism inputs replaced by the fixed golden ones.</summary>
    private static StrategyArtifact ScopedWithFixedRealism(StrategyDesignDocument document)
    {
        var artifact = ScopedWithFixedRealismOf(document);
        artifact.RiskLimits.Should().BeNull("a document without authored limits records none");
        return artifact;
    }

    [Fact]
    public void Authored_costs_change_the_revision_and_flow_into_the_backtest_realism_and_artifact()
    {
        var authored = Golden() with { CostAssumptions = Costs(slippageBps: 25m) };
        var request = DesignerAuthoredInputs.ResolveCostSettings(authored)!.ApplyTo(GoldenRequest());
        var realism = request.ToRealismDescriptor();

        DesignerDocumentRevision.ComputeHash(authored).Should().NotBe(LegacyRevision);
        realism.SlippageBasisPoints.Should().Be(25m);
        var realismHash = DesignerStrategyVersion.ComputeRealismHash(realism);
        realismHash.Should().NotBe(DesignerStrategyVersion.ComputeRealismHash(GoldenRequest().ToRealismDescriptor()));
        var artifact = StrategyArtifact.FromScopedDesigner(authored, Scope, realism);
        artifact.ExecutionRealism.Should().Contain("SlippageBasisPoints=25|");
        artifact.ComputeId().Should().NotBe(StrategyArtifact.FromScopedDesigner(Golden(), Scope, GoldenRequest().ToRealismDescriptor()).ComputeId());
        ScopedWithFixedRealismOf(authored).ComputeId().Should().NotBe(LegacyScopedArtifact,
            "the authored costs are bound directly, not only through the realism inputs");
        StrategyArtifact.FromDesigner(authored).ComputeId().Should().NotBe(LegacyDesignerArtifact);
    }

    [Fact]
    public void Authored_costs_are_bound_directly_even_where_no_realism_was_recorded()
    {
        var cheaper = StrategyArtifact.FromDesigner(Golden() with { CostAssumptions = Costs(slippageBps: 1m) });
        var dearer = StrategyArtifact.FromDesigner(Golden() with { CostAssumptions = Costs(slippageBps: 2m) });

        // The same source revision proves the artifact id itself reads the authored costs.
        var forged = dearer with { SourceRevision = cheaper.SourceRevision };
        forged.ComputeId().Should().NotBe(cheaper.ComputeId());
    }

    [Fact]
    public void Authored_risk_limits_flow_into_the_artifact_risk_limits_and_version()
    {
        var limited = Golden() with { RiskLimits = new StrategyDesignRiskLimits(MaxPositionNotional: 2_500m, MaxDailyLoss: 500.50m) };
        var realism = GoldenRequest().ToRealismDescriptor();

        var artifact = StrategyArtifact.FromScopedDesigner(limited, Scope, realism);

        artifact.RiskLimits.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            [DesignerAuthoredInputs.MaxPositionNotionalKey] = "2500",
            [DesignerAuthoredInputs.MaxDailyLossKey] = "500.5"
        });
        artifact.ComputeId().Should().NotBe(StrategyArtifact.FromScopedDesigner(Golden(), Scope, realism).ComputeId());
        DesignerDocumentRevision.ComputeHash(limited).Should().NotBe(LegacyRevision);
        DesignerStrategyVersion.Compute(limited, FixedRealismHash).Should().NotBe(LegacyVersion,
            "the paper run's version check must refuse a document whose limits changed after review");
    }

    [Theory]
    [InlineData("Unknown", 0.005, 5, "known commission type")]
    [InlineData("7", 0.005, 5, "known commission type")]
    [InlineData("PerShare", -0.01, 5, "Commission rate cannot be negative")]
    [InlineData("PerShare", 0.005, -1, "Slippage cannot be negative")]
    [InlineData("PerShare", 0.005, 20_000, "Slippage cannot exceed 10,000 bps")]
    [InlineData("PerShare", 250, 5, "per-share commission above $100")]
    [InlineData("Percentage", 20_000, 5, "cannot exceed 10000 bps")]
    public void Invalid_authored_costs_are_blocking_errors_with_the_reason(
        string kind, double rate, double slippage, string expected)
    {
        var document = Golden() with
        {
            CostAssumptions = Costs((decimal)slippage) with { CommissionKind = kind, CommissionRate = (decimal)rate }
        };

        var validation = new StrategyDesignService().Validate(document);

        validation.IsValid.Should().BeFalse();
        validation.Messages.Should().Contain(message => message.Code == "CostAssumptionsInvalid" &&
            message.Severity == "error" && message.Message.Contains(expected));
    }

    [Theory]
    [InlineData(1_000_000d, null, "minimum commission above $10000 per order")]
    [InlineData(1d, 2_000_000d, "maximum commission above $10000 per order")]
    public void Absurd_per_order_commission_floors_and_caps_are_blocking_errors(double minimum, double? maximum, string expected)
    {
        var document = Golden() with
        {
            CostAssumptions = Costs(5m) with { CommissionMinimum = (decimal)minimum, CommissionMaximum = (decimal?)maximum }
        };

        var validation = new StrategyDesignService().Validate(document);

        validation.IsValid.Should().BeFalse();
        validation.Messages.Should().ContainSingle(message => message.Code == "CostAssumptionsInvalid")
            .Which.Message.Should().Contain(expected);
    }

    [Fact]
    public void A_per_order_commission_floor_and_cap_at_the_ceiling_validate()
    {
        var document = Golden() with
        {
            CostAssumptions = Costs(5m) with
            {
                CommissionMinimum = DesignerAuthoredInputs.MaxCommissionPerOrder,
                CommissionMaximum = DesignerAuthoredInputs.MaxCommissionPerOrder
            }
        };

        new StrategyDesignService().Validate(document).IsValid.Should().BeTrue();
    }

    [Fact]
    public void Trace_on_a_QuantScript_host_says_authored_inputs_are_refused_not_applied()
    {
        var service = new StrategyDesignService();
        var document = service.Normalize(Golden() with
        {
            CostAssumptions = Costs(5m),
            RiskLimits = new StrategyDesignRiskLimits(MaxGrossExposure: 1_000m)
        });

        var trace = service.BuildRunTrace(document, service.Validate(document), authoredInputsApply: false);

        var step = trace.Should().ContainSingle(entry => entry.StepId == StrategyDesignService.AuthoredCostsTraceStepId).Subject;
        step.Status.Should().Be("not-applicable-on-this-host");
        step.Detail.Should().Contain("cost assumptions and risk limits").And.Contain("refused");
        trace.Should().NotContain(entry => entry.StepId == StrategyDesignService.AuthoredRiskLimitsTraceStepId);
        trace.Should().NotContain(entry => entry.Detail.Contains("uses this design's own costs"));
        StrategyDesignService.DescribeUnsupportedAuthoredInputs(Golden()).Should().BeNull();
        service.BuildRunTrace(Golden(), service.Validate(Golden()), authoredInputsApply: false)
            .Should().NotContain(entry => entry.StepId == StrategyDesignService.AuthoredCostsTraceStepId
                || entry.StepId == StrategyDesignService.AuthoredRiskLimitsTraceStepId);
    }

    [Theory]
    [InlineData(0, "greater than zero")]
    [InlineData(-5, "greater than zero")]
    [InlineData(5_000_000_000_000, "cannot exceed")]
    public void Non_positive_or_absurd_risk_limits_are_blocking_errors(double value, string expected)
    {
        var document = Golden() with { RiskLimits = new StrategyDesignRiskLimits(MaxGrossExposure: (decimal)value) };

        var validation = new StrategyDesignService().Validate(document);

        validation.IsValid.Should().BeFalse();
        validation.Messages.Should().ContainSingle(message => message.Code == "RiskLimitInvalid")
            .Which.Message.Should().StartWith("Max gross exposure").And.Contain(expected);
    }

    [Fact]
    public void Valid_authored_inputs_validate_and_a_position_limit_above_gross_is_only_advisory()
    {
        var document = Golden() with
        {
            CostAssumptions = Costs(10m),
            RiskLimits = new StrategyDesignRiskLimits(MaxPositionNotional: 5_000m, MaxGrossExposure: 1_000m)
        };

        var validation = new StrategyDesignService().Validate(document);

        validation.IsValid.Should().BeTrue();
        validation.Messages.Should().Contain(message => message.Code == "RiskLimitRedundant" && message.Severity == "warning");
    }

    [Fact]
    public void Normalize_canonicalizes_enum_names_and_trace_says_costs_do_not_apply_in_paper()
    {
        var service = new StrategyDesignService();
        var normalized = service.Normalize(Golden() with
        {
            CostAssumptions = Costs(5m) with { CommissionKind = "pershare", FillTiming = "nextbar", FillConservatism = "conservative" }
        });

        normalized.CostAssumptions!.CommissionKind.Should().Be("PerShare");
        normalized.CostAssumptions.FillTiming.Should().Be("NextBar");
        normalized.CostAssumptions.FillConservatism.Should().Be("Conservative");
        var trace = service.BuildRunTrace(normalized, service.Validate(normalized));
        trace.Should().ContainSingle(step => step.StepId == StrategyDesignService.AuthoredCostsTraceStepId)
            .Which.Status.Should().Be("not-applicable-in-paper");
        service.BuildRunTrace(Golden(), service.Validate(Golden()))
            .Should().NotContain(step => step.StepId == StrategyDesignService.AuthoredCostsTraceStepId);
    }

    [Fact]
    public void Max_position_notional_refuses_an_entry_that_would_open_more_and_says_why()
    {
        var strategy = Activate(Golden() with { RiskLimits = new StrategyDesignRiskLimits(MaxPositionNotional: 500m) });
        var ctx = new LimitContext(["TESTX"], portfolioValue: 100_000m);

        Step(strategy, ctx, "TESTX", 101m, day: 0);

        ctx.Placed.Should().BeEmpty("10 x 101 = 1,010 is above the 500 position limit");
        var decision = ((IStrategyDecisionTraceSource)strategy).DecisionTraces.Should().ContainSingle().Subject;
        decision.Decision.Reasons.Should().ContainSingle(reason => reason.ReasonCode == "AUTHORED_POSITION_NOTIONAL_LIMIT")
            .Which.HumanExplanation.Should().Contain("1010.00").And.Contain("500.00");
    }

    [Fact]
    public void Max_position_notional_at_or_above_the_order_admits_it()
    {
        var strategy = Activate(Golden() with { RiskLimits = new StrategyDesignRiskLimits(MaxPositionNotional: 1_010m) });
        var ctx = new LimitContext(["TESTX"], portfolioValue: 100_000m);

        Step(strategy, ctx, "TESTX", 101m, day: 0);

        ctx.Placed.Should().Equal(10L);
    }

    [Fact]
    public void Max_gross_exposure_counts_the_runs_own_holdings_before_admitting_another_entry()
    {
        var document = Golden() with
        {
            Universe = ["AAA", "BBB"],
            RiskLimits = new StrategyDesignRiskLimits(MaxGrossExposure: 1_500m)
        };
        var strategy = Activate(document);
        var ctx = new LimitContext(["AAA", "BBB"], portfolioValue: 100_000m);

        Step(strategy, ctx, "AAA", 101m, day: 0);
        Step(strategy, ctx, "BBB", 101m, day: 0);

        ctx.Placed.Should().Equal([10L], "AAA's 1,010 plus BBB's 1,010 would exceed the 1,500 gross limit");
        ctx.PlacedSymbols.Should().Equal("AAA");
        ((IStrategyDecisionTraceSource)strategy).DecisionTraces.Should().Contain(trace =>
            trace.Input.SubjectId == "BBB" &&
            trace.Decision.Reasons.Any(reason => reason.ReasonCode == "AUTHORED_GROSS_EXPOSURE_LIMIT"));
    }

    [Fact]
    public void Max_daily_loss_stops_entries_for_the_session_but_never_blocks_an_exit()
    {
        var strategy = Activate(Golden() with { RiskLimits = new StrategyDesignRiskLimits(MaxDailyLoss: 500m) });
        var ctx = new LimitContext(["TESTX"], portfolioValue: 100_000m);

        Step(strategy, ctx, "TESTX", 101m, day: 0);           // enter
        ctx.PortfolioValue = 99_000m;
        Step(strategy, ctx, "TESTX", 99m, day: 1);            // exit, though 1,000 is lost this session
        ctx.PortfolioValue = 98_000m;
        Step(strategy, ctx, "TESTX", 102m, day: 2);           // refused: 1,000 lost since the previous session
        Step(strategy, ctx, "TESTX", 103m, day: 3);           // a new session re-anchors; flat equity enters

        ctx.Placed.Should().Equal(10L, -10L, 10L);
        ((IStrategyDecisionTraceSource)strategy).DecisionTraces.Should().Contain(trace =>
            trace.Decision.Reasons.Any(reason => reason.ReasonCode == "AUTHORED_DAILY_LOSS_LIMIT"));
    }

    [Fact]
    public void A_document_without_limits_trades_as_before()
    {
        var strategy = Activate(Golden());
        var ctx = new LimitContext(["TESTX"], portfolioValue: 100_000m);

        Step(strategy, ctx, "TESTX", 101m, day: 0);
        ctx.PortfolioValue = 1m;
        Step(strategy, ctx, "TESTX", 99m, day: 1);
        Step(strategy, ctx, "TESTX", 102m, day: 2);

        ctx.Placed.Should().Equal(10L, -10L, 10L);
    }

    internal static StrategyDesignDocument Golden()
    {
        var trade = new Dictionary<string, string>
        {
            ["instrument"] = "Equity",
            ["direction"] = "Buy",
            ["sizingMethod"] = "FixedShares",
            ["sizingValue"] = "10"
        };
        return new StrategyDesignDocument(
            "strategy-design-golden", "Golden", "Pinned identity fixture", "1", "provider-bars/equities/daily", ["TESTX"],
            [
                new StrategyDesignCell("price-filter", "Price filter", "visual", "filter", "PRICE > 100", ["PRICE"]),
                new StrategyDesignCell("fixed-shares", "Buy", "trade", "trade", "execute buy order", [], trade)
            ],
            [], null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
    }

    private static BacktestRequest GoldenRequest() => new(new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 5), ["TESTX"]);

    internal static CostAndFillSettingsDto Costs(decimal slippageBps) =>
        CostAndFillPresetStore.ToDto(CostAndFillSettings.RequestDefaults with { SlippageBasisPoints = slippageBps });

    private static IBacktestStrategy Activate(StrategyDesignDocument document)
    {
        var service = new StrategyDesignService();
        var normalized = service.Normalize(document);
        DesignerStrategyPlan.TryCompile(normalized, service.Validate(normalized), out var plan, out var failure)
            .Should().BeTrue(failure);
        return new DesignerDocumentStrategy(plan!);
    }

    private static void Step(IBacktestStrategy strategy, LimitContext ctx, string symbol, decimal close, int day)
    {
        ctx.CurrentTime = new DateTimeOffset(2026, 1, 5, 21, 0, 0, TimeSpan.Zero).AddDays(day);
        ctx.Prices[symbol] = close;
        strategy.OnBar(new HistoricalBar(symbol, new DateOnly(2026, 1, 5).AddDays(day), close, close, close, close,
            1_000L, "test", 0L, null), ctx);
        ctx.FillWorkingOrders(strategy);
    }

    /// <summary>A context whose equity a test sets, and whose positions follow the fills it applies.</summary>
    private sealed class LimitContext(IReadOnlyList<string> symbols, decimal portfolioValue) : IBacktestContext
    {
        private readonly Dictionary<string, Position> _positions = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(Guid OrderId, string Symbol, long Quantity)> _working = [];

        public Dictionary<string, decimal> Prices { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<long> Placed { get; } = [];

        public List<string> PlacedSymbols { get; } = [];

        public IReadOnlySet<string> Universe { get; } = new HashSet<string>(symbols, StringComparer.OrdinalIgnoreCase);

        public DateTimeOffset CurrentTime { get; set; } = DateTimeOffset.UnixEpoch;

        public DateOnly CurrentDate => DateOnly.FromDateTime(CurrentTime.UtcDateTime);

        public decimal Cash => PortfolioValue;

        public decimal PortfolioValue { get; set; } = portfolioValue;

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
                    _positions.Remove(orderSymbol);
                else
                    _positions[orderSymbol] = new Position(orderSymbol, updated, Prices[orderSymbol], 0m, 0m);

                strategy.OnOrderFill(
                    new FillEvent(Guid.NewGuid(), orderId, orderSymbol, quantity, Prices[orderSymbol], 0m, CurrentTime), this);
            }

            _working.Clear();
        }

        public decimal? GetLastPrice(string requested) => Prices.TryGetValue(requested, out var price) ? price : null;

        public Guid PlaceMarketOrder(string orderSymbol, long quantity)
        {
            var orderId = Guid.NewGuid();
            Placed.Add(quantity);
            PlacedSymbols.Add(orderSymbol);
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
