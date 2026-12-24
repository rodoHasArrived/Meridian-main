using Meridian.Contracts.FundStructure;
using Meridian.FinancialOperations.Consolidation;
using Meridian.Storage.Ledger;
using NSubstitute;

namespace Meridian.Tests.FinancialOperations.Consolidation;

/// <summary>
/// w10-v5: majority-owned members are consolidated in full. Intercompany balances are eliminated at 100%
/// whatever the ownership share, and the noncontrolling holders' links are retained as ownership evidence.
/// </summary>
public sealed partial class ConsolidationServiceTests
{
    private static readonly Guid MinorityHolderId = Guid.Parse("5a5a5a5a-0000-0000-0000-000000000001");

    [Fact]
    public async Task V5_MajorityOwnedMemberIsEliminatedInFullAndRetainsItsMinorityHolder()
    {
        var fixture = await GovernedWorkbench(ConsolidationRuleVersions.V5);
        var minority = UseOwnership(fixture, secondPercent: 80m, minorityPercent: 20m);

        var view = await fixture.Bridge.CreateDraftAsync(fixture.Request, "maker", null, null);

        Assert.Equal(2, view.EntityIds.Count);
        // Full consolidation: the 80% share does not scale the elimination.
        Assert.Equal(80m, Assert.Single(view.Matches).MatchedAmount);
        var draft = (await fixture.Drafts.GetAsync(Fixture.Profile, Assert.Single(view.Drafts).JournalEntryId))!;
        var evidence = ConsolidationService.ReadEvidence(draft.ConsolidationEvidenceJson)!;
        Assert.Equal(ConsolidationRuleVersions.V5, evidence.RuleVersion);
        Assert.Contains(evidence.OwnershipEvidence!, link => link.OwnershipLinkId == minority.OwnershipLinkId && link.OwnershipPercent == 20m);
        Assert.Contains(minority.OwnershipLinkId, view.OwnershipLinkIds);
        await ApproveAndPost(fixture.Workbench, draft);
        var write = Assert.Single(fixture.Writes);
        Assert.Equal(ConsolidationRuleVersions.V5, write.RuleVersion);
        var rerun = await fixture.Bridge.CreateDraftAsync(fixture.Request, "maker", null, null);
        Assert.Single(fixture.Writes);
        Assert.All(rerun.Balances, balance => Assert.Equal(0m, balance.ProposedEliminations));
    }

    [Fact]
    public async Task V5_PerimeterStatesTheMajorityOwnedScope()
    {
        var fixture = await GovernedWorkbench(ConsolidationRuleVersions.V5);
        UseOwnership(fixture, secondPercent: 75m, minorityPercent: 25m);

        var view = await fixture.Bridge.GetAsync(fixture.Request, null, null);

        Assert.StartsWith(ConsolidationPerimeterResolver.MajorityOwnedLimitation, view.ScopeLimitation, StringComparison.Ordinal);
    }

    [Fact]
    public async Task V5_EntityHeldAtHalfOrLessIsOutsideThePerimeter()
    {
        var fixture = await GovernedWorkbench(ConsolidationRuleVersions.V5);
        var graph = Fixture.Graph();
        var associate = Guid.NewGuid();
        graph = graph with
        {
            Entities = [.. graph.Entities, graph.Entities[0] with { EntityId = associate }],
            Nodes = [.. graph.Nodes, graph.Nodes.First(x => x.NodeId == Fixture.FirstId) with { NodeId = associate }],
            OwnershipLinks = [.. graph.OwnershipLinks, graph.OwnershipLinks.First(x => x.ChildNodeId == Fixture.FirstId) with
                { OwnershipLinkId = Guid.NewGuid(), ChildNodeId = associate, OwnershipPercent = 50m }]
        };
        fixture.Engine.Structure.GetOrganizationStructureAsync(Arg.Any<OrganizationStructureQuery>(), Arg.Any<CancellationToken>()).Returns(graph);

        var view = await fixture.Bridge.GetAsync(fixture.Request, null, null);

        Assert.Equal(2, view.EntityIds.Count);
        Assert.DoesNotContain(associate.ToString("D"), view.EntityIds);
    }

    [Theory]
    [InlineData("w10-v2")]
    [InlineData("w10-v4")]
    public async Task EarlierVersions_StillRefusePartialOwnership(string version)
    {
        var fixture = await GovernedWorkbench(version);
        UseOwnership(fixture, secondPercent: 80m, minorityPercent: 20m);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Bridge.GetAsync(fixture.Request, null, null));

        Assert.Contains("100% ownership", error.Message);
    }

    [Theory]
    [InlineData(80, 30)]
    [InlineData(80, 0)]
    public async Task V5_OversubscribedOrEmptyMinorityClaimIsAmbiguous(int secondPercent, int minorityPercent)
    {
        var fixture = await GovernedWorkbench(ConsolidationRuleVersions.V5);
        UseOwnership(fixture, secondPercent, minorityPercent);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Bridge.GetAsync(fixture.Request, null, null));

        Assert.Contains("competing ownership", error.Message);
    }

    [Fact]
    public async Task V5_UnspecifiedOwnershipPercentageIsRefused()
    {
        var fixture = await GovernedWorkbench(ConsolidationRuleVersions.V5);
        var graph = Fixture.Graph();
        graph = graph with
        {
            OwnershipLinks = graph.OwnershipLinks.Select(link => link.ChildNodeId == Fixture.SecondId
                ? link with { OwnershipPercent = null } : link).ToArray()
        };
        fixture.Engine.Structure.GetOrganizationStructureAsync(Arg.Any<OrganizationStructureQuery>(), Arg.Any<CancellationToken>()).Returns(graph);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Bridge.GetAsync(fixture.Request, null, null));

        Assert.Contains("explicit authoritative ownership percentage", error.Message);
    }

    [Fact]
    public async Task V5_ChangedMinorityHoldingInvalidatesTheReviewedDraft()
    {
        var fixture = await GovernedWorkbench(ConsolidationRuleVersions.V5);
        UseOwnership(fixture, secondPercent: 80m, minorityPercent: 20m);
        var view = await fixture.Bridge.CreateDraftAsync(fixture.Request, "maker", null, null);
        var draft = (await fixture.Drafts.GetAsync(Fixture.Profile, Assert.Single(view.Drafts).JournalEntryId))!;

        UseOwnership(fixture, secondPercent: 80m, minorityPercent: 15m);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => ApproveAndPost(fixture.Workbench, draft));
        Assert.Empty(fixture.Writes);
    }

    private static OwnershipLinkDto UseOwnership(GovernedWorkbenchFixture fixture, decimal secondPercent, decimal minorityPercent)
    {
        var graph = Fixture.Graph();
        var template = graph.OwnershipLinks.First(x => x.ChildNodeId == Fixture.SecondId);
        var minority = template with
        {
            OwnershipLinkId = Guid.Parse("5a5a5a5a-0000-0000-0000-000000000002"),
            ParentNodeId = MinorityHolderId,
            OwnershipPercent = minorityPercent,
            IsPrimary = false
        };
        graph = graph with
        {
            OwnershipLinks = [.. graph.OwnershipLinks.Select(link => link.ChildNodeId == Fixture.SecondId
                ? link with { OwnershipPercent = secondPercent } : link), minority]
        };
        fixture.Engine.Structure.GetOrganizationStructureAsync(Arg.Any<OrganizationStructureQuery>(), Arg.Any<CancellationToken>()).Returns(graph);
        return minority;
    }
}
