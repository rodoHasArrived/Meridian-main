using FluentAssertions;
using Meridian.Contracts.DataQuality;
using Meridian.Contracts.Domain.Enums;
using Meridian.Core.Config;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Xunit;

namespace Meridian.Tests.Execution.ProviderDispute;

/// <summary>
/// Semantics of "is symbol S in disagreement beyond tolerance as of T", answered from the in-memory
/// window of the one saved history of provider differences: window on the receipt clock, tolerance per
/// asset class resolved at query time, price fields only, and no look-ahead.
/// </summary>
public sealed class ProviderDisagreementMonitorTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-01T15:30:00Z");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", "provider-disagreement", Guid.NewGuid().ToString("N"));
    private readonly ManualClock _clock = new(Now);
    private ProviderDiscrepancyHistory _history = null!;

    private static readonly CrossProviderTolerancePolicy Policy = new(
        AssetClassOverrides: new Dictionary<string, CrossProviderToleranceOverride>
        {
            ["Crypto"] = new(PriceTolerancePercent: 2.0, QuoteTolerancePercent: 2.0)
        });

    public Task InitializeAsync()
    {
        _history = new ProviderDiscrepancyHistory(_root, 30, TimeSpan.FromDays(1), _clock);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _history.DisposeAsync();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    /// <summary>A difference received at <paramref name="receivedAt"/>; the clock then returns to <see cref="Now"/>.</summary>
    private void Receive(DateTimeOffset receivedAt, DateTimeOffset observedAt, decimal percent, string symbol = "SPY",
        string field = "Price", bool informational = false)
    {
        _clock.UtcNow = receivedAt;
        _history.Record(Difference(observedAt, percent, symbol, field, informational));
        _clock.UtcNow = Now;
    }

    private void Receive(DateTimeOffset at, decimal percent, string symbol = "SPY", string field = "Price", bool informational = false)
        => Receive(at, at, percent, symbol, field, informational);

    internal static ProviderDiscrepancy Difference(DateTimeOffset observedAt, decimal percent, string symbol = "SPY",
        string field = "Price", bool informational = false) =>
        new(observedAt, field + "Difference", "polygon", "alpaca", field, "100", "101", (double)percent, DiscrepancySeverity.Medium)
        {
            Symbol = symbol,
            RelativeDifferencePercent = percent,
            IsInformational = informational
        };

    private ProviderDisagreementMonitor Monitor(CrossProviderTolerancePolicy? policy = null) =>
        new(_history, symbol => CrossProviderToleranceResolver.Resolve(symbol, policy ?? Policy,
            candidate => candidate.StartsWith("BTC", StringComparison.OrdinalIgnoreCase) ? "Crypto" : "Equity"));

    [Fact]
    public void RecentPriceDisagreementBeyondTolerance_IsReportedWithMagnitudeInBasisPoints()
    {
        Receive(Now.AddSeconds(-10), 1.25m);

        var evidence = Monitor().GetDisagreement("spy", Now);

        evidence.Should().NotBeNull();
        evidence!.Symbol.Should().Be("SPY");
        evidence.Field.Should().Be("Price");
        (evidence.Provider1, evidence.Provider2).Should().Be(("alpaca", "polygon"), "the history orders the pair");
        evidence.MagnitudeBasisPoints.Should().Be(125m);
        evidence.TolerancePercent.Should().Be(CrossProviderTolerancePolicy.DefaultPriceTolerancePercent);
        evidence.AssetClass.Should().Be("Equity");
        evidence.ObservedAt.Should().Be(Now.AddSeconds(-10));
        evidence.AsOf.Should().Be(Now);
        evidence.WindowSeconds.Should().Be(60);
        evidence.DisagreementCount.Should().Be(1);
        evidence.RecordedAt.Should().Be(Now.AddSeconds(-10));
    }

    [Fact]
    public void TheWindowUsesReceiptTime_SoASkewedProviderClockCannotHideOrInventADispute()
    {
        // Both feeds stamp events ten minutes slow; the host received the disagreement five seconds ago.
        Receive(Now.AddSeconds(-5), Now.AddMinutes(-10), 2m);
        // A feed stamping events in the future is still current only once received.
        Receive(Now.AddSeconds(-120), Now.AddSeconds(30), 3m, symbol: "QQQ");

        var monitor = Monitor();

        var evidence = monitor.GetDisagreement("SPY", Now);
        evidence.Should().NotBeNull("it was received inside the window even though its event time is older");
        evidence!.ObservedAt.Should().Be(Now.AddMinutes(-10), "the provider's event time is kept as evidence");
        evidence.RecordedAt.Should().Be(Now.AddSeconds(-5));
        monitor.GetDisagreement("QQQ", Now).Should().BeNull("it was received two minutes ago, outside the window");
    }

    [Fact]
    public void CurrentDisagreement_IsAnsweredAsOfTheHistoryClock()
    {
        Receive(Now.AddSeconds(-30), 2m);

        Monitor().GetCurrentDisagreement("SPY")!.AsOf.Should().Be(Now);
        _clock.UtcNow = Now.AddSeconds(31);
        Monitor().GetCurrentDisagreement("SPY").Should().BeNull("the clock has moved past the 60s window");
    }

    [Fact]
    public void ToleranceIsResolvedPerAssetClass_SoTheSameGapDisputesEquityButNotCrypto()
    {
        Receive(Now.AddSeconds(-5), 1.5m);
        Receive(Now.AddSeconds(-5), 1.5m, symbol: "BTCUSD");
        Receive(Now.AddSeconds(-4), 2.5m, symbol: "ETHUSD");

        var monitor = Monitor();

        monitor.GetDisagreement("SPY", Now).Should().NotBeNull("1.5% exceeds the 0.5% equity price tolerance");
        monitor.GetDisagreement("BTCUSD", Now).Should().BeNull("1.5% is inside the 2% crypto override");
        monitor.GetDisagreement("ETHUSD", Now)!.AssetClass.Should().Be("Equity",
            "the asset class comes from the resolver, not the symbol shape");
    }

    [Fact]
    public void LoosenedPolicyAtQueryTime_NarrowsTheAnswer()
    {
        Receive(Now.AddSeconds(-5), 0.8m);

        Monitor().GetDisagreement("SPY", Now).Should().NotBeNull();
        Monitor(new CrossProviderTolerancePolicy(PriceTolerancePercent: 1.0)).GetDisagreement("SPY", Now).Should().BeNull();
    }

    [Fact]
    public void DisagreementOutsideTheWindow_OrAfterTheInstant_IsNotCurrent()
    {
        Receive(Now.AddSeconds(-61), 3m);
        Receive(Now.AddSeconds(1), 3m);

        var monitor = Monitor();

        monitor.GetDisagreement("SPY", Now).Should().BeNull("one is older than the window and the other is look-ahead");
        monitor.GetDisagreement("SPY", Now.AddSeconds(2))!.ObservedAt.Should().Be(Now.AddSeconds(1));
    }

    [Fact]
    public void VolumeAndInformationalDifferences_NeverPutASymbolInDispute()
    {
        Receive(Now.AddSeconds(-5), 40m, field: "Volume");
        Receive(Now.AddSeconds(-5), 3m, informational: true);

        Monitor().GetDisagreement("SPY", Now).Should().BeNull();
    }

    [Fact]
    public void QuoteFieldsUseTheQuoteTolerance_AndTheLargestQualifyingGapIsSelected()
    {
        var policy = new CrossProviderTolerancePolicy(PriceTolerancePercent: 0.5, QuoteTolerancePercent: 1.0);
        Receive(Now.AddSeconds(-30), 0.9m, field: "BidPrice");
        Receive(Now.AddSeconds(-20), 1.4m, field: "AskPrice");
        Receive(Now.AddSeconds(-10), 1.1m, field: "BidPrice");

        var evidence = Monitor(policy).GetDisagreement("SPY", Now);

        evidence!.Field.Should().Be("AskPrice");
        evidence.MagnitudeBasisPoints.Should().Be(140m);
        evidence.TolerancePercent.Should().Be(1.0);
        evidence.DisagreementCount.Should().Be(2, "the 0.9% bid gap is inside the 1% quote tolerance");
    }

    [Fact]
    public void UnknownSymbolOrFailingResolver_YieldsNoEvidenceWithoutThrowing()
    {
        Receive(Now.AddSeconds(-5), 3m);
        var failing = new ProviderDisagreementMonitor(_history, _ => throw new InvalidOperationException("registry down"));

        Monitor().GetDisagreement("QQQ", Now).Should().BeNull();
        Monitor().GetDisagreement("  ", Now).Should().BeNull();
        failing.Invoking(monitor => monitor.GetDisagreement("SPY", Now)).Should().NotThrow()
            .Which.Should().BeNull();
    }

    [Fact]
    public void LookUpCurrentDisagreement_TellsAFailedLookupApartFromNoDispute()
    {
        Receive(Now.AddSeconds(-5), 3m);
        var failing = new ProviderDisagreementMonitor(_history, _ => throw new InvalidOperationException("registry down"));

        var disputed = Monitor().LookUpCurrentDisagreement("spy");
        disputed.Succeeded.Should().BeTrue();
        disputed.Evidence!.MagnitudeBasisPoints.Should().Be(300m);
        Monitor().LookUpCurrentDisagreement("QQQ").Should().Be(ProviderDisagreementLookup.Answered(null),
            "nothing held is an answer");
        failing.LookUpCurrentDisagreement("SPY").Should().Be(ProviderDisagreementLookup.Failed,
            "the null GetDisagreement returns for a failing resolver is not an answer");
        Monitor().LookUpCurrentDisagreement(" ").Succeeded.Should().BeFalse();
    }

    [Fact]
    public void WithoutASavedHistory_EveryLookupFails_SoOrdersAreNotMonitoredRatherThanCalm()
    {
        var monitor = new ProviderDisagreementMonitor(null, symbol => CrossProviderToleranceResolver.Resolve(symbol, Policy, _ => null));

        monitor.LookUpCurrentDisagreement("SPY").Should().Be(ProviderDisagreementLookup.Failed);
        monitor.GetCurrentDisagreement("SPY").Should().BeNull();
        monitor.GetDisagreement("SPY", Now).Should().BeNull();
    }

    [Fact]
    public async Task TheWindowIsTheSavedHistorysMemory_AndWritingTheIntervalDoesNotEmptyIt()
    {
        Receive(Now.AddSeconds(-5), 3m);
        await _history.FlushAsync();

        Monitor().GetDisagreement("SPY", Now).Should().NotBeNull("a flush writes the saved rows but keeps the recent window");
        var saved = await _history.ReadAsync("SPY", DateOnly.FromDateTime(Now.UtcDateTime), "Trade");
        saved.RowCount.Should().Be(1, "the order path and the saved-differences view read the same history");

        _clock.UtcNow = Now.AddMinutes(2);
        await _history.FlushAsync();
        _history.GetRecent("SPY", Now.AddMinutes(-10), Now.AddMinutes(10)).Should().BeEmpty("a quiet symbol's old differences are forgotten");
    }

    [Fact]
    public void TheWindowKeepsABoundedNumberOfDifferencesPerSymbol()
    {
        for (var i = 0; i < ProviderDiscrepancyHistory.MaxRecentPerSymbol + 10; i++)
            Receive(Now.AddSeconds(-5), 3m);

        _history.GetRecent("SPY", Now.AddMinutes(-1), Now).Should().HaveCount(ProviderDiscrepancyHistory.MaxRecentPerSymbol);
    }

    internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
