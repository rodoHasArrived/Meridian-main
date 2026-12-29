using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Risk;
using Meridian.Risk.Rules;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class EquityOrderSessionPolicyTests
{
    [Theory]
    [InlineData("2026-11-10T15:00:00Z", OrderSessionIntent.RegularOnly, OrderType.Limit, "passed")]
    [InlineData("2026-11-10T23:00:00Z", OrderSessionIntent.RegularOnly, OrderType.Limit, "blocked")]
    [InlineData("2026-11-27T18:00:00Z", OrderSessionIntent.RegularOnly, OrderType.Limit, "blocked")]
    [InlineData("2026-11-10T15:00:00Z", OrderSessionIntent.QueueNextSession, OrderType.Market, "blocked")]
    [InlineData("2026-11-27T17:59:00Z", OrderSessionIntent.QueueNextSession, OrderType.Limit, "blocked")]
    [InlineData("2026-11-27T18:00:00Z", OrderSessionIntent.QueueNextSession, OrderType.Limit, "warning")]
    [InlineData("2026-11-26T15:00:00Z", OrderSessionIntent.QueueNextSession, OrderType.Limit, "warning")]
    [InlineData("2026-11-10T12:00:00Z", OrderSessionIntent.ExtendedHours, OrderType.Limit, "passed")]
    [InlineData("2026-11-10T12:00:00Z", OrderSessionIntent.ExtendedHours, OrderType.Market, "blocked")]
    // Overnight trading takes the extended-hours intent and nothing else.
    [InlineData("2026-12-08T03:00:00Z", OrderSessionIntent.ExtendedHours, OrderType.Limit, "passed")]
    [InlineData("2026-12-08T03:00:00Z", OrderSessionIntent.ExtendedHours, OrderType.Market, "blocked")]
    [InlineData("2026-12-08T03:00:00Z", OrderSessionIntent.RegularOnly, OrderType.Limit, "blocked")]
    [InlineData("2026-12-08T03:00:00Z", OrderSessionIntent.QueueNextSession, OrderType.Limit, "warning")]
    [InlineData("2026-12-08T01:30:00Z", OrderSessionIntent.ExtendedHours, OrderType.Limit, "blocked")]
    [InlineData("2026-12-25T03:00:00Z", OrderSessionIntent.ExtendedHours, OrderType.Limit, "blocked")]
    // Late session after the December 24 early close.
    [InlineData("2026-12-24T19:00:00Z", OrderSessionIntent.ExtendedHours, OrderType.Limit, "passed")]
    [InlineData("2026-12-24T19:00:00Z", OrderSessionIntent.RegularOnly, OrderType.Limit, "blocked")]
    [InlineData("2026-12-24T22:00:00Z", OrderSessionIntent.ExtendedHours, OrderType.Limit, "blocked")]
    public async Task SessionIntent_RespectsCalendarHalfDaysHolidaysAndOrderEligibility(string at,
        OrderSessionIntent intent, OrderType type, string expected)
    {
        var policy = new EquityOrderSessionPolicy(KnownEquity(), new Clock(DateTimeOffset.Parse(at)));
        var check = await policy.EvaluateAsync(new()
        {
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = type,
            Quantity = 1m,
            LimitPrice = 100m,
            SessionIntent = intent,
            TimeInForce = TimeInForce.Day
        });
        check.Status.Should().Be(expected);
    }

    [Theory]
    // 13:30 New York on the December 24 early close: only a broker that declares the session gets the order.
    [InlineData("2026-12-24T18:30:00Z", false, false)]
    [InlineData("2026-12-24T18:30:00Z", true, true)]
    // A full day is unchanged, at 13:30 and in ordinary after-hours.
    [InlineData("2026-12-23T18:30:00Z", false, true)]
    [InlineData("2026-12-23T21:30:00Z", false, true)]
    public async Task EarlyCloseLateSession_PreviewAndSubmissionFollowTheBrokerDeclaration(
        string at, bool declaresLateSession, bool allowed)
    {
        var now = DateTimeOffset.Parse(at);
        var clock = new Clock(now);
        var sessions = new EquityOrderSessionPolicy(KnownEquity(), clock);
        var prices = Substitute.For<IOrderMarketReferenceSource>();
        prices.GetReference("SPY", OrderSide.Buy).Returns(new OrderMarketReference(100m, now, "synthetic quote"));
        var gateway = Substitute.For<IBrokerageGateway>();
        gateway.GatewayId.Returns("session-test");
        gateway.BrokerDisplayName.Returns("Session Test Broker");
        gateway.BrokerageCapabilities.Returns(BrokerageCapabilities.UsEquity(extendedHours: true) with
        {
            SupportsEarlyCloseLateSession = declaresLateSession
        });
        gateway.StreamExecutionReportsAsync(Arg.Any<CancellationToken>()).Returns(AsyncEnumerable.Empty<ExecutionReport>());
        var risk = new CompositeRiskValidator([], NullLogger<CompositeRiskValidator>.Instance);
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            riskValidator: risk, sessionPolicy: sessions);
        await oms.StartAsync();
        var preview = new OrderPreviewService(gateway, oms, risk, prices, NullLogger<OrderPreviewService>.Instance,
            sessions: sessions, clock: clock, coverage: sessions);
        var request = new OrderRequest
        {
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 100m,
            SessionIntent = OrderSessionIntent.ExtendedHours,
            TimeInForce = TimeInForce.Day
        };
        const string reason = "The market closed early today, and it is not confirmed that Session Test Broker trades from 1:00 PM to 5:00 PM ET on early-close days. Queue the order for the next session, or resubmit it then.";

        var checks = (await preview.PreviewAsync(request)).Checks;
        var submitted = await oms.PlaceOrderAsync(request);

        checks.Any(check => check.Status == "blocked" && check.Message == reason).Should().Be(!allowed);
        (submitted.ErrorMessage == reason).Should().Be(!allowed, submitted.ErrorMessage);
    }

    [Fact]
    public async Task RegularSessionOpeningDuringAdmission_RefusesQueuedDispatchAndRollsBackCapacity()
    {
        var opensAt = DateTimeOffset.Parse("2026-11-10T14:30:00Z");
        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(opensAt.AddSeconds(-1), opensAt);
        var gateway = Substitute.For<IExecutionGateway>();
        gateway.GatewayId.Returns("paper");
        gateway.StreamExecutionReportsAsync(Arg.Any<CancellationToken>()).Returns(AsyncEnumerable.Empty<ExecutionReport>());
        var throttle = new OrderRateThrottle(1, NullLogger<OrderRateThrottle>.Instance);
        var risk = new CompositeRiskValidator([throttle], NullLogger<CompositeRiskValidator>.Instance);
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            riskValidator: risk, sessionPolicy: new EquityOrderSessionPolicy(KnownEquity(), clock));
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new()
        {
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 100m,
            SessionIntent = OrderSessionIntent.QueueNextSession,
            TimeInForce = TimeInForce.Day
        });

        result.Success.Should().BeFalse();
        result.OrderState.Status.Should().Be(OrderStatus.Rejected);
        result.ErrorMessage.Should().Contain("outside regular trading hours");
        throttle.CurrentUsage.Should().Be(0);
        await gateway.DidNotReceive().SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null, "2026-11-10T21:00:00Z")]
    [InlineData(OrderSessionIntent.RegularOnly, "2026-11-10T21:00:00Z")]
    [InlineData(OrderSessionIntent.ExtendedHours, "2026-11-11T01:00:00Z")]
    public async Task SessionClosingDuringAdmission_RefusesDispatchAndRollsBackCapacity(
        OrderSessionIntent? intent, string closesAt)
    {
        var close = DateTimeOffset.Parse(closesAt);
        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(close.AddSeconds(-1), close);
        var gateway = Substitute.For<IExecutionGateway>();
        gateway.GatewayId.Returns("paper");
        gateway.StreamExecutionReportsAsync(Arg.Any<CancellationToken>()).Returns(AsyncEnumerable.Empty<ExecutionReport>());
        var throttle = new OrderRateThrottle(1, NullLogger<OrderRateThrottle>.Instance);
        var risk = new CompositeRiskValidator([throttle], NullLogger<CompositeRiskValidator>.Instance);
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            riskValidator: risk, sessionPolicy: new EquityOrderSessionPolicy(KnownEquity(), clock));
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new()
        {
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 100m,
            TimeInForce = TimeInForce.Day,
            SessionIntent = intent
        });

        result.Success.Should().BeFalse();
        result.OrderState.Status.Should().Be(OrderStatus.Rejected);
        throttle.CurrentUsage.Should().Be(0);
        await gateway.DidNotReceive().SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LocalPaperSimulator_RefusesNextSessionQueuingInPreviewAndSubmission()
    {
        var now = DateTimeOffset.Parse("2026-11-10T14:00:00Z");
        var clock = new Clock(now);
        var sessions = new EquityOrderSessionPolicy(KnownEquity(), clock);
        var prices = Substitute.For<IOrderMarketReferenceSource>();
        prices.GetReference("SPY", OrderSide.Buy).Returns(new OrderMarketReference(100m, now, "synthetic quote"));
        var risk = new CompositeRiskValidator([], NullLogger<CompositeRiskValidator>.Instance);
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            riskValidator: risk, sessionPolicy: sessions);
        await oms.StartAsync();
        var preview = new OrderPreviewService(gateway, oms, risk, prices, NullLogger<OrderPreviewService>.Instance,
            sessions: sessions, clock: clock, coverage: sessions);
        var request = new OrderRequest
        {
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 100m,
            SessionIntent = OrderSessionIntent.QueueNextSession,
            TimeInForce = TimeInForce.Day
        };

        var previewResult = await preview.PreviewAsync(request);
        previewResult.CanSubmit.Should().BeFalse();
        previewResult.Checks.Should().Contain(check => check.Code == "QUEUED_SESSION_UNSUPPORTED" && check.Status == "blocked");

        var result = await oms.PlaceOrderAsync(request);
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("local paper simulator");
        oms.GetOpenOrders().Should().BeEmpty();
    }

    [Fact]
    public async Task UnknownIdentityCannotClaimEligibleEquitySession()
    {
        var check = await new EquityOrderSessionPolicy().EvaluateAsync(new()
        { Symbol = "UNKNOWN", Side = OrderSide.Buy, Type = OrderType.Market, Quantity = 1m });
        check.Status.Should().Be("blocked");
    }

    private static ISecurityIdentityQueryService KnownEquity()
    {
        var identity = Substitute.For<ISecurityIdentityQueryService>();
        var terms = JsonSerializer.SerializeToElement(new { });
        identity.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, "SPY", null, Arg.Any<CancellationToken>())
            .Returns(new SecurityDetailDto(Guid.NewGuid(), "Equity", SecurityStatusDto.Active, "SPY", "USD", terms, terms, [], [], 1, DateTimeOffset.MinValue, null));
        return identity;
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
}
