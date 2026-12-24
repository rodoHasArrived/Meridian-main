using System.Net.WebSockets;
using System.Text;
using System.Text.Unicode;
using System.Threading.Channels;
using FluentAssertions;
using Meridian.Infrastructure.Resilience;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Prometheus;
using Xunit;

namespace Meridian.Tests.Infrastructure.Resilience;

/// <summary>
/// Exercises message assembly in <see cref="WebSocketConnectionManager"/> over a loopback socket:
/// a character split across frames used to be decoded per frame and stored as U+FFFD.
/// </summary>
public sealed class WebSocketReceiveLoopTests
{
    private const string MultibyteMessage = """{"name":"Société 株式 🚀"}""";

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    public async Task ReceiveLoop_CharacterSplitAcrossFrames_IsDecodedWhole(int frameBytes)
    {
        await using var fixture = await ReceiveFixture.StartAsync("split");
        fixture.Manager.StartReceiveLoop(fixture.Record);

        await fixture.SendAsync(Encoding.UTF8.GetBytes(MultibyteMessage), frameBytes);

        (await fixture.NextAsync()).Should().Be(MultibyteMessage);
    }

    [Fact]
    public async Task ReadOneMessage_CharacterSplitAcrossFrames_IsDecodedWhole()
    {
        await using var fixture = await ReceiveFixture.StartAsync("handshake");

        await fixture.SendAsync(Encoding.UTF8.GetBytes(MultibyteMessage), frameBytes: 1);

        (await fixture.Manager.ReadOneMessageAsync(fixture.Timeout)).Should().Be(MultibyteMessage);
    }

    [Theory]
    [InlineData(65_536)]
    [InlineData(300_000)]
    [InlineData(3_000_000)]
    public async Task ReceiveLoop_MessagesLargerThanTheBuffer_ArriveIntactAndDoNotLeakIntoTheNext(int length)
    {
        await using var fixture = await ReceiveFixture.StartAsync("large");
        fixture.Manager.StartReceiveLoop(fixture.Record);
        var large = "é" + new string('x', length - 3) + "z";

        await fixture.SendAsync(Encoding.UTF8.GetBytes(large), frameBytes: 50_001);
        await fixture.SendAsync("[1]"u8.ToArray());

        (await fixture.NextAsync() == large).Should().BeTrue("the whole message must be reassembled");
        (await fixture.NextAsync()).Should().Be("[1]");
    }

    [Fact]
    public async Task ReceiveLoop_LimitIsMeasuredInBytes_AndAnOversizedMessageIsDrained()
    {
        await using var fixture = await ReceiveFixture.StartAsync(
            "oversized", new WebSocketConnectionConfig { MaxMessageSizeBytes = 100 });
        fixture.Manager.StartReceiveLoop(fixture.Record);

        // 60 characters but 120 bytes: under the limit only if characters were counted.
        await fixture.SendAsync(Encoding.UTF8.GetBytes(new string('é', 60)), frameBytes: 7);
        await fixture.SendAsync(Encoding.UTF8.GetBytes(new string('é', 50)), frameBytes: 7);

        (await fixture.NextAsync()).Should().Be(new string('é', 50));
    }

    [Fact]
    public async Task ReceiveLoop_HandlerThrows_RecordsTheFailureAndKeepsReceiving()
    {
        await using var fixture = await ReceiveFixture.StartAsync("throws");
        fixture.Manager.StartReceiveLoop(message => message == "[1]"
            ? throw new FormatException("bad payload")
            : fixture.Record(message));

        await fixture.SendAsync("[1]"u8.ToArray());
        await fixture.SendAsync("[2]"u8.ToArray());

        (await fixture.NextAsync()).Should().Be("[2]");
        fixture.Manager.IsConnected.Should().BeTrue();
        fixture.Manager.GetDiagnosticsSnapshot().LastError.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task ReceiveLoop_BlankMessages_AreIgnored()
    {
        await using var fixture = await ReceiveFixture.StartAsync("blank");
        fixture.Manager.StartReceiveLoop(fixture.Record);

        await fixture.SendAsync([]);
        await fixture.SendAsync(" \r\n\t"u8.ToArray());
        await fixture.SendAsync("\u00a0\u2003"u8.ToArray());
        await fixture.SendAsync(" [1]"u8.ToArray());

        (await fixture.NextAsync()).Should().Be(" [1]");
    }

    [Fact]
    public async Task Utf8ReceiveLoop_InvalidBinaryBytes_AreReplacedAsDecodingAlwaysDid()
    {
        await using var fixture = await ReceiveFixture.StartAsync("binary");
        fixture.Manager.StartUtf8ReceiveLoop(utf8 =>
        {
            Utf8.IsValid(utf8.Span).Should().BeTrue();
            return fixture.Record(Encoding.UTF8.GetString(utf8.Span));
        });

        await fixture.SendAsync([(byte)'[', 0xff, (byte)']'], type: WebSocketMessageType.Binary);

        (await fixture.NextAsync()).Should().Be("[\ufffd]");
    }

    [Fact]
    public async Task ReceiveLoop_ObservesHandlingTimePerProvider_IncludingFailures()
    {
        const string provider = "handling-metric-test";
        await using var fixture = await ReceiveFixture.StartAsync(provider);
        fixture.Manager.StartReceiveLoop(message => message == "[1]"
            ? throw new FormatException("bad payload")
            : fixture.Record(message));

        await fixture.SendAsync("[1]"u8.ToArray());
        await fixture.SendAsync("[2]"u8.ToArray());
        await fixture.SendAsync("[3]"u8.ToArray());
        await fixture.NextAsync();
        await fixture.NextAsync();

        // The third observation races this read, but the first two are complete by now.
        using var stream = new MemoryStream();
        await Metrics.DefaultRegistry.CollectAndExportAsTextAsync(stream, fixture.Timeout);
        Encoding.UTF8.GetString(stream.ToArray()).Should().MatchRegex(
            $"mdc_websocket_message_handling_seconds_count\\{{provider=\"{provider}\"\\}} [23]");
    }

    private sealed class ReceiveFixture : IAsyncDisposable
    {
        private readonly WebApplication _server;
        private readonly TaskCompletionSource<WebSocket> _accepted;
        private readonly TaskCompletionSource _release;
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));
        private readonly Channel<string> _received = Channel.CreateUnbounded<string>();

        private ReceiveFixture(
            WebApplication server,
            TaskCompletionSource<WebSocket> accepted,
            TaskCompletionSource release,
            WebSocketConnectionManager manager)
        {
            _server = server;
            _accepted = accepted;
            _release = release;
            Manager = manager;
        }

        public WebSocketConnectionManager Manager { get; }

        public CancellationToken Timeout => _timeout.Token;

        public static async Task<ReceiveFixture> StartAsync(string provider, WebSocketConnectionConfig? config = null)
        {
            var accepted = new TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
            var server = builder.Build();
            server.UseWebSockets();
            server.Run(async context =>
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                accepted.TrySetResult(socket);
                await release.Task;
            });
            await server.StartAsync();

            var fixture = new ReceiveFixture(
                server, accepted, release, new WebSocketConnectionManager(provider, config));
            await fixture.Manager.ConnectAsync(
                new Uri(server.Urls.Single().Replace("http://", "ws://", StringComparison.Ordinal)),
                ct: fixture.Timeout);
            return fixture;
        }

        public Task Record(string message)
        {
            _received.Writer.TryWrite(message);
            return Task.CompletedTask;
        }

        public ValueTask<string> NextAsync() => _received.Reader.ReadAsync(Timeout);

        public async Task SendAsync(
            byte[] message,
            int frameBytes = int.MaxValue,
            WebSocketMessageType type = WebSocketMessageType.Text)
        {
            var socket = await _accepted.Task.WaitAsync(Timeout);
            var offset = 0;
            do
            {
                var count = Math.Min(frameBytes, message.Length - offset);
                await socket.SendAsync(
                    message.AsMemory(offset, count), type, offset + count == message.Length, Timeout);
                offset += count;
            }
            while (offset < message.Length);
        }

        public async ValueTask DisposeAsync()
        {
            await Manager.DisposeAsync();
            _release.TrySetResult();
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _server.StopAsync(shutdown.Token);
            await _server.DisposeAsync();
            _timeout.Dispose();
        }
    }
}
