using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Validation;
using Meridian.Contracts.FundStructure;
using Meridian.ReferenceData.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.Storage.Ledger;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Integration")]
public sealed class SecurityImportBatchPostgresTests(SecurityMasterDatabaseFixture fixture)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    [SecurityMasterDatabaseFact]
    public Task Import_RetainsExactRowsAndEvidence_AndRequiresAssignedIndependentReviewer() => VerifyImportAsync(3);

    [SecurityMasterDatabaseFact]
    public Task FiveHundredRows_MixedFile_PublishesOnlyReviewedNewRows_Once() => VerifyImportAsync(500);

    [SecurityMasterDatabaseFact]
    public Task ClaimAfterApproval_BlocksBothIndividualAndBatchPublication_ButLeavesOtherRowsIndependent()
        => VerifyImportAsync(2, introduceConflict: true);

    private async Task VerifyImportAsync(int count, bool introduceConflict = false)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = timeout.Token;
        var options = fixture.Options;
        var events = new PostgresSecurityMasterEventStore(options);
        var snapshots = new PostgresSecurityMasterSnapshotStore(options);
        var store = new PostgresSecurityMasterStore(options);
        var revisions = new PostgresSecurityMasterRevisionStore(options);
        using var canonical = new SecurityMasterService(events, snapshots, store, new(events, snapshots), options,
            NullLogger<SecurityMasterService>.Instance, canonicalWriteScope: new PostgresSecurityMasterCanonicalWriteScope(options),
            revisionStore: revisions);
        var validator = new SecurityMasterCreateValidator(canonical,
            new SecurityValidationService(store, AssetClassValidatorRegistry.CreateDefault()));
        var planner = new SecurityMasterImportPlanner(new SecurityMasterCsvParser(), store, validator);
        var book = Guid.NewGuid();
        var period = Guid.NewGuid();
        var account = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var ledger = Substitute.For<ILedgerJournalStore>();
        ledger.GetLedgerBookAsync(book, Arg.Any<CancellationToken>()).Returns(new LedgerBookRecord(book, "synthetic-fund",
            Guid.NewGuid(), (FundStructureNodeKindDto)0, "Book", "USD", now, now));
        ledger.GetPeriodAsync(period, Arg.Any<CancellationToken>()).Returns(new LedgerAccountingPeriod(period, book, 2026, 10,
            "October", new(2026, 10, 1), new(2026, 10, 31), "Open", now, null, 1));
        var scope = new SecurityMasterImpactScope("test-tenant", "test-company");
        var access = Substitute.For<ISecurityMasterImpactScopeAccessor>();
        access.GetRequired().Returns(scope);
        var authority = new SecurityRateRepairWorkflowAuthority(revisions, new PostgresSecurityRateRepairStore(options), access, ledger);
        var repository = new InMemoryOperationsContinuityRepository(new OperationsStatusDerivationService());
        var workflows = new OperationsContinuityWorkflowService(repository, new InMemoryOperationsWorkflowAuditStore(),
            new OperationsStatusDerivationService(), revisionWorkflowAuthority: authority);
        var source = Guid.NewGuid();
        await repository.SaveAsync(OperationsContinuityWorkflow.Start(source, account, period.ToString("D"), null, "test", now, book), ct);
        var before = (await workflows.GetAsync(source, ct))!;
        var restatement = Substitute.For<IPeriodAwareRestatementResolver>();
        restatement.ResolveAsync(Arg.Any<SecurityMasterRevisionPublishedEvent>(), Arg.Any<CancellationToken>())
            .Returns(new SecurityMasterRestatementDecision(false, []));
        var handler = new ApprovedSecurityCreationHandler(revisions, NullLogger<ApprovedSecurityCreationHandler>.Instance, store, canonical, events, validator);
        var workbench = new SecurityMasterWorkbenchCommandService(events, new PostgresOperatorOverridesStore(options),
            Substitute.For<ISecurityMasterConflictAuthorityPolicy>(), Substitute.For<ISecurityMasterConflictService>(),
            Substitute.For<ISecurityMasterWorkbenchQueryService>(), workflows, revisions,
            restatement, Substitute.For<IAffectedLedgerBookResolver>(), [handler], NullLogger<SecurityMasterWorkbenchCommandService>.Instance,
            projectionStore: store, governanceRequirements: GovernanceRequirementsFor.Institutional(byProductionComposition: true),
            createValidator: validator, impactScope: access);
        var service = new SecurityMasterImportBatchService(revisions, planner, workbench, workflows, ledger, validator, store, access);
        var maker = new SecurityRateRepairActor(scope.TenantId, scope.CompanyId, "maker", true);
        var reviewer = maker with { Actor = "checker" };
        var accounting = await service.GetAccountingScopeAsync(source, ct);
        var batchId = Guid.NewGuid();
        var prefix = "M" + batchId.ToString("N")[..5].ToUpperInvariant();
        var file = "Ticker,Name,AssetClass,Currency\nBAD,Incomplete listing,Equity,\n"
            + string.Join('\n', Enumerable.Range(1, count).Select(i => $"{prefix}{i:D3},Listing {i},Equity,USD"));
        var request = new StartSecurityImportRequest(batchId, source, file, ".csv", Enumerable.Range(3, count).ToArray());
        var result = await service.StageAsync(request, accounting, maker, ct);
        result.Plan.ParseRefusals.Should().ContainSingle().Which.SourceRowNumber.Should().Be(2);
        var draft = result.Review;
        draft.Rows.Should().HaveCount(count, result.Plan.Rows.First().Message ?? string.Join(", ", result.Plan.Rows.First().Issues.Select(i => i.Code)));
        draft.Rows.Should().OnlyContain(row => row.State == "Draft");
        draft.UnstagedRows.Should().BeEmpty();
        draft.Rows[0].Advisories.Should().Contain(issue => issue.Contains("SM_PRICING_SOURCE_MISSING"));
        draft.Rows.Select(r => r.WorkflowId).Distinct().Should().HaveCount(count);
        var first = draft.Rows[0];
        if (count < 10)
        {
            (await service.StageAsync(request, accounting, maker, ct)).Review.ReviewSha256.Should().Be(draft.ReviewSha256);
            await FluentActions.Invoking(() => service.StageAsync(request with { FileContent = file + "\n" }, accounting, maker, ct))
                .Should().ThrowAsync<SecurityImportConflictException>();
            await FluentActions.Invoking(() => service.StageAsync(request with { EligibleRows = [3] }, accounting, maker, ct))
                .Should().ThrowAsync<SecurityImportConflictException>();
            await FluentActions.Invoking(() => service.ExecuteAsync(batchId, "submit", new(draft.ReviewSha256, "Offerings", maker.Actor), maker, ct))
                .Should().ThrowAsync<ArgumentException>();
            await FluentActions.Invoking(() => workbench.SubmitForApprovalAsync(new(first.Security.SecurityId, first.RevisionId,
                maker.Actor, "Attempt close binding", accounting.FundProfileId, source, before.Version, reviewer.Actor), ct))
                .Should().ThrowAsync<ArgumentException>();
            var states = new[] { SecurityMasterRevisionStateDto.Draft };
            (await revisions.ListForReviewAsync(states, 1, first.Security.SecurityId, scope, ct)).Should().ContainSingle();
            var other = scope with { CompanyId = "other-company" };
            (await revisions.ListForReviewAsync(states, 1, first.Security.SecurityId, other, ct)).Should().BeEmpty();
            (await revisions.ListForReviewAsync(states, 1000, null, other, ct)).Should()
                .NotContain(r => r.ImportMember != null && r.ImportMember.BatchId == batchId);
            (await revisions.ListForReviewAsync(states, 1, first.Security.SecurityId, null, ct)).Should().BeEmpty();
            access.GetRequired().Returns(other);
            await FluentActions.Invoking(() => workbench.DiscardRevisionAsync(
                new(first.Security.SecurityId, first.RevisionId, "other-steward", "Unrelated company"), ct))
                .Should().ThrowAsync<SecurityMasterRevisionStateException>();
            (await revisions.GetAsync(first.RevisionId, ct))!.State.Should().Be(SecurityMasterRevisionStateDto.Draft);
            await FluentActions.Invoking(() => service.GetAsync(batchId, maker with { CompanyId = "other-company" }, ct))
                .Should().ThrowAsync<KeyNotFoundException>();
            (await authority.ResolveAsync(first.RevisionId, maker.Actor, ct)).Should().BeNull();
            access.GetRequired().Returns(scope);
        }
        var submitted = await service.ExecuteAsync(batchId, "submit", new(draft.ReviewSha256, "Offerings", reviewer.Actor), maker, ct);
        CheckState(submitted, "Submitted");
        if (count < 10)
        {
            await FluentActions.Invoking(() => service.ExecuteAsync(batchId, "approve", new(draft.ReviewSha256, "Reviewed"), reviewer, ct))
                .Should().ThrowAsync<SecurityImportConflictException>();
            await FluentActions.Invoking(() => service.ExecuteAsync(batchId, "approve", new(submitted.ReviewSha256, "Reviewed"), maker, ct))
                .Should().ThrowAsync<ArgumentException>();
            var wrong = await service.ExecuteAsync(batchId, "approve", new(submitted.ReviewSha256, "Reviewed"), maker with { Actor = "other" }, ct);
            wrong.Rows.Should().OnlyContain(r => r.State == "Submitted" && r.Error != null);
        }
        var approved = await service.ExecuteAsync(batchId, "approve", new(submitted.ReviewSha256, "Reviewed file"), reviewer, ct);
        CheckState(approved, "Approved");
        (await events.LoadAsync(first.Security.SecurityId, ct)).Should().BeEmpty();
        if (introduceConflict)
        {
            var id = Guid.NewGuid();
            await canonical.CreateAsync(first.Security with
            {
                SecurityId = id,
                Identifiers = [new(SecurityIdentifierKind.InternalCode, $"X{id:N}", true, first.Security.EffectiveFrom),
                    first.Security.Identifiers.Single() with { IsPrimary = false }]
            }, ct);
            await FluentActions.Invoking(() => workbench.PublishRevisionAsync(
                    new(first.Security.SecurityId, first.RevisionId, maker.Actor, reviewer.Actor), ct))
                .Should().ThrowAsync<SecurityMasterPublishFailedException>();
        }
        var published = await service.ExecuteAsync(batchId, "publish", new(approved.ReviewSha256, ""), maker, ct);
        if (introduceConflict)
        {
            published.Rows.First().State.Should().Be("Approved");
            published.Rows.First().Error.Should().NotBeNullOrWhiteSpace();
            published.Rows.Last().State.Should().Be("Published");
            (await events.LoadAsync(first.Security.SecurityId, ct)).Should().BeEmpty();
            return;
        }
        CheckState(published, "Published");
        (await service.ExecuteAsync(batchId, "publish", new(published.ReviewSha256, ""), maker, ct)).ReviewSha256.Should().Be(published.ReviewSha256);
        foreach (var row in published.Rows)
            (await events.LoadAsync(row.Security.SecurityId, ct)).Should().ContainSingle();
        (await workflows.GetAsync(source, ct))!.Version.Should().Be(before.Version);
        var review = (await workflows.GetAsync(first.WorkflowId, ct))!;
        review.SubjectRevisionId.Should().Be(first.RevisionId);
        review.SubjectEvidenceSha256.Should().Be(published.FileSha256);
        review.SubjectEvidenceId.Should().Be($"security-import:{batchId:D}:3");

        static void CheckState(SecurityImportReview review, string expected)
        {
            review.Rows.Where(row => row.Error != null).Select(row => row.Error).Distinct().Should().BeEmpty();
            review.Rows.Select(row => row.State).Distinct().Should().Equal(expected);
        }
    }
}
