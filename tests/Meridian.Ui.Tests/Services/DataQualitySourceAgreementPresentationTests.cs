using FluentAssertions;
using Meridian.Contracts.Api.Quality;
using Meridian.Ui.Services.DataQuality;
using NSubstitute;

namespace Meridian.Ui.Tests.Services;

/// <summary>
/// The desktop provider comparison reads the shared source-agreement contract: it shows where
/// providers differed against which tolerance, and never grades a provider "Good" or "Poor".
/// </summary>
public sealed class DataQualitySourceAgreementPresentationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 21, 10, 0, TimeSpan.Zero);

    [Fact]
    public async Task GetSnapshotAsync_WithoutComposite_DistinguishesUnacknowledgedAlertsFromAnUnavailableFeed()
    {
        var api = Substitute.For<IDataQualityApiClient>();
        var alert = new QualityAnomalyResponse("open", Now, "SPY", 5, 2, "Stale quote", 0, 0, 0, 0, null, false, Now);
        var partial = new QualityDashboardResponse(Now, null!, null!, null!, null!, null!, null!, [], [],
            [alert, alert with { Id = "seen", IsAcknowledged = true }], []);
        api.GetDashboardAsync(Arg.Any<CancellationToken>()).Returns(partial, (QualityDashboardResponse?)null);
        var service = new DataQualityPresentationService(api);

        var listed = await service.GetSnapshotAsync("7d");
        var unavailable = await service.GetSnapshotAsync("7d");

        listed.AlertsUnavailable.Should().BeFalse();
        listed.Alerts.Should().ContainSingle().Which.Id.Should().Be("open");
        listed.UnacknowledgedText.Should().Be("1");
        listed.Anomalies.Should().HaveCount(2);
        unavailable.AlertsUnavailable.Should().BeTrue();
        unavailable.UnacknowledgedText.Should().Be("--");
    }

    [Fact]
    public async Task GetProviderComparisonAsync_ReadsSourceAgreementForTheRequestedEventType()
    {
        var api = Substitute.For<IDataQualityApiClient>();
        api.GetSourceAgreementAsync("AAPL", null, "Quote", Arg.Any<CancellationToken>()).Returns(Agreement() with { EventType = "Quote" });
        var service = new DataQualityPresentationService(api);

        var presentation = await service.GetProviderComparisonAsync("AAPL", "Quote");

        presentation.StatusCode.Should().Be(SourceAgreementStatuses.DisagreementRecorded);
        await api.Received(1).GetSourceAgreementAsync("AAPL", null, "Quote", Arg.Any<CancellationToken>());
    }

    [Fact]
    public void BuildSourceAgreement_ShowsDifferenceToleranceAndScope()
    {
        var presentation = DataQualityPresentationService.BuildSourceAgreement("AAPL", Agreement(), Now);

        presentation.StatusText.Should().Be("Disagreement recorded");
        presentation.ScopeText.Should().Be("Trade observations · 2026-12-04 (UTC date)");
        presentation.CoverageText.Should().Contain("Comparisons 5,400").And.Contain("Alerting differences 1");
        presentation.ComparedAtText.Should().Be("Compared 2026-12-04 21:05:00 UTC");
        presentation.MethodText.Should().Contain("price 0.5%").And.Contain("volume 10% (Alert)");
        var provider = presentation.Providers.Should().HaveCount(2).And.Subject.First();
        provider.ObservationsText.Should().Be("1,200 observations");
        provider.ObservedRangeText.Should().Be("14:30:00–21:00:00 UTC");
        provider.IntervalsText.Should().Be("2 interval(s) over 60s");
        provider.FreshnessText.Should().Be("10 minutes ago");
        var row = presentation.Disagreements.Should().ContainSingle().Subject;
        row.ValuesText.Should().Be("Alpaca 190.0000 vs Polygon 200.0000");
        row.DifferenceText.Should().Be("10 (5%)");
        row.ToleranceText.Should().Be("tolerance 0.5%");
        row.Severity.Should().Be("Critical");
    }

    [Fact]
    public void BuildSourceAgreement_ShowsSmallDifferencesAndDistinguishesLimitedDetailFromDayTotals()
    {
        var agreement = Agreement() with
        {
            AlertingDisagreementCount = 152,
            InformationalDifferenceCount = 105,
            Disagreements = [Agreement().Disagreements[0] with
            {
                AbsoluteDifference = 0.00004, RelativeDifferencePercent = 0.00002m, TolerancePercent = 0.00001
            }]
        };

        var presentation = DataQualityPresentationService.BuildSourceAgreement("AAPL", agreement, Now);

        presentation.CoverageText.Should().Contain("Alerting differences 152").And.Contain("Informational 105").And.Contain("Detail rows 1 of 257");
        var row = presentation.Disagreements.Single();
        row.DifferenceText.Should().Contain("0.00002%").And.NotStartWith("0 (");
        row.ToleranceText.Should().NotBe("tolerance 0%");
        row.EvidenceText.Should().Contain("absolute difference").And.Contain(row.ValuesText);
    }

    [Fact]
    public void BuildSourceAgreement_WhenRelativeDifferenceOrToleranceWasNotRetained_SaysSo()
    {
        var agreement = Agreement() with
        {
            Disagreements = new[] { Agreement().Disagreements[0] with { RelativeDifferencePercent = null, TolerancePercent = null, Informational = true } }
        };

        var row = DataQualityPresentationService.BuildSourceAgreement("AAPL", agreement, Now).Disagreements.Single();

        row.DifferenceText.Should().Be("10 (relative difference not recorded)");
        row.ToleranceText.Should().Be("tolerance not recorded");
        row.Severity.Should().Be("Informational");
    }

    [Fact]
    public void BuildSourceAgreement_WhenHostDidNotAnswer_IsUnavailableNotEmpty()
    {
        var presentation = DataQualityPresentationService.BuildSourceAgreement("AAPL", null, Now);

        presentation.StatusCode.Should().Be("unavailable");
        presentation.StatusText.Should().Be("Unavailable");
        presentation.ExplanationText.Should().Contain("Nothing is inferred");
        presentation.Providers.Should().BeEmpty();
    }

    [Fact]
    public void BuildSourceAgreement_RetainsExactInputsAndSeparatesTriggerFromEventTimes()
    {
        var pair = new SourceAgreementInputs("Third", Now.AddTicks(-1), Now, "0.00003", "0.00004", "0.00001", "0.0001");
        var difference = Agreement().Disagreements[0] with
        {
            Inputs = pair,
            ObservedAt = Now.AddSeconds(1),
            RelativeDifferencePercent = 25m,
            AbsoluteDifference = 0.00001
        };
        var agreement = Agreement() with { Disagreements = [difference] };

        var presentation = DataQualityPresentationService.BuildSourceAgreement("AAPL", agreement, Now);
        var row = presentation.Disagreements.Single();
        row.ObservedAtText.Should().Be("Trigger 21:10:01 UTC via Third");
        row.ValuesText.Should().Contain("Alpaca 0.00003 at 2026-12-04T21:09:59.9999999Z")
            .And.Contain("Polygon 0.00004").And.Contain("0.0001 ms apart");
        row.DifferenceText.Should().Be("0.00001 (25%)");
    }

    private static SourceAgreementResponse Agreement() => new(
        Symbol: "AAPL",
        UtcDate: new DateOnly(2026, 12, 4),
        EventType: "Trade",
        Status: SourceAgreementStatuses.DisagreementRecorded,
        StatusExplanation: "1 difference(s) above tolerance were recorded.",
        ComparisonsPerformed: 5400,
        AlertingDisagreementCount: 1,
        InformationalDifferenceCount: 0,
        DisagreementsReturned: 1,
        Providers: new[]
        {
            new SourceAgreementProviderResponse("Alpaca", 1200, new DateTimeOffset(2026, 12, 4, 14, 30, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 4, 21, 0, 0, TimeSpan.Zero), 23400, 2),
            new SourceAgreementProviderResponse("Polygon", 1180, new DateTimeOffset(2026, 12, 4, 14, 30, 1, TimeSpan.Zero), new DateTimeOffset(2026, 12, 4, 20, 59, 59, TimeSpan.Zero), 23398, 0)
        },
        Disagreements: new[]
        {
            new SourceAgreementDisagreementResponse(new DateTimeOffset(2026, 12, 4, 15, 1, 2, TimeSpan.Zero), "Price", "Alpaca", "190.0000", "Polygon", "200.0000", 10, 5m, 0.5, "Equity", "Critical", false)
        },
        Method: new SourceAgreementMethodResponse(5, 60, 7, 0.5, 0.5, 10, "Alert", "Equity", "Held in memory by this host for up to 7 days and cleared when the host restarts."),
        ComparedAt: new DateTimeOffset(2026, 12, 4, 21, 5, 0, TimeSpan.Zero));
}
