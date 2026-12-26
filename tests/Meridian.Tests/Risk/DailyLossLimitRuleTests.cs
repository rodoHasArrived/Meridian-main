using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Meridian.Risk;
using Meridian.Risk.Rules;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Risk;

/// <summary>
/// Covers the pre-trade daily loss limit: opening orders are refused once the day's loss reaches
/// the configured limit, confirmed reductions still pass, an unconfigured rule approves, and a day
/// that cannot be measured refuses opening orders only while a limit is configured.
/// </summary>
public sealed class DailyLossLimitRuleTests
{
    private static readonly DateOnly Today = new(2026, 12, 24);

    private static OrderRequest Buy(decimal quantity = 10m) => new()
    {
        Symbol = "AAPL",
        Side = OrderSide.Buy,
        Type = OrderType.Market,
        Quantity = quantity,
    };

    private static DailyLossLimitRule Rule(
        IDailyPnlSource source,
        decimal? maxDailyLoss,
        bool confirmedReduction = false) =>
        new(
            source,
            new DailyLossLimitOptions { MaxDailyLoss = maxDailyLoss },
            _ => confirmedReduction,
            NullLogger<DailyLossLimitRule>.Instance);

    [Fact]
    public async Task Unconfigured_ApprovesWithoutMeasuring()
    {
        var source = new StubSource(DailyPnlMeasurement.Measured(Today, -1_000_000m, DateTimeOffset.UtcNow));

        var result = await Rule(source, maxDailyLoss: null).EvaluateAsync(Buy());

        result.IsApproved.Should().BeTrue();
        result.IsNotApplicable.Should().BeTrue("an unset limit checks nothing, the convention every pre-trade limit follows");
        source.Reads.Should().Be(0, "an unconfigured rule must not take a trading-day anchor");
    }

    [Fact]
    public async Task LossBelowTheLimit_ApprovesAndReportsTheMeasuredLoss()
    {
        var source = new StubSource(DailyPnlMeasurement.Measured(Today, -400m, DateTimeOffset.UtcNow));

        var result = await Rule(source, maxDailyLoss: 1_000m).EvaluateAsync(Buy());

        result.IsApproved.Should().BeTrue();
        result.ObservedValue.Should().Be(400m);
        result.LimitValue.Should().Be(1_000m);
    }

    [Fact]
    public async Task ProfitableDay_ReportsNoLoss()
    {
        var source = new StubSource(DailyPnlMeasurement.Measured(Today, 2_500m, DateTimeOffset.UtcNow));

        var result = await Rule(source, maxDailyLoss: 1_000m).EvaluateAsync(Buy());

        result.IsApproved.Should().BeTrue();
        result.ObservedValue.Should().Be(0m, "a gain is not a negative loss");
    }

    [Theory]
    [InlineData(-1_000)]
    [InlineData(-1_000.01)]
    [InlineData(-25_000)]
    public async Task LimitReached_RejectsAnOpeningOrder(double dailyPnl)
    {
        var source = new StubSource(DailyPnlMeasurement.Measured(Today, (decimal)dailyPnl, DateTimeOffset.UtcNow));

        var result = await Rule(source, maxDailyLoss: 1_000m).EvaluateAsync(Buy());

        result.IsApproved.Should().BeFalse("the limit binds at the limit, not only beyond it");
        result.IsUnmeasurable.Should().BeFalse("a measured breach is a breach, not a data gap");
        result.Code.Should().Be(DailyLossLimitRule.LimitReachedCode);
        result.ObservedValue.Should().Be(-(decimal)dailyPnl);
        result.LimitValue.Should().Be(1_000m);
        result.RejectReason.Should().Contain("2026-12-24");
    }

    [Fact]
    public async Task LimitReached_AdmitsAConfirmedReductionWithAFlag()
    {
        var source = new StubSource(DailyPnlMeasurement.Measured(Today, -5_000m, DateTimeOffset.UtcNow));

        var result = await Rule(source, maxDailyLoss: 1_000m, confirmedReduction: true)
            .EvaluateAsync(Buy() with { Side = OrderSide.Sell });

        result.IsApproved.Should().BeTrue("refusing a reduction cannot protect the day's loss; it can only enlarge it");
        result.Code.Should().Be(DailyLossLimitRule.ReductionAdmittedCode);
        result.Warnings.Should().ContainSingle().Which.Should().Contain("only reduces an existing position");
        result.ObservedValue.Should().Be(5_000m);
    }

    [Fact]
    public async Task UnmeasurableDay_WithALimitConfigured_RefusesAnOpeningOrderAsUnmeasurable()
    {
        var source = new StubSource(DailyPnlMeasurement.Unmeasurable(Today, "no live mark is available for held position MSFT."));

        var result = await Rule(source, maxDailyLoss: 1_000m).EvaluateAsync(Buy());

        result.IsApproved.Should().BeFalse("a loss limit an unmeasured book sails past is not a limit");
        result.IsUnmeasurable.Should().BeTrue("no breach was established, only a missing measurement");
        result.Code.Should().Be(DailyLossLimitRule.UnmeasurableCode);
        result.RejectReason.Should().Contain("MSFT");
    }

    [Fact]
    public async Task UnmeasurableDay_StillAdmitsAConfirmedReduction()
    {
        var source = new StubSource(DailyPnlMeasurement.Unmeasurable(Today, "portfolio state is unavailable."));

        var result = await Rule(source, maxDailyLoss: 1_000m, confirmedReduction: true).EvaluateAsync(Buy());

        result.IsApproved.Should().BeTrue();
        result.Code.Should().Be(DailyLossLimitRule.ReductionAdmittedCode);
    }

    [Fact]
    public async Task ThroughTheCompositeValidator_ABreachBlocksTheOrderUnderTheRuleName()
    {
        var source = new StubSource(DailyPnlMeasurement.Measured(Today, -1_500m, DateTimeOffset.UtcNow));
        var validator = new CompositeRiskValidator(
            [Rule(source, maxDailyLoss: 1_000m)],
            NullLogger<CompositeRiskValidator>.Instance);

        var result = await validator.ValidateOrderAsync(Buy());

        result.IsApproved.Should().BeFalse();
        result.Violations.Should().ContainSingle()
            .Which.Should().Match<RiskViolation>(violation =>
                violation.RuleName == "DailyLossLimit"
                && violation.Code == DailyLossLimitRule.LimitReachedCode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Options_RefuseALimitNoLossCanReach(double limit)
    {
        var options = new DailyLossLimitOptions { MaxDailyLoss = (decimal)limit };

        options.Invoking(o => o.Validate()).Should().Throw<InvalidOperationException>()
            .WithMessage($"*{DailyLossLimitOptions.SectionName}:MaxDailyLoss*");

        FluentActions.Invoking(() => new DailyLossLimitRule(
                new StubSource(DailyPnlMeasurement.Measured(Today, 0m, DateTimeOffset.UtcNow)),
                options,
                _ => false,
                NullLogger<DailyLossLimitRule>.Instance))
            .Should().Throw<InvalidOperationException>("an unenforceable limit must fail composition, not arm silently");
    }

    [Fact]
    public void Options_AcceptAnUnsetOrPositiveLimit()
    {
        new DailyLossLimitOptions().Validate().MaxDailyLoss.Should().BeNull();
        new DailyLossLimitOptions { MaxDailyLoss = 0.01m }.Validate().MaxDailyLoss.Should().Be(0.01m);
    }

    private sealed class StubSource(DailyPnlMeasurement measurement) : IDailyPnlSource
    {
        public int Reads { get; private set; }

        public DailyPnlMeasurement Measure()
        {
            Reads++;
            return measurement;
        }
    }
}
