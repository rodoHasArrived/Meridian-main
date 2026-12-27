using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Rebuild;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// A steward imports a Japanese listing alongside an incomplete listing. Only the expressly
/// denominated security may reach the canonical record through the Institutional approval path.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SecurityMasterImportGovernancePostgresTests(SecurityMasterDatabaseFixture fixture)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    [SecurityMasterDatabaseFact]
    public async Task MixedCurrencyEvidence_StagesOneDraft_AndReplaysTheIndependentlyPublishedYenListing()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var options = fixture.Options;
        var events = new PostgresSecurityMasterEventStore(options);
        var snapshots = new PostgresSecurityMasterSnapshotStore(options);
        var store = new PostgresSecurityMasterStore(options);
        var revisions = new PostgresSecurityMasterRevisionStore(options);
        var rebuilder = new SecurityMasterAggregateRebuilder(events, snapshots);
        using var canonical = new SecurityMasterService(events, snapshots, store, rebuilder, options,
            NullLogger<SecurityMasterService>.Instance,
            canonicalWriteScope: new PostgresSecurityMasterCanonicalWriteScope(options), revisionStore: revisions);
        var validator = new SecurityMasterCreateValidator(canonical);
        var planner = new SecurityMasterImportPlanner(new SecurityMasterCsvParser(), store, validator);
        var query = new SecurityMasterQueryService(events, store, rebuilder);
        const string file = """
            Ticker,Name,AssetClass,Currency
            SMNOCUR,Undenominated listing,Equity,

            SMYEN,Yen common stock,Equity,JPY
            """;
        const string maker = "synthetic.steward";
        const string reviewer = "synthetic.reviewer";

        var preview = await planner.PlanAsync(file, ".csv", maker, ct);
        preview.ParseRefusals.Should().ContainSingle().Which.SourceRowNumber.Should().Be(2);
        var eligible = preview.Rows.Should().ContainSingle().Which;
        eligible.SourceRowNumber.Should().Be(4);
        eligible.PendingRevisionId.Should().BeNull();
        eligible.Disposition.Should().Be(SecurityMasterImportRowDisposition.Create);
        (await query.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, "SMYEN", null, ct)).Should().BeNull();

        var governance = GovernanceRequirementsFor.NonProduction(new MutableWorkbenchOptionsMonitor(
            new SecurityMasterWorkbenchOptions { GovernanceProfile = SecurityMasterGovernanceProfile.Institutional }));
        var workflowId = Guid.NewGuid();
        var workflow = Substitute.For<IOperationsContinuityWorkflowService>();
        workflow.SubmitForApprovalAsync(workflowId, Arg.Any<OperationsSubmitApprovalRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(new OperationsTransitionResultDto(true, null, null, null, [], [], 1));
        workflow.ApproveWorkflowAsync(workflowId, Arg.Any<OperationsApprovalDecisionRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(new OperationsTransitionResultDto(true, null, null, null, [], [], 2));
        var restatement = Substitute.For<IPeriodAwareRestatementResolver>();
        restatement.ResolveAsync(Arg.Any<SecurityMasterRevisionPublishedEvent>(), Arg.Any<CancellationToken>())
            .Returns(new SecurityMasterRestatementDecision(false, []));
        var handler = new ApprovedSecurityCreationHandler(revisions, NullLogger<ApprovedSecurityCreationHandler>.Instance, store, canonical);
        var workbench = new SecurityMasterWorkbenchCommandService(events, new PostgresOperatorOverridesStore(options),
            Substitute.For<ISecurityMasterConflictAuthorityPolicy>(), Substitute.For<ISecurityMasterConflictService>(),
            Substitute.For<ISecurityMasterWorkbenchQueryService>(), workflow, revisions,
            restatement, Substitute.For<IAffectedLedgerBookResolver>(), [handler], NullLogger<SecurityMasterWorkbenchCommandService>.Instance,
            projectionStore: store, governanceRequirements: governance, createValidator: validator);

        var staged = await planner.PlanAsync(file, ".csv", maker, async (request, token) =>
            (await workbench.ProposeSecurityCreationAsync(new(request, null, "Synthetic offering terms", maker), token)).RevisionId, ct);
        var revisionId = staged.Rows.Should().ContainSingle().Which.PendingRevisionId!.Value;
        var draft = (await revisions.GetAsync(revisionId, ct))!;
        draft.State.Should().Be(SecurityMasterRevisionStateDto.Draft);
        var securityId = draft.SecurityId;
        (await events.LoadAsync(securityId, ct)).Should().BeEmpty();

        await workbench.SubmitForApprovalAsync(new(securityId, revisionId, maker, "Review offering terms",
            WorkflowId: workflowId, ExpectedWorkflowVersion: 0, Reviewer: reviewer), ct);
        var approval = new ApproveSecurityMasterRevisionRequest(securityId, revisionId, workflowId, 1, reviewer, reviewer,
            "Currency matches offering terms", "rp-sm");
        await FluentActions.Invoking(() => workbench.ApproveRevisionAsync(approval with { Actor = maker, Reviewer = maker }, ct))
            .Should().ThrowAsync<ArgumentException>();
        (await events.LoadAsync(securityId, ct)).Should().BeEmpty();
        await workbench.ApproveRevisionAsync(approval, ct);
        var published = await workbench.PublishRevisionAsync(new(securityId, revisionId, "synthetic.publisher", reviewer), ct);

        published.CanonicalMerge!.Outcome.Should().Be(SecurityMasterCanonicalMergeOutcomeKind.Merged);
        (await revisions.GetAsync(revisionId, ct))!.State.Should().Be(SecurityMasterRevisionStateDto.Published);
        (await store.GetProjectionAsync(securityId, ct))!.Provenance.GetProperty("sourceRecordId").GetString()
            .Should().Be(revisionId.ToString("D"));
        var creation = (await events.LoadAsync(securityId, ct)).Should().ContainSingle().Which;
        creation.EventType.Should().Be("SecurityCreated");
        SecurityMasterEventPayloads.ApprovedRevisionId(creation.Metadata).Should().Be(revisionId);
        var routed = (await new PostgresSecurityMasterChangeOutbox(options).ListAsync(securityId, ct)).Single();
        routed.RestatementDecisionJson.Should().Contain(revisionId.ToString()).And.Contain("restatementRequired").And.NotContain("pendingRevisionId");
        var historical = await query.GetRecordedByIdAsOfAsync(securityId, DateTimeOffset.UtcNow, ct);
        historical!.Currency.Should().Be("JPY");
        historical.Identifiers.Should().ContainSingle(identifier => identifier.Value == "SMYEN");
        (await query.GetRecordedByIdAsOfAsync(securityId, DateTimeOffset.UnixEpoch, ct)).Should().BeNull();
        (await query.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, "SMNOCUR", null, ct)).Should().BeNull();
    }

    [SecurityMasterDatabaseFact]
    public async Task FileWithOneInvalidRow_StagesFiveHundredIndependentDrafts_WithoutPublishingAnySecurity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        var options = fixture.Options;
        var events = new PostgresSecurityMasterEventStore(options);
        var snapshots = new PostgresSecurityMasterSnapshotStore(options);
        var store = new PostgresSecurityMasterStore(options);
        var revisions = new PostgresSecurityMasterRevisionStore(options);
        var rebuilder = new SecurityMasterAggregateRebuilder(events, snapshots);
        using var canonical = new SecurityMasterService(events, snapshots, store, rebuilder, options,
            NullLogger<SecurityMasterService>.Instance,
            canonicalWriteScope: new PostgresSecurityMasterCanonicalWriteScope(options), revisionStore: revisions);
        var validator = new SecurityMasterCreateValidator(canonical);
        var planner = new SecurityMasterImportPlanner(new SecurityMasterCsvParser(), store, validator);
        var workbench = new SecurityMasterWorkbenchCommandService(events, new PostgresOperatorOverridesStore(options),
            Substitute.For<ISecurityMasterConflictAuthorityPolicy>(), Substitute.For<ISecurityMasterConflictService>(),
            Substitute.For<ISecurityMasterWorkbenchQueryService>(), Substitute.For<IOperationsContinuityWorkflowService>(), revisions,
            Substitute.For<IPeriodAwareRestatementResolver>(), Substitute.For<IAffectedLedgerBookResolver>(), [],
            NullLogger<SecurityMasterWorkbenchCommandService>.Instance, projectionStore: store,
            governanceRequirements: GovernanceRequirementsFor.Institutional(byProductionComposition: true), createValidator: validator);
        const string maker = "staging.operator";
        var prefix = "Z" + Guid.NewGuid().ToString("N")[..5].ToUpperInvariant();
        var rows = Enumerable.Range(1, 501).Select(i => i == 223 ? "BAD,Incomplete listing,Equity,"
            : $"{prefix}{i:D3},Listing {i},Equity,USD");
        var file = "Ticker,Name,AssetClass,Currency\n" + string.Join('\n', rows);
        var plan = await planner.PlanAsync(file, ".csv", maker, async (request, token) =>
            (await workbench.ProposeSecurityCreationAsync(new(request, null, "Reviewed listing file", maker), token)).RevisionId, ct);

        plan.ParseRefusals.Should().ContainSingle().Which.SourceRowNumber.Should().Be(224);
        plan.Rows.Should().HaveCount(500).And.OnlyContain(row =>
            row.Disposition == SecurityMasterImportRowDisposition.Create && row.PendingRevisionId != null);
        plan.Rows.Select(row => row.PendingRevisionId).Distinct().Should().HaveCount(500);
        foreach (var row in plan.Rows)
        {
            var draft = (await revisions.GetAsync(row.PendingRevisionId!.Value, ct))!;
            draft.State.Should().Be(SecurityMasterRevisionStateDto.Draft);
            draft.DraftedBy.Should().Be(maker);
            (await store.GetProjectionAsync(draft.SecurityId, ct)).Should().BeNull();
        }
    }
}
