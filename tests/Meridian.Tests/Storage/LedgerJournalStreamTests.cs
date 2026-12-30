using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Npgsql;

namespace Meridian.Tests.Storage;

[Trait("Category", "Integration")]
public sealed class LedgerJournalStreamTests
{
    [LedgerDatabaseFact]
    public async Task StreamAsync_CompleteJournalsInOneSnapshot_AndReturnsTheOnlyConnection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var registry = new PostgresFundProfileTenancyRegistry(database.Options);
        await registry.BindAsync("journal-stream", "alpha", ct: ct);
        var at = new DateTimeOffset(2026, 5, 15, 12, 0, 0, TimeSpan.Zero);
        var book = new LedgerBookRecord(Guid.NewGuid(), "journal-stream", Guid.NewGuid(),
            FundStructureNodeKindDto.Fund, "Stream", "USD", at, at);
        var options = new LedgerJournalStoreOptions
        {
            SchemaName = database.Options.SchemaName,
            ConnectionString = new NpgsqlConnectionStringBuilder(database.Options.ConnectionString)
            {
                Pooling = true,
                MaxPoolSize = 1,
                Timeout = 5
            }.ConnectionString
        };
        var store = new PostgresLedgerJournalStore(options, new Caller(), TenantScopeEnforcementOptions.FailClosed,
            postingAuthorities: LedgerPostgresTestDatabase.SyntheticFinancialPostingAuthorities);
        ILedgerJournalStreamReader stream = store;
        var periodId = Guid.NewGuid();
        var query = new LedgerJournalEntryQuery(PeriodId: periodId, AccountName: "Cash");
        Assert.Throws<TenantScopeRejectedException>(() => stream.StreamAsync(query));
        using var scope = FundScopeTenantAuthority.Enter("alpha", "journal reader");
        await store.SaveLedgerBookAsync(book, ct);
        await store.SavePeriodAsync(new(periodId, book.LedgerBookId, 2026, 5, "2026-05",
            new(2026, 5, 1), new(2026, 5, 31), "Open", at, null, 0), 0, ct: ct);
        foreach (var offset in new[] { 1, -1, 0, 0 })
            await store.AppendAsync(Write(at.AddMinutes(offset)), ct);

        var original = await store.QueryAsync(query, ct);
        var streamed = new List<LedgerJournalEntryRecord>();
        await foreach (var record in stream.StreamAsync(query, ct))
        {
            streamed.Add(record);
            if (streamed.Count == 1)
            {
                // A second pool can post while the streaming reader holds its connection.
                // Even a backdated write must appear only on the next enumeration.
                await database.JournalStore.AppendAsync(Write(at.AddMinutes(-2)), ct);
            }
        }
        original.Should().HaveCount(4);
        streamed.Should().BeEquivalentTo(original, config => config.WithStrictOrdering());
        streamed.Should().OnlyContain(record => record.Entry.Lines.Count == 2);
        (await store.QueryAsync(query, ct)).Should().HaveCount(5);

        await foreach (var _ in stream.StreamAsync(query, ct))
            break;
        (await store.GetByPeriodAsync(periodId, ct)).Should().HaveCount(5);

        using (var cancel = new CancellationTokenSource())
        await using (var iterator = stream.StreamAsync(query, ct).GetAsyncEnumerator(cancel.Token))
        {
            (await iterator.MoveNextAsync()).Should().BeTrue();
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => iterator.MoveNextAsync().AsTask());
        }
        (await store.QueryAsync(query, ct)).Should().HaveCount(5);

        var retained = stream.StreamAsync(query, ct);
        await using (var iterator = retained.GetAsyncEnumerator())
        {
            (await iterator.MoveNextAsync()).Should().BeTrue();
            using var other = FundScopeTenantAuthority.Enter("beta", "changed scope");
            await Assert.ThrowsAsync<TenantScopeRejectedException>(() => iterator.MoveNextAsync().AsTask());
        }
        using (FundScopeTenantAuthority.Enter("beta", "reused connection"))
        {
            await using var deferred = retained.GetAsyncEnumerator();
            await Assert.ThrowsAsync<TenantScopeRejectedException>(() => deferred.MoveNextAsync().AsTask());
            await using var foreign = stream.StreamAsync(query, ct).GetAsyncEnumerator();
            (await foreign.MoveNextAsync()).Should().BeFalse();
        }
        (await store.QueryAsync(query, ct)).Should().HaveCount(5);

        LedgerJournalEntryWrite Write(DateTimeOffset time)
        {
            var id = Guid.NewGuid();
            const string description = "Cash transfer";
            return new(new JournalEntry(id, time, description,
            [
                new LedgerEntry(Guid.NewGuid(), id, time, new("Cash", LedgerAccountType.Asset), 10m, 0m, description),
                new LedgerEntry(Guid.NewGuid(), id, time, new("Receivable", LedgerAccountType.Asset), 0m, 10m, description)
            ]), book.LedgerBookId, periodId, LedgerBookId: book.LedgerBookId);
        }
    }

    [LedgerDatabaseFact]
    public async Task AggregateStream_PreservesRetainedPostingsWithoutAPeriod_OnlyForTenantlessDeploymentReads()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var db = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var schema = db.Options.SchemaName;
        var id = Guid.NewGuid();
        var book = Guid.NewGuid();
        var source = Guid.NewGuid();
        // This schema permits a retained header with no accounting period.
        // Insert a complete, balanced journal. Keep all constraints and seals.
        await using (var connection = new NpgsqlConnection(db.Options.ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            await using var command = new NpgsqlCommand($"""
                insert into {schema}.journal_entries
                    (journal_entry_id, aggregate_id, period_id, source_event_id, occurred_at, description)
                values (@id, @book, @period, @source, now(), 'Retained');
                insert into {schema}.journal_legs (entry_id, journal_entry_id, line_no, aggregate_id, period_id,
                    occurred_at, account_name, account_type, debit, credit, description, source_event_id)
                values (gen_random_uuid(), @id, 1, @book, @period, now(), 'Cash', 'Asset', 10, 0, 'Retained', @source),
                       (gen_random_uuid(), @id, 2, @book, @period, now(), 'Income', 'Revenue', 0, 10, 'Retained', @source);
                """, connection, transaction);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("book", book);
            command.Parameters.AddWithValue("period", Guid.NewGuid());
            command.Parameters.AddWithValue("source", source);
            await command.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
        }

        var expected = (await db.JournalStore.GetByAggregateAsync(book, ct)).Should().ContainSingle().Which;
        var actual = await AccountingPostingCandidatePostService.FindExistingPostingAsync(db.JournalStore, book, source, ct);
        actual.Should().BeEquivalentTo(expected, options => options.WithStrictOrdering());
        (await AccountingPostingCandidatePostService.FindExistingPostingAsync(db.JournalStore, book, Guid.NewGuid(), ct))
            .Should().BeNull();

        var strict = new PostgresLedgerJournalStore(db.Options, new Caller(), TenantScopeEnforcementOptions.FailClosed);
        Assert.Throws<TenantScopeRejectedException>(() => strict.StreamByAggregateAsync(book, source, ct));
        using var scope = FundScopeTenantAuthority.Enter("alpha", "an orphan has no retained tenant");
        (await AccountingPostingCandidatePostService.FindExistingPostingAsync(strict, book, source, ct))
            .Should().BeNull();
    }

    private sealed class Caller : IFundScopeTenantAccessor
    {
        public string? ResolveCallerTenant() => FundScopeTenantAuthority.CurrentTenantId;
    }
}
