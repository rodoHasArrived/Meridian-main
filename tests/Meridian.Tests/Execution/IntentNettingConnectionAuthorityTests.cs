using System.Collections.Concurrent;
using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Storage.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// The netting window consults the operator's order-connection setting last, as a direct dispatch
/// does, so a connection turned off while orders were held refuses them unsent with the direct
/// dispatch's own reason.
/// </summary>
public sealed class IntentNettingConnectionAuthorityTests : IDisposable
{
    private const string ConnectionCode = "ORDER_CONNECTION_DISABLED";
    private const string ConnectionReason = "The operator turned off new orders on this broker connection.";
    private static readonly Guid Account = Guid.Parse("4c0d7a52-8f3e-4b61-9d2a-7e5f1c3b9a10");
    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(500);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", "intent-netting-connection", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 24, 15, 0, 0, TimeSpan.Zero));
    private readonly ConcurrentQueue<OrderRequest> _submitted = new();
    private volatile OrderConnectionRefusal? _connection;

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConnectionTurnedOffWhileHeld_RefusesEveryOrderUnsent_WithTheDirectDispatchReason(bool twoRuns)
    {
        var netting = Coordinator();
        var a = netting.EnlistAsync(Member("a-1", "run-a", 10m), CancellationToken.None);
        var b = netting.EnlistAsync(Member("b-1", twoRuns ? "run-b" : "run-a", 5m), CancellationToken.None);
        await WaitUntilAsync(() => netting.HeldCount == 2);

        _connection = new OrderConnectionRefusal(ConnectionCode, ConnectionReason);
        _clock.Advance(Window);

        foreach (var held in new[] { a, b })
        {
            var refusal = await held.Invoking(task => task).Should().ThrowAsync<BrokerageRequestNotSentException>();
            refusal.Which.Message.Should().Be(ConnectionReason, "a held order refuses exactly as a direct dispatch does");
        }

        _submitted.Should().BeEmpty("neither the combined order nor any single order may reach the gateway");
        var dispositions = await netting.Journal.ReadDispositionsAsync(CancellationToken.None);
        dispositions.Should().HaveCount(2).And.OnlyContain(disposition =>
            disposition.Kind == IntentNettingDispositionKinds.Refused &&
            disposition.ReasonCode == ConnectionCode &&
            disposition.Reason == ConnectionReason &&
            disposition.RoutedQuantity == 0m);
    }

    [Fact]
    public async Task ConnectionStillOn_RoutesTheCombinedOrder()
    {
        var netting = Coordinator();
        var a = netting.EnlistAsync(Member("a-1", "run-a", 10m), CancellationToken.None);
        var b = netting.EnlistAsync(Member("b-1", "run-b", 5m), CancellationToken.None);
        await WaitUntilAsync(() => netting.HeldCount == 2);

        _clock.Advance(Window);
        await (await a)!;
        await (await b)!;

        _submitted.Should().ContainSingle().Which.Quantity.Should().Be(15m);
    }

    [Fact]
    public async Task UnreadableConnectionSetting_RefusesHeldOrdersUnsent()
    {
        var netting = Coordinator(() => throw new InvalidOperationException("settings unavailable"));
        var a = netting.EnlistAsync(Member("a-1", "run-a", 10m), CancellationToken.None);
        await WaitUntilAsync(() => netting.HeldCount == 1);

        _clock.Advance(Window);

        await a.Invoking(task => task).Should().ThrowAsync<BrokerageRequestNotSentException>();
        _submitted.Should().BeEmpty();
        (await netting.Journal.ReadDispositionsAsync(CancellationToken.None)).Should().ContainSingle().Which.ReasonCode
            .Should().Be(IntentNettingReasonCodes.ConnectionUnavailable);
    }

    private IntentNettingCoordinator Coordinator(Func<OrderConnectionRefusal?>? checkConnection = null) =>
        new(new IntentNettingOptions { Enabled = true, Window = Window },
            new IntentNettingJournal(new FileOperationalCaseHistoryStore(_root)),
            new IntentNettingRoute(
                IsRestricted: () => false,
                CheckCombined: (_, _) => Task.FromResult<string?>(null),
                CheckDispatch: (_, _) => Task.FromResult<string?>(null),
                Submit: request =>
                {
                    _submitted.Enqueue(request);
                    return Task.FromResult(new ExecutionReport
                    {
                        OrderId = $"broker-{request.ClientOrderId}",
                        ClientOrderId = request.ClientOrderId,
                        ReportType = ExecutionReportType.New,
                        Symbol = request.Symbol,
                        Side = request.Side,
                        OrderStatus = OrderStatus.Accepted,
                        OrderQuantity = request.Quantity
                    });
                },
                CancelByClientOrderId: _ => throw new NotSupportedException(),
                CheckConnection: checkConnection ?? (() => _connection)),
            _clock, NullLogger.Instance);

    private static IntentNettingMember Member(string orderId, string runId, decimal quantity) =>
        new(orderId, runId, Account, new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = quantity,
            ClientOrderId = orderId,
            FundAccountId = Account
        });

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
}
