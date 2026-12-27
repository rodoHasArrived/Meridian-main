using System.Text.Json;
using Meridian.Contracts.Workstation;
using NSubstitute;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Meridian.FinancialOperations.OperationsContinuity;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Review C1 (owner decision 2026-11-25: redirect). Merging a duplicate retires it and records a
/// redirect; resolution of an identifier only the duplicate claimed lands on the survivor.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SecurityMasterMergePostgresTests : IClassFixture<SecurityMasterDatabaseFixture>
{
    private readonly SecurityMasterDatabaseFixture _fixture;

    public SecurityMasterMergePostgresTests(SecurityMasterDatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [SecurityMasterDatabaseFact]
    public async Task PublicationRecovery_RetainsTheApprovedMergeInstantAndDoesNotMergeTwice()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var events = new PostgresSecurityMasterEventStore(_fixture.Options);
        var revisions = new PostgresSecurityMasterRevisionStore(_fixture.Options);
        var (service, store, redirects) = Compose(revisions);
        var from = await CreateEquityAsync(service, Ticker("OLD"));
        var to = await CreateEquityAsync(service, Ticker("NEW"));
        var workflowId = Guid.NewGuid();
        var workflow = Substitute.For<IOperationsContinuityWorkflowService>();
        workflow.SubmitForApprovalAsync(workflowId, Arg.Any<OperationsSubmitApprovalRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(new OperationsTransitionResultDto(true, null, null, null, [], [], 1));
        workflow.ApproveWorkflowAsync(workflowId, Arg.Any<OperationsApprovalDecisionRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(new OperationsTransitionResultDto(true, null, null, null, [], [], 2));
        var attempted = new List<DateTimeOffset>();
        var periods = Substitute.For<IPeriodAwareRestatementResolver>();
        periods.ResolveAsync(Arg.Any<SecurityMasterRevisionPublishedEvent>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                attempted.Add(call.Arg<SecurityMasterRevisionPublishedEvent>().EffectiveFrom);
                if (attempted.Count == 1)
                    throw new IOException("interrupted after the canonical write");
                return new SecurityMasterRestatementDecision(false, []);
            });

        SecurityMasterWorkbenchCommandService OpenWorkbench()
        {
            var merge = new SecurityMasterMergeService(service, store, redirects, NullLogger<SecurityMasterMergeService>.Instance);
            var handler = new ApprovedSecurityLifecycleHandler(revisions, service, store, redirects, merge);
            return new(events, new PostgresOperatorOverridesStore(_fixture.Options),
                Substitute.For<ISecurityMasterConflictAuthorityPolicy>(), Substitute.For<ISecurityMasterConflictService>(),
                Substitute.For<ISecurityMasterWorkbenchQueryService>(), workflow, revisions, periods,
                Substitute.For<IAffectedLedgerBookResolver>(), [handler], NullLogger<SecurityMasterWorkbenchCommandService>.Instance,
                projectionStore: store, redirects: redirects);
        }

        var workbench = OpenWorkbench();
        var draft = await workbench.ProposeLifecycleAsync(new(from, 1, "Merge", "Duplicate listing", to, 1, Actor: "maker"), ct);
        var submit = new SubmitSecurityMasterRevisionRequest(from, draft.RevisionId, "maker", "Checked both listings",
            WorkflowId: workflowId, ExpectedWorkflowVersion: 0, Reviewer: "reviewer");
        await workbench.SubmitForApprovalAsync(submit, ct);
        var approve = new ApproveSecurityMasterRevisionRequest(from, draft.RevisionId, workflowId, 1,
            "reviewer", "reviewer", "Same issuer and contract", "rp-sm");
        await FluentActions.Invoking(() => workbench.ApproveRevisionAsync(approve with { Actor = "maker", Reviewer = "maker" }, ct))
            .Should().ThrowAsync<ArgumentException>();
        await workbench.ApproveRevisionAsync(approve, ct);
        var beforePublish = DateTimeOffset.UtcNow;
        var publish = new PublishSecurityMasterRevisionRequest(from, draft.RevisionId, "publisher", "reviewer");
        await FluentActions.Invoking(() => workbench.PublishRevisionAsync(publish, ct)).Should().ThrowAsync<IOException>();
        (await revisions.GetAsync(draft.RevisionId, ct))!.State.Should().Be(SecurityMasterRevisionStateDto.Approved);
        (await store.GetProjectionAsync(from, ct))!.Status.Should().Be(SecurityStatusDto.Inactive);
        (await redirects.GetAsync(from, ct)).Should().NotBeNull();
        var result = await OpenWorkbench().PublishRevisionAsync(publish, ct);
        result.CanonicalMerge!.Outcome.Should().Be(SecurityMasterCanonicalMergeOutcomeKind.AlreadyCanonical);
        (await revisions.GetAsync(draft.RevisionId, ct))!.State.Should().Be(SecurityMasterRevisionStateDto.Published);
        var retired = (await events.LoadAsync(from, ct)).Single(e => e.StreamVersion == 2);
        SecurityMasterEventPayloads.ApprovedRevisionId(retired.Metadata).Should().Be(draft.RevisionId);
        attempted.Should().HaveCount(2);
        attempted[0].Should().BeOnOrAfter(beforePublish);
        attempted[1].Should().Be(attempted[0]);
        SecurityTermsValidTime.ReadValidFrom(retired.Metadata).Should().Be(attempted[0]);
        (await store.GetProjectionAsync(to, ct))!.Status.Should().Be(SecurityStatusDto.Active);
        (await events.LoadAsync(from, ct)).Should().HaveCount(2);
    }

    [SecurityMasterDatabaseFact]
    public async Task ApprovedEndIdentifier_ResolvesTheOverlapAndPreservesPriorClaims()
    {
        var revisions = Substitute.For<ISecurityMasterRevisionStore>();
        var (service, store, redirects) = Compose(revisions);
        var shared = Ticker("SH");
        var survivor = await CreateEquityAsync(service, shared);
        var duplicate = await CreateEquityAsync(service, Ticker("DP"));
        var start = DateTimeOffset.UtcNow.AddHours(-4);
        var identifier = new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, shared, false, start);
        await service.AmendTermsAsync(new(duplicate, 1, null, null, [identifier], [],
            start, "test", "feed", null, "duplicate secondary listing"));
        var resolver = new SecurityResolver(store, redirects);
        var before = DateTimeOffset.UtcNow.AddMinutes(-1);
        var request = new ResolveSecurityRequest(SecurityIdentifierKind.Ticker, shared, null, before, ActiveOnly: true);
        (await resolver.ResolveCanonicalAsync(request)).Status.Should().Be(SecurityResolutionStatus.Ambiguous);
        var conflicts = new PostgresSecurityMasterConflictService(store, _fixture.Options, NullLogger<PostgresSecurityMasterConflictService>.Instance);
        var conflict = (await conflicts.GetOpenConflictsAsync(default)).Single(row =>
            row.ConflictKind == "IdentifierAmbiguity" && (row.SecurityId == duplicate || row.SecurityId == survivor));

        var handler = new ApprovedSecurityLifecycleHandler(revisions, service, store, redirects, conflicts: conflicts);
        var proposal = new SecurityLifecycleProposal(duplicate, 2, "EndIdentifier", "retire copied listing",
            IdentifierKind: identifier.Kind, IdentifierValue: shared, Actor: "maker",
            ConflictId: conflict.ConflictId, OtherSecurityId: survivor, OtherVersion: 1);
        conflict.ContestedIdentifier.Should().Be(shared);
        var wrong = () => (proposal with { IdentifierValue = "UNRELATED" }).ValidateAsync(store, DateTimeOffset.UtcNow, default, conflicts);
        await wrong.Should().ThrowAsync<ArgumentException>().WithMessage("*conflict*");
        var revisionId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var revision = new SecurityMasterRevisionRecord(revisionId, duplicate, SecurityMasterRevisionStateDto.Approved,
            "checker", now, now, WorkflowId: Guid.NewGuid(), FieldPath: "security.lifecycle", FieldValue: JsonSerializer.Serialize(proposal),
            FieldValueRecorded: true)
        { DraftedBy = "maker", SubmittedBy = "maker" };
        revisions.GetAsync(revisionId, Arg.Any<CancellationToken>()).Returns(revision);
        var published = new SecurityMasterRevisionPublishedEvent(duplicate, revisionId, 2, now,
            ["security.lifecycle"], null!, [], "publisher", null);
        await handler.HandleAsync(published);
        await handler.HandleAsync(published);

        var today = await resolver.ResolveCanonicalAsync(
            new ResolveSecurityRequest(SecurityIdentifierKind.Ticker, shared, null, DateTimeOffset.UtcNow, ActiveOnly: true));
        today.Status.Should().Be(SecurityResolutionStatus.Resolved);
        today.SecurityId.Should().Be(survivor);
        (await resolver.ResolveCanonicalAsync(request)).Status.Should().Be(SecurityResolutionStatus.Ambiguous);
        (await conflicts.GetOpenConflictsAsync(default)).Should().NotContain(row => row.ConflictId == conflict.ConflictId);
        (await store.GetProjectionAsync(duplicate))!.Version.Should().Be(3);
        // A failed downstream handler can leave this approved revision waiting for a
        // retry while unrelated edits advance the stream.
        await service.AmendTermsAsync(new(duplicate, 3, null, null,
            [new(SecurityIdentifierKind.Ticker, Ticker("ADD"), false, now)], [],
            now, "test", "feed", null, "additional listing"));
        await handler.HandleAsync(published with { EffectiveFrom = DateTimeOffset.UtcNow });
        var recovered = handler.TakeOutcome(revisionId)!;
        recovered.Outcome.Should().Be(SecurityMasterCanonicalMergeOutcomeKind.AlreadyCanonical);
        recovered.CanonicalVersion.Should().Be(3);
        (await store.GetProjectionAsync(duplicate))!.Version.Should().Be(4);
    }

    [SecurityMasterDatabaseFact]
    public async Task Merge_RetiresTheDuplicate_AndResolutionFollowsTheRedirect()
    {
        var (service, store, redirects) = Compose();
        var survivorTicker = Ticker("SV");
        var duplicateTicker = Ticker("DP");
        var survivor = await CreateEquityAsync(service, survivorTicker);
        var duplicate = await CreateEquityAsync(service, duplicateTicker);
        var merges = new SecurityMasterMergeService(service, store, redirects, NullLogger<SecurityMasterMergeService>.Instance);

        var result = await merges.MergeAsync(new MergeSecuritiesRequest(duplicate, survivor, 1, "ops.analyst", "Duplicate of the same listing."));

        result.RetiredWasDeactivated.Should().BeTrue();
        (await store.GetProjectionAsync(duplicate))!.Status.Should().Be(SecurityStatusDto.Inactive);
        var resolver = new SecurityResolver(store, redirects);
        var resolution = await resolver.ResolveCanonicalAsync(
            new ResolveSecurityRequest(SecurityIdentifierKind.Ticker, duplicateTicker, null, DateTimeOffset.UtcNow.AddMinutes(-1), ActiveOnly: true));
        resolution.Status.Should().Be(SecurityResolutionStatus.Resolved);
        resolution.SecurityId.Should().Be(survivor);
    }

    [SecurityMasterDatabaseFact]
    public async Task Merge_IsIdempotent_AndRefusesASecondSurvivor()
    {
        var (service, store, redirects) = Compose();
        var survivor = await CreateEquityAsync(service, Ticker("SA"));
        var other = await CreateEquityAsync(service, Ticker("SB"));
        var duplicate = await CreateEquityAsync(service, Ticker("DX"));
        var merges = new SecurityMasterMergeService(service, store, redirects, NullLogger<SecurityMasterMergeService>.Instance);

        await merges.MergeAsync(new MergeSecuritiesRequest(duplicate, survivor, 1, "ops", "dup"));
        var retry = await merges.MergeAsync(new MergeSecuritiesRequest(duplicate, survivor, 2, "ops", "dup"));
        var conflicting = () => merges.MergeAsync(new MergeSecuritiesRequest(duplicate, other, 2, "ops", "dup"));

        retry.RetiredWasDeactivated.Should().BeFalse("the retry only records the redirect");
        await conflicting.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already merged*");
        (await redirects.GetMergedIntoAsync(survivor)).Should().ContainSingle().Which.Should().Be(await redirects.GetAsync(duplicate));
        (await redirects.GetMergedIntoAsync(other)).Should().BeEmpty();
    }

    [SecurityMasterDatabaseFact]
    public async Task OpposingMergesSerializeBeforeChoosingTheSurvivor()
    {
        var (service, store, redirects) = Compose();
        var first = await CreateEquityAsync(service, Ticker("MA"));
        var second = await CreateEquityAsync(service, Ticker("MB"));
        async Task<bool> Attempt(Guid retired, Guid survivor)
        {
            var (writer, projections, links) = Compose();
            var merges = new SecurityMasterMergeService(writer, projections, links, NullLogger<SecurityMasterMergeService>.Instance);
            try
            {
                return (await merges.MergeAsync(new(retired, survivor, 1, "operator", "same listing"))).RetiredWasDeactivated;
            }
            catch (SecurityMasterWriteRefusedException)
            {
                return false;
            }
        }
        var results = await Task.WhenAll(Attempt(first, second), Attempt(second, first)).WaitAsync(TimeSpan.FromSeconds(30));
        results.Count(success => success).Should().Be(1);
        var survivor = results[0] ? second : first;
        (await store.GetProjectionAsync(survivor))!.Status.Should().Be(SecurityStatusDto.Active);
        (await redirects.GetAsync(survivor)).Should().BeNull();
        (await redirects.GetMergedIntoAsync(survivor)).Should().ContainSingle();
    }

    [SecurityMasterDatabaseFact]
    public async Task RedirectFailureRollsBackDeactivation()
    {
        var (service, store, redirects) = Compose();
        var first = await CreateEquityAsync(service, Ticker("RA"));
        var second = await CreateEquityAsync(service, Ticker("RB"));
        var attempt = () => redirects.ExecuteMergeAsync<bool>(first, second, async () =>
        {
            await service.DeactivateAsync(new(first, 1, DateTimeOffset.UtcNow, "test", "operator", null, "retire"));
            throw new InvalidOperationException("redirect failure");
        }, default);
        await attempt.Should().ThrowAsync<InvalidOperationException>().WithMessage("redirect failure");
        var current = await store.GetProjectionAsync(first);
        current!.Status.Should().Be(SecurityStatusDto.Active);
        current.Version.Should().Be(1);
        (await redirects.GetAsync(first)).Should().BeNull();
    }

    [SecurityMasterDatabaseFact]
    public async Task RecreatingARetiredPrimaryExplainsHowToRestoreIt()
    {
        var (service, store, _) = Compose();
        var ticker = Ticker("RD");
        var security = await CreateEquityAsync(service, ticker);
        await service.DeactivateAsync(new(security, 1, DateTimeOffset.UtcNow, "test", "operator", null, "retire"));
        var refusedId = Guid.NewGuid();
        var duplicate = () => CreateEquityAsync(service, ticker.ToLowerInvariant(), id: refusedId);
        await duplicate.Should().ThrowAsync<SecurityMasterWriteRefusedException>().WithMessage("*reserved*restore*");
        (await store.GetProjectionAsync(security))!.Status.Should().Be(SecurityStatusDto.Inactive);
        var events = new PostgresSecurityMasterEventStore(_fixture.Options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        (await events.LoadAsync(refusedId)).Should().BeEmpty();
        (await new PostgresSecurityMasterChangeOutbox(_fixture.Options).ListAsync(refusedId)).Should().BeEmpty();
    }

    [SecurityMasterDatabaseFact]
    public async Task AShareCannotBeMergedIntoAFutureEvenInTheSameCurrency()
    {
        var (service, store, redirects) = Compose();
        var root = Ticker("ES");
        var share = await CreateEquityAsync(service, root);
        var future = Guid.NewGuid();
        var contract = root + "Z9";
        var issued = DateTimeOffset.UtcNow.AddDays(-1);
        await service.CreateAsync(new(future, "Future",
            JsonSerializer.SerializeToElement(new { displayName = contract, currency = "USD", countryOfRisk = "US", issuerName = root, exchange = "XCME", lotSize = 1, tickSize = 0.25m }),
            JsonSerializer.SerializeToElement(new { rootSymbol = root, contractMonth = "2029-12", expiry = "2029-12-21", multiplier = 50m, isRollTarget = false }),
            [new(SecurityIdentifierKind.Ticker, contract, true, issued)], issued, "test", "feed", null, "create"));

        var merges = new SecurityMasterMergeService(service, store, redirects, NullLogger<SecurityMasterMergeService>.Instance);
        var attempt = () => merges.MergeAsync(new(share, future, 1, "ops", "duplicate"));
        await attempt.Should().ThrowAsync<SecurityMasterWriteRefusedException>().WithMessage("*asset class*");
        (await store.GetProjectionAsync(share))!.Status.Should().Be(SecurityStatusDto.Active);
        (await store.GetProjectionAsync(future))!.Status.Should().Be(SecurityStatusDto.Active);
        (await redirects.GetAsync(share)).Should().BeNull();
    }

    [SecurityMasterDatabaseFact]
    public async Task CurrencyMismatchRefusesWithoutRetirement()
    {
        var (service, store, redirects) = Compose();
        var first = await CreateEquityAsync(service, Ticker("CA"));
        var second = await CreateEquityAsync(service, Ticker("CB"), "EUR");
        var merges = new SecurityMasterMergeService(service, store, redirects, NullLogger<SecurityMasterMergeService>.Instance);
        var attempt = () => merges.MergeAsync(new(first, second, 1, "ops", "duplicate"));
        await attempt.Should().ThrowAsync<SecurityMasterWriteRefusedException>().WithMessage("*currency*");
        (await store.GetProjectionAsync(first))!.Status.Should().Be(SecurityStatusDto.Active);
        (await redirects.GetAsync(first)).Should().BeNull();
    }

    [SecurityMasterDatabaseFact]
    public async Task ApprovedRetirementAndRestorationRetainIdentityAndVersions()
    {
        var revisions = Substitute.For<ISecurityMasterRevisionStore>();
        var (service, store, redirects) = Compose(revisions);
        var id = await CreateEquityAsync(service, Ticker("GO"));
        var handler = new ApprovedSecurityLifecycleHandler(revisions, service, store, redirects);
        async Task Apply(string action, long version)
        {
            var proposal = new SecurityLifecycleProposal(id, version, action, "listing update", Actor: "maker");
            var revisionId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var revision = new SecurityMasterRevisionRecord(revisionId, id, SecurityMasterRevisionStateDto.Approved,
                "checker", now, now, WorkflowId: Guid.NewGuid(), FieldPath: "security.lifecycle", FieldValue: JsonSerializer.Serialize(proposal),
                FieldValueRecorded: true)
            { DraftedBy = "maker", SubmittedBy = "maker" };
            revisions.GetAsync(revisionId, Arg.Any<CancellationToken>()).Returns(revision);
            var published = new SecurityMasterRevisionPublishedEvent(id, revisionId, version, now,
                ["security.lifecycle"], null!, [], "publisher", null);
            await handler.HandleAsync(published);
            await handler.HandleAsync(published);
            handler.TakeOutcome(revisionId)!.Outcome.Should().Be(SecurityMasterCanonicalMergeOutcomeKind.AlreadyCanonical);
        }
        await Apply("Retire", 1);
        (await store.GetProjectionAsync(id))!.Status.Should().Be(SecurityStatusDto.Inactive);
        await Apply("Restore", 2);
        var restored = await store.GetProjectionAsync(id);
        restored!.Version.Should().Be(3);
        restored.Status.Should().Be(SecurityStatusDto.Active);
        restored.EffectiveTo.Should().BeNull();
        (await new PostgresSecurityMasterEventStore(_fixture.Options, NullLogger<PostgresSecurityMasterEventStore>.Instance)
            .LoadAsync(id)).Select(row => row.EventType).Should().Equal("SecurityCreated", "SecurityDeactivated", "SecurityRestored");
    }

    private (SecurityMasterService, PostgresSecurityMasterStore, PostgresSecurityMasterRedirectStore) Compose(ISecurityMasterRevisionStore? revisions = null)
    {
        var eventStore = new PostgresSecurityMasterEventStore(_fixture.Options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshotStore = new PostgresSecurityMasterSnapshotStore(_fixture.Options);
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var service = new SecurityMasterService(
            eventStore, snapshotStore, store, new SecurityMasterAggregateRebuilder(eventStore, snapshotStore),
            _fixture.Options, NullLogger<SecurityMasterService>.Instance, revisionStore: revisions);
        return (service, store, new PostgresSecurityMasterRedirectStore(_fixture.Options));
    }

    private static string Ticker(string prefix) => $"{prefix}{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";

    private static async Task<Guid> CreateEquityAsync(SecurityMasterService service, string ticker, string currency = "USD", Guid? id = null)
    {
        var securityId = id ?? Guid.NewGuid();
        var effectiveFrom = DateTimeOffset.UtcNow.AddDays(-1);
        await service.CreateAsync(new CreateSecurityRequest(
            securityId,
            "Equity",
            JsonSerializer.SerializeToElement(new { displayName = ticker, currency, countryOfRisk = "US", issuerName = ticker, exchange = "XNAS", lotSize = 1, tickSize = 0.01m }),
            JsonSerializer.SerializeToElement(new { shareClass = "Common" }),
            [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, ticker, true, effectiveFrom)],
            effectiveFrom,
            "test",
            "feed",
            null,
            "create"));
        return securityId;
    }
}
