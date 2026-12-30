using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Npgsql;
using static Meridian.Tests.Contracts.FinancialSyncFixtures;

namespace Meridian.Tests.Storage.FundAccounts;

public sealed partial class PostgresFinancialSyncStoreTests
{
    [FundAccountDatabaseFact]
    public Task AMajorUnitReissueOfARefusedPenceStatement_CountsAsTheClose() => ReissueAsync(refusedRevision: 1, counts: true);

    [FundAccountDatabaseFact]
    public Task ANewerRefusedPenceRevision_StillWithholdsTheClose() => ReissueAsync(refusedRevision: 2, counts: false);

    [FundAccountDatabaseFact]
    public Task AnotherFileForThePublishedDateAndRevision_StillWithholdsTheClose() =>
        ReissueAsync(refusedRevision: 1, counts: false, competitor: true);

    private async Task ReissueAsync(int refusedRevision, bool counts, bool competitor = false)
    {
        var request = await MappedAsync("bank");
        var target = request.Accounts.Single();
        await using var db = new NpgsqlConnection(fixture.Options.ConnectionString);
        await db.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"UPDATE {fixture.Options.Schema}.account_definition SET institution='Bank' WHERE account_id=@id", db);
        cmd.Parameters.AddWithValue("id", target.AccountId);
        await cmd.ExecuteNonQueryAsync();
        var account = (await Store().GetAccountAsync(target.AccountId))!;
        var scope = StatementAccountScope.From(account, request.Scope.TenantId, request.Scope.CompanyId);
        async Task<StatementPublicationRun> Publish(int revision, decimal amount, string unit, bool stageOnly = false)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes($"amount,currency\n{amount},{unit}\n");
            var digest = Sha256Digest.Compute(bytes);
            var batch = Guid.NewGuid();
            var line = new BankStatementLineDto(Guid.NewGuid(), batch, target.AccountId, Date, Date, amount, "USD",
                "transaction", "Credit", "R1", amount, 1, revision, Date, false);
            var plan = new StatementPublicationPlan(scope, "Bank", batch, Date, revision, "test", "bank", 1,
                digest, digest, digest, null, null, new(1, 1), [new(1, StatementSourceOutcome.Movement, digest, line, "t2")],
                amount, 0, line.ClosingBalance);
            var staged = await Store().StageStatementAsync(plan, bytes, "Upload", "operator", default);
            return stageOnly ? staged : await Store().PublishStatementAsync(scope, staged.RunId, staged.Version, "operator", null, default);
        }

        var refused = await Publish(refusedRevision, 250m, "USd");
        refused.FailureCode.Should().Be(StatementSourceCurrency.MinorUnitFailure);
        var reissue = await Publish(1, 2.50m, "USD");
        reissue.Status.Should().Be(StatementPublicationStatus.Published);
        if (competitor)
            (await Publish(1, 9.75m, "USD", stageOnly: true)).FailureCode.Should().BeNull("a waiting delivery has no failure code");
        await ExecuteAsync(request, R1);

        var activity = await Store().ReadBankActivityAsync(scope, reissue.SourceDigest, Date, Date, reissue.ReceiptId, default);

        activity!.Current.Should().Be(counts);
        activity.Movements.Single().Amount.Should().Be(2.50m);
    }

    [FundAccountDatabaseFact]
    public async Task BankInputs_AreScopedToTheSourceAndCurrentPostedRevision_AndOlderStatementsLoseAuthority()
    {
        var request = await MappedAsync("bank");
        var target = request.Accounts.Single();
        await using var db = new NpgsqlConnection(fixture.Options.ConnectionString);
        await db.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"UPDATE {fixture.Options.Schema}.account_definition SET institution='Bank' WHERE account_id=@id", db);
        cmd.Parameters.AddWithValue("id", target.AccountId);
        (await cmd.ExecuteNonQueryAsync()).Should().Be(1);
        var account = (await Store().GetAccountAsync(target.AccountId))!;
        var scope = StatementAccountScope.From(account, request.Scope.TenantId, request.Scope.CompanyId);
        async Task<StatementPublicationRun> Publish(int revision, int offsetDays = 0)
        {
            var date = Date.AddDays(offsetDays);
            var bytes = new byte[] { (byte)revision, 0, 1 };
            var digest = Sha256Digest.Compute(bytes);
            var batch = Guid.NewGuid();
            var line = new BankStatementLineDto(Guid.NewGuid(), batch, target.AccountId, date, date, 100, "USD",
                "transaction", "Credit", "R1", 1074.90m, 1, revision, date, false);
            var plan = new StatementPublicationPlan(scope, "Bank", batch, date, revision, "test", "bank", 1,
                digest, digest, digest, null, null, new(1, 1), [new(1, StatementSourceOutcome.Movement, digest, line, "t2")],
                100, 0, line.ClosingBalance);
            var staged = await Store().StageStatementAsync(plan, bytes, "Upload", "operator", default);
            return await Store().PublishStatementAsync(scope, staged.RunId, staged.Version, "operator", null, default);
        }

        var original = await Publish(1);
        async Task<StatementBankActivity> Load() =>
            (await Store().ReadBankActivityAsync(scope, original.SourceDigest, Date, Date, original.ReceiptId, default))!;
        (await Load()).FeedConnected.Should().BeFalse();
        (await Store().ReadBankActivityAsync(scope, original.SourceDigest, Date, Date, Guid.NewGuid(), default))
            .Should().BeNull("an unrelated publication of the same file cannot supply evidence");
        var first = await ExecuteAsync(request, R1);
        var initial = await Load();
        initial.FeedConnected.Should().BeTrue();
        initial.Current.Should().BeTrue();
        initial.Booked.Should().HaveCount(2).And.OnlyContain(r => r.ReceiptId == first.ReceiptId);
        initial.Booked.Sum(r => r.Amount).Should().Be(74.90m);
        initial.Movements.Single().ExternalId.Should().Be("t2");
        initial.Digest.Should().Be((await Load()).Digest);
        (await Store().ReadBankActivityAsync(scope with { CompanyId = "other" }, original.SourceDigest, Date, Date, original.ReceiptId, default))
            .Should().BeNull();
        (await Store().ReadBankActivityAsync(scope, original.SourceDigest, Date.AddDays(1), Date.AddDays(2), original.ReceiptId, default))
            .Should().BeNull();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Store("foreign").ReadBankActivityAsync(scope, original.SourceDigest, Date, Date, original.ReceiptId, default));

        await ExecuteAsync(request with { CommandId = Guid.NewGuid() }, R2);
        var changed = await Load();
        changed.Digest.Should().NotBe(initial.Digest);
        changed.Booked.Should().HaveCount(3);
        changed.Booked.Single(m => m.TransactionId == "t1").Revision.Should().Be(2);
        await ExecuteAsync(request with { CommandId = Guid.NewGuid() }, R3);
        var final = await Load();
        final.Digest.Should().NotBe(changed.Digest);
        final.Booked.Should().HaveCount(2).And.NotContain(r => r.TransactionId == "t3");
        var replacement = await Publish(2);
        (await Load()).Current.Should().BeFalse();
        var active = await Store().ReadBankActivityAsync(scope, replacement.SourceDigest, Date, Date, replacement.ReceiptId, default);
        active!.Current.Should().BeTrue();
        active.Revision.Should().Be(2);
        active.BatchId.Should().Be(replacement.BatchId!.Value);

        // A single camt.053 envelope can carry multiple selections for the same account.
        var other = await Publish(2, 1);
        other.SourceDigest.Should().Be(replacement.SourceDigest);
        other.ReceiptId!.Value.Should().NotBe(replacement.ReceiptId!.Value);
        foreach (var published in new[] { replacement, other })
        {
            var selected = await Store().ReadBankActivityAsync(scope, published.SourceDigest, Date,
                Date.AddDays(1), published.ReceiptId, default);
            selected!.BatchId.Should().Be(published.BatchId!.Value);
            selected.StatementDate.Should().Be(published.StatementDate);
            selected.Current.Should().BeTrue();
        }
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Store().ReadBankActivityAsync(scope, replacement.SourceDigest, Date, Date.AddDays(1), null, default));

        await using var inconsistent = new NpgsqlCommand($"""
            UPDATE {fixture.Options.Schema}.bank_statement_line SET amount=amount+1 WHERE batch_id=@batch
            """, db);
        inconsistent.Parameters.AddWithValue("batch", replacement.BatchId.Value);
        (await inconsistent.ExecuteNonQueryAsync()).Should().Be(1);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Store().ReadBankActivityAsync(scope, replacement.SourceDigest, Date, Date, replacement.ReceiptId, default));
    }
}
