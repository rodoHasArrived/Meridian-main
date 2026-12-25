using FluentAssertions;
using Meridian.Contracts.Reconciliation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Storage.Archival;
using Xunit;

namespace Meridian.Tests.Reconciliation;

public sealed partial class StatementRunWorkflowServiceTests
{
    private static StatementToleranceRulesDto CustodyCashRules(decimal absoluteCash) => new(
        [new StatementCashToleranceRuleDto("custody-cash", absoluteCash, null, 4m)],
        [new StatementPositionToleranceRuleDto("custody-position", 0m, 0m, 0m)],
        [new StatementTransactionToleranceRuleDto("custody-transaction", 0.01m, 0m, 0m)]);

    [Fact]
    public async Task GovernedProfileRevision_ReachesTheNextRunAndLeavesTheEarlierRunOnItsVersion()
    {
        var store = new StatementToleranceProfileStore(Path.Combine(_root, "profiles"));
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash", CustodyCashRules(1m), "Custodian cash"), "controller");
        var artifacts = new InMemoryStatementRunMatchArtifactStore();
        var populations = new InternalReconciliationPopulations([], [
            new("internal-cash", "EXT-1", "USD", 1000m, "internal:cash", new DateOnly(2026, 5, 30))], []);
        var workflow = CreateGovernedWorkflow(populations, store, artifacts);

        var before = await workflow.CreateAsync(Request(await WriteStatementAsync("cash-v1.csv", "EXT-1,,0,0,1005,cash,2026-05-31,,USD,,"), "custody-cash"));

        before.Breaks.Should().NotBeEmpty("a $5 difference is outside the $1 tolerance of version 1");
        (await artifacts.GetAsync(before.Import.ImportId))!.ExecutedTolerancePolicy!.Version.Should().Be(1);

        var proposed = await store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(1, CustodyCashRules(10m), "Custodian reports rounded cash", AcknowledgeLoosening: true),
            "controller");
        var pending = await workflow.CreateAsync(Request(await WriteStatementAsync("cash-pending.csv", "EXT-1,,0,0,1007,cash,2026-05-31,,USD,,"), "custody-cash"));
        (await artifacts.GetAsync(pending.Import.ImportId))!.ExecutedTolerancePolicy!.Version.Should().Be(1,
            "a loosening waiting for approval reaches no run");
        await store.ApproveAsync("custody-cash",
            new ApproveStatementToleranceRevisionRequest(2, proposed.Pending!.ProposalId!, "Reviewed", new DateOnly(2026, 5, 1), AcknowledgeEarlierPeriods: true),
            "second-controller");

        var after = await workflow.CreateAsync(Request(await WriteStatementAsync("cash-v2.csv", "EXT-1,,0,0,1006,cash,2026-05-31,,USD,,"), "custody-cash"));

        var afterArtifact = (await artifacts.GetAsync(after.Import.ImportId))!;
        afterArtifact.ExecutedTolerancePolicy!.Version.Should().Be(2, "the same running service applies the saved version without a restart");
        afterArtifact.MatchCount.Should().Be(1);
        after.Breaks.Should().BeEmpty();
        (await artifacts.GetAsync(before.Import.ImportId))!.ExecutedTolerancePolicy!.Version.Should().Be(1,
            "a revision never rewrites what an earlier run recorded");
    }

    [Fact]
    public async Task RunWithoutAProfile_UsesTheGovernedDefault()
    {
        var store = new StatementToleranceProfileStore(Path.Combine(_root, "profiles"));
        var artifacts = new InMemoryStatementRunMatchArtifactStore();
        var workflow = CreateGovernedWorkflow(InternalReconciliationPopulations.Empty, store, artifacts);

        var result = await workflow.CreateAsync(Request(await WriteStatementAsync("default.csv", "EXT-1,,0,0,1005,cash,2026-05-31,,USD,,"), toleranceProfileId: ""));

        (await artifacts.GetAsync(result.Import.ImportId))!.ExecutedTolerancePolicy!.ProfileId
            .Should().Be(StatementToleranceProfile.DefaultProfileId);
    }

    [Fact]
    public async Task TotalAboveTheProfileLimit_OpensACaseAboutTheRunNotAnInternalRecord()
    {
        var store = new StatementToleranceProfileStore(Path.Combine(_root, "profiles"));
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash",
            CustodyCashRules(10m) with { AbsorbedVarianceCap = 1m }, "Custodian cash"), "controller");
        var workflow = CreateGovernedWorkflow(new InternalReconciliationPopulations([], [
            new("internal-cash", "EXT-1", "USD", 1000m, "internal:cash", new DateOnly(2026, 5, 31))], []),
            store, new InMemoryStatementRunMatchArtifactStore());

        var result = await workflow.CreateAsync(Request(
            await WriteStatementAsync("cash-limit.csv", "EXT-1,,0,0,1005,cash,2026-05-31,,USD,,"), "custody-cash"));

        var runId = result.Import.ImportId;
        result.Breaks.Should().ContainSingle().Which.BreakCode.Should().Be(StatementToleranceAbsorption.AggregateExceededBreakCode);
        var item = result.Cases.Should().ContainSingle().Subject;
        var link = $"/api/workstation/reconciliation/statement-runs/{Uri.EscapeDataString(runId)}#match-summary";
        var attachment = item.Attachments.Should().ContainSingle().Subject;
        attachment.EvidenceKind.Should().Be("ToleranceAggregate");
        attachment.SourceSystem.Should().Be("meridian-statement-matcher");
        attachment.ContentHash.Should().MatchRegex("^[0-9A-Fa-f]{64}$");
        attachment.Route.Should().Be(link);
        item.EvidenceReferences.Should().BeEquivalentTo(
        [
            link, $"tolerance-aggregate:{runId}", $"tolerance-aggregate-hash:{attachment.ContentHash}",
            $"statement-row:{runId}:2", "internal-record:internal:cash"
        ], "the case cites the matches on both sides and no record that does not exist");
        item.History.Should().ContainSingle().Which.Note.Should().Contain("accepted inside tolerance");
        item.AuditEvents.Should().ContainSingle().Which.EventType.Should().Be("ToleranceAggregateCaseCreated");
        item.CommentThreads.Should().ContainSingle().Which.ThreadId.Should().Be("tolerance-aggregate-intake");
        item.BreakExplanation!.LedgerImpact.Should().Contain("stay matched").And.NotContain("unmatched");
        item.Reason.Should().Contain("more than the profile's limit");
    }

    private StatementRunWorkflowService CreateGovernedWorkflow(
        InternalReconciliationPopulations populations, IStatementToleranceProfileProvider profiles, InMemoryStatementRunMatchArtifactStore artifacts)
    {
        var imports = new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter());
        return new(imports,
            new JsonReconciliationCaseStore(_root, new AtomicFileWriterAdapter()),
            new JsonReconciliationBreakStore(_root, new AtomicFileWriterAdapter()),
            new CsvBrokerStatementService(imports),
            new StatementReconciliationContextAdapter(new StatementReconciliationService()),
            Populations(populations), null, profiles,
            new InMemoryStatementRunRecoveryRepository(), artifacts,
            caseworkCommitStore: EmptyEphemeralStatementCaseworkCommitStore.Instance);
    }
}
