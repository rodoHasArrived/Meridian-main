using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Meridian.Core.Config;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Storage.Archival;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaBrokerageGatewayTests
{
    private static OrderRequest BoundaryOrder(OrderType type = OrderType.Market) => new()
    {
        Symbol = "AAPL",
        Side = Meridian.Execution.Sdk.OrderSide.Buy,
        Type = type,
        Quantity = 1m,
        ClientOrderId = "boundary-1"
    };

    [Fact]
    public async Task SubmitOrderAsync_LocalRefusals_ProveNothingWasSent()
    {
        using var env = AlpacaEnvScope.Clear();
        var sends = 0;
        var handler = new BoundaryHandler(_ => { sends++; return new HttpResponseMessage(HttpStatusCode.OK); });

        await using var disconnected = CreateSut(handler);
        await using var unhealthy = CreateSut(handler, tradeUpdates: new AlpacaTradeUpdatesClient(
            new AlpacaOptions(KeyId: "test-key", SecretKey: "test-secret"),
            NullLogger<AlpacaTradeUpdatesClient>.Instance, new AtomicFileWriterAdapter()));
        MarkConnected(unhealthy);
        await using var unsupported = CreateSut(handler);
        MarkConnected(unsupported);
        await using var keyless = new AlpacaBrokerageGateway(new StubHttpClientFactory(handler),
            new AlpacaOptions(KeyId: "", SecretKey: ""), NullLogger<AlpacaBrokerageGateway>.Instance);
        MarkConnected(keyless);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        foreach (var (submit, reason) in new (Func<Task>, string)[]
        {
            (() => disconnected.SubmitOrderAsync(BoundaryOrder()), "*not connected*"),
            (() => unhealthy.SubmitOrderAsync(BoundaryOrder()), "*stream is unhealthy*"),
            (() => unsupported.SubmitOrderAsync(BoundaryOrder(OrderType.TrailingStop)), "*exactly one of TrailPrice*"),
            (() => keyless.SubmitOrderAsync(BoundaryOrder()), "*KeyId and SecretKey are required*"),
            (() => unsupported.SubmitOrderAsync(BoundaryOrder(), cancelled.Token), "*not sent*")
        })
        {
            await submit.Should().ThrowAsync<BrokerageRequestNotSentException>().WithMessage(reason);
        }

        sends.Should().Be(0);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("dns")]
    [InlineData("cancelled")]
    [InlineData("server-error")]
    [InlineData("incomplete-acknowledgement")]
    public async Task SubmitOrderAsync_FailureFromTheSendOnwards_NeverClaimsNothingWasSent(string failure)
    {
        await using var sut = CreateSut(new BoundaryHandler(_ => failure switch
        {
            "refused" => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused",
                new SocketException((int)SocketError.ConnectionRefused)),
            "dns" => throw new HttpRequestException(HttpRequestError.NameResolutionError, "no such host"),
            "cancelled" => throw new TaskCanceledException("timed out"),
            "server-error" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") }
        }));
        MarkConnected(sut);

        var error = await Record.ExceptionAsync(() => sut.SubmitOrderAsync(BoundaryOrder()));

        error.Should().NotBeNull();
        error.Should().NotBeOfType<BrokerageRequestNotSentException>();
    }

    private sealed class BoundaryHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Yield();
            return respond(request);
        }
    }
}
