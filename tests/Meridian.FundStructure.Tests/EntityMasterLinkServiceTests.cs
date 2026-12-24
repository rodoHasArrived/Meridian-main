using Meridian.Application.FundStructure;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Services;
using Meridian.Contracts.Tenancy;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.EntityMaster;
using Meridian.Storage.FundStructure;
using Xunit;
using MasterEntityRequest = Meridian.Contracts.EntityMaster.CreateLegalEntityRequest;

namespace Meridian.FundStructure.Tests;

/// <summary>
/// ADR-033 stage 2: audited entity-master links on fund-structure legal entities, merger-derived proposals
/// that a second operator must confirm, and the ownership-tree versus legal-parent-tree divergence report.
/// Synthetic entities only.
/// </summary>
public sealed class EntityMasterLinkServiceTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Link_IsAuditedVersionedAndRecordedAsALifecycleEvent()
    {
        var world = await World.CreateAsync();
        var masterChild = await world.Master.CreateEntityAsync(new MasterEntityRequest("Child Ltd", null, null, "GB"), "ops");

        await Assert.ThrowsAsync<ArgumentException>(() => world.Service.LinkAsync(world.Child, new(masterChild.EntityId, 0, " ", "retained://lei"), "operator-a"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => world.Service.LinkAsync(world.Child, new(Guid.NewGuid(), 0, "Register", "retained://lei"), "operator-a"));

        var linked = await world.Service.LinkAsync(world.Child, new(masterChild.EntityId, 0, "Registered legal entity", "retained://lei"), "operator-a");
        Assert.Equal(1, linked.Version);
        Assert.Equal(masterChild.EntityId, linked.MasterEntityId);
        var retry = await world.Service.LinkAsync(world.Child, new(masterChild.EntityId, 0, "Registered legal entity", "retained://lei"), "operator-a");
        Assert.Equal(linked, retry);
        var events = (await world.EntityAsync(world.Child)).LifecycleEvents!;
        var recorded = Assert.Single(events, item => item.EventId == linked.LifecycleEventId);
        Assert.Equal(LegalEntityLifecycleEventKindDto.Other, recorded.EventKind);
        Assert.Equal("retained://lei", recorded.EvidenceReference);

        await Assert.ThrowsAsync<InvalidOperationException>(() => world.Service.LinkAsync(world.Child, new(masterChild.EntityId, 0, "Stale", "retained://lei"), "operator-a"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => world.Service.LinkAsync(world.Child, new(masterChild.EntityId, 1, "Again", "retained://lei"), "operator-a"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => world.Service.LinkAsync(world.Parent, new(masterChild.EntityId, 0, "Duplicate", "retained://lei"), "operator-a"));

        var unlinked = await world.Service.LinkAsync(world.Child, new(null, 1, "Linked in error", "retained://correction"), "operator-b");
        Assert.Null(unlinked.MasterEntityId);
        var view = await world.Service.GetLinkAsync(world.Child);
        Assert.Equal(new long[] { 1, 2 }, view.History.Select(item => item.Version));
        Assert.Equal(2, (await world.EntityAsync(world.Child)).LifecycleEvents!.Count(item => item.EventKind == LegalEntityLifecycleEventKindDto.Other));

        // The link store is tenant-scoped: another tenant sees no link history for the entity.
        world.Tenant.Value = "tenant-b";
        Assert.Empty(await world.Links.GetLinkHistoryAsync("tenant-b", world.Child));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => world.Links.GetLinkHistoryAsync("tenant-a", world.Child));
    }

    [Fact]
    public async Task DivergenceReport_ComparesFundOwnershipGroupsWithLegalGroupsAsOfTheDate()
    {
        var world = await World.CreateAsync();
        var masterParent = await world.Master.CreateEntityAsync(new MasterEntityRequest("Parent Holdings", null, null, "US"), "ops");
        var masterChild = await world.Master.CreateEntityAsync(new MasterEntityRequest("Child Ltd", null, null, "GB"), "ops");
        await world.Service.LinkAsync(world.Parent, new(masterParent.EntityId, 0, "Register", "retained://lei-parent"), "operator-a");
        await world.Service.LinkAsync(world.Child, new(masterChild.EntityId, 0, "Register", "retained://lei-child"), "operator-a");

        // One fund owns both entities, but the entity master holds them in two unrelated legal groups.
        var before = await world.Service.GetDivergenceReportAsync(new DateOnly(2026, 3, 1));
        Assert.Equal(2, before.LinkedEntityCount);
        Assert.Equal(1, before.UnlinkedEntityCount);
        Assert.Equal(new[] { world.Parent, world.Child }.Order(), before.Divergences.Select(row => row.FundStructureEntityId).Order());
        Assert.All(before.Divergences, row =>
        {
            Assert.Equal(EntityMasterDivergenceKindDto.OwnershipGroupSpansLegalGroups, row.Kind);
            Assert.Equal(new[] { world.Fund }, row.OwnerFundIds);
            Assert.Equal(new[] { masterParent.EntityId, masterChild.EntityId }.Order(), row.GroupUltimateParentEntityIds);
        });

        // Once the child's legal parent is recorded, the trees agree from that date only.
        await world.Master.SetParentAsync(masterChild.EntityId, masterParent.EntityId, new DateOnly(2026, 4, 1), "ops");
        Assert.Empty((await world.Service.GetDivergenceReportAsync(new DateOnly(2026, 5, 1))).Divergences);
        Assert.Equal(2, (await world.Service.GetDivergenceReportAsync(new DateOnly(2026, 3, 1))).Divergences.Count);

        // A second fund claiming the child makes its fund-structure group ambiguous.
        var otherFund = await world.CreateFundAsync("FUND-B");
        await world.Structure.LinkNodesAsync(new(Guid.NewGuid(), otherFund, world.Child, OwnershipRelationshipTypeDto.Owns,
            new DateTimeOffset(2026, 4, 15, 0, 0, 0, TimeSpan.Zero), "setup-operator"));
        var ambiguous = Assert.Single((await world.Service.GetDivergenceReportAsync(new DateOnly(2026, 5, 1))).Divergences);
        Assert.Equal(world.Child, ambiguous.FundStructureEntityId);
        Assert.Equal(EntityMasterDivergenceKindDto.OwnedByMoreThanOneFund, ambiguous.Kind);
        Assert.Equal(new[] { world.Fund, otherFund }.Order(), ambiguous.OwnerFundIds);
        Assert.Equal(masterParent.EntityId, ambiguous.MasterUltimateParentEntityId);
    }

    [Fact]
    public async Task MergerProposal_IsNotAppliedUntilASecondOperatorConfirms()
    {
        var world = await World.CreateAsync(requireIndependentReview: true);
        var masterChild = await world.Master.CreateEntityAsync(new MasterEntityRequest("Child Ltd", null, null, "GB"), "ops");
        var masterSuccessor = await world.Master.CreateEntityAsync(new MasterEntityRequest("Successor plc", null, null, "GB"), "ops");
        await world.Service.LinkAsync(world.Child, new(masterChild.EntityId, 0, "Register", "retained://lei-child"), "linker");
        await world.Service.LinkAsync(world.Successor, new(masterSuccessor.EntityId, 0, "Register", "retained://lei-successor"), "linker");
        await Assert.ThrowsAsync<InvalidOperationException>(() => world.Service.ProposeFromMergerAsync(world.Child, "proposer"));

        var mergedOn = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        await world.MergeAsync(world.Child, world.Successor, mergedOn, "recorder");

        var proposal = await world.Service.ProposeFromMergerAsync(world.Child, "proposer");
        Assert.Equal(EntityMasterLinkProposalStatusDto.Proposed, proposal.Status);
        Assert.Equal(masterChild.EntityId, proposal.SubjectMasterEntityId);
        Assert.Equal(masterSuccessor.EntityId, proposal.ProposedParentMasterEntityId);
        Assert.Equal(new DateOnly(2026, 6, 1), proposal.ValidFrom);
        Assert.True(proposal.IndependentReviewRequired);
        Assert.Null(await world.Master.GetParentAsync(masterChild.EntityId, new DateOnly(2026, 7, 1)));
        Assert.Equal(proposal.ProposalId, (await world.Service.ProposeFromMergerAsync(world.Child, "proposer")).ProposalId);

        var confirm = new DecideEntityMasterLinkProposalRequestDto(1, "Merger evidenced by the registry filing");
        await Assert.ThrowsAsync<InvalidOperationException>(() => world.Service.ConfirmAsync(proposal.ProposalId, confirm, "proposer"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => world.Service.ConfirmAsync(proposal.ProposalId, confirm, "recorder"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => world.Service.ConfirmAsync(proposal.ProposalId, confirm, "linker"));
        Assert.Null(await world.Master.GetParentAsync(masterChild.EntityId, new DateOnly(2026, 7, 1)));

        var confirmed = await world.Service.ConfirmAsync(proposal.ProposalId, confirm, "reviewer");
        Assert.Equal(EntityMasterLinkProposalStatusDto.Confirmed, confirmed.Status);
        Assert.Equal(masterSuccessor.EntityId, (await world.Master.GetParentAsync(masterChild.EntityId, new DateOnly(2026, 7, 1)))!.ParentEntityId);
        Assert.Null(await world.Master.GetParentAsync(masterChild.EntityId, new DateOnly(2026, 5, 1)));
        Assert.Equal(confirmed, await world.Service.ConfirmAsync(proposal.ProposalId, confirm, "reviewer"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => world.Service.RejectAsync(proposal.ProposalId, new(2, "Too late"), "reviewer"));
    }

    [Fact]
    public async Task MergerProposal_IsRefused_OnceTheLifecycleMoves()
    {
        var world = await World.CreateAsync();
        var masterChild = await world.Master.CreateEntityAsync(new MasterEntityRequest("Child Ltd", null, null, "GB"), "ops");
        var masterSuccessor = await world.Master.CreateEntityAsync(new MasterEntityRequest("Successor plc", null, null, "GB"), "ops");
        await world.Service.LinkAsync(world.Child, new(masterChild.EntityId, 0, "Register", "retained://lei-child"), "linker");
        await world.Service.LinkAsync(world.Successor, new(masterSuccessor.EntityId, 0, "Register", "retained://lei-successor"), "linker");
        var revision = await world.MergeAsync(world.Child, world.Successor, new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero), "recorder");
        var proposal = await world.Service.ProposeFromMergerAsync(world.Child, "proposer");

        // Without an independent-review requirement the recorder may confirm, but not after history moved.
        await world.Lifecycle.TransitionAsync(new(world.Child, revision.Revision,
            [revision.Timeline[0] with { EffectiveTo = null }], "Merger reversed", "retained://reversal"), "recorder");
        await Assert.ThrowsAsync<InvalidOperationException>(() => world.Service.ConfirmAsync(proposal.ProposalId, new(1, "ok"), "recorder"));
        Assert.Null(await world.Master.GetParentAsync(masterChild.EntityId, new DateOnly(2026, 7, 1)));

        var rejected = await world.Service.RejectAsync(proposal.ProposalId, new(1, "Merger reversed"), "proposer");
        Assert.Equal(EntityMasterLinkProposalStatusDto.Rejected, rejected.Status);
    }

    [Fact]
    public async Task MergerProposal_IsRefusedWhenTheSuccessorSitsUnderTheMergedEntity()
    {
        var (world, masterChild, masterSuccessor) = await LinkedAsync();
        await world.MergeAsync(world.Child, world.Successor, MergedOn, "recorder");
        var proposal = await world.Service.ProposeFromMergerAsync(world.Child, "proposer");
        await world.Master.SetParentAsync(masterSuccessor, masterChild, new DateOnly(2026, 2, 1), "ops");

        Assert.Contains("already sits under", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            world.Service.ConfirmAsync(proposal.ProposalId, new(1, "Registry filing"), "reviewer"))).Message);
        Assert.Null(await world.Master.GetParentAsync(masterChild, new DateOnly(2026, 7, 1)));
        Assert.Equal(masterChild, (await ((Meridian.Contracts.EntityMaster.IEntityMasterStore)world.Master).GetUltimateParentAsync(masterSuccessor, new DateOnly(2026, 7, 1)))!.EntityId);
    }

    [Fact]
    public async Task IndependentReview_ExcludesWhoeverRecordedTheMerger_EvenAfterALaterRevision()
    {
        var (world, _, _) = await LinkedAsync(requireIndependentReview: true);
        var merged = await world.MergeAsync(world.Child, world.Successor, MergedOn, "recorder");
        await world.Lifecycle.TransitionAsync(new(world.Child, merged.Revision, merged.Timeline, "Evidence reference added", "retained://merger-filing-2"), "editor");
        var proposal = await world.Service.ProposeFromMergerAsync(world.Child, "proposer");
        Assert.Equal("editor", proposal.LifecycleRecordedBy);

        await Assert.ThrowsAsync<InvalidOperationException>(() => world.Service.ConfirmAsync(proposal.ProposalId, new(1, "Registry filing"), "recorder"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => world.Service.ConfirmAsync(proposal.ProposalId, new(1, "Registry filing"), "editor"));
        Assert.Equal(EntityMasterLinkProposalStatusDto.Confirmed, (await world.Service.ConfirmAsync(proposal.ProposalId, new(1, "Registry filing"), "reviewer")).Status);
    }

    [Fact]
    public async Task AProposalAppliedByAnInterruptedConfirmation_IsNotRejected()
    {
        var (world, masterChild, masterSuccessor) = await LinkedAsync();
        await world.MergeAsync(world.Child, world.Successor, MergedOn, "recorder");
        var proposal = await world.Service.ProposeFromMergerAsync(world.Child, "proposer");
        await world.Master.SetParentAsync(masterChild, masterSuccessor, proposal.ValidFrom, "reviewer");

        await Assert.ThrowsAsync<InvalidOperationException>(() => world.Service.RejectAsync(proposal.ProposalId, new(1, "Not needed"), "proposer"));
        Assert.Equal(EntityMasterLinkProposalStatusDto.Confirmed, (await world.Service.ConfirmAsync(proposal.ProposalId, new(1, "Registry filing"), "reviewer")).Status);
    }

    [Fact]
    public async Task AnAppliedProposalWhoseLinksMoved_CanBeClosed_AndTheParentIsCorrectedInTheEntityMaster()
    {
        var (world, masterChild, masterSuccessor) = await LinkedAsync();
        await world.MergeAsync(world.Child, world.Successor, MergedOn, "recorder");
        var stale = await world.Service.ProposeFromMergerAsync(world.Child, "proposer");
        await world.Master.SetParentAsync(masterChild, masterSuccessor, stale.ValidFrom, "reviewer");
        var corrected = await world.Master.CreateEntityAsync(new MasterEntityRequest("Successor Holdings plc", null, null, "GB"), "ops");
        await world.Service.LinkAsync(world.Successor, new(corrected.EntityId, 1, "Linked to the wrong entity", "retained://lei-corrected"), "linker");

        await Assert.ThrowsAsync<InvalidOperationException>(() => world.Service.ConfirmAsync(stale.ProposalId, new(1, "Registry filing"), "reviewer"));
        // The entity master cannot replace a parent from its own start date, so a second proposal could never be confirmed.
        Assert.Contains("entity master from a later date", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            world.Service.ProposeFromMergerAsync(world.Child, "proposer"))).Message);
        Assert.Equal(EntityMasterLinkProposalStatusDto.Rejected, (await world.Service.RejectAsync(stale.ProposalId, new(1, "Superseded"), "proposer")).Status);
    }

    [Fact]
    public async Task AProposalWhoseSuccessorLinkMovedBeforeConfirmation_IsProposedAfreshAndConfirmed()
    {
        var (world, masterChild, _) = await LinkedAsync();
        await world.MergeAsync(world.Child, world.Successor, MergedOn, "recorder");
        var stale = await world.Service.ProposeFromMergerAsync(world.Child, "proposer");
        var corrected = await world.Master.CreateEntityAsync(new MasterEntityRequest("Successor Holdings plc", null, null, "GB"), "ops");
        await world.Service.LinkAsync(world.Successor, new(corrected.EntityId, 1, "Linked to the wrong entity", "retained://lei-corrected"), "linker");

        var fresh = await world.Service.ProposeFromMergerAsync(world.Child, "proposer");
        Assert.NotEqual(stale.ProposalId, fresh.ProposalId);
        await world.Service.ConfirmAsync(fresh.ProposalId, new(1, "Registry filing"), "reviewer");
        Assert.Equal(corrected.EntityId, (await world.Master.GetParentAsync(masterChild, fresh.ValidFrom))!.ParentEntityId);
    }

    private static readonly DateTimeOffset MergedOn = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    private static async Task<(World World, Guid Child, Guid Successor)> LinkedAsync(bool requireIndependentReview = false)
    {
        var world = await World.CreateAsync(requireIndependentReview);
        var child = await world.Master.CreateEntityAsync(new MasterEntityRequest("Child Ltd", null, null, "GB"), "ops");
        var successor = await world.Master.CreateEntityAsync(new MasterEntityRequest("Successor plc", null, null, "GB"), "ops");
        await world.Service.LinkAsync(world.Child, new(child.EntityId, 0, "Register", "retained://lei-child"), "linker");
        await world.Service.LinkAsync(world.Successor, new(successor.EntityId, 0, "Register", "retained://lei-successor"), "linker");
        return (world, child.EntityId, successor.EntityId);
    }

    private sealed class World
    {
        public required TenantAccessor Tenant { get; init; }
        public required InMemoryFundStructureService Structure { get; init; }
        public required EntityLifecycleService Lifecycle { get; init; }
        public required InMemoryEntityMasterStore Master { get; init; }
        public required InMemoryEntityMasterLinkStore Links { get; init; }
        public required EntityMasterLinkService Service { get; init; }
        public required Guid Fund { get; init; }
        public required Guid Business { get; init; }
        public required Guid Parent { get; init; }
        public required Guid Child { get; init; }
        public required Guid Successor { get; init; }

        public static async Task<World> CreateAsync(bool requireIndependentReview = false)
        {
            var tenant = new TenantAccessor("tenant-a");
            var lifecycleStore = new InMemoryEntityLifecycleStore();
            var structure = new InMemoryFundStructureService(new InMemoryFundAccountService(), null, null, null, lifecycleStore, tenant);
            var organizationId = Guid.NewGuid();
            var businessId = Guid.NewGuid();
            var fundId = Guid.NewGuid();
            await structure.CreateOrganizationAsync(new(organizationId, "ORG", "Synthetic organization", "USD", Start, "setup-operator"));
            await structure.CreateBusinessAsync(new(businessId, organizationId, BusinessKindDto.FundManager, "BUSINESS", "Synthetic manager", "USD", Start, "setup-operator"));
            await structure.CreateFundAsync(new(fundId, "FUND", "Synthetic fund", "USD", Start, "setup-operator", BusinessId: businessId));
            var parent = await CreateEntityAsync(structure, "PARENT");
            var child = await CreateEntityAsync(structure, "CHILD");
            var successor = await CreateEntityAsync(structure, "SUCCESSOR");
            await structure.LinkNodesAsync(new(Guid.NewGuid(), fundId, parent, OwnershipRelationshipTypeDto.Owns, Start, "setup-operator", OwnershipPercent: 100m));
            await structure.LinkNodesAsync(new(Guid.NewGuid(), fundId, child, OwnershipRelationshipTypeDto.Owns, Start, "setup-operator", OwnershipPercent: 100m));
            await structure.LinkNodesAsync(new(Guid.NewGuid(), fundId, successor, OwnershipRelationshipTypeDto.Owns, Start, "setup-operator", OwnershipPercent: 100m));
            var master = new InMemoryEntityMasterStore();
            var links = new InMemoryEntityMasterLinkStore(tenant);
            return new World
            {
                Tenant = tenant,
                Structure = structure,
                Lifecycle = new EntityLifecycleService(structure, lifecycleStore, tenant),
                Master = master,
                Links = links,
                Service = new EntityMasterLinkService(structure, lifecycleStore, links, master, tenant, () => requireIndependentReview),
                Fund = fundId,
                Business = businessId,
                Parent = parent,
                Child = child,
                Successor = successor,
            };
        }

        public async Task<Guid> CreateFundAsync(string code)
        {
            var fundId = Guid.NewGuid();
            await Structure.CreateFundAsync(new(fundId, code, code, "USD", Start, "setup-operator", BusinessId: Business));
            return fundId;
        }

        public async Task<LegalEntitySummaryDto> EntityAsync(Guid entityId)
            => (await Structure.GetOrganizationStructureAsync(new(ActiveOnly: false))).Entities.Single(entity => entity.EntityId == entityId);

        public async Task<EntityLifecycleRevisionDto> MergeAsync(Guid entityId, Guid successorId, DateTimeOffset mergedOn, string actor)
        {
            var first = (await Lifecycle.GetAsync(entityId))!;
            return await Lifecycle.TransitionAsync(new(entityId, first.Revision,
                [first.Timeline[0] with { EffectiveTo = mergedOn },
                    new(Guid.NewGuid(), mergedOn, null, LegalEntityLifecycleStatusDto.Merged, LegalEntityLifecycleEventKindDto.Restructure, successorId)],
                "Merged into successor", "retained://merger-filing"), actor);
        }

        private static async Task<Guid> CreateEntityAsync(IFundStructureService structure, string code)
            => (await structure.CreateLegalEntityAsync(new(Guid.NewGuid(), LegalEntityTypeDto.Vehicle, code, code, "US", "USD", Start, "setup-operator"))).EntityId;
    }

    private sealed class TenantAccessor(string value) : IFundScopeTenantAccessor
    {
        public string Value { get; set; } = value;
        public string? ResolveCallerTenant() => Value;
    }
}
