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
        var workflow = SecurityMasterTestReviewGate.Create();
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

    [SecurityMasterDatabaseFact]
    public async Task RestoreRefusesAnAliasClaimedAfterApprovalAndOnlyItsReviewerCanWithdrawIt()
    {
        var revisions = new PostgresSecurityMasterRevisionStore(_fixture.Options);
        var (service, store, redirects) = Compose(revisions);
        var ticker = Ticker("RX");
        var retired = await CreateEquityAsync(service, ticker);
        await service.DeactivateAsync(new(retired, 1, DateTimeOffset.UtcNow, "test", "maker", null, "delisted"));
        var (workbench, revisionId) = await ApproveRestoreAsync(retired, revisions, service, store, redirects);
        var withdraw = new DiscardSecurityMasterRevisionRequest(retired, revisionId, "reviewer", "Ticker reassigned");
        await FluentActions.Invoking(() => workbench.DiscardRevisionAsync(withdraw))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>().WithMessage("*blocked*");

        var other = await CreateEquityAsync(service, Ticker("RA"));
        var now = DateTimeOffset.UtcNow;
        await store.UpsertAliasAsync(new(Guid.NewGuid(), other, "tIcKeR", ticker.ToLowerInvariant(), "feed",
            SecurityAliasScope.Execution, "New assignment", "operator", now, now, null, true));
        var publish = new PublishSecurityMasterRevisionRequest(retired, revisionId, "publisher", "reviewer");
        await FluentActions.Invoking(() => workbench.PublishRevisionAsync(publish))
            .Should().ThrowAsync<SecurityMasterWriteRefusedException>().WithMessage("*identifier or alias*");
        await FluentActions.Invoking(() => workbench.ProposeLifecycleAsync(
                new(retired, 2, "Restore", "Retry", Actor: "maker")))
            .Should().ThrowAsync<SecurityMasterWriteRefusedException>().WithMessage("*identifier or alias*");
        var resolver = new SecurityResolver(store, redirects);
        var resolved = await resolver.ResolveCanonicalAsync(new ResolveSecurityRequest(SecurityIdentifierKind.Ticker, ticker, null, null, ActiveOnly: true));
        resolved.Status.Should().Be(SecurityResolutionStatus.Resolved);
        resolved.SecurityId.Should().Be(other);
        var current = await store.GetProjectionAsync(retired);
        current!.Status.Should().Be(SecurityStatusDto.Inactive);
        current.Version.Should().Be(2);
        (await new PostgresSecurityMasterEventStore(_fixture.Options).LoadAsync(retired)).Should().HaveCount(2);
        foreach (var invalid in new[] { withdraw with { Actor = "maker" }, withdraw with { Actor = "other" }, withdraw with { Reason = " " } })
        {
            await FluentActions.Invoking(() => workbench.DiscardRevisionAsync(invalid))
                .Should().ThrowAsync<SecurityMasterRevisionStateException>();
        }
        (await revisions.GetAsync(revisionId))!.State.Should().Be(SecurityMasterRevisionStateDto.Approved);
        (await workbench.DiscardRevisionAsync(withdraw)).State.Should().Be(SecurityMasterRevisionStateDto.Rejected);
        (await revisions.GetAsync(revisionId))!.IdentifierWithdrawalReason.Should().Be(withdraw.Reason);
        await FluentActions.Invoking(() => workbench.PublishRevisionAsync(publish))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>();
    }

    [SecurityMasterDatabaseFact]
    public async Task RestoreChecksFutureAliasWindowsAndProviderScopeAndRecoversAnAppliedDecision()
    {
        var revisions = new PostgresSecurityMasterRevisionStore(_fixture.Options);
        var (service, store, redirects) = Compose(revisions);
        var retired = await CreateEquityAsync(service, Ticker("RW"));
        var other = await CreateEquityAsync(service, Ticker("RO"));
        var now = DateTimeOffset.UtcNow;
        var start = now.AddDays(2);
        var end = start.AddDays(4);
        var ticker = Ticker("WA");
        var symbol = Ticker("PR");
        var future = new SecurityAliasDto(Guid.NewGuid(), retired, "Ticker", ticker, "a",
            SecurityAliasScope.Execution, "Scheduled", "maker", now, start, end, true);
        await store.UpsertAliasAsync(future);
        await store.UpsertAliasAsync(future with { AliasId = Guid.NewGuid(), AliasKind = "ProviderSymbol", AliasValue = symbol });
        await service.DeactivateAsync(new(retired, 1, now, "test", "maker", null, "delisted"));
        var next = future with { AliasId = Guid.NewGuid(), SecurityId = other, Provider = "b", ValidFrom = end, ValidTo = null };
        await store.UpsertAliasAsync(next);
        await store.UpsertAliasAsync(next with { AliasId = Guid.NewGuid(), ValidFrom = now, ValidTo = start });
        await store.UpsertAliasAsync(next with { AliasId = Guid.NewGuid(), ValidFrom = now, IsEnabled = false });
        await store.UpsertAliasAsync(next with { AliasId = Guid.NewGuid(), ValidFrom = now, AliasKind = "ProviderSymbol", AliasValue = symbol });
        var (workbench, revisionId) = await ApproveRestoreAsync(retired, revisions, service, store, redirects);
        var publish = new PublishSecurityMasterRevisionRequest(retired, revisionId, "publisher", "reviewer");
        await store.UpsertAliasAsync(next with { ValidFrom = end.AddSeconds(-1) });
        await FluentActions.Invoking(() => workbench.PublishRevisionAsync(publish))
            .Should().ThrowAsync<SecurityMasterWriteRefusedException>().WithMessage("*identifier or alias*");
        await store.UpsertAliasAsync(next);
        var handler = new ApprovedSecurityLifecycleHandler(revisions, service, store, redirects);
        await handler.HandleAsync(new(retired, revisionId, 2, DateTimeOffset.UtcNow, ["security.lifecycle"], null!, [], "publisher", null));
        (await store.GetProjectionAsync(retired))!.Status.Should().Be(SecurityStatusDto.Active);

        // A late overlap does not undo a committed restoration, even after a later retirement.
        await service.DeactivateAsync(new(retired, 3, DateTimeOffset.UtcNow, "test", "maker", null, "closed again"));
        await store.UpsertAliasAsync(next with { ValidFrom = end.AddSeconds(-1) });
        await FluentActions.Invoking(() => workbench.DiscardRevisionAsync(new(retired, revisionId, "reviewer", "Late conflict")))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>().WithMessage("*applied*");
        var recovered = await workbench.PublishRevisionAsync(publish);
        recovered.CanonicalMerge!.Outcome.Should().Be(SecurityMasterCanonicalMergeOutcomeKind.AlreadyCanonical);
        var events = await new PostgresSecurityMasterEventStore(_fixture.Options).LoadAsync(retired);
        events.Should().ContainSingle(row => row.EventType == "SecurityRestored");
        (await store.GetProjectionAsync(retired))!.Status.Should().Be(SecurityStatusDto.Inactive);
    }

    [SecurityMasterDatabaseFact]
    public async Task CompetingRestoresOfASharedAliasLeaveOneActiveOwner()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        var ticker = Ticker("RC");
        async Task<(Guid Security, Func<Task<bool>> Restore)> PrepareAsync()
        {
            var revisions = new PostgresSecurityMasterRevisionStore(_fixture.Options);
            var (service, store, redirects) = Compose(revisions);
            var retired = await CreateEquityAsync(service, Ticker("CR"));
            var now = DateTimeOffset.UtcNow;
            await service.DeactivateAsync(new(retired, 1, now, "test", "maker", null, "delisted"), ct);
            await store.UpsertAliasAsync(new(Guid.NewGuid(), retired, "Ticker", ticker, "feed",
                SecurityAliasScope.Execution, "Former listing", "maker", now, now, null, true), ct);
            var (workbench, revisionId) = await ApproveRestoreAsync(retired, revisions, service, store, redirects);
            async Task<bool> TryRestoreAsync()
            {
                try
                {
                    await workbench.PublishRevisionAsync(new(retired, revisionId, "publisher", "reviewer"), ct);
                    return true;
                }
                catch (SecurityMasterWriteRefusedException ex) when (ex.Message.Contains("identifier or alias", StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return (retired, TryRestoreAsync);
        }

        var a = await PrepareAsync();
        var b = await PrepareAsync();
        var results = await Task.WhenAll(a.Restore(), b.Restore());
        results.Should().ContainSingle(success => success);
        var (_, projections, redirects) = Compose();
        var winner = results[0] ? a.Security : b.Security;
        var loser = results[0] ? b.Security : a.Security;
        (await projections.GetProjectionAsync(winner, ct))!.Status.Should().Be(SecurityStatusDto.Active);
        (await projections.GetProjectionAsync(loser, ct))!.Status.Should().Be(SecurityStatusDto.Inactive);
        var lookup = await new SecurityResolver(projections, redirects).ResolveCanonicalAsync(
            new ResolveSecurityRequest(SecurityIdentifierKind.Ticker, ticker, null, null, ActiveOnly: true), ct);
        lookup.Status.Should().Be(SecurityResolutionStatus.Resolved);
        lookup.SecurityId.Should().Be(winner);
    }

    private async Task<(SecurityMasterWorkbenchCommandService Workbench, Guid RevisionId)> ApproveRestoreAsync(
        Guid retired, PostgresSecurityMasterRevisionStore revisions, SecurityMasterService service,
        PostgresSecurityMasterStore store, PostgresSecurityMasterRedirectStore redirects)
    {
        var workflowId = Guid.NewGuid();
        var workflow = SecurityMasterTestReviewGate.Create();
        workflow.SubmitForApprovalAsync(workflowId, Arg.Any<OperationsSubmitApprovalRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(new OperationsTransitionResultDto(true, null, null, null, [], [], 1));
        workflow.ApproveWorkflowAsync(workflowId, Arg.Any<OperationsApprovalDecisionRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(new OperationsTransitionResultDto(true, null, null, null, [], [], 2));
        var periods = Substitute.For<IPeriodAwareRestatementResolver>();
        periods.ResolveAsync(Arg.Any<SecurityMasterRevisionPublishedEvent>(), Arg.Any<CancellationToken>())
            .Returns(new SecurityMasterRestatementDecision(false, []));
        var handler = new ApprovedSecurityLifecycleHandler(revisions, service, store, redirects);
        var workbench = new SecurityMasterWorkbenchCommandService(
            new PostgresSecurityMasterEventStore(_fixture.Options), new PostgresOperatorOverridesStore(_fixture.Options),
            Substitute.For<ISecurityMasterConflictAuthorityPolicy>(), Substitute.For<ISecurityMasterConflictService>(),
            Substitute.For<ISecurityMasterWorkbenchQueryService>(), workflow, revisions, periods,
            Substitute.For<IAffectedLedgerBookResolver>(), [handler], NullLogger<SecurityMasterWorkbenchCommandService>.Instance,
            projectionStore: store, redirects: redirects);
        var draft = await workbench.ProposeLifecycleAsync(new(retired, 2, "Restore", "Listing verified", Actor: "maker"));
        await workbench.SubmitForApprovalAsync(new(retired, draft.RevisionId, "maker", "Ownership checked",
            WorkflowId: workflowId, ExpectedWorkflowVersion: 0, Reviewer: "reviewer"));
        await workbench.ApproveRevisionAsync(new(retired, draft.RevisionId, workflowId, 1,
            "reviewer", "reviewer", "Same listing", "rp-sm"));
        var now = DateTimeOffset.UtcNow;
        workflow.GetAsync(workflowId, Arg.Any<CancellationToken>()).Returns(new OperationsContinuityWorkflowDto(
            workflowId, Guid.NewGuid(), "2026-12", null, "custodian", now, now, 2,
            OperationsWorkflowStatusDto.ApprovalPending, OperationsBrokerIntakeStateDto.Complete,
            OperationsSecurityMasterStateDto.Complete, OperationsLedgerPostingStateDto.Complete,
            OperationsReconciliationStateDto.Complete, OperationsApprovalStateDto.Approved, [], [], [], null,
            [new OperationsApprovalDto("decision", OperationsApprovalStateDto.Approved, "maker",
                "reviewer", "Same listing", now, now, [])],
            new OperationsReportPackReadinessDto(true, "rp", null, []), [], [], [], []));
        return (workbench, draft.RevisionId);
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
