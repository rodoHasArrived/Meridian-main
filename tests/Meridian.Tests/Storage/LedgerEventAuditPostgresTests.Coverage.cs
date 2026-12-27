using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Npgsql;

namespace Meridian.Tests.Storage;

/// <summary>
/// The coverage check accepts a journal at once when it still renders to its retained text, and
/// compares it column by column otherwise. These tests hold both routes to the same verdicts.
/// </summary>
public sealed partial class LedgerEventAuditPostgresTests
{
    // A column added after the posting is the only change that sends an untouched journal down the
    // column-by-column route.
    private const string AddLaterColumns = """
        alter table {schema}.journal_entries add column later_field text null default 'later';
        alter table {schema}.journal_legs add column later_field text null default 'later';
        """;

    private static readonly string[] JournalCorruptions =
    [
        "update {schema}.journal_legs set debit = debit + 0.0000000001 where line_no = 1",
        "update {schema}.journal_legs set account_name = 'Cash ' where line_no = 1",
        "update {schema}.journal_legs set line_no = 3 - line_no + 10",
        "update {schema}.journal_legs set memo = '' where line_no = 2",
        "update {schema}.journal_entries set description = description || ' '",
        "update {schema}.journal_entries set occurred_at = occurred_at + interval '1 microsecond'",
        "update {schema}.journal_entries set metadata = metadata - 'tags'",
        "delete from {schema}.journal_legs where line_no = 2",
        """
        insert into {schema}.journal_legs
        select (jsonb_populate_record(l, jsonb_build_object('entry_id', gen_random_uuid(), 'line_no', 9))).*
        from {schema}.journal_legs l where line_no = 1
        """,
        "alter table {schema}.journal_legs drop column memo",
        "alter table {schema}.journal_entries drop column command_id cascade"
    ];

    [LedgerDatabaseFact]
    public Task ChangedJournalOrLeg_IsDetectedWhenSnapshotsRenderExactly() => AssertEveryCorruptionIsDetectedAsync(laterColumns: false);

    [LedgerDatabaseFact]
    public Task ChangedJournalOrLeg_IsDetectedAfterLaterColumnsWereAdded() => AssertEveryCorruptionIsDetectedAsync(laterColumns: true);

    private static async Task AssertEveryCorruptionIsDetectedAsync(bool laterColumns)
    {
        foreach (var corruption in JournalCorruptions)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var ct = timeout.Token;
            await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
            var (book, period) = await CreatePeriodAsync(database, ct);
            await GovernedStore(database).AppendAsync(Write(book, period, "poster"), ct);
            if (laterColumns)
                await SqlAsync(database, AddLaterColumns, ct);
            (await database.JournalStore.VerifyLedgerEventAuditAsync(ct)).ChainedEvents.Should().Be(2);

            await SqlAsync(database, """
                alter table {schema}.journal_entries disable trigger user;
                alter table {schema}.journal_legs disable trigger user;
                """ + corruption + ";" + """
                alter table {schema}.journal_entries enable trigger user;
                alter table {schema}.journal_legs enable trigger user;
                """, ct);

            var verify = () => database.JournalStore.VerifyLedgerEventAuditAsync(ct);
            var failure = (await verify.Should().ThrowAsync<LedgerValidationException>(corruption).WithMessage("*audit coverage*")).Which;
            failure.Data[LedgerEventAuditFailureData.FailureKind].Should().Be(LedgerEventAuditFailureKinds.CoverageMismatch);
        }
    }

    [LedgerDatabaseFact]
    public async Task OneChangedJournalAmongExactAndLaterColumnJournals_IsDetected()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var (book, period) = await CreatePeriodAsync(database, ct);
        var early = Write(book, period, "poster");
        await GovernedStore(database).AppendAsync(early, ct);
        await SqlAsync(database, AddLaterColumns, ct);
        await GovernedStore(database).AppendAsync(Write(book, period, "poster"), ct);
        await GovernedStore(database).AppendAsync(Write(book, period, "poster"), ct);
        (await database.JournalStore.VerifyLedgerEventAuditAsync(ct)).ChainedEvents.Should().Be(4);

        // The later journals retained the new column, so changing it there is a mutation; the
        // earlier journal never retained it, so the same change there is not.
        await ChangeLaterFieldAsync("=");
        (await database.JournalStore.VerifyLedgerEventAuditAsync(ct)).ChainedEvents.Should().Be(4);
        await ChangeLaterFieldAsync("<>");
        var verify = () => database.JournalStore.VerifyLedgerEventAuditAsync(ct);
        await verify.Should().ThrowAsync<LedgerValidationException>().WithMessage("*audit coverage*");

        Task ChangeLaterFieldAsync(string comparison) => SqlAsync(database, $$"""
            alter table {schema}.journal_entries disable trigger user;
            update {schema}.journal_entries set later_field = 'changed'
            where journal_entry_id {{comparison}} '{{early.Entry.JournalEntryId:D}}';
            alter table {schema}.journal_entries enable trigger user;
            """, ct);
    }

    [LedgerDatabaseFact]
    public async Task LargeMultiByteSnapshots_HashTheSameWhenWrittenAndWhenVerified()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var (book, period) = await CreatePeriodAsync(database, ct);
        // Longer than the read buffer, with 2-, 3- and 4-byte characters across its boundaries.
        var text = string.Concat(Enumerable.Repeat("é€𝄞\"\\\n", 20_000));
        var write = Write(book, period, "contrôleur €");
        await GovernedStore(database).AppendAsync(write with
        {
            Entry = new JournalEntry(write.Entry.JournalEntryId, write.Entry.Timestamp, write.Entry.Description, write.Entry.Lines,
                write.Entry.Metadata with { Tags = new Dictionary<string, string> { ["note"] = text } })
        }, ct);
        (await database.JournalStore.VerifyLedgerEventAuditAsync(ct)).ChainedEvents.Should().Be(2);

        await SqlAsync(database, "alter table {schema}.ledger_event_audit_events disable trigger user; update {schema}.ledger_event_audit_events set fact_snapshot = overlay(fact_snapshot placing 'x' from length(fact_snapshot) - 9 for 1) where chain_sequence = 2", ct);
        var verify = () => database.JournalStore.VerifyLedgerEventAuditAsync(ct);
        await verify.Should().ThrowAsync<LedgerValidationException>().WithMessage("*event 2 has been mutated*");
    }

    [LedgerDatabaseFact]
    public async Task RetainedColumnFilter_DoesNotParseTheSnapshotAgainForEveryColumn()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        await using var connection = new NpgsqlConnection(database.Options.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            explain (costs off) select {PostgresLedgerJournalStore.RetainedAuditColumnsSql("j", "a.fact_snapshot::jsonb -> 'journal'")}
            from "{database.Options.SchemaName}".journal_entries j
            join "{database.Options.SchemaName}".ledger_event_audit_events a on a.subject_id = j.journal_entry_id;
            """;
        var filters = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (reader.GetString(0) is var line && line.Contains('?'))
                filters.Add(line);
        }

        // A join filter reads the snapshot from a separate node that parsed it once. A plain filter
        // on the column scan parses it again for every column, which dominates the cost of a post.
        filters.Should().ContainSingle().Which.TrimStart().Should().StartWith("Join Filter:");
    }
}
