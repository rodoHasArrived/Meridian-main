using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.CorporateActions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Core.Serialization;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster.Workbench;

/// <summary>
/// Security Master review Priority 2 step 2: an identifier change (ticker rename ABC → XYZ) is a
/// governed proposal that an independent operator approves through the workbench maker-checker gate;
/// publish applies it as a primary-identifier rotation that keeps the SecurityId, and the amendment
/// records the corporate action that announced it. The canonical write path is real
/// (<see cref="SecurityMasterService.AmendApprovedRevisionAsync"/> and the F# domain).
/// </summary>
public sealed class IdentifierChangeGovernanceTests
{
    private static readonly Guid TheSecurityId = Guid.Parse("7c2d4e1a-3b5f-4d6c-8e9a-1f2b3c4d5e6f");
    private static readonly Guid CorporateActionId = Guid.Parse("c0a1b2c3-d4e5-4f60-8a71-92b3c4d5e6f7");

    private const string Proposer = "ops.analyst";
    private const string Reviewer = "ops.reviewer";

    [Fact]
    public async Task LifecycleProposalRequiresIndependentReviewAndDirectRetirementIsBlocked()
    {
        var harness = new Harness();
        await harness.ImportAsync(CreateAbc());
        var request = new SecurityLifecycleProposal(TheSecurityId, harness.CurrentVersion, "Retire", "Delisted", Actor: Proposer);
        var staged = await harness.Workbench.ProposeLifecycleAsync(request);
        var submit = () => harness.SubmitAsync(staged.RevisionId, "other", Proposer);
        await submit.Should().ThrowAsync<ArgumentException>().WithMessage("*independent*");
        var retire = () => harness.Canonical.Service.DeactivateAsync(
            new(TheSecurityId, harness.CurrentVersion, DateTimeOffset.UtcNow, "direct", Proposer, null, "Delisted"));
        await retire.Should().ThrowAsync<SecurityMasterWriteRefusedException>().WithMessage("*Independent review*");
        harness.Current.Status.Should().Be(SecurityStatusDto.Active);
    }

    [Theory]
    [InlineData(SecurityIdentifierKind.Isin, "US0378331004", "US0378331005")]
    [InlineData(SecurityIdentifierKind.Cusip, "037833101", "037833100")]
    public void ReplacementRequiresAValidCheckDigitButCanRepairAnInvalidCurrentValue(
        SecurityIdentifierKind kind, string invalid, string valid)
    {
        SecurityMasterIdentifierChange.Validate(kind, valid, invalid, null, "filing", null, "correction")
            .Should().Contain("check digit");
        SecurityMasterIdentifierChange.Validate(kind, invalid, valid, null, "filing", null, "correction")
            .Should().BeNull();
    }

    [Fact]
    public async Task IdentifierChangeCannotTransferAmbiguityToAnExistingOrFutureTicker()
    {
        var harness = new Harness();
        await harness.ImportAsync(CreateAbc());
        var renamedAt = harness.Current.EffectiveFrom.AddMinutes(5);
        var command = AbcToXyz(harness.CurrentVersion, renamedAt);
        var proposed = await harness.Workbench.ProposeIdentifierChangeAsync(command);
        await harness.SubmitAsync(proposed.RevisionId, submitter: Proposer, reviewer: Reviewer);
        await harness.ApproveAsync(proposed.RevisionId, approver: Reviewer);

        harness.ReserveReplacement(renamedAt);
        await FluentActions.Invoking(() => harness.PublishAsync(proposed.RevisionId))
            .Should().ThrowAsync<SecurityMasterPublishFailedException>();
        harness.Current.Identifiers.Should().ContainSingle(id => id.Value == "ABC" && id.ValidTo == null);
        await FluentActions.Invoking(() => harness.Workbench.ProposeIdentifierChangeAsync(command))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*already claims*");

        harness.BindDecision(Reviewer);
        var withdrawal = new DiscardSecurityMasterRevisionRequest(TheSecurityId, proposed.RevisionId, Reviewer, "Exchange re-used XYZ");
        await FluentActions.Invoking(() => harness.Workbench.DiscardRevisionAsync(withdrawal with { Actor = Proposer }))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>();
        (await harness.Workbench.DiscardRevisionAsync(withdrawal)).State.Should().Be(SecurityMasterRevisionStateDto.Rejected);
        (await harness.Revisions.GetAsync(proposed.RevisionId))!.IdentifierWithdrawalReason.Should().Be(withdrawal.Reason);
        await FluentActions.Invoking(() => harness.PublishAsync(proposed.RevisionId))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>();
    }

    [Fact]
    public async Task AnInactiveSourceCannotStageOrApproveARename()
    {
        var harness = new Harness();
        await harness.ImportAsync(CreateAbc());
        var command = AbcToXyz(harness.CurrentVersion, harness.Current.EffectiveFrom.AddMinutes(5));
        var draft = await harness.Workbench.ProposeIdentifierChangeAsync(command);
        await harness.SubmitAsync(draft.RevisionId, Proposer, Reviewer);
        harness.RetireProjection();
        await FluentActions.Invoking(() => harness.ApproveAsync(draft.RevisionId, Reviewer))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Invoking(() => harness.Workbench.ProposeIdentifierChangeAsync(command))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*active security*");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedGateDecisionCanOnlyBeWithdrawnByItsReviewerWhenBlocked(bool retired)
    {
        var harness = new Harness();
        await harness.ImportAsync(CreateAbc());
        var renamedAt = harness.Current.EffectiveFrom.AddMinutes(5);
        var draft = await harness.Workbench.ProposeIdentifierChangeAsync(AbcToXyz(harness.CurrentVersion, renamedAt));
        await harness.SubmitAsync(draft.RevisionId, Proposer, Reviewer);
        // Approval committed in the workflow, but the revision store still has Submitted.
        harness.BindDecision(Reviewer);
        var withdrawal = new DiscardSecurityMasterRevisionRequest(TheSecurityId, draft.RevisionId, Reviewer,
            retired ? "Source retired" : "Replacement now claimed");
        await FluentActions.Invoking(() => harness.Workbench.DiscardRevisionAsync(withdrawal))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>();
        if (retired)
            harness.RetireProjection();
        else
            harness.ReserveReplacement(renamedAt);
        foreach (var invalid in new[] { withdrawal with { Actor = "other" }, withdrawal with { Reason = " " } })
            await FluentActions.Invoking(() => harness.Workbench.DiscardRevisionAsync(invalid))
                .Should().ThrowAsync<SecurityMasterRevisionStateException>();
        (await harness.Revisions.GetAsync(draft.RevisionId))!.State.Should().Be(SecurityMasterRevisionStateDto.Submitted);

        await harness.Workbench.DiscardRevisionAsync(withdrawal);
        var decision = await harness.Revisions.GetAsync(draft.RevisionId);
        decision!.State.Should().Be(SecurityMasterRevisionStateDto.Rejected);
        decision.Actor.Should().Be(Reviewer);
        decision.IdentifierWithdrawalReason.Should().Be(withdrawal.Reason);
        await FluentActions.Invoking(() => harness.PublishAsync(draft.RevisionId))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>();
    }

    [Fact]
    public async Task WithdrawalUsesBoundWorkflowReviewerAfterALegacyHalfApprovalRetry()
    {
        var harness = new Harness();
        await harness.ImportAsync(CreateAbc());
        var command = AbcToXyz(harness.CurrentVersion, harness.Current.EffectiveFrom.AddMinutes(5));
        var draft = await harness.Workbench.ProposeIdentifierChangeAsync(command);
        await harness.SubmitAsync(draft.RevisionId, Proposer, Reviewer);
        await harness.Revisions.TransitionAsync(draft.RevisionId, SecurityMasterRevisionStateDto.Submitted,
            SecurityMasterRevisionStateDto.Approved, "retry.operator");
        harness.BindDecision(Reviewer);
        harness.RetireProjection();
        var withdrawal = new DiscardSecurityMasterRevisionRequest(TheSecurityId, draft.RevisionId, "retry.operator", "Retired");
        await FluentActions.Invoking(() => harness.Workbench.DiscardRevisionAsync(withdrawal))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>();
        await harness.Workbench.DiscardRevisionAsync(withdrawal with { Actor = Reviewer });
        var decision = await harness.Revisions.GetAsync(draft.RevisionId);
        decision!.Actor.Should().Be(Reviewer);
        decision.IdentifierWithdrawalReason.Should().Be("Retired");
    }

    [Fact]
    public async Task ClaimArrivingBeforeApprovalLeavesTheAssignmentSubmittedAndReviewable()
    {
        var harness = new Harness();
        await harness.ImportAsync(CreateAbc());
        var renamedAt = harness.Current.EffectiveFrom.AddMinutes(5);
        var draft = await harness.Workbench.ProposeIdentifierChangeAsync(AbcToXyz(harness.CurrentVersion, renamedAt));
        await harness.SubmitAsync(draft.RevisionId, Proposer, Reviewer);
        harness.ReserveReplacement(renamedAt);
        await FluentActions.Invoking(() => harness.ApproveAsync(draft.RevisionId, Reviewer))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*already claims*");
        (await harness.Revisions.GetAsync(draft.RevisionId))!.State.Should().Be(SecurityMasterRevisionStateDto.Submitted);
    }

    [Fact]
    public async Task CannotWithdrawAnIdentifierChangeAlreadyAppliedByTheFirstPublicationAttempt()
    {
        var harness = new Harness();
        await harness.ImportAsync(CreateAbc());
        var renamedAt = harness.Current.EffectiveFrom.AddMinutes(5);
        var draft = await harness.Workbench.ProposeIdentifierChangeAsync(AbcToXyz(harness.CurrentVersion, renamedAt));
        await harness.SubmitAsync(draft.RevisionId, Proposer, Reviewer);
        await harness.ApproveAsync(draft.RevisionId, Reviewer);
        await harness.ChangeHandler.HandleAsync(PublishedEvent(draft.RevisionId));
        harness.ReserveReplacement(renamedAt);
        harness.BindDecision(Reviewer);
        await FluentActions.Invoking(() => harness.Workbench.DiscardRevisionAsync(
            new(TheSecurityId, draft.RevisionId, Reviewer, "Late conflict")))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>();
        await harness.PublishAsync(draft.RevisionId);
        harness.Current.Identifiers.Should().ContainSingle(i => i.Value == "XYZ");
    }

    [Fact]
    public async Task ApprovedIdentifierChange_RotatesThePrimaryTicker_AndKeepsTheSecurityId()
    {
        var harness = new Harness();
        await harness.ImportAsync(CreateAbc());
        var renamedAt = harness.Current.EffectiveFrom.AddMinutes(5);

        var proposed = await harness.Workbench.ProposeIdentifierChangeAsync(AbcToXyz(harness.CurrentVersion, renamedAt));
        proposed.State.Should().Be(SecurityMasterRevisionStateDto.Draft);
        harness.Current.Identifiers.Should().ContainSingle(i => i.Value == "ABC" && i.ValidTo == null,
            "nothing changes until the proposal is approved and published");

        await harness.SubmitAsync(proposed.RevisionId, submitter: Proposer, reviewer: Reviewer);
        await harness.ApproveAsync(proposed.RevisionId, approver: Reviewer);
        var versionBeforePublish = harness.CurrentVersion;
        var published = await harness.PublishAsync(proposed.RevisionId);

        published.CanonicalMerge!.Outcome.Should().Be(SecurityMasterCanonicalMergeOutcomeKind.Merged);
        harness.Current.SecurityId.Should().Be(TheSecurityId);
        harness.Current.Version.Should().Be(versionBeforePublish + 1, "publication is one canonical amendment");
        var abc = harness.Current.Identifiers.Single(i => i.Value == "ABC");
        abc.ValidTo.Should().Be(renamedAt);
        var xyz = harness.Current.Identifiers.Single(i => i.Value == "XYZ");
        xyz.IsPrimary.Should().BeTrue("the replacement inherits primacy");
        xyz.ValidFrom.Should().Be(renamedAt);
        xyz.ValidTo.Should().BeNull();

        (await harness.Resolver.ResolveAsync(new ResolveSecurityRequest(SecurityIdentifierKind.Ticker, "ABC", null, renamedAt.AddSeconds(-1))))
            .Should().Be(TheSecurityId);
        (await harness.Resolver.ResolveAsync(new ResolveSecurityRequest(SecurityIdentifierKind.Ticker, "XYZ", null, renamedAt.AddSeconds(1))))
            .Should().Be(TheSecurityId);
        (await harness.Resolver.ResolveAsync(new ResolveSecurityRequest(SecurityIdentifierKind.Ticker, "XYZ", null, renamedAt.AddSeconds(-1))))
            .Should().BeNull();

        var amendment = harness.Appended.Last();
        amendment.Actor.Should().Be("ops.publisher");
        (amendment.Metadata.GetRawText() + amendment.Payload.GetRawText()).Should().Contain(CorporateActionId.ToString("D"), "history shows the corporate-action case");
    }

    [Fact]
    public async Task TickerAndCusipChanges_FromOneCorporateAction_BothPublish()
    {
        // Both identifiers change at the same instant; the second amend must not be refused because
        // the first already closed the primary ticker there.
        var harness = new Harness();
        await harness.ImportAsync(CreateAbc());
        var action = SymbolChange("ABC", "XYZ") with
        {
            Payload = JsonSerializer.SerializeToElement(new Dictionary<string, string>
            {
                [CorporateActionPayloads.SourceSymbol] = "ABC",
                [CorporateActionPayloads.SuccessorSymbol] = "XYZ",
                [CorporateActionPayloads.SourceCusip] = "037833100",
                [CorporateActionPayloads.SuccessorCusip] = "594918104"
            })
        };

        var routes = await harness.Router.RouteAsync(action, Proposer);

        routes.Should().HaveCount(2).And.OnlyContain(route => route.Outcome == CorporateActionIdentifierChangeRouteOutcome.Proposed);
        // The publish gate requires every staged revision for the security to be approved first.
        foreach (var route in routes)
        {
            await harness.SubmitAsync(route.RevisionId!.Value, submitter: Proposer, reviewer: Reviewer);
            await harness.ApproveAsync(route.RevisionId.Value, approver: Reviewer);
        }

        foreach (var route in routes)
        {
            (await harness.PublishAsync(route.RevisionId!.Value)).CanonicalMerge!.Outcome
                .Should().Be(SecurityMasterCanonicalMergeOutcomeKind.Merged);
        }

        var changedAt = new DateTimeOffset(action.ExDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        harness.Current.Identifiers.Single(i => i.Value == "XYZ").ValidFrom.Should().Be(changedAt);
        harness.Current.Identifiers.Single(i => i.Value == "594918104").ValidFrom.Should().Be(changedAt);
        harness.Current.Identifiers.Single(i => i.Value == "037833100").ValidTo.Should().Be(changedAt);
        harness.Current.Identifiers.Where(i => i.IsPrimary && i.ValidTo == null).Select(i => i.Value)
            .Should().Equal("XYZ");
    }

    [Fact]
    public async Task ChangeToAValueTheSecurityAlreadyCarries_IsRefusedAtProposal()
    {
        // XYZ is already on the security (for example a non-primary historical window), so publishing
        // ABC -> XYZ could not be a clean rotation; the proposal is refused before review.
        var harness = new Harness();
        var create = CreateAbc();
        await harness.ImportAsync(create with
        {
            Identifiers = [.. create.Identifiers, new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "XYZ", false, DateTimeOffset.UtcNow)]
        });

        await harness.Workbench
            .Invoking(s => s.ProposeIdentifierChangeAsync(AbcToXyz(harness.CurrentVersion, harness.Current.EffectiveFrom.AddMinutes(5))))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*already carries*");
        (await harness.Router.RouteAsync(SymbolChange("ABC", "XYZ"), Proposer)).Single().Outcome
            .Should().Be(CorporateActionIdentifierChangeRouteOutcome.Refused);
        (await harness.Revisions.ListBySecurityAsync(TheSecurityId)).Should().BeEmpty();
    }

    [Fact]
    public async Task BackdatedChangeOfAnIdentifierThatAlreadyEnds_IsRefused()
    {
        // ABC -> XYZ is published at T2; a later proposal ABC -> DEF at T1 < T2 would open DEF beside XYZ.
        var harness = new Harness();
        await harness.ImportAsync(CreateAbc());
        var t2 = harness.Current.EffectiveFrom.AddMinutes(10);
        var first = await harness.Workbench.ProposeIdentifierChangeAsync(AbcToXyz(harness.CurrentVersion, t2));
        await harness.SubmitAsync(first.RevisionId, submitter: Proposer, reviewer: Reviewer);
        await harness.ApproveAsync(first.RevisionId, approver: Reviewer);
        await harness.PublishAsync(first.RevisionId);

        await harness.Workbench
            .Invoking(s => s.ProposeIdentifierChangeAsync(AbcToXyz(harness.CurrentVersion, t2.AddMinutes(-5)) with { NewValue = "DEF" }))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*already ends*");
    }

    [Fact]
    public async Task UnapprovedProposal_CannotPublish()
    {
        var harness = new Harness();
        await harness.ImportAsync(CreateAbc());
        var proposed = await harness.Workbench.ProposeIdentifierChangeAsync(
            AbcToXyz(harness.CurrentVersion, harness.Current.EffectiveFrom.AddMinutes(5)));

        await harness.Invoking(h => h.PublishAsync(proposed.RevisionId))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>();
        harness.Current.Identifiers.Should().NotContain(i => i.Value == "XYZ");
    }

    [Fact]
    public async Task Proposer_CannotApproveTheirOwnIdentifierChange()
    {
        var harness = new Harness();
        await harness.ImportAsync(CreateAbc());
        var proposed = await harness.Workbench.ProposeIdentifierChangeAsync(
            AbcToXyz(harness.CurrentVersion, harness.Current.EffectiveFrom.AddMinutes(5)));

        await harness.SubmitAsync(proposed.RevisionId, submitter: "ops.colleague", reviewer: Reviewer);
        await harness.Invoking(h => h.ApproveAsync(proposed.RevisionId, approver: Proposer))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Theory]
    [InlineData("ABC", "XYZ", null, false, "Exchange notice")]
    [InlineData("ABC", "abc", "evidence-vault://n", false, "Exchange notice")]
    [InlineData("ABC", "XYZ", "evidence-vault://n", false, " ")]
    [InlineData("QQQ", "XYZ", "evidence-vault://n", false, "Exchange notice")]
    public async Task InvalidProposal_IsRefused(string oldValue, string newValue, string? evidence, bool withCorporateAction, string justification)
    {
        var harness = new Harness();
        await harness.ImportAsync(CreateAbc());

        await harness.Workbench
            .Invoking(s => s.ProposeIdentifierChangeAsync(
                AbcToXyz(harness.CurrentVersion, harness.Current.EffectiveFrom.AddMinutes(5)) with
                {
                    OldValue = oldValue,
                    NewValue = newValue,
                    EvidenceReference = evidence,
                    CorporateActionId = withCorporateAction ? CorporateActionId : null,
                    Justification = justification
                }))
            .Should().ThrowAsync<ArgumentException>();
        (await harness.Revisions.ListBySecurityAsync(TheSecurityId)).Should().BeEmpty();
    }

    [Fact]
    public async Task FieldEditRoute_RefusesTheReservedIdentifierChangePath()
    {
        var harness = new Harness();
        await harness.ImportAsync(CreateAbc());

        await harness.Workbench
            .Invoking(s => s.UpdateSecurityFieldAsync(new UpdateSecurityFieldRequest(
                TheSecurityId, harness.CurrentVersion, " Identifiers.Change ", "{}",
                DateTimeOffset.UtcNow, Proposer, "Sneak a rename past the proposal checks.")))
            .Should().ThrowAsync<ArgumentException>();
        (await harness.Revisions.ListBySecurityAsync(TheSecurityId)).Should().BeEmpty();
    }

    [Fact]
    public async Task RetriedPublication_IsIdempotent()
    {
        var harness = new Harness();
        await harness.ImportAsync(CreateAbc());
        var proposed = await harness.Workbench.ProposeIdentifierChangeAsync(
            AbcToXyz(harness.CurrentVersion, harness.Current.EffectiveFrom.AddMinutes(5)));
        await harness.SubmitAsync(proposed.RevisionId, submitter: Proposer, reviewer: Reviewer);
        await harness.ApproveAsync(proposed.RevisionId, approver: Reviewer);
        await harness.PublishAsync(proposed.RevisionId);
        var appendedAfterPublish = harness.Appended.Count;

        await harness.ChangeHandler.HandleAsync(PublishedEvent(proposed.RevisionId));

        harness.ChangeHandler.TakeOutcome(proposed.RevisionId)!.Outcome
            .Should().Be(SecurityMasterCanonicalMergeOutcomeKind.AlreadyCanonical);
        harness.Appended.Should().HaveCount(appendedAfterPublish);
    }

    [Fact]
    public async Task AcceptedSymbolChange_OpensAProposal_ThatAnIndependentOperatorPublishes()
    {
        var harness = new Harness();
        await harness.ImportAsync(CreateAbc());
        var action = SymbolChange(sourceSymbol: "ABC", successorSymbol: "XYZ");

        var routes = await harness.Router.RouteAsync(action, Proposer);

        var route = routes.Should().ContainSingle().Subject;
        route.Outcome.Should().Be(CorporateActionIdentifierChangeRouteOutcome.Proposed);
        route.Kind.Should().Be(SecurityIdentifierKind.Ticker);
        harness.Current.Identifiers.Should().NotContain(i => i.Value == "XYZ", "routing only proposes");

        (await harness.Router.RouteAsync(action, Proposer)).Should().ContainSingle()
            .Which.Outcome.Should().Be(CorporateActionIdentifierChangeRouteOutcome.AlreadyProposed, "a replayed acceptance reuses the proposal");
        (await harness.Revisions.ListBySecurityAsync(TheSecurityId)).Should().ContainSingle();

        var revisionId = route.RevisionId!.Value;
        await harness.SubmitAsync(revisionId, submitter: Proposer, reviewer: Reviewer);
        await harness.Invoking(h => h.ApproveAsync(revisionId, approver: Proposer))
            .Should().ThrowAsync<ArgumentException>("the operator who accepted the corporate action proposed the change");
        await harness.ApproveAsync(revisionId, approver: Reviewer);
        await harness.PublishAsync(revisionId);

        var renamedAt = new DateTimeOffset(action.ExDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        harness.Current.SecurityId.Should().Be(TheSecurityId);
        harness.Current.Identifiers.Single(i => i.Value == "XYZ").ValidFrom.Should().Be(renamedAt);
        harness.Current.Identifiers.Single(i => i.Value == "ABC").ValidTo.Should().Be(renamedAt);
        (await harness.Router.RouteAsync(action, Proposer)).Should().ContainSingle()
            .Which.Outcome.Should().Be(CorporateActionIdentifierChangeRouteOutcome.AlreadyProposed);
    }

    [Fact]
    public async Task SymbolChange_WithoutTheOldSymbol_ChangesTheTickerInForce()
    {
        var harness = new Harness();
        await harness.ImportAsync(CreateAbc());

        var route = (await harness.Router.RouteAsync(SymbolChange(sourceSymbol: null, successorSymbol: "XYZ"), Proposer)).Single();

        route.Outcome.Should().Be(CorporateActionIdentifierChangeRouteOutcome.Proposed);
        route.OldValue.Should().Be("ABC");
    }

    [Fact]
    public async Task SymbolChange_NamingAnotherTicker_IsReportedNotThrown()
    {
        var harness = new Harness();
        await harness.ImportAsync(CreateAbc());

        var route = (await harness.Router.RouteAsync(SymbolChange(sourceSymbol: "QQQ", successorSymbol: "XYZ"), Proposer)).Single();

        route.Outcome.Should().Be(CorporateActionIdentifierChangeRouteOutcome.Refused);
        route.Detail.Should().Contain("QQQ");
        (await harness.Revisions.ListBySecurityAsync(TheSecurityId)).Should().BeEmpty();
    }

    [Fact]
    public void ChangesToASuccessorSecurity_CancelledActions_AndOtherEvents_AreNotRouted()
    {
        CorporateActionIdentifierChangeRouter.IsRoutable(SymbolChange("ABC", "XYZ")).Should().BeTrue();
        CorporateActionIdentifierChangeRouter.IsRoutable(SymbolChange("ABC", "XYZ") with { NewSecurityId = Guid.NewGuid() })
            .Should().BeFalse("a successor security is an exchange, handled by the accounting projection");
        CorporateActionIdentifierChangeRouter.IsRoutable(SymbolChange("ABC", "XYZ") with { LifecycleState = CorporateActionLifecycleStates.Cancelled })
            .Should().BeFalse();
        CorporateActionIdentifierChangeRouter.IsRoutable(SymbolChange("ABC", "XYZ") with { EventType = CorporateActionEventTypes.Dividend })
            .Should().BeFalse();
        CorporateActionIdentifierChangeRouter.IsRoutable(SymbolChange("ABC", successorSymbol: null)).Should().BeFalse();
    }

    private static CorporateActionDto SymbolChange(string? sourceSymbol, string? successorSymbol)
    {
        var payload = new Dictionary<string, string?>();
        if (sourceSymbol is not null)
        {
            payload[CorporateActionPayloads.SourceSymbol] = sourceSymbol;
        }

        if (successorSymbol is not null)
        {
            payload[CorporateActionPayloads.SuccessorSymbol] = successorSymbol;
        }

        return new CorporateActionDto(
            CorpActId: CorporateActionId,
            SecurityId: TheSecurityId,
            EventType: CorporateActionEventTypes.SymbolChange,
            ExDate: DateOnly.FromDateTime(DateTime.UtcNow.AddDays(2)),
            PayDate: null,
            DividendPerShare: null,
            Currency: null,
            SplitRatio: null,
            NewSecurityId: null,
            DistributionRatio: null,
            AcquirerSecurityId: null,
            ExchangeRatio: null,
            SubscriptionPricePerShare: null,
            RightsPerShare: null,
            LifecycleState: CorporateActionLifecycleStates.Confirmed,
            Payload: JsonSerializer.SerializeToElement(payload));
    }

    private static ProposeSecurityIdentifierChangeRequest AbcToXyz(long expectedVersion, DateTimeOffset effectiveAt)
        => new(
            SecurityId: TheSecurityId,
            ExpectedVersion: expectedVersion,
            Kind: SecurityIdentifierKind.Ticker,
            OldValue: "ABC",
            NewValue: "XYZ",
            Provider: null,
            EffectiveAt: effectiveAt,
            EvidenceReference: null,
            CorporateActionId: CorporateActionId,
            Justification: "Exchange symbol-change notice: ABC trades as XYZ.",
            Actor: Proposer);

    private static CreateSecurityRequest CreateAbc()
        => new(
            TheSecurityId,
            "Equity",
            JsonSerializer.SerializeToElement(new { displayName = "Alpha Bravo Corp", currency = "USD" }),
            JsonSerializer.SerializeToElement(new { shareClass = "Common" }),
            [
                new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "ABC", true, DateTimeOffset.UtcNow),
                new SecurityIdentifierDto(SecurityIdentifierKind.Cusip, "037833100", false, DateTimeOffset.UtcNow)
            ],
            DateTimeOffset.UtcNow,
            "vendor-file",
            "someone-else",
            "row-1",
            "bulk import");

    private static SecurityMasterRevisionPublishedEvent PublishedEvent(Guid revisionId)
        => new(
            SecurityId: TheSecurityId,
            RevisionId: revisionId,
            Version: 0,
            EffectiveFrom: DateTimeOffset.UtcNow,
            ChangedFields: [SecurityMasterIdentifierChange.FieldPath],
            DownstreamImpact: new SecurityMasterDownstreamImpactDto(
                FundProfileId: null, IsScoped: false, Severity: SecurityMasterImpactSeverity.None, Summary: "n/a",
                PortfolioExposureSummary: string.Empty, LedgerExposureSummary: string.Empty,
                ReconciliationExposureSummary: string.Empty, ReportPackExposureSummary: string.Empty,
                MatchedRunCount: 0, PortfolioExposureCount: 0, LedgerExposureCount: 0,
                ReconciliationExposureCount: 0, ReportPackExposureCount: 0, Links: []),
            AffectedLedgerBookIds: [],
            Actor: "ops.publisher",
            CorrelationId: null);

    private sealed class Harness
    {
        private readonly ISecurityMasterStore _store = Substitute.For<ISecurityMasterStore>();
        private readonly IOperationsContinuityWorkflowService _workflow = Substitute.For<IOperationsContinuityWorkflowService>();
        private readonly Guid _workflowId = Guid.NewGuid();

        public Harness()
        {
            // Governance on: operator-direct amendments are refused, so publication is the only way in.
            var options = new MutableWorkbenchOptionsMonitor(new SecurityMasterWorkbenchOptions { RequireGovernedTermAmendments = true });
            Canonical = new CanonicalAmendHarness(
                _store,
                governedTermAmendmentPolicy: new GovernedTermAmendmentPolicy(GovernanceRequirementsFor.NonProduction(options)),
                revisionStore: Revisions);

            _store.GetProjectionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns(call => Canonical.Upserted.LastOrDefault(p => p.SecurityId == call.ArgAt<Guid>(0)));
            _store.GetByIdentifierAsync(
                    Arg.Any<SecurityIdentifierKind>(), Arg.Any<string>(), Arg.Any<string?>(),
                    Arg.Any<DateTimeOffset>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(call => FindByIdentifier(
                    call.ArgAt<SecurityIdentifierKind>(0), call.ArgAt<string>(1), call.ArgAt<string?>(2), call.ArgAt<DateTimeOffset>(3)));
            // The resolver's canonical path reads identity claims (review P1); answer it from the same lookup.
            _store.FindIdentityClaimsAsync(
                    Arg.Any<SecurityIdentifierKind>(), Arg.Any<string>(), Arg.Any<string?>(),
                    Arg.Any<DateTimeOffset>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(call => FindByIdentifier(
                        call.ArgAt<SecurityIdentifierKind>(0), call.ArgAt<string>(1), call.ArgAt<string?>(2), call.ArgAt<DateTimeOffset>(3)) is { } record
                    ? (IReadOnlyList<SecurityIdentityClaim>)[new SecurityIdentityClaim(record.SecurityId, record.Status == SecurityStatusDto.Active)]
                    : Array.Empty<SecurityIdentityClaim>());

            var workbenchEvents = Substitute.For<ISecurityMasterEventStore>();
            workbenchEvents.LoadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns(_ => Canonical.Upserted.Count == 0
                    ? Array.Empty<SecurityMasterEventEnvelope>()
                    : (IReadOnlyList<SecurityMasterEventEnvelope>)[new SecurityMasterEventEnvelope(CurrentVersion, TheSecurityId, CurrentVersion, "seed",
                        DateTimeOffset.UnixEpoch, "seed", null, null, default, default)]);

            _workflow.SubmitForApprovalAsync(_workflowId, Arg.Any<OperationsSubmitApprovalRequestDto>(), Arg.Any<CancellationToken>())
                .Returns(new OperationsTransitionResultDto(true, null, null, null, [], [], 1));
            _workflow.ApproveWorkflowAsync(_workflowId, Arg.Any<OperationsApprovalDecisionRequestDto>(), Arg.Any<CancellationToken>())
                .Returns(new OperationsTransitionResultDto(true, null, null, null, [], [], 2));

            var restatement = Substitute.For<IPeriodAwareRestatementResolver>();
            restatement.ResolveAsync(Arg.Any<SecurityMasterRevisionPublishedEvent>(), Arg.Any<CancellationToken>())
                .Returns(new SecurityMasterRestatementDecision(RestatementRequired: false, Candidates: []));
            var affectedBooks = Substitute.For<IAffectedLedgerBookResolver>();
            affectedBooks.ResolveAsync(Arg.Any<SecurityMasterDownstreamImpactDto>(), Arg.Any<CancellationToken>())
                .Returns((IReadOnlyList<Guid>)[]);
            affectedBooks.ResolveForSecurityAsync(Arg.Any<Guid>(), Arg.Any<SecurityMasterDownstreamImpactDto>(), Arg.Any<CancellationToken>())
                .Returns((IReadOnlyList<Guid>)[]);

            ChangeHandler = new ApprovedIdentifierChangeHandler(
                Revisions, NullLogger<ApprovedIdentifierChangeHandler>.Instance, _store, Canonical.Service);
            var mergeHandler = new ApprovedFieldEditCanonicalMergeHandler(
                Revisions, NullLogger<ApprovedFieldEditCanonicalMergeHandler>.Instance, _store, Canonical.Service);

            Workbench = new SecurityMasterWorkbenchCommandService(
                workbenchEvents,
                Overrides,
                Substitute.For<ISecurityMasterConflictAuthorityPolicy>(),
                Substitute.For<ISecurityMasterConflictService>(),
                Substitute.For<ISecurityMasterWorkbenchQueryService>(),
                _workflow,
                Revisions,
                restatement,
                affectedBooks,
                [mergeHandler, ChangeHandler],
                NullLogger<SecurityMasterWorkbenchCommandService>.Instance,
                projectionStore: _store);

            Router = new CorporateActionIdentifierChangeRouter(
                Workbench, Revisions, _store, NullLogger<CorporateActionIdentifierChangeRouter>.Instance);

            var resolver = new SecurityResolver(_store);
            Resolver = resolver;
            Timeline = new SecurityMasterHistoricalSymbolTimelineResolver(
                resolver, _store, NullLogger<SecurityMasterHistoricalSymbolTimelineResolver>.Instance);
        }

        public InMemorySecurityMasterRevisionStore Revisions { get; } = new();

        public IOperatorOverridesStore Overrides { get; } = Substitute.For<IOperatorOverridesStore>();

        public CanonicalAmendHarness Canonical { get; }

        public ApprovedIdentifierChangeHandler ChangeHandler { get; }

        public SecurityMasterWorkbenchCommandService Workbench { get; }

        public CorporateActionIdentifierChangeRouter Router { get; }

        public ISecurityResolver Resolver { get; }

        public SecurityMasterHistoricalSymbolTimelineResolver Timeline { get; }

        public SecurityProjectionRecord Current => Canonical.Upserted.Last(p => p.SecurityId == TheSecurityId);

        public long CurrentVersion => Current.Version;

        public void RetireProjection() => _store.GetProjectionAsync(TheSecurityId, Arg.Any<CancellationToken>())
            .Returns(Current with { Status = SecurityStatusDto.Inactive });

        public void BindDecision(string reviewer)
        {
            var now = DateTimeOffset.UtcNow;
            _workflow.GetAsync(_workflowId, Arg.Any<CancellationToken>()).Returns(new OperationsContinuityWorkflowDto(
                _workflowId, Guid.NewGuid(), "2026-12", null, "custodian", now, now, 2,
                OperationsWorkflowStatusDto.ApprovalPending, OperationsBrokerIntakeStateDto.Complete,
                OperationsSecurityMasterStateDto.Complete, OperationsLedgerPostingStateDto.Complete,
                OperationsReconciliationStateDto.Complete, OperationsApprovalStateDto.Approved, [], [], [], null,
                [new OperationsApprovalDto("decision", OperationsApprovalStateDto.Approved, Proposer,
                    reviewer, "Exchange confirms", now, now, [])],
                new OperationsReportPackReadinessDto(true, "rp", null, []), [], [], [], []));
        }

        public void ReserveReplacement(DateTimeOffset from)
        {
            _store.FindTickerOwnersAsync("XYZ", from, DateTimeOffset.MaxValue, Arg.Any<CancellationToken>())
                .Returns((IReadOnlyList<SecurityIdentityClaim>)[new(Guid.NewGuid(), true)]);
        }

        public List<SecurityMasterEventEnvelope> Appended => Canonical.Appended;

        public async Task ImportAsync(CreateSecurityRequest request)
        {
            var import = new SecurityMasterImportService(
                Canonical.Service, new SecurityMasterCsvParser(), NullLogger<SecurityMasterImportService>.Instance);
            var file = JsonSerializer.Serialize(
                new List<CreateSecurityRequest> { request }, SecurityMasterJsonContext.Default.ListCreateSecurityRequest);

            var result = await import.ImportAsync(file, ".json", "ops.importer");

            result.Imported.Should().Be(1, string.Join("; ", result.Errors));
        }

        public Task SubmitAsync(Guid revisionId, string submitter, string reviewer)
            => Workbench.SubmitForApprovalAsync(new SubmitSecurityMasterRevisionRequest(
                TheSecurityId, revisionId, submitter, "Identifier change for review.",
                WorkflowId: _workflowId, ExpectedWorkflowVersion: 0, Reviewer: reviewer));

        public Task ApproveAsync(Guid revisionId, string approver)
            => Workbench.ApproveRevisionAsync(new ApproveSecurityMasterRevisionRequest(
                TheSecurityId, revisionId, _workflowId, 1, approver, approver,
                "Matches the exchange symbol-change notice.", "rp-sm"));

        public Task<SecurityMasterPublishResultDto> PublishAsync(Guid revisionId)
            => Workbench.PublishRevisionAsync(new PublishSecurityMasterRevisionRequest(
                TheSecurityId, revisionId, "ops.publisher", Reviewer));

        private SecurityProjectionRecord? FindByIdentifier(
            SecurityIdentifierKind kind, string value, string? provider, DateTimeOffset asOf)
        {
            var normalizedValue = SecurityIdentifierNormalizer.NormalizeValue(kind, value);
            var normalizedProvider = SecurityIdentifierNormalizer.NormalizeProvider(provider);
            return Canonical.Upserted
                .GroupBy(static p => p.SecurityId)
                .Select(static g => g.Last())
                .FirstOrDefault(p => p.Identifiers.Any(i =>
                    i.Kind == kind
                    && SecurityIdentifierNormalizer.NormalizeValue(i.Kind, i.Value) == normalizedValue
                    && SecurityIdentifierNormalizer.NormalizeProvider(i.Provider) == normalizedProvider
                    && i.ValidFrom <= asOf
                    && (i.ValidTo is null || i.ValidTo > asOf)));
        }
    }
}
