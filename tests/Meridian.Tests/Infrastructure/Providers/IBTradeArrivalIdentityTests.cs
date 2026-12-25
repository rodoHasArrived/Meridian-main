using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Meridian.Tests.TestHelpers;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>IB gives a trade tick no ID or sequence. Genuine prints must stay apart and replays must not.</summary>
public sealed class IBTradeArrivalIdentityTests
{
    private const long At = 1_767_623_400;
    private const int RtVolumeField = 48;

    [Fact]
    public async Task IdenticalPrintsInOneSecond_AreAllKept_AndAReplayIsStillADuplicate()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ib_arrivals_{Guid.NewGuid():N}");
        try
        {
            await using var ledger = new PersistentDedupLedger(directory);
            await ledger.InitializeAsync();
            var (router, publisher) = Create();
            for (var i = 0; i < 3; i++)
                router.OnTickByTickAllLast(11, 1, At, 190.5, 100m, "NASDAQ", string.Empty);
            // A restarted host counts from 1 again, in a new session.
            var (restarted, later) = Create();
            restarted.OnTickByTickAllLast(11, 1, At, 190.5, 100m, "NASDAQ", string.Empty);

            var prints = publisher.PublishedEvents.Concat(later.PublishedEvents)
                .Where(evt => evt.Type == MarketEventType.Trade).ToArray();
            prints.Should().HaveCount(4);
            foreach (var print in prints)
                (await ledger.IsDuplicateAsync(print, CancellationToken.None)).Should().BeFalse("each print is a separate trade");
            foreach (var print in prints)
                (await ledger.IsDuplicateAsync(RoundTrip(print), CancellationToken.None)).Should().BeTrue("a WAL replay keeps the arrival");

            // Order flow is calculated per print, so it must not collapse either.
            var flows = publisher.PublishedEvents.Where(evt => evt.Type == MarketEventType.OrderFlow).ToArray();
            flows.Should().HaveCount(3);
            foreach (var flow in flows)
                (await ledger.IsDuplicateAsync(flow, CancellationToken.None)).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void RtVolume_ResendIsTheSameTrade_ButALaterIdenticalPrintIsNot()
    {
        using var ledger = new TemporaryLedger();
        var (router, publisher) = Create();
        router.OnTickString(12, RtVolumeField, "100.55;100;1767623400000;50000;100.45;true");
        router.OnTickString(12, RtVolumeField, "100.55;100;1767623400000;50000;100.45;true");
        router.OnTickString(12, RtVolumeField, "100.55;100;1767623400000;50100;100.45;true");

        var keys = publisher.PublishedEvents.Where(evt => evt.Type == MarketEventType.Trade)
            .Select(ledger.Instance.ComputeKeyForBenchmark).ToArray();
        keys[1].Should().Be(keys[0], "the day's total has not moved, so this is the same print again");
        keys[2].Should().NotBe(keys[0]);
    }

    private sealed class TemporaryLedger : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"ib_rtv_{Guid.NewGuid():N}");

        public TemporaryLedger() => Instance = new PersistentDedupLedger(_directory);

        public PersistentDedupLedger Instance { get; }

        public void Dispose()
        {
            Instance.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (Directory.Exists(_directory))
                Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void TradesWithoutAnArrival_KeepTheirStoredFormAndIdentity()
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(At);
        var trade = new Trade(at, "AAPL", 190.5m, 100, AggressorSide.Buy, 7, "X", "XNAS") { ExactSize = 100.5m };

        JsonSerializer.Serialize(MarketEvent.Trade(at, "AAPL", trade, "X"), MarketDataJsonContext.HighPerformanceOptions)
            .Should().NotContainEquivalentOf("arrivalId");
        trade.NativeIdentity().Should().Be(Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8(
            string.Create(CultureInfo.InvariantCulture, $"v3|||:||||XNAS|{at.UtcTicks}|7|190.5|100|100.5")),
            "keys already in a dedup ledger must still match");
    }

    private static MarketEvent RoundTrip(MarketEvent evt)
        => JsonSerializer.Deserialize<MarketEvent>(
            JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions), MarketDataJsonContext.HighPerformanceOptions)!;

    private static (IBCallbackRouter Router, TestMarketEventPublisher Publisher) Create()
    {
        var publisher = new TestMarketEventPublisher();
        var router = new IBCallbackRouter(
            new MarketDepthCollector(publisher, requireExplicitSubscription: false), new TradeDataCollector(publisher, null));
        router.RegisterTradeTicker(11, "AAPL");
        router.RegisterQuoteTicker(12, "AAPL");
        return (router, publisher);
    }
}
