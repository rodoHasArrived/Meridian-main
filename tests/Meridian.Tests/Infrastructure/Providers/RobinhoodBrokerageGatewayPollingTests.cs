using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Infrastructure.Adapters.Robinhood;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// Covers the working-order poll of <see cref="RobinhoodBrokerageGateway"/>: Robinhood has no order
/// stream, so a resting order's later fill is observed only by re-reading it. All broker traffic
/// is served by an in-memory fake; no network calls are made.
/// </summary>
public sealed class RobinhoodBrokerageGatewayPollingTests
{
    private const string OptionInstrumentUrl = "https://api.robinhood.com/options/instruments/opt-close/";

    [Fact]
    public async Task RestingOrder_ThatFillsLater_PublishesOneReportPerChange()
    {
        var broker = new FakeBroker();
        await using var sut = CreateSut(broker);
        await sut.ConnectAsync();
        var submitted = await sut.SubmitOrderAsync(LimitBuy(quantity: 10m));
        var reports = Drain(sut);
        reports.Should().ContainSingle().Which.ReportType.Should().Be(ExecutionReportType.New);

        // Unchanged: the order is read, nothing is published.
        var idle = await sut.PollWorkingOrdersOnceAsync();
        idle.Should().Be(new RobinhoodOrderPollCycle(OrdersRead: 1, ReportsPublished: 0, Interrupted: null));
        Drain(sut).Should().BeEmpty();

        broker.Update(submitted.GatewayOrderId!, state: "partially_filled", filled: "4", averagePrice: "100.50");
        (await sut.PollWorkingOrdersOnceAsync()).ReportsPublished.Should().Be(1);
        var partial = Drain(sut).Should().ContainSingle().Subject;
        partial.ReportType.Should().Be(ExecutionReportType.PartialFill);
        partial.OrderStatus.Should().Be(OrderStatus.PartiallyFilled);
        partial.ClientOrderId.Should().Be(submitted.ClientOrderId);
        partial.GatewayOrderId.Should().Be(submitted.GatewayOrderId);
        partial.OrderQuantity.Should().Be(10m);
        partial.FilledQuantity.Should().Be(4m);
        partial.FillPrice.Should().Be(100.50m);
        partial.FillPriceIsCumulativeAverage.Should().BeTrue();

        // The same observation again is not a second execution.
        (await sut.PollWorkingOrdersOnceAsync()).ReportsPublished.Should().Be(0);

        broker.Update(submitted.GatewayOrderId!, state: "filled", filled: "10", averagePrice: "100.80");
        (await sut.PollWorkingOrdersOnceAsync()).ReportsPublished.Should().Be(1);
        var filled = Drain(sut).Should().ContainSingle().Subject;
        filled.ReportType.Should().Be(ExecutionReportType.Fill);
        filled.FilledQuantity.Should().Be(10m);
        filled.FillPrice.Should().Be(100.80m);

        // A terminal order is no longer requested.
        var before = broker.OrderReads;
        (await sut.PollWorkingOrdersOnceAsync()).Should().Be(new RobinhoodOrderPollCycle(0, 0, null));
        broker.OrderReads.Should().Be(before);
    }

    [Fact]
    public async Task StatusChangeWithoutExecution_IsReported()
    {
        var broker = new FakeBroker { InitialState = "unconfirmed" };
        await using var sut = CreateSut(broker);
        await sut.ConnectAsync();
        var submitted = await sut.SubmitOrderAsync(LimitBuy());
        Drain(sut);

        broker.Update(submitted.GatewayOrderId!, state: "confirmed", filled: "0", averagePrice: null);
        await sut.PollWorkingOrdersOnceAsync();
        var accepted = Drain(sut).Should().ContainSingle().Subject;
        accepted.OrderStatus.Should().Be(OrderStatus.Accepted);
        accepted.FilledQuantity.Should().Be(0m);

        broker.Update(submitted.GatewayOrderId!, state: "expired", filled: "0", averagePrice: null);
        await sut.PollWorkingOrdersOnceAsync();
        Drain(sut).Should().ContainSingle().Which.ReportType.Should().Be(ExecutionReportType.Expired);
    }

    [Theory]
    [InlineData("3", null)]      // executed quantity without a price
    [InlineData(null, null)]     // cumulative quantity omitted
    [InlineData("25", "100.00")] // more than the order quantity
    public async Task IncompleteExecutionFields_PublishNothing_AndAreReadAgain(string? filled, string? averagePrice)
    {
        var broker = new FakeBroker();
        await using var sut = CreateSut(broker);
        await sut.ConnectAsync();
        var submitted = await sut.SubmitOrderAsync(LimitBuy(quantity: 10m));
        Drain(sut);

        broker.Update(submitted.GatewayOrderId!, state: "partially_filled", filled, averagePrice);
        (await sut.PollWorkingOrdersOnceAsync()).Should().Be(new RobinhoodOrderPollCycle(1, 0, null));
        Drain(sut).Should().BeEmpty();

        // Once the broker supplies the missing fields the execution is reported in full.
        broker.Update(submitted.GatewayOrderId!, state: "partially_filled", filled: "3", averagePrice: "99.00");
        (await sut.PollWorkingOrdersOnceAsync()).ReportsPublished.Should().Be(1);
        Drain(sut).Should().ContainSingle().Which.FilledQuantity.Should().Be(3m);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "throttled")]
    [InlineData(HttpStatusCode.Unauthorized, "unauthorized")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "status 503")]
    public async Task FailedRead_InterruptsTheCycle_WithoutPublishing(HttpStatusCode status, string interruption)
    {
        var broker = new FakeBroker();
        await using var sut = CreateSut(broker);
        await sut.ConnectAsync();
        var first = await sut.SubmitOrderAsync(LimitBuy(clientOrderId: "client-a"));
        var second = await sut.SubmitOrderAsync(LimitBuy(clientOrderId: "client-b"));
        Drain(sut);
        broker.Update(first.GatewayOrderId!, state: "filled", filled: "1", averagePrice: "100.00");
        broker.Update(second.GatewayOrderId!, state: "filled", filled: "1", averagePrice: "100.00");

        broker.OrderReadFailure = status;
        var interrupted = await sut.PollWorkingOrdersOnceAsync();
        interrupted.Should().Be(new RobinhoodOrderPollCycle(0, 0, interruption));
        Drain(sut).Should().BeEmpty();
        broker.OrderReads.Should().Be(1, "the cycle stops at the first refused read instead of pressing on");

        broker.OrderReadFailure = null;
        (await sut.PollWorkingOrdersOnceAsync()).ReportsPublished.Should().Be(2);
        Drain(sut).Select(report => report.ClientOrderId).Should().BeEquivalentTo(["client-a", "client-b"]);
    }

    [Fact]
    public async Task RequestCeiling_RotatesThroughTheWorkingBook()
    {
        var broker = new FakeBroker();
        await using var sut = CreateSut(broker, new RobinhoodOrderPollOptions { Enabled = false, MaxOrdersPerCycle = 2 });
        await sut.ConnectAsync();
        var orders = new List<ExecutionReport>();
        for (var index = 0; index < 3; index++)
            orders.Add(await sut.SubmitOrderAsync(LimitBuy(clientOrderId: $"client-{index}")));
        Drain(sut);
        foreach (var order in orders)
            broker.Update(order.GatewayOrderId!, state: "filled", filled: "1", averagePrice: "100.00");

        (await sut.PollWorkingOrdersOnceAsync()).Should().Be(new RobinhoodOrderPollCycle(2, 2, null));
        (await sut.PollWorkingOrdersOnceAsync()).Should().Be(new RobinhoodOrderPollCycle(1, 1, null));
        Drain(sut).Select(report => report.ClientOrderId).Should().BeEquivalentTo(["client-0", "client-1", "client-2"]);
    }

    [Fact]
    public async Task FillObservedByCancel_IsNotReportedAgainByThePoll()
    {
        var broker = new FakeBroker();
        await using var sut = CreateSut(broker);
        await sut.ConnectAsync();
        var submitted = await sut.SubmitOrderAsync(LimitBuy(quantity: 10m));
        Drain(sut);

        // The execution wins the race with the cancel: the cancel path reports it.
        broker.OnCancel = id => broker.Update(id, state: "cancelled", filled: "6", averagePrice: "101.00");
        var cancelled = await sut.CancelOrderAsync(submitted.GatewayOrderId!);
        cancelled.OrderStatus.Should().Be(OrderStatus.Cancelled);
        cancelled.FilledQuantity.Should().Be(6m);
        Drain(sut).Should().ContainSingle();

        (await sut.PollWorkingOrdersOnceAsync()).Should().Be(new RobinhoodOrderPollCycle(0, 0, null));
        Drain(sut).Should().BeEmpty();
    }

    [Fact]
    public async Task OptionOrder_IsPolledOnTheOptionRoute()
    {
        var broker = new FakeBroker();
        await using var sut = CreateSut(broker);
        await sut.ConnectAsync();
        var submitted = await sut.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Sell,
            Type = OrderType.Limit,
            TimeInForce = TimeInForce.Day,
            Quantity = 2m,
            LimitPrice = 1.25m,
            ClientOrderId = "option-client",
            Metadata = new Dictionary<string, string>
            {
                ["option_instrument_url"] = OptionInstrumentUrl,
                ["position_effect"] = "close"
            }
        });
        submitted.OrderStatus.Should().NotBe(OrderStatus.Rejected, submitted.RejectReason);
        Drain(sut);

        broker.Update(submitted.GatewayOrderId!, state: "filled", filled: "2", averagePrice: "1.30");
        (await sut.PollWorkingOrdersOnceAsync()).ReportsPublished.Should().Be(1);
        var filled = Drain(sut).Should().ContainSingle().Subject;
        filled.ReportType.Should().Be(ExecutionReportType.Fill);
        filled.FilledQuantity.Should().Be(2m);
        filled.FillPrice.Should().Be(1.30m);

        // The first read learned which API owns the order; later reads do not probe the equity route.
        broker.Update(submitted.GatewayOrderId!, state: "filled", filled: "2", averagePrice: "1.30");
        broker.Requests.Should().Contain(url => url.EndsWith($"/options/orders/{submitted.GatewayOrderId}/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BackgroundPoll_ReportsALaterFill_AndStopsOnDisconnect()
    {
        var broker = new FakeBroker();
        await using var sut = CreateSut(broker, new RobinhoodOrderPollOptions
        {
            Interval = TimeSpan.FromMilliseconds(20),
            MaxBackoff = TimeSpan.FromMilliseconds(40)
        });
        await sut.ConnectAsync();
        var submitted = await sut.SubmitOrderAsync(LimitBuy());
        broker.Update(submitted.GatewayOrderId!, state: "filled", filled: "1", averagePrice: "100.00");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ExecutionReport? fill = null;
        await foreach (var report in sut.StreamExecutionReportsAsync(timeout.Token))
        {
            if (report.ReportType != ExecutionReportType.Fill)
                continue;
            fill = report;
            break;
        }

        fill.Should().NotBeNull();
        fill!.FilledQuantity.Should().Be(1m);

        await sut.DisconnectAsync();
        var readsAfterStop = broker.OrderReads;
        await Task.Delay(TimeSpan.FromMilliseconds(150));
        broker.OrderReads.Should().Be(readsAfterStop, "a disconnected gateway makes no further broker requests");
    }

    [Fact]
    public void Options_ReadFromConfiguration_AndRejectInvalidValues()
    {
        var values = new Dictionary<string, string?>
        {
            [RobinhoodOrderPollOptions.EnabledKey] = "false",
            [RobinhoodOrderPollOptions.IntervalSecondsKey] = "0.5",
            [RobinhoodOrderPollOptions.MaxOrdersPerCycleKey] = "7"
        };
        var options = RobinhoodOrderPollOptions.FromConfiguration(name => values.GetValueOrDefault(name));
        options.Enabled.Should().BeFalse();
        options.Interval.Should().Be(TimeSpan.FromMilliseconds(500));
        options.MaxOrdersPerCycle.Should().Be(7);

        RobinhoodOrderPollOptions.FromConfiguration(_ => null).Should().Be(new RobinhoodOrderPollOptions());

        foreach (var (key, value) in new[]
        {
            (RobinhoodOrderPollOptions.EnabledKey, "yes"),
            (RobinhoodOrderPollOptions.IntervalSecondsKey, "0"),
            (RobinhoodOrderPollOptions.IntervalSecondsKey, "soon"),
            (RobinhoodOrderPollOptions.MaxOrdersPerCycleKey, "0")
        })
        {
            var act = () => RobinhoodOrderPollOptions.FromConfiguration(name => name == key ? value : null);
            act.Should().Throw<InvalidOperationException>().WithMessage($"{key}*");
        }
    }

    // ── Health and fail-closed submission ────────────────────────────────

    // The background loop is on, so health is tracked, but its interval is far beyond any test:
    // cycles are driven explicitly and time is advanced by hand.
    private static readonly RobinhoodOrderPollOptions TrackedHealth = new()
    {
        Interval = TimeSpan.FromHours(1),
        StaleAfter = TimeSpan.FromHours(2),
        MaxBackoff = TimeSpan.FromHours(4)
    };

    [Fact]
    public async Task ConnectionState_NamesTheAccount_AndChangesGenerationOnReconnect()
    {
        var broker = new FakeBroker();
        await using var sut = CreateSut(broker, TrackedHealth, new FakeTimeProvider());
        IBrokerageConnectionState state = sut;
        state.ScopeIdentity.Should().BeNull("no account has been verified before connecting");
        state.IsExecutionStreamHealthy.Should().BeFalse();

        await sut.ConnectAsync();
        state.ScopeIdentity.Should().Be("live:TEST123");
        state.IsExecutionStreamHealthy.Should().BeTrue();
        var first = state.ConnectionGeneration;
        state.ConnectionGeneration.Should().Be(first, "reading the generation does not change it");

        await sut.DisconnectAsync();
        state.ScopeIdentity.Should().BeNull();
        state.IsExecutionStreamHealthy.Should().BeFalse();
        await sut.ConnectAsync();
        state.ConnectionGeneration.Should().BeGreaterThan(first);
        state.ScopeIdentity.Should().Be("live:TEST123");
    }

    [Fact]
    public async Task StalePoll_RefusesSubmissionAndAmendment_ButNotCancellation_UntilACycleCompletes()
    {
        var broker = new FakeBroker();
        var clock = new DelayRecordingTimeProvider();
        await using var sut = CreateSut(broker, TrackedHealth, clock);
        await sut.ConnectAsync();
        // The background poll loop registers its first interval delay on its own thread. Advancing
        // before it has done so would leave that loop out of the scenario entirely.
        await clock.WaitForDelaysAsync(1);
        var resting = await sut.SubmitOrderAsync(LimitBuy(quantity: 5m, clientOrderId: "resting"));
        var healthyGeneration = sut.ConnectionGeneration;

        // Every read is throttled, so no cycle completes while the window runs out.
        broker.OrderReadFailure = HttpStatusCode.TooManyRequests;
        (await sut.PollWorkingOrdersOnceAsync()).Interrupted.Should().Be("throttled");
        sut.IsExecutionStreamHealthy.Should().BeTrue("one interrupted cycle inside the window is not yet a loss of observation");
        clock.Advance(TrackedHealth.StaleAfter + TimeSpan.FromSeconds(1));

        // Advancing past the interval releases the background loop, which polls on the thread
        // pool. Wait until it has registered its backoff delay, so its cycle has run while every
        // read is still throttled; otherwise a late cycle could complete after the throttling is
        // lifted below and restore health before the test does.
        await clock.WaitForDelaysAsync(2);
        broker.OrderReads.Should().Be(2, "the background cycle read the resting order and was throttled");

        sut.IsExecutionStreamHealthy.Should().BeFalse();
        sut.UnhealthyReason.Should().Contain("No working-order poll has completed").And.Contain("throttled");
        sut.ConnectionGeneration.Should().BeGreaterThan(healthyGeneration);
        var posts = broker.OrderPosts;

        var submit = () => sut.SubmitOrderAsync(LimitBuy(clientOrderId: "refused"));
        (await submit.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*submission is blocked*");
        var amend = () => sut.ModifyOrderAsync(resting.GatewayOrderId!, new OrderModification { NewLimitPrice = 99m });
        (await amend.Should().ThrowAsync<BrokerageRequestNotSentException>()).WithMessage("*amendment is blocked*");
        broker.OrderPosts.Should().Be(posts, "a refused order or replacement sends nothing");
        broker.Cancels.Should().Be(0, "a refused amendment must not cancel the order it would replace");

        // Reducing exposure never depends on observing fills.
        broker.OrderReadFailure = null;
        broker.OnCancel = id => broker.Update(id, state: "cancelled", filled: "0", averagePrice: null);
        (await sut.CancelOrderAsync(resting.GatewayOrderId!)).OrderStatus.Should().Be(OrderStatus.Cancelled);

        var unhealthyGeneration = sut.ConnectionGeneration;
        (await sut.PollWorkingOrdersOnceAsync()).Interrupted.Should().BeNull();
        sut.IsExecutionStreamHealthy.Should().BeTrue();
        sut.ConnectionGeneration.Should().BeGreaterThan(unhealthyGeneration);
        (await sut.SubmitOrderAsync(LimitBuy(clientOrderId: "accepted"))).OrderStatus.Should().Be(OrderStatus.Accepted);
    }

    [Fact]
    public async Task RejectedToken_BlocksAtOnce_AndAnIdleBookDoesNotClearIt()
    {
        var broker = new FakeBroker();
        await using var sut = CreateSut(broker, TrackedHealth, new FakeTimeProvider());
        await sut.ConnectAsync();
        var resting = await sut.SubmitOrderAsync(LimitBuy(clientOrderId: "resting"));

        broker.Unauthorized = true;
        (await sut.PollWorkingOrdersOnceAsync()).Interrupted.Should().Be("unauthorized");
        sut.IsExecutionStreamHealthy.Should().BeFalse("a rejected token is not waited out");
        sut.UnhealthyReason.Should().Contain("ROBINHOOD_ACCESS_TOKEN");

        // The order leaves the working book through a cancel, which is not a poll cycle and so
        // does not restore health by itself.
        broker.Unauthorized = false;
        broker.OnCancel = id => broker.Update(id, state: "cancelled", filled: "0", averagePrice: null);
        (await sut.CancelOrderAsync(resting.GatewayOrderId!)).OrderStatus.Should().Be(OrderStatus.Cancelled);
        sut.IsExecutionStreamHealthy.Should().BeFalse();

        // With nothing left to read, an empty cycle is not evidence that the token works: the
        // account is read instead, and it is still refused.
        broker.Unauthorized = true;
        (await sut.PollWorkingOrdersOnceAsync()).Should().Be(new RobinhoodOrderPollCycle(0, 0, "unauthorized"));
        sut.IsExecutionStreamHealthy.Should().BeFalse();

        broker.Unauthorized = false;
        (await sut.PollWorkingOrdersOnceAsync()).Should().Be(new RobinhoodOrderPollCycle(0, 0, null));
        sut.IsExecutionStreamHealthy.Should().BeTrue();
    }

    [Fact]
    public async Task DisabledPoll_DoesNotRefuseOrders()
    {
        var broker = new FakeBroker();
        var clock = new FakeTimeProvider();
        await using var sut = CreateSut(broker, RobinhoodOrderPollOptions.Disabled, clock);
        await sut.ConnectAsync();
        clock.Advance(TimeSpan.FromDays(1));

        sut.IsExecutionStreamHealthy.Should().BeTrue("the operator turned fill observation off explicitly");
        (await sut.SubmitOrderAsync(LimitBuy())).OrderStatus.Should().Be(OrderStatus.Accepted);
    }

    [Fact]
    public void StaleWindow_ShorterThanTheInterval_IsRejected()
    {
        var values = new Dictionary<string, string?>
        {
            [RobinhoodOrderPollOptions.IntervalSecondsKey] = "10",
            [RobinhoodOrderPollOptions.StaleAfterSecondsKey] = "5"
        };
        var act = () => RobinhoodOrderPollOptions.FromConfiguration(name => values.GetValueOrDefault(name));
        act.Should().Throw<InvalidOperationException>().WithMessage($"{RobinhoodOrderPollOptions.StaleAfterSecondsKey}*");

        values[RobinhoodOrderPollOptions.StaleAfterSecondsKey] = "45";
        RobinhoodOrderPollOptions.FromConfiguration(name => values.GetValueOrDefault(name))
            .StaleAfter.Should().Be(TimeSpan.FromSeconds(45));
    }

    // ── Restart recovery ─────────────────────────────────────────────────

    private static OrderState Retained(
        string orderId = "client-1", decimal quantity = 10m, decimal filled = 0m, decimal? averagePrice = null,
        OrderStatus status = OrderStatus.Accepted, OrderSide side = OrderSide.Buy, string symbol = "AAPL") => new()
        {
            OrderId = orderId,
            Symbol = symbol,
            Side = side,
            Type = OrderType.Limit,
            Quantity = quantity,
            FilledQuantity = filled,
            AverageFillPrice = averagePrice,
            LimitPrice = 101m,
            Status = status,
            FundAccountId = RecoveryAccountId
        };

    private static readonly Guid RecoveryAccountId = Guid.Parse("7d2f6a52-6f0b-4a57-9c51-2f1f6f0f3b11");

    [Fact]
    public async Task Recovery_ByRetainedBrokerId_RestoresAWorkingOrder_AndThePollReportsItsLaterFillOnce()
    {
        var broker = new FakeBroker();
        var brokerId = broker.Seed("client-1", quantity: "10", state: "partially_filled", filled: "4", averagePrice: "100.50");
        await using var restarted = CreateSut(broker);
        await restarted.ConnectAsync();
        (await restarted.PollWorkingOrdersOnceAsync()).OrdersRead.Should().Be(0, "a restarted gateway knows no order until recovery");

        var recovered = await restarted.GetOrderForRecoveryAsync("client-1", Retained(), brokerId, []);

        recovered.Should().NotBeNull();
        recovered!.ClientOrderId.Should().Be("client-1");
        recovered.GatewayOrderId.Should().Be(brokerId);
        recovered.OrderStatus.Should().Be(OrderStatus.PartiallyFilled);
        recovered.OrderQuantity.Should().Be(10m);
        recovered.FilledQuantity.Should().Be(4m);
        recovered.FillPrice.Should().Be(100.50m);
        Drain(restarted).Should().BeEmpty("recovery evidence is returned to the caller, not published a second time");

        broker.Update(brokerId, state: "filled", filled: "10", averagePrice: "100.80");
        (await restarted.PollWorkingOrdersOnceAsync()).ReportsPublished.Should().Be(1);
        Drain(restarted).Should().ContainSingle().Which.FilledQuantity.Should().Be(10m);
        (await restarted.PollWorkingOrdersOnceAsync()).Should().Be(new RobinhoodOrderPollCycle(0, 0, null));
    }

    [Fact]
    public async Task Recovery_OfAnOrderFilledWhileDown_ReturnsItsFullCumulativeFill()
    {
        var broker = new FakeBroker();
        var brokerId = broker.Seed("client-1", quantity: "10", state: "filled", filled: "10", averagePrice: "99.25");
        await using var restarted = CreateSut(broker);
        await restarted.ConnectAsync();

        var recovered = await restarted.GetOrderForRecoveryAsync("client-1", Retained(), brokerId, []);

        recovered!.ReportType.Should().Be(ExecutionReportType.Fill);
        recovered.FilledQuantity.Should().Be(10m);
        recovered.FillPrice.Should().Be(99.25m);
    }

    [Fact]
    public async Task Recovery_WithoutARetainedAcknowledgement_FindsTheOrderByItsClientReference()
    {
        var broker = new FakeBroker();
        var brokerId = broker.Seed("client-1", quantity: "10", state: "cancelled", filled: "3", averagePrice: "100.00");
        broker.Seed("other-client", quantity: "10", state: "confirmed", filled: "0", averagePrice: null);
        await using var restarted = CreateSut(broker);
        await restarted.ConnectAsync();

        // The acknowledgement was lost, so no amendment can exist: the cancelled order is final.
        var recovered = await restarted.GetOrderForRecoveryAsync("client-1", Retained(), activeBrokerOrderId: null, []);
        recovered!.GatewayOrderId.Should().Be(brokerId);
        recovered.OrderStatus.Should().Be(OrderStatus.Cancelled);
        recovered.FilledQuantity.Should().Be(3m);

        (await restarted.GetOrderForRecoveryAsync("never-sent", Retained("never-sent"), null, [])).Should().BeNull();
        (await restarted.PollWorkingOrdersOnceAsync()).OrdersRead.Should().Be(0, "an unresolved lookup installs nothing to poll");
    }

    [Fact]
    public async Task Recovery_OfAnAmendedChain_AddsThePredecessorsFills()
    {
        var broker = new FakeBroker();
        var predecessor = broker.Seed("client-1", quantity: "10", state: "cancelled", filled: "2", averagePrice: "100.00");
        var successor = broker.Seed("replacement-ref", quantity: "10", state: "partially_filled", filled: "3", averagePrice: "110.00");
        await using var restarted = CreateSut(broker);
        await restarted.ConnectAsync();

        // Amended from 10 to 12 after 2 filled: the successor was sized 12 - 2 = 10.
        var recovered = await restarted.GetOrderForRecoveryAsync(
            "client-1", Retained(quantity: 12m, filled: 2m, averagePrice: 100m), successor, [predecessor]);

        recovered!.ClientOrderId.Should().Be("client-1");
        recovered.GatewayOrderId.Should().Be(successor);
        recovered.OrderQuantity.Should().Be(12m);
        recovered.FilledQuantity.Should().Be(5m);
        recovered.FillPrice.Should().Be((2m * 100m + 3m * 110m) / 5m);

        broker.Update(successor, state: "filled", filled: "10", averagePrice: "110.00");
        await restarted.PollWorkingOrdersOnceAsync();
        var fill = Drain(restarted).Should().ContainSingle().Subject;
        fill.FilledQuantity.Should().Be(12m, "the poll keeps the chain's earlier fills");
        fill.ClientOrderId.Should().Be("client-1");
    }

    [Fact]
    public async Task Recovery_WithEvidenceThatDoesNotMatchTheRetainedOrder_IsUnresolved()
    {
        var broker = new FakeBroker();
        var brokerId = broker.Seed("client-1", quantity: "10", state: "confirmed", filled: "0", averagePrice: null);
        var foreign = broker.Seed("someone-else", quantity: "10", state: "confirmed", filled: "0", averagePrice: null);
        var workingPredecessor = broker.Seed("earlier", quantity: "10", state: "confirmed", filled: "0", averagePrice: null);
        var incomplete = broker.Seed("client-2", quantity: "10", state: "partially_filled", filled: "4", averagePrice: null);
        await using var restarted = CreateSut(broker);
        await restarted.ConnectAsync();

        (await restarted.GetOrderForRecoveryAsync("client-1", Retained(side: OrderSide.Sell), brokerId, [])).Should().BeNull("side differs");
        (await restarted.GetOrderForRecoveryAsync("client-1", Retained(symbol: "MSFT"), brokerId, [])).Should().BeNull("instrument differs");
        (await restarted.GetOrderForRecoveryAsync("client-1", Retained(quantity: 11m), brokerId, [])).Should().BeNull("quantity differs");
        (await restarted.GetOrderForRecoveryAsync("client-1", Retained(), foreign, [])).Should().BeNull("the order carries another client reference");
        (await restarted.GetOrderForRecoveryAsync("client-1", Retained(), "missing", [])).Should().BeNull("the broker does not know the order");
        (await restarted.GetOrderForRecoveryAsync("client-1", Retained(), brokerId, [workingPredecessor])).Should().BeNull("a replaced member cannot still be working");
        (await restarted.GetOrderForRecoveryAsync("client-1", Retained(), null, [workingPredecessor])).Should().BeNull("earlier members without a current one contradict each other");
        (await restarted.GetOrderForRecoveryAsync("client-2", Retained("client-2"), incomplete, [])).Should().BeNull("an execution without a price is not evidence");

        (await restarted.PollWorkingOrdersOnceAsync()).OrdersRead.Should().Be(0, "no unresolved lookup installed a chain");
        // The same order is recovered once the evidence matches.
        (await restarted.GetOrderForRecoveryAsync("client-1", Retained(), brokerId, [])).Should().NotBeNull();
    }

    [Fact]
    public async Task Recovery_ByClientReferenceAlone_LeavesACancelledOrderUnresolved()
    {
        var broker = new FakeBroker();
        broker.Seed("cancelled-ref", quantity: "10", state: "cancelled", filled: "2", averagePrice: "100.00");
        var working = broker.Seed("working-ref", quantity: "10", state: "confirmed", filled: "0", averagePrice: null);
        await using var restarted = CreateSut(broker);
        await restarted.ConnectAsync();
        IBrokerageOrderRecoveryGateway byReference = restarted;

        // Without retained broker identities a cancelled order may have an unseen successor.
        (await byReference.GetOrderForRecoveryAsync("cancelled-ref")).Should().BeNull();
        (await byReference.GetOrderForRecoveryAsync("working-ref"))!.GatewayOrderId.Should().Be(working);
    }

    [Fact]
    public async Task ReconciliationService_AfterRestart_BooksTheFillFoundThroughRetainedBrokerIdentities()
    {
        var broker = new FakeBroker();
        var predecessor = broker.Seed("client-1", quantity: "10", state: "cancelled", filled: "2", averagePrice: "100.00");
        var successor = broker.Seed("replacement-ref", quantity: "10", state: "partially_filled", filled: "3", averagePrice: "110.00");
        var directory = Path.Combine(Path.GetTempPath(), $"robinhood-chain-recovery-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "orders.json");
            var retained = new FileBrokerageOrderRecoveryStore(path, "robinhood");
            retained.BindScope("live:TEST123");
            retained.Save(new RetainedBrokerageOrder(
                Retained(quantity: 12m, filled: 2m, averagePrice: 100m, status: OrderStatus.PartiallyFilled), successor, true)
            {
                BrokerOrderAliases = [predecessor, successor]
            });
            await using var restarted = CreateSut(broker);
            await restarted.ConnectAsync();
            await using var oms = new OrderManagementSystem(restarted, NullLogger<OrderManagementSystem>.Instance,
                recoveryStore: new FileBrokerageOrderRecoveryStore(path, "robinhood"),
                portfolioState: new PaperTradingPortfolio(100_000m));
            await oms.StartAsync();
            oms.GetRecoveryOrders(RecoveryAccountId).Should().ContainSingle();

            await new BrokerageExecutionReconciliationService(NullLogger<BrokerageExecutionReconciliationService>.Instance)
                .RecoverOrdersAsync(restarted, oms, RecoveryAccountId);

            var order = oms.GetOrder("client-1")!;
            order.FilledQuantity.Should().Be(5m, "the successor's three shares are added to the two already booked");
            order.Quantity.Should().Be(12m);
            order.Status.Should().Be(OrderStatus.PartiallyFilled);
            oms.GetRecoveryOrders(RecoveryAccountId).Should().BeEmpty();
            broker.OrderPosts.Should().Be(0, "recovery never submits an order");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static RobinhoodBrokerageGateway CreateSut(
        FakeBroker broker, RobinhoodOrderPollOptions? options = null, TimeProvider? clock = null) =>
        new(new FakeClientFactory(broker), NullLogger<RobinhoodBrokerageGateway>.Instance,
            accessToken: "test-token", pollOptions: options ?? RobinhoodOrderPollOptions.Disabled, timeProvider: clock);

    private static OrderRequest LimitBuy(decimal quantity = 1m, string clientOrderId = "client-1") => new()
    {
        Symbol = "AAPL",
        Side = OrderSide.Buy,
        Type = OrderType.Limit,
        TimeInForce = TimeInForce.Day,
        Quantity = quantity,
        LimitPrice = 101m,
        ClientOrderId = clientOrderId
    };

    private static List<ExecutionReport> Drain(RobinhoodBrokerageGateway sut)
    {
        // The report channel is unbounded-wait; anything already published is readable at once.
        var reports = new List<ExecutionReport>();
        using var none = new CancellationTokenSource();
        var enumerator = sut.StreamExecutionReportsAsync(none.Token).GetAsyncEnumerator(none.Token);
        try
        {
            while (true)
            {
                var next = enumerator.MoveNextAsync();
                if (!next.IsCompleted)
                {
                    none.Cancel();
                    try
                    { next.AsTask().GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) { }
                    return reports;
                }

                if (!next.Result)
                    return reports;
                reports.Add(enumerator.Current);
            }
        }
        finally
        {
            try
            { enumerator.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
        }
    }

    /// <summary>
    /// A fake clock that also reports how many timers have been created, so a test can wait for the
    /// gateway's poll loop to reach its next delay instead of racing its thread-pool continuation.
    /// </summary>
    private sealed class DelayRecordingTimeProvider : FakeTimeProvider
    {
        private readonly SemaphoreSlim _created = new(0);
        private int _consumed;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _created.Release();
            return timer;
        }

        /// <summary>Waits until at least <paramref name="count"/> timers have been created in total.</summary>
        public async Task WaitForDelaysAsync(int count)
        {
            using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            for (; _consumed < count; _consumed++)
                await _created.WaitAsync(bound.Token);
        }
    }

    private sealed class FakeClientFactory(FakeBroker broker) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(broker, disposeHandler: false);
    }

    /// <summary>Serves the account, instrument and order routes from mutable in-memory order state.</summary>
    private sealed class FakeBroker : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, FakeOrder> _orders = new(StringComparer.Ordinal);
        private int _nextId;
        private int _orderReads;
        private int _orderPosts;
        private int _cancels;

        public string InitialState { get; init; } = "confirmed";
        public HttpStatusCode? OrderReadFailure { get; set; }
        public Action<string>? OnCancel { get; set; }
        public ConcurrentQueue<string> Requests { get; } = new();
        public bool Unauthorized { get; set; }
        public int OrderReads => Volatile.Read(ref _orderReads);
        public int OrderPosts => Volatile.Read(ref _orderPosts);
        public int Cancels => Volatile.Read(ref _cancels);

        /// <summary>Places an order in the broker's book as an earlier process left it.</summary>
        public string Seed(string refId, string quantity, string state, string? filled, string? averagePrice, bool option = false)
        {
            var order = new FakeOrder(
                $"{(option ? "option" : "order")}-{Interlocked.Increment(ref _nextId)}", refId, option, quantity, state, filled, averagePrice);
            _orders[order.Id] = order;
            return order.Id;
        }

        public void Update(string id, string state, string? filled, string? averagePrice) =>
            _orders[id] = _orders[id] with { State = state, Filled = filled, AveragePrice = averagePrice };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var path = request.RequestUri!.AbsolutePath;
            Requests.Enqueue(request.RequestUri.AbsoluteUri);
            if (Unauthorized)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);

            if (path == "/accounts/")
                return Json(new
                {
                    results = new[]
                    {
                        new
                        {
                            url = "https://api.robinhood.com/accounts/TEST123/",
                            account_number = "TEST123",
                            equity = "10000.00",
                            cash = "5000.00",
                            buying_power = "9000.00",
                            deactivated = false
                        }
                    }
                });
            if (path == "/instruments/")
                return Json(new { results = new[] { new { url = "https://api.robinhood.com/instruments/abc/", symbol = "AAPL" } } });
            if (path == "/options/instruments/opt-close/")
                return Json(new { url = OptionInstrumentUrl, chain_symbol = "AAPL", type = "call" });

            var option = path.StartsWith("/options/orders/", StringComparison.Ordinal);
            var segments = path.Trim('/').Split('/');
            var tail = option ? segments.Skip(2).ToArray() : segments.Skip(1).ToArray();
            if (request.Method == HttpMethod.Post && tail.Length == 0)
            {
                Interlocked.Increment(ref _orderPosts);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var order = new FakeOrder(
                    $"{(option ? "option" : "order")}-{Interlocked.Increment(ref _nextId)}",
                    body.RootElement.GetProperty("ref_id").GetString()!, option,
                    body.RootElement.GetProperty("quantity").GetString()!, InitialState, "0", null);
                _orders[order.Id] = order;
                return Json(order.ToBody());
            }

            if (request.Method == HttpMethod.Post && tail is [var cancelId, "cancel"])
            {
                Interlocked.Increment(ref _cancels);
                OnCancel?.Invoke(cancelId);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            }

            if (request.Method == HttpMethod.Get && tail.Length == 0)
            {
                // The order history filtered by client reference, as recovery reads it.
                var reference = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["ref_id"];
                return Json(new
                {
                    results = _orders.Values.Where(order => order.Option == option && order.RefId == reference)
                        .Select(order => order.ToBody()).ToArray(),
                    next = (string?)null
                });
            }

            if (request.Method == HttpMethod.Get && tail is [var id])
            {
                Interlocked.Increment(ref _orderReads);
                if (OrderReadFailure is { } failure)
                    return new HttpResponseMessage(failure);
                return _orders.TryGetValue(id, out var found) && found.Option == option
                    ? Json(found.ToBody())
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
    }

    private sealed record FakeOrder(
        string Id, string RefId, bool Option, string Quantity, string State, string? Filled, string? AveragePrice)
    {
        public object ToBody() => Option
            ? new
            {
                id = Id,
                ref_id = RefId,
                chain_symbol = "AAPL",
                direction = "credit",
                quantity = Quantity,
                processed_quantity = Filled,
                average_price = AveragePrice,
                type = "limit",
                time_in_force = "gfd",
                price = "1.25",
                legs = new[]
                {
                    new { option = OptionInstrumentUrl, side = "sell", ratio_quantity = 1, position_effect = "close" }
                },
                state = State,
                created_at = "2024-01-02T10:00:00Z"
            }
            : new
            {
                id = Id,
                ref_id = RefId,
                symbol = "AAPL",
                side = "buy",
                type = "limit",
                time_in_force = "gfd",
                quantity = Quantity,
                price = "101",
                cumulative_quantity = Filled,
                average_price = AveragePrice,
                state = State,
                created_at = "2024-01-02T10:00:00Z"
            };
    }
}
