using System.Text.Json;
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

namespace Meridian.Tests.Execution;

/// <summary>
/// A suggested size is one that was itself checked in full and passed. The search changes nothing, does
/// not guess past a rule it cannot read, and never calls a size the largest without having checked.
/// </summary>
public sealed class OrderSizeSearchTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 10, 15, 0, 0, TimeSpan.Zero);
    private static readonly Guid Account = Guid.Parse("7a31dbe1-685a-4356-abec-5ce42e6a39bf");

    [Fact]
    public async Task ASimpleCeiling_ReturnsAConfirmedPassingSize()
    {
        var rule = new SizeRule(quantity => quantity <= 37m);

        var found = await FindAsync(100m, rule);

        found.Status.Should().Be("Found");
        found.Quantity.Should().Be("37");
        rule.Seen[^1].Should().Be(37m, "the answer is the last thing checked");
        found.IsLargest.Should().BeFalse("not every size above 37 was checked");
        found.Detail.Should().StartWith("A size that passes");
        found.SizesChecked.Should().Be(rule.Seen.Count).And.BeLessThanOrEqualTo(OrderSizeSearch.MaxEvaluations);
    }

    [Fact]
    public async Task OnlyWhenEveryLargerSizeWasRefused_IsItCalledTheLargest()
    {
        var found = await FindAsync(4m, new SizeRule(quantity => quantity <= 3m));

        found.Quantity.Should().Be("3");
        found.IsLargest.Should().BeTrue();
        found.Detail.Should().StartWith("The largest size");
    }

    [Fact]
    public async Task ARuleThatPassesInIslands_NeverYieldsASizeThatWasRefused()
    {
        // Passes at 1-10 and again at 60-70: the search may miss the upper island but must not bridge the gap.
        bool Passes(decimal quantity) => quantity is <= 10m or (>= 60m and <= 70m);
        for (var requested = 71m; requested <= 140m; requested += 7m)
        {
            var found = await FindAsync(requested, new SizeRule(Passes));
            if (found.Quantity is { } quantity)
            {
                Passes(decimal.Parse(quantity, System.Globalization.CultureInfo.InvariantCulture)).Should().BeTrue();
                found.IsLargest.Should().BeFalse();
            }
        }
    }

    [Fact]
    public async Task WhenNothingCheckedPasses_NoSizeIsOffered_AndNoneIsRuledOut()
    {
        var found = await FindAsync(100m, new SizeRule(_ => false));

        found.Status.Should().Be("NoneFound");
        found.Quantity.Should().BeNull();
        found.Detail.Should().Contain("could still pass");
    }

    [Fact]
    public async Task AVeryLargeOrder_StaysWithinTheEvaluationBound()
    {
        var rule = new SizeRule(quantity => quantity <= 123_456_789m);

        var found = await FindAsync(9_999_999_999m, rule);

        rule.Seen.Should().HaveCountLessThanOrEqualTo(OrderSizeSearch.MaxEvaluations);
        if (found.Quantity is { } quantity)
            decimal.Parse(quantity, System.Globalization.CultureInfo.InvariantCulture).Should().BeLessThanOrEqualTo(123_456_789m);
    }

    [Fact]
    public async Task ARuleThatCannotMeasureTheOrder_StopsTheSearchAtOnce()
    {
        var size = new SizeRule(quantity => quantity <= 10m);
        var unknown = new FixedRule("SymbolConcentration", RiskValidationResult.Unmeasurable("No price for SPY."));

        var found = await FindAsync(100m, size, unknown);

        found.Status.Should().Be("NotOffered");
        found.Quantity.Should().BeNull();
        found.Detail.Should().Contain("No price for SPY.");
        size.Seen.Should().Equal(100m);
    }

    [Fact]
    public async Task ARuleThatStopsMeasuringAtASmallerSize_OffersNone()
    {
        var found = await FindAsync(100m, new SizeRule(quantity => quantity <= 10m),
            new ConditionalRule(quantity => quantity < 60m, RiskValidationResult.Unmeasurable("The feed went stale.")));

        found.Status.Should().Be("NotOffered");
        found.Quantity.Should().BeNull();
        found.Detail.Should().Contain("The feed went stale.");
    }

    [Fact]
    public async Task BehindABroker_AnUnknownAccountPermissionStopsTheSearch()
    {
        var rule = new SizeRule(quantity => quantity <= 10m);
        var preview = Service(new CompositeRiskValidator([rule], NullLogger<CompositeRiskValidator>.Instance),
            Substitute.For<IOrderManager>(), Substitute.For<IExecutionGateway>(), new FixedClock());

        var found = await OrderSizeSearch.FindAsync(preview, Order(100m), simulated: false);

        found.Status.Should().Be("NotOffered");
        found.Detail.Should().Contain("Account permission unknown");
        rule.Seen.Should().Equal(100m);
    }

    [Theory]
    [InlineData("PRICE_COLLAR_EXCEEDED")]
    [InlineData("ORDER_RATE_EXCEEDED")]
    [InlineData("A_RULE_ADDED_LATER")]
    public async Task ARefusalThatIsNotAboutSize_OffersNoneAndSaysWhy(string code)
    {
        var found = await FindAsync(100m, new FixedRule("Other", RiskValidationResult.Rejected("The reason.") with { Code = code }));

        found.Status.Should().Be("NotOffered");
        found.SizesChecked.Should().Be(1);
        found.Detail.Should().Contain("The reason.");
    }

    [Fact]
    public async Task ASizeThatWouldNeedApproval_DoesNotCountAsPassing()
    {
        var approval = new ConditionalRule(quantity => quantity > 5m,
            RiskValidationResult.Escalated("Needs approval.") with { Code = OrderNotionalRule.EscalatedCode });

        var found = await FindAsync(100m, new SizeRule(quantity => quantity <= 50m), approval);

        found.Quantity.Should().Be("5");
    }

    [Fact]
    public async Task ASizeInsideTheConcentrationWarningBand_PassesAndCarriesItsWarning()
    {
        // 8.5% held against a 10% cap: 15 more shares reach it, and every size passes with "approaching".
        var found = await FindAsync(35m, Concentration(portfolioValue: 100_000m, held: 85m));

        found.Status.Should().Be("Found");
        found.Quantity.Should().Be("15");
        found.Detail.Should().Contain("It passes with a warning").And.Contain("approaching the 10.00% cap");
    }

    [Fact]
    public async Task TheLargestSize_CountsSizesThatPassWithAWarning()
    {
        // 5 shares reach the cap and 4 reach the warning band.
        var found = await FindAsync(6m, Concentration(portfolioValue: 5_000m, held: 0m));

        found.Quantity.Should().Be("5");
        found.IsLargest.Should().BeTrue();
    }

    [Fact]
    public async Task ASizeOverAnAdvisoryLimit_DoesNotPass_ButIsNotCalledUnsendable()
    {
        var advisory = new SizeRule(_ => false, RiskRuleSeverity.Warning);

        var found = await FindAsync(8m, new SizeRule(quantity => quantity <= 5m), advisory);

        found.Status.Should().Be("NoneFound");
        found.Detail.Should().Contain("advisory limit only");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-100)]
    public async Task AnExhaustedPortfolio_IsNotSearchedBySize(int portfolioValue)
    {
        var found = await FindAsync(100m, Concentration(portfolioValue, held: 10m));

        found.Status.Should().Be("NotOffered");
        found.SizesChecked.Should().Be(1);
        found.Detail.Should().Contain("portfolio value is exhausted");
    }

    [Fact]
    public async Task AnExhaustedPortfolio_StillAllowsASmallerOrderThatOnlyReduces()
    {
        // Buying 100 against 10 short crosses to long. Buying fewer than 20 leaves a smaller position.
        var found = await FindAsync(100m, Concentration(portfolioValue: 0m, held: -10m));

        found.Status.Should().Be("Found");
        decimal.Parse(found.Quantity!, System.Globalization.CultureInfo.InvariantCulture).Should().BeLessThan(20m);
    }

    [Fact]
    public async Task ChangedConditionsAtTheFinalCheck_OfferNone()
    {
        var passes = 0;
        var found = await FindAsync(4m, new SizeRule(quantity => quantity <= 3m && (quantity != 3m || ++passes == 1)));

        found.Status.Should().Be("NotOffered");
        found.Quantity.Should().BeNull();
    }

    [Fact]
    public async Task MultiLegAndDollarOrders_AreNotSized()
    {
        var preview = Substitute.For<IOrderPreviewService>();

        var legs = await OrderSizeSearch.FindAsync(preview, Order(10m) with { Legs = [new OrderLeg { Symbol = "SPY", Side = OrderSide.Buy, RatioQuantity = 1m }] }, simulated: true);

        legs.Status.Should().Be("NotOffered");
        await preview.DidNotReceive().PreviewAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Searching_ReservesParksRecordsAndSendsNothing()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var audit = new ExecutionAuditTrailService(new ExecutionAuditTrailOptions(Path.Combine(root, "audit")),
                NullLogger<ExecutionAuditTrailService>.Instance);
            await using var journal = new ExecutionJournal(Path.Combine(root, "journal"));
            var clock = new FixedClock();
            // One order a minute: a single reservation leaking out of the search would use it up.
            var throttle = new OrderRateThrottle(() => 1, NullLogger<OrderRateThrottle>.Instance, clock);
            var queue = new RiskEscalationQueueService(NullLogger<RiskEscalationQueueService>.Instance,
                options: new RiskEscalationQueueOptions(Path.Combine(root, "escalations.json")));
            var risk = new CompositeRiskValidator(
                [new SizeRule(quantity => quantity <= 3m), throttle, new ConditionalRule(quantity => quantity > 2m,
                    RiskValidationResult.Escalated("Needs approval.") with { Code = OrderNotionalRule.EscalatedCode })],
                NullLogger<CompositeRiskValidator>.Instance, escalationQueue: queue);
            var gateway = Substitute.For<IExecutionGateway>();
            gateway.GatewayId.Returns("paper");
            await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
                riskValidator: risk, auditTrail: audit, portfolioState: new PaperTradingPortfolio(100_000m), journal: journal);
            var preview = Service(risk, oms, gateway, clock);

            var found = await OrderSizeSearch.FindAsync(preview, Order(100m), simulated: true);

            found.Quantity.Should().Be("2", JsonSerializer.Serialize(found));
            await gateway.DidNotReceive().SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
            (await audit.GetAllAsync()).Should().BeEmpty();
            (await journal.OrdersAsync(Account)).Should().BeEmpty();
            oms.GetOpenOrders().Should().BeEmpty();
            oms.GetAllRetainedOrderStates().Should().BeEmpty();
            queue.GetPending().Should().BeEmpty();
            (await throttle.EvaluateAsync(Order(1m))).IsApproved.Should().BeTrue("the one order a minute is still free");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void SizeCodes_MatchTheRulesThatRaiseThem()
    {
        OrderSizeSearch.SizeCodes.Should().Contain([OrderNotionalRule.ExceededCode, OrderNotionalRule.EscalatedCode,
            SymbolConcentrationRule.ExceededCode, FatFingerRule.QuantityCode]);
        OrderSizeSearch.SizeCodes.Should().NotContain([FatFingerRule.PriceDeviationCode, FatFingerRule.UnmeasurableCode,
            OrderRateThrottle.RateExceededCode, SymbolConcentrationRule.PortfolioValueExhaustedCode, RequiredLiveLimitsRule.RejectionCode, CompositeRiskValidator.EvaluationFailedCode]);
    }

    private static Task<OrderSizeSuggestion> FindAsync(decimal quantity, params IRiskRule[] rules)
    {
        var gateway = Substitute.For<IExecutionGateway>();
        var risk = new CompositeRiskValidator(rules, NullLogger<CompositeRiskValidator>.Instance);
        return OrderSizeSearch.FindAsync(Service(risk, Substitute.For<IOrderManager>(), gateway, new FixedClock()), Order(quantity), simulated: true);
    }

    private static SymbolConcentrationRule Concentration(decimal portfolioValue, decimal held) => new(
        new FixedBook(new PortfolioExposureSnapshot(Math.Abs(held) * 100m, held * 100m, portfolioValue,
            new Dictionary<string, SymbolExposure>(StringComparer.OrdinalIgnoreCase)
            {
                ["SPY"] = new("SPY", Math.Abs(held) * 100m, held, 100m, held * 100m,
                    new Dictionary<string, decimal> { [Account.ToString("D")] = held * 100m })
            }, At)), () => 10m, NullLogger<SymbolConcentrationRule>.Instance);

    private sealed class FixedBook(PortfolioExposureSnapshot snapshot) : IPortfolioExposureProvider
    {
        public PortfolioExposureSnapshot GetSnapshot() => snapshot;
        public decimal? TryGetReferencePrice(string symbol) => 100m;
    }

    private static OrderPreviewService Service(IRiskValidator risk, IOrderManager orders, IExecutionGateway gateway, TimeProvider clock)
    {
        var prices = Substitute.For<IOrderMarketReferenceSource>();
        prices.GetReference("SPY", OrderSide.Buy).Returns(new OrderMarketReference(100m, At, "test quote"));
        var coverage = Substitute.For<IOrderInstrumentCoverageSource>();
        coverage.IsUsdEquityAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>()).Returns(true);
        coverage.ResolveUsdEquityIdAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>()).Returns((Guid?)Guid.Parse("c7825372-0e9f-4352-950e-cb87db94e4c5"));
        return new OrderPreviewService(gateway, orders, risk, prices, NullLogger<OrderPreviewService>.Instance, clock: clock, coverage: coverage);
    }

    private static OrderRequest Order(decimal quantity) => new()
    {
        FundAccountId = Account,
        Symbol = "SPY",
        Side = OrderSide.Buy,
        Type = OrderType.Market,
        Quantity = quantity,
        ClientOrderId = "size-search"
    };

    private sealed class SizeRule(Func<decimal, bool> passes, RiskRuleSeverity severity = RiskRuleSeverity.Error) : IRiskRule
    {
        public List<decimal> Seen { get; } = [];
        public string RuleName => severity == RiskRuleSeverity.Error ? "FatFinger" : "AdvisoryFatFinger";
        public RiskRuleSeverity Severity => severity;
        public Task<RiskValidationResult> EvaluateAsync(OrderRequest request, CancellationToken ct = default)
        {
            Seen.Add(request.Quantity);
            return Task.FromResult(passes(request.Quantity) ? RiskValidationResult.Approved()
                : RiskValidationResult.Rejected("Too many units.") with { Code = FatFingerRule.QuantityCode });
        }
    }

    private sealed class ConditionalRule(Func<decimal, bool> raises, RiskValidationResult result) : IRiskRule
    {
        public string RuleName => "OrderNotional";
        public Task<RiskValidationResult> EvaluateAsync(OrderRequest request, CancellationToken ct = default) =>
            Task.FromResult(raises(request.Quantity) ? result : RiskValidationResult.Approved());
    }

    private sealed class FixedRule(string name, RiskValidationResult result) : IRiskRule
    {
        public string RuleName => name;
        public Task<RiskValidationResult> EvaluateAsync(OrderRequest request, CancellationToken ct = default) => Task.FromResult(result);
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => At;
    }
}
