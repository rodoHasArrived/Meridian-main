using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Domain.Collectors;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Resilience;
using Meridian.Tests.TestHelpers;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaConnectionReadinessTests
{
    [Fact]
    public async Task Options_UsesBinaryCommandsAndReassemblesMessagePackBeforeDecodingBothReceivePaths()
    {
        // Fixed MessagePack vectors from an independent encoder include a 64-bit timestamp extension.
        await using var server = await LoopbackServer.StartAsync();
        await using var manager = new WebSocketConnectionManager("options", new WebSocketConnectionConfig
        {
            BinaryCodec = AlpacaOptionsCodec.Instance,
            UseProtocolKeepAlive = true
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await manager.ConnectAsync(server.Uri, ct: timeout.Token);
        var connection = await server.AcceptAsync(timeout.Token);
        await connection.SendBinaryAsync("9182a154a773756363657373", false, timeout.Token);
        await connection.SendBinaryAsync("a36d7367a9636f6e6e6563746564", true, timeout.Token);
        (await manager.ReadOneMessageAsync(timeout.Token)).Should().Be("""[{"T":"success","msg":"connected"}]""");
        await manager.SendAsync("""{"action":"subscribe","trades":["SYN"]}""", timeout.Token);
        (await connection.ReadAsync(timeout.Token)).Should().Be("82a6616374696f6ea9737562736372696265a674726164657391a353594e");
        var frame = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.StartReceiveLoop(value => { frame.TrySetResult(value); return Task.CompletedTask; });
        await connection.SendBinaryAsync("9182a154a171a174d7ff526a", false, timeout.Token);
        await connection.SendBinaryAsync("90d06b16c2e8", true, timeout.Token);
        using var document = JsonDocument.Parse(await frame.Task.WaitAsync(timeout.Token));
        document.RootElement[0].GetProperty("t").GetDateTimeOffset().Should().Be(
            DateTimeOffset.FromUnixTimeSeconds(1796653800).AddTicks(3456789));
    }

    [Theory]
    [InlineData("9182a154a773756363657373a36d7367a9636f6e6e6563746564c0")]
    [InlineData("919191919191919191919191919191919191919191c0")]
    [InlineData("81a16bc407736563726574")]
    [InlineData("81a154d7010000000000000000")]
    public void Options_RejectsTrailingDeepTruncatedAndUnknownExtensionDataWithoutEcho(string hex)
    {
        var read = () => AlpacaOptionsCodec.Instance.Decode(Convert.FromHexString(hex));
        read.Should().Throw<InvalidDataException>().WithMessage("Invalid Alpaca options WebSocket message.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Options_DoesNotAcceptTextOrOversizeControls(bool text)
    {
        await using var server = await LoopbackServer.StartAsync();
        await using var manager = new WebSocketConnectionManager("options", new WebSocketConnectionConfig
        {
            BinaryCodec = AlpacaOptionsCodec.Instance,
            MaxMessageSizeBytes = 12
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await manager.ConnectAsync(server.Uri, ct: timeout.Token);
        var connection = await server.AcceptAsync(timeout.Token);
        if (text)
            await connection.SendAsync("[]", timeout.Token);
        else
        {
            await connection.SendBinaryAsync("9182a154a773756363657373", false, timeout.Token);
            await connection.SendBinaryAsync("a36d7367a9636f6e6e6563746564", true, timeout.Token);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.ReadOneMessageAsync(timeout.Token));
        manager.GetDiagnosticsSnapshot().OversizedMessages.Should().Be(text ? 0 : 1);
        manager.GetDiagnosticsSnapshot().ParseFailures.Should().Be(text ? 1 : 0);
    }

    private const string Print = """{"T":"t","S":"SPY","i":42,"x":"V","p":25.10,"s":7,"t":"2026-12-08T15:01:00Z","z":"B"}""";
    private const string Subscribed = """{"T":"subscription","trades":["SPY"],"corrections":["SPY"],"cancelErrors":["SPY"]}""";

    [Fact]
    public async Task StockSubscription_RejectsPlausibleJsonInABinaryControlFrame()
    {
        await using var server = await LoopbackServer.StartAsync();
        await using var client = CreateClient(server.Uri, reconnectAttempts: 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        client.SubscribeTrades(new("SPY"));
        var connecting = client.ConnectAsync(timeout.Token);
        var connection = await server.AcceptAsync(timeout.Token);
        await AuthenticateAsync(connection, timeout.Token);
        AssertSymbols(await connection.ReadAsync(timeout.Token), "subscribe", "trades", "SPY");
        var payload = Encoding.UTF8.GetBytes($"[{Subscribed}]");
        await connection.SendBinaryAsync(Convert.ToHexString(payload), true, timeout.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => connecting);
        client.GetConnectionDiagnosticsSnapshot().ActiveSubscriptions.Should().Be(0);
        client.GetConnectionDiagnosticsSnapshot().ParseFailures.Should().Be(1);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AFeedDenial_WinsOverTransientErrorsAndQuarantinesUnconfirmedTicks(bool first, bool together)
    {
        await using var server = await LoopbackServer.StartAsync();
        var publisher = new TestMarketEventPublisher();
        await using var client = new TestAlpacaClient(new TradeDataCollector(publisher), new QuoteCollector(publisher), server.Uri, 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        client.SubscribeTrades(new("SPY"));
        var connecting = client.ConnectAsync(timeout.Token);
        var connection = await server.AcceptAsync(timeout.Token);
        await AuthenticateAsync(connection, timeout.Token);
        AssertSymbols(await connection.ReadAsync(timeout.Token), "subscribe", "trades", "SPY");
        const string denied = """{"T":"error","code":409,"msg":"fixture-private"}""";
        const string limit = """{"T":"error","code":406}""";
        var failures = first ? $"{denied},{limit}" : $"{limit},{denied}";
        if (!together)
            await connection.SendAsync($"[{Print}]", timeout.Token);
        await connection.SendAsync(together ? $"[{Print},{Subscribed},{failures}]" : $"[{Subscribed},{failures}]", timeout.Token);
        var error = await Assert.ThrowsAsync<AuthenticationException>(() => connecting);
        error.Message.Should().NotContain("fixture-private");
        client.LastControlRejection.Should().Be(StreamControlRejection.InsufficientSubscription);
        var observed = client.GetConnectionDiagnosticsSnapshot().Streams!.Single(s => s.RequestedSubscriptions != null);
        observed.AcknowledgedSubscriptions.Should().Be(0);
        observed.LastControlRejection.Should().Be(nameof(StreamControlRejection.InsufficientSubscription));
        await client.ReceiveForTestAsync($"[{Subscribed},{Print}]");
        publisher.PublishedEvents.Should().NotContain(e => e.Type == MarketEventType.Trade);
        publisher.PublishedEvents.Count(e => e.Type == MarketEventType.Integrity).Should().Be(2);
    }

    [Fact]
    public async Task ValidSubscriptionFrame_AdmitsItsFirstTickAndBlocksOtherChannels()
    {
        await using var server = await LoopbackServer.StartAsync();
        var publisher = new TestMarketEventPublisher();
        await using var client = new TestAlpacaClient(new TradeDataCollector(publisher), new QuoteCollector(publisher), server.Uri, 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        client.SubscribeTrades(new("SPY"));
        var connecting = client.ConnectAsync(timeout.Token);
        var connection = await server.AcceptAsync(timeout.Token);
        await AuthenticateAsync(connection, timeout.Token);
        AssertSymbols(await connection.ReadAsync(timeout.Token), "subscribe", "trades", "SPY");
        await connection.SendAsync($"[{Subscribed},{Print}]", timeout.Token);
        await connecting;
        await client.ReceiveForTestAsync($"[{Print.Replace("SPY", "AAPL")}]");
        publisher.PublishedEvents.Should().ContainSingle(e => e.Type == MarketEventType.Trade && e.Symbol == "SPY");
        publisher.PublishedEvents.Should().ContainSingle(e => e.Type == MarketEventType.Integrity && e.Symbol == "AAPL");
    }

    [Theory]
    [InlineData("""[{"T":"error","T":"success","msg":"authenticated","code":409}]""")]
    [InlineData("""[{"T":"success","msg":"connected","msg":"authenticated"}]""")]
    public async Task AmbiguousAuthentication_CannotAuthorizeAFeed(string frame)
    {
        await using var server = await LoopbackServer.StartAsync();
        await using var client = CreateClient(server.Uri, reconnectAttempts: 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        client.SubscribeTrades(new("SPY"));
        var connecting = client.ConnectAsync(timeout.Token);
        var connection = await server.AcceptAsync(timeout.Token);
        AssertAction(await connection.ReadAsync(timeout.Token), "auth");
        await connection.SendAsync(frame, timeout.Token);
        await Assert.ThrowsAsync<JsonException>(() => connecting);
        client.GetConnectionDiagnosticsSnapshot().IsConnected.Should().BeFalse();
        connection.HasMessages.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHiddenSubscriptionRefusal_CannotEstablishOrRetainProof(bool previouslyConfirmed)
    {
        const string ambiguous = """
            [{"T":"error","T":"subscription","trades":["SPY"],"corrections":["SPY"],"cancelErrors":["SPY"]}]
            """;
        await using var server = await LoopbackServer.StartAsync();
        await using var client = CreateClient(server.Uri, reconnectAttempts: 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        client.SubscribeTrades(new("SPY"));
        var connecting = client.ConnectAsync(timeout.Token);
        var connection = await server.AcceptAsync(timeout.Token);
        await AuthenticateAsync(connection, timeout.Token);
        AssertSymbols(await connection.ReadAsync(timeout.Token), "subscribe", "trades", "SPY");
        if (previouslyConfirmed)
        {
            await AcknowledgeAsync(connection, timeout.Token, trades: ["SPY"], corrections: ["SPY"], cancelErrors: ["SPY"]);
            await connecting;
            client.GetConnectionDiagnosticsSnapshot().ActiveSubscriptions.Should().Be(1);
            await client.ReceiveForTestAsync(ambiguous);
        }
        else
        {
            await connection.SendAsync(ambiguous, timeout.Token);
            await Assert.ThrowsAsync<JsonException>(() => connecting);
        }
        client.GetConnectionDiagnosticsSnapshot().ActiveSubscriptions.Should().Be(0);
    }

    [Fact]
    public async Task AnAcknowledgedQuietStock_UsesOnlyProtocolKeepAlive()
    {
        await using var server = await LoopbackServer.StartAsync();
        var publisher = new TestMarketEventPublisher();
        await using var client = new TestAlpacaClient(new TradeDataCollector(publisher), new QuoteCollector(publisher),
            server.Uri, 0, TimeSpan.FromMilliseconds(100));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var id = client.SubscribeTrades(new("ILLQ"));
        var connecting = client.ConnectAsync(timeout.Token);
        var connection = await server.AcceptAsync(timeout.Token);
        await AuthenticateAsync(connection, timeout.Token);
        AssertSymbols(await connection.ReadAsync(timeout.Token), "subscribe", "trades", "ILLQ");
        await AcknowledgeAsync(connection, timeout.Token, trades: ["ILLQ"], corrections: ["ILLQ"], cancelErrors: ["ILLQ"]);
        await connecting;

        // The server transport handles PING/PONG. Its application must never
        // see the binary timestamp that the generic application heartbeat sends.
        using var quiet = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.ReadAsync(quiet.Token).AsTask());
        (await client.WaitForSubscriptionsAsync([id], timeout.Token)).Covers([id]).Should().BeTrue();
        client.ReplayAttempts.Should().Be(1);
        publisher.PublishedEvents.Should().BeEmpty();
    }
}
