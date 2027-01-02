using FluentAssertions;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.Tests.Storage;
using Npgsql;
using Xunit;

namespace Meridian.Tests.FinancialOperations.AccountingClassification;

public sealed class AccountingRuleBookTests
{
    internal static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    internal static readonly Guid Rule = Guid.Parse("a6fdba31-b62d-461c-888d-a4bab9c83a19");
    internal static readonly AccountingRuleDefinition Interest = new("Bank", " Interest ", " Credit Interest ", true,
        "usd", true, StatementTreatment.CashInterest, 10, new(2026, 1, 1));

    internal static AccountingRuleRevision Draft(AccountingRuleDefinition? definition = null, Guid? id = null,
        IReadOnlyList<AccountingRuleRevision>? prior = null) =>
        AccountingRuleBook.Draft(prior ?? [], id ?? Rule, definition ?? Interest, "writer", "Interest policy", "policy-2026", Now);

    internal static AccountingAdjudication[] Correct() => Enumerable.Range(1, 80)
        .Select(i => new AccountingAdjudication($"id-{i}", $"row-{i}", "Bank", null, "policy-v1",
            new($"line-{i}", new(2025, 12, 1), 10, "USD", "INTEREST", null, "Credit interest statement", "cash"),
            StatementTreatment.CashInterest)).ToArray();

    internal static AccountingRuleRevision Approved() =>
        AccountingRuleBook.Approve([Draft()], Rule, 1, "reviewer", Now, Correct()).Single();

    [Fact]
    public void PromotionRequiresAnotherReviewerAndDistinctScopedAdjudications()
    {
        var candidate = Draft();
        var self = () => AccountingRuleBook.Approve([candidate], Rule, 1, " WRITER ", Now, Correct());
        self.Should().Throw<UnauthorizedAccessException>();
        var replay = AccountingRuleBook.Replay(candidate, Enumerable.Repeat(Correct()[0], 100));
        replay.CanPromote.Should().BeFalse();
        replay.Replay.Matches.Should().Be(1);
        AccountingRuleBook.Replay(candidate, Correct().Select(x => x with { Institution = "Other" }))
            .CanPromote.Should().BeFalse();
        var insufficient = () => AccountingRuleBook.Approve([candidate], Rule, 1, "reviewer", Now, Correct().Take(20));
        insufficient.Should().Throw<InvalidOperationException>();
        var approved = Approved();
        approved.Approval!.PromotedBy.Should().Be("reviewer");
        approved.Approval.Replay.Correct.Should().Be(80);
        candidate.Approval.Should().BeNull();
    }

    [Fact]
    public void ReplacementsRetainEarlierWindowsAndCannotCompeteWithADifferentTarget()
    {
        var first = Approved();
        var later = Draft(Interest with { EffectiveFrom = new(2026, 7, 1), Priority = 20 }, prior: [first]);
        var updated = AccountingRuleBook.Approve([first, later], Rule, 2, "reviewer", Now, Correct());
        updated.Single(r => r.Applies(new(2026, 6, 30))).Revision.Should().Be(1);
        updated.Single(r => r.Applies(new(2026, 7, 1))).Revision.Should().Be(2);
        var retired = AccountingRuleBook.Retire(updated, Rule, 2, new(2026, 9, 1));
        retired.Applies(new(2026, 9, 1)).Should().BeFalse();
        retired.Applies(new(2026, 8, 31)).Should().BeTrue();
        var other = Draft(Interest with { Description = "Credit Interest +", Treatment = StatementTreatment.DividendReceipt }, Guid.NewGuid());
        var conflicting = () => AccountingRuleBook.Approve([first, other], other.RuleId, 1, "second", Now, Correct());
        conflicting.Should().Throw<InvalidOperationException>().WithMessage("*different treatment*");
    }

    [Fact]
    public void InvalidRuleConditionsAndContradictoryTreatmentsAreRefused()
    {
        foreach (var invalid in new[]
        {
            Interest with { Description = "a" }, Interest with { Priority = 0 }, Interest with { Currency = "ZZZ" },
            Interest with { Inflow = false }, Interest with { EffectiveThrough = new(2025, 1, 1) },
            Interest with { SecurityId = Guid.Empty }, Interest with { Treatment = (StatementTreatment)999 }
        })
        {
            var act = () => Draft(invalid);
            act.Should().Throw<ArgumentException>();
        }
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task DecisionPages_PreserveSubjectAndValidateTheFirstRevisionAfterABoundary()
    {
        await using var db = await LedgerPostgresTestDatabase.CreateAsync();
        var store = new PostgresClassificationStore(db.Options);
        var scope = new ClassificationSubject("tenant", "company", "fund", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var changes = Enumerable.Range(0, 513).Select(i =>
            new ClassificationChange(Guid.NewGuid(), $"digest-{i}", "writer", Now, "decision", "policy", [Draft()])).ToArray();
        await store.AppendAsync(changes.Select((change, i) => new ClassificationAppend(scope, i, change)).ToArray(), default);

        var history = await store.ReadAsync(scope, default);
        history.Changes.Select(c => c.CommandId).Should().Equal(changes.Select(c => c.CommandId));
        (await store.ReadAsync(scope with { CompanyId = "elsewhere" }, default)).Changes.Should().BeEmpty();
        (await store.ReadAsync(scope with { FundAccountId = Guid.NewGuid() }, default)).Changes.Should().BeEmpty();

        await using var connection = new NpgsqlConnection(db.Options.ConnectionString);
        await connection.OpenAsync();
        var table = new NpgsqlCommandBuilder().QuoteIdentifier(db.Options.SchemaName) + ".statement_accounting_decisions";
        await using var insert = new NpgsqlCommand($"""
            insert into {table} (tenant_id, company_id, fund_profile_id, ledger_book_id, entity_id, fund_account_id,
                revision, command_id, payload, payload_digest)
            select tenant_id, company_id, fund_profile_id, ledger_book_id, entity_id, fund_account_id,
                515, @command, payload, payload_digest from {table} where command_id = @last
            """, connection);
        insert.Parameters.AddWithValue("command", Guid.NewGuid());
        insert.Parameters.AddWithValue("last", changes[^1].CommandId);
        (await insert.ExecuteNonQueryAsync()).Should().Be(1);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAsync(scope, default));
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task LedgerMigrationKeepsDecisionsAcrossRestartAndSerializesConcurrentVersions()
    {
        await using var db = await LedgerPostgresTestDatabase.CreateAsync();
        var store = new PostgresClassificationStore(db.Options);
        var scope = new ClassificationSubject("tenant", "company", "fund", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var change = new ClassificationChange(Guid.NewGuid(), "digest", "writer", Now, "explanation", "policy", [Draft()]);
        async Task<bool> Race()
        {
            try
            {
                await store.AppendAsync([new(scope, 0, change with { CommandId = Guid.NewGuid() })], default);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
        (await Task.WhenAll(Race(), Race())).Should().ContainSingle(r => r);
        var approval = change with { CommandId = Guid.NewGuid(), Actor = "reviewer", Rules = [Approved()] };
        await store.AppendAsync([new(scope, 1, approval)], default);
        var reloaded = await new PostgresClassificationStore(db.Options).ReadAsync(scope, default);
        reloaded.Rules.Single().Should().BeEquivalentTo(Approved());
        reloaded.Changes.Should().HaveCount(2);
        reloaded.Existing(approval.CommandId, "digest", "reviewer").Should().BeEquivalentTo(approval);
        var reused = () => reloaded.Existing(approval.CommandId, "other", "reviewer");
        reused.Should().Throw<InvalidOperationException>();
        (await store.ReadAsync(scope with { TenantId = "different" }, default)).Version.Should().Be(0);
        var stale = () => store.AppendAsync([new(scope, 1, change)], default);
        await stale.Should().ThrowAsync<InvalidOperationException>();
        await using var connection = new NpgsqlConnection(db.Options.ConnectionString);
        await connection.OpenAsync();
        var table = new NpgsqlCommandBuilder().QuoteIdentifier(db.Options.SchemaName) + ".statement_accounting_decisions";
        foreach (var sql in new[] { $"delete from {table}", $"update {table} set revision = 1", $"truncate {table}" })
        {
            await using var cmd = new NpgsqlCommand(sql, connection);
            Func<Task> mutate = async () => await cmd.ExecuteNonQueryAsync();
            await mutate.Should().ThrowAsync<PostgresException>().WithMessage("*immutable*");
        }
    }
}
