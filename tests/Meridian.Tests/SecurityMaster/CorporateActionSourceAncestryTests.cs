using FluentAssertions;
using Meridian.Application.SecurityMaster.CorporateActions;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Tests.SecurityMaster;

/// <summary>Acceptance and the impact preview share this walk, so its refusals are pinned here directly.</summary>
public sealed class CorporateActionSourceAncestryTests
{
    private static readonly Guid Security = Guid.NewGuid();
    private readonly Dictionary<Guid, CorporateActionSourceProposalDto> _proposals = [];

    [Fact]
    public async Task ChainWithNoAcceptedAncestor_ReturnsNull()
    {
        var root = Add(null);

        (await ResolveAsync(Add(root.ProposalId))).Should().BeNull();
    }

    [Fact]
    public async Task Cycle_IsRefused()
    {
        var first = Add(null);
        var second = Add(first.ProposalId);
        _proposals[first.ProposalId] = first with { SupersedesProposalId = second.ProposalId };

        await this.Awaiting(test => test.ResolveAsync(Add(second.ProposalId))).Should()
            .ThrowAsync<CorporateActionSourceConflictException>().WithMessage("*cycle*");
    }

    [Fact]
    public async Task MissingAncestor_IsRefused()
        => await this.Awaiting(test => test.ResolveAsync(Add(Guid.NewGuid()))).Should().ThrowAsync<CorporateActionNotFoundException>();

    [Fact]
    public async Task AncestorFromAnotherProviderEvent_IsRefused()
    {
        var root = Add(null);
        _proposals[root.ProposalId] = root with { ProviderIdentity = root.ProviderIdentity with { SourceEventId = "event-2" } };

        await this.Awaiting(test => test.ResolveAsync(Add(root.ProposalId))).Should().ThrowAsync<CorporateActionSourceConflictException>();
    }

    private Task<Guid?> ResolveAsync(CorporateActionSourceProposalDto proposal)
        => CorporateActionSourceAncestry.ResolveAcceptedAncestorAsync(proposal, proposal.SupersedesProposalId!.Value,
            (id, _) => Task.FromResult(_proposals.GetValueOrDefault(id)), CancellationToken.None);

    private CorporateActionSourceProposalDto Add(Guid? parentId)
    {
        var now = new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
        var action = new CorporateActionDto(Guid.NewGuid(), Security, CorporateActionEventTypes.Dividend, new(2026, 11, 12), null, 0.24m, "USD",
            null, null, null, null, null, null, null);
        var proposal = new CorporateActionSourceProposalDto(Guid.NewGuid(), Security,
            new CorporateActionProviderEventIdentityDto("provider-a", "event-1", "v1", now), action, action.PayloadSchemaVersion, "fingerprint",
            CorporateActionSourceProposalStates.Observed, 1, parentId, null, null, "ingest", now, now);
        _proposals[proposal.ProposalId] = proposal;
        return proposal;
    }
}
