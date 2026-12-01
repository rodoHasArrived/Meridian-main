using System.Net;
using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaBrokerageGatewayTests
{
    [Fact]
    public async Task OmsAmendment_CancelledBeforeThePatch_IsNotSentAndLeavesTheOrderUnblocked()
    {
        using var stop = new CancellationTokenSource();
        var cancelOnRead = false;
        var patches = 0;
        using var handler = new Meridian.Tests.TestHelpers.StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v2/account")
                return new(HttpStatusCode.OK) { Content = BuildAccountResponse() };
            if (request.Method == HttpMethod.Patch)
            {
                patches++;
                return new(HttpStatusCode.OK)
                {
                    Content = BuildOrderResponse("candidate", "pending_new",
                        clientOrderId: "candidate-client", qty: "20", replaces: "original", limitPrice: "150")
                };
            }
            if (request.Method == HttpMethod.Get && cancelOnRead)
            {
                cancelOnRead = false;
                stop.Cancel(); // the caller gives up while the pre-PATCH read is in flight
            }
            return new(HttpStatusCode.OK)
            {
                Content = BuildOrderResponse("original", "accepted", clientOrderId: "local", qty: "10", limitPrice: "150")
            };
        });
        await using var gateway = CreateSut(handler);
        await gateway.ConnectAsync();
        var alpaca = new SimulatedAlpaca(gateway);
        await using var oms = new OrderManagementSystem(alpaca, NullLogger<OrderManagementSystem>.Instance,
            portfolioState: new PaperTradingPortfolio(100_000m));
        await oms.StartAsync();
        (await oms.PlaceOrderAsync(new OrderRequest
        {
            ClientOrderId = "local",
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10m,
            LimitPrice = 150m
        })).Success.Should().BeTrue();
        // The stream's copy of the placement report changes the tracked order when it lands. If it
        // lands while an amendment is reserving exposure, the OMS refuses that amendment before the
        // gateway is called, so the second modify below would send no PATCH.
        await alpaca.WaitForStreamReportAppliedAsync();
        cancelOnRead = true;

        var cancelled = await oms.ModifyOrderAsync("local", new OrderModification { NewQuantity = 20m }, stop.Token);

        cancelled.Success.Should().BeFalse();
        patches.Should().Be(0);
        oms.GetExposureReservingOrders().Single().Quantity.Should().Be(10m, "the unsent amendment released its reservation");
        var retried = await oms.ModifyOrderAsync("local", new OrderModification { NewQuantity = 20m });
        // If the retry ever fails to reach the PATCH again, say why instead of only a count.
        patches.Should().Be(1,
            "neither the OMS nor the gateway retained the unsent attempt (retry: success={0}, error=\"{1}\"; first attempt error=\"{2}\"; order={3})",
            retried.Success, retried.ErrorMessage, cancelled.ErrorMessage, oms.GetOrder("local"));
    }
}
