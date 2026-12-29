using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Core.Serialization;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster.Workbench;

/// <summary>
/// Security Master review Priority 3: a new security is staged as a governed creation draft, validated
/// as the create would validate it, approved by an independent operator under the Institutional profile,
/// and created on publish through the real canonical write path.
/// </summary>
public sealed class SecurityCreationGovernanceTests
{
    private static readonly Guid TheSecurityId = Guid.Parse("5b1e2f3a-4c5d-4e6f-8a9b-0c1d2e3f4a5b");

    private const string Proposer = "ops.analyst";
    private const string Reviewer = "ops.reviewer";

    [Fact]
    public async Task ApprovedCreationDraft_CreatesTheSecurityOnPublish_UnderTheInstitutionalProfile()
    {
        var harness = new Harness();
        harness.Governance.Current.Profile.Should().Be(SecurityMasterGovernanceProfile.Institutional);

        var proposed = await harness.Workbench.ProposeSecurityCreationAsync(Proposal());

        proposed.SecurityId.Should().Be(TheSecurityId);
        proposed.State.Should().Be(SecurityMasterRevisionStateDto.Draft);
        harness.Canonical.Upserted.Should().BeEmpty("nothing is created until the draft is approved and published");

        await harness.SubmitAsync(proposed.RevisionId, submitter: Proposer, reviewer: Reviewer);
        await harness.ApproveAsync(proposed.RevisionId, approver: Reviewer);
        var published = await harness.PublishAsync(proposed.RevisionId);

        published.CanonicalMerge!.Outcome.Should().Be(SecurityMasterCanonicalMergeOutcomeKind.Merged);
        harness.Current.SecurityId.Should().Be(TheSecurityId);
        harness.Current.Identifiers.Should().ContainSingle(identifier => identifier.Value == "NEWCO" && identifier.IsPrimary);
        harness.Appended.Should().ContainSingle(evt => evt.EventType == "SecurityCreated")
            .Which.Actor.Should().Be("ops.publisher");
        (await harness.Revisions.GetAsync(proposed.RevisionId))!.State.Should().Be(SecurityMasterRevisionStateDto.Published);
    }

    [Fact]
    public async Task Proposer_CannotReviewOrApproveTheirOwnCreation()
    {
        var harness = new Harness();
        var proposed = await harness.Workbench.ProposeSecurityCreationAsync(Proposal());

        await harness.Invoking(h => h.SubmitAsync(proposed.RevisionId, submitter: Proposer, reviewer: Proposer))
            .Should().ThrowAsync<ArgumentException>();
        await harness.SubmitAsync(proposed.RevisionId, submitter: Proposer, reviewer: Reviewer);
        await harness.Invoking(h => h.ApproveAsync(proposed.RevisionId, approver: Proposer))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task UnapprovedCreation_CannotPublish()
    {
        var harness = new Harness();
        var proposed = await harness.Workbench.ProposeSecurityCreationAsync(Proposal());

        await harness.Invoking(h => h.PublishAsync(proposed.RevisionId))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>();
        harness.Canonical.Upserted.Should().BeEmpty();
    }

    [Fact]
    public async Task TermsTheCreateWouldRefuse_AreRefusedAtProposal()
    {
        // No primary identifier: the domain refuses the create, so no draft is staged for review.
        var harness = new Harness();
        var proposal = Proposal();

        await harness.Workbench
            .Invoking(s => s.ProposeSecurityCreationAsync(proposal with
            {
                Security = proposal.Security with
                {
                    Identifiers = [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "NEWCO", false, DateTimeOffset.UtcNow)]
                }
            }))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*primary*");
        (await harness.Revisions.ListBySecurityAsync(TheSecurityId)).Should().BeEmpty();
    }

    [Fact]
    public async Task ARefusedProposal_NamesTheFieldEachReasonConcerns()
    {
        var harness = new Harness();
        var proposal = Proposal();
        var bill = proposal with
        {
            Security = proposal.Security with
            {
                AssetClass = "TreasuryBill",
                CommonTerms = JsonSerializer.SerializeToElement(new { displayName = " ", currency = "USD" }),
                AssetSpecificTerms = JsonSerializer.SerializeToElement(new { maturity = "2027-06-24", auctionDate = "2027-07-01", discountRate = -0.01m })
            }
        };

        var refusal = (await harness.Workbench.Invoking(s => s.ProposeSecurityCreationAsync(bill))
            .Should().ThrowAsync<SecurityCreationRefusedException>()).Which;

        refusal.Message.Should().StartWith("Security creation refused: [", "existing callers still read one message");
        refusal.Issues.Should().Contain(issue => issue.Code == "display_name_required" && issue.AffectedFields.Contains("displayName"));
        refusal.Issues.Should().Contain(issue => issue.Code == "treasury_bill_auction_date_invalid"
            && issue.AffectedFields.Contains("assetSpecificTerms.auctionDate"));
        refusal.Issues.Should().Contain(issue => issue.Code == "treasury_bill_discount_rate_invalid"
            && issue.AffectedFields.SequenceEqual(new[] { "assetSpecificTerms.discountRate" }));
        refusal.Issues.Should().OnlyContain(issue => !string.IsNullOrWhiteSpace(issue.SuggestedAction));

        var justification = (await harness.Workbench.Invoking(s => s.ProposeSecurityCreationAsync(proposal with { Justification = " " }))
            .Should().ThrowAsync<SecurityCreationRefusedException>()).Which.Issues.Should().ContainSingle().Subject;
        justification.AffectedFields.Should().Equal("justification");
    }

    [Fact]
    public async Task AnIdentifierAnotherSecurityOrOpenDraftCarries_IsRefusedBeforeStaging()
    {
        static ProposeSecurityCreationRequest Another(ProposeSecurityCreationRequest proposal, SecurityIdentifierDto isin) => proposal with
        {
            Security = proposal.Security with
            {
                SecurityId = Guid.NewGuid(),
                Identifiers = [new SecurityIdentifierDto(SecurityIdentifierKind.InternalCode, "NEWCO-2", true, DateTimeOffset.UtcNow), isin]
            }
        };
        var harness = new Harness();
        var isin = new SecurityIdentifierDto(SecurityIdentifierKind.Isin, "US0378331005", false, DateTimeOffset.UtcNow);
        var proposal = Proposal();
        proposal = proposal with { Security = proposal.Security with { Identifiers = [.. proposal.Security.Identifiers, isin] } };
        var first = await harness.Workbench.ProposeSecurityCreationAsync(proposal);

        // Written differently and from another feed: it is still the same ISIN.
        var duplicate = Another(proposal, isin with { Value = " us0378331005 ", Provider = "another-feed" });
        await harness.Workbench.Invoking(s => s.ProposeSecurityCreationAsync(duplicate))
            .Should().ThrowAsync<ArgumentException>().WithMessage($"*open creation revision '{first.RevisionId:D}'*");

        await harness.SubmitAsync(first.RevisionId, submitter: Proposer, reviewer: Reviewer);
        await harness.ApproveAsync(first.RevisionId, approver: Reviewer);
        await harness.PublishAsync(first.RevisionId);

        await harness.Workbench.Invoking(s => s.ProposeSecurityCreationAsync(duplicate))
            .Should().ThrowAsync<ArgumentException>().WithMessage($"*already belongs to security '{TheSecurityId:D}'*");
        (await harness.Revisions.ListBySecurityAsync(duplicate.Security.SecurityId)).Should().BeEmpty("nothing was staged");
    }

    [Fact]
    public async Task Creation_ChecksForDuplicateDraftsBeyondTheFirstThousandOpenRevisions()
    {
        var harness = new Harness();
        for (var i = 0; i < 1_000; i++)
            await harness.Revisions.CreateDraftAsync(Guid.NewGuid(), Proposer);

        var proposal = Proposal();
        var first = await harness.Workbench.ProposeSecurityCreationAsync(proposal);
        var other = proposal with { Security = proposal.Security with { SecurityId = Guid.NewGuid() } };

        await harness.Workbench.Invoking(s => s.ProposeSecurityCreationAsync(other))
            .Should().ThrowAsync<ArgumentException>().WithMessage($"*open creation revision '{first.RevisionId:D}'*");
        (await harness.Revisions.ListBySecurityAsync(other.Security.SecurityId)).Should().BeEmpty();
    }

    [Fact]
    public async Task ExistingSecurity_AJustificationlessProposal_AndTheFieldEditRoute_AreRefused()
    {
        var harness = new Harness();
        var proposed = await harness.Workbench.ProposeSecurityCreationAsync(Proposal());
        await harness.SubmitAsync(proposed.RevisionId, submitter: Proposer, reviewer: Reviewer);
        await harness.ApproveAsync(proposed.RevisionId, approver: Reviewer);
        await harness.PublishAsync(proposed.RevisionId);

        await harness.Workbench.Invoking(s => s.ProposeSecurityCreationAsync(Proposal()))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*already exists*");
        await harness.Workbench.Invoking(s => s.ProposeSecurityCreationAsync(Proposal() with { Justification = " " }))
            .Should().ThrowAsync<ArgumentException>();
        await harness.Workbench
            .Invoking(s => s.UpdateSecurityFieldAsync(new UpdateSecurityFieldRequest(
                TheSecurityId, harness.CurrentVersion, " Security.Create ", "{}",
                DateTimeOffset.UtcNow, Proposer, "Sneak a create past the proposal checks.")))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task RetriedPublication_IsIdempotent()
    {
        var harness = new Harness();
        var proposed = await harness.Workbench.ProposeSecurityCreationAsync(Proposal());
        await harness.SubmitAsync(proposed.RevisionId, submitter: Proposer, reviewer: Reviewer);
        await harness.ApproveAsync(proposed.RevisionId, approver: Reviewer);
        await harness.PublishAsync(proposed.RevisionId);
        var appended = harness.Appended.Count;

        await harness.CreationHandler.HandleAsync(PublishedEvent(proposed.RevisionId));

        harness.CreationHandler.TakeOutcome(proposed.RevisionId)!.Outcome
            .Should().Be(SecurityMasterCanonicalMergeOutcomeKind.AlreadyCanonical);
        harness.Appended.Should().HaveCount(appended);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedCreation_RetryAfterAnAmendment_AttachesOnlyToCreation(bool legacyEvent)
    {
        var outbox = Substitute.For<ISecurityMasterChangeOutbox>();
        outbox.RecordRestatementDecisionAsync(TheSecurityId, 1, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(false, true);
        var harness = new Harness(outbox);
        var proposed = await harness.Workbench.ProposeSecurityCreationAsync(Proposal());
        await harness.SubmitAsync(proposed.RevisionId, submitter: Proposer, reviewer: Reviewer);
        await harness.ApproveAsync(proposed.RevisionId, approver: Reviewer);

        await harness.Invoking(h => h.PublishAsync(proposed.RevisionId)).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*version 1*");
        (await harness.Revisions.GetAsync(proposed.RevisionId))!.State.Should().Be(SecurityMasterRevisionStateDto.Approved);
        var creation = harness.Canonical.Appended.Single();
        SecurityMasterEventPayloads.ApprovedRevisionId(creation.Metadata).Should().Be(proposed.RevisionId);
        if (legacyEvent)
            harness.Canonical.Appended[0] = creation with { Metadata = JsonSerializer.SerializeToElement(new { sourceSystem = SecurityMasterWriteAuthority.WorkbenchSourceSystem }) };

        await ((ISecurityMasterAmender)harness.Canonical.Service).AmendTermsAsync(new(
            TheSecurityId, 1, null, null,
            [new(SecurityIdentifierKind.ProviderSymbol, "NEW1", false, DateTimeOffset.UtcNow, Provider: "feed")], [],
            DateTimeOffset.UtcNow, "feed", "provider", "other-source", "Add provider ID"));
        var result = await harness.PublishAsync(proposed.RevisionId);

        result.CanonicalMerge!.Outcome.Should().Be(SecurityMasterCanonicalMergeOutcomeKind.AlreadyCanonical);
        result.CanonicalMerge.CanonicalVersion.Should().Be(1);
        result.NewVersion.Should().Be(1, "the retry publishes the approved creation, even after a later amendment");
        harness.CurrentVersion.Should().Be(2);
        await outbox.Received(2).RecordRestatementDecisionAsync(TheSecurityId, 1,
            Arg.Is<string>(s => s.Contains(proposed.RevisionId.ToString())), Arg.Any<CancellationToken>());
        await outbox.DidNotReceive().RecordRestatementDecisionAsync(TheSecurityId, 2, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private static ProposeSecurityCreationRequest Proposal()
        => new(
            new CreateSecurityRequest(
                TheSecurityId,
                "Equity",
                JsonSerializer.SerializeToElement(new { displayName = "NewCo Common", currency = "USD" }),
                JsonSerializer.SerializeToElement(new { shareClass = "Common" }),
                [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "NEWCO", true, DateTimeOffset.UtcNow)],
                DateTimeOffset.UtcNow,
                "workbench",
                Proposer,
                null,
                "New listing"),
            EvidenceReference: "evidence-vault://prospectus/newco",
            Justification: "NewCo listed today; prospectus attached.",
            Actor: Proposer);

    private static SecurityMasterRevisionPublishedEvent PublishedEvent(Guid revisionId)
        => new(
            SecurityId: TheSecurityId,
            RevisionId: revisionId,
            Version: 0,
            EffectiveFrom: DateTimeOffset.UtcNow,
            ChangedFields: [SecurityMasterSecurityCreation.FieldPath],
            DownstreamImpact: new SecurityMasterDownstreamImpactDto(
                FundProfileId: null, IsScoped: false, Severity: SecurityMasterImpactSeverity.None, Summary: "n/a",
                PortfolioExposureSummary: string.Empty, LedgerExposureSummary: string.Empty,
                ReconciliationExposureSummary: string.Empty, ReportPackExposureSummary: string.Empty,
                MatchedRunCount: 0, PortfolioExposureCount: 0, LedgerExposureCount: 0,
                ReconciliationExposureCount: 0, ReportPackExposureCount: 0, Links: []),
            AffectedLedgerBookIds: [],
            Actor: "ops.publisher",
            CorrelationId: null);

    /// <summary>The real workbench over the real create. Shared with the ingest tests.</summary>
    internal sealed class Harness
    {
        private readonly ISecurityMasterStore _store = Substitute.For<ISecurityMasterStore>();
        private readonly IOperationsContinuityWorkflowService _workflow = SecurityMasterTestReviewGate.Create();
        private readonly Guid _workflowId = Guid.NewGuid();

        public Harness(
            ISecurityMasterChangeOutbox? changeOutbox = null,
            SecurityMasterGovernanceProfile profile = SecurityMasterGovernanceProfile.Institutional)
        {
            // Governance on: operator-direct amendments are refused, so publication is the only way in.
            var options = new MutableWorkbenchOptionsMonitor(new SecurityMasterWorkbenchOptions { GovernanceProfile = profile });
            Governance = GovernanceRequirementsFor.NonProduction(options);
            Canonical = new CanonicalAmendHarness(
                _store,
                governedTermAmendmentPolicy: new GovernedTermAmendmentPolicy(Governance),
                revisionStore: Revisions,
                governanceRequirements: Governance);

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
                .Returns(call => call.ArgAt<Guid>(0) == TheSecurityId ? Canonical.Appended.ToArray() : []);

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

            CreationHandler = new ApprovedSecurityCreationHandler(
                Revisions, NullLogger<ApprovedSecurityCreationHandler>.Instance, _store, Canonical.Service, workbenchEvents);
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
                [CreationHandler, mergeHandler],
                NullLogger<SecurityMasterWorkbenchCommandService>.Instance,
                projectionStore: _store,
                governanceRequirements: Governance,
                createValidator: new SecurityMasterCreateValidator(Canonical.Service), changeOutbox: changeOutbox);

            var resolver = new SecurityResolver(_store);
            Resolver = resolver;
            Timeline = new SecurityMasterHistoricalSymbolTimelineResolver(
                resolver, _store, NullLogger<SecurityMasterHistoricalSymbolTimelineResolver>.Instance);
        }

        public InMemorySecurityMasterRevisionStore Revisions { get; } = new();

        public ISecurityMasterStore Store => _store;

        public IOperatorOverridesStore Overrides { get; } = Substitute.For<IOperatorOverridesStore>();

        public CanonicalAmendHarness Canonical { get; }

        public ApprovedSecurityCreationHandler CreationHandler { get; }

        public SecurityMasterGovernanceRequirements Governance { get; }

        public SecurityMasterWorkbenchCommandService Workbench { get; }


        public ISecurityResolver Resolver { get; }

        public SecurityMasterHistoricalSymbolTimelineResolver Timeline { get; }

        public SecurityProjectionRecord Current => Canonical.Upserted.Last(p => p.SecurityId == TheSecurityId);

        public long CurrentVersion => Current.Version;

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

        public Task SubmitAsync(Guid revisionId, string submitter, string reviewer, Guid? securityId = null)
            => Workbench.SubmitForApprovalAsync(new SubmitSecurityMasterRevisionRequest(
                securityId ?? TheSecurityId, revisionId, submitter, "New security for review.",
                WorkflowId: _workflowId, ExpectedWorkflowVersion: 0, Reviewer: reviewer));

        public Task ApproveAsync(Guid revisionId, string approver, Guid? securityId = null)
            => Workbench.ApproveRevisionAsync(new ApproveSecurityMasterRevisionRequest(
                securityId ?? TheSecurityId, revisionId, _workflowId, 1, approver, approver,
                "Terms match the offering memorandum.", "rp-sm"));

        public Task<SecurityMasterPublishResultDto> PublishAsync(Guid revisionId, Guid? securityId = null)
            => Workbench.PublishRevisionAsync(new PublishSecurityMasterRevisionRequest(
                securityId ?? TheSecurityId, revisionId, "ops.publisher", Reviewer));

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
                    // As in the store: provider is identity only for provider-scoped kinds.
                    && (!SecurityIdentifierNormalizer.IsProviderScoped(kind)
                        || SecurityIdentifierNormalizer.NormalizeProvider(i.Provider) == normalizedProvider)
                    && i.ValidFrom <= asOf
                    && (i.ValidTo is null || i.ValidTo > asOf)));
        }
    }
}
