using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Core;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Independent confirmation is counted by upstream lineage, not by provider ID: two connections
/// to one upstream, or two resellers of one feed, agree trivially and are not two sources.
/// </summary>
public sealed partial class CorporateActionIngestOrchestratorTests
{
    [Fact]
    public async Task IngestAsync_SameUpstreamLineageIsOneConfirmation_AndDoesNotAutoApply()
    {
        var securityId = Guid.NewGuid();
        var eventStore = EmptyEventStore(securityId);
        var orchestrator = CreateOrchestrator(
            securityId,
            eventStore,
            out var commandService,
            new LineageProvider("reseller-a", "exchange-feed", AcceptanceGradeDividend(securityId, "reseller-a", 0.24m)),
            new LineageProvider("reseller-b", "exchange-feed", AcceptanceGradeDividend(securityId, "reseller-b", 0.24m)));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest(MinimumSourcesToApply: 2));

        result.Applied.Should().Be(0);
        result.Staged.Should().Be(1);
        var proposal = result.Proposals.Should().ContainSingle().Subject;
        proposal.AutoApplied.Should().BeFalse();
        proposal.AgreeingSources.Should().BeEquivalentTo("reseller-a", "reseller-b");
        proposal.IndependentLineages.Should().Equal("exchange-feed");
        commandService.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task IngestAsync_DistinctLineagesStillConfirmEachOther()
    {
        var securityId = Guid.NewGuid();
        var orchestrator = CreateOrchestrator(
            securityId,
            EmptyEventStore(securityId),
            out var commandService,
            new LineageProvider("reseller-a", "exchange-feed", AcceptanceGradeDividend(securityId, "reseller-a", 0.24m)),
            new AcceptanceEligibleStubProvider("provider-b", AcceptanceGradeDividend(securityId, "provider-b", 0.24m)));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest(MinimumSourcesToApply: 2));

        result.Applied.Should().Be(1);
        result.Proposals.Single().IndependentLineages.Should().Equal("exchange-feed", "provider-b");
        commandService.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task IngestAsync_LineageDecidesWhichDisputedValueLeads()
    {
        var securityId = Guid.NewGuid();
        var orchestrator = CreateOrchestrator(
            securityId,
            EmptyEventStore(securityId),
            out _,
            new LineageProvider("mirror-1", "one-feed", Dividend(securityId, "mirror-1", 0.30m)),
            new LineageProvider("mirror-2", "one-feed", Dividend(securityId, "mirror-2", 0.30m)),
            new StubProvider("independent-a", Dividend(securityId, "independent-a", 0.24m)),
            new StubProvider("independent-b", Dividend(securityId, "independent-b", 0.24m)));

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest());

        // Two independent sources outrank two mirrors of one upstream.
        result.Proposals.First().Amount.Should().Be(0.24m);
        result.Proposals.First().IndependentLineages.Should().HaveCount(2);
        result.Proposals.Last().IndependentLineages.Should().Equal("one-feed");
    }

    private sealed class LineageProvider(string providerId, string lineage, params CorporateActionCommand[] commands)
        : ICorporateActionProvider
    {
        public string ProviderId => providerId;

        public string? UpstreamLineage => lineage;

        public CorporateActionProviderReleaseStatusDto ReleaseStatus => CorporateActionProviderReleaseStatusDto.AcceptanceEligible;

        public Task<IReadOnlyList<CorporateActionCommand>> FetchAsync(string ticker, Guid securityId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CorporateActionCommand>>(commands);

        public Task<CorporateActionFetchResult> FetchWithOutcomeAsync(string ticker, Guid securityId, CancellationToken ct = default)
            => Task.FromResult(CorporateActionFetchResult.Complete(commands));
    }
}
