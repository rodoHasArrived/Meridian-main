using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Tests.Infrastructure.Providers.Simulation;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaCorporateActionProviderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WireMock_RealCorporateActionProvider_PagesOrWithholdsIncompleteHistory(bool interrupted)
    {
        const string first = """{"corporate_actions":{"cash_dividends":[{"id":"synthetic-dividend","symbol":"ZZSYN1","rate":0.25,"process_date":"2026-03-02","ex_date":"2026-03-02"}]},"next_page_token":"next"}""";
        const string second = """{"corporate_actions":{"forward_splits":[{"id":"synthetic-split","symbol":"ZZSYN1","old_rate":1,"new_rate":2,"process_date":"2026-03-03","ex_date":"2026-03-03"}]},"next_page_token":null}""";
        using var sim = new ProviderSimulation(new("corporate-actions-" + interrupted, 1, "data.alpaca.markets", [
            new("GET", "/v1/corporate-actions", 200, first, "symbols", "ZZSYN1"),
            new("GET", "/v1/corporate-actions", interrupted ? 503 : 200, interrupted ? "{}" : second, "page_token", "next")
        ]));
        using var handler = sim.CreateHandler();
        var provider = CreateSut(handler);
        var security = Guid.Parse("00000000-0000-0000-0000-000000000421");
        var result = await provider.FetchWithOutcomeAsync("ZZSYN1", security, CancellationToken.None);
        if (interrupted)
        {
            result.Status.Should().Be(CorporateActionFetchStatus.Incomplete);
            result.Observations.Should().BeEmpty();
            result.WithheldObservationCount.Should().Be(1);
        }
        else
        {
            result.IsComplete.Should().BeTrue();
            result.Observations.Select(x => x.SourceEventId).Should().Equal("synthetic-dividend", "synthetic-split");
            result.Observations[0].Amount.Should().Be(0.25m);
            result.Observations[1].SplitToFactor.Should().Be(2m);
            result.Observations.Should().OnlyContain(x => x.SecurityId == security
                && x.ReleaseStatus == CorporateActionProviderReleaseStatusDto.ReviewOnly && x.EvidenceHash != null);
        }
        OfflineProviderCertification.Check(sim.ScenarioId, sim, true).Outcome.Should().Be(CertificationOutcome.Passed);
    }
}
