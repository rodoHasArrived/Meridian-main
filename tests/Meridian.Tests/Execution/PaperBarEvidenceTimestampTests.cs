using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Operations;
using Meridian.Execution.Adapters;
using Meridian.Execution.PaperMatching;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// A daily bar recorded without captured evidence is labelled with <see cref="HistoricalBar.ToTimestampUtc"/>
/// (midnight UTC before its session). That label is provenance only: paper-matching freshness never
/// reads it, so it can neither make a daily-bar observation look fresh nor make it look stale.
/// </summary>
public sealed class PaperBarEvidenceTimestampTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 2, 20, 0, 0, TimeSpan.Zero);
    private static readonly HistoricalBar Daily = new("SPY", new DateOnly(2026, 3, 2), 95m, 97m, 94m, 96m, 1_000);

    private static PaperObservationFreshnessPolicy Policy() => new(TimeSpan.FromSeconds(5), () => Now);

    [Fact]
    public void BarWithoutCapturedEvidence_IsLabelledWithItsSessionDate()
    {
        var cache = new LiveMarketDataCache();
        cache.RecordBar("SPY", Daily);

        var observation = PaperMarketObservation.Capture(cache, "SPY");

        observation.MarketDataEvidence.Should().ContainSingle()
            .Which.ObservedAt.Should().Be(new DateTimeOffset(2026, 3, 2, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void BarWithCapturedEvidence_KeepsTheReceiptTime()
    {
        var cache = new LiveMarketDataCache();
        cache.RecordBar("SPY", Daily, [new MarketDataInputEvidence(ProviderId: "alpaca", EventReference: "bar:1", ObservedAt: Now)]);

        PaperMarketObservation.Capture(cache, "SPY").MarketDataEvidence.Should().ContainSingle()
            .Which.ObservedAt.Should().Be(Now);
    }

    [Fact]
    public void SessionDateLabel_TwentyHoursOld_DoesNotMakeABarOnlySymbolStale()
    {
        var cache = new LiveMarketDataCache();
        cache.RecordBar("SPY", Daily);

        var observation = Policy().Capture(cache, "SPY");

        observation.IsStale.Should().BeFalse();
        observation.BarClose.Should().Be(96m);
    }

    [Fact]
    public void FreshTicks_DecideFreshness_NotTheBarLabel()
    {
        var cache = new LiveMarketDataCache();
        cache.RecordBar("SPY", Daily);
        cache.RecordTrade("SPY", new Trade(Now.AddSeconds(-1), "SPY", 96.5m, Size: 100, Aggressor: AggressorSide.Buy, SequenceNumber: 2));

        var observation = Policy().Capture(cache, "SPY");

        observation.IsStale.Should().BeFalse();
        observation.LastTradePrice.Should().Be(96.5m);
        observation.BarClose.Should().Be(96m);
    }
}
