using FluentAssertions;
using Meridian.Core.Config;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Xunit;
using static Meridian.Tests.Execution.ProviderDispute.ProviderDiscrepancyRetentionTests;

namespace Meridian.Tests.Execution.ProviderDispute;

/// <summary>
/// Semantics of "is symbol S in disagreement beyond tolerance as of T": window, tolerance per asset
/// class resolved at query time, price fields only, and no look-ahead.
/// </summary>
public sealed class ProviderDisagreementMonitorTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-01T15:30:00Z");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", "provider-disagreement", Guid.NewGuid().ToString("N"));
    private JsonlProviderDiscrepancyStore _store = null!;

    private static readonly CrossProviderTolerancePolicy Policy = new(
        AssetClassOverrides: new Dictionary<string, CrossProviderToleranceOverride>
        {
            ["Crypto"] = new(PriceTolerancePercent: 2.0, QuoteTolerancePercent: 2.0)
        });

    public Task InitializeAsync()
    {
        _store = new JsonlProviderDiscrepancyStore(_root, new() { Enabled = false, DisputeWindowSeconds = 60 }, new FixedClock(Now));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private ProviderDisagreementMonitor Monitor(CrossProviderTolerancePolicy? policy = null) =>
        new(_store, symbol => CrossProviderToleranceResolver.Resolve(symbol, policy ?? Policy,
            candidate => candidate.StartsWith("BTC", StringComparison.OrdinalIgnoreCase) ? "Crypto" : "Equity"));

    [Fact]
    public void RecentPriceDisagreementBeyondTolerance_IsReportedWithMagnitudeInBasisPoints()
    {
        _store.Record(Record(Now.AddSeconds(-10), 1.25m));

        var evidence = Monitor().GetDisagreement("spy", Now);

        evidence.Should().NotBeNull();
        evidence!.Symbol.Should().Be("SPY");
        evidence.Field.Should().Be("Price");
        evidence.Provider1.Should().Be("alpaca");
        evidence.Provider2.Should().Be("polygon");
        evidence.MagnitudeBasisPoints.Should().Be(125m);
        evidence.TolerancePercent.Should().Be(CrossProviderTolerancePolicy.DefaultPriceTolerancePercent);
        evidence.AssetClass.Should().Be("Equity");
        evidence.ObservedAt.Should().Be(Now.AddSeconds(-10));
        evidence.AsOf.Should().Be(Now);
        evidence.WindowSeconds.Should().Be(60);
        evidence.DisagreementCount.Should().Be(1);
    }

    [Fact]
    public void ToleranceIsResolvedPerAssetClass_SoTheSameGapDisputesEquityButNotCrypto()
    {
        _store.Record(Record(Now.AddSeconds(-5), 1.5m));
        _store.Record(Record(Now.AddSeconds(-5), 1.5m, symbol: "BTCUSD"));
        _store.Record(Record(Now.AddSeconds(-4), 2.5m, symbol: "ETHUSD"));

        var monitor = Monitor();

        monitor.GetDisagreement("SPY", Now).Should().NotBeNull("1.5% exceeds the 0.5% equity price tolerance");
        monitor.GetDisagreement("BTCUSD", Now).Should().BeNull("1.5% is inside the 2% crypto override");
        monitor.GetDisagreement("ETHUSD", Now)!.AssetClass.Should().Be("Equity",
            "the asset class comes from the resolver, not the symbol shape");
    }

    [Fact]
    public void LoosenedPolicyAtQueryTime_NarrowsTheAnswer()
    {
        _store.Record(Record(Now.AddSeconds(-5), 0.8m));

        Monitor().GetDisagreement("SPY", Now).Should().NotBeNull();
        Monitor(new CrossProviderTolerancePolicy(PriceTolerancePercent: 1.0)).GetDisagreement("SPY", Now).Should().BeNull();
    }

    [Fact]
    public void DisagreementOutsideTheWindow_OrAfterTheInstant_IsNotCurrent()
    {
        _store.Record(Record(Now.AddSeconds(-61), 3m));
        _store.Record(Record(Now.AddSeconds(1), 3m));

        var monitor = Monitor();

        monitor.GetDisagreement("SPY", Now).Should().BeNull("one is older than the window and the other is look-ahead");
        monitor.GetDisagreement("SPY", Now.AddSeconds(2))!.ObservedAt.Should().Be(Now.AddSeconds(1));
    }

    [Fact]
    public void VolumeAndInformationalDifferences_NeverPutASymbolInDispute()
    {
        _store.Record(Record(Now.AddSeconds(-5), 40m, field: "Volume"));
        _store.Record(Record(Now.AddSeconds(-5), 3m, informational: true));

        Monitor().GetDisagreement("SPY", Now).Should().BeNull();
    }

    [Fact]
    public void QuoteFieldsUseTheQuoteTolerance_AndTheLargestQualifyingGapIsSelected()
    {
        var policy = new CrossProviderTolerancePolicy(PriceTolerancePercent: 0.5, QuoteTolerancePercent: 1.0);
        _store.Record(Record(Now.AddSeconds(-30), 0.9m, field: "BidPrice"));
        _store.Record(Record(Now.AddSeconds(-20), 1.4m, field: "AskPrice"));
        _store.Record(Record(Now.AddSeconds(-10), 1.1m, field: "BidPrice"));

        var evidence = Monitor(policy).GetDisagreement("SPY", Now);

        evidence!.Field.Should().Be("AskPrice");
        evidence.MagnitudeBasisPoints.Should().Be(140m);
        evidence.TolerancePercent.Should().Be(1.0);
        evidence.DisagreementCount.Should().Be(2, "the 0.9% bid gap is inside the 1% quote tolerance");
    }

    [Fact]
    public void UnknownSymbolOrFailingResolver_YieldsNoEvidenceWithoutThrowing()
    {
        _store.Record(Record(Now.AddSeconds(-5), 3m));
        var failing = new ProviderDisagreementMonitor(_store, _ => throw new InvalidOperationException("registry down"));

        Monitor().GetDisagreement("QQQ", Now).Should().BeNull();
        Monitor().GetDisagreement("  ", Now).Should().BeNull();
        failing.Invoking(monitor => monitor.GetDisagreement("SPY", Now)).Should().NotThrow()
            .Which.Should().BeNull();
    }
}
