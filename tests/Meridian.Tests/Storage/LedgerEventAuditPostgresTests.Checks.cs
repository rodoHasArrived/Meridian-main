using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Npgsql;

namespace Meridian.Tests.Storage;

public sealed partial class LedgerEventAuditPostgresTests
{
    // A change made with table-owner rights, past the triggers that stop ordinary writes.
    private const string TamperFirstJournal = """
        alter table {schema}.journal_entries disable trigger user;
        update {schema}.journal_entries set description = 'altered in the database'
         where journal_entry_id = (select subject_id from {schema}.ledger_event_audit_events
                                    where subject_kind = 'journal' order by chain_sequence limit 1);
        alter table {schema}.journal_entries enable trigger user;
        """;

    private const string RepairFirstJournal = """
        alter table {schema}.journal_entries disable trigger user;
        update {schema}.journal_entries set description = 'Reviewed audit integration posting'
         where description = 'altered in the database';
        alter table {schema}.journal_entries enable trigger user;
        """;

    [LedgerDatabaseFact]
    public async Task NewestLinkPosting_LeavesAnOlderChangeToTheFullCheck_WhichThenBlocksPosting()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var (book, period) = await CreatePeriodAsync(database, ct);
        var store = NewestLinkStore(database);
        await store.AppendAsync(Write(book, period, "first"), ct);
        await store.AppendAsync(Write(book, period, "second"), ct);
        await SqlAsync(database, TamperFirstJournal, ct);

        // The accepted cost of the shorter check: this posting cannot see the change.
        await store.AppendAsync(Write(book, period, "third"), ct);
        var wholeLedger = () => GovernedStore(database).AppendAsync(Write(book, period, "whole"), ct);
        await wholeLedger.Should().ThrowAsync<LedgerValidationException>().WithMessage("*disagree with their audit coverage*");

        var failed = await store.RunLedgerAuditCheckAsync(LedgerAuditCheckTrigger.Scheduled, null, ct);
        failed.Succeeded.Should().BeFalse();
        failed.FailureKind.Should().Be(LedgerEventAuditFailureKinds.CoverageMismatch);
        failed.ChainedEvents.Should().Be(4);
        (await store.GetLedgerAuditCheckProgressAsync(ct)).Should().Be(new LedgerAuditCheckProgress(failed, 0));

        // Any host sharing the database is blocked, because the result is retained.
        var blocked = () => NewestLinkStore(database).AppendAsync(Write(book, period, "blocked"), ct);
        await blocked.Should().ThrowAsync<LedgerValidationException>().WithMessage($"*Posting is blocked because full check {failed.CheckId} failed*");

        await SqlAsync(database, RepairFirstJournal, ct);
        await blocked.Should().ThrowAsync<LedgerValidationException>("a repair counts only once a check has passed");
        (await store.GetByPeriodAsync(period.PeriodId, ct)).Should().HaveCount(3);
        var passed = await store.RunLedgerAuditCheckAsync(LedgerAuditCheckTrigger.OnDemand, " controller ", ct);
        passed.Should().BeEquivalentTo(new { Succeeded = true, RequestedBy = "controller", ChainedEvents = 4L, Trigger = LedgerAuditCheckTrigger.OnDemand });
        (await store.GetLatestLedgerAuditCheckAsync(ct)).Should().Be(passed);
        await store.AppendAsync(Write(book, period, "fourth"), ct);
        (await store.VerifyLedgerEventAuditAsync(ct)).ChainedEvents.Should().Be(5);
        (await store.GetLedgerAuditCheckProgressAsync(ct)).Should().Be(new LedgerAuditCheckProgress(passed, 1));
    }

    [LedgerDatabaseFact]
    public async Task NewestLinkPosting_RefusesAChangedNewestLink()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        foreach (var change in new[]
        {
            "update {schema}.ledger_event_audit_events set actor = 'someone else' where chain_sequence = (select max(chain_sequence) from {schema}.ledger_event_audit_events)",
            "delete from {schema}.ledger_event_audit_events where chain_sequence = (select max(chain_sequence) from {schema}.ledger_event_audit_events)",
            "update {schema}.ledger_event_audit_head set last_hash = repeat('0', 64)",
            "update {schema}.ledger_event_audit_head set next_sequence = next_sequence - 1"
        })
        {
            await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
            var (book, period) = await CreatePeriodAsync(database, ct);
            var store = NewestLinkStore(database);
            await store.AppendAsync(Write(book, period, "first"), ct);
            await SqlAsync(database, "alter table {schema}.ledger_event_audit_events disable trigger user", ct);
            await SqlAsync(database, change, ct);

            var post = () => store.AppendAsync(Write(book, period, "second"), ct);

            await post.Should().ThrowAsync<LedgerValidationException>(change).WithMessage("Ledger audit integrity failure*");
            (await store.GetByPeriodAsync(period.PeriodId, ct)).Should().ContainSingle(change);
        }
    }

    [LedgerDatabaseFact]
    public async Task PeriodClose_AlwaysChecksTheWholeLedger_AndRetainsAFailure()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var (book, period) = await CreatePeriodAsync(database, ct);
        var store = NewestLinkStore(database);
        await store.AppendAsync(Write(book, period, "first"), ct);
        await store.AppendAsync(Write(book, period, "second"), ct);
        await SqlAsync(database, TamperFirstJournal, ct);

        var close = () => store.SavePeriodAsync(period with { Status = "SoftClosed" }, period.Version,
            Close(period, "SoftClosed", "closing-controller"), ct);

        await close.Should().ThrowAsync<LedgerValidationException>().WithMessage("*disagree with their audit coverage*");
        (await store.GetPeriodAsync(period.PeriodId, ct))!.Status.Should().Be("Open");
        (await store.GetLatestLedgerAuditCheckAsync(ct)).Should().BeEquivalentTo(new
        { Succeeded = false, Trigger = LedgerAuditCheckTrigger.PeriodChange, RequestedBy = "closing-controller" });
        var post = () => store.AppendAsync(Write(book, period, "third"), ct);
        await post.Should().ThrowAsync<LedgerValidationException>().WithMessage("*Posting is blocked*");

        await SqlAsync(database, RepairFirstJournal, ct);
        await close.Should().NotThrowAsync();
        (await store.GetLatestLedgerAuditCheckAsync(ct))!.Succeeded.Should().BeTrue("the close made the full check that unblocks posting");
    }

    [LedgerDatabaseFact]
    public async Task FullCheck_DoesNotWaitForAPostingInProgress()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        await CreatePeriodAsync(database, ct);
        await using var connection = new NpgsqlConnection(database.Options.ConnectionString);
        await connection.OpenAsync(ct);
        await using var posting = await connection.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand(
            $"select 1 from {database.Options.SchemaName}.ledger_event_audit_head for update", connection, posting);
        await command.ExecuteScalarAsync(ct);

        var check = await database.JournalStore.RunLedgerAuditCheckAsync(LedgerAuditCheckTrigger.NewJournals, null, ct)
            .WaitAsync(TimeSpan.FromSeconds(20), ct);

        check.Succeeded.Should().BeTrue();
    }

    [LedgerDatabaseFact]
    public async Task ACheckThatStartedBeforeAFailure_CannotUnblockPostingByFinishingLater()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var (book, period) = await CreatePeriodAsync(database, ct);
        var store = NewestLinkStore(database);
        await store.AppendAsync(Write(book, period, "first"), ct);
        await store.AppendAsync(Write(book, period, "second"), ct);
        await SqlAsync(database, TamperFirstJournal, ct);
        var failed = await store.RunLedgerAuditCheckAsync(LedgerAuditCheckTrigger.Scheduled, null, ct);

        // What a slow check retains when it read the ledger before the change and finishes now.
        await SqlAsync(database, """
            insert into {schema}.ledger_audit_checks (trigger_kind, started_at_utc, succeeded, chained_events)
            select 'Scheduled', started_at_utc - interval '1 minute', true, 3 from {schema}.ledger_audit_checks where not succeeded
            """, ct);

        (await store.GetLatestLedgerAuditCheckAsync(ct)).Should().Be(failed);
        var post = () => store.AppendAsync(Write(book, period, "third"), ct);
        await post.Should().ThrowAsync<LedgerValidationException>().WithMessage("*Posting is blocked*");
    }

    [LedgerDatabaseFact]
    public async Task CheckResults_CannotBeRewritten()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        await database.JournalStore.RunLedgerAuditCheckAsync(LedgerAuditCheckTrigger.Scheduled, null, ct);

        foreach (var change in new[]
        {
            "update {schema}.ledger_audit_checks set succeeded = false, detail = 'x'",
            "delete from {schema}.ledger_audit_checks",
            "truncate {schema}.ledger_audit_checks"
        })
        {
            var rewrite = () => SqlAsync(database, change, ct);
            await rewrite.Should().ThrowAsync<PostgresException>().WithMessage("*append-only*");
        }
    }

    [LedgerDatabaseFact]
    public async Task LedgerHistory_CannotBeRewritten()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var (book, period) = await CreatePeriodAsync(database, ct);
        await GovernedStore(database).AppendAsync(Write(book, period, "poster"), ct);
        await SqlAsync(database, $$"""
            insert into {schema}.ledger_event_audit_genesis values ('journal', gen_random_uuid(), 1);
            insert into {schema}.period_close_events
                (event_id, period_id, prior_status, new_status, closed_by, recorded_at, period_version)
            values (gen_random_uuid(), '{{period.PeriodId}}', 'Open', 'SoftClosed', 'closer', now(), 1);
            """, ct);

        foreach (var (table, column) in new[]
        {
            ("ledger_event_audit_events", "actor"),
            ("ledger_event_audit_genesis", "subject_kind"),
            ("period_close_events", "closed_by")
        })
        {
            foreach (var change in new[]
            {
                $"update {{schema}}.{table} set {column} = {column}",
                $"delete from {{schema}}.{table}",
                $"truncate {{schema}}.{table} cascade"
            })
            {
                var rewrite = () => SqlAsync(database, change, ct);
                await rewrite.Should().ThrowAsync<PostgresException>(change).WithMessage("*append-only*");
            }
        }
    }

    private static PostgresLedgerJournalStore NewestLinkStore(LedgerPostgresTestDatabase database) => new(new LedgerJournalStoreOptions
    {
        ConnectionString = database.Options.ConnectionString,
        SchemaName = database.Options.SchemaName,
        RequireGovernedPostingCommand = true,
        RequireExpectedVersion = true,
        PostingAuditCheck = LedgerPostingAuditCheck.NewestLink
    }, postingAuthorities: LedgerPostgresTestDatabase.SyntheticFinancialPostingAuthorities);
}
