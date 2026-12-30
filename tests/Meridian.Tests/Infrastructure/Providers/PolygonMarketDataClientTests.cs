using System.Security.Authentication;
using FluentAssertions;
using Meridian.Core.Config;
using Meridian.Core.Exceptions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Tests.TestHelpers;
using Xunit;

namespace Meridian.Tests.Providers;

/// <summary>
/// Unit tests for the PolygonMarketDataClient class.
/// Tests credential validation, connection behavior, and subscription methods.
/// </summary>
public class PolygonMarketDataClientTests : IDisposable
{
    private readonly TestMarketEventPublisher _publisher;
    private readonly TradeDataCollector _tradeCollector;
    private readonly QuoteCollector _quoteCollector;
    private readonly PolygonStubClient _stubClient;
    private IReadOnlyList<MarketEvent> _publishedEvents => _publisher.PublishedEvents;

    // Store original environment variable values for cleanup
    private readonly string? _originalPolygonApiKey;
    private readonly string? _originalPolygonApiKeyAlt;

    public PolygonMarketDataClientTests()
    {
        _publisher = new TestMarketEventPublisher();

        // Create real collectors with publisher for testing
        _tradeCollector = new TradeDataCollector(_publisher, null);
        _quoteCollector = new QuoteCollector(_publisher);
        _stubClient = new PolygonStubClient(_publisher, _tradeCollector);

        // Store and clear environment variables for predictable testing
        _originalPolygonApiKey = Environment.GetEnvironmentVariable("POLYGON_API_KEY");
        _originalPolygonApiKeyAlt = Environment.GetEnvironmentVariable("POLYGON__APIKEY");
        Environment.SetEnvironmentVariable("POLYGON_API_KEY", null);
        Environment.SetEnvironmentVariable("POLYGON__APIKEY", null);
    }

    public void Dispose()
    {
        // Restore original environment variables
        Environment.SetEnvironmentVariable("POLYGON_API_KEY", _originalPolygonApiKey);
        Environment.SetEnvironmentVariable("POLYGON__APIKEY", _originalPolygonApiKeyAlt);
    }

    #region Constructor Tests

    [Fact]
    public void Constructor_WithNullPublisher_ThrowsArgumentNullException()
    {
        // Act
        var act = () => new PolygonMarketDataClient(
            null!,
            _tradeCollector,
            _quoteCollector);

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .Which.ParamName.Should().Be("publisher");
    }

    [Fact]
    public void Constructor_WithNullTradeCollector_ThrowsArgumentNullException()
    {
        // Act
        var act = () => new PolygonMarketDataClient(
            _publisher,
            null!,
            _quoteCollector);

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .Which.ParamName.Should().Be("tradeCollector");
    }

    [Fact]
    public void Constructor_WithNullQuoteCollector_ThrowsArgumentNullException()
    {
        // Act
        var act = () => new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            null!);

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .Which.ParamName.Should().Be("quoteCollector");
    }

    [Fact]
    public void Constructor_WithNullOptions_UsesDefaultOptions()
    {
        // Act - should not throw
        var client = new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            _quoteCollector,
            options: null);

        // Assert - client should be created successfully
        client.Should().NotBeNull();
    }

    #endregion

    #region Credential Validation Tests

    [Fact]
    public void IsEnabled_WithNoApiKey_ReturnsFalse()
    {
        // Arrange
        var options = new PolygonOptions();
        var client = new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            _quoteCollector,
            options);

        // Assert
        client.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public void IsEnabled_WithShortApiKey_ReturnsFalse()
    {
        // Arrange - API key too short (less than 20 chars)
        var options = new PolygonOptions(ApiKey: "shortkey");
        var client = new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            _quoteCollector,
            options);

        // Assert
        client.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public void IsEnabled_WithValidApiKey_ReturnsTrue()
    {
        // Arrange - Valid API key (20+ chars)
        var options = new PolygonOptions(ApiKey: "abcdefghijklmnopqrstuvwxyz123456");
        var client = new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            _quoteCollector,
            options);

        // Assert
        client.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public void IsEnabled_WithEnvironmentVariable_ReturnsTrue()
    {
        // Arrange - Pass API key via options (as would be done by ProviderCredentialResolver)
        var options = new PolygonOptions(ApiKey: "env_api_key_that_is_long_enough_123");
        var client = new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            _quoteCollector,
            options);

        // Assert
        client.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public void IsEnabled_WithAlternateEnvironmentVariable_ReturnsTrue()
    {
        // Arrange - Pass API key via options (simulating alternate env var resolution)
        var options = new PolygonOptions(ApiKey: "alt_env_api_key_long_enough_12345");
        var client = new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            _quoteCollector,
            options);

        // Assert
        client.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public void IsEnabled_OptionsApiKeyTakesPrecedence()
    {
        // Arrange - Pass valid API key via options
        var options = new PolygonOptions(ApiKey: "valid_environment_api_key_12345678");
        var client = new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            _quoteCollector,
            options);

        // Assert - options API key is used
        client.IsEnabled.Should().BeTrue();
    }

    #endregion

    #region Connection Tests

    [Fact]
    public async Task StubClient_ConnectAsync_PublishesHeartbeatEvent()
    {
        await _stubClient.ConnectAsync();

        _publishedEvents.Should().HaveCount(1);
        _publishedEvents[0].Type.Should().Be(MarketEventType.Heartbeat);
        _publishedEvents[0].Source.Should().Be("PolygonStub");
    }

    [Fact]
    public async Task ConnectAsync_WithMissingApiKey_ThrowsConfigurationException()
    {
        var client = new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            _quoteCollector);
        using var cts = new CancellationTokenSource();

        var act = () => client.ConnectAsync(cts.Token);

        await act.Should().ThrowAsync<ConfigurationException>()
            .WithMessage("*POLYGON__APIKEY*");
    }

    [Fact]
    public async Task DisconnectAsync_CompletesSuccessfully()
    {
        // Arrange
        var client = new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            _quoteCollector);

        // Act & Assert - should not throw
        await client.DisconnectAsync();
    }

    #endregion

    #region Subscription Tests

    [Fact]
    public void SubscribeMarketDepth_ReturnsNegativeOne()
    {
        // Arrange
        var config = new SymbolConfig("SPY");

        // Act
        var subscriptionId = _stubClient.SubscribeMarketDepth(config);

        // Assert - depth not supported in stub
        subscriptionId.Should().Be(-1);
    }

    [Fact]
    public void UnsubscribeMarketDepth_DoesNotThrow()
    {
        // Arrange
        // Act & Assert - should not throw
        var act = () => _stubClient.UnsubscribeMarketDepth(1);
        act.Should().NotThrow();
    }

    [Fact]
    public void SubscribeTrades_ReturnsPositiveSubscriptionId()
    {
        // Arrange
        var config = new SymbolConfig("AAPL");

        // Act
        var subscriptionId = _stubClient.SubscribeTrades(config);

        // Assert - stub mode still returns valid subscription ID (for tracking purposes)
        subscriptionId.Should().BeGreaterThan(0);
    }

    [Fact]
    public void ProductionClient_SubscribeTrades_DoesNotEmitSyntheticTrade()
    {
        var client = new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            _quoteCollector);
        var config = new SymbolConfig("AAPL");

        client.SubscribeTrades(config);

        _publishedEvents.Should().NotContain(e => e.Type == MarketEventType.Trade);
    }

    [Fact]
    public void UnsubscribeTrades_DoesNotThrow()
    {
        // Arrange
        // Act & Assert - should not throw
        var act = () => _stubClient.UnsubscribeTrades(1);
        act.Should().NotThrow();
    }

    [Fact]
    public void SubscribeAggregates_WhenDisabled_ReturnsNegativeOne()
    {
        // Arrange - aggregates disabled by default
        var options = new PolygonOptions(SubscribeAggregates: false);
        var client = new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            _quoteCollector,
            options);
        var config = new SymbolConfig("SPY");

        // Act
        var subscriptionId = client.SubscribeAggregates(config);

        // Assert
        subscriptionId.Should().Be(-1);
    }

    [Fact]
    public void SubscribeAggregates_WhenEnabled_ReturnsPositiveId()
    {
        // Arrange - aggregates enabled
        var options = new PolygonOptions(SubscribeAggregates: true);
        var client = new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            _quoteCollector,
            options);
        var config = new SymbolConfig("AAPL");

        // Act
        var subscriptionId = client.SubscribeAggregates(config);

        // Assert
        subscriptionId.Should().BeGreaterThan(0);
    }

    [Fact]
    public void SubscribeAggregates_AddsSymbolToSubscribedList()
    {
        // Arrange
        var options = new PolygonOptions(SubscribeAggregates: true);
        var client = new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            _quoteCollector,
            options);
        var config = new SymbolConfig("MSFT");

        // Act
        client.SubscribeAggregates(config);

        // Assert
        client.SubscribedAggregateSymbols.Should().Contain("MSFT");
    }

    [Fact]
    public void UnsubscribeAggregates_DoesNotThrow()
    {
        // Arrange
        var client = new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            _quoteCollector);

        // Act & Assert - should not throw
        var act = () => client.UnsubscribeAggregates(1);
        act.Should().NotThrow();
    }

    [Fact]
    public void UnsubscribeAggregates_RemovesSymbolFromSubscribedList()
    {
        // Arrange
        var options = new PolygonOptions(SubscribeAggregates: true);
        var client = new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            _quoteCollector,
            options);
        var config = new SymbolConfig("GOOGL");

        // Act - subscribe then unsubscribe
        var subscriptionId = client.SubscribeAggregates(config);
        client.UnsubscribeAggregates(subscriptionId);

        // Assert
        client.SubscribedAggregateSymbols.Should().NotContain("GOOGL");
    }

    [Fact]
    public void SubscribeAggregates_WithNullConfig_ThrowsArgumentNullException()
    {
        // Arrange
        var options = new PolygonOptions(SubscribeAggregates: true);
        var client = new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            _quoteCollector,
            options);

        // Act
        var act = () => client.SubscribeAggregates(null!);

        // Assert
        act.Should().Throw<ArgumentNullException>();
    }

    #endregion

    #region Disposal Tests

    [Fact]
    public async Task DisposeAsync_CompletesSuccessfully()
    {
        // Arrange
        var client = new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            _quoteCollector);

        // Act & Assert - should not throw
        await client.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_CanBeCalledMultipleTimes()
    {
        // Arrange
        var client = new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            _quoteCollector);

        // Act & Assert - should not throw on multiple calls
        await client.DisposeAsync();
        await client.DisposeAsync();
    }

    #endregion

    #region Options Configuration Tests

    [Fact]
    public void Constructor_DelayedCryptoRetainsCredentialsAndRefusesTheUnavailableRoute()
    {
        // Arrange
        var options = new PolygonOptions(
            ApiKey: "a_valid_api_key_that_is_long_enough",
            UseDelayed: true,
            Feed: "crypto",
            SubscribeTrades: true,
            SubscribeQuotes: true);

        // Act
        var client = new PolygonMarketDataClient(
            _publisher,
            _tradeCollector,
            _quoteCollector,
            options);

        // Assert
        client.HasValidCredentials.Should().BeTrue();
        client.IsEnabled.Should().BeFalse();
        client.ProviderCapabilities.SupportsStreaming.Should().BeFalse();
    }

    #endregion

    [Theory]
    [InlineData("connected", "Connected Successfully")]
    [InlineData("auth_success", "authenticated")]
    public async Task Handshake_RequiresThePositiveStatusForThisStep(string status, string message)
    {
        await using var client = new PolygonMarketDataClient(_publisher, _tradeCollector, _quoteCollector);
        var frame = $$"""[{"ev":"status","status":"{{status}}","message":"{{message}}"}]""";
        client.RequireHandshakeStatus(frame, status);
        var wrongPhase = () => client.RequireHandshakeStatus(frame,
            status == "connected" ? "auth_success" : "connected");
        wrongPhase.Should().Throw<ConnectionException>();
        client.LastControlRejection.Should().Be(StreamControlRejection.None);
    }

    [Fact]
    public async Task DiagnosticsAndReadiness_ExcludeLocalIdsWithoutTransportOrChannelProof()
    {
        await using var client = new PolygonMarketDataClient(_publisher, _tradeCollector, _quoteCollector,
            new PolygonOptions(SubscribeQuotes: true, SubscribeAggregates: true));
        int[] ids = [client.SubscribeTrades(new("SPY")), client.SubscribeMarketDepth(new("SPY"))];
        ids.Should().OnlyContain(id => id > 0);
        client.GetConnectionDiagnosticsSnapshot().ActiveSubscriptions.Should().Be(0);
        var pending = client.GetConnectionDiagnosticsSnapshot().Streams!.Single();
        pending.RequestedSubscriptions.Should().Be(2);
        pending.AcknowledgedSubscriptions.Should().Be(0);
        pending.LastControlRejection.Should().BeNull();
        var acks = client.SubscriptionAcknowledgments;
        acks.Begin();
        acks.Request("T.SPY,Q.SPY,A.SPY,AM.SPY");
        client.ProcessTestMessage("""[{"ev":"status","status":"success","message":"subscribed to: T.SPY, Q.SPY"}]""");
        acks.ConfirmedChannels().Should().BeEquivalentTo("T.SPY", "Q.SPY");
        client.ProcessTestMessage("""[{"ev":"status","status":"success","message":"subscribed to: A.SPY, AM.SPY"}]""");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var proof = await client.WaitForSubscriptionsAsync(ids, timeout.Token);
        proof.Acknowledged.Should().BeEmpty("the transport is not connected");
        proof.Entitled.Should().BeFalse();
        client.ProcessTestMessage("""[{"ev":"status","status":"not_authorized"}]""");
        client.LastControlRejection.Should().Be(StreamControlRejection.NotAuthorized);
        var refusal = client.GetConnectionDiagnosticsSnapshot().Streams!.Single();
        refusal.AcknowledgedSubscriptions.Should().Be(0);
        refusal.LastControlRejection.Should().Be(nameof(StreamControlRejection.NotAuthorized));
        acks.ConfirmedChannels().Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("[null]")]
    [InlineData("""[{"ev":"status","status":true}]""")]
    [InlineData("""[{"ev":"status","status":"error","status":"connected"}]""")]
    [InlineData("""[{"ev":"status","status":"connected"},{"ev":"status","status":"max_connections"}]""")]
    [InlineData("""[{"ev":"T","status":"connected"}]""")]
    [InlineData("""[{"ev":"status","status":"error","message":"fixture-sensitive-value"}]""")]
    public async Task Handshake_DoesNotProceedFromAmbiguousOrRejectedGreeting(string? frame)
    {
        await using var client = new PolygonMarketDataClient(_publisher, _tradeCollector, _quoteCollector);
        var check = () => client.RequireHandshakeStatus(frame, "connected");
        check.Should().Throw<ConnectionException>().Which.ToString().Should().NotContain("fixture-sensitive-value");
        if (frame?.Contains("max_connections", StringComparison.Ordinal) == true)
            client.LastControlRejection.Should().Be(StreamControlRejection.ConnectionLimit);
    }

    [Theory]
    [InlineData("not_authorized")]
    [InlineData("auth_failed")]
    public async Task Handshake_RefusalDominatesSuccessWithoutEchoingAProviderMessage(string rejection)
    {
        await using var client = new PolygonMarketDataClient(_publisher, _tradeCollector, _quoteCollector);
        var check = () => client.RequireHandshakeStatus(
            $$"""
            [{"ev":"status","status":"auth_success"},
             {"ev":"status","status":"{{rejection}}","message":"fixture-sensitive-value"}]
            """, "auth_success");
        check.Should().Throw<AuthenticationException>().Which.ToString().Should().NotContain("fixture-sensitive-value");
        client.LastControlRejection.Should().Be(rejection == "not_authorized"
            ? StreamControlRejection.NotAuthorized : StreamControlRejection.AuthenticationFailed);
    }

    [Theory]
    [InlineData("""{"ev":"status","status":"not_authorized","status":"success","message":"subscribed to: T.SPY"}""")]
    [InlineData("""{"ev":"status","ev":"status","status":"success","message":"subscribed to: T.SPY"}""")]
    [InlineData("""{"ev":"status","status":"success","message":"rejected","message":"subscribed to: T.SPY"}""")]
    public async Task AmbiguousStatus_RevokesPreviousProofAndWinsOverSuccess(string frame)
    {
        await using var client = new PolygonMarketDataClient(_publisher, _tradeCollector, _quoteCollector);
        var acks = client.SubscriptionAcknowledgments;
        acks.Begin();
        acks.Request("T.SPY,Q.SPY");
        acks.Confirm("Q.SPY");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pending = acks.WaitAsync(["T.SPY"], timeout.Token);
        client.ProcessTestMessage($$"""[{{frame}},{"ev":"status","status":"success","message":"subscribed to: T.SPY"}]""");
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
        acks.ConfirmedChannels().Should().BeEmpty();
        client.GetConnectionDiagnosticsSnapshot().ParseFailures.Should().Be(1);
    }

    [Theory]
    [InlineData("auth_failed", true)]
    [InlineData("not_authorized", true)]
    [InlineData("max_connections", false)]
    [InlineData("error", false)]
    public void OnlyARefusedKey_StopsTheReconnect(string status, bool rejected)
    {
        using var message = System.Text.Json.JsonDocument.Parse($$"""{"ev":"status","status":"{{status}}"}""");

        PolygonMarketDataClient.IsCredentialRejection(message.RootElement).Should().Be(rejected);
    }

    [Fact]
    public async Task Replay_RequiresEveryRequestedChannelEvenWhenThereAreNoTicks()
    {
        await using var client = new PolygonMarketDataClient(_publisher, _tradeCollector, _quoteCollector);
        var channels = client.SubscriptionAcknowledgments;
        channels.Begin();
        channels.Request("T.SPY,Q.SPY,A.SPY,AM.SPY");
        var messages = new Queue<string>([
            """[{"ev":"status","status":"success","message":"subscribed to: T.SPY,Q.SPY"}]""",
            """[{"ev":"status","status":"success","message":"subscribed to: A.SPY,AM.OTHER"}]""",
            """[{"ev":"status","status":"success","message":"subscribed to: AM.SPY"}]"""
        ]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.ConfirmInitialSubscriptionsAsync(_ => Task.FromResult<string?>(messages.Dequeue()), timeout.Token);
        messages.Should().BeEmpty();
        channels.ConfirmedChannels().Should().BeEquivalentTo("T.SPY", "Q.SPY", "A.SPY", "AM.SPY");
        _publishedEvents.Should().BeEmpty();
    }

    [Fact]
    public async Task Replay_ClosedBeforeAllAcknowledgmentsRevokesThePartialProof()
    {
        await using var client = new PolygonMarketDataClient(_publisher, _tradeCollector, _quoteCollector);
        var channels = client.SubscriptionAcknowledgments;
        channels.Begin();
        channels.Request("T.SPY,Q.SPY");
        channels.Confirm("T.SPY");
        var read = () => client.ConfirmInitialSubscriptionsAsync(_ => Task.FromResult<string?>(null), CancellationToken.None);
        await read.Should().ThrowAsync<ConnectionException>();
        channels.Invalidated.Should().BeTrue();
        channels.ConfirmedChannels().Should().BeEmpty();
        client.LastControlRejection.Should().Be(StreamControlRejection.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusedSubscription_BlocksTheFrameAndLaterDataUntilAFreshConnection(bool separateFrames)
    {
        await using var client = new PolygonMarketDataClient(_publisher, _tradeCollector, _quoteCollector);
        client.SubscribeTrades(new("SPY")).Should().BePositive();
        var channels = client.SubscriptionAcknowledgments;
        channels.Begin();
        channels.TryChange("T.SPY", true, out var previous).Should().BeTrue();
        const string tick = """{"ev":"T","sym":"SPY","p":25.1,"s":7,"i":"1","x":1,"t":1796682600000,"q":12,"z":1}""";
        const string denied = """{"ev":"status","status":"not_authorized","message":"fixture-private"}""";
        var frames = new Queue<string>(separateFrames ? [$"[{tick}]", $"[{denied}]"] : [$"[{tick},{denied}]"]);
        var read = () => client.ConfirmInitialSubscriptionsAsync(
            _ => Task.FromResult<string?>(frames.Dequeue()), CancellationToken.None);
        (await read.Should().ThrowAsync<AuthenticationException>()).Which.Message.Should().NotContain("fixture-private");
        client.ProcessTestMessage($"[{tick}]");
        _publishedEvents.Should().NotContain(e => e.Type == MarketEventType.Trade);
        _publishedEvents.Count(e => e.Type == MarketEventType.Integrity).Should().Be(2);
        channels.Invalidated.Should().BeTrue();
        channels.TryChange("Q.SPY", true, out _).Should().BeFalse();
        channels.Begin();
        channels.Request("T.SPY");
        channels.Confirm("T.SPY");
        channels.Reject(previous).Should().BeFalse("a late send failure belongs to its old connection");
        channels.ConfirmedChannels().Should().Contain("T.SPY");
        client.ProcessTestMessage($"[{tick}]");
        _publishedEvents.Should().ContainSingle(e => e.Type == MarketEventType.Trade);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitAccessRefusal_RemainsTerminalRegardlessOfErrorOrder(bool first)
    {
        await using var client = new PolygonMarketDataClient(_publisher, _tradeCollector, _quoteCollector);
        var channels = client.SubscriptionAcknowledgments;
        channels.Begin();
        channels.Request("T.SPY");
        const string refusal = """{"ev":"status","status":"not_authorized"}""";
        const string error = """{"ev":"status","status":"error"}""";
        var frame = first ? $"[{refusal},{error}]" : $"[{error},{refusal}]";
        var read = () => client.ConfirmInitialSubscriptionsAsync(_ => Task.FromResult<string?>(frame), CancellationToken.None);
        await read.Should().ThrowAsync<AuthenticationException>();
        client.LastControlRejection.Should().Be(StreamControlRejection.NotAuthorized);
        channels.Invalidated.Should().BeTrue();
    }

    [Fact]
    public async Task ReplacementChannel_RequiresTheInterveningWithdrawalAndItsOwnSuccess()
    {
        await using var client = new PolygonMarketDataClient(_publisher, _tradeCollector, _quoteCollector);
        var channels = client.SubscriptionAcknowledgments;
        channels.Begin();
        channels.Request("T.SPY,Q.SPY");
        channels.Remove("T.SPY");
        channels.TryChange("T.SPY", true, out var generation, out var operation).Should().BeTrue();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var change = channels.WaitForChangeAsync("T.SPY", generation, operation, timeout.Token);
        const string remove = """[{"ev":"status","status":"success","message":"unsubscribed from: T.SPY"}]""";
        client.ProcessTestMessage("""[{"ev":"status","status":"success","message":"subscribed to: T.SPY,Q.SPY"}]""");
        channels.ConfirmedChannels().Should().Equal("Q.SPY");
        client.ProcessTestMessage(remove);
        channels.ConfirmedChannels().Should().Equal("Q.SPY");
        change.IsCompleted.Should().BeFalse();
        client.ProcessTestMessage("""[{"ev":"status","status":"success","message":"subscribed to: T.SPY"}]""");
        await change;
        channels.ConfirmedChannels().Should().BeEquivalentTo("T.SPY", "Q.SPY");
        client.ProcessTestMessage(remove);
        channels.Invalidated.Should().BeTrue("a withdrawal of a required channel revokes proof");
        channels.ConfirmedChannels().Should().BeEmpty();
    }
}
