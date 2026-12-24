using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Domain.Enums;
using Meridian.Storage.DirectLending;
using Npgsql;

namespace Meridian.DirectLending.Tests;

/// <summary>
/// A late writer must not take a loan back to an older version, or a posted journal back to a draft.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DirectLendingWriteGuardPostgresTests
{
    private static readonly DateOnly Start = new(2026, 3, 22);

    [DirectLendingDatabaseFact]
    public async Task Rebuild_ThatReadHistoryBeforeANewerPosting_IsRefusedAndChangesNothing()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
            return;
        var loanId = await CreateActiveLoanAsync(db);

        // The rebuild's first half: history as it was before the drawdown below commits.
        var stale = db.Rebuilder.Rebuild(loanId, await db.Store.GetHistoryAsync(loanId))!;
        await db.Service.BookDrawdownAsync(loanId, new BookDrawdownRequest(250_000m, Start, Start, "draw-1"));
        var before = await SnapshotAsync(db, loanId);

        var save = () => db.Store.SaveStateAsync(loanId, stale.AggregateVersion, stale.Contract, stale.Servicing);

        (await save.Should().ThrowAsync<DirectLendingCommandException>())
            .Which.Error.Code.Should().Be(DirectLendingErrorCode.ConcurrencyConflict);
        (await SnapshotAsync(db, loanId)).Should().Be(before);
        (await db.Service.GetServicingStateAsync(loanId))!.TotalDrawn.Should().Be(250_000m);

        // The loan stays usable: before the guard every later command failed its version check.
        await db.Service.BookDrawdownAsync(loanId, new BookDrawdownRequest(50_000m, Start, Start, "draw-2"));
        (await db.Service.GetServicingStateAsync(loanId))!.TotalDrawn.Should().Be(300_000m);
    }

    [DirectLendingDatabaseFact]
    public async Task Rebuild_AtTheStoredVersion_StillRepairsTheState()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
            return;
        var loanId = await CreateActiveLoanAsync(db);
        await ExecuteAsync(db, $"update {db.Schema}.loan_servicing_projection set total_drawn = 1 where loan_id = '{loanId}'");

        await db.QueryService.RebuildStateFromHistoryAsync(loanId);

        (await ScalarAsync(db, $"select total_drawn from {db.Schema}.loan_servicing_projection where loan_id = '{loanId}'"))
            .Should().Be(0m);
    }

    [DirectLendingDatabaseFact]
    public async Task RedeliveredDraft_AfterPosting_KeepsThePostedJournal()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
            return;
        var loanId = await CreateActiveLoanAsync(db);
        var draft = await CreateDraftAsync(db, loanId);
        await db.Store.SaveJournalEntryAsync(draft);
        var posted = await db.Service.PostJournalAsync(draft.JournalEntryId);

        var answer = await db.Store.SaveJournalEntryAsync(draft);

        answer.Should().BeEquivalentTo(posted);
        (await db.Store.GetJournalEntryAsync(draft.JournalEntryId)).Should().BeEquivalentTo(posted);
    }

    [DirectLendingDatabaseFact]
    public async Task RedeliveredDraft_WaitingOnThePostingTransaction_KeepsThePostedJournal()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
            return;
        var loanId = await CreateActiveLoanAsync(db);
        var draft = await CreateDraftAsync(db, loanId);
        await db.Store.SaveJournalEntryAsync(draft);

        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var post = new NpgsqlCommand(
            $"update {db.Schema}.journal_entry set status = 'Posted', posted_at = now() where journal_entry_id = @id", connection, transaction))
        {
            post.Parameters.AddWithValue("id", draft.JournalEntryId);
            (await post.ExecuteNonQueryAsync()).Should().Be(1);
        }

        // The other connection's draft write blocks on the row, then sees the committed posting.
        var redelivery = db.Store.SaveJournalEntryAsync(draft);
        await WaitForBlockedSessionAsync(db, connection.ProcessID);
        await transaction.CommitAsync();

        (await redelivery).Status.Should().Be(JournalEntryStatus.Posted);
        (await db.Store.GetJournalEntryAsync(draft.JournalEntryId))!.Status.Should().Be(JournalEntryStatus.Posted);
    }

    [DirectLendingDatabaseFact]
    public async Task RedeliveredDraft_BeforePosting_IsStillReplaced()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
            return;
        var loanId = await CreateActiveLoanAsync(db);
        var draft = await CreateDraftAsync(db, loanId);
        await db.Store.SaveJournalEntryAsync(draft);

        await db.Store.SaveJournalEntryAsync(draft with { Description = "Corrected" });

        var stored = (await db.Store.GetJournalEntryAsync(draft.JournalEntryId))!;
        stored.Description.Should().Be("Corrected");
        stored.Lines.Should().HaveCount(2);
    }

    private static async Task<Guid> CreateActiveLoanAsync(DirectLendingPostgresTestDatabase db)
    {
        var loan = await db.Service.CreateLoanAsync(DirectLendingPostgresIntegrationTests.BuildCreateRequest());
        await db.Service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(Start));
        return loan.LoanId;
    }

    private static async Task<JournalEntryDto> CreateDraftAsync(DirectLendingPostgresTestDatabase db, Guid loanId)
    {
        var source = (await db.Service.GetHistoryAsync(loanId))[^1].EventId;
        return new JournalEntryDto(Guid.NewGuid(), loanId, Start, Start, source, "loan.drawdown-booked", "Primary", "Drawdown funding",
            new DateTimeOffset(2026, 3, 22, 9, 0, 0, TimeSpan.Zero), null, JournalEntryStatus.Draft,
            [
                new(Guid.NewGuid(), 1, "Loan", 100m, 0m, CurrencyCode.USD, null),
                new(Guid.NewGuid(), 2, "Cash", 0m, 100m, CurrencyCode.USD, null)
            ]);
    }

    private static async Task<string> SnapshotAsync(DirectLendingPostgresTestDatabase db, Guid loanId)
        => (string)(await ScalarAsync(db,
            $"""
            select concat_ws('|',
                (select md5(s::text) from {db.Schema}.loan_state s where loan_id = '{loanId}'),
                (select md5(c::text) from {db.Schema}.loan_contract c where loan_id = '{loanId}'),
                (select md5(p::text) from {db.Schema}.loan_servicing_projection p where loan_id = '{loanId}'),
                (select string_agg(lot_id::text, ',' order by lot_id) from {db.Schema}.drawdown_lot_projection where loan_id = '{loanId}'))
            """))!;

    private static async Task WaitForBlockedSessionAsync(DirectLendingPostgresTestDatabase db, int blocker)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!(bool)(await ScalarAsync(db,
            $"select exists (select 1 from pg_stat_activity where {blocker} = any(pg_blocking_pids(pid)))"))!)
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    private static async Task<object?> ScalarAsync(DirectLendingPostgresTestDatabase db, string sql)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    private static async Task ExecuteAsync(DirectLendingPostgresTestDatabase db, string sql) => await ScalarAsync(db, sql);
}
