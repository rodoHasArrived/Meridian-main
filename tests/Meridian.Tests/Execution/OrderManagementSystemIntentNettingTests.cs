using System.Collections.Concurrent;
using System.Threading.Channels;
using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Events;
using Meridian.Execution.Models;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Storage.Operations;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// The opt-in account netting window: same-side strategy-run market orders on one fund account are
/// routed as one combined order and its fills are allocated back to each run's own order.
/// </summary>
public sealed class OrderManagementSystemIntentNettingTests : IAsyncDisposable
{
    private static readonly Guid Account = Guid.Parse("4c0d7a52-8f3e-4b61-9d2a-7e5f1c3b9a10");
    private static readonly Guid OtherAccount = Guid.Parse("9b1e2f43-6a7c-4d58-8e09-1f2a3b4c5d6e");
    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(500);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", "intent-netting", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 24, 15, 0, 0, TimeSpan.Zero));
    private readonly List<OrderManagementSystem> _systems = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var oms in _systems)
            await oms.DisposeAsync();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task NettingOff_RoutesEachRunsOrderImmediatelyUnderItsOwnId()
    {
        var gateway = new NettingGateway();
        var oms = await StartAsync(gateway, enabled: false);

        var first = await oms.SubmitAsync(Command("run-a", "a-1", OrderSide.Buy, 30m));
        var second = await oms.SubmitAsync(Command("run-b", "b-1", OrderSide.Buy, 10m));

        first.Success.Should().BeTrue(first.ErrorMessage);
        second.Success.Should().BeTrue(second.ErrorMessage);
        gateway.Submitted.Select(request => (request.ClientOrderId, request.Quantity))
            .Should().Equal(("a-1", 30m), ("b-1", 10m));
        oms.IntentNetting.Should().BeNull("netting is off unless enabled");
        (await oms.GetIntentNettingDispositionsAsync()).Should().BeEmpty();
        (await new FileOperationalCaseHistoryStore(_root).ReadAsync(new() { CaseType = IntentNettingJournal.CaseType }))
            .Should().BeEmpty("nothing is journaled when netting is off");
    }

    [Fact]
    public async Task SameSideOrdersFromTwoRuns_RouteAsOneOrder_AndPartialFillsAreAllocatedProportionally()
    {
        var gateway = new NettingGateway();
        var oms = await StartAsync(gateway);

        var a = oms.SubmitAsync(Command("run-a", "a-1", OrderSide.Buy, 30m));
        var b = oms.SubmitAsync(Command("run-b", "b-1", OrderSide.Buy, 10m));
        var c = oms.SubmitAsync(Command("run-c", "c-1", OrderSide.Buy, 20m));
        await WaitUntilAsync(() => oms.IntentNetting!.HeldCount == 3);
        gateway.Submitted.Should().BeEmpty("the orders are held until the window closes");

        _clock.Advance(Window);
        var results = await Task.WhenAll(a, b, c);

        results.Should().OnlyContain(result => result.Success);
        var combined = gateway.Submitted.Should().ContainSingle().Which;
        combined.Quantity.Should().Be(60m);
        combined.Side.Should().Be(OrderSide.Buy);
        combined.FundAccountId.Should().Be(Account);
        combined.ClientOrderId.Should().StartWith(IntentNettingCoordinator.CombinedOrderPrefix);
        oms.GetOrder(combined.ClientOrderId!).Should().BeNull("the combined order is not tracked as an order of its own");
        oms.GetOrder("a-1")!.RunId.Should().Be("run-a");

        // 15 of 60: targets 7.5 / 2.5 / 5. Floors give 7 / 2 / 5; the spare unit goes to the larger
        // shortfall, tied between a and b, so to the earlier order.
        await gateway.PublishAsync(gateway.Report(combined, OrderStatus.PartiallyFilled, filled: 15m, price: 100m));
        await WaitUntilAsync(() => oms.GetOrder("c-1")!.FilledQuantity == 5m && oms.GetOrder("a-1")!.FilledQuantity == 8m);
        oms.GetOrder("b-1")!.FilledQuantity.Should().Be(2m);
        oms.GetOrder("a-1")!.Status.Should().Be(OrderStatus.PartiallyFilled);

        // The rest at 101, reported as the latest fill price.
        await gateway.PublishAsync(gateway.Report(combined, OrderStatus.Filled, filled: 60m, price: 101m));
        await WaitUntilAsync(() => new[] { "a-1", "b-1", "c-1" }.All(id => oms.GetOrder(id)!.Status == OrderStatus.Filled));

        oms.GetOrder("a-1")!.FilledQuantity.Should().Be(30m);
        oms.GetOrder("b-1")!.FilledQuantity.Should().Be(10m);
        oms.GetOrder("c-1")!.FilledQuantity.Should().Be(20m);
        oms.GetOrder("a-1")!.AverageFillPrice.Should().BeApproximately((8m * 100m + 22m * 101m) / 30m, 0.0000001m);
        oms.GetOrder("b-1")!.AverageFillPrice.Should().BeApproximately((2m * 100m + 8m * 101m) / 10m, 0.0000001m);
        oms.GetOrder("c-1")!.AverageFillPrice.Should().BeApproximately((5m * 100m + 15m * 101m) / 20m, 0.0000001m);

        var dispositions = await oms.GetIntentNettingDispositionsAsync();
        dispositions.Should().HaveCount(3).And.OnlyContain(disposition =>
            disposition.Kind == IntentNettingDispositionKinds.Aggregated &&
            disposition.CombinedOrderId == combined.ClientOrderId && disposition.CombinedQuantity == 60m &&
            disposition.RoutedQuantity == disposition.RequestedQuantity);
    }

    [Fact]
    public async Task OppositeSides_AreNeverCrossed_EachSideRoutesSeparately()
    {
        var gateway = new NettingGateway();
        var oms = await StartAsync(gateway);

        var buyA = oms.SubmitAsync(Command("run-a", "a-1", OrderSide.Buy, 10m));
        var sellB = oms.SubmitAsync(Command("run-b", "b-1", OrderSide.Sell, 4m));
        var buyC = oms.SubmitAsync(Command("run-c", "c-1", OrderSide.Buy, 6m));
        await WaitUntilAsync(() => oms.IntentNetting!.HeldCount == 3);
        _clock.Advance(Window);
        (await Task.WhenAll(buyA, sellB, buyC)).Should().OnlyContain(result => result.Success);

        gateway.Submitted.Should().HaveCount(2);
        gateway.Submitted.Should().ContainSingle(request => request.Side == OrderSide.Buy && request.Quantity == 16m,
            "only the same-side buys combine; nothing is netted against the sell");
        gateway.Submitted.Should().ContainSingle(request => request.Side == OrderSide.Sell && request.ClientOrderId == "b-1" &&
            request.Quantity == 4m);
        var dispositions = await oms.GetIntentNettingDispositionsAsync();
        dispositions.Single(disposition => disposition.OrderId == "b-1").Should().Match<IntentNettingDisposition>(disposition =>
            disposition.Kind == IntentNettingDispositionKinds.RoutedIndividually &&
            disposition.ReasonCode == IntentNettingReasonCodes.SingleRunWindow && disposition.RoutedQuantity == 4m);
    }

    [Fact]
    public async Task OrdersFromOneRunOrDifferentAccounts_AreNotCombined()
    {
        var gateway = new NettingGateway();
        var oms = await StartAsync(gateway);

        var first = oms.SubmitAsync(Command("run-a", "a-1", OrderSide.Buy, 10m));
        var second = oms.SubmitAsync(Command("run-a", "a-2", OrderSide.Buy, 5m));
        var otherAccount = oms.SubmitAsync(Command("run-b", "b-1", OrderSide.Buy, 7m, OtherAccount));
        await WaitUntilAsync(() => oms.IntentNetting!.HeldCount == 3);
        _clock.Advance(Window);
        (await Task.WhenAll(first, second, otherAccount)).Should().OnlyContain(result => result.Success);

        gateway.Submitted.Select(request => request.ClientOrderId).Should().BeEquivalentTo(["a-1", "a-2", "b-1"]);
    }

    [Fact]
    public async Task LimitOrders_AreNeverHeldOrCombined()
    {
        var gateway = new NettingGateway();
        var oms = await StartAsync(gateway);

        static OrderRequest Limit(OrderRequest order) => order with { Type = OrderType.Limit, LimitPrice = 100m };
        var first = await oms.SubmitAsync(Command("run-a", "a-1", OrderSide.Buy, 10m, shape: Limit));
        var second = await oms.SubmitAsync(Command("run-b", "b-1", OrderSide.Buy, 10m, shape: Limit));

        first.Success.Should().BeTrue(first.ErrorMessage);
        second.Success.Should().BeTrue(second.ErrorMessage);
        gateway.Submitted.Select(request => request.ClientOrderId).Should().Equal("a-1", "b-1");
        (await oms.GetIntentNettingDispositionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task CombinedOrderOverTheCap_RoutesEachOrderOnItsOwn()
    {
        var gateway = new NettingGateway();
        var oms = await StartAsync(gateway, maxCombinedQuantity: 25m);

        var a = oms.SubmitAsync(Command("run-a", "a-1", OrderSide.Buy, 20m));
        var b = oms.SubmitAsync(Command("run-b", "b-1", OrderSide.Buy, 10m));
        await WaitUntilAsync(() => oms.IntentNetting!.HeldCount == 2);
        _clock.Advance(Window);
        (await Task.WhenAll(a, b)).Should().OnlyContain(result => result.Success);

        gateway.Submitted.Select(request => (request.ClientOrderId, request.Quantity))
            .Should().BeEquivalentTo([("a-1", 20m), ("b-1", 10m)]);
        (await oms.GetIntentNettingDispositionsAsync()).Should().OnlyContain(disposition =>
            disposition.Kind == IntentNettingDispositionKinds.RoutedIndividually &&
            disposition.ReasonCode == IntentNettingReasonCodes.CombinedOrderRefused);
    }

    [Fact]
    public async Task UnderTheKillSwitch_AReductionIsNotHeld()
    {
        var controls = new ExecutionOperatorControlService(
            new ExecutionOperatorControlOptions(Path.Combine(_root, "controls")), NullLogger<ExecutionOperatorControlService>.Instance)
        {
            WorkingReductionQuantityProbe = (_, _) => 0m
        };
        var bypass = await controls.CreateManualOverrideAsync(new ManualOverrideRequest(
            ExecutionManualOverrideKinds.BypassOrderControls, "Flatten under the halt", "ops", Symbol: "AAPL"));
        await controls.SetCircuitBreakerAsync(isOpen: true, reason: "Operator halt", changedBy: "ops");
        var gateway = new NettingGateway();
        var oms = await StartAsync(gateway, controls: controls, portfolio: new HeldPosition("AAPL", 10m));

        var result = await oms.SubmitAsync(Command("run-a", "a-1", OrderSide.Sell, 10m, shape: order => order with
        {
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["manualOverrideId"] = bypass.OverrideId }
        })).WaitAsync(TimeSpan.FromSeconds(10));

        result.Success.Should().BeTrue(result.ErrorMessage);
        gateway.Submitted.Should().ContainSingle(request => request.ClientOrderId == "a-1",
            "the reduction routes at once without the window clock moving");
        (await oms.GetIntentNettingDispositionsAsync()).Should().ContainSingle().Which.Should().Match<IntentNettingDisposition>(
            disposition => disposition.Kind == IntentNettingDispositionKinds.Bypassed &&
                disposition.ReasonCode == IntentNettingReasonCodes.KillSwitchBypass);
    }

    [Fact]
    public async Task KillSwitchSweep_RefusesHeldOrdersUnsent_InsteadOfRoutingThem()
    {
        var gateway = new NettingGateway();
        var oms = await StartAsync(gateway);

        var a = oms.SubmitAsync(Command("run-a", "a-1", OrderSide.Buy, 10m));
        var b = oms.SubmitAsync(Command("run-b", "b-1", OrderSide.Buy, 5m));
        await WaitUntilAsync(() => oms.IntentNetting!.HeldCount == 2);

        var sweep = await oms.CancelAllAsync().WaitAsync(TimeSpan.FromSeconds(30));
        var results = await Task.WhenAll(a, b);

        results.Should().OnlyContain(result => !result.Success && result.ErrorMessage!.Contains(IntentNettingReasonCodes.SweepRefused));
        gateway.Submitted.Should().BeEmpty("a sweep never sends an order that had not reached the gateway");
        gateway.Cancelled.Should().BeEmpty("nothing was sent, so nothing needs cancelling");
        sweep.StillWorking.Should().BeEmpty();
        oms.GetOrder("a-1")!.Status.Should().Be(OrderStatus.Rejected);
        (await oms.GetIntentNettingDispositionsAsync()).Should().HaveCount(2).And.OnlyContain(disposition =>
            disposition.Kind == IntentNettingDispositionKinds.Refused &&
            disposition.ReasonCode == IntentNettingReasonCodes.SweepRefused && disposition.RoutedQuantity == 0m);

        // The window clock moving afterwards sends nothing either.
        _clock.Advance(Window);
        await Task.Delay(50);
        gateway.Submitted.Should().BeEmpty();
    }

    [Fact]
    public async Task BreakerOpenedWhileHeld_TheWindowRefusesOpeningOrdersAtClose()
    {
        var controls = new ExecutionOperatorControlService(
            new ExecutionOperatorControlOptions(Path.Combine(_root, "controls")), NullLogger<ExecutionOperatorControlService>.Instance)
        {
            WorkingReductionQuantityProbe = (_, _) => 0m
        };
        var gateway = new NettingGateway();
        var oms = await StartAsync(gateway, controls: controls);

        var a = oms.SubmitAsync(Command("run-a", "a-1", OrderSide.Buy, 10m));
        var b = oms.SubmitAsync(Command("run-b", "b-1", OrderSide.Buy, 5m));
        await WaitUntilAsync(() => oms.IntentNetting!.HeldCount == 2);

        // The breaker opens without a sweep (for example before its trip handler runs).
        await controls.SetCircuitBreakerAsync(isOpen: true, reason: "Operator halt", changedBy: "ops");
        _clock.Advance(Window);
        var results = await Task.WhenAll(a, b);

        results.Should().OnlyContain(result => !result.Success);
        gateway.Submitted.Should().BeEmpty("passing the controls before the hold is not permission to route after the trip");
        (await oms.GetIntentNettingDispositionsAsync()).Should().HaveCount(2).And.OnlyContain(disposition =>
            disposition.Kind == IntentNettingDispositionKinds.Refused &&
            disposition.ReasonCode == IntentNettingReasonCodes.ControlsClosed);
    }

    [Fact]
    public async Task CancellingAHeldOrder_WithdrawsItUnsent_AndTheRestOfTheWindowStillRoutes()
    {
        var gateway = new NettingGateway();
        var oms = await StartAsync(gateway);
        var a = oms.SubmitAsync(Command("run-a", "a-1", OrderSide.Buy, 30m));
        var b = oms.SubmitAsync(Command("run-b", "b-1", OrderSide.Buy, 10m));
        var c = oms.SubmitAsync(Command("run-c", "c-1", OrderSide.Buy, 20m));
        await WaitUntilAsync(() => oms.IntentNetting!.HeldCount == 3);

        var cancel = await oms.CancelOrderAsync("a-1").WaitAsync(TimeSpan.FromSeconds(30));

        cancel.Success.Should().BeTrue(cancel.ErrorMessage);
        cancel.OrderState!.Status.Should().Be(OrderStatus.Rejected, "the order was refused before it was sent");
        var withdrawn = await a;
        withdrawn.Success.Should().BeFalse();
        withdrawn.ErrorMessage.Should().Contain(IntentNettingReasonCodes.CancelledWhileHeld);
        oms.IntentNetting!.HeldCount.Should().Be(2);

        _clock.Advance(Window);
        (await Task.WhenAll(b, c)).Should().OnlyContain(result => result.Success);
        gateway.Submitted.Should().ContainSingle().Which.Quantity.Should().Be(30m, "only b and c are combined");
        gateway.Cancelled.Should().BeEmpty();
        (await oms.GetIntentNettingDispositionsAsync()).Should().ContainSingle(disposition =>
            disposition.OrderId == "a-1" && disposition.Kind == IntentNettingDispositionKinds.Refused &&
            disposition.ReasonCode == IntentNettingReasonCodes.CancelledWhileHeld);
    }

    [Fact]
    public async Task CombinedOrder_OneRunCannotCancelItsShare_ButTheSweepCancelsTheCombinedOrderForEveryRun()
    {
        var gateway = new NettingGateway();
        var oms = await StartAsync(gateway);
        var a = oms.SubmitAsync(Command("run-a", "a-1", OrderSide.Buy, 30m));
        var b = oms.SubmitAsync(Command("run-b", "b-1", OrderSide.Buy, 10m));
        await WaitUntilAsync(() => oms.IntentNetting!.HeldCount == 2);

        _clock.Advance(Window);
        await Task.WhenAll(a, b);
        var combined = gateway.Submitted.Single();
        await gateway.PublishAsync(gateway.Report(combined, OrderStatus.PartiallyFilled, filled: 8m, price: 50m));
        await WaitUntilAsync(() => oms.GetOrder("a-1")!.FilledQuantity == 6m && oms.GetOrder("b-1")!.FilledQuantity == 2m);

        var alone = await oms.CancelOrderAsync("b-1");
        alone.Success.Should().BeFalse();
        alone.ErrorMessage.Should().Contain(IntentNettingReasonCodes.MemberActionUnsupported);
        gateway.Cancelled.Should().BeEmpty();

        await oms.CancelAllAsync().WaitAsync(TimeSpan.FromSeconds(30));

        gateway.Cancelled.Should().Equal([combined.ClientOrderId], "the combined order is cancelled once for every run");
        oms.GetOrder("a-1")!.Should().Match<OrderState>(order => order.Status == OrderStatus.Cancelled && order.FilledQuantity == 6m);
        oms.GetOrder("b-1")!.Should().Match<OrderState>(order => order.Status == OrderStatus.Cancelled && order.FilledQuantity == 2m);
    }

    [Fact]
    public async Task RepeatedSweep_SendsTheCombinedCancellationAgain_AfterTheGatewayRefusedIt()
    {
        var gateway = new NettingGateway { RejectCancels = true };
        var oms = await StartAsync(gateway);
        var a = oms.SubmitAsync(Command("run-a", "a-1", OrderSide.Buy, 30m));
        var b = oms.SubmitAsync(Command("run-b", "b-1", OrderSide.Buy, 10m));
        await WaitUntilAsync(() => oms.IntentNetting!.HeldCount == 2);
        _clock.Advance(Window);
        await Task.WhenAll(a, b);
        var combined = gateway.Submitted.Single();

        var first = await oms.CancelAllAsync().WaitAsync(TimeSpan.FromSeconds(30));
        first.StillWorking.Should().NotBeEmpty("the gateway refused the combined cancellation");
        oms.GetOrder("a-1")!.Status.Should().Be(OrderStatus.Accepted);
        var refusedAttempts = gateway.Cancelled.Count;

        gateway.RejectCancels = false;
        await oms.CancelAllAsync().WaitAsync(TimeSpan.FromSeconds(30));

        gateway.Cancelled.Should().HaveCountGreaterThan(refusedAttempts).And.OnlyContain(id => id == combined.ClientOrderId,
            "the second sweep sends the cancellation again instead of replaying the refusal");
        oms.GetOrder("a-1")!.Status.Should().Be(OrderStatus.Cancelled);
        oms.GetOrder("b-1")!.Status.Should().Be(OrderStatus.Cancelled);
    }

    [Fact]
    public async Task SweepCancelCarryingARacedFill_BooksEachMembersShareAndCommissionOnce()
    {
        var gateway = new NettingGateway();
        var trades = new RecordingTrades();
        var oms = await StartAsync(gateway, trades: trades);
        var a = oms.SubmitAsync(Command("run-a", "a-1", OrderSide.Buy, 30m));
        var b = oms.SubmitAsync(Command("run-b", "b-1", OrderSide.Buy, 10m));
        await WaitUntilAsync(() => oms.IntentNetting!.HeldCount == 2);
        _clock.Advance(Window);
        await Task.WhenAll(a, b);
        var combined = gateway.Submitted.Single();
        // The cancellation acknowledgement carries a last fill of 8 with its commission.
        gateway.CancelReport = request => gateway.Report(request, OrderStatus.Cancelled, filled: 8m, price: 50m) with
        {
            ReportType = ExecutionReportType.Cancelled,
            LastFillQuantity = 8m,
            Commission = 8m,
            ExecutionId = "exec-cancel-race"
        };

        await oms.CancelAllAsync().WaitAsync(TimeSpan.FromSeconds(30));

        oms.GetOrder("a-1")!.Should().Match<OrderState>(order => order.Status == OrderStatus.Cancelled && order.FilledQuantity == 6m);
        oms.GetOrder("b-1")!.Should().Match<OrderState>(order => order.Status == OrderStatus.Cancelled && order.FilledQuantity == 2m);
        await WaitUntilAsync(() => trades.Events.Count >= 2);
        var fills = trades.Events.ToList();
        fills.Select(fill => (fill.OrderId, fill.FilledQuantity)).Should().BeEquivalentTo([("a-1", 6m), ("b-1", 2m)]);
        fills.Sum(fill => fill.Commission).Should().Be(8m, "the broker charged 8 in total, split by each member's share");
        gateway.Cancelled.Should().Equal([combined.ClientOrderId]);
    }

    [Fact]
    public async Task ReusedClientOrderId_AfterARejectedCombinedOrder_IsNotTreatedAsNetted()
    {
        var gateway = new NettingGateway { RejectCombined = true };
        var oms = await StartAsync(gateway);
        var a = oms.SubmitAsync(Command("run-a", "a-1", OrderSide.Buy, 30m));
        var b = oms.SubmitAsync(Command("run-b", "b-1", OrderSide.Buy, 10m));
        await WaitUntilAsync(() => oms.IntentNetting!.HeldCount == 2);
        _clock.Advance(Window);
        (await Task.WhenAll(a, b)).Should().OnlyContain(result => !result.Success);
        oms.GetOrder("a-1")!.Status.Should().Be(OrderStatus.Rejected);

        var retry = oms.SubmitAsync(Command("run-a", "a-1", OrderSide.Buy, 30m));
        await WaitUntilAsync(() => oms.IntentNetting!.HeldCount == 1 || retry.IsCompleted);
        _clock.Advance(Window);
        var retried = await retry;
        retried.Success.Should().BeTrue(retried.ErrorMessage);
        gateway.Submitted.Last().ClientOrderId.Should().Be("a-1", "the retry routes on its own");

        var cancel = await oms.CancelOrderAsync("a-1");

        cancel.Success.Should().BeTrue(cancel.ErrorMessage);
        gateway.Cancelled.Should().Equal(["a-1"], "the new incarnation is cancelled at the gateway under its own id");
    }

    [Fact]
    public async Task CombinedOrderTheRiskRulesWouldRefuse_RoutesEachOrderOnItsOwn_WithoutReservingAgain()
    {
        var risk = new CombinedSizeRisk(maxQuantity: 25m);
        var gateway = new NettingGateway();
        var oms = await StartAsync(gateway, risk: risk);

        var a = oms.SubmitAsync(Command("run-a", "a-1", OrderSide.Buy, 20m));
        var b = oms.SubmitAsync(Command("run-b", "b-1", OrderSide.Buy, 20m));
        await WaitUntilAsync(() => oms.IntentNetting!.HeldCount == 2);
        _clock.Advance(Window);
        (await Task.WhenAll(a, b)).Should().OnlyContain(result => result.Success);

        gateway.Submitted.Select(request => (request.ClientOrderId, request.Quantity))
            .Should().BeEquivalentTo([("a-1", 20m), ("b-1", 20m)]);
        risk.Validated.Should().BeEquivalentTo([20m, 20m], "each order is validated, and reserves, once as its own order");
        risk.Previewed.Should().Equal([40m], "the combined size is checked by the observation-only pass");
        (await oms.GetIntentNettingDispositionsAsync()).Should().OnlyContain(disposition =>
            disposition.Kind == IntentNettingDispositionKinds.RoutedIndividually &&
            disposition.ReasonCode == IntentNettingReasonCodes.CombinedOrderRefused &&
            disposition.Reason!.Contains("governed approval"));
    }

    [Fact]
    public async Task CombinedOrderWithinTheRiskRules_RoutesAsOne()
    {
        var risk = new CombinedSizeRisk(maxQuantity: 100m);
        var gateway = new NettingGateway();
        var oms = await StartAsync(gateway, risk: risk);

        var a = oms.SubmitAsync(Command("run-a", "a-1", OrderSide.Buy, 20m));
        var b = oms.SubmitAsync(Command("run-b", "b-1", OrderSide.Buy, 20m));
        await WaitUntilAsync(() => oms.IntentNetting!.HeldCount == 2);
        _clock.Advance(Window);
        (await Task.WhenAll(a, b)).Should().OnlyContain(result => result.Success);

        gateway.Submitted.Should().ContainSingle().Which.Quantity.Should().Be(40m);
        risk.Previewed.Should().Equal([40m]);
    }

    [Fact]
    public async Task OnThePaperGateway_TheCombinedFillInTheAcknowledgementIsBookedOnEachRun()
    {
        var feed = new Meridian.Execution.Adapters.LiveMarketDataCache();
        feed.RecordTrade("AAPL", new Meridian.Contracts.Domain.Models.Trade(DateTimeOffset.UtcNow, "AAPL", 100m, 100,
            Meridian.Contracts.Domain.Enums.AggressorSide.Buy, 1));
        await using var paper = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance, liveFeed: feed,
            costOptions: new Meridian.Execution.PaperMatching.PaperTradingCostOptions
            {
                CommissionKind = Meridian.Execution.PaperMatching.PaperCommissionKind.PerShare,
                CommissionRate = 0.01m,
                CommissionMinimum = 0m
            });
        var portfolio = new PaperTradingPortfolio(100_000m);
        var trades = new RecordingTrades();
        var oms = new OrderManagementSystem(paper, NullLogger<OrderManagementSystem>.Instance, portfolioState: portfolio,
            tradeEventPublisher: trades,
            options: new OrderManagementSystemOptions
            {
                IntentNetting = new IntentNettingOptions { Enabled = true, Window = Window }
            },
            orderIntentHistory: new FileOperationalCaseHistoryStore(_root))
        {
            IntentNettingClock = _clock
        };
        _systems.Add(oms);
        await oms.StartAsync();

        var a = oms.SubmitAsync(Command("run-a", "a-1", OrderSide.Buy, 30m));
        var b = oms.SubmitAsync(Command("run-b", "b-1", OrderSide.Buy, 10m));
        await WaitUntilAsync(() => oms.IntentNetting!.HeldCount == 2);
        _clock.Advance(Window);
        var results = await Task.WhenAll(a, b);

        results.Should().OnlyContain(result => result.Success, string.Join(";", results.Select(result => result.ErrorMessage)));
        oms.GetOrder("a-1")!.Should().Match<OrderState>(order => order.Status == OrderStatus.Filled && order.FilledQuantity == 30m);
        oms.GetOrder("b-1")!.Should().Match<OrderState>(order => order.Status == OrderStatus.Filled && order.FilledQuantity == 10m);
        await WaitUntilAsync(() => trades.Events.Count >= 2);
        var fills = trades.Events.ToList();
        fills.Select(fill => (fill.OrderId, fill.FilledQuantity)).Should().BeEquivalentTo([("a-1", 30m), ("b-1", 10m)]);
        var price = fills[0].FillPrice;
        fills.Should().OnlyContain(fill => fill.FillPrice == price);
        fills.Sum(fill => fill.Commission).Should().Be(0.40m);
        fills.Single(fill => fill.OrderId == "a-1").Commission.Should().Be(0.30m);
        portfolio.Positions["AAPL"].ExactQuantity.Should().Be(40m);
        portfolio.Cash.Should().Be(100_000m - 40m * price - 0.40m, "the cash moves once for the combined order, split across runs");
    }

    [Fact]
    public async Task LateReportForAnUnknownCombinedOrder_IsDroppedRatherThanAdopted()
    {
        var gateway = new NettingGateway();
        var trades = new RecordingTrades();
        var oms = await StartAsync(gateway, trades: trades);
        var orphan = Order("mnet-retired-window", OrderSide.Buy, 10m);

        await gateway.PublishAsync(gateway.Report(orphan, OrderStatus.Filled, filled: 10m, price: 100m));
        // A later, tracked order's report proves the stream has moved past the orphan.
        var probe = await oms.SubmitAsync(Command("run-a", "probe-1", OrderSide.Buy, 1m, shape: order => order with
        {
            Type = OrderType.Limit,
            LimitPrice = 99m
        }));
        probe.Success.Should().BeTrue(probe.ErrorMessage);
        await gateway.PublishAsync(gateway.Report(gateway.Submitted.Last(), OrderStatus.Filled, filled: 1m, price: 99m));
        await WaitUntilAsync(() => oms.GetOrder("probe-1")!.Status == OrderStatus.Filled);

        oms.GetOrder("mnet-retired-window").Should().BeNull("a combined order's report is never adopted as an untracked order");
        trades.Events.Should().NotContain(fill => fill.OrderId == "mnet-retired-window");
    }

    [Fact]
    public async Task RestartMidWindow_RefusesHeldOrdersWithACode_AndNeverSendsThem()
    {
        var firstGateway = new NettingGateway();
        var first = await StartAsync(firstGateway);
        var a = first.SubmitAsync(Command("run-a", "a-1", OrderSide.Buy, 10m));
        var b = first.SubmitAsync(Command("run-b", "b-1", OrderSide.Buy, 5m));
        await WaitUntilAsync(() => first.IntentNetting!.HeldCount == 2);
        // The process stops here: the first host's window never closes.

        var restartedGateway = new NettingGateway();
        var restarted = await StartAsync(restartedGateway);

        var refused = await restarted.GetIntentNettingDispositionsAsync();
        refused.Should().HaveCount(2).And.OnlyContain(disposition =>
            disposition.Kind == IntentNettingDispositionKinds.Refused &&
            disposition.ReasonCode == IntentNettingReasonCodes.WindowInterrupted && disposition.RoutedQuantity == 0m);
        refused.Select(disposition => disposition.OrderId).Should().BeEquivalentTo(["a-1", "b-1"]);
        restartedGateway.Submitted.Should().BeEmpty("held orders are refused, never replayed");

        // Stopping the abandoned host refuses its held orders unsent too; the restart's record stands.
        await first.DisposeAsync();
        (await Task.WhenAll(a, b)).Should().OnlyContain(result => !result.Success);
        firstGateway.Submitted.Should().BeEmpty();
        (await restarted.GetIntentNettingDispositionsAsync()).Should().HaveCount(2).And.OnlyContain(disposition =>
            disposition.ReasonCode == IntentNettingReasonCodes.WindowInterrupted);

        // A later restart has nothing left to refuse.
        var again = await StartAsync(new NettingGateway());
        (await again.GetIntentNettingDispositionsAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task LiveRuns_KeepTheirOwnLiveAuthorization_AndARefusedRunIsLeftOutOfTheCombinedOrder()
    {
        var budget = new RecordingAuthorization(refusedRunId: "run-over");
        var gateway = new NettingGateway(ExecutionMode.Live);
        var liveRuns = new LiveRunOrderAuthority(Account);
        var oms = await StartAsync(gateway, liveRuns: liveRuns, budget: budget);

        var a = oms.SubmitAsync(Command("run-a", "a-1", OrderSide.Buy, 10m, artifactId: "artifact-a"));
        var over = oms.SubmitAsync(Command("run-over", "o-1", OrderSide.Buy, 50m, artifactId: "artifact-over"));
        var b = oms.SubmitAsync(Command("run-b", "b-1", OrderSide.Buy, 20m, artifactId: "artifact-b"));
        (await over).Success.Should().BeFalse("the run its authorization refuses is refused as its own order");
        await WaitUntilAsync(() => oms.IntentNetting!.HeldCount == 2 || a.IsCompleted || b.IsCompleted);
        a.IsCompleted.Should().BeFalse(a.IsCompleted ? a.Result.ErrorMessage : null);
        b.IsCompleted.Should().BeFalse(b.IsCompleted ? b.Result.ErrorMessage : null);
        _clock.Advance(Window);
        var results = await Task.WhenAll(a, b);

        results.Should().OnlyContain(result => result.Success, string.Join(";", results.Select(result => result.ErrorMessage)));
        gateway.Submitted.Should().ContainSingle().Which.Quantity.Should().Be(30m);
        budget.Requests.Should().NotBeEmpty();
        // The quote is 100 USD, so each run's authorization measures only its own order's notional.
        budget.Requests.Should().OnlyContain(request =>
            request.RunId == "run-a" && request.UsdNotional == 1_000m ||
            request.RunId == "run-b" && request.UsdNotional == 2_000m ||
            request.RunId == "run-over" && request.UsdNotional == 5_000m,
            "each run's authorization measures only its own order, never the combined quantity");
    }

    private async Task<OrderManagementSystem> StartAsync(NettingGateway gateway, bool enabled = true,
        decimal? maxCombinedQuantity = null, ExecutionOperatorControlService? controls = null, IPortfolioState? portfolio = null,
        LiveRunOrderAuthority? liveRuns = null, ILiveStrategyOrderAuthorization? budget = null, IRiskValidator? risk = null,
        RecordingTrades? trades = null)
    {
        var options = new OrderManagementSystemOptions
        {
            IntentNetting = new IntentNettingOptions { Enabled = enabled, Window = Window, MaxCombinedQuantity = maxCombinedQuantity }
        };
        var oms = liveRuns is null
            ? new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance, operatorControls: controls,
                portfolioState: portfolio, options: options, orderIntentHistory: new FileOperationalCaseHistoryStore(_root),
                riskValidator: risk, tradeEventPublisher: trades)
            {
                IntentNettingClock = _clock
            }
            : new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
                brokerageConfiguration: LiveConfiguration(gateway.GatewayId), liveOrderReadinessGate: new ApprovedReadiness(),
                options: options, strategyRunAuthority: liveRuns.Source, orderIntentHistory: new FileOperationalCaseHistoryStore(_root),
                liveStrategyAuthorization: budget, accountPermissions: liveRuns, marketReferences: new FreshQuote(),
                instrumentCoverage: new FreshQuote())
            {
                IntentNettingClock = _clock
            };
        _systems.Add(oms);
        await oms.StartAsync();
        return oms;
    }

    private static BrokerageConfiguration LiveConfiguration(string gatewayId)
    {
        var configuration = new BrokerageConfiguration
        {
            Gateway = gatewayId,
            LiveExecutionEnabled = true,
            ProductionRoutingPhaseEnabled = true,
            ReadOnlyVerificationPassed = true,
            PaperLifecycleTestsPassed = true,
            ReplayEvidencePassed = true
        };
        configuration.ValidationGates.RequireValidationArtifactsForOrderPlacement = false;
        configuration.BrokerFlows[gatewayId] = new BrokerFlowFlags { ProductionOrderRoutingEnabled = true };
        return configuration;
    }

    private static OrderSubmitCommand Command(string runId, string orderId, OrderSide side, decimal quantity, Guid? account = null,
        Func<OrderRequest, OrderRequest>? shape = null, string? artifactId = null)
    {
        var fundAccount = account ?? Account;
        var grant = new ExecutionAccountGrant(fundAccount, "live-trading-engine", ExecutionAccountGrantSources.StrategyRun,
            DateTimeOffset.UtcNow);
        var order = Order(orderId, side, quantity) with { FundAccountId = fundAccount };
        return new OrderSubmitCommand(shape?.Invoke(order) ?? order,
            OrderSubmissionAuthority.ForStrategyRun("live-trading-engine", grant, runId, artifactId));
    }

    private static OrderRequest Order(string orderId, OrderSide side, decimal quantity) => new()
    {
        Symbol = "AAPL",
        Side = side,
        Type = OrderType.Market,
        Quantity = quantity,
        ClientOrderId = orderId,
        FundAccountId = Account
    };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The expected netting state was not reached.");
            await Task.Delay(10);
        }
    }

    private sealed class NettingGateway(ExecutionMode mode = ExecutionMode.Paper) : IExecutionGateway, IExecutionGatewayModeProvider
    {
        private readonly Channel<ExecutionReport> _reports = Channel.CreateUnbounded<ExecutionReport>();
        private readonly ConcurrentDictionary<string, OrderRequest> _orders = new(StringComparer.Ordinal);

        public ConcurrentQueue<OrderRequest> Submitted { get; } = new();
        public ConcurrentQueue<string> Cancelled { get; } = new();

        /// <summary>Refuses every cancellation while set.</summary>
        public bool RejectCancels { get; set; }

        /// <summary>Rejects every combined netting order on submission.</summary>
        public bool RejectCombined { get; init; }

        /// <summary>Replaces the confirmed cancellation acknowledgement.</summary>
        public Func<OrderRequest, ExecutionReport>? CancelReport { get; set; }
        public string GatewayId => "netting-test-gateway";
        public ExecutionMode ExecutionMode => mode;
        public bool IsConnected => true;

        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<ExecutionReport> SubmitOrderAsync(OrderRequest request, CancellationToken ct = default)
        {
            Submitted.Enqueue(request);
            _orders[request.ClientOrderId!] = request;
            if (RejectCombined && request.ClientOrderId!.StartsWith(IntentNettingCoordinator.CombinedOrderPrefix, StringComparison.Ordinal))
                return Task.FromResult(Report(request, OrderStatus.Rejected, filled: 0m, price: null) with
                {
                    ReportType = ExecutionReportType.Rejected,
                    RejectReason = "Venue refused the order."
                });
            return Task.FromResult(Report(request, OrderStatus.Accepted, filled: 0m, price: null) with
            {
                ReportType = ExecutionReportType.New
            });
        }

        public Task<ExecutionReport> CancelOrderAsync(string orderId, CancellationToken ct = default)
        {
            Cancelled.Enqueue(orderId);
            var request = _orders[orderId];
            if (RejectCancels)
                return Task.FromResult(Report(request, OrderStatus.Accepted, filled: 0m, price: null) with
                {
                    ReportType = ExecutionReportType.CancelRejected,
                    RejectReason = "Cancel refused; retry."
                });
            return Task.FromResult(CancelReport?.Invoke(request) ?? Report(request, OrderStatus.Cancelled, filled: 0m, price: null) with
            {
                ReportType = ExecutionReportType.Cancelled
            });
        }

        public Task<ExecutionReport> ModifyOrderAsync(string orderId, OrderModification modification, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ExecutionReport> StreamExecutionReportsAsync(CancellationToken ct = default) =>
            _reports.Reader.ReadAllAsync(ct);

        public ValueTask PublishAsync(ExecutionReport report) => _reports.Writer.WriteAsync(report);

        public ExecutionReport Report(OrderRequest request, OrderStatus status, decimal filled, decimal? price) => new()
        {
            OrderId = $"broker-{request.ClientOrderId}",
            GatewayOrderId = $"broker-{request.ClientOrderId}",
            ClientOrderId = request.ClientOrderId,
            ReportType = status is OrderStatus.Filled ? ExecutionReportType.Fill
                : status is OrderStatus.PartiallyFilled ? ExecutionReportType.PartialFill : ExecutionReportType.New,
            Symbol = request.Symbol,
            Side = request.Side,
            OrderStatus = status,
            OrderQuantity = request.Quantity,
            FilledQuantity = filled,
            FillPrice = price
        };
    }

    private sealed class RecordingAuthorization(string refusedRunId) : ILiveStrategyOrderAuthorization
    {
        public ConcurrentQueue<(string RunId, decimal? UsdNotional)> Requests { get; } = new();

        public Task<LiveStrategyOrderAuthorizationLease> AcquireAsync(string runId, string? strategyArtifactId, Guid? fundAccountId,
            string symbol, Func<decimal?> measureUsdNotional, CancellationToken ct)
        {
            Requests.Enqueue((runId, measureUsdNotional()));
            return Task.FromResult(new LiveStrategyOrderAuthorizationLease(
                runId == refusedRunId ? "The run's live authorization refuses the order." : null));
        }
    }

    /// <summary>
    /// Approves every order it validates; its observation-only pass escalates any order larger than
    /// <paramref name="maxQuantity"/>, as an order-notional escalation band would.
    /// </summary>
    private sealed class CombinedSizeRisk(decimal maxQuantity) : IRiskValidator, IRiskPreviewValidator
    {
        public ConcurrentQueue<decimal> Validated { get; } = new();
        public ConcurrentQueue<decimal> Previewed { get; } = new();

        public Task<RiskValidationResult> ValidateOrderAsync(OrderRequest request, CancellationToken ct = default)
        {
            Validated.Enqueue(request.Quantity);
            return Task.FromResult(RiskValidationResult.Approved());
        }

        public Task<RiskValidationResult> PreviewResolvedOrderAsync(GatewayResolvedOrder order, CancellationToken ct = default)
        {
            var request = order.ToRiskRequest();
            Previewed.Enqueue(request.Quantity);
            return Task.FromResult(request.Quantity > maxQuantity
                ? RiskValidationResult.Escalated($"Quantity {request.Quantity} is in the escalation band.")
                : RiskValidationResult.Approved());
        }
    }

    private sealed class RecordingTrades : ITradeEventPublisher
    {
        public ConcurrentQueue<TradeExecutedEvent> Events { get; } = new();

        public void Publish(TradeExecutedEvent tradeEvent) => Events.Enqueue(tradeEvent);
    }

    private sealed class FreshQuote : IOrderMarketReferenceSource, IOrderInstrumentCoverageSource
    {
        public OrderMarketReference GetReference(string symbol, OrderSide side) => new(100m, DateTimeOffset.UtcNow, "netting-test");
        public Task<bool> IsUsdEquityAsync(OrderRequest request, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class ApprovedReadiness : ILiveOrderReadinessGate
    {
        public Task<LiveOrderReadinessDecision> EvaluateAsync(LiveOrderReadinessRequest request, CancellationToken ct = default) =>
            Task.FromResult(LiveOrderReadinessDecision.Approved("retained/readiness/netting"));
    }

    private sealed class HeldPosition(string symbol, decimal quantity) : IPortfolioState
    {
        public decimal Cash => 100_000m;
        public decimal PortfolioValue => 100_000m;
        public decimal UnrealisedPnl => 0m;
        public decimal RealisedPnl => 0m;
        public IReadOnlyDictionary<string, IPosition> Positions { get; } = new Dictionary<string, IPosition>(StringComparer.OrdinalIgnoreCase)
        {
            [symbol] = new Position(symbol, quantity)
        };

        private sealed record Position(string Symbol, decimal Held) : IPosition
        {
            public long Quantity => (long)Held;
            public decimal ExactQuantity => Held;
            public decimal AverageCostBasis => 100m;
            public decimal UnrealizedPnl => 0m;
            public decimal RealizedPnl => 0m;
            public IReadOnlyDictionary<string, decimal> OwnerQuantities { get; } =
                new Dictionary<string, decimal> { [Account.ToString("D")] = Held };
        }
    }
}
