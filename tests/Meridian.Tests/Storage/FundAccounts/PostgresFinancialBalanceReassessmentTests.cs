using FluentAssertions;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Meridian.Storage.FundAccounts;
using Npgsql;
using static Meridian.Tests.Contracts.FinancialSyncFixtures;

namespace Meridian.Tests.Storage.FundAccounts;

public sealed partial class PostgresFinancialSyncStoreTests
{
    [FundAccountDatabaseFact]
    public async Task LateStatements_ModificationsAndRemovals_ChangeProofWithoutRewritingSync()
    {
        var request = await MappedAsync("bank");
        var account = request.Accounts.Single().AccountId;
        var access = new FinancialMonitorScope(request.Scope, request.Accounts);
        var run = await ExecuteAsync(request, R1);
        async Task<FinancialRunDetail> Inspect() => (await Store().DetailAsync(access, run.RunId, default))!;
        Task<int> Refresh() => Store().ReassessBalancesAsync(access, "worker", default);
        var original = await Inspect();
        original.Run.Verification.Should().Be(FinancialVerification.Unavailable);
        original.BalanceRefreshPending.Should().BeTrue();
        (await Refresh()).Should().Be(1);
        (await Inspect()).BalanceAssessments.Single().Reason.Should().Be(FinancialBalanceReason.MissingClosing);
        await StatementAsync(account, Date.AddDays(-1), 1, 1000);
        var close = await StatementAsync(account, Date, 1, 1074.90m);
        var stale = await Inspect();
        stale.BalanceRefreshPending.Should().BeTrue();
        stale.BalanceAssessments.Should().BeEmpty();

        (await Task.WhenAll(Refresh(), Refresh())).Sum().Should().Be(1);
        var first = (await Inspect()).BalanceAssessments.Single();
        first.Control.ClosingBatchId.Should().Be(close);
        first.Control.Verification.Should().Be(FinancialVerification.Verified);
        first.Control.Inflows.Should().Be(100);
        first.Control.Outflows.Should().Be(25.10m);
        first.MovementCount.Should().Be(2);
        first.FeedReceiptId.Should().Be(run.ReceiptId!.Value);
        (await Refresh()).Should().Be(0);

        await ExecuteAsync(request with { CommandId = Guid.NewGuid() }, R2);
        (await Inspect()).BalanceRefreshPending.Should().BeTrue();
        await StatementAsync(account, Date, 2, 1064.90m);
        (await Refresh()).Should().Be(1);
        var second = (await Inspect()).BalanceAssessments.Single();
        second.Control.Verification.Should().Be(FinancialVerification.Variance);
        second.Control.ExpectedClosing.Should().Be(1062.90m);
        second.Control.Variance.Should().Be(2m);
        second.PreviousAssessmentId.Should().Be(first.AssessmentId);
        second.ClosingRevision.Should().Be(2);
        second.CheckpointVersion.Should().Be(2);
        second.EvidenceDigest.Should().NotBe(first.EvidenceDigest);

        await ExecuteAsync(request with { CommandId = Guid.NewGuid() }, R3);
        await StatementAsync(account, Date, 3, 1072.90m);
        await Refresh();
        var final = await Inspect();
        final.Run.Should().Be(original.Run);
        final.Controls.Should().Equal(original.Controls);
        final.BalanceRefreshPending.Should().BeFalse();
        var latest = final.BalanceAssessments.Single();
        latest.PreviousAssessmentId.Should().Be(second.AssessmentId);
        latest.Control.Verification.Should().Be(FinancialVerification.Verified);
        latest.Control.ExpectedClosing.Should().Be(1072.90m);
        latest.MovementCount.Should().Be(2);
        var history = await Store().ListAsync(access, 0, 10, default);
        history.Should().HaveCount(3);
        var checkpoint = await Store().HealthAsync(access, default);
        checkpoint.CheckpointVersion.Should().Be(3);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Store("another").ReassessBalancesAsync(access, "worker", default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Store().ReassessBalancesAsync(
            access with { Accounts = [request.Accounts[0] with { AccountId = Guid.NewGuid() }] }, "worker", default));
    }

    [FundAccountDatabaseFact]
    public async Task ANewIntermediateCloseSplitsTheWindow_AndBrokenRevisionsNeverFallBack()
    {
        var request = await MappedAsync("bank");
        var account = request.Accounts[0].AccountId;
        var access = new FinancialMonitorScope(request.Scope, request.Accounts);
        var run = await ExecuteAsync(request, R1);
        async Task<IReadOnlyList<FinancialBalanceAssessment>> Refresh()
        {
            await Store().ReassessBalancesAsync(access, "worker", default);
            return (await Store().DetailAsync(access, run.RunId, default))!.BalanceAssessments;
        }
        await StatementAsync(account, Date.AddDays(-1), 1, 1000);
        await StatementAsync(account, Date.AddDays(1), 1, 1074.90m);
        var initial = (await Refresh()).Single();
        initial.Control.Verification.Should().Be(FinancialVerification.Verified);
        await StatementAsync(account, Date, 1, 1074.90m);
        var split = await Refresh();
        split.Should().HaveCount(2);
        split[0].Control.From.Should().Be(Date.AddDays(1));
        split[0].PreviousAssessmentId.Should().Be(initial.AssessmentId);
        split[0].Reason.Should().Be(FinancialBalanceReason.MissingCoverage);
        split[0].Control.Verification.Should().Be(FinancialVerification.Unavailable);
        split[1].Control.Verification.Should().Be(FinancialVerification.Verified);
        await StatementAsync(account, Date, 2, 1074.90m, null);
        var incomplete = await Refresh();
        incomplete.Should().OnlyContain(c => c.Reason == FinancialBalanceReason.MissingTerminalBalance);
        await StatementAsync(account, Date, 2, 1074.90m);
        var ambiguous = await Refresh();
        ambiguous.Should().OnlyContain(c => c.Reason == FinancialBalanceReason.ConflictingStatements &&
            c.Control.Verification == FinancialVerification.Unavailable && c.Control.Variance == null);
        await StatementAsync(account, Date, 3, 1074.90m);
        (await Refresh())[1].Control.Verification.Should().Be(FinancialVerification.Verified);
    }

    [FundAccountDatabaseFact]
    public async Task RedatedMovement_RechecksBothSidesWithoutDuplicatingUnchangedHistory()
    {
        var request = await MappedAsync("bank");
        var access = new FinancialMonitorScope(request.Scope, request.Accounts);
        var account = request.Accounts.Single().AccountId;
        var next = Date.AddDays(1);
        var run = await ExecuteAsync(request, [Page("first", added:
            [Row("wire", -100), Row("other", -50) with { Date = next }])]);
        await StatementAsync(account, Date.AddDays(-1), 1, 1000);
        await StatementAsync(account, Date, 1, 1100);
        await StatementAsync(account, next, 1, 1150);
        await StatementAsync(account, next.AddDays(1), 1, 1150);
        (await Store().ReassessBalancesAsync(access, "worker", default)).Should().Be(3);
        var prior = (await Store().DetailAsync(access, run.RunId, default))!.BalanceAssessments;
        prior.Skip(1).Should().OnlyContain(c => c.Control.Verification == FinancialVerification.Verified);
        var correction = await ExecuteAsync(request with { CommandId = Guid.NewGuid() },
            [Page("second", modified: [Row("wire", -100) with { Date = next }])]);
        correction.Status.Should().Be(FinancialSyncStatus.Completed);
        (await Store().ReassessBalancesAsync(access, "worker", default)).Should().Be(2);
        var current = (await Store().DetailAsync(access, run.RunId, default))!.BalanceAssessments;
        current[0].AssessmentId.Should().Be(prior[0].AssessmentId);
        current[1].Control.Variance.Should().Be(-100);
        current[1].MovementCount.Should().Be(2);
        current[2].Control.Variance.Should().Be(100);
        current[2].MovementCount.Should().Be(0);
        current[2].PreviousAssessmentId.Should().Be(prior[2].AssessmentId);
    }

    [FundAccountDatabaseFact]
    public async Task UndatedRemovalDoesNotInvalidateAnotherAccountOrAFreshOpening()
    {
        var request = await MappedAsync("bank", "other");
        var access = new FinancialMonitorScope(request.Scope, request.Accounts);
        var historical = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-5);
        var run = await ExecuteAsync(request, [Page("first", added:
            [Row("first-deposit", -5) with { Date = historical },
                Row("second-deposit", -5) with { PlaidAccountId = "other", Date = historical }], removed: "orphan")]);
        var store = Store();
        var issue = (await store.DetailAsync(access, run.RunId, default))!.Exceptions.Single();
        var reviewed = await store.DecideAsync(access, run.RunId, run.Version,
            new(issue.IssueId, FinancialReviewAction.Exclude, "operator", "Confirmed missing transaction", DateTimeOffset.UtcNow),
            default);
        (await ExecuteAsync(request, [], new(run.RunId, reviewed.Version, true))).Counts.Excluded.Should().Be(1);
        var baseline = DateOnly.FromDateTime((await store.HealthAsync(access, default)).LastPublishedAt!.Value.UtcDateTime);
        foreach (var account in request.Accounts)
        {
            await StatementAsync(account.AccountId, historical.AddDays(-1), 1, 100);
            await StatementAsync(account.AccountId, baseline, 1, 105);
        }
        var first = request.Accounts[0].AccountId;
        await StatementAsync(first, baseline.AddDays(1), 1, 110);
        await ExecuteAsync(request with { CommandId = Guid.NewGuid() },
            [Page("next", added: [Row("new-deposit", -5) with { Date = baseline.AddDays(1) }])]);
        (await store.ReassessBalancesAsync(access, "worker", default)).Should().Be(3);
        var results = (await store.DetailAsync(access, run.RunId, default))!.BalanceAssessments;
        results.Single(a => a.Control.AccountId == first && a.Control.Through == baseline)
            .Reason.Should().Be(FinancialBalanceReason.ExcludedActivity);
        results.Single(a => a.Control.AccountId != first).Control.Verification.Should().Be(FinancialVerification.Verified);
        results.Single(a => a.Control.Through > baseline).Control.Verification.Should().Be(FinancialVerification.Verified);
    }

    [FundAccountDatabaseFact]
    public async Task ConcurrentReassessmentAndPublicationConvergeOnASingleCurrentSet()
    {
        var request = await MappedAsync("bank");
        var access = new FinancialMonitorScope(request.Scope, request.Accounts);
        var run = await ExecuteAsync(request, R1);
        await StatementAsync(request.Accounts[0].AccountId, Date.AddDays(-1), 1, 1000);
        await StatementAsync(request.Accounts[0].AccountId, Date, 1, 1062.90m);
        Task<int> Refresh() => Store().ReassessBalancesAsync(access, "worker", default);
        var publish = ExecuteAsync(request with { CommandId = Guid.NewGuid() }, R2);
        await Task.WhenAll(publish, Refresh(), Refresh(), Refresh());
        var next = await publish;
        next.Status.Should().Be(FinancialSyncStatus.Completed);
        await Refresh();
        var detail = (await Store().DetailAsync(access, run.RunId, default))!;
        detail.BalanceRefreshPending.Should().BeFalse();
        var proof = detail.BalanceAssessments.Single();
        proof.FeedReceiptId.Should().Be(next.ReceiptId!.Value);
        proof.Control.Verification.Should().Be(FinancialVerification.Verified);
        (await Refresh()).Should().Be(0);
    }

    [FundAccountDatabaseFact]
    public async Task PointerFailureRollsBackAssessmentSet_AndRestartPublishesOnce()
    {
        var request = await MappedAsync("bank", "second");
        var access = new FinancialMonitorScope(request.Scope, request.Accounts);
        var run = await ExecuteAsync(request, R1);
        var id = request.Accounts[1].AccountId;
        await using var db = new NpgsqlConnection(fixture.Options.ConnectionString);
        await db.OpenAsync();
        var table = $"{fixture.Options.Schema}.financial_balance_refresh";
        await new NpgsqlCommand(
            $"ALTER TABLE {table} ADD CONSTRAINT simulate_balance_failure CHECK (account_id <> '{id:D}') NOT VALID", db)
            .ExecuteNonQueryAsync();
        try
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                Store().ReassessBalancesAsync(access, "worker", default));
            error.ConstraintName.Should().Be("simulate_balance_failure");
            await using var count = new NpgsqlCommand(
                $"SELECT count(*) FROM {fixture.Options.Schema}.financial_balance_assessment WHERE scope_key=@scope", db);
            count.Parameters.AddWithValue("scope", request.Scope.Key);
            (await count.ExecuteScalarAsync()).Should().Be(0L);
            (await Store().DetailAsync(access, run.RunId, default))!.BalanceRefreshPending.Should().BeTrue();
        }
        finally
        {
            await new NpgsqlCommand($"ALTER TABLE {table} DROP CONSTRAINT simulate_balance_failure", db).ExecuteNonQueryAsync();
        }
        (await Store().ReassessBalancesAsync(access, "worker", default)).Should().Be(2);
        (await Store().ReassessBalancesAsync(access, "worker", default)).Should().Be(0);
        var detail = (await Store().DetailAsync(access, run.RunId, default))!;
        detail.BalanceAssessments.Select(c => c.Control.AccountId).Should().BeEquivalentTo(request.Accounts.Select(a => a.AccountId));
        detail.BalanceRefreshPending.Should().BeFalse();
    }

    [FundAccountDatabaseFact]
    public async Task BookedBalanceOnlyStatements_SupportVerification_AvailableCashDoesNot()
    {
        var request = await MappedAsync("bank");
        var target = request.Accounts[0];
        var access = new FinancialMonitorScope(request.Scope, request.Accounts);
        await using var db = new NpgsqlConnection(fixture.Options.ConnectionString);
        await db.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"UPDATE {fixture.Options.Schema}.account_definition SET institution='Bank' WHERE account_id=@id", db);
        cmd.Parameters.AddWithValue("id", target.AccountId);
        (await cmd.ExecuteNonQueryAsync()).Should().Be(1);
        var account = (await Store().GetAccountAsync(target.AccountId))!;
        var scope = StatementAccountScope.From(account, request.Scope.TenantId, request.Scope.CompanyId);
        async Task<StatementPublicationRun> Publish(DateOnly date, int revision, decimal balance, bool available = false)
        {
            var file = System.Text.Encoding.UTF8.GetBytes(FormattableString.Invariant($"{date:yyyyMMdd} {balance} {revision}"));
            var digest = Sha256Digest.Compute(file);
            var plan = new StatementPublicationPlan(scope, "Bank", Guid.NewGuid(), date, revision, "test", "balances",
                1, digest, digest, digest, null, null, new(1, 1),
                [new(1, StatementSourceOutcome.Balance, digest, Balance: balance, IsAvailableBalance: available)],
                0, 0, available ? null : balance);
            var run = await Store().StageStatementAsync(plan, file, "Upload", "manager", default);
            return await Store().PublishStatementAsync(scope, run.RunId, 1, "manager", null, default);
        }

        await Publish(Date.AddDays(-1), 1, 1000);
        var first = await Publish(Date, 1, 1074.90m);
        var run = await ExecuteAsync(request, R1);
        run.Verification.Should().Be(FinancialVerification.Verified);
        await Store().ReassessBalancesAsync(access, "worker", default);
        var detail = (await Store().DetailAsync(access, run.RunId, default))!;
        detail.BalanceAssessments.Single().Control.ClosingBatchId.Should().Be(first.BatchId);
        await Publish(Date, 2, 1074.90m, available: true);
        await Store().ReassessBalancesAsync(access, "worker", default);
        var reassessed = (await Store().DetailAsync(access, run.RunId, default))!;
        reassessed.Run.Verification.Should().Be(FinancialVerification.Verified);
        reassessed.BalanceAssessments.Single().Reason.Should().Be(FinancialBalanceReason.MissingTerminalBalance);
        (await Store().StatementAnchorsAsync(request.Scope, target, default)).Should().HaveCount(1);
        await AssertPostedAsync(request, 2, 74.90m);
        var broken = await Publish(Date, 3, 1074.90m);
        await using var insert = new NpgsqlCommand($"""
            INSERT INTO {fixture.Options.Schema}.bank_statement_line
             (statement_line_id,batch_id,account_id,statement_date,value_date,amount,currency,transaction_type,
              description,running_balance,line_sequence)
            VALUES (@line,@batch,@account,@date,@date,1,'USD','cash','Unexpected',1074.90,1)
            """, db);
        insert.Parameters.AddWithValue("line", Guid.NewGuid());
        insert.Parameters.AddWithValue("batch", broken.BatchId!.Value);
        insert.Parameters.AddWithValue("account", target.AccountId);
        insert.Parameters.AddWithValue("date", Date);
        await insert.ExecuteNonQueryAsync();
        await Store().ReassessBalancesAsync(access, "worker", default);
        (await Store().DetailAsync(access, run.RunId, default))!.BalanceAssessments.Single().Reason
            .Should().Be(FinancialBalanceReason.IncompleteStatement);
    }
}
