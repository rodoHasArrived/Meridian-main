using FluentAssertions;
using Meridian.Execution.Models;
using Meridian.Execution.PreTradeRisk;
using Meridian.Execution.Sdk;
using Meridian.Risk;
using Meridian.Risk.Rules;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Risk;

/// <summary>
/// Covers the enforced pre-trade risk composition: Meridian.Risk's
/// <see cref="CompositeRiskValidator"/> assembled from the operator-tuned guardrails —
/// the same shape the workstation registers as the <c>IRiskValidator</c> the OMS invokes.
/// </summary>
public sealed class EnforcedRiskValidatorCompositionTests
{
    private static OrderRequest CreateBuyOrder(decimal quantity = 10m, string symbol = "AAPL") => new()
    {
        Symbol = symbol,
        Side = OrderSide.Buy,
        Type = OrderType.Market,
        Quantity = quantity,
    };

    private static IServiceProvider ServicesWithPortfolio(
        decimal portfolioValue,
        decimal realisedPnl,
        decimal unrealisedPnl)
    {
        var portfolio = Substitute.For<IPortfolioState>();
        portfolio.PortfolioValue.Returns(portfolioValue);
        portfolio.RealisedPnl.Returns(realisedPnl);
        portfolio.UnrealisedPnl.Returns(unrealisedPnl);
        // Status builders read the position book; an unstubbed member would return null.
        portfolio.Positions.Returns(new Dictionary<string, Meridian.Execution.Sdk.IPosition>(StringComparer.OrdinalIgnoreCase));

        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(IPortfolioState)).Returns(portfolio);
        return services;
    }

    private static RiskRuleRuntimeService CreateRuntime(IServiceProvider services)
    {
        var snapshotPath = Path.Combine(
            Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"), "risk-rules.json");
        return new RiskRuleRuntimeService(
            services,
            NullLogger<RiskRuleRuntimeService>.Instance,
            new RiskRuleRuntimeOptions(snapshotPath));
    }

    /// <summary>Mutable book so a test can move the portfolio between evaluations.</summary>
    private sealed class MutableBook
    {
        public decimal Value { get; set; }
        public decimal RealisedPnl { get; set; }
        public decimal UnrealisedPnl { get; set; }

        public void Set(decimal value, decimal pnl)
        {
            Value = value;
            RealisedPnl = pnl;
            UnrealisedPnl = 0m;
        }
    }

    private static IServiceProvider ServicesWithBook(MutableBook book, object? auditTrail = null)
    {
        var portfolio = Substitute.For<IPortfolioState>();
        portfolio.PortfolioValue.Returns(_ => book.Value);
        portfolio.RealisedPnl.Returns(_ => book.RealisedPnl);
        portfolio.UnrealisedPnl.Returns(_ => book.UnrealisedPnl);
        portfolio.Positions.Returns(new Dictionary<string, Meridian.Execution.Sdk.IPosition>(StringComparer.OrdinalIgnoreCase));

        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(IPortfolioState)).Returns(portfolio);
        if (auditTrail is not null)
        {
            services.GetService(typeof(Meridian.Execution.Services.ExecutionAuditTrailService)).Returns(auditTrail);
        }

        return services;
    }

    private static string NewSnapshotDirectory() =>
        Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"risk-hwm-{Guid.NewGuid():N}");

    private static RiskRuleRuntimeService CreateRuntimeIn(IServiceProvider services, string directory) =>
        new(
            services,
            NullLogger<RiskRuleRuntimeService>.Instance,
            new RiskRuleRuntimeOptions(Path.Combine(directory, "risk-rules.json")));

    private static CompositeRiskValidator CreateEnforcedValidator(
        RiskRuleRuntimeService runtime,
        params IRiskRule[] extraRules)
    {
        // Mirrors the workstation registration: drawdown first, order-rate second,
        // then any additional rules.
        var rules = new List<IRiskRule>
        {
            new DrawdownGuardrailRule(runtime),
            new OrderRateThrottle(() => runtime.MaxOrdersPerMinute, NullLogger<OrderRateThrottle>.Instance),
        };
        rules.AddRange(extraRules);
        return new CompositeRiskValidator(rules, NullLogger<CompositeRiskValidator>.Instance);
    }

    [Fact]
    public async Task ValidateOrderAsync_WithBreachedDrawdown_RejectsOrder()
    {
        // -6% drawdown breaches the default 5% threshold.
        var runtime = CreateRuntime(ServicesWithPortfolio(100_000m, -6_000m, 0m));
        var validator = CreateEnforcedValidator(runtime);

        var result = await validator.ValidateOrderAsync(CreateBuyOrder());

        result.IsApproved.Should().BeFalse();
        result.RejectReason.Should().Contain("Drawdown circuit breaker");
    }

    [Theory]
    [InlineData(OrderSide.Sell, 40, 0, true)]
    [InlineData(OrderSide.Sell, 100, 0, true)]
    [InlineData(OrderSide.Sell, 101, 0, false)]
    [InlineData(OrderSide.Sell, 40, 70, false)]
    [InlineData(OrderSide.Buy, 1, 0, false)]
    public async Task ValidateOrderAsync_WithBreachedDrawdown_AdmitsOnlyAConfirmedReduction(
        OrderSide side, int quantity, int alreadyWorking, bool admitted)
    {
        var validator = CreateEnforcedValidator(CreateRuntime(ServicesInDrawdownHolding100(alreadyWorking)));

        var result = await validator.ValidateOrderAsync(CreateBuyOrder(quantity) with { Side = side });

        result.IsApproved.Should().Be(admitted, result.RejectReason);
        if (!admitted)
            result.RejectReason.Should().Contain("Drawdown circuit breaker");
    }

    [Fact]
    public async Task ValidateOrderAsync_WithBreachedDrawdownAndNoViewOfWorkingOrders_RefusesTheReduction()
    {
        var validator = CreateEnforcedValidator(CreateRuntime(ServicesInDrawdownHolding100(alreadyWorking: null)));

        var result = await validator.ValidateOrderAsync(CreateBuyOrder(40m) with { Side = OrderSide.Sell });

        result.IsApproved.Should().BeFalse("a reduction that cannot be proven is treated as new risk");
    }

    [Theory]
    [InlineData("order_class", "bracket")]
    [InlineData("orderClass", "OTO")]
    [InlineData("take_profit.limit_price", "90")]
    [InlineData("alpaca:stop_loss_stop_price", "110")]
    public async Task ValidateOrderAsync_WithBreachedDrawdown_RefusesAReductionThatCarriesChildOrders(string key, string value)
    {
        var validator = CreateEnforcedValidator(CreateRuntime(ServicesInDrawdownHolding100(alreadyWorking: 0)));

        var result = await validator.ValidateOrderAsync(CreateBuyOrder(100m) with
        {
            Side = OrderSide.Sell,
            Metadata = new Dictionary<string, string> { [key] = value }
        });

        result.IsApproved.Should().BeFalse("a child buy could open a new position after the parent flattens this one");
    }

    private static IServiceProvider ServicesInDrawdownHolding100(int? alreadyWorking)
    {
        var held = Substitute.For<Meridian.Execution.Sdk.IPosition>();
        held.Symbol.Returns("AAPL");
        held.Quantity.Returns(100L);
        held.ExactQuantity.Returns(100m);
        held.OwnerQuantities.Returns(new Dictionary<string, decimal>());
        var portfolio = Substitute.For<IPortfolioState>();
        portfolio.PortfolioValue.Returns(100_000m);
        portfolio.RealisedPnl.Returns(-6_000m);
        portfolio.Positions.Returns(new Dictionary<string, Meridian.Execution.Sdk.IPosition>(StringComparer.OrdinalIgnoreCase) { ["AAPL"] = held });
        var controls = new Meridian.Execution.Services.ExecutionOperatorControlService(
            new Meridian.Execution.Services.ExecutionOperatorControlOptions(NewSnapshotDirectory()),
            NullLogger<Meridian.Execution.Services.ExecutionOperatorControlService>.Instance)
        {
            WorkingReductionQuantityProbe = alreadyWorking is { } working ? (_, _) => working : null
        };

        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(IPortfolioState)).Returns(portfolio);
        services.GetService(typeof(Meridian.Execution.Services.ExecutionOperatorControlService)).Returns(controls);
        return services;
    }

    [Fact]
    public async Task RequiredLiveLimits_RefuseALiveOrderUntilNotionalAndGrossLimitsAreSet()
    {
        var runtime = CreateRuntime(ServicesWithPortfolio(100_000m, 0m, 0m));
        RequiredLiveLimitsRule Rule(bool live) => new(
            () => live,
            () => runtime.GetInactiveControls().Where(control => control.RequiredForLive).Select(control => control.RuleName).ToArray(),
            _ => false,
            NullLogger<RequiredLiveLimitsRule>.Instance);

        var refused = await Rule(live: true).EvaluateAsync(CreateBuyOrder());
        var paper = await Rule(live: false).EvaluateAsync(CreateBuyOrder());
        await runtime.UpdateConfigAsync("GrossExposure", new RiskRuleConfigUpdateRequest(MaxGrossExposure: 50_000m), actor: "test");
        var stillRefused = await Rule(live: true).EvaluateAsync(CreateBuyOrder());
        await runtime.UpdateConfigAsync("OrderNotional", new RiskRuleConfigUpdateRequest(MaxOrderNotional: 5_000m), actor: "test");
        var admitted = await Rule(live: true).EvaluateAsync(CreateBuyOrder());

        refused.IsApproved.Should().BeFalse();
        refused.Code.Should().Be(RequiredLiveLimitsRule.RejectionCode);
        refused.RejectReason.Should().Contain("GrossExposure").And.Contain("OrderNotional");
        paper.IsApproved.Should().BeTrue("unset limits stay advisory on paper");
        stillRefused.RejectReason.Should().Contain("OrderNotional").And.NotContain("GrossExposure");
        admitted.IsApproved.Should().BeTrue();
    }

    [Fact]
    public async Task RequiredLiveLimits_StillAdmitAConfirmedReduction()
    {
        var rule = new RequiredLiveLimitsRule(
            () => true, () => ["GrossExposure"], _ => true, NullLogger<RequiredLiveLimitsRule>.Instance);

        (await rule.EvaluateAsync(CreateBuyOrder())).IsApproved.Should().BeTrue();
    }

    [Fact]
    public async Task ValidateOrderAsync_WithHealthyPortfolio_EnforcesOperatorTunedOrderRate()
    {
        var runtime = CreateRuntime(ServicesWithPortfolio(100_000m, 2_000m, 0m));
        await runtime.UpdateConfigAsync(
            "OrderRateThrottle",
            new RiskRuleConfigUpdateRequest(MaxOrdersPerMinute: 2),
            actor: "test");
        var validator = CreateEnforcedValidator(runtime);

        (await validator.ValidateOrderAsync(CreateBuyOrder())).IsApproved.Should().BeTrue();
        (await validator.ValidateOrderAsync(CreateBuyOrder())).IsApproved.Should().BeTrue();

        var third = await validator.ValidateOrderAsync(CreateBuyOrder());
        third.IsApproved.Should().BeFalse();
        third.RejectReason.Should().Contain("Order rate limit");
    }

    [Fact]
    public async Task ValidateOrderAsync_DrawdownRuleRunsBeforeOrderRate()
    {
        // Both guardrails would reject; the drawdown circuit breaker must win because it
        // runs first, matching the previously enforced ordering.
        var runtime = CreateRuntime(ServicesWithPortfolio(100_000m, -50_000m, 0m));
        await runtime.UpdateConfigAsync(
            "OrderRateThrottle",
            new RiskRuleConfigUpdateRequest(MaxOrdersPerMinute: 1),
            actor: "test");
        var validator = CreateEnforcedValidator(runtime);

        var result = await validator.ValidateOrderAsync(CreateBuyOrder());

        result.IsApproved.Should().BeFalse();
        result.RejectReason.Should().Contain("Drawdown circuit breaker");
    }

    [Fact]
    public async Task PositionLimitRule_WithNoConfiguredLimit_Approves()
    {
        var tracker = Substitute.For<IPositionTracker>();
        tracker.GetPosition(Arg.Any<string>()).Returns(new PositionState
        {
            Symbol = "AAPL",
            Quantity = 1_000_000m,
        });
        var rule = new PositionLimitRule(
            tracker,
            () => null,
            NullLogger<PositionLimitRule>.Instance);

        var result = await rule.EvaluateAsync(CreateBuyOrder());

        result.IsApproved.Should().BeTrue("a null limit means no position limit is configured");
    }

    [Fact]
    public async Task PositionLimitRule_WithOperatorLimitExceeded_Rejects()
    {
        var tracker = Substitute.For<IPositionTracker>();
        tracker.GetPosition("AAPL").Returns(new PositionState
        {
            Symbol = "AAPL",
            Quantity = 95m,
        });
        var rule = new PositionLimitRule(
            tracker,
            () => 100m,
            NullLogger<PositionLimitRule>.Instance);

        var result = await rule.EvaluateAsync(CreateBuyOrder(quantity: 10m));

        result.IsApproved.Should().BeFalse();
    }

    [Fact]
    public async Task ValidateOrderAsync_WithExtraRule_ComposesHostContributedRules()
    {
        var runtime = CreateRuntime(ServicesWithPortfolio(100_000m, 2_000m, 0m));
        var extraRule = Substitute.For<IRiskRule>();
        extraRule.RuleName.Returns("HostRule");
        // Moq returns the enum default (Info, flag-only) for unstubbed members; a blocking
        // host rule declares Error severity like the IRiskRule interface default.
        extraRule.Severity.Returns(RiskRuleSeverity.Error);
        extraRule.EvaluateAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(Meridian.Execution.RiskValidationResult.Rejected("host rule rejected"));
        var validator = CreateEnforcedValidator(runtime, extraRule);

        var result = await validator.ValidateOrderAsync(CreateBuyOrder());

        result.IsApproved.Should().BeFalse();
        result.RejectReason.Should().Contain("host rule rejected");
    }

    [Fact]
    public async Task ValidateOrderAsync_DrawdownJustInsideTheLimit_DoesNotTripTheBreaker()
    {
        // 100k of capital down to ~95.24k is a 4.76% drawdown. Dividing the loss by the
        // already-reduced current value reads 5.0% and would breach the default 5% limit —
        // and now trip the global circuit breaker — on a loss that never reached it.
        var runtime = CreateRuntime(ServicesWithPortfolio(95_238m, -4_762m, 0m));
        var validator = CreateEnforcedValidator(runtime);

        var result = await validator.ValidateOrderAsync(CreateBuyOrder());

        result.IsApproved.Should().BeTrue("the true drawdown from starting capital is under the limit");
    }

    [Fact]
    public async Task ValidateOrderAsync_DrawdownBeyondTheLimit_StillRejects()
    {
        // 100k down to 94k is a genuine 6% drawdown.
        var runtime = CreateRuntime(ServicesWithPortfolio(94_000m, -6_000m, 0m));
        var validator = CreateEnforcedValidator(runtime);

        var result = await validator.ValidateOrderAsync(CreateBuyOrder());

        result.IsApproved.Should().BeFalse();
        result.RejectReason.Should().Contain("Drawdown circuit breaker");
    }

    [Fact]
    public async Task GetAllStatusesAsync_OrderNotionalWithoutEscalationBand_ReportsErrorSeverity()
    {
        var runtime = CreateRuntime(ServicesWithPortfolio(100_000m, 0m, 0m));
        await runtime.UpdateConfigAsync(
            "OrderNotional",
            new RiskRuleConfigUpdateRequest(MaxOrderNotional: 250_000m),
            actor: "risk-desk");

        var status = (await runtime.GetAllStatusesAsync()).Single(s => s.RuleName == "OrderNotional");

        status.Severity.Should().Be("Error", "a ceiling-only configuration can only reject, never park");

        // Configuring the band restores the escalation outcome.
        await runtime.UpdateConfigAsync(
            "OrderNotional",
            new RiskRuleConfigUpdateRequest(EscalateOrderNotional: 50_000m),
            actor: "risk-desk");
        (await runtime.GetAllStatusesAsync()).Single(s => s.RuleName == "OrderNotional")
            .Severity.Should().Be("Escalate");
    }

    [Fact]
    public async Task GetAllStatusesAsync_StaleBreach_StopsConstrainingLiveState()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"risk-status-{Guid.NewGuid():N}");
        await using var auditTrail = new Meridian.Execution.Services.ExecutionAuditTrailService(
            new Meridian.Execution.Services.ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")),
            NullLogger<Meridian.Execution.Services.ExecutionAuditTrailService>.Instance);

        // A gross-exposure rejection from days ago: retained as evidence, but the audit
        // window is bounded by entry count, not age, so it must not pin the guardrail
        // Constrained forever on a quiet installation.
        await auditTrail.RecordAsync(new Meridian.Execution.Services.ExecutionAuditEntry(
            AuditId: Guid.NewGuid().ToString("N"),
            Category: "Order",
            Action: "OrderRejected",
            Outcome: "Rejected",
            OccurredAt: DateTimeOffset.UtcNow.AddDays(-3),
            Actor: "trade-desk",
            BrokerName: "paper",
            OrderId: "OLD-1",
            RunId: null,
            Symbol: "AAPL",
            CorrelationId: null,
            Message: "Gross exposure limit: projected 150000.00 exceeds 100000.00 ceiling"));

        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(Meridian.Execution.Services.ExecutionAuditTrailService))
            .Returns(auditTrail);
        var runtime = CreateRuntime(services);

        var statuses = await runtime.GetAllStatusesAsync();
        var gross = statuses.Single(status => status.RuleName == "GrossExposure");

        gross.IsBreached.Should().BeFalse("a days-old rejection no longer describes live state");
        gross.State.Should().NotBe("Constrained");
        gross.RecentViolations.Should().ContainSingle(violation => violation.Contains("Gross exposure limit"),
            "the breach is still retained as evidence");
    }

    [Fact]
    public async Task GetAllStatusesAsync_RecentBreach_ConstrainsLiveState()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"risk-status-{Guid.NewGuid():N}");
        await using var auditTrail = new Meridian.Execution.Services.ExecutionAuditTrailService(
            new Meridian.Execution.Services.ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")),
            NullLogger<Meridian.Execution.Services.ExecutionAuditTrailService>.Instance);

        await auditTrail.RecordAsync(new Meridian.Execution.Services.ExecutionAuditEntry(
            AuditId: Guid.NewGuid().ToString("N"),
            Category: "Order",
            Action: "OrderRejected",
            Outcome: "Rejected",
            OccurredAt: DateTimeOffset.UtcNow.AddMinutes(-5),
            Actor: "trade-desk",
            BrokerName: "paper",
            OrderId: "NEW-1",
            RunId: null,
            Symbol: "AAPL",
            CorrelationId: null,
            Message: "Gross exposure limit: projected 150000.00 exceeds 100000.00 ceiling"));

        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(Meridian.Execution.Services.ExecutionAuditTrailService))
            .Returns(auditTrail);
        var runtime = CreateRuntime(services);

        var gross = (await runtime.GetAllStatusesAsync()).Single(status => status.RuleName == "GrossExposure");

        gross.IsBreached.Should().BeTrue("a breach inside the liveness window still describes live state");
        gross.State.Should().Be("Constrained");
    }

    [Fact]
    public async Task UpdateConfigAsync_WhenSnapshotWriteFails_LeavesLiveThresholdsUnchanged()
    {
        // A file squatting on the snapshot's parent directory makes the durable write fail,
        // so the update must throw without publishing the new threshold to enforcement.
        var root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"risk-rules-blocked-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.GetDirectoryName(root)!);
        File.WriteAllText(root, "blocks the snapshot directory");
        try
        {
            var runtime = new RiskRuleRuntimeService(
                ServicesWithPortfolio(100_000m, 0m, 0m),
                NullLogger<RiskRuleRuntimeService>.Instance,
                new RiskRuleRuntimeOptions(Path.Combine(root, "risk-rules.json")));

            var act = () => runtime.UpdateConfigAsync(
                "GrossExposure",
                new RiskRuleConfigUpdateRequest(MaxGrossExposure: 250_000m),
                actor: "risk-desk");

            await act.Should().ThrowAsync<IOException>("a threshold change must not outlive a failed durable write");
            runtime.GetConfig("GrossExposure")!.MaxGrossExposure.Should().BeNull(
                "a threshold that could not be persisted must not be live");
            runtime.MaxGrossExposure.Should().BeNull();
        }
        finally
        {
            File.Delete(root);
        }
    }

    [Fact]
    public async Task ValidateOrderAsync_UpTwentyPercentThenDownTwentyFromPeak_TripsTheBreaker()
    {
        // 100k rallies to 120k, then falls 20% from that peak to 96k. Against starting capital
        // that is only -4%, which the inception-based formula approved under the default 5%
        // limit. Measured from the peak it is -20%.
        var book = new MutableBook();
        book.Set(120_000m, 20_000m);
        var runtime = CreateRuntimeIn(ServicesWithBook(book), NewSnapshotDirectory());
        var validator = CreateEnforcedValidator(runtime);

        (await validator.ValidateOrderAsync(CreateBuyOrder())).IsApproved.Should().BeTrue();

        book.Set(96_000m, -4_000m);
        var result = await validator.ValidateOrderAsync(CreateBuyOrder());

        result.IsApproved.Should().BeFalse("a 20% fall from the peak breaches a 5% drawdown limit");
        result.RejectReason.Should().Contain("Drawdown circuit breaker").And.Contain("-20.00%");
    }

    [Fact]
    public async Task ValidateOrderAsync_HighWaterMarkSurvivesRestart()
    {
        var directory = NewSnapshotDirectory();
        var book = new MutableBook();
        book.Set(120_000m, 20_000m);
        var first = CreateRuntimeIn(ServicesWithBook(book), directory);
        first.EvaluateDrawdownGuardrail().IsApproved.Should().BeTrue();

        // A fresh process that never saw the peak must still measure from it.
        book.Set(110_000m, 10_000m);
        var restarted = CreateRuntimeIn(ServicesWithBook(book), directory);
        var validator = CreateEnforcedValidator(restarted);

        restarted.DrawdownPeakCumulativePnl.Should().Be(20_000m);
        var result = await validator.ValidateOrderAsync(CreateBuyOrder());
        result.IsApproved.Should().BeFalse("120k to 110k is an 8.33% drawdown from the persisted peak");
    }

    [Fact]
    public async Task ValidateOrderAsync_DrawdownFromPeakJustInsideTheLimit_Approves()
    {
        var book = new MutableBook();
        book.Set(120_000m, 20_000m);
        var runtime = CreateRuntimeIn(ServicesWithBook(book), NewSnapshotDirectory());
        runtime.EvaluateDrawdownGuardrail();

        // 4.9% below the 120k peak.
        book.Set(114_120m, 14_120m);
        var result = await CreateEnforcedValidator(runtime).ValidateOrderAsync(CreateBuyOrder());

        result.IsApproved.Should().BeTrue("a 4.9% drawdown from peak is inside the 5% limit");
    }

    [Fact]
    public void EvaluateDrawdownGuardrail_DepositDoesNotMoveTheMeasuredDrawdown()
    {
        var book = new MutableBook();
        book.Set(120_000m, 20_000m);
        var runtime = CreateRuntimeIn(ServicesWithBook(book), NewSnapshotDirectory());
        runtime.EvaluateDrawdownGuardrail();

        // A 50k deposit lifts value without P&L; the peak, held in P&L terms, is unchanged and
        // the book is still at its peak.
        book.Set(170_000m, 20_000m);

        runtime.EvaluateDrawdownGuardrail().IsApproved.Should().BeTrue();
        runtime.DrawdownPeakCumulativePnl.Should().Be(20_000m);
    }

    [Fact]
    public async Task UpdateConfigAsync_ResetWithoutReason_IsRefused()
    {
        var book = new MutableBook();
        book.Set(100_000m, 0m);
        var runtime = CreateRuntimeIn(ServicesWithBook(book), NewSnapshotDirectory());

        var act = () => runtime.UpdateConfigAsync(
            "DrawdownCircuitBreaker",
            new RiskRuleConfigUpdateRequest(ResetDrawdownHighWaterMark: true),
            actor: "risk-desk");

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task UpdateConfigAsync_ResetWithReason_ClearsThePeakAndIsAudited()
    {
        var directory = NewSnapshotDirectory();
        await using var auditTrail = new Meridian.Execution.Services.ExecutionAuditTrailService(
            new Meridian.Execution.Services.ExecutionAuditTrailOptions(Path.Combine(directory, "audit")),
            NullLogger<Meridian.Execution.Services.ExecutionAuditTrailService>.Instance);
        var book = new MutableBook();
        book.Set(120_000m, 20_000m);
        var runtime = CreateRuntimeIn(ServicesWithBook(book, auditTrail), directory);
        runtime.EvaluateDrawdownGuardrail();

        // The paper book is reset and recapitalised at 150k: against the old peak it reads in
        // drawdown, and the dashboard flags the baseline change without clearing the peak.
        book.Set(150_000m, 0m);
        runtime.EvaluateDrawdownGuardrail().IsApproved.Should().BeFalse();
        var status = (await runtime.GetAllStatusesAsync()).Single(s => s.RuleName == "DrawdownCircuitBreaker");
        status.Summary.Should().Contain("Capital baseline has changed");
        runtime.DrawdownPeakCumulativePnl.Should().Be(20_000m, "a baseline change alone never clears the peak");

        await runtime.UpdateConfigAsync(
            "DrawdownCircuitBreaker",
            new RiskRuleConfigUpdateRequest(Reason: "paper book reset", ResetDrawdownHighWaterMark: true),
            actor: "risk-desk");

        runtime.DrawdownPeakCumulativePnl.Should().Be(0m);
        runtime.EvaluateDrawdownGuardrail().IsApproved.Should().BeTrue();
        runtime.GetConfig("DrawdownCircuitBreaker")!.MaxDrawdownPercent.Should().Be(5m, "a reset leaves the threshold alone");

        var entries = await auditTrail.GetRecentAsync(50);
        entries.Should().Contain(entry => entry.Action == "DrawdownHighWaterMarkReset"
            && entry.Actor == "risk-desk"
            && entry.Reason == "paper book reset");

        // The reset is durable.
        CreateRuntimeIn(ServicesWithBook(book), directory).DrawdownPeakCumulativePnl.Should().Be(0m);
    }

    [Fact]
    public void Constructor_WithCorruptHighWaterMark_FailsClosed()
    {
        var directory = NewSnapshotDirectory();
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "risk-rules.drawdown-hwm.json"), "{ not json");

        var act = () => CreateRuntimeIn(ServicesWithPortfolio(100_000m, 0m, 0m), directory);

        act.Should().Throw<InvalidOperationException>().WithMessage("*high-water mark*");
    }

    private static (IServiceProvider Services, MutableBook Book) ServicesWithBrokerageBook()
    {
        // The live brokerage projection reports realised P&L as zero and P&L only on open
        // positions, so its reported P&L falls when a winning position is closed.
        var book = new MutableBook();
        var portfolio = Substitute.For<INonCumulativePnlPortfolioState>();
        portfolio.PortfolioValue.Returns(_ => book.Value);
        portfolio.RealisedPnl.Returns(0m);
        portfolio.UnrealisedPnl.Returns(_ => book.UnrealisedPnl);
        portfolio.Positions.Returns(new Dictionary<string, Meridian.Execution.Sdk.IPosition>(StringComparer.OrdinalIgnoreCase));

        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(IPortfolioState)).Returns(portfolio);
        return (services, book);
    }

    [Fact]
    public void EvaluateDrawdownGuardrail_BrokerageClosingAWinner_IsNotADrawdown()
    {
        var (services, book) = ServicesWithBrokerageBook();
        var runtime = CreateRuntimeIn(services, NewSnapshotDirectory());

        book.Value = 100_000m;
        runtime.EvaluateDrawdownGuardrail().IsApproved.Should().BeTrue("the first equity observed is the anchor");

        book.Value = 120_000m;
        book.UnrealisedPnl = 20_000m;
        runtime.EvaluateDrawdownGuardrail().IsApproved.Should().BeTrue();

        // Closing the winner keeps equity at 120k but drops open-position P&L to zero. Measured
        // on that P&L it would read a 14.29% drawdown; measured on equity it is none.
        book.UnrealisedPnl = 0m;
        runtime.EvaluateDrawdownGuardrail().IsApproved.Should().BeTrue("equity has not fallen from its peak");

        // A real fall in equity from the 120k peak still trips.
        book.Value = 110_000m;
        runtime.EvaluateDrawdownGuardrail().IsApproved.Should().BeFalse("120k to 110k is an 8.33% drawdown from peak equity");
    }

    [Fact]
    public void EvaluateDrawdownGuardrail_BrokerageEquityAnchorSurvivesRestart()
    {
        var directory = NewSnapshotDirectory();
        var (services, book) = ServicesWithBrokerageBook();
        book.Value = 100_000m;
        CreateRuntimeIn(services, directory).EvaluateDrawdownGuardrail().IsApproved.Should().BeTrue();

        // Restarting with equity 6% below the persisted anchor must not re-anchor at 94k.
        book.Value = 94_000m;
        CreateRuntimeIn(services, directory).EvaluateDrawdownGuardrail().IsApproved.Should().BeFalse();
    }

    [Fact]
    public void Constructor_WithIncompleteHighWaterMark_FailsClosed()
    {
        var directory = NewSnapshotDirectory();
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "risk-rules.drawdown-hwm.json"), "{}");

        var act = () => CreateRuntimeIn(ServicesWithPortfolio(100_000m, 0m, 0m), directory);

        act.Should().Throw<InvalidOperationException>().WithMessage("*high-water mark*");
    }

    [Fact]
    public async Task UpdateConfigAsync_ResetCombinedWithThresholdChange_IsRefusedAndChangesNothing()
    {
        var book = new MutableBook();
        book.Set(120_000m, 20_000m);
        var runtime = CreateRuntimeIn(ServicesWithBook(book), NewSnapshotDirectory());
        runtime.EvaluateDrawdownGuardrail();

        var act = () => runtime.UpdateConfigAsync(
            "DrawdownCircuitBreaker",
            new RiskRuleConfigUpdateRequest(MaxDrawdownPercent: 3m, Reason: "retune", ResetDrawdownHighWaterMark: true),
            actor: "risk-desk");

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        runtime.DrawdownPeakCumulativePnl.Should().Be(20_000m);
        runtime.GetConfig("DrawdownCircuitBreaker")!.MaxDrawdownPercent.Should().Be(5m);
    }
}
