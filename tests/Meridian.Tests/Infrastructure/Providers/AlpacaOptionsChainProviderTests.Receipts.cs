using FluentAssertions;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaOptionsChainProviderTests
{
    [Fact]
    public async Task GetChainSnapshotAsync_SeparateAcquisitionMoments_RetainsEachReceiptWithoutChangingSourceTime()
    {
        using var timeout = Deadline();
        var clock = new MutableClock();
        var metadataReceipt = ReceiptTime.AddSeconds(1);
        var quoteReceipt = ReceiptTime.AddSeconds(3);
        var underlyingReceipt = ReceiptTime.AddSeconds(4);
        using var handler = new Handler((request, _) =>
        {
            clock.UtcNow = request.RequestUri!.AbsolutePath switch
            {
                ContractPath => metadataReceipt,
                AssetPath => ReceiptTime.AddSeconds(2),
                SnapshotPath => quoteReceipt,
                UnderlyingPath => underlyingReceipt,
                _ => throw new InvalidOperationException("Unexpected acquisition stage.")
            };
            return DefaultResponse(request);
        });
        using var http = new HttpClient(handler);

        var chain = await Create(http, timeProvider: clock).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        var observation = chain!.Calls.Single().Observation!;
        observation.ContractReceiptTimestamp.Should().Be(metadataReceipt);
        observation.ReceiptTimestamp.Should().Be(quoteReceipt);
        observation.Quote.ReceiptTimestamp.Should().Be(quoteReceipt);
        observation.Trade!.ReceiptTimestamp.Should().Be(quoteReceipt);
        observation.Underlying.ReceiptTimestamp.Should().Be(underlyingReceipt);
        chain.Observation!.ReceiptTimestamp.Should().Be(underlyingReceipt);
        chain.Observation.Underlying!.ReceiptTimestamp.Should().Be(underlyingReceipt);
        observation.Quote.SourceTimestamp.Should().Be(SourceTime(QuoteNanoseconds));
        observation.Trade.SourceTimestamp.Should().Be(SourceTime(TradeNanoseconds));
        observation.Underlying.SourceTimestamp.Should().Be(SourceTime(UnderlyingNanoseconds));
        observation.OpenInterestSourceDate.Should().Be(new DateOnly(2026, 12, 9));
    }

    [Fact]
    public async Task GetChainSnapshotAsync_OpenInterestFromDifferentDates_CannotFormOneAsOfRatio()
    {
        using var timeout = Deadline();
        var put = Contract(right: "P");
        put["open_interest_date"] = "2026-12-08";
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath switch
        {
            ContractPath => Json(Contracts([Contract(), put])),
            SnapshotPath => Json(Snapshots([(Ticker(), Snapshot()), (Ticker(right: "P"), Snapshot())])),
            _ => DefaultResponse(request)
        });
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        chain!.Calls.Single().OpenInterest.Should().Be(237);
        chain.Puts.Single().OpenInterest.Should().Be(237);
        chain.PutCallOpenInterestRatio.Should().BeNull("equal amounts from different source dates do not establish a same-date ratio of one");
        chain.Calls.Single().Observation!.OpenInterestSourceDate.Should().Be(new DateOnly(2026, 12, 9));
        chain.Puts.Single().Observation!.OpenInterestSourceDate.Should().Be(new DateOnly(2026, 12, 8));
    }

    private sealed class MutableClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = ReceiptTime;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
