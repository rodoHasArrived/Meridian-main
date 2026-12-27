using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Risk;
using Meridian.Risk.Rules;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using ExecutionGateway = Meridian.Execution.PaperTradingGateway;

namespace Meridian.Tests.Risk;

/// <summary>
/// "Why was this order allowed?" A buy of 100 AAPL at $100 (a $10,000 order) goes into a book
/// worth $100,000 that already carries $20,000 of gross exposure, $5,000 of it AAPL. These tests
/// hold each rule to reporting the figure it checked and the limit it checked against when it
/// passes, the validator to keeping one entry per rule, and the order manager to retaining that
/// on the audit entry of the order it let through. An unconfigured rule must never read as
/// headroom, and a refused order must leave no submission entry.
/// </summary>
public sealed class RiskRuleEvaluationEvidenceTests
{
    // --- rules report what they measured when they pass ---

    [Fact]
    public async Task OrderNotional_Pass_ReportsTheNotionalAndTheNearerThreshold()
    {
        var rule = new OrderNotionalRule(Book(), () => 50_000m, () => 25_000m, NullLogger<OrderNotionalRule>.Instance);

        var result = await rule.EvaluateAsync(Buy(quantity: 100m, limitPrice: 100m));

        result.IsApproved.Should().BeTrue();
        result.IsNotApplicable.Should().BeFalse();
        result.ObservedValue.Should().Be(10_000m, "100 shares at a $100 limit");
        result.LimitValue.Should().Be(25_000m, "the escalation band sits below the hard ceiling, so it is the threshold the order stayed under");
        result.Measure.Should().Be("order notional");
    }

    [Fact]
    public async Task GrossExposure_Pass_ReportsTheBookAfterTheOrder()
    {
        var rule = new GrossExposureRule(Book(), () => 40_000m, NullLogger<GrossExposureRule>.Instance);

        var result = await rule.EvaluateAsync(Buy(quantity: 100m, limitPrice: 100m));

        result.IsApproved.Should().BeTrue();
        result.ObservedValue.Should().Be(30_000m, "$20,000 already carried plus a $10,000 buy that adds to a long");
        result.LimitValue.Should().Be(40_000m);
    }

    [Fact]
    public async Task GrossExposure_ReducingOrderOnABookOverItsCeiling_PassesAndSaysTheFigureIsAboveTheLimit()
    {
        // The ceiling was tightened to $15,000 with $20,000 carried. Selling 10 of the 50 AAPL
        // held takes $1,000 off: $19,000, still over, but the desk must be able to unwind.
        var rule = new GrossExposureRule(Book(), () => 15_000m, NullLogger<GrossExposureRule>.Instance);

        var result = await rule.EvaluateAsync(Buy(quantity: 10m, limitPrice: 100m) with { Side = OrderSide.Sell });

        result.IsApproved.Should().BeTrue();
        result.ObservedValue.Should().Be(19_000m);
        result.LimitValue.Should().Be(15_000m);
        result.Measure.Should().Contain("above the limit", "a pass with a figure over its limit must not read as headroom");
    }

    [Fact]
    public async Task SymbolConcentration_Pass_ReportsTheProjectedShare()
    {
        var rule = new SymbolConcentrationRule(Book(), () => 25m, NullLogger<SymbolConcentrationRule>.Instance);

        var result = await rule.EvaluateAsync(Buy(quantity: 100m, limitPrice: 100m));

        result.IsApproved.Should().BeTrue();
        result.Warnings.Should().BeEmpty("15% is under the 20% observe band of a 25% cap");
        result.ObservedValue.Should().Be(15m, "$5,000 held plus $10,000 bought is $15,000 of a $100,000 book");
        result.LimitValue.Should().Be(25m);
    }

    [Fact]
    public async Task SymbolConcentration_InsideTheObserveBand_KeepsItsFiguresWithTheWarning()
    {
        var rule = new SymbolConcentrationRule(Book(), () => 18m, NullLogger<SymbolConcentrationRule>.Instance);

        var result = await rule.EvaluateAsync(Buy(quantity: 100m, limitPrice: 100m));

        result.IsApproved.Should().BeTrue();
        result.Warnings.Should().ContainSingle();
        result.ObservedValue.Should().Be(15m);
        result.LimitValue.Should().Be(18m);
    }

    [Fact]
    public async Task PositionLimit_Pass_ReportsTheProjectedPosition()
    {
        var rule = new PositionLimitRule(Substitute.For<IPositionTracker>(), 100m, NullLogger<PositionLimitRule>.Instance);

        var result = await rule.EvaluateAsync(Buy(quantity: 60m, limitPrice: null));

        result.IsApproved.Should().BeTrue();
        result.ObservedValue.Should().Be(60m, "a flat book plus a 60-share buy");
        result.LimitValue.Should().Be(100m);
    }

    [Fact]
    public async Task BrokerBuyingPower_Pass_ReportsTheOrderAgainstBuyingPowerNotCash()
    {
        var account = Guid.NewGuid();
        var provider = Book(snapshot => snapshot with
        {
            IsBrokerageSnapshot = true,
            FundAccountId = account,
            Cash = 12_000m,
            BuyingPower = 40_000m,
            Currency = "USD"
        });
        var rule = new BrokeragePortfolioStateRule(provider);

        var result = await rule.EvaluateAsync(Buy(quantity: 100m, limitPrice: 100m) with { FundAccountId = account });

        result.IsApproved.Should().BeTrue();
        result.ObservedValue.Should().Be(10_000m);
        result.LimitValue.Should().Be(40_000m, "the broker's buying power is the limit; cash is a different figure");
    }

    [Fact]
    public async Task UnconfiguredRules_SayTheyHadNothingToCheck_AndReportNoFigures()
    {
        var order = Buy(quantity: 1_000_000m, limitPrice: 500m);
        RiskValidationResult[] results =
        [
            await new OrderNotionalRule(Book(), () => null, () => null, NullLogger<OrderNotionalRule>.Instance).EvaluateAsync(order),
            await new GrossExposureRule(Book(), () => null, NullLogger<GrossExposureRule>.Instance).EvaluateAsync(order),
            await new SymbolConcentrationRule(Book(), () => 0m, NullLogger<SymbolConcentrationRule>.Instance).EvaluateAsync(order),
            await new PositionLimitRule(Substitute.For<IPositionTracker>(), 0m, NullLogger<PositionLimitRule>.Instance).EvaluateAsync(order),
            await new BrokeragePortfolioStateRule(Book()).EvaluateAsync(order)
        ];

        results.Should().OnlyContain(result => result.IsApproved && result.IsNotApplicable);
        results.Should().OnlyContain(result => result.ObservedValue == null && result.LimitValue == null);
    }

    // --- the validator keeps one entry per rule ---

    [Fact]
    public async Task ApprovedOrder_ListsEveryRuleInEvaluationOrderWithItsOutcomeAndFigures()
    {
        var validator = new CompositeRiskValidator(
            [
                new StubRule("Notional", RiskValidationResult.ApprovedMeasured(10_000m, 25_000m, "order notional"), priority: 2),
                new StubRule("Unconfigured", RiskValidationResult.NotApplicable(), priority: 3),
                new StubRule("Collar", RiskValidationResult.Approved(), priority: 1),
                new StubRule("Concentration", RiskValidationResult.ApprovedWithWarnings("approaching the cap") with { ObservedValue = 15m, LimitValue = 18m }, priority: 4)
            ],
            NullLogger<CompositeRiskValidator>.Instance);

        var result = await validator.ValidateOrderAsync(Buy(100m, 100m));

        result.IsApproved.Should().BeTrue();
        result.Evaluations.Should().BeEquivalentTo(
            new RiskRuleEvaluation[]
            {
                new("Collar", RiskRuleOutcome.Passed),
                new("Notional", RiskRuleOutcome.Passed, null, 10_000m, 25_000m, "order notional"),
                new("Unconfigured", RiskRuleOutcome.NotApplicable),
                new("Concentration", RiskRuleOutcome.PassedWithWarning, null, 15m, 18m)
            },
            options => options.WithStrictOrdering());
        result.ToSummary().Evaluations.Should().HaveCount(4, "the submitter sees the same entries");
    }

    [Fact]
    public async Task RefusedOrder_StillListsTheRulesThatPassed_BesideTheOneThatRefused()
    {
        var validator = new CompositeRiskValidator(
            [
                new StubRule("Notional", RiskValidationResult.ApprovedMeasured(10_000m, 25_000m, "order notional"), priority: 1),
                new StubRule("Exposure", RiskValidationResult.Rejected("over the ceiling") with { Code = "GROSS_EXPOSURE_EXCEEDED", ObservedValue = 45_000m, LimitValue = 40_000m, Measure = "projected gross exposure" }, priority: 2),
                new StubRule("Pricing", RiskValidationResult.Unmeasurable("no price"), priority: 3),
                new StubRule("Advisory", RiskValidationResult.Rejected("soft limit"), priority: 4, severity: RiskRuleSeverity.Warning),
                new StubRule("Band", RiskValidationResult.Escalated("above the governed band"), priority: 5, severity: RiskRuleSeverity.Escalate)
            ],
            NullLogger<CompositeRiskValidator>.Instance);

        var result = await validator.ValidateOrderAsync(Buy(100m, 100m));

        result.IsApproved.Should().BeFalse();
        result.Evaluations.Select(entry => (entry.RuleName, entry.Outcome)).Should().Equal(
            ("Notional", RiskRuleOutcome.Passed),
            ("Exposure", RiskRuleOutcome.Refused),
            ("Pricing", RiskRuleOutcome.NotMeasured),
            ("Advisory", RiskRuleOutcome.Flagged),
            ("Band", RiskRuleOutcome.Escalated));
        result.Evaluations[1].ObservedValue.Should().Be(45_000m);
        result.Evaluations[1].LimitValue.Should().Be(40_000m);
    }

    [Fact]
    public async Task RuleThatThrows_IsRecordedAsNotMeasured_NeverAsPassed()
    {
        var validator = new CompositeRiskValidator(
            [new StubRule("Steady", RiskValidationResult.Approved(), priority: 1), new ThrowingRule("Flaky")],
            NullLogger<CompositeRiskValidator>.Instance);

        var result = await validator.ValidateOrderAsync(Buy(100m, 100m));

        result.IsApproved.Should().BeFalse();
        result.Evaluations.Single(entry => entry.RuleName == "Flaky").Outcome.Should().Be(RiskRuleOutcome.NotMeasured);
    }

    [Fact]
    public async Task WarningSeverityBreach_AdmitsTheOrder_AndIsRecordedAsFlaggedNotPassed()
    {
        var validator = new CompositeRiskValidator(
            [new StubRule("Advisory", RiskValidationResult.Rejected("soft limit") with { ObservedValue = 12m, LimitValue = 10m }, severity: RiskRuleSeverity.Warning)],
            NullLogger<CompositeRiskValidator>.Instance);

        var result = await validator.ValidateOrderAsync(Buy(100m, 100m));

        result.IsApproved.Should().BeTrue();
        result.Evaluations.Should().ContainSingle().Which.Should().Be(
            new RiskRuleEvaluation("Advisory", RiskRuleOutcome.Flagged, null, 12m, 10m));
    }

    // --- the order manager retains it on the order it let through ---

    [Fact]
    public async Task AdmittedOrder_RetainsEachRulesOutcomeAndFiguresOnItsSubmissionAuditEntry()
    {
        await using var auditTrail = AuditTrail();
        var validator = new CompositeRiskValidator(
            [
                new StubRule("OrderNotional", RiskValidationResult.ApprovedMeasured(1_000m, 25_000m, "order notional"), priority: 1),
                new StubRule("GrossExposure", RiskValidationResult.NotApplicable(), priority: 2),
                new StubRule("PriceCollar", RiskValidationResult.Approved(), priority: 3)
            ],
            NullLogger<CompositeRiskValidator>.Instance);
        using var oms = Oms(validator, auditTrail);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(Sell());

        result.Success.Should().BeTrue(result.ErrorMessage);
        var metadata = (await SubmittedAsync(auditTrail, result.OrderId)).Metadata!;
        metadata["risk.decision"].Should().Be("Approved");
        metadata["risk.rules.evaluated"].Should().Be("3");
        metadata["risk.rule.0.name"].Should().Be("OrderNotional");
        metadata["risk.rule.0.outcome"].Should().Be("Passed");
        metadata["risk.rule.0.observed"].Should().Be("1000");
        metadata["risk.rule.0.limit"].Should().Be("25000");
        metadata["risk.rule.0.measure"].Should().Be("order notional");
        metadata["risk.rule.1.outcome"].Should().Be("NotApplicable");
        metadata.Should().NotContainKey("risk.rule.1.observed", "an unconfigured rule measured nothing, and nothing is not zero");
        metadata["risk.rule.2.outcome"].Should().Be("Passed");
        metadata.Should().NotContainKey("risk.rule.2.observed", "a rule that reports no figure leaves none on record");
        metadata.Keys.Should().NotContain(key => key.StartsWith("violation.", StringComparison.OrdinalIgnoreCase),
            "rule status reads refusals from violation keys; a clean admission must not look like one");
        result.RiskDecision!.Evaluations.Should().HaveCount(3);
    }

    [Fact]
    public async Task RefusedOrder_LeavesNoSubmissionEntry_AndRoutesNothing()
    {
        await using var auditTrail = AuditTrail();
        var validator = new CompositeRiskValidator(
            [
                new StubRule("OrderNotional", RiskValidationResult.ApprovedMeasured(1_000m, 25_000m, "order notional"), priority: 1),
                new StubRule("GrossExposure", RiskValidationResult.Rejected("over the ceiling") with { Code = "GROSS_EXPOSURE_EXCEEDED", ObservedValue = 45_000m, LimitValue = 40_000m, Measure = "projected gross exposure" }, priority: 2)
            ],
            NullLogger<CompositeRiskValidator>.Instance);
        using var oms = Oms(validator, auditTrail);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(Sell());

        result.Success.Should().BeFalse();
        var entries = await auditTrail.GetRecentAsync(20);
        entries.Should().NotContain(entry => entry.Action == "OrderSubmitted");
        var refusal = entries.Single(entry => entry.Action == "OrderRejected").Metadata!;
        refusal["violation.0.rule"].Should().Be("GrossExposure");
        refusal["violation.0.observed"].Should().Be("45000");
        refusal["violation.0.limit"].Should().Be("40000");
        refusal["violation.0.measure"].Should().Be("projected gross exposure", "a figure without its unit cannot be read");
        oms.GetOpenOrders().Should().BeEmpty();
        result.RiskDecision!.Evaluations.Should().Contain(entry => entry.RuleName == "OrderNotional" && entry.Outcome == RiskRuleOutcome.Passed,
            "the submitter of a refused order still sees which rules it cleared");
    }

    [Fact]
    public async Task OrderAdmittedWithNoValidator_SaysRiskWasNotEvaluated_InsteadOfLookingClean()
    {
        await using var auditTrail = AuditTrail();
        using var oms = Oms(validator: null, auditTrail);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(Sell());

        result.Success.Should().BeTrue(result.ErrorMessage);
        var metadata = (await SubmittedAsync(auditTrail, result.OrderId)).Metadata!;
        metadata["risk.decision"].Should().Be("NotEvaluated");
        metadata.Should().NotContainKey("risk.rules.evaluated");
    }

    [Fact]
    public async Task ValidatorThatReportsNoRules_IsRecordedAsNotReported_NotAsZeroRules()
    {
        await using var auditTrail = AuditTrail();
        using var oms = Oms(new OpaqueValidator(), auditTrail);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(Sell());

        result.Success.Should().BeTrue(result.ErrorMessage);
        var metadata = (await SubmittedAsync(auditTrail, result.OrderId)).Metadata!;
        metadata["risk.decision"].Should().Be("Approved");
        metadata["risk.rules.evaluated"].Should().Be("NotReported");
    }

    // --- the ticket shows the same figures before the order is sent ---

    [Fact]
    public async Task Preview_ListsWhatEachRuleMeasured_AndOmitsRulesWithNoFigure()
    {
        var at = DateTimeOffset.Parse("2026-11-10T15:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var risk = new CompositeRiskValidator(
            [
                new StubRule("OrderNotional", RiskValidationResult.ApprovedMeasured(200m, 25_000m, "order notional"), priority: 1),
                new StubRule("GrossExposure", RiskValidationResult.NotApplicable(), priority: 2),
                new StubRule("PriceCollar", RiskValidationResult.Approved(), priority: 3)
            ],
            NullLogger<CompositeRiskValidator>.Instance);
        var prices = Substitute.For<IOrderMarketReferenceSource>();
        prices.GetReference("SPY", OrderSide.Buy).Returns(new OrderMarketReference(100m, at, "test quote"));
        var coverage = Substitute.For<IOrderInstrumentCoverageSource>();
        coverage.IsUsdEquityAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>()).Returns(true);
        var service = new OrderPreviewService(
            Substitute.For<IExecutionGateway>(), Substitute.For<IOrderManager>(), risk, prices,
            NullLogger<OrderPreviewService>.Instance, clock: new FrozenClock(at), coverage: coverage);

        var preview = await service.PreviewAsync(new OrderRequest
        {
            ClientOrderId = "order-1",
            FundAccountId = Guid.NewGuid(),
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 2m,
            LimitPrice = 100m
        });

        preview.CanSubmit.Should().BeTrue();
        preview.Checks.Where(check => check.Code == "RISK_RULE_MEASURED").Should().ContainSingle()
            .Which.Should().Be(new OrderCheck("RISK_RULE_MEASURED", "passed", "OrderNotional: order notional 200 against a limit of 25000."));
        preview.Checks.Should().Contain(check => check.Code == "RISK_CHECKED");

        // The ticket is refused at submit when its revision changes. A figure that moved while
        // staying inside its limit must not do that; a rule that starts to warn must.
        var request = preview.Request;
        async Task<string> RevisionAsync(RiskValidationResult notional) => (await new OrderPreviewService(
                Substitute.For<IExecutionGateway>(), Substitute.For<IOrderManager>(),
                new CompositeRiskValidator([new StubRule("OrderNotional", notional)], NullLogger<CompositeRiskValidator>.Instance),
                prices, NullLogger<OrderPreviewService>.Instance, clock: new FrozenClock(at), coverage: coverage)
            .PreviewAsync(request)).Impact!.Revision;
        var steady = await RevisionAsync(RiskValidationResult.ApprovedMeasured(200m, 25_000m, "order notional"));
        var moved = await RevisionAsync(RiskValidationResult.ApprovedMeasured(200.0001m, 25_000m, "order notional"));
        var warned = await RevisionAsync(RiskValidationResult.ApprovedWithWarnings("approaching the band"));
        moved.Should().Be(steady);
        warned.Should().NotBe(steady);
    }

    private static async Task<ExecutionAuditEntry> SubmittedAsync(ExecutionAuditTrailService auditTrail, string orderId) =>
        (await auditTrail.GetRecentAsync(20)).Single(entry => entry.Action == "OrderSubmitted" && entry.OrderId == orderId);

    private static ExecutionAuditTrailService AuditTrail()
    {
        var root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return new ExecutionAuditTrailService(
            new ExecutionAuditTrailOptions(Path.Combine(root, "audit")), NullLogger<ExecutionAuditTrailService>.Instance);
    }

    private static OrderManagementSystem Oms(IRiskValidator? validator, ExecutionAuditTrailService auditTrail) => new(
        new ExecutionGateway(
            NullLogger<ExecutionGateway>.Instance,
            options: new Meridian.Execution.Adapters.PaperTradingGatewayOptions { AllowScaffoldMarketFills = true }),
        NullLogger<OrderManagementSystem>.Instance,
        riskValidator: validator,
        auditTrail: auditTrail,
        portfolioState: new HeldPosition());

    private static OrderRequest Sell() => new()
    {
        Symbol = "AAPL",
        Side = OrderSide.Sell,
        Type = OrderType.Market,
        Quantity = 1m,
        StrategyId = "strategy-1",
        Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["actor"] = "ops",
            ["runId"] = "run-risk-evidence"
        }
    };

    private static OrderRequest Buy(decimal quantity, decimal? limitPrice) => new()
    {
        Symbol = "AAPL",
        Side = OrderSide.Buy,
        Type = limitPrice.HasValue ? OrderType.Limit : OrderType.Market,
        Quantity = quantity,
        LimitPrice = limitPrice
    };

    private static StubExposureProvider Book(Func<PortfolioExposureSnapshot, PortfolioExposureSnapshot>? adjust = null)
    {
        var snapshot = new PortfolioExposureSnapshot(
            GrossExposure: 20_000m,
            NetExposure: 20_000m,
            PortfolioValue: 100_000m,
            SymbolExposures: new Dictionary<string, SymbolExposure>(StringComparer.OrdinalIgnoreCase)
            {
                ["AAPL"] = new("AAPL", GrossExposure: 5_000m, NetQuantity: 50m, ReferencePrice: 100m, NetNotional: 5_000m)
            },
            AsOf: DateTimeOffset.UtcNow);
        return new StubExposureProvider(adjust?.Invoke(snapshot) ?? snapshot);
    }

    private sealed class FrozenClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubExposureProvider(PortfolioExposureSnapshot snapshot) : IPortfolioExposureProvider
    {
        public PortfolioExposureSnapshot GetSnapshot() => snapshot;
    }

    private sealed class StubRule(
        string ruleName, RiskValidationResult result, int priority = 0, RiskRuleSeverity severity = RiskRuleSeverity.Error) : IRiskRule
    {
        public string RuleName => ruleName;
        public int Priority => priority;
        public RiskRuleSeverity Severity => severity;
        public Task<RiskValidationResult> EvaluateAsync(OrderRequest request, CancellationToken ct = default) => Task.FromResult(result);
    }

    private sealed class ThrowingRule(string ruleName) : IRiskRule
    {
        public string RuleName => ruleName;
        public int Priority => 9;
        public Task<RiskValidationResult> EvaluateAsync(OrderRequest request, CancellationToken ct = default) =>
            throw new InvalidOperationException("feed down");
    }

    /// <summary>A validator outside the rule engine: it decides, and says nothing about how.</summary>
    private sealed class OpaqueValidator : IRiskValidator
    {
        public Task<RiskValidationResult> ValidateOrderAsync(OrderRequest request, CancellationToken ct = default) =>
            Task.FromResult(RiskValidationResult.Approved());
    }

    private sealed class HeldPosition : IPortfolioState
    {
        public decimal Cash => 100_000m;
        public decimal PortfolioValue => 100_000m;
        public decimal UnrealisedPnl => 0m;
        public decimal RealisedPnl => 0m;
        public IReadOnlyDictionary<string, IPosition> Positions { get; } =
            new Dictionary<string, IPosition>(StringComparer.OrdinalIgnoreCase) { ["AAPL"] = new Held("AAPL", 10) };
    }

    private sealed record Held(
        string Symbol, long Quantity, decimal AverageCostBasis = 100m, decimal UnrealizedPnl = 0m, decimal RealizedPnl = 0m) : IPosition;
}
