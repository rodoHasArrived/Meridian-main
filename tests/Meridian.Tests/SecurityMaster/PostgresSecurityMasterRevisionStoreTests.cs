using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Workstation;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// The durable, Postgres-backed revision-lifecycle store is the authority a publish consults to
/// confirm a revision was actually approved through the governed gate. It must enforce the same
/// compare-and-set transitions as the in-memory store and — the reason it is durable — keep that
/// lifecycle state across process instances so publish authority survives restarts.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresSecurityMasterRevisionStoreTests : IClassFixture<SecurityMasterDatabaseFixture>
{
    private readonly SecurityMasterDatabaseFixture _fixture;

    public PostgresSecurityMasterRevisionStoreTests(SecurityMasterDatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    private PostgresSecurityMasterRevisionStore NewStore() => new(_fixture.Options);

    [SecurityMasterDatabaseFact]
    public async Task BlockedIdentifierWithdrawal_PreservesTheApprovedWorkflowAndTheSeparateReviewerReason()
    {
        var draft = await NewStore().CreateDraftAsync(Guid.NewGuid(), "maker", SecurityMasterIdentifierChange.FieldPath,
            DateTimeOffset.UtcNow, "Original notice", fundProfileId: null,
            fieldValue: new SecurityMasterRevisionFieldValue("proposal"));
        var workflowId = Guid.NewGuid();
        await NewStore().TransitionAsync(draft.RevisionId, SecurityMasterRevisionStateDto.Draft,
            SecurityMasterRevisionStateDto.Submitted, "maker", workflowIdForSubmit: workflowId);
        await NewStore().TransitionAsync(draft.RevisionId, SecurityMasterRevisionStateDto.Submitted,
            SecurityMasterRevisionStateDto.Approved, "retry.operator");
        var reason = "A second owner claimed the replacement";
        await FluentActions.Invoking(() => NewStore().WithdrawBlockedIdentifierAsync(
                draft.RevisionId, "reviewer", reason, SecurityMasterRevisionStateDto.Submitted))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>();
        (await NewStore().GetAsync(draft.RevisionId))!.IdentifierWithdrawalReason.Should().BeNull();
        await NewStore().WithdrawBlockedIdentifierAsync(draft.RevisionId, "reviewer", reason);
        var stored = await NewStore().GetAsync(draft.RevisionId);
        stored!.State.Should().Be(SecurityMasterRevisionStateDto.Rejected);
        stored.Actor.Should().Be("reviewer");
        stored.FieldJustification.Should().Be("Original notice");
        stored.IdentifierWithdrawalReason.Should().Be(reason);
        stored.WorkflowId.Should().Be(workflowId);
        await FluentActions.Invoking(() => NewStore().WithdrawBlockedIdentifierAsync(draft.RevisionId, "other", "rewrite"))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>();
        (await NewStore().GetAsync(draft.RevisionId))!.IdentifierWithdrawalReason.Should().Be(reason);
    }

    [SecurityMasterDatabaseFact]
    public async Task CandidateDecision_PreservesTheOriginalSourceRankingAcrossReopenAndApproval()
    {
        var decision = new SecurityMasterCandidateDecision(Guid.NewGuid(), "Feed B", "Feed A",
            "SourcePrecedence", "Feed A ranked above Feed B.", true, "The trustee confirms the correction.");
        var draft = await NewStore().CreateDraftAsync(Guid.NewGuid(), "maker", "assetSpecificTerms.couponRate",
            DateTimeOffset.UtcNow, decision.Reason, fundProfileId: null,
            fieldValue: new SecurityMasterRevisionFieldValue("4.5") { CandidateDecision = decision });
        await NewStore().TransitionAsync(draft.RevisionId, SecurityMasterRevisionStateDto.Draft,
            SecurityMasterRevisionStateDto.Submitted, "maker", workflowIdForSubmit: Guid.NewGuid());
        await NewStore().TransitionAsync(draft.RevisionId, SecurityMasterRevisionStateDto.Submitted,
            SecurityMasterRevisionStateDto.Approved, "reviewer");
        (await NewStore().GetAsync(draft.RevisionId))!.CandidateDecision.Should().Be(decision);
    }

    [SecurityMasterDatabaseFact]
    public async Task CreateDraft_IssuesDistinctDraftRevisions()
    {
        var store = NewStore();
        var securityId = Guid.NewGuid();

        var first = await store.CreateDraftAsync(securityId, "ops.analyst");
        var second = await store.CreateDraftAsync(securityId, "ops.analyst");

        first.State.Should().Be(SecurityMasterRevisionStateDto.Draft);
        first.SecurityId.Should().Be(securityId);
        first.RevisionId.Should().NotBe(second.RevisionId);
    }

    [SecurityMasterDatabaseFact]
    public async Task CreateDraft_WithAFieldBase_PersistsItThroughTransitions()
    {
        var securityId = Guid.NewGuid();
        var draft = await NewStore().CreateDraftAsync(
            securityId, "ops.analyst", "assetSpecificTerms.par", DateTimeOffset.UtcNow, "Correction.",
            fundProfileId: null,
            fieldValue: new SecurityMasterRevisionFieldValue("1000"),
            fieldBase: new SecurityMasterRevisionFieldBase(7, """{"par":900}"""));

        await NewStore().TransitionAsync(draft.RevisionId, SecurityMasterRevisionStateDto.Draft, SecurityMasterRevisionStateDto.Submitted, "ops.analyst");
        var reloaded = (await NewStore().GetAsync(draft.RevisionId))!;

        reloaded.FieldBaseRecorded.Should().BeTrue();
        reloaded.BaseVersion.Should().Be(7);
        reloaded.FieldBaseSnapshot.Should().Be("""{"par":900}""");
        (await NewStore().ListBySecurityAsync(securityId)).Single().BaseVersion.Should().Be(7);
    }

    [SecurityMasterDatabaseFact]
    public async Task CreateDraft_WithoutAFieldBase_ReadsBackWithoutOne()
    {
        var draft = await NewStore().CreateDraftAsync(
            Guid.NewGuid(), "ops.analyst", "assetSpecificTerms.par", DateTimeOffset.UtcNow, "Correction.",
            fundProfileId: null, fieldValue: new SecurityMasterRevisionFieldValue("1000"));

        var reloaded = (await NewStore().GetAsync(draft.RevisionId))!;

        reloaded.FieldBaseRecorded.Should().BeFalse("rows staged without a base keep publishing without a stale check");
        reloaded.BaseVersion.Should().BeNull();
    }

    [SecurityMasterDatabaseFact]
    public async Task Transition_AdvancesLifecycleAndPersistsAcrossInstances()
    {
        var securityId = Guid.NewGuid();
        var draft = await NewStore().CreateDraftAsync(securityId, "ops.analyst");

        await NewStore().TransitionAsync(draft.RevisionId, SecurityMasterRevisionStateDto.Draft, SecurityMasterRevisionStateDto.Submitted, "ops.analyst");
        await NewStore().TransitionAsync(draft.RevisionId, SecurityMasterRevisionStateDto.Submitted, SecurityMasterRevisionStateDto.Approved, "ops.reviewer");
        var published = await NewStore().TransitionAsync(draft.RevisionId, SecurityMasterRevisionStateDto.Approved, SecurityMasterRevisionStateDto.Published, "ops.analyst");

        published.State.Should().Be(SecurityMasterRevisionStateDto.Published);

        // A fresh store instance observes the durable, published lifecycle state.
        (await NewStore().GetAsync(draft.RevisionId))!.State.Should().Be(SecurityMasterRevisionStateDto.Published);
    }

    [SecurityMasterDatabaseFact]
    public async Task Transition_FromWrongExpectedState_ThrowsAndLeavesStateUnchanged()
    {
        var draft = await NewStore().CreateDraftAsync(Guid.NewGuid(), "ops.analyst");

        await NewStore().Invoking(s => s.TransitionAsync(
                draft.RevisionId, SecurityMasterRevisionStateDto.Submitted, SecurityMasterRevisionStateDto.Approved, "ops.reviewer"))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>();

        (await NewStore().GetAsync(draft.RevisionId))!.State.Should().Be(SecurityMasterRevisionStateDto.Draft);
    }

    [SecurityMasterDatabaseFact]
    public async Task Transition_UnknownRevision_Throws()
    {
        await NewStore().Invoking(s => s.TransitionAsync(
                Guid.NewGuid(), SecurityMasterRevisionStateDto.Approved, SecurityMasterRevisionStateDto.Published, "ops.analyst"))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>();
    }

    [SecurityMasterDatabaseFact]
    public async Task Transition_SecondConcurrentCall_LosesCompareAndSet()
    {
        var draft = await NewStore().CreateDraftAsync(Guid.NewGuid(), "ops.analyst");

        await NewStore().TransitionAsync(draft.RevisionId, SecurityMasterRevisionStateDto.Draft, SecurityMasterRevisionStateDto.Submitted, "ops.analyst");

        await NewStore().Invoking(s => s.TransitionAsync(
                draft.RevisionId, SecurityMasterRevisionStateDto.Draft, SecurityMasterRevisionStateDto.Submitted, "ops.analyst"))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>();
    }

    [SecurityMasterDatabaseFact]
    public async Task Get_UnknownRevision_ReturnsNull()
        => (await NewStore().GetAsync(Guid.NewGuid())).Should().BeNull();

    [SecurityMasterDatabaseFact]
    public async Task Transition_DraftToSubmitted_BindsWorkflowId()
    {
        var draft = await NewStore().CreateDraftAsync(Guid.NewGuid(), "ops.analyst");
        var workflowId = Guid.NewGuid();

        await NewStore().TransitionAsync(
            draft.RevisionId, SecurityMasterRevisionStateDto.Draft, SecurityMasterRevisionStateDto.Submitted,
            "ops.analyst", workflowIdForSubmit: workflowId);

        (await NewStore().GetAsync(draft.RevisionId))!.WorkflowId.Should().Be(workflowId);
    }

    [SecurityMasterDatabaseFact]
    public async Task Transition_NonSubmitTransition_DoesNotRebindWorkflow()
    {
        var draft = await NewStore().CreateDraftAsync(Guid.NewGuid(), "ops.analyst");
        var submitWorkflowId = Guid.NewGuid();
        await NewStore().TransitionAsync(
            draft.RevisionId, SecurityMasterRevisionStateDto.Draft, SecurityMasterRevisionStateDto.Submitted,
            "ops.analyst", workflowIdForSubmit: submitWorkflowId);

        await NewStore().TransitionAsync(
            draft.RevisionId, SecurityMasterRevisionStateDto.Submitted, SecurityMasterRevisionStateDto.Approved,
            "ops.reviewer", workflowIdForSubmit: Guid.NewGuid());

        (await NewStore().GetAsync(draft.RevisionId))!.WorkflowId.Should().Be(submitWorkflowId);
    }

    [SecurityMasterDatabaseFact]
    public async Task CreateDraft_WithFieldMetadata_PersistsFieldEdit()
    {
        var effectiveFrom = new DateTimeOffset(2026, 03, 31, 0, 0, 0, TimeSpan.Zero);

        var draft = await NewStore().CreateDraftAsync(
            Guid.NewGuid(), "ops.analyst", "EconomicDefinition.Coupon", effectiveFrom, "Corrected coupon.", "fund-1");

        var reloaded = await NewStore().GetAsync(draft.RevisionId);
        reloaded!.FieldPath.Should().Be("EconomicDefinition.Coupon");
        reloaded.FieldEffectiveFrom.Should().Be(effectiveFrom);
        reloaded.FieldJustification.Should().Be("Corrected coupon.");
        reloaded.FundProfileId.Should().Be("fund-1");
        reloaded.WorkflowId.Should().BeNull();
    }
}
