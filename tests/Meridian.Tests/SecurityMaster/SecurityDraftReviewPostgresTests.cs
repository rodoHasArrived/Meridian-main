using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.Storage.Ledger;
using Meridian.Storage.SecurityMaster;
using Meridian.Testing;
using Meridian.TestSupport;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

/// <summary>Exercise the same approval, impact guard, and identity handlers used by an Institutional host.</summary>
[Trait("Category", "Integration")]
public sealed class SecurityDraftReviewPostgresTests
{
    [SecurityMasterDatabaseFact]
    public async Task ReviewQueue_LimitAppliesToVisibleRows_EvenAfterAFullPageOfOtherFunds()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = timeout.Token;
        await using var server = await PostgresTestServer.CreateAsync("MERIDIAN_SECURITY_MASTER_CONNECTION_STRING", ct: ct);
        var options = new SecurityMasterOptions
        {
            ConnectionString = server.ConnectionString,
            Schema = server.CreateSchemaName("review_queue"),
            PreloadProjectionCache = false
        };
        await SecurityMasterTestCapabilityFloor.InitializeAndActivateAsync(server, options, ct);
        var revisions = new PostgresSecurityMasterRevisionStore(options);
        var registry = Substitute.For<IFundProfileTenancyRegistry>();
        var scope = new SecurityMasterImpactScope("tenant", "company");
        registry.ResolveAsync("foreign", ct).Returns(new FundProfileOwnership("foreign", "tenant", "other"));
        registry.ResolveAsync("held", ct).Returns(new FundProfileOwnership("held", "tenant", "company"));
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 65; i++)
            await revisions.CreateDraftAsync(Guid.NewGuid(), "maker", "Name", now, "Earlier draft", "foreign", ct: ct);
        var expected = await revisions.CreateDraftAsync(Guid.NewGuid(), "maker", "Name", now, "Visible draft", "held", ct: ct);

        var visible = await revisions.ListForReviewAsync([SecurityMasterRevisionStateDto.Draft], 1, null, scope, registry, ct);
        visible.Should().ContainSingle().Which.RevisionId.Should().Be(expected.RevisionId);
        await registry.Received(1).ResolveAsync("foreign", ct);
        await registry.Received(1).ResolveAsync("held", ct);
    }

    [SecurityMasterDatabaseFact]
    public async Task IndividualDrafts_HaveIndependentReviews_AndCannotApproveTheAccountingClose()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = timeout.Token;
        await using var server = await PostgresTestServer.CreateAsync("MERIDIAN_SECURITY_MASTER_CONNECTION_STRING", ct: ct);
        using var files = TestArtifactDirectory.Create("security-review");
        var options = new SecurityMasterOptions
        {
            ConnectionString = server.ConnectionString,
            Schema = server.CreateSchemaName("security_review"),
            PreloadProjectionCache = false
        };
        await SecurityMasterTestCapabilityFloor.InitializeAndActivateAsync(server, options, ct);
        var events = new PostgresSecurityMasterEventStore(options);
        var snapshots = new PostgresSecurityMasterSnapshotStore(options);
        var store = new PostgresSecurityMasterStore(options);
        var revisions = new PostgresSecurityMasterRevisionStore(options);
        using var canonical = new SecurityMasterService(events, snapshots, store, new(events, snapshots), options,
            NullLogger<SecurityMasterService>.Instance, canonicalWriteScope: new PostgresSecurityMasterCanonicalWriteScope(options),
            revisionStore: revisions);

        var book = Guid.NewGuid();
        var period = Guid.NewGuid();
        var account = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var scope = new SecurityMasterImpactScope("test-tenant", "test-company");
        var access = Substitute.For<ISecurityMasterImpactScopeAccessor>();
        access.GetRequired().Returns(scope);
        var ledgerOptions = new LedgerJournalStoreOptions
        {
            ConnectionString = server.ConnectionString,
            SchemaName = server.CreateSchemaName("review_ledger")
        };
        await new LedgerMigrationRunner(ledgerOptions).EnsureMigratedAsync(ct);
        var tenants = Substitute.For<IFundScopeTenantAccessor>();
        tenants.ResolveCallerTenant().Returns(scope.TenantId);
        var ledger = new PostgresLedgerJournalStore(ledgerOptions, tenants);
        var registry = new PostgresFundProfileTenancyRegistry(ledgerOptions);
        const string fund = "synthetic-fund";
        await registry.BindAsync(fund, scope.TenantId, scope.CompanyId, ct);
        await ledger.SaveLedgerBookAsync(new LedgerBookRecord(book, fund, Guid.NewGuid(), FundStructureNodeKindDto.Fund,
            "Review book", "USD", now, now), ct);
        await ledger.SavePeriodAsync(new LedgerAccountingPeriod(period, book, 2026, 10, "October",
            new(2026, 10, 1), new(2026, 10, 31), "Open", now, null, 0), 0, ct: ct);
        var authority = new SecurityRateRepairWorkflowAuthority(revisions, new PostgresSecurityRateRepairStore(options), access, ledger, registry);
        var status = new OperationsStatusDerivationService();
        var repository = new PostgresOperationsContinuityStore(ledgerOptions, ledger, status, tenants);
        var audit = repository;
        var workflows = new OperationsContinuityWorkflowService(repository, audit, status, ledger, repository,
            revisionWorkflowAuthority: authority, tenancyRegistry: registry);
        var source = Guid.NewGuid();
        await repository.SaveAsync(OperationsContinuityWorkflow.Start(source, account, period.ToString("D"), null, "test", now, book), ct);
        var before = (await workflows.GetAsync(source, ct))!;
        var restatement = Substitute.For<IPeriodAwareRestatementResolver>();
        restatement.ResolveAsync(Arg.Any<SecurityMasterRevisionPublishedEvent>(), Arg.Any<CancellationToken>())
            .Returns(new SecurityMasterRestatementDecision(false, []));
        var redirects = new PostgresSecurityMasterRedirectStore(options);
        var conflicts = new PostgresSecurityMasterConflictService(store, options, NullLogger<PostgresSecurityMasterConflictService>.Instance);
        var resolver = new SecurityResolver(store, redirects);
        var merge = new SecurityMasterMergeService(canonical, store, redirects, NullLogger<SecurityMasterMergeService>.Instance);
        var handler = new ApprovedSecurityLifecycleHandler(revisions, canonical, store, redirects, merge, conflicts);
        var query = Substitute.For<ISecurityMasterWorkbenchQueryService>();
        var books = new LedgerBookAffectedResolver(NullLogger<LedgerBookAffectedResolver>.Instance, ledger);
        var flows = new SecurityMasterCashFlowService(new PostgresSecurityMasterCashFlowStore(options), [],
            new SecurityMasterQueryService(events, store, new SecurityMasterAggregateRebuilder(events, snapshots)),
            NullLogger<SecurityMasterCashFlowService>.Instance);
        var impacts = new SecurityMasterImpactPreviewService(revisions, store, query, books, flows,
            new FileSecurityMasterImpactPreviewStore(files.RootPath), registry, ledger);
        var workbench = new SecurityMasterWorkbenchCommandService(events, new PostgresOperatorOverridesStore(options),
            Substitute.For<ISecurityMasterConflictAuthorityPolicy>(), conflicts, query, workflows, revisions,
            restatement, books, [handler], NullLogger<SecurityMasterWorkbenchCommandService>.Instance,
            projectionStore: store, governanceRequirements: GovernanceRequirementsFor.Institutional(byProductionComposition: true),
            impactPreview: impacts, impactScope: access, redirects: redirects, reviewOwnership: registry);
        const string ticker = "TESTDUP";
        var survivor = await EquityAsync(ticker);
        var duplicate = await EquityAsync("SECOND");
        var from = now.AddHours(-4);
        await canonical.AmendTermsAsync(new(duplicate, 1, null, null,
            [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, ticker, false, from)], [],
            from, "test", "feed", null, "duplicate secondary listing"), ct);
        var request = new ResolveSecurityRequest(SecurityIdentifierKind.Ticker, ticker, null, null, ActiveOnly: true);
        var original = request with { AsOfUtc = now.AddMinutes(-1) };
        (await resolver.ResolveCanonicalAsync(request, ct)).Status.Should().Be(SecurityResolutionStatus.Ambiguous);
        var conflict = (await conflicts.GetOpenConflictsAsync(ct)).Single(item => item.ConflictKind == "IdentifierAmbiguity");

        var draft = await workbench.ProposeLifecycleAsync(new(duplicate, 2, "EndIdentifier", "Exchange correction",
            IdentifierKind: SecurityIdentifierKind.Ticker, IdentifierValue: ticker, FundProfileId: fund, Actor: "maker",
            ConflictId: conflict.ConflictId, OtherSecurityId: survivor, OtherVersion: 1), ct);
        var pending = new[] { SecurityMasterRevisionStateDto.Draft };
        var foreign = new SecurityMasterImpactScope("other-tenant", scope.CompanyId);
        (await revisions.ListForReviewAsync(pending, 1, duplicate, foreign, registry, ct)).Should().BeEmpty();
        (await revisions.ListForReviewAsync(pending, 1, duplicate, scope, registry, ct)).Should().ContainSingle();
        var submit = new SubmitSecurityMasterRevisionRequest(duplicate, draft.RevisionId, "maker", "Checked both listings",
            WorkflowId: source, ExpectedWorkflowVersion: before.Version, Reviewer: "checker", ReportPackId: "ignored");
        await FluentActions.Invoking(() => workbench.SubmitForApprovalAsync(submit with { ExpectedWorkflowVersion = before.Version + 1 }, ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*accounting workflow changed*");
        await FluentActions.Invoking(() => workbench.SubmitForApprovalAsync(submit with { Actor = "other" }, ct))
            .Should().ThrowAsync<ArgumentException>();
        access.GetRequired().Returns(new SecurityMasterImpactScope("other-tenant", scope.CompanyId));
        await FluentActions.Invoking(() => workbench.SubmitForApprovalAsync(submit, ct)).Should().ThrowAsync<SecurityMasterRevisionStateException>();
        await FluentActions.Invoking(() => workbench.DiscardRevisionAsync(new(duplicate, draft.RevisionId, "maker"), ct))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>();
        access.GetRequired().Returns(scope);
        (await workflows.GetAsync(draft.RevisionId, ct)).Should().BeNull();

        await registry.BindAsync("another-fund", scope.TenantId, scope.CompanyId, ct);
        var mismatched = await EquityAsync("SCOPE");
        var foreignFund = await workbench.ProposeLifecycleAsync(new(mismatched, 1, "Retire", "Listing ceased",
            FundProfileId: "another-fund", Actor: "maker"), ct);
        await FluentActions.Invoking(() => workbench.SubmitForApprovalAsync(submit with
        {
            SecurityId = mismatched,
            RevisionId = foreignFund.RevisionId,
            FundProfileId = fund
        }, ct)).Should().ThrowAsync<ArgumentException>();
        (await workflows.GetAsync(foreignFund.RevisionId, ct)).Should().BeNull();

        var otherBook = Guid.NewGuid();
        var otherPeriod = Guid.NewGuid();
        var wrongAccount = Guid.NewGuid();
        await ledger.SaveLedgerBookAsync(new LedgerBookRecord(otherBook, fund, Guid.NewGuid(), FundStructureNodeKindDto.Account,
            "Separate account", "USD", now, now), ct);
        await ledger.SavePeriodAsync(new LedgerAccountingPeriod(otherPeriod, otherBook, 2026, 10, "October",
            new(2026, 10, 1), new(2026, 10, 31), "Open", now, null, 0), 0, ct: ct);
        await repository.SaveAsync(OperationsContinuityWorkflow.Start(wrongAccount, account, otherPeriod.ToString("D"), null,
            "test", now, otherBook), ct);
        await FluentActions.Invoking(() => workbench.SubmitForApprovalAsync(submit with { WorkflowId = wrongAccount }, ct))
            .Should().ThrowAsync<ArgumentException>();
        (await workflows.GetAsync(draft.RevisionId, ct)).Should().BeNull();

        var submitted = await workbench.SubmitForApprovalAsync(submit, ct);
        submitted.WorkflowId.Should().Be(draft.RevisionId).And.NotBe(source);
        var first = (await workflows.GetAsync(draft.RevisionId, ct))!;
        first.Version.Should().Be(submitted.NewVersion);
        first.Purpose.Should().Be(OperationsWorkflowPurposeDto.SecurityMasterRevision);
        first.SubjectMaker.Should().Be("maker");
        first.SubjectRevisionId.Should().Be(draft.RevisionId);
        first.SubjectEvidenceId.Should().Be($"source-close:{source:D}");
        first.SubjectEvidenceSha256.Should().HaveLength(64);
        first.LedgerBookId.Should().Be(book);
        first.ReportPackReadiness.ReportPackId.Should().BeNull();

        var other = await EquityAsync("OTHER");
        var unrelated = await workbench.ProposeLifecycleAsync(new(other, 1, "Retire", "Listing ceased",
            FundProfileId: fund, Actor: "maker"), ct);
        // Emulate a disconnect after the independent workflow committed, before the revision CAS.
        var prepared = (await workflows.StartDraftReviewAsync(source, before.Version, unrelated.RevisionId, "maker", ct))!;
        var reference = $"security-master-revision:{unrelated.RevisionId:D}";
        var interrupted = await workflows.SubmitForApprovalAsync(prepared.WorkflowId,
            new(prepared.Version, "maker", "checker", $"Review [{reference}]", reference), ct);
        interrupted.Success.Should().BeTrue();
        await FluentActions.Invoking(() => workbench.DiscardRevisionAsync(new(other, unrelated.RevisionId, "maker"), ct))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>().WithMessage("*interrupted*");
        var resume = submit with
        {
            SecurityId = other,
            RevisionId = unrelated.RevisionId,
            ExpectedWorkflowVersion = before.Version - 1
        };
        await FluentActions.Invoking(() => workbench.SubmitForApprovalAsync(resume with { Reviewer = "replacement" }, ct))
            .Should().ThrowAsync<InvalidOperationException>();
        var second = await workbench.SubmitForApprovalAsync(resume, ct);
        second.WorkflowId.Should().Be(unrelated.RevisionId).And.NotBe(draft.RevisionId);
        var receipt = await impacts.CreateAsync(duplicate, draft.RevisionId, scope, now, ct);
        receipt.Books.BookIds.Should().BeEquivalentTo(new[] { book, otherBook });
        var approve = new ApproveSecurityMasterRevisionRequest(duplicate, draft.RevisionId, first.WorkflowId, first.Version,
            "checker", "checker", "Verified the exchange notice", "irrelevant")
        { ImpactReceiptId = receipt.ContentSha256 };
        await FluentActions.Invoking(() => workbench.ApproveRevisionAsync(approve with { WorkflowId = unrelated.RevisionId }, ct))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>();
        await FluentActions.Invoking(() => workbench.ApproveRevisionAsync(approve with { Actor = "maker", Reviewer = "maker" }, ct))
            .Should().ThrowAsync<ArgumentException>();
        access.GetRequired().Returns(new SecurityMasterImpactScope(scope.TenantId, "foreign-company"));
        await FluentActions.Invoking(() => workbench.ApproveRevisionAsync(approve, ct))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>();
        await FluentActions.Invoking(() => workbench.DiscardRevisionAsync(new(other, unrelated.RevisionId, "checker"), ct))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>();
        access.GetRequired().Returns(scope);
        // A gate decision that survived a disconnect belongs to its actual reviewer on recovery.
        var decided = await workflows.ApproveWorkflowAsync(first.WorkflowId,
            new(first.Version, "checker", "checker", $"Reviewed [security-master-impact:{receipt.ContentSha256}]",
                $"security-master-revision:{draft.RevisionId:D}"), ct);
        decided.Success.Should().BeTrue();
        var reconciled = await workbench.ApproveRevisionAsync(approve with { Actor = "recovery", Reviewer = "recovery" }, ct);
        reconciled.State.Should().Be(SecurityMasterRevisionStateDto.Approved);
        (await revisions.GetAsync(draft.RevisionId, ct))!.Actor.Should().Be("checker");
        (await resolver.ResolveCanonicalAsync(request, ct)).Status.Should().Be(SecurityResolutionStatus.Ambiguous);
        (await conflicts.GetOpenConflictsAsync(ct)).Should().Contain(item => item.ConflictId == conflict.ConflictId);
        (await workflows.GetAsync(unrelated.RevisionId, ct))!.ApprovalState.Should().BeOneOf(
            OperationsApprovalStateDto.Submitted, OperationsApprovalStateDto.ReviewerAssigned);
        var publish = new PublishSecurityMasterRevisionRequest(duplicate, draft.RevisionId, "publisher", "checker")
        {
            ImpactReceiptId = receipt.ContentSha256
        };
        access.GetRequired().Returns(new SecurityMasterImpactScope("other-tenant", scope.CompanyId));
        await FluentActions.Invoking(() => workbench.PublishRevisionAsync(publish, ct))
            .Should().ThrowAsync<SecurityMasterRevisionStateException>();
        access.GetRequired().Returns(scope);
        var published = await workbench.PublishRevisionAsync(publish, ct);
        published.NewVersion.Should().Be(3);
        published.CanonicalMerge!.CanonicalVersion.Should().Be(published.NewVersion);
        (await revisions.GetAsync(draft.RevisionId, ct))!.State.Should().Be(SecurityMasterRevisionStateDto.Published);
        (await conflicts.GetOpenConflictsAsync(ct)).Should().NotContain(item => item.ConflictId == conflict.ConflictId);
        (await resolver.ResolveCanonicalAsync(request, ct)).SecurityId.Should().Be(survivor);
        (await resolver.ResolveCanonicalAsync(original, ct)).Status.Should().Be(SecurityResolutionStatus.Ambiguous);
        await workbench.DiscardRevisionAsync(new(other, unrelated.RevisionId, "checker", "Further research needed"), ct);
        (await workflows.GetAsync(unrelated.RevisionId, ct))!.ApprovalState.Should().Be(OperationsApprovalStateDto.Rejected);
        (await workflows.GetAsync(source, ct))!.Version.Should().Be(before.Version);
        (await workflows.GetAsync(source, ct))!.ApprovalState.Should().Be(before.ApprovalState);
        var fresh = new PostgresOperationsContinuityStore(ledgerOptions, ledger, status, tenants);
        (await fresh.GetTimelineAsync(source, ct)).Should().BeEmpty();
        var approvals = await fresh.GetTimelineAsync(draft.RevisionId, ct);
        approvals.Should().Contain(item => item.Actor == "maker" && item.WorkflowId == draft.RevisionId);
        approvals.Should().OnlyContain(item => item.WorkflowId == draft.RevisionId);
        approvals.Should().ContainSingle(item => item.EventType == "approval-approved").Which.Actor.Should().Be("checker");
        approvals.Should().ContainSingle(item => item.Actor == "recovery").Which.EventType.Should().Be("workflow-transition-blocked");

        async Task<Guid> EquityAsync(string code)
        {
            var id = Guid.NewGuid();
            var start = now.AddDays(-1);
            await canonical.CreateAsync(new(id, "Equity",
                JsonSerializer.SerializeToElement(new { displayName = code, currency = "USD", countryOfRisk = "US", issuerName = code, exchange = "XNAS", lotSize = 1, tickSize = 0.01m }),
                JsonSerializer.SerializeToElement(new { shareClass = "Common" }),
                [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, code, true, start)],
                start, "test", "feed", null, "create"), ct);
            return id;
        }
    }
}
