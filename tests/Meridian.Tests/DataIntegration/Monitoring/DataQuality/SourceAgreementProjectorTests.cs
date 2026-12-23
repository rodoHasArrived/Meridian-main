using FluentAssertions;
using Meridian.Contracts.Api.Quality;
using Meridian.Core.Config;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Xunit;

namespace Meridian.Tests.DataIntegration.Monitoring.DataQuality;

/// <summary>
/// Source agreement reports what providers recorded and where they differed, never which one is
/// right. Expected figures are worked out by hand from the synthetic observations.
/// </summary>
public sealed class SourceAgreementProjectorTests
{
    private static readonly CrossProviderConfig Window = new() { ComparisonWindowSeconds = 60 };

    [Fact]
    public void PriceDisagreement_ReportsRelativeDifferenceAgainstTheToleranceInForce()
    {
        using var service = new CrossProviderComparisonService(Window);
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);

        service.RecordTrade("AAPL", "alpaca", now, 190.00m, 100);
        service.RecordTrade("AAPL", "polygon", now, 200.00m, 100);

        var agreement = Project(service, "AAPL", today, "Trade");

        agreement.Status.Should().Be(SourceAgreementStatuses.DisagreementRecorded);
        agreement.ComparisonsPerformed.Should().Be(1);
        agreement.AlertingDisagreementCount.Should().Be(1);
        var row = agreement.Disagreements.Should().ContainSingle().Subject;
        row.Field.Should().Be("Price");
        row.Value1.Should().Be("190.0000");
        row.Value2.Should().Be("200.0000");
        row.AbsoluteDifference.Should().Be(10d);
        // |190 - 200| / max(190, 200) = 10 / 200 = 5%.
        row.RelativeDifferencePercent.Should().Be(5m);
        row.TolerancePercent.Should().Be(CrossProviderTolerancePolicy.DefaultPriceTolerancePercent);
        row.Severity.Should().Be("Critical");
        row.Informational.Should().BeFalse();
        agreement.Providers.Select(p => p.Provider).Should().Equal("alpaca", "polygon");
    }

    [Fact]
    public void ComparedWithinTolerance_SaysAgreementIsNotCorrectness()
    {
        using var service = new CrossProviderComparisonService(Window);
        var now = DateTimeOffset.UtcNow;

        service.RecordTrade("MSFT", "alpaca", now, 400.00m, 100);
        service.RecordTrade("MSFT", "polygon", now, 400.40m, 100); // 0.0999% apart, inside 0.5%

        var agreement = Project(service, "MSFT", DateOnly.FromDateTime(now.UtcDateTime), "Trade");

        agreement.Status.Should().Be(SourceAgreementStatuses.WithinTolerance);
        agreement.ComparisonsPerformed.Should().Be(1);
        agreement.Disagreements.Should().BeEmpty();
        agreement.StatusExplanation.Should().Contain("no alerting differences remain in memory");
        agreement.StatusExplanation.Should().Contain("not proof that either value is correct");
    }

    [Fact]
    public void ProvidersThatWereNeverCompared_AreNotReportedAsAgreeing()
    {
        // Observations older than the live comparison window are retained but never compared.
        using var service = new CrossProviderComparisonService(Window);
        var then = DateTimeOffset.UtcNow.AddHours(-3);

        service.RecordTrade("IBM", "alpaca", then, 150m, 10);
        service.RecordTrade("IBM", "polygon", then.AddSeconds(1), 175m, 10);

        var agreement = Project(service, "IBM", DateOnly.FromDateTime(then.UtcDateTime), "Trade");

        agreement.Providers.Should().HaveCount(2);
        agreement.ComparisonsPerformed.Should().Be(0);
        agreement.Status.Should().Be(SourceAgreementStatuses.NoConcurrentObservations);
        agreement.StatusExplanation.Should().Contain("no values were compared");
    }

    [Fact]
    public void SingleProvider_CannotCorroborateItself()
    {
        using var service = new CrossProviderComparisonService(Window);
        var now = DateTimeOffset.UtcNow;
        service.RecordTrade("NVDA", "alpaca", now, 120m, 10);

        var agreement = Project(service, "NVDA", DateOnly.FromDateTime(now.UtcDateTime), "Trade");

        agreement.Status.Should().Be(SourceAgreementStatuses.SingleSource);
        agreement.StatusExplanation.Should().Contain("Only alpaca recorded");
    }

    [Fact]
    public void NothingRecorded_IsNoObservationsRatherThanAgreement()
    {
        using var service = new CrossProviderComparisonService(Window);

        var agreement = Project(service, "ZZZ", new DateOnly(2026, 12, 4), "Trade");

        agreement.Status.Should().Be(SourceAgreementStatuses.NoObservations);
        agreement.Providers.Should().BeEmpty();
        agreement.ComparisonsPerformed.Should().Be(0);
    }

    [Fact]
    public void QuoteComparisons_SummarizeTheProvidersThatQuoted()
    {
        using var service = new CrossProviderComparisonService(Window);
        var now = DateTimeOffset.UtcNow;

        service.RecordQuote("SPY", "alpaca", now, 500.00m, 500.10m, 10, 10);
        service.RecordQuote("SPY", "polygon", now, 500.00m, 503.00m, 10, 10);

        var agreement = Project(service, "SPY", DateOnly.FromDateTime(now.UtcDateTime), "Quote");

        agreement.Providers.Select(p => p.Provider).Should().Equal("alpaca", "polygon");
        agreement.Providers.Should().OnlyContain(p => p.ObservationCount == 1);
        var ask = agreement.Disagreements.Should().ContainSingle().Subject;
        ask.Field.Should().Be("AskPrice");
        // |500.10 - 503.00| / 503.00 = 2.90 / 503 = 0.576540...%.
        ask.RelativeDifferencePercent.Should().BeApproximately(0.576541m, 0.000001m);
        ask.TolerancePercent.Should().Be(CrossProviderTolerancePolicy.DefaultQuoteTolerancePercent);
    }

    [Fact]
    public void InformationalVolume_IsCountedSeparatelyAndDoesNotMakeADisagreement()
    {
        using var service = new CrossProviderComparisonService(Window,
            new CrossProviderTolerancePolicy(VolumeMode: CrossProviderVolumeMode.Informational));
        var now = DateTimeOffset.UtcNow;

        service.RecordTrade("AAPL", "alpaca", now, 150m, 100);
        service.RecordTrade("AAPL", "polygon", now, 150m, 500);

        var agreement = Project(service, "AAPL", DateOnly.FromDateTime(now.UtcDateTime), "Trade");

        agreement.Status.Should().Be(SourceAgreementStatuses.WithinTolerance);
        agreement.AlertingDisagreementCount.Should().Be(0);
        agreement.InformationalDifferenceCount.Should().Be(1);
        var volume = agreement.Disagreements.Should().ContainSingle().Subject;
        volume.Informational.Should().BeTrue();
        // |100 - 500| / 500 = 80%.
        volume.RelativeDifferencePercent.Should().Be(80m);
        agreement.Method.VolumeMode.Should().Be("Informational");
    }

    [Fact]
    public void AssetClassOverride_IsTheToleranceShownOnTheRow()
    {
        var policy = new CrossProviderTolerancePolicy(AssetClassOverrides: new Dictionary<string, CrossProviderToleranceOverride>
        {
            ["preferred"] = new(PriceTolerancePercent: 2.0)
        });
        using var service = new CrossProviderComparisonService(Window, policy, _ => "preferred");
        var now = DateTimeOffset.UtcNow;

        service.RecordTrade("BAC-PL", "alpaca", now, 25.00m, 10);
        service.RecordTrade("BAC-PL", "polygon", now, 26.00m, 10); // 1 / 26 = 3.846%

        var agreement = Project(service, "BAC-PL", DateOnly.FromDateTime(now.UtcDateTime), "Trade");

        var row = agreement.Disagreements.Should().ContainSingle().Subject;
        row.TolerancePercent.Should().Be(2.0);
        row.AssetClass.Should().Be("preferred");
        agreement.Method.AssetClass.Should().Be("preferred");
        agreement.Method.PriceTolerancePercent.Should().Be(2.0);
    }

    [Fact]
    public void Response_DropsRankingAndUnmeasuredLatency()
    {
        var properties = typeof(SourceAgreementResponse).GetProperties().Select(p => p.Name)
            .Concat(typeof(SourceAgreementProviderResponse).GetProperties().Select(p => p.Name));

        properties.Should().NotContain(name => name.Contains("Recommend") || name.Contains("Latency") || name.Contains("Score"));
    }

    [Fact]
    public void EarlierHour_RevealsTiedDifferencesHiddenBehindTheDailyLimit()
    {
        using var service = new CrossProviderComparisonService(Window);
        var trigger = DateTimeOffset.Parse("2026-07-02T01:00:00.1234567+02:00", System.Globalization.CultureInfo.InvariantCulture);
        var price = new ProviderDiscrepancy(trigger, "PriceDifference", "A", "B", "Price",
            "99.0000", "100.0000", 1, DiscrepancySeverity.Low);
        var volume = price with { Field = "Volume", IsInformational = true };
        var earlier = price with { Timestamp = trigger.AddHours(-23) };
        var comparison = new CrossProviderComparison("ABC", new DateOnly(2026, 7, 1), "Trade", [],
            [.. Enumerable.Repeat(price, 251), volume with { Timestamp = earlier.Timestamp }, earlier, earlier],
            "", trigger)
        { ComparisonCount = 253 };
        var policy = service.ResolvePolicy("ABC");

        var day = SourceAgreementProjector.Project(comparison, Window, policy);
        day.Disagreements.Should().HaveCount(250).And.OnlyContain(row => row.ObservedAt == trigger);
        day.Hours.Should().Equal(new SourceAgreementHour(0, 2, 1), new SourceAgreementHour(23, 251, 0));

        var midnight = SourceAgreementProjector.Project(comparison, Window, policy, 0);
        midnight.Disagreements.Should().OnlyContain(row => row.Inputs == null);
        midnight.UtcHour.Should().Be(0);
        midnight.Hours.Should().Equal(day.Hours);
        midnight.AlertingDisagreementCount.Should().Be(253);
        midnight.InformationalDifferenceCount.Should().Be(1);
        midnight.Disagreements.Select(row => row.Field).Should().Equal("Price", "Price", "Volume");
        midnight.Disagreements.Should().OnlyContain(row => row.ObservedAt == earlier.Timestamp);
        SourceAgreementProjector.Project(comparison, Window, policy, 23).DisagreementsReturned.Should().Be(250);
        var empty = SourceAgreementProjector.Project(comparison, Window, policy, 12);
        empty.Disagreements.Should().BeEmpty();
        empty.Status.Should().Be(SourceAgreementStatuses.DisagreementRecorded);
    }

    [Fact]
    public void ThirdSourceTrade_RechecksTheActualPairAcrossMidnight_WithoutReplacingEitherInput()
    {
        using var service = new CrossProviderComparisonService(Window);
        var midnight = new DateTimeOffset(2099, 7, 1, 0, 0, 0, TimeSpan.Zero);
        var first = midnight.AddTicks(-1).ToOffset(TimeSpan.FromHours(2));
        service.RecordTrade("ABC", "North", first, 0.00003m, 2.00001m);
        service.RecordTrade("ABC", "South", midnight, 0.00004m, 4m);
        service.RecordTrade("ABC", "West", midnight.AddSeconds(1), 0.00004m, 4m);

        var result = Project(service, "ABC", new DateOnly(2099, 7, 1), "Trade");
        var rows = result.Disagreements.Where(row => row.Provider1 == "North" && row.Provider2 == "South").ToArray();

        rows.Should().HaveCount(4);
        var prices = rows.Where(row => row.Field == "Price").ToArray();
        prices.Select(row => row.Inputs!.TriggerProvider).Should().Equal("West", "South");
        prices[0].ObservedAt.Should().Be(midnight.AddSeconds(1));
        prices[0].RelativeDifferencePercent.Should().Be(25m);
        prices[0].Inputs.Should().Be(new SourceAgreementInputs("West", midnight.AddTicks(-1), midnight,
            "0.00003", "0.00004", "0.00001", "0.0001"));
        prices[0].Inputs!.FirstAt.Offset.Should().Be(TimeSpan.Zero);
        rows.First(row => row.Field == "Volume").Inputs.Should().Be(new SourceAgreementInputs(
            "West", midnight.AddTicks(-1), midnight, "2.00001", "4", "1.99999", "0.0001"));
    }

    [Fact]
    public void QuoteInputs_PreserveDirectionWhenTheLaterArrivalHasAnEarlierEventTime()
    {
        using var service = new CrossProviderComparisonService(Window);
        var earlier = new DateTimeOffset(2099, 7, 1, 10, 0, 0, TimeSpan.Zero);
        var later = earlier.AddMilliseconds(125);
        service.RecordQuote("ABC", "B", later, 90.012345m, 91.234567m, 1, 1);
        service.RecordQuote("ABC", "A", earlier, 100m, 101m, 1, 1);

        var result = Project(service, "ABC", new DateOnly(2099, 7, 1), "Quote");

        result.Disagreements.Single(row => row.Field == "BidPrice").Inputs.Should().Be(
            new SourceAgreementInputs("A", later, earlier, "90.012345", "100", "9.987655", "125"));
        result.Disagreements.Single(row => row.Field == "AskPrice").Inputs.Should().Be(
            new SourceAgreementInputs("A", later, earlier, "91.234567", "101", "9.765433", "125"));
    }

    private static SourceAgreementResponse Project(CrossProviderComparisonService service, string symbol, DateOnly date, string eventType)
        => SourceAgreementProjector.Project(service.Compare(symbol, date, eventType), service.Config, service.ResolvePolicy(symbol));
}
