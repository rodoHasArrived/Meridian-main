using FluentAssertions;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Npgsql;

namespace Meridian.Tests.Storage;

[Trait("Category", "Integration")]
public sealed class LedgerWriterTransactionTests
{
    [LedgerDatabaseFact]
    public async Task FailureInSecondBatch_RollsBackHeaderAndAllLegs_AndPreservesTheNextWrite()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var period = await database.SavePeriodAsync(Guid.NewGuid(), "Open", ct);
        var at = new DateTimeOffset(2026, 5, 12, 10, 30, 0, TimeSpan.Zero);
        var account = new LedgerAccount("Cash", LedgerAccountType.Asset);
        var offset = new LedgerAccount("Receivable", LedgerAccountType.Asset);
        var aggregate = Guid.NewGuid();
        const decimal amount = 0.0123456789m;
        LedgerJournalEntryWrite Write(Guid id)
        {
            const string description = "Batch rollback";
            var lines = Enumerable.Range(0, 502).Select(i => new LedgerEntry(
                Guid.NewGuid(), id, at, i % 2 == 0 ? account : offset,
                i % 2 == 0 ? amount : 0m, i % 2 == 0 ? 0m : amount, description)).ToArray();
            return new LedgerJournalEntryWrite(new JournalEntry(id, at, description, lines),
                aggregate, period.PeriodId);
        }

        var rejectedId = Guid.NewGuid();
        var schema = database.Options.SchemaName;
        await using var probe = new NpgsqlConnection(database.Options.ConnectionString);
        await probe.OpenAsync(ct);
        // A constraint in this disposable schema fails the first row of batch two.
        await using (var inject = new NpgsqlCommand($"""
            alter table {schema}.journal_legs add constraint synthetic_line_failure
            check (journal_entry_id <> '{rejectedId}' or line_no <> 501)
            """, probe))
            await inject.ExecuteNonQueryAsync(ct);

        var error = await Assert.ThrowsAsync<PostgresException>(() => database.JournalStore.AppendAsync(Write(rejectedId), ct));
        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        error.ConstraintName.Should().Be("synthetic_line_failure");
        // An inner join would mask a stranded header.
        await using (var count = new NpgsqlCommand($"""
            select (select count(*) from {schema}.journal_entries where journal_entry_id = @id)
                 + (select count(*) from {schema}.journal_legs where journal_entry_id = @id)
            """, probe))
        {
            count.Parameters.AddWithValue("id", rejectedId);
            (await count.ExecuteScalarAsync(ct)).Should().Be(0L);
        }

        var accepted = Write(Guid.NewGuid());
        await database.JournalStore.AppendAsync(accepted, ct);
        var retained = (await database.RestartJournalStore().GetByPeriodAsync(period.PeriodId, ct))
            .Should().ContainSingle().Which.Entry;
        retained.JournalEntryId.Should().Be(accepted.Entry.JournalEntryId);
        retained.Lines.Select(l => (l.EntryId, l.Debit, l.Credit))
            .Should().Equal(accepted.Entry.Lines.Select(l => (l.EntryId, l.Debit, l.Credit)));
        retained.IsBalanced.Should().BeTrue();
    }
}
