using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Contracts.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Strategies.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Reconciliation;

public sealed class StatementManualMatchingTests
{
    private static readonly DateOnly TradeDate = new(2026, 5, 8);
    private static readonly DateTimeOffset Now = new(2026, 5, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly StatementMatchCandidateDto[] Split =
    [
        Row("source", "120500.00", true),
        Row("entry-a", "120000"),
        Row("entry-b", "500.00")
    ];

    private static StatementMatchCandidateDto Row(string id, string amount, bool source = false) =>
        new(id, 1, source, id, amount, "USD", "settlement", TradeDate, null, "0", id);

    private static StatementManualMatchWorkspaceDto Workspace(params StatementMatchCandidateDto[] rows) =>
        new("run", "account", "custodian", rows, [], true);

    private static StatementManualMatchRequestDto Select(params StatementMatchCandidateDto[] rows) =>
        new(rows.Select(item => new StatementMatchSelectionDto(item.BreakId, item.Version)).Distinct().ToArray(), "Combined settlement");

    [Fact]
    public void Projection_binds_whole_candidate_to_one_verified_run_and_account()
    {
        var scope = new StatementAccountingScope("fund", Guid.NewGuid(), Guid.NewGuid(), TradeDate);
        var import = new CanonicalStatementImport("run", "custodian", TradeDate, Now, "sample.csv", "source", 1, 1)
        { AccountingScope = scope, FundAccountId = "account", ExternalAccountId = "custody" };
        var match = new RetainedStatementMatchEvidence("Candidate", "Needs review", null, "Net amount", [],
            [new("s", "run:1", null, TradeDate, TradeDate.AddDays(2), "0", "120500", "USD", TransactionType: "settlement", ExternalTransactionId: " BRK-778 ")],
            [new("l", "internal:journal:a", null, TradeDate, null, "0", "120000", "USD", TransactionType: "settlement")], []);
        var run = new StatementRunWorkflowResult(import,
            [new("source", "run", "run", "run:1", "TRANSACTION_CANDIDATE", "settlement", 500, 0, true, Now, "Open")], [])
        {
            MatchArtifactSha256 = new string('a', 64),
            CaseMatchEvidence = new Dictionary<string, RetainedStatementMatchEvidence> { ["source"] = match }
        };
        var row = new ReconciliationBreakQueueItem("case", "run", "Statement", ReconciliationBreakCategory.ExternalStatementMismatch,
            ReconciliationBreakQueueStatus.Open, 500m, "Settlement", null, Now, Now,
            FundAccountId: "account", Version: 1, SourceType: "statement", SourceImportId: "run", SourceBreakId: "source",
            LedgerBookId: scope.LedgerBookId, AccountingPeriodId: scope.AccountingPeriodId.ToString("D"), AsOfDate: TradeDate)
        {
            FundProfileId = "fund",
            StatementEvidence = new("run", run.MatchArtifactSha256, new("policy", 1, TradeDate, "version"), match)
        };
        var workspace = StatementManualMatching.Project(run,
            [row, row with { BreakId = "other", FundAccountId = "another" }, row with { BreakId = "legacy", StatementEvidence = null }], true);
        workspace.Candidates.Select(item => item.Amount).Should().Equal("120500", "120000");
        workspace.Candidates.Should().OnlyContain(item => item.BreakId == "case");
        workspace.Candidates.Select(item => item.SettlementDate).Should().Equal(TradeDate.AddDays(2), null);
        workspace.Candidates.Select(item => item.ExternalTransactionId).Should().Equal("BRK-778", null);
        StatementManualMatching.Project(run with { MatchArtifactSha256 = "changed" }, [row], true).Candidates.Should().BeEmpty();
    }

    [Fact]
    public void Many_to_many_preserves_exact_amounts_and_resumes_only_the_same_operator_command()
    {
        var rows = new[] { Row("a", "0.1", true), Row("b", "0.2", true), Row("c", "0.25"), Row("d", "0.05") };
        var match = StatementManualMatching.Prepare(Workspace(rows), Select(rows), "analyst", Now);
        match.Members.Should().HaveCount(4);
        var saved = Workspace() with { Groups = [match] };
        StatementManualMatching.Prepare(saved, Select([.. rows.Reverse()]), "analyst", Now.AddHours(1)).Should().Be(match);
        Assert.Throws<InvalidOperationException>(() => StatementManualMatching.Prepare(saved, Select(rows), "another", Now));
        StatementManualMatching.Residual([Row("a", "10000000000000000", true), Row("b", "0.00000000000000000001", true),
            Row("c", "10000000000000000")], row => row.Amount).Should().Be("0.00000000000000000001");
    }

    [Fact]
    public void One_security_named_differently_on_each_side_can_still_be_matched()
    {
        var statement = Row("statement", "-1000", true) with { Symbol = "037833100", ComparedAs = "AAPL" };
        var ledger = Row("ledger", "-1000") with { Symbol = "AAPL" };

        StatementManualMatching.Prepare(Workspace(statement, ledger), Select(statement, ledger), "analyst", Now)
            .Members.Select(item => item.Symbol).Should().Equal("AAPL", "037833100");
        JsonSerializer.Serialize(ledger).Should().NotContainAny(["ComparedAs", "SettlementDate", "ExternalTransactionId"],
            "a match retained earlier keeps its bytes");
    }

    [Fact]
    public void Rejects_stale_unbalanced_duplicate_or_incompatible_selections()
    {
        var workspace = Workspace(Split);
        Assert.Throws<InvalidOperationException>(() => StatementManualMatching.Prepare(workspace,
            Select(Split[0] with { Version = 2 }, Split[1], Split[2]), "analyst", Now));
        Assert.Throws<ArgumentException>(() => StatementManualMatching.Prepare(workspace, Select(Split[0], Split[1]), "analyst", Now));
        Assert.Throws<ArgumentException>(() => StatementManualMatching.Prepare(workspace,
            new([new("source", 1), new("source", 1)], "reason"), "analyst", Now));
        foreach (var invalid in new[] { Split[0] with { Currency = "CAD" }, Split[0] with { Quantity = "1" },
                     Split[0] with { Symbol = "ETF" }, Split[0] with { Amount = "NaN" }, Split[0] with { Activity = "fee" } })
            Assert.Throws<ArgumentException>(() => StatementManualMatching.Prepare(
                Workspace(invalid, Split[1], Split[2]), Select(Split), "analyst", Now));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Split_commit_is_version_guarded_atomic_and_replayable_after_restart(bool changeOneCase)
    {
        var scope = new ReconciliationBreakQueueScope("tenant", "company");
        var root = Path.Combine(Path.GetTempPath(), $"manual-match-{Guid.NewGuid():N}");
        IReconciliationBreakQueueRepository Open() => new FileReconciliationBreakQueueRepository(
            root, NullLogger<FileReconciliationBreakQueueRepository>.Instance);
        try
        {
            var queue = Open();
            foreach (var row in Split)
            {
                await queue.CreateIfMissingAsync(scope, new ReconciliationBreakQueueItem(row.BreakId, "run", "Statement",
                    ReconciliationBreakCategory.CashMismatch, ReconciliationBreakQueueStatus.Open, 0m,
                    "Unmatched settlement", null, Now, Now, SourceType: "statement", SourceImportId: "run",
                    SourceBreakId: "break:" + row.BreakId)
                { TenantId = scope.TenantId, CompanyId = scope.CompanyId });
            }
            var group = StatementManualMatching.Prepare(Workspace(Split), Select(Split), "analyst", Now);
            var command = StatementManualMatching.BuildCommand(group);
            JsonSerializer.Deserialize<ReconciliationBulkCaseworkRequest>(JsonSerializer.Serialize(command))!
                .ManualMatchGroup.Should().BeNull("the browser cannot inject a match into ordinary bulk requests");
            var preview = await queue.ApplyBulkCaseworkAsync(scope, command with
            {
                DryRun = true,
                CommandId = command.PreviewBulkActionId!,
                IdempotencyKey = command.PreviewBulkActionId!,
                PreviewBulkActionId = null
            });
            preview.SucceededCount.Should().Be(3);
            if (changeOneCase)
                await queue.ApplyCaseworkCommandAsync(scope, new ReconciliationCaseworkCommand(
                    "entry-b", ReconciliationCaseworkAction.Assign, "other", "assign", "assign", "test", 1, Assignee: "other"));

            var result = await queue.ApplyBulkCaseworkAsync(scope, command);
            result.SucceededCount.Should().Be(changeOneCase ? 0 : 3);
            var restarted = Open();
            var replay = await restarted.ApplyBulkCaseworkAsync(scope, command);
            replay.SucceededCount.Should().Be(result.SucceededCount);
            var cases = await restarted.GetAllAsync(scope);
            cases.Should().HaveCount(3);
            if (changeOneCase)
                cases.Should().OnlyContain(item => item.ManualMatchGroup == null && item.Status == ReconciliationBreakQueueStatus.Open);
            else
            {
                cases.Should().OnlyContain(item => item.Status == ReconciliationBreakQueueStatus.Resolved
                    && item.ResolvedBy == "analyst" && item.ManualMatchGroup != null
                    && item.ManualMatchGroup.MatchGroupId == group.MatchGroupId && item.ManualMatchGroup.Members.Count == 3);
                cases.All(StatementCaseworkHandoffObligation.HasPending).Should().BeTrue();
                var closeScope = new ReconciliationCaseworkCloseScopeDto("fund", Guid.NewGuid(), Guid.NewGuid(), TradeDate);
                async Task<ReconciliationBreakQueueItem> CompleteAsync(ReconciliationBreakQueueItem item, string commandId)
                {
                    var completion = await restarted.ApplyCaseworkCommandAsync(scope, new ReconciliationCaseworkCommand(
                        item.BreakId, ReconciliationCaseworkAction.LinkEvidence, "checker",
                        StatementCaseworkHandoffObligation.CreateCompletionCommandId(commandId), commandId,
                        StatementCaseworkHandoffObligation.CompletionSource, item.Version, CausationId: commandId,
                        EvidenceLinks: [StatementCaseworkHandoffObligation.CreateCompletedMarker(commandId)])
                    { CloseScope = closeScope });
                    completion.Status.Should().Be(ReconciliationBreakQueueTransitionStatus.Success, completion.Error);
                    return completion.Item!;
                }

                var member = await CompleteAsync(cases.First(), $"{group.MatchGroupId}:{cases.First().BreakId}");
                var signed = await restarted.ApplyCaseworkCommandAsync(scope, new ReconciliationCaseworkCommand(
                    member.BreakId, ReconciliationCaseworkAction.SignOff, "checker", "signed", "signed", "test", member.Version));
                signed.Status.Should().Be(ReconciliationBreakQueueTransitionStatus.Success, signed.Error);
                member = await CompleteAsync(signed.Item!, "signed");
                member.ManualMatchGroup!.MatchGroupId.Should().Be(group.MatchGroupId);
                var reopened = await restarted.ApplyCaseworkCommandAsync(scope, new ReconciliationCaseworkCommand(
                    member.BreakId, ReconciliationCaseworkAction.Reopen, "checker", "reopen", "reopen", "test",
                    member.Version, Reason: "Settlement reversed", Privileged: true));
                reopened.Status.Should().Be(ReconciliationBreakQueueTransitionStatus.Success, reopened.Error);
                reopened.Item!.ManualMatchGroup.Should().BeNull();
                (await restarted.GetAuditHistoryAsync(scope, member.BreakId)).Should()
                    .Contain(entry => entry.BeforePayload != null && entry.BeforePayload.Contains(group.MatchGroupId));
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
